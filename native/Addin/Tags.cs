using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Autodesk.Revit.UI;

namespace RevitMCP.Addin;

internal static partial class ModelTools
{
    // Share the definition of an existing tag with placement. A tag outside
    // the current crop still exists and must not cause a duplicate on edit.
    private static IEnumerable<(Element tag, long target)> ExistingTags(View view, long? link, CancellationToken token)
    {
        using var items = new FilteredElementCollector(view.Document);
        foreach (Element tag in DrawingItems(items, view).WhereElementIsNotElementType())
        {
            token.ThrowIfCancellationRequested();
            if (tag is not (IndependentTag or SpatialElementTag)) continue;
            foreach (long id in TagTargets(tag, link).Distinct()) yield return (tag, id);
        }
    }

    private static FamilySymbol? RequestedTagType(Document host, JsonElement args)
    {
        if (!args.TryGetProperty("tag_type_id", out var key)) return null;
        if (host.GetElement(new ElementId(ParseId(key))) is FamilySymbol { Category.IsTagCategory: true } type)
            return type;
        throw new ArgumentException("Choose a tag_type_id from list_annotation_types in the host project.");
    }

    private static HashSet<ElementId> VisibleDrawingItems(View view)
    {
        using var visible = new FilteredElementCollector(view.Document, view.Id);
        return DrawingItems(visible, view).ToElementIds().ToHashSet();
    }

    internal sealed class TagScope
    {
        private readonly record struct Attachment(long Tag, long Type, bool Shown);
        private readonly Dictionary<long, List<Attachment>> targets = [];
        private readonly Dictionary<long, int> counts = [];
        private readonly HashSet<long> seen = [];
        private readonly string status;
        private readonly long? typeId;
        private readonly View view;
        private int total, untagged, notShown, multiple;

        internal TagScope(View view, long? link, string status, JsonElement args, CancellationToken token)
        {
            if (view is not (ViewPlan or ViewSection or View3D { IsPerspective: false }))
                throw new ArgumentException("Check tags in a plan, section, elevation or orthographic 3D view.");
            this.status = status;
            this.view = view;
            typeId = RequestedTagType(view.Document, args)?.Id.Value;
            var inView = VisibleDrawingItems(view);
            foreach (var (tag, id) in ExistingTags(view, link, token))
            {
                if (!targets.TryGetValue(id, out var items)) targets[id] = items = [];
                bool shown = inView.Contains(tag.Id) &&
                    tag is not (IndependentTag { IsOrphaned: true } or SpatialElementTag { IsOrphaned: true });
                items.Add(new(tag.Id.Value, tag.GetTypeId().Value, shown));
            }
        }

        // Count every distinct tag on the candidate set once, even when it
        // references several elements. The status filter applies to elements.
        internal bool Matches(long id)
        {
            int count = 0, shown = 0;
            if (targets.TryGetValue(id, out var tags))
                foreach (var tag in tags)
                {
                    if (seen.Add(tag.Tag)) counts[tag.Type] = counts.GetValueOrDefault(tag.Type) + 1;
                    if (typeId != null && typeId != tag.Type) continue;
                    count++;
                    if (tag.Shown) shown++;
                }
            total++;
            if (count == 0) untagged++;
            else if (shown == 0) notShown++;
            if (shown > 1) multiple++;
            return status switch
            {
                "all" => true, "untagged" => count == 0, "tagged" => count > 0,
                "not_shown" => count > 0 && shown == 0, "multiple" => shown > 1,
                _ => throw new ArgumentException("Unknown tag_status.")
            };
        }

        internal object Report()
        {
            var result = new Dictionary<string, object>
            {
                ["view_id"] = view.Id.Value, ["checked_count"] = total, ["untagged"] = untagged,
                ["tagged"] = total - untagged, ["not_shown"] = notShown, ["multiple"] = multiple, ["filter"] = status
            };
            if (typeId is long id) result["tag_type_id"] = id;
            if (counts.Count > 0)
            {
                result["tag_types"] = counts.OrderByDescending(p => p.Value).ThenBy(p => p.Key).Take(5)
                    .Select(p =>
                    {
                        var type = view.Document.GetElement(new ElementId(p.Key)) as ElementType;
                        return new { type_id = p.Key, family = type?.FamilyName, name = type?.Name, tags = p.Value };
                    }).ToArray();
                if (counts.Count > 5) result["other_type_count"] = counts.Count - 5;
            }
            return result;
        }
    }

