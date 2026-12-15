using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace RevitMCP.Addin;

internal static partial class ModelTools
{
    internal static object[] Capture(UIApplication app, string capture, long[] focusIds, int pixelSize = 1200)
    {
        if (capture == "none") return [];
        if (capture is not ("active" or "3d" or "both" or "review")) throw new ArgumentException("Invalid capture mode.");
        if (pixelSize is < 256 or > 2048 || focusIds.Length > 500)
            throw new ArgumentException("Use 256 to 2048 pixels and at most 500 focus IDs.");
        var ui = app.ActiveUIDocument ?? throw new InvalidOperationException("Open a Revit document.");
        var doc = ui.Document;
        var active = WorkingView.Require(ui);
        bool plan = capture != "3d" && focusIds.Length > 0 && active is ViewPlan;
        if (!plan && capture == "active") return [Export(doc, active, "active", pixelSize)];
        if (doc.IsReadOnly || doc.IsModifiable)
            throw new InvalidOperationException("Temporary captures need a writable document with no open transaction.");

        var points = Bounds(doc, focusIds);
        // Export needs a regenerated view outside a transaction. Commit only
        // inside this group, then remove all capture views before returning.
        using var group = new TransactionGroup(doc, "RevitMCP temporary views");
        if (group.Start() != TransactionStatus.Started)
            throw new InvalidOperationException("Could not start the temporary capture group.");
        try
        {
            var views = new List<(View View, string Label)>();
            using (var tx = new Transaction(doc, "Prepare RevitMCP views"))
            {
                if (tx.Start() != TransactionStatus.Started)
                    throw new InvalidOperationException("Could not start the capture transaction.");
                if (capture == "review") ReviewViews(doc, active, focusIds, points, views);
                else
                {
                    if (capture != "3d") views.Add((plan ? PlanCopy(doc, active, points) : active, "active"));
                    if (capture != "active") views.Add((Isometric(doc, points), "3d"));
                }
                if (tx.Commit() != TransactionStatus.Committed)
                    throw new InvalidOperationException("Revit could not prepare the capture views.");
            }
            return views.Select(v => Export(doc, v.View, v.Label, pixelSize)).ToArray();
        }
        finally
        {
            if (group.RollBack() != TransactionStatus.RolledBack)
                throw new InvalidOperationException("Temporary capture rollback failed. Inspect the project before continuing.");
        }
    }

    private static void ReviewViews(Document doc, View active, long[] focus, List<XYZ> points,
        List<(View View, string Label)> views)
    {
        var levels = focus.Select(id => doc.GetElement(new ElementId(id))).OfType<Wall>()
            .GroupBy(w => w.LevelId).Select(g => (Level: (Level)doc.GetElement(g.Key), Wall: g.First()))
            .OrderBy(g => g.Level.ProjectElevation).ToArray();
        if (levels.Length == 0) throw new ArgumentException("Review needs a wall. Use 3d for a model without walls.");
        using var collector = new FilteredElementCollector(doc);
        var plans = collector.OfClass(typeof(ViewPlan)).Cast<ViewPlan>()
            .Where(v => !v.IsTemplate && v.ViewType == ViewType.FloorPlan)
            .OrderByDescending(v => v.Id == active.Id).ThenBy(v => v.Id.Value).ToArray();
        for (int i = 0; i < levels.Length; i++)
        {
            var floor = plans.FirstOrDefault(v => v.GenLevel?.Id == levels[i].Level.Id);
            if (floor != null)
                views.Add((PlanCopy(doc, floor, points), levels.Length == 1 && floor.Id == active.Id ? "active" : $"plan_{i + 1}"));
            else if (levels.Length == 1) views.Add((active, "active"));
            else throw new InvalidOperationException($"Missing floor plan for {levels[i].Level.Name}.");
        }
        views.Add((Isometric(doc, points), "3d"));
        for (int i = 0; i < levels.Length; i++)
        {
            using var bounds = levels[i].Wall.get_BoundingBox(null);
            double cut = bounds.Min.Z + Math.Min(4, (bounds.Max.Z - bounds.Min.Z) / 2);
            // Keep the flight below the opening visible in the upper cutaway.
            double bottom = levels[Math.Max(0, i - 1)].Level.ProjectElevation - .1;
            views.Add((Isometric(doc, points, cut, bottom),
                levels.Length == 1 ? "cutaway" : $"cutaway_{i + 1}"));
        }
    }

    private static List<XYZ> Bounds(Document doc, long[] ids)
    {
        var points = new List<XYZ>();
        foreach (long id in ids.Distinct())
        {
            var element = doc.GetElement(new ElementId(id)) ?? throw new ArgumentException($"Missing focus element {id}.");
            using var box = element.get_BoundingBox(null);
            if (box == null) continue;
            // Element bounding boxes are model-aligned. All corners matter for a rotated plan.
            foreach (double x in new[] { box.Min.X, box.Max.X })
            foreach (double y in new[] { box.Min.Y, box.Max.Y })
            foreach (double z in new[] { box.Min.Z, box.Max.Z })
                points.Add(new XYZ(x, y, z));
        }
        if (ids.Length > 0 && points.Count == 0)
            throw new ArgumentException("No focus element has model bounds. Supply visible model elements.");
        return points;
    }

