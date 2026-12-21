//! litehtml through the C shim in `core/shim`, and the paint of what it draws.
//!
//! litehtml parses, styles and lays out. It draws nothing itself: it calls the container, here a [`Host`], for each
//! piece of text, background, border, image and clip. A draw records those calls once per layout as a [`Drawing`]:
//! - the tiles replay the drawing into an anyrender scene ([`Drawing::paint`]), so a tile does not lay out again;
//! - the text runs of the drawing give hit-testing and selection ([`super::select`]);
//! - the opaque fills give the paper checks of dark mode.
//!
//! All coordinates in a drawing are CSS px of the layout.

use std::cell::RefCell;
use std::collections::HashMap;
use std::ffi::{CStr, CString, c_char, c_void};
use std::panic::{AssertUnwindSafe, catch_unwind};
use std::ptr::NonNull;
use std::rc::Rc;
use std::sync::Arc;
use std::sync::atomic::{AtomicU64, Ordering};

use anyrender::{AntiAliasing, Glyph, GlyphPixelSnap, ImageRenderer, PaintScene};
use anyrender_svg::usvg;
use anyrender_vello_cpu::VelloCpuImageRenderer;
use kurbo::{
    Affine, BezPath, Ellipse, Point, Rect, RoundedRect, RoundedRectRadii, Shape, Stroke, Vec2,
};
use peniko::color::DynamicColor;
use peniko::{
    Blob, Color, ColorStop, Extend, Fill, Gradient, ImageAlphaType, ImageBrush, ImageData,
    ImageFormat,
};

use super::dark;
use super::dom::INLINE_SVG;
use super::text::{Font, LINE_THROUGH, OVERLINE, Shaped, UNDERLINE};

mod scene;

/// The most bytes of one image. Larger images do not show.
pub(crate) const MAX_IMAGE_BYTES: usize = 32 << 20;

/// The most pixels of one raster image: 40 megapixels, 160 MB decoded.
const MAX_IMAGE_PIXELS: u64 = 40_000_000;

/// The most decoded pixels of all the raster images of one mail.
const MAX_MAIL_PIXELS: u64 = 120_000_000;

/// The first bytes of gzip data.
const GZIP: [u8; 2] = [0x1f, 0x8b];

/// The largest raster of one SVG image in device pixels: 16 megapixels. A larger SVG draws scaled down to it.
const MAX_SVG_RASTER: u64 = 16_000_000;

/// The URL scheme of a blocked remote image, which `prepare` writes: `leaf-blocked:<width>x<height>`, with `:clear`
/// at the end for an image that keeps its space but shows no gray. Layout gives the image that size, like a loaded
/// image, and paint fills its box with [`BLOCKED_GRAY`].
pub(crate) const BLOCKED_SCHEME: &str = "leaf-blocked:";

/// The longest side in CSS px that a blocked image's size may give.
const MAX_BLOCKED_SIDE: u32 = 10_000;

/// The see-through gray of a blocked image, so it shows on light and dark mail alike.
const BLOCKED_GRAY: Color = Color::from_rgba8(128, 128, 128, 51);

/// The size in CSS px of a blocked image's URL, and true when it shows gray. `None` for any other URL.
fn blocked(src: &str) -> Option<(f32, f32, bool)> {
    let rest = src.strip_prefix(BLOCKED_SCHEME)?;
    let (size, visible) = match rest.strip_suffix(":clear") {
        Some(size) => (size, false),
        None => (rest, true),
    };
    let (w, h) = size.split_once('x')?;
    let side = |v: &str| {
        v.parse::<u32>()
            .ok()
            .map(|v| v.min(MAX_BLOCKED_SIDE) as f32)
    };
    Some((side(w)?, side(h)?, visible))
}

/// The raster pixels that one mail may still decode, shared with the SVG parser. See [`MAX_MAIL_PIXELS`].
pub(crate) type Budget = Arc<AtomicU64>;

/// Takes `pixels` from the budget. False, and nothing taken, when the image is too big or the budget is spent.
fn take(budget: &AtomicU64, pixels: u64) -> bool {
    pixels <= MAX_IMAGE_PIXELS
        && budget
            .try_update(Ordering::Relaxed, Ordering::Relaxed, |left| {
                left.checked_sub(pixels)
            })
            .is_ok()
}

/// The pixel count of a raster image, read from its header without decoding it.
fn raster_pixels(bytes: &[u8]) -> Option<u64> {
    let (width, height) = image::ImageReader::new(std::io::Cursor::new(bytes))
        .with_guessed_format()
        .ok()?
        .into_dimensions()
        .ok()?;
    Some(u64::from(width) * u64::from(height))
}

/// The resolvers of SVG images in mail. An `<image>` inside an SVG never reads a file, a share or a URL: only `data:`
/// images show, never compressed SVG, and raster ones only while the pixel `budget` of the mail lasts, as the images
/// of the mail itself.
fn svg_resolvers(budget: Budget) -> usvg::Resolvers<'static> {
    let data = usvg::ImageHrefResolver::default_data_resolver();
    usvg::Resolvers {
        image_href: usvg::ImageHrefResolver {
            resolve_data: Box::new(move |mime, bytes, options, resolvers| {
                let raster = raster_pixels(&bytes);
                let allowed = !bytes.starts_with(&GZIP) && raster.is_none_or(|p| take(&budget, p));
                if allowed {
                    data(mime, bytes, options, resolvers)
                } else {
                    None
                }
            }),
            resolve_string: Box::new(|_, _, _| None),
        },
        ..usvg::Resolvers::default()
    }
}

// =========================================================================
// THE C INTERFACE OF THE SHIM
// =========================================================================

#[repr(C)]
#[derive(Clone, Copy, Debug, Default)]
struct LhRect {
    x: f32,
    y: f32,
    width: f32,
    height: f32,
}

#[repr(C)]
#[derive(Clone, Copy, Debug, Default)]
struct LhColor {
    r: u8,
    g: u8,
    b: u8,
    a: u8,
}

#[repr(C)]
#[derive(Clone, Copy, Debug, Default)]
struct LhRadii {
    top_left: [f32; 2],
    top_right: [f32; 2],
    bottom_right: [f32; 2],
    bottom_left: [f32; 2],
}

#[repr(C)]
struct LhLayer {
    border_box: LhRect,
    radius: LhRadii,
    clip_box: LhRect,
    origin_box: LhRect,
    repeat: i32,
    is_root: i32,
    text_color: LhColor,
}

#[repr(C)]
#[derive(Clone, Copy)]
struct LhBorder {
    width: f32,
    style: i32,
    color: LhColor,
}

#[repr(C)]
struct LhBorders {
    left: LhBorder,
    top: LhBorder,
    right: LhBorder,
    bottom: LhBorder,
    radius: LhRadii,
}

#[repr(C)]
struct LhFontDesc {
    family: *const c_char,
    size: f32,
    italic: i32,
    weight: i32,
    decoration: i32,
    decoration_thickness: f32,
    decoration_current_color: i32,
    decoration_color: LhColor,
    letter_spacing: f32,
}

#[repr(C)]
struct LhMetrics {
    font_size: f32,
    height: f32,
    ascent: f32,
    descent: f32,
    x_height: f32,
    ch_width: f32,
}

#[repr(C)]
struct LhStop {
    offset: f32,
    color: LhColor,
}

/// The callbacks of the container, in the order of `lh_callbacks` in the shim.
#[repr(C)]
struct Callbacks {
    create_font: unsafe extern "C" fn(*mut c_void, *const LhFontDesc, *mut LhMetrics) -> usize,
    text_width: unsafe extern "C" fn(*mut c_void, *const c_char, usize) -> f32,
    draw_text: unsafe extern "C" fn(*mut c_void, *const c_char, usize, LhColor, LhRect, i32, i32),
    draw_marker: unsafe extern "C" fn(*mut c_void, i32, LhColor, LhRect),
    load_image: unsafe extern "C" fn(*mut c_void, *const c_char),
    image_size: unsafe extern "C" fn(*mut c_void, *const c_char, *mut f32, *mut f32),
    draw_image: unsafe extern "C" fn(*mut c_void, *const LhLayer, *const c_char),
    fill: unsafe extern "C" fn(*mut c_void, *const LhLayer, LhColor),
    gradient: unsafe extern "C" fn(
        *mut c_void,
        *const LhLayer,
        i32,
        f32,
        f32,
        f32,
        f32,
        *const LhStop,
        usize,
    ),
    borders: unsafe extern "C" fn(*mut c_void, *const LhBorders, LhRect),
    push_clip: unsafe extern "C" fn(*mut c_void, LhRect, *const LhRadii),
    pop_clip: unsafe extern "C" fn(*mut c_void),
    transform_text: unsafe extern "C" fn(*mut c_void, *mut c_void, *const c_char, i32),
}

