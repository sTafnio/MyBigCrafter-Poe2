using System;
using System.Collections.Generic;

namespace MyBigCrafter.Model;

public enum ModCategory { Explicit, Implicit }

/// <summary>A mod requirement: the item must have (or, if MustHave is false, must NOT have) a mod from this
/// ladder, matched against the item's mods of the given <see cref="Category"/> (explicit / implicit). Tier is
/// fixed when chosen from the picker (0 = any; else the item's mod must be that tier or better). Minimum
/// rolled values are optional per-value bounds (e.g. just the life half of a hybrid +armour/+life prefix).</summary>
public sealed class ModRequirement
{
    public string Group { get; set; } = "";
    public string AffixType { get; set; } = "";   // "Prefix" / "Suffix" / "Unique" (implicits)
    public string StatSig { get; set; } = "";      // identifies the exact ladder (stat signature)
    public string Domain { get; set; } = "Item";   // crafter domain label (Item/Flask/Jewel/Area)
    public string Label { get; set; } = "";        // display text

    public ModCategory Category { get; set; } = ModCategory.Explicit;
    public bool MustHave { get; set; } = true;     // false = "Not" (must not have)
    public int Tier { get; set; }                   // 0 = any tier; else require tier <= Tier

    /// <summary>Which explicit pool the mod comes from: "" for the base's regular pool, or
    /// <see cref="ModFamilies.DesecratedSection"/> for PoE2's abyssal (desecrated) pool. Desecrated mods land in
    /// ExplicitMods like any other, so Category stays Explicit - this pins the ladder the mod must belong to.</summary>
    public string Section { get; set; } = "";

    /// <summary>Per-value minimum bounds aligned to the ladder's stat order - hybrid mods roll several
    /// values. null = no bound for that value.</summary>
    public List<int?> MinValues { get; set; } = new();
}

/// <summary>
/// The shareable craft definition: one item class + bases + an advanced filter (which items it applies to),
/// and a flow-chart graph (how to craft them). Serialized to JSON for save/load/share.
/// </summary>
public sealed class CraftPlan
{
    public string Name { get; set; } = "";

    public string ItemClass { get; set; } = "";
    public string Subtype { get; set; } = "";   // armour attribute tag (e.g. "int_armour"); empty = any
    public List<string> BasePaths { get; set; } = new();

    /// <summary>For variant bases that roll one of several granted skills when they drop (Absent / Portent /
    /// Lament Amulets): the gem metadata paths this craft accepts. Empty = any. The skill is not a mod and
    /// cannot be rerolled, so it is a selection criterion, not a craft target.</summary>
    public List<string> GrantedSkills { get; set; } = new();

    /// <summary>Which items this craft applies to (on top of class+bases): a condition tree (empty = all).</summary>
    public Condition Filter { get; set; } = new();

    /// <summary>Named mod lists (defined on the Mod Sets tab) that Set condition leaves count against.</summary>
    public List<ModSet> ModSets { get; set; } = new();

    public CraftGraph Graph { get; set; } = new();

    public ModSet FindSet(string name) =>
        string.IsNullOrEmpty(name) ? null
            : ModSets.Find(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>How many Set leaves (item filter + every Check node) reference the named set.</summary>
    public int CountSetReferences(string name)
    {
        var count = 0;
        VisitConditions(c =>
        {
            if (c.Kind == CondKind.Set && string.Equals(c.Set, name, StringComparison.OrdinalIgnoreCase)) count++;
        });
        return count;
    }

    /// <summary>Renames a set AND every leaf referencing it in one step, so dangling names can't exist.</summary>
    public void RenameSet(string oldName, string newName)
    {
        var set = FindSet(oldName);
        if (set != null) set.Name = newName;
        VisitConditions(c =>
        {
            if (c.Kind == CondKind.Set && string.Equals(c.Set, oldName, StringComparison.OrdinalIgnoreCase)) c.Set = newName;
        });
    }

    private void VisitConditions(Action<Condition> fn)
    {
        Visit(Filter, fn);
        foreach (var n in Graph.Nodes) Visit(n.Check, fn);
    }

    private static void Visit(Condition c, Action<Condition> fn)
    {
        if (c == null) return;
        fn(c);
        if (c.Children == null) return;
        foreach (var ch in c.Children) Visit(ch, fn);
    }
}
