using System.Runtime.InteropServices;
using HabilisTerminal.Core.Viewing;

namespace HabilisTerminal.Core.Tests;

/// <summary>F3 on one folder: the real size next to the size with every hard link counted (#460).</summary>
public class DirectorySizeDetailsTests
{
    [Fact]
    public void Hard_links_count_once_and_a_name_outside_keeps_the_space_after_a_delete()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var sandbox = new TestSandbox();
        var root = Directory.CreateDirectory(Path.Combine(sandbox.Path, "tree")).FullName;
        Directory.CreateDirectory(Path.Combine(root, "sub"));
        var shared = Write(Path.Combine(root, "shared.bin"), 10_000);
        Link(Path.Combine(root, "sub", "shared-again.bin"), shared);
        Link(Path.Combine(root, "shared-third.bin"), shared);
        var outside = Write(Path.Combine(root, "outside.bin"), 5_000);
        Link(Path.Combine(sandbox.Path, "outside-name.bin"), outside);
        Write(Path.Combine(root, "plain.bin"), 3_000);

        var (totals, details) = DirectorySize.ComputeDetailed(root);

        Assert.Equal(5, totals.Files);
        Assert.NotNull(details);
        Assert.Equal((3 * 10_000) + 5_000 + 3_000, details.AllNames);
        Assert.Equal(10_000 + 5_000 + 3_000, details.Unique);
        Assert.Equal(1, details.LinkedFiles);
        Assert.Equal(1, details.LinkedOutside);
        Assert.Equal(0, details.Unknown);
        Assert.True(details.OnDisk >= details.Unique, $"on disk {details.OnDisk}");
        Assert.True(details.Freed < details.OnDisk && details.Freed >= 13_000, $"freed {details.Freed} of {details.OnDisk}");

        // The fast path (by name, no handle) answered on NTFS: it did not fall back.
        var fallback = Type.GetType("HabilisTerminal.Core.Platform.Windows.WindowsFileSystem, HabilisTerminal.Core")!
            .GetField("_statByNameFails", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        Assert.False((bool)fallback.GetValue(null)!);
    }

    [Fact]
    public void Folder_sizes_count_a_file_with_several_names_once_unless_the_setting_is_off()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var sandbox = new TestSandbox();
        var root = Directory.CreateDirectory(Path.Combine(sandbox.Path, "tree")).FullName;
        Directory.CreateDirectory(Path.Combine(root, "sub"));
        var shared = Write(Path.Combine(root, "shared.bin"), 10_000);
        Link(Path.Combine(root, "sub", "again.bin"), shared);
        Write(Path.Combine(root, "plain.bin"), 3_000);

        var once = new DirectorySize.Walk(root, linksOnce: true);
        once.Run();
        var everyName = new DirectorySize.Walk(root, linksOnce: false);
        everyName.Run();

        Assert.Equal(new DirectorySize.Result(13_000, 3, 1, 0), once.Totals);
        Assert.Equal(new DirectorySize.Result(23_000, 3, 1, 0), everyName.Totals);
        Assert.Null(once.Details);
    }

    [Fact]
    public void A_plain_count_has_no_details()
    {
        using var sandbox = new TestSandbox();
        Write(Path.Combine(sandbox.Path, "a.bin"), 10);

        var walk = new DirectorySize.Walk(sandbox.Path);
        walk.Run();

        Assert.Null(walk.Details);
        Assert.Equal(10, walk.Totals.Bytes);
    }

    private static string Write(string path, int size)
    {
        File.WriteAllBytes(path, new byte[size]);
        return path;
    }

    private static void Link(string name, string existing)
    {
        if (!CreateHardLink(name, existing, IntPtr.Zero))
        {
            throw new IOException($"CreateHardLink failed: {Marshal.GetLastWin32Error()}");
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string fileName, string existingFileName, IntPtr securityAttributes);
}
