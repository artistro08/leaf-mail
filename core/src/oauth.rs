//! Google sign-in for mail and contacts: the installed-app flow with a loopback redirect and PKCE, the token
//! refresh, and the SASL XOAUTH2 string of IMAP and SMTP.
//!
//! See <https://developers.google.com/identity/protocols/oauth2/native-app>.

use crate::model::{Error, Result};
use crate::service::Endpoints;
use base64::Engine;
use base64::engine::general_purpose::{STANDARD, URL_SAFE_NO_PAD};
use reqwest::blocking::{Client, Response};
use serde::Deserialize;
use std::collections::HashMap;
use std::io::{ErrorKind, Read, Write};
use std::net::{TcpListener, TcpStream};
use std::thread;
use std::time::{Duration, Instant};

/// The scopes of the sign-in: mail (IMAP and SMTP), read-only contacts, other contacts, the profile and the Gmail
/// settings (to read the sendAs signatures).
const SCOPES: &str = "https://mail.google.com/ openid https://www.googleapis.com/auth/contacts.readonly \
    https://www.googleapis.com/auth/contacts.other.readonly https://www.googleapis.com/auth/userinfo.profile \
    https://www.googleapis.com/auth/userinfo.email https://www.googleapis.com/auth/gmail.settings.basic";

/// Longest time that the loopback listener waits for the browser.
const WAIT: Duration = Duration::from_secs(300);

/// Longest time that the listener reads one request of the browser.
const READ_WAIT: Duration = Duration::from_secs(5);

/// The text of the page that the browser shows after the sign-in. Fixed text only: nothing from the query shows.
const PAGE: &str =
    "<h1>You're signed in</h1><p>You can close this tab and go back to Leaf Mail.</p>";

/// The text of the page that the browser shows after a failed sign-in.
const FAIL_PAGE: &str = "<h1>Sign-in didn't finish</h1><p>You can close this tab and go back to Leaf Mail to try again.</p>";

/// Leaf Mail's icon, for the favicon and the image of the page.
const ICON: &str = include_str!("../../assets-src/Mail.svg");

/// The page around the text: Leaf Mail's icon on a card in the light or dark colors of Windows 11 (the theme of
/// the browser), and the button in the blue of the icon. Leaf Calendar's sign-in page, copied. `{icon}`,
/// `{refresh}`, `{content}` and `{action}` are replaced.
const PAGE_HTML: &str = r##"<!doctype html>
<html lang="en">
    <head>
        <meta charset="utf-8">
        <meta name="viewport" content="width=device-width, initial-scale=1">
        <meta name="color-scheme" content="light dark">{refresh}
        <title>Leaf Mail</title>
        <link rel="icon" href="{icon}">
        <style>
          :root {
            --page: #f3f3f3;
            --card: #ffffff;
            --stroke: rgba(0, 0, 0, 0.0578);
            --text: #1a1a1a;
            --text-secondary: #5d5d5d;
            --accent: #1565C0;
            --accent-hover: #1E74D0;
            --on-accent: #FFFFFF;
          }
          @media (prefers-color-scheme: dark) {
            :root {
              --page: #202020;
              --card: #2b2b2b;
              --stroke: rgba(255, 255, 255, 0.0698);
              --text: #ffffff;
              --text-secondary: #c5c5c5;
              --accent: #3B9BF5;
              --accent-hover: #5AACF7;
              --on-accent: #000000;
            }
          }
          html, body { height: 100%; margin: 0; }
          body {
            display: flex;
            align-items: center;
            justify-content: center;
            padding: 16px;
            box-sizing: border-box;
            background: var(--page);
            color: var(--text);
            font-family: "Segoe UI Variable Text", "Segoe UI", sans-serif;
          }
          main {
            max-width: 400px;
            padding: 32px;
            border: 1px solid var(--stroke);
            border-radius: 8px;
            background: var(--card);
            text-align: center;
          }
          img { width: 64px; height: 64px; }
          h1 { margin: 16px 0 8px; font-family: "Segoe UI Variable Display", "Segoe UI", sans-serif; font-size: 28px; font-weight: 600; }
          p { margin: 0 0 24px; color: var(--text-secondary); font-size: 14px; line-height: 20px; }
          a {
            display: inline-block;
            padding: 6px 16px;
            border-radius: 4px;
            background: var(--accent);
            color: var(--on-accent);
            font-size: 14px;
            text-decoration: none;
            transition: background-color 83ms ease-out;
          }
          a:hover { background: var(--accent-hover); }
          p.action { margin: 0; }
          a:focus-visible { outline: 2px solid var(--text); outline-offset: 2px; }
        </style>
    </head>
    <body>
        <main>
            <img src="{icon}" alt="">
            {content}{action}
        </main>
    </body>
