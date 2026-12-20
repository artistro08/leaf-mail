//! Small IMAP client for Gmail. It sends only the commands that the sync and the actions need.

use crate::model::{Error, Result, ServerConfig};
use base64::Engine;
use base64::alphabet::IMAP_MUTF7;
use base64::engine::{DecodePaddingMode, GeneralPurpose, GeneralPurposeConfig};
use rustls::pki_types::ServerName;
use rustls::{ClientConfig, ClientConnection, StreamOwned};
use rustls_platform_verifier::ConfigVerifierExt;
use std::io::{BufRead, BufReader, ErrorKind, Read, Write};
use std::net::{TcpStream, ToSocketAddrs};
use std::sync::Arc;
use std::time::{Duration, Instant};

const CONNECT_TIMEOUT: Duration = Duration::from_secs(30);
const IO_TIMEOUT: Duration = Duration::from_secs(60);
/// Longest read of one step of an IDLE wait. After each step the wait checks whether the account stopped.
const IDLE_TICK: Duration = Duration::from_secs(30);
/// Longest response line that the client accepts.
const MAX_LINE: u64 = 1 << 20;
/// Largest literal that the client accepts. Gmail messages are at most 50 MB.
const MAX_LITERAL: u64 = 64 << 20;
/// Deepest list nesting that the parser accepts.
const MAX_DEPTH: usize = 32;
/// Longest server text that an error message keeps.
const MAX_ERROR_TEXT: usize = 200;

/// Items that every fetch asks for.
const META: &str = "UID FLAGS X-GM-LABELS X-GM-THRID X-GM-MSGID INTERNALDATE";

trait Stream: Read + Write + Send {}
impl<T: Read + Write + Send> Stream for T {}

/// A logged-in connection to Gmail IMAP. All actions run on the All Mail folder. A step in the Spam folder
/// selects All Mail again when it ends.
pub struct Imap {
    conn: BufReader<Box<dyn Stream>>,
    /// A second handle of the TCP socket. A shutdown on it stops a command that waits for the server.
    socket: TcpStream,
    tag: u32,
    all_mail: String,
    trash: String,
    /// The Spam folder, or `None` when the server shows none.
    junk: Option<String>,
    /// The Drafts folder, or `None` when the server shows none.
    drafts: Option<String>,
    /// The longest wait for each read and write of the connection.
    timeout: Duration,
}

/// State of All Mail after `SELECT`.
pub(crate) struct Selected {
    /// Number of messages in the folder.
    pub(crate) exists: u32,
    pub(crate) uidvalidity: u32,
    pub(crate) highest_modseq: u64,
}

/// The part of the message that a fetch returns.
pub(crate) enum Part {
    Header,
    Full,
}

/// What the sync reads from the Spam folder.
pub(crate) struct SpamRead {
    /// `UIDVALIDITY` of Spam.
    pub(crate) uidvalidity: u32,
    /// True when `UIDVALIDITY` changed, so the stored spam UIDs mean nothing.
    pub(crate) reset: bool,
    /// UIDs of the newest messages, in ascending order.
    pub(crate) uids: Vec<u32>,
    /// Headers of the messages that the store does not have.
    pub(crate) headers: Vec<Fetched>,
}

/// One message of a `UID FETCH` response.
pub(crate) struct Fetched {
    pub(crate) uid: u32,
    pub(crate) msgid: u64,
    pub(crate) thrid: u64,
    pub(crate) flags: Vec<String>,
    pub(crate) labels: Vec<String>,
    pub(crate) body: Option<Vec<u8>>,
    /// The time Gmail received the message (`INTERNALDATE`) in Unix seconds. The list sorts by it.
    pub(crate) received: Option<i64>,
}

impl Imap {
    /// Connects, logs in, finds the All Mail, Trash and Spam folders, and selects All Mail.
    ///
    /// The folders are found by their special-use attributes `\All`, `\Trash` and `\Junk`,
    /// because Gmail translates their names. A login `NO` gives `Error::Auth`.
    pub fn connect(cfg: &ServerConfig, email: &str, password: &str) -> Result<Imap> {
        Imap::connect_timed(cfg, email, password, IO_TIMEOUT)
    }

    /// Connects as `connect` does, but logs in with SASL XOAUTH2 and a Google access token. A refused token
    /// gives `Error::Auth`.
    pub fn connect_oauth(cfg: &ServerConfig, email: &str, token: &str) -> Result<Imap> {
        Imap::connect_oauth_timed(cfg, email, token, IO_TIMEOUT)
    }

    /// Connects as `connect` does, with `timeout` as the longest connect and the longest wait for each read and
    /// write. The IDLE connection uses a short one, so a stop during its connect ends soon.
    pub(crate) fn connect_timed(
        cfg: &ServerConfig,
        email: &str,
        password: &str,
        timeout: Duration,
    ) -> Result<Imap> {
        Imap::open_with(cfg, timeout, |imap| imap.login(email, password))
    }

    /// Connects as `connect_oauth` does, with the `timeout` of `connect_timed`.
    pub(crate) fn connect_oauth_timed(
        cfg: &ServerConfig,
        email: &str,
        token: &str,
        timeout: Duration,
    ) -> Result<Imap> {
        Imap::open_with(cfg, timeout, |imap| imap.xoauth2(email, token))
    }

