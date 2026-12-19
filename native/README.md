# RevitMCP for Windows

## Install and connect

1. Close Revit. Run `RevitMCP-Setup.exe` for Revit 2027 or `RevitMCP-2025-Setup.exe` for Revit 2025 on .NET 8. Click **Install**. Both years can coexist.
2. Start Revit and open a project. If Revit warns about an unsigned add-in, check the file under `%LOCALAPPDATA%\RevitMCP\<year>\RevitMCP.Addin.dll` before loading it.
3. In Setup, click **Check connection** and confirm the project name.
4. Choose an access mode. **Copy MCP JSON** gives you an entry for your client's local servers. For Codex, use **Copy Codex command** in PowerShell. Replace any previous entry and restart the connection. Setup does not change existing clients.

If several projects are open, first activate the project you want. If several Revit processes are running, identify the process ID (PID) and use `--pid` with the bridge. Replace `1234` below. Use `2025` in the path for that release.

```powershell
Get-Process Revit | Select-Object Id,MainWindowTitle
$bridge = "$env:LOCALAPPDATA\RevitMCP\2027\RevitMCP.exe"
& $bridge --doctor --pid 1234
& $bridge --config --pid 1234
```

The bridge checks the Revit year, process and add-in version. After an update, restart both applications. Revit processes requests when it is idle. Finish any active command or dialog before connecting. If a connection fails during an edit, read the project again before taking further action. A timeout does not establish whether the edit ran.

To repair or uninstall, close Revit and the MCP client. Use the same installer. Remove the client entry separately. For automation, run Setup with `--version` for package metadata, `--status` for installed state and DLL lock checks, `--verify` to check installed files and registration, or `--check` to connect (with optional `--pid 1234`). Pipe the command to `Out-Host` to wait in PowerShell.

## Client access

| Setup option | Bridge arguments | Access |
| --- | --- | --- |
| Inspect only | `--stdio --read-only --compact` | Read the model, check plans and capture images. |
| Model with review | `--stdio --no-code --compact` | Also select elements, activate views, preview edits and request approval to keep them. |
| Model and run C# | `--stdio --allow-code --compact` | Also compile and request execution of C#. |

Setup and `--config` default to **Model with review**. Bare `--stdio` retains direct tools and reviewed C# for older clients. The arguments apply to a single bridge process. Review your client's settings before it sends model data or images to a provider.

## BIM tools by topic

With **Load BIM tools by topic** checked, clients get the following groups. `get_revit_project_info`, `list_levels`, `capture_revit_view` and `lookup_revit_api` stay separate. Modeling connections add `commit_bim_edit` and `build_house`. Only a code-enabled connection adds `execute_revit_code`.

| Topic | Operations |
| --- | --- |
| `bim_project` | Check connection, update project info, coordinates, phases, worksets, links, health audits, execution journal, model-state snapshots/diffs, notes, and multi-step workflows. |
| `bim_elements` | Filter, count, inspect families, and store sets. Read linked models. Select, move, copy, rotate, retype, pin, or delete elements. |
| `bim_parameters` | List/create project parameters, inspect element fields, update values with expected values and units, or sync values with conflict policies. |
| `bim_geometry` | Inspect hosts, dependents, openings, references, material quantities, and intersections. Repair wall openings. |
| `bim_graphics` | Diagnose full override precedence, list line/fill patterns, edit element/category/subcategory/filter overrides, and control isolation. |
| `bim_materials` | Create and edit materials, change layer materials, paint faces, or remove paint. |
| `bim_model` | Create grids, levels, walls, columns, beams, floors, ceilings, roofs, and rooms. Load families, resolve placement, and place hosted instances. |
| `bim_views` | Map elements to image boxes, diagnose visibility/clipping/occlusion, create plans/sections/elevations/callouts/3D views, fit view crops/scales, and edit view settings. |
| `bim_schedules` | Inspect rows and fields, compare results, create, edit, duplicate, split/merge segments, and remove schedules. |
| `bim_annotations` | Place and edit tags (orientation, rotation, leaders), clone/resize editable tag families (`edit_tag_family`), dimensions, spot dimensions, text, detail lines, revision clouds, filled regions, and detail components. |
| `bim_sheets` | Manage title blocks, revisions, viewports (place/reflow/move/align/remove), schedules, layout checks, and PDF/DWG exports. |
| `bim_plans` | [Check a structured plan and match project types](Plans.md). |

