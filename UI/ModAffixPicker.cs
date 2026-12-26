using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using MyBigCrafter.Model;
using PoeModDataLib.Api;

namespace MyBigCrafter.UI;

/// <summary>What pool the picker shows.</summary>
public enum PickMode { Explicit, Implicit }

/// <summary>A mod chosen in the picker: the family, a tier bound (0 = any), the section's affix, and the
/// explicit section it came from ("" regular / "desecrated" / a SpecialPools tag).</summary>
public readonly record struct PickResult(ModFamily Family, int Tier, string Affix, string Section);

/// <summary>
/// A reusable "pick one mod" window over PoeModDataLib families. Explicit mode is a poedb-style two-column
/// layout (Prefixes left, Suffixes right) with collapsing sub-sections - Regular, Desecrated (PoE2's
/// abyssal pool), then the special pools the base can have (Chronomancy, Marksman, ...) - all scoped to the selected bases. Implicit mode shows the bases' implicits as a single list.
/// </summary>
public static class ModAffixPicker
{
    private const ImGuiTableFlags TableFlags =
        ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.SizingFixedFit |
        ImGuiTableFlags.Resizable;

    private static readonly Dictionary<string, string> Search = new();
    private static string _openId;
    private static bool _focusNext;   // bring the window to the front on the next Draw (set by Show)
    private static readonly HashSet<string> Expanded = new();

    // Frameless tier-expand arrow: invisible background, faint highlight on hover/press.
    private static readonly Vector4 Transparent = new(0, 0, 0, 0);
    private static readonly Vector4 ArrowHover = new(1f, 1f, 1f, 0.12f);

    // Show also re-raises an already-open window: clicking the thing that opens it again must bring it back
    // to the front instead of leaving it buried behind the main window (e.g. after alt-tabbing away).
    public static void Show(string id)
    {
        _openId = id;
        _focusNext = true;
    }

    /// <summary>Closes the picker and forgets its per-row searches - for when the craft in the editor is swapped:
    /// a picker id names a row of the craft it was opened from (e.g. "mset_0_2"), which in another craft is a
    /// different row.</summary>
    public static void Close()
    {
        _openId = null;
        Search.Clear();
        Expanded.Clear();
    }

    public static PickResult? Draw(string id, IReadOnlyList<string> basePaths, string domain, string itemClass,
        PickMode mode = PickMode.Explicit)
    {
        if (_openId != id) return null;
        _ = itemClass;

        PickResult? picked = null;

        ImGui.SetNextWindowSize(new Vector2(720, 520), ImGuiCond.FirstUseEver);
        if (_focusNext) { ImGui.SetNextWindowFocus(); _focusNext = false; }
        var open = true;
        // NoDocking: avoid the docking resize-loop that flickers white and freezes these tool windows.
        if (ImGui.Begin("Pick a mod###modpick", ref open, ImGuiWindowFlags.NoDocking))
        {
            if (basePaths == null || basePaths.Count == 0)
            {
                ImGui.TextDisabled("Pick a class/base on the Item Selection tab first.");
            }
            else
            {
                var s = Search.TryGetValue(id, out var sv) ? sv : "";
                ImGui.SetNextItemWidth(-1);
                ImGui.InputText($"##s_{id}", ref s, 64);
                Search[id] = s;
                var q = s.Trim();
                var fo = q.Length > 0;

                switch (mode)
                {
                    case PickMode.Implicit:
                        picked = RenderSection(MakeSec("Implicits", "implicit", ModFamilies.Implicits(basePaths),
                            "Unique", ModFamilies.RegularSection, domain, true, true), q, fo);
                        break;
                    default:
                        picked = ExplicitColumns(basePaths, domain, q, fo);
                        break;
                }
            }
        }
        ImGui.End();

        if (picked != null) { open = false; Expanded.Clear(); }   // next pick starts with every tier list folded
        if (!open) _openId = null;
        return picked;
    }

    /// <summary>One pickable sub-section: a list of families for one affix, plus its section context.</summary>
    private readonly struct Sec
    {
        public readonly string Display;
        public readonly string Key;
        public readonly IReadOnlyList<ModFamily> Families;
        public readonly string Affix;
        public readonly string Section;
        public readonly string Domain;
        public readonly bool DefaultOpen;
        public readonly bool AllowTierPick;
        public Sec(string display, string key, IReadOnlyList<ModFamily> families, string affix, string section,
                   string domain, bool defaultOpen, bool allowTierPick)
        { Display = display; Key = key; Families = families; Affix = affix; Section = section; Domain = domain; DefaultOpen = defaultOpen; AllowTierPick = allowTierPick; }
    }

