using Windows.System;
using Windows.UI.Input;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;

namespace Mail.App.Views;

/// <summary>
/// Makes every scroller of Leaf Mail scroll sideways only on sideways input.
/// </summary>
/// <remarks>
/// <para>
/// A ScrollViewer that can scroll sideways but not up and down turns a normal wheel turn into a sideways scroll. The
/// system ScrollViewer passes the wheel to DirectManipulation, which does this, and no property turns it off:
/// <c>HorizontalScrollMode</c> <c>Disabled</c> also stops the tilt wheel, Shift with the wheel and a sideways swipe,
/// and the WinUI 3 ScrollView setting <c>IgnoredInputKinds</c> is not in WinUI 2.
/// </para>
/// <para>
/// So the implicit ScrollViewer style in App.xaml sets <see cref="VerticalWheelOnlyProperty"/> on every scroller, also
/// the scrollers in control templates (ListView, TextBox) and the scrollers made in code. A normal wheel turn over a
/// scroller that can only scroll sideways, its padding and its scroll bar included, scrolls the nearest scroller around
/// it that scrolls up and down instead. The tilt wheel, a sideways swipe and Shift with the wheel still scroll sideways.
/// ScrollViewer is sealed in UWP, so the handler goes on the root of its template: every wheel turn over the scroller
/// passes that root before the scroller itself sees it.
/// </para>
/// <para>
/// Sideways input (the tilt wheel, a sideways swipe, Shift with the wheel) never scrolls up or down: a
/// scroller that can't scroll sideways hands it to the nearest scroller around it that can, or drops it.
/// </para>
/// <para>
/// <see cref="PageOuter"/> gives the page keys of a mail (HTML or plain text) to the reader around it, with one step
/// for both kinds of mail.
/// </para>
/// </remarks>
public static class HorizontalScroll
{
    // The vertical step for one wheel notch (120), as three lines of 16 px.
    private const double PixelsPerDelta = 48.0 / 120.0;

    /// <summary>
    /// Identifies the attached property that keeps a normal wheel turn from scrolling a scroller sideways.
    /// </summary>
    public static readonly DependencyProperty VerticalWheelOnlyProperty = DependencyProperty.RegisterAttached(
        "VerticalWheelOnly", typeof(bool), typeof(HorizontalScroll), new PropertyMetadata(false, OnVerticalWheelOnlyChanged));

    /// <summary>
    /// Gets whether a normal wheel turn is kept from scrolling the scroller sideways.
    /// </summary>
    /// <param name="scroller">The scroller.</param>
    /// <returns>True when the wheel turn goes to the scroller around it instead.</returns>
    public static bool GetVerticalWheelOnly(ScrollViewer scroller)
    {
        ArgumentNullException.ThrowIfNull(scroller);
        return (bool)scroller.GetValue(VerticalWheelOnlyProperty);
    }

    /// <summary>
    /// Sets whether a normal wheel turn is kept from scrolling the scroller sideways. Only true has an effect: the hook
    /// stays for the life of the scroller.
    /// </summary>
    /// <param name="scroller">The scroller.</param>
    /// <param name="value">True to send the wheel turn to the scroller around it.</param>
    public static void SetVerticalWheelOnly(ScrollViewer scroller, bool value)
    {
        ArgumentNullException.ThrowIfNull(scroller);
        scroller.SetValue(VerticalWheelOnlyProperty, value);
    }

    private static void OnVerticalWheelOnlyChanged(DependencyObject element, DependencyPropertyChangedEventArgs e)
    {
        if (element is ScrollViewer scroller && e.NewValue is true)
        {
            Attach(scroller);
        }
    }

    private static void Attach(ScrollViewer scroller)
    {
        // A scroller gets its template when it loads, and a collapsed one gets none: the Gatekeeper strip before the
        // first new sender, or the attachments of a message that opens later. The first layout after it shows
        // (SizeChanged) has the template. The template does not change, so one hook is enough.
        void TryHook()
        {
            if (VisualTreeHelper.GetChildrenCount(scroller) == 0)
            {
                return;
            }

            scroller.Loaded      -= OnLoaded;
            scroller.SizeChanged -= OnSizeChanged;
            if (VisualTreeHelper.GetChild(scroller, 0) is UIElement root)
            {
                root.PointerWheelChanged += (_, args) => OnWheel(scroller, args);
            }
        }

        void OnLoaded(object sender, RoutedEventArgs e) => TryHook();
        void OnSizeChanged(object sender, SizeChangedEventArgs e) => TryHook();

        scroller.Loaded      += OnLoaded;
        scroller.SizeChanged += OnSizeChanged;
    }

