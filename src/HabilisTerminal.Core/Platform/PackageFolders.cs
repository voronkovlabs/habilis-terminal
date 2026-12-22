using System.ComponentModel;
using System.Diagnostics;

namespace HabilisTerminal.Core.Platform;

/// <summary>
/// The Microsoft Store package and AppData (#455). Windows puts what a packaged app creates directly in Roaming, Local
/// or their Microsoft folders into the package's private store: the panels show it, other programs do not, and uninstall
/// deletes it. Everything deeper, inside a folder that exists, is real. So whatever creates a file or folder for the user
/// calls <see cref="Settle"/> afterwards, and an item that landed in the store moves to the real place. The app cannot
/// do that itself, but a program it starts runs outside the package.
/// </summary>
/// <param name="store">The package's LocalCache folder.</param>
/// <param name="roaming">The user's real AppData\Roaming.</param>
/// <param name="local">The user's real AppData\Local.</param>
public sealed class PackageFolders(string store, string roaming, string local)
{
    /// <summary>The folders whose new direct children Windows redirects, deepest first.</summary>
    private readonly (string Real, string Private)[] _roots =
    [
        (Path.Combine(roaming, @"Microsoft\Windows\Start Menu\Programs"), Path.Combine(store, @"Roaming\Microsoft\Windows\Start Menu\Programs")),
        (Path.Combine(roaming, "Microsoft"), Path.Combine(store, @"Roaming\Microsoft")),
        (Path.Combine(local, "Microsoft"), Path.Combine(store, @"Local\Microsoft")),
        (roaming, Path.Combine(store, "Roaming")),
        (local, Path.Combine(store, "Local")),
    ];

    /// <summary>The app's own data may stay private: it goes with the app, as Windows means it to.</summary>
    private readonly string[] _own =
    [
        Path.Combine(roaming, Settings.AppPaths.ProductFolder),
        Path.Combine(local, Settings.AppPaths.CompanyFolder),
    ];

    /// <summary>Set at the start of a packaged app; null everywhere else, and then nothing happens.</summary>
    public static PackageFolders? Current { get; set; }

    /// <summary>After <paramref name="path"/> was created: moves it, or the new folder it is in, to the real place.</summary>
    /// <exception cref="IOException">It stays in the private store.</exception>
    public static void Settle(string path) => Current?.MoveOut(path);

    /// <summary>The item in a redirected folder that <paramref name="path"/> is or lies in, and its place in the store.</summary>
    internal (string Real, string Private)? Find(string path)
    {
        var full = Path.GetFullPath(FileSystem.LongPath.ToDisplay(path));
        foreach (var (real, @private) in _roots)
        {
            if (string.Equals(full, real, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            if (!full.StartsWith(real + '\\', StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var name = full[(real.Length + 1)..].Split('\\')[0];
            var item = Path.Combine(real, name);

            // The Microsoft folders are roots of their own, never items to move.
            return name.Length == 0 || _own.Contains(item, StringComparer.OrdinalIgnoreCase) || _roots.Any(r => string.Equals(r.Real, item, StringComparison.OrdinalIgnoreCase))
                ? null
                : (item, Path.Combine(@private, name));
        }

        return null;
    }

    internal void MoveOut(string path)
    {
        if (Find(path) is not { } item || !Path.Exists(item.Private))
        {
            return;
        }

        // cmd's move does not see hidden and system files.
        const FileAttributes Unseen = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReadOnly;
        var attributes = File.GetAttributes(item.Private);
        if ((attributes & Unseen) != 0)
        {
            File.SetAttributes(item.Private, attributes & ~Unseen);
        }

        // The paths go in the environment and are put in by delayed expansion, so no character in a name is read as code.
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
        {
            Arguments = "/d /v:on /c \"if exist \"!HABI_TO!\\\" (exit 3) else (move /y \"!HABI_FROM!\" \"!HABI_TO!\" >nul 2>nul & exit !errorlevel!)\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Environment.SystemDirectory,
        };
        info.Environment["HABI_FROM"] = item.Private;
        info.Environment["HABI_TO"] = item.Real;
        var moved = false;
        try
        {
            using var process = Process.Start(info);
            moved = process is not null && process.WaitForExit(TimeSpan.FromSeconds(30)) && process.ExitCode == 0;
        }
        catch (Win32Exception)
        {
            // Said below.
        }

        if ((attributes & Unseen) != 0)
        {
            File.SetAttributes(moved ? item.Real : item.Private, attributes);
        }

        if (!moved)
        {
            throw new IOException($"'{Path.GetFileName(item.Real)}' was created, but Windows keeps it in the private store of the Store version of Habilis Terminal: other programs do not see it. Create it from the console instead.");
        }
    }
}
