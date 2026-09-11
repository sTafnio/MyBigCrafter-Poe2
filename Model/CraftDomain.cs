namespace MyBigCrafter.Model;

/// <summary>Maps a craft's category to the crafter's domain label (a display/requirement hint; the mod
/// pools themselves come from PoeModDataLib per base).</summary>
public static class CraftDomain
{
    public static string For(string itemClass, string category)
    {
        _ = itemClass;
        if (category == "Waystones") return "Area";  // waystone mods live in the Area mod domain
        if (category == "Flasks") return "Flask";
        if (category == "Jewels") return "Jewel";    // RePoE "misc" domain
        return "Item";
    }
}
