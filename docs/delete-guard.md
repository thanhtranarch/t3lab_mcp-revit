# Delete guard

A write may not delete elements nobody asked for. This holds for every client and every mode: a Harness in
Auto-approve, a script, another AI app. Source: `src/T3LabRevit.Core/DeleteGuard.cs` (Revit side) and
`src/T3LabRevit.Core/DeleteConsent.cs` (the rules, tested without Revit in `tests/preview_test`).

## What counts as asked

| Deleted element | Asked? |
|---|---|
| An id that `delete_elements` names in `element_ids` | yes |
| The types `manage_types action=delete` names, the sheets `manage_sheets action=delete` names, the material `manage_material action=delete` names, the group instance `manage_groups action=ungroup` names | yes |
| What `purge_unused` (not a dry run) deletes: unused is what it was asked to delete | yes |
| Anything a dry run showed (`exists true → false`), when the call applies that dry run's `preview_token` | yes (it was reviewed) |
| Doors and windows that go with a deleted wall, instances that go with a deleted type, the viewports on a deleted sheet, the views of a deleted level, anything `send_code_to_revit` deletes, anything another write deletes on the way | **no: a hidden delete** |

## What happens

Every write call that changes a model (the write tools, an apply by `preview_token`, `send_code_to_revit`) runs inside a
`TransactionGroup` while `DocumentChanged` collects the ids it deletes. When the call is done:

- **No hidden delete**, or the call has **`allow_delete: true`**: the group is assimilated. One Undo step, named as before
  (`T3Lab MCP · <tool title>`, or the `purpose` of `send_code_to_revit`).
- **A hidden delete without `allow_delete`**: the group is rolled back (nothing changed, no Undo entry) and the call answers:

```json
{
  "error_code": "delete_needs_consent",
  "message": "delete_elements would also delete 2 elements (2 Doors) that the call did not name. It was rolled back: nothing was changed.",
  "retryable": true,
  "nothing_ran": true,
  "rolled_back": true,
  "hint": "Nothing was changed. Show the user what would be deleted (deleted_total, by_category). ...",
  "deleted_total": 2,
  "by_category": [{"category": "Doors", "count": 2}],
  "deleted": [{"elementId": 312045, "uniqueId": "...", "category": "Doors", "name": "Single-Flush: 0915 x 2134mm"}]
}
```

`deleted` lists at most 200 elements; `deleted_total` counts them all. The client shows the user the count and the
categories and calls again with the same arguments plus `allow_delete: true` only if the user agrees. An AI should never
send `allow_delete` on its own (the bridge instructions say so).

**Revit's helpers.** Elements without a category (sketch planes and other internal elements) are not the user's. When a
write deleted only those, it runs once more without the group. `send_code_to_revit` (its code may write files or print)
and an apply by token (the token is spent) never run twice: they are refused instead, listing what went.

**A dry run** is not guarded: it is rolled back anyway and lists every delete in `changes`, dependents included.

## Arguments and capabilities

- `allow_delete` (boolean) is listed in the `inputSchema` of every write tool. Rpc takes it out before the tool runs, and
  it is not part of the preview token's argument hash (`ArgsHash.Ignored`), so a dry run without it and an apply with it
  match.
- `health` lists `"delete_guard"` in `capabilities`; the bridge's `initialize` advertises
  `experimental["t3lab/deleteGuard"]` (`allow_argument`, `refusal`). An older add-in lists neither and has no guard.

## Not verified inside Revit

CI builds every Revit year (2022–2027) and runs `tests/preview_test` and `tests/smoke_bridge.py` (the mock add-in does
the same as this guard), none with Revit. NEEDS VERIFICATION in Revit, on every installed version (checklist part C,
`docs/revit-test-checklist.md`):

- that `DocumentChanged` reports the deleted ids of a transaction committed inside the `TransactionGroup` (review before
  apply relies on the same);
- that `TransactionGroup.Assimilate` leaves one Undo step with the old name, and `RollBack` leaves none;
- that ordinary writes (move, join, split, rehost, create floor) delete no categorized element on the way, which would
  make them ask; if one does, that tool needs its own entry under "What counts as asked";
- that `send_code_to_revit` with `transaction=false` (reading only) still works inside the group. Code that saves or
  synchronizes inside the group will fail: use `manage_document` for that. Code that opens its own transaction is refused
  before it runs ([review-before-apply.md](review-before-apply.md#python-code-send_code_to_revit)).
