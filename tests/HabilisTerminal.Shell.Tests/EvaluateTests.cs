using HabilisTerminal.Shell.Integration;

namespace HabilisTerminal.Shell.Tests;

/// <summary>Issue #428: a plugin runs PowerShell in the console's session while it waits for a command.</summary>
public class EvaluateTests
{
    [WindowsFact]
    public async Task A_script_sees_the_session_and_leaves_the_line_and_errors_alone()
    {
        using var shell = new TestShell();
        await shell.WaitIdleAsync();
        shell.Host.Write("$answer = 42; 'READY' + '-SET'\r");
        await shell.WaitForTextAsync("READY-SET");
        await shell.WaitIdleAsync();
        shell.Host.Write("Write-Output ('typed' + '-kept')");
        await Task.Delay(300, TestContext.Current.CancellationToken);

        var value = await shell.Host.EvaluateAsync("[string] (Get-Variable -Scope Global -Name answer -ValueOnly)", TestContext.Current.CancellationToken);
        var errorsBefore = await shell.Host.EvaluateAsync("[string] $global:Error.Count", TestContext.Current.CancellationToken);
        var objects = await shell.Host.EvaluateAsync("1, 2", TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<ShellEvaluateException>(() => shell.Host.EvaluateAsync("Get-Item -LiteralPath 'Z:\\no\\such' -ErrorAction Stop", TestContext.Current.CancellationToken));
        var errors = await shell.Host.EvaluateAsync("[string] $global:Error.Count", TestContext.Current.CancellationToken);
        var started = await shell.Host.EvaluateAsync("[string] $global:__Habi.Start.Variables.Contains('answer')", TestContext.Current.CancellationToken);

        Assert.Equal("42", value);
        Assert.Equal(["1", "2"], objects.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        Assert.Equal(errorsBefore, errors);
        Assert.Equal("False", started);

        shell.Host.Write("\r");
        await shell.WaitForTextAsync("typed-kept");
    }

    [WindowsFact]
    public async Task A_busy_console_refuses_at_once()
    {
        using var shell = new TestShell();
        await shell.WaitIdleAsync();
        shell.Host.Write("Start-Sleep -Seconds 3\r");
        await TestShell.WaitUntilAsync(() => shell.Host.State == ShellState.Busy, "busy");

        await Assert.ThrowsAsync<InvalidOperationException>(() => shell.Host.EvaluateAsync("1", TestContext.Current.CancellationToken));
    }
}
