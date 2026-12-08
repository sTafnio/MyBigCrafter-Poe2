using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Windows.Forms;
using ExileCore2;
using ExileCore2.Shared;
using ExileCore2.Shared.Enums;
using ExileCore2.Shared.Nodes;
using InputHumanizer.Input;
using ItemFilterLibrary;
using MyBigCrafter.Data;

namespace MyBigCrafter.Model;

/// <summary>
/// Auto-crafter driving a whole craft queue (<see cref="RunQueue"/>) in inventory or stash mode. For each
/// matching item it walks the craft's flow chart from Start, applying currency at Apply nodes and branching
/// at Check nodes, until it reaches Finish, runs out of currency, or is aborted. Every apply is verified
/// against the surface's ServerRequestCounter (the server bumps it for every item event); an unacknowledged
/// apply aborts the run as desynced rather than crafting blind. Apply nodes can hold Shift to keep the
/// currency selected across uses.
///
/// Stash mode crafts the item IN the currency tab: the item is moved In tab -> inventory -> currency tab
/// (ctrl+click hops, since the game has no direct tab-to-tab move), crafted there alongside the currency,
/// then moved out to the Out tab. The same per-item walk runs against the visible stash instead of the
/// inventory - it just reads its item, currency and change-counter from a different surface.
///
/// All input goes through the InputHumanizer plugin (its humanized delays and mouse paths, its cross-plugin
/// input lock). With InputHumanizer's "Use Background Input" on, that input is sent straight into the game,
/// so a run may continue with the game window behind others.
/// </summary>
public sealed class CraftExecutor
{
    private const int VerifyTimeoutMs = 1000; // floor for the server-acknowledgement wait (scaled up by ping, see AckTimeoutMs)
    private const int LagWaitMs = 30000;      // how long to wait for the ping to settle below the limit before giving up
    private const int ArmTimeoutMs = 400;     // max wait for use-mode after right-clicking the currency
    private const int EscapeTimeoutMs = 300;  // max wait for the cursor to free up after Escape
    private const float ClickMarginPx = 4f;   // keep clicks this far inside a slot's edge to avoid misclicks

    private static readonly Random Rng = new();

    private enum ApplyResult { InputFailed, NotArmed, Clicked }
    private enum ApplyLanding { Landed, Refused, Misclick }   // what the server did with an acknowledged apply

    // Finished / Abandoned are per item. OutOfCurrency ends only the current craft - a later craft may not need
    // the currency that ran out - so the queue moves on. Abort ends the whole run: the game or input state can
    // no longer be trusted (guard trip, desync, misclick, lag, a vanished item, a failed move).
    private enum CraftOutcome { Finished, Abandoned, OutOfCurrency, Abort }

    private const string InputBridgeMethod = "InputHumanizer.TryGetInputController";

    private readonly GameController _gc;
    private readonly string _pluginName;   // who holds InputHumanizer's lock (shown in its "still holding it" errors)
    private readonly ItemReader _reader;
    private readonly List<string> _log = new();
    private readonly Dictionary<string, int> _spent = new(StringComparer.OrdinalIgnoreCase);
    private uint _areaHash;
    private string _armedMethod;   // currency currently selected in use-mode ("" = none)
    private bool _shiftHeld;       // we are holding Shift to keep _armedMethod selected across uses
    private ClickTarget? _armedItem;   // the item _itemClickPos was computed for - held-Shift applies must follow the item
    private Vector2 _itemClickPos; // cached jittered click point on the current item - kept fixed across
                                   // consecutive applies (no mouse jiggle); re-rolled only when we re-arm

    public CraftExecutor(GameController gc, string pluginName, ItemReader reader)
    {
        _gc = gc;
        _pluginName = pluginName;
        _reader = reader;
    }

    public bool Running { get; private set; }
    public string CurrentItem { get; private set; } = "";
    public int Processed { get; private set; }
    public int Done { get; private set; }

    /// <summary>Currency consumed during the most recent run (base name -> count). Read after a run to record
    /// stats; reset at the start of each craft in the queue.</summary>
    public IReadOnlyDictionary<string, int> Spent => _spent;

    // Early-league workaround (Settings): detect an armed cursor by its child element instead of
    // Cursor.Action, for when a game patch leaves the core's cursor offsets stale.
    public bool EarlyLeagueCursorOverride { get; set; }

    public IReadOnlyList<string> LogLines => _log;
    public void ClearLog() => _log.Clear();

    public void Log(string msg)
    {
        _log.Add(msg);
        if (_log.Count > 300) _log.RemoveAt(0);
    }

    /// <summary>
    /// Runs every queued craft in order, in one session: the input lock is taken once, the stash tabs are
    /// resolved once, and currency stock is checked for the whole queue before anything is touched. Crafts
    /// whose Apply nodes have no stock at all are reported and skipped up front; each remaining craft is
    /// re-checked on its first visit to the currency surface (a visit it needs anyway), so a craft whose
    /// currency an earlier craft used up is skipped with a clear message instead of failing on its first apply.
    /// <paramref name="onCraftDone"/> fires after every craft (finished, stopped or aborted) with
    /// <see cref="Done"/> and <see cref="Spent"/> holding that craft's numbers. Running out of currency stops
    /// only that craft; any other failure stops the whole queue. False when the run was aborted.
    /// </summary>
    public async SyncTask<bool> RunQueue(IReadOnlyList<CraftPlan> plans, RunConfig run, Action<CraftPlan> onCraftDone, CancellationToken ct)
    {
        Running = true;
        Processed = 0;
        Done = 0;
        CurrentItem = "";
        _spent.Clear();
        _armedMethod = null;
        _shiftHeld = false;

        try
        {
            var valid = new List<CraftPlan>();
            foreach (var plan in plans)
            {
                var start = plan?.Graph?.Start;
                if (start == null || start.Next < 0) Log($"'{plan?.Name}' has no Start -> first node - skipping it. Add a flow on the Graph tab.");
                else valid.Add(plan);
            }
            if (valid.Count == 0) { Log("Nothing to run."); return false; }

            var input = AcquireInput();
            if (input == null) return false;

            var ok = false;
            using (input)
            {
                try
                {
                    _areaHash = _gc.Area?.CurrentArea?.Hash ?? 0;
                    ok = run.Mode == RunMode.Stash
                        ? await StashQueue(valid, run, input, onCraftDone, ct)
                        : await InventoryQueue(valid, input, onCraftDone, ct);
                }
                finally
                {
                    // Never leave Shift held or a currency armed on the cursor, whatever path got us here.
                    // The run's token may already be cancelled, so recovery runs un-cancellable, best-effort.
                    try
                    {
                        await ReleaseShiftAndCursor(input, CancellationToken.None);
                        await ReleaseHeldModifiers(input);
                    }
                    catch (Exception e) { Log("Cursor recovery failed: " + e.Message); }
                }
            }

            return ok;
        }
        catch (OperationCanceledException) { Log("Aborted."); return false; }
        catch (Exception e) { Log("Error: " + e.Message); return false; }
        finally
        {
            Running = false;
            CurrentItem = "";
        }
    }

