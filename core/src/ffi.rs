//! The C ABI of the core. UTF-8, null-terminated JSON strings.
//!
//! No panic crosses this boundary: every export catches it. Strings that the core gives out stay valid
//! until the caller gives them to `mail_free`.
//!
//! The event callback runs on the sync thread, or on the thread that called `mail_call`. The app must
//! move the work to its UI thread. The core holds no lock while it calls the callback. Do not call
//! `mail_close`, or `mail_call` with `sign_out`, from the callback: they wait for the sync thread.

use crate::model::Error;
use crate::render::Frame;
use crate::service::{Config, EventSink, Request, Service, lock};
use serde_json::json;
use std::ffi::{CStr, CString, c_char, c_void};
use std::panic::{AssertUnwindSafe, catch_unwind};
use std::sync::{Arc, Mutex};

/// Event callback type of `mail_open`.
pub type EventCallback = extern "C" fn(event_json: *const c_char);

static CORE: Mutex<Option<Arc<Service>>> = Mutex::new(None);

/// Reply when the reply itself cannot become a C string. JSON escapes NUL, so this is a safety net.
const FALLBACK: &CStr =
    c"{\"error\":{\"kind\":\"invalid\",\"message\":\"the reply is not valid text\"}}";

/// Reads a C string as UTF-8. Gives `None` for a null pointer or bad UTF-8.
///
/// # Safety
/// `text` must be null or point to a null-terminated string.
unsafe fn read<'a>(text: *const c_char) -> Option<&'a str> {
    if text.is_null() {
        return None;
    }
    unsafe { CStr::from_ptr(text) }.to_str().ok()
}

fn to_c(text: String) -> *mut c_char {
    CString::new(text)
        .unwrap_or_else(|_| FALLBACK.to_owned())
        .into_raw()
}

fn core() -> Option<Arc<Service>> {
    lock(&CORE).clone()
}

/// Opens the core with `config_json` and registers `on_event`. Closes a core that is open.
///
/// Returns 0 on success, -1 for a bad config, -2 when the store cannot open, -3 after a panic.
///
/// # Safety
/// `config_json` must be null or point to a null-terminated string.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn mail_open(
    config_json: *const c_char,
    on_event: Option<EventCallback>,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        let Some(config) = (unsafe { read(config_json) })
            .and_then(|text| serde_json::from_str::<Config>(text).ok())
        else {
            return -1;
        };
        let events: EventSink = Arc::new(move |event: &str| {
            if let (Some(callback), Ok(text)) = (on_event, CString::new(event)) {
                callback(text.as_ptr());
            }
        });
        close();
        match Service::open(config, events) {
            Ok(service) => {
                *lock(&CORE) = Some(Arc::new(service));
                0
            }
            Err(_) => -2,
        }
    }))
    .unwrap_or(-3)
}

/// Runs one JSON request. Returns `{"ok": value}` or `{"error": {"kind", "message"}}`. Never null.
///
/// # Safety
/// `request_json` must be null or point to a null-terminated string. Free the result with `mail_free`.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn mail_call(request_json: *const c_char) -> *mut c_char {
    let reply = catch_unwind(AssertUnwindSafe(|| {
        let result = (|| {
            let service = core().ok_or_else(|| Error::Invalid("the core is not open".into()))?;
            let text = unsafe { read(request_json) }
                .ok_or_else(|| Error::Invalid("the request is not UTF-8 text".into()))?;
            let request: Request = serde_json::from_str(text)
                .map_err(|e| Error::Invalid(format!("bad request: {e}")))?;
            service.call(request)
        })();
        match result {
            Ok(value) => json!({ "ok": value }),
            Err(error) => json!({ "error": error }),
        }
    }))
    .unwrap_or_else(|_| json!({"error": Error::Invalid("the core failed; try again".into())}));
    to_c(reply.to_string())
}

/// Frees a string from `mail_call`. Null does nothing.
///
/// # Safety
/// `s` must be null or a pointer from `mail_call` that is not freed yet.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn mail_free(s: *mut c_char) {
    if !s.is_null() {
        let _ = catch_unwind(AssertUnwindSafe(|| drop(unsafe { CString::from_raw(s) })));
    }
}

