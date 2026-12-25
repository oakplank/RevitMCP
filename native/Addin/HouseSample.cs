using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace RevitMCP.Addin;

// Only the built-in drawing is available to this local command. No code, input
// file, trust grant, or preview token can be supplied by its caller.
internal static class HouseSample
{
    private static HousePlan Resolve(Document doc, Level level)
    {
        using var input = typeof(HouseSample).Assembly.GetManifestResourceStream("Alder-Bend.json")
            ?? throw new InvalidOperationException("Missing built-in Alder Bend drawing.");
        var source = JsonSerializer.Deserialize<JsonElement>(input);
        var plan = PlanReader.Inspect(source).Plan;
        var ids = new Dictionary<string, long>();
        foreach (var group in TypeMatch.Groups(doc, plan))
        {
            var family = group.Kind switch
            {
                "door" => "Door-Passage-Single-Flush",
                "window" => "Window-Fixed",
                _ => throw new InvalidOperationException("Unexpected sample family.")
            };
            var match = group.Candidates.FirstOrDefault(c => c.Family == family || c.Family == "M_" + family)
                ?? throw new InvalidOperationException($"The sample requires {family}. Use the Multi-discipline template.");
            foreach (var mark in group.Marks) ids.Add(mark, match.Id);
        }
        return plan with
        {
            LevelId = level.Id.Value,
            Doors = plan.Doors.Select(d => d with { TypeId = ids[d.Id] }).ToArray(),
            Windows = plan.Windows.Select(w => w with { TypeId = ids[w.Id] }).ToArray()
        };
    }

    internal static Level RequireEmptyGround(UIApplication app, Document doc)
    {
        var ui = app.ActiveUIDocument;
        var view = WorkingView.Require(ui);
        if (doc.IsFamilyDocument || doc.IsReadOnly || doc.IsModifiable || doc.IsWorkshared || doc.IsLinked ||
            doc.IsModelInCloud || !string.IsNullOrEmpty(doc.PathName) || ui.GetOpenUIViews().All(v => v.ViewId != view.Id) ||
            view.ViewType != ViewType.FloorPlan || view.GenLevel is not Level level || Math.Abs(level.ProjectElevation) > 1e-6)
            throw new InvalidOperationException("Open a new unsaved project on its ground floor plan at elevation zero.");

        // A repeat or an occupied project must stop before the first transaction.
        using var instances = new FilteredElementCollector(doc);
        var existing = instances.WhereElementIsNotElementType().WhereElementIsViewIndependent()
            .FirstOrDefault(e => e is HostObject or FamilyInstance or SpatialElement or DirectShape or RevitLinkInstance
                or ImportInstance or MEPCurve or AssemblyInstance or ModelCurve or Autodesk.Revit.DB.Architecture.Stairs);
        if (existing != null)
            throw new InvalidOperationException($"This build needs an empty project. Found {existing.GetType().Name} {existing.Id.Value}.");

        return level;
    }

    internal static byte[] Build(UIApplication app, Document doc, CancellationToken cancellation,
        PrepareReceipt prepare, Func<long> revision)
    {
        var plan = Resolve(doc, RequireEmptyGround(app, doc));
        cancellation.ThrowIfCancellationRequested();
        var ui = app.ActiveUIDocument;
        var view = WorkingView.Require(ui);
        const string label = "RevitMCP build Alder Bend";
        var edits = new ScriptEdits();
        using var group = new EditGroup(doc, label);
        var receiptId = Guid.NewGuid().ToString("N");
        try
        {
            Func<object>? measure = null;
            edits.Apply(app, doc, label, () => measure = HouseBuilder.Prepare(app, plan, cancellation, edits), cancellation);
            if (edits.Deleted.Length != 0 || edits.Created.Length == 0)
                throw new InvalidOperationException("Could not verify an additive sample build.");
            var result = JsonSerializer.SerializeToElement(measure!());
            var documentId = ModelTools.DocumentId(doc);
            string title = doc.Title;
            byte[] Reply(bool framed) => JsonSerializer.SerializeToUtf8Bytes(new
            {
                status = "success", mode = "commit", transaction = "Committed", approval = "sample_command",
                document_id = documentId, document_title = title, receipt_id = receiptId, framed, result,
                created_count = edits.Created.Length, changed_count = edits.Changed.Length,
                deleted_count = edits.Deleted.Length, created_ids = edits.Created, changed_ids = edits.Changed,
                deleted_ids = edits.Deleted
            });
            var record = prepare(HouseCatalog.Sample.Name, null, edits, receiptId, "sample_command");
            var bytes = Reply(false);
            if (bytes.Length > Protocol.ReplyLimit) throw new InvalidOperationException("The response exceeds 24 MiB.");
            cancellation.ThrowIfCancellationRequested();
            group.Commit();
            try { record(revision()); }
            catch (Exception) { return ScriptEdits.IncompleteReceipt(bytes); }
            if (Frame(ui, view, plan))
            {
                try { return Reply(true); }
                catch (Exception) { } // Preserve the committed reply.
            }
            return bytes;
        }
        catch (Exception e) when (group.GetStatus() == TransactionStatus.Started)
        {
            group.RollBack();
            throw new RolledBackException(e.Message, e);
        }
    }

    // A failed zoom must never make a committed build look safe to repeat.
    internal static bool Frame(UIDocument ui, View view, HousePlan plan)
    {
        try
        {
            var canvas = ui.GetOpenUIViews().First(v => v.ViewId == view.Id);
            var points = plan.Walls.SelectMany(w => new[] { w.Start, w.End }).ToArray();
            canvas.ZoomAndCenterRectangle(new XYZ(points.Min(p => p.X) - 3, points.Min(p => p.Y) - 3, 0),
                new XYZ(points.Max(p => p.X) + 3, points.Max(p => p.Y) + 3, 0));
            ui.RefreshActiveView();
            return true;
        }
        catch (Exception) { return false; }
    }
}
