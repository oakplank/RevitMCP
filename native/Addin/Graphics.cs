using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using OGS = Autodesk.Revit.DB.OverrideGraphicSettings;

namespace RevitMCP.Addin;

internal static partial class ModelTools
{
    private static Color ParseColor(string text, bool allowDefault = false)
    {
        if (allowDefault && text == "default") return Color.InvalidColorValue;
        if (text.Length != 7 || text[0] != '#' ||
            !int.TryParse(text.AsSpan(1), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var rgb))
            throw new ArgumentException("Supply an RGB color such as #704C30.");
        return new Color((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
    }

    private static string? Hex(Color? color) => color?.IsValid == true ? $"#{color.Red:X2}{color.Green:X2}{color.Blue:X2}" : null;

    private sealed record FillInfo(long? id, string? color, bool visible);
    private sealed record OverrideState(
        string? projection_color, string? cut_color, int projection_weight, int cut_weight,
        long? projection_pattern_id, long? cut_pattern_id, int transparency, bool halftone, string detail_level,
        string? surface_fill_color, long? surface_fill_id, bool surface_fill_visible,
        string? cut_fill_color, long? cut_fill_id, bool cut_fill_visible,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] FillInfo? surface_background,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] FillInfo? cut_background);

    private static FillInfo? Background(ElementId id, Color? color, bool visible) =>
        IdValue(id) == null && Hex(color) == null && visible ? null : new(IdValue(id), Hex(color), visible);

    private static OverrideState Settings(OGS g) => new(
        Hex(g.ProjectionLineColor), Hex(g.CutLineColor), g.ProjectionLineWeight, g.CutLineWeight,
        IdValue(g.ProjectionLinePatternId), IdValue(g.CutLinePatternId), g.Transparency, g.Halftone, g.DetailLevel.ToString(),
        Hex(g.SurfaceForegroundPatternColor), IdValue(g.SurfaceForegroundPatternId), g.IsSurfaceForegroundPatternVisible,
        Hex(g.CutForegroundPatternColor), IdValue(g.CutForegroundPatternId), g.IsCutForegroundPatternVisible,
        Background(g.SurfaceBackgroundPatternId, g.SurfaceBackgroundPatternColor, g.IsSurfaceBackgroundPatternVisible),
        Background(g.CutBackgroundPatternId, g.CutBackgroundPatternColor, g.IsCutBackgroundPatternVisible));

    private static View GraphicsView(UIDocument ui, JsonElement args)
    {
        var view = ResolveView(ui, args);
        if (!view.AreGraphicsOverridesAllowed()) throw new ArgumentException("This view does not support graphic overrides.");
        return view;
    }

    private static object Graphics(UIDocument ui, BimSession session, JsonElement args, CancellationToken token)
    {
        var view = GraphicsView(ui, args);
        var ids = session.Resolve(ui, args, token);
        var selection = ui.Selection.GetElementIds().ToHashSet();
        var doc = session.Document;
        var filters = view.GetOrderedFilters().Where(view.GetIsFilterEnabled).Select(id => doc.GetElement(id)).ToArray();
        var result = Page(args, "elements", ids, id =>
        {
            token.ThrowIfCancellationRequested();
            var e = doc.GetElement(id) ?? throw new ArgumentException($"Element {id.Value} does not exist.");
            var cat = e.Category;
            using var overrides = view.GetElementOverrides(id);
            using var category = cat != null && view.IsCategoryOverridable(cat.Id) ? view.GetCategoryOverrides(cat.Id) : null;
            bool Matches(Element filter) => FilterMatches(filter, e, cat, id);
            return new
            {
                element_id = id.Value, selected = selection.Contains(id), hidden = e.IsHidden(view),
                overrides = Settings(overrides), category = cat?.Name,
                category_overrides = category == null ? null : Settings(category),
                filters = filters.Where(Matches).Select(f => new
                {
                    filter_id = f.Id.Value, name = f.Name, visible = view.GetFilterVisibility(f.Id),
                    overrides = Settings(view.GetFilterOverrides(f.Id))
                }).ToArray()
            };
        }, 25);
        result["view_id"] = view.Id.Value;
        result["temporary_isolation"] = view.IsTemporaryHideIsolateActive();
        return result;
    }

