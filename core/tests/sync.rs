//! IMAP sync and actions against the fake Gmail server.

mod support;

use mail_core::imap::Imap;
use mail_core::model::{Category, Error, MessageId, Section, ServerConfig, View};
use mail_core::store::{Mailbox, Store, StoredMessage, SyncState};
use mail_core::sync::{self, Action};
use support::fake_imap::{FakeImap, FakeMailbox, FakeMessage};

const NOW: i64 = 2_000_000_000;

fn raw(n: u32, from: &str, extra_headers: &str) -> Vec<u8> {
    format!(
        "From: Sender {n} <{from}>\r\nTo: me@example.com\r\nSubject: Message {n}\r\n\
         Date: Mon, 01 Jan 2024 {:02}:{:02}:{:02} +0000\r\nMessage-ID: <m{n}@example.com>\r\n\
         {extra_headers}Content-Type: text/plain\r\n\r\nBody of message {n}\r\n",
        n / 3600,
        n / 60 % 60,
        n % 60
    )
    .into_bytes()
}

fn personal(uid: u32) -> FakeMessage {
    FakeMessage::new(uid, raw(uid, &format!("person{uid}@example.com"), ""))
}

fn start(messages: Vec<FakeMessage>) -> FakeImap {
    FakeImap::start(FakeMailbox::new(messages))
}

fn connect(fake: &FakeImap) -> Imap {
    Imap::connect(&fake.config(), "me@example.com", "abcdabcdabcdabcd").unwrap()
}

fn synced(fake: &FakeImap) -> (Imap, Store) {
    let mut imap = connect(fake);
    let store = Store::open_in_memory().unwrap();
    assert!(sync::run(&mut imap, &store).unwrap().changed);
    (imap, store)
}

fn list(store: &Store, view: View) -> Vec<mail_core::model::Summary> {
    store.list(&view, NOW).unwrap()
}

fn all_ids(store: &Store) -> Vec<MessageId> {
    let mut ids: Vec<MessageId> = [View::Smart, View::Done, View::Sent, View::Trash]
        .into_iter()
        .flat_map(|v| list(store, v))
        .map(|s| s.id)
        .collect();
    ids.sort();
    ids.dedup();
    ids
}

/// Runs an action on the server, then makes the same change in the store, as the service does.
fn apply(imap: &mut Imap, store: &Store, ids: &[MessageId], action: Action) {
    let uids: Vec<u32> = store
        .ids_to_uids(ids)
        .unwrap()
        .into_iter()
        .map(|p| p.1)
        .collect();
    sync::apply_server(imap, &uids, action).unwrap();
    sync::apply_store(store, ids, action).unwrap();
}

fn id_of_uid(store: &Store, uid: u32) -> MessageId {
    let ids = all_ids(store);
    let pairs = store.ids_to_uids(&ids).unwrap();
    pairs.into_iter().find(|p| p.1 == uid).unwrap().0
}

#[test]
fn first_sync_stores_messages_and_categories() {
    let news = FakeMessage::new(
        2,
        raw(
            2,
            "news@shop.example",
            "List-Unsubscribe: <https://shop.example/u>\r\n",
        ),
    )
    .flags(&["\\Seen"]);
    let sent = FakeMessage::new(
        3,
        raw(3, "me@example.com", "Cc: Carol <Carol@Example.COM>\r\n"),
    )
    .labels(&["\\Sent"]);
    let starred = personal(4)
        .labels(&["\\Inbox", "Muy Importante", "\\Important"])
        .flags(&["\\Flagged"]);
    let fake = start(vec![personal(1), news, sent, starred]);

    let (_imap, store) = synced(&fake);

    let smart = list(&store, View::Smart);
    assert_eq!(smart.len(), 3);
    assert_eq!(smart[0].section, Some(Section::Pinned));
    assert_eq!(smart[1].section, Some(Section::People));
    assert_eq!(smart[1].from_address, "person1@example.com");
    assert_eq!(smart[1].thread_id, 1001);
    assert_eq!(smart[1].subject, "Message 1");
    assert!(smart[1].unread);
    assert_eq!(smart[2].category, Category::Newsletter);
    assert!(!smart[2].unread);
    assert_eq!(list(&store, View::Sent).len(), 1);
    assert!(store.sender("me@example.com").unwrap().mailed_by_user);
    assert!(store.sender("carol@example.com").unwrap().mailed_by_user);
    assert!(!store.sender("person1@example.com").unwrap().mailed_by_user);
}

#[test]
fn bodies_fetched_for_newest_and_lazily_for_rest() {
    let fake = start((1..=305).map(personal).collect());

    let (mut imap, store) = synced(&fake);

    let ids = all_ids(&store);
    assert_eq!(ids.len(), 305);
    let with_body = |store: &Store| {
        ids.iter()
            .filter(|&&id| store.raw(id).unwrap().is_some())
            .count()
    };
    assert_eq!(with_body(&store), 300);
    let oldest = id_of_uid(&store, 1);
    assert_eq!(store.raw(oldest).unwrap(), None);
    assert!(store.raw(id_of_uid(&store, 6)).unwrap().is_some());

    let body = imap.fetch_raw(1).unwrap();
    assert_eq!(body, raw(1, "person1@example.com", ""));
    sync::store_body(&store, oldest, &body).unwrap();
    assert_eq!(with_body(&store), 301);
}

#[test]
fn sync_window_is_newest_1000() {
    let fake = start((1..=1003).map(personal).collect());

    let (_imap, store) = synced(&fake);

    let ids = all_ids(&store);
    assert_eq!(ids.len(), 1000);
    let mut uids: Vec<u32> = store
        .ids_to_uids(&ids)
        .unwrap()
        .into_iter()
        .map(|p| p.1)
        .collect();
    uids.sort();
    assert_eq!(uids[0], 4);
}

#[test]
fn second_sync_adds_only_new_uids() {
    let fake = start(vec![personal(1), personal(2)]);
    let (mut imap, store) = synced(&fake);
    // Change an old message without a new MODSEQ. A sync that fetches it again shows the change.
    fake.mailbox().messages[0].raw = raw(1, "changed@example.com", "");
    let new_uid = fake.mailbox().add(raw(9, "new@example.com", ""));

    assert!(sync::run(&mut imap, &store).unwrap().changed);

    let smart = list(&store, View::Smart);
    assert_eq!(smart.len(), 3);
    assert_eq!(smart[0].from_address, "new@example.com");
    assert!(
        smart
            .iter()
            .all(|s| s.from_address != "changed@example.com")
    );
    assert!(store.raw(id_of_uid(&store, new_uid)).unwrap().is_some());
    assert!(!sync::run(&mut imap, &store).unwrap().changed);
}

