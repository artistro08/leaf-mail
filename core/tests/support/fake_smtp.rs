//! Fake Gmail SMTP server for tests. Plain TCP on `127.0.0.1`, one thread per connection.
//!
//! Start it with `FakeSmtp::start()`, connect with `fake.config()`, and read what the client
//! sent from `fake.received`.

use base64::Engine;
use base64::engine::general_purpose::STANDARD;
use mail_core::model::ServerConfig;
use std::io::{BufRead, BufReader, Write};
use std::net::{TcpListener, TcpStream};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex};
use std::thread;

/// The password that the server accepts.
pub const PASSWORD: &str = "abcdabcdabcdabcd";

/// A running fake server.
pub struct FakeSmtp {
    /// TCP port on `127.0.0.1`.
    pub port: u16,
    /// Everything the client sent, one entry per connection.
    pub received: Arc<Mutex<Vec<Vec<u8>>>>,
    /// Access tokens that `AUTH XOAUTH2` refuses. Other tokens log in.
    pub bad_tokens: Arc<Mutex<Vec<String>>>,
    /// While true, the server closes each new connection at once, as a server that is down.
    pub down: Arc<AtomicBool>,
    /// While true, the server refuses every recipient with `550`, as Gmail refuses a message.
    pub refuse: Arc<AtomicBool>,
    /// While true, the server answers every recipient with `451`, a reply that asks to try again later.
    pub busy: Arc<AtomicBool>,
}

impl FakeSmtp {
    /// Starts the server on a free port.
    pub fn start() -> FakeSmtp {
        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        let port = listener.local_addr().unwrap().port();
        let received = Arc::new(Mutex::new(Vec::new()));
        let bad_tokens = Arc::new(Mutex::new(Vec::new()));
        let down = Arc::new(AtomicBool::new(false));
        let refuse = Arc::new(AtomicBool::new(false));
        let busy = Arc::new(AtomicBool::new(false));
        let (shared, bad) = (received.clone(), bad_tokens.clone());
        let (is_down, refusing, is_busy) = (down.clone(), refuse.clone(), busy.clone());
        thread::spawn(move || {
            for stream in listener.incoming().flatten() {
                if is_down.load(Ordering::SeqCst) {
                    drop(stream);
                    continue;
                }
                let (received, bad) = (shared.clone(), bad.clone());
                let (refusing, busy) = (refusing.clone(), is_busy.clone());
                thread::spawn(move || serve(stream, &received, &bad, &refusing, &busy));
            }
        });
        FakeSmtp {
            port,
            received,
            bad_tokens,
            down,
            refuse,
            busy,
        }
    }

    /// Plain TCP config for this server.
    pub fn config(&self) -> ServerConfig {
        ServerConfig {
            host: "127.0.0.1".into(),
            port: self.port,
            tls: false,
        }
    }

    /// Gives the decoded XOAUTH2 strings that the server got, in order.
    pub fn xoauth2(&self) -> Vec<String> {
        self.transcript()
            .lines()
            .filter_map(|l| l.strip_prefix("AUTH XOAUTH2 "))
            .map(|b| String::from_utf8(STANDARD.decode(b.trim()).unwrap()).unwrap())
            .collect()
    }

    /// Gives the number of messages that the server accepted.
    pub fn delivered(&self) -> usize {
        self.transcript().matches("\r\n.\r\n").count()
    }

    /// Returns the bytes of all connections as text.
    pub fn transcript(&self) -> String {
        let all = self.received.lock().unwrap();
        String::from_utf8_lossy(&all.concat()).into_owned()
    }
}

/// Tells whether `PLAIN` credentials (`\0user\0password`) hold the right password.
fn plain_ok(encoded: &str) -> bool {
    STANDARD
        .decode(encoded.trim())
        .is_ok_and(|bytes| bytes.rsplit(|b| *b == 0).next() == Some(PASSWORD.as_bytes()))
}

/// Tells whether an XOAUTH2 string (`user=<addr>^Aauth=Bearer <token>^A^A`) holds a token that is not refused.
fn xoauth2_ok(encoded: &str, bad_tokens: &Mutex<Vec<String>>) -> bool {
    let decoded = STANDARD
        .decode(encoded.trim())
        .ok()
        .and_then(|b| String::from_utf8(b).ok())
        .unwrap_or_default();
    let token = decoded
        .split('\x01')
        .find_map(|p| p.strip_prefix("auth=Bearer "))
        .unwrap_or_default();
    decoded.starts_with("user=")
        && decoded.ends_with("\x01\x01")
        && !token.is_empty()
        && !bad_tokens.lock().unwrap().iter().any(|t| t == token)
}

