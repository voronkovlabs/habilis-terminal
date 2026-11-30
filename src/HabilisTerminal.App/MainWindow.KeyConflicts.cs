using System.Text.Json;
using HabilisTerminal.Core.Commands;
using HabilisTerminal.Shell.Integration;

namespace HabilisTerminal.App;

/// <summary>
/// "Key conflicts with PowerShell" (issue #431): the console's real bindings, the profile's included, against the
/// app's keys, in the viewer.
/// </summary>
public partial class MainWindow
{
    /// <summary>
    /// The console's bound keys as JSON. The integration's own handlers stand for the functions they fall back to, so
    /// a key the integration shares shows what PowerShell does with it.
    /// </summary>
    private const string BoundKeysScript = """
        $habi = @{}
        foreach ($value in $global:__Habi.PanelKeys.Values) { $habi['HabilisTerminal' + $value[0]] = $value[1] }
        $habi['HabilisTerminalEnter'] = $global:__Habi.EnterFunction
        $habi['HabilisTerminalEscape'] = $global:__Habi.EscapeFunction
        $bindings = foreach ($binding in Get-PSReadLineKeyHandler -Bound) {
            $function = $binding.Function
            if ($habi.ContainsKey($function)) { $function = $habi[$function] }
            if ($function -and $function -notlike 'HabilisTerminal*') {
                [pscustomobject]@{ key = [string] $binding.Key; function = [string] $function }
            }
        }
        ConvertTo-Json -InputObject @($bindings) -Compress
        """;

    private async Task ShowKeyConflictsAsync()
    {
        if (_tab?.Host is not { Kind: ShellKind.Pwsh } host || !_settings.ShellIntegration)
        {
            _active.Message = "Key conflicts: the console is not PowerShell with the integration.";
            return;
        }

        string json;
        try
        {
            json = await host.EvaluateAsync(BoundKeysScript, CancellationToken.None);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ShellEvaluateException)
        {
            _active.Message = "Key conflicts: " + ex.Message;
            return;
        }

        var bindings = new List<ShellKeyBinding>();
        try
        {
            using var document = JsonDocument.Parse(json);
            foreach (var item in document.RootElement.EnumerateArray())
            {
                if (item.TryGetProperty("key", out var key) && item.TryGetProperty("function", out var function) && key.GetString() is { } k && function.GetString() is { } f)
                {
                    bindings.Add(new ShellKeyBinding(k, f));
                }
            }
        }
        catch (JsonException ex)
        {
            _active.Message = "Key conflicts: the console's answer was not understood: " + ex.Message;
            return;
        }

        await ViewTextAsync("Key conflicts with PowerShell", KeyConflicts.Report(CommandCatalog.All, bindings, SharedWithShell));
    }
}
