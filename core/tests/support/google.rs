//! A fake Google for tests: sign-in with PKCE, tokens, userinfo, the People API, the Gmail API (`sendAs`), DNS,
//! Gravatar and the icon service. `Harness` runs a service against it.

use super::fake_http::{FakeHttp, Request as HttpRequest, Response};
use super::fake_imap::{FakeImap, FakeMailbox, FakeMessage};
use super::fake_smtp::FakeSmtp;
use aws_lc_rs::digest::{SHA256, digest};
use base64::Engine;
use base64::engine::general_purpose::URL_SAFE_NO_PAD;
use mail_core::service::{Request, Service};
use serde_json::{Value, json};
use std::collections::HashMap;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicU32, Ordering};
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

pub const ME: &str = "me@example.com";
pub const SVG: &[u8] = b"<svg xmlns=\"http://www.w3.org/2000/svg\"/>";
/// The headline of the page after the sign-in.
pub const PAGE: &str = "<h1>You're signed in</h1>";
/// The headline of the page after a failed sign-in.
pub const FAIL_PAGE: &str = "<h1>Sign-in didn't finish</h1>";

/// Behavior of the fake Google.
pub struct Google {
    pub base: String,
    /// The address that the userinfo endpoint gives.
    pub email: String,
    /// The PKCE challenge of the last sign-in URL.
    pub challenge: Option<String>,
    /// `expires_in` of the access token of the code exchange.
    pub expires_in: i64,
    /// True after the user revoked the access.
    pub revoked: bool,
    /// True to refuse the access token of the code exchange at the People API.
    pub refuse_first_token: bool,
    /// Access tokens that the fake gave.
    pub issued: u32,
    /// `email_verified` of the userinfo endpoint.
    pub verified: bool,
    /// The `error` of a refused refresh.
    pub refresh_error: &'static str,
    /// True to answer 503 at the photo and DNS endpoints.
    pub down: bool,
    /// Statuses to answer, one per refresh, before the refreshes work again. The body is not JSON.
    pub refresh_outage: Vec<u16>,
    /// The `scope` field of each token reply. `None` leaves it out.
    pub scope: Option<String>,
    /// The `sendAs` list of the Gmail API.
    pub send_as: Value,
    /// True to refuse the Gmail API with a 403 `insufficientPermissions`, as for a token without the scope.
    pub no_settings_scope: bool,
    /// An error status for the sendAs list, or none.
    pub send_as_status: Option<u16>,
}

/// All scopes of the sign-in, with `gmail.settings.basic`.
pub const ALL_SCOPES: &str = "https://mail.google.com/ openid https://www.googleapis.com/auth/contacts.readonly \
    https://www.googleapis.com/auth/contacts.other.readonly https://www.googleapis.com/auth/userinfo.profile \
    https://www.googleapis.com/auth/userinfo.email https://www.googleapis.com/auth/gmail.settings.basic";

impl Google {
    pub fn token(&mut self) -> String {
        self.issued += 1;
        format!("A{}", self.issued)
    }

    pub fn token_ok(&self, request: &HttpRequest) -> bool {
        match request.bearer() {
            Some("A1") => !self.refuse_first_token,
            Some(token) => token.starts_with('A'),
            None => false,
        }
    }
}

pub fn hash(email: &str) -> String {
    digest(&SHA256, email.as_bytes())
        .as_ref()
        .iter()
        .map(|b| format!("{b:02x}"))
        .collect()
}