The client can request a short index with `{"help":true}` or all schemas in one group with `{}`. Neither requires an open project. For example, call `bim_schedules` with the first input to inspect one operation or the second to read rows.

```json
{"operation":"get_schedule_rows","help":true}
```

```json
{"operation":"get_schedule_rows","input":{"schedule_name":"Door Schedule","exact_match":true,"max_rows":5}}
```

For an individual tool per operation, use `--direct`. In that mode the tool name is `get_schedule_rows` and its arguments are the contents of `input`. Access checks apply in both modes.

## Find and edit existing elements

1. Read `get_revit_project_info`. Confirm the project, `document_id` and active view. Use `get_active_selection` for selected elements. Use `list_levels` for level IDs. Revit lengths are in feet unless the field or unit says otherwise.
2. Find the targets with `bim_elements`. This example asks for doors at least 900 mm wide. `store` keeps the entire matching set on this connection, including later pages.

```json
{
  "operation": "filter_elements",
  "input": {
    "category_name": "OST_Doors",
    "conditions": [{"parameter_name":"DOOR_WIDTH","operator":"gte","value":900,"unit":"mm"}],
    "parameter_names": ["ALL_MODEL_MARK","DOOR_WIDTH"],
    "store": true
  }
}
```

3. Check `total` and page through the results before editing a set. Use `list_element_parameters` to resolve duplicate display names. A built-in key identifies one field. A type parameter can affect many instances.
4. For a graphics or visibility issue, run `diagnose_element_graphics` or `inspect_view_visibility` first (or inspect `get_element_graphics`, `get_category_graphics`, and `list_view_filters`). If the cause is a per-element line override, use `bim_graphics` as below. Replace the example IDs with the verified IDs. The edit restores both line colors and preserves other overrides. To target a stored set, replace `element_ids` with `result_handle`.

```json
{
  "operation": "override_element_graphics",
  "input": {
    "document_id": "1234-5678",
    "view_id": 101,
    "element_ids": [456],
    "color": "default",
    "capture": "compare",
    "capture_view_id": 101
  }
}
```

5. Check the results and both images. Revit rolls back the preview. A zero pixel difference can mean that another setting controls the view or that the element is hidden. Check the actual fields too.
6. To keep the edit, call `commit_bim_edit` on the same connection with only the returned `document_id` and `preview_token`. Approve the change in Revit. Read the fields again and capture the view. Use committed IDs for new elements.

A BIM preview expires after five minutes. A new BIM preview replaces it. Changing the document, model revision, selection or active view can invalidate it. An attempted commit consumes the token even if you cancel. Selection changes, `activate_view`, `export_views_pdf`, and `export_views_dwg` take effect immediately.

### Inspect a sheet

Use `get_sheet_layout` in `bim_sheets` to find the placement ID of a viewport or schedule. Call `capture_revit_view` with the sheet's `view_id` and the placement ID in `focus_ids`. For a before and after comparison, set `capture` to `compare`, `capture_view_id` to the sheet ID and `capture_placement_id` to the placement ID on the edit. For a new drawing use `capture` set to `target`.

### Combine edits

`bim_project` has a `plan_and_execute_workflow` operation. It previews 1 to 64 edits as one transaction group. Each step has `operation` and `input`. Put the document ID and capture options on the workflow. Use `"$1"` for the single result of step 1 or `"$1.2"` for its second result in a later ID field. Both indices start at 1.

A failed step rolls back the group. One approved commit creates one Undo step. Use `snapshot_model_state`, `diff_model_state`, and `get_execution_journal` to verify intended changes and warning deltas. The workflow excludes deletions, `remove_view_from_sheet`, file/family staging operations (`load_family`, `create_project_parameter`, `edit_tag_family`), UI actions, reads, scripts, house builds, and nested workflows.

### Links and notes

`get_project_context` lists phases, worksets, options and link placements. Use `get_linked_elements` with the link instance ID and category. The result maps coordinates into the host model. Never use a linked element ID as a host edit target.

Stored sets and session notes belong to the connection. Note changes take effect immediately outside the model. Start the bridge with `--notes` to allow encrypted project and user notes under the Windows account. Keep credentials out of model text and notes.

