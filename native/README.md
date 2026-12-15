# RevitMCP for Windows

The MCP client starts a small C# process over [standard input and output](https://modelcontextprotocol.io/specification/2025-11-25/basic/transports#stdio). The process connects to a Revit add-in through a local Windows named pipe. Revit runs each model request on its UI thread. There is no HTTP listener, background service, Python install or pyRevit dependency.

## Install and connect

1. Close Revit. Run **RevitMCP-Setup.exe** for Revit 2027 or **RevitMCP-2025-Setup.exe** for Revit 2025 on .NET 8. Click **Install**. Setup uses your Windows account. It leaves other add-ins and MCP client settings alone.
2. Click **Copy MCP JSON** and merge the entry into your client's local servers. For Codex, use **Copy Codex command** and run it in PowerShell. The default is **Model with review** and **Load BIM tools by topic**. To change permissions, choose a mode before copying. Setup leaves existing entries alone.
3. Start Revit. This local preview is unsigned. Check that the add-in is `%LOCALAPPDATA%\RevitMCP\<year>\RevitMCP.Addin.dll` before deciding whether to **Load Once**. Open a floor plan. In Setup, click **Check connection**. Confirm the project name. Restart your client and ask *What project, view and level are active?*

Use the same setup file to repair or uninstall. Close Revit and the MCP client first. Remove the client entry separately. Both years can coexist. The samples below use 2027. Replace the year in the path for 2025.

```powershell
$bridge = "$env:LOCALAPPDATA\RevitMCP\2027\RevitMCP.exe"
& $bridge --doctor
& $bridge --config
```