</html>
"##;

/// Time that one request to Google or a photo service can take.
const HTTP_TIMEOUT: Duration = Duration::from_secs(15);

/// Most redirects that a request follows.
const REDIRECTS: usize = 3;

/// Largest reply of the token and the profile endpoints.
pub(crate) const SMALL_REPLY: usize = 64 * 1024;

/// The OAuth client that the user made in Google Cloud.
pub(crate) struct OAuthClient {
    pub(crate) id: String,
    pub(crate) secret: String,
}

/// Tokens from the token endpoint.
#[derive(Deserialize)]
pub(crate) struct Tokens {
    pub(crate) access_token: String,
    /// Lifetime of the access token, in seconds. Google always sends it. Without it, one hour.
    #[serde(default = "default_expires_in")]
    pub(crate) expires_in: u64,
    /// Only the code exchange gives it.
    #[serde(default)]
    pub(crate) refresh_token: Option<String>,
    /// The scopes that the token has, separated by spaces. Google sends it.
    #[serde(default)]
    pub(crate) scope: Option<String>,
}

fn default_expires_in() -> u64 {
    3600
}

/// Gives the SHA-256 of `data` as lower-case hex.
pub(crate) fn sha256_hex(data: &[u8]) -> String {
    use std::fmt::Write as _;
    let digest = aws_lc_rs::digest::digest(&aws_lc_rs::digest::SHA256, data);
    digest
        .as_ref()
        .iter()
        .fold(String::with_capacity(64), |mut hex, b| {
            let _ = write!(hex, "{b:02x}");
            hex
        })
}

/// Gives the SASL XOAUTH2 initial response of IMAP and SMTP, as base64: `user=<email>^Aauth=Bearer <token>^A^A`.
/// It holds the access token, so it must not go into a log or an error text.
///
/// See <https://developers.google.com/workspace/gmail/imap/xoauth2-protocol>.
pub(crate) fn xoauth2(email: &str, token: &str) -> String {
    STANDARD.encode(format!("user={email}\x01auth=Bearer {token}\x01\x01"))
}

/// Gives `bytes` random bytes as base64url text.
pub(crate) fn random(bytes: usize) -> Result<String> {
    let mut buffer = vec![0; bytes];
    aws_lc_rs::rand::fill(&mut buffer)
        .map_err(|_| Error::Invalid("cannot make random bytes".into()))?;
    Ok(URL_SAFE_NO_PAD.encode(buffer))
}

/// Makes the HTTP client of the contacts and the photos. It follows at most `REDIRECTS` redirects, and only to
/// HTTPS addresses.
pub(crate) fn http_client() -> Result<Client> {
    let policy = reqwest::redirect::Policy::custom(|attempt| {
        if attempt.previous().len() > REDIRECTS || attempt.url().scheme() != "https" {
            attempt.stop()
        } else {
            attempt.follow()
        }
    });
    Client::builder()
        .timeout(HTTP_TIMEOUT)
        .user_agent("LeafMail")
        .redirect(policy)
        .build()
        .map_err(|e| Error::Network(format!("cannot start HTTP: {e}")))
}

/// Reads a body of at most `cap` bytes. A larger body gives a protocol error, a failed read a network error.
pub(crate) fn read_capped(response: Response, cap: usize) -> Result<Vec<u8>> {
    let large = || Error::Protocol("The reply is too large.".into());
    if response.content_length().is_some_and(|n| n > cap as u64) {
        return Err(large());
    }
    let mut bytes = Vec::new();
    response
        .take(cap as u64 + 1)
        .read_to_end(&mut bytes)
        .map_err(|e| Error::Network(format!("The reply was cut off: {e}")))?;
    match bytes.len() > cap {
        true => Err(large()),
        false => Ok(bytes),
    }
}

/// Writes the success or the failure page to the browser and closes the connection. With `scheme` (for
/// example `leaf-mail`), the page opens `<scheme>:` at once and shows it as the button "Open Leaf Mail", which
/// brings Leaf Mail forward.
pub(crate) fn page(mut stream: TcpStream, ok: bool, scheme: Option<&str>) {
    let body = html(ok, scheme);
    let reply = format!(
        "HTTP/1.1 200 OK\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {}\r\n\
         Connection: close\r\n\r\n{body}",
        body.len()
    );
    let _ = stream.write_all(reply.as_bytes());
}

