using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using InSAT.Framework.Core.DataModel.Instances;
using InSAT.Framework.Core.DataModel.Types;
using Media = System.Windows.Media;
using Imaging = System.Windows.Media.Imaging;

namespace MasterScadaMcp;

// Screen-building operations that used to need editor_script: clearing a window, click actions, styling by mask,
// exporting a subtree to a file and a PNG layout preview.
public sealed partial class Ops
{
    const string ConnectionsType = "MasterSCADA.View.Connections";
    const string UsageConnectionsType = "MasterSCADA.View.UsageConnections";
    const BindingFlags AnyMember = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

    // ---------- paths inside items created in the same batch ----------
    // Walks children by display name; names may contain dots, so every split is tried.
    static List<ItemInstance> DescendAll(ItemInstance from, string rel, int limit)
    {
        var found = new List<ItemInstance>();
        void Walk(ItemInstance at, string r)
        {
            foreach (var c in at.OrderedChilds)
            {
                if (found.Count >= limit) return;
                var name = c.DisplayName ?? "";
                if (name.Length == 0) continue;
                if (name == r) found.Add(c);
                else if (r.Length > name.Length + 1 && r[name.Length] == '.' && r.StartsWith(name, StringComparison.Ordinal)) Walk(c, r[(name.Length + 1)..]);
            }
        }
        Walk(from, rel);
        return found;
    }

    static ItemInstance? Descend(ItemInstance from, string rel)
    {
        foreach (var c in from.OrderedChilds)
        {
            var name = c.DisplayName ?? "";
            if (name.Length == 0) continue;
            if (name == rel) return c;
            if (rel.Length > name.Length + 1 && rel[name.Length] == '.' && rel.StartsWith(name, StringComparison.Ordinal))
            {
                var r = Descend(c, rel[(name.Length + 1)..]);
                if (r != null) return r;
            }
        }
        return null;
    }

    static ItemInstance WindowOf(ItemInstance start)
    {
        var w = start;
        while (w != null && Child(w, ElementsType) == null) w = w.Parent;
        return w ?? throw new McpError($"'{start.FullName}' не является окном или панелью и не лежит внутри окна.");
    }

    static ItemInstance? ConnectionsOf(ItemInstance owner) =>
        owner.Childs.FirstOrDefault(c => c.ItemType.TypeName is ConnectionsType or UsageConnectionsType);

