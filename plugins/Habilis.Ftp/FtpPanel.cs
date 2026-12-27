using System.Globalization;
using System.Runtime.CompilerServices;
using HabilisTerminal.Plugins;

namespace Habilis.Ftp;

/// <summary>The list of connections, or a folder on a server.</summary>
internal sealed partial class FtpPanel : IPanelProvider, IPanelCommands, IGetFiles, IPutFiles, IDeleteEntries, IMakeFolder
{
    internal const string AddressKey = "address";
    internal const string ModeKey = "mode";
    internal const string OwnerKey = "owner";

    private static readonly IReadOnlyList<PanelLayout> SiteLayouts = [new("Connections", [new(AddressKey, "Address", 300)])];
    private static readonly IReadOnlyList<PanelLayout> FileLayouts =
    [
        new("Files", [PanelColumn.Size, PanelColumn.Modified]),
        new("Permissions", [PanelColumn.Size, PanelColumn.Modified, new(ModeKey, "Permissions", 92), new(OwnerKey, "Owner", 110)]),
        new("Names", []),
    ];

    private readonly IPluginHost _host;
    private readonly FtpPlugin _plugin;
    private readonly IReadOnlyList<PanelCommand> _siteCommands;
    private readonly IReadOnlyList<PanelCommand> _fileCommands;
    private ServerLease? _server;
    private string _path = "/";

    /// <summary>The last folder that could be listed: where the panel stays when the next one cannot.</summary>
    private string? _listed;

    public FtpPanel(IPluginHost host, FtpPlugin plugin)
    {
        _host = host;
        _plugin = plugin;
        _siteCommands =
        [
            new PanelCommand("New connection", "Shift+F4", _ => EditAsync(null)),
            new PanelCommand("Add a connection", "F7", _ => EditAsync(null)),
            new PanelCommand("Edit the connection", "F4", c => c.Current?.Tag is Site site ? EditAsync(site) : Task.CompletedTask) { AppliesTo = (current, _) => current?.Tag is Site },
            new PanelCommand("Forget the saved password", null, ForgetPasswordAsync) { AppliesTo = (current, _) => current?.Tag is Site },
        ];
        _fileCommands =
        [
            new PanelCommand("Rename or move on the server", "Shift+F6", RenameAsync) { AppliesTo = (current, _) => current?.Tag is RemoteItem },
            new PanelCommand("Permissions", "Ctrl+A", SetModeAsync) { AppliesTo = (current, _) => current?.Tag is RemoteItem },
        ];
    }

    public string Title => _server is { } server ? $"{ServerAddress.Schemes[(int)server.Site.Protocol].ToUpperInvariant()} · {server.Site.Name switch { "" => server.Site.Host, var name => name }}" : "FTP and SFTP";

    public string Location => _server is { } server ? server.Site.Address.Server + RemotePath.AsFolder(_path) : ServerAddress.List;

    public IReadOnlyList<PanelLayout> Layouts => _server is null ? SiteLayouts : FileLayouts;

    public IReadOnlyList<PanelSortKey> SortKeys => _server is null ? [new(AddressKey, "Address")] : [new(ModeKey, "Permissions"), new(OwnerKey, "Owner")];

    public IReadOnlyList<PanelCommand> Commands => _server is null ? _siteCommands : _fileCommands;

    public string? InitialCursor { get; private set; }

    public bool CanMove => true;

    public IReadOnlyList<InfoLine> Info => _server is { } server
        ?
        [
            new("Server", server.Site.Address.Server),
            new("Folder", _path),
            new("Encryption", server.Remote.Security),
            new("Files copied at once", server.Site.Parallel.ToString(CultureInfo.CurrentCulture)),
        ]
        : [new("View", "Saved connections"), new("Passwords", "in Windows Credential Manager, if you save them")];

    public string? EntryAddress(PanelEntry entry) => entry.Tag switch
    {
        Site site => site.Address.Server,
        RemoteItem item when _server is { } server => server.Site.Address.Server + (item.IsFolder ? RemotePath.AsFolder(item.Path) : item.Path),
        _ => null,
    };

    public string? ResolveAddress(string text)
    {
        text = text.Trim().Replace('\\', '/');
        if (_server is not { } server)
        {
            return _plugin.Store.Sites().FirstOrDefault(s => string.Equals(s.Name, text, StringComparison.OrdinalIgnoreCase))?.Address.Server;
        }

        var path = text is "~" || text.StartsWith("~/", StringComparison.Ordinal) ? server.Remote.Home + text[1..]
            : text.StartsWith('/') ? text
            : RemotePath.Combine(_path, text);
        return text.Length == 0 ? null : server.Site.Address.Server + RemotePath.Normalize(path);
    }

