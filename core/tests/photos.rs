//! Google contacts, sender photos and logos, against a fake Google, DNS, Gravatar and icon service.

mod support;

use serde_json::{Value, json};
use std::path::PathBuf;
use std::time::Duration;
use support::fake_imap::{FakeImap, FakeMailbox, FakeMessage};
use support::google::*;

#[test]
fn pkce_exchange_stores_refresh_token() {
    let h = Harness::new(json!({"contacts_sync_secs": 1}));
    assert_eq!(h.account()["contacts"], "off");
    // Every access token expires at once, so each sync needs the stored refresh token.
    h.google.lock().unwrap().expires_in = 0;
    h.connect();

    let exchange = &h.fake.requests_to("/token")[0];
    let form = exchange.form();
    assert_eq!(form["grant_type"], "authorization_code");
    assert_eq!(form["client_id"], "ID.apps");
    assert_eq!(form["client_secret"], "SECRET");
    assert!(form["redirect_uri"].starts_with("http://127.0.0.1:"));
    assert_eq!(h.account()["contacts"], "connected");
    assert!(h.credential("Mail.Google", ME));

    // The next sync gets a new access token with the stored refresh token.
    let before = h.refreshes();
    h.wait("refresh", |h| h.refreshes() > before);

    // Sign-out removes the account and revokes the token.
    h.ok(json!({"op": "sign_out", "account": 1}));
    h.wait("revoke", |h| {
        h.fake
            .requests_to("/revoke")
            .iter()
            .any(|r| r.form().get("token").map(String::as_str) == Some("R1"))
    });
    assert!(h.accounts().is_empty());
    assert!(!h.credential("Mail.Google", ME));
}

#[test]
fn wrong_google_account_is_refused() {
    let h = Harness::new(json!({"contacts_sync_secs": 1}));
    h.google.lock().unwrap().email = "someone@else.com".into();
    h.configure();
    assert!(h.sign_in_google().contains(FAIL_PAGE));
    h.wait("error", |h| {
        h.has_event(&json!({"event": "google_sign_in", "account": 1, "state": "error"}))
    });
    let event = h.event(|e| e["event"] == "google_sign_in");
    assert!(
        event["error"]["message"].as_str().unwrap().contains(ME),
        "{event}"
    );

    // Nothing was stored: no refresh, no contacts, no profile photo, and the app password stays.
    std::thread::sleep(Duration::from_millis(1500));
    assert_eq!(h.account()["contacts"], "off");
    assert_eq!(h.account()["auth"], "password");
    assert!(h.credential("Mail", ME));
    assert!(!h.credential("Mail.Google", ME));
    assert_eq!(h.account()["photo"], Value::Null);
    assert_eq!(h.fake.requests_to("/token").len(), 1);
    assert!(h.fake.requests_to("/v1/people/me/connections").is_empty());
    assert!(h.search("ann").is_empty());

    // The right address that Google did not verify is refused too.
    {
        let mut g = h.google.lock().unwrap();
        g.email = ME.into();
        g.verified = false;
    }
    h.events.lock().unwrap().clear();
    assert!(h.sign_in_google().contains(FAIL_PAGE));
    h.wait("error", |h| {
        h.has_event(&json!({"event": "google_sign_in", "account": 1, "state": "error"}))
    });
    assert_eq!(h.account()["contacts"], "off");
    assert_eq!(h.account()["auth"], "password");
}

#[test]
fn expired_token_refreshes() {
    let h = Harness::new(json!({}));
    // The People API refuses the first access token, as for one that expired early.
    h.google.lock().unwrap().refuse_first_token = true;
    h.connect();

    let refresh = h
        .fake
        .requests_to("/token")
        .into_iter()
        .find(|r| r.form()["grant_type"] == "refresh_token")
        .expect("a refresh");
    let form = refresh.form();
    assert_eq!(form["refresh_token"], "R1");
    assert_eq!(form["client_id"], "ID.apps");
    assert_eq!(form["client_secret"], "SECRET");
    let people = h.fake.requests_to("/v1/people/me/connections");
    assert_eq!(people.last().unwrap().bearer(), Some("A2"));
    assert_eq!(h.account()["contacts"], "connected");
    assert_eq!(h.search("ann"), ["ann@brand.com"]);
}