/// Makes the HTML of the sign-in page. A scheme with other characters than letters, digits, `+`, `-` and `.`
/// is ignored, so it cannot change the HTML.
fn html(ok: bool, scheme: Option<&str>) -> String {
    let scheme = scheme.filter(|s| {
        !s.is_empty()
            && s.chars()
                .all(|c| c.is_ascii_alphanumeric() || matches!(c, '+' | '-' | '.'))
    });
    let (refresh, action) = match scheme {
        Some(s) => (
            format!("\n        <meta http-equiv=\"refresh\" content=\"0;url={s}:\">"),
            format!("\n            <p class=\"action\"><a href=\"{s}:\">Open Leaf Mail</a></p>"),
        ),
        None => (String::new(), String::new()),
    };
    let icon = format!("data:image/svg+xml;base64,{}", STANDARD.encode(ICON));
    PAGE_HTML
        .replace("{refresh}", &refresh)
        .replace("{icon}", &icon)
        .replace("{content}", if ok { PAGE } else { FAIL_PAGE })
        .replace("{action}", &action)
}

/// Maps an HTTP failure to a network error. The text has no URL, because a URL can hold a code.
pub(crate) fn network(e: reqwest::Error) -> Error {
    Error::Network(format!("Google cannot be reached: {}", e.without_url()))
}

/// A sign-in that waits for the browser.
pub(crate) struct Pending {
    /// `wait` takes it, so the port closes when the wait ends.
    listener: Option<TcpListener>,
    redirect: String,
    verifier: String,
    state: String,
    /// The URL scheme of the app for the page's button, for example `leaf-mail`.
    scheme: Option<String>,
    /// The sign-in URL for the browser.
    pub(crate) url: String,
}

impl Pending {
    /// Opens the loopback listener on a free port of 127.0.0.1 and makes the sign-in URL. `email` is the address
    /// that the Google page suggests. `scheme` is the URL scheme of the app for the page's button.
    pub(crate) fn start(
        endpoints: &Endpoints,
        client_id: &str,
        email: Option<&str>,
        scheme: Option<String>,
    ) -> Result<Pending> {
        let listener = TcpListener::bind("127.0.0.1:0")
            .and_then(|l| l.set_nonblocking(true).map(|()| l))
            .map_err(|e| Error::Network(format!("cannot open the sign-in port: {e}")))?;
        let port = listener
            .local_addr()
            .map_err(|e| Error::Network(format!("cannot open the sign-in port: {e}")))?
            .port();
        let redirect = format!("http://127.0.0.1:{port}");
        let verifier = random(32)?;
        let state = random(16)?;
        let challenge = URL_SAFE_NO_PAD.encode(aws_lc_rs::digest::digest(
            &aws_lc_rs::digest::SHA256,
            verifier.as_bytes(),
        ));
        let mut params = vec![
            ("client_id", client_id),
            ("redirect_uri", &redirect),
            ("response_type", "code"),
            ("scope", SCOPES),
            ("code_challenge", &challenge),
            ("code_challenge_method", "S256"),
            ("state", &state),
            ("access_type", "offline"),
            ("prompt", "consent"),
        ];
        params.extend(email.map(|email| ("login_hint", email)));
        let url = reqwest::Url::parse_with_params(&endpoints.auth, params)
            .map_err(|e| Error::Invalid(format!("bad sign-in address: {e}")))?;
        Ok(Pending {
            listener: Some(listener),
            redirect,
            verifier,
            state,
            scheme,
            url: url.into(),
        })
    }

    /// Waits for the redirect of the browser. Gives the code and the connection of the browser, which gets its
    /// page from `page` when the sign-in ends. Gives `None` when `cancel` gives true. The port closes when this
    /// returns.
    pub(crate) fn wait(
        &mut self,
        cancel: impl Fn() -> bool,
    ) -> Result<Option<(String, TcpStream)>> {
        let listener = self
            .listener
            .take()
            .ok_or_else(|| Error::Invalid("The sign-in ended.".into()))?;
        let end = Instant::now() + WAIT;
        loop {
            if cancel() {
                return Ok(None);
            }
            if Instant::now() >= end {
                return Err(Error::Network(
                    "The Google sign-in took too long. Try again.".into(),
                ));
            }
            match listener.accept() {
                Ok((stream, _)) => {
                    if let Some(result) = self.answer(stream, end) {
                        return result.map(Some);
                    }
                }
                Err(e) if e.kind() == ErrorKind::WouldBlock => {
                    thread::sleep(Duration::from_millis(100))
                }
                Err(e) => return Err(Error::Network(format!("the sign-in port failed: {e}"))),
            }
        }
    }

