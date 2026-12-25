using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Autodesk.Revit.UI;

namespace RevitMCP.Addin;

internal static partial class ModelTools
{
    private static object AnnotationTypes(Document doc, JsonElement args)
    {
        string? kind = Text(args, "kind"), name = Text(args, "name_contains");
        var category = Text(args, "category_name") is { } choice ? CategoryId(doc, choice) : null;
        var types = new List<(Element Item, string Kind, string? Family)>();
        using var collector = new FilteredElementCollector(doc);
        foreach (var type in collector.WhereElementIsElementType().OfType<ElementType>())
        {
            string? key = type switch
            {
                TextNoteType => "text", DimensionType { StyleType: DimensionStyleType.Linear } => "linear_dimension",
                FamilySymbol { Category.IsTagCategory: true } => "tag", _ => null
            };
            if (key != null) types.Add((type, key, type.FamilyName));
        }
        var lines = Category.GetCategory(doc, BuiltInCategory.OST_Lines);
        if (lines != null)
            foreach (Category line in lines.SubCategories)
                if (line.GetGraphicsStyle(GraphicsStyleType.Projection) is { } style)
                    types.Add((style, "line_style", null));
        var keep = types.Where(p => (kind == null || p.Kind == kind) && (category == null || p.Item.Category?.Id == category)
            && (Contains(p.Item.Name, name) || Contains(p.Family, name))).OrderBy(p => p.Kind).ThenBy(p => p.Item.Id.Value).ToArray();
        return Page(args, "types", keep, p => new
        {
            id = p.Item.Id.Value, kind = p.Kind, family = p.Family, name = p.Item.Name, category = p.Item.Category?.Name
        });
    }

    private static string? AnnotationKind(Element element) => element switch
    {
        SpatialElementTag or IndependentTag => "tag", TextNote => "text", Dimension => "dimension", DetailCurve => "detail_line", _ => null
    };

    // Revit can store annotations drawn in a dependent view on its parent.
    // Keep the view-specific collector for crop and visibility checks.
    private static FilteredElementCollector DrawingItems(FilteredElementCollector items, View view)
    {
        var parent = view.GetPrimaryViewId();
        if (parent == ElementId.InvalidElementId) return items.OwnedByView(view.Id);
        using var own = new ElementOwnerViewFilter(view.Id);
        using var inherited = new ElementOwnerViewFilter(parent);
        using var either = new LogicalOrFilter(own, inherited);
        return items.WherePasses(either);
    }

    private static long[] TagTargets(Element tag, long? linkId = null) => tag switch
    {
        _ when linkId != null => LinkedTagTargets(tag).Where(t => t.link_instance_id == linkId).Select(t => t.linked_element_id).ToArray(),
        IndependentTag t => t.GetTaggedLocalElementIds().Where(id => id != ElementId.InvalidElementId).Select(id => id.Value).Order().ToArray(),
        RoomTag room when IdValue(room.TaggedLocalRoomId) is { } id => [id],
        AreaTag area when area.Area is { } a => [a.Id.Value],
        Autodesk.Revit.DB.Mechanical.SpaceTag space when space.Space is { } sp => [sp.Id.Value],
        _ => []
    };

    private sealed record LinkedTarget(long link_instance_id, long linked_element_id);

    private static IEnumerable<LinkedTarget> LinkedTagTargets(Element tag)
    {
        IEnumerable<LinkElementId> targets = tag switch
        {
            IndependentTag t => t.GetTaggedElementIds(),
            RoomTag room when room.TaggedRoomId is { } id => [id],
            _ => []
        };
        foreach (var id in targets)
            if (IdValue(id.LinkInstanceId) is { } link && IdValue(id.LinkedElementId) is { } target)
                yield return new LinkedTarget(link, target);
    }