#[test]
fn revoked_token_sets_reconnect_and_stops_only_that_account() {
    let h = Harness::online(
        json!({"contacts_sync_secs": 1}),
        vec![FakeMessage::new(
            1,
            raw(1, "Ann Lee <ann@brand.com>", "Hello"),
        )],
    );
    h.configure();
    h.google.lock().unwrap().expires_in = 0;
    let other = h.add_google("other@example.com");
    assert_eq!(other, 2);
    h.wait("contacts", |h| {
        h.has_event(&json!({"event": "contacts_status", "account": 2, "state": "connected"}))
    });
    h.google.lock().unwrap().revoked = true;
    h.wait("reconnect", |h| {
        h.has_event(&json!({"event": "contacts_status", "account": 2, "state": "reconnect"}))
    });
    let accounts = h.accounts();
    assert_eq!(accounts[1]["state"], "reconnect");
    assert_eq!(accounts[1]["auth"], "oauth");
    assert_eq!(accounts[1]["contacts"], "reconnect");
    assert_eq!(accounts[0]["state"], "ok");
    // The refused token is gone.
    assert!(!h.credential("Mail.Google", "other@example.com"));

    // The mail of that account stops, with a clear error and no retry loop.
    let (refreshes, logins) = (h.refreshes(), h.imap.as_ref().unwrap().mailbox().logins);
    h.events.lock().unwrap().clear();
    h.ok(json!({"op": "sync_now", "account": 2}));
    h.wait("error", |h| {
        h.has_event(&json!({"event": "sync_status", "account": 2, "state": "error"}))
    });
    let error = h.event(|e| e["event"] == "sync_status" && e["account"] == 2);
    assert_eq!(error["error"]["kind"], "auth", "{error}");
    assert_eq!(error["error"]["message"], "Sign in with Google again.");
    let sent = h.send(2).unwrap_err();
    assert!(sent.contains("Sign in with Google again."), "{sent}");
    std::thread::sleep(Duration::from_millis(1500));
    assert_eq!(h.refreshes(), refreshes);
    assert_eq!(h.imap.as_ref().unwrap().mailbox().logins, logins);
    assert!(h.smtp.as_ref().unwrap().xoauth2().is_empty());

    // The other account is not affected.
    h.imap.as_ref().unwrap().mailbox().add(raw_with(
        2,
        "Bob <bob@brand.com>",
        "Second",
        DMARC_PASS,
    ));
    h.ok(json!({"op": "sync_now", "account": 1}));
    h.wait("sync", |h| {
        h.has_event(&json!({"event": "sync_status", "account": 1, "state": "idle"}))
    });
    let items = h.ok(json!({"op": "list", "view": "smart", "account": 1}))["items"].clone();
    assert_eq!(items.as_array().unwrap().len(), 2);
    h.send(1).unwrap();
    assert_ne!(h.account()["status"], "error");
    assert_eq!(h.photo("bob@brand.com")["type"], "svg");

    // A new sign-in, also the plain one, clears the state and starts the sync again.
    h.google.lock().unwrap().revoked = false;
    h.events.lock().unwrap().clear();
    assert_eq!(h.add_google("other@example.com"), 2);
    assert_eq!(h.accounts()[1]["state"], "ok");
    h.wait("sync again", |h| {
        h.has_event(&json!({"event": "sync_status", "account": 2, "state": "idle"}))
    });
    h.send(2).unwrap();
}

#[test]
fn contacts_sync_daily_and_cached() {
    let mut h = Harness::new(json!({"contacts_sync_secs": 2}));
    h.connect();
    // Two pages of connections and one of other contacts.
    let first = h.fake.requests_to("/v1/people/me/connections");
    assert_eq!(first.len(), 2);
    assert_eq!(first[0].query["requestSyncToken"], "true");
    assert_eq!(first[1].query["pageToken"], "p2");
    assert!(first[0].query["personFields"].contains("emailAddresses"));
    assert_eq!(h.fake.requests_to("/v1/otherContacts").len(), 1);
    assert_eq!(h.search("dave"), ["dave@old.com"]);

    // No new sync before the interval ends.
    std::thread::sleep(Duration::from_millis(1000));
    assert_eq!(h.fake.requests_to("/v1/people/me/connections").len(), 2);

    // The next sync sends the sync token and applies the deletion.
    h.wait("second sync", |h| {
        h.fake
            .requests_to("/v1/people/me/connections")
            .iter()
            .any(|r| r.query.get("syncToken").map(String::as_str) == Some("S1"))
    });
    h.wait("deletion", |h| h.search("dave").is_empty());
    h.wait("other contacts sync", |h| {
        h.fake
            .requests_to("/v1/otherContacts")
            .iter()
            .any(|r| r.query.get("syncToken").map(String::as_str) == Some("O1"))
    });

    // The contacts stay in the store without the network.
    h.extra = json!({"contacts_sync_secs": 86400, "google": null, "offline": true});
    h.restart();
    h.fake.clear();
    assert_eq!(h.search("ann"), ["ann@brand.com"]);
    assert!(h.fake.requests().is_empty());
}

