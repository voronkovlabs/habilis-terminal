using HabilisTerminal.Plugins;

namespace Habilis.PowerShell;

/// <summary>
/// The PowerShell console of the tab in front as a panel (issue #428): its variables, functions, aliases, modules and
/// environment, updated after every command.
/// </summary>
public sealed class PowerShellContextPlugin : Plugin
{
    internal const string Prefix = "psctx";

    public override IEnumerable<PluginMenuItem> MenuItems =>
    [
        new("PowerShell context", _ => Open(ContextCategory.Variables)) { DefaultHotkey = 'P' },
    ];

    public override IEnumerable<PluginMenuItem> DriveMenuItems => MenuItems;

    public override IEnumerable<string> Prefixes => [Prefix];

    public override IEnumerable<string> AddressCommands => ["cd"];

    public override Task<IPanelProvider?> OpenAddressAsync(string address, CancellationToken cancellationToken) =>
        Open(ContextLocation.CategoryOf(address));

    private Task<IPanelProvider?> Open(ContextCategory? category)
    {
        if (Host.Console is not { } console)
        {
            throw new PluginException("This Habilis Terminal is too old for the PowerShell Context plugin: it needs SDK 1.11.");
        }

        return Task.FromResult<IPanelProvider?>(new ContextPanel(Host, console, category));
    }
}
