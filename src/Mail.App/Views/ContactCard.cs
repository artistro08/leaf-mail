// Contact Card: Spark's card for the sender of a message.

using System;
using Mail.App.Core;
using Windows.Foundation;
using Windows.UI.Text;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Automation;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Controls.Primitives;
using Windows.UI.Xaml.Media;

namespace Mail.App.Views;

/// <summary>
/// Shows the contact card of a sender in a Flyout under the sender name of a message.
/// </summary>
/// <remarks>
/// The card shows the avatar, the name and the address (a click copies it), the category pick, and the rows "Compose an
/// Email", "Search Emails from", "Mark as Priority", and for a new sender "Accept Sender" and "Block Sender". The main
/// window sets the hooks that run the rows. Each row action closes the card. The sender actions go through
/// <see cref="MailListView.RunSender(string, uint, string, string?)"/>, so they keep their undo toasts.
/// </remarks>
internal static class ContactCard
{
    // Category values of the core, in the order of the pick.
    private static readonly string[] Categories = ["personal", "notification", "newsletter"];

    /// <summary>
    /// Gets or sets the hook that opens a new message from an account to an address.
    /// </summary>
    public static Action<uint, string>? Compose { get; set; }

    /// <summary>
    /// Gets or sets the hook that runs a search.
    /// </summary>
    public static Action<string>? Search { get; set; }

    /// <summary>
    /// Gets or sets the hook that runs a sender action: the action, the account, the address and the category.
    /// </summary>
    public static Action<string, uint, string, string?>? RunSender { get; set; }

    /// <summary>
    /// Gets or sets the hook that shows a toast with no Undo.
    /// </summary>
    public static Action<string>? Toast { get; set; }

