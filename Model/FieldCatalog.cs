using System;
using System.Collections.Generic;
using System.Linq;
using ItemFilterLibrary;
using MyBigCrafter.Data;

namespace MyBigCrafter.Model;

public enum FieldType { Number, Enum, Bool }

/// <summary>One scalar item property a Field leaf can test: how to read it and which widget edits it.</summary>
public sealed class ItemField
{
    public string Key { get; init; }
    public string Label { get; init; }
    public FieldType Type { get; init; }
    public string[] Options { get; init; }              // Enum: allowed values (static)
    /// <summary>Enum: options that depend on the selection's bases (e.g. the skills those bases can grant).
    /// Takes precedence over <see cref="Options"/> when set; an empty result means "type it".</summary>
    public Func<IReadOnlyList<string>, string[]> OptionsFor { get; init; }
    public string[] OptionsIn(IReadOnlyList<string> basePaths) => OptionsFor != null ? OptionsFor(basePaths) : Options ?? Array.Empty<string>();
    public Func<ItemData, int> Num { get; init; }       // Number / Bool (bool reported as 0|1)
    public Func<ItemData, string> Text { get; init; }   // Enum: current value
}

/// <summary>
/// The set of scalar item properties a Check's Field leaf can test. Adding a craftable property is a single
/// entry here - no model, evaluator, or editor changes needed. Mods (HasMod) and raw IFL queries are handled
/// separately because they are not simple property-compare leaves.
/// </summary>
public static class FieldCatalog
{
    public static readonly ItemField[] All =
    {
        // --- numbers ---
        Num ("ItemLevel",   "Item level",     i => i.ItemLevel),
        Num ("Quality",     "Quality",        i => i.ItemQuality),
        Num ("PrefixCount", "Prefix count",   i => i.ModsInfo?.Prefixes.Count ?? 0),
        Num ("SuffixCount", "Suffix count",   i => i.ModsInfo?.Suffixes.Count ?? 0),
        Num ("AffixCount",  "Total affixes",  i => (i.ModsInfo?.Prefixes.Count ?? 0) + (i.ModsInfo?.Suffixes.Count ?? 0)),
        Num ("OpenPrefix",  "Open prefixes",  i => Math.Max(0, i.ModsInfo?.OpenPrefixCount ?? 0)),
        Num ("OpenSuffix",  "Open suffixes",  i => Math.Max(0, i.ModsInfo?.OpenSuffixCount ?? 0)),
        Num ("Sockets",     "Sockets",        i => i.SocketInfo?.SocketNumber ?? 0),
        Num ("ImplicitCount", "Implicit count", i => i.ModsInfo?.ImplicitMods?.Count ?? 0),
        Num ("FracturedCount", "Fractured count", TargetEvaluator.FracturedCount),
        // Defensive scores (0 on items without the relevant defence).
        Num ("Armour",       "Armour",         i => i.ArmourInfo?.Armour ?? 0),
        Num ("Evasion",      "Evasion",        i => i.ArmourInfo?.Evasion ?? 0),
        Num ("EnergyShield", "Energy shield",  i => i.ArmourInfo?.ES ?? 0),
        Num ("MapTier",     "Waystone tier",  i => i.MapInfo?.Tier ?? 0),
        // Aggregated waystone reward totals (already summed across all mods by the game).
        Num ("MapQuantity", "Waystone item quantity", i => i.MapInfo?.Quantity ?? 0),
        Num ("MapRarity",   "Waystone item rarity",   i => i.MapInfo?.Rarity ?? 0),
        Num ("MapPackSize", "Waystone pack size",     i => i.MapInfo?.PackSize ?? 0),
        // The level a granted skill (Absent/Portent/Lament Amulets, wands, staves) is granted at; 0 = none.
        Num ("GrantedSkillLevel", "Granted skill level", i => GrantedSkills.First(i)?.Level ?? 0),

        // --- enum ---
        Enum("Rarity",      "Rarity", new[] { "Normal", "Magic", "Rare", "Unique" }, i => i.Rarity.ToString()),
        // The skill the item grants, by display name; options come from the selection's bases.
        DynEnum("GrantedSkill", "Granted skill", GrantedSkills.OptionNames, i => GrantedSkills.NameOf(GrantedSkills.First(i)?.GemPath)),

        // --- flags ---
        Bool("Identified",  "Identified",     i => i.IsIdentified),
        Bool("Corrupted",   "Corrupted",      i => i.IsCorrupted),
        Bool("Fractured",   "Fractured",      i => TargetEvaluator.FracturedCount(i) > 0),
        Bool("Mirrored",    "Mirrored",       i => i.IsMirrored),
    };

    public static ItemField Get(string key) => All.FirstOrDefault(f => f.Key == key);

    private static ItemField Num(string key, string label, Func<ItemData, int> num)
        => new() { Key = key, Label = label, Type = FieldType.Number, Num = num };

    private static ItemField Bool(string key, string label, Func<ItemData, bool> b)
        => new() { Key = key, Label = label, Type = FieldType.Bool, Num = i => b(i) ? 1 : 0 };

    private static ItemField Enum(string key, string label, string[] options, Func<ItemData, string> text)
        => new() { Key = key, Label = label, Type = FieldType.Enum, Options = options, Text = text };

    private static ItemField DynEnum(string key, string label, Func<IReadOnlyList<string>, string[]> optionsFor, Func<ItemData, string> text)
        => new() { Key = key, Label = label, Type = FieldType.Enum, Options = Array.Empty<string>(), OptionsFor = optionsFor, Text = text };
}