    internal static string? SafeTagText(Element tag)
    {
        try
        {
            return tag switch
            {
                SpatialElementTag s => s.TagText,
                IndependentTag t =>
#if !REVIT2025
                    t.HasTagText() ? t.TagText : null,
#else
                    t.TagText,
#endif
                _ => null
            };
        }
        catch (Exception e) when (RecoverableReadError(e)) { return null; }
    }

    private static double?[] DimensionValues(Dimension d) => d.NumberOfSegments == 0 ?
        [d.Value] : d.Segments.Cast<DimensionSegment>().Select(s => s.Value).ToArray();

    private static Dictionary<string, object?> AnnotationData(Element element)
    {
        var data = new Dictionary<string, object?>
        {
            ["id"] = element.Id.Value, ["kind"] = AnnotationKind(element), ["category"] = element.Category?.Name,
            ["view_id"] = element.OwnerViewId.Value, ["type_id"] = IdValue(element.GetTypeId())
        };
        void Tag(string? text, XYZ position, bool leader, bool orphaned)
        {
            data["element_ids"] = TagTargets(element);
            var linked = LinkedTagTargets(element).ToArray();
            if (linked.Length > 0) data["linked_targets"] = linked;
            data["text"] = text;
            data["point_ft"] = Point(position);
            data["has_leader"] = leader;
            data["orphaned"] = orphaned;
        }
        switch (element)
        {
            case SpatialElementTag s:
                Tag(SafeTagText(s), s.TagHeadPosition, s.HasLeader, s.IsOrphaned);
                data["orientation"] = s.TagOrientation == SpatialElementTagOrientation.Model ? "Model" : s.TagOrientation.ToString();
                data["rotation_degrees"] = Math.Round(s.RotationAngle * 180.0 / Math.PI, 4);
                data["has_elbow"] = s.HasLeader && s.HasElbow;
                if (s.HasLeader)
                {
                    try { data["leader_end_ft"] = Point(s.LeaderEnd); } catch (Exception e) when (RecoverableReadError(e)) { }
                    if (s.HasElbow)
                    {
                        try { data["leader_elbow_ft"] = Point(s.LeaderElbow); } catch (Exception e) when (RecoverableReadError(e)) { }
                    }
                }
                break;
            case IndependentTag t:
                Tag(SafeTagText(t), t.TagHeadPosition, t.HasLeader, t.IsOrphaned);
                data["orientation"] = t.TagOrientation == TagOrientation.AnyModelDirection ? "Model" : t.TagOrientation.ToString();
                data["rotation_degrees"] = Math.Round(t.RotationAngle * 180.0 / Math.PI, 4);
                data["leader_end_condition"] = t.HasLeader ? t.LeaderEndCondition.ToString() : null;
                IList<Reference> refs;
                try { refs = t.GetTaggedReferences(); }
                catch (Exception e) when (RecoverableReadError(e))
                {
                    data["references_available"] = false;
                    break;
                }
                data["is_multi_reference"] = refs.Count > 1;
                if (t.HasLeader && refs.Count == 1)
                {
                    var onlyRef = refs[0];
                    try
                    {
                        bool hasElbow = t.HasLeaderElbow(onlyRef);
                        data["has_elbow"] = hasElbow;
                        if (hasElbow) data["leader_elbow_ft"] = Point(t.GetLeaderElbow(onlyRef));
                        if (t.LeaderEndCondition == LeaderEndCondition.Free)
                            data["leader_end_ft"] = Point(t.GetLeaderEnd(onlyRef));
                    }
                    catch (Exception e) when (RecoverableReadError(e)) { }
                }
                break;
            case Dimension d:
                data["style"] = d.DimensionType.StyleType.ToString();
                data["references_available"] = d.AreReferencesAvailable;
                if (!d.AreReferencesAvailable)
                    data["reference_note"] = "Revit could not resolve references now. Recheck after opening or capturing this view.";
                data["element_ids"] = d.References?.Cast<Reference>().Select(r => r.ElementId.Value).ToArray();
                if (d.DimensionType.StyleType is DimensionStyleType.Linear or DimensionStyleType.LinearFixed)
                    data["values_ft"] = DimensionValues(d);
                data["display"] = d.NumberOfSegments == 0 ? new[] { d.ValueString } :
                    d.Segments.Cast<DimensionSegment>().Select(s => s.ValueString).ToArray();
                break;
            case TextNote note:
                data["text"] = note.Text.TrimEnd('\r', '\n');
                data["point_ft"] = Point(note.Coord);
                data["width_mm"] = note.Width * PaperMm;
                break;
            case DetailCurve line:
                data["curve_ft"] = CurveInfo(line.GeometryCurve);
                data["line_style_id"] = IdValue(line.LineStyle?.Id);
                break;
        }
        return data;
    }

