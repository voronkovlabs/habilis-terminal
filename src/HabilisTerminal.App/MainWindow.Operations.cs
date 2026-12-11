using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Interactivity;
using HabilisTerminal.App.Operations;
using HabilisTerminal.App.Panels;
using HabilisTerminal.App.Widgets;
using HabilisTerminal.Core.Operations;
using HabilisTerminal.Core.FileSystem;

namespace HabilisTerminal.App;

/// <summary>File operations from the panels (SPEC §8): dialogs, background runs with progress, cursor rules.</summary>
public partial class MainWindow
{
    private readonly OperationScheduler _scheduler = new();
    private OperationToasts? _toasts;

    /// <summary>F8 / Del target: the Recycle Bin unless <c>deleteToRecycleBin</c> is off.</summary>
    private bool DeleteToRecycleBin => _settings.DeleteToRecycleBin;

    private OperationToasts Toasts => _toasts ??= new OperationToasts(this, Workspace);

    /// <summary>F5 / F6; with <paramref name="inPlace"/> (Shift) only the item under the cursor, prefilled with its name.</summary>
    private async Task CopyOrMoveAsync(FilePanel source, bool move, bool inPlace)
    {
        var entries = inPlace ? (source.State.Current.IsParent ? [] : [source.State.Current.Entry]) : source.State.TargetEntries();
        if (entries.Count == 0)
        {
            return;
        }

        var target = Other(source);
        var names = entries.Select(e => e.Name).ToArray();
        var initial = inPlace ? names[0] : target.CurrentPath.WithEndSeparator();
        var choice = OperationDialogs.CopyOrMove(this, move, names, initial);
        source.Focus();
        if (choice is not { } chosen)
        {
            return;
        }

        await RunLocalCopyAsync(source, target, move, names, chosen);
    }

    /// <summary>The copy or move itself, after the dialog: <paramref name="chosen"/> holds the destination as typed.</summary>
    private async Task RunLocalCopyAsync(FilePanel source, FilePanel target, bool move, IReadOnlyList<string> names, (string Destination, CopyOptions Options) chosen)
    {
        var destination = Path.IsPathRooted(chosen.Destination) ? chosen.Destination : Path.Combine(source.CurrentPath, chosen.Destination);
        var sources = names.Select(n => Path.Combine(source.CurrentPath, n)).ToArray();
        var title = $"{(move ? "Moving" : "Copying")} {(names.Count == 1 ? names[0] : $"{names.Count} items")}";
        var result = await RunAsync(title, [.. sources, destination], (handler, control) =>
            new CopyOperation(sources, destination, chosen.Options with { Threads = _settings.CopyThreads }, move, handler, control).Run());
        string[] changedPaths = move ? [.. sources, destination] : [destination];
        foreach (var changed in changedPaths)
        {
            FilePanel.InvalidateFolderSizes(changed);
        }

        source.State.Selection.Clear();
        await source.ReloadAsync();
        await target.ReloadAsync();
        if (result?.TargetPaths.LastOrDefault() is { } last)
        {
            // The cursor goes to the last copied item in whichever panel shows it (Far).
            foreach (var panel in new[] { target, source })
            {
                if (string.Equals(Path.GetDirectoryName(last), panel.CurrentPath.TrimEndSeparator(), StringComparison.OrdinalIgnoreCase))
                {
                    panel.State.TrySetCursor(Path.GetFileName(last));
                    panel.Refresh();
                    break;
                }
            }
        }
    }

