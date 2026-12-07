using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;

namespace HabilisTerminal.App.Tests;

/// <summary>
/// One thread for every test that makes Avalonia controls. Avalonia binds its UI thread to the first thread that
/// touches it; a control made on another one silently misses resource lookups, so tests run in parallel by xUnit
/// failed depending on which class went first (DialogDragTests and ResourceReferenceTests, #453).
/// </summary>
internal static class AvaloniaThread
{
    private static readonly BlockingCollection<Action> Work = [];

    static AvaloniaThread()
    {
        var thread = new Thread(() =>
        {
            foreach (var action in Work.GetConsumingEnumerable())
            {
                action();
            }
        })
        {
            IsBackground = true,
            Name = "Avalonia tests",
        };
        thread.Start();
    }

    /// <summary>Runs <paramref name="test"/> on the shared thread; its exception comes back to the caller.</summary>
    public static void Run(Action test)
    {
        ExceptionDispatchInfo? failure = null;
        using var done = new ManualResetEventSlim();
        Work.Add(() =>
        {
            try
            {
                test();
            }
            catch (Exception ex)
            {
                failure = ExceptionDispatchInfo.Capture(ex);
            }
            finally
            {
                done.Set();
            }
        });
        done.Wait();
        failure?.Throw();
    }
}
