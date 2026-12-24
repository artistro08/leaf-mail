//! The service behind the C ABI: the accounts, the merged lists and the open render documents.

use crate::account::{self, Account, DB_FILE, DELETED, Env, Undo};
use crate::compose::ComposeKind;
use crate::creds::{CLIENT_SECRET, CLIENT_SERVICE, Creds, CredsKind, GOOGLE_SERVICE};
use crate::imap::Imap;
use crate::mime;
use crate::model::{Category, Error, Label, MessageId, Result, Section, ServerConfig, View};
use crate::oauth::{OAuthClient, Pending};
use crate::pdf;
use crate::people::{self, Google};
use crate::photos::Photos;
use crate::print;
use crate::render::{Frame, Quote, RenderedDoc, Renderer, SelectMode, prepare};
use crate::signatures;
use crate::store::{ContactMatch, list_order};
use serde::{Deserialize, Serialize};
use serde_json::{Value, json};
use std::collections::{BTreeMap, HashMap};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicU32, AtomicU64, Ordering};
use std::sync::mpsc::{RecvTimeoutError, Sender, channel};
use std::sync::{Arc, Mutex, MutexGuard};
use std::thread;
use std::time::{Duration, Instant};

/// Default time between two syncs, in seconds. IMAP IDLE brings changes sooner; the poll is the fallback.
const POLL_SECS: u64 = 60;

fn default_poll() -> u64 {
    POLL_SECS
}

fn default_idle() -> bool {
    true
}

/// Default time between two contacts syncs, in seconds: one day.
fn default_contacts_sync() -> u64 {
    24 * 60 * 60
}

/// Longest time between two checks of the contacts sync times.
const CONTACTS_CHECK: Duration = Duration::from_secs(300);

/// Most contact suggestions of `contacts_search`.
const SUGGESTIONS: usize = 10;

/// Folder of the photo cache in the data folder.
const PHOTOS: &str = "photos";

/// Folder of the accounts in the data folder. Account `n` has the folder `accounts/<n>`.
const ACCOUNTS: &str = "accounts";

/// File of the app settings in the data folder.
const APP_FILE: &str = "app.json";

/// App settings that belong to no account: the file `app.json` of the data folder, such as
/// `{"google_client_id": "...", "notifications": false}`. The client secret is in Credential Manager.
pub(crate) struct AppFile {
    path: PathBuf,
    values: Mutex<Value>,
}

/// The switches of the app that `app.json` keeps, with their defaults.
const APP_SWITCHES: [(&str, bool); 7] = [
    ("run_in_background", true),
    ("start_with_windows", false),
    ("show_tray_icon", true),
    ("notifications", true),
    ("dark_mail", true),
    ("copy_codes", true),
    ("minimize_old_emails", true),
];

impl AppFile {
    /// Reads the file. A missing or bad file gives empty settings.
    fn open(path: PathBuf) -> AppFile {
        let stored: Value = std::fs::read(&path)
            .ok()
            .and_then(|bytes| serde_json::from_slice(&bytes).ok())
            .filter(Value::is_object)
            .unwrap_or_else(|| json!({}));
        AppFile {
            values: Mutex::new(stored),
            path,
        }
    }

    /// Gives the Google client ID, or an empty text.
    pub(crate) fn client_id(&self) -> String {
        lock(&self.values)["google_client_id"]
            .as_str()
            .unwrap_or_default()
            .to_owned()
    }

    /// Saves the Google client ID. An empty text deletes it.
    fn set_client_id(&self, id: &str) -> Result<()> {
        self.set(&[("google_client_id", json!(id))])
    }

    /// Gives the Undo Send Timer in seconds: one of `UNDO_SEND_SECS`, 5 when it is not stored.
    pub(crate) fn undo_send_secs(&self) -> u64 {
        lock(&self.values)["undo_send_secs"]
            .as_u64()
            .filter(|secs| UNDO_SEND_SECS.contains(secs))
            .unwrap_or(UNDO_SEND_SECS[0])
    }

    /// Gives "Send emails by default from": `last_used` (the default) or the address of an account.
    fn default_from(&self) -> String {
        lock(&self.values)["default_from"]
            .as_str()
            .unwrap_or(LAST_USED)
            .to_owned()
    }

    /// Gives the address of the account of the last send from Leaf Mail, or an empty text.
    fn last_from(&self) -> String {
        lock(&self.values)["last_from"]
            .as_str()
            .unwrap_or_default()
            .to_owned()
    }

    /// Keeps the address of the account of the last send, for "Last used".
    pub(crate) fn set_last_from(&self, email: &str) -> Result<()> {
        self.set(&[("last_from", json!(email))])
    }

    /// Gives how often each emoji was sent as a reaction (`reaction_counts`), for the most used first.
    fn reaction_counts(&self) -> Value {
        match &lock(&self.values)["reaction_counts"] {
            Value::Object(counts) => Value::Object(counts.clone()),
            _ => json!({}),
        }
    }

    /// Counts one more reaction with `emoji`.
    fn count_reaction(&self, emoji: &str) -> Result<()> {
        let mut counts = self.reaction_counts();
        let next = counts[emoji].as_u64().unwrap_or(0) + 1;
        counts[emoji] = json!(next);
        self.set(&[("reaction_counts", counts)])
    }

    /// Gives the switches of the app, each with its default when it is not stored.
    fn switches(&self) -> serde_json::Map<String, Value> {
        let values = lock(&self.values);
        APP_SWITCHES
            .iter()
            .map(|&(key, default)| {
                (
                    key.to_owned(),
                    json!(values[key].as_bool().unwrap_or(default)),
                )
            })
            .collect()
    }

    /// Saves values. The file is written through a `.tmp` file, and memory changes only after the write.
    fn set(&self, changes: &[(&str, Value)]) -> Result<()> {
        let mut values = lock(&self.values);
        let mut next = values.clone();
        for (key, value) in changes {
            next[*key] = value.clone();
        }
        let tmp = self.path.with_extension("tmp");
        std::fs::write(&tmp, next.to_string())
            .and_then(|()| std::fs::rename(&tmp, &self.path))
            .map_err(|e| Error::Storage(format!("cannot save the app settings: {e}")))?;
        *values = next;
        Ok(())
    }
}

/// The value of "Send emails by default from" that takes the account of the last send. It is the default.
const LAST_USED: &str = "last_used";

/// The values of the Undo Send Timer in seconds. The first one is the default.
const UNDO_SEND_SECS: [u64; 5] = [5, 10, 15, 30, 60];

/// The view modes of the app. The first one is the default.
const VIEW_MODES: [&str; 2] = ["split", "list"];

/// The widths of the list column of the split view that the app can store, in effective pixels, and the default.
const LIST_WIDTHS: std::ops::RangeInclusive<u32> = 362..=464;
const LIST_WIDTH: u32 = 362;

/// Default time that a server change of a user action waits, so the user can undo it.
const DEFER_SECS: u64 = 5;

fn default_undo_delay() -> u64 {
    DEFER_SECS * 1000
}

/// Part of the close bound that the sync threads get to send the waiting server changes. The rest is for the stop.
const CLOSE_FLUSH: Duration = Duration::from_millis(400);

/// The longest wait of a sign-out for the waiting sends of the account. SMTP can take a few seconds.
const SIGN_OUT_FLUSH: Duration = Duration::from_secs(10);

/// Locks a mutex. A panic in an earlier holder does not make the data unusable here, so the poison is ignored.
pub(crate) fn lock<T>(mutex: &Mutex<T>) -> MutexGuard<'_, T> {
    mutex
        .lock()
        .unwrap_or_else(std::sync::PoisonError::into_inner)
}

/// Settings that `mail_open` gets as JSON.
#[derive(Debug, Clone, Deserialize)]
pub struct Config {
    /// Data folder. It holds `accounts/<n>/mail.db` for each account.
    pub data_dir: PathBuf,
    /// True for no network: no sync thread, and `sign_in` does not verify the password.
    #[serde(default)]
    pub offline: bool,
    /// Where the app password is kept.
    pub credentials: CredsKind,
    /// Added to every Credential Manager service name as `.<namespace>`. Debug builds give `Debug`, so they never
    /// touch the secrets of the Release app. `None` keeps the Release names (`Mail`, `Mail.Google`, ...).
    #[serde(default)]
    pub credentials_namespace: Option<String>,
    /// IMAP server. `None` gives Gmail.
    #[serde(default)]
    pub imap: Option<ServerConfig>,
    /// SMTP server. `None` gives Gmail.
    #[serde(default)]
    pub smtp: Option<ServerConfig>,
    /// Time between two syncs, in seconds. The default is 60. Tests use less.
    #[serde(default = "default_poll")]
    pub sync_interval_secs: u64,
    /// True for one IMAP IDLE connection per account, so changes come within seconds. The default is true. Tests
    /// with a fake server turn it off, so the server sees only the commands of the sync.
    #[serde(default = "default_idle")]
    pub idle: bool,
    /// Time that a server change of a user action waits for an undo, in milliseconds. The default is 5,000.
    /// Tests use less.
    #[serde(default = "default_undo_delay")]
    pub undo_delay_ms: u64,
    /// Addresses of Google sign-in, the People API and the photo services. `None` gives the real services. In
    /// offline mode, `None` turns off the contacts and the photo lookups. Tests give a local fake server.
    #[serde(default)]
    pub google: Option<Endpoints>,
    /// Time between two contacts syncs, in seconds. The default is one day. Tests use less.
    #[serde(default = "default_contacts_sync")]
    pub contacts_sync_secs: u64,
    /// The URL scheme that brings the app forward, for example `leaf-mail`. The page after the Google sign-in
    /// opens `<scheme>:`. `None` gives a page without the link.
    #[serde(default)]
    pub app_scheme: Option<String>,
    /// Time that a send waits for its undo, in milliseconds, in place of the Undo Send Timer. Only tests set it.
    #[cfg(feature = "test-fixtures")]
    #[serde(default)]
    pub send_hold_ms: Option<u64>,
    /// Time that the `thread` and `render_open` replies wait, in milliseconds, so a test sees the loading rings.
    #[cfg(feature = "test-fixtures")]
    #[serde(default)]
    pub open_delay_ms: Option<u64>,
}

/// Addresses of Google sign-in, the People API and the photo services. Each field is a full URL.
#[derive(Debug, Clone, Deserialize)]
#[serde(default)]
pub struct Endpoints {
    /// Google sign-in page.
    pub auth: String,
    /// Google token endpoint.
    pub token: String,
    /// Google profile (OpenID Connect userinfo).
    pub userinfo: String,
    /// People API base, without the last slash.
    pub people: String,
    /// DNS over HTTPS, JSON API.
    pub dns: String,
    /// Gravatar image base. The SHA-256 of the address follows it.
    pub gravatar: String,
    /// Site icon base. `/<domain>.ico` follows it.
    pub icons: String,
    /// Google token revocation endpoint.
    pub revoke: String,
    /// Gmail API base, without the last slash.
    pub gmail: String,
}

impl Default for Endpoints {
    fn default() -> Endpoints {
        Endpoints {
            auth: "https://accounts.google.com/o/oauth2/v2/auth".into(),
            token: "https://oauth2.googleapis.com/token".into(),
            userinfo: "https://openidconnect.googleapis.com/v1/userinfo".into(),
            people: "https://people.googleapis.com/v1".into(),
            dns: "https://dns.google/resolve".into(),
            gravatar: "https://gravatar.com/avatar".into(),
            icons: "https://icons.duckduckgo.com/ip3".into(),
            revoke: "https://oauth2.googleapis.com/revoke".into(),
            gmail: "https://gmail.googleapis.com/gmail/v1".into(),
        }
    }
}

/// Receives event JSON. The service calls it from the sync thread or from the thread of a call.
pub type EventSink = Arc<dyn Fn(&str) + Send + Sync>;

