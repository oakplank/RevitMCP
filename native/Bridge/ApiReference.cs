using System.Text.Json;
using System.Xml;
using System.Xml.Linq;

namespace RevitMCP;

internal static class ApiReference
{
    internal static readonly ToolSpec Spec = new("lookup_revit_api",
        $"Look up overloads and parameters in the installed Revit {Target.Year} API reference, for example Wall.Create.",
        """{"type":"object","properties":{"name":{"type":"string","minLength":1,"maxLength":160},"limit":{"type":"integer","minimum":1,"maximum":12}},"required":["name"],"additionalProperties":false}""");

    internal static JsonElement Lookup(JsonElement args, int? pid, CancellationToken cancellation)
    {
        string name = args.GetProperty("name").GetString()!.Trim();
        if (name.Length == 0 || name.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '.' && c != '_'))
            throw new ArgumentException("Use a type or Type.Member, for example Wall.Create.");
        int limit = args.TryGetProperty("limit", out var n) ? n.GetInt32() : 6;
        string directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "Autodesk", $"Revit {Target.Year}");
        if (pid != null || !File.Exists(Path.Combine(directory, "RevitAPI.xml")))
        {
            using var revit = RevitLink.SelectProcess(pid);
            directory = Path.GetDirectoryName(revit.MainModule!.FileName)!;
        }
        // Read only the requested member subtrees. Do not retain a 14 MB XML
        // document or ship a second copy of the Autodesk documentation.
        var matches = new List<object>();
        static string Text(XElement? node) => string.Join(" ",
            (node?.Value ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        foreach (var file in new[] { "RevitAPI.xml", "RevitAPIUI.xml" })
        {
            using var reader = XmlReader.Create(Path.Combine(directory, file),
                new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            while (reader.ReadToFollowing("member"))
            {
                cancellation.ThrowIfCancellationRequested();
                var signature = reader.GetAttribute("name") ?? "";
                var member = signature.AsSpan();
                int index = member.IndexOf('(');
                if (index >= 0) member = member[..index];
                if (!member.EndsWith(name, StringComparison.OrdinalIgnoreCase)
                    || member.Length <= name.Length || member[^(name.Length + 1)] is not ('.' or ':')) continue;
                if (matches.Count == limit) return JsonSerializer.SerializeToElement(new { matches, truncated = true });
                using var subtree = reader.ReadSubtree();
                var xml = XElement.Load(subtree);
                matches.Add(new
                {
                    signature,
                    summary = Text(xml.Element("summary")),
                    parameters = xml.Elements("param").Select(p => new { name = (string?)p.Attribute("name"), meaning = Text(p) }).ToArray(),
                    returns = Text(xml.Element("returns"))
                });
            }
        }
        if (matches.Count == 0) throw new ArgumentException($"No such member in Revit {Target.Year}. Try Type.Member.");
        return JsonSerializer.SerializeToElement(new { matches, truncated = false });
    }
}