    private static ElementId[] TagIds(UIDocument ui, View view, BimSession session, string op, JsonElement args,
        RevitLinkInstance? link, CancellationToken token)
    {
        var doc = ui.Document;
        bool rooms = op == "tag_rooms";
        if (rooms && new[] { "room_ids", "result_handle", "all_in_view" }.Count(k => args.TryGetProperty(k, out _)) != 1)
            throw new ArgumentException("Supply room_ids, result_handle or all_in_view=true.");
        bool all = op == "tag_all_in_view" || Flag(args, "all_in_view");
        using var host = new FilteredElementCollector(doc, view.Id);
        using var linked = VisibleLink(host, view, link);
        var visible = linked ?? host;
        visible.WhereElementIsNotElementType();
        if (all)
        {
            var categories = rooms ? [new ElementId(BuiltInCategory.OST_Rooms)] :
                Names(args, "category_names").Select(c => CategoryId(doc, c)).ToList();
            using var byCategory = new ElementMulticategoryFilter(categories);
            return visible.WherePasses(byCategory).ToElementIds().OrderBy(id => id.Value).ToArray();
        }
        ElementId[] ids;
        if (link != null)
            ids = Ids(args, "linked_element_ids").Distinct().Select(id => new ElementId(id)).ToArray();
        else if (rooms && args.TryGetProperty("room_ids", out _))
            ids = Ids(args, "room_ids").Distinct().Select(id => new ElementId(id)).ToArray();
        else ids = RequiredTargets(ui, session, args, token);
        using var include = new ElementIdSetFilter(ids);
        var shown = visible.WherePasses(include).ToElementIds().ToHashSet();
        foreach (var id in ids)
        {
            if (!shown.Contains(id))
            {
                string reason = link == null ? "Check inspect_view_visibility." : "Check the link placement and its view settings.";
                // Host and link phase IDs belong to different documents.
                if (link == null && doc.GetElement(id) is { } target && target.HasPhases() &&
                    view.get_Parameter(BuiltInParameter.VIEW_PHASE)?.AsElementId() is { } phaseId &&
                    doc.GetElement(phaseId) is Phase)
                {
                    var status = target.GetPhaseStatus(phaseId);
                    var filter = view.get_Parameter(BuiltInParameter.VIEW_PHASE_FILTER)?.AsElementId() is { } fid
                        ? doc.GetElement(fid) as PhaseFilter : null;
                    if (PhaseDisplay(filter, status).Shown == false)
                        reason = PhaseReason(target, phaseId, status, filter) + " Check the intended phase and view before tagging.";
                }
                throw new ArgumentException($"Element {id.Value} is absent from this view. {reason}");
            }
            if (rooms && doc.GetElement(id) is not Room) throw new ArgumentException($"Expected a room at {id.Value}.");
        }
        return ids;
    }

    private static XYZ TagAnchor(Element target, View view)
    {
        if (target.Location is LocationPoint p) return p.Point;
        if (target.Location is LocationCurve { Curve: { IsBound: true } line }) return line.Evaluate(.5, true);
        using var bounds = target.get_BoundingBox(target.Document.Equals(view.Document) ? view : null);
        if (bounds != null) return bounds.Transform.OfPoint((bounds.Min + bounds.Max) / 2);
        throw new ArgumentException($"Cannot locate {target.Id.Value} in the target view.");
    }

    private static XYZ HeadOffset(Element element, View view, JsonElement args, bool leader, Transform transform)
    {
        double factor = view.Scale / PaperMm;
        if (args.TryGetProperty("offset_mm", out var offset))
            return factor * (view.RightDirection * offset[0].GetDouble() + view.UpDirection * offset[1].GetDouble());
        if (leader) return factor * (view.RightDirection * 14 + view.UpDirection * 9);
        if (view is ViewPlan && element is FamilyInstance family && family.Host is Wall)
            return -transform.OfVector(family.FacingOrientation) * (factor * 9);
        return XYZ.Zero;
    }

