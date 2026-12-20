//! SMTP send through Gmail.

use crate::model::{Error, Result, ServerConfig};
use lettre::address::{Address, Envelope};
use lettre::transport::smtp::authentication::{Credentials, Mechanism};
use lettre::transport::smtp::client::{SmtpConnection, Tls, TlsParameters};
use lettre::transport::smtp::extension::ClientId;
use lettre::{Message, SmtpTransport, Transport};
use std::time::Duration;

const TIMEOUT: Duration = Duration::from_secs(30);

/// Maps a lettre error: a refused login (`53x`) gives `Error::Auth`, a temporary reply (`4xx`, such as Gmail's
/// `421` rate limit) and no reply give `Error::Network`, so the message is tried again, and another reply code gives
/// `Error::Protocol`.
fn error(e: lettre::transport::smtp::Error) -> Error {
    match e.status() {
        Some(code) if code.to_string().starts_with("53") => Error::Auth(e.to_string()),
        Some(code) if code.to_string().starts_with('4') => Error::Network(e.to_string()),
        Some(_) => Error::Protocol(e.to_string()),
        None => Error::Network(e.to_string()),
    }
}

/// The login of a send: an app password, or a Google access token for `AUTH XOAUTH2`.
#[derive(Clone, Copy)]
pub enum Login<'a> {
    /// The app password.
    Password(&'a str),
    /// A Google access token.
    Token(&'a str),
}

/// Sends `msg` and logs in with `email` and the app password.
///
/// With `cfg.tls`, the connection uses implicit TLS from the start, as Gmail does on port 465. Port 587
/// with STARTTLS is not supported.
///
/// Gmail stores the sent message in Sent by itself. A rejected login gives `Error::Auth`.
/// A failed connection gives `Error::Network`.
pub fn send(cfg: &ServerConfig, email: &str, password: &str, msg: Message) -> Result<()> {
    send_raw(
        cfg,
        email,
        Login::Password(password),
        msg.envelope(),
        &msg.formatted(),
    )
}

/// Sends `msg` as `send` does, but logs in with `AUTH XOAUTH2` and a Google access token. A refused token gives
/// `Error::Auth`.
pub fn send_oauth(cfg: &ServerConfig, email: &str, token: &str, msg: &Message) -> Result<()> {
    send_raw(
        cfg,
        email,
        Login::Token(token),
        msg.envelope(),
        &msg.formatted(),
    )
}

/// Sends the formatted message `raw` to the addresses of `envelope`, with the login of `email`. A held send uses it:
/// it sends the bytes that the store kept, so the message never changes between the hold and the send.
///
/// Gmail sends a refusal of a token as a `334` challenge with a base64 JSON error. The client answers it with an
/// empty line, then the `535` reply comes. lettre cannot answer that challenge, so the token login runs the commands
/// itself.
pub fn send_raw(
    cfg: &ServerConfig,
    email: &str,
    login: Login<'_>,
    envelope: &Envelope,
    raw: &[u8],
) -> Result<()> {
    let token = match login {
        Login::Password(password) => {
            let builder = if cfg.tls {
                SmtpTransport::relay(&cfg.host).map_err(|e| Error::Network(e.to_string()))?
            } else {
                SmtpTransport::builder_dangerous(&cfg.host).tls(Tls::None)
            };
            let transport = builder
                .port(cfg.port)
                .timeout(Some(TIMEOUT))
                .credentials(Credentials::new(email.to_owned(), password.to_owned()))
                .authentication(vec![Mechanism::Plain, Mechanism::Login])
                .build();
            return transport.send_raw(envelope, raw).map(drop).map_err(error);
        }
        Login::Token(token) => token,
    };
    let tls = match cfg.tls {
        true => Some(TlsParameters::new(cfg.host.clone()).map_err(error)?),
        false => None,
    };
    let mut conn = SmtpConnection::connect(
        (cfg.host.as_str(), cfg.port),
        Some(TIMEOUT),
        &ClientId::default(),
        tls.as_ref(),
        None,
    )
    .map_err(error)?;
    let reply = conn
        .command(format!(
            "AUTH XOAUTH2 {}\r\n",
            crate::oauth::xoauth2(email, token)
        ))
        .map_err(error)?;
    if reply.has_code(334) {
        conn.command("\r\n").map_err(error)?;
        return Err(Error::Auth("Gmail refused the sign-in.".into()));
    }
    conn.send(envelope, raw).map_err(error)?;
    let _ = conn.quit();
    Ok(())
}

/// Builds the envelope of a held send: the sender `from` and every recipient, Bcc included.
pub fn envelope(from: &str, rcpt: &[String]) -> Result<Envelope> {
    let parse = |a: &str| {
        a.parse::<Address>()
            .map_err(|_| Error::Invalid(format!("not an address: {a}")))
    };
    let to = rcpt.iter().map(|a| parse(a)).collect::<Result<Vec<_>>>()?;
    Envelope::new(Some(parse(from)?), to).map_err(|e| Error::Invalid(e.to_string()))
}