    /// <summary>Goes to a server; the panel stays where it is when that fails. A file's address opens its folder, with the cursor on it.</summary>
    internal async Task<Site> ConnectAsync(Site site, string? path, CancellationToken cancellationToken)
    {
        var server = await _plugin.AcquireAsync(site, cancellationToken).ConfigureAwait(false);
        try
        {
            var home = server.Remote.Home;
            string? cursor = null;
            var wanted = path ?? (site.Folder is { } start ? RemotePath.Normalize(start.StartsWith('/') ? start : RemotePath.Combine(home, start.TrimStart('~'))) : null);
            if (wanted is not null)
            {
                var item = await server.Remote.FindAsync(wanted, cancellationToken).ConfigureAwait(false);
                if (item is null && path is not null)
                {
                    throw new PluginException($"“{wanted}”: there is no such file or folder on the server.");
                }

                if (item is null)
                {
                    _host.ShowStatus($"The folder “{wanted}” to start in is not there.");
                    wanted = null;
                }
                else if (!item.IsFolder)
                {
                    cursor = item.Name;
                    wanted = RemotePath.Parent(wanted);
                }
            }

            await LeaveAsync().ConfigureAwait(false);
            _server = server;
            _path = wanted ?? home;
            _listed = null;
            InitialCursor = cursor;
            return server.Site;
        }
        catch (Exception ex)
        {
            await server.DisposeAsync().ConfigureAwait(false);
            if (RemoteErrors.IsCancel(ex, cancellationToken))
            {
                throw;
            }

            throw RemoteErrors.Describe(ex, $"Opening “{site.Host}”");
        }
    }

    public async IAsyncEnumerable<IReadOnlyList<PanelEntry>> ListAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (_server is not { } server)
        {
            var sites = _plugin.Store.Sites();
            yield return [.. sites.Select(ToEntry)];
            if (sites.Count == 0)
            {
                _host.ShowStatus("No connections yet. Shift+F4 adds one, or type: cd sftp://user@server/");
            }

            yield break;
        }

        var path = _path;
        IReadOnlyList<RemoteItem> items;
        try
        {
            items = await server.Remote.ListAsync(path, cancellationToken).ConfigureAwait(false);
            _listed = path;
        }
        catch (Exception ex) when (!RemoteErrors.IsCancel(ex, cancellationToken))
        {
            if (ReferenceEquals(_server, server) && _path == path && _listed is { } last)
            {
                _path = last;
            }

            throw RemoteErrors.Describe(ex, $"Opening “{path}”");
        }

