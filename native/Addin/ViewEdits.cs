using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace RevitMCP.Addin;

internal static partial class ModelTools
{
    private static object ViewTypes(Document doc)
    {
        using var collector = new FilteredElementCollector(doc);
        return new
        {
            status = "success",
            types = collector.OfClass(typeof(ViewFamilyType)).Cast<ViewFamilyType>()
                .OrderBy(t => t.ViewFamily).ThenBy(t => t.Id.Value).Select(t => new
                {
                    view_type_id = t.Id.Value, name = ((Element)t).Name, kind = t.ViewFamily.ToString(), template_id = IdValue(t.DefaultTemplateId)
                }).ToArray()
        };
    }

    private static object ViewData(View v, bool includeRange = false, PlanRange? previousRange = null, long? clearedTemplate = null)
    {
        var result = new Dictionary<string, object?>
        {
            ["id"] = v.Id.Value, ["name"] = v.Name, ["view_type"] = v.ViewType.ToString(),
            ["view_type_id"] = IdValue(v.GetTypeId()), ["level_id"] = IdValue(v.GenLevel?.Id),
            ["template_id"] = IdValue(v.ViewTemplateId), ["is_template"] = v.IsTemplate, ["printable"] = v.CanBePrinted,
            ["scale"] = v.Scale
        };
        if (clearedTemplate.HasValue) result["cleared_template_id"] = clearedTemplate.Value;
        AddPlanFamily(result, v);
        if (v.IsTemplate) return result;
        result["title_on_sheet"] = SheetTitle(v);
        result["placement"] = v.GetPlacementOnSheetStatus().ToString();
        if (v is not (View3D or ViewPlan or ViewSection or ViewDrafting)) return result;
#if !REVIT2025
        result["saved_position_id"] = IdValue(v.ViewPositionId);
#endif
        result["display_style"] = v.DisplayStyle.ToString();
        result["detail_level"] = v.DetailLevel.ToString();
        result["hide_annotations"] = v.AreAnnotationCategoriesHidden;
        result["up_axis"] = Point(v.UpDirection);
        result["right_axis"] = Point(v.RightDirection);
        // A reflected plan projects up even when Revit reports a positive Z
        // ViewDirection for both floor and ceiling plans.
        result["look_direction"] = Point(v is ViewPlan plan && PlanDirection(plan) == "up" ? XYZ.BasisZ : -v.ViewDirection);
        result["primary_view_id"] = IdValue(v.GetPrimaryViewId());
        result["dependent_view_ids"] = v.GetDependentViewIds().Select(id => id.Value).ToArray();
        if (v is ViewDrafting) return result;
        if (includeRange && v is ViewPlan)
        {
            result["view_range"] = TryPlanRange(v)?.Describe();
            if (previousRange != null) result["previous_view_range"] = previousRange.Describe();
        }
        result["scope_box_id"] = ScopeId(v);
        if (v.get_Parameter(BuiltInParameter.VIEW_PHASE)?.AsElementId() is { } phaseId &&
            v.Document.GetElement(phaseId) is Phase phase)
        {
            result["phase_id"] = phase.Id.Value;
            result["phase_name"] = phase.Name;
            result["phase_filter_id"] = IdValue(v.get_Parameter(BuiltInParameter.VIEW_PHASE_FILTER)?.AsElementId());
        }
        if (v.get_Parameter(BuiltInParameter.VIEWER_ANNOTATION_CROP_ACTIVE) is { } annotations)
        {
            result["annotation_crop"] = annotations.AsInteger() != 0;
            using var region = v.GetCropRegionShapeManager();
            if (region.CanHaveAnnotationCrop)
                result["annotation_offsets_mm"] = new[] { region.LeftAnnotationCropOffset * PaperMm, region.BottomAnnotationCropOffset * PaperMm,
                    region.RightAnnotationCropOffset * PaperMm, region.TopAnnotationCropOffset * PaperMm };
        }
        result["crop_active"] = v.CropBoxActive;
        result["crop_visible"] = v.CropBoxVisible;
        static object Frame(BoundingBoxXYZ box) => new
        {
            min_local_ft = Point(box.Min), max_local_ft = Point(box.Max),
            origin_ft = Point(box.Transform.Origin), x = Point(box.Transform.BasisX),
            y = Point(box.Transform.BasisY), z = Point(box.Transform.BasisZ)
        };
        if (v.CropBox is { } crop)
        {
            result["crop"] = Frame(crop);
            if (v.CropBoxActive && v.Scale > 0 && v is not View3D { IsPerspective: true })
                result["paper_size_mm"] = new[]
                {
                    Math.Round((crop.Max.X - crop.Min.X) * PaperMm / v.Scale, 2),
                    Math.Round((crop.Max.Y - crop.Min.Y) * PaperMm / v.Scale, 2)
                };
        }
        if (v is View3D space)
        {
            result["locked"] = space.IsLocked;
            result["perspective"] = space.IsPerspective;
            result["eye_ft"] = Point(space.GetOrientation().EyePosition);
            if (space.IsSectionBoxActive) result["section_box"] = Frame(space.GetSectionBox());
        }
        return result;
    }

    private static object Activate(UIDocument ui, JsonElement args)
    {
        var target = ResolveView(ui, args, true);
        if (target is ViewSheet { IsPlaceholder: true }) throw new ArgumentException("A placeholder sheet cannot be opened.");
        if (WorkingView.Current(ui)?.Id != target.Id) ui.ActiveView = target;
        var active = WorkingView.Require(ui);
        if (active.Id != target.Id) throw new InvalidOperationException($"Revit kept view {active.Id.Value} active. To inspect view {target.Id.Value} without switching tabs, pass its view_id to capture_revit_view.");
        return new { status = "success", view = ViewInfo(active) };
    }

