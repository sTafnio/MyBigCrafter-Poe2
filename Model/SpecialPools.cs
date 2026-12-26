using System;
using System.Collections.Generic;
using System.Linq;
using PoeModDataLib.Api;

namespace MyBigCrafter.Model;

/// <summary>One extra explicit pool: mods that need a spawn tag no base has on its own.</summary>
/// <param name="Tag">The RePoE spawn tag. Also saved as <see cref="ModRequirement.Section"/>, so never rename it.</param>
/// <param name="Display">Picker header.</param>
/// <param name="Label">Prefix in condition summaries.</param>
/// <param name="Domain">The mod domain the pool's mods live in.</param>
/// <param name="Applies">Whether an item of this base can gain the tag at all.</param>
public sealed record SpecialPool(string Tag, string Display, string Label, string Domain, Func<BaseInfo, bool> Applies);

/// <summary>
/// Pools an item only gets access to by gaining a tag after it dropped (a socketed Warping rune) or by being made
/// a special way (the Genesis Tree). The base's own tags never match these mods, so the library's per-base query
/// leaves them out; here the pool is what the tag ADDS to a base: weight 0 without it, above 0 with it. The weights
/// themselves still come from the library.
/// </summary>
public static class SpecialPools
{
    // Which item each rune fits comes from the rune's own description in base_items.json.
    private static readonly SpecialPool[] All =
    {
        new("chronomancy", "Chronomancy (Uhtred's Sidereus)", "chronomancy", "item", Class("Boots")),
        new("marksman", "Marksman (Kolr's Hunt)", "marksman", "item", Class("Gloves")),
        new("decay", "Decay (Katla's Gloom)", "decay", "item", Class("Gloves")),
        new("berserking", "Berserking (Vorana's Carnage)", "berserking", "item", Class("Helmet")),
        new("soul", "Soul (Medved's Tending)", "soul", "item", Class("Body Armour")),
        new("destruction", "Destruction (Thrud's Might)", "destruction", "item",
            b => b.Path.StartsWith("Metadata/Items/Weapons/", StringComparison.Ordinal)),
        new("genesis_tree_caster", "Genesis Tree - Caster", "genesis caster", "item", Class("Ring", "Amulet", "Belt")),
        new("genesis_tree_minion", "Genesis Tree - Minion", "genesis minion", "item", Class("Ring", "Amulet", "Belt")),
        new("breach_desecration", "Desecrated - Breach", "breach desecrated", ModFamilies.DesecratedSection, Class("Ring", "Amulet", "Belt")),
    };

    private static Func<BaseInfo, bool> Class(params string[] classes) => b => classes.Contains(b.ItemClass);

    public static SpecialPool Find(string section) =>
        string.IsNullOrEmpty(section) ? null
            : Array.Find(All, p => string.Equals(p.Tag, section, StringComparison.OrdinalIgnoreCase));

    /// <summary>The pools a selection can have. A selection is always within one item class, and every pool applies
    /// to whole classes, so its first base answers for all of them.</summary>
    public static IEnumerable<SpecialPool> For(IReadOnlyList<string> basePaths)
    {
        var b = basePaths is { Count: > 0 } ? PoeModData.Instance.GetBase(basePaths[0]) : null;
        return b == null ? Enumerable.Empty<SpecialPool>() : All.Where(p => p.Applies(b));
    }

    /// <summary>The mods of a generation type the pool adds to a base.</summary>
    public static IReadOnlyList<ModInfo> ModsOn(SpecialPool pool, string basePath, string generationType)
    {
        var data = PoeModData.Instance;
        var b = data.GetBase(basePath);
        if (b == null || !pool.Applies(b)) return Array.Empty<ModInfo>();

        var own = new HashSet<string>(b.Tags, StringComparer.Ordinal);
        var tagged = new HashSet<string>(own, StringComparer.Ordinal) { pool.Tag };
        return Candidates(pool, generationType)
            .Where(m => data.SpawnWeight(m.Id, own) == 0 && data.SpawnWeight(m.Id, tagged) > 0)
            .ToList();
    }

    // Every mod naming the pool's tag. Memoized (static game data, once the library is ready): a whole-class
    // selection asks once per base, and the library rebuilds its full mod list on each call.
    private static readonly Dictionary<(string Tag, string Gen), List<ModInfo>> CandidateCache = new();

    private static List<ModInfo> Candidates(SpecialPool pool, string generationType)
    {
        var key = (pool.Tag, generationType);
        if (CandidateCache.TryGetValue(key, out var cached)) return cached;
        var mods = PoeModData.Instance.ModsOfGenerationType(generationType, pool.Domain)
            .Where(m => m.SpawnWeights.Any(w => w.Tag == pool.Tag)).ToList();
        if (PoeModData.Instance.IsReady) CandidateCache[key] = mods;
        return mods;
    }
}