    private static object Annotations(View view, BimSession session, JsonElement args, CancellationToken token)
    {
        var kind = Text(args, "kind");
        long? linkId = args.TryGetProperty("link_instance_id", out _)
            ? Required<RevitLinkInstance>(view.Document, args, "link_instance_id").Id.Value : null;
        HashSet<long>? targets = linkId != null ? Ids(args, "linked_element_ids").ToHashSet()
            : args.TryGetProperty("result_handle", out var handle)
            ? session.ResolveSet(handle, token).Select(id => id.Value).ToHashSet()
            : args.TryGetProperty("target_ids", out _) ? Ids(args, "target_ids").ToHashSet() : null;
        var tagType = RequestedTagType(view.Document, args);
        bool includeHidden = Flag(args, "include_hidden");
        int unresolved = 0;
        bool Match(Element element)
        {
            token.ThrowIfCancellationRequested();
            if (AnnotationKind(element) is not { } k || kind != null && k != kind) return false;
            if (tagType != null && tagType.Id != element.GetTypeId()) return false;
            if (targets == null) return true;
            if (k == "tag") return TagTargets(element, linkId).Any(targets.Contains);
            if (linkId != null || element is not Dimension dimension) return false;
            if (!dimension.AreReferencesAvailable || dimension.References is not { } references)
            {
                unresolved++;
                return false;
            }
            return references.Cast<Reference>().Any(r => r.LinkedElementId == ElementId.InvalidElementId &&
                targets.Contains(r.ElementId.Value));
        }
        var shown = includeHidden ? VisibleDrawingItems(view) : null;
        using var collector = includeHidden ? new FilteredElementCollector(view.Document)
            : new FilteredElementCollector(view.Document, view.Id);
        var results = DrawingItems(collector, view).WhereElementIsNotElementType()
            .Where(Match).OrderBy(e => e.Id.Value).ToArray();
        var page = Page(args, "annotations", results, item =>
        {
            var data = AnnotationData(item);
            if (shown != null)
            {
                data["in_view_collection"] = shown.Contains(item.Id);
                data["hidden_in_view"] = item.IsHidden(view) || item.Category is { } category && view.GetCategoryHidden(category.Id);
            }
            return data;
        });
        if (IdValue(view.GetPrimaryViewId()) is long primary) page["primary_view_id"] = primary;
        if (unresolved > 0) page["unresolved_dimensions"] = unresolved;
        return page;
    }

    private static XYZ InView(View view, XYZ point)
    {
        if (view is ViewPlan plan) return new XYZ(point.X, point.Y, plan.GenLevel?.ProjectElevation ?? point.Z);
        if (view is ViewSheet) return new XYZ(point.X, point.Y, 0);
        return point - view.ViewDirection * view.ViewDirection.DotProduct(point - view.Origin);
    }

    private static Line DrawingLine(Document doc, View v, XYZ a, XYZ b)
    {
        a = InView(v, a);
        b = InView(v, b);
        if (a.DistanceTo(b) <= doc.Application.ShortCurveTolerance)
            throw new ArgumentException("A projected line is too short. Check the plane of the target view.");
        return Line.CreateBound(a, b);
    }

