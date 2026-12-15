// In-memory test doubles only. This executable has no reference to the Revit
// installation, the add-in, its approval dialog or the named pipe.
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Events;
using Autodesk.Revit.UI;

namespace Autodesk.Revit.DB
{
    public record ElementId(long Value);
    public enum CategoryType { Model }
    public class Element
    {
        public ElementId Id { get; set; } = new(42);
        public string Name => "Test";
        public Element Category => this;
        public CategoryType CategoryType => CategoryType.Model;
        public IDisposable get_BoundingBox(View? _) => new MemoryStream();
    }
    public enum ViewType { FloorPlan, ProjectBrowser, SystemBrowser, Schedule }
    public class View : Element
    {
        public ViewType ViewType { get; set; }
    }
    public class ElementType : Element;
    public class Level : Element
    {
        public double Elevation { get; init; }
        public double ProjectElevation => Elevation;
        public static Level Create(Document doc, double height)
        {
            if (!doc.IsModifiable) throw new Exception("Missing transaction.");
            var level = new Level { Id = new(++doc.NextId), Elevation = height };
            doc.Items.Add(level);
            return level;
        }
    }

    public class Document
    {
        public string Title => "Test";
        public string PathName => "";
        public bool IsValidObject => true;
        public bool IsReadOnly => false;
        public bool IsModifiable, InGroup, RejectEdit, RejectRollback, RejectCommit, MissingEvent;
        public long NextId = 99, Revision, ModifiedId = 11, DeletedId = 12;
        public List<Element> Items = [];
        public Element? GetElement(ElementId id) => Items.Find(e => e.Id == id);
        public event EventHandler<DocumentChangedEventArgs>? DocumentChanged;
        public void Notify(IEnumerable<ElementId> added)
        {
            Revision++;
            if (!MissingEvent) DocumentChanged?.Invoke(this, new(this, added));
        }
    }

    internal enum FailureSeverity { None, Warning, Error }
    internal enum FailureProcessingResult { Continue, ProceedWithRollBack }
    internal interface IFailuresPreprocessor { FailureProcessingResult PreprocessFailures(FailuresAccessor accessor); }
    internal class FailuresAccessor
    {
        public FailureSeverity GetSeverity() => FailureSeverity.Error;
        public FailuresAccessor[] GetFailureMessages() => [this];
        public string GetDescriptionText() => "test failure";
    }
    internal class Options : IDisposable
    {
        public IFailuresPreprocessor? Processor;
        public Options SetForcedModalHandling(bool value) => this;
        public Options SetClearAfterRollback(bool value) => this;
        public void SetFailuresPreprocessor(IFailuresPreprocessor hook) => Processor = hook;
        public void Dispose() { }
    }

    internal enum TransactionStatus { Unknown, Started, Committed, RolledBack, Error }
    internal class TransactionGroup(Document doc, string name) : IDisposable
    {
        private TransactionStatus state;
        private readonly List<Element> before = [.. doc.Items];
        public TransactionStatus GetStatus() => state;
        public TransactionStatus Start()
        {
            if (doc.InGroup || name.Length == 0) throw new Exception("Bad group.");
            doc.InGroup = true;
            return state = TransactionStatus.Started;
        }
        public TransactionStatus RollBack()
        {
            if (doc.IsModifiable) throw new Exception("Inner transaction still open.");
            doc.Items = before;
            doc.InGroup = false;
            doc.Notify([]);
            return state = doc.RejectRollback ? TransactionStatus.Error : TransactionStatus.RolledBack;
        }
        public TransactionStatus Assimilate()
        {
            if (doc.RejectCommit) return TransactionStatus.Error;
            doc.InGroup = false;
            return state = TransactionStatus.Committed;
        }
        public void Dispose() { }
    }
    internal class Transaction(Document doc, string name) : IDisposable
    {
        private readonly List<Element> before = [.. doc.Items];
        private Options options = new();
        public TransactionStatus GetStatus() => doc.IsModifiable ? TransactionStatus.Started : TransactionStatus.Unknown;
        public Options GetFailureHandlingOptions() => options;
        public void SetFailureHandlingOptions(Options value) => options = value;
        public TransactionStatus Start()
        {
            if (!doc.InGroup || doc.IsModifiable || name.Length == 0) throw new Exception("Bad transaction.");
            doc.IsModifiable = true;
            return TransactionStatus.Started;
        }
        public TransactionStatus Commit()
        {
            if (doc.RejectEdit && options.Processor!.PreprocessFailures(new()) == FailureProcessingResult.ProceedWithRollBack)
                return RollBack();
            doc.IsModifiable = false;
            doc.Notify(doc.Items.Except(before).Select(e => e.Id));
            return TransactionStatus.Committed;
        }
        public TransactionStatus RollBack()
        {
            doc.IsModifiable = false;
            doc.Items = before;
            return TransactionStatus.RolledBack;
        }
        public void Dispose() { }
    }
}

