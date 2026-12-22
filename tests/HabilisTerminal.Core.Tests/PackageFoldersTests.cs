using HabilisTerminal.Core.Platform;

namespace HabilisTerminal.Core.Tests;

/// <summary>The Store version's private store (#491), with test folders in the place of AppData.</summary>
public class PackageFoldersTests
{
    [WindowsTheory]
    [InlineData(@"R\file.txt", @"R\file.txt", @"S\Roaming\file.txt")]
    [InlineData(@"R\new\deep\file.txt", @"R\new", @"S\Roaming\new")]
    [InlineData(@"L\new", @"L\new", @"S\Local\new")]
    [InlineData(@"R\Microsoft\new\a", @"R\Microsoft\new", @"S\Roaming\Microsoft\new")]
    [InlineData(@"L\Microsoft\new", @"L\Microsoft\new", @"S\Local\Microsoft\new")]
    [InlineData(@"R\Microsoft\Windows\Start Menu\Programs\a.lnk", @"R\Microsoft\Windows\Start Menu\Programs\a.lnk", @"S\Roaming\Microsoft\Windows\Start Menu\Programs\a.lnk")]
    [InlineData(@"R", null, null)]
    [InlineData(@"L\Microsoft", null, null)]
    [InlineData(@"R\HabilisTerminal\settings.json", null, null)]
    [InlineData(@"L\VoronkovLabs\x", null, null)]
    [InlineData(@"Rx\file.txt", null, null)]
    [InlineData(@"elsewhere\file.txt", null, null)]
    public void Finds_the_redirected_item(string path, string? real, string? store)
    {
        const string Root = @"C:\t\";
        var folders = new PackageFolders(Root + "S", Root + "R", Root + "L");
        var expected = real is null ? null : ((string, string)?)(Root + real, Root + store);
        Assert.Equal(expected, folders.Find(Root + path));
        Assert.Equal(expected, folders.Find(@"\\?\" + Root + path));
    }

    [WindowsTheory]
    [InlineData("plain.txt")]
    [InlineData("with space & 100% !x! ^(1).txt")]
    [InlineData("имя 'файла'.txt")]
    public void Moves_a_file_to_the_real_place(string name)
    {
        using var sandbox = new TestSandbox();
        var (folders, store, real) = Make(sandbox);
        File.WriteAllText(Path.Combine(store, name), "text");

        folders.MoveOut(Path.Combine(real, name));

        Assert.Equal("text", File.ReadAllText(Path.Combine(real, name)));
        Assert.False(File.Exists(Path.Combine(store, name)));
    }

    [WindowsFact]
    public void Moves_a_folder_whole_and_a_hidden_file_with_its_attributes()
    {
        using var sandbox = new TestSandbox();
        var (folders, store, real) = Make(sandbox);
        Directory.CreateDirectory(Path.Combine(store, "tree", "sub"));
        File.WriteAllText(Path.Combine(store, "tree", "sub", "a.txt"), "a");
        File.WriteAllText(Path.Combine(store, "hidden.ini"), "h");
        File.SetAttributes(Path.Combine(store, "hidden.ini"), FileAttributes.Hidden | FileAttributes.ReadOnly);

        folders.MoveOut(Path.Combine(real, "tree", "sub"));
        folders.MoveOut(Path.Combine(real, "hidden.ini"));

        Assert.Equal("a", File.ReadAllText(Path.Combine(real, "tree", "sub", "a.txt")));
        var hidden = Path.Combine(real, "hidden.ini");
        Assert.Equal(FileAttributes.Hidden | FileAttributes.ReadOnly, File.GetAttributes(hidden) & (FileAttributes.Hidden | FileAttributes.ReadOnly));
        File.SetAttributes(hidden, FileAttributes.Normal);
    }

    [WindowsFact]
    public void A_private_file_takes_the_place_of_the_real_one_but_a_folder_is_never_put_inside_another()
    {
        using var sandbox = new TestSandbox();
        var (folders, store, real) = Make(sandbox);
        File.WriteAllText(Path.Combine(store, "a.ini"), "new");
        File.WriteAllText(Path.Combine(real, "a.ini"), "old");
        Directory.CreateDirectory(Path.Combine(store, "both"));
        Directory.CreateDirectory(Path.Combine(real, "both"));

        folders.MoveOut(Path.Combine(real, "a.ini"));
        Assert.Equal("new", File.ReadAllText(Path.Combine(real, "a.ini")));
        Assert.Throws<IOException>(() => folders.MoveOut(Path.Combine(real, "both")));
        Assert.True(Directory.Exists(Path.Combine(store, "both")));
        Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(real, "both")));
    }

    [WindowsFact]
    public void Nothing_in_the_store_means_nothing_to_do()
    {
        using var sandbox = new TestSandbox();
        var (folders, _, real) = Make(sandbox);
        File.WriteAllText(Path.Combine(real, "a.txt"), "real");

        folders.MoveOut(Path.Combine(real, "a.txt"));

        Assert.Equal("real", File.ReadAllText(Path.Combine(real, "a.txt")));
    }

    private static (PackageFolders Folders, string Store, string Real) Make(TestSandbox sandbox)
    {
        var store = Path.Combine(sandbox.Path, "store");
        var real = Path.Combine(sandbox.Path, "real");
        Directory.CreateDirectory(Path.Combine(store, "Roaming"));
        Directory.CreateDirectory(real);
        return (new PackageFolders(store, real, Path.Combine(sandbox.Path, "local")), Path.Combine(store, "Roaming"), real);
    }
}
