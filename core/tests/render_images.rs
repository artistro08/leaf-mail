//! Remote images do not block opening a document. When they arrive, the core lays the document out again and sends
//! `render_changed`.

mod support;

use serde_json::{Value, json};
use std::time::{Duration, Instant};
use support::google::*;

/// Starts a Google account whose signature has text and a 300 x 400 image that the fake server gives after 2 s.
fn slow_image() -> Harness {
    slow_image_with("")
}

/// [`slow_image`] with more attributes on the image, such as a fixed size.
fn slow_image_with(attributes: &str) -> Harness {
    let h = Harness::new(json!({}));
    let base = h.fake.base.clone();
    h.google.lock().unwrap().send_as = json!([
        {"sendAsEmail": ME, "displayName": "Me", "isDefault": true,
         "signature": format!("<p>x</p><img src=\"{base}/img/slow/a.png\"{attributes}>")},
    ]);
    h.connect();
    h.wait("signatures", |h| {
        h.has_event(&json!({"event": "signatures_status", "account": 1}))
    });
    h
}

/// Opens the signature with images at 400 DIP and scale 1.
fn open(h: &Harness) -> Value {
    h.ok(
        json!({"op": "render_open", "width": 400, "scale": 1.0, "show_images": true,
                "signature": {"account": 1, "send_as": ME}}),
    )
}

/// The `render_changed` events of document `doc`.
fn changes(h: &Harness, doc: &Value) -> Vec<Value> {
    h.events
        .lock()
        .unwrap()
        .iter()
        .filter(|e| e["event"] == "render_changed" && &e["doc"] == doc)
        .cloned()
        .collect()
}

#[test]
fn open_does_not_wait_for_images() {
    let h = slow_image();
    let start = Instant::now();
    let doc = open(&h);
    let took = start.elapsed();
    assert!(took < Duration::from_secs(1), "the open took {took:?}");
    assert!(doc["height"].as_u64().unwrap() > 0, "{doc}");
}

#[test]
fn image_arrival_emits_render_changed() {
    let h = slow_image();
    let doc = open(&h);
    let start = Instant::now();
    h.wait("render_changed", |h| !changes(h, &doc["doc"]).is_empty());
    assert!(start.elapsed() < Duration::from_secs(4));
    let changed = changes(&h, &doc["doc"]);
    assert_eq!(changed.len(), 1, "{changed:?}");
    let height = changed[0]["height"].as_u64().unwrap();
    assert!(height >= 400, "{changed:?}");

    // The image is red; the paper is white.
    let width = changed[0]["width"].as_u64().unwrap() as u32;
    let mut bgra = vec![0u8; width as usize * height as usize * 4];
    h.service
        .as_ref()
        .unwrap()
        .tile(doc["doc"].as_u64().unwrap(), 0, height as u32, &mut bgra)
        .unwrap();
    let red = bgra
        .as_chunks::<4>()
        .0
        .iter()
        .any(|px| px[2] > 180 && px[1] < 80 && px[0] < 80);
    assert!(red, "no pixel of the image");
}

#[test]
fn render_changed_after_close_is_ignored() {
    let h = slow_image();
    let doc = open(&h);
    h.ok(json!({"op": "render_close", "doc": doc["doc"]}));
    std::thread::sleep(Duration::from_secs(3));
    assert!(changes(&h, &doc["doc"]).is_empty());

    let again = h.ok(
        json!({"op": "render_open", "width": 400, "scale": 1.0, "show_images": false,
                            "signature": {"account": 1, "send_as": ME}}),
    );
    assert!(again["height"].as_u64().unwrap() > 0, "{again}");
}

/// An image with a fixed size changes no size when it arrives, but it still sends `render_changed`, so its tiles draw
/// again with the image.
#[test]
fn fixed_size_image_emits_render_changed() {
    let h = slow_image_with(" width=\"300\" height=\"400\" style=\"display:block\"");
    let doc = open(&h);
    h.wait("render_changed", |h| !changes(h, &doc["doc"]).is_empty());
    let changed = changes(&h, &doc["doc"]);
    assert_eq!(changed.len(), 1, "{changed:?}");
    let height = changed[0]["height"].as_u64().unwrap();
    assert_eq!(height, doc["height"].as_u64().unwrap(), "{changed:?} {doc}");

    let width = changed[0]["width"].as_u64().unwrap() as u32;
    let mut bgra = vec![0u8; width as usize * height as usize * 4];
    h.service
        .as_ref()
        .unwrap()
        .tile(doc["doc"].as_u64().unwrap(), 0, height as u32, &mut bgra)
        .unwrap();
    let red = bgra
        .as_chunks::<4>()
        .0
        .iter()
        .any(|px| px[2] > 180 && px[1] < 80 && px[0] < 80);
    assert!(red, "no pixel of the image");
}
