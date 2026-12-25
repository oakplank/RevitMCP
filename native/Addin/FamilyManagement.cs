using System.Text.Json;
using Autodesk.Revit.DB;

namespace RevitMCP.Addin;

internal static partial class ModelTools
{
    // Deterministic non-interactive policy for family loading that records
    // actual callback decisions rather than echoing caller flags.
    private sealed class FamilyLoadPolicy(bool overwrite, bool overwriteValues, bool rejectSharedConflicts = false) : IFamilyLoadOptions
    {
        internal bool FamilyFoundCalled { get; private set; }
        internal bool FamilyWasInUse { get; private set; }
        internal bool OverwriteAccepted { get; private set; }
        internal bool OverwroteParameterValues { get; private set; }
        internal List<string> SharedConflicts { get; } = [];
        internal bool SharedConflictRejected { get; private set; }

        public bool OnFamilyFound(bool familyInUse, out bool overwriteParameterValues)
        {
            FamilyFoundCalled = true;
            FamilyWasInUse = familyInUse;
            overwriteParameterValues = overwrite && overwriteValues;
            OverwriteAccepted = overwrite;
            OverwroteParameterValues = overwriteParameterValues;
            return overwrite;
        }

        public bool OnSharedFamilyFound(Family sharedFamily, bool familyInUse, out FamilySource source, out bool overwriteParameterValues)
        {
            SharedConflicts.Add(sharedFamily.Name);
            source = FamilySource.Project;
            if (rejectSharedConflicts)
            {
                SharedConflictRejected = true;
                overwriteParameterValues = false;
                return false;
            }
            overwriteParameterValues = overwrite && overwriteValues;
            return overwrite;
        }
    }

    private sealed record FamilyFaceCandidate(string StableReference, XYZ Normal, XYZ Point, XYZ Direction,
        double AreaSqFt, long? MaterialId);

    private static bool FamilyInvalidPath(string path)
    {
        if (path.IndexOfAny(Path.GetInvalidPathChars()) >= 0) return true;
        var invalid = Path.GetInvalidFileNameChars();
        string root;
        try { root = Path.GetPathRoot(path) ?? ""; } catch (ArgumentException) { return true; }
        var remainder = root.Length > 0 && path.StartsWith(root, StringComparison.Ordinal)
            ? path[root.Length..] : path;
        foreach (var segment in remainder.Split(
            new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries))
            if (segment.IndexOfAny(invalid) >= 0) return true;
        return false;
    }

    private static bool? FamilyFlagValue(Family family, BuiltInParameter key)
    {
        var parameter = family.get_Parameter(key);
        if (parameter == null) return null;
        return parameter.StorageType switch
        {
            StorageType.Integer => parameter.AsInteger() != 0,
            StorageType.String => parameter.AsString() switch
            {
                string s when s.Equals("Yes", StringComparison.OrdinalIgnoreCase) ||
                    s.Equals("True", StringComparison.OrdinalIgnoreCase) || s == "1" => true,
                string s when s.Equals("No", StringComparison.OrdinalIgnoreCase) ||
                    s.Equals("False", StringComparison.OrdinalIgnoreCase) || s == "0" => false,
                _ => null
            },
            _ => null
        };
    }

    private static object FamilyHostingSummary(FamilyPlacementType placement, Category? category)
    {
        bool opening = category?.BuiltInCategory is BuiltInCategory.OST_Doors or BuiltInCategory.OST_Windows;
        return placement switch
        {
            FamilyPlacementType.OneLevelBased => new Dictionary<string, object?>
            {
                ["kind"] = "level_based",
                ["requires_host"] = false,
                ["description"] = "Placed on a level at a plan point; no host required. Optional offset sets elevation above the level and rotation_degrees sets orientation."
            },
            FamilyPlacementType.OneLevelBasedHosted => new Dictionary<string, object?>
            {
                ["kind"] = opening ? "wall_hosted_opening" : "hosted",
                ["requires_host"] = true,
                ["required_host_category"] = opening ? "straight_wall" : null,
                ["description"] = opening
                    ? "Doors and windows require a straight wall host. The placement point XY must lie on the wall axis within 1 mm; offset is the sill height above the level and is required for windows."
                    : "Requires a host element and a level. Supply host_id and a placement point relative to the host."
            },
            FamilyPlacementType.WorkPlaneBased => new Dictionary<string, object?>
            {
                ["kind"] = "work_plane_face_hosted",
                ["requires_host"] = true,
                ["required_host_category"] = "element_with_planar_face",
                ["description"] = "Requires host_id, a placement point on a planar face, offset from the level to the face, a tangent reference_direction and optionally a stable host_face reference."
            },
            _ => new Dictionary<string, object?>
            {
                ["kind"] = placement.ToString(),
                ["requires_host"] = null,
                ["description"] = "This placement type is not supported by place_family_instances."
            }
        };
    }

    private static List<object> FamilyTypeParameters(FamilySymbol symbol, CancellationToken token)
    {
        var rows = new List<object>();
        var parameters = symbol.Parameters.Cast<Parameter>()
            .Where(p => p.Definition != null && p.HasValue)
            .OrderBy(p => p.Definition.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p.Id.Value).Take(200);
        foreach (var parameter in parameters)
        {
            token.ThrowIfCancellationRequested();
            rows.Add(new
            {
                name = parameter.Definition.Name,
                parameter_id = parameter.Id.Value,
                storage_type = parameter.StorageType.ToString(),
                data_type = parameter.Definition.GetDataType().TypeId,
                value = Raw(parameter),
                display_value = parameter.AsValueString(),
                is_read_only = parameter.IsReadOnly,
                guid = parameter.IsShared ? parameter.GUID.ToString() : null
            });
        }
        return rows;
    }

    // Walk the symbol geometry without activating the symbol or mutating the document.
    private static (XYZ Min, XYZ Max)? FamilySymbolBounds(FamilySymbol symbol, CancellationToken token)
    {
        using var options = new Options { DetailLevel = ViewDetailLevel.Fine };
        var geometry = symbol.get_Geometry(options);
        if (geometry == null) return null;
        bool found = false;
        double minX = double.PositiveInfinity, minY = double.PositiveInfinity, minZ = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity, maxZ = double.NegativeInfinity;
        void Include(XYZ point)
        {
            found = true;
            minX = Math.Min(minX, point.X);
            minY = Math.Min(minY, point.Y);
            minZ = Math.Min(minZ, point.Z);
            maxX = Math.Max(maxX, point.X);
            maxY = Math.Max(maxY, point.Y);
            maxZ = Math.Max(maxZ, point.Z);
        }
        void Walk(GeometryElement? element, Transform transform, int depth)
        {
            if (element == null || depth > 12) return;
            foreach (var item in element)
            {
                token.ThrowIfCancellationRequested();
                if (item is GeometryInstance child)
                    Walk(child.GetSymbolGeometry(), transform.Multiply(child.Transform), depth + 1);
                if (item is Mesh mesh)
                    foreach (XYZ vertex in mesh.Vertices) Include(transform.OfPoint(vertex));
                if (item is not Solid solid) continue;
                foreach (Face face in solid.Faces)
                {
                    token.ThrowIfCancellationRequested();
                    using var faceMesh = face.Triangulate();
                    if (faceMesh == null) continue;
                    foreach (XYZ vertex in faceMesh.Vertices) Include(transform.OfPoint(vertex));
                }
            }
        }
        Walk(geometry, Transform.Identity, 0);
        return found ? (new XYZ(minX, minY, minZ), new XYZ(maxX, maxY, maxZ)) : null;
    }

