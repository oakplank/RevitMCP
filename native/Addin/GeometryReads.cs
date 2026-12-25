using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace RevitMCP.Addin;

internal static partial class ModelTools
{
    private static object GeometryPage(UIDocument ui, BimSession session, string op, JsonElement args, CancellationToken token)
    {
        var doc = session.Document;
        var ids = session.Resolve(ui, args, token);
        if (op == "find_intersections") return Intersections(session, ids, args, token);
        var hosts = op == "get_element_relationships" && Flag(args, "include_dependents")
            ? HostedFamilies(doc, ids.Skip(Number(args, "offset", 0)).Take(Number(args, "limit", 25)), token)
            : null;
        int inconclusive = 0;
        var openingCounts = new Dictionary<string, int>();
        var data = Page(args, "elements", ids, id =>
        {
            token.ThrowIfCancellationRequested();
            var e = doc.GetElement(id) ?? throw new ArgumentException($"Missing element {id.Value}.");
            if (op == "check_wall_openings")
            {
                var check = WallOpening.Inspect(e);
                openingCounts[check.Status] = openingCounts.GetValueOrDefault(check.Status) + 1;
                if (check.Status is "unknown" or "unconfirmed") inconclusive++;
                return new { element_id = e.Id.Value, host_id = (e as FamilyInstance)?.Host?.Id.Value, opening = check.Report() };
            }
            return op switch
            {
                "get_element_locations" => Placement(e, args),
                "get_element_relationships" => Relationships(e, args, hosts),
                "get_related_element_properties" => RelatedParameters(e, args),
                "get_element_materials" => Materials(e),
                _ => throw new ArgumentException("Unknown geometry query.")
            };
        }, 25);
        if (op == "check_wall_openings")
        {
            data["status_counts"] = openingCounts;
            Coverage(data, ids.Length, inconclusive, []);
        }
        if (op == "get_element_locations") data["length_unit"] = Text(args, "length_unit") ?? "ft";
        return data;
    }

    private static object Placement(Element e, JsonElement args)
    {
        string unit = Text(args, "length_unit") ?? "ft";
        double scale = UnitUtils.ConvertFromInternalUnits(1, DisplayUnit(unit));
        double[] Scaled(XYZ p) => Point(p * scale);
        object? placement = null;
        if (e.Location is LocationPoint site)
        {
            double? degrees = null;
            try { degrees = site.Rotation * 180 / Math.PI; }
            catch (Autodesk.Revit.Exceptions.InvalidOperationException) { } // Rooms and groups have points but no rotation.
            placement = new { point = Scaled(site.Point), rotation_degrees = degrees };
        }
        if (e.Location is LocationCurve { Curve: { } curve })
        {
            var values = CurveInfo(curve);
            foreach (var key in new[] { "start", "end", "center", "midpoint" })
                if (values.GetValueOrDefault(key) is double[] point) values[key] = point.Select(v => v * scale).ToArray();
            foreach (var key in new[] { "radius", "length" })
                if (values.GetValueOrDefault(key) is double value) values[key] = value * scale;
            placement = values;
        }
        var view = args.TryGetProperty("view_id", out _) ? Required<View>(e.Document, args, "view_id") : null;
        using var box = Flag(args, "include_bounding_box", true) ? e.get_BoundingBox(view) : null;
        var family = e as FamilyInstance;
        var instance = (e as Instance)?.GetTransform();
        var adaptive = new List<object>();
        if (Flag(args, "include_adaptive_points") && family != null && AdaptiveComponentInstanceUtils.IsAdaptiveComponentInstance(family))
            foreach (var id in AdaptiveComponentInstanceUtils.GetInstancePlacementPointElementRefIds(family))
                if (e.Document.GetElement(id) is ReferencePoint p) adaptive.Add(new { id = id.Value, point = Scaled(p.Position) });
        return new
        {
            element_id = e.Id.Value, unique_id = e.UniqueId, category = e.Category?.Name, location = placement, pinned = e.Pinned,
            bounds = box == null ? null : new { min = Scaled(box.Min), max = Scaled(box.Max) },
            origin = instance == null ? null : Scaled(instance.Origin),
            hand_axis = family?.HandOrientation is XYZ h ? Point(h) : null,
            facing_axis = family?.FacingOrientation is XYZ f ? Point(f) : null,
            hand_flipped = family?.HandFlipped, facing_flipped = family?.FacingFlipped, mirrored = family?.Mirrored,
            adaptive_points = adaptive
        };
    }

