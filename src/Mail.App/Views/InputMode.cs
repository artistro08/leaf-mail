using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;

namespace Mail.App.Views;

/// <summary>
/// Holds the kind of the last input, Tab navigation or not, for all windows of the app. A focus ring shows only after
/// Tab, Shift + Tab or F6, as in Spark.
/// </summary>
/// <remarks>
/// The message loop of <see cref="Windowing.XamlWindow"/> sets the keyboard for Tab and F6, and clears it for every
/// other key that is not a lone modifier and for each mouse, pen or touch press in any window of the app, popups
/// included. Each focus move that the app makes goes through <see cref="Focus"/>, and the window turns any other
/// keyboard focus into pointer focus while the keyboard is clear. Then J, an arrow or a click does not show a ring.
/// </remarks>
internal static class InputMode
{
    /// <summary>
    /// Gets or sets a value indicating whether the last input was Tab, Shift + Tab or F6 (true), or another key or a
    /// pointer press (false).
    /// </summary>
    public static bool Keyboard { get; set; }

    /// <summary>
    /// Moves the focus to a control with the state of the last input: Keyboard after a key, else Pointer.
    /// </summary>
    /// <param name="control">The control.</param>
    /// <returns>True when the control got the focus.</returns>
    public static bool Focus(Control control) => control.Focus(Keyboard ? FocusState.Keyboard : FocusState.Pointer);

    /// <summary>
    /// Gives true when an element is the ancestor itself or sits inside it in the visual tree, such as the focused
    /// element inside a pane.
    /// </summary>
    /// <param name="element">The element, such as the focused element.</param>
    /// <param name="ancestor">The ancestor, or null, which gives false.</param>
    /// <returns>True when the element is in the ancestor.</returns>
    public static bool IsInside(DependencyObject element, DependencyObject? ancestor)
    {
        for (DependencyObject? parent = element; ancestor is not null && parent is not null; parent = VisualTreeHelper.GetParent(parent))
        {
            if (parent == ancestor)
            {
                return true;
            }
        }

        return false;
    }
}
