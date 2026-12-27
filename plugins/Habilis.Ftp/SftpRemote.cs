using System.Globalization;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace Habilis.Ftp;

/// <summary>SFTP over one connection, which carries any number of requests at once. A lost connection is made again.</summary>
internal sealed class SftpRemote : IRemote
{
    private readonly Func<CancellationToken, Task<SftpClient>> _connect;
    private readonly SemaphoreSlim _connecting = new(1, 1);
    private SftpClient _client;
    private bool _disposed;

    public SftpRemote(SftpClient client, Func<CancellationToken, Task<SftpClient>> connect)
    {
        _client = client;
        _connect = connect;
        Home = RemotePath.Normalize(client.WorkingDirectory);
    }

    public string Home { get; }

    public string Security => $"SSH, {_client.ConnectionInfo.CurrentServerEncryption}, host key {_client.ConnectionInfo.CurrentHostKeyAlgorithm}";

    public Task<IReadOnlyList<RemoteItem>> ListAsync(string folder, CancellationToken cancellationToken) =>
        AskAsync<IReadOnlyList<RemoteItem>>(async client =>
        {
            var items = new List<RemoteItem>();
            await foreach (var file in client.ListDirectoryAsync(folder, cancellationToken).ConfigureAwait(false))
            {
                // A name with "/" in it is no name: a server that sends one is up to something.
                if (file.Name is "." or ".." or "" || file.Name.Contains('/', StringComparison.Ordinal))
                {
                    continue;
                }

                var path = RemotePath.Combine(folder, file.Name);
                items.Add(ToItem(path, file.Attributes, file.IsSymbolicLink ? await TargetAsync(client, path, cancellationToken).ConfigureAwait(false) : null));
            }

            return items;
        }, cancellationToken);

    public Task<RemoteItem?> FindAsync(string path, CancellationToken cancellationToken) =>
        AskAsync(async client =>
        {
            try
            {
                var file = await client.GetAsync(path, cancellationToken).ConfigureAwait(false);
                return ToItem(path, file.Attributes, file.IsSymbolicLink ? await TargetAsync(client, path, cancellationToken).ConfigureAwait(false) : null);
            }
            catch (SftpPathNotFoundException)
            {
                return null;
            }
        }, cancellationToken);

    public async Task DownloadAsync(string path, Stream target, Action<long> transferred, CancellationToken cancellationToken)
    {
        var client = await ClientAsync(cancellationToken).ConfigureAwait(false);
        await client.DownloadFileAsync(path, target, new Counter<DownloadFileProgressReport>(r => (long)r.TotalBytesDownloaded, transferred), cancellationToken).ConfigureAwait(false);
    }