#[test]
fn label_change_on_server_updates_store() {
    let fake = start(vec![personal(1), personal(2)]);
    let (mut imap, store) = synced(&fake);

    fake.mailbox().set_labels(1, &[]);
    assert!(sync::run(&mut imap, &store).unwrap().changed);

    assert_eq!(list(&store, View::Smart).len(), 1);
    let done = list(&store, View::Done);
    assert_eq!(done.len(), 1);
    assert_eq!(done[0].from_address, "person1@example.com");
}

#[test]
fn archive_removes_inbox_label_on_server() {
    let fake = start(vec![personal(1), personal(2), personal(3)]);
    let (mut imap, store) = synced(&fake);
    let ids = [id_of_uid(&store, 1), id_of_uid(&store, 3)];

    apply(&mut imap, &store, &ids, Action::Archive);

    assert!(fake.mailbox().get(1).unwrap().labels.is_empty());
    assert!(fake.mailbox().get(3).unwrap().labels.is_empty());
    assert_eq!(fake.mailbox().get(2).unwrap().labels, ["\\Inbox"]);
    assert_eq!(list(&store, View::Smart).len(), 1);
    assert_eq!(list(&store, View::Done).len(), 2);

    apply(&mut imap, &store, &ids[..1], Action::MoveToInbox);

    assert_eq!(fake.mailbox().get(1).unwrap().labels, ["\\Inbox"]);
    assert_eq!(list(&store, View::Smart).len(), 2);
    sync::run(&mut imap, &store).unwrap();
    assert_eq!(list(&store, View::Smart).len(), 2);
}

#[test]
fn trash_moves_to_trash() {
    let fake = start(vec![personal(1), personal(2)]);
    let (mut imap, store) = synced(&fake);

    apply(&mut imap, &store, &[id_of_uid(&store, 2)], Action::Trash);

    let mb = fake.mailbox().clone();
    assert!(mb.get(2).is_none());
    assert_eq!(mb.trash.len(), 1);
    assert_eq!(mb.trash[0].msgid, 5002);
    assert_eq!(list(&store, View::Smart).len(), 1);
    assert_eq!(list(&store, View::Trash).len(), 1);
}

#[test]
fn pin_sets_flagged() {
    let fake = start(vec![personal(1)]);
    let (mut imap, store) = synced(&fake);
    let id = id_of_uid(&store, 1);

    apply(&mut imap, &store, &[id], Action::Pin);
    apply(&mut imap, &store, &[id], Action::MarkRead);

    assert_eq!(
        fake.mailbox().get(1).unwrap().flags,
        ["\\Flagged", "\\Seen"]
    );
    let pinned = list(&store, View::Pinned);
    assert_eq!(pinned.len(), 1);
    assert!(!pinned[0].unread);

    apply(&mut imap, &store, &[id], Action::Unpin);
    apply(&mut imap, &store, &[id], Action::MarkUnread);

    assert!(fake.mailbox().get(1).unwrap().flags.is_empty());
    assert!(list(&store, View::Pinned).is_empty());
    assert!(list(&store, View::Smart)[0].unread);
}

#[test]
fn wrong_password_is_auth_error() {
    let fake = start(vec![]);
    fake.mailbox().fail_login = true;

    let result = Imap::connect(&fake.config(), "me@example.com", "wrong");

    assert!(matches!(result, Err(Error::Auth(_))));
}

#[test]
fn xoauth2_login_with_and_without_sasl_ir() {
    use base64::Engine;
    let fake = start(vec![]);
    let b64 = |token: &str| {
        base64::engine::general_purpose::STANDARD.encode(format!(
            "user=me@example.com\x01auth=Bearer {token}\x01\x01"
        ))
    };

    // SASL-IR: the initial response goes with the command.
    Imap::connect_oauth(&fake.config(), "me@example.com", "T1").unwrap();
    {
        let mut mb = fake.mailbox();
        assert!(
            mb.commands
                .contains(&format!("AUTHENTICATE XOAUTH2 {}", b64("T1")))
        );
        assert_eq!(
            mb.xoauth2,
            ["user=me@example.com\x01auth=Bearer T1\x01\x01"]
        );
        assert!(!mb.commands.iter().any(|c| c.starts_with("LOGIN")));
        mb.sasl_ir = false;
        mb.commands.clear();
    }

    // Without SASL-IR: the initial response follows the continuation request.
    Imap::connect_oauth(&fake.config(), "me@example.com", "T2").unwrap();
    {
        let mut mb = fake.mailbox();
        let at = mb
            .commands
            .iter()
            .position(|c| c == "AUTHENTICATE XOAUTH2")
            .unwrap();
        assert_eq!(mb.commands[at + 1], b64("T2"));
        mb.sasl_ir = true;
        mb.bad_tokens = vec!["T3".into()];
        mb.commands.clear();
    }

    // A refused token: the error challenge gets an empty line, then the tagged NO is an auth error.
    let result = Imap::connect_oauth(&fake.config(), "me@example.com", "T3");
    assert!(matches!(result, Err(Error::Auth(_))), "{:?}", result.err());
    let mb = fake.mailbox();
    let at = mb
        .commands
        .iter()
        .position(|c| c.starts_with("AUTHENTICATE"))
        .unwrap();
    assert_eq!(mb.commands[at + 1], "");
}

#[test]
fn closed_port_is_network_error() {
    let port = std::net::TcpListener::bind("127.0.0.1:0")
        .unwrap()
        .local_addr()
        .unwrap()
        .port();
    let cfg = ServerConfig {
        host: "127.0.0.1".into(),
        port,
        tls: false,
    };

    let result = Imap::connect(&cfg, "me@example.com", "pw");

    assert!(matches!(result, Err(Error::Network(_))));
}

#[test]
fn uidvalidity_change_resets_store() {
    let fake = start(vec![personal(1), personal(2)]);
    let (mut imap, store) = synced(&fake);
    store
        .set_snooze(id_of_uid(&store, 1), Some(NOW + 600))
        .unwrap();

    fake.mailbox().bump_uidvalidity();
    assert!(sync::run(&mut imap, &store).unwrap().changed);

    assert_eq!(store.sync_state().unwrap().uidvalidity, 2);
    assert!(list(&store, View::Snoozed).is_empty());
    let ids = all_ids(&store);
    let mut uids: Vec<u32> = store
        .ids_to_uids(&ids)
        .unwrap()
        .into_iter()
        .map(|p| p.1)
        .collect();
    uids.sort();
    assert_eq!(uids, [3, 4]);
}

