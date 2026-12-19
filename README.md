# RevitMCP

Connect an MCP client to an open Revit project. Inspect elements and schedules, preview edits and compare the results in a Revit view.

RevitMCP runs on Windows. The client starts a C# bridge over standard input and output. A local Windows named pipe connects the bridge to the add-in. No HTTP listener, background service, Python or pyRevit is required.

## Install

Choose the installer for your Revit version. If you have the source, [build the installer](native/README.md#build-from-source) first.

| Revit | Installer | Target |
| --- | --- | --- |
| 2027 | `RevitMCP-Setup.exe` | .NET 10 |
| 2025 | `RevitMCP-2025-Setup.exe` | .NET 8 |

1. Close Revit. Run the installer and choose **Install**. It installs for your Windows account.
2. Start Revit and open a project. For unsigned builds, verify the add-in path under `%LOCALAPPDATA%\RevitMCP\<year>` before loading it.
3. In Setup, click **Check connection** and confirm the project name.
4. Choose **Copy MCP JSON**. Merge the entry into your client's MCP settings and restart the connection. For Codex, you can run the copied **Codex command** in PowerShell instead.

Use the same installer to update, repair or uninstall. If you have several Revit sessions open, [choose the process](native/README.md#install-and-connect) first.

## Work in an existing project

> Find doors on L1 that are at least 900 mm wide. Show each mark and element ID. Flag missing fire ratings. Leave the model unchanged.

The default connection groups BIM operations by topic. The client can look up one operation at a time. It can also use the [full tool list](native/README.md#bim-tools-by-topic) directly.

For a model change, preview the edit and inspect the returned measurements and images. Revit rolls the preview back. To keep it, the client submits the preview token on the same connection. If a connection drops during an edit, check the project before retrying.

## Access

| Setup mode | What the connection can do |
| --- | --- |
| **Inspect only** | Read model data and capture views. |
| **Model with review** (default) | Also change selection, activate views and preview BIM edits. Revit asks before keeping model changes. |
| **Model and run C#** | Also compile and run reviewed C# against the Revit API. |

**C# runs with your Windows permissions.** Revit rollback cannot undo file or network activity. See [script review and temporary trust](native/README.md#code-and-trust). Check your client's data settings before sharing a sensitive model or image with a provider.

## Moving from pyRevit

Disable the old RevitMCP client entry and replace it with the one from Setup. Other pyRevit extensions can stay installed. Setup leaves your client settings alone.

The [native tool guide](native/README.md#moving-from-pyrevit) lists replacements for changed calls. The previous extension and web chat remain available at the [last pyRevit revision](https://github.com/oakplank/RevitMCP/tree/32c9ae80f691dffca644ebc70217ec70f8cdf0fc).

[Tool guide](native/README.md) · [Release notes](native/RELEASE.md) · [Contributing](CONTRIBUTING.md) · [MIT license](LICENSE.md) · [Third-party notices](native/THIRD-PARTY-NOTICES.txt)
