using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using ExileCore2.PoEMemory.Components;
using ItemFilterLibrary;
using PoeModDataLib.Api;

namespace MyBigCrafter.Data;

/// <summary>A skill a live item grants: the gem's metadata path (the same string RePoE lists in a base's
/// skills_granted) and the level the item grants it at.</summary>
public sealed record GrantedSkill(string GemPath, int Level);

/// <summary>
/// Granted skills on live items and the options a selection can roll. Absent, Portent and Lament Amulets
/// roll ONE persistent spirit skill when the item is created - it is not a mod (the Mods component keeps it
/// in a separate GrantedSkills entity list, so ItemFilterLibrary's mod lists never see it) and no currency
/// rerolls it, so the crafter treats it as part of item selection rather than as something to craft.
/// Reads go through the item's entity; call from Tick paths (like ItemData itself), never from Render.
/// </summary>
public static class GrantedSkills
{
    private static readonly IReadOnlyList<GrantedSkill> None = Array.Empty<GrantedSkill>();

    // One read per ItemData: an item is evaluated by several leaves and matchers per pass, and each read
    // walks game memory. ItemData instances are rebuilt on every read, so the cache follows their lifetime.
    private static readonly ConditionalWeakTable<ItemData, IReadOnlyList<GrantedSkill>> Cache = new();

    /// <summary>The skills the item grants (usually none or one). Empty when unreadable.</summary>
    public static IReadOnlyList<GrantedSkill> Of(ItemData item) =>
        item == null ? None : Cache.GetValue(item, Read);

    /// <summary>The item's (first) granted skill, or null.</summary>
    public static GrantedSkill First(ItemData item)
    {
        var all = Of(item);
        return all.Count > 0 ? all[0] : null;
    }

    private static IReadOnlyList<GrantedSkill> Read(ItemData item)
    {
        try
        {
            var granted = item.Entity?.GetComponent<Mods>()?.GrantedSkills;
            if (granted == null || granted.Count == 0) return None;
            var result = new List<GrantedSkill>(granted.Count);
            foreach (var gem in granted)
            {
                var path = gem?.Path;
                if (string.IsNullOrEmpty(path)) continue;
                var level = 0;
                try { level = gem.GetComponent<SkillGem>()?.Level ?? 0; } catch { /* level stays unknown */ }
                result.Add(new GrantedSkill(path, level));
            }
            return result.Count == 0 ? None : result;
        }
        catch
        {
            return None;
        }
    }

    /// <summary>Display name for a gem path via the library; falls back to the path's last segment.</summary>
    public static string NameOf(string gemPath)
    {
        if (string.IsNullOrEmpty(gemPath)) return "";
        var name = PoeModData.Instance.SkillName(gemPath);
        if (!string.IsNullOrEmpty(name)) return name;
        var slash = gemPath.LastIndexOf('/');
        return slash >= 0 ? gemPath[(slash + 1)..] : gemPath;
    }

    /// <summary>True if the base can roll one of several skills (Absent/Portent/Lament), as opposed to none
    /// (most bases) or a fixed one (wands, staves).</summary>
    public static bool IsVariantBase(string basePath) =>
        PoeModData.Instance.GrantedSkillOptions(basePath).Count > 1;

    /// <summary>The granted-skill options across a selection's bases, in data order, deduped by gem path.
    /// With <paramref name="variantOnly"/> only bases that roll one of SEVERAL contribute - the fixed skill of
    /// a wand is not a selection axis.</summary>
    public static List<GrantedSkillOption> OptionsFor(IReadOnlyList<string> basePaths, bool variantOnly)
    {
        var result = new List<GrantedSkillOption>();
        if (basePaths == null) return result;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var data = PoeModData.Instance;
        foreach (var path in basePaths)
        {
            var opts = data.GrantedSkillOptions(path);
            if (opts.Count == 0 || (variantOnly && opts.Count < 2)) continue;
            foreach (var o in opts)
                if (seen.Add(o.GemPath)) result.Add(o);
        }
        return result;
    }

    /// <summary>Option display names for the selection (Check-leaf combo): every base's skills, so a fixed-skill
    /// base is testable too.</summary>
    public static string[] OptionNames(IReadOnlyList<string> basePaths) =>
        OptionsFor(basePaths, variantOnly: false).Select(o => o.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    /// <summary>True if the item grants a skill whose gem path is in <paramref name="gemPaths"/>.</summary>
    public static bool HasAny(ItemData item, IReadOnlyCollection<string> gemPaths)
    {
        if (gemPaths == null || gemPaths.Count == 0) return false;
        foreach (var g in Of(item))
            foreach (var p in gemPaths)
                if (string.Equals(p, g.GemPath, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }
}