    private static object InspectFamily(Document doc, JsonElement args, CancellationToken token)
    {
        bool hasFamily = args.TryGetProperty("family_id", out _);
        bool hasType = args.TryGetProperty("type_id", out _);
        if (hasFamily == hasType) throw new ArgumentException("Supply exactly one of family_id or type_id.");
        Family family;
        FamilySymbol? requested = null;
        if (hasType)
        {
            requested = Required<FamilySymbol>(doc, args, "type_id");
            family = requested.Family;
        }
        else
        {
            family = Required<Family>(doc, args, "family_id");
        }

        var symbols = family.GetFamilySymbolIds().OrderBy(id => id.Value)
            .Select(id => doc.GetElement(id)).OfType<FamilySymbol>().ToArray();
        var target = requested ?? symbols.FirstOrDefault(t => t.IsActive) ?? symbols.FirstOrDefault();
        var symbolIds = symbols.Select(s => s.Id.Value).ToHashSet();
        var category = family.FamilyCategory ?? family.Category;
        bool isTagFamily = category?.IsTagCategory == true || symbols.Any(s => s.Category?.IsTagCategory == true);
        var counts = new Dictionary<long, int>();
        var sampleInstances = new Dictionary<long, FamilyInstance>();
        TagUsageSummary? tagUsage = null;
        if (isTagFamily)
        {
            tagUsage = CollectTagUsage(doc, symbolIds, counts, token);
        }
        else
        {
            using var collector = new FilteredElementCollector(doc).OfClass(typeof(FamilyInstance));
            foreach (FamilyInstance instance in collector)
            {
                token.ThrowIfCancellationRequested();
                var instanceSymbol = instance.Symbol;
                if (instanceSymbol == null) continue;
                long symbolId = instanceSymbol.Id.Value;
                if (!symbolIds.Contains(symbolId)) continue;
                counts[symbolId] = counts.GetValueOrDefault(symbolId) + 1;
                if (!sampleInstances.ContainsKey(symbolId)) sampleInstances[symbolId] = instance;
            }
        }

        bool includeGeometry = Flag(args, "include_geometry", true);
        bool includeParameters = Flag(args, "include_type_parameters", true);
        bool includeTagLayout = Flag(args, "include_tag_layout");
        var types = symbols.Select(symbol =>
        {
            object? parameters = includeParameters ? FamilyTypeParameters(symbol, token) : null;
            return new
            {
                type_id = symbol.Id.Value,
                name = TypeName(symbol),
                family_name = symbol.FamilyName,
                is_active = symbol.IsActive,
                instance_count = counts.GetValueOrDefault(symbol.Id.Value),
                type_parameters = parameters
            };
        }).ToArray();

        object? geometry = null;
        if (includeGeometry)
        {
            if (target != null)
            {
                var bounds = FamilySymbolBounds(target, token);
                geometry = bounds == null
                    ? new Dictionary<string, object?>
                    {
                        ["geometry_available"] = false,
                        ["symbol_id"] = target.Id.Value,
                        ["reason"] = "No solid geometry is available on this family symbol without activating it."
                    }
                    : new Dictionary<string, object?>
                    {
                        ["geometry_available"] = true,
                        ["symbol_id"] = target.Id.Value,
                        ["bounds_ft"] = new { min = Point(bounds.Value.Min), max = Point(bounds.Value.Max) },
                        ["width_ft"] = bounds.Value.Max.X - bounds.Value.Min.X,
                        ["depth_ft"] = bounds.Value.Max.Y - bounds.Value.Min.Y,
                        ["height_ft"] = bounds.Value.Max.Z - bounds.Value.Min.Z,
                        ["origin_offset_ft"] = Point(bounds.Value.Min)
                    };
            }
            else
            {
                geometry = new Dictionary<string, object?>
                {
                    ["geometry_available"] = false,
                    ["reason"] = "Family has no loaded symbols."
                };
            }
        }

        FamilyInstance? connectorInstance = null;
        if (target != null && sampleInstances.TryGetValue(target.Id.Value, out var preferred)) connectorInstance = preferred;
        // A family can have placed instances of a different type. A type
        // inspection must never report another type's connector layout.
        if (connectorInstance == null && requested == null)
            foreach (var symbol in symbols)
                if (sampleInstances.TryGetValue(symbol.Id.Value, out var instance))
                {
                    connectorInstance = instance;
                    break;
                }
        var connectors = new List<object>();
        bool truncatedConnectors = false;
        using (var manager = connectorInstance?.MEPModel?.ConnectorManager)
        using (var ports = manager?.Connectors)
        if (ports != null)
        {
            foreach (Connector connector in ports)
            {
                token.ThrowIfCancellationRequested();
                if (connectors.Count >= 100) { truncatedConnectors = true; break; }
                // Logical and main surface connectors have no physical origin.
                // Leave unsupported properties unknown, not disconnected.
                T? Optional<T>(Func<T> get)
                {
                    try { return get(); }
                    catch (Exception ex) when (RecoverableReadError(ex)) { return default; }
                }
                var kind = connector.ConnectorType;
                bool physical = PhysicalPort(kind);
                connectors.Add(new
                {
                    id = connector.Id,
                    domain = connector.Domain.ToString(),
                    shape = physical ? Optional(() => connector.Shape.ToString()) : null,
                    connector_type = kind.ToString(),
                    origin_ft = physical ? Optional(() => Point(connector.Origin)) : null,
                    is_connected = physical ? Optional<bool?>(() => connector.IsConnected) : null,
                    description = Optional(() => connector.Description)
                });
            }
        }

        object? tagLayout = null;
        if (includeTagLayout)
            tagLayout = InspectTagLayout(doc, family, isTagFamily, token);