/// Draws rows `y..y + height` of document `doc` into `bgra`, BGRA premultiplied.
///
/// `len` must be `ceil(width * scale) * height * 4` bytes, where `width` is the content width of the last
/// `render_open` or `render_resize` reply.
/// Returns 0 on success, -1 when the core or the document is not open, -2 for a bad buffer or a render
/// error, -3 after a panic.
///
/// # Safety
/// `bgra` must be null or point to `len` writable bytes.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn mail_render_tile(
    doc: u64,
    y: u32,
    height: u32,
    bgra: *mut u8,
    len: usize,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        let Some(service) = core() else {
            return -1;
        };
        if bgra.is_null() {
            return -2;
        }
        let buffer = unsafe { std::slice::from_raw_parts_mut(bgra, len) };
        match service.tile(doc, y, height, buffer) {
            Ok(()) => 0,
            Err(Error::NotFound(_)) => -1,
            Err(_) => -2,
        }
    }))
    .unwrap_or(-3)
}

// The Direct2D presenter of `shim/d2d_presenter.cpp`: it draws the visible part of a document on every frame
// into the swap chain of a XAML `SwapChainPanel`. Every call must come from the UI thread of that panel.
unsafe extern "C" {
    fn lh_p_create(panel: *mut c_void) -> *mut c_void;
    fn lh_p_destroy(presenter: *mut c_void);
    fn lh_p_set_scene(presenter: *mut c_void, bytes: *const u8, len: usize, reset: i32) -> i32;
    fn lh_p_add_image(presenter: *mut c_void, bytes: *const u8, len: usize) -> i32;
    fn lh_p_draw(
        presenter: *mut c_void,
        top: f32,
        width: u32,
        height: u32,
        scale: f32,
        paper: u32,
        animate: i32,
        next_ms: *mut f32,
    ) -> i32;
}

/// Makes a presenter for a `SwapChainPanel`, given as the COM pointer of the WinRT object. Gives 0 when Direct3D or
/// Direct2D does not start, WARP included: the app then draws tiles. The panel keeps its swap chain until
/// `mail_d2d_destroy`.
///
/// # Safety
/// `panel` must point to a live `SwapChainPanel`, and the call must come from its UI thread.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn mail_d2d_create(panel: *mut c_void) -> usize {
    catch_unwind(|| unsafe { lh_p_create(panel) } as usize).unwrap_or(0)
}

/// Frees a presenter and detaches its swap chain.
///
/// # Safety
/// `presenter` must come from `mail_d2d_create` and not be freed yet, and the call must come from the UI thread.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn mail_d2d_destroy(presenter: usize) {
    if presenter != 0 {
        let _ = catch_unwind(|| unsafe { lh_p_destroy(presenter as *mut c_void) });
    }
}

/// Brings the presenter up to date with open document `doc` for this frame, synchronously, without the request
/// queue: lays out again when `width` (DIPs) or `scale` changed, and gives the presenter a new scene then, or when bit 1
/// of `flags` is set. Bit 2 sends every image again (a new document, or after `mail_d2d_draw` gave -4).
///
/// The layout runs on the render thread and the call waits for it at most `budget_ms`. Past it, the presenter keeps
/// its last scene, drawn clipped and never scaled, and the layout goes on: call again on the next frame.
///
/// Returns 0 when the presenter has a new scene, 1 when nothing changed, 2 while a layout still runs, -1 when the
/// core or the document is not open, -2 when the presenter rejects the scene, -3 after a panic, -4 when the device was
/// made again (update again with bit 2 of `flags`) and -5 when it does not come back. On 0, `out` gets five
/// numbers: the layout width in DIPs and its scale (they can be older than the ones asked; then call again), the
/// content width in DIPs, the height in device pixels, and the top of the history gap in device pixels or -1.
///
/// # Safety
/// `presenter` must come from `mail_d2d_create`, `out` must point to five writable floats, and the call must come
/// from the UI thread.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn mail_d2d_update(
    presenter: usize,
    doc: u64,
    width: f32,
    scale: f32,
    flags: u32,
    budget_ms: u32,
    out: *mut f32,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        let Some(service) = core() else {
            return -1;
        };
        if out.is_null() || presenter == 0 {
            return -2;
        }
        let budget = std::time::Duration::from_millis(u64::from(budget_ms));
        let frame = service.frame(doc, (width, scale), flags & 1 != 0, flags & 2 != 0, budget);
        match frame {
            Ok((Frame::Same, _)) => 1,
            Ok((Frame::Pending, _)) => 2,
            Ok((
                Frame::Scene {
                    width,
                    scale,
                    bytes,
                    images,
                    reset,
                },
                [content, height, quote_top],
            )) => {
                let code = unsafe {
                    lh_p_set_scene(
                        presenter as *mut c_void,
                        bytes.as_ptr(),
                        bytes.len(),
                        i32::from(reset),
                    )
                };
                if code == 0 {
                    // The images go up over the next frames. See `mail_d2d_upload`.
                    if service.queue_uploads(doc, images, reset).is_err() {
                        return -1;
                    }
                    let values = [width, scale, content, height, quote_top];
                    unsafe { std::ptr::copy_nonoverlapping(values.as_ptr(), out, values.len()) };
                }
                code
            }
            Err(_) => -1,
        }
    }))
    .unwrap_or(-3)
}

