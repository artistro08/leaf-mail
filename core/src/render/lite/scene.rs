//! The drawing of a document as a flat command stream for the Direct2D presenter (`shim/d2d_presenter.cpp`).
//!
//! The presenter draws the visible part of the stream on every frame, so the mail is never a stale bitmap. The stream
//! is made once per layout, scale and color request. Every number is little-endian; lengths are `u32`; coordinates are
//! CSS px of the layout; colors are straight RGBA bytes. The dark mapping happens here, as in [`Drawing::paint`].
//!
//! Records, by their first byte:
//! 1 push clip (rect, 4 radii), 2 pop clip, 3 root fill (color), 4 fill (rect, color),
//! 5 gradient (kind, 4 numbers, stop count, stops, rect), 6 image (key, fill rect, origin, repeat, plays),
//! 7 border (rect, 4 widths, 4 colors, 4 radii), 8 marker (kind, color, rect),
//! 9 text (font, color, line color, x, baseline, width, line count, lines, text),
//! 11 font (id, size, weight, italic, letter spacing, family).
//! The stream ends with the keys of the images that it uses (tag 12, count, keys), so the presenter drops the others.
//!
//! The pixels of the images do not go in the stream: each new image is a record of its own, 10 image data (key, width,
//! height, frame count, frames of delay ms and premultiplied BGRA), which the app uploads a few at a time over the next
//! frames, so no frame waits for them. The presenter draws a placeholder until then.

use std::collections::{HashMap, HashSet};
use std::hash::{Hash, Hasher};

use super::*;

const PUSH: u8 = 1;
const POP: u8 = 2;
const ROOT: u8 = 3;
const FILL: u8 = 4;
const GRADIENT: u8 = 5;
const IMAGE: u8 = 6;
const BORDER: u8 = 7;
const MARKER: u8 = 8;
const TEXT: u8 = 9;
const IMAGE_DATA: u8 = 10;
const FONT: u8 = 11;
const USED: u8 = 12;

/// The most pixels of all the frames of all the GIFs of one mail that the presenter plays, beyond their first frames,
/// which the mail budget pays at decode. The frames also take from the mail budget (see [`Page::budget`]), so stills and
/// frames together stay within it. A GIF past either shows its first frame.
const MAX_PLAY_PIXELS: u64 = 40_000_000;

#[derive(Default)]
struct Out(Vec<u8>);

impl Out {
    fn u8(&mut self, v: u8) {
        self.0.push(v);
    }

    fn u32(&mut self, v: u32) {
        self.0.extend_from_slice(&v.to_le_bytes());
    }

    fn u64(&mut self, v: u64) {
        self.0.extend_from_slice(&v.to_le_bytes());
    }

    fn f(&mut self, v: f64) {
        self.0.extend_from_slice(&(v as f32).to_le_bytes());
    }

    fn rect(&mut self, r: Rect) {
        for v in [r.x0, r.y0, r.width(), r.height()] {
            self.f(v);
        }
    }

    fn rounded(&mut self, s: &RoundedRect) {
        self.rect(s.rect());
        let r = s.radii();
        for v in [r.top_left, r.top_right, r.bottom_right, r.bottom_left] {
            self.f(v);
        }
    }

    fn color(&mut self, c: Color) {
        self.0.extend_from_slice(&c.to_rgba8().to_u8_array());
    }

    fn bytes(&mut self, b: &[u8]) {
        self.u32(b.len() as u32);
        self.0.extend_from_slice(b);
    }
}