    private static IEnumerable<(string Kind, Element Item, int Depth)> Parents(Element source, int depth)
    {
        var seen = new HashSet<ElementId> { source.Id };
        var queue = new Queue<(Element E, int Depth)>();
        queue.Enqueue((source, 0));
        while (queue.TryDequeue(out var entry))
        {
            if (entry.Depth >= depth || entry.E is not FamilyInstance f) continue;
            foreach (var (role, related) in new[] { ("host", f.Host), ("super_component", f.SuperComponent) })
            {
                if (related == null || !seen.Add(related.Id)) continue;
                yield return (role, related, entry.Depth + 1);
                queue.Enqueue((related, entry.Depth + 1));
            }
        }
    }

    private static object Identity(Element e) => new
    {
        element_id = e.Id.Value, revit_class = e.GetType().Name, category = e.Category?.Name,
        name = e.Name, type_id = IdValue(e.GetTypeId())
    };

    // A face-hosted family can survive deletion of the host. Revit then omits
    // it from both dependents and inserts. Ask each instance for its actual
    // host once for the requested page, only for the extended query.
    private static Dictionary<ElementId, List<ElementId>> HostedFamilies(Document doc, IEnumerable<ElementId> page, CancellationToken token)
    {
        var result = page.Distinct().ToDictionary(i => i, _ => new List<ElementId>());
        if (result.Count == 0) return result;
        using var collector = new FilteredElementCollector(doc);
        foreach (FamilyInstance child in collector.OfClass(typeof(FamilyInstance)))
        {
            token.ThrowIfCancellationRequested();
            if (child.Host is { } host && result.TryGetValue(host.Id, out var children)) children.Add(child.Id);
        }
        return result;
    }

    private static object Relationships(Element e, JsonElement args, Dictionary<ElementId, List<ElementId>>? hosts)
    {
        var family = e as FamilyInstance;
        var doc = e.Document;
        int max = Number(args, "max_children", 50);
        var inserts = (e as HostObject)?.FindInserts(true, true, true, true) ?? [];
        using var familyFilter = new ElementClassFilter(typeof(FamilyInstance));
        IEnumerable<ElementId> hosted = hosts != null ? hosts[e.Id] : e is HostObject
            ? e.GetDependentElements(familyFilter).Where(id => doc.GetElement(id) is FamilyInstance f && f.Host?.Id == e.Id) : [];
        var children = (family?.GetSubComponentIds() ?? []).Concat(inserts).Concat(hosted)
            .Distinct().OrderBy(i => i.Value).ToArray();
        var deps = Flag(args, "include_dependents") ? e.GetDependentElements(null).Where(i => i != e.Id).OrderBy(i => i.Value).ToArray() : null;
        return new
        {
            element_id = e.Id.Value, host_id = family?.Host?.Id.Value, parent_id = family?.SuperComponent?.Id.Value,
            level_id = IdValue(e.LevelId), group_id = IdValue(e.GroupId), owner_view_id = IdValue(e.OwnerViewId),
            room_id = family?.Room?.Id.Value, from_room_id = family?.FromRoom?.Id.Value, to_room_id = family?.ToRoom?.Id.Value,
            parents = Parents(e, Number(args, "max_depth", 5)).Select(p => new { kind = p.Kind, depth = p.Depth, element = Identity(p.Item) }).ToArray(),
#if !REVIT2025
            attached_top_ids = (e as Wall)?.GetAttachmentIds(AttachmentLocation.Top).Select(i => i.Value).ToArray(),
            attached_base_ids = (e as Wall)?.GetAttachmentIds(AttachmentLocation.Base).Select(i => i.Value).ToArray(),
#endif
            checked_hosted_families = hosts != null, insert_count = inserts.Count, child_count = children.Length, children = children.Take(max).Select(doc.GetElement).OfType<Element>().Select(Identity).ToArray(),
            dependent_count = deps?.Length, dependent_ids = deps?.Take(max).Select(i => i.Value).ToArray()
        };
    }

    private static object RelatedParameters(Element e, JsonElement args)
    {
        var doc = e.Document;
        var names = Names(args, "related_parameter_names");
        var source = Names(args, "source_parameter_names");
        var related = Parents(e, Number(args, "max_depth", 5)).ToList();
        if (doc.GetElement(e.LevelId) is Level level) related.Add(("level", level, 1));
        return new
        {
            element_id = e.Id.Value,
            source = source.Length == 0 ? null : Parameters(e, doc.GetElement(e.GetTypeId()) as ElementType, source),
            related = related.Select(r => new
            {
                kind = r.Kind, depth = r.Depth, element = Identity(r.Item),
                typed_properties = Parameters(r.Item, doc.GetElement(r.Item.GetTypeId()) as ElementType, names)
            }).ToArray()
        };
    }

