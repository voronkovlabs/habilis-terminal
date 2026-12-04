using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;

namespace HabilisTerminal.App;

/// <summary>WPF's <c>SetResourceReference</c> on Avalonia: the property follows a resource, so theme changes show live.</summary>
public static class ResourceReferences
{
    /// <summary>The live resource binding of each element and property, so a new one replaces the old.</summary>
    private static readonly ConditionalWeakTable<StyledElement, Dictionary<AvaloniaProperty, IDisposable>> Bindings = [];

    /// <remarks>
    /// <para>
    /// The Habi.* keys live in the application's resources (PanelPalette), which an element in a popup does not always
    /// reach through its tree: the application's own resources are watched instead.
    /// </para>
    /// <para>
    /// As in WPF, setting a plain value later ends the reference (issue #440). On Avalonia the binding outlives such a
    /// value: hover handlers set the hover brush on enter and Transparent on exit, and the next theme change painted
    /// every element ever hovered. The binding now stops applying once the property holds something it did not put
    /// there, and a new reference on the same property disposes the old one.
    /// </para>
    /// </remarks>
    public static void SetResourceReference(this StyledElement element, AvaloniaProperty property, object key)
    {
        ArgumentNullException.ThrowIfNull(element);
        ArgumentNullException.ThrowIfNull(property);
        var source = Application.Current is { } application ? application.GetResourceObservable(key) : element.GetResourceObservable(key);
        var bindings = Bindings.GetOrCreateValue(element);
        if (bindings.Remove(property, out var previous))
        {
            previous.Dispose();
        }

        bindings[property] = element.Bind(property, new WhileUnchanged(source, element, property), BindingPriority.LocalValue);
    }

    /// <summary>The same for a resource that may sit outside the element's tree (a popup's child before it opens).</summary>
    public static T WithResource<T>(this T element, AvaloniaProperty property, object key)
        where T : Control
    {
        element.SetResourceReference(property, key);
        return element;
    }

    /// <summary>The resource's values, until the property holds a value this binding did not give it.</summary>
    private sealed class WhileUnchanged(IObservable<object?> source, StyledElement element, AvaloniaProperty property) : IObservable<object?>
    {
        public IDisposable Subscribe(IObserver<object?> observer) => source.Subscribe(new Filter(observer, element, property));

        private sealed class Filter(IObserver<object?> target, StyledElement element, AvaloniaProperty property) : IObserver<object?>
        {
            private bool _given;
            private object? _last;
            private bool _ended;

            public void OnNext(object? value)
            {
                if (_ended)
                {
                    return;
                }

                if (_given && !Equals(element.GetValue(property), _last))
                {
                    _ended = true;
                    return;
                }

                _given = true;
                _last = value;
                target.OnNext(value);
            }

            public void OnError(Exception error) => target.OnError(error);

            public void OnCompleted() => target.OnCompleted();
        }
    }
}
