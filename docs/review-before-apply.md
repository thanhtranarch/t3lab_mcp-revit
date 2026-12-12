# Review before apply (`dry_run` → `preview_token`)

A client (an AI app, or T3Lab Harness) can see exactly what a write would change, show it to the person, and then apply
exactly that, or nothing. Code: `src/T3LabRevit.Core/Preview.cs` (Revit side), `src/T3LabRevit.Core/PreviewTokens.cs`
(token store, argument hash, change counter; tested by `tests/preview_test`), `Rpc.Execute`. The bridge passes both
arguments through unchanged; `tests/mock_revit.py` implements the same contract without Revit.

## Wire protocol 1 (auth token)

The add-in answers anyone on 127.0.0.1, so every request line must carry its token:

```json
{"id": 1, "method": "tools/call", "params": {...}, "auth": "<64 hex>"}
```

- When the server starts, the add-in writes a random token (32 bytes, 64 hex) to `%APPDATA%\T3LabRevit\auth_token`
  (`src/T3LabRevit.Core/Auth.cs`). A Revit that starts while another T3LabRevit already answers on 48910–48918 keeps the
  token in the file (all Revit windows share it); otherwise it writes a new one. Clients read the file for every request
  (or again after `unauthorized`).
- `health` with the token: the full record plus `"protocol": 1, "auth_required": true, "authorized": true`,
  `"capabilities": ["dry_run"]` and `"preview": {...}`.
- `health` without it (or with a wrong one): only `app`, `version`, `pid`, `port`, `protocol`, `auth_required`,
  `"authorized": false`. Nothing about the model.
- Any other method without it: `{"id", "error": {"code": -32001, "error_code": "unauthorized", "message"}}`. Nothing ran.
- The bridge (`bridge/t3lab_revit_bridge.py`) and T3Lab Harness (`apps/core/src/hosts/client.ts`) send it; an add-in of
  protocol 0 (no `protocol` in health) ignores the field.
- The same contract as T3Lab CAD MCP (`%APPDATA%\T3LabCAD\auth_token`, ports 48900–48908).

## Which tools