#[test]
fn message_deleted_on_server_is_removed() {
    let fake = start(vec![personal(1), personal(2), personal(3)]);
    let (mut imap, store) = synced(&fake);

    fake.mailbox().delete(2);
    assert!(sync::run(&mut imap, &store).unwrap().changed);

    let smart = list(&store, View::Smart);
    assert_eq!(smart.len(), 2);
    assert!(
        smart
            .iter()
            .all(|s| s.from_address != "person2@example.com")
    );
}

#[test]
fn server_bye_mid_sync_returns_network_error_and_keeps_store() {
    let fake = start(vec![personal(1), personal(2)]);
    let (mut imap, store) = synced(&fake);
    let before = list(&store, View::Smart);
    let state = store.sync_state().unwrap();
    fake.mailbox().add(raw(10, "a@example.com", ""));
    fake.mailbox().add(raw(11, "b@example.com", ""));
    fake.mailbox().set_labels(1, &[]);
    fake.mailbox().bye_mid_fetch = true;

    let result = sync::run(&mut imap, &store);

    assert!(matches!(result, Err(Error::Network(_))));
    assert_eq!(list(&store, View::Smart), before);
    assert_eq!(store.sync_state().unwrap(), state);

    fake.mailbox().bye_mid_fetch = false;
    let mut imap = connect(&fake);
    assert!(sync::run(&mut imap, &store).unwrap().changed);
    assert_eq!(list(&store, View::Smart).len(), 3);
}

#[test]
fn login_no_with_temporary_code_is_network_error() {
    let fake = start(vec![]);
    fake.mailbox().fail_login = true;
    let login = |text: &str| {
        fake.mailbox().login_error = text.into();
        Imap::connect(&fake.config(), "me@example.com", "pw")
    };

    assert!(matches!(
        login("[UNAVAILABLE] Temporary problem"),
        Err(Error::Network(_))
    ));
    assert!(matches!(
        login("[LIMIT] Too many connections"),
        Err(Error::Network(_))
    ));
    assert!(matches!(
        login("[ALERT] Too many simultaneous connections. (Failure)"),
        Err(Error::Network(_))
    ));
    assert!(matches!(login("Invalid credentials"), Err(Error::Auth(_))));
    assert!(matches!(
        login("[AUTHENTICATIONFAILED] Invalid credentials"),
        Err(Error::Auth(_))
    ));
}

fn fetch_after(fake: &FakeImap, injected: Vec<u8>) -> Result<Vec<u8>, Error> {
    let mut imap = connect(fake);
    fake.mailbox().inject = Some(("UID FETCH".into(), injected));
    imap.fetch_raw(1)
}

#[test]
fn oversized_literal_is_protocol_error() {
    let fake = start(vec![personal(1)]);

    let result = fetch_after(&fake, b"* 1 FETCH (UID 1 BODY[] {99999999999}\r\n".to_vec());

    assert!(matches!(result, Err(Error::Protocol(_))));
}

#[test]
fn deep_nesting_is_protocol_error() {
    let fake = start(vec![personal(1)]);
    let line = format!("* 1 FETCH {}{}\r\n", "(".repeat(40), ")".repeat(40));

    let result = fetch_after(&fake, line.into_bytes());

    assert!(matches!(result, Err(Error::Protocol(_))));
}

#[test]
fn junk_status_line_does_not_fail_fetch() {
    let fake = start(vec![personal(1)]);

    let result = fetch_after(&fake, b"* OK [ALERT] Gmail says \"hi (\r\n".to_vec());

    assert_eq!(result.unwrap(), raw(1, "person1@example.com", ""));
}

#[test]
fn error_text_from_server_is_cut_to_200_bytes() {
    let fake = start(vec![]);
    fake.mailbox().fail_login = true;
    fake.mailbox().login_error = "x".repeat(5000);

    let Err(Error::Auth(text)) = Imap::connect(&fake.config(), "me@example.com", "pw") else {
        panic!("expected an auth error");
    };

    assert!(text.len() <= 200);
}

#[test]
fn trashed_message_survives_next_sync() {
    let fake = start(vec![personal(1), personal(2)]);
    let (mut imap, store) = synced(&fake);

    apply(&mut imap, &store, &[id_of_uid(&store, 2)], Action::Trash);
    sync::run(&mut imap, &store).unwrap();

    assert_eq!(list(&store, View::Trash).len(), 1);
    assert_eq!(list(&store, View::Smart).len(), 1);
}

#[test]
fn store_body_recomputes_snippet_and_category() {
    let invite = "From: Ann <ann@example.com>\r\nTo: me@example.com\r\nSubject: Lunch\r\n\
        Date: Mon, 01 Jan 2024 00:00:01 +0000\r\nContent-Type: multipart/mixed; boundary=b\r\n\r\n\
        --b\r\nContent-Type: text/plain\r\n\r\nLunch on Friday\r\n\
        --b\r\nContent-Type: text/calendar; method=REQUEST\r\n\r\nBEGIN:VCALENDAR\r\nEND:VCALENDAR\r\n--b--\r\n";
    let mut messages = vec![FakeMessage::new(1, invite)];
    messages.extend((2..=301).map(personal));
    let fake = start(messages);
    let (mut imap, store) = synced(&fake);
    let id = id_of_uid(&store, 1);
    let row = |store: &Store| {
        list(store, View::Smart)
            .into_iter()
            .find(|s| s.id == id)
            .unwrap()
    };
    assert_eq!(row(&store).snippet, "");
    assert_eq!(row(&store).category, Category::Personal);

    sync::store_body(&store, id, &imap.fetch_raw(1).unwrap()).unwrap();

    assert!(store.raw(id).unwrap().is_some());
    assert_eq!(row(&store).snippet, "Lunch on Friday");
    assert_eq!(row(&store).category, Category::Invitation);
    let mut sender = store.sender("ann@example.com").unwrap();
    sender.category_override = Some(Category::Notification);
    store.set_sender("ann@example.com", &sender).unwrap();
    assert_eq!(row(&store).category, Category::Notification);
}

