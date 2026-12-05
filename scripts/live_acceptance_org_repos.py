#!/usr/bin/env python3
"""Live acceptance round-trip for `list_org_repos` (issue #43).

Boots the worktree's built MCP server over stdio with real Forgejo
credentials and verifies, against the LIVE instance:
  1. `list_org_repos` is present in tools/list.
  2. A hit on the `dark-eternity` org returns the list envelope with
     real repository entries (identity fields present), including
     `dark-eternity/mcp-forgejo-server`.
  3. Overlap cross-check (issue #43 acceptance criterion): every repo
     from the user-scoped `list_repos` (/user/repos) must appear in the
     org-scoped listing — on this instance the user-scoped set is a
     strict subset of the org's repos (verified live 2026-12-05:
     7 user repos ⊆ 18 org repos).
  4. An unknown org answers the typed `org_not_found` error — NOT the
     generic `not_found` (the acceptance criterion that motivated the
     dedicated OrgNotFoundException).
  5. A blank org fails fast with `invalid_request`.
  6. `include_private=true` (forward-compat flag the current build
     ignores) still answers a valid hit envelope.

Read-only: posts nothing. Run after `dotnet build ForgejoMcp.sln
-c Release` in the worktree; no arguments required.
"""
import json
import os
import subprocess
import sys
import time

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
BIN = os.path.join(ROOT, "src", "ForgejoMcp", "bin", "Release", "net10.0", "ForgejoMcp")

def main() -> int:
    pass_file = os.path.expanduser("~/.hermes/git-pass-emberfall")
    ca = os.path.expanduser("~/.hermes/forgejo-ca.crt")
    with open(pass_file) as f:
        pwd = f.read().strip()

    env = dict(os.environ)
    env["FORGEJO_URL"] = "https://git.home.internal"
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

    def expect(want_id, timeout=30.0):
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

    try:
        send({"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"live-acceptance","version":"0"}}})
        init = expect(1)["result"]
        print(f"initialize OK: {init['serverInfo']}")
        send({"jsonrpc":"2.0","method":"notifications/initialized"})

        send({"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}})
        tools = [t["name"] for t in expect(2)["result"]["tools"]]
        print(f"tools ({len(tools)}): {', '.join(tools)}")
        if "list_org_repos" not in tools:
            print("FAIL: list_org_repos missing from tools/list", file=sys.stderr); return 1

        # 1. hit on the dark-eternity org.
        send({"jsonrpc":"2.0","id":3,"method":"tools/call","params":{
            "name":"list_org_repos",
            "arguments":{"org":"dark-eternity","limit":50}}})
        doc = json.loads(expect(3)["result"]["content"][0]["text"])
        print(f"list_org_repos(dark-eternity) OK -> count={doc.get('count')}")
        if "error" in doc:
            print(f"FAIL: error envelope on hit: {doc['error']}", file=sys.stderr); return 1
        items = doc.get("items") or []
        if not items:
            print("FAIL: expected repos for org 'dark-eternity'", file=sys.stderr); return 1
        org_names = {r.get("full_name") for r in items}
        for r in items:
            if "full_name" not in r or "id" not in r:
                print(f"FAIL: repo entry missing identity fields: {r}", file=sys.stderr); return 1
        if "dark-eternity/mcp-forgejo-server" not in org_names:
            print(f"FAIL: mcp-forgejo-server not in org listing: {sorted(org_names)}", file=sys.stderr); return 1
        print(f"  org repos ({len(org_names)}): {sorted(org_names)}")

        # 2. overlap cross-check: user-scoped list_repos ⊆ org listing.
        send({"jsonrpc":"2.0","id":4,"method":"tools/call","params":{
            "name":"list_repos",
            "arguments":{"limit":50}}})
        urepos = json.loads(expect(4)["result"]["content"][0]["text"])
        if "error" in urepos:
            print(f"FAIL: list_repos errored: {urepos['error']}", file=sys.stderr); return 1
        user_names = {r.get("full_name") for r in (urepos.get("items") or [])}
        print(f"list_repos (user-scoped) -> {len(user_names)} repos")
        missing = user_names - org_names
        if missing:
            print(f"FAIL: user-scoped repos missing from org listing: {sorted(missing)}", file=sys.stderr); return 1
        print(f"  overlap OK: user-scoped ⊆ org listing ({len(user_names)} ⊆ {len(org_names)})")

        # 3. unknown org → typed org_not_found (not not_found).
        send({"jsonrpc":"2.0","id":5,"method":"tools/call","params":{
            "name":"list_org_repos",
            "arguments":{"org":"definitely-not-an-org-xyz"}}})
        doc = json.loads(expect(5)["result"]["content"][0]["text"])
        err = doc.get("error") or {}
        print(f"list_org_repos(unknown) -> {json.dumps(err)[:160]}")
        if err.get("code") != "org_not_found":
            print(f"FAIL: expected typed org_not_found, got: {doc}", file=sys.stderr); return 1

        # 4. blank org → invalid_request.
        send({"jsonrpc":"2.0","id":6,"method":"tools/call","params":{
            "name":"list_org_repos",
            "arguments":{"org":"   "}}})
        doc = json.loads(expect(6)["result"]["content"][0]["text"])
        err = doc.get("error") or {}
        print(f"list_org_repos(blank) -> {json.dumps(err)[:160]}")
        if err.get("code") != "invalid_request":
            print(f"FAIL: expected invalid_request for blank org, got: {doc}", file=sys.stderr); return 1

        # 5. include_private=true (forward-compat flag) still answers a hit.
        send({"jsonrpc":"2.0","id":7,"method":"tools/call","params":{
            "name":"list_org_repos",
            "arguments":{"org":"dark-eternity","include_private":True,"limit":5}}})
        doc = json.loads(expect(7)["result"]["content"][0]["text"])
        print(f"list_org_repos(include_private=true) -> count={doc.get('count')}")
        if "error" in doc:
            print(f"FAIL: error envelope with include_private: {doc['error']}", file=sys.stderr); return 1
    finally:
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
