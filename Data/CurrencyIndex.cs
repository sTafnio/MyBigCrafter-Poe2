using System;
using System.Collections.Generic;
using System.Numerics;

namespace MyBigCrafter.Data;

/// <summary>A currency/essence stack found in a source, with total count and a click target (center + size).</summary>
public sealed class CurrencyStack
{
    public string BaseName { get; init; } = "";
    public int Count { get; init; }
    public Vector2 Center { get; init; }
    public Vector2 Size { get; init; }
    public ClickTarget Target => new(Center, Size);
}

/// <summary>Builds a BaseName -> stack lookup (currency available to apply). Stacks of the same currency are
/// summed; the click target is the first stack in the given order (callers pass slots in screen order).</summary>
public static class CurrencyIndex
{
    public static Dictionary<string, CurrencyStack> Build(IEnumerable<(string BaseName, int Count, Vector2 Center, Vector2 Size)> stacks)
    {
        var map = new Dictionary<string, CurrencyStack>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, count, center, size) in stacks)
        {
            if (string.IsNullOrEmpty(name)) continue;

            if (map.TryGetValue(name, out var existing))
                map[name] = new CurrencyStack { BaseName = name, Count = existing.Count + count, Center = existing.Center, Size = existing.Size };
            else
                map[name] = new CurrencyStack { BaseName = name, Count = count, Center = center, Size = size };
        }

        return map;
    }
}
