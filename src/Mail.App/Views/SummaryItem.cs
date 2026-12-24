using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using Mail.App.Core;
using Windows.UI;
using Windows.UI.Text;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Automation;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;
using Muxc = Microsoft.UI.Xaml.Controls;

namespace Mail.App.Views;

/// <summary>
/// Shows one list row: a thread, with the text and the marks that the row template binds to.
/// </summary>
/// <remarks>
/// A load keeps the item of each row. When the row changed (see <see cref="SameAs"/>), <see cref="Update"/> takes the
/// new values and raises one change event for all properties, so the row keeps its container, selection and focus.
/// </remarks>
public sealed partial class SummaryItem : INotifyPropertyChanged
{
    // Vibrant tones, the same on the light and the dark theme, that keep white initials readable and show as a ring on
    // both. The account colors use the same palette, so the names go with the colors. Avatars use the first 8 colors
    // only, so a sender keeps the color of earlier versions.
    private static readonly Color[] AvatarColors =
    [
        Color.FromArgb(255, 0x25, 0x63, 0xEB),
        Color.FromArgb(255, 0x0D, 0x94, 0x88),
        Color.FromArgb(255, 0x93, 0x33, 0xEA),
        Color.FromArgb(255, 0xEA, 0x58, 0x0C),
        Color.FromArgb(255, 0xD9, 0x77, 0x06),
        Color.FromArgb(255, 0x16, 0xA3, 0x4A),
        Color.FromArgb(255, 0xE1, 0x1D, 0x48),
        Color.FromArgb(255, 0x64, 0x74, 0x8B),
        Color.FromArgb(255, 0xDC, 0x26, 0x26),
        Color.FromArgb(255, 0x08, 0x91, 0xB2),
    ];

    private const uint AvatarColorCount = 8;

    private static SolidColorBrush[]? s_avatarBrushes;

    private uint _ringColor;
    private ImageBrush? _photo;
    private bool _photoAsked;
    private Action<ImageSource?>? _photoReady;

    /// <summary>
    /// Creates the row of a thread.
    /// </summary>
    /// <param name="summary">The row of the core.</param>
    /// <param name="view">The view name of the list, which decides the actions of the row.</param>
    internal SummaryItem(Summary summary, string view)
    {
        Summary    = summary;
        View       = view;
        _ringColor = AccountColors.ColorOf(summary.Account);
        Time       = RelativeTime(summary.Date, yesterday: false);
    }

    /// <inheritdoc/>
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Gets the names of the palette colors, in the order of the palette.</summary>
    internal static string[] ColorNames { get; } = ["Blue", "Teal", "Purple", "Terracotta", "Ochre", "Green", "Rose", "Slate", "Red", "Cyan"];

    /// <summary>Gets the row of the core.</summary>
    internal Summary Summary { get; private set; }

    /// <summary>Gets the view name of the list.</summary>
    internal string View { get; private set; }

    /// <summary>Gets the ID of the newest message of the thread in the view.</summary>
    public long Id => Summary.Id;

    /// <summary>Gets the thread ID.</summary>
    public long ThreadId => Summary.ThreadId;

    /// <summary>
    /// Gets the sender name, or the address when the name is empty. A draft shows its recipients instead, as
    /// "To: Ann Lee, Bob", or "No recipients". As in Spark (Spark order 2), a thread names the people in it other than
    /// the user, newest first: one by full name, more by first names, as "Natalie, Brian". A thread with nobody else
    /// whose newest message is the user's is "Me".
    /// </summary>
    public string Sender => IsDraft
        ? Summary.To is { Count: > 0 } to ? "To: " + string.Join(", ", to) : "No recipients"
        : Summary.Senders switch
        {
            { Count: > 1 } many => string.Join(", ", many.Select(FirstName)),
            [string one]        => one,
            _                   => Summary.FromMe ? "Me" : FromText,
        };

    // The first word of a name, as Spark shows it: "Dr. Lauran Star" is "Dr.". An address gives its local part.
    private static string FirstName(string name)
    {
        string first = name.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? name;
        int at       = first.IndexOf('@', StringComparison.Ordinal);
        return at > 0 ? first[..at] : first.TrimEnd(',');
    }

    /// <summary>Gets the name of the sender of the matching message, or its address. The avatar stays the sender's under "Me".</summary>
    internal string FromText => Summary.FromName.Length > 0 ? Summary.FromName : Summary.FromAddress;

    /// <summary>Gets whether the row is a Gmail draft of the Drafts view. A draft opens in the compose pane.</summary>
    public bool IsDraft => View == NavItems.Drafts;

    /// <summary>Gets one or two letters of the sender for the avatar, or of the first recipient of a draft.</summary>
    public string Initials => MakeInitials(IsDraft ? Summary.To is { Count: > 0 } to ? to[0] : "" : FromText);

