# RevitMCP

Connect an MCP client to an open Revit project. Inspect elements and schedules, preview edits and compare the results in a Revit view.

RevitMCP is now a standalone C# add-in for Windows. It replaces the original pyRevit extension and HTTP server. Your client starts a local bridge over standard input and output. The bridge connects to Revit through a Windows named pipe. Setup requires no Python environment, pyRevit installation or network port.

## Install

Use the installer for your Revit year from [Releases](https://github.com/oakplank/RevitMCP/releases). If the release has no installer, [build it from source](native/README.md#build-from-source).

| Revit | Installer | Windows Desktop Runtime (x64) |
| --- | --- | --- |
| 2027 | `RevitMCP-Setup.exe` | .NET 10 |
| 2025 (experimental) | `RevitMCP-2025-Setup.exe` | .NET 8 or later for Setup |

The 2025 add-in targets .NET 8. Setup warns on [Revit 2025.5 and later](https://help.autodesk.com/cloudhelp/2025/ENU/RevitReleaseNotes/files/2025updates/RevitReleaseNotes_2025updates_2025_5_html.html), which use .NET 10. There is no native installer for 2026 or 2024 and earlier.

1. Close Revit and your MCP client. Run the installer and choose **Install**. It installs for your Windows account.
2. Start Revit and open a project. For unsigned builds, verify the add-in path under `%LOCALAPPDATA%\RevitMCP\<year>` before loading it.
3. In Setup, click **Check connection** and confirm the project name.
4. Choose **Copy MCP JSON** and merge the entry into your client's `mcpServers` settings. For Codex or Claude Code, you can copy a [PowerShell command](native/README.md#connect-an-mcp-client) instead. Restart the connection.

To update, close both applications and run the new installer. Existing client entries may gain tools, including PDF and DWG export. Choose **Inspect only** and replace the entry before reconnecting if you want read access only. Use the installed version's Setup to repair or uninstall. If you have several Revit sessions open, [choose the process](native/README.md#install-and-connect) first.

## Work in an existing project

[Tools on demand](native/README.md#tools-on-demand) starts with seven tools plus `revit_job` when deferred calls are on. The client can look up an operation, compare candidates or load a task guide. It can request [rows and fields from a large reply](native/README.md#read-a-large-reply) without rerunning the operation.

[Filter elements](native/README.md#reuse-element-sets) once and reuse the matching set without sending every ID to the client. RevitMCP rechecks the filter before editing by default. If the matches changed, it stops. For [quantity takeoffs](native/README.md#total-quantities), group totals by level, type or several parameters in the host or a linked model.

[Trace physical connections](native/README.md#inspect-mep-connections) to find open pipe and duct ends, including in a linked model. [Identify elements in a view image](native/README.md#identify-an-element-in-an-image) without switching views. In 2D, check the list of overlapping candidates. Use the selected elements to [measure a gap](native/README.md#measure-a-gap) in the model.

For a model change, preview the edit and inspect the returned measurements and images. Revit rolls the preview back. To keep it, the client submits the preview token on the same connection. A new BIM preview replaces the previous one. To reverse a committed model edit, use Undo in Revit.

New connections copied from Setup return a job ID for calls that take more than five seconds. Clear **Return a job ID** to wait for each call. The client can [retrieve the result](native/README.md#slow-revit-calls) without repeating the operation. After a disconnect, [check what changed](native/README.md#check-what-changed) before continuing.

For bulk changes, [specify which elements and values may change](native/README.md#verify-before-keeping-an-edit). RevitMCP rolls back a mismatch. You can [reuse a successful edit](native/README.md#saved-workflows) with new inputs. Open [Session](native/README.md#session-and-local-history) in Revit to pause the connection or enable local receipts.

## Access

| Setup mode | What the connection can do |
| --- | --- |
| **Inspect only** | Read model data and capture views. |
| **Model with review** (default) | Also change selection, activate views, export drawings and preview BIM edits. Revit asks before keeping model changes. |
| **Model and run C#** | Also compile and run reviewed C# against the Revit API. |

**C# runs with your Windows permissions.** Revit rollback cannot undo file or network activity. See [script review and temporary trust](native/README.md#code-and-trust). Check your client's data settings before sharing a sensitive model or image with a provider.

## Moving from pyRevit

Disable the RevitMCP extension in pyRevit. Remove the old `revitmcp` entry from your client and add the entry from Setup. Other pyRevit extensions can stay installed. If you cloned this repository into your extensions folder, updating the clone replaces the extension.

Many inputs changed, including those for tools that kept their names. [Update saved calls](native/README.md#moving-from-pyrevit) before using them. The previous extension and web chat remain available at the [last pyRevit revision](https://github.com/oakplank/RevitMCP/tree/32c9ae80f691dffca644ebc70217ec70f8cdf0fc).

[Tool guide](native/README.md) · [Release notes](native/RELEASE.md) · [Contributing](CONTRIBUTING.md) · [MIT license](LICENSE.md) · [Third-party notices](native/THIRD-PARTY-NOTICES.txt)
