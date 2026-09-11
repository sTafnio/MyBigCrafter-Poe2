using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Windows.Forms;
using ExileCore2;
using ExileCore2.Shared;
using ExileCore2.Shared.Enums;
using ItemFilterLibrary;
using MyBigCrafter.Data;
using MyBigCrafter.Input;

namespace MyBigCrafter.Model;

/// <summary>
/// Auto-crafter for inventory mode (<see cref="Run"/>) and stash mode (<see cref="RunStash"/>). For each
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
    private enum CraftOutcome { Finished, Abandoned, Stop }

    private readonly GameController _gc;
    private readonly ItemReader _reader;
    private readonly List<string> _log = new();
    private readonly Dictionary<string, int> _spent = new(StringComparer.OrdinalIgnoreCase);
    private uint _areaHash;
    private string _armedMethod;   // currency currently selected in use-mode ("" = none)
    private bool _shiftHeld;       // we are holding Shift to keep _armedMethod selected across uses
    private ClickTarget? _armedItem;   // the item _itemClickPos was computed for - held-Shift applies must follow the item
    private Vector2 _itemClickPos; // cached jittered click point on the current item - kept fixed across
                                   // consecutive applies (no mouse jiggle); re-rolled only when we re-arm

    public CraftExecutor(GameController gc, ItemReader reader)
    {
        _gc = gc;
        _reader = reader;
    }

    public bool Running { get; private set; }
    public string CurrentItem { get; private set; } = "";
    public int Processed { get; private set; }
    public int Done { get; private set; }

    /// <summary>Currency consumed during the most recent run (base name -> count). Read after a run to record
    /// stats; reset at the start of each Run/RunStash.</summary>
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

    public async SyncTask<bool> Run(CraftPlan plan, CancellationToken ct)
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
            var start = plan.Graph?.Start;
            if (start == null || start.Next < 0)
            {
                Log("This craft's graph has no Start -> first node. Add a flow on the Graph tab.");
                return false;
            }

            var input = AcquireInput();
            if (input == null) return false;

            using (input)
            {
                try
                {
                    _areaHash = _gc.Area?.CurrentArea?.Hash ?? 0;

                    var matching = _reader.ReadInventory().Where(i => ItemMatcher.Matches(plan, i.Data)).ToList();
                    var items = matching.Where(i => GraphSimulator.WillCraft(plan, i.Data)).ToList();
                    LogWorkCount(items.Count, matching.Count - items.Count, "in inventory");

                    foreach (var item in items)
                    {
                        ct.ThrowIfCancellationRequested();
                        var outcome = await CraftItem(plan, item, input, ct);
                        Processed++;
                        if (outcome == CraftOutcome.Stop) { Log("Stopping run."); break; }
                    }

                    LogRunSummary();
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

            return true;
        }
        catch (OperationCanceledException) { Log("Aborted."); return false; }
        catch (Exception e) { Log("Error: " + e.Message); return false; }
        finally
        {
            Running = false;
            CurrentItem = "";
        }
    }

    /// <summary>
    /// Stash-mode run: crafts each matching item from the Input tab inside the Currency tab, then deposits
    /// finished items in the Output tab. One item at a time. Stops (leaving the in-progress item in the
    /// currency tab) on out-of-currency, a guard trip, a desync, or a craft that ends without Finish.
    /// </summary>
    public async SyncTask<bool> RunStash(CraftPlan plan, string inTab, string curTab, string outTab, CancellationToken ct)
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
            var start = plan.Graph?.Start;
            if (start == null || start.Next < 0)
            {
                Log("This craft's graph has no Start -> first node. Add a flow on the Graph tab.");
                return false;
            }

            var input = AcquireInput();
            if (input == null) return false;

            using (input)
            {
                try
                {
                    _areaHash = _gc.Area?.CurrentArea?.Hash ?? 0;
                    var stash = new StashController(_gc);

                    int inIdx = stash.ResolveIndex(inTab), curIdx = stash.ResolveIndex(curTab), outIdx = stash.ResolveIndex(outTab);
                    if (inIdx < 0 || curIdx < 0 || outIdx < 0)
                    {
                        Log($"Can't find the stash tabs (In='{inTab}', $='{curTab}', Out='{outTab}'). Open the stash and set them on the Settings page.");
                        return false;
                    }

                    // No preloading: every SwitchToTab below waits for its tab to load (WaitLoaded), and we
                    // never read a tab without switching to it first, so an unviewed tab loads on first use.
                    await StashLoop(plan, stash, inIdx, curIdx, outIdx, input, ct);
                    LogRunSummary();
                }
                finally
                {
                    try
                    {
                        await ReleaseShiftAndCursor(input, CancellationToken.None);
                        await ReleaseHeldModifiers(input);
                    }
                    catch (Exception e) { Log("Cursor recovery failed: " + e.Message); }
                }
            }

            return true;
        }
        catch (OperationCanceledException) { Log("Aborted."); return false; }
        catch (Exception e) { Log("Error: " + e.Message); return false; }
        finally
        {
            Running = false;
            CurrentItem = "";
        }
    }

    private async SyncTask<bool> StashLoop(CraftPlan plan, StashController stash,
        int inIdx, int curIdx, int outIdx, IInputController input, CancellationToken ct)
    {
        // Count the input-tab work up front (matching items that aren't already finished) so we can log a total
        // and stop without a final empty trip back to the input tab once they're all done.
        if (!await stash.SwitchToTab(inIdx, input, ct)) { Log("Couldn't switch to the input tab - stopping."); return false; }
        var inItems = _reader.ReadVisibleStash().Where(i => ItemMatcher.Matches(plan, i.Data)).ToList();
        var remaining = inItems.Count(i => GraphSimulator.WillCraft(plan, i.Data));
        LogWorkCount(remaining, inItems.Count - remaining, "in the input tab");

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (!GuardsOk(CraftSource.VisibleStash, out var reason)) { Log($"{reason} - aborting run."); return false; }

            // The currency tab is where crafting happens; make it visible and check whether a craftable
            // item is already sitting in it (left from a previous run, or one we just moved in). The tab
            // holds at most one craftable, so the occupant IS the work item whenever it fits the plan.
            if (!await stash.SwitchToTab(curIdx, input, ct)) { Log("Couldn't switch to the currency tab - stopping."); return false; }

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
                else
                {
                    // Something else occupies the craft slot - clear it out, or the next item can't be placed.
                    Log($"Currency tab holds a non-matching item ('{occupant.Data.BaseName}') - moving it to the inventory.");
                    if (!await MoveItem(input, occupant.Target, ct)) { Log("Couldn't clear the currency tab - stopping."); return false; }
                    continue; // slot is free now; re-evaluate from the top
                }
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
            if (outcome != CraftOutcome.Finished)
            {
                Log("Stopping run; the current item stays in the currency tab.");
                return false;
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

    // Live settings hooks (wired by the plugin before a run): input speed (click/key delays), mouse
    // travel speed, and mouse wobble, in percent.
    public Func<int> SpeedPercent { get; set; } = () => 100;
    public Func<int> MouseSpeedPercent { get; set; } = () => 100;
    public Func<int> WobblePercent { get; set; } = () => 100;

    /// <summary>Ping (ms) above which an apply is not started; the run waits for it to settle first (Settings).</summary>
    public Func<int> MaxLatencyMs { get; set; } = () => 1000;

    /// <summary>Detailed per-step log lines (what every Check evaluated) - Settings toggle.</summary>
    public Func<bool> VerboseLog { get; set; } = () => false;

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

    private IInputController AcquireInput()
    {
        var input = HumanizedInput.TryAcquire(SpeedPercent, MouseSpeedPercent, WobblePercent);
        if (input == null) { Log("Couldn't acquire the input lock (another run is still holding it)."); return null; }
        return input;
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
                if (!await input.Click(MouseButtons.Left, pos, ct)) { Log("Ctrl+click (move) failed."); return false; }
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
                    if (data == null) { Log($"{name}: item no longer present."); return CraftOutcome.Stop; }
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

                    if (!GuardsOk(source, out var reason)) { Log($"{reason} - aborting run."); return CraftOutcome.Stop; }

                    // Use the first selected currency that still has stock; only "out of currency" (stop) when
                    // every one of them is empty. Lets the user list several essences cheapest-first and spam.
                    var avail = FirstAvailable(methods, source);
                    if (avail == null)
                    {
                        Log($"Out of {DescribeMethods(methods)} - skipping the rest of this craft.");
                        return CraftOutcome.Stop;
                    }

                    if (Resolve() == null) { Log($"{name}: item no longer present."); return CraftOutcome.Stop; }

                    // Don't start an apply into a lag spike: its acknowledgement would take longer than any wait,
                    // and the clicks would queue up on the server.
                    if (!await WaitForCalmPing(name, ct)) return CraftOutcome.Stop;

                    if (!await ApplyVerified(input, avail.Value.Stack.Target, item.Target, current, avail.Value.Method, name, source, ResolveItem, ct))
                        return CraftOutcome.Stop;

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
    /// if the node asks for it). A missed click or unacknowledged apply gets the state cleared and one retry;
    /// failing that the run aborts - the on-screen state can no longer be trusted.
    /// </summary>
    private async SyncTask<bool> ApplyVerified(IInputController input, ClickTarget currency, ClickTarget item,
        CraftNode node, string method, string name, CraftSource source, Func<ReadItem> resolve, CancellationToken ct)
    {
        for (var attempt = 1; attempt <= 2; attempt++)
        {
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

                // The wait scales with the live ping. A click is NEVER re-sent: a slow server and a lost click
                // look identical from here, and a second click would consume another orb and roll the item twice
                // once the lag clears - destroying a good roll before any Check sees it. Abort instead.
                var ackWait = AckTimeoutMs();
                if (await WaitFor(() =>
                    {
                        var now = _reader.ReadCounter(source);
                        return now >= 0 && now != before;
                    }, ackWait, ct))
                    return await ConfirmApplyLanded(method, name, source, resolve, versionBefore, stockBefore, ct);
                Log($"{name}: server never acknowledged '{method}' within {ackWait} ms (ping {Latency()} ms). Not re-clicking - a second click would roll the item twice once the lag clears. Aborting run.");
                return false;
            }
            else
            {
                Log($"{name}: use-mode never armed after right-clicking '{method}'{(attempt == 1 ? " - retrying once." : ".")}");
            }

            // Reset to a clean slate (Shift up, cursor free) so the retry re-arms from scratch.
            await ReleaseShiftAndCursor(input, ct);
        }

        Log($"{name}: apply could not be verified - aborting run as desynced.");
        return false;
    }

    /// <summary>One application within an active held-Shift use-mode: a bare left-click on the item.</summary>
    private async SyncTask<ApplyResult> ApplyClick(IInputController input, CancellationToken ct)
    {
        // Held-shift spam: keep hitting the SAME point on the item (the cursor hasn't moved off it), so we
        // don't jiggle the mouse on every apply. _itemClickPos was set when this currency was armed.
        if (!await input.Click(MouseButtons.Left, _itemClickPos, ct))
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
        if (!await input.Click(MouseButtons.Right, currencyPos, ct))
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
        if (!await input.Click(MouseButtons.Left, _itemClickPos, ct))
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
        if (!_gc.IsForeGroundCache) { reason = "Game window lost focus"; return false; }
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
        await input.KeyUp(Keys.Escape, false, ct);

        if (!await WaitFor(() => !CursorOccupied(), EscapeTimeoutMs, ct))
        {
            Log("Cursor still holds something after Escape - check the game.");
            return false;
        }
        return true;
    }

    /// <summary>
    /// The counter moving proves that SOMETHING on the surface changed - not that it was the intended item or
    /// the intended currency. A click that drifts onto a neighbouring identical item, or onto the next
    /// currency stack, is acknowledged just the same, and the crafter would then keep re-reading an item that
    /// never changes while hammering another. So, after the acknowledgement, require both: the chosen
    /// currency's stock went down, and the tracked slot was rewritten - its server slot carries a change stamp
    /// (the counter value at its last write), so the item's contents never need comparing. A surface without
    /// server slots (a single-slot bench) skips the slot check. Each is polled briefly (the core's reads can lag
    /// the server by a frame or two). Either failing aborts the run - never retry, the currency was consumed somewhere.
    /// </summary>
    private async SyncTask<bool> ConfirmApplyLanded(string method, string name, CraftSource source,
        Func<ReadItem> resolve, int versionBefore, int stockBefore, CancellationToken ct)
    {
        if (stockBefore > 0 && !await WaitFor(() => StockOf(method, source) < stockBefore, AckTimeoutMs(), ct))
        {
            Log($"{name}: the game registered a change but no '{method}' was consumed - a different currency was probably picked up. Aborting run.");
            return false;
        }

        if (versionBefore < 0) return true;   // no server slot to check against
        if (!await WaitFor(() => resolve() is { Version: >= 0 } now && now.Version != versionBefore, AckTimeoutMs(), ct))
        {
            Log($"{name}: '{method}' was consumed but this item's slot was not rewritten - the click probably landed on a neighbouring item. Aborting run.");
            return false;
        }

        return true;
    }

    /// <summary>Total stock of a currency on the item's surface (all stacks summed), 0 when none.</summary>
    private int StockOf(string method, CraftSource source)
    {
        try
        {
            return CurrencyIndex.Build(_reader.Read(source)).TryGetValue(method, out var stack) ? stack.Count : 0;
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
        var map = CurrencyIndex.Build(_reader.Read(source));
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