    /// <summary>Gets the avatar color. The same address always gets the same color.</summary>
    public Brush AvatarBrush => AvatarBrushFor(AvatarAddress);

    // The address of the avatar: the sender, or the first recipient of a draft.
    private string AvatarAddress => IsDraft ? Summary.ToAddress ?? "" : Summary.FromAddress;

    /// <summary>Gets the fill of the avatar: the photo of the sender, or the avatar color until a photo comes.</summary>
    public Brush AvatarFill => _photo ?? AvatarBrush;

    /// <summary>Gets the initials over the avatar color, or an empty string over a photo.</summary>
    public string AvatarInitials => _photo is null ? Initials : "";

    /// <summary>Gets the state of the avatar for UI Automation: <c>Photo</c> or <c>Initials</c>.</summary>
    public string AvatarStatus => _photo is null ? "Initials" : "Photo";

    /// <summary>Gets the AutomationId of the avatar, such as <c>Avatar_2_1</c>.</summary>
    public string AvatarId => $"Avatar_{Summary.Account}_{Id}";

    /// <summary>Gets the subject, or a note when there is none.</summary>
    public string Subject => (IsDraft ? Summary.Subject : ThreadSubject(Summary.Subject)) is { Length: > 0 } subject ? subject : "(No subject)";

    /// <summary>
    /// Gives the subject of a thread as Spark's list shows it (Spark order 2): without the reply and forward prefixes
    /// ("Re:", "Fwd:", "Fw:", in any case, also repeated), so "Re: Fwd: Dr. Star" is "Dr. Star". Drafts keep theirs.
    /// </summary>
    /// <param name="subject">The subject of the matching message.</param>
    /// <returns>The subject without its prefixes.</returns>
    internal static string ThreadSubject(string subject)
    {
        string rest = subject.TrimStart();
        while (true)
        {
            string? prefix = ((string[])["re:", "fwd:", "fw:"]).FirstOrDefault(p => rest.StartsWith(p, StringComparison.OrdinalIgnoreCase));
            if (prefix is null)
            {
                return rest;
            }

            rest = rest[prefix.Length..].TrimStart();
        }
    }

    /// <summary>Gets the start of the text.</summary>
    public string Snippet => Summary.Snippet;

    /// <summary>Gets the date as the list shows it: a time today, "Yesterday", or a day. It is fixed when the item is made.</summary>
    public string Time { get; private set; }

    /// <summary>Gets whether a message of the thread is unread.</summary>
    public bool Unread => Summary.Unread;

    /// <summary>Gets the weight of the sender name: semibold while unread.</summary>
    public FontWeight SenderWeight => Summary.Unread ? FontWeights.SemiBold : FontWeights.Normal;

    /// <summary>Gets whether the thread is pinned.</summary>
    public bool Pinned => Summary.Pinned;

    /// <summary>Gets whether a message of the thread has attachments.</summary>
    public bool HasAttachments => Summary.HasAttachments;

    /// <summary>Gets whether the thread has more than one message.</summary>
    public bool HasThreadCount => Summary.ThreadCount > 1;

    /// <summary>Gets the number of messages of the thread, for the count badge.</summary>
    public int ThreadCount => (int)Math.Min(Summary.ThreadCount, int.MaxValue);

    /// <summary>Gets whether the row shows Accept and Block, as in New Senders.</summary>
    public bool IsNewSender => View == NavItems.NewSenders;

    /// <summary>Gets the space on the right of the text: Accept and Block of New Senders sit there.</summary>
    public Thickness TextMargin => new(0, 0, IsNewSender ? 72 : 0, 0);

    /// <summary>Gets whether the row shows the quick actions. Trash is read-only, and Spam only offers Not spam.</summary>
    public bool CanTriage => View is not (NavItems.Trash or NavItems.NewSenders or NavItems.Spam or NavItems.Drafts);

    /// <summary>Gets whether the row is in Spam, where the only action is Not spam.</summary>
    public bool IsSpam => View == NavItems.Spam;

    /// <summary>Gets whether the row offers Report spam. Sent mail is the user's own, so it does not.</summary>
    public bool CanReportSpam => CanTriage && View != NavItems.Sent;

    /// <summary>
    /// Gets whether the first quick action moves the thread back to the inbox: true when no message of the thread is in
    /// the inbox. Sent keeps Done, and its menu has Move to inbox.
    /// </summary>
    public bool MovesToInbox => !Summary.InInbox && View != NavItems.Sent;

    /// <summary>Gets the glyph of the first quick action.</summary>
    public string ArchiveGlyph => MovesToInbox ? "\uE7A7" : "\uE73E";

    /// <summary>Gets the name of the first quick action.</summary>
    public string ArchiveLabel => MovesToInbox ? "Move to inbox" : "Done";

    /// <summary>Gets the name of the priority action of the hover strip.</summary>
    public string PriorityLabel => Summary.Priority ? "Remove priority" : "Mark as priority";