    private static ElementId SolidFill(Document doc)
    {
        using var collector = new FilteredElementCollector(doc);
        return collector.OfClass(typeof(FillPatternElement)).Cast<FillPatternElement>()
            .FirstOrDefault(p => p.GetFillPattern().IsSolidFill)?.Id ?? throw new InvalidOperationException("The project has no solid fill pattern.");
    }

    // Only the current workflow shares these checks. Keep element, category
    // and filter overrides separate even if their numeric IDs coincide.
    private sealed class WorkflowGraphics : Dictionary<(long View, string Kind, long Id), GraphicChange> { }

    private sealed class GraphicChange(bool reset, WorkflowGraphics? batch = null, long view = 0,
        string kind = "", bool replace = false)
    {
        private readonly bool clears = reset;
        private readonly Dictionary<GraphicChange, GraphicChange> combinations = [];
        private readonly List<(string Field, Action<OGS> Set, Func<OGS, bool> Matches)> fields = [];
        internal bool Empty => fields.Count == 0;

        internal void Set(string field, Action<OGS> apply, Func<OGS, bool> matches) =>
            fields.Add((field, apply, matches));

        internal void Color(string field, Color? value, Action<OGS, Color> apply, Func<OGS, Color> get)
        {
            if (value == null) return;
            string? expected = Hex(value);
            Set(field, g => apply(g, value), g => Hex(get(g)) == expected);
        }

        private OGS Updated(OGS original)
        {
            var updated = clears ? new OGS() : new OGS(original);
            foreach (var field in fields) field.Set(updated);
            return updated;
        }

        internal OGS Apply(OGS original, ElementId target)
        {
            if (batch != null)
            {
                var key = (view, kind, target.Value);
                var final = this;
                if (batch.TryGetValue(key, out var previous))
                {
                    // Check the earlier step before replacing any of its fields.
                    previous.Check(original, $"{kind} {target.Value}");
                    if (!clears && !combinations.TryGetValue(previous, out final))
                    {
                        final = new GraphicChange(previous.clears);
                        foreach (var earlier in previous.fields)
                        {
                            if (!fields.Any(f => f.Field == earlier.Field)) final.fields.Add(earlier);
                            else if (!replace && !fields.First(f => f.Field == earlier.Field).Matches(original))
                            {
                                string hint = earlier.Field.EndsWith("_fill_id", StringComparison.Ordinal) ||
                                    earlier.Field.EndsWith("_background_id", StringComparison.Ordinal)
                                    ? $" A fill color alone makes the pattern solid. Use {earlier.Field}=keep to preserve the pattern." : "";
                                throw new ArgumentException($"Conflicting {earlier.Field} on {kind} {target.Value}.{hint} Set replace_previous=true on the later step to change it.");
                            }
                        }
                        final.fields.AddRange(fields);
                        combinations[previous] = final;
                    }
                }
                batch[key] = final;
            }
            return Updated(original);
        }

        internal void Verify(OGS actual, ElementId id, string target) =>
            (batch == null ? this : batch[(view, kind, id.Value)]).Check(actual, target);

        private void Check(OGS actual, string target)
        {
            foreach (var field in fields)
                if (!field.Matches(actual))
                    throw new InvalidOperationException($"Revit did not retain {field.Field} on {target}. Check whether this target supports the override.");
            if (!clears) return;
            using var expected = Updated(actual);
            if (Settings(expected) != Settings(actual))
                throw new InvalidOperationException($"Revit did not retain the reset and requested graphics on {target}.");
        }
    }

