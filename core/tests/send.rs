//! SMTP send against the fake Gmail server.

mod support;

use mail_core::compose::{self, Outgoing};
use mail_core::model::Error;
use mail_core::smtp;
use support::fake_smtp::{FakeSmtp, PASSWORD};

const ME: &str = "me@example.com";

fn outgoing() -> Outgoing {
    Outgoing {
        to: vec!["ann@example.com".into(), "bob@example.com".into()],
        cc: vec!["carol@example.com".into()],
        bcc: vec!["hidden@example.com".into()],
        subject: "Lunch plans".into(),
        body: "See you at noon.".into(),
        ..Outgoing::default()
    }
}

#[test]
fn send_delivers_to_fake_smtp() {
    let fake = FakeSmtp::start();
    let msg = compose::build(ME, &outgoing(), None).unwrap();
    smtp::send(&fake.config(), ME, PASSWORD, msg).unwrap();

    let text = fake.transcript();
    assert!(text.contains("Subject: Lunch plans"));
    for rcpt in [
        "ann@example.com",
        "bob@example.com",
        "carol@example.com",
        "hidden@example.com",
    ] {
        assert!(
            text.contains(&format!("RCPT TO:<{rcpt}>")),
            "missing {rcpt}"
        );
    }
    assert!(text.contains("MAIL FROM:<me@example.com>"));
    // Bcc must not appear in the headers.
    assert!(!text.contains("Bcc:"));
}

#[test]
fn bad_smtp_auth_is_auth_error() {
    let fake = FakeSmtp::start();
    let msg = compose::build(ME, &outgoing(), None).unwrap();
    let result = smtp::send(&fake.config(), ME, "wrongwrongwrong1", msg);
    assert!(matches!(result, Err(Error::Auth(_))), "{result:?}");
}

#[test]
fn closed_port_is_network_error() {
    let fake = FakeSmtp::start();
    let mut cfg = fake.config();
    // Port 1 on localhost has no listener.
    cfg.port = 1;
    let msg = compose::build(ME, &outgoing(), None).unwrap();
    let result = smtp::send(&cfg, ME, PASSWORD, msg);
    assert!(matches!(result, Err(Error::Network(_))), "{result:?}");
}

#[test]
fn invalid_address_is_invalid_error() {
    let mut out = outgoing();
    out.to = vec!["ann@example.com".into(), "nobody-at-example".into()];
    match compose::build(ME, &out, None) {
        Err(Error::Invalid(m)) => assert!(m.contains("nobody-at-example")),
        other => panic!("unexpected: {other:?}"),
    }
}

#[test]
fn bcc_only_message_sends_without_bcc_header() {
    let fake = FakeSmtp::start();
    let out = Outgoing {
        bcc: vec!["hidden@example.com".into()],
        subject: "Quiet".into(),
        body: "Hi".into(),
        ..Outgoing::default()
    };
    let msg = compose::build(ME, &out, None).unwrap();
    smtp::send(&fake.config(), ME, PASSWORD, msg).unwrap();

    let text = fake.transcript();
    assert!(text.contains("RCPT TO:<hidden@example.com>"));
    assert!(!text.contains("Bcc:"));
}

/// A forward draft keeps the kept file of the forwarded message, names its index in
/// `X-Leaf-Forward-Attachments`, and `draft_open` gives the file back.
#[test]
fn forward_draft_round_trip() {
    use serde_json::json;
    use support::fake_imap::FakeMessage;
    use support::google::{Harness, mail};

    // `draft_open` finds the forwarded message by its Message-ID.
    let mut pdf = b"Message-ID: <pdf@example.com>\r\n".to_vec();
    pdf.extend_from_slice(include_bytes!("fixtures/attachment_pdf.eml"));
    let mut messages = mail();
    messages.push(FakeMessage::new(3, pdf));
    let h = Harness::online(json!({}), messages);
    let source = mail_core::mime::parse(include_bytes!("fixtures/attachment_pdf.eml"));
    let items = h.ok(json!({"op": "list", "view": "smart", "account": 1}))["items"].clone();
    let id = items
        .as_array()
        .unwrap()
        .iter()
        .find(|row| row["subject"] == source.subject.as_str())
        .expect("the source is listed")["id"]
        .clone();

    h.ok(
        json!({"op": "draft_save", "account": 1, "to": ["x@y.com"], "subject": "Fwd: file",
                "body": "See", "forward_id": id, "forward_attachments": [0]}),
    );
    let draft = {
        let mailbox = h.imap.as_ref().unwrap().mailbox();
        let appended = mailbox
            .messages
            .iter()
            .rev()
            .find(|m| m.labels.iter().any(|l| l == "\\Draft"));
        String::from_utf8_lossy(&appended.expect("a draft was appended").raw).into_owned()
    };
    assert!(draft.contains("X-Leaf-Forward-Attachments: 0"), "{draft}");
    assert_eq!(
        mail_core::mime::parse(draft.as_bytes()).attachments[0].name,
        source.attachments[0].name
    );

    h.wait("draft row", |h| {
        !h.ok(json!({"op": "list", "view": "drafts", "account": 1}))["items"]
            .as_array()
            .unwrap()
            .is_empty()
    });
    let row = h.ok(json!({"op": "list", "view": "drafts", "account": 1}))["items"][0]["id"].clone();
    let opened = h.ok(json!({"op": "draft_open", "account": 1, "id": row}));
    assert_eq!(
        opened["attachments"][0]["name"],
        source.attachments[0].name.as_str(),
        "{opened}"
    );
}