    /// <summary>Gets the name of the read action of the hover strip: it changes the thread to the other state.</summary>
    public string ReadLabel => Unread ? "Mark as read" : "Mark as unread";

    /// <summary>Gets the glyph of the read action of the hover strip.</summary>
    public string ReadGlyph => Unread ? "\uE8C3" : "\uE715";

    /// <summary>Gets the name of the pin action.</summary>
    public string PinLabel => Pinned ? "Unpin" : "Pin";

    /// <summary>
    /// Gets the pin glyph: Pin, or Unpin while pinned. Both draw the whole pin. PinFill (E841) is only the fill layer of
    /// the holder, without the needle, so it showed half a pin.
    /// </summary>
    public string PinGlyph => Pinned ? "\uE77A" : "\uE718";

    /// <summary>Gets whether the avatar shows the ring of its account. Only more than one account shows rings.</summary>
    public bool ShowRing { get; private set; } = AccountColors.ShowRings;

    /// <summary>
    /// Gets where the 32 px avatar sits in its column: centered in the ring with rings, else on the left, so the
    /// avatar starts on the one left edge of the list with one account too.
    /// </summary>
    public HorizontalAlignment AvatarAlignment => ShowRing ? HorizontalAlignment.Center : HorizontalAlignment.Left;

    /// <summary>
    /// Gets the width of the avatar column: 40 with rings, else 36, so the text sits 4 epx right of the avatar either way.
    /// </summary>
    public GridLength AvatarColumn => new(ShowRing ? 40 : 36);

    /// <summary>Gets the color of the account ring.</summary>
    public Brush RingBrush => PaletteBrush(_ringColor);

    /// <summary>Gets the name of the ring color, such as <c>Blue</c>.</summary>
    public string RingColorName => ColorNames[_ringColor % (uint)ColorNames.Length];

    /// <summary>Gets the address of the account, for the tooltip of the ring.</summary>
    public string AccountEmail => AccountColors.EmailOf(Summary.Account);

    /// <summary>Gets the AutomationId of the account ring, such as <c>AvatarRing_2_1</c>.</summary>
    public string RingId => $"AvatarRing_{Summary.Account}_{Id}";

    /// <summary>Gets whether the row sits in a card of the Smart Inbox.</summary>
    internal bool InCard => View == NavItems.Smart;

    /// <summary>Gets the AutomationId of the row, such as <c>Row_2_1</c>. Ids of two accounts can be the same.</summary>
    public string AutomationId => $"Row_{Summary.Account}_{Id}";

    /// <summary>Gets the key of the thread: its account and its thread ID. Thread IDs of two accounts can be the same.</summary>
    internal (uint Account, long ThreadId) ThreadKey => (Summary.Account, ThreadId);

    /// <summary>Gets the text that a screen reader says for the row.</summary>
    public string AutomationName => $"{(Unread ? "Unread, " : "")}{Sender}, {Subject}, {Time}";

    /// <summary>
    /// Tells whether another item shows the same row in the same way, so the list can keep this item.
    /// </summary>
    /// <param name="other">The item of a newer load.</param>
    /// <returns>True when nothing that the row shows changed.</returns>
    internal bool SameAs(SummaryItem other) =>
        SameSummary(Summary, other.Summary) && View == other.View && ShowRing == other.ShowRing && _ringColor == other._ringColor && Time == other.Time;

    /// <summary>
    /// Tells whether two summaries are the same. A record compares its lists (the recipients, the senders) by
    /// reference, so the lists are compared by their items.
    /// </summary>
    internal static bool SameSummary(Summary one, Summary other) =>
        one with { To = null, Senders = null } == other with { To = null, Senders = null }
            && (one.To ?? []).SequenceEqual(other.To ?? []) && (one.Senders ?? []).SequenceEqual(other.Senders ?? []);

    /// <summary>
    /// Asks for the photo of the sender once. A container calls it when it shows the row, so only rows on screen ask.
    /// The photo then takes the place of the initials in the same row.
    /// </summary>
    internal void RequestPhoto()
    {
        if (_photoAsked)
        {
            return;
        }

        _photoAsked    = true;
        string address = AvatarAddress;
        _photoReady    = image =>
        {
            // The newest message of the thread can have another sender by now.
            if (AvatarAddress == address)
            {
                ShowPhoto(image);
            }
        };
        ShowPhoto(Photos.Get(Summary.Account, address, _photoReady));
    }

    /// <summary>
    /// Stops the wait for the photo when the container of the row is recycled. The row asks again when it shows.
    /// </summary>
    internal void ReleasePhoto()
    {
        if (_photoReady is null)
        {
            return;
        }

        Photos.Release(Summary.Account, AvatarAddress, _photoReady);
        _photoReady = null;
        _photoAsked = _photo is not null;
    }

