using System.Text.Json.Nodes;
using HabilisTerminal.Plugins;

namespace Habilis.Network;

/// <summary>The Windows network, as Far's Network plugin shows it: computers, and the folders they share (issue #496).</summary>
public sealed class NetworkPlugin : Plugin
{
    private const string ComputersKey = "computers";

    private readonly Lock _gate = new();
    private Search? _search;

    internal INetwork Network { get; set; } = new WindowsNetwork();

    /// <summary>A listing within this time of the last search shows what that found; a later one searches again, and Ctrl+R always does.</summary>
    internal TimeSpan DiscoveryLifetime { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>Ctrl+R held down is one request: a search this young is not started over.</summary>
    internal TimeSpan KeyRepeat { get; set; } = TimeSpan.FromSeconds(1);

    public override IEnumerable<PluginMenuItem> MenuItems =>
        [new("Network", _ => Task.FromResult<IPanelProvider?>(new NetworkPanel(Host, this))) { DefaultHotkey = 'N' }];

    public override IEnumerable<PluginMenuItem> DriveMenuItems => MenuItems;

    public override IEnumerable<string> Prefixes => ["net"];

    public override IEnumerable<string> AddressCommands => ["cd"];

    public override bool HandlesAddress(string address) =>
        address.Replace('/', '\\').StartsWith(@"\\", StringComparison.Ordinal) && NetworkAddress.Parse(address) is { Server: not null, Share: null };

    public override string? ParentAddress(string folder) =>
        NetworkAddress.Parse(folder) is { Server: not null, Share: { } share } place ? $@"{place.Text}\{share}" : null;

    public override async Task<IPanelProvider?> OpenAddressAsync(string address, CancellationToken cancellationToken)
    {
        var place = NetworkAddress.Parse(address) ?? throw new PluginException($"“{address.Trim()}”: not a computer's name.");
        var panel = new NetworkPanel(Host, this);
        if (place.Server is { } server)
        {
            await panel.GoToAsync(server, place.Share, cancellationToken).ConfigureAwait(false);
            Remember(server);
        }

        return panel;
    }

    /// <summary>The computers the user added or named.</summary>
    internal IReadOnlyList<string> Saved() =>
        Host.Settings.Load()[ComputersKey] is JsonArray names
            ? [.. names.OfType<JsonValue>().Select(n => n.TryGetValue<string>(out var name) ? name : string.Empty).Where(NetworkAddress.IsServerName)]
            : [];

    internal void Remember(string server)
    {
        lock (_gate)
        {
            var saved = Saved();
            if (!saved.Contains(server, StringComparer.OrdinalIgnoreCase))
            {
                Save([.. saved, server]);
            }
        }
    }

    internal void Forget(string server)
    {
        lock (_gate)
        {
            Save([.. Saved().Where(s => !string.Equals(s, server, StringComparison.OrdinalIgnoreCase))]);
        }
    }

    /// <summary>A computer was found, or the search ended: the lists of computers are out of date.</summary>
    internal event Action? ComputersChanged;

    /// <summary>What the last search found; while one runs, that together with what it has found so far.</summary>
    internal IReadOnlyList<string> Found
    {
        get
        {
            lock (_gate)
            {
                return _search is null ? [] : [.. _search.Before.Union(_search.Found, StringComparer.OrdinalIgnoreCase)];
            }
        }
    }

    internal bool Searching
    {
        get
        {
            lock (_gate)
            {
                return _search is { EndedAt: null };
            }
        }
    }

    /// <summary>Starts a search for computers unless one runs or the last is fresh; <paramref name="again"/>: starts one anyway (Ctrl+R).</summary>
    internal void Discover(bool again = false)
    {
        Search search;
        lock (_gate)
        {
            var now = DateTime.UtcNow;
            if (_search is { } last)
            {
                var recent = last.EndedAt is { } ended ? !again && now - ended <= DiscoveryLifetime : !again || now - last.StartedAt < KeyRepeat;
                if (recent)
                {
                    return;
                }
            }

            // What is known stays in the list until this search ends.
            search = _search = new Search(Found, now);
        }

        _ = Task.Run(() => Run(search));
    }

    private void Run(Search search)
    {
        IReadOnlyList<string> found;
        try
        {
            found = Network.Discover(name => Update(search, () => search.Found = [.. search.Found.Union([name], StringComparer.OrdinalIgnoreCase)]));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Trace.WriteLine($"Network discovery failed: {ex.Message}");
            found = [];
        }

        Update(search, () =>
        {
            search.Before = [];
            search.Found = found;
            search.EndedAt = DateTime.UtcNow;
        });
    }

    /// <summary>A search that a newer one has replaced changes nothing.</summary>
    private void Update(Search search, Action change)
    {
        lock (_gate)
        {
            if (_search != search)
            {
                return;
            }

            change();
        }

        ComputersChanged?.Invoke();
    }

    private void Save(IEnumerable<string> servers)
    {
        var settings = Host.Settings.Load();
        settings[ComputersKey] = new JsonArray([.. servers.Select(s => (JsonNode)JsonValue.Create(s))]);
        Host.Settings.Save(settings);
    }

    private sealed class Search(IReadOnlyList<string> before, DateTime startedAt)
    {
        public IReadOnlyList<string> Before { get; set; } = before;

        public IReadOnlyList<string> Found { get; set; } = [];

        public DateTime StartedAt { get; } = startedAt;

        public DateTime? EndedAt { get; set; }
    }
}
