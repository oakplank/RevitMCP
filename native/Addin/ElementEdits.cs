using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace RevitMCP.Addin;

internal static partial class ModelTools
{
    private static T Required<T>(Document doc, JsonElement args, string field) where T : Element
    {
        var input = args.GetProperty(field);
        var id = typeof(T) == typeof(Phase) ? ParsePhaseId(input) : ParseId(input);
        return doc.GetElement(new ElementId(id)) as T ?? throw new ArgumentException($"Expected a {typeof(T).Name} at {field}={id}.");
    }

    private static string Nonblank(JsonElement args, string key) => Text(args, key) is { Length: > 0 } value
        ? value : throw new ArgumentException($"Supply a nonblank {key}.");

    private static XYZ Vector(JsonElement data) => new(data[0].GetDouble(), data[1].GetDouble(), data[2].GetDouble());

    private static object ValidTypes(UIDocument ui, BimSession session, JsonElement args, CancellationToken token)
    {
        var ids = RequiredTargets(ui, session, args, token, 500);
        var doc = session.Document;
        string? query = Text(args, "name_contains");
        var valid = Element.GetValidTypes(doc, ids).Select(doc.GetElement).OfType<ElementType>()
            .Where(t => Contains(TypeName(t), query) || Contains(t.FamilyName, query))
            .OrderBy(t => t.FamilyName).ThenBy(TypeName).ThenBy(t => t.Id.Value).ToArray();
        return Page(args, "types", valid, t => new { type_id = t.Id.Value, family = t.FamilyName, name = TypeName(t) });
    }

    private static void CheckEditable(Element e, bool allowPinned = false)
    {
        if (e.GroupId != ElementId.InvalidElementId) throw new ArgumentException($"Element {e.Id.Value} belongs to a group.");
        if (e.Pinned && !allowPinned) throw new ArgumentException($"Element {e.Id.Value} is pinned.");
    }

    private static BimResult EditType(UIDocument ui, BimSession session, string op, JsonElement args, CancellationToken token)
    {
        var doc = session.Document;
        var duplicate = op == "duplicate_element_type";
        var rename = op == "rename_element_type";
        var source = Required<ElementType>(doc, args, duplicate ? "source_type_id" : rename ? "type_id" : "target_type_id");
        string name = duplicate || rename ? Nonblank(args, "new_type_name") : TypeName(source);
        string prior = TypeName(source);
        var expected = duplicate ? source.Id : args.TryGetProperty("current_type_id", out var old) ? new ElementId(ParseId(old)) : null;
        var target = duplicate ? source.Duplicate(name) : source;
        if (rename) target.Name = name;
        ElementId[] ids = rename || (duplicate && !Flag(args, "apply_to_elements"))
            ? [] : RequiredTargets(ui, session, args, token);
        var previous = new List<long>();
        foreach (var id in ids)
        {
            token.ThrowIfCancellationRequested();
            var e = doc.GetElement(id);
            CheckEditable(e);
            var original = e.GetTypeId();
            previous.Add(original.Value);
            if (expected != null && original != expected)
                throw new InvalidOperationException($"Element {id.Value} has type {original.Value}. Expected {expected.Value}.");
            if (original == target.Id) continue;
            if (!e.IsValidType(target.Id)) throw new ArgumentException($"Type {target.Id.Value} cannot be used by {id.Value}. Check list_compatible_types.");
            if (e.ChangeTypeId(target.Id) != ElementId.InvalidElementId)
                throw new InvalidOperationException($"Changing the type would replace {id.Value}. No replacements allowed.");
        }
        object Read()
        {
            if (TypeName(target) != name || ids.Any(id => doc.GetElement(id)?.GetTypeId() != target.Id))
                throw new InvalidOperationException("Type readback failed. No changes kept.");
            return new
            {
                type_id = target.Id.Value, type_name = TypeName(target), family_name = target.FamilyName,
                source_type_name = duplicate || rename ? prior : null, affected_targets = rename ? 1 : ids.Length,
                affects_all_instances = rename,
                previous_types = previous.Distinct().Take(100).ToArray(), previous_types_truncated = previous.Distinct().Skip(100).Any(),
                instance_ids = ids.Select(id => id.Value).Take(500), instance_ids_truncated = ids.Length > 500
            };
        }
        return new(Read, ids.Select(id => id.Value).ToArray(), ResultIds: [target.Id]);
    }

    private static XYZ? Anchor(Element e) => e.Location switch
    {
        LocationPoint p => p.Point, LocationCurve { Curve.IsBound: true } l => l.Curve.GetEndPoint(0), _ => null
    };

