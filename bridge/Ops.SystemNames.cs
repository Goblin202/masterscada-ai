using System.Text.Json;
using InSAT.Framework.Core.DataModel.Instances;

namespace MasterScadaMcp;

// Container nodes are found by the editor and its compiler by RefName, not by the name in the tree: «Программы» of an object is
// FindChildByRefName("Programs"). Writing DisplayName overwrites RefName with the same text, and so does a copy; then the
// project compiles without a single error, but the programs of the object are not in it and never run.
partial class Ops
{
    static readonly Dictionary<string, string> SystemRefNames = new()
    {
        ["MasterSCADA.Resources"] = "Resources",
        ["MasterSCADA.Program.Programs"] = "Programs",
        ["MasterSCADA.Program.FunctionBlocks"] = "FunctionBlocks",
        ["MasterSCADA.Program.Functions"] = "Functions",
        ["MasterSCADA.View.ViewDeclarationInObjects"] = "Mnemoschemes",
        ["MasterSCADA.View.ViewTypes"] = "Mnemoschemes",
        ["MasterSCADA.AlarmUsages"] = "Alarms",
        ["MasterSCADA.Library.AlarmTypes"] = "Alarms",
    };

    static bool LostRefName(ItemInstance i) => SystemRefNames.TryGetValue(i.ItemType.TypeName, out var want) && i.RefName != want
        && i.Parent?.Childs.Any(c => c != i && c.RefName == want) != true;

    // Gives a container its fixed RefName back; other items keep the one the editor derives from the name.
    static bool KeepRefName(ItemInstance i)
    {
        if (!LostRefName(i)) return false;
        var type = i.ItemType.GetPropertyType("RefName", false);
        if (type == null) return false;
        i.SetProperty(type, SystemRefNames[i.ItemType.TypeName], fireEvent: true, explicitProperty: true);
        return true;
    }

    // Only «Программы» is known to break a build; the same loss in «Окна» or «Сообщения» leaves the compiled project identical.
    static bool LostPrograms(ItemInstance i) => i.ItemType.TypeName == "MasterSCADA.Program.Programs" && LostRefName(i);

    // op repair: types and their instances are paired by RefName, so the whole project is repaired at once by default.
    object Repair(JsonElement a, List<long> refs, out long id)
    {
        var root = Has(a, "id", out _) ? Item(a, "id", refs) : null;
        var broken = AllItems().Where(LostPrograms).Where(i => root == null || i == root || Under(i, root)).ToList();
        foreach (var i in broken) KeepRefName(i);
        id = root?.Id ?? 0;
        return new { repaired = broken.Count };
    }

    List<string> LostRefNames() => AllItems().Where(i => LostPrograms(i) && i.Childs.Any()).Select(i =>
        $"{i.Id} {PathOf(i)}: внутреннее имя «{i.RefName}» вместо «Programs» — компилятор не видит эту папку, программы ST внутри не компилируются и не исполняются. Исправить: editor_edit op=repair").ToList();
}
