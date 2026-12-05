using HabilisTerminal.Core.Commands;

namespace HabilisTerminal.App.Tests;

/// <summary>Shift+Enter on .. and on folders opens Explorer (issue #444).</summary>
public sealed class ShowFolderTests
{
    private static readonly string Here = Path.Combine(Path.GetTempPath(), "habi-tests", "show-folder");

    [Fact]
    public void ParentOpensThePanelsOwnFolder() =>
        Assert.Equal(Here, MainWindow.FolderToShow(Here, isParent: true, isDirectory: true, ".."));

    [Fact]
    public void FolderOpensItself() =>
        Assert.Equal(Path.Combine(Here, "src"), MainWindow.FolderToShow(Here, isParent: false, isDirectory: true, "src"));

    [Fact]
    public void FileOpensNoFolder() =>
        Assert.Null(MainWindow.FolderToShow(Here, isParent: false, isDirectory: false, "run.cmd"));

    [Theory]
    [InlineData(CursorKind.Parent, "Open this folder in Explorer")]
    [InlineData(CursorKind.Folder, "Open \"src\" in Explorer")]
    [InlineData(CursorKind.File, "Run in a new console of its own")]
    public void TheCommandLineOffersIt(CursorKind cursor, string title)
    {
        var command = CommandCatalog.All.Single(c => c.Id == "go.runDetached");
        var context = new CommandContext { Cursor = cursor, CursorName = "src" };
        Assert.True(command.AppliesWhen(context));
        Assert.Equal(title, command.TitleIn(context));
    }

    [Fact]
    public void NotInPluginPanels() =>
        Assert.False(CommandCatalog.All.Single(c => c.Id == "go.runDetached").AppliesWhen(new CommandContext { Cursor = CursorKind.Parent, ActiveIsPlugin = true }));
}
