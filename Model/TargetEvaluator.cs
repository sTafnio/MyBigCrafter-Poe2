using System;
using System.Collections.Generic;
using System.Linq;
using ExileCore2.PoEMemory.Components;
using ExileCore2.PoEMemory.MemoryObjects;
using ItemFilterLibrary;
using PoeModDataLib.Api;

namespace MyBigCrafter.Model;

/// <summary>Evaluates a <see cref="ModRequirement"/> (Yes/No presence + tier/value bound) against a live item,
/// classifying the item's mods through PoeModDataLib.</summary>
public static class TargetEvaluator
{
    /// <summary>True if the item has the required mod. Used by CHECK nodes: explicit requirements search the
    /// explicit list (regular, desecrated and fractured mods all live there); fractured requirements (item
    /// selection's "fractured" toggle) only the fractured ones; implicits search the implicit lists.</summary>
    public static bool SatisfiedForCheck(ModRequirement req, ItemData item)
    {
        if (req == null || item?.ModsInfo == null) return false;
        var m = item.ModsInfo;
        var present = req.Category switch
        {
            ModCategory.Implicit => AnyMatch(req, m.ImplicitMods, item) || AnyMatch(req, m.CorruptionImplicitMods, item),
            ModCategory.Fractured => AnyMatch(req, FracturedMods(item), item),
            _ => AnyMatch(req, m.ExplicitMods, item),
        };
        return req.MustHave ? present : !present;
    }

    // The Mods component keeps PoE1's field order: Identified (bool) @+0x90, the fractured-mod count (byte) @+0x92,
    // ItemRarity (int) @+0x94 - mapped live in Dec 2026 on a fractured crossbow against ten unfractured items.
    // ExileCore2's own ModsStruct.FracturedModsCount reads the wrong offset (0 on the fractured item, 40 on some
    // magic jewellery), and PoE2's ItemFilterLibrary has no fractured members at all, so the byte is read here.
    private const int IdentifiedOffset = 0x90, FracturedCountOffset = 0x92, RarityOffset = 0x94;

    /// <summary>How many of the item's explicit mods are fractured. The game stores only this count, no per-mod
    /// flag. The read is trusted only while its neighbours still match what the core reports (Identified and
    /// ItemRarity) and it fits the explicit list: if a game patch shifts the layout this answers 0 - "not
    /// fractured" - instead of garbage. 0 when unreadable.</summary>
    public static int FracturedCount(ItemData item)
    {
        try
        {
            var explicits = item?.ModsInfo?.ExplicitMods?.Count ?? 0;
            var mods = item?.Entity?.GetComponent<Mods>();
            if (explicits == 0 || mods == null || mods.Address == 0) return 0;

            var b = mods.M.ReadBytes(mods.Address + IdentifiedOffset, RarityOffset - IdentifiedOffset + 4);
            if (b == null || b.Length < 8) return 0;
            if (b[0] != (mods.Identified ? 1 : 0)) return 0;
            if (BitConverter.ToInt32(b, RarityOffset - IdentifiedOffset) != (int)mods.ItemRarity) return 0;

            int count = b[FracturedCountOffset - IdentifiedOffset];
            return count <= explicits ? count : 0;
        }
        catch { return 0; }
    }

    /// <summary>The item's fractured mods: the first <see cref="FracturedCount"/> entries of its explicit list.
    /// Fracturing moves the mod to the top of the list (PoE1's ItemFilterLibrary relies on the same layout);
    /// confirmed on six fractured items against their tooltips in Dec 2026.
    public static IEnumerable<ItemMod> FracturedMods(ItemData item)
    {
        var n = FracturedCount(item);
        var explicits = item?.ModsInfo?.ExplicitMods;
        return n <= 0 || explicits == null ? Array.Empty<ItemMod>() : explicits.Take(n);
    }

