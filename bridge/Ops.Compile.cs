using System.Collections;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using InSAT.Framework.Core.DataModel.Instances;
using InSAT.Framework.Core.DataModel.Messages;

namespace MasterScadaMcp;

// «Компилировать и проверить» without its window: the same ProjectManagerService.CheckProjectConfig, which the editor also
// runs outside the UI thread. The caller starts it and asks for the state, so the pipe and the editor stay responsive.
partial class Ops
{
    sealed class ProjectBuild { public Stopwatch Time = Stopwatch.StartNew(); public Task<bool>? Task; }
    static volatile ProjectBuild? build;
    // A build that never ends (seen never, but it would lock every edit until the editor restarts) stops counting after half an hour.
    internal static bool Building => build is { Task.IsCompleted: false } b && b.Time.Elapsed < TimeSpan.FromMinutes(30);

    object CompileProject(JsonElement a)
    {
        var type = AppDomain.CurrentDomain.GetAssemblies().Where(x => !x.IsDynamic)
            .Select(x => x.GetType("MasterSCADA.Controllers.RT.Services.ProjectManager.ProjectManagerService", false)).FirstOrDefault(x => x != null);
        var service = type == null ? null : P.GetService(type);
        var run = type?.GetMethod("CheckProjectConfig");
        if (service == null || run == null || run.GetParameters().Length != 3) throw new McpError("Эта версия редактора не даёт запустить компиляцию из моста: «Компилировать и проверить» в редакторе.");
        if (Bool(a, "start") && !Building)
        {
            if (type!.GetMethod("CanCompileProject", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.Invoke(service, null) is false)
                throw new McpError("В проекте нет узла (АРМ или контроллера): компилировать нечего.");
            (type.GetProperty("Errors")?.GetValue(service) as IList)?.Clear();
            AllItems();
            var next = new ProjectBuild();
            next.Task = Task.Run(() => run.Invoke(service, new object?[] { null, true, false }) is true);
            build = next;
        }
        var b = build ?? throw new McpError("Компиляция не запускалась.");
        if (!b.Task!.IsCompleted) return new { running = true, ms = b.Time.ElapsedMilliseconds };
        b.Time.Stop();
        if (b.Task.IsFaulted) throw new McpError("Компиляция прервана: " + b.Task.Exception!.GetBaseException().Message);
        // The last errors reach the collection through the dispatcher queue: take what is still waiting there.
        type!.GetMethod("UpdateErrors", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public, null, Type.EmptyTypes, null)?.Invoke(service, null);
        var all = ((IEnumerable)type.GetProperty("Errors")!.GetValue(service)!).Cast<SystemMessage>().ToList();
        var errors = all.Where(e => e.Type.ToString() == "Error").Select(BuildMessage).Distinct().ToList();
        var warnings = all.Where(e => e.Type.ToString() != "Error").Select(BuildMessage).Distinct().ToList();
        // The compiler says nothing about programs it does not see.
        errors.AddRange(LostRefNames());
        int limit = Int(a, "limit", 5, 1, 5000);
        return new { ok = b.Task.Result && errors.Count == 0, ms = b.Time.ElapsedMilliseconds, count = errors.Count, errors = Grouped(errors, limit),
            warningCount = warnings.Count > 0 ? warnings.Count : (int?)null, warnings = warnings.Count > 0 ? Grouped(warnings, limit) : null };
    }

    string BuildMessage(SystemMessage e)
    {
        var item = e.Source as ItemInstance;
        string at = item != null ? item.Id + " " + PathOf(item) : e.SourceName ?? "";
        int line = System.Convert.ToInt32(e.LineNumber);
        return $"{at}{(line > 0 ? $", строка {line}" : "")}: {e.Message}".TrimStart(':', ' ');
    }

    static readonly Regex Variable = new(@"'+[^']*'+|«[^»]*»|\[Id\s*=\s*\d+\]|(?:Объекты|Библиотеки|Система)\.[^:,;()]*|\d+", RegexOptions.Compiled);

    // A hundred messages that differ only by the name of an item are one message for the reader: a few of each kind, rare kinds first.
    static string[] Grouped(List<string> messages, int perKind)
    {
        var lines = new List<string>();
        foreach (var kind in messages.GroupBy(m => Variable.Replace(m, "_")).OrderBy(g => g.Count()))
        {
            int n = kind.Count();
            lines.AddRange(kind.Take(perKind).Select(m => m.Trim(' ', '-')));
            if (n > perKind) lines.Add($"… и ещё {n - perKind} таких же (limit — примеров каждого вида)");
        }
        return lines.ToArray();
    }
}
