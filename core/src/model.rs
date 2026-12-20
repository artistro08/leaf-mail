//! Types shared by all modules and by the C ABI.

use serde::ser::SerializeStruct;
use serde::{Deserialize, Serialize, Serializer};
use std::str::FromStr;

/// Local row id of a message in the store.
pub type MessageId = i64;

/// Kind of a message. Decides the Smart Inbox section.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum Category {
    /// Mail from a person.
    Personal,
    /// Automatic mail, for example a receipt or an alert.
    Notification,
    /// Bulk mail with an unsubscribe option.
    Newsletter,
    /// Calendar invitation.
    Invitation,
    /// A Gmail emoji reaction to a message of its thread. Lists fold it into that message.
    Reaction,
}

impl Category {
    /// Returns the name used in the database and in JSON.
    pub const fn as_str(self) -> &'static str {
        match self {
            Category::Personal => "personal",
            Category::Notification => "notification",
            Category::Newsletter => "newsletter",
            Category::Invitation => "invitation",
            Category::Reaction => "reaction",
        }
    }
}

impl FromStr for Category {
    type Err = Error;

    fn from_str(s: &str) -> Result<Self> {
        match s {
            "personal" => Ok(Category::Personal),
            "notification" => Ok(Category::Notification),
            "newsletter" => Ok(Category::Newsletter),
            "invitation" => Ok(Category::Invitation),
            "reaction" => Ok(Category::Reaction),
            other => Err(Error::Invalid(format!("unknown category: {other}"))),
        }
    }
}

/// Group in the Smart Inbox. The variant order is the display order.
#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum Section {
    /// Starred threads.
    Pinned,
    /// Priority threads and VIP senders.
    Priority,
    /// Personal mail and invitations.
    People,
    /// Automatic mail.
    Notifications,
    /// Bulk mail.
    Newsletters,
}

/// One row of a message list. A row stands for a whole thread.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct Summary {
    /// Number of the account. The store gives 0, and the service sets it.
    #[serde(default)]
    pub account: u32,
    /// Id of the newest matching message in the thread.
    pub id: MessageId,
    /// Gmail thread id.
    pub thread_id: i64,
    /// Display name of the sender.
    pub from_name: String,
    /// Address of the sender.
    pub from_address: String,
    /// Subject line.
    pub subject: String,
    /// Short text preview.
    pub snippet: String,
    /// Send time, in Unix seconds.
    pub date: i64,
    /// True when the message has no `\Seen` flag.
    pub unread: bool,
    /// True when the message has the `\Flagged` flag.
    pub pinned: bool,
    /// True for a priority thread or a VIP sender.
    pub priority: bool,
    /// Category, after the sender override.
    pub category: Category,
    /// Smart Inbox section. Only set in the Smart view.
    pub section: Option<Section>,
    /// End of the snooze, in Unix seconds.
    pub snoozed_until: Option<i64>,
    /// True when the message has attachments.
    pub has_attachments: bool,
    /// Number of messages of the thread in the store.
    pub thread_count: u32,
    /// True when a message of the thread has the `\Inbox` label.
    pub in_inbox: bool,
    /// Names of the recipients, or their addresses when no name is known. Only set in the Drafts view.
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub to: Vec<String>,
    /// The Gmail id of the draft, as `draft_save` gives it. Only set in the Drafts view.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub draft_id: Option<String>,
    /// The address of the first recipient, for the color and the photo of a draft row. Only set in the Drafts view.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub to_address: Option<String>,
    /// True when the newest message of the thread is one the user sent, after the matching message. The
    /// row then shows its snippet and date, and the app names the sender "Me", as Spark does.
    #[serde(default)]
    pub from_me: bool,
    /// The people of the thread other than the user, newest first, by name (or address with no name), each once
    /// (Spark order 2). The app names the row after them, as Spark does: one by full name, more by first names, and
    /// "Me" when there is nobody else. Empty in Sent and Drafts.
    #[serde(default)]
    pub senders: Vec<String>,
}

