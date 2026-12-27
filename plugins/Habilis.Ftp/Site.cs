using System.Text.Json.Nodes;
using HabilisTerminal.Plugins;

namespace Habilis.Ftp;

internal enum SignIn
{
    Automatic,
    Password,
    KeyFile,
    Agent,
    Anonymous,
}

/// <summary>A saved connection. It holds no password: those are in Windows Credential Manager.</summary>
internal sealed record Site
{
    public string Name { get; init; } = string.Empty;

    public Protocol Protocol { get; init; } = Protocol.Sftp;

    public string Host { get; init; } = string.Empty;

    /// <summary>0: the usual port of the protocol.</summary>
    public int Port { get; init; }

    public string? User { get; init; }

    public SignIn SignIn { get; init; }

    /// <summary>A private key (SFTP) or a client certificate (FTPS).</summary>
    public string? KeyFile { get; init; }

    public string? Folder { get; init; }

    /// <summary>FTP: the server connects back to this computer.</summary>
    public bool Active { get; init; }

    /// <summary>FTP: the code page of file names; null is UTF-8.</summary>
    public string? Encoding { get; init; }

    /// <summary>Files copied at once.</summary>
    public int Parallel { get; init; } = 3;

    public ServerAddress Address => new(Protocol, Host, Port, User);

    /// <summary>The same server and user, whatever the folder and options.</summary>
    public bool Matches(ServerAddress address) =>
        address.Host is { } host && string.Equals(host, Host, StringComparison.OrdinalIgnoreCase) && address.Protocol == Protocol
        && address.ActualPort == Address.ActualPort && (address.User is null || address.User == User);
}

/// <summary>The plugin's settings: connections, and the servers the user said yes to.</summary>
internal sealed class SiteStore(IPluginSettings settings)
{
    private const string SitesKey = "sites";
    private const string HostKeysKey = "hostKeys";
    private const string CertificatesKey = "certificates";
    private const string PlainKey = "unencrypted";

    private readonly Lock _gate = new();

    public IReadOnlyList<Site> Sites()
    {
        lock (_gate)
        {
            return Read(settings.Load());
        }
    }

    /// <summary>Puts a connection in the place of <paramref name="old"/>, or at the end; the names stay unique.</summary>
    public Site Save(Site site, Site? old = null)
    {
        lock (_gate)
        {
            var root = settings.Load();
            var sites = Read(root).ToList();
            var at = old is null ? -1 : sites.FindIndex(s => s.Name == old.Name);
            if (at >= 0)
            {
                sites.RemoveAt(at);
            }

            var name = string.IsNullOrWhiteSpace(site.Name) ? site.User is null ? site.Host : $"{site.User}@{site.Host}" : site.Name.Trim();
            var unique = name;
            for (var n = 2; sites.Exists(s => string.Equals(s.Name, unique, StringComparison.OrdinalIgnoreCase)); n++)
            {
                unique = $"{name} ({n})";
            }

            site = site with { Name = unique };
            sites.Insert(at >= 0 ? at : sites.Count, site);
            Write(root, sites);
            return site;
        }
    }

    public void Delete(Site site)
    {
        lock (_gate)
        {
            var root = settings.Load();
            Write(root, Read(root).Where(s => s.Name != site.Name));
        }
    }

    /// <summary>Host keys the user accepted for a server ("host" or "[host]:port"), as "type base64".</summary>
    public IReadOnlyList<string> HostKeys(string server) => Values(HostKeysKey, server);

    /// <summary>Keeps a host key, in the place of any other of the same type.</summary>
    public void TrustHostKey(string server, string type, string key) =>
        SetValues(HostKeysKey, server, old => [.. old.Where(k => !k.StartsWith(type + " ", StringComparison.Ordinal)), $"{type} {key}"]);

    public bool IsTrustedCertificate(string server, string fingerprint) => Values(CertificatesKey, server).Contains(fingerprint);

    public void TrustCertificate(string server, string fingerprint) => SetValues(CertificatesKey, server, _ => [fingerprint]);

