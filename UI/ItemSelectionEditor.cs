using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using ImGuiNET;
using MyBigCrafter.Data;
using MyBigCrafter.Model;
using PoeModDataLib.Api;

namespace MyBigCrafter.UI;

/// <summary>Item selection: aligned Category / Class / Subtype / Add base, then Bases / Advanced.</summary>
public static class ItemSelectionEditor
{
    private const float LabelW = 115f;
    private const float ComboW = 220f;
    private static string _category = "";

    public static void Draw(CraftPlan plan)
    {
        var cats = BaseTaxonomy.Categories;
        if (cats.Count == 0) { ImGui.TextDisabled("Loading bases..."); return; }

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
                    if (RemovableRow(b?.Name ?? path, $"rm_{path}")) removePath = path;
                }
                if (removePath != null) plan.BasePaths.Remove(removePath);
            }
        }
        if (ImGui.Button("Add##addbase")) _addOpen = true;

        if (hasClass) DrawGrantedSkills(plan);

        // Advanced (which of those bases to actually craft) - same condition tree as Check nodes.
        ImGui.Spacing();
        ImGui.SeparatorText("Advanced");
        if (plan.Filter?.Children.Count > 0)
            UiText.Wrapped(ConditionEditor.Summary(plan.Filter));   // mod labels contain '%'
        if (ImGui.Button("Edit##filter"))
            ConditionEditor.Open("selfilter", plan.Filter, "Advanced filter");

        DrawAddWindow(plan);
    }

    /// <summary>Variant bases (Absent / Portent / Lament Amulets) roll one of several granted skills when they
    /// drop. When the selection contains such a base, offer the union of their skills as checkboxes; the plan
    /// keeps the accepted gem paths (empty = any). Shown only while the library can answer, and never prunes a
    /// saved list on its own.</summary>
    private static void DrawGrantedSkills(CraftPlan plan)
    {
        var scope = plan.BasePaths.Count > 0
            ? (IReadOnlyList<string>)plan.BasePaths
            : ScopeBases(plan.ItemClass, plan).Select(b => b.Path).ToList();
        var options = GrantedSkills.OptionsFor(scope, variantOnly: true);
        if (options.Count == 0) return;

        ImGui.Spacing();
        ImGui.SeparatorText("Granted skill");
        if (plan.GrantedSkills.Count == 0)
        {
            ImGui.TextDisabled("Any - the base rolls one of these when it drops; it cannot be rerolled.");
        }
        else
        {
            ImGui.TextDisabled($"{plan.GrantedSkills.Count} of {options.Count} accepted");
            ImGui.SameLine();
            if (ImGui.SmallButton("Any##gs_any")) plan.GrantedSkills.Clear();
        }

        // Lament lists 37 skills - keep the list scrollable rather than pushing the Advanced section away.
        var rows = Math.Min(options.Count, 8);
        var height = rows * ImGui.GetFrameHeightWithSpacing() + ImGui.GetStyle().WindowPadding.Y * 2;
        if (ImGui.BeginChild("##gslist", new Vector2(0, height), ImGuiChildFlags.Border))
        {
            foreach (var o in options)
            {
                var on = plan.GrantedSkills.Any(p => string.Equals(p, o.GemPath, StringComparison.OrdinalIgnoreCase));
                if (!ImGui.Checkbox($"{o.Name}##gs_{o.GemPath}", ref on)) continue;
                if (on) plan.GrantedSkills.Add(o.GemPath);
                else plan.GrantedSkills.RemoveAll(p => string.Equals(p, o.GemPath, StringComparison.OrdinalIgnoreCase));
            }
        }
        ImGui.EndChild();
    }

    /// <summary>A bulleted list row with its remove "x" right-aligned to the content edge (same column as the
    /// condition/mod-set rows), so long names never run underneath the button. True = remove clicked.</summary>
    private static bool RemovableRow(string name, string id)
    {
        UiText.Bullet(name);
        var bw = ImGui.GetFrameHeight();
        var xPos = ImGui.GetContentRegionMax().X - bw;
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
            {
                plan.ItemClass = ""; plan.Subtype = ""; plan.BasePaths.Clear();
            }
        }

        // Item class
        var classes = BaseTaxonomy.ClassesInCategory(_category).ToArray();
        Label("Item class");
        var cls = Array.IndexOf(classes, plan.ItemClass);
        ImGui.SetNextItemWidth(ComboW);
        if (ImGui.Combo("##cls", ref cls, classes, classes.Length) && cls >= 0)
        {
            plan.ItemClass = classes[cls]; plan.Subtype = ""; plan.BasePaths.Clear();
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
            }
        }
        else if (!string.IsNullOrEmpty(plan.Subtype))
        {
            plan.Subtype = "";
        }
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

    /// <summary>The base picker window opened by the Bases "Add" button.</summary>
    private static void DrawAddWindow(CraftPlan plan)
    {
        if (!_addOpen) return;

        ImGui.SetNextWindowSize(new Vector2(380, 470), ImGuiCond.FirstUseEver);
        var open = true;
        // NoDocking: avoid the docking resize-loop that flickers white and freezes these tool windows.
        if (ImGui.Begin("Add bases##addbases", ref open, ImGuiWindowFlags.NoDocking))
        {
            DrawHierarchy(plan);
            var hasClass = BaseTaxonomy.HasClass(plan.ItemClass);

            ImGui.Spacing();
            ImGui.SetNextItemWidth(-1);
            ImGui.InputText("##bsearch", ref _addSearch, 64);
            var q = _addSearch.Trim();

            if (ImGui.BeginChild("##blist", new Vector2(0, 0), ImGuiChildFlags.Border))
            {
                if (!hasClass)
                {
                    ImGui.TextDisabled("Pick an item class above.");
                }
                else
                {
                    foreach (var b in ScopeBases(plan.ItemClass, plan))
                    {
                        if (plan.BasePaths.Contains(b.Path)) continue;
                        if (q.Length > 0 && !b.Name.Contains(q, StringComparison.OrdinalIgnoreCase)) continue;
                        if (ImGui.Selectable($"{b.Name}##{b.Path}")) plan.BasePaths.Add(b.Path);
                    }
                }
            }
            ImGui.EndChild();
        }
        ImGui.End();

        if (!open) _addOpen = false;
    }

    private static void Label(string text)
    {
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(text);
        ImGui.SameLine(LabelW);
    }
}
