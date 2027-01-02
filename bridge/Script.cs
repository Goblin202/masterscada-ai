using System.IO;
using System.Reflection;
using System.Text.Json;
using InSAT.Framework.Core.DataModel.Instances;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace MasterScadaMcp;

sealed record Script(MethodInfo? Run, bool CheckOnly, bool ReadOnly, bool All);

public sealed partial class Ops
{
    const string Prelude =
        "using System; using System.Linq; using System.Collections.Generic; using System.Text; " +
        "using InSAT.Framework.Core.Common; using InSAT.Framework.Core.DataModel.Instances; using InSAT.Framework.Core.DataModel.Types; " +
        "using MasterScadaMcp; using static MasterScadaMcp.Api; " +
        "public static class McpUserScript { public static object Run(ProjectInstance Project) {\n";

    // Building ~300 MetadataReferences takes seconds; it is done once per editor process.
    static readonly Lazy<MetadataReference[]> References = new(() =>
        ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? "").Split(Path.PathSeparator)
            .Concat(AppDomain.CurrentDomain.GetAssemblies().Where(x => !x.IsDynamic && x.Location.Length > 0).Select(x => x.Location))
            .Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p)).ToArray(), LazyThreadSafetyMode.ExecutionAndPublication);
    static readonly Dictionary<string, MethodInfo> Cache = new();

    public static void WarmUpScripting()
    {
        try { Build("return null;"); } catch { }
    }

    internal static Script Compile(JsonElement a)
    {
        string code = Str(a, "code") ?? throw new McpError("Не задан code.");
        var run = Build(code);
        return new Script(run, Bool(a, "checkOnly"), Bool(a, "readOnly"), code.Contains("GetAllItems"));
    }

    static MethodInfo Build(string code)
    {
        lock (Cache) if (Cache.TryGetValue(code, out var cached)) return cached;
        var tree = CSharpSyntaxTree.ParseText(Prelude + code + "\n} }");
        var compilation = CSharpCompilation.Create("McpScript_" + Guid.NewGuid().ToString("N"), new[] { tree }, References.Value,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Release));
        using var stream = new MemoryStream();
        var emit = compilation.Emit(stream);
        if (!emit.Success)
            throw new McpError("Ошибка компиляции:\n" + string.Join("\n", emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Take(20)));
        var method = Assembly.Load(stream.ToArray()).GetType("McpUserScript")!.GetMethod("Run")!;
        lock (Cache) { if (Cache.Count > 200) Cache.Clear(); Cache[code] = method; }
        return method;
    }

    object RunScript(JsonElement a, Script script)
    {
        if (script.CheckOnly) return new { compiled = true, executed = false };
        if (!script.ReadOnly) { Writable(); if (WantBackup(a)) Backup(); }
        JsonElement json;
        using (var transaction = P.ActionManager.CreateTransaction("MCP: C# скрипт"))
        {
            // A lazily loaded project adds items while a script enumerates them.
            if (script.All) AllItems();
            Api.Use(P);
            // The result is serialized before the commit: a lazy one still runs code of the script, and a result that cannot be
            // sent must fail the script as a whole, not report an error about changes that stayed.
            try
            {
                var result = script.Run!.Invoke(null, new object[] { P });
                try { json = JsonSerializer.SerializeToElement(result, EditorAddin.Json); }
                catch (Exception e) when (e is JsonException or NotSupportedException)
                { throw new McpError($"Результат скрипта нельзя передать ({e.Message.Split('\n')[0].Trim()}). Изменения отменены; верните строки, числа или простые объекты."); }
            }
            finally { Api.Use(null); }
            // Read-only scripts never commit: anything they changed is rolled back on dispose.
            if (!script.ReadOnly) transaction.Commit();
        }
        return new { result = json };
    }
}