    private static object Materials(Element e)
    {
        var doc = e.Document;
        var host = e as HostObjAttributes ?? doc.GetElement(e.GetTypeId()) as HostObjAttributes;
        using var assembly = host?.GetCompoundStructure();
        var materials = new List<object>();
        foreach (bool paint in new[] { false, true })
        foreach (var id in e.GetMaterialIds(paint))
        {
            if (doc.GetElement(id) is not Material material) continue;
            materials.Add(new
            {
                material_id = id.Value, name = material.Name, color = Hex(material.Color), transparency = material.Transparency,
                painted = paint, area_sq_ft = e.GetMaterialArea(id, paint), volume_cu_ft = paint ? (double?)null : e.GetMaterialVolume(id)
            });
        }
        return new
        {
            element_id = e.Id.Value, materials,
            layers = assembly?.GetLayers().Select((layer, index) => new
            {
                index, function = layer.Function.ToString(), width_ft = layer.Width, material_id = IdValue(layer.MaterialId),
                name = doc.GetElement(layer.MaterialId)?.Name
            }).ToArray()
        };
    }

    private static void Coverage(Dictionary<string, object?> page, int sources, int inconclusive, List<string> notes)
    {
        int count = (int)page["count"]!;
        page["checked"] = count - inconclusive;
        page["not_checked"] = sources - count + inconclusive;
        if (count < sources) notes.Add($"{sources - count} sources outside this page. Check all pages starting at offset 0.");
        if (inconclusive != 0) notes.Add($"{inconclusive} sources have no conclusive check. Inspect their individual results.");
        page["complete"] = notes.Count == 0;
        if (notes.Count > 0) page["coverage_note"] = string.Join(" ", notes);
    }

