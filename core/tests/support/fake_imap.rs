//! Fake Gmail IMAP server for tests. Plain TCP on `127.0.0.1`, one thread per connection.
//!
//! Start it with `FakeImap::start(FakeMailbox::new(...))`, connect with `fake.config()`,
//! and change the server data through `fake.state` while a test runs.

use base64::Engine;
use base64::engine::general_purpose::STANDARD;
use mail_core::model::ServerConfig;
use std::io::{BufRead, BufReader, Write};
use std::net::{TcpListener, TcpStream};
use std::sync::{Arc, Mutex};
use std::thread;
use std::time::Duration;

/// Localized name of the `\All` folder. The client must find it by its special-use attribute.
pub const ALL_MAIL: &str = "[Gmail]/Alle Nachrichten";
/// Localized name of the `\Trash` folder.
pub const TRASH: &str = "[Gmail]/Papierkorb";
/// Localized name of the `\Junk` folder.
pub const SPAM: &str = "[Gmail]/Spam";
/// Localized name of the `\Drafts` folder. It shows the messages of All Mail with the `\Draft` label, by the same
/// UIDs (a simplification: Gmail numbers them apart).
pub const DRAFTS: &str = "[Gmail]/Entw&APw-rfe";
/// The XOAUTH2 error challenge of Gmail: `{"status":"400","schemes":"Bearer","scope":"https://mail.google.com/"}`.
pub const XOAUTH2_ERROR: &str = "eyJzdGF0dXMiOiI0MDAiLCJzY2hlbWVzIjoiQmVhcmVyIiwic2NvcGUiOiJodHRwczovL21haWwuZ29vZ2xlLmNvbS8ifQ==";

/// One message on the fake server.
#[derive(Debug, Clone, PartialEq)]
pub struct FakeMessage {
    /// IMAP UID in its folder.
    pub uid: u32,
    /// Full RFC 822 bytes.
    pub raw: Vec<u8>,
    /// Gmail labels, for example `\Inbox`.
    pub labels: Vec<String>,
    /// IMAP flags, for example `\Seen`.
    pub flags: Vec<String>,
    /// `X-GM-THRID`.
    pub thrid: u64,
    /// `X-GM-MSGID`.
    pub msgid: u64,
    /// `INTERNALDATE`, such as `17-Dec-2026 10:03:12 -0500`, or `None` to send none.
    pub internaldate: Option<String>,
    /// `MODSEQ` of the last change.
    pub modseq: u64,
}

impl FakeMessage {
    /// Makes message `uid` in its own thread, with the `\Inbox` label and no flags.
    pub fn new(uid: u32, raw: impl Into<Vec<u8>>) -> FakeMessage {
        FakeMessage {
            uid,
            raw: raw.into(),
            labels: vec!["\\Inbox".into()],
            flags: vec![],
            thrid: 1000 + u64::from(uid),
            msgid: 5000 + u64::from(uid),
            modseq: 1,
            internaldate: None,
        }
    }

    /// Replaces the labels.
    pub fn labels(mut self, labels: &[&str]) -> FakeMessage {
        self.labels = labels.iter().map(ToString::to_string).collect();
        self
    }

    /// Replaces the flags.
    pub fn flags(mut self, flags: &[&str]) -> FakeMessage {
        self.flags = flags.iter().map(ToString::to_string).collect();
        self
    }
}