    /// <summary>Counts the item's explicit mods (optionally one affix side only) that match at least one
    /// requirement of a mod set - or, with <paramref name="invert"/>, match NONE of them ("junk" counting).
    /// Each item mod counts once no matter how many set entries it satisfies (hybrids can't double-count), and
    /// an entry's tier / min-roll bounds must be met for it to count. Used by Set condition leaves.</summary>
    public static int CountInSet(IReadOnlyList<ModRequirement> reqs, ItemData item, SetScope scope, bool invert)
    {
        if (item?.ModsInfo?.ExplicitMods == null) return 0;
        var count = 0;
        foreach (var mod in item.ModsInfo.ExplicitMods)
        {
            var key = mod?.ModRecord?.Key;
            if (string.IsNullOrEmpty(key)) continue;

            if (scope != SetScope.Mods)
            {
                var gen = PoeModData.Instance.ClassifyMod(key)?.GenerationType;
                if (gen != (scope == SetScope.Prefixes ? "prefix" : "suffix")) continue;
            }

            var vals = ValuesOf(mod);
            var matched = false;
            if (reqs != null)
                foreach (var req in reqs)
                    if (req != null && MatchesKey(req, key, vals, item.Path)) { matched = true; break; }

            if (matched != invert) count++;
        }
        return count;
    }

    private static bool AnyMatch(ModRequirement req, IEnumerable<ItemMod> modList, ItemData item)
    {
        if (modList == null) return false;
        foreach (var mod in modList)
            if (mod != null && MatchesKey(req, mod.ModRecord?.Key, ValuesOf(mod), item.Path)) return true;
        return false;
    }

    private static int[] ValuesOf(ItemMod mod)
    {
        try { return mod?.Values?.ToArray() ?? Array.Empty<int>(); }
        catch { return Array.Empty<int>(); }
    }

    private static bool MatchesKey(ModRequirement req, string key, int[] values, string basePath)
    {
        if (string.IsNullOrEmpty(key)) return false;

        var data = PoeModData.Instance;
        var cls = data.ClassifyMod(key);
        if (cls == null) return false;
        if (!string.Equals(cls.Group, req.Group, StringComparison.OrdinalIgnoreCase)) return false;
        // Affix guard for the spawn-weighted pools (a stat can be both a prefix and a suffix). Implicits
        // ("Unique") are already pinned by the Category routing, so group+statSig is enough there.
        if (req.AffixType is "Prefix" or "Suffix" && !AffixMatches(cls.GenerationType, req.AffixType)) return false;
        if (!string.IsNullOrEmpty(req.StatSig) && cls.StatSig != req.StatSig) return false;

        // The regular and desecrated pools share groups and stats but are separate ladders - a requirement
        // from one section must match a mod of that section.
        var special = req.Category is ModCategory.Explicit or ModCategory.Fractured ? SpecialPools.Find(req.Section) : null;
        int? poolTier = null;
        if (special != null)
        {
            // Also proves membership: these ladders often share group + stats with a regular one.
            poolTier = ModFamilies.TierInPool(basePath, key, req.AffixType, req.Section);
            if (poolTier == null) return false;
        }
        else if (req.Category is ModCategory.Explicit or ModCategory.Fractured)
        {
            var desecrated = string.Equals(cls.Domain, ModFamilies.DesecratedSection, StringComparison.OrdinalIgnoreCase);
            var wantDesecrated = string.Equals(req.Section, ModFamilies.DesecratedSection, StringComparison.OrdinalIgnoreCase);
            if (desecrated != wantDesecrated) return false;
        }

        if (req.Tier > 0)
        {
            var tier = special != null ? poolTier : ModFamilies.TierOn(basePath, key);
            if (tier == null || tier > req.Tier) return false;   // not at the required tier (or better)
        }

        // per-value minimum bounds (hybrid mods roll several values, in the family's stat order)
        var bounds = req.MinValues;
        if (bounds != null)
            for (var i = 0; i < bounds.Count; i++)
            {
                if (!bounds[i].HasValue) continue;
                if (i >= values.Length || values[i] < bounds[i].Value) return false;
            }

        return true;
    }

    // crafter AffixType <-> RePoE generation_type.
    private static bool AffixMatches(string repoeGen, string affix) => affix switch
    {
        "Prefix" => repoeGen == "prefix",
        "Suffix" => repoeGen == "suffix",
        _ => true,
    };
}
