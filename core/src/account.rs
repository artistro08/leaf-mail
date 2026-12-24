//! One signed-in account: its store, its sync thread, its IMAP session and its password.

use crate::compose::{self, ComposeKind, Outgoing};
use crate::creds::{Creds, GOOGLE_SERVICE};
use crate::imap::{Fetched, Imap, Part};
use crate::model::{
    Category, Error, Label, MessageId, Result, Section, ServerConfig, Summary, View,
};
use crate::oauth::{self, OAuthClient, Tokens};
use crate::service::{
    ActionKind, AppFile, DraftSaveRequest, Endpoints, EventSink, SendRequest, SenderAction,
    Unfinished, lock,
};
use crate::store::{Before, Field, Key, Mailbox, PendingChange, SenderCard, Snapshot, Store};
use crate::sync::{self, Action, Session, unix_now, unix_now_ms};
use crate::{mime, signatures, smtp};
use serde_json::{Value, json};
use std::collections::{BTreeMap, HashMap, HashSet};
use std::net::{Shutdown, TcpStream};
use std::panic::{AssertUnwindSafe, catch_unwind};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::mpsc::{Receiver, RecvTimeoutError, Sender, channel};
use std::sync::{Arc, Mutex};
use std::thread::{self, JoinHandle};
use std::time::{Duration, Instant};

/// Name of the store file in the folder of an account.
pub(crate) const DB_FILE: &str = "mail.db";

/// Extension of the marker file `accounts/<n>.deleted`. It marks a folder that a sign-out did not delete yet.
pub(crate) const DELETED: &str = "deleted";

/// Longest time that a close or a sign-out waits for a sync thread.
pub(crate) const STOP_WAIT: Duration = Duration::from_millis(500);

/// Time that an undo token lives after its server change became due. The undo toast closes in this time.
pub(crate) const UNDO_SLACK: Duration = Duration::from_secs(2);

/// Time that the undo of a user action lives: the session. After its server change went to Gmail, an undo sends the
/// inverse change.
// ponytail: 24 h stands for "the session"; the app drops older tokens when it closes.
pub(crate) const UNDO_SESSION: Duration = Duration::from_secs(24 * 60 * 60);

/// For each key that an action changed: the number of the last action and its time.
type Touches = HashMap<Key, (u64, Instant)>;

/// The undo data of one action in one account.
pub(crate) struct Undo {
    /// Number of the action in the account. A later action that changes the same key makes this undo gone.
    seq: u64,
    /// The notes of the earlier actions on the same keys. The undo puts them back, so those actions can be undone next.
    earlier: Touches,
    snapshot: Snapshot,
    /// The outbox row of a held send. Its undo deletes the row with the waiting send.
    outbox: Option<i64>,
}

/// Number of account colors. A color is a number from 0 to `COLORS - 1`.
pub(crate) const COLORS: u32 = 10;

/// Setting of the account color.
const COLOR: &str = "color";

/// Setting of the use counts of the commands of the command bar, as a JSON map.
const COMMAND_USE: &str = "command_use";

/// Setting of the sign-in of the account: `oauth` for Google sign-in (XOAUTH2). Missing or `password` for an app
/// password.
const AUTH: &str = "auth";

/// Setting that is `1` when the upgrade to Google sign-in could not delete the app password. The next start
/// deletes it.
pub(crate) const DELETE_PENDING: &str = "app_password_delete_pending";

/// Setting of the Google state of the account: `off` (or missing), `connected` or `reconnect`.
pub(crate) const GOOGLE_STATE: &str = "contacts";

/// Time before the end of an access token at which a new one is got.
const EARLY: Duration = Duration::from_secs(60);

/// The error of an OAuth account whose Google sign-in must be done again.
pub(crate) fn reconnect_error() -> Error {
    Error::Auth("Sign in with Google again.".into())
}

/// Gives the color of an account that has no color set: account 1 gets 0, account 2 gets 1, and so on.
pub(crate) fn default_color(number: u32) -> u32 {
    number.saturating_sub(1) % COLORS
}

/// Waits until the threads end, at most `STOP_WAIT`. Gives true when all ended.
pub(crate) fn wait_for(threads: &[JoinHandle<()>]) -> bool {
    wait_until(threads, Instant::now() + STOP_WAIT)
}

/// Waits until the threads end, at most until `end`. Gives true when all ended.
pub(crate) fn wait_until(threads: &[JoinHandle<()>], end: Instant) -> bool {
    while threads.iter().any(|t| !t.is_finished()) && Instant::now() < end {
        thread::sleep(Duration::from_millis(10));
    }
    threads.iter().all(JoinHandle::is_finished)
}

/// Deletes the folder of an account, then its marker. A missing folder is not an error.
pub(crate) fn remove_folder(dir: &Path) -> Result<()> {
    match std::fs::remove_dir_all(dir) {
        Err(e) if e.kind() != std::io::ErrorKind::NotFound => {
            return Err(Error::Storage(format!("cannot delete the store: {e}")));
        }
        _ => {}
    }
    let _ = std::fs::remove_file(dir.with_extension(DELETED));
    Ok(())
}

/// Settings that all accounts share.
pub(crate) struct Env {
    /// True for no network: no sync thread, and `sign_in` does not verify the password.
    pub(crate) offline: bool,
    pub(crate) imap: ServerConfig,
    pub(crate) smtp: ServerConfig,
    /// Time between two syncs.
    pub(crate) poll: Duration,
    /// True when each account keeps an IMAP IDLE connection, so new mail and changes come within seconds.
    pub(crate) idle: bool,
    /// Time that a server change of a user action waits, so the user can undo it.
    pub(crate) defer: Duration,
    pub(crate) creds: Creds,
    pub(crate) events: EventSink,
    /// Addresses of Google sign-in, the People API and the photo services.
    pub(crate) google: Endpoints,
    /// The HTTP client of Google and the photo services. `None` when the network is off.
    pub(crate) http: Option<reqwest::blocking::Client>,
    /// The app settings file. It holds the Google client ID.
    pub(crate) app: AppFile,
    /// The URL scheme of the app for the page after the Google sign-in.
    pub(crate) app_scheme: Option<String>,
    /// True when an offline send succeeds without SMTP. Only UI tests set it, with `debug_send_ok`.
    #[cfg(feature = "test-fixtures")]
    pub(crate) send_ok: AtomicBool,
    /// Time that a send waits for its undo, in milliseconds, in place of the Undo Send Timer. Only tests set it.
    #[cfg(feature = "test-fixtures")]
    pub(crate) send_hold_ms: Option<u64>,
    /// Time that the `thread` and `render_open` replies wait, in milliseconds. Only tests set it.
    #[cfg(feature = "test-fixtures")]
    pub(crate) open_delay_ms: Option<u64>,
}

impl Env {
    /// Gives the Google OAuth client: the ID from the app settings and the secret from Credential Manager.
    pub(crate) fn client(&self) -> Option<OAuthClient> {
        let id = self.app.client_id();
        if id.is_empty() {
            return None;
        }
        let secret = self
            .creds
            .get_in(crate::creds::CLIENT_SERVICE, crate::creds::CLIENT_SECRET)
            .ok()
            .flatten()?;
        Some(OAuthClient { id, secret })
    }
}

/// Work for the sync thread.
enum Job {
    Sync,
    /// Sends the waiting server changes that are due.
    Flush,
    /// Sends all waiting server changes, also those that wait for an undo, then ends the thread.
    Close,
    Stop,
}

/// Time from a sent server change to the next sync. A sync that ran during the change can write the
/// old server state over the local change. The next sync corrects it.
const SETTLE: Duration = Duration::from_secs(2);

/// Time from a delivered send to the next sync. Gmail files its copy in Sent in this time, and the copy then takes the
/// place of the outbox row.
const SEND_SETTLE: Duration = Duration::from_secs(3);

/// Store name of `ServerChange::ArchiveFrom`.
const ARCHIVE_FROM: &str = "archive_from";
/// Store name of `ServerChange::ReportSpam`.
const REPORT_SPAM: &str = "report_spam";
/// Store name of `ServerChange::NotSpam`.
const NOT_SPAM: &str = "not_spam";
/// Store name of `ServerChange::Untrash`.
const UNTRASH: &str = "untrash";
/// Store name of `ServerChange::RemoveLabel`.
const REMOVE_LABEL: &str = "remove_label";
/// `address` of a queued `NotSpam` or `Untrash` that archives after the move. `NULL` or `inbox` keeps the inbox.
const TO_DONE: &str = "done";
/// See `TO_DONE`.
const TO_INBOX: &str = "inbox";
/// Store name of `ServerChange::MoveTo`.
const MOVE_TO: &str = "move_to";
/// Store name of `ServerChange::DeleteDraft`.
const DELETE_DRAFT: &str = "delete_draft";
/// Store name of `ServerChange::Send`.
const SEND: &str = "send";

/// A change that the sync thread makes on the server.
enum ServerChange {
    /// An action on messages of All Mail.
    Uids(Vec<u32>, Action),
    /// Archives all inbox mail from a sender, also the mail that is not in the store. Only v3 queued it (Block).
    /// The variant stays, so that its rows in the queue still run.
    ArchiveFrom(String),
    /// Moves messages from All Mail to Spam. The Gmail ids find the messages, because their UIDs change
    /// when they move.
    ReportSpam(Vec<u64>),
    /// Moves messages from Spam to the inbox, found by Gmail id. With false, archives them after the move (a late
    /// undo of a Spam that came from Done).
    NotSpam(Vec<u64>, bool),
    /// Moves messages from Trash back to All Mail, found by Gmail id, with the inbox when true (a late undo).
    Untrash(Vec<u64>, bool),
    /// Removes a user label from messages of All Mail (a late undo of a move).
    RemoveLabel(Vec<u32>, String),
    /// Adds a user label to messages of All Mail, then removes `\Inbox`.
    MoveTo(Vec<u32>, String),
    /// Deletes Gmail drafts from the Drafts folder, found by Gmail id: the old copies of saved drafts, and the drafts
    /// of sent or discarded mail.
    DeleteDraft(Vec<u64>),
    /// Sends the message of an outbox row by SMTP to `rcpt`, then deletes the Gmail drafts `drafts`. `flush` runs it
    /// with `deliver`, not on the IMAP session.
    Send {
        outbox: i64,
        rcpt: Vec<String>,
        drafts: Vec<u64>,
    },
}

impl ServerChange {
    /// Runs the change. Returns the new folder and UID of each message that moved, as Gmail id, folder and
    /// UID.
    fn run(&self, imap: &mut Imap) -> Result<Vec<(u64, Mailbox, u32)>> {
        let into = |moved: Vec<(u64, u32)>, mailbox| {
            moved
                .into_iter()
                .map(|(m, uid)| (m, mailbox, uid))
                .collect()
        };
        match self {
            ServerChange::Uids(uids, action) => {
                sync::apply_server(imap, uids, *action).map(|()| vec![])
            }
            ServerChange::ArchiveFrom(address) => imap.archive_from(address).map(|()| vec![]),
            ServerChange::ReportSpam(msgids) => Ok(into(imap.report_spam(msgids)?, Mailbox::Spam)),
            ServerChange::NotSpam(msgids, inbox) => {
                Ok(into(imap.not_spam_to(msgids, *inbox)?, Mailbox::All))
            }
            ServerChange::Untrash(msgids, inbox) => {
                Ok(into(imap.untrash(msgids, *inbox)?, Mailbox::All))
            }
            ServerChange::RemoveLabel(uids, label) => {
                imap.remove_label(uids, label).map(|()| vec![])
            }
            ServerChange::MoveTo(uids, label) => {
                imap.add_label(uids, label)?;
                imap.archive(uids).map(|()| vec![])
            }
            ServerChange::DeleteDraft(msgids) => {
                for &msgid in msgids {
                    imap.delete_draft(msgid)?;
                }
                Ok(vec![])
            }
            ServerChange::Send { .. } => Err(Error::Invalid("a send does not run on IMAP".into())),
        }
    }

    /// Adds the change to the queue in the store and returns its id. The change can go to the server from
    /// `due_at` on, in Unix milliseconds. The queue survives a restart of the app. An empty change adds nothing.
    ///
    /// The queue runs in order, so "Not spam" after "Report spam" finds the message in Spam and moves it
    /// back. Both find it by Gmail id.
    fn queue(&self, store: &Store, due_at: i64) -> Result<Option<i64>> {
        let id = match self {
            ServerChange::Uids(uids, _)
            | ServerChange::MoveTo(uids, _)
            | ServerChange::RemoveLabel(uids, _)
                if uids.is_empty() =>
            {
                return Ok(None);
            }
            ServerChange::Uids(uids, action) => {
                store.push_pending(uids, action.as_str(), None, due_at)?
            }
            ServerChange::ArchiveFrom(address) => {
                store.push_pending(&[], ARCHIVE_FROM, Some(address), due_at)?
            }
            ServerChange::ReportSpam(msgids)
            | ServerChange::NotSpam(msgids, _)
            | ServerChange::Untrash(msgids, _)
            | ServerChange::DeleteDraft(msgids)
                if msgids.is_empty() =>
            {
                return Ok(None);
            }
            ServerChange::ReportSpam(msgids) => {
                store.push_pending_msgids(msgids, REPORT_SPAM, due_at)?
            }
            ServerChange::NotSpam(msgids, inbox) => {
                let to = if *inbox { None } else { Some(TO_DONE) };
                store.push_pending_msgids_to(msgids, NOT_SPAM, to, due_at)?
            }
            ServerChange::Untrash(msgids, inbox) => {
                let to = if *inbox { TO_INBOX } else { TO_DONE };
                store.push_pending_msgids_to(msgids, UNTRASH, Some(to), due_at)?
            }
            ServerChange::RemoveLabel(uids, label) => {
                store.push_pending(uids, REMOVE_LABEL, Some(label), due_at)?
            }
            ServerChange::MoveTo(uids, label) => {
                store.push_pending(uids, MOVE_TO, Some(label), due_at)?
            }
            ServerChange::DeleteDraft(msgids) => {
                store.push_pending_msgids(msgids, DELETE_DRAFT, due_at)?
            }
            ServerChange::Send {
                outbox,
                rcpt,
                drafts,
            } => {
                let address = json!({"outbox": outbox, "rcpt": rcpt}).to_string();
                store.push_send(&address, drafts, due_at)?
            }
        };
        Ok(Some(id))
    }

