using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using Habilis.Aws.S3;
using HabilisTerminal.Plugins;

namespace Habilis.Ftp;

/// <summary>Copying both ways and deleting. A file is written under another name and gets its own when it is whole.</summary>
internal sealed partial class FtpPanel
{
    internal const string PartialSuffix = ".habi-part";

    private const int BufferSize = 128 * 1024;

    public async Task<OperationOutcome> GetFilesAsync(TransferRequest request, IOperationProgress progress, CancellationToken cancellationToken)
    {
        var items = request.Entries.Select(e => e.Tag).OfType<RemoteItem>().ToList();
        if (_server is not { } open)
        {
            throw new PluginException("Open a connection to copy its files.");
        }

        await using var server = open.Share();
        var plan = new DownloadPlan();
        foreach (var item in items)
        {
            await PlanAsync(server.Remote, item, KeyNames.LocalName(item.Name), plan, progress, top: true, cancellationToken).ConfigureAwait(false);
        }

        progress.SetTotals(plan.Files.Count, plan.Files.Sum(f => f.Item.Size));
        using var run = new TransferRun(request.AskOverwrite, server.Site.Parallel, progress, cancellationToken);
        plan.Notes.ForEach(run.Note);
        plan.Problems.ForEach(run.Fail);
        foreach (var folder in plan.Folders)
        {
            try
            {
                Directory.CreateDirectory(Path.Combine(request.LocalFolder, folder));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                run.Fail($"{folder}: the folder could not be made. {ex.Message}");
            }
        }

        await Parallel.ForEachAsync(plan.Files, new ParallelOptions { MaxDegreeOfParallelism = server.Site.Parallel }, async (file, _) =>
            await DownloadAsync(server.Remote, file.Item, Path.Combine(request.LocalFolder, file.Local), run).ConfigureAwait(false)).ConfigureAwait(false);
        var total = plan.Files.Count + run.Failed;
        var clean = run.Failed == 0 && run.Succeeded == plan.Files.Count && plan.Notes.Count == 0;
        if (request.Move && clean && !cancellationToken.IsCancellationRequested)
        {
            foreach (var item in items)
            {
                await DeleteTreeAsync(server.Remote, item, run, count: false).ConfigureAwait(false);
            }
        }
        else if (request.Move && !run.CancelledByUser)
        {
            run.Note("Not everything was copied, so the files on the server were kept.");
        }

        return await FinishAsync(run, Math.Max(total, plan.Files.Count + plan.Problems.Count), "downloaded", request.Move ? "Move" : "Copy", cancellationToken).ConfigureAwait(false);
    }

    public Task<OperationOutcome> PutFilesAsync(IReadOnlyList<string> localPaths, Func<string, Task<OverwriteChoice>> askOverwrite, IOperationProgress progress, CancellationToken cancellationToken) =>
        _server is { } server
            ? UploadAsync(server, localPaths, _path, null, askOverwrite, progress, cancellationToken)
            : throw new PluginException("Open a connection to copy files to its server.");

