using Windows.UI.Xaml.Controls;

namespace Mail.App.Views;

/// <summary>
/// Shows the list of the shortcuts (<see cref="Shortcuts.Help"/>) in the ShortcutHelp dialog.
/// </summary>
public sealed partial class ShortcutHelp : UserControl
{
    /// <summary>
    /// Creates the list with every row of the shortcut table.
    /// </summary>
    public ShortcutHelp()
    {
        InitializeComponent();
        Rows.ItemsSource = Shortcuts.Help.Select(row => new ShortcutRow(row.Keys, row.Text)).ToList();
    }
}

/// <summary>
/// Describes one row of the shortcut list.
/// </summary>
/// <param name="keys">The keys, such as <c>g then i</c>.</param>
/// <param name="text">What the keys do.</param>
public sealed partial class ShortcutRow(string keys, string text)
{
    /// <summary>Gets the keys.</summary>
    public string Keys { get; } = keys;

    /// <summary>Gets what the keys do.</summary>
    public string Text { get; } = text;
}