#[test]
fn photo_order_contact_then_bimi_then_gravatar_then_icon_then_none() {
    let h = Harness::new(json!({}));
    h.connect();

    let contact = h.photo("Ann@Brand.com");
    assert_eq!(contact["type"], "bitmap");
    assert_eq!(file(&contact), b"PNG-ann.png");

    let bimi = h.photo("bob@brand.com");
    assert_eq!(bimi["type"], "svg");
    assert!(bimi["path"].as_str().unwrap().ends_with(".svg"));
    assert_eq!(file(&bimi), SVG);

    let gravatar = h.photo("grav@shop.com");
    assert_eq!(gravatar["type"], "bitmap");
    assert_eq!(file(&gravatar), b"GRAVATAR");

    let icon = h.photo("zed@shop.com");
    assert_eq!(file(&icon), b"ICON");

    // A default Google photo does not count, and corp.com has no logo.
    assert_eq!(h.photo("bstone@corp.com"), json!({}));

    // A personal address gets no BIMI and no site icon.
    assert_eq!(h.photo("joe@gmail.com"), json!({}));
    assert_eq!(h.requests_for("gmail.com"), 0);
    assert_eq!(h.requests_for(&hash("joe@gmail.com")), 1);

    // BIMI needs Gmail's DMARC pass on the newest mail of the sender. A forged result or no mail gives the icon.
    let logos = h.fake.requests_to("/logo.svg").len();
    assert_eq!(file(&h.photo("eve@brand.com")), b"ICON");
    assert_eq!(file(&h.photo("nomail@brand.com")), b"ICON");
    assert_eq!(h.fake.requests_to("/logo.svg").len(), logos);
    assert_eq!(h.requests_for("default._bimi.brand.com"), 1);

    // A redirect to plain HTTP is not followed. A large file is refused.
    assert_eq!(file(&h.photo("redir@shop.com")), b"ICON");
    assert_eq!(h.requests_for("redirected"), 0);
    assert_eq!(h.photo("x@big.com"), json!({}));

    // A bad or non-ASCII domain gets no lookup.
    for bad in [
        "x@bad_domain!.com",
        "x@b\u{fc}cher.de",
        "x@.com",
        "x@a..com",
    ] {
        assert_eq!(
            h.ok(json!({"op": "photo", "account": 1, "email": bad})),
            json!({}),
            "{bad}"
        );
    }

    // A miss is cached.
    h.fake.clear();
    assert_eq!(
        h.ok(json!({"op": "photo", "account": 1, "email": "joe@gmail.com"})),
        json!({})
    );
    assert!(h.fake.requests().is_empty());
}

#[test]
fn no_bimi_lookup_for_sender_with_blocked_images() {
    // Sam passed DMARC, but the newest mail of Sam is in Spam. Its images do not load, so the logo lookup does not run.
    let mut mailbox = FakeMailbox::new(mail());
    mailbox.add_spam(raw_with(3, "Sam <sam@brand.com>", "Spam", DMARC_PASS));
    let h = Harness::start(json!({}), Some(FakeImap::start(mailbox)));
    h.connect();
    h.wait("spam", |h| {
        !h.ok(json!({"op": "list", "view": "spam", "account": 1}))["items"]
            .as_array()
            .unwrap()
            .is_empty()
    });

    assert_eq!(file(&h.photo("sam@brand.com")), b"ICON");
    assert_eq!(h.requests_for("default._bimi.brand.com"), 0);
    assert!(h.fake.requests_to("/logo.svg").is_empty());

    // Bob of the Inbox still gets the logo.
    assert_eq!(h.photo("bob@brand.com")["type"], "svg");
}

#[test]
fn photo_cache_survives_restart() {
    let mut h = Harness::new(json!({}));
    let bimi = h.photo("bob@brand.com");
    assert_eq!(h.photo("joe@gmail.com"), json!({}));

    h.restart();
    h.fake.clear();
    let request = json!({"op": "photo", "account": 1, "email": "bob@brand.com"});
    assert_eq!(h.ok(request), bimi);
    assert_eq!(
        h.ok(json!({"op": "photo", "account": 1, "email": "joe@gmail.com"})),
        json!({})
    );
    std::thread::sleep(Duration::from_millis(300));
    assert!(h.fake.requests().is_empty());

    // The cache is keyed by the account address, not its number.
    h.ok(json!({"op": "sign_out", "account": 1}));
    let reply = h.ok(json!({"op": "sign_in", "email": ME, "app_password": "abcdabcdabcdabcd"}));
    assert_eq!(reply["account"], 2);
    let request = json!({"op": "photo", "account": 2, "email": "bob@brand.com"});
    assert_eq!(h.ok(request)["type"], "svg");
    assert!(h.fake.requests().is_empty());
}

