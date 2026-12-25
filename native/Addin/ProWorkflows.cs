using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Autodesk.Revit.UI;

namespace RevitMCP.Addin;

internal static partial class ModelTools
{
    private static bool RecoverableReadError(Exception e) =>
        e is Autodesk.Revit.Exceptions.ApplicationException or ArgumentException or InvalidOperationException or NotSupportedException or IOException;

    private static string? TryVisibleModelPath(Func<ModelPath?> read)
    {
        try
        {
            var path = read();
            return path == null ? null : ModelPathUtils.ConvertModelPathToUserVisiblePath(path);
        }
        catch (Exception e) when (RecoverableReadError(e))
        {
            return null;
        }
    }

    private static object GetProjectCoordinates(Document doc, JsonElement args)
    {
        BasePoint? projectBase = BasePoint.GetProjectBasePoint(doc);
        BasePoint? survey = BasePoint.GetSurveyPoint(doc);
        ProjectLocation? active = doc.ActiveProjectLocation;
        SiteLocation? site = doc.SiteLocation;

        object? basePointInfo = null;
        if (projectBase != null)
        {
            basePointInfo = new
            {
                element_id = projectBase.Id.Value,
                unique_id = projectBase.UniqueId,
                position_ft = Point(projectBase.Position),
                shared_position_ft = Point(projectBase.SharedPosition),
                clipped = projectBase.Clipped,
                is_shared = projectBase.IsShared
            };
        }
        object? surveyInfo = null;
        if (survey != null)
        {
            surveyInfo = new
            {
                element_id = survey.Id.Value,
                unique_id = survey.UniqueId,
                position_ft = Point(survey.Position),
                shared_position_ft = Point(survey.SharedPosition),
                clipped = survey.Clipped,
                is_shared = survey.IsShared
            };
        }

        object? locationInfo = null;
        if (active != null)
        {
            using var totalTransform = active.GetTotalTransform();
            var inverseTransform = totalTransform.Inverse;
            var projectPosition = active.GetProjectPosition(XYZ.Zero);
            double angle = projectPosition.Angle;
            locationInfo = new
            {
                element_id = active.Id.Value,
                name = active.Name,
                unique_id = active.UniqueId,
                east_west_ft = projectPosition.EastWest,
                north_south_ft = projectPosition.NorthSouth,
                elevation_ft = projectPosition.Elevation,
                angle_to_true_north_rad = angle,
                angle_to_true_north_degrees = angle * 180.0 / Math.PI,
                total_transform = new
                {
                    origin_ft = Point(totalTransform.Origin),
                    x_axis = Point(totalTransform.BasisX),
                    y_axis = Point(totalTransform.BasisY),
                    z_axis = Point(totalTransform.BasisZ),
                    mirrored = totalTransform.HasReflection,
                    rotation_about_z_degrees = Math.Atan2(totalTransform.BasisX.Y, totalTransform.BasisX.X) * 180.0 / Math.PI
                }
            };

            List<double[]>? toShared = null;
            if (args.TryGetProperty("internal_points_ft", out var internalPoints))
                toShared = internalPoints.EnumerateArray()
                    .Select(point => Point(inverseTransform.OfPoint(Vector(point)))).ToList();
            List<double[]>? toInternal = null;
            if (args.TryGetProperty("shared_points_ft", out var sharedPoints))
                toInternal = sharedPoints.EnumerateArray()
                    .Select(point => Point(totalTransform.OfPoint(Vector(point)))).ToList();

            object? siteInfo = null;
            if (site != null)
            {
                siteInfo = new
                {
                    latitude_rad = site.Latitude,
                    longitude_rad = site.Longitude,
                    latitude_degrees = site.Latitude * 180.0 / Math.PI,
                    longitude_degrees = site.Longitude * 180.0 / Math.PI,
                    time_zone = site.TimeZone,
                    place_name = site.PlaceName,
                    elevation = site.Elevation,
                    weather_station_name = site.WeatherStationName,
                    geo_coordinate_system_id = site.GeoCoordinateSystemId
                };
            }

            return new
            {
                status = "success",
                document_id = DocumentId(doc),
                length_unit = "feet",
                angle_unit = "radians_and_degrees",
                transform_direction = "GetTotalTransform() maps shared coordinates to internal model coordinates; its inverse maps internal model coordinates to shared coordinates.",
                project_base_point = basePointInfo,
                survey_point = surveyInfo,
                active_project_location = locationInfo,
                site_location = siteInfo,
                internal_points_to_shared_ft = toShared,
                shared_points_to_internal_ft = toInternal
            };
        }

        if (args.TryGetProperty("internal_points_ft", out _) || args.TryGetProperty("shared_points_ft", out _))
            throw new InvalidOperationException("The document has no active project location for coordinate transforms.");

