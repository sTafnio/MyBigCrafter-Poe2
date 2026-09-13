using System;
using System.Linq;
using ItemFilterLibrary;
using MyBigCrafter.Data;

namespace MyBigCrafter.Model;

/// <summary>Decides whether an item is one this craft should operate on: class + subtype + bases + filter.</summary>
public static class ItemMatcher
{
    /// <summary>Full match: the base selection plus the advanced filter. Used to pick input items to craft.</summary>
    public static bool Matches(CraftPlan plan, ItemData item) =>
        MatchesBase(plan, item) && CheckEvaluator.Passes(plan.Filter, item, plan.ModSets);

    /// <summary>Base selection only (class + subtype + bases), ignoring the advanced filter. Used to recognise an
    /// item already in the currency tab, which may be mid-craft and no longer pass it.</summary>
    public static bool MatchesBase(CraftPlan plan, ItemData item)
    {
        if (plan == null || item == null) return false;

        if (!string.IsNullOrEmpty(plan.ItemClass) &&
            !string.Equals(item.ClassName, plan.ItemClass, StringComparison.OrdinalIgnoreCase))
            return false;

        // Subtype is an armour attribute tag - it lives in the item's base tags.
        if (!string.IsNullOrEmpty(plan.Subtype) && (item.Tags == null || !item.Tags.Contains(plan.Subtype)))
            return false;

        if (plan.BasePaths is { Count: > 0 } && !plan.BasePaths.Contains(item.Path))
            return false;

        // Variant bases roll one granted skill at creation; the plan may pin which ones THIS base accepts.
        // The pin is per base, so a skill choice made for an amulet can never reject a jewel.
        var skills = plan.SkillsFor(item.Path);
        if (skills.Count > 0 && !GrantedSkills.HasAny(item, skills))
            return false;

        return true;
    }
}
