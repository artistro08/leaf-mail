using Windows.System;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Automation;
using Windows.UI.Xaml.Automation.Peers;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Controls.Primitives;
using Windows.UI.Xaml.Input;

namespace Mail.App.Views;

/// <summary>
/// Shows the command bar (Ctrl+K) in a native <see cref="Flyout"/>, as a copy of Leaf Calendar's command menu: a search
/// row over the commands in sections (Conversation, Go to, General), with a footer that tells what Enter does.
/// </summary>
/// <remarks>
/// <para>
/// The filter is Leaf Calendar's word score: each typed word scores 3 when the title starts with it, 2 when a word of
/// the title does, 1 when the title contains it or a word of an alias starts with it. A word that scores 0 drops the
/// row. Inside a section the rows go by score, then by how often they ran (<see cref="Rank"/>), then in their order. A
/// row that ranks last (<see cref="CommandItem.RanksLast"/>) comes after the others.
/// When nothing matches, one row searches the mail for the typed text.
/// </para>
/// <para>
/// A picker, such as Snooze or Move to, shows in the same bar with a mode chip. Backspace in the empty box goes back to
/// the commands. On close, the focus goes back to where it was before the bar opened, then the command runs.
/// </para>
/// </remarks>
public sealed partial class CommandBar : UserControl
{
    /// <summary>
    /// The tallest the results get: a header and eight rows with room to spare, as in Leaf Calendar.
    /// </summary>
    internal const double ResultsMaxHeight = 416;

    /// <summary>
    /// The height of the full bar: the search row, the divider, the results at their tallest and the footer.
    /// </summary>
    internal const double FullHeight = 56 + 1 + ResultsMaxHeight + 40;

    // The padding of the list above the first row and below the last
    private const double ListPadding = 8;

    private const string CommandPlaceholder = "Type a command";
    private const string NoMatch            = "No commands match.";

    private static readonly (string Id, string Title)[] SectionOrder =
    [
        (CommandSections.Conversation, "Conversation"),
        (CommandSections.GoTo, "Go to"),
        (CommandSections.General, "General"),
    ];

    private readonly Flyout _flyout;
    // Each container pins the row it shows until it is recycled, like Leaf Calendar's ItemPins: WinUI holds the row
    // through a reference .NET does not count, so in the Native AOT build a row freed while a container still points
    // at it ends the process when WinUI next looks at it.
    private readonly Dictionary<SelectorItem, CommandItem> _pins = new(ReferenceEqualityComparer.Instance);
    private IReadOnlyList<CommandItem> _all = [];
    private List<CommandItem> _rows = [];
    private CommandPicker? _picker;
    private FrameworkElement? _anchor;
    private double _limit = ResultsMaxHeight;
    private bool _enterDown;
    private Control? _returnFocus;
    private FocusState _returnState;
    private Action? _pending;

    /// <summary>
    /// Creates the bar, closed.
    /// </summary>
    public CommandBar()
    {
        InitializeComponent();

        // The input keeps the focus, also after a click on a row.
        Items.GotFocus += (_, _) => Input.Focus(FocusState.Programmatic);

        // The presenter fits the 640 wide bar and its border, and never scrolls sideways. No open or close animation:
        // the bar is a keyboard flow, so it is simply there.
        var style = new Style(typeof(FlyoutPresenter));
        style.Setters.Add(new Setter(PaddingProperty, new Thickness(0)));
        style.Setters.Add(new Setter(CornerRadiusProperty, new CornerRadius(8)));
        style.Setters.Add(new Setter(MaxWidthProperty, double.PositiveInfinity));
        style.Setters.Add(new Setter(ScrollViewer.HorizontalScrollModeProperty, ScrollMode.Disabled));
        style.Setters.Add(new Setter(ScrollViewer.HorizontalScrollBarVisibilityProperty, ScrollBarVisibility.Disabled));

        _flyout = new Flyout
        {
            Content                       = this,
            FlyoutPresenterStyle          = style,
            ShouldConstrainToRootBounds   = true,
            AreOpenCloseAnimationsEnabled = false,
        };
        _flyout.Opened += (_, _) =>
        {
            _ = Input.Focus(FocusState.Programmatic);
            OpenChanged?.Invoke(true);
        };
        _flyout.Closed += OnClosed;
    }

