using System.Globalization;
using System.Text;
using System.Text.Json;
using InSAT.Framework.Core.Common;
using InSAT.Framework.Core.DataModel.Instances;
using InSAT.Framework.Core.DataModel.Types;

namespace MasterScadaMcp;

// Subtree-level operations that used to need ad-hoc editor_script code:
// listing external links, comparing two branches, re-pointing links between copies, instancing types.
public sealed partial class Ops
{
    const string Library = "Библиотеки.";
    const string ConnectionType = "MasterSCADA.View.Connection";
    static readonly HashSet<string> CompareNoise = new() { "SiblingIndex", "DefId", "OriginId", "DisplayName" };

    // A link in its forward orientation: Source -[Type]-> Target.
    readonly record struct LinkRef(LinkType Type, ItemInstance Source, ItemInstance Target)
    {
        public (string, long, long) Key => (Type.TypeName, Source.Id, Target.Id);
    }

    static LinkRef Oriented(LinkInstance l, ItemInstance from)
    {
        var o = l.GetOtherItem(from);
        return l.GetDirection(from) == LinkDirection.Forward ? new(l.LinkType, from, o) : new(l.LinkType, o, from);
    }

    static bool HasLink(LinkRef r) =>
        r.Source.LinksExceptOwn.Any(l => l.LinkType == r.Type && l.GetDirection(r.Source) == LinkDirection.Forward && l.GetOtherItem(r.Source) == r.Target);

    static LinkType ResolveLinkType(string name)
    {
        LinkType? t = null;
        try { t = TypesManager.Instance.GetLinkType(name); } catch { }
        if (t == null && !name.StartsWith("MasterSCADA.", StringComparison.Ordinal))
            try { t = TypesManager.Instance.GetLinkType("MasterSCADA." + name); } catch { }
        return t ?? throw new McpError($"Неизвестный тип связи '{name}'.{TypeHint(name, TypesManager.Instance.LinkTypes.Cast<TypeBase>())} Список: editor_types kind=link.");
    }

    static HashSet<string> LinkTypes(JsonElement a) => Strs(a, "types").Select(n => ResolveLinkType(n).TypeName).ToHashSet();

