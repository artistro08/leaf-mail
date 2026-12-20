# Leaf Mail v3 — Design

## Intent

The user lives in Mail v2 with two Gmail accounts and wants it to feel like Inbox by Gmail as Spark does it: calmer, card-based, keyboard-driven, with real faces next to mail. The app is renamed **Leaf Mail**. The first-click bug (a click on a row does not open it the first time) is fixed separately before this work starts.

Research on how Spark does each item: `.superpowers/sdd/spark-v3-research.md` (static analysis of Spark Desktop).

## Decisions (made with the user, 2026-12-11)

- **Name:** Leaf Mail. The icon stays as it is. The user renames the repo folder later.
- **Layout:** the mail content sits in an "island" (a rounded, raised surface like D:\messages), with the sidebar outside it.
- **Title bar:** ☰, app name, and a **search box in the center**. Searching opens a Search results view.
- **Island top bar:** the view title on the left. On the right, action buttons that change with context: with no thread open, Compose and the view toggle. With a thread open: Reply, Reply all, Forward, Done, Pin, Snooze, Trash, Report spam / Not spam, More. These replace the action rows in the reader header and the list's compose button.
- **Two views, toggled from the island top bar:**
  - **Split:** list plus reader, as today.
  - **List (Inbox by Gmail):** cards with no reader pane. Clicking a conversation **expands it in place inside the list** (choice A); Esc or clicking its header collapses it.