        return new
        {
            status = "success",
            family_id = family.Id.Value,
            family_name = family.Name,
            category = category?.Name,
            built_in_category = category?.BuiltInCategory.ToString(),
            category_type = category?.CategoryType.ToString(),
            is_tag_family = isTagFamily,
            placement_type = family.FamilyPlacementType.ToString(),
            hosting = FamilyHostingSummary(family.FamilyPlacementType, category),
            is_editable = family.IsEditable,
            is_in_place = family.IsInPlace,
            is_parametric = family.IsParametric,
            is_owner_family = family.IsOwnerFamily,
            family_flags = new
            {
                work_plane_based = FamilyFlagValue(family, BuiltInParameter.FAMILY_WORK_PLANE_BASED),
                always_vertical = FamilyFlagValue(family, BuiltInParameter.FAMILY_ALWAYS_VERTICAL),
                shared = FamilyFlagValue(family, BuiltInParameter.FAMILY_SHARED),
                allow_cut_with_voids = FamilyFlagValue(family, BuiltInParameter.FAMILY_ALLOW_CUT_WITH_VOIDS)
            },
            total_instances = counts.Values.Sum(),
            target_type_id = target?.Id.Value,
            types,
            geometry,
            mep_connectors = connectorInstance == null ? null : connectors,
            connector_sample_type_id = connectorInstance?.GetTypeId().Value,
            connector_note = connectorInstance == null ? "No placed instance of the requested type or family. Connector layout is unknown." : null,
            mep_connectors_truncated = truncatedConnectors,
            connector_instance_id = connectorInstance?.Id.Value,
            tag_usage = tagUsage?.ToPayload(),
            tag_layout = tagLayout
        };
    }

    // On an explicit family overwrite, Revit discards private embedded elements
    // inside the replaced family definition (and any dropped symbols of that
    // family). Top-level project elements are always returned by a project-wide
    // FilteredElementCollector; private embedded family-definition elements are
    // not. Inspect after preview rollback when the original IDs exist again.
    internal static long[] FilterFamilyOverwriteDeletes(Document doc, ElementId overwrittenFamilyId, long[] extraDeletedIds)
    {
        if (extraDeletedIds.Length == 0) return [];
        var idList = extraDeletedIds.Select(id => new ElementId(id)).ToList();
        HashSet<long> topLevel = [];
        using (var filter = new ElementIdSetFilter(idList))
        using (var instances = new FilteredElementCollector(doc).WhereElementIsNotElementType().WherePasses(filter))
            foreach (var id in instances.ToElementIds()) topLevel.Add(id.Value);
        using (var filter = new ElementIdSetFilter(idList))
        using (var types = new FilteredElementCollector(doc).WhereElementIsElementType().WherePasses(filter))
            foreach (var id in types.ToElementIds()) topLevel.Add(id.Value);

        var allowed = new List<long>();
        foreach (long id in extraDeletedIds)
        {
            var elem = doc.GetElement(new ElementId(id));
            if (elem == null) continue;
            if (elem.Id == overwrittenFamilyId)
            {
                allowed.Add(id);
                continue;
            }
            if (elem is FamilySymbol sym)
            {
                if (sym.Family.Id == overwrittenFamilyId) allowed.Add(id);
                continue;
            }
            if (elem.OwnerViewId != ElementId.InvalidElementId) continue;
            if (!topLevel.Contains(id))
            {
                allowed.Add(id);
                continue;
            }
            // Also allow embedded family-container internal types/elements that
            // have no model/view/project-style role.
            if (elem is not (View or HostObject or FamilyInstance or IndependentTag or SpatialElementTag
                or DatumPlane or Family or Material or SpatialElement or Group
                or RevitLinkInstance or ImportInstance or Viewport or ScheduleSheetInstance
                or Dimension or TextNote or DimensionType or WallType or FloorType
                or RoofType or CeilingType or Level or Grid)
                && (elem.Category == null || elem.Category.CategoryType == CategoryType.Internal))
            {
                allowed.Add(id);
            }
        }
        return allowed.ToArray();
    }

    private static Family? FindFamilyByName(Document doc, string familyName)
    {
        using var collector = new FilteredElementCollector(doc).OfClass(typeof(Family));
        foreach (Family candidate in collector)
            if (candidate.Name.Equals(familyName, StringComparison.OrdinalIgnoreCase))
                return candidate;
        return null;
    }

