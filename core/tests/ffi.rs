//! The C ABI, called the way the app calls it.

mod support;

use mail_core::ffi::{mail_call, mail_close, mail_free, mail_open};
use mail_core::model::{Category, View};
use mail_core::store::{Store, StoredMessage};
use serde_json::{Value, json};
use std::collections::BTreeMap;
use std::ffi::{CStr, CString, c_char};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicU32, Ordering};
use std::sync::{Mutex, MutexGuard};
use std::time::{Duration, Instant};
use support::fake_imap::{FakeImap, FakeMailbox, FakeMessage};
use support::fake_smtp::{FakeSmtp, PASSWORD as SMTP_PASSWORD};

/// The core is one global instance, so the tests run one at a time.
static SERIAL: Mutex<()> = Mutex::new(());
static EVENTS: Mutex<Vec<Value>> = Mutex::new(Vec::new());

extern "C" fn on_event(event: *const c_char) {
    let text = unsafe { CStr::from_ptr(event) }.to_str().unwrap();
    events().push(serde_json::from_str(text).unwrap());
}

/// Locks the events. A failed test can poison the lock, and the next test must still run.
fn events() -> MutexGuard<'static, Vec<Value>> {
    EVENTS
        .lock()
        .unwrap_or_else(std::sync::PoisonError::into_inner)
}

fn serial() -> MutexGuard<'static, ()> {
    let guard = SERIAL
        .lock()
        .unwrap_or_else(std::sync::PoisonError::into_inner);
    mail_close();
    events().clear();
    guard
}

/// A test data folder. Drop closes the core, then deletes the folder.
struct TempDir(PathBuf);

impl std::ops::Deref for TempDir {
    type Target = Path;

    fn deref(&self) -> &Path {
        &self.0
    }
}

impl Drop for TempDir {
    fn drop(&mut self) {
        mail_close();
        let _ = std::fs::remove_dir_all(&self.0);
    }
}

fn temp_dir() -> TempDir {
    static NEXT: AtomicU32 = AtomicU32::new(0);
    let dir = std::env::temp_dir().join(format!(
        "mail-ffi-{}-{}-{}",
        std::process::id(),
        // Windows reuses process ids. The start time keeps the folder of each run apart.
        std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .unwrap()
            .as_nanos(),
        NEXT.fetch_add(1, Ordering::Relaxed)
    ));
    std::fs::create_dir_all(&dir).unwrap();
    TempDir(dir)
}

fn open(config: Value) -> i32 {
    let config = CString::new(config.to_string()).unwrap();
    unsafe { mail_open(config.as_ptr(), Some(on_event)) }
}

fn open_offline() -> TempDir {
    let dir = temp_dir();
    let code = open(json!({"data_dir": &*dir, "offline": true, "credentials": "memory"}));
    assert_eq!(code, 0);
    dir
}

fn open_online(fake: &FakeImap) -> TempDir {
    open_online_every(fake, 60)
}

/// Google and photo endpoints that refuse every connection, so an online test never reaches the internet.
fn no_google() -> Value {
    let closed = "http://127.0.0.1:1";
    json!({
        "auth": closed, "token": closed, "userinfo": closed, "people": closed,
        "dns": closed, "gravatar": closed, "icons": closed, "revoke": closed,
    })
}

fn open_online_every(fake: &FakeImap, sync_interval_secs: u64) -> TempDir {
    open_online_with(fake, sync_interval_secs, TEST_DELAY_MS)
}

/// Time that a server change waits for its undo in most tests. Short, so the tests run fast.
const TEST_DELAY_MS: u64 = 200;

fn open_online_with(fake: &FakeImap, sync_interval_secs: u64, undo_delay_ms: u64) -> TempDir {
    let dir = temp_dir();
    let code = open(json!({
        "undo_delay_ms": undo_delay_ms,
        "sync_interval_secs": sync_interval_secs,
        "data_dir": &*dir,
        "offline": false,
        "google": no_google(),
        "credentials": "memory",
        "idle": false,
        "imap": {"host": "127.0.0.1", "port": fake.port, "tls": false},
        "smtp": {"host": "127.0.0.1", "port": 1, "tls": false},
    }));
    assert_eq!(code, 0);
    dir
}

fn call_raw(request: &[u8]) -> Value {
    let request = CString::new(request).unwrap();
    let reply = unsafe { mail_call(request.as_ptr()) };
    assert!(!reply.is_null());
    let text = unsafe { CStr::from_ptr(reply) }
        .to_str()
        .unwrap()
        .to_owned();
    unsafe { mail_free(reply) };
    serde_json::from_str(&text).unwrap()
}

fn call(request: Value) -> Value {
    call_raw(request.to_string().as_bytes())
}

fn ok(request: Value) -> Value {
    let reply = call(request);
    assert!(reply.get("error").is_none(), "{reply}");
    reply["ok"].clone()
}

fn error_kind(reply: &Value) -> &str {
    reply["error"]["kind"]
        .as_str()
        .unwrap_or_else(|| panic!("no error: {reply}"))
}

fn wait_for(what: &str, mut done: impl FnMut() -> bool) {
    let start = Instant::now();
    while !done() {
        assert!(
            start.elapsed() < Duration::from_secs(15),
            "timeout: {what}; events: {:?}",
            events()
        );
        std::thread::sleep(Duration::from_millis(20));
    }
}

fn has_event(wanted: &Value) -> bool {
    events().iter().any(|e| {
        wanted
            .as_object()
            .unwrap()
            .iter()
            .all(|(k, v)| e.get(k) == Some(v))
    })
}

fn items(view: Value) -> Vec<Value> {
    ok(json!({"op": "list", "view": view}))["items"]
        .as_array()
        .unwrap()
        .clone()
}

fn raw(n: u32, from: &str, subject: &str) -> Vec<u8> {
    format!(
        "From: Sender {n} <{from}>\r\nTo: me@example.com\r\nSubject: {subject}\r\n\
         Date: Mon, 01 Jan 2024 10:00:{n:02} +0000\r\nMessage-ID: <m{n}@example.com>\r\n\
         Content-Type: text/plain\r\n\r\nBody of message {n}\r\n"
    )
    .into_bytes()
}

fn signed_in(messages: Vec<FakeMessage>) -> (FakeImap, TempDir) {
    signed_in_with(messages, TEST_DELAY_MS)
}

/// Signs in with a server change delay of `undo_delay_ms`.
fn signed_in_with(messages: Vec<FakeMessage>, undo_delay_ms: u64) -> (FakeImap, TempDir) {
    let fake = FakeImap::start(FakeMailbox::new(messages));
    let dir = open_online_with(&fake, 60, undo_delay_ms);
    let reply = ok(
        json!({"op": "sign_in", "email": "me@example.com", "app_password": "abcd efgh ijkl mnop"}),
    );
    assert_eq!(reply, json!({"account": 1, "email": "me@example.com"}));
    wait_for("first sync", || has_event(&json!({"event": "changed"})));
    (fake, dir)
}

#[cfg(feature = "test-fixtures")]
fn seeded() -> TempDir {
    let dir = open_offline();
    assert_eq!(ok(json!({"op": "debug_seed"})), Value::Null);
    dir
}

/// Draft content (late review M5): the seeded plain-text reply draft to Bob gives its text on his thread.
#[cfg(feature = "test-fixtures")]
#[test]
fn plain_draft_gives_its_text() {
    let _guard = serial();
    let _dir = seeded();
    let row = find(json!("smart"), "Contract review");
    let thread = ok(json!({"op": "thread", "account": 1, "thread_id": row["thread_id"]}));
    let drafts = thread["drafts"].as_array().unwrap();
    assert_eq!(drafts.len(), 1, "{thread}");
    assert_eq!(drafts[0]["text"], "I will read it tonight.", "{thread}");
}

fn find(view: Value, subject: &str) -> Value {
    items(view)
        .into_iter()
        .find(|s| s["subject"] == subject)
        .unwrap_or_else(|| panic!("no row {subject}"))
}

#[test]
fn call_before_open_is_error_json() {
    let _guard = serial();
    let reply = call(json!({"op": "accounts"}));
    assert_eq!(error_kind(&reply), "invalid");
    let reply = unsafe { mail_call(std::ptr::null()) };
    assert!(!reply.is_null());
    unsafe { mail_free(reply) };
}

#[test]
fn unknown_op_is_invalid_error() {
    let _guard = serial();
    let _dir = open_offline();
    let reply = call(json!({"op": "fly"}));
    assert_eq!(error_kind(&reply), "invalid");
}

#[test]
fn malformed_json_is_invalid_error() {
    let _guard = serial();
    let _dir = open_offline();
    assert_eq!(error_kind(&call_raw(b"{not json")), "invalid");
    assert_eq!(error_kind(&call_raw(b"{\"op\": \"list\"}")), "invalid");
    assert_eq!(error_kind(&call_raw(b"\xff\xfe")), "invalid");
    assert_eq!(unsafe { mail_open(std::ptr::null(), None) }, -1);
}

#[test]
fn nul_in_strings_does_not_break_replies() {
    let _guard = serial();
    let _dir = open_offline();
    let reply = ok(json!({"op": "list", "view": {"search": "a\u{0}b"}}));
    assert_eq!(reply["items"], json!([]));
}

#[test]
fn offline_sign_in_stores_account_without_network() {
    let _guard = serial();
    let _dir = open_offline();
    assert_eq!(ok(json!({"op": "accounts"})), json!({"accounts": []}));
    let reply = ok(
        json!({"op": "sign_in", "email": " me@example.com ", "app_password": "abcd efgh ijkl mnop"}),
    );
    assert_eq!(reply, json!({"account": 1, "email": "me@example.com"}));
    assert_eq!(
        ok(json!({"op": "accounts"})),
        json!({"accounts": [{"account": 1, "email": "me@example.com", "status": "idle", "color": 0, "photo": null, "contacts": "off", "auth": "password", "state": "ok"}]})
    );
    assert_eq!(ok(json!({"op": "sync_now"})), Value::Null);
}

#[cfg(feature = "test-fixtures")]
#[test]
fn panic_in_op_is_caught() {
    let _guard = serial();
    let _dir = open_offline();
    assert_eq!(error_kind(&call(json!({"op": "debug_panic"}))), "invalid");
    assert_eq!(ok(json!({"op": "accounts"})), json!({"accounts": []}));
}

#[cfg(feature = "test-fixtures")]
#[test]
fn seeded_smart_list_has_all_sections() {
    let _guard = serial();
    let _dir = seeded();
    let reply = ok(json!({"op": "list", "view": "smart"}));
    let sections: Vec<&str> = reply["items"]
        .as_array()
        .unwrap()
        .iter()
        .map(|s| s["section"].as_str().unwrap())
        .collect();
    let mut order = sections.clone();
    order.dedup();
    assert_eq!(
        order,
        [
            "pinned",
            "priority",
            "people",
            "notifications",
            "newsletters"
        ]
    );
    assert_eq!(reply["new_senders"], 1);
    assert_eq!(items(json!("new_senders")).len(), 1);
    assert_eq!(items(json!("snoozed")).len(), 1);
    assert_eq!(items(json!("sent")).len(), 1);
    assert_eq!(
        ok(json!({"op": "settings"})),
        json!({"gatekeeper": true, "view_mode": "split", "command_use": {}, "list_width": 362, "run_in_background": true, "start_with_windows": false, "show_tray_icon": true, "notifications": true, "dark_mail": true, "copy_codes": true, "minimize_old_emails": true, "undo_send_secs": 5, "default_from": "last_used", "last_from": "", "reaction_counts": {}})
    );
    assert_eq!(
        ok(json!({"op": "accounts"})),
        json!({"accounts": [
            {"account": 1, "email": "me@example.com", "status": "idle", "color": 0, "photo": null, "contacts": "off", "auth": "password", "state": "ok"},
            {"account": 2, "email": "work@example.com", "status": "idle", "color": 1, "photo": null, "contacts": "off", "auth": "password", "state": "ok"},
        ]})
    );

    assert!(items(json!("done")).is_empty());
    assert_eq!(
        ok(json!({"op": "labels"})),
        json!({"labels": [
            {"name": "Blocked", "count": 1},
            {"name": "Work/Clients", "count": 2},
        ]})
    );

    let total: u64 = [
        json!("smart"),
        json!("new_senders"),
        json!("snoozed"),
        json!("done"),
        json!("trash"),
        json!({"label": "Blocked"}),
        json!({"label": "Work/Clients"}),
    ]
    .into_iter()
    .flat_map(items)
    .map(|s| s["thread_count"].as_u64().unwrap())
    .sum();
    // 14 messages of account 1 and 3 of account 2.
    assert_eq!(total, 17);
    assert_eq!(sections.len() + 2, 11);
}

#[cfg(feature = "test-fixtures")]
#[test]
fn seeded_thread_lists_messages_and_attachments() {
    let _guard = serial();
    let _dir = seeded();
    let row = find(json!({"search": "Quarterly report"}), "Quarterly report");
    let reply = ok(json!({"op": "thread", "account": 1, "thread_id": row["thread_id"]}));
    let messages = reply["messages"].as_array().unwrap();
    assert_eq!(messages.len(), 1);
    assert_eq!(messages[0]["unread"], true);
    assert_eq!(messages[0]["snippet"], "The report is attached.");
    assert_eq!(messages[0]["text"], "The report is attached.");
    assert_eq!(
        messages[0]["attachments"],
        json!([{"account": 1, "index": 0, "name": "report.pdf", "size": 9, "mime": "application/pdf"}])
    );
    let row = find(json!({"search": "Quarterly report"}), "Quarterly report");
    assert_eq!(row["unread"], false);

    let out = temp_dir();
    let path = out.join("saved.pdf");
    ok(
        json!({"op": "save_attachment", "account": 1, "id": messages[0]["id"], "index": 0, "path": path}),
    );
    assert_eq!(std::fs::read(&path).unwrap(), b"%PDF-1.4\n");
    // The Mark of the Web is an NTFS stream. Other file systems do not keep it.
    let mut zone = path.into_os_string();
    zone.push(":Zone.Identifier");
    if let Ok(text) = std::fs::read_to_string(&zone) {
        assert_eq!(text, "[ZoneTransfer]\r\nZoneId=3\r\n");
    } else {
        eprintln!("the temp folder keeps no alternate data streams");
    }

    let draft =
        ok(json!({"op": "compose", "account": 1, "kind": "reply", "id": messages[0]["id"]}));
    assert_eq!(draft["subject"], "Re: Quarterly report");
    assert_eq!(draft["to"], json!(["dave@example.com"]));
    assert_eq!(draft["attachments"], json!([]));
    assert_eq!(draft["body"], "");
    assert!(draft["quote"].as_str().unwrap().contains(" wrote:\n> "));
    let draft =
        ok(json!({"op": "compose", "account": 1, "kind": "forward", "id": messages[0]["id"]}));
    assert_eq!(draft["attachments"][0]["name"], "report.pdf");
}

#[cfg(feature = "test-fixtures")]
#[test]
fn render_open_tile_hit_roundtrip() {
    let _guard = serial();
    let _dir = seeded();
    let row = find(json!({"search": "Contract review"}), "Contract review");
    let open = ok(
        json!({"op": "render_open", "account": 1, "id": row["id"], "width": 400, "scale": 1.0, "show_images": false}),
    );
    let doc = open["doc"].as_u64().unwrap();
    let height = open["height"].as_u64().unwrap() as u32;
    assert!(height > 50, "{open}");
    assert_eq!(open["has_remote_images"], false);
    // The table of Bob is 900 px wide. It keeps its size and scrolls sideways, as a web page.
    assert_eq!(open["width"], 900.0, "{open}");

    let tile_height = height.min(256);
    let mut bgra = vec![0u8; 900 * tile_height as usize * 4];
    let code = unsafe {
        mail_core::ffi::mail_render_tile(doc, 0, tile_height, bgra.as_mut_ptr(), bgra.len())
    };
    assert_eq!(code, 0);
    // Bob's mail has no background of its own: the tiles are transparent around dark text.
    assert!(bgra.chunks(4).any(|px| px[3] > 128 && px[0] < 200));
    let code =
        unsafe { mail_core::ffi::mail_render_tile(doc, 0, tile_height, bgra.as_mut_ptr(), 12) };
    assert!(code < 0);

    // At full size, (20, 5) is in the link text.
    let hit = ok(json!({"op": "render_hit", "doc": doc, "x": 20, "y": 5}));
    assert_eq!(hit, json!({"href": "https://example.com/", "text": true}));
    // No image under the link text, so Copy image has nothing to give.
    let image = ok(json!({"op": "render_image", "doc": doc, "x": 20, "y": 5}));
    assert_eq!(image, Value::Null);
    let all = ok(json!({"op": "render_select", "doc": doc, "mode": "all"}));
    assert_eq!(all["has_selection"], true, "{all}");
    assert!(!all["rects"].as_array().unwrap().is_empty(), "{all}");
    let text = ok(json!({"op": "render_selection_text", "doc": doc}));
    assert!(
        text["text"]
            .as_str()
            .unwrap()
            .starts_with("Open the contract"),
        "{text}"
    );
    assert_eq!(
        text["text"].as_str().unwrap().matches("$1,200").count(),
        1,
        "{text}"
    );
    assert!(
        text["text"].as_str().unwrap().ends_with("Thanks, Bob"),
        "{text}"
    );
    let none = ok(json!({"op": "render_select", "doc": doc, "mode": "clear"}));
    assert_eq!(none, json!({"rects": [], "has_selection": false}));

    let news = find(json!({"search": "This week in tech"}), "This week in tech");
    let open = ok(
        json!({"op": "render_open", "account": 1, "id": news["id"], "width": 400, "scale": 1.0, "show_images": false}),
    );
    assert_eq!(open["has_remote_images"], true, "{open}");
    assert_eq!(
        ok(json!({"op": "render_close", "doc": open["doc"]})),
        Value::Null
    );
    let thread = ok(json!({"op": "thread", "account": 1, "thread_id": news["thread_id"]}));
    assert!(
        thread["messages"][0]["snippet"]
            .as_str()
            .is_some_and(|s| s.starts_with("The top stories of the week.")),
        "{thread}"
    );
    // HTML mail has no plain text for the reader. The canvas draws it.
    assert_eq!(thread["messages"][0]["text"], Value::Null, "{thread}");
    let resized = ok(json!({"op": "render_resize", "doc": doc, "width": 1000, "scale": 1.0}));
    assert_eq!(resized["width"], 1000.0, "{resized}");
    let resized = ok(json!({"op": "render_resize", "doc": doc, "width": 200, "scale": 1.0}));
    assert!(resized["height"].as_u64().unwrap() >= height as u64);
    // The 900 px table keeps its size in a narrow view too.
    assert_eq!(resized["width"], 900.0, "{resized}");
    // Light colors by default. Mail with no background of its own has empty paper: the app picks what goes under
    // the transparent tiles. Dark colors change only the colors, not the size.
    assert_eq!((&open["paper"], &open["dark"]), (&json!(""), &json!(false)));
    assert_eq!(open["already_dark"], false);
    let dark = ok(json!({"op": "render_set_dark", "doc": doc, "dark": true}));
    assert_eq!(dark, json!({"paper": "", "dark": true}));
    let dark = ok(json!({"op": "render_set_dark", "doc": doc, "dark": false}));
    assert_eq!(dark, json!({"paper": "", "dark": false}));
    let open = ok(
        json!({"op": "render_open", "account": 1, "id": row["id"], "width": 400, "scale": 1.0, "show_images": false, "dark": true}),
    );
    assert_eq!((&open["paper"], &open["dark"]), (&json!(""), &json!(true)));
    ok(json!({"op": "render_close", "doc": open["doc"]}));

    assert_eq!(ok(json!({"op": "render_close", "doc": doc})), Value::Null);
    let code = unsafe {
        mail_core::ffi::mail_render_tile(doc, 0, tile_height, bgra.as_mut_ptr(), bgra.len())
    };
    assert!(code < 0);
    assert_eq!(
        error_kind(&call(
            json!({"op": "render_hit", "doc": doc, "x": 1, "y": 1})
        )),
        "not_found"
    );
}

#[cfg(feature = "test-fixtures")]
#[test]
fn archive_updates_list_at_once_and_trash_is_read_only() {
    let _guard = serial();
    let _dir = seeded();
    let row = find(json!("smart"), "Re: Lunch plans");
    ok(json!({"op": "action", "account": 1, "action": "archive", "ids": [row["id"]]}));
    assert!(has_event(&json!({"event": "changed"})));
    assert!(
        items(json!("smart"))
            .iter()
            .all(|s| s["subject"] != "Re: Lunch plans")
    );
    let done = find(json!("done"), "Re: Lunch plans");
    assert_eq!(done["thread_count"], 2);

    ok(json!({"op": "action", "account": 1, "action": "trash", "ids": [row["id"]]}));
    let reply =
        call(json!({"op": "action", "account": 1, "action": "move_to_inbox", "ids": [row["id"]]}));
    assert_eq!(error_kind(&reply), "invalid");
    assert_eq!(
        reply["error"]["message"],
        "Mail in Trash can't be changed here"
    );

    let reply = call(json!({"op": "action", "account": 1, "action": "snooze", "ids": [row["id"]]}));
    assert_eq!(error_kind(&reply), "invalid");
}

#[cfg(feature = "test-fixtures")]
#[test]
fn accept_moves_new_sender_into_inbox_and_settings_toggle() {
    let _guard = serial();
    let _dir = seeded();
    let row = items(json!("new_senders")).remove(0);
    ok(json!({"op": "sender", "account": 1, "action": "accept", "address": row["from_address"]}));
    assert!(items(json!("new_senders")).is_empty());
    assert!(items(json!("smart")).iter().any(|s| s["id"] == row["id"]));

    ok(
        json!({"op": "sender", "account": 1, "action": "set_category", "address": row["from_address"], "category": "newsletter"}),
    );
    let moved = items(json!("smart"))
        .into_iter()
        .find(|s| s["id"] == row["id"])
        .unwrap();
    assert_eq!(moved["section"], "newsletters");

    assert_eq!(
        ok(json!({"op": "settings", "gatekeeper": false})),
        json!({"gatekeeper": false, "view_mode": "split", "command_use": {}, "list_width": 362, "run_in_background": true, "start_with_windows": false, "show_tray_icon": true, "notifications": true, "dark_mail": true, "copy_codes": true, "minimize_old_emails": true, "undo_send_secs": 5, "default_from": "last_used", "last_from": "", "reaction_counts": {}})
    );
    assert_eq!(ok(json!({"op": "list", "view": "smart"}))["new_senders"], 0);
}

#[cfg(feature = "test-fixtures")]
#[test]
fn sign_out_deletes_account_and_store() {
    let _guard = serial();
    let _dir = seeded();
    assert_eq!(ok(json!({"op": "sign_out", "account": 1})), Value::Null);
    assert_eq!(ok(json!({"op": "sign_out", "account": 2})), Value::Null);
    assert_eq!(ok(json!({"op": "accounts"})), json!({"accounts": []}));
    assert!(items(json!("smart")).is_empty());
    assert!(items(json!("sent")).is_empty());
}

#[test]
fn sign_in_against_fake_imap_then_list() {
    let _guard = serial();
    let (_fake, _dir) = signed_in(vec![
        FakeMessage::new(1, raw(1, "ann@example.com", "Hello")),
        FakeMessage::new(2, raw(2, "bob@example.com", "Plans")),
    ]);
    assert_eq!(items(json!("smart")).len(), 2);
    assert_eq!(
        ok(json!({"op": "accounts"}))["accounts"][0]["email"],
        "me@example.com"
    );
    assert!(has_event(&json!({"event": "sync_status", "state": "idle"})));
}

#[test]
fn labels_op_and_label_view_over_ffi() {
    let _guard = serial();
    let (_fake, _dir) = signed_in(vec![
        FakeMessage::new(1, raw(1, "ann@example.com", "Filtered")).labels(&["Blocked"]),
        FakeMessage::new(2, raw(2, "bob@example.com", "Client mail")).labels(&[
            "Work/Clients",
            "Caf&AOk-",
            "\\Important",
        ]),
        FakeMessage::new(3, raw(3, "cat@example.com", "Archived")).labels(&["[Imap]/Archive"]),
        FakeMessage::new(4, raw(4, "dan@example.com", "Inbox")),
    ]);

    assert_eq!(
        ok(json!({"op": "labels"})),
        json!({"labels": [
            {"name": "Blocked", "count": 1},
            {"name": "Café", "count": 1},
            {"name": "Work/Clients", "count": 1},
        ]})
    );
    let blocked = items(json!({"label": "Blocked"}));
    assert_eq!(blocked.len(), 1);
    assert_eq!(blocked[0]["subject"], "Filtered");
    assert_eq!(
        items(json!({"label": "Work/Clients"}))[0]["subject"],
        "Client mail"
    );
    assert_eq!(items(json!({"label": "Café"})).len(), 1);
    let done: Vec<Value> = items(json!("done"))
        .into_iter()
        .map(|s| s["subject"].clone())
        .collect();
    assert_eq!(done, [json!("Archived")]);
}

