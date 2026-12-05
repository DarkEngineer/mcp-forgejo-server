#!/usr/bin/env python3
"""Live acceptance round-trip for `create_release` (issue #40).

Boots the worktree's built MCP server over stdio with real Forgejo
credentials and verifies, against the LIVE instance:
  1. `create_release` is present in tools/list.
  2. Create a release with a temp-file asset: the release document comes
     back, the asset upload lands (multipart POST /releases/{id}/assets),
     and the uploaded bytes round-trip binary-safe — the attachment is
     downloaded via browser_download_url and compared byte-for-byte.
  3. The release + asset are visible via REST
     (GET /repos/{o}/{n}/releases/tags/{tag}).
  4. Duplicate tag → typed `tag_already_exists` (the instance's 409 body
     reads "Release has no Tag" — misleading wording; the status code is
     the reliable signal).
  5. Missing asset path → typed `invalid_request` with ZERO releases
     created (fail-fast before the create).
  6. Teardown: the release is deleted (DELETE /releases/{id} → 204) and
     the tag is deleted (DELETE /tags/{tag} → 204); absence of both is
     verified.

MUTATING: creates and deletes one throwaway release + tag on
dark-eternity/mcp-forgejo-server (tag prefixed cb-rel-accept-). Run
after `dotnet build ForgejoMcp.sln -c Release` in the worktree; no
arguments.
"""
import base64
import json
import os
import ssl
import subprocess
import sys
import time
import urllib.error
import urllib.request

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
BIN = os.path.join(ROOT, "src", "ForgejoMcp", "bin", "Release", "net10.0", "ForgejoMcp")
INSTANCE = "https://git.home.internal"
OWNER = "dark-eternity"
REPO = "mcp-forgejo-server"


def rest(method: str, path: str, auth_header: str, ca: str, body=None):
    """Minimal REST call for the verification/teardown steps."""
    url = INSTANCE + "/api/v1" + path
    data = json.dumps(body).encode() if body is not None else None
    req = urllib.request.Request(url, data=data, method=method, headers={
        "Authorization": auth_header,
        "Content-Type": "application/json",
    })
    ctx = ssl.create_default_context(cafile=ca)
    try:
        with urllib.request.urlopen(req, context=ctx) as resp:
            raw = resp.read().decode()
            return resp.status, (json.loads(raw) if raw.strip() else None)
    except urllib.error.HTTPError as e:
        raw = e.read().decode()
        try:
            return e.code, json.loads(raw) if raw.strip() else None
        except json.JSONDecodeError:
            return e.code, raw


def download(url: str, ca: str, auth_header: str) -> bytes:
    """Fetch an attachment by URL (binary-safe check)."""
    req = urllib.request.Request(url, headers={"Authorization": auth_header})
    ctx = ssl.create_default_context(cafile=ca)
    with urllib.request.urlopen(req, context=ctx) as resp:
        return resp.read()