#[test]
fn app_password_required_alert_is_auth() {
    let fake = start(vec![]);
    fake.mailbox().fail_login = true;
    fake.mailbox().login_error = "[ALERT] Application-specific password required: \
        https://support.google.com/accounts/answer/185833 (Failure)"
        .into();

    let result = Imap::connect(&fake.config(), "me@example.com", "normal password");

    match result {
        Err(Error::Auth(text)) => assert!(text.contains("Application-specific password required")),
        Err(e) => panic!("expected an auth error, got {e:?}"),
        Ok(_) => panic!("expected an auth error, got a login"),
    }
}

#[test]
fn browser_login_alert_is_auth_with_server_text() {
    let fake = start(vec![]);
    fake.mailbox().fail_login = true;
    fake.mailbox().login_error = "[ALERT] Please log in via your web browser: \
        https://support.google.com/mail/accounts/answer/78754 (Failure)"
        .into();

    let result = Imap::connect(&fake.config(), "me@example.com", "abcdabcdabcdabcd");

    match result {
        Err(Error::Auth(text)) => assert!(text.contains("Please log in via your web browser")),
        Err(e) => panic!("expected an auth error, got {e:?}"),
        Ok(_) => panic!("expected an auth error, got a login"),
    }
}

#[test]
fn hidden_all_mail_asks_to_show_it_in_imap() {
    let fake = start(vec![]);
    fake.mailbox().hide_all_mail = true;

    let Err(error) = Imap::connect(&fake.config(), "me@example.com", "abcdabcdabcdabcd") else {
        panic!("expected an error");
    };

    assert_eq!(
        error.to_string(),
        "Turn on Show in IMAP for All Mail in Gmail settings."
    );
}

#[test]
fn temporary_no_is_network_error() {
    let fake = start(vec![personal(1)]);
    let mut imap = connect(&fake);
    for code in [
        "[UNAVAILABLE]",
        "[LIMIT]",
        "[INUSE]",
        "[THROTTLED]",
        "[SERVERBUG]",
    ] {
        fake.mailbox().refuse = Some(("UID STORE".into(), format!("{code} Try again later")));
        let result = sync::apply_server(&mut imap, &[1], Action::Archive);
        assert!(
            matches!(result, Err(Error::Network(_))),
            "{code}: {result:?}"
        );
    }

    fake.mailbox().refuse = Some(("UID STORE".into(), "[CANNOT] No".into()));
    let result = sync::apply_server(&mut imap, &[1], Action::Archive);
    assert!(matches!(result, Err(Error::Protocol(_))), "{result:?}");
}

#[test]
fn response_line_over_1_mib_is_protocol_error() {
    let fake = start(vec![personal(1)]);
    let mut line = b"* OK ".to_vec();
    line.extend(std::iter::repeat_n(b'x', 1 << 20));
    line.extend(b"\r\n");

    let result = fetch_after(&fake, line);

    assert!(matches!(result, Err(Error::Protocol(_))), "{result:?}");
}

#[test]
fn sync_of_200k_mailbox_sends_no_oversize_line() {
    let fake = start(
        (1..=200_000)
            .map(|uid| FakeMessage::new(uid, format!("Subject: {uid}\r\n\r\nHi\r\n")))
            .collect(),
    );

    let (mut imap, store) = synced(&fake);

    assert_eq!(all_ids(&store).len(), 1000);
    fake.mailbox().add(raw(9, "new@example.com", ""));
    fake.mailbox().delete(200_000);
    assert!(sync::run(&mut imap, &store).unwrap().changed);
    assert_eq!(all_ids(&store).len(), 1000);
    assert_eq!(list(&store, View::Smart)[0].from_address, "new@example.com");
    let searches: Vec<String> = fake
        .mailbox()
        .commands
        .iter()
        .filter(|c| c.starts_with("UID SEARCH"))
        .cloned()
        .collect();
    assert!(searches.iter().all(|c| !c.contains("ALL")), "{searches:?}");
}

#[test]
fn first_sync_fetches_bodies_in_batches_of_25() {
    let fake = start((1..=305).map(personal).collect());

    synced(&fake);

    let body_fetches: Vec<String> = fake
        .mailbox()
        .commands
        .iter()
        .filter(|c| c.contains("BODY.PEEK[]"))
        .cloned()
        .collect();
    assert_eq!(body_fetches.len(), 12, "{body_fetches:?}");
    for fetch in &body_fetches {
        let set = fetch.split_whitespace().nth(2).unwrap();
        let (first, last) = set.split_once(':').unwrap();
        let count = last.parse::<u32>().unwrap() - first.parse::<u32>().unwrap() + 1;
        assert!(count <= 25, "{fetch}");
    }
}

#[test]
fn gmail_drafts_are_left_out() {
    let draft = personal(2).labels(&["\\Draft"]).flags(&["\\Draft"]);
    let fake = start(vec![personal(1), draft]);
    let (mut imap, store) = synced(&fake);

    assert_eq!(all_ids(&store).len(), 1);
    assert!(list(&store, View::Search("Message 2".into())).is_empty());

    // A draft that an older version stored goes away on the next sync.
    fake.mailbox().set_labels(1, &["\\Draft"]);
    sync::run(&mut imap, &store).unwrap();
    assert!(all_ids(&store).is_empty());
}

#[test]
fn old_mail_back_in_the_inbox_is_fetched() {
    let mut messages: Vec<FakeMessage> = (1..=3).map(|uid| personal(uid).labels(&[])).collect();
    messages.extend((4..=1003).map(personal));
    let fake = start(messages);
    let (mut imap, store) = synced(&fake);
    assert_eq!(all_ids(&store).len(), 1000);

    // Gmail snooze ends, or the user moves the mail back on the web.
    fake.mailbox().set_labels(2, &["\\Inbox"]);
    assert!(sync::run(&mut imap, &store).unwrap().changed);

    let smart = list(&store, View::Smart);
    assert!(
        smart
            .iter()
            .any(|s| s.from_address == "person2@example.com")
    );
    assert!(
        smart
            .iter()
            .all(|s| s.from_address != "person1@example.com")
    );
}

#[test]
fn unsolicited_fetch_without_uid_is_skipped() {
    let fake = start(vec![personal(1), personal(2)]);
    fake.mailbox().inject = Some(("FETCH".into(), b"* 1 FETCH (FLAGS (\\Seen))\r\n".to_vec()));

    let (_imap, store) = synced(&fake);

    assert_eq!(all_ids(&store).len(), 2);
}