    private void ShowPhoto(ImageSource? image)
    {
        if (_photo?.ImageSource == image)
        {
            return;
        }

        _photo = image is null ? null : Photos.Brush(image);
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(AvatarFill)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(AvatarInitials)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(AvatarStatus)));
    }

    /// <summary>
    /// Takes the values of the same row from a newer load, and tells the bindings that all properties changed.
    /// </summary>
    /// <param name="newer">The item of the newer load, with the same thread key.</param>
    internal void Update(SummaryItem newer)
    {
        // Another sender needs another photo. A row that showed the photo asks again.
        if (newer.AvatarAddress != AvatarAddress && _photoAsked)
        {
            ReleasePhoto();
            _photo      = null;
            _photoAsked = false;
            Summary     = newer.Summary;
            RequestPhoto();
        }

        Summary    = newer.Summary;
        View       = newer.View;
        ShowRing   = newer.ShowRing;
        _ringColor = newer._ringColor;
        Time       = newer.Time;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(""));
    }

    /// <summary>
    /// Gives the date as the list shows it: the time for today, "Yesterday", the month and day for this year, and the
    /// short date for older mail. The patterns come from the culture, with a short month name. List rows leave out
    /// "Yesterday" and show the month and day, as Spark's rows do ("Dec 17") under the Yesterday group (Spark order 2).
    /// </summary>
    /// <param name="unixSeconds">The date in Unix seconds.</param>
    /// <param name="yesterday">False to show yesterday as its month and day.</param>
    /// <returns>The text.</returns>
    internal static string RelativeTime(long unixSeconds, bool yesterday = true)
    {
        DateTime date  = DateTimeOffset.FromUnixTimeSeconds(unixSeconds).LocalDateTime;
        DateTime today = TestHooks.Today;
        if (date.Date == today)
        {
            return date.ToString("t", CultureInfo.CurrentCulture);
        }

        if (yesterday && date.Date == today.AddDays(-1))
        {
            return "Yesterday";
        }

        // The month-day pattern of the culture with a short month, such as "Dec 3".
        DateTimeFormatInfo format = CultureInfo.CurrentCulture.DateTimeFormat;
        return date.ToString(date.Year == today.Year ? format.MonthDayPattern.Replace("MMMM", "MMM", StringComparison.Ordinal) : format.ShortDatePattern, CultureInfo.CurrentCulture);
    }

    /// <summary>
    /// Gives the first letters of the first and the last word of a name.
    /// </summary>
    /// <param name="name">The name or the address.</param>
    /// <returns>One or two capital letters, or an empty string.</returns>
    internal static string MakeInitials(string name)
    {
        string[] words = [.. name.Split([' ', '.', '_', '-', '@'], StringSplitOptions.RemoveEmptyEntries).Where(word => char.IsLetterOrDigit(word[0]))];
        if (words.Length == 0)
        {
            return "";
        }

        string initials = words.Length == 1 || name.Contains('@', StringComparison.Ordinal)
            ? words[0][..1]
            : string.Concat(words[0][..1], words[^1][..1]);
        return initials.ToUpper(CultureInfo.CurrentCulture);
    }

    /// <summary>
    /// Gives the avatar color of an address. FNV-1a makes the hash, because string.GetHashCode changes on each run and
    /// the color must not.
    /// </summary>
    /// <param name="address">The sender address.</param>
    /// <returns>The brush.</returns>
    internal static SolidColorBrush AvatarBrushFor(string address)
    {
        uint hash = 2166136261;
        foreach (char c in address.ToUpperInvariant())
        {
            hash = (hash ^ c) * 16777619;
        }

        return PaletteBrush(hash % AvatarColorCount);
    }

    /// <summary>
    /// Gives a brush of the avatar palette. The palette repeats, so any number picks a color.
    /// </summary>
    /// <param name="index">The index.</param>
    /// <returns>The brush.</returns>
    internal static SolidColorBrush PaletteBrush(uint index)
    {
        s_avatarBrushes ??= [.. AvatarColors.Select(color => new SolidColorBrush(color))];
        return s_avatarBrushes[index % (uint)s_avatarBrushes.Length];
    }
}

/// <summary>
/// Holds the accounts that the window shows, and gives each account its ring color.
/// </summary>
/// <remarks>
/// The core keeps the color of each account as an index into the avatar palette. The window sets
/// <see cref="Accounts"/> after each read of the accounts. The list then loads again, so the rows show the new state.
/// </remarks>
internal static class AccountColors
{
    /// <summary>
    /// Gets or sets the accounts whose store opened, by number.
    /// </summary>
    public static IReadOnlyList<Account> Accounts { get; set; } = [];

    /// <summary>
    /// Gets a value indicating whether rows show account rings and compose shows account dots: true with more than one
    /// account.
    /// </summary>
    public static bool ShowRings => Accounts.Count > 1;

