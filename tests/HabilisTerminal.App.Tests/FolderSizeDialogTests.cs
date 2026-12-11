using System.Globalization;
using HabilisTerminal.App.Widgets;
using HabilisTerminal.Core.Viewing;

namespace HabilisTerminal.App.Tests;

/// <summary>F3 on one folder: the rows of the size window (#460).</summary>
public class FolderSizeDialogTests
{
    [Fact]
    public void With_details_the_window_shows_all_four_sizes_and_the_link_notes()
    {
        var rows = OperationDialogs.FolderSizeRows(
            new DirectorySize.Result(18_000, 5, 1, 0),
            new DirectorySize.Details(18_000, 20_480, 12_288, 1, 1, 0, 38_000),
            CultureInfo.InvariantCulture);

        Assert.Equal(["Files", "Size, every name counted", "Unique data", "On disk", "Freed on delete"], rows.Select(r => r.Label));
        Assert.Equal("1 file has several names here", rows[2].Note);
        Assert.Equal("1 file also has a name outside", rows[4].Note);
        Assert.Equal("38,000 bytes", rows[1].Note);
    }

    [Fact]
    public void Without_details_only_the_size_is_shown()
    {
        var rows = OperationDialogs.FolderSizeRows(new DirectorySize.Result(10, 1, 0, 0), null, CultureInfo.InvariantCulture);

        Assert.Equal(["Files", "Size"], rows.Select(r => r.Label));
        Assert.Equal("0 folders", rows[0].Note);
    }
}
