using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Threading;
using InSAT.Framework.Core.Common;
using InSAT.Framework.Core.DataModel.Instances;
using InSAT.Framework.Core.DataModel.Types;
using InSAT.Framework.Core.Services.Item.LinksManagement;

namespace MasterScadaMcp;

// All methods run on the editor UI thread (see EditorAddin.Dispatch).
public sealed partial class Ops
{
    const string ElementsType = "MasterSCADA.View.Elements";
    const string PanelType = "MasterSCADA.View.ViewPanelUsage";
    const string InitialValue = "MasterSCADA.Var.InitialValue";
    static readonly HashSet<string> Noise = new()
    {
        "SiblingIndex", "DefId", "DisplayName", "RefName", "Designer.Layout.IsArranged", "MasterSCADA.Program.FbdExecuteOrder",
        "Designer.Layout.X", "Designer.Layout.Y", "Designer.Layout.Width", "Designer.Layout.Height",
    };

    readonly ProjectInstance P;
    string? backup;
    bool batchDry; // the edit batch being run is a dryRun (rolled back at the end)
    bool preloadQueued;
    public string? BackupFile => backup;
    public Ops(ProjectInstance project) { P = project; }

    // Full path built from cached display names; equals ItemInstance.FullName but ~10x cheaper. Valid for one request.
    readonly Dictionary<ItemInstance, string> paths = new();
    string PathOf(ItemInstance i)
    {
        if (paths.TryGetValue(i, out var s)) return s;
        var parent = i.Parent;
        s = parent == null || parent == P.RootItem ? i.DisplayName ?? "" : PathOf(parent) + "." + i.DisplayName;
        paths[i] = s;
        return s;
    }
    // Relative to a root path prefix (find/text with root): the prefix is reported once instead of on every row.
    string RelTo(ItemInstance i, ItemInstance? root)
    {
        var p = PathOf(i);
        if (root == null) return p;
        var prefix = PathOf(root) + ".";
        return p.StartsWith(prefix, StringComparison.Ordinal) ? p[prefix.Length..] : p;
    }

    // Type names in responses are shown without the common "MasterSCADA." prefix (inputs accept both forms).
    // A types filter entry matches the full name, the name without "MasterSCADA." (as responses show it), the last
    // segment ("ViewUsage") or the type's caption.
    // ---------- attribute scale: HasScale → «Шкала <name>» of a library (Стандартная.Шкалы.Шкала DI, …) ----------
    void LinkScale(ItemInstance attribute, string name)
    {
        var scales = AllItems().Where(i => i.Parent?.DisplayName == "Шкалы" && InLib(i)).ToList();
        var scale = scales.FirstOrDefault(i => string.Equals(i.DisplayName, name, StringComparison.OrdinalIgnoreCase))
            ?? scales.FirstOrDefault(i => string.Equals(i.DisplayName, "Шкала " + name, StringComparison.OrdinalIgnoreCase))
            ?? throw new McpError($"Нет шкалы '{name}'. Есть: {string.Join(", ", scales.Select(x => x.DisplayName).Distinct().Take(30))}.");
        var hasScale = ResolveLinkType("HasScale");
        foreach (var old in attribute.FollowLink(hasScale.TypeName, true).ToList()) P.DeleteLink(hasScale, attribute, old, false);
        P.AddLink(hasScale, attribute, scale, false, true);
    }

    // ---------- st autoLocals: "<ФБ>_<n>" used in the code → a local FB instance (POUTypeDeclaration → Reference ФБ) ----------
    object? AutoLocals(ItemInstance algorithm, string text)
    {
        ItemInstance? locals = null;
        for (var x = algorithm.Parent; x != null && locals == null; x = x.Parent)
            locals = x.OrderedChilds.FirstOrDefault(c => c.ItemType.TypeName == "MasterSCADA.Program.POUDeclarationNode" && c.DisplayName == "Локальные");
        if (locals == null) throw new McpError($"У программы '{algorithm.Parent?.FullName}' нет узла «Локальные».");
        var code = Regex.Replace(text, @"\(\*.*?\*\)|//[^\r\n]*|'[^'\r\n]*'|""[^""\r\n]*""", " ", RegexOptions.Singleline);
        var names = Regex.Matches(code, @"\b([A-Za-z_][A-Za-z0-9_]*?)_(\d+)\b").Select(m => (full: m.Value, fb: m.Groups[1].Value))
            .DistinctBy(x => x.full.ToUpperInvariant()).ToList();
        if (names.Count == 0) return null;
        var existing = locals.OrderedChilds.Select(c => c.DisplayName ?? "").ToHashSet(StringComparer.OrdinalIgnoreCase);
        // Library FBs (FunctionBlockST/FBD…) and the standard ones (MasterSCADA.Program.FB.TON, .R_TRIG…).
        var blocks = AllItems().Where(i => (i.ItemType.TypeName.StartsWith("MasterSCADA.Program.FunctionBlock", StringComparison.Ordinal)
                && i.ItemType.TypeName != "MasterSCADA.Program.FunctionBlocks") || i.ItemType.TypeName.StartsWith("MasterSCADA.Program.FB.", StringComparison.Ordinal))
            .GroupBy(i => i.DisplayName ?? "", StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.OrderBy(i => InLib(i) ? 0 : 1).First(), StringComparer.OrdinalIgnoreCase);
        var declType = ResolveItemType("Program.POUTypeDeclaration");
        var reference = ResolveLinkType("Reference");
        var made = new List<string>(); var unknown = new List<string>();
        foreach (var (full, fb) in names)
        {
            if (existing.Contains(full)) continue;
            if (!blocks.TryGetValue(fb, out var block)) { unknown.Add(full); continue; }
            var decl = locals.ManagementService.InsertChild(declType, full)
                ?? throw new McpError($"Не удалось создать локальный '{full}' в '{locals.FullName}'.");
            P.AddLink(reference, decl, block, false, true);
            made.Add($"{full} → {block.FullName}");
        }
        return made.Count == 0 && unknown.Count == 0 ? null : new { created = made.Count > 0 ? made : null, notFb = unknown.Count > 0 ? unknown.Take(20) : null };
    }

    // A name already taken by a sibling would make paths ambiguous (see DescendOne).
    static string Unique(ItemInstance? parent, string name, ItemInstance self)
    {
        if (parent?.OrderedChilds.FirstOrDefault(c => c != self && c.DisplayName == name) is { } other)
            throw new McpError($"В '{parent.FullName}' уже есть '{name}' (id {other.Id}). Дайте другое имя, удалите тот элемент или используйте upsert (для place).");
        return name;
    }

    internal static bool TypeIn(ItemInstance i, HashSet<string> set)
    {
        string full = i.ItemType.TypeName;
        return set.Contains(full) || set.Contains(Short(full)) || set.Contains(full[(full.LastIndexOf('.') + 1)..])
            || set.Contains(i.ItemType.DisplayName ?? "");
    }

    internal static string Short(string type) => type.StartsWith("MasterSCADA.", StringComparison.Ordinal) ? type[12..] : type;

    static ItemType ResolveItemType(string name)
    {
        ItemType? t = null;
        try { t = TypesManager.Instance.GetItemType(name); } catch { }
        if (t == null && !name.StartsWith("MasterSCADA.", StringComparison.Ordinal))
            try { t = TypesManager.Instance.GetItemType("MasterSCADA." + name); } catch { }
        return t ?? throw new McpError($"Неизвестный тип элемента '{name}'.{TypeHint(name, TypesManager.Instance.ItemTypes.Cast<TypeBase>())} Список: editor_types.");
    }

    public object Execute(string method, JsonElement a, object? prepared)
    {
        paths.Clear();
        try { return ExecuteCore(method, a, prepared); }
        finally { paths.Clear(); }
    }

    object ExecuteCore(string method, JsonElement a, object? prepared) => method switch
    {
        "find" => Find(a),
        "tree" => Tree(a),
        "get" => Get(a),
        "window" => Window(a),
        "links" => Links(a),
        "compare" => Compare(a),
        "edit" => Edit(a),
        "text" => Text(a),
        "types" => Types(a),
        "open" => Open(a),
        "save" => Save(),
        "undo" => Undo(a, redo: false),
        "redo" => Undo(a, redo: true),
        "check" => Check(a),
        "compile" => CompileProject(a),
        "backup" => new { file = Backup(force: true) },
        "export" => Export(a),
        "preview" => Preview(a),
        "script" => RunScript(a, (Script)prepared!),
        _ => throw new McpError("Неизвестная команда " + method),
    };

    // ---------- argument helpers ----------
    static bool Has(JsonElement a, string k, out JsonElement v)
    {
        v = default;
        return a.ValueKind == JsonValueKind.Object && a.TryGetProperty(k, out v) && v.ValueKind != JsonValueKind.Null;
    }
    static string? Str(JsonElement a, string k) => Has(a, k, out var v) ? (v.ValueKind == JsonValueKind.String ? v.GetString() : v.GetRawText()) : null;
    static int Int(JsonElement a, string k, int def, int min, int max) => Has(a, k, out var v) && v.TryGetInt32(out var n) ? Math.Clamp(n, min, max) : def;
    static bool Bool(JsonElement a, string k, bool def = false) => Has(a, k, out var v) ? v.ValueKind == JsonValueKind.True : def;
    static List<string> Strs(JsonElement a, string k)
    {
        if (!Has(a, k, out var v)) return new();
        return v.ValueKind == JsonValueKind.Array ? v.EnumerateArray().Select(x => x.GetString() ?? "").ToList() : new() { v.GetString() ?? "" };
    }

