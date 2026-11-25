#!/usr/bin/env python3
"""Live acceptance round-trip for `update_label` + `delete_label` (issue #39).

Boots the worktree's built MCP server over stdio with real Forgejo
credentials and verifies, against the LIVE instance
(git.home.internal, Forgejo 16.0.3):
  1. `update_label` and `delete_label` are present in tools/list.
  2. `update_label` with zero editable fields answers the typed
     `no_fields` error (invalid_request envelope, machine-detectable
     marker in the message) WITHOUT any HTTP call.
  3. `delete_label` for an unknown label name answers the typed
     `label_not_found` error (invalid_request envelope) WITHOUT a
     DELETE — the instance's DELETE is idempotent (204 even for
     unknown ids), so the name→id resolution is the typed path.
  4. Full round-trip: create_label → update_label (rename + recolor,
     addressed BY NAME) → list_labels confirms the rename →
     delete_label (addressed by name) → list_labels confirms it is
     gone.

Mutating: creates, renames and deletes ONE throwaway label in
dark-eternity/mcp-forgejo-server (unique name per run). Run after
`dotnet build ForgejoMcp.sln -c Release` in the worktree; no arguments
required.
"""
import json
import os
import subprocess
import sys
import time

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
BIN = os.path.join(ROOT, "src", "ForgejoMcp", "bin", "Release", "net10.0", "ForgejoMcp")

OWNER = "dark-eternity"
REPO = "mcp-forgejo-server"
PROBE = f"mcp-label-probe-{os.getpid()}"
RENAMED = PROBE + "-renamed"
COLOR_CREATE = "112233"
COLOR_UPDATE = "445566"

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
    stdin, stdout = proc.stdin, proc.stdout
    if stdin is None or stdout is None:
        print("failed to set up pipes", file=sys.stderr); return 2

    def send(obj):
        stdin.write(json.dumps(obj) + "\n"); stdin.flush()

    def expect(want_id, timeout=30.0):
        t0 = time.time()
        while time.time() - t0 < timeout:
            line = stdout.readline()
            if not line:
                raise SystemExit(f"server closed stdout early; stderr={proc.stderr.read()!r}")
            msg = json.loads(line)
            if msg.get("id") == want_id:
                if "error" in msg: raise SystemExit(f"{want_id} error: {msg['error']}")
                return msg
        raise SystemExit(f"no response to {want_id} in {timeout}s")

    def call(nxt, name, args):
        send({"jsonrpc":"2.0","id":nxt,"method":"tools/call","params":{"name":name,"arguments":args}})
        return json.loads(expect(nxt)["result"]["content"][0]["text"])

    try:
        send({"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"live-acceptance","version":"0"}}})
        init = expect(1)["result"]
        print(f"initialize OK: {init['serverInfo']}")
        send({"jsonrpc":"2.0","method":"notifications/initialized"})

        send({"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}})
        tools = [t["name"] for t in expect(2)["result"]["tools"]]
        print(f"tools ({len(tools)}): {', '.join(tools)}")
        for want in ("update_label", "delete_label", "create_label", "list_labels"):
            if want not in tools:
                print(f"FAIL: {want} missing from tools/list", file=sys.stderr); return 1

        # 1. update_label with zero editable fields → typed no_fields,
        #    no HTTP call (invalid_request envelope).
        doc = call(3, "update_label", {"owner": OWNER, "name": REPO, "label": PROBE})
        print(f"update_label(no fields) -> {json.dumps(doc)}")
        err = doc.get("error") or {}
        if err.get("code") != "invalid_request" or "no_fields" not in err.get("message", ""):
            print(f"FAIL: expected typed no_fields error, got: {doc}", file=sys.stderr); return 1

        # 2. delete_label for an unknown name → typed label_not_found,
        #    no DELETE issued.
        doc = call(4, "delete_label", {"owner": OWNER, "name": REPO, "label": "mcp-ghost-label-98765"})
        print(f"delete_label(unknown) -> {json.dumps(doc)}")
        err = doc.get("error") or {}
        if err.get("code") != "invalid_request" or "label_not_found" not in err.get("message", ""):
            print(f"FAIL: expected typed label_not_found error, got: {doc}", file=sys.stderr); return 1

        # 3. Round-trip: create → update (by name) → verify → delete → verify.
        # NB: create_label's C# parameter is camelCase `labelName` — the
        # MCP wire name is the C# parameter name verbatim (no naming
        # policy), which is why this tool is the odd camelCase one out.
        doc = call(5, "create_label", {"owner": OWNER, "name": REPO,
                                       "labelName": PROBE, "color": COLOR_CREATE})
        print(f"create_label -> {json.dumps(doc)}")
        if "error" in doc:
            print(f"FAIL: create_label errored: {doc['error']}", file=sys.stderr); return 1

        doc = call(6, "update_label", {"owner": OWNER, "name": REPO, "label": PROBE,
                                       "label_name": RENAMED, "color": COLOR_UPDATE})
        print(f"update_label(by name) -> {json.dumps(doc)}")
        if "error" in doc:
            print(f"FAIL: update_label errored: {doc['error']}", file=sys.stderr); return 1
        if doc.get("name") != RENAMED or doc.get("color") != COLOR_UPDATE:
            print(f"FAIL: updated label document wrong: {doc}", file=sys.stderr); return 1

        doc = call(7, "list_labels", {"owner": OWNER, "name": REPO})
        if "error" in doc:
            print(f"FAIL: list_labels errored: {doc['error']}", file=sys.stderr); return 1
        items = doc if isinstance(doc, list) else doc.get("items") or []
        by_name = {l.get("name"): l for l in items}
        if RENAMED not in by_name or by_name[RENAMED].get("color") != COLOR_UPDATE:
            print(f"FAIL: renamed label not confirmed in list_labels: {sorted(by_name)}", file=sys.stderr); return 1
        if PROBE in by_name:
            print(f"FAIL: original name still present after rename: {sorted(by_name)}", file=sys.stderr); return 1
        print(f"  rename confirmed: {RENAMED} color={COLOR_UPDATE}")

        doc = call(8, "delete_label", {"owner": OWNER, "name": REPO, "label": RENAMED})
        print(f"delete_label(by name) -> {json.dumps(doc)}")
        if "error" in doc:
            print(f"FAIL: delete_label errored: {doc['error']}", file=sys.stderr); return 1
        if doc.get("ok") is not True or doc.get("deleted") != RENAMED:
            print(f"FAIL: unexpected delete envelope: {doc}", file=sys.stderr); return 1

        doc = call(9, "list_labels", {"owner": OWNER, "name": REPO})
        if "error" in doc:
            print(f"FAIL: list_labels errored: {doc['error']}", file=sys.stderr); return 1
        items = doc if isinstance(doc, list) else doc.get("items") or []
        by_name = {l.get("name") for l in items}
        if RENAMED in by_name:
            print(f"FAIL: label still present after delete: {sorted(by_name)}", file=sys.stderr); return 1
        print(f"  delete confirmed: {RENAMED} gone")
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
