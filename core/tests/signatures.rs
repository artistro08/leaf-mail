//! Gmail signatures: the sendAs fetch, the sanitizing, the missing scope, the send and the app-password signature,
//! against a fake Google, IMAP and SMTP on 127.0.0.1.

mod support;

use mail_core::service::Request;
use mail_parser::MessageParser;
use serde_json::{Value, json};
use std::collections::HashMap;
use support::fake_imap::FakeMessage;
use support::google::*;

const SETTINGS_SCOPE: &str = "https://www.googleapis.com/auth/gmail.settings.basic";
const SEND_AS: &str = "/gmail/v1/users/me/settings/sendAs";

/// Two sendAs entries: the default with a link, and an alias.
fn send_as() -> Value {
    json!([
        {"sendAsEmail": ME, "displayName": "Me Example", "isDefault": true,
         "signature": "<div><b>Me Example</b> | Example Inc<br><a href=\"https://example.com\">example.com</a></div>"},
        {"sendAsEmail": "alias@example.com", "displayName": "Alias", "isDefault": false,
         "signature": "<p>Alias team</p>"},
    ])
}

/// Starts a password account with mail, puts `entries` in the fake Gmail API and signs in with Google. Waits for the
/// first signature fetch.
fn connected(entries: Value) -> Harness {
    let h = Harness::new(json!({}));
    h.google.lock().unwrap().send_as = entries;
    h.connect();
    h.wait("signatures", |h| {
        h.has_event(&json!({"event": "signatures_status", "account": 1}))
    });
    h
}

/// Gives the text and the HTML part of the last message of the fake SMTP server.
fn sent(h: &Harness) -> (String, String) {
    // A send is held first, then the sync thread delivers it.
    let smtp = h.smtp.as_ref().unwrap();
    let start = std::time::Instant::now();
    while smtp.delivered() == 0 {
        assert!(
            start.elapsed() < std::time::Duration::from_secs(15),
            "no delivery"
        );
        std::thread::sleep(std::time::Duration::from_millis(20));
    }
    let transcript = smtp.transcript();
    let data = transcript.rsplit("DATA\r\n").next().unwrap();
    let data = data
        .split("\r\n.\r\n")
        .next()
        .unwrap()
        .replace("\r\n..", "\r\n.");
    let message = MessageParser::default().parse(data.as_bytes()).unwrap();
    (
        message.body_text(0).unwrap().into_owned(),
        message.body_html(0).unwrap().into_owned(),
    )
}

#[test]
fn sign_in_requests_settings_scope() {
    let h = Harness::new(json!({}));
    h.configure();

    let url = h.ok(json!({"op": "google_sign_in", "account": 1}))["url"]
        .as_str()
        .unwrap()
        .to_owned();

    let query: HashMap<String, String> = url::Url::parse(&url)
        .unwrap()
        .query_pairs()
        .into_owned()
        .collect();
    assert!(
        query["scope"].split(' ').any(|s| s == SETTINGS_SCOPE),
        "{}",
        query["scope"]
    );
}

#[test]
fn signatures_fetched_from_send_as() {
    let h = connected(send_as());

    let reply = h.ok(json!({"op": "signatures", "account": 1}));

    assert_eq!(reply["source"], "gmail");
    assert_eq!(reply["state"], "ok");
    let items = reply["items"].as_array().unwrap();
    assert_eq!(items.len(), 2);
    assert_eq!(items[0]["send_as"], ME);
    assert_eq!(items[0]["name"], "Me Example");
    assert_eq!(items[0]["default"], true);
    assert_eq!(items[1]["send_as"], "alias@example.com");
    assert_eq!(items[1]["default"], false);
    let text = items[0]["text"].as_str().unwrap();
    assert!(text.contains("Me Example | Example Inc"), "{text}");
    assert!(text.contains("example.com"), "{text}");
    // The app gets the sanitized HTML, to show the signature in the editor.
    assert!(
        items[0]["html"]
            .as_str()
            .is_some_and(|html| html.contains('<')),
        "{reply}"
    );
    let request = &h.fake.requests_to(SEND_AS)[0];
    assert!(request.bearer().is_some_and(|t| t.starts_with('A')));
}