    // An item reference is an id, a full path ("Объекты.PV.Ресурсы.Окна.PV1") or "$n" — the item created by op n of the same batch.
    ItemInstance Item(JsonElement v, List<long>? refs = null)
    {
        if (v.ValueKind == JsonValueKind.Number) return ById(v.GetInt64());
        var s = v.GetString()?.Trim() ?? throw new McpError("Пустая ссылка на элемент.");
        // "<ссылка>#<параметр>": a parameter of the item as the property grid shows it, created when absent
        // ("Объекты.КНС.Авария#Сообщение при включении" → «Настройки шкалы.Сообщение при включении»).
        int hash = s.LastIndexOf('#');
        if (hash > 0 && hash < s.Length - 1)
            return ParameterItem(editing, Item(JsonDocument.Parse(JsonSerializer.Serialize(s[..hash])).RootElement, refs), s[(hash + 1)..].Trim());
        // "<id окна>/<имя элемента>[/<имя внутри панели>…]" (or "$n/имя"): an element by name, wherever the window lives.
        int slash = s.IndexOf('/');
        if (slash > 0 && (long.TryParse(s[..slash], out _) || (s[0] == '$' && int.TryParse(s[1..slash], out _))))
            return ElementByName(Item(JsonDocument.Parse(JsonSerializer.Serialize(s[..slash])).RootElement, refs), s[(slash + 1)..]);
        if (s.StartsWith("$"))
        {
            // "$n" or "$n.Относительный.Путь" — a child of an item created earlier in the batch (its path may not resolve yet).
            int dot = s.IndexOf('.');
            var head = dot < 0 ? s : s[..dot];
            if (refs == null || !int.TryParse(head[1..], out var n) || n < 0 || n >= refs.Count || refs[n] == 0)
                throw new McpError($"Ссылка {head} не указывает на элемент, созданный ранее в этом пакете.");
            var created = ById(refs[n]);
            if (dot < 0) return created;
            return DescendOne(created, s[(dot + 1)..]) ?? throw new McpError($"В '{created.FullName}' нет '{s[(dot + 1)..]}'.{PathHint(created, s[(dot + 1)..])}");
        }
        if (long.TryParse(s, out var id)) return ById(id);
        // "<id>.Относительный.Путь" ("125585.Параметры"): a descendant of the item with that id. No root is named by digits.
        int d0 = s.IndexOf('.');
        if (d0 > 0 && long.TryParse(s[..d0], out var baseId))
        {
            var from = ById(baseId);
            return DescendOne(from, s[(d0 + 1)..]) ?? throw new McpError($"В '{from.FullName}' нет '{s[(d0 + 1)..]}'.{PathHint(from, s[(d0 + 1)..])}");
        }
        return ByPath(s);
    }
    ItemInstance Item(JsonElement a, string key, List<long>? refs = null) =>
        Has(a, key, out var v) ? Item(v, refs) : throw new McpError($"Не задан параметр {key}.");
    ItemInstance ById(long id) => (id > 0 ? P.ItemById(id, RequestMode.WaitRequest, false) : null) ?? throw new McpError($"Нет элемента с id {id}.");
    // Two children with one name make a path ambiguous: the editor's own lookup silently takes the first one, so
    // unlink/link/set by path could hit different items. Such paths are an error with the candidates' ids.
    static ItemInstance? DescendOne(ItemInstance from, string rel)
    {
        var all = DescendAll(from, rel, 6);
        if (all.Count > 1)
            throw new McpError($"Путь '{from.FullName}.{rel}' неоднозначен — одинаковые имена: {string.Join("; ", all.Select(x => x.Id + " " + Short(x.ItemType.TypeName)))}. Укажите id или переименуйте.");
        return all.FirstOrDefault();
    }

    ItemInstance ByPath(string path)
    {
        ItemInstance? found = DescendOne(P.RootItem, path);
        if (found != null) return found;
        try { found = P.FindItemInstanceByFullPath(path); } catch { }
        // Walking children by name also finds items created earlier in the same transaction.
        found ??= Descend(P.RootItem, path);
        found ??= AllItems().FirstOrDefault(i => i.FullName == path);
        return found ?? throw new McpError($"Не найден элемент по пути '{path}'.{PathHint(P.RootItem, path)}");
    }

    // Batch defaults for place/image: upsert ("update" | "skip") and preserve (props never overwritten on existing elements).
    string? batchUpsert;
    List<string> batchPreserve = new();

    string? UpsertMode(JsonElement a)
    {
        if (Has(a, "upsert", out var u))
            return u.ValueKind switch { JsonValueKind.True => "update", JsonValueKind.False => null, _ => u.GetString() is "skip" ? "skip" : "update" };
        return batchUpsert;
    }