#[test]
fn existence_check_sends_at_most_1000_uids_per_search() {
    let fake = start((1..=2500).map(|n| personal(n * 2)).collect());
    let store = Store::open_in_memory().unwrap();
    for n in 1..=2500u32 {
        let uid = n * 2;
        store
            .upsert_message(&StoredMessage {
                gm_msgid: 5000 + u64::from(uid),
                gm_thrid: 1000 + u64::from(uid),
                uid,
                labels: vec!["\\Inbox".into()],
                flags: vec![],
                date: i64::from(uid),
                from_name: String::new(),
                from_address: format!("person{uid}@example.com"),
                to: vec![],
                cc: vec![],
                subject: String::new(),
                message_id_header: None,
                references: vec![],
                snippet: String::new(),
                category: Category::Personal,
                has_attachments: false,
                raw: None,
            })
            .unwrap();
    }
    let modseq = fake.mailbox().modseq;
    store
        .set_sync_state(&SyncState {
            uidvalidity: 1,
            last_uid: 5000,
            modseq,
        })
        .unwrap();
    let mut imap = connect(&fake);

    sync::run(&mut imap, &store).unwrap();

    assert_eq!(store.uids().unwrap().len(), 2500);
    let searches: Vec<String> = fake
        .mailbox()
        .commands
        .iter()
        .filter(|c| c.starts_with("UID SEARCH UID") && c.contains(','))
        .cloned()
        .collect();
    assert!(searches.len() >= 3, "{}", searches.len());
    for search in &searches {
        assert!(
            search.matches(',').count() < 1000,
            "{} UIDs",
            search.matches(',').count() + 1
        );
    }
}

fn spam_raw(n: u32) -> Vec<u8> {
    raw(n, &format!("spammer{n}@spam.example"), "")
}

#[test]
fn spam_folder_syncs_newest_200_headers() {
    let fake = start(vec![personal(1)]);
    for n in 1..=250 {
        fake.mailbox().add_spam(spam_raw(n));
    }

    let (_imap, store) = synced(&fake);

    let spam = list(&store, View::Spam);
    assert_eq!(spam.len(), 200);
    assert_eq!(spam[0].from_address, "spammer250@spam.example");
    assert!(
        spam.iter()
            .all(|s| s.from_address != "spammer50@spam.example")
    );
    // Spam gets headers only, and the sync selects All Mail again, so later actions run there.
    let commands = fake.mailbox().commands.clone();
    let open = commands.iter().position(|c| c.contains("Spam")).unwrap();
    let close = open
        + commands[open..]
            .iter()
            .position(|c| c.contains("Alle Nachrichten"))
            .unwrap();
    let in_spam = &commands[open..close];
    assert!(
        in_spam.iter().any(|c| c.contains("BODY.PEEK[HEADER]")),
        "{in_spam:?}"
    );
    assert!(
        in_spam.iter().all(|c| !c.contains("BODY.PEEK[]")),
        "{in_spam:?}"
    );
    assert!(commands[close].starts_with("SELECT"), "{}", commands[close]);
}

#[test]
fn spam_rows_only_in_spam_view() {
    let fake = start(vec![personal(1)]);
    fake.mailbox().add_spam(raw(2, "person1@example.com", ""));
    let (_imap, store) = synced(&fake);
    store.set_gatekeeper(true, 0).unwrap();

    assert_eq!(list(&store, View::Spam).len(), 1);
    for view in [
        View::Smart,
        View::NewSenders,
        View::Pinned,
        View::Sent,
        View::Done,
        View::Trash,
        View::Search("Message 2".into()),
        View::Label("\\Junk".into()),
    ] {
        assert!(
            list(&store, view.clone())
                .iter()
                .all(|s| s.subject != "Message 2"),
            "{view:?}"
        );
    }
    assert!(store.labels().unwrap().is_empty());
    assert_eq!(store.new_sender_count(NOW).unwrap(), 1);
}

#[test]
fn spam_left_folder_is_dropped() {
    let fake = start(vec![personal(1)]);
    let gone = fake.mailbox().add_spam(spam_raw(2));
    fake.mailbox().add_spam(spam_raw(3));
    let (mut imap, store) = synced(&fake);
    assert_eq!(list(&store, View::Spam).len(), 2);

    fake.mailbox().spam.retain(|m| m.uid != gone);
    assert!(sync::run(&mut imap, &store).unwrap().changed);

    let spam = list(&store, View::Spam);
    assert_eq!(spam.len(), 1);
    assert_eq!(spam[0].from_address, "spammer3@spam.example");
    assert_eq!(list(&store, View::Smart).len(), 1);
}

#[test]
fn no_junk_folder_skips_spam_sync() {
    let fake = start(vec![personal(1)]);
    fake.mailbox().hide_junk = true;

    let (mut imap, store) = synced(&fake);

    assert_eq!(list(&store, View::Smart).len(), 1);
    assert!(list(&store, View::Spam).is_empty());
    assert!(!sync::run(&mut imap, &store).unwrap().changed);
}

fn spam_id(store: &Store, subject: &str) -> MessageId {
    list(store, View::Spam)
        .into_iter()
        .find(|s| s.subject == subject)
        .unwrap()
        .id
}

#[test]
fn rows_with_unknown_uid_are_found_again_by_gmail_id() {
    let fake = start(vec![personal(1), personal(2)]);
    fake.mailbox().add_spam(spam_raw(3));
    let (mut imap, store) = synced(&fake);
    let back = id_of_uid(&store, 1);
    let gone = id_of_uid(&store, 2);
    let spam = spam_id(&store, "Message 3");
    // A move that the server refused, and whose waiting change is gone.
    store.move_mailbox(&[back, gone], Mailbox::Spam).unwrap();
    store.move_mailbox(&[spam], Mailbox::All).unwrap();
    fake.mailbox().delete(2);

    sync::run(&mut imap, &store).unwrap();

    assert_eq!(store.ids_to_uids(&[back]).unwrap(), [(back, 1)]);
    assert_eq!(list(&store, View::Smart).len(), 1);
    assert_eq!(list(&store, View::Spam).len(), 1);
    assert_eq!(spam_id(&store, "Message 3"), spam);
    assert!(store.location(gone).unwrap().is_none());
}