    private static ElementId ViewTypeFor(Document doc, JsonElement args, ViewFamily family)
    {
        if (args.TryGetProperty("view_type_id", out _))
        {
            var type = Required<ViewFamilyType>(doc, args, "view_type_id");
            if (type.ViewFamily != family) throw new ArgumentException($"Choose a {family} type from list_view_types.");
            return type.Id;
        }
        using var collector = new FilteredElementCollector(doc);
        return collector.OfClass(typeof(ViewFamilyType)).Cast<ViewFamilyType>().Where(t => t.ViewFamily == family)
            .OrderBy(t => t.Id.Value).FirstOrDefault()?.Id ?? throw new ArgumentException($"No {family} view type in this project.");
    }

    private static XYZ Direction(JsonElement args, bool horizontal)
    {
        var direction = Vector(args.GetProperty("look_direction"));
        if (direction.GetLength() < 1e-8 || (horizontal && Math.Abs(direction.Z) > 1e-8))
            throw new ArgumentException(horizontal ? "Use a nonzero horizontal look_direction." : "Supply a nonzero look_direction.");
        return direction.Normalize();
    }

    private static View CreateView(Document doc, JsonElement args)
    {
        var kind = Text(args, "kind");
        ElementId Type(ViewFamily family) => ViewTypeFor(doc, args, family);
        switch (kind)
        {
            case "floor_plan" or "ceiling_plan" or "structural_plan":
                var family = kind == "floor_plan" ? ViewFamily.FloorPlan :
                    kind == "ceiling_plan" ? ViewFamily.CeilingPlan : ViewFamily.StructuralPlan;
                return ViewPlan.Create(doc, Type(family), Required<Level>(doc, args, "level_id").Id);
            case "3d": return View3D.CreateIsometric(doc, Type(ViewFamily.ThreeDimensional));
            case "drafting": return ViewDrafting.Create(doc, Type(ViewFamily.Drafting));
            case "callout":
                var parent = Required<View>(doc, args, "parent_view_id");
                var calloutType = args.TryGetProperty("view_type_id", out _) ? Required<ViewFamilyType>(doc, args, "view_type_id").Id
                    : ViewTypeFor(doc, args, ViewFamily.Detail);
                if (!ViewSection.IsViewFamilyTypeValidForCallout(doc, calloutType, parent.Id))
                    throw new ArgumentException("Choose a callout type valid for this parent.");
                return ViewSection.CreateCallout(doc, parent.Id, calloutType, Vector(args.GetProperty("corner_a_ft")), Vector(args.GetProperty("corner_b_ft")));
            case "section" or "detail":
                var forward = Direction(args, true);
                var t = Transform.Identity;
                t.Origin = Vector(args.GetProperty("origin_ft"));
                t.BasisZ = forward;
                t.BasisY = XYZ.BasisZ;
                t.BasisX = t.BasisY.CrossProduct(forward);
                double half = args.GetProperty("width_ft").GetDouble() / 2;
                using (var box = new BoundingBoxXYZ
                {
                    Transform = t, Min = new XYZ(-half, 0, 0),
                    Max = new XYZ(half, args.GetProperty("height_ft").GetDouble(), args.GetProperty("depth_ft").GetDouble())
                })
                    return kind == "section" ? ViewSection.CreateSection(doc, Type(ViewFamily.Section), box)
                        : ViewSection.CreateDetail(doc, Type(ViewFamily.Detail), box);
            case "elevation":
                var plan = Required<ViewPlan>(doc, args, "parent_view_id");
                var position = Vector(args.GetProperty("origin_ft"));
                var marker = ElevationMarker.CreateElevationMarker(doc, Type(ViewFamily.Elevation), position, Number(args, "scale", 100));
                var elevation = marker.CreateElevation(doc, plan.Id, 0);
                doc.Regenerate();
                double angle = (-elevation.ViewDirection).AngleOnPlaneTo(Direction(args, true), XYZ.BasisZ);
                if (Math.Abs(angle) > 1e-8)
                    ElementTransformUtils.RotateElement(doc, marker.Id, Line.CreateUnbound(position, XYZ.BasisZ), angle);
                doc.Regenerate();
                return elevation;
            default: throw new ArgumentException("Invalid view kind.");
        }
    }

    private static long? ScopeId(View v) =>
        IdValue(v.get_Parameter(BuiltInParameter.VIEWER_VOLUME_OF_INTEREST_CROP)?.AsElementId());

