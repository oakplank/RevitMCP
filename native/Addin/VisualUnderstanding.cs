using System.Buffers.Binary;
using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace RevitMCP.Addin;

internal sealed partial class BimSession
{
    // One image reference per connection. Keep only coordinates, never pixels or API objects.
    internal readonly record struct Bounds(double Left, double Bottom, double Right, double Top);
    internal readonly record struct SectionAxis(double X, double Y, double Z, double Min, double Max)
    {
        internal double Project(XYZ p) => X * p.X + Y * p.Y + Z * p.Z;

        internal bool Overlaps(XYZ lo, XYZ hi)
        {
            double a = X * (X < 0 ? hi.X : lo.X) + Y * (Y < 0 ? hi.Y : lo.Y) + Z * (Z < 0 ? hi.Z : lo.Z);
            double b = X * (X < 0 ? lo.X : hi.X) + Y * (Y < 0 ? lo.Y : hi.Y) + Z * (Z < 0 ? lo.Z : hi.Z);
            return a <= Max && b >= Min;
        }
    }
    internal sealed record ImageFrame(string Id, long ViewId, long Revision, Bounds Area, int Width, int Height,
        int RequestedSize, string Source, bool HideAnnotations, double[]? Camera, SectionAxis[]? Section);
    internal ImageFrame? LastFrame { get; set; }
}

internal static partial class ModelTools
{
    private static BimSession.Bounds ReadWindow(UIDocument ui, View view)
    {
        if (WorkingView.Require(ui).Id != view.Id)
            throw new ArgumentException("Use capture=visible in the active view. Use capture=active with view_id to inspect a different view.");
        using var canvas = ui.GetOpenUIViews().FirstOrDefault(w => w.ViewId == view.Id)
            ?? throw new ArgumentException("Open the view in Revit before using capture=visible.");
        var points = canvas.GetZoomCorners();
        if (points.Count != 2) throw new InvalidOperationException("Revit did not return the zoom corners.");
        // Use the same axes as TryLocalBounds. Sheet placements use paper millimetres.
        using var crop = ViewCropBoxForInspection(view);
        using var inverse = (crop?.Transform ?? Transform.Identity).Inverse;
        XYZ Local(XYZ p) => view is ViewSheet ? p * PaperMm : inverse.OfPoint(p);
        var a = Local(points[0]);
        var b = Local(points[1]);
        return new(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Max(a.X, b.X), Math.Max(a.Y, b.Y));
    }

