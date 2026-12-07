using Avalonia.Controls;
using HabilisTerminal.App.Widgets;

namespace HabilisTerminal.App.Tests;

/// <summary>Issue #451: a press inside a dropdown of a plugin form started moving the dialog, so the list never opened.</summary>
public class DialogDragTests
{
    [Fact]
    public void The_frame_and_its_labels_move_the_dialog() => AvaloniaThread.Run(() =>
    {
        var label = new TextBlock { Text = "Tier" };
        var frame = new Border { Child = new StackPanel { Children = { label } } };

        Assert.True(DialogWindow<bool>.StartsDrag(frame, frame));
        Assert.True(DialogWindow<bool>.StartsDrag(label, frame));
    });

    [Fact]
    public void A_press_inside_a_control_is_left_to_the_control() => AvaloniaThread.Run(() =>
    {
        var part = new Border();
        var text = new TextBlock { Text = "Standard" };
        var control = new Border { Focusable = true, Child = new StackPanel { Children = { part, text } } };
        var frame = new Border { Child = new StackPanel { Children = { control } } };

        Assert.False(DialogWindow<bool>.StartsDrag(part, frame));
        Assert.False(DialogWindow<bool>.StartsDrag(text, frame));
        Assert.False(DialogWindow<bool>.StartsDrag(control, frame));
        Assert.False(DialogWindow<bool>.StartsDrag(new StackPanel(), frame));
    });
}
