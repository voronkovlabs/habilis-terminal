using System.Globalization;
using System.Threading.Channels;
using FluentFTP;
using FluentFTP.Exceptions;

namespace Habilis.Ftp;

/// <summary>
/// FTP over several connections: one does one thing at a time, so copying files side by side, and looking around
/// meanwhile, take one each. A server that allows fewer gets fewer.
/// </summary>
internal sealed class FtpRemote : IRemote
{
    private static readonly TimeSpan Fresh = TimeSpan.FromSeconds(10);

    private readonly Func<CancellationToken, Task<AsyncFtpClient>> _connect;

    /// <summary>Free connections; a null says that one was closed and another may be opened.</summary>
    private readonly Channel<Idle?> _free = Channel.CreateUnbounded<Idle?>();
    private readonly Lock _gate = new();
    private int _open = 1;
    private int _limit;
    private volatile bool _disposed;

    public FtpRemote(AsyncFtpClient first, string home, int parallel, Func<CancellationToken, Task<AsyncFtpClient>> connect)
    {
        _connect = connect;
        _limit = parallel + 1;
        Home = home;
        Security = first.IsEncrypted ? $"TLS, {first.SslProtocol}" : "none: everything travels in plain text";
        _free.Writer.TryWrite(new Idle(first, DateTime.UtcNow));
    }

    public string Home { get; }

    public string Security { get; }

    public Task<IReadOnlyList<RemoteItem>> ListAsync(string folder, CancellationToken cancellationToken) =>
        UseAsync<IReadOnlyList<RemoteItem>>(async client =>
        {
            // "-a" shows names that start with a dot; Windows servers take it for a folder's name.
            var options = client.ServerOS == FtpOperatingSystem.Windows ? FtpListOption.Auto : FtpListOption.AllFiles;
            var found = await client.GetListing(folder, options, cancellationToken).ConfigureAwait(false);
            if (found.Length == 0 && folder != "/" && !await client.DirectoryExists(folder, cancellationToken).ConfigureAwait(false))
            {
                throw new FtpMissingObjectException("There is no such folder, or it may not be opened.", null, folder, FtpObjectType.Directory);
            }

            var items = new List<RemoteItem>(found.Length);
            foreach (var item in found)
            {
                if (item.Name is null or "" or "." or ".." || item.Name.Contains('/', StringComparison.Ordinal))
                {
                    continue;
                }

                var path = RemotePath.Combine(folder, item.Name);
                var isFolder = item.Type == FtpObjectType.Directory
                    || (item.Type == FtpObjectType.Link && await client.DirectoryExists(path, cancellationToken).ConfigureAwait(false));
                items.Add(ToItem(path, item, isFolder));
            }

            return items;
        }, cancellationToken);

    public async Task<RemoteItem?> FindAsync(string path, CancellationToken cancellationToken)
    {
        if (path == "/")
        {
            return new RemoteItem("/", IsFolder: true);
        }

        // The one question every server answers alike is what a folder holds.
        try
        {
            var name = RemotePath.Name(path);
            if ((await ListAsync(RemotePath.Parent(path), cancellationToken).ConfigureAwait(false)).FirstOrDefault(i => i.Name == name) is { } item)
            {
                return item;
            }
        }
        catch (FtpException ex) when (ex is FtpCommandException or FtpMissingObjectException)
        {
            // The parent may be closed to this user while the folder in it is open.
        }

        return await UseAsync(client => client.DirectoryExists(path, cancellationToken), cancellationToken).ConfigureAwait(false) ? new RemoteItem(path, IsFolder: true) : null;
    }

    public Task DownloadAsync(string path, Stream target, Action<long> transferred, CancellationToken cancellationToken) =>
        UseAsync(async client => await client.DownloadStream(target, path, 0, new Counter(transferred), cancellationToken).ConfigureAwait(false)
            ? true
            : throw Refused(client, "the server did not send the file."), cancellationToken);

    public Task UploadAsync(Stream source, string path, Action<long> transferred, CancellationToken cancellationToken) =>
        UseAsync(async client => await client.UploadStream(source, path, FtpRemoteExists.NoCheck, false, new Counter(transferred), cancellationToken).ConfigureAwait(false) == FtpStatus.Success
            ? true
            : throw Refused(client, "the server did not take the file."), cancellationToken);

    public Task DeleteFileAsync(string path, bool isLink, CancellationToken cancellationToken) => DoAsync(client => client.DeleteFile(path, cancellationToken), cancellationToken);

    /// <summary>MLSD shows a link to a folder as a folder on some servers. DELE takes a link and refuses a folder.</summary>
    public Task<bool> DeleteHiddenLinkAsync(string path, CancellationToken cancellationToken) =>
        path.Any(char.IsControl)
            ? Task.FromResult(false)
            : UseAsync(async client => (await client.Execute($"DELE {path}", cancellationToken).ConfigureAwait(false)).Success, cancellationToken);

    public Task DeleteFolderAsync(string path, CancellationToken cancellationToken) => CommandAsync("RMD", path, cancellationToken);

    public Task MakeFolderAsync(string path, CancellationToken cancellationToken) => CommandAsync("MKD", path, cancellationToken);

    public Task RenameAsync(string from, string to, bool isLink, CancellationToken cancellationToken) => DoAsync(client => client.Rename(from, to, cancellationToken), cancellationToken);

    public Task SetModeAsync(string path, int mode, CancellationToken cancellationToken) =>
        DoAsync(client => client.Chmod(path, int.Parse(Convert.ToString(mode, 8), CultureInfo.InvariantCulture), cancellationToken), cancellationToken);

