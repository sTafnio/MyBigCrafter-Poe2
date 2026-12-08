using System.Windows.Forms;
using ExileCore2.Shared.Attributes;
using ExileCore2.Shared.Interfaces;
using ExileCore2.Shared.Nodes;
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

    // Input pacing, mouse paths and background input are InputHumanizer's settings - this plugin drives its input
    // through that plugin.

    [JsonIgnore]
    public CustomNode SafetyHeader { get; set; } = new(() => ImGui.SeparatorText("Safety"));

    [Menu("Max ping to craft (ms)", "An apply is not started while the game's ping is above this. The run waits up to 30 s " +
        "for a spike to pass, then stops. Acknowledgement waits also scale with the ping. Unless Unlimited apply retries is on, a click is never re-sent on a " +
        "slow answer - a second click would roll the item twice once the lag clears.")]
    public RangeNode<int> MaxPingMs { get; set; } = new(1000, 100, 5000);

    [Menu("Unlimited apply retries", "Keeps retrying an apply until it is verified instead of stopping. By default a currency that " +
        "never arms or is refused by the game (nothing consumed, item unchanged) is retried once, and a click the server never " +
        "acknowledges aborts the run. Turn this on to work around the game bug where a currency is randomly refused as unusable " +
        "until it is tried again: all three cases then retry until they work. Note a click the server merely answered slowly is " +
        "re-sent too, rolling the item twice. A confirmed misclick still aborts.")]
    public ToggleNode UnlimitedApplyRetries { get; set; } = new(false);

    [Menu("Detailed log", "Logs what every Check evaluated (rarity and each explicit mod with its values, PASS/fail). " +
        "Turn on to diagnose a roll that was kept or rerolled unexpectedly.")]
    public ToggleNode DetailedLog { get; set; } = new(false);

    [JsonIgnore]
    public CustomNode WorkaroundsHeader { get; set; } = new(() => ImGui.SeparatorText("Workarounds"));

    [Menu("Early League cursor override", "Detects a selected currency by the cursor carrying a child element instead of the cursor action flag. " +
        "Enable when applies fail with 'use-mode never armed' because ExileCore2's cursor offsets are stale after a game patch; disable once the core is updated.")]
    public ToggleNode EarlyLeagueCursorOverride { get; set; } = new(false);
}