    /// <summary>
    /// Occurs when the bar opens (true) or closes (false). The window dims behind it while it is open.
    /// </summary>
    internal event Action<bool>? OpenChanged;

    /// <summary>
    /// Gets whether the bar shows.
    /// </summary>
    internal bool IsOpen => _flyout.IsOpen;

    /// <summary>
    /// Gets or sets the function that gives the commands that apply now, in their order for equal scores.
    /// </summary>
    internal Func<IReadOnlyList<CommandItem>> Commands { get; set; } = () => [];

    /// <summary>
    /// Gets or sets the function that gives how often a command ran, by its ID. A higher count comes first.
    /// </summary>
    internal Func<string, int> Rank { get; set; } = _ => 0;

    /// <summary>
    /// Gets or sets the action of the "Search mail for" row, which gets the typed text.
    /// </summary>
    internal Action<string> SearchMail { get; set; } = _ => { };

    /// <summary>
    /// Builds the key caps of a shortcut: each key on its own cap, and the words between keys as text. x:Bind helper.
    /// </summary>
    /// <param name="keys">The keys, such as <c>g then i</c>, or an empty string.</param>
    /// <returns>The caps in a row, named by the keys, or null for no keys.</returns>
    public static UIElement? Caps(string keys)
    {
        if (keys.Length == 0)
        {
            return null;
        }

        // The island carries the whole shortcut as its UI Automation name, as Leaf Calendar's legend does.
        var row  = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        var cell = new Island { VerticalAlignment = VerticalAlignment.Center, Children = { row } };
        AutomationProperties.SetName(cell, keys);
        foreach ((string text, bool isKey) in Shortcuts.Parts(keys))
        {
            if (!isKey)
            {
                row.Children.Add(new TextBlock { Text = text, Style = (Style)Application.Current.Resources["KeyWordTextStyle"] });
                continue;
            }

            // Enter and Backspace are drawn as glyphs, like Leaf Calendar's legend; single letters are uppercase.
            string? glyph = text switch { "Enter" => "\uE751", "Backspace" => "\uE750", _ => null };
            UIElement label = glyph is null
                ? new TextBlock { Text = text.Length == 1 ? text.ToUpperInvariant() : text, Style = (Style)Application.Current.Resources["KeyCapTextStyle"] }
                : new FontIcon { Glyph = glyph, FontSize = 12 };
            if (glyph is not null)
            {
                AutomationProperties.SetName(label, text);
            }

            row.Children.Add(new Border { Style = (Style)Application.Current.Resources["KeyCapStyle"], Child = label });
        }

        return cell;
    }

    /// <summary>
    /// Shows the commands with an empty box, the first row selected, and puts the focus in the box.
    /// </summary>
    /// <param name="anchor">The element that the bar shows under, centered: the 640 x 1 anchor of the window.</param>
    internal void Show(FrameworkElement anchor)
    {
        _picker = null;
        _all    = Commands();
        Open(anchor);
    }

    /// <summary>
    /// Shows a picker in the bar: the mode chip names it, the box asks for its text, and its items are the rows. In an
    /// open bar the picker takes the place of the commands.
    /// </summary>
    /// <param name="anchor">The element that the bar shows under, centered.</param>
    /// <param name="picker">The picker.</param>
    internal void ShowPicker(FrameworkElement anchor, CommandPicker picker)
    {
        _picker = picker;
        _all    = picker.Items;
        Open(anchor);
    }

    /// <summary>
    /// Reads the commands again while the bar shows them, such as when the Undo row comes or goes. The selected row
    /// stays selected while it is listed.
    /// </summary>
    internal void Refresh()
    {
        if (!IsOpen || _picker is not null)
        {
            return;
        }

        _all = Commands();
        Filter(keep: true);
    }

