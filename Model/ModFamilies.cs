using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using PoeModDataLib.Api;

namespace MyBigCrafter.Model;

/// <summary>
/// View helpers over PoeModDataLib's mod families, for the picker and condition editor. The library answers
/// per-base; the crafter's selection spans one or more bases (specific picks, or every base of the class/
/// subtype), and bases of one class can differ in eligibility-relevant tags - so every query here takes the
/// base LIST and unions the per-base answers. It holds no eligibility logic of its own (the library is the
/// single source of truth).
/// </summary>
public static class ModFamilies
{
    /// <summary>The base's own explicit pool (the mod domain of the base: item / flask / misc / area).</summary>
    public const string RegularSection = "";

    /// <summary>PoE2's abyssal (desecrated) explicit pool: RePoE mod domain "desecrated", resolved against the
    /// same base tags. Its mods show on items as ordinary explicit mods, but form their own tier ladders.</summary>
    public const string DesecratedSection = "desecrated";

    // crafter AffixType -> RePoE generation_type (the spawn-weighted pools).
    public static string AffixToGen(string affix) => affix switch
    {
        "Prefix" => "prefix",
        "Suffix" => "suffix",
        _ => null,
    };

    /// <summary>Eligible families across the selection's bases for a crafter affix in one section (regular or
    /// desecrated): the union of every base's per-base pool, tier ladders merged.</summary>
    public static IReadOnlyList<ModFamily> For(IReadOnlyList<string> basePaths, string affix, string section = RegularSection)
    {
        if (basePaths == null || basePaths.Count == 0) return Array.Empty<ModFamily>();
        if (basePaths.Count == 1) return ForSingle(basePaths[0], affix, section);
        return Unioned("for|" + affix + "|" + (section ?? ""), basePaths, p => ForSingle(p, affix, section));
    }

    private static IReadOnlyList<ModFamily> ForSingle(string basePath, string affix, string section)
    {
        var gen = AffixToGen(affix);
        if (gen == null || string.IsNullOrEmpty(basePath)) return Array.Empty<ModFamily>();
        return PoeModData.Instance.ModFamiliesFor(basePath, gen, EmptyToNull(section));
    }

    // Merged multi-base results, memoized (static game data; the picker re-queries every frame, and a merge
    // runs the per-base library projection once per base). Only populated once the library is ready, so a
    // query answered empty mid-load can't stick.
    private static readonly Dictionary<string, IReadOnlyList<ModFamily>> UnionCache = new(StringComparer.Ordinal);

    private static IReadOnlyList<ModFamily> Unioned(string kind, IReadOnlyList<string> basePaths,
        Func<string, IReadOnlyList<ModFamily>> perBase)
    {
        var key = kind + "\n" + string.Join(";", basePaths);
        if (UnionCache.TryGetValue(key, out var cached)) return cached;

        var merged = MergeFamilies(basePaths.Select(perBase));
        if (PoeModData.Instance.IsReady) UnionCache[key] = merged;
        return merged;
    }

    /// <summary>Union of per-base family lists. Families are matched across bases by the same identity the
    /// crafter matches requirements with (group + stat signature); a family present on several bases has
    /// its tier ladders merged (union by mod id, then the library's own (level, text) dedup), so a tier only
    /// one base can roll still shows.</summary>
    private static IReadOnlyList<ModFamily> MergeFamilies(IEnumerable<IReadOnlyList<ModFamily>> perBase)
    {
        var byKey = new Dictionary<string, (ModFamily First, Dictionary<string, ModTierRow> Rows)>(StringComparer.Ordinal);
        foreach (var families in perBase)
            foreach (var f in families)
            {
                var key = f.Group + "|" + StatSig(f);
                if (!byKey.TryGetValue(key, out var acc))
                    byKey[key] = acc = (f, new Dictionary<string, ModTierRow>(StringComparer.Ordinal));
                foreach (var t in f.Tiers) acc.Rows.TryAdd(t.ModId, t);
            }

        var result = new List<ModFamily>(byKey.Count);
        foreach (var (first, rows) in byKey.Values)
        {
            var tiers = rows.Values
                .OrderByDescending(t => t.RequiredLevel)
                .GroupBy(t => (t.RequiredLevel, t.Text ?? ""))
                .Select(g => g.First())
                .Select((t, i) => new ModTierRow(i + 1, t.ModId, t.Name, t.RequiredLevel, 0, 0, t.Text))
                .ToList();
            result.Add(new ModFamily(first.Group, first.Display, tiers));
        }
        result.Sort(ByDisplay);
        return result;
    }

    /// <summary>The selection's implicit modifiers (union across its bases), grouped into families.</summary>
    public static IReadOnlyList<ModFamily> Implicits(IReadOnlyList<string> basePaths) =>
        basePaths == null || basePaths.Count == 0 ? Array.Empty<ModFamily>()
        : basePaths.Count == 1 ? GroupToFamilies(PoeModData.Instance.ImplicitMods(basePaths[0]))
        : Unioned("implicit", basePaths, p => GroupToFamilies(PoeModData.Instance.ImplicitMods(p)));

    private static List<ModFamily> GroupToFamilies(IReadOnlyList<ModInfo> mods) =>
        mods.Where(m => m != null).GroupBy(FamilyKey).Select(g =>
        {
            var ordered = g.OrderByDescending(m => m.RequiredLevel).ToList();
            var tiers = ordered.Select((m, i) =>
                new ModTierRow(i + 1, m.Id, m.Name, m.RequiredLevel, 0, 0, m.Text)).ToList();
            return new ModFamily(ordered[0].Groups.Count > 0 ? ordered[0].Groups[0] : "", Strip(ordered[0].Text), tiers);
        }).OrderBy(f => f.Display, StringComparer.OrdinalIgnoreCase).ToList();

