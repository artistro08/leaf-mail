//! Draws mail HTML with litehtml into BGRA pixel tiles.
//!
//! litehtml documents are not `Send`. One render thread owns all of them. `Renderer` and `RenderedDoc` are `Send`
//! handles: each call goes to that thread over a channel, and the caller waits for the reply.
//!
//! The steps of a mail:
//! 1. [`dom`] parses the HTML with html5ever. Mail that is too deep or too big shows as plain text. The quoted history
//!    goes or gets its gap ([`history`]), and inline `<svg>` becomes images.
//! 2. litehtml ([`lite`]) styles and lays out the HTML, with parley text ([`text`]).
//! 3. One draw records the drawing of the layout. Tiles replay it with anyrender and vello_cpu, through [`dark::map`]
//!    with dark colors. Hit-testing and selection ([`select`]) use its text runs.

pub mod dark;
pub(crate) mod dom;
pub mod history;
mod lite;
pub mod prepare;
mod select;
mod text;

use std::collections::{HashMap, HashSet, VecDeque};
use std::panic::{AssertUnwindSafe, catch_unwind};
use std::sync::mpsc::{Receiver, RecvTimeoutError, Sender, channel};
use std::sync::{Arc, Weak};
use std::thread::{self, JoinHandle};
use std::time::{Duration, Instant};

use anyrender::ImageRenderer;
use anyrender_vello_cpu::VelloCpuImageRenderer;
use kurbo::Point;
use peniko::Color;
use serde::{Deserialize, Serialize};
use tokio::runtime::Runtime;

use crate::model::{Error, Result};
use prepare::Prepared;

/// Shortest time between two layout changes of one document after remote images arrive.
const CHANGE_GAP: Duration = Duration::from_millis(100);

/// Worker threads of the one runtime for remote images.
const NET_THREADS: usize = 2;

/// The most blocking threads of that runtime: DNS lookups. More than the workers, so one slow host does not hold up
/// the images of all other mail.
const DNS_THREADS: usize = 8;

/// The browser `User-Agent` that remote image loads send, as Blitz did. Image hosts and CDNs often refuse a request
/// without one. It is the same for every user and tells nothing about them.
const IMAGE_USER_AGENT: &str =
    "Mozilla/5.0 (X11; Linux x86_64; rv:60.0) Gecko/20100101 Firefox/81.0";

/// Time to connect for one remote image, and to load it whole.
const CONNECT_TIMEOUT: Duration = Duration::from_secs(15);
const LOAD_TIMEOUT: Duration = Duration::from_secs(60);

/// Viewport height in device pixels. CSS `vh` units, `height: 100%` and media queries use it. The reader has no fixed
/// height.
const VIEWPORT_HEIGHT_PX: u32 = 1024;

/// Widest content in DIPs. Content past it is cut, so a mail with a huge width cannot make huge tiles.
const MAX_CONTENT_DIP: f32 = 4096.0;

/// Widest tile row in device pixels: the largest bitmap that the app can show.
const MAX_TILE_WIDTH_PX: u32 = 16384;

/// The size limits of mail that litehtml gets. Mail past them shows as plain text.
/// - Depth: style, layout and paint recurse per level. A nested table is four levels (table, tbody, tr, td), so this
///   takes up to 23 nested tables. Newsletters and order mail nest up to 16.
/// - Text: litehtml makes one element per word and per space. The plain-text fallback is cut at the same length.
const LIMITS: dom::Limits = dom::Limits {
    depth: 96,
    nodes: 30_000,
    text: 500_000,
};

/// The longest that one layout may take. Past it, the mail shows as plain text, so hostile mail cannot hold up the
/// render thread.
const MAX_LAYOUT_TIME: Duration = Duration::from_secs(4);

/// Stack of the render thread. Style and layout recurse per element level.
const RENDER_STACK: usize = 16 << 20;

/// The sheet that goes after the litehtml master sheet. Author styles and attributes win over it.
///
/// - Spark's page defaults: 14 px system font (Segoe UI) with a line height of 1.57, black text, no page margin, its
///   heading sizes, semibold `<b>`, blue underlined links, and wrapping `<pre>`. Mail without its own styles looks as
///   in Spark.
/// - Links with padding or a background are buttons (Google Voice and similar mail): as inline blocks they paint their
///   padding, radius and background as one box.
/// - Tables take the font of their parent, as in the standards mode of a browser (and Blitz). The litehtml master
///   sheet resets them to 16 px normal text, the quirks-mode rule.
// ponytail: a padded or colored link inside running text no longer wraps across lines. litehtml paints inline
// backgrounds per line box, so drop the second rule if button mail looks the same without it.
const MAIL_CSS: &str = r#"html, body { font-size: 14px; font-family: "Segoe UI", system-ui, sans-serif; vertical-align: baseline; line-height: 1.57; color: #000000; margin: 0; padding: 0; }
h1 { font-size: 24px; font-weight: 600; }
h2 { font-size: 16px; font-weight: 600; }
h3, h4, h5, h6 { font-size: 14px; font-weight: 600; }
a { color: #007cff; text-decoration: underline; }
b { font-weight: 600; }
pre { white-space: pre-wrap; }
a[style*="padding"], a[style*="background"] { display: inline-block; }
table { font-size: inherit; font-weight: inherit; font-style: inherit; }"#;

/// A job that runs on the render thread.
type Job = Box<dyn FnOnce(&mut Docs) + Send>;

/// Called on the render thread with the [`RenderedDoc::render_id`] of a document whose size changed after remote
/// images arrived. It must not wait for the renderer.
pub type ChangeSink = Arc<dyn Fn(u64) + Send + Sync>;

/// Handle to the render thread. Clones share the thread. The thread stops when the last handle is dropped.
#[derive(Clone)]
pub struct Renderer {
    thread: Arc<RenderThread>,
}

/// The sender and the join handle of the render thread.
struct RenderThread {
    jobs: Option<Arc<Sender<Job>>>,
    handle: Option<JoinHandle<()>>,
}

impl Drop for RenderThread {
    fn drop(&mut self) {
        // Dropping the sender ends the job loop of the thread.
        self.jobs.take();
        if let Some(handle) = self.handle.take() {
            let _ = handle.join();
        }
    }
}

impl Renderer {
    /// Starts the render thread. Remote images load from any host, and no one hears about late images.
    pub fn new() -> Result<Self> {
        Self::with_options(None, false)
    }

    /// Starts the render thread. `changed` hears about documents whose size changed after remote images arrived.
    /// With `local_only`, remote images load only from `127.0.0.1` and `localhost` (test runs).
    pub fn with_options(changed: Option<ChangeSink>, local_only: bool) -> Result<Self> {
        let (sender, receiver) = channel::<Job>();
        let sender = Arc::new(sender);
        // A weak handle, so the remote loads do not keep the thread alive.
        let jobs = Arc::downgrade(&sender);
        let handle = thread::Builder::new()
            .name("mail-render".into())
            .stack_size(RENDER_STACK)
            .spawn(move || {
                let mut docs = Docs {
                    next_id: 0,
                    open: HashMap::new(),
                    painter: None,
                    jobs,
                    changed,
                    local_only,
                    net: None,
                };
                for job in receiver {
                    // A panic fails only this job. `call` catches it first and reports it.
                    let _ = catch_unwind(AssertUnwindSafe(|| job(&mut docs)));
                }
            })
            .map_err(|e| Error::Invalid(format!("cannot start the render thread: {e}")))?;
        Ok(Self {
            thread: Arc::new(RenderThread {
                jobs: Some(sender),
                handle: Some(handle),
            }),
        })
    }

    /// Runs `job` on the render thread and returns its result.
    fn call<R: Send + 'static>(
        &self,
        job: impl FnOnce(&mut Docs) -> R + Send + 'static,
    ) -> Result<R> {
        self.start(job)?
            .recv()
            .map_err(|_| stopped())?
            .map_err(|_| failed())
    }

    /// Queues `job` on the render thread and gives the receiver of its result, so the caller can wait as long as it
    /// likes. A panic in the job comes back as `Err`.
    fn start<R: Send + 'static>(
        &self,
        job: impl FnOnce(&mut Docs) -> R + Send + 'static,
    ) -> Result<Receiver<thread::Result<R>>> {
        let (reply, result) = channel();
        self.send(Box::new(move |docs| {
            let _ = reply.send(catch_unwind(AssertUnwindSafe(|| job(docs))));
        }))?;
        Ok(result)
    }

    /// Queues `job` on the render thread without a wait.
    fn send(&self, job: Job) -> Result<()> {
        self.thread
            .jobs
            .as_ref()
            .ok_or_else(stopped)?
            .send(job)
            .map_err(|_| stopped())
    }

    #[cfg(test)]
    fn open_docs(&self) -> usize {
        self.call(|docs| docs.open.len()).unwrap()
    }
}

/// The error when the render thread is gone.
fn stopped() -> Error {
    Error::Invalid("the renderer stopped".into())
}

/// The error when a render job panicked.
fn failed() -> Error {
    Error::Invalid("the render job failed".into())
}

/// How `RenderedDoc::select` changes the text selection.
#[derive(Clone, Copy, Debug, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "lowercase")]
pub enum SelectMode {
    /// Starts a selection at the point: the anchor and the focus are both there.
    Start,
    /// Moves the focus to the point. The anchor stays.
    Extend,
    /// Selects the word at the point: letters, digits and `_`.
    Word,
    /// Selects all the text of the document.
    All,
    /// Removes the selection.
    Clear,
}

/// The text selection of a document after `RenderedDoc::select`.
#[derive(Clone, Debug, Default, Serialize, PartialEq)]
pub struct Selection {
    /// The line boxes of the selection as `[x, y, width, height]`, in device pixels of the document.
    pub rects: Vec<[f32; 4]>,
    /// True when some text is selected.
    pub has_selection: bool,
}

/// An animated GIF that the app plays over the tiles. See `RenderedDoc::animated_images`.
#[derive(Clone, Debug, Serialize, PartialEq)]
pub struct AnimatedImage {
    /// Names the bytes for `RenderedDoc::animation_bytes`.
    pub key: String,
    /// The box that the image fills: x, y, width and height in device pixels, y with the scroll.
    pub rect: [f32; 4],
    /// The part of `rect` that its clips let show, in the same units.
    pub visible: [f32; 4],
}

/// What is at a point of a document. See `RenderedDoc::hit`.
#[derive(Clone, Debug, Serialize, PartialEq, Eq)]
pub struct Hit {
    /// The allowed `href` of the link at the point, or `None`.
    pub href: Option<String>,
    /// True when the point is over text.
    pub text: bool,
}

/// A laid-out mail document. The document itself lives on the render thread.
///
/// The layout width is the width of the reader, as in a browser: 1 CSS px is 1 DIP, and media queries see that width.
/// Content that is wider than the reader makes the document wider, and the reader scrolls it sideways, as a web page
/// does. Nothing shrinks to fit.
///
/// With dark colors, the tiles show the mail through [`dark::map`]. Mail that is already dark keeps its colors. Mail
/// with no background of its own has transparent tiles, so the window shows through.
pub struct RenderedDoc {
    renderer: Renderer,
    id: u64,
    content_width: f32,
    width_px: u32,
    height_px: u32,
    quote_top: Option<u32>,
    has_quote: bool,
    cut: bool,
    colors: Colors,
    /// The viewport width in DIPs and the scale of the last layout that finished.
    layout_at: (f32, f32),
    /// The layout and scene that run on the render thread for [`RenderedDoc::frame`], if any.
    pending: Option<PendingFrame>,
    /// The image data records that the presenter does not have yet. See [`RenderedDoc::upload`].
    uploads: VecDeque<Vec<u8>>,
}

/// What [`RenderedDoc::frame`] gives.
#[derive(Debug)]
pub enum Frame {
    /// The layout and colors are as the presenter has them.
    Same,
    /// A layout still runs on the render thread. The presenter keeps its last scene, drawn clipped and never scaled;
    /// ask again on a later frame.
    Pending,
    /// A new scene for the presenter: its layout width in DIPs and scale, the bytes, the image data records of its new
    /// images (see [`RenderedDoc::queue_uploads`]), and true when all its images go out as data.
    Scene {
        width: f32,
        scale: f32,
        bytes: Vec<u8>,
        images: Vec<Vec<u8>>,
        reset: bool,
    },
}

/// A layout and scene job of [`RenderedDoc::frame`] on the render thread.
struct PendingFrame {
    at: (f32, f32),
    reset: bool,
    result: Receiver<thread::Result<Result<SizedScene>>>,
}

/// The size of a document, its scene and the image data records of the scene, from the render thread.
type SizedScene = (Size, (Vec<u8>, Vec<Vec<u8>>));

/// How a mail document treats its quoted history. See [`history`].
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct Quote {
    /// True to show the history with a gap before it, false to remove it.
    pub show: bool,
    /// True for a forward (`Fw:`, `Fwd:` or `WG:` subject): its Outlook block is the forwarded message.
    pub forward: bool,
}

/// The colors that the tiles of a document use.
#[derive(Clone, Debug)]
struct Colors {
    /// The paper under the mail as `#rrggbb`, or empty when the tiles are transparent.
    paper: String,
    /// True when the tiles show dark colors.
    dark: bool,
    /// True when the mail is dark by itself, whatever the request.
    already_dark: bool,
}

impl RenderedDoc {
    /// Parses and lays out `html` with a viewport of `width_dip` CSS px, drawn at `scale` device pixels per CSS px.
    ///
    /// With `load_remote`, starts loads of `http` and `https` images and does not wait for them. When they arrive,
    /// the document is laid out again and the [`ChangeSink`] hears of it. Without it, nothing goes to the network.
    /// With `dark`, the tiles show dark colors unless the mail is already dark.
    pub fn new(
        renderer: &Renderer,
        html: &str,
        width_dip: f32,
        scale: f32,
        load_remote: bool,
        dark: bool,
    ) -> Result<Self> {
        let body = Prepared {
            html: html.to_owned(),
            ..Default::default()
        };
        Self::open_mail(renderer, &body, width_dip, scale, load_remote, dark, None)
    }

    /// [`RenderedDoc::new`] for a mail: with `quote`, its quoted history hides or shows after a gap. When the HTML is
    /// too big, the document shows the text/plain part of the mail, or the text of the HTML. With
    /// [`Prepared::direct_write`], text measures as the Direct2D presenter draws it.
    pub fn open_mail(
        renderer: &Renderer,
        body: &Prepared,
        width_dip: f32,
        scale: f32,
        load_remote: bool,
        dark: bool,
        quote: Option<Quote>,
    ) -> Result<Self> {
        device_width(width_dip, scale)?;
        let (html, text, direct_write) = (body.html.clone(), body.text.clone(), body.direct_write);
        let (id, size, colors, has_quote, cut) = renderer.call(move |docs| {
            // The id goes first, so remote loads can name the document.
            docs.next_id += 1;
            let id = docs.next_id;
            let fetch = load_remote.then(|| docs.fetcher(id)).transpose()?;
            let mut doc =
                Doc::open_with((html, text), (width_dip, scale), fetch, quote, direct_write)?;
            doc.wants_dark = dark;
            let (size, colors) = (doc.size(), doc.colors());
            let (has_quote, cut) = (doc.has_quote, doc.cut);
            docs.open.insert(id, doc);
            Ok::<_, Error>((id, size, colors, has_quote, cut))
        })??;
        let mut doc = Self {
            renderer: renderer.clone(),
            id,
            content_width: 0.0,
            width_px: 0,
            height_px: 0,
            quote_top: None,
            has_quote,
            cut,
            colors,
            layout_at: (width_dip, scale),
            pending: None,
            uploads: VecDeque::new(),
        };
        doc.set_size(size);
        Ok(doc)
    }

    /// True while a remote image of the document still loads, or its new layout waits. See [`RenderedDoc::new`].
    pub fn loading(&self) -> bool {
        let id = self.id;
        self.renderer
            .call(move |docs| {
                docs.open.get(&id).is_some_and(|doc| {
                    doc.relayout_queued || doc.page.as_ref().is_some_and(lite::Page::loading)
                })
            })
            .unwrap_or(false)
    }

    /// True when the mail has quoted history that trails it, shown or hidden.
    pub fn has_quote(&self) -> bool {
        self.has_quote
    }

    /// True when the mail was too long and its plain-text fallback was cut at the text limit, so some of it does not
    /// show. A fallback that shows all the text is not cut.
    pub fn cut(&self) -> bool {
        self.cut
    }

    /// The top of the gap before shown history, in device pixels. `None` when no history shows.
    pub fn quote_top(&self) -> Option<u32> {
        self.quote_top
    }

    /// Width of the content in DIPs: the viewport width, or more when the content is wider.
    pub fn content_width(&self) -> f32 {
        self.content_width
    }

    /// Width of a tile row in device pixels: `ceil(content_width * scale)`.
    pub fn width_px(&self) -> u32 {
        self.width_px
    }

    /// Height of the document in device pixels.
    pub fn height_px(&self) -> u32 {
        self.height_px
    }

    /// The id of the document on the render thread, as the [`ChangeSink`] gives it.
    pub fn render_id(&self) -> u64 {
        self.id
    }

    /// Reads the size again from the render thread, after the [`ChangeSink`] told of a change.
    pub fn refresh(&mut self) -> Result<()> {
        let id = self.id;
        let size = self
            .renderer
            .call(move |docs| Ok::<_, Error>(docs.open.get(&id).ok_or_else(missing)?.size()))??;
        self.set_size(size);
        Ok(())
    }

    /// Lays out the document again for a new viewport width or scale. Does not wait for remote loads.
    pub fn resize(&mut self, width_dip: f32, scale: f32) -> Result<()> {
        device_width(width_dip, scale)?;
        let id = self.id;
        let size = self.renderer.call(move |docs| {
            let doc = docs.open.get_mut(&id).ok_or_else(missing)?;
            doc.resize(width_dip, scale);
            Ok::<_, Error>(doc.size())
        })??;
        self.set_size(size);
        self.layout_at = (width_dip, scale);
        Ok(())
    }