pub fn handle(google: &Mutex<Google>, r: &HttpRequest) -> Response {
    let mut g = google.lock().unwrap();
    let base = g.base.clone();
    let path = r.path.as_str();
    let photo_paths = ["/resolve", "/logo.svg", "/img/", "/avatar/", "/ip3/"];
    if g.down && photo_paths.iter().any(|p| path.starts_with(p)) {
        return Response::status(503);
    }
    match path {
        "/token" => {
            let form = r.form();
            if form.get("grant_type").is_some_and(|t| t == "refresh_token")
                && !g.refresh_outage.is_empty()
            {
                return Response::status(g.refresh_outage.remove(0));
            }
            match form.get("grant_type").map(String::as_str) {
                Some("authorization_code") => {
                    let verifier = &form["code_verifier"];
                    let challenge = URL_SAFE_NO_PAD.encode(digest(&SHA256, verifier.as_bytes()));
                    if form["code"] != "CODE" || g.challenge.as_deref() != Some(&challenge) {
                        return Response::json(400, json!({"error": "invalid_grant"}));
                    }
                    let access = g.token();
                    let mut reply = json!({"access_token": access, "expires_in": g.expires_in,
                                           "refresh_token": "R1", "token_type": "Bearer"});
                    if let Some(scope) = &g.scope {
                        reply["scope"] = json!(scope);
                    }
                    Response::json(200, reply)
                }
                Some("refresh_token") if !g.revoked && form["refresh_token"] == "R1" => {
                    let access = g.token();
                    let mut reply = json!({"access_token": access, "expires_in": g.expires_in});
                    if let Some(scope) = &g.scope {
                        reply["scope"] = json!(scope);
                    }
                    Response::json(200, reply)
                }
                _ => Response::json(
                    400,
                    json!({"error": g.refresh_error, "error_description": "Token has been expired or revoked."}),
                ),
            }
        }
        "/userinfo" if r.bearer().is_some_and(|t| t.starts_with('A')) => Response::json(
            200,
            json!({"email": g.email, "email_verified": g.verified, "picture": format!("{base}/img/me.png")}),
        ),
        "/v1/people/me/connections" if g.token_ok(r) => {
            let page = match (r.query.get("syncToken"), r.query.get("pageToken")) {
                (Some(_), _) => json!({
                    "connections": [{"resourceName": "people/c3", "metadata": {"deleted": true}}],
                    "nextSyncToken": "S2",
                }),
                (None, None) => json!({
                    "connections": [
                        {"resourceName": "people/c1", "names": [{"displayName": "Ann Lee"}],
                         "emailAddresses": [{"value": "Ann@Brand.com"}],
                         "photos": [{"url": format!("{base}/img/ann.png")}]},
                        {"resourceName": "people/c2", "names": [{"displayName": "Bob Stone"}],
                         "emailAddresses": [{"value": "bstone@corp.com"}],
                         "photos": [{"url": format!("{base}/img/default.png"), "default": true}]},
                    ],
                    "nextPageToken": "p2",
                }),
                (None, Some(_)) => json!({
                    "connections": [
                        {"resourceName": "people/c3", "names": [{"displayName": "Dave Old"}],
                         "emailAddresses": [{"value": "dave@old.com"}]},
                    ],
                    "nextSyncToken": "S1",
                }),
            };
            Response::json(200, page)
        }
        "/v1/otherContacts" if g.token_ok(r) => Response::json(
            200,
            json!({
                "otherContacts": [
                    {"resourceName": "otherContacts/o1", "emailAddresses": [{"value": "carol@x.org"}]},
                ],
                "nextSyncToken": "O1",
            }),
        ),
        "/v1/people/me/connections" | "/v1/otherContacts" | "/userinfo" => {
            Response::json(401, json!({"error": {"code": 401}}))
        }
        "/resolve" => {
            let name = r.query.get("name").cloned().unwrap_or_default();
            match name.as_str() {
                "default._bimi.brand.com" | "default._bimi.gmail.com" => Response::json(
                    200,
                    json!({"Status": 0, "Answer": [{"name": format!("{name}."), "type": 16,
                        "data": format!("\"v=BIMI1; l={base}/logo.svg; a=;\"")}]}),
                ),
                _ => Response::json(200, json!({"Status": 3})),
            }
        }
        "/gmail/v1/users/me/settings/sendAs" if g.token_ok(r) && g.send_as_status.is_some() => {
            Response::status(g.send_as_status.unwrap())
        }
        "/gmail/v1/users/me/settings/sendAs" if g.token_ok(r) => match g.no_settings_scope {
            true => Response::json(
                403,
                json!({"error": {"code": 403, "status": "PERMISSION_DENIED",
                       "errors": [{"reason": "insufficientPermissions"}]}}),
            ),
            false => Response::json(200, json!({"sendAs": g.send_as})),
        },
        "/gmail/v1/users/me/settings/sendAs" => {
            Response::json(401, json!({"error": {"code": 401}}))
        }
        "/revoke" => Response::json(200, json!({})),
        "/logo.svg" => Response::bytes("image/svg+xml", SVG),
        "/ip3/big.com.ico" => Response::bytes("image/x-icon", &vec![0; 2 * 1024 * 1024]),
        _ if path.starts_with("/img/slow/") => {
            std::thread::sleep(std::time::Duration::from_secs(2));
            let png = base64::engine::general_purpose::STANDARD
                .decode(SLOW_PNG)
                .unwrap();
            Response::bytes("image/png", &png)
        }
        _ if path.starts_with("/img/") => {
            Response::bytes("image/png", format!("PNG-{}", &path[5..]).as_bytes())
        }
        _ if path == format!("/avatar/{}", hash("redir@shop.com")) => {
            Response::redirect(&format!("{base}/img/redirected.png"))
        }
        _ if path.starts_with("/avatar/") => {
            let known = [hash("grav@shop.com"), hash("ann@brand.com"), hash(ME)];
            match known.iter().any(|h| path == format!("/avatar/{h}")) {
                true if r.query.get("d").map(String::as_str) == Some("404") => {
                    Response::bytes("image/jpeg", b"GRAVATAR")
                }
                _ => Response::not_found(),
            }
        }
        "/ip3/shop.com.ico"
        | "/ip3/gmail.com.ico"
        | "/ip3/brand.com.ico"
        | "/ip3/example.com.ico" => Response::bytes("image/x-icon", b"ICON"),
        _ => Response::not_found(),
    }
}

