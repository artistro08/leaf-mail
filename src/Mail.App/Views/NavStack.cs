namespace Mail.App.Views;

/// <summary>
/// Names the kinds of pages in the history of the island.
/// </summary>
internal enum NavKind
{
    /// <summary>A view of the sidebar, a label view or Settings, in an account scope.</summary>
    View,

    /// <summary>The results of a search.</summary>
    Search,

    /// <summary>A bundle of the Smart Inbox, such as Notifications, as its own page.</summary>
    Bundle,

    /// <summary>One conversation as its own page.</summary>
    Thread,
}

/// <summary>
/// Holds one page of the history of the island.
/// </summary>
/// <remarks>
/// Two entries are equal when their positional values are equal. The place of the list (<see cref="Offset"/>,
/// <see cref="Row"/> and <see cref="Bundle"/>), <see cref="Listed"/>, <see cref="FromList"/> and <see cref="Preview"/> do not count, as they only record what the
/// user saw.
/// </remarks>
/// <param name="Kind">The kind of page.</param>
/// <param name="View">The view, such as <c>smart</c>. A thread or a search keeps the view that it came from, so the
/// sidebar keeps that item selected.</param>
/// <param name="Scope">The account filter, or null for all accounts.</param>
/// <param name="Query">The query of a search, else null.</param>
/// <param name="Section">The section of a bundle, else null. A thread of a bundle page keeps it.</param>
/// <param name="Account">The account of a thread, else null.</param>
/// <param name="ThreadId">The Gmail thread ID of a thread, else null.</param>
internal sealed record NavEntry(NavKind Kind, string View, uint? Scope, string? Query, string? Section, uint? Account, long? ThreadId)
{
    /// <summary>Gets or sets the scroll offset of the list when the user left this page.</summary>
    internal double? Offset { get; set; }

    /// <summary>Gets or sets the row that had the focus or the selection when the user left this page.</summary>
    internal (uint Account, long ThreadId)? Row { get; set; }

    /// <summary>Gets or sets the bundle row that had the focus or the selection when the user left this page.</summary>
    internal string? Bundle { get; set; }

    /// <summary>
    /// Gets or sets whether the list of a thread page had the thread. When such a thread leaves the list, such as
    /// after Done, the page goes back, and Back skips it.
    /// </summary>
    internal bool Listed { get; set; }

    /// <summary>
    /// Gets whether a thread page came from a list, so an action that takes its thread out of the list opens the next
    /// thread of that list. A page from a notification did not.
    /// </summary>
    internal bool FromList { get; init; }

    /// <summary>
    /// Gets or sets whether a thread page is a read-only Gatekeeper preview of a new sender. Accept in the preview
    /// makes it a normal thread page.
    /// </summary>
    internal bool Preview { get; set; }

    /// <summary>
    /// Tells whether another entry shows the same page.
    /// </summary>
    /// <param name="other">The other entry.</param>
    /// <returns>True when the positional values are equal.</returns>
    public bool Equals(NavEntry? other) =>
        other is not null && Kind == other.Kind && View == other.View && Scope == other.Scope && Query == other.Query
        && Section == other.Section && Account == other.Account && ThreadId == other.ThreadId;

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(Kind, View, Scope, Query, Section, Account, ThreadId);
}

/// <summary>
/// Keeps the history of the island as a browser does: a back stack, the current page and a forward stack.
/// </summary>
/// <remarks>
/// A new page clears the forward stack. Each stack keeps at most 50 pages, and the oldest page goes first.
/// </remarks>
internal sealed class NavStack
{
    private const int Cap = 50;

    private readonly List<NavEntry> _back    = [];
    private readonly List<NavEntry> _forward = [];

    /// <summary>
    /// Creates the history with its first page.
    /// </summary>
    /// <param name="start">The first page.</param>
    internal NavStack(NavEntry start) => Current = start;

    /// <summary>
    /// Occurs after the current page changed, or the stacks changed.
    /// </summary>
    internal event Action? Changed;

    /// <summary>Gets the current page.</summary>
    internal NavEntry Current { get; private set; }

    /// <summary>Gets whether there is a page to go back to.</summary>
    internal bool CanGoBack => _back.Count > 0;

    /// <summary>Gets whether there is a page to go forward to.</summary>
    internal bool CanGoForward => _forward.Count > 0;

    /// <summary>
    /// Makes a page current and puts the old one on the back stack. A page equal to the current one changes nothing.
    /// </summary>
    /// <param name="entry">The new page.</param>
    /// <returns>True when the page changed.</returns>
    internal bool Push(NavEntry entry)
    {
        if (entry.Equals(Current))
        {
            return false;
        }

        Add(_back, Current);
        _forward.Clear();
        Current = entry;
        Changed?.Invoke();
        return true;
    }

    /// <summary>
    /// Changes the current page without history, such as a search query that the user types on. The forward pages go,
    /// as after a new page.
    /// </summary>
    /// <param name="entry">The new page.</param>
    internal void Replace(NavEntry entry)
    {
        _forward.Clear();
        Current = entry;
        Changed?.Invoke();
    }

    /// <summary>
    /// Forgets the back and forward pages that match, such as the pages of an account that is gone. The current page
    /// stays.
    /// </summary>
    /// <param name="match">True for a page to forget.</param>
    internal void Forget(Predicate<NavEntry> match)
    {
        if (_back.RemoveAll(match) + _forward.RemoveAll(match) > 0)
        {
            Changed?.Invoke();
        }
    }

    /// <summary>
    /// Gets the page that Back (-1) or Forward (1) would show, without a move.
    /// </summary>
    /// <param name="move">-1 for Back, 1 for Forward.</param>
    /// <returns>The page, or null when there is none.</returns>
    internal NavEntry? Peek(int move) => (move < 0 ? _back : _forward) is { Count: > 0 } stack ? stack[^1] : null;

    /// <summary>
    /// Goes back one page. The current page goes on the forward stack.
    /// </summary>
    /// <returns>The new current page, or null when there is none.</returns>
    internal NavEntry? Back() => Move(_back, _forward);

    /// <summary>
    /// Goes forward one page. The current page goes on the back stack.
    /// </summary>
    /// <returns>The new current page, or null when there is none.</returns>
    internal NavEntry? Forward() => Move(_forward, _back);

    /// <summary>
    /// Forgets the history and starts again at one page, such as after sign-in.
    /// </summary>
    /// <param name="start">The page.</param>
    internal void Reset(NavEntry start)
    {
        _back.Clear();
        _forward.Clear();
        Current = start;
        Changed?.Invoke();
    }

    private NavEntry? Move(List<NavEntry> from, List<NavEntry> to)
    {
        if (from.Count == 0)
        {
            return null;
        }

        Add(to, Current);
        Current = from[^1];
        from.RemoveAt(from.Count - 1);
        Changed?.Invoke();
        return Current;
    }

    private static void Add(List<NavEntry> stack, NavEntry entry)
    {
        stack.Add(entry);
        if (stack.Count > Cap)
        {
            stack.RemoveAt(0);
        }
    }
}