#[test]
fn photo_transport_error_keeps_old_photo() {
    let mut h = Harness::new(json!({}));
    let old = h.photo("bob@brand.com");
    let path = PathBuf::from(old["path"].as_str().unwrap());
    // The photo is older than its keep time, and the services fail.
    let week = Duration::from_secs(8 * 24 * 60 * 60);
    let file_handle = std::fs::File::options().write(true).open(&path).unwrap();
    file_handle
        .set_modified(std::time::SystemTime::now() - week)
        .unwrap();
    drop(file_handle);
    h.google.lock().unwrap().down = true;

    let reply = h.ok(json!({"op": "photo", "account": 1, "email": "bob@brand.com"}));
    assert_eq!(reply["path"], old["path"]);
    assert_eq!(reply["pending"], true);
    h.wait("lookup", |h| {
        h.has_event(
            &json!({"event": "photo", "account": 1, "email": "bob@brand.com", "path": old["path"]}),
        )
    });
    assert_eq!(file(&old), SVG);
    let reply = h.ok(json!({"op": "photo", "account": 1, "email": "bob@brand.com"}));
    assert_eq!(reply["path"], old["path"]);

    // A failed lookup of a new address caches nothing: after a restart it runs again.
    let reply = h.ok(json!({"op": "photo", "account": 1, "email": "zed@shop.com"}));
    assert_eq!(reply, json!({"pending": true}));
    h.wait("failed lookup", |h| {
        h.has_event(&json!({"event": "photo", "account": 1, "email": "zed@shop.com"}))
    });
    h.google.lock().unwrap().down = false;
    h.restart();
    assert_eq!(file(&h.photo("zed@shop.com")), b"ICON");
}

#[test]
fn client_change_sets_reconnect_on_all_oauth_accounts() {
    let h = Harness::new(json!({"contacts_sync_secs": 1}));
    h.configure();
    assert_eq!(h.add_google("a@example.com"), 2);
    assert_eq!(h.add_google("b@example.com"), 3);
    h.events.lock().unwrap().clear();
    let reply =
        h.ok(json!({"op": "oauth_config", "client_id": "NEW.apps", "client_secret": "SECRET"}));
    assert_eq!(reply, json!({"configured": true, "client_id": "NEW.apps"}));
    for account in [2, 3] {
        assert!(h.has_event(
            &json!({"event": "contacts_status", "account": account, "state": "reconnect"})
        ));
    }
    let accounts = h.accounts();
    assert_eq!(accounts[0]["state"], "ok");
    assert_eq!(accounts[0]["auth"], "password");
    assert_eq!(accounts[1]["state"], "reconnect");
    assert_eq!(accounts[2]["state"], "reconnect");
    // The mail of the OAuth accounts stops. The password account syncs.
    h.ok(json!({"op": "sync_now"}));
    h.wait("sync", |h| {
        h.has_event(&json!({"event": "sync_status", "account": 1, "state": "idle"}))
            && h.has_event(&json!({"event": "sync_status", "account": 3, "state": "error"}))
    });

    // A refused client at refresh also asks to reconnect.
    h.configure();
    h.google.lock().unwrap().expires_in = 0;
    h.events.lock().unwrap().clear();
    assert_eq!(h.add_google("a@example.com"), 2);
    assert_eq!(h.accounts()[1]["state"], "ok");
    {
        let mut g = h.google.lock().unwrap();
        g.revoked = true;
        g.refresh_error = "unauthorized_client";
    }
    h.wait("reconnect", |h| {
        h.has_event(&json!({"event": "contacts_status", "account": 2, "state": "reconnect"}))
    });
    assert_eq!(h.accounts()[1]["state"], "reconnect");
}

#[test]
fn own_profile_photo_on_account() {
    let h = Harness::new(json!({}));
    assert_eq!(h.account()["photo"], Value::Null);
    // Without the profile, the own address gets nothing, and nothing goes to a photo service.
    assert_eq!(h.photo(ME), json!({}));
    assert_eq!(h.requests_for(&hash(ME)), 0);
    assert_eq!(h.requests_for("example.com"), 0);

    h.connect();
    let path = h.account()["photo"].as_str().unwrap().to_owned();
    assert_eq!(std::fs::read(&path).unwrap(), b"PNG-me.png");
    assert_eq!(h.photo("Me@Example.com")["path"], path);
    assert_eq!(h.requests_for(&hash(ME)), 0);
    assert_eq!(h.requests_for("example.com"), 0);
}