    private static Dimension NewDimension(View view, JsonElement args)
    {
        var doc = view.Document;
        using var line = DrawingLine(doc, view, Vector(args.GetProperty("line_start_ft")), Vector(args.GetProperty("line_end_ft")));
        using var references = new ReferenceArray();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        bool family = args.TryGetProperty("family_references", out var planes);
        foreach (var value in (family ? planes : args.GetProperty("stable_references")).EnumerateArray())
        {
            Reference? reference;
            if (family)
            {
                var instance = Required<FamilyInstance>(doc, value, "element_id");
                var kind = Enum.Parse<FamilyInstanceReferenceType>(value.GetProperty("kind").GetString()!);
                var matches = instance.GetReferences(kind);
                if (matches?.Count != 1)
                    throw new ArgumentException($"Element {instance.Id.Value} has {matches?.Count ?? 0} {kind} references. Choose a unique plane or use stable_references from get_geometry_references.");
                reference = matches[0];
            }
            else reference = Reference.ParseFromStableRepresentation(doc, value.GetString()!);
            if (reference == null || doc.GetElement(reference.ElementId) == null || reference.LinkedElementId != ElementId.InvalidElementId)
                throw new ArgumentException("Use current local references from get_geometry_references.");
            if (!keys.Add(reference.ConvertToStableRepresentation(doc)))
                throw new ArgumentException("Choose distinct dimension references.");
            references.Append(reference);
        }
        var dim = args.TryGetProperty("dimension_type_id", out _)
            ? doc.Create.NewDimension(view, line, references, Required<DimensionType>(doc, args, "dimension_type_id"))
            : doc.Create.NewDimension(view, line, references);
        if (dim == null) throw new InvalidOperationException("Revit did not create a dimension. Check the references and line direction.");
        doc.Regenerate();
        foreach (string side in new[] { "prefix", "suffix" })
        {
            if (Text(args, side) is not { } text) continue;
            if (dim.NumberOfSegments == 0)
            {
                if (side == "prefix") dim.Prefix = text;
                else dim.Suffix = text;
            }
            else foreach (DimensionSegment segment in dim.Segments)
                if (side == "prefix") segment.Prefix = text;
                else segment.Suffix = text;
        }
        return dim;
    }

    private static Reference ResolveTagLeaderReference(IndependentTag tag, JsonElement args)
    {
        var refs = tag.GetTaggedReferences();
        if (refs.Count == 0)
            throw new ArgumentException($"Tag {tag.Id.Value} has no tagged references.");
        if (args.TryGetProperty("tagged_element_id", out var targetIdProp))
        {
            long targetId = ParseId(targetIdProp);
            long? link = args.TryGetProperty("link_instance_id", out var key) ? ParseId(key) : null;
            var matches = refs.Where(r => IdValue(r.LinkedElementId) is long linked
                ? linked == targetId && (link == null || link == r.ElementId.Value)
                : link == null && r.ElementId.Value == targetId).ToArray();
            if (matches.Length != 1)
                throw new ArgumentException($"Could not uniquely match tagged_element_id={targetId} on tag {tag.Id.Value}.");
            return matches[0];
        }
        if (refs.Count > 1)
            throw new ArgumentException($"Tag {tag.Id.Value} references {refs.Count} elements. Supply tagged_element_id to disambiguate leader edits.");
        return refs[0];
    }

    // A target supplied with a head move is also a constraint. A link's
    // own ID never substitutes for the element ID inside that link.
    private static void CheckTagTarget(Element tag, JsonElement args)
    {
        if (!args.TryGetProperty("tagged_element_id", out var key)) return;
        if (tag is IndependentTag { IsOrphaned: true } or SpatialElementTag { IsOrphaned: true })
            throw new ArgumentException($"Tag {tag.Id.Value} is orphaned.");
        if (tag is IndependentTag independent)
        {
            ResolveTagLeaderReference(independent, args);
            return;
        }
        long? link = args.TryGetProperty("link_instance_id", out var id) ? ParseId(id) : null;
        long target = ParseId(key);
        if (tag is not SpatialElementTag || !(TagTargets(tag, link).Contains(target) ||
            link == null && LinkedTagTargets(tag).Any(t => t.linked_element_id == target)))
            throw new ArgumentException($"Tag {tag.Id.Value} does not reference tagged_element_id={target} in this scope.");
    }

