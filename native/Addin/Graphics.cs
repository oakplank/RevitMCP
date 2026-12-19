using System.Globalization;
using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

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

    private static object Settings(OverrideGraphicSettings g) => new
    {
        projection_color = Hex(g.ProjectionLineColor), cut_color = Hex(g.CutLineColor),
        projection_weight = g.ProjectionLineWeight, cut_weight = g.CutLineWeight,
        projection_pattern_id = IdValue(g.ProjectionLinePatternId), cut_pattern_id = IdValue(g.CutLinePatternId),
        transparency = g.Transparency, halftone = g.Halftone, detail_level = g.DetailLevel.ToString(),
        surface_fill_color = Hex(g.SurfaceForegroundPatternColor), surface_fill_id = IdValue(g.SurfaceForegroundPatternId),
        cut_fill_color = Hex(g.CutForegroundPatternColor), cut_fill_id = IdValue(g.CutForegroundPatternId)
    };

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
            bool Matches(Element filter) => filter switch
            {
                ParameterFilterElement p => cat != null && p.GetCategories().Contains(cat.Id) &&
                    (p.GetElementFilter()?.PassesFilter(e) ?? true),
                SelectionFilterElement s => s.GetElementIds().Contains(id),
                _ => false
            };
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

    private static Func<OverrideGraphicSettings, OverrideGraphicSettings>? GraphicPatch(Document doc, JsonElement args)
    {
        var color = Text(args, "color");
        if (color != null && (args.TryGetProperty("projection_color", out _) || args.TryGetProperty("cut_color", out _)))
            throw new ArgumentException("Set color or separate projection_color and cut_color.");
        var projection = color ?? Text(args, "projection_color");
        var cut = color ?? Text(args, "cut_color");
        var surface = Text(args, "surface_fill_color");
        var fill = Text(args, "cut_fill_color");
        var solid = surface != null || fill != null ? SolidFill(doc) : null;
        bool reset = Flag(args, "reset");
        bool patch = projection != null || cut != null || solid != null ||
            new[] { "transparency", "halftone", "projection_weight", "cut_weight" }.Any(k => args.TryGetProperty(k, out _));
        if (reset && patch) throw new ArgumentException("Specify override fields or reset=true alone.");
        if (!reset && !patch) return null;
        return old =>
        {
            var g = reset ? new OverrideGraphicSettings() : new OverrideGraphicSettings(old);
            if (projection != null) g.SetProjectionLineColor(ParseColor(projection, true));
            if (cut != null) g.SetCutLineColor(ParseColor(cut, true));
            if (surface != null) g.SetSurfaceForegroundPatternId(solid).SetSurfaceForegroundPatternColor(ParseColor(surface))
                .SetSurfaceForegroundPatternVisible(true);
            if (fill != null) g.SetCutForegroundPatternId(solid).SetCutForegroundPatternColor(ParseColor(fill))
                .SetCutForegroundPatternVisible(true);
            if (args.TryGetProperty("transparency", out var trans)) g.SetSurfaceTransparency(trans.GetInt32());
            if (args.TryGetProperty("halftone", out var tone)) g.SetHalftone(tone.GetBoolean());
            if (args.TryGetProperty("projection_weight", out var pw)) g.SetProjectionLineWeight(pw.GetInt32());
            if (args.TryGetProperty("cut_weight", out var cw)) g.SetCutLineWeight(cw.GetInt32());
            return g;
        };
    }

    private static BimResult Override(UIDocument ui, BimSession session, JsonElement args, CancellationToken token)
    {
        var view = GraphicsView(ui, args);
        var ids = RequiredTargets(ui, session, args, token);
        var patch = GraphicPatch(session.Document, args) ?? throw new ArgumentException("Specify override fields or reset=true alone.");
        var before = new List<object>();
        foreach (var id in ids)
        {
            token.ThrowIfCancellationRequested();
            if (session.Document.GetElement(id) is ElementType)
                throw new ArgumentException($"Use instances for graphic overrides. {id.Value} is a type.");
            using var old = view.GetElementOverrides(id);
            if (before.Count < 50) before.Add(new { element_id = id.Value, overrides = Settings(old) });
            using var g = patch(old);
            view.SetElementOverrides(id, g);
        }
        return new(() => new
        {
            view_id = view.Id.Value, count = ids.Length, before, truncated = ids.Length > 50,
            after = ids.Take(50).Select(id => new { element_id = id.Value, overrides = Settings(view.GetElementOverrides(id)) })
        }, ids.Select(id => id.Value).ToArray(), view.Id);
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
        }
        ElementId[] ids = clear ? [] : RequiredTargets(ui, session, args, token);
        if (!clear) view.IsolateElementsTemporary(ids);
        return new(() => new { view_id = view.Id.Value, isolated = view.IsTemporaryHideIsolateActive(), count = ids.Length },
            null, view.Id);
    }
}