/// A litehtml document of the shim.
#[repr(C)]
struct LhDoc {
    _private: [u8; 0],
}

unsafe extern "C" {
    fn lh_create(
        html: *const c_char,
        extra_css: *const c_char,
        width: f32,
        height: f32,
        callbacks: *const Callbacks,
        ctx: *mut c_void,
    ) -> *mut LhDoc;
    fn lh_destroy(doc: *mut LhDoc);
    fn lh_render(
        doc: *mut LhDoc,
        width: f32,
        height: f32,
        budget_ms: u32,
        out_width: *mut f32,
        out_height: *mut f32,
    ) -> i32;
    fn lh_draw(doc: *mut LhDoc) -> i32;
    fn lh_href_at(doc: *mut LhDoc, x: f32, y: f32) -> *const c_char;
    fn lh_element_top(doc: *mut LhDoc, selector: *const c_char, top: *mut f32) -> i32;
    fn lh_string_assign(out: *mut c_void, bytes: *const c_char, len: usize);
}

static CALLBACKS: Callbacks = Callbacks {
    create_font: cb_create_font,
    text_width: cb_text_width,
    draw_text: cb_draw_text,
    draw_marker: cb_draw_marker,
    load_image: cb_load_image,
    image_size: cb_image_size,
    draw_image: cb_draw_image,
    fill: cb_fill,
    gradient: cb_gradient,
    borders: cb_borders,
    push_clip: cb_push_clip,
    pop_clip: cb_pop_clip,
    transform_text: cb_transform_text,
};

// =========================================================================
// THE PAGE: ONE LITEHTML DOCUMENT AND ITS CONTAINER
// =========================================================================

/// Starts the load of a remote image and gives true, or gives false when the image may not load. The bytes come back
/// through [`Page::image_arrived`].
pub(crate) type Fetch = Box<dyn Fn(&str) -> bool>;

/// One parsed litehtml document with its container. Not `Send`: it lives on the render thread.
pub(crate) struct Page {
    doc: NonNull<LhDoc>,
    host: NonNull<Host>,
}

impl Drop for Page {
    fn drop(&mut self) {
        // SAFETY: both pointers come from `Page::new` and are freed only here, the document first: its destructor
        // still calls the container.
        unsafe {
            lh_destroy(self.doc.as_ptr());
            drop(Box::from_raw(self.host.as_ptr()));
        }
    }
}

impl Page {
    /// Parses `html` with the litehtml master sheet plus `css`, for a viewport of `width` x `height` CSS px.
    /// With `direct_write`, text is measured with DirectWrite, as the Direct2D presenter draws it, and the
    /// tiles draw no text. Gives `None` when litehtml fails.
    pub(crate) fn new(
        html: &str,
        css: &str,
        width: f32,
        height: f32,
        fetch: Option<Fetch>,
        direct_write: bool,
    ) -> Option<Self> {
        let html = CString::new(html.replace('\0', "")).ok()?;
        let css = CString::new(css).ok()?;
        let host = NonNull::from(Box::leak(Box::new(Host {
            fetch,
            direct_write,
            pixels: Arc::new(AtomicU64::new(MAX_MAIL_PIXELS)),
            ..Host::default()
        })));
        // SAFETY: the strings and the callbacks outlive the call. The host stays at its address until the drop.
        let doc = unsafe {
            lh_create(
                html.as_ptr(),
                css.as_ptr(),
                width,
                height,
                &CALLBACKS,
                host.as_ptr().cast(),
            )
        };
        match NonNull::new(doc) {
            Some(doc) => Some(Self { doc, host }),
            None => {
                // SAFETY: litehtml failed, so nothing else holds the host.
                drop(unsafe { Box::from_raw(host.as_ptr()) });
                None
            }
        }
    }

    /// Lays out at `width` CSS px, with a viewport of `width` x `height` for media queries, and gives the size of
    /// the document in CSS px. Gives `None` when litehtml fails or runs past `budget`; the page must not be used
    /// after that, as its layout stopped half way.
    pub(crate) fn layout(
        &mut self,
        width: f32,
        height: f32,
        budget: std::time::Duration,
    ) -> Option<(f32, f32)> {
        let budget_ms = u32::try_from(budget.as_millis()).unwrap_or(u32::MAX);
        let (mut w, mut h) = (0.0, 0.0);
        // SAFETY: the document is alive; the callbacks reach the host through the pointer that litehtml keeps.
        let ok = unsafe { lh_render(self.doc.as_ptr(), width, height, budget_ms, &mut w, &mut h) };
        (ok != 0).then_some((w, h))
    }

    /// The raster pixels that the mail may still decode. The frames of the GIFs that the presenter plays take from it
    /// too. See [`MAX_MAIL_PIXELS`].
    pub(crate) fn budget(&self) -> Budget {
        // SAFETY: the host lives as long as the page, and only this shared reference is made here.
        unsafe { self.host.as_ref() }.pixels.clone()
    }

    /// Records what litehtml draws for the current layout.
    pub(crate) fn draw(&mut self) -> Drawing {
        // SAFETY: no reference to the host lives across the call.
        unsafe { self.host_mut().start_drawing() };
        // SAFETY: as in `layout`.
        unsafe { lh_draw(self.doc.as_ptr()) };
        // SAFETY: the call is over.
        unsafe { self.host_mut().finish_drawing() }
    }

    /// The `href` of the nearest link at (`x`, `y`) CSS px.
    pub(crate) fn href_at(&self, x: f32, y: f32) -> Option<String> {
        // SAFETY: the shim gives a string that lives as long as the document, or null.
        unsafe {
            let href = lh_href_at(self.doc.as_ptr(), x, y);
            (!href.is_null()).then(|| CStr::from_ptr(href).to_string_lossy().into_owned())
        }
    }

    /// The top in CSS px of the first element that matches a CSS `selector`.
    pub(crate) fn element_top(&self, selector: &str) -> Option<f32> {
        let selector = CString::new(selector).ok()?;
        let mut top = 0.0;
        // SAFETY: plain values; the document is alive.
        let found = unsafe { lh_element_top(self.doc.as_ptr(), selector.as_ptr(), &mut top) };
        (found != 0).then_some(top)
    }

    /// Takes the bytes of a remote image, or `None` when its load failed. The caller lays out again.
    pub(crate) fn image_arrived(&mut self, url: &str, bytes: Option<Vec<u8>>) {
        // SAFETY: no FFI call runs.
        let host = unsafe { self.host_mut() };
        let picture = bytes
            .and_then(|bytes| Picture::decode(&bytes, false, &host.pixels))
            .map(|picture| host.counted(picture));
        host.images
            .insert(url.to_owned(), picture.map(Rc::new).ok_or(()));
    }

    /// True while a remote image load that started has not come back.
    pub(crate) fn loading(&self) -> bool {
        // SAFETY: no FFI call runs.
        let host = unsafe { self.host.as_ref() };
        host.started
            .iter()
            .any(|url| !host.images.contains_key(url))
    }

    /// The fonts that litehtml asked for, for tests.
    #[cfg(test)]
    pub(crate) fn families(&self) -> Vec<String> {
        // SAFETY: no FFI call runs.
        unsafe { self.host.as_ref() }
            .fonts
            .iter()
            .map(|font| font.family.clone())
            .collect()
    }

    /// # Safety
    /// No other reference to the host may live, and no FFI call may run.
    unsafe fn host_mut(&mut self) -> &mut Host {
        // SAFETY: the caller promises it.
        unsafe { self.host.as_mut() }
    }
}

/// The state of the container: fonts, images and the drawing being recorded.
#[derive(Default)]
struct Host {
    fonts: Vec<Font>,
    /// Each image by its URL: `Ok` when it shows, `Err` when it failed or may not load. Absent while it loads.
    images: HashMap<String, Result<Rc<Picture>, ()>>,
    /// URLs whose load started.
    started: std::collections::HashSet<String>,
    fetch: Option<Fetch>,
    drawing: Drawing,
    /// The clip rectangles that are open, each already cut to the ones under it.
    clips: Vec<Rect>,
    /// The raster pixels that the mail may still decode. See [`MAX_MAIL_PIXELS`].
    pixels: Budget,
    /// The images whose animation is kept. See [`Host::counted`].
    animated: usize,
    /// True when fonts measure with DirectWrite. See [`Page::new`].
    direct_write: bool,
}

impl Host {
    fn start_drawing(&mut self) {
        for picture in self.images.values().flatten() {
            picture.forget_rasters();
        }
        self.drawing = Drawing::default();
        self.clips.clear();
    }