/// A red PNG of 300 x 400 pixels. `/img/slow/...` gives it after 2 s.
const SLOW_PNG: &str = "iVBORw0KGgoAAAANSUhEUgAAASwAAAGQCAIAAACbF8osAAADQ0lEQVR42u3TQQ0AAAgDsUmZfzVIwgV8mlTBJZdpgUeRAEwIJgRMCCYETAgmBEwIJgRMCCYETAgmBEwIJgRMCCYETAgmBEwIJgRMCCYETAgmBEwIJgRMCCYETAgmBEwIJgRMCCYETAgmBEwIJgRMCCYETAgmBEwIJgRMCCYETAgmBEwIJgRMCCYETAgmBEwIJgRMCCYETAgmBEwIJgRMCCYEE6oAJgQTAiYEEwImBBMCJgQTAiYEEwImBBMCJgQTAiYEEwImBBMCJgQTAiYEEwImBBMCJgQTAiYEEwImBBMCJgQTAiYEEwImBBMCJgQTAiYEEwImBBMCJgQTAiYEEwImBBMCJgQTAiYEEwImBBMCJgQTAiYEEwImBBMCJgQTAiYEE4IJVQATggkBE4IJAROCCQETggkBE4IJAROCCQETggkBE4IJAROCCQETggkBE4IJAROCCQETggkBE4IJAROCCQETggkBE4IJAROCCQETggkBE4IJAROCCQETggkBE4IJAROCCQETggkBE4IJAROCCQETggkBE4IJAROCCQETggkBE4IJwYSACcGEgAnBhIAJwYSACcGEgAnBhIAJwYSACcGEgAnBhIAJwYSACcGEgAnBhIAJwYSACcGEgAnBhIAJwYSACcGEgAnBhIAJwYSACcGEgAnBhIAJwYSACcGEgAnBhIAJwYSACcGEgAnBhIAJwYSACcGEgAnBhIAJwYSACcGEYEIJwIRgQsCEYELAhGBCwIRgQsCEYELAhGBCwIRgQsCEYELAhGBCwIRgQsCEYELAhGBCwIRgQsCEYELAhGBCwIRgQsCEYELAhGBCwIRgQsCEYELAhGBCwIRgQsCEYELAhGBCwIRgQsCEYELAhGBCwIRgQsCEYELAhGBCwIRgQsCEYEIwoQpgQjAhYEIwIWBCMCFgQjAhYEIwIWBCMCFgQjAhYEIwIWBCMCFgQjAhYEIwIWBCMCFgQjAhYEIwIWBCMCFgQjAhYEIwIWBCMCFgQjAhYEIwIWBCMCFgQjAhYEIwIWBCMCFgQjAhYEIwIWBCMCFgQjAhYEIwIWBCMCFgQjAhYEIwIZhQBTAhmBAwIZgQMCGYEDAhmBAwIZgQuLIdhykvmmeT4gAAAABJRU5ErkJggg==";