    /// <summary>
    /// Caps the results at a height, at most <see cref="ResultsMaxHeight"/>, so the bar never runs past a short window.
    /// </summary>
    /// <param name="height">The height in DIPs.</param>
    internal void LimitResultsHeight(double height)
    {
        _limit = Math.Min(ResultsMaxHeight, height);
        FitResults();
    }

    private void Open(FrameworkElement anchor)
    {
        _enterDown = false;
        _anchor    = anchor;

        // A picker that a command opens takes the place of the commands. The focus still goes back to where it was.
        if (!IsOpen)
        {
            _returnFocus = anchor.XamlRoot is { } root ? FocusManager.GetFocusedElement(root) as Control : null;
            _returnState = _returnFocus?.FocusState ?? FocusState.Unfocused;
        }

        ModeChip.Visibility    = _picker is null ? Visibility.Collapsed : Visibility.Visible;
        SearchGlyph.Visibility = _picker is null ? Visibility.Visible : Visibility.Collapsed;
        ModeGlyph.Glyph        = _picker?.Glyph ?? "";
        ModeText.Text          = _picker?.Name ?? "";
        Input.PlaceholderText  = _picker?.Placeholder ?? CommandPlaceholder;
        AutomationProperties.SetHelpText(Input, Input.PlaceholderText);

        // A new list selects its first row: the selection of the old list does not carry over.
        _rows = [];
        if (Input.Text.Length > 0)
        {
            Input.Text = "";
        }
        else
        {
            Filter(keep: false);
        }

        if (IsOpen)
        {
            _ = Input.Focus(FocusState.Programmatic);
            return;
        }

        // The bottom center of the anchor as the point: with the anchor alone, the flyout keeps a small gap under it.
        _flyout.ShowAt(anchor, new FlyoutShowOptions
        {
            Position  = new Windows.Foundation.Point(anchor.ActualWidth / 2, anchor.ActualHeight),
            Placement = FlyoutPlacementMode.Bottom,
            ShowMode  = FlyoutShowMode.Standard,
        });
    }

    // The dim goes at once, the focus goes back with the state it had, then the command runs after the close, so a
    // picker can open the bar again.
    private void OnClosed(object? sender, object e)
    {
        // A close that lands after the bar opened again belongs to the old bar, and must not touch the new one.
        if (IsOpen)
        {
            return;
        }

        OpenChanged?.Invoke(false);
        Control? back = _returnFocus;
        Action? run   = _pending;
        _returnFocus  = null;
        _pending      = null;
        // A key that closes the bar (Esc, Enter) gives back the state the control had. A click gives Pointer, so it leaves
        // no ring. It runs after the Flyout put the focus back with the old state itself.
        FocusState state = _returnState == FocusState.Unfocused ? FocusState.Programmatic : InputMode.Keyboard ? _returnState : FocusState.Pointer;
        _ = DispatcherQueue.GetForCurrentThread().TryEnqueue(() =>
        {
            if (!IsOpen && back?.XamlRoot is not null)
            {
                _ = back.Focus(state);
            }

            run?.Invoke();
        });
    }

    // =========================================================================
    // ROWS
    // =========================================================================

    private void OnInputTextChanged(object sender, TextChangedEventArgs e) => Filter(keep: false);

