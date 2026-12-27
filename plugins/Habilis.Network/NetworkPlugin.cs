using System.Text.Json.Nodes;
using HabilisTerminal.Plugins;

namespace Habilis.Network;

/// <summary>The Windows network, as Far's Network plugin shows it: computers, and the folders they share (issue #496).</summary>
public sealed class NetworkPlugin : Plugin
{
    private const string ComputersKey = "computers";

    private readonly Lock _gate = new();
    private Task<IReadOnlyList<string>>? _discovery;
    private DateTime _discoveredAt;

    internal INetwork Network { get; set; } = new WindowsNetwork();

    /// <summary>A listing within this time of the last search shows what that found; a later one (Ctrl+R) searches again.</summary>
    internal TimeSpan DiscoveryLifetime { get; set; } = TimeSpan.FromSeconds(10);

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

    /// <summary>The search for computers now running, or the last one while it is fresh; else a new one. It never fails.</summary>
    internal Task<IReadOnlyList<string>> DiscoverAsync()
    {
        lock (_gate)
        {
            if (_discovery is null || (_discovery.IsCompleted && DateTime.UtcNow - _discoveredAt > DiscoveryLifetime))
            {
                // What the last search found stays in the list until this one ends.
                LastFound = _discovery?.Result ?? [];
                _discovery = Task.Run(Discover);
            }

            return _discovery;
        }
    }

    internal IReadOnlyList<string> LastFound { get; private set; } = [];

    internal bool LastSearchFoundNone => _discovery is { IsCompletedSuccessfully: true, Result.Count: 0 };

    private IReadOnlyList<string> Discover()
    {
        IReadOnlyList<string> found;
        try
        {
            found = Network.Discover();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Trace.WriteLine($"Network discovery failed: {ex.Message}");
            found = [];
        }

        _discoveredAt = DateTime.UtcNow;
        return found;
    }

    private void Save(IEnumerable<string> servers)
    {
        var settings = Host.Settings.Load();
        settings[ComputersKey] = new JsonArray([.. servers.Select(s => (JsonNode)JsonValue.Create(s))]);
        Host.Settings.Save(settings);
    }
}
