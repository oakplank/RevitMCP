namespace RevitMCP;

internal static partial class BimCatalog
{
    private static IEnumerable<BimOperation> MaterialTools()
    {
        const string topic = "bim_materials";
        var list = Page();
        list["name_contains"] = Str();
        list["class_contains"] = Str();
        yield return Op(topic, "list_materials",
            "List project materials, shading and appearance asset IDs. Use get_element_materials to read painted surfaces and type layers.", list);

        foreach (bool create in new[] { true, false })
        {
            var fields = new Dictionary<string, object>
            {
                ["name"] = Str(), ["color"] = Str(7, 7), ["transparency"] = Int(0, 100),
                ["shininess"] = Int(0, 128), ["smoothness"] = Int(0, 100),
                ["use_render_appearance_for_shading"] = Flag
            };
            fields[create ? "source_material_id" : "material_id"] = Id;
            yield return Op(topic, create ? "create_material" : "update_material",
                (create ? "Create a material. Provide source_material_id to duplicate an existing material and retain its appearance asset. "
                    : "Edit the specified material everywhere it is used. ") +
                "A #RRGGBB color controls shaded views and switches off render-based shading. Does not edit appearance textures.",
                fields, [create ? "name" : "material_id"], BimAction.Preview);
        }

        yield return Op(topic, "set_layer_materials",
            "Set materials by zero-based layer index on a wall, floor, roof or ceiling type. Read get_element_materials first. Requires allow_type_edit=true. To scope the change, duplicate_element_type and assign it to selected instances first.",
            new()
            {
                ["type_id"] = Id, ["allow_type_edit"] = Flag,
                ["layers"] = Many(Obj(new() { ["index"] = Int(0, 255), ["material_id"] = Id }, "index", "material_id"), 100)
            }, ["type_id", "allow_type_edit", "layers"], BimAction.Preview, args =>
            {
                if (!args.GetProperty("allow_type_edit").GetBoolean()) throw new ArgumentException("This change affects all instances of the type.");
            });

        foreach (bool paint in new[] { true, false })
        {
            var fields = new Dictionary<string, object> { ["element_id"] = Id, ["stable_references"] = Many(Str(2048), 100) };
            if (paint)
            {
                fields["material_id"] = Id;
                fields["replace_existing"] = Flag;
            }
            yield return Op(topic, paint ? "paint_faces" : "remove_face_paint",
                (paint ? "Apply one material to specific faces. Set replace_existing to replace other paint. " : "Remove paint on specific faces. ") +
                "Use planar_face stable references from get_geometry_references for this wall, floor, ceiling or roof. The type and other faces stay unchanged.",
                fields, paint ? ["element_id", "stable_references", "material_id"] : ["element_id", "stable_references"], BimAction.Preview);
        }
    }
}
