//! Gmail sync: fills the store from All Mail, and runs user actions on the server and the store.

use crate::imap::{Fetched, Imap, Part, SpamRead};
use crate::model::{Category, Error, MessageId, Result};
use crate::store::{CategoryInput, Mailbox, Store, StoredMessage, SyncState};
use crate::{mime, smart};
use std::collections::HashSet;
use std::time::{SystemTime, UNIX_EPOCH};

/// Number of newest messages that the sync fetches and keeps. An older message stays only when it is
/// in the inbox, pinned, snoozed or in Trash.
const WINDOW: usize = 1000;
/// Number of newest messages that keep their bodies in the store.
const BODIES: usize = 300;
/// Number of bodies in one `FETCH`. Other calls get the session between two batches.
const BATCH: usize = 25;
/// Number of newest Spam messages that the sync keeps.
const SPAM_WINDOW: u32 = 200;

/// Setting that keeps the `UIDVALIDITY` of Spam.
const SPAM_UIDVALIDITY: &str = "spam_uidvalidity";

/// Setting that is `1` after the sync fetched the Gmail drafts that are older than the window. A store from v3 has
/// no drafts, so the first sync of v4 fetches them once.
pub const DRAFTS_SYNCED: &str = "drafts_synced";

/// Result of one sync.
#[derive(Debug)]
pub struct SyncReport {
    /// True when the sync changed the store.
    pub changed: bool,
    /// The error of the step for Spam and lost rows, which the sync skipped this time. All Mail synced.
    pub spam_error: Option<Error>,
    /// Gmail ids of the messages that came in All Mail after the last sync, by UID. Empty after a first sync or
    /// a reset, because that mail is not new to the user.
    pub new_mail: Vec<u64>,
    /// Threads that had unread mail in the inbox before the sync and have none after it (see
    /// `Store::unread_inbox_threads`). Empty after a first sync or a reset.
    pub cleared: Vec<i64>,
}

/// What the sync learns in one turn about Spam and about rows whose UID is lost.
struct SpamSide {
    /// The read of the Spam folder. `None` without a Spam folder or after an error.
    read: Option<SpamRead>,
    /// Lost rows found again: Gmail id, folder and UID.
    found: Vec<(u64, Mailbox, u32)>,
    /// Server labels and flags of the lost rows found in All Mail.
    meta: Vec<Fetched>,
    /// True when both folders were searched. A lost row that neither has is then gone from the server.
    searched: bool,
    /// The error of this step.
    error: Option<Error>,
}

/// Finds the lost rows by Gmail id, first in All Mail, then in Spam, and reads the Spam folder. A lost row
/// found in All Mail also gets its server labels and flags, because a failed change can leave them wrong.
///
/// A network or login error fails the sync. Another error only skips this step, so a broken Spam folder or
/// an unreadable lost row does not stop the sync of All Mail.
fn read_spam_side(
    imap: &mut Imap,
    lost: &[u64],
    known: &[u32],
    uidvalidity: Option<u32>,
) -> Result<SpamSide> {
    let mut step = || -> Result<_> {
        let in_all = imap.find_each(lost)?;
        let meta = imap.meta(&in_all.iter().map(|f| f.1).collect::<Vec<_>>())?;
        let rest: Vec<u64> = lost
            .iter()
            .copied()
            .filter(|m| !in_all.iter().any(|f| f.0 == *m))
            .collect();
        let in_spam = if rest.is_empty() {
            vec![]
        } else {
            imap.find_each_in_spam(&rest)?.unwrap_or_default()
        };
        let found = in_all
            .into_iter()
            .map(|(m, uid)| (m, Mailbox::All, uid))
            .chain(in_spam.into_iter().map(|(m, uid)| (m, Mailbox::Spam, uid)))
            .collect();
        Ok((
            found,
            meta,
            imap.spam_headers(SPAM_WINDOW, known, uidvalidity)?,
        ))
    };
    match step() {
        Ok((found, meta, read)) => Ok(SpamSide {
            read,
            found,
            meta,
            searched: true,
            error: None,
        }),
        Err(e @ (Error::Network(_) | Error::Auth(_))) => Err(e),
        Err(e) => {
            // A failed EXAMINE leaves no folder selected, so select All Mail again.
            imap.select()?;
            Ok(SpamSide {
                read: None,
                found: vec![],
                meta: vec![],
                searched: false,
                error: Some(e),
            })
        }
    }
}

