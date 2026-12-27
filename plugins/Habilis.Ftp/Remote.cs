using HabilisTerminal.Plugins;

namespace Habilis.Ftp;

/// <summary>A file or folder on a server. A link shows as what it leads to; one that leads nowhere is a file.</summary>
internal sealed record RemoteItem(string Path, bool IsFolder, long Size = 0, DateTime? Modified = null)
{
    public string Name => RemotePath.Name(Path);

    public bool IsLink { get; init; }

    /// <summary>The permission bits (octal 755 and the like), when the server says them.</summary>
    public int? Mode { get; init; }

    public string? Owner { get; init; }
}

/// <summary>Files on a server, over whichever protocol. Safe to use from several threads. Paths are absolute.</summary>
internal interface IRemote : IAsyncDisposable
{
    /// <summary>The folder the server starts in.</summary>
    string Home { get; }

    /// <summary>How the connection is protected, for the info panel.</summary>
    string Security { get; }

    Task<IReadOnlyList<RemoteItem>> ListAsync(string folder, CancellationToken cancellationToken);

    /// <summary>What is at a path, or null.</summary>
    Task<RemoteItem?> FindAsync(string path, CancellationToken cancellationToken);

    Task DownloadAsync(string path, Stream target, Action<long> transferred, CancellationToken cancellationToken);

    /// <summary>Writes a file, over one that is there.</summary>
    Task UploadAsync(Stream source, string path, Action<long> transferred, CancellationToken cancellationToken);

    /// <summary>Deletes a file, or a link itself; <paramref name="isLink"/> says which, as the listing did.</summary>
    Task DeleteFileAsync(string path, bool isLink, CancellationToken cancellationToken);

    /// <summary>
    /// Deletes what was listed as a folder, if it is a link to one that the listing did not tell apart; false for a real
    /// folder. Asked before a folder's content is deleted, which would be the content of the link's target.
    /// </summary>
    Task<bool> DeleteHiddenLinkAsync(string path, CancellationToken cancellationToken);

    /// <summary>Deletes an empty folder.</summary>
    Task DeleteFolderAsync(string path, CancellationToken cancellationToken);

    Task MakeFolderAsync(string path, CancellationToken cancellationToken);

    /// <summary>Renames or moves. Whether a file in the way is replaced is up to the server.</summary>
    Task RenameAsync(string from, string to, bool isLink, CancellationToken cancellationToken);

    Task SetModeAsync(string path, int mode, CancellationToken cancellationToken);

    /// <summary>Sets the time of a file; a server that cannot leaves it.</summary>
    Task SetModifiedAsync(string path, DateTime utc, CancellationToken cancellationToken);
}

/// <summary>The parts of the plugin a sign-in needs.</summary>
internal sealed record SignInServices(IPluginDialogs Dialogs, SiteStore Store, Secrets Secrets, string SshFolder, SshAgent Agent);

/// <summary>Turns the libraries' errors into what the user reads.</summary>
internal static class RemoteErrors
{
    public static bool IsCancel(Exception error, CancellationToken cancellationToken) =>
        error is OperationCanceledException && cancellationToken.IsCancellationRequested;

    public static PluginException Describe(Exception error, string action)
    {
        error = Innermost(error);
        if (error is PluginException plugin)
        {
            return plugin;
        }

        var reason = error switch
        {
            Renci.SshNet.Common.SftpPathNotFoundException => "there is no such file or folder.",
            Renci.SshNet.Common.SftpPermissionDeniedException => "the server does not permit it.",
            FluentFTP.Exceptions.FtpCommandException command => $"the server answered “{command.CompletionCode} {command.Message.Trim()}”.",
            TimeoutException or OperationCanceledException or Renci.SshNet.Common.SshOperationTimeoutException => "the server did not answer in time.",
            _ => error.Message,
        };
        return new PluginException($"{action}: {reason}", error);
    }

    /// <summary>The libraries wrap what happened in "see the inner exception".</summary>
    private static Exception Innermost(Exception error) =>
        error is FluentFTP.Exceptions.FtpException or AggregateException && error.InnerException is { } inner ? Innermost(inner) : error;
}