    /// The scene of the Direct2D presenter for this frame: lays out again when the width or the scale changed,
    /// and makes a new scene then or when `force` is set. With `reset`, all images go out as data. Called on the UI
    /// thread, synchronously, in the frame that draws.
    ///
    /// The work runs on the render thread, and the call waits for it at most `budget`. Past it, the call gives
    /// [`Frame::Pending`] and the job goes on; a later call picks up its scene first. A scene whose layout is no longer
    /// the asked one still comes back, as it is newer than what the presenter shows, and the next call lays out again.
    pub fn frame(
        &mut self,
        width_dip: f32,
        scale: f32,
        mut force: bool,
        reset: bool,
        budget: Duration,
    ) -> Result<Frame> {
        device_width(width_dip, scale)?;
        let deadline = Instant::now() + budget;
        loop {
            if self.pending.is_none() {
                let at = (width_dip, scale);
                let relayout = self.layout_at != at;
                if !relayout && !force {
                    return Ok(Frame::Same);
                }
                let id = self.id;
                let result = self.renderer.start(move |docs| {
                    let doc = docs.open.get_mut(&id).ok_or_else(missing)?;
                    if relayout {
                        doc.resize(width_dip, scale);
                    }
                    Ok::<_, Error>((doc.size(), doc.scene(reset)))
                })?;
                self.pending = Some(PendingFrame { at, reset, result });
            }
            let Some(pending) = &self.pending else {
                return Ok(Frame::Pending);
            };
            match pending
                .result
                .recv_timeout(deadline.saturating_duration_since(Instant::now()))
            {
                Err(RecvTimeoutError::Timeout) => return Ok(Frame::Pending),
                Err(RecvTimeoutError::Disconnected) => {
                    self.pending = None;
                    return Err(stopped());
                }
                Ok(result) => {
                    let Some(done) = self.pending.take() else {
                        return Ok(Frame::Pending);
                    };
                    // The layout ran even when the scene failed, so the document is at the new width.
                    self.layout_at = done.at;
                    let (size, (bytes, images)) = result.map_err(|_| failed())??;
                    self.set_size(size);
                    // The presenter lost its images: a scene that refers to them without their data does not do.
                    if reset && !done.reset {
                        force = true;
                        continue;
                    }
                    return Ok(Frame::Scene {
                        width: done.at.0,
                        scale: done.at.1,
                        bytes,
                        images,
                        reset: done.reset,
                    });
                }
            }
        }
    }

    /// Keeps the image data records of a scene that the presenter took, for [`RenderedDoc::upload`]. With `reset`, the
    /// records of the scenes before go: the presenter lost those images, and this scene has them all.
    pub fn queue_uploads(&mut self, images: Vec<Vec<u8>>, reset: bool) {
        if reset {
            self.uploads.clear();
        }
        self.uploads.extend(images);
    }

    /// Gives the waiting image data records to `send`, one at a time, until `budget` is used, so the upload of the
    /// images of a mail spreads over frames. Returns the count still waiting, or the first error of `send`; then the
    /// rest go, as the presenter needs a reset scene.
    pub fn upload(&mut self, budget: Duration, mut send: impl FnMut(&[u8]) -> i32) -> i32 {
        let start = Instant::now();
        while let Some(image) = self.uploads.pop_front() {
            let code = send(&image);
            if code != 0 {
                self.uploads.clear();
                return code;
            }
            if start.elapsed() >= budget {
                break;
            }
        }
        self.uploads.len() as i32
    }

    /// The paper under the mail as `#rrggbb`: empty for mail with no background of its own (the tiles are then
    /// transparent), the most common dark color of mail that is already dark (when dark colors were asked for), the
    /// dark paper with dark colors, else white.
    pub fn paper(&self) -> &str {
        &self.colors.paper
    }

    /// True when the tiles show dark colors. False for mail that is already dark.
    pub fn dark(&self) -> bool {
        self.colors.dark
    }

    /// True when the mail is dark by itself. Then dark colors do not apply to it.
    pub fn already_dark(&self) -> bool {
        self.colors.already_dark
    }

    /// Asks for dark or original colors. Layout does not change: only the next tiles change.
    pub fn set_dark(&mut self, dark: bool) -> Result<()> {
        let id = self.id;
        self.colors = self.renderer.call(move |docs| {
            let doc = docs.open.get_mut(&id).ok_or_else(missing)?;
            doc.wants_dark = dark;
            Ok::<_, Error>(doc.colors())
        })??;
        Ok(())
    }

    fn set_size(&mut self, size: Size) {
        (
            self.content_width,
            self.width_px,
            self.height_px,
            self.quote_top,
        ) = size;
    }

    /// Draws the rows `y..y + height` into `bgra`.
    ///
    /// The format is BGRA, premultiplied, row-major, stride `width_px * 4`: on the opaque paper, or transparent where
    /// the mail paints nothing when [`RenderedDoc::paper`] is empty. `bgra` must hold exactly
    /// `width_px * height * 4` bytes.
    pub fn tile(&self, y: u32, height: u32, bgra: &mut [u8]) -> Result<()> {
        let width = self.width_px;
        if height == 0 || height > u32::from(u16::MAX) {
            return Err(Error::Invalid(format!("bad tile height {height}")));
        }
        if bgra.len() != width as usize * height as usize * 4 {
            return Err(Error::Invalid(format!(
                "tile buffer has {} bytes, expected {width} x {height} x 4",
                bgra.len()
            )));
        }
        let id = self.id;
        let (rgba, paper) = self.renderer.call(move |docs| {
            let doc = docs.open.get_mut(&id).ok_or_else(missing)?;
            let painter = docs
                .painter
                .get_or_insert_with(|| VelloCpuImageRenderer::new(width, height));
            Ok::<_, Error>((doc.paint(painter, y, height), doc.paper()))
        })??;
        if rgba.len() != bgra.len() {
            return Err(Error::Invalid(
                "the document width does not match; resize it again".into(),
            ));
        }
        let pixels = bgra
            .as_chunks_mut::<4>()
            .0
            .iter_mut()
            .zip(rgba.as_chunks::<4>().0);

        // Vello gives premultiplied RGBA on transparent black.
        let Some(paper) = paper else {
            for (out, px) in pixels {
                out.copy_from_slice(&[px[2], px[1], px[0], px[3]]);
            }
            return Ok(());
        };

        // Add the paper under it: c + paper * (255 - a) / 255. For white this is c + (255 - a).
        let [r, g, b, _] = paper.to_rgba8().to_u8_array();
        for (out, px) in pixels {
            let under = |paper: u8| (u16::from(paper) * u16::from(255 - px[3]) / 255) as u8;
            out.copy_from_slice(&[
                px[2].saturating_add(under(b)),
                px[1].saturating_add(under(g)),
                px[0].saturating_add(under(r)),
                255,
            ]);
        }
        Ok(())
    }

    /// Tells what is at device point (`x`, `y`) in the document: the link, and whether the point is over text.
    /// Returns `None` over a place with neither, such as empty paper. `y` includes the scroll.
    ///
    /// Gives only `http`, `https` and `mailto` links. Other schemes give no `href`.
    pub fn hit(&self, x: f32, y: f32) -> Option<Hit> {
        let id = self.id;
        self.renderer
            .call(move |docs| docs.open.get(&id).and_then(|doc| doc.hit(x, y)))
            .ok()
            .flatten()
    }

    /// Gives the PNG bytes of the image at device point (`x`, `y`) of the document, or `None` over no image, for Copy
    /// image and Save image. A raster image comes at its own size, an SVG at the size that it shows.
    pub fn image_png(&self, x: f32, y: f32) -> Option<Vec<u8>> {
        let id = self.id;
        self.renderer
            .call(move |docs| {
                docs.open
                    .get(&id)
                    .and_then(|doc| doc.drawing.image_png(doc.css(x, y)))
            })
            .ok()
            .flatten()
    }

    /// Turns on playing of the animated GIFs of the document and lists them, in device pixels with the scroll, for the
    /// app to play over the tiles. From then on the tiles leave these images out, so the app must ask before
    /// it draws tiles, and again after each new layout. Other images, and GIFs past [`lite::MAX_ANIMATED`], stay in
    /// the tiles as still images.
    pub fn animated_images(&self) -> Vec<AnimatedImage> {
        let id = self.id;
        self.renderer
            .call(move |docs| {
                docs.open.get_mut(&id).map_or_else(Vec::new, |doc| {
                    doc.animate = true;
                    doc.drawing.animate = true;
                    let scale = f64::from(doc.device_scale());
                    let px = |r: kurbo::Rect| {
                        [
                            (r.x0 * scale) as f32,
                            (r.y0 * scale) as f32,
                            (r.width() * scale) as f32,
                            (r.height() * scale) as f32,
                        ]
                    };
                    doc.drawing
                        .animated_images()
                        .into_iter()
                        .map(|a| AnimatedImage {
                            key: a.key,
                            rect: px(a.rect),
                            visible: px(a.visible),
                        })
                        .collect()
                })
            })
            .unwrap_or_default()
    }

    /// The encoded bytes of the animated image `key` of [`RenderedDoc::animated_images`], or `None`. Nothing loads:
    /// the bytes are the ones that the document already has.
    pub fn animation_bytes(&self, key: &str) -> Option<Vec<u8>> {
        let (id, key) = (self.id, key.to_owned());
        self.renderer
            .call(move |docs| {
                docs.open
                    .get(&id)
                    .and_then(|doc| doc.drawing.animation_bytes(&key))
            })
            .ok()
            .flatten()
    }

    /// Changes the text selection at device point (`x`, `y`) of the document, and gives the new selection.
    ///
    /// The selection stays until the next `select` or `resize`. The tiles never show it: the app draws the rectangles.
    pub fn select(&self, mode: SelectMode, x: f32, y: f32) -> Result<Selection> {
        let id = self.id;
        self.renderer.call(move |docs| {
            let doc = docs.open.get_mut(&id).ok_or_else(missing)?;
            Ok::<_, Error>(doc.select(mode, x, y))
        })?
    }

    /// Gives the selected text, with `\r\n` between blocks. Empty with no selection.
    pub fn selection_text(&self) -> Result<String> {
        let id = self.id;
        self.renderer.call(move |docs| {
            let doc = docs.open.get(&id).ok_or_else(missing)?;
            Ok::<_, Error>(doc.selection_text())
        })?
    }
}

impl Drop for RenderedDoc {
    fn drop(&mut self) {
        let id = self.id;
        let _ = self.renderer.send(Box::new(move |docs| {
            docs.open.remove(&id);
            // The painter holds buffers the size of the last tile. With no mail open, nothing needs them.
            if docs.open.is_empty() {
                docs.painter = None;
            }
        }));
    }
}

/// The error for a document id that is not open.
fn missing() -> Error {
    Error::NotFound("the document is closed".into())
}

/// Converts a width in DIPs to device pixels. A tile row has at most `MAX_TILE_WIDTH_PX` pixels.
fn device_width(width_dip: f32, scale: f32) -> Result<u32> {
    let width = (width_dip * scale).ceil();
    if !(scale > 0.0 && (1.0..=MAX_TILE_WIDTH_PX as f32).contains(&width)) {
        return Err(Error::Invalid(format!(
            "bad width {width_dip} at scale {scale}"
        )));
    }
    Ok(width as u32)
}

/// Content width, tile width, height and the top of the history gap, as `RenderedDoc` keeps them.
type Size = (f32, u32, u32, Option<u32>);

/// State of the render thread.
struct Docs {
    next_id: u64,
    open: HashMap<u64, Doc>,
    /// One painter for all tiles. Each tile resizes it.
    painter: Option<VelloCpuImageRenderer>,
    /// The job queue of this thread, for remote loads that finish. Weak, so the loads do not keep the thread alive.
    jobs: Weak<Sender<Job>>,
    changed: Option<ChangeSink>,
    local_only: bool,
    /// The one runtime and HTTP client of all remote loads. Made at the first document with remote images.
    net: Option<SharedNet>,
}

/// The runtime and the HTTP client of remote loads, shared by all documents.
struct SharedNet {
    runtime: Option<Runtime>,
    client: reqwest::Client,
    /// Count of the threads that the runtime started. Tests read it.
    #[cfg(test)]
    started: Arc<std::sync::atomic::AtomicUsize>,
}

impl Drop for SharedNet {
    fn drop(&mut self) {
        // A normal drop waits for DNS lookups that are still running. This one does not.
        if let Some(runtime) = self.runtime.take() {
            runtime.shutdown_background();
        }
    }
}

impl Docs {
    /// The shared remote loader. Starts it at the first call.
    fn net(&mut self) -> Result<&SharedNet> {
        if self.net.is_none() {
            let mut builder = tokio::runtime::Builder::new_multi_thread();
            builder
                .worker_threads(NET_THREADS)
                .max_blocking_threads(DNS_THREADS)
                .thread_name("mail-render-net")
                .enable_all();
            #[cfg(test)]
            let started = Arc::new(std::sync::atomic::AtomicUsize::new(0));
            #[cfg(test)]
            {
                let started = started.clone();
                builder.on_thread_start(move || {
                    started.fetch_add(1, std::sync::atomic::Ordering::SeqCst);
                });
            }
            let runtime = builder
                .build()
                .map_err(|e| Error::Network(format!("cannot start image loads: {e}")))?;
            let client = reqwest::Client::builder()
                .user_agent(IMAGE_USER_AGENT)
                .connect_timeout(CONNECT_TIMEOUT)
                .timeout(LOAD_TIMEOUT)
                .build()
                .map_err(|e| Error::Network(format!("cannot start image loads: {e}")))?;
            self.net = Some(SharedNet {
                runtime: Some(runtime),
                client,
                #[cfg(test)]
                started,
            });
        }
        self.net.as_ref().ok_or_else(stopped)
    }

    /// The remote loader of document `id`: `http` and `https` only, and with `local_only` only `127.0.0.1` and
    /// `localhost`. A finished load queues [`Docs::arrived`] on this thread.
    fn fetcher(&mut self, id: u64) -> Result<lite::Fetch> {
        let (jobs, local_only) = (self.jobs.clone(), self.local_only);
        let net = self.net()?;
        let client = net.client.clone();
        let runtime = net.runtime.as_ref().ok_or_else(stopped)?.handle().clone();
        Ok(Box::new(move |src: &str| {
            let Ok(url) = url::Url::parse(src) else {
                return false;
            };
            let local = matches!(url.host_str(), Some("127.0.0.1" | "localhost"));
            if !matches!(url.scheme(), "http" | "https") || (local_only && !local) {
                return false;
            }
            let (client, jobs, src) = (client.clone(), jobs.clone(), src.to_owned());
            runtime.spawn(async move {
                let bytes = download(&client, url).await;
                if let Some(jobs) = jobs.upgrade() {
                    let _ = jobs.send(Box::new(move |docs: &mut Docs| {
                        docs.arrived(id, &src, bytes)
                    }));
                }
            });
            true
        }))
    }

    /// A remote image of document `id` arrived, or failed.
    fn arrived(&mut self, id: u64, src: &str, bytes: Option<Vec<u8>>) {
        let Some(doc) = self.open.get_mut(&id) else {
            // The document closed before the load finished.
            return;
        };
        if let Some(page) = doc.page.as_mut() {
            page.image_arrived(src, bytes);
        }
        self.woken(id);
    }

    /// Lays out document `id` again now, or `CHANGE_GAP` after its last new layout.
    fn woken(&mut self, id: u64) {
        let Some(doc) = self.open.get_mut(&id) else {
            return;
        };
        if doc.relayout_queued {
            return;
        }
        let wait = doc.last_change.map_or(Duration::ZERO, |at| {
            (at + CHANGE_GAP).saturating_duration_since(Instant::now())
        });
        if wait.is_zero() {
            self.relayout(id);
            return;
        }
        doc.relayout_queued = true;
        let jobs = self.jobs.clone();
        let waiter = thread::Builder::new().name("mail-render-wait".into());
        let _ = waiter.spawn(move || {
            thread::sleep(wait);
            if let Some(jobs) = jobs.upgrade() {
                let _ = jobs.send(Box::new(move |docs: &mut Docs| docs.relayout(id)));
            }
        });
    }

    /// Lays out document `id` with the loads that are in, and tells the [`ChangeSink`]: an image of a fixed size changes
    /// no size, but its tiles must be drawn again.
    fn relayout(&mut self, id: u64) {
        let Some(doc) = self.open.get_mut(&id) else {
            return;
        };
        doc.relayout_queued = false;
        doc.last_change = Some(Instant::now());
        let before = doc.size();
        doc.layout();
        if doc.size() != before {
            // Boxes moved, so the selection goes, as at a resize.
            doc.selection = None;
            doc.drag_pending = false;
        }
        if let Some(changed) = &self.changed {
            changed(id);
        }
    }
}

/// Loads the bytes of a remote image, at most `lite::MAX_IMAGE_BYTES`.
async fn download(client: &reqwest::Client, url: url::Url) -> Option<Vec<u8>> {
    let mut response = client.get(url).send().await.ok()?.error_for_status().ok()?;
    let mut bytes = Vec::new();
    while let Some(chunk) = response.chunk().await.ok()? {
        bytes.extend_from_slice(&chunk);
        if bytes.len() > lite::MAX_IMAGE_BYTES {
            return None;
        }
    }
    Some(bytes)
}

/// The HTML that litehtml gets, whether the mail has trailing history, whether a gap marks shown history, and
/// whether the plain-text fallback was cut.
///
/// Hidden history goes before the size check: a long thread is deep and big mostly by its history. Mail that is still
/// too deep or too big gives its text/plain part, or the text of its HTML, as plain text. Mail that needs no change
/// keeps its HTML as it is.
fn mail_html(
    html: &str,
    text: Option<&str>,
    quote: Option<Quote>,
) -> (String, bool, bool, dark::Scheme, bool) {
    let tree = dom::parse(html);
    let scheme = dark::scheme(&tree);
    let found = quote.map_or_else(Vec::new, |quote| history::find(&tree, quote.forward));
    let has_quote = !found.is_empty();
    let show = quote.is_some_and(|quote| quote.show);
    if has_quote && !show {
        history::remove(&found);
    }
    if dom::too_big(&tree, &LIMITS) {
        let (html, plain_quote, cut) = plain_html(html, text, quote);
        return (html, has_quote || plain_quote, false, scheme, cut);
    }
    // Inline SVG goes first: `||` must not skip it.
    let changed = dom::inline_svgs_to_images(&tree) || has_quote;
    let gap = has_quote && show;
    if gap && let Some(first) = found.first() {
        history::insert_gap(first);
    }
    let html = if changed {
        dom::to_html(&tree)
    } else {
        html.to_owned()
    };
    (html, has_quote, gap, scheme, false)
}

