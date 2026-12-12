"""Smoke test for bridge/t3lab_revit_bridge.py without Revit.

    python -I tests/smoke_bridge.py

1. Revit down: initialize/ping work, tools/list falls back, a call returns the "not reachable" error.
2. Mock add-in up: live tools/list, a forwarded call (pin stripped, lane + queue deadline + session stamped),
   isError passthrough, revit_busy passthrough, result capping, list_revit_instances, the audit log.
4. The command line (bridge.py tools / help / call / cursors / status / verify): typed flags, --document, exit codes.
3. --tier=read --deny --agent: tools above the tier are hidden and refused before Revit (tier_denied / tool_denied).
5. Review before apply through the bridge (docs/review-before-apply.md, the mock does what the add-in does): initialize
   advertises it, dry_run changes nothing and returns a preview_token, apply by token once, stale_preview after a change in
   Revit / other arguments / a second use, dry_run_unsupported, the argument hash vector shared with tests/preview_test.
6. Delete guard (docs/delete-guard.md, the mock does what the add-in does): a delete that also takes a door it did not name
   answers delete_needs_consent and changes nothing; the preview shows the door and its token applies it; allow_delete=true
   applies it; allow_delete is not part of the argument hash.
Uses ports 49910-49912 and a temporary APPDATA so the real cache is not touched.
"""

import json
import os
import socket
import subprocess
import sys
import tempfile
import time

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
BRIDGE = os.path.join(ROOT, "bridge", "t3lab_revit_bridge.py")
MOCK = os.path.join(ROOT, "tests", "mock_revit.py")
PORT = 49911


class Client:
    def __init__(self, env, *args):
        self.proc = subprocess.Popen([sys.executable, "-I", BRIDGE] + list(args), stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                                     stderr=subprocess.DEVNULL, env=env)
        self.next_id = 0

    def request(self, method, params=None):
        self.next_id += 1
        msg = {"jsonrpc": "2.0", "id": self.next_id, "method": method}
        if params is not None:
            msg["params"] = params
        self.proc.stdin.write((json.dumps(msg) + "\n").encode())
        self.proc.stdin.flush()
        while True:
            reply = json.loads(self.proc.stdout.readline())
            if reply.get("id") == self.next_id:
                return reply

    def notify(self, method):
        self.proc.stdin.write((json.dumps({"jsonrpc": "2.0", "method": method}) + "\n").encode())
        self.proc.stdin.flush()

    def close(self):
        self.proc.stdin.close()
        self.proc.wait(10)


def check(label, condition, detail=""):
    print(("PASS " if condition else "FAIL ") + label + ("" if condition else "  -> " + str(detail)[:300]))
    if not condition:
        check.failed += 1


check.failed = 0