### Unattended edits

For a trusted workflow, start a separate bridge with `--stdio --compact --auto-edit <document_id>`. Use the exact ID from `--doctor` (each open document receives a random per-open nonce). This permits repeated BIM commits in that document without a dialog. Each commit still needs a fresh preview and freezes staged family/parameter artifacts by SHA-256. Close the connection when finished. Keep the flag out of shared settings.

**Trust boundary note:** `--auto-edit` is a bridge launch flag, not an isolation boundary against same-user programs. Any local program or shell-capable agent running under your Windows account can read `--doctor` and launch a bridge with `--auto-edit`, and **End trust** only revokes C# script trust and pending previews. Treat `--auto-edit` as an ergonomics flag for trusted automation, not a sandbox.

This disables C# and gives no automatic approval to `build_house`. The separate [single-build option](Plans.md#keep-one-house-without-the-dialog) works only on an empty unsaved project.

## Code and trust

Use `lookup_revit_api` for installed public signatures (the bridge filters out `internal` XML entries using PE metadata from `RevitAPI.dll`/`RevitAPIUI.dll`). If the built-in operations cannot express the edit, `execute_revit_code` accepts a C# method body with `uiapp`, `uidoc`, `doc`, `view` and `cancellation`. RevitMCP owns the transaction. Return a small JSON value. See the [drafting view example](Examples/curved-bench.cs.txt).

1. Send `mode` set to `check` and `code` alone to compile without executing. This checks C# syntax and API references. Model constraints can still prevent the edit.
2. Preview with the same code and `mode` set to `preview`. To inspect a new view or sheet, use `capture` set to `target` and return `new { view_id = drawing.Id.Value }`. Preview rolls the transaction back.
3. Review the image and changes. To rerun the exact code, use `mode` set to `commit` and only the latest `preview_token` within ten minutes. Inspect the committed results.

**Script execution is not sandboxed.** C# runs with your Windows permissions and can block Revit. Rollback cannot undo network or file activity. Review the code in Revit before each preview and commit. Cancel or let the two-minute dialog expire to run nothing.

Optional trust skips script reviews for one document and connection for up to 30 minutes. Choose **Add-Ins → RevitMCP → End trust** to revoke it and discard previews. Disconnecting ends trust. This setting is separate from automatic BIM commits.

The pipe restricts access to the local Windows account. It rejects network logons. It checks the Revit process ID, client session and installed bridge path. Both ends reject duplicate JSON keys. These checks do not isolate programs running under your Windows account. Such programs can start their own bridge with different flags.

The bridge runs one model call at a time. With 32 pending requests it rejects new tool calls and still processes cancellation notifications. Wait for earlier requests to finish. A cancellation cannot guarantee that an edit already in progress stopped. Check the model before repeating an edit.

## Moving from pyRevit

Check the current input schema before migrating a script. Even when a name matches, arguments and results can differ. In compact mode call the topic with `operation` and `input`.

| Previous call | Native call |
| --- | --- |
| `get_elements_by_category` | `bim_elements` → `filter_elements` with `category_name`. Use `store: true` to reuse the matches. |
| `select_stored_elements` | `bim_elements` → `select_elements_by_id` with `document_id` and `result_handle`. Add `focus: true` to zoom. |
| `export_active_view_image` | `capture_revit_view` returns PNG content to the client. The client can save the image. |

## Build from source

Use Windows x64, the matching .NET SDK and that year's Revit API assemblies. Run one year at a time. Use `-Dotnet` to select an SDK installation or `-RevitDir` to point at a reference directory. The installer bundles the C# compiler and excludes Autodesk binaries.

```powershell
.\native\package.ps1 -Year 2027
```

For Revit 2025, use the .NET 8 SDK with `-Year 2025`.

To build both packages and a source archive together, run [prepare-release.ps1](prepare-release.ps1) with both SDKs and reference directories. Pass `-CertificateThumbprint` (and optional `-TimestampUrl`) to Authenticode-sign executables and add-in binaries. Use a new `-Candidate` number for each run.

```powershell
.\native\prepare-release.ps1 -Dotnet8 'C:\SDKs\dotnet8\dotnet.exe' -Dotnet10 'C:\SDKs\dotnet10\dotnet.exe' -Candidate 1
```