    private static GraphicChange? GraphicPatch(View view, JsonElement args, WorkflowGraphics? batch, string kind)
    {
        var doc = view.Document;
        var color = Text(args, "color");
        if (color != null && (args.TryGetProperty("projection_color", out _) || args.TryGetProperty("cut_color", out _)))
            throw new ArgumentException("Set color or separate projection_color and cut_color.");
        var projection = color ?? Text(args, "projection_color");
        var cut = color ?? Text(args, "cut_color");
        ElementId? solidFill = null;
        int? Weight(string key)
        {
            if (!args.TryGetProperty(key, out var value)) return null;
            if (value.ValueKind == JsonValueKind.Number) return value.GetInt32();
            if (value.ValueEquals("default")) return OverrideGraphicSettings.InvalidPenNumber;
            throw new ArgumentException($"Use a weight from 1 to 16 or default for {key}.");
        }
        int? projectionWeight = Weight("projection_weight"), cutWeight = Weight("cut_weight");
        ElementId? Pattern(string key)
        {
            if (!args.TryGetProperty(key, out var field)) return null;
            var value = field.ToString();
            if (value == "default") return ElementId.InvalidElementId;
            var solidId = LinePatternElement.GetSolidPatternId();
            if (value == "solid" || value == solidId.Value.ToString(CultureInfo.InvariantCulture)) return solidId;
            return (doc.GetElement(new ElementId(ParseId(field))) as LinePatternElement)?.Id
                ?? throw new ArgumentException($"Use a line pattern ID from list_graphic_patterns for {key}.");
        }
        var projectionPattern = Pattern("projection_pattern_id");
        var cutPattern = Pattern("cut_pattern_id");
        var reset = Flag(args, "reset");
        bool replace = Flag(args, "replace_previous");
        if (replace && batch == null) throw new ArgumentException("Use replace_previous only in a workflow.");
        var patch = new GraphicChange(reset, batch, view.Id.Value, kind, replace);
        if (projectionPattern != null) patch.Set("projection_pattern_id", g => g.SetProjectionLinePatternId(projectionPattern),
            g => g.ProjectionLinePatternId == projectionPattern);
        if (cutPattern != null) patch.Set("cut_pattern_id", g => g.SetCutLinePatternId(cutPattern),
            g => g.CutLinePatternId == cutPattern);
        if (projection != null) patch.Color("projection_color", ParseColor(projection, true),
            (g, v) => g.SetProjectionLineColor(v), g => g.ProjectionLineColor);
        if (cut != null) patch.Color("cut_color", ParseColor(cut, true),
            (g, v) => g.SetCutLineColor(v), g => g.CutLineColor);
        void Fill(string key, Action<OGS, ElementId> setId, Func<OGS, ElementId> getId,
            Action<OGS, Color> setColor, Func<OGS, Color> getColor, Action<OGS, bool> show, Func<OGS, bool> visible)
        {
            string idKey = key + "_id", colorKey = key + "_color", showKey = key + "_visible";
            var tint = Text(args, colorKey) is { } text ? ParseColor(text, true) : null;
            ElementId? id = null;
            if (args.TryGetProperty(idKey, out var field))
            {
                switch (field.ToString())
                {
                    case "keep":
                        if (tint == null || reset)
                            throw new ArgumentException($"Use {idKey}=keep with {colorKey} and without reset.");
                        break;
                    case "default":
                        if (tint is { IsValid: true }) throw new ArgumentException("Use default without a new fill color.");
                        id = ElementId.InvalidElementId;
                        tint = Color.InvalidColorValue;
                        break;
                    case "solid":
                        id = solidFill ??= SolidFill(doc);
                        break;
                    default:
                        var pattern = doc.GetElement(new ElementId(ParseId(field))) as FillPatternElement;
                        using (var details = pattern?.GetFillPattern())
                            if (pattern == null || details?.Target != FillPatternTarget.Drafting)
                                throw new ArgumentException($"Use a drafting fill ID from list_graphic_patterns for {idKey}.");
                        id = pattern.Id;
                        break;
                }
            }
            else if (tint is { IsValid: true }) id = solidFill ??= SolidFill(doc);
            if (id != null) patch.Set(idKey, g => setId(g, id), g => getId(g) == id);
            patch.Color(colorKey, tint, setColor, getColor);
            if (args.TryGetProperty(showKey, out var visibility) || id != null)
            {
                bool on = visibility.ValueKind != JsonValueKind.False;
                patch.Set(showKey, g => show(g, on), g => visible(g) == on);
            }
        }
        Fill("surface_fill",
            (g, v) => g.SetSurfaceForegroundPatternId(v), g => g.SurfaceForegroundPatternId,
            (g, v) => g.SetSurfaceForegroundPatternColor(v), g => g.SurfaceForegroundPatternColor,
            (g, v) => g.SetSurfaceForegroundPatternVisible(v), g => g.IsSurfaceForegroundPatternVisible);
        Fill("surface_background",
            (g, v) => g.SetSurfaceBackgroundPatternId(v), g => g.SurfaceBackgroundPatternId,
            (g, v) => g.SetSurfaceBackgroundPatternColor(v), g => g.SurfaceBackgroundPatternColor,
            (g, v) => g.SetSurfaceBackgroundPatternVisible(v), g => g.IsSurfaceBackgroundPatternVisible);
        Fill("cut_fill",
            (g, v) => g.SetCutForegroundPatternId(v), g => g.CutForegroundPatternId,
            (g, v) => g.SetCutForegroundPatternColor(v), g => g.CutForegroundPatternColor,
            (g, v) => g.SetCutForegroundPatternVisible(v), g => g.IsCutForegroundPatternVisible);
        Fill("cut_background",
            (g, v) => g.SetCutBackgroundPatternId(v), g => g.CutBackgroundPatternId,
            (g, v) => g.SetCutBackgroundPatternColor(v), g => g.CutBackgroundPatternColor,
            (g, v) => g.SetCutBackgroundPatternVisible(v), g => g.IsCutBackgroundPatternVisible);
        if (args.TryGetProperty("transparency", out var trans))
            patch.Set("transparency", g => g.SetSurfaceTransparency(trans.GetInt32()), g => g.Transparency == trans.GetInt32());
        if (args.TryGetProperty("halftone", out var tone))
            patch.Set("halftone", g => g.SetHalftone(tone.GetBoolean()), g => g.Halftone == tone.GetBoolean());
        if (projectionWeight is int pw)
            patch.Set("projection_weight", g => g.SetProjectionLineWeight(pw), g => g.ProjectionLineWeight == pw);
        if (cutWeight is int cw)
            patch.Set("cut_weight", g => g.SetCutLineWeight(cw), g => g.CutLineWeight == cw);
        if (replace && patch.Empty && !reset) throw new ArgumentException("Supply override fields with replace_previous.");
        return reset || !patch.Empty ? patch : null;
    }