/// A request of `mail_call`. The `op` field selects the variant.
///
/// A request that targets mail has the number of its account. An unknown number gives a `not_found` error.
///
/// It has no `Debug`, because `sign_in` holds the app password.
#[derive(Deserialize)]
#[serde(tag = "op", rename_all = "snake_case")]
pub enum Request {
    /// Gives the accounts with their sync state.
    Accounts,
    /// Verifies and saves the login, then starts the sync. A new address adds an account. The address of
    /// an account replaces its password and keeps its mail.
    SignIn {
        /// Gmail address.
        email: String,
        /// App password. Spaces are removed.
        app_password: String,
    },
    /// Deletes the password and the folder of one account.
    SignOut {
        /// Account number.
        account: u32,
    },
    /// Starts a sync at once.
    SyncNow {
        /// Account number. `None` syncs all accounts.
        #[serde(default)]
        account: Option<u32>,
    },
    /// Lists one row per thread.
    List {
        /// The list to show.
        view: View,
        /// Account number. `None` merges all accounts, newest first.
        #[serde(default)]
        account: Option<u32>,
    },
    /// Lists the Gmail user labels with their thread counts.
    Labels {
        /// Account number. `None` merges the labels of all accounts by name.
        #[serde(default)]
        account: Option<u32>,
    },
    /// Gives the messages of a thread and marks them read: `{"messages", "drafts"}`. `drafts` are the Gmail drafts of
    /// the thread, `[{"account", "id", "draft_id", "to", "date"}]`.
    Thread {
        /// Account number.
        account: u32,
        /// Gmail thread id.
        thread_id: i64,
        /// The list row. Its folder, All Mail or Spam, picks the messages. Without it, All Mail.
        #[serde(default)]
        id: Option<MessageId>,
        /// Read without change: no `\\Seen`, no pending change, remote images blocked. For the Gatekeeper preview.
        #[serde(default)]
        peek: bool,
    },
    /// Changes messages. The reply is `{"undo": token}`.
    Action {
        /// Account number.
        account: u32,
        /// What to do.
        action: ActionKind,
        /// List row or message ids.
        ids: Vec<MessageId>,
        /// End of a snooze, in Unix seconds.
        #[serde(default)]
        until: Option<i64>,
    },
    /// Changes what the user decided about senders of one account. The reply is `{"undo": token}`, one token
    /// for all the addresses.
    Sender {
        /// Account number.
        account: u32,
        /// What to do.
        action: SenderAction,
        /// Sender address.
        #[serde(default)]
        address: Option<String>,
        /// More sender addresses, for example for "Accept all".
        #[serde(default)]
        addresses: Vec<String>,
        /// New category for `set_category`. `None` clears the override.
        #[serde(default)]
        category: Option<Category>,
    },
    /// Lists the blocked senders of one account, newest block first: `[{"address", "name", "blocked_at"}]`, with
    /// `blocked_at` in Unix seconds or null for a block from before v9.
    BlockedSenders {
        /// Account number.
        account: u32,
    },
    /// Gives what the contact card of a sender shows: `{"category", "vip", "new_sender"}`.
    SenderCard {
        /// Account number.
        account: u32,
        /// Sender address.
        address: String,
    },
    /// Moves threads to a Gmail label, as the Move of Gmail: adds the label and takes the threads out of the
    /// inbox. The reply is `{"undo": token}`.
    Move {
        /// Account number.
        account: u32,
        /// List row or message ids. Each stands for its thread.
        ids: Vec<MessageId>,
        /// The user label, such as `Work/Clients`.
        label: String,
    },
    /// Marks Done every thread of a Smart Inbox section. The reply is `{"undo": token}`, one token for all accounts.
    Sweep {
        /// Account number. `None` sweeps all accounts.
        #[serde(default)]
        account: Option<u32>,
        /// The section. `pinned` is refused.
        section: Section,
    },
    /// Takes back an action: puts back the rows and drops the server change that waits. Gives a `gone` error when
    /// the change went to the server or the token is unknown.
    Undo {
        /// Token from the reply of the action.
        token: u64,
    },
    /// Sets the color of an account.
    SetAccountColor {
        /// Account number.
        account: u32,
        /// Color number from 0 to 9.
        color: u32,
    },
    /// Gives the prefilled compose fields.
    Compose {
        /// Account number. It sends the message.
        account: u32,
        /// Kind of compose window.
        kind: ComposeKind,
        /// The message to answer or forward.
        #[serde(default)]
        id: Option<MessageId>,
    },
    /// Holds a message for the Undo Send Timer, then sends it. The reply is `{"undo": token, "hold_ms": n}`. After SMTP
    /// accepted it, the Gmail draft `draft_id` goes. A failed send gives the event `send_failed`.
    Send(SendRequest),
    /// Sends a Gmail emoji reaction to message `id`, held as a send. The reply is `{"undo": token, "hold_ms": n}`.
    React {
        /// Account number.
        account: u32,
        /// The message to react to.
        id: MessageId,
        /// One emoji.
        emoji: String,
    },
    /// Saves the compose fields as a Gmail draft, in place of the draft `draft_id`. The reply is `{"draft_id"}`.
    DraftSave(DraftSaveRequest),
    /// Deletes a Gmail draft, as Discard does.
    DraftDelete {
        /// Account number.
        account: u32,
        /// The Gmail id of the draft, as `draft_save` gave it.
        draft_id: String,
    },
    /// Gives the fields of a stored Gmail draft: `{kind, to, cc, bcc, subject, body, source_id?, draft_id}`.
    DraftOpen {
        /// Account number.
        account: u32,
        /// The row id of the draft in the Drafts view.
        id: MessageId,
    },
    /// Makes an offline send succeed without SMTP, or fail again with a network error, so UI tests can send.
    #[cfg(feature = "test-fixtures")]
    DebugSendOk {
        /// True for a send that succeeds.
        ok: bool,
    },
    /// Reads and changes the settings. They apply to all accounts.
    Settings {
        /// New Gatekeeper state.
        #[serde(default)]
        gatekeeper: Option<bool>,
        /// New layout of the app: `split` or `list`.
        #[serde(default)]
        view_mode: Option<String>,
        /// New use counts of the commands of the command bar, by command name. It replaces the stored map.
        #[serde(default)]
        command_use: Option<BTreeMap<String, u64>>,
        /// New width of the list column of the split view, from 362 to 464 effective pixels.
        #[serde(default)]
        list_width: Option<u32>,
        /// New Undo Send Timer in seconds: 5, 10, 15, 30 or 60. It is kept in `app.json`.
        #[serde(default)]
        undo_send_secs: Option<u64>,
        /// New "Send emails by default from": `last_used` or the address of an account. It is kept in `app.json`.
        #[serde(default)]
        default_from: Option<String>,
        /// New switches of the app: `run_in_background`, `start_with_windows`, `show_tray_icon`,
        /// `notifications`, `dark_mail`, `copy_codes` and `minimize_old_emails`. They are kept in `app.json`, so they also work with no account.
        #[serde(flatten)]
        switches: BTreeMap<String, bool>,
    },
    /// Writes an attachment to a file.
    SaveAttachment {
        /// Account number.
        account: u32,
        /// Message id.
        id: MessageId,
        /// Attachment index from `thread`.
        index: usize,
        /// Target file.
        path: PathBuf,
    },
    /// Writes messages of a conversation to a PDF file: a header block and the body of each, in light colors.
    SavePdf {
        /// Account number.
        account: u32,
        /// The title of the PDF: the subject of the conversation.
        title: String,
        /// The messages, oldest first.
        messages: Vec<PdfMessage>,
        /// Target file.
        path: PathBuf,
    },
    /// Prints messages of a conversation as `SavePdf` writes them, on the paper of the printer.
    Print {
        /// Account number.
        account: u32,
        /// The name of the print job: the subject of the conversation.
        title: String,
        /// The messages, oldest first.
        messages: Vec<PdfMessage>,
        /// The device context of the printer, which the app opened and closes.
        printer: print::Hdc,
        /// The pages to print, or none for all of them.
        pages: Vec<PageRange>,
        /// A file to print to in place of the printer, for tests.
        #[cfg(feature = "test-fixtures")]
        #[serde(default)]
        output: Option<PathBuf>,
    },
    /// Lays out a message for tiles, or a signature when `signature` is given.
    RenderOpen {
        /// Account number.
        #[serde(default)]
        account: u32,
        /// Message id.
        #[serde(default)]
        id: MessageId,
        /// The stored signature to show in place of a message.
        #[serde(default)]
        signature: Option<SignatureDoc>,
        /// Viewport width in DIPs, which are CSS px. The reply gives the content width, which can be more.
        width: f32,
        /// Device pixels per DIP.
        scale: f32,
        /// True to load remote images.
        show_images: bool,
        /// True to show dark colors. Mail that is already dark keeps its colors.
        #[serde(default)]
        dark: bool,
        /// False to hide the quoted history of a message. The reply tells whether it has one (`has_quote`).
        #[serde(default = "yes")]
        show_quote: bool,
        /// True when the app draws the document with the Direct2D presenter (`mail_d2d_*`): text then measures with
        /// DirectWrite, and the tiles draw no text.
        #[serde(default)]
        direct_write: bool,
    },
    /// Shows an open document with dark or original colors. Layout does not change.
    RenderSetDark {
        /// Document id.
        doc: u64,
        /// True for dark colors.
        dark: bool,
    },
    /// Lays out an open document again.
    RenderResize {
        /// Document id.
        doc: u64,
        /// Viewport width in DIPs, which are CSS px. The reply gives the content width, which can be more.
        width: f32,
        /// Device pixels per DIP.
        scale: f32,
    },
    /// Gives the link at a device point, and whether the point is over text.
    RenderHit {
        /// Document id.
        doc: u64,
        /// X in device pixels.
        x: f32,
        /// Y in device pixels, with the scroll.
        y: f32,
    },
    /// Gives the image at a device point as PNG, `{"png": base64}`, or null over no image.
    RenderImage {
        /// Document id.
        doc: u64,
        /// X in device pixels.
        x: f32,
        /// Y in device pixels, with the scroll.
        y: f32,
    },
    /// Turns on playing of the animated GIFs of a document and lists them: `{"images": [{key, rect, visible}]}`,
    /// rects as `[x, y, width, height]` in device pixels with the scroll. The tiles then leave them out.
    RenderAnimated {
        /// Document id.
        doc: u64,
    },
    /// Gives the encoded bytes of an animated GIF of `render_animated`: `{"data": base64}`, or null.
    RenderAnimationBytes {
        /// Document id.
        doc: u64,
        /// The key from `render_animated`.
        key: String,
    },
    /// Changes the text selection of a document at a device point. The reply is the new selection.
    RenderSelect {
        /// Document id.
        doc: u64,
        /// `start`, `extend`, `word`, `all` or `clear`.
        mode: SelectMode,
        /// X in device pixels.
        #[serde(default)]
        x: f32,
        /// Y in device pixels, with the scroll.
        #[serde(default)]
        y: f32,
    },
    /// Gives the selected text of a document.
    RenderSelectionText {
        /// Document id.
        doc: u64,
    },
    /// Closes a document.
    RenderClose {
        /// Document id.
        doc: u64,
    },
    /// Writes the demo mailboxes of two accounts.
    #[cfg(feature = "test-fixtures")]
    DebugSeed {
        /// Extra inbox threads and extra archived threads for the first account.
        #[serde(default)]
        extra: u32,
        /// Extra user labels for the first account, each on its own archived thread.
        #[serde(default)]
        labels: u32,
        /// The current time of the demo mail in Unix seconds, or none for the clock.
        #[serde(default)]
        now: Option<i64>,
        /// Extra Notifications threads for the first account.
        #[serde(default)]
        notifications: u32,
        /// Adds the reader threads of the first account: a long subject and two light HTML messages.
        #[serde(default)]
        reader: bool,
        /// Adds the roll-up threads of the first account: threads of one to four messages, some unread.
        #[serde(default)]
        rollup: bool,
        /// Adds the v7 mail of the first account: an XHTML mail.
        #[serde(default)]
        v7: bool,
        /// Adds the v8 mail of the first account: files and reactions.
        #[serde(default)]
        v8: bool,
    },
    /// Adds new mail to the first demo account and sends its `new_mail` event, as a sync does: one message
    /// in Carol's thread for a count of 1, else that many new threads from distinct senders.
    #[cfg(feature = "test-fixtures")]
    DebugNewMail {
        /// The time of the new mail in Unix seconds, or none for the clock.
        #[serde(default)]
        now: Option<i64>,
        /// The number of new messages. None gives 1.
        #[serde(default)]
        count: Option<u32>,
        /// True for one new message with the one-time code 482913 in place of the others.
        #[serde(default)]
        code: bool,
        /// True to leave the senders of the new threads new, so they go to the Gatekeeper strip.
        #[serde(default)]
        new_senders: bool,
        /// One new message of this shape in place of the others (see `fixtures::kind_mail`), for the notification
        /// tests.
        #[serde(default)]
        kind: Option<String>,
        /// True to send the event as the first sync after the start does.
        #[serde(default)]
        launch: bool,
    },
    /// Marks a thread read as a sync does after the user read it in another client, and sends the
    /// `mail_cleared` event of that sync.
    #[cfg(feature = "test-fixtures")]
    DebugReadElsewhere {
        /// Account number.
        account: u32,
        /// Thread id.
        thread_id: i64,
    },
    /// Sets a sync auth error on one account, as a refused login does. The account sends its error event.
    #[cfg(feature = "test-fixtures")]
    DebugAuthError {
        /// Account number.
        account: u32,
    },
    /// Sends an event of one account, such as `sync_status` with the state `idle`, as the account does.
    #[cfg(feature = "test-fixtures")]
    DebugEvent {
        /// Account number.
        account: u32,
        /// The event name, such as `sync_status` or `photo`.
        event: String,
        /// The state of the event, or none.
        #[serde(default)]
        state: Option<String>,
    },
    /// Saves the Google OAuth client of the app: the ID in `app.json`, the secret in Credential Manager. Two empty
    /// values delete it. A change puts every OAuth account in the `reconnect` state. The reply is
    /// `{"configured": bool, "client_id"}`.
    OauthConfig {
        /// Client ID.
        #[serde(default)]
        client_id: String,
        /// Client secret.
        #[serde(default)]
        client_secret: String,
    },
    /// Tells if the Google OAuth client is saved. The reply is `{"configured": bool, "client_id"}`.
    OauthConfigGet,
    /// Starts the Google sign-in for mail and contacts. The reply is `{"url"}`: the app opens it in the browser.
    /// The event `google_sign_in` tells the result. A new address adds an account. An address that is an account
    /// is refused, except an OAuth account in the `reconnect` state and the account that `account` names: a
    /// password account then switches to Google sign-in.
    GoogleSignIn {
        /// The account to sign in again or to switch to Google sign-in.
        #[serde(default)]
        account: Option<u32>,
    },
    /// Gives the signatures of an account: `{source: "gmail"|"local", state: "ok"|"needs_scope"|"error", items:
    /// [{send_as, name, default, text, html}]}`. `html` is the sanitized Gmail signature, or null for a local one.
    Signatures {
        /// Account number.
        account: u32,
    },
    /// Gets the Gmail signatures of a Google account again. The event `signatures_status` tells the result.
    SignaturesRefresh {
        /// Account number.
        account: u32,
    },
    /// Saves the plain-text signature of an app-password account.
    SetSignatureText {
        /// Account number.
        account: u32,
        /// The signature. Empty for none.
        text: String,
    },
    /// Gives the photo of an address: `{"path", "type": "bitmap"|"svg"}`, or `{}`. When the cache has no current
    /// entry, the reply adds `"pending": true`, and the event `photo` comes when the lookup ends.
    Photo {
        /// Account number.
        account: u32,
        /// Email address.
        email: String,
    },
    /// Gives up to 10 contacts and mail senders whose name or address matches: `[{"name", "email"}]`.
    ContactsSearch {
        /// Account number. `None` searches all accounts.
        #[serde(default)]
        account: Option<u32>,
        /// Start or part of a name or an address.
        query: String,
    },
    /// Panics, to test that panics do not cross the C ABI.
    #[cfg(feature = "test-fixtures")]
    DebugPanic,
    /// Tells if Credential Manager has a secret: `{"stored": bool}`. It never gives the secret.
    #[cfg(feature = "test-fixtures")]
    DebugCredential {
        /// Service name, for example `Mail` or `Mail.Google`.
        service: String,
        /// User name.
        user: String,
        /// A secret to save first.
        #[serde(default)]
        set: Option<String>,
    },
}