/// All data of the fake server.
#[derive(Debug, Clone)]
pub struct FakeMailbox {
    /// `UIDVALIDITY` of All Mail.
    pub uidvalidity: u32,
    /// `HIGHESTMODSEQ` of All Mail.
    pub modseq: u64,
    /// UID that the next new message in All Mail gets.
    pub next_uid: u32,
    /// UID that the next message in Spam gets. Each folder numbers its messages apart, as on Gmail.
    pub spam_next_uid: u32,
    /// UID that the next message moved to `INBOX` gets in `INBOX`. The fake keeps no `INBOX` folder, so
    /// this number only shows in `COPYUID`. It starts at 1, so it is often the UID of another All Mail message.
    pub inbox_next_uid: u32,
    /// Messages in All Mail, in UID order.
    pub messages: Vec<FakeMessage>,
    /// Messages in Trash.
    pub trash: Vec<FakeMessage>,
    /// True while Trash is selected: `messages` and `trash` are swapped, so search and move work on Trash.
    pub trash_selected: bool,
    /// Messages in Spam, in UID order.
    pub spam: Vec<FakeMessage>,
    /// When true, `LIST` does not show the `\Junk` folder.
    pub hide_junk: bool,
    /// `UIDVALIDITY` of Spam.
    pub spam_uidvalidity: u32,
    /// When true, `LOGIN` fails with `NO`.
    pub fail_login: bool,
    /// Text after `NO` when `fail_login` is true.
    pub login_error: String,
    /// When set, `LOGIN` of this user fails with `NO`. Other users log in.
    pub reject_user: Option<String>,
    /// Raw bytes sent once before the normal reply to the next command that starts with
    /// the given text, for example `("UID FETCH", b"* 1 FETCH (...)\r\n")`.
    pub inject: Option<(String, Vec<u8>)>,
    /// When true, a `UID FETCH` that asks for a body sends `* BYE` after the first message
    /// and closes the connection.
    pub bye_mid_fetch: bool,
    /// Cuts the connection at the next `APPEND`, after the server stored the draft: `Some(false)` before the
    /// tagged `OK`, `Some(true)` after it with `* BYE`. It is used once.
    pub cut_append: Option<bool>,
    /// Number of `LOGIN` commands the server got.
    pub logins: u32,
    /// While set, every command that starts with the first text gets `NO` and the second text,
    /// for example `("UID STORE", "[THROTTLED] Slow down")`.
    pub refuse: Option<(String, String)>,
    /// A second refusal like `refuse`, for a test that needs two at once.
    pub refuse_also: Option<(String, String)>,
    /// The next command that starts with this text gets no reply. The server sets `stalled` and waits 10 s.
    pub stall: Option<String>,
    /// True after the server stalled a command.
    pub stalled: bool,
    /// When true, `LIST` does not show the `\All` folder, as when "Show in IMAP" is off.
    pub hide_all_mail: bool,
    /// When true, the backfill fetch `(UID INTERNALDATE)` gets `NO`.
    pub fail_internaldate: bool,
    /// When true, the backfill fetch `(UID INTERNALDATE)` gets `* BYE` and the connection closes.
    pub drop_internaldate: bool,
    /// Every command the server got, without its tag. The answer to a continuation request is added as it came.
    pub commands: Vec<String>,
    /// When true, `CAPABILITY` shows `SASL-IR`.
    pub sasl_ir: bool,
    /// Access tokens that `AUTHENTICATE XOAUTH2` refuses. Other tokens log in.
    pub bad_tokens: Vec<String>,
    /// The decoded XOAUTH2 strings that the server got, in order.
    pub xoauth2: Vec<String>,
    /// Number of connections that wait in `IDLE` now.
    pub idling: usize,
}

impl FakeMailbox {
    /// Makes a mailbox with these messages in All Mail.
    pub fn new(messages: Vec<FakeMessage>) -> FakeMailbox {
        FakeMailbox {
            uidvalidity: 1,
            modseq: messages.iter().map(|m| m.modseq).max().unwrap_or(1),
            next_uid: messages.iter().map(|m| m.uid).max().unwrap_or(0) + 1,
            spam_next_uid: 1,
            inbox_next_uid: 1,
            messages,
            trash: vec![],
            trash_selected: false,
            spam: vec![],
            hide_junk: false,
            spam_uidvalidity: 1,
            fail_login: false,
            login_error: "[AUTHENTICATIONFAILED] Invalid credentials".into(),
            reject_user: None,
            inject: None,
            bye_mid_fetch: false,
            cut_append: None,
            logins: 0,
            refuse: None,
            refuse_also: None,
            stall: None,
            stalled: false,
            hide_all_mail: false,
            fail_internaldate: false,
            drop_internaldate: false,
            commands: vec![],
            sasl_ir: true,
            bad_tokens: vec![],
            xoauth2: vec![],
            idling: 0,
        }
    }

    /// Adds a new message in the inbox and returns its UID.
    pub fn add(&mut self, raw: impl Into<Vec<u8>>) -> u32 {
        let uid = self.next_uid;
        self.next_uid += 1;
        self.modseq += 1;
        let mut m = FakeMessage::new(uid, raw);
        m.modseq = self.modseq;
        self.messages.push(m);
        uid
    }

    /// Returns the message with this UID in All Mail.
    pub fn get(&self, uid: u32) -> Option<&FakeMessage> {
        self.messages.iter().find(|m| m.uid == uid)
    }

    /// Adds a message to Spam with a new UID and returns the UID.
    pub fn add_spam(&mut self, raw: impl Into<Vec<u8>>) -> u32 {
        let uid = self.spam_next_uid;
        self.spam_next_uid += 1;
        let mut m = FakeMessage::new(uid, raw).labels(&[]);
        m.msgid = 900_000_000 + u64::from(uid);
        // Spam numbers its UIDs apart, so the thread id must not follow the UID, as in All Mail.
        m.thrid = 900_000_000 + u64::from(uid);
        self.spam.push(m);
        uid
    }