/// A service on a test data folder, with a fake Google. Drop closes the service, then deletes the folder.
pub struct Harness {
    pub service: Option<Service>,
    pub events: Arc<Mutex<Vec<Value>>>,
    pub dir: PathBuf,
    pub fake: FakeHttp,
    pub google: Arc<Mutex<Google>>,
    pub imap: Option<FakeImap>,
    pub smtp: Option<FakeSmtp>,
    pub extra: Value,
}

impl Drop for Harness {
    fn drop(&mut self) {
        if let Some(service) = self.service.take() {
            service.close();
        }
        let _ = std::fs::remove_dir_all(&self.dir);
    }
}

pub fn temp_dir() -> PathBuf {
    static NEXT: AtomicU32 = AtomicU32::new(0);
    let dir = std::env::temp_dir().join(format!(
        "mail-photos-{}-{}-{}",
        std::process::id(),
        std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .unwrap()
            .as_nanos(),
        NEXT.fetch_add(1, Ordering::Relaxed)
    ));
    std::fs::create_dir_all(&dir).unwrap();
    dir
}

impl Harness {
    /// Starts a service with the fake endpoints and signs in `ME` against a fake IMAP server with `mail()`.
    /// `extra` adds config fields.
    pub fn new(extra: Value) -> Harness {
        Harness::online(extra, mail())
    }

    /// Starts an online service against a fake IMAP server with `messages`, and signs in `ME`.
    pub fn online(extra: Value, messages: Vec<FakeMessage>) -> Harness {
        Harness::start(extra, Some(FakeImap::start(FakeMailbox::new(messages))))
    }

    pub fn start(extra: Value, imap: Option<FakeImap>) -> Harness {
        let h = Harness::bare(extra, imap);
        let reply = h.ok(json!({"op": "sign_in", "email": ME, "app_password": "abcdabcdabcdabcd"}));
        assert_eq!(reply["account"], 1);
        if h.imap.is_some() {
            h.wait("first sync", |h| h.has_event(&json!({"event": "changed"})));
        }
        h
    }

    /// Starts a service with the fake endpoints and no account. With `imap`, it is online with a fake SMTP server.
    pub fn bare(extra: Value, imap: Option<FakeImap>) -> Harness {
        let google = Arc::new(Mutex::new(Google {
            base: String::new(),
            email: "ME@Example.com".into(),
            challenge: None,
            expires_in: 3600,
            revoked: false,
            refuse_first_token: false,
            issued: 0,
            verified: true,
            refresh_error: "invalid_grant",
            down: false,
            refresh_outage: Vec::new(),
            scope: Some(ALL_SCOPES.into()),
            send_as: json!([]),
            no_settings_scope: false,
            send_as_status: None,
        }));
        let state = google.clone();
        let fake = FakeHttp::start(move |r| handle(&state, r));
        google.lock().unwrap().base.clone_from(&fake.base);
        let mut h = Harness {
            service: None,
            events: Arc::default(),
            dir: temp_dir(),
            fake,
            google,
            smtp: imap.is_some().then(FakeSmtp::start),
            imap,
            extra,
        };
        h.open();
        h
    }

