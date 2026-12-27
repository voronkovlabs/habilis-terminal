using HabilisTerminal.Plugins;

namespace Habilis.Ftp;

/// <summary>
/// Files on FTP, FTPS and SFTP servers as folders (issue #499): <c>ftp:</c> for the list of connections,
/// <c>sftp://user@host/folder/</c> for a place on a server, also after <c>cd</c>.
/// </summary>
public sealed class FtpPlugin : Plugin
{
    private readonly Lock _gate = new();
    private readonly List<ServerLease> _open = [];

    internal SiteStore Store { get; private set; } = null!;

    internal Secrets Secrets { get; private set; } = null!;

    /// <summary>Where the user's SSH keys, known_hosts and config are.</summary>
    internal string SshFolder { get; set; } = SshFiles.DefaultFolder;

    internal SshAgent Agent { get; set; } = SshAgent.Default;

    public override IEnumerable<PluginMenuItem> MenuItems =>
        [new("FTP and SFTP", _ => Task.FromResult<IPanelProvider?>(new FtpPanel(Host, this))) { DefaultHotkey = 'F' }];

    public override IEnumerable<PluginMenuItem> DriveMenuItems => MenuItems;

    public override IEnumerable<string> Prefixes => ServerAddress.Schemes;

    public override IEnumerable<string> AddressCommands => ["cd"];

    public override void Initialize(IPluginHost host)
    {
        base.Initialize(host);
        Store = new SiteStore(host.Settings);
        Secrets = new Secrets(OperatingSystem.IsWindows() ? new CredentialManagerStore() : null);
    }

    /// <summary>For tests, which keep no passwords in Windows.</summary>
    internal void UseSecretStore(ISecretStore? store) => Secrets = new Secrets(store);

    public override async Task<IPanelProvider?> OpenAddressAsync(string address, CancellationToken cancellationToken)
    {
        var place = ServerAddress.Parse(address, out var password) ?? throw new PluginException("Not an address of a server. It looks like this: sftp://user@server/folder/");
        var panel = new FtpPanel(Host, this);
        if (place.Host is null)
        {
            return panel;
        }

        var saved = Store.Sites().FirstOrDefault(s => s.Matches(place));
        var site = saved ?? new Site { Protocol = place.Protocol, Host = place.Host, Port = place.Port == ServerAddress.DefaultPort(place.Protocol) ? 0 : place.Port, User = place.User };
        if (password is not null)
        {
            Secrets.Remember(site.Address.Server, password);
        }

        try
        {
            site = await panel.ConnectAsync(site, place.Path, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await panel.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        if (saved is null && !Store.Sites().Any(s => s.Matches(site.Address)))
        {
            Store.Save(site);
        }

        return panel;
    }

    /// <summary>A connection to a server: the one another panel has, or a new one.</summary>
    internal async Task<ServerLease> AcquireAsync(Site site, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (_open.Find(l => l.IsFor(site)) is { } open)
            {
                open.Users++;
                return open;
            }
        }

        var services = new SignInServices(Host.Dialogs, Store, Secrets, SshFolder, Agent);
        ServerLease lease;
        if (site.Protocol == Protocol.Sftp)
        {
            var signIn = new SftpSignIn(site, services);
            lease = new ServerLease(this, await signIn.OpenAsync(cancellationToken).ConfigureAwait(false), signIn.Site);
        }
        else
        {
            var signIn = new FtpSignIn(site, services);
            lease = new ServerLease(this, await signIn.OpenAsync(cancellationToken).ConfigureAwait(false), signIn.Site);
        }

        lock (_gate)
        {
            _open.Add(lease);
        }

        return lease;
    }

    internal ServerLease Share(ServerLease lease)
    {
        lock (_gate)
        {
            lease.Users++;
            return lease;
        }
    }

    internal async ValueTask ReleaseAsync(ServerLease lease)
    {
        lock (_gate)
        {
            if (--lease.Users > 0)
            {
                return;
            }

            _open.Remove(lease);
        }

        await lease.Remote.DisposeAsync().ConfigureAwait(false);
    }
}

/// <summary>A connection its panels and running operations share; the last one out closes it.</summary>
internal sealed class ServerLease(FtpPlugin plugin, IRemote remote, Site site) : IAsyncDisposable
{
    public IRemote Remote => remote;

    /// <summary>With the user the sign-in found out.</summary>
    public Site Site => site;

    /// <summary>Counted under the plugin's lock.</summary>
    public int Users { get; set; } = 1;

    public bool IsFor(Site other) => Same(other) == Same(site);

    public ServerLease Share() => plugin.Share(this);

    public ValueTask DisposeAsync() => plugin.ReleaseAsync(this);

    private static Site Same(Site s) => s with { Name = string.Empty, Folder = null, Host = s.Host.ToLowerInvariant() };
}
