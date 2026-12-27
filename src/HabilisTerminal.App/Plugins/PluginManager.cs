using System.IO;
using HabilisTerminal.Core.Plugins;
using HabilisTerminal.Core.Settings;
using HabilisTerminal.Plugins;

namespace HabilisTerminal.App.Plugins;

/// <summary>
/// The loaded plugins and their entry points: menus, prefixes, configuration (docs/plugins.md §3, §5). Every call into
/// a plugin goes through <see cref="Guard{T}"/>, so a failing plugin never takes the host down.
/// </summary>
internal sealed class PluginManager
{
    private readonly List<LoadedPlugin> _plugins = [];
    private readonly Dictionary<string, int> _operations = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<LoadedPlugin> Plugins => _plugins;

    public IEnumerable<LoadedPlugin> Loaded => _plugins.Where(p => p.Instance is not null);

    /// <summary>Plugin roots: <c>plugins</c> next to the executable (shipped, portable and test copies), then the user's folder.</summary>
    public static PluginStore StoreFor(AppPaths paths) => new(Path.Combine(AppContext.BaseDirectory, "plugins"), paths.PluginsDirectory);

    /// <summary>Loads and initialises every plugin not turned off; failures are kept with their reason.</summary>
    public void LoadAll(PluginStore store, Func<LoadedPlugin, IPluginHost> hostFor)
    {
        store.Purge();
        foreach (var folder in store.FoldersToLoad())
        {
            _plugins.Add(Initialize(PluginLoader.Load(folder), hostFor));
        }
    }

    /// <summary>A loaded plugin made ready to use; a failure is kept with its reason.</summary>
    public static LoadedPlugin Initialize(LoadedPlugin loaded, Func<LoadedPlugin, IPluginHost> hostFor)
    {
        if (loaded is { Instance: { } plugin })
        {
            try
            {
                plugin.Initialize(hostFor(loaded));
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return loaded with { Instance = null, Error = $"Initialisation failed: {ex.Message}", ErrorDetail = ex.ToString() };
            }
        }

        return loaded;
    }