impl Drawing {
    /// The command stream of this drawing at `scale` device px per CSS px, with dark colors when `dark`, and the image
    /// data records of the images that the presenter does not have yet.
    ///
    /// `sent` holds the keys of the images that the presenter already has, with the pixels that their played frames
    /// took. They go out as data once; it is replaced with the keys that this stream uses. `played` holds the keys of
    /// the GIFs whose frames the mail budget `budget` paid already, so a resend does not pay again.
    pub(crate) fn scene(
        &self,
        scale: f64,
        dark: bool,
        sent: &mut HashMap<u64, u64>,
        (budget, played): (Option<&Budget>, &mut HashSet<u64>),
    ) -> (Vec<u8>, Vec<Vec<u8>>) {
        let back = |c: Color, text: Color| {
            if dark {
                dark::background(c, dark::text(text))
            } else {
                c
            }
        };
        let ink = |c: Color| if dark { dark::text(c) } else { c };
        let mut out = Out::default();
        let mut images = Vec::new();
        let mut used = HashMap::new();
        // The played pixels of the GIFs that the presenter has: counted all, as it may still have them.
        let mut playing: u64 = sent.values().sum();
        let mut fonts = vec![false; self.faces.len()];
        let mut placed = 0;
        for op in &self.ops {
            match op {
                Op::PushClip(shape) => {
                    out.u8(PUSH);
                    out.rounded(shape);
                }
                Op::PopClip => out.u8(POP),
                Op::Fill {
                    root: true,
                    color,
                    text,
                    ..
                } => {
                    out.u8(ROOT);
                    out.color(back(*color, *text));
                }
                Op::Fill {
                    shape,
                    clip,
                    color,
                    text,
                    fixed,
                    ..
                } => {
                    // Whole device pixels, as the vello path paints them: see `snap_to_pixels`.
                    let shape = &snap_to_pixels(shape, scale);
                    let clip = snap_rect(*clip, scale);
                    open(&mut out, shape, clip);
                    out.u8(FILL);
                    out.rect(shape.rect());
                    out.color(if *fixed { *color } else { back(*color, *text) });
                    close(&mut out, shape, clip);
                }
                Op::Gradient {
                    shape,
                    clip,
                    kind,
                    geometry,
                    stops,
                    ..
                } => {
                    open(&mut out, shape, *clip);
                    out.u8(GRADIENT);
                    out.u8(*kind as u8);
                    for v in geometry {
                        out.f(f64::from(*v));
                    }
                    out.u32(stops.len() as u32);
                    for (offset, color) in stops {
                        out.f(f64::from(*offset));
                        out.color(*color);
                    }
                    out.rect(shape.rect());
                    close(&mut out, shape, *clip);
                }
                Op::Image {
                    shape,
                    clip,
                    origin,
                    repeat,
                    picture,
                } => {
                    let plays = Self::plays(*repeat, picture) && {
                        placed += 1;
                        placed <= MAX_ANIMATED
                    };
                    let area = shape.rect().intersect(*clip);
                    let (along_x, along_y) = match repeat {
                        0 => (true, true),
                        1 => (true, false),
                        2 => (false, true),
                        _ => (false, false),
                    };
                    let fill = Rect::new(
                        if along_x { area.x0 } else { origin.x0 },
                        if along_y { area.y0 } else { origin.y0 },
                        if along_x { area.x1 } else { origin.x1 },
                        if along_y { area.y1 } else { origin.y1 },
                    )
                    .intersect(area);
                    if fill.width() <= 0.0 || fill.height() <= 0.0 {
                        continue;
                    }
                    let key = image_key(picture, origin, scale, dark);
                    if let std::collections::hash_map::Entry::Vacant(slot) = used.entry(key) {
                        let charged = match sent.get(&key) {
                            Some(charged) => *charged,
                            None => {
                                let mut data = Out::default();
                                let allowance = MAX_PLAY_PIXELS.saturating_sub(playing);
                                let charged = image_data(
                                    &mut data,
                                    (key, picture, origin),
                                    (scale, dark),
                                    plays.then_some((allowance, budget, &mut *played)),
                                );
                                playing += charged;
                                images.push(data.0);
                                charged
                            }
                        };
                        slot.insert(charged);
                    }
                    open(&mut out, shape, *clip);
                    out.u8(IMAGE);
                    out.u64(key);
                    out.rect(fill);
                    out.rect(*origin);
                    out.u8(u8::from(along_x) | (u8::from(along_y) << 1));
                    out.u8(u8::from(plays));
                    close(&mut out, shape, *clip);
                }
                Op::Border(b) => {
                    out.u8(BORDER);
                    out.rect(b.rect);
                    for w in b.widths {
                        out.f(w);
                    }
                    for c in b.colors {
                        out.color(c);
                    }
                    let r = b.radii;
                    for v in [r.top_left, r.top_right, r.bottom_right, r.bottom_left] {
                        out.f(v);
                    }
                }
                Op::Marker { kind, color, rect } => {
                    out.u8(MARKER);
                    out.u8(*kind as u8);
                    out.color(ink(*color));
                    out.rect(*rect);
                }
                Op::Text(at) => {
                    let run = &self.runs[*at];
                    if run.color.components[3] <= 0.0 {
                        continue;
                    }
                    let Some(face) = self.faces.get(run.font) else {
                        continue;
                    };
                    if !std::mem::replace(&mut fonts[run.font], true) {
                        out.u8(FONT);
                        out.u32(run.font as u32);
                        out.f(f64::from(face.size));
                        out.f(f64::from(face.weight));
                        out.u8(u8::from(face.italic));
                        out.f(f64::from(face.letter_spacing));
                        out.bytes(face.family.as_bytes());
                    }
                    out.u8(TEXT);
                    out.u32(run.font as u32);
                    out.color(ink(run.color));
                    out.color(ink(run.line_color));
                    out.f(run.rect.x0);
                    out.f(run.baseline);
                    out.f(f64::from(run.shaped.width));
                    out.u32(run.lines.len() as u32);
                    for (offset, thickness) in &run.lines {
                        out.f(*offset);
                        out.f(*thickness);
                    }
                    out.bytes(run.text.as_bytes());
                }
            }
        }
        out.u8(USED);
        out.u32(used.len() as u32);
        for key in used.keys() {
            out.u64(*key);
        }
        *sent = used;
        (out.0, images)
    }
}

