"""Stand-in for the T3LabRevit add-in: speaks the same line-JSON protocol on one port.

    python -I tests/mock_revit.py 49910

Tools: get_revit_context (read, echo), send_code_to_revit (experimental, echo), fail (isError result), busy (the add-in's
revit_busy refusal). Used by tests/smoke_bridge.py.

Review before apply (docs/review-before-apply.md), as the add-in does it on a two-wall model: health lists the capability
"dry_run"; set_parameter and delete_elements take dry_run (preview: nothing changes; changes, warnings, errors, effects,
can_apply, preview_token) and preview_token (apply once, or the stale_preview refusal with its reason); dry_run or
preview_token on another write tool answers dry_run_unsupported; user_edit is a change by the person in Revit; get_model
reads the model. The token is random and kept here with the tool, the argument hash (canonical() = ArgsHash.Canonical in
PreviewTokens.cs), the model and its change counter, single use, 15 minutes.

Delete guard (docs/delete-guard.md): door 1003 is hosted in wall 1002, so deleting 1002 deletes the door too. A delete that
takes elements the call did not name answers delete_needs_consent (nothing changed) unless allow_delete=true or a
preview_token applies a dry run that showed them.

After every write: a direct write answers model_changes (effects, changes, changes_total, deleted_other, verify) and an
apply by token answers verify; read_back gives current values by unique_id ("u-<id>"). Wall 1002 is joined: a Length set on it is put back at the commit, so verify is partial.

Wire protocol 1 as the add-in (Auth.cs): writes a random token to %APPDATA%/T3LabRevit/auth_token at start, answers health
without it with the short record (authorized: false) and refuses everything else with -32001 / unauthorized.
"""

import copy
import hashlib
import json
import os
import secrets
import socketserver
import sys
import threading
import time

READ = {"readOnlyHint": True}
TOKEN_FILE = os.path.join(os.environ.get("APPDATA") or os.path.expanduser("~"), "T3LabRevit", "auth_token")
TOKEN = secrets.token_hex(32)
TOOLS = [
    {"name": "get_revit_context", "description": "mock status", "inputSchema": {"type": "object", "properties": {}}, "annotations": READ},
    {"name": "set_parameter", "description": "mock write with review before apply", "annotations": {"readOnlyHint": False, "destructiveHint": False},
     "inputSchema": {"type": "object", "properties": {
         "element_ids": {"type": "array", "items": {"type": "integer"}, "description": "ids"},
         "values": {"type": "object", "description": "name -> value"},
         "dry_run": {"type": "boolean", "description": "preview"}, "preview_token": {"type": "string", "description": "apply"},
         "allow_delete": {"type": "boolean", "description": "delete guard"},
         "revit_document": {"type": "string", "description": "document"}}}},
    {"name": "delete_elements", "description": "mock delete with review before apply", "annotations": {"readOnlyHint": False, "destructiveHint": True},
     "inputSchema": {"type": "object", "required": ["element_ids"], "properties": {
         "element_ids": {"type": "array", "items": {"type": "integer"}, "description": "ids"},
         "dry_run": {"type": "boolean", "description": "preview"}, "preview_token": {"type": "string", "description": "apply"},
         "allow_delete": {"type": "boolean", "description": "delete guard"}}}},
    {"name": "user_edit", "description": "the person edits the model in Revit", "annotations": {"readOnlyHint": False},
     "inputSchema": {"type": "object", "properties": {}}},
    {"name": "get_model", "description": "the mock model", "annotations": READ, "inputSchema": {"type": "object", "properties": {}}},
    {"name": "read_back", "description": "current values by unique_id", "annotations": READ,
     "inputSchema": {"type": "object", "required": ["items"], "properties": {"items": {"type": "array", "description": "items"}}}},
    {"name": "send_code_to_revit", "description": "mock code", "inputSchema": {"type": "object", "properties": {}}, "annotations": {"readOnlyHint": False}},
    {"name": "fail", "description": "always fails", "inputSchema": {"type": "object", "properties": {}}, "annotations": READ},
    {"name": "busy", "description": "always busy", "inputSchema": {"type": "object", "properties": {}}, "annotations": READ},
    # for the command line: typed parameters + the document pin, rows, the Agent Cursors control
    {"name": "set_values", "description": "Set values. Typed parameters", "annotations": {"readOnlyHint": False},
     "inputSchema": {"type": "object", "required": ["element_ids"], "properties": {
         "element_ids": {"type": "array", "items": {"type": "integer"}, "description": "ids"},
         "value": {"type": "string", "description": "value"}, "dry_run": {"type": "boolean", "description": "preview"},
         "mode": {"type": "string", "enum": ["a", "b"], "description": "mode"},
         "revit_document": {"type": "string", "description": "document"}}}},
    {"name": "list_rows", "description": "Rows of things", "annotations": READ,
     "inputSchema": {"type": "object", "properties": {"limit": {"type": "integer", "description": "max"}}}},
    {"name": "agent_cursors", "description": "Agent Cursors bar", "annotations": {"readOnlyHint": False},
     "inputSchema": {"type": "object", "properties": {"action": {"type": "string", "enum": ["status", "on", "pause"], "description": "what"}}}},
]
# --------------------------------------------------------------------------- review before apply (the add-in's contract)