    /// Deletes a message from All Mail, as another client would.
    pub fn delete(&mut self, uid: u32) {
        self.messages.retain(|m| m.uid != uid);
    }

    /// Replaces the labels of a message and gives it a new `MODSEQ`.
    pub fn set_labels(&mut self, uid: u32, labels: &[&str]) {
        self.modseq += 1;
        let modseq = self.modseq;
        if let Some(m) = self.messages.iter_mut().find(|m| m.uid == uid) {
            m.labels = labels.iter().map(ToString::to_string).collect();
            m.modseq = modseq;
        }
    }

    /// Replaces the flags of a message and gives it a new `MODSEQ`, as another client does.
    pub fn set_flags(&mut self, uid: u32, flags: &[&str]) {
        self.modseq += 1;
        let modseq = self.modseq;
        if let Some(m) = self.messages.iter_mut().find(|m| m.uid == uid) {
            m.flags = flags.iter().map(ToString::to_string).collect();
            m.modseq = modseq;
        }
    }

    /// Moves a message from All Mail to Spam with a new Spam UID, as "Report spam" in another client does.
    pub fn move_to_spam(&mut self, uid: u32) {
        let Some(at) = self.messages.iter().position(|m| m.uid == uid) else {
            return;
        };
        let mut m = self.messages.remove(at);
        m.uid = self.spam_next_uid;
        self.spam_next_uid += 1;
        m.labels = vec![];
        self.spam.push(m);
    }

    /// Changes `UIDVALIDITY` and gives every message a new UID, as a server rebuild does.
    pub fn bump_uidvalidity(&mut self) {
        self.uidvalidity += 1;
        for m in &mut self.messages {
            m.uid = self.next_uid;
            self.next_uid += 1;
        }
    }
}

/// A running fake server.
pub struct FakeImap {
    /// TCP port on `127.0.0.1`.
    pub port: u16,
    /// Server data. Tests change it to simulate other clients.
    pub state: Arc<Mutex<FakeMailbox>>,
}

impl FakeImap {
    /// Starts the server on a free port.
    pub fn start(mailbox: FakeMailbox) -> FakeImap {
        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        let port = listener.local_addr().unwrap().port();
        let state = Arc::new(Mutex::new(mailbox));
        let shared = state.clone();
        thread::spawn(move || {
            for stream in listener.incoming().flatten() {
                let state = shared.clone();
                thread::spawn(move || serve(stream, &state));
            }
        });
        FakeImap { port, state }
    }

    /// Plain TCP config for this server.
    pub fn config(&self) -> ServerConfig {
        ServerConfig {
            host: "127.0.0.1".into(),
            port: self.port,
            tls: false,
        }
    }

    /// Locks the server data.
    pub fn mailbox(&self) -> std::sync::MutexGuard<'_, FakeMailbox> {
        self.state.lock().unwrap()
    }
}

fn serve(stream: TcpStream, state: &Mutex<FakeMailbox>) {
    let mut out = stream.try_clone().unwrap();
    let mut reader = BufReader::new(stream);
    let _ = out.write_all(b"* OK Fake Gmail ready\r\n");
    let mut line = String::new();
    // True while the connection has the Spam folder selected.
    let mut junk = false;
    // True while the connection has the Drafts folder selected.
    let mut drafts = false;
    loop {
        line.clear();
        match reader.read_line(&mut line) {
            Ok(0) | Err(_) => return,
            Ok(_) => {}
        }
        let (tag, rest) = line
            .trim_end()
            .split_once(' ')
            .unwrap_or((line.trim_end(), ""));
        let mut mb = state.lock().unwrap();
        mb.commands.push(rest.to_string());
        let upper = rest.to_ascii_uppercase();
        if upper.starts_with("AUTHENTICATE XOAUTH2") {
            drop(mb);
            if !xoauth2(tag, rest, &mut reader, &mut out, state) {
                return;
            }
            continue;
        }
        if mb.stall.as_ref().is_some_and(|p| upper.starts_with(p)) {
            mb.stall = None;
            mb.stalled = true;
            drop(mb);
            thread::sleep(Duration::from_secs(10));
            continue;
        }
        let refusal = [&mb.refuse, &mb.refuse_also]
            .into_iter()
            .flatten()
            .find(|(p, _)| upper.starts_with(p));
        if let Some((_, text)) = refusal {
            let reply = format!("{tag} NO {text}\r\n");
            drop(mb);
            if out.write_all(reply.as_bytes()).is_err() {
                return;
            }
            continue;
        }
        if upper.starts_with("APPEND ") {
            drop(mb);
            if !append(tag, rest, &mut reader, &mut out, state) {
                return;
            }
            continue;
        }
        if upper == "IDLE" {
            drop(mb);
            if !idle(tag, &mut reader, &mut out, state) {
                return;
            }
            continue;
        }
        let mut bytes = match mb.inject.take() {
            Some((prefix, raw)) if rest.to_ascii_uppercase().starts_with(&prefix) => raw,
            other => {
                mb.inject = other;
                vec![]
            }
        };
        let reply = handle(tag, rest, &mut mb, &mut junk, &mut drafts);
        drop(mb);
        bytes.extend(reply.bytes);
        if out.write_all(&bytes).is_err() || reply.close {
            return;
        }
    }
}

