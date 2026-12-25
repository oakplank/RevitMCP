# RevitMCP 0.7.0 for Windows x64

Use one installer per Revit year. Both years can coexist on the same machine.

| Revit | File | Target |
| --- | --- | --- |
| 2027 | RevitMCP-Setup.exe | .NET 10 |
| 2025 (experimental) | RevitMCP-2025-Setup.exe | .NET 8 |

[Autodesk changed the runtime in 2025.5](https://help.autodesk.com/cloudhelp/2025/ENU/RevitReleaseNotes/files/2025updates/RevitReleaseNotes_2025updates_2025_5_html.html). The 2025 add-in targets .NET 8. Setup warns before installing on 2025.5 and later. Setup requires the x64 .NET Windows Desktop Runtime, version 8 or later for 2025 and version 10 for 2027.

## Changes

- [Sheet layout](README.md#inspect-a-sheet) can add a title block to an unframed sheet with `update_sheet`. Use `move_viewport` with `label_line_length_mm` to resize a viewport title line in place. Existing moves still use `center_mm`.
- [Tools on demand](README.md#tools-on-demand) is the default for new connections. Use `find_revit_tools` for an operation index, a task guide or one input schema. Compare up to five operations by name. You can call known operations directly.
- [Large replies](README.md#read-a-large-reply) stay on the connection. Retrieve specific rows and fields without repeating the call. This also works for a committed edit.
- [Saved workflows](README.md#saved-workflows) let you keep a sequence of BIM edits in a local JSON file. Use `prepare_workflow` in Tools on demand to turn a committed edit into a reusable workflow. Load a saved file with `--workflows`. Bind the target views and sheets in the current project. Preview the sequence and keep it as one Undo step.
- Paged reads in Tools on demand start with five rows. Tables and `find_intersections` start with 50. Specify `limit` or `max_rows` to change the page size. Request element parameters by name, or use `include_parameters=true`. Graphics diagnostics group settings by source. Use `include_trace=true` for the full trace.
- [Element sets](README.md#reuse-element-sets) let you group instances by several parameters, inspect design options and reuse the exact matches. Query several levels with `level_ids`. Use `table` for compact measurements in selected units and `blank_or_missing` to find unset values. In Tools on demand mode, RevitMCP rechecks stored filters before editing.
- [View filters](README.md#style-a-view-by-parameter) can follow changing parameter values. Find supported fields, apply a filter to a view and inspect the rules and matching count. Set line patterns and foreground or background fills. Keep the existing hatch when changing its color.
- [Plan view ranges](README.md#change-a-plan-cut-height) show the clip planes, cut height, view depth and template control. Change planes together and verify the final heights in Revit.
- [Measure a gap](README.md#measure-a-gap) between wall faces or trace a line through selected solids in the project or a loaded link.
- [Clash checks](README.md#measure-a-gap) compare host sources with host categories or one loaded link. For large sets, pass the first `scan_id` on later pages. Use `format=pairs` for compact results. Check `page_complete` and inspect small overlaps.
- [Sheet review](README.md#inspect-a-sheet) flags targets outside the view. When fitting a crop or applying overrides to elements, the preview normally blocks a commit if none are in the view. Sheet layout uses the title block when its bounds match the paper size. `list_revisions` shows revision numbers on each sheet, including revisions kept by clouds, and checks for a title block revision schedule. `set_sheet_revisions` flags renumbered entries. `label_measured` tells you whether Revit found a viewport label. Check the printed rows and drawing titles in the PDF.
- [MEP connections](README.md#inspect-mep-connections) show which pipe, duct, conduit and cable tray ports Revit reports as open or connected. Check owners, connected elements and host coordinates in the project or a loaded link.
- [Quantities](README.md#total-quantities) total length, area and volume by group in the host or a loaded link. Inspect missing values, reference levels and design options before using a total.
- [Change checks](README.md#check-what-changed) group matching before and after values. Reuse a group to find the affected instances. The execution journal records output IDs from each committed workflow step. Share a named snapshot to use it after reconnecting. If a reply is lost, check the journal with the preview token before planning any further edit.
- [Edit verification](README.md#verify-before-keeping-an-edit) checks an edit against expected IDs, counts and values. A mismatch rolls the change back.
- The review window shows changes to parameter values and pin or flip states. It shows positions when Revit reports a point or curve. The Records tab lists original names and IDs for existing records affected by an edit. A preview warns about recent matching moves, rotations or copies. [Recovery](README.md#recover-a-lost-reply) identifies a project change. Save As to a new path keeps the open model’s commit journal and repeat warnings. It ends earlier approvals, previews, sets, snapshots and session notes.
- [Session](README.md#session-and-local-history) shows connected clients and time spent waiting, working and reviewing. Pause new work or keep local receipts for a saved project.
- [Image picks](README.md#identify-an-element-in-an-image) connect 3D surfaces, printed viewports and tags to Revit elements. Check overlapping candidates in 2D. `inspect_view_visibility` reports `full_overlap` for full box coverage in 2D. Older builds called this `occluded`. Use `check_drawing=true` on one model element to test a temporary close-up.
- [Drawing review](README.md#inspect-annotations) supports dimensions by family reference plane, close-ups of edited annotations and linework checks for selected tags. Find missing tags by type with `tag_status` and `tag_type_id`. For up to eight new tags, `auto_layout` checks placement in the preview and again on commit. Tag elements in a loaded link from a host view and check both IDs before moving a tag.
- [Slow Revit calls](README.md#slow-revit-calls) support progress notifications. New connections copied from the Setup window return a job ID after five seconds by default. Use `--defer-after` to choose the delay on the command line. Existing entries keep their settings.
- Clients using [Tools by topic](README.md#bim-tools-by-topic) now receive operation names for an empty request. Use `{"schemas":true}` if you need all the schemas in a topic.

## BIM operations

- **Views and graphics.** Locate elements in captures, inspect visibility, track graphic overrides and edit subcategories. Fit view crops and scales.
- **Drawing sets.** Inspect and resize editable tag families, adjust tag leaders and orientation, add detail annotations, split schedules and arrange viewports. Automatic layout respects Saved Positions in Revit 2027. Manage sheet revisions and export PDF or DWG files.
- **Modeling.** Create architectural and structural columns, beams, rafters and braces. Match family hosts and place instances. The plan builder supports equal-leaf double doors.
- **Project data.** Inspect Revit links, worksets and coordinates. Update project information and phases, create project parameters and check model health.
- **Review.** Compare snapshots, check the execution journal and preview several edits as one Undo step. RevitMCP checks document identity and staged family and parameter files before commit.

## Modeling limits

Family loading reads types stored in the `.rfa` file. Load catalog-only types in Revit. Changes to an existing curtain wall can trigger a rollback if Revit removes panels, grids or mullions. For new walls, [configure the curtain wall type before placing it](README.md#load-families-and-set-up-curtain-walls).

## First connection

1. Close Revit and the MCP client. Check the installer against a trusted copy of SHA256SUMS.txt with `Get-FileHash .\RevitMCP-Setup.exe`. A checksum verifies file contents. Builds are unsigned unless the packager signs them. Use a source you trust.
2. Run Setup and click **Install** or **Update or repair**. It installs only for this Windows account. No Python, pyRevit, separate service or HTTP listener is required.
3. Open a project in the matching Revit. Verify the add-in path under `%LOCALAPPDATA%\RevitMCP\<year>` before loading it. Click **Check connection** in Setup and confirm the document name.
4. Keep **Model with review** and **Tools on demand** for the default connection. Copy the MCP JSON into your client or run the copied command for Codex or Claude Code. Restart the client. Confirm the active document and view with `get_revit_project_info`.

To uninstall, close both applications and use the same installer. Remove the connection from your client separately. If you enabled local history, use **Forget history** in Revit before uninstalling to remove it. Uninstall also leaves encrypted notes in `%LOCALAPPDATA%\RevitMCP\Notes`.

## Upgrading

Close Revit and the MCP client before updating. Entries from 0.4.0 may gain BIM edits and immediate PDF/DWG export. Choose **Inspect only** before reconnecting to keep a read-only connection. Restart both applications after updating. Replace your client entry to use `--stdio --no-code --discover`. Existing `--compact` and `--direct` connections keep their tool names and add `get_result_page`. Allow this name if your client restricts tools. **Check scripts that expect large results in one reply.** All tool lists now split JSON text over 12 KiB. If `partial=true`, read all relevant `result_page.omitted` paths before using the data. The suggested `read` covers just one path. Bare `--stdio`, `--compact` and `--direct` entries without an access flag retain reviewed C# access.

The default connection cannot run scripts. Selection changes, view activation, and PDF/DWG exports (`export_views_pdf`, `export_views_dwg`) take effect immediately without a preview token. Model edits require a preview token and approval in Revit. Keep document-specific automation flags out of permanent settings.

**C# runs with your Windows permissions.** Revit asks before each script preview and commit unless you grant temporary trust. Rollback cannot undo file or network changes. Check the client's privacy settings before sharing model data or screenshots.