/// Opens the clips that a background needs: its rounded border box, and its clip box when that cuts it.
fn open(out: &mut Out, shape: &RoundedRect, clip: Rect) {
    if rounded(shape) {
        out.u8(PUSH);
        out.rounded(shape);
    }
    if cut(shape, clip) {
        out.u8(PUSH);
        out.rounded(&RoundedRect::from_rect(clip, 0.0));
    }
}

fn close(out: &mut Out, shape: &RoundedRect, clip: Rect) {
    if cut(shape, clip) {
        out.u8(POP);
    }
    if rounded(shape) {
        out.u8(POP);
    }
}

fn rounded(shape: &RoundedRect) -> bool {
    shape.radii() != RoundedRectRadii::from_single_radius(0.0)
}

fn cut(shape: &RoundedRect, clip: Rect) -> bool {
    !clip.contains_rect(shape.rect())
}

/// Names the pixels of a picture as the presenter keeps them: the picture itself, or an SVG at its device size.
fn image_key(picture: &Rc<Picture>, origin: &Rect, scale: f64, dark: bool) -> u64 {
    let mut hasher = std::collections::hash_map::DefaultHasher::new();
    (Rc::as_ptr(picture) as usize).hash(&mut hasher);
    if let Picture::Svg { .. } = **picture {
        let (w, h) = (origin.width() * scale, origin.height() * scale);
        (w.round() as u64, h.round() as u64, dark).hash(&mut hasher);
    }
    hasher.finish()
}

/// Premultiplied BGRA of a raster.
fn bgra(data: &ImageData) -> Vec<u8> {
    let premultiplied = data.alpha_type == ImageAlphaType::AlphaPremultiplied;
    to_bgra(data.data.data().to_vec(), premultiplied)
}

/// Turns RGBA pixels into premultiplied BGRA in place, so a GIF frame needs no second copy.
fn to_bgra(mut out: Vec<u8>, premultiplied: bool) -> Vec<u8> {
    for px in out.as_chunks_mut::<4>().0 {
        if !premultiplied {
            let a = u16::from(px[3]);
            for c in &mut px[..3] {
                *c = ((u16::from(*c) * a + 127) / 255) as u8;
            }
        }
        px.swap(0, 2);
    }
    out
}