    private static void SetCrop(View v, JsonElement args)
    {
        bool clear = Flag(args, "clear_scope_box");
        if (args.TryGetProperty("scope_box_id", out var scopeId) || clear)
        {
            if (clear && scopeId.ValueKind != JsonValueKind.Undefined)
                throw new ArgumentException("Use scope_box_id or clear_scope_box=true.");
            var id = clear ? ElementId.InvalidElementId : new ElementId(ParseId(scopeId));
            if (!clear && v.Document.GetElement(id)?.Category?.Id.Value != (long)BuiltInCategory.OST_VolumeOfInterest)
                throw new ArgumentException("Choose a scope box from OST_VolumeOfInterest.");
            if (ScopeId(v) != IdValue(id))
            {
                var parameter = v.get_Parameter(BuiltInParameter.VIEWER_VOLUME_OF_INTEREST_CROP);
                if (parameter is null || parameter.IsReadOnly || !parameter.Set(id))
                    throw new ArgumentException("This view does not support an editable scope box. Check the template.");
                v.Document.Regenerate();
            }
        }
        if (args.TryGetProperty("crop_min_ft", out var low) != args.TryGetProperty("crop_max_ft", out var high))
            throw new ArgumentException("Provide both crop_min_ft and crop_max_ft.");
        if (low.ValueKind != JsonValueKind.Undefined)
        {
            if (args.TryGetProperty("crop_active", out var active) && !active.GetBoolean())
                throw new ArgumentException("A new crop requires crop_active=true.");
            var a = Vector(low);
            var b = Vector(high);
            if (a.X > b.X || a.Y > b.Y || a.Z > b.Z) throw new ArgumentException("Check the order of the crop limits.");
            if (ScopeId(v) != null) throw new ArgumentException("A scope box controls the crop. Use clear_scope_box=true to detach it.");
            using var manager = v.GetCropRegionShapeManager();
            if (manager.ShapeSet || manager.NumberOfSplitRegions > 1) throw new ArgumentException("This view has a shaped or split crop.");
            v.CropBoxActive = true;
            v.Document.Regenerate();
            using var box = v.CropBox ?? throw new InvalidOperationException("The view has no crop box.");
            using var bounds = new BoundingBoxXYZ { Min = a, Max = b };
            FitCrop(v, box, BoxPoints(bounds), 0);
        }
        if (args.TryGetProperty("crop_active", out var enabled)) v.CropBoxActive = enabled.GetBoolean();
        if (args.TryGetProperty("crop_visible", out var visible)) v.CropBoxVisible = visible.GetBoolean();
    }

    private static void AnnotationCrop(View v, bool enabled, double? offset)
    {
        using var shape = v.GetCropRegionShapeManager();
        var active = v.get_Parameter(BuiltInParameter.VIEWER_ANNOTATION_CROP_ACTIVE);
        if (active == null || !shape.CanHaveAnnotationCrop || (enabled && !v.CropBoxActive))
            throw new ArgumentException("Annotation crop requires an active model crop in a compatible view.");
        if ((active.AsInteger() != 0) != enabled && (active.IsReadOnly || !active.Set(enabled ? 1 : 0)))
            throw new ArgumentException("Annotation crop is read-only. Check the view template.");
        if (offset is not { } mm) return;
        if (!enabled) throw new ArgumentException("Set annotation_crop=true with annotation_offset_mm.");
        shape.LeftAnnotationCropOffset = shape.RightAnnotationCropOffset =
            shape.BottomAnnotationCropOffset = shape.TopAnnotationCropOffset = mm / PaperMm;
    }

    private static void Set3D(View v, JsonElement args)
    {
        bool clipping = args.TryGetProperty("section_min_ft", out var low);
        bool clear = Flag(args, "clear_section_box");
        if (clipping != args.TryGetProperty("section_max_ft", out var high) || (clipping && clear))
            throw new ArgumentException("Provide both 3D section limits or clear_section_box=true.");
        bool looking = args.TryGetProperty("look_direction", out _);
        bool position = args.TryGetProperty("eye_ft", out var eye);
        if (!clear && !clipping && !position && !looking) return;
        if (v is not View3D space) throw new ArgumentException("Use 3D settings on a 3D view.");
        if (clear) space.IsSectionBoxActive = false;
        if (clipping)
        {
            var min = Vector(low);
            var max = Vector(high);
            if (min.X >= max.X || min.Y >= max.Y || min.Z >= max.Z) throw new ArgumentException("3D section maximum must exceed the minimum on every axis.");
            using var box = new BoundingBoxXYZ { Min = min, Max = max };
            space.SetSectionBox(box);
            space.IsSectionBoxActive = true;
            var category = new ElementId(BuiltInCategory.OST_SectionBox);
            if (space.CanCategoryBeHidden(category)) space.SetCategoryHidden(category, true);
        }
        if (looking || position)
        {
            if (space.IsLocked) throw new ArgumentException("This 3D view is locked.");
            using var old = space.GetOrientation();
            var direction = looking ? Direction(args, false) : old.ForwardDirection;
            var vertical = Math.Abs(direction.Z) > .999 ? XYZ.BasisY : XYZ.BasisZ;
            var up = (vertical - direction * vertical.DotProduct(direction)).Normalize();
            using var orientation = new ViewOrientation3D(position ? Vector(eye) : old.EyePosition, up, direction);
            space.SetOrientation(orientation);
            space.SaveOrientation();
        }
    }