    private static BimResult TagView(UIDocument ui, BimSession session, string op, JsonElement args, CancellationToken token)
    {
        var view = ResolveView(ui, args);
        if (view is not (ViewPlan or ViewSection or View3D { IsLocked: true, IsPerspective: false }))
            throw new ArgumentException("Choose a plan, section, elevation or locked isometric view.");
        if (view.AreAnnotationCategoriesHidden) throw new ArgumentException("Annotations are hidden. Use update_view with hide_annotations=false.");
        var doc = session.Document;
        var link = args.TryGetProperty("link_instance_id", out _) ? Required<RevitLinkInstance>(doc, args, "link_instance_id") : null;
        if (link != null && view is not (ViewPlan or ViewSection))
            throw new ArgumentException("Choose a host plan, section or elevation to tag linked elements.");
        var source = link == null ? doc : LoadedLink(link);
        using var transform = link?.GetTransform() ?? Transform.Identity;
        long? linkId = link?.Id.Value;
        var ids = TagIds(ui, view, session, op, args, link, token);
        var requested = ids.Select(id => id.Value).ToHashSet();
        var type = RequestedTagType(doc, args);
        bool sameType = Text(args, "skip_existing") == "same_type";
        if (sameType && type == null) throw new ArgumentException("Supply tag_type_id for skip_existing=same_type.");
        var existing = ExistingTags(view, linkId, token).Where(pair => requested.Contains(pair.target)
            && (!sameType || pair.tag.GetTypeId() == type!.Id))
            .OrderBy(pair => pair.tag.Id.Value).ThenBy(pair => pair.target).ToArray();
        var tagged = existing.Select(pair => pair.target).ToHashSet();
        var targets = ids.Where(id => !tagged.Contains(id.Value)).ToArray();
        int limit = Number(args, "max_count", 100);
        if (targets.Length > limit) throw new ArgumentException($"Found {targets.Length} untagged elements. Narrow the set or increase max_count (up to 500).");
        bool leader = Flag(args, "add_leader");
        bool arrange = Flag(args, "auto_layout");
        if (arrange && targets.Length > 8)
            throw new ArgumentException($"Found {targets.Length} untagged targets. Choose up to eight for auto_layout. First IDs: {string.Join(", ", targets.Take(8).Select(t => t.Value))}.");
        if (arrange && (leader || view is not (ViewPlan or ViewSection)))
            throw new ArgumentException("Use auto_layout on up to eight new tags without leaders in a plan, section or elevation.");
        bool explicitOffset = args.TryGetProperty("offset_mm", out _);
        var layout = arrange ? new List<NewTag>() : null;
        var created = new List<Element>();
        foreach (var id in targets)
        {
            token.ThrowIfCancellationRequested();
            var target = source.GetElement(id) ?? throw new ArgumentException($"Target {id.Value} was not found.");
            var point = transform.OfPoint(TagAnchor(target, view));
            // Search both sides of an opening unless the caller supplied a starting offset.
            var offset = arrange && !explicitOffset ? XYZ.Zero : HeadOffset(target, view, args, leader, transform);
            var head = point + offset;
            Element tag;
            if (target is Room room)
            {
                if (arrange) throw new ArgumentException("Room tags do not support auto_layout.");
                if (view is not ViewPlan || room.Area <= 0)
                    throw new ArgumentException($"Room {id.Value} needs a closed boundary and a plan view.");
                var roomId = link == null ? new LinkElementId(id) : new LinkElementId(link.Id, id);
                var roomTag = doc.Create.NewRoomTag(roomId, new UV(point.X, point.Y), view.Id)
                    ?? throw new ArgumentException("No default room tag available.");
                if (type != null && roomTag.GetTypeId() != type.Id) roomTag.ChangeTypeId(type.Id);
                if (leader) roomTag.HasLeader = true;
                if (!offset.IsZeroLength()) roomTag.TagHeadPosition = head;
                tag = roomTag;
            }
            else
            {
                var reference = new Reference(target);
                if (link != null) reference = reference.CreateLinkReference(link);
                var item = type != null
                    ? IndependentTag.Create(doc, type.Id, view.Id, reference, leader, TagOrientation.Horizontal, leader ? point : head)
                    : IndependentTag.Create(doc, view.Id, reference, leader, TagMode.TM_ADDBY_CATEGORY, TagOrientation.Horizontal, leader ? point : head);
                if (leader) item.TagHeadPosition = head;
                tag = item;
            }
            created.Add(tag);
            layout?.Add(new(tag.Id, view, linkId, id.Value, point, explicitOffset,
                target is FamilyInstance { Location: LocationPoint } ? target.Category?.BuiltInCategory : null));
        }
        object Read()
        {
            VerifyViewItems(view, created);
            for (int i = 0; i < created.Count; ++i)
            {
                var item = created[i];
                if (!TagTargets(item, linkId).Contains(targets[i].Value) || item is IndependentTag { IsOrphaned: true } or RoomTag { IsOrphaned: true }
                    || (type != null && item.GetTypeId() != type.Id))
                    throw new InvalidOperationException($"Tag failed to attach to {targets[i].Value}.");
                if (item.Category != null && view.GetCategoryHidden(item.Category.Id))
                    throw new InvalidOperationException($"The view hides {item.Category.Name}. Change its visibility first.");
            }
            return new
            {
                view_id = view.Id.Value, created = created.Count, skipped_existing = ids.Length - targets.Length,
                existing_tags = existing.Take(100).Select(pair => new
                {
                    tag_id = pair.tag.Id.Value, type_id = pair.tag.GetTypeId().Value, tagged_element_id = pair.target, link_instance_id = linkId,
                    owner_view_id = pair.tag.OwnerViewId.Value, hidden_in_view = pair.tag.IsHidden(view) ||
                        pair.tag.Category is { } category && view.GetCategoryHidden(category.Id),
                    orphaned = pair.tag is IndependentTag { IsOrphaned: true } or SpatialElementTag { IsOrphaned: true }
                }).ToArray(),
                existing_tag_count = existing.Length, existing_tags_truncated = existing.Length > 100,
                layout_scope = layout == null ? null : view is ViewPlan
                    ? "Plan. Host walls only. Proximity uses point families in the same category and model placement. Check linked walls and stacked targets in the image."
                    : "Drawing clearance only. Check the target and depth in the image.",
                tags = created.Select((tag, i) =>
                {
                    var data = AnnotationData(tag);
                    if (layout != null)
                    {
                        data["layout_shift_mm"] = Math.Round(layout[i].Shift, 2);
                        data["group_clear"] = layout[i].Clear;
                        if (layout[i].Issue != null) data["layout_issue"] = layout[i].Issue;
                    }
                    return data;
                }).ToArray()
            };
        }
        return new(Read, ViewId: view.Id, ResultIds: created.Select(e => e.Id).ToArray(), Arrange: layout?.ToArray());
    }
}
