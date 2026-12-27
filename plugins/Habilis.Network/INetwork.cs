namespace Habilis.Network;

/// <summary>A folder a computer shares. <paramref name="Hidden"/>: an administrative one, or a name ending in "$".</summary>
internal sealed record Share(string Name, string Comment, bool Hidden);

/// <summary>A drive letter given to a share; <paramref name="Letter"/> is "Z:".</summary>
internal sealed record MappedDrive(string Letter, string Remote);

/// <summary>What the panel asks Windows for. Every call may block for long: never on the UI thread.</summary>
internal interface INetwork
{
    /// <summary>
    /// Searches the network anew for computers; empty when Windows does not look, as on some public networks. Takes many
    /// seconds, so <paramref name="found"/> gets each computer as it answers.
    /// </summary>
    IReadOnlyList<string> Discover(Action<string> found);

    IReadOnlyList<Share> Shares(string server);

    /// <summary>The connected drives, and those that come back at the next sign-in.</summary>
    IReadOnlyList<MappedDrive> Drives();

    IReadOnlyList<string> FreeLetters();

    /// <summary>Connects to <c>\\server\share</c>, with a letter or without one. No user: as whom Windows would by itself.</summary>
    void Connect(string remote, string? letter = null, bool atSignIn = false, string? user = null, string? password = null);

    void Disconnect(string letter);

    /// <summary>Keeps the password in Windows Credential Manager, where Explorer keeps it too.</summary>
    void SavePassword(string server, string user, string password);
}

/// <summary>A failure with its Windows error code.</summary>
internal sealed class NetworkException(int code, string message) : Exception(message)
{
    public int Code { get; } = code;

    /// <summary>Another user or password may help.</summary>
    public bool NeedsSignIn => Code is 5 or 86 or 1326 or 1327 or 1331 or 1907 or 2202;

    /// <summary>The user or the password was wrong, rather than not allowed.</summary>
    public bool WrongPassword => Code is 86 or 1326 or 2202;
}