fn serve(
    stream: TcpStream,
    received: &Mutex<Vec<Vec<u8>>>,
    bad_tokens: &Mutex<Vec<String>>,
    refuse: &AtomicBool,
    busy: &AtomicBool,
) {
    let mut out = stream.try_clone().unwrap();
    let mut reader = BufReader::new(stream);
    // The log is shared from the start, so a test can read it before the server ends the connection.
    let index = {
        let mut all = received.lock().unwrap();
        all.push(Vec::new());
        all.len() - 1
    };
    let record = |bytes: &[u8]| received.lock().unwrap()[index].extend_from_slice(bytes);
    let mut in_data = false;
    let mut line = String::new();
    let _ = out.write_all(b"220 fake.smtp ESMTP ready\r\n");
    loop {
        line.clear();
        match reader.read_line(&mut line) {
            Ok(0) | Err(_) => break,
            Ok(_) => {}
        }
        record(line.as_bytes());
        if in_data {
            if line == ".\r\n" {
                in_data = false;
                let _ = out.write_all(b"250 2.0.0 OK queued\r\n");
            }
            continue;
        }
        let upper = line.trim_end().to_ascii_uppercase();
        let reply: &[u8] = if upper.starts_with("EHLO") || upper.starts_with("HELO") {
            b"250-fake.smtp\r\n250 AUTH PLAIN LOGIN XOAUTH2\r\n"
        } else if let Some(rest) = line.trim_end().strip_prefix("AUTH XOAUTH2 ") {
            if xoauth2_ok(rest, bad_tokens) {
                b"235 2.7.0 Accepted\r\n"
            } else {
                // Gmail sends a base64 JSON error challenge. The client answers with an empty line.
                let _ = out.write_all(b"334 eyJzdGF0dXMiOiI0MDAiLCJzY2hlbWVzIjoiQmVhcmVyIiwic2NvcGUiOiJodHRwczovL21haWwuZ29vZ2xlLmNvbS8ifQ==\r\n");
                let mut empty = String::new();
                let _ = reader.read_line(&mut empty);
                record(empty.as_bytes());
                b"535 5.7.8 Username and Password not accepted\r\n"
            }
        } else if let Some(rest) = line.trim_end().strip_prefix("AUTH PLAIN ") {
            if plain_ok(rest) {
                b"235 2.7.0 Accepted\r\n"
            } else {
                b"535 5.7.8 Username and Password not accepted\r\n"
            }
        } else if upper == "AUTH LOGIN" {
            let _ = out.write_all(b"334 VXNlcm5hbWU6\r\n");
            let mut user = String::new();
            let _ = reader.read_line(&mut user);
            let _ = out.write_all(b"334 UGFzc3dvcmQ6\r\n");
            let mut pass = String::new();
            let _ = reader.read_line(&mut pass);
            record(user.as_bytes());
            record(pass.as_bytes());
            let ok = STANDARD
                .decode(pass.trim())
                .is_ok_and(|bytes| bytes == PASSWORD.as_bytes());
            if ok {
                b"235 2.7.0 Accepted\r\n"
            } else {
                b"535 5.7.8 Username and Password not accepted\r\n"
            }
        } else if upper.starts_with("RCPT TO") && refuse.load(Ordering::SeqCst) {
            b"550 5.7.1 The message was refused\r\n"
        } else if upper.starts_with("RCPT TO") && busy.load(Ordering::SeqCst) {
            b"451 4.3.0 Try again later\r\n"
        } else if upper.starts_with("MAIL FROM") || upper.starts_with("RCPT TO") {
            b"250 2.1.0 OK\r\n"
        } else if upper == "DATA" {
            in_data = true;
            b"354 Go ahead\r\n"
        } else if upper == "QUIT" {
            let _ = out.write_all(b"221 2.0.0 Bye\r\n");
            break;
        } else {
            b"250 OK\r\n"
        };
        let _ = out.write_all(reply);
    }
}
