#!/usr/bin/env bash
# release_notes.sh — build the release description shared by BOTH publish
# paths so the Forgejo release and the GitHub-mirror release carry the same
# notes:
#
#   * .forgejo/workflows/build.yml -> scripts/publish_release.sh (Forgejo)
#   * .github/workflows/build.yml  -> gh release create --notes-file (GitHub
#     mirror on github.com/DarkEngineer/mcp-forgejo-server)
#
# The description is:
#   1. a "What's changed" list — the subjects of every non-merge commit since
#      the previous tag ("git log --no-merges PREV..TAG"), so the release
#      notes enumerate the actual commit descriptions, and
#   2. the standard self-contained-package blurb (verify + install).
#
# Usage: release_notes.sh <tag>        # writes the body to stdout
#
# Needs the full history AND the tags: both workflows check out with
# `fetch-depth: 0`. On a shallow clone the list degrades gracefully (omitted)
# and only the blurb is printed.

set -uo pipefail

TAG="${1:?usage: release_notes.sh <tag>}"

# Previous tag = nearest tag reachable from the tag's first parent. Empty on
# the first release (or a shallow clone) — handled below.
PREV_TAG="$(git describe --tags --abbrev=0 "${TAG}^" 2>/dev/null || true)"

NOTES=""
if [ -n "$PREV_TAG" ]; then
  COMMITS="$(git log --no-merges --reverse --format='- %s (%h)' "${PREV_TAG}..${TAG}" 2>/dev/null || true)"
  if [ -n "$COMMITS" ]; then
    NOTES="## What's changed

Since \`${PREV_TAG}\`:

${COMMITS}

"
  fi
fi

printf '%s' "$NOTES"
cat <<'EOF'
Self-contained linux-x64 package: bundles the .NET runtime, so the
target machine needs no .NET install.

Verify:  sha256sum -c forgejo-mcp-server-*.tar.gz.sha256
Install: tar -xzf forgejo-mcp-server-*.tar.gz && cd forgejo-mcp-server-* && bash install.sh
EOF