    public async Task SetModifiedAsync(string path, DateTime utc, CancellationToken cancellationToken)
    {
        try
        {
            await DoAsync(client => client.HasFeature(FtpCapability.MFMT) || client.HasFeature(FtpCapability.MDTM) ? client.SetModifiedTime(path, utc, cancellationToken) : Task.CompletedTask, cancellationToken).ConfigureAwait(false);
        }
        catch (FtpException)
        {
            // The content is what matters.
        }
    }

    public ValueTask DisposeAsync()
    {
        _disposed = true;
        while (_free.Reader.TryRead(out var idle))
        {
            if (idle is not null)
            {
                Close(idle.Client);
            }
        }

        return ValueTask.CompletedTask;
    }

    internal static RemoteItem ToItem(string path, FtpListItem item, bool isFolder) => new(path, isFolder, isFolder ? 0 : Math.Max(0, item.Size), item.Modified > DateTime.UnixEpoch ? DateTime.SpecifyKind(item.Modified, DateTimeKind.Utc) : null)
    {
        IsLink = item.Type == FtpObjectType.Link,
        Mode = item.Chmod > 0 ? Convert.ToInt32(item.Chmod.ToString(CultureInfo.InvariantCulture), 8) : null,
        Owner = string.IsNullOrEmpty(item.RawOwner) ? null : string.IsNullOrEmpty(item.RawGroup) ? item.RawOwner : $"{item.RawOwner}:{item.RawGroup}",
    };

    /// <summary>A transfer the library only calls failed: why, in the server's own words (a full disk, a quota).</summary>
    private static Exception Refused(AsyncFtpClient client, string otherwise) =>
        client.LastReply is { Success: false, Code: { Length: 3 } } reply ? new FtpCommandException(reply) : new IOException(otherwise);

    private Task<bool> DoAsync(Func<AsyncFtpClient, Task> action, CancellationToken cancellationToken) =>
        UseAsync(async client =>
        {
            await action(client).ConfigureAwait(false);
            return true;
        }, cancellationToken);

    private Task<bool> CommandAsync(string command, string path, CancellationToken cancellationToken) =>
        path.Any(char.IsControl)
            ? throw new IOException("the name has control characters in it.")
            : DoAsync(async client =>
            {
                var reply = await client.Execute($"{command} {path}", cancellationToken).ConfigureAwait(false);
                if (!reply.Success)
                {
                    throw new FtpCommandException(reply);
                }
            }, cancellationToken);

    private async Task<T> UseAsync<T>(Func<AsyncFtpClient, Task<T>> action, CancellationToken cancellationToken)
    {
        var client = await RentAsync(cancellationToken).ConfigureAwait(false);
        var usable = false;
        try
        {
            var result = await action(client).ConfigureAwait(false);
            usable = true;
            return result;
        }
        catch (Exception ex) when (ex is FtpCommandException or FtpMissingObjectException or FtpSanitizeException && client.IsConnected)
        {
            // The server said no, and goes on listening. After anything else its next answer may belong to the last question.
            usable = (ex as FtpCommandException)?.CompletionCode != "421";
            throw;
        }
        finally
        {
            Return(client, usable);
        }
    }

    private async Task<AsyncFtpClient> RentAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_free.Reader.TryRead(out var idle))
            {
                bool another;
                lock (_gate)
                {
                    another = _open < _limit;
                    _open += another ? 1 : 0;
                }

                if (another && await OpenAsync(cancellationToken).ConfigureAwait(false) is { } opened)
                {
                    return opened;
                }

                if (another)
                {
                    continue;
                }

                idle = await _free.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            }

            if (idle is null)
            {
                continue;
            }

            // Servers hang up on a silent connection, often without a word.
            if (idle.Client.IsConnected && (DateTime.UtcNow - idle.Since < Fresh || await AnswersAsync(idle.Client, cancellationToken).ConfigureAwait(false)))
            {
                return idle.Client;
            }

            Return(idle.Client, usable: false);
        }
    }

    /// <summary>One more connection; null when the server refuses it and others are open: then those must do.</summary>
    private async Task<AsyncFtpClient?> OpenAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await _connect(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                _open--;
                if (_open == 0 || RemoteErrors.IsCancel(ex, cancellationToken))
                {
                    throw;
                }

                _limit = _open;
                return null;
            }
        }
    }

    private static async Task<bool> AnswersAsync(AsyncFtpClient client, CancellationToken cancellationToken)
    {
        try
        {
            return await client.IsStillConnected(5000, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!RemoteErrors.IsCancel(ex, cancellationToken))
        {
            return false;
        }
    }

    private void Return(AsyncFtpClient client, bool usable)
    {
        if (usable && !_disposed)
        {
            _free.Writer.TryWrite(new Idle(client, DateTime.UtcNow));
            return;
        }

        lock (_gate)
        {
            _open--;
        }

        _free.Writer.TryWrite(null);
        Close(client);
    }

    private static void Close(AsyncFtpClient client) => _ = Task.Run(async () =>
    {
        try
        {
            await client.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // It is gone either way.
        }
    });

    private sealed record Idle(AsyncFtpClient Client, DateTime Since);

    private sealed class Counter(Action<long> transferred) : IProgress<FtpProgress>
    {
        private long _reported;

        public void Report(FtpProgress value)
        {
            var more = value.TransferredBytes - _reported;
            if (more > 0)
            {
                _reported += more;
                transferred(more);
            }
        }
    }
}