/// The default of a flag that is on unless a request says otherwise.
fn yes() -> bool {
    true
}

/// Pages of `print`, from 1. The last one prints too.
#[derive(Deserialize)]
pub struct PageRange {
    /// The first page.
    pub from: u32,
    /// The last page.
    pub to: u32,
}

/// One message of `save_pdf` or `print`.
#[derive(Deserialize)]
pub struct PdfMessage {
    /// Message id.
    pub id: MessageId,
    /// The header lines as the app shows them, such as "From: Ann <ann@example.com>".
    pub header: Vec<String>,
    /// True to show the remote images, as the reader shows them for this message.
    #[serde(default)]
    pub show_images: bool,
}

/// A signature to lay out with `render_open`.
#[derive(Deserialize)]
pub struct SignatureDoc {
    /// Account number.
    pub account: u32,
    /// The sendAs address, or `local`.
    pub send_as: String,
}

/// Fields of the `send` op. An unknown field is refused, so no signature HTML can come from the app.
#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub struct SendRequest {
    /// Account number. Its SMTP login sends the message, and its address is the sender.
    pub account: u32,
    /// Main recipients.
    #[serde(default)]
    pub to: Vec<String>,
    /// Copy recipients.
    #[serde(default)]
    pub cc: Vec<String>,
    /// Hidden recipients.
    #[serde(default)]
    pub bcc: Vec<String>,
    /// Subject line.
    #[serde(default)]
    pub subject: String,
    /// Plain text body.
    #[serde(default)]
    pub body: String,
    /// The HTML of `body` from the rich editor, or `None` for plain text. `body` stays the text part.
    #[serde(default)]
    pub html: Option<String>,
    /// The quote of a reply, as `compose` gave it.
    #[serde(default)]
    pub quote: String,
    /// True when the user expanded the quote into the body. A quote that was not expanded goes after the body.
    #[serde(default)]
    pub quote_shown: bool,
    /// The message this one answers.
    #[serde(default)]
    pub reply_to_id: Option<MessageId>,
    /// The message this one forwards.
    #[serde(default)]
    pub forward_id: Option<MessageId>,
    /// The attachments of `forward_id` that go with the message, by index. Empty for none.
    #[serde(default)]
    pub forward_attachments: Vec<usize>,
    /// The Gmail draft of this message, as `draft_save` gave it. It goes after SMTP accepted the message.
    #[serde(default)]
    pub draft_id: Option<String>,
    /// The `In-Reply-To` id of a reopened draft. Used when `reply_to_id` is not stored.
    #[serde(default)]
    pub in_reply_to: Option<String>,
    /// The `References` ids of a reopened draft.
    #[serde(default)]
    pub references: Vec<String>,
    /// The signature: a sendAs address, `local`, or `None` for no signature. The core takes its stored copy.
    #[serde(default)]
    pub signature: Option<String>,
    /// The emoji of a Gmail reaction, as `react` sets it.
    #[serde(default)]
    pub reaction: Option<String>,
}

/// Fields of the `draft_save` op: the compose fields as `send` takes them, and the draft that the save replaces. An
/// unknown field is refused.
#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub struct DraftSaveRequest {
    /// Account number. The draft goes to the Drafts folder of this account.
    pub account: u32,
    /// The draft that this save replaces, as the last save gave it. It goes after the new draft exists.
    #[serde(default)]
    pub draft_id: Option<String>,
    /// The kind of compose: `new`, `reply`, `reply_all` or `forward`. `reply_to_id` decides the thread headers.
    #[serde(default)]
    pub kind: Option<ComposeKind>,
    /// Main recipients. An address that is not valid yet is left out of the draft.
    #[serde(default)]
    pub to: Vec<String>,
    /// Copy recipients.
    #[serde(default)]
    pub cc: Vec<String>,
    /// Hidden recipients.
    #[serde(default)]
    pub bcc: Vec<String>,
    /// Subject line.
    #[serde(default)]
    pub subject: String,
    /// Plain text body.
    #[serde(default)]
    pub body: String,
    /// The HTML of `body` from the rich editor, or `None` for plain text. `body` stays the text part.
    #[serde(default)]
    pub html: Option<String>,
    /// The quote of a reply, as `compose` gave it.
    #[serde(default)]
    pub quote: String,
    /// True when the user expanded the quote into the body. A quote that was not expanded goes after the body.
    #[serde(default)]
    pub quote_shown: bool,
    /// The message this draft answers.
    #[serde(default)]
    pub reply_to_id: Option<MessageId>,
    /// The message this draft forwards.
    #[serde(default)]
    pub forward_id: Option<MessageId>,
    /// The attachments of `forward_id` that the draft keeps, by index. Empty for none.
    #[serde(default)]
    pub forward_attachments: Vec<usize>,
    /// The text of the address boxes that is not a valid address yet. `draft_open` gives it back.
    #[serde(default)]
    pub unfinished: Unfinished,
    /// The `In-Reply-To` id of the draft as `draft_open` gave it. Used when `reply_to_id` is not stored.
    #[serde(default)]
    pub in_reply_to: Option<String>,
    /// The `References` ids of the draft as `draft_open` gave it.
    #[serde(default)]
    pub references: Vec<String>,
    /// The signature: a sendAs address, `local`, or `None` for no signature. `draft_open` gives it back.
    #[serde(default)]
    pub signature: Option<String>,
}

/// Address text of a draft that is not a valid address yet, per box.
#[derive(Default, Deserialize, Serialize)]
pub struct Unfinished {
    /// Text of To.
    #[serde(default)]
    pub to: Vec<String>,
    /// Text of Cc.
    #[serde(default)]
    pub cc: Vec<String>,
    /// Text of Bcc.
    #[serde(default)]
    pub bcc: Vec<String>,
}

impl Unfinished {
    /// True when no box has unfinished text.
    pub fn is_empty(&self) -> bool {
        self.to.is_empty() && self.cc.is_empty() && self.bcc.is_empty()
    }
}

/// Actions of the `action` op.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum ActionKind {
    /// Removes the threads from the inbox.
    Archive,
    /// Puts the threads back in the inbox.
    MoveToInbox,
    /// Moves the threads to Trash.
    Trash,
    /// Marks the threads read.
    MarkRead,
    /// Marks the given messages unread.
    MarkUnread,
    /// Stars the given messages.
    Pin,
    /// Removes the stars of the threads.
    Unpin,
    /// Hides the threads until `until`.
    Snooze,
    /// Ends the snooze of the threads.
    Unsnooze,
    /// Marks the threads as priority.
    Priority,
    /// Clears the priority of the threads.
    Unpriority,
    /// Moves the threads from All Mail to the Gmail Spam folder.
    ReportSpam,
    /// Moves the threads from the Gmail Spam folder to the inbox.
    NotSpam,
}

/// Actions of the `sender` op.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum SenderAction {
    /// Lets the sender through Gatekeeper.
    Accept,
    /// Unblocks the sender: its mail comes back into the Smart Inbox, its counts and new mail.
    Unblock,
    /// Blocks the sender: the sender leaves New senders, the images of its mail stay off, and its mail leaves the Smart
    /// Inbox, its counts and new mail. The mail stays in Gmail, so search and the other views still find it.
    Block,
    /// Sets or clears the category override.
    SetCategory,
    /// Marks the sender as VIP.
    SetVip,
    /// Clears the VIP mark.
    ClearVip,
}