def main():
    appdata = tempfile.mkdtemp(prefix="t3labrevit_test_")
    # T3Lab (pyRevit) bridge variables must not reach this bridge (own prefix T3LABREVIT_)
    env = dict(os.environ, T3LABREVIT_PORT_RANGE="49910-49912", APPDATA=appdata, T3LAB_TIER="read", T3LAB_DENY="get_revit_context", T3LAB_AGENT="pyrevit")

    # 1. no Revit
    c = Client(env, "--tier=experimental")
    r = c.request("initialize", {"protocolVersion": "2025-06-18", "capabilities": {}, "clientInfo": {"name": "smoke", "version": "0"}})
    check("initialize", r["result"]["serverInfo"]["name"] == "t3lab-revit-mcp" and r["result"]["protocolVersion"] == "2025-06-18", r)
    preview = ((r["result"]["capabilities"].get("experimental") or {}).get("t3lab/reviewBeforeApply") or {})
    check("initialize advertises review before apply", preview.get("apply_argument") == "preview_token"
          and preview.get("health_capability") == "dry_run", r["result"]["capabilities"])
    guard = ((r["result"]["capabilities"].get("experimental") or {}).get("t3lab/deleteGuard") or {})
    verify_info = ((r["result"]["capabilities"].get("experimental") or {}).get("t3lab/writeVerify") or {})
    check("initialize advertises the read-back after every write", verify_info.get("health_capability") == "write_verify"
          and verify_info.get("direct_write_key") == "model_changes", r["result"]["capabilities"])
    check("initialize advertises the delete guard", guard.get("allow_argument") == "allow_delete"
          and guard.get("refusal") == "delete_needs_consent", r["result"]["capabilities"])
    c.notify("notifications/initialized")
    check("ping", c.request("ping")["result"] == {})
    tools = [t["name"] for t in c.request("tools/list")["result"]["tools"]]
    check("tools/list offline has local tools", "list_revit_instances" in tools, tools)
    with open(os.path.join(ROOT, "bridge", "tools_snapshot.json"), encoding="utf-8") as f:
        snapshot = [t["name"] for t in json.load(f)["tools"]]
    check("tools/list offline = shipped snapshot ({} tools)".format(len(snapshot)),
          all(n in tools for n in snapshot) and len(set(snapshot)) == len(snapshot), tools)
    r = c.request("tools/call", {"name": "get_revit_context", "arguments": {}})["result"]
    check("call offline -> not reachable", r.get("isError") and "not reachable" in r["content"][0]["text"], r)
    check("unknown method", "error" in c.request("nope/nope"))
    c.close()

    # 2. mock add-in
    mock = subprocess.Popen([sys.executable, "-I", MOCK, str(PORT)], stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, env=env)
    mock.stdout.readline()
    try:
        c = Client(env)
        c.request("initialize", {"protocolVersion": "2099-01-01", "capabilities": {}, "clientInfo": {"name": "Claude Code", "version": "2.1"}})
        tools = [t["name"] for t in c.request("tools/list")["result"]["tools"]]
        check("tools/list live", "get_revit_context" in tools and "switch_revit_instance" in tools, tools)
        check("cache written", os.path.exists(os.path.join(appdata, "T3LabRevit", "tools_cache.json")))
        r = c.request("tools/call", {"name": "get_revit_context", "arguments": {"a": 1, "revit_port": PORT}})["result"]
        reply = json.loads(r["content"][0]["text"])
        echo = reply["echo"]
        check("forwarded call, pin stripped", echo == {"a": 1}, echo)
        client = reply["client"] or {}
        check("clientInfo + session forwarded for Agent Cursors",
              client.get("name") == "Claude Code" and client.get("version") == "2.1" and client.get("session", "").isdigit(), client)
        check("lane + queue deadline stamped", reply["lane"] == "person" and reply["queue_wait_s"] == 45.0, reply)
        r = c.request("tools/call", {"name": "fail", "arguments": {}})["result"]
        check("isError passthrough", r.get("isError") is True, r)
        r = c.request("tools/call", {"name": "busy", "arguments": {}})["result"]
        body = json.loads(r["content"][0]["text"])
        check("revit_busy passthrough", r.get("isError") and body["error_code"] == "revit_busy" and body["nothing_ran"], r)
        check("default tier trusted: write tools listed, send_code_to_revit hidden, T3LAB_* of T3Lab pyRevit ignored", "set_parameter" in tools and "send_code_to_revit" not in tools and "get_revit_context" in tools, tools)
        r = c.request("tools/call", {"name": "get_revit_context", "arguments": {"big": 200000}})["result"]
        check("large result capped", "[truncated" in r["content"][0]["text"] and len(r["content"][0]["text"]) < 100000)
        r = c.request("tools/call", {"name": "list_revit_instances", "arguments": {}})["result"]
        inst = json.loads(r["content"][0]["text"])["instances"]
        check("list_revit_instances", len(inst) == 1 and inst[0]["port"] == PORT and inst[0]["current"], inst)
        c.close()
        audit_dir = os.path.join(appdata, "T3LabRevit", "audit")
        lines = []
        for name in os.listdir(audit_dir) if os.path.isdir(audit_dir) else []:
            with open(os.path.join(audit_dir, name), encoding="utf-8") as f:
                lines += [json.loads(x) for x in f if x.strip()]
        codes = {(x["tool"], x["error_code"]) for x in lines}
        check("audit log: one line per add-in call, error codes, no arguments",
              ("get_revit_context", None) in codes and ("busy", "revit_busy") in codes and ("fail", "error") in codes
              and all("arguments" not in x for x in lines) and all(x["tool"] != "list_revit_instances" for x in lines), lines)

        act = os.path.join(appdata, "T3LabRevit", "activity.jsonl")
        steps = [json.loads(x) for x in open(act, encoding="utf-8")] if os.path.isfile(act) else []
        ends = [x for x in steps if x["phase"] == "end"]
        check("activity log (T3Lab Agent Bar): a start and an end per call, host, kind, no arguments",
              len(ends) == sum(1 for x in steps if x["phase"] == "start") and ends and all(x["host"] == "Revit" for x in steps)
              and any(x["tool"] == "busy" and x["error_code"] == "revit_busy" for x in ends) and all("arguments" not in x for x in steps), steps[-4:])
        bar = subprocess.run([sys.executable, "-I", os.path.join(ROOT, "bridge", "t3lab_agent_bar.py"), "--dump"], env=env,
                             capture_output=True, text=True)
        view = json.loads(bar.stdout)
        check("Agent Bar --dump: every Revit step in RECENT", view["hosts"] == ["Revit"] and len(view["recent"]) == len(ends), bar.stdout[:300])

        # 3. tier read + deny + agent name
        c = Client(env, "--tier=read", "--deny=fail", "--agent=Night bot", "--lane=auto", "--queue-wait=12", "--audit=0")
        c.request("initialize", {"protocolVersion": "2025-06-18", "capabilities": {}, "clientInfo": {"name": "openclaw", "version": "1"}})
        tools = [t["name"] for t in c.request("tools/list")["result"]["tools"]]
        check("tier read hides trusted + experimental + denied",
              "get_revit_context" in tools and "set_parameter" not in tools and "send_code_to_revit" not in tools and "fail" not in tools, tools)
        for tool, code in (("set_parameter", "tier_denied"), ("send_code_to_revit", "tier_denied"), ("fail", "tool_denied")):
            r = c.request("tools/call", {"name": tool, "arguments": {}})["result"]
            body = json.loads(r["content"][0]["text"])
            check("{} refused before Revit ({})".format(tool, code), r.get("isError") and body["error_code"] == code
                  and body["nothing_ran"] and body["retryable"] is False, body)
        r = c.request("tools/call", {"name": "get_revit_context", "arguments": {}})["result"]
        reply = json.loads(r["content"][0]["text"])
        check("--agent / --lane / --queue-wait forwarded", reply["client"]["name"] == "Night bot" and reply["lane"] == "auto"
              and reply["queue_wait_s"] == 12.0, reply)
        c.close()

        # 4. the command line: same tools, typed flags, the document pin, exit codes
        def cli(*args):
            r = subprocess.run([sys.executable, "-I", BRIDGE] + list(args), capture_output=True, text=True, encoding="utf-8", env=env, timeout=60)   # the bridge writes UTF-8; Windows would decode with the code page
            return r.returncode, r.stdout

        code, out = cli("tools", "values")
        check("cli tools: match first, * = takes the document", code == 0 and out.splitlines()[0].startswith("set_values") and "*" in out.splitlines()[0], out)
        code, out = cli("help", "set_values")
        check("cli help: typed parameters, required, choices, --document", code == 0 and "--element_ids" in out and "(required)" in out
              and "one of a|b" in out and "--document=" in out, out)
        code, out = cli("call", "set_values", "--element-ids=1,2", "--value=x", "--dry-run", "--mode=b", "--document=Other", "--out=compact")
        reply = json.loads(out.strip().splitlines()[-1]) if out.strip() else {}
        echo = reply.get("echo") or {}
        check("cli call: typed flags + pin forwarded, client cli", code == 0 and echo.get("element_ids") == [1, 2] and echo.get("dry_run") is True
              and echo.get("mode") == "b" and echo.get("revit_document") == "Other" and (reply.get("client") or {}).get("name") == "cli", out)
        code, out = cli("call", "set_values", "--value=x")
        check("cli call: missing required -> exit 2, nothing ran", code == 2 and "element_ids" in out and "bad_arguments" in out, (code, out))
        code, out = cli("call", "set_values", "--elemnt_ids=1")
        check("cli call: misspelled -> did you mean", code == 2 and "Did you mean --element_ids" in out, (code, out))
        code, out = cli("call", "set_values", "--element_ids=1", "--mode=z")
        check("cli call: not a choice -> exit 2", code == 2 and "not one of" in out, (code, out))
        code, out = cli("call", "set_values", "--element_ids=1", "--value=Tri?n khai ph??ng ?n")
        check("cli call: ? in place of letters (shell code page) -> exit 2, nothing ran", code == 2 and "--value" in out
              and "json-file" in out and "bad_arguments" in out, (code, out))
        code, out = cli("call", "set_values", "--element_ids=1", "--value=Triển khai phương án?", "--out=compact")
        reply = json.loads(out.strip().splitlines()[-1]) if out.strip() else {}
        check("cli call: real Vietnamese text and a plain ? go through", code == 0
              and (reply.get("echo") or {}).get("value") == "Triển khai phương án?", (code, out))
        lost = os.path.join(tempfile.mkdtemp(prefix="t3lab_args_"), "args.json")
        with open(lost, "w", encoding="utf-8") as f:
            json.dump({"element_ids": [1], "value": "a?b"}, f)
        code, out = cli("call", "set_values", "--json-file=" + lost)
        check("cli call: --json-file is not checked for ?", code == 0, (code, out))
        code, out = cli("call", "list_rows", "--out=tsv", "--pick=id,name")
        check("cli tsv: header once, one row per item, picked columns", code == 0 and out.strip().splitlines() == ["id\tname", "1\tL1", "2\tL2"], out)
        code, out = cli("call", "busy")
        check("cli call: tool refusal -> exit 1 with error_code", code == 1 and "error_code" in out, (code, out))
        code, out = cli("cursors")
        check("cli cursors -> agent_cursors status", code == 0 and json.loads(out)["echo"] == {"action": "status"}, out)
        code, out = cli("cursors", "off")
        check("cli cursors off is the user's -> exit 2", code == 2, (code, out))
        code, out = cli("status")
        check("cli status: instance + options", code == 0 and json.loads(out)["instances"][0]["port"] == PORT, out)
        code, out = cli("frobnicate")
        check("cli unknown command -> help, exit 2", code == 2 and "Commands" in out, (code, out))
        folder = tempfile.mkdtemp(prefix="t3lab_verify_")
        with open(os.path.join(folder, "a.pdf"), "wb") as f:
            f.write(b"%PDF-1.7 ...")
        with open(os.path.join(folder, "b.dwg"), "wb") as f:
            f.write(b"AC1032....")
        code, out = cli("verify", folder, "--expect=2")
        check("cli verify: good exports -> exit 0", code == 0 and json.loads(out)["ok"] == 2, out)
        with open(os.path.join(folder, "c.pdf"), "wb") as f:
            f.write(b"")
        with open(os.path.join(folder, "d.dwg"), "wb") as f:
            f.write(b"not a drawing")
        code, out = cli("verify", folder, "--ext=pdf,dwg")
        problems = {os.path.basename(x["path"]): x["problem"] for x in json.loads(out)["failed"]}
        check("cli verify: empty and wrong header found -> exit 1", code == 1 and problems.get("c.pdf") == "empty"
              and "does not start like" in problems.get("d.dwg", ""), out)

        wire_protocol_1(env, appdata)
        review_before_apply(env, cli)
    finally:
        mock.terminate()

    print("\n{} failure(s)".format(check.failed))
    sys.exit(1 if check.failed else 0)