    /// <summary>
    /// Gives the palette index of the color of an account. An unknown account gets the default of the core.
    /// </summary>
    /// <param name="account">The account number.</param>
    /// <returns>The index, 0 to 9.</returns>
    public static uint ColorOf(uint account) => Accounts.FirstOrDefault(a => a.Number == account)?.Color ?? ((account - 1) % 10);

    /// <summary>
    /// Gives the color of an account.
    /// </summary>
    /// <param name="account">The account number.</param>
    /// <returns>The brush.</returns>
    public static SolidColorBrush BrushFor(uint account) => SummaryItem.PaletteBrush(ColorOf(account));

    /// <summary>
    /// Makes the avatar of an account: a PersonPicture with its initials, in a ring of its color. The Google profile
    /// photo takes the place of the initials when it loads.
    /// </summary>
    /// <param name="ring">The color of the account.</param>
    /// <param name="email">The address of the account.</param>
    /// <param name="size">The width and height in effective pixels, with the ring.</param>
    /// <param name="photo">The cached profile photo of the account, or null.</param>
    /// <param name="automationId">
    /// The AutomationId, such as <c>AccountAvatar_1</c>, or null. The status then says <c>Photo</c> or <c>Initials</c>.
    /// </param>
    /// <param name="reconnect">
    /// True when the Google sign-in of the account stopped working. A caution badge <c>ReconnectBadge</c> then shows at
    /// the lower right.
    /// </param>
    /// <returns>The avatar.</returns>
    public static FrameworkElement Avatar(Brush ring, string email, double size, string? photo = null, string? automationId = null, bool reconnect = false)
    {
        var picture = new Muxc.PersonPicture
        {
            Width    = size - 8,
            Height   = size - 8,
            Initials = SummaryItem.MakeInitials(email),
        };
        var avatar = new Island
        {
            Width           = size,
            Height          = size,
            Padding         = new Thickness(2),
            CornerRadius    = new CornerRadius(size / 2),
            BorderThickness = new Thickness(2),
            BorderBrush     = ring,
            Children        = { picture },
        };
        if (automationId is not null)
        {
            AutomationProperties.SetAutomationId(avatar, automationId);
            AutomationProperties.SetName(avatar, email);
            AutomationProperties.SetItemStatus(avatar, "Initials");
        }

        if (photo is not null)
        {
            ShowPhoto(avatar, picture, photo);
        }

        if (!reconnect)
        {
            return avatar;
        }

        // The ring clips its content, so the badge sits next to it in a grid, over the lower right of the ring.
        var badge = new Island
        {
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment   = VerticalAlignment.Bottom,
            Margin              = new Thickness(0, 0, -4, -4),
            Children            = { new Muxc.InfoBadge { Style = (Style)Application.Current.Resources["CautionIconInfoBadgeStyle"] } },
        };
        AutomationProperties.SetAutomationId(badge, "ReconnectBadge");
        AutomationProperties.SetName(badge, "Needs sign-in");
        return new Grid { Width = size, Height = size, Children = { avatar, badge } };
    }

    /// <summary>
    /// Makes the menu icon of an account: a ring of its color. A menu icon cannot clip a photo round, so the menu
    /// shows the ring only. An account whose Google sign-in stopped working shows a caution icon, and its status says
    /// <c>Needs sign-in</c>.
    /// </summary>
    /// <param name="item">The menu item that shows the icon.</param>
    /// <param name="account">The account.</param>
    public static void SetMenuIcon(MenuFlyoutItem item, Account account)
    {
        item.Icon = account.NeedsReconnect
            ? new FontIcon { Glyph = "\uE7BA", Foreground = (Brush)Application.Current.Resources["SystemFillColorCautionBrush"] }
            : new FontIcon { Glyph = "\uEA3A", Foreground = BrushFor(account.Number) };
        AutomationProperties.SetItemStatus(item, account.NeedsReconnect ? "Needs sign-in" : "");
    }

    // A UI entry point is async void. A photo that does not load keeps the initials.
    private static async void ShowPhoto(FrameworkElement avatar, Muxc.PersonPicture picture, string photo)
    {
        if (await Photos.LoadAsync(photo) is { } image)
        {
            picture.ProfilePicture = image;
            AutomationProperties.SetItemStatus(avatar, "Photo");
        }
    }

    /// <summary>
    /// Gives the address of an account.
    /// </summary>
    /// <param name="account">The account number.</param>
    /// <returns>The address, or an empty string for an unknown account.</returns>
    public static string EmailOf(uint account) => Accounts.FirstOrDefault(a => a.Number == account)?.Email ?? "";
}

