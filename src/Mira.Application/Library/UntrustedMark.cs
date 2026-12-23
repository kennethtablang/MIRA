namespace Mira.Application.Library;

/// <summary>
/// Windows' "came from the internet" mark (Mark of the Web). Office opens marked files in Protected View with macros
/// blocked, and Windows warns before running marked programs. Backed-up files come from phones, so copies get it too.
/// </summary>
public static class UntrustedMark
{
    /// <summary>False if the drive can't store the mark (only NTFS can).</summary>
    public static bool TryAdd(string path)
    {
        try
        {
            File.WriteAllText(path + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n");
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return false;
        }
    }
}