/// A user action on messages.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Action {
    /// Removes the `\Inbox` label.
    Archive,
    /// Adds the `\Inbox` label.
    MoveToInbox,
    /// Moves to the Trash folder.
    Trash,
    /// Sets `\Seen`.
    MarkRead,
    /// Clears `\Seen`.
    MarkUnread,
    /// Sets `\Flagged` (the Gmail star).
    Pin,
    /// Clears `\Flagged`.
    Unpin,
}

impl Action {
    const ALL: [Action; 7] = [
        Action::Archive,
        Action::MoveToInbox,
        Action::Trash,
        Action::MarkRead,
        Action::MarkUnread,
        Action::Pin,
        Action::Unpin,
    ];

    /// Name of the action in the store.
    pub fn as_str(self) -> &'static str {
        match self {
            Action::Archive => "archive",
            Action::MoveToInbox => "move_to_inbox",
            Action::Trash => "trash",
            Action::MarkRead => "mark_read",
            Action::MarkUnread => "mark_unread",
            Action::Pin => "pin",
            Action::Unpin => "unpin",
        }
    }

    /// Finds an action by its name in the store.
    pub fn from_name(name: &str) -> Option<Action> {
        Action::ALL.into_iter().find(|a| a.as_str() == name)
    }
}

/// Gives turns on an IMAP session.
pub trait Session {
    /// Runs `f` on the session. `f` can run a second time after a lost connection.
    fn with<R>(&mut self, f: impl FnMut(&mut Imap) -> Result<R>) -> Result<R>;
}

impl Session for Imap {
    fn with<R>(&mut self, mut f: impl FnMut(&mut Imap) -> Result<R>) -> Result<R> {
        f(self)
    }
}

