using System.Text.Json;
using Avalonia.Input;
using HabilisTerminal.App.Theming;
using HabilisTerminal.App.Widgets;
using HabilisTerminal.Shell.Integration;

namespace HabilisTerminal.App;

/// <summary>Alt+F8, as in Far (issue #433): the console's command history.</summary>
public partial class MainWindow
{
    /// <summary>How many different commands the list shows.</summary>
    private const int CommandHistoryLimit = 1000;

    /// <summary>PSReadLine's history, the saved file included: latest first, each command once.</summary>
    private static readonly string CommandHistoryScript = $$"""
        $items = [Microsoft.PowerShell.PSConsoleReadLine]::GetHistoryItems()
        $seen = [System.Collections.Generic.HashSet[string]]::new()
        $list = for ($i = $items.Count - 1; $i -ge 0 -and $seen.Count -lt {{CommandHistoryLimit}}; $i--) {
            $line = $items[$i].CommandLine
            if ($line.Trim() -and $seen.Add($line)) { $line }
        }
        ConvertTo-Json -InputObject @($list) -Compress
        """;

    private async Task ShowCommandHistoryAsync()
    {
        var panel = _active;
        if (_tab?.Host is not { Kind: ShellKind.Pwsh } host || !_settings.ShellIntegration)
        {
            panel.Message = "Command history: the console is not PowerShell with the integration.";
            return;
        }

        List<string> commands;
        try
        {
            var json = await host.EvaluateAsync(CommandHistoryScript, CancellationToken.None);
            commands = JsonSerializer.Deserialize<List<string>>(json) ?? [];
        }
        catch (Exception ex) when (ex is InvalidOperationException or ShellEvaluateException or JsonException)
        {
            panel.Message = "Command history: " + ex.Message;
            return;
        }

        if (commands.Count == 0)
        {
            panel.Message = "Command history: no commands yet.";
            return;
        }

        var items = commands.Select(command => new QuickPickItem
        {
            Label = OneLine(command),
            Icon = Codicon.History,
            Tag = command,
        }).ToList();

        var result = await QuickPick.ShowAsync(panel, items, new QuickPickOptions
        {
            Title = "Command history · Enter runs · F4 puts it in the command line",
            Placeholder = "Filter commands",
            CommandKeys = [Key.F4],
        });
        panel.Focus();
        if (result?.Item?.Tag is not string chosen)
        {
            return;
        }

        if (result.Command == Key.F4)
        {
            host.Insert(chosen);
        }
        else
        {
            host.Run(chosen);
        }
    }

    /// <summary>A multi-line command on one row: its line breaks as return arrows.</summary>
    private static string OneLine(string command) =>
        System.Text.RegularExpressions.Regex.Replace(command.Trim(), @"\s*\r?\n\s*", " ↵ ");
}