    /// Reads a change from the queue. Gives `None` for a row that this version does not know.
    fn from_row(row: &PendingChange) -> Option<ServerChange> {
        match (row.action.as_str(), &row.address) {
            (ARCHIVE_FROM, Some(address)) => Some(ServerChange::ArchiveFrom(address.clone())),
            (REPORT_SPAM, _) => Some(ServerChange::ReportSpam(row.msgids.clone())),
            (NOT_SPAM, to) => Some(ServerChange::NotSpam(
                row.msgids.clone(),
                to.as_deref() != Some(TO_DONE),
            )),
            (UNTRASH, to) => Some(ServerChange::Untrash(
                row.msgids.clone(),
                to.as_deref() != Some(TO_DONE),
            )),
            (REMOVE_LABEL, Some(label)) => {
                Some(ServerChange::RemoveLabel(row.uids.clone(), label.clone()))
            }
            (MOVE_TO, Some(label)) => Some(ServerChange::MoveTo(row.uids.clone(), label.clone())),
            (DELETE_DRAFT, _) => Some(ServerChange::DeleteDraft(row.msgids.clone())),
            (SEND, Some(address)) => {
                let held: Value = serde_json::from_str(address).ok()?;
                Some(ServerChange::Send {
                    outbox: held["outbox"].as_i64()?,
                    rcpt: serde_json::from_value(held["rcpt"].clone()).ok()?,
                    drafts: row.msgids.clone(),
                })
            }
            (name, _) => Action::from_name(name).map(|a| ServerChange::Uids(row.uids.clone(), a)),
        }
    }
}

/// The server changes that take back an action whose changes went to Gmail: per message, only for the values that
/// differ now from `before`. `ids` gives the All Mail UID (0 while moving) and the Gmail id of each message.
///
/// Refuses a message that is still moving when a UID change needs it.
fn inverse_changes(
    before: &Snapshot,
    current: &Snapshot,
    ids: &HashMap<MessageId, (u32, u64)>,
) -> Result<Vec<ServerChange>> {
    let now = |id: MessageId, field: Field| {
        current
            .messages()
            .iter()
            .find(|(i, f, _)| *i == id && *f == field)
            .map(|m| &m.2)
    };
    let changed = |id: MessageId, field: Field| {
        before
            .messages()
            .iter()
            .find(|(i, f, _)| *i == id && *f == field)
            .is_some_and(|(_, _, b)| now(id, field).is_some_and(|n| n != b))
    };
    let was_on = |id: MessageId, field: Field| {
        before
            .messages()
            .iter()
            .find(|(i, f, _)| *i == id && *f == field)
            .is_some_and(|m| m.2 == Before::Tag(true))
    };
    let mut uids: BTreeMap<&'static str, (Action, Vec<u32>)> = BTreeMap::new();
    let mut untrash: [Vec<u64>; 2] = [Vec::new(), Vec::new()];
    let mut not_spam: [Vec<u64>; 2] = [Vec::new(), Vec::new()];
    let mut report_spam = Vec::new();
    let mut remove: BTreeMap<String, Vec<u32>> = BTreeMap::new();
    let uid_of = |id: MessageId| -> Result<u32> {
        match ids.get(&id) {
            Some(&(uid, _)) if uid > 0 => Ok(uid),
            _ => Err(Error::Invalid(
                "This message is still moving. Try again in a moment.".into(),
            )),
        }
    };
    let msgid_of = |id: MessageId| ids.get(&id).map_or(0, |m| m.1);
    let push = |list: &mut Vec<u64>, id: MessageId| {
        // A message with no Gmail id can't be found on the server.
        if msgid_of(id) != 0 {
            list.push(msgid_of(id));
        }
    };
    for (id, field, was) in before.messages() {
        let (id, field) = (*id, *field);
        if !changed(id, field) {
            continue;
        }
        // A folder change sets the inbox itself.
        let moves = changed(id, Field::Trashed) || changed(id, Field::Location);
        let inbox = usize::from(was_on(id, Field::Label("\\Inbox")));
        let action = match (field, was) {
            (Field::Label("\\Inbox"), _) if moves => None,
            (Field::Label("\\Inbox"), Before::Tag(true)) => Some(Action::MoveToInbox),
            (Field::Label("\\Inbox"), Before::Tag(false)) => Some(Action::Archive),
            (Field::Flag("\\Seen"), Before::Tag(true)) => Some(Action::MarkRead),
            (Field::Flag("\\Seen"), Before::Tag(false)) => Some(Action::MarkUnread),
            (Field::Flag("\\Flagged"), Before::Tag(true)) => Some(Action::Pin),
            (Field::Flag("\\Flagged"), Before::Tag(false)) => Some(Action::Unpin),
            (Field::Trashed, Before::Time(None)) => {
                push(&mut untrash[inbox], id);
                None
            }
            (Field::Location, Before::Location(mailbox, _)) if mailbox == "all" => {
                push(&mut not_spam[inbox], id);
                None
            }
            (Field::Location, Before::Location(..)) => {
                push(&mut report_spam, id);
                None
            }
            _ => None,
        };
        if let Some(action) = action {
            let uid = uid_of(id)?;
            uids.entry(action.as_str())
                .or_insert((action, Vec::new()))
                .1
                .push(uid);
        }
    }
    for (id, label, had) in before.labels() {
        let on = current
            .labels()
            .iter()
            .any(|(i, l, on)| i == id && l == label && *on);
        if !had && on {
            remove.entry(label.clone()).or_default().push(uid_of(*id)?);
        }
    }
    let mut changes: Vec<ServerChange> = uids
        .into_values()
        .map(|(action, uids)| ServerChange::Uids(uids, action))
        .collect();
    changes.extend(
        remove
            .into_iter()
            .map(|(label, uids)| ServerChange::RemoveLabel(uids, label)),
    );
    let [done, inbox] = untrash;
    changes.push(ServerChange::Untrash(inbox, true));
    changes.push(ServerChange::Untrash(done, false));
    let [done, inbox] = not_spam;
    changes.push(ServerChange::NotSpam(inbox, true));
    changes.push(ServerChange::NotSpam(done, false));
    changes.push(ServerChange::ReportSpam(report_spam));
    changes.retain(|c| {
        !matches!(c, ServerChange::Untrash(m, _) | ServerChange::NotSpam(m, _) | ServerChange::ReportSpam(m) if m.is_empty())
    });
    Ok(changes)
}

/// State that the sync thread and the calls share.
struct Shared {
    number: u32,
    email: String,
    env: Arc<Env>,
    db_path: PathBuf,
    /// The store connection of the calls. The sync thread has its own.
    store: Mutex<Store>,
    /// The app password. `None` until a sign-in or a saved password gives it.
    password: Mutex<Option<String>>,
    /// True when the account signs in with Google (XOAUTH2) and not with an app password.
    oauth: AtomicBool,
    /// True when Google refused the refresh token or the client changed. The mail of an OAuth account then stops
    /// until the next Google sign-in.
    reconnect: AtomicBool,
    /// The Google access token and the time to get a new one. The lock is held during a refresh, so only one
    /// refresh runs at a time.
    token: Mutex<Option<(String, Instant)>>,
    /// The one IMAP session. Syncs and calls that need the server take turns on it.
    session: Mutex<Option<Imap>>,
    /// A second handle of the socket of the session. `stop` shuts it down, so a command that waits
    /// for the server stops at once.
    socket: Mutex<Option<TcpStream>>,
    /// A second handle of the socket of the IDLE connection, for `stop`.
    idle_socket: Mutex<Option<TcpStream>>,
    /// True while a sync that IDLE asked for waits in the queue, so more changes do not queue more syncs.
    idle_sync_queued: AtomicBool,
    /// Set after a rejected login. The timer then stops syncing until the next sign in.
    auth_failed: AtomicBool,
    /// Set by `stop` and `delete`. No event goes out after it, and no new connection opens.
    closed: AtomicBool,
    /// The last sync state for the `accounts` op: `status`, and `error` for a failed sync.
    status: Mutex<Value>,
    /// The keys that the actions of the session changed.
    touches: Mutex<Touches>,
    /// Number of the last action.
    seq: AtomicU64,
    /// The held sends whose `send_failed` event went out, by queue id. Each failed send gets one event.
    failed_sends: Mutex<HashSet<i64>>,
    /// Set when a send went to SMTP. The sync thread then syncs after `SEND_SETTLE`.
    delivered: AtomicBool,
    /// Set by the first sync that got the mail after the start. Its new mail is mail that waited for the app.
    caught_up: AtomicBool,
}

impl Shared {
    /// Runs `f` on the IMAP session. Connects first when there is no session.
    ///
    /// An error drops the session, so the next call connects again. A network error on a session from
    /// an earlier call connects again and runs `f` once more, because the connection can be stale, for
    /// example after the PC slept. A rejected login sets `auth_failed`.
    // ponytail: one session per account. A call that needs the server waits for its turn.
    fn with_session<R>(&self, mut f: impl FnMut(&mut Imap) -> Result<R>) -> Result<R> {
        let mut session = lock(&self.session);
        // An OAuth account that must sign in again does not use the server, also not an open session.
        if self.blocked() {
            *session = None;
            return Err(reconnect_error());
        }
        let reused = session.is_some();
        match self.run_on(&mut session, &mut f) {
            Err(Error::Network(_)) if reused => self.run_on(&mut session, &mut f),
            result => result,
        }
    }

    fn run_on<R>(
        &self,
        session: &mut Option<Imap>,
        f: &mut impl FnMut(&mut Imap) -> Result<R>,
    ) -> Result<R> {
        let imap = match session {
            Some(imap) => imap,
            None => self.keep_socket(session.insert(self.connect(false)?)),
        };
        let result = f(imap);
        if result.is_err() {
            *session = None;
        }
        result
    }

    /// Opens a new IMAP connection with the login of the account. A rejected login sets `auth_failed`. The IDLE
    /// connection (`idle`) waits at most `IDLE_IO_TIMEOUT` for each step, so a stop during its connect ends soon.
    fn connect(&self, idle: bool) -> Result<Imap> {
        if self.closed.load(Ordering::SeqCst) {
            return Err(Error::Network("Leaf Mail is closing.".into()));
        }
        let cfg = &self.env.imap;
        let connected = match self.oauth.load(Ordering::SeqCst) {
            true => self.with_token(|token| match idle {
                true => Imap::connect_oauth_timed(cfg, &self.email, token, IDLE_IO_TIMEOUT),
                false => Imap::connect_oauth(cfg, &self.email, token),
            }),
            false => {
                let password = lock(&self.password)
                    .clone()
                    .ok_or_else(|| Error::Auth("Sign in again.".into()))?;
                match idle {
                    true => Imap::connect_timed(cfg, &self.email, &password, IDLE_IO_TIMEOUT),
                    false => Imap::connect(cfg, &self.email, &password),
                }
            }
        };
        if let Err(Error::Auth(_)) = &connected {
            self.auth_failed.store(true, Ordering::SeqCst);
        }
        connected
    }

    /// Sends the stored message `raw` by SMTP to `rcpt`, with the login of the account. Offline, test runs write it to
    /// `sent.eml` in the account folder after `debug_send_ok`; else offline is a network error.
    fn smtp_send(&self, rcpt: &[String], raw: &[u8]) -> Result<()> {
        if self.env.offline {
            #[cfg(feature = "test-fixtures")]
            if self.env.send_ok.load(Ordering::SeqCst) {
                let dir = self.db_path.parent().unwrap_or(Path::new("."));
                return std::fs::write(dir.join("sent.eml"), raw)
                    .map_err(|e| Error::Storage(e.to_string()));
            }
            return Err(Error::Network("Mail is offline.".into()));
        }
        if self.blocked() {
            return Err(reconnect_error());
        }
        let envelope = smtp::envelope(&self.email, rcpt)?;
        let cfg = &self.env.smtp;
        match self.oauth.load(Ordering::SeqCst) {
            true => self.with_token(|token| {
                smtp::send_raw(cfg, &self.email, smtp::Login::Token(token), &envelope, raw)
            }),
            false => {
                let password = lock(&self.password)
                    .clone()
                    .ok_or_else(|| Error::Auth("Sign in again.".into()))?;
                let login = smtp::Login::Password(&password);
                smtp::send_raw(cfg, &self.email, login, &envelope, raw)
            }
        }
    }

    /// True when the account is an OAuth account that must sign in with Google again.
    fn blocked(&self) -> bool {
        self.oauth.load(Ordering::SeqCst) && self.reconnect.load(Ordering::SeqCst)
    }

    /// Runs `f` with a Google access token. When the server refuses the token, `f` runs once more with a new one.
    fn with_token<R>(&self, mut f: impl FnMut(&str) -> Result<R>) -> Result<R> {
        let token = self.access_token(None)?;
        match f(&token) {
            Err(Error::Auth(_)) => f(&self.access_token(Some(&token))?),
            result => result,
        }
    }

    /// Gives a Google access token. A kept token that did not end and is not `rejected` comes back as it is.
    /// Else the stored refresh token gets a new one. When Google refuses the refresh token or the client, the
    /// account goes to the `reconnect` state.
    fn access_token(&self, rejected: Option<&str>) -> Result<String> {
        let mut kept = lock(&self.token);
        if let Some((token, end)) = &*kept
            && Instant::now() < *end
            && rejected != Some(token.as_str())
        {
            return Ok(token.clone());
        }
        *kept = None;
        if self.reconnect.load(Ordering::SeqCst) {
            return Err(reconnect_error());
        }
        let http = self
            .env
            .http
            .as_ref()
            .ok_or_else(|| Error::Network("Google sign-in needs the network.".into()))?;
        let Some(client) = self.env.client() else {
            self.refused();
            return Err(reconnect_error());
        };
        // No refresh token: an OAuth account lost it. For contacts only, a disconnect ran during this call.
        let Some(refresh) = self.env.creds.get_in(GOOGLE_SERVICE, &self.email)? else {
            if self.oauth.load(Ordering::SeqCst) {
                self.refused();
            }
            return Err(reconnect_error());
        };
        let Some(tokens) = oauth::refresh(http, &self.env.google, &client, &refresh)? else {
            // A new sign-in during the refresh stored a new token. It stays, and the state does not change.
            let current = self.env.creds.get_in(GOOGLE_SERVICE, &self.email)?;
            if current.as_deref() == Some(refresh.as_str()) {
                self.env.creds.delete_in(GOOGLE_SERVICE, &self.email)?;
                self.refused();
            }
            return Err(reconnect_error());
        };
        let _ = signatures::note_scope(&lock(&self.store), tokens.scope.as_deref());
        *kept = Some(token_end(&tokens));
        Ok(tokens.access_token)
    }

    /// Puts the account in the `reconnect` state and sends its events once. An OAuth account also stops its
    /// mail. An account with only contacts goes to `reconnect` only from `connected`.
    fn refused(&self) {
        let oauth = self.oauth.load(Ordering::SeqCst);
        let first = {
            let store = lock(&self.store);
            let connected =
                store.setting(GOOGLE_STATE).ok().flatten().as_deref() == Some("connected");
            if !oauth && !connected {
                return;
            }
            let _ = store.set_setting(GOOGLE_STATE, "reconnect");
            !self.reconnect.swap(true, Ordering::SeqCst)
        };
        if !first {
            return;
        }
        self.emit(json!({"event": "contacts_status", "state": "reconnect"}));
        if oauth {
            self.status_error(&reconnect_error());
        }
    }