#[test]
fn sign_in_with_wrong_password_is_auth_error() {
    let _guard = serial();
    let mut mailbox = FakeMailbox::new(vec![]);
    mailbox.fail_login = true;
    let fake = FakeImap::start(mailbox);
    let _dir = open_online(&fake);
    let reply = call(json!({"op": "sign_in", "email": "me@example.com", "app_password": "wrong"}));
    assert_eq!(error_kind(&reply), "auth");
    assert_eq!(ok(json!({"op": "accounts"})), json!({"accounts": []}));
}

#[test]
fn sync_error_emits_sync_status_event() {
    let _guard = serial();
    let (fake, _dir) = signed_in(vec![FakeMessage::new(
        1,
        raw(1, "ann@example.com", "Hello"),
    )]);
    fake.mailbox().refuse = Some(("UID SEARCH".into(), "[CANNOT] Search failed".into()));
    events().clear();
    ok(json!({"op": "sync_now"}));
    wait_for("error event", || {
        events()
            .iter()
            .any(|e| e["state"] == "error" && e["error"]["kind"].is_string())
    });
    assert_eq!(items(json!("smart")).len(), 1);

    // The next sync connects again and recovers.
    fake.mailbox().refuse = None;
    fake.mailbox().add(raw(2, "bob@example.com", "Plans"));
    events().clear();
    ok(json!({"op": "sync_now"}));
    wait_for("recovered", || items(json!("smart")).len() == 2);
}

#[test]
fn actions_reach_the_server() {
    let _guard = serial();
    let (fake, _dir) = signed_in(vec![
        FakeMessage::new(1, raw(1, "ann@example.com", "Hello")),
        FakeMessage::new(2, raw(2, "spam@example.com", "Buy")),
        FakeMessage::new(3, raw(3, "spam@example.com", "Buy more")),
    ]);
    let hello = find(json!("smart"), "Hello");
    ok(json!({"op": "action", "account": 1, "action": "archive", "ids": [hello["id"]]}));
    wait_for("archive on server", || {
        fake.mailbox().get(1).unwrap().labels.is_empty()
    });
}

/// Gives the sender row of `address` in the store of account 1 of `dir`. The core can keep the store open.
fn sender_row(dir: &Path, address: &str) -> mail_core::store::SenderRow {
    Store::open(&dir.join("accounts").join("1").join("mail.db"))
        .unwrap()
        .sender(address)
        .unwrap()
}

#[test]
fn block_does_not_archive() {
    let _guard = serial();
    let (fake, dir) = signed_in(vec![
        FakeMessage::new(1, raw(1, "ann@example.com", "Hello")),
        FakeMessage::new(2, raw(2, "spam@example.com", "Buy")),
    ]);
    let before = items(json!("smart"));
    let moves = server_commands(&fake, "UID MOVE");
    let stores = server_commands(&fake, "UID STORE");

    let token = undo_token(&ok(
        json!({"op": "sender", "account": 1, "action": "block", "address": "Spam@Example.com"}),
    ));
    // The blocked mail leaves the Smart Inbox; Gmail keeps it where it is.
    let kept: Vec<Value> = before
        .iter()
        .filter(|row| row["from_address"] != "spam@example.com")
        .cloned()
        .collect();
    assert_eq!(kept.len(), before.len() - 1);
    assert_eq!(items(json!("smart")), kept);
    assert!(sender_row(&dir, "spam@example.com").blocked);
    let pending = Store::open(&dir.join("accounts").join("1").join("mail.db"))
        .unwrap()
        .first_pending(i64::MAX)
        .unwrap();
    assert!(pending.is_none(), "{pending:?}");

    std::thread::sleep(Duration::from_millis(TEST_DELAY_MS * 3));
    sync_and_wait();
    assert_eq!(items(json!("smart")), kept);
    assert_eq!(fake.mailbox().get(2).unwrap().labels, ["\\Inbox"]);
    assert_eq!(server_commands(&fake, "UID MOVE"), moves);
    assert_eq!(server_commands(&fake, "UID STORE"), stores);

    ok(json!({"op": "undo", "token": token}));
    assert!(!sender_row(&dir, "spam@example.com").blocked);
    assert_eq!(items(json!("smart")), before);
}

#[test]
fn pending_archive_from_still_runs() {
    let _guard = serial();
    let (fake, dir) = signed_in(vec![
        FakeMessage::new(1, raw(1, "ann@example.com", "Hello")),
        FakeMessage::new(2, raw(2, "spam@example.com", "Buy")),
    ]);
    mail_close();
    // A v3 Block left its server change in the queue.
    let store = Store::open(&dir.join("accounts").join("1").join("mail.db")).unwrap();
    store
        .push_pending(&[], "archive_from", Some("spam@example.com"), 0)
        .unwrap();
    drop(store);

    let code = open(json!({
        "data_dir": &*dir,
        "offline": false,
        "google": no_google(),
        "credentials": "memory",
        "idle": false,
        "imap": {"host": "127.0.0.1", "port": fake.port, "tls": false},
    }));
    assert_eq!(code, 0);
    ok(json!({"op": "sign_in", "email": "me@example.com", "app_password": "abcdabcdabcdabcd"}));

    wait_for("archive from sender on server", || {
        fake.mailbox().get(2).unwrap().labels.is_empty()
    });
    assert_eq!(fake.mailbox().get(1).unwrap().labels, ["\\Inbox"]);
}

#[test]
fn thread_marks_read_on_server() {
    let _guard = serial();
    let (fake, _dir) = signed_in(vec![FakeMessage::new(
        1,
        raw(1, "ann@example.com", "Hello"),
    )]);
    let row = find(json!("smart"), "Hello");
    let reply = ok(json!({"op": "thread", "account": 1, "thread_id": row["thread_id"]}));
    assert_eq!(reply["messages"][0]["unread"], true);
    assert_eq!(find(json!("smart"), "Hello")["unread"], false);
    wait_for("seen on server", || {
        fake.mailbox()
            .get(1)
            .unwrap()
            .flags
            .contains(&"\\Seen".to_string())
    });
}

/// Opens a stranger's mail as a Gatekeeper preview. Gives the fake server, the data folder and the row.
fn peeked_new_sender() -> (FakeImap, TempDir, Value) {
    let (fake, dir) = signed_in(vec![FakeMessage::new(
        1,
        raw(1, "ann@example.com", "Hello"),
    )]);
    ok(json!({"op": "settings", "gatekeeper": true}));
    fake.mailbox()
        .add(raw_2030(2, "new@example.com", "From a stranger"));
    sync_and_wait();
    let row = find(json!("new_senders"), "From a stranger");
    assert_eq!(row["unread"], true);
    let reply = ok(
        json!({"op": "thread", "account": 1, "thread_id": row["thread_id"], "id": row["id"], "peek": true}),
    );
    assert_eq!(reply["messages"][0]["subject"], "From a stranger");
    assert_eq!(reply["messages"][0]["images"], "block");
    (fake, dir, row)
}

#[test]
fn thread_peek_does_not_mark_read() {
    let _guard = serial();
    let (_fake, _dir, row) = peeked_new_sender();
    assert_eq!(
        find(json!("new_senders"), "From a stranger")["unread"],
        true
    );
    assert_eq!(ok(json!({"op": "list", "view": "smart"}))["new_senders"], 1);
    let again = ok(
        json!({"op": "thread", "account": 1, "thread_id": row["thread_id"], "id": row["id"], "peek": true}),
    );
    assert_eq!(again["messages"][0]["unread"], true);
}

#[test]
fn thread_peek_queues_no_pending_change() {
    let _guard = serial();
    let (fake, dir, _row) = peeked_new_sender();
    let pending = Store::open(&dir.join("accounts").join("1").join("mail.db"))
        .unwrap()
        .first_pending(i64::MAX)
        .unwrap();
    assert!(pending.is_none(), "{pending:?}");
    std::thread::sleep(Duration::from_millis(TEST_DELAY_MS * 3));
    sync_and_wait();
    assert_eq!(server_commands(&fake, "UID STORE"), 0);
    assert!(fake.mailbox().get(2).unwrap().flags.is_empty());
}

#[test]
fn thread_peek_blocks_images_of_trusted_sender() {
    let _guard = serial();
    let (_fake, _dir) = signed_in(vec![FakeMessage::new(
        1,
        raw(1, "ann@example.com", "Hello"),
    )]);
    let row = find(json!("smart"), "Hello");
    let images = |peek: bool| {
        ok(json!({"op": "thread", "account": 1, "thread_id": row["thread_id"], "id": row["id"], "peek": peek}))
            ["messages"][0]["images"]
            .clone()
    };

    assert_eq!(images(true), "block");
    assert_eq!(images(false), "allow");
}

#[test]
fn thread_without_peek_still_marks_read() {
    let _guard = serial();
    let (fake, _dir, row) = peeked_new_sender();
    ok(
        json!({"op": "thread", "account": 1, "thread_id": row["thread_id"], "id": row["id"], "peek": false}),
    );
    assert_eq!(
        find(json!("new_senders"), "From a stranger")["unread"],
        false
    );
    wait_for("seen on server", || {
        fake.mailbox()
            .get(2)
            .unwrap()
            .flags
            .contains(&"\\Seen".to_string())
    });
}

#[test]
fn ended_snooze_marks_unread_on_server() {
    let _guard = serial();
    let (fake, _dir) = signed_in(vec![
        FakeMessage::new(1, raw(1, "ann@example.com", "Hello")).flags(&["\\Seen"]),
    ]);
    let row = find(json!("smart"), "Hello");
    let now = std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .unwrap()
        .as_secs();
    ok(
        json!({"op": "action", "account": 1, "action": "snooze", "ids": [row["id"]], "until": now + 1}),
    );
    assert!(items(json!("smart")).is_empty());
    assert!(
        fake.mailbox()
            .get(1)
            .unwrap()
            .flags
            .contains(&"\\Seen".to_string())
    );

    // The snooze ends at the next whole second, and the wake runs on a tick: wait for the unread row.
    wait_for("snoozed row back unread", || {
        items(json!("smart"))
            .iter()
            .any(|s| s["subject"] == "Hello" && s["unread"] == true)
    });
    wait_for("unread on server", || {
        fake.mailbox().get(1).unwrap().flags.is_empty()
    });
}

#[test]
fn queued_actions_run_in_order_on_the_server() {
    let _guard = serial();
    let (fake, _dir) = signed_in(vec![FakeMessage::new(
        1,
        raw(1, "ann@example.com", "Hello"),
    )]);
    let row = find(json!("smart"), "Hello");
    let start = fake.mailbox().modseq;
    ok(json!({"op": "action", "account": 1, "action": "archive", "ids": [row["id"]]}));
    ok(json!({"op": "action", "account": 1, "action": "move_to_inbox", "ids": [row["id"]]}));
    wait_for("both changes", || fake.mailbox().modseq >= start + 2);
    assert_eq!(fake.mailbox().get(1).unwrap().labels, ["\\Inbox"]);
}

#[test]
fn auth_failure_stops_the_periodic_sync() {
    let _guard = serial();
    let fake = FakeImap::start(FakeMailbox::new(vec![FakeMessage::new(
        1,
        raw(1, "ann@example.com", "Hello"),
    )]));
    let _dir = open_online_every(&fake, 1);
    ok(json!({"op": "sign_in", "email": "me@example.com", "app_password": "abcdabcdabcdabcd"}));
    wait_for("first sync", || has_event(&json!({"event": "changed"})));

    // The password changes on the server. The BYE ends the session, so the next sync logs in again.
    {
        let mut mb = fake.mailbox();
        mb.fail_login = true;
        mb.inject = Some(("UID SEARCH".into(), b"* BYE going away\r\n".to_vec()));
    }
    wait_for("auth error", || {
        events().iter().any(|e| e["error"]["kind"] == "auth")
    });
    let logins = fake.mailbox().logins;
    std::thread::sleep(Duration::from_millis(3500));
    assert_eq!(fake.mailbox().logins, logins);

    // A new sign in starts the timer again.
    fake.mailbox().fail_login = false;
    ok(json!({"op": "sign_in", "email": "me@example.com", "app_password": "abcdabcdabcdabcd"}));
    assert_eq!(fake.mailbox().logins, logins + 1);
    std::thread::sleep(Duration::from_millis(500));
    fake.mailbox().add(raw(2, "bob@example.com", "Plans"));
    wait_for("timer sync", || items(json!("smart")).len() == 2);
}

#[test]
fn same_account_sign_in_replaces_password() {
    let _guard = serial();
    let (fake, _dir) = signed_in(vec![FakeMessage::new(
        1,
        raw(1, "ann@example.com", "Hello"),
    )]);

    // A wrong new password is refused and keeps the stored mail.
    fake.mailbox().fail_login = true;
    let reply = call(json!({"op": "sign_in", "email": "me@example.com", "app_password": "wrong"}));
    assert_eq!(error_kind(&reply), "auth");
    assert_eq!(items(json!("smart")).len(), 1);

    // The same account with a new password signs in again, with the same mail.
    fake.mailbox().fail_login = false;
    let logins = fake.mailbox().logins;
    let reply = ok(
        json!({"op": "sign_in", "email": "ME@example.com", "app_password": "newp newp newp newp"}),
    );
    assert_eq!(reply, json!({"account": 1, "email": "me@example.com"}));
    assert_eq!(fake.mailbox().logins, logins + 1);
    assert_eq!(items(json!("smart")).len(), 1);
}

#[test]
fn close_during_slow_fetch_returns_at_once() {
    let _guard = serial();
    let (fake, _dir) = signed_in(vec![FakeMessage::new(
        1,
        raw(1, "ann@example.com", "Hello"),
    )]);
    fake.mailbox().add(raw(2, "bob@example.com", "Plans"));
    fake.mailbox().stall = Some("UID FETCH".into());
    ok(json!({"op": "sync_now"}));
    wait_for("stalled fetch", || fake.mailbox().stalled);

    let start = Instant::now();
    mail_close();

    assert!(
        start.elapsed() < Duration::from_secs(1),
        "{:?}",
        start.elapsed()
    );
}

#[test]
fn throttled_change_is_retried() {
    let _guard = serial();
    let (fake, _dir) = signed_in(vec![FakeMessage::new(
        1,
        raw(1, "ann@example.com", "Hello"),
    )]);
    fake.mailbox().refuse = Some(("UID STORE".into(), "[THROTTLED] Slow down".into()));
    let row = find(json!("smart"), "Hello");
    events().clear();

    ok(json!({"op": "action", "account": 1, "action": "archive", "ids": [row["id"]]}));
    wait_for("network error", || {
        events().iter().any(|e| e["error"]["kind"] == "network")
    });
    assert_eq!(fake.mailbox().get(1).unwrap().labels, ["\\Inbox"]);

    fake.mailbox().refuse = None;
    ok(json!({"op": "sync_now"}));
    wait_for("archive on server", || {
        fake.mailbox().get(1).unwrap().labels.is_empty()
    });
    assert!(items(json!("smart")).is_empty());
}

#[test]
fn waiting_change_survives_a_reopen() {
    let _guard = serial();
    let (fake, dir) = signed_in(vec![FakeMessage::new(
        1,
        raw(1, "ann@example.com", "Hello"),
    )]);
    fake.mailbox().refuse = Some(("UID STORE".into(), "[UNAVAILABLE] Try later".into()));
    let row = find(json!("smart"), "Hello");
    events().clear();
    ok(json!({"op": "action", "account": 1, "action": "archive", "ids": [row["id"]]}));
    wait_for("network error", || {
        events().iter().any(|e| e["error"]["kind"] == "network")
    });
    mail_close();
    fake.mailbox().refuse = None;

    let code = open(json!({
        "data_dir": &*dir,
        "offline": false,
        "google": no_google(),
        "credentials": "memory",
        "idle": false,
        "imap": {"host": "127.0.0.1", "port": fake.port, "tls": false},
    }));
    assert_eq!(code, 0);
    ok(json!({"op": "sign_in", "email": "me@example.com", "app_password": "abcdabcdabcdabcd"}));

    wait_for("archive on server", || {
        fake.mailbox().get(1).unwrap().labels.is_empty()
    });
}

#[test]
fn refused_change_shows_the_server_state() {
    let _guard = serial();
    let (fake, _dir) = signed_in(vec![FakeMessage::new(
        1,
        raw(1, "ann@example.com", "Hello"),
    )]);
    fake.mailbox().refuse = Some(("UID STORE".into(), "[CANNOT] Not allowed".into()));
    let row = find(json!("smart"), "Hello");

    ok(json!({"op": "action", "account": 1, "action": "archive", "ids": [row["id"]]}));
    assert!(items(json!("smart")).is_empty());

    wait_for("inbox again", || items(json!("smart")).len() == 1);
    assert_eq!(fake.mailbox().get(1).unwrap().labels, ["\\Inbox"]);
}

#[test]
fn stale_session_connects_again_without_an_error() {
    let _guard = serial();
    let (fake, _dir) = signed_in(vec![FakeMessage::new(
        1,
        raw(1, "ann@example.com", "Hello"),
    )]);
    let logins = fake.mailbox().logins;
    fake.mailbox().add(raw(2, "bob@example.com", "Plans"));
    fake.mailbox().inject = Some(("UID SEARCH".into(), b"* BYE going away\r\n".to_vec()));
    events().clear();

    ok(json!({"op": "sync_now"}));

    wait_for("synced", || items(json!("smart")).len() == 2);
    assert_eq!(fake.mailbox().logins, logins + 1);
    assert!(!has_event(&json!({"state": "error"})), "{:?}", events());
}

#[test]
fn report_spam_moves_to_junk_and_queues() {
    let _guard = serial();
    let (fake, _dir) = signed_in(vec![
        FakeMessage::new(1, raw(1, "ann@example.com", "Prize")),
        FakeMessage::new(2, raw(2, "bob@example.com", "Lunch")),
    ]);
    // The flush fails for now, so the change waits in the queue.
    fake.mailbox().refuse = Some(("UID SEARCH X-GM-MSGID".into(), "[UNAVAILABLE] Later".into()));
    let row = find(json!("smart"), "Prize");

    ok(json!({"op": "action", "account": 1, "action": "report_spam", "ids": [row["id"]]}));

    assert_eq!(items(json!("smart")).len(), 1);
    assert_eq!(find(json!("spam"), "Prize")["thread_id"], row["thread_id"]);
    assert!(items(json!({"search": "Prize"})).is_empty());
    let other = find(json!("smart"), "Lunch");
    let reply = call(
        json!({"op": "action", "account": 1, "action": "archive", "ids": [find(json!("spam"), "Prize")["id"]]}),
    );
    assert_eq!(error_kind(&reply), "invalid");

    fake.mailbox().refuse = None;
    ok(json!({"op": "sync_now"}));
    wait_for("moved to Spam", || fake.mailbox().spam.len() == 1);
    assert!(fake.mailbox().get(1).is_none());
    assert!(fake.mailbox().get(2).is_some());
    wait_for("spam row synced", || {
        items(json!("spam")).len() == 1 && items(json!("smart")).len() == 1
    });
    assert_eq!(find(json!("smart"), "Lunch")["id"], other["id"]);
}

#[test]
fn not_spam_moves_to_inbox() {
    let _guard = serial();
    let fake = FakeImap::start(FakeMailbox::new(vec![FakeMessage::new(
        1,
        raw(1, "ann@example.com", "Hello"),
    )]));
    fake.mailbox()
        .add_spam(raw(2, "bob@example.com", "Real mail"));
    let _dir = open_online(&fake);
    ok(json!({"op": "sign_in", "email": "me@example.com", "app_password": "abcdabcdabcdabcd"}));
    wait_for("spam synced", || items(json!("spam")).len() == 1);
    let row = find(json!("spam"), "Real mail");

    ok(json!({"op": "action", "account": 1, "action": "not_spam", "ids": [row["id"]]}));

    assert!(items(json!("spam")).is_empty());
    assert_eq!(
        find(json!("smart"), "Real mail")["thread_id"],
        row["thread_id"]
    );
    wait_for("moved to the inbox", || fake.mailbox().spam.is_empty());
    let moved = fake.mailbox().messages.last().cloned().unwrap();
    assert!(moved.labels.contains(&"\\Inbox".to_string()));
    let before = fake.mailbox().commands.len();
    ok(json!({"op": "sync_now"}));
    // The spam sync is the last step that reads the server in a sync.
    wait_for("synced again", || {
        fake.mailbox().commands[before..]
            .iter()
            .any(|c| c.starts_with("EXAMINE"))
    });
    std::thread::sleep(Duration::from_millis(300));
    let smart: Vec<Value> = items(json!("smart"));
    assert_eq!(
        smart.iter().filter(|s| s["subject"] == "Real mail").count(),
        1
    );
    assert!(items(json!("spam")).is_empty());
}

#[test]
fn report_then_not_spam_before_flush_ends_in_inbox() {
    let _guard = serial();
    let (fake, _dir) = signed_in(vec![FakeMessage::new(
        1,
        raw(1, "ann@example.com", "Hello"),
    )]);
    fake.mailbox().refuse = Some(("UID SEARCH X-GM-MSGID".into(), "[UNAVAILABLE] Later".into()));
    let row = find(json!("smart"), "Hello");

    ok(json!({"op": "action", "account": 1, "action": "report_spam", "ids": [row["id"]]}));
    let spam = find(json!("spam"), "Hello");
    ok(json!({"op": "action", "account": 1, "action": "not_spam", "ids": [spam["id"]]}));
    assert!(items(json!("spam")).is_empty());
    assert_eq!(items(json!("smart")).len(), 1);

    fake.mailbox().refuse = None;
    ok(json!({"op": "sync_now"}));
    wait_for("back in the inbox on the server", || {
        let mb = fake.mailbox();
        mb.spam.is_empty()
            && mb.messages.len() == 1
            && mb.messages[0].labels.contains(&"\\Inbox".to_string())
            && mb.commands.iter().any(|c| c.starts_with("UID MOVE"))
    });
    ok(json!({"op": "sync_now"}));
    wait_for("inbox after sync", || {
        items(json!("smart")).len() == 1 && items(json!("spam")).is_empty()
    });
}

#[test]
fn refused_report_spam_returns_the_mail() {
    let _guard = serial();
    let (fake, _dir) = signed_in(vec![FakeMessage::new(
        1,
        raw(1, "ann@example.com", "Hello"),
    )]);
    fake.mailbox().refuse = Some(("UID MOVE".into(), "[CANNOT] Not allowed".into()));
    let row = find(json!("smart"), "Hello");

    ok(json!({"op": "action", "account": 1, "action": "report_spam", "ids": [row["id"]]}));
    assert!(items(json!("smart")).is_empty());

    wait_for("inbox again", || items(json!("smart")).len() == 1);
    assert!(items(json!("spam")).is_empty());
    fake.mailbox().refuse = None;
    ok(json!({"op": "sync_now"}));
    std::thread::sleep(Duration::from_millis(300));
    assert_eq!(items(json!("smart")).len(), 1);
}

#[test]
fn refused_report_with_failed_read_is_restored() {
    let _guard = serial();
    let (fake, _dir) = signed_in(vec![FakeMessage::new(
        1,
        raw(1, "ann@example.com", "Hello"),
    )]);
    {
        let mut mb = fake.mailbox();
        mb.refuse = Some(("UID MOVE".into(), "[CANNOT] Not allowed".into()));
        // The read after the refusal fails too.
        mb.refuse_also = Some(("UID FETCH".into(), "[CANNOT] No".into()));
    }
    let row = find(json!("smart"), "Hello");
    events().clear();

    ok(json!({"op": "action", "account": 1, "action": "report_spam", "ids": [row["id"]]}));
    wait_for("failed read", || {
        fake.mailbox()
            .commands
            .iter()
            .any(|c| c.starts_with("UID FETCH") && !c.contains("BODY"))
            && has_event(&json!({"state": "error"}))
    });
    fake.mailbox().refuse_also = None;

    ok(json!({"op": "sync_now"}));
    wait_for("inbox again", || items(json!("smart")).len() == 1);
    assert!(items(json!("spam")).is_empty());
    assert!(fake.mailbox().get(1).is_some());
}

#[test]
fn moving_row_refuses_uid_actions() {
    let _guard = serial();
    let (fake, _dir) = signed_in(vec![FakeMessage::new(
        1,
        raw(1, "ann@example.com", "Hello"),
    )]);
    fake.mailbox().refuse = Some(("UID SEARCH X-GM-MSGID".into(), "[UNAVAILABLE] Later".into()));
    let row = find(json!("smart"), "Hello");
    ok(json!({"op": "action", "account": 1, "action": "report_spam", "ids": [row["id"]]}));
    ok(
        json!({"op": "action", "account": 1, "action": "not_spam", "ids": [find(json!("spam"), "Hello")["id"]]}),
    );
    let row = find(json!("smart"), "Hello");

    let reply =
        call(json!({"op": "action", "account": 1, "action": "archive", "ids": [row["id"]]}));

    assert_eq!(error_kind(&reply), "invalid");
    assert_eq!(
        reply["error"]["message"],
        "This message is still moving. Try again in a moment."
    );
    assert_eq!(items(json!("smart")).len(), 1);
}

