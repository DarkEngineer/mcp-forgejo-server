#!/usr/bin/env python3
"""Live acceptance round-trip for `create_repo` / `fork_repo` / `update_repo` (issue #41).

Boots the worktree's built MCP server over stdio with real Forgejo
credentials and verifies, against the LIVE instance:
  1. All three tools are present in tools/list, and their input schemas
     expose the expected snake_case parameter names (incl. `private` —
     the C# `@private` verbatim identifier must surface as `private`,
     the lesson of issue #40's camelCase catch).
  2. create_repo (no owner → user route) creates a throwaway repo;
     get_repo reads it back with the right description/full_name.
  3. update_repo patches the description; get_repo confirms it.
  4. Duplicate create → typed `repo_exists`.
  5. Invalid name ("Bad Name") → typed `name_invalid`, and REST proves
     no repository was created for it (fail-fast, zero side effects).
  6. update_repo with zero fields → `invalid_request` (no_fields).
  7. fork_repo forks dark-eternity/mcp-forgejo-server into the user
     namespace (202 wire → success document with fork=true).
  8. Duplicate fork → typed `fork_exists` naming the existing fork.
  9. Rename onto an existing name → typed `name_taken`.
 10. Teardown: every created repo (incl. the fork) is deleted via REST
     (DELETE /repos/{owner}/{name} → 204) and its absence verified.

MUTATING: creates and deletes throwaway repos under hermes-agent
(names prefixed cb41-accept-) plus one fork of
dark-eternity/mcp-forgejo-server (deleted afterwards). Run after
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
import urllib.parse
import urllib.request

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
BIN = os.path.join(ROOT, "src", "ForgejoMcp", "bin", "Release", "net10.0", "ForgejoMcp")
INSTANCE = "https://git.home.internal"
USER = "hermes-agent"
FORK_SOURCE = ("dark-eternity", "mcp-forgejo-server")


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


def main() -> int:
    pass_file = os.path.expanduser("~/.hermes/git-pass-emberfall")
    ca = os.path.expanduser("~/.hermes/forgejo-ca.crt")
    with open(pass_file) as f:
        pwd = f.read().strip()
    auth_header = "Basic " + base64.b64encode(f"{USER}:{pwd}".encode()).decode()

    env = dict(os.environ)
    env["FORGEJO_URL"] = INSTANCE
    env["FORGEJO_USERNAME"] = USER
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
    repo1 = f"cb41-accept-{stamp}"
    repo2 = f"cb41-accept2-{stamp}"
    fork_name = FORK_SOURCE[1]  # hermes-agent/mcp-forgejo-server after the fork
    created_repos: list[str] = []  # teardown targets, in creation order

    try:
        send({"jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {
            "protocolVersion": "2025-06-18", "capabilities": {},
            "clientInfo": {"name": "live-acceptance", "version": "0"}}})
        init = expect(1)["result"]
        print(f"initialize OK: {init['serverInfo']}")
        send({"jsonrpc": "2.0", "method": "notifications/initialized"})

        # 1. tools/list: the three new tools + schema parameter names.
        send({"jsonrpc": "2.0", "id": 2, "method": "tools/list", "params": {}})
        listed = expect(2)["result"]["tools"]
        tools = [t["name"] for t in listed]
        print(f"tools ({len(tools)}): {', '.join(tools)}")
        for want in ("create_repo", "fork_repo", "update_repo"):
            if want not in tools:
                print(f"FAIL: {want} missing from tools/list", file=sys.stderr); return 1
        schemas = {t["name"]: (t.get("inputSchema") or {}).get("properties", {}) for t in listed}
        cr = schemas["create_repo"]
        for param in ("name", "owner", "description", "private", "auto_init", "default_branch"):
            if param not in cr:
                print(f"FAIL: create_repo schema lacks '{param}': {sorted(cr)}", file=sys.stderr); return 1
        if "@private" in cr:
            print("FAIL: schema exposes '@private' — the C# verbatim identifier leaked", file=sys.stderr); return 1
        ur = schemas["update_repo"]
        for param in ("owner", "repo", "name", "description", "private", "default_branch"):
            if param not in ur:
                print(f"FAIL: update_repo schema lacks '{param}': {sorted(ur)}", file=sys.stderr); return 1
        fr = schemas["fork_repo"]
        for param in ("owner", "repo", "organization"):
            if param not in fr:
                print(f"FAIL: fork_repo schema lacks '{param}': {sorted(fr)}", file=sys.stderr); return 1
        print("  schema OK: snake_case params incl. `private` (not `@private`)")

        # 2. create_repo (no owner → user route) + get_repo read-back.
        doc = call(3, "create_repo", {
            "name": repo1,
            "description": f"Live acceptance probe for issue #41 ({stamp}) — safe to delete.",
            "auto_init": True,
        })
        print(f"create_repo -> {json.dumps(doc)[:220]}")
        if "error" in doc:
            print(f"FAIL: create_repo errored: {doc['error']}", file=sys.stderr); return 1
        created_repos.append(repo1)
        if doc.get("full_name") != f"{USER}/{repo1}" or doc.get("fork") is not False:
            print(f"FAIL: created repo document unexpected: {doc}", file=sys.stderr); return 1
        if not doc.get("html_url"):
            print(f"FAIL: created repo has no html_url: {doc}", file=sys.stderr); return 1
        print(f"  created {doc.get('full_name')} (id {doc.get('id')})")

        status, readback = rest("GET", f"/repos/{USER}/{repo1}", auth_header, ca)
        if status != 200 or not isinstance(readback, dict):
            print(f"FAIL: REST read-back of the created repo -> {status}", file=sys.stderr); return 1
        tool_read = call(4, "get_repo", {"owner": USER, "name": repo1})
        if tool_read.get("full_name") != f"{USER}/{repo1}":
            print(f"FAIL: get_repo read-back mismatch: {tool_read}", file=sys.stderr); return 1
        if not (tool_read.get("description") or "").startswith("Live acceptance probe"):
            print(f"FAIL: description not persisted: {tool_read.get('description')!r}", file=sys.stderr); return 1
        print("  read-back OK: REST + get_repo agree on full_name/description")

        # 3. update_repo patches the description; get_repo confirms.
        doc = call(5, "update_repo", {"owner": USER, "repo": repo1,
                                      "description": f"patched by acceptance #41 ({stamp})"})
        print(f"update_repo -> {json.dumps(doc)[:160]}")
        if "error" in doc:
            print(f"FAIL: update_repo errored: {doc['error']}", file=sys.stderr); return 1
        if doc.get("description") != f"patched by acceptance #41 ({stamp})":
            print(f"FAIL: update_repo response description mismatch: {doc.get('description')!r}",
                  file=sys.stderr); return 1
        tool_read = call(6, "get_repo", {"owner": USER, "name": repo1})
        if tool_read.get("description") != f"patched by acceptance #41 ({stamp})":
            print(f"FAIL: patch not visible via get_repo: {tool_read.get('description')!r}",
                  file=sys.stderr); return 1
        print("  update_repo OK: description patched and visible")

        # 4. duplicate create → typed repo_exists.
        doc = call(7, "create_repo", {"name": repo1})
        err = doc.get("error") or {}
        print(f"create_repo(duplicate) -> {json.dumps(err)[:200]}")
        if err.get("code") != "repo_exists":
            print(f"FAIL: expected repo_exists, got: {doc}", file=sys.stderr); return 1
        print("  repo_exists OK")

        # 5. invalid name → name_invalid, zero side effects (REST 404).
        bad_name = "Bad Name"
        doc = call(8, "create_repo", {"name": bad_name})
        err = doc.get("error") or {}
        print(f"create_repo(invalid name) -> {json.dumps(err)[:200]}")
        if err.get("code") != "name_invalid":
            print(f"FAIL: expected name_invalid, got: {doc}", file=sys.stderr); return 1
        status, _ = rest("GET", f"/repos/{USER}/{urllib.parse.quote(bad_name)}", auth_header, ca)
        if status != 404:
            print(f"FAIL: a repo WAS created for the invalid name ({status})", file=sys.stderr); return 1
        print("  name_invalid OK: fail-fast, no repo created")

        # 6. zero-field update → invalid_request (no_fields).
        doc = call(9, "update_repo", {"owner": USER, "repo": repo1})
        err = doc.get("error") or {}
        print(f"update_repo(zero fields) -> {json.dumps(err)[:200]}")
        if err.get("code") != "invalid_request" or "no_fields" not in (err.get("message") or ""):
            print(f"FAIL: expected invalid_request/no_fields, got: {doc}", file=sys.stderr); return 1
        print("  no_fields OK")

        # 7. fork_repo → fork lands in the user namespace (202 wire).
        doc = call(10, "fork_repo", {"owner": FORK_SOURCE[0], "repo": FORK_SOURCE[1]})
        print(f"fork_repo -> {json.dumps(doc)[:220]}")
        if "error" in doc:
            print(f"FAIL: fork_repo errored: {doc['error']}", file=sys.stderr); return 1
        created_repos.append(fork_name)
        if doc.get("fork") is not True or doc.get("full_name") != f"{USER}/{fork_name}":
            print(f"FAIL: fork document unexpected: {doc}", file=sys.stderr); return 1
        print(f"  fork OK: {doc.get('full_name')} (fork=true)")

        # 8. duplicate fork → typed fork_exists naming the existing fork.
        doc = call(11, "fork_repo", {"owner": FORK_SOURCE[0], "repo": FORK_SOURCE[1]})
        err = doc.get("error") or {}
        print(f"fork_repo(duplicate) -> {json.dumps(err)[:260]}")
        if err.get("code") != "fork_exists":
            print(f"FAIL: expected fork_exists, got: {doc}", file=sys.stderr); return 1
        msg = err.get("message") or ""
        if f"{USER}/{fork_name}" not in msg:
            print(f"FAIL: fork_exists message does not name the fork: {msg!r}", file=sys.stderr); return 1
        print("  fork_exists OK (names the existing fork)")

        # 9. rename onto an existing name → typed name_taken.
        doc = call(12, "create_repo", {"name": repo2})
        if "error" in doc:
            print(f"FAIL: second repo create errored: {doc['error']}", file=sys.stderr); return 1
        created_repos.append(repo2)
        doc = call(13, "update_repo", {"owner": USER, "repo": repo1, "name": repo2})
        err = doc.get("error") or {}
        print(f"update_repo(rename collision) -> {json.dumps(err)[:240]}")
        if err.get("code") != "name_taken":
            print(f"FAIL: expected name_taken, got: {doc}", file=sys.stderr); return 1
        print("  name_taken OK")
    finally:
        # Teardown: delete every repo the run created (fork included),
        # then verify each is gone.
        for name in created_repos:
            status, body = rest("DELETE", f"/repos/{USER}/{urllib.parse.quote(name)}", auth_header, ca)
            print(f"teardown DELETE repos/{USER}/{name} -> {status}")
            if status != 204:
                print(f"FAIL: repo teardown failed for {name}: {status} {body}", file=sys.stderr)
            status, _ = rest("GET", f"/repos/{USER}/{urllib.parse.quote(name)}", auth_header, ca)
            if status != 404:
                print(f"FAIL: {name} still exists after teardown ({status})", file=sys.stderr)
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