    static Regex Glob(string mask) =>
        new("^" + Regex.Escape(mask).Replace("\\*", ".*").Replace("\\?", ".") + "$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    static void Remove(ItemInstance i, ref int deleted, ref int skipped)
    {
        if (i.IsInvalid) return;
        if (!i.ManagementService.CanDelete()) { skipped++; return; }
        i.ManagementService.Delete();
        deleted++;
    }

    // ---------- clear: delete everything from a window's scheme and/or links ----------
    object Clear(JsonElement a, List<long> refs, out long id)
    {
        var w = WindowOf(Item(a, "id", refs));
        id = w.Id;
        var parts = Strs(a, "parts");
        if (parts.Count == 0) parts = new() { "Схема", "Связи" };
        foreach (var p in parts) if (p is not ("Схема" or "Связи")) throw new McpError("parts: \"Схема\" и/или \"Связи\".");
        var mask = Str(a, "match") is { } m ? Glob(m) : null;
        // keep: names (masks) that survive the clear — elements the user drew or moved by hand.
        var keep = Strs(a, "keep").Select(Glob).ToList();
        bool Kept(ItemInstance e) => keep.Any(k => k.IsMatch(e.DisplayName ?? ""));
        int elements = 0, links = 0, skipped = 0;
        var folder = ConnectionsOf(w);
        // Links first: they point at element parameters that are about to disappear.
        if (parts.Contains("Связи") && mask == null && keep.Count == 0 && folder != null)
            foreach (var c in folder.OrderedChilds.ToList()) Remove(c, ref links, ref skipped);
        if (parts.Contains("Схема"))
        {
            foreach (var e in Child(w, ElementsType)!.OrderedChilds.ToList())
                if ((mask == null || mask.IsMatch(e.DisplayName ?? "")) && !Kept(e)) Remove(e, ref elements, ref skipped);
            // Links left without a source or target after a partial clear.
            if (folder != null && !folder.IsInvalid && (mask != null || keep.Count > 0 || !parts.Contains("Связи")))
                foreach (var c in folder.OrderedChilds.ToList())
                    if (!c.FollowLink("Scheme.InLink", false).Any() || !c.FollowLink("Scheme.OutLink", true).Any()) Remove(c, ref links, ref skipped);
        }
        return new { window = w.Id, elements, links, skipped = skipped > 0 ? skipped : (int?)null };
    }

    // ---------- action: event of an element → action (open a window, impulse to a variable, set a parameter) ----------
    static readonly Lazy<(Type service, Type types)> ViewReflection = new(() =>
    {
        var asm = typeof(MasterSCADA.View.Services.CreateViewLinkService).Assembly;
        Type?[] all;
        try { all = asm.GetTypes(); } catch (ReflectionTypeLoadException e) { all = e.Types; }
        var service = all.FirstOrDefault(t => t?.Name == "ViewService") ?? throw new McpError("В MasterSCADA.View не найден ViewService.");
        var types = typeof(ItemInstance).Assembly.GetType("MasterSCADA.View.Model.Common.ViewTypes")
            ?? AppDomain.CurrentDomain.GetAssemblies().Select(x => x.GetType("MasterSCADA.View.Model.Common.ViewTypes")).FirstOrDefault(t => t != null)
            ?? throw new McpError("Не найден MasterSCADA.View.Model.Common.ViewTypes.");
        return (service, types);
    });

    static readonly Dictionary<string, (string type, string? param)> ActionKinds = new()
    {
        ["open"] = ("OpenWindowAction", "Окно"),
        ["impulse"] = ("ImpulseAction", "Приемник"),
        ["set"] = ("SetParameterAction", "Приемник"), // «Установить параметр»: Источник → Приемник, Операция
        ["close"] = ("CloseWindowAction", null),
    };

    // An action's parameter is tied to its target directly or, as the editor does it, through a View.Connection in the window's «Связи».
    static bool Reaches(ItemInstance parameter, ItemInstance target) => parameter.LinksExceptOwn.Select(l => l.GetOtherItem(parameter)).Any(o =>
        o == target || o?.ItemType.TypeName == "MasterSCADA.View.Connection" && o.LinksExceptOwn.Any(l => l.GetOtherItem(o) == target));

    object EventAction(JsonElement a, List<long> refs, out long id)
    {
        var element = Item(a, "id", refs);
        string ev = Str(a, "event") ?? "Click";
        string kind = Str(a, "kind") ?? "open";
        var (typeName, param) = ActionKinds.TryGetValue(kind, out var known) ? known : (kind.EndsWith("Action") ? kind : kind + "Action", null);
        param = Str(a, "param") ?? param;
        var target = Has(a, "target", out var tv) ? Item(tv, refs) : null;
        if (target != null && param == null) throw new McpError($"Для действия {typeName} с target укажите param — имя параметра действия, к которому привязать target.");

        var (service, types) = ViewReflection.Value;
        var actionType = types.GetProperty(typeName, AnyMember)?.GetValue(null) as ItemType
            ?? throw new McpError($"Неизвестное действие '{kind}'. kind: open, impulse, set, close или имя из ViewTypes: " +
                string.Join(", ", types.GetProperties(AnyMember).Where(p => p.Name.EndsWith("Action")).Select(p => p.Name)) + ".");
        var instance = element.GetService(service) ?? throw new McpError($"У '{element.FullName}' нет ViewService (это элемент окна?).");
        var getEvent = service.GetMethod("GetEvent", AnyMember)!;
        var eventNode = getEvent.Invoke(instance, new object[] { element, ev }) as ItemInstance;
        string? eventAdded = null;
        if (eventNode == null && AddWindowEvent(element, ev) is { } added)
        {
            // An element made from one's own library window: its window has no such event until it is declared in its «События».
            eventAdded = added.FullName;
            eventNode = getEvent.Invoke(instance, new object[] { element, ev }) as ItemInstance;
        }
        if (eventNode == null)
            throw new McpError($"У '{element.FullName}' нет события '{ev}'. События элемента — из «События» его окна в библиотеке; " +
                "у стандартных элементов есть Click, DoubleClick, MouseDown, MouseUp. Обход: прозрачный «Текст» поверх с действием.");
        // The same action already on this event (a regenerated window): reuse it instead of adding a second one.
        var same = Subtree(eventNode).Skip(1).FirstOrDefault(x => x.ItemType == actionType && (target == null ||
            Subtree(x).Any(k => string.Equals(k.DisplayName, param, StringComparison.OrdinalIgnoreCase) && Reaches(k, target))));
        var action = same ?? service.GetMethod("AddEventAction", AnyMember)!.Invoke(null, new object?[] { actionType, eventNode, target, param ?? "" }) as ItemInstance
            ?? throw new McpError($"Редактор не создал действие {typeName}.");
        id = action.Id;

        var kids = Subtree(action).Skip(1).ToList();
        ItemInstance? Kid(string name) => kids.FirstOrDefault(k => string.Equals(k.DisplayName, name, StringComparison.OrdinalIgnoreCase));
        if (target != null && param != null)
        {
            // A wrong parameter name used to pass silently with nothing bound.
            var bound = Kid(param) ?? throw new McpError($"У действия {typeName} нет параметра '{param}'. Параметры: {string.Join(", ", kids.Select(k => k.DisplayName))}.");
            if (!bound.LinksExceptOwn.Any())
                throw new McpError($"Действие {typeName} создано, но параметр '{param}' не связан с '{target.FullName}'.");
        }

        var set = new Dictionary<string, object?>();
        // An impulse without a duration does nothing visible; the editor UI also asks for it.
        if (kind == "impulse" && Kid("Длительность") is { } duration &&
            !(Has(a, "props", out var pp) && pp.EnumerateObject().Any(p => string.Equals(p.Name, "Длительность", StringComparison.OrdinalIgnoreCase))))
            set["Длительность"] = SetInitial(duration, JsonDocument.Parse("\"1s\"").RootElement);
        if (Has(a, "props", out var props))
            foreach (var p in props.EnumerateObject())
            {
                if ((Kid(p.Name) ?? (ActionAliases.TryGetValue(p.Name, out var alias) ? Kid(alias) : null)) is { } k) { set[k.DisplayName ?? p.Name] = SetInitial(k, p.Value); continue; }
                using var one = JsonDocument.Parse(new JsonObjectWriter(p).Json);
                foreach (var kv in SetProps(action, one.RootElement, default)) set[kv.Key] = kv.Value;
            }
        return new { id = action.Id, element = element.Id, @event = ev, action = typeName, target = target?.Id, set = set.Count > 0 ? set : null, existed = same != null ? true : (bool?)null,
            warning = eventAdded != null ? $"в окно библиотеки добавлено событие: {eventAdded}" : null };
    }

    // Declare a mouse event (SubTypeName Click, …) in the library window an element is made from, copied from a standard
    // element's event. The editor then gives every usage of that window the event (ViewService.GetEvent → GetInstEvents).
    ItemInstance? AddWindowEvent(ItemInstance element, string ev)
    {
        var window = element.FollowFirstLink(InSAT.Framework.Core.Common.CommonLinks.Reference, true);
        var events = window?.Childs.FirstOrDefault(c => c.ItemType.TypeName == "MasterSCADA.View.Events");
        if (events == null) return null;
        static string? Sub(ItemInstance i) => i.ItemType.GetPropertyType("SubTypeName", false) is { } t ? i.GetPropertyValue(t)?.ToString() : null;
        if (events.Childs.Any(c => Sub(c) == ev)) return null;
        var template = StandardEvents().FirstOrDefault(e => Sub(e) == ev);
        if (template == null) return null;
        var copy = events.ManagementService.InsertCopy(template, true);
        if (copy == null) return null;
        // Only the declaration: no actions the template may carry.
        int d = 0, s = 0;
        foreach (var k in copy.Childs.Where(c => c.RefName != "Parameters").ToList()) Remove(k, ref d, ref s);
        return copy;
    }

    IEnumerable<ItemInstance> StandardEvents()
    {
        ItemInstance? text = null;
        try { text = ByPath("Библиотеки.HMI.Окна.Диалог.Текст"); } catch (McpError) { }
        var events = text?.Childs.FirstOrDefault(c => c.ItemType.TypeName == "MasterSCADA.View.Events");
        return events?.OrderedChilds ?? Enumerable.Empty<ItemInstance>();
    }

    // Natural names for action parameters: kind=set writes «Источник» into «Приемник».
    static readonly Dictionary<string, string> ActionAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Значение"] = "Источник", ["Value"] = "Источник", ["Source"] = "Источник", ["Target"] = "Приемник", ["Приёмник"] = "Приемник",
    };

