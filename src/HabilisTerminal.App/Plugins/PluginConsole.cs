using HabilisTerminal.Plugins;
using HabilisTerminal.Shell.Integration;

namespace HabilisTerminal.App.Plugins;

/// <summary>
/// The console of the tab in front, for plugins (SDK 1.11, issue #428). The window says when it may have changed: a
/// command finished there, or another tab came to the front.
/// </summary>
internal sealed class PluginConsole(Func<ShellHost?> current, Func<bool> integrated) : IPluginConsole
{
    public bool IsAvailable => current() is { Kind: ShellKind.Pwsh, State: not ShellState.Exited } && integrated();

    public bool IsIdle => IsAvailable && current()?.State == ShellState.Idle;

    public event EventHandler? Changed;

    public async Task<string> EvaluateAsync(string script, CancellationToken cancellationToken)
    {
        if (!IsAvailable || current() is not { } host)
        {
            throw new PluginException("The console in front is not PowerShell with Habilis Terminal's integration.");
        }

        try
        {
            return await host.EvaluateAsync(script, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            throw new PluginException(ex.Message, ex);
        }
        catch (ShellEvaluateException ex)
        {
            throw new PluginException(ex.Message, ex);
        }
    }

    /// <summary>Called by the window on the UI thread.</summary>
    public void RaiseChanged() => Changed?.Invoke(this, EventArgs.Empty);
}