    fn open_with(
        cfg: &ServerConfig,
        timeout: Duration,
        login: impl FnOnce(&mut Imap) -> Result<()>,
    ) -> Result<Imap> {
        let (conn, socket) = open(cfg, timeout)?;
        let mut imap = Imap {
            conn: BufReader::new(conn),
            socket,
            tag: 0,
            all_mail: String::new(),
            trash: String::new(),
            junk: None,
            drafts: None,
            timeout,
        };
        let greeting = imap.read_response()?;
        if is_bye(&greeting) {
            return Err(Error::Network(format!(
                "server refused: {}",
                lossy(&greeting)
            )));
        }
        if !greeting.starts_with(b"* OK") {
            return Err(Error::Protocol(format!(
                "unexpected greeting: {}",
                lossy(&greeting)
            )));
        }
        login(&mut imap)?;

        let folders = imap.command(r#"LIST "" "*""#)?;
        // Gmail lists All Mail only when "Show in IMAP" is on for it.
        imap.all_mail = special_use(&folders, "\\All").ok_or_else(|| {
            Error::Protocol("Turn on Show in IMAP for All Mail in Gmail settings.".into())
        })?;
        imap.trash = special_use(&folders, "\\Trash")
            .ok_or_else(|| Error::Protocol("server has no \\Trash folder".into()))?;
        // Spam is optional. Without it, the sync skips Spam.
        imap.junk = special_use(&folders, "\\Junk");
        // Drafts is optional too. Without it, only the draft calls fail.
        imap.drafts = special_use(&folders, "\\Drafts");
        imap.select()?;
        Ok(imap)
    }

    fn login(&mut self, email: &str, password: &str) -> Result<()> {
        let (status, text, _) =
            self.exchange(&format!("LOGIN {} {}", quote(email)?, quote(password)?))?;
        login_result("LOGIN", &status, text)
    }

    /// Logs in with `AUTHENTICATE XOAUTH2`. With `SASL-IR`, the initial response goes with the command, else
    /// after the continuation request. A refused token gets a continuation request with the error of Gmail as
    /// base64 JSON: an empty line answers it, then the tagged `NO` comes.
    fn xoauth2(&mut self, email: &str, token: &str) -> Result<()> {
        let sasl_ir = self.command("CAPABILITY")?.iter().any(|line| {
            lossy(line)
                .split_whitespace()
                .any(|w| w.eq_ignore_ascii_case("SASL-IR"))
        });
        let initial = crate::oauth::xoauth2(email, token);
        self.tag += 1;
        let tag = format!("a{} ", self.tag);
        match sasl_ir {
            true => self.write_line(&format!("{tag}AUTHENTICATE XOAUTH2 {initial}"))?,
            false => self.write_line(&format!("{tag}AUTHENTICATE XOAUTH2"))?,
        }
        let mut sent = sasl_ir;
        let mut requests = 0;
        loop {
            let response = self.read_response()?;
            if let Some(rest) = response.strip_prefix(tag.as_bytes()) {
                let line = lossy(rest);
                let (status, text) = line.split_once(' ').unwrap_or((&line, ""));
                return login_result("AUTHENTICATE", &status.to_ascii_uppercase(), text.into());
            }
            if is_bye(&response) {
                return Err(Error::Network(format!(
                    "server closed the connection: {}",
                    lossy(&response)
                )));
            }
            if response.starts_with(b"+") {
                requests += 1;
                if requests > 2 {
                    return Err(Error::Protocol("unexpected continuation request".into()));
                }
                match sent {
                    true => self.write_line("")?,
                    false => self.write_line(&initial)?,
                }
                sent = true;
            }
        }
    }

    /// Sends one line and its CRLF.
    fn write_line(&mut self, line: &str) -> Result<()> {
        let stream = self.conn.get_mut();
        stream
            .write_all(format!("{line}\r\n").as_bytes())
            .and_then(|()| stream.flush())
            .map_err(network)
    }

    /// Returns a second handle of the TCP socket of the session.
    pub(crate) fn socket(&self) -> std::io::Result<TcpStream> {
        self.socket.try_clone()
    }

    /// Fetches the full RFC 822 bytes of one message in All Mail.
    pub fn fetch_raw(&mut self, uid: u32) -> Result<Vec<u8>> {
        self.fetch(&[uid], Part::Full)?
            .into_iter()
            .find(|f| f.uid == uid)
            .and_then(|f| f.body)
            .ok_or_else(|| Error::NotFound(format!("message {uid} is not on the server")))
    }

    /// Removes the `\Inbox` label.
    pub fn archive(&mut self, uids: &[u32]) -> Result<()> {
        self.store(uids, "-X-GM-LABELS (\\Inbox)")
    }

    /// Adds a user label, such as `Work/Clients`.
    pub fn add_label(&mut self, uids: &[u32], label: &str) -> Result<()> {
        let label = quote(&encode_mutf7(label))?;
        self.store(uids, &format!("+X-GM-LABELS ({label})"))
    }

    /// Adds the `\Inbox` label.
    pub fn move_to_inbox(&mut self, uids: &[u32]) -> Result<()> {
        self.store(uids, "+X-GM-LABELS (\\Inbox)")
    }

    /// Moves the messages to the Trash folder.
    pub fn trash(&mut self, uids: &[u32]) -> Result<()> {
        let trash = self.trash.clone();
        self.move_to(uids, &trash).map(|_| ())
    }

    /// Moves the messages with these Gmail ids from All Mail to the Spam folder. Returns each moved Gmail
    /// id with its new UID in Spam.
    ///
    /// Finds them by Gmail id, so the change still works after another change moved them.
    pub fn report_spam(&mut self, msgids: &[u64]) -> Result<Vec<(u64, u32)>> {
        let junk = self.junk.clone().ok_or_else(no_junk)?;
        let found = self.find_each(msgids)?;
        let uids: Vec<u32> = found.iter().map(|f| f.1).collect();
        let moved = self.move_to(&uids, &junk)?;
        Ok(new_uids(&found, &moved))
    }

    /// Moves the messages with these Gmail ids from the Spam folder to `INBOX`. Returns each moved Gmail id
    /// with its new UID in All Mail.
    ///
    /// Each folder numbers its messages apart, so the `COPYUID` of the move gives `INBOX` UIDs. The UIDs in
    /// All Mail come from a search by Gmail id after the move.
    pub fn not_spam(&mut self, msgids: &[u64]) -> Result<Vec<(u64, u32)>> {
        let moved = self
            .in_junk(false, |imap, _| {
                let found = imap.find_each(msgids)?;
                let uids: Vec<u32> = found.iter().map(|f| f.1).collect();
                imap.move_to(&uids, "INBOX")?;
                Ok(found.into_iter().map(|f| f.0).collect::<Vec<u64>>())
            })?
            .ok_or_else(no_junk)?;
        self.find_each(&moved)
    }

    /// Moves the messages with these Gmail ids from the Spam folder to `INBOX`, as `not_spam`. With `inbox` false, they
    /// are archived after the move, so they go back to Done.
    pub fn not_spam_to(&mut self, msgids: &[u64], inbox: bool) -> Result<Vec<(u64, u32)>> {
        let moved = self.not_spam(msgids)?;
        self.archive_moved(&moved, inbox)?;
        Ok(moved)
    }

    /// Moves the messages with these Gmail ids from the Trash folder to `INBOX`, and archives them when `inbox` is
    /// false. Returns each moved Gmail id with its new UID in All Mail. A Gmail id that is not in Trash counts as done.
    pub fn untrash(&mut self, msgids: &[u64], inbox: bool) -> Result<Vec<(u64, u32)>> {
        let trash = self.trash.clone();
        let moved = self.in_folder(&trash, false, |imap, _| {
            let found = imap.find_each(msgids)?;
            let uids: Vec<u32> = found.iter().map(|f| f.1).collect();
            if !uids.is_empty() {
                imap.move_to(&uids, "INBOX")?;
            }
            Ok(found.into_iter().map(|f| f.0).collect::<Vec<u64>>())
        })?;
        let moved = self.find_each(&moved)?;
        self.archive_moved(&moved, inbox)?;
        Ok(moved)
    }

    /// Archives the messages of a move to `INBOX` when they must not stay in the inbox.
    fn archive_moved(&mut self, moved: &[(u64, u32)], inbox: bool) -> Result<()> {
        let uids: Vec<u32> = moved.iter().map(|m| m.1).collect();
        if inbox || uids.is_empty() {
            return Ok(());
        }
        self.archive(&uids)
    }

    /// Removes a user label, such as `Work/Clients`.
    pub fn remove_label(&mut self, uids: &[u32], label: &str) -> Result<()> {
        let label = quote(&encode_mutf7(label))?;
        self.store(uids, &format!("-X-GM-LABELS ({label})"))
    }

    /// Fetches the full RFC 822 bytes of one message in the Spam folder.
    pub fn fetch_spam_raw(&mut self, uid: u32) -> Result<Vec<u8>> {
        self.in_junk(true, |imap, _| imap.fetch_raw(uid))?
            .ok_or_else(no_junk)
    }

    /// Reads the newest `count` messages in Spam: their UIDs, and the headers of those not in `known`.
    /// When `UIDVALIDITY` is not `uidvalidity`, every header comes. Gives `None` when the server has no Spam
    /// folder.
    pub(crate) fn spam_headers(
        &mut self,
        count: u32,
        known: &[u32],
        uidvalidity: Option<u32>,
    ) -> Result<Option<SpamRead>> {
        self.in_junk(true, |imap, selected| {
            let reset = uidvalidity.is_some_and(|v| v != selected.uidvalidity);
            let known = if reset { &[][..] } else { known };
            let uids = imap.newest_uids(selected.exists, count)?;
            let new: Vec<u32> = uids
                .iter()
                .copied()
                .filter(|u| !known.contains(u))
                .collect();
            let headers = imap.fetch(&new, Part::Header)?;
            Ok(SpamRead {
                uidvalidity: selected.uidvalidity,
                reset,
                uids,
                headers,
            })
        })
    }

    /// Returns the UIDs of the messages with these Gmail ids in the selected folder.
    pub(crate) fn find_msgids(&mut self, msgids: &[u64]) -> Result<Vec<u32>> {
        Ok(self.find_each(msgids)?.into_iter().map(|f| f.1).collect())
    }

    /// Returns each Gmail id that the selected folder has, with its UID.
    // ponytail: one search per id. A thread has few messages. Join the ids with OR when that is slow.
    pub(crate) fn find_each(&mut self, msgids: &[u64]) -> Result<Vec<(u64, u32)>> {
        let mut found = Vec::new();
        for &msgid in msgids {
            if let Some(&uid) = self.search(&format!("X-GM-MSGID {msgid}"))?.first() {
                found.push((msgid, uid));
            }
        }
        Ok(found)
    }

    /// Like `find_each`, in the Spam folder. Gives `None` when the server has no Spam folder.
    pub(crate) fn find_each_in_spam(&mut self, msgids: &[u64]) -> Result<Option<Vec<(u64, u32)>>> {
        self.in_junk(true, |imap, _| imap.find_each(msgids))
    }

    /// Runs `f` in the Spam folder, then selects All Mail again. `EXAMINE` opens it read-only. Gives `None`
    /// when the server has no Spam folder. After an error, no folder can be selected, so the caller selects
    /// All Mail before it goes on.
    fn in_junk<R>(
        &mut self,
        read_only: bool,
        f: impl FnOnce(&mut Imap, Selected) -> Result<R>,
    ) -> Result<Option<R>> {
        match self.junk.clone() {
            Some(junk) => self.in_folder(&junk, read_only, f).map(Some),
            None => Ok(None),
        }
    }

    /// Runs `f` in the Drafts folder, then selects All Mail again. An error when the server has no Drafts folder.
    fn in_drafts<R>(
        &mut self,
        read_only: bool,
        f: impl FnOnce(&mut Imap, Selected) -> Result<R>,
    ) -> Result<R> {
        let drafts = self.drafts.clone().ok_or_else(no_drafts)?;
        self.in_folder(&drafts, read_only, f)
    }

    /// Runs `f` in `folder`, then selects All Mail again. `EXAMINE` opens it read-only.
    fn in_folder<R>(
        &mut self,
        folder: &str,
        read_only: bool,
        f: impl FnOnce(&mut Imap, Selected) -> Result<R>,
    ) -> Result<R> {
        let verb = if read_only { "EXAMINE" } else { "SELECT" };
        let untagged = self.command(&format!("{verb} {}", quote(folder)?))?;
        let selected = Selected {
            exists: exists_of(&untagged),
            uidvalidity: response_code(&untagged, "UIDVALIDITY")
                .and_then(|v| u32::try_from(v).ok())
                .unwrap_or(0),
            highest_modseq: 0,
        };
        let result = f(self, selected);
        self.select()?;
        result
    }

    /// Appends `raw` to the Drafts folder with `(\Draft \Seen)` and returns the UID in Drafts, from the
    /// `APPENDUID` code (RFC 4315). Nothing else changes on the server.
    pub fn append_draft(&mut self, raw: &[u8]) -> Result<u32> {
        let drafts = self.drafts.clone().ok_or_else(no_drafts)?;
        let text = self.append(&drafts, "(\\Draft \\Seen)", raw)?;
        text.split_once("[APPENDUID ")
            .and_then(|(_, rest)| rest.split(']').next())
            .and_then(|code| code.split_whitespace().nth(1))
            .and_then(|uid| uid.parse::<u32>().ok())
            .ok_or_else(|| Error::Protocol(format!("APPEND gave no APPENDUID: {text}")))
    }

    /// Gives the Gmail id of the message with this UID in Drafts. It only reads.
    pub fn draft_msgid(&mut self, drafts_uid: u32) -> Result<u64> {
        self.in_drafts(true, |imap, _| {
            imap.meta(&[drafts_uid])?
                .into_iter()
                .find(|f| f.uid == drafts_uid)
                .map(|f| f.msgid)
                .ok_or_else(|| Error::Protocol("the new draft is not in Drafts".into()))
        })
    }

    /// Finds a draft by its `Message-ID` (without angle brackets) in Drafts and gives its Gmail id, or `None`. It
    /// only reads. A save that must try again uses it, so it never appends the same draft twice.
    pub fn find_draft(&mut self, message_id: &str) -> Result<Option<u64>> {
        let header = quote(&format!("<{message_id}>"))?;
        self.in_drafts(true, |imap, _| {
            let uids = imap.search(&format!("HEADER Message-ID {header}"))?;
            Ok(imap.meta(&uids)?.into_iter().map(|f| f.msgid).max())
        })
    }

    /// Gives the UID in All Mail of the message with this Gmail id, or `None` while All Mail does not show it.
    pub fn uid_of(&mut self, msgid: u64) -> Result<Option<u32>> {
        Ok(self
            .search(&format!("X-GM-MSGID {msgid}"))?
            .first()
            .copied())
    }

    /// Deletes the Gmail draft with this Gmail id from the Drafts folder: `UID STORE +FLAGS (\Deleted)`, then
    /// `UID EXPUNGE` of that UID only. Only the Drafts folder is searched, so this never deletes other mail. A draft
    /// that is gone already is no error.
    pub fn delete_draft(&mut self, msgid: u64) -> Result<()> {
        self.in_drafts(false, |imap, _| {
            let uids = imap.search(&format!("X-GM-MSGID {msgid}"))?;
            if uids.is_empty() {
                return Ok(());
            }
            imap.store(&uids, "+FLAGS (\\Deleted)")?;
            imap.command(&format!("UID EXPUNGE {}", uid_set(&uids)))?;
            Ok(())
        })
    }

    /// Returns the UIDs in All Mail of every message with the Gmail label `\Draft`. It only reads.
    pub(crate) fn draft_uids(&mut self) -> Result<Vec<u32>> {
        self.search(&format!("X-GM-LABELS {}", quote("\\Draft")?))
    }

    /// Appends a message to `folder` with a synchronizing literal, and returns the text of the tagged `OK`.
    fn append(&mut self, folder: &str, flags: &str, raw: &[u8]) -> Result<String> {
        self.tag += 1;
        let tag = format!("a{} ", self.tag);
        self.write_line(&format!(
            "{tag}APPEND {} {flags} {{{}}}",
            quote(folder)?,
            raw.len()
        ))?;
        let mut sent = false;
        loop {
            let response = self.read_response()?;
            if let Some(rest) = response.strip_prefix(tag.as_bytes()) {
                let line = lossy(rest);
                let (status, text) = line.split_once(' ').unwrap_or((&line, ""));
                if status.eq_ignore_ascii_case("OK") {
                    return Ok(text.to_string());
                }
                let message = format!("APPEND {status}: {text}");
                return Err(
                    match status.eq_ignore_ascii_case("NO") && is_temporary(text) {
                        true => Error::Network(message),
                        false => Error::Protocol(message),
                    },
                );
            }
            if is_bye(&response) {
                return Err(Error::Network(format!(
                    "server closed the connection: {}",
                    lossy(&response)
                )));
            }
            if response.starts_with(b"+") && !sent {
                let stream = self.conn.get_mut();
                stream
                    .write_all(raw)
                    .and_then(|()| stream.write_all(b"\r\n"))
                    .and_then(|()| stream.flush())
                    .map_err(network)?;
                sent = true;
            }
        }
    }

    /// Moves the messages and returns the old and new UID of each, from the `COPYUID` code (RFC 4315).
    fn move_to(&mut self, uids: &[u32], folder: &str) -> Result<Vec<(u32, u32)>> {
        if uids.is_empty() {
            return Ok(vec![]);
        }
        let untagged = self.command(&format!("UID MOVE {} {}", uid_set(uids), quote(folder)?))?;
        Ok(copyuid(&untagged))
    }

    /// Sets or clears the `\Seen` flag.
    pub fn set_seen(&mut self, uids: &[u32], seen: bool) -> Result<()> {
        self.store(uids, &format!("{}FLAGS (\\Seen)", sign(seen)))
    }

    /// Sets or clears the `\Flagged` flag (the Gmail star).
    pub fn set_flagged(&mut self, uids: &[u32], flagged: bool) -> Result<()> {
        self.store(uids, &format!("{}FLAGS (\\Flagged)", sign(flagged)))
    }

    /// Waits in IDLE (RFC 2177) on the selected folder until the server reports a change or `wait` ends.
    ///
    /// Gives true on a change, after `DONE` ended the IDLE, so the session can run commands or IDLE again. More
    /// changes that come before the end of the IDLE count as the same change. A keep-alive `* OK` is no change.
    /// Gives false when `wait` ended or `stopped` gave true; the caller then drops the session without `DONE`.
    ///
    /// The wait reads in steps of `IDLE_TICK` and asks `stopped` after each one, so a sign-out or a close ends the
    /// IDLE within a step, also where a socket shutdown does not end a waiting read (Windows).
    pub(crate) fn idle(&mut self, wait: Duration, stopped: impl Fn() -> bool) -> Result<bool> {
        self.tag += 1;
        let tag = format!("a{} ", self.tag);
        self.write_line(&format!("{tag}IDLE"))?;
        loop {
            let response = self.read_response()?;
            if response.starts_with(b"+") {
                break;
            }
            if response.starts_with(tag.as_bytes()) {
                return Err(Error::Protocol(format!(
                    "IDLE refused: {}",
                    lossy(&response)
                )));
            }
            if is_bye(&response) {
                return Err(closed_by(&response));
            }
        }
        let end = Instant::now() + wait;
        loop {
            let left = end.saturating_duration_since(Instant::now());
            if left.is_zero() || stopped() {
                return Ok(false);
            }
            self.socket
                .set_read_timeout(Some(left.clamp(Duration::from_millis(1), IDLE_TICK)))
                .map_err(network)?;
            let waited = self.conn.fill_buf().map(<[u8]>::is_empty);
            self.socket
                .set_read_timeout(Some(self.timeout))
                .map_err(network)?;
            match waited {
                Ok(false) => {}
                Ok(true) => return Err(Error::Network("server closed the connection".into())),
                // One step ended with no change: ask `stopped` again, and wait on in the same IDLE.
                // ponytail: Windows calls a socket after an SO_RCVTIMEO timeout indeterminate; std and rustls keep
                // working in practice. If an IDLE ever breaks after a quiet step, end the session here instead.
                Err(e) if matches!(e.kind(), ErrorKind::WouldBlock | ErrorKind::TimedOut) => {
                    continue;
                }
                Err(e) => return Err(network(e)),
            }
            let response = self.read_response()?;
            if is_bye(&response) {
                return Err(closed_by(&response));
            }
            if !response.starts_with(b"* OK") {
                break;
            }
        }
        self.write_line("DONE")?;
        loop {
            let response = self.read_response()?;
            if let Some(rest) = response.strip_prefix(tag.as_bytes()) {
                return match rest.starts_with(b"OK") {
                    true => Ok(true),
                    false => Err(Error::Protocol(format!("IDLE ended: {}", lossy(rest)))),
                };
            }
            if is_bye(&response) {
                return Err(closed_by(&response));
            }
        }
    }

    /// Selects All Mail with CONDSTORE and returns its UIDVALIDITY and HIGHESTMODSEQ.
    ///
    /// The sync needs CONDSTORE (RFC 7162) to find label and flag changes. Gmail supports it.
    /// A server without it gives no HIGHESTMODSEQ, and this function gives `Error::Protocol`.
    pub(crate) fn select(&mut self) -> Result<Selected> {
        let mailbox = quote(&self.all_mail)?;
        let untagged = self.command(&format!("SELECT {mailbox} (CONDSTORE)"))?;
        let uidvalidity =
            response_code(&untagged, "UIDVALIDITY").and_then(|v| u32::try_from(v).ok());
        match (uidvalidity, response_code(&untagged, "HIGHESTMODSEQ")) {
            (Some(uidvalidity), Some(highest_modseq)) => Ok(Selected {
                exists: exists_of(&untagged),
                uidvalidity,
                highest_modseq,
            }),
            _ => Err(Error::Protocol(
                "SELECT gave no UIDVALIDITY or HIGHESTMODSEQ".into(),
            )),
        }
    }

    /// Returns the UIDs of the newest `count` messages of the selected folder, in ascending order.
    ///
    /// Uses message numbers, so the reply has one short line per message, also in a very large folder.
    pub(crate) fn newest_uids(&mut self, exists: u32, count: u32) -> Result<Vec<u32>> {
        if exists == 0 || count == 0 {
            return Ok(vec![]);
        }
        let first = exists.saturating_sub(count - 1).max(1);
        let mut uids = Vec::new();
        for response in self.command(&format!("FETCH {first}:{exists} (UID)"))? {
            if !is_fetch(&response) {
                continue;
            }
            let values = parse(&response)?;
            let Some(Value::List(items)) = values.get(3) else {
                return Err(malformed(&response));
            };
            // An unsolicited FETCH, for example a flag change, has no UID.
            let Some(pair) = items.chunks(2).find(|pair| is_atom(pair.first(), "UID")) else {
                continue;
            };
            uids.push(
                pair.get(1)
                    .and_then(Value::number)
                    .ok_or_else(|| malformed(&response))?,
            );
        }
        uids.sort_unstable();
        Ok(uids)
    }

    /// Returns the UIDs from `first` up, in ascending order.
    pub(crate) fn uids_from(&mut self, first: u32) -> Result<Vec<u32>> {
        let mut uids = self.search(&format!("UID {first}:*"))?;
        // `n:*` always gives the highest UID, also when it is below `n`.
        uids.retain(|&uid| uid >= first);
        Ok(uids)
    }

    /// Returns the given UIDs that still exist, in ascending order.
    ///
    /// Asks for 1,000 UIDs at most per search, so the command line stays short when the UIDs have gaps.
    pub(crate) fn existing(&mut self, uids: &[u32]) -> Result<Vec<u32>> {
        let mut sorted = uids.to_vec();
        sorted.sort_unstable();
        let mut found = Vec::new();
        for chunk in sorted.chunks(1000) {
            found.extend(self.search(&format!("UID {}", uid_set(chunk)))?);
        }
        Ok(found)
    }

    /// Removes the `\Inbox` label from every inbox message from `address` on the server.
    ///
    /// Uses the Gmail search `X-GM-RAW`, so mail that is not in the store is archived too.
    pub fn archive_from(&mut self, address: &str) -> Result<()> {
        let uids = self.search(&inbox_from_query(address)?)?;
        self.archive(&uids)
    }

    /// Runs `UID SEARCH` in the selected folder and returns the UIDs in order.
    fn search(&mut self, criteria: &str) -> Result<Vec<u32>> {
        let mut uids = Vec::new();
        for response in self.command(&format!("UID SEARCH {criteria}"))? {
            let values = parse(&response)?;
            if !is_atom(values.get(1), "SEARCH") {
                continue;
            }
            for v in &values[2..] {
                uids.push(v.number().ok_or_else(|| malformed(&response))?);
            }
        }
        uids.sort_unstable();
        Ok(uids)
    }

    /// Fetches flags, labels, Gmail ids and one part of each message.
    pub(crate) fn fetch(&mut self, uids: &[u32], part: Part) -> Result<Vec<Fetched>> {
        if uids.is_empty() {
            return Ok(vec![]);
        }
        let section = match part {
            Part::Header => "BODY.PEEK[HEADER]",
            Part::Full => "BODY.PEEK[]",
        };
        self.fetch_args(&format!("{} ({META} {section})", uid_set(uids)))
    }

    /// Fetches the `INTERNALDATE` of the messages, for the one backfill of received times.
    ///
    /// Asks for 1,000 UIDs at most per fetch, as [`Self::existing`] does, so the command line stays short when the UIDs
    /// have gaps.
    pub(crate) fn internal_dates(&mut self, uids: &[u32]) -> Result<Vec<(u32, i64)>> {
        let mut untagged = Vec::new();
        for chunk in uids.chunks(1000) {
            untagged
                .extend(self.command(&format!("UID FETCH {} (UID INTERNALDATE)", uid_set(chunk)))?);
        }
        let mut out = Vec::new();
        for response in untagged.iter().filter(|r| is_fetch(r)) {
            let values = parse(response)?;
            let Some(Value::List(items)) = values.get(3) else {
                continue;
            };
            let (mut uid, mut received) = (None, None);
            for pair in items.chunks(2) {
                match (
                    pair.first()
                        .and_then(Value::text)
                        .map(|k| k.to_ascii_uppercase()),
                    pair.get(1),
                ) {
                    (Some(key), Some(value)) if key == "UID" => uid = value.number(),
                    (Some(key), Some(value)) if key == "INTERNALDATE" => {
                        received = value.text().as_deref().and_then(internal_date);
                    }
                    _ => {}
                }
            }
            if let (Some(uid), Some(received)) = (uid, received) {
                out.push((uid, received));
            }
        }
        Ok(out)
    }

    /// Fetches flags, labels and Gmail ids of the messages.
    pub(crate) fn meta(&mut self, uids: &[u32]) -> Result<Vec<Fetched>> {
        if uids.is_empty() {
            return Ok(vec![]);
        }
        self.fetch_args(&format!("{} ({META})", uid_set(uids)))
    }

    /// Fetches flags, labels and Gmail ids of every message changed after `modseq`.
    pub(crate) fn changed_since(&mut self, modseq: u64) -> Result<Vec<Fetched>> {
        self.fetch_args(&format!("1:* ({META}) (CHANGEDSINCE {modseq})"))
    }

    fn fetch_args(&mut self, args: &str) -> Result<Vec<Fetched>> {
        let untagged = self.command(&format!("UID FETCH {args}"))?;
        let mut out = Vec::new();
        for response in untagged {
            if is_fetch(&response) {
                out.extend(fetched(&response)?);
            }
        }
        Ok(out)
    }

    fn store(&mut self, uids: &[u32], change: &str) -> Result<()> {
        if uids.is_empty() {
            return Ok(());
        }
        self.command(&format!("UID STORE {} {change}", uid_set(uids)))?;
        Ok(())
    }

    /// Runs a command and returns its untagged responses.
    ///
    /// A `NO` with a temporary code gives `Error::Network`, so the caller tries again later. Other `NO`
    /// and `BAD` responses give `Error::Protocol`.
    fn command(&mut self, cmd: &str) -> Result<Vec<Vec<u8>>> {
        let (status, text, untagged) = self.exchange(cmd)?;
        if status != "OK" {
            let verb = cmd.split(' ').take(2).collect::<Vec<_>>().join(" ");
            let message = format!("{verb} {status}: {text}");
            return Err(if status == "NO" && is_temporary(&text) {
                Error::Network(message)
            } else {
                Error::Protocol(message)
            });
        }
        Ok(untagged)
    }

    /// Sends a command and reads up to its tagged response.
    /// Returns the status word, the status text and the untagged responses.
    fn exchange(&mut self, cmd: &str) -> Result<(String, String, Vec<Vec<u8>>)> {
        self.tag += 1;
        let tag = format!("a{} ", self.tag);
        let stream = self.conn.get_mut();
        stream
            .write_all(format!("{tag}{cmd}\r\n").as_bytes())
            .and_then(|()| stream.flush())
            .map_err(network)?;
        let mut untagged = Vec::new();
        loop {
            let response = self.read_response()?;
            if let Some(rest) = response.strip_prefix(tag.as_bytes()) {
                let line = lossy(rest);
                let (status, text) = line.split_once(' ').unwrap_or((&line, ""));
                return Ok((status.to_ascii_uppercase(), text.to_string(), untagged));
            }
            if is_bye(&response) {
                return Err(Error::Network(format!(
                    "server closed the connection: {}",
                    lossy(&response)
                )));
            }
            if response.starts_with(b"+") {
                return Err(Error::Protocol("unexpected continuation request".into()));
            }
            untagged.push(response);
        }
    }

    /// Reads one response line, with its literals.
    fn read_response(&mut self) -> Result<Vec<u8>> {
        let mut out = Vec::new();
        loop {
            let start = out.len();
            let n = (&mut self.conn)
                .take(MAX_LINE)
                .read_until(b'\n', &mut out)
                .map_err(network)?;
            if n == 0 {
                return Err(Error::Network("server closed the connection".into()));
            }
            if n as u64 == MAX_LINE && !out.ends_with(b"\n") {
                return Err(Error::Protocol("response line is too long".into()));
            }
            let Some(len) = literal_len(&out[start..]) else {
                return Ok(out);
            };
            // A response can hold many literals. The total limit stops a server that never ends one.
            if len > MAX_LITERAL || out.len() as u64 + len > 2 * MAX_LITERAL {
                return Err(Error::Protocol(format!(
                    "literal of {len} bytes is too large"
                )));
            }
            let got = (&mut self.conn)
                .take(len)
                .read_to_end(&mut out)
                .map_err(network)?;
            if got as u64 != len {
                return Err(Error::Network("server closed the connection".into()));
            }
        }
    }
}

/// Opens a TCP connection, with TLS when `cfg.tls` is true. Also returns a second handle of the socket. `timeout`
/// bounds each read and write, and the connect too, up to `CONNECT_TIMEOUT`.
fn open(cfg: &ServerConfig, timeout: Duration) -> Result<(Box<dyn Stream>, TcpStream)> {
    let addrs = (cfg.host.as_str(), cfg.port)
        .to_socket_addrs()
        .map_err(network)?;
    let mut error = Error::Network(format!("no address for {}", cfg.host));
    for addr in addrs {
        match TcpStream::connect_timeout(&addr, CONNECT_TIMEOUT.min(timeout)) {
            Ok(tcp) => {
                let socket = tcp.try_clone().map_err(network)?;
                return Ok((wrap(cfg, tcp, timeout)?, socket));
            }
            Err(e) => error = network(e),
        }
    }
    Err(error)
}

fn wrap(cfg: &ServerConfig, tcp: TcpStream, timeout: Duration) -> Result<Box<dyn Stream>> {
    tcp.set_read_timeout(Some(timeout)).map_err(network)?;
    tcp.set_write_timeout(Some(timeout)).map_err(network)?;
    if !cfg.tls {
        return Ok(Box::new(tcp));
    }
    let config =
        ClientConfig::with_platform_verifier().map_err(|e| Error::Network(e.to_string()))?;
    let name = ServerName::try_from(cfg.host.clone()).map_err(|e| Error::Invalid(e.to_string()))?;
    let conn =
        ClientConnection::new(Arc::new(config), name).map_err(|e| Error::Network(e.to_string()))?;
    Ok(Box::new(StreamOwned::new(conn, tcp)))
}

fn network(e: std::io::Error) -> Error {
    Error::Network(e.to_string())
}

/// The error of a `BYE` from the server.
fn closed_by(response: &[u8]) -> Error {
    Error::Network(format!("server closed the connection: {}", lossy(response)))
}

/// Reads the `COPYUID` code of a `UID MOVE` reply: pairs of old and new UID. Gives none when the code
/// is missing or malformed. The sync then finds the new UIDs.
fn copyuid(untagged: &[Vec<u8>]) -> Vec<(u32, u32)> {
    untagged
        .iter()
        .find_map(|response| {
            let text = String::from_utf8_lossy(response);
            let code = text
                .split_once("[COPYUID ")?
                .1
                .split(']')
                .next()?
                .to_string();
            let mut parts = code.split_whitespace().skip(1);
            let from = expand_set(parts.next()?)?;
            let to = expand_set(parts.next()?)?;
            (from.len() == to.len()).then(|| from.into_iter().zip(to).collect())
        })
        .unwrap_or_default()
}

/// Expands an IMAP UID set such as `1,5:7` into its UIDs, in order. Gives `None` for a malformed set or a
/// range of more than 100,000 UIDs.
fn expand_set(set: &str) -> Option<Vec<u32>> {
    let mut out = Vec::new();
    for part in set.split(',') {
        match part.split_once(':') {
            Some((a, b)) => {
                let (a, b): (u32, u32) = (a.parse().ok()?, b.parse().ok()?);
                if a.abs_diff(b) > 100_000 {
                    return None;
                }
                // A range keeps its order: `9:7` gives 9, 8, 7.
                if a <= b {
                    out.extend(a..=b);
                } else {
                    out.extend((b..=a).rev());
                }
            }
            None => out.push(part.parse().ok()?),
        }
    }
    Some(out)
}

/// Joins found Gmail ids with the new UIDs of a move.
fn new_uids(found: &[(u64, u32)], moved: &[(u32, u32)]) -> Vec<(u64, u32)> {
    found
        .iter()
        .filter_map(|&(msgid, old)| moved.iter().find(|m| m.0 == old).map(|m| (msgid, m.1)))
        .collect()
}

fn no_junk() -> Error {
    Error::Protocol("server has no \\Junk folder".into())
}

fn no_drafts() -> Error {
    Error::Protocol("server has no \\Drafts folder".into())
}

/// Returns the message count of a `SELECT` or `EXAMINE` reply.
fn exists_of(untagged: &[Vec<u8>]) -> u32 {
    untagged
        .iter()
        .find_map(|response| {
            let values = parse(response).ok()?;
            is_atom(values.get(2), "EXISTS")
                .then(|| values.get(1)?.number())
                .flatten()
        })
        .unwrap_or(0)
}

fn malformed(response: &[u8]) -> Error {
    Error::Protocol(format!("malformed response: {}", lossy(response)))
}

/// Server text for an error message, cut to 200 bytes.
fn lossy(bytes: &[u8]) -> String {
    let cut = &bytes[..bytes.len().min(MAX_ERROR_TEXT)];
    String::from_utf8_lossy(cut).trim_end().to_string()
}

/// True when a LOGIN `NO` text means that the user must do something.
///
/// Gmail sends `[ALERT] Application-specific password required` for a normal account password, and
/// `[ALERT] Please log in via your web browser` when Google wants the user to confirm the login.
/// Other codes, for example `[UNAVAILABLE]` or `[ALERT] Too many simultaneous connections`, are
/// temporary server problems.
/// Maps the tagged reply of a login to a result. `verb` names the command in the error text.
fn login_result(verb: &str, status: &str, text: String) -> Result<()> {
    match status {
        "OK" => Ok(()),
        "NO" if is_auth_failure(&text) => Err(Error::Auth(text)),
        "NO" => Err(Error::Network(format!("{verb} NO: {text}"))),
        _ => Err(Error::Protocol(format!("{verb} {status}: {text}"))),
    }
}

fn is_auth_failure(text: &str) -> bool {
    let lower = text.to_lowercase();
    !text.starts_with('[')
        || text.starts_with("[AUTHENTICATIONFAILED]")
        || (text.starts_with("[ALERT]")
            && (lower.contains("password") || lower.contains("browser")))
}

/// True when a `NO` text has a code for a temporary server problem (RFC 5530).
fn is_temporary(text: &str) -> bool {
    [
        "[UNAVAILABLE]",
        "[LIMIT]",
        "[INUSE]",
        "[THROTTLED]",
        "[SERVERBUG]",
    ]
    .iter()
    .any(|code| text.starts_with(code))
}

/// True for an untagged `* n FETCH` response.
fn is_fetch(response: &[u8]) -> bool {
    let word = response.split(|&b| b == b' ').nth(2).unwrap_or_default();
    word.eq_ignore_ascii_case(b"FETCH")
}

fn is_bye(response: &[u8]) -> bool {
    response
        .get(..5)
        .is_some_and(|p| p.eq_ignore_ascii_case(b"* BYE"))
}

fn sign(on: bool) -> char {
    if on { '+' } else { '-' }
}

/// Makes the `X-GM-RAW` search for the inbox mail from `address`.
///
/// The sender chooses the address. Characters that can start a new Gmail search term are refused, so the
/// search cannot match other mail.
fn inbox_from_query(address: &str) -> Result<String> {
    if address.is_empty() || address.contains(|c: char| c.is_whitespace() || "\"(){}".contains(c)) {
        return Err(Error::Invalid(format!(
            "cannot search for the address {address:?}"
        )));
    }
    Ok(format!(
        "X-GM-RAW {}",
        quote(&format!("from:\"{address}\" in:inbox"))?
    ))
}

/// Makes an IMAP quoted string.
fn quote(s: &str) -> Result<String> {
    if s.contains(['\r', '\n', '\0']) {
        return Err(Error::Invalid("text contains a line break".into()));
    }
    Ok(format!(
        "\"{}\"",
        s.replace('\\', "\\\\").replace('"', "\\\"")
    ))
}

/// Writes UIDs as an IMAP set, for example `1,5,9:12`.
fn uid_set(uids: &[u32]) -> String {
    let mut sorted = uids.to_vec();
    sorted.sort_unstable();
    sorted.dedup();
    sorted
        .chunk_by(|a, b| b - a == 1)
        .map(|run| match run {
            [one] => one.to_string(),
            [first, .., last] => format!("{first}:{last}"),
            [] => String::new(),
        })
        .collect::<Vec<_>>()
        .join(",")
}

/// Returns `n` when a line ends with the literal marker `{n}`.
fn literal_len(line: &[u8]) -> Option<u64> {
    let line = line
        .strip_suffix(b"\r\n")
        .or_else(|| line.strip_suffix(b"\n"))?;
    let inner = line.strip_suffix(b"}")?;
    let open = inner.iter().rposition(|&b| b == b'{')?;
    std::str::from_utf8(&inner[open + 1..]).ok()?.parse().ok()
}

/// Returns the number in a response code such as `[UIDVALIDITY 123]`.
fn response_code(untagged: &[Vec<u8>], code: &str) -> Option<u64> {
    untagged.iter().find_map(|response| {
        let text = String::from_utf8_lossy(response);
        let rest = text.split_once(&format!("[{code} "))?.1;
        rest.split(']').next()?.trim().parse().ok()
    })
}

/// Returns the name of the folder that has the special-use attribute `attr` in `LIST` responses.
fn special_use(untagged: &[Vec<u8>], attr: &str) -> Option<String> {
    untagged.iter().find_map(|response| {
        let values = parse(response).ok()?;
        let Some(Value::List(attrs)) = values.get(2) else {
            return None;
        };
        let has = attrs
            .iter()
            .any(|a| a.text().is_some_and(|t| t.eq_ignore_ascii_case(attr)));
        if is_atom(values.get(1), "LIST") && has {
            values.get(4)?.text()
        } else {
            None
        }
    })
}

/// Reads one `* n FETCH (...)` response. Gives `None` for other responses and for
/// unsolicited fetches that lack the Gmail items.
fn fetched(response: &[u8]) -> Result<Option<Fetched>> {
    let mut values = parse(response)?;
    if !is_atom(values.get(2), "FETCH") {
        return Ok(None);
    }
    let Some(Value::List(items)) = values.get_mut(3).map(std::mem::take) else {
        return Err(malformed(response));
    };
    let (mut uid, mut msgid, mut thrid, mut flags, mut labels, mut body) =
        (None, None, None, None, None, None);
    let mut received = None;
    let mut items = items.into_iter();
    while let Some(key) = items.next() {
        let (Value::Atom(key), Some(value)) = (key, items.next()) else {
            return Err(malformed(response));
        };
        match key.to_ascii_uppercase().as_str() {
            "UID" => uid = value.number(),
            "X-GM-MSGID" => msgid = value.number(),
            "X-GM-THRID" => thrid = value.number(),
            "FLAGS" => flags = value.texts(),
            "INTERNALDATE" => received = value.text().as_deref().and_then(internal_date),
            "X-GM-LABELS" => {
                labels = value
                    .texts()
                    .map(|v| v.iter().map(|l| decode_mutf7(l)).collect())
            }
            "BODY[HEADER]" | "BODY[]" => {
                if let Value::Str(bytes) = value {
                    body = Some(bytes);
                }
            }
            _ => {}
        }
    }
    let (Some(uid), Some(msgid), Some(thrid), Some(flags), Some(labels)) =
        (uid, msgid, thrid, flags, labels)
    else {
        return Ok(None);
    };
    Ok(Some(Fetched {
        uid,
        msgid,
        thrid,
        flags,
        labels,
        body,
        received,
    }))
}

/// Reads an IMAP `INTERNALDATE` such as `17-Dec-2026 10:03:12 -0500` as Unix seconds.
pub(crate) fn internal_date(text: &str) -> Option<i64> {
    const MONTHS: [&str; 12] = [
        "jan", "feb", "mar", "apr", "may", "jun", "jul", "aug", "sep", "oct", "nov", "dec",
    ];
    let mut words = text.split_whitespace();
    let mut date = words.next()?.split('-');
    let day: i64 = date.next()?.parse().ok()?;
    let month = date.next()?;
    let month = MONTHS.iter().position(|m| month.eq_ignore_ascii_case(m))? as i64 + 1;
    let year: i64 = date.next()?.parse().ok()?;
    let mut time = words.next()?.split(':').map(|n| n.parse::<i64>().ok());
    let (hour, minute, second) = (time.next()??, time.next()??, time.next()??);
    let zone = words.next()?;
    let sign = if zone.starts_with('-') { -1 } else { 1 };
    let zone: i64 = zone.trim_start_matches(['+', '-']).parse().ok()?;
    let offset = sign * ((zone / 100) * 3600 + (zone % 100) * 60);
    // Days from 1970-01-01 to the civil date (Howard Hinnant's algorithm).
    let (y, m) = if month <= 2 {
        (year - 1, month + 9)
    } else {
        (year, month - 3)
    };
    let era = y.div_euclid(400);
    let yoe = y - era * 400;
    let doy = (153 * m + 2) / 5 + day - 1;
    let doe = yoe * 365 + yoe / 4 - yoe / 100 + doy;
    let days = era * 146_097 + doe - 719_468;
    Some(days * 86_400 + hour * 3600 + minute * 60 + second - offset)
}

/// Encodes a name as modified UTF-7 (RFC 3501 5.1.3), for example `Café` as `Caf&AOk-`.
fn encode_mutf7(s: &str) -> String {
    let engine = GeneralPurpose::new(
        &IMAP_MUTF7,
        GeneralPurposeConfig::new().with_encode_padding(false),
    );
    let mut out = String::new();
    let mut wide: Vec<u16> = Vec::new();
    let mut buf = [0; 4];
    let flush = |wide: &mut Vec<u16>, out: &mut String| {
        if !wide.is_empty() {
            let bytes: Vec<u8> = wide.iter().flat_map(|u| u.to_be_bytes()).collect();
            out.push('&');
            out.push_str(&engine.encode(bytes));
            out.push('-');
            wide.clear();
        }
    };
    for c in s.chars() {
        if (' '..='~').contains(&c) {
            flush(&mut wide, &mut out);
            out.push_str(if c == '&' {
                "&-"
            } else {
                c.encode_utf8(&mut buf)
            });
        } else {
            wide.extend(c.encode_utf16(&mut [0; 2]).iter());
        }
    }
    flush(&mut wide, &mut out);
    out
}

/// Decodes a modified UTF-7 name (RFC 3501 5.1.3), for example `Caf&AOk-`.
/// Gives the input unchanged when it is not valid modified UTF-7.
fn decode_mutf7(s: &str) -> String {
    let engine = GeneralPurpose::new(
        &IMAP_MUTF7,
        GeneralPurposeConfig::new().with_decode_padding_mode(DecodePaddingMode::RequireNone),
    );
    let mut out = String::new();
    let mut rest = s;
    while let Some(start) = rest.find('&') {
        out.push_str(&rest[..start]);
        let after = &rest[start + 1..];
        let Some(end) = after.find('-') else {
            return s.to_string();
        };
        if end == 0 {
            out.push('&');
        } else {
            let Ok(bytes) = engine.decode(&after[..end]) else {
                return s.to_string();
            };
            let (units, odd) = bytes.as_chunks::<2>();
            if !odd.is_empty() {
                return s.to_string();
            }
            let units = units.iter().map(|&u| u16::from_be_bytes(u));
            out.extend(char::decode_utf16(units).map(|c| c.unwrap_or(char::REPLACEMENT_CHARACTER)));
        }
        rest = &after[end + 1..];
    }
    out.push_str(rest);
    out
}

/// One item of an IMAP response.
#[derive(Debug, Clone, PartialEq, Default)]
enum Value {
    Atom(String),
    /// A quoted string or a literal.
    Str(Vec<u8>),
    List(Vec<Value>),
    #[default]
    Nil,
}

impl Value {
    fn text(&self) -> Option<String> {
        match self {
            Value::Atom(a) => Some(a.clone()),
            Value::Str(b) => Some(String::from_utf8_lossy(b).into_owned()),
            _ => None,
        }
    }