    /// <summary>
    /// Asks the core for the state of the sender, then shows the card under <paramref name="anchor"/>.
    /// </summary>
    /// <param name="anchor">The sender name of the message.</param>
    /// <param name="account">The account of the message.</param>
    /// <param name="name">The sender name, or empty.</param>
    /// <param name="address">The sender address.</param>
    /// <remarks>A UI entry point is async void. A failed call shows the card with the default state.</remarks>
    public static async void Show(FrameworkElement anchor, uint account, string name, string address)
    {
        SenderCard state;
        try
        {
            state = await CoreClient.CallAsync<SenderCard>(new SenderCardRequest(account, address)) ?? new SenderCard("personal", false, false);
        }
        catch (CoreException)
        {
            state = new SenderCard("personal", false, false);
        }

        // The message can go during the call (J, Right, Back): then the card does not show.
        if (anchor.XamlRoot is null || !anchor.IsLoaded)
        {
            return;
        }

        var flyout = new Flyout { Placement = FlyoutPlacementMode.Bottom };
        var style  = new Style(typeof(FlyoutPresenter));
        style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(0)));


        // A panel has no automation peer, so the presenter carries the AutomationId and name of the card.
        style.Setters.Add(new Setter(AutomationProperties.AutomationIdProperty, "ContactCard"));
        style.Setters.Add(new Setter(AutomationProperties.NameProperty, "Contact Card"));
        flyout.FlyoutPresenterStyle = style;
        flyout.Content              = Build(flyout, account, name, address, state);

        // The card closes when its message goes (navigation, a page step) or the window size changes. XamlRoot.Changed
        // also comes for visibility and scale, so only a new size closes it.
        XamlRoot root                          = anchor.XamlRoot;
        Size size                              = root.Size;
        RoutedEventHandler gone                = (_, _) => flyout.Hide();
        TypedEventHandler<XamlRoot, XamlRootChangedEventArgs> resized = (changed, _) =>
        {
            if (changed.Size != size)
            {
                flyout.Hide();
            }
        };
        anchor.Unloaded += gone;
        root.Changed    += resized;
        flyout.Closed   += (_, _) =>
        {
            anchor.Unloaded -= gone;
            root.Changed    -= resized;
        };
        flyout.ShowAt(anchor);
    }

    // The content of the card: the top block, a divider, then the rows.
    private static StackPanel Build(Flyout flyout, uint account, string name, string address, SenderCard state)
    {
        // 325 with the 1 px border of the presenter on each side, so the border does not clip the content.
        var card = new StackPanel { Width = 323 };

        var top = new Grid { Padding = new Thickness(20, 20, 20, 16), ColumnSpacing = 8, MinHeight = 110 };
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(50) });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        top.Children.Add(Avatar(account, name.Length > 0 ? name : address, address));

        var text = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Top };
        Grid.SetColumn(text, 1);
        if (name.Length > 0)
        {
            var nameText = new TextBlock
            {
                Text                   = name,
                FontSize               = 15,
                FontWeight             = FontWeights.SemiBold,
                MaxLines               = 3,
                TextWrapping           = TextWrapping.Wrap,
                TextTrimming           = TextTrimming.CharacterEllipsis,
                IsTextSelectionEnabled = true,
                SelectionFlyout        = null,
            };
            AutomationProperties.SetAutomationId(nameText, "ContactCardName");
            text.Children.Add(nameText);
        }

        text.Children.Add(AddressButton(flyout, address));
        text.Children.Add(CategoryPick(flyout, account, address, state.Category));
        top.Children.Add(text);
        card.Children.Add(top);

        card.Children.Add(new Border { Height = 1, Background = Brush("DividerStrokeColorDefaultBrush") });

        var rows = new StackPanel { Padding = new Thickness(10), Spacing = 4 };
        rows.Children.Add(Row("ContactCardCompose", "\uE70F", "Compose an Email", null, null, () =>
        {
            flyout.Hide();
            Compose?.Invoke(account, address);
        }));
        rows.Children.Add(Row("ContactCardSearch", "\uE721", "Search Emails from", address, null, () =>
        {
            flyout.Hide();
            Search?.Invoke("from: " + address);
        }));
        rows.Children.Add(PriorityRow(flyout, account, address, state.Vip));
        if (state.NewSender)
        {
            rows.Children.Add(Row("ContactCardAccept", "\uE8FB", "Accept Sender", null, "SystemFillColorSuccessBrush", () =>
            {
                flyout.Hide();
                RunSender?.Invoke("accept", account, address, null);
            }));
            rows.Children.Add(Row("ContactCardBlock", "\uF140", "Block Sender", null, "SystemFillColorCriticalBrush", () =>
            {
                flyout.Hide();
                RunSender?.Invoke("block", account, address, null);
            }));
        }

        card.Children.Add(rows);
        return card;
    }

    /// <summary>
    /// Makes the round avatar of a sender: the photo of the sender once it loads, else the initials on the avatar
    /// color. The contact card and the blocked senders of Settings use it.
    /// </summary>
    /// <param name="account">The account that looks the photo up.</param>
    /// <param name="sender">The name of the sender, for the initials.</param>
    /// <param name="address">The address of the sender.</param>
    /// <param name="size">The width and height in effective pixels.</param>
    /// <returns>The avatar.</returns>
    internal static Border Avatar(uint account, string sender, string address, double size = 50)
    {
        var initials = new TextBlock
        {
            Text                = SummaryItem.MakeInitials(sender),
            FontSize            = size * 0.36,
            FontWeight          = FontWeights.SemiBold,
            Foreground          = new SolidColorBrush(Windows.UI.Colors.White),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment   = VerticalAlignment.Center,
        };
        var circle = new Border
        {
            Width             = size,
            Height            = size,
            CornerRadius      = new CornerRadius(size / 2),
            VerticalAlignment = VerticalAlignment.Top,
            Background        = SummaryItem.AvatarBrushFor(address),
            Child             = initials,
        };
        void ShowPhoto(ImageSource? image)
        {
            if (image is not null)
            {
                circle.Background = Photos.Brush(image);
                initials.Text     = "";
            }
        }

        ShowPhoto(Photos.Get(account, address, ShowPhoto));
        return circle;
    }

    // The address in the accent color with the copy glyph. A click copies it, closes the card and says "Email copied".
    private static Button AddressButton(Flyout flyout, string address)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        content.Children.Add(new TextBlock { Text = address, FontSize = 14, Foreground = Brush("AccentTextFillColorPrimaryBrush"), TextTrimming = TextTrimming.CharacterEllipsis });
        content.Children.Add(new FontIcon { Glyph = "\uE8C8", FontSize = 16, Foreground = Brush("AccentTextFillColorPrimaryBrush") });
        var button = new Button
        {
            Content             = content,
            Padding             = new Thickness(0),
            MinHeight           = 0,
            Background          = new SolidColorBrush(Windows.UI.Colors.Transparent),
            BorderThickness     = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        AutomationProperties.SetAutomationId(button, "ContactCardAddress");
        AutomationProperties.SetName(button, address);
        button.Click += (_, _) =>
        {
            flyout.Hide();
            TextMenu.Copy(address);
            Toast?.Invoke("Email copied");
        };
        return button;
    }

    // "People", "Notifications", "Newsletters": a pick sets the category of the sender.
    private static ComboBox CategoryPick(Flyout flyout, uint account, string address, string category)
    {
        var pick = new ComboBox { Margin = new Thickness(0, 6, 0, 0), MinWidth = 160 };
        AutomationProperties.SetAutomationId(pick, "ContactCardCategory");
        pick.Items.Add("People");
        pick.Items.Add("Notifications");
        pick.Items.Add("Newsletters");
        pick.SelectedIndex     = Array.IndexOf(Categories, category);
        pick.SelectionChanged += (_, _) =>
        {
            if (pick.SelectedIndex < 0 || Categories[pick.SelectedIndex] == category)
            {
                return;
            }

            flyout.Hide();
            RunSender?.Invoke("set_category", account, address, Categories[pick.SelectedIndex]);
        };
        return pick;
    }

    // "Mark as Priority" with a switch that shows the VIP state.
    private static Grid PriorityRow(Flyout flyout, uint account, string address, bool vip)
    {
        var toggle = new ToggleSwitch { IsOn = vip, OnContent = "", OffContent = "", MinWidth = 0, HorizontalAlignment = HorizontalAlignment.Right };
        AutomationProperties.SetAutomationId(toggle, "ContactCardPriority");
        AutomationProperties.SetName(toggle, "Mark as Priority");
        toggle.Toggled += (_, _) =>
        {
            flyout.Hide();
            RunSender?.Invoke(toggle.IsOn ? "set_vip" : "clear_vip", account, address, null);
        };
        var row = new Grid { MinHeight = 32, Padding = new Thickness(4, 0, 0, 0), ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.Children.Add(new FontIcon { Glyph = "\uE735", FontSize = 16, Foreground = Brush("TextFillColorSecondaryBrush") });
        var label = new TextBlock { Text = "Mark as Priority", FontSize = 14, Foreground = Brush("TextFillColorSecondaryBrush"), VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(label, 1);
        Grid.SetColumn(toggle, 2);
        row.Children.Add(label);
        row.Children.Add(toggle);
        return row;
    }

    // A row: a 24 epx glyph column and the text, with an optional second line. Hover shows the subtle fill.
    private static Button Row(string id, string glyph, string text, string? second, string? color, Action click)
    {
        Brush foreground = Brush(color ?? "TextFillColorSecondaryBrush");
        var grid         = new Grid { ColumnSpacing = 8 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.Children.Add(new FontIcon { Glyph = glyph, FontSize = 16, Foreground = foreground, VerticalAlignment = VerticalAlignment.Center });
        var lines = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        lines.Children.Add(new TextBlock { Text = text, FontSize = 14, Foreground = foreground });
        if (second is not null)
        {
            lines.Children.Add(new TextBlock { Text = second, FontSize = 12, Foreground = Brush("TextFillColorTertiaryBrush"), TextTrimming = TextTrimming.CharacterEllipsis });
        }

        Grid.SetColumn(lines, 1);
        grid.Children.Add(lines);
        var button = new Button
        {
            Content                    = grid,
            MinHeight                  = second is null ? 32 : 45,
            Padding                    = new Thickness(4, 0, 4, 0),
            CornerRadius               = new CornerRadius(4),
            HorizontalAlignment        = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Background                 = new SolidColorBrush(Windows.UI.Colors.Transparent),
            BorderThickness            = new Thickness(0),
        };
        button.Resources["ButtonBackgroundPointerOver"] = Brush("SubtleFillColorSecondaryBrush");
        button.Resources["ButtonBackgroundPressed"]     = Brush("SubtleFillColorTertiaryBrush");
        AutomationProperties.SetAutomationId(button, id);
        AutomationProperties.SetName(button, text);
        button.Click += (_, _) => click();
        return button;
    }

    private static Brush Brush(string key) =>
        Application.Current.Resources.TryGetValue(key, out object value) && value is Brush brush ? brush : new SolidColorBrush(Windows.UI.Colors.Gray);
}
