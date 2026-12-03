using HabilisTerminal.App.Widgets;

namespace HabilisTerminal.App.Tests;

/// <summary>Issue #437: the "Insert date" button of Create folder and New file.</summary>
public class InsertDateTests
{
    [Fact]
    public void The_date_is_year_month_day() => Assert.Equal("2026-01-05", OperationDialogs.Today(new DateTime(2026, 1, 5, 23, 59, 0)));

    [Theory]
    [InlineData("", 0, 0, "D", 1)]
    [InlineData("notes", 0, 0, "Dnotes", 1)]
    [InlineData("notes", 5, 5, "notesD", 6)]
    [InlineData("ab", 1, 1, "aDb", 2)]
    [InlineData("abcd", 1, 3, "aDd", 2)]
    [InlineData("abcd", 3, 1, "aDd", 2)]
    [InlineData("ab", 7, 9, "abD", 3)]
    public void The_date_goes_at_the_caret_or_in_place_of_the_selection(string text, int start, int end, string expected, int caret)
    {
        var result = OperationDialogs.InsertAt(text, start, end, "D");
        Assert.Equal(expected, result.Text);
        Assert.Equal(caret, result.Caret);
    }

    [Fact]
    public void An_empty_box_takes_the_date() => Assert.Equal(("2026-12-03", 10), OperationDialogs.InsertAt(null, 0, 0, "2026-12-03"));
}
