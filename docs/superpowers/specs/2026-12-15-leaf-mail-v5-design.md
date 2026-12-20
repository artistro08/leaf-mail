# Leaf Mail v5 — Design

## Intent

v4 shipped on 2026-12-15. v5 is the user's next round of 23 refinements, written while v4 was being finished. Most of them are polish: the title bar shows where you are, list rows and thread messages line up, messages and the compose window stand out from the background, focus rings show only for the keyboard, and links show the hand cursor. The rest change how Leaf Mail works: the Delete key deletes and the next email opens, arrow keys always reach the list, quoted text rolls up and down in compose, the command palette becomes Leaf Calendar's command menu, a notification goes away once the mail is read in Gmail, and a new sender's mail can be previewed before you accept them.

Source of truth: `.superpowers/sdd/2026-12-15-leaf-mail-v5/user-request.md` (the user's 23 items verbatim, and rulings R1–R28 under "Controller rulings"). The rulings are decisions. This spec turns them into behavior. Standing v3 and v4 rulings still hold (Spark structure, WinUI colors and spacing, native controls first, no commits, Debug credential names, the v4 ledger in `.superpowers/sdd/2026-12-12-leaf-mail-v4/progress.md`).

Copy marked **(new copy)** is new UI text for the user to approve in the final report. Copy marked **(user's words)** is taken verbatim from the request. Existing strings stay verbatim.

References: Spark — `.superpowers/sdd/spark-v3-research.md`. Leaf Calendar's command menu — `D:/leaf-calendar/src/LeafCalendar.App/Views/CommandMenu.xaml(.cs)`, `Views/CalendarPage.Navigate.cs` (`OpenCommandMenu`, `PlaceCommandAnchor`), `LeafCalendar.Core/Search/CommandCatalog.cs` (`Match`), `Styles/LeafTheme.xaml` (`LeafFlyoutFooterBrush`), `Controls/ShortcutLegend.cs`, `Styles/KeyVisual.xaml`.

## Requests → rulings → what v4 already does → section

| # | Request (short) | Ruling | v4 state (checked in code) | Section |
|---|---|---|---|---|
| 1 | Header check to the right, text "Mark all as done" | R1 | Date header check ring is left of the label, icon only | List chrome |
| 2 | Remove the app icon and name | R2 | Title bar shows icon + "Leaf Mail" | Title bar |
| 3 | Groups line up with the avatars | R3 | Bundle icon is 32 px, the ringed avatar 40 px: edges 4 px apart | List chrome |
| 4 | View name in the title bar | R4 | View name is in the island's top bar | Title bar |
| 5 | Collapsed messages' avatars line up with the open one | R5 | Collapsed 24 px at x = 13, open 36 px at x = 0 | Reader layout |
| 6 | Quote rolled up under "…" | R6 | Done for replies; forwards put the whole message in the body; a reopened draft shows the quote expanded | Compose |
| 7 | Arrow keys select mail whenever the window has focus | R7 | Arrows work only while a list row has focus; with no XAML focus nothing maps them | Keyboard |
| 8 | Focus rings everywhere | R8 | 7 `Focus(FocusState.Keyboard)` calls after mouse actions | Focus visuals |
| 9 | Message bodies need a border | R9 | Open messages sit on the island with no card; plain text has no paper | Reader layout |
| 10 | Header check sometimes stays | R10 | Opacity set by hand on enter/exit; any focus state keeps it; recycled headers keep it | List chrome |
| 11 | Compose needs a clear border | R11 | Dock border is `SurfaceStrokeColorFlyoutBrush` (near invisible in dark) | Compose |
| 12 | Roll the quote back up | R12 | Expanding merges the quote into the body for good | Compose |
| 13 | Open the next email after delete | R13 | Split view does; a list-mode thread page goes Back | Keyboard and delete |
| 14 | Delete button should delete | R14 | The Delete key has no mapping; tests press buttons through UIA Invoke, which skips hit testing | Keyboard and delete |
| 15 | Pinned items show no pin | R15 | Pin mark exists in both row templates; cause to be reproduced | List chrome |
| 16 | Expander chevron has its own hover | R16 | Stock `muxc:Expander` chevron button | Focus and pointer polish |
| 17 | Command palette like Leaf Calendar | R17 | 420 px flyout, plain list, no sections or footer | Command menu |
| 18 | Top spacing on the email page; scroll line gap; more room on the main page | R18 | Top bar 12 above / 8 below; subject margin 8/12; list bottom padding 16 | Reader layout |
| 19 | No selection pill on list rows | R19 | Stock ListViewItem selection indicator shows | List chrome |
| 20 | Bundle sweep on the left on hover, keep the chevron | R20 | Sweep replaces the chevron | List chrome |
| 21 | Links show the hand cursor | R21 | XAML Islands show no hand; the mail canvas never hit-tests on move | Focus and pointer polish |
| 22 | Toast goes away when read in Gmail | R22 | Toasts tagged (thread, account) but never removed | Notifications |
| 23 | Preview a new sender's mail before accepting | R23 | Card subject = Accept and open; New Senders rows open and mark read | Gatekeeper preview |

## Title bar (R2, R4)

- The main window's title bar loses the app icon (`TitleBar.Icon`) and the "Leaf Mail" text. Left to right: ☰, Back (when shown), then the **page title** in the place where the app name was, then the drag area. The search box stays centered. The window's own text (taskbar, Alt+Tab, Task Manager) stays "Leaf Mail".
- Page title: `BodyStrongTextBlockStyle`, then after a 8 epx gap the scope in `CaptionTextBlockStyle`, `TextFillColorSecondaryBrush`, both on one line, baseline-aligned, trimmed with an ellipsis before the search box (the title trims last). While the window is inactive both dim like ☰.
- What it says:
  - A view or label: its name ("Smart Inbox", "Pinned", "Snoozed", "Drafts", "Sent", "Done", "Spam", "Trash", the label name).
  - A bundle page: "Notifications" / "Newsletters". New Senders: "New Senders". Search: "Search". Settings: "Settings".
  - A Thread page: the title of the list page it came from (a breadcrumb, as Spark keeps the folder name over an open email). A thread opened from a notification shows "Smart Inbox".
  - The scope: "All accounts" or the address (the existing `_scopeText` rule). Settings shows no scope.
- The text keeps the AutomationIds `TopBar.Title` and `TopBar.Subtitle` (they move to the title bar), so existing tests keep their meaning on list pages.
- The island's top-bar heading (`TopBarHeading`) is removed. The island's top row keeps only the actions on the right (Compose; the thread actions).
- Thread pages: the subject shows at the top of the reader as split view shows it today (`ReaderSubject`, `SubtitleTextBlockStyle`), with the account address under it in `CaptionTextBlockStyle` secondary (new AutomationId `ReaderAccount`). Tests that read the subject from `TopBar.Title` on a Thread page read `ReaderSubject` instead.
- The pop-out compose window keeps its own title (the subject), now without the icon. The sign-in page shows no title text.

## List chrome (R1, R3, R10, R15, R19, R20)

### Header "Mark all as done" (R1, R10)

- Date headers ("Today", "Yesterday", …) and the Priority block header get one sweep control at the **right end** of the header: a subtle button (transparent until hover, 28 epx high, `Padding 8,0`) with the check-ring glyph `E930` (12 px) and the text "Mark all as done" **(user's words)** in `CaptionTextBlockStyle`, 6 epx apart. The left-side check ring of the date header and the icon-only Sweep of the block header are removed. AutomationIds stay `{SweepId}`; the accessible name stays `SweepName`. The tooltip is removed (the text says it).
- It shows while the pointer is on the header, and while it has **keyboard** focus. It is hidden otherwise.
- **Never stuck (R10).** Root causes in v4: `OnHeaderSweepFocus` and `ShowHeaderSweep` keep it visible for any focus state other than Unfocused, so a mouse click leaves it showing; header containers are recycled with `Opacity = 1` set by hand; `PointerExited` is lost when the list scrolls or reloads under a still pointer (rows were hardened with `PointerMoved` in v4, headers were not). Fix: one field holds the hovered header; it is set on `PointerEntered`/`PointerMoved` (inside bounds) and cleared on `PointerExited`, `PointerCanceled`, `PointerCaptureLost`, any list `ViewChanged`, any reload, and when a header container is recycled. Only that header (or the one whose sweep has `FocusState.Keyboard`) shows its control.

### Bundle rows (R3, R20)

- The category icon circle takes the avatar's outer size: 40 × 40 when account rings show, 32 × 32 when they don't, centered in the 40 epx avatar column. Its edges equal the ringed avatar's edges ±1 epx, in both row templates.
- On hover, the category icon turns into the sweep button (same circle bounds, `SubtleFillColorSecondaryBrush` fill, glyph `E930`, tooltip and name "Mark all as done" **(user's words)**). The chevron at the right stays visible on hover. The sweep is no longer at the right.

### No selection pill (R19)

- List rows show no WinUI selection indicator (the 3 × 16 accent line at the left of the selected row): `ListViewItemSelectionIndicatorVisualEnabled = False` in `MailListView` resources, as Leaf Calendar's command menu does. The selected row keeps its accent tint. The sidebar keeps its pill (Windows navigation standard).

### Pin mark (R15)

- Behavior: every pinned row shows the filled pin mark (`E841`, accent) beside its time — in the Smart Inbox Pinned block, the Pinned view, search, labels, Done — in both row templates. While the hover strip covers the time, the strip's Pin button shows the same filled pin with the name "Unpin".
- Pin state is per **thread**: a thread is pinned when any of its messages in that mailbox is starred (Gmail `\Flagged`). v4 reads the flag of the row's message only, so a reply that arrives after pinning makes the row lose its pin and fall out of the Pinned block, while the Pinned view still lists it. Spark pins conversations.
- The cause the user saw is not proven by reading. The task reproduces first (Pinned view and Smart Inbox, both modes, a pinned thread with a later unstarred reply), names the cause in its report, and fixes it against the tests below.

## Reader layout (R5, R9, R18)

### Message cards (R9)

- Every message of a thread is a card: `CardBackgroundFillColorDefaultBrush`, 1 px `CardStrokeColorDefaultBrush`, corner 8, `Padding 16`. Open and collapsed messages use the same card, so the thread reads as a stack of cards, as in Spark.
- Inside an open card: the header, the images bar, the body, the attachments, as today (spacing 10).
- HTML mail keeps its paper (the core's `paper` color) inside the card, corner 4, with **no** border of its own (the card draws the edge). Plain-text mail has no paper; it sits on the card.
- Cards are 8 epx apart (as today).

### Avatar line (R5)

- Open and collapsed messages use one avatar size: 32 × 32 (the list's avatar size), initials 12 px. The avatar's left edge is the card's content edge (card left + 1 + 16) in both states, so every avatar in a thread is on one vertical line, ±1 epx. Sender text starts 12 epx after the avatar in both states.
- Collapsed card height: 32 + 2 × 12 padding (collapsed cards use `Padding 16,12`).

### Top and bottom spacing (R18)

The user's words name three things; each gets a measurable rule:

1. **The top bar row is centered.** The island's top row is 56 epx; its buttons are centered vertically (12 above, 12 below; v4 had 12/8).
2. **The thread header is centered in its space, and the scroll line sits right under it.** On a Thread page and in the split reader, the subject block (subject, and the address on a Thread page) has 12 epx above and 12 below. The reader's scroll-edge line (`ScrollEdge.Reader`) is the bottom edge of that block, and the first card starts 12 epx under the line. Scrolling never shows a gap between the line and the header.
3. **Scroll bars run the full height.** In the reader and the list, the vertical scroll bar runs from the top edge of its scroller (the line) to the island's bottom edge, minus the island's corner radius at most (the spacing is padding inside the scroller, never a margin around it). The reader ends with 24 epx under the last element.
4. **The main page needs more room at the bottom.** The list's bottom padding goes from 16 to 64 epx, so the last row can scroll clear of the undo toast and the compose strip. The first group header keeps 16 epx above it.

## Keyboard and delete (R7, R13, R14)

### Delete (R14)

- **Root cause:** `Shortcuts.Map` maps `#` to Trash but has no case for the Delete key (`VK_DELETE`, 0x2E), so pressing Delete does nothing. The hover Delete and the top bar Trash call the same `trash` action, and the v4 tests press them only through UIA Invoke, which skips hit testing. v5 tests press them with the real mouse too.
- The Delete key = Delete (Spark's `DELETE_ACTION_HOTKEY`). Backspace stays Back (v4 R3). `#` stays.
- Delete moves the conversation to Gmail's Trash (`trash` action), with the existing undo toast "Moved to trash". In Trash and Spam it does nothing (no permanent delete).
- One word for one action: the top bar button, the row menu, the hover button and the command menu all say "Delete" (`TopBar.Trash` keeps its AutomationId; name "Delete", tooltip "Delete (Del)" **(new copy)**; menu item "Delete" **(new copy)**; command title "Delete" **(new copy)** with the aliases trash, remove, bin). The shortcut list row becomes ("Delete or #", "Delete") **(new copy)**.

### Next email after a removing action (R13)

- Split view (unchanged, tested): an action that removes the open thread from the list (Done, Delete, Snooze, Report spam, Move to label) opens the row that takes its place.
- List mode, on a Thread page: the same actions open the **next** conversation's Thread page in place (`NavStack.Replace`, as J does): the row below the removed one in the list it came from, else the row above, skipping bundle rows. With no row left, the page goes Back as v4 does. The undo toast shows over the new page; Undo brings the thread back to the list but does not reopen it.
- A Thread page that did not come from a list (a notification) keeps v4's behavior (Back).

### Arrow keys (R7)

- **Root cause:** arrow keys work only when a list row has XAML focus (the ListView handles them). After a click on the reader, the top bar, an empty area, or after the window activates with no element focused, the island gets no arrow keys at all (the window's key router sees them first and maps none).
- Up and Down move the list selection, as J and K do (`MailList.Step`), whenever the main window is active and no text field, compose field, menu, dialog, flyout or the command menu has the focus — on list pages and in split view, also while the reader has the focus. In split view the new row opens in the reader (as J/K do). The selected row gets **keyboard** focus (its ring shows: this is keyboard use).
- When a list row already has focus, the ListView keeps handling the arrows itself (no double step).
- On a list-mode Thread page Up and Down scroll the email (unchanged); J/K move between emails.
- Settings: arrows stay with Settings.

## Focus visuals and pointer polish (R8, R16, R21)

### Keyboard-only focus rings (R8)

- Rule (the Windows rule): a focus ring shows only after keyboard navigation. Leaf Mail never removes rings for keyboard users (`UseSystemFocusVisuals` stays on everywhere).
- **Root cause:** after mouse actions, Leaf Mail moves focus with `FocusState.Keyboard` (7 calls: `MailListView.RestoreFocus` ×3, `MoveSelection` ×2, `FocusList`, `MainWindow` Search) or with `Programmatic` (which XAML Islands draw as keyboard focus after a key such as Alt+Tab). Every reload after a hover action, every Back, every Thread page open and every list refresh calls one of these, so rings show after clicks.
- Fix: one input-mode flag. The window's key router sets "keyboard" for any key that is not a lone modifier; a pointer press anywhere in the window (root `PointerPressed` with handledEventsToo, and the title bar's non-client presses) sets "pointer". Every focus move that Leaf Mail makes itself goes through one helper that passes `FocusState.Keyboard` after keyboard input and `FocusState.Pointer` after pointer input. The pop-out compose window uses the same helper.
- Shortcut-driven focus (J/K, arrows, `/`, Tab) shows rings; click-driven focus (row click, hover button, Back button, mouse back button, toast click, title bar search click) never does.

### Expander chevron (R16)

- The Settings expanders' chevron has no hover, pressed or focus fill of its own; the whole header row shows the hover fill, as Windows 11 Settings does. Done with the WinUI 2.8 Expander's chevron lightweight resources (`ExpanderChevron*` background and border keys set to transparent in `SettingExpanderStyle`'s resources; the implementer checks the exact keys in the package's Expander theme resources). The chevron glyph keeps its color states.

### Hand cursor on links (R21)

- **Root cause:** in XAML Islands the system XAML does not set the cursor for `HyperlinkButton` or `Hyperlink`, and `MailCanvas` hit-tests only on tap.
- The hand cursor (`IDC_HAND`) shows over: links in HTML mail (the canvas calls the existing `render_hit` on pointer move — at most one call in flight, the newest position wins, and only after the pointer moved ≥ 2 DIP), links in plain-text mail (`RichTextBlock.GetPositionFromPoint` → the `Hyperlink` under it), and every `HyperlinkButton` in the app. It uses the existing `PointerCursor` helper (`PointerCursor.Hand`). Everywhere else the arrow stays.

## Compose (R6, R11, R12)

### Quote rolls up and down (R6, R12)

- The quote is its own text: under the body, the "…" toggle (`ComposeQuoteToggle`) shows and hides a second, borderless, multi-line text box `ComposeQuote` that holds the quote. Hidden by default.
- The toggle stays visible as long as there is a quote. Hidden quote: glyph `E712`, name and tooltip "Show quoted text" (existing). Shown quote: same glyph, name and tooltip "Hide quoted text" **(new copy)**. Clicking it again rolls the quote back up (R12). The quote keeps any edits while hidden.
- Send and draft save always send the quote text as it is in the quote box, after the body and the signature (v4 ruling: signature between the new text and the quote). The app sends `quote: <quote box text>, quote_shown: false`, so the core's existing `full_body` rule appends it; no core change for send.
- **Forwards (R6 gap):** the forwarded message ("---------- Forwarded message ----------" block) also goes under "…". The core's prefill returns it in `quote` and an empty body, like a reply.
- **Reopened drafts (R6 gap):** `draft_open` splits a trailing quote off the body again: when the stored body ends with a blank line plus the quote that `prefill` builds for the draft's source message (reply or forward), it returns that part as `quote` and the rest as `body`. Otherwise (no source, or the user edited the quote) the body stays whole and no toggle shows, as in v4.
- Pop-out keeps the quote, its edits and whether it is shown (the existing `ComposeState.Quote` / `QuoteShown`).

### A border you can see (R11)

- The docked pane's border becomes 1 px `SurfaceStrokeColorDefaultBrush` (the stroke Windows uses for surfaces; v4 used the flyout stroke, which is about 6 % alpha). The surface stays `SolidBackgroundFillColorTertiaryBrush`, corner 8, with its shadow. The minimized strip uses the same border.
- The implementer checks the screenshots in light and dark: the pane's edge must be visible against both the list and the reader. If the `ThemeShadow` does not render in XAML Islands, the border is the separation (no custom shadow).

## Command menu (R17)

Leaf Mail's command bar becomes a copy of Leaf Calendar's command menu, mapped to WinUI 2.8 and Leaf Mail's commands. Name in the UI stays "Command bar" where it already shows (the shortcut list row "Ctrl+K", "Command bar").

### Look (copied values)

| Piece | Leaf Calendar | Leaf Mail |
|---|---|---|
| Host | `Flyout`, presenter padding 0, corner 8, `MaxWidth` ∞, no horizontal scroll, `AreOpenCloseAnimationsEnabled = false` | same |
| Width | 640 | 640 |
| Place | an invisible 640 × 1 anchor at the window's horizontal center; top = max(8, (window height − (56 + 1 + 416 + 40)) / 2); results capped at max(96, height − top − 8 − 96); re-placed on every resize | same, anchored in `RootGrid` |
| Backdrop | `SmokeFillColorDefaultBrush` over the whole window (title bar too), shown and hidden at once with the menu | same, AutomationId `CommandBar.Dim` |
| Search row | `Padding 24,12,16,12`; a 28 wide glyph column with `E721` 16 px `TextFillColorSecondaryBrush`; borderless transparent `TextBox`, `Margin 2,0,0,0`, `MinHeight 32`, font 16, placeholder `TextFillColorTertiaryBrush`, no focus underline | same; placeholder stays "Type a command" (existing) |
| Mode chip | in place of the glyph: `AccentFillColorDefaultBrush`, corner 4, `Padding 8,4`, glyph 12 + text 12 on accent, 8 apart | used by the Snooze and Move to pickers |
| Divider | 1 px `DividerStrokeColorDefaultBrush` | same |
| Empty state | `Padding 24,24,24,8`, spacing 8: `E721` 24 px tertiary, caption text secondary, centered | same; text "No commands match." (existing) or the picker's existing note |
| Results | `ScrollViewer MaxHeight 416` around a non-scrolling `ListView`, `Padding 8`; no item transitions; `ListViewItemSelectionIndicatorVisualEnabled = False`; items `CornerRadius = ControlCornerRadius`, `AllowFocusOnInteraction = False`, stretch | same |
| Rows | 44 high: 28 glyph column (`FontIcon` 20 px secondary), 12 gap, title (one line, trimmed; an optional detail after an em space in secondary), key caps on the right | same; the detail is the snooze time on Snooze rows |
| Section headers | 28 high (first) or 40 (after a section), caption secondary, bottom-aligned with 4 under; not clickable, not focusable | same |
| Fit | the list is cut after the last whole row that fits; with no rows the scroller collapses | same |
| Key caps | each key on its own cap: `CardBackgroundFillColorSecondaryBrush`, 1 px `CardStrokeColorDefaultBrush`, corner 4, `Padding 8,2`, font 12, `MinWidth 24`, 4 apart; words between keys ("then") as secondary text; Enter drawn as a glyph | a `Border` + `TextBlock` per cap (native, no ported `KeyVisual`); Enter cap glyph `E751`; "g i" → G, "then", I; "Shift+I" → Shift, I |
| Footer | `MinHeight 40`, `Padding 24,4,8,4`, `LeafFlyoutFooterBrush` (#0F000000 light, #33000000 dark, `SystemColorWindowColor` high contrast), 1 px top divider; left: the selected row's kind; right: the verb + Enter cap | same; new brush `FlyoutFooterBrush` in `App.xaml` with those three values |

### Sections and rows

- Order: **Conversation** (the thread commands, when a thread is selected or open, in v4's order), **Go to** (views, labels, New Senders, then accounts), **General** (New message, Search, Undo when offered, Toggle view, Sweep cards, Keyboard shortcuts) **(new copy for the three headers)**. A section with no rows has no header.
- Each row: the command's glyph, its title (existing titles; Trash becomes "Delete"), its keys from `Shortcuts.KeysOf` as caps.
- Footer kind and verb **(new copy)**: Conversation and General rows — "Action", "Run"; Go to rows — "Go to", "Go"; the search row — "Search", "Search"; Snooze picker rows — "Snooze", "Snooze"; Move to picker rows — "Label", "Move". The footer hides when no row is selected (except in a picker mode, as Leaf Calendar's date mode).

### Behavior

- Opens with Ctrl+K (unchanged), not over Settings, not while a dialog is open. Focus goes to the box; the box is empty; the first row is selected.
- **Filter** (Leaf Calendar's `CommandCatalog.Match`): split the text into words; for each word a row scores 3 when its title starts with it, 2 when a word of the title does, 1 when the title contains it or an alias starts with it; a word that scores 0 drops the row. Rows keep their sections; inside a section they sort by total score, then by how often they ran (the existing `command_use` counts, Spark's ranking), then by catalog order. With an empty box, the order inside a section is by use count, then catalog order.
- **Nothing matches:** the empty state shows "No commands match." and one row is offered: `Search mail for “<typed text>”` **(new copy)** (glyph `E721`), which runs the search (the title bar search with that text), as Leaf Calendar offers "Create event “…”".
- **Keys:** Up/Down move the selection, skipping headers, and stop at the ends (no wrap); moving to the first row scrolls to the top so its header shows; the selected row scrolls into view. Enter runs the selected row — on key **up** after a fresh key down, as v4 does (keeps v3's fix: the Enter character never reaches the control that gets focus back). Esc closes. A click on a row runs it.
- **Selection survives refreshes:** when the rows change, the selected row stays selected if it is still listed; else the first row.
- **Pickers:** Snooze and Move to stay in the menu: the mode chip shows the picker's glyph and name ("Snooze", "Move to" **(new copy)**), the placeholder becomes the picker's existing text, and the rows are the picker's (presets with their times; labels). The typed-date row of Snooze stays first. Backspace on the empty box leaves the picker for the full command list (Leaf Calendar's Backspace rule).
- **Close:** after Esc, a run, or a click outside, the backdrop hides at once, focus returns to where it was before the menu opened (pointer or keyboard focus state as it was), then the command runs (v4 order).
- AutomationIds: kept `CommandBar`, `CommandBar.Input`, `CommandBar.List`, `CommandBar.Message`, `Command_<id>`; new `CommandBar.Dim`, `CommandBar.Footer`, `CommandBar.FooterKind`, `CommandBar.FooterVerb`, `CommandBar.ModeChip`, `CommandHeader_<conversation|go-to|general>`, `Command_SearchMail`.

## Notifications cleared (R22)

- A Windows notification for a thread is removed from Action Center (and from the screen if it still shows) when that thread no longer has unread mail in the inbox: read, archived, deleted, reported as spam, or snoozed — in Gmail or any other client (seen by sync), or in Leaf Mail itself.
- Today each thread toast is shown with `Tag = <thread id>` and `Group = <account number>` (`Notifier.Show`). Removal uses the same pair: `AppNotificationManager.Default.RemoveByTagAndGroupAsync(tag, group)` (the Windows App SDK call over the same `ToastNotificationHistory`; Leaf Mail uses `AppNotificationManager`, so it uses its remove call).
- Core: before and after a sync applies its changes, and before and after a local action, the account computes the set of threads with an unread message in the inbox (Smart Inbox scope: not Spam, not snoozed, not drafts). Threads in "before" but not in "after" go out in one new event `{"event": "mail_cleared", "account": n, "thread_ids": [..]}`. Nothing is sent when the set is empty. The first sync of an account sends none.
- App: `Notifier` removes each `(thread id, account)` toast. The summary toast ("N new emails", tag/group `summary`) names no thread and is left alone (ponytail: no per-thread tracking for the summary; add it if the user asks).
- Test runs: removals go to `notifications-removed.jsonl` (`{"tag": "...", "group": "..."}` per line) instead of the real history.

## Gatekeeper preview (R23)

- A click anywhere on a New Senders card in the Gatekeeper strip, or on a row of the New Senders page, opens a **preview** of that sender's newest mail. The card's subject button stops being "Accept and open" and is part of the card's click area; the Accept and Block pills keep their behavior. "Accept and open" (existing tooltip text) moves to a new `t` shortcut on a selected new-sender row and a command menu row (Spark: T = accept and open); the shortcut list gets the row ("t", "Accept and open").
- Where: list mode pushes a Thread page (Back returns); split view shows the preview in the reader. The title bar breadcrumb shows where it came from ("Smart Inbox" or "New Senders").
- Preview page:
  - **Read-only:** no Reply/Reply all/Forward, no triage buttons in the top bar, no reply buttons under the messages, no row menu. The top bar shows **Accept** (`E8FB`, "Accept sender", existing) and **Block** (`E8F8`, "Block sender", existing).
  - A bar at the top of the reader (`InfoBar`, Severity Informational, not closable, AutomationId `PreviewBar`): "New sender. Accept to see their mail in your inbox." **(new copy)**, with the same Accept and Block buttons as its actions.
  - **Images off:** remote images never load in a preview, and the "Show images" bar is hidden (loading them would tell the sender that the mail was opened).
  - **Not marked read:** opening a preview does not mark the mail read in Leaf Mail or in Gmail. The core's `thread` op gains `peek: bool` (default false); with `peek` it returns the messages and changes nothing (no `\Seen`, no pending change). The mail stays unread in the New Senders count and in Gmail.
- Accept from the preview: the sender is accepted (existing `sender accept`, undo toast "Sender accepted"), and the page becomes the normal thread view (the mail opens and is marked read, as Spark's "Accept and Open").
- Block from the preview: the sender is blocked (existing, undo toast "Sender blocked"); the page goes Back (list mode) or the reader closes (split).
- Back or Esc from a preview leaves the mail unread and the sender in New Senders.

## Data and migration

- **No store schema change.** `user_version` stays 5. No new settings are needed: the command menu uses the existing `command_use`; everything else is behavior.
- Credential Manager and the data folder `%LOCALAPPDATA%\Mail`: unchanged names.
- New core event `mail_cleared`; `thread` gains `peek`; `draft_open` gains `quote` (and returns a body without it when split); prefill of a forward returns its block in `quote`. Each new or changed JSON type is covered by the app's JSON source generation.

## Security and privacy

- The Gatekeeper preview loads no remote content and changes no read state; a new sender cannot learn that the mail was seen.
- `mail_cleared` carries thread ids only. Notification removal touches only Leaf Mail's own notifications (its AUMID, tag and group).
- The hover hit test sends only the pointer position to the core; links still open only by click, with the existing scheme allowlist.

## Edge cases

- A thread page whose next row is a bundle row: the bundle row is skipped; the next thread row opens.
- Deleting the last row of a bundle page in list mode: no next row → Back to the bundle page's previous page.
- Delete with rows selected by X: deletes all of them; the next row after the first removed one opens (list mode page) — only when the open thread was among them.
- Arrow keys while the command menu, a menu flyout, the snooze date picker or a dialog is open: they stay with it.
- Arrow Down with no row selected selects the first row; Up selects the last.
- `mail_cleared` for a thread whose toast was already dismissed: the remove call is a no-op.
- `mail_cleared` and `new_mail` in the same sync for the same thread (read elsewhere, then a new reply): `new_mail` wins (the thread is unread again; "after" contains it).
- Preview of a sender whose mail was deleted elsewhere: the page shows "This conversation is gone." (existing), Back works.
- Accepting from the card's pill while a preview of that sender is open: the preview becomes the normal view.
- A focus ring that shows because the user pressed Tab stays until the next pointer press.
- The quote box empty after the user deleted all of it: nothing is appended; the toggle hides.

## Tests

Each plan task lists failing tests with assertions. By area:

- Title bar: no icon, no "Leaf Mail" text; page title per view, bundle, search, Settings and Thread page (breadcrumb); scope text; trimming; window text still "Leaf Mail".
- List chrome: "Mark all as done" at the right with text; hides after the pointer leaves, after a scroll, after a reload, after a click elsewhere; bundle icon bounds equal ringed avatar bounds; sweep on the left on hover, chevron kept; no selection pill; pin mark rows; thread-level pin.
- Reader: card per message; one avatar line; header centered; line right under it; scroll bar full height; list bottom padding.
- Keyboard: Delete key; next email after delete (list mode page, split); arrows with no focus, from the reader, ignored while typing.
- Focus: no keyboard focus state after mouse actions; keyboard focus state after keys; chevron pixels; hand cursor over links (HTML, plain text, HyperlinkButton) and arrow elsewhere (Win32 `GetCursorInfo`).
- Compose: forward under "…"; reopened draft split; hide again; edits kept; send carries the edited quote; border brush.
- Command menu: size, place, backdrop, sections, scoring order, empty state + search row, keys, picker mode chip and Backspace, footer, focus return.
- Notifications: core events for read/archived/deleted/spam/snoozed elsewhere and by local action; none on first sync; none while still unread; app removal records.
- Gatekeeper: card click opens preview; no read mark (core and UI); images off; read-only; Accept → normal view; Block → Back.

## Non-goals

No permanent delete. No Backspace-to-delete (Backspace stays Back). No Left/Right next/previous email. No event search in the command menu (mail search stays in the title bar; the menu offers to run it). No custom shadow drawing. No per-message focus customization. No change to Spark-style categorization, drafts, signatures, dark mode or one-time codes.

## Left to the builder

Exact glyphs not named above, the pin-cause investigation path (R15) within the stated tests, the hover hit-test throttle within the stated limits, and whether the input-mode flag lives in `XamlWindow` or a small static class (one place, used by both windows).

> **R18 amended by the user:** spacing is tuned by eye, but top and bottom must be EQUAL (top bar rows, thread header, list page first/last row, reader first/last card). Tests assert top == bottom (±1 epx), not fixed numbers. See user-request.md "User correction".

> **R18 FINAL (supersedes the note above):** visual pass only. Take screenshots of the open email and the list page and adjust the spacing until top and bottom look balanced by eye. No exact numbers, no top==bottom test assertions. Put before/after screenshots in the report.
