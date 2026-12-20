# Mail v2 — Design

## Intent

The user tried Mail v1 against their real Gmail account and found four gaps:

1. They can sign in to only one account. They want several Gmail accounts.
2. There is no spam handling. Gmail's Spam folder never downloads, and there is no way to report spam.
3. Mail they think of as spam shows in Done. Their own Gmail filter puts mail from 35 senders under a label called "Blocked" and skips the Inbox (483 of 997 non-Inbox messages). Done today means "not in the Inbox", so that filtered mail lands there.
4. The ☰ navigation button sits in the sidebar. It belongs in the title bar, as in Messages.

## Decisions (made with the user, 2026-12-11)

- **Accounts:** a unified Smart Inbox merges all accounts (Spark). Each account is also listed in the sidebar and filters every view to that account. Each list row shows a small colored dot for its account. Replies and forwards send from the account that received the mail. Settings has Add account and per-account Sign out.
- **Done and labels:** Done = archived mail that carries none of the user's own Gmail labels. A new Labels section in the sidebar lists the user's Gmail labels (e.g. "Blocked", "Later"), each with its own view.
- **Spam:** a Spam view shows Gmail's Spam folder (`\Junk` special-use) with a "Not spam" action that moves the mail back to the Inbox. A "Report spam" action on mail moves it to Gmail's Spam folder.
- **Title bar:** the ☰ button moves into the title bar, using the TitleBar approach of D:\messages (`Views/Controls/TitleBar`). The NavigationView hides its own toggle.

## Approaches (multi-account)

1. **One store and sync per account, merged at the service (chosen).** Each account keeps its own folder (`accounts/<n>/mail.db`), its own sync thread and its own password. The service holds the list of accounts and merges list results by date. All existing single-account code (sync, store, labels, spam) stays per account. Cost: each request that targets mail carries the account number.
2. **One shared store with an `account` column on every table.** One sync thread loops over accounts. Cost: every query and every test changes; a slow account blocks the others.

Approach 1 keeps the reviewed single-account code intact and isolates accounts, so it is chosen.

## Behavior

- **Account numbers** are small integers assigned at sign-in and never reused while the app runs. Every list row, thread message and event carries `account`. Requests that target mail carry `account`.
- **Migration:** an existing v1 `mail.db` in the data folder moves into `accounts/1/` on first start. No mail is downloaded again.
- **Sign out** of one account deletes only that account's folder and password.
- **Sidebar:** Smart Inbox, New Senders, Pinned, Snoozed, Sent, Done, Spam, Trash; then a Labels section; then an Accounts section ("All accounts" first, then one item per account with its dot color); Settings in the footer.
- **Label views** show threads with that label in any selected account. Gmail system labels (`\Inbox`, `\Sent`, `\Important`, `\Starred`, `\Draft`, `\Trash`, `\Junk`, `\All`, `\Flagged`) and `[Imap]/*` are not user labels.
- **Spam sync:** each sync also fetches the headers of the newest 200 messages in the Spam folder and drops spam rows that left it. Spam rows never show in any other view. Snippets of spam mail load remote images only when the user allows it, as for all mail.
- **Report spam** on a thread moves its All Mail messages to the Spam folder (`UID MOVE`). **Not spam** moves the messages from the Spam folder to `INBOX`. Both are queued like other server changes (persisted `pending` table) and apply to the local store first.

## Non-goals

No new account types (Gmail app passwords only). No label creation, rename, or apply-label action. No per-account notification settings.

## Left to the builder

Dot color palette (reuse the avatar palette), exact sidebar spacing, the label view empty-state copy.