/// Uploads the waiting images of the last scene of a document to the presenter, one at a time, for at most `budget_us`
/// microseconds, so no frame waits for all of them. The presenter draws a placeholder for an image until it is there.
/// Returns the count still waiting (0 when all are up), -1 when the document is not open, -3 for a panic, -4 when the
/// device was made again and -5 when it does not come back (as `mail_d2d_draw`).
///
/// # Safety
/// `presenter` must come from `mail_d2d_create`, and the call must come from the UI thread.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn mail_d2d_upload(presenter: usize, doc: u64, budget_us: u32) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        let Some(service) = core() else {
            return -1;
        };
        if presenter == 0 {
            return -2;
        }
        let budget = std::time::Duration::from_micros(u64::from(budget_us));
        service
            .upload(doc, budget, |image| unsafe {
                lh_p_add_image(presenter as *mut c_void, image.as_ptr(), image.len())
            })
            .unwrap_or(-1)
    }))
    .unwrap_or(-3)
}

/// Draws the scene into the swap chain of the presenter: `width` x `height` device px, CSS px row `top` of the document
/// at the top, `scale` device px per CSS px, on `paper` (0xAARRGGBB, straight). The swap chain has a matrix transform of
/// 1 / `scale`, so the panel shows its pixels 1:1. A `width` or `height` of 0 frees the buffers until the next draw.
/// With `animate` nonzero, animated images play, and `next_ms` gets the time in ms until the next frame of one (0 for
/// none). Returns 0 on success, 1 when the swap chain still shows the last frame (nothing drawn; draw again on the next
/// frame, so the UI thread never waits for a present), -4 when the device was lost and made again (update with bit 2
/// of `flags`, then draw), -5 when the device was lost and does not come back (the app draws tiles), other negatives
/// for failures.
///
/// # Safety
/// `presenter` must come from `mail_d2d_create`, `next_ms` must be valid, and the call must come from the UI thread.
#[unsafe(no_mangle)]
#[allow(clippy::too_many_arguments)]
pub unsafe extern "C" fn mail_d2d_draw(
    presenter: usize,
    top: f32,
    width: u32,
    height: u32,
    scale: f32,
    paper: u32,
    animate: i32,
    next_ms: *mut f32,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        if presenter == 0 || next_ms.is_null() {
            return -2;
        }
        unsafe {
            lh_p_draw(
                presenter as *mut c_void,
                top,
                width,
                height,
                scale,
                paper,
                animate,
                next_ms,
            )
        }
    }))
    .unwrap_or(-3)
}

/// Stops the sync thread, closes the documents and the store. Does nothing when not open.
///
/// No event goes out after this returns.
#[unsafe(no_mangle)]
pub extern "C" fn mail_close() {
    let _ = catch_unwind(close);
}

/// Takes the open core, stops its sync thread, then drops it. A call that still runs keeps the
/// store until it returns.
fn close() {
    let old = lock(&CORE).take();
    if let Some(service) = old {
        service.close();
    }
}
