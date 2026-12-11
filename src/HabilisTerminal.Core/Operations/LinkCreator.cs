using System.ComponentModel;
using HabilisTerminal.Core.Interop;

namespace HabilisTerminal.Core.Operations;

/// <summary>What Alt+F6 makes (#461), as Far's Link dialog lists them.</summary>
public enum NewLinkType
{
    HardLink,
    Junction,
    SymbolicLink,
    MountPoint,
}

/// <summary>Alt+F6 (#461): links to files and folders, as Far makes them.</summary>
public static class LinkCreator
{
    private const int ErrorAccessDenied = 5;
    private const int ErrorNotSameDevice = 17;
    private const int ErrorPrivilegeNotHeld = 1314;

    /// <summary>The name in the dialog's list, as in Far.</summary>
    public static string Title(NewLinkType type) => type switch
    {
        NewLinkType.HardLink => "hard link",
        NewLinkType.Junction => "directory junction",
        NewLinkType.SymbolicLink => "symbolic link",
        NewLinkType.MountPoint => "volume mount point",
        _ => type.ToString(),
    };

    /// <summary>
    /// The types that can be made for these sources, the default first: a hard link for files, a junction for folders, a
    /// mount point only for the root of a disk. Far lists every type for everything; here a type that cannot work is left out.
    /// </summary>
    public static IReadOnlyList<NewLinkType> TypesFor(IReadOnlyList<string> sources)
    {
        var folders = sources.Count(s => Directory.Exists(s));
        if (sources.Count == 1 && IsVolumeRoot(sources[0]))
        {
            return [NewLinkType.MountPoint, NewLinkType.Junction, NewLinkType.SymbolicLink];
        }

        return folders == 0 ? [NewLinkType.HardLink, NewLinkType.SymbolicLink]
            : folders == sources.Count ? [NewLinkType.Junction, NewLinkType.SymbolicLink]
            : [NewLinkType.SymbolicLink];
    }

    /// <summary>Whether <paramref name="path"/> is the root of a local disk, such as <c>D:\</c>.</summary>
    public static bool IsVolumeRoot(string path)
    {
        var full = Path.GetFullPath(path);
        return OperatingSystem.IsWindows() && full.Length <= 3 && Path.GetPathRoot(full) is { } root
            && string.Equals(root.TrimEnd('\\'), full.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase) && full[0] != '\\';
    }

    /// <summary>
    /// Where each link goes. Destinations are relative to <paramref name="baseFolder"/>; with <paramref name="multiple"/>
    /// they are separated by ";". A destination ending in a separator, or an existing folder, gets a link per source under
    /// the source's name; another name is the link itself for one source, and a new folder for several.
    /// </summary>
    public static IReadOnlyList<(string Source, string Link)> Plan(IReadOnlyList<string> sources, string baseFolder, string destination, bool multiple)
    {
        var parts = multiple ? destination.Split(';') : [destination];
        var plan = new List<(string, string)>();
        foreach (var raw in parts)
        {
            var text = raw.Trim().Trim('"');
            if (text.Length == 0)
            {
                continue;
            }

            var full = Path.GetFullPath(Path.Combine(baseFolder, text));
            var intoFolder = text.EndsWith('\\') || text.EndsWith('/') || Directory.Exists(full) || sources.Count > 1;
            foreach (var source in sources)
            {
                plan.Add((source, intoFolder ? Path.Combine(full, NameOf(source)) : full));
            }
        }

        return plan;
    }

    /// <summary>The name a link to <paramref name="source"/> gets in a folder: its own, or the drive letter for a disk.</summary>
    public static string NameOf(string source)
    {
        var full = Path.GetFullPath(source);
        return IsVolumeRoot(full) ? $"Drive {char.ToUpperInvariant(full[0])}" : Path.GetFileName(full.TrimEnd('\\', '/'));
    }

    /// <summary>Makes one link; an <see cref="IOException"/> says in plain words why it could not be made.</summary>
    public static void Create(string source, string link, NewLinkType type)
    {
        source = Path.GetFullPath(source);
        link = Path.GetFullPath(link);
        var name = Path.GetFileName(link.TrimEnd('\\', '/'));
        if (File.Exists(link) || Directory.Exists(link) || new FileInfo(link).LinkTarget is not null)
        {
            throw new IOException($"'{name}' already exists.");
        }

        if (!File.Exists(source) && !Directory.Exists(source))
        {
            throw new IOException($"'{source}' does not exist.");
        }

        if (Path.GetDirectoryName(link) is { } parent)
        {
            Directory.CreateDirectory(parent);
        }

        try
        {
            switch (type)
            {
                case NewLinkType.HardLink:
                    if (Directory.Exists(source))
                    {
                        throw new IOException("A hard link can be made only to a file. Use a junction or a symbolic link for a folder.");
                    }

                    NativeFile.CreateHardLink(link, source);
                    break;

                case NewLinkType.Junction:
                    if (!Directory.Exists(source))
                    {
                        throw new IOException("A junction can lead only to a folder. Use a hard link or a symbolic link for a file.");
                    }

                    NativeFile.CreateJunction(link, source);
                    break;

                case NewLinkType.SymbolicLink:
                    if (Directory.Exists(source))
                    {
                        Directory.CreateSymbolicLink(link, source);
                    }
                    else
                    {
                        File.CreateSymbolicLink(link, source);
                    }

                    break;

                case NewLinkType.MountPoint:
                    if (!IsVolumeRoot(source))
                    {
                        throw new IOException("Only a whole disk can be mounted: open the root of the disk and press Alt+F6 on '..'.");
                    }

                    NativeFile.CreateMountPoint(link, source);
                    break;
            }
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException && Explain(ex, type) is { } text)
        {
            throw new IOException(text, ex);
        }
    }

    /// <summary>A plain reason for the usual failures, or null to keep the message as it is.</summary>
    private static string? Explain(Exception ex, NewLinkType type)
    {
        var code = ex is Win32Exception win32 ? win32.NativeErrorCode : ex.HResult & 0xFFFF;
        return code switch
        {
            ErrorPrivilegeNotHeld => "Windows makes symbolic links only in Developer Mode or for an administrator.",
            ErrorNotSameDevice => "A hard link must be on the same disk as the file.",
            ErrorAccessDenied when type == NewLinkType.MountPoint => "Mounting a disk needs an administrator.",
            _ when ex is Win32Exception => ex.Message,
            _ => null,
        };
    }
}
