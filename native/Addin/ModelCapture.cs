using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace RevitMCP.Addin;

internal static partial class ModelTools
{
    private static object Snapshot(UIApplication app, BimSession session, JsonElement args, CancellationToken token, bool targets)
    {
        var ui = app.ActiveUIDocument;
        var view = ResolveView(ui, args);
        var ids = targets ? RequiredTargets(ui, session, args, token, 500).Select(i => i.Value).ToArray() : Ids(args, "focus_ids");
        string mode = Text(args, "capture") ?? "active";
        int pixels = Number(args, "pixel_size", 1200);
        if (!targets && mode == "visible")
        {
            if (ids.Length != 0 || args.TryGetProperty("margin_ft", out _) || args.TryGetProperty("hide_annotations", out _))
                throw new ArgumentException("Use visible for the current zoom alone. For focus_ids, margin_ft or hide_annotations use active.");
            return CaptureWindow(ui, session, view, pixels);
        }
        if (ids.Length == 0 && mode == "active" && (args.TryGetProperty("margin_ft", out _) || Flag(args, "hide_annotations")))
            throw new ArgumentException("A full view prints with its current annotation settings. Use focus_ids to specify a margin or hide annotations.");
        if (mode == "3d" && (args.TryGetProperty("view_name", out _) || args.TryGetProperty("view_id", out _)))
            throw new ArgumentException("Use capture=active and view_id for an existing 3D view. capture=3d creates a temporary isometric.");
        if (view is ViewSheet sheet && ids.Length > 0 && mode != "3d")
        {
            if (mode != "active" || Flag(args, "isolate") || args.TryGetProperty("hide_annotations", out _))
                throw new ArgumentException("Sheet close-ups show printed content. Use capture=active and omit isolation and hide_annotations.");
            var area = SheetFocus.Create(sheet.Document, sheet.Id, ids,
                args.TryGetProperty("margin_ft", out var clearance) ? clearance.GetDouble() * PaperMm : 4, allowClipping: true);
            var bytes = area.Render(sheet, "detail", pixels, out var actual);
            session.LastFrame = PrintFrame(session, sheet, sheet, bytes, pixels, actual);
            return new { status = "success", view_id = sheet.Id.Value, focus_count = ids.Length, placement_ids = ids,
                frame_id = session.LastFrame?.Id, image_size_px = ImageSize(bytes),
                note = area.Clipped ? "A placement extends past the paper edge. Only its part on this sheet is shown." : null,
                captures = new[] { PngContent("detail", bytes) } };
        }
        bool annotation = mode != "3d" && ids.Any(id =>
            view.Document.GetElement(new ElementId(id)) is { ViewSpecific: true, Category.CategoryType: CategoryType.Annotation });
        if (annotation && (Flag(args, "hide_annotations") || Flag(args, "isolate")))
            throw new ArgumentException("To inspect annotations omit hide_annotations and isolate. Use the annotation's own view.");
        var omitted = new List<string>();
        bool hide = Flag(args, "hide_annotations", !annotation);
        bool detail = !hide && ids.Length > 0 && mode != "3d" && view is ViewPlan or ViewSection;
        BimSession.ImageFrame? frame = null;
        object? size = null;
        void Measure(View printed, byte[] png, PaperBox? region)
        {
            frame = PrintFrame(session, view, printed, png, pixels, region);
            size = ImageSize(png);
        }
        bool isolate = Flag(args, "isolate");
        var captures = Capture(app, mode, ids, pixels, view,
            args.TryGetProperty("margin_ft", out var pad) ? pad.GetDouble() : 2,
            isolate, hide, detail ? omitted : null, mode == "active" && !isolate ? Measure : null);
        session.LastFrame = frame;
        return new { status = "success", view_id = view.Id.Value, focus_count = ids.Length,
            frame_id = frame?.Id, image_size_px = size, omitted_categories = omitted,
            note = frame == null ? "Image for inspection only. Use a single, non-isolated graphical view for element mapping." : null, captures };
    }