    // Keep this detail in the review window. A copy can create additional
    // elements, so never pair the two lists by index or reuse a source ID.
    private static object? TransformState(Element e, string op)
    {
        if (op == "set_element_pinned") return e.Pinned;
        if (op == "orient_family_instances" && e is FamilyInstance instance)
            return new { hand_flipped = instance.HandFlipped, facing_flipped = instance.FacingFlipped };
        if (op == "rotate_elements" && e.Location is LocationPoint point)
        {
            double? degrees = null;
            try { degrees = point.Rotation * 180 / Math.PI; }
            catch (Autodesk.Revit.Exceptions.InvalidOperationException) { } // Some point elements have no rotation.
            return new { point = Point(point.Point), degrees };
        }
        return Location(e);
    }

    private static BimResult TransformTargets(UIDocument ui, BimSession session, string op, JsonElement args, CancellationToken token)
    {
        var ids = RequiredTargets(ui, session, args, token, 1000);
        var doc = session.Document;
        var expected = new Dictionary<long, XYZ>();
        var prior = new List<object?>();
        bool copy = op == "copy_elements";
        Transform? transform = null;
        if (op == "rotate_elements")
            transform = Transform.CreateRotationAtPoint(XYZ.BasisZ, args.GetProperty("degrees").GetDouble() * Math.PI / 180,
                Vector(args.GetProperty("pivot_ft")));
        else if (op == "move_elements" || copy)
        {
            var offset = Vector(args.GetProperty("offset_ft"));
            if (offset.GetLength() < 1e-8) throw new ArgumentException("Use a nonzero offset.");
            transform = Transform.CreateTranslation(offset);
        }
        // Compare the resolved source IDs, before CopyElements assigns new ones.
        // Different input orders, handles and capture options can describe the same move.
        string[]? relative = null;
        if (transform != null)
        {
            var vector = op == "rotate_elements" ? "pivot_ft" : "offset_ft";
            var action = JsonSerializer.SerializeToUtf8Bytes(new
            {
                op, ids = ids.Select(id => id.Value).Order(),
                vector = args.GetProperty(vector).EnumerateArray().Select(v => v.GetDouble()),
                degrees = op == "rotate_elements" ? args.GetProperty("degrees").GetDouble() : 0
            });
            relative = [Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(action))];
        }
        var hasHand = args.TryGetProperty("hand_flipped", out var hand);
        var hasFacing = args.TryGetProperty("facing_flipped", out var facing);
        if (op == "orient_family_instances" && !hasHand && !hasFacing)
            throw new ArgumentException("Specify hand_flipped or facing_flipped.");
        foreach (var id in ids)
        {
            token.ThrowIfCancellationRequested();
            var e = doc.GetElement(id);
            if (e is ElementType or View or Autodesk.Revit.DB.ProjectInfo) throw new ArgumentException($"Use instances for {op}.");
            CheckEditable(e, op == "set_element_pinned" || copy);
            if (!copy && prior.Count < ReviewRows.Limit) prior.Add(TransformState(e, op));
            if (op == "set_element_pinned") e.Pinned = Flag(args, "pinned");
            if (op == "orient_family_instances")
            {
                var instance = e as FamilyInstance ?? throw new ArgumentException($"Element {id.Value} is not a family instance.");
                if (hasHand && instance.HandFlipped != hand.GetBoolean() && (!instance.CanFlipHand || !instance.flipHand()))
                    throw new ArgumentException($"Cannot flip the hand of {id.Value}.");
                if (hasFacing && instance.FacingFlipped != facing.GetBoolean() && (!instance.CanFlipFacing || !instance.flipFacing()))
                    throw new ArgumentException($"Cannot flip the facing of {id.Value}.");
            }
            if (transform != null && !copy && Anchor(e) is XYZ p) expected[id.Value] = transform.OfPoint(p);
        }
        if (op == "move_elements") ElementTransformUtils.MoveElements(doc, ids, transform!.Origin);
        if (op == "rotate_elements")
            ElementTransformUtils.RotateElements(doc, ids, Line.CreateUnbound(Vector(args.GetProperty("pivot_ft")), XYZ.BasisZ),
                args.GetProperty("degrees").GetDouble() * Math.PI / 180);
        if (copy) ids = ElementTransformUtils.CopyElements(doc, ids, transform!.Origin).ToArray();

