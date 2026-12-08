using System;
using System.Collections.Generic;
using System.Numerics;
using ExileCore2;
using ExileCore2.PoEMemory.Components;
using ItemFilterLibrary;

namespace MyBigCrafter.Data;

public enum CraftSource { Inventory, VisibleStash }

/// <summary>A click destination: a slot's screen center and size, so callers can click a random point
/// inside it (with an edge margin) rather than always the exact center.</summary>
public readonly record struct ClickTarget(Vector2 Center, Vector2 Size);

/// <summary>An item read from the game with its on-screen rect (for later clicking) and source.
/// <see cref="HasRect"/> is false for items surfaced only from a special tab's ServerInventory: the core
/// computes those slot rects against the player inventory panel, so for stash slots they point at random
/// (often offscreen) spots - such an item is read-only until a fresh read finds its rendered element.</summary>
public sealed class ReadItem
{
    public ItemData Data { get; init; }
    public Vector2 Center { get; init; }
    public Vector2 Size { get; init; }
    public CraftSource Source { get; init; }
    public bool HasRect { get; init; } = true;
    /// <summary>The server slot's change stamp: the surface's ServerRequestCounter value at the moment this
    /// slot was last written (currency applied, stack consumed, item moved in). Compare two reads of the same
    /// slot to know whether THAT item changed. -1 when the item was not read from a server slot.</summary>
    public int Version { get; init; } = -1;
    public ClickTarget Target => new(Center, Size);
}

/// <summary>
/// Reads items (as <see cref="ItemData"/>) from the player inventory or the currently visible stash tab,
/// together with a screen-space click center. Call from Tick (constructs ItemData — keep out of Render).
/// </summary>
public sealed class ItemReader
{
    private const float SlotTolerance = 25f; // squared px distance to re-find an item by its slot center

    private readonly GameController _gc;

    public ItemReader(GameController gc) => _gc = gc;

    /// <summary>
    /// The player inventory's server change counter: the server bumps it for every item event in this
    /// inventory (currency applied, stack consumed, item moved in/out). -1 when unreadable. Stash tab
    /// inventories carry their own counter - same mechanism.
    /// </summary>
    public int ReadInventoryCounter()
    {
        try
        {
            var inventories = _gc?.IngameState?.Data?.ServerData?.PlayerInventories;
            if (inventories == null || inventories.Count == 0) return -1;
            return inventories[0]?.Inventory?.ServerRequestCounter ?? -1;
        }
        catch { return -1; }
    }

    /// <summary>The currently visible stash tab's server change counter (the currency tab while crafting in it). -1 when unreadable.</summary>
    public int ReadVisibleStashCounter()
    {
        try
        {
            return _gc?.IngameState?.IngameUi?.StashElement?.VisibleStash?.ServerInventory?.ServerRequestCounter ?? -1;
        }
        catch { return -1; }
    }

    /// <summary>The change counter for the surface an item lives on (inventory or the currency tab).</summary>
    public int ReadCounter(CraftSource source) => source switch
    {
        CraftSource.VisibleStash => ReadVisibleStashCounter(),
        _ => ReadInventoryCounter(),
    };

    /// <summary>Re-reads just the item occupying the slot at <paramref name="center"/> on the given surface; only that slot's ItemData is built.</summary>
    public ReadItem ReadAt(CraftSource source, Vector2 center) => source switch
    {
        CraftSource.VisibleStash => ReadVisibleStashAt(center),
        _ => ReadInventoryAt(center),
    };

    /// <summary>
    /// Re-reads just the inventory item occupying the slot at <paramref name="center"/> (screen-space center
    /// from a prior read). Only the matching slot's ItemData is built.
    /// </summary>
    public ReadItem ReadInventoryAt(Vector2 center)
    {
        var inventories = _gc?.IngameState?.Data?.ServerData?.PlayerInventories;
        if (inventories == null || inventories.Count == 0) return null;

        var items = inventories[0]?.Inventory?.InventorySlotItems;
        if (items == null) return null;

        foreach (var slot in items)
        {
            if (slot?.Item == null || slot.Address == 0) continue;

            var rect = slot.GetClientRect();
            var c = new Vector2(rect.Center.X, rect.Center.Y);
            if (Vector2.DistanceSquared(c, center) > SlotTolerance) continue;

            try { return new ReadItem { Data = new ItemData(slot.Item, _gc), Center = c, Size = new Vector2(rect.Width, rect.Height), Source = CraftSource.Inventory, Version = slot.Version }; }
            catch { return null; }
        }

        return null;
    }

