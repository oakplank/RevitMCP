using Autodesk.Revit.DB;

namespace RevitMCP.Addin;

internal sealed class HouseResources
{
    public readonly List<object> CreatedTypes = [];
    public readonly Dictionary<(string Kind, long Seed, double Width, double Height, string? Assembly), long> Copies = [];
    public readonly Dictionary<string, ElementId> Materials = [];
    public readonly Dictionary<long, object> Assemblies = [];
    public readonly HashSet<string> Warnings = [];
}

internal sealed partial class HousePlacement
{
    // Replace input bindings only on this run's private plan. A commit starts
    // from the original reviewed seed IDs, never from temporary preview IDs.
    private void ResolveTypes()
    {
        plan = plan with
        {
            Walls = plan.Walls.Select(w => w with
            {
                TypeId = SystemType<WallType>(w.Id, "wall", w.Representation, w.TypeId, w.Thickness, w.Assembly)
            }).ToArray(),
            Floors = plan.Floors.Select(f => f with
            {
                TypeId = SystemType<FloorType>(f.Id, "floor", f.Representation, f.TypeId, f.Thickness, f.Assembly)
            }).ToArray(),
            Roofs = plan.Roofs.Select(r => r with
            {
                TypeId = SystemType<RoofType>(r.Id, "roof", r.Representation, r.TypeId, r.Thickness, r.Assembly)
            }).ToArray(),
            Doors = plan.Doors.Select(d => d with
            {
                TypeId = OpeningType(d.Id, true, d.Representation, d.TypeId, d.Width, d.Height)
            }).ToArray(),
            Windows = plan.Windows.Select(w => w with
            {
                TypeId = OpeningType(w.Id, false, w.Representation, w.TypeId, w.Width, w.Height)
            }).ToArray()
        };
        if (resources.CreatedTypes.Count > 0) doc.Regenerate();
    }

    private static string AvailableName(IEnumerable<Element> types, string desired)
    {
        var names = types.Select(t => t.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        string name = desired;
        for (int n = 2; names.Contains(name); n++) name = $"{desired} ({n})";
        return name;
    }

    private static T Duplicate<T>(T seed, string name) where T : ElementType
    {
        var copy = (T)seed.Duplicate(name);
        // A type mark identifies one type in schedules. Never carry a user's
        // mark into a new size or change the mark on the original.
        var mark = copy.get_Parameter(BuiltInParameter.ALL_MODEL_TYPE_MARK);
        if (mark != null && !string.IsNullOrEmpty(mark.AsString()) &&
            (mark.IsReadOnly || !mark.Set(string.Empty)))
            throw new InvalidOperationException($"Cannot clear the inherited Type Mark on '{name}'. Choose another type.");
        return copy;
    }

    private static bool Simple(HostObjAttributes type)
    {
        if (!type.CanBeCopied || type is WallType { Kind: not WallKind.Basic } or FloorType { IsFoundationSlab: true })
            return false;
        using var structure = type.GetCompoundStructure();
        // Revit can store a simple wall as a vertically compound structure.
        // Check for an unbroken layer instead of testing its storage format.
        if (structure is not { LayerCount: 1, VariableLayerIndex: -1 }
            || (structure.IsVerticallyCompound && !structure.IsVerticallyHomogeneous())
            || structure.GetLayerFunction(0) != MaterialFunctionAssignment.Structure) return false;
        return type is not WallType || (structure.GetWallSweepsInfo(WallSweepType.Sweep).Count == 0
            && structure.GetWallSweepsInfo(WallSweepType.Reveal).Count == 0);
    }

    private long SystemType<T>(string id, string kind, string mode, long supplied, double? thickness, PlanAssembly? assembly) where T : HostObjAttributes
    {
        cancellation.ThrowIfCancellationRequested();
        if (mode == "family") return supplied;
        if (mode != "generic" || supplied != 0 || thickness is not double width || width < CompoundStructure.GetMinimumLayerThickness())
            throw Error(id, $"Generic {kind} needs a valid thickness and no type ID.");
        var key = (kind, 0L, width, 0d, assembly?.Id);
        if (resources.Copies.TryGetValue(key, out var used)) return used;

        using var collector = new FilteredElementCollector(doc);
        var types = collector.OfClass(typeof(T)).Cast<T>().OrderBy(t => t.Id.Value).ToArray();
        var seed = types.FirstOrDefault(Simple)
            ?? throw Error(id, $"No copyable single-layer {kind} type. Load one or specify a matching project type.");
        var name = AvailableName(types, FormattableString.Invariant($"RevitMCP {assembly?.Id ?? "Generic"} {kind} {width * 304.8:0.###} mm"));
        var copy = Duplicate(seed, name);
        if (assembly == null)
        {
            using var layers = copy.GetCompoundStructure();
            layers.SetLayerWidth(0, width);
            copy.SetCompoundStructure(layers);
            warnings.Add($"Generic {kind} types inherit a single layer and material from a project type. Check material and assembly.");
        }
        else ApplyAssembly(copy, assembly);
        resources.CreatedTypes.Add(new { kind, source_type_id = seed.Id.Value, type_id = copy.Id.Value, name });
        return resources.Copies[key] = copy.Id.Value;
    }

    private long OpeningType(string id, bool door, string mode, long supplied, double width, double height)
    {
        cancellation.ThrowIfCancellationRequested();
        if (mode == "family") return supplied;
        if (mode != "resize" || supplied <= 0) throw Error(id, "Resize requires an explicit family type ID.");
        string kind = door ? "door" : "window";
        var key = (kind, supplied, width, height, (string?)null);
        if (resources.Copies.TryGetValue(key, out var used)) return used;
        var seed = Get<FamilySymbol>(supplied);
        if (seed.Category?.Id.Value != (long)(door ? BuiltInCategory.OST_Doors : BuiltInCategory.OST_Windows)
            || seed.Family.FamilyPlacementType != FamilyPlacementType.OneLevelBasedHosted)
            throw Error(id, $"Type {supplied} must be a wall-hosted {kind}.");
        var widthKey = door ? BuiltInParameter.DOOR_WIDTH : BuiltInParameter.WINDOW_WIDTH;
        var heightKey = door ? BuiltInParameter.DOOR_HEIGHT : BuiltInParameter.WINDOW_HEIGHT;
        if (Math.Abs(Length(seed, widthKey) - width) < 1e-9 && Math.Abs(Length(seed, heightKey) - height) < 1e-9)
            return supplied;
        if (!seed.CanBeCopied) throw Error(id, $"Type {supplied} cannot be copied to a new size.");
        var name = AvailableName(seed.Family.GetFamilySymbolIds().Select(i => doc.GetElement(i)),
            FormattableString.Invariant($"RevitMCP {kind} {width * 304.8:0.###} x {height * 304.8:0.###} mm"));
        var copy = Duplicate(seed, name);
        Offset(id, copy, widthKey, width);
        Offset(id, copy, heightKey, height);
        resources.CreatedTypes.Add(new { kind, source_type_id = seed.Id.Value, type_id = copy.Id.Value, name });
        warnings.Add($"Resized {kind} types use nominal family dimensions. Check the actual frame and clear opening.");
        return resources.Copies[key] = copy.Id.Value;
    }
}
