using System.Text.Json;
using Autodesk.Revit.DB;

namespace RevitMCP.Addin;

internal static partial class ModelTools
{
    // Keep one header per page. Resolve an instance before its type, including
    // blank instance values. Type values are constant for this read only.
    private sealed class TableColumn(string name, string unit, bool aggregate = false)
    {
        private readonly Dictionary<ElementId, (object? Value, bool Zero)> types = [];
        private int instance, fromType, missing, blank, ambiguous, zero;
        internal string Name => name;
        internal object Summary => new { unit, instance, type = fromType, missing, blank, ambiguous, zero };

        internal object? Read(Element element, ElementId typeId)
        {
            var fields = FindParameter(element, name);
            (object? Value, bool Zero) cell;
            if (fields.Count != 0)
            {
                instance++;
                cell = Cell(fields);
            }
            else
            {
                if (!types.TryGetValue(typeId, out cell))
                {
                    var owner = typeId == ElementId.InvalidElementId ? null : element.Document.GetElement(typeId);
                    types[typeId] = cell = owner == null ? default : Cell(FindParameter(owner, name));
                }
                if (cell.Value != null) fromType++;
            }
            if (cell.Zero) zero++;
            switch (cell.Value)
            {
                case null: missing++; break;
                case "": blank++; break;
                case Ambiguous: ambiguous++; break;
            }
            return cell.Value;
        }

        private sealed record Ambiguous(string[] ambiguous_keys);

        private (object? Value, bool Zero) Cell(IList<Parameter> fields)
        {
            var value = Format(fields);
            // Count exact zeros before formatting. Text "0" and an unchecked
            // Yes/No parameter are not zero dimensions.
            return (value, fields.Count == 1 && fields[0].StorageType == StorageType.Double &&
                fields[0].HasValue && fields[0].AsDouble() == 0);
        }

        private object? Format(IList<Parameter> fields)
        {
            if (fields.Count == 0) return null;
            if (fields.Count > 1)
            {
                if (aggregate) throw AmbiguousParameter(name, fields);
                return new Ambiguous(fields.Select(ParameterKey).ToArray());
            }
            var p = fields[0];
            if (unit == "display") return ParameterGroup(fields).Value ?? "";
            if (unit == "internal") return Raw(p) ?? "";
            if (p.StorageType != StorageType.Double)
                throw new ArgumentException($"Cannot read {name} ({p.StorageType}) in {unit}. Use display or internal.");
            var units = CheckedUnit(p.Definition.GetDataType(), unit);
            if (!p.HasValue) return "";
            double value = UnitUtils.ConvertFromInternalUnits(p.AsDouble(), units);
            return aggregate ? value : Math.Round(value, 9);
        }
    }

    private static Dictionary<string, object?> ParameterTable(Document doc, IReadOnlyList<ElementId> ids,
        JsonElement args, JsonElement table, CancellationToken token, bool linked = false)
    {
        var fields = table.EnumerateObject().Select(p => new TableColumn(p.Name, p.Value.GetString()!)).ToArray();
        var phase = args.TryGetProperty("phase_id", out var p) ? new ElementId(ParsePhaseId(p)) : null;
        string prefix = linked ? "linked_" : "";
        List<string> columns = [prefix + "element_id", prefix + "level_id", prefix + "type_id"];
        if (phase != null) columns.Add("phase_status");
        columns.AddRange(fields.Select(f => f.Name));

        var page = Page(args, "rows", ids, id =>
        {
            token.ThrowIfCancellationRequested();
            var e = doc.GetElement(id) ?? throw new ArgumentException($"Element {id.Value} is no longer available.");
            var typeId = e.GetTypeId();
            var row = new object?[columns.Count];
            row[0] = id.Value;
            row[1] = IdValue(e.LevelId);
            row[2] = IdValue(typeId);
            if (phase != null) row[3] = e.GetPhaseStatus(phase).ToString();
            int i = columns.Count - fields.Length;
            foreach (var field in fields) row[i++] = field.Read(e, typeId);
            return row;
        }, 50);
        page["columns"] = columns;
        page["page_fields"] = fields.ToDictionary(f => f.Name, f => f.Summary);
        page["scope"] = linked ? "one_link" : "host_only";
        return page;
    }
}
