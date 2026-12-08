using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using MyBigCrafter.Data;
using MyBigCrafter.Model;
using PoeModDataLib.Api;

namespace MyBigCrafter.UI;

/// <summary>Item selection: the Bases list (with each base's skill choice, where it has one) and the Add-bases
/// window (Category / Class / Subtype, then the bases to toggle), then the Advanced filter.</summary>
public static class ItemSelectionEditor
{
    private const float LabelW = 115f;
    private const float ComboW = 220f;
    private static string _category = "";

    /// <summary>Closes the Add-bases window and lets the category follow the next craft's class again - for when
    /// the craft in the editor is swapped (the category is only seeded from the craft while it is empty).</summary>
    public static void Reset()
    {
        _category = "";
        _addOpen = false;
        _addSearch = "";
    }

    public static void Draw(CraftPlan plan)
    {
        var cats = BaseTaxonomy.Categories;
        if (cats.Count == 0) { ImGui.TextDisabled("Loading bases..."); return; }

        // Skill picks live per base and only for bases that can roll several - keep them in step with the base
        // list every frame (cheap when nothing changed), so a removed base takes its skill choice with it.
        plan.Normalize();

        var hasClass = !string.IsNullOrEmpty(plan.ItemClass) && BaseTaxonomy.HasClass(plan.ItemClass);

        ImGui.SeparatorText("Bases");
        if (!hasClass)
        {
            ImGui.TextDisabled("No item class chosen yet - click Add.");
        }
        else
        {
            var scopeBases = ScopeBases(plan.ItemClass, plan);
            var scopeLabel = string.IsNullOrEmpty(plan.Subtype) ? plan.ItemClass : $"{Subtypes.Label(plan.Subtype)} {plan.ItemClass}";
            if (plan.BasePaths.Count == 0)
            {
                ImGui.TextDisabled($"All {scopeLabel} bases ({scopeBases.Count})");
            }
            else
            {
                string removePath = null;
                foreach (var path in plan.BasePaths)
                {
                    var b = BaseTaxonomy.FindBase(path);
                    if (RemovableRow(b?.Name ?? path, SkillSummary(plan, path), $"rm_{path}")) removePath = path;
                }
                if (removePath != null) plan.BasePaths.Remove(removePath);
            }
        }
        if (ImGui.Button("Add##addbase")) _addOpen = true;

        // Advanced (which of those bases to actually craft) - same condition tree as Check nodes.
        ImGui.Spacing();
        ImGui.SeparatorText("Advanced");
        if (plan.Filter?.Children.Count > 0)
            UiText.Wrapped(ConditionEditor.Summary(plan.Filter));   // mod labels contain '%'
        if (ImGui.Button("Edit##filter"))
            ConditionEditor.Open("selfilter", plan.Filter, "Advanced filter", allowCategory: true);

        DrawAddWindow(plan);
    }

    /// <summary>"3 of 37 skills" / "any of 37 skills" for a variant base; null for bases with no skill choice.</summary>
    private static string SkillSummary(CraftPlan plan, string basePath)
    {
        var options = PoeModData.Instance.GrantedSkillOptions(basePath);
        if (options.Count < 2) return null;
        var picked = plan.SkillsFor(basePath).Count;
        return picked == 0 ? $"any of {options.Count} skills" : $"{picked} of {options.Count} skills";
    }

    /// <summary>A bulleted list row (name, optional muted note) with its remove "x" right-aligned to the content
    /// edge (same column as the condition/mod-set rows), so long names never run underneath the button.
    /// True = remove clicked.</summary>
    private static bool RemovableRow(string name, string note, string id)
    {
        UiText.Bullet(name);
        if (note != null)
        {
            ImGui.SameLine();
            ImGui.TextDisabled($"({note})");
        }
        var bw = ImGui.GetFrameHeight();
        var xPos = UiText.ContentRegionMaxX() - bw;
        ImGui.SameLine();
        if (ImGui.GetCursorPosX() < xPos) ImGui.SameLine(xPos);
        return ImGui.Button($"x##{id}", new Vector2(bw, 0));
    }

    /// <summary>Renders the Category / Class / Subtype combos, editing the plan.</summary>
    private static void DrawHierarchy(CraftPlan plan)
    {
        if (BaseTaxonomy.HasClass(plan.ItemClass) && string.IsNullOrEmpty(_category))
            _category = BaseTaxonomy.CategoryOfClass(plan.ItemClass);

        var cats = BaseTaxonomy.Categories.ToArray();
        if (cats.Length == 0) return;

        // Category
        var ci = Math.Max(0, Array.IndexOf(cats, _category));
        _category = cats[ci];
        Label("Category");
        ImGui.SetNextItemWidth(ComboW);
        if (ImGui.Combo("##cat", ref ci, cats, cats.Length))
        {
            _category = cats[ci];
            if (BaseTaxonomy.HasClass(plan.ItemClass) && BaseTaxonomy.CategoryOfClass(plan.ItemClass) != _category)
                ResetSelection(plan);
        }

        // Item class
        var classes = BaseTaxonomy.ClassesInCategory(_category).ToArray();
        Label("Item class");
        var cls = Array.IndexOf(classes, plan.ItemClass);
        ImGui.SetNextItemWidth(ComboW);
        if (ImGui.Combo("##cls", ref cls, classes, classes.Length) && cls >= 0)
        {
            ResetSelection(plan);
            plan.ItemClass = classes[cls];
        }

        // Subtype (only for classes that have any: armour attributes)
        var subs = !string.IsNullOrEmpty(plan.ItemClass) ? Subtypes.For(plan.ItemClass) : new List<(string Tag, string Label)>();
        if (subs.Count > 0)
        {
            Label("Subtype");
            var subLabels = new[] { "Any" }.Concat(subs.Select(s => s.Label)).ToArray();
            var subTags = new[] { "" }.Concat(subs.Select(s => s.Tag)).ToArray();
            var si = Math.Max(0, Array.IndexOf(subTags, plan.Subtype));
            ImGui.SetNextItemWidth(ComboW);
            if (ImGui.Combo("##sub", ref si, subLabels, subLabels.Length))
            {
                plan.Subtype = subTags[si];
                plan.BasePaths.Clear();
                plan.BaseSkills.Clear();
            }
        }
        else if (!string.IsNullOrEmpty(plan.Subtype))
        {
            plan.Subtype = "";
        }
    }