If several Revit sessions are open, find the intended process with `Get-Process Revit | Select-Object Id,MainWindowTitle`. Add `--pid 1234` to the command or client arguments using that process ID. The connection check waits five seconds. Revit handles model requests during [available idle cycles](https://help.autodesk.com/cloudhelp/2026/ENU/Revit-API/files/Revit_API_Developers_Guide/Advanced_Topics/Revit_API_Revit_API_Developers_Guide_Advanced_Topics_External_Events_html.html). If the check times out, finish any active command, check for dialogs and run `--doctor` again when Revit is responsive. A broken connection can leave an edit's outcome unknown. Inspect the model before retrying.

[Revit 2027 uses .NET 10](https://help.autodesk.com/cloudhelp/2027/ENU/Revit-WhatsNew/files/GUID-8D7A4715-EAF8-4BD1-BE78-061F900D0BCE.htm). The 2025 build targets .NET 8. [Autodesk changed the runtime in 2025.5](https://help.autodesk.com/cloudhelp/2025/ENU/RevitReleaseNotes/files/2025updates/RevitReleaseNotes_2025updates_2025_5_html.html). The 2025 installer and test programs were checked on Windows. In-process behavior on 2025, including 2025.5, still needs verification.

## Client access

| Setup option | Arguments | Available actions |
| --- | --- | --- |
| Inspect only | `--stdio --read-only --compact` | Inspect the project, read BIM data, capture images and check a drawing. |
| Model with review (default) | `--stdio --no-code --compact` | Also preview a house and ask to keep it. Revit requires a separate review before keeping it. |
| Model and run C# | `--stdio --allow-code --compact` | Also request reviewed C# execution. This choice grants no script trust. |

`--config` generates the default entry. Use `--config --read-only` for inspection or `--config --allow-code --direct` to list every tool with C# enabled. The bridge rejects conflicting flags. Bare `--stdio` preserves the original direct tools and reviewed C# for existing clients. Recopy the entry and restart the client to change access. Changing the Setup menu alone does not change running clients.

The client chooses which data to send to an AI provider. Check its privacy settings before working with confidential models.

## Test a C# preview

Open a **new, unsaved project** in one Revit session. Keep Setup open or reopen the matching installer. This test starts its own MCP connection. It needs no AI account.

1. Select **Model and run C#** and click **Test C# preview**. This test does not change the connection saved in your client.
2. In Revit, check the project and the code below. Click **Preview once** within two minutes. Leave trust unchecked. If you cancel or the review expires, the script does not run.
3. Setup checks that Revit reported the new level ID at 18 ft, rolled the transaction back and returned the original levels in the same project. The test closes its connection. It never submits a commit.

```csharp
var level = Level.Create(doc, 18.0);
return new { id = level.Id.Value, elevation_ft = level.ProjectElevation };
```

**Check connection** works without running a script. Both checks compare the installed files and registration with the installer before starting the bridge. If a file differs, check that you opened the matching installer. Close Revit and your client before using **Update or repair**.

For automation, run the installer with `--verify` to check the installed files and registration or `--check` to also connect in compact read-only mode. Both commands return zero on success. In PowerShell, pipe the output to `Out-Host` to wait for the Windows setup program.

## BIM tools by topic

Ask *Which sheet shows the Door Schedule? What does it sort by? Which widths are available?* Your AI client chooses the topic. The server receives tool calls. It does not need your chat history or another AI service.

| Topic | What the client can ask for |
| --- | --- |
| `bim_schedules` | Find schedules and placements, inspect fields, filters and sorting, read selected columns, list available fields or compare two column layouts. |
| `bim_elements` | Inspect selection, families, rooms, parameters and warnings. Count instances by type, level or parameter. |
| `bim_views` | Find views and sheets. Inspect the active view or list the views and schedules on one sheet. |
| `bim_plans` | Check a house plan and match family types. |

Each topic accepts `{"help":true}` for a short list of operations, required fields and input names. Use `{}` only when you want every schema in that topic. To get the inputs for one operation, call `bim_schedules` with the first example. To read the schedule, use the second. Clients that know the inputs can skip discovery. Discovery works with Revit closed.

```json
{"operation":"get_schedule_rows","help":true}
```

```json
{"operation":"get_schedule_rows","input":{"schedule_name":"Door Schedule","exact_match":true,"max_rows":5}}
```

Use `column_indices` from the result to request just the columns you need. Formatted rows can include headers, totals and blanks. To count doors in that schedule, call `bim_elements` with the schedule ID as `view_id`. Replace the example ID with the one from your project.

```json
{"operation":"summarize_elements","input":{"category_name":"OST_Doors","view_id":510933,"group_by":"parameter","parameter_name":"Fire Rating"}}
```

`instance_count` covers matching instances in the local document. Linked models are excluded. Parameter groups use displayed values, with type fallback if the instance lacks the parameter. Missing, blank and ambiguous values have separate groups. `total` counts groups and `next_offset` pages through them.

To retrieve the doors in the blank group, keep the same view and category. Use the summary's parameter name and state. This example also returns each door mark.

```json
{"operation":"filter_elements","input":{"category_name":"OST_Doors","view_id":510933,"where":{"parameter_name":"Fire Rating","state":"blank"},"parameter_names":["ALL_MODEL_MARK","Fire Rating"]}}
```

Use `state` of `missing`, `blank` or `ambiguous` without a value. For a particular value, use `"where":{"parameter_name":"ALL_MODEL_MARK","state":"value","value":"001"}`. Matching preserves case, spaces and leading zeros. The filter uses the same type fallback as the summary. It runs before paging. Without `where`, the category query skips the parameter scan.

Two Revit parameters can have the same name. For example, the Revit 2027 Imperial Multi-discipline template has two parameters called *Sheet Number*. When a group reports `ambiguous`, inspect its `example_id` with `get_element_properties` and the same parameter name. Use the built-in key to specify the field you mean. For the sheet's own number, call `bim_elements` with

```json
{"operation":"summarize_elements","input":{"category_name":"OST_Sheets","group_by":"parameter","parameter_name":"SHEET_NUMBER"}}
```

With **Load BIM tools by topic** checked, project info, levels, view capture and API lookup remain direct tools. The four topics group read operations only. Each topic checks the operation and its arguments before dispatch. The same input checks apply in direct mode. To keep individual tool names, clear the checkbox or remove `--compact` from the connection. Access to scripts and builds stays independent of this choice.

## Try a house

Use the sample scripts from the same release as your installer. The 0.4.0 viewer starts a modeling connection with C# disabled.

### Place the built-in sample

Use version 0.2.2 or later. Start a new Imperial Multi-discipline project. Open its architectural floor plan at elevation zero. Leave the project unsaved. Run the following in PowerShell and check the project title and view.

```powershell
$bridge = "$env:LOCALAPPDATA\RevitMCP\2027\RevitMCP.exe"
$project = (& $bridge --doctor | ConvertFrom-Json).project
$project | Select-Object document_id, document_title, active_view
```

**The next command immediately places Alder Bend.** It uses the exact document ID from the previous check. It leaves the project open and unsaved. Use Undo once to remove the sample.

```powershell
& $bridge --build-sample $project.document_id
```

This command accepts only the bundled drawing. It checks the project and floor plan again in Revit. It stops if the project contains building elements, if the required families are missing, or if the placement checks fail. A successful result reports `Committed` and includes measurements. Fixtures are schematic shapes with no plumbing connections. Walls, roof and floor use generic assemblies.

This command is available only from the command line. It adds no MCP tool and grants no permission to run C#. Custom house plans still use the normal review.

### Preview the sample

For a preview with a separate review step, open a new Imperial Multi-discipline project in Revit 2027. Click inside the empty L1 architectural plan. Double-click [Try-Alder-Bend.cmd](Try-Alder-Bend.cmd) in the extracted example folder. This optional Windows PowerShell viewer sends the plan through the installed MCP server. The viewer ships separately.

The viewer opens **after rollback** with the actual floor plan, cutaway and exterior. **Close preview** leaves the project empty. To keep the house, choose **Request build in Revit** within ten minutes, then review the details and click **Build house** in Revit within two minutes. Changing projects, drawing views or selections can invalidate the preview. The build is one Undo step. The example never saves the file.

### Preview two stories with Juniper

Use RevitMCP 0.3.0 or later with Revit 2027. Open an empty Imperial Multi-discipline project at **L1 - Architectural**. Run [Try-Juniper.cmd](Try-Juniper.cmd). Look at both floor plans, both cutaways and the exterior. Revit has already rolled the preview back when the viewer opens. The viewer can request a separate build review in Revit. It never saves the project.

[Juniper](Examples/Juniper.json) is a test drawing in inches. It pairs a 6-in-12 gable with a 3-in-12 shed canopy. The two 8-inch exterior wall types have different finishes. Both floors share one oak assembly. A straight stair has 18 risers, 17 treads, a floor opening and a railing around three sides of the opening. The fixtures are schematic.

To test the same workflow with your own plan, ask the MCP client to read the JSON or transcribe the design from dimensioned sheets. Use the same tools for every story. The installer does not need the example viewer.

### From drawings

Use a blank project. Attach both sheets from [Cedar Walk](Examples/Holdout/) or [Alder Bend](Examples/Second/) to an MCP client that can read images. Select the `reconstruct_house` prompt if the client supports prompts, or ask directly.

> Reconstruct this house in a preview. Use written dimensions. Check every wall, opening, room and fixture against both sheets. Show the plan, exterior and cutaway. Report discrepancies and stop after rollback.

The AI client reads the sheets. The server checks structured geometry and builds it in Revit. It does not independently read a PDF or scan. Your client determines which data reaches its model provider.

1. Call `get_revit_project_info` and `list_levels`. Check the target, units, origin and story elevations. Resolve disagreements across sheets. Use `unresolved` for missing facts. These block a build.
2. Send the plan once with `check_house_plan`. Compare the returned drawing, hinge coordinates, open leaf tips and fixture arrows to the source. The latest `plan_token` belongs to this connection. [Cedar Walk](Examples/Cedar-Walk.json) uses millimetres. [Alder Bend](Examples/Alder-Bend.json) uses inches. Use feet for Revit readback.
3. Call `match_house_types` with the token. Inspect candidate families. Map marks to type IDs. Set `representation` to `resize` to allow a copy of an opening type at the requested size. Generic types copy a simple project type. To find existing materials, pass a name fragment in `material_query` such as `Oak`. Recheck the input after adding material IDs. Check materials and frame details.
4. Send `build_house` with the token, `type_ids` for unbound marks and `capture: "review"`. Supply a root `level_id` only for a single plan without `stories`. Preview measures the model after Revit joins the walls, exports the exterior plus a plan and a cutaway per story, then rolls back. Inspect the report and images before changing the plan. Resolve any discrepancy and preview again.
5. To keep a reviewed result, request `mode: "commit"` with its `preview_token` alone. By default Revit asks you to approve the build. The token expires in ten minutes. It is single-use and tied to the connection, model revision, selection and view. IDs in a preview are temporary.

### Keep one house without the dialog

Start a new, empty local project. Open its ground floor plan at elevation zero. Read the exact `document_id` from `get_revit_project_info`. For this connection only, start the bridge with `RevitMCP.exe --stdio --no-code --auto-build <document_id>`. Use the actual ID in place of the placeholder. Keep this flag out of shared and permanent client settings.

The same preview and validation steps apply. The first commit attempt uses the one authorization, including if the request fails. The add-in checks the document again before it writes. It rejects saved, linked, cloud, workshared and occupied projects. The bridge disables C# on this connection. A successful commit reports `approval: "automatic_house"` and leaves the model open and unsaved. If a result is missing, inspect Revit before starting another connection.

### Story, roof and finish inputs

| Input | How RevitMCP uses it |
| --- | --- |
| `stories` | Specify 1 to 12 unique IDs and absolute project elevations in plan units. RevitMCP matches levels within 1 mm. Use a story's `level_id` if the match is ambiguous. Without an ID or a match, it creates a level. It also creates any missing floor plan. Existing levels keep their names and elevations. |
| `story` | Set on each wall, room, fixture, floor, roof and stair. Each story needs walls. Use unique element marks across the whole plan. A door or window follows its wall. Heights, sills, fixture elevations and roof offsets are relative to that story. |
| `shape` | Flat roofs use a simple polygon. A gable, hip or shed needs a rectangle in any orientation. Use `pitch` as rise divided by run. A 6-in-12 roof uses 0.5. Use `underside` for the bottom of the low eave. Specify the overhang in the boundary. |
| `slope_edge` | Count from zero in boundary order. The first edge connects points zero and one. A shed rises from this edge. A gable rises from it and its opposite. A hip rises from all four edges. Omit the edge on hip and flat roofs. |
| `top_roof` | Revit 2027 can attach a wall top to the named pitched roof on that story. Revit 2025 accepts fixed-height walls and rejects this field during placement. Check wall ends against slopes. |
| `materials` | Give each material an ID and either a project `material_id` or a shading `color` such as `#55746A`. New materials have a RevitMCP name prefix. A conflicting color fails the preview. Existing project materials stay unchanged. A color supplies shading only. Use a project material for an existing render appearance. |
| `assemblies` | List layers from exterior to interior on walls and from top to bottom on floors and roofs. Each layer specifies `material`, `thickness` and `function`. Functions are `finish1`, `finish2`, `substrate`, `insulation` and `structure`. The first through last structure layers form the core. |
| `assembly` | Use instead of `type_id`. Thickness comes from the layer sum. Set `exterior` on layered walls. Copies are shared by assembly and host kind for this build. Inspect `result.assemblies` for actual layers, colors, functions and IDs. |
| `stairs` | Use a straight run between adjacent stories. Specify lower `story`, upper `top_floor` mark, center points `start` and `end` at the first and last risers, `risers`, clear `width` and `opening_width`. RevitMCP cuts a rectangular opening along the run. Set `guard_offset` to add a railing around three sides, leaving the arrival end open. The project's default stair and railing types apply. |

A roof input for a 30 ft by 22 ft wall layout in inches follows. The 18-inch overhang gives a 396-inch span. Half that span times 0.5 gives a 99-inch rise.

```json
{"id":"Main","story":"Upper","boundary":[[-18,-18],[378,-18],[378,282],[-18,282]],
 "underside":100,"shape":"gable","pitch":0.5,"slope_edge":1,"assembly":"MetalRoof"}
```

The offline drawing uses a shared scale across stories. The Revit result uses feet. A pitched roof reports low underside and highest top in project coordinates, rise, slope edges, measured pitch, sloped area and type thickness. Stair readback includes the landing level, opening floor and optional guard IDs. The tool checks the floor sketch and the run geometry.

### Details that affect accuracy

- Start each wall at the marked origin and follow its arrow. Measure opening centers from that start. Left and right use the wall direction. The hinge points toward the start or end. A reversed wall changes those labels.
- Use `hinge_offset` for a dimensioned pivot. It is positive toward the swing. Zero requires a centered pivot. This requires a measurable 90° arc, including the open and closed leaf tips. Without an offset the family decides the setback. Verify calibration before supplying `hinge_along_hand` and `swing_along_facing` for symbols with no arc.
- Fixture angles run counterclockwise from east. The sample houses use dimensioned solids for toilets, sinks and showers. These have no plumbing connectors. To place an existing Revit family, use its insertion point and verify its front as described below.
- A door swings through a 90° arc. The drawing check flags clearance conflicts with the rotated width and depth of a schematic fixture. For a loaded family it can check only the insertion point. Inspect the actual shape and swing in Revit before accepting a placement.
- Floor slabs on one story may share an edge. Their interiors cannot overlap. Give each room a distinct point inside its enclosure. The drawing check rejects coincident room points. Revit verifies the enclosure.
- The builder creates new straight walls, hosted openings, rooms, level floors, footprint roofs and straight stair runs. It rejects overlapping wall axes and stops on a failed measurement. Joined roof valleys, dormers, turning stairs, headroom and code compliance need separate review. It does not reconcile an existing house or generate construction sheets.

### Check a real fixture family

The Revit facing axis can point sideways. First preview one instance without calibration. Compare its `facing_axis` with the visible front in a north-up plan. Measure the signed counterclockwise angle from that axis to the front. Supply it as `front_offset_degrees` and preview again. This value belongs to the family. Keep `angle` equal to the direction on the drawing.

For example, the English Imperial template's **Water Closet - Flush Tank** reported south while the bowl pointed west. Its offset was −90°. For a bowl facing south use `"angle":270,"front_offset_degrees":-90`. The resulting Revit axis points east. Check the image again if you change family or type. Without calibration a family fixture can only be previewed. For 0° or 180° offsets, `front_along_facing` accepts true or false in place of the angle offset.

## Code and trust

`execute_revit_code` accepts a C# method body with `uiapp`, `uidoc`, `doc`, `view` and `cancellation`. RevitMCP owns the transaction. Return a small JSON value, for example `return new { view = view.Name, id = view.Id.Value };`. Use `lookup_revit_api` for installed API signatures. A script preview and its commit each show the code by default. Cancel or leave the two-minute review unanswered to run nothing.

**C# has your Windows permissions.** Rollback protects Revit transactions only. A script can access files or the network and can block Revit. Review the whole script. The optional trust checkbox skips C# reviews, including commits, for one connection and document for up to 30 minutes. Use **Add-Ins → RevitMCP → End trust** to revoke it and discard previews. Disconnecting also ends trust. A fixed house preview cannot submit C#.

The pipe restricts access to the local Windows account. It rejects network logons. It checks the Revit process ID, client session and installed bridge path. Both ends reject duplicate JSON keys. These checks do not isolate programs running under your Windows account. Such programs can start their own bridge with different flags.

The bridge runs one model call at a time. With 32 pending requests it rejects new tool calls and still processes cancellation notifications. Wait for earlier requests to finish. A cancellation cannot guarantee that an edit already in progress stopped. Check the model before repeating an edit.

## Repeat the checks

From the repository root, preview a checked plan offline. The PNG output must be a new file.

```powershell
& $bridge --check-plan native\Examples\Alder-Bend.json --png "$env:TEMP\Alder-Bend.png"
```

For a live check use a new, empty Multi-discipline project. Open its architectural plan at elevation zero. The script verifies the process, blank model, project levels and view and type counts. These commands only preview and roll back. They write a fresh local review folder. The optional `-ReviewBuild` switch opens the separate sample viewer and enables a request for in-Revit approval.

```powershell
.\native\Test-House.ps1 -RevitProcessId 1234 -Example Alder-Bend
.\native\Test-House.ps1 -RevitProcessId 1234 -Example Cedar-Walk
.\native\Test-House.ps1 -RevitProcessId 1234 -Example Fixture-Check
.\native\Test-House.ps1 -RevitProcessId 1234 -Example Juniper
```

The separate [fixture check](Examples/Fixture-Check.json) uses the English Imperial Multi-discipline template. Inspect `active.png`. Each tank should touch its wall and all four bowls should point toward the center. The script checks the insertions and family axes. It cannot tell which end is the bowl.

For a read-only comparison, open a fresh unsaved project with the same English Imperial Multi-discipline template. The [BIM check](Tests/verify_bim.py) compares direct and compact results, checks schedule cells against levels, and checks sheet numbers and schedule placements against the model. It only needs Python 3.10+ for the test. Replace 1234 with your Revit process ID.

```powershell
python native\Tests\verify_bim.py --pid 1234
```

The optional [independent scorer](Tests/verify_readback.py) uses the Python 3.10+ standard library. It compares the measured house to drawing coordinates. Use the output folder that the script printed. Use `Holdout` for Cedar Walk and `Second` for Alder Bend.

```powershell
python native\Tests\verify_readback.py "$folder\readback.json" native\Examples\Second\expected\geometry.json "$folder\score.json"
```

Only the strict score determines success. Limits are 1 mm for positions and lengths, 0.25° for angles and 1 mm² for areas. The scorer checks each door's measured arc, including both leaf tips. It checks fixture extents and direction, room location, finish-face area and perimeter. It checks floor and roof areas and elevations. The add-in also checks boundary edges against the input plan. A matching area alone cannot prove the outline. The projected score isolates cross-wall pivot errors for diagnosis.

## Build from source

Use Windows x64, the matching .NET SDK and that year's Revit API assemblies. Run one year at a time. Use `-Dotnet` to select an SDK installation or `-RevitDir` to point at a reference directory. The package includes the C# compiler and embeds the Alder Bend drawing in the add-in. It excludes Autodesk binaries, tests and the preview viewer.

```powershell
.\native\package.ps1 -Year 2027
.\native\test-install.ps1 -Year 2027
dotnet run --project native\Tests -c Release
dotnet run --project native\PolicyTests -c Release -- "$env:ProgramW6432\Autodesk\Revit 2027"
```

To stage both packages for review, run the [release script](prepare-release.ps1) with both SDKs and reference directories. It builds from an extracted native source archive. It runs both test suites and both isolated installer checks before it writes the candidate under `dist`. It never publishes. Use a new `-Candidate` number for each run.

```powershell
.\native\prepare-release.ps1 -Dotnet8 'C:\SDKs\dotnet8\dotnet.exe' -Dotnet10 'C:\SDKs\dotnet10\dotnet.exe' -Candidate 1
```

For 2025, use the .NET 8 SDK with `-Year 2025` for packaging and installation tests. Build the test projects with `-p:RevitYear=2025` and run their executables under `bin\Release\net8.0-windows`. Pass the directory containing the two matching Revit API assemblies to `PolicyTests.exe` to compile the Setup sample against those references. The policy tests use the real compiler with a simulated Revit document. The live check above uses the installed add-in.