        object Read()
        {
            List<object> measured = [];
            foreach (var id in ids)
            {
                token.ThrowIfCancellationRequested();
                var e = doc.GetElement(id) ?? throw new InvalidOperationException($"Lost element {id.Value}.");
                if (expected.TryGetValue(id.Value, out var point) && (Anchor(e) is not XYZ actual || actual.DistanceTo(point) > 1e-6))
                    throw new InvalidOperationException($"Element {id.Value} is not at its requested position. Check constraints and any later move or rotation.");
                var f = e as FamilyInstance;
                if ((hasHand && f?.HandFlipped != hand.GetBoolean()) || (hasFacing && f?.FacingFlipped != facing.GetBoolean())
                    || (op == "set_element_pinned" && e.Pinned != Flag(args, "pinned")))
                    throw new InvalidOperationException($"Revit did not retain the desired state for {id.Value}.");
                if (measured.Count < 100) measured.Add(new
                {
                    element_id = id.Value, unique_id = e.UniqueId, location_ft = Location(e), pinned = e.Pinned,
                    hand_flipped = f?.HandFlipped, facing_flipped = f?.FacingFlipped,
                    hand_axis = f?.HandOrientation is XYZ h ? Point(h) : null, facing_axis = f?.FacingOrientation is XYZ v ? Point(v) : null
                });
            }
            return new { count = ids.Length, checked_anchors = expected.Count, elements = measured, truncated = ids.Length > measured.Count };
        }
        object Review(ReviewRows budget)
        {
            int shown = budget.Take(ids.Length);
            var changes = ids.Take(shown).Select((id, i) =>
            {
                token.ThrowIfCancellationRequested();
                var e = doc.GetElement(id);
                return new { element_id = id.Value, element = ReviewElement(e),
                    before = copy ? null : prior[i], after = TransformState(e, op) };
            });
            return new { count = ids.Length, checked_anchors = expected.Count, transforms = changes, truncated = shown < ids.Length };
        }
        return new(Read, ids.Select(id => id.Value).ToArray(), ResultIds: ids, RelativeChanges: relative, Review: Review);
    }

    private static BimResult Delete(Document doc, ElementId[] ids, JsonElement args, CancellationToken token, bool schedule = false)
    {
        int max = Number(args, "max_count", 20);
        if (ids.Length > max) throw new ArgumentException($"Target count exceeds max_count={max}.");
        var expected = Ids(args, "expected_dependent_ids").Select(x => new ElementId(x)).ToArray();
        bool unpin = Flag(args, "unpin_before_delete");
        var info = new List<object>();
        foreach (var id in ids.Concat(expected))
        {
            token.ThrowIfCancellationRequested();
            var e = doc.GetElement(id) ?? throw new ArgumentException($"Missing element {id.Value}.");
            if (e is ElementType or Level or Grid or Autodesk.Revit.DB.ProjectInfo or RevitLinkInstance or Group or Material or BasePoint
                || (e is View && !(schedule && e is ViewSchedule && ids.Contains(id))))
                throw new ArgumentException($"Protected {e.GetType().Name} {id.Value}.");
            CheckEditable(e, unpin);
            info.Add(new { element_id = id.Value, category = e.Category?.Name, name = e.Name, pinned = e.Pinned,
                mark = e.get_Parameter(BuiltInParameter.ALL_MODEL_MARK)?.AsString(), dependent = !ids.Contains(id) });
            if (e.Pinned && ids.Contains(id)) e.Pinned = false;
        }
        var removed = doc.Delete(ids);
        if (ids.Except(removed).Any()) throw new InvalidOperationException("Revit did not delete every requested element.");
        // Delete() includes temporary dimensions created by selecting a wall.
        // Only DocumentChanged identifies persistent deletions. Check all of
        // them against the requested IDs and the explicit dependent list.
        long[] additional = [];
        string? Check(long[] actual)
        {
            var requested = ids.Select(id => id.Value).ToHashSet();
            if (requested.Except(actual).Any()) return "Revit did not confirm deletion of every target.";
            var candidates = removed.Select(id => id.Value).ToHashSet();
            additional = actual.Where(i => candidates.Contains(i) && !requested.Contains(i)).ToArray();
            if (requested.Count + additional.Length > max)
                return $"Would delete {requested.Count + additional.Length} elements, above max_count={max}.";
            return additional.ToHashSet().SetEquals(expected.Select(id => id.Value)) ? null :
                "Review dependents. Provide their exact IDs in expected_dependent_ids to include them.";
        }
        return new(() => new
        {
            targets = info, deleted_count = ids.Length + additional.Length, dependent_count = additional.Length,
            dependent_ids = additional.Take(500), truncated = additional.Length > 500
        }, AllowedDeletes: removed, CheckDeleted: Check);
    }
}
