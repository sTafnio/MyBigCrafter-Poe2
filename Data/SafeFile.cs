using System.IO;

namespace MyBigCrafter.Data;

/// <summary>Crash-safe text writes. The content goes to a sibling temp file first, which then replaces the target
/// in one rename - so a crash, kill or full disk mid-write leaves the previous file intact instead of a truncated
/// one (a truncated craft fails to load, and quietly drops out of the queue).</summary>
internal static class SafeFile
{
    public static void WriteAllText(string path, string contents)
    {
        // ".tmp" suffix: never matches the "*.json" listing of saved crafts, even if a crash leaves it behind.
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, contents);
        File.Move(tmp, path, overwrite: true);
    }
}