/// Runs `IDLE` as Gmail does: `+ idling`, then one `* n EXISTS` once the mailbox changes (a new message or a flag or
/// label change), until the client sends `DONE`. Gives false when the connection ended.
fn idle(
    tag: &str,
    reader: &mut BufReader<TcpStream>,
    out: &mut TcpStream,
    state: &Mutex<FakeMailbox>,
) -> bool {
    let seen = |mb: &FakeMailbox| (mb.modseq, mb.messages.len());
    let start = {
        let mut mb = state.lock().unwrap();
        mb.idling += 1;
        seen(&mb)
    };
    if out.write_all(b"+ idling\r\n").is_err() {
        state.lock().unwrap().idling -= 1;
        return false;
    }
    let _ = reader
        .get_ref()
        .set_read_timeout(Some(Duration::from_millis(50)));
    let mut told = false;
    // A read that times out keeps its part of the line here, so `DONE` is whole on the next read.
    let mut line = String::new();
    let done = loop {
        match reader.read_line(&mut line) {
            Ok(0) => break false,
            Ok(_) if line.trim_end().eq_ignore_ascii_case("DONE") => break true,
            Ok(_) => line.clear(),
            Err(e)
                if matches!(
                    e.kind(),
                    std::io::ErrorKind::WouldBlock | std::io::ErrorKind::TimedOut
                ) => {}
            Err(_) => break false,
        }
        let mb = state.lock().unwrap();
        if !told && seen(&mb) != start {
            let exists = format!("* {} EXISTS\r\n", mb.messages.len());
            drop(mb);
            if out.write_all(exists.as_bytes()).is_err() {
                break false;
            }
            told = true;
        }
    };
    let _ = reader.get_ref().set_read_timeout(None);
    state.lock().unwrap().idling -= 1;
    done && out
        .write_all(format!("{tag} OK IDLE terminated\r\n").as_bytes())
        .is_ok()
}

/// Reads one line of the client for a continuation request, and records it. Gives `None` at the end.
fn answer(reader: &mut BufReader<TcpStream>, state: &Mutex<FakeMailbox>) -> Option<String> {
    let mut line = String::new();
    match reader.read_line(&mut line) {
        Ok(0) | Err(_) => None,
        Ok(_) => {
            let line = line.trim_end().to_string();
            state.lock().unwrap().commands.push(line.clone());
            Some(line)
        }
    }
}

/// Runs `AUTHENTICATE XOAUTH2` as Gmail does: the initial response comes with the command (SASL-IR) or after an
/// empty continuation request. A refused token gets the base64 JSON error challenge, then, after the empty answer
/// of the client, `NO`. Gives false when the connection ended.
fn xoauth2(
    tag: &str,
    rest: &str,
    reader: &mut BufReader<TcpStream>,
    out: &mut TcpStream,
    state: &Mutex<FakeMailbox>,
) -> bool {
    let initial = match rest.split_whitespace().nth(2) {
        Some(initial) => initial.to_string(),
        None => {
            if out.write_all(b"+ \r\n").is_err() {
                return false;
            }
            let Some(line) = answer(reader, state) else {
                return false;
            };
            line
        }
    };
    let decoded = STANDARD
        .decode(&initial)
        .ok()
        .and_then(|b| String::from_utf8(b).ok())
        .unwrap_or_default();
    let ok = {
        let mut mb = state.lock().unwrap();
        mb.logins += 1;
        mb.xoauth2.push(decoded.clone());
        let token = decoded
            .split('\x01')
            .find_map(|p| p.strip_prefix("auth=Bearer "))
            .unwrap_or_default();
        decoded.starts_with("user=")
            && decoded.ends_with("\x01\x01")
            && !token.is_empty()
            && !mb.bad_tokens.iter().any(|t| t == token)
    };
    if ok {
        return out
            .write_all(format!("{tag} OK Success\r\n").as_bytes())
            .is_ok();
    }
    if out
        .write_all(format!("+ {XOAUTH2_ERROR}\r\n").as_bytes())
        .is_err()
        || answer(reader, state).is_none()
    {
        return false;
    }
    out.write_all(
        format!("{tag} NO [AUTHENTICATIONFAILED] Invalid credentials (Failure)\r\n").as_bytes(),
    )
    .is_ok()
}