    /// <summary>Positional re-read of one item in the visible stash tab (the currency tab during stash crafting).</summary>
    public ReadItem ReadVisibleStashAt(Vector2 center)
    {
        var visible = _gc?.IngameState?.IngameUi?.StashElement is { IsVisible: true } s ? s.VisibleStash : null;
        if (visible == null) return null;

        var items = visible.VisibleInventoryItems;
        if (items != null)
            foreach (var slot in items)
            {
                if (slot?.Item == null || slot.Address == 0) continue;
                var rect = slot.GetClientRect();
                var c = new Vector2(rect.Center.X, rect.Center.Y);
                if (Vector2.DistanceSquared(c, center) > SlotTolerance) continue;
                try { return new ReadItem { Data = new ItemData(slot.Item, _gc), Center = c, Size = new Vector2(rect.Width, rect.Height), Source = CraftSource.VisibleStash, Version = VersionOf(visible.ServerInventory?.InventorySlotItems, slot.Item.Address) }; }
                catch { return null; }
            }

        // Special tabs (Currency, ...) keep the craft item in a generic slot whose rendered element can lag
        // a frame or two. Its ServerInventory rect is computed against the player inventory panel (core
        // quirk), so it can't be matched by position - but the craft slot holds at most one Mods-bearing
        // item, so when it is unique it IS the item tracked at <paramref name="center"/>. Returned with the
        // caller's center and no rect: good for reading, never for clicking.
        var server = visible.ServerInventory?.InventorySlotItems;
        if (server != null)
        {
            ExileCore2.PoEMemory.MemoryObjects.ServerInventory.InventSlotItem only = null;
            foreach (var slot in server)
            {
                if (slot?.Item == null || slot.Address == 0 || !slot.Item.HasComponent<Mods>()) continue;
                if (only != null) return null; // several craftables (normal tab) - positional identity impossible
                only = slot;
            }
            if (only != null)
                try { return new ReadItem { Data = new ItemData(only.Item, _gc), Center = center, Size = Vector2.Zero, Source = CraftSource.VisibleStash, HasRect = false, Version = only.Version }; }
                catch { return null; }
        }

        return null;
    }

    public List<ReadItem> Read(CraftSource source) => source switch
    {
        CraftSource.VisibleStash => ReadVisibleStash(),
        _ => ReadInventory(),
    };

    public List<ReadItem> ReadInventory()
    {
        var result = new List<ReadItem>();
        var inventories = _gc?.IngameState?.Data?.ServerData?.PlayerInventories;
        if (inventories == null || inventories.Count == 0) return result;

        var items = inventories[0]?.Inventory?.InventorySlotItems;
        if (items == null) return result;

        foreach (var slot in items)
        {
            if (slot?.Item == null || slot.Address == 0) continue;
            ItemData data;
            try { data = new ItemData(slot.Item, _gc); } catch { continue; }

            var rect = slot.GetClientRect();
            result.Add(new ReadItem
            {
                Data = data,
                Center = new Vector2(rect.Center.X, rect.Center.Y),
                Size = new Vector2(rect.Width, rect.Height),
                Source = CraftSource.Inventory,
                Version = slot.Version,
            });
        }

        SortByPosition(result);
        return result;
    }

    public List<ReadItem> ReadVisibleStash()
    {
        var result = new List<ReadItem>();
        var visible = _gc?.IngameState?.IngameUi?.StashElement is { IsVisible: true } s ? s.VisibleStash : null;
        if (visible == null) return result;

        var seen = new HashSet<long>();

        // Normal tabs render every item here. Special tabs (Currency, Essence, ...) only list their dedicated
        // slots - the single generic slot that holds an arbitrary craft item is NOT in this list.
        var items = visible.VisibleInventoryItems;
        if (items != null)
            foreach (var slot in items)
            {
                if (slot?.Item == null || slot.Address == 0) continue;
                ItemData data;
                try { data = new ItemData(slot.Item, _gc); } catch { continue; }
                seen.Add(slot.Item.Address);
                var rect = slot.GetClientRect();
                result.Add(new ReadItem
                {
                    Data = data,
                    Center = new Vector2(rect.Center.X, rect.Center.Y),
                    Size = new Vector2(rect.Width, rect.Height),
                    Source = CraftSource.VisibleStash,
                    Version = VersionOf(visible.ServerInventory?.InventorySlotItems, slot.Item.Address),
                });
            }

        // Recover the generic-slot craft item from ServerInventory (where special tabs keep it until its
        // rendered element shows up). It's the one item with a Mods component - currency and fragments have
        // none. Its server-slot rect is NOT used: the core computes InventSlotItem rects against the player
        // inventory panel, so for stash slots they point at random (often offscreen) spots. HasRect=false
        // marks the item read-only until a later read finds its rendered element.
        var server = visible.ServerInventory?.InventorySlotItems;
        if (server != null)
            foreach (var slot in server)
            {
                if (slot?.Item == null || slot.Address == 0) continue;
                if (!seen.Add(slot.Item.Address)) continue;       // already taken from the rendered list
                if (!slot.Item.HasComponent<Mods>()) continue;    // skip currency / fragments
                ItemData data;
                try { data = new ItemData(slot.Item, _gc); } catch { continue; }
                result.Add(new ReadItem
                {
                    Data = data,
                    Center = Vector2.Zero,
                    Size = Vector2.Zero,
                    Source = CraftSource.VisibleStash,
                    HasRect = false,
                    Version = slot.Version,
                });
            }

        SortByPosition(result);
        return result;
    }