    private static double AngularDelta(double actualRad, double expectedRad) =>
        Math.Abs(Math.Atan2(Math.Sin(actualRad - expectedRad), Math.Cos(actualRad - expectedRad)));

    private static Action EditAnnotation(Element annotation, JsonElement args)
    {
        bool move = args.TryGetProperty("point_ft", out var pos);
        bool leader = args.TryGetProperty("add_leader", out var add);
        bool edit = args.TryGetProperty("text", out _);
        bool hasOrientation = args.TryGetProperty("orientation", out _);
        bool hasRotation = args.TryGetProperty("rotation_degrees", out var rotProp);
        bool hasEndCond = args.TryGetProperty("leader_end_condition", out _);
        bool hasElbow = args.TryGetProperty("leader_elbow_ft", out var elbowProp);
        bool hasEnd = args.TryGetProperty("leader_end_ft", out var endProp);
        bool hasTagOnly = leader || hasOrientation || hasRotation || hasEndCond || hasElbow || hasEnd;
        if (!move && !edit && !hasTagOnly)
            throw new ArgumentException("Provide a point, text, leader, orientation or rotation setting.");
        if (annotation.Pinned) throw new ArgumentException("The annotation is pinned.");

        switch (annotation)
        {
            case IndependentTag t when !edit:
            {
                if (leader) t.HasLeader = add.GetBoolean();
                if (hasEndCond)
                {
                    var cond = Text(args, "leader_end_condition") == "Free" ? LeaderEndCondition.Free : LeaderEndCondition.Attached;
                    if (!t.CanLeaderEndConditionBeAssigned(cond))
                        throw new ArgumentException($"Tag {t.Id.Value} does not support leader_end_condition='{cond}'.");
                    t.LeaderEndCondition = cond;
                }
                TagOrientation? wantedOrientation = null;
                if (hasOrientation)
                {
                    wantedOrientation = Text(args, "orientation") switch
                    {
                        "Horizontal" => TagOrientation.Horizontal,
                        "Vertical" => TagOrientation.Vertical,
                        "Model" => TagOrientation.AnyModelDirection,
                        _ => throw new ArgumentException("Invalid orientation.")
                    };
                    t.TagOrientation = wantedOrientation.Value;
                }
                double? wantedRad = null;
                if (hasRotation)
                {
                    if (!hasOrientation && t.TagOrientation != TagOrientation.AnyModelDirection)
                    {
                        t.TagOrientation = TagOrientation.AnyModelDirection;
                        wantedOrientation = TagOrientation.AnyModelDirection;
                    }
                    wantedRad = rotProp.GetDouble() * Math.PI / 180.0;
                    t.RotationAngle = wantedRad.Value;
                }
                var ownerView = t.Document.GetElement(t.OwnerViewId) as View;
                XYZ? wantedHead = move ? (ownerView != null ? InView(ownerView, Vector(pos)) : Vector(pos)) : null;
                if (wantedHead != null) t.TagHeadPosition = wantedHead;

                Reference? leaderRef = null;
                XYZ? wantedElbow = hasElbow ? (ownerView != null ? InView(ownerView, Vector(elbowProp)) : Vector(elbowProp)) : null;
                XYZ? wantedEnd = hasEnd ? (ownerView != null ? InView(ownerView, Vector(endProp)) : Vector(endProp)) : null;
                if (wantedElbow != null || wantedEnd != null)
                {
                    if (!t.HasLeader)
                        throw new ArgumentException("Enable the tag leader (add_leader=true) before editing leader_elbow_ft or leader_end_ft.");
                    leaderRef = ResolveTagLeaderReference(t, args);
                    if (!t.IsLeaderVisible(leaderRef))
                        throw new ArgumentException($"The leader for the selected reference on tag {t.Id.Value} is hidden.");
                    if (wantedEnd != null)
                    {
                        if (t.LeaderEndCondition != LeaderEndCondition.Free)
                            throw new ArgumentException("leader_end_ft requires leader_end_condition='Free' on independent tags.");
                        t.SetLeaderEnd(leaderRef, wantedEnd);
                    }
                    if (wantedElbow != null)
                    {
                        t.SetLeaderElbow(leaderRef, wantedElbow);
                    }
                }
                bool? wantedLeader = leader ? add.GetBoolean() : null;
                LeaderEndCondition? wantedEndCond = hasEndCond
                    ? (Text(args, "leader_end_condition") == "Free" ? LeaderEndCondition.Free : LeaderEndCondition.Attached)
                    : null;
                return () =>
                {
                    if (wantedLeader.HasValue && t.HasLeader != wantedLeader.Value)
                        throw new InvalidOperationException($"Tag {t.Id.Value} did not retain add_leader={wantedLeader.Value}.");
                    if (wantedEndCond.HasValue && t.LeaderEndCondition != wantedEndCond.Value)
                        throw new InvalidOperationException($"Tag {t.Id.Value} did not retain leader_end_condition={wantedEndCond.Value}.");
                    if (wantedOrientation.HasValue && t.TagOrientation != wantedOrientation.Value)
                        throw new InvalidOperationException($"Tag {t.Id.Value} did not retain orientation={wantedOrientation.Value} (check whether the tag family rotates with component).");
                    if (wantedRad.HasValue && AngularDelta(t.RotationAngle, wantedRad.Value) > 1e-3)
                        throw new InvalidOperationException($"Tag {t.Id.Value} did not retain rotation_degrees={rotProp.GetDouble()} (actual {t.RotationAngle * 180.0 / Math.PI:F2}°).");
                    if (wantedHead != null && t.TagHeadPosition.DistanceTo(wantedHead) > 0.02)
                        throw new InvalidOperationException($"Tag {t.Id.Value} did not retain TagHeadPosition.");
                    if (wantedElbow != null && leaderRef != null && (!t.HasLeaderElbow(leaderRef) || t.GetLeaderElbow(leaderRef).DistanceTo(wantedElbow) > 0.02))
                        throw new InvalidOperationException($"Tag {t.Id.Value} did not retain leader_elbow_ft.");
                    if (wantedEnd != null && leaderRef != null && t.GetLeaderEnd(leaderRef).DistanceTo(wantedEnd) > 0.02)
                        throw new InvalidOperationException($"Tag {t.Id.Value} did not retain leader_end_ft.");
                };
            }
            case SpatialElementTag tag when !edit:
            {
                if (hasEndCond)
                    throw new ArgumentException("leader_end_condition is only supported on IndependentTag elements, not room/space/area tags.");
                if (leader) tag.HasLeader = add.GetBoolean();
                SpatialElementTagOrientation? wantedOrientation = null;
                if (hasOrientation)
                {
                    wantedOrientation = Text(args, "orientation") switch
                    {
                        "Horizontal" => SpatialElementTagOrientation.Horizontal,
                        "Vertical" => SpatialElementTagOrientation.Vertical,
                        "Model" => SpatialElementTagOrientation.Model,
                        _ => throw new ArgumentException("Invalid orientation.")
                    };
                    tag.TagOrientation = wantedOrientation.Value;
                }
                double? wantedRad = null;
                if (hasRotation)
                {
                    if (!hasOrientation && tag.TagOrientation != SpatialElementTagOrientation.Model)
                    {
                        tag.TagOrientation = SpatialElementTagOrientation.Model;
                        wantedOrientation = SpatialElementTagOrientation.Model;
                    }
                    wantedRad = rotProp.GetDouble() * Math.PI / 180.0;
                    tag.RotationAngle = wantedRad.Value;
                }
                var ownerView = tag.Document.GetElement(tag.OwnerViewId) as View;
                XYZ? wantedHead = move ? (ownerView != null ? InView(ownerView, Vector(pos)) : Vector(pos)) : null;
                if (wantedHead != null) tag.TagHeadPosition = wantedHead;
                XYZ? wantedElbow = hasElbow ? (ownerView != null ? InView(ownerView, Vector(elbowProp)) : Vector(elbowProp)) : null;
                XYZ? wantedEnd = hasEnd ? (ownerView != null ? InView(ownerView, Vector(endProp)) : Vector(endProp)) : null;
                if (wantedElbow != null || wantedEnd != null)
                {
                    if (!tag.HasLeader)
                        throw new ArgumentException("Enable the tag leader (add_leader=true) before editing leader_elbow_ft or leader_end_ft.");
                    if (wantedEnd != null) tag.LeaderEnd = wantedEnd;
                    if (wantedElbow != null) tag.LeaderElbow = wantedElbow;
                }
                bool? wantedLeader = leader ? add.GetBoolean() : null;
                return () =>
                {
                    if (wantedLeader.HasValue && tag.HasLeader != wantedLeader.Value)
                        throw new InvalidOperationException($"Spatial tag {tag.Id.Value} did not retain add_leader={wantedLeader.Value}.");
                    if (wantedOrientation.HasValue && tag.TagOrientation != wantedOrientation.Value)
                        throw new InvalidOperationException($"Spatial tag {tag.Id.Value} did not retain orientation={wantedOrientation.Value}.");
                    if (wantedRad.HasValue && AngularDelta(tag.RotationAngle, wantedRad.Value) > 1e-3)
                        throw new InvalidOperationException($"Spatial tag {tag.Id.Value} did not retain rotation_degrees.");
                    if (wantedHead != null && tag.TagHeadPosition.DistanceTo(wantedHead) > 0.02)
                        throw new InvalidOperationException($"Spatial tag {tag.Id.Value} did not retain TagHeadPosition.");
                    if (wantedElbow != null && (!tag.HasElbow || tag.LeaderElbow.DistanceTo(wantedElbow) > 0.02))
                        throw new InvalidOperationException($"Spatial tag {tag.Id.Value} did not retain leader_elbow_ft.");
                    if (wantedEnd != null && tag.LeaderEnd.DistanceTo(wantedEnd) > 0.02)
                        throw new InvalidOperationException($"Spatial tag {tag.Id.Value} did not retain leader_end_ft.");
                };
            }
            case TextNote note when !hasTagOnly:
            {
                string? wantedText = edit ? Nonblank(args, "text") : null;
                XYZ? wantedCoord = move ? Vector(pos) : null;
                if (wantedText != null) note.Text = wantedText;
                if (wantedCoord != null) note.Coord = wantedCoord;
                return () =>
                {
                    if (wantedText != null && !note.Text.TrimEnd('\r', '\n').Equals(wantedText.TrimEnd('\r', '\n'), StringComparison.Ordinal))
                        throw new InvalidOperationException($"TextNote {note.Id.Value} did not retain updated text.");
                    if (wantedCoord != null && note.Coord.DistanceTo(wantedCoord) > 0.02)
                        throw new InvalidOperationException($"TextNote {note.Id.Value} did not retain updated position.");
                };
            }
            default:
                throw new ArgumentException("Use text only on a text note and leader/orientation/rotation fields only on room/spatial or category tags.");
        }
    }