/// Starts the thread that syncs the Google contacts of each connected account once per `interval`. Dropping the
/// returned sender stops it.
fn start_contacts_sync(
    google: &Arc<Google>,
    accounts: &Arc<Mutex<BTreeMap<u32, Arc<Account>>>>,
    interval: Duration,
) -> Sender<()> {
    let (stop, stopped) = channel::<()>();
    let (google, accounts) = (google.clone(), accounts.clone());
    let _ = std::thread::Builder::new()
        .name("mail-contacts".into())
        .spawn(move || {
            while let Err(RecvTimeoutError::Timeout) =
                stopped.recv_timeout(interval.min(CONTACTS_CHECK))
            {
                let all: Vec<Arc<Account>> = lock(&accounts).values().cloned().collect();
                for account in all {
                    google.sync_if_due(&account);
                    google.signatures_if_due(&account, interval);
                }
            }
        });
    stop
}

/// Moves a v1 store from the data folder into `accounts/1`.
///
/// It runs before a connection opens the store, so the `-wal` file, which can hold committed rows, moves with
/// it. The store file moves last. After a crash, the store file is still in the data folder, and the next
/// start moves the files that are left. A store in `accounts/1` is never replaced.
fn migrate(data_dir: &Path) -> Result<()> {
    let target = data_dir.join(ACCOUNTS).join("1");
    if !data_dir.join(DB_FILE).is_file() || target.join(DB_FILE).exists() {
        return Ok(());
    }
    let moved = (|| {
        std::fs::create_dir_all(&target)?;
        for suffix in ["-wal", "-shm", ""] {
            let name = format!("{DB_FILE}{suffix}");
            let from = data_dir.join(&name);
            if from.exists() {
                std::fs::rename(from, target.join(name))?;
            }
        }
        Ok(())
    })();
    moved.map_err(|e: std::io::Error| Error::Storage(format!("cannot move the v1 store: {e}")))
}

/// Moves the Google settings of older versions: the refresh tokens of `Mail.GoogleContacts` to `Mail.Google`, and the
/// client ID from the settings of each account to `app.json`.
fn migrate_google(
    env: &Env,
    accounts: &BTreeMap<u32, Arc<Account>>,
    broken: &BTreeMap<u32, (String, String)>,
) -> Result<()> {
    let emails = accounts
        .values()
        .map(|a| a.email())
        .chain(broken.values().map(|(email, _)| email.as_str()));
    for email in emails.filter(|e| !e.is_empty()) {
        // A Credential Manager failure must not stop the app. The entry moves at the next start.
        let _ = env.creds.migrate_google(email);
    }
    for account in accounts.values() {
        let id = account.with_store(|s| s.setting(people::CLIENT_ID))?;
        let Some(id) = id.filter(|id| !id.is_empty()) else {
            continue;
        };
        if env.app.client_id().is_empty() {
            env.app.set_client_id(&id)?;
        }
        account.with_store(|s| s.set_setting(people::CLIENT_ID, ""))?;
    }
    Ok(())
}

/// True when two addresses are the same mailbox. Case does not count. For Gmail (`gmail.com`, `googlemail.com`),
/// dots and a `+tag` in the local part do not count either. Only matches use this; the stored address keeps its form.
fn same_address(a: &str, b: &str) -> bool {
    fn key(address: &str) -> String {
        let address = address.trim().to_lowercase();
        let Some((local, domain)) = address.rsplit_once('@') else {
            return address;
        };
        match domain {
            "gmail.com" | "googlemail.com" => {
                let local = local.split('+').next().unwrap_or_default().replace('.', "");
                format!("{local}@gmail.com")
            }
            _ => address,
        }
    }
    key(a) == key(b)
}

/// True for an address that takes no replies, such as `noreply@`, `no-reply@` or `do_not_reply@`.
fn no_reply(email: &str) -> bool {
    let local: String = email
        .split('@')
        .next()
        .unwrap_or_default()
        .chars()
        .filter(char::is_ascii_alphanumeric)
        .map(|c| c.to_ascii_lowercase())
        .collect();
    local.starts_with("noreply") || local.starts_with("donotreply")
}

fn unknown(account: u32) -> Error {
    Error::NotFound(format!("account {account} not found"))
}

fn closed() -> Error {
    Error::NotFound("the document is closed".into())
}

/// The undo data of one user action: account number and undo data.
type UndoParts = Vec<(u32, Undo)>;

/// The core behind the C ABI. It holds the accounts and merges their lists.
pub struct Service(Arc<Core>);

impl Service {
    /// Moves a v1 store into `accounts/1`, then opens every account and starts its sync.
    pub fn open(config: Config, events: EventSink) -> Result<Service> {
        Core::open(config, events).map(|core| Service(Arc::new(core)))
    }

    /// Runs one request and gives the `ok` value.
    pub fn call(&self, request: Request) -> Result<Value> {
        self.0.call(request)
    }

    /// Draws rows `y..y + height` of an open document into `bgra`.
    pub fn tile(&self, doc: u64, y: u32, height: u32, bgra: &mut [u8]) -> Result<()> {
        self.0.tile(doc, y, height, bgra)
    }

    /// The Direct2D scene of an open document for this frame, and then its content width in DIPs, height in device
    /// pixels and history gap top in device pixels (-1 for none). See `RenderedDoc::frame`.
    pub fn frame(
        &self,
        doc: u64,
        (width, scale): (f32, f32),
        force: bool,
        reset: bool,
        budget: std::time::Duration,
    ) -> Result<(Frame, [f32; 3])> {
        let mut docs = lock(&self.0.docs);
        let (_, doc) = docs.get_mut(&doc).ok_or_else(closed)?;
        let frame = doc.frame(width, scale, force, reset, budget)?;
        let quote_top = doc.quote_top().map_or(-1.0, |top| top as f32);
        Ok((
            frame,
            [doc.content_width(), doc.height_px() as f32, quote_top],
        ))
    }

    /// Keeps the image data records of a scene that the presenter took. See `RenderedDoc::queue_uploads`.
    pub fn queue_uploads(&self, doc: u64, images: Vec<Vec<u8>>, reset: bool) -> Result<()> {
        let mut docs = lock(&self.0.docs);
        let (_, doc) = docs.get_mut(&doc).ok_or_else(closed)?;
        doc.queue_uploads(images, reset);
        Ok(())
    }

    /// Uploads waiting images of a document for at most `budget`. See `RenderedDoc::upload`.
    pub fn upload(
        &self,
        doc: u64,
        budget: std::time::Duration,
        send: impl FnMut(&[u8]) -> i32,
    ) -> Result<i32> {
        let mut docs = lock(&self.0.docs);
        let (_, doc) = docs.get_mut(&doc).ok_or_else(closed)?;
        Ok(doc.upload(budget, send))
    }

    /// See `Core::close`.
    pub fn close(&self) {
        self.0.close()
    }
}

/// The parts of the service. The Google sign-in thread keeps a reference.
pub(crate) struct Core {
    env: Arc<Env>,
    /// The `accounts` folder.
    root: PathBuf,
    /// Shared with the contacts sync thread.
    accounts: Arc<Mutex<BTreeMap<u32, Arc<Account>>>>,
    /// Account folders that did not open, with the address (empty when unknown) and the error text. They show
    /// as accounts with an error, so the user can sign out of them.
    broken: Mutex<BTreeMap<u32, (String, String)>>,
    /// Held during a sign-in or a sign-out, so two of them never change the accounts at the same time.
    membership: Mutex<()>,
    /// Number of the next new account. It only goes up, so a number is not used again while the app runs.
    next: AtomicU32,
    renderer: Mutex<Option<Renderer>>,
    /// Open documents, with the number of their account.
    docs: Arc<Mutex<HashMap<u64, (u32, RenderedDoc)>>>,
    next_doc: AtomicU64,
    /// Undo data by token: the time it ends, and the undo data of each account that the action changed.
    undo: Mutex<HashMap<u64, (Instant, UndoParts)>>,
    next_undo: AtomicU64,
    photos: Arc<Photos>,
    google: Arc<Google>,
    /// Dropping it stops the contacts sync thread.
    stop_contacts: Mutex<Option<Sender<()>>>,
}

impl Core {
    fn open(config: Config, events: EventSink) -> Result<Core> {
        let root = config.data_dir.join(ACCOUNTS);
        std::fs::create_dir_all(&config.data_dir)
            .map_err(|e| Error::Storage(format!("cannot create the data folder: {e}")))?;
        migrate(&config.data_dir)?;
        std::fs::create_dir_all(&root)
            .map_err(|e| Error::Storage(format!("cannot create the data folder: {e}")))?;
        // Offline mode without test addresses sends nothing to Google or a photo service.
        let network = !config.offline || config.google.is_some();
        let endpoints = config.google.unwrap_or_default();
        let http = match network {
            true => Some(crate::oauth::http_client()?),
            false => None,
        };
        let env = Arc::new(Env {
            offline: config.offline,
            imap: config.imap.unwrap_or_else(ServerConfig::gmail_imap),
            smtp: config.smtp.unwrap_or_else(ServerConfig::gmail_smtp),
            poll: Duration::from_secs(config.sync_interval_secs.max(1)),
            idle: config.idle,
            defer: Duration::from_millis(config.undo_delay_ms),
            creds: Creds::with_namespace(
                config.credentials,
                config.credentials_namespace.as_deref(),
            ),
            events,
            google: endpoints.clone(),
            http: http.clone(),
            app: AppFile::open(config.data_dir.join(APP_FILE)),
            app_scheme: config.app_scheme,
            #[cfg(feature = "test-fixtures")]
            send_ok: std::sync::atomic::AtomicBool::new(false),
            #[cfg(feature = "test-fixtures")]
            send_hold_ms: config.send_hold_ms,
            #[cfg(feature = "test-fixtures")]
            open_delay_ms: config.open_delay_ms,
        });
        // A folder without an account still takes its number, so its old files never mix with a new store.
        let mut numbers: Vec<u32> = Vec::new();
        for entry in std::fs::read_dir(&root)
            .map_err(|e| Error::Storage(format!("cannot read the data folder: {e}")))?
            .flatten()
        {
            let name = entry.file_name().to_string_lossy().into_owned();
            let marked = name.strip_suffix(&format!(".{DELETED}"));
            let Ok(number) = marked.unwrap_or(&name).parse::<u32>() else {
                continue;
            };
            numbers.push(number);
            // The folder of an earlier sign-out that was not deleted yet.
            if marked.is_some() {
                let _ = account::remove_folder(&root.join(number.to_string()));
            }
        }
        numbers.sort_unstable();
        numbers.dedup();
        let mut accounts: BTreeMap<u32, Arc<Account>> = BTreeMap::new();
        let mut broken = BTreeMap::new();
        for &number in &numbers {
            let dir = root.join(number.to_string());
            if dir.with_extension(DELETED).exists() {
                continue;
            }
            // One folder that fails must not stop the other accounts.
            let account = match Account::open(env.clone(), number, &dir) {
                Ok(Some(account)) => account,
                Ok(None) => continue,
                Err(e) => {
                    broken.insert(number, (String::new(), e.to_string()));
                    continue;
                }
            };
            // Two folders of one address: the lower number is the account. The other shows as an error.
            let first = accounts
                .values()
                .find(|a| same_address(a.email(), account.email()));
            if let Some(first) = first {
                let text = format!("This address is also account {}.", first.number());
                broken.insert(number, (account.email().to_owned(), text));
                continue;
            }
            if let Err(e) = account.start() {
                broken.insert(number, (account.email().to_owned(), e.to_string()));
                continue;
            }
            accounts.insert(number, Arc::new(account));
        }
        // Best effort: a failure tries again at the next start.
        let _ = migrate_google(&env, &accounts, &broken);
        let photos = Photos::new(
            config.data_dir.join(PHOTOS),
            endpoints,
            http,
            env.events.clone(),
        );
        let interval = Duration::from_secs(config.contacts_sync_secs.max(1));
        let google = Arc::new(Google::new(env.clone(), photos.clone(), interval));
        let accounts = Arc::new(Mutex::new(accounts));
        let stop_contacts = network.then(|| start_contacts_sync(&google, &accounts, interval));
        Ok(Core {
            env,
            root,
            accounts,
            broken: Mutex::new(broken),
            membership: Mutex::new(()),
            next: AtomicU32::new(numbers.iter().max().map_or(1, |n| n + 1)),
            renderer: Mutex::new(None),
            docs: Arc::new(Mutex::new(HashMap::new())),
            next_doc: AtomicU64::new(1),
            undo: Mutex::new(HashMap::new()),
            next_undo: AtomicU64::new(1),
            photos,
            google,
            stop_contacts: Mutex::new(stop_contacts),
        })
    }