    /// Keeps a second handle of the socket of a new session, for `stop`.
    fn keep_socket<'a>(&self, imap: &'a mut Imap) -> &'a mut Imap {
        *lock(&self.socket) = imap.socket().ok();
        imap
    }

    /// Sends an event with the number of the account.
    fn emit(&self, mut event: Value) {
        if !self.closed.load(Ordering::SeqCst) {
            event["account"] = json!(self.number);
            (self.env.events)(&event.to_string());
        }
    }

    fn changed(&self) {
        self.emit(json!({"event": "changed"}));
    }

    /// Time that an undo token lives.
    pub(crate) fn undo_keep(&self) -> Duration {
        UNDO_SESSION
    }

    /// Notes that one action changed `keys`. Gives the number of the action and the notes it replaced.
    fn touch(&self, keys: Vec<Key>) -> (u64, Touches) {
        let seq = self.seq.fetch_add(1, Ordering::SeqCst) + 1;
        let keep = self.undo_keep();
        let mut touches = lock(&self.touches);
        touches.retain(|_, (_, at)| at.elapsed() < keep);
        let now = Instant::now();
        let mut earlier = Touches::new();
        for key in keys {
            if let Some(note) = touches.insert(key.clone(), (seq, now)) {
                earlier.insert(key, note);
            }
        }
        (seq, earlier)
    }

    /// Takes back the note of an undone action. A key that a newer action changed keeps its newer note.
    fn untouch(&self, keys: Vec<Key>, undo: &Undo) {
        let mut touches = lock(&self.touches);
        for key in keys {
            if touches.get(&key).is_none_or(|&(seq, _)| seq != undo.seq) {
                continue;
            }
            match undo.earlier.get(&key) {
                Some(&note) => touches.insert(key, note),
                None => touches.remove(&key),
            };
        }
    }

    fn status(&self, state: &str) {
        *lock(&self.status) = json!({"status": state});
        self.emit(json!({"event": "sync_status", "state": state}));
    }

    fn status_error(&self, error: &Error) {
        if matches!(error, Error::Auth(_)) {
            self.auth_failed.store(true, Ordering::SeqCst);
        }
        *lock(&self.status) = json!({"status": "error", "error": error});
        self.emit(json!({"event": "sync_status", "state": "error", "error": error}));
    }
}

impl Session for &Shared {
    fn with<R>(&mut self, f: impl FnMut(&mut Imap) -> Result<R>) -> Result<R> {
        self.with_session(f)
    }
}

/// The sync thread and its job queue.
struct Worker {
    jobs: Sender<Job>,
    handle: JoinHandle<()>,
}

/// Sends the waiting server changes that are due, in order. Returns the number sent.
///
/// A moved message gets its new UID from the reply of the move. A network or login error keeps the change
/// for the next try. Another error means that the server refused the change. The store then gets the server
/// state of the messages, and the change is dropped.
///
/// When that read fails too, a change on UIDs stays for the next flush, at most `TRIES` times. Then its
/// messages lose their UIDs, and the next sync finds them by Gmail id and reads their server state. Other
/// changes leave rows without a UID, so the sync does the same for them at once.
fn flush(shared: &Shared, store: &Store) -> Result<usize> {
    /// Number of tries of a refused change whose read of the server state fails.
    const TRIES: u32 = 5;

    let mut sent = 0;
    while let Some(row) = store.first_pending(unix_now_ms())? {
        let Some(change) = ServerChange::from_row(&row) else {
            store.delete_pending(row.id)?;
            continue;
        };
        if let ServerChange::Send {
            outbox,
            rcpt,
            drafts,
        } = &change
        {
            deliver(shared, store, row.id, *outbox, rcpt, drafts)?;
            sent += 1;
            continue;
        }
        match shared.with_session(|imap| change.run(imap)) {
            Ok(moved) => {
                store.in_tx(|| {
                    for (msgid, mailbox, uid) in moved {
                        store.set_moved_uid(msgid, mailbox, uid)?;
                    }
                    store.delete_pending(row.id)
                })?;
                sent += 1;
            }
            Err(e @ (Error::Network(_) | Error::Auth(_))) => return Err(e),
            Err(e) => {
                // A refused "Not spam" or block needs no read. The mail of a refused "Not spam" is still in
                // Spam. Its row has no UID now, so the next sync finds it there by Gmail id.
                let reconciled = match &change {
                    ServerChange::Uids(uids, _)
                    | ServerChange::MoveTo(uids, _)
                    | ServerChange::RemoveLabel(uids, _) => reconcile(shared, store, uids).is_ok(),
                    ServerChange::ReportSpam(msgids) => shared
                        .with_session(|imap| imap.find_msgids(msgids))
                        .and_then(|uids| reconcile(shared, store, &uids))
                        .is_ok(),
                    ServerChange::ArchiveFrom(_)
                    | ServerChange::NotSpam(..)
                    | ServerChange::Untrash(..) => true,
                    // A draft delete changes no row, so there is nothing to read. It tries again.
                    ServerChange::DeleteDraft(_) => false,
                    ServerChange::Send { .. } => unreachable!("a send returns before the IMAP run"),
                };
                match &change {
                    _ if reconciled => {
                        store.delete_pending(row.id)?;
                        shared.changed();
                    }
                    ServerChange::Uids(uids, _) | ServerChange::MoveTo(uids, _) => {
                        if store.count_attempt(row.id)? >= TRIES {
                            store.in_tx(|| {
                                store.forget_uids(uids)?;
                                store.delete_pending(row.id)
                            })?;
                        }
                    }
                    // After the last try, the old draft stays in Gmail. That loses no text.
                    ServerChange::DeleteDraft(_) => {
                        if store.count_attempt(row.id)? >= TRIES {
                            store.delete_pending(row.id)?;
                        }
                    }
                    // The rows of a refused "Report spam" have no UID, so the next sync finds them.
                    _ => store.delete_pending(row.id)?,
                }
                return Err(e);
            }
        }
    }
    Ok(sent)
}

/// Sends a held message: the stored bytes of its outbox row, by SMTP, to `rcpt`. A send that Undo took back has no
/// outbox row, so its queue row only goes. The message is never built again, so a send after a restart is the same
/// message. No path loses it: it is sent, it waits in the queue, or it is in Gmail Drafts.
///
/// - SMTP accepted it: the queue row and the Gmail drafts `drafts` go, and the outbox row stays until Gmail's copy
///   comes.
/// - No answer, a temporary reply or a refused login: the send waits for the next sync (`Store::park_send`), and the
///   flush and the sync go on, as SMTP is not the IMAP server. One `send_failed` event of kind `network` goes out for
///   each message. A refused app password asks to sign in again instead.
/// - Gmail refused it: the sent text, with its Bcc, goes to Gmail Drafts and the old drafts `drafts` go, as they can
///   be older than the sent text. Then the outbox and queue rows go, and `send_failed` of kind `refused` goes out.
///   When Drafts does not take it, the send waits for the next sync and tries again.
fn deliver(
    shared: &Shared,
    store: &Store,
    id: i64,
    outbox: i64,
    rcpt: &[String],
    drafts: &[u64],
) -> Result<()> {
    let Some(raw) = store.outbox_raw(outbox)? else {
        return store.delete_pending(id);
    };
    let parsed = mime::parse(&raw);
    let subject = parsed.subject.clone();
    match shared.smtp_send(rcpt, &raw) {
        Ok(()) => {
            store.in_tx(|| {
                store.delete_pending(id)?;
                remove_drafts(shared, store, drafts)
            })?;
            lock(&shared.failed_sends).remove(&id);
            shared.delivered.store(true, Ordering::SeqCst);
            shared.changed();
            Ok(())
        }
        Err(e @ (Error::Network(_) | Error::Auth(_))) => {
            store.park_send(id)?;
            if matches!(e, Error::Auth(_)) && !shared.oauth.load(Ordering::SeqCst) {
                shared.status_error(&e);
            } else if lock(&shared.failed_sends).insert(id) {
                shared.emit(
                    json!({"event": "send_failed", "subject": subject, "kind": "network", "error": e}),
                );
            }
            Ok(())
        }
        Err(e) => {
            // The stored message has no Bcc line: the recipients that are not in To or Cc are the Bcc.
            let bcc: Vec<&str> = rcpt
                .iter()
                .map(String::as_str)
                .filter(|r| {
                    let r = r.to_lowercase();
                    !parsed.to.contains(&r) && !parsed.cc.contains(&r)
                })
                .collect();
            let mut copy = match bcc.is_empty() {
                true => Vec::new(),
                false => format!("Bcc: {}\r\n", bcc.join(", ")).into_bytes(),
            };
            copy.extend_from_slice(&raw);
            if let Err(append) = shared.with_session(|imap| imap.append_draft(&copy)) {
                eprintln!("a refused send did not go to Drafts yet: {append}");
                return store.park_send(id);
            }
            store.in_tx(|| {
                store.delete_pending(id)?;
                store.remove_outbox(outbox)?;
                remove_drafts(shared, store, drafts)
            })?;
            lock(&shared.failed_sends).remove(&id);
            eprintln!("Gmail refused a send: {e}");
            shared.emit(json!({"event": "send_failed", "subject": subject, "kind": "refused"}));
            shared.changed();
            Ok(())
        }
    }
}

/// Removes the Gmail drafts `drafts` of a send from the store, and queues their delete on Gmail.
fn remove_drafts(shared: &Shared, store: &Store, drafts: &[u64]) -> Result<()> {
    for &draft in drafts {
        store.remove_draft(draft)?;
    }
    match shared.env.offline || drafts.is_empty() {
        true => Ok(()),
        false => ServerChange::DeleteDraft(drafts.to_vec())
            .queue(store, 0)
            .map(drop),
    }
}

/// Delivers the held send `id` of an offline account when it is due, as `flush` does online. Offline no sync thread
/// runs, so a timer thread calls it at the due time. A send that Undo took back is not in the queue any more.
fn deliver_held(shared: &Shared, id: i64) {
    let store = lock(&shared.store);
    let row = match store.take_pending(Some(id), unix_now_ms()) {
        Ok(Some(row)) => row,
        _ => return,
    };
    if let Some(ServerChange::Send {
        outbox,
        rcpt,
        drafts,
    }) = ServerChange::from_row(&row)
    {
        let _ = deliver(shared, &store, row.id, outbox, &rcpt, &drafts);
    }
}

/// Writes the server labels and flags of the All Mail messages to the store. A message that the store has
/// in Spam goes back to All Mail.
fn reconcile(shared: &Shared, store: &Store, uids: &[u32]) -> Result<()> {
    for f in shared.with_session(|imap| imap.meta(uids))? {
        store.set_location(f.msgid, Mailbox::All, f.uid)?;
        store.set_labels(f.msgid, &f.labels)?;
        store.set_flags(f.msgid, &f.flags)?;
    }
    Ok(())
}

/// Reads a draft id of the app: the Gmail id as a string.
fn parse_draft_id(text: &str) -> Result<u64> {
    text.parse()
        .map_err(|_| Error::Invalid(format!("not a draft id: {text}")))
}

/// Gives the access token of `tokens` and the time to get a new one.
fn token_end(tokens: &Tokens) -> (String, Instant) {
    let life = Duration::from_secs(tokens.expires_in).saturating_sub(EARLY);
    (tokens.access_token.clone(), Instant::now() + life)
}

/// Body of the sync thread. It owns its own store connection.
///
/// The thread wakes for the next sync, and for the next server change that becomes due. After a failed flush, a
/// due change waits for the next sync or the next job, so the thread does not try again at once.
fn run_worker(shared: Arc<Shared>, jobs: Receiver<Job>) {
    let store = match Store::open(&shared.db_path) {
        Ok(store) => store,
        Err(e) => return shared.status_error(&e),
    };
    // The first sync runs at once. It also sends the changes that waited from an earlier run.
    let mut next_sync = Instant::now();
    let mut held = false;
    loop {
        let wake = match store.next_due() {
            Ok(Some(due)) if !held => {
                let wait = due.saturating_sub(unix_now_ms()).max(0) as u64;
                next_sync.min(Instant::now() + Duration::from_millis(wait))
            }
            _ => next_sync,
        };
        match jobs.recv_timeout(wake.saturating_duration_since(Instant::now())) {
            Ok(Job::Flush) => held = !flush_due(&shared, &store, &mut next_sync),
            Err(RecvTimeoutError::Timeout) if Instant::now() < next_sync => {
                held = !flush_due(&shared, &store, &mut next_sync);
            }
            Ok(Job::Sync) => {
                // From here a new IDLE change queues a new sync, as this one may read the server before it.
                shared.idle_sync_queued.store(false, Ordering::SeqCst);
                tick(&shared, &store);
                held = false;
                next_sync = Instant::now() + after_sync(&shared);
            }
            Err(RecvTimeoutError::Timeout) => {
                if !shared.auth_failed.load(Ordering::SeqCst) {
                    tick(&shared, &store);
                }
                held = false;
                next_sync = Instant::now() + after_sync(&shared);
            }
            Ok(Job::Close) => {
                if !shared.auth_failed.load(Ordering::SeqCst) {
                    guarded(&shared, || {
                        store.make_all_due()?;
                        flush(&shared, &store)
                    });
                }
                return;
            }
            Ok(Job::Stop) | Err(RecvTimeoutError::Disconnected) => return,
        }
    }
}

/// Longest time on one IDLE connection. Gmail ends an IDLE after about 29 minutes, so a new connection starts before.
const IDLE_REFRESH: Duration = Duration::from_secs(25 * 60);
/// Wait before a new IDLE connection after the first error. Each error after it doubles the wait.
const IDLE_RETRY: Duration = Duration::from_secs(5);
/// Longest wait before a new IDLE connection.
const IDLE_RETRY_MAX: Duration = Duration::from_secs(5 * 60);
/// Longest connect, and longest wait for each read and write, of the IDLE connection while it connects.
const IDLE_IO_TIMEOUT: Duration = Duration::from_secs(15);

/// Body of the IDLE thread of an account: a second IMAP connection that waits in IDLE (RFC 2177) on All Mail, and
/// asks the sync thread for a sync when Gmail reports new mail, a flag or label change or a reaction, so they come
/// within seconds, as in Spark. The poll of the sync thread stays as the fallback.
///
/// The connection starts again after `IDLE_REFRESH`. After an error the thread waits and connects again, with a wait
/// that doubles up to `IDLE_RETRY_MAX`. A rejected login waits for the next sign in. The thread ends when the account
/// stops (sign-out, delete, close) or its sync thread ends.
fn run_idle(shared: &Shared, jobs: &Sender<Job>) {
    let mut retry = IDLE_RETRY;
    while !shared.closed.load(Ordering::SeqCst) {
        if shared.auth_failed.load(Ordering::SeqCst) || shared.blocked() {
            idle_pause(shared, IDLE_RETRY);
            continue;
        }
        let result = idle_once(shared, jobs, &mut retry);
        // The copied handle goes with its connection, so a dead connection does not stay open through the backoff.
        lock(&shared.idle_socket).take();
        match result {
            Ok(true) => {}
            Ok(false) => return,
            Err(e) => {
                // The error is a network or protocol error, with no mail text.
                eprintln!("IDLE of account {} failed: {e}", shared.number);
                idle_pause(shared, retry);
                retry = (retry * 2).min(IDLE_RETRY_MAX);
            }
        }
    }
}