    // Membership in the view collector is necessary for a model target,
    // but it cannot prove that a crop or another element does not obscure it.
    private static HashSet<long> ViewCandidates(Document doc, View view, ElementId[] ids)
    {
        using var collector = new FilteredElementCollector(doc, view.Id);
        using var selected = new ElementIdSetFilter(ids);
        return collector.WherePasses(selected).WhereElementIsNotElementType().ToElementIds()
            .Select(id => id.Value).ToHashSet();
    }

    private static Dictionary<string, object?> GraphicsScope(Document doc, View view, ElementId[] ids, bool isolate)
    {
        var result = new Dictionary<string, object?> { ["view_id"] = view.Id.Value, ["count"] = ids.Length };
        if (!FilteredElementCollector.IsViewValidForElementIteration(doc, view.Id))
        {
            if (isolate) throw new ArgumentException($"Cannot check isolation in '{view.Name}'. Choose a model view.");
            result["view_check"] = "Revit cannot list candidates in this view. Target visibility was not checked.";
            return result;
        }
        var candidates = ids.Length == 0 ? [] : ViewCandidates(doc, view, ids);
        result["in_view_count"] = candidates.Count;
        if (isolate && candidates.Count == 0)
            throw new ArgumentException($"None of the {ids.Length} targets is in view '{view.Name}'. Check inspect_view_visibility or choose another view.");
        if (candidates.Count < ids.Length)
        {
            result["outside_view_count"] = ids.Length - candidates.Count;
            result["outside_view_ids"] = ids.Where(id => !candidates.Contains(id.Value)).Take(10).Select(id => id.Value).ToArray();
            result["outside_view_ids_truncated"] = ids.Length - candidates.Count > 10;
            result["view_check"] = candidates.Count == 0
                ? ids.Length == 1 ? "The target is outside this view. Check inspect_view_visibility."
                    : $"None of the {ids.Length} targets are in this view. Check inspect_view_visibility."
                : "Some targets are outside the view. Use inspect_view_visibility for reasons.";
        }
        return result;
    }