    private static void VerifyViewItems(View view, List<Element> items)
    {
        if (items.Count == 0) return;
        using var collector = new FilteredElementCollector(view.Document, view.Id);
        using var ids = new ElementIdSetFilter(items.Select(e => e.Id).ToList());
        var visible = collector.WherePasses(ids).ToElementIds().ToHashSet();
        var missing = items.Where(e => !visible.Contains(e.Id)).Select(e => e.Id.Value).Take(10).ToArray();
        if (missing.Length != 0)
            throw new InvalidOperationException($"Missing annotations in target view: {string.Join(", ", missing)}. Check crop, template and visibility.");
    }

    private static BimResult Annotate(UIDocument ui, string op, JsonElement args, CancellationToken token)
    {
        var doc = ui.Document;
        var items = new List<Element>();
        if (op == "update_annotation")
        {
            var annotation = Required<Element>(doc, args, "annotation_id");
            CheckTagTarget(annotation, args);
            var verify = EditAnnotation(annotation, args);
            return new(() =>
            {
                verify();
                CheckTagTarget(annotation, args);
                return new { annotation = AnnotationData(annotation) };
            }, ViewId: annotation.OwnerViewId, ResultIds: [annotation.Id]);
        }
        var view = ResolveView(ui, args);
        if (view.AreAnnotationCategoriesHidden) throw new ArgumentException("Annotations are hidden. Use update_view with hide_annotations=false.");
        if (op == "create_dimension") items.Add(NewDimension(view, args));
        else if (op == "create_text_note")
        {
            var type = args.TryGetProperty("text_type_id", out _) ? Required<TextNoteType>(doc, args, "text_type_id").Id
                : doc.GetDefaultElementTypeId(ElementTypeGroup.TextNoteType);
            using var options = new TextNoteOptions(type)
            {
                HorizontalAlignment = Enum.Parse<HorizontalTextAlignment>(Text(args, "alignment") ?? "Left")
            };
            var point = InView(view, Vector(args.GetProperty("point_ft")));
            string text = Nonblank(args, "text");
            items.Add(args.TryGetProperty("width_mm", out var width)
                ? TextNote.Create(doc, view.Id, point, width.GetDouble() / PaperMm, text, options)
                : TextNote.Create(doc, view.Id, point, text, options));
        }
        else
        {
            foreach (var path in args.GetProperty("paths").EnumerateArray())
            {
                var points = path.GetProperty("points_ft").EnumerateArray().Select(Vector).ToList();
                if (Flag(path, "closed") && !points[0].IsAlmostEqualTo(points[^1])) points.Add(points[0]);
                if (points.Count + items.Count > 501) throw new ArgumentException("Use at most 500 detail lines.");
                var style = path.TryGetProperty("line_style_id", out _) ? Required<GraphicsStyle>(doc, path, "line_style_id") : null;
                for (int i = 1; i < points.Count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    using var line = DrawingLine(doc, view, points[i - 1], points[i]);
                    var item = doc.Create.NewDetailCurve(view, line);
                    if (style != null) item.LineStyle = style;
                    items.Add(item);
                }
            }
        }

        object Read()
        {
            VerifyViewItems(view, items);
            if (items[0] is Dimension d)
            {
                var values = DimensionValues(d);
                var input = args.TryGetProperty("family_references", out var family) ? family : args.GetProperty("stable_references");
                if (d.References?.Size != input.GetArrayLength() ||
                    values.Length == 0 || values.Any(v => v == null || !(v > 1e-7)))
                    throw new ArgumentException("The requested references did not produce a measurable dimension.");
                if (args.TryGetProperty("expected_length_ft", out var length) && Math.Abs(values.Sum()!.Value - length.GetDouble()) > 1e-5)
                    throw new ArgumentException($"Dimension is {values.Sum():G9} ft. It does not match expected_length_ft.");
            }
            return new { view_id = view.Id.Value, annotations = items.Select(AnnotationData).ToArray() };
        }
        return new(Read, ViewId: view.Id, ResultIds: items.Select(e => e.Id).ToArray());
    }
}