/// Connects and waits in IDLE until `IDLE_REFRESH` ends. Each change asks for a sync. Gives true when the time ended,
/// false when the sync thread ended or the account stopped.
fn idle_once(shared: &Shared, jobs: &Sender<Job>, retry: &mut Duration) -> Result<bool> {
    let mut imap = shared.connect(true)?;
    *lock(&shared.idle_socket) = imap.socket().ok();
    *retry = IDLE_RETRY;
    let end = Instant::now() + IDLE_REFRESH;
    while !shared.closed.load(Ordering::SeqCst) {
        let left = end.saturating_duration_since(Instant::now());
        // A stop ends the wait within a step of the IDLE, and the loop of `run_idle` then ends.
        if left.is_zero() || !imap.idle(left, || shared.closed.load(Ordering::SeqCst))? {
            return Ok(true);
        }
        // Changes that come while a sync waits in the queue go with that sync. A sync that runs already gets one
        // more after it, as it may have read the server before the change.
        if !shared.idle_sync_queued.swap(true, Ordering::SeqCst) && jobs.send(Job::Sync).is_err() {
            return Ok(false);
        }
    }
    Ok(false)
}

/// Waits `wait`, or less when the account stops.
fn idle_pause(shared: &Shared, wait: Duration) {
    let end = Instant::now() + wait;
    while !shared.closed.load(Ordering::SeqCst) && Instant::now() < end {
        thread::sleep(Duration::from_millis(200));
    }
}

/// Gives the time from a sync to the next one: `SEND_SETTLE` after a send went out during it, so Gmail's copy comes
/// soon, else the poll time.
fn after_sync(shared: &Shared) -> Duration {
    match shared.delivered.swap(false, Ordering::SeqCst) {
        true => SEND_SETTLE,
        false => shared.env.poll,
    }
}

/// Sends the due server changes. Gives false when the flush failed or cannot run. A sent change brings the next
/// sync nearer, so the store soon has the server state.
fn flush_due(shared: &Shared, store: &Store, next_sync: &mut Instant) -> bool {
    if shared.auth_failed.load(Ordering::SeqCst) {
        return false;
    }
    let done = guarded(shared, || flush(shared, store));
    // After a send, the sync waits longer, so Gmail's copy is in Sent when it runs.
    let settle = match shared.delivered.swap(false, Ordering::SeqCst) {
        true => Some(SEND_SETTLE),
        false => done.filter(|&sent| sent > 0).map(|_| SETTLE),
    };
    if let Some(settle) = settle {
        *next_sync = (*next_sync).min(Instant::now() + settle);
    }
    done.is_some()
}

/// Runs `f` and reports an error or a panic as a `sync_status` error. Returns `None` on failure.
fn guarded<R>(shared: &Shared, f: impl FnOnce() -> Result<R>) -> Option<R> {
    match catch_unwind(AssertUnwindSafe(f)) {
        Ok(Ok(value)) => Some(value),
        Ok(Err(e)) => {
            shared.status_error(&e);
            None
        }
        Err(_) => {
            shared.status_error(&Error::Invalid("the sync failed".into()));
            None
        }
    }
}

/// One sync: waiting server changes, new mail, then snoozes that end. New mail that lands in the Smart Inbox
/// gives one `new_mail` event with all its threads. The event of the first sync that works after the start has
/// `launch` true.
fn tick(shared: &Shared, store: &Store) {
    shared.status("syncing");
    let mut changed = false;
    let mut new_mail = Vec::new();
    let mut cleared = Vec::new();
    let mut launch = false;
    let done = guarded(shared, || {
        store.unpark_sends(unix_now_ms())?;
        // A refused change does not stop the sync. Its error shows after the sync.
        let refused = match flush(shared, store) {
            Err(e @ (Error::Network(_) | Error::Auth(_))) => return Err(e),
            other => other,
        };
        let report = sync::run(&mut &*shared, store)?;
        // A sync that fails, such as one before the Wi-Fi is up, leaves the waiting mail to the next one.
        launch = !shared.caught_up.swap(true, Ordering::SeqCst);
        changed = report.changed;
        new_mail = with_code_text(store, store.new_mail(&report.new_mail, unix_now())?);
        cleared = report.cleared;
        changed |= wake_snoozes(shared, store, unix_now())?;
        refused?;
        flush(shared, store)?;
        Ok(report.spam_error)
    });
    if changed {
        shared.changed();
    }
    emit_new_mail(shared, &new_mail, launch);
    emit_mail_cleared(shared, cleared);
    match done {
        Some(Some(warning)) => {
            *lock(&shared.status) = json!({"status": "idle"});
            shared.emit(json!({"event": "sync_status", "state": "idle", "warning": warning}));
        }
        Some(None) => shared.status("idle"),
        None => {}
    }
}

/// Gives `body` without a trailing `quote` and the blank line before it, or `None` when the body does not end with
/// them. Trailing white space does not count, as a save can drop it.
fn split_quote(body: &str, quote: &str) -> Option<String> {
    let quote = quote.trim_end();
    let rest = body
        .trim_end()
        .strip_suffix(quote)
        .filter(|_| !quote.is_empty())?;
    (rest.is_empty() || rest.ends_with("\n\n")).then(|| rest.trim_end_matches('\n').to_owned())
}

/// True when `text` starts a quote of a reply: a `>` line, or an "On ..., ... wrote:" line before a `>` line.
fn is_quote_start(text: &str) -> bool {
    let mut lines = text.lines();
    match lines.next() {
        Some(first) if first.starts_with('>') => true,
        Some(first) => {
            first.trim_end().ends_with("wrote:") && lines.next().is_some_and(|l| l.starts_with('>'))
        }
        None => false,
    }
}

/// Gives each thread of `new_mail` with its `code_text` (see `mime::code_text`) and its attachment kind (see
/// `mime::attachment_kind`). A message without stored raw bytes gives the subject only and `none`.
fn with_code_text(store: &Store, new_mail: Vec<Summary>) -> Vec<(Summary, String, &'static str)> {
    new_mail
        .into_iter()
        .map(|s| {
            let parsed = store
                .raw(s.id)
                .ok()
                .flatten()
                .map(|raw| mime::parse(&raw))
                .unwrap_or_default();
            let text = mime::code_text(&s.subject, &parsed);
            let kind = mime::attachment_kind(&parsed);
            (s, text, kind)
        })
        .collect()
}