def wire(port, method, params=None, auth=None):
    """One raw request to the (mock) add-in, as T3Lab Harness sends it."""
    msg = {"id": 7, "method": method}
    if params is not None:
        msg["params"] = params
    if auth:
        msg["auth"] = auth
    with socket.create_connection(("127.0.0.1", port), timeout=5) as sock:
        sock.sendall((json.dumps(msg) + "\n").encode())
        return json.loads(sock.makefile("rb").readline())


def wire_protocol_1(env, appdata):
    """The auth token (Auth.cs, docs/review-before-apply.md "Wire protocol 1"): the add-in refuses a caller without it."""
    token_file = os.path.join(appdata, "T3LabRevit", "auth_token")
    with open(token_file, encoding="utf-8") as f:
        token = f.read().strip()
    h = wire(PORT, "health")["result"]
    check("health without token: short record, protocol 1, authorized false, nothing about the model",
          h["app"] == "T3LabRevit" and h["protocol"] == 1 and h["auth_required"] and h["authorized"] is False
          and "capabilities" not in h and "active_document" not in h, h)
    r = wire(PORT, "tools/list")
    check("tools/list without token refused (-32001 unauthorized)", r.get("error", {}).get("code") == -32001
          and r["error"].get("error_code") == "unauthorized", r)
    r = wire(PORT, "tools/call", {"name": "get_revit_context", "arguments": {}}, auth="0" * 64)
    check("wrong token refused", (r.get("error") or {}).get("error_code") == "unauthorized", r)
    h = wire(PORT, "health", auth=token)["result"]
    check("health with token: authorized, capabilities dry_run", h["authorized"] is True and "dry_run" in h["capabilities"], h)
    c = Client(env)
    c.request("initialize", {"protocolVersion": "2025-06-18", "capabilities": {}, "clientInfo": {"name": "smoke", "version": "0"}})
    r = c.request("tools/call", {"name": "get_revit_context", "arguments": {}})["result"]
    check("bridge sends the token (call accepted)", not r.get("isError") and json.loads(r["content"][0]["text"])["tool"] == "get_revit_context", r)
    try:
        with open(token_file, "w", encoding="utf-8") as f:
            f.write("f" * 64)
        r = c.request("tools/call", {"name": "get_revit_context", "arguments": {}})["result"]
        body = json.loads(r["content"][0]["text"]) if r.get("isError") else {}
        check("token file wrong -> unauthorized, nothing ran", body.get("error_code") == "unauthorized" and body.get("nothing_ran"), r)
    finally:
        with open(token_file, "w", encoding="utf-8") as f:
            f.write(token)
    r = c.request("tools/call", {"name": "get_revit_context", "arguments": {}})["result"]
    check("token file read again for every request", not r.get("isError"), r)
    c.close()