/// Brings the store up to date with All Mail.
///
/// Fetches new UIDs (the newest 1,000 at most, with bodies for the newest 300), label and flag changes
/// since the last `HIGHESTMODSEQ`, and which stored UIDs still exist. Each request names only the UIDs
/// or message numbers that can matter, so each reply line stays small also for a very large mailbox.
/// Bodies come in batches. Each batch is written at once, and the session is free between batches. The
/// sync state is written last.
/// After an error, the next sync fetches the same messages again. A changed `UIDVALIDITY` resets the
/// store and syncs again from the start.
///
/// In the same turn, the sync reads the newest 200 messages of the Spam folder. It fetches the headers of
/// the new ones and drops the stored spam that left the folder. A changed Spam `UIDVALIDITY` drops the
/// stored spam, and the headers come again. A server without a Spam folder skips this. An error in Spam
/// other than a network or login error skips Spam this time and shows in `SyncReport::spam_error`.
///
/// A row whose UID is lost (a move that failed, with no waiting change) is found again by Gmail id in All
/// Mail or Spam. When neither folder has it, the row goes.
// ponytail: Spam has no CONDSTORE state, so a stored spam row keeps its first flags. Spam is small and
// short-lived. Add flag sync for Spam only when this shows.
pub fn run(session: &mut impl Session, store: &Store) -> Result<SyncReport> {
    let state = store.sync_state()?;
    let unread_before = store.unread_inbox_threads(unix_now())?;
    let stored = store.uids()?;
    // Rows above this id came during the sync, as a saved draft does. The server list of this sync may not have them.
    let up_to = store.max_id()?;
    let stored_spam = store.spam_uids()?;
    let lost = store.lost_msgids()?;
    let spam_validity = store
        .setting(SPAM_UIDVALIDITY)?
        .and_then(|v| v.parse::<u32>().ok());
    let drafts_synced = store.setting(DRAFTS_SYNCED)?.as_deref() == Some("1");
    let (selected, fresh, new, existing, headers, changes, spam, drafts) =
        session.with(|imap| {
            let selected = imap.select()?;
            let fresh = state.uidvalidity != selected.uidvalidity;
            let last_uid = if fresh { 0 } else { state.last_uid };
            // A first sync asks for the newest messages by number. A UID search would list every UID.
            let mut new = if fresh {
                imap.newest_uids(selected.exists, WINDOW as u32)?
            } else {
                imap.uids_from(last_uid.saturating_add(1))?
            };
            // After a long time offline, only the newest 1,000 new UIDs come in. Older new mail stays on the server.
            new.drain(..new.len().saturating_sub(WINDOW));
            let existing = if fresh {
                vec![]
            } else {
                imap.existing(&stored)?
            };
            let mut headers = imap.fetch(&new[..new.len().saturating_sub(BODIES)], Part::Header)?;
            let changes = if fresh {
                vec![]
            } else {
                imap.changed_since(state.modseq)?
            };
            // Old mail that is not in the store can come back to the inbox, for example after a Gmail
            // snooze. Mail that became pinned must show too.
            let mut returned = Vec::new();
            for c in &changes {
                let wanted = c.labels.iter().any(|l| l == "\\Inbox")
                    || c.flags.iter().any(|f| f == "\\Flagged");
                if wanted && !store.has_message(c.msgid)? {
                    returned.push(c.uid);
                }
            }
            headers.extend(imap.fetch(&returned, Part::Header)?);
            let mut existing = existing;
            existing.extend(returned);
            // A reset store has no spam and no lost rows, so every spam header comes again.
            let (known_spam, lost) = if fresh {
                (&[][..], &[][..])
            } else {
                (&stored_spam[..], &lost[..])
            };
            let spam = read_spam_side(imap, lost, known_spam, spam_validity)?;
            // Once: the drafts that the window leaves out. A reset store fetches them again.
            let drafts = if drafts_synced && !fresh {
                None
            } else {
                read_drafts(imap, &new)?
            };
            Ok((
                selected, fresh, new, existing, headers, changes, spam, drafts,
            ))
        })?;

    if fresh {
        store.reset()?;
    }
    let mut new_mail = Vec::new();
    for batch in new[new.len().saturating_sub(BODIES)..].chunks(BATCH) {
        for f in session.with(|imap| imap.fetch(batch, Part::Full))? {
            new_mail.push(f.msgid);
            save(store, f, true, Mailbox::All)?;
        }
    }
    let new_uids: HashSet<u32> = new.iter().copied().collect();
    for f in headers {
        // The headers also hold old mail that came back to the inbox. It is not new.
        if new_uids.contains(&f.uid) {
            new_mail.push(f.msgid);
        }
        save(store, f, false, Mailbox::All)?;
    }
    if fresh {
        new_mail.clear();
    }
    // A waiting local change is not on the server yet, so its local labels and flags win. The stored modseq then stays,
    // so the next sync reads these messages again: after the change was sent, or undone, it takes Gmail's state.
    let (waiting_uids, waiting_msgids) = store.waiting_ids()?;
    let mut skipped = false;
    for c in &changes {
        if waiting_uids.contains(&c.uid) || waiting_msgids.contains(&c.msgid) {
            skipped = true;
            continue;
        }
        store.set_labels(c.msgid, &c.labels)?;
        store.set_flags(c.msgid, &c.flags)?;
    }
    let mut existing = existing;
    if let Some(drafts) = drafts {
        existing.extend(drafts.iter().map(|f| f.uid));
        for f in drafts {
            save(store, f, true, Mailbox::All)?;
        }
        store.set_setting(DRAFTS_SYNCED, "1")?;
    }
    for &(msgid, mailbox, uid) in &spam.found {
        store.set_location(msgid, mailbox, uid)?;
    }
    for f in &spam.meta {
        store.set_labels(f.msgid, &f.labels)?;
        store.set_flags(f.msgid, &f.flags)?;
    }
    let mut removed = 0;
    if spam.searched && !fresh {
        let gone: Vec<u64> = lost
            .iter()
            .copied()
            .filter(|m| !spam.found.iter().any(|f| f.0 == *m))
            .collect();
        store.delete_msgids(&gone)?;
        removed += gone.len();
    }
    let now = unix_now();
    if !fresh {
        let mut keep = existing;
        keep.extend(&new);
        // A lost row that All Mail still has keeps its UID found by Gmail id.
        keep.extend(
            spam.found
                .iter()
                .filter(|f| f.1 == Mailbox::All)
                .map(|f| f.2),
        );
        removed += store.remove_missing(&keep, up_to, now)?;
    }
    removed += store.prune(WINDOW, BODIES, now)?;
    let mut new_spam = !spam.found.is_empty();
    if let Some(read) = spam.read {
        if read.reset {
            store.clear_spam()?;
        }
        new_spam |= read.reset || !read.headers.is_empty();
        for f in read.headers {
            save(store, f, false, Mailbox::Spam)?;
        }
        removed += store.remove_missing_spam(&read.uids)?;
        store.set_setting(SPAM_UIDVALIDITY, &read.uidvalidity.to_string())?;
    }
    store.set_sync_state(&SyncState {
        uidvalidity: selected.uidvalidity,
        last_uid: new
            .last()
            .copied()
            .unwrap_or(if fresh { 0 } else { state.last_uid }),
        modseq: if skipped {
            state.modseq
        } else {
            selected.highest_modseq
        },
    })?;
    // A fresh store has the received times already. Any backfill error waits for the next sync, so this sync still
    // gives its report: the new mail is saved and the state moved on, so a lost report would lose its notifications. A
    // dead connection shows at the first command of the next sync.
    let backfilled = match fresh {
        true => store.set_setting(RECEIVED_DATES, "1").map(|()| 0),
        false => backfill_received(session, store),
    }
    .unwrap_or(0);
    let cleared = if fresh {
        vec![]
    } else {
        let after = store.unread_inbox_threads(now)?;
        unread_before.difference(&after).copied().collect()
    };

    Ok(SyncReport {
        changed: fresh
            || !new.is_empty()
            || !changes.is_empty()
            || removed > 0
            || new_spam
            || backfilled > 0,
        spam_error: spam.error,
        new_mail,
        cleared,
    })
}

