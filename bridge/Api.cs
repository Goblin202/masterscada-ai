using System.IO;
using System.Text;
using InSAT.Framework.Core.Common;
using InSAT.Framework.Core.DataModel.Instances;

namespace MasterScadaMcp;

// Helpers visible to editor_script code ("using static MasterScadaMcp.Api" in the prelude), so scripts do not
// rediscover the editor API by reflection: Item(id), Item("путь"), it.Get("prop"), it.Set("prop", v), ReadText(file).
public static class Api
{
    [ThreadStatic] static ProjectInstance? current;
    internal static void Use(ProjectInstance? project) => current = project;
    static ProjectInstance P => current ?? throw new InvalidOperationException("Проект не задан.");

    public static ItemInstance Item(long id) =>
        (id > 0 ? P.ItemById(id, RequestMode.WaitRequest, false) : null) ?? throw new ArgumentException($"Нет элемента с id {id}.");

    public static ItemInstance Item(string path)
    {
        if (long.TryParse(path, out var id)) return Item(id);
        ItemInstance? found = null;
        try { found = P.FindItemInstanceByFullPath(path); } catch { }
        return found ?? P.GetAllItems().FirstOrDefault(i => i.FullName == path) ?? throw new ArgumentException($"Нет элемента '{path}'.");
    }

    public static IEnumerable<ItemInstance> Kids(this ItemInstance i) => i.OrderedChilds;

    // Extension methods are not bound on `dynamic`: declare variables as ItemInstance (not var from dynamic code).
    /// <summary>Direct child by display name, or null.</summary>
    public static ItemInstance? Kid(this ItemInstance i, string name) => i.OrderedChilds.FirstOrDefault(c => c.DisplayName == name);

    /// <summary>Descendant by relative path "ВУ.Пуск" (names may contain dots).</summary>
    public static ItemInstance? At(this ItemInstance i, string relativePath)
    {
        foreach (var c in i.OrderedChilds)
        {
            var n = c.DisplayName ?? "";
            if (n.Length == 0) continue;
            if (n == relativePath) return c;
            if (relativePath.Length > n.Length + 1 && relativePath[n.Length] == '.' && relativePath.StartsWith(n, StringComparison.Ordinal) && c.At(relativePath[(n.Length + 1)..]) is { } r) return r;
        }
        return null;
    }

    /// <summary>All descendants (root excluded), depth first.</summary>
    public static IEnumerable<ItemInstance> All(this ItemInstance i)
    {
        foreach (var c in i.OrderedChilds) { yield return c; foreach (var d in c.All()) yield return d; }
    }

    /// <summary>Property grid as the editor shows it: "Категория | Подпись [тех.имя] = значение" (filter — substring).</summary>
    public static List<string> Props(this ItemInstance i, string? filter = null)
    {
        var po = i.Properties?.PropertiesPresenterObject;
        var list = new List<string>();
        if (po == null) return list;
        foreach (System.ComponentModel.PropertyDescriptor d in po.GetProperties(null))
        {
            var line = $"{d.Category} | {d.DisplayName} [{d.Name}]";
            if (filter != null && !line.Contains(filter, StringComparison.OrdinalIgnoreCase)) continue;
            object? v;
            try { v = d.GetValue(po.GetPropertyOwner(d)); } catch (Exception e) { v = "<" + e.GetBaseException().Message + ">"; }
            list.Add(line + " = " + v);
        }
        return list;
    }

    /// <summary>Set a property by its label in the property grid (as editor_edit set does).</summary>
    public static void SetProp(this ItemInstance i, string label, object? value)
    {
        var po = i.Properties?.PropertiesPresenterObject ?? throw new ArgumentException($"У '{i.FullName}' нет панели свойств.");
        foreach (System.ComponentModel.PropertyDescriptor d in po.GetProperties(null))
            if (string.Equals(d.DisplayName, label, StringComparison.OrdinalIgnoreCase) || d.Name == label || d.Name.EndsWith("_" + label, StringComparison.Ordinal))
            {
                d.SetValue(po.GetPropertyOwner(d), value);
                return;
            }
        throw new ArgumentException($"У '{i.FullName}' нет свойства '{label}'.");
    }

    public static object? Get(this ItemInstance i, string property)
    {
        var t = i.ItemType.GetPropertyType(property, false) ?? throw new ArgumentException($"У '{i.FullName}' нет свойства '{property}'.");
        return i.GetPropertyValue(t);
    }

    public static void Set(this ItemInstance i, string property, object? value)
    {
        var t = i.ItemType.GetPropertyType(property, false) ?? throw new ArgumentException($"У '{i.FullName}' нет свойства '{property}'.");
        i.SetProperty(t, value);
    }

    /// <summary>UTF-8 text file with line ends normalized to \r\n (as MasterSCADA stores ST code).</summary>
    public static string ReadText(string file) => Crlf(File.ReadAllText(file, Encoding.UTF8));

    public static string Crlf(string s) => s.Replace("\r\n", "\n").Replace("\r", "\n").Replace("\n", "\r\n");
}