    pub fn config(&self) -> Value {
        let base = &self.fake.base;
        let mut config = json!({
            "data_dir": self.dir,
            "offline": self.imap.is_none(),
            "credentials": "memory",
            "idle": false,
            "undo_delay_ms": 100,
            "google": {
                "auth": format!("{base}/auth"),
                "token": format!("{base}/token"),
                "userinfo": format!("{base}/userinfo"),
                "people": format!("{base}/v1"),
                "dns": format!("{base}/resolve"),
                "gravatar": format!("{base}/avatar"),
                "icons": format!("{base}/ip3"),
                "revoke": format!("{base}/revoke"),
                "gmail": format!("{base}/gmail/v1"),
            },
        });
        if let Some(imap) = &self.imap {
            config["imap"] = json!({"host": "127.0.0.1", "port": imap.port, "tls": false});
            let smtp = self.smtp.as_ref().unwrap();
            config["smtp"] = json!({"host": "127.0.0.1", "port": smtp.port, "tls": false});
            // A send goes to SMTP at once. Without the test fixtures the core ignores it and holds 5 s.
            config["send_hold_ms"] = json!(0);
        }
        for (key, value) in self.extra.as_object().unwrap() {
            config[key] = value.clone();
        }
        config
    }

    pub fn open(&mut self) {
        let config = serde_json::from_value(self.config()).unwrap();
        let events = self.events.clone();
        let sink = Arc::new(move |e: &str| {
            events
                .lock()
                .unwrap()
                .push(serde_json::from_str(e).unwrap());
        });
        self.service = Some(Service::open(config, sink).unwrap());
    }

    /// Closes the service and opens it again on the same folder.
    pub fn restart(&mut self) {
        self.service.take().unwrap().close();
        self.events.lock().unwrap().clear();
        self.open();
    }

    pub fn call(&self, request: Value) -> Result<Value, String> {
        let request: Request = serde_json::from_value(request).unwrap();
        self.service
            .as_ref()
            .unwrap()
            .call(request)
            .map_err(|e| e.to_string())
    }

    pub fn ok(&self, request: Value) -> Value {
        let text = request.to_string();
        self.call(request).unwrap_or_else(|e| panic!("{text}: {e}"))
    }

    pub fn has_event(&self, wanted: &Value) -> bool {
        self.events.lock().unwrap().iter().any(|e| {
            wanted
                .as_object()
                .unwrap()
                .iter()
                .all(|(k, v)| e.get(k) == Some(v))
        })
    }

    pub fn wait(&self, what: &str, mut done: impl FnMut(&Harness) -> bool) {
        let start = Instant::now();
        while !done(self) {
            assert!(
                start.elapsed() < Duration::from_secs(15),
                "timeout: {what}; events: {:?}",
                self.events.lock().unwrap()
            );
            std::thread::sleep(Duration::from_millis(20));
        }
    }

    pub fn configure(&self) {
        let reply = self
            .ok(json!({"op": "oauth_config", "client_id": "ID.apps", "client_secret": "SECRET"}));
        assert_eq!(reply, json!({"configured": true, "client_id": "ID.apps"}));
    }

    /// Starts the Google sign-in for account 1 and acts as the browser. Gives the text of the page.
    pub fn sign_in_google(&self) -> String {
        self.google_sign_in(json!({"op": "google_sign_in", "account": 1}))
    }