/// The plain-text fallback of a mail: its text/plain part, or the text of its HTML, cut at `LIMITS.text`, and whether
/// it has trailing history, and whether it was cut. With `quote`, the history goes by the plain-text rules unless it shows.
fn plain_html(html: &str, text: Option<&str>, quote: Option<Quote>) -> (String, bool, bool) {
    let mut text = text.map_or_else(|| mail_parser::html_to_text(html), str::to_owned);
    let mut has_quote = false;
    if let Some(quote) = quote {
        let subject = if quote.forward { "Fwd:" } else { "" };
        let (new, history) = crate::mime::split_plain_history(&text, subject);
        has_quote = history.is_some();
        if has_quote && !quote.show {
            text = new;
        }
    }
    let cut = text.len() > LIMITS.text;
    if cut {
        let mut end = LIMITS.text;
        while !text.is_char_boundary(end) {
            end -= 1;
        }
        text.truncate(end);
    }
    (prepare::plain_to_html(&text), has_quote, cut)
}

/// One document on the render thread.
struct Doc {
    /// The litehtml document. `None` only when even the plain-text fallback failed: the mail then shows nothing.
    page: Option<lite::Page>,
    /// The mail as it came, for the plain-text fallback when layout fails. Empty once the document is plain text.
    source: Option<(String, Option<String>, Option<Quote>)>,
    /// What litehtml drew for the current layout.
    drawing: lite::Drawing,
    scale: f32,
    /// Viewport width in DIPs.
    width_dip: f32,
    /// Width and height of the document in CSS px.
    css_size: (f32, f32),
    /// Width of a tile row in device pixels. See `RenderedDoc::width_px`.
    width_px: u32,
    /// The top of the gap before shown history in CSS px.
    gap_top: Option<f32>,
    /// True when dark colors are asked for.
    wants_dark: bool,
    /// True when the mail paints its own background over most of its first 2000 px. Its paper is then opaque.
    own_background: bool,
    /// The paper of mail that is dark by itself, or `None`. Found once, after the first layout.
    own_paper: Option<Color>,
    /// How the mail asks to be shown in dark mode. See [`dark::scheme`].
    scheme: dark::Scheme,
    /// The text selection as anchor and focus.
    selection: Option<(select::Pos, select::Pos)>,
    // True after a start on empty paper, until the drag reaches text.
    drag_pending: bool,
    /// True while a layout for arrived images waits for `CHANGE_GAP`.
    relayout_queued: bool,
    /// The time of the last layout for arrived images.
    last_change: Option<Instant>,
    /// True when the mail has trailing history, shown or removed.
    has_quote: bool,
    /// True when an empty block marks shown history.
    gap: bool,
    /// True when the plain-text fallback was cut at the text limit. See [`RenderedDoc::cut`].
    cut: bool,
    /// True when the app plays the animated images over the tiles. See [`RenderedDoc::animated_images`].
    animate: bool,
    /// True when text measures with DirectWrite for the Direct2D presenter. See [`Prepared::direct_write`].
    direct_write: bool,
    /// The keys of the images that the Direct2D presenter has. See [`Doc::scene`].
    sent: HashMap<u64, u64>,
    /// The keys of the GIFs whose played frames the mail budget paid. See [`Doc::scene`].
    played: HashSet<u64>,
}

impl Doc {
    /// Parses and lays out a document. With `fetch`, it starts the loads of remote images and does not wait.
    /// With `quote`, the quoted history of the mail goes, or gets a gap before it. See [`history`].
    #[cfg(test)]
    fn open(
        html: &str,
        text: Option<&str>,
        width_dip: f32,
        scale: f32,
        fetch: Option<lite::Fetch>,
        quote: Option<Quote>,
    ) -> Result<Self> {
        let source = (html.to_owned(), text.map(str::to_owned));
        Self::open_with(source, (width_dip, scale), fetch, quote, false)
    }

    /// [`Doc::open`], with DirectWrite text when `direct_write`. Takes the HTML and text by value: the
    /// document keeps them for the plain-text fallback, so they are not copied again.
    fn open_with(
        (html, text): (String, Option<String>),
        (width_dip, scale): (f32, f32),
        fetch: Option<lite::Fetch>,
        quote: Option<Quote>,
        direct_write: bool,
    ) -> Result<Self> {
        let width_px = device_width(width_dip, scale)?;
        let source = (html, text, quote);
        let text = source.1.as_deref();
        let (html, has_quote, gap, scheme, mut cut) = mail_html(&source.0, text, quote);
        let height = VIEWPORT_HEIGHT_PX as f32 / scale;
        let page = match lite::Page::new(&html, MAIL_CSS, width_dip, height, fetch, direct_write) {
            Some(page) => page,
            None => {
                let plain = plain_html(&source.0, text, quote);
                cut = plain.2;
                lite::Page::new(&plain.0, MAIL_CSS, width_dip, height, None, direct_write)
                    .ok_or_else(|| Error::Invalid("the mail cannot be laid out".into()))?
            }
        };
        let mut doc = Self {
            page: Some(page),
            source: Some(source),
            drawing: lite::Drawing::default(),
            scale,
            width_dip,
            css_size: (width_dip, 0.0),
            width_px,
            gap_top: None,
            wants_dark: false,
            own_background: false,
            own_paper: None,
            scheme,
            selection: None,
            drag_pending: false,
            relayout_queued: false,
            last_change: None,
            has_quote,
            gap,
            cut,
            animate: false,
            direct_write,
            sent: HashMap::new(),
            played: HashSet::new(),
        };
        doc.layout();
        (doc.own_background, doc.own_paper) =
            dark::own_paper(&doc.drawing.fills, width_dip, doc.css_size.1);
        Ok(doc)
    }

    /// Lays out the document again for a new viewport width or scale. The caller checked the width.
    fn resize(&mut self, width_dip: f32, scale: f32) {
        self.scale = scale;
        self.width_dip = width_dip;
        self.selection = None;
        self.drag_pending = false;
        self.layout();
    }

    /// Lays out at the viewport width and draws.
    ///
    /// When litehtml fails or runs past `MAX_LAYOUT_TIME`, its document stopped half way and is dropped: the mail
    /// shows as plain text from then on. When even that fails, the mail shows nothing.
    fn layout(&mut self) {
        if self.try_layout() {
            return;
        }
        self.page = None;
        // The pictures of the new page are new: their images go to the presenter again.
        self.sent.clear();
        self.played.clear();
        if let Some((html, text, quote)) = self.source.take() {
            let height = VIEWPORT_HEIGHT_PX as f32 / self.scale;
            let plain = plain_html(&html, text.as_deref(), quote);
            self.cut = plain.2;
            self.page = lite::Page::new(
                &plain.0,
                MAIL_CSS,
                self.width_dip,
                height,
                None,
                self.direct_write,
            );
            self.gap = false;
            if self.try_layout() {
                return;
            }
            self.page = None;
        }
        self.drawing = lite::Drawing::default();
        self.css_size = (self.width_dip, 0.0);
        self.gap_top = None;
        self.width_px = (self.content_width() * self.scale).ceil() as u32;
    }

    /// One layout and draw of the page. False when there is no page or litehtml failed.
    fn try_layout(&mut self) -> bool {
        let Some(page) = self.page.as_mut() else {
            return false;
        };
        let height = VIEWPORT_HEIGHT_PX as f32 / self.scale;
        // One layout at the reader width, as a web page: wider content scrolls sideways.
        let Some(size) = page.layout(self.width_dip, height, MAX_LAYOUT_TIME) else {
            return false;
        };
        self.drawing = page.draw();
        self.drawing.animate = self.animate;
        let ink = self.drawing.ink;
        self.css_size = (size.0.max(ink.x1 as f32), size.1.max(ink.y1 as f32));
        self.gap_top = if self.gap {
            page.element_top(&format!("[{}]", history::GAP_ATTRIBUTE))
        } else {
            None
        };
        self.width_px = (self.content_width() * self.scale).ceil() as u32;
        true
    }

    /// Device px per CSS px.
    fn device_scale(&self) -> f32 {
        self.scale
    }

    /// A device point in CSS px.
    fn css(&self, x: f32, y: f32) -> Point {
        let scale = f64::from(self.device_scale());
        Point::new(f64::from(x) / scale, f64::from(y) / scale)
    }

    /// Content width, tile width, height and the top of the history gap, as `RenderedDoc` keeps them.
    fn size(&self) -> Size {
        let quote_top = self
            .gap_top
            .map(|top| (top * self.device_scale()).round() as u32);
        (
            self.content_width(),
            self.width_px,
            self.height_px(),
            quote_top,
        )
    }

    /// Width of the content in DIPs. Content that fits gives the exact viewport width, so the reader does not scroll
    /// sideways by a fraction of a pixel. Wider content stops at `MAX_CONTENT_DIP`, and the tile row at
    /// `MAX_TILE_WIDTH_PX`.
    fn content_width(&self) -> f32 {
        let cap = MAX_CONTENT_DIP
            .min((MAX_TILE_WIDTH_PX as f32 / self.scale).floor())
            .max(self.width_dip);
        let right = self.css_size.0;
        if right > self.width_dip + 1.0 {
            right.ceil().min(cap)
        } else {
            self.width_dip
        }
    }

    /// Height of the document in device pixels: the bottom of the lowest box that shows, or of the lowest ink.
    /// `visibility:hidden` boxes and the content of a box that clips its overflow do not count.
    fn height_px(&self) -> u32 {
        (self.css_size.1 * self.device_scale()).ceil() as u32
    }

    /// True when the tiles show dark colors: dark mode, on mail that is not dark by itself and does not keep its own
    /// colors (see [`dark::Scheme`]).
    fn dark(&self) -> bool {
        self.wants_dark && self.own_paper.is_none() && self.scheme == dark::Scheme::Map
    }

    /// The paper under the mail, or `None` for transparent tiles. See `RenderedDoc::paper`. Light-only mail shows on
    /// white paper in dark mode, as in Spark; mail that keeps its own dark colors shows on the window.
    fn paper(&self) -> Option<Color> {
        match (self.wants_dark, self.own_paper, self.scheme) {
            (true, Some(own), _) => Some(own),
            (true, _, dark::Scheme::Light) => Some(Color::WHITE),
            _ if !self.own_background => None,
            (true, None, dark::Scheme::Map) => Some(dark::paper()),
            _ => Some(Color::WHITE),
        }
    }

    /// The colors as `RenderedDoc` keeps them.
    fn colors(&self) -> Colors {
        Colors {
            paper: self.paper().map(dark::hex).unwrap_or_default(),
            dark: self.dark(),
            already_dark: self.own_paper.is_some(),
        }
    }

    /// Paints the rows `y..y + height` as premultiplied RGBA on transparent black.
    fn paint(&self, painter: &mut VelloCpuImageRenderer, y: u32, height: u32) -> Vec<u8> {
        let width = self.width_px;
        painter.resize(width, height);
        let mut rgba = vec![0; width as usize * height as usize * 4];
        let (dark, scale) = (self.dark(), f64::from(self.device_scale()));
        let drawing = &self.drawing;
        painter.render(
            |scene| {
                drawing.paint(
                    scene,
                    scale,
                    f64::from(y),
                    f64::from(width),
                    f64::from(height),
                    dark,
                )
            },
            &mut rgba,
        );
        rgba
    }

    /// The drawing as the command stream of the Direct2D presenter (see `lite::scene`). With `reset`, every image goes
    /// out as data; else only the ones that the last scene did not use.
    fn scene(&mut self, reset: bool) -> (Vec<u8>, Vec<Vec<u8>>) {
        if reset {
            self.sent.clear();
        }
        let (dark, scale) = (self.dark(), f64::from(self.device_scale()));
        let budget = self.page.as_ref().map(lite::Page::budget);
        self.drawing.scene(
            scale,
            dark,
            &mut self.sent,
            (budget.as_ref(), &mut self.played),
        )
    }

    /// What is at device point (`x`, `y`). See `RenderedDoc::hit`.
    fn hit(&self, x: f32, y: f32) -> Option<Hit> {
        let at = self.css(x, y);
        let href = self.page.as_ref()?;
        let href = href.href_at(at.x as f32, at.y as f32).and_then(|href| {
            let href = href.trim();
            let scheme = href.split_once(':')?.0.to_ascii_lowercase();
            matches!(scheme.as_str(), "http" | "https" | "mailto").then(|| href.to_owned())
        });
        let text = self.drawing.runs.iter().any(|run| run.rect.contains(at));
        (href.is_some() || text).then_some(Hit { href, text })
    }

    /// Changes the selection. See `RenderedDoc::select`.
    fn select(&mut self, mode: SelectMode, x: f32, y: f32) -> Selection {
        let at = self.css(x, y);
        let scale = f64::from(self.device_scale());
        let runs = select::Runs::new(&self.drawing.runs);
        let found = runs.position_at(at.x, at.y);
        // A drag that starts on empty paper anchors at the first text that it reaches, as a browser does.
        let pending = std::mem::replace(
            &mut self.drag_pending,
            mode == SelectMode::Start && found.is_none(),
        );
        self.selection = match (mode, found) {
            (SelectMode::Start, Some(pos)) => Some((pos, pos)),
            (SelectMode::Extend, Some(pos)) if pending => Some((pos, pos)),
            // A drag over empty space keeps the last focus.
            (SelectMode::Extend, Some(pos)) => self.selection.map(|(anchor, _)| (anchor, pos)),
            (SelectMode::Extend, None) if pending => {
                self.drag_pending = true;
                None
            }
            (SelectMode::Extend, None) => self.selection,
            (SelectMode::Word, Some(pos)) => runs.word_at(pos),
            (SelectMode::All, _) => runs.all(),
            _ => None,
        };
        let rects: Vec<[f32; 4]> = self
            .selection
            .map(|(a, b)| runs.rects(a, b))
            .unwrap_or_default()
            .into_iter()
            .map(|r| {
                [
                    (r.x0 * scale) as f32,
                    (r.y0 * scale) as f32,
                    (r.width() * scale) as f32,
                    (r.height() * scale) as f32,
                ]
            })
            .collect();
        Selection {
            has_selection: !rects.is_empty(),
            rects,
        }
    }