#[test]
fn signature_is_sanitized() {
    let evil = concat!(
        "<div>Ann <script>alert(1)</script>",
        "<img src=x onerror=\"alert(2)\">",
        "<a href=\"javascript:alert(3)\">Click me</a>",
        "<iframe src=\"https://t.example/frame\"></iframe>",
        "<span style=\"color: red; background:url(https://t.example/p)\">Red</span>",
        "<img src=\"http://cdn.example/pixel.gif\">",
        "<img src=\"ftp://t.example/pixel.gif\">",
        "<img src=\"https://cdn.example/logo.png\" alt=\"Logo\">",
        "<style>body{background:url(https://t.example/s)}</style>",
        "<a href=\"&#1;data:text/html,<b>x</b>\">Ctl</a>",
        "<a href=\"da&#10;ta:text/html,<b>y</b>\">Line</a>",
        "<span style=\"background-image: image-set(https://t.example/a 1x)\">A</span>",
        "<span style=\"background-image: image(https://t.example/b)\">B</span>",
        "<span style=\"background-image: cross-fade(https://t.example/c)\">C</span>",
        "<a href=\"https://example.com/site\">Site</a></div>",
    );
    let h = connected(json!([
        {"sendAsEmail": ME, "displayName": "Me", "isDefault": true, "signature": evil},
    ]));

    h.ok(json!({"op": "send", "account": 1, "to": ["x@y.com"], "subject": "S", "body": "B", "signature": ME}));

    // The app gets the same sanitized HTML.
    let listed = h.ok(json!({"op": "signatures", "account": 1}))["items"][0]["html"]
        .as_str()
        .unwrap()
        .to_owned();
    for gone in [
        "<script",
        "onerror",
        "javascript:",
        "<iframe",
        "url(",
        "ftp:",
    ] {
        assert!(!listed.contains(gone), "{gone} in {listed}");
    }
    assert!(
        listed.contains("src=\"https://cdn.example/logo.png\""),
        "{listed}"
    );

    let (_, html) = sent(&h);
    let signature = html.split("gmail_signature").nth(1).unwrap();
    for gone in [
        "<script",
        "alert",
        "onerror",
        "javascript:",
        "<iframe",
        "url(",
        "ftp:",
        "<style",
        "data:",
        "t.example",
    ] {
        assert!(!signature.contains(gone), "{gone} in {signature}");
    }
    assert!(
        signature.contains("src=\"https://cdn.example/logo.png\""),
        "{signature}"
    );
    assert!(
        signature.contains("src=\"http://cdn.example/pixel.gif\""),
        "{signature}"
    );
    assert!(signature.contains("Click me"), "{signature}");
    assert!(
        signature.contains("href=\"https://example.com/site\""),
        "{signature}"
    );
    assert!(signature.contains("color: red"), "{signature}");
}

#[test]
fn missing_signature_scope_keeps_mail_running() {
    // A token reply whose scope has no gmail.settings.basic: no fetch, and the state says so.
    let scopes = ALL_SCOPES.replace(&format!(" {SETTINGS_SCOPE}"), "");
    let h = Harness::new(json!({}));
    h.google.lock().unwrap().scope = Some(scopes);
    h.connect();
    h.ok(json!({"op": "signatures_refresh", "account": 1}));
    assert_eq!(
        h.ok(json!({"op": "signatures", "account": 1}))["state"],
        "needs_scope"
    );
    assert!(h.fake.requests_to(SEND_AS).is_empty());
    mail_keeps_working(&h);

    // A token reply without a scope field, and a 403 from the Gmail API.
    let h = Harness::new(json!({}));
    {
        let mut g = h.google.lock().unwrap();
        g.scope = None;
        g.no_settings_scope = true;
    }
    h.connect();
    h.wait("needs scope", |h| {
        h.has_event(&json!({"event": "signatures_status", "account": 1, "state": "needs_scope"}))
    });
    assert_eq!(
        h.ok(json!({"op": "signatures", "account": 1}))["state"],
        "needs_scope"
    );
    assert_eq!(h.fake.requests_to(SEND_AS).len(), 1);
    mail_keeps_working(&h);

    // A new sign-in with the scope gets the signatures.
    {
        let mut g = h.google.lock().unwrap();
        g.scope = Some(ALL_SCOPES.into());
        g.no_settings_scope = false;
        g.send_as = send_as();
    }
    h.events.lock().unwrap().clear();
    h.sign_in_google();
    h.wait("signatures", |h| {
        h.has_event(&json!({"event": "signatures_status", "account": 1, "state": "ok"}))
    });
    let reply = h.ok(json!({"op": "signatures", "account": 1}));
    assert_eq!(reply["state"], "ok");
    assert_eq!(reply["items"].as_array().unwrap().len(), 2);
}