    /// Runs one request and gives the `ok` value.
    fn call(self: &Arc<Self>, request: Request) -> Result<Value> {
        match request {
            Request::Accounts => Ok(self.accounts()),
            Request::SignIn {
                email,
                app_password,
            } => self.sign_in(&email, &app_password),
            Request::SignOut { account } => self.sign_out(account).map(|()| Value::Null),
            Request::SyncNow { account } => {
                for account in self.scope(account)? {
                    account.sync_now();
                }
                Ok(Value::Null)
            }
            Request::List { view, account } => self.list(&view, account),
            Request::Labels { account } => self.labels(account),
            Request::Thread {
                account,
                thread_id,
                id,
                peek,
            } => {
                self.open_delay();
                self.get(account)?.thread(thread_id, id, peek)
            }
            Request::Action {
                account,
                action,
                ids,
                until,
            } => {
                let one = self.get(account)?;
                let undo = one.action(action, &ids, until)?;
                Ok(self.keep_undo(vec![(one.number(), undo)]))
            }
            Request::Sender {
                account,
                action,
                address,
                mut addresses,
                category,
            } => {
                let one = self.get(account)?;
                addresses.extend(address);
                let undo = one.sender(action, &addresses, category)?;
                Ok(self.keep_undo(vec![(one.number(), undo)]))
            }
            Request::BlockedSenders { account } => Ok(serde_json::to_value(
                self.get(account)?
                    .with_store(super::store::Store::blocked_senders)?,
            )?),
            Request::SenderCard { account, address } => Ok(serde_json::to_value(
                self.get(account)?.sender_card(&address)?,
            )?),
            Request::Move {
                account,
                ids,
                label,
            } => {
                let one = self.get(account)?;
                let undo = one.move_to(&ids, &label)?;
                Ok(self.keep_undo(vec![(one.number(), undo)]))
            }
            Request::Sweep { account, section } => self.sweep(account, section),
            Request::Undo { token } => self.undo(token).map(|()| Value::Null),
            Request::SetAccountColor { account, color } => {
                self.get(account)?.set_color(color).map(|()| Value::Null)
            }
            Request::Compose { account, kind, id } => self.get(account)?.compose(kind, id),
            Request::React { account, id, emoji } => {
                let one = self.get(account)?;
                let (undo, hold) = one.react(id, &emoji)?;
                // The reaction is queued; a count that can't be saved only changes the order of the picker.
                if let Err(e) = self.env.app.count_reaction(&emoji) {
                    eprintln!("a reaction count is not kept: {e}");
                }
                let mut reply =
                    self.keep_undo_for(vec![(one.number(), undo)], hold + account::UNDO_SLACK);
                reply["hold_ms"] = json!(hold.as_millis() as u64);
                Ok(reply)
            }
            Request::Send(send) => {
                let one = self.get(send.account)?;
                let (undo, hold) = one.send(send)?;
                let mut reply =
                    self.keep_undo_for(vec![(one.number(), undo)], hold + account::UNDO_SLACK);
                reply["hold_ms"] = json!(hold.as_millis() as u64);
                Ok(reply)
            }
            Request::DraftSave(draft) => self.get(draft.account)?.draft_save(draft),
            Request::DraftDelete { account, draft_id } => self
                .get(account)?
                .draft_delete(&draft_id)
                .map(|()| Value::Null),
            Request::DraftOpen { account, id } => self.get(account)?.draft_open(id),
            #[cfg(feature = "test-fixtures")]
            Request::DebugSendOk { ok } => {
                self.env
                    .send_ok
                    .store(ok, std::sync::atomic::Ordering::SeqCst);
                Ok(Value::Null)
            }
            Request::Settings {
                gatekeeper,
                view_mode,
                command_use,
                list_width,
                undo_send_secs,
                default_from,
                switches,
            } => self.settings(
                gatekeeper,
                view_mode.as_deref(),
                command_use.as_ref(),
                list_width,
                undo_send_secs,
                default_from.as_deref(),
                &switches,
            ),
            Request::SaveAttachment {
                account,
                id,
                index,
                path,
            } => self
                .get(account)?
                .save_attachment(id, index, path)
                .map(|()| Value::Null),
            Request::SavePdf {
                account,
                title,
                messages,
                path,
            } => {
                let messages = self.pdf_messages(account, messages)?;
                pdf::save(&self.renderer()?, &title, &messages, &path).map(|()| Value::Null)
            }
            Request::Print {
                account,
                title,
                messages,
                printer,
                pages,
                #[cfg(feature = "test-fixtures")]
                output,
            } => {
                #[cfg(not(feature = "test-fixtures"))]
                let output: Option<PathBuf> = None;
                let messages = self.pdf_messages(account, messages)?;
                let ranges: Vec<_> = pages.iter().map(|range| (range.from, range.to)).collect();
                print::print(
                    &self.renderer()?,
                    &title,
                    &messages,
                    printer,
                    &ranges,
                    output.as_deref(),
                )
                .map(|()| Value::Null)
            }
            Request::RenderOpen {
                account,
                id,
                signature,
                width,
                scale,
                show_images,
                dark,
                show_quote,
                direct_write,
            } => {
                self.open_delay();
                let own = signature.is_some();
                let (account, parsed) = match signature {
                    Some(signature) => {
                        let one = self.get(signature.account)?;
                        let found = signatures::lookup(&one, &signature.send_as)?
                            .ok_or_else(|| Error::NotFound("signature not found".into()))?;
                        let parsed = mime::Parsed {
                            html: Some(found.html),
                            ..mime::Parsed::default()
                        };
                        (signature.account, parsed)
                    }
                    None => (account, mime::parse(&self.get(account)?.required_body(id)?)),
                };
                // Offline (test runs) loads no images. A test build loads the images of a signature, and of mail with
                // images on 127.0.0.1: they can only come from the fake server of the test. Offline, the renderer
                // loads nothing from other hosts.
                let local = parsed
                    .html
                    .as_deref()
                    .is_some_and(|html| html.contains("://127.0.0.1"));
                let test_images = cfg!(feature = "test-fixtures") && (own || local);
                let show_images = show_images && (!self.env.offline || test_images);
                // A signature has no history.
                let subject = parsed.subject.to_lowercase();
                let forward = ["fw:", "fwd:", "wg:"]
                    .iter()
                    .any(|start| subject.trim_start().starts_with(start));
                let quote = (!own).then_some(Quote {
                    show: show_quote,
                    forward,
                });
                let view = (width, scale, direct_write);
                self.render_open(account, &parsed, view, show_images, dark, quote)
            }
            Request::RenderSetDark { doc, dark } => {
                let mut docs = lock(&self.docs);
                let (_, doc) = docs.get_mut(&doc).ok_or_else(closed)?;
                doc.set_dark(dark)?;
                Ok(json!({"paper": doc.paper(), "dark": doc.dark()}))
            }
            Request::RenderResize { doc, width, scale } => {
                let mut docs = lock(&self.docs);
                let (_, doc) = docs.get_mut(&doc).ok_or_else(closed)?;
                doc.resize(width, scale)?;
                Ok(json!({
                    "height": doc.height_px(), "width": doc.content_width(), "quote_top": doc.quote_top(),
                }))
            }
            Request::RenderHit { doc, x, y } => {
                let docs = lock(&self.docs);
                let (_, doc) = docs.get(&doc).ok_or_else(closed)?;
                Ok(doc.hit(x, y).map_or(Value::Null, |hit| json!(hit)))
            }
            Request::RenderImage { doc, x, y } => {
                let png = {
                    let docs = lock(&self.docs);
                    let (_, doc) = docs.get(&doc).ok_or_else(closed)?;
                    doc.image_png(x, y)
                };
                Ok(png.map_or(Value::Null, |png| {
                    json!({"png": base64::Engine::encode(&base64::engine::general_purpose::STANDARD, png)})
                }))
            }
            Request::RenderAnimated { doc } => {
                let docs = lock(&self.docs);
                let (_, doc) = docs.get(&doc).ok_or_else(closed)?;
                Ok(json!({"images": doc.animated_images()}))
            }
            Request::RenderAnimationBytes { doc, key } => {
                let data = {
                    let docs = lock(&self.docs);
                    let (_, doc) = docs.get(&doc).ok_or_else(closed)?;
                    doc.animation_bytes(&key)
                };
                Ok(data.map_or(Value::Null, |data| {
                    json!({"data": base64::Engine::encode(&base64::engine::general_purpose::STANDARD, data)})
                }))
            }
            Request::RenderSelect { doc, mode, x, y } => {
                let docs = lock(&self.docs);
                let (_, doc) = docs.get(&doc).ok_or_else(closed)?;
                Ok(json!(doc.select(mode, x, y)?))
            }
            Request::RenderSelectionText { doc } => {
                let docs = lock(&self.docs);
                let (_, doc) = docs.get(&doc).ok_or_else(closed)?;
                Ok(json!({"text": doc.selection_text()?}))
            }
            Request::RenderClose { doc } => {
                lock(&self.docs).remove(&doc);
                Ok(Value::Null)
            }
            #[cfg(feature = "test-fixtures")]
            Request::DebugSeed {
                extra,
                labels,
                now,
                notifications,
                reader,
                rollup,
                v7,
                v8,
            } => {
                let now = now.unwrap_or_else(crate::sync::unix_now);
                use crate::fixtures;
                let _membership = lock(&self.membership);
                let account = |email| match self.find(email) {
                    Some(account) => Ok(account),
                    None => self.add(email),
                };
                let first = account(fixtures::ACCOUNT)?;
                first.seed_with(|store| fixtures::seed_at(store, now))?;
                if extra > 0 || labels > 0 {
                    first.seed_with(|store| fixtures::seed_extra(store, extra, labels, now))?;
                }
                if reader {
                    first.seed_with(|store| fixtures::seed_reader(store, now))?;
                }
                if rollup {
                    first.seed_with(|store| fixtures::seed_rollup(store, now))?;
                }
                if v7 {
                    // With the fake Google of a UI test, first a mail whose image comes from it after a delay
                    // (message 18). The v7 mail then starts at 19.
                    let base = self.env.google.auth.strip_suffix("/auth");
                    if let Some(base) = base.filter(|b| b.starts_with("http://127.0.0.1")) {
                        first.seed_with(|store| fixtures::seed_late_image(store, now, base))?;
                    }
                    first.seed_with(|store| fixtures::seed_v7(store, now))?;
                }
                if v8 {
                    first.seed_with(|store| fixtures::seed_v8(store, now))?;
                }
                if notifications > 0 {
                    first.seed_with(|store| {
                        fixtures::seed_notifications(store, notifications, now)
                    })?;
                }
                account(fixtures::ACCOUNT_2)?
                    .seed_with(|store| fixtures::seed_second(store, now))?;
                Ok(Value::Null)
            }
            #[cfg(feature = "test-fixtures")]
            Request::DebugNewMail {
                now,
                count,
                code,
                new_senders,
                kind,
                launch,
            } => {
                use crate::fixtures;
                let now = now.unwrap_or_else(crate::sync::unix_now);
                let first = self
                    .find(fixtures::ACCOUNT)
                    .ok_or_else(|| Error::Invalid("Seed the demo mailbox first.".into()))?;
                match count.unwrap_or(1) {
                    _ if kind.is_some() => first.seed_new_mail(launch, |store| {
                        fixtures::kind_mail(store, now, kind.as_deref().unwrap_or_default())
                    })?,
                    _ if code => {
                        first.seed_new_mail(launch, |store| fixtures::code_mail(store, now))?
                    }
                    1 if !new_senders => first.seed_new_mail(launch, |store| {
                        fixtures::carol_replies(store, now).map(|()| vec![fixtures::CAROL_REPLY])
                    })?,
                    count => first.seed_new_mail(launch, |store| {
                        fixtures::new_threads(store, count, now, !new_senders)
                    })?,
                }
                Ok(Value::Null)
            }
            #[cfg(feature = "test-fixtures")]
            Request::DebugReadElsewhere { account, thread_id } => {
                self.get(account)?.read_elsewhere(thread_id)?;
                Ok(Value::Null)
            }
            #[cfg(feature = "test-fixtures")]
            Request::DebugAuthError { account } => {
                self.get(account)?.report(&Error::Auth(
                    "[AUTHENTICATIONFAILED] Invalid credentials (Failure)".into(),
                ));
                Ok(Value::Null)
            }
            #[cfg(feature = "test-fixtures")]
            Request::DebugEvent {
                account,
                event,
                state,
            } => {
                self.get(account)?.debug_emit(&event, state.as_deref());
                Ok(Value::Null)
            }
            Request::OauthConfig {
                client_id,
                client_secret,
            } => self.oauth_config(&client_id, &client_secret),
            Request::OauthConfigGet => Ok(self.oauth_state()),
            Request::GoogleSignIn { account } => self.google_sign_in(account),
            Request::Photo { account, email } => {
                let one = self.get(account)?;
                let email = email.trim().to_lowercase();
                // An own address goes to no photo service. Its photo is the Google profile photo.
                Ok(match self.find(&email) {
                    Some(own) => self.photos.own(own.email(), &email),
                    None => self.photos.get(&one, &email),
                })
            }
            Request::ContactsSearch { account, query } => self.contacts_search(account, &query),
            Request::Signatures { account } => signatures::list(&*self.get(account)?),
            Request::SignaturesRefresh { account } => self
                .google
                .refresh_signatures(&*self.get(account)?)
                .map(|()| Value::Null),
            Request::SetSignatureText { account, text } => {
                signatures::set_text(&*self.get(account)?, &text).map(|()| Value::Null)
            }
            #[cfg(feature = "test-fixtures")]
            Request::DebugPanic => panic!("debug_panic"),
            #[cfg(feature = "test-fixtures")]
            Request::DebugCredential { service, user, set } => {
                if let Some(secret) = set {
                    self.env.creds.set_in(&service, &user, &secret)?;
                }
                Ok(json!({"stored": self.env.creds.get_in(&service, &user)?.is_some()}))
            }
        }
    }