    /// <summary>Resets the per-craft counters and announces the craft in the log.</summary>
    private void BeginCraft(CraftPlan plan)
    {
        Processed = 0;
        Done = 0;
        CurrentItem = "";
        _spent.Clear();
        Log($"=== {plan.Name} ===");
    }

    private async SyncTask<bool> InventoryQueue(List<CraftPlan> plans, IInputController input, Action<CraftPlan> onCraftDone, CancellationToken ct)
    {
        // One stock check for the whole queue, then a free re-read before each craft (the inventory is
        // always visible, so this costs nothing) in case an earlier craft used a currency up.
        var runnable = FilterByStock(plans, _reader.ReadStock(CraftSource.Inventory), "the inventory");
        for (var i = 0; i < runnable.Count; i++)
        {
            var plan = runnable[i];
            ct.ThrowIfCancellationRequested();
            BeginCraft(plan);
            try
            {
                if (i > 0 && !StillInStock(plan, _reader.ReadStock(CraftSource.Inventory))) continue;

                var matching = _reader.ReadInventory().Where(it => ItemMatcher.Matches(plan, it.Data)).ToList();
                var items = matching.Where(it => GraphSimulator.WillCraft(plan, it.Data)).ToList();
                LogWorkCount(items.Count, matching.Count - items.Count, "in inventory");

                var aborted = false;
                foreach (var item in items)
                {
                    ct.ThrowIfCancellationRequested();
                    var outcome = await CraftItem(plan, item, input, ct);
                    Processed++;
                    if (outcome == CraftOutcome.OutOfCurrency) break;   // logged by CraftItem; the queue moves on
                    if (outcome == CraftOutcome.Abort) { Log("Stopping the run."); aborted = true; break; }
                }

                LogRunSummary();
                if (aborted) return false;
            }
            finally { onCraftDone?.Invoke(plan); }
        }
        return true;
    }

    /// <summary>
    /// Stash mode: crafts each craft's matching Input-tab items inside the Currency tab, then deposits finished
    /// items in the Output tab. One item at a time. Running out of currency, or a walk that ends without Finish,
    /// stops just that craft (its in-progress item stays in the currency tab) and the queue moves on; anything
    /// else - a guard trip, a desync, a failed move - stops the whole run. False when the run was aborted.
    /// </summary>
    private async SyncTask<bool> StashQueue(List<CraftPlan> plans, RunConfig run, IInputController input, Action<CraftPlan> onCraftDone, CancellationToken ct)
    {
        var stash = new StashController(_gc);
        int inIdx = stash.ResolveIndex(run.InputTab), curIdx = stash.ResolveIndex(run.CurrencyTab), outIdx = stash.ResolveIndex(run.OutputTab);
        if (inIdx < 0 || curIdx < 0 || outIdx < 0)
        {
            Log($"Can't find the stash tabs (In='{run.InputTab}', $='{run.CurrencyTab}', Out='{run.OutputTab}'). Open the stash and set them on the Settings page.");
            return false;
        }

        // Two trips before any craft starts, in the order the first craft needs them anyway: the Input tab
        // once to count every craft's work, then the Currency tab once to check every craft's stock. No
        // preloading beyond that - SwitchToTab waits for whatever tab it shows, so unviewed tabs load on first use.
        if (!await stash.SwitchToTab(inIdx, input, ct)) { Log("Couldn't switch to the input tab - stopping."); return false; }
        var inItems = _reader.ReadVisibleStash();
        var counts = plans.ToDictionary(p => p, p => CountWork(p, inItems));

        if (!await stash.SwitchToTab(curIdx, input, ct)) { Log("Couldn't switch to the currency tab - stopping."); return false; }
        var runnable = FilterByStock(plans, _reader.ReadStock(CraftSource.VisibleStash), "the currency tab");

        // Items cleared out of the craft slot because they belong to a LATER craft: their inventory slots,
        // so that craft picks them up again instead of leaving them stranded in the inventory.
        var parked = new List<Vector2>();

        for (var i = 0; i < runnable.Count; i++)
        {
            var plan = runnable[i];
            ct.ThrowIfCancellationRequested();
            BeginCraft(plan);
            try
            {
                var (toCraft, skipped) = counts[plan];
                if (i > 0 && outIdx == inIdx)
                {
                    // Output feeds input: an earlier craft may have deposited bases for this one - recount.
                    // We're normally sitting on that tab already (the last deposit went there), so this is free.
                    if (!await stash.SwitchToTab(inIdx, input, ct)) { Log("Couldn't switch to the input tab - stopping."); return false; }
                    (toCraft, skipped) = CountWork(plan, _reader.ReadVisibleStash());
                }
                LogWorkCount(toCraft, skipped, "in the input tab");

                var later = runnable.Skip(i + 1).ToList();
                var keepGoing = await StashLoop(plan, stash, inIdx, curIdx, outIdx, toCraft, i > 0, later, parked, input, ct);
                LogRunSummary();
                if (!keepGoing) return false;
            }
            finally { onCraftDone?.Invoke(plan); }
        }
        return true;
    }

    /// <summary>(items the graph would work on, matching items it would finish untouched) for one craft.</summary>
    private static (int toCraft, int skipped) CountWork(CraftPlan plan, List<ReadItem> items)
    {
        var matching = items.Where(i => ItemMatcher.Matches(plan, i.Data)).ToList();
        var toCraft = matching.Count(i => GraphSimulator.WillCraft(plan, i.Data));
        return (toCraft, matching.Count - toCraft);
    }

