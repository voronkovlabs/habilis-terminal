using System.Runtime.CompilerServices;
using HabilisTerminal.Plugins;

namespace Habilis.Network;

/// <summary>The computers, or the shares of one. A share opens as an ordinary folder, so everything about files is the host's.</summary>
internal sealed class NetworkPanel : IPanelProvider, IFolderEntries, IPanelCommands
{
    internal const string FoundKey = "found";
    internal const string DriveKey = "drive";
    internal const string CommentKey = "comment";

    private static readonly PanelLayout Computers = new("Computers", [new(FoundKey, "Known from", 180)]);
    private static readonly PanelLayout Folders = new("Shared folders", [new(DriveKey, "Drive", 56), new(CommentKey, "Comment", 220)]);

    private readonly IPluginHost _host;
    private readonly NetworkPlugin _plugin;
    private IReadOnlyList<Share>? _loaded;
    private Task<IReadOnlyList<string>>? _awaited;
    private bool _showHidden;
    private volatile bool _disposed;

    public NetworkPanel(IPluginHost host, NetworkPlugin plugin)
    {
        _host = host;
        _plugin = plugin;
        Commands =
        [
            new PanelCommand("Connect as another user", "F4", ConnectAsAsync) { AppliesTo = (current, _) => current?.Tag is not null },
            new PanelCommand("Map to a drive letter", "F5", MapAsync) { AppliesTo = (current, _) => current?.Tag is Share },
            new PanelCommand("Add a computer", "F7", AddAsync) { AppliesTo = (_, _) => Server is null },
            // One command, as the host goes by the key alone.
            new PanelCommand("Disconnect the drive, or remove the computer from the list", "F8", RemoveAsync)
            {
                AppliesTo = (current, _) => current?.Tag is Computer { Saved: true } || (current?.Tag is Share && LetterIn(current) is not null),
            },
            new PanelCommand("Show or hide hidden shares", "Ctrl+H", _ => ToggleHidden()) { AppliesTo = (_, _) => Server is not null },
        ];
    }

    /// <summary>A row of the first list; <paramref name="Saved"/>: the user added it, so it can be removed.</summary>
    internal sealed record Computer(string Name, bool Saved);

    internal string? Server { get; private set; }

    public string Title => Server is null ? "Network" : $"Network · {Server}";

    public string Location => new NetworkAddress(Server).Text;

    public IReadOnlyList<PanelLayout> Layouts => [Server is null ? Computers : Folders];

    public IReadOnlyList<PanelSortKey> SortKeys => [new(FoundKey, "Known from"), new(DriveKey, "Drive"), new(CommentKey, "Comment")];

    public string? InitialCursor { get; private set; }

    public IReadOnlyList<PanelCommand> Commands { get; }

    public IReadOnlyList<InfoLine> Info =>
        Server is { } server
            ? [new("Computer", server), new("Hidden shares", _showHidden ? "shown (Ctrl+H hides)" : "not shown (Ctrl+H shows)")]
            : [new("View", "Computers on the network"), new("Search", _awaited is { IsCompleted: false } ? "looking for computers…" : _plugin.LastSearchFoundNone ? "found no computers (Windows does not look on a public network)" : "finished (Ctrl+R searches again)")];

    public string? EntryAddress(PanelEntry entry) => Server is { } server ? $@"\\{server}\{entry.Name}" : $@"\\{entry.Name}";

    public string? ResolveAddress(string text)
    {
        var name = text.Trim().Replace('/', '\\').Trim('\\');
        if (name == "..")
        {
            return Server is null ? null : NetworkAddress.Prefix;
        }

        return name.Length == 0 || name.StartsWith('.') ? null
            : Server is { } server ? $@"\\{server}\{name}"
            : name.Contains('\\') ? $@"\\{name}"
            : NetworkAddress.Parse(name)?.Text;
    }

    /// <summary>Goes to a computer once it has answered, signing in when it asks for that; the panel stays where it is otherwise.</summary>
    internal async Task GoToAsync(string server, string? share, CancellationToken cancellationToken)
    {
        _loaded = await SharesAsync(server, cancellationToken).ConfigureAwait(false);
        Server = server;
        InitialCursor = share;
        _showHidden |= share?.EndsWith('$') == true;
    }