    // The selection can change even when no transaction changed the model.
    // Bind subsequent pages to the ordered sources and the exact target placement.
    private static string IntersectionScan(BimSession session, long revision, ElementId[] ids, JsonElement args,
        ElementId? viewId, RevitLinkInstance? link, Document target, Transform? placement,
        long[]? viewTargets, IEnumerable<int> closedWorksets)
    {
        static double[] Coordinates(XYZ point) => [point.X, point.Y, point.Z];
        using var version = link == null ? null : Document.GetDocumentVersion(target);
        var scope = JsonSerializer.SerializeToUtf8Bytes(new
        {
            session.BoundId, revision, sources = ids.Select(i => i.Value), view = viewId?.Value,
            max_hits = Number(args, "max_hits", 50), viewTargets, closedWorksets,
            categories = Names(args, "category_names").Order(StringComparer.OrdinalIgnoreCase),
            link = link?.Id.Value, document = link == null ? null : DocumentId(target),
            version = version?.VersionGUID, saves = version?.NumberOfSaves,
            transform = placement == null ? null : new[] { Coordinates(placement.Origin),
                Coordinates(placement.BasisX), Coordinates(placement.BasisY), Coordinates(placement.BasisZ) }
        });
        string scan = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(scope).AsSpan(0, 12));
        if (Text(args, "scan_id") is { } expected && expected != scan)
            throw new ArgumentException("The intersection scan changed. Check the model, link, selection and scope. Discard earlier pages and start at offset 0 without scan_id.");
        return scan;
    }

    private static object Intersections(BimSession session, ElementId[] ids, JsonElement args, CancellationToken token)
    {
        var doc = session.Document;
        var link = args.TryGetProperty("link_instance_id", out _) ? Required<RevitLinkInstance>(doc, args, "link_instance_id") : null;
        var target = link == null ? doc : LoadedLink(link);
        using var placement = link?.GetTransform();
        using var toLink = placement?.Inverse;
        var viewId = args.TryGetProperty("view_id", out var view) ? new ElementId(ParseId(view)) : null;
        if (viewId != null && !FilteredElementCollector.IsViewValidForElementIteration(doc, viewId))
            throw new ArgumentException($"Cannot check targets in view {viewId.Value}. Use a host model view.");
        long revision = session.Revision();
        FilteredElementCollector Candidates() => viewId == null ? new(target) : new(doc, viewId);

        // IsElementSupported alone can accept a level. The interference filter also
        // checks its category. Test target categories once, outside the source loop.
        var targets = new HashSet<ElementId>();
        var unsupported = new List<string>();
        var empty = new List<string>();
        foreach (string name in Names(args, "category_names").Distinct(StringComparer.OrdinalIgnoreCase))
        {
            token.ThrowIfCancellationRequested();
            var category = CategoryId(target, name);
            using var probe = Candidates();
            var sample = probe.WhereElementIsNotElementType().OfCategoryId(category).FirstElement();
            if (sample == null) empty.Add(name);
            else if (!ElementIntersectsFilter.IsCategorySupported(sample)) unsupported.Add(name);
            else targets.Add(category);
        }

        int skipped = 0, invalidSources = 0, sourcesWithHits = 0, reportedHits = 0;
        bool truncated = false;
        int max = Number(args, "max_hits", 50);
        using var categories = targets.Count == 0 ? null : new ElementMulticategoryFilter(targets);
        // Temporary hide/isolate can change a view's targets without a model edit.
        using var pool = categories == null ? null : Candidates().WhereElementIsNotElementType().WherePasses(categories);
        var viewTargets = viewId == null ? null : pool?.ToElementIds().Select(id => id.Value).Order().ToArray();
        int targetCount = viewTargets?.Length ?? pool?.GetElementCount() ?? 0;
        using var worksets = target.IsWorkshared ? new FilteredWorksetCollector(target) : null;
        var closed = worksets?.OfKind(WorksetKind.UserWorkset).ToWorksets().Where(w => !w.IsOpen)
            .Select(w => new { id = w.Id.IntegerValue, name = w.Name }).OrderBy(w => w.id).ToArray() ?? [];
        string scan = IntersectionScan(session, revision, ids, args, viewId, link, target, placement,
            viewTargets, closed.Select(w => w.id));
        int nearbyPairs = 0, sourcesWithNearby = 0;
        string format = Text(args, "format") ?? "full";
        var rows = new List<object>();
        var pairs = format == "pairs" ? new List<long[]>() : null;
        var categoryCounts = new Dictionary<string, int>();
        var small = new List<object>();
        int smallCount = 0;
        void Check(ElementId id)
        {
            token.ThrowIfCancellationRequested();
            var source = doc.GetElement(id) ?? throw new ArgumentException($"Missing element {id.Value}.");
            void Skip(string reason, bool supported = false)
            {
                skipped++;
                if (!supported) invalidSources++;
                rows.Add(new { element_id = id.Value, supported, @checked = false, reason });
            }
            if (!ElementIntersectsFilter.IsCategorySupported(source) || !ElementIntersectsFilter.IsElementSupported(source))
            {
                Skip("Unsupported Revit interference source.");
                return;
            }
            if (categories == null)
            {
                Skip("No supported target instances in scope.", supported: true);
                return;
            }
            IntersectionHit[] items;
            string? gap = null;
            if (toLink == null)
            {
                using var collector = Candidates();
                using var filter = new ElementIntersectsElementFilter(source);
                items = collector.WhereElementIsNotElementType().WherePasses(categories)
                    .WherePasses(filter).Where(x => x.Id != id).Take(max + 1).Select(e => new IntersectionHit(e)).ToArray();
            }
            else
            {
                (items, gap, int nearby) = LinkedIntersections(source, target, toLink, categories, max, token);
                nearbyPairs += nearby;
                if (nearby > 0) sourcesWithNearby++;
                if (gap != null) skipped++;
            }
            if (items.Length > 0) sourcesWithHits++;
            reportedHits += Math.Min(max, items.Length);
            truncated |= items.Length > max;
            foreach (var hit in items.Take(max))
            {
                var item = hit.Target;
                string category = item.Category?.Name ?? "Unknown";
                categoryCounts[category] = categoryCounts.GetValueOrDefault(category) + 1;
                pairs?.Add([id.Value, item.Id.Value]);
                if (hit.VolumeMm3 < 1000)
                {
                    smallCount++;
                    if (small.Count < 10)
                        small.Add(new { source_element_id = id.Value, linked_element_id = item.Id.Value,
                            source_part_id = hit.SourcePartId, first_overlap_mm3 = hit.VolumeMm3 });
                }
            }
            if (pairs != null)
            {
                if (gap != null || items.Length > max)
                    rows.Add(new { element_id = id.Value, @checked = gap == null, reason = gap, truncated = items.Length > max });
                return;
            }
            if (format == "hits" && items.Length == 0 && gap == null) return;
            object Hit(IntersectionHit hit)
            {
                var e = hit.Target;
                return link == null ? Identity(e) : new
                {
                    link_instance_id = link.Id.Value, linked_element_id = e.Id.Value, revit_class = e.GetType().Name,
                    category = e.Category?.Name, name = e.Name, linked_type_id = IdValue(e.GetTypeId()),
                    source_part_id = hit.SourcePartId, first_overlap_mm3 = hit.VolumeMm3
                };
            }
            var hits = items.Take(max).Select(Hit).ToArray();
            if (gap != null)
                rows.Add(new { element_id = id.Value, supported = true, @checked = false, reason = gap, hits, truncated = items.Length > max });
            else rows.Add(new { element_id = id.Value, supported = true, hits, truncated = items.Length > max });
        }

        int offset = Number(args, "offset", 0), limit = Number(args, "limit", 50);
        int requested = Math.Clamp(ids.Length - offset, 0, limit), count = 0;
        // Yield between sources so a page of complex families does not occupy
        // Revit for the duration of the entire job. Never skip a source.
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        while (count < requested && (count == 0 || elapsed.ElapsedMilliseconds < 4000))
        {
            Check(ids[offset + count]);
            count++;
        }
        var page = pairs == null ? PageRows("elements", rows, ids.Length, offset, limit, count)
            : PageRows("pairs", pairs, ids.Length, offset, limit, count);
        if (count < requested) page["page_time_limited"] = true;
        page["scope"] = link == null ? "host" : "link";
        page["scan_id"] = scan;
        page["model_revision"] = revision;
        page["page_inconclusive"] = skipped;
        page["outside_page"] = ids.Length - count;
        page["hits_by_category"] = categoryCounts;
        page["target_count"] = targetCount;
        if (link == null)
        {
            page["method"] = "revit_interference";
            ReportUnscannedLinks(doc, page);
        }
        else
        {
            page["link_instance_id"] = link.Id.Value;
            page["link_name"] = link.Name;
            page["method"] = "fine_solid_overlap";
            page["nearby_pairs"] = nearbyPairs;
            page["sources_with_nearby_targets"] = sourcesWithNearby;
            if (smallCount > 0)
            {
                page["small_first_overlap_count"] = smallCount;
                page["small_first_overlap_samples"] = small;
            }
        }
        if (viewId != null) page["view_id"] = viewId.Value;
        page["unsupported"] = invalidSources;
        page["sources_with_hits"] = sourcesWithHits;
        page["reported_hits"] = reportedHits;
        page["hits_truncated"] = truncated;
        var notes = new List<string>();
        if (closed.Length > 0)
        {
            page["closed_target_workset_count"] = closed.Length;
            page["closed_target_worksets"] = closed.Take(10);
            notes.Add("Some target worksets are closed. Revit can still return hits there. Check with those worksets open before ruling out other hits.");
        }
        if (empty.Count > 0) page["empty_categories"] = empty;
        if (unsupported.Count > 0)
        {
            page["unsupported_categories"] = unsupported;
            notes.Add("Revit cannot check some target categories. See unsupported_categories.");
        }
        if (targets.Count == 0) notes.Add("No supported target instances in scope. Check the selected model, view and categories.");
        if (truncated) notes.Add("Some sources have more hits than max_hits. Increase it or narrow the categories.");
        if (ids.Length == 0) notes.Add("No source elements. Check the selection or stored set.");
        page["page_complete"] = (int)page["count"]! > 0 && skipped == 0 && notes.Count == 0;
        Coverage(page, ids.Length, skipped, notes);
        if (format != "full")
        {
            page["format"] = format;
            page["source_count"] = count;
            page["count"] = pairs?.Count ?? rows.Count;
        }
        if (pairs != null)
        {
            page["columns"] = new[] { "source_element_id", link == null ? "target_element_id" : "linked_element_id" };
            page["source_issues"] = rows;
        }
        string scope = link != null
            ? "Host sources include attached parts, insulation and lining. Fine solids in this link only. Keep link_instance_id. Check separate target parts by category."
            : "Host Revit interference rules can skip joined geometry, separate parts and fine detail.";
        if (link != null && nearbyPairs == 0 && targetCount > 0 && count > skipped)
            scope += " No linked target bounds came near the checked sources on this page. Check link placement and categories.";
        if (page.ContainsKey("loaded_links_not_scanned") || page.ContainsKey("unloaded_links_not_scanned"))
            scope += " Check each loaded link separately with link_instance_id instead of view_id.";
        if (viewId == null) scope += " Includes all phases and design options.";
        if (link != null && (smallCount > 0 || format != "pairs" && reportedHits > 0))
            scope += " first_overlap_mm3 measures the first overlapping solid pair only. Review samples below 1,000 mm³.";
        page["coverage_note"] = string.Join(" ", notes.Append(scope));
        return page;
    }
}
