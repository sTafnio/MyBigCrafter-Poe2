using System;
using System.Collections.Generic;
using PoeModDataLib.Api;

namespace MyBigCrafter.Data;

/// <summary>
/// Currency base names usable for crafting, for the Apply node picker. Sourced from RePoE (PoeModDataLib),
/// classified by each base's usage <c>directions</c>: a craft currency is right-clicked then left-clicked
/// onto an item "to apply it" / "to corrupt it" / "(the item) you wish to modify". That naturally separates
/// the apply-to-item orbs/essences/catalysts from use-on-self items and trade goods. The PoE2 export also
/// still carries a batch of PoE1 currencies GGG never removed from the shared data (Alteration, Scouring,
/// Wisdom, sextants…); the ones that are certainly not obtainable in PoE2 are hidden here.
/// </summary>
public sealed class CurrencyCatalog
{
    // RePoE item_class that holds the stacked currencies (orbs, essences, catalysts, …).
    private const string CurrencyClass = "StackableCurrency";

    public List<string> Names { get; } = new();
    public bool IsBuilt { get; private set; }

    public void EnsureBuilt()
    {
        if (IsBuilt) return;

        var data = PoeModData.Instance;
        if (data == null || !data.IsReady) return;

        var bases = data.BasesOfClass(CurrencyClass);
        if (bases == null || bases.Count == 0) return;

        var set = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var b in bases)
            if (!string.IsNullOrWhiteSpace(b.Name) && IsAppliedToItem(b.Properties?.Directions) && !IsPoe1Leftover(b.Name))
                set.Add(b.Name);

        Names.AddRange(set);
        IsBuilt = Names.Count > 0;
    }

    // A craft currency's directions read "Right click this item then left click <target> to apply it" (or
    // "to corrupt it" / "the item you wish to modify"). Require the left-click-a-target form and an
    // item-modifying goal, then drop the targets that aren't a held item.
    private static bool IsAppliedToItem(string directions)
    {
        if (string.IsNullOrEmpty(directions)) return false;
        if (directions.IndexOf("left click", StringComparison.OrdinalIgnoreCase) < 0) return false;
        if (ContainsAny(directions, "itemise", "Beast", "Corpse", "Voidstone", "Atlas")) return false;
        return ContainsAny(directions, "to apply it", "to corrupt it", "you wish to modify", "to upgrade it");
    }

    // PoE1-only currencies present in PoE2's shared item data but not obtainable in PoE2. Kept to the
    // certain ones; anything doubtful stays visible rather than hiding something real.
    private static readonly HashSet<string> Poe1Names = new(StringComparer.OrdinalIgnoreCase)
    {
        "Orb of Alteration", "Orb of Scouring", "Scroll of Wisdom", "Chromatic Orb", "Orb of Fusing",
        "Jeweller's Orb", "Blessed Orb", "Orb of Binding", "Orb of Horizons", "Orb of Dominance",
        "Orb of Conflict", "Harbinger's Orb", "Ancient Orb", "Engineer's Orb", "Infused Engineer's Orb",
        "Awakener's Orb", "Bestiary Orb", "Tempering Orb", "Tailoring Orb", "Sacred Orb", "Instilling Orb",
        "Enkindling Orb", "Cartographer's Chisel", "Facetor's Lens", "Prime Regrading Lens",
        "Secondary Regrading Lens", "Oil Extractor", "Unshaping Orb", "Crystallised Corruption",
        "Core Destabiliser", "Cryptic Key", "Charged Compass", "Surveyor's Compass",
    };

    private static readonly string[] Poe1Patterns =
    {
        "Sextant", "Cartographer's Seal", "Eldritch", "Tainted ", "Blessing of ", "'s Exalted Orb",
        "Deregulation Scroll", "Electroshock Scroll", "Fragmentation Scroll", "Haemocombustion Scroll",
        "Specularity Scroll", "Time-light Scroll",
    };

    private static bool IsPoe1Leftover(string name) => Poe1Names.Contains(name) || ContainsAny(name, Poe1Patterns);

    private static bool ContainsAny(string s, params string[] needles)
    {
        foreach (var n in needles)
            if (s.IndexOf(n, StringComparison.OrdinalIgnoreCase) >= 0) return true;
        return false;
    }
}