        yield return [.. items.Select(ToEntry)];
    }

    public async Task<bool> EnterAsync(PanelEntry entry, CancellationToken cancellationToken)
    {
        InitialCursor = null;
        switch (entry.Tag)
        {
            case Site site:
                var signedIn = await ConnectAsync(site, null, cancellationToken).ConfigureAwait(false);
                if (site.User is null && signedIn.User is not null)
                {
                    _plugin.Store.Save(site with { User = signedIn.User }, site);
                }

                return true;
            case RemoteItem { IsFolder: true } folder:
                _path = folder.Path;
                return true;
            default:
                return false;
        }
    }

    /// <summary>Folder, its parent, and so on to "/", the list of connections, out of the plugin.</summary>
    public async Task<bool> GoUpAsync(CancellationToken cancellationToken)
    {
        InitialCursor = null;
        if (_server is null)
        {
            return false;
        }

        if (_path == "/")
        {
            await LeaveAsync().ConfigureAwait(false);
        }
        else
        {
            _path = RemotePath.Parent(_path);
        }

        return true;
    }

    public ValueTask DisposeAsync() => LeaveAsync();

    public async Task MakeFolderAsync(string name, CancellationToken cancellationToken)
    {
        if (_server is not { } server)
        {
            throw new PluginException("Open a connection to make a folder on its server.");
        }

        CheckName(name);
        var path = RemotePath.Combine(_path, name);
        await RunAsync(server, remote => remote.MakeFolderAsync(path, cancellationToken), $"Making the folder “{name}”", cancellationToken).ConfigureAwait(false);
    }

    internal static string ModeText(int mode)
    {
        Span<char> text = stackalloc char[9];
        for (var i = 0; i < 9; i++)
        {
            text[i] = (mode & (0x100 >> i)) != 0 ? "rwx"[i % 3] : '-';
        }

        foreach (var (bit, at, letter) in new[] { (0x800, 2, 's'), (0x400, 5, 's'), (0x200, 8, 't') })
        {
            if ((mode & bit) != 0)
            {
                text[at] = text[at] == 'x' ? letter : char.ToUpperInvariant(letter);
            }
        }

        return new string(text);
    }

    private static PanelEntry ToEntry(Site site) => new(site.Name, IsFolder: true)
    {
        Icon = PanelIcons.Computer,
        Tag = site,
        Cells = new Dictionary<string, CellValue> { [AddressKey] = site.Address.Server },
    };

    private static PanelEntry ToEntry(RemoteItem item) => new(item.Name, item.IsFolder, item.IsFolder ? null : item.Size, item.Modified)
    {
        Tag = item,
        Cells = new Dictionary<string, CellValue>
        {
            [ModeKey] = item.Mode is { } mode ? (item.IsLink ? "→ " : string.Empty) + ModeText(mode) : new CellValue(string.Empty),
            [OwnerKey] = item.Owner is { } owner ? owner : new CellValue(string.Empty),
        },
    };

    private static void CheckName(string name)
    {
        if (name.Length == 0 || name is "." or ".." || name.Contains('/', StringComparison.Ordinal) || name.Any(char.IsControl))
        {
            throw new PluginException($"“{name}” cannot be a name on the server.");
        }
    }

    private async ValueTask LeaveAsync()
    {
        var server = _server;
        _server = null;
        _path = "/";
        _listed = null;
        if (server is not null)
        {
            await server.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>One action on the server, with its connection held and its error put in words.</summary>
    private static async Task RunAsync(ServerLease server, Func<IRemote, Task> action, string what, CancellationToken cancellationToken)
    {
        await using var held = server.Share();
        try
        {
            await action(held.Remote).ConfigureAwait(false);
        }
        catch (Exception ex) when (!RemoteErrors.IsCancel(ex, cancellationToken))
        {
            throw RemoteErrors.Describe(ex, what);
        }
    }

    private async Task EditAsync(Site? site)
    {
        var form = SiteForm.Create(site ?? new Site(), isNew: site is null);
        if (await _host.Dialogs.EditAsync(form).ConfigureAwait(false))
        {
            _plugin.Store.Save(SiteForm.Read(form), site);
        }
    }

    private Task ForgetPasswordAsync(PanelCommandContext context)
    {
        if (context.Current?.Tag is Site site)
        {
            _plugin.Secrets.Forget(site.Address.Server);
            _host.ShowStatus($"The password of “{site.Name}” is no longer kept.");
        }

        return Task.CompletedTask;
    }

    private async Task RenameAsync(PanelCommandContext context)
    {
        if (context.Current?.Tag is not RemoteItem item || _server is not { } server)
        {
            return;
        }

        var text = (await _host.Dialogs.InputAsync("Rename or move on the server", $"New name of {item.Name}, or a path:", item.Name).ConfigureAwait(false))?.Trim();
        if (string.IsNullOrEmpty(text) || text == item.Name)
        {
            return;
        }

        var token = context.CancellationToken;
        await RunAsync(server, async remote =>
        {
            var target = RemotePath.Normalize(text.StartsWith('/') ? text : RemotePath.Combine(RemotePath.Parent(item.Path), text));
            if (await remote.FindAsync(target, token).ConfigureAwait(false) is { } there)
            {
                // A folder takes the item in. Letter case alone may differ on a server that ignores it.
                target = there.IsFolder && there.Path != item.Path ? RemotePath.Combine(target, item.Name) : target;
                if (!there.IsFolder || await remote.FindAsync(target, token).ConfigureAwait(false) is not null)
                {
                    throw new PluginException($"“{target}” is already there.");
                }
            }

            await remote.RenameAsync(item.Path, target, item.IsLink, token).ConfigureAwait(false);
        }, $"Renaming “{item.Name}”", token).ConfigureAwait(false);
    }

    private async Task SetModeAsync(PanelCommandContext context)
    {
        var items = context.Selected.Select(e => e.Tag).OfType<RemoteItem>().ToList();
        if (items.Count == 0 || _server is not { } server)
        {
            return;
        }

        var current = items[0].Mode is { } known ? Convert.ToString(known, 8).PadLeft(3, '0') : string.Empty;
        var what = items.Count == 1 ? items[0].Name : $"{items.Count} items";
        var text = (await _host.Dialogs.InputAsync("Permissions", $"Permissions of {what}, as in chmod (for example 644 or 755):", current).ConfigureAwait(false))?.Trim();
        if (string.IsNullOrEmpty(text) || (items.Count == 1 && text == current))
        {
            return;
        }

        if (text.Length is < 3 or > 4 || text.Any(c => c is < '0' or > '7'))
        {
            throw new PluginException($"“{text}”: permissions are three or four digits from 0 to 7, for example 644.");
        }

        foreach (var item in items)
        {
            await RunAsync(server, remote => remote.SetModeAsync(item.Path, Convert.ToInt32(text, 8), context.CancellationToken), $"Permissions of “{item.Name}”", context.CancellationToken).ConfigureAwait(false);
        }
    }
}
