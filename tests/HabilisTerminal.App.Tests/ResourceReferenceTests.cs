using Avalonia.Controls;
using Avalonia.Media;

namespace HabilisTerminal.App.Tests;

/// <summary>Issue #440: a hover brush came back on every element ever hovered when the theme changed.</summary>
public class ResourceReferenceTests
{
    private static readonly IBrush Dark = new SolidColorBrush(Colors.DimGray);
    private static readonly IBrush Light = new SolidColorBrush(Colors.LightGray);

    [Fact]
    public void A_plain_value_ends_the_reference() => AvaloniaThread.Run(() =>
    {
        var border = new Border();
        border.Resources["Hover"] = Dark;

        border.SetResourceReference(Border.BackgroundProperty, "Hover");
        Assert.Same(Dark, border.Background);
        border.Background = Brushes.Transparent;

        border.Resources["Hover"] = Light;
        Assert.Same(Brushes.Transparent, border.Background);
    });

    [Fact]
    public void A_live_reference_follows_the_theme() => AvaloniaThread.Run(() =>
    {
        var border = new Border();
        border.Resources["Hover"] = Dark;

        border.SetResourceReference(Border.BackgroundProperty, "Hover");
        border.Resources["Hover"] = Light;
        Assert.Same(Light, border.Background);
    });

    [Fact]
    public void Hovering_again_follows_the_theme_once_more() => AvaloniaThread.Run(() =>
    {
        var border = new Border();
        border.Resources["Hover"] = Dark;
        border.Resources["Other"] = Dark;

        border.SetResourceReference(Border.BackgroundProperty, "Hover");
        border.Background = Brushes.Transparent;
        border.SetResourceReference(Border.BackgroundProperty, "Other");
        border.Background = Brushes.Transparent;
        border.SetResourceReference(Border.BackgroundProperty, "Hover");

        border.Resources["Hover"] = Light;
        Assert.Same(Light, border.Background);
        border.Resources["Other"] = Light;
        Assert.Same(Light, border.Background);
    });
}
