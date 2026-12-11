using HabilisTerminal.Core.FileSystem;
using HabilisTerminal.Core.Interop;
using HabilisTerminal.Core.Operations;

namespace HabilisTerminal.Core.Tests;

/// <summary>Alt+F6: links as Far's Link dialog makes them (#461).</summary>
public class LinkCreatorTests
{
    [Fact]
    public void A_hard_link_is_another_name_of_the_same_file()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var sandbox = new TestSandbox();
        var file = Path.Combine(sandbox.Path, "data.txt");
        File.WriteAllText(file, "one");
        var link = Path.Combine(sandbox.Path, "other", "copy.txt");

        LinkCreator.Create(file, link, NewLinkType.HardLink);

        Assert.Equal(2, NativeFile.HardLinkCount(file));
        File.WriteAllText(link, "two");
        Assert.Equal("two", File.ReadAllText(file));
    }

    [Fact]
    public void A_junction_leads_to_the_folder()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var sandbox = new TestSandbox();
        var folder = Directory.CreateDirectory(Path.Combine(sandbox.Path, "real")).FullName;
        File.WriteAllText(Path.Combine(folder, "inside.txt"), "x");
        var link = Path.Combine(sandbox.Path, "via");

        LinkCreator.Create(folder, link, NewLinkType.Junction);

        Assert.Equal(LinkKind.Junction, LinkInfo.KindOfPath(link));
        Assert.True(File.Exists(Path.Combine(link, "inside.txt")));
    }

    [Fact]
    public void A_symbolic_link_is_made_or_the_missing_privilege_is_explained()
    {
        using var sandbox = new TestSandbox();
        var file = Path.Combine(sandbox.Path, "data.txt");
        File.WriteAllText(file, "one");
        var link = Path.Combine(sandbox.Path, "data-link.txt");

        try
        {
            LinkCreator.Create(file, link, NewLinkType.SymbolicLink);
            Assert.Equal(file, new FileInfo(link).LinkTarget);
        }
        catch (IOException ex)
        {
            // Without the privilege the app offers administrator rights for it (#463).
            Assert.IsType<LinkElevationRequiredException>(ex);
            Assert.Contains("Developer Mode", ex.Message);
        }
    }

    [Fact]
    public void The_administrator_helper_makes_the_links_from_its_command_line_and_reports_each()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var sandbox = new TestSandbox();
        var file = Path.Combine(sandbox.Path, "data.txt");
        File.WriteAllText(file, "x");
        var folder = Directory.CreateDirectory(Path.Combine(sandbox.Path, "real")).FullName;
        var results = Path.Combine(sandbox.Path, "results.txt");
        var args = LinkCreator.HelperArguments(
        [
            (file, Path.Combine(sandbox.Path, "hard.txt"), NewLinkType.HardLink),
            (folder, Path.Combine(sandbox.Path, "via"), NewLinkType.Junction),
            (folder, Path.Combine(sandbox.Path, "bad"), NewLinkType.HardLink),
        ], results);

        Assert.Equal(1, LinkCreator.RunHelper(args));

        var lines = LinkCreator.ReadResults(results, 4);
        Assert.Null(lines[0]);
        Assert.Null(lines[1]);
        Assert.Contains("only to a file", lines[2]);
        Assert.Contains("did not make it", lines[3]);
        Assert.Equal(2, NativeFile.HardLinkCount(file));
        Assert.Equal(LinkKind.Junction, LinkInfo.KindOfPath(Path.Combine(sandbox.Path, "via")));

        // The results go only to a new file, and a command line it cannot read does nothing.
        Assert.Throws<IOException>(() => LinkCreator.RunHelper(args));
        Assert.Equal(2, LinkCreator.RunHelper([LinkCreator.HelperArgument, results, "HardLink", file]));
        Assert.Equal(2, LinkCreator.RunHelper(["--other", results]));
    }

    [Fact]
    public void Wrong_types_and_taken_names_are_refused_in_plain_words()
    {
        using var sandbox = new TestSandbox();
        var folder = Directory.CreateDirectory(Path.Combine(sandbox.Path, "folder")).FullName;
        var file = Path.Combine(sandbox.Path, "file.txt");
        File.WriteAllText(file, "x");

        Assert.Contains("only to a file", Assert.Throws<IOException>(() => LinkCreator.Create(folder, Path.Combine(sandbox.Path, "h"), NewLinkType.HardLink)).Message);
        Assert.Contains("only to a folder", Assert.Throws<IOException>(() => LinkCreator.Create(file, Path.Combine(sandbox.Path, "j"), NewLinkType.Junction)).Message);
        Assert.Contains("whole disk", Assert.Throws<IOException>(() => LinkCreator.Create(folder, Path.Combine(sandbox.Path, "m"), NewLinkType.MountPoint)).Message);
        Assert.Contains("already exists", Assert.Throws<IOException>(() => LinkCreator.Create(file, folder, NewLinkType.SymbolicLink)).Message);
        Assert.False(Directory.Exists(Path.Combine(sandbox.Path, "h")));
        Assert.False(Directory.Exists(Path.Combine(sandbox.Path, "j")));
    }

    [Fact]
    public void The_destination_is_a_folder_or_the_link_itself_as_with_a_copy()
    {
        using var sandbox = new TestSandbox();
        var here = sandbox.Path;
        var target = Directory.CreateDirectory(Path.Combine(here, "target")).FullName;
        var a = Path.Combine(here, "a.txt");
        var b = Path.Combine(here, "b.txt");

        // An existing folder, with or without the separator: the source's own name inside.
        Assert.Equal([(a, Path.Combine(target, "a.txt"))], LinkCreator.Plan([a], here, target, multiple: false));
        Assert.Equal([(a, Path.Combine(target, "a.txt"))], LinkCreator.Plan([a], here, "target", multiple: false));

        // Another name for one item: the link itself; a trailing separator: a folder to be made.
        Assert.Equal([(a, Path.Combine(target, "renamed.txt"))], LinkCreator.Plan([a], here, @"target\renamed.txt", multiple: false));
        Assert.Equal([(a, Path.Combine(here, "new", "a.txt"))], LinkCreator.Plan([a], here, @"new\", multiple: false));

        // Several items to a new name: a folder of that name.
        Assert.Equal([(a, Path.Combine(here, "box", "a.txt")), (b, Path.Combine(here, "box", "b.txt"))], LinkCreator.Plan([a, b], here, "box", multiple: false));

        // Several destinations only when asked; empty parts are skipped.
        Assert.Equal([(a, Path.Combine(target, "a.txt")), (a, Path.Combine(here, "x.txt"))], LinkCreator.Plan([a], here, "target; x.txt;", multiple: true));
        Assert.Single(LinkCreator.Plan([a], here, "target;x.txt", multiple: false));
    }

    [Fact]
    public void The_list_offers_only_types_that_can_work_with_the_default_first()
    {
        using var sandbox = new TestSandbox();
        var folder = Directory.CreateDirectory(Path.Combine(sandbox.Path, "folder")).FullName;
        var file = Path.Combine(sandbox.Path, "file.txt");
        File.WriteAllText(file, "x");

        Assert.Equal([NewLinkType.HardLink, NewLinkType.SymbolicLink], LinkCreator.TypesFor([file]));
        Assert.Equal([NewLinkType.Junction, NewLinkType.SymbolicLink], LinkCreator.TypesFor([folder]));
        Assert.Equal([NewLinkType.SymbolicLink], LinkCreator.TypesFor([file, folder]));
        if (OperatingSystem.IsWindows())
        {
            var root = Path.GetPathRoot(sandbox.Path)!;
            Assert.Equal(NewLinkType.MountPoint, LinkCreator.TypesFor([root])[0]);
            Assert.True(LinkCreator.IsVolumeRoot(root));
            Assert.False(LinkCreator.IsVolumeRoot(folder));
            Assert.Equal($"Drive {char.ToUpperInvariant(root[0])}", LinkCreator.NameOf(root));
        }
    }
}
