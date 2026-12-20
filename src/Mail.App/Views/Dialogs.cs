using Windows.UI.Xaml;
using Windows.UI.Xaml.Automation;
using Windows.UI.Xaml.Controls;

namespace Mail.App.Views;

/// <summary>
/// Creates the confirm dialogs of the app.
/// </summary>
/// <remarks>
/// In a XAML Island a dialog needs the XAML root of its window. A dialog from code also gets the old square style
/// unless its style is set, and it does not follow the theme of the page. This class sets all three.
/// </remarks>
internal static class Dialogs
{
    /// <summary>
    /// Creates a Fluent dialog with a primary button and a Close button. The Close button is the default.
    /// </summary>
    /// <param name="owner">An element on the page. The dialog takes its XAML root and its theme.</param>
    /// <param name="automationId">The AutomationId of the dialog.</param>
    /// <param name="title">The title.</param>
    /// <param name="text">The text below the title.</param>
    /// <param name="primary">The text of the button that confirms.</param>
    /// <param name="close">The text of the button that cancels.</param>
    /// <returns>The dialog. Show it with <see cref="ContentDialog.ShowAsync()"/>.</returns>
    public static ContentDialog Confirm(FrameworkElement owner, string automationId, string title, string text, string primary, string close)
    {
        var dialog = new ContentDialog
        {
            XamlRoot          = owner.XamlRoot,
            RequestedTheme    = owner.ActualTheme,
            Style             = (Style)Application.Current.Resources["DefaultContentDialogStyle"],
            Title             = title,
            Content           = text,
            PrimaryButtonText = primary,
            CloseButtonText   = close,
            DefaultButton     = ContentDialogButton.Close,
        };
        AutomationProperties.SetAutomationId(dialog, automationId);
        return dialog;
    }

    /// <summary>
    /// Creates a Fluent dialog that only shows content, with a Close button.
    /// </summary>
    /// <param name="owner">An element on the page. The dialog takes its XAML root and its theme.</param>
    /// <param name="automationId">The AutomationId of the dialog.</param>
    /// <param name="title">The title.</param>
    /// <param name="content">The content.</param>
    /// <returns>The dialog. Show it with <see cref="ContentDialog.ShowAsync()"/>.</returns>
    public static ContentDialog Show(FrameworkElement owner, string automationId, string title, UIElement content)
    {
        ContentDialog dialog = Confirm(owner, automationId, title, "", "", "Close");
        dialog.Content       = content;
        return dialog;
    }
}
