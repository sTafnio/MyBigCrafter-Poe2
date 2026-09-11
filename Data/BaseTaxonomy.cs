using System;
using System.Collections.Generic;
using System.Linq;
using PoeModDataLib.Api;

namespace MyBigCrafter.Data;

/// <summary>
/// Organises PoeModDataLib bases into the crafter's Category / Class taxonomy. A light cache over the
/// library's already-indexed bases, built once it's ready. No game-data of its own, just grouping.
/// </summary>
public static class BaseTaxonomy
{
    private static readonly HashSet<string> GearRoots = new(StringComparer.OrdinalIgnoreCase)
    {
        "Rings", "Amulets", "Belts", "Armours", "Weapons", "Quivers", "Flasks", "Jewels", "Maps",
    };

    private const string ItemsPrefix = "Metadata/Items/";

    // Item classes that live under gear paths but are never craftable equipment (engine placeholders).
    private static readonly HashSet<string> HiddenClasses = new(StringComparer.OrdinalIgnoreCase) { "HiddenItem" };

    private static readonly string[] CategoryOrder =
        { "One-Handed Weapons", "Two-Handed Weapons", "Armour", "Off-hand", "Jewellery", "Jewels", "Flasks", "Waystones", "Other" };

    private static bool _built;
    private static Dictionary<string, List<BaseInfo>> _byClass = new();
    private static Dictionary<string, string> _categoryByClass = new();
    private static List<string> _categories = new();
    private static Dictionary<string, BaseInfo> _byPath = new();

    /// <summary>True once the library is ready (the taxonomy builds lazily on first access after that).</summary>
    public static bool IsReady => PoeModData.Instance.IsReady;

    private static void EnsureBuilt()
    {
        if (_built) return;
        var data = PoeModData.Instance;
        if (!data.IsReady) return;

        var byClass = new Dictionary<string, List<BaseInfo>>(StringComparer.Ordinal);
        foreach (var cls in data.ItemClasses())
            foreach (var b in data.BasesOfClass(cls))
            {
                if (string.IsNullOrEmpty(b.Path) || !b.Path.StartsWith(ItemsPrefix, StringComparison.Ordinal)) continue;
                if (!IsGear(b.Path) || string.IsNullOrWhiteSpace(b.Name)) continue;
                // The PoE2 export still lists bases GGG never released (or retired); keep the live ones.
                if (!string.Equals(b.ReleaseState, "released", StringComparison.OrdinalIgnoreCase)) continue;
                if (string.IsNullOrWhiteSpace(b.ItemClass) || HiddenClasses.Contains(b.ItemClass)) continue;
                if (!byClass.TryGetValue(b.ItemClass, out var list)) byClass[b.ItemClass] = list = new List<BaseInfo>();
                list.Add(b);
            }

        foreach (var l in byClass.Values)
            l.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));

        _byClass = byClass;
        _categoryByClass = byClass.ToDictionary(
            kv => kv.Key,
            kv => kv.Value.Count > 0 ? CategoryFromPath(kv.Value[0].Path) : "Other",
            StringComparer.Ordinal);
        _categories = _categoryByClass.Values.Distinct()
            .OrderBy(c => { var i = Array.IndexOf(CategoryOrder, c); return i < 0 ? int.MaxValue : i; })
            .ToList();
        _byPath = new Dictionary<string, BaseInfo>(StringComparer.Ordinal);
        foreach (var l in byClass.Values)
            foreach (var b in l)
                _byPath[b.Path] = b;

        _built = true;
    }

    public static IReadOnlyList<string> Categories { get { EnsureBuilt(); return _categories; } }

    public static IEnumerable<string> ClassesInCategory(string category)
    {
        EnsureBuilt();
        return _byClass.Keys
            .Where(c => _categoryByClass.TryGetValue(c, out var cat) && cat == category)
            .OrderBy(c => c, StringComparer.OrdinalIgnoreCase);
    }

    public static string CategoryOfClass(string itemClass)
    {
        EnsureBuilt();
        return itemClass != null && _categoryByClass.TryGetValue(itemClass, out var cat) ? cat : "Other";
    }

    public static IReadOnlyList<BaseInfo> BasesOf(string itemClass)
    {
        EnsureBuilt();
        return itemClass != null && _byClass.TryGetValue(itemClass, out var l) ? l : (IReadOnlyList<BaseInfo>)Array.Empty<BaseInfo>();
    }

    public static BaseInfo FindBase(string path)
    {
        EnsureBuilt();
        return path != null && _byPath.TryGetValue(path, out var b) ? b : null;
    }

    public static bool HasClass(string itemClass)
    {
        EnsureBuilt();
        return itemClass != null && _byClass.ContainsKey(itemClass);
    }

    /// <summary>Every base the craft's selection spans, for library mod queries: the selected bases, else all
    /// bases of the class (subtype-filtered). Mod pools must be unioned over ALL of these - bases of one class
    /// can differ in eligibility-relevant tags, so no single base can represent a selection.</summary>
    public static IReadOnlyList<string> SelectionBases(string itemClass, string subtype, IReadOnlyCollection<string> basePaths)
    {
        if (basePaths != null && basePaths.Count > 0) return basePaths.ToList();
        var filter = subtype ?? "";
        var result = new List<string>();
        foreach (var b in BasesOf(itemClass))
            if (filter.Length == 0 || b.Tags.Contains(filter))
                result.Add(b.Path);
        return result;
    }

    private static bool IsGear(string path)
    {
        var rest = path.AsSpan(ItemsPrefix.Length);
        var slash = rest.IndexOf('/');
        if (slash <= 0) return false;
        return GearRoots.Contains(rest[..slash].ToString());
    }

    private static string CategoryFromPath(string path)
    {
        var parts = path.Substring(ItemsPrefix.Length).Split('/');
        var root = parts.Length > 0 ? parts[0] : "";
        var sub = parts.Length > 1 ? parts[1] : "";
        return root switch
        {
            "Weapons" when sub == "OneHandWeapons" => "One-Handed Weapons",
            "Weapons" when sub == "TwoHandWeapons" => "Two-Handed Weapons",
            "Weapons" => "Weapons",
            "Armours" when sub is "Shields" or "Focii" or "Bucklers" => "Off-hand",
            "Armours" => "Armour",
            "Quivers" => "Off-hand",
            "Rings" or "Amulets" or "Belts" => "Jewellery",
            "Jewels" => "Jewels",
            "Flasks" => "Flasks",
            "Maps" => "Waystones",
            _ => "Other",
        };
    }
}