    internal static object[] AnnotationCloseUp(UIApplication app, BimResult outcome, int pixels)
    {
        var ids = outcome.ResultIds?.Select(id => id.Value).ToArray() ?? [];
        if (ids.Length == 0) return [];
        if (outcome.ViewId == null || app.ActiveUIDocument.Document.GetElement(outcome.ViewId) is not View view ||
            view is not (ViewPlan or ViewSection))
            throw new ArgumentException("Use capture=target outside a plan, section or elevation.");
        var margin = Math.Max(2, view.Scale * (outcome.Arrange is { Length: > 0 } ? 38 : 24) / PaperMm);
        object[] Detail(long[] focus, int size) => Capture(app, "active", focus, size, view, margin,
            hideAnnotations: false, annotationDetail: []);
        if (outcome.Arrange is not { Length: > 1 } || ids.Length > 8) return Detail(ids, pixels);

        // A single image spanning the whole floor can make each mark unreadable.
        // Split at large empty intervals and share the same pixel budget.
        var boxes = ids.ToDictionary(id => id, id =>
        {
            var item = view.Document.GetElement(new ElementId(id));
            using var bounds = item.get_BoundingBox(view) ??
                throw new ArgumentException($"Cannot capture annotation {id}. Check its visibility.");
            return LabelBounds(view, bounds);
        });
        var areas = new List<long[]> { ids };
        while (areas.Count < 4)
        {
            var gap = 48d;
            int index = -1, split = 0;
            long[] ordered = [];
            for (int i = 0; i < areas.Count; i++)
                foreach (bool horizontal in new[] { true, false })
                {
                    double Start(long id) => horizontal ? boxes[id].Left : boxes[id].Bottom;
                    double End(long id) => horizontal ? boxes[id].Right : boxes[id].Top;
                    var sorted = areas[i].OrderBy(Start).ToArray();
                    double end = End(sorted[0]);
                    for (int j = 1; j < sorted.Length; j++)
                    {
                        double space = Start(sorted[j]) - end;
                        if (space > gap)
                        {
                            gap = space;
                            (index, split, ordered) = (i, j, sorted);
                        }
                        end = Math.Max(end, End(sorted[j]));
                    }
                }
            if (index < 0) break;
            areas[index] = ordered[..split];
            areas.Insert(index + 1, ordered[split..]);
        }
        if (areas.Count == 1) return Detail(ids, pixels);
        int side = Math.Max(256, (int)(pixels / Math.Sqrt(areas.Count)));
        return areas.Select((group, i) =>
        {
            var item = (ViewImage)Detail(group, side).Single();
            return (object)new ViewImage($"detail_{i + 1}", item.data)
                { view_id = item.view_id, focus_ids = group, omitted_categories = item.omitted_categories };
        }).ToArray();
    }

    internal static object[] Capture(UIApplication app, string capture, long[] focusIds, int pixelSize = 1200,
        View? target = null, double margin = 2, bool isolate = false, bool hideAnnotations = true,
        List<string>? annotationDetail = null, Action<View, byte[], PaperBox?>? measure = null)
    {
        if (capture == "none") return [];
        if (capture is not ("active" or "3d" or "both" or "review")) throw new ArgumentException("Invalid capture mode.");
        if (pixelSize is < 256 or > 2048 || focusIds.Length > 500)
            throw new ArgumentException("Use 256 to 2048 pixels and at most 500 focus IDs.");
        var ui = app.ActiveUIDocument ?? throw new InvalidOperationException("Open a Revit document.");
        var doc = ui.Document;
        var active = target ?? WorkingView.Require(ui);
        bool plan = capture != "3d" && focusIds.Length > 0 && active is ViewPlan or ViewSection or View3D;
        if (capture != "3d" && !isolate) CheckTemporaryVisibility(active);
        if (isolate && (focusIds.Length == 0 || (!plan && capture != "3d")))
            throw new ArgumentException("Isolation requires focus elements in a plan, section, elevation or 3D view.");
        object Render(View view, string label)
        {
            var png = ExportPng(doc, view, label, pixelSize);
            measure?.Invoke(view, png, null);
            return PngContent(label, png);
        }
        if (!plan && capture == "active") return [Render(active, "active")];
        var points = Bounds(doc, focusIds, plan ? active : null);
        var detailFrame = annotationDetail == null ? null : IncludeTagHosts(active, points, focusIds, margin);
        return TemporaryCapture(ui, () =>
        {
            var views = new List<(View View, string Label)>();
            new ScriptEdits().Apply(app, doc, "Prepare RevitMCP views", () =>
            {
                if (capture == "review") ReviewViews(doc, active, focusIds, points, views);
                else
                {
                    if (capture != "3d") views.Add((plan ? FocusCopy(doc, active, points, margin, hideAnnotations, annotationDetail) : active, "active"));
                    if (capture != "active") views.Add((Isometric(doc, points, margin: margin, hideAnnotations: hideAnnotations), "3d"));
                    if (isolate)
                    {
                        var ids = focusIds.Select(i => new ElementId(i)).ToArray();
                        foreach (var (view, _) in views)
                        {
                            if (view.Id == active.Id) throw new InvalidOperationException("Isolation needs a temporary view.");
                            view.IsolateElementsTemporary(ids);
                            view.ConvertTemporaryHideIsolateToPermanent();
                        }
                    }
                }
            }, CancellationToken.None);
            return views.Select(v =>
            {
                if (annotationDetail == null || v.Label != "active") return Render(v.View, v.Label);
                var png = RenderRegion(v.View, "detail", PrintedOutline(v.View, points[0]),
                    detailFrame ?? ViewCrop(v.View, DetailContextMm), pixelSize, out var region);
                measure?.Invoke(v.View, png, region);
                return new ViewImage("detail", png) { view_id = active.Id.Value, omitted_categories = annotationDetail };
            }).ToArray();
        });
    }

