using System.Globalization;

namespace Habilis.Ftp;

internal enum Protocol
{
    /// <summary>FTP. Encryption is used when the server has it; without it a password is sent only after a yes.</summary>
    Ftp,

    /// <summary>FTP that turns TLS on at the start (explicit), or does not connect.</summary>
    FtpTls,

    /// <summary>FTP inside TLS from the first byte (implicit), port 990.</summary>
    FtpImplicitTls,

    /// <summary>Files over SSH.</summary>
    Sftp,
}

/// <summary>
/// "sftp://user@host:port/folder/". A null <see cref="Host"/> is the list of connections, a null <see cref="Path"/> the
/// folder the server starts in. The path is taken as typed, with no percent codes, so any name survives the way back.
/// </summary>
internal sealed record ServerAddress(Protocol Protocol, string? Host, int Port = 0, string? User = null, string? Path = null)
{
    public const string List = "ftp:";

    public static IReadOnlyList<string> Schemes { get; } = ["ftp", "ftpes", "ftps", "sftp"];

    public int ActualPort => Port > 0 ? Port : DefaultPort(Protocol);

    /// <summary>The server without a folder, e.g. "sftp://me@host:2222".</summary>
    public string Server =>
        $"{Schemes[(int)Protocol]}://{(User is null ? string.Empty : Uri.EscapeDataString(User) + "@")}{HostText(Host!)}"
        + (Port > 0 && Port != DefaultPort(Protocol) ? ":" + Port.ToString(CultureInfo.InvariantCulture) : string.Empty);

    public string Text => Host is null ? List : Server + (Path ?? string.Empty);

    public static int DefaultPort(Protocol protocol) => protocol switch
    {
        Protocol.Sftp => 22,
        Protocol.FtpImplicitTls => 990,
        _ => 21,
    };

    /// <summary>Reads an address; <paramref name="password"/> is one written into it, which goes no further than the sign-in.</summary>
    public static ServerAddress? Parse(string text, out string? password)
    {
        password = null;
        text = text.Trim();
        var colon = text.IndexOf(':', StringComparison.Ordinal);
        var scheme = colon < 0 ? -1 : Schemes.ToList().FindIndex(s => text.AsSpan(0, colon).Equals(s, StringComparison.OrdinalIgnoreCase));
        if (scheme < 0)
        {
            return null;
        }

        var protocol = (Protocol)scheme;
        var rest = text[(colon + 1)..].TrimStart('/');
        if (rest.Length == 0)
        {
            return new ServerAddress(protocol, null);
        }

        var slash = rest.IndexOf('/', StringComparison.Ordinal);
        var authority = slash < 0 ? rest : rest[..slash];
        var path = slash < 0 ? null : rest[slash..];
        string? user = null;
        if (authority.LastIndexOf('@') is var at and >= 0)
        {
            user = authority[..at];
            authority = authority[(at + 1)..];
            if (user.IndexOf(':', StringComparison.Ordinal) is var mark and >= 0)
            {
                password = Uri.UnescapeDataString(user[(mark + 1)..]);
                user = user[..mark];
            }

            user = user.Length == 0 ? null : Uri.UnescapeDataString(user);
        }

        var port = 0;
        var end = authority.StartsWith('[') ? authority.IndexOf(']', StringComparison.Ordinal) + 1 : 0;
        if (authority.LastIndexOf(':') is var portMark && portMark >= end && portMark >= 0)
        {
            var digits = authority[(portMark + 1)..];
            if (digits.Length > 0 && (!int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out port) || port is < 1 or > 65535))
            {
                return null;
            }

            authority = authority[..portMark];
        }

        var host = authority.Trim('[', ']');
        return IsHost(host) ? new ServerAddress(protocol, host, port, user, path is null ? null : RemotePath.Normalize(path)) : null;
    }

    public static bool IsHost(string host) =>
        host.Length > 0 && !host.StartsWith('-') && !host.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '/' or '\\' or '@' or '[' or ']');

    private static string HostText(string host) => host.Contains(':', StringComparison.Ordinal) ? $"[{host}]" : host;
}

/// <summary>Paths on a server: absolute, "/" between names, a folder without its final "/" (but "/" itself).</summary>
internal static class RemotePath
{
    public static string Combine(string folder, string name) => folder.EndsWith('/') ? folder + name : folder + "/" + name;

    public static string Parent(string path) => path.LastIndexOf('/') is var slash and > 0 ? path[..slash] : "/";

    public static string Name(string path) => path[(path.LastIndexOf('/') + 1)..];

    /// <summary>With the final "/" that marks a folder in an address.</summary>
    public static string AsFolder(string path) => path.EndsWith('/') ? path : path + "/";

    /// <summary>An absolute path without ".", ".." and doubled or final slashes.</summary>
    public static string Normalize(string path)
    {
        var parts = new List<string>();
        foreach (var part in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == "..")
            {
                if (parts.Count > 0)
                {
                    parts.RemoveAt(parts.Count - 1);
                }
            }
            else if (part != ".")
            {
                parts.Add(part);
            }
        }

        return "/" + string.Join('/', parts);
    }
}