The write tools registered with `preview: true` (19): `set_parameter`, `create_walls`, `create_floor`, `create_levels`,
`create_grids`, `place_family_instance`, `create_rooms`, `create_annotation`, `transform_elements`, `delete_elements`,
`join_geometry`, `split_element`, `rehost_to_level`, `rename_elements`, `tag_all_in_view`, `edit_text_notes`,
`place_line_based`, `set_element_workset`, `send_code_to_revit`. A write can have it when it runs in the call's own
transaction, or opens exactly one itself (`send_code_to_revit`, see [Python code](#python-code-send_code_to_revit)).

How a client finds out:

- **Per tool:** the tool's `inputSchema.properties` lists `dry_run` and `preview_token` (tools/list and
  `bridge/tools_snapshot.json`). This is the source of truth.
- **Add-in (wire `health`):** `"capabilities": ["dry_run", …]` and `"preview": {"token_ttl_s": 900, "tools": [...]}`.
  An add-in without review before apply (1.0.0) has no `capabilities`.
- **MCP `initialize` (bridge):** `capabilities.experimental["t3lab/reviewBeforeApply"]` =
  `{"version": 1, "preview_argument": "dry_run", "apply_argument": "preview_token", "health_capability": "dry_run", ...}`.

Other tools keep what they had: `purge_unused`, `schedule_roundtrip`, `manage_types action=delete` and
`manage_sheets action=delete` still have their own report-only `dry_run` (no token). `dry_run` or `preview_token` sent to
any other write tool is refused before anything runs (`dry_run_unsupported`), so a client that meant "preview" never
changes the model by mistake.

## 1. Preview: the tool's arguments plus `"dry_run": true`

The add-in runs the tool for real, in its own transaction inside a TransactionGroup (so Revit's checks and failure
processing happen as they would on apply), reads what changed, then rolls the group back. Nothing stays in the model or
the Undo list. The answer is the tool's own result (what the call would do) plus:

```json
{
  "dry_run": true,
  "tool": "set_parameter",
  "changes": [
    {"elementId": 1001, "uniqueId": "…", "category": "Walls", "name": "Basic Wall", "field": "Comments", "before": null, "after": "Checked"},
    {"elementId": 1002, "uniqueId": "…", "category": "Walls", "name": "Basic Wall", "field": "Unconnected Height", "before": 3000, "after": 3200, "unit": "mm"},
    {"elementId": 2001, "uniqueId": "…", "category": "Doors", "name": "M_Single", "field": "exists", "before": false, "after": true},
    {"elementId": 1501, "uniqueId": "…", "category": "Tags", "name": "…", "field": "exists", "before": true, "after": false}
  ],
  "changes_total": 4,
  "warnings": [{"message": "Elements have duplicate Mark values.", "elementIds": [1001, 1002]}],
  "errors": [{"elementId": 9, "field": "Comments", "message": "no such element"}],
  "effects": {"created": 1, "modified": 2, "deleted": 1},
  "can_apply": true,
  "preview_token": "pv1:<64 hex>",
  "expires_in_s": 900,
  "note": "Nothing was changed. …"
}
```

- `changes`: one row per element and field. `field` is a parameter name, `Name`, `Text` (text notes), `Location`, or
  `exists` for a created (`false → true`) or deleted (`true → false`) element, dependents included. Values are in tool
  units (mm, m², m³, degrees; `unit` says which); ids as names; yes/no as true/false. More than 2000 modified elements:
  the rest are rows with `field: "modified"` and no values. At most 5000 rows; `changes_total` counts all.
- Ids of **created** elements are provisional (the apply's answer has the real ones).
- `errors`: per-element failures the tool reports (the others still change), or one row with `elementId: null` when the
  whole call would fail or Revit would roll it back. Then `can_apply` is false and `preview_token` is null.
- `dry_run` wins over `preview_token` when both are sent (the token is then not used up).
- A preview changes nothing, so it is allowed while the user paused AI changes on the Agent Cursors bar.

## 2. Apply: the same tool, the same arguments, plus `"preview_token"`

The add-in redeems the token and runs the call once, as one Undo step. The answer is the tool's result plus
`"applied_preview": true`, `changes` (the reviewed rows; created elements with their real ids), `changes_total`,
`warnings`, `errors`, `effects` and `verify` (each reviewed value read back after the commit, see
[After every write](#after-every-write)).

The token is opaque (`pv1:` + 64 random hex), kept in memory by the add-in, and:

| Bound to / rule | Refused with `reason` |
|---|---|
| unknown (never issued, or Revit / the add-in restarted) | `unknown_token` |
| single use: applied, or refused once | `already_used` |
| lifetime 15 minutes (`token_ttl_s`) | `expired` |
| the same tool | `other_tool` |
| the same model (path, or title while never saved) | `other_document` |
| the same arguments: SHA-256 of the canonical JSON (keys lower-cased and sorted, nulls, `dry_run`, `preview_token` and `revit_document` left out) | `arguments_changed` |
| the model did not change since the preview | `model_changed` |

"Changed" is Revit's `DocumentChanged` event (every commit, undo and redo, by the person, another add-in or another AI
call), plus reload latest / synchronize with central. Closing the model (or Save As to another path) ends its tokens.

A refusal is an error result, and nothing ran:

```json
{"error_code": "stale_preview", "reason": "model_changed", "message": "'Tower.rvt' changed since the preview of set_parameter. Nothing was changed.",
 "retryable": true, "nothing_ran": true, "hint": "Call the tool again with dry_run=true, show the new changes, then apply with the new preview_token."}
```

```json
{"error_code": "dry_run_unsupported", "message": "manage_worksets has no review before apply (dry_run is not one of its arguments). Nothing was run.",
 "retryable": false, "nothing_ran": true, "hint": "Call it without dry_run / preview_token after the user agreed to the change."}
```

## 3. Without a token

A call without `dry_run` and `preview_token` runs as before (older clients keep working). The token is how a client
proves the person saw the change; the add-in does not require it.

## After every write

Every write that changes a model reports what it did and reads the model back after Revit committed it, so the agent can
say "done" only when the change really landed. Health lists `"write_verify"` in `capabilities`; the bridge's `initialize`
advertises `capabilities.experimental["t3lab/writeVerify"]`.

- **A write without a token** (and `send_code_to_revit`) adds `model_changes` to its answer:

  ```json
  {"model_changes": {"effects": {"created": 0, "modified": 1, "deleted": 0}, "deleted_other": 0,
                     "changes": [{"elementId": 1002, "uniqueId": "…", "category": "Walls", "name": "…", "field": "Comments", "before": "old", "after": "Checked"}],
                     "changes_total": 1,
                     "verify": {"checked": 1, "matched": 1, "mismatched": [], "outcome": "verified"}}}
  ```

  `changes` has the same rows as a preview, at most 200 (`changes_total` counts them all): created elements
  (`exists false → true`), each changed value of the `element_ids` the call names, the named elements it deleted
  (`exists true → false`), and other elements Revit changed as `field: "modified"` without values. `effects.deleted`
  counts the named elements; `deleted_other` counts what else went (joins, Revit's helpers). The delete guard has already
  refused a hidden delete of the user's elements unless `allow_delete` was given ([delete-guard.md](delete-guard.md)).
- **An apply by `preview_token`** adds `verify` next to its `changes`.

`verify` compares what the write meant to leave with the model after the commit:

| Write | Compared |
|---|---|
| apply by token | every reviewed value (`after` of each row; `exists false` for each delete) |
| without a token | the values the call changed on the named elements, read just before the commit (after a regeneration); the elements its result names in `element_ids` still exist, at the same `Location` |
| `send_code_to_revit` without a token | nothing (`not_checked`): there is no list of what the code meant to change. Dry-run it first, and the apply by token reads back what was reviewed |

```json
{"checked": 3, "matched": 2, "outcome": "partial",
 "mismatched": [{"id": "1001", "uniqueId": "…", "field": "Length", "expected": 4000, "actual": 3000}]}
```

`outcome`: `verified` = every checked value landed; `partial` = Revit changed or dropped something at the commit (a join
kept a wall's end, a constraint won, a created element was merged away); `not_checked` = nothing to compare.
`mismatched` lists at most 200; `checked` and `matched` count them all. Values are compared as the change rows show them
(tool units); a field that is missing counts as empty.

### When an apply times out: `read_back`

A client that sent `preview_token` and got no answer in time does not know whether the change landed (Revit may still be
running it, or have finished after the client gave up). `read_back` reads the current value of each reviewed row, found by
`uniqueId` (the same across sessions; `element_id` when there is none):

```json
{"items": [{"unique_id": "…-0001e3a9", "field": "Comments"}, {"unique_id": "…-0001e3aa", "field": "exists"}]}
→ {"items": [{"unique_id": "…-0001e3a9", "element_id": 1001, "field": "Comments", "exists": true, "value": "Checked"},
             {"unique_id": "…-0001e3aa", "element_id": null, "field": "exists", "exists": false, "value": false}], "count": 2}
```

Values come out as the change rows show them, so a row landed when `value` equals its `after`, and did not when it still
equals its `before`. It is a read: it waits behind a running apply in the add-in's queue, and changes nothing. At most 2000
items per call. Created elements cannot be read back this way (their preview ids were provisional).

## Deletes

A dry run lists every element the call deletes, dependents included (`exists true → false`). Applying its token deletes
those and nothing else: anything more is refused by the delete guard ([delete-guard.md](delete-guard.md)).

## Python code (`send_code_to_revit`)

`send_code_to_revit` runs code nobody has reviewed line by line, so it gets two things the other tools do not need.

**A static check before Revit runs it** (`src/T3LabRevit.Core/ScriptCheck.cs`, tested by `tests/preview_test`). The add-in
reads the code as text, after taking out comments (and, for names, the text inside strings), and refuses it before the call
is queued:

| `reason` | When | What to do |
|---|---|---|
| `own_transaction` | the code opens a `Transaction`, `SubTransaction` or `TransactionGroup` | remove it: with `transaction=true` the code already runs inside one (one Undo step, the delete guard, the dry run's roll back) |
| `network` | it imports `socket`, `urllib`, `http`, `requests`, `ssl`, `ftplib`, `smtplib`, `asyncio`, `websocket` (and the like), or uses `System.Net` (`WebClient`, `HttpClient`, `TcpClient` …) | fetch outside Revit and put what is needed in the code |
| `dynamic_code` | `exec`, `eval`, `compile`, `__import__` or `importlib` | write the code out plainly (these would hide the rest from the check) |
| `delete_undeclared` | `.Delete(` while the call does not say `risk: "destructive"` | say `risk: "destructive"`, dry-run, and let the person review the deletes |

```json
{"error_code": "script_refused", "reason": "network", "line": 3,
 "message": "send_code_to_revit refused this code: it imports socket, a network module (line 3). Nothing was run.",
 "retryable": false, "nothing_ran": true, "hint": "Code in Revit does not reach the network. Fetch what you need outside Revit and pass it in the code."}
```

`risk` is `write` (default) or `destructive`. Saying `destructive` does not let a delete through by itself: the delete
guard still refuses deletes nobody reviewed unless the call has `allow_delete` or applies a preview that listed them
([delete-guard.md](delete-guard.md)). `transaction=false` is for reading only: no transaction is open, and the code may not
open one.

**A dry run.** `dry_run: true` runs the code inside a `TransactionGroup`, lists what it changed like any other tool, and
rolls everything back; `preview_token` then runs the same code once more, as one Undo step, and reads back what was
reviewed. The token is bound to the code, `purpose`, `transaction` and `risk` (they are all in the argument hash) and to the
model's state, as for any tool. A roll back undoes the model only, so code that writes, moves or deletes files, starts a
process, saves, exports or synchronizes is not dry-run: it answers `dry_run_unsupported` (with `reason: "side_effect"` and
the line), and the client asks the person before running it without a preview.

The check is best effort. Code written to get around it (names built at run time with `getattr`, a module of the person's
that imports another) is not caught here. That is why `send_code_to_revit` stays in the `experimental` tier, and why every
call still goes through the delete guard and, in T3Lab Harness, through the person's review.

## Not verified inside Revit

CI builds every Revit year and runs `tests/preview_test` and `tests/smoke_bridge.py`, none with Revit. NEEDS VERIFICATION
in Revit: that `DocumentChanged` is raised for the transaction committed inside the TransactionGroup (the change list
relies on it; `element_ids` named in the call are compared even without it), that the roll back leaves no Undo entry, and
that the change list of each of the 19 tools reads well. For `send_code_to_revit`: that code run by IronPython inside the
TransactionGroup (with `transaction=true`, its one transaction inside the group) previews and rolls back like the other
tools, that a Python error inside a dry run comes back as `errors` with `can_apply: false`, and that the static check
passes the scripts people really send (no false refusals on common code). After every write: that reading the values inside the transaction
(after `Regenerate`) and again after the commit catches what Revit's failure handling and joins change, and that
`model_changes` stays fast on a write that touches thousands of elements. Wire protocol 1: that the token file is written at
Revit start and after Stop / Start, that a second Revit keeps it, and that the Add-Ins ribbon buttons still work (they call
`Entry` directly, not the socket).
The run inside Revit is [`revit-test-checklist.md`](revit-test-checklist.md); its results go in `docs/revit-test-results/`.