    /// <summary>As a local copy does: a folder, or text with "/" at the end, means into it; one item to another name is copied under that name.</summary>
    public async Task<OperationOutcome> PutFilesToAsync(IReadOnlyList<string> localPaths, string destination, Func<string, Task<OverwriteChoice>> askOverwrite, IOperationProgress progress, CancellationToken cancellationToken)
    {
        if (_server is not { } server || ServerAddress.Parse(destination, out _) is not { Path: { } path } address || !server.Site.Matches(address))
        {
            throw new PluginException("Copying goes to the server the panel shows: open the other one there first.");
        }

        if (!destination.EndsWith('/') && localPaths.Count == 1)
        {
            RemoteItem? there;
            await using (var held = server.Share())
            {
                try
                {
                    there = await held.Remote.FindAsync(path, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (!RemoteErrors.IsCancel(ex, cancellationToken))
                {
                    throw RemoteErrors.Describe(ex, $"Looking for “{path}”");
                }
            }

            if (there is not { IsFolder: true })
            {
                return await UploadAsync(server, localPaths, RemotePath.Parent(path), RemotePath.Name(path), askOverwrite, progress, cancellationToken).ConfigureAwait(false);
            }
        }

        return await UploadAsync(server, localPaths, path, null, askOverwrite, progress, cancellationToken).ConfigureAwait(false);
    }

    public async Task<OperationOutcome> DeleteAsync(IReadOnlyList<PanelEntry> entries, IOperationProgress progress, CancellationToken cancellationToken)
    {
        if (_server is not { } open)
        {
            foreach (var site in entries.Select(e => e.Tag).OfType<Site>())
            {
                _plugin.Store.Delete(site);
                if (!_plugin.Store.Sites().Any(s => s.Matches(site.Address)))
                {
                    _plugin.Secrets.Forget(site.Address.Server);
                }
            }

            return new OperationOutcome(entries.Count, 0, 0);
        }

        await using var server = open.Share();
        using var run = new TransferRun(_ => Task.FromResult(OverwriteChoice.Skip), server.Site.Parallel, progress, cancellationToken);
        foreach (var item in entries.Select(e => e.Tag).OfType<RemoteItem>())
        {
            await DeleteTreeAsync(server.Remote, item, run, count: true).ConfigureAwait(false);
        }

        return await FinishAsync(run, run.Succeeded + run.Failed, "deleted", "Delete", cancellationToken).ConfigureAwait(false);
    }

    private static async Task PlanAsync(IRemote remote, RemoteItem item, string local, DownloadPlan plan, IOperationProgress progress, bool top, CancellationToken cancellationToken)
    {
        if (!plan.Take(local))
        {
            plan.Problems.Add($"“{item.Path}” was not copied: its name differs only in letter case from another's, and Windows takes them for one.");
            return;
        }

        if (!item.IsFolder)
        {
            plan.Files.Add((item, local));
            return;
        }

        if (item.IsLink && !top)
        {
            // It may lead back up the tree.
            plan.Notes.Add($"“{item.Path}” is a link to a folder: not copied.");
            return;
        }

        plan.Folders.Add(local);
        progress.Begin(item.Path);
        IReadOnlyList<RemoteItem> children;
        try
        {
            children = await remote.ListAsync(item.Path, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!RemoteErrors.IsCancel(ex, cancellationToken))
        {
            plan.Problems.Add(RemoteErrors.Describe(ex, $"Opening “{item.Path}”").Message);
            return;
        }

        foreach (var child in children)
        {
            await PlanAsync(remote, child, Path.Combine(local, KeyNames.LocalName(child.Name)), plan, progress, top: false, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task DownloadAsync(IRemote remote, RemoteItem item, string target, TransferRun run)
    {
        var token = run.Token;
        if (token.IsCancellationRequested)
        {
            return;
        }

        var partial = target + PartialSuffix;
        var started = false;
        var finished = false;
        try
        {
            if (Directory.Exists(target))
            {
                throw new IOException("a folder of that name is in the way.");
            }

            if (File.Exists(target) && !await run.MayOverwriteAsync(target).ConfigureAwait(false))
            {
                return;
            }

            run.Progress.Begin(item.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            started = true;
            await using (var file = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None, BufferSize, FileOptions.Asynchronous))
            {
                await remote.DownloadAsync(item.Path, file, run.Progress.AddBytes, token).ConfigureAwait(false);
            }

            if (item.Modified is { Year: > 1980 } time)
            {
                File.SetLastWriteTimeUtc(partial, time);
            }

            File.Move(partial, target, overwrite: true);
            finished = true;
            run.Done();
        }
        catch (Exception ex) when (RemoteErrors.IsCancel(ex, token))
        {
            // Counted as skipped.
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            run.Fail(RemoteErrors.Describe(ex, $"Copying “{item.Path}”").Message);
        }
        finally
        {
            if (started && !finished)
            {
                TryDelete(partial);
            }
        }
    }

    private async Task<OperationOutcome> UploadAsync(ServerLease open, IReadOnlyList<string> localPaths, string folder, string? asName, Func<string, Task<OverwriteChoice>> askOverwrite, IOperationProgress progress, CancellationToken cancellationToken)
    {
        await using var server = open.Share();
        var plan = new UploadPlan();
        foreach (var path in localPaths.Select(p => Path.TrimEndingDirectorySeparator(Path.GetFullPath(p))))
        {
            Plan(path, RemotePath.Combine(folder, asName ?? Path.GetFileName(path)), plan);
        }

        progress.SetTotals(plan.Files.Count, plan.Files.Sum(f => f.Size));
        using var run = new TransferRun(askOverwrite, server.Site.Parallel, progress, cancellationToken);
        plan.Notes.ForEach(run.Note);
        plan.Problems.ForEach(run.Fail);

        // What is on the server already, folder by folder; the new folders are made on the way.
        var there = new ConcurrentDictionary<string, IReadOnlyDictionary<string, RemoteItem>>(StringComparer.Ordinal);
        var closed = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            there[folder] = await ContentAsync(server.Remote, folder, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!RemoteErrors.IsCancel(ex, cancellationToken))
        {
            throw RemoteErrors.Describe(ex, $"Opening “{folder}”");
        }

        foreach (var path in plan.Folders)
        {
            var parent = RemotePath.Parent(path);
            if (closed.Contains(parent))
            {
                closed.Add(path);
                continue;
            }

            try
            {
                if (!there[parent].TryGetValue(RemotePath.Name(path), out var item))
                {
                    await server.Remote.MakeFolderAsync(path, cancellationToken).ConfigureAwait(false);
                    there[path] = new Dictionary<string, RemoteItem>();
                }
                else
                {
                    there[path] = item.IsFolder ? await ContentAsync(server.Remote, path, cancellationToken).ConfigureAwait(false) : throw new IOException("a file of that name is in the way.");
                }
            }
            catch (Exception ex) when (!RemoteErrors.IsCancel(ex, cancellationToken))
            {
                closed.Add(path);
                run.Fail(RemoteErrors.Describe(ex, $"Making the folder “{path}”").Message);
            }
        }

        var files = plan.Files.Where(f => !closed.Contains(RemotePath.Parent(f.Remote))).ToList();
        await Parallel.ForEachAsync(files, new ParallelOptions { MaxDegreeOfParallelism = server.Site.Parallel }, async (file, _) =>
            await UploadFileAsync(server.Remote, file, there[RemotePath.Parent(file.Remote)].GetValueOrDefault(RemotePath.Name(file.Remote)), run).ConfigureAwait(false)).ConfigureAwait(false);

        // A folder alone is something done too, or copying an empty one would report nothing and a move would keep it.
        var outcome = await FinishAsync(run, plan.Files.Count + plan.Problems.Count + closed.Count, "uploaded", "Copy", cancellationToken).ConfigureAwait(false);
        return plan.Notes.Count > 0 && outcome is { Failed: 0, Skipped: 0 } ? outcome with { Skipped = plan.Notes.Count } : outcome;
    }

    private static async Task UploadFileAsync(IRemote remote, UploadFile file, RemoteItem? existing, TransferRun run)
    {
        var token = run.Token;
        if (token.IsCancellationRequested)
        {
            return;
        }

        var partial = file.Remote + PartialSuffix;
        var leftover = false;
        try
        {
            if (existing is { IsFolder: true })
            {
                throw new IOException("a folder of that name is in the way.");
            }

            if (existing is not null && !await run.MayOverwriteAsync(file.Remote).ConfigureAwait(false))
            {
                return;
            }

            run.Progress.Begin(file.Local);
            await using (var source = new FileStream(file.Local, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, BufferSize, FileOptions.Asynchronous))
            {
                if (existing is { IsLink: true })
                {
                    // Renaming onto a link would put a file in its place: the file it leads to is written instead.
                    await remote.UploadAsync(source, file.Remote, run.Progress.AddBytes, token).ConfigureAwait(false);
                }
                else
                {
                    leftover = true;
                    await remote.UploadAsync(source, partial, run.Progress.AddBytes, token).ConfigureAwait(false);
                }
            }

            if (leftover)
            {
                if (existing?.Mode is { } mode)
                {
                    await KeepModeAsync(remote, partial, mode, token).ConfigureAwait(false);
                }

                leftover = await PutInPlaceAsync(remote, partial, file.Remote, existing is not null, token).ConfigureAwait(false);
            }

            await remote.SetModifiedAsync(file.Remote, File.GetLastWriteTimeUtc(file.Local), token).ConfigureAwait(false);
            run.Done();
        }
        catch (Exception ex) when (RemoteErrors.IsCancel(ex, token))
        {
            // Counted as skipped.
        }
        catch (ReplacedHalfwayException ex)
        {
            leftover = false;
            run.Fail(ex.Message);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            run.Fail(RemoteErrors.Describe(ex, $"Copying “{file.Local}”").Message);
        }
        finally
        {
            if (leftover)
            {
                await RemoveLeftoverAsync(remote, partial, run).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Gives the whole file its name. False: nothing is left under the other name.</summary>
    private static async Task<bool> PutInPlaceAsync(IRemote remote, string partial, string target, bool replaces, CancellationToken cancellationToken)
    {
        try
        {
            await remote.RenameAsync(partial, target, false, cancellationToken).ConfigureAwait(false);
            return false;
        }
        catch (Exception ex) when (replaces && !RemoteErrors.IsCancel(ex, cancellationToken))
        {
            // Many servers do not rename onto a file: it goes first. From here on Cancel would lose it.
        }

        await remote.DeleteFileAsync(target, false, cancellationToken).ConfigureAwait(false);
        try
        {
            await remote.RenameAsync(partial, target, false, CancellationToken.None).ConfigureAwait(false);
            return false;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            throw new ReplacedHalfwayException($"“{target}” was deleted to make room, but the new one did not get its name. The new content is on the server as “{partial}”. {RemoteErrors.Describe(ex, "Renaming").Message}", ex);
        }
    }

    private static async Task KeepModeAsync(IRemote remote, string path, int mode, CancellationToken cancellationToken)
    {
        try
        {
            await remote.SetModeAsync(path, mode, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && !RemoteErrors.IsCancel(ex, cancellationToken))
        {
            // The server has no permissions to set; then there were none to lose.
        }
    }

    private static async Task RemoveLeftoverAsync(IRemote remote, string partial, TransferRun run)
    {
        // Not the operation's token: after a cancel this must still run.
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            await remote.DeleteFileAsync(partial, false, limit.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            try
            {
                if (await remote.FindAsync(partial, limit.Token).ConfigureAwait(false) is not null)
                {
                    run.Note($"The unfinished “{partial}” could not be removed from the server.");
                }
            }
            catch (Exception again) when (again is not OutOfMemoryException)
            {
                run.Note($"An unfinished “{partial}” may be left on the server.");
            }
        }
    }

    private static async Task<IReadOnlyDictionary<string, RemoteItem>> ContentAsync(IRemote remote, string folder, CancellationToken cancellationToken)
    {
        var content = new Dictionary<string, RemoteItem>(StringComparer.Ordinal);
        foreach (var item in await remote.ListAsync(folder, cancellationToken).ConfigureAwait(false))
        {
            content[item.Name] = item;
        }

        return content;
    }

    /// <summary>A link goes itself, never what it leads to.</summary>
    private static async Task<bool> DeleteTreeAsync(IRemote remote, RemoteItem item, TransferRun run, bool count)
    {
        var token = run.Token;
        token.ThrowIfCancellationRequested();
        run.Progress.Begin(item.Path);
        try
        {
            if (item.IsFolder && !item.IsLink && !await remote.DeleteHiddenLinkAsync(item.Path, token).ConfigureAwait(false))
            {
                var children = await remote.ListAsync(item.Path, token).ConfigureAwait(false);
                var whole = 1;
                await Parallel.ForEachAsync(children.Where(c => !c.IsFolder || c.IsLink), new ParallelOptions { MaxDegreeOfParallelism = 3, CancellationToken = token }, async (child, _) =>
                {
                    if (!await DeleteTreeAsync(remote, child, run, count).ConfigureAwait(false))
                    {
                        Volatile.Write(ref whole, 0);
                    }
                }).ConfigureAwait(false);
                foreach (var child in children.Where(c => c.IsFolder && !c.IsLink))
                {
                    if (!await DeleteTreeAsync(remote, child, run, count).ConfigureAwait(false))
                    {
                        whole = 0;
                    }
                }

                if (whole == 0)
                {
                    return false; // what stayed has been reported
                }

                await remote.DeleteFolderAsync(item.Path, token).ConfigureAwait(false);
            }
            else if (!item.IsFolder || item.IsLink)
            {
                await remote.DeleteFileAsync(item.Path, item.IsLink, token).ConfigureAwait(false);
            }

            if (count)
            {
                run.Done();
            }

            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && !RemoteErrors.IsCancel(ex, token))
        {
            run.Fail(RemoteErrors.Describe(ex, $"Deleting “{item.Path}”").Message);
            return false;
        }
    }

    private static void Plan(string local, string remote, UploadPlan plan)
    {
        if (RemotePath.Name(remote).Length == 0)
        {
            plan.Problems.Add($"“{local}”: a whole drive cannot be copied; open it and mark what is in it.");
        }
        else if (Directory.Exists(local))
        {
            plan.Folders.Add(remote);
            try
            {
                foreach (var info in new DirectoryInfo(local).EnumerateFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false }))
                {
                    if (info is DirectoryInfo && info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    {
                        plan.Notes.Add($"“{info.FullName}” is a link to a folder: not copied.");
                    }
                    else
                    {
                        Plan(info.FullName, RemotePath.Combine(remote, info.Name), plan);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                plan.Problems.Add($"“{local}” cannot be read. {ex.Message}");
            }
        }
        else if (File.Exists(local))
        {
            plan.Files.Add(new UploadFile(local, remote, new FileInfo(local).Length));
        }
        else
        {
            plan.Problems.Add($"“{local}”: not found.");
        }
    }

    private async Task<OperationOutcome> FinishAsync(TransferRun run, int total, string verb, string title, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var outcome = run.Outcome(total, verb);
        if (run.Problems.Count > 0)
        {
            var report = new StringBuilder().AppendLine(CultureInfo.CurrentCulture, $"{outcome.Succeeded} {verb}, {outcome.Failed} failed, {outcome.Skipped} skipped.").AppendLine();
            foreach (var problem in run.Problems.Take(20))
            {
                report.AppendLine(problem);
            }

            if (run.Problems.Count > 20)
            {
                report.AppendLine(CultureInfo.CurrentCulture, $"… and {run.Problems.Count - 20} more.");
            }

            await _host.Dialogs.ShowMessageAsync(title, report.ToString().TrimEnd(), MessageKind.Warning).ConfigureAwait(false);
        }

        return outcome;
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Still open in a scanner or the like.
        }
    }

    private sealed class ReplacedHalfwayException(string message, Exception inner) : Exception(message, inner);

    private sealed record UploadFile(string Local, string Remote, long Size);

    private sealed class UploadPlan
    {
        public List<UploadFile> Files { get; } = [];

        /// <summary>Each after the folder it is in.</summary>
        public List<string> Folders { get; } = [];

        public List<string> Problems { get; } = [];

        /// <summary>Left out on purpose.</summary>
        public List<string> Notes { get; } = [];
    }

    private sealed class DownloadPlan
    {
        private readonly HashSet<string> _taken = new(StringComparer.OrdinalIgnoreCase);

        public List<(RemoteItem Item, string Local)> Files { get; } = [];

        public List<string> Folders { get; } = [];

        public List<string> Problems { get; } = [];

        public List<string> Notes { get; } = [];

        public bool Take(string local) => _taken.Add(local);
    }
}