    // Run on the final view. A workflow can change the range or crop after
    // applying an override. Resetting old settings needs no visible target.
    private static string? RequireGraphicTargets(JsonElement args, Dictionary<string, object?> report, View view)
    {
        if (report.GetValueOrDefault("in_view_count") is int n && n > 0) return null;
        if (!Flag(args, "allow_empty_view"))
            return (report["count"] is 1 ? $"Could not confirm the target in '{view.Name}'. " :
                $"Could not confirm any of the {report["count"]} targets in '{view.Name}'. ") +
                "Check the view, range and filters. Use allow_empty_view=true only to prepare settings for later.";
        report["allow_empty_view"] = true;
        return null;
    }

    private static BimResult Override(UIDocument ui, BimSession session, JsonElement args, CancellationToken token, WorkflowGraphics? graphics)
    {
        var view = GraphicsView(ui, args);
        var ids = RequiredTargets(ui, session, args, token);
        var patch = GraphicPatch(view, args, graphics, "element") ?? throw new ArgumentException("Specify override fields or reset=true.");
        string? scopeBlock = null;
        var before = new List<object>();
        foreach (var id in ids)
        {
            token.ThrowIfCancellationRequested();
            if (session.Document.GetElement(id) is ElementType)
                throw new ArgumentException($"Use instances for graphic overrides. {id.Value} is a type.");
            using var old = view.GetElementOverrides(id);
            if (before.Count < 50) before.Add(new { element_id = id.Value, overrides = Settings(old) });
            using var g = patch.Apply(old, id);
            view.SetElementOverrides(id, g);
        }
        object Read()
        {
            var after = new List<object>();
            foreach (var id in ids)
            {
                token.ThrowIfCancellationRequested();
                using var actual = view.GetElementOverrides(id);
                patch.Verify(actual, id, $"element {id.Value}");
                if (after.Count < 50) after.Add(new { element_id = id.Value, overrides = Settings(actual) });
            }
            var result = GraphicsScope(session.Document, view, ids, isolate: false);
            if (!patch.Empty) scopeBlock = RequireGraphicTargets(args, result, view);
            result["verified"] = ids.Length;
            result["before"] = before;
            result["after"] = after;
            result["truncated"] = ids.Length > 50;
            return result;
        }
        return new(Read, ids.Select(id => id.Value).ToArray(), view.Id, CheckScope: () => scopeBlock);
    }

    private static BimResult Isolate(UIDocument ui, BimSession session, JsonElement args, bool clear, CancellationToken token)
    {
        var view = ResolveView(ui, args);
        if (!view.CanUseTemporaryVisibilityModes()) throw new ArgumentException("Open a graphical view for temporary isolation.");
        var mode = TemporaryViewMode.TemporaryHideIsolate;
        if (view.IsTemporaryHideIsolateActive())
        {
            if (!clear && !Flag(args, "clear_existing"))
                throw new InvalidOperationException("Existing temporary visibility. Use clear_existing=true to replace it.");
            view.DisableTemporaryViewMode(mode);
            if (!clear) session.Document.Regenerate();
        }
        ElementId[] ids = clear ? [] : RequiredTargets(ui, session, args, token);
        if (clear)
            return new(() => new { view_id = view.Id.Value, isolated = view.IsTemporaryHideIsolateActive(), count = 0 }, null, view.Id);
        view.IsolateElementsTemporary(ids);
        object Read()
        {
            if (!view.IsTemporaryHideIsolateActive())
                throw new InvalidOperationException("Temporary isolation is no longer active in this view.");
            var result = GraphicsScope(session.Document, view, ids, isolate: true);
            result["isolated"] = true;
            return result;
        }
        return new(Read, null, view.Id);
    }
}