    // The rows for the typed words: the picker's rows with its typed item first, or the commands in their sections.
    // New text selects the best row, the first. Rows that change under the same text keep the selected row while it
    // is listed.
    private void Filter(bool keep)
    {
        string text     = string.Join(' ', Input.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        string[] words  = [.. text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(word => word.ToLowerInvariant())];
        string? note    = null;
        List<CommandItem> rows = [];
        if (_picker is { } picker)
        {
            rows.AddRange(Match(_all, words, _ => 0));
            if (words.Length > 0 && picker.Typed?.Invoke(text) is { } typed)
            {
                if (typed.Item is not null)
                {
                    rows.Insert(0, typed.Item);
                }

                note = typed.Note;
            }
        }
        else
        {
            List<CommandItem> matched = Match(_all, words, Rank);
            foreach ((string id, string title) in SectionOrder)
            {
                List<CommandItem> section = [.. matched.Where(item => item.Section == id)];
                if (section.Count > 0)
                {
                    rows.Add(CommandItem.Header(id, title));
                    rows.AddRange(section);
                }
            }
        }

        // Nothing matched what is typed. An empty box matched nothing yet, so the empty state stays hidden, except in a
        // picker with no rows at all.
        bool nothing = rows.Count == 0 && (words.Length > 0 || _picker is not null);
        if (nothing && _picker is null)
        {
            rows.Add(new CommandItem("SearchMail", $"Search mail for “{text}”", [], () => SearchMail(text))
            {
                Glyph = "\uE721",
                Kind  = "Search",
                Verb  = "Search",
            });
        }

        string? kept = keep && Items.SelectedItem is CommandItem selected && _rows.Contains(selected) ? selected.AutomationId : null;
        int index    = kept is null ? -1 : rows.FindIndex(row => row.AutomationId == kept);

        _rows = rows;
        Items.ItemsSource   = _rows;
        Items.SelectedIndex = index >= 0 ? index : _rows.FindIndex(row => !row.IsHeader);

        Message.Text          = nothing ? note ?? _picker?.Empty ?? NoMatch : "";
        EmptyPanel.Visibility = nothing ? Visibility.Visible : Visibility.Collapsed;
        FitResults();
        if (index < 0)
        {
            _ = ResultsScroll.ChangeView(null, 0, null, disableAnimation: true);
        }

        ShowFooter();
    }

    // Leaf Calendar's word score (see the remarks of the class), by score, then by rank, then in order.
    private static List<CommandItem> Match(IReadOnlyList<CommandItem> items, string[] words, Func<string, int> rank)
    {
        var scored = new List<(CommandItem Item, int Score, int Rank, int Order)>();
        for (int i = 0; i < items.Count; i++)
        {
            string title         = items[i].Title.ToLowerInvariant();
            string[] titleWords  = title.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            string[] aliasWords  = [.. items[i].Aliases.SelectMany(alias => alias.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries))];
            int[] scores         = [.. words.Select(word =>
                title.StartsWith(word, StringComparison.Ordinal) ? 3
                : titleWords.Any(part => part.StartsWith(word, StringComparison.Ordinal)) ? 2
                : title.Contains(word, StringComparison.Ordinal) || aliasWords.Any(part => part.StartsWith(word, StringComparison.Ordinal)) ? 1
                : 0)];
            if (!scores.Contains(0))
            {
                scored.Add((items[i], scores.Sum(), rank(items[i].Id), i));
            }
        }

        return [.. scored.OrderBy(s => s.Item.RanksLast).ThenByDescending(s => s.Score).ThenByDescending(s => s.Rank).ThenBy(s => s.Order).Select(s => s.Item)];
    }

    // A row is 44 high, a header 28 at the top and 40 under another section.
    private static double RowHeight(CommandItem row, int index) => !row.IsHeader ? 44 : index == 0 ? 28 : 40;

    // The list ends on a whole row: a list taller than its cap is cut after the last row that fits, never through one.
    // With no rows the scroller collapses, so no empty padding sits over the footer.
    private void FitResults()
    {
        ResultsScroll.Visibility = _rows.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        double height = ListPadding;
        for (int i = 0; i < _rows.Count; i++)
        {
            double next = height + RowHeight(_rows[i], i);
            if (next + ListPadding > _limit)
            {
                ResultsScroll.MaxHeight = height;
                return;
            }

            height = next;
        }

        ResultsScroll.MaxHeight = _limit;
    }

