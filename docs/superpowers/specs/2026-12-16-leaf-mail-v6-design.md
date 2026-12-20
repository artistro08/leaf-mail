# Leaf Mail v6 — Design

## Intent

v5 shipped on 2026-12-16. v6 is the user's next round of 22 items. Most of them move things: the app icon and New message go into the title bar, Back leaves it for the pages that need it, the view name goes back over the list, the subject joins the action row, and the light/dark toggle joins the other icons. The rest add what Spark has and Leaf Mail lacks: undo send, a default From account, Spark's thread roll-up, Spark's search keywords, text selection with a right-click menu in mail, a real sign-in page that brings Leaf Mail back, and gravatars in the group rows. Four items are bugs whose causes are read from the code: replies that do not show, a list that jumps on refresh, signatures without images, and a color pick that animates.

Source of truth: `.superpowers/sdd/2026-12-16-leaf-mail-v6/user-request.md` (the user's 22 items verbatim, the two screenshots, and rulings R1–R26 under "Controller rulings"). The rulings are decisions. This spec turns them into behavior. Standing v3–v5 rulings still hold (Spark structure, WinUI colors and spacing, native controls first, no commits, Debug credential names, the v5 rulings in `.superpowers/sdd/2026-12-15-leaf-mail-v5/user-request.md`), except those R24 overrides.

Copy marked **(new copy)** is new UI text for the user to approve in the final report. Copy marked **(Spark copy)** is verbatim from Spark (`.superpowers/sdd/2026-12-16-leaf-mail-v6/spark-v6-findings.md`). Copy marked **(user's words)** is verbatim from the request. Existing strings stay verbatim.

References: Spark — `.superpowers/sdd/2026-12-16-leaf-mail-v6/spark-v6-findings.md`. Leaf Calendar's sign-in page — `D:/leaf-calendar/src/LeafCalendar.Core/Auth/LoopbackListener.cs` (`Page`, `SignedInPage`, `NotFinishedPage`). Leaf Calendar's title bar toolbar — `D:/leaf-calendar/src/LeafCalendar.App/MainWindow.xaml` (App Icon, "Create event (C)"). Blitz selection — `blitz-dom 0.3.0-beta.7` `document.rs` (`set_text_selection`, `extend_text_selection_to_point`, `find_text_position`, `get_selected_text`, `get_text_selection_ranges`).

## Requests → rulings → what v5 does → section

| # | Request (short) | Ruling | v5 state (checked in code) | Section |
|---|---|---|---|---|
| 1 | Actions on the same line as the subject | R1 | Subject is a row under the action row (`ReaderPane.Header` under `TopBarActions`) | Reader header |
| 2 | No Back in the title bar; Back on group pages and an open email; keep mouse back/forward | R2 | `TitleBar.Back` in the title bar; mouse X1/X2, Alt+Left/Right, Backspace work | Title bar and navigation |
| 3 | App icon back in the title bar | R3 | v5 removed `TitleBar.Icon` | Title bar and navigation |
| 4 | Compose in the title bar | R4 | `TopBar.Compose` in the island's top row | Title bar and navigation |
| 5 | View name back where it was, aligned | R5 | `TopBar.Title`/`Subtitle` in the title bar | Title bar and navigation |
| 6 | Replies show instantly | R6 (cause guessed) | Reader never reloads the open thread; Sent copy arrives with the next sync | Undo send and instant replies |
| 7 | Undo send | R7 | Send waits for SMTP; no hold | Undo send and instant replies |
| 8 | Spark's thread roll-up | R8 | Newest expanded, the rest collapsed; no setting, no expand/collapse all | Thread roll-up and scroll |
| 9 | Sign-in page like Leaf Calendar; open the app after | R9 | Plain text "You can close this window." | Sign-in page |
| 10 | Color click animates | R10 (cause guessed) | Color click reloads every account card | Settings and toasts |
| 11 | Roll up the last email by clicking the empty space | R11 | An expanded message cannot collapse | Thread roll-up and scroll |
| 12 | Select text; right-click text and link actions | R12 | HTML mail is tiles with no selection; plain text selectable; no link menu | Text selection and context menu |
| 13 | Light/dark toggle with the other icons | R13 | Per-message toggle in the message header | Reader header |
| 14 | One email must not scroll down on open | R14 (cause guessed) | `NewestTarget` scrolls to the 12 epx padding | Thread roll-up and scroll |
| 15 | Open on the last email with a space above | R15 | Newest message's top at the reader's top | Thread roll-up and scroll |
| 16 | Search keywords like Spark | R16 | Substring of subject, sender, snippet | Search keywords |
| 17 | Toast needs a clearer outline | R17 | `SurfaceStrokeColorFlyoutBrush`, no shadow | Settings and toasts |
| 18 | Setting for the default From | R18 | Scope account, else the first account | Compose |
| 19 | Signatures don't pull in images | R19 (cause guessed) | Preview images off; `http` images dropped | Compose |
| 20 | Move the list up | R20 | 56 epx top row over the list | List |
| 21 | Page must not move on refresh | R21 (cause guessed) | Default item transitions; KeepItemsInView | List |
| 22 | Gravatars in the group rows | R22 | Bundle sender chips show an initial | List |

## Title bar and navigation (R2, R3, R4, R5)

### Title bar

- Left to right: ☰ (`Main.MenuButton`), the app icon, the drag area, the search box (centered, unchanged), the drag area, New message, the caption buttons.
- **Icon (R3):** `Image` 16 × 16, source `ms-appx:///Assets/AppIcon.ico`, AutomationId `TitleBar.Icon`, `AutomationProperties.AccessibilityView="Raw"`, 12 epx after ☰ (left edge = ☰ right edge + 12 ±1), vertically centered on ☰ (centers ±1). Opacity 0.5 while the window is inactive (`Deactivated` state). The pop-out compose window and the sign-in page show it too (the same `TitleBar`); without ☰ it sits 16 epx from the window edge. No "Leaf Mail" text (v5 R2 stands for the name). The window's Win32 text stays "Leaf Mail".
- **New message (R4):** a `Button` in `TitleBarNavButtonStyle`, glyph `E70F` 16 px, AutomationId `TopBar.Compose` (moved, not new), name "New message", tooltip "New message (C)" (existing). It sits right before the caption buttons with 8 epx between it and Minimize. It is a drag-region hole (`RecomputeDragRegions` holes). Shown while the mail shows (lists, Thread pages, Settings); collapsed on sign-in and in the pop-out (new `TitleBar.IsComposeButtonVisible`). Click = `OpenCompose("new", …)` as today.
- **No Back in the title bar (R2):** `BackButton` and `TitleBar.Back` are removed, with `IsBackButtonVisible` and `BackRequested`. The title bar has no page title anymore (`TitleArea`, `TitleText`, `SubtitleText`, `ShowTitleRoom` removed). The pop-out compose window keeps its subject title (v4): `TitleBar` keeps a plain caption title only for it (`UseCaptionTitle`), AutomationId `TitleBar.Caption`.

### Back

- Keys and buttons unchanged: Alt+Left / Alt+Right, Backspace (v4 R3), the mouse back and forward buttons, and the browser keys still move in `NavStack`.
- A Back button (`TopBarButtonStyle`, glyph `E72B` 16 px, name "Back", tooltip "Back (Alt+Left)" — existing copy) shows:
  - **Group pages:** the Notifications and Newsletters bundle pages and the New Senders page, left of the page title, AutomationId `ListBack`. Its left edge sits where the title's left edge would be; the title then starts 8 epx after it.
  - **Thread page (list mode):** left of the subject, AutomationId `ReaderBack`. Its left edge equals the message cards' left edge ±1; the subject starts 8 epx after it.
- Click = Back (`GoAsync(null, move: -1)`), the same as Alt+Left. Split view: the reader shows no Back.

### Page title over the list (R5)

- A header block at the top of `MailListView` (row 0, above the sync error bar): `[ListBack] title / scope`. Title: `TextBlock` `TopBar.Title`, `BodyStrongTextBlockStyle`, one line, ellipsis. Scope: `TextBlock` `TopBar.Subtitle`, `CaptionTextBlockStyle`, `TextFillColorSecondaryBrush`, under the title, one line, ellipsis; Settings has no list, so no scope shows there.
- What the title says (unchanged rules from v5): the view or label name, "Notifications"/"Newsletters", "New Senders", "Search"; the scope is "All accounts" or the address.
- Alignment: the title's left edge equals the left edge of the list's header text (the "New senders" label, the block labels "Pinned"/"Priority", the date labels "Today") ±1 epx, in both modes and every inset. The block's top is 12 epx under the island's top edge; in split view the reader's subject (R1) also starts 12 under it, so both columns start on one line.
- `MainWindow.ShowTitle` feeds `MailList.SetTitle(title, scope, showBack)`; `MailList.TitleChanged` stays.
- The island's top row loses `ListActions` (Compose moved). `TopBarActions` holds only the thread actions.

## Reader header (R1, R13)

- The reader's first row holds `[ReaderBack] subject (and the address under it) … actions`. The subject (`ReaderSubject`, `SubtitleTextBlockStyle`, wraps, `MaxLines 3`) and `ReaderAccount` (Thread page) fill the left; the thread actions (`ThreadActions`) sit at the right; the subject wraps before them (its right edge ≤ the first action's left edge − 12).
- Layout: `ReaderArea` spans rows 0–1 of its column; `TopBarActions` overlays the top right of it (higher ZIndex, top padding 12). `ReaderPane.Header` reserves the actions' width as right padding (`Reader.SetActionsWidth(double)` called on `ThreadActions.SizeChanged`), so the subject never runs under the icons. The icons' row is centered on the subject's first line (centers ±2).
- Header padding: 12 epx above the subject (R5), 12 below the address/subject; the scroll line (`ScrollEdge.Reader`) stays at the header's bottom edge (v5).
- A Gatekeeper preview keeps its v5 layout under the header (sender name in the header row, Accept/Block in the toolbar).
- **Light/dark toggle (R13):** `DarkToggle` leaves `MessageView`. One toolbar button `TopBar.DarkToggle` (`TopBarButtonStyle`) sits between `TopBar.Spam` and `TopBar.More`. It shows only while at least one expanded HTML message of the open conversation can switch colors (`MailCanvas.CanSwitchColors`). Glyph and name follow the conversation's state: all shown messages in dark colors → `E706`, "Show original colors"; else `E708`, "Show dark colors" (existing copy). A click sets `ShowOriginal` on every canvas of the conversation, also messages that expand later in the same conversation; opening another conversation resets it (v4: no memory across conversations). Spam, Trash and previews show it too when a canvas can switch.

## Thread roll-up and scroll (R8, R11, R14, R15)

### Which messages open (R8)

- Setting **"Minimize old emails in thread view"** (Spark copy), Settings → Mail, after "Dark mode for emails", `ToggleSwitch` `MinimizeOldEmails`, description "Shows older emails in a conversation as one line each. Click one to open it." **(new copy)**, default On. Stored in `app.json` as the switch `minimize_old_emails` (APP_SWITCHES, default true).
- On: the **focused message** is the first unread message of the conversation (the `unread` field of the `thread` reply, the state before the call), or the newest when none is unread. It and every message after it are expanded; the messages before it are collapsed. Off: every message is expanded; the focused message is the first unread, or the newest.
- A Gatekeeper preview expands only its newest message (unchanged).

### Expand all and collapse all (R8)

- In the menu of `TopBar.More` while a conversation with 2+ messages is open: "Expand all emails" (glyph `E8A9`) and "Collapse all emails" (glyph `E7B3`) **(Spark copy)**, AutomationIds `MenuExpandAll`, `MenuCollapseAll`, after a separator at the end. The list row's right-click menu does not get them. The command menu's Conversation section gets the same two rows (`Command_ExpandAll`, `Command_CollapseAll`; aliases "expand", "collapse", "open all", "minimize").
- Collapse all collapses every message except the newest (Spark). Expand all expands every message.

### Collapsing by a click (R11)

- A click (pointer press and release within 4 DIP, left button) on the header area of an expanded message — avatar, sender, recipients, time and the empty space of that row — collapses it, also the newest message. A click on a button in the header does not. A click that ends a text selection in that message does not (R12). The body, the images bar and the attachments do not collapse.
- After the collapse the card's top stays where it was on screen (the view does not jump; the content under it moves up).
- Keyboard: Enter or Space on the focused expanded header collapses it (the header becomes a focusable region named "<sender>, <time>. Select to collapse." **(new copy)**).

### Collapsed card text (R8)

- `CollapsedSnippet` shows the snippet; an empty snippet shows "No Content"; an empty snippet with attachments shows "Empty message with attachments." **(Spark copy)**.

### Scroll on open (R14, R15)

- One rule, `FocusTarget`, replaces `NewestTarget` (`ReaderPane.xaml.cs:288-295`):
  - The conversation fits in the reader → offset 0.
  - The focused message is the first element of the conversation (a single message, or the first one unread) → offset 0 (R14).
  - Else → offset = top of the focused message − 100 (Spark's cap), clamped to [0, ScrollableHeight] (R15). The end of the previous card shows above it.
- The pin (v5) re-applies `FocusTarget` while sizes change (a canvas gets its height) until the user scrolls, clicks or types in the reader.
- `StepMessage` (N/P) keeps its v5 behavior (the message's top at the reader's top).

### Instant replies in the open conversation (R6)

- `ReaderPane.Refresh(SummaryItem row)` runs on every `changed` event for the open conversation (from `MailList.OpenRowRefreshed`, in split view and on a Thread page). It calls `thread` again and merges by message id: views of messages that are still there stay (no flicker, their expanded state, canvas and selection stay); a new message is inserted at its place, expanded (it is the newest); a gone message is removed. It never marks the reload as a new open: the focused message and the scroll stay, except that while the reader is still pinned the new newest message is brought into view by `FocusTarget` with the new message as focus.
- A new message that the user sent from Leaf Mail (the outbox row, see Undo send) appears this way within one reload of `send`.

## Text selection and context menu (R12)

### Core

- New ops on an open render document (render docs live in the core; the reply is JSON):
  - `render_select {doc, mode, x, y}` with `mode` = `start` (anchor and focus at the point), `extend` (focus to the point), `word` (the word at the point: letters, digits and `_`, by the inline text at that position), `all` (the whole document), `clear`. `x`, `y` in device pixels of the document, as `render_hit`. Reply: `{"rects": [[x, y, w, h], ...], "has_selection": bool}` in device pixels of the document: the line boxes of the selection, from the selection ranges (`get_text_selection_ranges`) and each inline root's Parley layout, offset by the root's absolute position.
  - `render_selection_text {doc}` → `{"text": "..."}` (`get_selected_text`, line ends `\r\n`).
  - `render_hit` unchanged.
- The selection lives in the Blitz document; `render_resize` and `render_set_dark` keep it and give no rects (the app asks `render_select {mode: "extend"}` at the last focus again after a resize — or clears it; builder's call within the test below).

### App: HTML mail (`MailCanvas`)

- Pointer: a left press on the canvas captures the pointer and sends `start`; moves while pressed send `extend` (one call in flight, the newest point wins, as the v5 hover hit test); release ends the drag. A press and release within 4 DIP is a click: it clears the selection and, over a link, opens it (v5 tap behavior kept). A double-click sends `word`.
- The selection draws as `Rectangle`s on a `Canvas` over the tiles (same transform as the layer), fill `AccentFillColorSelectedTextBackgroundBrush` at opacity 0.4, not hit-testable. No re-tiling.
- One selection at a time in the reader: a new `start` in one message clears the selection of every other canvas and plain text.
- The canvas becomes focusable (`IsTabStop`, `UseSystemFocusVisuals` with the keyboard-only rule of v5 R8). With focus or a selection: Ctrl+C copies the selection, Ctrl+A selects all of that message. The window's key router lets Ctrl+C / Ctrl+A through to the reader when a message has the focus or a selection, and never while typing.
- The I-beam cursor (`IDC_IBEAM`) shows over text and the hand over links (extends the v5 hover hit test: `render_hit` gives a link or `text: true`); the arrow elsewhere.

### App: plain-text mail

- `RichTextBlock` keeps `IsTextSelectionEnabled`. Its default context flyout is replaced by the menu below.

### Menu

- Right-click (or Shift+F10 / the menu key) on a message body opens a `MenuFlyout` at the pointer:
  - Over a link (HTML: `render_hit`; plain text: the `Hyperlink` at the point): "Open link" (`E8A7`, `MenuOpenLink`), "Copy link" (`E71B`, `MenuCopyLink`), then a separator.
  - Always: "Copy" (`E8C8`, `MenuCopy`, key text "Ctrl+C", disabled with no selection), "Select all" (`E8B3`, `MenuSelectAll`, key text "Ctrl+A") **(new copy for the four items)**.
- "Open link" uses the existing scheme allowlist (`http`, `https`, `mailto`) and `MailCanvas.OpenLinkAsync`. "Copy link" copies the URL text.
- Copy puts plain text on the clipboard (`DataPackage.SetText`, in history like any copy). Test runs write `copied-text.txt` in the data folder and never touch the clipboard.
- A right-click inside the selection keeps it; outside it, the selection clears first (no selection change over a link).

## Undo send and instant replies (R6, R7)

### Setting

- Settings → **Composer** (new group, **Spark copy**, between Mail and Notifications and background): "Send emails by default from" (R18), then "Undo Send Timer" **(Spark copy)** with description "Allows you to adjust the time to cancel emails before they’re sent." **(Spark copy)** and a `ComboBox` `UndoSendTimer`: "5 seconds", "10 seconds", "15 seconds", "30 seconds", "60 seconds" **(Spark copy)**, default 5. Stored in `app.json` `undo_send_secs` (5, 10, 15, 30 or 60; other values are refused with "Pick 5, 10, 15, 30 or 60 seconds." **(new copy)**).

### Core

- `send` no longer talks to SMTP. It builds the message as today (`message_of`), then in one store transaction:
  - stores an **outbox row** in `messages`: `gm_msgid` = `min(MIN(gm_msgid), 0) − 1` (negative, unique), `uid` 0, mailbox `all`, `gm_thrid` = the thread of the reply or forward source (else its own `gm_msgid`), labels `\Sent`, flags `\Seen`, `raw` = the formatted MIME (no Bcc header), parsed fields as `sync::save` does;
  - queues a `pending` row: action `send`, `uids_json` `[]`, `address` = `{"outbox": <gm_msgid>, "rcpt": [<every envelope address, Bcc included>]}`, `msgids_json` = `[<draft id>]` when the compose had a Gmail draft, else `[]`, `due_at` = now + the hold.
  - The hold = `undo_send_secs` × 1000 ms; in test builds `Config.send_hold_ms` replaces it when set.
- It emits `changed`, writes `last_from` (the account address) to `app.json`, and replies `{"undo": token, "hold_ms": n}`. The token lives for the hold + `UNDO_SLACK`.
- **Undo** of that token: deletes the pending row and the outbox row in one transaction and emits `changed`. When the pending row is gone (delivered), it is a `gone` error ("This change can no longer be undone.", existing).
- **Delivery** (`ServerChange::Send`, in `flush`, in queue order): reads the outbox row's raw and the envelope, sends it by SMTP (password or XOAUTH2, as `send` did), then deletes the pending row, keeps the outbox row (it shows until Gmail's copy comes), deletes the Gmail draft through the existing `DeleteDraft` path, and schedules a sync 3 s later (the next sync time becomes min(next, now + 3 s)).
  - Network or auth error: the change stays queued for the next flush (as other changes); the event `send_failed {account, subject, kind: "network"}` goes out once per held message.
  - Any other SMTP refusal: the raw goes to Gmail Drafts (`append_draft`) unless the compose's Gmail draft still exists, the outbox row and the pending row go, and `send_failed {account, subject, kind: "refused"}` goes out.
- **Gmail's copy replaces the outbox row:** `sync::save` of a message whose `Message-ID` header equals an outbox row's (`gm_msgid < 0`) deletes that outbox row in the same transaction.
- Outbox rows are never sent to the server by other changes: every lookup by UID or Gmail id, `remove_missing`, `forget_uids`, actions (`apply_store`/`apply_server`) and the photo/categorize passes skip `gm_msgid < 0`. `body()` of an outbox row returns its stored raw and never fetches. Actions on a thread that holds an outbox row apply to its other messages only.
- `send_close` (quit) sends held messages with the other waiting changes; what does not finish in the close bound goes at the next start.
- Offline test runs (`test-fixtures`, `send_ok`): a timer thread delivers a held message at its due time through the same path, writing `sent.eml` instead of SMTP.
- No schema change (R23).

### App

- `ComposePane.Send`: validation as today; the `send` call now returns at once with `{undo, hold_ms}`. The pane keeps a copy of its state (`ComposeState`, the pop-out state type, plus the kind, the source and the draft id), closes, and asks the window to show the send toast. A pop-out compose does the same; its window closes.
- **Send toast:** the undo toast with: a determinate `muxc:ProgressRing` 22 × 22 (AutomationId `UndoCountdown`) whose value runs from full to 0 over `hold_ms`, with the whole seconds left in a 10 px number in its middle; the text "Message Sent" **(Spark copy)**; a 1 × 20 divider (`DividerStrokeColorDefaultBrush`, 12 epx each side); the button "Undo" (R25). The toast stays for the whole hold (not the 3 s of other toasts) and closes when the ring ends. A click anywhere on the toast undoes (R7). Hover does not extend it.
- **Undo:** `undo {token}` → on success the compose opens in the dock (closing any open compose by its normal Close, which saves it) with the kept state; focus goes to the end of the body. On `gone`: "Can't undo anymore." (existing).
- `send_failed` → toast (no Undo): network: "Not sent yet. Leaf Mail will send it when you're back online." **(new copy)**; refused: "Couldn't send “<subject>”. It's in Drafts." **(new copy)** (an empty subject shows "(no subject)", existing).
- Every undo toast's button reads "Undo" (user correction, not Spark's "Undo") with the accessible name "Undo" (R25).
- The open conversation shows the outbox row at once (Thread roll-up: instant replies).

## Compose (R18, R19)

### Send emails by default from (R18)

- Settings → Composer, first row: "Send emails by default from" **(Spark copy)**, description "New emails come from this account. Replies come from the account that got the email." **(new copy)**, `ComboBox` `DefaultFrom`: "Last used" **(Spark copy)**, then one item per account, `address (name)` or the address alone. Stored in `app.json` `default_from`: `last_used` or the address.
- `MainWindow.NewMailAccount()`: an address → that account when it exists; `last_used` (or a gone address) → the account of `last_from` when it exists, else the filtered account (`_scope`), else the first account. Used by New message (button, C, command menu, the mailto/notification paths that open a new message).
- Replies and forwards keep the account of the source message (unchanged).

### Signature images (R19)

- `ComposePane.ShowSignature` makes its canvas with `showImages: true`; `SignatureImagesBar` and `OnSignatureShowImagesClick` are removed.
- `signatures::image_source` keeps `http` images as well as `https` and `data:` PNG/GIF/JPEG/WebP. Links stay `http`/`https`/`mailto`.
- Stored signatures are fetched again once after the update: a new setting key `signatures_rules` = `2`; when it is missing, `signatures_if_due` treats the signatures as due, and writes `2` after the fetch.
- The sent mail carries the same image URLs (the signature HTML goes into the HTML part as today).

## Search keywords (R16)

### Grammar (core)

- New `core/src/search.rs`: `parse(query) -> Vec<Term>`; `View::Search(String)` and the `search` request keep their JSON shape.
- Tokens are split on white space, outside double quotes (straight `"` or curly “ ”). A token `key:value` (case-insensitive key, optional space after the colon: `from: Alex` = `from:Alex`) is a keyword; a quoted value keeps its spaces (`subject:"lunch plans"`).
- Keys:
  - `from:` — sender name or address contains the value.
  - `to:` — a To address or name contains it. `cc:` — a Cc address or name contains it.
  - `subject:` — the subject contains it.
  - `has:` `attachments` / `attachment` — has attachments. Other values match nothing.
  - `in:` `inbox`, `sent`, `drafts`, `snoozed`, `done`, `spam`, `trash`, `pinned` (the view filters of `list_where`), or a user label name (case-insensitive, exact). An unknown value matches nothing. Without `in:trash` or `in:spam`, Trash and Spam stay out (as today).
  - `is:` `read`, `unread`, `pinned`.
  - `since:` a date (`14 June 2022`, `June 14 2022`, `2022-06-14`, `6/14/2022` in the current culture) or a preset `today`, `yesterday`, `this week`, `last week`, `this month`, `last month`, `this year`, `last year`, `last two days`, `last two weeks` (case-insensitive; a two-word preset may follow `since:` with a space). Messages on or after that local midnight. A date the parser cannot read matches nothing.
- Plain words and quoted phrases: each must be contained in the subject, the sender name or address, or the snippet (today's fields).
- Every term must match (AND), on the message that makes the row (any message of the thread, as today's search). An unknown key (`foo:bar`) is plain text.
- Rows and order are as today's search.

### Suggestions (app)

- The search `AutoSuggestBox` gets suggestions (`ItemsSource` of `SearchSuggestion {Text, Detail, Insert}` shown as text + secondary detail; AutomationIds `SearchSuggestion_<n>`):
  - **Focus with an empty box:** the tips **(Spark copy except where marked)**: `from: Alex` — "Emails from Alex"; `to: Max` — "Emails sent to Max"; `“lunch plans”` — "Contains “lunch plans”" **(new copy)**; `subject: asap` — "Subject contains “asap”"; `has: Attachments` — "With attachments"; `in: inbox` — "In the Inbox"; `in: sent` — "In Sent folder"; `is: Unread` — "Unread conversations"; `cc: John` — "Copies sent to John"; `since: 14 June 2022` — "Emails since 14 June 2022". Picking a tip puts its keyword (`from: `, `to: `, `"`, `subject: `, `has: Attachments`, `in: inbox`, `in: sent`, `is: Unread`, `cc: `, `since: `) at the end of the box text.
  - **Typing a key prefix** (2+ letters of a key at the start of the last token): the matching keys, each with its Spark suggestion text: `has: Attachments` — "Emails with attachments"; `is: Unread` — "Unread emails"; `is: Read` — "Read emails"; `is: Pinned` — "Pinned emails"; `in: <view>` — "Emails in <view name>"; `since: Last Week` — "Email from last week" **(Spark copy)**; `since: <date>` — "Emails since <date>".
  - **After `from:` / `to:` / `cc:` + 1 char:** up to 6 contact matches (existing `contacts_search` of the filtered account or all accounts), shown as the name with the address as detail; picking one replaces the value with the address.
  - **After `in:`:** the views and the label names. **After `is:`:** Read, Unread, Pinned. **After `since:`:** the presets.
- Picking a suggestion never submits the search by itself, except a full keyword like `is: Unread`, which runs the search at once (as Enter would).
- The typed-search timer (250 ms) and the Search page are unchanged.

## Sign-in page (R9)

### Core

- `oauth::page(stream, ok)` writes `text/html; charset=utf-8`: Leaf Calendar's page (`LoopbackListener.Page`) copied with these changes: `<title>Leaf Mail</title>`; icon = `assets-src/Mail.svg` embedded at build time (`include_str!`) as a `data:image/svg+xml;base64,` URI, for the favicon and the 64 px image; accent `#1565C0` / hover `#1E74D0` / on-accent `#FFFFFF` in light, `#3B9BF5` / `#5AACF7` / `#000000` in dark; `<meta http-equiv="refresh" content="0;url=<scheme>:">` and the button `<a href="<scheme>:">Open Leaf Mail</a>` **(new copy)**.
- Success content: `<h1>You're signed in</h1><p>You can close this tab and go back to Leaf Mail.</p>`; failure: `<h1>Sign-in didn't finish</h1><p>You can close this tab and go back to Leaf Mail to try again.</p>` **(new copy)**. Nothing from the query is echoed.
- `<scheme>` comes from a new `Config.app_scheme: Option<String>` (`leaf-mail` Release, `leaf-mail-debug` Debug, the test value in test runs); with `None` the page has no meta refresh and no button.

### App

- At start, the app registers its scheme for the current user: `HKCU\Software\Classes\<scheme>` default value `URL:Leaf Mail`, value `URL Protocol` = "", `DefaultIcon` = `"<exe>",0`, `shell\open\command` = `"<exe>" "%1"`. It writes only when a value differs. Release: `leaf-mail`; Debug: `leaf-mail-debug`. Test runs write nothing and record `protocol.txt` (`<scheme>|<command>`).
- A launch with an argument that starts with `<scheme>:` goes through `SingleInstance` like any second launch: the running window shows and comes forward (no other part of the link is read). With no running copy, Leaf Mail starts with its window shown.
- On the event `google_sign_in` with state `connected`, the main window activates itself (`_window.Activate()`, restore if minimized). Test runs record `activated.txt`.

## List (R20, R21, R22)

### Higher list (R20)

- List column top: header block top padding 12, bottom padding 4; the Gatekeeper strip's top margin 8 → 0; the first group header's top padding 16 → 8 when it is the first element of the list (no strip). Result: the first list text starts ≤ 16 epx under the scope line. A visual pass with screenshots (light, dark, split, list) may tune these numbers; the tests check only the ≤ 16 bound, the R5 alignment and that nothing overlaps.

### No jump on refresh (R21)

- `List` gets an empty `ItemContainerTransitions` (no AddDelete, Reorder, Content or Entrance animation), as `CommandBar.xaml` does. Group header containers too (`GroupStyle.HeaderContainerStyle` transitions empty).
- Scroll anchoring: before each `ShowRows` merge, the list reads its offset: at the top (offset < 1), the `ItemsStackPanel.ItemsUpdatingScrollMode` is `KeepScrollOffset`, so new rows show at the top and the offset stays 0; else `KeepItemsInView`, so the rows in view keep their place.
- The task reproduces first (seed, open the Smart Inbox at the top and scrolled 300, deliver `--new-mail 1` and `2`, screenshot before/after, record the offsets and the first visible row's Y) and writes in its report what moved and why.

### Photos in group rows (R22)

- `BundleSender` becomes a class with `Account`, `Photo` (`ImageSource?`, raises `PropertyChanged`) and the v5 fields. The chip's 16 × 16 circle shows the photo (`ImageBrush`, UniformToFill) over the avatar color, the initial hidden when a photo shows; AutomationId `BundleChipPhoto_<address>` when a photo shows.
- The chip asks `Photos.Get(account, address, ready)` when its bundle row's container shows (`OnContainerContentChanging`, as rows do) and releases on recycle.

## Settings and toasts (R10, R17, R25)

### Color pick without animation (R10)

- `OnColorClick`: after `set_account_color`, the card's swatches update in place (each `ColorSwatch.Selected` raises `PropertyChanged`; the check mark moves) and the window updates the rings through `ShowAccounts` only. `AccountColorChanged` no longer calls `SettingsArea.Load()`; `ReloadAccounts(reloadSettings: false)`.
- The Expander of that account is the same instance before and after, and its height does not change.

### Toast outline (R17)

- `UndoToast` border: 1 px `SurfaceStrokeColorDefaultBrush` (was `SurfaceStrokeColorFlyoutBrush`), and the compose dock's shadow (the same `ThemeShadow` and translation that `ShowDock` sets). Background unchanged. The border alone must make the edge visible where the shadow does not render.

### Undo (R25)

- `UndoButton.Content` "Undo", `AutomationProperties.Name` "Undo".

## Data and migration

- **No store schema change.** `user_version` stays 5. Outbox rows use existing columns; the queue uses the existing `pending` table with action `send` (R23).
- `app.json` gains `undo_send_secs` (default 5), `default_from` (default `last_used`), `last_from`, and the switch `minimize_old_emails` (default true). The `settings` request and reply gain `undo_send_secs`, `default_from`, `last_from` (reply only) and the switch.
- The account store gains the setting key `signatures_rules`.
- Core `Config` gains `app_scheme: Option<String>` and, under `test-fixtures`, `send_hold_ms: Option<u64>`.
- New ops `render_select`, `render_selection_text`; changed reply of `send` (`{undo, hold_ms}`); new event `send_failed`; `render_hit` reply gains `text: bool`. Each new or changed JSON type is in the app's JSON source generation.
- Registry: `HKCU\Software\Classes\leaf-mail` (Release) or `leaf-mail-debug` (Debug). Data folder `%LOCALAPPDATA%\Mail` and Credential Manager names unchanged.

## Security and privacy

- A held message is the user's own mail in the user's own store; the outbox row never leaves the device except by SMTP delivery.
- The protocol link only shows the window; Leaf Mail reads nothing else from it. Debug never writes the Release key; tests write no key.
- The sign-in page echoes nothing from the request.
- Signature images load only in the user's own compose preview; mail from others keeps v5's image rules.
- Copy writes only what the user selected or the link under the pointer.
- Selection ops send only points and a document id to the core.

## Edge cases

- Undo after the hold: "Can't undo anymore." The message was sent.
- Two sends within the hold: each has its own token and toast; the newer toast replaces the older one (one toast at a time), the older message still sends at its time.
- Quit during the hold: the message goes out at quit (close bound), else at the next start.
- A reply to a thread whose open reader shows it: the outbox message appears at once; Undo removes it from the reader at once (the `changed` reload).
- Gmail's copy arrives before the outbox row was seen: the save deletes the outbox row, one message shows.
- A send that fails with "refused" while its compose's Gmail draft exists: no second draft; the draft holds the text.
- `default_from` names an account that was signed out: "Last used" rules apply.
- `search` with only keywords and no text: valid; `in:trash is:unread` lists unread mail in Trash.
- `since:` a future date: no rows.
- Collapsing the only message of a conversation: allowed (Spark); the card shows collapsed.
- Text selection across two messages: not possible (one canvas at a time); Select all selects one message.
- A drag that starts on a link selects text; a click on a link opens it.
- The color pick while the account card is collapsed: nothing visible moves.
- New mail while scrolled: the rows in view stay; the list's scroll line shows as before.
- A bundle sender without a photo: the initial stays.
- Protocol launch while Leaf Mail runs hidden (background): the window shows.

## Tests

Each plan task lists failing tests with assertions. By area:

- Title bar: icon present and placed; no Back, no title text in the title bar; compose in the title bar at the right; drag holes; pop-out and sign-in show the icon.
- Navigation: `ListBack` on bundle and New Senders pages; `ReaderBack` on Thread pages; mouse X1/X2 and Alt+Left/Right still work; no Back in split reader.
- Title over the list: text, scope, alignment with header text, top 12.
- Reader header: subject and actions on one row; subject wraps before the icons; `TopBar.DarkToggle` between Spam and More; it switches all messages.
- Roll-up and scroll: setting on/off; first unread rule; expand/collapse all; header click collapses (also the last); no collapse after a selection; snippet fallbacks; single message offset 0; 100 epx peek.
- Selection: drag, word, select all, copy record, menu items over links and text, link click still opens, I-beam cursor.
- Undo send: core hold, undo, delivery, refusal to Drafts, network retry, outbox replaced by Gmail's copy, no schema change; UI toast with ring, undo reopens compose, timer setting, instant reply in the open thread.
- Compose: default From rules; signature images load and keep `http`.
- Search: core parser and list results per key; UI suggestions and tips.
- Sign-in page: HTML, icon, copy, scheme link; protocol registration record; second launch by the link shows the window.
- List: list starts higher; no transitions; offset stays 0 at the top with new mail; rows in view stay when scrolled; bundle chip photos.
- Settings and toasts: color pick keeps the Expander and its height; toast border pixels; "Undo".

## Non-goals

No chips in search. No server-side search. No `has:` Documents/Images/PDF. No Outbox view. No "Off" for the undo timer. No per-message light/dark memory. No Back in the split reader. No "Leaf Mail" text in the title bar. No triple-click paragraph select. No signature images in Settings (its preview stays text). No drag-scroll while selecting past the reader's edge.

## Left to the builder

Exact glyphs not named above; how `render_select` computes rects from Parley (within the rules and tests); whether the selection survives a resize; the ProgressRing look within the stated sizes; the order of the date formats the `since:` parser tries; the visual pass numbers of R20.