    private static View PlanCopy(Document doc, View active, List<XYZ> points)
    {
        if (!active.CanViewBeDuplicated(ViewDuplicateOption.Duplicate))
            throw new InvalidOperationException("This plan cannot be duplicated for cropping. Capture without focus IDs.");
        var copy = (View)doc.GetElement(active.Duplicate(ViewDuplicateOption.Duplicate));
        copy.ViewTemplateId = ElementId.InvalidElementId;
        var scope = copy.get_Parameter(BuiltInParameter.VIEWER_VOLUME_OF_INTEREST_CROP);
        if (scope is { IsReadOnly: false } && scope.AsElementId() != ElementId.InvalidElementId)
            scope.Set(ElementId.InvalidElementId);
        copy.CropBoxActive = true;
        using var shape = copy.GetCropRegionShapeManager();
        if (shape.ShapeSet) shape.RemoveCropRegionShape();
        if (shape.NumberOfSplitRegions > 1) shape.RemoveSplit();
        doc.Regenerate();
        using var crop = copy.CropBox;
        var local = points.Select(crop.Transform.Inverse.OfPoint).ToArray();
        crop.Min = new XYZ(local.Min(p => p.X) - 2, local.Min(p => p.Y) - 2, crop.Min.Z);
        crop.Max = new XYZ(local.Max(p => p.X) + 2, local.Max(p => p.Y) + 2, crop.Max.Z);
        copy.CropBox = crop;
        copy.CropBoxVisible = false;
        copy.AreAnnotationCategoriesHidden = true;
        return copy;
    }

    private static View3D Isometric(Document doc, List<XYZ> points, double? cutAt = null, double? bottom = null)
    {
        using var types = new FilteredElementCollector(doc);
        var type = types.OfClass(typeof(ViewFamilyType)).Cast<ViewFamilyType>()
            .FirstOrDefault(t => t.ViewFamily == ViewFamily.ThreeDimensional)
            ?? throw new InvalidOperationException("The document has no 3D view type.");
        var view = View3D.CreateIsometric(doc, type.Id);
        view.ViewTemplateId = ElementId.InvalidElementId;
        view.DisplayStyle = DisplayStyle.ShadingWithEdges;
        view.DetailLevel = ViewDetailLevel.Fine;
        view.AreAnnotationCategoriesHidden = true;
        if (cutAt.HasValue)
        {
            // Look over the cut walls so the drawings can be checked against
            // visible fixtures. Do not hide or change the actual roof.
            var forward = new XYZ(-1, 2, -5).Normalize();
            var up = new XYZ(2, 1, 0).Normalize().CrossProduct(forward);
            using var camera = new ViewOrientation3D(view.GetOrientation().EyePosition, up, forward);
            view.SetOrientation(camera);
        }
        if (points.Count > 0)
        {
            using var box = new BoundingBoxXYZ
            {
                Min = new XYZ(points.Min(p => p.X) - 2, points.Min(p => p.Y) - 2, bottom ?? (points.Min(p => p.Z) - 2)),
                Max = new XYZ(points.Max(p => p.X) + 2, points.Max(p => p.Y) + 2, cutAt ?? (points.Max(p => p.Z) + 2))
            };
            view.SetSectionBox(box);
            view.IsSectionBoxActive = true;
            var category = new ElementId(BuiltInCategory.OST_SectionBox);
            if (view.CanCategoryBeHidden(category)) view.SetCategoryHidden(category, true);
            // Fit a small margin in camera coordinates. A hidden section box alone
            // makes Revit crop the exported PNG exactly at the outermost edges.
            view.CropBoxActive = true;
            view.CropBoxVisible = false;
            doc.Regenerate();
            using var crop = view.CropBox;
            var inverse = crop.Transform.Inverse;
            var local = points.Select(p => inverse.OfPoint(
                new XYZ(p.X, p.Y, Math.Clamp(p.Z, box.Min.Z, box.Max.Z)))).ToArray();
            double left = local.Min(p => p.X), right = local.Max(p => p.X);
            double low = local.Min(p => p.Y), high = local.Max(p => p.Y);
            double pad = Math.Max(right - left, high - low) * .055;
            crop.Min = new XYZ(left - pad, low - pad, crop.Min.Z);
            crop.Max = new XYZ(right + pad, high + pad, crop.Max.Z);
            view.CropBox = crop;
        }
        return view;
    }

    private static object Export(Document doc, View view, string label, int pixels)
    {
        if (!view.CanBePrinted) throw new InvalidOperationException($"View '{view.Name}' cannot be exported. Use a printable view.");
        var folder = Directory.CreateTempSubdirectory("RevitMCP-");
        try
        {
            using var options = new ImageExportOptions
            {
                ExportRange = ExportRange.SetOfViews,
                FilePath = Path.Combine(folder.FullName, label),
                HLRandWFViewsFileType = ImageFileType.PNG,
                ShadowViewsFileType = ImageFileType.PNG,
                ZoomType = ZoomFitType.FitToPage,
                FitDirection = FitDirectionType.Horizontal,
                PixelSize = pixels,
                ImageResolution = ImageResolution.DPI_150
            };
            options.SetViewsAndSheets([view.Id]);
            doc.ExportImage(options);
            var images = folder.GetFiles("*.png");
            if (images.Length != 1 || images[0].Length == 0)
                throw new IOException($"Expected one nonempty PNG for '{view.Name}'.");
            if (images[0].Length > 8 * 1024 * 1024)
                throw new IOException("PNG exceeds 8 MiB. Reduce pixel_size or supply focus IDs.");
            var bytes = File.ReadAllBytes(images[0].FullName);
            return new { view = label, mime_type = "image/png", data = Convert.ToBase64String(bytes) };
        }
        finally
        {
            foreach (var file in folder.GetFiles()) file.Delete();
            folder.Delete();
        }
    }
}