    // Root first, then descendants; children named in `skip` are not entered.
    static IEnumerable<ItemInstance> Subtree(ItemInstance root, ICollection<string>? skip = null)
    {
        var stack = new Stack<ItemInstance>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var i = stack.Pop();
            yield return i;
            foreach (var c in i.OrderedChilds.Reverse())
                if (skip == null || !skip.Contains(c.DisplayName)) stack.Push(c);
        }
    }

    bool InLib(ItemInstance i) => PathOf(i).StartsWith(Library, StringComparison.Ordinal);

    // "." for the root itself, otherwise the path relative to root.
    string Rel(ItemInstance i, ItemInstance root) => i == root ? "." : RelTo(i, root);

    string LinkLine(LinkRef r, ItemInstance self, Func<ItemInstance, string> name)
    {
        bool fwd = r.Source == self;
        var other = fwd ? r.Target : r.Source;
        var t = Short(r.Type.TypeName);
        return fwd ? $"-{t}-> {name(other)}" : $"<-{t}- {name(other)}";
    }

    // Links of one item to the outside world (library type references hidden unless the item is in a library).
    string[]? ItemLinks(ItemInstance i)
    {
        bool lib = InLib(i);
        var list = i.LinksExceptOwn.Where(l => lib || !InLib(l.GetOtherItem(i)))
            .Select(l => LinkLine(Oriented(l, i), i, PathOf)).ToArray();
        return list.Length == 0 ? null : list;
    }

    // Property values by name/label for editor_find props=[...].
    static Dictionary<string, object?> Values(ItemInstance i, List<string> names)
    {
        var (list, owner) = Grid(i);
        var d = new Dictionary<string, object?>();
        foreach (var n in names)
        {
            if (WindowGeometryNames.Contains(n)) { d[n] = WindowGeometry(i); continue; }
            try
            {
                var pd = FindDescriptor(list, n);
                if (pd != null) { d[n] = Wire(pd.GetValue(owner(pd))); continue; }
            }
            catch (McpError e) { d[n] = "<" + e.Message + ">"; continue; }
            var raw = i.GetProperties().FirstOrDefault(p => p.PropertyType.TypeName == n || p.PropertyType.TypeName.EndsWith("." + n, StringComparison.Ordinal));
            d[n] = raw == null ? null : Wire(raw.Value);
        }
        return d;
    }

    // ---------- links: links of a subtree, one text line each ----------
    object Links(JsonElement a)
    {
        var root = Item(a, "id");
        bool external = Bool(a, "external", true), library = Bool(a, "library") || InLib(root), connections = Bool(a, "connections", true);
        var to = Has(a, "to", out var tv) ? Item(tv) : null;
        var types = LinkTypes(a);
        int offset = Int(a, "offset", 0, 0, int.MaxValue), limit = Int(a, "limit", 200, 1, 5000);
        var seen = new HashSet<(string, long, long)>();
        var lines = new List<string>();
        foreach (var i in Subtree(root))
            foreach (var l in i.LinksExceptOwn)
            {
                var o = l.GetOtherItem(i);
                bool inside = Under(o, root);
                if (external && inside) continue;
                if (!library && InLib(o)) continue;
                if (!connections && o.ItemType.TypeName == ConnectionType) continue;
                if (to != null && !Under(o, to)) continue;
                if (types.Count > 0 && !types.Contains(l.LinkType.TypeName)) continue;
                var r = Oriented(l, i);
                if (!seen.Add(r.Key)) continue;
                lines.Add(Rel(i, root) + " " + LinkLine(r, i, x => Under(x, root) ? "~" + Rel(x, root) : PathOf(x)));
            }
        return new
        {
            root = PathOf(root), total = lines.Count, offset,
            __text = string.Join("\n", lines.Skip(offset).Take(limit)),
        };
    }

    // ---------- compare two branches (e.g. an object and its copy) ----------
    object Compare(JsonElement a)
    {
        var A = Item(a, "a"); var B = Item(a, "b");
        bool props = Bool(a, "props", true), links = Bool(a, "links"), layout = Bool(a, "layout");
        var skip = Strs(a, "skip").ToHashSet();
        int limit = Int(a, "limit", 200, 1, 5000);
        // Prefix replacements applied to A's external link ends before comparing with B ("…P10" → "…P38").
        var map = new List<(string from, string to)>();
        if (Has(a, "map", out var mv) && mv.ValueKind == JsonValueKind.Object)
            foreach (var p in mv.EnumerateObject()) map.Add((p.Name, p.Value.GetString() ?? ""));

        Dictionary<string, ItemInstance> Index(ItemInstance root) =>
            Subtree(root, skip).GroupBy(i => Rel(i, root)).ToDictionary(g => g.Key, g => g.First());
        var ia = Index(A); var ib = Index(B);

        var lines = new List<string>();
        int onlyA = 0, onlyB = 0, propDiffs = 0, linkDiffs = 0;
        foreach (var k in ia.Keys.Where(k => !ib.ContainsKey(k)).OrderBy(k => k, StringComparer.Ordinal)) { onlyA++; lines.Add("-A " + k); }
        foreach (var k in ib.Keys.Where(k => !ia.ContainsKey(k)).OrderBy(k => k, StringComparer.Ordinal)) { onlyB++; lines.Add("+B " + k); }

        static string Val(object? v)
        {
            var s = System.Convert.ToString(Wire(v), CultureInfo.InvariantCulture) ?? "-";
            return s.Length > 100 ? s[..100] + "…" : s;
        }
        Dictionary<string, string> Own(ItemInstance i)
        {
            var d = new Dictionary<string, string>();
            foreach (var p in i.GetProperties())
            {
                var n = p.PropertyType.TypeName;
                if (CompareNoise.Contains(n) || (!layout && n.StartsWith("Designer.Layout.", StringComparison.Ordinal)) || p.Value == null) continue;
                d[n] = Val(p.Value);
            }
            return d;
        }
        HashSet<string> Ext(ItemInstance i, ItemInstance root, bool mapped)
        {
            var set = new HashSet<string>();
            bool lib = InLib(root);
            foreach (var l in i.LinksExceptOwn)
            {
                var o = l.GetOtherItem(i);
                if (!lib && InLib(o)) continue;
                set.Add(LinkLine(Oriented(l, i), i, x =>
                {
                    if (Under(x, root)) return "~" + Rel(x, root);
                    var p = PathOf(x);
                    if (mapped) foreach (var (f, t) in map) if (p.StartsWith(f, StringComparison.Ordinal)) { p = t + p[f.Length..]; break; }
                    return p;
                }));
            }
            return set;
        }

        foreach (var k in ia.Keys.Where(ib.ContainsKey).OrderBy(k => k, StringComparer.Ordinal))
        {
            var x = ia[k]; var y = ib[k];
            if (x.ItemType != y.ItemType) { propDiffs++; lines.Add($"~ {k} | тип: {Short(x.ItemType.TypeName)} => {Short(y.ItemType.TypeName)}"); }
            if (props)
            {
                var px = Own(x); var py = Own(y);
                foreach (var n in px.Keys.Union(py.Keys).OrderBy(n => n, StringComparer.Ordinal))
                {
                    px.TryGetValue(n, out var vx); py.TryGetValue(n, out var vy);
                    if (vx == vy) continue;
                    propDiffs++;
                    lines.Add($"~ {k} | {n}: {vx ?? "-"} => {vy ?? "-"}");
                }
            }
            if (links)
            {
                var lx = Ext(x, A, true); var ly = Ext(y, B, false);
                foreach (var s in lx.Except(ly)) { linkDiffs++; lines.Add($"L-A {k} {s}"); }
                foreach (var s in ly.Except(lx)) { linkDiffs++; lines.Add($"L+B {k} {s}"); }
            }
        }
        return new
        {
            a = PathOf(A), b = PathOf(B), itemsA = ia.Count, itemsB = ib.Count, onlyA, onlyB, propDiffs, linkDiffs,
            truncated = lines.Count > limit,
            __text = string.Join("\n", lines.Take(limit)),
        };
    }

    // ---------- edit ops ----------

    // relink: links that cross the boundary of `from` (one end inside, one outside) are moved so that the inside end
    // becomes the item with the same relative path under `to`. Only links of items in `root` (default: from) are looked at.
    object Relink(JsonElement a, List<long> refs)
    {
        var from = Item(a, "from", refs); var to = Item(a, "to", refs);
        var scope = Has(a, "root", out var rv) ? Item(rv, refs) : from;
        bool copy = Bool(a, "copy"), connections = Bool(a, "connections", true), fromLib = InLib(from);
        var types = LinkTypes(a);
        var skip = Strs(a, "skip").Select(s => s.TrimStart('.')).ToHashSet();
        var map = new Dictionary<string, string>();
        if (Has(a, "map", out var mv) && mv.ValueKind == JsonValueKind.Object)
            foreach (var p in mv.EnumerateObject()) map[p.Name.TrimStart('.')] = (p.Value.GetString() ?? "").TrimStart('.');
        string toPath = PathOf(to);

        var seen = new HashSet<(string, long, long)>();
        var todo = new List<(LinkRef old, LinkRef neu, string line)>();
        int skipped = 0;
        foreach (var i in Subtree(scope))
            foreach (var l in i.LinksExceptOwn.ToList())
            {
                var r = Oriented(l, i);
                if (!seen.Add(r.Key)) continue;
                if (types.Count > 0 && !types.Contains(r.Type.TypeName)) continue;
                bool sIn = Under(r.Source, from), dIn = Under(r.Target, from);
                if (sIn == dIn) continue;
                var moved = sIn ? r.Source : r.Target;
                var other = sIn ? r.Target : r.Source;
                if (!fromLib && InLib(other)) continue;
                if (!connections && other.ItemType.TypeName == ConnectionType) continue;
                var rel = moved == from ? "" : RelTo(moved, from);
                if (skip.Contains(rel)) { skipped++; continue; }
                if (map.TryGetValue(rel, out var renamed)) rel = renamed;
                var target = rel.Length == 0 ? to : ByPathOrNull(toPath + "." + rel)
                    ?? throw new McpError($"В '{toPath}' нет элемента '{rel}' (связь с {PathOf(other)}). Добавьте его в map или skip.");
                var neu = sIn ? r with { Source = target } : r with { Target = target };
                todo.Add((r, neu, $"{(rel.Length == 0 ? "." : rel)} {LinkLine(neu, target, PathOf)}"));
            }

        int existed = 0;
        foreach (var (old, neu, _) in todo)
        {
            if (!copy) P.DeleteLink(old.Type, old.Source, old.Target, false);
            if (HasLink(neu)) existed++;
            else P.AddLink(neu.Type, neu.Source, neu.Target, false, true);
        }
        return new
        {
            relinked = todo.Count, mode = copy ? "copy" : "move", existed = existed > 0 ? existed : (int?)null, skipped = skipped > 0 ? skipped : (int?)null,
            from = PathOf(from), to = toPath,
            sample = todo.Take(15).Select(t => t.line).ToArray(),
        };
    }

    // copy options for the external links a fresh copy inherits from its source:
    //   links=false            — drop them (library links and Reference links are kept);
    //   remap={branch: branch} — move the far end from one branch to the same relative path in another, e.g.
    //                            {"Система.АРМ 1.Протоколы.LIGHT.LIGHT_12341": "$0"} after copying the module as op 0.
    object? CopyLinks(ItemInstance copy, JsonElement a, List<long> refs)
    {
        bool drop = Has(a, "links", out var lv) && lv.ValueKind == JsonValueKind.False;
        var remap = new List<(ItemInstance from, ItemInstance to)>();
        if (Has(a, "remap", out var rm) && rm.ValueKind == JsonValueKind.Object)
            foreach (var p in rm.EnumerateObject())
            {
                using var key = JsonDocument.Parse(JsonSerializer.Serialize(p.Name));
                remap.Add((Item(key.RootElement, refs), Item(p.Value, refs)));
            }
        remap = remap.OrderByDescending(x => x.from.FullName.Length).ToList();   // the more specific branch wins
        if (!drop && remap.Count == 0) return null;
        var seen = new HashSet<(string, long, long)>();
        var todo = new List<(LinkRef old, LinkRef? neu)>();
        foreach (var i in Subtree(copy))
            foreach (var l in i.LinksExceptOwn.ToList())
            {
                var r = Oriented(l, i);
                if (!seen.Add(r.Key)) continue;
                var other = r.Source == i ? r.Target : r.Source;
                if (Under(other, copy) || InLib(other)) continue;
                var m = remap.FirstOrDefault(x => Under(other, x.from));
                if (m.from != null)
                {
                    var target = other == m.from ? m.to : ByPathOrNull(PathOf(m.to) + "." + RelTo(other, m.from))
                        ?? throw new McpError($"В '{PathOf(m.to)}' нет элемента '{RelTo(other, m.from)}' (связь копии {PathOf(i)}).");
                    todo.Add((r, r.Source == other ? r with { Source = target } : r with { Target = target }));
                }
                else if (drop && r.Type != CommonLinks.Reference) todo.Add((r, null));
            }
        int moved = 0, dropped = 0;
        foreach (var (old, neu) in todo)
        {
            P.DeleteLink(old.Type, old.Source, old.Target, false);
            if (neu is { } n) { moved++; if (!HasLink(n)) P.AddLink(n.Type, n.Source, n.Target, false, true); }
            else dropped++;
        }
        return new { remapped = moved > 0 ? moved : (int?)null, dropped = dropped > 0 ? dropped : (int?)null };
    }

    ItemInstance? ByPathOrNull(string path)
    {
        try { return ByPath(path); } catch (McpError) { return null; }
    }

    // Instance of a library type (what dragging a type from the library does): the instance item type is taken
    // from an existing instance of the same source (or of a source of the same kind); "type" overrides.
    ItemType InstanceTypeOf(ItemInstance source)
    {
        // Fast path: an existing instance references this very source.
        foreach (var l in source.LinksExceptOwn)
            if (l.LinkType == CommonLinks.Reference && l.GetDirection(source) == LinkDirection.Backward && l.GetOtherItem(source).ItemType != source.ItemType)
                return l.GetOtherItem(source).ItemType;
        ItemType? same = null;
        foreach (var i in AllItems())
        {
            if (i.ItemType == source.ItemType) continue;
            var r = i.FollowFirstLink(CommonLinks.Reference, true);
            if (r == null) continue;
            if (r == source) return i.ItemType;
            if (same == null && r.ItemType == source.ItemType) same = i.ItemType;
        }
        if (same != null) return same;
        if (source.ItemType.TypeName == "MasterSCADA.Object") return ResolveItemType("MasterSCADA.ObjectInstance");
        throw new McpError($"Не удалось определить тип экземпляра для '{PathOf(source)}' ({Short(source.ItemType.TypeName)}). Укажите type.");
    }

    // copyprops: stored property values (e.g. MasterSCADA.Var.Convertation of a window link) from one item to others.
    object CopyProps(JsonElement a, List<long> refs, out long firstId)
    {
        var src = Item(a, "id", refs);
        var targets = new List<ItemInstance>();
        if (Has(a, "to", out var tv))
        {
            if (tv.ValueKind == JsonValueKind.Array) foreach (var x in tv.EnumerateArray()) targets.Add(Item(x, refs));
            else targets.Add(Item(tv, refs));
        }
        if (targets.Count == 0) throw new McpError("Для copyprops нужен to.");
        var stored = src.GetProperties().Where(p => p.Value != null).ToList();
        var names = Strs(a, "props");
        var picked = names.Count == 0
            ? stored.Where(p => !Noise.Contains(p.PropertyType.TypeName) && !CompareNoise.Contains(p.PropertyType.TypeName)).ToList()
            : names.Select(n => stored.FirstOrDefault(p => p.PropertyType.TypeName == n || p.PropertyType.TypeName.EndsWith("." + n, StringComparison.Ordinal))
                ?? throw new McpError($"У '{PathOf(src)}' нет сохранённого свойства '{n}'. Есть: {string.Join(", ", stored.Select(p => p.PropertyType.TypeName))}.")).ToList();
        foreach (var t in targets)
            foreach (var p in picked)
                t.SetProperty(p.PropertyType, p.Value, fireEvent: true, explicitProperty: true);
        firstId = targets[0].Id;
        return new { from = src.Id, to = targets.Select(t => t.Id).ToArray(), props = picked.Select(p => p.PropertyType.TypeName).ToArray() };
    }

    // copy with times/step: N copies, numeric properties shifted by k*step (e.g. {"Y": 40} for a column of rows).
    object CopyMany(ItemInstance source, ItemInstance parent, JsonElement a, int times, List<long> refs, out long firstId)
    {
        Has(a, "props", out var props);
        Has(a, "step", out var step);
        string? name = Str(a, "name");
        var made = new List<object>();
        firstId = 0;
        for (int k = 1; k <= times; k++)
        {
            var copy = parent.ManagementService.InsertCopy(source, true);
            if (name != null) copy.DisplayName = Unique(copy.Parent, name.Contains("{n}") ? name.Replace("{n}", k.ToString(CultureInfo.InvariantCulture)) : times == 1 ? name : $"{name} {k}", copy);
            KeepRefName(copy);
            var values = new Dictionary<string, object?>();
            if (props.ValueKind == JsonValueKind.Object)
                foreach (var p in props.EnumerateObject()) values[p.Name] = JsonSerializer.Deserialize<object>(p.Value.GetRawText());
            if (step.ValueKind == JsonValueKind.Object)
                foreach (var s in step.EnumerateObject())
                {
                    double delta = s.Value.GetDouble(), baseValue;
                    if (props.ValueKind == JsonValueKind.Object && props.TryGetProperty(s.Name, out var given) && given.ValueKind == JsonValueKind.Number)
                        baseValue = given.GetDouble() + (k - 1) * delta;
                    else
                    {
                        var (list, owner) = Grid(source);
                        var d = FindDescriptor(list, s.Name) ?? throw new McpError($"У '{PathOf(source)}' нет свойства '{s.Name}' для step.");
                        baseValue = System.Convert.ToDouble(d.GetValue(owner(d)), CultureInfo.InvariantCulture) + k * delta;
                    }
                    values[s.Name] = baseValue;
                }
            Dictionary<string, object?>? set = null;
            if (values.Count > 0)
            {
                using var doc = JsonDocument.Parse(JsonSerializer.Serialize(values));
                set = SetProps(copy, doc.RootElement, default);
            }
            if (firstId == 0) firstId = copy.Id;
            made.Add(new { id = copy.Id, name = copy.DisplayName, set, links = CopyLinks(copy, a, refs) });
        }
        return times == 1 ? made[0] : new { copies = made };
    }
}