def main() -> int:
    pass_file = os.path.expanduser("~/.hermes/git-pass-emberfall")
    ca = os.path.expanduser("~/.hermes/forgejo-ca.crt")
    with open(pass_file) as f:
        pwd = f.read().strip()
    auth_header = "Basic " + base64.b64encode(f"hermes-agent:{pwd}".encode()).decode()

    env = dict(os.environ)
    env["FORGEJO_URL"] = INSTANCE
    env["FORGEJO_USERNAME"] = "hermes-agent"
    env["FORGEJO_PASSWORD"] = pwd
    env["SSL_CERT_FILE"] = ca
    env["DOTNET_ROOT"] = os.path.expanduser("~/.dotnet")
    env["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1"

    proc = subprocess.Popen([BIN], stdin=subprocess.PIPE,
        stdout=subprocess.PIPE, stderr=subprocess.PIPE, env=env, text=True, bufsize=1)
    stdin, stdout, stderr = proc.stdin, proc.stdout, proc.stderr
    if stdin is None or stdout is None:
        print("failed to set up pipes", file=sys.stderr); return 2

    def send(obj):
        stdin.write(json.dumps(obj) + "\n"); stdin.flush()

    def expect(want_id, timeout=90.0):
        t0 = time.time()
        while time.time() - t0 < timeout:
            line = stdout.readline()
            if not line:
                tail = stderr.read() if stderr is not None else ""
                raise SystemExit(f"server closed stdout early; stderr={tail!r}")
            msg = json.loads(line)
            if msg.get("id") == want_id:
                if "error" in msg: raise SystemExit(f"{want_id} error: {msg['error']}")
                return msg
        raise SystemExit(f"no response to {want_id} in {timeout}s")

    def call(rid, name, args):
        send({"jsonrpc": "2.0", "id": rid, "method": "tools/call",
              "params": {"name": name, "arguments": args}})
        return json.loads(expect(rid)["result"]["content"][0]["text"])

    stamp = int(time.time())
    tag = f"cb-rel-accept-{stamp}"
    import tempfile
    asset_path = os.path.join(tempfile.gettempdir(), f"cb-rel-accept-{stamp}.bin")
    # Pseudo-random-ish binary payload (incl. NUL + high bytes) to prove
    # the upload is binary-safe, not text-mangled.
    asset_bytes = bytes((i * 37 + 11) % 256 for i in range(2048))
    with open(asset_path, "wb") as f:
        f.write(asset_bytes)

    release_id = None  # set as soon as the release exists — teardown target
    try:
        send({"jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {
            "protocolVersion": "2025-06-18", "capabilities": {},
            "clientInfo": {"name": "live-acceptance", "version": "0"}}})
        init = expect(1)["result"]
        print(f"initialize OK: {init['serverInfo']}")
        send({"jsonrpc": "2.0", "method": "notifications/initialized"})

        send({"jsonrpc": "2.0", "id": 2, "method": "tools/list", "params": {}})
        tools = [t["name"] for t in expect(2)["result"]["tools"]]
        print(f"tools ({len(tools)}): {', '.join(tools)}")
        if "create_release" not in tools:
            print("FAIL: create_release missing from tools/list", file=sys.stderr); return 1

        # 1. create a release with a temp-file asset.
        doc = call(3, "create_release", {
            "owner": OWNER, "name": REPO, "tag_name": tag,
            "release_name": f"Acceptance {tag}",
            "body": "Live acceptance probe for issue #40 — safe to delete.",
            "assets": [asset_path],
        })
        print(f"create_release -> {json.dumps(doc)[:220]}")
        if "error" in doc:
            print(f"FAIL: create_release errored: {doc['error']}", file=sys.stderr); return 1
        release = doc.get("release") or {}
        release_id = release.get("id")
        if release_id is None or release.get("tag_name") != tag:
            print(f"FAIL: release document unexpected: {release}", file=sys.stderr); return 1
        assets = doc.get("assets") or []
        asset_errors = doc.get("asset_errors") or []
        if len(assets) != 1 or asset_errors:
            print(f"FAIL: asset upload not clean: assets={assets} errors={asset_errors}",
                  file=sys.stderr); return 1
        leaf = os.path.basename(asset_path)
        if assets[0].get("name") != leaf or assets[0].get("size") != len(asset_bytes):
            print(f"FAIL: asset metadata mismatch: {assets[0]}", file=sys.stderr); return 1
        print(f"  release {release_id} + asset {assets[0].get('id')} ({leaf}, "
              f"{assets[0].get('size')} bytes) uploaded OK")

        # 2. binary-safe round-trip: download the attachment and compare.
        dl_url = assets[0].get("browser_download_url")
        if not dl_url:
            print(f"FAIL: asset has no browser_download_url: {assets[0]}", file=sys.stderr); return 1
        fetched = download(dl_url, ca, auth_header)
        if fetched != asset_bytes:
            print(f"FAIL: attachment bytes differ ({len(fetched)} vs {len(asset_bytes)})",
                  file=sys.stderr); return 1
        print(f"  binary-safe round-trip OK: {len(fetched)} bytes identical")

        # 3. REST visibility: the release + its asset by tag.
        status, by_tag = rest("GET", f"/repos/{OWNER}/{REPO}/releases/tags/{tag}",
                              auth_header, ca)
        if status != 200 or not isinstance(by_tag, dict) or by_tag.get("id") != release_id:
            print(f"FAIL: GET releases/tags/{tag} -> {status}", file=sys.stderr); return 1
        if len(by_tag.get("assets") or []) != 1:
            print(f"FAIL: release by tag lacks the asset: {by_tag}", file=sys.stderr); return 1
        print(f"  REST visibility OK: releases/tags/{tag} shows the release + 1 asset")

        # 4. duplicate tag → typed tag_already_exists.
        doc = call(4, "create_release", {"owner": OWNER, "name": REPO, "tag_name": tag})
        err = doc.get("error") or {}
        print(f"create_release(duplicate) -> {json.dumps(err)[:200]}")
        if err.get("code") != "tag_already_exists":
            print(f"FAIL: expected tag_already_exists, got: {doc}", file=sys.stderr); return 1
        if "Release has no Tag" not in (err.get("message") or ""):
            print("FAIL: tag_already_exists message lacks the misleading server wording note",
                  file=sys.stderr); return 1
        print("  tag_already_exists OK (with misleading-wording note)")

        # 5. missing asset path → invalid_request, ZERO releases created.
        missing = os.path.join(os.path.dirname(asset_path), f"no-such-{stamp}.bin")
        doc = call(5, "create_release", {
            "owner": OWNER, "name": REPO,
            "tag_name": f"cb-rel-accept-miss-{stamp}", "assets": [missing]})
        err = doc.get("error") or {}
        print(f"create_release(missing asset) -> {json.dumps(err)[:200]}")
        if err.get("code") != "invalid_request":
            print(f"FAIL: expected invalid_request, got: {doc}", file=sys.stderr); return 1
        status, _ = rest("GET", f"/repos/{OWNER}/{REPO}/releases/tags/cb-rel-accept-miss-{stamp}",
                         auth_header, ca)
        if status != 404:
            print(f"FAIL: a release WAS created for the bad asset path ({status})",
                  file=sys.stderr); return 1
        print("  fail-fast OK: no release created for the missing asset path")
    finally:
        # Teardown: release first (its assets go with it), then the tag.
        if release_id is not None:
            status, body = rest("DELETE", f"/repos/{OWNER}/{REPO}/releases/{release_id}",
                                auth_header, ca)
            print(f"teardown DELETE releases/{release_id} -> {status}")
            if status != 204:
                print(f"FAIL: release teardown failed: {status} {body}", file=sys.stderr)
        status, body = rest("DELETE", f"/repos/{OWNER}/{REPO}/tags/{tag}", auth_header, ca)
        print(f"teardown DELETE tags/{tag} -> {status}")
        if status != 204:
            print(f"FAIL: tag teardown failed: {status} {body}", file=sys.stderr)
        status, _ = rest("GET", f"/repos/{OWNER}/{REPO}/releases/tags/{tag}", auth_header, ca)
        if status != 404:
            print(f"FAIL: release still exists after teardown ({status})", file=sys.stderr)
        status, _ = rest("GET", f"/repos/{OWNER}/{REPO}/tags/{tag}", auth_header, ca)
        if status != 404:
            print(f"FAIL: tag still exists after teardown ({status})", file=sys.stderr)
        try:
            os.remove(asset_path)
        except OSError:
            pass
        try:
            if stdin is not None:
                stdin.close()
        except Exception: pass
        proc.terminate()
        try: proc.wait(timeout=5)
        except Exception: proc.kill()
        try:
            if stdout is not None:
                stdout.close()
        except Exception: pass
    print("LIVE ACCEPTANCE OK")
    return 0


if __name__ == "__main__":
    sys.exit(main())