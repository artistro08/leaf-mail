// Draft Card: Spark's card for a Gmail draft under the messages of a thread.

using System.Globalization;
using Mail.App.Core;
using Windows.UI;
using Windows.UI.Text;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Automation;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;

namespace Mail.App.Views;

/// <summary>
/// Shows one Gmail draft of the open thread on a card under its messages, as in Spark: the "Draft" pill, the
/// recipients, then "Delete", "Edit" and "Send", with the draft's content under them.
/// </summary>
/// <remarks>
/// The reader runs the buttons: Edit opens the draft in the compose pane, Delete asks first, Send sends it as it is.
/// While the draft is open in the compose pane, Delete and Send are off and Edit stays on, as in Spark.
/// </remarks>
internal sealed partial class DraftCard : UserControl
{
    private readonly Button _deleteButton;
    private readonly Button _sendButton;

    /// <summary>
    /// Creates the card of a draft.
    /// </summary>
    /// <param name="draft">The draft from the <c>thread</c> reply.</param>
    /// <param name="showImages">True to load the remote images of the draft, as its thread does.</param>
    internal DraftCard(ThreadDraft draft, bool showImages)
    {
        Draft     = draft;
        string id = draft.Id.ToString(CultureInfo.InvariantCulture);

        var pill = new Border
        {
            Padding           = new Thickness(6, 2, 6, 2),
            VerticalAlignment = VerticalAlignment.Center,
            CornerRadius      = new CornerRadius(4),
            Background        = (Brush)Application.Current.Resources["SystemFillColorCriticalBackgroundBrush"],
            Child             = new TextBlock
            {
                Text       = "Draft",
                FontSize   = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = (Brush)Application.Current.Resources["SystemFillColorCriticalBrush"],
            },
        };

        var recipients = new TextBlock
        {
            Text              = draft.To.Count > 0 ? "to " + string.Join(", ", draft.To) : "No recipients",
            VerticalAlignment = VerticalAlignment.Center,
            Foreground        = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
            MaxLines          = 1,
            TextTrimming      = TextTrimming.CharacterEllipsis,
        };
        AutomationProperties.SetAutomationId(recipients, "DraftTo_" + id);

        // Buttons: Delete, Edit, a divider, then Send, as in Spark
        _deleteButton     = NewButton("Delete", "DraftDelete_" + id, () => DeleteRequested?.Invoke(this));
        Button edit       = NewButton("Edit", "DraftEdit_" + id, () => EditRequested?.Invoke(this));
        _sendButton       = NewButton("Send", "DraftSend_" + id, () => SendRequested?.Invoke(this));
        _sendButton.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
        var divider = new Border
        {
            Width      = 1,
            Margin     = new Thickness(4, 6, 4, 6),
            Background = (Brush)Application.Current.Resources["DividerStrokeColorDefaultBrush"],
        };

        var row = new Grid { ColumnSpacing = 12 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        buttons.Children.Add(_deleteButton);
        buttons.Children.Add(edit);
        buttons.Children.Add(divider);
        buttons.Children.Add(_sendButton);
        Grid.SetColumn(recipients, 1);
        Grid.SetColumn(buttons, 2);
        row.Children.Add(pill);
        row.Children.Add(recipients);
        row.Children.Add(buttons);

        // Card: the look of a message card. An Island, so UI Automation sees it.
        var card = new Island
        {
            Padding         = new Thickness(19, 12, 19, 12),
            Background      = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"],
            BorderBrush     = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
            BorderThickness = new Thickness(1),
            CornerRadius    = new CornerRadius(8),
        };
        var stack = new StackPanel();
        stack.Children.Add(row);
        stack.Children.Add(NewContent(draft, id, showImages));
        card.Children.Add(stack);
        AutomationProperties.SetAutomationId(card, "DraftCard_" + id);
        AutomationProperties.SetName(card, "Draft, " + recipients.Text);
        Content = card;
    }

    /// <summary>
    /// Gets the draft of the card.
    /// </summary>
    internal ThreadDraft Draft { get; set; }

    /// <summary>
    /// Occurs when the user clicks Edit.
    /// </summary>
    internal event Action<DraftCard>? EditRequested;

    /// <summary>
    /// Occurs when the user clicks Delete.
    /// </summary>
    internal event Action<DraftCard>? DeleteRequested;

    /// <summary>
    /// Occurs when the user clicks Send.
    /// </summary>
    internal event Action<DraftCard>? SendRequested;

    /// <summary>
    /// Turns Delete and Send off while the draft is open in the compose pane or while it is sending.
    /// </summary>
    /// <param name="busy">True while the draft is open in the compose pane or sending.</param>
    internal void SetBusy(bool busy)
    {
        _deleteButton.IsEnabled = !busy;
        _sendButton.IsEnabled   = !busy;
    }

    // Content: the body as a message body shows. A plain-text draft shows its new text in the app font; an HTML draft
    // renders on its own canvas and paper with the quoted history rolled up, as it will go out. A body that can't
    // render shows the snippet. A click on the content opens the draft, as Edit does.
    private Border NewContent(ThreadDraft draft, string id, bool showImages)
    {
        var paper = new Border
        {
            Margin       = new Thickness(0, 12, 0, 0),
            CornerRadius = new CornerRadius(4),
            Background   = new SolidColorBrush(Colors.Transparent),
        };
        AutomationProperties.SetAutomationId(paper, "DraftContent_" + id);
        if (draft.Text is { } text)
        {
            paper.Child = NewText(text, id);
        }
        else
        {
            paper.Padding = new Thickness(20, 16, 20, 16);
            var canvas    = new MailCanvas(draft.Account, draft.Id, showImages) { QuoteShown = false };
            canvas.ColorsChanged += () => paper.Background = new SolidColorBrush(canvas.Paper);
            canvas.Failed        += _ =>
            {
                paper.Padding    = new Thickness(0);
                paper.Background = new SolidColorBrush(Colors.Transparent);
                paper.Child      = NewText(draft.Snippet, id);
            };
            paper.Child = canvas;
        }

        // A tap opens the draft, but not one that selected text in the canvas.
        paper.AddHandler(TappedEvent, new TappedEventHandler((_, _) =>
        {
            if (paper.Child is not MailCanvas { HasSelection: true })
            {
                EditRequested?.Invoke(this);
            }
        }), true);
        return paper;
    }

    // The text of a plain-text draft, or the snippet of one that can't render.
    private static TextBlock NewText(string text, string id)
    {
        var block = new TextBlock
        {
            Text         = text.TrimEnd(),
            TextWrapping = TextWrapping.Wrap,
            Foreground   = (Brush)Application.Current.Resources["TextFillColorPrimaryBrush"],
        };
        AutomationProperties.SetAutomationId(block, "DraftText_" + id);
        return block;
    }

    private static Button NewButton(string text, string automationId, Action click)
    {
        var button = new Button { Content = text };
        AutomationProperties.SetAutomationId(button, automationId);
        button.Click += (_, _) => click();
        return button;
    }
}