    // Only a scroller that can scroll sideways and not up and down turns the wheel sideways. Any other scroller, such as
    // a strip that fits or the list, takes the turn as usual.
    private static void OnWheel(ScrollViewer scroller, PointerRoutedEventArgs e)
    {
        PointerPointProperties point = e.GetCurrentPoint(null).Properties;
        bool shift    = e.KeyModifiers.HasFlag(VirtualKeyModifiers.Shift);
        bool sideways = scroller.ScrollableWidth > 0 && scroller.HorizontalScrollMode != ScrollMode.Disabled;
        bool upDown   = scroller.ScrollableHeight > 0 && scroller.VerticalScrollMode != ScrollMode.Disabled;
        if (IsSideways(point, shift) && !e.KeyModifiers.HasFlag(VirtualKeyModifiers.Control))
        {
            // Sideways input: this scroller takes it, or the nearest one around it that scrolls sideways, never up/down.
            if (sideways)
            {
                return;
            }

            e.Handled = true;
            if (OuterSideways(scroller) is { } across)
            {
                // A tilt to the right is positive; Shift with the wheel turned down goes right.
                int delta     = point.IsHorizontalMouseWheel ? point.MouseWheelDelta : -point.MouseWheelDelta;
                double target = Math.Clamp(across.HorizontalOffset + (delta * PixelsPerDelta), 0, across.ScrollableWidth);
                _             = across.ChangeView(target, null, null, disableAnimation: true);
            }

            return;
        }

        if (!sideways || upDown || e.KeyModifiers.HasFlag(VirtualKeyModifiers.Control))
        {
            return;
        }

        e.Handled = true;
        if (Outer(scroller) is { } outer)
        {
            ScrollUpDown(outer, point.MouseWheelDelta);
        }
    }

    // True for sideways input: the tilt wheel or a sideways swipe, or Shift with a normal wheel.
    private static bool IsSideways(PointerPointProperties point, bool shift) => point.IsHorizontalMouseWheel || shift;

    /// <summary>
    /// Scrolls a scroller up or down by a wheel turn, with the step of every Leaf Mail scroller.
    /// </summary>
    /// <param name="viewer">The scroller.</param>
    /// <param name="delta">The wheel delta: 120 per notch, positive up.</param>
    internal static void ScrollUpDown(ScrollViewer viewer, int delta)
    {
        // No animation, so fast turns add up from the real offset and lose no distance.
        double target = Math.Clamp(viewer.VerticalOffset - (delta * PixelsPerDelta), 0, viewer.ScrollableHeight);
        _             = viewer.ChangeView(null, target, null, disableAnimation: true);
    }

    /// <summary>
    /// Scrolls <paramref name="viewer"/> up or down for a normal wheel turn that landed outside it, such as on a page
    /// title. Sideways input is dropped. Marks the event handled.
    /// </summary>
    /// <param name="viewer">The scroller, or null when it has no template yet.</param>
    /// <param name="e">The wheel event.</param>
    internal static void ForwardWheel(ScrollViewer? viewer, PointerRoutedEventArgs e)
    {
        // Ctrl+wheel is zoom, which OnWheel leaves alone too.
        if (e.KeyModifiers.HasFlag(VirtualKeyModifiers.Control))
        {
            return;
        }

        PointerPointProperties point = e.GetCurrentPoint(null).Properties;
        e.Handled = true;
        if (viewer is not null && !IsSideways(point, e.KeyModifiers.HasFlag(VirtualKeyModifiers.Shift)))
        {
            ScrollUpDown(viewer, point.MouseWheelDelta);
        }
    }

    /// <summary>
    /// Pages the first scroller above the element that has something to scroll up and down, such as the reader around a
    /// mail. PageDown and Space go down 90 % of the view, PageUp and Shift+Space go up, Home and End go to the ends.
    /// </summary>
    /// <param name="element">The focused element, such as the scroller of a mail.</param>
    /// <param name="key">The key that the user pressed.</param>
    /// <returns>True when the key was a page key and a scroller took it.</returns>
    internal static bool PageOuter(DependencyObject element, VirtualKey key)
    {
        if (Outer(element) is not { } outer)
        {
            return false;
        }

        bool shift    = NativeMethods.GetKeyState(0x10) < 0;
        double page   = outer.ViewportHeight * 0.9;
        double? where = key switch
        {
            VirtualKey.PageDown          => outer.VerticalOffset + page,
            VirtualKey.Space when !shift => outer.VerticalOffset + page,
            VirtualKey.PageUp            => outer.VerticalOffset - page,
            VirtualKey.Space             => outer.VerticalOffset - page,
            VirtualKey.Home              => 0,
            VirtualKey.End               => outer.ScrollableHeight,
            _                            => null,
        };
        if (where is not double offset)
        {
            return false;
        }

        // No animation, so a held key adds up from the real offset.
        _ = outer.ChangeView(null, Math.Clamp(offset, 0, outer.ScrollableHeight), null, disableAnimation: true);
        return true;
    }

    // The first scroller above the element that has something to scroll sideways.
    private static ScrollViewer? OuterSideways(DependencyObject element)
    {
        for (DependencyObject? at = VisualTreeHelper.GetParent(element); at is not null; at = VisualTreeHelper.GetParent(at))
        {
            if (at is ScrollViewer { HorizontalScrollMode: not ScrollMode.Disabled, ScrollableWidth: > 0 } scroller)
            {
                return scroller;
            }
        }

        return null;
    }

    // The first scroller above the element that has something to scroll up and down. A scroller in between that fits
    // its content, such as the scroller of a short text box, does not take the turn.
    private static ScrollViewer? Outer(DependencyObject element)
    {
        for (DependencyObject? at = VisualTreeHelper.GetParent(element); at is not null; at = VisualTreeHelper.GetParent(at))
        {
            if (at is ScrollViewer { VerticalScrollMode: not ScrollMode.Disabled, ScrollableHeight: > 0 } scroller)
            {
                return scroller;
            }
        }

        return null;
    }
}