        object? fallbackSite = null;
        if (site != null)
        {
            fallbackSite = new
            {
                latitude_rad = site.Latitude,
                longitude_rad = site.Longitude,
                latitude_degrees = site.Latitude * 180.0 / Math.PI,
                longitude_degrees = site.Longitude * 180.0 / Math.PI,
                time_zone = site.TimeZone,
                place_name = site.PlaceName,
                elevation = site.Elevation,
                weather_station_name = site.WeatherStationName,
                geo_coordinate_system_id = site.GeoCoordinateSystemId
            };
        }
        return new
        {
            status = "success",
            document_id = DocumentId(doc),
            length_unit = "feet",
            angle_unit = "radians_and_degrees",
            project_base_point = basePointInfo,
            survey_point = surveyInfo,
            active_project_location = (object?)null,
            site_location = fallbackSite,
            internal_points_to_shared_ft = (List<double[]>?)null,
            shared_points_to_internal_ft = (List<double[]>?)null
        };
    }

    private static object GetWorksetDetails(UIDocument ui, JsonElement args, CancellationToken token)
    {
        var doc = ui.Document;
        if (!doc.IsWorkshared)
        {
            return new
            {
                status = "success",
                document_id = DocumentId(doc),
                workshared = false,
                worksets = Array.Empty<object>(),
                count = 0,
                active_workset_id = (int?)null,
                view_id = (long?)null,
                view_name = (string?)null,
                element_counts_included = false
            };
        }

        View? view = args.TryGetProperty("view_id", out _) || args.TryGetProperty("view_name", out _)
            ? ResolveView(ui, args)
            : WorkingView.Current(ui);
        bool includeCounts = Flag(args, "include_element_counts");

        Dictionary<int, int>? counts = null;
        if (includeCounts)
        {
            counts = new Dictionary<int, int>();
            using var collector = new FilteredElementCollector(doc);
            foreach (var element in collector.WhereElementIsNotElementType())
            {
                token.ThrowIfCancellationRequested();
                var worksetId = element.WorksetId;
                if (worksetId == WorksetId.InvalidWorksetId || worksetId == null) continue;
                int key = worksetId.IntegerValue;
                counts[key] = counts.GetValueOrDefault(key) + 1;
            }
        }

        using var worksetCollector = new FilteredWorksetCollector(doc);
        var userWorksets = worksetCollector.OfKind(WorksetKind.UserWorkset).ToWorksets()
            .OrderBy(w => w.Id.IntegerValue).ToArray();
        var activeId = doc.GetWorksetTable().GetActiveWorksetId();

        var rows = userWorksets.Select(workset =>
        {
            string? visibility = null;
            if (view != null)
            {
                try { visibility = view.GetWorksetVisibility(workset.Id).ToString(); }
                catch (Exception e) when (RecoverableReadError(e)) { visibility = null; }
            }
            return new
            {
                id = workset.Id.IntegerValue,
                unique_id = workset.UniqueId.ToString(),
                name = workset.Name,
                is_open = workset.IsOpen,
                is_editable = workset.IsEditable,
                owner = workset.Owner,
                is_default_workset = workset.IsDefaultWorkset,
                is_visible_by_default = workset.IsVisibleByDefault,
                active = workset.Id == activeId,
                view_visibility = visibility,
                element_count = includeCounts && counts != null ? counts.GetValueOrDefault(workset.Id.IntegerValue) : (int?)null
            };
        }).ToArray();

        return new
        {
            status = "success",
            document_id = DocumentId(doc),
            workshared = true,
            worksets = rows,
            count = rows.Length,
            active_workset_id = activeId == WorksetId.InvalidWorksetId ? (int?)null : activeId.IntegerValue,
            view_id = view?.Id.Value,
            view_name = view?.Name,
            element_counts_included = includeCounts
        };
    }

    private static BimResult CreateWorksetEdit(Document doc, JsonElement args)
    {
        if (!doc.IsWorkshared)
            throw new InvalidOperationException("The document is not workshared. Enable worksharing before creating worksets.");
        string name = Nonblank(args, "name");
        if (!WorksetTable.IsWorksetNameUnique(doc, name))
            throw new ArgumentException($"A workset named '{name}' already exists.");
        var workset = Workset.Create(doc, name);
        if (workset == null)
            throw new InvalidOperationException("Revit did not create the workset.");
        var worksetId = workset.Id;
        object Read()
        {
            var actual = doc.GetWorksetTable().GetWorkset(worksetId);
            if (actual == null || actual.Name != name || actual.Kind != WorksetKind.UserWorkset)
                throw new InvalidOperationException("Workset readback failed. No changes kept.");
            return new
            {
                workset_id = actual.Id.IntegerValue,
                unique_id = actual.UniqueId.ToString(),
                name = actual.Name,
                kind = actual.Kind.ToString(),
                is_open = actual.IsOpen,
                is_editable = actual.IsEditable,
                owner = actual.Owner,
                is_default_workset = actual.IsDefaultWorkset,
                is_visible_by_default = actual.IsVisibleByDefault
            };
        }
        // Workset.Create produces a WorksetId rather than ElementIds, so DocumentChanged reports 0 element edits.
        return new(Read, ForceChanged: true, Unrecorded: true);
    }