    private static BimSession.ImageFrame? ImageFrame(BimSession session, View view, BimSession.Bounds area,
        byte[] png, int pixels, string source, bool hideAnnotations = false, BimSession.SectionAxis[]? section = null)
    {
        int width = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16, 4));
        int height = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20, 4));
        double dx = area.Right - area.Left, dy = area.Top - area.Bottom;
        if (view is not (ViewPlan or ViewSection or ViewSheet or ViewDrafting or View3D)
            || source == "visible" && view is View3D { IsPerspective: true }
            || !(dx > 0 && dy > 0) || Math.Abs(width * dy - height * dx) > Math.Max(2 * Math.Max(dx, dy), height * dx * .002))
            return null;
        using var crop = view is View3D ? view.CropBox : null;
        return new(Guid.NewGuid().ToString("N"), view.Id.Value, session.Revision(), area, width, height,
            pixels, source, hideAnnotations, crop == null ? null : CameraBasis(crop), section);
    }

    // Convert the printed rectangle back to the source view. A temporary copy can
    // have a different origin. Its ID and crop must never escape the rollback.
    private static BimSession.ImageFrame? PrintFrame(BimSession session, View view, View printed, byte[] png,
        int pixels, PaperBox? region = null)
    {
        if (view is ViewSheet sheet)
        {
            var page = region ?? SheetImageBounds(sheet);
            return ImageFrame(session, sheet, new(page.Left, page.Bottom, page.Right, page.Top), png,
                pixels, region == null ? "paper" : "detail");
        }
        if (view is not (ViewPlan or ViewSection or ViewDrafting or View3D)) return null;
        try
        {
            if (view is ViewDrafting drafting && printed.Id == view.Id && region == null)
            {
                var drawing = DraftingBounds(drafting);
                return drawing == null ? null : ImageFrame(session, view, drawing.Value, png, pixels,
                    "printed", printed.AreAnnotationCategoriesHidden);
            }
            using var crop = view.CropBox;
            if (crop == null) return null;
            if (view is View3D { IsPerspective: true })
            {
                using var camera = printed.CropBox;
                if (!printed.CropBoxActive || camera == null || camera.Max.Z >= 0 ||
                    camera.Max.Z != crop.Max.Z || !camera.Transform.AlmostEqual(crop.Transform)) return null;
                return ImageFrame(session, view, new(camera.Min.X, camera.Min.Y, camera.Max.X, camera.Max.Y), png,
                    pixels, printed.Id == view.Id ? "printed" : "detail", printed.AreAnnotationCategoriesHidden, FrameSection(printed));
            }
            if (printed.Scale <= 0) return null;
            using var axes = crop.Transform;
            if (!axes.BasisX.IsAlmostEqualTo(printed.RightDirection) || !axes.BasisY.IsAlmostEqualTo(printed.UpDirection)) return null;
            if (region == null && printed.Id == view.Id && view is ViewPlan or ViewSection)
            {
                using var manager = view.GetCropRegionShapeManager();
                if (manager.NumberOfSplitRegions > 1)
                {
                    using var outline = view.Outline;
                    return ImageFrame(session, view, new(outline.Min.U * view.Scale, outline.Min.V * view.Scale,
                        outline.Max.U * view.Scale, outline.Max.V * view.Scale), png, pixels, "split", printed.AreAnnotationCategoriesHidden);
                }
            }
            var paper = region ?? PrintedOutline(printed, axes.Origin);
            double scale = printed.Scale / PaperMm;
            double x = axes.Origin.DotProduct(axes.BasisX), y = axes.Origin.DotProduct(axes.BasisY);
            return ImageFrame(session, view, new(paper.Left * scale - x, paper.Bottom * scale - y,
                paper.Right * scale - x, paper.Top * scale - y), png, pixels,
                printed.Id == view.Id ? "printed" : "detail", printed.AreAnnotationCategoriesHidden, FrameSection(printed));
        }
        catch (Exception e) when (e is InvalidOperationException or Autodesk.Revit.Exceptions.ApplicationException)
        {
            // Some views have no model-to-image transform.
            return null;
        }
    }

    private static object CaptureWindow(UIDocument ui, BimSession session, View view, int pixels)
    {
        var area = ReadWindow(ui, view);
        var png = ExportPng(ui.Document, view, "visible", pixels, visible: true,
            vertical: area.Top - area.Bottom > area.Right - area.Left);
        if (area != ReadWindow(ui, view))
            throw new InvalidOperationException("The visible region changed during export. Capture it again.");
        using var shape = view is ViewPlan or ViewSection ? view.GetCropRegionShapeManager() : null;
        session.LastFrame = shape?.NumberOfSplitRegions > 1 ? null :
            ImageFrame(session, view, area, png, pixels, "visible", view.AreAnnotationCategoriesHidden, FrameSection(view));
        int selected = ui.Selection.GetReferences().Count;
        return new
        {
            status = "success", view_id = view.Id.Value, image_size_px = ImageSize(png),
            frame_id = session.LastFrame?.Id,
            selection_count = selected,
            note = session.LastFrame == null ? "Cannot map this projection to elements. Use the image for inspection only." :
                selected > 0 ? "The visible image can include selection highlights. Check selected in diagnose_element_graphics before changing an override." : null,
            captures = new[] { PngContent("visible", png) }
        };
    }

    private static object ImageSize(byte[] png) => new
    {
        width = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16, 4)),
        height = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20, 4))
    };

    private static readonly HashSet<BuiltInCategory> NonSolidCategories =
    [
        BuiltInCategory.OST_Grids, BuiltInCategory.OST_Levels, BuiltInCategory.OST_CLines,
        BuiltInCategory.OST_ReferenceLines, BuiltInCategory.OST_Constraints,
        BuiltInCategory.OST_SectionBox, BuiltInCategory.OST_Viewers, BuiltInCategory.OST_Cameras,
        BuiltInCategory.OST_Rooms, BuiltInCategory.OST_Areas, BuiltInCategory.OST_VolumeOfInterest
    ];

    // Revit returns separate centre lines and whole systems in model categories.
    // Their bounds can enclose every pipe in a view without hiding any of them.
    private static bool DiagramElement(Element e) =>
        e is SpatialElement or MEPSystem or Autodesk.Revit.DB.Mechanical.Zone or Group or AssemblyInstance ||
        e.Category?.BuiltInCategory is BuiltInCategory.OST_MEPSystemZone or BuiltInCategory.OST_CenterLines
            or BuiltInCategory.OST_PipeCurvesCenterLine or BuiltInCategory.OST_PipeFittingCenterLine
            or BuiltInCategory.OST_DuctCurvesCenterLine or BuiltInCategory.OST_DuctFittingCenterLine
            or BuiltInCategory.OST_FlexDuctCurvesCenterLine or BuiltInCategory.OST_FlexPipeCurvesCenterLine
            or BuiltInCategory.OST_ConduitCenterLine or BuiltInCategory.OST_ConduitFittingCenterLine
            or BuiltInCategory.OST_CableTrayCenterLine or BuiltInCategory.OST_CableTrayFittingCenterLine
            or BuiltInCategory.OST_FabricationContainmentCenterLine or BuiltInCategory.OST_FabricationDuctworkCenterLine
            or BuiltInCategory.OST_FabricationPipeworkCenterLine;

    private static double RoundVisual(double value) => Math.Round(value, 5, MidpointRounding.AwayFromZero);

    private static NormBox? ReadNormRegion(JsonElement args)
    {
        if (!args.TryGetProperty("region_norm", out var region)) return null;
        var values = region.EnumerateArray().Select(item => item.GetDouble()).ToArray();
        if (values.Length != 4 || !(values[0] < values[2]) || !(values[1] < values[3]))
            throw new ArgumentException("region_norm must be [left, top, right, bottom] with left < right and top < bottom.");
        return new NormBox(values[0], values[1], values[2], values[3]);
    }

    private static (double X, double Y)? ReadNormPoint(JsonElement args)
    {
        if (!args.TryGetProperty("point_norm", out var point)) return null;
        var values = point.EnumerateArray().Select(item => item.GetDouble()).ToArray();
        if (values.Length != 2) throw new ArgumentException("point_norm must be [x, y].");
        return (values[0], values[1]);
    }

    private static BoundingBoxXYZ? ViewCropBoxForInspection(View view)
    {
        try { return view.CropBox; }
        catch { return null; }
    }

    private static BoundingBoxXYZ? ViewSectionBox(View3D view)
    {
        try { return view.GetSectionBox(); }
        catch { return null; }
    }

    private static IEnumerable<XYZ> ProjectedCorners(BoundingBoxXYZ box, Transform inverse, double? near)
    {
        if (near is not double z)
        {
            foreach (var p in BoxPoints(box)) yield return inverse.OfPoint(p);
            yield break;
        }
        // BoxPoints enumerates XYZ min/max pairs. Each bit change follows
        // one edge. Keep intersections with the near plane, never project
        // through the eye or lose a box which straddles the camera.
        var local = BoxPoints(box).Select(inverse.OfPoint).ToArray();
        for (int i = 0; i < 8; ++i)
        {
            var p = local[i];
            if (p.Z > z) continue;
            yield return AtNearPlane(p, z);
            for (int bit = 1; bit <= 4; bit *= 2)
            {
                var q = local[i ^ bit];
                if (q.Z <= z) continue;
                yield return p + (q - p) * ((z - p.Z) / (q.Z - p.Z));
            }
        }
    }

    // Project the 8 model-aligned bounding box corners into view-local
    // coordinates (crop.Transform maps local to model, so inverse maps back).
    private static bool TryLocalBounds(Element element, View? view, Transform inverse,
        out double minX, out double maxX, out double minY, out double maxY, out double maxZ, double? near = null,
        BimSession.SectionAxis[]? section = null, bool reverseDepth = false)
    {
        minX = maxX = minY = maxY = maxZ = 0;
        BoundingBoxXYZ? box = null;
        try { box = element.get_BoundingBox(view); } catch { }
        if (box == null && view != null)
        {
            try { box = element.get_BoundingBox(null); } catch { }
        }
        if (box == null) return false;
        double lowX = double.PositiveInfinity, highX = double.NegativeInfinity;
        double lowY = double.PositiveInfinity, highY = double.NegativeInfinity;
        double highZ = double.NegativeInfinity;
        try
        {
            if (section != null)
            {
                var lo = box.Min;
                var hi = box.Max;
                foreach (var axis in section)
                    if (!axis.Overlaps(lo, hi)) return false;
            }
            foreach (var local in ProjectedCorners(box, inverse, near))
            {
                lowX = Math.Min(lowX, local.X); highX = Math.Max(highX, local.X);
                lowY = Math.Min(lowY, local.Y); highY = Math.Max(highY, local.Y);
                // Larger depth means closer to the viewer. A reflected plan
                // can share a floor plan's Z axis while looking from below.
                highZ = Math.Max(highZ, reverseDepth ? -local.Z : local.Z);
            }
        }
        catch
        {
            return false;
        }
        finally
        {
            box.Dispose();
        }
        if (!(lowX <= highX) || !(lowY <= highY)) return false;
        minX = lowX; maxX = highX; minY = lowY; maxY = highY; maxZ = highZ;
        return true;
    }

    private static bool IncludeMappedElement(Element element, HashSet<ElementId> categoryIds,
        HashSet<long>? wanted, bool includeAnnotations)
    {
        if (wanted != null && !wanted.Contains(element.Id.Value)) return false;
        var category = element.Category;
        if (wanted == null && categoryIds.Count == 0 &&
            category?.Id.Value is (long)BuiltInCategory.OST_Cameras or (long)BuiltInCategory.OST_SectionBox) return false;
        if (category?.CategoryType == CategoryType.Internal) return false;
        if (!includeAnnotations && category?.CategoryType == CategoryType.Annotation) return false;
        if (categoryIds.Count > 0 && (category == null || !categoryIds.Contains(category.Id))) return false;
        return true;
    }

    private static object VisualElementRow(long id, string? name, string? category, string? kind,
        NormBox box, double? depth, int width, int height, Element? tag = null, long? placedViewId = null,
        long? linkId = null, double miss = 0)
    {
        var clamped = box.Clamp01();
        var center = clamped.Center;
        var row = new Dictionary<string, object?>
        {
            [linkId == null ? "element_id" : "linked_element_id"] = id, ["name"] = name, ["category"] = category, ["kind"] = kind,
            ["bbox_norm"] = new
            {
                left = RoundVisual(clamped.Left), top = RoundVisual(clamped.Top),
                right = RoundVisual(clamped.Right), bottom = RoundVisual(clamped.Bottom)
            },
            ["bbox_px"] = clamped.ToPixelBox(width, height),
            ["center_norm"] = new[] { RoundVisual(center.X), RoundVisual(center.Y) }
        };
        if (linkId.HasValue) row["link_instance_id"] = linkId.Value;
        if (miss > 0) row["outside_box_px"] = Math.Round(miss, 2);
        if (tag is TextNote note && note.Text?.Trim() is { Length: > 0 and <= 160 } value) row["text"] = value;
        if (depth.HasValue) row["depth_ft"] = RoundVisual(depth.Value);
        if (placedViewId.HasValue) row["placed_view_id"] = placedViewId.Value;
        if (tag != null && AnnotationKind(tag) == "tag")
        {
            if (SafeTagText(tag) is { Length: <= 160 } text) row["tag_text"] = text;
            try
            {
                var targets = TagTargets(tag);
                if (targets.Length <= 10) row["local_target_ids"] = targets;
                else row["local_target_count"] = targets.Length;
                var linked = LinkedTagTargets(tag).ToArray();
                if (linked.Length is > 0 and <= 10) row["linked_targets"] = linked;
                else if (linked.Length > 10) row["linked_target_count"] = linked.Length;
            }
            catch (Exception ex) when (RecoverableReadError(ex)) { row["targets_unavailable"] = true; }
        }
        return row;
    }

    // The view may have orbited since export without a model transaction.
    private static double[] CameraBasis(BoundingBoxXYZ crop)
    {
        using var axes = crop.Transform;
        return [.. Point(axes.Origin), .. Point(axes.BasisX), .. Point(axes.BasisY), crop.Max.Z];
    }

    // Each section plane pair is in model coordinates. The copy may have
    // been rolled back before mapping, so keep only these numeric limits.
    private static BimSession.SectionAxis[]? FrameSection(View printed)
    {
        if (printed is not View3D { IsSectionBoxActive: true } space) return null;
        using var box = space.GetSectionBox();
        return BoxPlanes(box);
    }

    private static BimSession.SectionAxis[] BoxPlanes(BoundingBoxXYZ box, double margin = 0)
    {
        using var axes = box.Transform;
        BimSession.SectionAxis Limits(XYZ axis, int index)
        {
            double origin = axes.Origin.DotProduct(axis);
            return new(axis.X, axis.Y, axis.Z, origin + box.Min[index] - margin, origin + box.Max[index] + margin);
        }
        return [Limits(axes.BasisX, 0), Limits(axes.BasisY, 1), Limits(axes.BasisZ, 2)];
    }

    private static bool ClipRay(XYZ start, XYZ direction, BimSession.SectionAxis[] section, ref double enter, ref double exit)
    {
        foreach (var axis in section)
        {
            double s = axis.Project(start), d = axis.Project(direction);
            double a = axis.Min - s, b = axis.Max - s;
            if (Math.Abs(d) < 1e-12)
            {
                if (a > 0 || b < 0) return false;
                continue;
            }
            enter = Math.Max(enter, Math.Min(a / d, b / d));
            exit = Math.Min(exit, Math.Max(a / d, b / d));
            if (enter > exit) return false;
        }
        return true;
    }

    // In a parallel projection the nominal eye plane can pass through or
    // behind the building. Trace toward the viewer to find the foremost face.
    private static ReferenceWithContext? FrontFace(ReferenceIntersector rays, XYZ start, XYZ towardViewer)
    {
        var hits = rays.Find(start, towardViewer);
        var first = hits.MaxBy(h => h.Proximity);
        foreach (var hit in hits)
            if (!ReferenceEquals(hit, first)) hit.Dispose();
        return first;
    }

    // Point queries on a registered 3D image concern the first surface, not
    // every bounding box behind it. Never turn those boxes into an edit set.
    private static (Element? Element, object Report) PickFace(View3D view, BoundingBoxXYZ crop, BimSession.ImageFrame frame,
        (double X, double Y) point, HashSet<ElementId> categories, HashSet<long>? wanted, bool annotations)
    {
        var a = frame.Area;
        double x = a.Left + (a.Right - a.Left) * point.X, y = a.Top - (a.Top - a.Bottom) * point.Y;
        using var axes = crop.Transform;
        var start = axes.OfPoint(new XYZ(x, y, crop.Max.Z));
        var direction = view.IsPerspective ? (start - axes.Origin).Normalize() : -axes.BasisZ;
        double enter = !view.IsPerspective && frame.Section != null ? double.NegativeInfinity : 0, exit = double.PositiveInfinity;
        if (frame.Section is { } clip && !ClipRay(start, direction, clip, ref enter, ref exit))
            return (null, new { status = "no_face" });
        using var rays = new ReferenceIntersector(view) { TargetType = FindReferenceTarget.Face, FindReferencesInRevitLinks = true };
        var front = !view.IsPerspective && frame.Section == null ? FrontFace(rays, start, -direction) : null;
        using var hit = front ?? rays.FindNearest(start + direction * enter, direction);
        if (hit == null || hit.Proximity + enter > exit + 1e-6) return (null, new { status = "no_face" });
        using var reference = hit.GetReference();
        var element = view.Document.GetElement(reference.ElementId);
        var pointFt = Point(start + direction * (front == null ? enter + hit.Proximity : -hit.Proximity));
        if (element is RevitLinkInstance)
            return (null, new { status = "linked", link_instance_id = reference.ElementId.Value,
                linked_element_id = IdValue(reference.LinkedElementId), point_ft = pointFt });
        // A window bar can be a shared nested family. Prefer the outer
        // component and keep the exact part. Never climb from a door to its wall.
        Element? match = null;
        for (int i = 0; i < 16 && element != null; ++i)
        {
            if (IncludeMappedElement(element, categories, wanted, annotations)) match = element;
            element = (element as FamilyInstance)?.SuperComponent;
        }
        if (match == null) return (null, new { status = "outside_filter" });
        return (match, new { status = "nearest_face", element_id = match.Id.Value, point_ft = pointFt,
            part_id = match.Id == reference.ElementId ? (long?)null : reference.ElementId.Value });
    }

    // Drafting views use their own XY plane. Revit supplies a printed outline,
    // but no model projection. Use only an unambiguous drawing plane.
    private static BimSession.Bounds? DraftingBounds(ViewDrafting view)
    {
        if (view.Scale <= 0 || !view.Origin.IsAlmostEqualTo(XYZ.Zero) ||
            !view.RightDirection.IsAlmostEqualTo(XYZ.BasisX) || !view.UpDirection.IsAlmostEqualTo(XYZ.BasisY))
            return null;
        using var outline = view.Outline;
        var lo = outline.Min;
        var hi = outline.Max;
        if (hi.U <= lo.U || hi.V <= lo.V) return null;
        return new(lo.U * view.Scale, lo.V * view.Scale, hi.U * view.Scale, hi.V * view.Scale);
    }

    private static Transform DraftingToPaper(Viewport viewport, ViewDrafting view)
    {
        var area = DraftingBounds(view) ?? throw new ArgumentException("Cannot map the drawing plane of this drafting view.");
        double angle = viewport.Rotation switch
        {
            ViewportRotation.None => 0,
            ViewportRotation.Clockwise => -Math.PI / 2,
            ViewportRotation.Counterclockwise => Math.PI / 2,
            _ => throw new ArgumentException("Unsupported drafting view rotation.")
        };
        using var outline = viewport.GetBoxOutline();
        var size = outline.MaximumPoint - outline.MinimumPoint;
        double dx = (angle == 0 ? size.X : size.Y) - (area.Right - area.Left) / view.Scale;
        double dy = (angle == 0 ? size.Y : size.X) - (area.Top - area.Bottom) / view.Scale;
        // The viewport has a small uniform border. Do not scale drawing
        // coordinates to that border, or guess if the aspect check fails.
        if (Math.Abs(dx - dy) > 1e-5 || dx < -1e-5 || dx > .03)
            throw new ArgumentException("The viewport and drawing extents disagree. Capture the drafting view directly.");
        var center = new XYZ((area.Left + area.Right) / 2, (area.Bottom + area.Top) / 2, 0);
        using var rotation = Transform.CreateRotation(XYZ.BasisZ, angle);
        var mapping = rotation.ScaleBasis(PaperMm / view.Scale);
        mapping.Origin = viewport.GetBoxCenter() * PaperMm - mapping.OfVector(center);
        return mapping;
    }

    // Split crop regions share a scale and orientation but are translated
    // separately on paper. Clip the original box before moving each portion.
    private readonly record struct DrawingPart(PaperBox Bounds, double Dx, double Dy);

    private static Transform DrawingTransform(Viewport? viewport, View placed, out DrawingPart[]? split)
    {
        split = null;
        if (placed is ViewDrafting draft && viewport != null) return DraftingToPaper(viewport, draft);
        if (viewport is { } vp && !vp.HasViewportTransforms() || !placed.HasViewTransforms())
            throw new ArgumentException("This viewport has no projection. Capture its view directly.");
        var parts = placed.GetModelToProjectionTransforms();
        try
        {
            if (parts.Count == 0) throw new ArgumentException("This drawing has no model projection.");
            using var page = viewport?.GetProjectionToSheetTransform() ?? Transform.Identity;
            double scale = viewport == null ? placed.Scale : PaperMm;
            using var first = parts[0].GetModelToProjectionTransform();
            using var combined = page.Multiply(first);
            if (parts.Count > 1)
            {
                split = new DrawingPart[parts.Count];
                for (int i = 0; i < parts.Count; i++)
                {
                    using var boundary = parts[i].GetBoundary();
                    using var projection = parts[i].GetModelToProjectionTransform();
                    if (boundary == null || boundary.NumberOfCurves() != 4 ||
                        !first.BasisX.IsAlmostEqualTo(projection.BasisX) || !first.BasisY.IsAlmostEqualTo(projection.BasisY))
                        throw new ArgumentException("Use a rectangular split crop or capture a close-up with focus_ids.");
                    var corners = boundary.Select(curve =>
                    {
                        var a = combined.OfPoint(curve.GetEndPoint(0));
                        var b = combined.OfPoint(curve.GetEndPoint(1));
                        if (curve is not Line || Math.Min(Math.Abs(a.X - b.X), Math.Abs(a.Y - b.Y)) > 1e-7)
                            throw new ArgumentException("Cannot align this split crop. Capture a close-up with focus_ids.");
                        return a * scale;
                    }).ToArray();
                    var shift = page.OfVector(projection.Origin - first.Origin) * scale;
                    split[i] = new(new(corners.Min(p => p.X), corners.Min(p => p.Y),
                        corners.Max(p => p.X), corners.Max(p => p.Y)), shift.X, shift.Y);
                }
            }
            return combined.ScaleBasisAndOrigin(scale);
        }
        finally
        {
            foreach (var part in parts) part.Dispose();
        }
    }

    private static object MapViewElements(UIDocument ui, BimSession session, JsonElement args, CancellationToken token)
    {
        var doc = ui.Document;
        int pixelSize = Number(args, "pixel_size", 1200);
        BimSession.ImageFrame? window = null;
        View view;
        if (args.TryGetProperty("frame_id", out var frame))
        {
            window = session.LastFrame;
            if (window == null || !frame.ValueEquals(window.Id) || window.Revision != session.Revision()
                || doc.GetElement(new ElementId(window.ViewId)) is not View source)
                throw new ArgumentException("The image or model changed. Call capture_revit_view again on this connection.");
            view = source;
            CheckTemporaryVisibility(view);
            if ((args.TryGetProperty("view_id", out _) || args.TryGetProperty("view_name", out _)) && ResolveView(ui, args).Id != view.Id)
                throw new ArgumentException("The specified view does not match frame_id. Omit view_id and view_name.");
            if (window.Source == "visible" && window.Area != ReadWindow(ui, view))
                throw new ArgumentException("The zoom changed. Use capture=visible again.");
            if (args.TryGetProperty("pixel_size", out _) && window.RequestedSize != pixelSize)
                throw new ArgumentException("Omit pixel_size to use the original image size.");
        }
        else view = ResolveView(ui, args);
        var region = ReadNormRegion(args);
        var point = ReadNormPoint(args);
        if (region.HasValue && point.HasValue)
            throw new ArgumentException("Use either region_norm or point_norm, not both.");
        var link = args.TryGetProperty("link_instance_id", out _) ? Required<RevitLinkInstance>(doc, args, "link_instance_id") : null;
        var sourceDoc = link == null ? doc : LoadedLink(link);
        var categories = Names(args, "category_names").Select(n => RequireCategory(sourceDoc, n)).ToArray();
        var categoryIds = categories.Select(c => c.Id).ToHashSet();
        string key = link == null ? "element_ids" : "linked_element_ids";
        var wanted = args.TryGetProperty(key, out _) ? Ids(args, key).ToHashSet() : null;
        // Keep broad picks focused on the model. A category or ID can ask for
        // an annotation explicitly, even when the caller omits the flag.
        bool includeAnnotations = args.TryGetProperty("include_annotations", out var flag)
            ? flag.GetBoolean()
            : categories.Length > 0
                ? categories.Any(c => c.CategoryType == CategoryType.Annotation)
                : wanted != null && wanted.Any(id =>
                    sourceDoc.GetElement(new ElementId(id))?.Category?.CategoryType == CategoryType.Annotation);
        if (includeAnnotations && window?.HideAnnotations == true)
            throw new ArgumentException("This image hides annotations. Capture it with hide_annotations=false.");
        int tolerance = Number(args, "tolerance_px", 0);

        Viewport? viewport = null;
        PaperBox? clip = null;
        if (args.TryGetProperty("viewport_id", out var placement))
        {
            if (window == null || view is not ViewSheet pageView)
                throw new ArgumentException("Use viewport_id with a sheet image. Omit it for an image of a view.");
            if (doc.GetElement(new ElementId(ParseId(placement))) is not Viewport placed || placed.SheetId != pageView.Id)
                throw new ArgumentException("Use a viewport placement ID on this sheet from get_sheet_layout. Schedules are separate placements.");
            if (doc.GetElement(placed.ViewId) is not View targetView || targetView is not (ViewPlan or ViewSection or ViewDrafting))
                throw new ArgumentException("Pick inside a plan, section, elevation or drafting view. For 3D, capture the view directly.");
            CheckTemporaryVisibility(targetView);
            if (includeAnnotations && targetView.AreAnnotationCategoriesHidden)
                throw new ArgumentException("The placed view hides annotations.");
            var bounds = Measure(placed, pageView).Box;
            var area = window.Area;
            var paper = ViewProjection.ProjectBox(bounds.Left, bounds.Right, bounds.Bottom, bounds.Top,
                area.Left, area.Right, area.Bottom, area.Top);
            if (paper == null || !ViewProjection.MatchesRegion(paper.Value, region, point))
                throw new ArgumentException("This pick or image is outside the viewport. Omit viewport_id to find placements.");
            viewport = placed;
            clip = bounds;
            view = targetView;
        }
        bool boxes = viewport != null || region.HasValue || point.HasValue && view is not View3D;
        if (link != null && view is not (ViewPlan or ViewSection))
            throw new ArgumentException("Use link_instance_id in a plan, section or elevation. For a sheet, include viewport_id.");
        if (tolerance > 0 && view is View3D or ViewSheet)
            throw new ArgumentException("Use tolerance_px inside a 2D view. On a sheet, supply viewport_id.");
        bool keep = link == null && (!boxes || Flag(args, "store"));
        if (view is ViewSheet sheet)
        {
            if (sheet.IsPlaceholder) throw new ArgumentException("A placeholder sheet has no content to map.");
            var page = window is { Area: var a } ? new PaperBox(a.Left, a.Bottom, a.Right, a.Top) : SheetImageBounds(sheet);
            if (!(page.Width > 0) || !(page.Height > 0))
                throw new ArgumentException("The sheet has no printable paper extent.");
            var (imageWidth, imageHeight) = window == null ? ViewProjection.ImageDimensions(page.Width, page.Height, pixelSize) : (window.Width, window.Height);
            var sheetRows = new List<(long Id, double Depth, object Row)>();
            foreach (var item in SheetItems(sheet))
            {
                token.ThrowIfCancellationRequested();
                var target = doc.GetElement(item.ViewId);
                var category = target?.Category;
                // A sheet can be filtered by the drawing or its placement.
                if (categoryIds.Count > 0 && (category == null || !categoryIds.Contains(category.Id)))
                {
                    category = item.Item.Category;
                    if (category == null || !categoryIds.Contains(category.Id)) continue;
                }
                if (wanted != null && !wanted.Contains(item.Id) && !wanted.Contains(item.ViewId.Value)) continue;
                var projected = ViewProjection.ProjectBox(item.Box.Left, item.Box.Right, item.Box.Bottom, item.Box.Top,
                    page.Left, page.Right, page.Bottom, page.Top);
                if (projected is not { } box || !ViewProjection.MatchesRegion(box, region, point)) continue;
                sheetRows.Add((item.Id, 0,
                    VisualElementRow(item.Id, target?.Name, category?.Name,
                        item.Item is Viewport ? "viewport" : "schedule", box, 0, imageWidth, imageHeight, placedViewId: item.ViewId.Value)));
            }
            sheetRows.Sort((a, b) => a.Id.CompareTo(b.Id));
            var sheetResult = Page(args, "elements", sheetRows.Count, i => sheetRows[i].Row, SetPageSize, "limit");
            sheetResult["view_id"] = view.Id.Value;
            sheetResult["view_name"] = view.Name;
            sheetResult["view_type"] = view.ViewType.ToString();
            sheetResult["image_size_px"] = new { width = imageWidth, height = imageHeight };
            sheetResult["frame_source"] = window?.Source ?? "paper";
            if (point is { } at)
            {
                double x = page.Left + at.X * page.Width, y = page.Top - at.Y * page.Height;
                var paper = Paper(sheet);
                sheetResult["sheet_point_mm"] = new[] { x - paper.Left, y - paper.Bottom };
                sheetResult["drawing_point_ft"] = new[] { x / PaperMm, y / PaperMm, 0 };
            }
            if (boxes) sheetResult["match"] = "placement_bounds";
            if (keep) session.AttachSet(sheetResult, sheetRows.Select(row => new ElementId(row.Id)).ToArray(),
                $"map sheet {sheet.Id.Value}", args, token);
            return sheetResult;
        }

        if (view is not (ViewPlan or ViewSection or View3D or ViewDrafting))
            throw new ArgumentException("Use a graphical view (plan, section, elevation, 3D or drafting) or a sheet.");
        if (!FilteredElementCollector.IsViewValidForElementIteration(doc, view.Id))
            throw new ArgumentException($"Cannot collect elements in '{view.Name}'.");

        using var crop = ViewCropBoxForInspection(view);
        DrawingPart[]? split = null;
        using var axes = viewport != null || window?.Source == "split" ? DrawingTransform(viewport, view, out split)
            : view is ViewDrafting && window?.Source == "printed" ? Transform.Identity
            : (crop?.Transform ?? Transform.Identity).Inverse;
        using var placementTransform = link?.GetTransform();
        using var linkedProjection = placementTransform == null ? null : axes.Multiply(placementTransform);
        var inverse = linkedProjection ?? axes;
        bool reverseDepth = view is ViewPlan planView && PlanDirection(planView) == "up" && axes.BasisZ.Z > 0;
        bool cropActive = false;
        try { cropActive = crop != null && view.CropBoxActive; } catch { }
        double frameMinX, frameMaxX, frameMinY, frameMaxY;
        string frameSource;
        var items = new List<(Element Element, double MinX, double MaxX, double MinY, double MaxY, double MaxZ)>();

        bool perspective = view is View3D { IsPerspective: true };
        if (perspective && (crop == null || crop.Max.Z >= 0 || !cropActive && window == null))
            throw new ArgumentException("Mapping a perspective needs a cropped view with a valid camera. Use a plan or isometric view.");
        double? near = perspective ? crop!.Max.Z : null;
        if (window?.Camera is { } camera && (crop == null || !camera.SequenceEqual(CameraBasis(crop))))
            throw new ArgumentException("The camera changed. Call capture_revit_view again.");
        object? surfaceHit = null;
        Element? picked = null;
        if (cropActive || window != null)
        {
            frameMinX = window?.Area.Left ?? crop!.Min.X; frameMaxX = window?.Area.Right ?? crop!.Max.X;
            frameMinY = window?.Area.Bottom ?? crop!.Min.Y; frameMaxY = window?.Area.Top ?? crop!.Max.Y;
            if (!(frameMaxX > frameMinX) || !(frameMaxY > frameMinY))
                throw new ArgumentException("The view frame has no area.");
            frameSource = window?.Source ?? "crop_box";
            void Consider(Element element)
            {
                token.ThrowIfCancellationRequested();
                if (!IncludeMappedElement(element, categoryIds, wanted, includeAnnotations)) return;
                if (TryLocalBounds(element, link == null ? view : null, inverse,
                    out double minX, out double maxX, out double minY, out double maxY, out double maxZ, near, window?.Section, reverseDepth))
                {
                    items.Add((element, minX, maxX, minY, maxY, maxZ));
                }
            }
            if (point.HasValue && window != null && view is View3D space && crop != null)
            {
                var hit = PickFace(space, crop, window, point.Value, categoryIds, wanted, includeAnnotations);
                surfaceHit = hit.Report;
                picked = hit.Element;
                if (picked != null) Consider(picked);
            }
            else
            {
                using var host = new FilteredElementCollector(doc, view.Id);
                using var linked = VisibleLink(host, view, link);
                var collector = linked ?? host;
                collector.WhereElementIsNotElementType();
                if (categoryIds.Count > 0) collector.WherePasses(new ElementMulticategoryFilter(categoryIds.ToArray()));
                if (wanted is { Count: > 0 }) collector.WherePasses(new ElementIdSetFilter(wanted.Select(i => new ElementId(i)).ToArray()));
                foreach (Element element in collector) Consider(element);
            }
        }
        else
        {
            using var collector = new FilteredElementCollector(doc, view.Id);
            collector.WhereElementIsNotElementType();
            var all = new List<(Element Element, double MinX, double MaxX, double MinY, double MaxY, double MaxZ)>();
            foreach (Element element in collector.ToElements())
            {
                token.ThrowIfCancellationRequested();
                if (TryLocalBounds(element, view, inverse,
                    out double minX, out double maxX, out double minY, out double maxY, out double maxZ, reverseDepth: reverseDepth))
                    all.Add((element, minX, maxX, minY, maxY, maxZ));
            }
            if (all.Count == 0) throw new ArgumentException("This view has no visible elements with bounds to map.");
            frameMinX = all.Min(item => item.MinX); frameMaxX = all.Max(item => item.MaxX);
            frameMinY = all.Min(item => item.MinY); frameMaxY = all.Max(item => item.MaxY);
            frameSource = "element_bounds";
            items = all.Where(item => IncludeMappedElement(item.Element, categoryIds, wanted, includeAnnotations)).ToList();
        }

        var (width, height) = window == null
            ? ViewProjection.ImageDimensions(frameMaxX - frameMinX, frameMaxY - frameMinY, pixelSize)
            : (window.Width, window.Height);
        var rows = new List<ImageHit>();
        bool pick2D = point.HasValue && view is not View3D;
        double pixel = Math.Max((frameMaxX - frameMinX) / width, (frameMaxY - frameMinY) / height);
        var pick = pick2D && point is { } p
            ? new XYZ(frameMinX + p.X * (frameMaxX - frameMinX), frameMaxY - p.Y * (frameMaxY - frameMinY), 0)
            : null;
        int viewScale = pick == null ? 1 : view.Scale;
        foreach (var item in items)
        {
            var bounds = new PaperBox(item.MinX, item.MinY, item.MaxX, item.MaxY);
            if (split == null) Add(bounds);
            else
            {
                // Return the element once, even if it spans several portions.
                int start = rows.Count;
                foreach (var part in split)
                {
                    var piece = bounds.Intersection(part.Bounds);
                    if (piece == null) continue;
                    // A text head or leader can extend past the model crop.
                    var visible = item.Element.ViewSpecific ? bounds : piece.Value;
                    Add(visible.Shift(part.Dx, part.Dy), part.Dx, part.Dy);
                }
                if (rows.Count > start + 1)
                {
                    var best = rows.Skip(start).OrderBy(h => h.Rank).ThenByDescending(h => h.Box.Area).First();
                    rows.RemoveRange(start, rows.Count - start);
                    rows.Add(best);
                }
            }

            void Add(PaperBox area, double dx = 0, double dy = 0)
            {
                if (clip is { } frame)
                {
                    if (area.Intersection(frame) is not { } visible) return;
                    area = visible;
                }
                var projected = ViewProjection.ProjectBox(area.Left, area.Right, area.Bottom, area.Top,
                    frameMinX, frameMaxX, frameMinY, frameMaxY);
                if (projected is not { } box) return;
                double miss = 0;
                if (!ViewProjection.MatchesRegion(box, region, point))
                {
                    if (tolerance == 0 || point is not { } q) return;
                    double gapX = (q.X - Math.Clamp(q.X, box.Left, box.Right)) * width;
                    double gapY = (q.Y - Math.Clamp(q.Y, box.Top, box.Bottom)) * height;
                    miss = Math.Sqrt(gapX * gapX + gapY * gapY);
                    if (miss > tolerance) return;
                }
                var element = item.Element;
                var rank = (1, -item.MaxZ, 0d);
                if (pick != null)
                {
                    var distance = PickDistanceSquared(element, inverse,
                        pick.X - dx, pick.Y - dy,
                        area.Left - dx, area.Right - dx, area.Bottom - dy, area.Top - dy, viewScale);
                    rank = DrawingRank(element, view, item.MaxZ, distance);
                }
                rows.Add(new(element, box, item.MaxZ, miss, rank));
            }
        }
        if (pick != null) OrderOpenings(rows, view, inverse, pick, split == null ? pixel : 0);
        rows.Sort((a, b) =>
        {
            if (tolerance > 0 && view is ViewSection && (a.Miss == 0) != (b.Miss == 0))
                return a.Miss.CompareTo(b.Miss);
            int order = a.Rank.CompareTo(b.Rank);
            if (order == 0) order = b.Insert.CompareTo(a.Insert);
            return order != 0 ? order : a.Id.CompareTo(b.Id);
        });
        if (pick != null && split == null && view is ViewSection && crop != null)
            RefineSectionPick(rows, crop, axes, placementTransform, pick, token);

        // A nested part can extend past its family's reported bounds. Trust
        // the face in that case, and don't invent an enclosing rectangle.
        if (picked != null && rows.Count == 0) rows.Add(new(picked, default, 0, 0, default));
        var result = Page(args, "elements", rows.Count, i =>
        {
            var row = rows[i];
            var e = row.Element;
            if (picked != null && row.Box == default)
                return new { element_id = e.Id.Value, name = e.Name, category = e.Category?.Name, kind = e.GetType().Name };
            return VisualElementRow(e.Id.Value, e.Name, e.Category?.Name, e.GetType().Name, row.Box,
                viewport == null ? row.Z : null, width, height, pick2D && includeAnnotations ? e : null,
                linkId: link?.Id.Value, miss: row.Miss);
        }, SetPageSize, "limit");
        result["view_id"] = view.Id.Value;
        result["view_name"] = view.Name;
        result["view_type"] = view.ViewType.ToString();
        result["image_size_px"] = new { width, height };
        result["frame_source"] = frameSource;
        if (viewport != null)
        {
            result["sheet_id"] = viewport.SheetId.Value;
            result["viewport_id"] = viewport.Id.Value;
        }
        if (pick != null && DrawingPoint(view, axes, pick, split) is { } drawingPoint)
        {
            result["drawing_point_ft"] = drawingPoint;
            result["ft_per_pixel"] = Math.Round(pixel / axes.Scale, 9);
        }
        if (split != null) result["crop_parts"] = split.Length;
        if (link != null) result["link_instance_id"] = link.Id.Value;
        if (tolerance > 0) result["tolerance_px"] = tolerance;
        if (pick2D && rows.Count == 0)
            result["pick_note"] = (tolerance == 0 ? "For a thin line try tolerance_px=3 and check outside_box_px. " : "") +
                (link == null ? "Check link_instance_id for a linked object, or include_annotations for labels." :
                    "Check the link placement and category_names.");
        if (surfaceHit != null) result["surface_hit"] = surfaceHit;
        if (boxes) result["match"] = tolerance > 0 ? "bounds_with_tolerance" : "overlapping_bounds";
        if (keep) session.AttachSet(result, rows.Select(row => row.Element.Id).ToArray(),
            $"map view {view.Id.Value}", args, token);
        return result;
    }

    private static bool SheetContainsTarget(Document doc, ViewSheet sheet, ElementId id)
    {
        if (sheet.IsPlaceholder) return false;
        var element = doc.GetElement(id);
        if (element is Viewport viewport && viewport.OwnerViewId == sheet.Id) return true;
        if (element is ScheduleSheetInstance schedule && schedule.OwnerViewId == sheet.Id) return true;
        return sheet.GetAllPlacedViews().Contains(id);
    }

    private static ReferenceIntersector? TryCreateIntersector(View3D view)
    {
        try { return new ReferenceIntersector(view) { TargetType = FindReferenceTarget.Face }; }
        catch { return null; }
    }

    private static bool IsSolidOccluder(Element element)
    {
        if (element is CurveElement or DatumPlane || DiagramElement(element)) return false;
        var category = element.Category;
        if (category == null) return false;
        if (category.CategoryType is CategoryType.Annotation or CategoryType.AnalyticalModel
            or CategoryType.Internal or CategoryType.Invalid) return false;
        return !NonSolidCategories.Contains(category.BuiltInCategory);
    }

    // Retain very small contacts without turning positive coverage into a displayed zero.
    private static double CoverageFraction(double value) => value is > 0 and < 1e-8 ? value : Math.Round(value, 8);

    private static object VisualOccluderInfo(Document doc, long id, double? depth, double? proximity, string source, double? fraction = null)
    {
        var element = doc.GetElement(new ElementId(id));
        return new
        {
            element_id = id,
            name = element?.Name,
            category = element?.Category?.Name,
            depth_ft = depth.HasValue ? RoundVisual(depth.Value) : (double?)null,
            proximity_ft = proximity.HasValue ? RoundVisual(proximity.Value) : (double?)null,
            target_fraction = fraction.HasValue ? CoverageFraction(fraction.Value) : (double?)null,
            source = source
        };
    }

    private static bool? SectionBoxIntersects(Element element, BoundingBoxXYZ section)
    {
        BoundingBoxXYZ? box = null;
        try { box = element.get_BoundingBox(null); } catch { }
        if (box == null) return null;
        try
        {
            double minX = double.PositiveInfinity, maxX = double.NegativeInfinity;
            double minY = double.PositiveInfinity, maxY = double.NegativeInfinity;
            double minZ = double.PositiveInfinity, maxZ = double.NegativeInfinity;
            var inverse = section.Transform.Inverse;
            foreach (var point in BoxPoints(box))
            {
                var local = inverse.OfPoint(point);
                minX = Math.Min(minX, local.X); maxX = Math.Max(maxX, local.X);
                minY = Math.Min(minY, local.Y); maxY = Math.Max(maxY, local.Y);
                minZ = Math.Min(minZ, local.Z); maxZ = Math.Max(maxZ, local.Z);
            }
            return maxX >= section.Min.X && minX <= section.Max.X &&
                maxY >= section.Min.Y && minY <= section.Max.Y &&
                maxZ >= section.Min.Z && minZ <= section.Max.Z;
        }
        catch
        {
            return null;
        }
        finally
        {
            box.Dispose();
        }
    }

    private static List<(long Id, double Proximity)> FindOccluders3D(Document doc, Element target, ElementId targetId,
        View3D view, ReferenceIntersector intersector, int maxOccluders, out int clear, out int blocked)
    {
        clear = blocked = 0;
        using var orientation = view.GetOrientation();
        var eye = orientation.EyePosition;
        var found = new Dictionary<long, double>();
        BoundingBoxXYZ? box = null;
        try { box = target.get_BoundingBox(null); } catch { }
        if (box == null) return [];
        try
        {
            var min = box.Min;
            var max = box.Max;
            var center = new XYZ((min.X + max.X) / 2, (min.Y + max.Y) / 2, (min.Z + max.Z) / 2);
            var samples = new List<XYZ>
            {
                center,
                center + (new XYZ(min.X, min.Y, min.Z) - center) * .5,
                center + (new XYZ(max.X, max.Y, min.Z) - center) * .5,
                center + (new XYZ(min.X, max.Y, max.Z) - center) * .5,
                center + (new XYZ(max.X, min.Y, max.Z) - center) * .5
            };
            foreach (var sample in samples)
            {
                double distance = sample.DistanceTo(eye);
                if (view.IsPerspective && distance < 1e-6) continue;
                ReferenceWithContext? hit;
                try
                {
                    hit = view.IsPerspective
                        ? intersector.FindNearest(eye, (sample - eye).Normalize())
                        : FrontFace(intersector, sample, view.ViewDirection);
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException) { continue; }
                using var surface = hit;
                if (hit == null) continue;
                using var reference = hit.GetReference();
                if (reference == null) continue;
                var hitId = reference.ElementId;
                if (hitId == null || hitId == ElementId.InvalidElementId) continue;
                var hitElement = doc.GetElement(hitId);
                if (hitId == targetId || hitElement is FamilyInstance f && f.SuperComponent?.Id == targetId)
                {
                    ++clear;
                    continue;
                }
                if (view.IsPerspective && hit.Proximity >= distance - 1e-3) continue;
                if (hitElement == null || !IsSolidOccluder(hitElement)) continue;
                ++blocked;
                if (!found.TryGetValue(hitId.Value, out var previous) || hit.Proximity < previous)
                    found[hitId.Value] = hit.Proximity;
            }
        }
        finally
        {
            box.Dispose();
        }
        return found.OrderBy(pair => pair.Value).Take(maxOccluders)
            .Select(pair => (Id: pair.Key, Proximity: pair.Value)).ToList();
    }

    // Model boxes often coincide at a pipe fitting. Check what changes on a
    // fixed detail without hiding or overriding anything in the user's view.
    private static (object Report, bool LineChanged) CheckDrawing(UIDocument ui, View view, Element target, CancellationToken token)
    {
        if (view is not (ViewPlan or ViewSection) || target.ViewSpecific || target is DatumPlane)
            throw new ArgumentException("check_drawing needs one model element in a plan, section or elevation.");
        CheckTemporaryVisibility(view);
        using var shape = view.GetCropRegionShapeManager();
        if (view.CropBoxActive && (shape.ShapeSet || shape.NumberOfSplitRegions > 1))
            throw new ArgumentException("check_drawing requires a single rectangular crop. Inspect the original drawing instead.");
        var doc = ui.Document;
        var id = target.Id;
        var points = Bounds(doc, [id.Value], view);
        return TemporaryCapture(ui, () =>
        {
            void Apply(Action change) => new ScriptEdits().Apply(ui.Application, doc, "Check drawing detail", change, token);
            View copy = null!;
            Apply(() => copy = FocusCopy(doc, view, points, 1.5, checkDrawing: true));
            if (target.IsHidden(copy) || !ViewCandidates(doc, copy, [id]).Contains(id.Value))
                throw new InvalidOperationException("The model element is absent from the detail copy. Check the original drawing.");
            var outline = copy.Outline;
            bool vertical = outline.Max.V - outline.Min.V > outline.Max.U - outline.Min.U;
            byte[] Render()
            {
                token.ThrowIfCancellationRequested();
                return ExportPng(doc, copy, "detail", 1024, vertical: vertical);
            }
            var original = Render();
            JsonElement diff = default;
            int Difference()
            {
                diff = JsonSerializer.SerializeToElement(CompareViews(view.Id, original, Render()));
                if (!diff.TryGetProperty("changed_pixels", out var pixels))
                    throw new InvalidOperationException("The drawing extents changed. Inspect the original drawing.");
                return pixels.GetInt32();
            }

            // Coincident lines can share a color. Recoloring can distinguish
            // them even when hiding one does not change the printed pixels.
            using var settings = copy.GetElementOverrides(id);
            using var color = new Color(241, 0, 194);
            settings.SetProjectionLineColor(color);
            settings.SetCutLineColor(color);
            int recolored;
            using (var test = new EditGroup(doc, "Check element color"))
            {
                Apply(() => copy.SetElementOverrides(id, settings));
                recolored = Difference();
                test.RollBack();
            }
            int? hidden = null;
            if (recolored == 0 && target.CanBeHidden(copy))
            {
                Apply(() => copy.HideElements([id]));
                hidden = Difference();
            }
            double paperWidth = (outline.Max.U - outline.Min.U) * PaperMm;
            double paperHeight = (outline.Max.V - outline.Min.V) * PaperMm;
            int changed = recolored > 0 ? recolored : hidden ?? 0;
            double area = changed * paperWidth * paperHeight / diff.GetProperty("width").GetInt32() / diff.GetProperty("height").GetInt32();
            object report = new
            {
                element_id = id.Value, image = ImageSize(original), source_crop_applied = view.CropBoxActive,
                changed_bounds_px = diff.GetProperty("bounds_inclusive_px"), estimated_changed_area_mm2 = Math.Round(area, 4),
                changed_pixels_on_recolor = recolored, changed_pixels_on_hide = hidden,
                evidence = recolored > 0 ? "line_color_changed" : hidden > 0 ? "hiding_changed_detail" : "unverified",
                note = "Temporary model detail without annotations. Area estimates changed pixels on paper. Hiding can affect neighbours. Zero change does not prove invisibility."
            };
            return (report, recolored > 0);
        });
    }

    private static object InspectViewVisibility(UIDocument ui, BimSession session, JsonElement args, CancellationToken token)
    {
        var doc = ui.Document;
        var view = ResolveView(ui, args);
        var ids = RequiredTargets(ui, session, args, token, 5000);
        bool checkOcclusion = Flag(args, "check_occlusion");
        bool checkDrawing = Flag(args, "check_drawing");
        if (checkDrawing && (ids.Length != 1 || Flag(args, "issues_only") || Number(args, "offset", 0) != 0 || Number(args, "limit", 100) == 0))
            throw new ArgumentException("For check_drawing supply one model element without issues_only or paging.");
        if (checkDrawing && view is not (ViewPlan or ViewSection))
            throw new ArgumentException("check_drawing supports plans, sections and elevations.");
        object? drawing = null;
        int maxOccluders = Number(args, "max_occluders", 5);
        bool sheet = view is ViewSheet;
        bool wireframe = checkOcclusion && !sheet && view is ViewPlan or ViewSection or View3D &&
            view.DisplayStyle == DisplayStyle.Wireframe;

        HashSet<long>? collectorIds = null;
        List<Element>? visibleElements = null;
        if (!sheet)
        {
            if (!FilteredElementCollector.IsViewValidForElementIteration(doc, view.Id))
                throw new ArgumentException($"Cannot inspect elements in '{view.Name}'.");
            if (checkOcclusion && !wireframe && view is ViewPlan or ViewSection)
            {
                using var collector = new FilteredElementCollector(doc, view.Id);
                visibleElements = collector.WhereElementIsNotElementType().ToElements().ToList();
                collectorIds = visibleElements.Select(e => e.Id.Value).ToHashSet();
            }
            else collectorIds = ViewCandidates(doc, view, ids);
        }

        bool temporaryActive = false;
        if (!sheet)
        {
            try { temporaryActive = view.IsTemporaryHideIsolateActive(); } catch { }
        }

        var filterContext = new List<(FilterElement Filter, bool Enabled, bool Visible)>();
        if (!sheet)
        {
            try
            {
                foreach (var filterId in view.GetOrderedFilters())
                {
                    if (doc.GetElement(filterId) is not FilterElement filter) continue;
                    bool enabled = true, visible = true;
                    try { enabled = view.GetIsFilterEnabled(filterId); } catch { }
                    try { visible = view.GetFilterVisibility(filterId); } catch { }
                    filterContext.Add((filter, enabled, visible));
                }
            }
            catch { }
        }

        using var crop = sheet ? null : ViewCropBoxForInspection(view);
        bool cropActive = false;
        if (!sheet)
        {
            try { cropActive = crop != null && view.CropBoxActive; } catch { }
        }

        BoundingBoxXYZ? sectionBox = null;
        if (!sheet && view is View3D { IsSectionBoxActive: true } sectionView)
            sectionBox = ViewSectionBox(sectionView);
        using var section = sectionBox;

        var plan = TryPlanRange(view);
        var planRange = plan?.Limits(view);
        static double? Height(double value) => double.IsFinite(value) ? RoundVisual(value) : null;

        ElementId? viewPhaseId = null;
        PhaseFilter? phaseFilter = null;
        if (!sheet)
        {
            try
            {
                var phase = view.get_Parameter(BuiltInParameter.VIEW_PHASE)?.AsElementId();
                if (phase != null && phase != ElementId.InvalidElementId) viewPhaseId = phase;
                var filter = view.get_Parameter(BuiltInParameter.VIEW_PHASE_FILTER)?.AsElementId();
                if (filter != null && filter != ElementId.InvalidElementId)
                    phaseFilter = doc.GetElement(filter) as PhaseFilter;
            }
            catch { }
        }

        WorksetTable? worksetTable = null;
        if (!sheet && doc.IsWorkshared)
        {
            try { worksetTable = doc.GetWorksetTable(); } catch { }
        }

        ElementId? activeDesignOption = null;
        if (!sheet)
        {
            try { activeDesignOption = DesignOption.GetActiveDesignOptionId(doc); } catch { }
        }

        List<ProjectedBox>? orthoBoxes = null;
        Dictionary<long, (NormBox Box, double Depth)>? orthoLookup = null;
        if (checkOcclusion && !sheet && (view is ViewPlan or ViewSection) && visibleElements != null)
        {
            using var inverse = (crop?.Transform ?? Transform.Identity).Inverse;
            bool reverseDepth = view is ViewPlan ceiling && PlanDirection(ceiling) == "up" && inverse.BasisZ.Z > 0;
            var raw = new List<(long Id, Element Element, double MinX, double MaxX, double MinY, double MaxY, double MaxZ)>();
            foreach (var element in visibleElements)
            {
                token.ThrowIfCancellationRequested();
                if (TryLocalBounds(element, view, inverse,
                    out double minX, out double maxX, out double minY, out double maxY, out double maxZ, reverseDepth: reverseDepth))
                    raw.Add((element.Id.Value, element, minX, maxX, minY, maxY, maxZ));
            }
            if (raw.Count > 0)
            {
                double fx0 = raw.Min(r => r.MinX), fx1 = raw.Max(r => r.MaxX);
                double fy0 = raw.Min(r => r.MinY), fy1 = raw.Max(r => r.MaxY);
                if (cropActive && crop != null)
                    (fx0, fx1, fy0, fy1) = (crop.Min.X, crop.Max.X, crop.Min.Y, crop.Max.Y);
                if (fx1 - fx0 < 1e-6) { fx0 -= 1; fx1 += 1; }
                if (fy1 - fy0 < 1e-6) { fy0 -= 1; fy1 += 1; }
                orthoBoxes = new List<ProjectedBox>();
                orthoLookup = new Dictionary<long, (NormBox Box, double Depth)>();
                foreach (var item in raw)
                {
                    var projected = ViewProjection.ProjectBox(item.MinX, item.MaxX, item.MinY, item.MaxY,
                        fx0, fx1, fy0, fy1);
                    if (projected?.Clamp01() is not { Area: > 0 } norm) continue;
                    bool opaque = item.Element is not (RevitLinkInstance or ImportInstance) && IsSolidOccluder(item.Element);
                    if (opaque) orthoBoxes.Add(new ProjectedBox(item.Id, norm, item.MaxZ, true));
                    orthoLookup[item.Id] = (norm, item.MaxZ);
                }
            }
        }

        using var intersector = checkOcclusion && !wireframe && view is View3D candidate ? TryCreateIntersector(candidate) : null;
        bool includeChecks = Flag(args, "include_checks", true);
        bool issuesOnly = Flag(args, "issues_only");
        var counts = new Dictionary<string, int>();
        int offset = Number(args, "offset", 0), limit = Number(args, "limit", 100), matching = 0;
        var rows = new List<object>();
        void Record(Element element, string status, List<string> reasons, Dictionary<string, object?> checks, List<object> occluders)
        {
            counts[status] = counts.GetValueOrDefault(status) + 1;
            if (issuesOnly && status == "visible") return;
            // Count every result but keep the requested page only.
            if (matching++ < offset || rows.Count >= limit) return;
            var row = new Dictionary<string, object?>
            {
                ["element_id"] = element.Id.Value, ["name"] = element.Name, ["category"] = element.Category?.Name,
                ["status_summary"] = status, ["reasons"] = reasons
            };
            if (includeChecks) row["checks"] = checks;
            if (includeChecks || checkOcclusion) row["occluders"] = occluders;
            rows.Add(row);
        }

        for (int index = 0; index < ids.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            var id = ids[index];
            var element = doc.GetElement(id) ?? throw new ArgumentException($"Element {id.Value} was not found.");
            var reasons = new List<string>();
            var checks = new Dictionary<string, object?>();
            var occluders = new List<object>();
            bool hidden = false, clipped = false, isOccluded = false, partialOverlap = false, unverified = false;
            bool? inCollector = null;

            if (sheet)
            {
                var viewSheet = (ViewSheet)view;
                bool onSheet = SheetContainsTarget(doc, viewSheet, id);
                inCollector = onSheet;
                checks["in_view_collector"] = onSheet;
                checks["sheet_placement"] = onSheet;
                checks["occlusion"] = new { @checked = false, method = (string?)null, occluded = false };
                string status = onSheet ? "visible" : "not_in_view";
                if (!onSheet)
                    reasons.Add("not_on_sheet: Element is not a viewport, schedule placement or placed view on this sheet. Use map_view_elements to map sheet placements.");
                Record(element, status, reasons, checks, occluders);
                continue;
            }

            inCollector = collectorIds!.Contains(id.Value);
            checks["in_view_collector"] = inCollector;

            bool? individuallyHidden = null;
            try { individuallyHidden = element.IsHidden(view); } catch { }
            checks["per_element_hidden"] = individuallyHidden;
            if (individuallyHidden == true)
            {
                hidden = true;
                reasons.Add("hidden_in_view: Element is individually hidden in this view.");
            }

            bool? temporaryVisible = null;
            if (temporaryActive)
            {
                try
                {
                    temporaryVisible = view.IsElementVisibleInTemporaryViewMode(
                        TemporaryViewMode.TemporaryHideIsolate, id);
                }
                catch { }
                if (temporaryVisible == false)
                {
                    hidden = true;
                    reasons.Add("temporary_hide_isolate: Temporary hide/isolate is active and excludes this element.");
                }
            }
            checks["temporary_hide_isolate"] = new { active = temporaryActive, element_visible = temporaryVisible };

            var category = element.Category;
            var categoryCheck = new Dictionary<string, object?>
            {
                ["name"] = category?.Name,
                ["category_type"] = category?.CategoryType.ToString()
            };
            if (category != null)
            {
                bool? categoryHidden = null, parentHidden = null;
                try { categoryHidden = view.GetCategoryHidden(category.Id); } catch { }
                if (category.Parent != null)
                {
                    try { parentHidden = view.GetCategoryHidden(category.Parent.Id); } catch { }
                }
                bool? modelHidden = null, annotationHidden = null, importHidden = null, analyticalHidden = null;
                try
                {
                    modelHidden = view.AreModelCategoriesHidden;
                    annotationHidden = view.AreAnnotationCategoriesHidden;
                    importHidden = view.AreImportCategoriesHidden;
                    analyticalHidden = view.AreAnalyticalModelCategoriesHidden;
                }
                catch { }
                categoryCheck["hidden"] = categoryHidden;
                categoryCheck["parent_name"] = category.Parent?.Name;
                categoryCheck["parent_hidden"] = parentHidden;
                categoryCheck["model_categories_hidden"] = modelHidden;
                categoryCheck["annotation_categories_hidden"] = annotationHidden;
                categoryCheck["import_categories_hidden"] = importHidden;
                categoryCheck["analytical_categories_hidden"] = analyticalHidden;
                if (categoryHidden == true)
                {
                    hidden = true;
                    reasons.Add($"category_hidden: Category '{category.Name}' is hidden in this view.");
                }
                if (parentHidden == true)
                {
                    hidden = true;
                    reasons.Add($"parent_category_hidden: Parent category '{category.Parent!.Name}' is hidden in this view.");
                }
                bool typeHidden = category.CategoryType switch
                {
                    CategoryType.Model => modelHidden == true,
                    CategoryType.Annotation => annotationHidden == true,
                    CategoryType.AnalyticalModel => analyticalHidden == true,
                    _ => false
                };
                if (typeHidden)
                {
                    hidden = true;
                    reasons.Add($"category_type_hidden: {category.CategoryType} categories are hidden in this view.");
                }
                if (element is ImportInstance && importHidden == true)
                {
                    hidden = true;
                    reasons.Add("import_categories_hidden: Import categories are hidden in this view.");
                }
            }
            checks["category"] = categoryCheck;

            var matchedFilters = new List<object>();
            foreach (var (filter, enabled, visible) in filterContext)
            {
                bool matches;
                try
                {
                    matches = FilterMatches(filter, element, category, id);
                }
                catch { matches = false; }
                if (!matches) continue;
                matchedFilters.Add(new
                {
                    filter_id = filter.Id.Value, name = filter.Name,
                    kind = filter is ParameterFilterElement ? "parameter" : "selection",
                    enabled, visible
                });
                if (enabled && !visible)
                {
                    hidden = true;
                    reasons.Add($"filter_hidden: Enabled view filter '{filter.Name}' hides this element.");
                }
            }
            checks["filters"] = matchedFilters.ToArray();

            if (planRange is { } range)
            {
                BoundingBoxXYZ? modelBox = null;
                try { modelBox = element.get_BoundingBox(null); } catch { }
                if (modelBox != null)
                {
                    try
                    {
                        var relation = ViewProjection.ClassifyViewRange(modelBox.Min.Z, modelBox.Max.Z,
                            range.Cut, range.Bottom, range.Top, range.Depth, range.Up);
                        bool inRange = relation is "cut" or "below_cut_above_bottom" or "view_depth" or "above_cut_below_top";
                        checks["view_range"] = new
                        {
                            applies = true, relationship = relation, in_range = inRange,
                            direction = range.Up ? "up" : "down",
                            cut_z_ft = Height(range.Cut), bottom_z_ft = Height(range.Bottom),
                            top_z_ft = Height(range.Top), depth_z_ft = Height(range.Depth),
                            element_min_z_ft = RoundVisual(modelBox.Min.Z),
                            element_max_z_ft = RoundVisual(modelBox.Max.Z)
                        };
                        if (!range.Up && relation == "above_cut_below_top" && inCollector == false)
                            reasons.Add("view_range_above_cut: Above the cut plane. Check category, discipline and plan regions.");
                        if (!inRange)
                        {
                            // Plan regions, underlays and category exceptions can
                            // still show elements outside the main view range.
                            if (inCollector == false) clipped = true;
                            reasons.Add(relation switch
                            {
                                "above_top" => "view_range_above_top: Element lies above the plan view's top clip plane.",
                                "above_depth" => "view_range_above_depth: Element lies above the upward view depth.",
                                "below_cut" => "view_range_below_cut: Element lies below the upward view's primary range.",
                                _ => "view_range_below_depth: Element lies below the plan view's view depth."
                            });
                        }
                    }
                    finally { modelBox.Dispose(); }
                }
                else checks["view_range"] = new { applies = true, relationship = (string?)null, in_range = (bool?)null };
            }
            else if (plan != null)
                checks["view_range"] = new
                {
                    applies = true, relationship = (string?)null, in_range = (bool?)null, errors = plan.Errors,
                    note = "The main range is invalid or unresolved. Read get_view_settings and check the view."
                };
            else checks["view_range"] = null;

            if (crop != null && cropActive)
            {
                bool? intersects = null;
                if (TryLocalBounds(element, view, crop.Transform.Inverse,
                    out double lminX, out double lmaxX, out double lminY, out double lmaxY, out _,
                    view is View3D { IsPerspective: true } ? crop.Max.Z : null))
                {
                    intersects = lmaxX >= crop.Min.X && lminX <= crop.Max.X &&
                        lmaxY >= crop.Min.Y && lminY <= crop.Max.Y;
                    if (intersects == false)
                    {
                        clipped = true;
                        reasons.Add("crop_box_clipped: Element is outside the active crop region.");
                    }
                }
                checks["crop"] = new { active = true, intersects };
            }
            else checks["crop"] = new { active = cropActive, intersects = (bool?)null };

            bool? sectionIntersects = section == null ? null : SectionBoxIntersects(element, section);
            checks["section_box"] = section == null ? null : new { active = true, intersects = sectionIntersects };
            if (sectionIntersects == false)
            {
                clipped = true;
                reasons.Add("section_box_clipped: Element is outside the active 3D section box.");
            }

            if (viewPhaseId != null)
            {
                ElementOnPhaseStatus? phaseStatus = null;
                try { phaseStatus = element.GetPhaseStatus(viewPhaseId); } catch { }
                if (phaseStatus.HasValue)
                {
                    var (presentation, shown) = PhaseDisplay(phaseFilter, phaseStatus.Value);
                    bool? phaseHidden = !shown;
                    checks["phase"] = new Dictionary<string, object?>
                    {
                        ["applies"] = true,
                        ["view_phase_id"] = viewPhaseId.Value,
                        ["view_phase_name"] = doc.GetElement(viewPhaseId)?.Name,
                        ["status"] = phaseStatus.Value.ToString(),
                        ["filter_id"] = phaseFilter?.Id.Value,
                        ["filter_name"] = phaseFilter?.Name,
                        ["presentation"] = presentation?.ToString(),
                        ["hidden"] = phaseHidden
                    };
                    if (phaseHidden == true)
                    {
                        hidden = true;
                        reasons.Add("phase_hidden: " + PhaseReason(element, viewPhaseId, phaseStatus.Value, phaseFilter));
                    }
                }
                else
                {
                    checks["phase"] = new
                    {
                        applies = true, view_phase_id = viewPhaseId.Value,
                        status = (string?)null, hidden = (bool?)null
                    };
                }
            }
            else checks["phase"] = new { applies = false };

            if (worksetTable != null && element.WorksetId != WorksetId.InvalidWorksetId)
            {
                Workset? workset = null;
                try { workset = worksetTable.GetWorkset(element.WorksetId); } catch { }
                WorksetVisibility? worksetVisibility = null;
                try { worksetVisibility = view.GetWorksetVisibility(element.WorksetId); } catch { }
                // Rules for how a given view's rules handle worksets are only
                // meaningful when the workset exists in the table.
                bool worksetHidden = worksetVisibility == WorksetVisibility.Hidden ||
                    (workset != null && !workset.IsOpen);
                checks["workset"] = new Dictionary<string, object?>
                {
                    ["applies"] = true,
                    ["workset_id"] = element.WorksetId.IntegerValue,
                    ["name"] = workset?.Name,
                    ["is_open"] = workset?.IsOpen,
                    ["view_visibility"] = worksetVisibility?.ToString(),
                    ["hidden"] = worksetHidden
                };
                if (worksetHidden)
                {
                    hidden = true;
                    reasons.Add("workset_hidden: Element's workset is hidden in this view or closed.");
                }
            }
            else checks["workset"] = new { applies = false };

            var option = element.DesignOption;
            if (option != null)
            {
                // The option being edited is document state. Each view can
                // display a different option, even when none is being edited.
                checks["design_option"] = new
                {
                    applies = true, element_option_id = option.Id.Value, element_option_name = option.Name,
                    primary = option.IsPrimary, active_option_id = IdValue(activeDesignOption),
                    visible = inCollector == true ? true : (bool?)null
                };
                if (inCollector == false)
                    reasons.Add($"design_option: Check whether this view displays option '{option.Name}'.");
            }
            else
            {
                checks["design_option"] = new
                {
                    applies = false, element_option_id = (long?)null, element_option_name = (string?)null,
                    active_option_id = IdValue(activeDesignOption), visible = true
                };
            }

            checks["occlusion"] = new { @checked = false, method = (string?)null, occluded = false };
            if (checkOcclusion && !hidden && !clipped && inCollector != false)
            {
                void Unverified(string reason, string detail)
                {
                    unverified = true;
                    checks["occlusion"] = new { @checked = false, reason };
                    reasons.Add(detail);
                }
                if (wireframe)
                    checks["occlusion"] = new { @checked = false, reason = "wireframe" };
                else if (view is View3D space3d)
                {
                    if (intersector != null)
                    {
                        var found = FindOccluders3D(doc, element, id, space3d, intersector, maxOccluders,
                            out int clear, out int blocked);
                        foreach (var hit in found)
                            occluders.Add(VisualOccluderInfo(doc, hit.Id, null, hit.Proximity, "ray_cast"));
                        isOccluded = blocked > 0 && clear == 0;
                        checks["occlusion"] = new
                        {
                            @checked = true, method = "ray_cast", candidates = (int?)null, occluded = isOccluded,
                            target_hits = clear, blocked_samples = blocked
                        };
                        if (blocked + clear == 0)
                            Unverified("no_ray_hits", "No sampled ray reached the target or a blocking face. Check the image.");
                        else if (isOccluded)
                            reasons.Add($"Other elements block {blocked} sampled rays. Check the image before editing.");
                        else if (blocked > 0)
                            reasons.Add("Some sampled rays reach the target. Other rays hit a closer surface.");
                    }
                    else Unverified("rays_unavailable", "Cannot trace rays in this view. Check the image.");
                }
                else if ((view is ViewPlan or ViewSection) && orthoBoxes != null && orthoLookup != null &&
                    orthoLookup.TryGetValue(id.Value, out var targetInfo))
                {
                    var family = element as FamilyInstance;
                    var overlap = ViewProjection.Estimate2DOcclusion(orthoBoxes, id.Value,
                        targetInfo.Box, targetInfo.Depth, maxOccluders, family?.Host?.Id.Value, family?.SuperComponent?.Id.Value, token);
                    foreach (var hit in overlap.Hits)
                        occluders.Add(VisualOccluderInfo(doc, hit.Id, hit.Depth, null, "2d_box_estimate", hit.Fraction));
                    isOccluded = overlap.Fraction >= 1 - 1e-9;
                    partialOverlap = !isOccluded && overlap.Total != 0;
                    checks["occlusion"] = new
                    {
                        @checked = true, method = "2d_box_estimate", candidates = orthoBoxes.Count,
                        box_fully_covered = isOccluded, target_depth_ft = RoundVisual(targetInfo.Depth),
                        covered_fraction = CoverageFraction(overlap.Fraction), overlapping = overlap.Total,
                        measured = overlap.Measured, lower_bound = overlap.Measured < overlap.Total,
                        occluders_truncated = overlap.Hits.Length < overlap.Total
                    };
                    if (isOccluded)
                        reasons.Add("Closer bounds cover the target box. Its lines can still show. Use check_drawing=true on this element.");
                    else if (partialOverlap)
                        reasons.Add("Closer bounds overlap part of the target box. Check the drawing.");
                }
                else if (view is ViewPlan or ViewSection)
                    Unverified("no_projected_area", "No measurable target box inside the crop. Check the drawing.");
                else Unverified("unsupported_view", "Cannot estimate occlusion in this view. Check the drawing.");
            }

            string statusSummary;
            if (hidden) statusSummary = "hidden";
            else if (clipped) statusSummary = "clipped";
            else if (inCollector == false)
            {
                statusSummary = "not_in_view";
                reasons.Add("not_in_view: Element is not present in this view's visible element collector.");
            }
            else if (unverified) statusSummary = "unverified";
            else if (isOccluded) statusSummary = view is View3D ? "occluded" : "full_overlap";
            else if (partialOverlap) statusSummary = "partial_overlap";
            else statusSummary = "visible";

            if (checkDrawing && statusSummary is not ("hidden" or "clipped" or "not_in_view"))
            {
                var test = CheckDrawing(ui, view, element, token);
                drawing = test.Report;
                if (!test.LineChanged)
                {
                    if (statusSummary == "visible") statusSummary = "unverified";
                    reasons.Add("Recoloring did not reveal a line. Hiding the element can still affect the detail.");
                }
            }
            Record(element, statusSummary, reasons, checks, occluders);
        }

        var response = Page(args, "elements", matching, i => rows[i - offset], 100, "limit");
        response["checked"] = ids.Length;
        response["status_counts"] = counts;
        response["view_id"] = view.Id.Value;
        response["view_name"] = view.Name;
        response["view_type"] = view.ViewType.ToString();
        response["temporary_isolation"] = temporaryActive;
        if (checkDrawing)
            response["drawing_test"] = drawing ?? new { element_id = ids[0].Value, evidence = "not_tested", note = "Check the visibility reasons first." };
        response["occlusion_note"] = sheet ? "Checks sheet placements only." :
            !checkOcclusion ? "Occlusion was not tested. A visible element can be behind others. Use check_occlusion=true." :
            wireframe ? "Wireframe shows objects through one another. Occlusion was not tested." :
            orthoBoxes != null ? "2D host boxes only. Larger depth_ft is nearer. Full overlap can leave visible lines. Openings, transparency, irregular crops and links are not tested. Confirm in the image." :
            intersector != null ? "Sampled 3D rays only. Confirm in the image." :
            "No occlusion estimate available for this view.";
        return response;
    }
}