    static readonly Dictionary<string, string[]> LayoutAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["X"] = new[] { "X", "Designer.Layout.X", "Координата X" }, ["Y"] = new[] { "Y", "Designer.Layout.Y", "Координата Y" },
        ["Width"] = new[] { "Width", "Designer.Layout.Width", "Ширина" }, ["Height"] = new[] { "Height", "Designer.Layout.Height", "Высота" },
    };

    // props without the preserved ones (op "preserve" or the batch's), as a new JSON object.
    JsonDocument Preserved(JsonElement props, JsonElement a)
    {
        var keep = Has(a, "preserve", out _) ? Strs(a, "preserve") : batchPreserve;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var k in keep) { names.Add(k); if (LayoutAliases.TryGetValue(k, out var al)) names.UnionWith(al); else foreach (var kv in LayoutAliases) if (kv.Value.Contains(k, StringComparer.OrdinalIgnoreCase)) names.UnionWith(kv.Value); }
        var d = new Dictionary<string, JsonElement>();
        foreach (var p in props.EnumerateObject()) if (!names.Contains(p.Name)) d[p.Name] = p.Value;
        return JsonDocument.Parse(JsonSerializer.Serialize(d, EditorAddin.Json));
    }

    static object Row(ItemInstance i) => new { id = i.Id, name = i.DisplayName, type = Short(i.ItemType.TypeName), path = i.FullName };

    static object? Wire(object? v) => v switch
    {
        null or string or bool or int or long or short or byte or decimal => v,
        double d => double.IsFinite(d) ? d : d.ToString(CultureInfo.InvariantCulture),
        float f => float.IsFinite(f) ? f : f.ToString(CultureInfo.InvariantCulture),
        _ => v.ToString(),
    };

    ItemInstance[] AllItems()
    {
        P.RequestAllItems();
        for (int attempt = 0; ; attempt++)
        {
            try { return P.GetAllItems().Where(i => i.Inited && !i.IsInvalid).ToArray(); }
            catch (InvalidOperationException) when (attempt < 3) { }
        }
    }

    public void PreloadInBackground()
    {
        if (preloadQueued || P.IsAllItemsLoaded) return;
        preloadQueued = true;
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() => { try { P.RequestAllItems(); } catch { } }));
    }

    static bool Under(ItemInstance i, ItemInstance root)
    {
        for (var x = i; x != null; x = x.Parent) if (x == root) return true;
        return false;
    }

    static ItemInstance? Child(ItemInstance i, string type) => i.Childs.FirstOrDefault(c => c.ItemType.TypeName == type);

    static object? Own(ItemInstance i, string property)
    {
        foreach (var p in i.GetProperties()) if (p.PropertyType.TypeName == property) return p.Value;
        return null;
    }

    static object? Effective(ItemInstance i, string property)
    {
        var t = i.ItemType.GetPropertyType(property, false);
        return t == null ? null : i.GetPropertyValue(t);
    }

    void Writable()
    {
        if (P.StoreProjectService.OpenedAsReadOnly || P.StoreProjectService.IsProjectReadOnly)
            throw new McpError("Проект открыт только для чтения.");
        if (Building) throw new McpError("Идёт компиляция проекта: повторите после неё.");
    }

    string Backup(bool force = false)
    {
        if (Building) throw new McpError("Идёт компиляция проекта: повторите после неё.");
        if (!force && backup != null) return backup;
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MasterSCADA-MCP", "backups");
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, $"{DateTime.Now:yyyyMMdd-HHmmss}-{Sanitize(P.Name)}.zip");
        using (var stream = new FileStream(file, FileMode.CreateNew)) P.StoreProjectService.ExportProject(stream);
        return backup = file;
    }
    // backup:false — the user asked for no ZIP copy before writing (the server sets it from MASTERSCADA_MCP_BACKUP=0).
    static bool WantBackup(JsonElement a) => !(Has(a, "backup", out var b) && b.ValueKind == JsonValueKind.False);
    static string Sanitize(string s) => string.Concat(s.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));

    // ---------- find ----------
    object Find(JsonElement a)
    {
        string query = Str(a, "query") ?? "";
        bool exact = Bool(a, "exact");
        bool byPath = Bool(a, "path") || (!exact && query.Contains('.'));
        var root = Has(a, "root", out var r) ? Item(r) : null;
        var types = Strs(a, "types").ToHashSet(StringComparer.OrdinalIgnoreCase);
        string? kind = Str(a, "kind");

        IEnumerable<ItemInstance> source = AllItems();
        switch (kind)
        {
            case null: break;
            case "window":
                source = source.Where(i => i.ItemType.TypeName == ElementsType).Select(i => i.Parent)
                    .Where(w => w != null && w.ItemType.TypeName != PanelType).Distinct()!;
                break;
            case "element":
                source = source.Where(i => i.Parent?.ItemType.TypeName == ElementsType);
                break;
            case "panel": types.Add(PanelType); break;
            case "connection": types.Add("MasterSCADA.View.Connection"); break;
            case "library":
                // Library windows that can be placed into a scheme (editor_edit op "place").
                source = source.Where(i => i.ItemType.TypeName == "MasterSCADA.View.ViewType" && PathOf(i).StartsWith("Библиотеки."));
                break;
            default: throw new McpError("kind: window | element | panel | connection | library");
        }
        bool Match(ItemInstance i)
        {
            if (types.Count > 0 && !TypeIn(i, types)) return false;
            if (query.Length > 0)
            {
                var text = byPath ? PathOf(i) : i.DisplayName ?? "";
                if (exact ? !string.Equals(text, query, StringComparison.OrdinalIgnoreCase) : !text.Contains(query, StringComparison.OrdinalIgnoreCase)) return false;
            }
            return root == null || Under(i, root);
        }
        // The project's own items before libraries, and the exact name before names that merely contain it.
        int NameRank(ItemInstance i) => query.Length == 0 || byPath || exact ? 0
            : string.Equals(i.DisplayName, query, StringComparison.OrdinalIgnoreCase) ? 0 : (i.DisplayName ?? "").StartsWith(query, StringComparison.OrdinalIgnoreCase) ? 1 : 2;
        var found = source.Where(Match).Select(i => (i, path: PathOf(i))).OrderBy(x => RootRank(x.path)).ThenBy(x => NameRank(x.i))
            .ThenBy(x => x.path, StringComparer.Ordinal).Select(x => x.i).ToArray();
        int offset = Int(a, "offset", 0, 0, int.MaxValue), limit = Int(a, "limit", 50, 1, 1000);
        var propNames = Strs(a, "props");
        bool links = Bool(a, "links");
        // Name is the last path segment, so rows carry only id, short type and (root-relative) path.
        // props=[...] adds a value table (v), links=true adds external links (l) — one call instead of a script.
        return new
        {
            total = found.Length, offset, root = root == null ? null : PathOf(root),
            hint = found.Length == 0 ? NothingFound(query, root) : null,
            unknownProps = propNames.Count > 0 ? UnknownProps(found.Skip(offset).Take(limit).ToList(), propNames) : null,
            rows = found.Skip(offset).Take(limit).Select(i => new
            {
                id = i.Id, type = Short(i.ItemType.TypeName), path = RelTo(i, root),
                v = propNames.Count > 0 ? Values(i, propNames) : null,
                l = links ? ItemLinks(i) : null,
            }).ToArray(),
        };
    }

    static int RootRank(string path) => path.StartsWith("Объекты", StringComparison.Ordinal) ? 0 : path.StartsWith("Библиотеки", StringComparison.Ordinal) ? 2 : 1;

    // ---------- tree ----------
    object Tree(JsonElement a)
    {
        var root = Has(a, "id", out var v) ? Item(v) : P.RootItem;
        int depth = Int(a, "depth", 1, 0, 20), limit = Int(a, "limit", 300, 1, 5000), count = 0;
        // Plain text, one line per item: "<indent>id name :Type [children]" — ~4x fewer tokens than nested JSON.
        var sb = new StringBuilder();
        bool cut = false;
        void Node(ItemInstance i, int d)
        {
            count++;
            var kids = i.OrderedChilds.ToList();
            sb.Append(' ', d * 2).Append(i.Id).Append(' ').Append(i.DisplayName).Append(" :").Append(Short(i.ItemType.TypeName));
            if (kids.Count > 0) sb.Append(" [").Append(kids.Count).Append(']');
            sb.Append('\n');
            if (d < depth) foreach (var c in kids) { if (count >= limit) { cut = true; break; } Node(c, d + 1); }
        }
        Node(root, 0);
        return new { path = root.FullName, truncated = cut, __text = sb.ToString() };
    }

    // ---------- get (property grid) ----------
    object Get(JsonElement a)
    {
        var items = new List<ItemInstance>();
        if (Has(a, "ids", out var ids)) foreach (var x in ids.EnumerateArray()) items.Add(Item(x));
        if (Has(a, "id", out var one)) items.Add(Item(one));
        if (items.Count == 0) throw new McpError("Задайте id или ids.");
        if (items.Count > 200) throw new McpError("Не более 200 элементов за вызов.");
        string? filter = Str(a, "filter");
        bool raw = Bool(a, "raw"), full = Bool(a, "full"), links = Bool(a, "links"), children = Bool(a, "children"), names = Bool(a, "names");
        return items.Select(i =>
        {
            object props; string[]? ro = null;
            if (names) props = GridNames(i, filter);
            else if (raw) props = RawProps(i, filter);
            else if (full) props = GridProps(i, filter);
            else (props, ro) = GridCompact(i, filter);
            return new
            {
                id = i.Id, name = i.DisplayName, type = Short(i.ItemType.TypeName), path = i.FullName,
                props, ro, unset = raw ? null : UnsetParams(i, filter), conv = ConversionText(i),
                links = links ? i.LinksExceptOwn.Select(l => { var o = l.GetOtherItem(i); return new { type = Short(l.LinkType.TypeName), dir = l.GetDirection(i).ToString(), id = o.Id, path = o.FullName }; }).ToArray() : null,
                children = children ? i.OrderedChilds.Select(c => new { id = c.Id, name = c.DisplayName, type = Short(c.ItemType.TypeName) }).ToArray() : null,
            };
        }).ToArray();
    }

    // Labels only, {category: "подпись; подпись; …"}: a cheap look at what a trend or a journal has, without values.
    static object GridNames(ItemInstance i, string? filter)
    {
        var (list, _) = Grid(i);
        return list.Where(d => Matches(filter, Clean(d.Name), d.DisplayName, d.Category))
            .GroupBy(d => d.Category ?? "")
            .ToDictionary(g => g.Key, g => string.Join("; ", g.Select(d => d.DisplayName ?? Clean(d.Name)).Distinct()));
    }

    // Compact property grid: {category: {label: value}} plus the list of read-only labels.
    // A label shared by several properties gets its technical name: "Подпись [Tech.Name]" (accepted by set as is).
    static (object, string[]?) GridCompact(ItemInstance i, string? filter)
    {
        var (list, owner) = Grid(i);
        if (list.Length == 0) return (RawProps(i, filter), null);
        var dup = list.GroupBy(d => d.DisplayName ?? "", StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1)
            .Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var cats = new Dictionary<string, Dictionary<string, object?>>();
        var ro = new List<string>();
        foreach (var d in list)
        {
            var name = Clean(d.Name);
            if (!Matches(filter, name, d.DisplayName, d.Category)) continue;
            object? v;
            try { v = d.GetValue(owner(d)); } catch (Exception e) { v = "<ошибка: " + e.GetBaseException().Message + ">"; }
            var key = string.IsNullOrEmpty(d.DisplayName) ? name : dup.Contains(d.DisplayName) ? $"{d.DisplayName} [{name}]" : d.DisplayName;
            var cat = d.Category ?? "";
            if (!cats.TryGetValue(cat, out var group)) cats[cat] = group = new();
            group[key] = Wire(v);
            if (d.IsReadOnly) ro.Add(key);
        }
        return (cats, ro.Count > 0 ? ro.ToArray() : null);
    }

    static bool Matches(string? filter, params string?[] values) =>
        filter == null || values.Any(v => v != null && v.Contains(filter, StringComparison.OrdinalIgnoreCase));

    static object RawProps(ItemInstance i, string? filter)
    {
        var d = new SortedDictionary<string, object?>(StringComparer.Ordinal);
        foreach (var p in i.GetProperties()) if (Matches(filter, p.PropertyType.TypeName)) d[p.PropertyType.TypeName] = Wire(p.Value);
        return d;
    }

    // The editor's property grid: same names, labels, categories and effective values a user sees.
    static (PropertyDescriptor[] list, Func<PropertyDescriptor, object> owner) Grid(ItemInstance i)
    {
        var po = i.Properties?.PropertiesPresenterObject;
        if (po == null) return (Array.Empty<PropertyDescriptor>(), _ => i);
        return (po.GetProperties(null).Cast<PropertyDescriptor>().ToArray(), d => po.GetPropertyOwner(d));
    }

    static string Clean(string name)
    {
        int u = name.IndexOf('_');
        return u > 0 && name[..u].All(char.IsDigit) ? name[(u + 1)..] : name;
    }

    static object GridProps(ItemInstance i, string? filter)
    {
        var (list, owner) = Grid(i);
        if (list.Length == 0) return RawProps(i, filter);
        var rows = new List<object>();
        foreach (var d in list)
        {
            var name = Clean(d.Name);
            if (!Matches(filter, name, d.DisplayName, d.Category)) continue;
            object? v;
            try { v = d.GetValue(owner(d)); } catch (Exception e) { v = "<ошибка: " + e.GetBaseException().Message + ">"; }
            rows.Add(new { name, label = d.DisplayName, cat = d.Category, value = Wire(v), ro = d.IsReadOnly ? true : (bool?)null });
        }
        return rows;
    }

    static PropertyDescriptor? FindDescriptor(PropertyDescriptor[] list, string key)
    {
        // "param:Имя" — only a window parameter, by its label. A bare label of a parameter also wins over a built-in
        // property of the same technical name: a parameter «Icon» (STRING) of a composite window vs ViewUsage.Icon (Byte[]).
        if (key.StartsWith("param:", StringComparison.OrdinalIgnoreCase))
        {
            var label = key[6..].Trim();
            return list.FirstOrDefault(x => IsParameter(x) && string.Equals(x.DisplayName, label, StringComparison.OrdinalIgnoreCase))
                ?? throw new McpError($"Нет параметра окна '{label}'. Подписи параметров: editor_get names=true.");
        }
        if (!key.Contains('.') && list.Where(x => IsParameter(x) && string.Equals(x.DisplayName, key, StringComparison.OrdinalIgnoreCase)).ToArray() is { Length: 1 } param
            && list.Any(x => !IsParameter(x) && Clean(x.Name) == key))
            return param[0];
        // "Подпись [Tech.Name]" — the key form editor_get uses for ambiguous labels.
        int br = key.LastIndexOf(" [", StringComparison.Ordinal);
        if (br > 0 && key.EndsWith(']'))
        {
            var tech = key[(br + 2)..^1];
            var exact = list.FirstOrDefault(x => x.Name == tech || Clean(x.Name) == tech);
            if (exact != null) return exact;
        }
        var d =list.FirstOrDefault(x => x.Name == key) ?? list.FirstOrDefault(x => Clean(x.Name) == key)
            ?? list.FirstOrDefault(x => string.Equals(Clean(x.Name), key, StringComparison.OrdinalIgnoreCase));
        if (d != null) return d;
        var byLabel = list.Where(x => string.Equals(x.DisplayName, key, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (byLabel.Length > 1)
            throw new McpError($"Подпись '{key}' неоднозначна: {string.Join(", ", byLabel.Select(x => Clean(x.Name)))}. Укажите техническое имя.");
        if (byLabel.Length == 1) return byLabel[0];
        // Short form: "X" → Designer.Layout.X, "Fill" → Designer.Element.Fill (only when unique).
        var bySuffix = list.Where(x => Clean(x.Name).EndsWith("." + key, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (bySuffix.Length > 1)
            throw new McpError($"Имя '{key}' неоднозначно: {string.Join(", ", bySuffix.Select(x => Clean(x.Name)))}.");
        return bySuffix.FirstOrDefault();
    }

    static object? Convert(JsonElement v, Type type, TypeConverter? converter)
    {
        if (v.ValueKind == JsonValueKind.Null) return null;
        var t = Nullable.GetUnderlyingType(type) ?? type;
        if (t == typeof(string)) return v.ValueKind == JsonValueKind.String ? v.GetString() : v.ValueKind switch
        {
            JsonValueKind.True => "True", JsonValueKind.False => "False", _ => v.GetRawText(),
        };
        if (t == typeof(object)) return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString(), JsonValueKind.True => true, JsonValueKind.False => false,
            JsonValueKind.Number => v.TryGetInt64(out var l) ? l : v.GetDouble(), _ => v.GetRawText(),
        };
        if (v.ValueKind == JsonValueKind.String)
        {
            var s = v.GetString()!;
            converter ??= TypeDescriptor.GetConverter(t);
            try { return converter.ConvertFromInvariantString(s); }
            catch { return converter.ConvertFromString(null, CultureInfo.CurrentCulture, s); }
        }
        if (v.ValueKind == JsonValueKind.Number && t.IsPrimitive && t != typeof(double) && t != typeof(float) && v.GetDouble() % 1 != 0)
            throw new FormatException("нужно целое число");
        if (v.ValueKind == JsonValueKind.Number && (t.IsPrimitive || t == typeof(decimal)))
            return System.Convert.ChangeType(v.GetDouble(), t, CultureInfo.InvariantCulture);
        if (t.IsEnum && v.ValueKind == JsonValueKind.Number) return Enum.ToObject(t, v.GetInt64());
        return JsonSerializer.Deserialize(v.GetRawText(), t);
    }

    // lenient: a property the item does not have is skipped (and listed in missing) instead of failing the batch.
    static Dictionary<string, object?> SetProps(ItemInstance i, JsonElement props, JsonElement expected, bool lenient = false, List<string>? missing = null)
    {
        var changed = new Dictionary<string, object?>();
        foreach (var p in props.EnumerateObject())
        {
            // Descriptors are rebuilt after each change: one property may switch others (e.g. a style).
            var (list, owner) = Grid(i);
            var d = FindDescriptor(list, p.Name);
            if (d != null)
            {
                if (d.IsReadOnly) throw new McpError($"Свойство '{p.Name}' только для чтения (элемент {i.Id} {i.DisplayName}).");
                var host = owner(d);
                if (expected.ValueKind == JsonValueKind.Object && expected.TryGetProperty(p.Name, out var exp) && !Same(d.GetValue(host), exp))
                    throw new McpError($"Значение '{p.Name}' у {i.Id} изменилось: сейчас {JsonSerializer.Serialize(Wire(d.GetValue(host)), EditorAddin.Json)}.");
                try
                {
                    var value = Convert(p.Value, d.PropertyType, d.Converter);
                    CheckLength(i, d.DisplayName ?? p.Name, value, IsParameter(d));
                    d.SetValue(host, value);
                    changed[Clean(d.Name)] = Wire(d.GetValue(host));
                }
                // The grid descriptor of some properties (e.g. «Начальное значение» of an attribute of an object
                // instance) throws NullReference; the stored property itself can still be written.
                catch (Exception ex) when (ex is not McpError)
                {
                    bool rawOk;
                    try { rawOk = RawSet(i, d, p.Value, changed); } catch (Exception re) when (re is not McpError) { rawOk = false; }
                    if (!rawOk)
                        throw new McpError($"Свойство '{p.Name}' ({Clean(d.Name)}, {d.PropertyType.Name}) у {i.Id} '{i.DisplayName}': {ValueError(d.PropertyType, p.Value, ex)}");
                }
                continue;
            }
            var t = i.ItemType.GetPropertyType(p.Name, false);
            if (t == null)
            {
                if (lenient) { missing?.Add(p.Name); continue; }
                throw new McpError($"У '{i.FullName}' нет свойства '{p.Name}'.{(PropertyHint(i, p.Name) is { Length: > 0 } hint ? hint : " Список свойств: editor_get names=true.")}");
            }
            if (t.ReadOnly) throw new McpError($"Свойство '{p.Name}' только для чтения.");
            if (expected.ValueKind == JsonValueKind.Object && expected.TryGetProperty(p.Name, out var e2) && !Same(i.GetPropertyValue(t), e2))
                throw new McpError($"Значение '{p.Name}' у {i.Id} изменилось.");
            object? raw;
            try { raw = Convert(p.Value, t.ValueType, TypeDescriptor.GetConverter(t.ValueType)); }
            catch (Exception ex) when (ex is not McpError)
            { throw new McpError($"Свойство '{p.Name}' ({t.TypeName}, {t.ValueType.Name}) у {i.Id} '{i.DisplayName}': {ValueError(t.ValueType, p.Value, ex)}"); }
            CheckLength(i, p.Name, raw, t.TypeName == InitialValue);
            i.SetProperty(t, raw);
            changed[t.TypeName] = Wire(i.GetPropertyValue(t));
        }
        return changed;
    }

    // Parameter values (MasterSCADA.Var.InitialValue) are stored with a 2000-character limit that the editor checks only
    // when the transaction is committed ("Превышена длина 2000"), so a dryRun used to pass. Checked here instead.
    const int MaxStoredString = 2000;
    static void CheckLength(ItemInstance i, string label, object? value, bool parameter)
    {
        if (parameter && value is string s && s.Length > MaxStoredString)
            throw new McpError($"'{label}' у '{i.FullName}': {s.Length} символов, MasterSCADA хранит значение параметра не длиннее {MaxStoredString}. Сократите строку (для «Геометрии» — меньше точек, округлите координаты).");
    }

    static bool IsParameter(PropertyDescriptor d)
    {
        while (d is InSAT.Library.Property.Root.WrappedPropertyDescriptor w) d = w.PropDesc;
        return d is InSAT.Framework.Core.Services.Item.PropertiesSet.ConditionalDescriptor || Clean(d.Name) == InitialValue;
    }

    static bool RawSet(ItemInstance i, PropertyDescriptor d, JsonElement v, Dictionary<string, object?> changed)
    {
        var names = new List<string> { Clean(d.Name) };
        if (string.Equals(d.DisplayName, "Начальное значение", StringComparison.OrdinalIgnoreCase)) names.Add(InitialValue);
        foreach (var n in names)
        {
            var t = i.ItemType.GetPropertyType(n, false);
            if (t == null || t.ReadOnly) continue;
            i.SetProperty(t, Convert(v, t.ValueType, TypeDescriptor.GetConverter(t.ValueType)));
            changed[t.TypeName] = Wire(i.GetPropertyValue(t));
            return true;
        }
        return false;
    }

    static bool Same(object? current, JsonElement expected)
    {
        var w = Wire(current);
        if (expected.ValueKind == JsonValueKind.Null) return w == null || (w is string s0 && s0.Length == 0);
        if (w == null) return expected.ValueKind == JsonValueKind.String && expected.GetString() == "";
        if (expected.ValueKind == JsonValueKind.String) return string.Equals(System.Convert.ToString(w, CultureInfo.InvariantCulture), expected.GetString(), StringComparison.Ordinal);
        return JsonSerializer.Serialize(w, EditorAddin.Json) == expected.GetRawText()
            || System.Convert.ToString(w, CultureInfo.InvariantCulture) == expected.GetRawText();
    }

    // ---------- window ----------
    object Window(JsonElement a)
    {
        var start = Item(a, "id");
        var w = start;
        while (w != null && Child(w, ElementsType) == null) w = w.Parent;
        if (w == null) throw new McpError($"'{start.FullName}' не является окном и не лежит внутри окна. Окна: editor_find kind=window.");
        bool props = Bool(a, "props", true), withLinks = Bool(a, "links", true);
        int limit = Int(a, "limit", 500, 1, 5000), offset = Int(a, "offset", 0, 0, int.MaxValue), count = 0;
        var top = new HashSet<ItemInstance>();   // top-level elements actually returned
        string prefix = w.FullName + ".";
        string Rel(ItemInstance i) => i.FullName.StartsWith(prefix, StringComparison.Ordinal) ? i.FullName[prefix.Length..] : i.FullName;

        object Element(ItemInstance e)
        {
            count++;
            var reference = e.FollowFirstLink(CommonLinks.Reference, true);
            Dictionary<string, object?>? own = null;
            if (props)
            {
                own = new();
                foreach (var p in e.GetProperties())
                    if (!Noise.Contains(p.PropertyType.TypeName) && p.Value != null) own[p.PropertyType.TypeName] = Wire(p.Value);
            }
            var parameters = e.Childs.FirstOrDefault(c => c.ItemType.TypeName.EndsWith("Parameters"));
            object[]? nested = null;
            var inner = e.ItemType.TypeName == "GroupItem" ? e : Child(e, ElementsType);
            if (inner != null) nested = Elements(inner, false);
            var type = e.ItemType.TypeName.Replace("MasterSCADA.View.", "");
            return new
            {
                id = e.Id, name = e.DisplayName, type = type == "ViewUsage" ? null : type,   // omitted = ViewUsage
                of = reference?.FullName,
                x = Wire(Effective(e, "Designer.Layout.X")), y = Wire(Effective(e, "Designer.Layout.Y")),
                w = Wire(Effective(e, "Designer.Layout.Width")), h = Wire(Effective(e, "Designer.Layout.Height")),
                props = own is { Count: > 0 } ? own : null,
                @params = parameters == null ? null : ParamValues(parameters),
                items = nested,
                links = withLinks && inner != null && inner != e ? Connections(e, Rel) : null,
            };
        }
        object[] Elements(ItemInstance scheme, bool topLevel)
        {
            var list = new List<object>();
            foreach (var e in topLevel ? scheme.OrderedChilds.Skip(offset) : scheme.OrderedChilds)
            {
                if (count >= limit) break;
                if (topLevel) top.Add(e!);
                list.Add(Element(e));
            }
            return list.ToArray();
        }

        var scheme = Child(w, ElementsType)!;
        var parameters = Child(w, "MasterSCADA.View.Parameters") ?? w.Childs.FirstOrDefault(c => c.ItemType.TypeName.EndsWith("Parameters"));
        int total = scheme.OrderedChilds.Count();
        var elements = Elements(scheme, true);
        bool partial = offset > 0 || offset + top.Count < total;
        // A partial page carries only the window links that touch the returned elements (or the window itself).
        bool Touches(ItemInstance x)
        {
            for (var p = x; p != null && p != w; p = p.Parent) if (top.Contains(p)) return true;
            return false;
        }
        return new
        {
            id = w.Id, name = w.DisplayName, type = Short(w.ItemType.TypeName), path = w.FullName, schemeId = scheme.Id,
            @params = parameters == null ? null : ParamValues(parameters),
            total, offset, count, truncated = partial || count >= limit,
            elements,
            links = withLinks ? Connections(w, Rel, partial ? Touches : null) : null,
        };
    }

    static Dictionary<string, object?>? ParamValues(ItemInstance parameters)
    {
        Dictionary<string, object?>? d = null;
        foreach (var p in parameters.OrderedChilds)
        {
            var v = Own(p, InitialValue);
            if (v == null) continue;
            (d ??= new())[p.DisplayName] = Wire(v);
        }
        return d;
    }

    // View.Connection items: source param --Scheme.InLink--> connection --Scheme.OutLink--> target.
    static object[]? Connections(ItemInstance owner, Func<ItemInstance, string> rel, Func<ItemInstance, bool>? keep = null)
    {
        var folder = owner.Childs.FirstOrDefault(c => c.ItemType.TypeName is "MasterSCADA.View.Connections" or "MasterSCADA.View.UsageConnections");
        if (folder == null) return null;
        var list = new List<object>();
        foreach (var c in folder.OrderedChilds)
        {
            var from = c.FollowLink("Scheme.InLink", false).ToArray();
            var to = c.FollowLink("Scheme.OutLink", true).ToArray();
            if (keep != null && !from.Any(keep) && !to.Any(keep)) continue;
            list.Add(new { id = c.Id, from = from.Select(rel).ToArray(), to = to.Select(rel).ToArray(), conv = ConversionText(c) });
        }
        return list.Count == 0 ? null : list.ToArray();
    }

    // ---------- edit (one undoable transaction) ----------
    object Edit(JsonElement a)
    {
        Writable();
        editing = true;
        try { return EditBatch(a); }
        finally { editing = false; }
    }

    object EditBatch(JsonElement a)
    {
        if (!Has(a, "ops", out var opsArray) || opsArray.GetArrayLength() == 0) throw new McpError("Пустой список ops.");
        // dryRun: everything is executed and validated, then the transaction is disposed without commit (rolled back).
        bool dry = Bool(a, "dryRun"), verbose = Bool(a, "verbose"), full = Bool(a, "createdFull"), returnRefs = Bool(a, "returnRefs");
        if (!dry && WantBackup(a)) Backup();
        // refsBase: ids created by earlier parts of a batch split by the server, so "$n" stays global across parts.
        var refs = new List<long>();
        if (Has(a, "refsBase", out var rb)) foreach (var x in rb.EnumerateArray()) refs.Add(x.GetInt64());
        int baseCount = batchBase = refs.Count;
        var undoBefore = P.ActionManager.NextUndoAction;
        touched.Clear();
        nameUses.Clear();
        stTouched.Clear();
        batchWarnings.Clear();
        batchDry = dry;
        batchUpsert = Has(a, "upsert", out var bu) ? (bu.ValueKind == JsonValueKind.True ? "update" : bu.ValueKind == JsonValueKind.String ? (bu.GetString() == "skip" ? "skip" : "update") : null) : null;
        batchPreserve = Strs(a, "preserve");
        var results = new List<object>();
        var opNames = new List<string>();
        using (var transaction = P.ActionManager.CreateTransaction("MCP: " + (Str(a, "description") ?? "изменение проекта")))
        {
            int k = 0;
            // action whose target window is created later in this batch (by path): run it after the other ops.
            var deferred = new List<(int k, JsonElement op)>();
            foreach (var op in opsArray.EnumerateArray())
            {
                string name = Str(op, "op") ?? "?";
                if (name == "action" && Has(op, "target", out var tg) && tg.ValueKind == JsonValueKind.String && !tg.GetString()!.StartsWith("$") && !Resolvable(tg, refs))
                {
                    deferred.Add((k, op));
                    results.Add(null!); opNames.Add(name); refs.Add(0);
                    k++;
                    continue;
                }
                try
                {
                    currentOp = baseCount + k;
                    var (result, id) = Operation(name, op, refs);
                    results.Add(result);
                    opNames.Add(name);
                    refs.Add(id);
                    if (id > 0) touched.TryAdd(id, currentOp);
                }
                catch (Exception e)
                {
                    var b = e is System.Reflection.TargetInvocationException t && t.InnerException != null ? t.InnerException : e;
                    throw new McpError($"Операция #{baseCount + k} ({name}): {b.Message} Пакет не применён.");
                }
                k++;
            }
            foreach (var (dk, op) in deferred)
            {
                try
                {
                    currentOp = baseCount + dk;
                    var (result, id) = Operation("action", op, refs);
                    results[dk] = result;
                    refs[baseCount + dk] = id;
                    if (id > 0) touched.TryAdd(id, currentOp);
                }
                catch (Exception e)
                {
                    var b = e is System.Reflection.TargetInvocationException t && t.InnerException != null ? t.InnerException : e;
                    throw new McpError($"Операция #{baseCount + dk} (action, отложена до конца пакета: target не было в начале): {b.Message} Пакет не применён.");
                }
            }
            CheckNames();
            CheckTouchedSt(dry);
            var newRefs = returnRefs ? refs.Skip(baseCount).ToArray() : null;
            if (dry) return verbose ? new { dryRun = true, applied = 0, wouldApply = results.Count, results, refs = newRefs, warnings = Warnings() } : Summary(results, opNames, true, full, newRefs);
            try { transaction.Commit(); }
            catch (Exception e) when (e is not McpError) { throw CommitError(e, opNames); }
            // A batch that changed nothing leaves no entry in the undo history: undoing it would undo somebody else's work.
            bool undo = !ReferenceEquals(P.ActionManager.NextUndoAction, undoBefore);
            return verbose ? new { applied = results.Count, results, saved = false, undo, refs = newRefs, warnings = Warnings() } : Summary(results, opNames, false, full, newRefs, undo);
        }
    }

    string[]? Warnings() => batchWarnings.Count > 0 ? batchWarnings.Distinct().Take(30).ToArray() : null;

    // editor_edit operations of this bridge (editor_status shows them: the server schema may be older or newer than the DLL).
    public static readonly string[] EditOps = { "set", "rename", "create", "place", "copy", "instance", "copyprops", "relink", "move", "delete",
        "link", "unlink", "bind", "st", "clear", "action", "style", "converter", "image", "tab", "pens", "filters", "order", "layer", "repair" };

    bool Resolvable(JsonElement r, List<long> refs)
    {
        try { Item(r, refs); return true; }
        catch (McpError) { return false; }
    }

    // Which batch op created or changed an item: the commit can still fail (store limits), and its message carries only "Id=…".
    readonly Dictionary<long, int> touched = new();
    int currentOp, batchBase;   // numbers in messages count through all parts of a batch split by the server

    McpError CommitError(Exception e, List<string> opNames)
    {
        var b = e is System.Reflection.TargetInvocationException t && t.InnerException != null ? t.InnerException : e;
        string message = b.Message;
        var m = System.Text.RegularExpressions.Regex.Match(message, @"Id\s*=\s*(\d+)");
        ItemInstance? item = null;
        if (m.Success) try { item = P.ItemById(long.Parse(m.Groups[1].Value), RequestMode.WaitRequest, false); } catch { }
        for (var x = item; x != null; x = x.Parent)
            if (touched.TryGetValue(x.Id, out var k))
            {
                int local = k - batchBase;
                string op = local >= 0 && local < opNames.Count ? opNames[local] : "?";
                return new McpError($"Операция #{k} ({op}), элемент '{x.FullName}'{(x != item ? $" (свойство '{item!.DisplayName}')" : "")}: {message} Пакет не применён.");
            }
        return new McpError($"Сохранение пакета отклонено редактором{(item != null ? $" (элемент '{item.FullName}')" : "")}: {message} Пакет не применён.");
    }

    // Compact edit result (default): op counts, created items as {key: id} where the key is usable as a reference
    // ("<id окна>/<имя>" for elements on a scheme, full path otherwise), and the result only of ops whose result is
    // itself a summary (st, relink, copyprops, clear, style, converter, image, copy links). bind with a converter is
    // only counted (bindConverters). verbose=true returns every result.
    object Summary(List<object> results, List<string> opNames, bool dry, bool full, long[]? refs, bool? undo = null)
    {
        var created = new Dictionary<string, long>();
        var details = new List<object>();
        int bindConverters = 0, linkConverters = 0, detailsTotal = 0, updated = 0, kept = 0, rebound = 0;
        var warnings = new List<string>(batchWarnings);
        var fresh = new HashSet<long>();   // really created, as opposed to found by upsert
        void Collect(JsonElement e)
        {
            if (e.ValueKind == JsonValueKind.Array) { foreach (var x in e.EnumerateArray()) Collect(x); return; }
            if (e.ValueKind != JsonValueKind.Object) return;
            if (e.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number && e.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String)
            {
                if (!e.TryGetProperty("updated", out _) && !e.TryGetProperty("kept", out _)) fresh.Add(id.GetInt64());
                var item = P.ItemById(id.GetInt64(), RequestMode.WaitRequest, false);
                var key = item != null ? ElementKey(item) : n.GetString()!;
                if (created.TryGetValue(key, out var was) && was == id.GetInt64()) return; // the same element again (upsert)
                if (created.ContainsKey(key)) key = $"{key} #{id.GetInt64()}";
                created[key] = id.GetInt64();
            }
            foreach (var p in e.EnumerateObject()) if (p.Name is "row" or "copies") Collect(p.Value);
        }
        for (int k = 0; k < results.Count; k++)
        {
            var op = opNames[k];
            var e = JsonSerializer.SerializeToElement(results[k], EditorAddin.Json);
            if (op is "create" or "place" or "copy" or "instance" or "tab") Collect(e);
            if (op == "image" && e.TryGetProperty("element", out var pic) && pic.ValueKind == JsonValueKind.Object)
            {
                Collect(pic);
                if (pic.TryGetProperty("updated", out _)) updated++;
                if (pic.TryGetProperty("kept", out _)) kept++;
            }
            if (op == "bind" && e.ValueKind == JsonValueKind.Object && e.TryGetProperty("conv", out _)) bindConverters++;
            if (op == "link" && e.ValueKind == JsonValueKind.Object && e.TryGetProperty("conv", out var lcv) && lcv.ValueKind == JsonValueKind.String) linkConverters++;
            if (e.ValueKind == JsonValueKind.Object)
            {
                if (e.TryGetProperty("updated", out _)) updated++;
                if (e.TryGetProperty("kept", out _)) kept++;
                if (e.TryGetProperty("existed", out _)) rebound++;
                if (e.TryGetProperty("warning", out var w) && w.ValueKind == JsonValueKind.String) warnings.Add($"#{batchBase + k}: {w.GetString()}");
            }
            if (op is "st" or "relink" or "copyprops" or "clear" or "style" or "converter" or "image" or "pens" or "filters" or "repair"
                || (op == "copy" && e.ValueKind == JsonValueKind.Object && e.TryGetProperty("links", out _)))
            {
                detailsTotal++;
                if (details.Count < 10) details.Add(new { k, op, r = e });
            }
        }
        return new
        {
            dryRun = dry ? true : (bool?)null,
            applied = dry ? 0 : results.Count, wouldApply = dry ? results.Count : (int?)null,
            ops = opNames.GroupBy(x => x).ToDictionary(g => g.Key, g => g.Count()),
            bindConverters = bindConverters > 0 ? bindConverters : (int?)null, linkConverters = linkConverters > 0 ? linkConverters : (int?)null,
            updated = updated > 0 ? updated : (int?)null, kept = kept > 0 ? kept : (int?)null, existingLinks = rebound > 0 ? rebound : (int?)null,
            created = created.Count > 0 ? (full ? created : created.Take(300).ToDictionary(x => x.Key, x => x.Value)) : null,
            createdNew = created.Count > 0 ? fresh.Count : (int?)null, undo,
            createdTruncated = !full && created.Count > 300 ? created.Count : (int?)null,
            refs,
            details = details.Count > 0 ? details.ToArray() : null,
            warnings = warnings.Count > 0 ? warnings.Distinct().Take(10).ToArray() : null,
            detailsTotal = detailsTotal > details.Count ? detailsTotal : (int?)null,
            saved = dry ? (bool?)null : false,
        };
    }

    // "<id окна>/<панель>/<имя>" for an element on a scheme (the form Item() accepts), otherwise the full path.
    string ElementKey(ItemInstance i)
    {
        var parent = i.Parent;
        if (parent == null) return PathOf(i);
        if (parent.ItemType.TypeName == "GroupItem") return ElementKey(parent) + "/" + i.DisplayName;
        if (parent.ItemType.TypeName != ElementsType || parent.Parent == null) return PathOf(i);
        var owner = parent.Parent;
        bool isElement = owner.Parent?.ItemType.TypeName is ElementsType or "GroupItem";
        return (isElement ? ElementKey(owner) : owner.Id.ToString(CultureInfo.InvariantCulture)) + "/" + i.DisplayName;
    }

    (object, long) Operation(string op, JsonElement a, List<long> refs)
    {
        var none = default(JsonElement);
        Has(a, "expected", out var expected);
        switch (op)
        {
            case "set":
            {
                if (!Has(a, "props", out var props) || props.ValueKind != JsonValueKind.Object) throw new McpError("Для set нужен объект props.");
                if (Has(a, "ids", out var many))
                {
                    // Same props for many items (ids from editor_find): one op instead of N.
                    var done = new List<long>();
                    Dictionary<string, object?>? last = null;
                    foreach (var x in many.EnumerateArray()) { var it = Item(x, refs); last = SetProps(it, props, expected); done.Add(it.Id); touched[it.Id] = currentOp; }
                    if (done.Count == 0) throw new McpError("Пустой список ids.");
                    return (new { ids = done.ToArray(), set = last }, done[0]);
                }
                var i = Item(a, "id", refs);
                return (new { id = i.Id, set = SetProps(i, props, expected) }, i.Id);
            }
            case "rename":
            {
                var i = Item(a, "id", refs);
                if (Has(a, "expected", out var old) && old.GetString() != i.DisplayName) throw new McpError($"Имя изменилось: сейчас '{i.DisplayName}'.");
                var newName = Unique(i.Parent, Str(a, "name") ?? throw new McpError("Не задано name."), i);
                WatchName(i, newName, Bool(a, "updateSt"));
                i.DisplayName = newName;
                KeepRefName(i);
                paths.Clear();
                return (Row(i), i.Id);
            }
            case "create":
            {
                var parent = Item(a, "parent", refs);
                var type = ResolveItemType(Str(a, "type") ?? throw new McpError("Не задан type."));
                var name = Str(a, "name");
                ItemInstance child;
                string? via = null;
                if (parent.ManagementService.FindInsertItemPos(type) != null)
                    child = name == null ? parent.ManagementService.InsertChild(type) : parent.ManagementService.InsertChild(type, Unique(parent, name, parent));
                else
                {
                    // Container nodes the editor does not offer to create (Programs or windows in an object's «Ресурсы»,
                    // FunctionBlocks or themes in a library) are made the way a user does it: copy an existing one, empty it.
                    // The smallest one by the whole subtree: copying a big node (HMI «Окна», thousands of windows) registers
                    // every window type it holds, and a rolled-back dryRun leaves the compiler's cache pointing at them.
                    var template = AllItems().Where(i => i.ItemType == type && !i.IsInvalid)
                        .Select(i => (item: i, size: Subtree(i).Take(100001).Count()))
                        .OrderBy(t => t.size).ThenBy(t => InLib(t.item) ? 0 : 1).Select(t => t.item).FirstOrDefault()
                        ?? throw new McpError($"Тип {type.TypeName} нельзя добавить в '{parent.FullName}', и в проекте нет такого узла, чтобы скопировать.");
                    var inside = Subtree(template).Skip(1).ToList();
                    int types = inside.Count(i => i.ItemType.TypeName is "MasterSCADA.View.ViewType" or "MasterSCADA.View.ViewDeclarationInObject"
                        || i.ItemType.TypeName.StartsWith("MasterSCADA.Program.Program", StringComparison.Ordinal)
                        || i.ItemType.TypeName.StartsWith("MasterSCADA.Program.FunctionBlock", StringComparison.Ordinal));
                    child = parent.ManagementService.InsertCopy(template, true)
                        ?? throw new McpError($"Тип {type.TypeName} нельзя добавить в '{parent.FullName}' (ни создать, ни скопировать '{template.FullName}').");
                    int deleted = 0, skipped = 0;
                    foreach (var c in child.OrderedChilds.ToList()) Remove(c, ref deleted, ref skipped);
                    foreach (var l in child.LinksExceptOwn.ToList())
                        if (l.GetOtherItem(child) is { } o && !InLib(o) && !Under(o, child)) { var r = Oriented(l, child); P.DeleteLink(l.LinkType, r.Source, r.Target, false); }
                    child.DisplayName = Unique(parent, name ?? template.DisplayName, child);
                    KeepRefName(child);
                    via = $"copy {template.Id}";
                    string? warning = batchDry && types > 0
                        ? $"dryRun скопировал и откатил '{template.FullName}' ({inside.Count} элементов, из них окон/программ {types}): в кэше компилятора могут остаться ссылки на них («Обращение к удалённому элементу» при «Компилировать»). Перезапустите редактор перед компиляцией; такой узел лучше создавать без dryRun — после этого он сам станет пустым шаблоном."
                        : null;
                    if (Str(a, "scale") is { } sc0) LinkScale(child, sc0);
                    return (new { row = Finish(child, a), via, copied = inside.Count, removed = deleted, warning }, child.Id);
                }
                KeepRefName(child);
                if (Str(a, "scale") is { } scaleName) LinkScale(child, scaleName);
                return (Finish(child, a), child.Id);
            }
            case "place":
            {
                var target = SchemeOf(Item(a, "parent", refs));
                var source = Item(a, "source", refs);
                // upsert: an element with this name already on the scheme is updated (or kept), not duplicated, so a
                // regenerated window keeps what the user changed by hand (preserve: props never overwritten).
                if (Str(a, "name") is { } existingName && UpsertMode(a) is { } mode
                    && target.OrderedChilds.FirstOrDefault(c => c.DisplayName == existingName) is { } existing)
                {
                    var from = existing.FollowFirstLink(CommonLinks.Reference, true);
                    if (from != source)
                        throw new McpError($"В '{PathOf(target)}' уже есть '{existingName}' из '{from?.FullName}', а place просит '{source.FullName}'. Удалите его или дайте другое имя.");
                    if (mode == "skip") return (new { id = existing.Id, name = existing.DisplayName, kept = true }, existing.Id);
                    Dictionary<string, object?>? updated = null;
                    if (Has(a, "props", out var up) && up.ValueKind == JsonValueKind.Object)
                        using (var kept = Preserved(up, a)) updated = SetProps(existing, kept.RootElement, none);
                    return (new { id = existing.Id, name = existing.DisplayName, updated = true, set = updated }, existing.Id);
                }
                var created = target.ManagementService.InsertByCondition(source);
                if (created == null)
                {
                    var options = target.ManagementService.GetInsertbyConditionCommand(source)?.Select(c => c.Command.DisplayName) ?? Array.Empty<string>();
                    throw new McpError($"'{source.FullName}' нельзя вставить в '{target.FullName}'. {(options.Any() ? "Варианты: " + string.Join(", ", options) : "Источником должно быть окно библиотеки (editor_find kind=library).")}");
                }
                if (Str(a, "name") is { } name) created.DisplayName = Unique(created.Parent, name, created);
                return (Finish(created, a), created.Id);
            }
            case "copy":
            {
                var source = Item(a, "id", refs);
                var parent = Has(a, "parent", out var pv) ? Item(pv, refs) : source.Parent ?? throw new McpError("У элемента нет родителя.");
                int times = Int(a, "times", 1, 1, 200);
                if (times > 1 || Has(a, "step", out _))
                {
                    var many = CopyMany(source, parent, a, times, refs, out var firstId);
                    return (many, firstId);
                }
                var copy = parent.ManagementService.InsertCopy(source, true);
                if (Str(a, "name") is { } name) copy.DisplayName = Unique(copy.Parent, name, copy);
                KeepRefName(copy);
                var row = Finish(copy, a);
                var linked = CopyLinks(copy, a, refs);
                return (linked == null ? row : new { row, links = linked }, copy.Id);
            }
            case "st":
            {
                // ST program text lives in Designer.Font.Text with \r\n line ends. MasterSCADA.Program.AlgoritmST is the
                // editor's own derived value (normally not stored, ";"): writing it is wrong and is NOT rolled back by
                // a transaction (a dryRun leaked into it), so it is never touched here.
                var i = Item(a, "id", refs);
                if (!i.ItemType.TypeName.Contains("POUAlgoritm"))
                {
                    var found = Subtree(i).Where(x => x.ItemType.TypeName == "MasterSCADA.Program.POUAlgoritm.ST").Take(6).ToList();
                    if (found.Count == 0) throw new McpError($"В '{i.FullName}' нет ST-алгоритма.");
                    if (found.Count > 1) throw new McpError($"В '{i.FullName}' несколько ST-алгоритмов, укажите id: {string.Join("; ", found.Select(x => x.Id + " " + RelTo(x, i)))}.");
                    i = found[0];
                }
                var text = Api.Crlf(Str(a, "text") ?? throw new McpError("Для st нужен text (или file в editor_edit)."));
                var t = i.ItemType.GetPropertyType("Designer.Font.Text", false);
                if (t == null || t.ReadOnly) throw new McpError($"У '{i.FullName}' нет свойства текста ST.");
                i.SetProperty(t, text, fireEvent: true, explicitProperty: true);
                var locals = Bool(a, "autoLocals") ? AutoLocals(i, text) : null;
                stTouched[i] = currentOp;
                return (new { id = i.Id, path = i.FullName, chars = text.Length, lines = text.Split("\r\n").Length, locals }, i.Id);
            }
            case "instance":
            {
                var parent = Item(a, "parent", refs);
                var source = Item(a, "source", refs);
                var itemType = Str(a, "type") is { } tn ? ResolveItemType(tn) : InstanceTypeOf(source);
                var created = parent.ManagementService.InsertReferenceCopy(source, itemType)
                    ?? throw new McpError($"Не удалось создать экземпляр '{source.FullName}' в '{parent.FullName}'.");
                if (Str(a, "name") is { } name) created.DisplayName = Unique(created.Parent, name, created);
                // Nested instances inside the type can come out with children in reverse order (editor_check: «Порядок элементов … не совпадает»).
                int reordered = AlignOrder(source, created);
                var fin = Finish(created, a);
                return (reordered > 0 ? new { row = fin, reordered } : fin, created.Id);
            }
            case "repair":
                return (Repair(a, refs, out var repairedId), repairedId);
            case "order":
            {
                var target = Item(a, "id", refs);
                var lib = Item(a, "source", refs);
                return (new { id = target.Id, reordered = AlignOrder(lib, target) }, target.Id);
            }
            case "copyprops":
            {
                var r = CopyProps(a, refs, out var first);
                return (r, first);
            }
            case "relink":
            {
                var r = Relink(a, refs);
                return (r, Item(a, "to", refs).Id);
            }
            case "move":
            {
                var i = Item(a, "id", refs);
                i.ManagementService.MoveTo(Item(a, "parent", refs));
                paths.Clear();
                return (Row(i), i.Id);
            }
            case "delete":
            {
                var i = Item(a, "id", refs);
                if (Has(a, "expected", out var old) && old.GetString() != i.DisplayName) throw new McpError($"Имя изменилось: сейчас '{i.DisplayName}'.");
                if (!i.ManagementService.CanDelete()) throw new McpError($"Удаление '{i.FullName}' запрещено моделью проекта.");
                var row = Row(i);
                WatchName(i, null, false);
                // Elements of a window lose their own bindings with them: that is expected, not worth a warning.
                if (i.Parent?.ItemType.TypeName is not (ElementsType or "GroupItem") && !InsideViewElement(i) && CutLinks(i) is { } cut) batchWarnings.Add($"#{currentOp}: {cut}");
                i.ManagementService.Delete();
                return (new { deleted = row }, 0);
            }
            case "link":
            case "unlink":
            {
                var type = ResolveLinkType(Str(a, "type") ?? throw new McpError("Не задан type связи."));
                var source = Item(a, "source", refs); var target = Item(a, "target", refs);
                if (op == "link") P.AddLink(type, source, target, false, true);
                else P.DeleteLink(type, source, target, false);
                string? linkConv = null;
                if (op == "link" && Has(a, "converter", out var lc))
                {
                    // ReadValue: the reading variable (source) converts what it gets from target.
                    if (type.TypeName != "MasterSCADA.ReadValue" || !IsVariableHolder(source))
                        throw new McpError("converter у link — только для ReadValue, где source — атрибут/переменная объекта.");
                    linkConv = SetConversion(source, lc);
                }
                return (new { op, source = source.Id, target = target.Id, type = type.TypeName, conv = linkConv }, source.Id);
            }
            case "bind":
            {
                // Same as dropping a tag onto an element parameter in the window editor.
                var target = Item(a, "id", refs);
                var to = Item(a, "to", refs);
                // An element, its parameter, or a field inside it (a trend pen's «Значение»): something under a window's scheme.
                if (!target.ItemType.TypeName.StartsWith("MasterSCADA.View.", StringComparison.Ordinal) && !InsideViewElement(target))
                    throw new McpError($"bind — привязка элемента окна. '{target.FullName}' — не элемент окна: используйте link type=ReadValue source=\"<атрибут>#<параметр>\" target=<источник> (например #Сообщение при включении ← выход программы).");
                var parameter = Str(a, "param") is { } param ? ParameterItem(true, target, param) : target;
                string direction = Str(a, "direction") ?? "both";
                if (direction is not ("both" or "read" or "write")) throw new McpError("direction: both | read | write");
                var before = ConnectionIds(parameter);
                MasterSCADA.View.Services.CreateViewLinkService.Connect(parameter, to, createLink: true, modifier: null,
                    needToCreateForwardLink: direction != "write", needToCreateBackwardLink: direction != "read");
                var made = ConnectionIds(parameter).Except(before).ToArray();
                bool existed = false;
                if (made.Length == 0)
                {
                    // The same tag is already bound to this parameter (a regenerated window): reuse that link.
                    made = before.Select(ById).Where(c =>
                        (c.FollowLink("Scheme.InLink", false).Contains(to) && c.FollowLink("Scheme.OutLink", true).Contains(parameter)) ||
                        (c.FollowLink("Scheme.InLink", false).Contains(parameter) && c.FollowLink("Scheme.OutLink", true).Contains(to))).Select(c => c.Id).ToArray();
                    existed = made.Length > 0;
                }
                if (made.Length == 0)
                    throw new McpError($"Редактор не создал привязку '{parameter.FullName}' ↔ '{to.FullName}' (несовместимые типы или направление).");
                string? conv = null;
                if (Has(a, "converter", out var cv))
                {
                    // The converter belongs to the connection that delivers the value to the element (tag → parameter).
                    var incoming = made.Select(ById).Where(c => c.FollowLink("Scheme.OutLink", true).Contains(parameter)).ToList();
                    if (incoming.Count == 0) incoming = made.Select(ById).ToList();
                    foreach (var c in incoming) conv = SetConversion(c, cv);
                }
                return (new { parameter = parameter.FullName, parameterId = parameter.Id, to = to.FullName, connections = made, conv, existed = existed ? true : (bool?)null }, made[0]);
            }
            case "clear": { var r = Clear(a, refs, out var id); return (r, id); }
            case "converter":
            {
                var c = ConnectionFor(Item(a, "id", refs), Str(a, "param"));
                if (!Has(a, "converter", out var cv)) throw new McpError("Не задан converter.");
                return (new { id = c.Id, conv = SetConversion(c, cv) }, c.Id);
            }
            case "image": { var r = Image(a, refs, out var id); return (r, id); }
            case "action": { var r = EventAction(a, refs, out var id); return (r, id); }
            case "style": { var r = Style(a, refs, out var id); return (r, id); }
            case "layer": { var r = Layer(a, refs, out var id); return (r, id); }
            case "tab": { var r = Tab(a, refs, out var id); return (r, id); }
            case "pens": { var r = Pens(a, refs, out var id); return (r, id); }
            case "filters": { var r = Filters(a, refs, out var id); return (r, id); }
            default: throw new McpError("Неизвестная операция " + op + ". Допустимо: " + string.Join(", ", EditOps) + ".");
        }

        object Finish(ItemInstance item, JsonElement args)
        {
            Dictionary<string, object?>? set = null;
            if (Has(args, "props", out var props) && props.ValueKind == JsonValueKind.Object) set = SetProps(item, props, none);
            return new { id = item.Id, name = item.DisplayName, type = Short(item.ItemType.TypeName), path = item.FullName, set };
        }
    }

    // Set while Edit runs: only then a reference "…#параметр" may create the parameter it names.
    bool editing;

    // Element parameter by name or label; "optimized" parameters live as element properties and are materialized here (create).
    static ItemInstance ParameterItem(bool create, ItemInstance element, string name)
    {
        var (list, _) = Grid(element);
        var d = FindDescriptor(list, name);
        while (d is InSAT.Library.Property.Root.WrappedPropertyDescriptor w) d = w.PropDesc;
        if (d is InSAT.Framework.Core.Services.Item.PropertiesSet.ConditionalDescriptor cd)
            return create ? cd.GetOrCreateLocalItem() ?? throw new McpError($"Не удалось создать параметр '{name}' у '{element.FullName}'.")
                : cd.GetLocalItem() ?? throw new McpError($"Параметр '{name}' у '{element.FullName}' не задан (значение по умолчанию), отдельного элемента у него нет. Значение покажет editor_get самого элемента; создаст параметр ссылка \"…#{name}\" в editor_edit.");
        var node = element.Childs.FirstOrDefault(c => c.ItemType.TypeName.EndsWith("Parameters"));
        var existing = node?.Childs.FirstOrDefault(c => string.Equals(c.DisplayName, name, StringComparison.OrdinalIgnoreCase) || c.RefName == name);
        return existing ?? throw new McpError($"У '{element.FullName}' нет параметра '{name}'.{PropertyHint(element, name)}{(node?.Childs.Any() == true ? $" Свои параметры: {string.Join(", ", node.OrderedChilds.Take(15).Select(c => c.DisplayName))}." : "")} Все — в editor_get.");
    }

    static long[] ConnectionIds(ItemInstance i) =>
        i.LinksExceptOwn.Select(l => l.GetOtherItem(i)).Where(o => o.ItemType.TypeName == "MasterSCADA.View.Connection").Select(o => o.Id).ToArray();

    static ItemInstance SchemeOf(ItemInstance i, bool forInsert = true)
    {
        if (i.ItemType.TypeName == ElementsType || i.ItemType.TypeName == "GroupItem") return i;
        if (Child(i, ElementsType) is { } scheme) return scheme;
        // «Панель вкладок»: its «Схема» holds tabs (ViewPanelUsage.Tab), each with its own «Схема» for elements.
        var tabs = i.ItemType.TypeName == TabControlElementsType ? i : Child(i, TabControlElementsType);
        if (tabs != null)
        {
            if (!forInsert) return tabs;
            throw new McpError($"'{i.FullName}' — панель вкладок: вставляйте элементы во вкладку ({string.Join(", ", tabs.OrderedChilds.Select(t => $"{t.Id} «{t.DisplayName}»"))}; адрес «<id окна>/<панель>/<вкладка>»), новая вкладка — op tab.");
        }
        throw new McpError($"У '{i.FullName}' нет схемы. Укажите окно, панель или её 'Схема'.");
    }
    static bool InsideViewElement(ItemInstance i)
    {
        for (var x = i.Parent; x != null; x = x.Parent)
        {
            var t = x.ItemType.TypeName;
            if (t.StartsWith("MasterSCADA.View.ViewUsage", StringComparison.Ordinal) || t.StartsWith("MasterSCADA.View.ViewPanelUsage", StringComparison.Ordinal)) return true;
            if (t is "MasterSCADA.View.ViewType" or "MasterSCADA.View.ViewDeclarationInObject") return false;
        }
        return false;
    }

    // ---------- text search / replace across stored string properties ----------
    record TextChange(long id, string path, string property, string old, string value);

    object Text(JsonElement a)
    {
        string find = Str(a, "find") ?? "";
        if (find.Length == 0) throw new McpError("Пустая строка поиска.");
        bool search = !Has(a, "replace", out _);
        string replacement = Str(a, "replace") ?? "";
        bool exact = Bool(a, "exact"), apply = Bool(a, "apply"), ignoreCase = Bool(a, "ignoreCase");
        if (apply && search) throw new McpError("apply без replace.");
        var cmp = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var filter = Strs(a, "properties").ToHashSet();
        if (!search && filter.FirstOrDefault(x => x is "RefName" or "MasterSCADA.Program.AlgoritmST" or "MasterSCADA.Program.HeaderST") is { } service)
            throw new McpError($"Свойство '{service}' служебное, замена в нём ломает проект. Имена меняйте через DisplayName (или op rename), код — через Designer.Font.Text.");
        var root = Has(a, "root", out var r) ? Item(r) : null;
        var changes = new List<TextChange>();
        foreach (var i in AllItems().OrderBy(i => i.Id))
        {
            bool? inside = root == null ? true : null;
            if (i == P.RootItem) continue;
            foreach (var p in i.GetProperties())
            {
                if (p.Value is not string text || p.PropertyType.ReadOnly) continue;
                if (filter.Count > 0 && !filter.Contains(p.PropertyType.TypeName)) continue;
                // A plain search skips the editor's own copies of the name and the code.
                // A replace must not touch them: RefName pairs an instance with its library type, AlgoritmST is not rolled back.
                if (p.PropertyType.TypeName is "RefName" or "MasterSCADA.Program.AlgoritmST" or "MasterSCADA.Program.HeaderST" && !(search && filter.Count > 0)) continue;
                // ST code is stored with \r\n; a multi-line find/replace typed with \n must still match it.
                bool crlf = text.Contains("\r\n");
                string f = crlf ? Api.Crlf(find) : find, rep = crlf ? Api.Crlf(replacement) : replacement;
                if (exact ? !string.Equals(text, f, cmp) : text.IndexOf(f, cmp) < 0) continue;
                if (!(inside ??= Under(i, root!))) break;
                changes.Add(new TextChange(i.Id, PathOf(i), p.PropertyType.TypeName, text, exact ? rep : text.Replace(f, rep, cmp)));
                if (changes.Count > 20000) throw new McpError("Более 20000 совпадений. Уточните root/properties.");
            }
        }
        if (search) changes = changes.OrderBy(c => RootRank(c.path)).ThenBy(c => c.property == "Designer.Font.Text" ? 0 : 1).ToList();
        var hash = System.Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(changes, EditorAddin.Json)))).ToLowerInvariant();
        if (!apply)
        {
            // Preview shows a fragment around the first match, not whole values (ST programs are kilobytes long).
            int offset = Int(a, "offset", 0, 0, int.MaxValue), limit = Int(a, "limit", 30, 1, 2000);
            string rootPath = root == null ? "" : PathOf(root) + ".";
            return new
            {
                count = changes.Count, previewHash = search ? null : hash, root = root == null ? null : PathOf(root),
                byProperty = changes.GroupBy(c => c.property).ToDictionary(g => g.Key, g => g.Count()),
                rows = changes.Skip(offset).Take(limit).Select(c =>
                {
                    bool crlf = c.old.Contains("\r\n");
                    string f = crlf ? Api.Crlf(find) : find, rep = crlf ? Api.Crlf(replacement) : replacement;
                    int at = exact ? 0 : Math.Max(0, c.old.IndexOf(f, cmp));
                    return new
                    {
                        c.id,
                        path = rootPath.Length > 0 && c.path.StartsWith(rootPath, StringComparison.Ordinal) ? c.path[rootPath.Length..] : c.path,
                        c.property,
                        n = exact ? 1 : Occurrences(c.old, f, cmp),
                        old = Fragment(c.old, at, exact ? c.old.Length : f.Length),
                        @new = search ? null : Fragment(c.value, at, exact ? c.value.Length : rep.Length),
                    };
                }).ToArray(),
            };
        }
        if (Str(a, "previewHash") != hash) throw new McpError("Предпросмотр устарел: проект изменился. Повторите поиск.");
        Writable();
        if (WantBackup(a)) Backup();
        using (var transaction = P.ActionManager.CreateTransaction($"MCP: замена '{find}' → '{replacement}'"))
        {
            foreach (var c in changes)
            {
                var item = ById(c.id);
                var type = item.GetProperties().First(p => p.PropertyType.TypeName == c.property).PropertyType;
                item.SetProperty(type, c.value, fireEvent: true, explicitProperty: true);
            }
            transaction.Commit();
        }
        return new { changed = changes.Count, saved = false };
    }

    const int FragmentContext = 60;

    static string Fragment(string s, int at, int length)
    {
        if (s.Length <= length + 2 * FragmentContext + 20) return s;
        int from = Math.Max(0, at - FragmentContext), to = Math.Min(s.Length, at + length + FragmentContext);
        return (from > 0 ? "…" : "") + s[from..to] + (to < s.Length ? "…" : "");
    }

    static int Occurrences(string s, string find, StringComparison cmp)
    {
        int n = 0;
        for (int k = s.IndexOf(find, cmp); k >= 0; k = s.IndexOf(find, k + find.Length, cmp)) n++;
        return n;
    }

    // ---------- misc ----------
    object Types(JsonElement a)
    {
        string q = Str(a, "query") ?? "";
        var types = (Str(a, "kind") ?? "item") switch
        {
            "property" => TypesManager.Instance.PropertyTypes.Cast<TypeBase>(),
            "link" => TypesManager.Instance.LinkTypes.Cast<TypeBase>(),
            _ => TypesManager.Instance.ItemTypes.Cast<TypeBase>(),
        };
        var found = types.Where(t => t.TypeName.Contains(q, StringComparison.OrdinalIgnoreCase) || (t.DisplayName ?? "").Contains(q, StringComparison.OrdinalIgnoreCase))
            .OrderBy(t => t.TypeName).ToArray();
        int offset = Int(a, "offset", 0, 0, int.MaxValue), limit = Int(a, "limit", 100, 1, 1000);
        return new
        {
            total = found.Length,
            rows = found.Skip(offset).Take(limit).Select(t => new { name = t.TypeName, label = t.DisplayName, valueType = (t as PropertyType)?.ValueType?.Name }).ToArray(),
        };
    }

    object Open(JsonElement a)
    {
        var i = Item(a, "id");
        P.GotoInstance(new[] { i });
        return new { opened = i.FullName };
    }

    internal object Save()
    {
        Writable();
        P.StoreProjectService.SaveProject();
        return new { saved = true, project = P.Name, backup };
    }

    object Undo(JsonElement a, bool redo)
    {
        Writable();
        var m = P.ActionManager;
        int steps = Int(a, "steps", 1, 1, 100), done = 0;
        for (; done < steps && (redo ? m.CanRedo : m.CanUndo); done++) { if (redo) m.Redo(); else m.Undo(); }
        if (done == 0) throw new McpError(redo ? "Нечего повторять." : "Нечего отменять.");
        return new { done, canUndo = m.CanUndo, canRedo = m.CanRedo, saved = false };
    }

    object Check(JsonElement a)
    {
        int limit = Int(a, "limit", 5, 1, 5000);
        var root = Has(a, "root", out _) ? Item(a, "root") : null;
        bool st = !Has(a, "st", out var stArg) || stArg.ValueKind != JsonValueKind.False;
        // The compiler works on the tree as is; the transaction only guarantees that nothing of it stays.
        (int programs, int skipped, List<string> errors) code = default;
        if (st || root != null) using (P.ActionManager.CreateTransaction("MCP: проверка ST")) code = CheckSt(root);
        if (root != null)
            return new { root = PathOf(root), count = code.errors.Count, errors = Grouped(code.errors, limit), stPrograms = code.programs, stSkipped = code.skipped > 0 ? code.skipped : (int?)null };
        var errors = P.ManagementService.CheckProject().Select(e => e.ToString()).ToList();
        // CheckProject does not see what the compiler (Translator.Project.TaskCompiler.AddErrorLink) rejects in
        // «Ошибки проекта»: a value link leaving a library object type, e.g. an alarm of СЧЁТЧИК_ЭЛ reading an attribute
        // of ДИСКРЕТНАЯ_АВАРИЯ ("Не удалось установить связь с '…'"). A type may link only inside itself.
        var links = CrossTypeLinks(200);
        errors.AddRange(links);
        var lost = LostRefNames();
        errors.AddRange(lost);
        if (code.errors != null) errors.AddRange(code.errors);
        return new { count = errors.Count, errors = Grouped(errors, limit), crossTypeLinks = links.Count > 0 ? links.Count : (int?)null,
            hiddenPrograms = lost.Count > 0 ? lost.Count : (int?)null,
            stPrograms = st ? code.programs : (int?)null, stErrors = code.errors?.Count > 0 ? code.errors.Count : (int?)null, stSkipped = code.skipped > 0 ? code.skipped : (int?)null,
            note = "Полная компиляция (типы данных в связях, экраны, каналы) — editor_compile." };
    }

    static readonly string[] ValueLinkTypes = { "MasterSCADA.ReadValue", "MasterSCADA.WriteValue" };

    // The library object type (MasterSCADA.Object under a library's «Объекты») an item belongs to, or null.
    static ItemInstance? LibraryType(ItemInstance i)
    {
        ItemInstance? type = null;
        for (var x = i; x != null; x = x.Parent)
        {
            if (x.ItemType.TypeName == "MasterSCADA.Object") type = x;
            if (x.ItemType.TypeName == "MasterSCADA.HMI.ProjectIncludedLibraries") return type;
        }
        return null;
    }

    List<string> CrossTypeLinks(int limit)
    {
        var found = new List<string>();
        var libraries = P.RootItem.OrderedChilds.FirstOrDefault(c => c.ItemType.TypeName == "MasterSCADA.HMI.ProjectIncludedLibraries");
        if (libraries == null) return found;
        var seen = new HashSet<(long, long)>();
        foreach (var i in Subtree(libraries))
        {
            if (i.ItemType.TypeName != "MasterSCADA.Object" && LibraryType(i) == null) continue;
            foreach (var l in i.LinksExceptOwn)
            {
                if (!ValueLinkTypes.Contains(l.LinkType.TypeName)) continue;
                var other = l.GetOtherItem(i);
                if (other == null || !seen.Add((Math.Min(i.Id, other.Id), Math.Max(i.Id, other.Id)))) continue;
                var own = LibraryType(i);
                if (own == null || own == LibraryType(other)) continue;
                found.Add($"Связь {Short(l.LinkType.TypeName)} выходит из типа '{own.FullName}': '{i.FullName}' ↔ '{other.FullName}' (id {i.Id} ↔ {other.Id}). Компилятор: «Не удалось установить связь». Удалите её (unlink) — тип может ссылаться только на свои элементы.");
                if (found.Count >= limit) return found;
            }
        }
        return found;
    }
}