#[test]
fn contacts_search_matches_name_and_email() {
    let h = Harness::online(
        json!({}),
        vec![
            FakeMessage::new(1, raw(1, "Dana Mills <dana@mail.com>", "Hi")),
            FakeMessage::new(2, raw(2, "Ann Lee <ann@brand.com>", "Hello")),
        ],
    );
    h.connect();

    // Name prefix, name word, email part.
    assert_eq!(h.search("ann"), ["ann@brand.com"]);
    assert_eq!(h.search("Stone"), ["bstone@corp.com"]);
    assert_eq!(h.search("corp"), ["bstone@corp.com"]);
    assert_eq!(h.search("x.org"), ["carol@x.org"]);
    // A correspondent from the mail, without a contact.
    assert_eq!(h.search("mills"), ["dana@mail.com"]);
    // A recent correspondent ranks before a contact without mail.
    assert_eq!(h.search("da"), ["dana@mail.com", "dave@old.com"]);
    // The own address is no suggestion.
    assert!(h.search("me@").is_empty());
    assert!(h.search("").is_empty());

    let one = h.ok(json!({"op": "contacts_search", "account": 1, "query": "ann"}));
    assert_eq!(one, json!([{"name": "Ann Lee", "email": "ann@brand.com"}]));
    let many: Vec<Value> =
        serde_json::from_value(h.ok(json!({"op": "contacts_search", "query": "."}))).unwrap();
    assert!(many.len() <= 10);
}

#[test]
fn no_config_means_logos_only() {
    let h = Harness::new(json!({}));
    assert_eq!(
        h.ok(json!({"op": "oauth_config_get"})),
        json!({"configured": false, "client_id": ""})
    );
    for request in [
        json!({"op": "google_sign_in", "account": 1}),
        json!({"op": "google_sign_in"}),
    ] {
        let error = h.call(request).unwrap_err();
        assert!(error.contains("client"), "{error}");
    }
    assert_eq!(h.account()["contacts"], "off");

    assert_eq!(h.photo("bob@brand.com")["type"], "svg");
    assert_eq!(file(&h.photo("zed@shop.com")), b"ICON");
    assert!(h.fake.requests_to("/token").is_empty());
    assert!(h.fake.requests_to("/userinfo").is_empty());

    // Empty values clear the config.
    h.configure();
    assert_eq!(
        h.ok(json!({"op": "oauth_config_get"})),
        json!({"configured": true, "client_id": "ID.apps"})
    );
    let reply = h.ok(json!({"op": "oauth_config", "client_id": "", "client_secret": ""}));
    assert_eq!(reply, json!({"configured": false, "client_id": ""}));
}

/// Decodes the XOAUTH2 string of `email` and `token`.
fn xoauth2(email: &str, token: &str) -> String {
    format!("user={email}\x01auth=Bearer {token}\x01\x01")
}

#[test]
fn sign_in_with_google_creates_account() {
    let h = Harness::bare(json!({}), Some(FakeImap::start(FakeMailbox::new(mail()))));
    h.configure();
    assert_eq!(h.add_google(ME), 1);
    let event = h.event(|e| e["event"] == "google_sign_in");
    assert_eq!(
        event,
        json!({"event": "google_sign_in", "state": "connected", "account": 1, "email": ME})
    );
    h.wait("contacts", |h| {
        h.has_event(&json!({"event": "contacts_status", "account": 1, "state": "connected"}))
    });
    let account = h.account();
    assert_eq!(account["email"], ME);
    assert_eq!(account["auth"], "oauth");
    assert_eq!(account["state"], "ok");
    assert_eq!(account["contacts"], "connected");
    assert!(h.credential("Mail.Google", ME));
    assert!(!h.credential("Mail", ME));

    // IMAP logs in with XOAUTH2 (SASL-IR), never with a password, and the sync runs.
    h.wait("sync", |h| {
        h.has_event(&json!({"event": "sync_status", "account": 1, "state": "idle"}))
    });
    let imap = h.imap.as_ref().unwrap().mailbox().clone();
    assert!(
        imap.xoauth2.iter().all(|x| *x == xoauth2(ME, "A1")),
        "{:?}",
        imap.xoauth2
    );
    assert!(!imap.xoauth2.is_empty());
    assert!(
        imap.commands
            .iter()
            .any(|c| c.starts_with("AUTHENTICATE XOAUTH2 "))
    );
    assert!(!imap.commands.iter().any(|c| c.starts_with("LOGIN")));
    assert_eq!(
        h.ok(json!({"op": "list", "view": "smart"}))["items"]
            .as_array()
            .unwrap()
            .len(),
        2
    );

    // SMTP sends with XOAUTH2.
    h.send(1).unwrap();
    let smtp = h.smtp.as_ref().unwrap();
    assert_eq!(smtp.xoauth2(), [xoauth2(ME, "A1")]);
    assert!(smtp.transcript().contains("Subject: S"));
    assert!(!smtp.transcript().contains("AUTH PLAIN"));

    // A password sign-in does not take over a Google account.
    let error = h
        .call(json!({"op": "sign_in", "email": ME, "app_password": "abcdabcdabcdabcd"}))
        .unwrap_err();
    assert!(error.contains("Google"), "{error}");
}