PREVIEW_TOOLS = ("set_parameter", "delete_elements")
IGNORED = ("dry_run", "preview_token", "revit_document", "allow_delete")
TTL_S = 15 * 60


def canonical(value, top=True):
    """= ArgsHash.Canonical (PreviewTokens.cs): keys lower-cased and sorted, nulls and the preview switches left out."""
    if isinstance(value, dict):
        items = {}
        for k, v in value.items():
            if v is None or (top and k.lower() in IGNORED):
                continue
            items[k.lower()] = v
        return "{" + ",".join(string(k) + ":" + canonical(items[k], False) for k in sorted(items)) + "}"
    if isinstance(value, (list, tuple)):
        return "[" + ",".join(canonical(v, False) for v in value) + "]"
    if value is True or value is False:
        return "true" if value else "false"
    if value is None:
        return "null"
    if isinstance(value, int):
        return str(value)
    if isinstance(value, float):
        return str(int(value)) if value.is_integer() else repr(value)
    return string(str(value))


def string(s):
    out = []
    for ch in s:
        if ch in '"\\':
            out.append("\\" + ch)
        elif ord(ch) < 0x20:
            out.append("\\u{:04x}".format(ord(ch)))
        else:
            out.append(ch)
    return '"' + "".join(out) + '"'


def args_hash(args):
    return hashlib.sha256(canonical(args).encode("utf-8")).hexdigest()


class Model:
    lock = threading.Lock()
    elements = {}
    changes = 0
    generation = secrets.token_hex(8)
    tokens = {}      # token -> (tool, hash, state, expires, rows)
    spent = {}       # token -> reason

    @classmethod
    def reset(cls):
        cls.elements = {1001: {"category": "Walls", "name": "Wall 1001", "params": {"Comments": None, "Mark": "W1"}},
                        1002: {"category": "Walls", "name": "Wall 1002", "params": {"Comments": "old", "Mark": "W2"}},
                        1003: {"category": "Doors", "name": "Door 1003", "params": {"Mark": "D1"}, "host": 1002}}

    @classmethod
    def state(cls):
        return "{}:{}".format(cls.generation, cls.changes)


Model.reset()


def coded(code, message, retryable, hint, **extra):
    body = dict({"error_code": code, "message": message, "retryable": retryable, "nothing_ran": True, "hint": hint}, **extra)
    return {"content": [{"type": "text", "text": json.dumps(body)}], "isError": True}


def ok(body):
    return {"content": [{"type": "text", "text": json.dumps(body)}]}


def plan(name, args):
    """What the call would do on the model: change rows, per-element errors, warnings, and whether Revit would roll it back."""
    rows, errors, warnings = [], [], []
    ids = [int(i) for i in args.get("element_ids") or []]
    values = args.get("values") or {}
    for i in ids:
        e = Model.elements.get(i)
        if e is None:
            errors.append({"elementId": i, "field": "exists" if name == "delete_elements" else next(iter(values), None), "message": "no such element"})
            continue
        base = {"elementId": i, "uniqueId": "u-{}".format(i), "category": e["category"], "name": e["name"]}
        if name == "delete_elements":
            rows.append(dict(base, field="exists", before=True, after=False))
            for d, de in sorted(Model.elements.items()):   # what Revit deletes with it (doors with their wall)
                if de.get("host") == i and d not in ids:
                    rows.append({"elementId": d, "uniqueId": "u-{}".format(d), "category": de["category"], "name": de["name"],
                                 "field": "exists", "before": True, "after": False})
        else:
            for k, v in values.items():
                rows.append(dict(base, field=k, before=e["params"].get(k), after=v))
    rolled_back = name == "set_parameter" and "Locked" in values
    if rolled_back:
        errors.append({"elementId": None, "field": "Locked", "message": "The parameter Locked is read-only."})
    marks = [i for i in ids if i in Model.elements] if name == "set_parameter" and isinstance(values.get("Mark"), str) else []
    if len(marks) > 1:
        warnings.append({"message": "Elements have duplicate Mark values.", "elementIds": marks})
    return rows, errors, warnings, rolled_back


def commit(name, rows):
    for r in rows:
        if name == "delete_elements":
            Model.elements.pop(r["elementId"], None)
        else:
            Model.elements[r["elementId"]]["params"][r["field"]] = r["after"]
    Model.changes += 1