    public async Task UploadAsync(Stream source, string path, Action<long> transferred, CancellationToken cancellationToken)
    {
        var client = await ClientAsync(cancellationToken).ConfigureAwait(false);
        await client.UploadFileAsync(source, path, true, new Counter<UploadFileProgressReport>(r => (long)r.TotalBytesUploaded, transferred), cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteFileAsync(string path, bool isLink, CancellationToken cancellationToken)
    {
        var client = await ClientAsync(cancellationToken).ConfigureAwait(false);
        if (!isLink)
        {
            await client.DeleteFileAsync(path, cancellationToken).ConfigureAwait(false);
            return;
        }

        var link = await LinkAsync(client, path, cancellationToken).ConfigureAwait(false);
        await Task.Run(link.Delete, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>SFTP listings always say what is a link.</summary>
    public Task<bool> DeleteHiddenLinkAsync(string path, CancellationToken cancellationToken) => Task.FromResult(false);

    public async Task DeleteFolderAsync(string path, CancellationToken cancellationToken) =>
        await (await ClientAsync(cancellationToken).ConfigureAwait(false)).DeleteDirectoryAsync(path, cancellationToken).ConfigureAwait(false);

    public async Task MakeFolderAsync(string path, CancellationToken cancellationToken) =>
        await (await ClientAsync(cancellationToken).ConfigureAwait(false)).CreateDirectoryAsync(path, cancellationToken).ConfigureAwait(false);

    public async Task RenameAsync(string from, string to, bool isLink, CancellationToken cancellationToken)
    {
        var client = await ClientAsync(cancellationToken).ConfigureAwait(false);
        if (isLink)
        {
            var link = await LinkAsync(client, from, cancellationToken).ConfigureAwait(false);
            await Task.Run(() => link.MoveTo(to), cancellationToken).ConfigureAwait(false);
            return;
        }

        try
        {
            // OpenSSH's own rename replaces a file in one step; the standard one refuses to.
            await Task.Run(() => client.RenameFile(from, to, isPosix: true), cancellationToken).ConfigureAwait(false);
        }
        catch (NotSupportedException)
        {
            await client.RenameFileAsync(from, to, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The library asks the server for the real path before it deletes or renames, and would do it to what the link leads
    /// to. Only an entry of a listing keeps the path as it is.
    /// </summary>
    private static async Task<ISftpFile> LinkAsync(SftpClient client, string path, CancellationToken cancellationToken)
    {
        var name = RemotePath.Name(path);
        await foreach (var file in client.ListDirectoryAsync(RemotePath.Parent(path), cancellationToken).ConfigureAwait(false))
        {
            if (file.Name == name)
            {
                return file.IsSymbolicLink ? file : throw new IOException("it is no longer a link; read the folder again.");
            }
        }

        throw new SftpPathNotFoundException();
    }

    public async Task SetModeAsync(string path, int mode, CancellationToken cancellationToken)
    {
        var client = await ClientAsync(cancellationToken).ConfigureAwait(false);

        // The library takes the octal digits as a decimal number: 755, not 493.
        await Task.Run(() => client.ChangePermissions(path, short.Parse(Convert.ToString(mode, 8), CultureInfo.InvariantCulture)), cancellationToken).ConfigureAwait(false);
    }

    public async Task SetModifiedAsync(string path, DateTime utc, CancellationToken cancellationToken)
    {
        var client = await ClientAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await Task.Run(() => client.SetLastWriteTimeUtc(path, utc), cancellationToken).ConfigureAwait(false);
        }
        catch (SftpException)
        {
            // Someone else's file, or a server without times: the content is what matters.
        }
    }

    public ValueTask DisposeAsync()
    {
        _disposed = true;

        // Saying goodbye may wait for the server.
        var client = _client;
        _ = Task.Run(client.Dispose);
        return ValueTask.CompletedTask;
    }

    internal static int ModeOf(SftpFileAttributes a) =>
        (a.OwnerCanRead ? 0x100 : 0) | (a.OwnerCanWrite ? 0x80 : 0) | (a.OwnerCanExecute ? 0x40 : 0)
        | (a.GroupCanRead ? 0x20 : 0) | (a.GroupCanWrite ? 0x10 : 0) | (a.GroupCanExecute ? 0x8 : 0)
        | (a.OthersCanRead ? 0x4 : 0) | (a.OthersCanWrite ? 0x2 : 0) | (a.OthersCanExecute ? 0x1 : 0)
        | (a.IsUIDBitSet ? 0x800 : 0) | (a.IsGroupIDBitSet ? 0x400 : 0) | (a.IsStickyBitSet ? 0x200 : 0);

    private static RemoteItem ToItem(string path, SftpFileAttributes own, SftpFileAttributes? target)
    {
        var a = target ?? own;
        return new RemoteItem(path, a.IsDirectory, a.IsDirectory ? 0 : a.Size, a.LastWriteTimeUtc)
        {
            IsLink = own.IsSymbolicLink,
            Mode = ModeOf(a),
            Owner = string.Create(CultureInfo.InvariantCulture, $"{a.UserId}:{a.GroupId}"),
        };
    }

    private static async Task<SftpFileAttributes?> TargetAsync(SftpClient client, string path, CancellationToken cancellationToken)
    {
        try
        {
            return await client.GetAttributesAsync(path, cancellationToken).ConfigureAwait(false);
        }
        catch (SftpException)
        {
            return null; // leads nowhere, or where this user may not look
        }
    }

    /// <summary>A question that changes nothing: asked again on a new connection when the old one turns out to be lost.</summary>
    private async Task<T> AskAsync<T>(Func<SftpClient, Task<T>> question, CancellationToken cancellationToken)
    {
        var client = await ClientAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await question(client).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SshConnectionException or SshOperationTimeoutException or ObjectDisposedException && !cancellationToken.IsCancellationRequested && !client.IsConnected)
        {
            return await question(await ClientAsync(cancellationToken).ConfigureAwait(false)).ConfigureAwait(false);
        }
    }

    private async Task<SftpClient> ClientAsync(CancellationToken cancellationToken)
    {
        await _connecting.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_client.IsConnected)
            {
                var fresh = await _connect(cancellationToken).ConfigureAwait(false);
                _client.Dispose();
                _client = fresh;
            }

            return _client;
        }
        finally
        {
            _connecting.Release();
        }
    }

    /// <summary>Reports arrive on several threads and out of order; what is passed on only grows.</summary>
    private sealed class Counter<T>(Func<T, long> total, Action<long> transferred) : IProgress<T>
    {
        private readonly Lock _gate = new();
        private long _reported;

        public void Report(T value)
        {
            long more;
            lock (_gate)
            {
                more = total(value) - _reported;
                if (more <= 0)
                {
                    return;
                }

                _reported += more;
            }

            transferred(more);
        }
    }
}