/// The pixels that a GIF may play: the played pixels left for the mail, the mail budget, and the keys it paid for.
type Play<'a> = (u64, Option<&'a Budget>, &'a mut HashSet<u64>);

/// Writes the image data record of a picture, and returns the pixels that its played frames take. With `play`, a GIF
/// plays when its frames fit what is left; else, and for every other picture, only its first frame goes.
fn image_data(
    out: &mut Out,
    (key, picture, origin): (u64, &Picture, &Rect),
    (scale, dark): (f64, bool),
    play: Option<Play>,
) -> u64 {
    let first = picture.raster(origin.width() * scale, origin.height() * scale, dark);
    let frames = play.and_then(|(allowance, budget, played)| {
        let frames = gif_play(picture, &first, allowance)?;
        let pixels = frame_pixels(&first, frames.len());
        // The mail budget pays once per GIF; one that it cannot pay shows its first frame.
        if let Some(budget) = budget
            && !played.contains(&key)
        {
            if !take_frames(budget, pixels) {
                return None;
            }
            played.insert(key);
        }
        Some(frames)
    });
    let charged = frames
        .as_ref()
        .map_or(0, |frames| frame_pixels(&first, frames.len()));
    out.u8(IMAGE_DATA);
    out.u64(key);
    out.u32(first.width);
    out.u32(first.height);
    match frames {
        Some(frames) => {
            out.u32(frames.len() as u32);
            // One allocation for all frames: growing by doubling would hold up to twice their size for a moment.
            out.0
                .reserve(frames.iter().map(|(_, pixels)| 4 + pixels.len()).sum());
            for (delay, pixels) in frames {
                out.u32(delay);
                out.0.extend_from_slice(&pixels);
            }
        }
        None => {
            out.u32(1);
            out.u32(0);
            out.0.extend_from_slice(&bgra(&first));
        }
    }
    charged
}

/// The pixels of the frames of a GIF beyond its first, which the mail budget paid at decode.
fn frame_pixels(first: &ImageData, frames: usize) -> u64 {
    u64::from(first.width) * u64::from(first.height) * (frames as u64).saturating_sub(1)
}

/// Takes the pixels of played frames from the mail budget. False, and nothing taken, when not all of them fit.
fn take_frames(budget: &Budget, pixels: u64) -> bool {
    budget
        .try_update(Ordering::Relaxed, Ordering::Relaxed, |left| {
            left.checked_sub(pixels)
        })
        .is_ok()
}

/// The frames of an animated GIF as (delay in ms, premultiplied BGRA), or `None` when it does not play: its frames
/// beyond the first have more pixels than `allowance`, it does not decode, or its frames are not the size of the image.
fn gif_play(picture: &Picture, first: &ImageData, allowance: u64) -> Option<Vec<(u32, Vec<u8>)>> {
    use image::AnimationDecoder;
    let animation = picture.animation()?;
    let decoder =
        image::codecs::gif::GifDecoder::new(std::io::Cursor::new(&animation.bytes)).ok()?;
    let pixels = u64::from(first.width) * u64::from(first.height);
    let mut total = 0;
    let mut frames = Vec::new();
    for frame in decoder.into_frames().take(MAX_ANIMATION_FRAMES) {
        let frame = frame.ok()?;
        // The first frame is paid at decode.
        if !frames.is_empty() {
            total += pixels;
        }
        if total > allowance || frame.buffer().dimensions() != (first.width, first.height) {
            return None;
        }
        let (n, d) = frame.delay().numer_denom_ms();
        // Browsers show a delay under 20 ms as 100 ms.
        let delay = n.checked_div(d).unwrap_or(100);
        frames.push((
            if delay < 20 { 100 } else { delay },
            to_bgra(frame.into_buffer().into_raw(), false),
        ));
    }
    (frames.len() >= 2).then_some(frames)
}