    /// <summary>The change stamp of the server slot holding the entity at <paramref name="itemAddress"/>. Rendered
    /// stash elements carry no stamp themselves; the server slot with the same entity does. -1 when not found.</summary>
    private static int VersionOf(IList<ExileCore2.PoEMemory.MemoryObjects.ServerInventory.InventSlotItem> slots, long itemAddress)
    {
        try
        {
            if (slots == null || itemAddress == 0) return -1;
            foreach (var s in slots)
                if (s?.Item != null && s.Item.Address == itemAddress) return s.Version;
        }
        catch { /* unreadable list - no stamp */ }
        return -1;
    }

    private static void SortByPosition(List<ReadItem> items) => SortByPosition(items, i => (i.Center, i.Size, i.HasRect));

    /// <summary>Orders items the way a person would work through a grid: the top-left item first, then down
    /// its column, then the next column to the right. The core lists server inventory slots in storage order,
    /// which looks random on screen. Items without a rendered rect sort last, in their original order.</summary>
    private static void SortByPosition<T>(List<T> items, Func<T, (Vector2 Center, Vector2 Size, bool HasRect)> geometry)
    {
        if (items.Count < 2) return;
        // Stable: decorate with the original index so equal keys keep their order.
        var keyed = new List<(int Rect, int Col, int Row, int Index, T Item)>(items.Count);
        for (var i = 0; i < items.Count; i++)
        {
            var (center, size, hasRect) = geometry(items[i]);
            var left = (int)Math.Round(center.X - size.X / 2f);
            var top = (int)Math.Round(center.Y - size.Y / 2f);
            keyed.Add((hasRect ? 0 : 1, left, top, i, items[i]));
        }
        keyed.Sort((a, b) =>
        {
            var c = a.Rect.CompareTo(b.Rect);
            if (c == 0) c = a.Col.CompareTo(b.Col);
            if (c == 0) c = a.Row.CompareTo(b.Row);
            return c != 0 ? c : a.Index.CompareTo(b.Index);
        });
        for (var i = 0; i < keyed.Count; i++) items[i] = keyed[i].Item;
    }

    /// <summary>The single craftable item in the visible (currency) tab: the one with a Mods component
    /// (currency / fragments have none) - the reliable way to spot a base, unlike StackInfo. Preferred
    /// from the rendered list (real NormalInventoryItem rect); the ServerInventory generic slot is the
    /// fallback. Null when the tab holds no craft item.</summary>
    public ReadItem ReadStashCraftable()
    {
        var visible = _gc?.IngameState?.IngameUi?.StashElement is { IsVisible: true } s ? s.VisibleStash : null;
        if (visible == null) return null;

        var rendered = visible.VisibleInventoryItems;
        if (rendered != null)
            foreach (var slot in rendered)
                if (slot?.Item != null && slot.Address != 0 && slot.Item.HasComponent<Mods>())
                {
                    var rect = slot.GetClientRect();
                    try { return new ReadItem { Data = new ItemData(slot.Item, _gc), Center = new Vector2(rect.Center.X, rect.Center.Y), Size = new Vector2(rect.Width, rect.Height), Source = CraftSource.VisibleStash, Version = VersionOf(visible.ServerInventory?.InventorySlotItems, slot.Item.Address) }; }
                    catch { return null; }
                }

        // Server fallback carries no usable rect (see ReadVisibleStash) - occupancy can be detected from it,
        // but clicking must wait for the rendered element (HasRect).
        var server = visible.ServerInventory?.InventorySlotItems;
        if (server != null)
            foreach (var slot in server)
                if (slot?.Item != null && slot.Address != 0 && slot.Item.HasComponent<Mods>())
                {
                    try { return new ReadItem { Data = new ItemData(slot.Item, _gc), Center = Vector2.Zero, Size = Vector2.Zero, Source = CraftSource.VisibleStash, HasRect = false, Version = slot.Version }; }
                    catch { return null; }
                }

        return null;
    }

    /// <summary>Occupied inventory slot centers right now (positions only - no ItemData is built). Snapshot
    /// before moving an item INTO the inventory, then locate where it landed with
    /// <see cref="FindInventoryItemNotAt"/>.</summary>
    public List<Vector2> ReadInventoryCells()
    {
        var cells = new List<Vector2>();
        foreach (var slot in InventorySlots())
        {
            var rect = slot.GetClientRect();
            cells.Add(new Vector2(rect.Center.X, rect.Center.Y));
        }
        return cells;
    }