/// <summary>
/// Shows a bundle of the Smart Inbox as one row: Notifications or Newsletters, with its count, a chip for each sender
/// and a chevron. A click opens the bundle as its own page.
/// </summary>
/// <remarks>The values never change. A load keeps the item while <see cref="SameAs"/> is true.</remarks>
public sealed partial class BundleItem
{
    /// <summary>
    /// Creates the row of a bundle.
    /// </summary>
    /// <param name="section">The section name: <c>notifications</c> or <c>newsletters</c>.</param>
    /// <param name="rows">The rows of the section, newest first.</param>
    internal BundleItem(string section, List<SummaryItem> rows)
    {
        Section  = section;
        Count    = rows.Count;
        Unread   = rows.Any(row => row.Unread);
        Date     = rows.Count > 0 ? rows.Max(row => row.Summary.Date) : 0;
        Rows     = rows;
        // Grouped by the inbound sender, never "Me": a row whose preview is the user's reply keeps its sender.
        Senders  = [.. rows.GroupBy(row => row.Summary.FromAddress, StringComparer.OrdinalIgnoreCase).Select(sender => new BundleSender(sender.First().Summary.Account, sender.First().FromText, sender.Key, sender.Count(), sender.Any(row => row.Unread)))];
    }

    /// <summary>Gets the section name.</summary>
    public string Section { get; }

    /// <summary>Gets the number of rows of the section.</summary>
    public int Count { get; }

    /// <summary>Gets the date of the newest row in Unix seconds. It puts the bundle in its date group.</summary>
    internal long Date { get; }

    /// <summary>Gets the rows of the section.</summary>
    internal List<SummaryItem> Rows { get; }

    /// <summary>Gets whether a row of the bundle is unread.</summary>
    public bool Unread { get; }

    /// <summary>Gets the senders, in the order of their newest row.</summary>
    public List<BundleSender> Senders { get; }

    /// <summary>Gets the name of the bundle, such as <c>Notifications</c>.</summary>
    public string Title => ListGroup.LabelFor(Section);

    /// <summary>Gets the count as text.</summary>
    public string CountText => Count.ToString(CultureInfo.CurrentCulture);

    /// <summary>Gets whether the bundle is Notifications. It takes the success colors, Newsletters the caution colors.</summary>
    public bool IsNotifications => Section == "notifications";

    /// <summary>Gets whether the bundle is Newsletters.</summary>
    public bool IsNewsletters => !IsNotifications;

    /// <summary>Gets the glyph of the category.</summary>
    public string Glyph => GlyphFor(Section);

    /// <summary>Gets the glyph of a bundle section, for its row and the title of its page.</summary>
    /// <param name="section">The section: <c>notifications</c> or <c>newsletters</c>.</param>
    /// <returns>The Segoe Fluent Icons glyph.</returns>
    internal static string GlyphFor(string section) => section == "notifications" ? "\uEA8F" : "\uE8A1";

    /// <summary>Gets the text that a screen reader says for the row, such as <c>Notifications, 5</c>.</summary>
    public string Text => $"{Title}, {CountText}";

    /// <summary>Gets the AutomationId of the row, such as <c>Bundle_notifications</c>.</summary>
    public string AutomationId => "Bundle_" + Section;

    /// <summary>Gets the AutomationId of the title, such as <c>Section_notifications</c>.</summary>
    public string LabelId => "Section_" + Section;

    /// <summary>Gets the AutomationId of the sender line, such as <c>BundleSenders_notifications</c>.</summary>
    public string SendersId => "BundleSenders_" + Section;

    /// <summary>Gets the AutomationId of Sweep, such as <c>CardSweep_notifications</c>.</summary>
    public string SweepId => "CardSweep_" + Section;

    /// <summary>
    /// Gets the size of the category icon: the outer size of an avatar, 40 with account rings and 32 without, so the
    /// icon lines up with the avatars.
    /// </summary>
    public double IconSize { get; } = AccountColors.ShowRings ? 40 : 32;

    /// <summary>Gets where the icon sits in its column, as <see cref="SummaryItem.AvatarAlignment"/>.</summary>
    public HorizontalAlignment IconAlignment { get; } = AccountColors.ShowRings ? HorizontalAlignment.Center : HorizontalAlignment.Left;

    /// <summary>Gets the width of the icon column, as <see cref="SummaryItem.AvatarColumn"/>.</summary>
    public GridLength IconColumn { get; } = new(AccountColors.ShowRings ? 40 : 36);

    /// <summary>Gets the AutomationId of the category icon, such as <c>BundleIcon_notifications</c>.</summary>
    public string IconId => "BundleIcon_" + Section;

    /// <summary>Gets the corners of the round category icon.</summary>
    public CornerRadius IconCorner => new(IconSize / 2);

    /// <summary>
    /// Tells whether another item shows the same bundle in the same way.
    /// </summary>
    /// <param name="other">The item of a newer load.</param>
    /// <returns>True when nothing that the row shows changed.</returns>
    internal bool SameAs(BundleItem other) =>
        Count == other.Count && Unread == other.Unread && Date == other.Date && IconSize == other.IconSize
        && Senders.Select(sender => sender.Key).SequenceEqual(other.Senders.Select(sender => sender.Key));