    // Sets the height per kind, keeps headers out of clicks and focus, and names each container for UI Automation.
    // Containers are reused, so all of it is set every time.
    private void OnContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.Item is not CommandItem row || args.ItemContainer is not { } container)
        {
            return;
        }

        double height                 = RowHeight(row, args.ItemIndex);
        container.MinHeight           = height;
        container.Height              = height;
        container.IsHitTestVisible    = !row.IsHeader;
        container.IsTabStop           = !row.IsHeader;
        AutomationProperties.SetAutomationId(container, row.AutomationId);
        AutomationProperties.SetName(container, row.Title);
        AutomationProperties.SetHelpText(container, row.Detail);
        if (args.InRecycleQueue)
        {
            _ = _pins.Remove(container);
        }
        else
        {
            _pins[container] = row;
        }
    }

    // =========================================================================
    // KEYS AND CLICKS
    // =========================================================================

    // The input keeps the focus. Up and Down move the selection. Enter runs it when the key goes up, after the
    // character of the key: else the Enter character goes to the control that gets the focus back, such as a draft.
    // Backspace in the empty box of a picker goes back to the commands. The Flyout closes on Esc.
    private void OnInputKeyDown(object sender, KeyRoutedEventArgs e)
    {
        switch (e.Key)
        {
            case VirtualKey.Down or VirtualKey.Up:
                Move(e.Key == VirtualKey.Down ? 1 : -1);
                break;

            // A held key repeats. Only a new press counts, so an Enter held from before the bar opened runs nothing.
            case VirtualKey.Enter:
                _enterDown |= !e.KeyStatus.WasKeyDown;
                break;
            case VirtualKey.Back when _picker is not null && Input.Text.Length == 0 && _anchor is not null:
                Show(_anchor);
                break;
            default:
                return;
        }

        e.Handled = true;
    }

    private void OnInputKeyUp(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter || !_enterDown)
        {
            return;
        }

        _enterDown = false;
        e.Handled  = true;
        if (Items.SelectedItem is CommandItem { IsHeader: false } item)
        {
            Run(item);
        }
    }

    // The next row up or down, skipping headers. At the ends it stays. Back at the first row, the list scrolls to the
    // top, so its header shows too.
    private void Move(int step)
    {
        int index = Items.SelectedIndex + step;
        while (index >= 0 && index < _rows.Count && _rows[index].IsHeader)
        {
            index += step;
        }

        if (index < 0 || index >= _rows.Count)
        {
            return;
        }

        Items.SelectedIndex = index;
        if (_rows.FindIndex(row => !row.IsHeader) == index)
        {
            _ = ResultsScroll.ChangeView(null, 0, null, disableAnimation: true);
        }
        else if (Items.ContainerFromIndex(index) is SelectorItem container)
        {
            container.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
        }
    }

    private void OnItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is CommandItem { IsHeader: false } item)
        {
            Run(item);
        }
    }

    private void Run(CommandItem item)
    {
        if (item.OpensPicker)
        {
            item.Run();
            return;
        }

        _pending = item.Run;
        _flyout.Hide();
    }

    // =========================================================================
    // FOOTER
    // =========================================================================

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e) => ShowFooter();

    // What the selected row is and what Enter does to it. Nothing without a selected row, except in a picker, which
    // keeps its footer.
    private void ShowFooter()
    {
        var row           = Items.SelectedItem as CommandItem;
        Footer.Visibility = row is null && _picker is null ? Visibility.Collapsed : Visibility.Visible;
        FooterKind.Text   = _picker?.Kind ?? row?.Kind ?? "";
        FooterVerb.Text   = _picker?.Verb ?? row?.Verb ?? "";
    }

    /// <inheritdoc/>
    protected override AutomationPeer OnCreateAutomationPeer() => new FrameworkElementAutomationPeer(this);
}

/// <summary>
/// Holds the section IDs of the command bar. Each header gets the AutomationId <c>CommandHeader_&lt;id&gt;</c>.
/// </summary>
internal static class CommandSections
{
    /// <summary>The thread commands, while a thread is selected or open.</summary>
    public const string Conversation = "conversation";

    /// <summary>The views, the labels, New Senders and the accounts.</summary>
    public const string GoTo = "go-to";

    /// <summary>Everything else, such as Compose and Keyboard shortcuts.</summary>
    public const string General = "general";

    /// <summary>The rows of a picker, which have no header.</summary>
    public const string Picker = "picker";
}

