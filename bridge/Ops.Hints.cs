using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using InSAT.Framework.Core.Common;
using InSAT.Framework.Core.DataModel.Instances;
using InSAT.Framework.Core.DataModel.Types;

namespace MasterScadaMcp;

// Things a user of the editor sees at a glance and a model does not: what a mistyped name was meant to be, which ST code
// still uses a renamed or deleted name, which links a deletion cut.
public sealed partial class Ops
{
    // ---------- "did you mean" ----------
    const string Cyrillic = "АВЕКМНОРСТУХаеорсух", Latin = "ABEKMHOPCTYXaeopcyx";

    // Names that look the same (П10 with a Latin "P" is not one of them, but "МО1"/"MO1" is) compare equal.
    static string Look(string s)
    {
        var b = new StringBuilder(s.Length);
        foreach (var c in s) { int k = Cyrillic.IndexOf(c); b.Append(char.ToLowerInvariant(k >= 0 ? Latin[k] : c)); }
        return b.ToString();
    }

    static int Distance(string a, string b, int max)
    {
        if (Math.Abs(a.Length - b.Length) > max) return max + 1;
        // Optimal string alignment: a swap of two neighbours (STRAT/START) is one mistake.
        int[] prev2 = new int[b.Length + 1], prev = new int[b.Length + 1], cur = new int[b.Length + 1];
        for (int j = 0; j <= b.Length; j++) prev[j] = j;
        for (int i = 1; i <= a.Length; i++)
        {
            cur[0] = i;
            int best = i;
            for (int j = 1; j <= b.Length; j++)
            {
                int d = Math.Min(Math.Min(prev[j] + 1, cur[j - 1] + 1), prev[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
                if (i > 1 && j > 1 && a[i - 1] == b[j - 2] && a[i - 2] == b[j - 1]) d = Math.Min(d, prev2[j - 2] + 1);
                cur[j] = d;
                best = Math.Min(best, d);
            }
            if (best > max) return max + 1;
            (prev2, prev, cur) = (prev, cur, prev2);
        }
        return prev[b.Length];
    }

    static List<string> Similar(string name, IEnumerable<string?> candidates, int take = 5)
    {
        var look = Look(name);
        int max = Math.Clamp(look.Length / 3, 1, 4);
        return candidates.Where(c => !string.IsNullOrEmpty(c)).Distinct().Select(c =>
            {
                var l = Look(c!);
                int d = Distance(look, l, max);
                if (d > max && look.Length >= 3 && (l.Contains(look) || (l.Length >= 3 && look.Contains(l)))) d = max;
                return (c, d);
            })
            .Where(x => x.d <= max).OrderBy(x => x.d).ThenBy(x => x.c!.Length).Take(take).Select(x => x.c!).ToList();
    }

    static string DidYouMean(string name, IEnumerable<string?> candidates)
    {
        var s = Similar(name, candidates);
        if (s.Count == 0) return "";
        var twin = s.FirstOrDefault(x => x != name && Look(x) == Look(name) && !string.Equals(x, name, StringComparison.OrdinalIgnoreCase));
        return $" Похожие: {string.Join(", ", s.Select(x => $"'{x}'"))}." + (twin != null ? $" '{twin}' отличается раскладкой (кириллица/латиница)." : "");
    }

    // Where a path stops resolving, and what is there instead.
    static string PathHint(ItemInstance root, string path)
    {
        ItemInstance at = root;
        string rest = path;
        while (true)
        {
            var next = at.OrderedChilds.Where(c => !string.IsNullOrEmpty(c.DisplayName) && rest.StartsWith(c.DisplayName + ".", StringComparison.Ordinal))
                .OrderByDescending(c => c.DisplayName.Length).FirstOrDefault();
            if (next == null) break;
            rest = rest[(next.DisplayName.Length + 1)..];
            at = next;
        }
        int dot = rest.IndexOf('.');
        var bad = dot < 0 ? rest : rest[..dot];
        var kids = at.OrderedChilds.Select(c => c.DisplayName).ToList();
        var hint = DidYouMean(bad, kids);
        if (hint.Length == 0 && kids.Count is > 0 and <= 12) hint = $" Есть: {string.Join(", ", kids)}.";
        return at == root ? $" В корне нет '{bad}'.{hint}" : $" '{at.FullName}' (id {at.Id}) есть, в нём нет '{bad}'.{hint}";
    }

    static string PropertyHint(ItemInstance i, string key)
    {
        var (list, _) = Grid(i);
        return DidYouMean(key, list.SelectMany(d => new[] { d.DisplayName, Clean(d.Name), Clean(d.Name)[(Clean(d.Name).LastIndexOf('.') + 1)..] }));
    }

    // A column asked for by a name none of the rows has: null in every row looks like "not set".
    static string[]? UnknownProps(List<ItemInstance> rows, List<string> names)
    {
        if (rows.Count == 0) return null;
        bool Has(ItemInstance i, string n) => WindowGeometryNames.Contains(n) || FindDescriptorSafe(Grid(i).list, n)
            || i.GetProperties().Any(p => p.PropertyType.TypeName == n || p.PropertyType.TypeName.EndsWith("." + n, StringComparison.Ordinal));
        var unknown = names.Where(n => !rows.Take(200).Any(i => Has(i, n))).Select(n => $"'{n}': такого свойства нет.{PropertyHint(rows[0], n)}").ToArray();
        return unknown.Length > 0 ? unknown : null;
    }

    static bool FindDescriptorSafe(System.ComponentModel.PropertyDescriptor[] list, string name)
    {
        try { return FindDescriptor(list, name) != null; } catch (McpError) { return true; }   // an ambiguous name exists
    }

    static string TypeHint(string name, IEnumerable<TypeBase> types)
    {
        var last = name[(name.LastIndexOf('.') + 1)..];
        return DidYouMean(name, types.Select(t => Short(t.TypeName))) is { Length: > 0 } hint ? hint
            : DidYouMean(last, types.Select(t => t.TypeName[(t.TypeName.LastIndexOf('.') + 1)..]).Concat(types.Select(t => t.DisplayName)));
    }

    static string ValueError(Type type, JsonElement value, Exception e)
    {
        var t = Nullable.GetUnderlyingType(type) ?? type;
        if (t.IsEnum)
        {
            var names = Enum.GetNames(t);
            return $"нет значения {value.GetRawText()}. Допустимо: {string.Join(", ", names.Take(40))}{(names.Length > 40 ? "…" : "")}.";
        }
        if (t.IsPrimitive || t == typeof(decimal))
            return $"{value.GetRawText()} не подходит, нужно {(t == typeof(bool) ? "true или false" : "число")}.";
        return e.GetBaseException().Message;
    }

    string? NothingFound(string query, ItemInstance? root)
    {
        if (query.Length < 3 || query.Contains('.')) return null;
        var hint = DidYouMean(query, AllItems().Where(i => root == null || Under(i, root)).Select(i => i.DisplayName));
        return hint.Length == 0 ? null : hint.Trim();
    }

    // ---------- names used by ST code ----------
    // ST addresses attributes by name relative to the object that owns the program: MAIN_ALRM, SHUO.MAIN_ALRM. Renaming or
    // deleting the attribute leaves the text as it was, and only the compiler notices.
    record NameUse(int Op, string What, ItemInstance Owner, string Path, string? NewPath, bool Update);
    readonly List<NameUse> nameUses = new();
    readonly List<string> batchWarnings = new();

    static bool IsProgramCode(ItemInstance i) => i.ItemType.TypeName == "MasterSCADA.Program.POUAlgoritm.ST";
    static bool IsPou(ItemInstance i) => i.ItemType.TypeName is { } t && t != "MasterSCADA.Program.Programs" && t != "MasterSCADA.Program.FunctionBlocks"
        && (t.StartsWith("MasterSCADA.Program.Program", StringComparison.Ordinal) || t.StartsWith("MasterSCADA.Program.FunctionBlock", StringComparison.Ordinal));
    static bool IsObject(ItemInstance i) => i.ItemType.TypeName is "MasterSCADA.Object" or "MasterSCADA.ObjectInstance";

    // Every (owner, relative path) by which code can name the item: the enclosing objects, or the program itself for its variables.
    static IEnumerable<(ItemInstance owner, string path)> CodeNames(ItemInstance item, string name)
    {
        string path = name;
        for (var x = item.Parent; x != null; x = x.Parent)
        {
            if (IsPou(x)) { yield return (x, name); yield break; }
            if (IsObject(x))
            {
                yield return (x, path);
                path = x.DisplayName + "." + path;
                continue;
            }
            var t = x.ItemType.TypeName;
            // Variables of a program lie in «Параметры»/«Локальные» (not named in code); anything else ends the chain.
            if (t != "MasterSCADA.Program.POUDeclarationNode") yield break;
        }
    }

    void WatchName(ItemInstance item, string? newName, bool update)
    {
        if (!(item.ItemType.TypeName is "MasterSCADA.Attribute" || IsObject(item) || item.Parent?.ItemType.TypeName == "MasterSCADA.Program.POUDeclarationNode")) return;
        var old = item.DisplayName ?? "";
        if (old.Length == 0 || old == newName) return;
        var what = $"'{item.FullName}'";
        void Add(ItemInstance at)
        {
            var renamed = newName == null ? null : CodeNames(at, newName).Select(x => x.path).ToList();
            int k = 0;
            foreach (var (owner, path) in CodeNames(at, old)) nameUses.Add(new NameUse(currentOp, what, owner, path, renamed?[k++], update));
        }
        Add(item);
        // An attribute of a library type is named by code around every instance of the type as well.
        ItemInstance? type = null;
        for (var x = item.Parent; x != null && type == null; x = x.Parent) if (x.ItemType.TypeName == "MasterSCADA.Object" && InLib(x)) type = x;
        if (type == null) return;
        foreach (var instance in type.FollowLink(CommonLinks.Reference, LinkDirection.Backward).Where(IsObject).Take(500))
        {
            string inner = RelTo(item, type);
            foreach (var (owner, path) in CodeNames(instance, instance.DisplayName))
                nameUses.Add(new NameUse(currentOp, what, owner, path + "." + inner,
                    newName == null ? null : path + "." + (inner.Contains('.') ? inner[..(inner.LastIndexOf('.') + 1)] : "") + newName, update));
        }
    }

    static readonly Regex StNoise = new(@"\(\*.*?\*\)|//[^\r\n]*|'[^'\r\n]*'|""[^""\r\n]*""", RegexOptions.Singleline | RegexOptions.Compiled);

    // Matches of a name in code, outside comments and strings and not as a part of a longer name or path.
    static List<Match> NameMatches(string code, string path)
    {
        if (code.IndexOf(path, StringComparison.OrdinalIgnoreCase) < 0) return new();
        var clean = StNoise.Replace(code, m => new string(' ', m.Length));
        var found = Regex.Matches(clean, @"(?<![\w.])" + Regex.Escape(path) + @"(?!\w)", RegexOptions.IgnoreCase).ToList();
        // CONCAT(IN1:= x), F(Q => y): inside a call the name before := or => is the function's own parameter.
        return found.Where(m => !(Regex.IsMatch(clean[(m.Index + m.Length)..Math.Min(clean.Length, m.Index + m.Length + 40)], @"^\s*(:=|=>)")
            && clean.Take(m.Index).Sum(c => c == '(' ? 1 : c == ')' ? -1 : 0) > 0)).ToList();
    }

    // Runs at the end of the batch: code fixed by a later op, or a name that exists again, is not a problem.
    void CheckNames()
    {
        if (nameUses.Count == 0) return;
        var programs = AllItems().Where(IsProgramCode).Select(i =>
        {
            ItemInstance? pou = null, owner = null;
            for (var x = i.Parent; x != null && owner == null; x = x.Parent) { if (pou == null && IsPou(x)) pou = x; if (IsObject(x)) owner = x; }
            return (code: i, pou, owner);
        }).ToList();
        var byOwner = programs.Where(x => x.owner != null).ToLookup(x => x.owner!);
        var byPou = programs.Where(x => x.pou != null).ToLookup(x => x.pou!);
        foreach (var group in nameUses.GroupBy(u => (u.Op, u.What)))
        {
            var left = new List<string>();
            int total = 0, replaced = 0;
            foreach (var u in group)
            {
                if (u.Owner.IsInvalid) continue;
                foreach (var (item, pou, _) in IsPou(u.Owner) ? byPou[u.Owner] : byOwner[u.Owner])
                {
                    if (item.IsInvalid || Own(item, "Designer.Font.Text") is not string code) continue;
                    var found = NameMatches(code, u.Path);
                    if (found.Count == 0) continue;
                    // A variable of the program itself with this name hides the attribute.
                    var first = u.Path.Contains('.') ? u.Path[..u.Path.IndexOf('.')] : u.Path;
                    if (!IsPou(u.Owner) && pou != null && pou.OrderedChilds.Any(n => n.ItemType.TypeName == "MasterSCADA.Program.POUDeclarationNode"
                        && n.OrderedChilds.Any(v => string.Equals(v.DisplayName, first, StringComparison.OrdinalIgnoreCase)))) continue;
                    if (DescendAll(u.Owner, u.Path, 1).Count > 0) continue;
                    if (u.Update && u.NewPath != null)
                    {
                        var b = new StringBuilder(code);
                        foreach (var m in Enumerable.Reverse(found)) b.Remove(m.Index, m.Length).Insert(m.Index, u.NewPath);
                        var t = item.ItemType.GetPropertyType("Designer.Font.Text", false);
                        item.SetProperty(t, b.ToString(), fireEvent: true, explicitProperty: true);
                        replaced += found.Count;
                        stTouched[item] = u.Op;
                        continue;
                    }
                    total += found.Count;
                    left.Add($"{item.Id} {(pou ?? item).FullName} ({u.Path} ×{found.Count})");
                }
            }
            if (replaced > 0) batchWarnings.Add($"#{group.Key.Op}: в коде ST заменено {replaced} упоминаний {group.Key.What}.");
            if (total > 0)
                batchWarnings.Add($"#{group.Key.Op}: {group.Key.What} — старое имя осталось в коде ST: {string.Join("; ", left.Take(5))}{(left.Count > 5 ? $" и ещё {left.Count - 5}" : "")}. Компилятор это отклонит"
                    + (group.Any(u => u.NewPath != null) ? "; rename с updateSt:true заменит имя и в коде." : "; исправьте код (op st)."));
        }
    }

    // External links a deletion cuts, by the item on the other end (library references and links of windows' own parts excluded).
    string? CutLinks(ItemInstance item)
    {
        var inside = Subtree(item).ToHashSet();
        var cut = new List<string>();
        foreach (var i in inside)
        {
            if (i.ItemType.TypeName == "MasterSCADA.View.Connection") continue;
            foreach (var l in i.LinksExceptOwn)
            {
                if (l.LinkType.TypeName is not ("MasterSCADA.ReadValue" or "MasterSCADA.WriteValue" or "Scheme.InLink" or "Scheme.OutLink")) continue;
                var other = l.GetOtherItem(i);
                if (other == null || inside.Contains(other)) continue;
                cut.Add(PathOf(other));
            }
        }
        if (cut.Count == 0) return null;
        var names = cut.Distinct().ToList();
        return $"удаление '{PathOf(item)}' обрывает внешние связи ({cut.Count}): {string.Join("; ", names.Take(4))}{(names.Count > 4 ? $" и ещё {names.Count - 4}" : "")}.";
    }

    // ---------- layer: drawing order on a scheme ----------
    object Layer(JsonElement a, List<long> refs, out long id)
    {
        var items = new List<ItemInstance>();
        if (Has(a, "ids", out var ids)) foreach (var x in ids.EnumerateArray()) items.Add(Item(x, refs));
        if (Has(a, "id", out var one)) items.Add(Item(one, refs));
        if (items.Count == 0) throw new McpError("Для layer нужен id или ids.");
        var scheme = items[0].Parent;
        if (scheme == null || scheme.ItemType.TypeName is not (ElementsType or "GroupItem")) throw new McpError($"'{items[0].FullName}' — не элемент схемы окна.");
        if (items.FirstOrDefault(i => i.Parent != scheme) is { } stray) throw new McpError($"'{stray.FullName}' лежит не на той же схеме, что '{items[0].FullName}'.");
        var above = Has(a, "above", out _) ? Item(a, "above", refs) : null;
        var below = Has(a, "below", out _) ? Item(a, "below", refs) : null;
        var to = Str(a, "to");
        if (new object?[] { above, below, to }.Count(x => x != null) != 1) throw new McpError("Для layer задайте одно: to (front | back), above или below.");
        var anchor = above ?? below;
        if (anchor != null && (anchor.Parent != scheme || items.Contains(anchor))) throw new McpError($"'{anchor.FullName}' должен быть другим элементом той же схемы.");
        // OrderedChilds is cached until the transaction ends: an earlier layer op of this batch would not be seen in it.
        var kids = scheme.Childs.OrderBy(c => c.SiblingIndex).ToList();
        var moved = kids.Where(items.Contains).ToList();   // keep their order among themselves
        var rest = kids.Where(k => !items.Contains(k)).ToList();
        int at = to switch { "back" => 0, "front" => rest.Count, null => rest.IndexOf(anchor!) + (above != null ? 1 : 0), _ => throw new McpError("to: front | back") };
        rest.InsertRange(at, moved);
        int changed = 0;
        for (int k = 0; k < rest.Count; k++) if (rest[k].SiblingIndex != k) { rest[k].SiblingIndex = k; changed++; }
        id = items[0].Id;
        return new { id, index = rest.IndexOf(items[0]), of = rest.Count, changed };
    }
}