    /// <summary>
    /// One craft's stash loop. True when the queue may go on: the craft ran to a clean end (all counted input
    /// done, or no work), ran out of currency, or was skipped; false when the whole run must stop.
    /// <paramref name="recheckStock"/> re-verifies the craft's currency on the first currency-tab visit (a visit
    /// the loop makes anyway, so no extra tab switch).
    /// <paramref name="later"/> are the crafts still to run after this one: a slot occupant that is one of THEIR
    /// bases is parked in the inventory (and remembered in <paramref name="parked"/>) rather than dumped, and is
    /// left alone entirely when this craft has nothing to place.
    /// </summary>
    private async SyncTask<bool> StashLoop(CraftPlan plan, StashController stash,
        int inIdx, int curIdx, int outIdx, int remaining, bool recheckStock,
        List<CraftPlan> later, List<Vector2> parked, IInputController input, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (!GuardsOk(CraftSource.VisibleStash, out var reason)) { Log($"{reason} - aborting run."); return false; }

            // The currency tab is where crafting happens; make it visible and check whether a craftable
            // item is already sitting in it (left from a previous run, or one we just moved in). The tab
            // holds at most one craftable, so the occupant IS the work item whenever it fits the plan.
            if (!await stash.SwitchToTab(curIdx, input, ct)) { Log("Couldn't switch to the currency tab - stopping."); return false; }

            if (recheckStock)
            {
                recheckStock = false;
                if (!StillInStock(plan, _reader.ReadStock(CraftSource.VisibleStash))) return true; // skipped - the queue goes on
            }

            ReadItem work;
            var occupant = FirstStashOccupant();
            if (occupant != null)
            {
                // The slot item can briefly exist only in ServerInventory, which carries no clickable rect -
                // wait for its rendered element before doing anything to it.
                occupant = await WaitClickable(FirstStashOccupant, ct);
                if (occupant == null) { Log("Currency-tab item never appeared on screen - stopping."); return false; }

                if (ItemMatcher.MatchesBase(plan, occupant.Data))
                {
                    work = occupant; // right base (e.g. a mid-craft item left by a previous run) - resume it
                }
                else if (remaining <= 0 && ParkedFor(plan, parked) == null)
                {
                    // Nothing of ours to place, so the slot needn't be freed - and the occupant may well be a
                    // later craft's base, which that craft will pick up right where it is.
                    return true;
                }
                else
                {
                    // Something else occupies the craft slot - clear it out, or the next item can't be placed.
                    // A later craft's base is parked (tracked by slot) so that craft can bring it back.
                    var forLater = later.Any(p => ItemMatcher.MatchesBase(p, occupant.Data));
                    Log(forLater
                        ? $"Currency tab holds a '{occupant.Data.BaseName}' for a later craft - parking it in the inventory."
                        : $"Currency tab holds a non-matching item ('{occupant.Data.BaseName}') - moving it to the inventory.");
                    var cleared = await MoveToInventory(input, occupant.Target, ct);
                    if (cleared == null) { Log("Couldn't clear the currency tab - stopping."); return false; }
                    if (forLater) parked.Add(cleared.Center);
                    continue; // slot is free now; re-evaluate from the top
                }
            }
            else if (ParkedFor(plan, parked) is { } mine)
            {
                // A base of ours that an earlier craft parked in the inventory: bring it in before touching the input tab.
                parked.Remove(mine.Center);
                if (!await MoveItem(input, mine.Target, ct, ignoreAffinity: true)) { Log("Failed to move the parked item into the currency tab - stopping."); return false; }
                work = await WaitClickable(FirstStashOccupant, ct);
                if (work == null) { Log("Parked item didn't arrive in the currency tab - stopping."); return false; }
            }
            else
            {
                if (remaining <= 0) return true; // every counted input item is done - don't revisit the input tab
                var (stop, pulled) = await PullNextItem(plan, stash, inIdx, curIdx, input, ct);
                if (stop) return false;
                if (pulled == null) return true; // input emptied earlier than counted - clean finish
                remaining--;
                work = pulled;
            }

            var outcome = await CraftItem(plan, work, input, ct);
            Processed++;
            if (outcome == CraftOutcome.Abort)
            {
                Log("Stopping the run; the current item stays in the currency tab.");
                return false;
            }
            if (outcome != CraftOutcome.Finished)
            {
                Log("Stopping this craft; the current item stays in the currency tab.");
                return true;
            }

            // Finished -> currency tab -> inventory -> Out tab. The landing slot is tracked through the
            // inventory hop, so a similar item already sitting in the inventory can never be deposited instead.
            var landed = await MoveToInventory(input, work.Target, ct);
            if (landed == null) { Log("Crafted item couldn't leave the currency tab - stopping."); return false; }
            if (!await stash.SwitchToTab(outIdx, input, ct)) { Log("Couldn't switch to the output tab - stopping."); return false; }
            var deposited = _reader.ReadInventoryAt(landed.Center);
            if (deposited == null) { Log("Finished item is no longer at its inventory slot - stopping."); return false; }
            if (!await MoveItem(input, deposited.Target, ct, ignoreAffinity: true)) { Log("Crafted item couldn't move to the output tab - stopping."); return false; }
        }
    }

    /// <summary>The first parked inventory item (re-read live at its slot) that is one of <paramref name="plan"/>'s
    /// bases. Slots that no longer hold an item are forgotten (the user moved it).</summary>
    private ReadItem ParkedFor(CraftPlan plan, List<Vector2> parked)
    {
        for (var i = parked.Count - 1; i >= 0; i--)
        {
            var live = _reader.ReadInventoryAt(parked[i]);
            if (live == null) { parked.RemoveAt(i); continue; }
            if (ItemMatcher.MatchesBase(plan, live.Data)) return live;
        }
        return null;
    }

    /// <summary>
    /// Pulls the next matching Input-tab item into the currency tab (via the inventory hop). Returns
    /// (stop, item): stop=true means abort the run; item=null with stop=false means the input tab has no
    /// more matches (a clean finish); otherwise item is the work item now sitting in the currency tab.
    /// </summary>
    private async SyncTask<(bool stop, ReadItem item)> PullNextItem(CraftPlan plan, StashController stash,
        int inIdx, int curIdx, IInputController input, CancellationToken ct)
    {
        if (!await stash.SwitchToTab(inIdx, input, ct)) { Log("Couldn't switch to the input tab - stopping."); return (true, null); }
        var src = FirstMatchToCraft(plan, CraftSource.VisibleStash); // skip already-finished items (leave them in place)
        if (src == null) return (false, null); // no more items to craft - clean finish
        if (!src.HasRect) src = await WaitClickable(() => FirstMatchToCraft(plan, CraftSource.VisibleStash), ct);
        if (src == null) { Log("Input item never appeared on screen - stopping."); return (true, null); }

        // Track exactly where the item lands in the inventory: a similar item already sitting there must
        // never be mistaken for the pulled one (it would get shuttled into the currency tab instead).
        var landed = await MoveToInventory(input, src.Target, ct);
        if (landed == null) { Log("Failed to move an item out of the input tab - stopping."); return (true, null); }

        if (!await stash.SwitchToTab(curIdx, input, ct)) { Log("Couldn't switch to the currency tab - stopping."); return (true, null); }
        var live = _reader.ReadInventoryAt(landed.Center);
        if (live == null) { Log("Pulled item is no longer at its inventory slot - stopping."); return (true, null); }
        if (!await MoveItem(input, live.Target, ct, ignoreAffinity: true)) { Log("Failed to move the item into the currency tab - stopping."); return (true, null); }

        // The craft slot's rendered element can lag the server state - wait until it is clickable.
        var item = await WaitClickable(FirstStashOccupant, ct);
        if (item == null) { Log("Item didn't arrive in the currency tab - stopping."); return (true, null); }
        return (false, item);
    }

    // ---------------- stock checks ----------------

    /// <summary>
    /// The queued crafts that can run against <paramref name="stock"/>, logging one line per craft that can't
    /// (which Apply node's currencies are all missing) plus a summary. Presence only: how much a craft will
    /// consume is up to the dice, so the per-apply stock check in the walk still catches a mid-craft shortfall.
    /// </summary>
    private List<CraftPlan> FilterByStock(List<CraftPlan> plans, Dictionary<string, CurrencyStack> stock, string where)
    {
        var runnable = new List<CraftPlan>();
        foreach (var plan in plans)
        {
            var missing = MissingCurrency(plan, stock);
            if (missing.Count == 0) { runnable.Add(plan); continue; }
            Log($"'{plan.Name}' can't run - no {string.Join("; no ", missing)} in {where}.");
        }

        var skipped = plans.Count - runnable.Count;
        if (skipped > 0) Log($"{skipped} of {plans.Count} queued craft(s) skipped for missing currency.");
        if (runnable.Count == 0) Log("Nothing to run.");
        return runnable;
    }

    /// <summary>Per-craft re-check before it starts: false (and a log line) when an earlier craft used up something it needs.</summary>
    private bool StillInStock(CraftPlan plan, Dictionary<string, CurrencyStack> stock)
    {
        var missing = MissingCurrency(plan, stock);
        if (missing.Count == 0) return true;
        Log($"Skipping '{plan.Name}' - out of {string.Join("; ", missing)} (used up by an earlier craft).");
        return false;
    }

    /// <summary>One description per reachable Apply node none of whose currencies has stock, de-duplicated.
    /// Empty when every Apply node reachable from Start has at least one currency available.</summary>
    private static List<string> MissingCurrency(CraftPlan plan, Dictionary<string, CurrencyStack> stock)
    {
        var missing = new List<string>();
        foreach (var node in ReachableNodes(plan.Graph))
        {
            if (node.Type != NodeType.Apply || node.Methods.Count == 0) continue;
            if (node.Methods.Any(m => !string.IsNullOrEmpty(m) && stock.TryGetValue(m, out var s) && s.Count > 0)) continue;
            var desc = DescribeMethods(node.Methods);
            if (!missing.Contains(desc)) missing.Add(desc);
        }
        return missing;
    }

    /// <summary>Every node reachable from Start by following Next / OnTrue / OnFalse links. Orphaned nodes left
    /// on the canvas can never run, so they must not block a craft.</summary>
    private static IEnumerable<CraftNode> ReachableNodes(CraftGraph graph)
    {
        var seen = new HashSet<int>();
        var stack = new Stack<CraftNode>();
        if (graph?.Start != null) stack.Push(graph.Start);
        while (stack.Count > 0)
        {
            var node = stack.Pop();
            if (node == null || !seen.Add(node.Id)) continue;
            yield return node;
            foreach (var id in new[] { node.Next, node.OnTrue, node.OnFalse })
                if (id >= 0 && !seen.Contains(id)) stack.Push(graph.Get(id));
        }
    }

    /// <summary>Ping (ms) above which an apply is not started; the run waits for it to settle first (Settings).</summary>
    public Func<int> MaxLatencyMs { get; set; } = () => 1000;

    /// <summary>Detailed per-step log lines (what every Check evaluated) - Settings toggle.</summary>
    public Func<bool> VerboseLog { get; set; } = () => false;

    /// <summary>Retry an apply until it is verified (arm failures and unacknowledged clicks alike) instead of the
    /// default one-retry / never-re-click policy - Settings toggle, a workaround for the game randomly refusing a
    /// currency as unusable. See <see cref="ApplyVerified"/>.</summary>
    public Func<bool> UnlimitedRetries { get; set; } = () => false;

    /// <summary>The game's current round-trip to the server in ms, 0 when unreadable.</summary>
    private int Latency()
    {
        try { return Math.Max(0, _gc?.IngameState?.Data?.ServerData?.Latency ?? 0); }
        catch { return 0; }
    }

    /// <summary>How long to wait for the server to acknowledge an action: three round-trips at the current ping,
    /// never less than the one-second floor. A spike mid-wait is covered by not re-clicking, not by this number.</summary>
    private int AckTimeoutMs() => Math.Max(VerifyTimeoutMs, 3 * Latency());

    /// <summary>True once the ping is at or below the configured limit; waits up to <see cref="LagWaitMs"/> for a
    /// spike to pass, then gives up (false) so the run stops instead of crafting into the lag.</summary>
    private async SyncTask<bool> WaitForCalmPing(string name, CancellationToken ct)
    {
        var limit = Math.Max(100, MaxLatencyMs());
        var ping = Latency();
        if (ping <= limit) return true;

        Log($"{name}: ping {ping} ms is above the {limit} ms limit - waiting for it to settle before applying.");
        if (await WaitFor(() => Latency() <= limit, LagWaitMs, ct))
        {
            if (VerboseLog()) Log($"{name}: ping back at {Latency()} ms - continuing.");
            return true;
        }
        Log($"{name}: ping stayed above {limit} ms for {LagWaitMs / 1000} s - aborting run.");
        return false;
    }

    /// <summary>InputHumanizer's controller, held for the whole run (its lock keeps other humanizer clients from
    /// moving the cursor mid-craft). Looked up on every run rather than cached: InputHumanizer may load after this
    /// plugin, and a hot reload of it registers a fresh bridge method.</summary>
    private IInputController AcquireInput()
    {
        var tryGet = _gc.PluginBridge.GetMethod<Func<string, IInputController>>(InputBridgeMethod);
        if (tryGet == null) { Log("InputHumanizer isn't available - enable the InputHumanizer plugin."); return null; }
        var input = tryGet(_pluginName);
        if (input == null) { Log("Couldn't get InputHumanizer's input lock - another plugin is still holding it. Try again in a moment."); return null; }
        if (HumanizerUsesBackgroundInput()) Log("InputHumanizer background input is on - the game may stay in the background.");
        return input;
    }

    /// <summary>
    /// True while InputHumanizer's "Use Background Input" is on. Its controller then sends every key and click
    /// through the game's input pipe instead of the OS - with no fallback to OS input - so the game can sit behind
    /// other windows and nothing can land in the window in front. Read from the live plugin, so toggling it takes
    /// effect without a reload; false when it can't be read, which keeps the focus guard on.
    /// </summary>
    private static bool HumanizerUsesBackgroundInput()
    {
        try
        {
            var settings = Core.Current.pluginManager.Plugins
                .FirstOrDefault(p => p.Name == "InputHumanizer")?.Plugin?._Settings;
            return settings?.GetType().GetProperty("UseBackgroundInput")?.GetValue(settings) is ToggleNode { Value: true };
        }
        catch { return false; }
    }

    /// <summary>Moves the cursor to <paramref name="screenPos"/>, then clicks where it ended up. Split rather than
    /// InputHumanizer's Click(button, coordinate): with background input that one hands the click's SCREEN
    /// coordinate to the game module unconverted, while MoveMouse converts its path into the game window's own
    /// coordinates - clicking at the cursor doesn't depend on how the module reads that coordinate. In the
    /// foreground both are the same move, delay, click.</summary>
    private static async SyncTask<bool> ClickAt(IInputController input, MouseButtons button, Vector2 screenPos, CancellationToken ct)
    {
        if (!await input.MoveMouse(screenPos, ct)) return false;
        return await input.Click(button, ct);
    }

    /// <summary>First item on the surface that both matches the plan AND would actually be crafted - i.e. the
    /// graph wouldn't immediately finish it without any work. Used when pulling input items, so already-finished
    /// items are left in place (they may be a base for a later craft) instead of being shuttled around for nothing.</summary>
    private ReadItem FirstMatchToCraft(CraftPlan plan, CraftSource source) =>
        _reader.Read(source).FirstOrDefault(i => ItemMatcher.Matches(plan, i.Data) && GraphSimulator.WillCraft(plan, i.Data));

    /// <summary>The craftable item sitting in the visible (currency) tab - identified by its Mods component
    /// (currency has none), which is reliable where StackInfo is not. Null when the slot is empty.</summary>
    private ReadItem FirstStashOccupant() => _reader.ReadStashCraftable();

    /// <summary>Waits for <paramref name="read"/> to yield an item with a real on-screen rect. Items surfaced
    /// only from a special tab's ServerInventory carry no usable rect (the core computes those rects against
    /// the player inventory panel - clicking them goes to random spots, often offscreen); the rendered
    /// element normally appears within a frame or two. Null when nothing clickable shows up in time.</summary>
    private async SyncTask<ReadItem> WaitClickable(Func<ReadItem> read, CancellationToken ct)
    {
        ReadItem found = null;
        await WaitFor(() =>
        {
            var i = read();
            if (i is not { HasRect: true }) return false;
            found = i;
            return true;
        }, AckTimeoutMs(), ct);
        return found;
    }

    /// <summary>Ctrl+click-moves an item INTO the player inventory and returns it at its landing slot. The
    /// landed item is found by diffing occupied slot positions before/after the move - never by what it looks
    /// like - so a similar item already sitting in the inventory can't be picked up by mistake.</summary>
    private async SyncTask<ReadItem> MoveToInventory(IInputController input, ClickTarget source, CancellationToken ct)
    {
        var occupied = _reader.ReadInventoryCells();
        if (!await MoveItem(input, source, ct)) return null;

        ReadItem landed = null;
        await WaitFor(() => (landed = _reader.FindInventoryItemNotAt(occupied)) != null, AckTimeoutMs(), ct);
        if (landed == null) Log("Moved item never appeared at a new inventory slot.");
        return landed;
    }

    /// <summary>Logs the work set for a craft: how many items will be crafted, and how many matching items were
    /// skipped because the graph would finish them with no work (left in place for a possible later craft).</summary>
    private void LogWorkCount(int toCraft, int skipped, string where) =>
        Log(skipped > 0
            ? $"{toCraft} item(s) to craft {where} ({skipped} already finished, skipped)."
            : $"{toCraft} item(s) to craft {where}.");

    private void LogRunSummary()
    {
        if (Processed == 0 && _spent.Count == 0) return; // skipped or empty craft - nothing worth a summary line
        Log($"Run complete. {Done}/{Processed} finished.");
        if (_spent.Count > 0)
            Log("Used: " + string.Join(", ", _spent.OrderByDescending(kv => kv.Value).Select(kv => $"{kv.Value}x {kv.Key}")));
    }

    /// <summary>
    /// Ctrl+click an item to move it between the visible stash tab and the inventory, verified by the
    /// inventory's counter moving (the item enters or leaves it either way). When <paramref name="ignoreAffinity"/>
    /// is set, Shift is held too so the move ignores stash affinities - used for moves INTO a target tab
    /// (currency / output) so the item lands in the tab we're viewing instead of an affinity-matched one.
    /// </summary>
    private async SyncTask<bool> MoveItem(IInputController input, ClickTarget target, CancellationToken ct, bool ignoreAffinity = false)
    {
        // A craft can reach Finish with Shift still held (a held-currency sequence) or a currency armed.
        // Clear that first - a Shift+ctrl+click or right-click-while-armed is not a clean move. This also
        // leaves a clean cursor for the arrow-key tab switch that follows.
        await ReleaseShiftAndCursor(input, ct);

        var before = _reader.ReadInventoryCounter();
        if (before < 0) { Log("Can't read the inventory state for a move."); return false; }

        var pos = ClickPos(target);
        if (!OnScreen(pos)) { Log("Refusing a move click outside the game window - the item's position is stale."); return false; }
        if (ignoreAffinity && !await input.KeyDown(Keys.ShiftKey, ct)) return false;
        try
        {
            if (!await input.KeyDown(Keys.LControlKey, ct)) return false;
            try
            {
                if (!await ClickAt(input, MouseButtons.Left, pos, ct)) { Log("Ctrl+click (move) failed."); return false; }
            }
            finally
            {
                await input.KeyUp(Keys.LControlKey, false, CancellationToken.None);
            }
        }
        finally
        {
            if (ignoreAffinity) await input.KeyUp(Keys.ShiftKey, false, CancellationToken.None);
        }

        return await WaitFor(() => { var n = _reader.ReadInventoryCounter(); return n >= 0 && n != before; }, AckTimeoutMs(), ct);
    }

    /// <summary>Walks the graph for one item on its own surface (inventory, or the visible currency tab).</summary>
    private async SyncTask<CraftOutcome> CraftItem(CraftPlan plan, ReadItem item, IInputController input, CancellationToken ct)
    {
        var graph = plan.Graph;
        var center = item.Center;
        var source = item.Source;
        var name = item.Data.BaseName;
        CurrentItem = name;

        // Always re-read fresh by slot position: entity references can go stale once the server rewrites
        // the item, and a stale read would defeat the change-verification this executor relies on.
        ReadItem ResolveItem()
        {
            try { return _reader.ReadAt(source, center); }
            catch { return null; }
        }
        ItemData Resolve() => ResolveItem()?.Data;

        var current = graph.Get(graph.Start.Next);

        while (current != null)
        {
            ct.ThrowIfCancellationRequested();

            // One node transition per frame: keeps a Check->Check cycle from freezing the HUD thread
            // (Apply nodes await clicks anyway) while leaving step counts unbounded.
            await TaskUtils.NextFrame();

            switch (current.Type)
            {
                case NodeType.Finish:
                    Log($"{name}: finished.");
                    Done++;
                    return CraftOutcome.Finished;

                case NodeType.Check:
                {
                    var data = Resolve();
                    if (data == null) { Log($"{name}: item no longer present."); return CraftOutcome.Abort; }
                    var pass = CheckEvaluator.Passes(current.Check, data, plan.ModSets);
                    // What the Check saw, verbatim: the line to look at when a roll was "kept" or "rolled over" wrongly.
                    if (VerboseLog()) Log($"{name}: check {(pass ? "PASS" : "fail")} on {DescribeMods(data)}");
                    current = graph.Get(pass ? current.OnTrue : current.OnFalse);
                    break;
                }

                case NodeType.Apply:
                {
                    var methods = current.Methods;
                    if (methods.Count == 0) { current = graph.Get(current.Next); break; }

                    if (!GuardsOk(source, out var reason)) { Log($"{reason} - aborting run."); return CraftOutcome.Abort; }

                    // Use the first selected currency that still has stock; only "out of currency" (stop) when
                    // every one of them is empty. Lets the user list several essences cheapest-first and spam.
                    var avail = FirstAvailable(methods, source);
                    if (avail == null)
                    {
                        Log($"Out of {DescribeMethods(methods)} - skipping the rest of this craft.");
                        return CraftOutcome.OutOfCurrency;
                    }

                    if (Resolve() == null) { Log($"{name}: item no longer present."); return CraftOutcome.Abort; }

                    // Don't start an apply into a lag spike: its acknowledgement would take longer than any wait,
                    // and the clicks would queue up on the server.
                    if (!await WaitForCalmPing(name, ct)) return CraftOutcome.Abort;

                    if (!await ApplyVerified(input, avail.Value.Stack.Target, item.Target, current, avail.Value.Method, name, source, ResolveItem, ct))
                        return CraftOutcome.Abort;

                    current = graph.Get(current.Next);
                    break;
                }

                default: // Start
                    current = graph.Get(current.Next);
                    break;
            }
        }

        Log($"{name}: flow ended without reaching Finish - abandoning this item.");
        return CraftOutcome.Abandoned;
    }

    // ---------------- apply + verification ----------------

    /// <summary>
    /// One verified currency application, then wait for the surface's ServerRequestCounter to move (the
    /// server bumps it for every item event - mod rewrite, stack consumed). Two ways to apply: continue a
    /// held-Shift sequence with a bare left-click, or arm fresh with a right-click (holding Shift afterwards
    /// if the node asks for it).
    ///
    /// Default policy: a use-mode that never arms, or an apply the game refuses (the counter moves, but nothing
    /// is consumed and the item is untouched - the "currency can't be used" game bug), gets the state cleared
    /// and ONE retry; a click the server never acknowledges in time is never re-sent (a slow server and a lost
    /// click look identical, and a second click would roll the item twice once the lag clears) - the run
    /// aborts as desynced. With <see cref="UnlimitedRetries"/> on, all three cases simply retry until the
    /// apply is verified or the run is stopped. A confirmed misclick (currency consumed on the wrong thing)
    /// still aborts in both modes.
    /// </summary>
    private async SyncTask<bool> ApplyVerified(IInputController input, ClickTarget currency, ClickTarget item,
        CraftNode node, string method, string name, CraftSource source, Func<ReadItem> resolve, CancellationToken ct)
    {
        var unlimited = UnlimitedRetries();

        for (var attempt = 1; unlimited || attempt <= 2; attempt++)
        {
            if (attempt > 1)
            {
                ct.ThrowIfCancellationRequested();
                if (!GuardsOk(source, out var reason)) { Log($"{reason} - aborting run."); return false; }
                if (!await WaitForCalmPing(name, ct)) return false;
            }

            // Snapshot per attempt: if a first apply lands after its timeout, the retry's baseline owns it
            // and the retry's own apply is still verified against the newer value.
            var before = _reader.ReadCounter(source);
            if (before < 0) { Log("Can't read the item's surface state - aborting run."); return false; }

            // The slot's change stamp (and the currency stock) now, so the acknowledgement can be pinned to
            // THIS slot and THIS currency rather than to "something in the inventory changed".
            var slotBefore = resolve();
            if (slotBefore?.Data == null) { Log($"{name}: can't read the item before applying - aborting run."); return false; }
            var versionBefore = slotBefore.Version;
            var stockBefore = StockOf(method, source);
            var modsBefore = DescribeMods(slotBefore.Data);

            // A held-Shift sequence outlives the item: the next item starts with Shift still down and the currency
            // still armed, so the cached click point must move to the new item - otherwise the click lands on
            // the PREVIOUS item, which may just have finished with exactly the roll we wanted.
            RetargetHeldClick(item);

            // When a held-Shift currency runs out and we fall through to the next one, _armedMethod no longer
            // matches and ArmAndApply re-arms (releasing the old Shift) - so switching essences just works.
            var result = _shiftHeld && CursorOccupied() && _armedMethod == method
                ? await ApplyClick(input, ct)
                : await ArmAndApply(input, currency, item, node, method, ct);

            if (result == ApplyResult.InputFailed) return false;

            if (result == ApplyResult.Clicked)
            {
                _spent[method] = _spent.GetValueOrDefault(method) + 1;

                // The wait scales with the live ping.
                var ackWait = AckTimeoutMs();
                var acked = await WaitFor(() =>
                {
                    var now = _reader.ReadCounter(source);
                    return now >= 0 && now != before;
                }, ackWait, ct);

                if (acked)
                {
                    var landing = await ConfirmApplyLanded(method, name, source, resolve, versionBefore, stockBefore, modsBefore, ct);
                    if (landing == ApplyLanding.Landed) return true;
                    if (landing == ApplyLanding.Misclick) return false;

                    // Refused: the server answered but did nothing, so it isn't a spend. Retried like an arm
                    // failure - once by default, without limit when the toggle is on.
                    _spent[method] = Math.Max(0, _spent.GetValueOrDefault(method) - 1);
                    Log($"{name}: '{method}' was refused by the game" + (unlimited ? " - retrying." : attempt == 1 ? " - retrying once." : "."));
                }
                else if (!unlimited)
                {
                    // A click is NEVER re-sent: a slow server and a lost click look identical from here, and a
                    // second click would consume another orb and roll the item twice once the lag clears -
                    // destroying a good roll before any Check sees it. Abort instead.
                    Log($"{name}: server never acknowledged '{method}' within {ackWait} ms (ping {Latency()} ms). Not re-clicking - a second click would roll the item twice once the lag clears. Aborting run.");
                    return false;
                }
                else
                {
                    // Unlimited retries: treat it as nothing having happened - not a spend - and try the whole apply again.
                    Log($"{name}: server never acknowledged '{method}' within {ackWait} ms (ping {Latency()} ms) - retrying (unlimited retries on).");
                    _spent[method] = Math.Max(0, _spent.GetValueOrDefault(method) - 1);
                }
            }
            else
            {
                Log($"{name}: use-mode never armed after right-clicking '{method}'" +
                    (unlimited ? " - retrying." : attempt == 1 ? " - retrying once." : "."));
            }

            // Reset to a clean slate (Shift up, cursor free) so the retry re-arms from scratch.
            await ReleaseShiftAndCursor(input, ct);
        }

        Log($"{name}: '{method}' failed on both attempts - aborting run.");
        return false;
    }

    /// <summary>One application within an active held-Shift use-mode: a bare left-click on the item.</summary>
    private async SyncTask<ApplyResult> ApplyClick(IInputController input, CancellationToken ct)
    {
        // Held-shift spam: keep hitting the SAME point on the item (the cursor hasn't moved off it), so we
        // don't jiggle the mouse on every apply. _itemClickPos was set when this currency was armed.
        if (!await ClickAt(input, MouseButtons.Left, _itemClickPos, ct))
        {
            Log("Left-click (apply to item) failed.");
            return ApplyResult.InputFailed;
        }
        return ApplyResult.Clicked;
    }

    /// <summary>Selects <paramref name="method"/> with a right-click (clearing any leftover state first) and applies once.</summary>
    private async SyncTask<ApplyResult> ArmAndApply(IInputController input, ClickTarget currency, ClickTarget item,
        CraftNode node, string method, CancellationToken ct)
    {
        // Leftover Shift sequence for another method, or a stray armed cursor (user leftover, earlier
        // failure) that would swallow the right-click as a cancel.
        await ReleaseShiftAndCursor(input, ct);

        var currencyPos = ClickPos(currency);
        if (!OnScreen(currencyPos)) { Log("Refusing a currency click outside the game window - its position is stale."); return ApplyResult.InputFailed; }
        if (!await ClickAt(input, MouseButtons.Right, currencyPos, ct))
        {
            Log("Right-click (pick currency) failed.");
            return ApplyResult.InputFailed;
        }

        // Wait for the game to confirm the currency is armed before clicking the item; spend is only
        // counted once the apply click actually goes out. Click pacing itself comes from the input
        // controller's built-in humanized delays - no extra sleeps here.
        if (!await WaitFor(CursorOccupied, ArmTimeoutMs, ct)) return ApplyResult.NotArmed;
        _armedMethod = method;

        if (node.UseShift)
        {
            // Shift goes down after the right-click (a Shift+right-click could stack-split instead) and
            // stays down so the currency survives each use until ReleaseShiftAndCursor.
            if (!await input.KeyDown(Keys.ShiftKey, ct)) return ApplyResult.InputFailed;
            _shiftHeld = true;
        }

        // Fresh point on the item now that the cursor has come back from the currency; held applies reuse it.
        _itemClickPos = ClickPos(item);
        _armedItem = item;
        if (!OnScreen(_itemClickPos)) { Log("Refusing an item click outside the game window - its position is stale."); return ApplyResult.InputFailed; }
        if (!await ClickAt(input, MouseButtons.Left, _itemClickPos, ct))
        {
            Log("Left-click (apply to item) failed.");
            return ApplyResult.InputFailed;
        }

        if (!node.UseShift) _armedMethod = null; // single use-mode is consumed by the click
        return ApplyResult.Clicked;
    }

    /// <summary>
    /// Returns input state to neutral: releases a held Shift (the game then auto-deselects the currency)
    /// and falls back to Escape for anything still on the cursor.
    /// </summary>
    private async SyncTask<bool> ReleaseShiftAndCursor(IInputController input, CancellationToken ct)
    {
        _armedMethod = null;
        _armedItem = null;

        if (_shiftHeld)
        {
            _shiftHeld = false;
            await input.KeyUp(Keys.ShiftKey, false, ct);
            await WaitFor(() => !CursorOccupied(), EscapeTimeoutMs, ct);
        }

        return await DropUseMode(input, ct); // no-op when the cursor is already free
    }

    /// <summary>
    /// Run-end backstop: unconditionally lift every key the crafter can hold (Shift, left Ctrl), independent
    /// of the _shiftHeld flag, so nothing stays physically down after a run ends or aborts.
    /// releaseImmediately skips the hold-delay; a KeyUp on a key that isn't down is harmless.
    /// </summary>
    private static async SyncTask<bool> ReleaseHeldModifiers(IInputController input)
    {
        await input.KeyUp(Keys.ShiftKey, true, CancellationToken.None);
        await input.KeyUp(Keys.LControlKey, true, CancellationToken.None);
        return true;
    }

    /// <summary>Frame-checked wait (TaskUtils.CheckEveryFrame): false on timeout, throws on run abort.</summary>
    private static async SyncTask<bool> WaitFor(Func<bool> condition, int timeoutMs, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeoutMs);
        var ok = await TaskUtils.CheckEveryFrame(condition, cts.Token);
        ct.ThrowIfCancellationRequested();
        return ok;
    }

    // ---------------- guards + cursor recovery ----------------

    private bool GuardsOk(CraftSource source, out string reason)
    {
        // Focus only matters for OS input, which goes to whatever window is in front. Background input reaches
        // the game wherever its window is. Window.IsForeground, not IsForeGroundCache: the HUD's "Force Foreground"
        // setting makes the cache report true while the game is behind other windows.
        if (!_gc.Window.IsForeground() && !HumanizerUsesBackgroundInput()) { reason = "Game window lost focus"; return false; }
        // Items hop through the inventory in stash mode too, so it must stay open in both modes.
        if (_gc.IngameState?.IngameUi?.InventoryPanel?.IsVisible != true) { reason = "Inventory panel closed"; return false; }
        if (source == CraftSource.VisibleStash && _gc.IngameState?.IngameUi?.StashElement?.IsVisible != true) { reason = "Stash closed"; return false; }
        if ((_gc.Area?.CurrentArea?.Hash ?? 0) != _areaHash) { reason = "Area changed"; return false; }
        reason = null;
        return true;
    }

    /// <summary>True when the game cursor holds or is using an item (use-mode armed). With the Early League
    /// override on, the signal is the cursor element carrying a child (present only while an item is held or
    /// in use-mode) instead of Cursor.Action, whose offset goes stale in the core after some game patches.</summary>
    private bool CursorOccupied()
    {
        try
        {
            var cursor = _gc.IngameState?.IngameUi?.Cursor;
            if (cursor == null) return false;
            if (EarlyLeagueCursorOverride) return cursor.ChildCount > 0;
            return cursor.Action != MouseActionType.Free;
        }
        catch { return false; }
    }

    /// <summary>Presses Escape to drop an armed use-mode. No-op when the cursor is already free.</summary>
    private async SyncTask<bool> DropUseMode(IInputController input, CancellationToken ct)
    {
        if (!CursorOccupied()) return true;

        await input.KeyDown(Keys.Escape, ct);
        await input.KeyUp(Keys.Escape, false, CancellationToken.None);   // the key is down now - always lift it

        if (!await WaitFor(() => !CursorOccupied(), EscapeTimeoutMs, ct))
        {
            Log("Cursor still holds something after Escape - check the game.");
            return false;
        }
        return true;
    }

    /// <summary>
    /// The counter moving proves that SOMETHING on the surface changed - not that it was the intended item, nor
    /// that anything was applied at all (a refused use bumps it too). The authoritative signal is the tracked
    /// slot's change stamp (the counter value at its last write): our item rewritten = the apply landed, so
    /// the item's contents never need comparing. The chosen currency's stack count is consulted only when the
    /// item was NOT rewritten, to tell a neighbouring item having been rolled (stock dropped: misclick, abort)
    /// from the game refusing the apply (nothing dropped: retryable). Stack counts never veto a rewritten
    /// item - StackInfo reads are not reliable enough for that, and a misread would abort a good apply.
    /// One exception: the server ALSO bumps the slot stamp when it refuses the use ("failed to apply"), with the
    /// item untouched. So a moved stamp with the stock intact AND the mods identical to the pre-apply snapshot
    /// is a refusal, not a rewrite (a real reroll landing on the exact same mods and values is negligible).
    /// A surface without server slots falls back to the stack count alone. Each wait is brief (the core's
    /// reads can lag the server by a frame or two).
    /// </summary>
    private async SyncTask<ApplyLanding> ConfirmApplyLanded(string method, string name, CraftSource source,
        Func<ReadItem> resolve, int versionBefore, int stockBefore, string modsBefore, CancellationToken ct)
    {
        if (versionBefore >= 0)
        {
            if (await WaitFor(() => resolve() is { Version: >= 0 } now && now.Version != versionBefore, AckTimeoutMs(), ct))
            {
                var stockDropped = stockBefore > 0 && StockOf(method, source) < stockBefore;
                if (!stockDropped)
                {
                    var after = resolve()?.Data;
                    if (after != null && DescribeMods(after) == modsBefore)
                    {
                        Log($"{name}: the game refused '{method}' - nothing was consumed and the item is unchanged (slot stamp moved, mods identical).");
                        return ApplyLanding.Refused;
                    }
                    if (VerboseLog() && stockBefore > 0)
                        Log($"{name}: item rewritten, but the '{method}' stack count didn't drop (stack reads can lag or misread) - continuing.");
                }
                return ApplyLanding.Landed;
            }

            // Our item is untouched. Stock gone = the click rolled something else; stock intact = the server
            // answered the use request with a refusal (the "currency can't be used" game bug) and nothing happened.
            if (stockBefore > 0 && StockOf(method, source) < stockBefore)
            {
                Log($"{name}: '{method}' was consumed but this item's slot was not rewritten - the click probably landed on a neighbouring item. Aborting run.");
                return ApplyLanding.Misclick;
            }
            Log($"{name}: the game refused '{method}' - nothing was consumed and the item is unchanged.");
            return ApplyLanding.Refused;
        }

        // No slot stamp on this surface: the stack count is all there is.
        if (stockBefore > 0 && !await WaitFor(() => StockOf(method, source) < stockBefore, AckTimeoutMs(), ct))
        {
            Log($"{name}: the game refused '{method}' - nothing was consumed.");
            return ApplyLanding.Refused;
        }
        return ApplyLanding.Landed;
    }

    /// <summary>Total stock of a currency on the item's surface (all stacks summed), 0 when none.</summary>
    private int StockOf(string method, CraftSource source)
    {
        try
        {
            return _reader.ReadStock(source).TryGetValue(method, out var stack) ? stack.Count : 0;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>Rarity plus every explicit mod as id(values), e.g. "Rare IncreasedSpirit5(48)".</summary>
    private static string DescribeMods(ItemData data)
    {
        try
        {
            var mods = data.ModsInfo?.ExplicitMods;
            if (mods == null || mods.Count == 0) return $"{data.Rarity} (no explicit mods)";
            return $"{data.Rarity} " + string.Join(", ", mods.Select(m =>
                m == null ? "?" : $"{m.RawName}({string.Join("/", m.Values ?? new List<int>())})"));
        }
        catch { return "(unreadable)"; }
    }

    /// <summary>Points the cached held-Shift click at <paramref name="item"/> if it was computed for another item
    /// (or none). Same item: keep the point, so spam applies don't jiggle the mouse.</summary>
    private void RetargetHeldClick(ClickTarget item)
    {
        if (_armedItem is { } armed && armed.Center == item.Center && armed.Size == item.Size) return;
        _itemClickPos = ClickPos(item);
        _armedItem = item;
    }

    // ---------------- helpers ----------------

    /// <summary>The first of <paramref name="methods"/> (in priority order) that still has a stack with stock on
    /// the item's surface, paired with that stack. Null when none of them have any left (= out of currency).</summary>
    private (string Method, CurrencyStack Stack)? FirstAvailable(IReadOnlyList<string> methods, CraftSource source)
    {
        var map = _reader.ReadStock(source);
        foreach (var m in methods)
            if (!string.IsNullOrEmpty(m) && map.TryGetValue(m, out var stack) && stack.Count > 0)
                return (m, stack);
        return null;
    }

    private static string DescribeMethods(IReadOnlyList<string> methods) =>
        methods.Count == 1 ? $"'{methods[0]}'" : "all selected currencies (" + string.Join(", ", methods) + ")";

    private Vector2 WindowOffset()
    {
        var rect = _gc.Window.GetWindowRectangle();
        return new Vector2(rect.TopLeft.X, rect.TopLeft.Y);
    }

    /// <summary>Backstop: true when <paramref name="screenPos"/> is inside the game window. A click computed
    /// from a garbage rect (e.g. a server-projected stash slot) must be refused, not sent - a click at a
    /// random spot can drop, use or vendor who-knows-what.</summary>
    private bool OnScreen(Vector2 screenPos)
    {
        var rect = _gc.Window.GetWindowRectangle();
        return screenPos.X >= rect.TopLeft.X && screenPos.X < rect.BottomRight.X &&
               screenPos.Y >= rect.TopLeft.Y && screenPos.Y < rect.BottomRight.Y;
    }

    /// <summary>A randomised screen-space click point inside the target's rect, kept <see cref="ClickMarginPx"/>
    /// clear of the edges so repeated applies don't always strike the same pixel, then offset to the window.</summary>
    private Vector2 ClickPos(ClickTarget target)
    {
        var hx = Math.Max(0f, target.Size.X / 2f - ClickMarginPx);
        var hy = Math.Max(0f, target.Size.Y / 2f - ClickMarginPx);
        var jx = (float)(Rng.NextDouble() * 2 - 1) * hx;
        var jy = (float)(Rng.NextDouble() * 2 - 1) * hy;
        return target.Center + new Vector2(jx, jy) + WindowOffset();
    }
}