/// Fetches the Gmail drafts in All Mail that are not among `new`. It only reads: `UID SEARCH` and `BODY.PEEK`, so
/// the drafts on the server do not change. Gives `None` when the search fails with an error other than a network or
/// login error, so a server that does not know the search only skips this step, and the next sync tries again.
fn read_drafts(imap: &mut Imap, new: &[u32]) -> Result<Option<Vec<Fetched>>> {
    let uids = match imap.draft_uids() {
        Ok(uids) => uids,
        Err(e @ (Error::Network(_) | Error::Auth(_))) => return Err(e),
        Err(_) => return Ok(None),
    };
    let wanted: Vec<u32> = uids.into_iter().filter(|u| !new.contains(u)).collect();
    // ponytail: one fetch for all drafts. Gmail users have few drafts; batch like the bodies if that changes.
    Ok(Some(imap.fetch(&wanted, Part::Full)?))
}

/// Returns the current time in Unix seconds.
pub(crate) fn unix_now() -> i64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map_or(0, |d| d.as_secs() as i64)
}

/// Returns the current time in Unix milliseconds.
pub(crate) fn unix_now_ms() -> i64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map_or(0, |d| d.as_millis() as i64)
}

/// Writes one fetched message of `mailbox`. Marks the recipients of sent mail as mailed by the user. A message with
/// the `Message-ID` of an outbox row replaces that row, in the same transaction.
///
/// Gmail drafts are in All Mail with the `\Draft` label. They are kept, and only the Drafts view lists them. A
/// draft that the app replaced or deleted is left out: a sync that read it before must not bring it back.
pub(crate) fn save(store: &Store, f: Fetched, full: bool, mailbox: Mailbox) -> Result<()> {
    if f.labels.iter().chain(&f.flags).any(|t| t == "\\Draft") && store.is_dropped_draft(f.msgid)? {
        return Ok(());
    }
    let parsed = mime::parse(f.body.as_deref().unwrap_or_default());
    let domain = parsed
        .from_address
        .rsplit_once('@')
        .map(|(_, d)| d.to_lowercase());
    let dmarc_pass =
        domain.is_some_and(|d| mime::gmail_dmarc_pass(f.body.as_deref().unwrap_or_default(), &d));
    let sent = f.labels.iter().any(|l| l == "\\Sent");
    let message = StoredMessage {
        gm_msgid: f.msgid,
        gm_thrid: f.thrid,
        uid: f.uid,
        labels: f.labels,
        flags: f.flags,
        snippet: mime::snippet(&parsed),
        // The store applies the sender override when it lists messages.
        category: smart::categorize(&parsed, None),
        has_attachments: !parsed.attachments.is_empty(),
        // The time Gmail received it, as Spark sorts. Mail without it keeps its Date header.
        date: f.received.unwrap_or(parsed.date),
        from_name: parsed.from_name,
        from_address: parsed.from_address,
        to: parsed.to,
        cc: parsed.cc,
        subject: parsed.subject,
        message_id_header: parsed.message_id,
        // In-Reply-To counts too, so a draft that has only it links to its thread.
        references: parsed
            .references
            .into_iter()
            .chain(parsed.in_reply_to)
            .collect(),
        raw: if full { f.body } else { None },
    };
    store.in_tx(|| {
        // Gmail's copy of a message that Leaf Mail sent takes the place of its outbox row, and keeps its id.
        if (message.gm_msgid as i64) > 0
            && let Some(header) = &message.message_id_header
        {
            store.adopt_outbox_copy(header, message.gm_msgid)?;
        }
        store.upsert_in(&message, mailbox)?;
        if dmarc_pass {
            store.set_dmarc_pass(message.gm_msgid)?;
        }

        if sent {
            for address in message.to.iter().chain(&message.cc) {
                let mut row = store.sender(address)?;
                if !row.mailed_by_user {
                    row.mailed_by_user = true;
                    store.set_sender(address, &row)?;
                }
            }
        }
        Ok(())
    })
}