#[test]
fn not_spam_row_takes_actions_after_the_move() {
    let _guard = serial();
    // `INBOX` gives the rescued mail UID 1 in `COPYUID`. In All Mail, UID 1 is "Other".
    let fake = FakeImap::start(FakeMailbox::new(vec![FakeMessage::new(
        1,
        raw(1, "ann@example.com", "Other"),
    )]));
    fake.mailbox()
        .add_spam(raw(2, "bob@example.com", "Real mail"));
    let _dir = open_online(&fake);
    ok(json!({"op": "sign_in", "email": "me@example.com", "app_password": "abcdabcdabcdabcd"}));
    wait_for("spam synced", || items(json!("spam")).len() == 1);
    let row = find(json!("spam"), "Real mail");
    ok(json!({"op": "action", "account": 1, "action": "not_spam", "ids": [row["id"]]}));
    wait_for("moved to the inbox", || fake.mailbox().spam.is_empty());

    wait_for("archive accepted", || {
        call(json!({"op": "action", "account": 1, "action": "archive", "ids": [row["id"]]}))
            .get("error")
            .is_none()
    });
    wait_for("archive on server", || {
        fake.mailbox().messages[1].labels.is_empty()
    });
    assert_eq!(fake.mailbox().get(1).unwrap().labels, ["\\Inbox"]);
}

#[test]
fn opening_spam_does_not_mark_read() {
    let _guard = serial();
    let fake = FakeImap::start(FakeMailbox::new(vec![]));
    fake.mailbox().add_spam(raw(2, "bob@example.com", "Prize"));
    let _dir = open_online(&fake);
    ok(json!({"op": "sign_in", "email": "me@example.com", "app_password": "abcdabcdabcdabcd"}));
    wait_for("spam synced", || items(json!("spam")).len() == 1);
    wait_for("idle", || has_event(&json!({"state": "idle"})));
    let row = find(json!("spam"), "Prize");
    events().clear();

    let reply =
        ok(json!({"op": "thread", "account": 1, "thread_id": row["thread_id"], "id": row["id"]}));

    assert_eq!(reply["messages"][0]["subject"], "Prize");
    std::thread::sleep(Duration::from_millis(300));
    assert!(!has_event(&json!({"event": "changed"})), "{:?}", events());
    assert_eq!(find(json!("spam"), "Prize")["unread"], true);
}

#[test]
fn thread_shows_only_the_folder_of_the_row() {
    let _guard = serial();
    let fake = FakeImap::start(FakeMailbox::new(vec![FakeMessage::new(
        1,
        raw(1, "ann@example.com", "Hello"),
    )]));
    {
        let mut mb = fake.mailbox();
        let thread = mb.messages[0].thrid;
        mb.add_spam(raw(2, "bob@example.com", "Re: Hello"));
        mb.spam[0].thrid = thread;
    }
    let _dir = open_online(&fake);
    ok(json!({"op": "sign_in", "email": "me@example.com", "app_password": "abcdabcdabcdabcd"}));
    wait_for("spam synced", || items(json!("spam")).len() == 1);
    let inbox = find(json!("smart"), "Hello");
    let spam = find(json!("spam"), "Re: Hello");
    assert_eq!(inbox["thread_id"], spam["thread_id"]);

    let subjects = |row: &Value| -> Vec<Value> {
        ok(json!({"op": "thread", "account": 1, "thread_id": row["thread_id"], "id": row["id"]}))["messages"]
            .as_array()
            .unwrap()
            .iter()
            .map(|m| m["subject"].clone())
            .collect()
    };

    assert_eq!(subjects(&inbox), [json!("Hello")]);
    assert_eq!(subjects(&spam), [json!("Re: Hello")]);
}

#[test]
fn refused_change_with_failed_read_is_dropped_after_five_tries() {
    let _guard = serial();
    let (fake, _dir) = signed_in(vec![FakeMessage::new(
        1,
        raw(1, "ann@example.com", "Hello"),
    )]);
    {
        let mut mb = fake.mailbox();
        mb.refuse = Some(("UID STORE".into(), "[CANNOT] Not allowed".into()));
        // The read of the message after the refusal fails too. The sync does not use this command.
        mb.refuse_also = Some(("UID FETCH 1 (".into(), "[CANNOT] No".into()));
    }
    let row = find(json!("smart"), "Hello");
    let stores = |fake: &FakeImap| {
        fake.mailbox()
            .commands
            .iter()
            .filter(|c| c.starts_with("UID STORE"))
            .count()
    };

    ok(json!({"op": "action", "account": 1, "action": "archive", "ids": [row["id"]]}));
    fake.mailbox().add(raw(2, "bob@example.com", "New mail"));
    wait_for("the sync goes on", || {
        ok(json!({"op": "sync_now"}));
        std::thread::sleep(Duration::from_millis(100));
        items(json!("smart"))
            .iter()
            .any(|i| i["subject"] == "New mail")
    });
    wait_for("five tries", || {
        ok(json!({"op": "sync_now"}));
        std::thread::sleep(Duration::from_millis(100));
        stores(&fake) >= 5
    });
    ok(json!({"op": "sync_now"}));
    std::thread::sleep(Duration::from_millis(500));
    assert_eq!(stores(&fake), 5);

    // The next sync that can read the message gives it its server labels again.
    fake.mailbox().refuse_also = None;
    wait_for("back in the inbox", || {
        ok(json!({"op": "sync_now"}));
        std::thread::sleep(Duration::from_millis(100));
        items(json!("smart"))
            .iter()
            .any(|i| i["subject"] == "Hello")
    });
}

#[test]
fn spam_step_failure_is_a_sync_warning() {
    let _guard = serial();
    let fake = FakeImap::start(FakeMailbox::new(vec![FakeMessage::new(
        1,
        raw(1, "ann@example.com", "Hello"),
    )]));
    fake.mailbox().refuse = Some(("EXAMINE".into(), "[CANNOT] No".into()));
    let _dir = open_online(&fake);

    ok(json!({"op": "sign_in", "email": "me@example.com", "app_password": "abcdabcdabcdabcd"}));

    wait_for("warning", || {
        events().iter().any(|e| {
            e["event"] == "sync_status"
                && e["state"] == "idle"
                && e["warning"]["kind"] == "protocol"
        })
    });
    assert_eq!(items(json!("smart")).len(), 1);
}

// =========================================================================
// MULTIPLE ACCOUNTS
// =========================================================================

fn open_with_smtp(fake: &FakeImap, smtp_port: u16) -> TempDir {
    let dir = temp_dir();
    let code = open(json!({
        "data_dir": &*dir,
        "offline": false,
        "google": no_google(),
        "credentials": "memory",
        "idle": false,
        "imap": {"host": "127.0.0.1", "port": fake.port, "tls": false},
        "smtp": {"host": "127.0.0.1", "port": smtp_port, "tls": false},
        "send_hold_ms": 0,
    }));
    assert_eq!(code, 0);
    dir
}

fn sign_in(email: &str, password: &str) -> Value {
    ok(json!({"op": "sign_in", "email": email, "app_password": password}))
}

fn accounts() -> Vec<Value> {
    ok(json!({"op": "accounts"}))["accounts"]
        .as_array()
        .unwrap()
        .clone()
}

fn stored(msgid: u64, subject: &str, date: i64) -> StoredMessage {
    StoredMessage {
        gm_msgid: msgid,
        gm_thrid: msgid,
        uid: msgid as u32,
        labels: vec!["\\Inbox".into()],
        flags: vec![],
        date,
        from_name: "Ann".into(),
        from_address: "ann@example.com".into(),
        to: vec!["me@example.com".into()],
        cc: vec![],
        subject: subject.into(),
        message_id_header: None,
        references: vec![],
        snippet: String::new(),
        category: Category::Personal,
        has_attachments: false,
        raw: None,
    }
}

fn copy_store(from: &Path, to: &Path) {
    for suffix in ["", "-wal", "-shm"] {
        let name = format!("mail.db{suffix}");
        std::fs::copy(from.join(&name), to.join(&name)).unwrap();
    }
}

/// A v1 store whose rows are only in the `-wal` file: the connection is still open, so SQLite did not
/// copy them into `mail.db` yet. Returns the folder and the open store.
fn v1_store_with_wal() -> (TempDir, Store) {
    let live = temp_dir();
    let store = Store::open(&live.join("mail.db")).unwrap();
    store.set_setting("account", "me@example.com").unwrap();
    store
        .upsert_message(&stored(1, "Kept in the WAL", 1_700_000_000))
        .unwrap();
    store
        .upsert_message(&stored(2, "Also kept", 1_700_000_100))
        .unwrap();
    (live, store)
}

#[test]
fn v1_data_folder_migrates_to_account_1() {
    let _guard = serial();
    let (live, store) = v1_store_with_wal();
    // The main file alone does not have the rows. They are in the -wal file.
    let lone = temp_dir();
    std::fs::copy(live.join("mail.db"), lone.join("mail.db")).unwrap();
    assert!(
        Store::open(&lone.join("mail.db"))
            .unwrap()
            .list(&View::Smart, 1_800_000_000)
            .unwrap()
            .is_empty()
    );
    let dir = temp_dir();
    copy_store(&live, &dir);
    drop(store);

    let code = open(json!({"data_dir": &*dir, "offline": true, "credentials": "memory"}));

    assert_eq!(code, 0);
    assert!(!dir.join("mail.db").exists());
    assert!(!dir.join("mail.db-wal").exists());
    assert!(dir.join("accounts").join("1").join("mail.db").exists());
    assert_eq!(
        accounts(),
        [
            json!({"account": 1, "email": "me@example.com", "status": "idle", "color": 0, "photo": null, "contacts": "off", "auth": "password", "state": "ok"})
        ]
    );
    let subjects: Vec<Value> = items(json!("smart"))
        .into_iter()
        .map(|s| {
            assert_eq!(s["account"], 1);
            s["subject"].clone()
        })
        .collect();
    assert_eq!(subjects, [json!("Also kept"), json!("Kept in the WAL")]);
}

#[test]
fn half_moved_v1_folder_finishes_the_move() {
    let _guard = serial();
    let (live, store) = v1_store_with_wal();
    let dir = temp_dir();
    copy_store(&live, &dir);
    drop(store);
    // A crash after the -wal file moved, before the store file moved.
    let target = dir.join("accounts").join("1");
    std::fs::create_dir_all(&target).unwrap();
    std::fs::rename(dir.join("mail.db-wal"), target.join("mail.db-wal")).unwrap();

    assert_eq!(
        open(json!({"data_dir": &*dir, "offline": true, "credentials": "memory"})),
        0
    );

    assert!(!dir.join("mail.db").exists());
    assert!(!dir.join("mail.db-shm").exists());
    assert_eq!(items(json!("smart")).len(), 2);
}

#[cfg(feature = "test-fixtures")]
#[test]
fn two_accounts_list_merged_newest_first() {
    let _guard = serial();
    let _dir = seeded();
    let reply = ok(json!({"op": "list", "view": "smart"}));
    let rows = reply["items"].as_array().unwrap();
    let order = |s: &Value| {
        let rank = [
            "pinned",
            "priority",
            "people",
            "notifications",
            "newsletters",
        ]
        .iter()
        .position(|n| s["section"] == *n)
        .unwrap();
        let date = s["snoozed_until"].as_i64().or(s["date"].as_i64()).unwrap();
        (rank, -date)
    };
    assert!(rows.windows(2).all(|w| order(&w[0]) <= order(&w[1])));
    let in_section = |section: &str| -> Vec<(u64, String)> {
        rows.iter()
            .filter(|s| s["section"] == section)
            .map(|s| {
                (
                    s["account"].as_u64().unwrap(),
                    s["subject"].as_str().unwrap().to_owned(),
                )
            })
            .collect()
    };
    // Account 2 has the newest People row and the oldest Notifications row.
    assert_eq!(in_section("people")[0], (2, "Budget draft".into()));
    assert_eq!(in_section("people")[1].0, 1);
    assert_eq!(
        in_section("notifications"),
        [
            (1, "Your statement is ready".into()),
            (2, "Build failed".into())
        ]
    );
    assert_eq!(reply["new_senders"], 1);

    let clients = items(json!({"label": "Work/Clients"}));
    let accounts: Vec<&Value> = clients.iter().map(|s| &s["account"]).collect();
    assert_eq!(accounts, [&json!(1), &json!(2)]);
}

#[cfg(feature = "test-fixtures")]
#[test]
fn list_with_account_filters() {
    let _guard = serial();
    let _dir = seeded();
    for account in [1, 2] {
        let reply = ok(json!({"op": "list", "view": "smart", "account": account}));
        let rows = reply["items"].as_array().unwrap();
        assert!(!rows.is_empty());
        assert!(rows.iter().all(|s| s["account"] == account), "{reply}");
    }
    let two = ok(json!({"op": "list", "view": "smart", "account": 2}));
    assert_eq!(two["items"].as_array().unwrap().len(), 2);
    assert_eq!(two["new_senders"], 0);
    assert_eq!(
        ok(json!({"op": "labels", "account": 2})),
        json!({"labels": [{"name": "Work/Clients", "count": 1}]})
    );

    // A thread and its messages carry the account.
    let budget = find(json!("smart"), "Budget draft");
    let thread = ok(
        json!({"op": "thread", "account": 2, "thread_id": budget["thread_id"], "id": budget["id"]}),
    );
    assert_eq!(thread["messages"][0]["account"], 2);
    assert_eq!(thread["messages"][0]["subject"], "Budget draft");
}

#[cfg(feature = "test-fixtures")]
#[test]
fn unknown_account_is_not_found() {
    let _guard = serial();
    let dir = seeded();
    let requests = |account: u32| {
        [
            json!({"op": "list", "view": "smart", "account": account}),
            json!({"op": "labels", "account": account}),
            json!({"op": "sync_now", "account": account}),
            json!({"op": "thread", "account": account, "thread_id": 201}),
            json!({"op": "action", "account": account, "action": "archive", "ids": [101]}),
            json!({"op": "sender", "account": account, "action": "accept", "address": "ivy@example.org"}),
            json!({"op": "compose", "account": account, "kind": "reply", "id": 101}),
            json!({"op": "send", "account": account, "to": ["a@example.com"], "subject": "Hi"}),
            json!({"op": "save_attachment", "account": account, "id": 101, "index": 0, "path": dir.join("x")}),
            json!({"op": "render_open", "account": account, "id": 101, "width": 400, "scale": 1.0, "show_images": false}),
            json!({"op": "sign_out", "account": account}),
        ]
    };
    for request in requests(9) {
        assert_eq!(error_kind(&call(request.clone())), "not_found", "{request}");
    }

    // A signed-out account is unknown too. An id that account 1 does not have is not found there.
    ok(json!({"op": "sign_out", "account": 2}));
    for request in requests(2) {
        assert_eq!(error_kind(&call(request.clone())), "not_found", "{request}");
    }
    let reply = call(json!({"op": "thread", "account": 1, "thread_id": 201}));
    assert_eq!(error_kind(&reply), "not_found");
    let reply = call(
        json!({"op": "render_open", "account": 1, "id": 101, "width": 400, "scale": 1.0, "show_images": false}),
    );
    assert_eq!(error_kind(&reply), "not_found");
}

#[cfg(feature = "test-fixtures")]
#[test]
fn sign_out_one_account_keeps_the_other() {
    let _guard = serial();
    let dir = seeded();
    let budget = find(json!("smart"), "Budget draft");
    let doc = ok(
        json!({"op": "render_open", "account": 2, "id": budget["id"], "width": 400, "scale": 1.0, "show_images": false}),
    )["doc"]
        .clone();

    assert_eq!(ok(json!({"op": "sign_out", "account": 2})), Value::Null);

    assert_eq!(
        accounts(),
        [
            json!({"account": 1, "email": "me@example.com", "status": "idle", "color": 0, "photo": null, "contacts": "off", "auth": "password", "state": "ok"})
        ]
    );
    assert!(items(json!("smart")).iter().all(|s| s["account"] == 1));
    assert_eq!(items(json!("smart")).len(), 7);
    assert!(!dir.join("accounts").join("2").exists());
    assert!(dir.join("accounts").join("1").join("mail.db").exists());
    // The documents of the account close with it.
    assert_eq!(
        error_kind(&call(
            json!({"op": "render_hit", "doc": doc, "x": 1, "y": 1})
        )),
        "not_found"
    );

    // The number of a signed-out account is not used again.
    let reply = sign_in("new@example.com", "abcdabcdabcdabcd");
    assert_eq!(reply, json!({"account": 3, "email": "new@example.com"}));
    assert!(dir.join("accounts").join("3").join("mail.db").exists());
}

#[test]
fn failing_account_does_not_block_other() {
    let _guard = serial();
    let fake = FakeImap::start(FakeMailbox::new(vec![FakeMessage::new(
        1,
        raw(1, "ann@example.com", "Hello"),
    )]));
    let _dir = open_online(&fake);
    sign_in("me@example.com", "abcdabcdabcdabcd");
    sign_in("bad@example.com", "abcdabcdabcdabcd");
    wait_for("both synced", || {
        has_event(&json!({"event": "sync_status", "account": 1, "state": "idle"}))
            && has_event(&json!({"event": "sync_status", "account": 2, "state": "idle"}))
    });

    // The password of account 2 changes on the server. The BYE ends its session.
    {
        let mut mb = fake.mailbox();
        mb.reject_user = Some("bad@example.com".into());
        mb.inject = Some(("UID SEARCH".into(), b"* BYE going away\r\n".to_vec()));
    }
    ok(json!({"op": "sync_now", "account": 2}));
    wait_for("auth error of account 2", || {
        has_event(&json!({"event": "sync_status", "account": 2, "state": "error"}))
    });
    assert!(
        events()
            .iter()
            .all(|e| e["state"] != "error" || e["account"] == 2)
    );

    fake.mailbox().add(raw(2, "bob@example.com", "Plans"));
    events().clear();
    ok(json!({"op": "sync_now"}));
    wait_for("account 1 syncs", || {
        ok(json!({"op": "list", "view": "smart", "account": 1}))["items"]
            .as_array()
            .unwrap()
            .len()
            == 2
    });
    wait_for("status of each account", || {
        let list = accounts();
        list[0]["status"] == "idle" && list[1]["status"] == "error"
    });
    assert_eq!(accounts()[1]["error"]["kind"], "auth");
    assert!(accounts()[0].get("error").is_none());
}

#[test]
fn send_uses_the_account_smtp_login() {
    let _guard = serial();
    let fake = FakeImap::start(FakeMailbox::new(vec![]));
    let smtp = FakeSmtp::start();
    let _dir = open_with_smtp(&fake, smtp.port);
    sign_in("me@example.com", "wrongwrongwrong1");
    sign_in("work@example.com", SMTP_PASSWORD);
    let message = |account: u32| json!({"op": "send", "account": account, "to": ["ann@example.com"], "subject": "Hi", "body": "Hello"});

    ok(message(2));

    wait_for("delivery", || smtp.delivered() == 1);
    let text = smtp.transcript();
    assert!(text.contains("MAIL FROM:<work@example.com>"), "{text}");
    assert!(
        text.lines()
            .any(|l| l.starts_with("From:") && l.contains("work@example.com")),
        "{text}"
    );
    assert!(!text.contains("me@example.com"), "{text}");
    // Account 1 logs in with its own password, which the server refuses. The send stays queued, and the account asks
    // to sign in again.
    ok(message(1));
    wait_for("auth error", || {
        events().iter().any(|e| {
            e["event"] == "sync_status" && e["account"] == 1 && e["error"]["kind"] == "auth"
        })
    });
    assert_eq!(smtp.delivered(), 1);
}

#[test]
fn same_email_sign_in_keeps_account_number() {
    let _guard = serial();
    let (fake, dir) = signed_in(vec![FakeMessage::new(
        1,
        raw(1, "ann@example.com", "Hello"),
    )]);
    assert_eq!(
        sign_in("other@example.com", "abcdabcdabcdabcd"),
        json!({"account": 2, "email": "other@example.com"})
    );
    let logins = fake.mailbox().logins;

    let reply = sign_in("ME@example.com", "newp newp newp newp");

    assert_eq!(reply, json!({"account": 1, "email": "me@example.com"}));
    assert!(fake.mailbox().logins > logins);
    assert_eq!(accounts().len(), 2);
    let one = ok(json!({"op": "list", "view": "smart", "account": 1}));
    assert_eq!(one["items"].as_array().unwrap().len(), 1);
    assert!(!dir.join("accounts").join("3").exists());
}

// =========================================================================
// FIX ROUND 1: ISOLATION AND SIGN-OUT
// =========================================================================

/// Writes the store of account `n` in `dir` with one inbox message per subject.
fn account_folder(dir: &Path, n: u32, email: &str, subjects: &[&str]) -> PathBuf {
    let folder = dir.join("accounts").join(n.to_string());
    std::fs::create_dir_all(&folder).unwrap();
    let store = Store::open(&folder.join("mail.db")).unwrap();
    store.set_setting("account", email).unwrap();
    for (i, subject) in subjects.iter().enumerate() {
        store
            .upsert_message(&stored(i as u64 + 1, subject, 1_700_000_000 + i as i64))
            .unwrap();
    }
    folder
}

fn open_dir_offline(dir: &Path) {
    assert_eq!(
        open(json!({"data_dir": dir, "offline": true, "credentials": "memory"})),
        0
    );
}

/// A message of `from` with `subject` in the inbox, stored with the v1 `category`, and with `raw` bytes when given.
fn v1_message(
    msgid: u64,
    from: &str,
    subject: &str,
    category: Category,
    raw: Option<&str>,
) -> StoredMessage {
    StoredMessage {
        from_name: String::new(),
        from_address: from.into(),
        category,
        raw: raw.map(|r| r.as_bytes().to_vec()),
        ..stored(msgid, subject, 1_700_000_000 + msgid as i64)
    }
}

#[test]
fn recategorize_once_after_upgrade() {
    let _guard = serial();
    let dir = temp_dir();
    let folder = account_folder(&dir, 1, "me@example.com", &[]);
    let store = Store::open(&folder.join("mail.db")).unwrap();
    let list_raw = |from: &str| {
        format!(
            "From: {from}\r\nSubject: What is new\r\nList-Unsubscribe: <mailto:u@x.example>\r\n\
             Content-Type: text/plain\r\n\r\nNews.\r\n"
        )
    };
    let messages = [
        v1_message(
            1,
            "updates@product.example",
            "What is new",
            Category::Newsletter,
            Some(&list_raw("updates@product.example")),
        ),
        v1_message(
            2,
            "shop@shop.example",
            "Your order #12 is confirmed",
            Category::Newsletter,
            None,
        ),
        v1_message(
            3,
            "weekly-digest@news.example",
            "Your week",
            Category::Personal,
            None,
        ),
        v1_message(
            4,
            "news@weekly.example",
            "This week",
            Category::Newsletter,
            None,
        ),
        v1_message(
            5,
            "updates@other.example",
            "Other news",
            Category::Newsletter,
            Some(&list_raw("updates@other.example")),
        ),
        v1_message(
            6,
            "digest@vip.example",
            "VIP digest",
            Category::Personal,
            None,
        ),
        v1_message(7, "org@example.com", "Planning", Category::Invitation, None),
        v1_message(8, "ann@example.com", "Lunch", Category::Personal, None),
        // The `.ics` file is an `application/octet-stream` attachment: only the full raw bytes show it.
        v1_message(
            10,
            "ann@example.com",
            "Accepted",
            Category::Personal,
            Some(&include_str!("fixtures/categorize/calendar_reply_ics.eml").replace('\n', "\r\n")),
        ),
    ];
    for m in &messages {
        store.upsert_message(m).unwrap();
    }
    let mut row = store.sender("updates@other.example").unwrap();
    row.category_override = Some(Category::Personal);
    store.set_sender("updates@other.example", &row).unwrap();
    let mut row = store.sender("digest@vip.example").unwrap();
    row.vip = true;
    store.set_sender("digest@vip.example", &row).unwrap();
    assert_eq!(store.setting("categorizer_version").unwrap(), None);
    drop(store);

    open_dir_offline(&dir);
    let listed = || -> Vec<(String, Value, Value)> {
        let mut rows: Vec<(String, Value, Value)> = items(json!("smart"))
            .into_iter()
            .map(|s| {
                (
                    s["subject"].as_str().unwrap().to_owned(),
                    s["category"].clone(),
                    s["section"].clone(),
                )
            })
            .collect();
        rows.sort_by(|a, b| a.0.cmp(&b.0));
        rows
    };
    let row = |subject: &str, category: &str, section: &str| {
        (subject.to_owned(), json!(category), json!(section))
    };
    let expected = vec![
        row("Accepted", "invitation", "people"),
        row("Lunch", "personal", "people"),
        row("Other news", "personal", "people"),
        row("Planning", "invitation", "people"),
        row("This week", "newsletter", "newsletters"),
        row("VIP digest", "notification", "priority"),
        row("What is new", "notification", "notifications"),
        row(
            "Your order #12 is confirmed",
            "notification",
            "notifications",
        ),
        row("Your week", "notification", "notifications"),
    ];
    assert_eq!(listed(), expected);
    assert!(new_mail_events().is_empty(), "{:?}", events());
    mail_close();

    let store = Store::open(&folder.join("mail.db")).unwrap();
    assert_eq!(
        store.setting("categorizer_version").unwrap().as_deref(),
        Some(mail_core::sync::CATEGORIZER_VERSION)
    );
    assert_eq!(
        store
            .sender("updates@other.example")
            .unwrap()
            .category_override,
        Some(Category::Personal)
    );
    assert!(store.sender("digest@vip.example").unwrap().vip);
    // A message stored after the upgrade keeps its category: a second start does not recategorize.
    store
        .upsert_message(&v1_message(
            9,
            "bob@example.com",
            "Kept",
            Category::Newsletter,
            Some("From: bob@example.com\r\nSubject: Kept\r\n\r\nHi.\r\n"),
        ))
        .unwrap();
    drop(store);

    open_dir_offline(&dir);
    let mut again = expected;
    again.insert(1, row("Kept", "newsletter", "newsletters"));
    assert_eq!(listed(), again);
    assert!(new_mail_events().is_empty(), "{:?}", events());
}

