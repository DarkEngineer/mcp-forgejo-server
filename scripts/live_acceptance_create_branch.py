#!/usr/bin/env python3
"""Live acceptance round-trip for `create_branch` (issue #42).

Boots the worktree's built MCP server over stdio with real Forgejo
credentials and verifies, against the LIVE instance:
  1. `create_branch` is present in tools/list.
  2. Hit from a full 40-hex SHA: the branch is created and its tip
     commit_id equals the source SHA (issue acceptance criterion:
     "create → verify HEAD matches expected").
  3. Hit from a branch name: same HEAD verification (covers the
     git/refs/heads resolution path live).
  4. Duplicate create → typed `branch_exists` whose message carries the
     existing branch's HEAD sha (the acceptance criterion that lets the
     caller decide whether to reuse it).
  5. Unresolvable `from` → typed `ref_not_found` (the instance answers
     an unknown old_ref_name with a bare HTTP 500 — the client resolves
     refs up front so this never surfaces).
  6. Structurally invalid branch name → typed `name_invalid`.
  7. Teardown: both probe branches are deleted via REST (DELETE
     /branches/{name} → 204) and their absence is verified.

MUTATING: creates and deletes two throwaway branches on
dark-eternity/mcp-forgejo-server (names prefixed cb-accept-). Run after
`dotnet build ForgejoMcp.sln -c Release` in the worktree; no arguments.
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
    """Minimal REST call for the teardown/verification steps."""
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

    def expect(want_id, timeout=60.0):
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

    created = []  # branches to tear down no matter what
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
        if "create_branch" not in tools:
            print("FAIL: create_branch missing from tools/list", file=sys.stderr); return 1

        # Source of truth: the default branch and its HEAD sha.
        repo = call(3, "get_repo", {"owner": OWNER, "name": REPO})
        if "error" in repo:
            print(f"FAIL: get_repo errored: {repo['error']}", file=sys.stderr); return 1
        default_branch = repo["default_branch"]
        head = call(4, "get_branch", {"owner": OWNER, "name": REPO, "branch": default_branch})
        if "error" in head:
            print(f"FAIL: get_branch errored: {head['error']}", file=sys.stderr); return 1
        expected_sha = head["commit_id"]
        print(f"source: {default_branch} @ {expected_sha}")
        if len(expected_sha) != 40:
            print(f"FAIL: unexpected sha length {len(expected_sha)}", file=sys.stderr); return 1

        stamp = int(time.time())
        b_from_sha = f"cb-accept-sha-{stamp}"
        b_from_name = f"cb-accept-name-{stamp}"

        # 1. hit from a full SHA; HEAD must equal the source sha.
        doc = call(5, "create_branch",
                   {"owner": OWNER, "name": REPO, "branch": b_from_sha, "from": expected_sha})
        print(f"create_branch(from=sha) -> {json.dumps(doc)[:160]}")
        if "error" in doc:
            print(f"FAIL: create from sha errored: {doc['error']}", file=sys.stderr); return 1
        created.append(b_from_sha)
        if doc.get("name") != b_from_sha or doc.get("commit_id") != expected_sha:
            print(f"FAIL: HEAD mismatch: {doc}", file=sys.stderr); return 1
        print(f"  HEAD verification OK: {b_from_sha} tip == {expected_sha}")

        # 2. hit from a branch name (git/refs/heads resolution path).
        doc = call(6, "create_branch",
                   {"owner": OWNER, "name": REPO, "branch": b_from_name, "from": default_branch})
        print(f"create_branch(from=branch) -> {json.dumps(doc)[:160]}")
        if "error" in doc:
            print(f"FAIL: create from branch errored: {doc['error']}", file=sys.stderr); return 1
        created.append(b_from_name)
        if doc.get("commit_id") != expected_sha:
            print(f"FAIL: HEAD mismatch (from-branch): {doc}", file=sys.stderr); return 1
        print(f"  HEAD verification OK: {b_from_name} tip == {expected_sha}")

        # 3. duplicate → typed branch_exists carrying the HEAD sha.
        doc = call(7, "create_branch",
                   {"owner": OWNER, "name": REPO, "branch": b_from_sha, "from": default_branch})
        err = doc.get("error") or {}
        print(f"create_branch(duplicate) -> {json.dumps(err)[:200]}")
        if err.get("code") != "branch_exists":
            print(f"FAIL: expected branch_exists, got: {doc}", file=sys.stderr); return 1
        if expected_sha not in (err.get("message") or ""):
            print(f"FAIL: branch_exists message lacks HEAD sha: {err}", file=sys.stderr); return 1
        print("  branch_exists carries the HEAD sha OK")

        # 4. unresolvable from → typed ref_not_found (no bare 500).
        doc = call(8, "create_branch",
                   {"owner": OWNER, "name": REPO,
                    "branch": f"cb-accept-bad-{stamp}", "from": "definitely-not-a-ref-xyz"})
        err = doc.get("error") or {}
        print(f"create_branch(bad ref) -> {json.dumps(err)[:200]}")
        if err.get("code") != "ref_not_found":
            print(f"FAIL: expected ref_not_found, got: {doc}", file=sys.stderr); return 1

        # 5. structurally invalid name → typed name_invalid.
        doc = call(9, "create_branch",
                   {"owner": OWNER, "name": REPO, "branch": "bad..name", "from": default_branch})
        err = doc.get("error") or {}
        print(f"create_branch(bad name) -> {json.dumps(err)[:200]}")
        if err.get("code") != "name_invalid":
            print(f"FAIL: expected name_invalid, got: {doc}", file=sys.stderr); return 1
    finally:
        # Teardown: delete every created branch via REST and verify absence.
        for b in created:
            status, body = rest("DELETE", f"/repos/{OWNER}/{REPO}/branches/{b}", auth_header, ca)
            print(f"teardown DELETE {b} -> {status}")
            if status != 204:
                print(f"FAIL: teardown failed for {b}: {status} {body}", file=sys.stderr)
            status, _ = rest("GET", f"/repos/{OWNER}/{REPO}/branches/{b}", auth_header, ca)
            if status != 404:
                print(f"FAIL: branch {b} still exists after teardown ({status})", file=sys.stderr)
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