    /// Draws rows `y..y + height` of an open document into `bgra`.
    fn tile(&self, doc: u64, y: u32, height: u32, bgra: &mut [u8]) -> Result<()> {
        lock(&self.docs)
            .get(&doc)
            .ok_or_else(closed)?
            .1
            .tile(y, height, bgra)
    }

    /// Sends the waiting server changes, stops the sync threads and closes the documents. No event goes out after
    /// this returns.
    ///
    /// The sync threads first get `CLOSE_FLUSH` to send all waiting server changes, also those that wait for an
    /// undo. The changes that are left go at the next start. Then a server command that waits stops at once,
    /// because its socket shuts down. A send runs on the thread of its call, so this does not wait for it.
    fn close(&self) {
        let start = Instant::now();
        lock(&self.stop_contacts).take();
        self.google.close();
        self.photos.close();
        let accounts = self.all();
        for one in &accounts {
            one.send_close();
        }
        while accounts.iter().any(|a| a.running()) && start.elapsed() < CLOSE_FLUSH {
            std::thread::sleep(Duration::from_millis(10));
        }
        let workers: Vec<_> = accounts.iter().filter_map(|a| a.stop()).collect();
        // On Windows, a shutdown does not stop a read that waits. A thread that does not stop in time
        // finishes alone when its read times out. It sends no event, because its account is stopped.
        account::wait_until(&workers, start + account::STOP_WAIT);
        for worker in workers {
            if worker.is_finished() {
                let _ = worker.join();
            }
        }
        lock(&self.docs).clear();
    }

    fn all(&self) -> Vec<Arc<Account>> {
        lock(&self.accounts).values().cloned().collect()
    }

    /// Gives an account. A folder that did not open gives its storage error.
    fn get(&self, account: u32) -> Result<Arc<Account>> {
        if let Some(found) = lock(&self.accounts).get(&account) {
            return Ok(found.clone());
        }
        match lock(&self.broken).get(&account) {
            Some((_, text)) => Err(Error::Storage(text.clone())),
            None => Err(unknown(account)),
        }
    }

    /// Gives the `accounts` reply: the open accounts and the folders that did not open, by number. A folder
    /// that did not open has `"broken": true`, so the app can tell it from an open account with a storage error.
    fn accounts(&self) -> Value {
        let mut list: BTreeMap<u32, Value> = self
            .all()
            .iter()
            .map(|a| {
                let mut info = a.info();
                let own = self.photos.own(a.email(), &a.email().to_lowercase());
                info["photo"] = own.get("path").cloned().unwrap_or(Value::Null);
                info["contacts"] = json!(self.google.state(a));
                (a.number(), info)
            })
            .collect();
        for (&number, (email, text)) in lock(&self.broken).iter() {
            let error = Error::Storage(text.clone());
            list.insert(
                number,
                json!({
                    "account": number, "email": email, "status": "error", "error": error, "broken": true,
                    "color": account::default_color(number), "photo": null, "contacts": "off",
                    "auth": "password", "state": "ok",
                }),
            );
        }
        json!({"accounts": list.into_values().collect::<Vec<_>>()})
    }

    /// Keeps the snapshots of one user action for the session under a new token and gives the reply
    /// `{"undo": token}`.
    fn keep_undo(&self, parts: UndoParts) -> Value {
        self.keep_undo_for(parts, account::UNDO_SESSION)
    }

    /// Keeps undo data for `keep` under a new token, as `keep_undo` does. A held send keeps its token for its hold.
    fn keep_undo_for(&self, parts: UndoParts, keep: Duration) -> Value {
        let token = self.next_undo.fetch_add(1, Ordering::Relaxed);
        let now = Instant::now();
        let mut undo = lock(&self.undo);
        undo.retain(|_, (end, _)| *end > now);
        undo.insert(token, (now + keep, parts));
        json!({"undo": token})
    }

    /// Takes back the action of a token. A token works once.
    // ponytail: each account checks its own changes. When a sweep of all accounts is undone at the moment its
    // changes become due, one account can be undone and the next refused. Check all first if this shows.
    fn undo(&self, token: u64) -> Result<()> {
        let parts = lock(&self.undo)
            .remove(&token)
            .map(|(_, parts)| parts)
            .ok_or_else(|| Error::Gone("This change can no longer be undone.".into()))?;
        for (number, undo) in &parts {
            self.get(*number)?.undo(undo)?;
        }
        Ok(())
    }

    /// Marks Done every thread of a Smart Inbox section in one or all accounts, with one undo token.
    fn sweep(&self, account: Option<u32>, section: Section) -> Result<Value> {
        if section == Section::Pinned {
            return Err(Error::Invalid("The Pinned card has no sweep.".into()));
        }
        let mut parts = Vec::new();
        for one in self.scope(account)? {
            if let Some(undo) = one.sweep(section)? {
                parts.push((one.number(), undo));
            }
        }
        Ok(self.keep_undo(parts))
    }

    /// Gives the Gatekeeper state of the first account that can read it. Without one, it is off.
    fn gatekeeper(&self) -> bool {
        self.all()
            .iter()
            .find_map(|a| a.gatekeeper().ok())
            .unwrap_or(false)
    }

    /// Gives one account, or all accounts for `None`.
    fn scope(&self, account: Option<u32>) -> Result<Vec<Arc<Account>>> {
        match account {
            Some(n) => Ok(vec![self.get(n)?]),
            None => Ok(self.all()),
        }
    }

    fn find(&self, email: &str) -> Option<Arc<Account>> {
        self.all()
            .into_iter()
            .find(|a| same_address(a.email(), email))
    }

    /// Makes a new account with the next number. It gets the Gatekeeper state of the other accounts.
    fn add(&self, email: &str) -> Result<Arc<Account>> {
        let gatekeeper = self.gatekeeper();
        let number = self.next.fetch_add(1, Ordering::SeqCst);
        let account = Arc::new(Account::create(
            self.env.clone(),
            number,
            &self.root.join(number.to_string()),
            email,
        )?);
        if gatekeeper {
            account.set_gatekeeper(true)?;
        }
        lock(&self.accounts).insert(number, account.clone());
        Ok(account)
    }

    fn sign_in(&self, email: &str, app_password: &str) -> Result<Value> {
        let _membership = lock(&self.membership);
        let email = email.trim();
        let password: String = app_password.split_whitespace().collect();
        if email.is_empty() || password.is_empty() {
            return Err(Error::Invalid(
                "Enter your email address and app password.".into(),
            ));
        }
        // A new sign-in of an account keeps its spelling, so the password stays under the same Credential
        // Manager entry.
        let existing = self.find(email);
        if existing.as_ref().is_some_and(|a| a.oauth()) {
            return Err(Error::Invalid("This account signs in with Google.".into()));
        }
        let email = existing.as_ref().map_or(email, |a| a.email()).to_owned();
        let session = match self.env.offline {
            true => None,
            false => Some(Imap::connect(&self.env.imap, &email, &password)?),
        };
        let (account, new) = match existing {
            Some(account) => (account, false),
            None => (self.add(&email)?, true),
        };
        if let Err(e) = account.set_password(password, session) {
            // A new account without a saved password is of no use.
            if new {
                let _ = self.remove(&account);
            }
            return Err(e);
        }
        Ok(json!({"account": account.number(), "email": email}))
    }

    fn sign_out(&self, number: u32) -> Result<()> {
        let _membership = lock(&self.membership);
        // A folder that did not open has no sync and maybe no known address. Only its folder goes.
        // Its address can be the address of another account, so its password stays.
        let broken = lock(&self.broken).remove(&number);
        if let Some((email, _)) = broken {
            if !email.is_empty() && self.find(&email).is_none() {
                let _ = self.env.creds.delete_in(GOOGLE_SERVICE, &email);
            }
            return account::remove_folder(&self.root.join(number.to_string()));
        }
        let account = self.get(number)?;
        // A waiting send can be the only copy of a message. The sync thread sends all waiting changes, as at quit,
        // before the folder goes.
        if account.has_sends() {
            account.send_close();
            let start = Instant::now();
            while account.running() && start.elapsed() < SIGN_OUT_FLUSH {
                std::thread::sleep(Duration::from_millis(10));
            }
        }
        account.delete_password()?;
        // The account folder goes, so only the refresh token and the photo matter here. It also revokes the token.
        let _ = self.google.disconnect(&account);
        self.remove(&account)
    }

    /// Takes the account out of the list, closes its documents and deletes its folder.
    ///
    /// The documents close under the lock of the accounts, so a `render_open` that runs now cannot add one.
    fn remove(&self, account: &Account) -> Result<()> {
        let number = account.number();
        {
            let mut accounts = lock(&self.accounts);
            accounts.remove(&number);
            lock(&self.docs).retain(|_, (n, _)| *n != number);
        }
        account.delete()
    }

    fn list(&self, view: &View, account: Option<u32>) -> Result<Value> {
        let mut items = Vec::new();
        let mut new_senders = 0;
        for one in self.scope(account)? {
            match one.list(view) {
                Ok((rows, count)) => {
                    items.extend(rows);
                    new_senders += count;
                }
                // The merged list skips an account that fails. Its state shows the error.
                Err(e) if account.is_none() => one.report(&e),
                Err(e) => return Err(e),
            }
        }
        // The same order as in one store. The sort is stable, so equal rows keep the account order.
        items.sort_by_key(list_order);
        Ok(json!({"items": items, "new_senders": new_senders}))
    }