    /// Reads one request of the browser until `end` or `READ_WAIT`. Gives `None` for a request without the
    /// right `state`, for example `/favicon.ico` or a forged redirect. It gets a 404 reply.
    fn answer(&self, mut stream: TcpStream, end: Instant) -> Option<Result<(String, TcpStream)>> {
        let _ = stream.set_nonblocking(false);
        let deadline = (Instant::now() + READ_WAIT).min(end);
        let mut head = Vec::new();
        let mut buffer = [0; 1024];
        while !head.windows(4).any(|w| w == b"\r\n\r\n") && head.len() < 8192 {
            let left = deadline.saturating_duration_since(Instant::now());
            if left.is_zero() || stream.set_read_timeout(Some(left)).is_err() {
                break;
            }
            match stream.read(&mut buffer) {
                Ok(0) | Err(_) => break,
                Ok(n) => head.extend_from_slice(&buffer[..n]),
            }
        }
        let head = String::from_utf8_lossy(&head);
        let target = head.split_whitespace().nth(1).unwrap_or_default();
        let query = target.split_once('?').map_or("", |(_, q)| q);
        let params: HashMap<String, String> = url::form_urlencoded::parse(query.as_bytes())
            .into_owned()
            .collect();
        if params.get("state") != Some(&self.state) {
            let _ = stream.write_all(
                b"HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n",
            );
            return None;
        }
        let failed = match (params.get("error"), params.get("code")) {
            (Some(error), _) => format!("The Google sign-in did not finish ({error})."),
            (None, Some(code)) => return Some(Ok((code.clone(), stream))),
            (None, None) => "Google sent no sign-in code.".into(),
        };
        page(stream, false, self.scheme.as_deref());
        Some(Err(Error::Auth(failed)))
    }

    /// Writes the success or the failure page to the browser, with the scheme of this sign-in.
    pub(crate) fn page(&self, stream: TcpStream, ok: bool) {
        page(stream, ok, self.scheme.as_deref());
    }

    /// Exchanges the code for tokens.
    pub(crate) fn exchange(
        &self,
        http: &Client,
        endpoints: &Endpoints,
        client: &OAuthClient,
        code: &str,
    ) -> Result<Tokens> {
        let form = [
            ("grant_type", "authorization_code"),
            ("code", code),
            ("code_verifier", &self.verifier),
            ("redirect_uri", &self.redirect),
            ("client_id", &client.id),
            ("client_secret", &client.secret),
        ];
        match post(http, &endpoints.token, &form)? {
            Ok(tokens) => Ok(tokens),
            Err(error) => Err(Error::Auth(format!(
                "Google refused the sign-in ({error})."
            ))),
        }
    }
}

/// Gets a new access token with a refresh token. Gives `None` when Google refused the refresh token or the
/// client: the user revoked the access, the token expired, or the client changed. Another failure gives
/// `Error::Network`, so the account keeps its token and the next sync tries again.
pub(crate) fn refresh(
    http: &Client,
    endpoints: &Endpoints,
    client: &OAuthClient,
    refresh_token: &str,
) -> Result<Option<Tokens>> {
    let form = [
        ("grant_type", "refresh_token"),
        ("refresh_token", refresh_token),
        ("client_id", &client.id),
        ("client_secret", &client.secret),
    ];
    match post(http, &endpoints.token, &form)? {
        Ok(tokens) => Ok(Some(tokens)),
        // A revoked or expired refresh token, or a client that changed or was deleted.
        Err(error)
            if ["invalid_grant", "unauthorized_client", "invalid_client"]
                .contains(&error.as_str()) =>
        {
            Ok(None)
        }
        // A 5xx, a 429, a body that is not JSON or an unknown code is temporary. The next sync tries again.
        Err(error) => Err(Error::Network(format!(
            "Google cannot give a new access token now ({error})."
        ))),
    }
}

