# T3Lab Revit MCP

> [!IMPORTANT]
> **This repository moved to [t3lab_mcp](https://github.com/thanhtranarch/t3lab_mcp), folder [`hosts/revit`](https://github.com/thanhtranarch/t3lab_mcp/tree/main/hosts/revit).** 1.3.0 is the last
> release here; new versions, issues and pull requests are there. An installed 1.2.4 gets 1.3.0 with its **Update** button.
> New install, every T3Lab MCP at once, in PowerShell:
>
> ```powershell
> irm https://github.com/thanhtranarch/t3lab_mcp/releases/latest/download/install.ps1 | iex
> ```

A Revit add-in (2022 → 2027) that lets **Claude Desktop, Claude Code, Codex (ChatGPT), Cursor, VS Code Copilot, Gemini CLI,
Antigravity and Windsurf** read and change **the model open in Revit** over MCP. **Agent Cursors** show what each AI app
is doing (a bar plus cursors on the view), and **Pause** stops every change.

No pyRevit, no admin rights, no .NET SDK needed. Based on the MCP and Agent Cursors of
[t3lab-revit-api](https://github.com/thanhtranarch/t3lab-revit-api).

```
AI app ──stdio MCP──> bridge.py (%APPDATA%\T3LabRevit) ──TCP 127.0.0.1:48910-48918──> T3LabRevit add-in in Revit
```

| | |
|---|---|
| Supported | Revit 2022–2027 |
| MCP server | `t3lab-revit-mcp` |
| Ports | 48910–48918 |
| Data folder | `%APPDATA%\T3LabRevit` |
| Environment variables | `T3LABREVIT_*` |
| Units | mm, m², m³, degrees; elements by integer id |
| Tools | 70 (68 in Revit, 2 in the bridge) |

Part of the T3Lab MCP family. All five share one bridge design, MCP Connection, the T3Lab Agent Bar and version 1.2.4:

| App | Repository | How it reaches the app |
|---|---|---|
| Revit 2022–2027 | **this repository** | add-in |
| AutoCAD and Civil 3D 2022–2027 | [t3lab_mcp-cad](https://github.com/thanhtranarch/t3lab_mcp-cad) | add-in |
| SketchUp 2021–2026 | [t3lab_mcp-sketchup](https://github.com/thanhtranarch/t3lab_mcp-sketchup) | Ruby extension |
| Archicad 25+ | [t3lab_mcp-archicad](https://github.com/thanhtranarch/t3lab_mcp-archicad) | Archicad's JSON API + Tapir |
| Tekla Structures 2023–2026 | [t3lab_mcp-tekla](https://github.com/thanhtranarch/t3lab_mcp-tekla) | agent process (Tekla Open API) |

## What AI apps can do

- **Read:** query elements (filter by category, class, view, level, type, name, parameter; group and page), every parameter
  of an element, types, levels and grids, the selection, a model health check, warnings; render a view as an image for the AI to look at.
- **Model:** walls, floors, ceilings, levels, grids, rooms, family instances (doors and windows find their wall), beams and braces;
  set parameters in bulk, move / copy / rotate / mirror, split, join, rehost to another level, rename, delete, purge.
- **Views and sheets:** create views, view templates, filters and graphics; sheets, views on sheets, schedules, revisions, tags and annotation.
- **Model management:** worksets, links (.rvt and CAD), groups, materials, project parameters, types, data stored in the model,
  copy from another open model.
- **Files:** open, save, save as, sync with central, close, new; work in any open model, also one opened in the background.
- **Export:** PDF (one file or one per sheet), DWG, IFC; schedules and room data to CSV, and back from Excel.
- **Python:** `send_code_to_revit` runs IronPython 3.4 with the full Revit API, for anything no tool covers.

## Install

Pick one of three ways.

**1 · One command (recommended).** Windows key → type `PowerShell` → Enter → paste this line → Enter:

```powershell
irm https://raw.githubusercontent.com/thanhtranarch/t3lab_mcp-revit/main/install.ps1 | iex
```

**2 · From the zip.** Download **`T3LabRevitMCP.zip`** from the [latest release](https://github.com/thanhtranarch/t3lab_mcp-revit/releases/latest),
right-click → **Extract All**, double-click **`Install.cmd`**.

**3 · Give the GitHub link to an AI app.** Paste this into Claude Code, Codex, Cursor or Gemini CLI (any AI app with a
terminal on your Windows PC):

> Install and connect Revit to AI for me: https://github.com/thanhtranarch/t3lab_mcp-revit — follow INSTALL_FOR_AI.md

The AI app reads [`INSTALL_FOR_AI.md`](INSTALL_FOR_AI.md), runs the installer, checks with `-Check`, then calls
`get_revit_context`. An AI chat in a browser (claude.ai, chatgpt.com) cannot run commands on your PC: it gives you the line of way 1.

What the installer does:

| Step | Result |
|---|---|
| Add-in | `%APPDATA%\T3LabRevit\addin\<year>\` and the manifest `%APPDATA%\Autodesk\Revit\Addins\<year>\T3LabRevit.addin` for every Revit found |
| Bridge | `%APPDATA%\T3LabRevit\bridge.py` (Python standard library only) |
| Python | Uses an installed Python 3.8+; without one, downloads the embeddable Python 3.12 (~11 MB) into `%APPDATA%\T3LabRevit\python` |
| AI apps | Adds the server `t3lab-revit-mcp` to every AI app found (config backed up first, other servers kept) |
| Older installs (add-ins from before the 1.0.0 fold) | Moves `%APPDATA%\T3LabRevitMCP` to `%APPDATA%\T3LabRevit` (settings, logs, audit, Python), points the AI apps at the new bridge and deletes the old folder. It stays while Revit runs, with `-NoClients` / `-Clients <some apps>`, or while Claude Desktop is open: run `-ConnectOnly` afterwards |

Then **restart Revit** (the **T3Lab MCP** panel appears on the **Add-Ins** tab and the server starts) and **restart the AI apps**.
Revit 2026+ may ask about an unsigned add-in: choose **Always Load**.

```powershell
# Check (changes nothing): add-in per year, Python, connected AI apps, whether Revit answers
& "$env:APPDATA\T3LabRevit\install.ps1" -Check
# Connect the AI apps again only (or Add-Ins > T3Lab MCP > MCP Connection > Connect all in Revit)
& "$env:APPDATA\T3LabRevit\install.ps1" -ConnectOnly
# Remove everything
& "$env:APPDATA\T3LabRevit\install.ps1" -Uninstall
```

Options: `-Clients claude-desktop,claude-code` (some apps only) · `-Years 2024,2026` (some Revit versions only) ·
`-Source <zip>` (offline) · `-Yes` (no questions; may close and reopen Claude Desktop).

> Claude Desktop overwrites its config when it quits. If it is open, the installer asks to close and reopen it, or adds
> the server as soon as you quit Claude Desktop.

## Connect AI apps

The installer adds the server `t3lab-revit-mcp` to every AI app it finds on this PC: Claude Desktop, Claude Code, Codex (ChatGPT), Cursor, VS Code (Copilot), Gemini CLI, Windsurf and Antigravity. It backs up each config file first and leaves other servers alone. Restart each AI app afterwards (Claude Desktop: tray icon › **Quit**, then open it again).

To connect again, check or remove later:

- **MCP Connection › Connect** (see [MCP Connection](#mcp-connection))
- `python -I "%APPDATA%\T3LabRevit\bridge.py" connect [--check [--json]] [--remove] [--clients=a,b] [--dry-run] [--force]`

Any other MCP client: add this entry to its MCP config (**MCP Connection › Connect › Copy config** gives it with the real paths of this PC):

```json
{
  "mcpServers": {
    "t3lab-revit-mcp": {
      "command": "C:\\path\\to\\python.exe",
      "args": ["-I", "C:\\Users\\<you>\\AppData\\Roaming\\T3LabRevit\\bridge.py"]
    }
  }
}
```

## In Revit

The add-in makes no tab of its own: its three buttons sit in the **T3Lab MCP** panel of Revit's own **Add-Ins** tab, in this
order. Same buttons, order, icons (ink + T3Lab orange, light / dark with the Revit 2024+ theme) and words as
[T3Lab CAD MCP](https://github.com/thanhtranarch/t3lab_mcp-cad) on AutoCAD's Add-ins tab. The MCP server starts with Revit.

| Button | What it does |
|---|---|
| **Agent Cursors** | Shows or hides the AI activity bar (starts the server if it is stopped) |
| **MCP Connection** | [MCP Connection](#mcp-connection): connect the AI apps with one button, their status; **Details**: the server's status (port, calls, queue) and **Open log folder**; Settings tab: what AI apps may do, start with Revit |
| **Update** | A newer release on GitHub: asks *Update to X.Y.Z? (installed A.B.C)*, and only on **Yes** downloads it (SHA-256 checked) and runs its installer for your user in a console window; restart Revit afterwards. Nothing newer, no release, or offline: reloads the MCP server (`T3LabRevit.Core.dll` again, started if it was off) and says *You have the latest version (A.B.C). MCP server reloaded.* / *Couldn't check for updates (offline). MCP server reloaded.* with the server's status |

Where the buttons of 1.1.0 and before went: **Start / Stop** - the server starts with Revit (MCP Connection › Settings › start
with Revit), **Update** starts it when it is off, **Pause** on the Agent Cursors bar stops AI changes; **Connect AI** -
MCP Connection › **Connect all** / **Check again**; **Status** - MCP Connection › **Details** (and the Update answer);
**Reload** - **Update**.

## MCP Connection

A small window, the same file in all five T3Lab MCPs (`bridge/t3lab_mcp_settings.py`): a short version of MCP Control in T3Lab Lite. Open it from the **MCP Connection** button (Add-Ins › T3Lab MCP; called Settings before), the **MCP Connection** button of the T3Lab Agent Bar, or `python -I "%APPDATA%\T3LabRevit\bridge.py" settings`.

| Tab | What it does |
|---|---|
| **Connect** | One row per AI app found on this PC (Claude Desktop + Claude Code are one *Claude* row) with its state: *Connected* (read back from its file), *Update* (old bridge path, missing Python or no `-I`), *Connect*, *Retry* with the reason. *Connect all* · *Remove all* · *Check again* run `register_mcp.py` and read every file again; your own args, env and other servers are kept, each file is backed up first (newest 3 kept). *Details*: each app's config file(s), its state and what the last run wrote there. *Copy config* (*Show* to read it): the `mcpServers` JSON for other AI apps |
| **Settings** | What AI apps may do: *Read only* / *Change* / *Everything* (= `--tier` read · trusted · experimental) · blocked tools (`--deny`) · longest wait for a turn (`--queue-wait`) · audit log · start the MCP server with Revit (`autostart.off`) |

Saved in `%APPDATA%\T3LabRevit\settings.json`. Every AI app that uses Revit applies it from its next call: no restart. A `--tier` / `--deny` flag or a `T3LABREVIT_*` variable in one AI app's config still wins for that app. No MCP tool can change these settings, only you: the window, or `bridge.py settings set tier=read deny=a,b queue_wait_s=60 audit=off`. The embeddable Python has no tkinter: there the window opens `settings.json` in Notepad instead.

**Theme** (Settings tab; the T3Lab Agent Bar uses it too): *Auto* follows Revit's own theme (Revit 2024 and later: light or dark; earlier Revit: light), and Night while Revit is closed; *Night* or *Paper* picks one (`bridge.py settings set theme=paper`). The colours are T3 Lattice, the design system of T3Lab Harness. On the cursors, orange marks an AI app from outside T3Lab and cyan marks T3Lab Harness; two agents at once never share a colour.

**Windows on ARM**: the add-in is x64, as Revit is: Windows runs both under emulation. The bridge, MCP Connection and the Agent Bar run on an ARM64 Python, and `install.ps1` downloads the ARM64 embeddable Python when no Python 3 is installed.

## Agent Cursors and the T3Lab Agent Bar

Turn it on with **Add-Ins › T3Lab MCP › Agent Cursors** (or `B cursors on`).

- **The bar** is the same as the T3Lab CAD MCP palette (layout, words, colours; light / dark with the Revit theme). Per AI
  app: a coloured cursor, name, state, calls · changes, goal, plan *Step 2/5* with a progress bar and ✓ ▸ ○ (when the AI
  calls `t3lab_narrate`), and a colour strip for the running action. Then **RECENT** (the last 30 steps, scrolling) and
  **FILES** (every file an agent worked on). States: *In line · 1 ahead* (behind another AI app, yellow strip "after
  Claude Code") · *Waiting for Revit* (its turn, but Revit shows a dialog or is in edit mode) · *Working 8 s* ·
  *Thinking ···* (a step just ended, waiting for the model, 20 s) · *Idle · last step 3 min ago*.
- **One agent per chat:** two Claude Code windows are "Claude Code" and "Claude Code 2", two colours, two cursors.
- **Buttons** (same order as AutoCAD): **Pause / Resume** (every tool that changes the model or writes files is refused;
  read tools still run) · **Select** · **Replay** (plays the latest changes in the model again, step by step, with the
  cursor) · **Clear**.
- **Show on model** (on by default): each AI app's cursor glides to the elements it reads, creates or edits in every open
  view, with a frame coloured by action (green = create, blue = edit, dashed red = delete, grey = read). **Follow** zooms
  Revit along with the AI app.
  - The cursor tag (pastel background, bold coloured text) says **what was just done**: "Claude · Wall 3450 × 200",
    "Door 0915 x 2134mm", "Wall ×3"; while running, the current action; between steps "thinking ···".
  - **Draw-along:** for new walls, grids, beams and lines the cursor runs from start to end on the open view, with a coloured trail.
  - Two AI apps pointing at one place stand side by side, never on top of each other.
- **Select:** selects (and zooms to) every element an AI app created or changed in this model. Changes come from Revit's
  `DocumentChanged` event, so they are right even when a tool returns no ids.

**T3Lab Agent Bar** (`python -I "%APPDATA%\T3LabRevit\bridge.py" bar`) is one window for all five T3Lab MCPs on this PC: every step and every file of every AI app, scrollable, filtered by app, with **MCP Connection** and Pause / Resume. It reads `%APPDATA%\T3Lab*\activity.jsonl` (tool names, file names and times; never argument values). Shared design: [`docs/agent-cursors-ui.md`](docs/agent-cursors-ui.md).

## Tools

Units in every tool: **mm, m², m³, degrees**; points `[x, y]` / `[x, y, z]` in mm; elements by integer id. Every change is
**one Undo step**; Revit warnings are dismissed and reported (`revit_warnings`), errors roll back.

| Group | Tools |
|---|---|
| State | `get_revit_context`, `model_overview` (quick audit: elements per category, warnings, in-place families, views not on sheets, bad rooms, links, CAD imports, worksets), `get_warnings`, `reload_addin` |
| Files | `manage_document` (open · activate · save · save_as · close · sync with central · new) |
| Read | `query_elements` (filter by category / class / view / selection / level / type / name / parameter condition, `group_by`, pages), `get_element_info` (every parameter, location, bounding box, host, workset, phase), `list_types`, `list_datums`, `get_selection` |
| Views | `list_views`, `set_active_view`, `create_view` (plan · ceiling · structural · 3D · drafting · duplicate · a section along a cut line or around an element's bounding box · the 4 interior elevations of a room · a callout in a plan, section or elevation), `view_graphics` (colour · hide · isolate), `set_selection` (select + zoom), `export_image` (the AI app "sees" the view) |
| **Python** | **`send_code_to_revit`**: the AI app writes IronPython 3.4 code (Python 3 syntax, with `json`, `re`, `collections`…) with the full Revit API, for work no tool covers. By default it runs in one transaction = one Undo step; an error returns the traceback and rolls back. `dry_run=true` previews it like any write; code that opens its own transaction, reaches the network or uses `exec` / `eval` is refused before it runs; code that deletes says `risk=destructive` ([details](docs/review-before-apply.md#python-code-send_code_to_revit)) |
| Edit | `set_parameter` (in bulk, instance or type, accepts "1.2 m"), `edit_elements` (edit in place), `transform_elements` (move · copy many · rotate · mirror), `delete_elements` (`dry_run` → `preview_token`), `rename_elements` (find / replace, regex, prefix / suffix, sheet numbers), `rehost_to_level` (change level, keep elevation), `join_geometry` (join · unjoin · switch · check), `split_element` (walls, beams, pipes, ducts), `edit_text_notes` (find / replace), `purge_unused` (`dry_run`) |
| Create | `create_walls`, `create_floor` (floor / ceiling, from points or from a room), `create_levels`, `create_grids`, `place_family_instance` (doors and windows find their wall), `place_line_based` (beams, braces), `create_rooms`, `load_family`, `tag_all_in_view` (tags every untagged element) |
| Model management | `list_worksets` / `manage_worksets` / `set_element_workset`, `list_links` / `manage_links` (.rvt / CAD links: load · unload · reload · pin), `manage_groups`, `list_materials` / `manage_material`, `manage_types`, `manage_revisions`, `list_project_parameters` / `create_project_parameter`, `project_storage` (notes stored in the model), `transfer_elements` (copy types / elements from another open model) |
| View templates / filters | `manage_view_templates` (list · apply · apply_once · remove · create from a view · copy from another model), `list_view_filters`, `create_view_filter` (rules + colour + visibility), `manage_view` (scale, detail level, visual style, crop box, section box) |
| Quantities / data | `get_material_quantities` (m², m³ per material), `export_room_data` (+ CSV), `schedule_roundtrip` (schedule → CSV → edit in Excel → load back) |
| Annotation | `create_annotation` (text · detail line · tag · dimension across grids / walls) |
| Sheets / schedules | `list_sheets`, `create_sheets`, `manage_sheets`, `place_views_on_sheet`, `get_schedule_data` (+ CSV for Excel), `create_schedule` |
| Export | `export_documents` (PDF combined / separate · DWG · IFC) |
| Agent Cursors | `t3lab_narrate` (goal + steps on the bar), `agent_cursors` (status · on · pause) |
| Bridge | `list_revit_instances`, `switch_revit_instance` (several Revits at once; one port each, 48910–48918) |

### Example requests

| You say | The AI app uses |
|---|---|
| "How many walls, floors and doors per level in the open model?" | `query_elements group_by=level` |
| "Check the health of this model" | `model_overview` → `get_warnings` |
| "Number the Mark of every level 2 door D201, D202…" | `query_elements` → `set_parameter changes=[...]` |
| "Draw a 6 × 4 m room: 200 walls, a floor, a room named 'Meeting'" | `t3lab_narrate` → `create_walls closed` → `create_floor` → `create_rooms` |
| "Create sheets A101–A105 and place the floor plans on them" | `create_sheets` → `place_views_on_sheet` |
| "Export every sheet to one PDF" | `export_documents format=pdf sheets=["*"]` |
| "Colour the columns without a Mark red in this view" | `query_elements where` → `view_graphics color` |

## Several models at once · working in the background

- **No switching:** a tool with a `revit_document` argument (marked `*` by `B tools`) works in any open model: the active
  one, another open one, or one opened **in the background**, without changing what you are looking at. The result
  names the `document` with `active_document: false`; the Agent Cursors bar shows "· in <file>".
- **Open in the background:** `manage_document action=open path=... background=true` (or `action=new ... background=true`):
  no window, you do not see it, the active model stays. Save / close: `manage_document action=save|save_as|sync|close title=<name>`.
- **Tools that need the active model** (no `revit_document`: `set_active_view`, `get_selection`, `set_selection`,
  `send_code_to_revit`; `query_elements selection=true` / `in_view=true`) called with another model's `revit_document`
  are refused before they run: `{"error_code": "needs_active_document", "nothing_ran": true}`.
- Which tool works where is proven from the source: `python -I scripts/check_tool_scopes.py` (CI); a tool declares
  `scope: ToolScope.Active` in `Registry.Add`.
- Limit: Revit runs one API call at a time, so several models are worked on **in turns** (fair queue), not in parallel in
  one Revit. For real parallel work, open several Revits (one port each, `B status` lists them) and pin one with `--port`.
- A model open in the background has no active view: tools that need a view take `view`. Linked models are read only.
  **NEEDS VERIFICATION in Revit:** `manage_document action=activate` for a model open in the background.

## Review before apply

19 tools that edit, create or delete (`set_parameter`, `create_*`, `place_*`, `transform_elements`, `delete_elements`,
`rename_elements`, `edit_text_notes`, `tag_all_in_view`, `join_geometry`, `split_element`, `rehost_to_level`,
`set_element_workset`, and `send_code_to_revit`) take `dry_run=true`: the change runs for real in a transaction and is rolled back, so **nothing
changes**. The answer lists the changes (`changes`: element, field, before → after), `warnings`, `errors`, `can_apply` and
a `preview_token`. Call again with **the same arguments** plus `preview_token` to apply exactly that change (one Undo step).
A token works once, expires after 15 minutes, and is refused (`stale_preview`, nothing ran) if the model changed since the
preview. A call without a token runs as before. `health` reports `"capabilities": ["dry_run"]`; the full contract is in
[docs/review-before-apply.md](docs/review-before-apply.md). **NEEDS VERIFICATION in Revit.**

**Delete guard.** A write never deletes elements it does not name (doors with their wall, instances with their type, a
`doc.Delete` in `send_code_to_revit`) unless the call has `allow_delete=true`: otherwise it is rolled back and answers
`delete_needs_consent` with the count, the categories and the elements, in every mode of every client. An apply by
`preview_token` may delete what its preview showed. [docs/delete-guard.md](docs/delete-guard.md). **NEEDS VERIFICATION in Revit.**

**After every write.** Every write answers `model_changes` (what was created, changed and deleted) and reads the model back
after Revit committed it: `verify.outcome` is `verified` when every value landed, `partial` when Revit changed or dropped
something (with element, field, expected and actual), `not_checked` for `send_code_to_revit` without a token. An apply by `preview_token`
reads back what was reviewed. When an apply times out, `read_back` gives the current value of each reviewed row by
`uniqueId`, so a client can see which changes landed. [docs/review-before-apply.md](docs/review-before-apply.md#after-every-write). **NEEDS VERIFICATION in Revit.**

## Commands: ribbon buttons, command line, MCP tools

Everything you can do in Revit also works from a shell (`B` = `python -I "%APPDATA%\T3LabRevit\bridge.py"`) and, except what only you may do, from an AI app over MCP.

| Action | Revit (Add-Ins › T3Lab MCP) | Command line | MCP tool |
|---|---|---|---|
| Start the server | (starts with Revit) · Update | — (`B status` says whether it runs) | — |
| Agent Cursors | Agent Cursors | `B cursors status\|on\|pause` | `agent_cursors` (status · on · pause) |
| Turn Agent Cursors off · Resume | buttons on the bar / ribbon | — (you only) | — (you only) |
| Connect AI apps | MCP Connection › Connect all | `B connect [--check [--json]] [--remove]` | — |
| MCP Connection | MCP Connection | `B settings` (window) · `B settings show` · `B settings set tier=read ...` | — (you only) |
| Status | MCP Connection › Details | `B status` | `get_revit_context` |
| Reload the core | Update (when nothing is newer) | `B reload` | `reload_addin` |
| Update to the latest version | Update | `B update` (asks) · `B update --check` | — (you only) |
| Any tool | — | `B call <tool> --param=value` | the tool itself |
| Check exported files | — | `B verify <file\|folder> --expect=N` | — |

Turning Agent Cursors off and Resume are yours only: an AI app may not hide its work or lift your Pause.

## Command line (CLI)

```
B help                                          # every command
B tools wall                                    # tools matching a word, * = works in any open document
B help set_parameter                            # parameters: type, required, choices
B call list_views --out=tsv --pick=id,name      # one row per item, readable in Excel / awk
B verify "D:\Export" --ext=pdf,dwg --expect=12  # exported files exist, are not empty, have the right format

```

Same path as MCP: tier, audit, queue; Agent Cursors shows "cli". `--port=<n>` picks one Revit (`B status` lists them); `--document=<name>` works in another open document without switching. Exit codes: 0 done · 1 the tool or Revit refused or failed (`error_code`) · 2 wrong command or arguments (nothing ran).

## Several AI apps at once · bridge options

Revit runs one call at a time. The add-in queues calls fairly (`Conductor.cs`, the same file as T3Lab CAD MCP): a person
chatting goes before autonomous agents, then round robin per agent, so one busy agent does not block the others.
`health` and **MCP Connection › Details** show who holds Revit and how many calls wait. A call that cannot start within `queue_wait_s` (default 45 s) does **not** run and returns `{"error_code": "revit_busy", "nothing_ran": true, "retry_after_s": …, "running": {…}}`, so nothing changes after the AI app has given up.

Add these to the `args` of `t3lab-revit-mcp` in an AI app's config, or set the variables (own `T3LABREVIT_` prefix: the `T3LAB_*` variables of T3Lab pyRevit do not affect it):

| Option | Variable | What it does |
|---|---|---|
| `--tier=read` · `trusted` · `experimental` | `T3LABREVIT_TIER` | `read`: read tools only · `trusted` (default): also tools that change the model or write files · `experimental`: also `send_code_to_revit`. A tool above the tier is hidden and refused (`tier_denied`) before it reaches Revit |
| `--deny=a,b` | `T3LABREVIT_DENY` | Turn some tools off for this AI app (`tool_denied`) |
| `--agent=<name>` | `T3LABREVIT_AGENT` | Name shown on Agent Cursors and the Agent Bar (default: the AI app's name) |
| `--lane=person` · `task` · `auto` | `T3LABREVIT_LANE` | Queue order (autonomous bots: `auto`). Order only, no rights |
| `--queue-wait=45` | `T3LABREVIT_QUEUE_WAIT_S` | Longest wait for a turn, in seconds |
| `--audit=0` | `T3LABREVIT_AUDIT=0` | Turn off the log `%APPDATA%\T3LabRevit\audit\<date>.jsonl` (one line per call: agent, tool, ok / error_code, time; never arguments) |

Errors an AI app acts on are JSON `{error_code, message, retryable, nothing_ran, hint}`: `revit_busy`, `paused_by_user`, `needs_active_document` (add-in); `tier_denied`, `tool_denied`, `revit_not_running`, `timeout`, `bridge_error`, `unauthorized` (bridge).

## Running beside other T3Lab tools

Every T3Lab MCP can run on the same PC, and T3Lab (pyRevit) too. Nothing is shared but the T3Lab Agent Bar, which reads every `activity.jsonl`; Connect only writes or removes its own server entry.

| | MCP server | Ports | Data folder | Environment variables |
|---|---|---|---|---|
| T3Lab Revit MCP | `t3lab-revit-mcp` | 48910–48918 | `%APPDATA%\T3LabRevit` | `T3LABREVIT_*` |
| T3Lab CAD MCP | `t3lab-cad-mcp` | 48900–48908 | `%APPDATA%\T3LabCAD` | `T3LABCAD_*` |
| T3Lab SketchUp MCP | `t3lab-sketchup-mcp` | 48920–48928 | `%APPDATA%\T3LabSketchUp` | `T3LABSKETCHUP_*` |
| T3Lab Archicad MCP | `t3lab-archicad-mcp` | Archicad's JSON API, 19723–19743 | `%APPDATA%\T3LabArchicad` | `T3LABARCHICAD_*` |
| T3Lab Tekla MCP | `t3lab-tekla-mcp` | 48930–48938 | `%APPDATA%\T3LabTekla` | `T3LABTEKLA_*` |
| T3Lab (pyRevit, t3lab-revit-api) | `t3lab-revit` | 48884–48894 | `%APPDATA%\T3LabAI` | `T3LAB_*` |

**With T3Lab (pyRevit, t3lab-revit-api) in the same Revit:** both can be installed together.

| | T3Lab (pyRevit) | T3Lab Revit MCP (this repository) |
|---|---|---|
| Python in Revit | IronPython 2.7 / pyRevit's CPython | IronPython 3.4 in `scripting\` (Revit 2025+: its own AssemblyLoadContext; 2022–2024: resolves DLLs for this engine only, never for pyRevit, Dynamo or other add-ins) |
| Ribbon | tab `T3Lab_Dev` | panel `T3Lab MCP` on the Add-Ins tab |
| Agent Cursors | bar at the bottom middle of the view | bar at the top right of the Revit window |
| HTTP | 48880; pyRevit Routes moved to 48870+ | — |

Connect AI writes or removes only `t3lab-revit-mcp`, never `t3lab-revit` (`tests/test_register.py`). Both servers have
tools with the same names (e.g. `send_code_to_revit`, `get_revit_context`): AI apps tell them apart by server name, and
the bridge asks the AI app to keep one job on one server. Revit still runs one call at a time: two queues, never two
Revit API calls together.

## Safety

- The add-in listens on `127.0.0.1` only and needs a token (wire protocol 1): at start the add-in writes a random token to `%APPDATA%\T3LabRevit\auth_token`, and every request must carry `"auth"`. Without it `health` gives only a short answer (`authorized: false`) and every other method is refused (`-32001`, `unauthorized`). The bridge and T3Lab Harness read this file themselves. Details: [docs/review-before-apply.md](docs/review-before-apply.md#wire-protocol-1-auth-token).
- Every change is one Undo step in Revit; Revit warnings are dismissed and reported, errors roll back.
- **Pause** refuses every tool that changes the model or writes files; read tools still run. Only you resume.
- The tier decides what an AI app may do (MCP Connection); `send_code_to_revit` needs `experimental`.

- `send_code_to_revit` runs in one transaction by default and rolls back on an error. A static check refuses code that
  opens its own transaction, reaches the network or builds code at run time, and a delete needs `risk=destructive`.
- `delete_elements` and `purge_unused` take `dry_run=true` to report first.

## Build and test

Needs the .NET 10 SDK (it builds net48, net8 and net10; the Revit API comes from the NuGet packages `Nice3point.Revit.Api.*`,
no Revit needed):

```bash
for y in 2022 2023 2024 2025 2026 2027; do
  dotnet build src/T3LabRevit.Core/T3LabRevit.Core.csproj   -c Release -p:RevitYear=$y
  dotnet build src/T3LabRevit.Loader/T3LabRevit.Loader.csproj -c Release -p:RevitYear=$y
done
python scripts/gen_tools_snapshot.py && python scripts/package.py      # -> dist/T3LabRevitMCP.zip
powershell -ExecutionPolicy Bypass -File install.ps1 -Source dist\T3LabRevitMCP.zip
```

| Revit | .NET | Folder |
|---|---|---|
| 2022 · 2023 · 2024 | .NET Framework 4.8 | `addin/2022..2024` |
| 2025 · 2026 | .NET 8 | `addin/2025..2026` |
| 2027 | .NET 10 | `addin/2027` |

Tests (no Revit needed):

```bash
python -I tests/smoke_bridge.py
python -I tests/test_register.py
python -I tests/test_settings.py
python -I scripts/gen_tools_snapshot.py --check
python -I scripts/check_tool_scopes.py
dotnet run --project tests/conductor_test
```

CI (`.github/workflows/release.yml`) builds the six years with `-warnaserror`, runs the tests, **installs for real on a
Windows runner**, then publishes `T3LabRevitMCP.zip` on every merge to `main`. Notes for agents changing the code: [`AGENTS.md`](AGENTS.md).

## Troubleshooting

| Symptom | What to do |
|---|---|
| The AI app says Revit is not reachable | Open Revit; **Add-Ins › T3Lab MCP › Status** must say *listening on 127.0.0.1:489xx*. No panel → run `install.ps1 -Check` |
| The AI app does not list the server | Quit the AI app fully and open it again (Claude Desktop: tray icon › Quit). `bridge.py connect --check` shows which apps are connected |
| `revit_busy` | Another AI app is using Revit (see `running`), or Revit shows a dialog or is in edit mode. Nothing ran; the AI app tries again after `retry_after_s` |
| `paused_by_user` | You paused AI changes: **Resume** on the Agent Cursors bar |
| `tier_denied` / `tool_denied` | The tool is above the tier or blocked: **MCP Connection › Settings**, or the flags in that AI app's config |
| `unauthorized` | The bridge could not read the add-in's token (`%APPDATA%\T3LabRevit\auth_token`). Stop / Start on the Add-Ins tab, or restart Revit, so the add-in writes it again. Nothing ran |
| No T3Lab MCP panel on the Add-Ins tab | Revit 2026+: choose **Always Load** when Revit starts. Check `%APPDATA%\Autodesk\Revit\Addins\<year>\T3LabRevit.addin` |
| *Revit did not respond within 60s* | Revit shows a dialog or is in edit mode (sketch, in-place): close it and try again. Nothing ran |
| Logs | `%APPDATA%\T3LabRevit\logs\t3labrevit.log` (**Status › Open the log folder**) |

## Status

Builds for all six Revit years (0 warnings); the bridge and AI-app registration tests run without Revit; the real install
runs on Windows in CI. **NEEDS VERIFICATION in Revit:** the Agent Cursors cursors and the tools that create or edit.
Report problems in Issues with the log file.

## Version history

| Version | Changes |
|---|---|
| 1.2.0 | Settings renamed **MCP Connection**: one Connect press per AI app, with the app's logo and the result of writing its config; rounded window. Ribbon/toolbar: **Agent Cursors**, **MCP Connection**, **Update** (Start / Stop removed: the server starts with the app). **Update** checks GitHub for a newer release and installs it for this user (otherwise reloads the MCP server). Agent Cursors: new cursor look, smoother gestures, labels when zoomed out. |
| 1.2.1 | Agent Cursors bar keeps its buttons when made smaller; titles shown once (caption only); a theme picked in MCP Connection applies and saves at once, and the in-app bars follow it; new T3Lab caption icon; MCP Connection is one layer (cards only). |
| 1.2.2 | The full "Agent Cursors" heading is back beside the T3Lab wordmark in the Agent Bar (Archicad, Tekla) and the SketchUp bar (the AutoCAD palette keeps it in the caption only); the Revit Agent Cursors card has a 1 px edge and a soft shadow again. |
| 1.2.3 | Rounded buttons are drawn smooth (no jagged corners) in MCP Connection and the Agent Bar; new ribbon / toolbar icons in ink + T3Lab orange (Agent Cursors, MCP Connection, Update), light and night sets. |
| 1.2.4 | **Update** works without closing the app: press Update, then reopen the app (AutoCAD: the loader is named after its build, so the new one is copied next to the locked one; Revit: the locked loader is renamed aside). Update remembers the installed build, so a release rebuilt under the same version is offered again. Agent Bar buttons and heading show their icons. |
| 1.1.0 | Default tier `trusted`: `send_code_to_revit` now needs tier `experimental` (a tier already saved in MCP Connection is kept). Review before apply (`dry_run` / `preview_token`) on the write tools. Release workflow: a push to `main` no longer replaces the files of a version that is already published (run the workflow by hand for that). |
| 1.0.0 | First release, version 1.0.0 for every T3Lab MCP (Revit, CAD, SketchUp, Archicad, Tekla); earlier history folded in. Revit 2022–2027 add-in (**T3Lab MCP** panel on the Add-Ins tab), several models at once (also opened in the background), fair queue for several AI apps (`revit_busy`), Agent Cursors (RECENT 30 steps + FILES, scrolling), stdio bridge + CLI, `activity.jsonl` + T3Lab Agent Bar, MCP Settings. |

## License

MIT License ([LICENSE](LICENSE)) · © T3Lab
