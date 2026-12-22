namespace Mail.App.Views;

/// <summary>
/// Maps the keys of the Gmail shortcut set to command names, and holds the list that <c>?</c> shows.
/// </summary>
/// <remarks>
/// <para>
/// The window gives each key that is not typed into a text field to <see cref="Map"/>. It runs the command with the
/// same name as the command bar does, so a key and its command always do the same thing. Two-key sequences start with
/// <c>g</c>: the second key must come within 1.5 s.
/// </para>
/// <para>
/// Letters match by virtual key, so they stay on their keys on every layout. The symbols <c>#</c>, <c>!</c>, <c>?</c>
/// and <c>/</c> match by the character that the active layout types. The file is pure .NET, so the unit tests link it.
/// </para>
/// </remarks>
internal sealed class Shortcuts
{
    private const int VkBack   = 0x08;
    private const int VkEnter  = 0x0D;
    private const int VkEscape = 0x1B;
    private const int VkUp     = 0x26;
    private const int VkDown   = 0x28;
    private const int VkDelete = 0x2E;
    private const int VkF5     = 0x74;

    private static readonly TimeSpan SequenceTime = TimeSpan.FromSeconds(1.5);

    private DateTime? _goPressed;

    /// <summary>
    /// Gets the rows of the shortcut list: the keys and what they do, in the order of the spec.
    /// </summary>
    internal static (string Keys, string Text)[] Help { get; } =
    [
        ("j / k", "Next / previous conversation"),
        ("n / p", "Next / previous message"),
        ("o or Enter", "Open or expand"),
        ("u or Esc", "Back to the list"),
        ("Alt+Left or Backspace", "Back"),
        ("Alt+Right", "Forward"),
        ("F5 or Ctrl+R", "Sync now"),
        ("e", "Done"),
        ("Delete or #", "Delete"),
        ("!", "Report spam"),
        ("s", "Pin"),
        ("b", "Snooze"),
        ("t", "Accept and open"),
        ("r", "Reply"),
        ("a", "Reply all"),
        ("f", "Forward"),
        ("c", "Compose"),
        ("/", "Search"),
        ("x", "Select"),
        ("Shift+I", "Mark as read"),
        ("Shift+U", "Mark as unread"),
        ("z", "Undo the last action"),
        ("g then i", "Go to Inbox"),
        ("g then s", "Go to Pinned"),
        ("g then t", "Go to Sent"),
        ("g then d", "Go to Done"),
        ("g then n", "Go to New Senders"),
        ("?", "Keyboard shortcuts"),
        ("Ctrl+K", "Command bar"),
        ("Ctrl+P", "Print"),
        ("Ctrl+Shift+E", "Sweep the card"),
        ("Ctrl+Enter", "Send"),
    ];

    /// <summary>
    /// Gets the key of a command for the command bar, or an empty string.
    /// </summary>
    /// <param name="command">The command name, such as <c>Done</c>.</param>
    /// <returns>The key text, such as <c>e</c>.</returns>
    internal static string KeysOf(string command) => command switch
    {
        "Next"            => "j",
        "Previous"        => "k",
        "NextMessage"     => "n",
        "PreviousMessage" => "p",
        "Open"            => "o",
        "Back"            => "u",
        "Done"            => "e",
        "Trash"           => "Delete or #",
        "Spam"            => "!",
        "Pin"             => "s",
        "Snooze"          => "b",
        "AcceptOpen"      => "t",
        "Reply"           => "r",
        "ReplyAll"        => "a",
        "Forward"         => "f",
        "Compose"         => "c",
        "Search"          => "/",
        "Select"          => "x",
        "MarkRead"        => "Shift+I",
        "MarkUnread"      => "Shift+U",
        "Undo"            => "z",
        "Print"           => "Ctrl+P",
        "GoTo_smart"      => "g then i",
        "GoTo_pinned"     => "g then s",
        "GoTo_sent"       => "g then t",
        "GoTo_done"       => "g then d",
        "GoTo_new_senders" => "g then n",
        "Help"            => "?",
        _                 => "",
    };

