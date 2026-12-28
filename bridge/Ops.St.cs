using InSAT.Framework.Core.DataModel.Instances;
using InSAT.Framework.Core.DataModel.Messages;
using MasterSCADA.Scheme.Services;

namespace MasterScadaMcp;

// ST programs checked with the editor's own compiler (the one its code window uses), without «Компилировать и проверить».
partial class Ops
{
    // Programs whose code this batch wrote (op st) or left with an old name, by the op that did it.
    readonly Dictionary<ItemInstance, int> stTouched = new();

    // Compiles one program and returns its errors; null when it cannot be checked. The project is not changed.
    static List<string>? CompileSt(ItemInstance code)
    {
        var pou = code.Parent;
        BaseCachedFormService? service;
        try { service = pou?.GetService<BaseCachedFormService>(); } catch { return null; }
        // A header edited by hand and not yet synchronised makes the compiler ask in a modal dialog.
        if (pou == null || service == null || service.IsHeaderChanged) return null;
        service.CompileSync(false);
        var lines = ((Own(code, "Designer.Font.Text") as string) ?? "").Split('\n');
        return service.Errors.Cast<SystemMessage>().Where(e => e.Type.ToString() == "Error").Select(e =>
        {
            int line = System.Convert.ToInt32(e.LineNumber);
            var text = line >= 1 && line <= lines.Length ? lines[line - 1].Trim() : "";
            if (text.Length > 80) text = text[..80] + "…";
            return $"{code.Id} {pou.FullName}{(line > 0 ? $", строка {line}" : "")}: {e.Message}{(text.Length > 0 ? $" «{text}»" : "")}";
        }).Distinct().ToList();
    }

    // End of a batch: the code it touched is compiled as it will be after the commit (in a dryRun too).
    void CheckTouchedSt(bool dry)
    {
        foreach (var (code, op) in stTouched.Take(50))
        {
            if (code.IsInvalid || CompileSt(code) is not { Count: > 0 } errors) continue;
            batchWarnings.Add($"#{op}: ошибки ST: {string.Join("; ", errors.Take(3))}{(errors.Count > 3 ? $" и ещё {errors.Count - 3}" : "")}");
            // A rolled back batch must not leave its errors on the program in the editor.
            if (dry) try { code.Parent!.GetService<BaseCachedFormService>()?.Errors.Clear(); } catch { }
        }
    }

    (int programs, int skipped, List<string> errors) CheckSt(ItemInstance? root)
    {
        int programs = 0, skipped = 0;
        var errors = new List<string>();
        foreach (var code in AllItems().Where(IsProgramCode).Where(i => root == null || Under(i, root)))
        {
            if (CompileSt(code) is not { } found) { skipped++; continue; }
            programs++;
            errors.AddRange(found);
        }
        return (programs, skipped, errors);
    }
}
