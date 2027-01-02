using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using InSAT.Framework.Core.Common;
using InSAT.Framework.Core.DataModel.Instances;
using Imaging = System.Windows.Media.Imaging;

namespace MasterScadaMcp;

// Link converters, image resources and element lookup by window + name.
public sealed partial class Ops
{
    const string ConvertationProperty = "MasterSCADA.Var.Convertation";
    const string PictureLibrary = "Библиотеки.HMI.Окна.Примитивы.Картинка";

    // ---------- "<window>/<element>": element by name inside a window (top level first, then panels and groups) ----------
    ItemInstance ElementByName(ItemInstance start, string names)
    {
        var current = WindowOf(start);
        foreach (var name in names.Split('/'))
        {
            var scheme = SchemeOf(current, forInsert: false);
            var top = scheme.OrderedChilds.Where(c => c.DisplayName == name).ToList();
            if (top.Count == 1) { current = top[0]; continue; }
            if (top.Count > 1) throw new McpError($"В '{PathOf(scheme)}' несколько элементов '{name}': {string.Join(", ", top.Select(t => t.Id))}.");
            var deep = Subtree(scheme).Where(i => i.DisplayName == name && i.Parent?.ItemType.TypeName is ElementsType or "GroupItem" or TabControlElementsType).Take(5).ToList();
            if (deep.Count == 0) throw new McpError($"В '{PathOf(current)}' нет элемента '{name}'.{DidYouMean(name, Subtree(scheme).Where(i => i.Parent?.ItemType.TypeName is ElementsType or "GroupItem" or TabControlElementsType).Select(i => i.DisplayName))}");
            if (deep.Count > 1) throw new McpError($"Элемент '{name}' есть в нескольких панелях: {string.Join("; ", deep.Select(d => d.Id + " " + RelTo(d, current)))}. Укажите путь через /: окно/панель/{name}.");
            current = deep[0];
        }
        return current;
    }