/// Posts a form to the token endpoint. Gives the tokens, or the `error` code of a refusal.
fn post(
    http: &Client,
    url: &str,
    form: &[(&str, &str)],
) -> Result<std::result::Result<Tokens, String>> {
    let body: String = url::form_urlencoded::Serializer::new(String::new())
        .extend_pairs(form)
        .finish();
    let response = http
        .post(url)
        .header("Content-Type", "application/x-www-form-urlencoded")
        .body(body)
        .send()
        .map_err(network)?;
    let status = response.status();
    let bytes = read_capped(response, SMALL_REPLY)?;
    if status.is_success() {
        return serde_json::from_slice(&bytes)
            .map(Ok)
            .map_err(|_| Error::Protocol("Google sent bad tokens.".into()));
    }
    #[derive(Deserialize)]
    struct Refusal {
        error: String,
    }
    Ok(Err(serde_json::from_slice::<Refusal>(&bytes)
        .map(|r| r.error)
        .unwrap_or_else(|_| format!("status {}", status.as_u16()))))
}

/// Asks Google to revoke a token. Errors are ignored: the token is deleted here in any case.
pub(crate) fn revoke(http: &Client, endpoints: &Endpoints, token: &str) {
    let body: String = url::form_urlencoded::Serializer::new(String::new())
        .append_pair("token", token)
        .finish();
    let _ = http
        .post(&endpoints.revoke)
        .header("Content-Type", "application/x-www-form-urlencoded")
        .body(body)
        .send();
}

#[cfg(test)]
mod tests {
    use super::*;

    /// Gives the reply that `write` sends to a connected browser.
    fn reply(write: impl FnOnce(TcpStream)) -> String {
        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        let mut browser = TcpStream::connect(listener.local_addr().unwrap()).unwrap();
        write(listener.accept().unwrap().0);
        let mut text = String::new();
        browser.read_to_string(&mut text).unwrap();
        text
    }

    #[test]
    fn success_page_is_leaf_mail_html() {
        let text = reply(|s| page(s, true, Some("leaf-mail-test")));
        for part in [
            "Content-Type: text/html; charset=utf-8",
            "<title>Leaf Mail</title>",
            "<h1>You're signed in</h1>",
            "<p>You can close this tab and go back to Leaf Mail.</p>",
            "data:image/svg+xml;base64,",
            "url=leaf-mail-test:",
            "<a href=\"leaf-mail-test:\">Open Leaf Mail</a>",
            "#1565C0",
            "#3B9BF5",
        ] {
            assert!(text.contains(part), "{part}");
        }
        let (head, body) = text.split_once("\r\n\r\n").unwrap();
        assert!(head.contains(&format!("Content-Length: {}", body.len())));
    }

    #[test]
    fn failure_page_says_did_not_finish() {
        let pending = Pending::start(
            &Endpoints::default(),
            "ID",
            None,
            Some("leaf-mail-test".into()),
        )
        .unwrap();
        let address = pending.listener.as_ref().unwrap().local_addr().unwrap();
        let mut browser = TcpStream::connect(address).unwrap();
        let request = format!(
            "GET /?state={}&error=EVIL_VALUE HTTP/1.1\r\n\r\n",
            pending.state
        );
        browser.write_all(request.as_bytes()).unwrap();
        let stream = loop {
            match pending.listener.as_ref().unwrap().accept() {
                Ok((stream, _)) => break stream,
                Err(_) => thread::sleep(Duration::from_millis(10)),
            }
        };
        let end = Instant::now() + Duration::from_secs(5);
        assert!(matches!(pending.answer(stream, end), Some(Err(_))));
        let mut text = String::new();
        browser.read_to_string(&mut text).unwrap();
        assert!(text.contains("<h1>Sign-in didn't finish</h1>"));
        assert!(
            text.contains("<p>You can close this tab and go back to Leaf Mail to try again.</p>")
        );
        assert!(!text.contains("EVIL_VALUE"));
        assert!(!text.contains("You're signed in"));
    }

    #[test]
    fn page_without_scheme_has_no_link() {
        let text = reply(|s| page(s, true, None));
        assert!(text.contains("<h1>You're signed in</h1>"));
        assert!(!text.contains("http-equiv=\"refresh\""));
        assert!(!text.contains("<a"));
    }

    #[test]
    fn scheme_with_markup_is_ignored() {
        let text = html(true, Some("x\"><script>"));
        assert!(!text.contains("<a"));
        assert!(!text.contains("http-equiv"));
        assert!(!text.contains("<script>"));
    }

    #[test]
    fn missing_expires_in_is_one_hour() {
        let tokens: Tokens = serde_json::from_str(r#"{"access_token": "A"}"#).unwrap();
        assert_eq!(tokens.expires_in, 3600);
    }
}