#[test]
fn xoauth2_refreshes_expired_token_and_retries_once() {
    let h = Harness::bare(json!({}), Some(FakeImap::start(FakeMailbox::new(mail()))));
    h.configure();
    assert_eq!(h.add_google(ME), 1);
    h.wait("sync", |h| {
        h.has_event(&json!({"event": "sync_status", "account": 1, "state": "idle"}))
    });
    assert_eq!(h.refreshes(), 0);

    // IMAP refuses the kept token, as for one that expired early. The session ends, so the next sync logs in again.
    {
        let mut imap = h.imap.as_ref().unwrap().mailbox();
        imap.bad_tokens = vec!["A1".into()];
        imap.xoauth2.clear();
        imap.commands.clear();
        imap.inject = Some((String::new(), b"* BYE gone\r\n".to_vec()));
    }
    h.events.lock().unwrap().clear();
    h.ok(json!({"op": "sync_now", "account": 1}));
    h.wait("sync", |h| {
        h.has_event(&json!({"event": "sync_status", "account": 1, "state": "idle"}))
    });
    let imap = h.imap.as_ref().unwrap().mailbox().clone();
    assert_eq!(imap.xoauth2, [xoauth2(ME, "A1"), xoauth2(ME, "A2")]);
    // The refused try gets the error challenge, and the client answers with an empty line.
    assert!(
        imap.commands.iter().any(String::is_empty),
        "{:?}",
        imap.commands
    );
    assert_eq!(h.refreshes(), 1);

    // SMTP: one refresh and one retry, then the error.
    *h.smtp.as_ref().unwrap().bad_tokens.lock().unwrap() = vec!["A2".into(), "A3".into()];
    let error = h.send(1).unwrap_err();
    assert!(error.contains("535"), "{error}");
    let smtp = h.smtp.as_ref().unwrap();
    assert_eq!(smtp.xoauth2(), [xoauth2(ME, "A2"), xoauth2(ME, "A3")]);
    assert!(smtp.transcript().contains("\r\n\r\n"));
    assert_eq!(h.refreshes(), 2);
    assert_eq!(h.account()["state"], "ok");

    // The refused send stays in the queue and goes before the next one. A token that ends within 60 s is renewed
    // before use: A4 lives 0 s, so the second message gets A5 first.
    h.google.lock().unwrap().expires_in = 0;
    *smtp.bad_tokens.lock().unwrap() = vec!["A3".into()];
    h.send(1).unwrap();
    h.wait("both sent", |h| h.smtp.as_ref().unwrap().delivered() == 2);
    assert_eq!(h.refreshes(), 4);
    let sent = smtp.xoauth2();
    assert_eq!(
        sent[2..],
        [xoauth2(ME, "A3"), xoauth2(ME, "A4"), xoauth2(ME, "A5")]
    );
}

#[test]
fn token_endpoint_outage_is_transient() {
    let h = Harness::bare(
        json!({"sync_interval_secs": 1}),
        Some(FakeImap::start(FakeMailbox::new(mail()))),
    );
    h.configure();
    assert_eq!(h.add_google(ME), 1);
    h.wait("sync", |h| {
        h.has_event(&json!({"event": "sync_status", "account": 1, "state": "idle"}))
    });

    // The session ends and IMAP refuses the kept token, so the next sync needs a refresh. Google fails it twice.
    {
        let mut imap = h.imap.as_ref().unwrap().mailbox();
        imap.bad_tokens = vec!["A1".into()];
        imap.inject = Some((String::new(), b"* BYE gone\r\n".to_vec()));
    }
    h.google.lock().unwrap().refresh_outage = vec![503, 429];
    h.events.lock().unwrap().clear();
    h.wait("error", |h| {
        h.has_event(&json!({"event": "sync_status", "account": 1, "state": "error"}))
    });
    let error = h.event(|e| e["event"] == "sync_status" && e["state"] == "error");
    assert_eq!(error["error"]["kind"], "network", "{error}");
    assert_eq!(h.account()["state"], "ok");
    assert!(h.credential("Mail.Google", ME));

    // The timer tries again and the sync works when Google answers again. No sign-in is necessary.
    h.events.lock().unwrap().clear();
    h.wait("sync again", |h| {
        h.has_event(&json!({"event": "sync_status", "account": 1, "state": "idle"}))
    });
    assert!(h.google.lock().unwrap().refresh_outage.is_empty());
    assert_eq!(h.account()["state"], "ok");
    assert_eq!(h.account()["contacts"], "connected");
    h.send(1).unwrap();
}