    // A class/category change invalidates everything chosen below it - bases AND the skill picks that belong
    // to those bases (the old flat list survived this, which is how an amulet's skill filter ended up on jewels).
    private static void ResetSelection(CraftPlan plan)
    {
        plan.ItemClass = "";
        plan.Subtype = "";
        plan.BasePaths.Clear();
        plan.BaseSkills.Clear();
    }

    /// <summary>The bases of the selected class, narrowed to the chosen subtype (an armour attribute tag).</summary>
    private static List<BaseInfo> ScopeBases(string itemClass, CraftPlan plan)
    {
        var filter = plan.Subtype ?? "";
        return BaseTaxonomy.BasesOf(itemClass)
            .Where(b => filter.Length == 0 || b.Tags.Contains(filter))
            .ToList();
    }

    private static bool _addOpen;
    private static string _addSearch = "";

    /// <summary>The base picker window opened by the Bases "Add" button. Every base of the scope is listed;
    /// selected ones are highlighted and click to toggle. A selected base that rolls one of several granted
    /// skills (Absent / Portent / Lament Amulets) unfolds its skill choice right underneath - the choice only
    /// exists where there is one to make, so fixed-skill bases (wands, staves) show nothing extra.</summary>
    private static void DrawAddWindow(CraftPlan plan)
    {
        if (!_addOpen) return;

        ImGui.SetNextWindowSize(new Vector2(400, 500), ImGuiCond.FirstUseEver);
        var open = true;
        // NoDocking: avoid the docking resize-loop that flickers white and freezes these tool windows.
        if (ImGui.Begin("Add bases##addbases", ref open, ImGuiWindowFlags.NoDocking))
        {
            DrawHierarchy(plan);
            var hasClass = BaseTaxonomy.HasClass(plan.ItemClass);

            ImGui.Spacing();
            ImGui.SetNextItemWidth(-1);
            ImGui.InputTextWithHint("##bsearch", "Search bases... (click a base to add or remove it)", ref _addSearch, 64);
            var q = _addSearch.Trim();

            if (ImGui.BeginChild("##blist", new Vector2(0, 0), ImGuiChildFlags.Borders))
            {
                if (!hasClass)
                {
                    ImGui.TextDisabled("Pick an item class above.");
                }
                else
                {
                    foreach (var b in ScopeBases(plan.ItemClass, plan))
                    {
                        if (q.Length > 0 && !b.Name.Contains(q, StringComparison.OrdinalIgnoreCase)) continue;
                        var selected = plan.BasePaths.Contains(b.Path);
                        if (ImGui.Selectable($"{b.Name}##{b.Path}", selected))
                        {
                            if (selected) plan.BasePaths.Remove(b.Path);
                            else plan.BasePaths.Add(b.Path);
                            selected = !selected;
                        }
                        if (selected) DrawSkillChoice(plan, b.Path);
                    }
                }
            }
            ImGui.EndChild();
        }
        ImGui.End();

        if (!open) _addOpen = false;
    }

    /// <summary>The skill checkboxes for one selected variant base (nothing for any other base). The plan keeps
    /// the accepted gem paths under that base; none = any skill. Lament lists 37 skills, so the list scrolls.</summary>
    private static void DrawSkillChoice(CraftPlan plan, string basePath)
    {
        var options = PoeModData.Instance.GrantedSkillOptions(basePath);
        if (options.Count < 2) return;

        ImGui.PushID(basePath);
        ImGui.Indent();

        var picked = plan.SkillsFor(basePath).Count;
        if (picked == 0)
            ImGui.TextDisabled("Any skill - the base rolls one of these when it drops; it cannot be rerolled.");
        else
        {
            ImGui.TextDisabled($"{picked} of {options.Count} skills accepted");
            ImGui.SameLine();
            if (ImGui.SmallButton("Any##gs_any")) plan.ClearSkills(basePath);
        }

        var rows = Math.Min(options.Count, 8);
        var height = rows * ImGui.GetFrameHeightWithSpacing() + ImGui.GetStyle().WindowPadding.Y * 2;
        if (ImGui.BeginChild("##gslist", new Vector2(0, height), ImGuiChildFlags.Borders))
        {
            foreach (var o in options)
            {
                var on = plan.AcceptsSkill(basePath, o.GemPath);
                if (ImGui.Checkbox($"{o.Name}##gs_{o.GemPath}", ref on))
                    plan.SetSkill(basePath, o.GemPath, on);
            }
        }
        ImGui.EndChild();

        ImGui.Unindent();
        ImGui.PopID();
    }

    private static void Label(string text)
    {
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(text);
        ImGui.SameLine(LabelW);
    }
}
