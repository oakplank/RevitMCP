using System.Security.Cryptography;
using System.Text.Json;
using Autodesk.Revit.DB;

namespace RevitMCP.Addin;

internal static partial class ModelTools
{
    // A connector belongs to one instance. A system assignment is a logical
    // reference and does not tell us whether the end is physically connected.
    private readonly record struct Port(ElementId Owner, int Id, string Domain, ConnectorType Kind, bool Connected);

    private static ConnectorManager? Connections(Element owner) => owner switch
    {
        MEPCurve curve => curve.ConnectorManager,
        FamilyInstance instance => instance.MEPModel?.ConnectorManager,
        FabricationPart part => part.ConnectorManager,
        _ => null
    };

    private static string? PortDomain(Domain domain) => domain switch
    {
        Domain.DomainPiping => "piping",
        Domain.DomainHvac => "hvac",
        Domain.DomainCableTrayConduit => "cable_tray_conduit",
        _ => null
    };

    private static bool PhysicalPort(ConnectorType type) =>
        type is ConnectorType.End or ConnectorType.Curve or ConnectorType.Surface or ConnectorType.Physical;

    private readonly record struct PortOwner(ElementId Id, int Open, int Joined, int Surfaces)
    {
        internal string State => (Open, Joined) switch
        {
            (0, 0) => "surface_only",
            (0, _) => "fully_connected",
            (_, 0) => "fully_open",
            _ => "partly_connected"
        };
    }

    private sealed class CategoryTally(string name)
    {
        internal readonly string Name = name;
        internal int Elements, Eligible, WithPorts, WithSurfaces, Open, Joined;
    }

    private sealed class ConnectionScan
    {
        internal readonly List<ElementId> Owners = [];
        internal readonly List<PortOwner> OwnerRows = [];
        internal readonly List<(Port Port, PortOwner Owner)> Rows = [];
        internal readonly Dictionary<string, (int Open, int Joined, int Ends)> Counts = [];
        internal readonly Dictionary<string, int> States = [];
        internal readonly Dictionary<long, CategoryTally> Categories = [];
        internal readonly Dictionary<string, (int Count, List<long> Examples)> Unavailable = [];
        internal readonly List<(long Id, int? ConnectorId, string Reason)> FailedReads = [];
        internal readonly List<long> NoPortExamples = [], OutOfScopeExamples = [];
        internal int OutOfScope;
        internal string? PortStates;
        internal int Input, OutsideDomain, Logical, MainSurfaces, NoPorts, MatchingPorts;
        internal bool ByDomain;
        internal bool HasEvidence => Counts.Count > 0 || MainSurfaces > 0;

        internal void NoConnectors(ElementId id)
        {
            NoPorts++;
            if (NoPortExamples.Count < 5) NoPortExamples.Add(id.Value);
        }

        internal void Miss(string reason, ElementId id, int? connector, string cause)
        {
            if (FailedReads.Count < 5) FailedReads.Add((id.Value, connector, cause));
            var (count, ids) = Unavailable.GetValueOrDefault(reason, (0, []));
            if (ids.Count < 5) ids.Add(id.Value);
            Unavailable[reason] = (count + 1, ids);
        }
    }

    // Some panels terminate a conduit on an electrical End in the same
    // location as an unused Surface. Check the physical joint, never the
    // location alone. Circuit wiring is outside the inspection.
    private static bool HasConduitPeer(Connector port)
    {
        if (!PhysicalPort(port.ConnectorType) || !port.IsConnected) return false;
        using var refs = port.AllRefs;
        foreach (Connector other in refs)
            if (PhysicalPort(other.ConnectorType) && other.Domain == Domain.DomainCableTrayConduit &&
                other.Owner.Id != port.Owner.Id && other.IsConnected && port.IsConnectedTo(other)) return true;
        return false;
    }