/// Runs `APPEND <folder> (<flags>) {n}`: asks for the literal, reads it, and adds a draft to All Mail with the
/// `\Draft` label. Only the Drafts folder takes appends. Gives false when the connection ended.
fn append(
    tag: &str,
    rest: &str,
    reader: &mut BufReader<TcpStream>,
    out: &mut TcpStream,
    state: &Mutex<FakeMailbox>,
) -> bool {
    use std::io::Read;
    let len: usize = rest
        .rsplit_once('{')
        .and_then(|(_, n)| n.trim_end_matches('}').parse().ok())
        .unwrap_or(0);
    if !rest.contains(DRAFTS) || out.write_all(b"+ Ready for literal data\r\n").is_err() {
        let _ = out.write_all(format!("{tag} NO [TRYCREATE] no such folder\r\n").as_bytes());
        return true;
    }
    let mut raw = vec![0; len];
    let mut end = String::new();
    if reader.read_exact(&mut raw).is_err() || reader.read_line(&mut end).is_err() {
        return false;
    }
    let flags: Vec<String> = rest
        .split_once('(')
        .and_then(|(_, f)| f.split_once(')'))
        .map(|(f, _)| f.split_whitespace().map(str::to_string).collect())
        .unwrap_or_default();
    let (uid, cut) = {
        let mut mb = state.lock().unwrap();
        let uid = mb.next_uid;
        mb.next_uid += 1;
        mb.modseq += 1;
        let mut m = FakeMessage::new(uid, raw).labels(&["\\Draft"]);
        m.flags = flags;
        m.modseq = mb.modseq;
        mb.messages.push(m);
        (uid, mb.cut_append.take())
    };
    match cut {
        Some(false) => return false,
        Some(true) => {
            let _ = out.write_all(
                format!("{tag} OK [APPENDUID 1 {uid}] APPEND completed\r\n* BYE closing\r\n")
                    .as_bytes(),
            );
            return false;
        }
        None => {}
    }
    out.write_all(format!("{tag} OK [APPENDUID 1 {uid}] APPEND completed\r\n").as_bytes())
        .is_ok()
}

/// True for a message with the `\Draft` label.
fn is_draft(m: &FakeMessage) -> bool {
    m.labels.iter().any(|l| l == "\\Draft")
}

/// Applies the `X-GM-RAW` criteria of a `UID SEARCH`. Only `from:<address>` and `in:inbox` are known.
/// Other searches match every message.
fn gm_raw_matches(command: &str, m: &FakeMessage) -> bool {
    let Some((_, query)) = command.split_once("X-GM-RAW ") else {
        return true;
    };
    let raw = String::from_utf8_lossy(&m.raw).to_lowercase();
    let from_line = raw.lines().find(|l| l.starts_with("from:")).unwrap_or("");
    let query = query.trim().trim_matches('"').replace("\\\"", "\"");
    query
        .split_whitespace()
        .all(|term| match term.to_lowercase().split_once(':') {
            Some(("from", address)) => from_line.contains(address.trim_matches('"')),
            Some(("in", "inbox")) => m.labels.iter().any(|l| l == "\\Inbox"),
            _ => panic!("fake IMAP does not know the search term {term}"),
        })
}

struct Reply {
    bytes: Vec<u8>,
    close: bool,
}

