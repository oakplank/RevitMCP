# RevitMCP 0.6.0 for Windows x64

Use one installer per Revit year. Both years can coexist on the same machine.

| Revit | File | Target |
| --- | --- | --- |
| 2027 | RevitMCP-Setup.exe | .NET 10 |
| 2025 | RevitMCP-2025-Setup.exe | .NET 8 |

[Autodesk changed the runtime in 2025.5](https://help.autodesk.com/cloudhelp/2025/ENU/RevitReleaseNotes/files/2025updates/RevitReleaseNotes_2025updates_2025_5_html.html). The 2025 installer targets Revit 2025 on .NET 8; the 2027 installer targets Revit 2027 on .NET 10.

## Changes

- **12 BIM topics / 155 direct tools in default `--no-code` mode** (18 tools in compact mode; 156 direct / 19 compact with `--allow-code`). Ask any topic for `{"help":true}`, request a single operation's schema, or supply its inputs directly.
- **Visual understanding:** project view and sheet elements into normalized and pixel boxes (`map_view_elements`) and diagnose why an element is visible, hidden, clipped, or occluded (`inspect_view_visibility`).
- **Graphics diagnostics:** trace effective override precedence across element overrides, view filters, templates, categories, subcategories, and phases (`diagnose_element_graphics`), list line/fill patterns (`list_graphic_patterns`), and edit subcategory overrides (`set_subcategory_graphics`).
- **Execution reliability & preview hardening:** per-open-document random nonces for `document_id`, per-document monotonic revision tracking, frozen SHA-256 staging across preview → commit for `load_family`, `create_project_parameter` (zero disk writes during preview), and `edit_tag_family`, 64-character token support in `get_execution_journal`, PE public-visibility filtering in `lookup_revit_api`, model state snapshots/diffs (`snapshot_model_state`, `diff_model_state`), and multi-step workflows (`plan_and_execute_workflow`).
- **Construction documentation, tags & framing:** inspect tag usage across views/sheets and internal tag layout (`inspect_family` with `include_tag_layout=true`, including 2027 read-only label bindings and geometry blockers), clone or explicitly overwrite editable tag families to resize text/borders and selectively reassign tags (`edit_tag_family`), update tag orientation/rotation/leaders with readback verification (`update_annotation`), fit view crops and standard scales with dependent/callout guards (`fit_view_crop`), split/merge schedules (`split_schedule`), arrange mixed aspect-ratio sheets in balanced shelf rows with optional `arrange=reflow`, manage revisions, align/remove viewports, place detail annotations, and export views/sheets directly to PDF and DWG.
- **Native structural framing & double doors:** place native architectural/structural TwoLevelsBased columns (`create_columns`) and horizontal, sloped, or curved structural framing beams/rafters/braces (`create_beams`) with verified rotation and end-join readback, and support equal-leaf double doors (`hinge: "both"`) in `build_house`.
- **Family and parameter management:** inspect family parameters, geometry, hosting, and tag layout (`inspect_family`), load `.rfa` families via frozen staged artifacts (`load_family`), resolve host placement (`resolve_family_placement`), and list or create project parameters (`list_project_parameters`, `create_project_parameter`).
- **Professional BIM workflows:** update Project Information directly (`update_project_info`), inspect and convert internal/shared coordinates (`get_project_coordinates`), inspect/create/assign worksets (by ID or name, with optional `skip_read_only`), edit element phases, inspect Revit links (`inspect_revit_links`), and run model health audits (`audit_model_health`).
- **Installer, bridge CLI, and signing:** added `--version` on both Setup and `RevitMCP.exe`, `--status` JSON reporting (installed version, package match, live image-mapped DLL lock detection), clearer upgrade messaging, and opt-in Authenticode signing (`-CertificateThumbprint`, `-TimestampUrl`) in `package.ps1` and `prepare-release.ps1`.

## First connection

1. Close Revit and the MCP client. Check the installer against a trusted copy of SHA256SUMS.txt with `Get-FileHash .\RevitMCP-Setup.exe`. A checksum verifies file contents; it does not identify the publisher.
2. Run Setup and click **Install** or **Update or repair**. It installs only for this Windows account. No Python, pyRevit, separate service or HTTP listener is required.
3. Open a project in the matching Revit. Verify the add-in path under `%LOCALAPPDATA%\RevitMCP\<year>` before loading it. Click **Check connection** in Setup and confirm the document name.
4. Keep **Model with review** and **Load BIM tools by topic** for the default connection. Copy the MCP JSON into your client or run the copied Codex command. Restart the client. Confirm the active document and view with `get_revit_project_info`.

To uninstall, close both applications and use the same installer. Remove the connection from your client separately.

## Upgrading

Close Revit and the MCP client before updating. Restart both afterward. Replace your client entry to use `--stdio --no-code --compact`. Existing bare `--stdio` entries keep direct operations and reviewed C# access. Choose **Inspect only** to disable model and UI changes.

The default connection cannot run scripts. Selection changes, view activation, and PDF/DWG exports (`export_views_pdf`, `export_views_dwg`) take effect immediately without a preview token. Model edits require a preview token and approval in Revit. Keep document-specific automation flags out of permanent settings.

**C# runs with your Windows permissions.** Revit asks before each script preview and commit unless you grant temporary trust. Rollback cannot undo file or network changes. Check the client's privacy settings before sharing model data or screenshots.