    /// <summary>The inventory item occupying a slot that is in none of <paramref name="occupied"/> - i.e. the
    /// item that landed after a move in. Identified purely by position, never by its looks, so a similar item
    /// that was already sitting in the inventory can't be mistaken for the moved one. Polled every frame while
    /// a move is in flight, so slots are matched by rect first and only the new slot's ItemData is built.</summary>
    public ReadItem FindInventoryItemNotAt(IReadOnlyCollection<Vector2> occupied)
    {
        var fresh = new List<(Vector2 Center, Vector2 Size, ExileCore2.PoEMemory.MemoryObjects.ServerInventory.InventSlotItem Slot)>();
        foreach (var slot in InventorySlots())
        {
            var rect = slot.GetClientRect();
            var center = new Vector2(rect.Center.X, rect.Center.Y);
            var taken = false;
            foreach (var c in occupied)
                if (Vector2.DistanceSquared(c, center) <= SlotTolerance) { taken = true; break; }
            if (!taken) fresh.Add((center, new Vector2(rect.Width, rect.Height), slot));
        }

        SortByPosition(fresh, f => (f.Center, f.Size, true));
        foreach (var f in fresh)
        {
            try { return new ReadItem { Data = new ItemData(f.Slot.Item, _gc), Center = f.Center, Size = f.Size, Source = CraftSource.Inventory, Version = f.Slot.Version }; }
            catch { /* unreadable slot - try the next, as ReadInventory skips it */ }
        }
        return null;
    }

    /// <summary>The player inventory's occupied server slots.</summary>
    private IEnumerable<ExileCore2.PoEMemory.MemoryObjects.ServerInventory.InventSlotItem> InventorySlots()
    {
        var inventories = _gc?.IngameState?.Data?.ServerData?.PlayerInventories;
        if (inventories == null || inventories.Count == 0) yield break;

        var items = inventories[0]?.Inventory?.InventorySlotItems;
        if (items == null) yield break;

        foreach (var slot in items)
            if (slot?.Item != null && slot.Address != 0)
                yield return slot;
    }

    // ---------------- currency stock (cheap reads) ----------------

    /// <summary>
    /// The currency stacks on a surface (BaseName -> summed count + the first stack's click target, in screen
    /// order), read from each slot's base name and Stack size alone. Those are exactly the values a full
    /// <see cref="Read"/> would carry (ItemData takes BaseName from BaseItemTypes.Translate(Path) and its stack
    /// count from Stack.Size, 0 without one), minus the cost of building a whole ItemData - mods, sockets,
    /// socketed gems - for every slot. Stock is polled every frame during apply verification and read on every
    /// apply, so that cost added up.
    /// </summary>
    public Dictionary<string, CurrencyStack> ReadStock(CraftSource source)
    {
        var stacks = new List<(string BaseName, int Count, Vector2 Center, Vector2 Size)>();

        if (source == CraftSource.Inventory)
        {
            foreach (var slot in InventorySlots())
            {
                var rect = slot.GetClientRect();
                AddStack(stacks, slot.Item, new Vector2(rect.Center.X, rect.Center.Y), new Vector2(rect.Width, rect.Height));
            }
        }
        else if (source == CraftSource.VisibleStash)
        {
            // Rendered slots only: the ServerInventory fallback in ReadVisibleStash adds just the generic-slot
            // craft item (a Mods-bearing base), never currency.
            var visible = _gc?.IngameState?.IngameUi?.StashElement is { IsVisible: true } s ? s.VisibleStash : null;
            var items = visible?.VisibleInventoryItems;
            if (items != null)
                foreach (var slot in items)
                {
                    if (slot?.Item == null || slot.Address == 0) continue;
                    var rect = slot.GetClientRect();
                    AddStack(stacks, slot.Item, new Vector2(rect.Center.X, rect.Center.Y), new Vector2(rect.Width, rect.Height));
                }
        }

        SortByPosition(stacks, st => (st.Center, st.Size, true));
        return CurrencyIndex.Build(stacks);
    }

    private void AddStack(List<(string BaseName, int Count, Vector2 Center, Vector2 Size)> stacks,
        ExileCore2.PoEMemory.MemoryObjects.Entity item, Vector2 center, Vector2 size)
    {
        try
        {
            var name = _gc.Files.BaseItemTypes.Translate(item.Path ?? string.Empty)?.BaseName;
            if (string.IsNullOrEmpty(name)) return;
            var count = item.TryGetComponent<Stack>(out var stack) ? stack.Size : 1;   // as ItemData's StackInfo?.Count ?? 1
            stacks.Add((name, count, center, size));
        }
        catch { /* unreadable slot - skipped, as a failed ItemData read is */ }
    }
}
