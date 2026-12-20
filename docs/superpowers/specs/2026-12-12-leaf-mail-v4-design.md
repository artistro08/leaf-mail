# Leaf Mail v4 — Design

## Intent

v3 is done and in daily use. v4 is a round of refinements from the user (2026-12-12). Each email gets its own page with Back, like a browser. Mail renders dark in dark mode. HTML text re-wraps on resize. Settings look like Leaf Calendar. Replies move to a docked compose window. Drafts and Gmail signatures come in, one-time codes are copied, and the automatic categories match Spark.

Source of truth: `.superpowers/sdd/2026-12-12-leaf-mail-v4/user-request.md` (the user's words, rulings R1–R17, and the user's corrections, which replace R1, R2, R6 and R12). The rulings are decisions. This spec turns them into behavior. Standing v3 rulings still hold (Spark structure, WinUI colors and spacing, native controls first, no commits, Debug credential names, etc. — see the v3 ledger).

Copy marked **(new copy)** is new UI text for the user to approve in the final report. Existing strings stay verbatim.

## Requests → rulings → behavior

| # | User request (short) | Ruling | Section |
|---|---|---|---|
| 1 | Emails open in their own view; Back in the title bar; search stays centered | R1 (amended twice) | Navigation |
| 2 | Notifications/newsletters get their own view with Back | R2 (amended) | Navigation |
| 3 | Mouse buttons and browser keys for back/forward/refresh | R3 | Navigation |
| 4 | Dark mode for emails | R4 | Dark mode for emails |
| 5 | HTML text gets cut off on resize | R5 | HTML resize |
| 6 | View toggle button → Settings; sidebar like Windows does it | R6 (amended) | Sidebar and view mode |
| 7 | No New Senders sidebar item | R7 | Sidebar and view mode |
| 8 | Settings like Leaf Calendar | R8 | Settings layout |
| 9 | Line at the top edge when scrolled | R9 | List chrome |
| 10 | Remove "Updated just now" and the sync status | R10 | List chrome |
| 11 | Docked reply window, pop-out, collapsed quote, From spacing | R11 | Compose |
| 12 | Blocked senders' mail comes through and notifies | R12 (amended) | Blocked senders |
| 13 | Hover actions | R13 | List chrome |
| 14 | Drafts | R14 | Drafts |
| 15 | Gmail signatures per account | R15 | Signatures |
| 16 | Categorize like Spark | R16 | Categorization |
| 17 | Auto copy one-time codes | R17 | One-time codes |
| 18 | Bug: clicking a notification does not open the email | R18 | Navigation → Opening a thread by ID |

## Navigation (R1, R2, R3)

### Page stack

The island holds one browser-style history: a back stack and a forward stack of entries (cap 50 each; the oldest drops). An entry is one of:

- **View** — a sidebar view or label (`smart`, `pinned`, `snoozed`, `drafts`, `sent`, `done`, `spam`, `trash`, `label:<name>`, `new_senders`) and the account scope.
- **Search** — the query.
- **Bundle** — `notifications` or `newsletters`, with the view and scope it came from.
- **Thread** — account and thread id (list mode only).

Rules:

- Any navigation (sidebar item, account scope change, search submit, bundle row, thread open in list mode, "New senders ›", `g` shortcuts, command bar Go to) pushes an entry and clears the forward stack. Picking the entry that is already current pushes nothing.
- **List mode:** opening any conversation from any view (Smart Inbox, Pinned and Priority rows, a bundle page, search, labels, Done, Sent…) pushes a **Thread** page. The page fills the island: the reader (same `ReaderPane`) with the top bar. The top-bar title is the subject, the subtitle is the account's email address. The in-place expansion of v3 is removed.
- **Split mode:** the reader pane stays beside the list (that is split mode's purpose). Opening a thread selects it in the list and shows it in the reader; it does not push. Bundle rows still push a Bundle page in the list column; the reader stays.
- **Bundle pages:** only the Notifications and Newsletters bundle rows open their own page. The page lists that bundle's conversations (same row template, date groups inside), title "Notifications" / "Newsletters", subtitle the scope ("All accounts" or the address). Pinned and Priority rows are ordinary conversations and open like a person's mail. Date-group headers do not push.
- **Back** restores the previous entry: the view, its scroll offset, and the focused/selected row (the row that was opened gets focus). Restoring a Thread entry whose thread is gone (done elsewhere, deleted) skips that entry and goes one further.
- An action that removes the open thread from its view while on a Thread page (Done, Trash, Delete, Report spam, Snooze, Move to label, Not spam) goes Back automatically, like Spark, and the undo toast shows over the list.
- `u` and Esc on a Thread or Bundle page go Back (they replace v3's collapse). On a top-level view they do nothing.
- The sidebar selection follows the current entry's view (a Thread or Bundle entry keeps its view's item selected).

### Opening a thread by ID (R18, live bug)

**Bug:** clicking a notification shows the Smart Inbox but not the email. **Root cause:** v3 `MainWindow.OpenThread` → `MailListView.OpenAfterLoad` opens the thread only if the next list load shows its row. A thread inside a collapsed Notifications/Newsletters bundle (or otherwise not a visible row) is dropped without a word (v3 Minor M7). Most mail that notifies sits in those bundles. The notification identity and activation work (checked on the live Release: `HKCU\Software\Classes\AppUserModelId\LeafMail.App` with CustomActivator; nothing in the log).

**Fix:** a Thread page loads by account + thread ID (`thread` op), never through a list row. A notification click (toast body, while running, hidden, minimized, in the tray, or with the app not running) does: show and activate the window, make sure the current entry is the Smart Inbox (push it if not), then push a **Thread** page for that thread — in both view modes (the one place split mode shows a full Thread page). Back returns to the Smart Inbox. `OpenAfterLoad` is removed. If the thread no longer exists (deleted on another device), the Smart Inbox shows with the existing error text in the reader's error bar ("This conversation is gone." if no text exists — **(new copy)**). The command bar and any other "open thread by id" caller use the same path.

### Title bar

Left to right: **☰** (stays; toggles the pane), **Back**, app icon, "Leaf Mail", then the drag area; caption buttons at the right. The search box stays exactly centered in the window: it lives in the root grid, centered over the whole width, independent of the left and right content (as v3 does today), and its rect stays a passthrough hole.

- Back is a 40×40 button in the same style as ☰ (`TitleBarNavButtonStyle`), glyph `E72B`, 2 px margin, accessible name "Back", tooltip "Back (Alt+Left)" **(new copy)**.
- Back is **Collapsed** (takes no space) when the back stack is empty, and Visible when it is not (R1 amended 2). The icon and title shift right by the button's width when it shows. Back is also a drag-region hole while visible.
- While the window is inactive Back dims like ☰.
- Narrow windows: the title text trims before it meets the search box.

### Back, forward and refresh input (R3)

| Input | Action |
|---|---|
| Mouse XButton1 (back) | Back |
| Mouse XButton2 (forward) | Forward |
| Alt+Left, Browser Back key | Back |
| Alt+Right, Browser Forward key | Forward |
| Backspace | Back — only when no text field has focus |
| F5, Ctrl+R, Browser Refresh key | Sync now (all accounts in scope) |

- Mouse buttons are read from `PointerPressed` on the root grid with `handledEventsToo` (`PointerPointProperties.IsXButton1Pressed` / `IsXButton2Pressed`) and from `WM_APPCOMMAND` (`APPCOMMAND_BROWSER_BACKWARD/FORWARD/REFRESH`) in the window procedure, whichever arrives; one press runs once (the pointer path sets a handled flag, and the next mouse-sourced `WM_APPCOMMAND`, device bits `0x8000`, uses it up and runs nothing).
- Keys use the existing key router (`_window.KeyPressed`) and its "typing" guard: Backspace and the letter shortcuts never act while focus is in a text field (search, compose, pop-out compose, signature box). Alt+Left/Right work everywhere except inside a text field, where they go to the field. The mouse buttons work everywhere, also inside a text field, as in Chrome; a changed draft is still protected by the discard dialog. Mouse buttons inside the pop-out compose window do nothing.
- Refresh calls the existing `sync_now` op. No status text shows (R10); a real error shows as the error InfoBar.
- Forward is not shown as a button (browser-style keys and mouse only).

## Sidebar and view mode (R6, R7)

- The NavigationView uses `PaneDisplayMode="Auto"` with the default thresholds: Expanded at ≥ 1008 epx window width, Compact below (the window minimum is 800, so Minimal never shows). ☰ in the title bar toggles `IsPaneOpen` in every mode. No "keep sidebar open" setting. v3's rule stays: Accounts and Labels show only while the pane is open (expanded or overlay).
- The island header's view toggle button (`TopBar.ViewToggle`) is removed. View mode becomes the Settings row "Mail view" (Split / List), stored in the existing core `view_mode` setting. The command bar "Toggle view" command and its effect stay.
- The **New Senders** sidebar item and its badge are removed. New senders stay at the top of the Smart Inbox (the Gatekeeper strip). The strip's "New senders N ›" label pushes a **View** entry for `new_senders` (the list of all new senders, with Back). `g n` does the same.

## List chrome (R9, R10, R13)

### Scroll edge (R9)

When a scrolled area scrolls past its top, a 1 px line in `DividerStrokeColorDefaultBrush` shows along its top edge, left to right across that area. It hides at vertical offset 0. Areas: the list scroller (list column in split, full island in list mode), the reader scroller (reader pane in split, Thread page in list mode), bundle pages and the Settings scroller. In split mode each pane has its own line across its own width. The line sits directly under the top bar row, on top of the content, and does not move content.

### Status line (R10)

The "Syncing…" / "Updated just now / N min ago / at time" line and its ring are removed. Errors still show, only when there is one: the per-account sync error lines move into one `InfoBar` (Severity Error, not closable, AutomationId `SyncErrorBar`) at the top of the list, with the existing texts and the existing "Sign in again" button. The island's Google Reconnect InfoBar stays as it is.

### Hover actions (R13)

On pointer hover over a row (both row templates, any view where the row can be triaged), the strip at the right end shows, in this order, icon-only buttons with tooltips:

| Button | Glyph | Name / tooltip | Action |
|---|---|---|---|
| Mark as priority | `E945` (lightning) | "Mark as priority" / "Remove priority" (existing labels if present, else **new copy**) | `action priority` / `unpriority` |
| Mark as unread | `E715` / `E8C3` | "Mark as unread" / "Mark as read" | toggles `mark_unread` / `mark_read` |
| Pin | existing | existing Pin/Unpin labels | `pin` / `unpin` |
| Change label | `E8EC` | "Change label" **(new copy)** | opens the existing label picker (Move to) |
| Delete | `E74D` | "Delete" | `trash`, with the undo toast |
| Snooze | `E823` | "Snooze" | existing snooze picker |

Done is not in the strip; it stays in the top bar and on `E`. The strip keeps v3's fade and its row-colored backing. Trash view rows show no strip (as today); Spam rows show none either (Not spam is in the top bar).

## HTML resize (R5)

**Behavior:** while the reader or Thread page is resized, HTML text re-wraps at the new width at word boundaries, as a browser does, and never shows clipped lines. Mail wider than the pane (fixed 900 px tables) still keeps its size and scrolls sideways (v3 rule).

**Root cause (start here):**

1. `MailCanvas` (`src/Mail.App/Views/MailCanvas.cs`) defers every relayout until 120 ms after the **last** `SizeChanged` (`_resizeTimer`, restarted on each change). During a drag the timer never fires, so the tiles stay laid out at the old width. The canvas itself narrows at once, and its inner horizontal `ScrollViewer` clips the old, wider surface (`_surface.Width = layer.ContentWidth`): the right end of every line is cut off until the user stops dragging, then the text jumps to its new place. That is exactly "the text gets cut off before it moves to where it needs to".
2. `Doc::resize` (`core/src/render.rs`) calls `settle()`, which waits up to `REMOTE_BUDGET` (5 s) whenever any remote load is still in flight (a slow tracking pixel or a remote stylesheet). The render thread is single, so one waiting resize also stalls the tiles and resizes of every other canvas. While a remote stylesheet is pending, Blitz's `resolve_at_frame_time` returns early (`has_pending_critical_resources`) and does no layout at all.

Blitz itself relayouts correctly on a width change (`set_viewport` → device change → Taffy recomputes with the new available width); the test `resize_narrower_makes_taller` proves it. The fix is in the two places above:

- Core: `Doc::resize` does one resolve and never waits for the network (`settle_now`). Only `open` and Show images keep the 5 s budget. Loads that finish later are picked up by the next resize or open.
- App: relayout starts on the **first** `SizeChanged` (leading edge), with at most one call in flight; changes during the call coalesce into one more call after it (the existing `_resizeAgain` loop). No 120 ms debounce. Until the new layer's visible tiles are drawn, an old layer whose document fit its viewport (content width = viewport width) is scaled horizontally and vertically by `newWidth / oldWidth` (a `ScaleTransform` on the layer canvas), so for those few frames the text is slightly smaller instead of cut off. A wide document (content wider than its viewport) is not scaled; it keeps scrolling sideways.

## Dark mode for emails (R4)

### Behavior

- When the app is in the dark theme and Settings → "Dark mode for emails" is on (default on), HTML mail renders with dark colors. Light theme and high contrast always show original colors. Plain-text mail is already themed and is unchanged.
- Each HTML message has a sun/moon button in its header (right of the time): in dark mode it shows the sun `E706`, name and tooltip "Show original colors" **(new copy)**; after a click the message shows original colors and the button shows the moon `E708`, "Show dark colors" **(new copy)**. The choice holds for that message until the reader closes it (not stored). The button is hidden in the light theme, in high contrast, and when the setting is off.
- A theme change while mail is open re-draws open canvases with the new colors (no relayout).
- The white paper behind HTML mail becomes the dark paper color in dark mode (the core reports it; the app paints `Paper` with it), so there is no white flash at the edges.

### Algorithm

Where: at the **paint step**, in the core. `Doc::paint` wraps the Vello scene in a `DarkScene` adapter that implements anyrender's `PaintScene` and forwards every call, changing only colors. Layout and style resolution are untouched, so a toggle needs no relayout, and hit-testing is unchanged. The Blitz viewport keeps `ColorScheme::Light`, so mail renders its light version first (its own `prefers-color-scheme: dark` CSS is not used; one transform for every mail is predictable).

Color map `f`, in OKLCH (OKLab with polar a/b), applied to every solid brush (`fill`, `stroke`, `draw_glyphs`, `draw_box_shadow`) and every gradient stop:

1. Convert sRGB → OKLCH (L in 0..1, C, h).
2. `L' = 0.92 − 0.65 × L` (lightness inverted and compressed: white 1.0 → 0.27, black 0.0 → 0.92, mid gray 0.5 → 0.595). The map is monotonic, so every contrast relation in the mail keeps its order (a darker thing stays darker than a lighter thing, reversed).
3. Keep the hue h. Keep chroma C, then if (L', C, h) is outside sRGB, lower C by bisection (12 steps) until it is inside. Brand colors keep their hue and as much saturation as the new lightness allows.
4. Alpha is unchanged.
5. The paper (what `tile` composites under transparent pixels, white today) becomes `f(white)` = L 0.27 gray, about `#262626`. The core returns it as `paper` (`#rrggbb`) so the app's `Paper` border uses exactly that color.

Untouched: image brushes (`Paint::Image`, `Paint::Resource`, `draw_image`) — photos and logos keep their pixels. Inline SVG is drawn as fills, so it is transformed like other vector art (accepted: it reads like text and icons). A transparent PNG logo with black ink stays black on the dark paper (known limitation; "Show original colors" is the escape hatch).

**Already-dark mail is not inverted.** After layout, the core samples a 16 × 16 grid over the first `min(height, 2000)` CSS px of the document. At each point it hit-tests, walks up to the first ancestor with an opaque `background-color` (none → white paper), and takes that color's OKLab L. If at least half the samples have L < 0.4, the document counts as already dark and the transform is off for it (the app still gets `paper` = the document's own result, white or not, and the toggle button hides).

## Settings layout (R8)

Copied from Leaf Calendar (`D:/leaf-calendar/src/LeafCalendar.App/Views/Settings/*.xaml`, `Styles/LeafTheme.xaml`, `Controls/SettingRow.cs`), mapped to WinUI 2.8. Leaf Calendar splits Settings into pages behind its own NavigationView; Leaf Mail has few settings, so it keeps **one scrolling page** inside the island with the same column, title, group headers, rows and expanders (builder's call; the four things the user named — full width, collapsibles, icons, centered content — are all kept).

| Piece | Leaf Calendar | Leaf Mail (WinUI 2.8) |
|---|---|---|
| Page | full-width `ScrollViewer` → plain `Grid` → column `StackPanel` (never the scroller's direct child: a capped column straight in a scroller lands right of center) | same, filling the island (`Grid.Row=1`, full width) |
| Column | `LeafSettingsPagePanelStyle`: `MaxWidth 1072`, `Padding 36,24`, `Spacing 4`, centered | same values; new `SettingsColumnStyle` |
| Title | `TitleTextBlockStyle`, margin `0,0,0,16`, "Settings" | same |
| Group header | `BodyStrongTextBlockStyle`, margin `0,24,0,8` (first on the page `0,0,0,8`), trims | same |
| Setting row | `SettingRow` control: `CardBackgroundFillColorDefaultBrush`, `CardStrokeColorDefaultBrush` 1 px, `OverlayCornerRadius` (8), `Padding 16`, `MinHeight 68`; 16 px `FontIcon` with 16 right margin (or a 24 px image), header (Body) and description (Caption, `TextFillColorSecondaryBrush`, wraps), control on the right with 16 left margin, centered vertically | copy `SettingRow` (`ContentControl` with `Header`, `Description`, `Glyph`, `Image` DPs) and its template into `Views/SettingRow.cs` + `App.xaml` styles; one-line comment: "WinUI 2.8 has no SettingsCard" |
| Switch | `LeafCardToggleSwitchStyle`: no On/Off text, no gap column, 40 × 20 track, right-aligned | copy, re-based on the WinUI 2.8 `DefaultToggleSwitchStyle` template |
| Expander | stock `Expander` with `LeafSettingExpanderStyle`: stretch, `MinHeight 68`, `Padding 0`, corner 8 | `muxc:Expander` (WinUI 2.8) with the same setters |
| Expander header | `SettingRow` with `LeafExpanderHeaderRowStyle`: transparent, no border, `Padding 0,16`, `MinHeight 0` | same |
| Expander child row | `LeafExpanderItemRowStyle`: transparent, top border 1 px `DividerStrokeColorDefaultBrush` (first child 0), corner 0, `Padding 48,12,16,12`, `MinHeight 48` (text lines up with the header text) | same |
| Spacing | rows 4 apart (panel `Spacing 4`), groups 24 apart | same |

Content, top to bottom (icons are Segoe Fluent Icons):

1. **Accounts**
   - One expander per account. Header: the account avatar with its color ring (24 px, via `Image`), the address, and the description "Google sign-in" / "App password" / "Reconnect needed" (existing status texts). Inside, rows: Color (the 10 swatches), Signature (see Signatures), Google sign-in (Sign in with Google / Reconnect, existing), Sign out (existing button and dialog).
   - Row "Add account" (`E8FA`) with the existing Add account button.
2. **Google sign-in** — one expander (`E72E`), header "Google sign-in", description "Your own Google Cloud client, used to sign in with Google." **(new copy)**; inside, the existing `GoogleClientForm`.
3. **Mail**
   - "Mail view" (`E8FD`), description "Split shows the list and the open email side by side. List opens each email on its own page." **(new copy)**; a `ComboBox` with "Split" and "List" **(new copy)**.
   - "Dark mode for emails" (`E708`), description "Shows emails with dark colors when Leaf Mail uses the dark theme. Images keep their colors." **(new copy)**; switch, default on.
   - "Gatekeeper" (`E8F8`), existing description and switch.
   - "Copy codes automatically" (`E8C8`), description "When a new email has a sign-in or verification code, it's copied so you can paste it right away. It's kept out of clipboard history." **(new copy, adapted from Messages)**; switch, default on.
4. **Notifications and background** — rows "Notifications" (`EA8F`), "Run in the background" (`E9F5`), "Start with Windows" (`E7E8`), "Show tray icon" (`E7C4`), existing texts and switches.
5. **About** — "Leaf Mail" (`E946`) with the version.

Existing AutomationIds stay on the same controls. New: `Settings.ViewMode`, `Settings.DarkMail`, `Settings.CopyCodes`, `AccountExpander_<n>`, `GoogleSignInExpander`.

## Compose (R11)

### Docked pane

- Reply, Reply all, Forward and New message all open the **docked compose pane**; there is no inline reply box and no full-island compose any more.
- Placement: inside the main window, over the island, anchored bottom-right, 16 epx from the island's right and bottom edges. Size 560 × 600 epx; the height shrinks to the island height − 32 when the window is short; the width shrinks to the island width − 32 when narrow. The thread underneath stays visible and scrollable (the pane covers only its corner). Surface: `SolidBackgroundFillColorTertiaryBrush`, 1 px `SurfaceStrokeColorFlyoutBrush`, corner 8, a `ThemeShadow` (Translation Z 32) — the undo toast's surface, raised.
- Header row: the title ("New message", "Reply", "Reply all", "Forward" — existing), then icon buttons Minimize (`E921`, "Minimize"), Pop out (`E8A7`, "Pop out"), Close (`E8BB`, "Close") **(new copy for the three names/tooltips)**. Discard (trash) and Send stay at the bottom right of the pane (Send keeps its accent style and Ctrl+Enter).
- **Minimize** collapses the pane to a 320 × 40 strip at the same bottom-right corner showing the title (or the subject once typed) and Restore (`E923`, "Restore" **(new copy)**), Pop out and Close. Clicking the strip's title also restores.
- **Pop out** opens a separate top-level window (same `XamlWindow` class, kind Main, own title bar without ☰, Back or search; title = the subject or the compose title; 760 × 720) holding a **new** `ComposePane` whose state is copied from the docked one (kind, account, To/Cc/Bcc and their visibility, subject, body, quote expanded or not, signature choice, source message, draft id, caret position). The docked pane closes. XAML Islands cannot move one element between two windows, so state moves, not the control. Closing the pop-out window = Close. Closing the main window with a pop-out open closes the pop-out the same way first.
- **Close** saves the draft (see Drafts) and closes, no question. Until the Drafts task lands, Close with changes asks the existing "Discard this draft?" dialog.
- One compose at a time: a new reply/compose while one is open first Closes the open one (which saves its draft), then opens the new one.
- Esc in the pane = Close. Keyboard shortcuts stay off while any compose field has focus (v3 rule, now also in the pop-out window).

### Quoted text

- The core's prefill returns the quote separately (`quote`: the "On <date>, <name> wrote:" line and the `> ` lines, as built today) and the body without it.
- Under the body, a small "…" button (`E712`, name "Show quoted text" **(new copy)**) shows when there is a quote. Clicking it appends the quote to the body (blank line, then the quote) and hides the button; the quote is then normal editable text.
- On send (and draft save), a quote that was never expanded is appended to the body the same way, so the recipient always gets it.

### From row spacing

The From row uses the same two-column grid as To and Subject (label column 64 wide, value column `*`), not a horizontal StackPanel. The `ComboBox` gets lightweight styling to match the field boxes: transparent background and border in every state, `Padding 0,6` (the field boxes' padding), `MinHeight` equal to a field box, left-aligned. The account color dot is removed from the From value (the box shows the address only, as Gmail does). Result: the From value's left edge, height and baseline equal the To and Subject values'.

## Drafts (R14)

- Sidebar item **Drafts** (`E70B`, AutomationId `NavDrafts`, between Snoozed and Sent) lists Gmail drafts for all accounts in scope, newest first, grouped by date. Empty state: "No drafts" / "Mail you start writing and don't send waits here." **(new copy)**. Row: the recipients ("To: <name or address>", or "No recipients" **(new copy)**), subject (or "(no subject)", existing), snippet, time. Clicking a draft row opens it in the compose pane (not the reader).
- Store: Gmail drafts are in All Mail with the `\Draft` label. Sync stops dropping them (`remove_drafts` and the skip in `sync.rs` go). Every other view, thread message lists, counts, notifications and search exclude `\Draft` messages. The first sync after the upgrade fetches existing drafts once (`UID SEARCH X-GM-LABELS \Draft`; setting `drafts_synced`).
- **Auto-save:** 2 s after the last edit, and at once on Close, Minimize, Pop out and main-window close, the app calls `draft_save`. The core builds the same MIME as send (In-Reply-To/References for replies, so Gmail threads the draft), APPENDs it to the special-use `\Drafts` folder with `(\Draft \Seen)`, reads the new UID (APPENDUID) and its X-GM-MSGID, stores the row, then deletes the previous draft of this compose from the Drafts folder (`UID STORE +FLAGS (\Deleted)` + `UID EXPUNGE`). Order matters: the new draft exists before the old one goes. A failed delete is queued as a pending server change (`DeleteDraft(msgid)`) and retried like other pending changes. A failed save keeps the text in the pane and shows "Couldn't save the draft." **(new copy)** in the compose error bar; the next edit or timer tries again.
- **Send:** after SMTP accepts the message, the core deletes the draft (queued if it fails). If SMTP fails, the draft stays.
- **Discard** (trash button): asks the existing "Discard this draft?" dialog when the pane has text, then deletes the draft.
- Opening a draft: `draft_open` gives the fields, the quote state (a saved draft's body already holds any expanded quote; nothing is collapsed), the source message when In-Reply-To matches a stored message (kind Reply), and the draft id, so the next save replaces it.
- A draft edited on another device updates on the next sync; if it is open in the pane, the pane keeps its own text and the next save replaces the server draft (last writer wins).

## Signatures (R15)

- **Scope:** Google sign-in asks for one more scope, `https://www.googleapis.com/auth/gmail.settings.basic` (read sendAs signatures). README adds it.
- **Google accounts:** the core fetches `GET {gmail}/users/me/settings/sendAs` with the account's token after sign-in, once a day (with the contacts sync), and on Settings → Refresh. It keeps, per account, each sendAs entry's address, display name, `isDefault`, and the signature HTML after sanitizing, plus a text version.
- **Existing Google accounts** (token granted before v4): the token response's `scope` field, or a 403 `insufficientPermissions` from the Gmail API, marks the account `signatures: needs_scope`. **Mail keeps working**; only signatures wait. The account's Settings expander shows an InfoBar "Leaf Mail needs one more permission from Google to get your Gmail signatures." **(new copy)** with the existing Reconnect button, which runs the existing Google sign-in for that account (now with the new scope).
- **App-password accounts** (no Gmail API): the account expander has a "Signature" row with a multi-line plain-text box (`SignatureBox_<n>`), description "Added to new mail and replies from this account." **(new copy)**, saved when the box loses focus.
- **Google accounts' row:** "Signature" with description "From your Gmail settings. Change it in Gmail, then refresh." **(new copy)**, a text preview of the default signature, and a "Refresh" button **(new copy)**.
- **Compose:** under the body (below the "…" quote button) the signature shows as a separate, non-editable block: the HTML signature drawn by the Blitz canvas (remote images off, with the existing "Show images" bar; dark mode applies), or the plain text. A "Signature" picker (`ComboBox`) lists the From account's signatures by sendAs address/name plus "No signature" **(new copy)**; it starts on the default. Changing From switches to the new account's default. Replies and forwards get the signature too (Gmail's default setting).
- **Send:** the app sends only the chosen sendAs address (or none). The core looks up its stored, sanitized HTML and text — it never takes signature HTML from the app. Text part: body + `\n\n-- \n` + signature text. HTML part: `to_html(body)` + `<div class="gmail_signature">` + sanitized HTML + `</div>`. App-password text signatures are HTML-escaped into the HTML part.

## Blocked senders (R12)

- Mail from a blocked sender (Leaf Mail's Block) is listed like any other mail in every view, and its new mail sends notifications like any other mail. Mail with the Gmail user label "Blocked" is no longer left out of `new_mail` either.
- Block still: removes the sender from New senders (Gatekeeper), keeps remote images off for their mail (the v3 image rule is unchanged), and is still undoable. Block no longer archives the sender's inbox mail and no longer queues `ArchiveFrom` (pending `ArchiveFrom` rows from v3 still run; the variant stays for them).
- The Gatekeeper strip's Block and Block all keep their texts and undo.

## Categorization (R16)

- Leaf Mail's categorizer (`core/src/smart.rs`, People / Notifications / Newsletters / Invitations, plus Priority) is upgraded to Spark's rules as found by the REA investigation in `.superpowers/sdd/2026-12-12-leaf-mail-v4/spark-categorization-re.md` (written in parallel; it is the source for the task).
- If Spark decides on its server, Leaf Mail matches the client-observable signals (headers, sender history, address patterns, list headers) that the file names, and the README states the gap.
- Order of precedence stays: the user's per-sender category override wins, then Spark's rules.
- Stored mail is recategorized once after the upgrade (setting `categorizer_version` = 2), from stored headers; sender overrides and VIP marks are kept. No notifications come from recategorizing.

## One-time codes (R17)

- Detection rules are Messages' `OneTimeCode.Find` (`D:/messages/src/GMessages.Presentation/Messaging/OneTimeCode.cs`), copied verbatim into `src/Mail.App/Views/OneTimeCode.cs` (namespace changed): a keyword (`code`, `passcode`, `otp`, `verification`, `verify`, `one-time`, `2fa`) must be present; the code is the 4–8 digit group (or `123-456` / `123 456`) nearest to a keyword, not touching letters, decimal points, currency signs or date slashes, and not the tail of a phone number.
- Email adaptation: the core adds `code_text` to each thread of the `new_mail` event: the subject, a newline, then the new message's plain text (the text part, or the HTML converted to text) with quoted text removed (lines starting with `>`, everything from an "On … wrote:" line, `blockquote` and `.gmail_quote` elements), cut to 2,000 characters. Only mail in a `new_mail` event counts, so never on an account's first sync, never for snooze wake-ups, never for recategorizing.
- When "Copy codes automatically" is on (app switch `copy_codes` in `app.json`, missing = on) and the newest thread in a `new_mail` event has a code, the app copies it with `Clipboard.SetContentWithOptions` (`IsAllowedInHistory = false`, `IsRoamable = false`), wherever the window is — also while the Smart Inbox is showing and also when notifications are off (as Messages). One code per event: the newest message's.
- The notification for that mail (when notifications are on and it shows) carries the attribution line "OTP copied to clipboard" (Messages' text, verbatim) and a "Copy code" button **(new copy)** that copies it again. A summary notification ("N new emails") carries no code.
- Blocked senders' codes are copied too (R12: their mail is like any other mail).
- Test runs write the code to `copied-code.txt` in the test data folder instead of the clipboard (like `opened-link.txt`).

## Data and migration

- **No store schema change.** `user_version` stays 5. `dark_mail` and `copy_codes` (both missing = on) are app switches in `app.json`, beside `notifications` (ruling, Task 6: they are app-wide and work with no account). Other new state lives in the existing `settings` table: `categorizer_version`, `drafts_synced`; per account `signatures` (JSON of sanitized entries), `signature_text`, `signature_scope` (granted or `needs_scope`). `view_mode` already exists.
- Drafts reuse the `messages` rows (All Mail, `\Draft` label). Pending `DeleteDraft` rows reuse the `pending` table and its existing encoding (one new kind name).
- Credential Manager: unchanged names. The refresh token of an account that reconnects for the new scope replaces the old one in place.
- First start of v4: drafts fetched once; mail recategorized once; Google accounts show the signature Reconnect prompt until reconnected.

## Security

- **OAuth scope:** one added scope, `gmail.settings.basic`, read-only use (sendAs list). No new scope is needed for drafts (IMAP under `https://mail.google.com/`). Missing scope never stops mail.
- **Signature HTML** is untrusted (it comes from Gmail and can be set by anyone with access to the account, or a delegate). The core sanitizes it once, at fetch, with an allowlist (the `ammonia` crate; a second html5ever version in the tree is acceptable): tags `a b strong i em u s br p div span font img table thead tbody tr td th ul ol li blockquote hr h1–h6 small sup sub center`; attributes `href` (only `http`, `https`, `mailto`), `src` (only `https` and `data:image/(png|gif|jpeg|webp)`), `alt`, `width`, `height`, `align`, `valign`, `color`, `size`, `face`, `border`, `cellpadding`, `cellspacing`, `bgcolor`, `style` (with any `url(`, `expression(`, `@import` and `behavior` removed); everything else — `script`, `style` elements, `iframe`, `object`, `embed`, `form`, `input`, `svg`, `math`, event attributes, `javascript:` and `vbscript:` links — is removed. The app never sends signature HTML to the core; send takes the sendAs address only.
- Blitz runs no scripts in any case. Signature previews and mail load remote images only by the v3 image rule ("Show images" for signatures).
- **Clipboard:** codes are kept out of clipboard history and cloud sync. Nothing else is copied automatically.
- Drafts go only to the account's own Gmail over the existing IMAP session.
- Tests use fakes for Google, the Gmail API, IMAP and SMTP; no test touches the network or `%LOCALAPPDATA%\Mail`.

## Edge cases

- Back stack holds a Thread whose thread was removed → skipped. A Bundle whose bundle is empty now → shows the empty state ("You're all done") with Back.
- Opening a thread from search in list mode, then Back → search results with the query still in the box and the scroll restored.
- Split ↔ List change while on a Thread page: List → Split pops Thread entries (the thread shows in the reader instead, selected). Split → List keeps the reader's thread open as a Thread page.
- Compose open while navigating: the pane stays (it belongs to the window, not to the page).
- Compose for an account that is signed out or removed: Close saves nothing; the pane closes with the existing account-gone text.
- Pop-out window and main window closing at the same time (sign-out, Exit from tray): the draft is saved first; Exit waits for the save within the existing close bound.
- Draft save while offline: kept in the pane, retried; the user sees the compose error bar once, not repeatedly (it clears when a save succeeds).
- Two Leaf Mail devices editing one draft: last save wins (Gmail behavior).
- Dark mode on a mail whose sampling is at exactly 50 % dark → treated as dark (not inverted).
- A mail that becomes wider than the pane during a resize: no transient scale; it scrolls sideways as in v3.
- OTP: a code in the quoted part of a reply is ignored. Codes in mail older than the sync (first sync) are never copied. Two new mails with codes in one sync → the newest one's code.
- Hover strip on a draft row (Drafts view): no strip (drafts open in compose).
- `Backspace` with focus on a list row → Back; with focus in the search box → deletes text.

## Tests

Each task in the plan lists failing tests with assertions. Coverage by area:

- Navigation: back/forward stack rules, Back visibility (collapsed takes no space), centered search with and without Back, XButton1/2, Alt+Left/Right, Backspace guard, F5/Ctrl+R sync, list-mode Thread page, split-mode reader, bundle pages, Pinned/Priority open as threads, auto-Back after Done, restore of scroll and focus, notification click on a thread inside a collapsed bundle opens its Thread page (R18).
- Settings: centered capped column, expanders, view-mode row persisting, existing switches still work, new switches persisted.
- List chrome: hover strip order and actions, scroll-edge line, no status text, error InfoBar.
- Renderer: re-wrap at the new width, resize never waits on network, UI relayout within 300 ms of a size change.
- Dark mode: exact color map values, hue kept, monotonic lightness, images untouched, already-dark mail untouched, light theme untouched, toggle and setting.
- Compose: docked placement, minimize/restore, pop-out state copy, quote collapse and send, From alignment, one pane at a time, shortcuts off while typing in dock and pop-out.
- Drafts: save, replace order, failed delete retried, send deletes, send failure keeps, Drafts view, hidden elsewhere, upgrade fetch, autosave in UI.
- Signatures: fetch, sanitize, needs-scope keeps mail running, send uses stored HTML, app-password text, picker switches with From.
- Blocked senders: listed, notify, images off, no archive.
- Categorization: one `.eml` fixture per rule from the REA file, overrides win, one-time recategorize.
- OTP: Messages' cases plus email cases, quoted text ignored, first sync none, clipboard record, notification text and button, setting off.

## Non-goals

No rich-text (HTML) compose editor; the body stays plain text with an HTML signature block. No multiple docked compose panes. No signature editing in Leaf Mail for Google accounts (edit in Gmail). No per-message dark-mode memory across sessions. No Settings sub-pages. No forward button in the title bar.

## Left to the builder

Exact animation of the docked pane (use WinUI's default entrance/reposition transitions), the ThemeShadow depth, the strip's look when minimized beyond the sizes above, the draft-save debounce within 1–3 s, and the Segoe Fluent glyph for any icon not named above.
