# Structured plan inputs

Use a blank project. Give the original drawings to a client that can read them. If the client supports prompts, it can request `reconstruct_house`. Check written dimensions and schedules against the drawn geometry before placement.

The AI client reads the sheets. The server checks structured geometry and builds it in Revit. It does not independently read a PDF or scan. Your client determines which data reaches its model provider.

1. Call `get_revit_project_info` and `list_levels`. Check the target, units, origin and story elevations. Resolve disagreements across sheets. Use `unresolved` for missing facts. These block a build.
2. Send the plan once with `check_house_plan`. Compare the returned drawing, hinge coordinates, open leaf tips and fixture arrows to the source. The latest `plan_token` belongs to this connection. [Cedar Walk](Examples/Cedar-Walk.json) uses millimetres. [Alder Bend](Examples/Alder-Bend.json) uses inches. Use feet for Revit readback.
3. Call `match_house_types` with the token. Inspect candidate families. Map marks to type IDs. Set `representation` to `resize` to allow a copy of an opening type at the requested size. Generic types copy a simple project type. To find existing materials, pass a name fragment in `material_query` such as `Oak`. Recheck the input after adding material IDs. Check materials and frame details.
4. Send `build_house` with the token, `type_ids` for unbound marks and `capture: "review"`. Supply a root `level_id` only for a single plan without `stories`. Preview measures the model after Revit joins the walls, exports the exterior plus a plan and a cutaway per story, then rolls back. Inspect the report and images before changing the plan. Resolve any discrepancy and preview again.
5. To keep a reviewed result, request `mode: "commit"` with its `preview_token` alone. By default Revit asks you to approve the build. The token expires in ten minutes. It is single-use and tied to the connection, model revision, selection and view. IDs in a preview are temporary.

## Keep one house without the dialog

Start a new, empty local project. Open its ground floor plan at elevation zero. Read the exact `document_id` from `get_revit_project_info`. For this connection only, start the bridge with `RevitMCP.exe --stdio --no-code --auto-build <document_id>`. Use the actual ID in place of the placeholder. Keep this flag out of shared and permanent client settings.

The same preview and validation steps apply. The first commit attempt uses the one authorization, including if the request fails. The add-in checks the document again before it writes. It rejects saved, linked, cloud, workshared and occupied projects. The bridge disables C# on this connection. A successful commit reports `approval: "automatic_house"` and leaves the model open and unsaved. If a result is missing, inspect Revit before starting another connection.

## Story, roof and finish inputs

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

## Details that affect accuracy

- Start each wall at the marked origin and follow its arrow. Measure opening centers from that start. Left and right use the wall direction. The hinge points toward `start`, `end`, or `both` for equal-leaf double doors. A reversed wall changes those labels.
- Use `hinge_offset` for a dimensioned pivot. It is positive toward the swing. Zero requires a centered pivot. This requires a measurable 90° arc (both leaves for double doors), including the open and closed leaf tips. Without an offset the family decides the setback. Verify calibration before supplying `hinge_along_hand` and `swing_along_facing` for symbols with no arc.
- Fixture angles run counterclockwise from east. Schematic toilets, sinks and showers use dimensioned solids. These have no plumbing connectors. To place an existing Revit family, use its insertion point and verify its front as described below.
- A door swings through a 90° arc. The drawing check flags clearance conflicts with the rotated width and depth of a schematic fixture. For a loaded family it can check only the insertion point. Inspect the actual shape and swing in Revit before accepting a placement.
- Floor slabs on one story may share an edge. Their interiors cannot overlap. Give each room a distinct point inside its enclosure. The drawing check rejects coincident room points. Revit verifies the enclosure.
- The builder creates new straight walls, hosted openings, rooms, level floors, footprint roofs and straight stair runs. It rejects overlapping wall axes and stops on a failed measurement. Joined roof valleys, dormers, turning stairs, headroom and code compliance need separate review. It does not reconcile an existing house or generate construction sheets.

## Check a real fixture family

The Revit facing axis can point sideways. First preview one instance without calibration. Compare its `facing_axis` with the visible front in a north-up plan. Measure the signed counterclockwise angle from that axis to the front. Supply it as `front_offset_degrees` and preview again. This value belongs to the family. Keep `angle` equal to the direction on the drawing.

For example, the English Imperial template's **Water Closet - Flush Tank** reported south while the bowl pointed west. Its offset was −90°. For a bowl facing south use `"angle":270,"front_offset_degrees":-90`. The resulting Revit axis points east. Check the image again if you change family or type. Without calibration a family fixture can only be previewed. For 0° or 180° offsets, `front_along_facing` accepts true or false in place of the angle offset.

## Offline plan preview

Set `$bridge` to the [installed executable](README.md#install-and-connect). To render a structured plan offline to a new PNG file:

```powershell
& $bridge --check-plan native\Examples\Alder-Bend.json --png "$env:TEMP\Alder-Bend.png"
```