/// The account is not in the Reconnect state, and list, sync and send work.
fn mail_keeps_working(h: &Harness) {
    let account = h.account();
    assert_eq!(account["state"], "ok", "{account}");
    assert_eq!(account["contacts"], "connected", "{account}");
    let items = h.ok(json!({"op": "list", "view": "smart", "account": 1}))["items"].clone();
    assert!(!items.as_array().unwrap().is_empty());
    h.events.lock().unwrap().clear();
    h.ok(json!({"op": "sync_now", "account": 1}));
    h.wait("sync", |h| {
        h.has_event(&json!({"event": "sync_status", "account": 1, "state": "idle"}))
    });
    h.send(1).unwrap();
    assert_ne!(h.account()["status"], "error");
}

#[test]
fn send_uses_stored_signature_not_app_html() {
    let h = connected(send_as());

    h.ok(
        json!({"op": "send", "account": 1, "to": ["x@y.com"], "subject": "S", "body": "Hello",
                "signature": "alias@example.com"}),
    );

    let (text, html) = sent(&h);
    assert!(
        html.contains("<div class=\"gmail_signature\"><p>Alias team</p></div>"),
        "{html}"
    );
    assert!(html.starts_with("<div>Hello</div>"), "{html}");
    assert_eq!(
        text.replace("\r\n", "\n").trim_end(),
        "Hello\n\n-- \nAlias team"
    );

    // The app cannot give signature HTML: the field is unknown.
    for op in ["send", "draft_save"] {
        let request = json!({"op": op, "account": 1, "to": ["x@y.com"], "body": "Hi",
                             "signature": ME, "signature_html": "<script>alert(1)</script>"});
        let parsed = serde_json::from_value::<Request>(request);
        assert!(parsed.is_err(), "{op} took signature_html");
    }
}

#[test]
fn app_password_signature_text_escaped_in_html() {
    let h = Harness::new(json!({}));
    h.ok(json!({"op": "set_signature_text", "account": 1, "text": "Ann <b>Lee</b>\nCEO"}));

    let reply = h.ok(json!({"op": "signatures", "account": 1}));
    assert_eq!(reply["source"], "local");
    assert_eq!(reply["state"], "ok");
    assert_eq!(reply["items"][0]["send_as"], "local");
    assert_eq!(reply["items"][0]["default"], true);
    assert_eq!(reply["items"][0]["text"], "Ann <b>Lee</b>\nCEO");
    assert!(reply["items"][0]["html"].is_null(), "{reply}");

    h.ok(
        json!({"op": "send", "account": 1, "to": ["x@y.com"], "subject": "S", "body": "Hi",
                "signature": "local"}),
    );

    let (text, html) = sent(&h);
    assert!(html.contains("&lt;b&gt;Lee&lt;/b&gt;"), "{html}");
    assert!(!html.contains("<b>"), "{html}");
    assert!(
        text.replace("\r\n", "\n")
            .ends_with("-- \nAnn <b>Lee</b>\nCEO\n")
            || text
                .replace("\r\n", "\n")
                .ends_with("-- \nAnn <b>Lee</b>\nCEO"),
        "{text}"
    );
}

#[test]
fn daily_refresh_with_contacts_sync() {
    let h = Harness::new(json!({"contacts_sync_secs": 2}));
    h.google.lock().unwrap().send_as = send_as();
    h.connect();
    h.wait("first fetch", |h| h.fake.requests_to(SEND_AS).len() == 1);
    let contacts = h.fake.requests_to("/v1/otherContacts").len();

    // No new fetch before the interval ends, then one with the next contacts sync.
    std::thread::sleep(std::time::Duration::from_millis(1000));
    assert_eq!(h.fake.requests_to(SEND_AS).len(), 1);
    h.wait("second fetch", |h| h.fake.requests_to(SEND_AS).len() == 2);
    h.wait("contacts sync", |h| {
        h.fake.requests_to("/v1/otherContacts").len() > contacts
    });
}

#[test]
fn old_signatures_are_fetched_again_once() {
    let h = Harness::new(json!({"contacts_sync_secs": 2}));
    h.google.lock().unwrap().send_as = send_as();
    h.connect();
    h.wait("first fetch", |h| h.fake.requests_to(SEND_AS).len() == 1);
    let db = rusqlite::Connection::open(h.dir.join("accounts").join("1").join("mail.db")).unwrap();
    // A store from before v6: a fetch within the interval, with images that the old rules dropped. A last fetch time
    // in the future keeps the interval from making the fetch due.
    let later = || {
        let now = std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .unwrap()
            .as_millis() as i64;
        (now + 3_600_000).to_string()
    };
    db.execute("DELETE FROM settings WHERE key = 'signatures_rules'", [])
        .unwrap();
    db.execute(
        "UPDATE settings SET value = ?1 WHERE key = 'signatures_synced_at'",
        [later()],
    )
    .unwrap();
    let rules = |db: &rusqlite::Connection| {
        db.query_row(
            "SELECT value FROM settings WHERE key = 'signatures_rules'",
            [],
            |r| r.get::<_, String>(0),
        )
        .ok()
    };

    h.wait("fetch for the new rules", |h| {
        h.fake.requests_to(SEND_AS).len() == 2
    });
    h.wait("rules", |_| rules(&db).as_deref() == Some("2"));

    // The next checks are within the interval, so no fetch.
    db.execute(
        "UPDATE settings SET value = ?1 WHERE key = 'signatures_synced_at'",
        [later()],
    )
    .unwrap();
    std::thread::sleep(std::time::Duration::from_millis(5000));
    assert_eq!(h.fake.requests_to(SEND_AS).len(), 2);
}

