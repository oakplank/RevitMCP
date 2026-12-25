using System.Text.Json;
using Autodesk.Revit.DB;

namespace RevitMCP.Addin;

internal static partial class ModelTools
{
    private static object MaterialDetails(Material item) => new
    {
        material_id = item.Id.Value, name = item.Name, material_class = item.MaterialClass, color = Hex(item.Color),
        transparency = item.Transparency, shininess = item.Shininess, smoothness = item.Smoothness,
        use_render_appearance_for_shading = item.UseRenderAppearanceForShading,
        appearance_asset_id = IdValue(item.AppearanceAssetId)
    };

    private static object MaterialList(Document doc, JsonElement args)
    {
        using var all = new FilteredElementCollector(doc);
        var name = Text(args, "name_contains");
        var category = Text(args, "class_contains");
        var items = all.OfClass(typeof(Material)).Cast<Material>()
            .Where(m => Contains(m.Name, name) && Contains(m.MaterialClass, category))
            .OrderBy(m => m.Name).ThenBy(m => m.Id.Value).ToArray();
        return Page(args, "materials", items, MaterialDetails);
    }

    private static BimResult EditMaterial(Document doc, JsonElement args, bool create)
    {
        string? name = create || args.TryGetProperty("name", out _) ? Nonblank(args, "name") : null;
        var color = Text(args, "color");
        bool? use = args.TryGetProperty("use_render_appearance_for_shading", out var flag) ? flag.GetBoolean() : null;
        if (color != null && use == true) throw new ArgumentException("Choose explicit color or render-based shading.");
        if (color != null) use = false;
        bool transparency = args.TryGetProperty("transparency", out var alpha);
        bool shininess = args.TryGetProperty("shininess", out var shine);
        bool smoothness = args.TryGetProperty("smoothness", out var smooth);
        if (name == null && use == null && !transparency && !shininess && !smoothness)
            throw new ArgumentException("Supply a name or material setting to change.");
        Material material;
        if (!create) material = Required<Material>(doc, args, "material_id");
        else if (args.TryGetProperty("source_material_id", out _))
            material = Required<Material>(doc, args, "source_material_id").Duplicate(name!);
        else material = (Material)doc.GetElement(Material.Create(doc, name!));
        object? before = create ? null : MaterialDetails(material);
        if (!create && name != null) material.Name = name;
        if (use != null) material.UseRenderAppearanceForShading = use.Value;
        if (color != null) material.Color = ParseColor(color);
        if (transparency) material.Transparency = alpha.GetInt32();
        if (shininess) material.Shininess = shine.GetInt32();
        if (smoothness) material.Smoothness = smooth.GetInt32();
        object Read()
        {
            if (name != null && material.Name != name || use != null && material.UseRenderAppearanceForShading != use ||
                color != null && !color.Equals(Hex(material.Color), StringComparison.OrdinalIgnoreCase) ||
                transparency && material.Transparency != alpha.GetInt32() || shininess && material.Shininess != shine.GetInt32() ||
                smoothness && material.Smoothness != smooth.GetInt32())
                throw new InvalidOperationException("Revit did not retain all material settings.");
            return new { before, material = MaterialDetails(material), affects_all_uses = !create };
        }
        return new(Read, ResultIds: [material.Id]);
    }

    private static BimResult EditLayers(Document doc, JsonElement args)
    {
        var type = Required<HostObjAttributes>(doc, args, "type_id");
        using var layers = type.GetCompoundStructure() ?? throw new ArgumentException("This type has no compound structure.");
        var original = layers.GetLayers().Select(l => l.MaterialId).ToArray();
        var expected = original.ToArray();
        var changed = new HashSet<int>();
        foreach (var row in args.GetProperty("layers").EnumerateArray())
        {
            int index = row.GetProperty("index").GetInt32();
            if (index >= expected.Length || !changed.Add(index)) throw new ArgumentException($"Invalid or repeated layer {index}.");
            expected[index] = Required<Material>(doc, row, "material_id").Id;
            layers.SetMaterialId(index, expected[index]);
        }
        type.SetCompoundStructure(layers);
        object Read()
        {
            using var after = type.GetCompoundStructure();
            if (after == null || !after.GetLayers().Select(l => l.MaterialId).SequenceEqual(expected))
                throw new InvalidOperationException("Revit did not retain the material layer assignments.");
            return new { type_id = type.Id.Value, name = TypeName(type), affects_all_instances = true,
                layers = after.GetLayers().Select((l, i) =>
                new { index = i, function = l.Function.ToString(), width_ft = l.Width,
                    previous_material_id = IdValue(original[i]), material_id = IdValue(l.MaterialId), material = doc.GetElement(l.MaterialId)?.Name }).ToArray() };
        }
        return new(Read, ResultIds: [type.Id]);
    }

    private static BimResult PaintFaces(Document doc, JsonElement args, bool paint, CancellationToken token)
    {
        var element = Required<HostObject>(doc, args, "element_id");
        CheckEditable(element);
        var material = paint ? Required<Material>(doc, args, "material_id") : null;
        var keys = new Dictionary<string, long?>();
        Face FaceAt(string key)
        {
            var r = Reference.ParseFromStableRepresentation(doc, key);
            if (r.ElementId != element.Id || element.GetGeometryObjectFromReference(r) is not PlanarFace face)
                throw new ArgumentException($"Choose a planar face reference from element {element.Id}.");
            return face;
        }
        long? Paint(Face face) => doc.IsPainted(element.Id, face) ? IdValue(doc.GetPaintedMaterial(element.Id, face)) : null;
        foreach (var raw in args.GetProperty("stable_references").EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            string key = raw.GetString()!;
            var face = FaceAt(key);
            var prior = Paint(face);
            if (!keys.TryAdd(key, prior)) throw new ArgumentException("Repeated face reference.");
            if (material == null)
            {
                if (prior == null) throw new ArgumentException("This face has no paint to remove.");
                doc.RemovePaint(element.Id, face);
            }
            else if (prior != material.Id.Value)
            {
                if (prior != null && !Flag(args, "replace_existing"))
                    throw new ArgumentException("This face is already painted. Inspect it before using replace_existing.");
                doc.Paint(element.Id, face, material.Id);
            }
        }
        object Read()
        {
            var values = keys.Select(pair =>
            {
                var face = FaceAt(pair.Key);
                long? actual = Paint(face);
                if (actual != material?.Id.Value) throw new InvalidOperationException("Face paint readback failed.");
                return new { stable_reference = pair.Key, previous_material_id = pair.Value, material_id = actual, area_sq_ft = face.Area };
            }).ToArray();
            return new { element_id = element.Id.Value, faces = values };
        }
        return new(Read, [element.Id.Value], ResultIds: [element.Id]);
    }
}