    fn finish_drawing(&mut self) -> Drawing {
        // A clip that litehtml left open closes at the end, so the scene stays balanced.
        for _ in self.clips.drain(..) {
            self.drawing.ops.push(Op::PopClip);
        }
        let mut drawing = std::mem::take(&mut self.drawing);
        drawing.faces = self
            .fonts
            .iter()
            .map(|font| Face {
                family: font.family.clone(),
                size: font.size,
                weight: font.weight,
                italic: font.italic,
                letter_spacing: font.letter_spacing,
            })
            .collect();
        drawing
    }

    /// The visible part of `rect` under the open clips.
    fn visible(&self, rect: Rect) -> Rect {
        self.clips.last().map_or(rect, |clip| rect.intersect(*clip))
    }

    /// Adds an op that paints `area`, and grows the ink box with what of it shows.
    fn paint(&mut self, op: Op, area: Rect) {
        let shown = self.visible(area);
        if shown.width() <= 0.0 || shown.height() <= 0.0 {
            return;
        }
        self.drawing.ink = self.drawing.ink.union(shown);
        self.drawing.ops.push(op);
    }

    /// Starts the load of an image once.
    fn load(&mut self, src: &str) {
        if self.images.contains_key(src) || self.started.contains(src) {
            return;
        }
        let scheme = src
            .split_once(':')
            .map(|(s, _)| s.trim().to_ascii_lowercase());
        match scheme.as_deref() {
            Some("data") => {
                let picture = data_url::DataUrl::process(src)
                    .ok()
                    .and_then(|data| data.decode_to_vec().ok())
                    .and_then(|(bytes, _)| {
                        Picture::decode(&bytes, src.ends_with(INLINE_SVG), &self.pixels)
                    })
                    .map(|picture| self.counted(picture));
                self.images
                    .insert(src.to_owned(), picture.map(Rc::new).ok_or(()));
            }
            Some("http" | "https") if self.fetch.as_ref().is_some_and(|fetch| fetch(src)) => {
                self.started.insert(src.to_owned());
            }
            // `cid:` became data URLs in `prepare`. `file:` and all others never load.
            _ => {
                self.images.insert(src.to_owned(), Err(()));
            }
        }
    }

    /// Keeps the animation of at most [`MAX_ANIMATED`] images of the mail. Later ones show their first frame.
    fn counted(&mut self, picture: Picture) -> Picture {
        match picture {
            Picture::Raster(data, Some(_)) if self.animated >= MAX_ANIMATED => {
                Picture::Raster(data, None)
            }
            Picture::Raster(data, Some(animation)) => {
                self.animated += 1;
                Picture::Raster(data, Some(animation))
            }
            other => other,
        }
    }

    fn picture(&self, src: &str) -> Option<Rc<Picture>> {
        self.images.get(src).and_then(|p| p.as_ref().ok()).cloned()
    }
}

// =========================================================================
// THE DRAWING
// =========================================================================

/// What litehtml drew for one layout, in CSS px.
#[derive(Default)]
pub(crate) struct Drawing {
    pub(crate) ops: Vec<Op>,
    pub(crate) runs: Vec<TextRun>,
    /// The opaque fills in paint order, cut to their clips: the root background covers everything.
    pub(crate) fills: Vec<(Rect, Color)>,
    /// The box of all the ink that shows, without the root background.
    pub(crate) ink: Rect,
    /// True when the app plays the animated images over the tiles. The tiles then leave them out, so no still
    /// frame shows through their clear pixels. See [`Drawing::animated_images`].
    pub(crate) animate: bool,
    /// The fonts of the text runs, by [`TextRun::font`], for the Direct2D scene.
    pub(crate) faces: Vec<Face>,
}

/// A font that litehtml asked for, as DirectWrite draws it.
pub(crate) struct Face {
    pub(crate) family: String,
    pub(crate) size: f32,
    pub(crate) weight: f32,
    pub(crate) italic: bool,
    pub(crate) letter_spacing: f32,
}

/// An animated image that the app plays over the tiles, in CSS px.
pub(crate) struct Animated {
    /// Names the bytes for [`Drawing::animation_bytes`].
    pub(crate) key: String,
    /// The box that the image fills.
    pub(crate) rect: Rect,
    /// The part of `rect` that shows under its clips.
    pub(crate) visible: Rect,
}

/// One paint step of a drawing.
pub(crate) enum Op {
    PushClip(RoundedRect),
    PopClip,
    /// A background color. The root background covers the whole canvas.
    Fill {
        shape: RoundedRect,
        clip: Rect,
        color: Color,
        root: bool,
        /// The text color of the element that paints it, which its dark color pairs with.
        text: Color,
        /// True to keep `color` in dark mode: the gray of a blocked image.
        fixed: bool,
    },
    Gradient {
        shape: RoundedRect,
        clip: Rect,
        gradient: Gradient,
        brush: Affine,
        /// For the Direct2D scene: 0 linear or 1 radial, its geometry as litehtml gave it, and the stops.
        kind: i32,
        geometry: [f32; 4],
        stops: Vec<(f32, Color)>,
    },
    Image {
        shape: RoundedRect,
        clip: Rect,
        origin: Rect,
        repeat: i32,
        picture: Rc<Picture>,
    },
    Border(Border),
    /// A list bullet: 1 circle, 2 disc, 3 square.
    Marker {
        kind: i32,
        color: Color,
        rect: Rect,
    },
    /// The text run at this index of [`Drawing::runs`].
    Text(usize),
}

/// One piece of text that litehtml drew: a word or a space.
pub(crate) struct TextRun {
    /// The box of the text, as litehtml placed it.
    pub(crate) rect: Rect,
    pub(crate) baseline: f64,
    pub(crate) text: String,
    /// The index of the text element in document order, or -1 for generated text such as list numbers.
    pub(crate) index: i32,
    /// The index of the block, or line after a `<br>`, that the text is in.
    pub(crate) block: i32,
    pub(crate) color: Color,
    /// The index of the font in [`Drawing::faces`].
    pub(crate) font: usize,
    pub(crate) shaped: Rc<Shaped>,
    /// The decoration lines as (top below the baseline, thickness), and their color.
    pub(crate) lines: Vec<(f64, f64)>,
    pub(crate) line_color: Color,
}

impl TextRun {
    /// The x of the edge before byte `offset` of the text, in CSS px.
    pub(crate) fn x_at(&self, offset: usize) -> f64 {
        let edges = &self.shaped.edges;
        let at = edges.partition_point(|&(byte, _)| byte < offset);
        let x = edges.get(at).or(edges.last()).map_or(0.0, |&(_, x)| x);
        self.rect.x0 + f64::from(x)
    }

    /// The byte offset of the cluster edge nearest to `x` CSS px.
    pub(crate) fn offset_at(&self, x: f64) -> usize {
        let x = (x - self.rect.x0) as f32;
        self.shaped
            .edges
            .iter()
            .min_by(|a, b| (a.1 - x).abs().total_cmp(&(b.1 - x).abs()))
            .map_or(0, |&(byte, _)| byte.min(self.text.len()))
    }
}

/// A CSS border box with its four sides.
pub(crate) struct Border {
    rect: Rect,
    /// Left, top, right, bottom.
    widths: [f64; 4],
    colors: [Color; 4],
    radii: RoundedRectRadii,
}

/// The most animated images of one mail that the app plays. Others show their first frame.
pub(crate) const MAX_ANIMATED: usize = 20;

/// A decoded image.
pub(crate) enum Picture {
    /// A raster image, with the bytes of an animated GIF for the app to play, or `None`.
    Raster(ImageData, Option<Box<Animation>>),
    /// An SVG image. `inline` is true for inline `<svg>` of the mail, which dark mode maps.
    ///
    /// Tiles paint it from a raster at the size that it shows, made at the first tile and kept until the next
    /// layout: anyrender_svg would decode the images inside the SVG again on every tile. `rasters` holds at most
    /// two, for a toggle of dark colors.
    Svg {
        tree: Box<usvg::Tree>,
        inline: bool,
        rasters: RefCell<Vec<(RasterKey, ImageData)>>,
    },
}

/// The size in device pixels, and the dark colors, of a raster of an SVG.
type RasterKey = (u32, u32, bool);

/// The encoded bytes of an animated GIF, which the app plays as they are.
pub(crate) struct Animation {
    key: String,
    bytes: Vec<u8>,
}

/// Largest GIF that the app plays, as the app's own image limit. A larger one shows its first frame.
const MAX_ANIMATION_BYTES: usize = 20 << 20;