    /// <summary>
    /// Asks for the photo of each sender. The container calls it when it shows the bundle row.
    /// </summary>
    internal void RequestPhotos() => Senders.ForEach(sender => sender.RequestPhoto());

    /// <summary>
    /// Stops the waits for the photos when the container of the bundle row is recycled.
    /// </summary>
    internal void ReleasePhotos() => Senders.ForEach(sender => sender.ReleasePhoto());
}

/// <summary>
/// Shows one sender of a bundle as a chip: the photo or the initial, the name and the number of rows when more than
/// one. The photo comes as on a row (<see cref="SummaryItem.RequestPhoto"/>), and the initial shows until it comes.
/// </summary>
public sealed partial class BundleSender : INotifyPropertyChanged
{
    private ImageBrush? _photo;
    private Action<ImageSource?>? _photoReady;

    /// <summary>
    /// Creates the chip of a sender.
    /// </summary>
    /// <param name="account">The account of the newest row of the sender, which asks for the photo.</param>
    /// <param name="name">The sender name.</param>
    /// <param name="address">The sender address, which gives the avatar color and the photo.</param>
    /// <param name="count">The number of rows of the sender.</param>
    /// <param name="unread">True when a row of the sender is unread.</param>
    internal BundleSender(uint account, string name, string address, int count, bool unread)
    {
        Account = account;
        Name    = name;
        Address = address;
        Count   = count;
        Unread  = unread;
    }

    /// <inheritdoc/>
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Gets the account of the newest row of the sender.</summary>
    public uint Account { get; }

    /// <summary>Gets the sender name.</summary>
    public string Name { get; }

    /// <summary>Gets the sender address.</summary>
    public string Address { get; }

    /// <summary>Gets the number of rows of the sender.</summary>
    public int Count { get; }

    /// <summary>Gets whether a row of the sender is unread.</summary>
    public bool Unread { get; }

    /// <summary>Gets the photo of the sender, or null while there is none.</summary>
    public ImageSource? Photo => _photo?.ImageSource;

    /// <summary>Gets the first letter of the sender, or an empty string while the photo shows.</summary>
    public string Initial => _photo is not null ? "" : SummaryItem.MakeInitials(Name) is { Length: > 0 } initials ? initials[..1] : "";

    /// <summary>Gets the fill of the circle: the photo, else the avatar color of the sender.</summary>
    public Brush AvatarFill => _photo is not null ? _photo : SummaryItem.AvatarBrushFor(Address);

    /// <summary>Gets the AutomationId of the circle while the photo shows, such as <c>BundleChipPhoto_ci@build.example</c>, else an empty string.</summary>
    public string PhotoId => _photo is null ? "" : "BundleChipPhoto_" + Address;

    /// <summary>Gets the count as text, or an empty string for one row.</summary>
    public string CountText => Count > 1 ? Count.ToString(CultureInfo.CurrentCulture) : "";

    // The values that the chip shows, without the photo. A newer load with the same key keeps the bundle row.
    internal (uint, string, string, int, bool) Key => (Account, Name, Address, Count, Unread);

    /// <summary>
    /// Asks for the photo once, while the chip waits for none.
    /// </summary>
    internal void RequestPhoto()
    {
        if (_photo is not null || _photoReady is not null)
        {
            return;
        }

        _photoReady = ShowPhoto;
        ShowPhoto(Photos.Get(Account, Address, _photoReady));
    }

    /// <summary>
    /// Stops the wait for the photo. The chip asks again when its row shows.
    /// </summary>
    internal void ReleasePhoto()
    {
        if (_photoReady is null)
        {
            return;
        }

        Photos.Release(Account, Address, _photoReady);
        _photoReady = null;
    }

    private void ShowPhoto(ImageSource? image)
    {
        if (image is null || _photo?.ImageSource == image)
        {
            return;
        }

        _photo = Photos.Brush(image);
        foreach (string name in (string[])[nameof(Photo), nameof(Initial), nameof(AvatarFill), nameof(PhotoId)])
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }
    }
}

/// <summary>
/// Holds one group of the list and its header: a tinted block of the Smart Inbox (Pinned or Priority), or a date
/// group.
/// </summary>
/// <remarks>
/// The list changes the items of a group in place, so the group is an observable collection. Its header values never
/// change: a group with other values has another key. The key of a date group is its label alone, so a row that
/// stays in its date group keeps its container. In the Smart Inbox each date group has Mark all as done for its own rows.
/// </remarks>
public sealed partial class ListGroup : ObservableCollection<object>
{
    /// <summary>
    /// Creates a block of the Smart Inbox.
    /// </summary>
    /// <param name="section">The section name: <c>pinned</c> or <c>priority</c>.</param>
    /// <returns>The group.</returns>
    internal static ListGroup Card(string section) => new("card:" + section, LabelFor(section), "Card_" + section, "Section_" + section, section, isCard: true);