    /// The selected text. See `RenderedDoc::selection_text`.
    fn selection_text(&self) -> String {
        self.selection
            .map(|(a, b)| select::Runs::new(&self.drawing.runs).text(a, b))
            .unwrap_or_default()
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn open(renderer: &Renderer, html: &str, width_dip: f32) -> RenderedDoc {
        RenderedDoc::new(renderer, html, width_dip, 1.0, false, false).unwrap()
    }

    fn open_dark(renderer: &Renderer, html: &str, dark: bool) -> RenderedDoc {
        RenderedDoc::new(renderer, html, 300.0, 1.0, false, dark).unwrap()
    }

    fn whole_tile(doc: &RenderedDoc) -> Vec<u8> {
        let height = doc.height_px().clamp(1, 1024);
        let mut bgra = vec![0u8; doc.width_px() as usize * height as usize * 4];
        doc.tile(0, height, &mut bgra).unwrap();
        bgra
    }

    /// The text runs that litehtml drew for `doc`: their text and box in CSS px.
    fn runs(renderer: &Renderer, doc: &RenderedDoc) -> Vec<(String, kurbo::Rect)> {
        let id = doc.id;
        renderer
            .call(move |docs| {
                docs.open[&id]
                    .drawing
                    .runs
                    .iter()
                    .map(|run| (run.text.clone(), run.rect))
                    .collect()
            })
            .unwrap()
    }

    /// The BGRA pixel at (`x`, `y`) of a tile `width` px wide.
    fn pixel(bgra: &[u8], width: u32, x: f64, y: f64) -> [u8; 4] {
        let at = (y as usize * width as usize + x as usize) * 4;
        bgra[at..at + 4].try_into().unwrap()
    }

    /// 20 x 20 PNG: the left half red, the right half green.
    const RED_GREEN_PNG: &str = "iVBORw0KGgoAAAANSUhEUgAAABQAAAAUCAIAAAAC64paAAAAHUlEQVR42mP4z8CABzEswItGNY9qHtU8qnlgNQMA4DtESDKT2/QAAAAASUVORK5CYII=";

    #[test]
    fn images_keep_their_pixels_in_dark_mode() {
        let html = format!(
            r#"<body style="margin:0"><img src="data:image/png;base64,{RED_GREEN_PNG}" style="display:block;width:20px;height:20px"><p>Text under the image.</p></body>"#
        );
        let r = Renderer::new().unwrap();
        let light = open_dark(&r, &html, false);
        let dark = open_dark(&r, &html, true);
        assert!(dark.dark());
        let (light, dark_tile) = (whole_tile(&light), whole_tile(&dark));
        let width = 300;
        let image = |bgra: &[u8]| -> Vec<[u8; 4]> {
            let px = bgra.as_chunks::<4>().0;
            (0..20)
                .flat_map(|y| px[y * width..y * width + 20].to_vec())
                .collect()
        };
        assert_eq!(image(&light), image(&dark_tile));
        assert_eq!(image(&dark_tile)[0], [0, 0, 255, 255]);
        assert_eq!(image(&dark_tile)[19], [0, 0xa0, 0, 255]);
        // The mail has no background of its own, so the paper next to the image is transparent.
        assert_eq!(dark.paper(), "");
        assert_eq!(&dark_tile[30 * 4..31 * 4], [0, 0, 0, 0]);
    }

    #[test]
    fn dark_wrapper_in_clear_body_gets_dark_paper() {
        let html = r##"<body><table width="100%" bgcolor="#111111" style="color:#eee;height:600px"><tr><td>Dark mail in a wrapper table.</td></tr></table></body>"##;
        let r = Renderer::new().unwrap();
        let doc = open_dark(&r, html, true);
        assert!(!doc.dark());
        assert!(doc.already_dark());
        assert_eq!(doc.paper(), "#111111");
        let bgra = whole_tile(&doc);
        let px = &bgra[(2 * 300 + 2) * 4..(2 * 300 + 3) * 4];
        assert_ne!(px, [255, 255, 255, 255], "the margin of the body is white");

        // A light request still knows that the mail is dark, and keeps white paper.
        let light = open_dark(&r, html, false);
        assert!(light.already_dark());
        assert_eq!(light.paper(), "#ffffff");
    }

    #[test]
    fn svg_images_keep_colors_and_inline_svg_is_mapped() {
        // A red square as an SVG image, as a CSS background, and as inline SVG.
        let svg = "%3Csvg xmlns='http://www.w3.org/2000/svg' width='20' height='20'%3E%3Crect width='20' height='20' fill='%23ff0000'/%3E%3C/svg%3E";
        let html = format!(
            r##"<body style="margin:0"><img src="data:image/svg+xml,{svg}" style="display:block;width:20px;height:20px"><div style="width:20px;height:20px;background-image:url(&quot;data:image/svg+xml,{svg}&quot;)"></div><svg width="20" height="20" style="display:block"><rect width="20" height="20" fill="#ff0000"/></svg></body>"##
        );
        let r = Renderer::new().unwrap();
        let doc = open_dark(&r, &html, true);
        let bgra = whole_tile(&doc);
        let at = |y: usize| &bgra[(y * 300 + 10) * 4..(y * 300 + 11) * 4];
        assert_eq!(at(10), [0, 0, 255, 255], "the SVG image");
        assert_eq!(at(30), [0, 0, 255, 255], "the SVG background");
        assert_ne!(at(50), [0, 0, 255, 255], "the inline SVG");
        assert!(
            at(50)[2] > at(50)[1],
            "the inline SVG keeps a red hue: {:?}",
            at(50)
        );

        // A tile lower in the document finds the same boxes.
        let mut lower = vec![0u8; 300 * 30 * 4];
        doc.tile(25, 30, &mut lower).unwrap();
        let at = |y: usize| &lower[(y * 300 + 10) * 4..(y * 300 + 11) * 4];
        assert_eq!(
            at(5),
            [0, 0, 255, 255],
            "the SVG background in a lower tile"
        );
        assert_ne!(at(25), [0, 0, 255, 255], "the inline SVG in a lower tile");
    }

    #[test]
    fn dark_mail_is_not_inverted() {
        let html =
            "<style>body{background:#111;color:#eee}</style><p>Dark mail with light text.</p>";
        let r = Renderer::new().unwrap();
        let light = open_dark(&r, html, false);
        let dark = open_dark(&r, html, true);
        assert!(!dark.dark());
        assert_eq!(whole_tile(&light), whole_tile(&dark));
        assert_eq!(dark.paper(), "#111111");
    }

    #[test]
    fn light_request_never_transforms() {
        let html = "<h1 style=\"margin:40px;color:#1a73e8\">Hello Mail</h1>";
        let r = Renderer::new().unwrap();
        let light = open_dark(&r, html, false);
        assert!(!light.dark());
        // No background of its own: the tiles are transparent.
        assert_eq!(light.paper(), "");
        let bgra = whole_tile(&light);
        assert_eq!(&bgra[..4], [0, 0, 0, 0]);

        // A dark document set back to light draws the same pixels.
        let mut toggled = open_dark(&r, html, true);
        toggled.set_dark(false).unwrap();
        assert_eq!(toggled.paper(), "");
        assert_eq!(whole_tile(&toggled), bgra);
    }

    #[test]
    fn set_dark_redraws_without_relayout() {
        let r = Renderer::new().unwrap();
        let mut doc = open_dark(&r, &paragraphs(30), false);
        let (height, width) = (doc.height_px(), doc.content_width());
        let light = whole_tile(&doc);

        doc.set_dark(true).unwrap();
        assert!(doc.dark());
        assert_eq!(doc.paper(), "");
        assert_eq!((doc.height_px(), doc.content_width()), (height, width));
        let dark = whole_tile(&doc);
        assert_eq!(&dark[..4], [0, 0, 0, 0]);
        // Text turns light on the dark paper.
        assert!(dark.as_chunks::<4>().0.iter().any(|px| px[0] > 200));

        doc.set_dark(false).unwrap();
        assert_eq!(whole_tile(&doc), light);
    }

    /// A mail body with `html` and no text/plain part.
    fn mail(html: &str) -> Prepared {
        Prepared {
            html: html.to_owned(),
            ..Default::default()
        }
    }

    fn paragraphs(count: usize) -> String {
        (0..count)
            .map(|i| format!("<p>Paragraph {i} with some text in it.</p>"))
            .collect()
    }

    #[test]
    fn unstyled_mail_defaults_to_sans_serif() {
        let doc = Doc::open(
            r#"<p>Hello</p><pre style="font-family:inherit">text</pre>"#,
            None,
            300.0,
            1.0,
            None,
            None,
        )
        .unwrap();
        let families = doc.page.as_ref().unwrap().families();
        assert!(!families.is_empty());
        for family in &families {
            assert!(family.contains("Segoe UI"), "{families:?}");
        }
    }

    #[test]
    fn render_height_grows_with_content() {
        let r = Renderer::new().unwrap();
        let short = open(&r, &paragraphs(2), 400.0);
        let long = open(&r, &paragraphs(20), 400.0);
        assert!(short.height_px() > 0);
        assert!(long.height_px() > short.height_px() * 5);
    }

    #[test]
    fn same_color_cells_meet_without_a_seam() {
        // Two cells with one background, split at a fraction of a device pixel: browsers snap
        // each background to whole pixels, so the bar shows no lighter line where they meet.
        let r = Renderer::new().unwrap();
        for scale in [1.25_f32, 1.5] {
            for width in [301, 333, 347] {
                let html = format!(
                    "<body style=\"margin:0;background:#fff\"><table cellspacing=0 cellpadding=0 \
                     style=\"width:{width}px\"><tr><td style=\"width:71.3%;height:40px;\
                     background:#3573b1\"></td><td style=\"height:40px;background:#3573b1\">\
                     </td></tr></table></body>"
                );
                let doc = RenderedDoc::new(&r, &html, 400.0, scale, false, false).unwrap();
                let id = doc.id;
                let cells: Vec<kurbo::Rect> = r
                    .call(move |docs| {
                        docs.open[&id]
                            .drawing
                            .fills
                            .iter()
                            .filter(|f| dark::hex(f.1) == "#3573b1")
                            .map(|f| f.0)
                            .collect()
                    })
                    .unwrap();
                assert_eq!(cells.len(), 2, "{scale} {width}");
                assert!((cells[0].x1 - cells[1].x0).abs() < 1e-3, "{cells:?}");
                let bgra = whole_tile(&doc);
                let seam = (cells[0].x1 * f64::from(scale)).floor();
                for x in [seam - 1.0, seam, seam + 1.0] {
                    let px = pixel(&bgra, doc.width_px(), x, 20.0 * f64::from(scale));
                    assert_eq!(px, [0xb1, 0x73, 0x35, 255], "{scale} {width} x={x}");
                }
            }
        }
    }

    #[test]
    fn tile_has_ink_on_transparent_paper() {
        let r = Renderer::new().unwrap();
        let doc = open(&r, "<h1 style=\"margin:40px\">Hello Mail</h1>", 300.0);
        let mut bgra = vec![0u8; doc.width_px() as usize * 200 * 4];
        doc.tile(0, 200, &mut bgra).unwrap();
        assert_eq!(&bgra[..4], [0, 0, 0, 0]);
        assert!(
            bgra.as_chunks::<4>()
                .0
                .iter()
                .any(|px| px[3] > 200 && px[0] < 128)
        );
    }

    #[test]
    fn tile_y_selects_rows_and_hit_ignores_tile_scroll() {
        let r = Renderer::new().unwrap();
        let html = r#"<body style="margin:0"><a href="https://top.example" style="display:block;height:20px"></a><div style="height:3000px"></div><p style="font-size:40px">End</p></body>"#;
        let doc = open(&r, html, 300.0);
        let width = doc.width_px() as usize;
        let mut bgra = vec![0u8; width * 200 * 4];
        doc.tile(1000, 200, &mut bgra).unwrap();
        assert!(bgra.iter().all(|b| *b == 0));
        doc.tile(doc.height_px() - 200, 200, &mut bgra).unwrap();
        assert!(bgra.as_chunks::<4>().0.iter().any(|px| px[3] > 128));
        assert_eq!(
            doc.hit(10.0, 10.0).and_then(|h| h.href).as_deref(),
            Some("https://top.example")
        );
    }

    #[test]
    fn panicking_job_fails_only_that_call() {
        let r = Renderer::new().unwrap();
        let err = r.call(|_| -> u32 { panic!("test panic") }).unwrap_err();
        assert_eq!(err.to_string(), "the render job failed");
        assert_eq!(r.open_docs(), 0);
    }

    #[test]
    fn tile_fails_when_doc_width_does_not_match() {
        let r = Renderer::new().unwrap();
        let doc = open(&r, "<p>x</p>", 100.0);
        let id = doc.id;
        r.call(move |docs| {
            let doc = docs.open.get_mut(&id).unwrap();
            doc.width_px = 50;
        })
        .unwrap();
        let mut bgra = vec![0u8; 100 * 10 * 4];
        assert!(doc.tile(0, 10, &mut bgra).is_err());
    }

    #[test]
    fn tile_is_scaled_and_checks_buffer_length() {
        let r = Renderer::new().unwrap();
        let doc = RenderedDoc::new(&r, "<p>x</p>", 100.5, 1.5, false, false).unwrap();
        assert_eq!(doc.width_px(), 151);
        let mut small = vec![0u8; 10];
        assert!(doc.tile(0, 10, &mut small).is_err());
        assert!(RenderedDoc::new(&r, "<p>x</p>", 0.0, 1.0, false, false).is_err());
    }

    #[test]
    fn resize_narrower_makes_taller() {
        let r = Renderer::new().unwrap();
        let mut doc = open(&r, &paragraphs(20), 800.0);
        let wide = doc.height_px();
        doc.resize(150.0, 1.0).unwrap();
        assert_eq!(doc.width_px(), 150);
        assert!(doc.height_px() > wide);
    }

    #[test]
    fn resize_rewraps_words_at_new_width() {
        let words = "The quick brown fox jumps over the lazy dog near the river bank. ".repeat(8);
        let html: String = (0..20).map(|_| format!("<p>{words}</p>")).collect();
        let r = Renderer::new().unwrap();
        let mut doc = open(&r, &html, 800.0);
        let wide = doc.height_px();
        doc.resize(300.0, 1.0).unwrap();
        assert_eq!(doc.content_width(), 300.0);
        assert_eq!(doc.width_px(), 300);
        assert!(doc.height_px() > wide);

        let rights: Vec<f64> = runs(&r, &doc).iter().map(|(_, rect)| rect.x1).collect();
        assert!(!rights.is_empty());
        assert!(rights.iter().all(|x| *x <= 300.5), "{rights:?}");
    }

    #[test]
    fn resize_does_not_wait_for_pending_remote_loads() {
        // A local server that takes each connection and never answers.
        let listener = std::net::TcpListener::bind("127.0.0.1:0").unwrap();
        let port = listener.local_addr().unwrap().port();
        thread::spawn(move || {
            let held: Vec<_> = listener.incoming().collect();
            drop(held);
        });
        let html = format!(r#"<p>Text</p><img src="http://127.0.0.1:{port}/x.png">"#);
        let r = Renderer::new().unwrap();
        let mut doc = RenderedDoc::new(&r, &html, 800.0, 1.0, true, false).unwrap();

        let start = Instant::now();
        doc.resize(300.0, 1.0).unwrap();
        let took = start.elapsed();
        assert!(took < Duration::from_millis(500), "resize took {took:?}");
        assert_eq!(doc.width_px(), 300);
    }

    #[test]
    fn one_net_runtime_for_many_docs() {
        // A local server that takes each connection and never answers.
        let listener = std::net::TcpListener::bind("127.0.0.1:0").unwrap();
        let port = listener.local_addr().unwrap().port();
        thread::spawn(move || {
            let held: Vec<_> = listener.incoming().collect();
            drop(held);
        });
        let r = Renderer::new().unwrap();
        let docs: Vec<_> = (0..20)
            .map(|i| {
                let html = format!(r#"<p>Text</p><img src="http://127.0.0.1:{port}/{i}.png">"#);
                RenderedDoc::new(&r, &html, 300.0, 1.0, true, false).unwrap()
            })
            .collect();
        thread::sleep(Duration::from_millis(300));
        let started = r
            .call(|docs| {
                docs.net
                    .as_ref()
                    .map(|n| n.started.load(std::sync::atomic::Ordering::SeqCst))
            })
            .unwrap()
            .unwrap();
        assert!(
            started <= NET_THREADS + DNS_THREADS,
            "{started} threads for {} docs",
            docs.len()
        );
    }

    /// A 900 px table at 400 DIP keeps its size and scrolls sideways, as a web page.
    #[test]
    fn wide_html_scrolls_at_full_size() {
        let html = concat!(
            r#"<body style="margin:0"><table style="width:900px;border-collapse:collapse">"#,
            r#"<tr><td id="cell" style="font-size:16px">Some text in a wide table</td></tr></table>"#,
            r#"<a href="https://far.example" style="display:block;margin-left:850px;width:40px;height:40px;background:#000"></a>"#,
            "</body>",
        );
        let narrow = Doc::open(html, None, 400.0, 1.0, None, None).unwrap();
        assert_eq!(narrow.css_size.0, 900.0);
        assert_eq!(narrow.content_width(), 900.0);
        let wide = Doc::open(html, None, 1200.0, 1.0, None, None).unwrap();
        assert_eq!(wide.content_width(), 1200.0);

        let r = Renderer::new().unwrap();
        let doc = open(&r, html, 400.0);
        assert_eq!(doc.content_width(), 900.0);
        assert_eq!(doc.width_px(), 900);
        let height = doc.height_px().min(200);
        let mut bgra = vec![0u8; 900 * height as usize * 4];
        doc.tile(0, height, &mut bgra).unwrap();
        let far_ink = bgra
            .as_chunks::<4>()
            .0
            .chunks(900)
            .any(|row| row[852..888].iter().any(|px| px[3] > 128));
        assert!(far_ink, "the content past the viewport has no ink");
        let y = doc.height_px() as f32 - 10.0;
        assert_eq!(
            doc.hit(870.0, y).and_then(|h| h.href).as_deref(),
            Some("https://far.example")
        );

        // A document that fits reports the width of the viewport, so the reader does not scroll sideways.
        let fits = RenderedDoc::new(&r, "<p>x</p>", 350.4, 1.5, false, false).unwrap();
        assert_eq!(fits.content_width(), 350.4);
        assert_eq!(fits.width_px(), 526);
    }

    /// A PNG of `width` x `height` px.
    fn png(width: u32, height: u32) -> Vec<u8> {
        let mut out = std::io::Cursor::new(Vec::new());
        image::RgbaImage::from_pixel(width, height, image::Rgba([0, 0, 255, 255]))
            .write_to(&mut out, image::ImageFormat::Png)
            .unwrap();
        out.into_inner()
    }

    /// A `data:` URL of a PNG of `width` x `height` px.
    /// A data URL of a 4 x 4 GIF with `frames` frames: red, then green.
    fn gif_url(frames: usize) -> String {
        use base64::Engine as _;
        let mut gif = Vec::new();
        {
            let mut encoder = image::codecs::gif::GifEncoder::new(&mut gif);
            encoder
                .set_repeat(image::codecs::gif::Repeat::Infinite)
                .unwrap();
            for i in 0..frames {
                let color = if i == 0 {
                    [255, 0, 0, 255]
                } else {
                    [0, 255, 0, 255]
                };
                let frame = image::RgbaImage::from_pixel(4, 4, image::Rgba(color));
                encoder
                    .encode_frame(image::Frame::from_parts(
                        frame,
                        0,
                        0,
                        image::Delay::from_numer_denom_ms(100, 1),
                    ))
                    .unwrap();
            }
        }
        let gif = base64::engine::general_purpose::STANDARD.encode(gif);
        format!("data:image/gif;base64,{gif}")
    }

    /// A GIF with two frames is listed for the app to play, with its box and its bytes, and the tiles leave it
    /// out once the app plays it. A GIF with one frame stays a still image in the tiles.
    #[test]
    fn animated_gif_is_listed_and_left_out_of_tiles() {
        let r = Renderer::new().unwrap();
        let html = format!(
            r#"<body style="margin:0"><img src="{}" style="display:block;width:40px;height:20px"><img src="{}" style="display:block;width:40px;height:20px"></body>"#,
            gif_url(2),
            gif_url(1)
        );
        let doc = open(&r, &html, 300.0);
        let width = doc.width_px() as usize;
        let pixel = |bgra: &[u8], x: usize, y: usize| {
            bgra[(y * width + x) * 4..(y * width + x) * 4 + 4].to_vec()
        };

        // Before the app plays it, the tiles show the first frame.
        let still = whole_tile(&doc);
        assert_eq!(pixel(&still, 10, 10), [0, 0, 255, 255], "red first frame");

        let images = doc.animated_images();
        assert_eq!(images.len(), 1, "only the GIF with two frames plays");
        assert_eq!(images[0].rect, [0.0, 0.0, 40.0, 20.0]);
        assert_eq!(images[0].visible, [0.0, 0.0, 40.0, 20.0]);
        let bytes = doc.animation_bytes(&images[0].key).expect("the bytes");
        assert!(bytes.starts_with(b"GIF8"));
        assert_eq!(doc.animation_bytes("nothing"), None);

        // The tiles leave the played GIF out, and keep the still one.
        let played = whole_tile(&doc);
        assert_eq!(
            pixel(&played, 10, 10),
            [0, 0, 0, 0],
            "the played GIF is not in the tile"
        );
        assert_eq!(
            pixel(&played, 10, 30),
            [0, 0, 255, 255],
            "the one-frame GIF stays"
        );
    }

    fn png_url(width: u32, height: u32) -> String {
        use base64::Engine as _;
        let png = base64::engine::general_purpose::STANDARD.encode(png(width, height));
        format!("data:image/png;base64,{png}")
    }

    /// The width and height in CSS px of each image that the drawing paints.
    fn image_sizes(drawing: &lite::Drawing) -> Vec<(f64, f64)> {
        drawing
            .ops
            .iter()
            .filter_map(|op| match op {
                lite::Op::Image { origin, .. } => Some((origin.width(), origin.height())),
                _ => None,
            })
            .collect()
    }

    /// The left edge and the width in CSS px of the text run `text`, laid out at `width` DIPs.
    fn run_at(html: &str, width: f32, text: &str) -> (f64, f64) {
        let doc = Doc::open(html, None, width, 1.0, None, None).unwrap();
        let run = doc
            .drawing
            .runs
            .iter()
            .find(|run| run.text == text)
            .unwrap_or_else(|| panic!("no run {text}"));
        (run.rect.x0, run.rect.width())
    }

    /// The box in CSS px of the text run `text`, laid out at `width` DIPs.
    fn run_rect(html: &str, width: f32, text: &str) -> kurbo::Rect {
        let doc = Doc::open(html, None, width, 1.0, None, None).unwrap();
        doc.drawing
            .runs
            .iter()
            .find(|run| run.text == text)
            .unwrap_or_else(|| panic!("no run {text}"))
            .rect
    }

    /// A cell of block content (a table in the cell) is aligned in the middle of its row, as its inline neighbor is.
    #[test]
    fn block_content_cell_aligns_middle() {
        let html = r#"<body style="margin:0"><table cellspacing="0" cellpadding="0"><tr>
            <td height="100">Inline</td>
            <td><table cellspacing="0" cellpadding="0"><tr><td>Block</td></tr></table></td>
            </tr></table></body>"#;
        let inline = run_rect(html, 800.0, "Inline");
        let block = run_rect(html, 800.0, "Block");
        assert!(inline.y0 > 30.0, "{inline:?}");
        assert!((block.y0 - inline.y0).abs() < 1.0, "{block:?} {inline:?}");
    }

    /// Cells of fixed width that ask for more than their fixed-width table shrink to fit it, as in browsers.
    #[test]
    fn fixed_width_cells_shrink_into_their_table() {
        let html = r#"<body style="margin:0"><table width="400" cellspacing="0" cellpadding="0"><tr>
            <td width="180" style="padding-left:50px">Left</td>
            <td width="450" align="right" style="padding-right:50px">Right</td>
            </tr></table></body>"#;
        let right = run_rect(html, 800.0, "Right");
        assert!(right.x1 <= 351.0, "{right:?}");
        assert_eq!(run_rect(html, 800.0, "Left").x0, 50.0);
    }

    /// Presentational attributes survive a media change: a resize across a breakpoint keeps `bgcolor` and `width`.
    #[test]
    fn attributes_survive_a_media_change() {
        let html = r##"<html><head><style>
            @media screen and (max-width: 600px) { .note { font-size: 20px; } }
            </style></head><body style="margin:0"><table width="300" cellspacing="0" cellpadding="0"><tr>
            <td bgcolor="#123456" width="300" align="right"><span class="note">Note</span></td></tr></table>
            </body></html>"##;
        let mut doc = Doc::open(html, None, 800.0, 1.0, None, None).unwrap();
        doc.resize(500.0, 1.0);
        let colors: Vec<String> = doc
            .drawing
            .fills
            .iter()
            .map(|&(_, c)| dark::hex(c))
            .collect();
        assert!(colors.contains(&"#123456".to_owned()), "{colors:?}");
        let note = doc
            .drawing
            .runs
            .iter()
            .find(|r| r.text == "Note")
            .unwrap()
            .rect;
        assert!((note.x1 - 300.0).abs() < 1.0, "{note:?}");
    }

    /// A digest layout as Chrome lays it out: a `max-width:600px` table centered by its `align="center"` cell, a
    /// `display:table` pill as wide as its text, and two inline-block buttons side by side on one line.
    #[test]
    fn digest_layout_matches_a_browser() {
        let html = r##"<body style="margin:0"><table width="100%" cellpadding="0" cellspacing="0"><tr>
            <td align="center" style="padding:32px 20px">
            <table width="100%" cellpadding="0" cellspacing="0" style="max-width:600px"><tr><td>
            <div style="display:table;padding:3px 6px;background:#f8f8f9;font-size:12px">Pill</div>
            <a href="https://example.com/a" style="display:inline-block;padding:10px 20px;background:#f3f4f6">First</a>
            <a href="https://example.com/b" style="display:inline-block;padding:10px 20px;background:#2ca7ff">Second</a>
            </td></tr></table></td></tr></table></body>"##;
        let pill = run_rect(html, 1000.0, "Pill");
        let first = run_rect(html, 1000.0, "First");
        let second = run_rect(html, 1000.0, "Second");
        // The 600 px table centers in 1000 - 40 px: its left edge is at 20 + 180.
        assert!((pill.x0 - 206.0).abs() < 1.0, "{pill:?}");
        assert!((first.x0 - 220.0).abs() < 1.0, "{first:?}");
        // Side by side, on one line.
        assert!(
            (second.y0 - first.y0).abs() < 1.0 && second.x0 > first.x1,
            "{first:?} {second:?}"
        );
        // The pill is as wide as its text, not the whole column.
        let doc = Doc::open(html, None, 1000.0, 1.0, None, None).unwrap();
        let pill_fill = doc
            .drawing
            .fills
            .iter()
            .find(|(_, c)| dark::hex(*c) == "#f8f8f9")
            .map(|(r, _)| *r)
            .unwrap();
        assert!(pill_fill.width() < 100.0, "{pill_fill:?}");
    }

    /// A legacy align (`<td align="center">`, `<center>`) centers a narrower table but not the text in it, as in
    /// Chrome; a CSS `text-align: center` still reaches the text of the table.
    #[test]
    fn legacy_align_centers_the_table_not_its_text() {
        let table =
            r#"<table width="300" cellpadding="0" cellspacing="0"><tr><td>Hi</td></tr></table>"#;
        let legacy = format!(
            r#"<body style="margin:0"><table width="600" cellpadding="0" cellspacing="0"><tr><td align="center">{table}</td></tr></table></body>"#
        );
        let hi = run_rect(&legacy, 1000.0, "Hi");
        // The table starts at (600 - 300) / 2; its text starts at its left edge.
        assert!((hi.x0 - 150.0).abs() < 1.0, "{hi:?}");

        let center = format!(
            r#"<body style="margin:0"><div style="width:600px"><center>{table}</center></div></body>"#
        );
        let hi = run_rect(&center, 1000.0, "Hi");
        assert!((hi.x0 - 150.0).abs() < 1.0, "{hi:?}");

        let css = format!(
            r#"<body style="margin:0"><table width="600" cellpadding="0" cellspacing="0"><tr><td style="text-align:center">{table}</td></tr></table></body>"#
        );
        let hi = run_rect(&css, 1000.0, "Hi");
        // CSS centers the text in the table, which stays at the left.
        assert!(hi.x0 > 140.0 && hi.x1 < 160.0, "{hi:?}");
    }

    /// The opaque fill colors of `html` laid out at `width` DIPs, as `#rrggbb`, without the root.
    fn fill_colors(html: &str, width: f32) -> Vec<String> {
        let doc = Doc::open(html, None, width, 1.0, None, None).unwrap();
        doc.drawing
            .fills
            .iter()
            .map(|&(_, color)| dark::hex(color))
            .collect()
    }

    /// A media query flips at 600 px: wide views take the desktop rule, narrow ones the mobile rule, and a resize
    /// evaluates the query again.
    #[test]
    fn media_query_flips_at_600() {
        let html = r#"<html><head><style>
            .col { width: 300px; }
            @media only screen and (max-width: 600px) { .col { display: block !important; width: 100% !important; } }
            </style></head><body style="margin:0"><table cellspacing="0" cellpadding="0"><tr>
            <td class="col">Left</td><td class="col">Right</td></tr></table></body></html>"#;
        assert_eq!(run_at(html, 800.0, "Right").0, 300.0);
        let mut doc = Doc::open(html, None, 500.0, 1.0, None, None).unwrap();
        let right = |doc: &Doc| {
            doc.drawing
                .runs
                .iter()
                .find(|r| r.text == "Right")
                .unwrap()
                .rect
                .x0
        };
        assert_eq!(right(&doc), 0.0);
        doc.resize(800.0, 1.0);
        assert_eq!(right(&doc), 300.0);
    }

    /// A resize across a breakpoint lays the mail out as a new open at that width does. The new render tree of the
    /// media change got no anonymous table boxes, and a mail whose rows and cells turn into blocks on narrow screens
    /// collapsed into a strip a few pixels high after a resize (USPS digest).
    #[test]
    fn resize_across_breakpoint_matches_open() {
        let variants = [
            // Cells that stack on narrow screens.
            r#"<td class="stack">A</td><td class="stack">B</td>"#,
            // Rows and row groups that turn into blocks.
            r#"<td>A</td><td>B</td></tr></tbody><tbody class="stack"><tr class="stack"><td>C</td>"#,
        ];
        for cells in variants {
            let html = format!(
                r#"<html><head><style>
                .mobile {{ display: none; }}
                @media screen and (max-width: 600px) {{
                    .stack {{ display: block !important; width: 100% !important; }}
                    .desktop {{ display: none !important; }}
                    .mobile {{ display: block !important; }}
                }}
                </style></head><body style="margin:0">
                <table width="100%" cellspacing="0" cellpadding="0"><tbody><tr>{cells}</tr></tbody></table>
                <table class="desktop" width="100%"><tr><td style="height:300px">Desktop</td></tr></table>
                <div class="mobile"><table width="100%"><tr><td style="height:200px">Mobile</td></tr></table></div>
                <p style="height:400px">End</p></body></html>"#
            );
            let height = |width: f32| {
                let doc = Doc::open(&html, None, width, 1.0, None, None).unwrap();
                doc.height_px()
            };
            let (narrow, wide) = (height(500.0), height(800.0));
            let mut doc = Doc::open(&html, None, 500.0, 1.0, None, None).unwrap();
            doc.resize(800.0, 1.0);
            assert_eq!(doc.height_px(), wide, "{cells}: 500 to 800");
            doc.resize(500.0, 1.0);
            assert_eq!(doc.height_px(), narrow, "{cells}: back to 500");
        }
    }

    /// A cell's `margin-bottom` does not count (CSS 2.1 8.3: margins do not apply to table cells), so every cell of a
    /// row is as tall as the row. Mail puts margins on a `<td>`: the cell came out shorter than its row by the margin,
    /// and its neighbor, with a padded pill in it, stood out below it (USPS digest, "Expected Today").
    #[test]
    fn cell_margin_does_not_shorten_the_cell() {
        let html = r#"<body style="margin:0"><table width="400" cellspacing="0" cellpadding="0"><tr>
            <td style="background:#3573b1;padding:20px;margin-bottom:30px;vertical-align:middle">
            <h2 style="display:inline;font-size:22px">Left</h2></td>
            <td style="background:#3573b1;padding:20px;height:40px" align="right">
            <p style="float:right;margin:0;padding:10px 8px 8px 8px;border-radius:12px;background:#fffffe">Pill</p>
            </td></tr></table></body>"#;
        let doc = Doc::open(html, None, 400.0, 1.0, None, None).unwrap();
        // Both cells fill the row: the fixed-height cell sets it, 40 + 2 x 20 padding, and the margin adds nothing.
        let fills: Vec<_> = doc
            .drawing
            .fills
            .iter()
            .filter(|f| dark::hex(f.1) == "#3573b1")
            .map(|f| (f.0.y0, f.0.y1))
            .collect();
        assert_eq!(fills.len(), 2, "{fills:?}");
        assert_eq!(fills[0], (0.0, 80.0), "{fills:?}");
        assert_eq!(fills[1], fills[0], "{fills:?}");
        assert_eq!(doc.height_px(), 80);
    }

    /// Floats in a child block of a table cell count in its content when the cell aligns it (`valign="middle"` by
    /// default), so they stay where they were laid out, inside the cell. The cell moved everything down by half the
    /// height of those floats, and the later floats stuck out below its border (USPS digest, "FROM" box).
    #[test]
    fn cell_keeps_floats_of_child_blocks_inside() {
        let html = r#"<body style="margin:0"><table width="400" cellspacing="0" cellpadding="0"><tr><td>
            <div style="float:left;width:100%;height:100px;background:#ff0001"></div>
            <div><div style="float:left;width:100%;height:300px;background:#0000fe"></div></div>
            </td></tr></table><p style="margin:0">After</p></body>"#;
        let doc = Doc::open(html, None, 400.0, 1.0, None, None).unwrap();
        let fill = |hex: &str| {
            let f = doc
                .drawing
                .fills
                .iter()
                .find(|f| dark::hex(f.1) == hex)
                .unwrap();
            (f.0.y0, f.0.y1)
        };
        assert_eq!(fill("#ff0001"), (0.0, 100.0));
        assert_eq!(fill("#0000fe"), (100.0, 400.0));
        // The text after the table starts below the floats (its run box has the half-leading above it).
        let after = run_rect(html, 400.0, "After").y0;
        assert!((400.0..410.0).contains(&after), "{after}");
    }

    /// A percentage height in blocks of auto height is auto (CSS 2.1 10.5), as in browsers in standards mode. Mail
    /// gives `<td style="display:block;height:100%">` to its sections: each was as tall as the viewport, a gap of
    /// blank screens between them (USPS digest).
    #[test]
    fn percent_height_in_auto_height_blocks_is_auto() {
        let section = r#"<table style="display:block" width="100%"><tbody style="display:block">
            <tr style="display:block"><td style="display:block;height:100%">Section</td></tr></tbody></table>"#;
        let html = format!(
            r#"<html><body style="margin:0"><div>{section}</div><p style="margin:0">After</p></body></html>"#
        );
        let doc = Doc::open(&html, None, 400.0, 1.0, None, None).unwrap();
        assert!(doc.height_px() < 100, "{}", doc.height_px());
        // A chain of definite heights still resolves: html and body at 100% fill the viewport, and so does the div.
        let full = r#"<html style="height:100%"><body style="margin:0;height:100%">
            <div style="height:50%;background:#ff0001"></div></body></html>"#;
        let doc = Doc::open(full, None, 400.0, 1.0, None, None).unwrap();
        let fill = doc
            .drawing
            .fills
            .iter()
            .find(|f| dark::hex(f.1) == "#ff0001")
            .unwrap();
        assert!(fill.0.height() > 100.0, "{:?}", fill.0);
    }

    /// An auto-width table whose cell has a percentage width is as wide as the percentage needs to fit the content,
    /// up to the line: a lone `width:50%` cell of a long line fills the line, and of a short one is twice its content,
    /// as in browsers. litehtml made the table half the line (USPS digest, "Hi" card).
    #[test]
    fn percent_cell_widens_auto_table() {
        let long = "Some words that make up a line longer than half of the view, and more";
        let html = format!(
            r#"<body style="margin:0"><table cellspacing="0" cellpadding="0"><tr>
            <td style="width:50%;background:#ff0001">{long}</td></tr></table>
            <table cellspacing="0" cellpadding="0"><tr><td style="width:50%;background:#0000fe">Short</td></tr>
            </table></body>"#
        );
        let doc = Doc::open(&html, None, 600.0, 1.0, None, None).unwrap();
        let fill = |hex: &str| {
            doc.drawing
                .fills
                .iter()
                .find(|f| dark::hex(f.1) == hex)
                .unwrap()
                .0
        };
        assert_eq!(fill("#ff0001").width(), 600.0);
        let short = run_at(&html, 600.0, "Short").1;
        assert!(
            (fill("#0000fe").width() - 2.0 * short).abs() <= 2.0,
            "{} vs {short}",
            fill("#0000fe").width()
        );
    }

    /// `clamp()` in a font size and `calc()` in a width work, as in browsers: with the 14 px root of [`MAIL_CSS`],
    /// `clamp(1rem, 2vw + 0.5rem, 1.5rem)` at a 700 px view is 2 x 7 + 7 = 21 px, and `calc(100% - 40px)` of a 400 px
    /// line is 360 px (USPS digest, "Hi" card).
    #[test]
    fn css_math_functions_work() {
        let html = r#"<body style="margin:0"><p style="margin:0;font-size:clamp(1rem, 2vw + 0.5rem, 1.5rem)">Big</p>
            <div style="width:400px"><div style="width:calc(100% - 40px);height:10px;background:#ff0001"></div></div>
            </body>"#;
        let doc = Doc::open(html, None, 700.0, 1.0, None, None).unwrap();
        let run = doc.drawing.runs.iter().find(|r| r.text == "Big").unwrap();
        assert_eq!(doc.drawing.faces[run.font].size, 21.0);
        let fill = doc
            .drawing
            .fills
            .iter()
            .find(|f| dark::hex(f.1) == "#ff0001")
            .unwrap()
            .0;
        assert_eq!(fill.width(), 360.0);
        // The clamp holds at its ends: 1rem at a narrow view, 1.5rem at a wide one.
        for (width, size) in [(200.0, 14.0), (2000.0, 21.0)] {
            let doc = Doc::open(html, None, width, 1.0, None, None).unwrap();
            let run = doc.drawing.runs.iter().find(|r| r.text == "Big").unwrap();
            assert_eq!(doc.drawing.faces[run.font].size, size, "{width}");
        }
    }

    /// Shrink-to-fit boxes (a float, an inline block, an auto-width table) are as wide as their text. In a Release
    /// build the new engine once read the max-content width of inline content through a bad pointer: wrong widths,
    /// or a crash when the pointer was near null (USPS digest). Run with `--release` too.
    #[test]
    fn shrink_to_fit_boxes_are_as_wide_as_their_text() {
        for (open, close) in [
            (r#"<div style="float:left;background:#ff0001">"#, "</div>"),
            (
                r#"<div style="display:inline-block;background:#ff0001">"#,
                "</div>",
            ),
            (
                r#"<table cellspacing="0" cellpadding="0"><tr><td style="background:#ff0001">"#,
                "</td></tr></table>",
            ),
        ] {
            let html = format!(r#"<body style="margin:0">{open}Hello there{close}</body>"#);
            let doc = Doc::open(&html, None, 600.0, 1.0, None, None).unwrap();
            let fill = doc
                .drawing
                .fills
                .iter()
                .find(|f| dark::hex(f.1) == "#ff0001")
                .unwrap()
                .0;
            let there = run_rect(&html, 600.0, "there");
            assert!(
                fill.x0 == 0.0 && (fill.x1 - there.x1).abs() <= 1.0,
                "{open}: {fill:?} vs {there:?}"
            );
        }
    }

    /// A float in a cell of inline content moves with the lines when the cell aligns them (`valign="middle"`), as in
    /// browsers: the content box holds the right-aligned table and the text, and both move down together.
    #[test]
    fn cell_aligns_floats_with_its_text() {
        let html = r##"<body style="margin:0"><table width="400" cellspacing="0" cellpadding="0"><tr>
            <td height="200" valign="middle"><table align="right" width="100" height="100" cellspacing="0"
            cellpadding="0"><tr><td style="background:#ff0001">&nbsp;</td></tr></table>Text here</td></tr></table>
            </body>"##;
        let doc = Doc::open(html, None, 400.0, 1.0, None, None).unwrap();
        let float = doc
            .drawing
            .fills
            .iter()
            .find(|f| dark::hex(f.1) == "#ff0001")
            .unwrap()
            .0;
        assert_eq!((float.y0, float.y1), (50.0, 150.0));
        let text = run_rect(html, 400.0, "Text").y0;
        assert!((50.0..56.0).contains(&text), "{text}");
    }

    /// A `max-width: 600px` table of `width="100%"` centers in a wide view, by `align="center"` and by `margin: 0
    /// auto`.
    #[test]
    fn max_width_table_centers() {
        for table in [
            r#"<table align="center" width="100%" style="max-width:600px" cellspacing="0" cellpadding="0">"#,
            r#"<table width="100%" style="max-width:600px;margin:0 auto" cellspacing="0" cellpadding="0">"#,
        ] {
            let html =
                format!(r#"<body style="margin:0">{table}<tr><td>Inside</td></tr></table></body>"#);
            assert_eq!(run_at(&html, 1000.0, "Inside").0, 200.0, "{table}");
        }
    }

    /// `min-width` holds on a table.
    #[test]
    fn min_width_table_holds() {
        let html = r#"<body style="margin:0"><table style="min-width:500px" cellspacing="0" cellpadding="0"><tr>
            <td>One</td><td align="right">Two</td></tr></table></body>"#;
        let (x, width) = run_at(html, 1000.0, "Two");
        assert!((x + width - 500.0).abs() < 1.0, "{x} {width}");
    }

    /// `<td align="center">` centers a narrower table inside it, as every mail client does.
    #[test]
    fn td_align_center_centers_a_child_table() {
        let html = r#"<body style="margin:0"><table width="1000" cellspacing="0" cellpadding="0"><tr>
            <td align="center"><table width="600" cellspacing="0" cellpadding="0"><tr><td>Inside</td></tr></table>
            </td></tr></table></body>"#;
        assert_eq!(run_at(html, 1000.0, "Inside").0, 200.0);
        let html = html.replace(r#"align="center""#, r#"align="right""#);
        assert_eq!(run_at(&html, 1000.0, "Inside").0, 400.0);
    }

    /// The header row of a newsletter: the logo cell on the left, the label on the right of the same row.
    #[test]
    fn td_align_right_puts_the_label_on_the_right() {
        let html = r#"<body style="margin:0"><table width="600" cellspacing="0" cellpadding="0"><tr>
            <td align="left">Logo</td><td align="right">Label</td></tr></table></body>"#;
        let (logo, _) = run_at(html, 800.0, "Logo");
        let (label, width) = run_at(html, 800.0, "Label");
        assert_eq!(logo, 0.0);
        assert!((label + width - 600.0).abs() < 1.0, "{label} {width}");
    }

    /// `dir="rtl"` on a table puts its first column on the right (CSS 2.1 17.5: the direction of the table orders
    /// its columns), as mail does to swap columns on wide screens; `dir="ltr"` on the cells keeps their text left.
    #[test]
    fn rtl_row_reverses_the_cells() {
        let html = r#"<body style="margin:0"><table dir="rtl" width="600" cellspacing="0" cellpadding="0"><tr>
            <td dir="ltr" width="300">First</td><td dir="ltr" width="300">Second</td></tr></table></body>"#;
        assert_eq!(run_at(html, 800.0, "First").0, 300.0);
        assert_eq!(run_at(html, 800.0, "Second").0, 0.0);
    }

    /// `cellpadding` pads the cells of its table, and the style of a cell still wins.
    #[test]
    fn cellpadding_pads_cells() {
        let html = r#"<body style="margin:0"><table cellspacing="0" cellpadding="20"><tr><td>Padded</td>
            <td style="padding:0">Flush</td></tr></table></body>"#;
        assert_eq!(run_at(html, 800.0, "Padded").0, 20.0);
        let (padded, width) = run_at(html, 800.0, "Padded");
        assert_eq!(run_at(html, 800.0, "Flush").0, padded + width + 20.0);
    }

    /// `letter-spacing` widens the text: one advance per character, inherited by the link of a button.
    #[test]
    fn letter_spacing_widens_text() {
        let plain = r#"<body style="margin:0"><a href="https://example.com">RENEW</a></body>"#;
        let spaced = r#"<body style="margin:0"><div style="letter-spacing:2px"><a href="https://example.com">RENEW</a></div></body>"#;
        let em = r#"<body style="margin:0;font-size:20px"><span style="letter-spacing:0.1em">RENEW</span></body>"#;
        let (_, width) = run_at(plain, 800.0, "RENEW");
        assert!((run_at(spaced, 800.0, "RENEW").1 - width - 10.0).abs() < 0.5);
        let (_, at_20) = run_at(
            &plain.replace("margin:0", "margin:0;font-size:20px"),
            800.0,
            "RENEW",
        );
        assert!((run_at(em, 800.0, "RENEW").1 - at_20 - 10.0).abs() < 0.5);
    }

    /// A dark button keeps its `bgcolor`, its white label and its font size: the link rule of `MAIL_CSS` only sets
    /// the display.
    #[test]
    fn button_keeps_author_colors_and_size() {
        let html = r##"<body style="margin:0"><table cellspacing="0" cellpadding="0"><tr><td bgcolor="#222222">
            <a href="https://example.com" style="color:#ffffff;font-size:14px;padding:12px 24px;display:block">RENEW</a>
            </td></tr></table></body>"##;
        assert!(fill_colors(html, 800.0).contains(&"#222222".to_owned()));
        let doc = Doc::open(html, None, 800.0, 1.0, None, None).unwrap();
        let run = doc.drawing.runs.iter().find(|r| r.text == "RENEW").unwrap();
        assert_eq!(dark::hex(run.color), "#ffffff");
        // Spark's dark rule keeps both: the white label reads on the reference, and the pair reads.
        let label = dark::text(run.color);
        assert_eq!(dark::hex(label), "#ffffff");
        assert_eq!(
            dark::hex(dark::background(
                peniko::Color::from_rgb8(0x22, 0x22, 0x22),
                label
            )),
            "#222222"
        );
        let plain = r#"<body style="margin:0"><span style="font-size:14px">RENEW</span></body>"#;
        assert!((run.rect.width() - run_at(plain, 800.0, "RENEW").1).abs() < 0.5);
    }

    /// The image sizes of `html` laid out at `width` DIPs.
    fn sizes_at(html: &str, width: f32) -> Vec<(f64, f64)> {
        let doc = Doc::open(html, None, width, 1.0, None, None).unwrap();
        image_sizes(&doc.drawing)
    }

    #[test]
    fn img_width_attribute_keeps_the_ratio() {
        let html = format!(
            r#"<body style="margin:0"><img src="{}" width="600"></body>"#,
            png_url(1200, 600)
        );
        assert_eq!(sizes_at(&html, 800.0), vec![(600.0, 300.0)]);
    }

    #[test]
    fn img_height_only_keeps_the_ratio() {
        let html = format!(
            r#"<body style="margin:0"><img src="{}" height="50"></body>"#,
            png_url(200, 100)
        );
        assert_eq!(sizes_at(&html, 800.0), vec![(100.0, 50.0)]);
    }

    #[test]
    fn img_full_width_up_to_max_width() {
        let html = format!(
            r#"<body style="margin:0"><img src="{}" width="600" style="display:block;width:100%;max-width:600px;height:auto"></body>"#,
            png_url(1200, 600)
        );
        // Narrower than 600: the view width.
        assert_eq!(sizes_at(&html, 400.0), vec![(400.0, 200.0)]);
        // Wider: stops at 600.
        assert_eq!(sizes_at(&html, 800.0), vec![(600.0, 300.0)]);
    }

    #[test]
    fn img_natural_size_and_max_width_keep_the_ratio() {
        // No set size: the natural size, and `max-width` cuts both sides (CSS 2.1, 10.4).
        let natural = format!(
            r#"<body style="margin:0"><img src="{}"></body>"#,
            png_url(300, 150)
        );
        assert_eq!(sizes_at(&natural, 800.0), vec![(300.0, 150.0)]);
        let capped = format!(
            r#"<body style="margin:0"><img src="{}" style="max-width:100px"></body>"#,
            png_url(300, 150)
        );
        assert_eq!(sizes_at(&capped, 800.0), vec![(100.0, 50.0)]);
        // `min-width` grows it, with its ratio.
        let grown = format!(
            r#"<body style="margin:0"><img src="{}" style="min-width:600px"></body>"#,
            png_url(300, 150)
        );
        assert_eq!(sizes_at(&grown, 800.0), vec![(600.0, 300.0)]);
    }

    #[test]
    fn late_image_lays_out_again_at_its_natural_size() {
        // A local server that answers with a 300 x 150 PNG after a short wait.
        let listener = std::net::TcpListener::bind("127.0.0.1:0").unwrap();
        let port = listener.local_addr().unwrap().port();
        let body = png(300, 150);
        thread::spawn(move || {
            use std::io::{Read, Write};
            let (mut stream, _) = listener.accept().unwrap();
            let mut request = Vec::new();
            let mut byte = [0u8; 1];
            while !request.ends_with(b"\r\n\r\n") && stream.read(&mut byte).unwrap_or(0) == 1 {
                request.push(byte[0]);
            }
            thread::sleep(Duration::from_millis(200));
            let head = format!(
                "HTTP/1.1 200 OK\r\nContent-Type: image/png\r\nContent-Length: {}\r\nConnection: close\r\n\r\n",
                body.len()
            );
            let _ = stream.write_all(head.as_bytes());
            let _ = stream.write_all(&body);
        });
        let html = format!(
            r#"<body style="margin:0"><p>Text</p><img src="http://127.0.0.1:{port}/a.png"></body>"#
        );
        let r = Renderer::with_options(None, true).unwrap();
        let doc = RenderedDoc::new(&r, &html, 800.0, 1.0, true, false).unwrap();
        let id = doc.render_id();
        let sizes = || {
            r.call(move |docs| docs.open.get(&id).map(|doc| image_sizes(&doc.drawing)))
                .unwrap()
                .unwrap_or_default()
        };
        // Not in yet: nothing to draw.
        assert!(sizes().is_empty());
        let start = Instant::now();
        while sizes().is_empty() && start.elapsed() < Duration::from_secs(5) {
            thread::sleep(Duration::from_millis(20));
        }
        assert_eq!(sizes(), vec![(300.0, 150.0)]);
    }

    #[test]
    fn long_url_does_not_shrink_the_mail() {
        let url = format!("&lt;https://example.com/{}&gt;", "a".repeat(400));
        let html = format!(r#"<body style="margin:0"><p>Hello there</p><p>{url}</p></body>"#);
        let r = Renderer::new().unwrap();
        let doc = open(&r, &html, 400.0);
        // Full size: the URL scrolls sideways, and the 16 px text keeps its height.
        assert!(doc.content_width() > 400.0, "{}", doc.content_width());
        let lines = doc.height_px();
        assert!(lines > 40, "height {lines}");
        let short = open(
            &r,
            r#"<body style="margin:0"><p>Hello there</p><p>x</p></body>"#,
            400.0,
        );
        assert_eq!(lines, short.height_px());
    }

    /// A 640 px table at 400 DIP keeps its size and scrolls sideways, as a web page; its right edge is reachable.
    #[test]
    fn wide_table_keeps_its_size_and_scrolls() {
        let html = r#"<body style="margin:0"><table cellpadding="0" cellspacing="0" style="width:640px;background:#0000ff"><tr><td style="height:100px">Receipt</td></tr></table></body>"#;
        let r = Renderer::new().unwrap();
        let mut doc = open(&r, html, 400.0);
        assert_eq!(doc.content_width(), 640.0);
        assert_eq!(doc.width_px(), 640);
        assert!(
            doc.height_px().abs_diff(100) <= 1,
            "height {}",
            doc.height_px()
        );
        let mut bgra = vec![0u8; 640 * 10 * 4];
        doc.tile(0, 10, &mut bgra).unwrap();
        assert_eq!(
            &bgra[(5 * 640 + 638) * 4..(5 * 640 + 639) * 4],
            [255, 0, 0, 255],
            "the right edge is blue"
        );

        // At scale 2 the tiles hold the whole width in device pixels.
        doc.resize(400.0, 2.0).unwrap();
        assert_eq!((doc.content_width(), doc.width_px()), (640.0, 1280));

        // Wide enough, the reader does not scroll sideways.
        doc.resize(700.0, 1.0).unwrap();
        assert_eq!(doc.content_width(), 700.0);
    }

    /// Content much wider than the reader keeps its size and scrolls sideways.
    #[test]
    fn very_wide_div_scrolls_at_full_size() {
        let html = r#"<body style="margin:0"><div style="width:2000px;height:10px;background:#000"></div></body>"#;
        let r = Renderer::new().unwrap();
        let doc = open(&r, html, 400.0);
        assert_eq!(doc.content_width(), 2000.0);
        assert_eq!(doc.width_px(), 2000);
        assert_eq!(doc.height_px(), 10);
    }

    #[test]
    fn very_wide_content_is_cut_at_the_cap() {
        let r = Renderer::new().unwrap();
        let html = r#"<body style="margin:0"><div style="width:100000px;height:10px;background:#000"></div></body>"#;
        let doc = open(&r, html, 400.0);
        assert_eq!(doc.content_width(), MAX_CONTENT_DIP);
        assert_eq!(doc.width_px(), MAX_CONTENT_DIP as u32);
        let mut bgra = vec![0u8; doc.width_px() as usize * 10 * 4];
        doc.tile(0, 10, &mut bgra).unwrap();

        // At a high scale, the tile row stays within the largest bitmap of the app.
        let dense = RenderedDoc::new(&r, html, 400.0, 8.0, false, false).unwrap();
        assert_eq!(dense.content_width(), 2048.0);
        assert_eq!(dense.width_px(), MAX_TILE_WIDTH_PX);
        assert!(RenderedDoc::new(&r, "<p>x</p>", 20_000.0, 1.0, false, false).is_err());
    }

    #[test]
    fn hit_returns_link_href() {
        let r = Renderer::new().unwrap();
        let html = r#"<body style="margin:0"><a href="https://example.com/x" style="display:block;height:100px"><span>link</span></a></body>"#;
        let doc = RenderedDoc::new(&r, html, 300.0, 2.0, false, false).unwrap();
        assert_eq!(
            doc.hit(20.0, 150.0).and_then(|h| h.href).as_deref(),
            Some("https://example.com/x")
        );
        assert_eq!(doc.hit(20.0, 250.0), None);
    }

    /// The image under a point comes back as PNG of its own size; paper and text give none.
    #[test]
    fn image_png_gives_the_image_under_the_point() {
        let r = Renderer::new().unwrap();
        let html = format!(
            r#"<body style="margin:0"><p style="margin:0">Words</p><img src="{}" style="display:block;width:40px;height:20px"></body>"#,
            png_url(8, 4)
        );
        let doc = open(&r, &html, 300.0);
        let png = doc.image_png(10.0, 40.0).expect("the image");
        let image = image::load_from_memory(&png).unwrap();
        assert_eq!((image.width(), image.height()), (8, 4));
        assert_eq!(doc.image_png(10.0, 4.0), None, "text");
        assert_eq!(doc.image_png(200.0, 40.0), None, "paper beside it");
    }

    #[test]
    fn hit_ignores_javascript_scheme() {
        let r = Renderer::new().unwrap();
        let html = r#"<body style="margin:0"><a href="javascript:alert(1)" style="display:block;height:100px">x</a><a href="mailto:a@b.c" style="display:block;height:100px">m</a></body>"#;
        let doc = open(&r, html, 300.0);
        assert_eq!(doc.hit(20.0, 50.0), None);
        assert_eq!(
            doc.hit(20.0, 150.0).and_then(|h| h.href).as_deref(),
            Some("mailto:a@b.c")
        );
    }

    #[test]
    fn tall_document_tiles_without_full_buffer() {
        let r = Renderer::new().unwrap();
        let doc = open(&r, &paragraphs(2000), 600.0);
        let height = doc.height_px();
        assert!(height > 40_000, "height {height}");
        let mut bgra = vec![0u8; doc.width_px() as usize * 1024 * 4];
        doc.tile(height - 1024, 1024, &mut bgra).unwrap();
        assert!(bgra.as_chunks::<4>().0.iter().any(|px| px[3] > 128));
    }

    /// The light HTML mail of the reader seed.
    const LIGHT_HTML: &str = r#"<html><body style="margin:0;font-family:sans-serif">
<p>The new screens are ready for review.</p>
<p>Please send notes by Friday.</p>
</body></html>"#;

    /// The middle of the first line of the first paragraph: its margin is 16 px.
    const FIRST_LINE_Y: f32 = 26.0;

    #[test]
    fn select_drag_gives_rects_and_text() {
        let r = Renderer::new().unwrap();
        let doc = open(&r, LIGHT_HTML, 600.0);
        let start = doc.select(SelectMode::Start, 0.5, FIRST_LINE_Y).unwrap();
        assert!(!start.has_selection, "{start:?}");
        let sel = doc.select(SelectMode::Extend, 590.0, FIRST_LINE_Y).unwrap();
        assert!(sel.has_selection, "{sel:?}");
        assert!(!sel.rects.is_empty());
        for [x, y, w, h] in &sel.rects {
            assert!(*x >= 0.0 && x + w <= 600.0, "{sel:?}");
            assert!(
                *y < FIRST_LINE_Y && y + h > FIRST_LINE_Y && *w > 100.0,
                "{sel:?}"
            );
        }
        assert_eq!(
            doc.selection_text().unwrap(),
            "The new screens are ready for review."
        );

        // At scale 2 the rectangles are in device pixels.
        let dense = RenderedDoc::new(&r, LIGHT_HTML, 600.0, 2.0, false, false).unwrap();
        dense
            .select(SelectMode::Start, 1.0, FIRST_LINE_Y * 2.0)
            .unwrap();
        let wide = dense
            .select(SelectMode::Extend, 1180.0, FIRST_LINE_Y * 2.0)
            .unwrap();
        let ratio = wide.rects[0][2] / sel.rects[0][2];
        assert!((ratio - 2.0).abs() < 0.05, "{wide:?} {sel:?}");
    }

    #[test]
    fn select_drag_from_empty_paper_anchors_at_text() {
        let r = Renderer::new().unwrap();
        let doc = open(&r, LIGHT_HTML, 600.0);
        let bottom = doc.height_px() as f32 - 2.0;
        assert!(
            doc.hit(300.0, bottom).is_none(),
            "the start is not on paper"
        );
        let start = doc.select(SelectMode::Start, 300.0, bottom).unwrap();
        assert!(!start.has_selection, "{start:?}");
        doc.select(SelectMode::Extend, 0.5, FIRST_LINE_Y).unwrap();
        let sel = doc.select(SelectMode::Extend, 590.0, FIRST_LINE_Y).unwrap();
        assert!(sel.has_selection, "{sel:?}");
        assert_eq!(
            doc.selection_text().unwrap(),
            "The new screens are ready for review."
        );
    }

    #[test]
    fn select_word_takes_one_word() {
        let r = Renderer::new().unwrap();
        let doc = open(
            &r,
            r#"<body style="margin:0"><p>Here is the first budget draft.</p></body>"#,
            600.0,
        );
        let mut words = Vec::new();
        for x in (0..400).step_by(3) {
            doc.select(SelectMode::Word, x as f32, FIRST_LINE_Y)
                .unwrap();
            words.push(doc.selection_text().unwrap());
        }
        assert!(words.iter().any(|word| word == "budget"), "{words:?}");
        assert!(words.iter().all(|word| !word.contains(' ')), "{words:?}");
    }

    #[test]
    fn select_all_takes_whole_text() {
        let r = Renderer::new().unwrap();
        let doc = open(&r, LIGHT_HTML, 600.0);
        let all = doc.select(SelectMode::All, 0.0, 0.0).unwrap();
        assert!(all.has_selection);
        assert!(all.rects.len() >= 2, "{all:?}");
        let text = doc.selection_text().unwrap();
        assert!(
            text.starts_with("The new screens are ready for review."),
            "{text:?}"
        );
        assert!(text.ends_with("Please send notes by Friday."), "{text:?}");
        assert!(text.contains("\r\n"), "{text:?}");

        let none = doc.select(SelectMode::Clear, 0.0, 0.0).unwrap();
        assert_eq!(none, Selection::default());
        assert_eq!(doc.selection_text().unwrap(), "");
    }

    #[test]
    fn selection_survives_tiles_and_goes_on_resize() {
        let r = Renderer::new().unwrap();
        let mut doc = open(&r, LIGHT_HTML, 600.0);
        doc.select(SelectMode::All, 0.0, 0.0).unwrap();
        // The tiles do not draw the selection: they match a document with none.
        let plain = open(&r, LIGHT_HTML, 600.0);
        assert_eq!(whole_tile(&doc), whole_tile(&plain));
        assert!(!doc.selection_text().unwrap().is_empty());

        doc.resize(500.0, 1.0).unwrap();
        assert_eq!(doc.selection_text().unwrap(), "");
    }

    #[test]
    fn hit_reports_text_and_link() {
        let r = Renderer::new().unwrap();
        let html = r#"<body style="margin:0"><p style="margin:0">Plain words here.</p><a href="https://example.com/x" style="display:block;margin-top:20px">Link text</a><div style="height:100px"></div></body>"#;
        let doc = open(&r, html, 600.0);
        assert_eq!(
            doc.hit(10.0, 48.0),
            Some(Hit {
                href: Some("https://example.com/x".into()),
                text: true
            })
        );
        assert_eq!(
            doc.hit(10.0, 8.0),
            Some(Hit {
                href: None,
                text: true
            })
        );
        assert_eq!(doc.hit(500.0, 8.0), None, "the space after the line");
        assert_eq!(doc.hit(10.0, 120.0), None, "empty paper");
    }

    /// Opens a fixture mail with its history shown or hidden, and gives the document and all its text.
    fn open_quote(renderer: &Renderer, eml: &[u8], show: bool) -> (RenderedDoc, String) {
        let parsed = crate::mime::parse(eml);
        let forward = parsed.subject.to_lowercase().starts_with("fwd:");
        let body = prepare::to_html(&parsed, false);
        let quote = Some(Quote { show, forward });
        let doc = RenderedDoc::open_mail(renderer, &body, 600.0, 1.0, false, false, quote).unwrap();
        doc.select(SelectMode::All, 0.0, 0.0).unwrap();
        let text = doc.selection_text().unwrap();
        (doc, text)
    }

    #[test]
    fn gmail_quote_hidden() {
        let r = Renderer::new().unwrap();
        let eml = include_bytes!("../tests/fixtures/quote_gmail.eml");
        let (hidden, text) = open_quote(&r, eml, false);
        assert!(hidden.has_quote() && hidden.quote_top().is_none());
        assert!(
            text.contains("New reply text") && !text.contains("Old"),
            "{text:?}"
        );

        let (shown, text) = open_quote(&r, eml, true);
        assert!(shown.has_quote());
        assert!(text.contains("Old message text"), "{text:?}");
        assert!(shown.height_px() > hidden.height_px() + 32);
    }

    #[test]
    fn apple_and_outlook_hidden() {
        let r = Renderer::new().unwrap();
        for eml in [
            &include_bytes!("../tests/fixtures/quote_apple.eml")[..],
            &include_bytes!("../tests/fixtures/quote_outlook.eml")[..],
        ] {
            let (doc, text) = open_quote(&r, eml, false);
            assert!(doc.has_quote(), "{text:?}");
            assert!(
                text.contains("New reply text") && !text.contains("Old"),
                "{text:?}"
            );
        }
    }

    #[test]
    fn gmail_forward_is_not_history() {
        let r = Renderer::new().unwrap();
        let (doc, text) = open_quote(
            &r,
            include_bytes!("../tests/fixtures/forward_gmail.eml"),
            false,
        );
        assert!(!doc.has_quote());
        assert!(text.contains("Forwarded body text"), "{text:?}");

        // The Outlook block of a forward is the forwarded message.
        let outlook =
            String::from_utf8_lossy(include_bytes!("../tests/fixtures/quote_outlook.eml"))
                .replace("Subject: RE: Plans", "Subject: Fwd: Plans");
        let (doc, text) = open_quote(&r, outlook.as_bytes(), false);
        assert!(!doc.has_quote());
        assert!(text.contains("Old message text"), "{text:?}");
    }

    #[test]
    fn inline_reply_shows_whole() {
        let r = Renderer::new().unwrap();
        let (doc, text) = open_quote(
            &r,
            include_bytes!("../tests/fixtures/quote_inline.eml"),
            false,
        );
        assert!(!doc.has_quote());
        for part in ["Q1", "A1", "Q2", "A2"] {
            assert!(text.contains(part), "{part} in {text:?}");
        }
    }

    #[test]
    fn quote_only_mail_shows_whole() {
        let r = Renderer::new().unwrap();
        let html = r#"<div class="gmail_quote">On Mon, Bo wrote:<blockquote>Only old text.</blockquote></div>"#;
        let quote = Some(Quote {
            show: false,
            forward: false,
        });
        let doc = RenderedDoc::open_mail(&r, &mail(html), 600.0, 1.0, false, false, quote).unwrap();
        assert!(!doc.has_quote());
        doc.select(SelectMode::All, 0.0, 0.0).unwrap();
        assert!(doc.selection_text().unwrap().contains("Only old text"));
    }

    #[test]
    fn quote_top_is_gap_top() {
        let r = Renderer::new().unwrap();
        let html = r#"<body style="margin:0"><p id="new" style="margin:0;height:50px">New</p><div class="gmail_quote">Old</div></body>"#;
        let quote = Some(Quote {
            show: true,
            forward: false,
        });
        let mut doc =
            RenderedDoc::open_mail(&r, &mail(html), 600.0, 2.0, false, false, quote).unwrap();
        assert_eq!(doc.quote_top(), Some(100));
        doc.resize(300.0, 1.0).unwrap();
        assert_eq!(doc.quote_top(), Some(50));
    }

    #[test]
    fn xhtml_body_style_lays_out() {
        let r = Renderer::new().unwrap();
        for eml in [
            &include_bytes!("../tests/fixtures/xhtml_body_style.eml")[..],
            &include_bytes!("../tests/fixtures/xhtml_ns_only.eml")[..],
        ] {
            let html = prepare::to_html(&crate::mime::parse(eml), false).html;
            let doc = open(&r, &html, 700.0);
            assert!(doc.height_px() > 0, "{html}");
            doc.select(SelectMode::All, 0.0, 0.0).unwrap();
            let text = doc.selection_text().unwrap();
            assert!(text.contains("Hello there"), "{text:?}");
        }
    }

    #[test]
    fn floats_sit_side_by_side() {
        let r = Renderer::new().unwrap();
        let html = r#"<body style="margin:0"><div style="float:left;width:100px;height:200px"></div><div style="float:left;width:100px;height:200px"></div></body>"#;
        let height = open(&r, html, 600.0).height_px();
        assert!(height.abs_diff(200) <= 2, "height {height}");
    }

    #[test]
    fn absolute_body_has_height() {
        let r = Renderer::new().unwrap();
        let html = r#"<div style="position:absolute;top:0"><p>Hi</p><p>There</p></div>"#;
        let height = open(&r, html, 600.0).height_px();
        assert!(height >= 30, "height {height}");
    }

    #[test]
    fn deep_nesting_falls_back_to_text() {
        let r = Renderer::new().unwrap();
        let deep = format!(
            "{}Deep marker{}",
            "<div>".repeat(5000),
            "</div>".repeat(5000)
        );
        let wide = format!("<p>Deep marker</p>{}", "<span>x</span>".repeat(40_000));
        for html in [deep, wide] {
            let doc = open(&r, &html, 600.0);
            doc.select(SelectMode::All, 0.0, 0.0).unwrap();
            let text = doc.selection_text().unwrap();
            assert!(text.contains("Deep marker"), "{}", text.len());
            assert!(doc.height_px() > 0);
        }
    }

    /// A mail that is too big shows its own text/plain part, not the text of its HTML.
    #[test]
    fn too_big_mail_shows_its_text_part() {
        let r = Renderer::new().unwrap();
        let body = Prepared {
            html: format!("<p>Html marker</p>{}", "<span>x</span>".repeat(40_000)),
            has_remote_images: false,
            text: Some("Plain marker".into()),
            direct_write: false,
        };
        let doc = RenderedDoc::open_mail(&r, &body, 600.0, 1.0, false, false, None).unwrap();
        doc.select(SelectMode::All, 0.0, 0.0).unwrap();
        let text = doc.selection_text().unwrap();
        assert!(text.contains("Plain marker"), "{}", text.len());
        assert!(!text.contains("Html marker"));
    }

    /// Text in a box that clips adds no height below the box: a hidden preheader of 1 px lines.
    #[test]
    fn clipped_text_adds_no_height() {
        let r = Renderer::new().unwrap();
        let filler = "&zwnj;&nbsp; ".repeat(3000);
        let html = format!(
            r#"<body style="margin:0"><div style="max-height:0;overflow:hidden;font-size:20px;line-height:20px">{filler}</div><p style="margin:0;height:40px">Hi</p></body>"#
        );
        let doc = RenderedDoc::new(&r, &html, 300.0, 1.0, false, false).unwrap();
        assert!(doc.height_px() <= 41, "height {}", doc.height_px());
    }

    /// A blocked image in a narrow box keeps the size of the image, so its line stays one line high.
    #[test]
    fn blocked_image_keeps_its_box() {
        let r = Renderer::new().unwrap();
        let eml = concat!(
            "Content-Type: text/html; charset=utf-8\r\n\r\n",
            r#"<body style="margin:0;word-wrap:break-word"><p style="margin:0;font-size:14px;line-height:18px">"#,
            r#"<span style="width:12px;display:inline-block"><img width="12" height="11" "#,
            r#"src="https://t.example/icon.png" alt="github-icon-icon" style="width:auto;max-width:100%;display:block">"#,
            r#"</span> owner/repo</p></body>"#,
        );
        let html = prepare::to_html(&crate::mime::parse(eml.as_bytes()), false).html;
        let doc = RenderedDoc::new(&r, &html, 300.0, 1.0, false, false).unwrap();
        assert!(doc.height_px() <= 24, "height {} {html}", doc.height_px());
    }

    /// A blocked image takes the size that its attributes and styles give, as the loaded image would.
    #[test]
    fn blocked_image_takes_its_own_size() {
        let r = Renderer::new().unwrap();
        let height = |body: &str| {
            let eml = format!(
                "Content-Type: text/html; charset=utf-8\r\n\r\n<body style=\"margin:0\">{body}</body>"
            );
            let html = prepare::to_html(&crate::mime::parse(eml.as_bytes()), false).html;
            RenderedDoc::new(&r, &html, 600.0, 1.0, false, false)
                .unwrap()
                .height_px()
        };
        let h = height(concat!(
            "<style>.logo{width:120px;height:40px;display:block}</style>",
            r#"<img class="logo" src="https://t.example/l.png" width="10" height="10" alt="Logo">"#,
        ));
        assert!((40..=41).contains(&h), "style sheet size: height {h}");
        let h = height(
            r#"<img src="https://t.example/a.jpg" width="600" height="200" alt="A" style="width:auto;height:auto;display:block">"#,
        );
        assert!((200..=201).contains(&h), "auto size: height {h}");
        let h = height(
            r#"<img src="https://t.example/a.jpg" width="600" height="200" alt="A" style="width:300px;height:auto;display:block">"#,
        );
        assert!((100..=101).contains(&h), "scaled: height {h}");
    }

    /// A blocked image paints a gray box, which Copy image and Save image skip: it is not the image.
    #[test]
    fn blocked_image_paints_gray_and_copies_nothing() {
        let r = Renderer::new().unwrap();
        let eml = concat!(
            "Content-Type: text/html; charset=utf-8\r\n\r\n",
            r#"<body style="margin:0;background:#fff"><img src="https://t.example/a.png" width="100" height="50" "#,
            r#"alt="A" style="display:block"></body>"#,
        );
        let html = prepare::to_html(&crate::mime::parse(eml.as_bytes()), false).html;
        let doc = RenderedDoc::new(&r, &html, 300.0, 1.0, false, false).unwrap();
        assert!(doc.image_png(50.0, 25.0).is_none());
        let tile = whole_tile(&doc);
        let px = |x: usize, y: usize| {
            let at = (y * doc.width_px() as usize + x) * 4;
            tile[at..at + 3].to_vec()
        };
        assert_ne!(px(50, 25), vec![255, 255, 255], "no gray inside the box");
        assert_eq!(px(150, 25), vec![255, 255, 255], "gray outside the box");
        // Dark mode keeps the gray, so the box shows on dark paper too.
        let dark = RenderedDoc::new(&r, &html, 300.0, 1.0, false, true).unwrap();
        let tile = whole_tile(&dark);
        let at = |x: usize, y: usize| {
            let at = (y * dark.width_px() as usize + x) * 4;
            u32::from(tile[at]) + u32::from(tile[at + 1]) + u32::from(tile[at + 2])
        };
        assert!(
            at(50, 25) > at(150, 25) + 30,
            "gray {} paper {}",
            at(50, 25),
            at(150, 25)
        );
    }

    /// A `visibility:hidden` box far down the page adds no height.
    #[test]
    fn hidden_boxes_add_no_height() {
        let r = Renderer::new().unwrap();
        let html = r#"<body style="margin:0"><p style="margin:0;height:40px">Hi</p><div style="visibility:hidden;position:absolute;top:2000px">Hidden</div></body>"#;
        let doc = RenderedDoc::new(&r, html, 300.0, 1.0, false, false).unwrap();
        assert!(doc.height_px() <= 41, "height {}", doc.height_px());
    }

    /// Every fixture mail and every seeded HTML mail keeps at least its height and its text with the forced
    /// HTML doctype.
    #[cfg(feature = "test-fixtures")]
    #[test]
    fn forced_html_never_loses_text() {
        let mut raws = Vec::new();
        let mut dirs = vec![std::path::PathBuf::from(concat!(
            env!("CARGO_MANIFEST_DIR"),
            "/tests/fixtures"
        ))];
        while let Some(dir) = dirs.pop() {
            for entry in std::fs::read_dir(dir).unwrap() {
                let path = entry.unwrap().path();
                if path.is_dir() {
                    dirs.push(path);
                } else if path.extension().is_some_and(|e| e == "eml") {
                    raws.push(std::fs::read(path).unwrap());
                }
            }
        }
        let store = crate::store::Store::open_in_memory().unwrap();
        crate::fixtures::seed_reader(&store, 1_800_000_000).unwrap();
        crate::fixtures::seed_v7(&store, 1_800_000_000).unwrap();
        let seeded: Vec<_> = (1..200)
            .filter_map(|id| store.raw(id).unwrap())
            .filter(|raw| crate::mime::parse(raw).html.is_some())
            .collect();
        assert!(seeded.len() >= 3, "{} seeded HTML mails", seeded.len());
        raws.extend(seeded);

        let r = Renderer::new().unwrap();
        let height_and_text = |html: &str| {
            let doc = open(&r, html, 700.0);
            doc.select(SelectMode::All, 0.0, 0.0).unwrap();
            (doc.height_px(), doc.selection_text().unwrap().len())
        };
        for raw in &raws {
            let parsed = crate::mime::parse(raw);
            let forced = prepare::to_html(&parsed, false).html;
            let kept = prepare::rewrite(&parsed, false).html;
            let (forced, kept) = (height_and_text(&forced), height_and_text(&kept));
            assert!(
                forced.0 >= kept.0 && forced.1 >= kept.1,
                "{forced:?} < {kept:?}: {}",
                parsed.subject
            );
        }
    }

    /// Mail with no background of its own has transparent tiles; mail with one keeps an opaque paper.
    #[test]
    fn paper_is_transparent_only_without_own_background() {
        let r = Renderer::new().unwrap();
        let plain = open(&r, "<p>Hello</p>", 300.0);
        assert_eq!(plain.paper(), "");
        assert_eq!(&whole_tile(&plain)[..4], [0, 0, 0, 0]);

        let body = open(
            &r,
            r#"<body style="background:#f4f4f4"><p>Hello</p></body>"#,
            300.0,
        );
        assert_eq!(body.paper(), "#ffffff");
        assert_eq!(&whole_tile(&body)[..4], [0xf4, 0xf4, 0xf4, 255]);

        let wrapper = concat!(
            r##"<body style="margin:0"><table width="100%" cellpadding="0" cellspacing="0" bgcolor="#eeeeee">"##,
            r#"<tr><td style="height:400px">Newsletter</td></tr></table></body>"#,
        );
        let doc = open(&r, wrapper, 300.0);
        assert_eq!(doc.paper(), "#ffffff");
        let mut dark = open_dark(&r, wrapper, true);
        // Spark's rule: a white page under black text, near the reference background.
        assert_eq!(dark.paper(), dark::hex(dark::paper()));
        // Within 2 of `#1f1f1f` on each channel, as `dark::tests::white_maps_to_paper_and_black_to_light_text` pins it
        // (Lab L about 12.65 gives `#212121`).
        let channel = |at: usize| u8::from_str_radix(&dark.paper()[at..at + 2], 16).unwrap();
        assert!(
            [1, 3, 5].iter().all(|&at| channel(at).abs_diff(0x1f) <= 2),
            "{}",
            dark.paper()
        );
        dark.set_dark(false).unwrap();
        assert_eq!(dark.paper(), "#ffffff");
    }

    /// A padded, colored link paints its padding and background as one button.
    #[test]
    fn link_button_paints_padding_and_background() {
        let html = concat!(
            r#"<body style="margin:0"><p style="margin:0">"#,
            r#"<a href="https://example.com/reply" style="padding:12px 24px;background:#1a73e8;color:#ffffff;border-radius:4px;text-decoration:none">Reply</a>"#,
            "</p></body>",
        );
        let r = Renderer::new().unwrap();
        let doc = open(&r, html, 300.0);
        let bgra = whole_tile(&doc);
        // The top padding sits above the text: blue at y = 3, left of the label.
        assert_eq!(
            pixel(&bgra, doc.width_px(), 4.0, 3.0),
            [0xe8, 0x73, 0x1a, 255]
        );
        // The whole button is a link, padding included.
        assert_eq!(
            doc.hit(4.0, 3.0).and_then(|h| h.href).as_deref(),
            Some("https://example.com/reply")
        );
        assert!(
            doc.height_px() >= 40,
            "the padding adds height: {}",
            doc.height_px()
        );
    }

    /// The background of a link button shows under the inner span of its label.
    #[test]
    fn link_button_background_under_inner_span() {
        let html = concat!(
            r#"<body style="margin:0"><a href="https://example.com" style="background-color:#0b8043;padding:10px 20px;color:#fff">"#,
            r#"<span style="font-weight:bold">Open</span></a></body>"#,
        );
        let r = Renderer::new().unwrap();
        let doc = open(&r, html, 300.0);
        let bgra = whole_tile(&doc);
        assert_eq!(
            pixel(&bgra, doc.width_px(), 3.0, 3.0),
            [0x43, 0x80, 0x0b, 255]
        );
    }

    /// A table button keeps its colored cell in light mode.
    #[test]
    fn table_button_paints_in_light_mode() {
        let html = concat!(
            r#"<body style="margin:0"><table cellpadding="0" cellspacing="0"><tr>"#,
            r##"<td bgcolor="#1a73e8" style="padding:12px 24px"><a href="https://example.com" style="color:#ffffff">Confirm</a></td>"##,
            "</tr></table></body>",
        );
        let r = Renderer::new().unwrap();
        let doc = open(&r, html, 300.0);
        let bgra = whole_tile(&doc);
        assert_eq!(
            pixel(&bgra, doc.width_px(), 3.0, 3.0),
            [0xe8, 0x73, 0x1a, 255]
        );
    }

    /// In dark mode the white label of a blue button stays light.
    #[test]
    fn button_label_stays_light_in_dark_mode() {
        let html = concat!(
            r#"<body style="margin:0"><table cellpadding="0" cellspacing="0"><tr>"#,
            r##"<td bgcolor="#1a73e8" style="padding:12px 24px;font-size:24px"><span style="color:#ffffff">MMMMMM</span></td>"##,
            "</tr></table></body>",
        );
        let r = Renderer::new().unwrap();
        let doc = open_dark(&r, html, true);
        assert!(doc.dark());
        let id = doc.id;
        // Spark's rule keeps the label: white reads on the reference, and white on the blue reads.
        let keeps: Vec<bool> = r
            .call(move |docs| {
                docs.open[&id]
                    .drawing
                    .runs
                    .iter()
                    .map(|run| dark::text(run.color) == run.color)
                    .collect()
            })
            .unwrap();
        assert!(!keeps.is_empty() && keeps.iter().all(|k| *k));
        let bgra = whole_tile(&doc);
        let light = bgra
            .as_chunks::<4>()
            .0
            .iter()
            .any(|px| px[0] > 0xf0 && px[1] > 0xf0 && px[2] > 0xf0);
        assert!(light, "the label is not white");
    }

    /// Text after a `<br>` copies as its own line, and wrapped words of one paragraph join with spaces.
    #[test]
    fn selection_copies_lines_and_paragraphs() {
        let html = concat!(
            r#"<body style="margin:0;font-size:16px">"#,
            "<p>first line<br>second line</p>",
            r#"<p style="width:60px">one two three four</p>"#,
            "</body>",
        );
        let r = Renderer::new().unwrap();
        let doc = open(&r, html, 300.0);
        let selection = doc.select(SelectMode::All, 0.0, 0.0).unwrap();
        assert!(selection.has_selection);
        assert_eq!(
            doc.selection_text().unwrap(),
            "first line\r\nsecond line\r\none two three four"
        );
    }

    /// The selection rects are in device pixels: at scale 2 they double.
    #[test]
    fn selection_rects_follow_scale() {
        let r = Renderer::new().unwrap();
        let html = r#"<body style="margin:0"><p style="margin:0">Hello world</p></body>"#;
        let one = RenderedDoc::new(&r, html, 300.0, 1.0, false, false).unwrap();
        let two = RenderedDoc::new(&r, html, 300.0, 2.0, false, false).unwrap();
        let a = one.select(SelectMode::Word, 5.0, 8.0).unwrap();
        let b = two.select(SelectMode::Word, 10.0, 16.0).unwrap();
        assert_eq!(one.selection_text().unwrap(), "Hello");
        assert_eq!(two.selection_text().unwrap(), "Hello");
        assert_eq!(a.rects.len(), 1);
        assert_eq!(b.rects.len(), 1);
        assert!((b.rects[0][2] - 2.0 * a.rects[0][2]).abs() < 1.0);
    }

    /// Every word that litehtml draws is found in the text map of the shim. A miss gives index -1 and the word can
    /// no longer be selected or copied.
    #[test]
    fn text_map_finds_every_word() {
        let r = Renderer::new().unwrap();
        let html =
            r#"<p>One two <b>three</b></p><p style="text-transform:uppercase">four five</p>"#;
        let doc = open(&r, html, 300.0);
        let id = doc.id;
        let runs: Vec<(String, i32)> = r
            .call(move |docs| {
                docs.open[&id]
                    .drawing
                    .runs
                    .iter()
                    .map(|run| (run.text.clone(), run.index))
                    .collect()
            })
            .unwrap();
        let words: Vec<&str> = runs
            .iter()
            .map(|(text, _)| text.as_str())
            .filter(|t| !t.trim().is_empty())
            .collect();
        assert_eq!(words, ["One", "two", "three", "FOUR", "FIVE"]);
        assert!(runs.iter().all(|(_, index)| *index >= 0), "{runs:?}");
    }

    /// A huge `colspan` lays out without taking all memory: the vendored litehtml clamps it.
    #[test]
    fn huge_colspan_lays_out() {
        let r = Renderer::new().unwrap();
        let html = r#"<table><tr><td colspan="2000000000" rowspan="2000000000">Wide</td></tr><tr><td>Next</td></tr></table>"#;
        let doc = open(&r, html, 300.0);
        assert!(doc.height_px() > 0);
        doc.select(SelectMode::All, 0.0, 0.0).unwrap();
        assert!(doc.selection_text().unwrap().contains("Wide"));
    }

    /// Deeply nested tables show as plain text, and the render thread does not hang on them.
    #[test]
    fn nested_tables_fall_back_in_time() {
        let r = Renderer::new().unwrap();
        let cell = "<td>a</td><td>b</td>";
        let nested = |n: usize| {
            format!(
                "{}deep{}",
                format!("<table><tr>{cell}<td>").repeat(n),
                "</td></tr></table>".repeat(n)
            )
        };
        let started = Instant::now();
        let doc = open(&r, &nested(40), 300.0);
        assert!(
            started.elapsed() < MAX_LAYOUT_TIME * 3,
            "{:?}",
            started.elapsed()
        );
        doc.select(SelectMode::All, 0.0, 0.0).unwrap();
        assert!(doc.selection_text().unwrap().contains("deep"));

        // The most tables that the depth limit takes, with thousands of nodes in the inner cell. Without the layout
        // cache of litehtml, each level would lay out its cells up to three times.
        let inner = format!("deep{}", "<span>x</span> ".repeat(4000));
        let html = format!(
            "{}{inner}{}",
            format!("<table><tr>{cell}<td>").repeat(23),
            "</td></tr></table>".repeat(23)
        );
        let started = Instant::now();
        let doc = open(&r, &html, 300.0);
        assert!(
            started.elapsed() < MAX_LAYOUT_TIME * 3,
            "{:?}",
            started.elapsed()
        );
        doc.select(SelectMode::All, 0.0, 0.0).unwrap();
        assert!(doc.selection_text().unwrap().contains("deep"));
    }

    /// Issue 8: order mail and newsletters nest up to 16 tables. They show as HTML, not as their plain-text part.
    #[test]
    fn mail_with_16_nested_tables_shows_as_html() {
        let r = Renderer::new().unwrap();
        let body = Prepared {
            html: format!(
                "{}Html marker{}",
                r#"<table width="100%"><tr><td>"#.repeat(16),
                "</td></tr></table>".repeat(16)
            ),
            text: Some("Plain marker".into()),
            ..Prepared::default()
        };
        let doc = RenderedDoc::open_mail(&r, &body, 600.0, 1.0, false, false, None).unwrap();
        doc.select(SelectMode::All, 0.0, 0.0).unwrap();
        assert_eq!(doc.selection_text().unwrap().trim(), "Html marker");
    }

    /// Nested shrink-to-fit boxes lay out twice per level. The layout budget stops a deep nest of them too.
    #[test]
    fn nested_inline_blocks_finish_in_time() {
        let r = Renderer::new().unwrap();
        let levels = 60;
        let html = format!(
            "{}{}{}",
            r#"<div style="display:inline-block">"#.repeat(levels),
            "word ".repeat(200),
            "</div>".repeat(levels)
        );
        let started = Instant::now();
        let doc = open(&r, &html, 300.0);
        assert!(
            started.elapsed() < MAX_LAYOUT_TIME * 3,
            "{:?}",
            started.elapsed()
        );
        doc.select(SelectMode::All, 0.0, 0.0).unwrap();
        assert!(doc.selection_text().unwrap().contains("word"));
    }

    /// A long text shows as plain text, cut at the text limit, and says it was cut. Normal mail is not cut.
    #[test]
    fn long_text_is_cut() {
        let r = Renderer::new().unwrap();
        assert!(!open(&r, "<p>word</p>", 600.0).cut());
        // Too deep for litehtml: the plain-text fallback shows all of it, so nothing was cut.
        let deep = format!("{}word", "<div>".repeat(LIMITS.depth + 5));
        assert!(!open(&r, &deep, 600.0).cut());
        let html = format!("<p>{}</p>", "word ".repeat(LIMITS.text / 5 + 10));
        let doc = open(&r, &html, 600.0);
        assert!(doc.cut());
        doc.select(SelectMode::All, 0.0, 0.0).unwrap();
        let text = doc.selection_text().unwrap();
        assert!(text.len() <= LIMITS.text, "{}", text.len());
        assert!(text.starts_with("word word"));
    }

    #[test]
    fn closing_frees_the_doc_and_last_handle_stops_the_thread() {
        let r = Renderer::new().unwrap();
        let doc = open(&r, "<p>x</p>", 100.0);
        assert_eq!(r.open_docs(), 1);
        drop(doc);
        assert_eq!(r.open_docs(), 0);
        let doc = open(&r, "<p>x</p>", 100.0);
        drop(r);
        assert!(doc.height_px() > 0);
        drop(doc);
    }

    // =========================================================================
    // DIRECT2D FRAMES
    // =========================================================================

    /// A mail document for the Direct2D presenter: DirectWrite text.
    fn open_direct_write(renderer: &Renderer, html: &str, width_dip: f32) -> RenderedDoc {
        let body = Prepared {
            html: html.to_owned(),
            direct_write: true,
            ..Default::default()
        };
        RenderedDoc::open_mail(renderer, &body, width_dip, 1.0, false, false, None).unwrap()
    }

    /// The sync layout of one frame: once warm, a normal mail lays out and gives its scene in the first call of each
    /// width, within a 30 ms budget (a 12 ms frame budget with room for a slow test machine; a slow layout gives
    /// `Pending` and fails). An unchanged frame gives nothing, and a zero budget gives `Pending` at once and the scene
    /// on a later call, without a second layout.
    #[test]
    fn frame_lays_out_within_the_budget() {
        let r = Renderer::new().unwrap();
        let mut doc = open_direct_write(&r, &paragraphs(30), 600.0);
        let budget = Duration::from_millis(12);

        // The first scene sends every image; it may take longer, so it gets a long wait.
        let first = doc
            .frame(600.0, 1.0, true, true, Duration::from_secs(5))
            .unwrap();
        assert!(
            matches!(first, Frame::Scene { width, reset: true, .. } if width == 600.0),
            "{first:?}"
        );
        assert!(matches!(
            doc.frame(600.0, 1.0, false, false, budget).unwrap(),
            Frame::Same
        ));

        // Warms the font and layout caches, as the first frames of a drag do.
        let warm = doc
            .frame(590.0, 1.0, false, false, Duration::from_secs(5))
            .unwrap();
        assert!(matches!(warm, Frame::Scene { .. }), "{warm:?}");

        let frame_budget = Duration::from_millis(30);
        for width in [580.0, 560.0, 540.0, 520.0, 500.0] {
            let start = Instant::now();
            let frame = doc.frame(width, 1.0, false, false, frame_budget).unwrap();
            let took = start.elapsed();
            assert!(
                matches!(frame, Frame::Scene { width: w, .. } if w == width),
                "the layout at {width} did not fit one frame ({took:?}): {frame:?}"
            );
            assert_eq!(doc.content_width(), width);
        }

        // At 200 DIP each paragraph wraps to two lines, so the layout at the new width shows in the height.
        let pending = doc.frame(200.0, 1.0, false, false, Duration::ZERO).unwrap();
        assert!(matches!(pending, Frame::Pending), "{pending:?}");
        let height_before = doc.height_px();
        let done = doc
            .frame(200.0, 1.0, false, false, Duration::from_secs(5))
            .unwrap();
        assert!(
            matches!(done, Frame::Scene { width, .. } if width == 200.0),
            "{done:?}"
        );
        assert!(doc.height_px() > height_before, "narrower is taller");
        assert!(matches!(
            doc.frame(200.0, 1.0, false, false, budget).unwrap(),
            Frame::Same
        ));
    }

    /// A scene that comes back after the width moved on is still given (it is newer than what shows), with the width
    /// it was laid out at; the next call lays out at the new width.
    #[test]
    fn stale_frame_comes_back_with_its_width() {
        let r = Renderer::new().unwrap();
        let mut doc = open_direct_write(&r, &paragraphs(30), 600.0);
        assert!(matches!(
            doc.frame(500.0, 1.0, false, false, Duration::ZERO).unwrap(),
            Frame::Pending
        ));
        let stale = doc
            .frame(450.0, 1.0, false, false, Duration::from_secs(5))
            .unwrap();
        assert!(
            matches!(stale, Frame::Scene { width, .. } if width == 500.0),
            "{stale:?}"
        );
        let fresh = doc
            .frame(450.0, 1.0, false, false, Duration::from_secs(5))
            .unwrap();
        assert!(
            matches!(fresh, Frame::Scene { width, .. } if width == 450.0),
            "{fresh:?}"
        );
    }

    /// DirectWrite text: litehtml puts each word right after the one before it on a line, at the advance that a fresh
    /// DirectWrite measure gives the word, and the selection edges sit inside each run. It checks the measure that
    /// litehtml lays out with, not the pixels that the presenter draws.
    #[test]
    fn direct_write_runs_sit_at_their_measured_advances() {
        let r = Renderer::new().unwrap();
        let doc = open_direct_write(
            &r,
            "<p style=\"font: 15px 'Segoe UI', sans-serif\">Budget review for the quarter ahead</p>",
            900.0,
        );
        let id = doc.id;
        let runs = r
            .call(move |docs| {
                docs.open[&id]
                    .drawing
                    .runs
                    .iter()
                    .map(|run| {
                        let shaped = &run.shaped;
                        (
                            run.text.clone(),
                            run.rect,
                            run.baseline,
                            shaped.width,
                            shaped.edges.clone(),
                        )
                    })
                    .collect::<Vec<_>>()
            })
            .unwrap();
        assert!(runs.len() >= 11, "{}", runs.len());
        let mut font = text::Font::new("'Segoe UI', sans-serif", 15.0, 400, false, true);
        // litehtml lays out at fractional advances, then rounds each run's drawn box to whole pixels
        // (`el_text::draw` calls `pos.round()`). So each run sits within half a pixel of the summed advances, and
        // the error never builds up along the line.
        let mut x = runs[0].1.x0;
        for pair in runs.windows(2) {
            let ((text, _, baseline, width, edges), (_, next, next_baseline, _, _)) =
                (&pair[0], &pair[1]);
            assert_eq!(baseline, next_baseline, "one line");
            let measured = f64::from(font.shape(text).width);
            assert!((f64::from(*width) - measured).abs() < 0.001, "{text}");
            x += measured;
            assert!((next.x0 - x).abs() <= 0.51, "{text}: {} vs {x}", next.x0);
            assert!(
                edges.iter().all(|&(_, x)| (0.0..=*width).contains(&x)),
                "{text}"
            );
        }
    }
}