/// Most frames of a GIF that the app plays. One with more shows its first frame.
const MAX_ANIMATION_FRAMES: usize = 1000;

/// True for a GIF with 2 to [`MAX_ANIMATION_FRAMES`] frames, of at most [`MAX_ANIMATION_BYTES`]. Animated PNG and
/// WebP show their first frame: the image control of the app plays only GIF.
fn animated_gif(bytes: &[u8]) -> bool {
    use image::AnimationDecoder;
    bytes.starts_with(b"GIF8")
        && bytes.len() <= MAX_ANIMATION_BYTES
        && gif_frames(bytes).is_some_and(|n| (2..=MAX_ANIMATION_FRAMES).contains(&n))
        && image::codecs::gif::GifDecoder::new(std::io::Cursor::new(bytes))
            .is_ok_and(|decoder| decoder.into_frames().take(2).filter(Result::is_ok).count() == 2)
}

/// Counts the frames of a GIF from its blocks, without decoding: the image descriptors up to the trailer, stopping
/// past [`MAX_ANIMATION_FRAMES`]. `None` for an unknown block.
fn gif_frames(bytes: &[u8]) -> Option<usize> {
    // The blocks of size-prefixed data that follow an extension or the image data, up to the 0 block.
    let skip_blocks = |mut at: usize| -> Option<usize> {
        loop {
            let size = usize::from(*bytes.get(at)?);
            at += 1 + size;
            if size == 0 {
                return Some(at);
            }
        }
    };
    // A color table follows its flags byte when bit 7 is set: 3 × 2^(n+1) bytes.
    let table = |flags: u8| {
        if flags & 0x80 != 0 {
            3 << ((flags & 7) + 1)
        } else {
            0
        }
    };
    let mut at = 13 + table(*bytes.get(10)?);
    let mut frames = 0;
    // A GIF cut short, or with no trailer, has the frames counted so far.
    loop {
        match bytes.get(at) {
            None | Some(0x3B) => return Some(frames),
            Some(0x21) => at = skip_blocks(at + 2).unwrap_or(usize::MAX),
            Some(0x2C) => {
                frames += 1;
                if frames > MAX_ANIMATION_FRAMES {
                    return Some(frames);
                }
                let local = table(*bytes.get(at + 9)?);
                at = skip_blocks(at + 10 + local + 1).unwrap_or(usize::MAX);
            }
            Some(_) => return None,
        }
    }
}

/// A key for the bytes of an image: the same bytes give the same key in one run.
fn key_of(bytes: &[u8]) -> u64 {
    use std::hash::{Hash, Hasher};
    let mut hasher = std::collections::hash_map::DefaultHasher::new();
    bytes.hash(&mut hasher);
    hasher.finish()
}

impl Picture {
    /// Decodes PNG, JPEG, GIF, WebP or SVG bytes. A raster image takes its pixels from `budget`, the pixels that the
    /// mail may still decode, and does not show past it. Compressed SVG (svgz) never shows: it could unpack without
    /// limit.
    fn decode(bytes: &[u8], inline: bool, budget: &Budget) -> Option<Self> {
        if bytes.starts_with(&GZIP) {
            return None;
        }
        let head = String::from_utf8_lossy(&bytes[..bytes.len().min(512)]).to_ascii_lowercase();
        if head.contains("<svg") || head.trim_start().starts_with("<?xml") {
            let tree = usvg::Tree::from_data(
                bytes,
                &usvg::Options::default(),
                &svg_resolvers(budget.clone()),
            )
            .ok()?;
            return Some(Self::Svg {
                tree: Box::new(tree),
                inline,
                rasters: RefCell::default(),
            });
        }
        raster_pixels(bytes).filter(|p| take(budget, *p))?;
        let image = image::load_from_memory(bytes).ok()?.into_rgba8();
        let (width, height) = image.dimensions();
        let animation = animated_gif(bytes).then(|| {
            Box::new(Animation {
                key: format!("{:016x}", key_of(bytes)),
                bytes: bytes.to_vec(),
            })
        });
        Some(Self::Raster(
            ImageData {
                data: Blob::from(image.into_raw()),
                format: ImageFormat::Rgba8,
                alpha_type: ImageAlphaType::Alpha,
                width,
                height,
            },
            animation,
        ))
    }

    /// The animation of an animated GIF, or `None`.
    fn animation(&self) -> Option<&Animation> {
        match self {
            Self::Raster(_, animation) => animation.as_deref(),
            Self::Svg { .. } => None,
        }
    }

    /// The pixels to paint at `width` x `height` device pixels, with `dark` colors: the raster image itself, or a
    /// raster of the SVG at that size, made once per layout.
    fn raster(&self, width: f64, height: f64, dark: bool) -> ImageData {
        let (tree, inline, rasters) = match self {
            Self::Raster(data, _) => return data.clone(),
            Self::Svg {
                tree,
                inline,
                rasters,
            } => (tree, *inline, rasters),
        };
        let dark = dark && inline;
        // Scaled down to `MAX_SVG_RASTER` pixels, never below 1 x 1.
        let shrink = (MAX_SVG_RASTER as f64 / (width * height).max(1.0))
            .sqrt()
            .min(1.0);
        let side = |length: f64| (length * shrink).round().clamp(1.0, f64::from(u16::MAX)) as u32;
        let key = (side(width), side(height), dark);
        if let Some((_, data)) = rasters.borrow().iter().find(|(k, _)| *k == key) {
            return data.clone();
        }
        let data = rasterize(tree, key.0, key.1, dark);
        let mut rasters = rasters.borrow_mut();
        if rasters.len() >= 2 {
            rasters.remove(0);
        }
        rasters.push((key, data.clone()));
        data
    }

    /// Drops the rasters of an SVG: the next layout may show it at another size.
    fn forget_rasters(&self) {
        if let Self::Svg { rasters, .. } = self {
            rasters.borrow_mut().clear();
        }
    }

    /// The natural size in CSS px.
    fn size(&self) -> (f32, f32) {
        match self {
            Self::Raster(data, _) => (data.width as f32, data.height as f32),
            Self::Svg { tree, .. } => (tree.size().width(), tree.size().height()),
        }
    }
}

// =========================================================================
// CALLBACKS FROM LITEHTML
// =========================================================================

/// Runs a callback body. A panic must not cross into C++: it gives the default value.
fn guard<R: Default>(ctx: *mut c_void, f: impl FnOnce(&mut Host) -> R) -> R {
    catch_unwind(AssertUnwindSafe(|| {
        // SAFETY: `ctx` is the host that `Page::new` gave litehtml. Only this callback uses it during the call.
        let host = unsafe { &mut *ctx.cast::<Host>() };
        f(host)
    }))
    .unwrap_or_default()
}

/// A C string from litehtml as UTF-8.
///
/// # Safety
/// `text` is null or a valid C string.
unsafe fn str_of<'a>(text: *const c_char) -> std::borrow::Cow<'a, str> {
    if text.is_null() {
        return "".into();
    }
    // SAFETY: the caller promises it.
    unsafe { CStr::from_ptr(text) }.to_string_lossy()
}

fn rect(r: LhRect) -> Rect {
    Rect::new(
        f64::from(r.x),
        f64::from(r.y),
        f64::from(r.x + r.width.max(0.0)),
        f64::from(r.y + r.height.max(0.0)),
    )
}

fn color(c: LhColor) -> Color {
    Color::from_rgba8(c.r, c.g, c.b, c.a)
}

/// Circular radii from the elliptical ones of litehtml: each corner takes the mean of its two radii.
// ponytail: kurbo rounded rects are circular per corner. Elliptical corners (`border-radius: 50% / 10%`) come out
// circular; use a BezPath with arcs if mail needs them.
fn radii(r: &LhRadii) -> RoundedRectRadii {
    let mean = |[x, y]: [f32; 2]| f64::from((x + y) / 2.0).max(0.0);
    RoundedRectRadii::new(
        mean(r.top_left),
        mean(r.top_right),
        mean(r.bottom_right),
        mean(r.bottom_left),
    )
}

/// # Safety
/// `layer` points to a valid layer.
unsafe fn layer_shape<'a>(layer: *const LhLayer) -> (RoundedRect, Rect, &'a LhLayer) {
    // SAFETY: the caller promises it; the layer outlives the callback, and the reference does not leave it.
    let layer = unsafe { &*layer };
    let shape = RoundedRect::from_rect(rect(layer.border_box), radii(&layer.radius));
    (shape, rect(layer.clip_box), layer)
}

