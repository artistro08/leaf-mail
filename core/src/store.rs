//! SQLite store for messages, local state, senders, settings and sync state.

use crate::model::{Category, Error, Label, MessageId, Result, Section, Summary, View};
use crate::search;
use rusqlite::types::Value;
use rusqlite::{Connection, OptionalExtension, Transaction, TransactionBehavior, params};
use std::collections::{HashMap, HashSet};
use std::path::Path;
use std::time::Duration;

const SCHEMA: &str = "
PRAGMA journal_mode = WAL;
PRAGMA foreign_keys = ON;
PRAGMA user_version = 5;
CREATE TABLE IF NOT EXISTS messages (
  id INTEGER PRIMARY KEY,
  gm_msgid INTEGER NOT NULL UNIQUE,
  gm_thrid INTEGER NOT NULL,
  uid INTEGER NOT NULL,
  mailbox TEXT NOT NULL DEFAULT 'all',
  date INTEGER NOT NULL,
  from_name TEXT NOT NULL,
  from_address TEXT NOT NULL,
  to_json TEXT NOT NULL,
  cc_json TEXT NOT NULL,
  subject TEXT NOT NULL,
  message_id_header TEXT,
  refs_json TEXT NOT NULL,
  snippet TEXT NOT NULL,
  category TEXT NOT NULL,
  has_attachments INTEGER NOT NULL,
  raw BLOB,
  snoozed_until INTEGER,
  trashed_at INTEGER,
  dmarc_pass INTEGER NOT NULL DEFAULT 0
);
CREATE INDEX IF NOT EXISTS messages_thread ON messages (gm_thrid);
CREATE INDEX IF NOT EXISTS messages_from ON messages (from_address);
CREATE INDEX IF NOT EXISTS messages_mailbox_uid ON messages (mailbox, uid);
CREATE INDEX IF NOT EXISTS messages_msgid_header ON messages (message_id_header);
CREATE TABLE IF NOT EXISTS labels (
  msg_id INTEGER NOT NULL REFERENCES messages(id) ON DELETE CASCADE,
  label TEXT NOT NULL,
  PRIMARY KEY (msg_id, label)
);
CREATE TABLE IF NOT EXISTS flags (
  msg_id INTEGER NOT NULL REFERENCES messages(id) ON DELETE CASCADE,
  flag TEXT NOT NULL,
  PRIMARY KEY (msg_id, flag)
);
CREATE TABLE IF NOT EXISTS threads (
  thread_id INTEGER PRIMARY KEY,
  priority INTEGER NOT NULL
);
CREATE TABLE IF NOT EXISTS senders (
  address TEXT PRIMARY KEY,
  category_override TEXT,
  vip INTEGER NOT NULL,
  accepted INTEGER NOT NULL,
  blocked INTEGER NOT NULL,
  mailed_by_user INTEGER NOT NULL,
  blocked_at INTEGER
);
CREATE TABLE IF NOT EXISTS settings (
  key TEXT PRIMARY KEY,
  value TEXT NOT NULL
);
CREATE TABLE IF NOT EXISTS sync_state (
  id INTEGER PRIMARY KEY CHECK (id = 1),
  uidvalidity INTEGER NOT NULL,
  last_uid INTEGER NOT NULL,
  modseq INTEGER NOT NULL
);
CREATE TABLE IF NOT EXISTS pending (
  id INTEGER PRIMARY KEY,
  uids_json TEXT NOT NULL,
  action TEXT NOT NULL,
  address TEXT,
  msgids_json TEXT NOT NULL DEFAULT '[]',
  attempts INTEGER NOT NULL DEFAULT 0,
  due_at INTEGER NOT NULL DEFAULT 0
);
CREATE TABLE IF NOT EXISTS contacts (
  resource TEXT NOT NULL,
  email TEXT NOT NULL,
  name TEXT NOT NULL,
  photo_url TEXT,
  PRIMARY KEY (resource, email)
);
CREATE INDEX IF NOT EXISTS contacts_email ON contacts (email);
";

/// Version of `SCHEMA`. Version 2 added the `pending` table. Version 3 added `messages.mailbox`,
/// `pending.msgids_json` and `pending.attempts`. Version 4 added `pending.due_at`. Version 5 added the `contacts` table
/// (Google contacts) and `messages.dmarc_pass`. All tables use `IF NOT EXISTS`, so
/// the schema also brings an older store up to date. `ADDED_COLUMNS` adds the new columns to the tables of an older
/// store.
const SCHEMA_VERSION: i64 = 5;

/// The due time of a held send that failed and waits for the next sync (`Store::park_send`).
const PARKED: i64 = i64::MAX;

/// Columns added after version 2: table, column and definition.
const ADDED_COLUMNS: [(&str, &str, &str); 6] = [
    ("messages", "mailbox", "TEXT NOT NULL DEFAULT 'all'"),
    ("pending", "msgids_json", "TEXT NOT NULL DEFAULT '[]'"),
    ("pending", "attempts", "INTEGER NOT NULL DEFAULT 0"),
    ("pending", "due_at", "INTEGER NOT NULL DEFAULT 0"),
    ("messages", "dmarc_pass", "INTEGER NOT NULL DEFAULT 0"),
    ("senders", "blocked_at", "INTEGER"),
];

/// A Google contact as the contacts sync writes it to the store.
#[derive(Debug, Clone, PartialEq, Default)]
pub struct Contact {
    /// People API resource name, for example `people/c1` or `otherContacts/c2`.
    pub resource: String,
    /// Display name. Empty when the contact has none.
    pub name: String,
    /// Email addresses.
    pub emails: Vec<String>,
    /// URL of the contact photo. `None` when the contact has only the default photo.
    pub photo_url: Option<String>,
    /// True when the sync reports the contact as deleted.
    pub deleted: bool,
}

/// A match of `Store::contact_matches`.
#[derive(Debug, Clone, PartialEq)]
pub struct ContactMatch {
    /// Address in lower case.
    pub email: String,
    /// Name from the contact, else from the newest message of the address. Can be empty.
    pub name: String,
    /// Time of the newest message from the address, in Unix seconds. `None` when it sent no mail.
    pub last_mail: Option<i64>,
}

/// The Gmail folder that a stored message is in.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Mailbox {
    /// All Mail. Every view except Spam shows these messages.
    All,
    /// The Spam folder (`\Junk`). Only the Spam view shows these messages.
    Spam,
}

impl Mailbox {
    /// Name of the mailbox in the store.
    pub fn as_str(self) -> &'static str {
        match self {
            Mailbox::All => "all",
            Mailbox::Spam => "spam",
        }
    }
}

/// A message as the sync writes it to the store.
#[derive(Debug, Clone, PartialEq)]
pub struct StoredMessage {
    /// Gmail message id (`X-GM-MSGID`).
    pub gm_msgid: u64,
    /// Gmail thread id (`X-GM-THRID`).
    pub gm_thrid: u64,
    /// IMAP UID in its folder.
    pub uid: u32,
    /// Gmail labels, for example `\Inbox`.
    pub labels: Vec<String>,
    /// IMAP flags, for example `\Seen`.
    pub flags: Vec<String>,
    /// Send time, in Unix seconds.
    pub date: i64,
    /// Display name of the sender.
    pub from_name: String,
    /// Address of the sender.
    pub from_address: String,
    /// Recipient addresses.
    pub to: Vec<String>,
    /// Copy recipient addresses.
    pub cc: Vec<String>,
    /// Subject line.
    pub subject: String,
    /// `Message-ID` header.
    pub message_id_header: Option<String>,
    /// `References` header ids, then the `In-Reply-To` id.
    pub references: Vec<String>,
    /// Short text preview.
    pub snippet: String,
    /// Category before the sender override.
    pub category: Category,
    /// True when the message has attachments.
    pub has_attachments: bool,
    /// Full RFC 822 message, when fetched.
    pub raw: Option<Vec<u8>>,
}

/// A message in a thread view.
#[derive(Debug, Clone, PartialEq)]
pub struct MessageRow {
    /// Local row id.
    pub id: MessageId,
    /// Gmail message id.
    pub gm_msgid: u64,
    /// Display name of the sender.
    pub from_name: String,
    /// Address of the sender.
    pub from_address: String,
    /// Recipient addresses.
    pub to: Vec<String>,
    /// Copy recipient addresses.
    pub cc: Vec<String>,
    /// Send time, in Unix seconds.
    pub date: i64,
    /// Subject line.
    pub subject: String,
    /// True when the message has no `\Seen` flag.
    pub unread: bool,
    /// True when the message has attachments.
    pub has_attachments: bool,
    /// Start of the text.
    pub snippet: String,
    /// The `Message-ID` header, or `None`. Also known when the body is not stored.
    pub message_id: Option<String>,
}

/// A Gmail draft of a thread, as `Store::thread_drafts` gives it.
#[derive(Debug, Clone, PartialEq)]
pub struct ThreadDraft {
    /// Local row id. `draft_open` takes it.
    pub id: MessageId,
    /// Gmail message id: the draft id of `draft_save`, `draft_delete` and `send`.
    pub gm_msgid: u64,
    /// Names of the recipients (To, then Cc), or their addresses when no name is known.
    pub to: Vec<String>,
    /// Save time, in Unix seconds.
    pub date: i64,
    /// Short text preview of the body. The thread shows it when the body can't render.
    pub snippet: String,
}

/// A stored message as `Store::category_inputs` gives it.
#[derive(Debug, Clone, PartialEq)]
pub struct CategoryInput {
    /// Local row id.
    pub id: MessageId,
    /// Stored category, before the sender override.
    pub category: Category,
    /// Address of the sender.
    pub from_address: String,
    /// Display name of the sender.
    pub from_name: String,
    /// Subject line.
    pub subject: String,
    /// True when the store has the full RFC 822 bytes.
    pub has_raw: bool,
}

/// A server change that waits in the store until the server accepts it.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct PendingChange {
    /// Row id. The order of the changes.
    pub id: i64,
    /// UIDs in All Mail.
    pub uids: Vec<u32>,
    /// Gmail message ids, for a change that finds its messages by Gmail id.
    pub msgids: Vec<u64>,
    /// Name of the change.
    pub action: String,
    /// Sender address, for a change on all mail of a sender.
    pub address: Option<String>,
}

/// A part of a message that an action changes.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub enum Field {
    /// One Gmail label, for example `\Inbox`.
    Label(&'static str),
    /// One IMAP flag, for example `\Seen`.
    Flag(&'static str),
    /// The folder and the UID.
    Location,
    /// The end of the snooze.
    Snooze,
    /// The time the message went to Trash.
    Trashed,
}

/// The value of a `Field` before an action.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum Before {
    /// A label or flag: on or off.
    Tag(bool),
    /// The folder (`all` or `spam`) and the UID.
    Location(String, u32),
    /// A snooze end or the time of a move to Trash, in Unix seconds.
    Time(Option<i64>),
}

/// A row that an action changes. Two actions that change the same key cannot both be undone.
#[derive(Debug, Clone, PartialEq, Eq, Hash)]
pub enum Key {
    /// A part of a message.
    Message(MessageId, Field),
    /// The priority of a thread.
    Thread(i64),
    /// The decisions about a sender, by address in lower case.
    Sender(String),
}

/// The values that an action changes, before the action, and the server changes of the action. `Store::undo`
/// puts these values back and deletes the changes. Other parts of the rows stay as they are, so a later sync or
/// action on them is kept.
#[derive(Debug, Clone, Default)]
pub struct Snapshot {
    messages: Vec<(MessageId, Field, Before)>,
    /// Thread id and priority. `None` when the thread had no row.
    threads: Vec<(i64, Option<bool>)>,
    /// Sender address and row. `None` when the sender had no row.
    senders: Vec<(String, Option<SenderRow>)>,
    /// Message, user label and whether the message had it, for a move to a label.
    labels: Vec<(MessageId, String, bool)>,
    /// Ids of the queued server changes of the action.
    pub pending: Vec<i64>,
}

impl Snapshot {
    /// The message values: message, field and value.
    pub fn messages(&self) -> &[(MessageId, Field, Before)] {
        &self.messages
    }

    /// The user label values: message, label and whether the message had it.
    pub fn labels(&self) -> &[(MessageId, String, bool)] {
        &self.labels
    }

    /// Gives the keys of all values in the snapshot.
    pub fn keys(&self) -> Vec<Key> {
        let messages = self.messages.iter().map(|m| Key::Message(m.0, m.1));
        let threads = self.threads.iter().map(|t| Key::Thread(t.0));
        let senders = self.senders.iter().map(|s| Key::Sender(s.0.clone()));
        messages.chain(threads).chain(senders).collect()
    }

    /// Adds the values of another snapshot of the same account.
    pub fn extend(&mut self, other: Snapshot) {
        self.messages.extend(other.messages);
        self.threads.extend(other.threads);
        self.senders.extend(other.senders);
        self.labels.extend(other.labels);
        self.pending.extend(other.pending);
    }
}

/// What the user decided about one sender.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
pub struct SenderRow {
    /// Category that replaces the computed one.
    pub category_override: Option<Category>,
    /// True for a VIP sender.
    pub vip: bool,
    /// True when the user accepted the sender in Gatekeeper.
    pub accepted: bool,
    /// True when the user blocked the sender.
    pub blocked: bool,
    /// True when the user sent mail to this address.
    pub mailed_by_user: bool,
}

/// A blocked sender, for the Blocked senders list. See [`Store::blocked_senders`].
#[derive(Debug, Clone, PartialEq, Eq, serde::Serialize)]
pub struct BlockedSender {
    /// The address, in lower case.
    pub address: String,
    /// The name to show: a contact's name, else the newest name on the sender's mail, else the address.
    pub name: String,
    /// The time of the block in Unix seconds. `None` for a block from before v9.
    pub blocked_at: Option<i64>,
}

/// What the contact card of a sender shows. See [`Store::sender_card`].
#[derive(Debug, Clone, Copy, PartialEq, Eq, serde::Serialize)]
pub struct SenderCard {
    /// The category that the sender's mail gets.
    pub category: Category,
    /// True for a VIP sender.
    pub vip: bool,
    /// True while Gatekeeper holds the sender as new.
    pub new_sender: bool,
}

/// Where the IMAP sync stopped.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
pub struct SyncState {
    /// `UIDVALIDITY` of the synced folder.
    pub uidvalidity: u32,
    /// Highest UID that the sync stored.
    pub last_uid: u32,
    /// Highest `MODSEQ` that the sync saw.
    pub modseq: u64,
}

/// Setting with the Gmail ids of drafts that the app replaced or deleted. A sync that read them before does not bring
/// them back. See `Store::remove_draft`.
const DROPPED_DRAFTS: &str = "dropped_drafts";
/// The time that `DROPPED_DRAFTS` keeps an id.
const DROPPED_KEEP_SECS: i64 = 30 * 24 * 3600;
/// The most ids that `DROPPED_DRAFTS` keeps.
const DROPPED_MAX: usize = 200;

/// Local database. Each thread opens its own `Store` on the same file.
pub struct Store {
    conn: Connection,
}

pub(crate) fn has_label(label: &str) -> String {
    format!("EXISTS (SELECT 1 FROM labels l WHERE l.msg_id = m.id AND l.label = '{label}')")
}

/// True for a Gmail draft: the message `alias` has the `\Draft` label or flag. Only the Drafts view lists drafts.
pub(crate) fn is_draft(alias: &str) -> String {
    format!(
        "(EXISTS (SELECT 1 FROM labels dl WHERE dl.msg_id = {alias}.id AND dl.label = '\\Draft')
          OR EXISTS (SELECT 1 FROM flags df WHERE df.msg_id = {alias}.id AND df.flag = '\\Draft'))"
    )
}

/// Gmail empties Trash after 30 days.
const TRASH_KEEP_SECS: i64 = 30 * 24 * 60 * 60;

pub(crate) const SEEN: &str =
    "EXISTS (SELECT 1 FROM flags f WHERE f.msg_id = m.id AND f.flag = '\\Seen')";
const PINNED: &str =
    "EXISTS (SELECT 1 FROM flags f WHERE f.msg_id = m.id AND f.flag = '\\Flagged')";
/// True when a message of the thread of `m` in its mailbox is starred. Pin state is per thread, so a reply after
/// the pin keeps the row pinned.
pub(crate) const THREAD_PINNED: &str =
    "EXISTS (SELECT 1 FROM messages pm JOIN flags f ON f.msg_id = pm.id
     WHERE pm.gm_thrid = m.gm_thrid AND pm.mailbox = m.mailbox AND f.flag = '\\Flagged')";
/// Sent mail that is not in the inbox. Gmail can add other labels to it, for example `\Important`.
pub(crate) const SENT_ONLY: &str = "(EXISTS (SELECT 1 FROM labels l WHERE l.msg_id = m.id AND l.label = '\\Sent') \
     AND NOT EXISTS (SELECT 1 FROM labels l WHERE l.msg_id = m.id AND l.label = '\\Inbox'))";
/// True for a message in All Mail. Every view except Spam has only these.
const IN_ALL: &str = "m.mailbox = 'all'";
/// True when a waiting server change names the message by its Gmail id. The sync keeps such a message,
/// because its folder on the server changes only when the change runs.
const PENDING: &str = "m.gm_msgid IN (SELECT j.value FROM pending p, json_each(p.msgids_json) j)";
/// True when the sender of `m` is blocked. Needs the `senders s` join on `m.from_address`.
const BLOCKED: &str = "COALESCE(s.blocked, 0)";
/// True when `l.label` is a user label. Gmail system labels start with `\`, for example `\Inbox` or `\Junk`.
/// Labels under `[Imap]/` and `[Gmail]/` are folders of the server, not user labels.
pub(crate) const USER_LABEL: &str = "(substr(l.label, 1, 1) <> '\\' \
     AND l.label NOT LIKE '[Imap]/%' AND l.label NOT LIKE '[Gmail]/%')";
// A sender is new when not accepted, not mailed by the user, not blocked, and not known before `since`.
// Addresses are stored in lower case, so the `messages_from` index applies.
fn new_sender(since: i64) -> String {
    format!(
        "(NOT COALESCE(s.accepted, 0) AND NOT COALESCE(s.mailed_by_user, 0) AND NOT COALESCE(s.blocked, 0) \
         AND NOT EXISTS (SELECT 1 FROM messages e WHERE e.from_address = m.from_address
             AND e.mailbox = 'all' AND e.date < {since}))"
    )
}

/// Commits a transaction from `Store::write_tx`. Does nothing for `None`.
fn commit(tx: Option<Transaction<'_>>) -> Result<()> {
    if let Some(tx) = tx {
        tx.commit()?;
    }
    Ok(())
}

fn to_json(list: &[String]) -> Result<String> {
    Ok(serde_json::to_string(list)?)
}

fn from_json(text: &str) -> Result<Vec<String>> {
    Ok(serde_json::from_str(text)?)
}

/// Sort key of a list: by section, then newest first, then the older thread first, as Spark's `inboxOrSnoozeDate
/// DESC, pk` (spark-order-findings.md). A snoozed thread sorts by the later of its mail and the end of its snooze, so
/// a returned snooze comes up at its return and new mail after that still moves it up. The service merges the lists
/// of the accounts with the same key.
pub fn list_order(s: &Summary) -> (Option<Section>, std::cmp::Reverse<i64>, i64) {
    (
        s.section,
        std::cmp::Reverse(s.snoozed_until.map_or(s.date, |end| end.max(s.date))),
        s.thread_id,
    )
}

/// SQL condition: message `m` is a reaction that folds into a real message of its thread in the same mailbox. Lists
/// leave such rows out, so the thread shows its real mail and a reaction never moves it up. A thread of only
/// reactions still lists.
fn folded_reaction(m: &str) -> String {
    format!(
        "({m}.category = 'reaction' AND EXISTS (SELECT 1 FROM messages p WHERE p.gm_thrid = {m}.gm_thrid
         AND p.mailbox = {m}.mailbox AND p.category <> 'reaction' AND NOT {}))",
        is_draft("p")
    )
}

fn section_of(s: &Summary) -> Section {
    if s.pinned {
        Section::Pinned
    } else if s.priority {
        Section::Priority
    } else {
        match s.category {
            Category::Personal | Category::Invitation | Category::Reaction => Section::People,
            Category::Notification => Section::Notifications,
            Category::Newsletter => Section::Newsletters,
        }
    }
}

impl Store {
    /// Opens or creates the database file at `path`.
    ///
    /// Uses WAL mode and waits up to 5 seconds when another connection holds a lock.
    pub fn open(path: &Path) -> Result<Store> {
        Store::init(Connection::open(path)?)
    }

    /// Opens a database in memory. Used by tests.
    pub fn open_in_memory() -> Result<Store> {
        Store::init(Connection::open_in_memory()?)
    }