    private static Sec MakeSec(string display, string key, IReadOnlyList<ModFamily> families, string affix,
        string section, string domain, bool defaultOpen, bool allowTierPick) =>
        new(display, key, families, affix, section, domain, defaultOpen, allowTierPick);

    private static PickResult? ExplicitColumns(IReadOnlyList<string> basePaths, string domain, string q, bool fo)
    {
        PickResult? picked = null;

        picked = CombinedHeaderRow(picked, "Regular", "regular",
            MakeSec("Regular", "Prefix_regular", ModFamilies.For(basePaths, "Prefix"), "Prefix", ModFamilies.RegularSection, domain, true, true),
            MakeSec("Regular", "Suffix_regular", ModFamilies.For(basePaths, "Suffix"), "Suffix", ModFamilies.RegularSection, domain, true, true), q, fo);

        // PoE2 abyssal (desecrated) pool: the bases' tags resolved against the "desecrated" mod domain.
        picked = CombinedHeaderRow(picked, "Desecrated", "desecrated",
            MakeSec("Desecrated", "Prefix_desecrated", ModFamilies.For(basePaths, "Prefix", ModFamilies.DesecratedSection), "Prefix", ModFamilies.DesecratedSection, domain, false, true),
            MakeSec("Desecrated", "Suffix_desecrated", ModFamilies.For(basePaths, "Suffix", ModFamilies.DesecratedSection), "Suffix", ModFamilies.DesecratedSection, domain, false, true), q, fo);

        // Pools an item needs an extra tag for: Warping runes (Chronomancy, Marksman, ...) and the Genesis Tree.
        foreach (var pool in SpecialPools.For(basePaths))
            picked = CombinedHeaderRow(picked, pool.Display, pool.Tag,
                MakeSec(pool.Display, "Prefix_" + pool.Tag, ModFamilies.For(basePaths, "Prefix", pool.Tag), "Prefix", pool.Tag, domain, false, true),
                MakeSec(pool.Display, "Suffix_" + pool.Tag, ModFamilies.For(basePaths, "Suffix", pool.Tag), "Suffix", pool.Tag, domain, false, true), q, fo);

        return picked;
    }

    // One section as a single full-width collapsing header that, when open, shows its prefixes (left) and
    // suffixes (right) side by side - one click reveals both. DefaultOpen comes from the section (Regular
    // opens by default).
    private static PickResult? CombinedHeaderRow(PickResult? picked, string name, string key, Sec pre, Sec suf, string q, bool fo)
    {
        if (pre.Families.Count == 0 && suf.Families.Count == 0) return picked;

        if (fo) ImGui.SetNextItemOpen(true, ImGuiCond.Always);
        var flags = pre.DefaultOpen ? ImGuiTreeNodeFlags.DefaultOpen : ImGuiTreeNodeFlags.None;
        if (!ImGui.CollapsingHeader($"{name}###sec_{key}", flags)) return picked;
        if (ImGui.BeginTable($"##seccols_{key}", 2,
                ImGuiTableFlags.Resizable | ImGuiTableFlags.BordersInnerV | ImGuiTableFlags.SizingStretchSame))
        {
            ImGui.TableSetupColumn("Prefixes");
            ImGui.TableSetupColumn("Suffixes");
            ImGui.TableHeadersRow();
            ImGui.TableNextRow();
            ImGui.TableSetColumnIndex(0);
            var p0 = RenderModTable(pre, q);
            ImGui.TableSetColumnIndex(1);
            var p1 = RenderModTable(suf, q);
            ImGui.EndTable();
            picked = picked ?? p0 ?? p1;
        }
        return picked;
    }

    private static PickResult? RenderSection(Sec sec, string q, bool forceOpen)
    {
        if (sec.Families.Count == 0) return null;

        if (forceOpen) ImGui.SetNextItemOpen(true, ImGuiCond.Always);
        var hdrFlags = sec.DefaultOpen ? ImGuiTreeNodeFlags.DefaultOpen : ImGuiTreeNodeFlags.None;
        if (!ImGui.CollapsingHeader($"{sec.Display}###hdr_{sec.Key}", hdrFlags))
            return null;
        return RenderModTable(sec, q);
    }