    /// <summary>
    /// Alt+F6 (#461), as Far's Link dialog: links to the marked items or the one under the cursor ('..' is the folder
    /// itself), by default in the other panel's folder. The drive menu passes a disk to mount.
    /// </summary>
    private async Task CreateLinksAsync(FilePanel panel, IReadOnlyList<string>? sources = null, string? initialDestination = null)
    {
        if (panel.IsPlugin)
        {
            panel.Message = $"Not supported by {panel.Plugin!.Name}.";
            return;
        }

        var folder = panel.CurrentPath;
        if (sources is null)
        {
            var entries = panel.State.TargetEntries();
            sources = entries.Count > 0 ? [.. entries.Select(e => Path.Combine(folder, e.Name))]
                : panel.State.Count > 0 && panel.State.Current.IsParent ? [folder.TrimEndSeparator()]
                : [];
        }

        if (sources.Count == 0)
        {
            return;
        }

        var other = Other(panel);
        var initial = initialDestination ?? (other.IsPlugin ? folder : other.CurrentPath).WithEndSeparator();
        var names = sources.Select(LinkCreator.NameOf).ToArray();
        var choice = OperationDialogs.Link(this, names, initial, LinkCreator.TypesFor(sources));
        panel.Focus();
        if (choice is not { } chosen)
        {
            return;
        }

        var plan = LinkCreator.Plan(sources, folder, chosen.Destination, chosen.Multiple);
        string? last = null;
        for (var i = 0; i < plan.Count; i++)
        {
            var (source, link) = plan[i];
            try
            {
                await Task.Run(() => LinkCreator.Create(source, link, chosen.Type));
                last = link;
            }
            catch (LinkElevationRequiredException ex) when (OperatingSystem.IsWindows())
            {
                // As Far (#463): ask, then one administrator helper makes this link and the ones after it.
                var answer = OperationDialogs.AskElevation(this, link, ex.Message, plan.Count - i);
                panel.Focus();
                if (answer == false)
                {
                    continue;
                }

                if (answer == true)
                {
                    var rest = plan.Skip(i).Select(p => (p.Source, p.Link, chosen.Type)).ToArray();
                    var failures = new List<string>();
                    try
                    {
                        var results = await RunElevatedLinksAsync(rest);
                        for (var k = 0; k < rest.Length; k++)
                        {
                            if (results is null)
                            {
                                break;
                            }

                            if (results[k] is { } reason)
                            {
                                failures.Add($"{rest[k].Link}: {reason}");
                            }
                            else
                            {
                                last = rest[k].Link;
                            }
                        }
                    }
                    catch (Exception helper) when (helper is IOException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
                    {
                        failures.Add(helper.Message);
                    }

                    if (failures.Count > 0)
                    {
                        OperationDialogs.Message(this, "Create link", string.Join("\n", failures.Take(10)) + (failures.Count > 10 ? $"\n… and {failures.Count - 10} more" : string.Empty));
                        panel.Focus();
                    }
                }

                break;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or PlatformNotSupportedException)
            {
                OperationDialogs.Message(this, "Create link", $"{link}\n\n{ex.Message}");
                panel.Focus();
                break;
            }
        }

        panel.State.Selection.Clear();
        await panel.ReloadAsync();
        if (!other.IsPlugin)
        {
            await other.ReloadAsync();
        }

        if (last is not null)
        {
            // The cursor goes to the new link in whichever panel shows it, as after a copy.
            foreach (var shown in new[] { other, panel })
            {
                if (!shown.IsPlugin && string.Equals(Path.GetDirectoryName(last), shown.CurrentPath.TrimEndSeparator(), StringComparison.OrdinalIgnoreCase))
                {
                    shown.State.TrySetCursor(Path.GetFileName(last));
                    shown.Refresh();
                    break;
                }
            }
        }
    }

    /// <summary>
    /// Runs this program elevated (the UAC prompt) to make <paramref name="links"/> (#463). One reason or null per link,
    /// or null for all when the prompt was declined. Very long lists go in several runs, each with its prompt.
    /// </summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static async Task<IReadOnlyList<string?>?> RunElevatedLinksAsync((string Source, string Link, NewLinkType Type)[] links)
    {
        const int ErrorCancelled = 1223;
        const int MaxCommandLine = 30_000;
        var exe = Updates.StorePackage.IsPackaged
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps", "habi.exe")
            : Environment.ProcessPath ?? throw new IOException("The program's own path is not known.");
        var all = new List<string?>();
        var start = 0;
        while (start < links.Length)
        {
            var count = 0;
            for (var length = 0; start + count < links.Length && (count == 0 || length < MaxCommandLine); count++)
            {
                length += links[start + count].Source.Length + links[start + count].Link.Length + 40;
            }

            var chunk = links.Skip(start).Take(count).ToArray();
            var folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "habi-links-" + Guid.NewGuid().ToString("N"))).FullName;
            var resultsFile = Path.Combine(folder, "results.txt");
            try
            {
                var info = new System.Diagnostics.ProcessStartInfo(exe) { UseShellExecute = true, Verb = "runas", WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden };
                foreach (var argument in LinkCreator.HelperArguments(chunk, resultsFile))
                {
                    info.ArgumentList.Add(argument);
                }

                using var process = System.Diagnostics.Process.Start(info) ?? throw new IOException("The administrator helper did not start.");
                await process.WaitForExitAsync();
                all.AddRange(LinkCreator.ReadResults(resultsFile, chunk.Length));
            }
            catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
            {
                return all.Count == 0 ? null : [.. all, .. Enumerable.Repeat<string?>("Administrator rights were not given.", links.Length - all.Count)];
            }
            finally
            {
                try
                {
                    Directory.Delete(folder, recursive: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // A temporary folder left behind.
                }
            }

            start += count;
        }

        return all;
    }

