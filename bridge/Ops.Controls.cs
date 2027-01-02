using System.Text.Json;
using InSAT.Framework.Core.DataModel.Instances;

namespace MasterScadaMcp;

// Controls with inner arrays: tabs of a tab panel, pens of a trend, filters of a journal. The editor keeps them as
// child items (an array parameter's elements are MasterSCADA.Var.ArrayField with struct fields), not as strings.
public sealed partial class Ops
{
    const string TabControlElementsType = "MasterSCADA.View.TabControlElements";
    const string TabType = "MasterSCADA.View.ViewPanelUsage.Tab";
    const string ArrayFieldType = "MasterSCADA.Var.ArrayField";

    // ---------- tab: a new tab of «Панель вкладок» (place elements into it: parent = the tab) ----------
    object Tab(JsonElement a, List<long> refs, out long id)
    {
        var panel = Item(a, "id", refs);
        var tabs = panel.ItemType.TypeName == TabControlElementsType ? panel
            : Child(panel, TabControlElementsType) ?? throw new McpError($"'{panel.FullName}' — не панель вкладок.");
        string name = Str(a, "name") ?? throw new McpError("Не задано name вкладки.");
        // A tab made from scratch has no «Заголовок вкладки»: copy an existing one (as the panel's own tabs) and empty it.
        var template = tabs.OrderedChilds.LastOrDefault(t => t.ItemType.TypeName == TabType);
        ItemInstance tab;
        if (template != null)
        {
            tab = tabs.ManagementService.InsertCopy(template, true) ?? throw new McpError($"Редактор не скопировал вкладку в '{tabs.FullName}'.");
            int d = 0, sk = 0;
            foreach (var part in tab.Childs.Where(c => c.ItemType.TypeName is ElementsType or "MasterSCADA.View.UsageConnections").ToList())
                foreach (var k in part.Childs.ToList()) Remove(k, ref d, ref sk);
            tab.DisplayName = Unique(tabs, name, tab);
        }
        else
            tab = tabs.ManagementService.InsertChild(ResolveItemType(TabType), Unique(tabs, name, tabs))
                ?? throw new McpError($"Редактор не создал вкладку в '{tabs.FullName}'.");
        var title = Str(a, "title") ?? name;
        using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(new Dictionary<string, string> { ["Заголовок вкладки"] = title })))
            SetProps(tab, doc.RootElement, default);
        if (Has(a, "props", out var props) && props.ValueKind == JsonValueKind.Object) SetProps(tab, props, default);
        id = tab.Id;
        return new { id = tab.Id, name = tab.DisplayName, type = Short(tab.ItemType.TypeName), path = tab.FullName, title };
    }

    // ---------- pens: trend pens bound to attributes ----------
    static readonly Dictionary<string, string> PenFields = new(StringComparer.OrdinalIgnoreCase)
    {
        ["color"] = "Цвет пера", ["min"] = "MinY", ["max"] = "MaxY", ["label"] = "Подпись Y", ["unit"] = "Единица измерения",
        ["width"] = "Толщина линии", ["format"] = "Формат значений Y", ["group"] = "Название группы", ["visible"] = "Видимость",
        ["autoscale"] = "Автомасштабирование", ["style"] = "Стиль линии", ["kind"] = "Тип графика",
    };

    object Pens(JsonElement a, List<long> refs, out long id)
    {
        var trend = Item(a, "id", refs);
        if (!Has(a, "pens", out var list) || list.ValueKind != JsonValueKind.Array || list.GetArrayLength() == 0) throw new McpError("Не задан pens: [{to, …}].");
        var node = ParameterItem(true, trend, "Перья");
        int removed = 0, skipped = 0;
        if (Bool(a, "replace"))
            foreach (var old in node.OrderedChilds.Where(c => c.ItemType.TypeName == ArrayFieldType).ToList()) Remove(old, ref removed, ref skipped);
        var made = new List<object>();
        id = 0;
        foreach (var p in list.EnumerateArray())
        {
            var to = Item(p, "to", refs);
            var pen = node.ManagementService.InsertChild(ResolveItemType(ArrayFieldType)) ?? throw new McpError($"Редактор не создал перо в '{node.FullName}'.");
            pen.DisplayName = Unique(node, Str(p, "name") ?? to.DisplayName, pen);
            var value = Field(pen, "Значение");
            var before = ConnectionIds(value);
            MasterSCADA.View.Services.CreateViewLinkService.Connect(value, to, createLink: true, modifier: null,
                needToCreateForwardLink: true, needToCreateBackwardLink: false);
            if (!ConnectionIds(value).Except(before).Any())
                throw new McpError($"Редактор не привязал перо '{pen.DisplayName}' к '{to.FullName}' (тип значения?).");
            var set = new Dictionary<string, object?>();
            foreach (var f in p.EnumerateObject())
            {
                if (f.Name is "to" or "name") continue;
                if (f.Name == "props" && f.Value.ValueKind == JsonValueKind.Object)
                {
                    foreach (var x in f.Value.EnumerateObject()) set[x.Name] = SetField(pen, x.Name, x.Value);
                    continue;
                }
                if (!PenFields.TryGetValue(f.Name, out var label))
                    throw new McpError($"Поле пера '{f.Name}': допустимо to, name, {string.Join(", ", PenFields.Keys)} или props {{«подпись поля»: значение}}.");
                set[label] = SetField(pen, label, f.Value);
            }
            if (id == 0) id = pen.Id;
            made.Add(new { id = pen.Id, name = pen.DisplayName, to = to.FullName, set = set.Count > 0 ? set : null });
        }
        return new { trend = trend.FullName, pens = made, removed = removed > 0 ? removed : (int?)null };
    }

    // ---------- filters: journal filters through the editor's own JournalService (as «Редактировать журнал») ----------
    static readonly string[] CompareTypes = { "==", "!=", "<", "<=", ">", ">=", "Содержит", "Не содержит" };
    static readonly string[] ConditionTypes = { "Сравнение значений", "Принадлежность типу", "Отношение к узлу" };

    object Filters(JsonElement a, List<long> refs, out long id)
    {
        var journal = Item(a, "id", refs);
        var svc = journal.GetService(typeof(MasterSCADA.View.Services.JournalService)) as MasterSCADA.View.Services.JournalService
            ?? throw new McpError($"'{journal.FullName}' — не журнал (нет сервиса журнала).");
        if (!Has(a, "filters", out var list) || list.ValueKind != JsonValueKind.Array) throw new McpError("Не задан filters: [{name, conditions:[…]}].");
        int removed = 0;
        if (Bool(a, "replace"))
            foreach (var f in svc.Filters.ToList()) { MasterSCADA.View.Services.JournalService.DeleteFilter(f); removed++; }
        var fields = (MasterSCADA.View.Services.JournalService.Fields ?? Array.Empty<ItemInstance>()).Select(f => f.DisplayName).Where(n => !string.IsNullOrEmpty(n)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var made = new List<object>();
        id = journal.Id;
        foreach (var spec in list.EnumerateArray())
        {
            svc.AddFilter();
            var filter = svc.Filters.Last();
            if (Str(spec, "name") is { } name) filter.DisplayName = Unique(filter.Parent, name, filter);
            if (Has(spec, "enabled", out var en)) SetField(filter, "Enabled", en);
            if (Has(spec, "canDisable", out var cd)) SetField(filter, "CanDisable", cd);
            if (Str(spec, "combine") is { } combine)
            {
                if (combine is not ("И" or "Или")) throw new McpError("combine: «И» или «Или».");
                SetField(filter, "CombineType", JsonDocument.Parse(JsonSerializer.Serialize(combine)).RootElement);
            }
            var conds = new List<string>();
            if (Has(spec, "conditions", out var cl))
                foreach (var c in cl.EnumerateArray())
                {
                    var type = Str(c, "type") ?? "Сравнение значений";
                    if (!ConditionTypes.Contains(type)) throw new McpError($"type условия: {string.Join(", ", ConditionTypes)}.");
                    var field = Str(c, "field") ?? throw new McpError("У условия нет field (поле сообщения, например «Приоритет»).");
                    if (type == "Сравнение значений" && fields.Count > 0 && !fields.Contains(field))
                        throw new McpError($"Поля сообщения '{field}' нет. Поля журнала: {string.Join(", ", fields)}.");
                    var compare = Str(c, "compare") ?? "==";
                    if (!CompareTypes.Contains(compare)) throw new McpError($"compare: {string.Join(", ", CompareTypes)}.");
                    MasterSCADA.View.Services.JournalService.AddCondition(filter, type);
                    var condition = filter.Childs.First(x => x.RefName == "Conditions").OrderedChilds.Last();
                    if (Str(c, "name") is { } cn) condition.DisplayName = Unique(condition.Parent, cn, condition);
                    SetField(condition, "MessageField", JsonDocument.Parse(JsonSerializer.Serialize(field)).RootElement);
                    SetField(condition, "CompareType", JsonDocument.Parse(JsonSerializer.Serialize(compare)).RootElement);
                    if (Has(c, "value", out var v)) SetField(condition, "Value", v);
                    conds.Add($"{field} {compare} {(Has(c, "value", out var vv) ? vv.ToString() : "")}".Trim());
                }
            made.Add(new { id = filter.Id, name = filter.DisplayName, conditions = conds });
        }
        return new { journal = journal.FullName, filters = made, removed = removed > 0 ? removed : (int?)null };
    }

    // ---------- children order as in the library element (the editor's InheritorsChecker pairs children by RefName) ----------
    static int AlignOrder(ItemInstance lib, ItemInstance inst)
    {
        static string Key(ItemInstance i) => string.IsNullOrEmpty(i.RefName) ? "\0" + i.DisplayName : i.RefName;
        int moved = 0;
        var libKids = lib.OrderedChilds.ToList();
        var pos = new Dictionary<string, int>();
        for (int k = 0; k < libKids.Count; k++) pos.TryAdd(Key(libKids[k]), k);
        var kids = inst.OrderedChilds.ToList();
        var matched = kids.Where(c => pos.ContainsKey(Key(c))).ToList();
        var wanted = matched.OrderBy(c => pos[Key(c)]).ToList();
        if (!matched.SequenceEqual(wanted))
        {
            var slots = matched.Select(c => c.SiblingIndex).OrderBy(x => x).ToList();
            for (int k = 0; k < wanted.Count; k++)
                if (wanted[k].SiblingIndex != slots[k]) { wanted[k].SiblingIndex = slots[k]; moved++; }
        }
        var byKey = libKids.GroupBy(Key).ToDictionary(g => g.Key, g => g.First());
        foreach (var c in inst.OrderedChilds.ToList())
            if (byKey.TryGetValue(Key(c), out var l) && l.Childs.Count > 0) moved += AlignOrder(l, c);
        return moved;
    }

    // A struct field of an array element by RefName or label.
    static ItemInstance Field(ItemInstance parent, string key) =>
        parent.OrderedChilds.FirstOrDefault(c => c.RefName == key || string.Equals(c.DisplayName, key, StringComparison.OrdinalIgnoreCase))
        ?? throw new McpError($"У '{parent.FullName}' нет поля '{key}'. Поля: {string.Join(", ", parent.OrderedChilds.Select(c => c.DisplayName))}.");

    static object? SetField(ItemInstance parent, string key, JsonElement value)
    {
        var field = Field(parent, key);
        var v = value.ValueKind == JsonValueKind.String ? value.GetString() : value.ToString();
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(new Dictionary<string, string?> { [InitialValue] = v }));
        var set = SetProps(field, doc.RootElement, default);
        return set.TryGetValue(InitialValue, out var r) ? r : v;
    }
}