def effects(name, rows):
    return {"created": 0, "modified": len(rows) if name == "set_parameter" else 0, "deleted": len(rows) if name == "delete_elements" else 0}


def land(name, rows):
    """What Revit does at the commit that the call did not: a joined wall keeps its length."""
    for r in rows:
        if name == "set_parameter" and r["elementId"] == 1002 and r["field"] == "Length":
            Model.elements[1002]["params"]["Length"] = r["before"]


def verify(rows):
    """= WriteCheck.Compare: each value read back after the commit."""
    checked, matched, mismatched = 0, 0, []
    for r in rows:
        if r["field"] == "modified":
            continue
        e = Model.elements.get(r["elementId"])
        if r["field"] == "exists":
            actual = e is not None
        elif e is None:
            actual = "(element no longer exists)"
        else:
            actual = e["params"].get(r["field"])
        checked += 1
        if actual == r["after"]:
            matched += 1
        elif len(mismatched) < 200:
            mismatched.append({"id": str(r["elementId"]), "uniqueId": r["uniqueId"], "field": r["field"],
                               "expected": r["after"], "actual": actual})
    outcome = "not_checked" if checked == 0 else "verified" if matched == checked else "partial"
    return {"checked": checked, "matched": matched, "mismatched": mismatched, "outcome": outcome}


def model_call(name, args):
    """A tools/call on the model, or None when the tool is not one of the model's."""
    args = dict(args or {})
    with Model.lock:
        tool = next((t for t in TOOLS if t["name"] == name), None)
        wants = args.get("dry_run") is True or "preview_token" in args
        if wants and name not in PREVIEW_TOOLS and tool and not tool["annotations"].get("readOnlyHint") \
                and "dry_run" not in tool["inputSchema"]["properties"]:
            return coded("dry_run_unsupported", "{} has no review before apply. Nothing was run.".format(name), False,
                         "Call it without dry_run / preview_token after the user agreed to the change.")
        if name == "user_edit":
            Model.elements[1002]["params"]["Comments"] = "edited in Revit"
            Model.changes += 1
            return ok({})
        if name == "read_back":
            out = []
            for it in args.get("items") or []:
                uid, field = it.get("unique_id"), it.get("field") or "exists"
                i = int(uid[2:]) if isinstance(uid, str) and uid.startswith("u-") and uid[2:].isdigit() else it.get("element_id")
                e = Model.elements.get(i)
                value = (e is not None) if field == "exists" else (e["params"].get(field) if e else None)
                out.append({"unique_id": uid, "element_id": i if e else None, "field": field, "exists": e is not None, "value": value})
            return ok({"items": out, "count": len(out)})
        if name == "get_model":
            return ok({"elements": {str(k): v for k, v in Model.elements.items()}, "changes": Model.changes})
        if name not in PREVIEW_TOOLS:
            return None
        rows, errors, warnings, rolled_back = plan(name, args)
        digest = args_hash(args)
        if args.get("dry_run") is True:
            can_apply = not rolled_back
            token = None
            if can_apply:
                token = "pv1:" + secrets.token_hex(32)
                Model.tokens[token] = (name, digest, Model.state(), time.time() + TTL_S, copy.deepcopy(rows))
            return ok({"dry_run": True, "tool": name, "changes": rows, "changes_total": len(rows), "warnings": warnings,
                       "errors": errors, "effects": effects(name, rows), "can_apply": can_apply, "preview_token": token,
                       "expires_in_s": TTL_S if token else None})
        token = args.get("preview_token")
        if token is not None:
            ticket = Model.tokens.pop(token, None)
            if ticket is None:
                reason = Model.spent.get(token, "unknown_token")
            else:
                Model.spent[token] = "already_used"
                tool_name, h, state, expires, rows_seen = ticket
                reason = ("expired" if time.time() > expires else "other_tool" if tool_name != name
                          else "arguments_changed" if h != digest else "model_changed" if state != Model.state() else None)
            if reason:
                return coded("stale_preview", "The model or the arguments changed since the preview of {} ({}). Nothing was changed."
                             .format(name, reason), True,
                             "Call the tool again with dry_run=true, show the new changes, then apply with the new preview_token.",
                             reason=reason)
        if rolled_back:
            return {"content": [{"type": "text", "text": "Revit rolled the change back, nothing was changed: The parameter Locked is read-only."}],
                    "isError": True}
        # the delete guard: what goes that the call did not name, and its preview did not show
        named = set(int(i) for i in args.get("element_ids") or [])
        reviewed = set(r["elementId"] for r in rows_seen if r["field"] == "exists" and r["after"] is False) if token is not None else set()
        hidden = [r for r in rows if r["field"] == "exists" and r["after"] is False and r["elementId"] not in named | reviewed]
        if hidden and args.get("allow_delete") is not True:
            by_cat = {}
            for r in hidden:
                by_cat[r["category"]] = by_cat.get(r["category"], 0) + 1
            return coded("delete_needs_consent", "{} would also delete {} element(s) that the call did not name. It was rolled back: "
                         "nothing was changed.".format(name, len(hidden)), True,
                         "Show the user what would be deleted; only if they agree, call again with allow_delete=true.",
                         deleted_total=len(hidden), rolled_back=True,
                         by_category=[{"category": k, "count": v} for k, v in sorted(by_cat.items(), key=lambda kv: (-kv[1], kv[0]))],
                         deleted=[{k: r[k] for k in ("elementId", "uniqueId", "category", "name")} for r in hidden])
        commit(name, rows)
        land(name, rows)
        body = {"set" if name == "set_parameter" else "deleted": len(rows)}
        if token is not None:
            body.update(applied_preview=True, changes=rows, changes_total=len(rows), errors=errors, warnings=warnings,
                        effects=effects(name, rows), verify=verify(rows))
        else:
            named_rows = [r for r in rows if r["elementId"] in named]
            body["model_changes"] = {"effects": effects(name, named_rows), "deleted_other": len(rows) - len(named_rows),
                                     "changes": rows[:200], "changes_total": len(rows), "verify": verify(named_rows)}
        return ok(body)