unsafe extern "C" fn cb_create_font(
    ctx: *mut c_void,
    desc: *const LhFontDesc,
    out: *mut LhMetrics,
) -> usize {
    guard(ctx, |host| {
        // SAFETY: litehtml passes valid pointers for the call.
        let (desc, out) = unsafe { (&*desc, &mut *out) };
        // SAFETY: the family is a C string of litehtml.
        let family = unsafe { str_of(desc.family) };
        let mut font = Font::new(
            &family,
            desc.size,
            desc.weight,
            desc.italic != 0,
            host.direct_write,
        );
        font.letter_spacing = desc.letter_spacing;
        font.decoration = desc.decoration;
        font.decoration_thickness = desc.decoration_thickness.max(0.0);
        font.decoration_color =
            (desc.decoration_current_color == 0).then(|| color(desc.decoration_color));
        let m = font.metrics;
        *out = LhMetrics {
            font_size: font.size,
            height: m.ascent + m.descent,
            ascent: m.ascent,
            descent: m.descent,
            x_height: m.x_height,
            ch_width: m.ch_width,
        };
        host.fonts.push(font);
        host.fonts.len()
    })
}

unsafe extern "C" fn cb_text_width(ctx: *mut c_void, text: *const c_char, font: usize) -> f32 {
    guard(ctx, |host| {
        // SAFETY: litehtml passes a C string.
        let text = unsafe { str_of(text) };
        let Some(font) = font.checked_sub(1).and_then(|i| host.fonts.get_mut(i)) else {
            return 0.0;
        };
        font.shape(&text).width
    })
}

unsafe extern "C" fn cb_draw_text(
    ctx: *mut c_void,
    text: *const c_char,
    font: usize,
    c: LhColor,
    pos: LhRect,
    index: i32,
    block: i32,
) {
    guard(ctx, |host| {
        // SAFETY: litehtml passes a C string.
        let text = unsafe { str_of(text) }.into_owned();
        if text.is_empty() {
            return;
        }
        let font_index = font.wrapping_sub(1);
        let Some(font) = host.fonts.get_mut(font_index) else {
            return;
        };
        let shaped = font.shape(&text);
        let m = font.metrics;
        let area = rect(pos);
        let baseline = area.y0 + f64::from(m.ascent);
        let thickness = |own: f32| {
            f64::from(if font.decoration_thickness > 0.0 {
                font.decoration_thickness
            } else {
                own
            })
        };
        let mut lines = Vec::new();
        if font.decoration & UNDERLINE != 0 {
            lines.push((f64::from(m.underline.0), thickness(m.underline.1)));
        }
        if font.decoration & LINE_THROUGH != 0 {
            lines.push((f64::from(m.strike.0), thickness(m.strike.1)));
        }
        if font.decoration & OVERLINE != 0 {
            lines.push((-f64::from(m.ascent), thickness(m.underline.1)));
        }
        let color = color(c);
        let line_color = font.decoration_color.unwrap_or(color);
        let run = TextRun {
            rect: area,
            baseline,
            text,
            index,
            block,
            color,
            font: font_index,
            shaped,
            lines,
            line_color,
        };
        // Text that a clip hides whole, such as a hidden preheader, is neither painted nor selectable.
        let shown = host.visible(area);
        if shown.width() <= 0.0 || shown.height() <= 0.0 {
            return;
        }
        host.drawing.runs.push(run);
        let at = host.drawing.runs.len() - 1;
        host.paint(Op::Text(at), area);
    });
}

unsafe extern "C" fn cb_draw_marker(ctx: *mut c_void, kind: i32, c: LhColor, pos: LhRect) {
    guard(ctx, |host| {
        let area = rect(pos);
        host.paint(
            Op::Marker {
                kind,
                color: color(c),
                rect: area,
            },
            area,
        );
    });
}

unsafe extern "C" fn cb_load_image(ctx: *mut c_void, src: *const c_char) {
    guard(ctx, |host| {
        // SAFETY: litehtml passes a C string.
        let src = unsafe { str_of(src) };
        host.load(&src);
    });
}

unsafe extern "C" fn cb_image_size(
    ctx: *mut c_void,
    src: *const c_char,
    width: *mut f32,
    height: *mut f32,
) {
    let (w, h) = guard(ctx, |host| {
        // SAFETY: litehtml passes a C string.
        let src = unsafe { str_of(src) };
        if let Some((w, h, _)) = blocked(&src) {
            return (w, h);
        }
        host.load(&src);
        host.picture(&src).map_or((0.0, 0.0), |p| p.size())
    });
    // SAFETY: litehtml passes valid out pointers.
    unsafe {
        *width = w;
        *height = h;
    }
}

unsafe extern "C" fn cb_draw_image(ctx: *mut c_void, layer: *const LhLayer, url: *const c_char) {
    guard(ctx, |host| {
        // SAFETY: litehtml passes a valid layer and a C string.
        let ((shape, clip, layer), url) = unsafe { (layer_shape(layer), str_of(url)) };
        if let Some((_, _, visible)) = blocked(&url) {
            if visible {
                let area = shape.rect().intersect(clip);
                let fill = Op::Fill {
                    shape,
                    clip,
                    color: BLOCKED_GRAY,
                    root: false,
                    text: color(layer.text_color),
                    fixed: true,
                };
                host.paint(fill, area);
            }
            return;
        }
        let Some(picture) = host.picture(&url) else {
            return;
        };
        let origin = rect(layer.origin_box);
        if origin.width() <= 0.0 || origin.height() <= 0.0 {
            return;
        }
        let area = shape.rect().intersect(clip);
        host.paint(
            Op::Image {
                shape,
                clip,
                origin,
                repeat: layer.repeat,
                picture,
            },
            area,
        );
    });
}

unsafe extern "C" fn cb_fill(ctx: *mut c_void, layer: *const LhLayer, c: LhColor) {
    guard(ctx, |host| {
        if c.a == 0 {
            return;
        }
        // SAFETY: litehtml passes a valid layer.
        let (shape, clip, layer) = unsafe { layer_shape(layer) };
        let root = layer.is_root != 0;
        let color = color(c);
        let text = self::color(layer.text_color);
        if root {
            if c.a == 255 {
                let all = Rect::new(
                    f64::MIN / 4.0,
                    f64::MIN / 4.0,
                    f64::MAX / 4.0,
                    f64::MAX / 4.0,
                );
                host.drawing.fills.push((all, color));
            }
            host.drawing.ops.push(Op::Fill {
                shape,
                clip,
                color,
                root,
                text,
                fixed: false,
            });
            return;
        }
        let area = shape.rect().intersect(clip);
        let shown = host.visible(area);
        if c.a == 255 && shown.width() > 0.0 && shown.height() > 0.0 {
            host.drawing.fills.push((shown, color));
        }
        host.paint(
            Op::Fill {
                shape,
                clip,
                color,
                root,
                text,
                fixed: false,
            },
            area,
        );
    });
}

unsafe extern "C" fn cb_gradient(
    ctx: *mut c_void,
    layer: *const LhLayer,
    kind: i32,
    x0: f32,
    y0: f32,
    x1: f32,
    y1: f32,
    stops: *const LhStop,
    count: usize,
) {
    guard(ctx, |host| {
        // SAFETY: litehtml passes a valid layer and `count` stops.
        let ((shape, clip, _), stops) = unsafe {
            (
                layer_shape(layer),
                if stops.is_null() {
                    &[][..]
                } else {
                    std::slice::from_raw_parts(stops, count)
                },
            )
        };
        let stop_list: Vec<(f32, Color)> =
            stops.iter().map(|s| (s.offset, color(s.color))).collect();
        let stops: Vec<ColorStop> = stops
            .iter()
            .map(|s| ColorStop {
                offset: s.offset,
                color: DynamicColor::from_alpha_color(color(s.color)),
            })
            .collect();
        let (gradient, brush) = if kind == 0 {
            let gradient = Gradient::new_linear(
                Point::new(f64::from(x0), f64::from(y0)),
                Point::new(f64::from(x1), f64::from(y1)),
            );
            (gradient, Affine::IDENTITY)
        } else {
            // A unit circle, stretched to the radii of the ellipse.
            let gradient = Gradient::new_radial(Point::ORIGIN, 1.0);
            let brush = Affine::translate((f64::from(x0), f64::from(y0)))
                * Affine::scale_non_uniform(f64::from(x1.max(0.01)), f64::from(y1.max(0.01)));
            (gradient, brush)
        };
        let gradient = gradient.with_stops(stops.as_slice());
        let area = shape.rect().intersect(clip);
        host.paint(
            Op::Gradient {
                shape,
                clip,
                gradient,
                brush,
                kind,
                geometry: [x0, y0, x1, y1],
                stops: stop_list,
            },
            area,
        );
    });
}