    private static PreparedBimEdit PrepareLoadFamily(Document doc, JsonElement args)
    {
        if (doc.IsFamilyDocument) throw new ArgumentException("Open a project to load families.");
        string path = Nonblank(args, "file_path");
        if (!path.EndsWith(".rfa", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("file_path must name a .rfa family file.");
        if (!Path.IsPathFullyQualified(path))
            throw new ArgumentException("file_path must be an absolute path.");
        if (FamilyInvalidPath(path))
            throw new ArgumentException("file_path contains invalid path characters.");
        if (!File.Exists(path)) throw new ArgumentException($"Family file not found: {path}");
        var attributes = File.GetAttributes(path);
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new ArgumentException("file_path must be a regular .rfa file, not a directory or reparse point.");
        var info = new FileInfo(path);
        if (info.Length <= 0 || info.Length > 128L * 1024 * 1024)
            throw new ArgumentException("Family file must be between 1 byte and 128 MiB.");

        string stagingDir = Path.Combine(StagingRoot(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stagingDir);
        string stagedPath = Path.Combine(stagingDir, Path.GetFileName(path));
        try
        {
            File.Copy(path, stagedPath, overwrite: true);
            string sha256 = PreparedBimEdit.ComputeSha256(stagedPath);
            string familyName = Path.GetFileNameWithoutExtension(stagedPath);
            var existing = FindFamilyByName(doc, familyName);
            return new PreparedBimEdit
            {
                TempDirectory = stagingDir,
                TempFilePath = stagedPath,
                ArtifactSha256 = sha256,
                ReviewInfo = new
                {
                    source_path = path,
                    family_name = familyName,
                    artifact_sha256 = sha256,
                    bytes = info.Length,
                    already_loaded = existing != null
                }
            };
        }
        catch
        {
            try { Directory.Delete(stagingDir, recursive: true); } catch { }
            throw;
        }
    }

    private static BimResult LoadFamilyEdit(Document doc, JsonElement args, PreparedBimEdit? prepared)
    {
        if (doc.IsFamilyDocument) throw new ArgumentException("Open a project to load families.");
        string sourcePath = Nonblank(args, "file_path");
        string path = prepared?.TempFilePath ?? throw new InvalidOperationException("Missing staged family artifact. Preview again.");
        string expectedName = Path.GetFileNameWithoutExtension(path);
        bool overwrite = Flag(args, "overwrite_existing");
        var priorFamily = FindFamilyByName(doc, expectedName);
        var priorId = priorFamily?.Id;
        var priorSymbols = priorFamily?.GetFamilySymbolIds().ToArray() ?? [];
        var policy = new FamilyLoadPolicy(overwrite, Flag(args, "overwrite_parameter_values"));
        var loadedSymbols = new List<FamilySymbol>();
        Family family;
        bool unchanged = false;
        if (args.TryGetProperty("symbol_names", out _))
        {
            var names = Names(args, "symbol_names");
            if (names.Length == 0) throw new ArgumentException("Supply at least one symbol name.");
            foreach (var name in names)
            {
                if (!doc.LoadFamilySymbol(path, name, policy, out FamilySymbol symbol) || symbol == null)
                    throw new InvalidOperationException(
                        $"Could not load family type '{name}' from '{sourcePath}'. Check the type name, or set overwrite_existing=true if it is already loaded.");
                loadedSymbols.Add(symbol);
            }
            family = loadedSymbols[0].Family;
        }
        else
        {
            if (!doc.LoadFamily(path, policy, out Family loaded) || loaded == null)
            {
                if (priorFamily != null && overwrite && !policy.FamilyFoundCalled)
                {
                    family = priorFamily;
                    unchanged = true;
                }
                else
                {
                    throw new InvalidOperationException(
                        $"Could not load family from '{sourcePath}'. It may already be loaded (set overwrite_existing=true to replace it) or the file may not be a readable family.");
                }
            }
            else
            {
                family = loaded;
            }
        }

        var familyId = family.Id;
        var loadedIds = loadedSymbols.Select(s => s.Id.Value).ToHashSet();
        var resultIds = new List<ElementId> { familyId };
        resultIds.AddRange(family.GetFamilySymbolIds().OrderBy(id => id.Value));
        object Read()
        {
            if (doc.GetElement(familyId) is not Family current)
                throw new InvalidOperationException("Loaded family is missing after load.");
            var symbols = current.GetFamilySymbolIds().OrderBy(id => id.Value).ToArray();
            if (symbols.Length == 0) throw new InvalidOperationException("Loaded family has no types.");
            var types = new List<object>();
            foreach (var id in symbols)
            {
                if (doc.GetElement(id) is not FamilySymbol symbol || symbol.Family.Id != familyId)
                    throw new InvalidOperationException($"Loaded family type {id.Value} is missing or belongs to another family.");
                types.Add(new { type_id = symbol.Id.Value, name = TypeName(symbol) });
            }
            if (loadedIds.Any(id => symbols.All(symbolId => symbolId.Value != id)))
                throw new InvalidOperationException("A requested family type is missing after load.");
            var category = current.FamilyCategory ?? current.Category;
            return new
            {
                family_id = current.Id.Value,
                family_name = current.Name,
                category = category?.Name,
                built_in_category = category?.BuiltInCategory.ToString(),
                placement_type = current.FamilyPlacementType.ToString(),
                types,
                overwritten = policy.FamilyFoundCalled && policy.OverwriteAccepted,
                overwrite_requested = overwrite,
                overwrote_parameter_values = policy.OverwroteParameterValues,
                family_was_in_use = policy.FamilyFoundCalled ? (bool?)policy.FamilyWasInUse : null,
                shared_family_conflicts = policy.SharedConflicts.ToArray(),
                unchanged,
                artifact_sha256 = prepared.ArtifactSha256
            };
        }
        return new(Read, [familyId.Value], AllowedDeletes: overwrite ? priorSymbols : null, ResultIds: resultIds.ToArray(),
            FilterRegeneratedDeletes: overwrite && priorId != null
                ? (d, extra) => FilterFamilyOverwriteDeletes(d, priorId, extra)
                : null);
    }

    private static XYZ FamilyFaceTangent(XYZ normal)
    {
        var candidate = Math.Abs(normal.Z) < 0.9 ? XYZ.BasisZ : XYZ.BasisX;
        var tangent = candidate.CrossProduct(normal);
        if (tangent.GetLength() < 1e-9) tangent = XYZ.BasisY.CrossProduct(normal);
        return tangent.Normalize();
    }

    private static List<FamilyFaceCandidate> FamilyPlanarFaces(Document doc, Element host, int maxFaces,
        CancellationToken token, out bool truncated)
    {
        var faces = new List<FamilyFaceCandidate>();
        var seen = new HashSet<string>();
        bool more = false;
        void Walk(GeometryElement? geometry, Transform transform, int depth)
        {
            if (geometry == null || depth > 12 || more) return;
            foreach (var item in geometry)
            {
                token.ThrowIfCancellationRequested();
                if (more) return;
                if (item is GeometryInstance child)
                {
                    Walk(child.GetSymbolGeometry(), transform.Multiply(child.Transform), depth + 1);
                    if (more) return;
                }
                if (item is not Solid solid) continue;
                foreach (Face face in solid.Faces)
                {
                    token.ThrowIfCancellationRequested();
                    if (more) return;
                    if (face is not PlanarFace plane || plane.Reference is not Reference reference) continue;
                    if (plane.Area <= 1e-9) continue;
                    var key = reference.ConvertToStableRepresentation(doc);
                    if (!seen.Add(key)) continue;
                    if (faces.Count >= maxFaces) { more = true; return; }
                    var normal = transform.OfVector(plane.FaceNormal).Normalize();
                    if (normal.IsZeroLength()) continue;
                    var point = transform.OfPoint(plane.Origin);
                    faces.Add(new FamilyFaceCandidate(key, normal, point, FamilyFaceTangent(normal), plane.Area,
                        IdValue(plane.MaterialElementId)));
                }
            }
        }
        using (var options = new Options { ComputeReferences = true, DetailLevel = ViewDetailLevel.Fine })
            Walk(host.get_Geometry(options), Transform.Identity, 0);
        truncated = more;
        return faces;
    }

    private static object ResolveFamilyPlacement(Document doc, JsonElement args, CancellationToken token)
    {
        var symbol = Required<FamilySymbol>(doc, args, "type_id");
        var family = symbol.Family;
        var placement = family.FamilyPlacementType;
        var category = symbol.Category ?? family.FamilyCategory;
        var builtInCategory = category?.BuiltInCategory;
        bool opening = builtInCategory is BuiltInCategory.OST_Doors or BuiltInCategory.OST_Windows;
        bool modelCategory = category?.CategoryType == CategoryType.Model;
        bool faceBased = placement == FamilyPlacementType.WorkPlaneBased;
        bool hosted = placement == FamilyPlacementType.OneLevelBasedHosted;
        bool levelBased = placement == FamilyPlacementType.OneLevelBased;
        bool supported = modelCategory &&
            placement is FamilyPlacementType.OneLevelBased or FamilyPlacementType.OneLevelBasedHosted or FamilyPlacementType.WorkPlaneBased;
        bool requiresHost = supported && (hosted || faceBased);
        int maxFaces = Number(args, "max_faces", 20);

        Level? level;
        bool levelSupplied = args.TryGetProperty("level_id", out _);
        if (levelSupplied)
        {
            level = Required<Level>(doc, args, "level_id");
        }
        else
        {
            using var levels = new FilteredElementCollector(doc).OfClass(typeof(Level));
            level = levels.Cast<Level>().OrderBy(l => l.ProjectElevation).ThenBy(l => l.Id.Value).FirstOrDefault();
        }

        Element? host = null;
        if (args.TryGetProperty("host_id", out _)) host = Required<Element>(doc, args, "host_id");

        var missing = new HashSet<string>();
        var faces = new List<FamilyFaceCandidate>();
        bool facesTruncated = false;
        var compatibility = new Dictionary<string, object?>();
        if (host == null)
        {
            compatibility["supplied"] = false;
            compatibility["compatible"] = supported && !requiresHost;
            compatibility["reason"] = !supported ? "This placement type is not supported by place_family_instances." :
                requiresHost ? "Supply host_id for this placement type." :
                "This placement type does not use a host.";
            if (requiresHost) missing.Add("host_id");
        }
        else
        {
            compatibility["supplied"] = true;
            compatibility["host_id"] = host.Id.Value;
            compatibility["host_category"] = host.Category?.Name;
            compatibility["host_type"] = host.GetType().Name;
            bool compatible;
            string reason;
            if (!requiresHost)
            {
                compatible = false;
                reason = levelBased ? "This family is level-based and does not accept host_id; omit host_id." :
                    "This placement type is not supported by place_family_instances.";
            }
            else if (opening)
            {
                if (host is Wall wall && wall.Location is LocationCurve { Curve: Line axis })
                {
                    compatible = true;
                    reason = "Host is a straight wall. Supply a placement point whose XY lies on the wall axis within 1 mm.";
                    compatibility["wall_axis_ft"] = CurveInfo(axis);
                }
                else
                {
                    compatible = false;
                    reason = "Doors and windows require a straight wall host (LocationCurve with a Line axis).";
                }
            }
            else if (hosted)
            {
                compatible = true;
                reason = "Host supplied. Revit will determine whether this element accepts the hosted family.";
            }
            else if (faceBased)
            {
                faces = FamilyPlanarFaces(doc, host, maxFaces, token, out facesTruncated);
                compatible = faces.Count > 0;
                reason = faces.Count > 0
                    ? "Host has planar faces. Pick a candidate face and pass its sample point, reference_direction and host_face."
                    : "No planar faces with stable references were found on this host.";
                compatibility["planar_face_count"] = faces.Count;
                compatibility["faces_truncated"] = facesTruncated;
            }
            else
            {
                compatible = false;
                reason = "This placement type is not supported by place_family_instances.";
            }
            compatibility["compatible"] = compatible;
            compatibility["reason"] = reason;
            if (requiresHost && !compatible) missing.Add("compatible_host");
        }

        var candidateFaces = faces.Select(f => new
        {
            stable_reference = f.StableReference,
            normal = Point(f.Normal),
            sample_point_ft = Point(f.Point),
            reference_direction = Point(f.Direction),
            area_sq_ft = f.AreaSqFt,
            material_id = f.MaterialId
        }).ToArray();

        Dictionary<string, object?>? template = null;
        if (supported)
        {
            var row = new Dictionary<string, object?>();
            if (faceBased)
            {
                row["host_id"] = host?.Id.Value;
                if (faces.Count > 0)
                {
                    var face = faces[0];
                    var offset = level == null ? 0.0 : face.Point.Z - level.ProjectElevation;
                    row["point"] = new[] { face.Point.X, face.Point.Y };
                    row["offset"] = offset;
                    row["reference_direction"] = Point(face.Direction);
                    row["host_face"] = face.StableReference;
                }
                else
                {
                    row["point"] = new[] { 0.0, 0.0 };
                    row["offset"] = 0.0;
                    row["reference_direction"] = new[] { 1.0, 0.0, 0.0 };
                    if (host != null) missing.Add("host_planar_face");
                }
            }
            else if (hosted)
            {
                row["host_id"] = host?.Id.Value;
                row["offset"] = 0.0;
                if (opening && host is Wall { Location: LocationCurve { Curve: Line wallAxis } })
                {
                    var midpoint = wallAxis.Evaluate(0.5, true);
                    row["point"] = new[] { midpoint.X, midpoint.Y };
                }
                else
                {
                    row["point"] = new[] { 0.0, 0.0 };
                }
            }
            else
            {
                row["point"] = new[] { 0.0, 0.0 };
                row["offset"] = 0.0;
            }
            template = new Dictionary<string, object?>
            {
                ["document_id"] = DocumentId(doc),
                ["level_id"] = level?.Id.Value,
                ["type_id"] = symbol.Id.Value,
                ["length_unit"] = "ft",
                ["placements"] = new[] { row }
            };
            if (level == null) missing.Add("level_id");
        }
        else
        {
            missing.Add("supported_placement_type");
        }

        var notes = new List<string>();
        if (!supported)
            notes.Add($"Placement type {placement} is not supported by place_family_instances; only OneLevelBased, OneLevelBasedHosted and WorkPlaneBased model families are supported.");
        if (!modelCategory) notes.Add("Only model categories (CategoryType.Model) are supported.");
        if (opening)
            notes.Add("Doors and windows require a straight wall host and a point on the wall axis within 1 mm. Windows require an explicit offset (sill height) in the placement row.");
        if (faceBased)
            notes.Add("WorkPlaneBased families require host_id, offset from the level to the planar face, a tangent reference_direction, and optionally host_face. Use candidate_faces from this result.");
        if (levelBased)
            notes.Add("Level-based families do not take host_id. offset is elevation above the level; rotation_degrees is optional and counterclockwise.");
        if (hosted && !opening)
            notes.Add("Hosted families require host_id and cannot use rotation_degrees.");
        if (supported)
            notes.Add("Hand and facing flips are applied after placement; reference_direction is only valid for WorkPlaneBased families.");

        return new
        {
            status = "success",
            type_id = symbol.Id.Value,
            type_name = TypeName(symbol),
            family_id = family.Id.Value,
            family_name = family.Name,
            level_id = level?.Id.Value,
            level_source = levelSupplied ? "supplied" : "lowest_level_default",
            host_id = host?.Id.Value,
            supported_by_place_family_instances = supported,
            requirements = new Dictionary<string, object?>
            {
                ["placement_type"] = placement.ToString(),
                ["category"] = category?.Name,
                ["built_in_category"] = builtInCategory?.ToString(),
                ["category_type"] = category?.CategoryType.ToString(),
                ["supported"] = supported,
                ["requires_level"] = true,
                ["requires_host"] = requiresHost,
                ["host_kind"] = opening ? "straight_wall" : faceBased ? "element_with_planar_face" :
                    hosted ? "host_element" : null,
                ["requires_host_id"] = requiresHost,
                ["requires_offset"] = faceBased || (opening && builtInCategory == BuiltInCategory.OST_Windows),
                ["offset_rule"] = faceBased
                    ? "Required: distance from level elevation to the planar face (site Z = level elevation + offset)."
                    : opening && builtInCategory == BuiltInCategory.OST_Windows
                        ? "Required: sill height above the level."
                        : opening ? "Optional: sill height above the level (defaults to 0)."
                            : levelBased ? "Optional: elevation above the level (defaults to 0)."
                                : "Optional: offset from level (defaults to 0).",
                ["requires_reference_direction"] = faceBased,
                ["reference_direction_role"] = faceBased
                    ? "Tangent XYZ on the planar face; must be perpendicular to the face normal." : null,
                ["optional_host_face"] = faceBased,
                ["point_must_lie_on_wall_axis"] = opening && requiresHost,
                ["allows_rotation_degrees"] = levelBased,
                ["allows_hand_facing_flips"] = supported,
                ["wall_rules"] = opening
                    ? "Straight wall host with LocationCurve.Curve as Line; point XY on axis within 1 mm; windows need offset." : null,
                ["notes"] = notes.ToArray()
            },
            host_compatibility = compatibility,
            candidate_faces = candidateFaces,
            candidate_faces_truncated = facesTruncated,
            missing_requirements = missing.OrderBy(v => v).ToArray(),
            template
        };
    }

    private static SharedParameterElement? FindSharedParameterElement(Document doc, Definition definition,
        IReadOnlyList<SharedParameterElement> candidates)
    {
        if (definition is ExternalDefinition external)
            return SharedParameterElement.Lookup(doc, external.GUID) ??
                candidates.FirstOrDefault(s => s.GuidValue == external.GUID);
        if (definition is InternalDefinition internalDefinition)
        {
            foreach (var candidate in candidates)
            {
                if (candidate.Id == internalDefinition.Id) return candidate;
                if (candidate.GetDefinition() is InternalDefinition candidateDefinition &&
                    candidateDefinition.Id == internalDefinition.Id) return candidate;
            }
            if (internalDefinition.Id.Value > 0 &&
                doc.GetElement(internalDefinition.Id) is SharedParameterElement direct)
                return direct;
        }
        return null;
    }

    private static string? FamilyParameterGroupName(ForgeTypeId groupId)
    {
        if (groupId == GroupTypeId.General) return "general";
        if (groupId == GroupTypeId.Data) return "data";
        if (groupId == GroupTypeId.IdentityData) return "identity_data";
        if (groupId == GroupTypeId.Geometry) return "dimensions";
        if (groupId == GroupTypeId.Graphics) return "graphics";
        if (groupId == GroupTypeId.Materials) return "materials";
        if (groupId == GroupTypeId.Text) return "text";
        if (groupId == GroupTypeId.Constraints) return "constraints";
        if (groupId == GroupTypeId.Phasing) return "phasing";
        return null;
    }

    private static ForgeTypeId FamilyParameterSpec(string dataType) => dataType switch
    {
        "text" => SpecTypeId.String.Text,
        "integer" => SpecTypeId.Int.Integer,
        "number" => SpecTypeId.Number,
        "yes_no" => SpecTypeId.Boolean.YesNo,
        "length" => SpecTypeId.Length,
        "area" => SpecTypeId.Area,
        "volume" => SpecTypeId.Volume,
        "angle" => SpecTypeId.Angle,
        "currency" => SpecTypeId.Currency,
        "url" => SpecTypeId.String.Url,
        "material" => SpecTypeId.Reference.Material,
        _ => throw new ArgumentException($"Unknown parameter data_type '{dataType}'.")
    };

    // BuiltInParameterGroup.PG_GEOMETRY is labeled "Dimensions"; Revit's API has no separate Other group.
    private static ForgeTypeId FamilyParameterGroupId(string group) => group switch
    {
        "general" => GroupTypeId.General,
        "data" => GroupTypeId.Data,
        "identity_data" => GroupTypeId.IdentityData,
        "dimensions" => GroupTypeId.Geometry,
        "graphics" => GroupTypeId.Graphics,
        "materials" => GroupTypeId.Materials,
        "text" => GroupTypeId.Text,
        "constraints" => GroupTypeId.Constraints,
        "phasing" => GroupTypeId.Phasing,
        "other" => GroupTypeId.General,
        _ => throw new ArgumentException($"Unknown parameter group '{group}'.")
    };

    private static object ListProjectParameters(Document doc, JsonElement args)
    {
        string? search = Text(args, "name_contains");
        string kind = Text(args, "binding_kind") ?? "all";
        bool sharedOnly = Flag(args, "shared_only");
        var sharedElements = new List<SharedParameterElement>();
        using (var collector = new FilteredElementCollector(doc).OfClass(typeof(SharedParameterElement)))
            sharedElements.AddRange(collector.Cast<SharedParameterElement>());

        var entries = new List<(Definition Definition, Binding Binding, SharedParameterElement? Shared)>();
        var iterator = doc.ParameterBindings.ForwardIterator();
        while (iterator.MoveNext())
        {
            if (iterator.Key is not Definition definition || iterator.Current is not Binding binding) continue;
            if (!Contains(definition.Name, search)) continue;
            if (kind == "instance" && binding is not InstanceBinding) continue;
            if (kind == "type" && binding is not TypeBinding) continue;
            var shared = FindSharedParameterElement(doc, definition, sharedElements);
            bool isShared = shared != null || definition is ExternalDefinition;
            if (sharedOnly && !isShared) continue;
            entries.Add((definition, binding, shared));
        }
        entries.Sort((a, b) =>
        {
            int byName = string.Compare(a.Definition.Name, b.Definition.Name, StringComparison.OrdinalIgnoreCase);
            return byName != 0 ? byName : string.Compare(a.Definition.Name, b.Definition.Name, StringComparison.Ordinal);
        });
        return Page(args, "parameters", entries, entry =>
        {
            var definition = entry.Definition;
            Guid? guid = null;
            if (entry.Shared != null) guid = entry.Shared.GuidValue;
            else if (definition is ExternalDefinition external) guid = external.GUID;
            var categories = new List<object>();
            if (entry.Binding is ElementBinding elementBinding)
            {
                foreach (Category category in elementBinding.Categories)
                {
                    categories.Add(new
                    {
                        category_id = category.Id.Value,
                        name = category.Name,
                        built_in_category = category.BuiltInCategory.ToString()
                    });
                }
            }
            return new
            {
                name = definition.Name,
                binding_kind = entry.Binding is InstanceBinding ? "instance" :
                    entry.Binding is TypeBinding ? "type" : "unknown",
                data_type = definition.GetDataType().TypeId,
                group_type_id = definition.GetGroupTypeId().TypeId,
                group = FamilyParameterGroupName(definition.GetGroupTypeId()),
                is_shared = guid != null || definition is ExternalDefinition,
                shared_guid = guid?.ToString(),
                shared_parameter_id = entry.Shared?.Id.Value,
                built_in_parameter = definition is InternalDefinition internalDefinition &&
                    internalDefinition.BuiltInParameter != BuiltInParameter.INVALID
                    ? internalDefinition.BuiltInParameter.ToString() : null,
                categories,
                category_count = categories.Count
            };
        });
    }

    private sealed record PreparedProjectParameter(
        string TargetFile, string StagingFile, string GroupName, string Name,
        ForgeTypeId DataSpec, Guid DefinitionGuid, bool CreatedDefinition, bool CreatesFile, bool UserModifiable);

    private static (ExternalDefinition Definition, bool Created) EnsureSharedDefinition(
        Autodesk.Revit.ApplicationServices.Application application, string sharedFile, string groupName,
        string name, ForgeTypeId dataSpec, bool userModifiable, Guid? fixedGuid)
    {
        string priorSharedFile = application.SharedParametersFilename ?? "";
        if (!File.Exists(sharedFile))
            throw new InvalidOperationException($"Shared parameter file '{sharedFile}' was not found.");
        try
        {
            if (!string.Equals(application.SharedParametersFilename, sharedFile, StringComparison.OrdinalIgnoreCase))
                application.SharedParametersFilename = sharedFile;
            var file = application.OpenSharedParameterFile()
                ?? throw new InvalidOperationException($"Could not open shared parameter file '{sharedFile}'.");
            DefinitionGroup? group = null;
            foreach (DefinitionGroup candidate in file.Groups)
                if (candidate.Name.Equals(groupName, StringComparison.Ordinal)) { group = candidate; break; }
            if (group == null)
                foreach (DefinitionGroup candidate in file.Groups)
                    if (candidate.Name.Equals(groupName, StringComparison.OrdinalIgnoreCase)) { group = candidate; break; }
            // A name is unique within its group only. A second GUID would
            // leave tags and schedules bound to the original definition.
            ExternalDefinition? elsewhere = null;
            foreach (DefinitionGroup owner in file.Groups)
            foreach (Definition candidate in owner.Definitions)
            {
                if (!candidate.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
                if (candidate is not ExternalDefinition external)
                    throw new InvalidOperationException($"Definition '{name}' in group '{owner.Name}' is not an external shared parameter definition.");
                if (owner.Name != group?.Name)
                {
                    elsewhere ??= external;
                    continue;
                }
                if (candidate.GetDataType() != dataSpec)
                    throw new ArgumentException($"Shared parameter '{name}' already exists with data type {candidate.GetDataType().TypeId}, not {dataSpec.TypeId}.");
                if (fixedGuid.HasValue && external.GUID != fixedGuid.Value)
                    throw new InvalidOperationException($"Shared parameter '{name}' in '{sharedFile}' now has a different GUID ({external.GUID}) than previewed ({fixedGuid.Value}). Preview again.");
                return (external, false);
            }
            if (elsewhere != null)
                throw new ArgumentException($"Shared parameter '{name}' already exists in group '{elsewhere.OwnerGroup.Name}' with GUID {elsewhere.GUID}. Check the definition and use that group_name.");
            group ??= file.Groups.Create(groupName);
            var options = new ExternalDefinitionCreationOptions(name, dataSpec)
            {
                UserModifiable = userModifiable,
                Visible = true
            };
            if (fixedGuid.HasValue) options.GUID = fixedGuid.Value;
            var created = group.Definitions.Create(options) as ExternalDefinition
                ?? throw new InvalidOperationException($"Could not create shared parameter definition '{name}'.");
            return (created, true);
        }
        finally
        {
            if (!string.Equals(application.SharedParametersFilename, priorSharedFile, StringComparison.OrdinalIgnoreCase))
            {
                try { application.SharedParametersFilename = priorSharedFile; }
                catch when (priorSharedFile.Length == 0) { }
            }
        }
    }

    private static PreparedBimEdit PrepareCreateProjectParameter(Document doc, JsonElement args)
    {
        if (doc.IsFamilyDocument) throw new ArgumentException("Open a project to bind project parameters.");
        string name = Nonblank(args, "name");
        string kind = Text(args, "binding_kind")!;
        if (kind is not ("instance" or "type")) throw new ArgumentException("binding_kind must be instance or type.");
        var dataSpec = FamilyParameterSpec(Text(args, "data_type")!);
        _ = FamilyParameterGroupId(Text(args, "group") ?? "general");
        string groupName = Text(args, "group_name") ?? "RevitMCP";
        if (string.IsNullOrWhiteSpace(groupName)) throw new ArgumentException("Supply a nonblank group_name.");
        bool userModifiable = Flag(args, "user_modifiable");

        var application = doc.Application;
        string priorSharedFile = application.SharedParametersFilename ?? "";
        string? requestedFile = Text(args, "shared_parameters_file");
        string defaultFile = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "RevitMCP", "shared-parameters.txt");
        string targetFile = !string.IsNullOrWhiteSpace(requestedFile) ? requestedFile
            : !string.IsNullOrWhiteSpace(priorSharedFile) ? priorSharedFile : defaultFile;
        if (!Path.IsPathFullyQualified(targetFile))
            throw new ArgumentException("shared_parameters_file must be an absolute path.");
        if (FamilyInvalidPath(targetFile))
            throw new ArgumentException("shared_parameters_file contains invalid path characters.");
        if (Directory.Exists(targetFile))
            throw new ArgumentException("shared_parameters_file must name a file, not a directory.");

        // Preview stages against a private copy so abandoned/rolled-back previews
        // NEVER create directories or mutate the user's shared parameter file on disk.
        string stagingDir = Path.Combine(StagingRoot(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stagingDir);
        string stagingFile = Path.Combine(stagingDir, "shared-parameters.txt");
        try
        {
            bool targetExisted = File.Exists(targetFile);
            bool readOnly = false;
            if (targetExisted)
            {
                File.Copy(targetFile, stagingFile, overwrite: false);
                // The working copy can be changed while checking the request.
                // A read-only office file can still supply an existing GUID.
                readOnly = new FileInfo(stagingFile).IsReadOnly;
                if (readOnly) new FileInfo(stagingFile).IsReadOnly = false;
            }
            else
            {
                if (string.IsNullOrWhiteSpace(requestedFile) && !string.IsNullOrWhiteSpace(priorSharedFile))
                    throw new InvalidOperationException($"Revit's shared parameter file '{targetFile}' is missing or inaccessible. Restore it or specify shared_parameters_file.");
                using (File.Create(stagingFile)) { }
            }

            // Opening the staged copy in Revit may add a definition. Retain the
            // digest from before that change, including for a reused definition.
            string? originalHash = targetExisted ? PreparedBimEdit.ComputeSha256(stagingFile) : null;
            var (definition, createdDefinition) = EnsureSharedDefinition(
                application, stagingFile, groupName, name, dataSpec, userModifiable,
                fixedGuid: null);
            if (readOnly && createdDefinition)
                throw new InvalidOperationException($"Shared parameter file '{targetFile}' is read-only. Use an existing definition or a writable file.");
            var state = new PreparedProjectParameter(
                targetFile, stagingFile, groupName, name, dataSpec,
                definition.GUID, createdDefinition, !targetExisted, definition.UserModifiable);
            string sha256 = PreparedBimEdit.ComputeSha256(stagingFile);
            return new PreparedBimEdit
            {
                TempDirectory = stagingDir,
                TempFilePath = stagingFile,
                ArtifactSha256 = sha256,
                State = state,
                ReviewInfo = new
                {
                    parameter_name = name,
                    shared_guid = state.DefinitionGuid.ToString(),
                    shared_parameters_file = targetFile,
                    creates_shared_parameter_file = state.CreatesFile,
                    will_write_shared_parameter_file = createdDefinition || state.CreatesFile
                },
                BeforeCommitAssimilate = () =>
                {
                    // The document revision says nothing about this external file.
                    // Do not bind an old GUID or recreate a file moved since review.
                    if (File.Exists(state.TargetFile) != targetExisted ||
                        targetExisted && PreparedBimEdit.ComputeSha256(state.TargetFile) != originalHash)
                        throw new InvalidOperationException("Shared parameter file changed since preview. Inspect the file and preview again.");
                    if (!targetExisted)
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(state.TargetFile)!);
                        File.Copy(state.StagingFile, state.TargetFile, overwrite: false);
                    }
                    else if (state.CreatedDefinition)
                        EnsureSharedDefinition(application, state.TargetFile, state.GroupName, state.Name,
                            state.DataSpec, state.UserModifiable, fixedGuid: state.DefinitionGuid);
                }
            };
        }
        catch
        {
            try { Directory.Delete(stagingDir, recursive: true); } catch { }
            throw;
        }
    }

    private static BimResult CreateProjectParameter(Document doc, JsonElement args, PreparedBimEdit? prepared)
    {
        if (doc.IsFamilyDocument) throw new ArgumentException("Open a project to bind project parameters.");
        if (prepared?.State is not PreparedProjectParameter state)
            throw new InvalidOperationException("Missing staged shared parameter preparation. Preview again.");
        string name = state.Name;
        string kind = Text(args, "binding_kind")!;
        if (kind is not ("instance" or "type")) throw new ArgumentException("binding_kind must be instance or type.");
        var dataSpec = state.DataSpec;
        var groupId = FamilyParameterGroupId(Text(args, "group") ?? "general");
        string groupName = state.GroupName;
        bool variesAcrossGroups = Flag(args, "varies_across_groups");
        var categories = new List<Category>();
        foreach (var categoryName in Names(args, "category_names"))
        {
            var category = RequireCategory(doc, categoryName);
            if (!category.AllowsBoundParameters)
                throw new ArgumentException($"Category '{category.Name}' does not allow bound project parameters.");
            if (categories.All(c => c.Id != category.Id)) categories.Add(category);
        }
        if (categories.Count == 0) throw new ArgumentException("Supply at least one category.");

        var application = doc.Application;
        var categorySet = application.Create.NewCategorySet();
        foreach (var category in categories) categorySet.Insert(category);
        Binding binding = kind == "instance" ? new InstanceBinding(categorySet) : new TypeBinding(categorySet);
        Guid definitionGuid = state.DefinitionGuid;
        bool createdDefinition = state.CreatedDefinition;
        bool definitionUserModifiable = state.UserModifiable;
        string sharedFile = state.TargetFile;

        var (definition, _) = EnsureSharedDefinition(
            application, state.StagingFile, groupName, name, dataSpec, definitionUserModifiable,
            fixedGuid: definitionGuid);
        if (!doc.ParameterBindings.Insert(definition, binding, groupId))
            throw new InvalidOperationException(
                $"Revit refused to bind project parameter '{name}'. It may already be bound in this project or the definition is invalid.");
        if (variesAcrossGroups && binding is InstanceBinding)
        {
            InternalDefinition? internalDefinition = SharedParameterElement.Lookup(doc, definitionGuid)?.GetDefinition() as InternalDefinition;
            if (internalDefinition == null)
            {
                var bound = doc.ParameterBindings.ForwardIterator();
                while (bound.MoveNext())
                {
                    if (bound.Key is InternalDefinition candidate &&
                        candidate.Name.Equals(name, StringComparison.OrdinalIgnoreCase) &&
                        candidate.GetDataType() == dataSpec && candidate.GetGroupTypeId() == groupId)
                    {
                        internalDefinition = candidate;
                        break;
                    }
                }
            }
            if (internalDefinition == null)
                throw new InvalidOperationException($"Could not locate the bound definition for '{name}' to set varies_across_groups.");
            internalDefinition.SetAllowVaryBetweenGroups(doc, true);
        }

        var categoryIds = categories.Select(c => c.Id.Value).ToHashSet();
        object Read()
        {
            Definition? matchedDefinition = null;
            Binding? matchedBinding = null;
            var iterator = doc.ParameterBindings.ForwardIterator();
            while (iterator.MoveNext())
            {
                if (iterator.Key is not Definition candidate || iterator.Current is not Binding candidateBinding) continue;
                bool match = candidate is ExternalDefinition external && external.GUID == definitionGuid ||
                    candidate.Name.Equals(name, StringComparison.OrdinalIgnoreCase) &&
                    candidate.GetDataType() == dataSpec && candidate.GetGroupTypeId() == groupId;
                if (!match) continue;
                matchedDefinition = candidate;
                matchedBinding = candidateBinding;
                break;
            }
            if (matchedDefinition == null || matchedBinding == null)
                throw new InvalidOperationException($"Project parameter '{name}' was not found in ParameterBindings after binding.");
            if (kind == "instance" && matchedBinding is not InstanceBinding ||
                kind == "type" && matchedBinding is not TypeBinding)
                throw new InvalidOperationException($"Project parameter '{name}' has the wrong binding kind after binding.");
            if (matchedBinding is not ElementBinding elementBinding ||
                elementBinding.Categories.Cast<Category>().Select(c => c.Id.Value).ToHashSet().IsSupersetOf(categoryIds) == false)
                throw new InvalidOperationException($"Project parameter '{name}' is missing requested categories after binding.");
            if (matchedDefinition.GetDataType() != dataSpec)
                throw new InvalidOperationException($"Project parameter '{name}' has the wrong data type after binding.");
            var sharedElement = SharedParameterElement.Lookup(doc, definitionGuid);
            var internalBound = matchedDefinition as InternalDefinition ??
                sharedElement?.GetDefinition() as InternalDefinition;
            if (internalBound != null && internalBound.GetGroupTypeId() != groupId)
                throw new InvalidOperationException($"Project parameter '{name}' has the wrong parameter group after binding.");
            if (variesAcrossGroups && binding is InstanceBinding && internalBound != null && !internalBound.VariesAcrossGroups)
                throw new InvalidOperationException($"Project parameter '{name}' did not retain varies_across_groups.");
            return new
            {
                name,
                binding_kind = kind,
                data_type = dataSpec.TypeId,
                group_type_id = groupId.TypeId,
                group = FamilyParameterGroupName(groupId),
                definition_group = groupName,
                shared_guid = definitionGuid.ToString(),
                shared_parameter_id = sharedElement?.Id.Value,
                shared_parameters_file = sharedFile,
                categories = categories.Select(c => new
                {
                    category_id = c.Id.Value,
                    name = c.Name,
                    built_in_category = c.BuiltInCategory.ToString()
                }).ToArray(),
                user_modifiable = definitionUserModifiable,
                varies_across_groups = variesAcrossGroups && binding is InstanceBinding,
                created_definition = createdDefinition,
                creates_shared_parameter_file = state.CreatesFile
            };
        }
        var shared = SharedParameterElement.Lookup(doc, definitionGuid);
        ElementId[]? resultIds = shared == null ? null : new[] { shared.Id };
        long[]? focus = shared == null ? null : new[] { shared.Id.Value };
        return new(Read, focus, ResultIds: resultIds);
    }
}
