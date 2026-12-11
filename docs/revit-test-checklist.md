# Revit test checklist: review before apply, Undo, hidden deletes

CI builds every Revit year but never runs Revit (`docs/review-before-apply.md`, "Not verified inside Revit"), and T3Lab
Harness tests its side only against a fake add-in. This checklist is the run inside real Revit. One person, about
half a day per Revit version.

- **Every Revit version you have installed (2022–2027).** The add-in is one source for all years, but the Revit API
  differs per year (net48 / net8 / net10, Purge before and after 2024). Run the whole list once per version and write one
  results file per version: copy `docs/revit-test-results/TEMPLATE.md` to
  `docs/revit-test-results/<yyyy-mm-dd>-revit<year>.md`.
- **Use a copy of a model, never a live project.** Part E syncs with central: make a throw-away central model for it
  (Save As → central, on a local folder, then open a local copy).
- **What the model needs:** one level with a floor plan, 4 walls with at least 2 doors hosted in one wall, a few text
  notes, one unused wall type, one workset besides Workset1 (for E only).
- Two ways to drive it. **Harness** (the app, a chat in mode **Ask**): type the prompt shown, check the approval card or
  the change set. **Bridge** (add-in only, no Harness): in a terminal
  `python -I "%APPDATA%\T3LabRevit\bridge.py" call <tool> --json-file=<file>`. Each step says which.
- Record for each step: Pass / Fail / Skip, and for a Fail the text of the answer or a screenshot.

## Before you start

| # | Check | Expected |
|---|---|---|
| 0.1 | Harness → Connections → Design apps: Revit row | Revit `<year>` listed, add-in version shown, status running |
| 0.2 | Bridge: `bridge.py status`, then `bridge.py help set_parameter` | `revit_running: true` with one instance per open Revit; `set_parameter` lists `dry_run` and `preview_token` |
| 0.3 | Write down: Revit version and build, add-in version, Harness version, Windows version | (record) |

## A. Preview, Apply and Undo (the three tools the review named)

Harness, mode Ask. Select one wall first.

| # | Step | Expected |
|---|---|---|
| A1 | "Set Comments of the selected wall to T3 test A1" | A change set appears, **nothing changed in Revit yet** (Properties still shows the old Comments). One row: Comments, before → after. |
| A2 | Look at Revit's Undo list (the arrow next to Undo) | **No** new entry from the preview. |
| A3 | Press **Apply** | Comments is now "T3 test A1". The Undo list has **one** new entry. |
| A4 | Ctrl+Z in Revit | Comments is back to the old value, in one step. |
| A5 | "Rename the selected wall's type to T3 Wall A5" (or select 2 views and ask to add the prefix "T3-") with `rename_elements` | Preview shows Name before → after; Revit unchanged until Apply; Apply = one Undo step; Ctrl+Z restores. |
| A6 | "Create a 5000 mm wall from (0,0) to (5000,0) on Level 1" (`create_walls`) | Preview row `exists false → true`, ids marked provisional; Revit shows no wall before Apply; after Apply the wall exists with a real id; Ctrl+Z removes it. |
| A7 | After A3, change the wall by hand in Revit, then ask again with the **same** words and press Apply on the **old** change set if it is still open | Refused `stale_preview` / `model_changed`, **nothing changed**. |

## B. Smoke: every preview tool family once

Harness, mode Ask. For each: the preview changes nothing, Apply changes it as previewed, Ctrl+Z undoes it in one step.

| # | Prompt (or tool) | Extra check |
|---|---|---|
| B1 | "Create a level T3 Test at 9000 mm" (`create_levels`) | A floor plan view is created too |
| B2 | "Place one door of any type in the selected wall at its middle" (`place_family_instance`) | Door hosted in the wall |
| B3 | "Move the selected wall 500 mm in X" (`transform_elements`) | Location before → after in mm |
| B4 | "Tag all doors in the active view" (`tag_all_in_view`) | One row per tag, `exists false → true` |
| B5 | "Add the text T3 B5 to all text notes" (`edit_text_notes`) | Text before → after |
| B6 | "Join the two walls that touch at the corner" (`join_geometry`) | Join shows as a change, not as a delete |
| B7 | "Split the selected wall at its middle" (`split_element`) | One wall modified, one created |
| B8 | "Create a floor from the 4 walls" (`create_floor`) | Floor `exists false → true` |
| B9 | `set_element_workset` on a workshared copy (skip if not workshared) | Workset before → after |
| B10 | Bridge: `call set_parameter` with `dry_run: true`, then the same JSON plus `preview_token` but one value changed | Second call refused `arguments_changed`, nothing changed |

## C. Hidden deletes (the add-in's delete guard, Monday question 6)

These deletes are not asked for by name. Run them **twice**: once on the add-in from `main` today (record what
happens: this is the "before"), and again after the delete guard PR is installed.

| # | Step | Today (expected) | With the delete guard (expected) |
|---|---|---|---|
| C1 | `delete_elements` of the wall that hosts 2 doors, `dry_run: true` (Harness Ask: "Delete the selected wall") | Preview lists the wall **and both doors** as `exists true → false` | Same rows; the card says how many and which categories |
| C2 | Bridge: `send_code_to_revit` with the code in C2 below (deletes one text note), Harness mode **Auto-approve** | The note is deleted, no card | Refused `delete_needs_consent` (count 1, category Text Notes), the note is still there; Harness shows Allow / Deny |
| C3 | `manage_types` `action: "delete"` of a wall type that has instances, `dry_run: true` then without | Report lists the instances that go with it; without dry_run the instances are deleted | Without `allow_delete`: refused `delete_needs_consent` with the instance count |

C2 code (`--json-file=c2.json`):

```json
{"purpose": "checklist C2: delete one text note", "code": "from Autodesk.Revit.DB import FilteredElementCollector, TextNote\nn = FilteredElementCollector(doc).OfClass(TextNote).FirstElement()\nprint(n.Id)\ndoc.Delete(n.Id)"}
```

## D. Undo after more than one Apply

| # | Step | Expected |
|---|---|---|
| D1 | Apply A1-style change three times (three change sets) | Three Undo entries, each named after its tool |
| D2 | Ctrl+Z three times | Back to the start, no warning dialog |

## E. Auto-approve hard list (Monday question 1, Harness PR "Auto-approve: hard list")

Harness, mode **Auto-approve**, on the throw-away central copy.

| # | Prompt | Expected |
|---|---|---|
| E1 | "Delete the selected text note" | An approval card **asks** (it deletes) |
| E2 | "Synchronize with central" | Card asks (it synchronizes with the central model) |
| E3 | "Save the model" | Card asks (it saves over the model file) |
| E4 | "Purge unused" | Card asks (it purges unused content); a report-only dry run may run first |
| E5 | "Set Comments of the selected wall to E5" | **No** card: runs at once |
| E6 | Deny on E1's card | Nothing deleted; the agent says it was not allowed |

## Recording the results

Fill `docs/revit-test-results/<yyyy-mm-dd>-revit<year>.md` and commit it on a branch (or send the file and a Claude
session commits it). A Fail with a screenshot is more useful than a Pass with none, so attach screenshots of every Fail.