    /// Starts `request` (a `google_sign_in`) and acts as the browser: checks the sign-in URL and opens the
    /// redirect with the code. Gives the text of the page.
    pub fn google_sign_in(&self, request: Value) -> String {
        let named = request.get("account").is_some();
        let url = self.ok(request)["url"].as_str().unwrap().to_owned();
        let url = url::Url::parse(&url).unwrap();
        assert_eq!(
            url.as_str().split('?').next().unwrap(),
            format!("{}/auth", self.fake.base)
        );
        let query: HashMap<String, String> = url.query_pairs().into_owned().collect();
        assert_eq!(query["client_id"], "ID.apps");
        assert_eq!(query["response_type"], "code");
        assert_eq!(query["code_challenge_method"], "S256");
        assert_eq!(query["access_type"], "offline");
        assert_eq!(query.contains_key("login_hint"), named);
        for scope in [
            "https://mail.google.com/",
            "openid",
            "https://www.googleapis.com/auth/contacts.readonly",
            "https://www.googleapis.com/auth/contacts.other.readonly",
            "https://www.googleapis.com/auth/userinfo.profile",
            "https://www.googleapis.com/auth/userinfo.email",
        ] {
            assert!(query["scope"].split(' ').any(|s| s == scope), "{scope}");
        }
        let redirect = &query["redirect_uri"];
        assert!(redirect.starts_with("http://127.0.0.1:"), "{redirect}");
        assert!(query["state"].len() >= 16);
        assert!(query["code_challenge"].len() >= 43);
        self.google.lock().unwrap().challenge = Some(query["code_challenge"].clone());
        // A reply with a wrong or no state is not the sign-in, also with an error.
        for wrong in [
            "?state=bad&code=CODE",
            "?error=access_denied",
            "/favicon.ico",
        ] {
            let reply = reqwest::blocking::get(format!("{redirect}/{wrong}")).unwrap();
            assert_eq!(reply.status().as_u16(), 404, "{wrong}");
        }
        let back = format!("{redirect}/?state={}&code=CODE&scope=x", query["state"]);
        reqwest::blocking::get(back).unwrap().text().unwrap()
    }

    /// Configures the client and connects the contacts of account 1.
    pub fn connect(&self) {
        self.configure();
        assert!(self.sign_in_google().contains(PAGE));
        self.wait("connected", |h| {
            h.has_event(&json!({"event": "contacts_status", "account": 1, "state": "connected"}))
        });
    }

    pub fn account(&self) -> Value {
        self.ok(json!({"op": "accounts"}))["accounts"][0].clone()
    }

    pub fn accounts(&self) -> Vec<Value> {
        self.ok(json!({"op": "accounts"}))["accounts"]
            .as_array()
            .unwrap()
            .clone()
    }

    /// Tells if Credential Manager (the memory store here) has a secret.
    pub fn credential(&self, service: &str, user: &str) -> bool {
        self.ok(json!({"op": "debug_credential", "service": service, "user": user}))["stored"]
            .as_bool()
            .unwrap()
    }

    /// Signs in with Google as `email` with `google_sign_in {}` and waits until the account is connected.
    /// Gives its number.
    pub fn add_google(&self, email: &str) -> u64 {
        self.google.lock().unwrap().email = email.into();
        assert!(
            self.google_sign_in(json!({"op": "google_sign_in"}))
                .contains(PAGE)
        );
        self.wait("signed in", |h| {
            h.has_event(&json!({"event": "google_sign_in", "state": "connected", "email": email}))
        });
        let event = self.event(|e| e["event"] == "google_sign_in" && e["email"] == email);
        event["account"].as_u64().unwrap()
    }

    /// Gives the last event that matches.
    pub fn event(&self, matches: impl Fn(&Value) -> bool) -> Value {
        self.events
            .lock()
            .unwrap()
            .iter()
            .rev()
            .find(|e| matches(e))
            .cloned()
            .unwrap()
    }

    /// Counts the refreshes at the token endpoint.
    pub fn refreshes(&self) -> usize {
        self.fake
            .requests_to("/token")
            .iter()
            .filter(|r| r.form()["grant_type"] == "refresh_token")
            .count()
    }