/// Stores the full RFC 822 bytes of a message.
///
/// Computes the snippet, the attachment flag and the category again from the full message. The
/// store applies the sender override when it lists messages.
pub fn store_body(store: &Store, id: MessageId, raw: &[u8]) -> Result<()> {
    let parsed = mime::parse(raw);
    store.set_body(
        id,
        raw,
        &mime::snippet(&parsed),
        smart::categorize(&parsed, None),
        !parsed.attachments.is_empty(),
    )
}

/// The account setting that says the stored mail has the times Gmail received it. Mail stored before v7 had
/// its Date header.
pub const RECEIVED_DATES: &str = "received_dates";

/// Once per account: sets the date of every stored All Mail message to its `INTERNALDATE`, so the list sorts by the
/// time Gmail received each message. A failure leaves the setting unset, so the next sync tries again. Gives the
/// count of changed messages, so the list sorts again at once.
fn backfill_received(session: &mut impl Session, store: &Store) -> Result<usize> {
    if store.setting(RECEIVED_DATES)?.as_deref() == Some("1") {
        return Ok(0);
    }
    let uids = store.uids()?;
    let dates = session.with(|imap| imap.internal_dates(&uids))?;
    let changed = store.set_received_dates(&dates)?;
    store.set_setting(RECEIVED_DATES, "1")?;
    Ok(changed)
}

