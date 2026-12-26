using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using PoeModDataLib.Api;

namespace MyBigCrafter.Model;

// Saved by name (StringEnumConverter), so the order is free to change.
public enum ModCategory { Explicit, Fractured, Implicit }

/// <summary>A mod requirement: the item must have (or, if MustHave is false, must NOT have) a mod from this
/// ladder, matched against the item's mods of the given <see cref="Category"/> (explicit / fractured / implicit). Tier is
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
    /// <see cref="ModFamilies.DesecratedSection"/> for PoE2's abyssal (desecrated) pool, or a
    /// <see cref="SpecialPools"/> tag ("chronomancy", "marksman", ...). All of them land in ExplicitMods like any other, so Category stays Explicit - this pins the ladder the mod must belong to.</summary>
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

    /// <summary>Accepted granted skills per selected base, keyed by the base's metadata path. Only variant
    /// bases - the ones that roll ONE of several skills when they drop (Absent / Portent / Lament Amulets) -
    /// carry an entry; a base without one accepts any skill, and a fixed-skill base (wand, staff) never
    /// needs one. The skill is not a mod and cannot be rerolled, so it is a selection criterion, not a craft
    /// target. <see cref="Normalize"/> keeps this in step with <see cref="BasePaths"/>, so a skill choice can
    /// never outlive the base it was made for.</summary>
    public Dictionary<string, List<string>> BaseSkills { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public bool ShouldSerializeBaseSkills() => BaseSkills is { Count: > 0 };   // most crafts have no skill choice

    /// <summary>Crafts saved before September 2026 kept one flat skill list for the whole selection - which
    /// let an amulet's skill filter silently follow a duplicated craft onto jewels. Read for migration only
    /// (<see cref="Normalize"/> folds it into <see cref="BaseSkills"/>); never written back.</summary>
    [JsonProperty("GrantedSkills")]
    public List<string> LegacyGrantedSkills { get; set; }

    public bool ShouldSerializeLegacyGrantedSkills() => false;

    /// <summary>Which items this craft applies to (on top of class+bases): a condition tree (empty = all).</summary>
    public Condition Filter { get; set; } = new();

    /// <summary>Named mod lists (defined on the Mod Sets tab) that Set condition leaves count against.</summary>
    public List<ModSet> ModSets { get; set; } = new();

    public CraftGraph Graph { get; set; } = new();

    // ---- granted skills ----

    private static readonly IReadOnlyList<string> NoSkills = Array.Empty<string>();

    /// <summary>The gem paths accepted for a base (empty = any skill).</summary>
    public IReadOnlyList<string> SkillsFor(string basePath) =>
        basePath != null && BaseSkills != null && BaseSkills.TryGetValue(basePath, out var l) && l != null ? l : NoSkills;

    public bool AcceptsSkill(string basePath, string gemPath) =>
        SkillsFor(basePath).Any(g => string.Equals(g, gemPath, StringComparison.OrdinalIgnoreCase));

    public void SetSkill(string basePath, string gemPath, bool accepted)
    {
        if (string.IsNullOrEmpty(basePath) || string.IsNullOrEmpty(gemPath)) return;
        if (!BaseSkills.TryGetValue(basePath, out var list) || list == null) BaseSkills[basePath] = list = new List<string>();
        list.RemoveAll(g => string.Equals(g, gemPath, StringComparison.OrdinalIgnoreCase));
        if (accepted) list.Add(gemPath);
        if (list.Count == 0) BaseSkills.Remove(basePath);
    }

    /// <summary>Back to "any skill" for the base.</summary>
    public void ClearSkills(string basePath)
    {
        if (basePath != null) BaseSkills.Remove(basePath);
    }

    /// <summary>
    /// Brings the skill data in line with the selection: folds a legacy flat list into per-base entries (only
    /// onto selected variant bases that can actually roll those skills), and drops every entry whose base is
    /// no longer selected, isn't a variant base, or names a skill the base can't roll. Cheap when nothing is
    /// stale; safe to call every frame. The library-dependent checks wait until it is ready, so a plan loaded
    /// early is migrated on the next call rather than losing data.
    /// </summary>
    public void Normalize()
    {
        BasePaths ??= new List<string>();
        if (BaseSkills == null || !ReferenceEquals(BaseSkills.Comparer, StringComparer.OrdinalIgnoreCase))
            BaseSkills = new Dictionary<string, List<string>>(BaseSkills ?? new Dictionary<string, List<string>>(), StringComparer.OrdinalIgnoreCase);

        var data = PoeModData.Instance;
        var ready = data.IsReady;

        if (LegacyGrantedSkills != null)
        {
            if (LegacyGrantedSkills.Count == 0) LegacyGrantedSkills = null;
            else if (ready)
            {
                foreach (var basePath in BasePaths)
                {
                    var options = data.GrantedSkillOptions(basePath);
                    if (options.Count < 2 || BaseSkills.ContainsKey(basePath)) continue;
                    var keep = LegacyGrantedSkills
                        .Where(g => options.Any(o => string.Equals(o.GemPath, g, StringComparison.OrdinalIgnoreCase)))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();
                    if (keep.Count > 0) BaseSkills[basePath] = keep;
                }
                LegacyGrantedSkills = null;
            }
        }

        foreach (var basePath in BaseSkills.Keys.ToList())
        {
            var list = BaseSkills[basePath];
            var selected = BasePaths.Any(p => string.Equals(p, basePath, StringComparison.OrdinalIgnoreCase));
            if (!selected || list == null || list.Count == 0) { BaseSkills.Remove(basePath); continue; }
            if (!ready) continue;

            var options = data.GrantedSkillOptions(basePath);
            if (options.Count < 2) { BaseSkills.Remove(basePath); continue; }
            list.RemoveAll(g => !options.Any(o => string.Equals(o.GemPath, g, StringComparison.OrdinalIgnoreCase)));
            if (list.Count == 0) BaseSkills.Remove(basePath);
        }
    }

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
