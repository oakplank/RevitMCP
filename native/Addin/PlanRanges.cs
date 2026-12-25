using System.Text.Json;
using Autodesk.Revit.DB;

namespace RevitMCP.Addin;

internal static partial class ModelTools
{
    private static readonly (string Name, PlanViewPlane Plane)[] RangePlanes =
    [
        ("top", PlanViewPlane.TopClipPlane), ("cut", PlanViewPlane.CutPlane),
        ("bottom", PlanViewPlane.BottomClipPlane), ("depth", PlanViewPlane.ViewDepthPlane)
    ];

    // GetLevelId can return a special reference. In particular -1 means
    // Unlimited here. Treating it as the view's level reverses some ranges.
    private sealed record RangePlane(long BaseId, string Reference, long? LevelId, string? Level, double Offset, double? Z)
    {
        internal object Describe() => new
        {
            reference = Reference, level_id = LevelId, level_name = Level,
            offset_ft = Reference == "unlimited" ? (double?)null : Offset,
            offset_mm = Reference == "unlimited" ? (double?)null : Math.Round(Offset * 304.8, 6),
            project_z_ft = Z
        };
    }

    private sealed record PlanRange(string Direction, bool Controlled, Dictionary<string, RangePlane> Planes, string[] Errors)
    {
        internal object Describe() => new
        {
            direction = Direction, template_controlled = Controlled, valid = Errors.Length == 0, errors = Errors,
            top = Planes["top"].Describe(), cut = Planes["cut"].Describe(),
            bottom = Planes["bottom"].Describe(), depth = Planes["depth"].Describe()
        };

        internal (double Cut, double Bottom, double Top, double Depth, bool Up)? Limits(View view)
        {
            if (Errors.Length > 0 || Direction == "unknown" || Planes["cut"].Z is not double cut) return null;
            bool up = Direction == "up";
            double? Limit(string key, bool above) => Planes[key].Reference == "unlimited"
                ? (above ? double.PositiveInfinity : double.NegativeInfinity) : Planes[key].Z;
            var top = Limit("top", true);
            var bottom = view.ViewType == ViewType.CeilingPlan ? cut : Limit("bottom", false);
            var depth = Limit("depth", up);
            // Never guess which story a relative level reference resolved to.
            if (!top.HasValue || !bottom.HasValue || !depth.HasValue) return null;
            return (cut, bottom.Value, top.Value, depth.Value, up);
        }

        internal void Verify(ViewPlan view)
        {
            var actual = ReadPlanRange(view);
            if (actual.Errors.Length != 0)
                throw new InvalidOperationException($"Invalid final view range in {view.Name}. {string.Join(", ", actual.Errors)}.");
            foreach (var (key, expected) in Planes)
            {
                var item = actual.Planes[key];
                if (item.BaseId != expected.BaseId ||
                    (expected.Reference != "unlimited" && Math.Abs(item.Offset - expected.Offset) > 1e-7))
                    throw new InvalidOperationException($"Revit did not retain the {key} plane in {view.Name}. Check the level, view template and other steps.");
            }
        }
    }

    // Upward structural plans can report ViewType.CeilingPlan.
    private static void AddPlanFamily(Dictionary<string, object?> row, View view)
    {
        if (view is ViewPlan && view.Document.GetElement(view.GetTypeId()) is ViewFamilyType type)
            row["view_family"] = type.ViewFamily.ToString();
    }

    private static string PlanDirection(ViewPlan view) => view.ViewType switch
    {
        ViewType.CeilingPlan => "up",
        ViewType.FloorPlan => "down",
        ViewType.EngineeringPlan when view.Document.GetElement(view.GetTypeId()) is ViewFamilyType family =>
            family.PlanViewDirection switch { PlanViewDirection.Up => "up", PlanViewDirection.Down => "down", _ => "unknown" },
        _ => "unknown"
    };

    private static PlanRange ReadPlanRange(ViewPlan view)
    {
        using var range = view.GetViewRange();
        return ReadPlanRange(view, range);
    }