    private static ElementId[] ConnectionScope(BimSession session, Document doc, JsonElement args, ConnectionScan scan, CancellationToken token)
    {
        const int max = 50_000;
        ElementId[] ids;
        if (args.TryGetProperty("result_handle", out var handle)) ids = session.ResolveSet(handle, token);
        else if (args.TryGetProperty("element_ids", out _) || args.TryGetProperty("linked_element_ids", out _))
            ids = Ids(args, args.TryGetProperty("link_instance_id", out _) ? "linked_element_ids" : "element_ids").Select(n => new ElementId(n)).ToArray();
        else
        {
            using var query = new FilteredElementCollector(doc);
            var categories = new List<ElementId>();
            foreach (string name in Names(args, "category_names"))
            {
                var category = CategoryId(doc, name);
                if (scan.Categories.TryAdd(category.Value, new(name))) categories.Add(category);
            }
            scan.ByDomain = categories.Count == 0;
            if (scan.ByDomain && !args.TryGetProperty("domain", out _))
                throw new ArgumentException("Supply a domain or target elements.");
            using ElementFilter filter = scan.ByDomain
                ? new ElementMulticlassFilter(new List<Type> { typeof(MEPCurve), typeof(FamilyInstance), typeof(FabricationPart) })
                : new ElementMulticategoryFilter(categories);
            query.WhereElementIsNotElementType().WherePasses(filter);
            Scope(doc, args, query);
            using var cursor = query.GetElementIdIterator();
            var matches = new List<ElementId>();
            cursor.Reset();
            while (matches.Count <= max && cursor.MoveNext())
            {
                token.ThrowIfCancellationRequested();
                matches.Add(cursor.Current);
            }
            ids = matches.OrderBy(i => i.Value).ToArray();
        }
        if (ids.Length > max) throw new ArgumentException("Narrow the inspection to 50,000 elements or fewer with category_names or a stored set.");
        if (ids.Distinct().Count() != ids.Length) throw new ArgumentException("Duplicate element ID.");
        return ids;
    }

    // Counts can stay the same when a joint opens on one port and closes
    // on another. Keep one digest per set, in owner and connector order.
    private static void RecordPortStates(IncrementalHash digest, PortOwner owner, List<Port> ports)
    {
        Span<byte> row = stackalloc byte[16];
        BitConverter.TryWriteBytes(row, owner.Id.Value);
        BitConverter.TryWriteBytes(row[8..], owner.Surfaces);
        BitConverter.TryWriteBytes(row[12..], ports.Count);
        digest.AppendData(row);
        foreach (var port in ports)
        {
            BitConverter.TryWriteBytes(row, port.Id);
            BitConverter.TryWriteBytes(row[4..], (int)port.Kind);
            row[8] = port.Domain switch { "piping" => 1, "hvac" => 2, "cable_tray_conduit" => 3, "electrical_peer" => 4,
                _ => throw new InvalidOperationException("Unknown connector domain.") };
            row[9] = port.Connected ? (byte)1 : (byte)0;
            digest.AppendData(row[..10]);
        }
    }