    // {"name": value} for one property, so SetProps can be reused per key.
    readonly struct JsonObjectWriter
    {
        public readonly string Json;
        public JsonObjectWriter(JsonProperty p) => Json = "{" + JsonSerializer.Serialize(p.Name) + ":" + p.Value.GetRawText() + "}";
    }

    static object? SetInitial(ItemInstance i, JsonElement v)
    {
        var t = i.ItemType.GetPropertyType(InitialValue, false) ?? throw new McpError($"У '{i.FullName}' нет начального значения.");
        i.SetProperty(t, Convert(v, t.ValueType, TypeDescriptor.GetConverter(t.ValueType)));
        return Wire(i.GetPropertyValue(t));
    }

    // ---------- style: the same props for every element of a window matching a mask ----------
    object Style(JsonElement a, List<long> refs, out long id)
    {
        var w = WindowOf(Item(a, "id", refs));
        id = w.Id;
        if (!Has(a, "props", out var props) || props.ValueKind != JsonValueKind.Object) throw new McpError("Для style нужен объект props.");
        Regex? name = null; string? type = null, of = null;
        if (Has(a, "match", out var m))
        {
            if (m.ValueKind == JsonValueKind.String) name = Glob(m.GetString()!);
            else { name = Str(m, "name") is { } n ? Glob(n) : null; type = Str(m, "type"); of = Str(m, "of"); }
        }
        bool deep = Bool(a, "deep", true), strict = Bool(a, "strict");
        var scheme = Child(w, ElementsType)!;
        IEnumerable<ItemInstance> elements = deep
            ? Subtree(scheme).Where(i => i.Parent?.ItemType.TypeName is ElementsType or "GroupItem")
            : scheme.OrderedChilds;
        int matched = 0, changed = 0;
        var missing = new HashSet<string>();
        foreach (var e in elements.ToList())
        {
            if (name != null && !name.IsMatch(e.DisplayName ?? "")) continue;
            if (type != null && !string.Equals(Short(e.ItemType.TypeName).Replace("View.", ""), type.Replace("MasterSCADA.", "").Replace("View.", ""), StringComparison.OrdinalIgnoreCase)) continue;
            if (of != null && !(e.FollowFirstLink(InSAT.Framework.Core.Common.CommonLinks.Reference, true)?.FullName ?? "").Contains(of, StringComparison.OrdinalIgnoreCase)) continue;
            matched++;
            var miss = new List<string>();
            if (SetProps(e, props, default, lenient: !strict, miss).Count > 0) changed++;
            missing.UnionWith(miss);
        }
        if (matched == 0) throw new McpError("style: ни один элемент не подошёл под match.");
        return new { window = w.Id, matched, changed, missing = missing.Count > 0 ? missing.ToArray() : null };
    }

