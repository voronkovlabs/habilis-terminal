using System.Text;

namespace HabilisTerminal.Core.Commands;

/// <summary>A key the console's PSReadLine binds, as <c>Get-PSReadLineKeyHandler -Bound</c> lists it.</summary>
public sealed record ShellKeyBinding(string Key, string Function, string? Description = null);

/// <summary>
/// The app's keys that PowerShell binds too (issue #431), with who gets each: the keys the command line hands back
/// go to PowerShell while it has text and to the panel when it is empty; the others are the panel's while it has the
/// keys and PowerShell's in the console.
/// </summary>
public static class KeyConflicts
{
    private static readonly HashSet<string> WorkspaceSections = new(StringComparer.Ordinal)
    {
        CommandCatalog.Layout, CommandCatalog.Navigation, CommandCatalog.Selection, CommandCatalog.Files, CommandCatalog.Panels,
        CommandCatalog.CommandLine, CommandCatalog.Window,
    };

    /// <summary>
    /// One spelling for the app's keys: "Shift+Ctrl+e" becomes "Ctrl+Shift+E", "Ctrl+PageUp" becomes "Ctrl+PgUp".
    /// Letters are taken as they are; PSReadLine's spelling, where a capital means Shift, is <see cref="NormalizeShell"/>.
    /// </summary>
    public static string Normalize(string chord)
    {
        ArgumentNullException.ThrowIfNull(chord);
        var parts = chord.Length > 1 && chord.EndsWith('+') ? [.. chord[..^2].Split('+'), "+"] : chord.Split('+');
        bool ctrl = false, alt = false, shift = false;
        var key = parts[^1].Trim();
        foreach (var part in parts[..^1])
        {
            switch (part.Trim().ToUpperInvariant())
            {
                case "CTRL" or "CONTROL":
                    ctrl = true;
                    break;
                case "ALT":
                    alt = true;
                    break;
                case "SHIFT":
                    shift = true;
                    break;
            }
        }

        if (key.Length == 1 && char.IsAsciiLetter(key[0]))
        {
            key = key.ToUpperInvariant();
        }
        else
        {
            key = key.ToUpperInvariant() switch
            {
                "PAGEUP" or "PGUP" or "PRIOR" => "PgUp",
                "PAGEDOWN" or "PGDN" or "NEXT" => "PgDn",
                "LEFTARROW" or "LEFT" => "Left",
                "RIGHTARROW" or "RIGHT" => "Right",
                "UPARROW" or "UP" => "Up",
                "DOWNARROW" or "DOWN" => "Down",
                "SPACEBAR" or "SPACE" => "Space",
                "INSERT" or "INS" => "Ins",
                "DELETE" or "DEL" => "Del",
                "ESCAPE" or "ESC" => "Esc",
                "BACKSPACE" or "BACK" => "Backspace",
                "ENTER" or "RETURN" => "Enter",
                _ => key.Length > 1 ? char.ToUpperInvariant(key[0]) + key[1..] : key,
            };
        }

        var text = new StringBuilder();
        if (ctrl)
        {
            text.Append("Ctrl+");
        }

        if (alt)
        {
            text.Append("Alt+");
        }

        if (shift)
        {
            text.Append("Shift+");
        }

        return text.Append(key).ToString();
    }

    /// <summary>A PSReadLine chord in the common spelling: there a capital letter with Ctrl or Alt means Shift.</summary>
    public static string NormalizeShell(string chord)
    {
        ArgumentNullException.ThrowIfNull(chord);
        var normalized = Normalize(chord);
        var last = chord.TrimEnd()[^1];
        var withModifier = chord.Contains("Ctrl", StringComparison.OrdinalIgnoreCase) || chord.Contains("Alt", StringComparison.OrdinalIgnoreCase);
        if (chord.Length > 1 && char.IsAsciiLetterUpper(last) && chord[^2] == '+' && withModifier && !normalized.Contains("Shift+", StringComparison.Ordinal))
        {
            normalized = normalized[..normalized.LastIndexOf('+')] + "+Shift+" + normalized[(normalized.LastIndexOf('+') + 1)..];
            normalized = Normalize(normalized);
        }

        return normalized;
    }

    /// <summary>The report: one row per key both use, the shared ones first.</summary>
    public static string Report(IEnumerable<AppCommand> commands, IEnumerable<ShellKeyBinding> shell, IEnumerable<string> sharedKeys)
    {
        ArgumentNullException.ThrowIfNull(commands);
        ArgumentNullException.ThrowIfNull(shell);
        ArgumentNullException.ThrowIfNull(sharedKeys);
        var shared = new HashSet<string>(sharedKeys.Select(Normalize), StringComparer.Ordinal);
        var app = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var command in commands.Where(c => c.Keys is not null && WorkspaceSections.Contains(c.Section)))
        {
            foreach (var key in command.Keys!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                app.TryAdd(Normalize(key), command.Title);
            }
        }

        var rows = shell
            .Select(b => (Key: NormalizeShell(b.Key), b.Function))
            .Where(b => app.ContainsKey(b.Key))
            .GroupBy(b => b.Key, StringComparer.Ordinal)
            .Select(g => (g.Key, App: app[g.Key], Shell: string.Join(", ", g.Select(b => b.Function).Distinct(StringComparer.Ordinal)), Shared: shared.Contains(g.Key)))
            .OrderBy(r => r.Shared ? 0 : 1)
            .ThenBy(r => r.Key, StringComparer.Ordinal)
            .ToList();

        var text = new StringBuilder();
        text.AppendLine("Keys both Habilis Terminal and the console's PowerShell (PSReadLine and the profile) use.");
        text.AppendLine("While a panel has the keys:");
        text.AppendLine("  shared: PowerShell gets the key while the command line has text, the panel when it is empty;");
        text.AppendLine("  app:    the panel gets it; PowerShell gets it only in the console (click into it, or Esc on an empty line).");
        text.AppendLine();
        if (rows.Count == 0)
        {
            text.AppendLine("None.");
            return text.ToString();
        }

        var keyWidth = Math.Max(4, rows.Max(r => r.Key.Length)) + 2;
        var appWidth = Math.Max(16, rows.Max(r => r.App.Length)) + 2;
        text.Append("Key".PadRight(keyWidth)).Append("Who".PadRight(8)).Append("Habilis Terminal".PadRight(appWidth)).AppendLine("PowerShell");
        foreach (var (key, appTitle, shellFunction, isShared) in rows)
        {
            text.Append(key.PadRight(keyWidth)).Append((isShared ? "shared" : "app").PadRight(8)).Append(appTitle.PadRight(appWidth)).AppendLine(shellFunction);
        }

        return text.ToString();
    }
}
