namespace Mail.App.Views;

/// <summary>
/// The left edges of a page in the island: the list, a group page and a thread page, in its pane.
/// </summary>
/// <remarks>
/// The boxes and the headers start on <see cref="Box"/>, 16 px in, the same room as on the right: the rows,
/// the Pinned and Priority blocks, the new-sender cards, the message cards and the subject of the split view. The rows
/// keep 8 px inside their highlight, then the 8 px unread dot and 4 px to the avatar, so the list content starts 20 px
/// into its boxes, on <see cref="Avatar"/>: the icon of the page title, its subtitle, "New senders", the date labels, the
/// block header icons and the avatars of the rows, and the avatar and the text of a message card (a padding of 19 and
/// the 1 px border, MessageView), so the reader lines up with the list. Back is at the top left of the mail area
/// of the island (PageBackButtonStyle in App.xaml), at the same spot on every page, with its arrow on
/// the left edge of the boxes (<see cref="BackLeft"/>) and <see cref="BarTop"/> from the top; the title or the
/// subject after it starts on <see cref="AfterBack"/>. Every
/// page title sits at the Smart Inbox position (<see cref="TitleTop"/>), and Back is centered on its first line.
/// </remarks>
internal static class PageEdge
{
    /// <summary>
    /// The space from the left edge of the island to the boxes and the headers, in effective pixels.
    /// </summary>
    public const double Box = 16;

    /// <summary>
    /// The one left edge of the list: the icon of the page title, its subtitle, the date labels, the Pinned and Priority
    /// header icons, the avatars (ring edge) and group icons of the rows, and the avatars and text of the message
    /// cards, in effective pixels. It is 20 into the row highlight: an 8 inset, the 8 px unread dot and a 4 gap.
    /// </summary>
    public const double Avatar = Box + 20;

    /// <summary>
    /// The space from the left edge of the island to the title of a page with Back, in effective pixels: Back starts on
    /// the left edge of the row highlights (<see cref="BackLeft"/>) and the icon of the title, or the
    /// subject, starts 8 after its 32 px button.
    /// </summary>
    public const double AfterBack = BackLeft + 32 + 8;

    /// <summary>
    /// The space from the left edge of the island to Back, in effective pixels: the left edge of the row highlights and
    /// the message cards (<see cref="Box"/>), so the button lines up with the boxes under it (PageBackButtonStyle).
    /// </summary>
    public const double BackLeft = Box;

    /// <summary>
    /// The space from the top of the island to the page title and to the subject of the reader, in effective pixels
    ///: the list header is 11 under the top and its title 4 in.
    /// </summary>
    public const double TitleTop = 15;

    /// <summary>
    /// The space from the top of the island to Back and to the action buttons of the window, on every page, in
    /// effective pixels. The title and the subject (<see cref="TitleTop"/>) are centered on them.
    /// </summary>
    public const double BarTop = 9;
}