    /// <summary>
    /// Creates a date group, such as Today.
    /// </summary>
    /// <param name="label">The label, such as <c>Today</c> or <c>November 2026</c>.</param>
    /// <param name="sweep">True when the header shows Mark all as done: in the Smart Inbox.</param>
    /// <returns>The group.</returns>
    internal static ListGroup Date(string label, bool sweep = false) =>
        new("date:" + label, label, "DateGroup_" + label, "", "", isCard: false) { SweepDate = sweep };

    private ListGroup(string key, string title, string automationId, string labelId, string section, bool isCard)
    {
        Key          = key;
        Title        = title;
        AutomationId = automationId;
        LabelId      = labelId;
        Section      = section;
        IsCard       = isCard;
    }

    /// <summary>Gets the key, which tells groups apart between loads.</summary>
    internal string Key { get; }

    /// <summary>Gets the title, such as <c>Priority</c> or <c>Yesterday</c>.</summary>
    public string Title { get; }

    /// <summary>Gets the AutomationId of the header, such as <c>Card_priority</c> or <c>DateGroup_Today</c>.</summary>
    public string AutomationId { get; }

    /// <summary>Gets the AutomationId of the header text of a block, such as <c>Section_priority</c>.</summary>
    public string LabelId { get; }

    /// <summary>Gets the AutomationId of the header icon of a block, such as <c>SectionIcon_priority</c>. The icon is in
    /// the raw view only, as decoration.</summary>
    public string IconId => "SectionIcon_" + Section;

    /// <summary>Gets the section of a block, else an empty string.</summary>
    public string Section { get; }

    /// <summary>Gets whether the group is a tinted block of the Smart Inbox.</summary>
    public bool IsCard { get; }

    /// <summary>Gets whether the group is a date group.</summary>
    public bool IsDate => !IsCard;

    /// <summary>Gets whether the block is Pinned.</summary>
    public bool IsPinned => IsCard && Section == "pinned";

    /// <summary>Gets whether the block is Priority.</summary>
    public bool IsPriority => IsCard && Section == "priority";

    /// <summary>Gets whether the header shows Sweep: Priority, and the date groups of the Smart Inbox.</summary>
    public bool CanSweep => IsCard ? Section == "priority" : SweepDate;

    /// <summary>
    /// Gets the text that a screen reader says for Sweep, such as <c>Sweep Priority: mark all as done</c> or
    /// <c>Mark all as done: Today</c>.
    /// </summary>
    public string SweepName => IsCard ? $"Sweep {LabelFor(Section)}: mark all as done" : $"Mark all as done: {Title}";

    /// <summary>Gets the AutomationId of Sweep, such as <c>CardSweep_priority</c> or <c>Sweep_Today</c>.</summary>
    public string SweepId => IsCard ? "CardSweep_" + Section : "Sweep_" + Title;

    // True for a date group with Mark all as done.
    private bool SweepDate { get; init; }

    /// <summary>
    /// Gives the name of a section for people.
    /// </summary>
    /// <param name="section">The section name of the core.</param>
    /// <returns>The name, such as "Notifications".</returns>
    internal static string LabelFor(string section) => section switch
    {
        "pinned"        => "Pinned",
        "priority"      => "Priority",
        "people"        => "People",
        "notifications" => "Notifications",
        "newsletters"   => "Newsletters",
        _               => section,
    };

    /// <summary>
    /// Gives the date group of a date in the culture of Windows. See <see cref="DateBuckets.Label"/>.
    /// </summary>
    /// <param name="date">The local date of the row.</param>
    /// <param name="today">The local date today.</param>
    /// <returns>The label.</returns>
    internal static string DateLabel(DateTime date, DateTime today) => DateBuckets.Label(date, today, CultureInfo.CurrentCulture);
}

/// <summary>
/// Picks the template of a list item: a thread row or the row of a bundle.
/// </summary>
public sealed partial class ListItemTemplateSelector : DataTemplateSelector
{

    /// <summary>Gets or sets the template of a <see cref="SummaryItem"/>.</summary>
    public DataTemplate? RowTemplate { get; set; }

    /// <summary>Gets or sets the template of a <see cref="SummaryItem"/> in the split view.</summary>
    public DataTemplate? SplitRowTemplate { get; set; }

    /// <summary>Gets or sets the template of a <see cref="BundleItem"/>.</summary>
    public DataTemplate? BundleTemplate { get; set; }

    /// <summary>Gets or sets whether the list is in the split view, where rows have three lines.</summary>
    public bool Split { get; set; }

    /// <inheritdoc/>
    protected override DataTemplate? SelectTemplateCore(object item) => item switch
    {
        BundleItem => BundleTemplate,
        _          => Split ? SplitRowTemplate : RowTemplate,
    };

    /// <inheritdoc/>
    protected override DataTemplate? SelectTemplateCore(object item, DependencyObject container) => SelectTemplateCore(item);
}