    private static PlanRange ReadPlanRange(ViewPlan view, PlanViewRange range)
    {
        var planes = new Dictionary<string, RangePlane>();
        foreach (var (key, plane) in RangePlanes)
        {
            var id = range.GetLevelId(plane);
            var reference = id == PlanViewRange.Unlimited ? "unlimited" :
                id == PlanViewRange.LevelAbove ? "above" : id == PlanViewRange.LevelBelow ? "below" :
                id == PlanViewRange.Current || id == view.GenLevel?.Id ? "current" : "level";
            var level = reference == "current" ? view.GenLevel :
                reference == "level" ? view.Document.GetElement(id) as Level : null;
            double offset = range.GetOffset(plane);
            planes[key] = new(id.Value, reference, level?.Id.Value, level?.Name, offset, level?.ProjectElevation + offset);
        }
        return new(PlanDirection(view), TemplateControlled(view, BuiltInParameter.PLAN_VIEW_RANGE), planes,
            view.CheckPlanViewRangeValidity(range).Select(e => e.ToString()).ToArray());
    }

    private static PlanRange? TryPlanRange(View view)
    {
        if (view is not ViewPlan plan || view.IsTemplate) return null;
        try { return ReadPlanRange(plan); }
        catch (Exception error) when (RecoverableReadError(error)) { return null; }
    }

    private static PlanRange SetPlanRange(View target, JsonElement input)
    {
        if (target is not ViewPlan view || target.IsTemplate || PlanDirection(view) == "unknown")
            throw new ArgumentException($"Set view_range on a floor, ceiling or structural plan. {target.Name} is not a supported plan.");
        if (IdValue(view.GetPrimaryViewId()) is long parent)
            throw new ArgumentException($"{view.Name} is dependent. Review the other dependent plans and target primary view {parent} explicitly.");
        using var range = view.GetViewRange();
        var before = ReadPlanRange(view, range);
        if (before.Controlled)
            throw new ArgumentException($"The template {view.Document.GetElement(view.ViewTemplateId).Name} controls the view range of {view.Name}.");
        bool ceiling = view.ViewType == ViewType.CeilingPlan;
        if (ceiling && input.TryGetProperty("bottom", out _))
            throw new ArgumentException("A reflected ceiling plan looks up from the cut plane. Change cut instead of bottom.");

        foreach (var (key, plane) in RangePlanes)
        {
            if (!input.TryGetProperty(key, out var change)) continue;
            var level = range.GetLevelId(plane);
            if (change.TryGetProperty("level_id", out _)) level = Required<Level>(view.Document, change, "level_id").Id;
            else if (Text(change, "reference") is string basis)
                level = basis == "unlimited" ? PlanViewRange.Unlimited : view.GenLevel.Id;
            if (level == PlanViewRange.Unlimited)
            {
                if (Text(change, "reference") != "unlimited")
                    throw new ArgumentException($"The {key} plane is unlimited. Set a level_id or reference=current before setting an offset.");
                range.SetOffset(plane, 0);
            }
            else if (change.TryGetProperty("offset_ft", out var feet)) range.SetOffset(plane, feet.GetDouble());
            else if (change.TryGetProperty("offset_mm", out var mm)) range.SetOffset(plane, mm.GetDouble() / 304.8);
            // Offset-only changes preserve any relative reference Revit holds.
            if (change.TryGetProperty("level_id", out _) || change.TryGetProperty("reference", out _))
                range.SetLevelId(plane, level);
        }
        if (ceiling && input.TryGetProperty("cut", out _))
        {
            var cutLevel = range.GetLevelId(PlanViewPlane.CutPlane);
            if (range.GetLevelId(PlanViewPlane.BottomClipPlane) != cutLevel)
                range.SetLevelId(PlanViewPlane.BottomClipPlane, cutLevel);
            range.SetOffset(PlanViewPlane.BottomClipPlane, range.GetOffset(PlanViewPlane.CutPlane));
        }
        var expected = ReadPlanRange(view, range);
        if (expected.Errors.Length != 0)
            throw new ArgumentException($"Invalid view range in {view.Name} ({before.Direction}). {string.Join(", ", expected.Errors)}. Read get_view_settings and adjust the planes together.");
        view.SetViewRange(range);
        return expected;
    }
}