    private static T TemporaryCapture<T>(UIDocument ui, Func<T> render)
    {
        var doc = ui.Document;
        if (doc.IsReadOnly || doc.IsModifiable)
            throw new InvalidOperationException("Temporary captures need a writable document with no open transaction.");

        var selected = WorkingView.Selection(ui);
        // Export needs a regenerated view outside a transaction. Commit only
        // inside this group, then remove all capture views before returning.
        using var group = new EditGroup(doc, "RevitMCP temporary views");
        try
        {
            return render();
        }
        finally
        {
            group.RollBack();
            WorkingView.RestoreSelection(ui, selected);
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
                views.Add((FocusCopy(doc, floor, points), levels.Length == 1 && floor.Id == active.Id ? "active" : $"plan_{i + 1}"));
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

    // Element bounding boxes are model-aligned. All corners matter for a rotated plan or link.
    private static IEnumerable<XYZ> BoxPoints(BoundingBoxXYZ box)
    {
        foreach (double x in new[] { box.Min.X, box.Max.X })
        foreach (double y in new[] { box.Min.Y, box.Max.Y })
        foreach (double z in new[] { box.Min.Z, box.Max.Z })
            yield return new XYZ(x, y, z);
    }

    private static List<XYZ> Bounds(Document doc, long[] ids, View? view)
    {
        var points = new List<XYZ>();
        foreach (long id in ids.Distinct())
        {
            var element = doc.GetElement(new ElementId(id)) ?? throw new ArgumentException($"Missing focus element {id}.");
            if (view != null && element.ViewSpecific && element.OwnerViewId != view.Id && element.OwnerViewId != view.GetPrimaryViewId())
                throw new ArgumentException($"Focus element {id} belongs to view {element.OwnerViewId.Value}. Use that view_id.");
            using var box = element.get_BoundingBox(element.ViewSpecific ? view : null);
            if (box == null && view != null && element.ViewSpecific)
                throw new ArgumentException($"No visible bounds for {id} in view {view.Id.Value}. Check visibility and crop.");
            if (box == null) continue;
            points.AddRange(BoxPoints(box));
        }
        if (ids.Length > 0 && points.Count == 0)
            throw new ArgumentException("No focus element has model bounds. Supply visible model elements.");
        return points;
    }

    // Keep the references behind short dimensions visible in Revit. Trim the
    // extra model context from the raster, not the elements before export.
    private const double DetailContextMm = 24;

    // Revit drops a tag when the model crop excludes its host, even if its
    // head is inside the annotation crop. Grow only the temporary model view.
    // Keep the requested image and its pixel transform on the original frame.
    private static PaperBox? IncludeTagHosts(View view, List<XYZ> points, IEnumerable<long> ids, double margin)
    {
        var doc = view.Document;
        var right = view.RightDirection;
        var up = view.UpDirection;
        double scale = PaperMm / view.Scale;
        double X(XYZ p) => p.DotProduct(right) * scale;
        double Y(XYZ p) => p.DotProduct(up) * scale;
        double pad = margin * scale;
        var frame = new PaperBox(points.Min(X) - pad, points.Min(Y) - pad, points.Max(X) + pad, points.Max(Y) + pad);
        int before = points.Count;
        void Include(Element? host, Transform? transform = null)
        {
            if (host == null || host is RevitLinkInstance || host.ViewSpecific) return;
            var p = TagAnchor(host, view);
            if (transform != null) p = transform.OfPoint(p);
            var x = X(p);
            var y = Y(p);
            if (x < frame.Left - DetailContextMm || x > frame.Right + DetailContextMm ||
                y < frame.Bottom - DetailContextMm || y > frame.Top + DetailContextMm)
                points.Add(p);
        }

        foreach (long id in ids)
        {
            var tag = doc.GetElement(new ElementId(id));
            if (tag is not (IndependentTag or SpatialElementTag)) continue;
            foreach (var host in TagTargets(tag)) Include(doc.GetElement(new ElementId(host)));
            foreach (var linked in LinkedTagTargets(tag))
            {
                if (doc.GetElement(new ElementId(linked.link_instance_id)) is not RevitLinkInstance link) continue;
                using var transform = link.GetTransform();
                Include(link.GetLinkDocument()?.GetElement(new ElementId(linked.linked_element_id)), transform);
            }
        }
        return points.Count == before ? null : frame;
    }

    private static PaperBox ViewCrop(View view, double inset = 0)
    {
        using var crop = view.CropBox;
        var corners = BoxPoints(crop).Select(crop.Transform.OfPoint).ToArray();
        var right = view.RightDirection;
        var up = view.UpDirection;
        double scale = PaperMm / view.Scale;
        double X(XYZ p) => p.DotProduct(right) * scale;
        double Y(XYZ p) => p.DotProduct(up) * scale;
        return new(corners.Min(X) + inset, corners.Min(Y) + inset, corners.Max(X) - inset, corners.Max(Y) - inset);
    }

    // Place the printed outline and the requested crop in the same view axes.
    // Project a nearby anchor to avoid large errors far from the internal origin.
    private static PaperBox PrintedOutline(View copy, XYZ anchor)
    {
        using var transform = copy.GetModelToProjectionTransforms().Single().GetModelToProjectionTransform();
        using var outline = copy.Outline;
        var right = copy.RightDirection;
        var up = copy.UpDirection;
        if (!transform.OfVector(right * copy.Scale).IsAlmostEqualTo(XYZ.BasisX) ||
            !transform.OfVector(up * copy.Scale).IsAlmostEqualTo(XYZ.BasisY))
            throw new InvalidOperationException("Cannot align this detail. Inspect the full view.");
        var uv = transform.OfPoint(anchor);
        double x = (anchor.DotProduct(right) / copy.Scale - uv.X) * PaperMm;
        double y = (anchor.DotProduct(up) / copy.Scale - uv.Y) * PaperMm;
        return new(x + outline.Min.U * PaperMm, y + outline.Min.V * PaperMm,
            x + outline.Max.U * PaperMm, y + outline.Max.V * PaperMm);
    }

    // A perspective crop is measured at the near plane. Using camera-space
    // X and Y directly would put distant objects far outside that rectangle.
    private static XYZ AtNearPlane(XYZ p, double z)
    {
        if (!(p.Z <= z && z < 0))
            throw new ArgumentException("Focus crosses the camera's near plane. Move the camera back or use capture=3d.");
        double k = z / p.Z;
        return new(p.X * k, p.Y * k, p.Z);
    }

    private static void FitCrop(View view, BoundingBoxXYZ crop, IEnumerable<XYZ> points, double margin, View? clipTo = null)
    {
        using var inverse = crop.Transform.Inverse;
        var local = points.Select(inverse.OfPoint).ToArray();
        if (view is View3D { IsPerspective: true })
        {
            double z = crop.Max.Z;
            for (int i = 0; i < local.Length; ++i) local[i] = AtNearPlane(local[i], z);
            margin *= z / local.Max(p => p.Z);
        }
        var min = new XYZ(local.Min(p => p.X) - margin, local.Min(p => p.Y) - margin, crop.Min.Z);
        var max = new XYZ(local.Max(p => p.X) + margin, local.Max(p => p.Y) + margin, crop.Max.Z);
        // A visibility check must not expose a line beyond the printed
        // crop. A duplicate can have a different origin from its source.
        if (clipTo is { CropBoxActive: true })
        {
            using var source = clipTo.CropBox;
            using var transform = source.Transform;
            var bounds = BoxPoints(source).Select(transform.OfPoint).Select(inverse.OfPoint).ToArray();
            min = new XYZ(Math.Max(min.X, bounds.Min(p => p.X)), Math.Max(min.Y, bounds.Min(p => p.Y)), min.Z);
            max = new XYZ(Math.Min(max.X, bounds.Max(p => p.X)), Math.Min(max.Y, bounds.Max(p => p.Y)), max.Z);
            if (max.X - min.X <= .001 || max.Y - min.Y <= .001)
                throw new ArgumentException("Too little of the target falls inside the view crop to test the drawing.");
        }
        double tolerance = view is View3D { IsPerspective: true } ? 1e-9 : .001;
        if (max.X - min.X <= tolerance || max.Y - min.Y <= tolerance)
            throw new ArgumentException("Crop projects to a line or point. Increase the margin.");
        crop.Min = min;
        crop.Max = max;
        view.CropBox = crop;
    }

    // A close-up must stay inside the source view's cutaway. Work in the
    // original section box axes so a rotated box keeps the same cut planes.
    private static BoundingBoxXYZ FocusSection(View3D source, List<XYZ> points, double margin)
    {
        bool clipped = source.IsSectionBoxActive;
        using var original = clipped ? source.GetSectionBox() : null;
        using var axes = original?.Transform ?? Transform.Identity;
        using var inverse = axes.Inverse;
        var local = points.Select(inverse.OfPoint).ToArray();
        var lo = original?.Min;
        var hi = original?.Max;
        double Min(int i) => Math.Max(lo?[i] ?? double.NegativeInfinity, local.Min(v => v[i]) - margin);
        double Max(int i) => Math.Min(hi?[i] ?? double.PositiveInfinity, local.Max(v => v[i]) + margin);
        var min = new XYZ(Min(0), Min(1), Min(2));
        var max = new XYZ(Max(0), Max(1), Max(2));
        if (min.X >= max.X || min.Y >= max.Y || min.Z >= max.Z)
            throw new ArgumentException("The focus area is outside the section box or has no volume. Choose a visible element or increase margin_ft.");
        return new BoundingBoxXYZ { Transform = axes, Min = min, Max = max };
    }

    // Native exports and duplicated views can ignore temporary hiding.
    // Do not send an image of geometry the caller expects to be hidden.
    private static void CheckTemporaryVisibility(View source)
    {
        if (source.CanUseTemporaryVisibilityModes() && source.IsTemporaryHideIsolateActive())
            throw new ArgumentException("Revit image export can show temporarily hidden elements. Use export_element_snapshot with element_ids and isolate=true, or finish temporary isolation in the view first.");
    }

    private static View FocusCopy(Document doc, View active, List<XYZ> points, double margin = 2,
        bool hideAnnotations = true, List<string>? annotationDetail = null, bool checkDrawing = false)
    {
        var option = (!hideAnnotations || checkDrawing) && active.CanViewBeDuplicated(ViewDuplicateOption.WithDetailing)
            ? ViewDuplicateOption.WithDetailing : ViewDuplicateOption.Duplicate;
        if (!active.CanViewBeDuplicated(option))
            throw new InvalidOperationException("This view cannot be duplicated for cropping. Capture without focus IDs.");
        if (checkDrawing && option != ViewDuplicateOption.WithDetailing)
            throw new ArgumentException("Cannot copy this view with detailing. Inspect the original drawing instead.");
        if (annotationDetail != null && option != ViewDuplicateOption.WithDetailing)
            throw new ArgumentException("This view cannot copy annotations. Capture the full view without focus IDs.");
        var copy = (View)doc.GetElement(active.Duplicate(option));
        copy.ViewTemplateId = ElementId.InvalidElementId;
        var scope = copy.get_Parameter(BuiltInParameter.VIEWER_VOLUME_OF_INTEREST_CROP);
        if (scope is { IsReadOnly: false } && scope.AsElementId() != ElementId.InvalidElementId)
            scope.Set(ElementId.InvalidElementId);
        copy.CropBoxActive = true;
        if (copy is View3D space)
        {
            using var section = FocusSection((View3D)active, points, margin);
            space.SetSectionBox(section);
            space.IsSectionBoxActive = true;
            var category = new ElementId(BuiltInCategory.OST_SectionBox);
            if (space.CanCategoryBeHidden(category)) space.SetCategoryHidden(category, true);
        }
        else
        {
            using var shape = copy.GetCropRegionShapeManager();
            if (shape.ShapeSet) shape.RemoveCropRegionShape();
            if (shape.NumberOfSplitRegions > 1) shape.RemoveSplit();
        }
        doc.Regenerate();
        using var crop = copy.CropBox;
        if (annotationDetail != null) margin += DetailContextMm * copy.Scale / PaperMm;
        FitCrop(copy, crop, points, margin, checkDrawing ? active : null);
        copy.CropBoxVisible = false;
        copy.AreAnnotationCategoriesHidden = hideAnnotations;
        if (!hideAnnotations && copy is ViewPlan or ViewSection && copy.get_Parameter(BuiltInParameter.VIEWER_ANNOTATION_CROP_ACTIVE) is { IsReadOnly: false })
            // Revit discards an entire annotation if even one endpoint falls outside
            // the annotation crop. Keep long dimensions, then clip the exported image.
            AnnotationCrop(copy, true, annotationDetail == null ? 6 : 150 - DetailContextMm);
        return copy;
    }

    private static View3D Isometric(Document doc, List<XYZ> points, double? cutAt = null, double? bottom = null,
        double margin = 2, bool hideAnnotations = true)
    {
        using var types = new FilteredElementCollector(doc);
        var type = types.OfClass(typeof(ViewFamilyType)).Cast<ViewFamilyType>()
            .FirstOrDefault(t => t.ViewFamily == ViewFamily.ThreeDimensional)
            ?? throw new InvalidOperationException("The document has no 3D view type.");
        var view = View3D.CreateIsometric(doc, type.Id);
        view.ViewTemplateId = ElementId.InvalidElementId;
        view.DisplayStyle = DisplayStyle.ShadingWithEdges;
        view.DetailLevel = ViewDetailLevel.Fine;
        view.AreAnnotationCategoriesHidden = hideAnnotations;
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
                Min = new XYZ(points.Min(p => p.X) - margin, points.Min(p => p.Y) - margin, bottom ?? (points.Min(p => p.Z) - margin)),
                Max = new XYZ(points.Max(p => p.X) + margin, points.Max(p => p.Y) + margin, cutAt ?? (points.Max(p => p.Z) + margin))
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

    private static object Export(Document doc, View view, string label, int pixels) =>
        PngContent(label, ExportPng(doc, view, label, pixels));

    private static byte[] ExportPng(Document doc, View view, string label, int pixels, bool visible = false, bool vertical = false)
    {
        CheckTemporaryVisibility(view);
        if (!view.CanBePrinted) throw new InvalidOperationException($"View '{view.Name}' cannot be exported. Use a printable view.");
        var folder = Directory.CreateTempSubdirectory("RevitMCP-");
        try
        {
            using var options = new ImageExportOptions
            {
                ExportRange = visible ? ExportRange.VisibleRegionOfCurrentView : ExportRange.SetOfViews,
                FilePath = Path.Combine(folder.FullName, label),
                HLRandWFViewsFileType = ImageFileType.PNG,
                ShadowViewsFileType = ImageFileType.PNG,
                ZoomType = ZoomFitType.FitToPage,
                FitDirection = vertical ? FitDirectionType.Vertical : FitDirectionType.Horizontal,
                PixelSize = pixels,
                ImageResolution = ImageResolution.DPI_150
            };
            if (!visible) options.SetViewsAndSheets([view.Id]);
            // A selected object can become translucent even in a different
            // printed view. Only a capture of the current window should show
            // that overlay. Retain subelement and linked references too.
            using var ui = visible ? null : new UIDocument(doc);
            var selection = ui?.Selection;
            var selected = selection?.GetReferences();
            if (selected is { Count: > 0 })
            {
                try
                {
                    selection!.SetReferences([]);
                    doc.ExportImage(options);
                }
                finally { selection!.SetReferences(selected); }
            }
            else doc.ExportImage(options);
            var images = folder.GetFiles("*.png");
            if (images.Length != 1 || images[0].Length == 0)
                throw new IOException($"Expected one nonempty PNG for '{view.Name}'.");
            if (images[0].Length > 8 * 1024 * 1024)
                throw new IOException("PNG exceeds 8 MiB. Reduce pixel_size or supply focus IDs.");
            return File.ReadAllBytes(images[0].FullName);
        }
        finally
        {
            foreach (var file in folder.GetFiles()) file.Delete();
            folder.Delete();
        }
    }
}
