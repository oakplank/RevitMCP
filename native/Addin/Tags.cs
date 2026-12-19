using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Autodesk.Revit.UI;

namespace RevitMCP.Addin;

internal static partial class ModelTools
{
    private static ElementId[] TagIds(UIDocument ui, View view, BimSession session, string op, JsonElement args, CancellationToken token)
    {
        var doc = ui.Document;
        bool rooms = op == "tag_rooms";
        if (rooms && new[] { "room_ids", "result_handle", "all_in_view" }.Count(k => args.TryGetProperty(k, out _)) != 1)
            throw new ArgumentException("Supply room_ids, result_handle or all_in_view=true.");
        bool all = op == "tag_all_in_view" || Flag(args, "all_in_view");
        using var visible = new FilteredElementCollector(doc, view.Id);
        visible.WhereElementIsNotElementType();
        if (all)
        {
            var categories = rooms ? [new ElementId(BuiltInCategory.OST_Rooms)] :
                Names(args, "category_names").Select(c => CategoryId(doc, c)).ToList();
            using var byCategory = new ElementMulticategoryFilter(categories);
            return visible.WherePasses(byCategory).ToElementIds().OrderBy(id => id.Value).ToArray();
        }
        ElementId[] ids;
        if (rooms && args.TryGetProperty("room_ids", out _))
            ids = Ids(args, "room_ids").Distinct().Select(id => new ElementId(id)).ToArray();
        else ids = RequiredTargets(ui, session, args, token);
        using var include = new ElementIdSetFilter(ids);
        var shown = visible.WherePasses(include).ToElementIds().ToHashSet();
        foreach (var id in ids)
        {
            if (!shown.Contains(id)) throw new ArgumentException($"Element {id.Value} is absent from this view.");
            if (rooms && doc.GetElement(id) is not Room) throw new ArgumentException($"Expected a room at {id.Value}.");
        }
        return ids;
    }

    private static XYZ TagAnchor(Element target, View view)
    {
        if (target.Location is LocationPoint p) return p.Point;
        if (target.Location is LocationCurve { Curve: { IsBound: true } line }) return line.Evaluate(.5, true);
        using var bounds = target.get_BoundingBox(view);
        if (bounds != null) return bounds.Transform.OfPoint((bounds.Min + bounds.Max) / 2);
        throw new ArgumentException($"Cannot locate {target.Id.Value} in the target view.");
    }

    private static XYZ HeadOffset(Element element, View view, JsonElement args, bool leader)
    {
        double factor = view.Scale / PaperMm;
        if (args.TryGetProperty("offset_mm", out var offset))
            return factor * (view.RightDirection * offset[0].GetDouble() + view.UpDirection * offset[1].GetDouble());
        if (leader) return factor * (view.RightDirection * 14 + view.UpDirection * 9);
        if (view is ViewPlan && element is FamilyInstance family && family.Host is Wall)
            return -family.FacingOrientation * (factor * 9);
        return XYZ.Zero;
    }

    private static BimResult TagView(UIDocument ui, BimSession session, string op, JsonElement args, CancellationToken token)
    {
        var view = ResolveView(ui, args);
        if (view is not (ViewPlan or ViewSection or View3D { IsLocked: true, IsPerspective: false }))
            throw new ArgumentException("Choose a plan, section, elevation or locked isometric view.");
        if (view.AreAnnotationCategoriesHidden) throw new ArgumentException("Annotations are hidden. Use update_view with hide_annotations=false.");
        var doc = session.Document;
        var ids = TagIds(ui, view, session, op, args, token);
        using var owned = new FilteredElementCollector(doc);
        var tagged = owned.OwnedByView(view.Id).WhereElementIsNotElementType().SelectMany(TagTargets).ToHashSet();
        var targets = ids.Where(id => !tagged.Contains(id.Value)).ToArray();
        int limit = Number(args, "max_count", 100);
        if (targets.Length > limit) throw new ArgumentException($"Found {targets.Length} untagged elements. Narrow the set or increase max_count (up to 500).");
        var type = args.TryGetProperty("tag_type_id", out var key) ? doc.GetElement(new ElementId(ParseId(key))) as ElementType
            ?? throw new ArgumentException("Select a tag type from list_annotation_types.") : null;
        bool leader = Flag(args, "add_leader");
        var created = new List<Element>();
        foreach (var id in targets)
        {
            token.ThrowIfCancellationRequested();
            var target = doc.GetElement(id);
            var point = TagAnchor(target, view);
            var offset = HeadOffset(target, view, args, leader);
            var head = point + offset;
            Element tag;
            if (target is Room room)
            {
                if (view is not ViewPlan || room.Area <= 0)
                    throw new ArgumentException($"Room {id.Value} needs a closed boundary and a plan view.");
                var roomTag = doc.Create.NewRoomTag(new LinkElementId(id), new UV(point.X, point.Y), view.Id)
                    ?? throw new ArgumentException("No default room tag available.");
                if (type != null && roomTag.GetTypeId() != type.Id) roomTag.ChangeTypeId(type.Id);
                if (leader) roomTag.HasLeader = true;
                if (!offset.IsZeroLength()) roomTag.TagHeadPosition = head;
                tag = roomTag;
            }
            else
            {
                var reference = new Reference(target);
                var item = type != null
                    ? IndependentTag.Create(doc, type.Id, view.Id, reference, leader, TagOrientation.Horizontal, leader ? point : head)
                    : IndependentTag.Create(doc, view.Id, reference, leader, TagMode.TM_ADDBY_CATEGORY, TagOrientation.Horizontal, leader ? point : head);
                if (leader) item.TagHeadPosition = head;
                tag = item;
            }
            created.Add(tag);
        }
        object Read()
        {
            VerifyViewItems(view, created);
            for (int i = 0; i < created.Count; ++i)
            {
                var item = created[i];
                if (!TagTargets(item).Contains(targets[i].Value) || item is IndependentTag { IsOrphaned: true } or RoomTag { IsOrphaned: true }
                    || (type != null && item.GetTypeId() != type.Id))
                    throw new InvalidOperationException($"Tag failed to attach to {targets[i].Value}.");
                if (item.Category != null && view.GetCategoryHidden(item.Category.Id))
                    throw new InvalidOperationException($"The view hides {item.Category.Name}. Change its visibility first.");
            }
            return new
            {
                view_id = view.Id.Value, created = created.Count, skipped_existing = ids.Length - targets.Length,
                tags = created.Select(AnnotationData).ToArray()
            };
        }
        return new(Read, ViewId: view.Id, ResultIds: created.Select(e => e.Id).ToArray());
    }
}
