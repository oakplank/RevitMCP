using Autodesk.Revit.DB;

namespace RevitMCP.Addin;

internal sealed partial class HousePlacement
{
    private static MaterialFunctionAssignment Function(string function) => function switch
    {
        "structure" => MaterialFunctionAssignment.Structure,
        "substrate" => MaterialFunctionAssignment.Substrate,
        "insulation" => MaterialFunctionAssignment.Insulation,
        "finish1" => MaterialFunctionAssignment.Finish1,
        "finish2" => MaterialFunctionAssignment.Finish2,
        _ => throw new ArgumentException($"Unsupported layer function {function}.")
    };

    private static string ColorHex(Material material)
    {
        using var c = material.Color;
        return $"#{c.Red:X2}{c.Green:X2}{c.Blue:X2}";
    }

    private ElementId ResolveMaterial(PlanMaterial spec)
    {
        if (resources.Materials.TryGetValue(spec.Id, out var known)) return known;
        Material material;
        if (spec.MaterialId > 0) material = Get<Material>(spec.MaterialId);
        else
        {
            var name = $"RevitMCP {spec.Id}";
            using var existing = new FilteredElementCollector(doc);
            material = existing.OfClass(typeof(Material)).Cast<Material>()
                .FirstOrDefault(m => m.Name.Equals(name, StringComparison.OrdinalIgnoreCase))!;
            if (material == null)
            {
                material = Get<Material>(Material.Create(doc, name).Value);
                var rgb = Convert.FromHexString(spec.Color![1..]);
                material.UseRenderAppearanceForShading = false;
                material.Color = new Color(rgb[0], rgb[1], rgb[2]);
            }
            else if (material.UseRenderAppearanceForShading || ColorHex(material) != spec.Color)
                throw Error(spec.Id, $"Material '{name}' already exists with different shading. Use another ID.");
        }
        return resources.Materials[spec.Id] = material.Id;
    }

    private void ApplyAssembly(HostObjAttributes copy, PlanAssembly spec)
    {
        if (spec.Layers.Any(l => l.Thickness < CompoundStructure.GetMinimumLayerThickness()))
            throw Error(spec.Id, "A layer is below the minimum Revit thickness.");
        var layers = spec.Layers.Select(l => new CompoundStructureLayer(l.Thickness, Function(l.Function),
            ResolveMaterial(l.Material))).ToList();
        // Keep the host's own end wrapping rules. Walls and slabs have incompatible defaults.
        using var structure = copy.GetCompoundStructure();
        structure.SetLayers(layers);
        var first = Array.FindIndex(spec.Layers, l => l.Function == "structure");
        var last = Array.FindLastIndex(spec.Layers, l => l.Function == "structure");
        structure.SetNumberOfShellLayers(ShellLayerType.Exterior, first);
        structure.SetNumberOfShellLayers(ShellLayerType.Interior, layers.Count - last - 1);
        structure.StructuralMaterialIndex = first;
        copy.SetCompoundStructure(structure);
    }

    // Read the actual native type once after Revit has regenerated all stories.
    private void VerifyAssemblies()
    {
        void Verify(long typeId, PlanAssembly? spec)
        {
            if (spec == null || resources.Assemblies.ContainsKey(typeId)) return;
            var type = Get<HostObjAttributes>(typeId);
            using var layers = type.GetCompoundStructure();
            if (layers == null || layers.LayerCount != spec.Layers.Length ||
                layers.GetFirstCoreLayerIndex() != Array.FindIndex(spec.Layers, l => l.Function == "structure") ||
                layers.GetLastCoreLayerIndex() != Array.FindLastIndex(spec.Layers, l => l.Function == "structure"))
                throw Error(spec.Id, "Revit changed the layer stack or its core boundaries.");
            var measured = spec.Layers.Select((layer, index) =>
            {
                var material = Get<Material>(layers.GetMaterialId(index).Value);
                string color = ColorHex(material);
                if (material.Id != resources.Materials[layer.Material.Id] ||
                    (layer.Material.Color != null && layer.Material.Color != color) ||
                    layers.GetLayerFunction(index) != Function(layer.Function))
                    throw Error(spec.Id, $"Material or function changed at layer {index}.");
                Close(spec.Id, $"layer {index}", layers.GetLayerWidth(index), layer.Thickness);
                return new { function = layer.Function, thickness_ft = layers.GetLayerWidth(index),
                    material = layer.Material.Id, material_id = material.Id.Value, name = material.Name, color };
            }).ToArray();
            resources.Assemblies.Add(typeId, new { id = spec.Id, type_id = typeId,
                thickness_ft = layers.GetWidth(), layers = measured });
        }
        foreach (var w in plan.Walls) Verify(w.TypeId, w.Assembly);
        foreach (var f in plan.Floors) Verify(f.TypeId, f.Assembly);
        foreach (var r in plan.Roofs) Verify(r.TypeId, r.Assembly);
    }
}
