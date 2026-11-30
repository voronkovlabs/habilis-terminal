using System.Text.RegularExpressions;
using HabilisTerminal.Shell.ConPty;

namespace HabilisTerminal.Shell.Tests;

/// <summary>
/// Issue #431: keys that are PSReadLine's and the panel's too act in the line when it has text and come back to the
/// panel when it is empty.
/// </summary>
public class SharedKeyTests
{
    private const int Shift = 0x0010;

    [WindowsFact]
    public async Task Shared_keys_come_back_on_an_empty_line_with_their_modifiers()
    {
        using var shell = new TestShell();
        var returned = new System.Collections.Concurrent.ConcurrentQueue<string>();
        shell.Host.PanelKeyReturned += returned.Enqueue;
        await shell.WaitIdleAsync();
        shell.Host.PanelMode = true;

        (int Key, char Char, int State, string Name)[] keys =
        [
            (0x70, '\0', 0, "F1"), (0x71, '\0', 0, "F2"), (0x72, '\0', 0, "F3"), (0x72, '\0', Shift, "Shift+F3"),
            (0x73, '\0', 0, "F4"), (0x77, '\0', 0, "F8"), (0x77, '\0', Shift, "Shift+F8"),
            (0x41, '\x01', Win32InputSequence.LeftCtrl, "Ctrl+A"), (0x43, '\x03', Win32InputSequence.LeftCtrl, "Ctrl+C"),
            (0x4C, '\x0c', Win32InputSequence.LeftCtrl, "Ctrl+L"), (0x25, '\0', Win32InputSequence.LeftCtrl, "Ctrl+Left"),
            (0x27, '\0', Win32InputSequence.LeftCtrl, "Ctrl+Right"), (0x21, '\0', Win32InputSequence.LeftCtrl, "Ctrl+PgUp"),
            (0x22, '\0', Win32InputSequence.LeftCtrl, "Ctrl+PgDn"),
        ];

        foreach (var (key, ch, state, name) in keys)
        {
            shell.Host.SendKey(key, ch, state);
            await TestShell.WaitUntilAsync(() => !returned.IsEmpty, $"{name} returned");
            Assert.True(returned.TryDequeue(out var back));
            Assert.Equal(name, back);
        }
    }

    [WindowsFact]
    public async Task With_text_F8_searches_the_history_and_nothing_comes_back()
    {
        using var shell = new TestShell();
        var returned = new System.Collections.Concurrent.ConcurrentQueue<string>();
        shell.Host.PanelKeyReturned += returned.Enqueue;
        await shell.WaitIdleAsync();
        shell.Host.Write("'HIST' + '-ONE'\r");
        await shell.WaitForTextAsync("HIST-ONE");
        await shell.WaitIdleAsync();
        shell.Host.PanelMode = true;

        shell.Host.Write("'HIST");
        await Task.Delay(300, TestContext.Current.CancellationToken);
        shell.Host.SendKey(0x77); // F8: the history entry that starts with the typed text
        await Task.Delay(300, TestContext.Current.CancellationToken);
        shell.Host.SendKey(0x0D, '\r');

        await TestShell.WaitUntilAsync(() => Regex.Count(shell.Text, "HIST-ONE") >= 2, "the found command ran");
        Assert.Empty(returned);
    }
}