unsafe extern "C" fn cb_borders(ctx: *mut c_void, borders: *const LhBorders, pos: LhRect) {
    guard(ctx, |host| {
        // SAFETY: litehtml passes valid borders.
        let b = unsafe { &*borders };
        // Styles: 0 none and 1 hidden draw nothing.
        let side = |s: &LhBorder| {
            if s.style > 1 && s.width > 0.0 && s.color.a > 0 {
                (f64::from(s.width), color(s.color))
            } else {
                (0.0, Color::TRANSPARENT)
            }
        };
        let sides = [side(&b.left), side(&b.top), side(&b.right), side(&b.bottom)];
        if sides.iter().all(|(w, _)| *w <= 0.0) {
            return;
        }
        let area = rect(pos);
        host.paint(
            Op::Border(Border {
                rect: area,
                widths: sides.map(|(w, _)| w),
                colors: sides.map(|(_, c)| c),
                radii: radii(&b.radius),
            }),
            area,
        );
    });
}

unsafe extern "C" fn cb_push_clip(ctx: *mut c_void, pos: LhRect, r: *const LhRadii) {
    guard(ctx, |host| {
        // SAFETY: litehtml passes valid radii.
        let r = unsafe { &*r };
        let area = rect(pos);
        let open = host.visible(area);
        host.clips.push(open);
        host.drawing
            .ops
            .push(Op::PushClip(RoundedRect::from_rect(area, radii(r))));
    });
}

unsafe extern "C" fn cb_pop_clip(ctx: *mut c_void) {
    guard(ctx, |host| {
        if host.clips.pop().is_some() {
            host.drawing.ops.push(Op::PopClip);
        }
    });
}

unsafe extern "C" fn cb_transform_text(
    ctx: *mut c_void,
    out: *mut c_void,
    text: *const c_char,
    mode: i32,
) {
    let result = guard(ctx, |_| {
        // SAFETY: litehtml passes a C string.
        super::text::transform(&unsafe { str_of(text) }, mode)
    });
    // SAFETY: `out` is the std::string that the shim passed.
    unsafe { lh_string_assign(out, result.as_ptr().cast(), result.len()) };
}

// =========================================================================
// PAINT
// =========================================================================

impl Drawing {
    /// True for an image that the app plays: an animated GIF that shows once in its box, as `<img>` does.
    fn plays(repeat: i32, picture: &Picture) -> bool {
        // litehtml: 3 is no-repeat.
        repeat == 3 && picture.animation().is_some()
    }

    /// The animated images that the drawing shows, in paint order, with the part of each that its clips let show
    ///. Images that do not show at all are left out.
    pub(crate) fn animated_images(&self) -> Vec<Animated> {
        let mut clips: Vec<Rect> = Vec::new();
        let mut found = Vec::new();
        // The first MAX_ANIMATED placements play, seen or not, as `paint` counts them; later ones draw in the tiles.
        let mut placed = 0;
        for op in &self.ops {
            match op {
                Op::PushClip(shape) => {
                    let rect = clips
                        .last()
                        .map_or(shape.rect(), |open| shape.rect().intersect(*open));
                    clips.push(rect);
                }
                Op::PopClip => {
                    clips.pop();
                }
                Op::Image {
                    shape,
                    clip,
                    origin,
                    repeat,
                    picture,
                } if Self::plays(*repeat, picture) => {
                    placed += 1;
                    if placed > MAX_ANIMATED {
                        continue;
                    }
                    let mut visible = origin.intersect(shape.rect()).intersect(*clip);
                    if let Some(open) = clips.last() {
                        visible = visible.intersect(*open);
                    }
                    if visible.width() > 0.0 && visible.height() > 0.0 {
                        found.push(Animated {
                            key: picture
                                .animation()
                                .map(|a| a.key.clone())
                                .unwrap_or_default(),
                            rect: *origin,
                            visible,
                        });
                    }
                }
                _ => {}
            }
        }
        found
    }

    /// The encoded bytes of the animated image named `key`, from the images that the drawing shows.
    pub(crate) fn animation_bytes(&self, key: &str) -> Option<Vec<u8>> {
        self.ops.iter().find_map(|op| match op {
            Op::Image { picture, .. } => picture
                .animation()
                .filter(|animation| animation.key == key)
                .map(|animation| animation.bytes.clone()),
            _ => None,
        })
    }

    /// The PNG bytes of the topmost image that shows at `at` (CSS px), for Copy image and Save image: a
    /// raster image at its own size, an SVG at the size that it shows. `None` over no image.
    // ponytail: CSS background images count as images too; the shim does not tell `<img>` apart. Split the callback
    // if the menu shows on backgrounds where it should not.
    pub(crate) fn image_png(&self, at: Point) -> Option<Vec<u8>> {
        let (shape, picture) = self.ops.iter().rev().find_map(|op| match op {
            Op::Image {
                shape,
                clip,
                picture,
                ..
            } if clip.contains(at) && shape.rect().contains(at) => Some((shape, picture)),
            _ => None,
        })?;
        let data = picture.raster(shape.width().max(1.0), shape.height().max(1.0), false);
        let mut rgba = data.data.data().to_vec();
        if data.alpha_type == ImageAlphaType::AlphaPremultiplied {
            for px in rgba.as_chunks_mut::<4>().0 {
                let alpha = u16::from(px[3]);
                if alpha > 0 && alpha < 255 {
                    for c in &mut px[..3] {
                        *c = (u16::from(*c) * 255 / alpha).min(255) as u8;
                    }
                }
            }
        }
        let mut png = std::io::Cursor::new(Vec::new());
        image::RgbaImage::from_raw(data.width, data.height, rgba)?
            .write_to(&mut png, image::ImageFormat::Png)
            .ok()?;
        Some(png.into_inner())
    }

    /// Paints the device rows `top..top + height` at `scale` device px per CSS px, `width` device px wide.
    ///
    /// With `dark`, text and markers go through [`dark::text`] and backgrounds through [`dark::background`], paired with
    /// the text color of their element. Borders, gradients and images keep their colors. Inline SVG takes the text rule.
    pub(crate) fn paint<S: PaintScene>(
        &self,
        scene: &mut S,
        scale: f64,
        top: f64,
        width: f64,
        height: f64,
        dark: bool,
    ) {
        let t = Affine::translate((0.0, -top)) * Affine::scale(scale);
        let view = Rect::new(0.0, top / scale, width / scale, (top + height) / scale);
        // Spark's dark mode: text that does not read on the reference gets light, and a background that does not read
        // under its element's new text color gets dark. Borders, gradients and images keep their colors.
        let back = |c: Color, text: Color| {
            if dark {
                dark::background(c, dark::text(text))
            } else {
                c
            }
        };
        let ink = |c: Color| if dark { dark::text(c) } else { c };
        // Placements past MAX_ANIMATED draw here, as in `animated_images`.
        let mut placed = 0;
        for op in &self.ops {
            match op {
                Op::PushClip(shape) => scene.push_clip_layer(Fill::NonZero, t, shape),
                Op::PopClip => scene.pop_layer(),
                Op::Fill {
                    root: true,
                    color,
                    text,
                    ..
                } => {
                    let tile = Rect::new(0.0, 0.0, width, height);
                    scene.fill(
                        Fill::NonZero,
                        Affine::IDENTITY,
                        back(*color, *text),
                        None,
                        &tile,
                        AntiAliasing::Enabled,
                    );
                }
                Op::Fill {
                    shape,
                    clip,
                    color,
                    text,
                    fixed,
                    ..
                } => {
                    if overlaps(shape.rect(), view) {
                        let shape = &snap_to_pixels(shape, scale);
                        let color = if *fixed { *color } else { back(*color, *text) };
                        clipped(scene, t, shape, snap_rect(*clip, scale), |scene| {
                            scene.fill(Fill::NonZero, t, color, None, shape, AntiAliasing::Enabled);
                        });
                    }
                }
                Op::Gradient {
                    shape,
                    clip,
                    gradient,
                    brush,
                    ..
                } => {
                    if overlaps(shape.rect(), view) {
                        clipped(scene, t, shape, *clip, |scene| {
                            scene.fill(
                                Fill::NonZero,
                                t,
                                gradient,
                                Some(*brush),
                                shape,
                                AntiAliasing::Enabled,
                            );
                        });
                    }
                }
                Op::Image {
                    shape,
                    clip,
                    origin,
                    repeat,
                    picture,
                } => {
                    let area = shape.rect().intersect(*clip);
                    let played = self.animate && Self::plays(*repeat, picture) && {
                        placed += 1;
                        placed <= MAX_ANIMATED
                    };
                    if !played && overlaps(area, view) {
                        clipped(scene, t, shape, *clip, |scene| {
                            paint_image(
                                scene,
                                scale,
                                t,
                                picture,
                                *origin,
                                *repeat,
                                area.intersect(view),
                                dark,
                            );
                        });
                    }
                }
                Op::Border(border) => {
                    if overlaps(border.rect, view) {
                        paint_border(scene, t, border, |c| c);
                    }
                }
                Op::Marker { kind, color, rect } => {
                    if overlaps(*rect, view) {
                        let color = ink(*color);
                        let ellipse = Ellipse::from_rect(*rect);
                        match kind {
                            1 => scene.stroke(
                                &Stroke::new(1.0),
                                t,
                                color,
                                None,
                                &ellipse,
                                AntiAliasing::Enabled,
                            ),
                            3 => scene.fill(
                                Fill::NonZero,
                                t,
                                color,
                                None,
                                rect,
                                AntiAliasing::Enabled,
                            ),
                            _ => scene.fill(
                                Fill::NonZero,
                                t,
                                color,
                                None,
                                &ellipse,
                                AntiAliasing::Enabled,
                            ),
                        }
                    }
                }
                Op::Text(at) => {
                    let run = &self.runs[*at];
                    if overlaps(run.rect, view) {
                        paint_text(scene, scale, top, run, ink(run.color), ink(run.line_color));
                    }
                }
            }
        }
    }
}

