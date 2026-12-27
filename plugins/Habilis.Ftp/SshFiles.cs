using System.Globalization;
using System.IO.Enumeration;
using System.Security.Cryptography;
using System.Text;

namespace Habilis.Ftp;

/// <summary>What <c>~/.ssh/config</c> says about a host: the first value of each keyword wins, as in OpenSSH. Match and Include are not read.</summary>
internal sealed record SshHost(string? HostName, int Port, string? User, IReadOnlyList<string> IdentityFiles)
{
    public static SshHost Read(string folder, string host)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var keys = new List<string>();
        var applies = true;
        foreach (var line in SshFiles.Lines(Path.Combine(folder, "config")))
        {
            var split = line.IndexOfAny([' ', '\t', '=']);
            if (split < 0)
            {
                continue;
            }

            var keyword = line[..split];
            var value = line[(split + 1)..].Trim(' ', '\t', '=');
            if (keyword.Equals("Host", StringComparison.OrdinalIgnoreCase))
            {
                applies = SshFiles.Matches(host, value.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries).Select(p => p.Trim('"')));
            }
            else if (keyword.Equals("Match", StringComparison.OrdinalIgnoreCase))
            {
                applies = false;
            }
            else if (applies && keyword.Equals("IdentityFile", StringComparison.OrdinalIgnoreCase))
            {
                keys.Add(value.Trim('"').Replace("%d", "~", StringComparison.Ordinal));
            }
            else if (applies)
            {
                values.TryAdd(keyword, value.Trim('"'));
            }
        }

        var name = values.GetValueOrDefault("HostName")?.Replace("%h", host, StringComparison.Ordinal);
        return new SshHost(
            name is not null && ServerAddress.IsHost(name) ? name : null,
            int.TryParse(values.GetValueOrDefault("Port"), NumberStyles.None, CultureInfo.InvariantCulture, out var port) ? port : 0,
            values.GetValueOrDefault("User"),
            keys);
    }
}

/// <summary>A key in a known_hosts file.</summary>
internal sealed record KnownKey(string Type, string Key, bool Revoked);

internal static class SshFiles
{
    public static string DefaultFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh");

    /// <summary>How known_hosts names a server: "host", or "[host]:port" away from port 22.</summary>
    public static string ServerName(string host, int port) => port == 22 ? host : string.Create(CultureInfo.InvariantCulture, $"[{host}]:{port}");

    /// <summary>The keys known_hosts has for a server. Certificate authorities are left out: they sign keys, they are not one.</summary>
    public static IReadOnlyList<KnownKey> KnownKeys(string folder, string server)
    {
        var keys = new List<KnownKey>();
        foreach (var line in Lines(Path.Combine(folder, "known_hosts")))
        {
            var parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            var marker = parts[0].StartsWith('@') ? parts[0] : null;
            if (marker is not null)
            {
                parts = parts[1..];
            }

            if (parts.Length >= 3 && marker is null or "@revoked" && IsFor(server, parts[0]))
            {
                keys.Add(new KnownKey(parts[1], parts[2], marker is not null));
            }
        }

        return keys;
    }

    public static bool Matches(string host, IEnumerable<string> patterns)
    {
        var matched = false;
        foreach (var pattern in patterns)
        {
            var negated = pattern.StartsWith('!');
            if (FileSystemName.MatchesSimpleExpression(negated ? pattern.AsSpan(1) : pattern, host))
            {
                if (negated)
                {
                    return false;
                }

                matched = true;
            }
        }

        return matched;
    }

    public static IEnumerable<string> Lines(string file)
    {
        string[] lines;
        try
        {
            lines = File.ReadAllLines(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }

        return lines.Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith('#'));
    }

    /// <summary>A hashed name is "|1|salt|HMAC-SHA1 of the name".</summary>
    private static bool IsFor(string server, string hosts)
    {
        if (!hosts.StartsWith("|1|", StringComparison.Ordinal))
        {
            return Matches(server, hosts.Split(','));
        }

        var parts = hosts.Split('|');
        try
        {
#pragma warning disable CA5350 // The file format is OpenSSH's.
            return parts.Length == 4
                && HMACSHA1.HashData(Convert.FromBase64String(parts[2]), Encoding.UTF8.GetBytes(server.ToLowerInvariant())).AsSpan().SequenceEqual(Convert.FromBase64String(parts[3]));
#pragma warning restore CA5350
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
