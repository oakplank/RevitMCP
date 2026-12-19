using System.Collections.Concurrent;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;

namespace RevitMCP;

internal static class ApiReference
{
    private static readonly ConcurrentDictionary<string, HashSet<string>> PublicMemberCache = new(StringComparer.OrdinalIgnoreCase);

    internal static readonly ToolSpec Spec = new("lookup_revit_api",
        $"Look up public overloads and parameters in the installed Revit {Target.Year} API reference, for example Wall.Create.",
        """{"type":"object","properties":{"name":{"type":"string","minLength":1,"maxLength":160},"limit":{"type":"integer","minimum":1,"maximum":12}},"required":["name"],"additionalProperties":false}""");

    internal static HashSet<string>? LoadPublicMembers(string dllPath)
    {
        if (!File.Exists(dllPath)) return null;
        return PublicMemberCache.GetOrAdd(dllPath, static path =>
        {
            var members = new HashSet<string>(StringComparer.Ordinal);
            using var stream = File.OpenRead(path);
            using var pe = new PEReader(stream);
            if (!pe.HasMetadata) return members;
            var mr = pe.GetMetadataReader();

            static bool IsAccessibleMethod(MethodDefinition m) =>
                (m.Attributes & MethodAttributes.MemberAccessMask) is
                    MethodAttributes.Public or MethodAttributes.Family or MethodAttributes.FamORAssem;

            static bool IsAccessibleType(MetadataReader reader, TypeDefinition td)
            {
                var vis = td.Attributes & TypeAttributes.VisibilityMask;
                var declaring = td.GetDeclaringType();
                if (declaring.IsNil) return vis == TypeAttributes.Public;
                if (vis is not (TypeAttributes.NestedPublic or TypeAttributes.NestedFamily or TypeAttributes.NestedFamORAssem))
                    return false;
                return IsAccessibleType(reader, reader.GetTypeDefinition(declaring));
            }

            static string XmlTypeName(MetadataReader reader, TypeDefinition td)
            {
                string name = reader.GetString(td.Name);
                var declaring = td.GetDeclaringType();
                if (!declaring.IsNil)
                    return XmlTypeName(reader, reader.GetTypeDefinition(declaring)) + "." + name;
                string ns = reader.GetString(td.Namespace);
                return ns.Length > 0 ? ns + "." + name : name;
            }

            foreach (var handle in mr.TypeDefinitions)
            {
                var td = mr.GetTypeDefinition(handle);
                if (!IsAccessibleType(mr, td)) continue;
                string xmlType = XmlTypeName(mr, td);
                members.Add("T:" + xmlType);

                foreach (var mh in td.GetMethods())
                {
                    var m = mr.GetMethodDefinition(mh);
                    if (!IsAccessibleMethod(m)) continue;
                    string mname = mr.GetString(m.Name);
                    if (mname == ".cctor") continue;
                    if (mname == ".ctor") mname = "#ctor";
                    var sig = mr.GetBlobReader(m.Signature);
                    var header = sig.ReadSignatureHeader();
                    if (header.IsGeneric) _ = sig.ReadCompressedInteger();
                    int paramCount = sig.ReadCompressedInteger();
                    members.Add($"M:{xmlType}.{mname}/{paramCount}");
                }

                foreach (var ph in td.GetProperties())
                {
                    var p = mr.GetPropertyDefinition(ph);
                    var acc = p.GetAccessors();
                    bool visible = (!acc.Getter.IsNil && IsAccessibleMethod(mr.GetMethodDefinition(acc.Getter))) ||
                        (!acc.Setter.IsNil && IsAccessibleMethod(mr.GetMethodDefinition(acc.Setter)));
                    if (visible) members.Add($"P:{xmlType}.{mr.GetString(p.Name)}");
                }

                foreach (var fh in td.GetFields())
                {
                    var f = mr.GetFieldDefinition(fh);
                    if ((f.Attributes & FieldAttributes.FieldAccessMask) is
                        FieldAttributes.Public or FieldAttributes.Family or FieldAttributes.FamORAssem)
                        members.Add($"F:{xmlType}.{mr.GetString(f.Name)}");
                }

                foreach (var eh in td.GetEvents())
                {
                    var e = mr.GetEventDefinition(eh);
                    var acc = e.GetAccessors();
                    bool visible = (!acc.Adder.IsNil && IsAccessibleMethod(mr.GetMethodDefinition(acc.Adder))) ||
                        (!acc.Remover.IsNil && IsAccessibleMethod(mr.GetMethodDefinition(acc.Remover)));
                    if (visible) members.Add($"E:{xmlType}.{mr.GetString(e.Name)}");
                }
            }
            return members;
        });
    }

    internal static bool IsPublicXmlSignature(string signature, HashSet<string>? publicMembers)
    {
        if (publicMembers == null || signature.Length < 3 || signature[1] != ':') return true;
        char kind = signature[0];
        if (kind is 'T' or 'F' or 'E' or 'P')
        {
            int paren = signature.IndexOf('(');
            string key = paren >= 0 ? signature[..paren] : signature;
            return publicMembers.Contains(key);
        }
        if (kind == 'M')
        {
            int tilde = signature.IndexOf('~');
            string core = tilde >= 0 ? signature[..tilde] : signature;
            int open = core.IndexOf('(');
            string head;
            int paramCount;
            if (open < 0)
            {
                head = core;
                paramCount = 0;
            }
            else
            {
                head = core[..open];
                int close = core.LastIndexOf(')');
                string paramList = close > open ? core[(open + 1)..close] : "";
                if (paramList.Length == 0)
                {
                    paramCount = 0;
                }
                else
                {
                    paramCount = 1;
                    int depth = 0;
                    foreach (char c in paramList)
                    {
                        if (c is '{' or '(' or '[') depth++;
                        else if (c is '}' or ')' or ']') depth--;
                        else if (c == ',' && depth == 0) paramCount++;
                    }
                }
            }
            int genericMethod = head.IndexOf("``", StringComparison.Ordinal);
            if (genericMethod >= 0) head = head[..genericMethod];
            return publicMembers.Contains($"{head}/{paramCount}");
        }
        return true;
    }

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
        // Read only the requested member subtrees, and filter out non-public
        // members using PE metadata from the sibling DLL when present.
        var matches = new List<object>();
        int skippedInternal = 0;
        static string Text(XElement? node) => string.Join(" ",
            (node?.Value ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        foreach (var stem in new[] { "RevitAPI", "RevitAPIUI" })
        {
            string xmlPath = Path.Combine(directory, stem + ".xml");
            if (!File.Exists(xmlPath)) continue;
            var publicMembers = LoadPublicMembers(Path.Combine(directory, stem + ".dll"));
            using var reader = XmlReader.Create(xmlPath,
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
                if (!IsPublicXmlSignature(signature, publicMembers))
                {
                    skippedInternal++;
                    continue;
                }
                if (matches.Count == limit) return JsonSerializer.SerializeToElement(new { matches, truncated = true, skipped_internal = skippedInternal });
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
        if (matches.Count == 0)
        {
            if (skippedInternal > 0)
                throw new ArgumentException($"'{name}' is documented in Revit {Target.Year} XML but is marked internal (not publicly accessible to add-ins).");
            throw new ArgumentException($"No such public member in Revit {Target.Year}. Try Type.Member.");
        }
        return JsonSerializer.SerializeToElement(new { matches, truncated = false, skipped_internal = skippedInternal });
    }
}