/// True when two boxes share some area, or touch.
fn overlaps(a: Rect, b: Rect) -> bool {
    a.x0 <= b.x1 && b.x0 <= a.x1 && a.y0 <= b.y1 && b.y0 <= a.y1
}

/// Runs `f` inside the clip of a background: its rounded border box and its clip box.
/// `shape` with its edges moved to the nearest device pixel at `scale` device px per CSS px.
///
/// Browsers snap background boxes this way, so two boxes that meet inside a pixel each cover it whole. Painted at
/// their exact edges, each would cover only part of that pixel and the page under it would show through as a thin
/// lighter line between same-color table cells.
pub(crate) fn snap_to_pixels(shape: &RoundedRect, scale: f64) -> RoundedRect {
    RoundedRect::from_rect(snap_rect(shape.rect(), scale), shape.radii())
}

/// `r` with its edges moved to the nearest device pixel, as [`snap_to_pixels`]: the clip of a snapped box snaps
/// with it, or it would cut the box back to the part pixel.
pub(crate) fn snap_rect(r: Rect, scale: f64) -> Rect {
    let snap = |v: f64| (v * scale).round() / scale;
    Rect::new(snap(r.x0), snap(r.y0), snap(r.x1), snap(r.y1))
}

fn clipped<S: PaintScene>(
    scene: &mut S,
    t: Affine,
    shape: &RoundedRect,
    clip: Rect,
    f: impl FnOnce(&mut S),
) {
    let rounded = shape.radii() != RoundedRectRadii::from_single_radius(0.0);
    let cut = !clip.contains_rect(shape.rect());
    if rounded {
        scene.push_clip_layer(Fill::NonZero, t, shape);
    }
    if cut {
        scene.push_clip_layer(Fill::NonZero, t, &clip);
    }
    f(scene);
    if cut {
        scene.pop_layer();
    }
    if rounded {
        scene.pop_layer();
    }
}

/// Paints an image into `origin`, repeated as the background asks, within `area` (the part that shows).
#[allow(clippy::too_many_arguments)]
fn paint_image<S: PaintScene>(
    scene: &mut S,
    scale: f64,
    t: Affine,
    picture: &Picture,
    origin: Rect,
    repeat: i32,
    area: Rect,
    dark: bool,
) {
    // litehtml: 0 repeat, 1 repeat-x, 2 repeat-y, 3 no-repeat.
    let (along_x, along_y) = match repeat {
        0 => (true, true),
        1 => (true, false),
        2 => (false, true),
        _ => (false, false),
    };
    let (w, h) = (origin.width(), origin.height());
    let data = picture.raster(w * scale, h * scale, dark);

    // The image repeats in its brush: one fill over the part that shows.
    let extend = |along: bool| if along { Extend::Repeat } else { Extend::Pad };
    let place = Affine::translate(origin.origin().to_vec2())
        * Affine::scale_non_uniform(w / f64::from(data.width), h / f64::from(data.height));
    let brush = ImageBrush::new(data)
        .with_x_extend(extend(along_x))
        .with_y_extend(extend(along_y));
    let shape = Rect::new(
        if along_x { area.x0 } else { origin.x0 },
        if along_y { area.y0 } else { origin.y0 },
        if along_x { area.x1 } else { origin.x1 },
        if along_y { area.y1 } else { origin.y1 },
    )
    .intersect(area);
    if shape.width() > 0.0 && shape.height() > 0.0 {
        scene.fill(
            Fill::NonZero,
            t,
            brush.as_ref(),
            Some(place),
            &shape,
            AntiAliasing::Enabled,
        );
    }
}

/// Draws an SVG into a premultiplied raster of `width` x `height` pixels, mapped through [`dark::map`] with `dark`.
fn rasterize(tree: &usvg::Tree, width: u32, height: u32, dark: bool) -> ImageData {
    let size = tree.size();
    let fit = Affine::scale_non_uniform(
        f64::from(width) / f64::from(size.width()),
        f64::from(height) / f64::from(size.height()),
    );
    let mut rgba = vec![0; width as usize * height as usize * 4];
    VelloCpuImageRenderer::new(width, height).render(
        |scene| {
            if dark {
                anyrender_svg::render_svg_tree(&mut dark::DarkScene::new(scene), tree, fit);
            } else {
                anyrender_svg::render_svg_tree(scene, tree, fit);
            }
        },
        &mut rgba,
    );
    ImageData {
        data: Blob::from(rgba),
        format: ImageFormat::Rgba8,
        alpha_type: ImageAlphaType::AlphaPremultiplied,
        width,
        height,
    }
}

/// Paints a border: one ring when the sides match, else each side clipped to its wedge.
fn paint_border<S: PaintScene>(
    scene: &mut S,
    t: Affine,
    border: &Border,
    tone: impl Fn(Color) -> Color,
) {
    let [left, top, right, bottom] = border.widths;
    let outer = RoundedRect::from_rect(border.rect, border.radii);
    let inner_rect = Rect::new(
        border.rect.x0 + left,
        border.rect.y0 + top,
        border.rect.x1 - right,
        border.rect.y1 - bottom,
    );
    let r = border.radii;
    let inner = RoundedRect::from_rect(
        inner_rect.abs(),
        RoundedRectRadii::new(
            (r.top_left - left.max(top)).max(0.0),
            (r.top_right - right.max(top)).max(0.0),
            (r.bottom_right - right.max(bottom)).max(0.0),
            (r.bottom_left - left.max(bottom)).max(0.0),
        ),
    );
    let mut ring = BezPath::new();
    ring.extend(outer.path_elements(0.1));
    ring.extend(inner.path_elements(0.1));
    let same = border
        .widths
        .iter()
        .zip(&border.colors)
        .all(|(w, c)| *w > 0.0 && *c == border.colors[0]);
    if same {
        scene.fill(
            Fill::EvenOdd,
            t,
            tone(border.colors[0]),
            None,
            &ring,
            AntiAliasing::Enabled,
        );
        return;
    }
    // ponytail: dotted, dashed, double, groove, ridge, inset and outset draw as solid lines.
    let (o, i) = (border.rect, inner_rect);
    let wedges = [
        [
            o.origin(),
            Point::new(i.x0, i.y0),
            Point::new(i.x0, i.y1),
            Point::new(o.x0, o.y1),
        ],
        [
            o.origin(),
            Point::new(o.x1, o.y0),
            Point::new(i.x1, i.y0),
            Point::new(i.x0, i.y0),
        ],
        [
            Point::new(o.x1, o.y0),
            Point::new(o.x1, o.y1),
            Point::new(i.x1, i.y1),
            Point::new(i.x1, i.y0),
        ],
        [
            Point::new(o.x0, o.y1),
            Point::new(i.x0, i.y1),
            Point::new(i.x1, i.y1),
            Point::new(o.x1, o.y1),
        ],
    ];
    for ((width, color), wedge) in border.widths.iter().zip(&border.colors).zip(wedges) {
        if *width <= 0.0 {
            continue;
        }
        let mut clip = BezPath::new();
        clip.move_to(wedge[0]);
        for point in &wedge[1..] {
            clip.line_to(*point);
        }
        clip.close_path();
        scene.push_clip_layer(Fill::NonZero, t, &clip);
        scene.fill(
            Fill::EvenOdd,
            t,
            tone(*color),
            None,
            &ring,
            AntiAliasing::Enabled,
        );
        scene.pop_layer();
    }
}