    public async IAsyncEnumerable<IReadOnlyList<PanelEntry>> ListAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (Server is { } server)
        {
            var shares = _loaded ?? await SharesAsync(server, cancellationToken).ConfigureAwait(false);
            _loaded = null;
            var drives = await OffThread(_plugin.Network.Drives, cancellationToken).ConfigureAwait(false);
            var shown = shares.Where(s => _showHidden || !s.Hidden).ToList();
            yield return [.. shown.Select(s => ToEntry(s, LetterOf(drives, server, s.Name)))];

            // After the rows: the host puts its own note over a message that comes before the first of them.
            if (shown.Count == 0)
            {
                _host.ShowStatus(shares.Count == 0 ? $"“{server}” shares no folders." : $"“{server}” has only hidden shares: Ctrl+H shows them.");
            }

            yield break;
        }

        // The search takes seconds: what is known shows at once, and the rest comes when it ends.
        var search = _plugin.DiscoverAsync();
        var found = search.IsCompleted ? await search.ConfigureAwait(false) : _plugin.LastFound;
        if (!search.IsCompleted)
        {
            RefreshAfter(search);
        }

        var connected = await OffThread(_plugin.Network.Drives, cancellationToken).ConfigureAwait(false);
        var computers = ToEntries(_plugin.Saved(), connected, found);
        yield return computers;
        if (computers.Count == 0)
        {
            _host.ShowStatus(ReferenceEquals(_awaited, search) && !search.IsCompleted
                ? "Looking for computers…"
                : "Windows found no computers (it does not look on a public network). F7 adds one by name.");
        }
    }

    public async Task<bool> EnterAsync(PanelEntry entry, CancellationToken cancellationToken)
    {
        if (entry.Tag is not Computer computer)
        {
            return false;
        }

        await GoToAsync(computer.Name, null, cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task<string?> FolderOfAsync(PanelEntry entry, CancellationToken cancellationToken)
    {
        if (entry.Tag is not Share share || Server is not { } server)
        {
            return null;
        }

        var path = $@"\\{server}\{share.Name}";
        await WithSignInAsync(server, path, () => _plugin.Network.Connect(path), cancellationToken).ConfigureAwait(false);
        return path;
    }

    public Task<bool> GoUpAsync(CancellationToken cancellationToken)
    {
        if (Server is null)
        {
            return Task.FromResult(false);
        }

        Server = null;
        _loaded = null;
        InitialCursor = null;
        return Task.FromResult(true);
    }

    public ValueTask DisposeAsync()
    {
        _disposed = true;
        return ValueTask.CompletedTask;
    }

    internal static IReadOnlyList<PanelEntry> ToEntries(IReadOnlyList<string> saved, IReadOnlyList<MappedDrive> drives, IReadOnlyList<string> found)
    {
        var known = new Dictionary<string, (string Name, List<string> From)>(StringComparer.OrdinalIgnoreCase);
        void Add(string name, string from)
        {
            if (!known.TryGetValue(name, out var computer))
            {
                known[name] = computer = (name, []);
            }

            if (!computer.From.Contains(from))
            {
                computer.From.Add(from);
            }
        }

        foreach (var name in found)
        {
            Add(name, "Network");
        }

        foreach (var drive in drives)
        {
            if (drive.Remote.StartsWith(@"\\", StringComparison.Ordinal) && NetworkAddress.Parse(drive.Remote) is { Server: { } server })
            {
                Add(server, $"Drive {drive.Letter}");
            }
        }

        foreach (var name in saved)
        {
            Add(name, "Added");
        }

        return [.. known.Values.Select(c => new PanelEntry(c.Name, IsFolder: true)
        {
            Icon = PanelIcons.Computer,
            Tag = new Computer(c.Name, saved.Contains(c.Name, StringComparer.OrdinalIgnoreCase)),
            Cells = new Dictionary<string, CellValue> { [FoundKey] = string.Join(", ", c.From) },
        })];
    }

    private static PanelEntry ToEntry(Share share, string? letter) => new(share.Name, IsFolder: true)
    {
        Icon = PanelIcons.SharedFolder,
        Tag = share,
        Tone = share.Hidden ? RowTone.Dim : RowTone.Normal,
        Cells = new Dictionary<string, CellValue> { [DriveKey] = new(letter ?? string.Empty, letter), [CommentKey] = new(share.Comment, share.Comment) },
    };

    private static string? LetterIn(PanelEntry entry) => entry.Cells?[DriveKey].SortValue as string;

    private static string? LetterOf(IReadOnlyList<MappedDrive> drives, string server, string share) =>
        drives.FirstOrDefault(d => string.Equals(d.Remote.TrimEnd('\\'), $@"\\{server}\{share}", StringComparison.OrdinalIgnoreCase))?.Letter;

    /// <summary>A computer that does not answer holds a call for up to a minute: Cancel leaves it to end by itself.</summary>
    private static async Task<T> OffThread<T>(Func<T> call, CancellationToken cancellationToken) =>
        await Task.Run(call, cancellationToken).WaitAsync(cancellationToken).ConfigureAwait(false);

    private Task<IReadOnlyList<Share>> SharesAsync(string server, CancellationToken cancellationToken) =>
        WithSignInAsync(server, $@"\\{server}\IPC$", () => _plugin.Network.Shares(server), cancellationToken);

    private Task<bool> WithSignInAsync(string server, string remote, Action call, CancellationToken cancellationToken) =>
        WithSignInAsync(server, remote, () => { call(); return true; }, cancellationToken);

    /// <summary>Makes the call; when the computer wants another user, asks for one, connects <paramref name="remote"/> and makes it again.</summary>
    private async Task<T> WithSignInAsync<T>(string server, string remote, Func<T> call, CancellationToken cancellationToken)
    {
        try
        {
            return await OffThread(call, cancellationToken).ConfigureAwait(false);
        }
        catch (NetworkException ex) when (ex.NeedsSignIn)
        {
            if (!await SignInAsync(server, remote, ex.Message, cancellationToken).ConfigureAwait(false))
            {
                throw new PluginException(ex.Message);
            }
        }
        catch (NetworkException ex)
        {
            throw new PluginException(ex.Message);
        }

        try
        {
            return await OffThread(call, cancellationToken).ConfigureAwait(false);
        }
        catch (NetworkException ex)
        {
            throw new PluginException(ex.Message);
        }
    }

    /// <summary>Asks for a user and a password until they fit; false when the user gives up. The password is never kept here.</summary>
    private async Task<bool> SignInAsync(string server, string remote, string? reason, CancellationToken cancellationToken)
    {
        var user = string.Empty;
        while (true)
        {
            var prompt = (reason is null ? string.Empty : reason + "\n") + $@"User on {server} (or DOMAIN\user):";
            user = (await _host.Dialogs.InputAsync($"Connect to {server}", prompt, user).ConfigureAwait(false))?.Trim();
            if (string.IsNullOrEmpty(user) || await _host.Dialogs.InputSecretAsync($"Connect to {server}", $"Password of {user}:").ConfigureAwait(false) is not { } password)
            {
                return false;
            }

            // A bare name is a user of that computer, not of this one.
            var full = user.Contains('\\') || user.Contains('@') ? user : $@"{server}\{user}";
            try
            {
                await OffThread(() => { _plugin.Network.Connect(remote, user: full, password: password); return true; }, cancellationToken).ConfigureAwait(false);
            }
            catch (NetworkException ex) when (ex.WrongPassword)
            {
                reason = ex.Message;
                continue;
            }
            catch (NetworkException ex)
            {
                throw new PluginException(ex.Message);
            }

            if (await _host.Dialogs.ConfirmAsync("Save the password?", $"Keep the password of {full} in Windows Credential Manager, so that Windows connects to {server} by itself next time?", confirmText: "Save").ConfigureAwait(false))
            {
                try
                {
                    _plugin.Network.SavePassword(server, full, password);
                }
                catch (NetworkException ex)
                {
                    _host.ShowStatus($"Connected, but the password was not saved: {ex.Message}");
                }
            }

            return true;
        }
    }

    private async Task ConnectAsAsync(PanelCommandContext context)
    {
        var (server, remote) = context.Current?.Tag switch
        {
            Computer computer => (computer.Name, $@"\\{computer.Name}\IPC$"),
            Share share => (Server!, $@"\\{Server}\{share.Name}"),
            _ => (null, string.Empty),
        };
        if (server is not null && await SignInAsync(server, remote, null, context.CancellationToken).ConfigureAwait(false))
        {
            _host.ShowStatus($"Connected to “{server}”.");
        }
    }

    private async Task MapAsync(PanelCommandContext context)
    {
        if (context.Current?.Tag is not Share share || Server is not { } server)
        {
            _host.ShowStatus("F5 maps a shared folder to a drive letter: go into a computer first.");
            return;
        }

        var remote = $@"\\{server}\{share.Name}";
        var letters = await OffThread(_plugin.Network.FreeLetters, context.CancellationToken).ConfigureAwait(false);
        if (letters.Count == 0)
        {
            throw new PluginException("No drive letter is free.");
        }

        var form = new PluginForm($"Map {remote}",
        [
            new ChoiceField("letter", "Drive letter", letters, letters[0]),
            new ToggleField("keep", "Connect again at the next sign-in", true),
        ]);
        if (!await _host.Dialogs.EditAsync(form).ConfigureAwait(false))
        {
            return;
        }

        var letter = form.Field<ChoiceField>("letter").Value;
        var keep = form.Field<ToggleField>("keep").Value;
        await WithSignInAsync(server, remote, () => _plugin.Network.Connect(remote, letter, keep), context.CancellationToken).ConfigureAwait(false);
        _host.ShowStatus($"{letter} is now “{remote}”.");
    }

    private Task RemoveAsync(PanelCommandContext context)
    {
        switch (context.Current)
        {
            case { Tag: Computer { Saved: true } computer }:
                return ForgetAsync(computer);
            case { Tag: Computer computer }:
                _host.ShowStatus($"“{computer.Name}” was not added by hand: it is listed while Windows sees it or a drive is on it.");
                return Task.CompletedTask;
            case { Tag: Share share } entry when LetterIn(entry) is { } letter:
                return DisconnectAsync(share, letter, context.CancellationToken);
            case { Tag: Share share }:
                _host.ShowStatus($"“{share.Name}” has no drive letter to disconnect.");
                return Task.CompletedTask;
            default:
                return Task.CompletedTask;
        }
    }

    private async Task DisconnectAsync(Share share, string letter, CancellationToken cancellationToken)
    {
        if (!await _host.Dialogs.ConfirmAsync("Disconnect the drive", $@"Disconnect {letter} from \\{Server}\{share.Name}? The files stay on {Server}.", confirmText: "Disconnect").ConfigureAwait(false))
        {
            return;
        }

        try
        {
            await OffThread(() => { _plugin.Network.Disconnect(letter); return true; }, cancellationToken).ConfigureAwait(false);
        }
        catch (NetworkException ex)
        {
            throw new PluginException(ex.Message);
        }
    }

    private async Task ForgetAsync(Computer computer)
    {
        if (await _host.Dialogs.ConfirmAsync("Remove the computer", $"Remove {computer.Name} from this list? Nothing changes on the computer.", confirmText: "Remove").ConfigureAwait(false))
        {
            _plugin.Forget(computer.Name);
        }
    }

    private async Task AddAsync(PanelCommandContext context)
    {
        if (Server is not null)
        {
            _host.ShowStatus("F7 adds a computer in the list of computers.");
            return;
        }

        var text = await _host.Dialogs.InputAsync("Add a computer", "Name or IP address:").ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        if (NetworkAddress.Parse(text) is not { Server: { } server })
        {
            throw new PluginException($"“{text.Trim()}”: not a computer's name.");
        }

        _plugin.Remember(server);
    }

    private Task ToggleHidden()
    {
        _showHidden = !_showHidden;
        return Task.CompletedTask;
    }

    /// <summary>Lists the computers again when the search ends, once per search, unless the panel has gone elsewhere.</summary>
    private void RefreshAfter(Task<IReadOnlyList<string>> search)
    {
        if (ReferenceEquals(_awaited, search))
        {
            return;
        }

        _awaited = search;
        _ = search.ContinueWith(
            _ =>
            {
                if (!_disposed && Server is null)
                {
                    _host.Refresh(this);
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.None,
            TaskScheduler.Default);
    }
}