#[test]
fn spam_step_failure_does_not_fail_the_sync() {
    let fake = start(vec![personal(1)]);
    fake.mailbox().add_spam(spam_raw(2));
    fake.mailbox().refuse = Some(("EXAMINE".into(), "[CANNOT] No".into()));
    let mut imap = connect(&fake);
    let store = Store::open_in_memory().unwrap();

    let report = sync::run(&mut imap, &store).unwrap();

    assert!(report.spam_error.is_some());
    assert_eq!(list(&store, View::Smart).len(), 1);
    assert!(list(&store, View::Spam).is_empty());
    // The session is back in All Mail.
    let pin = id_of_uid(&store, 1);
    apply(&mut imap, &store, &[pin], Action::Pin);
    assert!(
        fake.mailbox()
            .get(1)
            .unwrap()
            .flags
            .contains(&"\\Flagged".to_string())
    );
}

#[test]
fn spam_uidvalidity_change_fetches_spam_again() {
    let fake = start(vec![personal(1)]);
    let old = fake.mailbox().add_spam(spam_raw(2));
    let (mut imap, store) = synced(&fake);

    // The server renumbers Spam: message 2 gets a new UID, and message 3 gets the old one.
    {
        let mut mb = fake.mailbox();
        mb.spam_uidvalidity += 1;
        mb.spam[0].uid = old + 10;
        let mut other = FakeMessage::new(old, spam_raw(3)).labels(&[]);
        other.msgid = 123_456;
        other.thrid = 654_321;
        mb.spam.insert(0, other);
    }
    sync::run(&mut imap, &store).unwrap();

    let mut subjects: Vec<String> = list(&store, View::Spam)
        .into_iter()
        .map(|s| s.subject)
        .collect();
    subjects.sort();
    assert_eq!(subjects, ["Message 2", "Message 3"]);
}

#[test]
fn spam_moves_give_the_new_uids() {
    let fake = start(vec![personal(1)]);
    let spam_uid = fake.mailbox().add_spam(spam_raw(2));
    let msgid = fake.mailbox().spam[0].msgid;
    let mut imap = connect(&fake);

    let moved = imap.not_spam(&[msgid]).unwrap();

    let new_uid = fake.mailbox().messages.last().unwrap().uid;
    assert_ne!(new_uid, spam_uid);
    assert_eq!(moved, [(msgid, new_uid)]);
    let ham = fake.mailbox().get(1).unwrap().msgid;
    let reported = imap.report_spam(&[ham]).unwrap();
    assert_eq!(reported, [(ham, fake.mailbox().spam.last().unwrap().uid)]);
}

#[test]
fn existing_drafts_fetched_once_after_upgrade() {
    let draft = |uid: u32| {
        FakeMessage::new(uid, raw(uid, "me@example.com", ""))
            .labels(&["\\Draft"])
            .flags(&["\\Draft", "\\Seen"])
    };
    let fake = start(vec![personal(1), draft(2), draft(3), personal(4)]);
    let (mut imap, store) = synced(&fake);
    // A v3 store: the same sync state, but no drafts and no `drafts_synced`.
    store.delete_msgids(&[5002, 5003]).unwrap();
    store.set_setting(sync::DRAFTS_SYNCED, "").unwrap();
    assert!(list(&store, View::Drafts).is_empty());
    fake.mailbox().commands.clear();

    sync::run(&mut imap, &store).unwrap();

    assert_eq!(list(&store, View::Drafts).len(), 2);
    assert_eq!(list(&store, View::Smart).len(), 2);
    let searched = |fake: &FakeImap| {
        fake.mailbox()
            .commands
            .iter()
            .any(|c| c.contains("X-GM-LABELS \"\\\\Draft\""))
    };
    assert!(searched(&fake));
    // The fetch only reads: the drafts on the server keep their flags and labels.
    assert!(
        !fake
            .mailbox()
            .commands
            .iter()
            .any(|c| c.starts_with("UID STORE") || c.contains("EXPUNGE"))
    );
    fake.mailbox().commands.clear();

    sync::run(&mut imap, &store).unwrap();

    assert!(!searched(&fake));
    assert_eq!(list(&store, View::Drafts).len(), 2);
}

#[test]
fn dropped_draft_does_not_come_back() {
    let draft = FakeMessage::new(2, raw(2, "me@example.com", ""))
        .labels(&["\\Draft"])
        .flags(&["\\Draft", "\\Seen"]);
    let fake = start(vec![personal(1), draft]);
    let (mut imap, store) = synced(&fake);
    assert_eq!(list(&store, View::Drafts).len(), 1);
    // The app replaced the draft while a sync had read it already: the next read brings it again.
    store.remove_draft(5002).unwrap();
    store.set_setting(sync::DRAFTS_SYNCED, "").unwrap();

    sync::run(&mut imap, &store).unwrap();

    assert!(list(&store, View::Drafts).is_empty());
}

/// The stored date of the message with `uid`, from the Smart Inbox.
fn date_of(store: &Store, uid: u32) -> i64 {
    let id = id_of_uid(store, uid);
    list(store, View::Smart)
        .into_iter()
        .find(|s| s.id == id)
        .unwrap()
        .date
}

/// The count of backfill fetches the fake server got.
fn backfills(fake: &FakeImap) -> usize {
    fake.mailbox()
        .commands
        .iter()
        .filter(|c| c.contains("(UID INTERNALDATE)"))
        .count()
}

/// The time Gmail received a message wins over its Date header, so a message with a Date header 3 hours ahead
/// sorts after a message received 30 minutes later.
#[test]
fn received_time_wins_over_date_header() {
    // Date headers: message 1 at 00:00:01, message 2 at 00:00:02.
    let mut ahead = personal(1);
    ahead.internaldate = Some("31-Dec-2023 21:00:01 +0000".into());
    let mut later = personal(2);
    later.internaldate = Some("31-Dec-2023 21:30:01 +0000".into());
    let fake = start(vec![ahead, later]);
    let (_imap, store) = synced(&fake);

    assert_eq!(date_of(&store, 1), 1_704_056_401);
    let order: Vec<MessageId> = list(&store, View::Smart).iter().map(|s| s.id).collect();
    assert_eq!(order, [id_of_uid(&store, 2), id_of_uid(&store, 1)]);
}

/// A message without INTERNALDATE keeps its Date header.
#[test]
fn missing_internaldate_uses_header() {
    let fake = start(vec![personal(1)]);
    let (_imap, store) = synced(&fake);
    assert_eq!(date_of(&store, 1), 1_704_067_201);
}