    private static void ApplyViewSettings(View v, JsonElement args)
    {
        if (args.TryGetProperty("name", out _)) v.Name = Nonblank(args, "name");
        if (Flag(args, "clear_template")) v.ViewTemplateId = ElementId.InvalidElementId;
        if (args.TryGetProperty("template_id", out _))
        {
            var template = Required<View>(v.Document, args, "template_id");
            if (Flag(args, "clear_template") || !template.IsTemplate || !v.IsValidViewTemplate(template.Id))
                throw new ArgumentException("Supply a compatible template_id or clear_template=true.");
            v.ViewTemplateId = template.Id;
        }
        if (args.TryGetProperty("title_on_sheet", out _))
        {
            var title = v.get_Parameter(BuiltInParameter.VIEW_DESCRIPTION);
            if (title == null || title.IsReadOnly || !title.Set(Nonblank(args, "title_on_sheet")))
                throw new ArgumentException($"Title on Sheet is not writable for '{v.Name}'.");
        }
        if (args.TryGetProperty("scale", out var scale)) v.Scale = scale.GetInt32();
        if (Text(args, "detail_level") is string detail) v.DetailLevel = Enum.Parse<ViewDetailLevel>(detail);
        if (Text(args, "display_style") is string style) v.DisplayStyle = Enum.Parse<DisplayStyle>(style);
        if (args.TryGetProperty("hide_annotations", out var hidden)) v.AreAnnotationCategoriesHidden = hidden.GetBoolean();
        if (v is View3D || Text(args, "kind") is not ("section" or "detail" or "elevation")) Set3D(v, args);
        SetCrop(v, args);
        bool offset = args.TryGetProperty("annotation_offset_mm", out var margin);
        if (offset || args.TryGetProperty("annotation_crop", out _))
            AnnotationCrop(v, Flag(args, "annotation_crop", true), offset ? margin.GetDouble() : null);
    }

    private static BimResult EditView(UIDocument ui, string op, JsonElement args)
    {
        var doc = ui.Document;
        var views = new List<View>();
        object? copiedFrom = null;
        if (op == "create_view") views.Add(CreateView(doc, args));
        else if (op == "update_view" && args.TryGetProperty("view_ids", out _))
        {
            if (args.TryGetProperty("name", out _) || args.TryGetProperty("view_id", out _) || args.TryGetProperty("view_name", out _))
                throw new ArgumentException("With view_ids omit name, view_id and view_name.");
            foreach (var id in Ids(args, "view_ids").Distinct())
                views.Add(doc.GetElement(new ElementId(id)) is View { IsTemplate: false } view
                    ? view : throw new ArgumentException($"Missing view {id}."));
        }
        else
        {
            var source = ResolveView(ui, args, true);
            if (op == "duplicate_view")
            {
                var option = Enum.Parse<ViewDuplicateOption>(Text(args, "duplicate_option") ?? "Duplicate");
                if (!source.CanViewBeDuplicated(option)) throw new ArgumentException($"Cannot duplicate this view using {option}.");
                copiedFrom = new { id = source.Id.Value, name = source.Name };
                views.Add((View)doc.GetElement(source.Duplicate(option)));
            }
            else if (op == "create_view_template") views.Add(source.CreateViewTemplate());
            else views.Add(source);
        }
        if (op == "update_view" && args.EnumerateObject().All(p =>
            BimCatalog.PreviewField(p.Name) || p.Name is "view_id" or "view_name" or "view_ids" or "kind"))
            throw new ArgumentException("Include at least one view setting to change.");
        bool editRange = args.TryGetProperty("view_range", out var change);
        bool reportRange = editRange || op is "create_view" or "duplicate_view" ||
            Flag(args, "clear_template") || args.TryGetProperty("template_id", out _);
        var cleared = new Dictionary<long, long?>();
        var previous = new Dictionary<long, PlanRange>();
        var ranges = new Dictionary<long, PlanRange>();
        foreach (var view in views)
        {
            // Capture the original while the old template is still in force.
            if (reportRange && op == "update_view" && TryPlanRange(view) is { } prior)
                previous.Add(view.Id.Value, prior);
            if (Flag(args, "clear_template")) cleared[view.Id.Value] = IdValue(view.ViewTemplateId);
            ApplyViewSettings(view, args);
            if (editRange) ranges[view.Id.Value] = SetPlanRange(view, change);
        }
        object Read()
        {
            foreach (var v in views)
            {
                if (ranges.TryGetValue(v.Id.Value, out var range)) range.Verify((ViewPlan)v);
                if (args.TryGetProperty("title_on_sheet", out _) && SheetTitle(v) != Nonblank(args, "title_on_sheet"))
                    throw new InvalidOperationException($"Title on Sheet changed on '{v.Name}'. Check later steps.");
                if ((args.TryGetProperty("scale", out var scale) && v.Scale != scale.GetInt32())
                    || (Text(args, "detail_level") is string detail && v.DetailLevel.ToString() != detail)
                    || (Text(args, "display_style") is string style && v.DisplayStyle.ToString() != style)
                    || (Flag(args, "clear_template") && v.ViewTemplateId != ElementId.InvalidElementId)
                    || (Flag(args, "clear_scope_box") && ScopeId(v) != null)
                    || (args.TryGetProperty("scope_box_id", out var scope) && ScopeId(v) != ParseId(scope))
                    || (args.TryGetProperty("hide_annotations", out var hidden) && hidden.GetBoolean() != v.AreAnnotationCategoriesHidden)
                    || (args.TryGetProperty("crop_visible", out var visible) && visible.GetBoolean() != v.CropBoxVisible)
                    || (args.TryGetProperty("crop_active", out var active) && active.GetBoolean() != v.CropBoxActive)
                    || (args.TryGetProperty("template_id", out var id) && v.ViewTemplateId.Value != ParseId(id))
                    || (args.TryGetProperty("look_direction", out _) && (-v.ViewDirection).DotProduct(Direction(args, false)) < .9999))
                    throw new InvalidOperationException($"Revit did not retain the requested settings of {v.Name}. Check template controls or orientation.");
            }
            var settings = views.Select(v => ViewData(v, reportRange, previous.GetValueOrDefault(v.Id.Value), cleared.GetValueOrDefault(v.Id.Value))).ToArray();
            if (copiedFrom != null) return new { copied_from = copiedFrom, views = settings };
            return new { views = settings };
        }
        return new(Read, ViewId: views[0].Id, ResultIds: views.Select(e => e.Id).ToArray());
    }