    /// <summary>
    /// Splits the keys of a shortcut into the parts that the key caps show: each key gets its own cap, and the words
    /// "or" and "then" and the "/" between two shortcuts stay text. A lone "/" is a key.
    /// </summary>
    /// <param name="keys">The keys, such as <c>g then i</c>, <c>Shift+I</c> or <c>Delete or #</c>.</param>
    /// <returns>The parts in order, such as <c>("g", true), ("then", false), ("i", true)</c>.</returns>
    internal static (string Text, bool IsKey)[] Parts(string keys)
    {
        // A word is text only with a key on both sides, so the Search key "/" alone is a cap.
        string[] words = keys.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return [.. words.SelectMany((word, i) => word is "or" or "then" or "/" && i > 0 && i < words.Length - 1
            ? Enumerable.Repeat((word, false), 1)
            : word.Split('+').Select(key => (key, true)))];
    }

    /// <summary>
    /// Gives the command of a key. A <c>g</c> starts a sequence: it gives an empty name, and the next key within
    /// 1.5 s picks the view. Any other key after <c>g</c> does nothing, as in Gmail.
    /// </summary>
    /// <param name="key">The virtual key. Letters, Enter, Esc, Delete and the arrows match by key, on every layout. Up and Down give
    /// <c>ArrowPrevious</c> and <c>ArrowNext</c>: the window runs them only when no list row has the focus.</param>
    /// <param name="typed">The character that the key types on the active layout, or <c>'\0'</c>. The symbol shortcuts
    /// <c>#</c>, <c>!</c>, <c>?</c> and <c>/</c> match by character, so they follow the layout.</param>
    /// <param name="shift">True while Shift is down.</param>
    /// <param name="control">True while Ctrl is down.</param>
    /// <param name="now">The time of the key.</param>
    /// <returns>The command name, an empty string for a key that a sequence uses, or null for no shortcut.</returns>
    internal string? Map(int key, char typed, bool shift, bool control, DateTime now)
    {
        // Shift, Ctrl and Alt alone change nothing, also in a sequence
        if (key is (>= 0x10 and <= 0x12) or (>= 0xA0 and <= 0xA5))
        {
            return null;
        }

        if (control)
        {
            _goPressed = null;
            return (key, shift) switch
            {
                ('K', false) => "CommandBar",
                ('R', false) => "Refresh",
                ('E', true)  => "SweepCard",
                ('Z', false) => "Undo",
                ('P', false) => "Print",
                _            => null,
            };
        }

        if (_goPressed is { } pressed && now - pressed <= SequenceTime)
        {
            _goPressed = null;
            return shift ? "" : key switch
            {
                'I' => "GoTo_smart",
                'S' => "GoTo_pinned",
                'T' => "GoTo_sent",
                'D' => "GoTo_done",
                'N' => "GoTo_new_senders",
                _   => "",
            };
        }

        _goPressed = null;
        string? symbol = typed switch
        {
            '#' => "Trash",
            '!' => "Spam",
            '?' => "Help",
            '/' => "Search",
            _   => null,
        };
        if (symbol is not null)
        {
            return symbol;
        }

        if (shift)
        {
            return key switch
            {
                'I' => "MarkRead",
                'U' => "MarkUnread",
                _   => null,
            };
        }

        switch (key)
        {
            case 'G':
                _goPressed = now;
                return "";
            case VkEscape:
                return "Back";
            case VkEnter:
                return "OpenRow";
            case VkBack:
                return "NavBack";
            case VkF5:
                return "Refresh";
            case VkDelete:
                return "Trash";
            case VkUp:
                return "ArrowPrevious";
            case VkDown:
                return "ArrowNext";
        }

        return key switch
        {
            'J' => "Next",
            'K' => "Previous",
            'N' => "NextMessage",
            'P' => "PreviousMessage",
            'O' => "Open",
            'U' => "Back",
            'E' => "Done",
            'S' => "Pin",
            'B' => "Snooze",
            'T' => "AcceptOpen",
            'R' => "Reply",
            'A' => "ReplyAll",
            'F' => "Forward",
            'C' => "Compose",
            'X' => "Select",
            'Z' => "Undo",
            _   => null,
        };
    }
}