/// A store from before v7 gets the received times once. The second sync sends no backfill, and
/// the unread count stays.
#[test]
fn received_backfill_runs_once() {
    let fake = start(vec![personal(1), personal(2)]);
    let (mut imap, store) = synced(&fake);
    store.set_setting(sync::RECEIVED_DATES, "").unwrap();
    let unread = store.unread_inbox_threads(NOW).unwrap();
    let threads = list(&store, View::Smart).len();
    for m in &mut fake.mailbox().messages {
        m.internaldate = Some("31-Dec-2023 21:00:00 +0000".into());
    }

    // The new dates change the order, so the list loads again at once.
    assert!(sync::run(&mut imap, &store).unwrap().changed);
    assert_eq!(list(&store, View::Smart).len(), threads);
    assert_eq!(date_of(&store, 1), 1_704_056_400);
    assert_eq!(date_of(&store, 2), 1_704_056_400);
    assert_eq!(
        store.setting(sync::RECEIVED_DATES).unwrap().as_deref(),
        Some("1")
    );
    assert_eq!(backfills(&fake), 1);
    assert_eq!(store.unread_inbox_threads(NOW).unwrap(), unread);

    assert!(!sync::run(&mut imap, &store).unwrap().changed);
    assert_eq!(backfills(&fake), 1);
}

/// The backfill asks for 1,000 UIDs at most per fetch, so a store with gaps between its UIDs sends no over-long
/// command line.
#[test]
fn backfill_fetches_in_chunks() {
    // A first sync stores 1,000 at most, so the 1,001st comes as new mail.
    let fake = start((1..=1000).map(|n| personal(n * 2)).collect());
    let (mut imap, store) = synced(&fake);
    store.set_setting(sync::RECEIVED_DATES, "").unwrap();
    fake.mailbox().add(raw(2002, "person2002@example.com", ""));

    sync::run(&mut imap, &store).unwrap();
    assert_eq!(store.uids().unwrap().len(), 1001);
    assert_eq!(backfills(&fake), 2);
    assert_eq!(
        store.setting(sync::RECEIVED_DATES).unwrap().as_deref(),
        Some("1")
    );
}

/// A connection lost during the backfill does not fail the sync. The report still lists the new mail, so its
/// notification shows, and the next sync tries the backfill again.
#[test]
fn backfill_drop_keeps_new_mail() {
    let fake = start(vec![personal(1)]);
    let (mut imap, store) = synced(&fake);
    store.set_setting(sync::RECEIVED_DATES, "").unwrap();
    let uid = fake.mailbox().add(raw(2, "person2@example.com", ""));
    let msgid = fake.mailbox().get(uid).unwrap().msgid;
    fake.mailbox().drop_internaldate = true;

    let report = sync::run(&mut imap, &store).unwrap();
    assert!(report.new_mail.contains(&msgid), "{:?}", report.new_mail);
    assert!(report.changed);
    assert_ne!(
        store.setting(sync::RECEIVED_DATES).unwrap().as_deref(),
        Some("1")
    );
}

/// UIDs that the store does not have stay out of the store.
#[test]
fn backfill_skips_unknown_uids() {
    let store = Store::open_in_memory().unwrap();
    assert_eq!(store.set_received_dates(&[(77, 1)]).unwrap(), 0);
    assert!(all_ids(&store).is_empty());
}

/// A refused backfill leaves the setting unset and the sync ends; the next sync backfills.
#[test]
fn backfill_failure_retries_next_sync() {
    let fake = start(vec![personal(1)]);
    let (mut imap, store) = synced(&fake);
    store.set_setting(sync::RECEIVED_DATES, "").unwrap();
    fake.mailbox().messages[0].internaldate = Some("31-Dec-2023 21:00:00 +0000".into());
    fake.mailbox().fail_internaldate = true;

    sync::run(&mut imap, &store).unwrap();
    assert_ne!(
        store.setting(sync::RECEIVED_DATES).unwrap().as_deref(),
        Some("1")
    );
    assert_eq!(date_of(&store, 1), 1_704_067_201);

    fake.mailbox().fail_internaldate = false;
    sync::run(&mut imap, &store).unwrap();
    assert_eq!(date_of(&store, 1), 1_704_056_400);
}

/// The once-per-version pass of version 3 stores the snippet without the preheader filler, then sets the version.
/// A second run changes nothing.
#[test]
fn categorizer_v3_refreshes_snippets() {
    let store = Store::open_in_memory().unwrap();
    let raw = include_bytes!("fixtures/preheader_filler.eml").to_vec();
    store
        .upsert_message(&StoredMessage {
            gm_msgid: 7001,
            gm_thrid: 7001,
            uid: 1,
            labels: vec!["\\Inbox".into()],
            flags: vec![],
            date: 1,
            from_name: "Parcel Post".into(),
            from_address: "updates@parcel.example".into(),
            to: vec![],
            cc: vec![],
            subject: "Your package".into(),
            message_id_header: None,
            references: vec![],
            snippet: "Your package arrives today \u{034F}\u{200C} \u{034F}\u{200C}".into(),
            category: Category::Notification,
            has_attachments: false,
            raw: Some(raw),
        })
        .unwrap();
    store
        .set_setting(sync::CATEGORIZER_VERSION_KEY, "2")
        .unwrap();

    sync::recategorize(&store).unwrap();
    let snippet = || list(&store, View::Smart)[0].snippet.clone();
    assert_eq!(snippet(), "Your package arrives today Track it here");
    assert_eq!(
        store
            .setting(sync::CATEGORIZER_VERSION_KEY)
            .unwrap()
            .as_deref(),
        Some(sync::CATEGORIZER_VERSION)
    );

    store.set_snippet(id_of_uid(&store, 1), "kept").unwrap();
    assert_eq!(sync::recategorize(&store).unwrap(), 0);
    assert_eq!(snippet(), "kept");
}

/// A stored message of thread `thread` from `from`, with `raw`, for the reaction tests.
#[expect(
    clippy::too_many_arguments,
    reason = "one argument for each field that the reaction tests set"
)]
fn stored(
    msgid: u64,
    thread: u64,
    uid: u32,
    date: i64,
    from: &str,
    raw: &[u8],
    category: Category,
    seen: bool,
) -> StoredMessage {
    StoredMessage {
        gm_msgid: msgid,
        gm_thrid: thread,
        uid,
        labels: vec!["\\Inbox".into()],
        flags: if seen { vec!["\\Seen".into()] } else { vec![] },
        date,
        from_name: from.into(),
        from_address: from.into(),
        to: vec![],
        cc: vec![],
        subject: "Lunch".into(),
        message_id_header: None,
        references: vec![],
        snippet: format!("snippet {msgid}"),
        category,
        has_attachments: false,
        raw: Some(raw.to_vec()),
    }
}