#[test]
fn failed_recategorize_keeps_account_and_retries() {
    let _guard = serial();
    let dir = temp_dir();
    let folder = account_folder(&dir, 1, "me@example.com", &[]);
    let store = Store::open(&folder.join("mail.db")).unwrap();
    store
        .upsert_message(&v1_message(
            1,
            "updates@product.example",
            "What is new",
            Category::Newsletter,
            None,
        ))
        .unwrap();
    drop(store);
    // Makes each change of a category fail, as a full disk would.
    let db = rusqlite::Connection::open(folder.join("mail.db")).unwrap();
    db.execute_batch(
        "CREATE TRIGGER no_change BEFORE UPDATE OF category ON messages
         BEGIN SELECT RAISE(ABORT, 'disk full'); END;",
    )
    .unwrap();
    drop(db);

    open_dir_offline(&dir);
    let row = find(json!("smart"), "What is new");
    assert_eq!(row["category"], "newsletter");
    mail_close();
    let store = Store::open(&folder.join("mail.db")).unwrap();
    assert_eq!(store.setting("categorizer_version").unwrap(), None);
    drop(store);

    let db = rusqlite::Connection::open(folder.join("mail.db")).unwrap();
    db.execute_batch("DROP TRIGGER no_change;").unwrap();
    drop(db);
    open_dir_offline(&dir);
    assert_eq!(
        find(json!("smart"), "What is new")["category"],
        "notification"
    );
}

#[test]
fn broken_store_does_not_stop_other_accounts() {
    let _guard = serial();
    let dir = temp_dir();
    account_folder(&dir, 1, "me@example.com", &["Hello"]);
    let broken = dir.join("accounts").join("2");
    std::fs::create_dir_all(&broken).unwrap();
    std::fs::write(broken.join("mail.db"), vec![b'A'; 4096]).unwrap();

    open_dir_offline(&dir);

    let list = accounts();
    assert_eq!(
        list[0],
        json!({"account": 1, "email": "me@example.com", "status": "idle", "color": 0, "photo": null, "contacts": "off", "auth": "password", "state": "ok"})
    );
    assert_eq!(list[1]["account"], 2);
    assert_eq!(list[1]["status"], "error");
    assert_eq!(list[1]["error"]["kind"], "storage");
    assert_eq!(list[1]["broken"], true);
    assert_eq!(items(json!("smart")).len(), 1);
    assert_eq!(ok(json!({"op": "labels"})), json!({"labels": []}));
    let reply = call(json!({"op": "list", "view": "smart", "account": 2}));
    assert_eq!(error_kind(&reply), "storage");

    assert_eq!(ok(json!({"op": "sign_out", "account": 2})), Value::Null);

    assert!(!broken.exists());
    assert_eq!(accounts().len(), 1);
}

#[test]
fn parallel_sign_in_makes_one_account() {
    let _guard = serial();
    let _dir = open_offline();
    for round in 0..10 {
        let email = format!("user{round}@example.com");
        let threads: Vec<_> = (0..2)
            .map(|_| {
                let email = email.clone();
                std::thread::spawn(move || sign_in(&email, "abcdabcdabcdabcd"))
            })
            .collect();
        for thread in threads {
            thread.join().unwrap();
        }
    }
    assert_eq!(accounts().len(), 10);
}

#[test]
fn sign_out_does_not_wait_for_a_stuck_sync() {
    let _guard = serial();
    let (fake, dir) = signed_in(vec![FakeMessage::new(
        1,
        raw(1, "ann@example.com", "Hello"),
    )]);
    fake.mailbox().add(raw(2, "bob@example.com", "Plans"));
    fake.mailbox().stall = Some("UID FETCH".into());
    ok(json!({"op": "sync_now"}));
    wait_for("stalled fetch", || fake.mailbox().stalled);

    let start = Instant::now();
    assert_eq!(ok(json!({"op": "sign_out", "account": 1})), Value::Null);

    assert!(
        start.elapsed() < Duration::from_secs(1),
        "{:?}",
        start.elapsed()
    );
    assert!(accounts().is_empty());
    assert!(items(json!("smart")).is_empty());
    let folder = dir.join("accounts").join("1");
    wait_for("folder deleted", || {
        !folder.exists() && !dir.join("accounts").join("1.deleted").exists()
    });
}

#[test]
fn marked_folder_is_deleted_on_start() {
    let _guard = serial();
    let dir = temp_dir();
    let folder = account_folder(&dir, 1, "me@example.com", &["Hello"]);
    let marker = dir.join("accounts").join("1.deleted");
    std::fs::write(&marker, b"").unwrap();

    open_dir_offline(&dir);

    assert!(accounts().is_empty());
    assert!(!folder.exists());
    assert!(!marker.exists());
    assert_eq!(
        sign_in("me@example.com", "abcdabcdabcdabcd"),
        json!({"account": 2, "email": "me@example.com"})
    );
}

#[test]
fn duplicate_email_folders_keep_the_lower_number() {
    let _guard = serial();
    let dir = temp_dir();
    account_folder(&dir, 1, "me@example.com", &["From one"]);
    account_folder(&dir, 2, "ME@example.com", &["From two"]);

    open_dir_offline(&dir);

    let list = accounts();
    assert_eq!(list[0]["status"], "idle");
    assert_eq!(list[1]["account"], 2);
    assert_eq!(list[1]["status"], "error");
    let subjects: Vec<Value> = items(json!("smart"))
        .into_iter()
        .map(|s| s["subject"].clone())
        .collect();
    assert_eq!(subjects, [json!("From one")]);
    assert_eq!(
        sign_in("me@example.com", "abcdabcdabcdabcd"),
        json!({"account": 1, "email": "me@example.com"})
    );
}

// =========================================================================
// UNDO, SWEEP, ACCOUNT COLORS, IMAGES, NEW MAIL
// =========================================================================

/// Time that a server change waits for its undo by default. Same as `DEFER_SECS` in the core.
const DEFER: Duration = Duration::from_secs(5);

fn now_ms() -> i64 {
    std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .unwrap()
        .as_millis() as i64
}

/// A message dated in 2030, so Gatekeeper sees its sender as new.
fn raw_2030(n: u32, from: &str, subject: &str) -> Vec<u8> {
    String::from_utf8(raw(n, from, subject))
        .unwrap()
        .replace("2024", "2030")
        .into_bytes()
}

fn server_commands(fake: &FakeImap, start: &str) -> usize {
    fake.mailbox()
        .commands
        .iter()
        .filter(|c| c.starts_with(start))
        .count()
}

fn undo_token(reply: &Value) -> Value {
    assert!(reply["undo"].is_u64(), "no undo token: {reply}");
    reply["undo"].clone()
}

fn new_mail_events() -> Vec<Value> {
    events()
        .iter()
        .filter(|e| e["event"] == "new_mail")
        .cloned()
        .collect()
}

/// Waits until a sync ends after the call.
fn sync_and_wait() {
    events().clear();
    ok(json!({"op": "sync_now"}));
    wait_for("sync end", || {
        has_event(&json!({"event": "sync_status", "state": "idle"}))
    });
}

#[test]
fn undo_restores_rows_and_sends_nothing() {
    let _guard = serial();
    let (fake, _dir) = signed_in_with(
        vec![
            FakeMessage::new(1, raw(1, "ann@example.com", "Hello")),
            FakeMessage::new(2, raw(2, "bob@example.com", "Plans")).flags(&["\\Seen"]),
        ],
        3000,
    );
    let before = items(json!("smart"));
    let hello = find(json!("smart"), "Hello");
    let plans = find(json!("smart"), "Plans");
    let until = now_ms() / 1000 + 3600;
    let stores = server_commands(&fake, "UID STORE");

    let token = undo_token(&ok(
        json!({"op": "action", "account": 1, "action": "archive", "ids": [hello["id"]]}),
    ));
    assert!(
        items(json!("smart"))
            .iter()
            .all(|s| s["subject"] != "Hello")
    );
    events().clear();
    assert_eq!(ok(json!({"op": "undo", "token": token})), Value::Null);
    assert!(has_event(&json!({"event": "changed"})));
    assert_eq!(items(json!("smart")), before);
    assert_eq!(
        error_kind(&call(json!({"op": "undo", "token": token}))),
        "gone"
    );

    // Each kind of change comes back: flags, snooze, folder and sender.
    let changes = [
        json!({"op": "action", "account": 1, "action": "pin", "ids": [plans["id"]]}),
        json!({"op": "action", "account": 1, "action": "mark_unread", "ids": [plans["id"]]}),
        json!({"op": "action", "account": 1, "action": "snooze", "ids": [plans["id"]], "until": until}),
        json!({"op": "action", "account": 1, "action": "priority", "ids": [plans["id"]]}),
        json!({"op": "action", "account": 1, "action": "trash", "ids": [plans["id"]]}),
        json!({"op": "action", "account": 1, "action": "report_spam", "ids": [hello["id"]]}),
        json!({"op": "sender", "account": 1, "action": "set_vip", "address": "bob@example.com"}),
    ];
    for change in changes {
        let token = undo_token(&ok(change.clone()));
        assert_ne!(items(json!("smart")), before, "{change}");
        ok(json!({"op": "undo", "token": token}));
        assert_eq!(items(json!("smart")), before, "{change}");
    }
    assert!(items(json!("spam")).is_empty());
    assert!(items(json!("trash")).is_empty());

    std::thread::sleep(Duration::from_secs(4));
    sync_and_wait();
    assert_eq!(server_commands(&fake, "UID STORE"), stores);
    assert_eq!(server_commands(&fake, "UID MOVE"), 0);
    assert_eq!(server_commands(&fake, "UID SEARCH X-GM-MSGID"), 0);
    assert_eq!(fake.mailbox().get(1).unwrap().labels, ["\\Inbox"]);
    assert_eq!(items(json!("smart")), before);
}

#[test]
fn deferred_change_sent_after_delay() {
    let _guard = serial();
    // The real delay of the app.
    let (fake, _dir) = signed_in_with(
        vec![FakeMessage::new(1, raw(1, "ann@example.com", "Hello"))],
        DEFER.as_millis() as u64,
    );
    let row = find(json!("smart"), "Hello");
    let start = Instant::now();

    let token = undo_token(&ok(
        json!({"op": "action", "account": 1, "action": "archive", "ids": [row["id"]]}),
    ));
    std::thread::sleep(Duration::from_secs(2));
    ok(json!({"op": "sync_now"}));
    std::thread::sleep(Duration::from_millis(500));
    assert_eq!(fake.mailbox().get(1).unwrap().labels, ["\\Inbox"]);

    wait_for("archive on server", || {
        fake.mailbox().get(1).unwrap().labels.is_empty()
    });
    assert!(start.elapsed() >= DEFER - Duration::from_millis(100));
    assert!(items(json!("smart")).is_empty());
    // The undo still works; it sends the inverse change.
    assert_eq!(ok(json!({"op": "undo", "token": token})), Value::Null);
    find(json!("smart"), "Hello");
}

#[test]
fn close_flushes_deferred_changes() {
    let _guard = serial();
    let (fake, _dir) = signed_in_with(
        vec![
            FakeMessage::new(1, raw(1, "ann@example.com", "Hello")),
            FakeMessage::new(2, raw(2, "bob@example.com", "Plans")),
        ],
        60_000,
    );
    let hello = find(json!("smart"), "Hello");
    let plans = find(json!("smart"), "Plans");
    ok(json!({"op": "action", "account": 1, "action": "archive", "ids": [hello["id"]]}));
    ok(json!({"op": "action", "account": 1, "action": "pin", "ids": [plans["id"]]}));
    let stores = server_commands(&fake, "UID STORE");

    let start = Instant::now();
    mail_close();

    assert!(
        start.elapsed() < Duration::from_secs(1),
        "{:?}",
        start.elapsed()
    );
    let mb = fake.mailbox();
    assert!(mb.get(1).unwrap().labels.is_empty());
    assert!(mb.get(2).unwrap().flags.contains(&"\\Flagged".to_string()));
    // Each change goes once.
    drop(mb);
    assert_eq!(server_commands(&fake, "UID STORE"), stores + 2);
}

#[test]
fn restart_sends_change_left_by_crash() {
    let _guard = serial();
    let (fake, dir) = signed_in(vec![FakeMessage::new(
        1,
        raw(1, "ann@example.com", "Hello"),
    )]);
    mail_close();
    // A crash right after the action leaves the change in the queue, due in the future.
    let store = Store::open(&dir.join("accounts").join("1").join("mail.db")).unwrap();
    store
        .push_pending(&[1], "archive", None, now_ms() + 60_000)
        .unwrap();
    drop(store);

    let code = open(json!({
        "data_dir": &*dir,
        "offline": false,
        "google": no_google(),
        "credentials": "memory",
        "idle": false,
        "imap": {"host": "127.0.0.1", "port": fake.port, "tls": false},
    }));
    assert_eq!(code, 0);
    ok(json!({"op": "sign_in", "email": "me@example.com", "app_password": "abcdabcdabcdabcd"}));

    wait_for("archive on server", || {
        fake.mailbox().get(1).unwrap().labels.is_empty()
    });
}

#[cfg(feature = "test-fixtures")]
fn sections(account: Option<u32>) -> Vec<(Value, Value)> {
    let mut request = json!({"op": "list", "view": "smart"});
    if let Some(n) = account {
        request["account"] = json!(n);
    }
    ok(request)["items"]
        .as_array()
        .unwrap()
        .iter()
        .map(|s| (s["account"].clone(), s["section"].clone()))
        .collect()
}

#[cfg(feature = "test-fixtures")]
#[test]
fn sweep_marks_section_done_except_pinned() {
    let _guard = serial();
    let _dir = seeded();
    let people = |rows: &[(Value, Value)], n: u32| {
        rows.iter().filter(|r| r.0 == n && r.1 == "people").count()
    };
    let before = sections(None);
    assert!(people(&before, 1) > 0 && people(&before, 2) > 0);
    let done = items(json!("done")).len();

    // One account.
    undo_token(&ok(
        json!({"op": "sweep", "account": 2, "section": "people"}),
    ));
    let after = sections(None);
    assert_eq!(people(&after, 2), 0);
    assert_eq!(people(&after, 1), people(&before, 1));
    assert_eq!(items(json!("done")).len(), done + people(&before, 2));

    // All accounts. The other sections stay.
    undo_token(&ok(json!({"op": "sweep", "section": "people"})));
    let after = sections(None);
    assert!(after.iter().all(|r| r.1 != "people"));
    assert_eq!(
        after.len(),
        before.len() - people(&before, 1) - people(&before, 2)
    );
    assert!(after.iter().any(|r| r.1 == "pinned"));

    let reply = call(json!({"op": "sweep", "section": "pinned"}));
    assert_eq!(error_kind(&reply), "invalid");
    assert!(sections(None).iter().any(|r| r.1 == "pinned"));
}

#[cfg(feature = "test-fixtures")]
#[test]
fn undo_sweep_restores_all() {
    let _guard = serial();
    let _dir = seeded();
    let before = items(json!("smart"));
    let done = items(json!("done"));

    let token = undo_token(&ok(json!({"op": "sweep", "section": "people"})));
    assert_ne!(items(json!("smart")), before);

    ok(json!({"op": "undo", "token": token}));
    assert_eq!(items(json!("smart")), before);
    assert_eq!(items(json!("done")), done);
}

#[cfg(feature = "test-fixtures")]
#[test]
fn debug_new_mail_adds_newest_message_to_carols_thread() {
    let _guard = serial();
    let _dir = seeded();
    let carol = find(json!("smart"), "Re: Trip photos");
    assert_eq!(ok(json!({"op": "debug_new_mail"})), Value::Null);
    let after = find(json!("smart"), "Re: Trip photos");
    assert_eq!(after["thread_id"], carol["thread_id"]);
    assert_ne!(after["id"], carol["id"]);
    assert!(after["date"].as_i64() > carol["date"].as_i64());
}

#[test]
fn app_switches_persist_without_accounts() {
    let _guard = serial();
    let dir = open_offline();
    let reply = ok(json!({"op": "settings"}));
    assert_eq!(reply["run_in_background"], true);
    assert_eq!(reply["start_with_windows"], false);
    assert_eq!(reply["show_tray_icon"], true);
    assert_eq!(reply["notifications"], true);
    assert_eq!(reply["dark_mail"], true);
    assert_eq!(reply["copy_codes"], true);

    let reply = ok(
        json!({"op": "settings", "notifications": false, "start_with_windows": true, "dark_mail": false, "copy_codes": false}),
    );
    assert_eq!(reply["dark_mail"], false);
    assert_eq!(reply["copy_codes"], false);
    assert_eq!(reply["notifications"], false);
    assert_eq!(reply["start_with_windows"], true);
    let reply = call(json!({"op": "settings", "sound": true}));
    assert_eq!(error_kind(&reply), "invalid");
    // A bad field stops the whole call before any write.
    let reply = call(json!({"op": "settings", "notifications": true, "list_width": 900}));
    assert_eq!(error_kind(&reply), "invalid");
    assert_eq!(ok(json!({"op": "settings"}))["notifications"], false);

    mail_close();
    open_dir_offline(&dir);
    let reply = ok(json!({"op": "settings"}));
    assert_eq!(reply["notifications"], false);
    assert_eq!(reply["start_with_windows"], true);
    assert_eq!(reply["run_in_background"], true);
    assert_eq!(reply["dark_mail"], false);
    assert_eq!(reply["copy_codes"], false);
}

#[cfg(feature = "test-fixtures")]
#[test]
fn debug_new_mail_sends_new_mail_event() {
    let _guard = serial();
    let _dir = seeded();
    events().clear();
    assert_eq!(ok(json!({"op": "debug_new_mail"})), Value::Null);
    let found = new_mail_events();
    assert_eq!(found.len(), 1, "{:?}", events());
    assert_eq!(found[0]["threads"][0]["subject"], "Re: Trip photos");

    events().clear();
    assert_eq!(ok(json!({"op": "debug_new_mail", "count": 5})), Value::Null);
    let found = new_mail_events();
    assert_eq!(found.len(), 1, "{:?}", events());
    assert_eq!(found[0]["threads"].as_array().unwrap().len(), 5);

    events().clear();
    assert_eq!(
        ok(json!({"op": "debug_new_mail", "code": true})),
        Value::Null
    );
    let found = new_mail_events();
    assert_eq!(found.len(), 1, "{:?}", events());
    let text = found[0]["threads"][0]["code_text"].as_str().unwrap();
    assert!(
        text.contains("Your verification code is 482913"),
        "{text:?}"
    );
}

#[test]
fn view_mode_setting_persists() {
    let _guard = serial();
    let dir = open_offline();
    sign_in("me@example.com", "abcdabcdabcdabcd");
    sign_in("work@example.com", "abcdabcdabcdabcd");
    assert_eq!(ok(json!({"op": "settings"}))["view_mode"], "split");

    let reply = ok(json!({"op": "settings", "view_mode": "list"}));
    assert_eq!(
        reply,
        json!({"gatekeeper": false, "view_mode": "list", "command_use": {}, "list_width": 362, "run_in_background": true, "start_with_windows": false, "show_tray_icon": true, "notifications": true, "dark_mail": true, "copy_codes": true, "minimize_old_emails": true, "undo_send_secs": 5, "default_from": "last_used", "last_from": "", "reaction_counts": {}})
    );
    let reply = call(json!({"op": "settings", "view_mode": "grid"}));
    assert_eq!(error_kind(&reply), "invalid");

    mail_close();
    open_dir_offline(&dir);
    assert_eq!(ok(json!({"op": "settings"}))["view_mode"], "list");
}

#[test]
fn list_width_setting_persists() {
    let _guard = serial();
    let dir = open_offline();
    sign_in("me@example.com", "abcdabcdabcdabcd");
    assert_eq!(ok(json!({"op": "settings"}))["list_width"], 362);

    let reply = ok(json!({"op": "settings", "list_width": 420}));
    assert_eq!(reply["list_width"], 420);
    for width in [361, 465] {
        let reply = call(json!({"op": "settings", "list_width": width}));
        assert_eq!(error_kind(&reply), "invalid");
    }

    mail_close();
    open_dir_offline(&dir);
    assert_eq!(ok(json!({"op": "settings"}))["list_width"], 420);
}

#[test]
fn command_use_setting_persists() {
    let _guard = serial();
    let dir = open_offline();
    sign_in("me@example.com", "abcdabcdabcdabcd");
    assert_eq!(ok(json!({"op": "settings"}))["command_use"], json!({}));

    let reply = ok(json!({"op": "settings", "command_use": {"Pin": 3, "GoTo_done": 1}}));
    assert_eq!(reply["command_use"], json!({"Pin": 3, "GoTo_done": 1}));
    assert_eq!(reply["view_mode"], "split");
    let reply = call(json!({"op": "settings", "command_use": {"Pin": -1}}));
    assert_eq!(error_kind(&reply), "invalid");

    mail_close();
    open_dir_offline(&dir);
    assert_eq!(
        ok(json!({"op": "settings"}))["command_use"],
        json!({"Pin": 3, "GoTo_done": 1})
    );
}

#[test]
fn move_adds_label_archives_and_undoes() {
    let _guard = serial();
    let (fake, _dir) = signed_in_with(
        vec![
            FakeMessage::new(1, raw(1, "ann@example.com", "Hello")),
            FakeMessage::new(2, raw(2, "bob@example.com", "Plans")),
        ],
        3000,
    );
    let before = items(json!("smart"));
    let hello = find(json!("smart"), "Hello");
    let stores = server_commands(&fake, "UID STORE");

    let token = undo_token(&ok(
        json!({"op": "move", "account": 1, "ids": [hello["id"]], "label": "Café"}),
    ));
    assert!(
        items(json!("smart"))
            .iter()
            .all(|s| s["subject"] != "Hello")
    );
    assert_eq!(items(json!({"label": "Café"}))[0]["subject"], "Hello");
    assert_eq!(
        ok(json!({"op": "labels"})),
        json!({"labels": [{"name": "Café", "count": 1}]})
    );

    ok(json!({"op": "undo", "token": token}));
    assert_eq!(items(json!("smart")), before);
    assert!(items(json!({"label": "Café"})).is_empty());
    std::thread::sleep(Duration::from_secs(4));
    sync_and_wait();
    assert_eq!(server_commands(&fake, "UID STORE"), stores);
    assert_eq!(fake.mailbox().get(1).unwrap().labels, ["\\Inbox"]);

    // No undo: the label goes to Gmail, then the archive.
    ok(json!({"op": "move", "account": 1, "ids": [hello["id"]], "label": "Café"}));
    wait_for("move on server", || {
        fake.mailbox().get(1).unwrap().labels == ["Caf&AOk-"]
    });
    assert_eq!(fake.mailbox().get(2).unwrap().labels, ["\\Inbox"]);

    for label in ["", "  ", "\\Inbox"] {
        let reply = call(json!({"op": "move", "account": 1, "ids": [hello["id"]], "label": label}));
        assert_eq!(error_kind(&reply), "invalid", "{label}");
    }
}

#[test]
fn account_color_persists() {
    let _guard = serial();
    let dir = open_offline();
    sign_in("me@example.com", "abcdabcdabcdabcd");
    sign_in("work@example.com", "abcdabcdabcdabcd");
    let colors = || -> Vec<Value> { accounts().iter().map(|a| a["color"].clone()).collect() };
    assert_eq!(colors(), [json!(0), json!(1)]);

    assert_eq!(
        ok(json!({"op": "set_account_color", "account": 2, "color": 7})),
        Value::Null
    );
    let reply = call(json!({"op": "set_account_color", "account": 1, "color": 10}));
    assert_eq!(error_kind(&reply), "invalid");
    assert_eq!(colors(), [json!(0), json!(7)]);

    mail_close();
    open_dir_offline(&dir);
    assert_eq!(colors(), [json!(0), json!(7)]);
}