#[test]
fn draft_keeps_signature_apart_from_body() {
    let h = connected(send_as());

    let saved = h.ok(
        json!({"op": "draft_save", "account": 1, "to": ["x@y.com"], "subject": "S",
                            "body": "Draft text", "signature": ME}),
    );
    h.wait("draft row", |h| {
        !h.ok(json!({"op": "list", "view": "drafts", "account": 1}))["items"]
            .as_array()
            .unwrap()
            .is_empty()
    });
    let row = h.ok(json!({"op": "list", "view": "drafts", "account": 1}))["items"][0]["id"].clone();
    let draft = h.ok(json!({"op": "draft_open", "account": 1, "id": row}));

    assert_eq!(draft["draft_id"], saved["draft_id"]);
    assert_eq!(draft["body"], "Draft text");
    assert_eq!(draft["signature"], ME);
}

#[test]
fn failed_fetch_reports_error_once() {
    let h = Harness::new(json!({}));
    h.google.lock().unwrap().send_as_status = Some(500);
    h.connect();
    h.wait("signatures", |h| {
        h.has_event(&json!({"event": "signatures_status", "account": 1, "state": "error"}))
    });

    let reply = h.ok(json!({"op": "signatures", "account": 1}));
    assert_eq!(reply["state"], "error");
    assert!(
        reply["error"].as_str().is_some_and(|e| e.contains("500")),
        "{reply}"
    );

    // A second failure keeps the state, so no new event: Settings does not rebuild.
    let _ = h.call(json!({"op": "signatures_refresh", "account": 1}));
    let events = h
        .events
        .lock()
        .unwrap()
        .iter()
        .filter(|e| e["event"] == "signatures_status")
        .count();
    assert_eq!(events, 1);
}

#[test]
fn signature_render_without_show_images_fetches_nothing() {
    let h = connected(json!([
        {"sendAsEmail": ME, "displayName": "Me", "isDefault": true,
         "signature": "<p>Me</p><img src=\"https://127.0.0.1:1/img/sig.png\">"},
    ]));

    let doc = h.ok(
        json!({"op": "render_open", "width": 400, "scale": 1.0, "show_images": false,
                          "signature": {"account": 1, "send_as": ME}}),
    );

    assert_eq!(doc["has_remote_images"], true, "{doc}");
    assert!(doc["height"].as_f64().unwrap() > 0.0, "{doc}");
    assert!(h.fake.requests_to("/img/sig.png").is_empty());
}

#[test]
fn draft_open_strips_exact_signature() {
    let h = Harness::new(json!({}));
    h.ok(json!({"op": "set_signature_text", "account": 1, "text": "Ann\n\n-- \nTeam"}));

    h.ok(
        json!({"op": "draft_save", "account": 1, "to": ["x@y.com"], "subject": "S",
                "body": "Hello", "signature": "local"}),
    );
    h.wait("draft row", |h| {
        !h.ok(json!({"op": "list", "view": "drafts", "account": 1}))["items"]
            .as_array()
            .unwrap()
            .is_empty()
    });
    let row = h.ok(json!({"op": "list", "view": "drafts", "account": 1}))["items"][0]["id"].clone();
    let draft = h.ok(json!({"op": "draft_open", "account": 1, "id": row}));

    assert_eq!(draft["body"], "Hello");
    assert_eq!(draft["signature"], "local");
}

/// A draft with a quote that was not expanded has the signature between the text and the quote. Reopening it takes
/// the signature out and keeps the quote after the text.
#[test]
fn draft_open_strips_signature_before_quote() {
    let h = Harness::new(json!({}));
    h.ok(json!({"op": "set_signature_text", "account": 1, "text": "Ann"}));

    h.ok(
        json!({"op": "draft_save", "account": 1, "to": ["x@y.com"], "subject": "S",
                "body": "Hello", "quote": "Bob wrote:\n> Hi", "quote_shown": false, "signature": "local"}),
    );
    h.wait("draft row", |h| {
        !h.ok(json!({"op": "list", "view": "drafts", "account": 1}))["items"]
            .as_array()
            .unwrap()
            .is_empty()
    });
    let row = h.ok(json!({"op": "list", "view": "drafts", "account": 1}))["items"][0]["id"].clone();
    let draft = h.ok(json!({"op": "draft_open", "account": 1, "id": row}));

    assert_eq!(draft["body"], "Hello\n\nBob wrote:\n> Hi");
}

