using System.Globalization;

namespace RevitMCP.Addin;

internal sealed record GraphicValues(
    string? ProjectionColor = null,
    string? CutColor = null,
    int? ProjectionWeight = null,
    int? CutWeight = null,
    string? ProjectionPattern = null,
    string? CutPattern = null,
    string? SurfaceFillColor = null,
    string? SurfaceFillPattern = null,
    string? CutFillColor = null,
    string? CutFillPattern = null,
    int? Transparency = null,
    bool? Halftone = null);

internal sealed record GraphicLayer(
    string SourceKind,
    string SourceName,
    long? SourceId,
    bool LockedByTemplate,
    GraphicValues Values);

internal sealed record EffectiveAttribute(
    string? Value,
    string SourceKind,
    string SourceName,
    long? SourceId,
    bool LockedByTemplate,
    string RecommendedAction);

// Pure precedence model for graphics override diagnostics.
// Revit applies view overrides in this order: element override, filters in
// their ordered list, phase filter override, category overrides (subcategory
// more specific), object styles, material shading/patterns, then view defaults.
internal static class GraphicsPrecedence
{
    internal const string ElementOverride = "element_override";
    internal const string ViewFilter = "view_filter";
    internal const string PhaseOverride = "phase_override";
    internal const string CategoryOverride = "category_override";
    internal const string SubcategoryOverride = "subcategory_override";
    internal const string ObjectStyle = "object_style";
    internal const string Material = "material";
    internal const string ViewDefault = "view_default";

    internal static readonly string[] Attributes =
    [
        "projection_color", "cut_color", "projection_weight", "cut_weight",
        "projection_pattern", "cut_pattern", "surface_fill_color", "surface_fill_pattern",
        "cut_fill_color", "cut_fill_pattern", "transparency", "halftone"
    ];

    internal static IReadOnlyDictionary<string, EffectiveAttribute> Resolve(IReadOnlyList<GraphicLayer> orderedLayers)
    {
        ArgumentNullException.ThrowIfNull(orderedLayers);
        // Rank by source kind so the exact Revit precedence holds even if the
        // caller supplied layers out of order. LINQ ordering is stable, keeping
        // the supplied filter order for equally ranked view filters.
        var ranked = orderedLayers.Select((layer, index) => (Layer: layer, Index: index))
            .OrderBy(pair => Rank(pair.Layer.SourceKind))
            .ThenBy(pair => pair.Index)
            .Select(pair => pair.Layer)
            .ToArray();
        var resolved = new Dictionary<string, EffectiveAttribute>(StringComparer.Ordinal);
        foreach (var attribute in Attributes)
        {
            EffectiveAttribute? winner = null;
            foreach (var layer in ranked)
            {
                var value = ValueOf(layer.Values, attribute);
                if (value == null) continue;
                winner = new EffectiveAttribute(value, layer.SourceKind, layer.SourceName, layer.SourceId,
                    layer.LockedByTemplate, RecommendedAction(layer.SourceKind, layer.LockedByTemplate, layer.SourceName));
                break;
            }
            resolved[attribute] = winner ?? new EffectiveAttribute(null, ViewDefault, "Revit view default", null, false,
                RecommendedAction(ViewDefault, false, null));
        }
        return resolved;
    }

    internal static string RecommendedAction(string sourceKind, bool lockedByTemplate, string? sourceName = null)
    {
        string action = sourceKind switch
        {
            ElementOverride => "bim_graphics.override_element_graphics (reset=true clears it)",
            ViewFilter => "bim_graphics.set_view_filter",
            PhaseOverride => "Revit phase filter override; change the phase filter or use bim_graphics.override_element_graphics",
            CategoryOverride => "bim_graphics.set_category_graphics",
            SubcategoryOverride => "bim_graphics.set_subcategory_graphics",
            ObjectStyle => sourceName?.Contains("Subcategory", StringComparison.OrdinalIgnoreCase) == true
                ? "bim_graphics.set_subcategory_graphics"
                : "bim_graphics.set_category_graphics",
            Material => "bim_materials.update_material",
            _ => "bim_graphics.override_element_graphics or bim_graphics.set_category_graphics"
        };
        if (lockedByTemplate)
            action += "; controlled by the view template: edit the template or detach it with bim_views.update_view";
        return action;
    }

    // Tags obvious visual hues while preserving the exact RGB values so a
    // diagnostic can tell blue Door Frame lines from ordinary black lines.
    internal static string DescribeColor(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return "unset";
        if (hex.Length != 7 || hex[0] != '#' ||
            !int.TryParse(hex.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var rgb))
            return $"other ({hex})";
        int r = (rgb >> 16) & 255, g = (rgb >> 8) & 255, b = rgb & 255;
        string label;
        if (r < 24 && g < 24 && b < 24) label = "black";
        else if (r > 231 && g > 231 && b > 231) label = "white";
        else if (Math.Abs(r - g) < 16 && Math.Abs(g - b) < 16 && Math.Abs(r - b) < 16) label = "gray";
        else if (b > r + 40 && b > g + 20) label = "blue";
        else if (r > g + 40 && r > b + 40) label = "red";
        else if (g > r + 20 && g > b + 20) label = "green";
        else label = "other";
        return $"{label} ({hex}, rgb {r},{g},{b})";
    }

    private static int Rank(string? sourceKind) => sourceKind switch
    {
        ElementOverride => 0,
        ViewFilter => 1,
        PhaseOverride => 2,
        CategoryOverride => 3,
        SubcategoryOverride => 4,
        ObjectStyle => 5,
        Material => 6,
        ViewDefault => 7,
        _ => 8
    };

    private static string? ValueOf(GraphicValues values, string attribute) => attribute switch
    {
        "projection_color" => Normalize(values.ProjectionColor),
        "cut_color" => Normalize(values.CutColor),
        "projection_weight" => values.ProjectionWeight?.ToString(CultureInfo.InvariantCulture),
        "cut_weight" => values.CutWeight?.ToString(CultureInfo.InvariantCulture),
        "projection_pattern" => Normalize(values.ProjectionPattern),
        "cut_pattern" => Normalize(values.CutPattern),
        "surface_fill_color" => Normalize(values.SurfaceFillColor),
        "surface_fill_pattern" => Normalize(values.SurfaceFillPattern),
        "cut_fill_color" => Normalize(values.CutFillColor),
        "cut_fill_pattern" => Normalize(values.CutFillPattern),
        "transparency" => values.Transparency?.ToString(CultureInfo.InvariantCulture),
        "halftone" => values.Halftone is { } halftone ? (halftone ? "true" : "false") : null,
        _ => null
    };

    private static string? Normalize(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