    private static ConnectionScan ScanConnections(BimSession session, Document doc, JsonElement args,
        CancellationToken token, QueryCoverage? coverage = null)
    {
        string? owners = Text(args, "owner_state"), wanted = Text(args, "domain");
        var state = Text(args, "connection_state") ?? "open";
        var scan = new ConnectionScan();
        var ids = ConnectionScope(session, doc, args, scan, token);
        scan.Input = ids.Length;
        using var digest = coverage == null || Flag(args, "verify_on_edit") && Flag(args, "store", true)
            ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
        var ports = new List<Port>();
        int seen = 0;
        foreach (var id in ids)
        {
            token.ThrowIfCancellationRequested();
            var item = doc.GetElement(id) ?? throw new ArgumentException($"Missing element {id.Value}.");
            var category = item.Category;
            long categoryId = category?.Id.Value ?? -1;
            if (!scan.Categories.TryGetValue(categoryId, out var tally))
                scan.Categories[categoryId] = tally = new(category?.Name ?? "Uncategorized");
            tally.Elements++;
            ports.Clear();
            int surfaces = 0;
            int? portId = null;
            try
            {
                using var manager = Connections(item);
                if (manager == null) { scan.NoConnectors(id); continue; }
                using var connectors = manager.Connectors;
                if (connectors.Size == 0) { scan.NoConnectors(id); continue; }
                (int Id, ConnectorType Kind)? unsupported = null;
                foreach (Connector connector in connectors)
                {
                    token.ThrowIfCancellationRequested();
                    if (++seen > 200_000) break;
                    portId = null;
                    portId = connector.Id;
                    if (connector.ConnectorType is ConnectorType.Logical or ConnectorType.Reference)
                    {
                        scan.Logical++;
                        continue;
                    }
                    var domain = PortDomain(connector.Domain);
                    if (domain != null && (wanted == null || domain == wanted))
                    {
                        // MainSurface is a container, never an open port.
                        if (connector.ConnectorType == ConnectorType.MainSurface) { surfaces++; continue; }
                        if (!PhysicalPort(connector.ConnectorType)) { unsupported ??= (connector.Id, connector.ConnectorType); continue; }
                        ports.Add(new(id, connector.Id, domain, connector.ConnectorType, connector.IsConnected));
                    }
                    else if (connector.Domain == Domain.DomainElectrical && (wanted == null || wanted == "cable_tray_conduit") &&
                        HasConduitPeer(connector))
                        ports.Add(new(id, connector.Id, "electrical_peer", connector.ConnectorType, true));
                    else scan.OutsideDomain++;
                }
                if (unsupported is { } unknown)
                {
                    scan.Miss("unsupported_connector_type", id, unknown.Id, unknown.Kind.ToString());
                    continue;
                }
            }
            catch (Exception error) when (RecoverableReadError(error))
            {
                scan.Miss("connector_read_failed", id, portId, error.GetType().Name);
                continue;
            }
            if (seen > 200_000) throw new ArgumentException("Narrow the inspection to 200,000 connectors or fewer.");
            if (ports.Count == 0 && surfaces == 0)
            {
                scan.OutOfScope++;
                if (scan.OutOfScopeExamples.Count < 5) scan.OutOfScopeExamples.Add(id.Value);
                continue;
            }
            tally.Eligible++;
            scan.MainSurfaces += surfaces;
            int connected = ports.Count(p => p.Connected);
            var owner = new PortOwner(id, ports.Count - connected, connected, surfaces);
            if (ports.Count > 0) tally.WithPorts++;
            if (surfaces > 0) tally.WithSurfaces++;
            tally.Open += owner.Open;
            tally.Joined += owner.Joined;
            scan.States[owner.State] = scan.States.GetValueOrDefault(owner.State) + 1;
            bool matched = owners == "all" || owners == owner.State || owners == "no_connection" && connected == 0;
            ports.Sort(static (a, b) => a.Id.CompareTo(b.Id));
            foreach (var port in ports)
            {
                var (open, joined, ends) = scan.Counts.GetValueOrDefault(port.Domain);
                if (port.Connected) joined++;
                else { open++; if (port.Kind == ConnectorType.End) ends++; }
                scan.Counts[port.Domain] = (open, joined, ends);
                if (owners != null || state != "all" && (state == "connected") != port.Connected) continue;
                matched = true;
                scan.MatchingPorts++;
                if (coverage != null) scan.Rows.Add((port, owner));
            }
            if (!matched) continue;
            if (owners != null)
            {
                scan.MatchingPorts += ports.Count;
                if (coverage != null) scan.OwnerRows.Add(owner);
            }
            if (digest != null) RecordPortStates(digest, owner, ports);
            scan.Owners.Add(id);
            coverage?.Include(item);
        }
        if (digest != null) scan.PortStates = Convert.ToHexString(digest.GetHashAndReset());
        return scan;
    }

    internal static IReadOnlyList<ElementId> ConnectionMatches(BimSession session, JsonElement args, CancellationToken token,
        out int? matchingPorts, out string? portStates)
    {
        var scan = ScanConnections(session, session.Document, args, token);
        if (scan.Unavailable.Count > 0)
        {
            string missing = string.Join(", ", scan.Unavailable.Values.SelectMany(f => f.Examples).Take(5));
            throw new BimSession.ConnectionUnavailableException($"Could not recheck connectors on {missing}. Use inspect_mep_connections with these element_ids to see unavailable ports. No edit ran.");
        }
        matchingPorts = scan.MatchingPorts;
        portStates = scan.PortStates;
        return scan.Owners;
    }

    private static void DescribePortOwner(Dictionary<string, object?> row, Element owner, JsonElement args)
    {
        row["category"] = owner.Category?.Name;
        row["name"] = owner.Name;
        if (owner is FamilyInstance fi) row["family_name"] = fi.Symbol?.FamilyName;
        if (!owner.HasPhases()) return;
        if (args.TryGetProperty("phase_id", out var phase))
            row["phase_status"] = owner.GetPhaseStatus(new ElementId(ParsePhaseId(phase))).ToString();
        if (IdValue(owner.DemolishedPhaseId) is { } demolished) row["demolished_phase_id"] = demolished;
    }

    private static void PortDetails(Dictionary<string, object?> row, Connector connector, Transform toHost)
    {
        // Optional dimensions and system names do not determine connectivity.
        static double Mm(double feet) => Math.Round(feet * 304.8, 4);
        try
        {
            using var axes = connector.CoordinateSystem;
            var normal = toHost.OfVector(axes.BasisZ).Normalize();
            row["normal"] = Point(normal).Select(n => Math.Round(n, 8)).ToArray();
        }
        catch (Exception ex) when (RecoverableReadError(ex)) { row["normal_unavailable"] = true; }
        try
        {
            var shape = connector.Shape;
            row["shape"] = shape.ToString();
            if (shape == ConnectorProfileType.Round) row["diameter_mm"] = Mm(2 * connector.Radius);
            else if (shape is ConnectorProfileType.Rectangular or ConnectorProfileType.Oval)
            {
                row["width_mm"] = Mm(connector.Width);
                row["height_mm"] = Mm(connector.Height);
            }
        }
        catch (Exception ex) when (RecoverableReadError(ex)) { row["size_unavailable"] = true; }
        try
        {
            if (connector.MEPSystem is { } system) row["system"] = system.Name;
        }
        catch (Exception ex) when (RecoverableReadError(ex)) { row["system_unavailable"] = true; }
    }