/// Setting that keeps the version of the categorizer rules that the stored categories come from.
pub const CATEGORIZER_VERSION_KEY: &str = "categorizer_version";
/// Version of the categorizer rules. Version 2 has Spark's rules. Version 3 also stores snippets without the
/// preheader filler. Version 4 marks Gmail reactions (`reaction`), so lists fold them into their message.
/// Version 5 marks Outlook reaction mail too, and reactions that name their message only in References.
pub const CATEGORIZER_VERSION: &str = "5";

/// Categorizes the stored mail again with the current rules, once per version of the rules, and stores the snippet
/// of each message with raw bytes again, so the preheader filler leaves the list too. Returns the number of
/// messages with a changed category.
///
/// All of it is one transaction, with the version setting: an error leaves the old categories and the next
/// start runs it again. It changes only `messages.category` and `messages.snippet`, so sender overrides, VIP senders and priority
/// threads stay. It sends no event.
pub fn recategorize(store: &Store) -> Result<usize> {
    if store.setting(CATEGORIZER_VERSION_KEY)?.as_deref() == Some(CATEGORIZER_VERSION) {
        return Ok(0);
    }
    store.in_tx(|| {
        let mut changed = 0;
        for input in store.category_inputs()? {
            let raw = if input.has_raw {
                store.raw(input.id)?
            } else {
                None
            };
            let facts = stored_facts(&input, raw.as_deref());
            if raw.is_some() {
                store.set_snippet(input.id, &mime::snippet(&facts))?;
            }
            let category = smart::categorize(&facts, None);
            if category != input.category {
                store.set_category(input.id, category)?;
                changed += 1;
            }
        }
        store.set_setting(CATEGORIZER_VERSION_KEY, CATEGORIZER_VERSION)?;
        Ok(changed)
    })
}

/// Gives the facts of a stored message for the categorizer.
///
/// A message with raw bytes is parsed again. A message without them gets its facts from the stored row and
/// the old category: v1 made Invitation only from a calendar part, Newsletter only from list headers, and
/// Notification only from automatic mail.
fn stored_facts(input: &CategoryInput, raw: Option<&[u8]>) -> mime::Parsed {
    if let Some(raw) = raw {
        return mime::parse(raw);
    }
    let mut p = mime::Parsed {
        from_address: input.from_address.clone(),
        from_name: input.from_name.clone(),
        subject: input.subject.clone(),
        has_calendar: input.category == Category::Invitation,
        ..mime::Parsed::default()
    };
    p.headers.list_id = input.category == Category::Newsletter;
    p.headers.auto_response_suppress = input.category == Category::Notification;
    // A reaction with no body stays a reaction, so a later version of the rules does not unfold it.
    if input.category == Category::Reaction {
        p.reaction = Some(String::new());
        p.in_reply_to = Some(String::new());
    }
    p
}

/// Runs an action on the server only.
pub fn apply_server(imap: &mut Imap, uids: &[u32], action: Action) -> Result<()> {
    match action {
        Action::Archive => imap.archive(uids),
        Action::MoveToInbox => imap.move_to_inbox(uids),
        Action::Trash => imap.trash(uids),
        Action::MarkRead | Action::MarkUnread => imap.set_seen(uids, action == Action::MarkRead),
        Action::Pin | Action::Unpin => imap.set_flagged(uids, action == Action::Pin),
    }
}

/// Makes the change of an action in the store only. Unknown ids are left out.
pub fn apply_store(store: &Store, ids: &[MessageId], action: Action) -> Result<()> {
    for (id, _) in store.ids_to_uids(ids)? {
        match action {
            Action::Archive => store.set_label(id, "\\Inbox", false)?,
            Action::MoveToInbox => store.set_label(id, "\\Inbox", true)?,
            Action::Trash => store.set_trashed(id, unix_now())?,
            Action::MarkRead | Action::MarkUnread => {
                store.set_flag(id, "\\Seen", action == Action::MarkRead)?
            }
            Action::Pin | Action::Unpin => {
                store.set_flag(id, "\\Flagged", action == Action::Pin)?
            }
        }
    }
    Ok(())
}