#[test]
fn images_rule_per_thread() {
    let _guard = serial();
    let (fake, _dir) = signed_in(vec![
        FakeMessage::new(1, raw(1, "ann@example.com", "Inbox mail")),
        FakeMessage::new(2, raw(2, "deals@example.com", "Filtered"))
            .labels(&["\\Inbox", "Blocked"]),
        FakeMessage::new(3, raw(3, "bad@example.com", "Blocked sender")),
        FakeMessage::new(4, raw(4, "cat@example.com", "Trashed")),
    ]);
    fake.mailbox()
        .add_spam(raw(5, "prize@example.com", "Prize"));
    ok(json!({"op": "settings", "gatekeeper": true}));
    fake.mailbox()
        .add(raw_2030(6, "new@example.com", "From a stranger"));
    sync_and_wait();
    wait_for("spam synced", || items(json!("spam")).len() == 1);

    let images = |row: &Value| -> Value {
        let reply = ok(
            json!({"op": "thread", "account": 1, "thread_id": row["thread_id"], "id": row["id"]}),
        );
        let messages = reply["messages"].as_array().unwrap().clone();
        assert!(
            messages
                .iter()
                .all(|m| m["images"] == messages[0]["images"])
        );
        messages[0]["images"].clone()
    };

    assert_eq!(images(&find(json!("smart"), "Inbox mail")), "allow");
    assert_eq!(
        images(&find(json!("new_senders"), "From a stranger")),
        "block"
    );
    assert_eq!(images(&find(json!("spam"), "Prize")), "block");
    assert_eq!(
        images(&find(json!({"label": "Blocked"}), "Filtered")),
        "block"
    );

    let bad = find(json!("smart"), "Blocked sender");
    ok(json!({"op": "sender", "account": 1, "action": "block", "address": "bad@example.com"}));
    assert_eq!(images(&bad), "block");

    let trashed = find(json!("smart"), "Trashed");
    ok(json!({"op": "action", "account": 1, "action": "trash", "ids": [trashed["id"]]}));
    assert_eq!(images(&find(json!("trash"), "Trashed")), "block");
}

#[test]
fn no_new_mail_event_on_first_sync() {
    let _guard = serial();
    let (_fake, _dir) = signed_in(vec![
        FakeMessage::new(1, raw(1, "ann@example.com", "Hello")),
        FakeMessage::new(2, raw(2, "bob@example.com", "Plans")),
    ]);
    wait_for("idle", || has_event(&json!({"state": "idle"})));
    assert!(new_mail_events().is_empty(), "{:?}", events());
    // A sync with nothing new sends none either.
    sync_and_wait();
    assert!(new_mail_events().is_empty(), "{:?}", events());
}

/// Mail that arrived while the app was closed comes with `launch` true, also when the first sync after the start
/// failed. Mail of the later syncs comes with `launch` false.
#[test]
fn new_mail_of_the_first_sync_after_a_start_is_launch_mail() {
    let _guard = serial();
    let (fake, dir) = signed_in(vec![FakeMessage::new(
        1,
        raw(1, "ann@example.com", "Hello"),
    )]);
    wait_for("idle", || has_event(&json!({"state": "idle"})));
    mail_close();
    events().clear();
    fake.mailbox()
        .add(raw(2, "ann@example.com", "Sent while closed"));

    // The memory credentials are gone after the close, so the sync at the start fails.
    let code = open(json!({
        "data_dir": &*dir,
        "offline": false,
        "google": no_google(),
        "credentials": "memory",
        "idle": false,
        "imap": {"host": "127.0.0.1", "port": fake.port, "tls": false},
    }));
    assert_eq!(code, 0);
    wait_for("failed sync", || has_event(&json!({"state": "error"})));
    ok(json!({"op": "sign_in", "email": "me@example.com", "app_password": "abcdabcdabcdabcd"}));
    wait_for("mail of the start", || !new_mail_events().is_empty());
    let found = new_mail_events();
    assert_eq!(found[0]["threads"][0]["subject"], "Sent while closed");
    assert_eq!(found[0]["launch"], true, "{found:?}");

    wait_for("idle", || has_event(&json!({"state": "idle"})));
    fake.mailbox()
        .add(raw(3, "ann@example.com", "Sent while open"));
    sync_and_wait();
    let found = new_mail_events();
    let last = found.last().unwrap();
    assert_eq!(last["threads"][0]["subject"], "Sent while open");
    assert_eq!(last["launch"], false, "{found:?}");
}

/// New mail of the Smart Inbox and of a sender that Gatekeeper holds notifies. Mail that skips the inbox, the
/// user's own, spam and mail read elsewhere do not.
#[test]
fn new_mail_event_for_smart_inbox_and_new_senders() {
    let _guard = serial();
    let (fake, _dir) = signed_in(vec![FakeMessage::new(
        1,
        raw(1, "ann@example.com", "Hello"),
    )]);
    ok(json!({"op": "settings", "gatekeeper": true}));
    let fresh;
    {
        let mut mb = fake.mailbox();
        fresh = mb.add(raw(3, "ann@example.com", "Fresh"));
        mb.add(raw(6, "cat@example.com", "Archived by a filter"));
        mb.messages.last_mut().unwrap().labels = vec![];
        mb.add(raw(7, "me@example.com", "My own send"));
        mb.messages.last_mut().unwrap().labels = vec!["\\Sent".into()];
        mb.add(raw_2030(8, "new@example.com", "From a stranger"));
        mb.add_spam(raw(9, "prize@example.com", "Prize"));
        mb.add(raw(10, "dan@example.com", "Read on the phone"));
        mb.messages.last_mut().unwrap().flags = vec!["\\Seen".into()];
    }

    sync_and_wait();

    let found = new_mail_events();
    assert_eq!(found.len(), 1, "{found:?}");
    assert_eq!(found[0]["account"], 1);
    let threads = found[0]["threads"].as_array().unwrap();
    assert_eq!(threads.len(), 2, "{threads:?}");
    assert_eq!(threads[1]["subject"], "From a stranger");
    let row = find(json!("smart"), "Fresh");
    assert_eq!(threads[0]["id"], row["id"]);
    assert_eq!(threads[0]["thread_id"], row["thread_id"]);
    assert_eq!(threads[0]["from"], "Sender 3");
    assert_eq!(threads[0]["subject"], "Fresh");
    assert_eq!(threads[0]["snippet"], row["snippet"]);
    assert!(fake.mailbox().get(fresh).is_some());

    // A snooze that ends is not new mail.
    let until = now_ms() / 1000 + 1;
    ok(
        json!({"op": "action", "account": 1, "action": "snooze", "ids": [row["id"]], "until": until}),
    );
    std::thread::sleep(Duration::from_millis(2100));
    sync_and_wait();
    assert!(new_mail_events().is_empty(), "{:?}", events());
}

fn mail_cleared_events() -> Vec<Value> {
    events()
        .iter()
        .filter(|e| e["event"] == "mail_cleared")
        .cloned()
        .collect()
}

/// Signs in with unread inbox mail from Ann (thread 1001) and Bob (thread 1002), and waits for the first sync.
fn signed_in_unread() -> (FakeImap, TempDir) {
    let (fake, dir) = signed_in(vec![
        FakeMessage::new(1, raw(1, "ann@example.com", "Hello")),
        FakeMessage::new(2, raw(2, "bob@example.com", "Plans")),
    ]);
    wait_for("idle", || has_event(&json!({"state": "idle"})));
    (fake, dir)
}

/// Asserts that one `mail_cleared` event names only thread 1001 of account 1.
fn assert_cleared_ann() {
    let found = mail_cleared_events();
    assert_eq!(found.len(), 1, "{:?}", events());
    assert_eq!(found[0]["account"], 1);
    assert_eq!(found[0]["thread_ids"], json!([1001]));
}

#[test]
fn read_elsewhere_emits_mail_cleared() {
    let _guard = serial();
    let (fake, _dir) = signed_in_unread();
    fake.mailbox().set_flags(1, &["\\Seen"]);

    sync_and_wait();

    assert_cleared_ann();
    // The next sync changes nothing, so it sends none.
    sync_and_wait();
    assert!(mail_cleared_events().is_empty(), "{:?}", events());
}

#[test]
fn archived_elsewhere_emits_mail_cleared() {
    let _guard = serial();
    let (fake, _dir) = signed_in_unread();
    fake.mailbox().set_labels(1, &[]);

    sync_and_wait();

    assert_cleared_ann();
}

#[test]
fn deleted_elsewhere_emits_mail_cleared() {
    let _guard = serial();
    let (fake, _dir) = signed_in_unread();
    fake.mailbox().delete(1);

    sync_and_wait();

    assert_cleared_ann();
}

#[test]
fn spam_elsewhere_emits_mail_cleared() {
    let _guard = serial();
    let (fake, _dir) = signed_in_unread();
    fake.mailbox().move_to_spam(1);

    sync_and_wait();

    assert_cleared_ann();
}

#[test]
fn local_done_emits_mail_cleared() {
    let _guard = serial();
    let (_fake, _dir) = signed_in_unread();
    let ann = find(json!("smart"), "Hello");
    events().clear();

    ok(json!({"op": "action", "account": 1, "action": "archive", "ids": [ann["id"]]}));

    assert_cleared_ann();
    // Opening Bob's thread in Leaf Mail marks it read, so its notification goes too.
    let bob = find(json!("smart"), "Plans");
    events().clear();
    ok(json!({"op": "thread", "account": 1, "thread_id": bob["thread_id"], "id": bob["id"]}));
    let found = mail_cleared_events();
    assert_eq!(found.len(), 1, "{:?}", events());
    assert_eq!(found[0]["thread_ids"], json!([1002]));
}

#[test]
fn local_snooze_and_move_emit_mail_cleared() {
    let _guard = serial();
    let (_fake, _dir) = signed_in_unread();
    let ann = find(json!("smart"), "Hello");
    let bob = find(json!("smart"), "Plans");
    let until = std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .unwrap()
        .as_secs()
        + 3600;
    events().clear();

    ok(
        json!({"op": "action", "account": 1, "action": "snooze", "ids": [ann["id"]], "until": until}),
    );

    assert_cleared_ann();
    events().clear();
    ok(json!({"op": "move", "account": 1, "ids": [bob["id"]], "label": "Work"}));
    let found = mail_cleared_events();
    assert_eq!(found.len(), 1, "{:?}", events());
    assert_eq!(found[0]["thread_ids"], json!([1002]));
}

#[test]
fn unread_drafts_and_spam_are_not_unread_inbox() {
    let _guard = serial();
    let (fake, dir) = signed_in_unread();
    {
        let mut mb = fake.mailbox();
        mb.add(raw(3, "me@example.com", "My draft"));
        mb.messages.last_mut().unwrap().labels = vec!["\\Inbox".into(), "\\Draft".into()];
        mb.add(raw(4, "spam@example.com", "Spam"));
        mb.move_to_spam(4);
    }
    sync_and_wait();
    let store = Store::open(&dir.join("accounts").join("1").join("mail.db")).unwrap();
    let unread = store.unread_inbox_threads(i64::MAX).unwrap();
    assert_eq!(unread, [1001, 1002].into_iter().collect(), "{unread:?}");
    drop(store);
    events().clear();

    // Read elsewhere, the draft and the spam mail send nothing.
    {
        let mut mb = fake.mailbox();
        mb.set_flags(3, &["\\Seen"]);
        mb.spam[0].flags = vec!["\\Seen".into()];
    }
    sync_and_wait();

    assert!(mail_cleared_events().is_empty(), "{:?}", events());
}

#[test]
fn still_unread_emits_nothing() {
    let _guard = serial();
    let (fake, _dir) = signed_in_unread();
    {
        let mut mb = fake.mailbox();
        mb.add(raw(3, "ann@example.com", "Re: Hello"));
        mb.messages.last_mut().unwrap().thrid = 1001;
    }
    sync_and_wait();
    // One of the two unread messages of Ann's thread is read elsewhere. The other keeps it unread.
    fake.mailbox().set_flags(1, &["\\Seen"]);

    sync_and_wait();

    assert!(mail_cleared_events().is_empty(), "{:?}", events());
}

#[test]
fn new_reply_in_same_sync_is_not_cleared() {
    let _guard = serial();
    let (fake, _dir) = signed_in_unread();
    {
        let mut mb = fake.mailbox();
        mb.set_flags(1, &["\\Seen"]);
        mb.add(raw(3, "ann@example.com", "Re: Hello"));
        mb.messages.last_mut().unwrap().thrid = 1001;
    }

    sync_and_wait();

    assert!(mail_cleared_events().is_empty(), "{:?}", events());
    let found = new_mail_events();
    assert_eq!(found.len(), 1, "{:?}", events());
    assert_eq!(found[0]["threads"][0]["thread_id"], 1001);
}

#[test]
fn first_sync_emits_no_mail_cleared() {
    let _guard = serial();
    let (fake, _dir) = signed_in_unread();
    assert!(mail_cleared_events().is_empty(), "{:?}", events());
    // A reset syncs from the start, as a first sync does. Ann's mail read meanwhile sends nothing.
    {
        let mut mb = fake.mailbox();
        mb.set_flags(1, &["\\Seen"]);
        mb.bump_uidvalidity();
    }

    sync_and_wait();

    assert!(mail_cleared_events().is_empty(), "{:?}", events());
}

/// New mail from a blocked sender stays out of the Smart Inbox and makes no `new_mail`. Mail
/// that a Gmail filter labels `Blocked` is not a blocked sender, so it still notifies.
#[test]
fn blocked_sender_mail_emits_no_new_mail() {
    let _guard = serial();
    let (fake, _dir) = signed_in(vec![FakeMessage::new(1, raw(1, "bad@example.com", "Old"))]);
    ok(json!({"op": "sender", "account": 1, "action": "block", "address": "bad@example.com"}));
    {
        let mut mb = fake.mailbox();
        mb.add(raw(2, "bad@example.com", "From blocked"));
        mb.add(raw(3, "deals@example.com", "Filtered"));
        mb.messages.last_mut().unwrap().labels = vec!["\\Inbox".into(), "Blocked".into()];
    }

    sync_and_wait();

    let found = new_mail_events();
    assert_eq!(found.len(), 1, "{found:?}");
    let mut subjects: Vec<&str> = found[0]["threads"]
        .as_array()
        .unwrap()
        .iter()
        .map(|t| t["subject"].as_str().unwrap())
        .collect();
    subjects.sort();
    assert_eq!(subjects, ["Filtered"]);
    find(json!({"search": "From blocked"}), "From blocked");
    assert!(
        !items(json!("smart"))
            .iter()
            .any(|row| row["subject"] == "From blocked")
    );
    find(json!("smart"), "Filtered");
}

#[test]
fn blocked_sender_images_still_blocked() {
    let _guard = serial();
    let (_fake, _dir) = signed_in(vec![FakeMessage::new(
        1,
        raw(1, "bad@example.com", "Blocked sender"),
    )]);
    let images = |row: &Value| {
        ok(json!({"op": "thread", "account": 1, "thread_id": row["thread_id"], "id": row["id"]}))
            ["messages"][0]["images"]
            .clone()
    };
    let row = find(json!("smart"), "Blocked sender");
    assert_eq!(images(&row), "allow");
    ok(json!({"op": "sender", "account": 1, "action": "block", "address": "bad@example.com"}));
    assert_eq!(images(&row), "block");
}

#[test]
fn reply_to_done_thread_emits_new_mail() {
    let _guard = serial();
    let (fake, _dir) = signed_in(vec![FakeMessage::new(
        1,
        raw(1, "ann@example.com", "Hello"),
    )]);
    let row = find(json!("smart"), "Hello");
    ok(json!({"op": "action", "account": 1, "action": "archive", "ids": [row["id"]]}));
    assert!(items(json!("smart")).is_empty());
    {
        let mut mb = fake.mailbox();
        let thread = mb.messages[0].thrid;
        mb.add(raw(2, "ann@example.com", "Re: Hello"));
        mb.messages.last_mut().unwrap().thrid = thread;
    }

    sync_and_wait();

    let found = new_mail_events();
    assert_eq!(found.len(), 1, "{found:?}");
    let threads = found[0]["threads"].as_array().unwrap();
    assert_eq!(threads.len(), 1);
    assert_eq!(threads[0]["thread_id"], row["thread_id"]);
    assert_eq!(threads[0]["subject"], "Re: Hello");
}

#[test]
fn fifty_new_messages_one_event() {
    let _guard = serial();
    let (fake, _dir) = signed_in(vec![FakeMessage::new(
        1,
        raw(1, "ann@example.com", "Hello"),
    )]);
    {
        let mut mb = fake.mailbox();
        for n in 2..52 {
            mb.add(raw(
                n,
                &format!("sender{n}@example.com"),
                &format!("News {n}"),
            ));
        }
    }

    sync_and_wait();

    let found = new_mail_events();
    assert_eq!(found.len(), 1, "{found:?}");
    assert_eq!(found[0]["threads"].as_array().unwrap().len(), 50);
}

#[test]
fn undo_after_sync_keeps_synced_flags() {
    let _guard = serial();
    let (fake, _dir) = signed_in_with(
        vec![FakeMessage::new(1, raw(1, "ann@example.com", "Hello"))],
        60_000,
    );
    let row = find(json!("smart"), "Hello");
    let token = undo_token(&ok(
        json!({"op": "action", "account": 1, "action": "archive", "ids": [row["id"]]}),
    ));
    // Another client reads the mail.
    {
        let mut mb = fake.mailbox();
        mb.modseq += 1;
        let modseq = mb.modseq;
        let m = &mut mb.messages[0];
        m.flags.push("\\Seen".into());
        m.modseq = modseq;
    }
    sync_and_wait();

    ok(json!({"op": "undo", "token": token}));
    // The sync kept the local state of the waiting change; the next one takes Gmail's flags.
    sync_and_wait();

    let back = find(json!("smart"), "Hello");
    assert_eq!(back["unread"], false);
    assert_eq!(fake.mailbox().get(1).unwrap().labels, ["\\Inbox"]);
}

#[test]
fn stacked_actions_undo_only_their_own_change() {
    let _guard = serial();
    let (fake, _dir) = signed_in_with(
        vec![
            FakeMessage::new(1, raw(1, "ann@example.com", "Hello")),
            FakeMessage::new(2, raw(2, "bob@example.com", "Plans")),
        ],
        3000,
    );
    let hello = find(json!("smart"), "Hello");
    let plans = find(json!("smart"), "Plans");

    // Done, then Pin: undo Done keeps the pin.
    let done = undo_token(&ok(
        json!({"op": "action", "account": 1, "action": "archive", "ids": [hello["id"]]}),
    ));
    ok(json!({"op": "action", "account": 1, "action": "pin", "ids": [hello["id"]]}));
    ok(json!({"op": "undo", "token": done}));
    let back = find(json!("smart"), "Hello");
    assert_eq!(back["pinned"], true);
    assert_eq!(back["section"], "pinned");

    // Done, then Trash: Trash changed the inbox label too, so Done can't be undone.
    let done = undo_token(&ok(
        json!({"op": "action", "account": 1, "action": "archive", "ids": [plans["id"]]}),
    ));
    ok(json!({"op": "action", "account": 1, "action": "trash", "ids": [plans["id"]]}));
    assert_eq!(
        error_kind(&call(json!({"op": "undo", "token": done}))),
        "gone"
    );
    assert_eq!(find(json!("trash"), "Plans")["id"], plans["id"]);

    wait_for("pin and trash on server", || {
        let mb = fake.mailbox();
        mb.get(1)
            .is_some_and(|m| m.flags.contains(&"\\Flagged".to_string()))
            && mb.trash.len() == 1
    });
    let mb = fake.mailbox();
    assert_eq!(mb.get(1).unwrap().labels, ["\\Inbox"]);
    assert!(
        !mb.commands
            .iter()
            .any(|c| c.contains("UID STORE 1 ") && c.contains("-X-GM-LABELS")),
        "{:?}",
        mb.commands
    );
}

/// The undo goes on to earlier actions on the same mail: Done, then Trash, then two undos put it back in the inbox.
#[test]
fn undo_goes_on_to_the_action_before() {
    let _guard = serial();
    let (fake, _dir) = signed_in_with(
        vec![FakeMessage::new(1, raw(1, "ann@example.com", "Hello"))],
        3000,
    );
    let id = find(json!("smart"), "Hello")["id"].clone();
    let act = |action: &str| {
        undo_token(&ok(
            json!({"op": "action", "account": 1, "action": action, "ids": [id]}),
        ))
    };

    let done = act("archive");
    let trash = act("trash");
    ok(json!({"op": "undo", "token": trash}));
    ok(json!({"op": "undo", "token": done}));
    assert_eq!(find(json!("smart"), "Hello")["id"], id);
    assert_eq!(fake.mailbox().get(1).unwrap().labels, ["\\Inbox"]);
}

#[test]
fn done_undo_then_trash_reaches_the_server_in_order() {
    let _guard = serial();
    let (fake, _dir) = signed_in_with(
        vec![FakeMessage::new(1, raw(1, "ann@example.com", "Hello"))],
        1000,
    );
    let row = find(json!("smart"), "Hello");
    let done = undo_token(&ok(
        json!({"op": "action", "account": 1, "action": "archive", "ids": [row["id"]]}),
    ));
    ok(json!({"op": "undo", "token": done}));
    ok(json!({"op": "action", "account": 1, "action": "trash", "ids": [row["id"]]}));

    wait_for("trash on server", || fake.mailbox().trash.len() == 1);
    let mb = fake.mailbox();
    assert!(
        !mb.commands
            .iter()
            .any(|c| c.starts_with("UID STORE") && c.contains("X-GM-LABELS")),
        "{:?}",
        mb.commands
    );
}

#[test]
fn done_then_pin_reaches_the_server_in_order() {
    let _guard = serial();
    let (fake, _dir) = signed_in(vec![FakeMessage::new(
        1,
        raw(1, "ann@example.com", "Hello"),
    )]);
    let row = find(json!("smart"), "Hello");
    ok(json!({"op": "action", "account": 1, "action": "archive", "ids": [row["id"]]}));
    ok(json!({"op": "action", "account": 1, "action": "pin", "ids": [row["id"]]}));

    wait_for("both on server", || {
        let mb = fake.mailbox();
        let m = mb.get(1).unwrap();
        m.labels.is_empty() && m.flags.contains(&"\\Flagged".to_string())
    });
    let mb = fake.mailbox();
    let at = |text: &str| mb.commands.iter().position(|c| c.contains(text)).unwrap();
    assert!(
        at("-X-GM-LABELS") < at("+FLAGS (\\Flagged)"),
        "{:?}",
        mb.commands
    );
}

/// An undo lives the session. A local-only action comes back after its toast; a later action on the same
/// values stops it.
#[test]
fn undo_keeps_for_the_session() {
    let _guard = serial();
    let (_fake, _dir) = signed_in(vec![FakeMessage::new(
        1,
        raw(1, "ann@example.com", "Hello"),
    )]);
    let row = find(json!("smart"), "Hello");
    let token = undo_token(&ok(
        json!({"op": "action", "account": 1, "action": "priority", "ids": [row["id"]]}),
    ));
    std::thread::sleep(Duration::from_millis(TEST_DELAY_MS + 2300));
    assert_eq!(ok(json!({"op": "undo", "token": token})), Value::Null);
    assert_ne!(find(json!("smart"), "Hello")["section"], "priority");

    let first = undo_token(&ok(
        json!({"op": "action", "account": 1, "action": "pin", "ids": [row["id"]]}),
    ));
    ok(json!({"op": "action", "account": 1, "action": "unpin", "ids": [row["id"]]}));
    assert_eq!(
        error_kind(&call(json!({"op": "undo", "token": first}))),
        "gone"
    );
}

/// Waits until the fake server has no waiting change of the account: the flush ran.
fn flushed(dir: &Path) {
    wait_for("flush", || {
        rusqlite::Connection::open(dir.join("accounts").join("1").join("mail.db"))
            .unwrap()
            .query_row("SELECT COUNT(*) FROM pending", [], |r| r.get::<_, i64>(0))
            .unwrap()
            == 0
    });
}

#[test]
fn undo_after_flush_uses_inverse() {
    let _guard = serial();
    let (fake, dir) = signed_in(vec![FakeMessage::new(
        1,
        raw(1, "ann@example.com", "Hello"),
    )]);
    let row = find(json!("smart"), "Hello");
    let token = undo_token(&ok(
        json!({"op": "action", "account": 1, "action": "archive", "ids": [row["id"]]}),
    ));
    wait_for("archive on server", || {
        fake.mailbox().get(1).unwrap().labels.is_empty()
    });
    flushed(&dir);
    assert_eq!(ok(json!({"op": "undo", "token": token})), Value::Null);
    find(json!("smart"), "Hello");
    wait_for("inbox on server", || {
        fake.mailbox()
            .get(1)
            .unwrap()
            .labels
            .contains(&"\\Inbox".to_string())
    });
    assert!(
        fake.mailbox()
            .commands
            .iter()
            .any(|c| c.contains("+X-GM-LABELS (\\Inbox)"))
    );
}