/// Sends one `new_mail` event with all the threads of `new_mail`. No threads send nothing. `launch` tells that the
/// mail arrived before the app started, so it needs no notification.
fn emit_new_mail(shared: &Shared, new_mail: &[(Summary, String, &'static str)], launch: bool) {
    if new_mail.is_empty() {
        return;
    }
    let threads: Vec<Value> = new_mail
        .iter()
        .map(|(s, code_text, attachments)| {
            let from = if s.from_name.is_empty() {
                &s.from_address
            } else {
                &s.from_name
            };
            json!({
                "id": s.id,
                "thread_id": s.thread_id,
                "from": from,
                "from_address": s.from_address,
                "subject": s.subject,
                "snippet": s.snippet,
                "code_text": code_text,
                "attachments": attachments,
                "date": s.date,
            })
        })
        .collect();
    shared.emit(json!({"event": "new_mail", "threads": threads, "launch": launch}));
}

/// Sends one `mail_cleared` event with `threads`: threads that have no unread mail in the inbox now, so their
/// notifications go. No threads send nothing.
fn emit_mail_cleared(shared: &Shared, threads: Vec<i64>) {
    if threads.is_empty() {
        return;
    }
    shared.emit(json!({"event": "mail_cleared", "thread_ids": threads}));
}

/// Ends the snoozes that are due at `now` in the store, and queues the server change that marks them unread. Returns
/// true when a snooze ended.
///
/// The server must lose `\Seen` too. Otherwise a later flag sync makes the message read again.
fn wake_snoozes(shared: &Shared, store: &Store, now: i64) -> Result<bool> {
    // Most calls find nothing. They only read, so `list` does not wait for the write lock.
    if store.due_snoozes(now)?.is_empty() {
        return Ok(false);
    }
    let ids = store.in_tx(|| {
        let ids = store.wake_snoozes(now)?;
        let uids = store.ids_to_uids(&ids)?.into_iter().map(|p| p.1).collect();
        ServerChange::Uids(uids, Action::MarkUnread).queue(store, 0)?;
        Ok(ids)
    })?;
    shared.touch(seen_keys(&ids));
    Ok(!ids.is_empty())
}

/// Gives the keys of the read mark of messages.
fn seen_keys(ids: &[MessageId]) -> Vec<Key> {
    ids.iter()
        .map(|&id| Key::Message(id, Field::Flag("\\Seen")))
        .collect()
}

/// Gives the parts of a message that an action changes.
fn fields_of(kind: ActionKind) -> &'static [Field] {
    const INBOX: Field = Field::Label("\\Inbox");
    match kind {
        ActionKind::Archive | ActionKind::MoveToInbox => &[INBOX],
        ActionKind::Trash => &[INBOX, Field::Label("\\Trash"), Field::Trashed],
        ActionKind::MarkRead | ActionKind::MarkUnread => &[Field::Flag("\\Seen")],
        ActionKind::Pin | ActionKind::Unpin => &[Field::Flag("\\Flagged")],
        ActionKind::Snooze => &[Field::Snooze, Field::Flag("\\Seen")],
        ActionKind::Unsnooze => &[Field::Snooze],
        ActionKind::Priority | ActionKind::Unpriority => &[],
        ActionKind::ReportSpam | ActionKind::NotSpam => &[Field::Location, Field::Snooze, INBOX],
    }
}

/// One account: its folder `accounts/<n>`, its store, its sync thread and its password.
pub(crate) struct Account {
    shared: Arc<Shared>,
    dir: PathBuf,
    worker: Mutex<Option<Worker>>,
}

impl Account {
    fn new(env: Arc<Env>, number: u32, dir: &Path, email: String, store: Store) -> Account {
        // A Credential Manager failure must not stop the app. The sync then asks to sign in again.
        let oauth = store.setting(AUTH).ok().flatten().as_deref() == Some("oauth");
        // An OAuth account uses no app password. Only the one of its own upgrade, whose delete failed, goes now.
        let password = match oauth {
            true => {
                if store.setting(DELETE_PENDING).ok().flatten().as_deref() == Some("1")
                    && env.creds.delete(&email).is_ok()
                {
                    let _ = store.set_setting(DELETE_PENDING, "");
                }
                None
            }
            false => env.creds.get(&email).ok().flatten(),
        };
        let reconnect = store.setting(GOOGLE_STATE).ok().flatten().as_deref() == Some("reconnect");
        Account {
            shared: Arc::new(Shared {
                number,
                email,
                env,
                db_path: dir.join(DB_FILE),
                store: Mutex::new(store),
                password: Mutex::new(password),
                oauth: AtomicBool::new(oauth),
                reconnect: AtomicBool::new(reconnect),
                token: Mutex::new(None),
                session: Mutex::new(None),
                socket: Mutex::new(None),
                idle_socket: Mutex::new(None),
                idle_sync_queued: AtomicBool::new(false),
                auth_failed: AtomicBool::new(false),
                closed: AtomicBool::new(false),
                status: Mutex::new(json!({"status": "idle"})),
                touches: Mutex::new(HashMap::new()),
                seq: AtomicU64::new(0),
                failed_sends: Mutex::new(HashSet::new()),
                delivered: AtomicBool::new(false),
                caught_up: AtomicBool::new(false),
            }),
            dir: dir.to_owned(),
            worker: Mutex::new(None),
        }
    }

    /// Opens the account in `dir`. Gives `None` when the folder has no store with an account address. Call
    /// `start` to start its sync.
    pub(crate) fn open(env: Arc<Env>, number: u32, dir: &Path) -> Result<Option<Account>> {
        let path = dir.join(DB_FILE);
        // `Store::open` makes a new file, so check first.
        if !path.is_file() {
            return Ok(None);
        }
        let store = Store::open(&path)?;
        let Some(email) = store.setting("account")? else {
            return Ok(None);
        };
        // No undo token lives longer than the app, so the changes left by an earlier run go at once.
        store.make_all_due()?;
        // Once after an upgrade of the categorizer rules. It sends no `new_mail` event. An error rolls the
        // transaction back and keeps the old categories, and the next start tries again.
        if let Err(e) = sync::recategorize(&store) {
            // ponytail: the core has no log channel, so stderr only; add a log event if the app needs it.
            eprintln!("recategorize of {} failed: {e}", path.display());
        }
        Ok(Some(Account::new(env, number, dir, email, store)))
    }

    /// Starts the sync of an opened account. Without a saved password, the first sync reports an auth error
    /// and the UI asks again.
    pub(crate) fn start(&self) -> Result<()> {
        self.start_sync()
    }

    /// Reports an error of a call that the caller did not return, as the sync state of the account.
    pub(crate) fn report(&self, error: &Error) {
        self.shared.status_error(error);
    }

    /// Sends an event of the account, with an optional state, as the sync or the photo lookup does. UI tests use it.
    #[cfg(feature = "test-fixtures")]
    pub(crate) fn debug_emit(&self, event: &str, state: Option<&str>) {
        self.shared.emit(json!({"event": event, "state": state}));
    }

    /// Makes the folder and the store of a new account. It has no password and no sync thread yet.
    pub(crate) fn create(env: Arc<Env>, number: u32, dir: &Path, email: &str) -> Result<Account> {
        let made = (|| {
            std::fs::create_dir_all(dir)
                .map_err(|e| Error::Storage(format!("cannot create the account folder: {e}")))?;
            let store = Store::open(&dir.join(DB_FILE))?;
            store.set_setting("account", email)?;
            // New mail gets the current rules at sync, so there is nothing to recategorize.
            store.set_setting(sync::CATEGORIZER_VERSION_KEY, sync::CATEGORIZER_VERSION)?;
            Ok(store)
        })();
        match made {
            Ok(store) => Ok(Account::new(env, number, dir, email.to_owned(), store)),
            Err(e) => {
                let _ = std::fs::remove_dir_all(dir);
                Err(e)
            }
        }
    }

    /// Gives the number of the account.
    pub(crate) fn number(&self) -> u32 {
        self.shared.number
    }

    /// Gives the Gmail address, in the spelling of the first sign-in.
    pub(crate) fn email(&self) -> &str {
        &self.shared.email
    }

    /// Gives the entry of the `accounts` op: number, address, sync state, the error of a failed sync, color, the
    /// sign-in (`password` or `oauth`) and its state (`ok` or `reconnect`).
    pub(crate) fn info(&self) -> Value {
        let mut info = lock(&self.shared.status).clone();
        info["account"] = json!(self.number());
        info["email"] = json!(self.email());
        info["color"] = json!(self.color());
        info["auth"] = json!(if self.oauth() { "oauth" } else { "password" });
        info["state"] = json!(if self.shared.blocked() {
            "reconnect"
        } else {
            "ok"
        });
        info
    }

    /// True when the account signs in with Google.
    pub(crate) fn oauth(&self) -> bool {
        self.shared.oauth.load(Ordering::SeqCst)
    }

    /// True when the account must sign in with Google again.
    pub(crate) fn reconnecting(&self) -> bool {
        self.shared.reconnect.load(Ordering::SeqCst)
    }

    /// Gives a Google access token. See `Shared::access_token`.
    pub(crate) fn access_token(&self, rejected: Option<&str>) -> Result<String> {
        self.shared.access_token(rejected)
    }

    /// Forgets the access token.
    pub(crate) fn forget_token(&self) {
        *lock(&self.shared.token) = None;
    }

    /// Forgets the access token, which belongs to the old OAuth client, and asks to sign in with Google again.
    pub(crate) fn client_changed(&self) {
        self.forget_token();
        self.shared.refused();
    }

    /// Switches the account to Google sign-in, or renews it, and starts the sync. It stores the refresh token,
    /// keeps the access token and clears the `reconnect` state. The local mail stays. `existing` is false for an
    /// account that the sign-in just made. Only an existing password account (an upgrade) deletes its app password.
    /// `session` is the IMAP session that verified the sign-in.
    pub(crate) fn set_oauth(
        &self,
        refresh: &str,
        tokens: &Tokens,
        session: Option<Imap>,
        existing: bool,
    ) -> Result<()> {
        let env = &self.shared.env;
        let upgrade = {
            // The token lock first (order token, then store): a refresh that runs waits, and when it ends refused,
            // it finds the new refresh token and changes nothing.
            let mut kept = lock(&self.shared.token);
            let upgrade = existing && !self.shared.oauth.load(Ordering::SeqCst);
            env.creds.set_in(GOOGLE_SERVICE, self.email(), refresh)?;
            let store = lock(&self.shared.store);
            store.in_tx(|| {
                store.set_setting(AUTH, "oauth")?;
                store.set_setting(GOOGLE_STATE, "connected")?;
                signatures::forget_scope(&store)?;
                signatures::note_scope(&store, tokens.scope.as_deref())
            })?;
            *kept = Some(token_end(tokens));
            self.shared.oauth.store(true, Ordering::SeqCst);
            self.shared.reconnect.store(false, Ordering::SeqCst);
            upgrade
        };
        if upgrade {
            *lock(&self.shared.password) = None;
            // The account works without the delete. A failure is marked, and the next start tries again.
            if env.creds.delete(self.email()).is_err() {
                let _ = self.with_store(|s| s.set_setting(DELETE_PENDING, "1"));
            }
        }
        if let Some(imap) = session {
            let mut current = lock(&self.shared.session);
            self.shared.keep_socket(current.insert(imap));
        }
        self.shared.auth_failed.store(false, Ordering::SeqCst);
        self.start_sync()
    }

    /// Gives the color of the account, from 0 to `COLORS - 1`.
    fn color(&self) -> u32 {
        let stored = lock(&self.shared.store).setting(COLOR).ok().flatten();
        stored
            .and_then(|v| v.parse().ok())
            .filter(|&c| c < COLORS)
            .unwrap_or_else(|| default_color(self.number()))
    }

    /// Sets the color of the account, from 0 to `COLORS - 1`.
    pub(crate) fn set_color(&self, color: u32) -> Result<()> {
        if color >= COLORS {
            return Err(Error::Invalid(format!(
                "Pick a color from 0 to {}.",
                COLORS - 1
            )));
        }
        lock(&self.shared.store).set_setting(COLOR, &color.to_string())?;
        self.shared.changed();
        Ok(())
    }

    /// Saves a verified password and starts the sync. `session` is the IMAP session that verified it.
    pub(crate) fn set_password(&self, password: String, session: Option<Imap>) -> Result<()> {
        if let Some(imap) = session {
            let mut current = lock(&self.shared.session);
            self.shared.keep_socket(current.insert(imap));
        }
        self.shared.env.creds.set(self.email(), &password)?;
        *lock(&self.shared.password) = Some(password);
        self.shared.auth_failed.store(false, Ordering::SeqCst);
        self.start_sync()
    }

    /// Deletes the saved password.
    pub(crate) fn delete_password(&self) -> Result<()> {
        self.shared.env.creds.delete(self.email())
    }

    fn start_sync(&self) -> Result<()> {
        if self.shared.env.offline {
            return Ok(());
        }
        let mut worker = lock(&self.worker);
        if let Some(worker) = &*worker {
            let _ = worker.jobs.send(Job::Sync);
            return Ok(());
        }
        let (jobs, receiver) = channel();
        let shared = self.shared.clone();
        let handle = thread::Builder::new()
            .name(format!("mail-sync-{}", self.number()))
            .spawn(move || run_worker(shared, receiver))
            .map_err(|e| Error::Invalid(format!("cannot start the sync thread: {e}")))?;
        // One IDLE connection per account. Without it, the poll of the sync thread still brings the mail.
        if self.shared.env.idle {
            let shared = self.shared.clone();
            let idle_jobs = jobs.clone();
            if let Err(e) = thread::Builder::new()
                .name(format!("mail-idle-{}", self.number()))
                .spawn(move || run_idle(&shared, &idle_jobs))
            {
                eprintln!(
                    "the IDLE thread of account {} did not start: {e}",
                    self.number()
                );
            }
        }
        *worker = Some(Worker { jobs, handle });
        Ok(())
    }

    /// Asks the sync thread to send all waiting server changes, also those that wait for an undo, and then end.
    pub(crate) fn send_close(&self) {
        self.send_job(Job::Close);
    }

    /// Returns true when a send of the account waits in its queue.
    pub(crate) fn has_sends(&self) -> bool {
        lock(&self.shared.store).has_sends().unwrap_or(false)
    }

    /// Returns true while the sync thread runs.
    pub(crate) fn running(&self) -> bool {
        lock(&self.worker)
            .as_ref()
            .is_some_and(|w| !w.handle.is_finished())
    }

    /// Stops all work of the account without a wait. No event goes out after this returns. Gives the sync
    /// thread, so the caller can wait for it.
    ///
    /// A server command that waits stops at once, because its socket shuts down.
    pub(crate) fn stop(&self) -> Option<JoinHandle<()>> {
        self.shared.closed.store(true, Ordering::SeqCst);
        for socket in [&self.shared.socket, &self.shared.idle_socket] {
            if let Some(socket) = lock(socket).take() {
                let _ = socket.shutdown(Shutdown::Both);
            }
        }
        let worker = lock(&self.worker).take()?;
        let _ = worker.jobs.send(Job::Stop);
        Some(worker.handle)
    }

    /// Stops the account, closes its store and deletes its folder.
    ///
    /// A marker file goes first, so the next start deletes a folder that this call cannot delete. A sync
    /// thread that does not stop in time keeps its store open. A helper thread then waits for it and
    /// deletes the folder.
    pub(crate) fn delete(&self) -> Result<()> {
        std::fs::write(self.dir.with_extension(DELETED), b"")
            .map_err(|e| Error::Storage(format!("cannot delete the store: {e}")))?;
        let worker = self.stop();
        // A sync that waits for the server holds the session. It drops the session when its socket fails.
        if let Ok(mut session) = self.shared.session.try_lock() {
            *session = None;
        }
        *lock(&self.shared.password) = None;
        // Windows cannot delete a file that is open. A call that still runs gets an empty store.
        *lock(&self.shared.store) = Store::open_in_memory()?;
        let dir = self.dir.clone();
        match worker {
            Some(worker) if !wait_for(std::slice::from_ref(&worker)) => {
                thread::spawn(move || {
                    let _ = worker.join();
                    let _ = remove_folder(&dir);
                });
                Ok(())
            }
            worker => {
                if let Some(worker) = worker {
                    let _ = worker.join();
                }
                remove_folder(&dir)
            }
        }
    }

    /// Queues work on the sync thread. Does nothing offline or before sign in.
    fn send_job(&self, job: Job) {
        if let Some(worker) = &*lock(&self.worker) {
            let _ = worker.jobs.send(job);
        }
    }

    /// Starts a sync at once.
    pub(crate) fn sync_now(&self) {
        self.send_job(Job::Sync);
    }

    /// Lists a view, with the account number on each row. Also gives the number of new-sender threads.
    pub(crate) fn list(&self, view: &View) -> Result<(Vec<Summary>, u32)> {
        let store = lock(&self.shared.store);
        // One time for both: a snooze that the list shows as back has had its wake, so the server hears of it.
        let now = unix_now();
        if wake_snoozes(&self.shared, &store, now)? {
            self.send_job(Job::Flush);
        }
        let mut items = store.list(view, now)?;
        for item in &mut items {
            item.account = self.number();
        }
        Ok((items, store.new_sender_count(now)?))
    }

    /// Lists the user labels.
    pub(crate) fn labels(&self) -> Result<Vec<Label>> {
        lock(&self.shared.store).labels()
    }

    /// Gives what the contact card of `address` shows.
    pub(crate) fn sender_card(&self, address: &str) -> Result<SenderCard> {
        let mut card = lock(&self.shared.store).sender_card(address)?;
        card.new_sender &= !address.eq_ignore_ascii_case(self.email());
        Ok(card)
    }

    /// Gives the Gatekeeper state.
    pub(crate) fn gatekeeper(&self) -> Result<bool> {
        Ok(lock(&self.shared.store).setting("gatekeeper")?.as_deref() == Some("1"))
    }

    /// Gives the stored view mode of the app, or `None`.
    pub(crate) fn view_mode(&self) -> Result<Option<String>> {
        lock(&self.shared.store).setting("view_mode")
    }

    /// Stores the view mode of the app.
    pub(crate) fn set_view_mode(&self, mode: &str) -> Result<()> {
        lock(&self.shared.store).set_setting("view_mode", mode)
    }

    /// Gives the stored width of the list column of the app, or `None`.
    pub(crate) fn list_width(&self) -> Result<Option<u32>> {
        let stored = lock(&self.shared.store).setting("list_width")?;
        Ok(stored.and_then(|text| text.parse().ok()))
    }

    /// Stores the width of the list column of the app.
    pub(crate) fn set_list_width(&self, width: u32) -> Result<()> {
        lock(&self.shared.store).set_setting("list_width", &width.to_string())
    }

    /// Gives the stored use counts of the commands of the command bar, or `None`.
    pub(crate) fn command_use(&self) -> Result<Option<BTreeMap<String, u64>>> {
        let stored = lock(&self.shared.store).setting(COMMAND_USE)?;
        Ok(stored.and_then(|text| serde_json::from_str(&text).ok()))
    }

    /// Stores the use counts of the commands of the command bar.
    pub(crate) fn set_command_use(&self, uses: &BTreeMap<String, u64>) -> Result<()> {
        lock(&self.shared.store).set_setting(COMMAND_USE, &json!(uses).to_string())
    }

    /// Turns Gatekeeper on or off.
    pub(crate) fn set_gatekeeper(&self, enabled: bool) -> Result<()> {
        lock(&self.shared.store).set_gatekeeper(enabled, unix_now())
    }

    /// Returns the raw message. Fetches it first when it is missing, `fetch` is true and the service
    /// is online.
    ///
    /// The store lock is not held during the fetch, so other calls continue.
    fn body(&self, id: MessageId, fetch: bool) -> Result<Option<Vec<u8>>> {
        let (mailbox, uid) = {
            let store = lock(&self.shared.store);
            if let Some(raw) = store.raw(id)? {
                return Ok(Some(raw));
            }
            store
                .location(id)?
                .ok_or_else(|| Error::NotFound(format!("message {id} not found")))?
        };
        // UID 0: the message moved, and the next sync gives its new UID.
        if self.shared.env.offline || !fetch || uid == 0 {
            return Ok(None);
        }
        let raw = self.shared.with_session(|imap| match mailbox {
            Mailbox::All => imap.fetch_raw(uid),
            Mailbox::Spam => imap.fetch_spam_raw(uid),
        })?;
        sync::store_body(&lock(&self.shared.store), id, &raw)?;
        Ok(Some(raw))
    }

    /// Returns the raw message, and fetches it when it is missing.
    pub(crate) fn required_body(&self, id: MessageId) -> Result<Vec<u8>> {
        self.body(id, true)?
            .ok_or_else(|| Error::NotFound("The message is not downloaded yet.".into()))
    }

    /// Gives the messages of a thread in the folder of the row `id`, and marks them read. A row in Trash gives the
    /// deleted messages of the thread, any other row the rest. Spam stays unread:
    /// the sync does not take flags from Spam, so a local read mark would not last. With `peek`, nothing changes and
    /// remote images stay blocked, so a new sender cannot learn that the mail was seen.
    pub(crate) fn thread(
        &self,
        thread_id: i64,
        id: Option<MessageId>,
        peek: bool,
    ) -> Result<Value> {
        // A row in Trash opens its deleted messages only, any other row the rest, as in Gmail.
        let (mailbox, trashed) = {
            let store = lock(&self.shared.store);
            match id {
                Some(id) => (
                    store.location(id)?.map_or(Mailbox::All, |l| l.0),
                    store.any_trashed(&[id])?,
                ),
                None => (Mailbox::All, false),
            }
        };
        let rows = lock(&self.shared.store).reader_thread(thread_id, mailbox, trashed)?;
        if rows.is_empty() {
            return Err(Error::NotFound(format!("thread {thread_id} not found")));
        }
        let images = if peek
            || trashed
            || lock(&self.shared.store).images_blocked(thread_id, mailbox, unix_now())?
        {
            "block"
        } else {
            "allow"
        };
        let account = self.number();
        let mut parsed_rows = Vec::with_capacity(rows.len());
        let mut fetch = true;
        for row in &rows {
            // After a failed fetch, the rest uses stored data only, so the reply comes fast.
            // The reader asks again on open.
            let raw = match self.body(row.id, fetch) {
                Ok(raw) => raw,
                Err(_) => {
                    fetch = false;
                    None
                }
            };
            parsed_rows.push(raw.map(|raw| mime::parse(&raw)).unwrap_or_default());
        }
        // A reaction whose message is in the thread folds into it: a chip, not a message. Others stay mail. The stored
        // Message-ID counts too, so a reaction to a message whose body is not here yet still folds.
        let own = self.email().to_lowercase();
        let by_message_id: HashMap<&str, usize> = parsed_rows
            .iter()
            .zip(&rows)
            .enumerate()
            .filter_map(|(i, (p, row))| {
                p.message_id
                    .as_deref()
                    .or(row.message_id.as_deref())
                    .map(|m| (m, i))
            })
            .collect();
        let mut reactions: Vec<Vec<Value>> = vec![Vec::new(); rows.len()];
        let mut folded = vec![false; rows.len()];
        for (i, p) in parsed_rows.iter().enumerate() {
            let Some(emoji) = &p.reaction else {
                continue;
            };
            // The parent is In-Reply-To, else the newest References entry that is in the thread.
            let Some(j) = p
                .in_reply_to
                .iter()
                .chain(p.references.iter().rev())
                .find_map(|parent| {
                    by_message_id
                        .get(parent.as_str())
                        .copied()
                        .filter(|&j| j != i)
                })
            else {
                continue;
            };
            folded[i] = true;
            reactions[j].push(json!({
                "emoji": emoji,
                "from_name": rows[i].from_name,
                "from_address": rows[i].from_address,
                "mine": rows[i].from_address.eq_ignore_ascii_case(&own),
            }));
        }
        let mut messages = Vec::with_capacity(rows.len());
        for (i, (row, parsed)) in rows.iter().zip(parsed_rows).enumerate() {
            if folded[i] {
                continue;
            }
            let mine = reactions[i].iter().filter(|r| r["mine"] == true).count();
            let can_react = mime::can_react(&parsed, &own, mine);
            // Only plain-text mail gives its text. The reader shows it in the app font and theme colors.
            // Its trailing quoted history is apart, so the reader can hide it.
            let text = parsed.html.is_none().then_some(parsed.text).flatten();
            let (text, quote) = match text {
                Some(text) => {
                    let (text, quote) = mime::split_plain_history(&text, &row.subject);
                    (Some(text), quote)
                }
                None => (None, None),
            };
            messages.push(json!({
                "account": account,
                "id": row.id,
                "from_name": row.from_name,
                "from_address": row.from_address,
                "to": row.to,
                "cc": row.cc,
                "date": row.date,
                "subject": row.subject,
                "unread": row.unread,
                "snippet": row.snippet,
                "text": text,
                "quote": quote,
                "images": images,
                "attachments": parsed.attachments.iter().map(|a| json!({
                    "account": account, "index": a.index, "name": a.name, "size": a.size, "mime": a.mime,
                })).collect::<Vec<_>>(),
                "reactions": reactions[i],
                "can_react": can_react,
            }));
        }
        // The Gmail drafts of the thread show under its messages. Spam has none.
        // `queued` is true while a send of the draft waits, so its card keeps Delete and Send off.
        let drafts: Vec<Value> = match mailbox == Mailbox::Spam {
            true => Vec::new(),
            false => {
                let store = lock(&self.shared.store);
                store
                    .thread_drafts(thread_id)?
                    .into_iter()
                    .map(|d| {
                        let queued = store.queued_send_of_draft(d.gm_msgid)?.is_some();
                        // A plain-text draft gives its new text, without the quoted history, as a plain message
                        // does. An HTML draft renders on the canvas; a draft with no stored body falls back to the
                        // snippet in the app.
                        let text = store
                            .raw(d.id)?
                            .map(|raw| mime::parse(&raw))
                            .filter(|parsed| parsed.html.is_none())
                            .and_then(|parsed| {
                                let subject = parsed.subject;
                                parsed
                                    .text
                                    .map(|text| {
                                        mime::split_plain_history(&text, &subject).0.trim_end().to_owned()
                                    })
                            });
                        Ok(json!({
                            "account": account, "id": d.id, "draft_id": d.gm_msgid.to_string(), "to": d.to,
                            "date": d.date, "queued": queued, "snippet": d.snippet, "text": text,
                        }))
                    })
                    .collect::<Result<_>>()?
            }
        };
        let unread: Vec<MessageId> = rows.iter().filter(|r| r.unread).map(|r| r.id).collect();
        if !peek && mailbox == Mailbox::All && !unread.is_empty() {
            // Opening a thread is no action that the user can undo, so the change goes at once.
            self.clearing(|| self.apply(&lock(&self.shared.store), &unread, Action::MarkRead, 0))?;
            self.shared.touch(seen_keys(&unread));
            self.send_job(Job::Flush);
            self.shared.changed();
        }
        Ok(json!({"messages": messages, "drafts": drafts}))
    }

    /// Changes the store and queues the same change for the server, due at `due_at`, in one transaction. Returns
    /// the id of the queued change.
    fn apply(
        &self,
        store: &Store,
        ids: &[MessageId],
        action: Action,
        due_at: i64,
    ) -> Result<Option<i64>> {
        store.in_tx(|| {
            sync::apply_store(store, ids, action)?;
            let uids = store.ids_to_uids(ids)?.into_iter().map(|p| p.1).collect();
            ServerChange::Uids(uids, action).queue(store, due_at)
        })
    }

    /// Gives the due time of the server change of a user action, in Unix milliseconds.
    fn due(&self) -> i64 {
        unix_now_ms() + self.shared.env.defer.as_millis() as i64
    }

    /// Notes the keys of a snapshot as changed by a new action, and gives its undo data.
    fn undo_data(&self, snapshot: Snapshot) -> Undo {
        let (seq, earlier) = self.shared.touch(snapshot.keys());
        Undo {
            seq,
            earlier,
            snapshot,
            outbox: None,
        }
    }

    /// Runs an action. A list row stands for its thread, so most actions change the whole thread.
    ///
    /// The store changes at once. The server change waits `Env::defer`, so the returned undo data can take the
    /// action back. Mail in Trash can't be changed. Mail in Spam only takes "Not spam".
    pub(crate) fn action(
        &self,
        kind: ActionKind,
        ids: &[MessageId],
        until: Option<i64>,
    ) -> Result<Undo> {
        self.clearing(|| self.action_now(kind, ids, until))
    }

    /// Runs `f`, then sends `mail_cleared` for the threads that `f` took out of the unread inbox (see
    /// `Store::unread_inbox_threads`).
    fn clearing<R>(&self, f: impl FnOnce() -> Result<R>) -> Result<R> {
        let before = lock(&self.shared.store).unread_inbox_threads(unix_now())?;
        let result = f()?;
        let after = lock(&self.shared.store).unread_inbox_threads(unix_now())?;
        emit_mail_cleared(&self.shared, before.difference(&after).copied().collect());
        Ok(result)
    }

    /// Runs an action for `action`.
    fn action_now(&self, kind: ActionKind, ids: &[MessageId], until: Option<i64>) -> Result<Undo> {
        let store = lock(&self.shared.store);
        if store.any_draft(ids)? {
            return Err(Error::Invalid("Drafts can't be changed here".into()));
        }
        if store.any_trashed(ids)? {
            return Err(Error::Invalid("Mail in Trash can't be changed here".into()));
        }
        if kind != ActionKind::NotSpam && store.any_spam(ids)? {
            return Err(Error::Invalid("Mail in Spam can't be changed here".into()));
        }
        let members = store.thread_members(ids)?;
        // A row that stands for its outbox row (a held or new reply) changes the messages of Gmail in its thread.
        let targets = match kind {
            ActionKind::Pin | ActionKind::MarkUnread if !store.any_outbox(ids)? => ids,
            _ => &members,
        };
        let threads = match kind {
            ActionKind::Priority | ActionKind::Unpriority => store.thread_ids(ids)?,
            _ => vec![],
        };
        let due = self.due();
        let snapshot = store.in_tx(|| {
            let mut snapshot = store.capture(targets, fields_of(kind), &threads, &[])?;
            match kind {
                ActionKind::Snooze => {
                    let until = until.filter(|&t| t > unix_now()).ok_or_else(|| {
                        Error::Invalid("Pick a snooze time in the future.".into())
                    })?;
                    for &id in targets {
                        store.set_snooze(id, Some(until))?;
                    }
                }
                ActionKind::Unsnooze => {
                    for &id in targets {
                        store.set_snooze(id, None)?;
                    }
                }
                ActionKind::Priority | ActionKind::Unpriority => {
                    for &thread in &threads {
                        store.set_thread_priority(thread, kind == ActionKind::Priority)?;
                    }
                }
                ActionKind::ReportSpam => {
                    let msgids = store.move_mailbox(targets, Mailbox::Spam)?;
                    snapshot
                        .pending
                        .extend(ServerChange::ReportSpam(msgids).queue(&store, due)?);
                }
                ActionKind::NotSpam => {
                    let msgids = store.move_mailbox(targets, Mailbox::All)?;
                    snapshot
                        .pending
                        .extend(ServerChange::NotSpam(msgids, true).queue(&store, due)?);
                }
                _ => {
                    let action = match kind {
                        ActionKind::Archive => Action::Archive,
                        ActionKind::MoveToInbox => Action::MoveToInbox,
                        ActionKind::Trash => Action::Trash,
                        ActionKind::MarkRead => Action::MarkRead,
                        ActionKind::MarkUnread => Action::MarkUnread,
                        ActionKind::Pin => Action::Pin,
                        _ => Action::Unpin,
                    };
                    // Without its UID, the server change cannot run. Refuse all of it, so no part applies.
                    if store.any_moving(targets)? {
                        return Err(Error::Invalid(
                            "This message is still moving. Try again in a moment.".into(),
                        ));
                    }
                    snapshot
                        .pending
                        .extend(self.apply(&store, targets, action, due)?);
                }
            }
            Ok(snapshot)
        })?;
        drop(store);
        self.send_job(Job::Flush);
        self.shared.changed();
        Ok(self.undo_data(snapshot))
    }

    /// Moves threads to a user label, as the Move of Gmail: adds the label to every message and removes
    /// `\Inbox`. The server change waits `Env::defer`, so the returned undo data can take it back.
    pub(crate) fn move_to(&self, ids: &[MessageId], label: &str) -> Result<Undo> {
        self.clearing(|| self.move_now(ids, label))
    }

    /// Runs a move for `move_to`.
    fn move_now(&self, ids: &[MessageId], label: &str) -> Result<Undo> {
        let label = label.trim();
        if label.is_empty() || label.starts_with('\\') {
            return Err(Error::Invalid("Pick a label.".into()));
        }
        let store = lock(&self.shared.store);
        if store.any_draft(ids)? {
            return Err(Error::Invalid("Drafts can't be changed here".into()));
        }
        if store.any_trashed(ids)? || store.any_spam(ids)? {
            return Err(Error::Invalid(
                "Mail in Trash or Spam can't be moved here".into(),
            ));
        }
        let members = store.thread_members(ids)?;
        if store.any_moving(&members)? {
            return Err(Error::Invalid(
                "This message is still moving. Try again in a moment.".into(),
            ));
        }
        let due = self.due();
        let snapshot = store.in_tx(|| {
            let mut snapshot = store.capture(&members, fields_of(ActionKind::Archive), &[], &[])?;
            snapshot.extend(store.capture_label(&members, label)?);
            for &id in &members {
                store.set_label(id, label, true)?;
                store.set_label(id, "\\Inbox", false)?;
            }
            let uids = store
                .ids_to_uids(&members)?
                .into_iter()
                .map(|p| p.1)
                .collect();
            snapshot
                .pending
                .extend(ServerChange::MoveTo(uids, label.to_owned()).queue(&store, due)?);
            Ok(snapshot)
        })?;
        drop(store);
        self.send_job(Job::Flush);
        self.shared.changed();
        Ok(self.undo_data(snapshot))
    }

    /// Marks Done every thread of a Smart Inbox section, as one action. Leaves out a thread that is still moving
    /// between folders. Gives `None` when nothing is left.
    pub(crate) fn sweep(&self, section: Section) -> Result<Option<Undo>> {
        let rows = self.list(&View::Smart)?.0;
        let mut ids = Vec::new();
        {
            let store = lock(&self.shared.store);
            for row in rows.iter().filter(|s| s.section == Some(section)) {
                if !store.any_moving(&store.thread_members(&[row.id])?)? {
                    ids.push(row.id);
                }
            }
        }
        if ids.is_empty() {
            return Ok(None);
        }
        self.action(ActionKind::Archive, &ids, None).map(Some)
    }

    /// Takes an action back: puts back the values it changed and drops its waiting server change.
    ///
    /// Gives `Error::Gone` when the token is too old, when a later action changed the same values, or when the
    /// server change is due or sent.
    pub(crate) fn undo(&self, undo: &Undo) -> Result<()> {
        let keys = undo.snapshot.keys();
        let current = {
            let touches = lock(&self.shared.touches);
            let keep = self.shared.undo_keep();
            keys.iter().all(|key| {
                touches
                    .get(key)
                    .is_some_and(|&(seq, at)| seq == undo.seq && at.elapsed() < keep)
            })
        };
        if !current {
            return Err(Error::Gone(
                "A later change or the time limit stops this undo.".into(),
            ));
        }
        let store = lock(&self.shared.store);
        let fast = store.in_tx(|| {
            store.undo(&undo.snapshot, unix_now_ms())?;
            match undo.outbox {
                Some(outbox) => store.remove_outbox(outbox),
                None => Ok(()),
            }
        });
        match fast {
            // A send can't come back after its hold.
            Err(Error::Gone(_)) if undo.outbox.is_none() => {
                self.undo_late(&store, &undo.snapshot)?
            }
            other => other?,
        }
        drop(store);
        self.shared.untouch(keys, undo);
        self.shared.changed();
        Ok(())
    }

    /// The undo of an action whose server change went to Gmail, or is going: puts the values back, drops the changes
    /// that still wait, and queues the inverse changes, due now. They get higher ids, so they run after the original.
    fn undo_late(&self, store: &Store, snapshot: &Snapshot) -> Result<()> {
        let current = store.current(snapshot)?;
        let mut ids: HashMap<MessageId, (u32, u64)> = HashMap::new();
        let messages = snapshot.messages().iter().map(|m| m.0);
        for id in messages.chain(snapshot.labels().iter().map(|l| l.0)) {
            let uid = store.location(id)?.map_or(0, |l| l.1);
            ids.insert(id, (uid, store.gm_msgid(id)?.unwrap_or(0)));
        }
        let inverse = inverse_changes(snapshot, &current, &ids)?;
        store.in_tx(|| {
            let deleted = store.undo_late(snapshot)?;
            if deleted < snapshot.pending.len() {
                for change in &inverse {
                    change.queue(store, 0)?;
                }
            }
            Ok(())
        })?;
        self.send_job(Job::Flush);
        Ok(())
    }

    /// Changes what the user decided about one or more senders, as one action. Returns the undo data.
    pub(crate) fn sender(
        &self,
        action: SenderAction,
        addresses: &[String],
        category: Option<Category>,
    ) -> Result<Undo> {
        if addresses.is_empty() {
            return Err(Error::Invalid("Name a sender address.".into()));
        }
        if category == Some(Category::Reaction) {
            return Err(Error::Invalid("unknown category: reaction".into()));
        }
        // The same address twice would capture the changed row as the before-image, and undo would keep it.
        let mut addresses: Vec<String> = addresses.iter().map(|a| a.to_lowercase()).collect();
        addresses.sort();
        addresses.dedup();
        // Block takes the sender's unread mail out of the inbox, so its notifications go too.
        self.clearing(|| self.sender_now(action, &addresses, category))
    }

    /// Changes the sender rows for `sender`, in one transaction.
    fn sender_now(
        &self,
        action: SenderAction,
        addresses: &[String],
        category: Option<Category>,
    ) -> Result<Undo> {
        let store = lock(&self.shared.store);
        let snapshot = store.in_tx(|| {
            let mut snapshot = Snapshot::default();
            for address in addresses {
                let mut row = store.sender(address)?;
                match action {
                    SenderAction::Accept => row.accepted = true,
                    // Block keeps the mail in Gmail. The store leaves it out of the Smart Inbox and new mail, turns
                    // its images off and takes the sender out of New senders.
                    SenderAction::Block => row.blocked = true,
                    SenderAction::Unblock => row.blocked = false,
                    SenderAction::SetCategory => row.category_override = category,
                    SenderAction::SetVip => row.vip = true,
                    SenderAction::ClearVip => row.vip = false,
                }
                snapshot.extend(store.capture(&[], &[], &[], &[address])?);
                store.set_sender(address, &row)?;
            }
            Ok(snapshot)
        })?;
        drop(store);
        self.shared.changed();
        Ok(self.undo_data(snapshot))
    }

    fn original(&self, id: Option<MessageId>) -> Result<Option<mime::Parsed>> {
        id.map(|id| self.required_body(id).map(|raw| mime::parse(&raw)))
            .transpose()
    }

    /// Gives the kept attachments of a forwarded message, with their bytes. An index that is gone is an error.
    fn forward_files(
        &self,
        source: Option<MessageId>,
        indexes: &[usize],
    ) -> Result<Vec<compose::File>> {
        let Some(id) = source.filter(|_| !indexes.is_empty()) else {
            return Ok(Vec::new());
        };
        let raw = self.required_body(id)?;
        let parsed = mime::parse(&raw);
        indexes
            .iter()
            .map(|&index| {
                let missing = || Error::Invalid(format!("attachment {index} not found"));
                let listed = parsed
                    .attachments
                    .iter()
                    .find(|a| a.index == index)
                    .ok_or_else(missing)?;
                Ok(compose::File {
                    index,
                    name: listed.name.clone(),
                    mime: listed.mime.clone(),
                    data: mime::attachment_bytes(&raw, index).ok_or_else(missing)?,
                })
            })
            .collect()
    }

    /// Gives the prefilled compose fields.
    pub(crate) fn compose(&self, kind: ComposeKind, id: Option<MessageId>) -> Result<Value> {
        let draft = compose::prefill(kind, self.original(id)?.as_ref(), self.email());
        Ok(serde_json::to_value(draft)?)
    }

    /// Holds a message for the Undo Send Timer, and gives its undo data and the hold. SMTP gets it later, from the queue.
    ///
    /// In one transaction, the message goes into the store as an outbox row of the thread of its source (a reply or a
    /// forward), so the conversation shows it at once, and a `send` change waits in the queue until the hold ends. See
    /// `deliver`. Undo deletes both. The Gmail draft `draft_id` goes after the send. The address of the account goes to
    /// `app.json` as `last_from`, for "Send emails by default from: Last used".
    pub(crate) fn send(&self, send: SendRequest) -> Result<(Undo, Duration)> {
        let draft = send.draft_id.as_deref().map(parse_draft_id).transpose()?;
        if !self.shared.env.offline {
            if self.shared.blocked() {
                return Err(reconnect_error());
            }
            // A login that Gmail refused stops the sync, so a held send would wait with no notice. The compose keeps
            // the draft and asks to sign in again.
            if self.shared.auth_failed.load(Ordering::SeqCst) {
                return Err(match self.oauth() {
                    true => reconnect_error(),
                    false => Error::Auth("Sign in again.".into()),
                });
            }
            if !self.oauth() && lock(&self.shared.password).is_none() {
                return Err(Error::Auth("Sign in again.".into()));
            }
        }
        let source = send.reply_to_id.or(send.forward_id);
        // A reopened draft whose answered message is not an id names it by its thread headers, newest first.
        let headers: Vec<String> = send
            .in_reply_to
            .iter()
            .chain(send.references.iter().rev())
            .cloned()
            .collect();
        let message = self.message_of(send)?;
        let rcpt: Vec<String> = message
            .envelope()
            .to()
            .iter()
            .map(ToString::to_string)
            .collect();
        let raw = message.formatted();
        let hold = self.hold();
        let due = unix_now_ms() + hold.as_millis() as i64;
        let (pending, outbox, queued) = {
            let store = lock(&self.shared.store);
            store.in_tx(|| {
                // A draft whose send waits already (a second click on its card) does not go twice: the call gives the
                // waiting send again.
                if let Some(msgid) = draft
                    && let Some((pending, outbox, due)) = store.queued_send_of_draft(msgid)?
                {
                    return Ok((Some(pending), outbox, Some(due)));
                }
                let outbox = store.next_outbox_msgid()?;
                // The outbox row goes into the thread of the message it answers, so the open thread shows it at once
                //.
                let mut answered = source;
                for header in &headers {
                    if answered.is_some() {
                        break;
                    }
                    answered = store.id_by_message_id(header)?;
                }
                let thread = match answered {
                    Some(id) => store.thread_ids(&[id])?.first().copied(),
                    None => None,
                };
                let fetched = Fetched {
                    uid: 0,
                    msgid: outbox as u64,
                    thrid: thread.unwrap_or(outbox) as u64,
                    flags: vec!["\\Seen".into()],
                    labels: vec!["\\Sent".into()],
                    body: Some(raw),
                    received: None,
                };
                sync::save(&store, fetched, true, Mailbox::All)?;
                let change = ServerChange::Send {
                    outbox,
                    rcpt,
                    drafts: draft.into_iter().collect(),
                };
                let pending = change.queue(&store, due)?;
                Ok((pending, outbox, None))
            })?
        };
        let pending = pending.ok_or_else(|| Error::Invalid("the send is not queued".into()))?;
        if let Some(due) = queued {
            // The rest of the hold of the waiting send. A send that is delivering or parked has none left.
            let left = match due {
                i64::MAX => 0,
                due => (due - unix_now_ms()).max(0) as u64,
            };
            let mut snapshot = Snapshot::default();
            snapshot.pending.push(pending);
            return Ok((
                Undo {
                    seq: 0,
                    earlier: Touches::new(),
                    snapshot,
                    outbox: Some(outbox),
                },
                Duration::from_millis(left),
            ));
        }
        match self.shared.env.offline {
            // Offline no sync thread runs the queue, so a timer delivers the send.
            true => {
                let shared = self.shared.clone();
                thread::spawn(move || {
                    thread::sleep(hold + Duration::from_millis(20));
                    deliver_held(&shared, pending);
                });
            }
            false => self.send_job(Job::Flush),
        }
        self.shared.changed();
        // The send is queued already, so a failed write of "Last used" only logs.
        if let Err(e) = self.shared.env.app.set_last_from(self.email()) {
            eprintln!("the account of the last send is not kept: {e}");
        }
        let mut snapshot = Snapshot::default();
        snapshot.pending.push(pending);
        Ok((
            Undo {
                seq: 0,
                earlier: Touches::new(),
                snapshot,
                outbox: Some(outbox),
            },
            hold,
        ))
    }

    /// Gives the time that a send waits for its undo: the Undo Send Timer, or `send_hold_ms` in tests.
    fn hold(&self) -> Duration {
        #[cfg(feature = "test-fixtures")]
        if let Some(ms) = self.shared.env.send_hold_ms {
            return Duration::from_millis(ms);
        }
        Duration::from_secs(self.shared.env.app.undo_send_secs())
    }

    /// Builds the message of a send request, with its stored signature.
    fn message_of(&self, send: SendRequest) -> Result<lettre::Message> {
        let original = self.original(send.reply_to_id.or(send.forward_id))?;
        let files = self.forward_files(send.forward_id, &send.forward_attachments)?;
        let signature = match &send.signature {
            Some(send_as) => signatures::lookup(self, send_as)?,
            None => None,
        };
        let outgoing = Outgoing {
            to: send.to,
            cc: send.cc,
            bcc: send.bcc,
            subject: send.subject,
            body: send.body,
            html: send.html,
            quote: send.quote,
            quote_shown: send.quote_shown,
            reply: send.reply_to_id.is_some(),
            in_reply_to: send.in_reply_to,
            references: send.references,
            signature,
            files,
            reaction: send.reaction,
        };
        compose::build(self.email(), &outgoing, original.as_ref())
    }

    /// Sends a Gmail emoji reaction to message `id`: a reply to all of it, held as a send, so Undo takes it back
    /// during the hold. Refuses mail that Gmail does not let the user react to.
    pub(crate) fn react(&self, id: MessageId, emoji: &str) -> Result<(Undo, Duration)> {
        if !mime::is_emoji(emoji) {
            return Err(Error::Invalid("You can't react to this message.".into()));
        }
        let original = self
            .original(Some(id))?
            .ok_or_else(|| Error::NotFound(format!("message {id} not found")))?;
        let mine = {
            let own = self.email().to_lowercase();
            let store = lock(&self.shared.store);
            let parent = original.message_id.clone().unwrap_or_default();
            let mut rows = Vec::new();
            for thread in store.thread_ids(&[id])? {
                rows.extend(store.thread(thread, Mailbox::All)?);
            }
            rows.iter()
                .filter(|row| row.from_address.eq_ignore_ascii_case(&own))
                .filter_map(|row| store.raw(row.id).ok().flatten())
                .map(|raw| mime::parse(&raw))
                .filter(|p| {
                    p.reaction.is_some() && p.in_reply_to.as_deref() == Some(parent.as_str())
                })
                .count()
        };
        if !mime::can_react(&original, self.email(), mine) {
            return Err(Error::Invalid("You can't react to this message.".into()));
        }
        let draft = compose::prefill(ComposeKind::ReplyAll, Some(&original), self.email());
        // ponytail: the account has no display name yet, so the address stands for "your name".
        let body = format!("{emoji}\n\n{} reacted to your message.", self.email());
        self.send(SendRequest {
            account: self.number(),
            to: draft.to,
            cc: draft.cc,
            bcc: Vec::new(),
            subject: draft.subject,
            body,
            html: None,
            quote: String::new(),
            quote_shown: false,
            reply_to_id: Some(id),
            forward_id: None,
            forward_attachments: Vec::new(),
            draft_id: None,
            in_reply_to: None,
            references: Vec::new(),
            signature: None,
            reaction: Some(emoji.to_owned()),
        })
    }

    // =========================================================================
    // GMAIL DRAFTS
    // =========================================================================

    /// Saves the compose fields as a Gmail draft and gives `{"draft_id"}`, the Gmail id of the new draft as a string.
    ///
    /// The core builds the same MIME as `send` (with `In-Reply-To` and `References` for a reply, so Gmail threads the
    /// draft) and appends it to the Drafts folder. Each save has its own `Message-ID`: an APPEND that must run again
    /// first looks for that id in Drafts, so a lost reply never makes two drafts. Only after the new draft exists does
    /// the previous draft `draft_id` go: from the store at once, from the server at once or, when that fails, as a
    /// waiting `DeleteDraft` change. A failed append changes nothing, so the old draft stays. After the append no
    /// error comes back. When the Gmail id of the new draft can't be read, `draft_id` is null and the old draft stays.
    /// Offline (test runs only), the draft goes to the store only.
    pub(crate) fn draft_save(&self, request: DraftSaveRequest) -> Result<Value> {
        let old = request
            .draft_id
            .as_deref()
            .map(parse_draft_id)
            .transpose()?;
        if self.shared.blocked() {
            return Err(reconnect_error());
        }
        let source = request.reply_to_id.or(request.forward_id);
        // A source that is gone or can't download yet must not stop the save. The draft then keeps the thread
        // headers that it had.
        let original = self.original(source).unwrap_or(None);
        // Files of a source that can't load stay out of this save. The open pane keeps their indexes, so a later save
        // or the send takes them; a draft that closes before then has no chips when it opens again.
        let files = self
            .forward_files(request.forward_id, &request.forward_attachments)
            .unwrap_or_default();
        let message_id = format!("{}@leaf.draft", crate::oauth::random(18)?);
        let unfinished = match request.unfinished.is_empty() {
            true => String::new(),
            false => serde_json::to_string(&request.unfinished)?,
        };
        let headers = compose::DraftHeaders {
            message_id: &message_id,
            unfinished: &unfinished,
        };
        let outgoing = Outgoing {
            to: request.to,
            cc: request.cc,
            bcc: request.bcc,
            subject: request.subject,
            body: request.body,
            html: request.html,
            quote: request.quote,
            quote_shown: request.quote_shown,
            reply: request.reply_to_id.is_some(),
            in_reply_to: request.in_reply_to,
            references: request.references,
            signature: match &request.signature {
                Some(send_as) => signatures::lookup(self, send_as)?,
                None => None,
            },
            files,
            reaction: None,
        };
        let raw = compose::build_draft(self.email(), &outgoing, original.as_ref(), &headers)?;
        let msgid = match self.shared.env.offline {
            true => Some(self.save_local_draft(raw, request.reply_to_id)?),
            false => self.append_draft(&raw, &message_id)?,
        };
        let Some(msgid) = msgid else {
            self.shared.changed();
            return Ok(json!({"draft_id": null}));
        };
        match old.filter(|&old| old != msgid) {
            Some(old) => self.drop_draft(Some(old)),
            None => self.shared.changed(),
        }
        Ok(json!({"draft_id": msgid.to_string()}))
    }

    /// Appends a draft to Drafts and gives its Gmail id, and stores its row. Only the APPEND runs again after a
    /// network error, and only when a search of Drafts by `message_id` does not find the draft. After the APPEND,
    /// errors only go to the log: `None` when the Gmail id can't be read, and no row until the next sync.
    fn append_draft(&self, raw: &[u8], message_id: &str) -> Result<Option<u64>> {
        // The APPENDUID in Drafts of a new APPEND, or the Gmail id of the draft that an earlier try made.
        enum Appended {
            Uid(u32),
            Found(u64),
        }
        let mut tries = 0;
        let mut append = |imap: &mut Imap| {
            tries += 1;
            if tries > 1
                && let Some(msgid) = imap.find_draft(message_id)?
            {
                return Ok(Appended::Found(msgid));
            }
            imap.append_draft(raw).map(Appended::Uid)
        };
        let appended = match self.shared.with_session(&mut append) {
            Err(Error::Network(_)) => self.shared.with_session(&mut append)?,
            result => result?,
        };
        let msgid = match appended {
            Appended::Found(msgid) => Some(msgid),
            Appended::Uid(uid) => self
                .shared
                .with_session(|imap| match imap.draft_msgid(uid) {
                    Ok(msgid) => Ok(Some(msgid)),
                    Err(_) => imap.find_draft(message_id),
                })
                .unwrap_or_else(|e| {
                    eprintln!("the Gmail id of a saved draft is unknown: {e}");
                    None
                }),
        };
        if let Some(msgid) = msgid
            && let Err(e) = self.store_draft(msgid)
        {
            eprintln!("a saved draft is not stored yet: {e}");
        }
        Ok(msgid)
    }

    /// Reads the draft `msgid` from All Mail into the store.
    fn store_draft(&self, msgid: u64) -> Result<()> {
        let fetched = self.shared.with_session(|imap| match imap.uid_of(msgid)? {
            Some(uid) => imap.fetch(&[uid], Part::Full),
            None => Ok(vec![]),
        })?;
        for f in fetched {
            sync::save(&lock(&self.shared.store), f, true, Mailbox::All)?;
        }
        Ok(())
    }

    /// Writes a draft into the store only, with a new Gmail id, and gives the id. Offline mode (test runs) has no
    /// server.
    fn save_local_draft(&self, raw: Vec<u8>, reply_to: Option<MessageId>) -> Result<u64> {
        let store = lock(&self.shared.store);
        let (msgid, uid) = store.next_local_ids()?;
        let thrid = match reply_to {
            Some(id) => store
                .thread_ids(&[id])?
                .first()
                .map_or(msgid, |&t| t as u64),
            None => msgid,
        };
        let fetched = Fetched {
            uid,
            msgid,
            thrid,
            flags: vec!["\\Seen".into(), "\\Draft".into()],
            labels: vec!["\\Draft".into()],
            body: Some(raw),
            received: None,
        };
        sync::save(&store, fetched, true, Mailbox::All)?;
        Ok(msgid)
    }

    /// Deletes a Gmail draft, as Discard does. See `drop_draft`. A draft whose send waits stays, and the call gives
    /// `Error::Invalid`, so the queued mail keeps its draft until SMTP took it.
    pub(crate) fn draft_delete(&self, draft_id: &str) -> Result<()> {
        let msgid = parse_draft_id(draft_id)?;
        if lock(&self.shared.store)
            .queued_send_of_draft(msgid)?
            .is_some()
        {
            return Err(Error::Invalid("This draft is sending.".into()));
        }
        self.drop_draft(Some(msgid));
        Ok(())
    }

    /// Deletes the Gmail draft `msgid` from the store, then from the Drafts folder of the server. When the server
    /// fails, a `DeleteDraft` change waits for the next flush. Only a draft goes: the server search runs in the
    /// Drafts folder, and the store deletes only a row with the `\Draft` label or flag. Does nothing for `None`.
    ///
    /// It runs after a send or a save that succeeded, so an error only goes to the log: at worst the old draft stays.
    fn drop_draft(&self, msgid: Option<u64>) {
        let Some(msgid) = msgid else {
            return;
        };
        if let Err(e) = lock(&self.shared.store).remove_draft(msgid) {
            eprintln!("draft {msgid} is not deleted from the store: {e}");
        }
        if !self.shared.env.offline
            && self
                .shared
                .with_session(|imap| imap.delete_draft(msgid))
                .is_err()
        {
            match ServerChange::DeleteDraft(vec![msgid]).queue(&lock(&self.shared.store), 0) {
                Ok(_) => self.send_job(Job::Flush),
                Err(e) => eprintln!("the delete of draft {msgid} is not queued: {e}"),
            }
        }
        self.shared.changed();
    }

    /// Gives the fields of a stored Gmail draft for the compose pane: `{kind, to, cc, bcc, subject, body, html?, quote,
    /// attachments, source_id?, draft_id, in_reply_to?, references}`. `attachments` are the files of the forwarded
    /// message that the draft keeps (its `X-Leaf-Forward-Attachments` header), as `compose` lists them. The kind is `reply` with the answered message as `source_id`
    /// when the draft's `In-Reply-To` names a stored message, `forward` with the forwarded message when its
    /// `X-Leaf-Forward` header names a stored message, else `new`. `in_reply_to` and `references` are the draft's own
    /// thread headers, which the next save keeps when the answered message is not stored. When the body ends with a
    /// blank line and the quote that `compose` gives for the source, that quote comes back apart in `quote`, so the
    /// pane rolls it up again. Else (no source, or the user changed the quote) `quote` is empty and the body holds the
    /// whole text. Address text that was not valid yet comes back after the valid addresses of its box.
    pub(crate) fn draft_open(&self, id: MessageId) -> Result<Value> {
        let msgid = {
            let store = lock(&self.shared.store);
            let msgid = store
                .gm_msgid(id)?
                .ok_or_else(|| Error::NotFound(format!("message {id} not found")))?;
            if store.draft_id(msgid)? != Some(id) {
                return Err(Error::Invalid("This message is not a draft.".into()));
            }
            msgid
        };
        let parsed = mime::parse(&self.required_body(id)?);
        let find = |header: &Option<String>| match header {
            Some(header) => lock(&self.shared.store).id_by_message_id(header),
            None => Ok(None),
        };
        let (kind, source) = match find(&parsed.in_reply_to)? {
            Some(id) => (ComposeKind::Reply, Some(id)),
            None => match find(&parsed.forward)? {
                Some(id) => (ComposeKind::Forward, Some(id)),
                None => (ComposeKind::New, None),
            },
        };
        // The quote that `compose` gives for the source. A source that can't load gives none, so the body stays whole.
        let prefill = match source {
            Some(id) => compose::prefill(
                kind,
                self.original(Some(id)).unwrap_or(None).as_ref(),
                self.email(),
            ),
            None => compose::Draft::default(),
        };
        let mut body = mime::plain_text(&parsed).replace("\r\n", "\n");
        // A quote that the user did not change goes apart again. It goes first when it is after the signature (the
        // order of v5), so a signature line inside the quoted mail does not count.
        let mut quote = String::new();
        if let Some(rest) = split_quote(&body, &prefill.quote) {
            body = rest;
            quote.clone_from(&prefill.quote);
        }
        // A draft of Leaf Mail names its signature. The pane shows the signature apart, so it goes off the body: the
        // stored signature exactly (before the quote, or at the end), else all from the last signature line.
        if let Some(name) = &parsed.signature {
            let block = signatures::lookup(self, name)?
                .map(|sig| format!("{}{}", compose::SIGNATURE_LINE, sig.text.trim_end()));
            match block
                .as_deref()
                .and_then(|b| body.find(b).map(|at| (at, b.len())))
            {
                Some((at, len)) => {
                    body.replace_range(at..at + len, "");
                    body.truncate(body.trim_end().len());
                }
                None => {
                    if let Some(end) = body.rfind(compose::SIGNATURE_LINE) {
                        // The signature changed since the save. It ends where a quote starts, so the quote stays.
                        let after = end + compose::SIGNATURE_LINE.len();
                        let quote = body[after..]
                            .match_indices("\n\n")
                            .map(|(at, _)| after + at + 2)
                            .find(|&at| is_quote_start(&body[at..]));
                        body = match quote {
                            Some(at) => format!("{}\n\n{}", &body[..end], &body[at..]),
                            None => body[..end].to_owned(),
                        };
                    }
                }
            }
        }
        // A quote before the signature (an expanded quote of v4) goes apart after the signature went.
        if quote.is_empty()
            && let Some(rest) = split_quote(&body, &prefill.quote)
        {
            body = rest;
            quote = prefill.quote;
        }
        let unfinished: Unfinished = parsed
            .unfinished
            .as_deref()
            .and_then(|json| serde_json::from_str(json).ok())
            .unwrap_or_default();
        let join = |valid: &[String], typed: Vec<String>| [valid, &typed[..]].concat();
        Ok(json!({
            "kind": match kind {
                ComposeKind::Reply => "reply",
                ComposeKind::Forward => "forward",
                _ => "new",
            },
            "to": join(&parsed.to, unfinished.to),
            "cc": join(&parsed.cc, unfinished.cc),
            "bcc": join(&parsed.bcc, unfinished.bcc),
            "in_reply_to": parsed.in_reply_to,
            "references": parsed.references,
            "subject": parsed.subject,
            "body": body.strip_suffix('\n').unwrap_or(&body),
            // The rich text of the body, without the signature and the hidden quote, so a send keeps it.
            "html": parsed.html.as_deref().and_then(|html| compose::draft_body_html(html, &quote)),
            "quote": quote,
            // The kept files of the forwarded message, as the prefill lists them.
            "attachments": prefill
                .attachments
                .iter()
                .filter(|a| parsed.forward_attachments.contains(&a.index))
                .collect::<Vec<_>>(),
            "source_id": source,
            "draft_id": msgid.to_string(),
            "signature": parsed.signature,
        }))
    }

    /// Writes an attachment to a file, with the Mark of the Web.
    pub(crate) fn save_attachment(&self, id: MessageId, index: usize, path: PathBuf) -> Result<()> {
        let raw = self.required_body(id)?;
        let bytes = mime::attachment_bytes(&raw, index)
            .ok_or_else(|| Error::NotFound(format!("attachment {index} not found")))?;
        std::fs::write(&path, bytes)
            .map_err(|e| Error::Storage(format!("cannot save the file: {e}")))?;
        // The Mark of the Web makes Windows warn before it opens a file from the internet.
        // Only NTFS keeps it, so a failure is not an error.
        let mut zone = path.into_os_string();
        zone.push(":Zone.Identifier");
        let _ = std::fs::write(zone, "[ZoneTransfer]\r\nZoneId=3\r\n");
        Ok(())
    }

    /// Runs `f` on the store of the account.
    pub(crate) fn with_store<R>(&self, f: impl FnOnce(&Store) -> Result<R>) -> Result<R> {
        f(&lock(&self.shared.store))
    }

    /// Writes demo mail into the store with a closure.
    #[cfg(feature = "test-fixtures")]
    pub(crate) fn seed_with(&self, seed: impl FnOnce(&Store) -> Result<()>) -> Result<()> {
        seed(&lock(&self.shared.store))?;
        self.shared.changed();
        Ok(())
    }

    /// Writes demo mail as `seed_with` does, then sends the `new_mail` event that a sync sends for the
    /// messages with the Gmail ids that `seed` gives. `launch` true sends it as the first sync after the start.
    #[cfg(feature = "test-fixtures")]
    pub(crate) fn seed_new_mail(
        &self,
        launch: bool,
        seed: impl FnOnce(&Store) -> Result<Vec<u64>>,
    ) -> Result<()> {
        let new_mail = {
            let store = lock(&self.shared.store);
            let msgids = seed(&store)?;
            with_code_text(&store, store.new_mail(&msgids, unix_now())?)
        };
        self.shared.changed();
        emit_new_mail(&self.shared, &new_mail, launch);
        Ok(())
    }

    /// Marks every message of a thread read in the store, as a sync does after the user read the thread in
    /// another client, and sends `mail_cleared` as a sync does.
    #[cfg(feature = "test-fixtures")]
    pub(crate) fn read_elsewhere(&self, thread_id: i64) -> Result<()> {
        self.clearing(|| {
            let store = lock(&self.shared.store);
            for row in store.thread(thread_id, Mailbox::All)? {
                store.set_flag(row.id, "\\Seen", true)?;
            }
            Ok(())
        })?;
        self.shared.changed();
        Ok(())
    }
}

impl Drop for Account {
    fn drop(&mut self) {
        if let Some(worker) = lock(&self.worker).take() {
            let _ = worker.jobs.send(Job::Stop);
            let _ = worker.handle.join();
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::model::Category;
    use crate::store::StoredMessage;

    /// Stores message `n` (UID `n`) of thread 1 with `labels`, and gives its id.
    fn message(store: &Store, n: u32, labels: &[&str]) -> MessageId {
        store
            .upsert_message(&StoredMessage {
                gm_msgid: u64::from(n),
                gm_thrid: 1,
                uid: n,
                labels: labels.iter().map(|l| (*l).to_owned()).collect(),
                flags: vec![],
                date: i64::from(n),
                from_name: "Ann".into(),
                from_address: "ann@example.com".into(),
                to: vec![],
                cc: vec![],
                subject: "Hello".into(),
                message_id_header: None,
                references: vec![],
                snippet: String::new(),
                category: Category::Personal,
                has_attachments: false,
                raw: None,
            })
            .unwrap()
    }

    /// The All Mail UID and Gmail id of each message.
    fn ids_of(store: &Store, ids: &[MessageId]) -> HashMap<MessageId, (u32, u64)> {
        ids.iter()
            .map(|&id| {
                let uid = store.location(id).unwrap().map_or(0, |l| l.1);
                (id, (uid, store.gm_msgid(id).unwrap().unwrap_or(0)))
            })
            .collect()
    }

    /// An archive of a thread where one message was already archived takes back only the two that
    /// changed.
    #[test]
    fn late_undo_changes_only_changed_fields() {
        let store = Store::open_in_memory().unwrap();
        let ids = [
            message(&store, 1, &["\\Inbox"]),
            message(&store, 2, &["\\Inbox"]),
            message(&store, 3, &[]),
        ];
        let inbox = [Field::Label("\\Inbox")];
        let before = store.capture(&ids, &inbox, &[], &[]).unwrap();
        for &id in &ids {
            store.set_label(id, "\\Inbox", false).unwrap();
        }
        let current = store.current(&before).unwrap();
        let changes = inverse_changes(&before, &current, &ids_of(&store, &ids)).unwrap();
        assert_eq!(changes.len(), 1);
        let ServerChange::Uids(uids, action) = &changes[0] else {
            panic!("not a UID change");
        };
        assert_eq!(
            (uids.as_slice(), action.as_str()),
            (&[1, 2][..], "move_to_inbox")
        );
    }

    /// A message with UID 0 is still moving: a UID change for it is refused.
    #[test]
    fn late_undo_refuses_moving_message() {
        let store = Store::open_in_memory().unwrap();
        let id = message(&store, 1, &["\\Inbox"]);
        let before = store
            .capture(&[id], &[Field::Label("\\Inbox")], &[], &[])
            .unwrap();
        store.set_label(id, "\\Inbox", false).unwrap();
        let current = store.current(&before).unwrap();
        let moving = HashMap::from([(id, (0, 1))]);
        match inverse_changes(&before, &current, &moving) {
            Err(Error::Invalid(m)) => {
                assert_eq!(m, "This message is still moving. Try again in a moment.");
            }
            _ => panic!("not refused"),
        }
    }
}
