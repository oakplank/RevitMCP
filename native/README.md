# RevitMCP for Windows

## Install and connect

1. Close Revit and the MCP client. Run `RevitMCP-Setup.exe` for Revit 2027 or `RevitMCP-2025-Setup.exe` for Revit 2025 on .NET 8. Click **Install**. Both years can coexist. The 2025 add-in is experimental. Setup warns if the installed version is 2025.5 or later.
2. Start Revit and open a project. If Revit warns about an unsigned add-in, check the file under `%LOCALAPPDATA%\RevitMCP\<year>\RevitMCP.Addin.dll` before loading it.
3. In Setup, click **Check connection** and confirm the project name.
4. Choose an access mode and a tool list. Copy the settings for your client and restart the connection. Setup does not change existing clients.

### Connect an MCP client

Choose one option. Replace any previous entry for the same Revit year.

- **Copy MCP JSON** for clients that use `mcpServers`. If the file already has that key, merge the RevitMCP entry inside it. [VS Code](https://code.visualstudio.com/docs/agents/reference/mcp-configuration) also supports an editor format with a `servers` key. In that format, copy just the named entry into `servers`.
- **Copy Codex command** and run it in PowerShell to add the connection to your Codex user configuration.
- **Copy Claude Code command** and run it in PowerShell in your project folder. The [local scope](https://code.claude.com/docs/en/mcp) keeps the connection private to you in that project.

If several projects are open, first activate the project you want. If several Revit processes are running, identify the process ID (PID) and use `--pid` with the bridge. Replace `1234` below. Use `2025` in the path for that release.

```powershell
Get-Process Revit | Select-Object Id,MainWindowTitle
$bridge = "$env:LOCALAPPDATA\RevitMCP\2027\RevitMCP.exe"
& $bridge --doctor --pid 1234
& $bridge --config --pid 1234
```

The bridge checks the Revit year, process and add-in version. After an update, restart both applications. Revit processes requests when it is idle. Finish any active command or dialog before connecting. If a request is interrupted, [check its outcome](#slow-revit-calls) and confirm the document again with `get_revit_project_info`. Disconnecting clears previews and trust. A timeout does not establish whether an edit ran.

To repair or uninstall, close Revit and the MCP client. Use the same installer. Remove the client entry separately. For automation, run Setup with `--version` for package metadata, `--status` for installed state, `addin_locked` and `bridge_locked`, `--verify` to check installed files and registration, or `--check` to connect (with optional `--pid 1234`). Pipe the command to `Out-Host` to wait in PowerShell.

## Client access

| Setup option | Bridge arguments | Access |
| --- | --- | --- |
| Inspect only | `--stdio --read-only --discover` | Read the model, check plans and capture images. |
| Model with review | `--stdio --no-code --discover` | Also select elements, activate views, export drawings, preview edits and request approval to keep them. |
| Model and run C# | `--stdio --allow-code --discover` | Also compile and request execution of C#. |

Setup and `--config` default to **Model with review** and **Tools on demand**. The tool list controls how the client finds operations. The access mode controls which operations it can use. Always include an access flag. Bare `--stdio`, `--compact` and `--direct` retain reviewed C# for older clients. Existing entries from 0.4.0 can also gain new tools after an upgrade. Replace the client entry with **Inspect only** to prevent changes and exports. The arguments apply to a single bridge process. Review your client's settings before it sends model data or images to a provider.

For a BIM edit, preview the change on the intended document. Check `view_id` for the active view and `target_view_id` for the affected view when one is available. A workflow reports its last target view. Check each step if it touches several views.

Submit the preview token with `commit_bim_edit` to keep the edit. In Model with review, open **Changes** or **Steps** in Revit to see the proposed edit. The window shows old and new parameter values, pin and flip states, and point or curve positions for moves and rotations. Positions use model feet. A copy can create extra elements. Check its new positions in the preview and use the final IDs from the commit. Parameter changes and these element edits share a limit of 500 review rows per workflow. Split large edits if you need to see every row. A type edit affects every instance of that type.

Open **Records** to see the original names and IDs of up to 500 modified and 500 deleted records. Revit can mark a related view as modified even when its image looks the same. Check the recorded parameters or positions if they matter to the edit. The record list alone cannot tell which fields changed.

A warning during the model transaction stops the edit. RevitMCP does not dismiss it and continue. Check `reason` for `revit_warning` or `revit_error` and `transaction` for the outcome. IDs in a rollback message may refer to temporary elements that no longer exist. Related workflow steps identify which steps used those elements.

Use `capture=compare` to review both images at the same zoom. If the changes are spread out, **Next area** steps through up to 12 regions. Clear the focus checkbox to see the full view. Check the target IDs and measurements even when the image looks right. **Cancel** discards the request. **Cancel and pause** also stops new work until you resume it in Session.

`create_project_parameter` previews a private copy of the shared parameter file. Use `group_name` to reuse an existing definition and GUID. The operation refuses to add another definition with the same name in a different group. If Revit’s configured file is missing, restore it or specify `shared_parameters_file`. If no file is configured, the default is `%LOCALAPPDATA%\RevitMCP\shared-parameters.txt`. Check `creates_shared_parameter_file`, `created_definition` and `shared_guid` before committing. A new file gets a new definition. Changes to the file since preview stop the commit. Revit Undo covers only the model. It cannot remove a file or a definition written to disk.

## Slow Revit calls

The Setup window selects **Return a job ID after 5 seconds** for new connections. This lets a client wait for a long call or a review without resending the edit. Clear the checkbox to wait on the original call. Existing client entries and the command line keep their original behavior. Clients that send a progress token receive elapsed time every five seconds. To set a delay on the command line, use `"--defer-after", "2"` in the bridge arguments. Choose 1 to 120 seconds, leaving time for the client to receive the reply.

With this option, a slow Revit call returns a `job_id`. Keep the connection open and call `revit_job` with the returned ID. If progress stops, check Revit for a dialog such as a save reminder. Resolve it in Revit and check the same job before sending another edit.

```json
{"action":"result","job_id":"<job_id>","wait_seconds":15}
```

Use `wait_seconds` with `action=result` to wait up to 30 seconds for the original response, including any images. Choose a wait shorter than your client's timeout. Omit it for an immediate reply. If the wait ends or the client cancels the wait, the job keeps running as long as the connection stays open. Use the same ticket again after `retry_after_ms`. Only one job can run on this connection. If another request returns `active_job_id`, use that ID to check the existing job.

Use `status` for the outcome alone or `cancel` to request cancellation. Check the final result. A cancellation request cannot undo a completed operation. Review and preview deadlines still apply. A delayed preview gives its original deadline in `expires_at_utc`. Reading it again does not renew it.

* `phase=waiting_for_review` means Revit needs a decision.
* `status=not_started` means this request did not run. Check `reason` for `busy`, `review_open`, `paused`, `declined`, `review_expired` or `cancelled`. Respect a declined review.
* For `already_committed`, the token was used earlier. Do not apply the edit again. For `document_changed` or `project_check_required`, confirm the project and the recorded outcome before doing more work. After Save As, check the new file too.
* For `time_limit` or `disconnected`, check the transaction and the actual project before continuing.

If Revit cannot confirm that an edit committed or rolled back, the result reports `transaction=Unknown` and `reason=outcome_unknown`. Do not repeat the edit. Inspect the affected elements. A lost reply also leaves the outcome uncertain. Call `get_revit_project_info` to reconnect. Verify the document. If the original Revit process closed, an unpinned bridge can connect to the only matching process. A bridge started with `--pid` stays pinned to that process.

### Recover a lost reply

1. If the original Revit process is still busy, use `revit_job` with `action=status` and the ticket, or `get_revit_diagnostics` with `activity_only=true`. Neither confirms the active project. Full job results, element sets, previews and approvals stay on the original connection.
2. Read `get_revit_project_info`. Reconnecting never repeats the request. Check `interrupted_operation` for the operation, ticket and preview token. If `project_changed` is true, confirm which file is open. If `save_as` is present, check the journal in the open model. The original file on disk can lack the most recent edits. Recheck any IDs from a page with no confirmed source. This can happen before the first project check or while a deferred project check is pending.
3. For an edit, check `get_execution_journal` with the preview token and inspect the model. A token with a matching commit returns `already_committed` on resubmission. The full reply includes `prior_receipt_id` and `undo_observed`. This request makes no change. An absent receipt does not prove the edit failed. The in-memory journal holds up to 100 commits for the open document.
4. If a recent change was wrong, confirm the project and the Undo list before using Undo in Revit. For an export, check the output directory.

Save As to a different path gives an existing project a new document ID. Only the open model keeps its in-memory journal and recent repeat warnings. Each receipt shows the current `document_id` and the `committed_document_id` at the time of the edit. Previous approvals, previews, sets, snapshots and session notes expire. The first save of an unnamed project keeps its ID.

Closing and reopening starts a new journal. Optional local history stays with its original file. Save As does not copy history or its settings.

A new BIM preview replaces the previous one, even if the new edit fails in Revit. Combine related edits in a single workflow. A refused commit reports `not_started` and a reason such as `selection_changed`, `view_changed`, `model_changed`, `expired` or `no_pending_preview`. A token mismatch leaves the pending preview in place.

A `repeat_warning` names a recent receipt with the same move, rotation or copy on the same resolved element IDs. The check includes workflow steps and lasts up to ten minutes in the open document. Check whether the second change is intentional. A different selection, different inputs, a closed project or an evicted receipt can prevent a match. Other operations such as sheet creation and C# have no repeat check. For example, a second sheet can have the same name and a different number.

Revit keeps up to 32 completed job records in memory for up to five minutes. Older responses can expire sooner if they exceed 64 MiB in total. This option applies after the bridge receives a Revit request. It cannot change how long the client waits for a model to generate a tool call.

### Export drawings

`export_views_pdf` and `export_views_dwg` write files immediately. Use a new `output_directory`. For a combined PDF you can also choose a new file name. Revit chooses names for separate sheets and CAD references. RevitMCP stops if an existing export could be replaced. Set `allow_overwrite=true` only to permit replacement.

Use deferred calls for large sets. The export limit is 15 minutes. Once Revit starts writing, a cancellation or deadline can arrive too late. A successful export can include `cancel_requested` or `time_limit_reached`.

Check `files`, `file_count` and `total_bytes` for the primary output. RevitMCP lists additional files it detects, such as plot settings and linked images, in `companion_files`. If you get `export_incomplete` or lose the connection, check the output folder before exporting again. Exports have no preview token or model receipt.

## Tools on demand

**Tools on demand** (`--discover`) keeps the full BIM catalog in the bridge. The seven base tools are listed below. The Setup window also enables `revit_job` by default.

| Tool | Use |
| --- | --- |
| `get_revit_project_info` | Confirm the active document and view. |
| `find_revit_tools` | Look up available operations locally. |
| `revit_read` | Query the model, capture a view or check a plan. |
| `revit_preview` | Try an edit or workflow. Revit rolls it back. |
| `commit_bim_edit` | Keep a reviewed edit with its preview token. |
| `revit_action` | Change selection, activate a view, write a note or export a drawing immediately. |
| `build_house` | Preview or commit a [checked plan](Plans.md). |

**Inspect only** exposes the first three tools. **Model and run C#** adds `execute_revit_code`. Enabling deferred calls adds `revit_job`.

To choose an operation, call `find_revit_tools` with `{"query":"index"}` once. Reuse the list of operations and guide names on this connection. The index explains the scope of common operations and lists limits of the built-in tools. If one name fits, request its schema with `operation`. Use `compare` when several names fit. It shows up to five descriptions, required inputs, top-level choices and keys one level down. Check `unknown_or_disabled` and read the chosen schema before calling. If no name fits, try `query` with the task before ruling it out. Keep the action and its object together, such as "list drawings on sheet A100". Add `intent` to limit the index, search results or guide steps to reads or edits. Edits include immediate actions such as exports. This choice applies to one lookup. Use **Inspect only** to enforce read access. Search results are suggestions. `weak_match` signals limited keyword overlap. Use the index when the wording is unfamiliar. A matched word alone is weak evidence that the operation can finish the task. Check the operation schema before promising an action. Guides describe common steps. Lookup works without an open project and never runs an operation.

| Input | Returns |
| --- | --- |
| `{}` | Topics and guides available to this connection |
| `{"query":"index"}` | All available operation names grouped by route and topic |
| `{"intent":"read"}` | Directory of read operations |
| `{"query":"view filters","intent":"edit"}` | Edit suggestions for view filters |
| `{"guide":"schedules"}` | Steps for inspecting or editing schedules |
| `{"query":"schedules"}` | Operations in the topic, grouped by tool |
| `{"query":"create door schedule"}` | A keyword match, its inputs and other possible matches |
| `{"compare":["filter_elements","summarize_elements","get_element_properties"]}` | Compare filtering, totals and detailed reads |
| `{"operation":"create_schedule"}` | Full input schema for the exact name |
| `{"operation":"create_schedule","field":"fields"}` | Rules for one field. Use dots for nested fields. |

If you know the operation, skip lookup. For example, call `revit_read` to read a schedule.

```json
{"operation":"get_schedule_rows","input":{"schedule_name":"Door Schedule","exact_match":true,"max_rows":5}}
```

`revit_read`, `revit_preview` and `revit_action` take an exact `operation` and its `input` object. Pass arguments directly to the other tools.

- Paged reads default to five rows, or 50 for `table` and `find_intersections`. To continue, pass `next_offset` as `offset`. Set `limit` (or `max_rows` for schedule rows) for a larger page.
- `get_element_properties` returns element details first. Request specific `parameter_names` or set `include_parameters` to `true` for all instance parameters.
- `inspect_view_visibility` counts every target by status. Revit may include a hidden object in the view. A `visible` result alone does not prove that the object appears in print. For large sets, use `issues_only=true` and `limit=500`. Use `include_checks=true` for details.
- With `check_occlusion=true`, a plan, section or elevation reports `partial_overlap` or `full_overlap` for closer host boxes. A larger `depth_ft` is closer, including in ceiling plans. The estimate uses the crop rectangle and the union of up to 64 largest overlaps. `lower_bound=true` means it stopped at that limit. `max_occluders` limits the list shown. A fully covered box can still have visible lines, for example at a fitting. In 3D, `occluded` describes blocked sample rays. `unverified` means the check could not measure coverage. Wireframe skips this check. Review `occlusion_note`. Inspect the drawing for openings, transparency, irregular crops and linked geometry.
- For one model element in a plan, section or elevation, set `check_drawing=true` and omit `issues_only`. RevitMCP copies the view with detailing, hides annotations and limits the close-up to the active rectangular crop. It changes the line color and compares the pixels. If the color has no effect, it tries hiding the element. The test needs a writable document and rolls back.
- Read `drawing_test` for the pixel counts, changed bounds and estimated changed area on paper. A null count means the test skipped that step. If only hiding changes the image, the change may come from a connected part or from an object behind the target. The line color remains unverified. Zero changed pixels cannot establish that the element is hidden. Check the original view or a plot before relying on the drawing.
- `diagnose_element_graphics` groups properties by the setting that controls them. Each group names a possible edit in `operation`. Check the affected elements and template locks before previewing it. Set `include_trace` to `true` to inspect every layer.

### Read a large reply

Each tool returns at most 12 KiB in its main JSON text block, including script results. The size limit applies to that text. The MCP message can also include structured data, protocol fields and separate image blocks. For saved model replies, compare `source_document_id` with the current project ID. A stored page retains the old values through edits and project changes. When a reply has `result_page`, `read` suggests one starting point. Read each `omitted` path you need before acting. `values_from` on a saved page identifies a rolled-back preview or a committed edit. IDs created in a preview are temporary. A path such as `/result/steps` points into the original reply. If `unlisted_fields` is positive, use `format=keys` to inspect the object. The client can read any part of the saved JSON on the same connection.

```json
{"operation":"get_result_page","input":{"result_id":"<result_id>","path":"/elements","fields":["element_id","name"],"limit":5}}
```

In Tools on demand, send this to `revit_read`. In Tools by topic and Direct tools, call `get_result_page` with the contents of `input`. The bridge reads the saved reply locally. Omit `limit` to let the bridge choose the page size. `fields` selects keys directly on each row. To read nested properties, use their path, for example `/elements/0/typed_properties`. Check `missing_fields` when rows differ. For many rows, add `format=table` with `fields` to return one `columns` list and compact arrays in `data`. Each pair in `missing_cells` gives the zero-based row and column on this page where a field was absent. Other nulls are stored values. Use `format=text` and concatenate all text pages before parsing to recover the exact JSON.

When `partial` is true, the initial count and `has_more` describe what Revit returned. Follow each `get_result_page` reply's `next_offset` until it is null to read all `saved_rows`. If `source_truncated` is true, the saved rows are only a subset. Use the original query's `next_offset` to ask Revit for more matches.

A single element may have more properties than one page can hold. If you get a `field_page`, merge its `data` at its `path`. Read each `omitted` path separately, without `fields`. For more fields of the same object, pass `field_page.path` and `field_page.next_offset` as `path` and `offset`, keeping the same `fields` selection. Finish the object and its omitted paths before using the outer `next_offset` for the next row.

The bridge keeps up to 64 large replies and 32 MiB of JSON per connection. Pages preserve the original values. Query the model again for current values. A reply expires after ten minutes without access. Disconnecting clears the cache. If an edit result is missing, check the [execution journal](#check-what-changed) before doing anything else.

## BIM tools by topic

Choose **Tools by topic** (`--compact`) for clients that use the following groups. `get_revit_project_info`, `list_levels`, `get_result_page`, `capture_revit_view` and `lookup_revit_api` stay separate. Modeling connections add `commit_bim_edit` and `build_house`. Only a code-enabled connection adds `execute_revit_code`.

| Topic | Operations |
| --- | --- |
| `bim_project` | Check connection, update project info, coordinates, phases, worksets, links, health audits, execution journal, model-state snapshots/diffs, notes, and multi-step workflows. |
| `bim_elements` | Filter, count, inspect families, and store sets. Read linked models. Select, move, copy, rotate, retype, pin, or delete elements. |
| `bim_parameters` | List/create project parameters, inspect element fields, update values with expected values and units, or sync values with conflict policies. |
| `bim_geometry` | Measure gaps and inspect hosts, dependents, openings, references, MEP connections, material quantities and intersections. Repair wall openings. |
| `bim_graphics` | Diagnose full override precedence, list line/fill patterns, edit element/category/subcategory/filter overrides, and control isolation. |
| `bim_materials` | Create and edit materials, change layer materials, paint faces, or remove paint. |
| `bim_model` | Create grids, levels, walls, columns, beams, floors, ceilings, roofs, and rooms. Load families, resolve placement, and place hosted instances. |
| `bim_views` | Map elements to image boxes, diagnose visibility/clipping/occlusion, create plans/sections/elevations/callouts/3D views, fit crops, set scale and [adjust the plan view range](#change-a-plan-cut-height). |
| `bim_schedules` | Inspect rows and fields, compare results, create, edit, duplicate, split/merge segments, and remove schedules. |
| `bim_annotations` | Place and edit tags (orientation, rotation, leaders), clone/resize editable tag families (`edit_tag_family`), dimensions, spot dimensions, text, detail lines, revision clouds, filled regions, and detail components. |
| `bim_sheets` | Manage title blocks, revisions, viewports (place/reflow/move/align/remove), schedules, layout checks, and PDF/DWG exports. |
| `bim_plans` | [Check a structured plan and match project types](Plans.md). |

Call a topic with `{}` for names, `{"help":true}` for an index with inputs, or `{"schemas":true}` for every schema in the group. For example, call `bim_schedules` with the first input to inspect one operation or the second to read rows.

```json
{"operation":"get_schedule_rows","help":true}
```

```json
{"operation":"get_schedule_rows","input":{"schedule_name":"Door Schedule","exact_match":true,"max_rows":5}}
```

Choose **Individual tools** (`--direct`) to expose each operation by name. Call `get_schedule_rows` with the contents of `input`. Both `--compact` and `--direct` keep their original query defaults for page size, properties and graphics. The bridge splits large replies in every mode. If your client restricts tool names, allow `get_result_page` in these two modes.

## Reuse element sets

`filter_elements`, `get_active_selection`, `get_active_view_elements` and `map_view_elements` can keep all matches in Revit. For image picks based on overlapping boxes, use `store=true` to save the candidates. Use `limit=0` for just the count and `result_handle`. With `count_only=true`, a nonempty result can have `has_more=true` and no `next_offset`. Request a positive limit to see the first rows. Pass the handle to another tool to work with the whole set. A page limit only controls how many rows you see.

For example, count doors by level and fire rating with `revit_read`.

```json
{"operation":"summarize_elements","input":{"category_name":"OST_Doors","parameter_names":["FAMILY_LEVEL_PARAM","FIRE_RATING"]}}
```

Copy one group's `where_all` into `filter_elements` with the same scope. It matches the displayed values, including units. Missing, blank and ambiguous values have distinct states. Use two to six parameter names. For a single field use `group_by=parameter` and `parameter_name`.

For a list of values, request a `table` on `filter_elements`. Use `level_ids` from `list_levels` to cover several levels in one request. The following example reads the mark, nominal width in millimetres and fire rating.

```json
{"operation":"filter_elements","input":{"category_name":"OST_Doors","table":{"ALL_MODEL_MARK":"display","DOOR_WIDTH":"mm","FIRE_RATING":"display"}}}
```

Read each row in `columns` order. Check `page_fields` for instance and type counts, missing values and zeros on this page. Use `get_linked_elements` with `link_instance_id` and the same `table` for a linked model. Linked IDs belong to the link.

### Total quantities

Ask for `measures` to calculate quantities in Revit without fetching every element. This request totals the reported wall length, area and volume by level for the main model and the primary design options.

```json
{
  "operation": "summarize_elements",
  "input": {
    "category_name": "OST_Walls",
    "primary_design_only": true,
    "group_by": "level",
    "measures": {
      "CURVE_ELEM_LENGTH": "m",
      "HOST_AREA_COMPUTED": "m2",
      "HOST_VOLUME_COMPUTED": "m3"
    }
  }
}
```

Top-level `totals` cover every matching instance, including groups on later pages. Use `limit=0` to skip the group rows. A `null` sum means there is no complete total. Check `missing`, `blank`, `zero` and `measured`. A `subtotal` covers only the measured instances. A type value contributes once per matching instance.

Check `query_scope` for the model and filters used. For a phase filter, use the exact ID from `get_project_context`. Some projects use phase ID 0. If the matches lack a requested measure, `measure_suggestions` can list keys from one sample that accept the same units. When a filter on that measure returns no matches, the sample can come from `condition_exclusions`. RevitMCP never substitutes a different measure.

Use the parameter that describes the quantity you want. To total the length of rigid pipe by piping system type, call `summarize_elements` with this input.

```json
{"category_name":"OST_PipeCurves","group_by":"parameter","parameter_name":"RBS_PIPING_SYSTEM_TYPE_PARAM","measures":{"CURVE_ELEM_LENGTH":"m"}}
```

The total excludes fittings. The query uses the host project unless you choose a link. `main_model_only` excludes design options.

On a structural member, `INSTANCE_LENGTH_PARAM` gives system length and `STRUCTURAL_FRAME_CUT_LENGTH` gives cut length when the family provides them.

### Check the scope

- By default, level filters and groups use the assigned level. Some families have a separate reference level. Set `level_parameter` to an instance field such as `INSTANCE_REFERENCE_LEVEL_PARAM` when grouping or filtering. A table's `level_id` always shows the assigned level.
- `level_scope.without_level` counts elements without a level on the chosen basis before other parameter filters run. Use `without_level=true` instead of a level ID to select them. To inspect a type group, pass its ID as `type_id`.
- For a loaded link, pass `link_instance_id` to `summarize_elements` and use `get_linked_elements` for the matching rows. Get the link's level IDs with `category_name=OST_Levels`. Reuse the same scope and `where_all` when inspecting a linked group. Host views, sets and snapshots cannot select linked elements.
- Use `blank_or_missing` in `conditions` to find unset values. The `missing` operator finds absent parameters (`null`). The `blank` operator finds existing parameters with no value (`""`).
- `condition_exclusions` lists excluded values by condition, with up to three example IDs. Condition indices start at 0. Both ends of a range can refer to the same elements. Do not add those counts. With `match=all`, `multiple_field_exclusions` reports elements with flagged values on several fields separately. `matched_zeros` shows zero measurements in the result. Check zero widths before using a count. Nominal width does not establish the clear opening.
- If you edit a filtered set, read `attention.set_exclusions`. It shows up to five groups of excluded values with one example ID each. If `more_exclusions` is true, inspect the filter results for other groups. Counts can overlap. A group with `rechecked=false` describes an earlier snapshot. For example, a width filter can leave out a door whose nominal width is zero. Check that door before reporting how many doors need review.
- `phase_scope` shows mixed creation phases or demolished elements in the results. Use `phase_id` with `phase_statuses` to count one phase. A view filter also depends on the visibility settings of that view.

A category field accepts one local name or one `OST_` key. Where `category_names` is available, use a separate array entry for each category. For an unknown category, check the suggested names or use `get_revit_schema_context` with `kind=category` and `name_contains` in the host. RevitMCP will not substitute a suggestion.

Use `resolve_revit_targets` to check several names in one call. For example, pass `{"query_terms":{"category_name":"Doors","level_name":"L1","parameter_names":["Width","DOOR_WIDTH","Fire Rating"]}}`. Select the level ID if several names start with L1. If a row says `needs_category`, choose the correct category key and repeat the lookup.

Both `resolve_revit_targets` and `get_revit_schema_context` sample parameters unless you supply `element_ids`. With a category, the sample takes one instance per type and reads that type too. If there are no instances, it checks loaded types. `parameter_sample_limited=true` means it reached 32 types or scanned 2,048 instances with more available. Without a category, the sample includes project definitions. A matching name alone cannot show which elements have the field. Check up to 25 target IDs at a time before editing.

With explicit IDs, `matched_count` counts targets with that parameter on the element or its type. `missing_element_ids` lists the rest. `parameter_owner_ids` identifies every element and type scanned. If a unique key applies to only some targets, `resolve_revit_targets` returns `some_missing` and leaves `resolved` empty. Check the missing IDs before narrowing the edit.

A name can refer to several parameters. Text comparisons in `conditions` accept duplicates when the displayed values agree. Exact groups use a separate `ambiguous` state. Check `where_exclusions` for duplicate names excluded from a group. Display names are case-sensitive. `resolve_revit_targets` accepts built-in aliases. For example, Revit can return `GENERIC_WIDTH` for `DOOR_WIDTH` because both use the same parameter ID. For a measurement or conflicting values, use the exact built-in key, GUID or `id:<number>` from `list_element_parameters`. A table cell with `ambiguous_keys` lists the choices.

Unscoped counts and sums can include alternative designs. Check `design_option_scope.non_primary_count` before using a total. Use `main_model_only`, `primary_design_only` (main model plus all primary options), or one `design_option_id` from `get_project_context`.

### Save a selection

Read `get_active_selection` first. If any pick is a linked element or part, the reply lists `references` for the whole selection. It stores no host set. Keep each `linked_element_id` with its `link_instance_id`. The tool rejects `use_active_selection` with this mix to avoid acting on an entire link or parent element.

Use `label` to name a filter. Call `list_stored_elements` to find a set again. Supply its handle to inspect its filter and compare membership with the current model. If `current=false` and a saved member is missing or replaced, `stale_source_handle` identifies the set to rebuild first. `missing_or_replaced_id` gives the first affected ID. A member that still exists but no longer matches the filter appears in the removal count without a missing ID. Rebuild its refinements too.

- In Tools on demand mode, the bridge sets `verify_on_edit=true` for element filters, parameter refinements and view queries. A preview or commit stops if a member joins or leaves, even if the count stays the same. Check the scope and run the filter again.
- Reads keep the original IDs and fetch current values. To edit a fixed selection, set `verify_on_edit=false` when filtering, or call `store_elements` with the handle and `snapshot=true`. Revit still checks each member's identity. A `where_change` filter needs the original snapshot to recheck the change. If you need the IDs after the snapshot expires, save a fixed selection while it is available. Use `expected_value` to guard a parameter's prior value.

Each connection can hold 12 sets and 100,000 members in one document, up to 50,000 per set. Edits may have lower limits. Use `store=false` to skip storage. Automatic storage can replace an unreserved set that no other filter needs. `store=true` reserves a set and can replace an older reservation. Until the pending preview expires, is used or is replaced, its input sets and their sources keep their slots. Check for a `storage_warning` if no handle comes back.

## Check what changed

1. Call `snapshot_model_state` before an edit. List the parameters to check in `parameter_names`. Set `include_locations`, `include_materials` and `include_warnings` as needed. Include nearby elements to check for side effects. Keep the `snapshot_id` if you might reconnect.
2. Preview the intended edit by handle, review the result and use `commit_bim_edit` to keep it. Revit can assign different element and workset IDs on commit. Use the IDs from the commit result. A `changed_handle` means the modified IDs exactly match the set. For `changed_delta`, start with `base_handle`, remove `except_ids` and include `additional_ids`. Check creations, deletions and warnings separately.
3. Call `diff_model_state` with the snapshot ID and, if available, `allowed_changed_handle`. Use `allowed_changed_ids` for an explicit list. If you supply neither, `unexpected_change_count` is null. `unchanged` applies only to the fields in `scope`. Check `not_compared` and the measured values. With Tools on demand, the default groups identical field changes. A single element can change several fields. Pass a group's `where_change` to `filter_elements` to find instances that still match that exact change.
4. Use `group_changes=false` for individual changes. Set `max_diffs` and follow `next_offset` for later pages. When specifying a page size, set `group_changes=true` to page through groups.

To find a snapshot ID again, call `get_execution_journal` with `kind=snapshots`. This lists snapshots from the current connection and shared snapshots for the open document. Check the timestamp and scope. Labels can repeat.

To make a snapshot discoverable after a reconnect, set a `label` and `share_in_journal=true` when taking it. This lets other clients of the open document find the ID. Anyone with the ID can compare the recorded values until the snapshot expires.

After a disconnect, confirm the same open document with `get_revit_project_info`. Look up the commit in `get_execution_journal` by preview token, receipt ID or operation. Saved workflows appear under `plan_and_execute_workflow`. Check the live elements before retrying. Journal entries are historical, and undo can change the model. RevitMCP keeps up to 16 snapshots and 100 commit receipts in memory per open document. Large snapshots can expire sooner. A preview retains its own baseline until it expires.

### Verify before keeping an edit

Use `expect` on `snapshot_model_state` when the outcome is known. For example, the following snapshot checks a subset of doors against **all** doors.

```json
{
  "operation": "snapshot_model_state",
  "input": {
    "category_names": ["OST_Doors"],
    "parameter_names": ["ALL_MODEL_INSTANCE_COMMENTS"],
    "expect": {
      "changed_handle": "<doors-to-edit>",
      "values": {"parameter:ALL_MODEL_INSTANCE_COMMENTS": "Reviewed"},
      "strict_records": true
    }
  }
}
```

Pass the returned `verify_snapshot_id` with the edit or workflow in `revit_preview`. RevitMCP checks the baseline at the start of the preview and again before commit. Each pass must produce the expected changes without new warnings. A failed check rolls back the edit. Keep the preview only after checking its verification and measurements.

* `changed_handle` or `changed_ids` requires the exact changed set. Use `removed_ids` for actual deletions. `changed_count`, `added_count` and `removed_count` count changes in the captured scope. Counts default to zero unless implied by IDs. A change in view membership can affect these counts.
* `values` specifies every expected change to captured fields on each changed element. Use final strings in Revit internal units or `null` for blank. Keys are `parameter:NAME`, `type_id`, `location` or `materials`. Omit elements already at the target value. Verification treats empty and unset text as blank. The `expected_value` precondition on a parameter write checks the exact raw value. After clearing text, read it again before a later write.
* Inspect `changed_fields`, `other_changes`, `type_owned_values`, `unverified_record_count` and `records_inspected`. The extra checks compare accessible instance parameters, location or bounds, type, materials, pin state and family flips. A count of new elements cannot validate their geometry.
* `strict_records` requires `values` when you expect existing elements to change. It blocks extra measured changes, type-owned changes through an instance, workset creation and unreadable records. If you have independently identified incidental records, pass specific `ignore_record_ids` with the expectation. They remain listed as unverified. You cannot ignore a detected change or an unreadable record. Check `unverified_record_ids_truncated` before relying on the list. Split the edit if it exceeds the inspection limit or has more than 50 unverified records.

### Session and local history

Open **Add-Ins → RevitMCP → Session** to inspect recent operations. Each Revit process accepts up to eight connections. Close an unused client to make room. **Automatic commits** identifies connections that requested a commit without a dialog.

After an Undo, Revit can lose Redo when a tool creates temporary views or previews an edit. While RevitMCP sees pending Redo steps, it returns `redo_pending` before those calls. Full images of existing views, parameter reads and schedule field lists remain available. Finish Redo in Revit first. If the user chooses to discard Redo for a new edit, pass `allow_clear_redo=true` on that preview only. Saved workflows do not retain this choice.

**Pause** blocks new work, cancels queued work and clears previews and script trust. A running operation can finish. During a review, **Cancel and pause** also declines the current request. After **Resume**, read the active project and preview again.

Use `get_revit_diagnostics` with `activity_only=true` to check pause state, queue depth, `waiting_for_review` and timings for this connection. During a long call, use another connection for the queue state or [defer the call](#slow-revit-calls) first.

Local history is off by default. **Keep history** records up to 50 commits for this saved, local, non-workshared project. The unencrypted files in `%LOCALAPPDATA%\RevitMCP\<year>\History` include times, operations, counts, sample IDs and hashes for matching. They omit scripts, parameter values and project paths. Connected clients can read these receipts. **Forget history** stops recording and removes this project's local history. Uninstall leaves local history in place.

After a restart use `get_execution_journal` with `kind=history`. A receipt records a commit. The sample compares element versions with an observed save. Changes can occur between the commit and that save. Check `state`, `history_incomplete` and current values. An empty result never proves that an edit failed.

## Find and edit existing elements

1. Read `get_revit_project_info`. Confirm the project, `document_id` and active view. Use `get_active_selection` for selected elements. Use `list_levels` for level IDs. Revit lengths are in feet unless the field or unit says otherwise.
2. Find the targets with `revit_read`. This example asks for doors at least 900 mm wide. `store: true` reserves the matching set while you inspect the doors.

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

3. Check `total` and confirm the intended scope before editing. Use `summarize_elements` with the returned `result_handle` to check the counts by level or type. Use `list_element_parameters` to resolve duplicate display names. A built-in key identifies one field. A type parameter can affect many instances.
4. For a graphics or visibility issue, run `diagnose_element_graphics` or `inspect_view_visibility` first (or inspect `get_element_graphics`, `get_category_graphics`, and `list_view_filters`). If the cause is a per-element line override, call `revit_preview` as shown below. Replace the example IDs with the verified IDs. The edit restores both line colors and preserves other overrides. To target a stored set, replace `element_ids` with `result_handle`.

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

For a door panel or glass subcategory, call `get_category_graphics` with `parent_category_name` set to `OST_Doors`. Pass the returned subcategory IDs, including negative built-in IDs, to `set_subcategory_graphics`. Use `default` on a line weight to clear that weight.

For surface and cut patterns, use `list_graphic_patterns` to find a drafting pattern. The foreground fields start with `surface_fill` or `cut_fill`. The background fields start with `surface_background` or `cut_background`.

* To recolor existing hatches, pass `"surface_fill_id": "keep"` with `"surface_fill_color": "#384858"`. Each target keeps its pattern. A fill color alone sets a solid pattern.
* To hide the hatch and keep the background, set `surface_fill_visible=false`. Set it to `true` to show it again.
* To remove a pattern and its color, set the corresponding ID to `default`. For example, `surface_background_id=default` leaves the foreground intact.

When you override element graphics, `verified` counts settings Revit retained. Check `in_view_count` and `outside_view_ids`. For new overrides and visible, enabled selection filters, the preview withholds the commit token if it cannot confirm any target in the final view. Check the view, range and filters. Use `allow_empty_view=true` only to prepare settings for later. You can still reset old overrides. Temporary isolation requires a target in the view.

Revit can include objects that are obscured or outside a crop. Use `inspect_view_visibility` to check the cause and `capture=compare` to see the effect. Check `attention.image_comparison` if the images look identical. A change in the model can have no visible effect at the chosen scale.

### Load families and set up curtain walls

`load_family` stages the `.rfa` file alone. Use `symbol_names` for types saved in that file. A separate `.txt` type catalog can list sizes the file does not contain. Omitting `symbol_names` loads the embedded types. Check the returned `types` and inspect the dimensions before placing instances. If the size exists only in the catalog, load it in Revit first.

When you use `duplicate_element_type`, check the copy's Type Mark (`ALL_MODEL_TYPE_MARK`). If it inherited a mark, give the copy a unique one with `update_element_parameters` and `allow_type_edit=true` before placing instances.

For a new curtain wall, set the grid spacing, panels and mullions on an unused wall type first. Create the basic walls with `create_walls` and commit them. In a separate preview, use `change_element_type` on the committed wall IDs.

On an existing curtain wall, changing the type or spacing can cause Revit to delete grids, panels or mullions. RevitMCP rolls back the edit if it detects unexpected deletions. Inspect the affected elements with `get_element_relationships` before deciding which parts to replace in Revit.

### Change a plan cut height

Read `get_view_settings` with the plan's `view_id`. Each plane in `view_range` reports its level, offset and project elevation. An unlimited plane has no fixed elevation. Check `valid`, `errors` and `template_controlled` first.

To set the cut plane 1,200 mm above its existing level, send this to `revit_preview` with the current document and view IDs.

```json
{"operation":"update_view","input":{"document_id":"DOCUMENT_ID","view_id":123,"view_range":{"cut":{"offset_mm":1200}},"capture":"compare","capture_view_id":123}}
```

Use `top`, `cut`, `bottom` and `depth` to adjust several planes together. Each takes an offset in `offset_mm` or `offset_ft`. Leave the base unchanged or set `level_id`, `reference=current` or `reference=unlimited`. An unlimited plane cannot take an offset. For a view with `view_type=CeilingPlan`, set `cut` and leave out `bottom`. It looks up from the cut plane. Check `view_family` to distinguish a reflected ceiling plan from an upward structural plan. For dependent plans, review the other dependents and change the primary view.

Compare `previous_view_range`, `view_range` and the images before using `commit_bim_edit`. For a relative level above or below that Revit does not resolve, the level and elevation can be null. Check local plan regions and underlays in the drawing. They can show elements outside the main range.

### Style a view by parameter

Use `create_selection_filter` for a fixed list of elements. Use `create_parameter_filter` for a filter that follows parameter changes. Revit updates the matches after the edit.

A Revit filter distinguishes an unset parameter (`has_no_value`) from text set to an empty string. A negative text rule such as `not_contains` can match an unset parameter. To find incomplete data, use `filter_elements` with `blank_or_missing`. Check the count in the filter preview before you attach it.

1. Call `list_view_filters` with `project=true` and `name_contains`. To inspect an existing filter, pass its `filter_id` alone. To check which filters affect one view and in what order, pass the `view_id`.
2. Call `list_filter_parameters` with `category_names` to get keys that all the categories support. Some readable parameters cannot be used in a view filter.
3. Use `revit_preview` to create the project filter and attach it to a view. Replace the IDs, name, field and value below. Set `expected_count` to the number of matching instances across the host project, including elements outside the view.

```json
{
  "operation": "plan_and_execute_workflow",
  "input": {
    "document_id": "1234-5678",
    "steps": [
      {
        "operation": "create_parameter_filter",
        "input": {
          "filter_name": "Doors for review",
          "category_names": ["OST_Doors"],
          "rules": [{"parameter_name": "ALL_MODEL_INSTANCE_COMMENTS", "operator": "equals", "value": "Review"}],
          "expected_count": 12
        }
      },
      {
        "operation": "set_view_filter",
        "input": {"view_id": 101, "filter_id": "$1", "color": "#BC3240", "projection_weight": 5}
      }
    ]
  }
}
```

`$1` refers to the filter created in the first step. The rules default to `match="all"`. Use `"any"` to accept any rule. Use `value` and `unit` for measurements or `element_id` for references. Use `has_value` and `has_no_value` without either input. These operators follow Revit's rules for whether a parameter has a value.

For dashed lines, use a line pattern ID from `list_graphic_patterns` in `projection_pattern_id` or `cut_pattern_id`. Use `"solid"` for a continuous line or `"default"` to remove that override.

Inspect the preview and use `commit_bim_edit` to keep both steps as one Undo action. Read the committed filter again and inspect the view. A view template, filter order or individual override can affect the result.

### Identify an element in an image

Call `revit_read` with `{"operation":"capture_revit_view","input":{"capture":"visible"}}` for the current zoom. To inspect another view without switching tabs, use the default `capture=active` and pass `view_id`. Add `focus_ids` for a close-up.

A point or region requires the `frame_id` from the image. Pass it to `map_view_elements` on the same connection. For a point one quarter of the way across and halfway down the PNG, use the following input to `revit_read`. Replace the sample ID.

```json
{"operation":"map_view_elements","input":{"frame_id":"0123456789abcdef0123456789abcdef","point_norm":[0.25,0.5]}}
```

- In a 3D view, check `surface_hit`. The nearest face can be glass. `no_face` means Revit found no model face. Symbols and meshes can still be visible. For nested families, check `part_id` and the outer element ID. A linked face identifies the link and the linked element separately.
- A 2D point returns ranked candidates. A wall, its window and a tree can overlap. Use `category_names` to narrow the search. For thin lines, try `tolerance_px` up to 12. Check `outside_box_px` on near misses. Confirm the target in a preview before changing it.
- On a sheet, the first call returns placements. For a plan, section, elevation or drafting view, repeat the same point with the same `frame_id` and add `viewport_id` set to the placement's `element_id`. Coordinates stay relative to the original image. The reply identifies the sheet, viewport and underlying view. For a 3D viewport, capture its `placed_view_id` separately. A placement that crosses the paper edge returns only the part on the page, with a note. A before and after comparison needs the whole placement on the page.
- Use `drawing_point_ft` to place a note or detail line in the returned view. This point lies on the drawing plane. For a sheet, `sheet_point_mm` measures from the lower left of the paper. A gap or overlap between split crop regions can leave the point undefined.
- To pick through a link, first find the instance using `category_names=["OST_RvtLinks"]`. Repeat the point with its `link_instance_id` in a plan, section or elevation. You can narrow the search with `linked_element_ids`. These results stay separate from host sets.
- A broad search skips annotations. Specify an annotation category such as `OST_Grids` or `OST_DoorTags`, supply an annotation ID, or set `include_annotations=true`. An explicit `false` excludes annotations. For a 2D point on a tag, `element_id` identifies the tag. Check `local_target_ids` or `linked_targets` for its targets.
- On a sheet, filter by `OST_Viewports` for viewport placements. Use the placement ID as `viewport_id` on a second call to look inside the drawing.
- For a rectangle use `region_norm` with left, top, right and bottom fractions. Boxes can include objects behind others. Check the IDs before editing. Use `store=true` only if you want to save all matching candidates as a set.
- Only the latest capture can be mapped. Capture again after a model change or a change to the visible zoom. If there is no `frame_id`, use the image for inspection only. This includes temporary 3D views, isolated views and the visible zoom in perspective. Omit the frame, point and region to list estimated full-view bounds.

The current zoom can show selection highlights. A selected object can appear translucent. Check `selected` in `diagnose_element_graphics` before changing colours. For a full view, close-up or edit comparison, RevitMCP temporarily clears the selection during PNG export and restores it afterwards. If Temporary Hide/Isolate is active, Revit can export hidden geometry. Use `export_element_snapshot` with `element_ids` and `isolate=true` to request an isolated image.

### Measure a gap

Use `revit_read` to measure between two straight, vertical, parallel basic walls. Replace the IDs. For `elevation_ft`, add the height above the level to `project_elevation_ft` from `list_levels`.

```json
{"operation":"measure_distance","input":{"element_ids":[123,456],"elevation_ft":4,"station":0.5,"length_unit":"mm"}}
```

`find_intersections` checks host sources in pages of 50 by default. Set `limit` up to 500. Its product with `max_hits` (50 by default) cannot exceed 25,000. Read `complete`, `checked`, `not_checked` and `coverage_note` before reporting a result. `reported_hits` counts source-hit pairs. `hits_by_category` splits them by target category. Treat a hit as a candidate for review. A pipe through a floor may be intentional. A pair can appear in both directions. Check `empty_categories` and `unsupported_categories` for gaps in the target scope. Revit's interference rules can omit joined geometry and unsupported categories. This check does not measure clearance.

`target_count` counts instances in supported target categories. For links, `nearby_pairs` counts the source and target pairs that passed the bounding box check on this page. A target can count once per source. `sources_with_nearby_targets` counts those sources. If both counts are zero, check the link placement and categories. Closed target worksets make coverage uncertain. Revit can still return hits from a closed workset. Review `closed_target_workset_count` and the first ten names in `closed_target_worksets`. Check with those worksets open before ruling out other hits.

For a large check, store the sources with `filter_elements` and pass the `result_handle` with `format=pairs`. Try `limit=500` for pipes. Start smaller for complex families. A page can stop early between sources after four seconds (`page_time_limited`). This returns ID pairs in the order shown by `columns`. Keep each linked ID with its `link_instance_id`. Check `source_issues` for skipped, incomplete or truncated sources. For names, use `format=hits` to keep sources with hits or an inconclusive check. The default `format=full` includes clear sources too.

For both compact formats, `count` counts returned rows and `source_count` counts sources on this page. `total`, `offset` and `next_offset` refer to the source set. Start at 0 and follow `next_offset` until null, even if a page has no rows. Check `page_complete` on each page and add the `checked` counts. The sum must equal `total`. `outside_page` counts sources on other pages. `page_inconclusive` counts sources on this page that the check could not resolve. `complete` refers to the whole scope in a single call.

Pass the first page's `scan_id` on every subsequent call. It checks the open document, model revision, ordered source IDs and target scope, including the view's target IDs, closed worksets, `max_hits`, and the placement and version of a linked model. For example, changing the selection can change the sources without changing `model_revision`. If the check fails, discard the earlier results and start at offset 0 without `scan_id`.

For a coordination check, use `inspect_revit_links` to identify the placement. Supply host `element_ids` or a host `result_handle`. Without a link the check uses host targets, optionally in one `view_id`. To check a linked trade, send the same sources with the target `link_instance_id` and its `category_names`. Omit `view_id`. Repeat separately for each placement. `complete` applies to the selected scope only.

For example, to check host walls against rigid ducts in one link, pass this input to `find_intersections`. Replace the IDs with the IDs from the open host.

```json
{"element_ids":[12345,12346],"link_instance_id":67890,"category_names":["OST_DuctCurves"]}
```

Linked hits use `linked_element_id` with `link_instance_id`. Keep both when looking up the hit. The link check transforms host solids into link coordinates. It tests for positive overlap volume using Fine detail on both sides. Contact alone does not count. A source can include attached parts, insulation and lining. On named hits, `source_part_id` identifies the host element or attached part that produced the first overlap. `first_overlap_mm3` gives the volume of that solid pair only. It measures neither total overlap nor depth. A small overlap can be real or the result of geometry tolerances. `small_first_overlap_count` counts reported pairs below 1,000 mm³ when present. `small_first_overlap_samples` lists up to ten of them. Check these before editing. A mesh, curtain wall or failed solid check can leave a source unresolved. Check each incomplete row for the reason. Include separate target categories such as curtain panels, mullions and insulation. Model-wide checks can mix phases and design options. The host check uses Revit's interference rules and may miss detail that appears only in Fine geometry.

For `check_wall_openings`, review `status_counts` on each page. Unknown and unconfirmed openings count toward `not_checked`.

`station` runs from 0 to 1 along the shared length in the direction of the first wall. At the midpoint, RevitMCP cuts across both walls. It returns the distance between the facing surfaces and the separate distance between the location lines. A cut through an opening can return `measured=false` and no distance. Only the two walls are checked.

For a point measurement, supply `start_ft` and `end_ft` in host model coordinates. You can use `surface_hit.point_ft` from two picks. `vertical` is the signed change in elevation. The default length unit is feet.

To inspect solids along that line, include `element_ids` or a `result_handle` for up to 256 elements. For one loaded link use `link_instance_id` and `linked_element_ids`. Each span starts and ends at a distance from the first point. A line along a face counts as contact. Check `complete`, `unavailable` and `crossed_count`. RevitMCP includes shared family components, railing handrails and top rails, and attached duct or pipe insulation and lining. For a curtain wall, find the panels and mullions with `get_element_relationships` and measure those parts.

Only a gap with `bounded=true` runs between two solid faces. Other gaps reach a line endpoint. `complete` refers to the selected geometry along this line. Other obstructions can still cross the route.

### Inspect MEP connections

Check for open piping connectors in the host project. Run this through `revit_read`.

```json
{"operation":"inspect_mep_connections","input":{"domain":"piping"}}
```

A domain scan checks MEP curves, family instances and fabrication parts. Use `piping`, `hvac` or `cable_tray_conduit`. A category filter narrows the scan. For example, `OST_PipeCurves` omits fittings, valves and equipment. Use `phase_id` with `phase_statuses` to limit owners by phase. Connections can reach outside that scope.

- By default, `total` counts open connectors. `matching_elements` counts their owners. A tee with two open ports counts as one owner. `owners_in_domain` counts elements with a supported physical port or connection face. `owner_counts` splits these elements by state. `by_domain` and `by_category` give totals before the state filter. `open_ends` counts only End connectors.
- Use `connection_state=all` to trace physical peers. A partly connected pipe occurs in both the open and connected sets. To get one row per element, use `owner_state` instead. Choose `fully_open`, `partly_connected`, `fully_connected`, `surface_only` or `all`. Use `no_connection` to include fully open elements and equipment with only connection faces.
- Revit can report two ports at the same point with different states. A panel's main surface is a container. `electrical_peer` identifies an electrical port joined directly to conduit or cable tray. The scan excludes circuits. `outside_domain` counts connectors outside the requested domains. `outside_domain_elements` counts elements that have connectors but no supported physical port or face in scope. Exclude those elements from the connection rate. Positions and surface normals use host axes. Positions are in feet and sizes in millimetres.
- Check `complete` before using the counts. An empty scope or a failed connector read gives no editable set. `without_connectors` counts elements with no connector manager or ports. `page_details_incomplete` flags missing details on the requested page. An open port can be intentional.
- Query each loaded link separately with `link_instance_id`. Keep that ID with any `linked_element_ids`. Linked results are read-only. Before an edit, a verified host set checks membership, face count and each selected owner's port IDs, kinds, domains and open states. Read the ports again to check peer identity, size and position.

### Inspect annotations

A fire rating and a door number can use different tag types. To find doors that need numbers, use the same host tag type for the count and the edit.

1. Look up the number tag with `list_annotation_types`, `kind=tag` and `category_name=OST_DoorTags`.
2. Call `filter_elements` with `category_name=OST_Doors`, `view_id`, `tag_status=untagged` and the `tag_type_id`. Use `limit=0` for counts and a `result_handle`.
3. Pass that handle, view and tag type to `tag_elements_by_id`. Set `skip_existing=same_type` to keep existing ratings and add missing numbers. Review the image before committing. Check the view again after commit.

For a small group of new tags, set `auto_layout=true` and `capture=detail`. Use up to eight independent tags without leaders in one plan, section or elevation. RevitMCP checks their positions together. It searches within 24 mm of the target on paper. With an explicit `offset_mm`, it limits movement to 15 mm from the requested position. Existing tags stay where they are.

Each head must stay within 24 mm of its target on paper, with a 1.5 mm gap from measured text, other labels and linework. In a plan, a door or window tag must align with the opening. The check uses its nominal width or, if unavailable, a 1.5 mm tolerance from the centre. For point families, the entire tag box must be closer to its own insertion point than to another visible point family in the same category and model placement. Use leaders for targets that coincide in plan.

The plan check uses visible wall axes in the host. For an opening, it can check the wall solids at mid-height to distinguish a lining with a cut from a solid wall. Inspect the image for linked walls, stacked elements and ambiguous targets. Sections and elevations use drawing clearance alone. If a group fails, the preview returns `commit_blocked` without a token. Check `layout_issue` on each tag. Omit those targets from the group or use leaders and omit `auto_layout`.

Inspect each detail before committing. Distant groups can produce separate images with `focus_ids`. Check that each label clearly identifies its host. The commit uses the reviewed positions and checks them again before keeping the edit.

By default, any existing tag prevents placement, including a hidden one. Both modes check tags owned by the parent of a dependent view. Check `existing_tags` for skipped tag IDs, types, owners and orphaned references.

`tag_scope` counts instances after other filters and before paging. Use `tag_status=all` for the full set. An instance with no matching tag is `untagged`. A `tagged` instance with no matching attached tag in the view's visible collection is `not_shown`. Two or more matching attached tags in that collection count as `multiple`. The `tag_types` list counts distinct tags of up to five types on the candidate instances, including other types. A tag can reference several instances.

Pass `target_ids` or a `result_handle` to `get_view_annotations` for tags and dimensions that reference those local elements. Check `unresolved_dimensions` when Revit cannot resolve references. With `kind=tag`, use `include_hidden=true` to include tags outside the visible collection and inspect `in_view_collection`. The `hidden_in_view` flag covers explicit element and category hiding. A crop or filter can also hide a tag. Confirm legibility on the sheet.

For linked instances, use `get_linked_elements` or `summarize_elements` with `link_instance_id`, `host_view_id` and `tag_status`. To tag visible fixtures from that link, specify the host `view_id`, the `link_instance_id` and the `linked_element_ids` in `tag_elements_by_id`. The host project supplies the tag family. Use `list_annotation_types` to find it. The tag is created in the host view. The linked model stays unchanged. After commit, pass the same three fields to `get_view_annotations` to check the attachments. Two instances of one link have distinct targets. On `update_annotation`, supply `tagged_element_id` to check the target of a move. For a linked target, supply the ID inside the link and its `link_instance_id`.

For an associative dimension, pass `family_references` to `create_dimension`. Each entry needs an `element_id` and a unique plane such as `CenterLeftRight`. Supply `expected_length_ft` to check the span. For faces or edges, filter `get_geometry_references` by `kind` and pass `stable_references`.

Pass tag or note IDs in `annotation_ids` to `check_annotation_layout`. It checks those labels against the other labels, straight dimensions and measurable dimension text. The bounds are estimates. Check `skipped_count` and `unmeasured_dimension_texts` before using a suggested position.

For one to eight unpinned independent tags in a plan, section or elevation, use `check_linework=true`. RevitMCP hides the requested tags in a temporary detail. It checks nearby leaders separately so their lines stay in the image. It checks contrast edges and dark fills under the tags, even under opaque labels. Faint lines and long dimensions can be missing. Rotated views can overstate tag bounds.

For a single-reference leader, RevitMCP measures the head on a copy with the leader removed. Check `linework.leaders_to_review` and each suggestion's `estimated_leader_crossings`. Check `unmeasured_ids` for heads the copy could not isolate or that extend outside the model crop and `unmeasured_leader_ids` for leaders without an estimated path. These estimates follow a straight line from the head to an elbow, free end or insertion point. In plan views, `wall_axes_crossed` counts intersections with the visible host wall axes along that path. Inspect the preview. A clear head can still have a leader that crosses a wall.

`linework_depth_mm` measures how far a line enters the tag box on paper. Lines that reach the inner 65% of the short side count as conflicts. Review lighter contacts under `linework.edge_contacts`. An empty corner of a diamond or oval can contain a line. The label gap applies to labels and proposed clearance from linework. It does not expand the linework detection area.

Check related tags together. Within a call, each proposed move reserves its space. `shift_mm` gives the right and up distances on paper. `max_shift_mm` limits the straight-line displacement. A null suggestion means the search found no clear position within the limit. Preview moves together with `capture=detail`, check each host, then check the layout again after commit.

Use `capture=detail` for an annotation edit in a plan, section or elevation. For a workflow, end with the annotation edit. To inspect existing labels, pass their IDs in `focus_ids` to `capture_revit_view` in the owning view. For model elements set `hide_annotations=false` to retain labels. Capture the full view for context.

### Inspect a sheet

Start with the project's title block. Use `list_title_blocks` to find its type ID. Pass `titleblock_id` to `create_sheet`. On an existing unframed sheet, use `update_sheet` with `sheet_id` and the type ID. This places the lower left of the paper at the sheet origin and keeps existing placements fixed. It refuses placeholders and sheets that already have a title block.

Let the title block carry project and sheet data. Use viewport titles and live schedules for the drawing names, scales and sheet index. Keep loose sheet notes to information needed to read the drawings. Align related views and leave clear space around the title block. Check `get_sheet_layout` and the PDF. For an irregular frame, pass `margins_mm` in left, bottom, right, top order.

To shorten a viewport title line, read `placement_id` and `label_line_length_mm` from `get_sheet_layout`. Preview `move_viewport` with the placement ID and the new length in paper millimetres. For example, replace the document and placement IDs in this `revit_preview` request.

```json
{
  "operation": "move_viewport",
  "input": {
    "document_id": "<current document ID>",
    "placement_id": 123456,
    "label_line_length_mm": 48,
    "capture": "target"
  }
}
```

Revit measures from the label origin. The value sets the entire line length. It does not track changes to the text or scale. Check the endpoint in the exported PDF. A null length means no line could be measured for editing. Schedules, pinned viewports and types with hidden lines cannot be resized this way. The drawing center, label offset, line direction and Saved Position stay fixed. To move a placement, send `center_mm` in a separate request.

Use `list_revisions` with `sheet_id` or an exact `sheet_number` to read the sheet's revision schedule. The rows give the number on that sheet, `explicitly_included` and `cloud_count`. If two collections use the same number, use `list_sheets` to find the right ID. Without a sheet, `list_revisions` returns the project sequence and sheet counts. When `numbering` is `PerSheet`, a revision can have different numbers on different sheets. The project row then has `revision_number=null`.

`sheet_count` counts sheets with the revision in Revit. `cloud_count` includes clouds outside the paper. Neither count confirms what prints. A sheet can have revisions even when its title block has no revision schedule. Check `title_block_revision_schedule_count`. A zero means Revit found no such table. `visibility` controls revision clouds and tags. A revision marked `Hidden` can still have a row on the print. Check the exported PDF before issue.

`set_sheet_revisions` changes explicit entries. Compare `revision_ids` with `scheduled_revision_ids` after a removal or replacement. A cloud can keep a revision on the sheet. Check `retained_by_cloud_ids` and read the schedule again before issue. Adding or removing an entry can change the numbers of other revisions on the same sheet. If `renumbered_revision_count` is positive, compare `previous_revision_numbers` and `revision_numbers` for each ID in `renumbered_revision_ids`.

Before placing a view, read `get_sheet_layout`. With `paper_source=title_block`, the layout uses the bounds of one title block that matches its paper size. Check `content_outside_paper` for the sheet and `outside_paper` for each placement, including its measured title. A rotated viewport can cross the paper edge even if the sheet outline fits. With `view_outline`, check the size yourself. Off-sheet objects can extend that outline. A full sheet PNG can include those objects even when the PDF omits them. Use the PNG's `frame_id` to map a point.

Placement coordinates in mm start at the lower left of the reported paper. To draw a revision cloud on the sheet, add the offsets in feet to `paper_origin_ft`. For example, 152.4 mm right and 76.2 mm up means adding 0.5 to X and 0.25 to Y. If the measured cloud extends beyond a verified title block, the preview withholds the commit token. Use `allow_off_sheet=true` only for an intentional exception. A null `cloud_outside_paper` means the check did not run.

Use `list_sheets` with `include_contents=true` for placed drawings and schedules. Both this list and `get_sheet_layout` show the view type, scale, `title_on_sheet` and `title_override`. A blank override gives `title_override=null` and the title uses the view name. The viewport style can hide it. `label_measured=false` means Revit found no label bounds for this viewport. Treat `title_on_sheet` as a setting. Check the exported PDF to confirm the printed title. A scale of 96 means 1:96. A drafting view can be 1:1. Sheets, schedules, renderings and perspective views have no drawing scale here.

Use `fit_view_crop` with `element_ids` or a stored `result_handle` to fit a drawing to specific elements. The crop uses model bounds. Check `fitted_element_count` and `in_view_count` separately. If Revit lists none of the targets in the final view, the preview gives no commit token. Check the source view, view range and filters. Use `allow_empty_crop=true` only to match extents on purpose, for example to align two plans on different levels.

An attached selection filter also reports which targets Revit lists in the view. Look for `outside_view_count` and `view_check`. A listed element can still be obscured. Inspect the drawing before approval. If you use `hide_overflow_annotations`, also review `hidden_overflow_ids`, `trimmed_datum_ids` and `overflow_count`.

Use `list_views` with `placement=placed` to find the sheet and placement ID for each matching viewport or schedule instance. For example, add `view_type=FloorPlan` and `name_contains=L4` to find Level 4 plans in a project that uses L4 in view names. Each legend placement and each schedule segment has its own row. Use `placement=unplaced` for graphical views with no viewport.

Sheet numbers can repeat across sheet collections. `sheet_collection` gives the collection name and ID. It is null for an unassigned sheet. Filter `list_sheets` by `sheet_collection_id` if needed. Use the sheet ID for edits.

Use `revit_read` with `get_sheet_layout` to find the placement ID of a viewport or schedule. Call `capture_revit_view` with the sheet's `view_id` and the placement ID in `focus_ids`. For a before and after comparison, set `capture` to `compare`, `capture_view_id` to the sheet ID and `capture_placement_id` to the placement ID on the edit. For a new drawing use `capture` set to `target`.

Check `saved_position_id` in `get_view_settings` before placement. A duplicate can inherit a Saved Position. For an existing placement, check `pinned` and `saved_position_id` in `get_sheet_layout`. Omit `center_mm` to keep the assigned position when placing a view. RevitMCP arranges the other drawings around it and refuses to move pinned placements.

To release a view from its Saved Position in Revit 2027, pass the exact ID as `detach_saved_position_id` in `place_view_on_sheet` (on the relevant item for a batch) or in `move_viewport` with a new `center_mm`. Check `released_saved_position_id` in the preview. The saved definition stays available to other views.

To align a viewport to a row and a column, use two `align_viewports` steps with `mode=align_on_sheet`. Use `axis=top` with the row anchor and `axis=left` with the column anchor. Both alignments must hold at the end of the workflow.

To split a schedule, first check `get_schedule_info` for placements. Remove them with `remove_view_from_sheet` and keep the schedule. Use `split_schedule` with `segment_count` or enter the body heights in `segment_heights_mm` for all but the last segment. Place each segment with `place_view_on_sheet` using the same schedule ID and a different `segment_index`, starting at 0. To join the segments, remove their placements and use `merge_all=true`.

### Combine edits

Call `revit_preview` with `plan_and_execute_workflow`. It previews 1 to 64 edits as one transaction group. Each step has `operation` and `input`. Put the document ID and capture options on the workflow. Use `"$1"` for the single result of step 1 or `"$1.2"` for its second result in a later ID field. Both indices start at 1.

A failed step rolls back the group. One approved commit creates one Undo step. Use `snapshot_model_state`, `diff_model_state`, and `get_execution_journal` to verify intended changes and warning deltas. The workflow excludes deletions, `remove_view_from_sheet`, file/family staging operations (`load_family`, `create_project_parameter`, `edit_tag_family`), UI actions, reads, scripts, house builds, and nested workflows.

Each step must still pass its checks after the last step. For parameter exceptions, send one `updates` list with the final value for each target. For moves, use the final offset for each group of elements.

For graphics, a later step can add fields to an earlier override. If two steps set the same field to different values on the same target, the workflow stops. Set `replace_previous=true` on the later step for an intentional exception, such as coloring one beam red after coloring a group gray. Use `reset=true` to clear all overrides on that target before setting new fields.

Tools on demand defaults to `report=steps`. It returns output IDs and measurements for each step. A filter step shows its affected filter and one-based position, or `removed=true`. A graphics step samples up to five targets in this summary. Check `attention` in both report formats and on single edits. A single edit uses step 1. It flags skipped or out-of-view targets, conflicts, unchecked views, type-wide changes, changes to crop annotations, template removals, Saved Position releases and verification issues. Read all steps if `attention.truncated` is true. A null value means none of these flags were raised. It does not prove the drawing is correct. Pass the `report_id` and a one-based `step` to `get_workflow_result` for the full measurement, including the other filters. Omit `step` for all steps, or request `report=full` up front. The connection keeps up to four reports within 8 MiB total. A larger report returns in full.

Preview IDs are temporary. For a step with multiple outputs, the summary lists at most five IDs. If `result_ids_truncated=true`, use `get_workflow_result` with the commit's `report_id` and `step` on the same connection. Check the full list against `result_count` before using it in another edit. After reconnecting, use the report ID as `receipt_id` in the journal to find the committed step outputs. Check truncation flags for large ID lists.

### Saved workflows

In Tools on demand, the client can start from a successful typed commit. Call `revit_read` with `operation=prepare_workflow`, its `receipt_id` and a lowercase `name`. Use one of the eight most recent eligible commits on this connection. For a deferred commit, retrieve its result first. No model change occurs.

* Use `find_revit_tools` with `operation=workflow.<name>` and `field=steps` to inspect the template. Check fixed text, dimensions and coordinates. Supply fresh IDs for existing views, target sheets, title blocks and worksets, even if the original edit used a name. To request a name again, include the original top-level field such as `view_name` in `parameters`. A numeric text value can identify a project element, so the template may ask for it. Change any names that must be unique in the same project.
* Use `parameters` to expose other inputs. Each entry takes a one-based `step`, a top-level `field` and the input `name`. Use the same name for compatible inputs you want to change together. Supply element IDs instead of relying on the current selection. Keep `apply_to_view` fixed for selection filters and supply `view_id` when attaching a filter.
* A saved view range with only an offset uses the target plan's existing base level. Check the plane's `level_id` and `project_z_ft` in the preview. To change the base, supply a level or a supported reference. A crop that allowed an empty view requires you to choose `allow_empty_crop` again.
* A saved filter keeps its rules together. Supply new level and workset IDs and a fresh `expected_count` if the original filter had a count check.
* A verified workflow requires a new `verify_snapshot_id`. Review and commit it like any other preview. The bridge holds up to eight prepared workflows. The same receipt can revise its own template. To free a slot when adding a new one, pass `retire_name` with the old name, such as `floor_plan`. This only removes a template prepared on this connection. It cannot remove a library entry.
* To keep the template, request `field=library` and save the returned `library` object in a local JSON file. Inspect fixed values before sharing. RevitMCP never writes a workflow file for you.

Keep repeatable edits in a local JSON file. For example, save this as `office.json` to create a door schedule and place it on a new sheet.

```json
{
  "door_set": [
    {
      "operation": "create_schedule",
      "input": {
        "schedule_name": {"$input": "name"},
        "category_name": "OST_Doors",
        "fields": [{"name": "Mark"}, {"name": "Width"}, {"name": "Height"}]
      }
    },
    {
      "operation": "create_sheet",
      "input": {
        "sheet_name": {"$input": "name"},
        "sheet_number": {"$input": "number"},
        "titleblock_id": {"$input": "border"}
      }
    },
    {
      "operation": "place_view_on_sheet",
      "input": {"view_id": "$1", "target_sheet_id": "$2"}
    }
  ]
}
```

Choose the file when you configure the connection. Use a file you trust. Its steps are visible to the connected client.

```powershell
& $bridge --config --workflows .\office.json
```

Copy the entry into the client and reconnect. The bridge reads the file once at startup. To see available workflows, call `find_revit_tools` with `{"query":"workflows"}`. For this workflow, use `{"operation":"workflow.door_set"}` for the input schema. Add `"field":"steps"` to inspect the steps.

Read the document ID and use `list_title_blocks` to choose a type. Check `list_sheets` and `list_schedules` for an unused sheet number and schedule name. Replace the example values and call `revit_preview`.

```json
{
  "operation": "workflow.door_set",
  "input": {"document_id": "1234-5678", "name": "Door Sizes", "number": "A652", "border": 123}
}
```

Use `{"$input":"name"}` in place of a typed value, including inside a list of placements. `{"$input":"title","default":"Door Sizes"}` supplies an optional default. Reuse a name only for fields with the same schema and default. Use lowercase letters, digits and underscores for names, starting with a letter. The limit is 48 characters per name, 64 workflows per file and 512 KiB per file. The same preview, rollback and approval rules apply.

### Links and notes

`get_project_context` lists phases, worksets, options and link placements. Use `get_linked_elements` with the link instance ID and category. The result maps coordinates into the host model. Never use a linked element ID as a host edit target.

Stored sets and session notes belong to the connection. Note changes take effect immediately outside the model. Start the bridge with `--notes` to allow encrypted project and user notes under the Windows account. Keep credentials out of model text and notes.

### Unattended edits

For a trusted workflow, start a separate bridge with `--stdio --compact --auto-edit <document_id>`. Use the exact ID from `--doctor` (a random ID for this open document). This permits repeated BIM commits in that document without a dialog. Each commit still needs a fresh preview and freezes staged family/parameter artifacts by SHA-256. Close the connection when finished. Keep the flag out of shared settings.

**Use automatic edits only with trusted clients.** Programs running under your Windows account can read `--doctor` and launch a bridge with `--auto-edit`. **End trust** revokes C# trust and pending previews. It does not disable automatic BIM commits. Pause the connection or close the client to stop them.

This disables C# and gives no automatic approval to `build_house`. The separate [single-build option](Plans.md#keep-one-house-without-the-dialog) works only on an empty unsaved project.

## Code and trust

Use `lookup_revit_api` for installed public signatures (the bridge filters out `internal` XML entries using PE metadata from `RevitAPI.dll`/`RevitAPIUI.dll`). If the built-in operations cannot express the edit, `execute_revit_code` accepts a C# method body with `uiapp`, `uidoc`, `doc`, `view` and `cancellation`. RevitMCP owns the transaction. Return a small JSON value. See the [drafting view example](Examples/curved-bench.cs.txt).

1. Send `mode` set to `check` and `code` alone to compile without executing. This checks C# syntax, API references and common calls that wait for a dialog or a pick. Pass element IDs or read the selection instead. Model constraints can still prevent the edit.
2. Preview with the same code and `mode` set to `preview`. To inspect a new view or sheet, use `capture` set to `target` and return `new { view_id = drawing.Id.Value }`. Preview rolls the transaction back. A script with no recorded element changes gets no commit token.
3. Review the image and changes. The commit checks the number of additions and the IDs of changed and deleted elements. Code that reads changing inputs can still produce different values. To rerun the exact code, use `mode` set to `commit` and only the latest `preview_token` within ten minutes. Inspect the committed results.

**C# runs with your Windows permissions.** It can block Revit. The three-minute execution timer starts after approval. Check `cancellation` in long loops. A script that ignores cancellation may continue running. Rollback cannot undo network or file activity. Review the code in Revit before each preview and commit. Cancel or let the two-minute dialog expire to run nothing.

Optional trust skips script reviews for one document and connection for up to 30 minutes. Choose **Add-Ins → RevitMCP → End trust** to revoke it and discard previews. Disconnecting ends trust. This setting is separate from automatic BIM commits.

The pipe restricts access to the local Windows account. It rejects network logons. It checks the Revit process ID, client session and installed bridge path. Both ends reject duplicate JSON keys. These checks do not isolate programs running under your Windows account. Such programs can start their own bridge with different flags.

The bridge runs one model call at a time. With 32 pending requests it rejects new tool calls and still processes cancellation notifications. Wait for earlier requests to finish. A cancellation cannot guarantee that an edit already in progress stopped. Check the model before repeating an edit.

## Moving from pyRevit

Disable the RevitMCP extension in pyRevit. If you installed it by cloning this repository, updating the clone replaces the extension. Remove the old `revitmcp` entry from the client before adding the entry from Setup. Other pyRevit extensions can stay. RevitMCP does not import pyRevit notes. Notes last for one connection unless you opt in with `--notes`.

For model edits, use the `document_id` from `get_revit_project_info`. Preview the operation, then use `commit_bim_edit` to keep it. Remove the old `dry_run` and `confirm_delete` inputs. Check the current input schema before migrating a script. Even when a name matches, arguments and results can differ. These examples use Tools on demand. With `--compact`, call the corresponding topic instead.

| Previous call | Native call |
| --- | --- |
| `get_elements_by_category` | `revit_read` → `filter_elements` with `category_name`. Use the returned `result_handle` to reuse the matches. |
| `select_stored_elements` | `revit_action` → `select_elements_by_id` with `document_id` and `result_handle`. Add `focus: true` to zoom. |
| `export_active_view_image` | `revit_read` → `capture_revit_view` returns PNG content to the client. The client can save the image. |

## Build from source

Use Windows x64, the .NET 10 SDK for 2027 or the .NET 8 SDK for 2025, and that year's Revit API assemblies. Run one year at a time. Both SDKs can share the same `dotnet.exe`. Use `-Dotnet` to select an SDK installation or `-RevitDir` to point at a reference directory. The installer bundles the C# compiler and excludes Autodesk binaries.

```powershell
.\native\package.ps1 -Year 2027
```

For Revit 2025, use `-Year 2025`. The installer goes into `dist` unless you specify `-OutputDirectory`.

To build both packages and a source archive together, run [prepare-release.ps1](prepare-release.ps1) with both SDKs and reference directories. Pass `-CertificateThumbprint` (and optional `-TimestampUrl`) to Authenticode-sign executables and add-in binaries. Use a new `-Candidate` number for each run.

```powershell
.\native\prepare-release.ps1 -Dotnet8 'C:\SDKs\dotnet8\dotnet.exe' -Dotnet10 'C:\SDKs\dotnet10\dotnet.exe' -Candidate 1
```