    // The 4-column mod table for one section, without the collapsing header - the caller owns that, so a
    // combined section can share ONE header across its prefix + suffix tables.
    private static PickResult? RenderModTable(Sec sec, string q)
    {
        if (sec.Families.Count == 0) return null;
        if (!ImGui.BeginTable($"##tbl_{sec.Key}", 4, TableFlags))
            return null;

        ImGui.TableSetupColumn("Mod (click to pick any tier)", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("Tiers", ImGuiTableColumnFlags.WidthFixed);
        ImGui.TableSetupColumn("Best T1", ImGuiTableColumnFlags.WidthFixed);
        ImGui.TableSetupColumn("ilvl", ImGuiTableColumnFlags.WidthFixed);
        ImGui.TableHeadersRow();

        PickResult? picked = null;
        var color = UiColors.ForAffix(sec.Affix);

        ImGui.PushID(sec.Key);
        foreach (var fam in sec.Families.OrderBy(f => f.Display, StringComparer.OrdinalIgnoreCase))
        {
            if (q.Length > 0 && !fam.Display.Contains(q, StringComparison.OrdinalIgnoreCase))
                continue;
            if (fam.Tiers.Count == 0) continue;
            var best = fam.Tiers[0];

            ImGui.PushID(fam.Group + "|" + best.ModId);
            var expKey = $"{sec.Key}:{fam.Group}:{best.ModId}";
            var expanded = sec.AllowTierPick && Expanded.Contains(expKey);

            ImGui.TableNextRow();
            ImGui.TableSetColumnIndex(0);
            if (sec.AllowTierPick)
            {
                // A tree-node style triangle (vector-drawn, so it renders in the default font) with a
                // transparent button background - no orange Header bar like a real TreeNode would draw.
                ImGui.PushStyleColor(ImGuiCol.Button, Transparent);
                ImGui.PushStyleColor(ImGuiCol.ButtonHovered, ArrowHover);
                ImGui.PushStyleColor(ImGuiCol.ButtonActive, ArrowHover);
                ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(2, 0));
                var toggled = ImGui.ArrowButton("##exp", expanded ? ImGuiDir.Down : ImGuiDir.Right);
                ImGui.PopStyleVar();
                ImGui.PopStyleColor(3);
                if (toggled) { if (expanded) Expanded.Remove(expKey); else Expanded.Add(expKey); }
                ImGui.SameLine();
            }
            ImGui.PushStyleColor(ImGuiCol.Text, color);
            if (ImGui.Selectable($"{fam.Display}##pick", false))
                picked = new PickResult(fam, 0, sec.Affix, sec.Section);
            ImGui.PopStyleColor();

            ImGui.TableSetColumnIndex(1);
            ImGui.TextUnformatted(fam.Tiers.Count.ToString());
            ImGui.TableSetColumnIndex(2);
            ImGui.TextUnformatted(ModFamilies.BestRange(fam));
            ImGui.TableSetColumnIndex(3);
            ImGui.TextUnformatted(best.RequiredLevel.ToString());

            if (expanded)
            {
                for (var i = 0; i < fam.Tiers.Count; i++)
                {
                    var t = fam.Tiers[i];
                    ImGui.TableNextRow();
                    ImGui.TableSetColumnIndex(0);
                    // "T1" for the top tier (T1-and-better is just T1); "T2+", "T3+", ... below it.
                    var tierLabel = i == 0 ? "T1" : $"T{i + 1}+";
                    if (ImGui.Selectable($"      {tierLabel}##t{i}", false, ImGuiSelectableFlags.SpanAllColumns))
                        picked = new PickResult(fam, i + 1, sec.Affix, sec.Section);
                    ImGui.TableSetColumnIndex(2);
                    ImGui.TextDisabled(ModFamilies.RangeOf(t.ModId));
                    ImGui.TableSetColumnIndex(3);
                    ImGui.TextDisabled(t.RequiredLevel.ToString());
                }
            }

            ImGui.PopID();
        }
        ImGui.PopID();
        ImGui.EndTable();

        return picked;
    }

    public static ModRequirement ToRequirement(PickResult p, string domain)
    {
        var category = p.Affix switch
        {
            "Unique" => ModCategory.Implicit,   // implicit pool
            _ => ModCategory.Explicit,
        };
        return ModFamilies.ToRequirement(p.Family, p.Tier, p.Affix, category, domain, p.Section);
    }
}