    public LoadedPlugin? Find(string id) => _plugins.Find(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));

    public void Add(LoadedPlugin plugin) => _plugins.Add(plugin);

    public void Remove(LoadedPlugin plugin) => _plugins.Remove(plugin);

    /// <summary>Forgets an earlier failure to load from this folder.</summary>
    public void RemoveFailed(string source) =>
        _plugins.RemoveAll(p => p.Instance is null && string.Equals(p.Source, source, StringComparison.OrdinalIgnoreCase));

    /// <summary>An operation of the plugin is under way: it may not be unloaded until the result is disposed.</summary>
    public IDisposable BeginOperation(LoadedPlugin plugin)
    {
        _operations[plugin.Id] = _operations.GetValueOrDefault(plugin.Id) + 1;
        return new Operation(this, plugin.Id);
    }

    public bool IsBusy(string id) => _operations.GetValueOrDefault(id) > 0;

    private sealed class Operation(PluginManager manager, string id) : IDisposable
    {
        private bool _ended;

        public void Dispose()
        {
            if (!_ended)
            {
                _ended = true;
                manager._operations[id]--;
            }
        }
    }

    /// <summary>F11 items of all plugins.</summary>
    public IReadOnlyList<(LoadedPlugin Plugin, PluginMenuItem Item)> MenuItems() =>
        Loaded.SelectMany(p => Guard(p, () => p.Instance!.MenuItems.ToList(), []).Select(i => (p, i))).ToList();

    /// <summary>Drive-menu items of all plugins.</summary>
    public IReadOnlyList<(LoadedPlugin Plugin, PluginMenuItem Item)> DriveMenuItems() =>
        Loaded.SelectMany(p => Guard(p, () => p.Instance!.DriveMenuItems.ToList(), []).Select(i => (p, i))).ToList();

    /// <summary>The plugin claiming the address's prefix ("s3:..." → the plugin with prefix "s3"), or null.</summary>
    public LoadedPlugin? ForAddress(string address)
    {
        var colon = address.IndexOf(':', StringComparison.Ordinal);
        if (Core.Panels.TypedLocation.IsServer(address))
        {
            return Loaded.FirstOrDefault(p => Guard(p, () => p.Instance!.HandlesAddress(address), false)); // \\server (#496)
        }

        if (colon < 1)
        {
            return null;
        }

        var prefix = address[..colon];
        return Loaded.FirstOrDefault(p => Guard(p, () => p.Instance!.Prefixes.ToList(), []).Any(x => string.Equals(x, prefix, StringComparison.OrdinalIgnoreCase)))
            ?? Loaded.FirstOrDefault(p => Guard(p, () => p.Instance!.HandlesAddress(address), false)); // a service URL (#382)
    }

    /// <summary>The address of the list a network share is in ("..": SDK 1.14), or null when no plugin has one.</summary>
    public string? ParentAddress(string folder) =>
        Core.Panels.PanelState.IsUncRoot(folder)
            ? Loaded.Select(p => Guard(p, () => p.Instance!.ParentAddress(folder), null)).FirstOrDefault(a => a is not null)
            : null;

    /// <summary>All registered prefixes (for the command-line hook).</summary>
    public IReadOnlyList<string> Prefixes() =>
        Loaded.SelectMany(p => Guard(p, () => p.Instance!.Prefixes.ToList(), [])).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>The name ends in an extension some plugin opens as a folder (issue #148).</summary>
    public bool OpensAsFolder(string fileName) =>
        Loaded.Any(p => Guard(p, () => PluginFiles.Claims(p.Instance!.FileExtensions, fileName), false));

    /// <summary>
    /// Who to ask about a file: those claiming its name; with <paramref name="anyFormat"/> then every other plugin that
    /// opens files, as the content decides there.
    /// </summary>
    public IReadOnlyList<LoadedPlugin> ForFile(string fileName, bool anyFormat)
    {
        var withFiles = Loaded.Select(p => (Plugin: p, Extensions: Guard(p, () => p.Instance!.FileExtensions.ToList(), []))).Where(p => p.Extensions.Count > 0).ToList();
        var claiming = withFiles.Where(p => PluginFiles.Claims(p.Extensions, fileName)).Select(p => p.Plugin).ToList();
        return anyFormat ? [.. claiming, .. withFiles.Select(p => p.Plugin).Except(claiming)] : claiming;
    }

    /// <summary>What each plugin catches in the console, as "command prefix": "cd s3" (issue #140).</summary>
    public IReadOnlyList<string> AddressCommands() =>
        Loaded.SelectMany(p => Guard(p, () => p.Instance!.AddressCommands.SelectMany(c => p.Instance!.Prefixes.Select(x => $"{c} {x}")).ToList(), []))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>Runs a synchronous plugin call; an exception counts as "nothing" (the plugin's menu just stays empty).</summary>
    public static T Guard<T>(LoadedPlugin plugin, Func<T> call, T fallback)
    {
        try
        {
            return call();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Trace.WriteLine($"Plugin {plugin.Id} failed: {ex}");
            return fallback;
        }
    }

    /// <summary>The message for a failed plugin call: the plugin's own text, or "Plugin X failed: ...".</summary>
    public static string Describe(LoadedPlugin plugin, Exception ex) =>
        ex is PluginException ? ex.Message
        : NeedsWpf(ex) ? $"{plugin.Name} draws its own view with WPF; this version of Habilis Terminal shows Avalonia views (rebuild the plugin on HabilisTerminal.Plugins.Sdk.Avalonia)."
        : $"{plugin.Name} failed: {ex.Message}";

    /// <summary>A plugin built on the WPF view SDK (issue #78) cannot load in the Avalonia app (issue #253).</summary>
    private static bool NeedsWpf(Exception ex) =>
        ex is FileNotFoundException or FileLoadException or TypeLoadException &&
        ex.Message.Contains("HabilisTerminal.Plugins.Sdk.Wpf", StringComparison.Ordinal);
}
