using HabilisTerminal.Core.Commands;

namespace HabilisTerminal.Core.Tests;

/// <summary>Issue #431: the app's keys against the console's PSReadLine bindings.</summary>
public class KeyConflictTests
{
    [Theory]
    [InlineData("Ctrl+PgUp", "Ctrl+PgUp")]
    [InlineData("Ctrl+PageUp", "Ctrl+PgUp")]
    [InlineData("Shift+Ctrl+e", "Ctrl+Shift+E")]
    [InlineData("Ctrl+LeftArrow", "Ctrl+Left")]
    [InlineData("Ctrl+Spacebar", "Ctrl+Space")]
    [InlineData("F8", "F8")]
    [InlineData("Ctrl+]", "Ctrl+]")]
    [InlineData("Alt+Shift+F9", "Alt+Shift+F9")]
    public void Keys_have_one_spelling(string chord, string expected) => Assert.Equal(expected, KeyConflicts.Normalize(chord));

    [Theory]
    [InlineData("Ctrl+a", "Ctrl+A")]
    [InlineData("Ctrl+C", "Ctrl+Shift+C")]
    [InlineData("Ctrl+Alt+?", "Ctrl+Alt+?")]
    [InlineData("Shift+F8", "Shift+F8")]
    [InlineData("Ctrl+PageDown", "Ctrl+PgDn")]
    public void A_capital_letter_in_psreadline_means_shift(string chord, string expected) => Assert.Equal(expected, KeyConflicts.NormalizeShell(chord));

    [Fact]
    public void The_report_lists_shared_keys_first_and_only_keys_both_use()
    {
        ShellKeyBinding[] shell =
        [
            new("F8", "HistorySearchBackward"),
            new("Ctrl+r", "ReverseSearchHistory"),
            new("Ctrl+a", "SelectAll"),
            new("Ctrl+w", "BackwardKillWord"),
            new("Ctrl+C", "Copy"),
        ];

        var report = KeyConflicts.Report(CommandCatalog.All, shell, ["F8", "Ctrl+A"]);
        var lines = report.Split('\n').Select(l => l.TrimEnd()).ToList();

        var f8 = lines.FindIndex(l => l.StartsWith("F8 ", StringComparison.Ordinal));
        var ctrlA = lines.FindIndex(l => l.StartsWith("Ctrl+A ", StringComparison.Ordinal));
        var ctrlR = lines.FindIndex(l => l.StartsWith("Ctrl+R ", StringComparison.Ordinal));
        Assert.True(f8 > 0 && ctrlA > 0 && ctrlR > 0);
        Assert.True(Math.Max(f8, ctrlA) < ctrlR);
        Assert.Contains("shared", lines[f8], StringComparison.Ordinal);
        Assert.Contains("HistorySearchBackward", lines[f8], StringComparison.Ordinal);
        Assert.Contains("app", lines[ctrlR], StringComparison.Ordinal);
        Assert.Contains("Re-read", lines[ctrlR], StringComparison.Ordinal);
        Assert.DoesNotContain(lines, l => l.StartsWith("Ctrl+W", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, l => l.Contains("Copy  ", StringComparison.Ordinal) && l.StartsWith("Ctrl+Shift+C", StringComparison.Ordinal) && l.Contains("shared", StringComparison.Ordinal));
    }
}