#[test]
fn untrash_restores_inbox() {
    let _guard = serial();
    let (fake, dir) = signed_in(vec![FakeMessage::new(
        1,
        raw(1, "ann@example.com", "Hello"),
    )]);
    let row = find(json!("smart"), "Hello");
    let token = undo_token(&ok(
        json!({"op": "action", "account": 1, "action": "trash", "ids": [row["id"]]}),
    ));
    wait_for("trash on server", || fake.mailbox().trash.len() == 1);
    flushed(&dir);
    assert_eq!(ok(json!({"op": "undo", "token": token})), Value::Null);
    find(json!("smart"), "Hello");
    wait_for("back from trash", || {
        let mb = fake.mailbox();
        mb.trash.is_empty()
            && mb
                .messages
                .iter()
                .any(|m| m.labels.contains(&"\\Inbox".to_string()))
    });
    flushed(&dir);
    // The new All Mail UID came back with the reply.
    let uid = fake.mailbox().messages[0].uid;
    assert_ne!(uid, 1);
    assert_eq!(account_store(&dir).uids().unwrap(), [uid]);
}

#[test]
fn late_undo_trash_from_done_stays_done() {
    let _guard = serial();
    let (fake, dir) = signed_in(vec![FakeMessage::new(
        1,
        raw(1, "ann@example.com", "Hello"),
    )]);
    let row = find(json!("smart"), "Hello");
    ok(json!({"op": "action", "account": 1, "action": "archive", "ids": [row["id"]]}));
    flushed(&dir);
    let token = undo_token(&ok(
        json!({"op": "action", "account": 1, "action": "trash", "ids": [row["id"]]}),
    ));
    wait_for("trash on server", || fake.mailbox().trash.len() == 1);
    flushed(&dir);
    assert_eq!(ok(json!({"op": "undo", "token": token})), Value::Null);
    find(json!("done"), "Hello");
    wait_for("back from trash", || fake.mailbox().trash.is_empty());
    flushed(&dir);
    assert!(
        fake.mailbox().messages[0].labels.is_empty(),
        "{:?}",
        fake.mailbox().messages[0].labels
    );
    assert!(
        items(json!("smart"))
            .iter()
            .all(|s| s["subject"] != "Hello")
    );
}

#[test]
fn late_undo_move_removes_label() {
    let _guard = serial();
    let (fake, dir) = signed_in(vec![FakeMessage::new(
        1,
        raw(1, "ann@example.com", "Hello"),
    )]);
    let row = find(json!("smart"), "Hello");
    let token = undo_token(&ok(
        json!({"op": "move", "account": 1, "ids": [row["id"]], "label": "Work"}),
    ));
    flushed(&dir);
    assert!(
        fake.mailbox()
            .get(1)
            .unwrap()
            .labels
            .contains(&"Work".to_string())
    );
    assert_eq!(ok(json!({"op": "undo", "token": token})), Value::Null);
    find(json!("smart"), "Hello");
    flushed(&dir);
    let labels = fake.mailbox().get(1).unwrap().labels.clone();
    assert!(!labels.contains(&"Work".to_string()), "{labels:?}");
    assert!(labels.contains(&"\\Inbox".to_string()), "{labels:?}");
}

/// Report spam, flush, undo -> back in the inbox on the server; not spam, flush, undo -> back in Spam.
#[test]
fn late_undo_spam_round_trip() {
    let _guard = serial();
    let (fake, dir) = signed_in(vec![FakeMessage::new(
        1,
        raw(1, "ann@example.com", "Hello"),
    )]);
    let row = find(json!("smart"), "Hello");
    let token = undo_token(&ok(
        json!({"op": "action", "account": 1, "action": "report_spam", "ids": [row["id"]]}),
    ));
    wait_for("moved to Spam", || fake.mailbox().spam.len() == 1);
    flushed(&dir);
    assert_eq!(ok(json!({"op": "undo", "token": token})), Value::Null);
    find(json!("smart"), "Hello");
    wait_for("back from Spam", || {
        let mb = fake.mailbox();
        mb.spam.is_empty()
            && mb
                .messages
                .iter()
                .any(|m| m.labels.contains(&"\\Inbox".to_string()))
    });
    flushed(&dir);

    let row = find(json!("smart"), "Hello");
    ok(json!({"op": "action", "account": 1, "action": "report_spam", "ids": [row["id"]]}));
    wait_for("moved to Spam again", || fake.mailbox().spam.len() == 1);
    flushed(&dir);
    sync_and_wait();
    let spam = find(json!("spam"), "Hello");
    let token = undo_token(&ok(
        json!({"op": "action", "account": 1, "action": "not_spam", "ids": [spam["id"]]}),
    ));
    wait_for("out of Spam", || fake.mailbox().spam.is_empty());
    flushed(&dir);
    assert_eq!(ok(json!({"op": "undo", "token": token})), Value::Null);
    find(json!("spam"), "Hello");
    wait_for("back in Spam", || fake.mailbox().spam.len() == 1);
}

#[cfg(feature = "test-fixtures")]
#[test]
fn sender_op_takes_many_addresses_with_one_token() {
    let _guard = serial();
    let dir = seeded();
    let before = items(json!("smart"));
    let new_senders = items(json!("new_senders"));

    let token = undo_token(&ok(json!({
        "op": "sender", "account": 1, "action": "block",
        "addresses": ["alice@example.com", "bob@example.com"],
    })));
    assert!(sender_row(&dir, "alice@example.com").blocked);
    assert!(sender_row(&dir, "bob@example.com").blocked);
    let kept: Vec<Value> = before
        .iter()
        .filter(|row| {
            row["from_address"] != "alice@example.com" && row["from_address"] != "bob@example.com"
        })
        .cloned()
        .collect();
    assert_eq!(items(json!("smart")), kept);
    ok(json!({"op": "undo", "token": token}));
    assert!(!sender_row(&dir, "alice@example.com").blocked);
    assert!(!sender_row(&dir, "bob@example.com").blocked);
    assert_eq!(items(json!("smart")), before);

    let token = undo_token(&ok(json!({
        "op": "sender", "account": 1, "action": "accept",
        "addresses": [new_senders[0]["from_address"]],
    })));
    assert!(items(json!("new_senders")).is_empty());
    ok(json!({"op": "undo", "token": token}));
    assert_eq!(items(json!("new_senders")), new_senders);

    let reply = call(json!({"op": "sender", "account": 1, "action": "block", "addresses": []}));
    assert_eq!(error_kind(&reply), "invalid");
}

#[cfg(feature = "test-fixtures")]
#[test]
fn sender_op_dedupes_addresses_without_case() {
    let _guard = serial();
    let dir = seeded();

    let token = undo_token(&ok(json!({
        "op": "sender", "account": 1, "action": "block",
        "addresses": ["alice@example.com", "ALICE@example.com"],
    })));
    assert!(sender_row(&dir, "alice@example.com").blocked);
    ok(json!({"op": "undo", "token": token}));
    assert!(!sender_row(&dir, "alice@example.com").blocked);
}

#[test]
fn sweep_skips_rows_that_are_still_moving() {
    let _guard = serial();
    let (fake, _dir) = signed_in(vec![
        FakeMessage::new(1, raw(1, "ann@example.com", "Hello")),
        FakeMessage::new(2, raw(2, "bob@example.com", "Plans")),
    ]);
    fake.mailbox().refuse = Some(("UID SEARCH X-GM-MSGID".into(), "[UNAVAILABLE] Later".into()));
    let row = find(json!("smart"), "Hello");
    ok(json!({"op": "action", "account": 1, "action": "report_spam", "ids": [row["id"]]}));
    ok(
        json!({"op": "action", "account": 1, "action": "not_spam", "ids": [find(json!("spam"), "Hello")["id"]]}),
    );

    undo_token(&ok(json!({"op": "sweep", "section": "people"})));

    let left: Vec<Value> = items(json!("smart"))
        .into_iter()
        .map(|s| s["subject"].clone())
        .collect();
    assert_eq!(left, [json!("Hello")]);
    assert_eq!(find(json!("done"), "Plans")["thread_count"], 1);
}

// =========================================================================
// GMAIL DRAFTS (TASK 9)
// =========================================================================

/// Signs in to a fake IMAP server with one inbox message from Ann, and to a fake SMTP server. The password of the
/// account is the SMTP password when `smtp_ok` is true, else SMTP refuses it (IMAP takes any password).
fn drafts_account(smtp_ok: bool) -> (FakeImap, FakeSmtp, TempDir) {
    let fake = FakeImap::start(FakeMailbox::new(vec![FakeMessage::new(
        1,
        raw(1, "ann@example.com", "Hello"),
    )]));
    let smtp = FakeSmtp::start();
    let dir = open_with_smtp(&fake, smtp.port);
    let password = if smtp_ok {
        SMTP_PASSWORD
    } else {
        "wrongwrongwrong1"
    };
    sign_in("me@example.com", password);
    wait_for("first sync", || items(json!("smart")).len() == 1);
    (fake, smtp, dir)
}

/// The drafts on the fake server: Gmail id and raw text.
fn server_drafts(fake: &FakeImap) -> Vec<(u64, String)> {
    fake.mailbox()
        .messages
        .iter()
        .filter(|m| m.labels.iter().any(|l| l == "\\Draft"))
        .map(|m| (m.msgid, String::from_utf8_lossy(&m.raw).into_owned()))
        .collect()
}

fn save_draft(body: &str, draft_id: Option<&str>, reply_to: Option<i64>) -> String {
    let reply = ok(json!({
        "op": "draft_save", "account": 1, "draft_id": draft_id, "kind": "new",
        "to": ["bob@example.com"], "cc": [], "bcc": ["hidden@example.com"],
        "subject": "Plans", "body": body, "quote": "", "quote_shown": false, "reply_to_id": reply_to,
    }));
    reply["draft_id"].as_str().unwrap().to_owned()
}

#[test]
fn draft_save_appends_and_returns_id() {
    let _guard = serial();
    let (fake, _smtp, _dir) = drafts_account(true);
    let ann = items(json!("smart"))[0]["id"].as_i64().unwrap();

    let id = save_draft("First words", None, Some(ann));

    let drafts = server_drafts(&fake);
    assert_eq!(drafts.len(), 1);
    assert_eq!(drafts[0].0.to_string(), id);
    let message = fake.mailbox().messages.last().unwrap().clone();
    assert!(
        message.flags.contains(&"\\Draft".to_string()),
        "{message:?}"
    );
    assert!(
        drafts[0].1.contains("In-Reply-To: <m1@example.com>"),
        "{}",
        drafts[0].1
    );
    assert!(
        drafts[0].1.contains("Bcc: hidden@example.com"),
        "{}",
        drafts[0].1
    );
    let listed = items(json!("drafts"));
    assert_eq!(listed.len(), 1);
    assert_eq!(listed[0]["to"], json!(["bob@example.com"]));
    assert_eq!(listed[0]["draft_id"], id);
    assert_eq!(listed[0]["to_address"], "bob@example.com");
    // The draft is in Ann's thread, but it shows only in Drafts.
    assert_eq!(items(json!("smart")).len(), 1);
    assert_eq!(items(json!("smart"))[0]["thread_count"], 1);
}

#[test]
fn draft_save_replaces_previous_append_first() {
    let _guard = serial();
    let (fake, _smtp, _dir) = drafts_account(true);
    let first = save_draft("One", None, None);
    fake.mailbox().commands.clear();

    let second = save_draft("One two", Some(&first), None);

    let commands = fake.mailbox().commands.clone();
    let at = |prefix: &str| {
        commands
            .iter()
            .position(|c| c.starts_with(prefix))
            .unwrap_or_else(|| panic!("no {prefix}: {commands:?}"))
    };
    assert!(at("APPEND") < at("UID STORE"), "{commands:?}");
    assert!(at("UID STORE") < at("UID EXPUNGE"), "{commands:?}");
    let drafts = server_drafts(&fake);
    assert_eq!(drafts.len(), 1);
    assert_eq!(drafts[0].0.to_string(), second);
    assert!(drafts[0].1.contains("One two"));
    let listed = items(json!("drafts"));
    assert_eq!(listed.len(), 1);
    assert_eq!(listed[0]["snippet"], "One two");
}

#[test]
fn failed_delete_of_old_draft_is_retried() {
    let _guard = serial();
    let (fake, _smtp, dir) = drafts_account(true);
    let first = save_draft("One", None, None);
    fake.mailbox().refuse = Some(("UID EXPUNGE".into(), "[CANNOT] no".into()));

    let second = save_draft("One two", Some(&first), None);

    assert_eq!(server_drafts(&fake).len(), 2);
    let store = Store::open(&dir.join("accounts").join("1").join("mail.db")).unwrap();
    assert!(
        store.next_due().unwrap().is_some(),
        "no waiting DeleteDraft"
    );
    // The old copy does not come back with a sync while its delete waits.
    assert_eq!(items(json!("drafts")).len(), 1);
    fake.mailbox().refuse = None;
    ok(json!({"op": "sync_now"}));
    wait_for("old draft deleted", || server_drafts(&fake).len() == 1);
    assert_eq!(server_drafts(&fake)[0].0.to_string(), second);
    wait_for("queue empty", || store.next_due().unwrap().is_none());
    assert_eq!(items(json!("drafts")).len(), 1);
}

#[test]
fn send_deletes_draft_after_smtp_success() {
    let _guard = serial();
    let (fake, smtp, _dir) = drafts_account(true);
    let id = save_draft("Ready", None, None);

    ok(
        json!({"op": "send", "account": 1, "to": ["bob@example.com"], "subject": "Plans", "body": "Ready", "draft_id": id}),
    );

    wait_for("delivery", || smtp.delivered() == 1);
    assert!(smtp.transcript().contains("RCPT TO:<bob@example.com>"));
    wait_for("draft deleted", || server_drafts(&fake).is_empty());
    assert!(items(json!("drafts")).is_empty());
}

#[test]
fn send_failure_keeps_draft() {
    let _guard = serial();
    let (fake, smtp, _dir) = drafts_account(true);
    smtp.down.store(true, Ordering::SeqCst);
    let id = save_draft("Ready", None, None);

    ok(
        json!({"op": "send", "account": 1, "to": ["bob@example.com"], "subject": "Plans", "body": "Ready", "draft_id": id}),
    );

    wait_for("send_failed", || {
        has_event(&json!({"event": "send_failed", "kind": "network"}))
    });
    assert_eq!(server_drafts(&fake).len(), 1);
    assert_eq!(items(json!("drafts")).len(), 1);
}

#[test]
fn draft_open_gives_fields_and_source() {
    let _guard = serial();
    let (_fake, _smtp, _dir) = drafts_account(true);
    let ann = items(json!("smart"))[0]["id"].as_i64().unwrap();
    let id = save_draft("Line one\nLine two", None, Some(ann));
    let row = items(json!("drafts"))[0]["id"].as_i64().unwrap();

    let draft = ok(json!({"op": "draft_open", "account": 1, "id": row}));

    assert_eq!(draft["kind"], "reply");
    assert_eq!(draft["source_id"], ann);
    assert_eq!(draft["to"], json!(["bob@example.com"]));
    assert_eq!(draft["bcc"], json!(["hidden@example.com"]));
    assert_eq!(draft["subject"], "Plans");
    assert_eq!(draft["body"], "Line one\nLine two");
    assert_eq!(draft["draft_id"], id);
    // Only drafts open in compose.
    assert_eq!(
        error_kind(&call(json!({"op": "draft_open", "account": 1, "id": ann}))),
        "invalid"
    );
}

/// Saves a reply or forward draft of `source` as the app does: the body, and the quote box text with
/// `quote_shown: false`. Gives the draft row.
fn save_quoted_draft(kind: &str, source: i64, body: &str, quote: &str) -> i64 {
    let (reply_to, forward) = match kind {
        "forward" => (None, Some(source)),
        _ => (Some(source), None),
    };
    ok(json!({
        "op": "draft_save", "account": 1, "kind": kind,
        "to": ["bob@example.com"], "subject": "Plans", "body": body, "quote": quote, "quote_shown": false,
        "reply_to_id": reply_to, "forward_id": forward,
    }));
    items(json!("drafts"))[0]["id"].as_i64().unwrap()
}

#[test]
fn draft_open_splits_trailing_quote() {
    let _guard = serial();
    let (_fake, _smtp, _dir) = drafts_account(true);
    let ann = items(json!("smart"))[0]["id"].as_i64().unwrap();
    for kind in ["reply", "forward"] {
        let quote = ok(json!({"op": "compose", "account": 1, "kind": kind, "id": ann}))["quote"]
            .as_str()
            .unwrap()
            .to_owned();
        assert!(!quote.is_empty(), "{kind}");
        let row = save_quoted_draft(kind, ann, "Hi", &quote);

        let draft = ok(json!({"op": "draft_open", "account": 1, "id": row}));

        assert_eq!(draft["body"], "Hi", "{kind}");
        assert_eq!(draft["quote"], quote.as_str(), "{kind}");
        assert_eq!(draft["kind"], kind);
        assert_eq!(draft["source_id"], ann, "{kind}");
        ok(json!({"op": "draft_delete", "account": 1, "draft_id": draft["draft_id"]}));
    }
}

#[test]
fn reopened_forward_keeps_only_chosen_attachments() {
    let _guard = serial();
    let report = "From: Ann <ann@example.com>\r\nTo: me@example.com\r\nSubject: Report\r\n\
                  Date: Mon, 01 Jan 2024 10:00:01 +0000\r\nMessage-ID: <m1@example.com>\r\n\
                  Content-Type: multipart/mixed; boundary=\"mix\"\r\n\r\n\
                  --mix\r\nContent-Type: text/plain; charset=utf-8\r\n\r\nSee attached.\r\n\
                  --mix\r\nContent-Type: application/pdf; name=\"report.pdf\"\r\n\
                  Content-Disposition: attachment; filename=\"report.pdf\"\r\n\
                  Content-Transfer-Encoding: base64\r\n\r\nJVBERi0xLjQK\r\n--mix--\r\n";
    let fake = FakeImap::start(FakeMailbox::new(vec![FakeMessage::new(1, report)]));
    let smtp = FakeSmtp::start();
    let _dir = open_with_smtp(&fake, smtp.port);
    sign_in("me@example.com", SMTP_PASSWORD);
    wait_for("first sync", || items(json!("smart")).len() == 1);
    let ann = items(json!("smart"))[0]["id"].as_i64().unwrap();
    let forward = ok(json!({"op": "compose", "account": 1, "kind": "forward", "id": ann}));
    assert_eq!(forward["attachments"][0]["name"], "report.pdf");
    let row = save_quoted_draft("forward", ann, "Hi", forward["quote"].as_str().unwrap());

    let draft = ok(json!({"op": "draft_open", "account": 1, "id": row}));

    assert_eq!(draft["kind"], "forward");
    assert_eq!(draft["body"], "Hi");
    // The draft was saved with no attachment chosen (R4: the user removed it).
    assert_eq!(draft["attachments"], json!([]));
}

#[test]
fn draft_open_keeps_edited_quote_in_body() {
    let _guard = serial();
    let (_fake, _smtp, _dir) = drafts_account(true);
    let ann = items(json!("smart"))[0]["id"].as_i64().unwrap();
    let quote = ok(json!({"op": "compose", "account": 1, "kind": "reply", "id": ann}))["quote"]
        .as_str()
        .unwrap()
        .replace("> ", "> edited ");
    let row = save_quoted_draft("reply", ann, "Hi", &quote);

    let draft = ok(json!({"op": "draft_open", "account": 1, "id": row}));

    assert_eq!(draft["quote"], "");
    assert_eq!(draft["body"], format!("Hi\n\n{quote}"));
}

#[test]
fn send_with_reopened_draft_has_quote_once() {
    let _guard = serial();
    let (_fake, smtp, _dir) = drafts_account(true);
    let ann = items(json!("smart"))[0]["id"].as_i64().unwrap();
    let quote = ok(json!({"op": "compose", "account": 1, "kind": "reply", "id": ann}))["quote"]
        .as_str()
        .unwrap()
        .to_owned();
    let row = save_quoted_draft("reply", ann, "Hi", &quote);
    let draft = ok(json!({"op": "draft_open", "account": 1, "id": row}));
    assert_eq!(draft["body"], "Hi");

    ok(json!({
        "op": "send", "account": 1, "to": ["bob@example.com"], "subject": "Plans",
        "body": draft["body"], "quote": draft["quote"], "quote_shown": false,
        "reply_to_id": draft["source_id"], "draft_id": draft["draft_id"],
    }));

    // The text part has the quote lines as "> ", the HTML part as "&gt; ".
    wait_for("delivery", || smtp.delivered() == 1);
    let transcript = smtp.transcript();
    assert_eq!(
        transcript.matches("> Body of message 1").count(),
        1,
        "{transcript}"
    );
}

#[test]
fn send_with_reopened_forward_has_quote_once() {
    let _guard = serial();
    let (_fake, smtp, _dir) = drafts_account(true);
    let ann = items(json!("smart"))[0]["id"].as_i64().unwrap();
    let quote = ok(json!({"op": "compose", "account": 1, "kind": "forward", "id": ann}))["quote"]
        .as_str()
        .unwrap()
        .to_owned();
    let row = save_quoted_draft("forward", ann, "Hi", &quote);
    let draft = ok(json!({"op": "draft_open", "account": 1, "id": row}));
    assert_eq!(draft["body"], "Hi");
    assert_eq!(draft["attachments"], json!([]));

    ok(json!({
        "op": "send", "account": 1, "to": ["bob@example.com"], "subject": "Fwd: Hello",
        "body": draft["body"], "quote": draft["quote"], "quote_shown": false,
        "forward_id": draft["source_id"], "draft_id": draft["draft_id"],
    }));

    wait_for("delivery", || smtp.delivered() == 1);
    let transcript = smtp.transcript();
    let text = &transcript[..transcript.find("text/html").unwrap()];
    assert_eq!(
        text.matches("---------- Forwarded message ----------")
            .count(),
        1,
        "{transcript}"
    );
    assert!(!transcript.contains("X-Leaf-Forward"), "{transcript}");
}

// =========================================================================
// GMAIL DRAFTS: FIX ROUND 1
// =========================================================================

#[test]
fn lost_append_reply_does_not_make_two_drafts() {
    let _guard = serial();
    let (fake, _smtp, _dir) = drafts_account(true);
    let first = save_draft("One", None, None);
    // Gmail stores the draft, but the connection ends before the OK.
    fake.mailbox().cut_append = Some(false);

    let second = save_draft("One two", Some(&first), None);

    let drafts = server_drafts(&fake);
    assert_eq!(drafts.len(), 1, "{drafts:?}");
    assert_eq!(drafts[0].0.to_string(), second);
    assert!(drafts[0].1.contains("One two"));
    let appends = fake
        .mailbox()
        .commands
        .iter()
        .filter(|c| c.starts_with("APPEND"))
        .count();
    assert_eq!(appends, 2, "the save appended again after the lost reply");
    assert_eq!(items(json!("drafts")).len(), 1);
}

#[test]
fn bye_after_append_ok_still_gives_the_draft() {
    let _guard = serial();
    let (fake, _smtp, _dir) = drafts_account(true);
    let first = save_draft("One", None, None);
    // The OK of the APPEND comes, then the server ends the connection.
    fake.mailbox().cut_append = Some(true);

    let second = save_draft("One two", Some(&first), None);

    let drafts = server_drafts(&fake);
    assert_eq!(drafts.len(), 1, "{drafts:?}");
    assert_eq!(drafts[0].0.to_string(), second);
    let listed = items(json!("drafts"));
    assert_eq!(listed.len(), 1);
    assert_eq!(listed[0]["draft_id"], second);
}

#[test]
fn draft_keeps_unfinished_addresses_and_thread_headers() {
    let _guard = serial();
    let (fake, _smtp, _dir) = drafts_account(true);
    let reply = ok(json!({
        "op": "draft_save", "account": 1, "kind": "new",
        "to": ["bob@example.com"], "subject": "Re: Old", "body": "Hi",
        "unfinished": {"to": ["carol@exa"], "cc": ["Zoë"]},
        "in_reply_to": "gone@example.com", "references": ["root@example.com", "gone@example.com"],
    }));
    let id = reply["draft_id"].as_str().unwrap().to_owned();
    let raw = server_drafts(&fake)[0].1.clone();
    assert!(raw.contains("In-Reply-To: <gone@example.com>"), "{raw}");
    assert!(
        raw.contains("References: <root@example.com> <gone@example.com>"),
        "{raw}"
    );
    assert!(raw.contains("@leaf.draft>"), "{raw}");
    let row = items(json!("drafts"))[0]["id"].as_i64().unwrap();

    let draft = ok(json!({"op": "draft_open", "account": 1, "id": row}));

    assert_eq!(draft["to"], json!(["bob@example.com", "carol@exa"]));
    assert_eq!(draft["cc"], json!(["Zoë"]));
    assert_eq!(draft["kind"], "new");
    assert_eq!(draft["in_reply_to"], "gone@example.com");
    assert_eq!(
        draft["references"],
        json!(["root@example.com", "gone@example.com"])
    );
    assert_eq!(draft["draft_id"], id);
}

