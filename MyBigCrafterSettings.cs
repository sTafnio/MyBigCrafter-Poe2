using System.Windows.Forms;
using ExileCore2.Shared.Attributes;
using ExileCore2.Shared.Interfaces;
using ExileCore2.Shared.Nodes;
using ImGuiNET;
using Newtonsoft.Json;

namespace MyBigCrafter;

public class MyBigCrafterSettings : ISettings
{
    // Mandatory: enables/disables the plugin.
    public ToggleNode Enable { get; set; } = new ToggleNode(false);

#pragma warning disable CS0618
    [Menu("Start/Stop hotkey", "Starts the craft queue, or stops the current run.")]
    public HotkeyNode StartStopHotkey { get; set; } = Keys.End;
#pragma warning restore CS0618

    [JsonIgnore]
    public CustomNode InputHeader { get; set; } = new(() => ImGui.SeparatorText("Input"));

    [Menu("Input speed %", "Scales the crafting pace: the delays around every click and key press, and how long " +
        "keys are held. 100 reproduces the calibrated default; higher is faster but less human-like. " +
        "Mouse travel time has its own slider, so slowing the craft down doesn't crawl the cursor.")]
    public RangeNode<int> InputSpeed { get; set; } = new(100, 50, 200);

    [Menu("Mouse speed %", "Scales only how fast the cursor travels to its target. " +
        "100 reproduces the calibrated default; higher is faster but less human-like.")]
    public RangeNode<int> MouseSpeed { get; set; } = new(100, 50, 200);

    [Menu("Mouse wobble %", "How much the cursor path meanders on its way to each click. " +
        "0 is a nearly straight glide, 200 wanders visibly. Timing stays humanized regardless.")]
    public RangeNode<int> MouseWobble { get; set; } = new(100, 0, 200);

    [JsonIgnore]
    public CustomNode SafetyHeader { get; set; } = new(() => ImGui.SeparatorText("Safety"));

    [Menu("Max ping to craft (ms)", "An apply is not started while the game's ping is above this. The run waits up to 30 s " +
        "for a spike to pass, then stops. Acknowledgement waits also scale with the ping. A click is never re-sent on a " +
        "slow answer - a second click would roll the item twice once the lag clears.")]
    public RangeNode<int> MaxPingMs { get; set; } = new(1000, 100, 5000);

    [Menu("Detailed log", "Logs what every Check evaluated (rarity and each explicit mod with its values, PASS/fail). " +
        "Turn on to diagnose a roll that was kept or rerolled unexpectedly.")]
    public ToggleNode DetailedLog { get; set; } = new(false);

    [JsonIgnore]
    public CustomNode WorkaroundsHeader { get; set; } = new(() => ImGui.SeparatorText("Workarounds"));

    [Menu("Early League cursor override", "Detects a selected currency by the cursor carrying a child element instead of the cursor action flag. " +
        "Enable when applies fail with 'use-mode never armed' because ExileCore2's cursor offsets are stale after a game patch; disable once the core is updated.")]
    public ToggleNode EarlyLeagueCursorOverride { get; set; } = new(false);
}