    private static BimResult SetElementWorksetEdit(UIDocument ui, BimSession session, JsonElement args, CancellationToken token)
    {
        var doc = session.Document;
        if (!doc.IsWorkshared)
            throw new InvalidOperationException("The document is not workshared.");
        Workset workset;
        if (Text(args, "workset_name") is string worksetName)
        {
            using var wsCollector = new FilteredWorksetCollector(doc);
            var matches = wsCollector.OfKind(WorksetKind.UserWorkset).ToWorksets()
                .Where(w => w.Name.Equals(worksetName, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            if (matches.Length != 1)
                throw new ArgumentException($"Missing or ambiguous user workset '{worksetName}'. Use get_workset_details and workset_id.");
            workset = matches[0];
        }
        else
        {
            var requestedId = new WorksetId(args.GetProperty("workset_id").GetInt32());
            var found = doc.GetWorksetTable().GetWorkset(requestedId);
            if (found == null || found.Kind != WorksetKind.UserWorkset)
                throw new ArgumentException($"No user workset exists with workset_id={requestedId.IntegerValue}.");
            workset = found;
        }
        var worksetId = workset.Id;
        bool skipReadOnly = Flag(args, "skip_read_only");
        var ids = RequiredTargets(ui, session, args, token);
        var attempted = new List<ElementId>(ids.Length);
        var previous = new Dictionary<long, long?>();
        var skippedReasons = new SortedDictionary<string, int>();
        var skippedRows = new List<object>();
        int skippedTotal = 0;

        void Skip(Element element, string reason)
        {
            skippedTotal++;
            skippedReasons[reason] = skippedReasons.GetValueOrDefault(reason) + 1;
            if (skippedRows.Count < 500)
                skippedRows.Add(new { element_id = element.Id.Value, category = element.Category?.Name, reason });
        }

        foreach (var id in ids)
        {
            token.ThrowIfCancellationRequested();
            var element = doc.GetElement(id) ?? throw new ArgumentException($"Element {id.Value} was not found.");
            var parameter = element.get_Parameter(BuiltInParameter.ELEM_PARTITION_PARAM);
            if (parameter == null)
            {
                if (skipReadOnly) { Skip(element, "unsupported"); continue; }
                throw new ArgumentException($"Element {id.Value} does not support workset assignment.");
            }
            if (parameter.IsReadOnly)
            {
                if (skipReadOnly) { Skip(element, "read_only"); continue; }
                throw new InvalidOperationException($"The workset of element {id.Value} is read-only. Set skip_read_only=true to skip read-only elements.");
            }
            attempted.Add(id);
            previous[id.Value] = element.WorksetId == WorksetId.InvalidWorksetId ? (long?)null : element.WorksetId.IntegerValue;
            if (element.WorksetId == worksetId) continue;
            if (!parameter.Set(worksetId.IntegerValue))
                throw new InvalidOperationException($"Revit refused to change the workset of element {id.Value}.");
        }
        object Read()
        {
            var rows = new List<object>();
            foreach (var id in attempted)
            {
                var element = doc.GetElement(id) ?? throw new InvalidOperationException($"Lost element {id.Value}.");
                if (element.WorksetId != worksetId)
                    throw new InvalidOperationException($"Workset readback failed for element {id.Value}. Rolled back.");
                if (rows.Count < 500)
                    rows.Add(new
                    {
                        element_id = id.Value,
                        previous_workset_id = previous[id.Value],
                        workset_id = element.WorksetId.IntegerValue
                    });
            }
            return new
            {
                workset_id = worksetId.IntegerValue,
                workset_name = workset.Name,
                count = attempted.Count,
                changed_count = previous.Count(pair => pair.Value != worksetId.IntegerValue),
                skipped_count = skippedTotal,
                skipped_reasons = skippedReasons,
                skipped_elements = skippedRows,
                skipped_truncated = skippedTotal > skippedRows.Count,
                elements = rows,
                truncated = attempted.Count > 500
            };
        }
        return new(Read, attempted.Select(id => id.Value).ToArray());
    }

    private static BimResult SetElementPhaseEdit(UIDocument ui, BimSession session, JsonElement args, CancellationToken token)
    {
        var doc = session.Document;
        bool hasCreated = args.TryGetProperty("created_phase_id", out var createdField);
        bool hasDemolished = args.TryGetProperty("demolished_phase_id", out var demolishedField);
        bool clearDemolished = Flag(args, "clear_demolished");
        if (hasDemolished && clearDemolished)
            throw new ArgumentException("Use either demolished_phase_id or clear_demolished=true, not both.");
        if (!hasCreated && !hasDemolished && !clearDemolished)
            throw new ArgumentException("Specify created_phase_id, demolished_phase_id, or clear_demolished=true.");

        Phase? createdPhase = hasCreated ? Required<Phase>(doc, args, "created_phase_id") : null;
        Phase? demolishedPhase = hasDemolished ? Required<Phase>(doc, args, "demolished_phase_id") : null;
        ElementId createdTarget = createdPhase?.Id ?? ElementId.InvalidElementId;
        ElementId demolishedTarget = demolishedPhase?.Id ?? ElementId.InvalidElementId;
        var ids = RequiredTargets(ui, session, args, token);

        var elements = new Element[ids.Length];
        var previousCreated = new long?[ids.Length];
        var previousDemolished = new long?[ids.Length];
        for (int i = 0; i < ids.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var id = ids[i];
            var element = doc.GetElement(id) ?? throw new ArgumentException($"Element {id.Value} was not found.");
            elements[i] = element;
            if (!element.HasPhases())
                throw new ArgumentException($"Element {id.Value} does not have phase parameters.");
            if (!element.ArePhasesModifiable())
                throw new InvalidOperationException($"Phase properties of element {id.Value} cannot be modified.");
            if (hasCreated)
            {
                var parameter = element.get_Parameter(BuiltInParameter.PHASE_CREATED);
                if (parameter == null || parameter.IsReadOnly)
                    throw new InvalidOperationException($"Phase Created of element {id.Value} is read-only or unavailable.");
                if (!element.IsPhaseCreatedValid(createdTarget))
                    throw new ArgumentException($"Phase {createdTarget.Value} is not valid as Phase Created for element {id.Value}.");
            }
            if (hasDemolished || clearDemolished)
            {
                var parameter = element.get_Parameter(BuiltInParameter.PHASE_DEMOLISHED);
                if (parameter == null || parameter.IsReadOnly)
                    throw new InvalidOperationException($"Phase Demolished of element {id.Value} is read-only or unavailable.");
                if (hasDemolished && !element.IsPhaseDemolishedValid(demolishedTarget))
                    throw new ArgumentException($"Phase {demolishedTarget.Value} is not valid as Phase Demolished for element {id.Value}.");
            }
            previousCreated[i] = IdValue(element.CreatedPhaseId);
            previousDemolished[i] = IdValue(element.DemolishedPhaseId);
        }

        for (int i = 0; i < elements.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var element = elements[i];
            if (hasCreated && element.CreatedPhaseId != createdTarget)
                element.CreatedPhaseId = createdTarget;
            if ((hasDemolished || clearDemolished) && element.DemolishedPhaseId != demolishedTarget)
                element.DemolishedPhaseId = demolishedTarget;
        }

        object Read()
        {
            var rows = new List<object>();
            for (int i = 0; i < ids.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                var id = ids[i];
                var element = doc.GetElement(id) ?? throw new InvalidOperationException($"Lost element {id.Value}.");
                if ((hasCreated && element.CreatedPhaseId != createdTarget) ||
                    ((hasDemolished || clearDemolished) && element.DemolishedPhaseId != demolishedTarget))
                    throw new InvalidOperationException($"Phase readback failed for element {id.Value}. Rolled back.");
                if (rows.Count < 500)
                    rows.Add(new
                    {
                        element_id = id.Value,
                        previous_created_phase_id = previousCreated[i],
                        created_phase_id = IdValue(element.CreatedPhaseId),
                        previous_demolished_phase_id = previousDemolished[i],
                        demolished_phase_id = IdValue(element.DemolishedPhaseId)
                    });
            }
            return new
            {
                count = ids.Length,
                created_phase_id = hasCreated ? createdTarget.Value : (long?)null,
                created_phase_name = createdPhase?.Name,
                demolished_phase_id = hasDemolished ? demolishedTarget.Value : (long?)null,
                demolished_phase_name = demolishedPhase?.Name,
                cleared_demolished = clearDemolished,
                elements = rows,
                truncated = ids.Length > 500
            };
        }
        return new(Read, ids.Select(id => id.Value).ToArray());
    }

    private sealed record LinkTypeDetails(
        RevitLinkType Type, string? SavedPath, string? AbsolutePath, string? PathType,
        string? FileStatus, bool? Loaded, bool? RoomBounding, string? ReferenceError);

    private static bool? LinkRoomBounding(RevitLinkType? type)
    {
        if (type == null) return null;
        try
        {
            var parameter = type.get_Parameter(BuiltInParameter.WALL_ATTR_ROOM_BOUNDING);
            return parameter == null ? null : parameter.AsInteger() != 0;
        }
        catch (Exception e) when (RecoverableReadError(e)) { return null; }
    }

    private static LinkTypeDetails DescribeLinkType(Document doc, RevitLinkType type)
    {
        string? savedPath = null, absolutePath = null, pathType = null, status = null, error = null;
        try { pathType = type.PathType.ToString(); }
        catch (Exception e) when (RecoverableReadError(e)) { error = e.Message; }
        try
        {
            var reference = type.GetExternalFileReference();
            if (reference != null && reference.IsValidObject)
            {
                savedPath = TryVisibleModelPath(() => reference.GetPath());
                absolutePath = TryVisibleModelPath(() => reference.GetAbsolutePath());
                try { pathType ??= reference.PathType.ToString(); }
                catch (Exception e) when (RecoverableReadError(e)) { error ??= e.Message; }
                try { status = reference.GetLinkedFileStatus().ToString(); }
                catch (Exception e) when (RecoverableReadError(e)) { error ??= e.Message; }
            }
            else error ??= "External file reference is unavailable.";
        }
        catch (Exception e) when (RecoverableReadError(e)) { error ??= e.Message; }
        if (status == null)
        {
            try { status = type.GetLinkedFileStatus().ToString(); }
            catch (Exception e) when (RecoverableReadError(e)) { error ??= e.Message; }
        }
        bool? loaded = null;
        try { loaded = RevitLinkType.IsLoaded(doc, type.Id); }
        catch (Exception e) when (RecoverableReadError(e)) { error ??= e.Message; }
        return new LinkTypeDetails(type, savedPath, absolutePath, pathType, status, loaded, LinkRoomBounding(type), error);
    }

    private static object InspectRevitLinks(Document doc, JsonElement args, CancellationToken token)
    {
        bool includeCounts = Flag(args, "include_element_counts");
        using var typeCollector = new FilteredElementCollector(doc);
        var linkTypes = typeCollector.OfClass(typeof(RevitLinkType)).Cast<RevitLinkType>()
            .OrderBy(type => type.Id.Value).ToArray();
        var typeDetails = new Dictionary<long, LinkTypeDetails>();
        foreach (var type in linkTypes)
        {
            token.ThrowIfCancellationRequested();
            typeDetails[type.Id.Value] = DescribeLinkType(doc, type);
        }

        using var instanceCollector = new FilteredElementCollector(doc);
        var instances = instanceCollector.OfClass(typeof(RevitLinkInstance)).Cast<RevitLinkInstance>()
            .OrderBy(link => link.Id.Value).ToArray();
        var instanceCounts = instances.GroupBy(link => link.GetTypeId().Value)
            .ToDictionary(group => group.Key, group => group.Count());
        var countCache = new Dictionary<long, int>();

        int LinkedElementCount(RevitLinkInstance link, RevitLinkType? type, Document linked)
        {
            long key = type?.Id.Value ?? link.GetTypeId().Value;
            if (countCache.TryGetValue(key, out int cached)) return cached;
            token.ThrowIfCancellationRequested();
            using var collector = new FilteredElementCollector(linked);
            collector.WhereElementIsNotElementType();
            int count = collector.GetElementCount();
            countCache[key] = count;
            return count;
        }

        var result = Page(args, "links", instances, link =>
        {
            token.ThrowIfCancellationRequested();
            var type = doc.GetElement(link.GetTypeId()) as RevitLinkType;
            LinkTypeDetails? details = type != null && typeDetails.TryGetValue(type.Id.Value, out var found) ? found : null;
            var linked = link.GetLinkDocument();
            using var transform = link.GetTransform();
            int? linkedCount = includeCounts && linked != null ? LinkedElementCount(link, type, linked) : null;
            return new
            {
                link_instance_id = link.Id.Value,
                link_unique_id = link.UniqueId,
                link_type_id = type?.Id.Value ?? link.GetTypeId().Value,
                name = link.Name,
                type_name = type?.Name,
                saved_path = details?.SavedPath,
                absolute_path = details?.AbsolutePath,
                path_type = details?.PathType,
                linked_file_status = details?.FileStatus,
                loaded = linked != null,
                is_nested_link = type?.IsNestedLink,
                room_bounding = details?.RoomBounding,
                pinned = link.Pinned,
                linked_document_title = linked?.Title,
                linked_element_count = linkedCount,
                to_host = new
                {
                    origin_ft = Point(transform.Origin),
                    x_axis = Point(transform.BasisX),
                    y_axis = Point(transform.BasisY),
                    z_axis = Point(transform.BasisZ),
                    mirrored = transform.HasReflection,
                    rotation_about_z_degrees = Math.Atan2(transform.BasisX.Y, transform.BasisX.X) * 180.0 / Math.PI
                },
                external_reference_error = details?.ReferenceError
            };
        }, 100);

        result["document_id"] = DocumentId(doc);
        result["include_element_counts"] = includeCounts;
        result["link_instance_count"] = instances.Length;
        result["link_type_count"] = linkTypes.Length;
        result["link_types"] = linkTypes.Select(type =>
        {
            var details = typeDetails[type.Id.Value];
            return new
            {
                link_type_id = type.Id.Value,
                link_type_unique_id = type.UniqueId,
                name = type.Name,
                is_nested_link = type.IsNestedLink,
                locally_unloaded = type.LocallyUnloaded,
                path_type = details.PathType,
                saved_path = details.SavedPath,
                absolute_path = details.AbsolutePath,
                linked_file_status = details.FileStatus,
                loaded = details.Loaded,
                room_bounding = details.RoomBounding,
                instance_count = instanceCounts.GetValueOrDefault(type.Id.Value),
                external_reference_error = details.ReferenceError
            };
        }).ToArray();
        return result;
    }

    private static bool IsGraphicalView(View view)
    {
        if (view.IsTemplate || view is ViewSheet or ViewSchedule) return false;
        return view.ViewType is not (ViewType.ProjectBrowser or ViewType.SystemBrowser or ViewType.Internal or
            ViewType.DrawingSheet or ViewType.Schedule or ViewType.ColumnSchedule or ViewType.PanelSchedule or
            ViewType.CostReport or ViewType.LoadsReport or
            ViewType.SystemsAnalysisReport or ViewType.Report or ViewType.Undefined);
    }

    private static object AuditModelHealth(Document doc, JsonElement args, CancellationToken token)
    {
        int maxIssues = Number(args, "max_issues_per_group", 20);
        bool includeUnusedFamilies = Flag(args, "include_unused_families", true);
        string[] markCategories = args.TryGetProperty("check_duplicate_marks_categories", out var categoryInput)
            ? categoryInput.EnumerateArray().Select(value => value.GetString()!.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
            : ["OST_Doors", "OST_Windows", "OST_Rooms"];

        var markRules = new Dictionary<long, (string DisplayName, string CategoryKey, BuiltInParameter Parameter)>();
        foreach (var name in markCategories)
        {
            if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Category names must be nonblank.");
            var categoryId = CategoryId(doc, name);
            var category = doc.Settings.Categories.Cast<Category>().FirstOrDefault(c => c.Id == categoryId);
            BuiltInCategory? builtIn = null;
            try { if (category != null) builtIn = category.BuiltInCategory; }
            catch (Exception e) when (RecoverableReadError(e)) { }
            bool isRoom = builtIn == BuiltInCategory.OST_Rooms;
            var parameter = isRoom ? BuiltInParameter.ROOM_NUMBER : BuiltInParameter.ALL_MODEL_MARK;
            markRules[categoryId.Value] = (name, builtIn?.ToString() ?? name, parameter);
        }

        var families = new List<Family>();
        using (var familyCollector = new FilteredElementCollector(doc))
        {
            foreach (var family in familyCollector.OfClass(typeof(Family)).Cast<Family>())
            {
                token.ThrowIfCancellationRequested();
                families.Add(family);
            }
        }
        families = families.OrderBy(family => family.Id.Value).ToList();
        var familyByType = new Dictionary<long, Family?>();
        Family? FamilyOf(FamilyInstance instance)
        {
            var typeId = instance.GetTypeId();
            if (typeId == null || typeId == ElementId.InvalidElementId) return null;
            if (familyByType.TryGetValue(typeId.Value, out var cached)) return cached;
            var family = (doc.GetElement(typeId) as FamilySymbol)?.Family;
            familyByType[typeId.Value] = family;
            return family;
        }

        var warningGroups = new Dictionary<(string Description, FailureSeverity Severity), (int Count, HashSet<long> Ids)>();
        int warningTotal = 0, errorWarnings = 0, plainWarnings = 0;
        foreach (var warning in doc.GetWarnings())
        {
            token.ThrowIfCancellationRequested();
            warningTotal++;
            var severity = warning.GetSeverity();
            if (severity == FailureSeverity.Error) errorWarnings++;
            else if (severity == FailureSeverity.Warning) plainWarnings++;
            var description = warning.GetDescriptionText() ?? "";
            var key = (description, severity);
            if (!warningGroups.TryGetValue(key, out var group)) group = (0, new HashSet<long>());
            group.Count++;
            foreach (var failingId in warning.GetFailingElements()) group.Ids.Add(failingId.Value);
            warningGroups[key] = group;
        }

        int roomsTotal = 0, roomsUnplaced = 0, roomsNotEnclosed = 0;
        var unplacedRoomIds = new List<long>();
        var notEnclosedRoomIds = new List<long>();
        int importedCad = 0, linkedCad = 0;
        var importedCadSamples = new List<(long Id, string? Name, long? OwnerViewId, string? OwnerViewName, bool ViewSpecific)>();
        var linkedCadSamples = new List<(long Id, string? Name, long? OwnerViewId, string? OwnerViewName, bool ViewSpecific)>();
        var graphicalViews = new List<(long Id, string Name, string ViewType, bool HasTemplate)>();
        var placedViews = new HashSet<long>();
        int withoutTemplateCount = 0;
        var inPlaceInstanceIds = new List<long>();
        var placedByFamily = new Dictionary<long, int>();
        int linkTotal = 0, linkLoaded = 0, linkUnloaded = 0, linkUnpinned = 0;
        var unloadedLinkIds = new List<long>();
        var duplicateValues = new Dictionary<(long CategoryId, string Value), List<long>>();

        using (var collector = new FilteredElementCollector(doc))
        {
            collector.WhereElementIsNotElementType();
            foreach (var element in collector)
            {
                token.ThrowIfCancellationRequested();
                long? categoryKey = element.Category is { } elementCategory ? elementCategory.Id.Value : null;
                if (categoryKey is long cid && markRules.TryGetValue(cid, out var rule))
                {
                    var parameter = element.get_Parameter(rule.Parameter);
                    if (parameter != null && parameter.HasValue)
                    {
                        string? raw = parameter.StorageType == StorageType.String ? parameter.AsString() : parameter.AsValueString();
                        string? value = raw?.Trim();
                        if (!string.IsNullOrEmpty(value))
                        {
                            var key = (cid, value);
                            if (!duplicateValues.TryGetValue(key, out var owners))
                                duplicateValues[key] = owners = [];
                            owners.Add(element.Id.Value);
                        }
                    }
                }

                switch (element)
                {
                    case Room room:
                        roomsTotal++;
                        if (room.Location == null)
                        {
                            roomsUnplaced++;
                            unplacedRoomIds.Add(room.Id.Value);
                        }
                        else if (room.Area <= 0)
                        {
                            roomsNotEnclosed++;
                            notEnclosedRoomIds.Add(room.Id.Value);
                        }
                        break;
                    case ImportInstance import:
                    {
                        long? ownerId = IdValue(import.OwnerViewId);
                        string? ownerName = ownerId is long oid ? doc.GetElement(new ElementId(oid))?.Name : null;
                        var sample = (import.Id.Value, import.Name, ownerId, ownerName, import.ViewSpecific);
                        if (import.IsLinked)
                        {
                            linkedCad++;
                            linkedCadSamples.Add(sample);
                        }
                        else
                        {
                            importedCad++;
                            importedCadSamples.Add(sample);
                        }
                        break;
                    }
                    case RevitLinkInstance link:
                        linkTotal++;
                        if (link.GetLinkDocument() != null) linkLoaded++;
                        else
                        {
                            linkUnloaded++;
                            unloadedLinkIds.Add(link.Id.Value);
                        }
                        if (!link.Pinned) linkUnpinned++;
                        break;
                    case FamilyInstance instance:
                    {
                        var family = FamilyOf(instance);
                        if (family != null)
                        {
                            long familyId = family.Id.Value;
                            placedByFamily[familyId] = placedByFamily.GetValueOrDefault(familyId) + 1;
                            if (family.IsInPlace) inPlaceInstanceIds.Add(instance.Id.Value);
                        }
                        break;
                    }
                    case ViewSheet sheet:
                        if (!sheet.IsTemplate && !sheet.IsPlaceholder)
                            foreach (var placedId in sheet.GetAllPlacedViews()) placedViews.Add(placedId.Value);
                        break;
                    case ViewSchedule:
                        break;
                    case View view:
                        if (view.IsTemplate) break;
                        if (IsGraphicalView(view))
                        {
                            bool hasTemplate = IdValue(view.ViewTemplateId) != null;
                            if (!hasTemplate) withoutTemplateCount++;
                            graphicalViews.Add((view.Id.Value, view.Name, view.ViewType.ToString(), hasTemplate));
                        }
                        break;
                    case Family:
                        break;
                }
            }
        }

        var orderedViews = graphicalViews.OrderBy(view => view.Id).ToArray();
        var unplacedViews = orderedViews.Where(view => !placedViews.Contains(view.Id)).ToArray();
        var withoutTemplateViews = orderedViews.Where(view => !view.HasTemplate).ToArray();

        var editableFamilies = families.Where(family => family.IsEditable && !family.IsInPlace).ToArray();
        var unusedFamilies = editableFamilies.Where(family => !placedByFamily.ContainsKey(family.Id.Value))
            .OrderBy(family => family.Name, StringComparer.Ordinal).ThenBy(family => family.Id.Value).ToArray();
        var inPlaceFamilies = families.Where(family => family.IsInPlace)
            .OrderBy(family => family.Name, StringComparer.Ordinal).ThenBy(family => family.Id.Value).ToArray();

        var topWarningGroups = warningGroups
            .OrderByDescending(pair => pair.Value.Count)
            .ThenBy(pair => pair.Key.Description, StringComparer.Ordinal)
            .ThenBy(pair => pair.Key.Severity.ToString(), StringComparer.Ordinal)
            .Take(maxIssues)
            .Select(pair => new
            {
                description = pair.Key.Description,
                severity = pair.Key.Severity.ToString(),
                count = pair.Value.Count,
                sample_element_ids = pair.Value.Ids.OrderBy(id => id).Take(maxIssues).ToArray(),
                samples_truncated = pair.Value.Ids.Count > maxIssues
            }).ToArray();

        var duplicateGroups = duplicateValues.Where(pair => pair.Value.Count > 1)
            .Select(pair => new
            {
                CategoryId = pair.Key.CategoryId,
                Value = pair.Key.Value,
                Rule = markRules[pair.Key.CategoryId],
                Ids = pair.Value.OrderBy(id => id).ToArray()
            })
            .OrderByDescending(group => group.Ids.Length)
            .ThenBy(group => group.Rule.DisplayName, StringComparer.Ordinal)
            .ThenBy(group => group.Value, StringComparer.Ordinal)
            .ToArray();

        object CadSample((long Id, string? Name, long? OwnerViewId, string? OwnerViewName, bool ViewSpecific) sample) =>
            new
            {
                element_id = sample.Id,
                name = sample.Name,
                owner_view_id = sample.OwnerViewId,
                owner_view_name = sample.OwnerViewName,
                view_specific = sample.ViewSpecific
            };

        object? unusedFamiliesResult = null;
        if (includeUnusedFamilies)
        {
            unusedFamiliesResult = new
            {
                editable_family_count = editableFamilies.Length,
                count = unusedFamilies.Length,
                families = unusedFamilies.Take(maxIssues).Select(family => new
                {
                    family_id = family.Id.Value,
                    name = family.Name,
                    category = family.FamilyCategory?.Name
                }).ToArray(),
                truncated = unusedFamilies.Length > maxIssues
            };
        }

        string? centralPath = null;
        if (doc.IsWorkshared)
        {
            ModelPath? central = null;
            try { central = doc.GetWorksharingCentralModelPath(); }
            catch (Exception e) when (RecoverableReadError(e)) { central = null; }
            if (central != null) centralPath = TryVisibleModelPath(() => central);
        }

        return new
        {
            status = "success",
            document_id = DocumentId(doc),
            max_issues_per_group = maxIssues,
            warnings = new
            {
                total = warningTotal,
                error_count = errorWarnings,
                warning_count = plainWarnings,
                other_severity_count = warningTotal - errorWarnings - plainWarnings,
                group_count = warningGroups.Count,
                top_groups = topWarningGroups
            },
            rooms = new
            {
                total = roomsTotal,
                placed = roomsTotal - roomsUnplaced,
                unplaced = roomsUnplaced,
                not_enclosed = roomsNotEnclosed,
                enclosed = roomsTotal - roomsUnplaced - roomsNotEnclosed,
                unplaced_sample_ids = unplacedRoomIds.OrderBy(id => id).Take(maxIssues).ToArray(),
                not_enclosed_sample_ids = notEnclosedRoomIds.OrderBy(id => id).Take(maxIssues).ToArray(),
                samples_truncated = unplacedRoomIds.Count > maxIssues || notEnclosedRoomIds.Count > maxIssues
            },
            cad = new
            {
                imported_count = importedCad,
                linked_count = linkedCad,
                imported_samples = importedCadSamples.OrderBy(sample => sample.Id).Take(maxIssues).Select(CadSample).ToArray(),
                linked_samples = linkedCadSamples.OrderBy(sample => sample.Id).Take(maxIssues).Select(CadSample).ToArray(),
                truncated = importedCadSamples.Count > maxIssues || linkedCadSamples.Count > maxIssues
            },
            in_place_families = new
            {
                count = inPlaceFamilies.Length,
                instance_count = inPlaceInstanceIds.Count,
                families = inPlaceFamilies.Take(maxIssues).Select(family => new
                {
                    family_id = family.Id.Value,
                    name = family.Name,
                    category = family.FamilyCategory?.Name
                }).ToArray(),
                instance_ids = inPlaceInstanceIds.OrderBy(id => id).Take(maxIssues).ToArray(),
                truncated = inPlaceFamilies.Length > maxIssues || inPlaceInstanceIds.Count > maxIssues
            },
            views = new
            {
                total = orderedViews.Length,
                unplaced_on_sheets_count = unplacedViews.Length,
                views_without_template_count = withoutTemplateCount,
                unplaced_samples = unplacedViews.Take(maxIssues).Select(view => new
                {
                    view_id = view.Id,
                    name = view.Name,
                    view_type = view.ViewType
                }).ToArray(),
                without_template_samples = withoutTemplateViews.Take(maxIssues).Select(view => new
                {
                    view_id = view.Id,
                    name = view.Name,
                    view_type = view.ViewType
                }).ToArray(),
                truncated = unplacedViews.Length > maxIssues || withoutTemplateViews.Length > maxIssues
            },
            unused_families = unusedFamiliesResult,
            links = new
            {
                total = linkTotal,
                loaded = linkLoaded,
                unloaded = linkUnloaded,
                unpinned = linkUnpinned,
                unloaded_sample_ids = unloadedLinkIds.OrderBy(id => id).Take(maxIssues).ToArray()
            },
            duplicate_marks = new
            {
                checked_categories = markCategories,
                duplicate_group_count = duplicateGroups.Length,
                duplicate_element_count = duplicateGroups.Sum(group => group.Ids.Length),
                groups = duplicateGroups.Take(maxIssues).Select(group => new
                {
                    category = group.Rule.DisplayName,
                    category_key = group.Rule.CategoryKey,
                    parameter = group.Rule.Parameter.ToString(),
                    value = group.Value,
                    count = group.Ids.Length,
                    element_ids = group.Ids.Take(maxIssues).ToArray(),
                    ids_truncated = group.Ids.Length > maxIssues
                }).ToArray(),
                truncated = duplicateGroups.Length > maxIssues
            },
            worksharing = new
            {
                is_workshared = doc.IsWorkshared,
                central_path = centralPath
            }
        };
    }
}