/// <summary>
/// Describes a picker that shows in the command bar, such as Snooze or Move to.
/// </summary>
/// <param name="Glyph">The glyph of the mode chip.</param>
/// <param name="Name">The name of the mode chip, such as <c>Snooze</c>.</param>
/// <param name="Kind">What the footer calls a row, such as <c>Snooze</c>.</param>
/// <param name="Verb">What the footer says Enter does, such as <c>Snooze</c>.</param>
/// <param name="Items">The rows of the picker.</param>
/// <param name="Placeholder">The hint in the empty box.</param>
/// <param name="Empty">The note when nothing matches.</param>
/// <param name="Typed">Makes an extra row from the typed text, which comes first, or a note that takes the place of
/// <paramref name="Empty"/> when nothing matches. Null for none.</param>
internal sealed record CommandPicker(string Glyph, string Name, string Kind, string Verb, IReadOnlyList<CommandItem> Items, string Placeholder, string Empty,
    Func<string, (CommandItem? Item, string? Note)>? Typed = null);

/// <summary>
/// Describes one row of the command bar: a command, an item of a picker, or a section header.
/// </summary>
/// <param name="id">The name of the command, such as <c>Pin</c>. The row gets the AutomationId <c>Command_&lt;id&gt;</c>.</param>
/// <param name="title">The title, which the filter matches first.</param>
/// <param name="aliases">More words that find the command, such as <c>star</c> for Pin.</param>
/// <param name="run">Runs the command.</param>
public sealed partial class CommandItem(string id, string title, string[] aliases, Action run)
{
    /// <summary>Gets the name of the command.</summary>
    internal string Id { get; } = id;

    /// <summary>Gets the title.</summary>
    public string Title { get; } = title;

    /// <summary>Gets the aliases.</summary>
    internal string[] Aliases { get; } = aliases;

    /// <summary>Gets the action of the row.</summary>
    internal Action Run { get; } = run;

    /// <summary>Gets the keys of the shortcut, such as <c>g then i</c>, or an empty string.</summary>
    public string Keys { get; init; } = "";

    /// <summary>Gets a value indicating whether the row comes after every other match, whatever its score, such as
    /// Expand all emails after Open conversation for "expand".</summary>
    internal bool RanksLast { get; init; }

    /// <summary>Gets the text after the title in the secondary color, such as the time of a snooze, or an empty string.</summary>
    public string Detail { get; init; } = "";

    /// <summary>Gets the Segoe Fluent Icons glyph.</summary>
    public string Glyph { get; init; } = "";

    /// <summary>Gets the section ID. See <see cref="CommandSections"/>.</summary>
    internal string Section { get; init; } = CommandSections.General;

    /// <summary>Gets what the footer calls the row, such as <c>Action</c>.</summary>
    internal string Kind { get; init; } = "Action";

    /// <summary>Gets what the footer says Enter does, such as <c>Run</c>.</summary>
    internal string Verb { get; init; } = "Run";

    /// <summary>Gets whether the command shows a picker in the open bar.</summary>
    internal bool OpensPicker { get; init; }

    /// <summary>Gets whether the row is a section header, which is never selected or run.</summary>
    internal bool IsHeader { get; private init; }

    /// <summary>Gets the space between the title and the detail: an em space, or none without a detail.</summary>
    public string DetailGap => Detail.Length > 0 ? " " : "";

    /// <summary>Gets the visibility of the header text.</summary>
    public Visibility HeaderVisibility => IsHeader ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Gets the visibility of the drawn Reply all icon. The other rows show their <see cref="Glyph"/>.</summary>
    public Visibility ReplyAllVisibility => Id == "ReplyAll" ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Gets the visibility of the row content.</summary>
    public Visibility RowVisibility => IsHeader ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>Gets the AutomationId of the row, such as <c>Command_Pin</c> or <c>CommandHeader_go-to</c>.</summary>
    internal string AutomationId => IsHeader ? "CommandHeader_" + Section : "Command_" + Id;

    /// <summary>
    /// Makes a section header.
    /// </summary>
    /// <param name="section">The section ID.</param>
    /// <param name="title">The title of the header.</param>
    /// <returns>The header row.</returns>
    internal static CommandItem Header(string section, string title) => new(section, title, [], () => { }) { Section = section, IsHeader = true };
}