#[test]
fn upgrade_password_account_deletes_app_password() {
    let h = Harness::new(json!({}));
    let before = h.ok(json!({"op": "list", "view": "smart"}))["items"].clone();
    assert_eq!(h.account()["auth"], "password");
    assert!(h.credential("Mail", ME));
    h.configure();
    h.imap.as_ref().unwrap().mailbox().commands.clear();

    assert!(h.sign_in_google().contains(PAGE));
    h.wait("upgraded", |h| {
        h.has_event(&json!({"event": "google_sign_in", "state": "connected", "account": 1}))
    });
    let account = h.account();
    assert_eq!(account["auth"], "oauth");
    assert_eq!(account["state"], "ok");
    assert!(!h.credential("Mail", ME));
    assert!(h.credential("Mail.Google", ME));
    // The local mail stays.
    assert_eq!(
        h.ok(json!({"op": "list", "view": "smart"}))["items"],
        before
    );
    // The sign-in checked the mail login with XOAUTH2.
    let imap = h.imap.as_ref().unwrap().mailbox().clone();
    assert!(
        imap.commands
            .iter()
            .any(|c| c.starts_with("AUTHENTICATE XOAUTH2 "))
    );
    assert!(!imap.commands.iter().any(|c| c.starts_with("LOGIN")));
    h.send(1).unwrap();
    assert_eq!(h.smtp.as_ref().unwrap().xoauth2().len(), 1);

    // A plain sign-in of the same address is refused. A named one signs in again.
    h.events.lock().unwrap().clear();
    assert!(
        h.google_sign_in(json!({"op": "google_sign_in"}))
            .contains(FAIL_PAGE)
    );
    h.wait("refused", |h| {
        h.has_event(&json!({"event": "google_sign_in", "state": "error"}))
    });
    assert_eq!(h.accounts().len(), 1);
}

#[test]
fn duplicate_address_refused() {
    let h = Harness::new(json!({}));
    h.configure();
    assert!(
        h.google_sign_in(json!({"op": "google_sign_in"}))
            .contains(FAIL_PAGE)
    );
    h.wait("refused", |h| {
        h.has_event(&json!({"event": "google_sign_in", "state": "error"}))
    });
    let event = h.event(|e| e["event"] == "google_sign_in");
    assert_eq!(event["error"]["message"], "This account is already added.");
    assert!(event.get("account").is_none(), "{event}");
    assert_eq!(h.accounts().len(), 1);
    assert_eq!(h.account()["auth"], "password");
    assert!(h.credential("Mail", ME));
    assert!(!h.credential("Mail.Google", ME));
}

#[test]
fn config_works_with_no_accounts() {
    let h = Harness::bare(json!({}), None);
    assert!(h.accounts().is_empty());
    assert_eq!(
        h.ok(json!({"op": "oauth_config_get"})),
        json!({"configured": false, "client_id": ""})
    );
    h.configure();
    assert_eq!(
        h.ok(json!({"op": "oauth_config_get"})),
        json!({"configured": true, "client_id": "ID.apps"})
    );
    let error = h
        .call(json!({"op": "oauth_config", "client_id": "ID.apps", "client_secret": ""}))
        .unwrap_err();
    assert!(error.contains("client"), "{error}");
    // Offline with the fake Google, the sign-in starts without an account.
    let url = h.ok(json!({"op": "google_sign_in"}))["url"]
        .as_str()
        .unwrap()
        .to_owned();
    assert!(url.contains("client_id=ID.apps"), "{url}");
    let reply = h.ok(json!({"op": "oauth_config", "client_id": "", "client_secret": ""}));
    assert_eq!(reply, json!({"configured": false, "client_id": ""}));
}

