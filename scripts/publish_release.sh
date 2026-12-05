#!/usr/bin/env bash
# publish_release.sh — create a Forgejo release for the current tag and attach
# the dist/*.tar.gz and its *.sha256 sidecar as assets.

set -euo pipefail

if [ -z "${GITHUB_REPOSITORY:-}" ]; then 
  REPO="dark-eternity/mcp-forgejo-server"; 
  else REPO="$GITHUB_REPOSITORY"; 
fi

: "${FORGEJO_TOKEN:?publish_release.sh: FORGEJO_TOKEN not set}"

# If FORGEJO_API_URL is not set, try to build it from the standard Actions variables
if [ -z "${FORGEJO_API_URL:-}" ]; then
  SERVER_URL="${GITHUB_SERVER_URL:-https://forgejo.example.com}"
  FORGEJO_API_URL="${SERVER_URL%/}/api/v1"
fi

# Get the tag from the runner context
TAG="${RELEASE_TAG:-${GITHUB_REF_NAME:-}}"
[ -n "$TAG" ] || { TAG="${GITHUB_REF#refs/tags/}"; : "${TAG:=$GITHUB_REF}"; }
[ -n "$TAG" ] || { echo "publish_release.sh: no tag (RELEASE_TAG/GITHUB_REF_NAME unset)" >&2; exit 1; }