    public bool IsPlainAllowed(string server) => Values(PlainKey, server).Count > 0;

    public void AllowPlain(string server) => SetValues(PlainKey, server, _ => ["yes"]);

    private static List<Site> Read(JsonObject root)
    {
        var sites = new List<Site>();
        foreach (var node in root[SitesKey] as JsonArray ?? [])
        {
            // Edited by hand, or written by a later version: what cannot be read is left out, and the others still work.
            if (node is JsonObject o && Enum.TryParse<Protocol>(Text(o, "protocol"), out var protocol) && Text(o, "host") is { } host && ServerAddress.IsHost(host))
            {
                sites.Add(new Site
                {
                    Name = Text(o, "name") ?? host,
                    Protocol = protocol,
                    Host = host,
                    Port = Number(o, "port") is > 0 and < 65536 and var port ? port : 0,
                    User = Text(o, "user"),
                    SignIn = Enum.TryParse<SignIn>(Text(o, "signIn"), out var signIn) ? signIn : SignIn.Automatic,
                    KeyFile = Text(o, "keyFile"),
                    Folder = Text(o, "folder"),
                    Active = o["active"] is JsonValue active && active.TryGetValue(out bool on) && on,
                    Encoding = Text(o, "encoding"),
                    Parallel = Math.Clamp(Number(o, "parallel") ?? 3, 1, 10),
                });
            }
        }

        return sites;
    }

    private static string? Text(JsonObject o, string key) => o[key] is JsonValue value && value.TryGetValue(out string? text) ? text : null;

    private static int? Number(JsonObject o, string key) => o[key] is JsonValue value && value.TryGetValue(out int number) ? number : null;

    /// <summary>By hand: the JSON serializer remembers every type it has seen, and would keep the unloaded plugin in memory.</summary>
    private static JsonObject ToJson(Site site)
    {
        var o = new JsonObject
        {
            ["name"] = site.Name,
            ["protocol"] = site.Protocol.ToString(),
            ["host"] = site.Host,
            ["port"] = site.Port,
            ["signIn"] = site.SignIn.ToString(),
            ["active"] = site.Active,
            ["parallel"] = site.Parallel,
        };
        foreach (var (key, value) in new[] { ("user", site.User), ("keyFile", site.KeyFile), ("folder", site.Folder), ("encoding", site.Encoding) })
        {
            if (value is not null)
            {
                o[key] = value;
            }
        }

        return o;
    }

    private void Write(JsonObject root, IEnumerable<Site> sites)
    {
        root[SitesKey] = new JsonArray([.. sites.Select(ToJson)]);
        settings.Save(root);
    }

    private List<string> Values(string section, string server)
    {
        lock (_gate)
        {
            return Values(settings.Load(), section, server);
        }
    }

    private static List<string> Values(JsonObject root, string section, string server) =>
        (root[section] as JsonObject)?[server.ToLowerInvariant()] is JsonArray values ? [.. values.OfType<JsonValue>().Select(v => v.ToString())] : [];

    private void SetValues(string section, string server, Func<IReadOnlyList<string>, IReadOnlyList<string>> change)
    {
        lock (_gate)
        {
            var root = settings.Load();
            var values = change(Values(root, section, server));
            if (root[section] is not JsonObject servers)
            {
                root[section] = servers = [];
            }

            servers[server.ToLowerInvariant()] = new JsonArray([.. values.Select(v => (JsonNode)JsonValue.Create(v))]);
            settings.Save(root);
        }
    }
}

/// <summary>The form of a connection (Shift+F4, F4).</summary>
internal static class SiteForm
{
    private const string AutomaticEncoding = "Automatic (UTF-8)";

    private static readonly string[] Protocols = ["FTP (encrypted when the server can)", "FTP, always encrypted (TLS)", "FTP inside TLS (implicit, port 990)", "SFTP (over SSH)"];
    private static readonly string[] SignIns = ["Automatic", "Password", "Key or certificate file", "SSH agent", "Anonymous"];