fn handle(
    tag: &str,
    rest: &str,
    mb: &mut FakeMailbox,
    junk: &mut bool,
    drafts: &mut bool,
) -> Reply {
    let mut out = Vec::new();
    let words: Vec<&str> = rest.split_whitespace().collect();
    let verb = words
        .first()
        .map(|w| w.to_ascii_uppercase())
        .unwrap_or_default();
    let sub = words
        .get(1)
        .map(|w| w.to_ascii_uppercase())
        .unwrap_or_default();
    let ok = |out: &mut Vec<u8>| out.extend(format!("{tag} OK done\r\n").as_bytes());
    if verb == "LOGIN" {
        mb.logins += 1;
    }
    match (verb.as_str(), sub.as_str()) {
        ("CAPABILITY", _) => {
            let sasl_ir = if mb.sasl_ir { " SASL-IR" } else { "" };
            out.extend(
                format!("* CAPABILITY IMAP4rev1 X-GM-EXT-1 CONDSTORE UIDPLUS MOVE SPECIAL-USE AUTH=XOAUTH2{sasl_ir}\r\n")
                    .as_bytes(),
            );
            ok(&mut out);
        }
        ("LOGIN", _)
            if mb.fail_login
                || mb
                    .reject_user
                    .as_ref()
                    .is_some_and(|user| rest.contains(user.as_str())) =>
        {
            out.extend(format!("{tag} NO {}\r\n", mb.login_error).as_bytes());
        }
        ("LOGIN", _) | ("NOOP", _) => ok(&mut out),
        ("LIST", _) => {
            out.extend(b"* LIST (\\HasNoChildren) \"/\" \"INBOX\"\r\n");
            if !mb.hide_all_mail {
                out.extend(
                    format!("* LIST (\\All \\HasNoChildren) \"/\" \"{ALL_MAIL}\"\r\n").as_bytes(),
                );
            }
            out.extend(
                format!("* LIST (\\HasNoChildren \\Trash) \"/\" \"{TRASH}\"\r\n").as_bytes(),
            );
            if !mb.hide_junk {
                out.extend(
                    format!("* LIST (\\HasNoChildren \\Junk) \"/\" \"{SPAM}\"\r\n").as_bytes(),
                );
            }
            out.extend(
                format!("* LIST (\\HasNoChildren \\Drafts) \"/\" \"{DRAFTS}\"\r\n").as_bytes(),
            );
            ok(&mut out);
        }
        ("SELECT" | "EXAMINE", _) if rest.contains(TRASH) => {
            *junk = false;
            *drafts = false;
            if !mb.trash_selected {
                let mb = &mut *mb;
                std::mem::swap(&mut mb.messages, &mut mb.trash);
                mb.trash_selected = true;
            }
            out.extend(format!("* {} EXISTS\r\n", mb.messages.len()).as_bytes());
            out.extend(format!("{tag} OK [READ-WRITE] selected\r\n").as_bytes());
        }
        ("SELECT" | "EXAMINE", _)
            if mb.trash_selected && {
                let mb = &mut *mb;
                std::mem::swap(&mut mb.messages, &mut mb.trash);
                mb.trash_selected = false;
                false
            } =>
        {
            unreachable!()
        }
        ("SELECT" | "EXAMINE", _) if rest.contains(DRAFTS) => {
            *junk = false;
            *drafts = true;
            let count = mb.messages.iter().filter(|m| is_draft(m)).count();
            out.extend(
                format!("* {count} EXISTS\r\n* OK [UIDVALIDITY 1] UIDs valid\r\n").as_bytes(),
            );
            out.extend(format!("{tag} OK [READ-WRITE] selected\r\n").as_bytes());
        }
        ("SELECT" | "EXAMINE", _) if rest.contains(SPAM) => {
            *drafts = false;
            *junk = true;
            out.extend(format!("* {} EXISTS\r\n", mb.spam.len()).as_bytes());
            out.extend(
                format!("* OK [UIDVALIDITY {}] UIDs valid\r\n", mb.spam_uidvalidity).as_bytes(),
            );
            out.extend(format!("{tag} OK [READ-WRITE] selected\r\n").as_bytes());
        }
        ("SELECT" | "EXAMINE", _) if rest.contains(ALL_MAIL) => {
            *junk = false;
            *drafts = false;
            out.extend(format!("* {} EXISTS\r\n", mb.messages.len()).as_bytes());
            out.extend(format!("* OK [UIDVALIDITY {}] UIDs valid\r\n", mb.uidvalidity).as_bytes());
            out.extend(format!("* OK [UIDNEXT {}] Predicted next UID\r\n", mb.next_uid).as_bytes());
            out.extend(format!("* OK [HIGHESTMODSEQ {}]\r\n", mb.modseq).as_bytes());
            out.extend(format!("{tag} OK [READ-WRITE] selected\r\n").as_bytes());
        }
        ("UID", "SEARCH") => {
            // `*` is the highest UID in the folder, so `n:*` always gives that UID.
            let folder = if *junk { &mb.spam } else { &mb.messages };
            let max = folder.iter().map(|m| m.uid).max().unwrap_or(0);
            let arg = |name: &str| match words.get(2) {
                Some(w) if w.eq_ignore_ascii_case(name) => words.get(3).copied(),
                _ => None,
            };
            let (set, msgid, label) = (arg("UID"), arg("X-GM-MSGID"), arg("X-GM-LABELS"));
            let label = label.map(|l| l.trim_matches('"').replace("\\\\", "\\"));
            // `HEADER Message-ID "<id>"`: the raw text has the value.
            let header = match words.get(2) {
                Some(w) if w.eq_ignore_ascii_case("HEADER") => {
                    words.get(4).map(|v| v.trim_matches('"'))
                }
                _ => None,
            };
            let uids: Vec<String> = folder
                .iter()
                .filter(|m| !*drafts || is_draft(m))
                .filter(|m| label.as_ref().is_none_or(|l| m.labels.contains(l)))
                .filter(|m| gm_raw_matches(rest, m))
                .filter(|m| set.is_none_or(|set| in_set(set, m.uid, max)))
                .filter(|m| msgid.is_none_or(|id| id == m.msgid.to_string()))
                .filter(|m| header.is_none_or(|v| String::from_utf8_lossy(&m.raw).contains(v)))
                .map(|m| m.uid.to_string())
                .collect();
            out.extend(
                format!("* SEARCH {}\r\n", uids.join(" "))
                    .trim_end()
                    .as_bytes(),
            );
            out.extend(b"\r\n");
            ok(&mut out);
        }
        ("UID", "FETCH") => return fetch(tag, rest, mb, *junk, *drafts),
        ("FETCH", _) if rest.to_ascii_uppercase().ends_with("(UID)") => {
            // Message numbers count from 1 in UID order.
            let folder = if *junk { &mb.spam } else { &mb.messages };
            let count = folder.len() as u32;
            for (i, m) in folder.iter().enumerate() {
                if in_set(&sub, i as u32 + 1, count) {
                    out.extend(format!("* {} FETCH (UID {})\r\n", i + 1, m.uid).as_bytes());
                }
            }
            ok(&mut out);
        }
        ("UID", "STORE") => {
            let set = words.get(2).copied().unwrap_or("");
            let op = words.get(3).copied().unwrap_or("");
            let value = rest[rest.find('(').unwrap_or(0)..]
                .trim_matches(|c| c == '(' || c == ')' || c == '"')
                .to_string();
            mb.modseq += 1;
            let modseq = mb.modseq;
            let max = mb.next_uid;
            let only_drafts = *drafts;
            for (i, m) in mb.messages.iter_mut().enumerate() {
                if !in_set(set, m.uid, max) || (only_drafts && !is_draft(m)) {
                    continue;
                }
                let list = if op.contains("LABELS") {
                    &mut m.labels
                } else {
                    &mut m.flags
                };
                list.retain(|v| v != &value);
                if op.starts_with('+') {
                    list.push(value.clone());
                }
                m.modseq = modseq;
                let line = format!(
                    "* {} FETCH (UID {} FLAGS ({}) MODSEQ ({modseq}))\r\n",
                    i + 1,
                    m.uid,
                    m.flags.join(" ")
                );
                out.extend(line.as_bytes());
            }
            ok(&mut out);
        }
        ("UID", "MOVE") if [TRASH, SPAM, "\"INBOX\""].iter().any(|f| rest.contains(f)) => {
            let set = words.get(2).copied().unwrap_or("");
            let max = if *junk { mb.spam_next_uid } else { mb.next_uid };
            let source = if *junk {
                &mut mb.spam
            } else {
                &mut mb.messages
            };
            let mut seqs = vec![];
            let mut moved = vec![];
            for (i, m) in source.iter().enumerate() {
                if in_set(set, m.uid, max) {
                    seqs.push(i + 1);
                    moved.push(m.clone());
                }
            }
            source.retain(|m| !in_set(set, m.uid, max));
            // Trash keeps the UID, as before. Spam and the inbox give a new UID, as Gmail does. `COPYUID`
            // gives the UID in the target folder: for `INBOX`, not the UID in All Mail.
            let (mut from, mut to) = (vec![], vec![]);
            for mut m in moved {
                from.push(m.uid.to_string());
                if rest.contains(TRASH) {
                    to.push(m.uid.to_string());
                    mb.trash.push(m);
                    continue;
                }
                mb.modseq += 1;
                m.modseq = mb.modseq;
                m.labels.retain(|l| l != "\\Inbox");
                if rest.contains(SPAM) {
                    m.uid = mb.spam_next_uid;
                    mb.spam_next_uid += 1;
                    to.push(m.uid.to_string());
                    mb.spam.push(m);
                } else {
                    to.push(mb.inbox_next_uid.to_string());
                    mb.inbox_next_uid += 1;
                    m.uid = mb.next_uid;
                    mb.next_uid += 1;
                    m.labels.push("\\Inbox".into());
                    // From Trash, the message goes back to All Mail, which is swapped out while Trash is selected.
                    if mb.trash_selected {
                        mb.trash.push(m);
                    } else {
                        mb.messages.push(m);
                    }
                }
            }
            let (from, to) = (from.join(","), to.join(","));
            let validity = if rest.contains(SPAM) {
                mb.spam_uidvalidity
            } else {
                mb.uidvalidity
            };
            out.extend(format!("* OK [COPYUID {validity} {from} {to}]\r\n").as_bytes());
            for seq in seqs.iter().rev() {
                out.extend(format!("* {seq} EXPUNGE\r\n").as_bytes());
            }
            ok(&mut out);
        }
        ("UID", "EXPUNGE") if *drafts => {
            let set = words.get(2).copied().unwrap_or("");
            let max = mb.next_uid;
            let gone = |m: &FakeMessage| {
                is_draft(m) && in_set(set, m.uid, max) && m.flags.iter().any(|f| f == "\\Deleted")
            };
            let seqs: Vec<usize> = (0..mb.messages.len())
                .filter(|&i| gone(&mb.messages[i]))
                .collect();
            mb.messages.retain(|m| !gone(m));
            for seq in seqs.iter().rev() {
                out.extend(format!("* {} EXPUNGE\r\n", seq + 1).as_bytes());
            }
            ok(&mut out);
        }
        ("LOGOUT", _) => {
            out.extend(format!("* BYE logging out\r\n{tag} OK done\r\n").as_bytes());
            return Reply {
                bytes: out,
                close: true,
            };
        }
        _ => out.extend(format!("{tag} BAD unknown command\r\n").as_bytes()),
    }
    Reply {
        bytes: out,
        close: false,
    }
}