    // ---------- export: subtree to a TSV/JSON file, nothing in the response but counts ----------
    object Export(JsonElement a)
    {
        var root = Item(a, "root");
        string file = Str(a, "file") ?? throw new McpError("Не задан file.");
        int depth = Int(a, "depth", 50, 0, 200);
        var skip = Strs(a, "skip").ToHashSet();
        var stop = Strs(a, "stop").ToHashSet(StringComparer.OrdinalIgnoreCase);
        var types = Strs(a, "types").ToHashSet(StringComparer.OrdinalIgnoreCase);
        var props = Strs(a, "props");
        bool relative = Bool(a, "relative"), json = file.EndsWith(".json", StringComparison.OrdinalIgnoreCase);
        bool Is(ItemInstance i, HashSet<string> set) => TypeIn(i, set);

        var rows = new List<(ItemInstance item, int depth)>();
        void Walk(ItemInstance i, int d)
        {
            if (types.Count == 0 || Is(i, types)) rows.Add((i, d));
            if (d >= depth || (d > 0 && Is(i, stop))) return;
            foreach (var c in i.OrderedChilds) if (!skip.Contains(c.DisplayName ?? "")) Walk(c, d + 1);
        }
        string mode = Str(a, "mode") ?? (file.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase) ? "jsonl" : "rows");
        if (mode == "st") return ExportSt(root, file, Bool(a, "dedupe", true));
        Walk(root, 0);
        string PathFor(ItemInstance i) => relative ? Rel(i, root) : PathOf(i);

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
        if (mode == "jsonl")
        {
            // One line per item: {id, path, type, p: stored (raw) properties, l: ["Тип|Forward|id|путь", …]} — the format
            // offline analysis and editor_audit read; nothing but counts goes back into the response.
            bool withLinks = !Has(a, "links", out var lv) || lv.ValueKind != JsonValueKind.False;
            long linkCount = 0;
            using (var w = new StreamWriter(file, false, new UTF8Encoding(false)))
                foreach (var (item, _) in rows)
                {
                    var p = new SortedDictionary<string, object?>(StringComparer.Ordinal);
                    foreach (var pr in item.GetProperties())
                    {
                        try { p[pr.PropertyType.TypeName] = Wire(pr.Value); } catch { }
                    }
                    if (props.Count > 0) foreach (var kv in Values(item, props)) p["@" + kv.Key] = kv.Value;
                    List<string>? l = null;
                    if (withLinks)
                    {
                        l = new List<string>();
                        foreach (var link in item.LinksExceptOwn)
                        {
                            var o = link.GetOtherItem(item);
                            if (o == null) continue;
                            bool forward = Oriented(link, item).Source == item;
                            l.Add($"{link.LinkType.TypeName}|{(forward ? "Forward" : "Backward")}|{o.Id}|{PathOf(o)}");
                        }
                        linkCount += l.Count;
                    }
                    w.Write(JsonSerializer.Serialize(new { id = item.Id, path = PathFor(item), type = item.ItemType.TypeName, p, l }, EditorAddin.Json));
                    w.Write('\n');
                }
            return new { file = Path.GetFullPath(file), rows = rows.Count, links = withLinks ? linkCount : (long?)null, root = PathOf(root), bytes = new FileInfo(file).Length };
        }
        if (json)
        {
            var list = rows.Select(r => new
            {
                id = r.item.Id, path = PathFor(r.item), type = Short(r.item.ItemType.TypeName),
                v = props.Count > 0 ? Values(r.item, props) : null,
            });
            File.WriteAllText(file, JsonSerializer.Serialize(list, EditorAddin.Json), new UTF8Encoding(false));
        }
        else
        {
            var sb = new StringBuilder();
            sb.Append("id\tpath\ttype");
            foreach (var p in props) sb.Append('\t').Append(p);
            sb.Append('\n');
            foreach (var (item, _) in rows)
            {
                sb.Append(item.Id).Append('\t').Append(Tsv(PathFor(item))).Append('\t').Append(Short(item.ItemType.TypeName));
                if (props.Count > 0)
                    foreach (var v in Values(item, props).Values) sb.Append('\t').Append(Tsv(System.Convert.ToString(v, CultureInfo.InvariantCulture) ?? ""));
                sb.Append('\n');
            }
            File.WriteAllText(file, sb.ToString(), new UTF8Encoding(false));
        }
        return new { file = Path.GetFullPath(file), rows = rows.Count, root = PathOf(root) };
    }

    // ---------- all ST of a subtree in one text file, identical texts once (with every path that uses them) ----------
    object ExportSt(ItemInstance root, string file, bool dedupe)
    {
        var algorithms = Subtree(root).Where(x => x.ItemType.TypeName == "MasterSCADA.Program.POUAlgoritm.ST").ToList();
        var blocks = new List<(string text, List<string> paths)>();
        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        int empty = 0;
        foreach (var alg in algorithms)
        {
            var text = (Own(alg, "Designer.Font.Text") as string ?? "").Replace("\r\n", "\n").TrimEnd();
            if (text.Length == 0) { empty++; continue; }
            // The program/FB is the algorithm's parent; its full path names the block.
            var owner = alg.Parent ?? alg;
            string head = $"{PathOf(owner)} ({owner.Id}, {Short(owner.ItemType.TypeName)})";
            if (dedupe && index.TryGetValue(text, out var k)) { blocks[k].paths.Add(head); continue; }
            index[text] = blocks.Count;
            blocks.Add((text, new List<string> { head }));
        }
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
        var sb = new StringBuilder();
        int lines = 0;
        foreach (var (text, paths) in blocks)
        {
            sb.Append("// ===== ").Append(paths[0]).Append('\n');
            if (paths.Count > 1) foreach (var p in paths.Skip(1)) sb.Append("// ===== = ").Append(p).Append('\n');
            sb.Append(text).Append("\n\n");
            lines += text.Count(c => c == '\n') + 1;
        }
        File.WriteAllText(file, sb.ToString(), new UTF8Encoding(false));
        return new { file = Path.GetFullPath(file), programs = algorithms.Count, empty, blocks = blocks.Count, lines,
            duplicateGroups = blocks.Count(b => b.paths.Count > 1), duplicates = blocks.Sum(b => b.paths.Count - 1) };
    }

    static string Tsv(string s) => s.Replace("\t", " ").Replace("\r", " ").Replace("\n", " ");

    // ---------- preview: element rectangles of a window as PNG (layout check, not the runtime look) ----------
    object Preview(JsonElement a)
    {
        var w = WindowOf(Item(a, "id"));
        string file = Str(a, "file") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MasterSCADA-MCP", "previews", $"{w.Id}-{Sanitize(w.DisplayName ?? "")}.png");
        double scale = Has(a, "scale", out var sv) && sv.TryGetDouble(out var s0) ? Math.Clamp(s0, 0.1, 4) : 1;
        bool labels = Bool(a, "labels", true);
        int maxDepth = Int(a, "depth", 3, 0, 10);

        var boxes = new List<(System.Windows.Rect r, string name, Media.Brush? fill, int depth, ItemInstance scheme)>();
        void Walk(ItemInstance scheme, double ox, double oy, int depth)
        {
            foreach (var e in scheme.OrderedChilds)
            {
                double x = Num(Effective(e, "Designer.Layout.X")) + ox, y = Num(Effective(e, "Designer.Layout.Y")) + oy;
                double width = Num(Effective(e, "Designer.Layout.Width")), height = Num(Effective(e, "Designer.Layout.Height"));
                boxes.Add((new System.Windows.Rect(x, y, Math.Max(width, 1), Math.Max(height, 1)), e.DisplayName ?? "", FillOf(e), depth, scheme));
                var inner = e.ItemType.TypeName == "GroupItem" ? e : Child(e, ElementsType);
                if (inner != null && depth < maxDepth) Walk(inner, x, y, depth + 1);
            }
        }
        Walk(Child(w, ElementsType)!, 0, 0, 0);

        var (pw, ph) = WindowSize(w);
        double W = Math.Max(pw, boxes.Count == 0 ? 100 : boxes.Max(b => b.r.Right)), H = Math.Max(ph, boxes.Count == 0 ? 100 : boxes.Max(b => b.r.Bottom));
        int px = (int)Math.Ceiling(W * scale), py = (int)Math.Ceiling(H * scale);
        if ((long)px * py > 64_000_000) throw new McpError($"Слишком большой рисунок {px}×{py}. Уменьшите scale.");

        var visual = new Media.DrawingVisual();
        var typeface = new Media.Typeface("Segoe UI");
        var palette = new[] { Media.Brushes.SteelBlue, Media.Brushes.DarkOrange, Media.Brushes.SeaGreen, Media.Brushes.Purple };
        using (var dc = visual.RenderOpen())
        {
            dc.PushTransform(new Media.ScaleTransform(scale, scale));
            dc.DrawRectangle(Media.Brushes.White, new Media.Pen(Media.Brushes.Black, 1 / scale), new System.Windows.Rect(0, 0, pw > 0 ? pw : W, ph > 0 ? ph : H));
            foreach (var b in boxes)
            {
                var pen = new Media.Pen(palette[b.depth % palette.Length], Math.Max(0.5, 1 / scale));
                dc.DrawRectangle(b.fill, pen, b.r);
                if (!labels || b.name.Length == 0 || b.r.Width < 8 || b.r.Height < 6) continue;
                var text = new Media.FormattedText(b.name, CultureInfo.CurrentCulture, System.Windows.FlowDirection.LeftToRight, typeface,
                    Math.Clamp(b.r.Height * 0.6, 6, 11), Media.Brushes.Black, 1.0);
                dc.PushClip(new Media.RectangleGeometry(b.r));
                dc.DrawText(text, new System.Windows.Point(b.r.X + 1, b.r.Y));
                dc.Pop();
            }
            dc.Pop();
        }
        var bitmap = new Imaging.RenderTargetBitmap(px, py, 96, 96, Media.PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new Imaging.PngBitmapEncoder();
        encoder.Frames.Add(Imaging.BitmapFrame.Create(bitmap));
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
        using (var stream = File.Create(file)) encoder.Save(stream);

        // Overlaps between siblings and elements sticking out of the window: the usual layout mistakes, without looking at the picture.
        var overlaps = new List<string>();
        int overlapCount = 0, nested = 0;
        foreach (var g in boxes.GroupBy(b => b.scheme))
        {
            var list = g.ToList();
            for (int i = 0; i < list.Count; i++)
                for (int j = i + 1; j < list.Count; j++)
                {
                    var r = System.Windows.Rect.Intersect(list[i].r, list[j].r);
                    if (r.IsEmpty || r.Width < 1 || r.Height < 1) continue;
                    // An element lying entirely on another (text on its card, icon on a button) is a layout choice, not a clash.
                    if (list[i].r.Contains(list[j].r) || list[j].r.Contains(list[i].r)) { nested++; continue; }
                    overlapCount++;
                    if (overlaps.Count < 15) overlaps.Add(list[i].name + " × " + list[j].name);
                }
        }
        var outside = pw > 0 && ph > 0 ? boxes.Where(b => b.depth == 0 && (b.r.Right > pw + 0.5 || b.r.Bottom > ph + 0.5 || b.r.X < 0 || b.r.Y < 0)).Select(b => b.name).ToArray() : Array.Empty<string>();
        return new
        {
            file = Path.GetFullPath(file), width = px, height = py, window = new { w = pw, h = ph }, elements = boxes.Count,
            overlaps = overlapCount > 0 ? overlapCount : (int?)null, nested = nested > 0 ? nested : (int?)null, overlapSample = overlaps.Count > 0 ? overlaps : null,
            outside = outside.Length > 0 ? outside.Take(15).ToArray() : null, outsideCount = outside.Length > 0 ? outside.Length : (int?)null,
            note = "Схема раскладки: прямоугольники элементов с именами, не отрисовка исполнительной системы.",
        };
    }

    // ---------- polygon contour in window coordinates (props "WindowGeometry" / "Геометрия в окне") ----------
    // How the runtime HMI draws «Полигон» (Config/HMI/main.bundle.js): the path "d" = View.Geometry inside an <svg> of the
    // element's box without a viewBox, so points are pixels from the element's top-left corner and are NOT stretched to
    // Width/Height; the element is then transformed with transform-origin: center, "scale(sx, sy) rotate(angle)".
    // Window point = c + S·R·(p − c) + (X, Y), c = (W/2, H/2), plus X/Y of enclosing panels (their own transforms ignored).
    static readonly HashSet<string> WindowGeometryNames = new(StringComparer.OrdinalIgnoreCase) { "WindowGeometry", "Геометрия в окне" };

    static string? WindowGeometry(ItemInstance i)
    {
        var v = Values(i, new List<string> { "View.Geometry", "Designer.Layout.X", "Designer.Layout.Y", "Designer.Layout.Width",
            "Designer.Layout.Height", "Designer.Transform.Angle", "Масштаб X", "Масштаб Y" });
        if (v["View.Geometry"] is not string g || string.IsNullOrWhiteSpace(g)) return null;
        double x = Num(v["Designer.Layout.X"]), y = Num(v["Designer.Layout.Y"]), w = Num(v["Designer.Layout.Width"]), h = Num(v["Designer.Layout.Height"]);
        double angle = Num(v["Designer.Transform.Angle"]) * Math.PI / 180;
        double sx = v["Масштаб X"] == null ? 1 : Num(v["Масштаб X"]), sy = v["Масштаб Y"] == null ? 1 : Num(v["Масштаб Y"]);
        if (sx == 0) sx = 1; if (sy == 0) sy = 1;
        // offsets of the panels the element sits in
        for (var p = i.Parent?.Parent; p != null && p.ItemType.TypeName == PanelType; p = p.Parent?.Parent)
        {
            var pv = Values(p, new List<string> { "Designer.Layout.X", "Designer.Layout.Y" });
            x += Num(pv["Designer.Layout.X"]); y += Num(pv["Designer.Layout.Y"]);
        }
        System.Windows.Media.PathGeometry path;
        try { path = System.Windows.Media.PathGeometry.CreateFromGeometry(System.Windows.Media.Geometry.Parse(g)).GetFlattenedPathGeometry(0.25, System.Windows.Media.ToleranceType.Absolute); }
        catch (Exception e) { return "<Геометрия не разбирается: " + e.Message + ">"; }
        double cx = w / 2, cy = h / 2, cos = Math.Cos(angle), sin = Math.Sin(angle);
        string P(System.Windows.Point q)
        {
            double dx = q.X - cx, dy = q.Y - cy;
            double rx = dx * cos - dy * sin, ry = dx * sin + dy * cos;
            return F(x + cx + sx * rx) + "," + F(y + cy + sy * ry);
        }
        static string F(double d) => Math.Round(d, 1).ToString("0.#", CultureInfo.InvariantCulture);
        var sb = new StringBuilder();
        foreach (var fig in path.Figures)
        {
            sb.Append(sb.Length > 0 ? " M" : "M").Append(P(fig.StartPoint));
            foreach (var seg in fig.Segments)
            {
                var pts = seg switch
                {
                    System.Windows.Media.LineSegment l => new[] { l.Point },
                    System.Windows.Media.PolyLineSegment pl => pl.Points.ToArray(),
                    _ => Array.Empty<System.Windows.Point>(),
                };
                foreach (var q in pts) sb.Append(" L").Append(P(q));
            }
            if (fig.IsClosed) sb.Append(" Z");
        }
        return sb.ToString();
    }

    static double Num(object? v) => v switch
    {
        null => 0,
        double d => d, float f => f, int i => i, long l => l, decimal m => (double)m,
        _ => double.TryParse(System.Convert.ToString(v, CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : 0,
    };

    static (double w, double h) WindowSize(ItemInstance w)
    {
        double width = Num(Effective(w, "Designer.Layout.Width")), height = Num(Effective(w, "Designer.Layout.Height"));
        var parameters = w.Childs.FirstOrDefault(c => c.ItemType.TypeName.EndsWith("Parameters"));
        if (parameters != null)
            foreach (var p in parameters.OrderedChilds)
            {
                if (width <= 0 && p.DisplayName == "Ширина") width = Num(Effective(p, InitialValue));
                if (height <= 0 && p.DisplayName == "Высота") height = Num(Effective(p, InitialValue));
            }
        return (width, height);
    }

    static Media.Brush? FillOf(ItemInstance e)
    {
        foreach (var p in e.GetProperties())
        {
            var n = p.PropertyType.TypeName;
            if (p.Value is not string s || !(n.EndsWith("Fill") || n.EndsWith("Background") || n.EndsWith("BackColor"))) continue;
            try
            {
                if (new Media.BrushConverter().ConvertFromInvariantString(s) is Media.Brush b)
                {
                    b = b.Clone();
                    b.Opacity = 0.45;
                    b.Freeze();
                    return b;
                }
            }
            catch { }
        }
        return null;
    }
}
