# RevitMCP

Connect your MCP client to the project open in Autodesk Revit. Read schedules, inspect elements, capture views and preview changes before keeping them.

RevitMCP is a **standalone C# add-in for Windows**. Your client starts a local bridge over standard input and output. The bridge talks to Revit through a Windows named pipe. You need no pyRevit, Python environment, HTTP port or background service.

[Install](#install) · [First request](#first-request) · [Tool guide](native/README.md#bim-tools-by-topic) · [Moving from pyRevit](#moving-from-pyrevit) · [Release notes](native/RELEASE.md)

## Install

Use the installer that matches your Revit year. **This repository contains source code.** If you have a matching installer, go straight to step 2.

| Revit | Build target | Installer |
| --- | --- | --- |
| 2027 | .NET 10 | `RevitMCP-Setup.exe` |
| 2025 | .NET 8 | `RevitMCP-2025-Setup.exe` |

The 2025 installer and automated checks run on Windows. Live validation in Revit 2025 is still pending, including [the runtime change in 2025.5](native/RELEASE.md).

1. **Build from source.** On Windows x64, install the matching .NET SDK and Revit. Open PowerShell in the repository root. Run the following for 2027. For 2025, use `-Year 2025` with the .NET 8 SDK. See [build options](native/README.md#build-from-source) for custom SDK or Revit locations.

   ```powershell
   .\native\package.ps1 -Year 2027
   ```

2. **Install for your Windows account.** Close Revit and run the matching installer from `dist\`. Choose **Install**. Local builds are unsigned. Check the add-in path against `%LOCALAPPDATA%\RevitMCP\<year>\RevitMCP.Addin.dll` before loading it.
3. **Check the connection.** Start Revit, open a project and choose **Check connection** in Setup. Verify the project name.
4. **Connect your client.** Choose an access mode and click **Copy MCP JSON**. Merge the entry into your client's MCP settings and restart the connection. Setup leaves existing entries unchanged.

Use the same installer to update, repair or uninstall. Both years can coexist. For multiple open sessions, see [selecting a Revit process](native/README.md#install-and-connect).

## First request

> Which project and view are active? Find the Door Schedule and tell me which sheets it appears on. Show any doors with blank fire ratings and include their element IDs. Leave the project unchanged.

The default connection exposes nine tools. Four group related BIM operations. Your client can request a short index with `{"help":true}`, look up one operation or call it directly.

| Topic | Examples |
| --- | --- |
| `bim_elements` | Inspect a selection, find blank parameters, count instances by level, read warnings |
| `bim_schedules` | Find schedules, compare fields, read rows and inspect placements |
| `bim_views` | Inspect the active view, find sheets and list their contents |
| `bim_plans` | Check a dimensioned plan and match it to types in the open project |

Project information, levels, view capture, Revit API lookup and house building are available directly. For an example with exact inputs, see [query a schedule and find missing values](native/README.md#bim-tools-by-topic).

## Choose what the client can do

| Setup mode | Access |
| --- | --- |
| **Inspect only** | Read model data, capture images and check plans |
| **Model with review** · default | Also preview a house and request approval in Revit to keep it |
| **Model and run C#** | Also use `execute_revit_code` for custom Revit API operations |

For an existing model, start by checking the document, view and element IDs. A script preview rolls back the Revit transaction. Inspect the result and image. To keep the change, use the preview token on the same connection. A new connection cannot reuse it. If the connection fails during an edit, inspect the model before trying anything else.

**C# runs with your Windows permissions.** Revit asks before each script preview and commit unless you grant temporary trust for that connection and document. Revit rollback cannot undo file or network activity. Your MCP client may send model data and images to its provider. See [code and trust](native/README.md#code-and-trust) and the [C# preview test](native/README.md#test-a-c-preview).

## Try a two-story model

The [Juniper example](native/Examples/Juniper.json) includes two floors, a stair opening, a railing, layered finishes, a gable roof and a shed canopy. [Preview Juniper](native/README.md#preview-two-stories-with-juniper) in an empty Revit 2027 test project. You can inspect both plans and cutaways without keeping the model.

| Exterior | Upper-floor cutaway |
| :---: | :---: |
| ![Juniper exterior with a gable roof and entry canopy](docs/images/juniper-exterior.png) | ![Juniper upper floor showing the stair opening, railing and bathroom](docs/images/juniper-cutaway.png) |

Captured in Revit 2027 during a Juniper preview. Fixtures are schematic. A successful preview checks model geometry and placement. Construction details still need review.

## Moving from pyRevit

This version replaces the Python server and pyRevit routes. It works with your existing MCP client. The previous extension and web chat remain available at [the last pyRevit revision](https://github.com/oakplank/RevitMCP/tree/32c9ae80f691dffca644ebc70217ec70f8cdf0fc).

- Disable the old RevitMCP client entry when switching. Keep other pyRevit extensions as needed. Native Setup does not change them.
- Replace the old Python command with the entry from Setup. A previous web chat configuration or API key is unnecessary.
- Update integrations to use the [native tools](native/README.md#bim-tools-by-topic). Direct mode lists individual native operations. It does not restore the old Python tool names.
- Dedicated tag placement, schedule editing and bulk parameter writes from the previous version have no direct replacement yet. Use reviewed C# for these operations or keep the previous version for workflows that depend on those commands.

[Contributing](CONTRIBUTING.md) · [MIT license](LICENSE.md) · [Third-party notices](native/THIRD-PARTY-NOTICES.txt)