/// When the signature changed after the save, reopening a reply draft cuts the old signature only up to the quote, so
/// the quote stays.
#[test]
fn draft_open_with_changed_signature_keeps_quote() {
    let h = Harness::new(json!({}));
    h.ok(json!({"op": "set_signature_text", "account": 1, "text": "Ann\n\nTeam"}));

    h.ok(
        json!({"op": "draft_save", "account": 1, "to": ["x@y.com"], "subject": "S",
                "body": "Hello", "quote": "On Mon, Bob wrote:\n> Hi", "quote_shown": false, "signature": "local"}),
    );
    h.wait("draft row", |h| {
        !h.ok(json!({"op": "list", "view": "drafts", "account": 1}))["items"]
            .as_array()
            .unwrap()
            .is_empty()
    });
    h.ok(json!({"op": "set_signature_text", "account": 1, "text": "New"}));
    let row = h.ok(json!({"op": "list", "view": "drafts", "account": 1}))["items"][0]["id"].clone();
    let draft = h.ok(json!({"op": "draft_open", "account": 1, "id": row}));

    assert_eq!(draft["body"], "Hello\n\nOn Mon, Bob wrote:\n> Hi");
}

/// Saves a forward of the stored message `subject` with the signature "Ann\n\nTeam", changes the signature to "New",
/// and reopens the draft. Gives the quote that `compose` gave and the `draft_open` reply.
fn reopened_forward(h: &Harness, subject: &str) -> (Value, Value) {
    h.ok(json!({"op": "set_signature_text", "account": 1, "text": "Ann\n\nTeam"}));
    let items = h.ok(json!({"op": "list", "view": "smart", "account": 1}))["items"].clone();
    let source = items
        .as_array()
        .unwrap()
        .iter()
        .find(|i| i["subject"] == subject)
        .unwrap_or_else(|| panic!("no {subject} in {items}"))["id"]
        .clone();
    let quote =
        h.ok(json!({"op": "compose", "account": 1, "kind": "forward", "id": source}))["quote"]
            .clone();
    h.ok(json!({"op": "draft_save", "account": 1, "kind": "forward", "to": ["x@y.com"], "subject": "Fwd",
                "body": "Hello", "quote": quote, "quote_shown": false, "forward_id": source, "signature": "local"}));
    h.wait("draft row", |h| {
        !h.ok(json!({"op": "list", "view": "drafts", "account": 1}))["items"]
            .as_array()
            .unwrap()
            .is_empty()
    });
    h.ok(json!({"op": "set_signature_text", "account": 1, "text": "New"}));
    let row = h.ok(json!({"op": "list", "view": "drafts", "account": 1}))["items"][0]["id"].clone();
    (
        quote,
        h.ok(json!({"op": "draft_open", "account": 1, "id": row})),
    )
}

/// A forward draft keeps the signature before the forwarded message. When the signature changed after the save,
/// reopening still gives the forwarded message apart and the text without the old signature.
#[test]
fn draft_open_forward_with_changed_signature_keeps_quote() {
    let h = Harness::new(json!({}));

    let (quote, draft) = reopened_forward(&h, "Logo");

    assert_eq!(draft["quote"], quote, "{draft}");
    assert_eq!(draft["body"], "Hello", "{draft}");
}

/// The same, when the forwarded mail has a signature line of its own.
#[test]
fn draft_open_forward_of_signed_mail_keeps_quote() {
    let signed = "From: Bob <bob@brand.com>\r\nTo: me@example.com\r\nSubject: Signed\r\n\
                  Date: Mon, 01 Jan 2024 10:00:05 +0000\r\nMessage-ID: <signed@example.com>\r\n\
                  Content-Type: text/plain\r\n\r\nSee you\r\n\r\n-- \r\nBob\r\n";
    let h = Harness::online(json!({}), vec![FakeMessage::new(1, signed)]);

    let (quote, draft) = reopened_forward(&h, "Signed");

    assert!(quote.as_str().unwrap().contains("\n\n-- \nBob"), "{quote}");
    assert_eq!(draft["quote"], quote, "{draft}");
    assert_eq!(draft["body"], "Hello", "{draft}");
}