- **Cards in list mode (Smart Inbox):** Pinned, Priority, People, Notifications, Newsletters. Notifications and Newsletters are bundles: collapsed to the newest 3 rows plus "Show all (N)". Each card except Pinned has a **Sweep** button (Ctrl+Shift+E sweeps the card holding the focused row) that marks that card's threads Done, with an undo toast. There is no inbox-wide sweep. Other views group rows by date: Today, Yesterday, This Week, Last Week, Month Year, Year. *(Builder's call, user to check: split view's list uses the same cards, bundles and date groups, so both modes share one list template.)*
- **Categories** stay as the app computes them today (on the PC). Spark's server categorizer is not copied.
- **Gatekeeper strip:** shown only while Gatekeeper is on (the existing switch; its default does not change). New senders show in a strip at the top of Smart Inbox (both views) with Accept, Accept and open, Block, plus Accept all / Block all and an undo toast. The New Senders sidebar item stays.
- **Command bar:** Ctrl+K opens it at the top center. Case-insensitive "contains" match on the command name, then on aliases (e.g. "star" finds Pin); commands the user runs most rank first (use counts are stored). Sub-pickers: Move to (label), Snooze (typed dates such as "tomorrow", "fri 9am", "in 2 hours"), sender actions, Go to view, Switch account, Toggle view.
- **Keyboard shortcuts:** the real Gmail set is the default and only set. See "Shortcuts". `?` shows the list. Shortcuts are off while typing in a text field.
- **Thread view:** opens scrolled to the newest message. Reply / Reply all / Forward buttons sit at the bottom of the thread. Replying opens an **inline reply box at the bottom of the same thread**, not a new view. New mail (Compose) still opens the full compose pane.
- **HTML sizing:** email content behaves like a web page in a browser: CSS pixels map 1:1 to the app's pixels at the current display scale, text and images never shrink when the window narrows, and content wider than the pane scrolls sideways.
- **Plain-text emails** use the app font, the theme's text color and the island background, in light and dark mode. HTML emails keep their own colors.
- **Images by default:** remote images load automatically in every view, except for threads that are in New Senders, Spam, Trash, carry the "Blocked" label, or come from a blocked sender; those keep "Show images". The rule follows the thread, not the view it was opened from. *(Builder's call, user to check.)*
- **Account colors:** each account card in Settings has a palette of 10 colors. The color is the **ring around the sender avatar** on each row (replacing the dot; shown when 2+ accounts) and the ring around the account's own avatar.
- **Account avatars:** the account's Google profile photo, with its color ring, in the sidebar and Settings.
- **All accounts** in the sidebar must work (it does nothing today).
- **Google sign-in (OAuth), app-wide (user, 2026-12-11):** "oauth should be agnostic, contacts does depend on it, but if we use oauth, we could login with gmail without an app password." The OAuth client (Client ID + secret of the user's own Google Cloud Desktop client) is configured once for the app in Settings → **Google sign-in**, not per account. With it configured:
  - **Add account** offers **Sign in with Google** (browser, loopback + PKCE) next to the app-password form. Scopes: `https://mail.google.com/`, contacts, other contacts, profile, email. IMAP and SMTP authenticate with SASL XOAUTH2 using an access token refreshed from the stored refresh token. No app password is needed or stored.
  - Contacts and photos turn on automatically for Google-signed-in accounts (same token).
  - Existing app-password accounts keep working unchanged. Their account row offers **Sign in with Google**, which upgrades the account to OAuth for mail and contacts and then deletes the app password.
  - A revoked or expired refresh token on an OAuth account puts the account in a **Reconnect** state (mail for that account stops until the user signs in again; other accounts are unaffected).
  - Without an OAuth client configured, everything works with app passwords and only logos show.
- **Contacts and photos (Google sign-in):** (superseded in part by the line above: the client config is app-wide, and the connect flow is the Google sign-in) Settings has a **Google contacts** section where the user pastes the Client ID and Client secret of their own Google Cloud OAuth client (stored in Credential Manager). Each account card gets **Connect contacts**: a browser sign-in (loopback redirect + PKCE) asking read-only scopes for contacts, other contacts and the profile. The refresh token is stored in Credential Manager. Contacts sync about once a day; photos are cached on disk per account. Contacts give: sender photos and names, the account's own photo, and To/Cc autocomplete in compose. The README explains how to create the OAuth client. Without it, everything works and only logos show.
- **Sender logos (always on, no switch):** for senders without a contact photo: BIMI logo (DNS lookup through Google's DNS-over-HTTPS), Gravatar, then the site icon; else initials. Results are cached on disk.
- **Notifications:** a Windows notification for each new incoming message that lands in Smart Inbox, including a reply that brings a Done thread back (not New Senders, Spam, Blocked, Done). No notifications for a snoozed thread waking up or for mail from an account's first sync. Several at once collapse into one "N new emails" notification. *(Builder's call, user to check.)* Clicking opens the conversation. Buttons: Done, Mark as read. One switch in Settings turns them off.
- **Background and tray:** Settings → Background: "Run in background" (default on: closing the window hides it and the app keeps syncing and notifying), "Start with Windows" (default off; starts hidden), "Show tray icon" (default on). With the tray icon hidden, launching Leaf Mail again shows the window (single instance). Tray menu: Open, New email, Settings, Exit.
- **Undo:** every list action (Done, Trash, Report spam / Not spam, Snooze, Pin, Move to, Sweep, Gatekeeper accept/block) shows an undo toast for 5 seconds. The local change applies at once; the server change waits until the toast closes, so Undo just drops the queued change and restores the local rows. *(Builder's call.)*
- **Spacing:** see "Spacing" under List look.

## List look (user feedback, 2026-12-11)

The list must look like Spark's (reference: `.superpowers/sdd/2026-12-11-leaf-mail-v3/spark-target-list.png`). This replaces the card look from Task 4:

- **Header:** small bold view title (e.g. "Smart Inbox") with a one-line subtitle under it; icon-only buttons at the top right (view toggle, Compose). Generous outer padding.
- **New senders:** a small "New senders N ›" label, then horizontal cards (avatar, name, address, envelope + subject, an accent **Accept** and a plain **Block** button). Accept all / Block all sit in a ⋯ menu at the right of that row.
- **Pinned** and **Priority:** each a tinted, rounded block with an icon + colored label (Priority amber with ⚡), rows inside.
- **People:** plain rows under small gray date headers (Today, Yesterday, This Week…), no boxes.
- **Rows:** full width, dense, two lines. Line 1: sender (bold when unread), message-count badge, attachment icon, subject (bold), time at the far right. Line 2: snippet across the full width. Unread dot left of the avatar; avatar has the account color ring. Selected row: rounded accent-tinted highlight.
- **Notifications** and **Newsletters:** one row each: a category icon, "Notifications 12", and a line of sender chips (logo/initial + name + count) with a › chevron; clicking it opens the bundle (in place in list mode).
- **Split view** uses Spark's narrow three-line cell (sender + time / subject / snippet) and a draggable splitter (list 362–464, reader at least 590, width saved).
- **Spacing:** see "Spacing" below (WinUI metrics, Spark as inspiration).

### Colors (user, 2026-12-11)

Colors follow WinUI system theme resources, not Spark's hex values, in light, dark and high contrast. Account rings and avatar fills keep their palette.

| Element | WinUI resource |
|---|---|
| List / island background | `LayerFillColorDefaultBrush` (as today) |
| Sidebar rail background | `SolidBackgroundFillColorBaseBrush` |
| Rail item, active | `AccentFillColorDefaultBrush`, icon `TextOnAccentFillColorPrimaryBrush` |
| Rail item, hover | `SubtleFillColorSecondaryBrush` |
| Sender, subject | `TextFillColorPrimaryBrush` |
| Snippet, date headers, subtitle | `TextFillColorSecondaryBrush` |
| Time, counts | `TextFillColorTertiaryBrush` |
| Unread dot | `AccentFillColorDefaultBrush` |
| Row hover | `SubtleFillColorSecondaryBrush`; inside Pinned/Priority a darker shade of the block tint |
| Row selected / open | `SystemAccentColor` at low opacity (ListViewItemBackgroundSelected* overrides); WinUI default in high contrast |
| Count badge | `ControlFillColorSecondaryBrush` (dark), `ControlStrongStrokeColorDisabledBrush` (light) |
| Priority block | background `SystemFillColorCautionBackgroundBrush`, label + icon `SystemFillColorCautionBrush`, divider `DividerStrokeColorDefaultBrush` |
| Pinned block | background `SystemFillColorAttentionBackgroundBrush` (dark), `SystemAccentColor` at 0.08 (light); label `AccentTextFillColorPrimaryBrush` |
| Notifications / Newsletters icon circle | `SystemFillColorSuccessBackgroundBrush` / `SystemFillColorCautionBackgroundBrush` with the matching foreground |
| New-sender cards | `CardBackgroundFillColorDefaultBrush`, stroke `CardStrokeColorDefaultBrush` |
| Accept / Block | `AccentButtonStyle` / default button style, pill shape |

### Native controls (user, 2026-12-11)

Use native WinUI 2.8 controls and their default styles first (NavigationView for the sidebar rail — `PaneDisplayMode=LeftCompact` with its expand/collapse; ListView/ListViewItem for rows and selection; Button / `AccentButtonStyle`; DropDownButton / MenuFlyout for ⋯; PersonPicture for avatars; InfoBadge for counts; Expander where a bundle opens; ProgressRing; TeachingTip/InfoBar for notices). Write custom XAML templates or controls only where no native control or lightweight styling (theme resource overrides, `ListViewItem` resource keys) can produce the Spark layout, and say why in a one-line comment.

### Spacing (user, 2026-12-11)

Not a token scale copied from Spark. A breathable layout that follows WinUI's own spacing and control metrics, with Spark as the inspiration for structure and density:

- Start from WinUI defaults: native control sizes and paddings as shipped (ListViewItem, Button, NavigationView, PersonPicture, InfoBadge), the 4-epx grid, and Fluent's layout guidance (content margins that grow with window width; 8 between related controls; 12–16 inside cards and around groups; 24–36 between sections; text styles from the WinUI type ramp — Caption, Body, BodyStrong, Subtitle).
- Take from Spark: what sits where (header, new-sender cards row, tinted Priority/Pinned blocks, plain date headers, two-line full-width rows, bundle rows with sender chips, compact icon rail, split widths), and the feel of its density. `spark-list-layout.md` is reference for proportions, not values to copy.
- Every screen gets the same treatment (list, header, cards, sidebar, reader, compose, Settings): consistent margins and alignment lines, nothing cramped, nothing floating. Judge it from screenshots at 1280×820 and at a wide window, light and dark, side by side with the Spark reference.

## Shortcuts (Gmail set)

| Key | Action |
|---|---|
| `j` / `k` | next / previous conversation |
| `n` / `p` | next / previous message in an open thread |
| `o`, Enter | open / expand |
| `u`, Esc | back to the list / collapse |
| `e` | Done |
| `#` | Trash |
| `!` | Report spam |
| `s` | Pin |
| `b` | Snooze |
| `r` / `a` / `f` | reply / reply all / forward (inline) |
| `c` | compose |
| `/` | search |
| `x` | select |
| `Shift+i` / `Shift+u` | mark read / unread |
| `z` | undo the last action (while its toast shows) |
| `g` then `i` / `s` / `t` / `d` / `n` | go to Inbox / Pinned / Sent / Done / New Senders |
| `?` | shortcut list |
| Ctrl+K | command bar |
| Ctrl+Shift+E | sweep card |
| Ctrl+Enter | send |

## Approaches

1. **Extend the current app (chosen).** Keep the Rust core, Blitz renderer, WinUI 2.8 islands and the Messages-based resizing. List mode reuses the reader's message view inside the expanded card.
2. **Move to WinUI 3 / WebView2.** Undoes the user's earlier choices (WinUI 2.8, Rust renderer).
3. **A separate list-mode window or control tree.** Duplicates the reader and compose code.

## Behavior notes

- **Move to** a label works as Gmail's Move: add the label and take the thread out of the Inbox.
- **Connect contacts** checks that the Google account picked in the browser is the mail account; otherwise it refuses with a message.
- **README** tells the user to set the OAuth consent screen to "In production" (Testing tokens expire after 7 days), to add themselves as a user, to enable the Gmail API and People API, and that Google shows an "unverified app" screen for the `https://mail.google.com/` scope, which is expected for a personal client.

- **Data and names:** window title, About, tray, notifications and the exe show "Leaf Mail". The data folder (`%LOCALAPPDATA%\Mail`) and Credential Manager service name stay as they are, so no second data move happens (builder's call; documented in the README).
- **Network for photos:** OAuth and People API calls go to Google with the user's own token; logo lookups send sender domains (and Gravatar's hashed address) to Google DNS, Gravatar and the icon service. The README says so.
- **Single instance:** a second launch activates the running window.

## Non-goals

No calendar. No server-side categorization. No shortcut editor or other shortcut sets. No AI replies. No pop-out reply window. No per-account notification settings. No new icon.

## Left to the builder

The exact card visuals and animation, the island corner radius and shadow (match Messages), the command list beyond those named, the toast technology (must work unpackaged), the HTTP client crate for OAuth/People API, cache sizes and expiry, palette colors.
