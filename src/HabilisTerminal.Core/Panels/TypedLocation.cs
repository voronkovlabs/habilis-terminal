namespace HabilisTerminal.Core.Panels;

/// <summary>A place pasted into a menu's filter (issue #142): a local or network path, or a plugin's address.</summary>
public static class TypedLocation
{
    /// <summary>Without surrounding spaces and the quotes Explorer's "Copy as path" adds.</summary>
    public static string Clean(string text)
    {
        var clean = text.Trim();
        return clean.Length >= 2 && clean[0] == clean[^1] && clean[0] is '"' or '\'' ? clean[1..^1].Trim() : clean;
    }

    /// <summary>
    /// A full path (<c>C:\x</c>, <c>C:/x</c>, <c>\\server\share</c>; on a Mac <c>/x</c>); what only names something, or a
    /// bare <c>C:</c>, is not.
    /// </summary>
    public static bool IsPath(string text) => Path.IsPathFullyQualified(ToSystemPath(text));

    /// <summary>
    /// A computer alone, <c>\\server</c>: a full path to .NET, yet no folder; a plugin lists what it shares (#496).
    /// </summary>
    public static bool IsServer(string text)
    {
        var path = ToSystemPath(text).TrimEnd('\\');
        return OperatingSystem.IsWindows() && path.Length > 2 && path.StartsWith(@"\\", StringComparison.Ordinal)
            && path[2] is not ('\\' or '?' or '.') && path.IndexOf('\\', 2) < 0;
    }

    /// <summary>On Windows forward slashes become backslashes; elsewhere a backslash is part of a name (#260).</summary>
    public static string ToSystemPath(string text) => OperatingSystem.IsWindows() ? text.Replace('/', '\\') : text;

    /// <summary>
    /// What <c>goto</c> in the console means (issue #152). The same as a paste into the drive menu, and as it is typed by
    /// hand in a shell, also relative to the shell's folder, with <c>~</c> and <c>%VARIABLES%</c>.
    /// </summary>
    /// <param name="isAddress">An address some plugin registered: it stays as it is.</param>
    public static string ForGoto(string text, string currentFolder, Func<string, bool> isAddress)
    {
        var clean = Environment.ExpandEnvironmentVariables(Clean(text));
        if (isAddress(clean))
        {
            return clean;
        }

        if (clean == "~" || clean.StartsWith("~\\", StringComparison.Ordinal) || clean.StartsWith("~/", StringComparison.Ordinal))
        {
            clean = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + clean[1..];
        }

        return IsPath(clean) ? clean : Path.GetFullPath(ToSystemPath(clean), currentFolder);
    }
}