    public static PluginForm Create(Site site, bool isNew) => new(isNew ? "New connection" : "Connection",
    [
        new ChoiceField("protocol", "Protocol", Protocols, Protocols[(int)site.Protocol]),
        new TextField("host", "Server", site.Host) { Placeholder = "host name or IP address" },
        new NumberField("port", "Port", site.Port, 0, 65535) { Description = "0: the usual one" },
        new TextField("user", "User", site.User ?? string.Empty) { Description = "The password is asked for when connecting" },
        new ChoiceField("signin", "Sign in with", SignIns, SignIns[(int)site.SignIn]) { Description = "Automatic: the SSH agent and your keys in ~/.ssh first, then a password or a code. FTP without a user: anonymous" },
        new TextField("key", "Key or certificate file", site.KeyFile ?? string.Empty) { Placeholder = @"C:\Users\me\.ssh\id_ed25519", Description = "SFTP: a private key (OpenSSH, PEM or PuTTY .ppk). FTPS: a client certificate (.pfx or .pem)" },
        new TextField("folder", "Folder to start in", site.Folder ?? string.Empty) { Placeholder = "/var/www" },
        new TextField("name", "Name in the list", site.Name) { Placeholder = "user@server" },
        new NumberField("parallel", "Files copied at once", site.Parallel, 1, 10),
        new ChoiceField("encoding", "FTP: file names in", [AutomaticEncoding, "windows-1251", "cp866", "koi8-r", "windows-1252", "iso-8859-1"], site.Encoding ?? AutomaticEncoding) { Editable = true },
        new ToggleField("active", "FTP: active mode (the server connects back)", site.Active),
    ])
    { Validate = form => Check(Read(form)) };

    public static Site Read(PluginForm form)
    {
        string? Text(string key) => form.Field<TextField>(key).Value.Trim() is { Length: > 0 } text ? text : null;
        int Choice(string key, string[] choices) => Math.Max(0, Array.IndexOf(choices, form.Field<ChoiceField>(key).Value));
        var encoding = form.Field<ChoiceField>("encoding").Value.Trim();
        return new Site
        {
            Protocol = (Protocol)Choice("protocol", Protocols),
            Host = Text("host") ?? string.Empty,
            Port = form.Field<NumberField>("port").Value,
            User = Text("user"),
            SignIn = (SignIn)Choice("signin", SignIns),
            KeyFile = Text("key")?.Trim('"'),
            Folder = Text("folder"),
            Name = Text("name") ?? string.Empty,
            Parallel = form.Field<NumberField>("parallel").Value,
            Encoding = encoding.Length == 0 || encoding == AutomaticEncoding ? null : encoding,
            Active = form.Field<ToggleField>("active").Value,
        };
    }

    private static string? Check(Site site) =>
        !ServerAddress.IsHost(site.Host) ? "Type the server's name or IP address, without sftp:// and without a folder."
        : site.SignIn == SignIn.KeyFile && site.KeyFile is null ? "Name the key or certificate file."
        : site.KeyFile is { } file && !File.Exists(KeyFiles.Expand(file)) ? $"{file}: no such file."
        : site.SignIn == SignIn.Agent && site.Protocol != Protocol.Sftp ? "The SSH agent works with SFTP only."
        : site.SignIn == SignIn.Anonymous && site.Protocol == Protocol.Sftp ? "SFTP has no anonymous sign-in."
        : site.Encoding is { } encoding && !Encodings.Exists(encoding) ? $"{encoding}: no such code page."
        : null;
}

internal static class Encodings
{
    public static bool Exists(string name)
    {
        try
        {
            Get(name);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    public static System.Text.Encoding Get(string? name) =>
        name is null ? new System.Text.UTF8Encoding(false)
        : System.Text.CodePagesEncodingProvider.Instance.GetEncoding(name) ?? System.Text.Encoding.GetEncoding(name);
}

internal static class KeyFiles
{
    /// <summary>"~/.ssh/key" as a full path.</summary>
    public static string Expand(string path) =>
        path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith(@"~\", StringComparison.Ordinal)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path[2..])
            : Environment.ExpandEnvironmentVariables(path);
}