    private static object InspectConnections(BimSession session, JsonElement args, CancellationToken token)
    {
        var link = args.TryGetProperty("link_instance_id", out _)
            ? Required<RevitLinkInstance>(session.Document, args, "link_instance_id") : null;
        var doc = link == null ? session.Document : LoadedLink(link);
        using var transform = link?.GetTransform() ?? Transform.Identity;
        string ownerKey = link == null ? "element_id" : "linked_element_id";
        var scope = new QueryCoverage(doc, args);
        var scan = ScanConnections(session, doc, args, token, scope);
        bool details = true;
        object OwnerRow(PortOwner owner)
        {
            token.ThrowIfCancellationRequested();
            var row = new Dictionary<string, object?>
            {
                [ownerKey] = owner.Id.Value, ["state"] = owner.State, ["open"] = owner.Open, ["connected"] = owner.Joined
            };
            if (owner.Surfaces > 0) row["surface_containers"] = owner.Surfaces;
            DescribePortOwner(row, doc.GetElement(owner.Id), args);
            return row;
        }

        object PortRow((Port Port, PortOwner Owner) pair)
        {
            token.ThrowIfCancellationRequested();
            var (port, host) = pair;
            var row = new Dictionary<string, object?>
            {
                [ownerKey] = port.Owner.Value, ["connector_id"] = port.Id, ["domain"] = port.Domain,
                ["kind"] = port.Kind.ToString(), ["connected"] = port.Connected
            };
            if (host.State == "partly_connected") row["owner_state"] = host.State;
            try
            {
                var owner = doc.GetElement(port.Owner);
                DescribePortOwner(row, owner, args);
                using var manager = Connections(owner);
                using var connector = manager?.Lookup(port.Id);
                if (connector?.Id != port.Id) throw new InvalidOperationException("Connector no longer available.");
                row["origin_ft"] = Point(transform.OfPoint(connector.Origin));
                PortDetails(row, connector, transform);
                if (row.ContainsKey("normal_unavailable") || row.ContainsKey("size_unavailable") || row.ContainsKey("system_unavailable"))
                    details = false;
                if (!port.Connected)
                {
                    if (port.Kind == ConnectorType.Surface && host.Joined > 0)
                    {
                        using var others = manager!.Connectors;
                        var atPoint = others.Cast<Connector>().Where(p => p.Id != port.Id &&
                            PhysicalPort(p.ConnectorType) && p.IsConnected && p.Origin.IsAlmostEqualTo(connector.Origin))
                            .Select(p => p.Id).Order().ToArray();
                        if (atPoint.Length > 0) row["other_connected_ports_here"] = atPoint;
                    }
                    return row;
                }
                // AllRefs also includes logical system references.
                using var references = connector.AllRefs;
                var peers = new SortedSet<(long element, int connector)>();
                foreach (Connector other in references)
                {
                    token.ThrowIfCancellationRequested();
                    if (!PhysicalPort(other.ConnectorType) || other.Owner.Id == port.Owner ||
                        !other.IsConnected || !connector.IsConnectedTo(other)) continue;
                    if (port.Domain == "electrical_peer" && other.Domain != Domain.DomainCableTrayConduit) continue;
                    peers.Add((other.Owner.Id.Value, other.Id));
                }
                row["peers"] = peers.Take(16).Select(p =>
                {
                    var peer = new Dictionary<string, object?> { [ownerKey] = p.element, ["connector_id"] = p.connector };
                    DescribePortOwner(peer, doc.GetElement(new ElementId(p.element)), args);
                    return peer;
                }).ToArray();
                if (peers.Count == 0) { details = false; row["peers_unavailable"] = true; }
                if (peers.Count > 16) { details = false; row["peer_count"] = peers.Count; row["peers_truncated"] = true; }
            }
            catch (Exception error) when (RecoverableReadError(error))
            {
                details = false;
                row["details_unavailable"] = true;
            }
            return row;
        }

