using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace RevitMCP.Addin;

// Load Roslyn on the first check or approved request. Reuse metadata, never an
// arbitrary set of assemblies from other add-ins loaded in this process.
internal sealed class ScriptCompiler
{
    private readonly MetadataReference[] references;

    public ScriptCompiler(string dbPath, string uiPath)
    {
        string runtime = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        string[] framework =
        [
            "System.Private.CoreLib", "System.Runtime", "System.Collections", "System.Collections.NonGeneric",
            "System.Linq", "System.ObjectModel", "System.Memory", "System.Threading", "System.Text.Json",
            "System.Text.RegularExpressions", "System.Drawing.Primitives", "System.Runtime.InteropServices"
        ];
        references = framework.Select(name => Path.Combine(runtime, name + ".dll"))
            .Append(dbPath).Append(uiPath).Select(path => MetadataReference.CreateFromFile(path)).ToArray();
    }

    public byte[] Compile(string code, CancellationToken cancellation)
    {
        string source = $$"""
            #nullable enable
            using System;
            using System.Collections.Generic;
            using System.Linq;
            using System.Threading;
            using Autodesk.Revit.DB;
            using Autodesk.Revit.DB.Architecture;
            using Autodesk.Revit.DB.Electrical;
            using Autodesk.Revit.DB.Mechanical;
            using Autodesk.Revit.DB.Plumbing;
            using Autodesk.Revit.DB.Structure;
            using Autodesk.Revit.UI;

            public static class RevitMcpScript
            {
                public static object? Run(UIApplication uiapp, UIDocument uidoc, Document doc,
                    View view, CancellationToken cancellation)
                {
            #line 1 "request.cs"
            {{code}}
                    return null;
                }
            }
            """;
        var tree = CSharpSyntaxTree.ParseText(source, encoding: System.Text.Encoding.UTF8, cancellationToken: cancellation);
        var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,
            optimizationLevel: OptimizationLevel.Debug, concurrentBuild: false); // Release reports wrong lines.
        var compilation = CSharpCompilation.Create("RevitMcpScript", [tree], references, options);
        using var output = new MemoryStream();
        // Line numbers for a script that throws. Each retry can need another review.
        var result = compilation.Emit(output, options: new(debugInformationFormat: Microsoft.CodeAnalysis.Emit.DebugInformationFormat.Embedded),
            cancellationToken: cancellation);
        if (!result.Success)
        {
            var errors = result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Take(8);
            throw new ArgumentException("C# compilation failed. Nothing ran.\n" + string.Join("\n", errors));
        }
        // Catch common interactive mistakes before approval. This is a usability
        // check on direct API calls, not isolation of arbitrary C#.
        var model = compilation.GetSemanticModel(tree);
        foreach (var call in tree.GetRoot(cancellation).DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax>())
        {
            if (model.GetSymbolInfo(call, cancellation).Symbol is not IMethodSymbol method) continue;
            var reason = (method.ContainingType?.ToDisplayString(), method.Name) switch
            {
                ("Autodesk.Revit.UI.TaskDialog", "Show") => "Return the message as JSON instead of showing a dialog.",
                ("Autodesk.Revit.UI.Selection.Selection", "PickObject" or "PickObjects" or "PickPoint" or "PickBox" or "PickElementsByRectangle")
                    => "Use element IDs or uidoc.Selection.GetElementIds() instead of waiting for a pick.",
                _ => null
            };
            if (reason == null) continue;
            var at = call.GetLocation().GetMappedLineSpan().StartLinePosition;
            throw new ArgumentException($"request.cs({at.Line + 1},{at.Character + 1}): {reason} Nothing ran.");
        }
        return output.ToArray();
    }
}

#if REVIT2025
// Revit 2025 shares its add-in load context. Keep the compiler and its two
// Roslyn dependencies private. Only strings, the token and PE bytes cross it.
internal sealed class CompilerContext() : AssemblyLoadContext("RevitMCP.Roslyn")
{
    private static readonly string Addin = typeof(CompilerContext).Assembly.Location;

    protected override Assembly? Load(AssemblyName name) =>
        name.Name is "Microsoft.CodeAnalysis" or "Microsoft.CodeAnalysis.CSharp"
            ? LoadFromAssemblyPath(Path.Combine(Path.GetDirectoryName(Addin)!, name.Name + ".dll"))
            : null;

    internal Func<string, CancellationToken, byte[]> Create(string dbPath, string uiPath)
    {
        var type = LoadFromAssemblyPath(Addin).GetType("RevitMCP.Addin.ScriptCompiler", throwOnError: true)!;
        var compiler = Activator.CreateInstance(type, dbPath, uiPath);
        return type.GetMethod("Compile")!.CreateDelegate<Func<string, CancellationToken, byte[]>>(compiler);
    }
}
#endif

// A collectible context gives each invocation fresh statics. Keep the host
// Revit types shared, and convert the result before any Revit objects expire.
internal sealed class ScriptContext() : AssemblyLoadContext(isCollectible: true)
{
    protected override Assembly? Load(AssemblyName name) => name.Name switch
    {
        "RevitAPI" => typeof(Document).Assembly,
        "RevitAPIUI" => typeof(UIApplication).Assembly,
        _ => null
    };

    internal JsonElement Run(byte[] script, UIApplication app, UIDocument ui, Document doc, View view,
        CancellationToken cancellation)
    {
        try
        {
            using var input = new MemoryStream(script, writable: false);
            var entry = LoadFromStream(input).GetType("RevitMcpScript", throwOnError: true)!.GetMethod("Run")!;
            var run = entry.CreateDelegate<Func<UIApplication, UIDocument, Document, View, CancellationToken, object?>>();
            cancellation.ThrowIfCancellationRequested();
            object? value;
            try { value = run(app, ui, doc, view, cancellation); }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                int line = new System.Diagnostics.StackTrace(e, true).GetFrames()
                    .FirstOrDefault(f => f.GetFileName() == "request.cs")?.GetFileLineNumber() ?? 0;
                throw new InvalidOperationException($"{e.GetType().Name}{(line > 0 ? $" at request.cs line {line}" : "")}. {e.Message}", e);
            }
            cancellation.ThrowIfCancellationRequested();
            if (value is Task)
                throw new ArgumentException("Return a JSON value. Asynchronous work cannot run in a Revit transaction.");

            // Use a separate resolver so the global serializer cache does not retain script types.
            var options = new JsonSerializerOptions { MaxDepth = 24, TypeInfoResolver = new DefaultJsonTypeInfoResolver() };
            byte[] buffer = new byte[64 * 1024];
            using var output = new MemoryStream(buffer);
            try
            {
                JsonSerializer.Serialize(output, value, options);
                return JsonSerializer.Deserialize<JsonElement>(buffer.AsSpan(0, (int)output.Position));
            }
            catch (Exception e) when (e is not OperationCanceledException) // A Revit property can throw anything when read.
            {
                throw new ArgumentException("Return simple JSON under 64 KiB. Use IDs and values instead of Revit objects.", e);
            }
        }
        finally
        {
            Unload();
        }
    }
}