#[test]
fn send_of_reopened_reply_keeps_its_thread_headers() {
    let _guard = serial();
    let (_fake, smtp, _dir) = drafts_account(true);

    // The answered message is not stored, so only the draft's own headers can thread the reply.
    ok(json!({
        "op": "send", "account": 1, "to": ["bob@example.com"], "subject": "Re: Old", "body": "Hi",
        "in_reply_to": "gone@example.com", "references": ["root@example.com", "gone@example.com"],
    }));

    wait_for("delivery", || smtp.delivered() == 1);
    let transcript = smtp.transcript();
    assert!(
        transcript.contains("In-Reply-To: <gone@example.com>"),
        "{transcript}"
    );
    assert!(
        transcript.contains("References: <root@example.com> <gone@example.com>"),
        "{transcript}"
    );
}

/// A message of `raw` with another body and content type.
fn raw_body(n: u32, subject: &str, content_type: &str, body: &str) -> Vec<u8> {
    String::from_utf8(raw(n, "codes@example.com", subject))
        .unwrap()
        .replace(
            "Content-Type: text/plain",
            &format!("Content-Type: {content_type}"),
        )
        .replace(&format!("Body of message {n}\r\n"), body)
        .into_bytes()
}

/// The `code_text` of each thread of the one `new_mail` event, by subject.
fn code_texts() -> BTreeMap<String, String> {
    let found = new_mail_events();
    assert_eq!(found.len(), 1, "{found:?}");
    found[0]["threads"]
        .as_array()
        .unwrap()
        .iter()
        .map(|t| {
            (
                t["subject"].as_str().unwrap().to_owned(),
                t["code_text"].as_str().unwrap().to_owned(),
            )
        })
        .collect()
}

#[test]
fn new_mail_code_text_drops_quoted_text() {
    let _guard = serial();
    let (fake, _dir) = signed_in(vec![FakeMessage::new(
        1,
        raw(1, "ann@example.com", "Hello"),
    )]);
    {
        let mut mb = fake.mailbox();
        mb.add(raw_body(
            2,
            "Re: Plain",
            "text/plain",
            "Thanks, it works now.\r\n\r\nOn Mon, Jan 1, 2024 at 10:00 AM Codes <codes@\r\nexample.com> wrote:\r\n\
             Your code 999999\r\n> Your code 999999\r\n",
        ));
        mb.add(raw_body(
            3,
            "Re: Arrows",
            "text/plain",
            "Thanks.\r\n> Your code 999999\r\n",
        ));
        mb.add(raw_body(
            4,
            "Re: Html",
            "text/html",
            "<div>Thanks, it works now.</div><div class=\"gmail_quote\"><div class=\"gmail_attr\">On Mon wrote:</div>\
             <div>Your code 999999</div></div><blockquote>code 999999</blockquote>\r\n",
        ));
    }

    sync_and_wait();

    let texts = code_texts();
    assert_eq!(texts.len(), 3, "{texts:?}");
    for (subject, text) in &texts {
        assert!(!text.contains("999999"), "{subject}: {text:?}");
        assert!(text.contains("Thanks"), "{subject}: {text:?}");
        assert!(!text.contains("On Mon"), "{subject}: {text:?}");
    }
}

#[test]
fn new_mail_code_text_has_subject_and_body() {
    let _guard = serial();
    let (fake, _dir) = signed_in(vec![FakeMessage::new(
        1,
        raw(1, "ann@example.com", "Hello"),
    )]);
    let long = "word ".repeat(1000);
    {
        let mut mb = fake.mailbox();
        mb.add(raw_body(
            2,
            "Your sign-in code",
            "text/plain",
            &format!("Your verification code is 482913\r\n{long}\r\n"),
        ));
    }

    sync_and_wait();

    let text = &code_texts()["Your sign-in code"];
    assert!(
        text.starts_with("Your sign-in code\nYour verification code is 482913\n"),
        "{text:?}"
    );
    assert_eq!(text.chars().count(), 2000);
}

/// Each thread of `new_mail` gives the send time of its newest message, so the app copies a code only from fresh
/// mail.
#[test]
fn new_mail_gives_message_date() {
    let _guard = serial();
    let (fake, _dir) = signed_in(vec![FakeMessage::new(
        1,
        raw(1, "ann@example.com", "Hello"),
    )]);
    fake.mailbox().add(raw_body(
        2,
        "Your sign-in code",
        "text/plain",
        "Your verification code is 482913\r\n",
    ));

    sync_and_wait();

    let found = new_mail_events();
    assert_eq!(found.len(), 1, "{found:?}");
    // Mon, 01 Jan 2024 10:00:02 +0000
    assert_eq!(found[0]["threads"][0]["date"].as_i64(), Some(1_704_103_202));
}

// =========================================================================
// UNDO SEND (V6 TASK 5)
// =========================================================================

/// The config of an online core with a fake SMTP server. `hold_ms` replaces the Undo Send Timer; `None` keeps it.
fn held_config(dir: &Path, imap_port: u16, smtp_port: u16, hold_ms: Option<u64>) -> Value {
    let mut config = json!({
        "data_dir": dir,
        "offline": false,
        "google": no_google(),
        "credentials": "memory",
        "idle": false,
        "sync_interval_secs": 60,
        "imap": {"host": "127.0.0.1", "port": imap_port, "tls": false},
        "smtp": {"host": "127.0.0.1", "port": smtp_port, "tls": false},
    });
    if let Some(ms) = hold_ms {
        config["send_hold_ms"] = json!(ms);
    }
    config
}

/// Signs in with the SMTP password to a fake IMAP server with one inbox message from Ann, with a send hold of
/// `hold_ms`.
fn held_account(hold_ms: Option<u64>) -> (FakeImap, FakeSmtp, TempDir) {
    let fake = FakeImap::start(FakeMailbox::new(vec![FakeMessage::new(
        1,
        raw(1, "ann@example.com", "Hello"),
    )]));
    let smtp = FakeSmtp::start();
    let dir = temp_dir();
    assert_eq!(open(held_config(&dir, fake.port, smtp.port, hold_ms)), 0);
    sign_in("me@example.com", SMTP_PASSWORD);
    wait_for("first sync", || items(json!("smart")).len() == 1);
    (fake, smtp, dir)
}

/// Replies to Ann's message, with a Bcc, and gives the reply of `send`.
fn reply_to_ann(draft_id: Option<&str>) -> Value {
    let ann = find(json!("smart"), "Hello")["id"].clone();
    ok(json!({
        "op": "send", "account": 1, "to": ["bob@example.com"], "bcc": ["hidden@example.com"],
        "subject": "Re: Hello", "body": "On my way", "reply_to_id": ann, "draft_id": draft_id,
    }))
}

/// The store of account 1.
fn account_store(dir: &Path) -> Store {
    Store::open(&dir.join("accounts").join("1").join("mail.db")).unwrap()
}

/// The messages of Ann's thread, as the reader gets them.
fn ann_thread() -> Vec<Value> {
    let thread = find(json!("smart"), "Hello")["thread_id"].clone();
    ok(json!({"op": "thread", "account": 1, "thread_id": thread}))["messages"]
        .as_array()
        .unwrap()
        .clone()
}

/// The Gmail id of a stored message, as the store keeps it: negative for an outbox row.
fn stored_msgid(dir: &Path, id: &Value) -> i64 {
    account_store(dir)
        .gm_msgid(id.as_i64().unwrap())
        .unwrap()
        .unwrap() as i64
}

/// The `Message-ID` line of a stored message.
#[cfg(feature = "test-fixtures")]
fn stored_message_id(dir: &Path, id: &Value) -> String {
    let raw = account_store(dir)
        .raw(id.as_i64().unwrap())
        .unwrap()
        .unwrap();
    String::from_utf8_lossy(&raw)
        .lines()
        .find(|l| l.to_ascii_lowercase().starts_with("message-id:"))
        .unwrap_or_else(|| panic!("no Message-ID: {}", String::from_utf8_lossy(&raw)))
        .to_owned()
}

/// The number of held sends in the queue of account 1.
#[cfg(feature = "test-fixtures")]
fn pending_sends(dir: &Path) -> i64 {
    rusqlite::Connection::open(dir.join("accounts").join("1").join("mail.db"))
        .unwrap()
        .query_row(
            "SELECT COUNT(*) FROM pending WHERE action = 'send'",
            [],
            |r| r.get(0),
        )
        .unwrap()
}

#[cfg(feature = "test-fixtures")]
fn send_failed_events() -> Vec<Value> {
    events()
        .iter()
        .filter(|e| e["event"] == "send_failed")
        .cloned()
        .collect()
}

#[test]
fn send_holds_and_stores_outbox_row() {
    let _guard = serial();
    let (_fake, smtp, dir) = held_account(None);

    let reply = reply_to_ann(None);

    assert!(reply["undo"].is_u64(), "{reply}");
    assert_eq!(reply["hold_ms"], 5000);
    assert_eq!(smtp.delivered(), 0);
    let messages = ann_thread();
    assert_eq!(messages.len(), 2, "{messages:?}");
    let outbox = &messages[1];
    assert!(stored_msgid(&dir, &outbox["id"]) < 0);
    assert_eq!(outbox["unread"], false);
    assert_eq!(outbox["from_address"], "me@example.com");
    assert!(
        items(json!("sent"))
            .iter()
            .any(|s| s["subject"] == "Re: Hello")
    );
}

#[cfg(feature = "test-fixtures")]
#[test]
fn held_send_delivers_after_hold() {
    let _guard = serial();
    let (fake, smtp, dir) = held_account(Some(200));
    let draft = save_draft("On my way", None, None);
    assert_eq!(server_drafts(&fake).len(), 1);

    reply_to_ann(Some(&draft));
    std::thread::sleep(Duration::from_millis(600));

    wait_for("delivery", || smtp.delivered() == 1);
    let text = smtp.transcript();
    assert!(text.contains("RCPT TO:<hidden@example.com>"), "{text}");
    assert!(!text.contains("Bcc:"), "{text}");
    let outbox = ann_thread()[1]["id"].clone();
    let message_id = stored_message_id(&dir, &outbox);
    assert!(text.contains(&message_id), "{message_id} not in {text}");
    wait_for("draft deleted", || server_drafts(&fake).is_empty());
    std::thread::sleep(Duration::from_millis(400));
    assert_eq!(smtp.delivered(), 1);
}

#[cfg(feature = "test-fixtures")]
#[test]
fn undo_before_due_sends_nothing() {
    let _guard = serial();
    let (_fake, smtp, dir) = held_account(Some(1000));
    let token = undo_token(&reply_to_ann(None));
    assert_eq!(ann_thread().len(), 2);

    events().clear();
    assert_eq!(ok(json!({"op": "undo", "token": token})), Value::Null);

    assert!(has_event(&json!({"event": "changed"})));
    assert_eq!(ann_thread().len(), 1);
    assert_eq!(pending_sends(&dir), 0);
    std::thread::sleep(Duration::from_millis(2000));
    assert_eq!(smtp.delivered(), 0);
    assert!(smtp.transcript().is_empty());
}

#[cfg(feature = "test-fixtures")]
#[test]
fn undo_after_delivery_is_gone() {
    let _guard = serial();
    let (_fake, smtp, _dir) = held_account(Some(200));
    let token = undo_token(&reply_to_ann(None));

    wait_for("delivery", || smtp.delivered() == 1);

    assert_eq!(
        error_kind(&call(json!({"op": "undo", "token": token}))),
        "gone"
    );
    assert_eq!(ann_thread().len(), 2);
}

#[cfg(feature = "test-fixtures")]
#[test]
fn held_send_survives_restart_and_sends_once() {
    let _guard = serial();
    let (fake, smtp, dir) = held_account(Some(2000));
    smtp.down.store(true, Ordering::SeqCst);
    reply_to_ann(None);

    // The close tries the send, and the server is down.
    mail_close();
    assert_eq!(smtp.delivered(), 0);

    smtp.down.store(false, Ordering::SeqCst);
    assert_eq!(open(held_config(&dir, fake.port, smtp.port, Some(2000))), 0);
    sign_in("me@example.com", SMTP_PASSWORD);
    wait_for("delivery after restart", || smtp.delivered() == 1);
    mail_close();

    assert_eq!(open(held_config(&dir, fake.port, smtp.port, Some(2000))), 0);
    sign_in("me@example.com", SMTP_PASSWORD);
    sync_and_wait();
    std::thread::sleep(Duration::from_millis(500));
    assert_eq!(smtp.delivered(), 1);
}

#[cfg(feature = "test-fixtures")]
#[test]
fn network_failure_keeps_send_queued() {
    let _guard = serial();
    let (_fake, smtp, dir) = held_account(Some(200));
    smtp.down.store(true, Ordering::SeqCst);

    reply_to_ann(None);

    wait_for("send_failed", || !send_failed_events().is_empty());
    let failed = send_failed_events();
    assert_eq!(failed.len(), 1, "{failed:?}");
    assert_eq!(failed[0]["kind"], "network");
    assert_eq!(failed[0]["subject"], "Re: Hello");
    assert_eq!(failed[0]["account"], 1);
    assert_eq!(pending_sends(&dir), 1);

    smtp.down.store(false, Ordering::SeqCst);
    ok(json!({"op": "sync_now"}));
    wait_for("delivery", || smtp.delivered() == 1);
    sync_and_wait();
    assert_eq!(smtp.delivered(), 1);
    assert_eq!(send_failed_events().len(), 0);
    assert_eq!(pending_sends(&dir), 0);
}

/// A parked send whose outbox row Gmail's copy took over keeps its outbox id: a new send gets another id, so the
/// parked send never delivers the new text to its own recipients.
#[cfg(feature = "test-fixtures")]
#[test]
fn parked_send_never_takes_a_new_outbox_row() {
    let _guard = serial();
    let (fake, smtp, dir) = held_account(Some(200));
    smtp.down.store(true, Ordering::SeqCst);
    reply_to_ann(None);
    wait_for("send_failed", || !send_failed_events().is_empty());
    let outbox = ann_thread()[1].clone();
    let first = stored_msgid(&dir, &outbox["id"]);

    // Gmail got the message after all (its reply was lost), and the next sync adopts the outbox row.
    let sent = account_store(&dir)
        .raw(outbox["id"].as_i64().unwrap())
        .unwrap()
        .unwrap();
    {
        let mut mailbox = fake.mailbox();
        let uid = mailbox.add(sent);
        mailbox.set_labels(uid, &["\\Sent"]);
        let copy = mailbox.messages.iter_mut().find(|m| m.uid == uid).unwrap();
        copy.thrid = 1001;
    }
    sync_and_wait();
    assert!(stored_msgid(&dir, &ann_thread()[1]["id"]) > 0);
    assert_eq!(pending_sends(&dir), 1);

    ok(json!({
        "op": "send", "account": 1, "to": ["carl@example.com"], "subject": "Other", "body": "Second text",
    }));
    let other = find(json!("sent"), "Other");
    assert_ne!(stored_msgid(&dir, &other["id"]), first);

    smtp.down.store(false, Ordering::SeqCst);
    ok(json!({"op": "sync_now"}));
    wait_for("delivery", || smtp.delivered() >= 1);
    wait_for("queue empty", || pending_sends(&dir) == 0);
    sync_and_wait();
    assert_eq!(smtp.delivered(), 1, "{}", smtp.transcript());
    assert!(
        !smtp.transcript().contains("bob@example.com"),
        "{}",
        smtp.transcript()
    );
}

/// After Gmail refused the login, a send is refused at once: no "Message Sent" for a mail that would wait unseen.
#[cfg(feature = "test-fixtures")]
#[test]
fn send_after_refused_login_asks_to_sign_in() {
    let _guard = serial();
    let (fake, smtp, dir) = held_account(Some(200));
    {
        let mut mb = fake.mailbox();
        mb.fail_login = true;
        mb.inject = Some(("UID SEARCH".into(), b"* BYE going away\r\n".to_vec()));
    }
    ok(json!({"op": "sync_now"}));
    wait_for("auth error", || {
        events().iter().any(|e| e["error"]["kind"] == "auth")
    });

    let ann = find(json!("smart"), "Hello")["id"].clone();
    let reply = call(json!({
        "op": "send", "account": 1, "to": ["bob@example.com"], "subject": "Re: Hello",
        "body": "On my way", "reply_to_id": ann,
    }));
    assert_eq!(error_kind(&reply), "auth", "{reply}");
    assert_eq!(pending_sends(&dir), 0);
    assert_eq!(smtp.delivered(), 0);
}

/// Sign out sends a held message first: the account folder is its only copy.
#[cfg(feature = "test-fixtures")]
#[test]
fn sign_out_sends_waiting_mail_first() {
    let _guard = serial();
    let (_fake, smtp, _dir) = held_account(Some(60_000));
    reply_to_ann(None);
    assert_eq!(smtp.delivered(), 0);

    assert_eq!(ok(json!({"op": "sign_out", "account": 1})), Value::Null);
    assert_eq!(smtp.delivered(), 1, "{}", smtp.transcript());
}

#[cfg(feature = "test-fixtures")]
#[test]
fn refused_send_goes_to_drafts() {
    let _guard = serial();
    let (fake, smtp, _dir) = held_account(Some(200));
    smtp.refuse.store(true, Ordering::SeqCst);
    let appends = server_commands(&fake, "APPEND");

    reply_to_ann(None);

    wait_for("send_failed", || !send_failed_events().is_empty());
    let failed = send_failed_events();
    assert_eq!(failed[0]["kind"], "refused");
    assert_eq!(failed[0]["subject"], "Re: Hello");
    assert_eq!(server_commands(&fake, "APPEND"), appends + 1);
    // The copy in Drafts keeps the Bcc of the message.
    assert!(
        server_drafts(&fake)
            .iter()
            .any(|d| d.1.contains("Subject: Re: Hello") && d.1.contains("Bcc: hidden@example.com")),
        "{:?}",
        server_drafts(&fake)
    );
    assert_eq!(ann_thread().len(), 1);

    // The autosaved draft can be older than the sent text: the sent text goes to Drafts and the old draft goes.
    events().clear();
    let draft = save_draft("Old text", None, None);
    let appends = server_commands(&fake, "APPEND");
    reply_to_ann(Some(&draft));
    wait_for("send_failed", || !send_failed_events().is_empty());
    assert_eq!(server_commands(&fake, "APPEND"), appends + 1);
    sync_and_wait();
    let drafts = server_drafts(&fake);
    assert!(
        !drafts.iter().any(|d| d.0.to_string() == draft),
        "{drafts:?}"
    );
    assert_eq!(
        drafts.iter().filter(|d| d.1.contains("On my way")).count(),
        2,
        "{drafts:?}"
    );
}

#[cfg(feature = "test-fixtures")]
#[test]
fn refused_send_waits_while_drafts_fails() {
    let _guard = serial();
    let (fake, smtp, dir) = held_account(Some(200));
    smtp.refuse.store(true, Ordering::SeqCst);
    fake.mailbox().refuse = Some(("APPEND".into(), "[UNAVAILABLE] Try later".into()));

    reply_to_ann(None);

    wait_for("append try", || server_commands(&fake, "APPEND") > 0);
    std::thread::sleep(Duration::from_millis(500));
    assert!(
        send_failed_events().is_empty(),
        "{:?}",
        send_failed_events()
    );
    assert_eq!(pending_sends(&dir), 1);
    assert_eq!(ann_thread().len(), 2);

    // Drafts works again: the next sync puts the message there.
    fake.mailbox().refuse = None;
    ok(json!({"op": "sync_now"}));
    wait_for("send_failed", || !send_failed_events().is_empty());
    assert_eq!(send_failed_events()[0]["kind"], "refused");
    assert!(
        server_drafts(&fake)
            .iter()
            .any(|d| d.1.contains("Subject: Re: Hello"))
    );
    assert_eq!(pending_sends(&dir), 0);
}

#[cfg(feature = "test-fixtures")]
#[test]
fn temporary_smtp_reply_keeps_send_queued() {
    let _guard = serial();
    let (fake, smtp, dir) = held_account(Some(200));
    smtp.busy.store(true, Ordering::SeqCst);
    let appends = server_commands(&fake, "APPEND");

    reply_to_ann(None);

    wait_for("send_failed", || !send_failed_events().is_empty());
    assert_eq!(send_failed_events()[0]["kind"], "network");
    assert_eq!(pending_sends(&dir), 1);
    assert_eq!(server_commands(&fake, "APPEND"), appends);

    smtp.busy.store(false, Ordering::SeqCst);
    ok(json!({"op": "sync_now"}));
    wait_for("delivery", || smtp.delivered() == 1);
}

#[cfg(feature = "test-fixtures")]
#[test]
fn smtp_down_does_not_stop_sync() {
    let _guard = serial();
    let (fake, smtp, dir) = held_account(Some(200));
    smtp.down.store(true, Ordering::SeqCst);
    reply_to_ann(None);
    wait_for("send_failed", || !send_failed_events().is_empty());

    {
        let mut mailbox = fake.mailbox();
        let uid = mailbox.add(raw(2, "carl@example.com", "News"));
        mailbox.set_labels(uid, &["\\Inbox"]);
    }
    sync_and_wait();

    assert!(find(json!("smart"), "News")["id"].is_i64());
    assert!(
        !events()
            .iter()
            .any(|e| e["event"] == "sync_status" && e["state"] == "error"),
        "{:?}",
        events()
    );
    assert_eq!(pending_sends(&dir), 1);
}

#[cfg(feature = "test-fixtures")]
#[test]
fn resync_keeps_waiting_send() {
    let _guard = serial();
    let (fake, smtp, dir) = held_account(Some(1500));
    reply_to_ann(None);

    fake.mailbox().uidvalidity += 1;
    sync_and_wait();

    assert_eq!(pending_sends(&dir), 1);
    assert_eq!(ann_thread().len(), 2);
    wait_for("delivery", || smtp.delivered() == 1);
}

#[cfg(feature = "test-fixtures")]
#[test]
fn gmail_copy_replaces_outbox_row() {
    let _guard = serial();
    let (fake, smtp, dir) = held_account(Some(200));
    reply_to_ann(None);
    wait_for("delivery", || smtp.delivered() == 1);
    let outbox = ann_thread()[1].clone();
    let sent = account_store(&dir)
        .raw(outbox["id"].as_i64().unwrap())
        .unwrap()
        .unwrap();

    {
        // Other mail comes in the same sync before the copy, so the store does not give the copy the free row id
        // of the outbox row by chance.
        let mut mailbox = fake.mailbox();
        let other = mailbox.add(raw(2, "carl@example.com", "News"));
        mailbox.set_labels(other, &["\\Inbox"]);
        let uid = mailbox.add(sent);
        mailbox.set_labels(uid, &["\\Sent"]);
        let copy = mailbox.messages.iter_mut().find(|m| m.uid == uid).unwrap();
        copy.thrid = 1001;
    }
    sync_and_wait();

    let messages = ann_thread();
    assert_eq!(messages.len(), 2, "{messages:?}");
    assert!(stored_msgid(&dir, &messages[1]["id"]) > 0);

    // Gmail's copy keeps the id of the outbox row, so an answer that the reader opened on it still works.
    assert_eq!(messages[1]["id"], outbox["id"]);

    // Search gives one row for the thread, not one for the copy and one for the outbox row.
    let store = account_store(&dir);
    for query in ["in: sent", "way"] {
        let rows = store
            .list(&View::Search(query.into()), now_ms() / 1000)
            .unwrap();
        assert_eq!(rows.len(), 1, "{query}: {rows:?}");
    }
    ok(json!({
        "op": "send", "account": 1, "to": ["bob@example.com"], "subject": "Re: Hello",
        "body": "One more thing", "reply_to_id": outbox["id"],
    }));
}

#[cfg(feature = "test-fixtures")]
#[test]
fn sync_keeps_outbox_row_until_copy() {
    let _guard = serial();
    let (_fake, _smtp, dir) = held_account(Some(60_000));
    reply_to_ann(None);

    sync_and_wait();
    sync_and_wait();

    let messages = ann_thread();
    assert_eq!(messages.len(), 2);
    assert!(stored_msgid(&dir, &messages[1]["id"]) < 0);
}

/// After delivery and before Gmail's copy comes, a sync keeps the outbox row.
#[cfg(feature = "test-fixtures")]
#[test]
fn sync_after_delivery_keeps_outbox_row_until_copy() {
    let _guard = serial();
    let (_fake, smtp, dir) = held_account(Some(200));
    reply_to_ann(None);
    wait_for("delivery", || smtp.delivered() == 1);

    sync_and_wait();
    sync_and_wait();

    let messages = ann_thread();
    assert_eq!(messages.len(), 2);
    assert!(stored_msgid(&dir, &messages[1]["id"]) < 0);
}