/// Outlook reactions: the pass of version 5 marks a stored Outlook reaction mail, so the list folds it.
#[test]
fn categorizer_v5_marks_old_outlook_reactions() {
    let store = Store::open_in_memory().unwrap();
    let reaction = include_bytes!("fixtures/categorize/outlook_reaction.eml");
    let parent =
        b"From: me@example.com\r\nMessage-ID: <original-1@example.com>\r\nSubject: Project update\r\n\r\nHi\r\n";
    store
        .upsert_message(&stored(
            1,
            50,
            1,
            100,
            "me@example.com",
            parent,
            Category::Personal,
            true,
        ))
        .unwrap();
    store
        .upsert_message(&stored(
            2,
            50,
            2,
            160,
            "pat@example.org",
            reaction,
            Category::Personal,
            false,
        ))
        .unwrap();
    store
        .set_setting(sync::CATEGORIZER_VERSION_KEY, "4")
        .unwrap();

    assert_eq!(sync::recategorize(&store).unwrap(), 1);
    let rows = list(&store, View::Smart);
    assert_eq!(rows.len(), 1);
    assert_eq!((rows[0].date, rows[0].thread_count), (100, 1));
    assert!(store.new_mail(&[2], 1_000).unwrap().is_empty());
}

/// The pass of version 4 marks stored reactions, and lists fold them into their message: the row keeps the
/// parent's snippet and date, the count leaves them out, and an unread reaction does not make the thread unread.
#[test]
fn categorizer_v4_marks_old_reactions_and_lists_fold_them() {
    let store = Store::open_in_memory().unwrap();
    let reaction = include_bytes!("fixtures/reaction.eml");
    let parent =
        b"From: me@example.com\r\nMessage-ID: <parent@example.com>\r\nSubject: Lunch\r\n\r\nHi\r\n";
    store
        .upsert_message(&stored(
            1,
            50,
            1,
            100,
            "me@example.com",
            parent,
            Category::Personal,
            true,
        ))
        .unwrap();
    store
        .upsert_message(&stored(
            2,
            50,
            2,
            160,
            "ana@example.org",
            reaction,
            Category::Personal,
            false,
        ))
        .unwrap();
    store
        .set_setting(sync::CATEGORIZER_VERSION_KEY, "3")
        .unwrap();

    assert_eq!(sync::recategorize(&store).unwrap(), 1);
    let rows = list(&store, View::Smart);
    assert_eq!(rows.len(), 1);
    assert_eq!(rows[0].snippet, "Hi");
    assert_eq!(rows[0].date, 100);
    assert_eq!(rows[0].thread_count, 1);
    assert!(!rows[0].unread);
    assert!(store.unread_inbox_threads(1_000).unwrap().is_empty());
    assert!(store.new_mail(&[2], 1_000).unwrap().is_empty());
    // The sender card of Ana takes no category from her reaction.
    store
        .upsert_message(&stored(
            3,
            60,
            3,
            90,
            "ana@example.org",
            parent,
            Category::Newsletter,
            true,
        ))
        .unwrap();
    assert_eq!(
        store.sender_card("ana@example.org").unwrap().category,
        Category::Newsletter
    );
}

/// A reaction with no stored body stays a reaction when the rules run again.
#[test]
fn recategorize_keeps_reaction_without_body() {
    let store = Store::open_in_memory().unwrap();
    store
        .upsert_message(&StoredMessage {
            raw: None,
            ..stored(
                2,
                50,
                2,
                160,
                "ana@example.org",
                b"",
                Category::Reaction,
                false,
            )
        })
        .unwrap();
    store
        .set_setting(sync::CATEGORIZER_VERSION_KEY, "3")
        .unwrap();
    sync::recategorize(&store).unwrap();
    // A reaction alone lists as its thread's row.
    assert_eq!(list(&store, View::Smart)[0].category, Category::Reaction);
}

/// A thread of only a reaction still lists, as mail.
#[test]
fn reaction_only_thread_lists() {
    let store = Store::open_in_memory().unwrap();
    let reaction = include_bytes!("fixtures/reaction.eml");
    store
        .upsert_message(&stored(
            2,
            50,
            2,
            160,
            "ana@example.org",
            reaction,
            Category::Reaction,
            false,
        ))
        .unwrap();
    let rows = list(&store, View::Smart);
    assert_eq!(rows.len(), 1);
    assert_eq!(rows[0].thread_count, 1);
}

/// A sync keeps the local labels of a message whose change waits; after the change went, it takes the
/// server's state again, also a change made elsewhere.
#[test]
fn sync_keeps_local_labels_of_a_waiting_change() {
    let fake = start(vec![personal(1)]);
    let (mut imap, store) = synced(&fake);
    let id = id_of_uid(&store, 1);
    // Archived on the server (as the earlier change did), and undone locally with a change that waits.
    fake.mailbox().set_labels(1, &[]);
    sync::apply_store(&store, &[id], Action::MoveToInbox).unwrap();
    let pending = store
        .push_pending(&[1], Action::MoveToInbox.as_str(), None, i64::MAX)
        .unwrap();
    sync::run(&mut imap, &store).unwrap();
    assert_eq!(list(&store, View::Smart).len(), 1);

    // sync_heals_after_waiting_change_sent
    sync::apply_server(&mut imap, &[1], Action::MoveToInbox).unwrap();
    store.delete_pending(pending).unwrap();
    fake.mailbox().set_flags(1, &["\\Flagged"]);
    sync::run(&mut imap, &store).unwrap();
    let row = &list(&store, View::Smart)[0];
    assert!(row.pinned, "{row:?}");
}

#[test]
fn sync_keeps_local_flags_of_a_waiting_change() {
    let fake = start(vec![personal(1)]);
    let (mut imap, store) = synced(&fake);
    let id = id_of_uid(&store, 1);
    fake.mailbox().set_flags(1, &[]);
    sync::apply_store(&store, &[id], Action::MarkRead).unwrap();
    store
        .push_pending(&[1], Action::MarkRead.as_str(), None, i64::MAX)
        .unwrap();
    sync::run(&mut imap, &store).unwrap();
    assert!(!list(&store, View::Smart)[0].unread);
}