namespace Autodesk.Revit.DB.Events
{
    public class DocumentChangedEventArgs(Document doc, IEnumerable<ElementId> added) : EventArgs
    {
        public Document GetDocument() => doc;
        public IEnumerable<ElementId> GetAddedElementIds() => added;
        public ElementId[] GetModifiedElementIds() => [new(doc.ModifiedId)];
        public ElementId[] GetDeletedElementIds() => doc.DeletedId > 0 ? [new(doc.DeletedId)] : [];
    }
}

namespace Autodesk.Revit.UI
{
    public class UIDocument
    {
        public Document Document { get; set; } = new();
        public View ActiveView { get; set; } = new();
        public View? ActiveGraphicalView { get; set; }
        public UIDocument Selection => this;
        public long Selected = 5;
        public ElementId[] GetElementIds() => [new(Selected)];
    }
    public class UIApplication
    {
        public UIDocument ActiveUIDocument { get; } = new();
        public Document Application => ActiveUIDocument.Document;
        public nint MainWindowHandle => 0;
    }
}

namespace RevitMCP.Addin
{
    internal static class ScriptReview
    {
        public static string Decision = "once";
        public static int Calls;
        public static string? LastPlan;
        internal static bool Ask(nint owner, string document, string view, string body, string? summary,
            string capture, CancellationToken stop, bool house = false)
        {
            Calls++;
            if (house) LastPlan = body;
            return Decision switch { "once" => false, "trust" => true, _ => throw new OperationCanceledException("Cancelled") };
        }
    }
    internal static class HouseBuilder
    {
        public static bool Fail, SecondStep;
        internal static Func<object> Prepare(UIApplication app, HousePlan plan, CancellationToken stop, ScriptEdits edits)
        {
            var doc = app.Application;
            var level = Level.Create(doc, plan.Walls.Single().Height);
            if (SecondStep) edits.AfterCommit = () =>
            {
                if (!doc.InGroup || doc.IsModifiable) throw new Exception("Wrong edit scope order.");
                using var run = new Transaction(doc, "Second step");
                run.Start();
                Level.Create(doc, 16);
                run.Commit();
            };
            return () =>
            {
                if (!doc.InGroup || doc.IsModifiable) throw new Exception("Wrong measurement order.");
                if (Fail) throw new InvalidOperationException("Measurement failed.");
                return new { height = level.Elevation };
            };
        }
    }
    internal static class HouseSample
    {
        internal static bool Occupied;
        internal static bool Frame(UIDocument ui, View view, HousePlan plan) => true;
        internal static void RequireEmptyGround(UIApplication app, Document doc)
        {
            if (Occupied) throw new InvalidOperationException("Expected an empty project.");
        }
    }
    internal static class ModelTools
    {
        internal static string DocumentId(Document doc) => "123-456";
        public static bool Fail;
        public static CancellationTokenSource? Stop;
        internal static object[] Capture(UIApplication app, string mode, long[] focus, int size)
        {
            if (!app.Application.InGroup || app.Application.IsModifiable) throw new Exception("Bad capture state.");
            if (Fail) throw new InvalidOperationException("Capture failure.");
            Stop?.Cancel();
            app.Application.Notify([new(99999)]);
            return [new { mode, during = app.Application.Items.Count }];
        }
    }
}
