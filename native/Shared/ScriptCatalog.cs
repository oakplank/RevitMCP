namespace RevitMCP;

internal static class ScriptCatalog
{
    internal static ToolSpec[] Tools { get; } =
    [
        new("execute_revit_code",
            "Run a C# method body in Revit with local approval. Use uiapp, uidoc, doc, view and cancellation. " +
            "System, Collections.Generic, Linq, Autodesk.Revit.UI and DB with its Architecture, Structure and MEP namespaces are imported. Return a small JSON-safe value " +
            "such as return new { id = view.Id.Value }; or omit return. RevitMCP owns the transaction. " +
            "Never start transactions, save, access files or networks, start background work, show dialogs or change the selection. " +
            "Use mode=check and code alone to compile without running. Preview with code and optional PNG capture. " +
            "Use capture=target and return new { view_id = drawing.Id.Value }; for a created view or sheet. " +
            "Preview rolls back model edits. Created IDs are temporary. Only recorded element changes get a commit token. " +
            "Inspect results before an authorized commit. Send mode=commit and the latest preview_token alone " +
            "within 10 minutes to rerun the exact code. Never retry cancellation or an uncertain outcome.",
            """
            {"type":"object","properties":{
              "code":{"type":"string","minLength":1,"maxLength":32000,"description":"C# body. Required for check or preview."},
              "mode":{"type":"string","enum":["check","preview","commit"],"default":"preview"},
              "preview_token":{"type":"string","minLength":64,"maxLength":64,"description":"Single-use token. Required for commit."},
              "capture":{"type":"string","enum":["none","active","3d","both","target"],"description":"Defaults to none for preview. Commit inherits preview capture options."},
              "focus_ids":{"type":"array","maxItems":500,"items":{"type":"integer","minimum":1},"description":"Existing element IDs to frame. Defaults to new model elements for up to 500 additions. Use [] to skip cropping."},
              "allow_clear_redo":{"type":"boolean"},
              "pixel_size":{"type":"integer","minimum":256,"maximum":2048}
            },"additionalProperties":false}
            """)
    ];
}