    private static Comparison<ModFamily> ByDisplay =>
        (a, b) => string.Compare(a.Display, b.Display, StringComparison.OrdinalIgnoreCase);

    private static string FamilyKey(ModInfo m)
    {
        var c = PoeModData.Instance.ClassifyMod(m.Id);
        return (c?.Group ?? "") + "|" + (c?.StatSig ?? "");
    }

    public static string StatSig(ModFamily f) =>
        f.Tiers.Count > 0 ? PoeModData.Instance.ClassifyMod(f.Tiers[0].ModId)?.StatSig ?? "" : "";

    /// <summary>Value range(s) of a mod for display (e.g. "175-189 / 16-17"); variable stats joined with " / ".</summary>
    public static string RangeOf(string modId)
    {
        var m = PoeModData.Instance.GetMod(modId);
        if (m == null || m.Stats.Count == 0) return "";
        var shown = m.Stats.Where(s => s.Min != s.Max || s.Max != 0)
            .Select(s => s.Min == s.Max ? s.Max.ToString() : $"{s.Min}-{s.Max}").ToList();
        if (shown.Count == 0) shown.Add(m.Stats[0].Max.ToString());
        return string.Join(" / ", shown);
    }

    /// <summary>Best-tier value range for the picker's "Best T1" column.</summary>
    public static string BestRange(ModFamily f) => f.Tiers.Count > 0 ? RangeOf(f.Tiers[0].ModId) : "";

    /// <summary>Build a requirement from a picked family + tier + section context (tier 0 = any).</summary>
    public static ModRequirement ToRequirement(ModFamily f, int tier, string affix, ModCategory category,
        string domain, string section) => new()
    {
        Group = f.Group,
        AffixType = affix,
        StatSig = StatSig(f),
        Domain = domain ?? "Item",
        Label = f.Display,
        Category = category,
        MustHave = true,
        Tier = tier,
        Section = section ?? RegularSection,
    };

    // --- tier matching (requirement evaluation) ---

    /// <summary>Tier (1 = best) of a live item's mod within its family on a base, ranked inside the mod's own
    /// domain pool by the library. Null = the mod has no tier ladder here.</summary>
    public static int? TierOn(string basePath, string modId) => PoeModData.Instance.TierOf(basePath, modId)?.Tier;

    // --- value sliders (condition editor) ---

    /// <summary>The ordered mod-id pool a requirement can roll within (tier-bounded), for value-range sliders.</summary>
    public static List<string> TierPool(ModRequirement req, IReadOnlyList<string> basePaths)
    {
        var fam = req.Category == ModCategory.Implicit
            ? Implicits(basePaths).FirstOrDefault(f => Match(f, req))
            : For(basePaths, req.AffixType, req.Section).FirstOrDefault(f => Match(f, req));
        var ids = fam?.Tiers.Select(t => t.ModId).ToList() ?? new List<string>();
        if (req.Tier > 0 && req.Tier < ids.Count) ids = ids.GetRange(0, req.Tier);
        return ids;
    }

    private static bool Match(ModFamily f, ModRequirement req) =>
        string.Equals(f.Group, req.Group, StringComparison.OrdinalIgnoreCase) &&
        (string.IsNullOrEmpty(req.StatSig) || StatSig(f) == req.StatSig);

    public sealed record ValueAxis(int Index, string Label, int Min, int Max);

    public static int ValueCount(IReadOnlyList<string> poolModIds) =>
        poolModIds.Count == 0 ? 0 : PoeModData.Instance.GetMod(poolModIds[0])?.Stats.Count ?? 0;

    /// <summary>Per-VARIABLE-value axes (label + span across the pool) for the sliders.</summary>
    public static List<ValueAxis> Axes(IReadOnlyList<string> poolModIds)
    {
        var data = PoeModData.Instance;
        var mods = poolModIds.Select(data.GetMod).Where(m => m != null).ToList();
        var axes = new List<ValueAxis>();
        if (mods.Count == 0) return axes;

        var n = mods[0].Stats.Count;
        for (var i = 0; i < n; i++)
        {
            int lo = int.MaxValue, hi = int.MinValue;
            var variable = false;
            int? seen = null;
            foreach (var m in mods)
            {
                if (i >= m.Stats.Count) continue;
                var s = m.Stats[i];
                lo = Math.Min(lo, s.Min);
                hi = Math.Max(hi, s.Max);
                if (s.Min != s.Max) variable = true;
                else if (seen == null) seen = s.Max;
                else if (seen != s.Max) variable = true;
            }
            if (lo == int.MaxValue) { lo = 0; hi = 0; }
            if (!variable) continue;   // flag / unused values aren't worth a bound
            var id = mods[0].Stats[i].Id;
            var label = Strip(data.TranslateStat(id, hi));
            axes.Add(new ValueAxis(i, string.IsNullOrEmpty(label) ? Humanize(id) : label, lo, hi));
        }
        return axes;
    }

    private static readonly Regex RollRun =
        new(@"\(?[-+]?\d+(?:\.\d+)?(?:-[-+]?\d+(?:\.\d+)?)?\)?", RegexOptions.Compiled);

    private static string Strip(string s) =>
        string.IsNullOrEmpty(s) ? "" : RollRun.Replace(s, "#").Replace("\n", " / ").Trim();

    private static string EmptyToNull(string s) => string.IsNullOrEmpty(s) ? null : s;

    private static string Humanize(string statKey)
    {
        if (string.IsNullOrEmpty(statKey)) return "(stat)";
        var s = statKey.Replace("_", " ").Replace("+", "").Trim();
        s = Regex.Replace(s, @"\s+", " ");
        return CultureInfo.InvariantCulture.TextInfo.ToTitleCase(s);
    }
}
