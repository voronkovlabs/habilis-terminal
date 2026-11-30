namespace HabilisTerminal.Plugins;

/// <summary>
/// The console of the tab in front (SDK 1.11): a plugin can follow it and run PowerShell in its session, to show what
/// the user's commands left behind (variables, functions, modules). The console is the user's: run only what reads
/// its state, or changes it on the user's request, and keep it fast.
/// </summary>
public interface IPluginConsole
{
    /// <summary>
    /// The console in front is PowerShell with Habilis Terminal's integration, so <see cref="EvaluateAsync"/> can work
    /// there. False for zsh or bash, or while no console is running.
    /// </summary>
    bool IsAvailable { get; }

    /// <summary>
    /// The console waits for a command: <see cref="EvaluateAsync"/> runs now. While a command runs it is busy, and
    /// <see cref="EvaluateAsync"/> fails at once instead of waiting.
    /// </summary>
    bool IsIdle { get; }

    /// <summary>
    /// The console's state may have changed: a command finished, or another console tab came to the front. Raised on
    /// the UI thread. Evaluating does not raise it.
    /// </summary>
    event EventHandler? Changed;

    /// <summary>
    /// Runs a PowerShell script in the console's session, in a child scope of the global one, while the console waits
    /// for a command; the typed line, the history and <c>$Error</c> stay as they were, and nothing is printed. Returns
    /// the script's output as text (objects through <c>Out-String</c>; return a string, e.g. from
    /// <c>ConvertTo-Json</c>, to control it). Throws <see cref="PluginException"/> when the console is busy, not
    /// PowerShell, or the script failed (its error message). Keep scripts quick: the console does not take keys meanwhile.
    /// </summary>
    Task<string> EvaluateAsync(string script, CancellationToken cancellationToken);
}