BUSY = {"error_code": "revit_busy", "message": "Revit is busy with another AI call (create_walls for Codex, 31 s so far). Nothing was run.",
        "retryable": True, "nothing_ran": True, "retry_after_s": 5, "ahead": 0,
        "running": {"agent": "ChatGPT", "tool": "create_walls", "running_s": 31.0, "state": "running"}}


class Handler(socketserver.StreamRequestHandler):
    def handle(self):
        for line in self.rfile:
            try:
                req = json.loads(line)
            except ValueError:
                return
            method, params = req.get("method"), req.get("params") or {}
            authorized = req.get("auth") == TOKEN
            if method == "health" and not authorized:
                result = {"app": "T3LabRevit", "version": "mock", "pid": os.getpid(), "port": self.server.server_address[1],
                          "protocol": 1, "auth_required": True, "authorized": False}
            elif not authorized:
                self.wfile.write((json.dumps({"id": req.get("id"), "error": {"code": -32001, "error_code": "unauthorized",
                                                                              "message": "Missing or wrong auth token."}}) + "\n").encode())
                continue
            elif method == "health":
                result = {"protocol": 1, "auth_required": True, "authorized": True,"app": "T3LabRevit", "version": "mock", "pid": os.getpid(), "port": self.server.server_address[1],
                          "revit": "mock 2026", "active_document": "mock.rvt", "calls": 0,
                          "queue": {"busy": False, "waiting": 0}, "capabilities": ["dry_run", "delete_guard", "write_verify"],
                          "preview": {"token_ttl_s": TTL_S, "tools": list(PREVIEW_TOOLS)}}
            elif method == "tools/list":
                result = {"tools": TOOLS}
            elif method == "tools/call":
                modelled = model_call(params.get("name"), params.get("arguments"))
                if modelled is not None:
                    result = modelled
                elif params.get("name") == "fail":
                    result = {"content": [{"type": "text", "text": "mock failure"}], "isError": True}
                elif params.get("name") == "list_rows":
                    rows = [{"id": 1, "name": "L1", "extra": "x"}, {"id": 2, "name": "L2", "extra": "y"}]
                    result = {"content": [{"type": "text", "text": json.dumps({"count": 2, "rows": rows})}]}
                elif params.get("name") == "busy":
                    result = {"content": [{"type": "text", "text": json.dumps(BUSY)}], "isError": True}
                else:
                    text = json.dumps({"echo": params.get("arguments"), "client": params.get("client"), "tool": params.get("name"),
                                       "lane": params.get("lane"), "queue_wait_s": params.get("queue_wait_s"),
                                       "big": "x" * int((params.get("arguments") or {}).get("big", 0))})
                    result = {"content": [{"type": "text", "text": text}]}
            else:
                self.wfile.write((json.dumps({"id": req.get("id"), "error": {"code": -32601, "message": "nope"}}) + "\n").encode())
                continue
            self.wfile.write((json.dumps({"id": req.get("id"), "result": result}) + "\n").encode())


if __name__ == "__main__":
    port = int(sys.argv[1])
    # as Auth.Start: the token file the bridge and T3Lab Harness read
    os.makedirs(os.path.dirname(TOKEN_FILE), exist_ok=True)
    with open(TOKEN_FILE, "w", encoding="utf-8") as f:
        f.write(TOKEN)
    with socketserver.ThreadingTCPServer(("127.0.0.1", port), Handler) as server:
        server.daemon_threads = True
        print("mock on", port, flush=True)
        server.serve_forever()
