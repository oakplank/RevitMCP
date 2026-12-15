using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;

namespace RevitMCP.Addin;

internal sealed partial class HousePlacement
{
    private readonly Dictionary<string, HousePlacement> landings = [];
    private readonly Dictionary<string, long> guards = [];

    private void CreateGuard(PlanStair s)
    {
        var path = s.Guard();
        using var loop = new CurveLoop();
        for (int i = 1; i < path.Length; i++)
            loop.Append(Line.CreateBound(Point(path[i - 1]), Point(path[i])));
        var type = doc.GetDefaultElementTypeId(ElementTypeGroup.StairsRailingType);
        if (type == ElementId.InvalidElementId) throw Error(s.Id, "Choose a default railing type in Revit.");
        var guard = Railing.Create(doc, loop, type, level.Id) ?? throw Error(s.Id, "Could not create the stairwell railing.");
        guards.Add(s.Id, guard.Id.Value);
    }

    private long? CheckGuard(PlanStair s)
    {
        if (!s.GuardOffset.HasValue) return null;
        var guard = Get<Railing>(guards[s.Id]);
        var path = s.Guard();
        var lines = guard.GetPath().OfType<Line>().ToArray();
        if (guard.LevelId != level.Id || lines.Length != path.Length - 1)
            throw Error(s.Id, "Unexpected railing level or path.");
        for (int i = 0; i < lines.Length; i++)
        {
            Close(s.Id, "guard start", (XY(lines[i].GetEndPoint(0)) - path[i]).Length(), 0);
            Close(s.Id, "guard end", (XY(lines[i].GetEndPoint(1)) - path[i + 1]).Length(), 0);
        }
        return guard.Id.Value;
    }

    // StairsEditScope owns a transaction group. It must run between transactions,
    // inside the same preview / Undo group that owns the floors and their openings.
    internal void Connect(PlanStair s, HousePlacement upper, ScriptEdits edits)
    {
        Add(s.Id, () =>
        {
            using var scope = new StairsEditScope(doc, $"Stair {s.Id}");
            var stairId = scope.Start(level.Id, upper.level.Id);
            try
            {
                using (var tx = new Transaction(doc, "Create straight stair run"))
                {
                    ScriptEdits.Expect(tx.Start(), TransactionStatus.Started);
                    using var options = tx.GetFailureHandlingOptions();
                    tx.SetFailureHandlingOptions(options.SetClearAfterRollback(true).SetFailuresPreprocessor(edits));
                    var stair = Get<Stairs>(stairId.Value);
                    var type = Get<StairsType>(stair.GetTypeId().Value);
                    void CheckLimit(BuiltInParameter key, string field, double value, bool maximum = false)
                    {
                        if (type.get_Parameter(key) is not { HasValue: true } param) return;
                        var limit = param.AsDouble();
                        if (maximum ? value > limit + 1e-8 : value < limit - 1e-8)
                            throw Error(s.Id, $"{type.Name} requires {field} {(maximum ? "at most" : "at least")} {limit:G7} ft. Requested {value:G7} ft.");
                    }
                    CheckLimit(BuiltInParameter.STAIRSTYPE_MINIMUM_RUN_WIDTH, "run width", s.Width);
                    CheckLimit(BuiltInParameter.STAIRSTYPE_MINIMUM_TREAD_DEPTH, "tread depth", s.Tread);
                    CheckLimit(BuiltInParameter.STAIRSTYPE_MAXIMUM_RISER_HEIGHT, "riser height", (upper.Elevation - z) / s.Risers, true);
                    stair.DesiredRisersNumber = s.Risers;
                    stair.ActualTreadDepth = s.Tread;
                    using var axis = Line.CreateBound(Point(s.Start), Point(s.End));
                    var run = StairsRun.CreateStraightRun(doc, stairId, axis, StairsRunJustification.Center);
                    run.ActualRunWidth = s.Width;
                    cancellation.ThrowIfCancellationRequested();
                    ScriptEdits.Expect(tx.Commit(), TransactionStatus.Committed);
                }
                scope.Commit(edits);
                landings.Add(s.Id, upper);
                return Get<Stairs>(stairId.Value);
            }
            finally
            {
                if (scope.IsActive) scope.Cancel();
            }
        });
    }

    private object MeasureStair(PlanStair s)
    {
        var stair = Get<Stairs>(ids[s.Id]);
        var upper = landings[s.Id];
        var run = Get<StairsRun>(stair.GetStairsRuns().Single().Value);
        var rise = upper.Elevation - z;
        Close(s.Id, "stair base", stair.BaseElevation, z);
        Close(s.Id, "stair top", stair.TopElevation, upper.Elevation);
        Close(s.Id, "run height", run.Height, rise);
        Close(s.Id, "clear width", run.ActualRunWidth, s.Width);
        Close(s.Id, "tread depth", stair.ActualTreadDepth, s.Tread);
        Close(s.Id, "riser height", stair.ActualRiserHeight, rise / s.Risers);
        if (run.ActualRisersNumber != s.Risers || run.ActualTreadsNumber != s.Risers - 1)
            throw Error(s.Id, $"Revit made {run.ActualRisersNumber} risers and {run.ActualTreadsNumber} treads.");
        var path = run.GetStairsPath().ToArray();
        var start = XY(path.First().GetEndPoint(0));
        var end = XY(path.Last().GetEndPoint(1));
        Close(s.Id, "bottom riser displacement", (start - s.Start).Length(), 0);
        Close(s.Id, "top riser displacement", (end - s.End).Length(), 0);
        return new
        {
            type_id = stair.GetTypeId().Value, run_id = run.Id.Value, top_level_id = upper.LevelId,
            opening_floor_id = upper.ids[s.TopFloor], guard_id = upper.CheckGuard(s), base_ft = stair.BaseElevation, top_ft = stair.TopElevation,
            start_ft = new[] { start.X, start.Y }, end_ft = new[] { end.X, end.Y }, width_ft = run.ActualRunWidth,
            risers = run.ActualRisersNumber, treads = run.ActualTreadsNumber,
            riser_ft = stair.ActualRiserHeight, tread_ft = stair.ActualTreadDepth
        };
    }
}