        var selector = Text(args, "owner_state");
        var page = selector != null
            ? Page(args, "owners", scan.OwnerRows, OwnerRow, SetPageSize)
            : Page(args, "connectors", scan.Rows, PortRow, SetPageSize);
        if (link != null)
        {
            page["link_instance_id"] = link.Id.Value;
            page["linked_ids"] = "Use linked_element_ids with this link_instance_id. These IDs can refer to unrelated elements in the host.";
        }
        page["query_scope"] = new
        {
            model = link == null ? "host" : "link", elements = scan.Input, category_names = Names(args, "category_names"),
            domain = Text(args, "domain") ?? "piping, hvac, cable_tray_conduit",
            connection_state = selector != null ? null : Text(args, "connection_state") ?? "open",
            owner_state = selector, coordinates = "host", counts = selector == null ? "connectors" : "owners"
        };
        page["matching_elements"] = scan.Owners.Count;
        page["by_domain"] = scan.Counts.ToDictionary(k => k.Key, k => new
        {
            open = k.Value.Open, open_ends = k.Value.Ends, connected = k.Value.Joined
        });
        page["owner_counts"] = scan.States;
        page["owners_in_domain"] = scan.States.Values.Sum();
        page["by_category"] = scan.Categories.Values.Where(t => !scan.ByDomain || t.Eligible > 0)
            .OrderBy(t => t.Name, StringComparer.Ordinal).Select(t => new
            {
                category = t.Name, elements = t.Elements, owners_in_domain = t.Eligible, with_ports = t.WithPorts,
                with_surfaces = t.WithSurfaces, open = t.Open, connected = t.Joined
            }).ToArray();
        if (scan.OutsideDomain != 0) page["outside_domain"] = scan.OutsideDomain;
        if (scan.Logical != 0) page["logical_or_reference"] = scan.Logical;
        if (scan.MainSurfaces != 0) page["surface_containers"] = scan.MainSurfaces;
        string key = link == null ? "element_ids" : "linked_element_ids";
        if (scan.OutOfScope > 0)
        {
            page["outside_domain_elements"] = scan.OutOfScope;
            if (!scan.ByDomain)
            {
                page["outside_domain_" + key] = scan.OutOfScopeExamples;
                if (scan.OutOfScope > scan.OutOfScopeExamples.Count) page["outside_domain_" + key + "_truncated"] = true;
            }
        }
        if (scan.NoPorts > 0)
        {
            page["without_connectors"] = scan.NoPorts;
            if (!scan.ByDomain)
            {
                page["no_connector_" + key] = scan.NoPortExamples;
                if (scan.NoPorts > scan.NoPortExamples.Count) page["no_connector_" + key + "_truncated"] = true;
            }
        }
        if (scan.Owners.Count == 0 && args.TryGetProperty(key, out var explicitIds) && explicitIds.GetArrayLength() <= 5)
            page["inspected"] = Ids(args, key).Select(id =>
            {
                var item = new Dictionary<string, object?> { [ownerKey] = id };
                DescribePortOwner(item, doc.GetElement(new ElementId(id)), args);
                return item;
            }).ToArray();
        if (link == null && (scan.ByDomain || !scan.HasEvidence)) ReportUnscannedLinks(doc, page);
        scope.Report(page);
        page["complete"] = scan.Unavailable.Count == 0 && scan.HasEvidence;
        if (!details) page["page_details_incomplete"] = true;
        if (scan.Unavailable.Count != 0)
        {
            page["unavailable"] = scan.Unavailable.ToDictionary(p => p.Key,
                p => new Dictionary<string, object>
                {
                    ["elements"] = p.Value.Count, [link == null ? "sample_ids" : "sample_linked_ids"] = p.Value.Examples
                });
            page["unavailable_samples"] = scan.FailedReads.Select(f => new Dictionary<string, object?>
            {
                [ownerKey] = f.Id, ["connector_id"] = f.ConnectorId, ["cause"] = f.Reason
            }).ToArray();
            page["note"] = "Partial connector counts. No set stored. Inspect unavailable_samples or narrow the scope to readable elements.";
        }
        else if (!scan.HasEvidence)
            page["note"] = (scan.Input == 0 ? "No elements in this scope. " : "No supported ports in this scope. ") +
                (page.ContainsKey("loaded_links_not_scanned") ? "Check a loaded link with link_instance_id." : "Check the domain and categories.");
        else
        {
            if (scan.MainSurfaces > 0)
                page["note"] = "Surface containers are connection faces, not open ports. Use owner_state=no_connection to find equipment without a joint.";
            if (link == null)
                session.AttachSet(page, scan.Owners, "MEP connections", args, token, filter: "inspect_mep_connections",
                    portCount: scan.MatchingPorts, portStates: scan.PortStates);
        }
        return page;
    }
}