fn fetch(tag: &str, rest: &str, mb: &FakeMailbox, junk: bool, drafts: bool) -> Reply {
    let set = rest.split_whitespace().nth(2).unwrap_or("");
    let upper = rest.to_ascii_uppercase();
    // The backfill of received times asks for `(UID INTERNALDATE)` only.
    if upper.contains("(UID INTERNALDATE)") && mb.fail_internaldate {
        return Reply {
            bytes: format!("{tag} NO backfill refused\r\n").into_bytes(),
            close: false,
        };
    }
    if upper.contains("(UID INTERNALDATE)") && mb.drop_internaldate {
        return Reply {
            bytes: b"* BYE server shutting down\r\n".to_vec(),
            close: true,
        };
    }
    let since: u64 = upper
        .split("CHANGEDSINCE ")
        .nth(1)
        .and_then(|s| s.trim_end_matches(')').trim().parse().ok())
        .unwrap_or(0);
    let header = upper.contains("BODY.PEEK[HEADER]");
    let full = upper.contains("BODY.PEEK[]");
    let mut out = Vec::new();
    let mut sent = 0;
    let folder = if junk { &mb.spam } else { &mb.messages };
    for (i, m) in folder.iter().enumerate() {
        let max = if junk { mb.spam_next_uid } else { mb.next_uid };
        if !in_set(set, m.uid, max) || m.modseq <= since || (drafts && !is_draft(m)) {
            continue;
        }
        if mb.bye_mid_fetch && (header || full) && sent == 1 {
            out.extend(b"* BYE server shutting down\r\n");
            return Reply {
                bytes: out,
                close: true,
            };
        }
        let labels: Vec<String> = m
            .labels
            .iter()
            .map(|l| format!("\"{}\"", l.replace('\\', "\\\\").replace('"', "\\\"")))
            .collect();
        out.extend(
            format!(
                "* {} FETCH (UID {} FLAGS ({}) X-GM-LABELS ({}) X-GM-THRID {} X-GM-MSGID {} MODSEQ ({})",
                i + 1,
                m.uid,
                m.flags.join(" "),
                labels.join(" "),
                m.thrid,
                m.msgid,
                m.modseq
            )
            .as_bytes(),
        );
        if let Some(date) = &m.internaldate {
            out.extend(format!(" INTERNALDATE \"{date}\"").as_bytes());
        }
        let body = if full {
            Some(("BODY[]", &m.raw[..]))
        } else if header {
            let end = m
                .raw
                .windows(4)
                .position(|w| w == b"\r\n\r\n")
                .map_or(m.raw.len(), |p| p + 4);
            Some(("BODY[HEADER]", &m.raw[..end]))
        } else {
            None
        };
        if let Some((name, bytes)) = body {
            out.extend(format!(" {name} {{{}}}\r\n", bytes.len()).as_bytes());
            out.extend(bytes);
        }
        out.extend(b")\r\n");
        sent += 1;
    }
    out.extend(format!("{tag} OK done\r\n").as_bytes());
    Reply {
        bytes: out,
        close: false,
    }
}

/// True when `uid` is in an IMAP UID set such as `1,5,9:12` or `3:*`.
fn in_set(set: &str, uid: u32, next_uid: u32) -> bool {
    let num = |s: &str| {
        if s == "*" {
            next_uid
        } else {
            s.parse().unwrap_or(0)
        }
    };
    set.split(',').any(|part| match part.split_once(':') {
        Some((a, b)) => {
            let (a, b) = (num(a), num(b));
            (a.min(b)..=a.max(b)).contains(&uid)
        }
        None => num(part) == uid,
    })
}