#[cfg(feature = "test-fixtures")]
#[test]
fn thread_action_skips_outbox_row() {
    let _guard = serial();
    let fake = FakeImap::start(FakeMailbox::new(vec![FakeMessage::new(
        1,
        raw(1, "ann@example.com", "Hello"),
    )]));
    let smtp = FakeSmtp::start();
    let dir = temp_dir();
    let mut config = held_config(&dir, fake.port, smtp.port, Some(60_000));
    config["undo_delay_ms"] = json!(TEST_DELAY_MS);
    assert_eq!(open(config), 0);
    sign_in("me@example.com", SMTP_PASSWORD);
    wait_for("first sync", || items(json!("smart")).len() == 1);
    reply_to_ann(None);
    let row = find(json!("smart"), "Hello");
    fake.mailbox().commands.clear();

    ok(json!({"op": "action", "account": 1, "action": "archive", "ids": [row["id"]]}));
    ok(json!({"op": "action", "account": 1, "action": "pin", "ids": [row["id"]]}));

    wait_for("archive on server", || {
        fake.mailbox().get(1).unwrap().labels.is_empty()
    });
    wait_for("pin on server", || {
        fake.mailbox()
            .get(1)
            .unwrap()
            .flags
            .contains(&"\\Flagged".to_string())
    });
    let commands = fake.mailbox().commands.clone();
    assert!(
        commands
            .iter()
            .filter(|c| c.starts_with("UID STORE"))
            .all(|c| c.starts_with("UID STORE 1 ")),
        "{commands:?}"
    );
    assert!(
        !commands.iter().any(|c| c.contains("X-GM-MSGID -")),
        "{commands:?}"
    );
    let thread = ok(json!({"op": "thread", "account": 1, "thread_id": row["thread_id"]}));
    assert_eq!(thread["messages"].as_array().unwrap().len(), 2);
    let _ = dir;
}

#[cfg(feature = "test-fixtures")]
#[test]
fn outbox_row_is_read_and_in_sent() {
    let _guard = serial();
    let (_fake, _smtp, dir) = held_account(Some(60_000));
    let smart = items(json!("smart"));
    let unread_before = account_store(&dir)
        .unread_inbox_threads(now_ms() / 1000)
        .unwrap();

    ok(json!({
        "op": "send", "account": 1, "to": ["bob@example.com"], "subject": "Lunch", "body": "Noon?",
    }));

    let sent = find(json!("sent"), "Lunch");
    assert_eq!(sent["unread"], false);
    assert!(stored_msgid(&dir, &sent["id"]) < 0);
    assert_eq!(items(json!("smart")), smart);
    assert_eq!(
        account_store(&dir)
            .unread_inbox_threads(now_ms() / 1000)
            .unwrap(),
        unread_before
    );
}

#[cfg(feature = "test-fixtures")]
#[test]
fn sync_runs_soon_after_delivery() {
    let _guard = serial();
    let (fake, smtp, _dir) = held_account(Some(200));
    sync_and_wait();
    let selects = server_commands(&fake, "SELECT");

    reply_to_ann(None);
    wait_for("delivery", || smtp.delivered() == 1);
    let delivered = Instant::now();

    wait_for("sync after the send", || {
        server_commands(&fake, "SELECT") > selects
    });
    assert!(
        delivered.elapsed() < Duration::from_millis(3500),
        "{:?}",
        delivered.elapsed()
    );
}

#[test]
fn undo_send_secs_validates() {
    let _guard = serial();
    let _dir = open_offline();

    let reply = call(json!({"op": "settings", "undo_send_secs": 7}));
    assert_eq!(error_kind(&reply), "invalid");
    assert_eq!(
        reply["error"]["message"],
        "Pick 5, 10, 15, 30 or 60 seconds."
    );
    assert_eq!(ok(json!({"op": "settings"}))["undo_send_secs"], 5);

    let reply = ok(json!({"op": "settings", "undo_send_secs": 30}));
    assert_eq!(reply["undo_send_secs"], 30);
    assert_eq!(ok(json!({"op": "settings"}))["undo_send_secs"], 30);
}

#[cfg(feature = "test-fixtures")]
#[test]
fn store_version_stays_5() {
    let _guard = serial();
    let (_fake, _smtp, dir) = held_account(Some(60_000));
    let token = undo_token(&reply_to_ann(None));
    reply_to_ann(None);
    ok(json!({"op": "undo", "token": token}));

    let db = rusqlite::Connection::open(dir.join("accounts").join("1").join("mail.db")).unwrap();
    let version: i64 = db
        .query_row("PRAGMA user_version", [], |r| r.get(0))
        .unwrap();
    assert_eq!(version, 5);
}

/// The `sender_card` op gives the card of a sender as JSON: Sam is new while Gatekeeper is on, Carol is not.
#[cfg(feature = "test-fixtures")]
#[test]
fn sender_card_op_reports_card() {
    let _guard = serial();
    let _dir = seeded();
    let sam = ok(json!({"op": "sender_card", "account": 1, "address": "sam@newcorp.example"}));
    assert_eq!(sam["new_sender"], true, "{sam}");
    assert_eq!(sam["vip"], false, "{sam}");
    assert!(sam["category"].is_string(), "{sam}");
    let carol = ok(json!({"op": "sender_card", "account": 1, "address": "carol@example.com"}));
    assert_eq!(carol["new_sender"], false, "{carol}");
}

/// The account's own address is never a new sender on its card, even when its only mail came after Gatekeeper
/// started, as Sam's did.
#[cfg(feature = "test-fixtures")]
#[test]
fn sender_card_own_address_is_not_new() {
    let _guard = serial();
    let dir = seeded();
    let db = rusqlite::Connection::open(dir.join("accounts").join("1").join("mail.db")).unwrap();
    db.execute_batch(
        "UPDATE messages SET from_address = 'old-me@example.org' WHERE from_address = 'me@example.com';
         DELETE FROM senders WHERE address = 'me@example.com';
         UPDATE messages SET from_address = 'me@example.com' WHERE from_address = 'sam@newcorp.example';",
    )
    .unwrap();
    let me = ok(json!({"op": "sender_card", "account": 1, "address": "ME@example.com"}));
    assert_eq!(me["new_sender"], false, "{me}");
}

/// An archived thread moved back to the inbox stays there through a sync, while its change waits.
#[test]
fn undone_thread_stays_in_inbox_through_a_sync() {
    let _guard = serial();
    let (_fake, dir) = signed_in_with(
        vec![FakeMessage::new(1, raw(1, "ann@example.com", "Hello"))],
        3000,
    );
    let row = find(json!("smart"), "Hello");
    ok(json!({"op": "action", "account": 1, "action": "archive", "ids": [row["id"]]}));
    account_store(&dir).make_all_due().unwrap();
    ok(json!({"op": "sync_now"}));
    flushed(&dir);
    ok(json!({"op": "action", "account": 1, "action": "move_to_inbox", "ids": [row["id"]]}));
    sync_and_wait();
    find(json!("smart"), "Hello");
}

// =========================================================================
// REACTIONS
// =========================================================================

#[cfg(feature = "test-fixtures")]
fn seeded_v8() -> TempDir {
    let dir = open_offline();
    assert_eq!(ok(json!({"op": "debug_seed", "v8": true})), Value::Null);
    dir
}

#[cfg(feature = "test-fixtures")]
#[test]
fn thread_folds_reactions() {
    let _guard = serial();
    let _dir = seeded_v8();
    let row = find(json!("smart"), "Lunch plans");
    assert_eq!(row["thread_count"], 1, "{row}");
    assert_eq!(row["snippet"], "Shall we have lunch on Friday?");
    let thread = ok(json!({"op": "thread", "account": 1, "thread_id": row["thread_id"]}));
    let messages = thread["messages"].as_array().unwrap();
    // The parent and the orphan reaction; the three reactions to the parent fold into it.
    assert_eq!(messages.len(), 2, "{thread}");
    let parent = &messages[0];
    assert_eq!(parent["subject"], "Lunch plans");
    assert_eq!(parent["can_react"], true);
    let reactions = parent["reactions"].as_array().unwrap();
    let emoji: Vec<&str> = reactions
        .iter()
        .map(|r| r["emoji"].as_str().unwrap())
        .collect();
    assert_eq!(emoji, ["👍", "👍", "❤️"]);
    assert_eq!(reactions[0]["from_name"], "Ana Ruiz");
    assert_eq!(reactions[1]["from_name"], "Ben Ode");
    assert_eq!(reactions[2]["mine"], true);
    assert_eq!(reactions[0]["mine"], false);
    // orphan_reaction_stays_a_message
    assert_eq!(messages[1]["subject"], "Re: Lunch plans");
    assert!(messages[1]["attachments"].as_array().unwrap().is_empty());
}

/// Outlook reactions: Dana's Outlook reaction mail folds into "Project files" as a 👍 chip, and the list row stays the
/// message, with its time.
#[cfg(feature = "test-fixtures")]
#[test]
fn outlook_reaction_folds_into_its_message() {
    let _guard = serial();
    let _dir = seeded_v8();
    let row = find(json!("smart"), "Project files");
    assert_eq!(row["thread_count"], 1, "{row}");
    assert_eq!(row["snippet"], "The files for the project.");
    let thread = ok(json!({"op": "thread", "account": 1, "thread_id": row["thread_id"]}));
    let messages = thread["messages"].as_array().unwrap();
    assert_eq!(messages.len(), 1, "{thread}");
    assert_eq!(messages[0]["reactions"][0]["emoji"], "👍", "{thread}");
    assert_eq!(messages[0]["reactions"][0]["from_name"], "Dana Post");
}

#[cfg(feature = "test-fixtures")]
#[test]
fn reaction_only_and_malformed_threads_list() {
    let _guard = serial();
    let _dir = seeded_v8();
    let only = find(json!("smart"), "Re: Old photos");
    assert_eq!(only["thread_count"], 1);
    let bad = find(json!("smart"), "Re: Dinner");
    let thread = ok(json!({"op": "thread", "account": 1, "thread_id": bad["thread_id"]}));
    assert_eq!(thread["messages"][0]["reactions"], json!([]));
    assert!(
        thread["messages"][0]["attachments"]
            .as_array()
            .unwrap()
            .is_empty()
    );
    // List mail can't take a reaction.
    let club = find(json!("smart"), "Club news");
    let thread = ok(json!({"op": "thread", "account": 1, "thread_id": club["thread_id"]}));
    assert_eq!(thread["messages"][0]["can_react"], false);
    assert_eq!(
        call(json!({"op": "react", "account": 1, "id": club["id"], "emoji": "👍"}))["error"]["message"],
        "You can't react to this message."
    );
}

#[cfg(feature = "test-fixtures")]
#[test]
fn react_sends_after_hold() {
    let _guard = serial();
    let (_fake, smtp, _dir) = held_account(Some(300));
    let ann = find(json!("smart"), "Hello");
    let reply = ok(json!({"op": "react", "account": 1, "id": ann["id"], "emoji": "👍"}));
    assert!(reply["undo"].is_u64(), "{reply}");
    assert_eq!(reply["hold_ms"], 300);
    // The own reaction folds into Ann's message at once.
    let messages = ann_thread();
    assert_eq!(messages.len(), 1, "{messages:?}");
    assert_eq!(messages[0]["reactions"][0]["emoji"], "👍");
    assert_eq!(messages[0]["reactions"][0]["mine"], true);

    wait_for("delivery", || smtp.delivered() == 1);
    let text = smtp.transcript();
    assert!(text.contains("RCPT TO:<ann@example.com>"), "{text}");
    assert!(!text.contains("RCPT TO:<me@example.com>"), "{text}");
    assert!(
        text.contains("text/vnd.google.email-reaction+json"),
        "{text}"
    );
    assert!(text.contains("In-Reply-To: <m1@example.com>"), "{text}");
    // The fallback text, in quoted-printable or base64: decode by parsing the delivered mail.
    let data = &text[text.find("DATA").unwrap()..];
    let parsed = mail_core::mime::parse(data.split_once("\r\n").unwrap().1.as_bytes());
    assert_eq!(parsed.reaction.as_deref(), Some("👍"));
    assert_eq!(
        parsed
            .text
            .as_deref()
            .map(|t| t.trim_end().replace("\r\n", "\n"))
            .as_deref(),
        Some("👍\n\nme@example.com reacted to your message.")
    );
}

/// The core refuses an emoji that is not one (a letter, a space, empty) before anything is queued.
#[cfg(feature = "test-fixtures")]
#[test]
fn react_refuses_bad_emoji() {
    let _guard = serial();
    let (_fake, _smtp, dir) = held_account(Some(1000));
    let ann = find(json!("smart"), "Hello");
    for bad in ["a", " ", "", "7"] {
        let reply = call(json!({"op": "react", "account": 1, "id": ann["id"], "emoji": bad}));
        assert_eq!(
            reply["error"]["message"], "You can't react to this message.",
            "{bad:?}"
        );
    }
    assert_eq!(pending_sends(&dir), 0);
}

#[cfg(feature = "test-fixtures")]
#[test]
fn react_undo_within_hold_sends_nothing() {
    let _guard = serial();
    let (_fake, smtp, dir) = held_account(Some(1000));
    let ann = find(json!("smart"), "Hello");
    let token = undo_token(&ok(
        json!({"op": "react", "account": 1, "id": ann["id"], "emoji": "🎉"}),
    ));
    assert_eq!(ok(json!({"op": "undo", "token": token})), Value::Null);
    assert_eq!(pending_sends(&dir), 0);
    assert_eq!(ann_thread()[0]["reactions"], json!([]));
    std::thread::sleep(Duration::from_millis(1500));
    assert_eq!(smtp.delivered(), 0);
}

/// A reopened reply draft whose answered message is no id (only its `In-Reply-To`) still goes into
/// the thread at once, as an outbox row.
#[test]
fn send_with_only_thread_headers_goes_into_the_thread() {
    let _guard = serial();
    let (_fake, _smtp, _dir) = held_account(None);
    ok(json!({
        "op": "send", "account": 1, "to": ["ann@example.com"], "subject": "Re: Hello", "body": "Thanks",
        "in_reply_to": "m1@example.com", "references": ["m1@example.com"],
    }));
    let messages = ann_thread();
    assert_eq!(messages.len(), 2, "{messages:?}");
    assert_eq!(messages[1]["from_address"], "me@example.com");
}

/// A reply of the user shows in the list row at once, with `from_me`, and the row keeps Ann's id.
#[test]
fn list_row_previews_own_reply() {
    let _guard = serial();
    let (_fake, _smtp, _dir) = held_account(None);
    let before = find(json!("smart"), "Hello");
    assert_eq!(before["from_me"], false);
    reply_to_ann(None);
    let row = find(json!("smart"), "Hello");
    assert_eq!(row["from_me"], true, "{row}");
    assert_eq!(row["id"], before["id"]);
    assert_eq!(row["from_address"], "ann@example.com");
    assert!(
        row["snippet"].as_str().unwrap().starts_with("On my way"),
        "{row}"
    );
}

/// The `thread` reply lists the Gmail drafts of the thread under its messages; a deleted draft goes.
#[test]
fn thread_gives_the_drafts_of_the_thread() {
    let _guard = serial();
    let (_fake, _smtp, _dir) = drafts_account(true);
    let ann = find(json!("smart"), "Hello");
    let draft = save_draft("Soon", None, ann["id"].as_i64());

    let thread = ok(json!({"op": "thread", "account": 1, "thread_id": ann["thread_id"]}));
    let drafts = thread["drafts"].as_array().unwrap();
    assert_eq!(drafts.len(), 1, "{thread}");
    assert_eq!(drafts[0]["draft_id"], draft.as_str());
    assert_eq!(drafts[0]["to"], json!(["bob@example.com"]));
    assert_eq!(thread["messages"].as_array().unwrap().len(), 1);
    // Draft content: the app saves HTML drafts, which render by the draft's id, so `text` is null and the snippet is
    // the fallback. A plain-text draft is in `plain_draft_gives_its_text`.
    assert!(
        drafts[0]["snippet"].as_str().unwrap().contains("Soon"),
        "{thread}"
    );
    assert!(drafts[0]["text"].is_null(), "{thread}");

    ok(json!({"op": "draft_delete", "account": 1, "draft_id": draft}));
    let thread = ok(json!({"op": "thread", "account": 1, "thread_id": ann["thread_id"]}));
    assert_eq!(thread["drafts"], json!([]));
}

/// Mail that a blocked sender sends later never shows in the Smart Inbox, and makes no `new_mail`.
#[test]
fn blocked_sender_new_mail_stays_out() {
    let _guard = serial();
    let (fake, _dir) = signed_in(vec![FakeMessage::new(
        1,
        raw(1, "ann@example.com", "Hello"),
    )]);
    ok(json!({"op": "sender", "account": 1, "action": "block", "address": "spam@example.com"}));
    events().clear();
    fake.mailbox().add(raw(2, "spam@example.com", "Buy"));
    sync_and_wait();
    let smart = items(json!("smart"));
    assert_eq!(smart.len(), 1, "{smart:?}");
    assert!(!has_event(&json!({"event": "new_mail"})));
}

/// Block takes the sender's unread mail out of the inbox, so the app clears its notifications.
#[test]
fn block_clears_the_senders_notifications() {
    let _guard = serial();
    let (_fake, _dir) = signed_in_unread();
    events().clear();
    ok(json!({"op": "sender", "account": 1, "action": "block", "address": "ann@example.com"}));
    let cleared = mail_cleared_events();
    assert_eq!(cleared.len(), 1, "{:?}", events());
    assert_eq!(cleared[0]["thread_ids"], json!([1001]));
}

/// `draft_open` gives the draft's rich text without the hidden quote, so the draft card's Send keeps it.
#[test]
fn draft_open_gives_the_rich_body() {
    let _guard = serial();
    let (_fake, _smtp, _dir) = drafts_account(true);
    let ann = items(json!("smart"))[0]["id"].as_i64().unwrap();
    let quote = ok(json!({"op": "compose", "account": 1, "kind": "reply", "id": ann}))["quote"]
        .as_str()
        .unwrap()
        .to_owned();
    ok(json!({
        "op": "draft_save", "account": 1, "kind": "reply",
        "to": ["bob@example.com"], "subject": "Plans", "body": "Hi bold", "quote": quote, "quote_shown": false,
        "html": "<div>Hi <b>bold</b></div>", "reply_to_id": ann,
    }));
    let row = items(json!("drafts"))[0]["id"].as_i64().unwrap();

    let draft = ok(json!({"op": "draft_open", "account": 1, "id": row}));

    let html = draft["html"].as_str().unwrap();
    assert!(html.contains("<b>bold</b>"), "{html}");
    assert!(!html.contains("gmail_quote"), "{html}");
}

/// A draft that names the thread only in `In-Reply-To` shows under the thread.
#[test]
fn draft_with_only_in_reply_to_shows_under_the_thread() {
    let _guard = serial();
    let (_fake, _smtp, _dir) = drafts_account(true);
    let ann = find(json!("smart"), "Hello");
    let saved = ok(json!({
        "op": "draft_save", "account": 1, "kind": "new",
        "to": ["bob@example.com"], "subject": "Re: Hello", "body": "Soon", "quote": "", "quote_shown": false,
        "in_reply_to": "m1@example.com", "references": [],
    }));

    let thread = ok(json!({"op": "thread", "account": 1, "thread_id": ann["thread_id"]}));

    let drafts = thread["drafts"].as_array().unwrap();
    assert_eq!(drafts.len(), 1, "{thread}");
    assert_eq!(drafts[0]["draft_id"], saved["draft_id"]);
}

/// A second send of a draft whose send waits gives the waiting send again, so the mail goes once.
#[test]
fn draft_sent_twice_goes_once() {
    let _guard = serial();
    let (_fake, smtp, _dir) = held_account(Some(500));
    let draft = save_draft("On my way", None, None);

    let first = reply_to_ann(Some(&draft));
    let second = reply_to_ann(Some(&draft));

    assert!(second["hold_ms"].as_u64().unwrap() <= first["hold_ms"].as_u64().unwrap());
    wait_for("the send", || smtp.delivered() == 1);
    std::thread::sleep(Duration::from_millis(1000));
    assert_eq!(smtp.delivered(), 1);
    assert!(items(json!("drafts")).is_empty());
}

/// While a send of a draft waits, the thread marks the draft `queued` and `draft_delete` keeps it.
#[test]
fn queued_draft_is_marked_and_cannot_be_deleted() {
    let _guard = serial();
    let (_fake, smtp, _dir) = held_account(Some(60_000));
    let ann = find(json!("smart"), "Hello");
    let draft = save_draft("On my way", None, ann["id"].as_i64());
    let drafts = |thread: &Value| {
        ok(json!({"op": "thread", "account": 1, "thread_id": thread["thread_id"]}))["drafts"]
            .clone()
    };
    assert_eq!(drafts(&ann)[0]["queued"], false);

    reply_to_ann(Some(&draft));

    assert_eq!(drafts(&ann)[0]["queued"], true);
    let reply = call(json!({"op": "draft_delete", "account": 1, "draft_id": draft}));
    assert_eq!(error_kind(&reply), "invalid");
    assert_eq!(drafts(&ann)[0]["draft_id"], draft.as_str());
    assert_eq!(smtp.delivered(), 0);
}

/// The Blocked senders list names each blocked sender with the time of the block, and Unblock brings
/// the sender's mail back into the Smart Inbox.
#[test]
fn blocked_senders_list_and_unblock() {
    let _guard = serial();
    let (_fake, _dir) = signed_in(vec![
        FakeMessage::new(1, raw(1, "ann@example.com", "Hello")),
        FakeMessage::new(2, raw(2, "bob@example.com", "Plans")),
    ]);
    assert_eq!(
        ok(json!({"op": "blocked_senders", "account": 1})),
        json!([])
    );
    ok(json!({"op": "sender", "account": 1, "action": "block", "address": "Bob@Example.com"}));

    let blocked = ok(json!({"op": "blocked_senders", "account": 1}));
    let list = blocked.as_array().unwrap();
    assert_eq!(list.len(), 1, "{blocked}");
    assert_eq!(list[0]["address"], "bob@example.com");
    assert_eq!(list[0]["name"], "Sender 2");
    assert!(list[0]["blocked_at"].as_i64().unwrap() > 0, "{blocked}");
    assert!(
        !items(json!("smart"))
            .iter()
            .any(|row| row["subject"] == "Plans")
    );

    let token = undo_token(&ok(
        json!({"op": "sender", "account": 1, "action": "unblock", "address": "bob@example.com"}),
    ));
    assert_eq!(
        ok(json!({"op": "blocked_senders", "account": 1})),
        json!([])
    );
    find(json!("smart"), "Plans");

    // Undo blocks the sender again.
    ok(json!({"op": "undo", "token": token}));
    assert_eq!(
        ok(json!({"op": "blocked_senders", "account": 1}))
            .as_array()
            .unwrap()
            .len(),
        1
    );
}

/// Instant new mail: with `idle` on, a second connection waits in IMAP IDLE, and a new message or a flag change on the
/// server shows within seconds, long before the hour-long poll of this test. Sign-out ends the IDLE connection.
#[test]
fn idle_brings_new_mail_and_changes_at_once() {
    let _guard = serial();
    let fake = FakeImap::start(FakeMailbox::new(vec![FakeMessage::new(
        1,
        raw(1, "ann@example.com", "Hello"),
    )]));
    let dir = temp_dir();
    let code = open(json!({
        "undo_delay_ms": TEST_DELAY_MS,
        "sync_interval_secs": 3600,
        "data_dir": &*dir,
        "offline": false,
        "google": no_google(),
        "credentials": "memory",
        "idle": true,
        "imap": {"host": "127.0.0.1", "port": fake.port, "tls": false},
        "smtp": {"host": "127.0.0.1", "port": 1, "tls": false},
    }));
    assert_eq!(code, 0);
    ok(json!({"op": "sign_in", "email": "me@example.com", "app_password": "abcd efgh ijkl mnop"}));
    wait_for("first sync", || items(json!("smart")).len() == 1);
    let idling = |fake: &FakeImap| {
        fake.mailbox()
            .commands
            .iter()
            .filter(|c| c.as_str() == "IDLE")
            .count()
    };
    wait_for("the IDLE", || idling(&fake) >= 1);

    // Counted before the change: the client is back in IDLE within milliseconds of the change, long before the
    // sync stores the mail.
    let before = idling(&fake);
    fake.mailbox().add(raw(2, "bob@example.com", "Plans"));
    wait_for("new mail by IDLE", || {
        items(json!("smart"))
            .iter()
            .any(|row| row["subject"] == "Plans")
    });

    // The connection goes back into IDLE, and a flag change comes the same way.
    wait_for("the next IDLE", || {
        idling(&fake) > before && fake.mailbox().idling == 1
    });
    fake.mailbox().set_flags(1, &["\\Seen"]);
    wait_for("the read state by IDLE", || {
        find(json!("smart"), "Hello")["unread"] == false
    });

    // Sign-out ends the IDLE connection within one step of the wait (30 s), and no new one starts.
    ok(json!({"op": "sign_out", "account": 1}));
    let after = idling(&fake);
    let start = Instant::now();
    while fake.mailbox().idling > 0 {
        assert!(
            start.elapsed() < Duration::from_secs(35),
            "the IDLE connection stays open after the sign-out"
        );
        std::thread::sleep(Duration::from_millis(100));
    }
    fake.mailbox().add(raw(3, "carol@example.com", "Later"));
    std::thread::sleep(Duration::from_millis(500));
    assert_eq!(idling(&fake), after, "IDLE went on after the sign-out");
    assert_eq!(fake.mailbox().idling, 0);
}