    private static readonly int[] ImperialStandardScales = [1, 2, 4, 8, 12, 16, 24, 32, 48, 64, 96, 128, 192, 240, 384, 480, 600, 960, 1200];
    private static readonly int[] MetricStandardScales = [1, 2, 5, 10, 20, 25, 50, 75, 100, 150, 200, 250, 500, 1000, 2000, 5000];

    private static BimResult FitViewCrop(UIDocument ui, BimSession session, JsonElement args, CancellationToken token)
    {
        var doc = ui.Document;
        var v = ResolveView(ui, args);
        if (v is not (ViewPlan or ViewSection or View3D) || v is View3D { IsPerspective: true })
            throw new ArgumentException("fit_view_crop supports floor/ceiling/structural plans, sections, elevations, callouts and orthographic 3D views.");

        if (Flag(args, "clear_scope_box") && ScopeId(v) != null)
        {
            var parameter = v.get_Parameter(BuiltInParameter.VIEWER_VOLUME_OF_INTEREST_CROP);
            if (parameter is null || parameter.IsReadOnly || !parameter.Set(ElementId.InvalidElementId))
                throw new ArgumentException("This view does not support clearing its scope box. Check the template.");
            doc.Regenerate();
        }
        if (ScopeId(v) != null)
            throw new ArgumentException("A scope box controls the crop. Use clear_scope_box=true to detach it.");
        bool isDependent = v.GetPrimaryViewId() != ElementId.InvalidElementId;
        if ((isDependent || v.IsCallout) && !Flag(args, "allow_dependent_or_callout"))
            throw new ArgumentException($"View '{v.Name}' is a {(isDependent ? "dependent view" : "callout")}. Refitting its crop can alter partial plan boundaries or parent callout graphics. Supply allow_dependent_or_callout=true to proceed explicitly.");
        using (var manager = v.GetCropRegionShapeManager())
        {
            if (manager.ShapeSet || manager.NumberOfSplitRegions > 1)
                throw new ArgumentException("This view has a shaped or split crop.");
        }

        double marginFt = args.TryGetProperty("margin_ft", out var margin) ? margin.GetDouble() : 2.0;
        int previousScale = v.Scale;
        bool wasActive = v.CropBoxActive;

        BoundingBoxXYZ? initialCrop = v.CropBox;
        if (initialCrop == null)
        {
            v.CropBoxActive = true;
            doc.Regenerate();
            initialCrop = v.CropBox ?? throw new InvalidOperationException("The view has no crop box.");
        }
        Transform cropTransform;
        double origMinZ, origMaxZ;
        using (initialCrop)
        {
            cropTransform = initialCrop.Transform;
            origMinZ = initialCrop.Min.Z;
            origMaxZ = initialCrop.Max.Z;
        }
        var inverse = cropTransform.Inverse;

        bool explicitTargets = args.TryGetProperty("element_ids", out _) || args.TryGetProperty("result_handle", out _);
        List<Element> targets = [];
        if (explicitTargets)
        {
            var ids = session.Resolve(ui, args, token, 5000);
            if (ids.Length == 0) throw new ArgumentException("The target element set is empty.");
            foreach (var id in ids)
            {
                token.ThrowIfCancellationRequested();
                targets.Add(doc.GetElement(id) ?? throw new ArgumentException($"Element {id.Value} was not found."));
            }
        }
        else
        {
            if (wasActive)
            {
                v.CropBoxActive = false;
                doc.Regenerate();
            }
            if (!FilteredElementCollector.IsViewValidForElementIteration(doc, v.Id))
                throw new ArgumentException($"Cannot collect elements in '{v.Name}'.");
            var categoryIds = Names(args, "category_names").Select(n => CategoryId(doc, n)).ToHashSet();
            using var collector = new FilteredElementCollector(doc, v.Id);
            collector.WhereElementIsNotElementType();
            if (categoryIds.Count > 0) collector.WherePasses(new ElementMulticategoryFilter(categoryIds.ToArray()));
            foreach (Element element in collector)
            {
                token.ThrowIfCancellationRequested();
                if (categoryIds.Count > 0)
                {
                    if (element.Category != null && categoryIds.Contains(element.Category.Id)) targets.Add(element);
                    continue;
                }
                if (element.ViewSpecific || element is BasePoint or DatumPlane or ReferencePlane or View or RevitLinkInstance) continue;
                if (element.Category is not { CategoryType: CategoryType.Model } category) continue;
                if (NonSolidCategories.Contains(category.BuiltInCategory)) continue;
                if (category.BuiltInCategory is BuiltInCategory.OST_RvtLinks or BuiltInCategory.OST_Topography or BuiltInCategory.OST_Toposolid) continue;
                targets.Add(element);
            }
        }

        BoundingBoxXYZ? sectionBox = v is View3D { IsSectionBoxActive: true } view3d ? ViewSectionBox(view3d) : null;
        using var sectionGuard = sectionBox;
        var sectionInverse = sectionBox?.Transform.Inverse;

        double minX = double.PositiveInfinity, maxX = double.NegativeInfinity;
        double minY = double.PositiveInfinity, maxY = double.NegativeInfinity;
        int fittedCount = 0;

        foreach (var element in targets)
        {
            token.ThrowIfCancellationRequested();
            BoundingBoxXYZ? box = null;
            try { box = element.get_BoundingBox(null) ?? element.get_BoundingBox(v); } catch { }
            if (box == null) continue;
            using (box)
            {
                IEnumerable<XYZ> worldPoints = BoxPoints(box);
                if (sectionBox != null && sectionInverse != null)
                {
                    double sx0 = double.PositiveInfinity, sx1 = double.NegativeInfinity;
                    double sy0 = double.PositiveInfinity, sy1 = double.NegativeInfinity;
                    double sz0 = double.PositiveInfinity, sz1 = double.NegativeInfinity;
                    foreach (var pt in worldPoints)
                    {
                        var sp = sectionInverse.OfPoint(pt);
                        sx0 = Math.Min(sx0, sp.X); sx1 = Math.Max(sx1, sp.X);
                        sy0 = Math.Min(sy0, sp.Y); sy1 = Math.Max(sy1, sp.Y);
                        sz0 = Math.Min(sz0, sp.Z); sz1 = Math.Max(sz1, sp.Z);
                    }
                    sx0 = Math.Max(sx0, sectionBox.Min.X); sx1 = Math.Min(sx1, sectionBox.Max.X);
                    sy0 = Math.Max(sy0, sectionBox.Min.Y); sy1 = Math.Min(sy1, sectionBox.Max.Y);
                    sz0 = Math.Max(sz0, sectionBox.Min.Z); sz1 = Math.Min(sz1, sectionBox.Max.Z);
                    if (sx0 > sx1 || sy0 > sy1 || sz0 > sz1) continue;
                    var clipped = new List<XYZ>(8);
                    foreach (var x in new[] { sx0, sx1 })
                    foreach (var y in new[] { sy0, sy1 })
                    foreach (var z in new[] { sz0, sz1 })
                        clipped.Add(sectionBox.Transform.OfPoint(new XYZ(x, y, z)));
                    worldPoints = clipped;
                }
                bool added = false;
                foreach (var pt in worldPoints)
                {
                    var local = inverse.OfPoint(pt);
                    if (!double.IsFinite(local.X) || !double.IsFinite(local.Y)) continue;
                    minX = Math.Min(minX, local.X); maxX = Math.Max(maxX, local.X);
                    minY = Math.Min(minY, local.Y); maxY = Math.Max(maxY, local.Y);
                    added = true;
                }
                if (added) fittedCount++;
            }
        }

        if (fittedCount == 0 || !double.IsFinite(minX) || !double.IsFinite(minY))
            throw new ArgumentException($"No visible bounded model elements found to crop in '{v.Name}'. Supply explicit element_ids or check visibility.");

        double cropMinX = minX - marginFt, cropMaxX = maxX + marginFt;
        double cropMinY = minY - marginFt, cropMaxY = maxY + marginFt;
        if (cropMaxX - cropMinX <= 0.001 || cropMaxY - cropMinY <= 0.001)
            throw new ArgumentException("Computed crop projects to a line or point. Increase margin_ft or check targets.");

        v.CropBoxActive = true;
        doc.Regenerate();
        using (var crop = v.CropBox ?? throw new InvalidOperationException("The view has no crop box."))
        {
            crop.Min = new XYZ(cropMinX, cropMinY, origMinZ);
            crop.Max = new XYZ(cropMaxX, cropMaxY, origMaxZ);
            v.CropBox = crop;
        }
        if (args.TryGetProperty("crop_visible", out var vis)) v.CropBoxVisible = vis.GetBoolean();

        bool hasAnnotationCrop = args.TryGetProperty("annotation_crop", out var annCrop);
        bool hasAnnotationOffset = args.TryGetProperty("annotation_offset_mm", out var annOff);
        if (hasAnnotationCrop || hasAnnotationOffset)
        {
            AnnotationCrop(v, hasAnnotationCrop ? annCrop.GetBoolean() : true, hasAnnotationOffset ? annOff.GetDouble() : null);
        }
        else
        {
            using var shape = v.GetCropRegionShapeManager();
            var param = v.get_Parameter(BuiltInParameter.VIEWER_ANNOTATION_CROP_ACTIVE);
            if (param is { IsReadOnly: false } && shape.CanHaveAnnotationCrop && param.AsInteger() == 0)
                param.Set(1);
        }

        int? targetScale = null;
        if (args.TryGetProperty("target_paper_mm", out var targetPaper))
        {
            double targetW = targetPaper[0].GetDouble(), targetH = targetPaper[1].GetDouble();
            double modelW = (cropMaxX - cropMinX) * PaperMm;
            double modelH = (cropMaxY - cropMinY) * PaperMm;
            double minScale = Math.Max(modelW / targetW, modelH / targetH);
            if (args.TryGetProperty("allowed_scales", out var customScales))
            {
                var ladder = customScales.EnumerateArray().Select(s => s.GetInt32()).Distinct().Order().ToArray();
                int chosen = ladder.FirstOrDefault(s => s >= minScale - 1e-6);
                if (chosen <= 0)
                    throw new ArgumentException($"No allowed scale fits {modelW:0.#} x {modelH:0.#} mm inside {targetW:0.#} x {targetH:0.#} mm (need scale >= 1:{Math.Ceiling(minScale):0}).");
                targetScale = chosen;
            }
            else
            {
                var ladder = doc.DisplayUnitSystem == Autodesk.Revit.DB.DisplayUnit.IMPERIAL ? ImperialStandardScales : MetricStandardScales;
                int chosen = ladder.FirstOrDefault(s => s >= minScale - 1e-6);
                targetScale = chosen > 0 ? chosen : Math.Clamp((int)Math.Ceiling(minScale), 1, 24000);
            }
            v.Scale = targetScale.Value;
        }
        doc.Regenerate();

        static bool ClipSegment2D(double x0, double y0, double x1, double y1,
            double rx0, double ry0, double rx1, double ry1, out double t0, out double t1)
        {
            t0 = 0; t1 = 1;
            double dx = x1 - x0, dy = y1 - y0;
            bool Clip(double p, double q, ref double a, ref double b)
            {
                if (Math.Abs(p) < 1e-12) return q >= 0;
                double r = q / p;
                if (p < 0) { if (r > b) return false; if (r > a) a = r; }
                else { if (r < a) return false; if (r < b) b = r; }
                return true;
            }
            return Clip(-dx, x0 - rx0, ref t0, ref t1)
                && Clip(dx, rx1 - x0, ref t0, ref t1)
                && Clip(-dy, y0 - ry0, ref t0, ref t1)
                && Clip(dy, ry1 - y0, ref t0, ref t1)
                && t1 > t0;
        }

        var trimmedDatumIds = new HashSet<long>();
        List<(Element Element, double OverflowMm)> FindOverflowElements()
        {
            var found = new List<(Element, double)>();
            if (v.Scale <= 0 || !FilteredElementCollector.IsViewValidForElementIteration(doc, v.Id)) return found;
            using var currentCrop = v.CropBox;
            if (currentCrop == null) return found;
            var curInv = currentCrop.Transform.Inverse;
            double cMinX = currentCrop.Min.X, cMaxX = currentCrop.Max.X;
            double cMinY = currentCrop.Min.Y, cMaxY = currentCrop.Max.Y;
            double annPadMm = 0;
            if (v.get_Parameter(BuiltInParameter.VIEWER_ANNOTATION_CROP_ACTIVE)?.AsInteger() == 1)
            {
                using var shape = v.GetCropRegionShapeManager();
                if (shape.CanHaveAnnotationCrop)
                    annPadMm = Math.Max(Math.Max(shape.LeftAnnotationCropOffset, shape.RightAnnotationCropOffset),
                        Math.Max(shape.BottomAnnotationCropOffset, shape.TopAnnotationCropOffset)) * PaperMm;
            }
            double thresholdMm = annPadMm + 5.0;
            using var viewCollector = new FilteredElementCollector(doc, v.Id);
            foreach (Element e in viewCollector.WhereElementIsNotElementType())
            {
                token.ThrowIfCancellationRequested();
                if (e is View or SpatialElement) continue;
                var cat = e.Category;
                if (cat?.BuiltInCategory is BuiltInCategory.OST_Cameras or BuiltInCategory.OST_SectionBox) continue;
                bool isNonModel = e is ReferencePlane or DatumPlane
                    || cat?.CategoryType == CategoryType.Annotation
                    || (cat != null && NonSolidCategories.Contains(cat.BuiltInCategory));
                if (!isNonModel) continue;
                BoundingBoxXYZ? b = null;
                try { b = e.get_BoundingBox(v); } catch { }
                if (b == null) continue;
                using (b)
                {
                    double ex0 = double.PositiveInfinity, ex1 = double.NegativeInfinity;
                    double ey0 = double.PositiveInfinity, ey1 = double.NegativeInfinity;
                    // Revit can return the original 3D box after trimming
                    // a grid. Recheck its actual endpoints in this drawing.
                    IEnumerable<XYZ> points = BoxPoints(b);
                    if (e is DatumPlane datum && trimmedDatumIds.Contains(e.Id.Value) &&
                        datum.GetCurvesInView(DatumExtentType.ViewSpecific, v) is [Line line])
                        points = [line.GetEndPoint(0), line.GetEndPoint(1)];
                    foreach (var pt in points)
                    {
                        var lp = curInv.OfPoint(pt);
                        if (!double.IsFinite(lp.X) || !double.IsFinite(lp.Y)) continue;
                        ex0 = Math.Min(ex0, lp.X); ex1 = Math.Max(ex1, lp.X);
                        ey0 = Math.Min(ey0, lp.Y); ey1 = Math.Max(ey1, lp.Y);
                    }
                    if (!double.IsFinite(ex0)) continue;
                    double overFt = Math.Max(Math.Max(cMinX - ex0, ex1 - cMaxX), Math.Max(cMinY - ey0, ey1 - cMaxY));
                    double overMm = overFt * PaperMm / v.Scale;
                    if (overMm > thresholdMm) found.Add((e, overMm));
                }
            }
            found.Sort((a, b) => b.Item2.CompareTo(a.Item2));
            return found;
        }

        var hiddenOverflowIds = new List<long>();
        if (Flag(args, "hide_overflow_annotations"))
        {
            var initialOverflow = FindOverflowElements();
            if (initialOverflow.Count > 0)
            {
                using var currentCrop = v.CropBox;
                var curInv = currentCrop!.Transform.Inverse;
                double datumPadFt = Math.Max(1.0, 4.0 * v.Scale / PaperMm);
                double rx0 = currentCrop.Min.X - datumPadFt, rx1 = currentCrop.Max.X + datumPadFt;
                double ry0 = currentCrop.Min.Y - datumPadFt, ry1 = currentCrop.Max.Y + datumPadFt;
                var toHide = new List<ElementId>();
                foreach (var (element, _) in initialOverflow)
                {
                    token.ThrowIfCancellationRequested();
                    if (element is Grid or Level)
                    {
                        var datum = (DatumPlane)element;
                        bool trimmed = false;
                        try
                        {
                            if (datum.CanBeVisibleInView(v))
                            {
                                var curves = datum.GetCurvesInView(DatumExtentType.ViewSpecific, v);
                                if (curves.Count == 0) curves = datum.GetCurvesInView(DatumExtentType.Model, v);
                                if (curves.Count == 1 && curves[0] is Line line)
                                {
                                    var l0 = curInv.OfPoint(line.GetEndPoint(0));
                                    var l1 = curInv.OfPoint(line.GetEndPoint(1));
                                    if (ClipSegment2D(l0.X, l0.Y, l1.X, l1.Y, rx0, ry0, rx1, ry1, out double t0, out double t1) &&
                                        (t0 > 1e-4 || t1 < 1 - 1e-4))
                                    {
                                        var q0 = line.Evaluate(t0, true);
                                        var q1 = line.Evaluate(t1, true);
                                        if (q0.DistanceTo(q1) > ModelTolerance)
                                        {
                                            using var sub = new SubTransaction(doc);
                                            sub.Start();
                                            try
                                            {
                                                datum.SetDatumExtentType(DatumEnds.End0, v, DatumExtentType.ViewSpecific);
                                                datum.SetDatumExtentType(DatumEnds.End1, v, DatumExtentType.ViewSpecific);
                                                datum.SetCurveInView(DatumExtentType.ViewSpecific, v, Line.CreateBound(q0, q1));
                                                sub.Commit();
                                                trimmedDatumIds.Add(datum.Id.Value);
                                                trimmed = true;
                                            }
                                            catch
                                            {
                                                if (sub.GetStatus() == TransactionStatus.Started) sub.RollBack();
                                                throw;
                                            }
                                        }
                                    }
                                }
                            }
                        }
                        catch (Exception e) when (RecoverableReadError(e)) { }
                        if (!trimmed && element.CanBeHidden(v)) toHide.Add(element.Id);
                    }
                    else if (element.CanBeHidden(v))
                    {
                        toHide.Add(element.Id);
                    }
                }
                if (toHide.Count > 0)
                {
                    v.HideElements(toHide);
                    hiddenOverflowIds.AddRange(toHide.Select(id => id.Value));
                }
                if (trimmedDatumIds.Count > 0 || hiddenOverflowIds.Count > 0)
                    doc.Regenerate();
            }
        }

        string? scopeBlock = null;
        object Read()
        {
            if (!v.CropBoxActive || (targetScale.HasValue && v.Scale != targetScale.Value) ||
                (args.TryGetProperty("crop_visible", out var expectedVis) && v.CropBoxVisible != expectedVis.GetBoolean()))
                throw new InvalidOperationException($"Revit did not retain the fitted crop or scale on {v.Name}. Check template controls.");
            using (var actualCrop = v.CropBox ?? throw new InvalidOperationException($"View '{v.Name}' lost its crop box after refit."))
            {
                if (Math.Abs(actualCrop.Min.X - cropMinX) > 0.05 || Math.Abs(actualCrop.Max.X - cropMaxX) > 0.05 ||
                    Math.Abs(actualCrop.Min.Y - cropMinY) > 0.05 || Math.Abs(actualCrop.Max.Y - cropMaxY) > 0.05)
                    throw new InvalidOperationException($"Revit did not retain the fitted crop extents on '{v.Name}'. Check scope boxes or view templates.");
            }
            var remainingOverflow = FindOverflowElements();
            var report = explicitTargets
                ? GraphicsScope(doc, v, targets.Select(e => e.Id).ToArray(), isolate: false)
                : new Dictionary<string, object?>();
            if (explicitTargets)
            {
                // A model box can be fitted on a completely different storey.
                // Check the final view after all workflow steps have run.
                report["unfitted_count"] = targets.Count - fittedCount;
                if (report.GetValueOrDefault("in_view_count") is not int n || n == 0)
                {
                    if (Flag(args, "allow_empty_crop")) report["allow_empty_crop"] = true;
                    else scopeBlock = $"Could not confirm any of the {targets.Count} crop targets in '{v.Name}'. " +
                        "Check the source view, view range and filters. Use allow_empty_crop only to match extents across views.";
                }
            }
            report["view"] = ViewData(v);
            report["fitted_element_count"] = fittedCount;
            report["margin_ft"] = marginFt;
            report["previous_scale"] = previousScale;
            report["scale"] = v.Scale;
            report["trimmed_datum_ids"] = trimmedDatumIds.ToArray();
            report["hidden_overflow_ids"] = hiddenOverflowIds.ToArray();
            if (hiddenOverflowIds.Count > 0)
                report["hidden_overflow"] = hiddenOverflowIds.Take(20).Select(id =>
                {
                    var item = doc.GetElement(new ElementId(id));
                    return new { element_id = id, category = item?.Category?.Name, name = item?.Name };
                }).ToArray();
            report["overflow_count"] = remainingOverflow.Count;
            report["overflow_elements"] = remainingOverflow.Take(20).Select(item => new
            {
                element_id = item.Element.Id.Value, name = item.Element.Name, category = item.Element.Category?.Name,
                category_key = item.Element.Category?.BuiltInCategory.ToString(), overflow_mm = Math.Round(item.OverflowMm, 1)
            }).ToArray();
            return report;
        }
        return new(Read, ViewId: v.Id, ResultIds: [v.Id], CheckScope: () => scopeBlock);
    }
}
