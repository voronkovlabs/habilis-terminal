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
        var memory = plan.Count > 1 ? new ElevationMemory() : null;
        foreach (var (source, link) in plan)
        {
            try
            {
                // Symbolic links and mount points may need an administrator: asked as Far does (#463, #465).
                if (await RunElevatableAsync(link, "create this link", () => LinkCreator.Create(source, link, chosen.Type), memory))
                {
                    last = link;
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or PlatformNotSupportedException)
            {
                OperationDialogs.Message(this, "Create link", $"{link}\n\n{ex.Message}");
                break;
            }
        }

        panel.Focus();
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

    /// <summary>"Do this for all current objects" across the items of one command (#465).</summary>
    private sealed class ElevationMemory
    {
        public ElevationAction? ForAll { get; set; }

        public bool Refused { get; set; }
    }

    /// <summary>
    /// Runs <paramref name="work"/> on a worker thread. When Windows refuses for lack of rights, asks as Far does (#465)
    /// and runs it again with administrator rights. False: the user skipped it. Cancel throws
    /// <see cref="OperationCanceledException"/>; any other failure, also when rights were not given, is thrown as it is.
    /// </summary>
    private async Task<bool> RunElevatableAsync(string path, string verb, Action work, ElevationMemory? memory = null)
    {
        try
        {
            await Task.Run(work);
            return true;
        }
        catch (Exception ex) when (Core.Rights.Elevation.CanOfferChanges && Core.Rights.Elevation.IsDenied(ex) && memory?.Refused != true)
        {
            var action = memory?.ForAll;
            if (action is null)
            {
                var answer = OperationDialogs.AskElevation(this, new ElevationQuestion(path, verb), offerForAll: memory is not null);
                action = answer.Action;
                if (answer.ForAll && memory is not null && action != ElevationAction.Cancel)
                {
                    memory.ForAll = action;
                }
            }

            switch (action)
            {
                case ElevationAction.Skip:
                    return false;
                case ElevationAction.Cancel:
                    throw new OperationCanceledException();
            }

            try
            {
                await Task.Run(Core.Rights.Elevation.EnsureStarted);
            }
            catch (Core.Rights.ElevationRefusedException)
            {
                memory?.Refused = true;
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(ex);
            }

            await Task.Run(() =>
            {
                using (Core.Rights.Elevation.Enter())
                {
                    work();
                }
            });
            return true;
        }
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
            IReadOnlyList<string> created = [];
            var (where, verb) = chosen.Multiple ? (panel.CurrentPath, "create folders in") : (Path.Combine(panel.CurrentPath, chosen.Text), "create this folder");
            if (!await RunElevatableAsync(where, verb, () => created = DirectoryCreator.Create(panel.CurrentPath, chosen.Text, chosen.Multiple)))
            {
                return;
            }

            await panel.ReloadAsync();
            var first = Path.GetRelativePath(panel.CurrentPath, created[0]).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];
            panel.State.TrySetCursor(first);
            panel.Refresh();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            OperationDialogs.Message(this, "Create folder", ex.Message);
        }

        panel.Focus();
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
            var renamed = false;
            if (!await RunElevatableAsync(Path.Combine(folder, item.Name), "rename", () => renamed = Core.Operations.RenameItem.Rename(folder, item.Name, name)) || !renamed)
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
        catch (OperationCanceledException)
        {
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