#[test]
fn contacts_search_skips_spam_blocked_pending() {
    let mut mailbox = FakeMailbox::new(vec![
        FakeMessage::new(1, raw(1, "Nora Noreply <noreply@nora.com>", "News")),
        FakeMessage::new(2, raw(2, "Nora Lane <nora@lane.com>", "Hi")),
        FakeMessage::new(3, raw(3, "Blake Block <blake@block.com>", "Buy")),
    ]);
    mailbox.add_spam(raw(4, "Sam Spam <sam@spam.com>", "Win"));
    let h = Harness::bare(json!({}), Some(FakeImap::start(mailbox)));
    h.ok(json!({"op": "sign_in", "email": ME, "app_password": "abcdabcdabcdabcd"}));
    h.wait("first sync", |h| {
        h.has_event(&json!({"event": "sync_status", "account": 1, "state": "idle"}))
    });
    assert_eq!(h.search("sam"), Vec::<String>::new());
    // A no-reply address ranks last, also when its mail is newer.
    assert_eq!(h.search("nora"), ["nora@lane.com", "noreply@nora.com"]);
    assert_eq!(h.search("blake"), ["blake@block.com"]);
    h.ok(json!({"op": "sender", "account": 1, "action": "block", "address": "blake@block.com"}));
    assert!(h.search("blake").is_empty());

    // A new sender that Gatekeeper holds back is no suggestion until accepted.
    h.ok(json!({"op": "settings", "gatekeeper": true}));
    h.imap.as_ref().unwrap().mailbox().add(
        "From: Pat New <pat@new.com>\r\nTo: me@example.com\r\nSubject: Hello\r\n\
         Date: Thu, 01 Jan 2099 10:00:00 +0000\r\nMessage-ID: <m9@example.com>\r\n\
         Content-Type: text/plain\r\n\r\nHi\r\n"
            .as_bytes()
            .to_vec(),
    );
    h.events.lock().unwrap().clear();
    h.ok(json!({"op": "sync_now", "account": 1}));
    h.wait("sync", |h| {
        h.has_event(&json!({"event": "sync_status", "account": 1, "state": "idle"}))
    });
    assert_eq!(
        h.ok(json!({"op": "list", "view": "new_senders"}))["items"]
            .as_array()
            .unwrap()
            .len(),
        1
    );
    assert!(h.search("pat").is_empty());
    h.ok(json!({"op": "sender", "account": 1, "action": "accept", "address": "pat@new.com"}));
    assert_eq!(h.search("pat"), ["pat@new.com"]);
}

#[test]
fn gmail_address_variants_match() {
    let h = Harness::bare(json!({}), Some(FakeImap::start(FakeMailbox::new(mail()))));
    let gmail = "First.Last@gmail.com";
    let reply = h.ok(json!({"op": "sign_in", "email": gmail, "app_password": "abcdabcdabcdabcd"}));
    assert_eq!(reply["account"], 1);
    h.configure();

    // A plain sign-in of a dotted, tagged variant is the same address: refused.
    h.google.lock().unwrap().email = "firstlast+news@googlemail.com".into();
    assert!(
        h.google_sign_in(json!({"op": "google_sign_in"}))
            .contains(FAIL_PAGE)
    );
    h.wait("refused", |h| {
        h.has_event(&json!({"event": "google_sign_in", "state": "error"}))
    });
    let event = h.event(|e| e["event"] == "google_sign_in");
    assert_eq!(event["error"]["message"], "This account is already added.");
    assert_eq!(h.accounts().len(), 1);

    // The upgrade accepts the variant, and the account keeps its stored form.
    h.google.lock().unwrap().email = "firstlast@gmail.com".into();
    assert!(h.sign_in_google().contains(PAGE));
    h.wait("upgraded", |h| {
        h.has_event(&json!({"event": "google_sign_in", "state": "connected", "account": 1}))
    });
    let account = h.account();
    assert_eq!(account["auth"], "oauth");
    assert_eq!(account["email"], gmail);
    assert!(h.credential("Mail.Google", gmail));
    assert!(!h.credential("Mail", gmail));
    assert_eq!(h.accounts().len(), 1);
}

#[test]
fn google_sign_in_of_new_or_renewed_account_keeps_app_password() {
    let h = Harness::bare(json!({}), Some(FakeImap::start(FakeMailbox::new(mail()))));
    // A `Mail`/<address> entry that no account owns, for example from another install.
    h.ok(json!({"op": "debug_credential", "service": "Mail", "user": ME, "set": "pw"}));
    h.configure();
    assert_eq!(h.add_google(ME), 1);
    assert!(h.credential("Mail", ME));

    // A renewal of the OAuth account does not delete it either.
    h.events.lock().unwrap().clear();
    assert!(h.sign_in_google().contains(PAGE));
    h.wait("renewed", |h| {
        h.has_event(&json!({"event": "google_sign_in", "state": "connected", "account": 1}))
    });
    assert!(h.credential("Mail", ME));
}