    fn labels(&self, account: Option<u32>) -> Result<Value> {
        let mut counts: BTreeMap<String, u32> = BTreeMap::new();
        for one in self.scope(account)? {
            let labels = match one.labels() {
                Ok(labels) => labels,
                Err(e) if account.is_none() => {
                    one.report(&e);
                    continue;
                }
                Err(e) => return Err(e),
            };
            for label in labels {
                *counts.entry(label.name).or_default() += label.count;
            }
        }
        let mut labels: Vec<Label> = counts
            .into_iter()
            .map(|(name, count)| Label { name, count })
            .collect();
        labels.sort_by_cached_key(|l| l.name.to_lowercase());
        Ok(json!({"labels": labels}))
    }

    /// Reads and sets Gatekeeper, the view mode of the app (`split`, the default, or `list`), the use counts
    /// of the commands and the width of the list column. Every account has a copy of each setting. The first account that has a value gives it.
    /// A set tries every account, then reports the first error.
    #[expect(
        clippy::too_many_arguments,
        reason = "one argument for each field of the request"
    )]
    fn settings(
        &self,
        gatekeeper: Option<bool>,
        view_mode: Option<&str>,
        command_use: Option<&BTreeMap<String, u64>>,
        list_width: Option<u32>,
        undo_send_secs: Option<u64>,
        default_from: Option<&str>,
        switches: &BTreeMap<String, bool>,
    ) -> Result<Value> {
        if view_mode.is_some_and(|mode| !VIEW_MODES.contains(&mode)) {
            return Err(Error::Invalid("Pick split or list.".into()));
        }
        if let Some(key) = switches
            .keys()
            .find(|key| !APP_SWITCHES.iter().any(|(known, _)| known == key))
        {
            return Err(Error::Invalid(format!("Unknown setting {key}.")));
        }
        if list_width.is_some_and(|width| !LIST_WIDTHS.contains(&width)) {
            return Err(Error::Invalid("Pick a list width from 362 to 464.".into()));
        }
        if undo_send_secs.is_some_and(|secs| !UNDO_SEND_SECS.contains(&secs)) {
            return Err(Error::Invalid("Pick 5, 10, 15, 30 or 60 seconds.".into()));
        }
        if default_from.is_some_and(|from| {
            from != LAST_USED
                && !self
                    .all()
                    .iter()
                    .any(|a| a.email().eq_ignore_ascii_case(from))
        }) {
            return Err(Error::Invalid(
                "Pick Last used or one of your accounts.".into(),
            ));
        }
        // Every field is valid, so the writes start here.
        let mut changes: Vec<(&str, Value)> = switches
            .iter()
            .map(|(key, &on)| (key.as_str(), json!(on)))
            .collect();
        changes.extend(undo_send_secs.map(|secs| ("undo_send_secs", json!(secs))));
        changes.extend(default_from.map(|from| ("default_from", json!(from))));
        if !changes.is_empty() {
            self.env.app.set(&changes)?;
        }
        let mut error = None;
        for account in self.all() {
            let result = gatekeeper
                .map_or(Ok(()), |enabled| account.set_gatekeeper(enabled))
                .and_then(|()| view_mode.map_or(Ok(()), |mode| account.set_view_mode(mode)))
                .and_then(|()| command_use.map_or(Ok(()), |uses| account.set_command_use(uses)))
                .and_then(|()| list_width.map_or(Ok(()), |width| account.set_list_width(width)));
            if let Err(e) = result {
                error.get_or_insert(e);
            }
        }
        match error {
            Some(e) => Err(e),
            None => {
                let mut reply = json!({
                    "gatekeeper": self.gatekeeper(),
                    "view_mode": self.view_mode(),
                    "command_use": self.command_use(),
                    "list_width": self.list_width(),
                    "undo_send_secs": self.env.app.undo_send_secs(),
                    "default_from": self.env.app.default_from(),
                    "last_from": self.env.app.last_from(),
                    "reaction_counts": self.env.app.reaction_counts(),
                });
                reply
                    .as_object_mut()
                    .expect("object")
                    .extend(self.env.app.switches());
                Ok(reply)
            }
        }
    }

    /// Gives the view mode of the first account that has one, else `split`.
    fn view_mode(&self) -> String {
        self.all()
            .iter()
            .find_map(|a| a.view_mode().ok().flatten())
            .filter(|mode| VIEW_MODES.contains(&mode.as_str()))
            .unwrap_or_else(|| VIEW_MODES[0].into())
    }

    /// Gives the list width of the first account that has one, else the default.
    fn list_width(&self) -> u32 {
        self.all()
            .iter()
            .find_map(|a| a.list_width().ok().flatten())
            .filter(|width| LIST_WIDTHS.contains(width))
            .unwrap_or(LIST_WIDTH)
    }

    /// Gives the command use counts of the first account that has them, else an empty map.
    fn command_use(&self) -> BTreeMap<String, u64> {
        self.all()
            .iter()
            .find_map(|a| a.command_use().ok().flatten())
            .unwrap_or_default()
    }

    /// Saves or deletes the Google OAuth client of the app. A change asks every OAuth account to sign in again.
    fn oauth_config(&self, client_id: &str, client_secret: &str) -> Result<Value> {
        let (id, secret) = (client_id.trim(), client_secret.trim());
        if id.is_empty() != secret.is_empty() {
            return Err(Error::Invalid(
                "Enter the client ID and the client secret.".into(),
            ));
        }
        let old = self.env.client().map(|c| (c.id, c.secret));
        let new = (!id.is_empty()).then(|| (id.to_owned(), secret.to_owned()));
        self.env.app.set_client_id(id)?;
        match secret.is_empty() {
            true => self.env.creds.delete_in(CLIENT_SERVICE, CLIENT_SECRET)?,
            false => self
                .env
                .creds
                .set_in(CLIENT_SERVICE, CLIENT_SECRET, secret)?,
        }
        // The tokens belong to the old client.
        if old != new {
            self.google.client_changed(&self.all());
        }
        Ok(self.oauth_state())
    }

    /// Gives `{"configured": bool, "client_id"}` of the Google OAuth client.
    fn oauth_state(&self) -> Value {
        json!({"configured": self.env.client().is_some(), "client_id": self.env.app.client_id()})
    }

    /// Starts the Google sign-in, and a thread that waits for the browser and finishes it. `account` names the
    /// account to sign in again or to switch to Google sign-in.
    fn google_sign_in(self: &Arc<Self>, account: Option<u32>) -> Result<Value> {
        let named = account.map(|n| self.get(n)).transpose()?;
        let client = self.env.client().ok_or_else(|| {
            Error::Invalid("Add the Google client ID and client secret first.".into())
        })?;
        if self.env.http.is_none() {
            return Err(Error::Network("Google sign-in needs the network.".into()));
        }
        let mut pending = Pending::start(
            &self.env.google,
            &client.id,
            named.as_ref().map(|a| a.email()),
            self.env.app_scheme.clone(),
        )?;
        let url = pending.url.clone();
        let number = self.google.begin_sign_in(account);
        let core = self.clone();
        std::thread::Builder::new()
            .name("mail-google-sign-in".into())
            .spawn(move || {
                let canceled = || core.google.sign_in_canceled(number);
                match core.finish_sign_in(&mut pending, &client, named.as_deref(), &canceled) {
                    Ok(None) => {}
                    Ok(Some(one)) => {
                        core.google.event(&json!({
                            "event": "google_sign_in", "state": "connected",
                            "account": one.number(), "email": one.email(),
                        }));
                        let synced = core.google.sync(&one);
                        core.google.emit(&one, "connected", None);
                        // A failure shows as the signature state. Mail does not wait for it.
                        let _ = core.google.refresh_signatures(&one);
                        if let Err(e) = synced {
                            core.google.emit(&one, "error", Some(&e));
                        }
                    }
                    Err(e) => {
                        let mut event =
                            json!({"event": "google_sign_in", "state": "error", "error": e});
                        if let Some(number) = account {
                            event["account"] = json!(number);
                        }
                        core.google.event(&event);
                    }
                }
            })
            .map_err(|e| Error::Invalid(format!("cannot start the sign-in: {e}")))?;
        Ok(json!({"url": url}))
    }

    /// Waits for the browser, finishes the sign-in, then shows the browser the result page. Gives the account, or
    /// `None` when the sign-in was canceled.
    fn finish_sign_in(
        &self,
        pending: &mut Pending,
        client: &OAuthClient,
        named: Option<&Account>,
        canceled: &dyn Fn() -> bool,
    ) -> Result<Option<Arc<Account>>> {
        let Some((code, browser)) = pending.wait(canceled)? else {
            return Ok(None);
        };
        let result = self.sign_in_with_code(pending, client, &code, named, canceled);
        pending.page(browser, matches!(result, Ok(Some(_))));
        result
    }

    /// Gets the tokens, checks the Google account and the mail login, then adds or changes the account.
    fn sign_in_with_code(
        &self,
        pending: &Pending,
        client: &OAuthClient,
        code: &str,
        named: Option<&Account>,
        canceled: &dyn Fn() -> bool,
    ) -> Result<Option<Arc<Account>>> {
        let http = self
            .env
            .http
            .as_ref()
            .ok_or_else(|| Error::Network("Google sign-in needs the network.".into()))?;
        let tokens = pending.exchange(http, &self.env.google, client, code)?;
        let refresh = tokens
            .refresh_token
            .clone()
            .ok_or_else(|| Error::Auth("Google sent no refresh token. Sign in again.".into()))?;
        let profile = self.google.userinfo(&tokens.access_token)?;
        let email = profile["email"].as_str().unwrap_or_default().trim();
        if let Some(named) = named
            && !same_address(email, named.email())
        {
            return Err(Error::Auth(format!(
                "You signed in to Google as {email}. Sign in as {}.",
                named.email()
            )));
        }
        if email.is_empty() {
            return Err(Error::Protocol("Google sent no address.".into()));
        }
        if profile["email_verified"].as_bool() != Some(true) {
            return Err(Error::Auth(format!(
                "Google has not verified the address {email}."
            )));
        }
        self.may_sign_in(email, named)?;
        // An existing account keeps its spelling of the address.
        let email = self
            .find(email)
            .map_or_else(|| email.to_owned(), |a| a.email().to_owned());
        // The mail login must work before anything changes.
        let session = match self.env.offline {
            true => None,
            false => Some(Imap::connect_oauth(
                &self.env.imap,
                &email,
                &tokens.access_token,
            )?),
        };
        let _membership = lock(&self.membership);
        // A sign-out of the named account, or a newer sign-in, ran during the wait.
        if canceled() || named.is_some_and(|n| self.get(n.number()).is_err()) {
            return Ok(None);
        }
        self.may_sign_in(&email, named)?;
        let (account, new) = match self.find(&email) {
            Some(account) => (account, false),
            None => (self.add(&email)?, true),
        };
        if let Err(e) = account.set_oauth(&refresh, &tokens, session, !new) {
            // A new account without a saved token is of no use.
            if new {
                let _ = self.remove(&account);
            }
            return Err(e);
        }
        Ok(Some(account))
    }

    /// Refuses a Google sign-in of an address that is an account, except for the named account and for an OAuth
    /// account that must sign in again.
    fn may_sign_in(&self, email: &str, named: Option<&Account>) -> Result<()> {
        match self.find(email) {
            Some(a) if named.is_some_and(|n| n.number() == a.number()) => Ok(()),
            Some(a) if a.oauth() && a.reconnecting() => Ok(()),
            Some(_) => Err(Error::Invalid("This account is already added.".into())),
            None => Ok(()),
        }
    }

    /// Gives the contacts and mail senders that match `query`. A match at the start of the address, the name or
    /// a word of the name comes first. Then senders of mail, newest first, then contacts with a name.
    fn contacts_search(&self, account: Option<u32>, query: &str) -> Result<Value> {
        let query = query.trim().to_lowercase();
        if query.is_empty() {
            return Ok(json!([]));
        }
        let own: Vec<String> = self
            .all()
            .iter()
            .map(|a| a.email().to_lowercase())
            .collect();
        let mut found: HashMap<String, ContactMatch> = HashMap::new();
        for one in self.scope(account)? {
            let email = one.email().to_lowercase();
            for m in one.with_store(|s| s.contact_matches(&query, &email))? {
                match found.get_mut(&m.email) {
                    Some(old) => {
                        if old.name.is_empty() {
                            old.name = m.name;
                        }
                        old.last_mail = old.last_mail.max(m.last_mail);
                    }
                    None => {
                        found.insert(m.email.clone(), m);
                    }
                }
            }
        }
        let mut list: Vec<ContactMatch> = found
            .into_values()
            .filter(|m| !own.contains(&m.email))
            .collect();
        list.sort_by_cached_key(|m| {
            let name = m.name.to_lowercase();
            let prefix = m.email.starts_with(&query)
                || name.split_whitespace().any(|w| w.starts_with(&query));
            (
                no_reply(&m.email),
                !prefix,
                m.last_mail.is_none(),
                m.name.is_empty(),
                std::cmp::Reverse(m.last_mail),
                name,
                m.email.clone(),
            )
        });
        list.truncate(SUGGESTIONS);
        Ok(json!(
            list.iter()
                .map(|m| json!({"name": m.name, "email": m.email}))
                .collect::<Vec<_>>()
        ))
    }

    /// Waits `open_delay_ms` in test runs, so a test sees the loading rings.
    fn open_delay(&self) {
        #[cfg(feature = "test-fixtures")]
        if let Some(ms) = self.env.open_delay_ms {
            thread::sleep(Duration::from_millis(ms));
        }
    }

    /// Starts the renderer. When remote images of an open document arrive, it sends
    /// `{"event": "render_changed", "doc", "width", "height"}` with the new size in device pixels. Offline, images load
    /// only from `127.0.0.1` (test runs).
    fn new_renderer(&self) -> Result<Renderer> {
        let docs = self.docs.clone();
        let events = self.env.events.clone();
        let changed = move |render_id: u64| {
            let (docs, events) = (docs.clone(), events.clone());
            // The sink runs on the render thread, and a holder of the lock can wait for that thread.
            let sink = thread::Builder::new().name("mail-render-changed".into());
            let _ = sink.spawn(move || {
                let mut docs = lock(&docs);
                let found = docs
                    .iter_mut()
                    .find(|(_, (_, doc))| doc.render_id() == render_id);
                if let Some((&id, (_, doc))) = found
                    && doc.refresh().is_ok()
                {
                    let event = json!({
                        "event": "render_changed", "doc": id,
                        "width": doc.width_px(), "height": doc.height_px(),
                        "quote_top": doc.quote_top(),
                    });
                    events(&event.to_string());
                }
            });
        };
        Renderer::with_options(Some(Arc::new(changed)), self.env.offline)
    }

    /// The renderer of the mail documents, made at the first use.
    fn renderer(&self) -> Result<Renderer> {
        let mut renderer = lock(&self.renderer);
        match &*renderer {
            Some(r) => Ok(r.clone()),
            None => Ok(renderer.insert(self.new_renderer()?).clone()),
        }
    }

    /// The messages of `save_pdf` and `print` with their bodies. A body that can't be read, such as one not downloaded
    /// yet, shows as a note under its header.
    fn pdf_messages(&self, account: u32, messages: Vec<PdfMessage>) -> Result<Vec<pdf::Message>> {
        let one = self.get(account)?;
        Ok(messages
            .into_iter()
            .map(|m| {
                let load_remote = m.show_images && !self.env.offline;
                let body = match one.required_body(m.id) {
                    Ok(raw) => prepare::to_html(&mime::parse(&raw), load_remote),
                    Err(e) => prepare::Prepared {
                        html: format!("<p>{}</p>", prepare::escape(&e.to_string())),
                        ..prepare::Prepared::default()
                    },
                };
                pdf::Message {
                    header: m.header,
                    body,
                    load_remote,
                }
            })
            .collect())
    }

    fn render_open(
        &self,
        account: u32,
        parsed: &mime::Parsed,
        (width, scale, direct_write): (f32, f32, bool),
        show_images: bool,
        dark: bool,
        quote: Option<Quote>,
    ) -> Result<Value> {
        let prepared = prepare::Prepared {
            direct_write,
            ..prepare::to_html(parsed, show_images)
        };
        let renderer = self.renderer()?;
        let doc =
            RenderedDoc::open_mail(&renderer, &prepared, width, scale, show_images, dark, quote)?;
        let (doc_paper, doc_dark, already_dark) =
            (doc.paper().to_owned(), doc.dark(), doc.already_dark());
        let id = self.next_doc.fetch_add(1, Ordering::Relaxed);
        // A sign-out during the layout closed the documents of the account. Do not add one after it.
        let accounts = lock(&self.accounts);
        if !accounts.contains_key(&account) {
            return Err(unknown(account));
        }
        let mut docs = lock(&self.docs);
        let doc = &mut docs.entry(id).or_insert((account, doc)).1;
        // An image that came in before the insert had no document to tell, so the reply reads the size again.
        let _ = doc.refresh();
        let (height, content_width) = (doc.height_px(), doc.content_width());
        let doc_quote = (doc.has_quote(), doc.quote_top());
        let cut = doc.cut();
        drop(docs);
        drop(accounts);
        Ok(json!({
            "doc": id,
            "height": height,
            "width": content_width,
            "has_remote_images": prepared.has_remote_images,
            "paper": doc_paper,
            "dark": doc_dark,
            "already_dark": already_dark,
            "has_quote": doc_quote.0,
            "quote_top": doc_quote.1,
            "cut": cut,
        }))
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn open(dir: &Path) -> Service {
        let config: Config = serde_json::from_value(json!({
            "data_dir": dir, "offline": true, "credentials": "memory",
        }))
        .unwrap();
        Service::open(config, Arc::new(|_: &str| {})).unwrap()
    }

    #[test]
    fn client_id_moves_to_app_file() {
        let dir = std::env::temp_dir().join(format!("mail-service-client-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        let service = open(&dir);
        let number = service.0.sign_in("a@example.com", "pw").unwrap()["account"]
            .as_u64()
            .unwrap() as u32;
        service
            .0
            .get(number)
            .unwrap()
            .with_store(|s| s.set_setting(people::CLIENT_ID, "OLD.apps"))
            .unwrap();
        service.close();
        drop(service);

        let service = open(&dir);
        assert_eq!(service.0.env.app.client_id(), "OLD.apps");
        let stored = service
            .0
            .get(number)
            .unwrap()
            .with_store(|s| s.setting(people::CLIENT_ID));
        assert_eq!(stored.unwrap().as_deref(), Some(""));
        // The secret is in Credential Manager. The client ID stays without accounts.
        service.0.sign_out(number).unwrap();
        service.close();
        drop(service);
        assert_eq!(open(&dir).0.env.app.client_id(), "OLD.apps");
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn minimize_old_emails_defaults_on_and_saves() {
        let dir =
            std::env::temp_dir().join(format!("mail-service-minimize-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        let service = open(&dir);
        let none = BTreeMap::new();
        let reply = service
            .0
            .settings(None, None, None, None, None, None, &none)
            .unwrap();
        assert_eq!(reply["minimize_old_emails"], true);

        let off = BTreeMap::from([("minimize_old_emails".to_owned(), false)]);
        let reply = service
            .0
            .settings(None, None, None, None, None, None, &off)
            .unwrap();
        assert_eq!(reply["minimize_old_emails"], false);
        let stored: Value =
            serde_json::from_slice(&std::fs::read(dir.join(APP_FILE)).unwrap()).unwrap();
        assert_eq!(stored["minimize_old_emails"], false);
        service.close();
        drop(service);
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn default_from_defaults_to_last_used() {
        let dir = std::env::temp_dir().join(format!("mail-service-from-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        let service = open(&dir);
        service.0.sign_in("me@example.com", "pw").unwrap();
        let none = BTreeMap::new();

        let reply = service
            .0
            .settings(None, None, None, None, None, None, &none)
            .unwrap();
        assert_eq!(reply["default_from"], "last_used");
        assert_eq!(reply["last_from"], "");

        let reply = service
            .0
            .settings(None, None, None, None, None, Some("me@example.com"), &none)
            .unwrap();
        assert_eq!(reply["default_from"], "me@example.com");
        let stored: Value =
            serde_json::from_slice(&std::fs::read(dir.join(APP_FILE)).unwrap()).unwrap();
        assert_eq!(stored["default_from"], "me@example.com");
        service.close();
        drop(service);
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn default_from_refuses_unknown_address() {
        let dir =
            std::env::temp_dir().join(format!("mail-service-from-bad-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        let service = open(&dir);
        service.0.sign_in("me@example.com", "pw").unwrap();
        let none = BTreeMap::new();

        let error = service
            .0
            .settings(None, None, None, None, None, Some("x@example.com"), &none)
            .unwrap_err();

        assert_eq!(error.to_string(), "Pick Last used or one of your accounts.");
        let reply = service
            .0
            .settings(None, None, None, None, None, None, &none)
            .unwrap();
        assert_eq!(reply["default_from"], "last_used");
        service.close();
        drop(service);
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn send_records_last_from() {
        let dir = std::env::temp_dir().join(format!("mail-service-last-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        let service = open(&dir);
        service.0.sign_in("me@example.com", "pw").unwrap();
        service.0.sign_in("work@example.com", "pw").unwrap();
        let send: Request = serde_json::from_value(json!({
            "op": "send", "account": 2, "to": ["x@example.com"], "subject": "S", "body": "B",
        }))
        .unwrap();

        service.call(send).unwrap();

        let reply = service
            .0
            .settings(None, None, None, None, None, None, &BTreeMap::new())
            .unwrap();
        assert_eq!(reply["last_from"], "work@example.com");
        service.close();
        drop(service);
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn app_password_of_oauth_account_goes_only_when_pending() {
        let dir = std::env::temp_dir().join(format!("mail-service-pending-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        let service = open(&dir);
        let core = &service.0;
        let account = core.add("x@example.com").unwrap();
        account
            .with_store(|s| s.set_setting("auth", "oauth"))
            .unwrap();
        let folder = core.root.join(account.number().to_string());
        core.env.creds.set("x@example.com", "pw").unwrap();

        // An OAuth folder without the pending mark keeps the credential at start.
        drop(
            Account::open(core.env.clone(), 90, &folder)
                .unwrap()
                .unwrap(),
        );
        assert_eq!(
            core.env.creds.get("x@example.com").unwrap().as_deref(),
            Some("pw")
        );

        // With the mark of a failed delete, the start deletes it and clears the mark.
        account
            .with_store(|s| s.set_setting(account::DELETE_PENDING, "1"))
            .unwrap();
        let again = Account::open(core.env.clone(), 91, &folder)
            .unwrap()
            .unwrap();
        assert_eq!(core.env.creds.get("x@example.com").unwrap(), None);
        let mark = again
            .with_store(|s| s.setting(account::DELETE_PENDING))
            .unwrap();
        assert_eq!(mark.as_deref(), Some(""));
        drop(again);
        service.close();
        drop(service);
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn gmail_address_variants() {
        assert!(same_address(
            "First.Last@gmail.com",
            "firstlast+news@googlemail.com"
        ));
        assert!(same_address("a@Example.com", "A@example.com"));
        assert!(!same_address(
            "first.last@example.com",
            "firstlast@example.com"
        ));
        assert!(!same_address("a+b@example.com", "a@example.com"));
        assert!(!same_address("ab@gmail.com", "ac@gmail.com"));
    }

    #[test]
    fn no_reply_addresses() {
        for address in [
            "noreply@a.com",
            "no-reply@a.com",
            "no_reply+x@a.com",
            "Do-Not-Reply@a.com",
            "donotreply@a.com",
        ] {
            assert!(no_reply(address), "{address}");
        }
        for address in ["nora@a.com", "reply@a.com", "info@noreply.com"] {
            assert!(!no_reply(address), "{address}");
        }
    }
}