def review_before_apply(env, cli):
    sys.path.insert(0, os.path.join(ROOT, "tests"))
    import mock_revit
    check("argument hash: shared vector (= tests/preview_test, ArgsHash in PreviewTokens.cs)",
          mock_revit.args_hash({"element_ids": [1001, 1002], "values": {"Comments": "Checked", "Mark": "A"}, "dry_run": True})
          == "8d010fd71c02f51297eaaae603596d356888053d4392326e37ed852c862a16d6")

    code, out = cli("status")
    inst = json.loads(out)["instances"][0] if code == 0 else {}
    check("health lists the capability dry_run and the preview tools", "dry_run" in (inst.get("capabilities") or [])
          and "set_parameter" in (inst.get("preview") or {}).get("tools", []), out)

    c = Client(env, "--tier=experimental")
    c.request("initialize", {"protocolVersion": "2025-06-18", "capabilities": {}, "clientInfo": {"name": "Harness", "version": "1"}})
    listed = {t["name"]: t for t in c.request("tools/list")["result"]["tools"]}
    props = listed["set_parameter"]["inputSchema"]["properties"]
    check("a previewable tool lists dry_run and preview_token", "dry_run" in props and "preview_token" in props, props)

    def call(name, args):
        r = c.request("tools/call", {"name": name, "arguments": args})["result"]
        return r, json.loads(r["content"][0]["text"]) if r.get("content") else {}

    def model():
        return call("get_model", {})[1]

    args = {"element_ids": [1001, 1002], "values": {"Comments": "Checked"}}
    before = model()
    r, p = call("set_parameter", dict(args, dry_run=True))
    token = p.get("preview_token") or ""
    check("dry run: changes before / after, can_apply, a pv1 token, model unchanged",
          not r.get("isError") and p.get("dry_run") is True and p.get("can_apply") is True and token.startswith("pv1:") and len(token) == 68
          and [(x["elementId"], x["field"], x["before"], x["after"]) for x in p["changes"]] == [(1001, "Comments", None, "Checked"), (1002, "Comments", "old", "Checked")]
          and model() == before, p)
    r, a = call("set_parameter", dict(args, preview_token=token))
    check("apply by token: once, applied_preview, the model changed", not r.get("isError") and a.get("applied_preview") is True
          and model()["elements"]["1002"]["params"]["Comments"] == "Checked", a)
    r, a = call("set_parameter", dict(args, preview_token=token))
    check("token is single use: stale_preview already_used, nothing ran", r.get("isError") and a.get("error_code") == "stale_preview"
          and a.get("reason") == "already_used" and a.get("nothing_ran") is True, a)

    args = {"element_ids": [1002], "values": {"Mark": "Z"}}
    _, p = call("set_parameter", dict(args, dry_run=True))
    call("user_edit", {})
    state = model()
    r, a = call("set_parameter", dict(args, preview_token=p["preview_token"]))
    check("the model changed in Revit since the preview: stale_preview model_changed, nothing ran",
          r.get("isError") and a.get("error_code") == "stale_preview" and a.get("reason") == "model_changed" and model() == state, a)

    _, p = call("set_parameter", dict(args, dry_run=True))
    r, a = call("set_parameter", {"element_ids": [1001], "values": {"Mark": "Z"}, "preview_token": p["preview_token"]})
    check("other arguments than the preview: stale_preview arguments_changed", a.get("reason") == "arguments_changed", a)

    _, p = call("set_parameter", dict(args, dry_run=True, revit_document="mock.rvt"))
    r, a = call("set_parameter", dict(args, values={"MARK": "Z"}, preview_token=p["preview_token"]))
    check("same arguments (key case, document pin left out of the hash): applied", a.get("applied_preview") is True, a)

    r, p = call("set_parameter", {"element_ids": [1001], "values": {"Locked": 1}, "dry_run": True})
    check("a change Revit would roll back: can_apply false, no token, errors", p.get("can_apply") is False and p.get("preview_token") is None
          and any(e["field"] == "Locked" for e in p.get("errors", [])), p)

    r, p = call("delete_elements", {"element_ids": [1001], "dry_run": True})
    check("delete preview: exists true -> false, effects.deleted", p.get("effects", {}).get("deleted") == 1
          and p["changes"][0]["field"] == "exists" and "1001" in model()["elements"], p)
    r, a = call("delete_elements", {"element_ids": [1001], "preview_token": p["preview_token"]})
    check("delete applied by token", a.get("applied_preview") is True and "1001" not in model()["elements"], a)

    r, a = call("send_code_to_revit", {"code": "x", "dry_run": True})
    check("dry_run on a write tool without review before apply: dry_run_unsupported, nothing ran",
          r.get("isError") and a.get("error_code") == "dry_run_unsupported" and a.get("nothing_ran") is True, a)
    r, a = call("set_parameter", {"element_ids": [1002], "values": {"Comments": "direct"}})
    check("without dry_run / preview_token a write runs as before (older clients)", not r.get("isError")
          and model()["elements"]["1002"]["params"]["Comments"] == "direct", a)
    mc = a.get("model_changes") or {}
    check("a direct write answers model_changes: effects, the changed value, verify verified",
          mc.get("effects") == {"created": 0, "modified": 1, "deleted": 0} and mc.get("deleted_other") == 0
          and [(x["elementId"], x["field"], x["before"], x["after"]) for x in mc.get("changes", [])] == [(1002, "Comments", "edited in Revit", "direct")]
          and mc.get("verify", {}).get("outcome") == "verified" and mc["verify"].get("checked") == 1, a)
    r, a = call("set_parameter", {"element_ids": [1002], "values": {"Length": 4000}})
    v = (a.get("model_changes") or {}).get("verify") or {}
    check("a value Revit put back at the commit (joined wall): verify partial, with expected and actual",
          not r.get("isError") and v.get("outcome") == "partial" and v.get("matched") == 0
          and v.get("mismatched") == [{"id": "1002", "uniqueId": "u-1002", "field": "Length", "expected": 4000, "actual": None}], a)
    _, p = call("set_parameter", {"element_ids": [1002], "values": {"Mark": "W2b"}, "dry_run": True})
    r, a = call("set_parameter", {"element_ids": [1002], "values": {"Mark": "W2b"}, "preview_token": p["preview_token"]})
    check("an apply by token reads back what was reviewed: verify verified", a.get("verify", {}).get("outcome") == "verified"
          and a["verify"].get("checked") == 1, a)
    r, rb = call("read_back", {"items": [{"unique_id": "u-1002", "field": "Mark"}, {"unique_id": "u-1001", "field": "exists"},
                                         {"unique_id": "u-1002", "field": "Nope"}]})
    check("read_back: current values by unique_id, a deleted element does not exist, an unknown field is null",
          not r.get("isError") and [(x["field"], x["exists"], x["value"]) for x in rb.get("items", [])]
          == [("Mark", True, "W2b"), ("exists", False, False), ("Nope", True, None)], rb)

    # 6 delete guard: door 1003 is hosted in wall 1002
    check("every write tool lists allow_delete", "allow_delete" in listed["delete_elements"]["inputSchema"]["properties"], listed["delete_elements"])
    check("allow_delete is not part of the argument hash",
          mock_revit.args_hash({"element_ids": [1002], "allow_delete": True}) == mock_revit.args_hash({"element_ids": [1002]}))
    state = model()
    r, a = call("delete_elements", {"element_ids": [1002]})
    check("a delete that takes a door it did not name: delete_needs_consent, rolled back, count and category, nothing changed",
          r.get("isError") and a.get("error_code") == "delete_needs_consent" and a.get("nothing_ran") is True and a.get("rolled_back") is True
          and a.get("deleted_total") == 1 and a.get("by_category") == [{"category": "Doors", "count": 1}]
          and [d["elementId"] for d in a.get("deleted", [])] == [1003] and model() == state, a)
    r, p = call("delete_elements", {"element_ids": [1002], "dry_run": True})
    check("its preview lists the door too", sorted(x["elementId"] for x in p.get("changes", [])) == [1002, 1003] and model() == state, p)
    r, a = call("delete_elements", {"element_ids": [1002], "preview_token": p["preview_token"], "allow_delete": True})
    check("a token applies what its preview showed, door included (allow_delete does not change the hash)",
          a.get("applied_preview") is True and "1002" not in model()["elements"] and "1003" not in model()["elements"], a)
    c.close()
    c.close()


if __name__ == "__main__":
    main()
