#!/usr/bin/env python3
"""Live acceptance for the `forgejo://capabilities` resource (issue #61).

Boots the worktree's built MCP server over stdio with real Forgejo
credentials and verifies, against the LIVE instance:
  1. initialize reports server version 3.2.0, and the server
     instructions point at forgejo://capabilities.
  2. tools/list still exposes the 39 tools; search_code's description
     references the capabilities resource.
  3. The capabilities resource is discoverable (resources/list or
     resources/templates/list).
  4. resources/read forgejo://capabilities returns the startup-probe
     snapshot: code_search state `disabled` on this instance (the route
     404s — verified for issue #38), probe route + HTTP status, hint,
     and a recent probed_at.
  5. Backstop intact: search_code against the live instance still
     returns the typed `search_disabled` error.

READ-ONLY: the startup probe is one GET per capability; the resource
read makes no network call; search_code is a read. No teardown needed.
Run after `dotnet build ForgejoMcp.sln -c Release` in the worktree;
no arguments.
"""
import base64
import json
import os
import subprocess
import sys
import time
from datetime import datetime, timezone

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
BIN = os.path.join(ROOT, "src", "ForgejoMcp", "bin", "Release", "net10.0", "ForgejoMcp")
INSTANCE = "https://git.home.internal"
USER = "hermes-agent"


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

    def recv(want_id, timeout=90.0):
        """Read until a response with `want_id` arrives; returns the raw msg
        (error responses included — callers decide how to treat them)."""
        t0 = time.time()
        while time.time() - t0 < timeout:
            line = stdout.readline()
            if not line:
                tail = stderr.read() if stderr is not None else ""
                raise SystemExit(f"server closed stdout early; stderr={tail!r}")
            msg = json.loads(line)
            if msg.get("id") == want_id:
                return msg
        raise SystemExit(f"no response to {want_id} in {timeout}s")

    def expect(want_id, timeout=90.0):
        msg = recv(want_id, timeout)
        if "error" in msg:
            raise SystemExit(f"{want_id} error: {msg['error']}")
        return msg

    def call(rid, name, args):
        send({"jsonrpc": "2.0", "id": rid, "method": "tools/call",
              "params": {"name": name, "arguments": args}})
        return json.loads(expect(rid)["result"]["content"][0]["text"])

    try:
        # 1. initialize: version + instructions pointer.
        send({"jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {
            "protocolVersion": "2025-06-18",
            "capabilities": {"resources": {}},
            "clientInfo": {"name": "live-acceptance", "version": "0"}}})
        init = expect(1)["result"]
        info = init["serverInfo"]
        print(f"initialize OK: {info}")
        if info.get("version") != "3.2.0":
            print(f"FAIL: serverInfo.version {info.get('version')!r} != '3.2.0'",
                  file=sys.stderr); return 1
        instr = init.get("instructions") or ""
        if "forgejo://capabilities" not in instr:
            print("FAIL: server instructions do not mention forgejo://capabilities",
                  file=sys.stderr); return 1
        print("  instructions point at forgejo://capabilities")
        send({"jsonrpc": "2.0", "method": "notifications/initialized"})

        # 2. tools/list: 39 tools; search_code description references the resource.
        send({"jsonrpc": "2.0", "id": 2, "method": "tools/list", "params": {}})
        listed = expect(2)["result"]["tools"]
        tools = [t["name"] for t in listed]
        print(f"tools ({len(tools)})")
        if len(tools) != 39:
            print(f"FAIL: expected 39 tools, got {len(tools)}: {tools}",
                  file=sys.stderr); return 1
        sc = next((t for t in listed if t["name"] == "search_code"), None)
        if sc is None or "forgejo://capabilities" not in (sc.get("description") or ""):
            print("FAIL: search_code description lacks the capabilities pointer",
                  file=sys.stderr); return 1
        print("  search_code description references forgejo://capabilities")

        # 3. discoverability: resources/list and/or resources/templates/list.
        found = None
        send({"jsonrpc": "2.0", "id": 3, "method": "resources/list", "params": {}})
        msg = recv(3)
        if "error" not in msg:
            res = msg["result"].get("resources", [])
            print(f"resources/list: {[r.get('uri') or r.get('name') for r in res]}")
            if any("capabilities" in (r.get("uri") or "")
                   or r.get("name") == "capabilities" for r in res):
                found = "resources/list"
        else:
            print(f"resources/list not served: {msg['error']}")
        send({"jsonrpc": "2.0", "id": 4, "method": "resources/templates/list", "params": {}})
        msg = recv(4)
        if "error" not in msg:
            tpl = msg["result"].get("resourceTemplates", [])
            print(f"resources/templates/list: {[t.get('name') for t in tpl]}")
            if any(t.get("name") == "capabilities"
                   or "capabilities" in (t.get("uriTemplate") or "") for t in tpl):
                found = found or "resources/templates/list"
        else:
            print(f"resources/templates/list not served: {msg['error']}")
        if not found:
            print("FAIL: capabilities resource not discoverable in either listing",
                  file=sys.stderr); return 1
        print(f"  discoverable via {found}")

        # 4. read the resource: the startup-probe snapshot.
        send({"jsonrpc": "2.0", "id": 5, "method": "resources/read",
              "params": {"uri": "forgejo://capabilities"}})
        read = expect(5)["result"]
        text = read["contents"][0]["text"]
        doc = json.loads(text)
        print(f"resources/read -> {text[:300]}")
        caps = doc.get("capabilities") or {}
        cs = caps.get("code_search")
        if not isinstance(cs, dict):
            print(f"FAIL: no capabilities.code_search in document: {doc}",
                  file=sys.stderr); return 1
        state = cs.get("state")
        if state not in ("available", "disabled", "unknown"):
            print(f"FAIL: unexpected state {state!r}", file=sys.stderr); return 1
        # Live fact (verified 2026-12-05, git.home.internal 17.0.2+gitea-1.22.0):
        # the code-search route 404s, so the startup probe must report
        # `disabled`. Relax this assertion only if the instance enables
        # code search.
        if state != "disabled":
            print(f"FAIL: expected code_search=disabled on this instance, got {state!r}",
                  file=sys.stderr); return 1
        probe = cs.get("probe") or {}
        if probe.get("route") != "/repos/search/code":
            print(f"FAIL: probe route {probe.get('route')!r}", file=sys.stderr); return 1
        if probe.get("status") != 404:
            print(f"FAIL: probe status {probe.get('status')!r} != 404",
                  file=sys.stderr); return 1
        if not (cs.get("hint") or "").strip():
            print("FAIL: empty hint", file=sys.stderr); return 1
        probed_raw = doc.get("probed_at")
        try:
            probed = datetime.fromisoformat(probed_raw)
            if probed.tzinfo is None:
                probed = probed.replace(tzinfo=timezone.utc)
            age = (datetime.now(timezone.utc) - probed).total_seconds()
        except (TypeError, ValueError):
            print(f"FAIL: unparseable probed_at {probed_raw!r}", file=sys.stderr); return 1
        if not (-5 <= age < 600):
            print(f"FAIL: probed_at age {age:.0f}s outside the expected window",
                  file=sys.stderr); return 1
        print(f"  code_search={state} (route {probe['route']}, HTTP {probe['status']}),"
              f" probed {age:.0f}s ago")

        # 5. backstop: search_code still returns the typed search_disabled.
        doc = call(6, "search_code", {"q": "acceptance-probe"})
        err = doc.get("error") or {}
        print(f"search_code -> {json.dumps(err)[:200]}")
        if err.get("code") != "search_disabled":
            print(f"FAIL: expected search_disabled backstop, got: {doc}",
                  file=sys.stderr); return 1
        print("  search_disabled backstop intact")

        print("LIVE ACCEPTANCE OK")
        return 0
    finally:
        proc.terminate()
        try:
            proc.wait(timeout=5)
        except subprocess.TimeoutExpired:
            proc.kill()
        for p in (stdin, stdout, stderr):
            try:
                if p is not None:
                    p.close()
            except Exception:
                pass


if __name__ == "__main__":
    sys.exit(main())