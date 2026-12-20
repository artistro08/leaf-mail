using System.Globalization;
using Windows.UI.ViewManagement.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Automation;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Controls.Primitives;
using Windows.UI.Xaml.Media;

namespace Mail.App.Views;

/// <summary>
/// The reaction flyout of a message: six emoji, the user's most used first, filled from the starter set,
/// then "More emoji", which opens the Windows emoji panel over a hidden text box.
/// </summary>
/// <remarks>
/// The counts live in <c>app.json</c> (<c>reaction_counts</c>): the core counts each sent reaction, and the app keeps a
/// copy from the settings and counts along. UI thread only.
/// </remarks>
internal static class ReactionPicker
{
    private static readonly string[] Starter = ["\U0001F44D", "❤️", "\U0001F602", "\U0001F62E", "\U0001F622", "\U0001F389"];
    private static readonly Dictionary<string, uint> Counts = [];

    /// <summary>
    /// Takes the stored counts from the settings.
    /// </summary>
    /// <param name="counts">The counts by emoji, or null for none.</param>
    internal static void Load(IReadOnlyDictionary<string, uint>? counts)
    {
        Counts.Clear();
        foreach ((string emoji, uint count) in counts ?? new Dictionary<string, uint>())
        {
            Counts[emoji] = count;
        }
    }

    /// <summary>
    /// Counts one more sent reaction, as the core did.
    /// </summary>
    /// <param name="emoji">The emoji.</param>
    internal static void Count(string emoji) => Counts[emoji] = Counts.GetValueOrDefault(emoji) + 1;

    // The six emoji of the flyout: the most used first, then the starter set.
    private static List<string> Picks() =>
        [.. Counts.OrderByDescending(pair => pair.Value).ThenBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => pair.Key)
            .Concat(Starter).Distinct().Take(6)];

    /// <summary>
    /// Shows the flyout at a button.
    /// </summary>
    /// <param name="target">The reaction button.</param>
    /// <param name="picked">Gets the picked emoji.</param>
    internal static void Show(FrameworkElement target, Action<string> picked)
    {
        var flyout = new Flyout();
        // An Island holds the panel, so UI Automation sees the flyout (a StackPanel has no automation element).
        var panel  = new StackPanel { Spacing = 4 };
        var box    = new Island { Children = { panel } };
        AutomationProperties.SetAutomationId(box, "ReactionFlyout");
        var row    = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
        List<string> picks = Picks();
        for (int i = 0; i < picks.Count; i++)
        {
            string emoji = picks[i];
            var pick     = new Button
            {
                Content         = new TextBlock { Text = emoji, FontSize = 20 },
                Padding         = new Thickness(6, 2, 6, 2),
                Background      = new SolidColorBrush(Windows.UI.Colors.Transparent),
                BorderThickness = new Thickness(0),
            };
            AutomationProperties.SetAutomationId(pick, "ReactionPick_" + i.ToString(CultureInfo.InvariantCulture));
            AutomationProperties.SetName(pick, emoji);
            pick.Click += (_, _) =>
            {
                flyout.Hide();
                picked(emoji);
            };
            row.Children.Add(pick);
        }

        // The emoji panel types into this box; the first emoji it gets is the reaction.
        var input = new TextBox { Width = 1, Height = 1, Opacity = 0, MinWidth = 0, MinHeight = 0, Padding = new Thickness(0), BorderThickness = new Thickness(0), IsTabStop = false };
        AutomationProperties.SetAutomationId(input, "ReactionInput");
        input.TextChanged += (_, _) =>
        {
            if (input.Text.Trim() is not { Length: > 0 } text)
            {
                return;
            }

            // Only an emoji is a reaction: typed letters, digits or spaces are dropped, as the core would refuse them.
            string emoji = StringInfo.GetNextTextElement(text, 0);
            input.Text   = "";
            if (!IsEmoji(emoji))
            {
                return;
            }

            flyout.Hide();
            picked(emoji);
        };

        var more = new HyperlinkButton { Content = "More emoji", Padding = new Thickness(6, 2, 6, 2) };
        AutomationProperties.SetAutomationId(more, "ReactionMore");
        more.Click += (_, _) =>
        {
            input.IsTabStop = true;
            OpenEmojiPanel(input);
        };

        panel.Children.Add(row);
        panel.Children.Add(more);
        panel.Children.Add(input);
        flyout.Content = box;
        flyout.ShowAt(target, new FlyoutShowOptions { Placement = FlyoutPlacementMode.Top });
    }

    // True for an emoji: no ASCII at all (the core's rule is no ASCII letters or digits), and not plain punctuation or
    // a letter of another script. ponytail: by Unicode category, not a full emoji table.
    private static bool IsEmoji(string element) =>
        !element.Any(char.IsAscii)
        && (char.IsSurrogate(element[0]) || CharUnicodeInfo.GetUnicodeCategory(element[0]) == UnicodeCategory.OtherSymbol);

    // CoreInputView first; in a XAML Island it has no view and throws or refuses, so Win+. goes to the focused box.
    private static void OpenEmojiPanel(TextBox input)
    {
        _ = input.Focus(FocusState.Programmatic);
#if EnableTestHooks
        // A test types the emoji itself: no system panel in a test run.
        if (TestHooks.DataDir is not null)
        {
            return;
        }
#endif

        try
        {
            if (CoreInputView.GetForCurrentView().TryShow(CoreInputViewKind.Emoji))
            {
                return;
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException or UnauthorizedAccessException)
        {
            AppLog.Error(ex, handled: true);
        }

        const byte Win    = 0x5B;
        const byte Period = 0xBE;
        NativeMethods.keybd_event(Win, 0, 0, 0);
        NativeMethods.keybd_event(Period, 0, 0, 0);
        NativeMethods.keybd_event(Period, 0, NativeMethods.KEYEVENTF_KEYUP, 0);
        NativeMethods.keybd_event(Win, 0, NativeMethods.KEYEVENTF_KEYUP, 0);
    }
}
