using Mail.App.Windowing;
using Windows.System;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Automation;
using Windows.UI.Xaml.Controls;

namespace Mail.App.Views;

/// <summary>
/// Shows a draft in its own top-level window, after Pop out in the dock of the main window. The window has the title
/// bar of the app without ☰, Back and search, and a new <see cref="ComposePane"/> that takes the state of the docked
/// one.
/// </summary>
/// <remarks>
/// <para>
/// XAML Islands cannot move one element between two windows, so the state moves, not the control. The root has the
/// AutomationId <c>ComposeWindow</c>. In test runs its item status names a part of the state that the import lost.
/// </para>
/// <para>
/// Closing the window is Close of the pane: a changed draft asks first. Esc does the same, and Ctrl+Enter sends. The
/// main window does not get the keys of this window, so its shortcuts stay off here.
/// </para>
/// </remarks>
internal sealed class ComposeWindow
{
    private readonly XamlWindow _window = new(XamlWindowKind.Main);
    private readonly TitleBar _titleBar = new();
    private readonly Island _root = new();
    private bool _closed;

    /// <summary>
    /// Creates the window with the draft, and shows it in front.
    /// </summary>
    /// <param name="state">The state of the docked pane.</param>
    /// <param name="owner">The root of the main window. The window takes its requested theme, so it follows the
    /// theme of Windows as the main window does.</param>
    /// <param name="undone">True when Undo of a send opens the message again. See <see cref="ComposePane.Import"/>.</param>
    public ComposeWindow(ComposeState state, FrameworkElement owner, bool undone = false)
    {
        _root.RequestedTheme = owner.RequestedTheme;
        AutomationProperties.SetAutomationId(_root, "ComposeWindow");
        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        Grid.SetRow(Pane, 1);
        _root.Children.Add(_titleBar);
        _root.Children.Add(Pane);

        _titleBar.IsPaneToggleButtonVisible = false;
        _titleBar.Attach(_window);

        Pane.MakePopOut();
        Pane.Import(state, undone);
        if (TestHooks.DataDir is not null && !undone && LostParts(state, Pane.Export()) is { Length: > 0 } lost)
        {
            AutomationProperties.SetItemStatus(_root, "State lost: " + lost);
        }

        ShowTitle();
        Pane.HeadingChanged += ShowTitle;
        Pane.Closed         += Close;

        _window.Content     = _root;
        _window.Closing    += OnClosing;
        _window.Closed     += (_, _) => Closed?.Invoke();
        _window.KeyPressed += OnKeyPressed;
        _window.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"));
        _window.SetDarkFrame(owner.ActualTheme == ElementTheme.Dark);
        _root.ActualThemeChanged += (_, _) => _window.SetDarkFrame(_root.ActualTheme == ElementTheme.Dark);
        _window.Resize((int)(760 * _window.Scale), (int)(720 * _window.Scale));
        _window.Activate();
        _root.Loaded += (_, _) => Pane.FocusField();
    }

    /// <summary>
    /// Occurs after the window closed.
    /// </summary>
    public event Action? Closed;

    /// <summary>
    /// Gets the pane of the window.
    /// </summary>
    public ComposePane Pane { get; } = new();

    /// <summary>
    /// Brings the window to the front.
    /// </summary>
    public void Activate() => _window.Activate();

    // The pane closed: after a send, Discard, or Close. The window closes after the handler that closed the pane, as
    // the window must not go while XAML runs one of its events.
    private void Close()
    {
        _closed = true;
        _       = DispatcherQueue.GetForCurrentThread().TryEnqueue(_window.Close);
    }

    // The Close button of the window is Close of the pane.
    // A UI entry point is async void. See MainWindow.LoadSettings.
    private async void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_closed)
        {
            return;
        }

        e.Cancel = true;
        _        = await Pane.CloseAsync();
    }

    // The parts of the state that the new pane does not give back, by name, or an empty string. The record compares its
    // lists by reference, so the lists are compared by their items.
    private static string LostParts(ComposeState state, ComposeState export) => string.Join(", ", new (string Name, bool Same)[]
    {
        ("Kind", export.Kind == state.Kind),
        ("Account", export.Account == state.Account),
        ("SourceId", export.SourceId == state.SourceId),
        ("To", export.To == state.To),
        ("Cc", export.Cc == state.Cc),
        ("Bcc", export.Bcc == state.Bcc),
        ("CcBccShown", export.CcBccShown == state.CcBccShown),
        ("Subject", export.Subject == state.Subject),
        ("Body", export.Body == state.Body),
        ("Quote", export.Quote == state.Quote),
        ("QuoteShown", export.QuoteShown == state.QuoteShown),
        ("Attachments", export.Attachments.SequenceEqual(state.Attachments)),
        ("Prefill", export.Prefill == state.Prefill),
        ("Signature", export.Signature == state.Signature),
        ("DraftId", export.DraftId == state.DraftId),
        ("Caret", export.Caret == state.Caret),
        ("Saved", export.Saved == state.Saved),
        ("DraftAccount", export.DraftAccount == state.DraftAccount),
        ("InReplyTo", export.InReplyTo == state.InReplyTo),
        ("References", (export.References ?? []).SequenceEqual(state.References ?? [])),
        ("Html", export.Html == state.Html),
        ("SignatureText", export.SignatureText == state.SignatureText),
        ("SignatureStart", export.SignatureStart == state.SignatureStart),
        ("SignatureEnd", export.SignatureEnd == state.SignatureEnd),
        ("SignatureSource", export.SignatureSource == state.SignatureSource),
        ("SignatureHtml", export.SignatureHtml == state.SignatureHtml),
        ("SignatureEdited", export.SignatureEdited == state.SignatureEdited),
        ("SignatureShown", export.SignatureShown == state.SignatureShown),
        ("Defaults", export.Defaults == state.Defaults),
    }.Where(part => !part.Same).Select(part => part.Name));

    private void ShowTitle()
    {
        _titleBar.Title = Pane.Heading;
        _window.Title   = Pane.Heading;
    }

    // Esc closes and Ctrl+Enter sends, also from a text box. An open dialog, menu or list keeps its own keys.
    private void OnKeyPressed(object? sender, KeyPressedEventArgs e)
    {
        if (_window.XamlRoot is not { } root || MainWindow.HasOpenPopup(root))
        {
            return;
        }

        bool control = NativeMethods.GetKeyState(0x11) < 0;
        bool shift   = NativeMethods.GetKeyState(0x10) < 0;
        if (e.Key == VirtualKey.Escape && !control && !shift)
        {
            e.Handled = true;
            _         = Pane.CloseAsync();
        }
        else if (e.Key == VirtualKey.Enter && control)
        {
            e.Handled = true;
            Pane.Send();
        }
    }
}