/// A list the user can open.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum View {
    /// Inbox, grouped in sections.
    Smart,
    /// Inbox mail from senders that Gatekeeper holds back.
    NewSenders,
    /// Starred mail.
    Pinned,
    /// Mail that is snoozed now.
    Snoozed,
    /// Gmail drafts. They show in no other view.
    Drafts,
    /// Mail the user sent.
    Sent,
    /// Archived mail.
    Done,
    /// Deleted mail.
    Trash,
    /// Gmail Spam folder. Spam shows in no other view.
    Spam,
    /// Mail whose subject, sender or snippet contains the text.
    Search(String),
    /// Mail with this Gmail user label, for example `Work/Clients`.
    Label(String),
}

/// A Gmail user label and the number of its threads.
#[derive(Debug, Clone, PartialEq, Eq, Serialize)]
pub struct Label {
    /// Label name as Gmail shows it. A nested label has its full path, for example `Work/Clients`.
    pub name: String,
    /// Number of threads with the label, without Trash.
    pub count: u32,
}

/// Address of a mail server.
#[derive(Debug, Clone, PartialEq, Eq, Deserialize)]
pub struct ServerConfig {
    /// Host name.
    pub host: String,
    /// TCP port.
    pub port: u16,
    /// True for TLS from the start. False gives plain TCP, which only tests use.
    pub tls: bool,
}

impl ServerConfig {
    /// Gmail IMAP: `imap.gmail.com:993` with TLS.
    pub fn gmail_imap() -> ServerConfig {
        ServerConfig {
            host: "imap.gmail.com".into(),
            port: 993,
            tls: true,
        }
    }

    /// Gmail SMTP: `smtp.gmail.com:465` with TLS.
    pub fn gmail_smtp() -> ServerConfig {
        ServerConfig {
            host: "smtp.gmail.com".into(),
            port: 465,
            tls: true,
        }
    }
}

/// Result type of the crate.
pub type Result<T> = std::result::Result<T, Error>;

/// Error of the core. Serializes to `{"kind": "...", "message": "..."}`.
#[derive(Debug, thiserror::Error)]
pub enum Error {
    /// The server rejected the login.
    #[error("{0}")]
    Auth(String),
    /// The connection failed.
    #[error("{0}")]
    Network(String),
    /// The server sent an unexpected answer.
    #[error("{0}")]
    Protocol(String),
    /// The requested item does not exist.
    #[error("{0}")]
    NotFound(String),
    /// The caller gave a bad value.
    #[error("{0}")]
    Invalid(String),
    /// The local database failed.
    #[error("{0}")]
    Storage(String),
    /// The change can no longer be undone: it went to the server, or its undo token is unknown.
    #[error("{0}")]
    Gone(String),
}

impl Error {
    fn kind(&self) -> &'static str {
        match self {
            Error::Auth(_) => "auth",
            Error::Network(_) => "network",
            Error::Protocol(_) => "protocol",
            Error::NotFound(_) => "not_found",
            Error::Invalid(_) => "invalid",
            Error::Storage(_) => "storage",
            Error::Gone(_) => "gone",
        }
    }
}

impl Serialize for Error {
    fn serialize<S: Serializer>(&self, serializer: S) -> std::result::Result<S::Ok, S::Error> {
        let mut state = serializer.serialize_struct("Error", 2)?;
        state.serialize_field("kind", self.kind())?;
        state.serialize_field("message", &self.to_string())?;
        state.end()
    }
}

impl From<rusqlite::Error> for Error {
    fn from(e: rusqlite::Error) -> Self {
        Error::Storage(e.to_string())
    }
}

impl From<serde_json::Error> for Error {
    fn from(e: serde_json::Error) -> Self {
        Error::Storage(e.to_string())
    }
}
