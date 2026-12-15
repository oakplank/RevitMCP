# RevitMCP 0.4.0 for Windows x64

This is an unsigned local release candidate for manual review. Use one installer per Revit year.

| Revit | File | Target |
| --- | --- | --- |
| 2027 | RevitMCP-Setup.exe | .NET 10 |
| 2025 on .NET 8 | RevitMCP-2025-Setup.exe | .NET 8, pending live validation |

[Autodesk changed the runtime in 2025.5](https://help.autodesk.com/cloudhelp/2025/ENU/RevitReleaseNotes/files/2025updates/RevitReleaseNotes_2025updates_2025_5_html.html). Treat that update as unverified. The 2027 installer targets Revit 2027 only.

House results include each element's Revit unique ID. Detailed element reads include the hand and facing directions of point-based family instances. Use these values to check for a replacement or a flip at the same location. Only a committed result describes elements kept in the project.

## First connection

1. Close Revit and the MCP client. Check the installer against a trusted copy of SHA256SUMS.txt with `Get-FileHash .\RevitMCP-Setup.exe`. A checksum verifies file contents. It does not identify the publisher.
2. Run Setup and click **Install** or **Update or repair**. It installs only for this Windows account. No Python, pyRevit, separate service or HTTP listener is required.
3. Open a project in the matching Revit. Verify the add-in path under `%LOCALAPPDATA%\RevitMCP\<year>` before loading it. Click **Check connection** in Setup. Confirm the document name.
4. Keep **Model with review** and **Load BIM tools by topic** for the default connection. Copy the MCP JSON into your client or run the copied Codex command. Restart the client. Ask *Which project is open? Which sheets contain schedules?*

To uninstall, close both applications and use the same installer. Remove the connection from your client separately.

## Changes for existing users

- Setup and `--config` now generate `--stdio --no-code --compact`. You can inspect the model and preview a house. Revit asks before keeping a house. Choose **Inspect only** to disable building too.
- **Model and run C#** exposes reviewed scripts. A separate approval in Revit is required for each script unless you grant temporary trust. C# runs with your Windows permissions. Revit rollback does not undo file or network changes.
- Setup leaves existing client entries alone. Bare `--stdio` retains the original direct tools and reviewed C# access. Replace the entry to adopt the new defaults. These settings apply to one client process. Other programs running as you can start another process.
- Each BIM topic now supports a short index with `{"help":true}`. The original full help and direct calls still work. Ask for a parameter summary, then use `filter_elements` with `where` to retrieve only the matching elements.
- The bridge and add-in reject ambiguous JSON. Setup checks the installed files before copying a connection or running a check.
- The bridge continues to accept cancellations when its request queue fills. It rejects excess tool calls before sending them to Revit.
- Plan previews fit rotated fixtures and door arcs. The drawing check flags door swings through schematic fixtures. It rejects overlapping slabs or coincident room points on the same story.

The client may send model data or screenshots to its AI provider. Check the client's privacy settings before opening a sensitive project.

## Before public release

Test each package in the matching Revit. Check a read-only schedule and parameter query, a rolled-back house preview, a denied C# request, a reviewed C# preview and revocation of trust. Use a new disposable project. Inspect the results before approving distribution. The automated checks exercise the packages in temporary profiles and simulate the script review workflow. They do not start Revit.

RevitMCP-Native-Source.zip contains the native source, license, test drawings and build instructions in `native/README.md`. The separate pyRevit extension and web chat are outside this package.