    fn texts(&self) -> Option<Vec<String>> {
        match self {
            Value::List(items) => items.iter().map(Value::text).collect(),
            _ => None,
        }
    }

    fn number<T: std::str::FromStr>(&self) -> Option<T> {
        match self {
            Value::Atom(a) => a.parse().ok(),
            _ => None,
        }
    }
}

fn is_atom(value: Option<&Value>, name: &str) -> bool {
    matches!(value, Some(Value::Atom(a)) if a.eq_ignore_ascii_case(name))
}

/// Splits a response, with its literals, into values.
fn parse(response: &[u8]) -> Result<Vec<Value>> {
    Parser {
        s: response,
        i: 0,
        depth: 0,
    }
    .values(false)
    .ok_or_else(|| malformed(response))
}

struct Parser<'a> {
    s: &'a [u8],
    i: usize,
    depth: usize,
}

impl Parser<'_> {
    fn values(&mut self, in_list: bool) -> Option<Vec<Value>> {
        let mut out = Vec::new();
        loop {
            while matches!(self.s.get(self.i), Some(b' ' | b'\r' | b'\n')) {
                self.i += 1;
            }
            match self.s.get(self.i) {
                None => return (!in_list).then_some(out),
                Some(b')') => {
                    self.i += 1;
                    return in_list.then_some(out);
                }
                Some(b'(') if self.depth < MAX_DEPTH => {
                    self.i += 1;
                    self.depth += 1;
                    out.push(Value::List(self.values(true)?));
                    self.depth -= 1;
                }
                Some(b'(') => return None,
                Some(b'"') => out.push(self.quoted()?),
                Some(b'{') => out.push(self.literal()?),
                Some(_) => out.push(self.atom()),
            }
        }
    }

    fn quoted(&mut self) -> Option<Value> {
        let mut out = Vec::new();
        self.i += 1;
        loop {
            let c = *self.s.get(self.i)?;
            self.i += 1;
            match c {
                b'"' => return Some(Value::Str(out)),
                b'\\' => {
                    out.push(*self.s.get(self.i)?);
                    self.i += 1;
                }
                _ => out.push(c),
            }
        }
    }

    fn literal(&mut self) -> Option<Value> {
        let close = self.i + self.s[self.i..].iter().position(|&b| b == b'}')?;
        let len: usize = std::str::from_utf8(&self.s[self.i + 1..close])
            .ok()?
            .parse()
            .ok()?;
        let mut start = close + 1;
        if self.s[start..].starts_with(b"\r\n") {
            start += 2;
        }
        let end = start.checked_add(len).filter(|&end| end <= self.s.len())?;
        self.i = end;
        Some(Value::Str(self.s[start..end].to_vec()))
    }

    /// Reads an atom. Text in brackets, as in `BODY[HEADER]`, belongs to the atom.
    fn atom(&mut self) -> Value {
        let start = self.i;
        let mut depth = 0u32;
        while let Some(&c) = self.s.get(self.i) {
            let stop = matches!(c, b'\r' | b'\n')
                || (depth == 0 && matches!(c, b' ' | b'(' | b')' | b'"' | b'{'));
            if stop {
                break;
            }
            match c {
                b'[' => depth += 1,
                b']' => depth = depth.saturating_sub(1),
                _ => {}
            }
            self.i += 1;
        }
        let atom = String::from_utf8_lossy(&self.s[start..self.i]).into_owned();
        if atom.eq_ignore_ascii_case("NIL") {
            Value::Nil
        } else {
            Value::Atom(atom)
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn inbox_from_query_quotes_and_refuses_search_syntax() {
        assert_eq!(
            inbox_from_query("a@b.c").unwrap(),
            r#"X-GM-RAW "from:\"a@b.c\" in:inbox""#
        );
        for bad in [
            "",
            "x OR in:inbox@evil.com",
            "\"x\"@evil.com",
            "a(b)@c",
            "{a}@c",
            "a\t@c",
        ] {
            assert!(
                matches!(inbox_from_query(bad), Err(Error::Invalid(_))),
                "{bad:?}"
            );
        }
    }

    #[test]
    fn uid_set_joins_runs() {
        assert_eq!(uid_set(&[12, 1, 5, 9, 10, 11, 5]), "1,5,9:12");
        assert_eq!(
            uid_set(&[u32::MAX, u32::MAX - 1]),
            format!("{}:{}", u32::MAX - 1, u32::MAX)
        );
    }

    #[test]
    fn encodes_modified_utf7() {
        for name in ["Café", "日本語", "A&B", "Work/Clients", "x 😀 y"] {
            assert_eq!(decode_mutf7(&encode_mutf7(name)), name);
        }
        assert_eq!(encode_mutf7("Café"), "Caf&AOk-");
        assert_eq!(encode_mutf7("A&B"), "A&-B");
    }

    #[test]
    fn decodes_modified_utf7() {
        assert_eq!(decode_mutf7("Caf&AOk-"), "Café");
        assert_eq!(decode_mutf7("&ZeVnLIqe-"), "日本語");
        assert_eq!(decode_mutf7("A&-B"), "A&B");
        assert_eq!(decode_mutf7("\\Inbox"), "\\Inbox");
        assert_eq!(decode_mutf7("bad&AOk"), "bad&AOk");
    }

    #[test]
    fn reads_gmail_fetch_with_quoted_labels_and_literal() {
        let response = b"* 7 FETCH (X-GM-THRID 99 X-GM-MSGID 42 UID 3 MODSEQ (8) FLAGS (\\Seen) \
            X-GM-LABELS (\"\\\\Inbox\" \\Important \"Muy Importante\" Caf&AOk-) BODY[] {5}\r\nhello)\r\n";

        let f = fetched(response).unwrap().unwrap();

        assert_eq!((f.uid, f.msgid, f.thrid), (3, 42, 99));
        assert_eq!(f.flags, ["\\Seen"]);
        assert_eq!(
            f.labels,
            ["\\Inbox", "\\Important", "Muy Importante", "Café"]
        );
        assert_eq!(f.body.as_deref(), Some(&b"hello"[..]));
    }

    #[test]
    fn internaldate_parsed() {
        // 2026-12-17 15:03:12 UTC.
        assert_eq!(
            internal_date("17-Dec-2026 10:03:12 -0500"),
            Some(1_797_519_792)
        );
        assert_eq!(internal_date(" 1-Jan-1970 00:00:00 +0000"), Some(0));
        assert_eq!(internal_date("bad"), None);
        let f = fetched(
            b"* 1 FETCH (UID 4 FLAGS () X-GM-LABELS () X-GM-THRID 1 X-GM-MSGID 2 \
            INTERNALDATE \"17-Dec-2026 10:03:12 -0500\")\r\n",
        )
        .unwrap()
        .unwrap();
        assert_eq!(f.received, Some(1_797_519_792));
    }

    #[test]
    fn unsolicited_fetch_is_skipped_and_garbage_is_protocol_error() {
        assert!(
            fetched(b"* 1 FETCH (FLAGS (\\Seen) UID 4)\r\n")
                .unwrap()
                .is_none()
        );
        assert!(matches!(
            fetched(b"* 1 FETCH (UID 4 {99}\r\nab)"),
            Err(Error::Protocol(_))
        ));
        assert!(matches!(
            fetched(b"* 1 FETCH (UID 4"),
            Err(Error::Protocol(_))
        ));
        assert!(matches!(fetched(b"* 1 FETCH )"), Err(Error::Protocol(_))));
    }

    #[test]
    fn finds_special_use_folders() {
        let list = [
            b"* LIST (\\HasNoChildren) \"/\" \"INBOX\"\r\n".to_vec(),
            b"* LIST (\\All \\HasNoChildren) \"/\" \"[Gmail]/Alle Nachrichten\"\r\n".to_vec(),
        ];

        assert_eq!(
            special_use(&list, "\\All").as_deref(),
            Some("[Gmail]/Alle Nachrichten")
        );
        assert_eq!(special_use(&list, "\\Trash"), None);
    }

    #[test]
    fn parser_limits_nesting_depth() {
        let nested = |n: usize| format!("{}{}", "(".repeat(n), ")".repeat(n)).into_bytes();

        assert!(parse(&nested(MAX_DEPTH)).is_ok());
        assert!(matches!(
            parse(&nested(MAX_DEPTH + 1)),
            Err(Error::Protocol(_))
        ));
    }

    #[test]
    fn reads_copyuid_pairs() {
        let reply = [b"* OK [COPYUID 7 3,5:6 20:22] Moved\r\n".to_vec()];

        assert_eq!(copyuid(&reply), [(3, 20), (5, 21), (6, 22)]);
        assert!(copyuid(&[b"* OK [COPYUID 7 3,4 9] bad\r\n".to_vec()]).is_empty());
    }

    #[test]
    fn literal_marker_at_line_end() {
        assert_eq!(literal_len(b"* 1 FETCH (BODY[] {12}\r\n"), Some(12));
        assert_eq!(literal_len(b"* OK done\r\n"), None);
    }
}