    /// Starts a write transaction that takes the write lock at once. Gives `None` inside a transaction,
    /// because the outer transaction then holds the lock.
    ///
    /// A deferred transaction that reads first fails at once with `database is locked` when another
    /// connection wrote in between. The busy timeout does not help there. This one waits instead.
    fn write_tx(&self) -> Result<Option<Transaction<'_>>> {
        if !self.conn.is_autocommit() {
            return Ok(None);
        }
        Ok(Some(Transaction::new_unchecked(
            &self.conn,
            TransactionBehavior::Immediate,
        )?))
    }

    /// Runs `f` in one write transaction. An error rolls back all writes of `f`.
    pub fn in_tx<R>(&self, f: impl FnOnce() -> Result<R>) -> Result<R> {
        let tx = self.write_tx()?;
        let value = f()?;
        commit(tx)?;
        Ok(value)
    }

    fn init(conn: Connection) -> Result<Store> {
        conn.busy_timeout(Duration::from_secs(5))?;
        let version: i64 = conn.query_row("PRAGMA user_version", [], |r| r.get(0))?;
        if version > SCHEMA_VERSION {
            return Err(Error::Storage(
                "The mail store is from a newer version of Mail.".into(),
            ));
        }
        for (table, column, definition) in ADDED_COLUMNS {
            let (has_table, has_column): (bool, bool) = conn.query_row(
                "SELECT EXISTS (SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = ?1),
                        EXISTS (SELECT 1 FROM pragma_table_info(?1) WHERE name = ?2)",
                [table, column],
                |r| Ok((r.get(0)?, r.get(1)?)),
            )?;
            if has_table && !has_column {
                conn.execute_batch(&format!(
                    "ALTER TABLE {table} ADD COLUMN {column} {definition}"
                ))?;
            }
        }
        conn.execute_batch(SCHEMA)?;
        Ok(Store { conn })
    }

    /// Inserts a message of All Mail, or updates it when its `gm_msgid` exists. See `upsert_in`.
    pub fn upsert_message(&self, m: &StoredMessage) -> Result<MessageId> {
        self.upsert_in(m, Mailbox::All)
    }

    /// Inserts a message of `mailbox`, or updates it when its `gm_msgid` exists.
    ///
    /// The Gmail id is the identity across folders. A message that moved between All Mail and Spam keeps
    /// its row and gets the new folder and UID. Keeps the existing raw bytes when `raw` is `None`. Keeps
    /// the snooze time. Stores the sender address in lower case. Writes all rows in one transaction.
    pub fn upsert_in(&self, m: &StoredMessage, mailbox: Mailbox) -> Result<MessageId> {
        let tx = self.write_tx()?;
        let id: MessageId = self.conn.query_row(
            "INSERT INTO messages (gm_msgid, gm_thrid, uid, date, from_name, from_address, to_json, cc_json,
                 subject, message_id_header, refs_json, snippet, category, has_attachments, raw, mailbox)
             VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11, ?12, ?13, ?14, ?15, ?16)
             ON CONFLICT (gm_msgid) DO UPDATE SET
                 gm_thrid = excluded.gm_thrid, uid = excluded.uid, mailbox = excluded.mailbox,
                 date = excluded.date,
                 from_name = excluded.from_name, from_address = excluded.from_address,
                 to_json = excluded.to_json, cc_json = excluded.cc_json, subject = excluded.subject,
                 message_id_header = excluded.message_id_header, refs_json = excluded.refs_json,
                 snippet = excluded.snippet, category = excluded.category,
                 has_attachments = excluded.has_attachments, raw = COALESCE(excluded.raw, raw)
             RETURNING id",
            params![
                m.gm_msgid as i64,
                m.gm_thrid as i64,
                m.uid,
                m.date,
                m.from_name,
                m.from_address.to_lowercase(),
                to_json(&m.to)?,
                to_json(&m.cc)?,
                m.subject,
                m.message_id_header,
                to_json(&m.references)?,
                m.snippet,
                m.category.as_str(),
                m.has_attachments,
                m.raw,
                mailbox.as_str(),
            ],
            |r| r.get(0),
        )?;
        self.replace_tags("labels", "label", id, &m.labels)?;
        self.replace_tags("flags", "flag", id, &m.flags)?;
        commit(tx)?;
        Ok(id)
    }

    fn replace_tags(
        &self,
        table: &str,
        column: &str,
        id: MessageId,
        values: &[String],
    ) -> Result<()> {
        self.conn
            .execute(&format!("DELETE FROM {table} WHERE msg_id = ?1"), [id])?;
        let mut insert = self.conn.prepare(&format!(
            "INSERT OR IGNORE INTO {table} (msg_id, {column}) VALUES (?1, ?2)"
        ))?;
        for v in values {
            insert.execute(params![id, v])?;
        }
        Ok(())
    }

    fn id_of(&self, gm_msgid: u64) -> Result<Option<MessageId>> {
        Ok(self
            .conn
            .query_row(
                "SELECT id FROM messages WHERE gm_msgid = ?1",
                [gm_msgid as i64],
                |r| r.get(0),
            )
            .optional()?)
    }

    /// Returns the full RFC 822 bytes, or `None` when not fetched yet.
    pub fn raw(&self, id: MessageId) -> Result<Option<Vec<u8>>> {
        let found: Option<Option<Vec<u8>>> = self
            .conn
            .query_row("SELECT raw FROM messages WHERE id = ?1", [id], |r| r.get(0))
            .optional()?;
        Ok(found.flatten())
    }

    /// Replaces the labels of a message. Does nothing when the message is unknown.
    pub fn set_labels(&self, gm_msgid: u64, labels: &[String]) -> Result<()> {
        let tx = self.write_tx()?;
        if let Some(id) = self.id_of(gm_msgid)? {
            self.replace_tags("labels", "label", id, labels)?;
        }
        commit(tx)
    }

    /// Replaces the flags of a message. Does nothing when the message is unknown.
    pub fn set_flags(&self, gm_msgid: u64, flags: &[String]) -> Result<()> {
        let tx = self.write_tx()?;
        if let Some(id) = self.id_of(gm_msgid)? {
            self.replace_tags("flags", "flag", id, flags)?;
        }
        commit(tx)
    }

    /// Adds or removes one label of a message.
    pub fn set_label(&self, id: MessageId, label: &str, on: bool) -> Result<()> {
        self.set_tag("labels", "label", id, label, on)
    }

    /// Adds or removes one flag of a message.
    pub fn set_flag(&self, id: MessageId, flag: &str, on: bool) -> Result<()> {
        self.set_tag("flags", "flag", id, flag, on)
    }

    fn set_tag(
        &self,
        table: &str,
        column: &str,
        id: MessageId,
        value: &str,
        on: bool,
    ) -> Result<()> {
        let sql = if on {
            format!("INSERT OR IGNORE INTO {table} (msg_id, {column}) VALUES (?1, ?2)")
        } else {
            format!("DELETE FROM {table} WHERE msg_id = ?1 AND {column} = ?2")
        };
        self.conn.execute(&sql, params![id, value])?;
        Ok(())
    }

    /// Moves a message to the local Trash: removes `\Inbox`, adds `\Trash`, and saves `now`.
    pub fn set_trashed(&self, id: MessageId, now: i64) -> Result<()> {
        let tx = self.write_tx()?;
        self.set_label(id, "\\Inbox", false)?;
        self.set_label(id, "\\Trash", true)?;
        self.conn.execute(
            "UPDATE messages SET trashed_at = ?2 WHERE id = ?1",
            params![id, now],
        )?;
        commit(tx)
    }

    /// Deletes every message of All Mail whose UID is not in `keep_uids`. Returns the number deleted.
    ///
    /// Gmail All Mail does not contain Trash. So a message that the user trashed stays as a
    /// local tombstone. Gmail deletes Trash after 30 days, so tombstones older than that go too.
    /// A message that a waiting server change names stays. A message without a UID stays too: the sync
    /// finds it by Gmail id, and deletes it only when no folder has it.
    pub fn remove_missing(&self, keep_uids: &[u32], up_to: MessageId, now: i64) -> Result<usize> {
        let keep = serde_json::to_string(keep_uids)?;
        let trash = has_label("\\Trash");
        Ok(self.conn.execute(
            &format!(
                "DELETE FROM messages AS m WHERE {IN_ALL} AND uid NOT IN (SELECT value FROM json_each(?1))
                 AND m.uid > 0 AND m.id <= ?3
                 AND NOT (COALESCE(m.trashed_at, 0) > ?2 AND {trash}) AND NOT {PENDING}"
            ),
            params![keep, now - TRASH_KEEP_SECS, up_to],
        )?)
    }

    /// Gives the highest row id. A sync keeps rows above the value at its start: a draft saved during the sync.
    pub fn max_id(&self) -> Result<MessageId> {
        Ok(self
            .conn
            .query_row("SELECT COALESCE(MAX(id), 0) FROM messages", [], |r| {
                r.get(0)
            })?)
    }

    /// Deletes every message of Spam whose UID is not in `keep_uids`. Returns the number deleted.
    ///
    /// A message that a waiting server change names stays, and so does a message without a UID.
    pub fn remove_missing_spam(&self, keep_uids: &[u32]) -> Result<usize> {
        Ok(self.conn.execute(
            &format!(
                "DELETE FROM messages AS m WHERE m.mailbox = 'spam'
                 AND m.uid > 0 AND m.uid NOT IN (SELECT value FROM json_each(?1)) AND NOT {PENDING}"
            ),
            [serde_json::to_string(keep_uids)?],
        )?)
    }

    /// Moves messages to `to` and returns the Gmail ids of the messages that moved.
    ///
    /// The UID in the new folder is not known until the server moves the message, so it becomes 0. Mail
    /// that moves to All Mail goes to the inbox. A snooze ends, so the mail does not hide when it comes back.
    /// Messages already in `to` do not change.
    pub fn move_mailbox(&self, ids: &[MessageId], to: Mailbox) -> Result<Vec<u64>> {
        let tx = self.write_tx()?;
        let moved: Vec<(MessageId, i64)> = self
            .conn
            .prepare(
                "UPDATE messages SET mailbox = ?2, uid = 0, snoozed_until = NULL
                 WHERE id IN (SELECT value FROM json_each(?1)) AND mailbox <> ?2
                 RETURNING id, gm_msgid",
            )?
            .query_map(params![serde_json::to_string(ids)?, to.as_str()], |r| {
                Ok((r.get(0)?, r.get(1)?))
            })?
            .collect::<rusqlite::Result<_>>()?;
        if to == Mailbox::All {
            for &(id, _) in &moved {
                self.set_label(id, "\\Inbox", true)?;
            }
        }
        commit(tx)?;
        Ok(moved.into_iter().map(|(_, msgid)| msgid as u64).collect())
    }

    /// Sets the new UID of a moved message, when the message is still in `mailbox` and its UID is unknown.
    ///
    /// A later local move changes the folder, so the UID of an older move does not apply then.
    pub fn set_moved_uid(&self, gm_msgid: u64, mailbox: Mailbox, uid: u32) -> Result<()> {
        self.conn.execute(
            "UPDATE messages SET uid = ?3 WHERE gm_msgid = ?1 AND mailbox = ?2 AND uid = 0",
            params![gm_msgid as i64, mailbox.as_str(), uid],
        )?;
        Ok(())
    }

    /// Returns the Gmail ids of the messages whose UID is unknown and that no waiting change names. A
    /// server change for them failed, so the sync must find them again. Outbox rows are not on the server, so they
    /// are left out.
    pub fn lost_msgids(&self) -> Result<Vec<u64>> {
        Ok(self
            .conn
            .prepare(&format!(
                "SELECT m.gm_msgid FROM messages m WHERE m.uid = 0 AND m.gm_msgid > 0 AND NOT {PENDING}"
            ))?
            .query_map([], |r| r.get::<_, i64>(0))?
            .map(|r| r.map(|v| v as u64))
            .collect::<rusqlite::Result<_>>()?)
    }

    /// Deletes the messages with these Gmail ids.
    pub fn delete_msgids(&self, msgids: &[u64]) -> Result<()> {
        let msgids: Vec<i64> = msgids.iter().map(|&m| m as i64).collect();
        self.conn.execute(
            "DELETE FROM messages WHERE gm_msgid IN (SELECT value FROM json_each(?1))",
            [serde_json::to_string(&msgids)?],
        )?;
        Ok(())
    }

    /// Deletes the stored spam with a known UID, after the Spam UIDs changed. A message that a waiting
    /// change names stays.
    pub fn clear_spam(&self) -> Result<()> {
        self.conn.execute(
            &format!(
                "DELETE FROM messages AS m WHERE m.mailbox = 'spam' AND m.uid > 0 AND NOT {PENDING}"
            ),
            [],
        )?;
        Ok(())
    }

    /// Returns true when the UID of one of the messages is not known yet, because it moves between folders. An outbox
    /// row has no UID, but it does not move.
    pub fn any_moving(&self, ids: &[MessageId]) -> Result<bool> {
        Ok(self.conn.query_row(
            "SELECT EXISTS (SELECT 1 FROM messages
             WHERE id IN (SELECT value FROM json_each(?1)) AND uid = 0 AND gm_msgid > 0)",
            [serde_json::to_string(ids)?],
            |r| r.get(0),
        )?)
    }

    /// Sets the folder and UID of a message. Does nothing when the message is unknown.
    pub fn set_location(&self, gm_msgid: u64, mailbox: Mailbox, uid: u32) -> Result<()> {
        self.conn.execute(
            "UPDATE messages SET mailbox = ?2, uid = ?3 WHERE gm_msgid = ?1",
            params![gm_msgid as i64, mailbox.as_str(), uid],
        )?;
        Ok(())
    }

    /// Returns the folder and UID of a message, or `None` when the message is unknown. UID 0 means
    /// that the UID is not known until the next sync.
    pub fn location(&self, id: MessageId) -> Result<Option<(Mailbox, u32)>> {
        let row: Option<(String, u32)> = self
            .conn
            .query_row(
                "SELECT mailbox, uid FROM messages WHERE id = ?1",
                [id],
                |r| Ok((r.get(0)?, r.get(1)?)),
            )
            .optional()?;
        Ok(row.map(|(mailbox, uid)| {
            let mailbox = if mailbox == "spam" {
                Mailbox::Spam
            } else {
                Mailbox::All
            };
            (mailbox, uid)
        }))
    }

    /// Returns true when the store has the message with this Gmail id.
    pub fn has_message(&self, gm_msgid: u64) -> Result<bool> {
        Ok(self.id_of(gm_msgid)?.is_some())
    }

    /// Sets the date of stored All Mail messages to the time Gmail received them, by UID. Outbox rows (a Gmail
    /// id below 0) and UIDs that the store does not have stay as they are. Gives the count of changed rows.
    pub fn set_received_dates(&self, dates: &[(u32, i64)]) -> Result<usize> {
        let mut changed = 0;
        let tx = self.write_tx()?;
        {
            let mut update = self.conn.prepare_cached(
                "UPDATE messages SET date = ?2 WHERE uid = ?1 AND mailbox = 'all' AND gm_msgid >= 0 AND date <> ?2",
            )?;
            for &(uid, date) in dates {
                changed += update.execute(params![uid, date])?;
            }
        }
        commit(tx)?;
        Ok(changed)
    }

    /// Returns the known UIDs of the stored messages of All Mail.
    pub fn uids(&self) -> Result<Vec<u32>> {
        self.uids_in(Mailbox::All)
    }

    /// Returns the known UIDs of the stored messages of Spam.
    pub fn spam_uids(&self) -> Result<Vec<u32>> {
        self.uids_in(Mailbox::Spam)
    }

    fn uids_in(&self, mailbox: Mailbox) -> Result<Vec<u32>> {
        Ok(self
            .conn
            .prepare("SELECT uid FROM messages WHERE mailbox = ?1 AND uid > 0")?
            .query_map([mailbox.as_str()], |r| r.get(0))?
            .collect::<rusqlite::Result<_>>()?)
    }

    /// Returns true when the app replaced or deleted the draft with this Gmail id, or a waiting server change names
    /// it. A sync then does not store it again.
    pub fn is_dropped_draft(&self, gm_msgid: u64) -> Result<bool> {
        Ok(self.conn.query_row(
            "SELECT EXISTS (SELECT 1 FROM pending p, json_each(p.msgids_json) j WHERE j.value = ?1)",
            [gm_msgid as i64],
            |r| r.get::<_, bool>(0),
        )? || self.dropped_drafts()?.iter().any(|&(id, _)| id == gm_msgid))
    }

    /// The drafts that the app replaced or deleted, as (Gmail id, Unix time), from the `dropped_drafts` setting.
    fn dropped_drafts(&self) -> Result<Vec<(u64, i64)>> {
        Ok(match self.setting(DROPPED_DRAFTS)? {
            Some(json) => serde_json::from_str(&json).unwrap_or_default(),
            None => vec![],
        })
    }

    /// Returns true when one of the messages is a Gmail draft.
    pub fn any_draft(&self, ids: &[MessageId]) -> Result<bool> {
        Ok(self.conn.query_row(
            &format!(
                "SELECT EXISTS (SELECT 1 FROM messages m
                 WHERE m.id IN (SELECT value FROM json_each(?1)) AND {})",
                is_draft("m")
            ),
            [serde_json::to_string(ids)?],
            |r| r.get(0),
        )?)
    }

    /// Gives the row id of the Gmail draft with this Gmail id, or `None` when the store has no such draft.
    pub fn draft_id(&self, gm_msgid: u64) -> Result<Option<MessageId>> {
        Ok(self
            .conn
            .query_row(
                &format!(
                    "SELECT m.id FROM messages m WHERE m.gm_msgid = ?1 AND {}",
                    is_draft("m")
                ),
                [gm_msgid as i64],
                |r| r.get(0),
            )
            .optional()?)
    }

    /// Deletes the stored Gmail draft with this Gmail id, and keeps the id so a sync does not bring the draft back.
    /// A message that is not a draft stays.
    pub fn remove_draft(&self, gm_msgid: u64) -> Result<()> {
        // A sync reads a draft again only for a short time, so the list keeps 30 days and at most 200 ids.
        let now = crate::sync::unix_now();
        let mut dropped = self.dropped_drafts()?;
        dropped.retain(|&(id, at)| id != gm_msgid && at > now - DROPPED_KEEP_SECS);
        dropped.push((gm_msgid, now));
        dropped.drain(..dropped.len().saturating_sub(DROPPED_MAX));
        self.set_setting(DROPPED_DRAFTS, &serde_json::to_string(&dropped)?)?;
        self.conn.execute(
            &format!(
                "DELETE FROM messages AS m WHERE m.gm_msgid = ?1 AND {}",
                is_draft("m")
            ),
            [gm_msgid as i64],
        )?;
        Ok(())
    }

    /// Gives a Gmail id and an All Mail UID that no stored message has, for a draft of offline mode (test runs).
    pub fn next_local_ids(&self) -> Result<(u64, u32)> {
        let (msgid, uid): (i64, u32) = self.conn.query_row(
            "SELECT MAX(COALESCE(MAX(gm_msgid), 0), 0) + 1, COALESCE(MAX(uid), 0) + 1 FROM messages",
            [],
            |r| Ok((r.get(0)?, r.get(1)?)),
        )?;
        Ok((msgid as u64, uid))
    }

    /// Gives the Gmail id of a stored message, or `None` when it is unknown.
    pub fn gm_msgid(&self, id: MessageId) -> Result<Option<u64>> {
        Ok(self
            .conn
            .query_row("SELECT gm_msgid FROM messages WHERE id = ?1", [id], |r| {
                r.get::<_, i64>(0)
            })
            .optional()?
            .map(|v| v as u64))
    }

    /// Gives the row id of the stored message of All Mail whose `Message-ID` header is `header`. Drafts are left out.
    pub fn id_by_message_id(&self, header: &str) -> Result<Option<MessageId>> {
        Ok(self
            .conn
            .query_row(
                &format!(
                    "SELECT m.id FROM messages m WHERE m.message_id_header = ?1 AND {IN_ALL} AND NOT {}
                     ORDER BY m.date DESC LIMIT 1",
                    is_draft("m")
                ),
                [header],
                |r| r.get(0),
            )
            .optional()?)
    }

    /// Keeps the All Mail part of the store small. Returns the number of deleted messages.
    ///
    /// Only the newest `bodies` messages by UID keep their raw bytes. The body is fetched again when the
    /// user opens an older one. Messages that are not among the newest `keep` are deleted, unless their
    /// thread has a message in the inbox, pinned, snoozed or in Trash. `remove_missing` deletes Trash
    /// after 30 days. Spam has its own limit in the sync. A message with UID 0 moved and waits for its new
    /// UID, so it keeps its row and its body.
    pub fn prune(&self, keep: usize, bodies: usize, now: i64) -> Result<usize> {
        let inbox = has_label("\\Inbox");
        let trash = has_label("\\Trash");
        let draft = is_draft("m");
        let tx = self.write_tx()?;
        // A draft keeps its body, so it opens in compose without the server.
        self.conn.execute(
            &format!(
                "UPDATE messages AS m SET raw = NULL WHERE raw IS NOT NULL AND mailbox = 'all' AND uid > 0
                 AND NOT {draft}
                 AND id NOT IN (SELECT id FROM messages WHERE mailbox = 'all' ORDER BY uid DESC LIMIT ?1)"
            ),
            [bodies as i64],
        )?;
        // A thread stays whole, so the reader still shows the sent replies and older messages of a kept thread.
        let deleted = self.conn.execute(
            &format!(
                "DELETE FROM messages
                 WHERE mailbox = 'all' AND uid > 0
                 AND id NOT IN (SELECT id FROM messages WHERE mailbox = 'all' ORDER BY uid DESC LIMIT ?1)
                 AND gm_thrid NOT IN (SELECT m.gm_thrid FROM messages m
                     WHERE {inbox} OR {PINNED} OR {trash} OR {draft} OR COALESCE(m.snoozed_until > ?2, 0))"
            ),
            params![keep as i64, now],
        )?;
        commit(tx)?;
        Ok(deleted)
    }

    /// Adds a server change at the end of the queue and returns its id. The change can go to the server from
    /// `due_at` on, in Unix milliseconds.
    pub fn push_pending(
        &self,
        uids: &[u32],
        action: &str,
        address: Option<&str>,
        due_at: i64,
    ) -> Result<i64> {
        self.conn.execute(
            "INSERT INTO pending (uids_json, action, address, due_at) VALUES (?1, ?2, ?3, ?4)",
            params![serde_json::to_string(uids)?, action, address, due_at],
        )?;
        Ok(self.conn.last_insert_rowid())
    }

    /// Adds a server change that finds its messages by Gmail id at the end of the queue, and returns its id.
    pub fn push_pending_msgids(&self, msgids: &[u64], action: &str, due_at: i64) -> Result<i64> {
        // The store keeps Gmail ids as signed integers, so `PENDING` compares like with like.
        let msgids: Vec<i64> = msgids.iter().map(|&m| m as i64).collect();
        self.conn.execute(
            "INSERT INTO pending (uids_json, action, msgids_json, due_at) VALUES ('[]', ?1, ?2, ?3)",
            params![action, serde_json::to_string(&msgids)?, due_at],
        )?;
        Ok(self.conn.last_insert_rowid())
    }

    /// [`Store::push_pending_msgids`] with an `address` value: where a move from Spam or Trash ends (`inbox` or
    /// `done`).
    pub fn push_pending_msgids_to(
        &self,
        msgids: &[u64],
        action: &str,
        address: Option<&str>,
        due_at: i64,
    ) -> Result<i64> {
        let id = self.push_pending_msgids(msgids, action, due_at)?;
        self.conn.execute(
            "UPDATE pending SET address = ?2 WHERE id = ?1",
            params![id, address],
        )?;
        Ok(id)
    }

    /// Adds a held send at the end of the queue and returns its id. `address` holds the outbox row and the
    /// recipients as JSON, and `msgids` the Gmail draft to delete after the send.
    pub fn push_send(&self, address: &str, msgids: &[u64], due_at: i64) -> Result<i64> {
        let msgids: Vec<i64> = msgids.iter().map(|&m| m as i64).collect();
        self.conn.execute(
            "INSERT INTO pending (uids_json, action, address, msgids_json, due_at) VALUES ('[]', 'send', ?1, ?2, ?3)",
            params![address, serde_json::to_string(&msgids)?, due_at],
        )?;
        Ok(self.conn.last_insert_rowid())
    }

    /// Gives the waiting send of the Gmail draft `draft`: its queue id, its outbox id and its due time (0 while it is
    /// delivering, `i64::MAX` while parked). `None` when no send of the draft waits.
    pub fn queued_send_of_draft(&self, draft: u64) -> Result<Option<(i64, i64, i64)>> {
        let row: Option<(i64, String, i64)> = self
            .conn
            .query_row(
                "SELECT id, address, due_at FROM pending
                 WHERE action = 'send' AND EXISTS (SELECT 1 FROM json_each(msgids_json) WHERE value = ?1)
                 ORDER BY id LIMIT 1",
                [draft as i64],
                |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?)),
            )
            .optional()?;
        let Some((id, address, due_at)) = row else {
            return Ok(None);
        };
        let address: serde_json::Value = serde_json::from_str(&address)?;
        let outbox = address["outbox"]
            .as_i64()
            .ok_or_else(|| Error::Storage("a queued send has no outbox row".into()))?;
        Ok(Some((id, outbox, due_at)))
    }

    /// Gives a Gmail id for a new outbox row: below 0, below every stored id and below the outbox id of every waiting
    /// send. Gmail ids are positive, so no message of Gmail can have it. A waiting send can name an outbox row that
    /// Gmail's copy took over; a new row with its id would make that send deliver the new text.
    pub fn next_outbox_msgid(&self) -> Result<i64> {
        Ok(self.conn.query_row(
            "SELECT MIN(
                 COALESCE((SELECT MIN(gm_msgid) FROM messages), 0),
                 COALESCE((SELECT MIN(json_extract(address, '$.outbox')) FROM pending WHERE action = 'send'), 0),
                 0
             ) - 1",
            [],
            |r| r.get(0),
        )?)
    }

    /// Gives the stored message of an outbox row, or `None` when the row is gone.
    pub fn outbox_raw(&self, gm_msgid: i64) -> Result<Option<Vec<u8>>> {
        Ok(self
            .conn
            .query_row(
                "SELECT raw FROM messages WHERE gm_msgid = ?1 AND gm_msgid < 0",
                [gm_msgid],
                |r| r.get(0),
            )
            .optional()?
            .flatten())
    }

    /// Deletes an outbox row. Only an outbox row goes.
    pub fn remove_outbox(&self, gm_msgid: i64) -> Result<()> {
        self.conn.execute(
            "DELETE FROM messages WHERE gm_msgid = ?1 AND gm_msgid < 0",
            [gm_msgid],
        )?;
        Ok(())
    }

    /// Gives the outbox row whose `Message-ID` is `header` the Gmail id `gm_msgid`, when Gmail's copy of the sent
    /// message comes. The copy then updates that row, so the message keeps its id and an answer that is open on it
    /// still finds it. Other outbox rows with that header go.
    pub fn adopt_outbox_copy(&self, header: &str, gm_msgid: u64) -> Result<()> {
        self.conn.execute(
            "UPDATE messages SET gm_msgid = ?2
             WHERE id = (SELECT MIN(id) FROM messages WHERE message_id_header = ?1 AND gm_msgid < 0)
               AND NOT EXISTS (SELECT 1 FROM messages WHERE gm_msgid = ?2)",
            params![header, gm_msgid as i64],
        )?;
        self.conn.execute(
            "DELETE FROM messages WHERE message_id_header = ?1 AND gm_msgid < 0",
            [header],
        )?;
        Ok(())
    }

    /// Returns true when one of the messages is an outbox row.
    pub fn any_outbox(&self, ids: &[MessageId]) -> Result<bool> {
        Ok(self.conn.query_row(
            "SELECT EXISTS (SELECT 1 FROM messages WHERE id IN (SELECT value FROM json_each(?1)) AND gm_msgid < 0)",
            [serde_json::to_string(ids)?],
            |r| r.get(0),
        )?)
    }

    /// Returns the oldest waiting server change when it is due at `now` (Unix milliseconds), and marks it as
    /// taken: its due time becomes 0, so no undo takes it back, also when the clock changes. The queue keeps its
    /// order, so a change that is not due yet also holds back the changes after it. A held send is the exception: it
    /// changes nothing on IMAP, so it waits apart and holds back nothing.
    pub fn first_pending(&self, now: i64) -> Result<Option<PendingChange>> {
        self.take_pending(None, now)
    }

    /// Takes the waiting change `id` as `first_pending` takes the oldest one, when it is due at `now`. `None` takes
    /// the oldest change. An offline held send uses it, because offline no flush runs the queue.
    pub fn take_pending(&self, id: Option<i64>, now: i64) -> Result<Option<PendingChange>> {
        let tx = self.write_tx()?;
        let row = self
            .conn
            .query_row(
                "SELECT id, uids_json, action, address, msgids_json, due_at FROM pending
                 WHERE (?1 IS NULL OR id = ?1) AND NOT (action = 'send' AND due_at > ?2)
                 ORDER BY id LIMIT 1",
                params![id, now],
                |r| {
                    Ok((
                        r.get(0)?,
                        r.get::<_, String>(1)?,
                        r.get(2)?,
                        r.get(3)?,
                        r.get::<_, String>(4)?,
                        r.get::<_, i64>(5)?,
                    ))
                },
            )
            .optional()?;
        let Some((id, uids, action, address, msgids, due_at)) = row else {
            return Ok(None);
        };
        if due_at > now {
            return Ok(None);
        }
        self.conn
            .execute("UPDATE pending SET due_at = 0 WHERE id = ?1", [id])?;
        commit(tx)?;
        let msgids: Vec<i64> = serde_json::from_str(&msgids)?;
        Ok(Some(PendingChange {
            id,
            uids: serde_json::from_str(&uids)?,
            msgids: msgids.into_iter().map(|m| m as u64).collect(),
            action,
            address,
        }))
    }

    /// Returns the due time of the next server change that can go, in Unix milliseconds: the oldest change, or a held
    /// send that is due sooner. See `first_pending`.
    pub fn next_due(&self) -> Result<Option<i64>> {
        Ok(self.conn.query_row(
            "SELECT MIN(due_at) FROM (
                 SELECT due_at FROM (SELECT due_at FROM pending WHERE action <> 'send' ORDER BY id LIMIT 1)
                 UNION ALL SELECT due_at FROM pending WHERE action = 'send')",
            [],
            |r| r.get(0),
        )?)
    }

    /// Parks the held send `id` after a failed try: it waits for the next sync, which calls `unpark_sends`, and holds
    /// back no other change.
    pub fn park_send(&self, id: i64) -> Result<()> {
        self.conn.execute(
            "UPDATE pending SET due_at = ?2 WHERE id = ?1",
            params![id, PARKED],
        )?;
        Ok(())
    }

    /// Makes the parked sends due at `now` (Unix milliseconds), so the flush of a sync tries them again.
    pub fn unpark_sends(&self, now: i64) -> Result<()> {
        self.conn.execute(
            "UPDATE pending SET due_at = ?1 WHERE action = 'send' AND due_at = ?2",
            params![now, PARKED],
        )?;
        Ok(())
    }

    /// Returns true when a send waits in the queue: held for its Undo Send Timer, or parked after a failed try.
    pub fn has_sends(&self) -> Result<bool> {
        Ok(self.conn.query_row(
            "SELECT EXISTS (SELECT 1 FROM pending WHERE action = 'send')",
            [],
            |r| r.get(0),
        )?)
    }

    /// Makes every waiting server change due now. After that, no undo can take a change back.
    pub fn make_all_due(&self) -> Result<()> {
        self.conn.execute("UPDATE pending SET due_at = 0", [])?;
        Ok(())
    }

    /// Reads the values that an action changes: `fields` of the messages `ids`, thread priorities and senders.
    /// Unknown messages are left out.
    pub fn capture(
        &self,
        ids: &[MessageId],
        fields: &[Field],
        threads: &[i64],
        senders: &[&str],
    ) -> Result<Snapshot> {
        let mut snapshot = Snapshot::default();
        for &id in ids {
            let row: Option<(String, u32, Option<i64>, Option<i64>)> = self
                .conn
                .query_row(
                    "SELECT mailbox, uid, snoozed_until, trashed_at FROM messages WHERE id = ?1",
                    [id],
                    |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?, r.get(3)?)),
                )
                .optional()?;
            let Some((mailbox, uid, snoozed_until, trashed_at)) = row else {
                continue;
            };
            for &field in fields {
                let before = match field {
                    Field::Label(label) => Before::Tag(self.has_tag("labels", "label", id, label)?),
                    Field::Flag(flag) => Before::Tag(self.has_tag("flags", "flag", id, flag)?),
                    Field::Location => Before::Location(mailbox.clone(), uid),
                    Field::Snooze => Before::Time(snoozed_until),
                    Field::Trashed => Before::Time(trashed_at),
                };
                snapshot.messages.push((id, field, before));
            }
        }
        for &thread in threads {
            let priority = self
                .conn
                .query_row(
                    "SELECT priority FROM threads WHERE thread_id = ?1",
                    [thread],
                    |r| r.get(0),
                )
                .optional()?;
            snapshot.threads.push((thread, priority));
        }
        for &address in senders {
            let known: bool = self.conn.query_row(
                "SELECT EXISTS (SELECT 1 FROM senders WHERE address = lower(?1))",
                [address],
                |r| r.get(0),
            )?;
            let row = if known {
                Some(self.sender(address)?)
            } else {
                None
            };
            snapshot.senders.push((address.to_lowercase(), row));
        }
        Ok(snapshot)
    }

    /// Reads whether the messages `ids` have the user label `label`. Unknown messages are left out.
    pub fn capture_label(&self, ids: &[MessageId], label: &str) -> Result<Snapshot> {
        let mut snapshot = Snapshot::default();
        for &id in ids {
            if self.raw_exists(id)? {
                let on = self.has_tag("labels", "label", id, label)?;
                snapshot.labels.push((id, label.to_owned(), on));
            }
        }
        Ok(snapshot)
    }

    fn has_tag(&self, table: &str, column: &str, id: MessageId, value: &str) -> Result<bool> {
        Ok(self.conn.query_row(
            &format!("SELECT EXISTS (SELECT 1 FROM {table} WHERE msg_id = ?1 AND {column} = ?2)"),
            params![id, value],
            |r| r.get(0),
        )?)
    }

    /// Puts the values of `snapshot` back and deletes its queued server changes, in one transaction.
    ///
    /// Gives `Error::Gone` and changes nothing when a change of the snapshot is due at `now` (Unix milliseconds),
    /// taken by a flush, or no longer in the queue, because the server can have it already. A message that is no
    /// longer in the store stays out.
    pub fn undo(&self, snapshot: &Snapshot, now: i64) -> Result<()> {
        let tx = self.write_tx()?;
        for &id in &snapshot.pending {
            let waiting: bool = self.conn.query_row(
                "SELECT EXISTS (SELECT 1 FROM pending WHERE id = ?1 AND due_at > ?2 AND due_at > 0)",
                params![id, now],
                |r| r.get(0),
            )?;
            if !waiting {
                return Err(Error::Gone("This change already went to Gmail.".into()));
            }
            self.delete_pending(id)?;
        }
        for (id, field, before) in &snapshot.messages {
            if self.raw_exists(*id)? {
                self.put_back(*id, *field, before)?;
            }
        }
        for (id, label, on) in &snapshot.labels {
            if self.raw_exists(*id)? {
                self.set_label(*id, label, *on)?;
            }
        }
        for &(thread, priority) in &snapshot.threads {
            match priority {
                Some(priority) => self.set_thread_priority(thread, priority)?,
                None => {
                    self.conn
                        .execute("DELETE FROM threads WHERE thread_id = ?1", [thread])?;
                }
            }
        }
        for (address, row) in &snapshot.senders {
            match row {
                Some(row) => self.set_sender(address, row)?,
                None => {
                    self.conn
                        .execute("DELETE FROM senders WHERE address = ?1", [address])?;
                }
            }
        }
        commit(tx)
    }

    /// Reads the values that `snapshot` names as they are now, as a snapshot of the same messages, fields and labels.
    pub fn current(&self, snapshot: &Snapshot) -> Result<Snapshot> {
        let mut now = Snapshot::default();
        for (id, field, _) in &snapshot.messages {
            now.extend(self.capture(&[*id], &[*field], &[], &[])?);
        }
        for (id, label, _) in &snapshot.labels {
            now.extend(self.capture_label(&[*id], label)?);
        }
        Ok(now)
    }

    /// Puts the values of `snapshot` back after some of its server changes went to Gmail, in one transaction.
    ///
    /// Deletes the changes of the snapshot that are still in the queue and not taken by a flush, and gives their
    /// count. A message whose folder or Trash time comes back gets UID 0, as a move does, until the reply of its
    /// inverse change gives the new UID.
    pub fn undo_late(&self, snapshot: &Snapshot) -> Result<usize> {
        let tx = self.write_tx()?;
        let mut deleted = 0;
        for &id in &snapshot.pending {
            deleted += self
                .conn
                .execute("DELETE FROM pending WHERE id = ?1 AND due_at <> 0", [id])?;
        }
        for (id, field, before) in &snapshot.messages {
            if self.raw_exists(*id)? {
                let moved = matches!(field, Field::Location | Field::Trashed)
                    && self.capture(&[*id], &[*field], &[], &[])?.messages[0].2 != *before;
                self.put_back(*id, *field, before)?;
                if moved {
                    self.conn
                        .execute("UPDATE messages SET uid = 0 WHERE id = ?1", [id])?;
                }
            }
        }
        for (id, label, on) in &snapshot.labels {
            if self.raw_exists(*id)? {
                self.set_label(*id, label, *on)?;
            }
        }
        for &(thread, priority) in &snapshot.threads {
            match priority {
                Some(priority) => self.set_thread_priority(thread, priority)?,
                None => {
                    self.conn
                        .execute("DELETE FROM threads WHERE thread_id = ?1", [thread])?;
                }
            }
        }
        for (address, row) in &snapshot.senders {
            match row {
                Some(row) => self.set_sender(address, row)?,
                None => {
                    self.conn
                        .execute("DELETE FROM senders WHERE address = ?1", [address])?;
                }
            }
        }
        commit(tx)?;
        Ok(deleted)
    }

    /// The UIDs and Gmail ids that a waiting server change names, sends left out. A sync keeps the local labels and
    /// flags of these messages: the change is not on the server yet.
    pub fn waiting_ids(&self) -> Result<(HashSet<u32>, HashSet<u64>)> {
        let uids = self
            .conn
            .prepare(
                "SELECT j.value FROM pending p, json_each(p.uids_json) j WHERE p.action <> 'send'",
            )?
            .query_map([], |r| r.get(0))?
            .collect::<rusqlite::Result<HashSet<u32>>>()?;
        let msgids = self
            .conn
            .prepare(
                "SELECT j.value FROM pending p, json_each(p.msgids_json) j WHERE p.action <> 'send'",
            )?
            .query_map([], |r| r.get::<_, i64>(0))?
            .map(|m| m.map(|m| m as u64))
            .collect::<rusqlite::Result<HashSet<u64>>>()?;
        Ok((uids, msgids))
    }

    fn raw_exists(&self, id: MessageId) -> Result<bool> {
        Ok(self.conn.query_row(
            "SELECT EXISTS (SELECT 1 FROM messages WHERE id = ?1)",
            [id],
            |r| r.get(0),
        )?)
    }

    fn put_back(&self, id: MessageId, field: Field, before: &Before) -> Result<()> {
        match (field, before) {
            (Field::Label(label), Before::Tag(on)) => self.set_label(id, label, *on),
            (Field::Flag(flag), Before::Tag(on)) => self.set_flag(id, flag, *on),
            (Field::Location, Before::Location(mailbox, uid)) => {
                self.conn.execute(
                    "UPDATE messages SET mailbox = ?2, uid = ?3 WHERE id = ?1",
                    params![id, mailbox, uid],
                )?;
                Ok(())
            }
            (Field::Snooze, Before::Time(time)) => {
                self.conn.execute(
                    "UPDATE messages SET snoozed_until = ?2 WHERE id = ?1",
                    params![id, time],
                )?;
                Ok(())
            }
            (Field::Trashed, Before::Time(time)) => {
                self.conn.execute(
                    "UPDATE messages SET trashed_at = ?2 WHERE id = ?1",
                    params![id, time],
                )?;
                Ok(())
            }
            _ => Err(Error::Invalid("the undo data does not match".into())),
        }
    }

    /// Counts one more failed try of a waiting change and returns the number of tries.
    pub fn count_attempt(&self, id: i64) -> Result<u32> {
        Ok(self.conn.query_row(
            "UPDATE pending SET attempts = attempts + 1 WHERE id = ?1 RETURNING attempts",
            [id],
            |r| r.get(0),
        )?)
    }

    /// Makes the UIDs of these All Mail messages unknown. The next sync then finds the messages by Gmail id
    /// and writes their server labels and flags.
    pub fn forget_uids(&self, uids: &[u32]) -> Result<()> {
        self.conn.execute(
            "UPDATE messages SET uid = 0
             WHERE mailbox = 'all' AND uid IN (SELECT value FROM json_each(?1))",
            [serde_json::to_string(uids)?],
        )?;
        Ok(())
    }

    /// Deletes a server change from the queue.
    pub fn delete_pending(&self, id: i64) -> Result<()> {
        self.conn
            .execute("DELETE FROM pending WHERE id = ?1", [id])?;
        Ok(())
    }

    /// Stores the full RFC 822 bytes of a message with the facts computed from its body.
    pub fn set_body(
        &self,
        id: MessageId,
        raw: &[u8],
        snippet: &str,
        category: Category,
        has_attachments: bool,
    ) -> Result<()> {
        self.conn.execute(
            "UPDATE messages SET raw = ?2, snippet = ?3, category = ?4, has_attachments = ?5
             WHERE id = ?1",
            params![id, raw, snippet, category.as_str(), has_attachments],
        )?;
        Ok(())
    }

    /// Gives what the categorizer can read again of each stored message: its stored category (before the sender
    /// override), sender, subject, and whether the store has its raw bytes (the newest few hundred). `raw` gives
    /// them one at a time, so the memory stays small.
    pub fn category_inputs(&self) -> Result<Vec<CategoryInput>> {
        let mut statement = self.conn.prepare(
            "SELECT id, category, from_address, from_name, subject, raw IS NOT NULL FROM messages",
        )?;
        let rows = statement.query_map([], |r| {
            Ok((
                CategoryInput {
                    id: r.get(0)?,
                    category: Category::Personal,
                    from_address: r.get(2)?,
                    from_name: r.get(3)?,
                    subject: r.get(4)?,
                    has_raw: r.get(5)?,
                },
                r.get::<_, String>(1)?,
            ))
        })?;
        let mut out = Vec::new();
        for row in rows {
            let (mut input, category) = row?;
            input.category = category.parse()?;
            out.push(input);
        }
        Ok(out)
    }

    /// Sets the stored snippet of a message.
    pub fn set_snippet(&self, id: MessageId, snippet: &str) -> Result<()> {
        self.conn.execute(
            "UPDATE messages SET snippet = ?2 WHERE id = ?1",
            params![id, snippet],
        )?;
        Ok(())
    }

    /// Sets the stored category of a message (before the sender override).
    pub fn set_category(&self, id: MessageId, category: Category) -> Result<()> {
        self.conn.execute(
            "UPDATE messages SET category = ?2 WHERE id = ?1",
            params![id, category.as_str()],
        )?;
        Ok(())
    }

    /// Deletes all messages and the sync state.
    ///
    /// Keeps senders, thread priorities and settings. These are choices of the user.
    pub fn reset(&self) -> Result<()> {
        // Outbox rows (negative Gmail ids) stay: their sends still wait in the queue.
        self.conn
            .execute_batch("DELETE FROM messages WHERE gm_msgid > 0; DELETE FROM sync_state;")?;
        Ok(())
    }

    /// Returns the All Mail UID of each given message. Unknown ids, messages in Spam and messages whose UID
    /// is not known yet are left out.
    pub fn ids_to_uids(&self, ids: &[MessageId]) -> Result<Vec<(MessageId, u32)>> {
        let mut stmt = self
            .conn
            .prepare("SELECT uid FROM messages WHERE id = ?1 AND mailbox = 'all' AND uid > 0")?;
        let mut out = Vec::with_capacity(ids.len());
        for &id in ids {
            if let Some(uid) = stmt.query_row([id], |r| r.get(0)).optional()? {
                out.push((id, uid));
            }
        }
        Ok(out)
    }

    /// Snoozes a message until `until` (Unix seconds), or clears the snooze.
    ///
    /// A new snooze removes the local `\Seen` flag. The message is unread when it returns.
    pub fn set_snooze(&self, id: MessageId, until: Option<i64>) -> Result<()> {
        let tx = self.write_tx()?;
        self.conn.execute(
            "UPDATE messages SET snoozed_until = ?2 WHERE id = ?1",
            params![id, until],
        )?;
        if until.is_some() {
            self.conn.execute(
                "DELETE FROM flags WHERE msg_id = ?1 AND flag = '\\Seen'",
                [id],
            )?;
        }
        commit(tx)
    }

    /// Ends the snoozes that are due and returns their messages.
    ///
    /// A snooze is due when it ends after the last check and not after `now`. The message loses the
    /// local `\Seen` flag again, because a sync can restore it during the snooze. The snooze time
    /// stays, so the message sorts by it.
    pub fn wake_snoozes(&self, now: i64) -> Result<Vec<MessageId>> {
        // Most calls find nothing. They only read, so `list` does not wait for the write lock.
        if self.due_snoozes(now)?.is_empty() {
            return Ok(vec![]);
        }
        let tx = self.write_tx()?;
        // Read again under the lock. Another connection can have woken them in between.
        let ids = self.due_snoozes(now)?;
        for &id in &ids {
            self.set_flag(id, "\\Seen", false)?;
        }
        self.set_setting("snooze_checked_at", &now.to_string())?;
        commit(tx)?;
        Ok(ids)
    }

    /// Returns the messages whose snooze ended after the last check and not after `now`.
    ///
    /// A new snooze always ends after `now`, so it is never before the last check.
    pub fn due_snoozes(&self, now: i64) -> Result<Vec<MessageId>> {
        let checked = self
            .setting("snooze_checked_at")?
            .and_then(|v| v.parse().ok())
            .unwrap_or(i64::MIN);
        Ok(self
            .conn
            .prepare("SELECT id FROM messages WHERE snoozed_until > ?1 AND snoozed_until <= ?2")?
            .query_map([checked, now], |r| r.get(0))?
            .collect::<rusqlite::Result<_>>()?)
    }

    /// Returns true when one of the messages has the `\Trash` label.
    pub fn any_trashed(&self, ids: &[MessageId]) -> Result<bool> {
        let trash = has_label("\\Trash");
        Ok(self.conn.query_row(
            &format!(
                "SELECT EXISTS (SELECT 1 FROM messages m
                 WHERE m.id IN (SELECT value FROM json_each(?1)) AND {trash})"
            ),
            [serde_json::to_string(ids)?],
            |r| r.get(0),
        )?)
    }

    /// Returns true when one of the messages is in Spam.
    pub fn any_spam(&self, ids: &[MessageId]) -> Result<bool> {
        Ok(self.conn.query_row(
            "SELECT EXISTS (SELECT 1 FROM messages
             WHERE id IN (SELECT value FROM json_each(?1)) AND mailbox = 'spam')",
            [serde_json::to_string(ids)?],
            |r| r.get(0),
        )?)
    }

    /// Returns all messages of the threads of `ids` in the same folder, except the messages in Trash and the outbox
    /// rows, which are not on the server yet.
    pub fn thread_members(&self, ids: &[MessageId]) -> Result<Vec<MessageId>> {
        let trash = has_label("\\Trash");
        Ok(self
            .conn
            .prepare(&format!(
                "SELECT m.id FROM messages m WHERE NOT {trash} AND NOT {} AND m.gm_msgid > 0
                 AND EXISTS (SELECT 1 FROM messages g
                 WHERE g.id IN (SELECT value FROM json_each(?1))
                 AND g.gm_thrid = m.gm_thrid AND g.mailbox = m.mailbox)",
                is_draft("m")
            ))?
            .query_map([serde_json::to_string(ids)?], |r| r.get(0))?
            .collect::<rusqlite::Result<_>>()?)
    }

    /// Returns the thread ids of the messages, without repeats.
    pub fn thread_ids(&self, ids: &[MessageId]) -> Result<Vec<i64>> {
        Ok(self
            .conn
            .prepare(
                "SELECT DISTINCT gm_thrid FROM messages WHERE id IN (SELECT value FROM json_each(?1))",
            )?
            .query_map([serde_json::to_string(ids)?], |r| r.get(0))?
            .collect::<rusqlite::Result<_>>()?)
    }

    /// Marks or unmarks a whole thread as priority.
    pub fn set_thread_priority(&self, thread_id: i64, priority: bool) -> Result<()> {
        self.conn.execute(
            "INSERT INTO threads (thread_id, priority) VALUES (?1, ?2)
             ON CONFLICT (thread_id) DO UPDATE SET priority = excluded.priority",
            params![thread_id, priority],
        )?;
        Ok(())
    }

    /// Returns what the user decided about `addr`. Unknown addresses give the default row.
    pub fn sender(&self, addr: &str) -> Result<SenderRow> {
        let row = self
            .conn
            .query_row(
                "SELECT category_override, vip, accepted, blocked, mailed_by_user
                 FROM senders WHERE address = lower(?1)",
                [addr],
                |r| {
                    Ok((
                        r.get::<_, Option<String>>(0)?,
                        r.get(1)?,
                        r.get(2)?,
                        r.get(3)?,
                        r.get(4)?,
                    ))
                },
            )
            .optional()?;
        let Some((category, vip, accepted, blocked, mailed_by_user)) = row else {
            return Ok(SenderRow::default());
        };
        Ok(SenderRow {
            category_override: category.map(|c| c.parse()).transpose()?,
            vip,
            accepted,
            blocked,
            mailed_by_user,
        })
    }

    /// Gives what the contact card of `addr` shows: its category, VIP state, and whether Gatekeeper holds it
    /// as a new sender.
    ///
    /// The category is the override when set, else the stored category of the newest message from `addr`, else
    /// `Personal`. A new sender passes the rule of the New Senders view while Gatekeeper is on.
    pub fn sender_card(&self, addr: &str) -> Result<SenderCard> {
        let row = self.sender(addr)?;
        let newest: Option<String> = self
            .conn
            .query_row(
                "SELECT category FROM messages WHERE from_address = lower(?1) AND category <> 'reaction' ORDER BY date DESC LIMIT 1",
                [addr],
                |r| r.get(0),
            )
            .optional()?;
        let category = match (row.category_override, newest) {
            (Some(category), _) => category,
            (None, Some(stored)) => stored.parse()?,
            (None, None) => Category::Personal,
        };
        let new_sender = match self.gatekeeper_since()? {
            Some(since) => self.conn.query_row(
                &format!(
                    "SELECT EXISTS (SELECT 1 FROM messages m LEFT JOIN senders s ON s.address = m.from_address
                     WHERE m.from_address = lower(?1) AND m.mailbox = 'all' AND {})",
                    new_sender(since)
                ),
                [addr],
                |r| r.get(0),
            )?,
            None => false,
        };
        Ok(SenderCard {
            category,
            vip: row.vip,
            new_sender,
        })
    }

    /// Saves what the user decided about `addr`.
    pub fn set_sender(&self, addr: &str, row: &SenderRow) -> Result<()> {
        self.conn.execute(
            // `blocked_at` is the time of the block: set when the sender becomes blocked, cleared by an unblock.
            "INSERT INTO senders (address, category_override, vip, accepted, blocked, mailed_by_user, blocked_at)
             VALUES (lower(?1), ?2, ?3, ?4, ?5, ?6, CASE WHEN ?5 THEN CAST(strftime('%s', 'now') AS INTEGER) END)
             ON CONFLICT (address) DO UPDATE SET category_override = excluded.category_override,
                 vip = excluded.vip, accepted = excluded.accepted, blocked = excluded.blocked,
                 mailed_by_user = excluded.mailed_by_user,
                 blocked_at = CASE WHEN NOT excluded.blocked THEN NULL
                                   WHEN senders.blocked THEN senders.blocked_at
                                   ELSE excluded.blocked_at END",
            params![
                addr,
                row.category_override.map(Category::as_str),
                row.vip,
                row.accepted,
                row.blocked,
                row.mailed_by_user,
            ],
        )?;
        Ok(())
    }

    /// Lists the blocked senders, newest block first: the address, the name (a contact's name, else the newest name on
    /// the sender's mail, else the address) and the block time in Unix seconds. A block from before this field has no
    /// time and sorts last.
    pub fn blocked_senders(&self) -> Result<Vec<BlockedSender>> {
        let rows = self
            .conn
            .prepare(
                "SELECT address, blocked_at FROM senders WHERE blocked
                 ORDER BY blocked_at IS NULL, blocked_at DESC, address",
            )?
            .query_map([], |r| Ok((r.get::<_, String>(0)?, r.get(1)?)))?
            .collect::<rusqlite::Result<Vec<(String, Option<i64>)>>>()?;
        rows.into_iter()
            .map(|(address, blocked_at)| {
                Ok(BlockedSender {
                    name: self.display_name(&address)?,
                    address,
                    blocked_at,
                })
            })
            .collect()
    }

    /// Returns the value of a setting, or `None` when not set.
    pub fn setting(&self, key: &str) -> Result<Option<String>> {
        Ok(self
            .conn
            .query_row("SELECT value FROM settings WHERE key = ?1", [key], |r| {
                r.get(0)
            })
            .optional()?)
    }

    /// Sets a setting.
    pub fn set_setting(&self, key: &str, value: &str) -> Result<()> {
        self.conn.execute(
            "INSERT INTO settings (key, value) VALUES (?1, ?2)
             ON CONFLICT (key) DO UPDATE SET value = excluded.value",
            params![key, value],
        )?;
        Ok(())
    }

    /// Writes contacts of one source of the People API. `prefix` is the start of the resource names of the
    /// source. A full sync (`full`) first deletes all contacts of the source. A contact replaces the rows of its
    /// resource. A deleted contact only deletes them.
    pub fn apply_contacts(&self, prefix: &str, full: bool, contacts: &[Contact]) -> Result<()> {
        let tx = self.write_tx()?;
        if full {
            self.conn.execute(
                "DELETE FROM contacts WHERE substr(resource, 1, length(?1)) = ?1",
                [prefix],
            )?;
        }
        for contact in contacts {
            self.conn.execute(
                "DELETE FROM contacts WHERE resource = ?1",
                [&contact.resource],
            )?;
            if contact.deleted {
                continue;
            }
            for email in &contact.emails {
                self.conn.execute(
                    "INSERT OR IGNORE INTO contacts (resource, email, name, photo_url) VALUES (?1, ?2, ?3, ?4)",
                    params![
                        contact.resource,
                        email.trim().to_lowercase(),
                        contact.name,
                        contact.photo_url
                    ],
                )?;
            }
        }
        commit(tx)
    }

    /// Marks a message as passed DMARC for its sender domain, as Gmail found.
    pub fn set_dmarc_pass(&self, gm_msgid: u64) -> Result<()> {
        self.conn.execute(
            "UPDATE messages SET dmarc_pass = 1 WHERE gm_msgid = ?1",
            [gm_msgid as i64],
        )?;
        Ok(())
    }

    /// Tells if the newest message from `email` (lower case) passed DMARC.
    pub fn sender_dmarc_pass(&self, email: &str) -> Result<bool> {
        Ok(self
            .conn
            .query_row(
                "SELECT dmarc_pass FROM messages WHERE from_address = ?1 ORDER BY date DESC LIMIT 1",
                [email],
                |r| r.get(0),
            )
            .optional()?
            .unwrap_or(false))
    }

    /// Returns true when the newest mail of `email` loads no remote images (see `images_blocked`), or when there is
    /// no mail of `email`.
    pub fn sender_images_blocked(&self, email: &str, now: i64) -> Result<bool> {
        let newest: Option<(i64, String)> = self
            .conn
            .query_row(
                "SELECT gm_thrid, mailbox FROM messages WHERE from_address = ?1 ORDER BY date DESC LIMIT 1",
                [email],
                |r| Ok((r.get(0)?, r.get(1)?)),
            )
            .optional()?;
        let Some((thread, mailbox)) = newest else {
            return Ok(true);
        };
        let mailbox = match mailbox.as_str() {
            "spam" => Mailbox::Spam,
            _ => Mailbox::All,
        };
        self.images_blocked(thread, mailbox, now)
    }

    /// Deletes all contacts.
    pub fn clear_contacts(&self) -> Result<()> {
        self.conn.execute("DELETE FROM contacts", [])?;
        Ok(())
    }

    /// Gives the photo URL of a contact with the address `email` (lower case), if one has a photo.
    pub fn contact_photo(&self, email: &str) -> Result<Option<String>> {
        Ok(self
            .conn
            .query_row(
                "SELECT photo_url FROM contacts WHERE email = ?1 AND photo_url IS NOT NULL
                 ORDER BY resource LIMIT 1",
                [email],
                |r| r.get(0),
            )
            .optional()?)
    }

    /// Gives the contacts and the senders of mail whose name or address contains `query`, without case. `own`
    /// (lower case) is left out. A contact and a sender of one address make one match. A blocked sender is left
    /// out. Mail in Spam, and mail of a new sender that Gatekeeper holds back, makes no match.
    pub fn contact_matches(&self, query: &str, own: &str) -> Result<Vec<ContactMatch>> {
        let held = match self.gatekeeper_since()? {
            Some(since) => format!("AND NOT {}", new_sender(since)),
            None => String::new(),
        };
        let pattern = format!(
            "%{}%",
            query
                .replace('\\', "\\\\")
                .replace('%', "\\%")
                .replace('_', "\\_")
        );
        let mut statement = self.conn.prepare(&format!(
            "WITH mail AS (
                 SELECT m.from_address AS email, m.from_name AS name, MAX(m.date) AS last
                 FROM messages m LEFT JOIN senders s ON s.address = m.from_address
                 WHERE m.from_address <> '' AND {IN_ALL} {held}
                 GROUP BY m.from_address
             ),
             people AS (
                 SELECT email, MAX(name) AS name FROM contacts GROUP BY email
             ),
             found AS (
                 SELECT p.email, p.name, m.name AS mail_name, m.last
                 FROM people p LEFT JOIN mail m ON m.email = p.email
                 UNION ALL
                 SELECT m.email, '', m.name, m.last
                 FROM mail m WHERE m.email NOT IN (SELECT email FROM people)
             )
             SELECT email, CASE WHEN name <> '' THEN name ELSE COALESCE(mail_name, '') END, last FROM found
             WHERE email <> ?2
               AND email NOT IN (SELECT address FROM senders WHERE blocked)
               AND (email LIKE ?1 ESCAPE '\\' OR name LIKE ?1 ESCAPE '\\' OR mail_name LIKE ?1 ESCAPE '\\')",
        ))?;
        let rows = statement.query_map(params![pattern, own], |r| {
            Ok(ContactMatch {
                email: r.get(0)?,
                name: r.get(1)?,
                last_mail: r.get(2)?,
            })
        })?;
        Ok(rows.collect::<rusqlite::Result<_>>()?)
    }

    /// Returns the sync state. A new store gives all zeros.
    pub fn sync_state(&self) -> Result<SyncState> {
        let row = self
            .conn
            .query_row(
                "SELECT uidvalidity, last_uid, modseq FROM sync_state WHERE id = 1",
                [],
                |r| {
                    Ok(SyncState {
                        uidvalidity: r.get(0)?,
                        last_uid: r.get(1)?,
                        modseq: r.get::<_, i64>(2)? as u64,
                    })
                },
            )
            .optional()?;
        Ok(row.unwrap_or_default())
    }

    /// Saves the sync state.
    pub fn set_sync_state(&self, state: &SyncState) -> Result<()> {
        self.conn.execute(
            "INSERT INTO sync_state (id, uidvalidity, last_uid, modseq) VALUES (1, ?1, ?2, ?3)
             ON CONFLICT (id) DO UPDATE SET uidvalidity = excluded.uidvalidity,
                 last_uid = excluded.last_uid, modseq = excluded.modseq",
            params![state.uidvalidity, state.last_uid, state.modseq as i64],
        )?;
        Ok(())
    }

    /// Returns the messages of a thread in `mailbox`, oldest first. A reply that Gmail put in Spam does not
    /// show in the thread of the inbox, and the other way around.
    pub fn thread(&self, thread_id: i64, mailbox: Mailbox) -> Result<Vec<MessageRow>> {
        self.thread_where(thread_id, mailbox, "TRUE")
    }

    /// Returns the messages of a thread that the reader shows, as Gmail does: with `trashed`, only the ones in Trash,
    /// else only the ones out of it, so a deleted old message leaves the thread of the inbox.
    pub fn reader_thread(
        &self,
        thread_id: i64,
        mailbox: Mailbox,
        trashed: bool,
    ) -> Result<Vec<MessageRow>> {
        let trash = has_label("\\Trash");
        let extra = if trashed {
            trash
        } else {
            format!("NOT {trash}")
        };
        self.thread_where(thread_id, mailbox, &extra)
    }

    fn thread_where(
        &self,
        thread_id: i64,
        mailbox: Mailbox,
        extra: &str,
    ) -> Result<Vec<MessageRow>> {
        let sql = format!(
            "SELECT m.id, m.gm_msgid, m.from_name, m.from_address, m.to_json, m.cc_json, m.date,
                    m.subject, NOT {SEEN}, m.has_attachments, m.snippet, m.message_id_header
             FROM messages m WHERE m.gm_thrid = ?1 AND m.mailbox = ?2 AND NOT {} AND {extra}
             ORDER BY m.date, m.id",
            is_draft("m")
        );
        let mut stmt = self.conn.prepare(&sql)?;
        let rows = stmt.query_map(params![thread_id, mailbox.as_str()], |r| {
            Ok((
                MessageRow {
                    id: r.get(0)?,
                    gm_msgid: r.get::<_, i64>(1)? as u64,
                    from_name: r.get(2)?,
                    from_address: r.get(3)?,
                    to: vec![],
                    cc: vec![],
                    date: r.get(6)?,
                    subject: r.get(7)?,
                    unread: r.get(8)?,
                    has_attachments: r.get(9)?,
                    snippet: r.get(10)?,
                    message_id: r.get(11)?,
                },
                r.get::<_, String>(4)?,
                r.get::<_, String>(5)?,
            ))
        })?;
        let mut out = Vec::new();
        for row in rows {
            let (mut message, to, cc) = row?;
            message.to = from_json(&to)?;
            message.cc = from_json(&cc)?;
            out.push(message);
        }
        Ok(out)
    }

    /// Gives the Gmail drafts of a thread of All Mail, oldest first, as Spark shows them under the messages.
    ///
    /// A draft belongs to the thread when Gmail put it there (its thread id), or when its `In-Reply-To` or `References`
    /// names a message of the thread, so a reply draft shows before Gmail threads it. Drafts in Trash are left out.
    pub fn thread_drafts(&self, thread_id: i64) -> Result<Vec<ThreadDraft>> {
        let trash = has_label("\\Trash");
        let sql = format!(
            "SELECT m.id, m.gm_msgid, m.to_json, m.cc_json, m.date, m.snippet FROM messages m
             WHERE {IN_ALL} AND {} AND NOT {trash}
               AND (m.gm_thrid = ?1 OR EXISTS (SELECT 1 FROM json_each(m.refs_json) r
                    JOIN messages t ON t.message_id_header = r.value
                    WHERE t.gm_thrid = ?1 AND t.mailbox = 'all'))
             ORDER BY m.date, m.id",
            is_draft("m")
        );
        let rows = self
            .conn
            .prepare(&sql)?
            .query_map([thread_id], |r| {
                Ok((
                    r.get::<_, MessageId>(0)?,
                    r.get::<_, i64>(1)?,
                    r.get::<_, String>(2)?,
                    r.get::<_, String>(3)?,
                    r.get::<_, i64>(4)?,
                    r.get::<_, String>(5)?,
                ))
            })?
            .collect::<rusqlite::Result<Vec<_>>>()?;
        let mut drafts = Vec::with_capacity(rows.len());
        for (id, gm_msgid, to, cc, date, snippet) in rows {
            let to = from_json(&to)?
                .into_iter()
                .chain(from_json(&cc)?)
                .map(|address| self.display_name(&address))
                .collect::<Result<_>>()?;
            drafts.push(ThreadDraft {
                id,
                gm_msgid: gm_msgid as u64,
                to,
                date,
                snippet,
            });
        }
        Ok(drafts)
    }

    /// Turns Gatekeeper on or off. This is the only source of the Gatekeeper state.
    ///
    /// Turning it on saves `now` as `gatekeeper_since`. Senders with mail dated before
    /// that time count as known. Turning it on again while on keeps the old time.
    pub fn set_gatekeeper(&self, enabled: bool, now: i64) -> Result<()> {
        let tx = self.write_tx()?;
        if enabled && self.gatekeeper_since()?.is_none() {
            self.set_setting("gatekeeper_since", &now.to_string())?;
        }
        self.set_setting("gatekeeper", if enabled { "1" } else { "0" })?;
        commit(tx)
    }

    /// Returns the time Gatekeeper was turned on, or `None` while it is off.
    fn gatekeeper_since(&self) -> Result<Option<i64>> {
        if self.setting("gatekeeper")?.as_deref() != Some("1") {
            return Ok(None);
        }
        let since = self.setting("gatekeeper_since")?;
        Ok(since.and_then(|v| v.parse().ok()))
    }

    /// Counts the threads that Gatekeeper holds back. Gives 0 while Gatekeeper is off.
    pub fn new_sender_count(&self, now: i64) -> Result<u32> {
        Ok(self.list(&View::NewSenders, now)?.len() as u32)
    }

    /// Lists one row per thread for a view.
    ///
    /// The row is the newest message of the thread that matches the view. The Smart view
    /// sorts by section, then by date. Other views sort by date. A snoozed message that
    /// returns sorts by the end of its snooze, so it appears on top. The Smart view leaves out the mail of blocked
    /// senders. While Gatekeeper is on, the Smart view hides new senders and the New Senders
    /// view lists them. A new sender has no mail dated before `gatekeeper_since`. Spam shows only in the
    /// Spam view.
    ///
    /// When the newest message of a thread is one the user sent (Gmail's copy or an outbox row), after the matching
    /// message, the row shows its snippet and date and has `from_me`, so a reply shows in the list at once.
    /// The id, the sender and the state stay those of the matching message, so actions and the avatar do not
    /// change. A row whose own message is the newest and has `\Sent` (mail to yourself) has `from_me` too, except in
    /// the Sent view, where every row is the user's.
    pub fn list(&self, view: &View, now: i64) -> Result<Vec<Summary>> {
        let mut rows = self.list_where(view, now, "1")?;
        let ids: Vec<MessageId> = rows
            .iter()
            .filter(|row| row.draft_id.is_none())
            .map(|row| row.id)
            .collect();
        let newest = self.newest_of_threads(&ids)?;
        // The people of each thread name its row (Spark order 2). Sent names its recipients in the app instead.
        let mut senders = match view {
            View::Sent => HashMap::new(),
            _ => self.thread_senders(&ids)?,
        };
        for row in &mut rows {
            if let Some(names) = senders.remove(&row.id) {
                row.senders = names;
            }
            let Some((newest_id, snippet, date, sent)) = newest.get(&row.id) else {
                continue;
            };
            // Every row of Sent is the user's, so none says "Me".
            if !sent || *view == View::Sent {
                continue;
            }
            // Mail to yourself, or a list echo with `\Inbox` and `\Sent`, is the user's own row.
            // The preview shows the user's newest reply with "Me", but the time stays that of the row: the
            // newest mail that is not the user's, which also sets the place in the list. So the times keep the order.
            row.from_me = true;
            if newest_id != &row.id && *date >= row.date {
                row.snippet.clone_from(snippet);
            }
        }
        Ok(rows)
    }

    /// Gives, for each message of `ids`, the senders of its thread in its mailbox other than the user (no `\Sent`),
    /// newest first, each address once, by name or else address. Drafts, reactions and Trash (unless the row is in
    /// Trash) do not count: a reaction is no part of the talk.
    fn thread_senders(&self, ids: &[MessageId]) -> Result<HashMap<MessageId, Vec<String>>> {
        if ids.is_empty() {
            return Ok(HashMap::new());
        }
        let sql = format!(
            "SELECT m.id, n.from_name, n.from_address
             FROM json_each(?1) r
             JOIN messages m ON m.id = r.value
             JOIN messages n ON n.gm_thrid = m.gm_thrid AND n.mailbox = m.mailbox
             WHERE NOT {} AND n.category <> 'reaction'
               AND NOT EXISTS (SELECT 1 FROM labels l WHERE l.msg_id = n.id AND l.label = '\\Sent')
               AND (NOT EXISTS (SELECT 1 FROM labels t WHERE t.msg_id = n.id AND t.label = '\\Trash')
                    OR EXISTS (SELECT 1 FROM labels t WHERE t.msg_id = m.id AND t.label = '\\Trash'))
             ORDER BY m.id, n.date DESC, n.id DESC",
            is_draft("n"),
        );
        let ids = serde_json::to_string(ids).map_err(|e| Error::Storage(e.to_string()))?;
        let mut stmt = self.conn.prepare_cached(&sql)?;
        let rows = stmt.query_map([ids], |r| {
            Ok((
                r.get::<_, MessageId>(0)?,
                r.get::<_, String>(1)?,
                r.get::<_, String>(2)?,
            ))
        })?;
        let mut found: HashMap<MessageId, Vec<(String, String)>> = HashMap::new();
        for row in rows {
            let (id, name, address) = row?;
            let people = found.entry(id).or_default();
            if !people.iter().any(|(a, _)| a.eq_ignore_ascii_case(&address)) {
                let shown = if name.trim().is_empty() {
                    address.clone()
                } else {
                    name
                };
                people.push((address, shown));
            }
        }
        Ok(found
            .into_iter()
            .map(|(id, people)| (id, people.into_iter().map(|(_, name)| name).collect()))
            .collect())
    }

    /// Gives, for each message of `ids`, the newest message of its thread in its mailbox: its id, snippet, date and
    /// whether the user sent it. Drafts and folded reactions do not count, nor mail in Trash unless the row is in Trash
    /// too. One query for all the rows.
    fn newest_of_threads(
        &self,
        ids: &[MessageId],
    ) -> Result<HashMap<MessageId, (MessageId, String, i64, bool)>> {
        if ids.is_empty() {
            return Ok(HashMap::new());
        }
        let sql = format!(
            "SELECT row_id, id, snippet, date, sent FROM (
                SELECT m.id AS row_id, n.id, n.snippet, n.date,
                       EXISTS (SELECT 1 FROM labels l WHERE l.msg_id = n.id AND l.label = '\\Sent') AS sent,
                       ROW_NUMBER() OVER (PARTITION BY m.id ORDER BY n.date DESC, n.id DESC) AS rank
                FROM json_each(?1) r
                JOIN messages m ON m.id = r.value
                JOIN messages n ON n.gm_thrid = m.gm_thrid AND n.mailbox = m.mailbox
                WHERE NOT {} AND NOT {}
                  AND (NOT EXISTS (SELECT 1 FROM labels t WHERE t.msg_id = n.id AND t.label = '\\Trash')
                       OR EXISTS (SELECT 1 FROM labels t WHERE t.msg_id = m.id AND t.label = '\\Trash')))
             WHERE rank = 1",
            is_draft("n"),
            folded_reaction("n"),
        );
        let ids = serde_json::to_string(ids).map_err(|e| Error::Storage(e.to_string()))?;
        let found = self
            .conn
            .prepare_cached(&sql)?
            .query_map([ids], |r| {
                Ok((
                    r.get::<_, MessageId>(0)?,
                    (r.get(1)?, r.get(2)?, r.get(3)?, r.get(4)?),
                ))
            })?
            .collect::<rusqlite::Result<_>>()?;
        Ok(found)
    }

    /// Lists the threads of the Smart view and of New Senders that got one of the messages `msgids`. The row is the
    /// newest of these messages in the thread. Leaves out mail the user sent, mail that is already read and, as the
    /// Smart view does, mail of blocked senders. Mail of a sender that Gatekeeper holds, not yet accepted or blocked, is
    /// new mail too, so it notifies. A Gmail label named `Blocked` alone, with no block in the app, does not stop it.
    pub fn new_mail(&self, msgids: &[u64], now: i64) -> Result<Vec<Summary>> {
        if msgids.is_empty() {
            return Ok(vec![]);
        }
        // Integers only, so the list is safe in the SQL text.
        let msgids: Vec<String> = msgids.iter().map(|&m| (m as i64).to_string()).collect();
        let sent = has_label("\\Sent");
        let extra = format!(
            "m.gm_msgid IN ({}) AND NOT {sent} AND NOT {SEEN}",
            msgids.join(",")
        );
        // A thread with new mail of an accepted sender and of a held one is in both views: one row, the newer.
        let mut found = self.list_where(&View::Smart, now, &extra)?;
        for held in self.list_where(&View::NewSenders, now, &extra)? {
            match found.iter_mut().find(|row| row.thread_id == held.thread_id) {
                Some(row) if row.date < held.date => *row = held,
                Some(_) => {}
                None => found.push(held),
            }
        }
        Ok(found)
    }

    /// Returns the threads with an unread message in the Smart Inbox scope: in the inbox, not in Spam, not
    /// snoozed, not a draft, not from a blocked sender. A notification of a thread that leaves this set is removed (`mail_cleared`).
    // ponytail: scans all unread inbox mail under the store lock on each action and sync tick; limit the query to the
    // touched threads if large mailboxes make actions slow.
    pub fn unread_inbox_threads(&self, now: i64) -> Result<HashSet<i64>> {
        let inbox = has_label("\\Inbox");
        let draft = is_draft("m");
        let folded = folded_reaction("m");
        Ok(self
            .conn
            .prepare(&format!(
                "SELECT DISTINCT m.gm_thrid FROM messages m LEFT JOIN senders s ON s.address = m.from_address
                 WHERE {IN_ALL} AND {inbox} AND NOT {SEEN} AND NOT {BLOCKED}
                 AND NOT {draft} AND NOT {folded} AND (m.snoozed_until IS NULL OR m.snoozed_until <= ?1)"
            ))?
            .query_map([now], |r| r.get(0))?
            .collect::<rusqlite::Result<_>>()?)
    }

    /// Returns true when the remote images of a thread must not load at once: the thread is in Spam, all in Trash,
    /// in New Senders, has the user label `Blocked`, or comes from a blocked sender.
    pub fn images_blocked(&self, thread_id: i64, mailbox: Mailbox, now: i64) -> Result<bool> {
        if mailbox == Mailbox::Spam {
            return Ok(true);
        }
        let trash = has_label("\\Trash");
        let blocked = has_label("Blocked");
        // Trash counts only when the whole thread is in it: one deleted old message keeps the images of the rest.
        let held: bool = self.conn.query_row(
            &format!(
                "SELECT EXISTS (SELECT 1 FROM messages m LEFT JOIN senders s ON s.address = m.from_address
                 WHERE m.gm_thrid = ?1 AND m.mailbox = ?2 AND ({blocked} OR COALESCE(s.blocked, 0)))
                 OR NOT EXISTS (SELECT 1 FROM messages m WHERE m.gm_thrid = ?1 AND m.mailbox = ?2 AND NOT {trash})"
            ),
            params![thread_id, mailbox.as_str()],
            |r| r.get(0),
        )?;
        Ok(held
            || !self
                .list_where(&View::NewSenders, now, &format!("m.gm_thrid = {thread_id}"))?
                .is_empty())
    }

    /// Lists a view like `list`, with the SQL condition `extra` on the messages `m`.
    fn list_where(&self, view: &View, now: i64, extra: &str) -> Result<Vec<Summary>> {
        let inbox = has_label("\\Inbox");
        let trash = has_label("\\Trash");
        let sent = has_label("\\Sent");
        let awake = format!("(m.snoozed_until IS NULL OR m.snoozed_until <= {now})");
        let since = self.gatekeeper_since()?;
        // The keywords of a search. `in:drafts` lists drafts as the Drafts view does, so a row opens in compose.
        let (search, values) = match view {
            View::Search(q) => {
                let terms = search::parse(q, self.local_date(now)?);
                let drafts = search::has_in(&terms, "drafts");
                let (sql, values) = search::sql(&terms, now);
                (Some((sql, drafts)), values)
            }
            View::Label(q) => (None, vec![Value::Text(q.clone())]),
            _ => (None, vec![]),
        };
        let drafts = *view == View::Drafts || matches!(search, Some((_, true)));
        // The row of a thread, and so its place and time, is its newest mail that is not the user's: a reply the user
        // sends never moves the thread up. A thread of only the user's mail takes its newest. Sent keeps the newest.
        let order = match view {
            View::Sent => "m.date DESC, m.id DESC".to_owned(),
            _ => format!("{sent} ASC, m.date DESC, m.id DESC"),
        };
        // Mail of a blocked sender never shows in the Smart Inbox, its counts or new mail, as in Spark.
        let filter = match view {
            View::Smart => match since {
                Some(t) => format!(
                    "{inbox} AND {awake} AND NOT {BLOCKED} AND NOT {}",
                    new_sender(t)
                ),
                None => format!("{inbox} AND {awake} AND NOT {BLOCKED}"),
            },
            View::NewSenders => match since {
                Some(t) => format!("{inbox} AND {awake} AND {}", new_sender(t)),
                None => return Ok(vec![]),
            },
            View::Pinned => format!("{THREAD_PINNED} AND NOT {trash}"),
            View::Snoozed => format!("m.snoozed_until > {now} AND NOT {trash}"),
            View::Sent => sent,
            View::Done => format!(
                "NOT {inbox} AND NOT {trash} AND NOT {SENT_ONLY} AND NOT EXISTS
                 (SELECT 1 FROM labels l WHERE l.msg_id = m.id AND {USER_LABEL})"
            ),
            View::Drafts => format!("{} AND NOT {trash}", is_draft("m")),
            View::Trash => trash,
            View::Spam => "m.mailbox = 'spam'".into(),
            View::Search(_) => search.map(|(sql, _)| sql).unwrap_or_default(),
            View::Label(_) => format!(
                "NOT {trash} AND EXISTS (SELECT 1 FROM labels l WHERE l.msg_id = m.id AND l.label = ?1)"
            ),
        };
        // The search condition has its own mailbox scope, because `in:spam` lists Spam.
        let scope = match view {
            View::Spam | View::Search(_) => "1",
            _ => IN_ALL,
        };
        // Drafts show only in the Drafts view, one row per draft. Other views and thread counts leave them out.
        let (filter, partition) = match drafts {
            true => (filter, "m.id"),
            false => (
                format!(
                    "{filter} AND NOT {} AND NOT {}",
                    is_draft("m"),
                    folded_reaction("m")
                ),
                "m.gm_thrid",
            ),
        };
        let x_draft = is_draft("x");
        // The count is of the messages the reader shows for the row: in Trash or out of it, as the row.
        let x_trash =
            "EXISTS (SELECT 1 FROM labels xt WHERE xt.msg_id = x.id AND xt.label = '\\Trash')";
        let m_trash = has_label("\\Trash");
        let sql = format!(
            "SELECT * FROM (
                 SELECT m.id, m.gm_thrid, m.from_name, m.from_address, m.subject, m.snippet, m.date,
                        NOT {SEEN}, {THREAD_PINNED}, COALESCE(t.priority, 0) OR COALESCE(s.vip, 0),
                        COALESCE(s.category_override, m.category), m.snoozed_until, m.has_attachments,
                        MAX(1, (SELECT COUNT(*) FROM messages x
                         WHERE x.gm_thrid = m.gm_thrid AND x.mailbox = m.mailbox AND NOT {x_draft}
                         AND x.category <> 'reaction' AND {x_trash} = {m_trash})),
                        EXISTS (SELECT 1 FROM messages x JOIN labels l ON l.msg_id = x.id
                         WHERE x.gm_thrid = m.gm_thrid AND x.mailbox = 'all' AND l.label = '\\Inbox'),
                        m.to_json, m.gm_msgid,
                        ROW_NUMBER() OVER (PARTITION BY {partition} ORDER BY {order}) AS rn
                 FROM messages m
                 LEFT JOIN senders s ON s.address = m.from_address
                 LEFT JOIN threads t ON t.thread_id = m.gm_thrid
                 WHERE {scope} AND {filter} AND {extra}
             ) WHERE rn = 1"
        );
        let mut stmt = self.conn.prepare(&sql)?;
        let map = |r: &rusqlite::Row| -> rusqlite::Result<(Summary, String, String, i64)> {
            Ok((
                Summary {
                    account: 0,
                    id: r.get(0)?,
                    thread_id: r.get(1)?,
                    from_name: r.get(2)?,
                    from_address: r.get(3)?,
                    subject: r.get(4)?,
                    snippet: r.get(5)?,
                    date: r.get(6)?,
                    unread: r.get(7)?,
                    pinned: r.get(8)?,
                    priority: r.get(9)?,
                    category: Category::Personal,
                    section: None,
                    snoozed_until: r.get(11)?,
                    has_attachments: r.get(12)?,
                    thread_count: r.get(13)?,
                    in_inbox: r.get(14)?,
                    to: vec![],
                    draft_id: None,
                    to_address: None,
                    from_me: false,
                    senders: vec![],
                },
                r.get(10)?,
                r.get(15)?,
                r.get(16)?,
            ))
        };
        let rows = stmt
            .query_map(rusqlite::params_from_iter(values), map)?
            .collect::<rusqlite::Result<Vec<_>>>()?;
        let mut out = Vec::with_capacity(rows.len());
        for (mut summary, category, to, msgid) in rows {
            summary.category = category.parse()?;
            if drafts {
                summary.draft_id = Some((msgid as u64).to_string());
                let to: Vec<String> = from_json(&to)?;
                summary.to_address = to.first().cloned();
                summary.to = to
                    .iter()
                    .map(|address| self.display_name(address))
                    .collect::<Result<_>>()?;
            }
            if matches!(view, View::Smart) {
                summary.section = Some(section_of(&summary));
            }
            out.push(summary);
        }
        out.sort_by_key(list_order);
        Ok(out)
    }

    /// Gives the local date (year, month, day) of a Unix time, in the time zone of the computer.
    fn local_date(&self, now: i64) -> Result<(i32, u32, u32)> {
        Ok(self.conn.query_row(
            "SELECT CAST(strftime('%Y', ?1, 'unixepoch', 'localtime') AS INTEGER),
                    CAST(strftime('%m', ?1, 'unixepoch', 'localtime') AS INTEGER),
                    CAST(strftime('%d', ?1, 'unixepoch', 'localtime') AS INTEGER)",
            [now],
            |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?)),
        )?)
    }

    /// Gives the name to show for an address: the name of its Google contact, else the sender name of its newest
    /// mail, else the address.
    fn display_name(&self, address: &str) -> Result<String> {
        let address = address.to_lowercase();
        let name: Option<String> = self
            .conn
            .query_row(
                "SELECT name FROM (
                     SELECT name, 0 AS o, 0 AS d FROM contacts WHERE email = ?1 AND name <> ''
                     UNION ALL
                     SELECT from_name, 1, date FROM messages WHERE from_address = ?1 AND from_name <> ''
                 ) ORDER BY o, d DESC LIMIT 1",
                [&address],
                |r| r.get(0),
            )
            .optional()?;
        Ok(name.unwrap_or(address))
    }

    /// Lists the Gmail user labels, sorted by name without case.
    ///
    /// The count is the number of threads that the view of the label lists. A label that only
    /// mail in Trash has is left out.
    pub fn labels(&self) -> Result<Vec<Label>> {
        let trash = has_label("\\Trash");
        let mut labels = self
            .conn
            .prepare(&format!(
                "SELECT l.label, COUNT(DISTINCT m.gm_thrid) FROM labels l
                 JOIN messages m ON m.id = l.msg_id
                 WHERE {USER_LABEL} AND {IN_ALL} AND NOT {trash} AND NOT {}
                 GROUP BY l.label",
                is_draft("m")
            ))?
            .query_map([], |r| {
                Ok(Label {
                    name: r.get(0)?,
                    count: r.get(1)?,
                })
            })?
            .collect::<rusqlite::Result<Vec<_>>>()?;
        labels.sort_by_cached_key(|l| l.name.to_lowercase());
        Ok(labels)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::model::{Category, Section, View};

    const NOW: i64 = 1_000_000;

    fn msg(
        gm_msgid: u64,
        gm_thrid: u64,
        uid: u32,
        labels: &[&str],
        date: i64,
        from: &str,
    ) -> StoredMessage {
        StoredMessage {
            gm_msgid,
            gm_thrid,
            uid,
            labels: labels.iter().map(ToString::to_string).collect(),
            flags: vec![],
            date,
            from_name: from.into(),
            from_address: format!("{from}@example.com"),
            to: vec!["me@example.com".into()],
            cc: vec![],
            subject: format!("Subject {gm_msgid}"),
            message_id_header: None,
            references: vec![],
            snippet: format!("Snippet {gm_msgid}"),
            category: Category::Personal,
            has_attachments: false,
            raw: None,
        }
    }

    fn smart(store: &Store, now: i64) -> Vec<Summary> {
        store.list(&View::Smart, now).unwrap()
    }

    /// A store with one inbox thread from Alice and two Gmail drafts: a reply in her thread (Gmail puts the labels
    /// of the thread on a draft, so it has `\Inbox` too) and a new message with no label but the `\Draft` flag.
    fn with_drafts() -> Store {
        let store = Store::open_in_memory().unwrap();
        store
            .upsert_message(&msg(1, 1, 1, &["\\Inbox"], 100, "alice"))
            .unwrap();
        let mut reply = msg(2, 1, 2, &["\\Inbox", "\\Draft"], 200, "me");
        reply.subject = "Draft reply".into();
        reply.to = vec!["alice@example.com".into()];
        store.upsert_message(&reply).unwrap();
        let mut fresh = msg(3, 3, 3, &[], 300, "me");
        fresh.flags = vec!["\\Draft".into(), "\\Seen".into()];
        fresh.to = vec!["zed@example.com".into()];
        store.upsert_message(&fresh).unwrap();
        store
    }

    /// The backfill skips outbox rows and UIDs that the store does not have.
    #[test]
    fn received_dates_skip_outbox_and_unknown_uids() {
        let store = Store::open_in_memory().unwrap();
        store
            .upsert_message(&msg(1, 1, 6, &["\\Inbox"], 100, "alice"))
            .unwrap();
        let outbox = -1i64 as u64;
        store
            .upsert_message(&msg(outbox, outbox, 5, &["\\Sent"], 200, "me"))
            .unwrap();
        let changed = store
            .set_received_dates(&[(5, 999), (6, 999), (77, 1)])
            .unwrap();
        assert_eq!(changed, 1);
        let date = |gm_msgid: u64| -> i64 {
            store
                .conn
                .query_row(
                    "SELECT date FROM messages WHERE gm_msgid = ?1",
                    [gm_msgid as i64],
                    |r| r.get(0),
                )
                .unwrap()
        };
        assert_eq!(date(1), 999);
        assert_eq!(date(outbox), 200);
    }

    #[test]
    fn drafts_view_lists_only_drafts() {
        let store = with_drafts();

        let drafts = store.list(&View::Drafts, NOW).unwrap();

        let ids: Vec<u64> = drafts.iter().map(|d| d.id as u64).collect();
        assert_eq!(ids, [3, 2]);
        // A known sender gets the name of the mail, an unknown address stays.
        assert_eq!(drafts[1].to, ["alice"]);
        assert_eq!(drafts[0].to, ["zed@example.com"]);
    }

    #[test]
    fn drafts_hidden_from_other_views() {
        let store = with_drafts();
        let mut sent = msg(4, 4, 4, &["\\Sent", "\\Draft"], 400, "me");
        sent.subject = "Draft reply".into();
        store.upsert_message(&sent).unwrap();

        let rows = smart(&store, NOW);
        assert_eq!(rows.len(), 1);
        assert_eq!((rows[0].id, rows[0].thread_count), (1, 1));
        for view in [
            View::Sent,
            View::Done,
            View::Pinned,
            View::Search("Draft reply".into()),
        ] {
            assert!(store.list(&view, NOW).unwrap().is_empty(), "{view:?}");
        }
        let thread: Vec<MessageId> = store
            .thread(1, Mailbox::All)
            .unwrap()
            .iter()
            .map(|m| m.id)
            .collect();
        assert_eq!(thread, [1]);
        assert_eq!(store.thread_members(&[1]).unwrap(), [1]);
        let new: Vec<MessageId> = store
            .new_mail(&[1, 2, 3, 4], NOW)
            .unwrap()
            .iter()
            .map(|s| s.id)
            .collect();
        assert_eq!(new, [1]);
        assert!(store.any_draft(&[2]).unwrap() && !store.any_draft(&[1]).unwrap());
    }

    #[test]
    fn dropped_drafts_live_in_settings_with_a_cap() {
        let store = with_drafts();
        for msgid in 1000..1300 {
            store.remove_draft(msgid).unwrap();
        }
        store.remove_draft(3).unwrap();

        assert!(store.is_dropped_draft(3).unwrap());
        assert!(store.is_dropped_draft(1299).unwrap());
        assert!(
            !store.is_dropped_draft(1000).unwrap(),
            "the list keeps more than 200 ids"
        );
        let count = |table: &str| -> i64 {
            store
                .conn
                .query_row(
                    "SELECT COUNT(*) FROM sqlite_master WHERE name = ?1",
                    [table],
                    |r| r.get(0),
                )
                .unwrap()
        };
        assert_eq!(count("dropped_drafts"), 0, "a new table");
    }

    #[test]
    fn store_with_the_old_dropped_drafts_table_opens() {
        let path = std::env::temp_dir().join(format!("leaf-dropped-{}.db", std::process::id()));
        let _ = std::fs::remove_file(&path);
        Store::open(&path)
            .unwrap()
            .conn
            .execute_batch("CREATE TABLE dropped_drafts (gm_msgid INTEGER PRIMARY KEY)")
            .unwrap();

        let store = Store::open(&path).unwrap();

        store.remove_draft(7).unwrap();
        assert!(store.is_dropped_draft(7).unwrap());
        drop(store);
        let _ = std::fs::remove_file(&path);
    }

    #[test]
    fn label_counts_leave_out_drafts() {
        let store = with_drafts();
        let mut work = msg(5, 5, 5, &["Work"], 100, "ann");
        store.upsert_message(&work).unwrap();
        work = msg(6, 6, 6, &["Work", "\\Draft"], 200, "me");
        store.upsert_message(&work).unwrap();

        let labels = store.labels().unwrap();

        assert_eq!(labels.iter().find(|l| l.name == "Work").unwrap().count, 1);
    }

    #[test]
    fn remove_missing_keeps_rows_newer_than_the_sync_start() {
        let store = with_drafts();
        let start = store.max_id().unwrap();
        store
            .upsert_message(&msg(9, 9, 9, &["\\Draft"], 500, "me"))
            .unwrap();

        store.remove_missing(&[1, 2, 3], start, NOW).unwrap();

        assert_eq!(store.list(&View::Drafts, NOW).unwrap().len(), 3);
    }

    #[test]
    fn prune_keeps_drafts_and_their_bodies() {
        let store = with_drafts();
        let mut body = msg(3, 3, 3, &[], 300, "me");
        body.flags = vec!["\\Draft".into()];
        body.raw = Some(b"draft".to_vec());
        store.upsert_message(&body).unwrap();
        for i in 10..20 {
            store
                .upsert_message(&msg(i, i, i as u32, &[], 500, "old"))
                .unwrap();
        }

        store.prune(2, 2, NOW).unwrap();

        assert_eq!(store.list(&View::Drafts, NOW).unwrap().len(), 2);
        assert_eq!(store.raw(3).unwrap().as_deref(), Some(&b"draft"[..]));
    }

    #[test]
    fn smart_view_groups_threads_and_orders_sections() {
        let store = Store::open_in_memory().unwrap();
        for (i, date) in [100, 200, 300].into_iter().enumerate() {
            let m = msg(i as u64 + 1, 1, i as u32 + 1, &["\\Inbox"], date, "alice");
            store.upsert_message(&m).unwrap();
        }
        let mut pinned = msg(4, 2, 4, &["\\Inbox"], 50, "bob");
        pinned.flags = vec!["\\Flagged".into()];
        store.upsert_message(&pinned).unwrap();
        let mut news = msg(5, 3, 5, &["\\Inbox"], 900, "news");
        news.category = Category::Newsletter;
        store.upsert_message(&news).unwrap();

        let items = smart(&store, NOW);

        assert_eq!(items.len(), 3);
        assert_eq!(items[0].section, Some(Section::Pinned));
        assert_eq!(items[1].section, Some(Section::People));
        assert_eq!(items[1].thread_count, 3);
        assert_eq!(items[1].date, 300);
        assert_eq!(items[2].section, Some(Section::Newsletters));
    }

    #[test]
    fn reply_after_pin_keeps_thread_pinned() {
        let store = Store::open_in_memory().unwrap();
        let mut starred = msg(1, 1, 1, &["\\Inbox"], 100, "carol");
        starred.flags = vec!["\\Flagged".into()];
        store.upsert_message(&starred).unwrap();
        store
            .upsert_message(&msg(2, 1, 2, &["\\Inbox"], 200, "carol"))
            .unwrap();

        let items = smart(&store, NOW);
        assert_eq!(items.len(), 1);
        assert!(items[0].pinned);
        assert_eq!(items[0].section, Some(Section::Pinned));

        let pinned = store.list(&View::Pinned, NOW).unwrap();
        assert_eq!(pinned.len(), 1);
        assert!(pinned[0].pinned);
        assert_eq!(pinned[0].date, 200);
    }

    #[test]
    fn done_view_excludes_inbox_label() {
        let store = Store::open_in_memory().unwrap();
        store
            .upsert_message(&msg(1, 1, 1, &["\\Inbox"], 100, "a"))
            .unwrap();
        store.upsert_message(&msg(2, 2, 2, &[], 100, "b")).unwrap();
        store
            .upsert_message(&msg(3, 3, 3, &["\\Trash"], 100, "c"))
            .unwrap();
        store
            .upsert_message(&msg(4, 4, 4, &["\\Sent"], 100, "d"))
            .unwrap();

        let done = store.list(&View::Done, NOW).unwrap();

        assert_eq!(done.len(), 1);
        assert_eq!(done[0].from_name, "b");
    }

    #[test]
    fn snoozed_hidden_until_time_then_returns() {
        let store = Store::open_in_memory().unwrap();
        let mut m = msg(1, 1, 1, &["\\Inbox"], 100, "a");
        m.flags = vec!["\\Seen".into()];
        let id = store.upsert_message(&m).unwrap();
        store.set_snooze(id, Some(NOW + 60)).unwrap();

        assert!(smart(&store, NOW).is_empty());
        assert_eq!(store.list(&View::Snoozed, NOW).unwrap().len(), 1);

        let back = smart(&store, NOW + 61);
        assert_eq!(back.len(), 1);
        assert!(back[0].unread);
        assert!(store.list(&View::Snoozed, NOW + 61).unwrap().is_empty());
    }

    /// Spark order 2: a row names the people of its thread other than the user, newest first, each once, without
    /// reactions; a thread of only the user's mail names nobody, and Sent names nobody.
    #[test]
    fn rows_name_the_other_people_newest_first() {
        let store = Store::open_in_memory().unwrap();
        store
            .upsert_message(&msg(1, 1, 1, &["\\Inbox"], 100, "natalie"))
            .unwrap();
        store
            .upsert_message(&msg(2, 1, 2, &["\\Inbox"], 200, "brian"))
            .unwrap();
        store
            .upsert_message(&msg(3, 1, 3, &["\\Inbox"], 300, "natalie"))
            .unwrap();
        store
            .upsert_message(&msg(4, 1, 4, &["\\Sent"], 400, "me"))
            .unwrap();
        let mut reaction = msg(5, 1, 5, &["\\Inbox"], 500, "ana");
        reaction.category = Category::Reaction;
        store.upsert_message(&reaction).unwrap();
        store
            .upsert_message(&msg(6, 6, 6, &["\\Inbox", "\\Sent"], 100, "me"))
            .unwrap();

        let rows = smart(&store, NOW);
        let thread = rows.iter().find(|r| r.thread_id == 1).unwrap();
        assert_eq!(thread.senders, ["natalie", "brian"]);
        assert!(thread.from_me);
        let own = rows.iter().find(|r| r.thread_id == 6).unwrap();
        assert!(own.senders.is_empty());
        assert!(
            store
                .list(&View::Sent, NOW)
                .unwrap()
                .iter()
                .all(|r| r.senders.is_empty())
        );
    }

    /// Spark order: a returned snooze sorts by its return, threads of the same time put the older thread first, as
    /// Spark's `inboxOrSnoozeDate DESC, pk`.
    #[test]
    fn spark_order_snooze_return_and_ties() {
        let store = Store::open_in_memory().unwrap();
        let snoozed = store
            .upsert_message(&msg(1, 1, 1, &["\\Inbox"], 100, "a"))
            .unwrap();
        store.set_snooze(snoozed, Some(NOW + 60)).unwrap();
        store
            .upsert_message(&msg(3, 3, 3, &["\\Inbox"], 500, "c"))
            .unwrap();
        store
            .upsert_message(&msg(2, 2, 2, &["\\Inbox"], 500, "b"))
            .unwrap();

        let threads: Vec<i64> = smart(&store, NOW + 61)
            .iter()
            .map(|r| r.thread_id)
            .collect();
        assert_eq!(threads, [1, 2, 3]);
    }

    #[test]
    fn gatekeeper_hides_new_senders() {
        let store = Store::open_in_memory().unwrap();
        store
            .upsert_message(&msg(1, 1, 1, &["\\Inbox"], 100, "stranger"))
            .unwrap();
        assert_eq!(smart(&store, NOW).len(), 1);
        assert_eq!(store.new_sender_count(NOW).unwrap(), 0);

        store.set_gatekeeper(true, 50).unwrap();

        assert!(smart(&store, NOW).is_empty());
        assert_eq!(store.list(&View::NewSenders, NOW).unwrap().len(), 1);
        assert_eq!(store.new_sender_count(NOW).unwrap(), 1);

        let mut row = store.sender("stranger@example.com").unwrap();
        row.accepted = true;
        store.set_sender("stranger@example.com", &row).unwrap();

        assert_eq!(smart(&store, NOW).len(), 1);
        assert_eq!(store.new_sender_count(NOW).unwrap(), 0);
    }

    #[test]
    fn stranger_second_mail_is_still_held() {
        let store = Store::open_in_memory().unwrap();
        store.set_gatekeeper(true, 50).unwrap();
        store
            .upsert_message(&msg(1, 1, 1, &["\\Inbox"], 100, "stranger"))
            .unwrap();
        store
            .upsert_message(&msg(2, 2, 2, &["\\Inbox"], 200, "stranger"))
            .unwrap();

        assert!(smart(&store, NOW).is_empty());
        assert_eq!(store.new_sender_count(NOW).unwrap(), 2);
    }

    #[test]
    fn sender_known_before_gatekeeper_is_not_new() {
        let store = Store::open_in_memory().unwrap();
        store
            .upsert_message(&msg(1, 1, 1, &["\\Inbox"], 100, "friend"))
            .unwrap();
        store.set_gatekeeper(true, 150).unwrap();
        store
            .upsert_message(&msg(2, 2, 2, &["\\Inbox"], 200, "friend"))
            .unwrap();

        assert_eq!(smart(&store, NOW).len(), 2);
        assert_eq!(store.new_sender_count(NOW).unwrap(), 0);
    }

    fn block(store: &Store, address: &str) {
        let mut row = store.sender(address).unwrap();
        row.blocked = true;
        store.set_sender(address, &row).unwrap();
    }

    #[test]
    fn blocked_sender_mail_leaves_smart_only() {
        let store = Store::open_in_memory().unwrap();
        store
            .upsert_message(&msg(1, 1, 1, &["\\Inbox", "Work"], 100, "spam"))
            .unwrap();
        block(&store, "spam@example.com");

        // The Smart Inbox and its unread threads leave the mail out. Other views still list it.
        assert!(smart(&store, NOW).is_empty());
        assert!(store.unread_inbox_threads(NOW).unwrap().is_empty());
        assert_eq!(
            store
                .list(&View::Search("Subject".into()), NOW)
                .unwrap()
                .len(),
            1
        );
        assert_eq!(
            store.list(&View::Label("Work".into()), NOW).unwrap().len(),
            1
        );
        assert_eq!(
            store.labels().unwrap(),
            [Label {
                name: "Work".into(),
                count: 1
            }]
        );
    }

    #[test]
    fn blocked_sender_mail_is_no_new_mail() {
        let store = Store::open_in_memory().unwrap();
        store
            .upsert_message(&msg(1, 1, 1, &["\\Inbox"], 100, "spam"))
            .unwrap();
        store
            .upsert_message(&msg(2, 2, 2, &["\\Inbox", "Blocked"], 100, "deals"))
            .unwrap();
        block(&store, "spam@example.com");

        let found: Vec<i64> = store
            .new_mail(&[1, 2], NOW)
            .unwrap()
            .iter()
            .map(|s| s.thread_id)
            .collect();
        // Mail of a blocked sender is no new mail. The user label `Blocked` alone does not hide mail.
        assert_eq!(found, [2]);
    }

    /// Mail of a sender that Gatekeeper holds, neither accepted nor blocked, is new mail, so it notifies. A blocked
    /// sender's mail still is not.
    #[test]
    fn held_new_sender_mail_is_new_mail() {
        let store = Store::open_in_memory().unwrap();
        store.set_gatekeeper(true, 50).unwrap();
        store
            .upsert_message(&msg(1, 1, 1, &["\\Inbox"], 100, "stranger"))
            .unwrap();
        store
            .upsert_message(&msg(2, 2, 2, &["\\Inbox"], 100, "spam"))
            .unwrap();
        block(&store, "spam@example.com");
        assert_eq!(store.list(&View::NewSenders, NOW).unwrap().len(), 1);

        let found: Vec<i64> = store
            .new_mail(&[1, 2], NOW)
            .unwrap()
            .iter()
            .map(|s| s.thread_id)
            .collect();
        assert_eq!(found, [1]);
    }

    /// The reader shows a thread without its deleted messages, and Trash shows only those.
    #[test]
    fn reader_thread_splits_trash() {
        let store = Store::open_in_memory().unwrap();
        store
            .upsert_message(&msg(1, 1, 1, &["\\Trash"], 100, "friend"))
            .unwrap();
        store
            .upsert_message(&msg(2, 1, 2, &["\\Inbox"], 200, "friend"))
            .unwrap();
        let ids = |trashed| -> Vec<MessageId> {
            store
                .reader_thread(1, Mailbox::All, trashed)
                .unwrap()
                .iter()
                .map(|r| r.id)
                .collect()
        };
        assert_eq!(ids(false).len(), 1);
        assert_eq!(ids(true).len(), 1);
        assert_ne!(ids(false), ids(true));
        // The list counts the same messages.
        assert_eq!(store.list(&View::Smart, NOW).unwrap()[0].thread_count, 1);
    }

    /// One deleted old message of a thread in the inbox keeps the images of the thread on. A thread all in Trash has
    /// them off.
    #[test]
    fn one_trashed_message_keeps_thread_images() {
        let store = Store::open_in_memory().unwrap();
        store
            .upsert_message(&msg(1, 1, 1, &["\\Trash"], 100, "friend"))
            .unwrap();
        assert!(store.images_blocked(1, Mailbox::All, NOW).unwrap());

        store
            .upsert_message(&msg(2, 1, 2, &["\\Inbox"], 200, "friend"))
            .unwrap();
        assert!(!store.images_blocked(1, Mailbox::All, NOW).unwrap());
    }

    /// A thread with new mail of a known sender and of a held one notifies once, for the newer mail.
    #[test]
    fn thread_in_both_views_is_new_mail_once() {
        let store = Store::open_in_memory().unwrap();
        store
            .upsert_message(&msg(1, 1, 1, &["\\Inbox"], 100, "friend"))
            .unwrap();
        store.set_gatekeeper(true, 150).unwrap();
        store
            .upsert_message(&msg(2, 1, 2, &["\\Inbox"], 200, "stranger"))
            .unwrap();

        let found: Vec<(i64, i64)> = store
            .new_mail(&[1, 2], NOW)
            .unwrap()
            .iter()
            .map(|s| (s.thread_id, s.date))
            .collect();
        assert_eq!(found, [(1, 200)]);
    }

    #[test]
    fn blocked_sender_leaves_new_senders() {
        let store = Store::open_in_memory().unwrap();
        store.set_gatekeeper(true, 50).unwrap();
        store
            .upsert_message(&msg(1, 1, 1, &["\\Inbox"], 100, "stranger"))
            .unwrap();
        assert_eq!(store.new_sender_count(NOW).unwrap(), 1);

        block(&store, "stranger@example.com");
        assert!(store.list(&View::NewSenders, NOW).unwrap().is_empty());
        assert_eq!(store.new_sender_count(NOW).unwrap(), 0);
        // Out of New senders, the mail stays out of the Smart Inbox too, with its images off.
        assert!(smart(&store, NOW).is_empty());
        assert!(store.images_blocked(1, Mailbox::All, NOW).unwrap());
    }

    /// Mail that came before the block leaves the Smart Inbox at once, and mail of the sender that comes
    /// later never shows. Unblocking brings both back.
    #[test]
    fn blocked_sender_mail_leaves_smart_inbox() {
        let store = Store::open_in_memory().unwrap();
        store
            .upsert_message(&msg(1, 1, 1, &["\\Inbox"], 100, "spam"))
            .unwrap();
        store
            .upsert_message(&msg(2, 2, 2, &["\\Inbox"], 110, "ann"))
            .unwrap();
        assert_eq!(smart(&store, NOW).len(), 2);

        block(&store, "spam@example.com");
        store
            .upsert_message(&msg(3, 3, 3, &["\\Inbox"], 120, "spam"))
            .unwrap();
        let shown: Vec<i64> = smart(&store, NOW).iter().map(|s| s.thread_id).collect();
        assert_eq!(shown, [2]);

        let mut row = store.sender("spam@example.com").unwrap();
        row.blocked = false;
        store.set_sender("spam@example.com", &row).unwrap();
        assert_eq!(smart(&store, NOW).len(), 3);
    }

    #[test]
    fn search_matches_subject_from_and_snippet() {
        let store = Store::open_in_memory().unwrap();
        let mut a = msg(1, 1, 1, &["\\Inbox"], 100, "alice");
        a.subject = "Invoice March".into();
        let mut b = msg(2, 2, 2, &[], 100, "bob");
        b.snippet = "see the invoice".into();
        let c = msg(3, 3, 3, &["\\Inbox"], 100, "invoicer");
        let d = msg(4, 4, 4, &["\\Inbox"], 100, "carol");
        for m in [&a, &b, &c, &d] {
            store.upsert_message(m).unwrap();
        }

        let found = store.list(&View::Search("INVOICE".into()), NOW).unwrap();

        assert_eq!(found.len(), 3);
    }

    /// The demo mailbox, with a message to `work@example.com`, one with it in Cc, and one in Trash.
    #[cfg(feature = "test-fixtures")]
    fn seeded() -> (Store, i64) {
        let store = Store::open_in_memory().unwrap();
        let now = crate::sync::unix_now();
        crate::fixtures::seed_at(&store, now).unwrap();
        let mut to = msg(500, 500, 500, &["\\Inbox"], now - 60, "zed");
        to.to = vec!["work@example.com".into()];
        let mut cc = msg(501, 501, 501, &["\\Inbox"], now - 60, "yan");
        cc.cc = vec!["Work@Example.com".into()];
        let mut trash = msg(502, 502, 502, &["\\Trash"], now - 60, "xia");
        trash.subject = "Old invoice".into();
        for m in [&to, &cc, &trash] {
            store.upsert_message(m).unwrap();
        }
        (store, now)
    }

    #[cfg(feature = "test-fixtures")]
    fn threads(store: &Store, query: &str, now: i64) -> HashSet<i64> {
        store
            .list(&View::Search(query.into()), now)
            .unwrap()
            .iter()
            .map(|s| s.thread_id)
            .collect()
    }

    #[cfg(feature = "test-fixtures")]
    #[test]
    fn search_from_to_cc_subject() {
        let (store, now) = seeded();
        assert_eq!(threads(&store, "from: alice", now), HashSet::from([101]));
        assert_eq!(
            threads(&store, "FROM:Alice Park", now),
            HashSet::from([101])
        );
        assert_eq!(
            threads(&store, "to: work@example.com", now),
            HashSet::from([500])
        );
        assert_eq!(
            threads(&store, "cc: WORK@example", now),
            HashSet::from([501])
        );
        // A To name: the sender name of the mail of that address.
        assert_eq!(
            threads(&store, "to: \"Carol White\"", now),
            HashSet::from([103])
        );
        assert_eq!(
            threads(&store, "subject: contract", now),
            HashSet::from([102])
        );
    }

    #[cfg(feature = "test-fixtures")]
    #[test]
    fn search_has_is_in_since() {
        let (store, now) = seeded();
        let rows = |q: &str| store.list(&View::Search(q.into()), now).unwrap();

        let attached = rows("has: attachments");
        assert!(
            attached.iter().any(|s| s.thread_id == 104)
                && attached.iter().all(|s| s.has_attachments)
        );
        assert!(!attached.iter().any(|s| s.thread_id == 101));
        let unread = rows("is: unread");
        assert!(!unread.is_empty() && unread.iter().all(|s| s.unread));
        assert!(rows("is:read").iter().all(|s| !s.unread));
        let pinned = rows("is: pinned");
        assert!(pinned.iter().any(|s| s.thread_id == 101) && pinned.iter().all(|s| s.pinned));
        assert_eq!(threads(&store, "in: sent", now), HashSet::from([103]));
        assert_eq!(threads(&store, "in: trash", now), HashSet::from([502]));
        assert!(threads(&store, "invoice", now).is_empty());
        assert_eq!(
            threads(&store, "in: trash invoice", now),
            HashSet::from([502])
        );
        assert_eq!(
            threads(&store, "in: Work/Clients", now),
            HashSet::from([111])
        );
        assert_eq!(
            threads(&store, "in:work/clients", now),
            HashSet::from([111])
        );
        assert_eq!(threads(&store, "in: spam", now), HashSet::from([112]));
        assert!(threads(&store, "in: nolabel", now).is_empty());
        assert_eq!(threads(&store, "in: snoozed", now), HashSet::from([109]));
        let drafts = rows("in: drafts");
        assert_eq!(drafts.len(), 2);
        assert!(drafts.iter().all(|s| s.draft_id.is_some()));
        // Only keywords: unread mail in Trash.
        assert_eq!(
            threads(&store, "in:trash is:unread", now),
            HashSet::from([502])
        );

        // The local date of the newest seed mail (Weekly News, 08:30 of the seed day).
        let (day, midnight): (String, i64) = store
            .conn
            .query_row(
                "SELECT date(date, 'unixepoch', 'localtime'),
                        unixepoch(date(date, 'unixepoch', 'localtime'), 'utc')
                 FROM messages WHERE gm_msgid = 9010",
                [],
                |r| Ok((r.get(0)?, r.get(1)?)),
            )
            .unwrap();
        let since = rows(&format!("since: {day}"));
        assert!(since.iter().any(|s| s.thread_id == 107));
        assert!(since.iter().all(|s| s.date >= midnight));
        assert!(!since.iter().any(|s| s.thread_id == 101));
        assert!(rows("since: 1 January 2100").is_empty());
    }

    #[test]
    fn search_and_combines() {
        let store = Store::open_in_memory().unwrap();
        let mut a = msg(1, 1, 1, &["\\Inbox"], 100, "bob");
        a.snippet = "About the budget".into();
        let b = msg(2, 2, 2, &["\\Inbox"], 100, "bob");
        let mut c = msg(3, 3, 3, &["\\Inbox"], 100, "alice");
        c.snippet = "The budget".into();
        for m in [&a, &b, &c] {
            store.upsert_message(m).unwrap();
        }

        let found = store
            .list(&View::Search("from: bob budget".into()), NOW)
            .unwrap();

        assert_eq!(found.iter().map(|s| s.thread_id).collect::<Vec<_>>(), [1]);
    }

    #[test]
    fn search_values_are_bound() {
        let store = Store::open_in_memory().unwrap();
        store
            .upsert_message(&msg(1, 1, 1, &["\\Inbox"], 100, "alice"))
            .unwrap();
        for q in ["subject: ' OR 1=1 --", "in: \"x') OR 1=1 --\"", "from:'"] {
            assert!(
                store.list(&View::Search(q.into()), NOW).unwrap().is_empty(),
                "{q}"
            );
        }
    }

    #[test]
    fn remove_missing_drops_rows() {
        let store = Store::open_in_memory().unwrap();
        for uid in 1..=3 {
            store
                .upsert_message(&msg(uid as u64, uid as u64, uid, &["\\Inbox"], 100, "a"))
                .unwrap();
        }

        assert_eq!(
            store.remove_missing(&[1, 3], MessageId::MAX, NOW).unwrap(),
            1
        );

        let ids: Vec<u32> = store
            .list(&View::Smart, NOW)
            .unwrap()
            .iter()
            .map(|s| s.thread_id as u32)
            .collect();
        assert_eq!(ids.len(), 2);
        assert!(!ids.contains(&2));
    }

    #[test]
    fn trashed_message_is_kept_for_30_days() {
        let store = Store::open_in_memory().unwrap();
        let id = store
            .upsert_message(&msg(1, 1, 1, &["\\Inbox"], 100, "a"))
            .unwrap();
        store.set_trashed(id, NOW).unwrap();

        assert_eq!(
            store.remove_missing(&[], MessageId::MAX, NOW + 60).unwrap(),
            0
        );
        assert_eq!(store.list(&View::Trash, NOW).unwrap().len(), 1);
        assert!(smart(&store, NOW).is_empty());

        assert_eq!(
            store
                .remove_missing(&[], MessageId::MAX, NOW + 31 * 24 * 3600)
                .unwrap(),
            1
        );
    }

    #[test]
    fn reset_clears_everything() {
        let store = Store::open_in_memory().unwrap();
        let id = store
            .upsert_message(&msg(1, 1, 1, &["\\Inbox"], 100, "a"))
            .unwrap();
        store
            .set_body(id, b"raw", "", Category::Personal, false)
            .unwrap();
        store
            .set_sync_state(&SyncState {
                uidvalidity: 7,
                last_uid: 9,
                modseq: 11,
            })
            .unwrap();
        store.set_setting("gatekeeper", "1").unwrap();

        store.reset().unwrap();

        assert!(smart(&store, NOW).is_empty());
        assert_eq!(store.raw(id).unwrap(), None);
        assert_eq!(store.sync_state().unwrap(), SyncState::default());
        assert_eq!(store.setting("gatekeeper").unwrap(), Some("1".into()));
    }

    #[test]
    fn raw_labels_flags_thread_and_uids_round_trip() {
        let store = Store::open_in_memory().unwrap();
        let id = store
            .upsert_message(&msg(1, 5, 42, &["\\Inbox"], 100, "a"))
            .unwrap();
        store
            .set_body(id, b"hello", "", Category::Personal, false)
            .unwrap();
        assert_eq!(store.raw(id).unwrap(), Some(b"hello".to_vec()));
        assert_eq!(store.ids_to_uids(&[id]).unwrap(), vec![(id, 42)]);

        store.set_labels(1, &["\\Trash".to_string()]).unwrap();
        store.set_flags(1, &["\\Seen".to_string()]).unwrap();
        assert!(smart(&store, NOW).is_empty());
        assert_eq!(store.list(&View::Trash, NOW).unwrap().len(), 1);

        let rows = store.thread(5, Mailbox::All).unwrap();
        assert_eq!(rows.len(), 1);
        assert!(!rows[0].unread);
        assert_eq!(rows[0].to, vec!["me@example.com".to_string()]);
    }

    #[test]
    fn priority_thread_or_vip_goes_to_priority_section() {
        let store = Store::open_in_memory().unwrap();
        store
            .upsert_message(&msg(1, 1, 1, &["\\Inbox"], 100, "a"))
            .unwrap();
        store
            .upsert_message(&msg(2, 2, 2, &["\\Inbox"], 200, "boss"))
            .unwrap();
        store.set_thread_priority(1, true).unwrap();
        let mut row = store.sender("boss@example.com").unwrap();
        row.vip = true;
        store.set_sender("boss@example.com", &row).unwrap();

        let items = smart(&store, NOW);

        assert!(items.iter().all(|s| s.section == Some(Section::Priority)));
    }

    #[test]
    fn sender_card_reports_state() {
        let store = Store::open_in_memory().unwrap();
        let mut old = msg(1, 1, 1, &["\\Inbox"], 100, "news");
        old.category = Category::Notification;
        store.upsert_message(&old).unwrap();
        let card = store.sender_card("news@example.com").unwrap();
        assert_eq!(card.category, Category::Notification);
        assert!(!card.vip && !card.new_sender);

        let row = SenderRow {
            category_override: Some(Category::Newsletter),
            vip: true,
            ..SenderRow::default()
        };
        store.set_sender("news@example.com", &row).unwrap();
        let card = store.sender_card("NEWS@example.com").unwrap();
        assert_eq!(
            (card.category, card.vip, card.new_sender),
            (Category::Newsletter, true, false)
        );

        let unknown = store.sender_card("nobody@example.com").unwrap();
        assert_eq!(
            (unknown.category, unknown.vip, unknown.new_sender),
            (Category::Personal, false, false)
        );

        // Gatekeeper holds a sender whose first mail comes after it was turned on.
        store.set_gatekeeper(true, 150).unwrap();
        store
            .upsert_message(&msg(2, 2, 2, &["\\Inbox"], 200, "fresh"))
            .unwrap();
        assert!(store.sender_card("fresh@example.com").unwrap().new_sender);
        assert!(!store.sender_card("news@example.com").unwrap().new_sender);
    }

    #[test]
    fn wake_snoozes_returns_each_due_snooze_once() {
        let store = Store::open_in_memory().unwrap();
        let id = store
            .upsert_message(&msg(1, 1, 1, &["\\Inbox"], 100, "a"))
            .unwrap();
        store.set_snooze(id, Some(NOW + 60)).unwrap();
        assert!(store.wake_snoozes(NOW).unwrap().is_empty());
        store.set_flag(id, "\\Seen", true).unwrap();

        assert_eq!(store.wake_snoozes(NOW + 60).unwrap(), vec![id]);
        assert!(smart(&store, NOW + 60)[0].unread);
        assert!(store.wake_snoozes(NOW + 120).unwrap().is_empty());
    }

    #[test]
    fn thread_members_skip_trash() {
        let store = Store::open_in_memory().unwrap();
        let a = store
            .upsert_message(&msg(1, 7, 1, &["\\Inbox"], 100, "a"))
            .unwrap();
        let b = store
            .upsert_message(&msg(2, 7, 2, &["\\Inbox"], 200, "a"))
            .unwrap();
        let c = store
            .upsert_message(&msg(3, 7, 3, &["\\Trash"], 300, "a"))
            .unwrap();

        assert_eq!(store.thread_members(&[b]).unwrap(), vec![a, b]);
        assert_eq!(store.thread_ids(&[a, b]).unwrap(), vec![7]);
        assert!(!store.any_trashed(&[a, b]).unwrap());
        assert!(store.any_trashed(&[a, c]).unwrap());
    }

    #[test]
    fn done_view_leaves_out_sent_mail_with_other_labels() {
        let store = Store::open_in_memory().unwrap();
        store
            .upsert_message(&msg(1, 1, 1, &["\\Sent", "\\Important"], 100, "me"))
            .unwrap();
        store
            .upsert_message(&msg(2, 2, 2, &["\\Important"], 100, "b"))
            .unwrap();

        let done = store.list(&View::Done, NOW).unwrap();

        assert_eq!(done.len(), 1);
        assert_eq!(done[0].from_name, "b");
    }

    #[test]
    fn done_excludes_user_labeled_mail() {
        let store = Store::open_in_memory().unwrap();
        for (id, labels, from) in [
            (1, &["Blocked"][..], "blocked"),
            (2, &["Work/Clients", "\\Important"][..], "client"),
            (3, &["\\Important", "\\Starred"][..], "plain"),
            (4, &["[Imap]/Archive"][..], "imap"),
            (5, &["[Gmail]/Something"][..], "gmail"),
        ] {
            store
                .upsert_message(&msg(id, id, id as u32, labels, 100, from))
                .unwrap();
        }

        let mut done: Vec<String> = store
            .list(&View::Done, NOW)
            .unwrap()
            .into_iter()
            .map(|s| s.from_name)
            .collect();
        done.sort();

        assert_eq!(done, ["gmail", "imap", "plain"]);
    }

    #[test]
    fn label_view_lists_threads_with_label() {
        let store = Store::open_in_memory().unwrap();
        // Thread 1: two labeled messages, one in the inbox. Thread 2: labeled but trashed.
        store
            .upsert_message(&msg(1, 1, 1, &["Blocked"], 100, "a"))
            .unwrap();
        store
            .upsert_message(&msg(2, 1, 2, &["Blocked", "\\Inbox"], 200, "a"))
            .unwrap();
        store
            .upsert_message(&msg(3, 2, 3, &["Blocked", "\\Trash"], 300, "b"))
            .unwrap();
        store
            .upsert_message(&msg(4, 3, 4, &["Work/Clients"], 400, "c"))
            .unwrap();
        store.upsert_message(&msg(5, 4, 5, &[], 500, "d")).unwrap();

        let blocked = store.list(&View::Label("Blocked".into()), NOW).unwrap();
        let nested = store
            .list(&View::Label("Work/Clients".into()), NOW)
            .unwrap();

        assert_eq!(blocked.len(), 1);
        assert_eq!((blocked[0].thread_id, blocked[0].date), (1, 200));
        assert_eq!(blocked[0].thread_count, 2);
        assert_eq!(nested.len(), 1);
        assert_eq!(nested[0].from_name, "c");
        assert!(
            store
                .list(&View::Label("blocked".into()), NOW)
                .unwrap()
                .is_empty()
        );
    }

    #[test]
    fn labels_op_lists_user_labels_only() {
        let store = Store::open_in_memory().unwrap();
        let system = [
            "\\Inbox",
            "\\Sent",
            "\\Important",
            "\\Starred",
            "\\Draft",
            "\\Trash",
            "\\Junk",
            "\\All",
            "\\Flagged",
            "[Imap]/Archive",
            "[Gmail]/All Mail",
        ];
        store
            .upsert_message(&msg(1, 1, 1, &system, 100, "a"))
            .unwrap();
        store
            .upsert_message(&msg(2, 2, 2, &["Blocked", "Café"], 100, "b"))
            .unwrap();
        store
            .upsert_message(&msg(3, 2, 3, &["Blocked"], 200, "b"))
            .unwrap();
        store
            .upsert_message(&msg(
                4,
                3,
                4,
                &["Blocked", "Work/Clients", "archive"],
                300,
                "c",
            ))
            .unwrap();
        // Labels of trashed mail only are left out.
        store
            .upsert_message(&msg(5, 4, 5, &["Old", "\\Trash"], 300, "d"))
            .unwrap();

        let labels: Vec<(String, u32)> = store
            .labels()
            .unwrap()
            .into_iter()
            .map(|l| (l.name, l.count))
            .collect();

        assert_eq!(
            labels,
            [
                ("archive".to_string(), 1),
                ("Blocked".to_string(), 2),
                ("Café".to_string(), 1),
                ("Work/Clients".to_string(), 1),
            ]
        );
    }

    #[test]
    fn prune_keeps_window_inbox_pinned_snoozed_and_trash() {
        let store = Store::open_in_memory().unwrap();
        let mut ids = vec![];
        for uid in 1..=8 {
            let mut m = msg(uid as u64, uid as u64, uid, &[], 100, "a");
            m.raw = Some(b"raw".to_vec());
            ids.push(store.upsert_message(&m).unwrap());
        }
        store.set_label(ids[0], "\\Inbox", true).unwrap();
        store.set_flag(ids[1], "\\Flagged", true).unwrap();
        store.set_snooze(ids[2], Some(NOW + 60)).unwrap();
        store.set_trashed(ids[3], NOW).unwrap();
        // A snooze that ended does not keep the message.
        store.set_snooze(ids[4], Some(NOW - 60)).unwrap();

        // Keeps the newest 2 by UID, and the newest 1 with its body.
        let removed = store.prune(2, 1, NOW).unwrap();

        assert_eq!(removed, 2);
        let left: Vec<MessageId> = ids
            .iter()
            .copied()
            .filter(|&id| !store.ids_to_uids(&[id]).unwrap().is_empty())
            .collect();
        assert_eq!(left, [ids[0], ids[1], ids[2], ids[3], ids[6], ids[7]]);
        let with_body: Vec<MessageId> = left
            .iter()
            .copied()
            .filter(|&id| store.raw(id).unwrap().is_some())
            .collect();
        assert_eq!(with_body, [ids[7]]);
    }

    #[test]
    fn prune_keeps_whole_threads_that_must_stay() {
        let store = Store::open_in_memory().unwrap();
        let inbox = store
            .upsert_message(&msg(1, 7, 1, &["\\Inbox"], 100, "a"))
            .unwrap();
        let reply = store
            .upsert_message(&msg(2, 7, 2, &["\\Sent"], 200, "me"))
            .unwrap();
        let old = store.upsert_message(&msg(3, 8, 3, &[], 300, "b")).unwrap();
        for uid in 4..=5 {
            store
                .upsert_message(&msg(uid as u64, uid as u64, uid, &[], 400, "c"))
                .unwrap();
        }

        assert_eq!(store.prune(2, 2, NOW).unwrap(), 1);

        assert_eq!(store.ids_to_uids(&[inbox, reply]).unwrap().len(), 2);
        assert!(store.ids_to_uids(&[old]).unwrap().is_empty());
    }

    #[test]
    fn pending_changes_round_trip_in_order() {
        let store = Store::open_in_memory().unwrap();
        assert_eq!(store.first_pending(NOW).unwrap(), None);
        store.push_pending(&[3, 4], "archive", None, 0).unwrap();
        store
            .push_pending(&[], "archive_from", Some("a@example.com"), 0)
            .unwrap();

        let first = store.first_pending(NOW).unwrap().unwrap();
        assert_eq!(
            (first.uids.as_slice(), first.action.as_str(), first.address),
            (&[3, 4][..], "archive", None)
        );
        store.delete_pending(first.id).unwrap();
        let second = store.first_pending(NOW).unwrap().unwrap();
        assert_eq!(second.address.as_deref(), Some("a@example.com"));
        store.delete_pending(second.id).unwrap();
        assert_eq!(store.first_pending(NOW).unwrap(), None);
    }

    #[test]
    fn pending_change_waits_until_due_and_keeps_the_order() {
        let store = Store::open_in_memory().unwrap();
        let later = store.push_pending(&[1], "archive", None, NOW + 5).unwrap();
        store.push_pending(&[2], "mark_read", None, 0).unwrap();

        assert_eq!(store.first_pending(NOW).unwrap(), None);
        assert_eq!(store.next_due().unwrap(), Some(NOW + 5));
        assert_eq!(store.first_pending(NOW + 5).unwrap().unwrap().id, later);

        store.make_all_due().unwrap();
        assert_eq!(store.first_pending(NOW).unwrap().unwrap().id, later);
    }

    #[test]
    fn version_1_store_gets_the_pending_table() {
        let conn = Connection::open_in_memory().unwrap();
        conn.execute_batch(
            "PRAGMA user_version = 1;
             CREATE TABLE settings (key TEXT PRIMARY KEY, value TEXT NOT NULL);
             INSERT INTO settings VALUES ('account', 'me@example.com');",
        )
        .unwrap();

        let store = Store::init(conn).unwrap();

        let version: i64 = store
            .conn
            .query_row("PRAGMA user_version", [], |r| r.get(0))
            .unwrap();
        assert_eq!(version, SCHEMA_VERSION);
        assert_eq!(
            store.setting("account").unwrap().as_deref(),
            Some("me@example.com")
        );
        store.push_pending(&[1], "archive", None, 0).unwrap();
    }

    #[test]
    fn version_2_store_gets_the_mailbox_column() {
        let conn = Connection::open_in_memory().unwrap();
        conn.execute_batch(
            "PRAGMA user_version = 2;
             CREATE TABLE messages (id INTEGER PRIMARY KEY, gm_msgid INTEGER NOT NULL UNIQUE,
                 gm_thrid INTEGER NOT NULL, uid INTEGER NOT NULL, date INTEGER NOT NULL,
                 from_name TEXT NOT NULL, from_address TEXT NOT NULL, to_json TEXT NOT NULL,
                 cc_json TEXT NOT NULL, subject TEXT NOT NULL, message_id_header TEXT,
                 refs_json TEXT NOT NULL, snippet TEXT NOT NULL, category TEXT NOT NULL,
                 has_attachments INTEGER NOT NULL, raw BLOB, snoozed_until INTEGER, trashed_at INTEGER);
             INSERT INTO messages VALUES (1, 7, 7, 3, 100, 'Ann', 'ann@example.com', '[]', '[]', 'Hi',
                 NULL, '[]', '', 'personal', 0, NULL, NULL, NULL);
             CREATE TABLE pending (id INTEGER PRIMARY KEY, uids_json TEXT NOT NULL, action TEXT NOT NULL,
                 address TEXT);
             INSERT INTO pending VALUES (1, '[3]', 'archive', NULL);",
        )
        .unwrap();

        let store = Store::init(conn).unwrap();

        assert_eq!(store.uids().unwrap(), [3]);
        assert_eq!(store.list(&View::Done, NOW).unwrap().len(), 1);
        assert!(store.list(&View::Spam, NOW).unwrap().is_empty());
        let first = store.first_pending(NOW).unwrap().unwrap();
        assert_eq!((first.uids, first.msgids), (vec![3], vec![]));
    }

    #[test]
    fn undo_puts_back_only_the_fields_of_the_action() {
        let store = Store::open_in_memory().unwrap();
        let id = store
            .upsert_message(&msg(1, 1, 1, &["\\Inbox"], 100, "a"))
            .unwrap();
        let mut snapshot = store
            .capture(&[id], &[Field::Label("\\Inbox")], &[], &[])
            .unwrap();
        store.set_label(id, "\\Inbox", false).unwrap();
        snapshot
            .pending
            .push(store.push_pending(&[1], "archive", None, NOW + 5).unwrap());
        // A sync brings a read mark and a label from another client.
        store.set_flags(1, &["\\Seen".into()]).unwrap();
        store.set_label(id, "Work", true).unwrap();

        store.undo(&snapshot, NOW).unwrap();

        let row = &store.list(&View::Smart, NOW).unwrap()[0];
        assert!(!row.unread);
        assert_eq!(
            store.list(&View::Label("Work".into()), NOW).unwrap().len(),
            1
        );
        assert_eq!(store.next_due().unwrap(), None);
    }

    #[test]
    fn taken_change_can_not_be_undone() {
        let store = Store::open_in_memory().unwrap();
        let id = store
            .upsert_message(&msg(1, 1, 1, &["\\Inbox"], 100, "a"))
            .unwrap();
        let mut snapshot = store
            .capture(&[id], &[Field::Label("\\Inbox")], &[], &[])
            .unwrap();
        store.set_label(id, "\\Inbox", false).unwrap();
        snapshot
            .pending
            .push(store.push_pending(&[1], "archive", None, NOW - 1).unwrap());

        // The flush takes the row. Its due time becomes 0, so a clock that goes back changes nothing.
        assert!(store.first_pending(NOW).unwrap().is_some());
        assert_eq!(store.next_due().unwrap(), Some(0));
        assert!(matches!(
            store.undo(&snapshot, -10),
            Err(crate::model::Error::Gone(_))
        ));
        assert!(store.list(&View::Smart, NOW).unwrap().is_empty());
    }

    #[test]
    fn version_3_store_gets_the_due_time() {
        let conn = Connection::open_in_memory().unwrap();
        conn.execute_batch(
            "PRAGMA user_version = 3;
             CREATE TABLE pending (id INTEGER PRIMARY KEY, uids_json TEXT NOT NULL, action TEXT NOT NULL,
                 address TEXT, msgids_json TEXT NOT NULL DEFAULT '[]', attempts INTEGER NOT NULL DEFAULT 0);
             INSERT INTO pending (id, uids_json, action) VALUES (1, '[3]', 'archive');",
        )
        .unwrap();

        let store = Store::init(conn).unwrap();

        let version: i64 = store
            .conn
            .query_row("PRAGMA user_version", [], |r| r.get(0))
            .unwrap();
        assert_eq!(version, SCHEMA_VERSION);
        // A change from an older version is due at once.
        assert_eq!(store.next_due().unwrap(), Some(0));
        assert_eq!(store.first_pending(NOW).unwrap().unwrap().uids, [3]);
    }

    #[test]
    fn label_view_row_tells_if_thread_is_in_inbox() {
        let store = Store::open_in_memory().unwrap();
        store
            .upsert_message(&msg(1, 1, 1, &["\\Inbox", "Work"], 100, "a"))
            .unwrap();
        store
            .upsert_message(&msg(2, 2, 2, &["Work"], 100, "b"))
            .unwrap();

        let rows = store.list(&View::Label("Work".into()), NOW).unwrap();

        let in_inbox: Vec<(String, bool)> = rows
            .into_iter()
            .map(|s| (s.from_name, s.in_inbox))
            .collect();
        assert!(in_inbox.contains(&("a".into(), true)));
        assert!(in_inbox.contains(&("b".into(), false)));
    }

    #[test]
    fn spam_rows_move_between_mailboxes() {
        let store = Store::open_in_memory().unwrap();
        let ham = store
            .upsert_message(&msg(1, 1, 5, &["\\Inbox"], 100, "a"))
            .unwrap();
        store
            .upsert_in(&msg(2, 2, 5, &[], 100, "b"), Mailbox::Spam)
            .unwrap();
        assert_eq!(store.uids().unwrap(), [5]);
        assert_eq!(store.spam_uids().unwrap(), [5]);
        assert_eq!(store.ids_to_uids(&[ham]).unwrap(), [(ham, 5)]);

        let moved = store.move_mailbox(&[ham], Mailbox::Spam).unwrap();

        assert_eq!(moved, [1]);
        assert!(store.list(&View::Smart, NOW).unwrap().is_empty());
        assert_eq!(store.list(&View::Spam, NOW).unwrap().len(), 2);
        assert!(store.any_spam(&[ham]).unwrap());
        assert!(store.ids_to_uids(&[ham]).unwrap().is_empty());
        // The UID in Spam is not known yet, so the sync does not see the row as a stored spam UID.
        assert_eq!(store.spam_uids().unwrap(), [5]);
        store.set_location(1, Mailbox::All, 9).unwrap();
        assert_eq!(store.ids_to_uids(&[ham]).unwrap(), [(ham, 9)]);
    }

    #[test]
    fn snoozed_mail_reported_then_not_spam_is_in_the_inbox() {
        let store = Store::open_in_memory().unwrap();
        let id = store
            .upsert_message(&msg(1, 1, 1, &["\\Inbox"], 100, "a"))
            .unwrap();
        store.set_snooze(id, Some(NOW + 600)).unwrap();

        store.move_mailbox(&[id], Mailbox::Spam).unwrap();
        store.move_mailbox(&[id], Mailbox::All).unwrap();

        assert_eq!(smart(&store, NOW).len(), 1);
        assert!(store.list(&View::Snoozed, NOW).unwrap().is_empty());
    }

    #[test]
    fn remove_missing_keeps_rows_without_uid() {
        let store = Store::open_in_memory().unwrap();
        let id = store
            .upsert_message(&msg(1, 1, 1, &["\\Inbox"], 100, "a"))
            .unwrap();
        store.forget_uids(&[1]).unwrap();

        assert_eq!(store.remove_missing(&[], MessageId::MAX, NOW).unwrap(), 0);
        assert_eq!(store.lost_msgids().unwrap().len(), 1);
        assert!(store.location(id).unwrap().is_some());
    }

    #[test]
    fn store_of_a_newer_version_is_refused() {
        let conn = Connection::open_in_memory().unwrap();
        conn.execute_batch("PRAGMA user_version = 6;").unwrap();

        assert!(matches!(
            Store::init(conn),
            Err(crate::model::Error::Storage(_))
        ));
    }

    #[test]
    fn settings_round_trip() {
        let store = Store::open_in_memory().unwrap();
        assert_eq!(store.setting("k").unwrap(), None);
        store.set_setting("k", "v").unwrap();
        store.set_setting("k", "w").unwrap();
        assert_eq!(store.setting("k").unwrap(), Some("w".into()));
    }

    #[test]
    fn prune_keeps_rows_without_uid() {
        let store = Store::open_in_memory().unwrap();
        // Archived mail outside every keep rule. UID 0 marks a message that moved.
        store
            .upsert_message(&msg(1, 1, 0, &[], 100, "alice"))
            .unwrap();
        store
            .upsert_message(&msg(2, 2, 5, &[], 200, "bob"))
            .unwrap();
        let mut moved = msg(3, 3, 0, &[], 300, "carol");
        moved.raw = Some(b"body".to_vec());
        let moved = store.upsert_message(&moved).unwrap();

        assert_eq!(store.prune(0, 0, NOW).unwrap(), 1);

        assert!(store.has_message(1).unwrap());
        assert!(!store.has_message(2).unwrap());
        assert_eq!(store.raw(moved).unwrap(), Some(b"body".to_vec()));
    }

    /// The newest message of a thread that the user sent, Gmail's copy or an outbox row, is the preview of
    /// the row, with `from_me`. The row keeps the id, the sender and the time of the inbox message, so actions, the
    /// avatar and the place in the list stay (Reply order).
    #[test]
    fn own_reply_is_the_row_preview() {
        let store = Store::open_in_memory().unwrap();
        store
            .upsert_message(&msg(1, 1, 1, &["\\Inbox"], 100, "alice"))
            .unwrap();
        let outbox = -1i64 as u64;
        let mut reply = msg(outbox, 1, 0, &["\\Sent"], 200, "me");
        reply.snippet = "Sounds good".into();
        store.upsert_message(&reply).unwrap();

        let rows = smart(&store, NOW);
        assert_eq!(rows.len(), 1);
        assert_eq!(
            (rows[0].snippet.as_str(), rows[0].date, rows[0].from_me),
            ("Sounds good", 100, true)
        );
        assert_eq!(rows[0].from_address, "alice@example.com");
        assert_eq!(store.gm_msgid(rows[0].id).unwrap(), Some(1));

        // A newer message from Alice is the preview again.
        store
            .upsert_message(&msg(3, 1, 3, &["\\Inbox"], 300, "alice"))
            .unwrap();
        let rows = smart(&store, NOW);
        assert!(!rows[0].from_me);
        assert_eq!((rows[0].snippet.as_str(), rows[0].date), ("Snippet 3", 300));
    }

    /// Reply order: a reply of the user never moves its thread up, also when Gmail gives the reply `\Inbox`. The row
    /// and its time are the newest mail that is not the user's. A thread of only the user's mail keeps its newest.
    /// Sent orders by the reply.
    #[test]
    fn own_reply_does_not_move_the_thread_up() {
        let store = Store::open_in_memory().unwrap();
        store
            .upsert_message(&msg(1, 1, 1, &["\\Inbox"], 100, "alice"))
            .unwrap();
        store
            .upsert_message(&msg(2, 2, 2, &["\\Inbox"], 200, "bob"))
            .unwrap();
        store
            .upsert_message(&msg(3, 1, 3, &["\\Inbox", "\\Sent"], 300, "me"))
            .unwrap();
        store
            .upsert_message(&msg(4, 4, 4, &["\\Inbox", "\\Sent"], 150, "me"))
            .unwrap();

        let rows = smart(&store, NOW);
        let order: Vec<(i64, i64, bool)> = rows
            .iter()
            .map(|r| (r.thread_id, r.date, r.from_me))
            .collect();
        assert_eq!(order, [(2, 200, false), (4, 150, true), (1, 100, true)]);
        assert_eq!(rows[2].from_address, "alice@example.com");
        assert_eq!(rows[2].snippet, "Snippet 3");

        let sent: Vec<(i64, i64)> = store
            .list(&View::Sent, NOW)
            .unwrap()
            .iter()
            .map(|r| (r.thread_id, r.date))
            .collect();
        assert_eq!(sent, [(1, 300), (4, 150)]);
    }

    /// Review fix: a reply the user deleted is not the preview, and mail to yourself says "Me".
    #[test]
    fn trashed_reply_is_no_preview_and_own_mail_is_from_me() {
        let store = Store::open_in_memory().unwrap();
        store
            .upsert_message(&msg(1, 1, 1, &["\\Inbox"], 100, "alice"))
            .unwrap();
        store
            .upsert_message(&msg(2, 1, 2, &["\\Sent", "\\Trash"], 200, "me"))
            .unwrap();
        let rows = smart(&store, NOW);
        assert!(!rows[0].from_me);
        assert_eq!((rows[0].snippet.as_str(), rows[0].date), ("Snippet 1", 100));

        store
            .upsert_message(&msg(3, 3, 3, &["\\Inbox", "\\Sent"], 300, "me"))
            .unwrap();
        let own = smart(&store, NOW)
            .into_iter()
            .find(|row| row.date == 300)
            .unwrap();
        assert!(own.from_me);
    }

    /// The Sent view keeps its own rows: the newest sent message is the matching one.
    #[test]
    fn sent_view_row_is_not_from_me_twice() {
        let store = Store::open_in_memory().unwrap();
        store
            .upsert_message(&msg(1, 1, 1, &["\\Sent"], 100, "me"))
            .unwrap();
        let rows = store.list(&View::Sent, NOW).unwrap();
        assert_eq!(rows.len(), 1);
        assert!(!rows[0].from_me);
    }

    /// The drafts of a thread are those in its Gmail thread and those whose References name one of its
    /// messages. A draft in Trash and a draft of another thread are left out.
    #[test]
    fn thread_drafts_lists_the_drafts_of_the_thread() {
        let store = with_drafts();
        store
            .conn
            .execute(
                "UPDATE messages SET message_id_header = 'a1@example.com' WHERE gm_msgid = 1",
                [],
            )
            .unwrap();
        let mut linked = msg(4, 9, 4, &["\\Draft"], 400, "me");
        linked.references = vec!["a1@example.com".into()];
        linked.to = vec!["alice@example.com".into()];
        store.upsert_message(&linked).unwrap();
        store
            .upsert_message(&msg(5, 1, 5, &["\\Draft", "\\Trash"], 500, "me"))
            .unwrap();

        let drafts = store.thread_drafts(1).unwrap();
        let ids: Vec<u64> = drafts.iter().map(|d| d.gm_msgid).collect();
        assert_eq!(ids, [2, 4]);
        assert_eq!(drafts[0].to, ["alice"]);
        // The messages of the thread stay without the drafts.
        assert_eq!(store.thread(1, Mailbox::All).unwrap().len(), 1);
    }

    /// A thread row knows its stored Message-ID without the body.
    #[test]
    fn thread_rows_carry_the_stored_message_id() {
        let store = Store::open_in_memory().unwrap();
        let mut m = msg(1, 1, 1, &["\\Inbox"], 100, "alice");
        m.message_id_header = Some("a1@example.com".into());
        store.upsert_message(&m).unwrap();
        let rows = store.thread(1, Mailbox::All).unwrap();
        assert_eq!(rows[0].message_id.as_deref(), Some("a1@example.com"));
    }
}