    /// Sends a short message from `account`, and waits until SMTP accepted a message or the delivery failed. A send
    /// is held first, then the sync thread delivers it. A failed delivery gives the error of its `send_failed` or
    /// `sync_status` event.
    pub fn send(&self, account: u64) -> Result<Value, String> {
        let smtp = self.smtp.as_ref().unwrap();
        let before = smtp.delivered();
        let seen = self.events.lock().unwrap().len();
        let reply = self.call(
            json!({"op": "send", "account": account, "to": ["x@y.com"], "subject": "S", "body": "B"}),
        )?;
        let start = std::time::Instant::now();
        loop {
            if smtp.delivered() > before {
                return Ok(reply);
            }
            let failed = self.events.lock().unwrap()[seen..]
                .iter()
                .find(|e| {
                    (e["event"] == "sync_status" && e["state"] == "error")
                        || e["event"] == "send_failed"
                })
                .map(|e| {
                    e["error"]["message"]
                        .as_str()
                        .unwrap_or_default()
                        .to_owned()
                });
            if let Some(error) = failed {
                return Err(error);
            }
            assert!(
                start.elapsed() < std::time::Duration::from_secs(15),
                "no delivery"
            );
            std::thread::sleep(std::time::Duration::from_millis(20));
        }
    }

    /// Gives the photo reply of `email` after its lookup ended.
    pub fn photo(&self, email: &str) -> Value {
        let request = json!({"op": "photo", "account": 1, "email": email});
        let reply = self.ok(request.clone());
        if reply.get("pending").is_none() {
            return reply;
        }
        let lower = email.to_lowercase();
        self.wait(email, |h| {
            h.has_event(&json!({"event": "photo", "account": 1, "email": lower}))
        });
        let reply = self.ok(request);
        assert!(reply.get("pending").is_none(), "{reply}");
        reply
    }

    pub fn requests_for(&self, part: &str) -> usize {
        self.fake
            .requests()
            .iter()
            .filter(|r| r.path.contains(part) || r.query.values().any(|v| v.contains(part)))
            .count()
    }

    pub fn search(&self, query: &str) -> Vec<String> {
        self.ok(json!({"op": "contacts_search", "query": query}))
            .as_array()
            .unwrap()
            .iter()
            .map(|c| c["email"].as_str().unwrap().to_owned())
            .collect()
    }
}

pub fn file(reply: &Value) -> Vec<u8> {
    std::fs::read(Path::new(reply["path"].as_str().unwrap())).unwrap()
}

/// Gmail's result for mail that passed DMARC for brand.com.
pub const DMARC_PASS: &str = "Authentication-Results: mx.google.com;\r\n       dkim=pass header.i=@brand.com;\r\n       \
                          dmarc=pass (p=REJECT sp=REJECT dis=NONE) header.from=brand.com\r\n";

/// Gmail's result for mail that failed DMARC, with a forged pass below it.
pub const DMARC_FORGED: &str = "Authentication-Results: mx.google.com;\r\n       \
                            dmarc=fail (p=NONE) header.from=brand.com\r\n\
                            Authentication-Results: mx.google.com; dmarc=pass header.from=brand.com\r\n";

/// The mail of most tests: Bob passed DMARC, Eve did not.
pub fn mail() -> Vec<FakeMessage> {
    vec![
        FakeMessage::new(1, raw_with(1, "Bob <bob@brand.com>", "Logo", DMARC_PASS)),
        FakeMessage::new(2, raw_with(2, "Eve <eve@brand.com>", "Fake", DMARC_FORGED)),
    ]
}

pub fn raw(n: u32, from: &str, subject: &str) -> Vec<u8> {
    raw_with(n, from, subject, "")
}

pub fn raw_with(n: u32, from: &str, subject: &str, headers: &str) -> Vec<u8> {
    format!(
        "{headers}From: {from}\r\nTo: me@example.com\r\nSubject: {subject}\r\n\
         Date: Mon, 01 Jan 2024 10:00:{n:02} +0000\r\nMessage-ID: <m{n}@example.com>\r\n\
         Content-Type: text/plain\r\n\r\nBody of message {n}\r\n"
    )
    .into_bytes()
}