/// Paints the glyphs and the decoration lines of a run in device px, so hinting works at the device size.
fn paint_text<S: PaintScene>(
    scene: &mut S,
    scale: f64,
    top: f64,
    run: &TextRun,
    color: Color,
    line_color: Color,
) {
    if color.components[3] <= 0.0 {
        return;
    }
    let origin = Affine::translate((0.0, -top));
    let (x0, baseline) = (run.rect.x0 * scale, run.baseline * scale);
    for glyphs in &run.shaped.runs {
        if glyphs.size <= 0.0 {
            continue;
        }
        let skew = glyphs
            .skew
            .map(|angle| Affine::skew(-f64::from(angle).to_radians().tan(), 0.0));
        let coords: &[i16] = &glyphs.coords;
        let s = scale as f32;
        // Synthetic bold: thicken by 1/48 of the font size, about the weight step from regular to bold.
        let embolden = if glyphs.embolden {
            f64::from(glyphs.size * s) / 48.0
        } else {
            0.0
        };
        scene.draw_glyphs(
            &glyphs.font,
            glyphs.size * s,
            GlyphPixelSnap::Hinted,
            coords,
            Vec2::new(embolden, embolden),
            Fill::NonZero,
            color,
            1.0,
            origin,
            skew,
            glyphs.glyphs.iter().map(|g| Glyph {
                id: g.id,
                x: x0 as f32 + g.x * s,
                y: baseline as f32 + g.y * s,
            }),
            AntiAliasing::Enabled,
        );
    }
    for &(offset, thickness) in &run.lines {
        let y = baseline + offset * scale;
        let line = Rect::new(
            x0,
            y,
            x0 + f64::from(run.shaped.width) * scale,
            y + (thickness * scale).max(1.0),
        );
        scene.fill(
            Fill::NonZero,
            origin,
            line_color,
            None,
            &line,
            AntiAliasing::Enabled,
        );
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use base64::Engine;

    /// True when the SVG tree has an image anywhere.
    fn has_image(group: &usvg::Group) -> bool {
        group.children().iter().any(|node| match node {
            usvg::Node::Image(_) => true,
            usvg::Node::Group(group) => has_image(group),
            _ => false,
        })
    }

    fn svg_tree(bytes: &[u8]) -> Box<usvg::Tree> {
        match Picture::decode(bytes, false, &Arc::new(AtomicU64::new(MAX_MAIL_PIXELS))) {
            Some(Picture::Svg { tree, .. }) => tree,
            _ => panic!("not an SVG"),
        }
    }

    /// An `<image>` inside an SVG never reads a share or a local file.
    #[test]
    fn svg_images_never_reach_files_or_shares() {
        for href in [
            r"\\host\share\a.png",
            "file:///C:/Windows/win.ini",
            "C:/Windows/win.ini",
            "https://example.com/a.png",
        ] {
            let svg = format!(
                r#"<svg xmlns="http://www.w3.org/2000/svg" xmlns:xlink="http://www.w3.org/1999/xlink" width="10" height="10"><rect width="10" height="10"/><image href="{href}" xlink:href="{href}" width="10" height="10"/></svg>"#
            );
            assert!(!has_image(svg_tree(svg.as_bytes()).root()), "{href}");
        }
    }

    /// A `data:` image inside an SVG still shows.
    #[test]
    fn svg_data_images_show() {
        let png = base64::engine::general_purpose::STANDARD.encode(tiny_png());
        let svg = format!(
            r#"<svg xmlns="http://www.w3.org/2000/svg" width="10" height="10"><image href="data:image/png;base64,{png}" width="10" height="10"/></svg>"#
        );
        assert!(has_image(svg_tree(svg.as_bytes()).root()));
    }

    /// Late review M4: the frames of a GIF are counted from its blocks, with a global table, an extension, a local
    /// table, a missing trailer and an unknown block; past the cap or the byte limit a GIF does not play.
    #[test]
    fn gif_frames_and_limits() {
        // Header and screen descriptor with a global table of 2 colors (flags 0x80: 3 × 2 bytes).
        let mut gif = b"GIF89a\x01\x00\x01\x00\x80\x00\x00".to_vec();
        gif.extend([0u8; 6]);
        // A graphic control extension, then a frame with no local table and one with a local table of 2 colors.
        let frame = |local: bool| {
            let mut f = vec![0x2C, 0, 0, 0, 0, 1, 0, 1, 0, if local { 0x80 } else { 0 }];
            if local {
                f.extend([0u8; 6]);
            }
            f.extend([2, 2, 0x4C, 0x01, 0]);
            f
        };
        gif.extend([0x21, 0xF9, 4, 0, 0, 0, 0, 0]);
        gif.extend(frame(false));
        gif.extend(frame(true));
        assert_eq!(gif_frames(&gif), Some(2), "no trailer");
        let mut done = gif.clone();
        done.push(0x3B);
        assert_eq!(gif_frames(&done), Some(2));
        let mut bad = gif.clone();
        bad.push(0x99);
        assert_eq!(gif_frames(&bad), None);
        let mut many = gif.clone();
        for _ in 0..MAX_ANIMATION_FRAMES {
            many.extend(frame(false));
        }
        assert_eq!(gif_frames(&many), Some(MAX_ANIMATION_FRAMES + 1));
        assert!(!animated_gif(&many));
        let mut big = done.clone();
        big.resize(MAX_ANIMATION_BYTES + 1, 0);
        assert!(!animated_gif(&big));
    }

    /// Compressed SVG never shows, and raster images stop at the pixel budget of the mail.
    #[test]
    fn decode_limits() {
        let budget = Arc::new(AtomicU64::new(MAX_MAIL_PIXELS));
        assert!(Picture::decode(&[0x1f, 0x8b, 8, 0, 0, 0], false, &budget).is_none());
        let png = tiny_png();
        let budget = Arc::new(AtomicU64::new(4 * 4));
        assert!(Picture::decode(&png, false, &budget).is_some());
        assert_eq!(budget.load(Ordering::Relaxed), 0);
        assert!(Picture::decode(&png, false, &budget).is_none());
    }

    /// Images inside an SVG take their pixels from the budget of the mail: past it, they do not show.
    #[test]
    fn svg_images_count_against_the_mail_budget() {
        let png = base64::engine::general_purpose::STANDARD.encode(tiny_png());
        let svg = format!(
            r#"<svg xmlns="http://www.w3.org/2000/svg" width="10" height="10"><image href="data:image/png;base64,{png}" width="10" height="10"/></svg>"#
        );
        let budget = Arc::new(AtomicU64::new(4 * 4 + 4));
        let Some(Picture::Svg { tree, .. }) = Picture::decode(svg.as_bytes(), false, &budget)
        else {
            panic!("not an SVG");
        };
        assert!(has_image(tree.root()));
        assert_eq!(budget.load(Ordering::Relaxed), 4);
        let Some(Picture::Svg { tree, .. }) = Picture::decode(svg.as_bytes(), false, &budget)
        else {
            panic!("not an SVG");
        };
        assert!(!has_image(tree.root()));
    }

    /// An SVG draws once per size and colors: the next tiles reuse the raster, and a new layout drops it.
    #[test]
    fn svg_raster_is_made_once() {
        let svg = br##"<svg xmlns="http://www.w3.org/2000/svg" width="10" height="10"><rect width="10" height="10" fill="#ff0000"/></svg>"##;
        let picture =
            Picture::decode(svg, true, &Arc::new(AtomicU64::new(MAX_MAIL_PIXELS))).unwrap();
        let a = picture.raster(20.0, 20.0, false);
        let b = picture.raster(20.0, 20.0, false);
        assert_eq!((a.width, a.height), (20, 20));
        assert_eq!(a.data.id(), b.data.id());
        let Picture::Svg { rasters, .. } = &picture else {
            panic!("not an SVG");
        };
        assert_eq!(rasters.borrow().len(), 1);
        let _ = picture.raster(20.0, 20.0, true);
        assert_eq!(rasters.borrow().len(), 2);
        picture.forget_rasters();
        assert!(rasters.borrow().is_empty());
        // Red, premultiplied and opaque, in the middle.
        let at = (10 * 20 + 10) * 4;
        assert_eq!(&a.data.data()[at..at + 4], [255, 0, 0, 255]);
    }

    /// A 4 x 4 PNG.
    fn tiny_png() -> Vec<u8> {
        let mut out = std::io::Cursor::new(Vec::new());
        image::RgbaImage::from_pixel(4, 4, image::Rgba([255, 0, 0, 255]))
            .write_to(&mut out, image::ImageFormat::Png)
            .unwrap();
        out.into_inner()
    }
}