    private async Task DeleteAsync(FilePanel panel, bool permanent)
    {
        var entries = panel.State.TargetEntries();
        if (entries.Count == 0)
        {
            return;
        }

        var names = entries.Select(e => e.Name).ToArray();
        if (_settings.ConfirmDelete && !OperationDialogs.ConfirmDelete(this, names, permanent))
        {
            panel.Focus();
            return;
        }

        panel.Focus();

        // After deletion the cursor goes to the item following the deleted ones (Far).
        var deleted = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
        string? next = null;
        for (var i = panel.State.CursorIndex; i < panel.State.Count; i++)
        {
            if (!deleted.Contains(panel.State.ItemAt(i).Name))
            {
                next = panel.State.ItemAt(i).Name;
                break;
            }
        }

        next ??= Enumerable.Range(0, panel.State.Count).Select(i => panel.State.ItemAt(i).Name).LastOrDefault(n => !deleted.Contains(n));
        var paths = names.Select(n => Path.Combine(panel.CurrentPath, n)).ToArray();
        var title = $"{(permanent ? "Deleting" : "Moving to " + Core.Drives.DriveCatalog.TrashName)} {(names.Length == 1 ? names[0] : $"{names.Length} items")}";
        await RunAsync(title, paths, (handler, control) => new DeleteOperation(paths, permanent, handler, control).Run());
        foreach (var deletedPath in paths)
        {
            FilePanel.InvalidateFolderSizes(deletedPath);
        }

        panel.State.Selection.Clear();
        await panel.ReloadAsync();
        if (next is not null)
        {
            panel.State.TrySetCursor(next);
            panel.Refresh();
        }
    }

    private async Task MakeDirectoryAsync(FilePanel panel)
    {
        var input = OperationDialogs.MakeDirectory(this);
        panel.Focus();
        if (input is not { } chosen)
        {
            return;
        }

        try
        {
            var created = DirectoryCreator.Create(panel.CurrentPath, chosen.Text, chosen.Multiple);
            await panel.ReloadAsync();
            var first = Path.GetRelativePath(panel.CurrentPath, created[0]).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];
            panel.State.TrySetCursor(first);
            panel.Refresh();
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            OperationDialogs.Message(this, "Create folder", ex.Message);
            panel.Focus();
        }
    }

    /// <summary>F2: only a new name for what is under the cursor, and the cursor stays on it (issue #159).</summary>
    private async Task RenameCurrentAsync(FilePanel panel)
    {
        if (panel.State.Count == 0 || panel.State.Current.IsParent)
        {
            return;
        }

        var item = panel.State.Current;
        var folder = panel.CurrentPath;
        var name = OperationDialogs.Rename(this, item.Name, item.Entry.IsDirectory);
        panel.Focus();
        if (name is null)
        {
            return;
        }

        try
        {
            if (!await Task.Run(() => Core.Operations.RenameItem.Rename(folder, item.Name, name)))
            {
                return;
            }

            FilePanel.InvalidateFolderSizes(folder);
            await panel.NavigateAsync(folder, name.Trim());
            if (Other(panel) is { IsPlugin: false } other && string.Equals(other.CurrentPath, folder, StringComparison.OrdinalIgnoreCase))
            {
                await other.ReloadAsync();
            }
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            OperationDialogs.Message(this, "Rename", ex.Message);
            panel.Focus();
        }
    }

    private async Task EditAttributesAsync(FilePanel panel)
    {
        var entries = panel.State.TargetEntries();
        if (entries.Count == 0)
        {
            return;
        }

        var paths = entries.Select(e => Path.Combine(panel.CurrentPath, e.Name)).ToArray();
        var change = OperationDialogs.Attributes(this, paths);
        panel.Focus();
        if (change is null)
        {
            return;
        }

        await RunAsync("Setting attributes", paths, (handler, control) => new AttributesOperation(paths, change, handler, control).Run());
        await panel.ReloadAsync();
    }

    /// <summary>F9 → Commands → Compare folders (SPEC §8).</summary>
    private void CompareFolders()
    {
        var fat = FolderComparer.IsFatVolume(_left.CurrentPath) || FolderComparer.IsFatVolume(_right.CurrentPath);
        var (left, right) = FolderComparer.Compare(_left.State.Entries, _right.State.Entries, compareSize: true, fatTimePrecision: fat);
        foreach (var (panel, names) in new[] { (_left, left), (_right, right) })
        {
            panel.State.Selection.Clear();
            foreach (var name in names)
            {
                panel.State.Selection.Set(name, true);
            }

            panel.Refresh();
        }

        if (left.Count == 0 && right.Count == 0)
        {
            _active.Message = "The folders are identical.";
        }
    }

    /// <summary>Runs an operation in the background (queued per disk) with a progress card; null when cancelled or refused.</summary>
    private async Task<OperationResult?> RunAsync(string title, IReadOnlyList<string> paths, Func<IOperationHandler, OperationControl, OperationResult> work)
    {
        using var control = new OperationControl();
        var card = Toasts.Add(title, control);
        var handler = new UiOperationHandler(this, card);
        if (paths.Any(_scheduler.IsBusy))
        {
            card.Queued();
        }

        try
        {
            return await _scheduler.RunAsync(paths, () => work(handler, control), control.Token);
        }
        catch (OperationRefusedException ex)
        {
            OperationDialogs.Message(this, title, ex.Message);
            return null;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            OperationDialogs.Message(this, title, ex.Message);
            return null;
        }
        finally
        {
            card.Close();
        }
    }
}