    // ---------- link converter (MasterSCADA.Var.Convertation, JSON of MasterSCADA.Scheme VarConvertation) ----------
    // ConverterType: 0 нет, 1 точечная (таблица), 2 линейная, 3 интервальная (ступенчатая), 4 битовая.
    static readonly Dictionary<string, int> ConverterTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["none"] = 0, ["point"] = 1, ["table"] = 1, ["точечная"] = 1, ["linear"] = 2, ["линейная"] = 2,
        ["interval"] = 3, ["step"] = 3, ["интервальная"] = 3, ["bit"] = 4, ["битовая"] = 4,
    };
    static readonly string[] ConverterNames = { "none", "point", "linear", "interval", "bit" };

    static string ValueText(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.String => v.GetString() ?? "",
        JsonValueKind.True => "True",
        JsonValueKind.False => "False",
        _ => v.GetRawText(),
    };

    static string BuildConversion(JsonElement cv)
    {
        if (cv.ValueKind == JsonValueKind.String)
        {
            var raw = cv.GetString() ?? "";
            try { using var _ = JsonDocument.Parse(raw); } catch (JsonException e) { throw new McpError("converter: строка не JSON: " + e.Message); }
            return raw;
        }
        if (cv.ValueKind != JsonValueKind.Object) throw new McpError("converter: объект {type, map|points, default, format, bit} или JSON-строка.");
        string type = Str(cv, "type") ?? "point";
        if (!ConverterTypes.TryGetValue(type, out var kind)) throw new McpError("converter.type: point, linear, interval, bit или none.");
        var points = new List<(string src, string dst)>();
        if (Has(cv, "map", out var map))
        {
            if (map.ValueKind != JsonValueKind.Object) throw new McpError("converter.map: объект {\"True\": \"АВАРИЯ\", ...}.");
            foreach (var p in map.EnumerateObject()) points.Add((p.Name, ValueText(p.Value)));
        }
        if (Has(cv, "points", out var list))
            foreach (var p in list.EnumerateArray())
            {
                if (p.ValueKind == JsonValueKind.Array && p.GetArrayLength() == 2) points.Add((ValueText(p[0]), ValueText(p[1])));
                else if (p.ValueKind == JsonValueKind.Object && Has(p, "from", out var f) && Has(p, "to", out var t)) points.Add((ValueText(f), ValueText(t)));
                else throw new McpError("converter.points: [[из, в], ...] или [{from, to}, ...].");
            }
        if (kind is 1 or 2 or 3 && points.Count == 0) throw new McpError("converter: задайте map или points.");
        if (kind == 2 && points.Count < 2) throw new McpError("converter linear: нужны две точки, например [[0, 0], [100, 500]].");
        var o = new Dictionary<string, object?>();
        if (Has(cv, "default", out var d)) o["DefaultValue"] = ValueText(d);
        if (Has(cv, "format", out var fmt)) o["ValueFormat"] = ValueText(fmt);
        if (Has(cv, "bit", out var bit) && bit.TryGetInt32(out var b)) o["Bit"] = b;
        o["ConverterType"] = kind;
        if (points.Count > 0)
            o["ConvertationPoints"] = points.Select((p, i) => i == 0
                ? (object)new { SourceValue = p.src, TargetValue = p.dst }
                : new { Index = i, SourceValue = p.src, TargetValue = p.dst }).ToArray();
        return JsonSerializer.Serialize(o, EditorAddin.Json);
    }

    // Where a converter lives: a window connection (View.Connection, value InLink → OutLink) or an object variable
    // (attribute etc.): «Преобразование входящей связи» of the variable itself, applied to the value its ReadValue
    // link brings from the source (a Modbus channel and the like).
    static bool IsVariableHolder(ItemInstance i) =>
        i.ItemType.TypeName != ConnectionType && !i.ItemType.TypeName.StartsWith("MasterSCADA.View.", StringComparison.Ordinal)
        && i.ItemType.GetPropertyType(ConvertationProperty, false) != null;

    static (ItemInstance? source, ItemInstance? target) Ends(ItemInstance holder) => holder.ItemType.TypeName == ConnectionType
        ? (holder.FollowLink("Scheme.InLink", false).FirstOrDefault(), holder.FollowLink("Scheme.OutLink", true).FirstOrDefault())
        : (holder.FollowLink("MasterSCADA.ReadValue", true).FirstOrDefault(), holder);

    static string? SetConversion(ItemInstance connection, JsonElement cv)
    {
        var t = connection.ItemType.GetPropertyType(ConvertationProperty, false)
            ?? throw new McpError($"У '{connection.FullName}' нет конвертера связи (нужна привязка окна или атрибут объекта).");
        if (connection.ItemType.TypeName != ConnectionType && Ends(connection).source == null)
            throw new McpError($"У '{connection.FullName}' нет входящей связи ReadValue. Сначала link type=ReadValue source=<атрибут> target=<канал> (можно сразу с converter).");
        var (json, info) = CheckConversion(connection, BuildConversion(cv));
        connection.SetProperty(t, json, fireEvent: true, explicitProperty: true);
        return ConversionText(connection) + info;
    }

    // ---------- converter values against the link ends (what the editor's converter dialog offers) ----------
    static readonly Lazy<Type?> ConvertationWrap = new(() => AppDomain.CurrentDomain.GetAssemblies()
        .Select(a => a.GetType("MasterSCADA.Scheme.DataModel.VarConvertation.VarConvertationWrap")).FirstOrDefault(x => x != null));

    // Target/source value type and standard values as the editor computes them (e.g. STRING [Stopped|Started], BOOL [False|True]).
    static (string? type, string[] target, string[] source) LinkEnds(ItemInstance connection)
    {
        try
        {
            var t = ConvertationWrap.Value;
            if (t == null) return (null, Array.Empty<string>(), Array.Empty<string>());
            var w = Activator.CreateInstance(t)!;
            t.GetProperty("ConvertationOwner")!.SetValue(w, connection);
            var (src, dst) = Ends(connection);
            t.GetProperty("Source")!.SetValue(w, src);
            t.GetProperty("Target")!.SetValue(w, dst);
            string[] Std(string n)
            {
                try { return (t.GetProperty(n)!.GetValue(w) as System.Collections.IEnumerable)?.Cast<object>().Select(x => x?.ToString() ?? "").ToArray() ?? Array.Empty<string>(); }
                catch { return Array.Empty<string>(); }
            }
            string? type = null;
            try { type = t.GetProperty("TargetType")!.GetValue(w) as string; } catch { }
            return (type, Std("TargetStandardValues"), Std("SourceStandardValues"));
        }
        catch { return (null, Array.Empty<string>(), Array.Empty<string>()); }
    }

    static readonly Regex RgbColor = new(@"^rgba?\(\s*\d{1,3}\s*,\s*\d{1,3}\s*,\s*\d{1,3}\s*(,\s*[0-9.]+\s*)?\)$", RegexOptions.IgnoreCase);
    static bool IsColor(string v)
    {
        if (RgbColor.IsMatch(v.Trim())) return true;
        try { return System.Windows.Media.ColorConverter.ConvertFromString(v.Trim()) != null; } catch { return false; }
    }

    // Checks the values of a converter against the link ends and fixes their case to the standard values.
    // Returns the JSON to store and " | <тип>: <допустимые>" for the response.
    static (string json, string info) CheckConversion(ItemInstance connection, string json)
    {
        var (type, target, source) = LinkEnds(connection);
        var target_ = Ends(connection).target?.DisplayName ?? "параметр";
        bool color = type?.Contains("Color", StringComparison.OrdinalIgnoreCase) == true;
        string Fix(string v, string[] allowed, string what, string? typeName, bool isColor)
        {
            if (allowed.Length > 0)
                return allowed.FirstOrDefault(x => string.Equals(x, v, StringComparison.OrdinalIgnoreCase))
                    ?? throw new McpError($"Конвертер: «{v}» не подходит для {what} ({typeName}). Допустимо: {string.Join(", ", allowed)}.");
            if (isColor && v.Length > 0 && !IsColor(v))
                throw new McpError($"Конвертер: «{v}» — не цвет для {what} ({typeName}). Цвет: rgb(255,228,228), #FFE4E4, имя (Red, Transparent).");
            return v;
        }
        var node = System.Text.Json.Nodes.JsonNode.Parse(json)!.AsObject();
        int kind = node["ConverterType"]?.GetValue<int>() ?? 0;
        if (node["ConvertationPoints"] is System.Text.Json.Nodes.JsonArray pts)
            foreach (var p in pts.OfType<System.Text.Json.Nodes.JsonObject>())
            {
                if (p["TargetValue"]?.GetValue<string>() is { } tv) p["TargetValue"] = Fix(tv, target, $"«{target_}»", type, color);
                if (kind == 1 && p["SourceValue"]?.GetValue<string>() is { } sv) p["SourceValue"] = Fix(sv, source, "сигнала", null, false);
            }
        if (node["DefaultValue"]?.GetValue<string>() is { Length: > 0 } dv) node["DefaultValue"] = Fix(dv, target, $"«{target_}»", type, color);
        var info = type == null ? "" : " | " + type + (target.Length > 0 ? ": " + string.Join("|", target) : "");
        return (node.ToJsonString(EditorAddin.Json), info);
    }

    // Compact form for responses: "point: True→АВАРИЯ, False→НОРМА; default=—".
    static string? ConversionText(ItemInstance i)
    {
        if ((i.ItemType.TypeName != ConnectionType && !IsVariableHolder(i)) || Own(i, ConvertationProperty) is not string s || s.Length == 0) return null;
        try
        {
            using var doc = JsonDocument.Parse(s);
            var r = doc.RootElement;
            int kind = r.TryGetProperty("ConverterType", out var k) && k.TryGetInt32(out var n) ? n : 0;
            var sb = new StringBuilder(kind >= 0 && kind < ConverterNames.Length ? ConverterNames[kind] : kind.ToString(CultureInfo.InvariantCulture));
            if (r.TryGetProperty("ConvertationPoints", out var pts) && pts.ValueKind == JsonValueKind.Array)
                sb.Append(": ").Append(string.Join(", ", pts.EnumerateArray().Select(p =>
                    (p.TryGetProperty("SourceValue", out var a) ? a.GetString() : "") + "→" + (p.TryGetProperty("TargetValue", out var b) ? b.GetString() : ""))));
            if (r.TryGetProperty("DefaultValue", out var d)) sb.Append("; default=").Append(d.GetString());
            if (r.TryGetProperty("ValueFormat", out var f) && f.GetString() is { Length: > 0 } fs) sb.Append("; format=").Append(fs);
            if (r.TryGetProperty("Bit", out var bit)) sb.Append("; bit=").Append(bit.GetRawText());
            return sb.ToString();
        }
        catch (JsonException) { return s.Length > 200 ? s[..200] : s; }
    }

    // A window connection given directly, or the one that delivers a value into element parameter `param`.
    ItemInstance ConnectionFor(ItemInstance item, string? param)
    {
        if (item.ItemType.TypeName == ConnectionType) return item;
        // An object variable (attribute fed from a channel) keeps the converter itself.
        if (!item.ItemType.TypeName.StartsWith("MasterSCADA.View.", StringComparison.Ordinal))
        {
            var v = param != null ? DescendOne(item, param) ?? throw new McpError($"В '{item.FullName}' нет '{param}'.") : item;
            if (IsVariableHolder(v)) return v;
        }
        var parameter = param != null ? ParameterItem(true, item, param) : item;
        var incoming = ConnectionIds(parameter).Select(ById).Where(c => c.FollowLink("Scheme.OutLink", true).Contains(parameter)).ToList();
        if (incoming.Count == 1) return incoming[0];
        if (incoming.Count == 0) throw new McpError($"У '{parameter.FullName}' нет входящей привязки. Сначала bind.");
        throw new McpError($"У '{parameter.FullName}' несколько входящих привязок: {string.Join(", ", incoming.Select(c => c.Id))}. Укажите id привязки.");
    }

    // Parameters of the library window an element is made from that the property grid does not show yet.
    static string[]? UnsetParams(ItemInstance i, string? filter)
    {
        var source = i.FollowFirstLink(CommonLinks.Reference, true);
        var parameters = source?.Childs.FirstOrDefault(c => c.ItemType.TypeName.EndsWith("Parameters"));
        if (parameters == null) return null;
        var shown = Grid(i).list.Select(d => d.DisplayName ?? "").ToHashSet(StringComparer.OrdinalIgnoreCase);
        var own = i.Childs.FirstOrDefault(c => c.ItemType.TypeName.EndsWith("Parameters"))?.Childs.Select(c => c.DisplayName ?? "").ToHashSet() ?? new HashSet<string>();
        var list = parameters.OrderedChilds.Select(p => p.DisplayName ?? "")
            .Where(n => n.Length > 0 && !shown.Contains(n) && !own.Contains(n) && Matches(filter, n)).ToArray();
        return list.Length > 0 ? list : null;
    }

    // ---------- image: a resource in the window's «Медиа» from a file, optionally placed as «Картинка» ----------
    object Image(JsonElement a, List<long> refs, out long id)
    {
        var w = WindowOf(Item(a, "id", refs));
        string file = Str(a, "file") ?? throw new McpError("Не задан file.");
        if (!File.Exists(file)) throw new McpError($"Нет файла '{file}'.");
        var bytes = File.ReadAllBytes(file);
        string ext = Path.GetExtension(file).TrimStart('.').ToLowerInvariant();
        if (ext == "jpeg") ext = "jpg";
        if (ext is not ("svg" or "png" or "jpg" or "bmp" or "gif")) throw new McpError("Формат картинки: svg, png, jpg, bmp, gif.");
        var (width, height) = ext == "svg" ? SvgSize(bytes) : BitmapSize(bytes);
        string name = Str(a, "name") ?? Path.GetFileNameWithoutExtension(file);

        var media = w.Childs.FirstOrDefault(c => c.DisplayName == "Медиа" || c.ItemType.TypeName.EndsWith(".Resources"))
            ?? throw new McpError($"У окна '{w.FullName}' нет узла «Медиа».");
        var res = media.OrderedChilds.FirstOrDefault(c => c.DisplayName == name);
        bool created = res == null;
        // upsert "skip": a picture that is already there stays as it is, and so does the resource it shows.
        if (res != null && UpsertMode(a) == "skip" && Has(a, "place", out var old) && old.ValueKind == JsonValueKind.Object && Str(old, "name") is { } oldName
            && SchemeOf(w).OrderedChilds.FirstOrDefault(c => c.DisplayName == oldName) is { } there)
        {
            id = there.Id;
            return new { resource = new { id = res.Id, name, type = ext, w = width, h = height, bytes = 0, created = false }, element = new { id = there.Id, name = there.DisplayName, path = there.FullName, kept = true } };
        }
        res ??= media.ManagementService.InsertChild(ResolveItemType("View.Resource.Image"), name);
        SetNamed(res, "Resource", bytes);
        SetNamed(res, "Resource.ResourceType", ext);
        SetNamed(res, "Resource.FileName", Path.GetFileName(file));
        // Library SVG resources keep no pixel size (Width/Height 0); raster ones store it.
        if (ext != "svg" && width > 0) SetNamed(res, "Resource.Width", width);
        if (ext != "svg" && height > 0) SetNamed(res, "Resource.Height", height);
        id = res.Id;

        object? element = null;
        if (Has(a, "place", out var pl) && pl.ValueKind != JsonValueKind.False)
        {
            var lib = Has(a, "library", out var lv) ? Item(lv, refs) : ByPath(PictureLibrary);
            string? placeName = pl.ValueKind == JsonValueKind.Object ? Str(pl, "name") : null;
            // upsert: reuse the picture of the same name (its position may have been set by hand: use preserve).
            var reuse = placeName != null && UpsertMode(a) != null ? SchemeOf(w).OrderedChilds.FirstOrDefault(c => c.DisplayName == placeName) : null;
            var el = reuse ?? SchemeOf(w).ManagementService.InsertByCondition(lib)
                ?? throw new McpError($"'{lib.FullName}' нельзя вставить в '{w.FullName}'.");
            if (placeName != null && el != reuse) el.DisplayName = Unique(el.Parent, placeName, el);
            double Pick(string k, double def) => pl.ValueKind == JsonValueKind.Object && Has(pl, k, out var v) && v.TryGetDouble(out var d) ? d : def;
            var set = new Dictionary<string, object?>
            {
                ["Изображение"] = name,
                ["Designer.Layout.X"] = Pick("x", 0), ["Designer.Layout.Y"] = Pick("y", 0),
                ["Designer.Layout.Width"] = Pick("w", width > 0 ? width : 100), ["Designer.Layout.Height"] = Pick("h", height > 0 ? height : 100),
            };
            using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(set, EditorAddin.Json)))
            using (var filtered = reuse != null ? Preserved(doc.RootElement, a) : null)
                SetProps(el, (filtered ?? doc).RootElement, default);
            if (Has(a, "props", out var props) && props.ValueKind == JsonValueKind.Object) SetProps(el, props, default);
            id = el.Id;
            element = new { id = el.Id, name = el.DisplayName, path = el.FullName, updated = reuse != null ? true : (bool?)null };
        }
        return new { resource = new { id = res.Id, name, type = ext, w = width, h = height, bytes = bytes.Length, created }, element };
    }

    static void SetNamed(ItemInstance i, string property, object? value)
    {
        var t = i.ItemType.GetPropertyType(property, false) ?? throw new McpError($"У '{i.FullName}' нет свойства '{property}'.");
        i.SetProperty(t, value, fireEvent: true, explicitProperty: true);
    }

    static (double, double) BitmapSize(byte[] bytes)
    {
        using var ms = new MemoryStream(bytes);
        var dec = Imaging.BitmapDecoder.Create(ms, Imaging.BitmapCreateOptions.None, Imaging.BitmapCacheOption.OnLoad);
        return (dec.Frames[0].PixelWidth, dec.Frames[0].PixelHeight);
    }

    // Root <svg width/height> (px or unitless), else viewBox.
    static (double, double) SvgSize(byte[] bytes)
    {
        var text = Encoding.UTF8.GetString(bytes, 0, Math.Min(bytes.Length, 8192));
        var tag = Regex.Match(text, @"<svg\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        if (!tag.Success) throw new McpError("Файл не похож на SVG: нет тега <svg>.");
        double Attr(string n)
        {
            var m = Regex.Match(tag.Value, n + @"\s*=\s*[""']\s*([0-9.]+)\s*(px)?\s*[""']", RegexOptions.IgnoreCase);
            return m.Success && double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0;
        }
        double w = Attr(@"\swidth"), h = Attr(@"\sheight");
        if (w > 0 && h > 0) return (w, h);
        var vb = Regex.Match(tag.Value, @"viewBox\s*=\s*[""']\s*([-0-9.eE]+)[\s,]+([-0-9.eE]+)[\s,]+([0-9.eE]+)[\s,]+([0-9.eE]+)", RegexOptions.IgnoreCase);
        if (vb.Success) return (double.Parse(vb.Groups[3].Value, CultureInfo.InvariantCulture), double.Parse(vb.Groups[4].Value, CultureInfo.InvariantCulture));
        return (0, 0);
    }
}