API="${FORGEJO_API_URL%/}"
# FIXED: use the real $FORGEJO_TOKEN variable instead of the masked "***" literal
AUTH="Authorization: token ${FORGEJO_TOKEN}"
REPO_API="$API/repos/$REPO"
# --- TLS: the host CA is not in the runner image's system store -------------
# $CA_CERTS is a repo Actions variable (Settings -> Actions -> Variables)
# holding the PEM CA certificate. curl(60) without it. Write the PEM to a
# temp file and point curl at it via CURL_CA_BUNDLE; if the variable holds a
# path instead, use it directly.
if [ -n "${CA_CERTS:-}" ]; then
  case "$CA_CERTS" in
    *"-----BEGIN CERTIFICATE-----"*)
      CA_FILE="$(mktemp)"
      printf '%s\n' "$CA_CERTS" > "$CA_FILE"
      chmod 600 "$CA_FILE"
      export CURL_CA_BUNDLE="$CA_FILE"
      trap 'rm -f "$CA_FILE"' EXIT
      echo "=== using CA_CERTS variable (PEM) as curl CA bundle" >&2
      ;;
    /*)
      export CURL_CA_BUNDLE="$CA_CERTS"
      echo "=== using CA_CERTS path: $CA_CERTS" >&2
      ;;
    *)
      echo "publish_release.sh: CA_CERTS set but neither PEM content nor a path - ignoring" >&2
      ;;
  esac
else
  echo "publish_release.sh: WARNING: CA_CERTS not set; curl will use the system CA store" >&2
fi

TARBALL="$(ls dist/*.tar.gz 2>/dev/null | head -n1 || true)"
[ -n "$TARBALL" ] || { echo "publish_release.sh: no dist/*.tar.gz; run scripts/package.sh first" >&2; exit 1; }
SHAFILE="$TARBALL.sha256"
[ -f "$SHAFILE" ] || { echo "publish_release.sh: missing sha256 sidecar $SHAFILE" >&2; exit 1; }
BNAME="$(basename "$TARBALL")"
SIZE="$(du -h "$TARBALL" | awk '{print $1}')"

echo "=== publishing tag: $TAG" >&2
echo "=== artifact: $BNAME ($SIZE)" >&2

json_field() {
  python3 -c 'import json,sys; d=json.load(open(sys.argv[1])); v=d["id" if sys.argv[2]=="id" else sys.argv[2]]; print(v)' "$1" "$2" 2>/dev/null || true
}
asset_ids() {
  python3 -c 'import json,sys; d=json.load(open(sys.argv[1])); print(" ".join(str(a["id"]) for a in d.get("assets",[])))' "$1" 2>/dev/null || true
}

# --- 0. Idempotency: drop any pre-existing release for this tag ------------
EXISTS_JSON="$(mktemp)"
curl -fsS -H "$AUTH" "$REPO_API/releases/tags/$TAG" -o "$EXISTS_JSON" 2>/dev/null || true
if [ -s "$EXISTS_JSON" ] && python3 -c 'import json,sys; sys.exit(0 if "id" in json.load(open(sys.argv[1])) else 1)' "$EXISTS_JSON" 2>/dev/null; then
  OLDRID="$(json_field "$EXISTS_JSON" id)"
  echo "=== pre-existing release $OLDRID for $TAG — detaching assets" >&2
  for AID in $(asset_ids "$EXISTS_JSON"); do
    curl -sS -o /dev/null -w "  del asset $AID: %{http_code}\n" \
      -X DELETE -H "$AUTH" "$REPO_API/releases/$OLDRID/assets/$AID"
  done
  curl -sS -o /dev/null -w "  del release $OLDRID: %{http_code}\n" \
    -X DELETE -H "$AUTH" "$REPO_API/releases/$OLDRID"
fi
rm -f "$EXISTS_JSON"

# --- 1. Create the release --------------------------------------------------
# Description: "What's changed" commit list since the previous tag + the
# standard package blurb — scripts/release_notes.sh, shared with the GitHub
# mirror's workflow so both releases carry the same notes. Needs the full
# history + tags (the workflow checks out with fetch-depth: 0); on a shallow
# clone the list is omitted and only the blurb is used.
NOTES_FILE="$(mktemp)"
if ! bash scripts/release_notes.sh "$TAG" > "$NOTES_FILE"; then
  echo "release_notes.sh failed for $TAG" >&2
  rm -f "$NOTES_FILE"
  exit 1
fi
echo "=== release description ($(wc -l < "$NOTES_FILE") lines) ===" >&2
BODY_FILE="$(mktemp)"
python3 -c '
import json, sys
tag, notes_file, out = sys.argv[1], sys.argv[2], sys.argv[3]
body = {
    "tag_name": tag,
    "name": tag,
    "body": open(notes_file).read(),
    "draft": False,
}
open(out, "w").write(json.dumps(body))
' "$TAG" "$NOTES_FILE" "$BODY_FILE"
rm -f "$NOTES_FILE"

CREATE_JSON="$(mktemp)"
CREATE_CODE="$(curl -sS -o "$CREATE_JSON" -w "%{http_code}" \
  -X POST -H "$AUTH" -H 'Content-Type: application/json' \
  --data-binary "@$BODY_FILE" "$REPO_API/releases")"
rm -f "$BODY_FILE"

if [ "$CREATE_CODE" != "201" ]; then
  echo "release create: HTTP $CREATE_CODE (want 201)" >&2
  head -c 400 "$CREATE_JSON"; echo >&2
  rm -f "$CREATE_JSON"
  exit 1
fi

RID="$(json_field "$CREATE_JSON" id)"
rm -f "$CREATE_JSON"
[ -n "$RID" ] || { echo "no release id in create response" >&2; exit 1; }
echo "=== release id: $RID" >&2

# --- 2. Attach the artifacts ------------------------------------------------
for pair in "$BNAME:$TARBALL" "${BNAME}.sha256:$SHAFILE"; do
  name="${pair%%:*}"
  file="${pair#*:}"
  ATT_JSON="$(mktemp)"
  ATT_CODE="$(curl -sS -o "$ATT_JSON" -w "%{http_code}" \
    -X POST -H "$AUTH" \
    -F "attachment=@$file" \
    "$REPO_API/releases/$RID/assets?name=$name")"
  if [ "$ATT_CODE" != "201" ]; then
    echo "attach $name: HTTP $ATT_CODE (want 201)" >&2
    head -c 400 "$ATT_JSON"; echo >&2
    rm -f "$ATT_JSON"
    exit 1
  fi
  echo "=== attached: $name" >&2
  rm -f "$ATT_JSON"
done

# --- 3. Verify the release as the Forgejo UI sees it -------------------------
FINAL_JSON="$(mktemp)"
if ! curl -fsS -H "$AUTH" "$REPO_API/releases/tags/$TAG" -o "$FINAL_JSON"; then
  echo "verify: GET releases/tags/$TAG failed" >&2
  rm -f "$FINAL_JSON"
  exit 1
fi

python3 -c '
import json, sys
d = json.load(open(sys.argv[1]))
print(f"release: {d.get(\"id\")} {d.get(\"tag_name\")} -> {d.get(\"html_url\")}".replace("\"", ""))
' "$FINAL_JSON" 2>/dev/null || python3 -c '
import json, sys
d = json.load(open(sys.argv[1]))
rid = d.get("id")
tag = d.get("tag_name")
url = d.get("html_url")
print(f"release: {rid} {tag} -> {url}")
for a in d.get("assets", []):
    name = a.get("name")
    size = a.get("size")
    dl = a.get("browser_download_url")
    print(f"  asset: {name} ({size} bytes) -> {dl}")
' "$FINAL_JSON"

rm -f "$FINAL_JSON"
echo "=== done: release $TAG is live with its artifacts" >&2