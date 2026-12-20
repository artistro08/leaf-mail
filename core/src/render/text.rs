//! Fonts and text for litehtml. Parley resolves the font list with fallback, shapes each piece of text that litehtml
//! measures, and keeps the glyphs for the paint step and the cluster edges for selection.
//!
//! litehtml lays out word by word, so each shape call gets one word or one space.
//!
//! A font made for the Direct2D presenter measures with DirectWrite in `shim/d2d_presenter.cpp` instead: the
//! same factory, family choice and text layout that draw it. So layout, drawing, hit tests, selection and copy agree to
//! the fraction of a pixel. Its shaped text has cluster edges but no glyphs, so the tiles draw no text for it.

use std::borrow::Cow;
use std::cell::RefCell;
use std::collections::HashMap;
use std::rc::Rc;

use anyrender::Glyph;
use parley::{
    FontContext, FontData, FontFamily, FontStyle, FontWeight, Layout, LayoutContext,
    PositionedLayoutItem, StyleProperty,
};
use peniko::Color;

/// Bits of `text-decoration-line`, as litehtml gives them.
pub(crate) const UNDERLINE: i32 = 0x01;
pub(crate) const OVERLINE: i32 = 0x02;
pub(crate) const LINE_THROUGH: i32 = 0x04;

thread_local! {
    /// The font and layout contexts of the render thread. The font context finds the system fonts once.
    static CONTEXTS: RefCell<(FontContext, LayoutContext<()>)> =
        RefCell::new((FontContext::new(), LayoutContext::new()));
}

// The DirectWrite measures of `shim/d2d_presenter.cpp`. Both return 0 on success. The family is a UTF-8 CSS family
// list. `lh_dw_metrics` writes ascent, descent, line gap, x-height, underline position and thickness, strike position
// and thickness, and the advance of "0", in CSS px, positions positive above the baseline. `lh_dw_shape` writes the x of
// the cluster that starts at each UTF-16 unit (NaN inside a cluster) and the whole advance.
unsafe extern "C" {
    fn lh_dw_metrics(
        family: *const u8,
        family_len: usize,
        size: f32,
        weight: f32,
        italic: i32,
        out: *mut f32,
    ) -> i32;
    fn lh_dw_shape(
        family: *const u8,
        family_len: usize,
        size: f32,
        weight: f32,
        italic: i32,
        spacing: f32,
        text: *const u16,
        len: u32,
        edges: *mut f32,
        width: *mut f32,
    ) -> i32;
}

/// The vertical metrics of a font in CSS px, measured from the baseline. Ascent and descent include half the
/// line gap each, so `ascent + descent` is the normal line height.
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub(crate) struct Metrics {
    pub ascent: f32,
    pub descent: f32,
    pub x_height: f32,
    pub ch_width: f32,
    /// Top of the underline below the baseline, and its thickness.
    pub underline: (f32, f32),
    /// Top of the strike line below the baseline (negative: above), and its thickness.
    pub strike: (f32, f32),
}

/// One font that litehtml asked for: a CSS family list at a size, weight and style.
pub(crate) struct Font {
    pub family: String,
    pub size: f32,
    pub weight: f32,
    pub italic: bool,
    /// True when DirectWrite measures the font. See the module docs.
    direct_write: bool,
    /// `text-decoration-line` bits: [`UNDERLINE`], [`OVERLINE`], [`LINE_THROUGH`].
    pub decoration: i32,
    /// The thickness of decorations, or 0 for the font's own.
    pub decoration_thickness: f32,
    /// The color of decorations, or `None` for the text color.
    pub decoration_color: Option<Color>,
    /// CSS `letter-spacing` in CSS px: extra advance after each character. Set it before the first shape.
    pub letter_spacing: f32,
    pub metrics: Metrics,
    shaped: HashMap<String, Rc<Shaped>>,
}

/// A piece of text, shaped.
#[derive(Debug, Default)]
pub(crate) struct Shaped {
    /// The advance of the whole text in CSS px.
    pub width: f32,
    pub runs: Vec<GlyphRun>,
    /// The left edge of each cluster as (byte offset, x), in text order, and (text length, width) at the end.
    pub edges: Vec<(usize, f32)>,
}

/// Glyphs in one font, placed relative to the start of the text on its baseline.
#[derive(Debug)]
pub(crate) struct GlyphRun {
    pub font: FontData,
    pub size: f32,
    pub coords: Vec<i16>,
    /// The skew of synthetic italics in degrees.
    pub skew: Option<f32>,
    /// True when the font has no bold face and the glyphs are thickened instead.
    pub embolden: bool,
    pub glyphs: Vec<Glyph>,
}

impl Font {
    /// Makes a font and measures it, with DirectWrite when `direct_write`.
    pub(crate) fn new(
        family: &str,
        size: f32,
        weight: i32,
        italic: bool,
        direct_write: bool,
    ) -> Self {
        let mut font = Self {
            family: family.to_owned(),
            size: size.max(0.0),
            weight: weight.clamp(1, 1000) as f32,
            italic,
            direct_write,
            decoration: 0,
            decoration_thickness: 0.0,
            decoration_color: None,
            letter_spacing: 0.0,
            metrics: Metrics::default(),
            shaped: HashMap::new(),
        };
        font.metrics = font.measure();
        font
    }

    /// Shapes `text` once and keeps the result.
    pub(crate) fn shape(&mut self, text: &str) -> Rc<Shaped> {
        if let Some(shaped) = self.shaped.get(text) {
            return shaped.clone();
        }
        let shaped = Rc::new(self.shape_now(text));
        self.shaped.insert(text.to_owned(), shaped.clone());
        shaped
    }

    /// The layout of `text` on one line.
    fn layout(&self, text: &str) -> Layout<()> {
        CONTEXTS.with(|contexts| {
            let (fonts, layouts) = &mut *contexts.borrow_mut();
            let mut builder = layouts.ranged_builder(fonts, text, 1.0, false);
            builder.push_default(StyleProperty::FontFamily(FontFamily::Source(
                Cow::Borrowed(&self.family),
            )));
            builder.push_default(StyleProperty::FontSize(self.size));
            builder.push_default(StyleProperty::FontWeight(FontWeight::new(self.weight)));
            if self.italic {
                builder.push_default(StyleProperty::FontStyle(FontStyle::Italic));
            }
            let mut layout = builder.build(text);
            layout.break_all_lines(None);
            layout
        })
    }

    fn shape_now(&self, text: &str) -> Shaped {
        let mut shaped = Shaped::default();
        if text.is_empty() {
            shaped.edges.push((0, 0.0));
            return shaped;
        }
        if self.direct_write
            && let Some(shaped) = self.shape_direct_write(text)
        {
            return shaped;
        }
        let layout = self.layout(text);
        let mut x = 0.0f32;
        for line in layout.lines() {
            let baseline = line.metrics().baseline;
            for item in line.items() {
                let PositionedLayoutItem::GlyphRun(glyph_run) = item else {
                    continue;
                };
                let run = glyph_run.run();
                let start = glyph_run.offset();
                let mut edge = start;
                for cluster in run.visual_clusters() {
                    shaped.edges.push((cluster.text_range().start, edge));
                    edge += cluster.advance();
                }
                x = x.max(start + glyph_run.advance());
                shaped.runs.push(GlyphRun {
                    font: run.font().clone(),
                    size: run.font_size(),
                    coords: run
                        .normalized_coords()
                        .iter()
                        .map(|c| c.to_bits())
                        .collect(),
                    skew: run.synthesis().skew(),
                    embolden: run.synthesis().embolden(),
                    glyphs: glyph_run
                        .positioned_glyphs()
                        .map(|g| Glyph {
                            id: g.id,
                            x: g.x,
                            y: g.y - baseline,
                        })
                        .collect(),
                });
            }
        }
        // ponytail: edges assume left-to-right text. Right-to-left words select as a whole until edges follow the
        // bidi level.
        shaped.edges.sort_by_key(|&(at, _)| at);
        shaped.edges.dedup_by_key(|&mut (at, _)| at);
        shaped.edges.push((text.len(), x));
        shaped.width = x;
        self.space_letters(&mut shaped);
        shaped
    }

    /// Measures `text` with DirectWrite, letter spacing included. `None` when DirectWrite fails; the parley measure
    /// then stands in.
    fn shape_direct_write(&self, text: &str) -> Option<Shaped> {
        let units: Vec<u16> = text.encode_utf16().collect();
        let mut xs = vec![f32::NAN; units.len() + 1];
        let mut width = 0.0f32;
        // SAFETY: the pointers are valid for the lengths given; the shim writes `units.len() + 1` edges at most.
        let failed = unsafe {
            lh_dw_shape(
                self.family.as_ptr(),
                self.family.len(),
                self.size,
                self.weight,
                i32::from(self.italic),
                self.letter_spacing,
                units.as_ptr(),
                u32::try_from(units.len()).ok()?,
                xs.as_mut_ptr(),
                &mut width,
            )
        } != 0;
        if failed {
            return None;
        }
        let mut shaped = Shaped::default();
        let mut unit = 0;
        for (byte, c) in text.char_indices() {
            if let Some(&x) = xs.get(unit).filter(|x| x.is_finite()) {
                shaped.edges.push((byte, x));
            }
            unit += c.len_utf16();
        }
        // ponytail: edges assume left-to-right text, as the parley measure does.
        shaped.edges.push((text.len(), width));
        shaped.width = width;
        Some(shaped)
    }

    /// Adds `letter_spacing` after each cluster: the clusters, and the glyphs in them, move right by the spacing of the
    /// clusters before them, and the width grows by one spacing per cluster, as CSS does.
    fn space_letters(&self, shaped: &mut Shaped) {
        let spacing = self.letter_spacing;
        if spacing == 0.0 {
            return;
        }
        // The cluster edges before the end, in visual order.
        let starts: Vec<f32> = shaped.edges[..shaped.edges.len() - 1]
            .iter()
            .map(|&(_, x)| x)
            .collect();
        let before = |x: f32| {
            starts
                .iter()
                .filter(|&&start| start <= x + 0.01)
                .count()
                .saturating_sub(1)
        };
        for run in &mut shaped.runs {
            for glyph in &mut run.glyphs {
                glyph.x += spacing * before(glyph.x) as f32;
            }
        }
        let clusters = starts.len();
        for (i, edge) in shaped.edges.iter_mut().enumerate() {
            edge.1 += spacing * i.min(clusters) as f32;
        }
        shaped.width += spacing * clusters as f32;
    }

    /// Measures the font from the first run of `"0x"`.
    fn measure(&self) -> Metrics {
        let size = self.size;
        if self.direct_write {
            let mut m = [0.0f32; 9];
            // SAFETY: the family is valid for its length, and `m` has the nine numbers that the shim writes.
            let ok = unsafe {
                lh_dw_metrics(
                    self.family.as_ptr(),
                    self.family.len(),
                    size,
                    self.weight,
                    i32::from(self.italic),
                    m.as_mut_ptr(),
                )
            } == 0;
            if ok {
                let [
                    ascent,
                    descent,
                    line_gap,
                    x_height,
                    under,
                    under_size,
                    strike,
                    strike_size,
                    zero,
                ] = m;
                let gap = line_gap.max(0.0) / 2.0;
                return Metrics {
                    ascent: ascent + gap,
                    descent: descent + gap,
                    x_height,
                    ch_width: zero,
                    underline: (-under, under_size.max(1.0)),
                    strike: (-strike, strike_size.max(1.0)),
                };
            }
        }
        let layout = self.layout("0x");
        let line = layout.lines().next();
        let run = line.as_ref().and_then(|line| {
            line.items().find_map(|item| match item {
                PositionedLayoutItem::GlyphRun(run) => Some(run),
                PositionedLayoutItem::InlineBox(_) => None,
            })
        });
        let Some(glyph_run) = run else {
            return Metrics {
                ascent: size * 0.9,
                descent: size * 0.25,
                x_height: size * 0.5,
                ch_width: size * 0.5,
                underline: (size * 0.1, size / 14.0),
                strike: (-size * 0.3, size / 14.0),
            };
        };
        let m = *glyph_run.run().font_metrics();
        let zero = glyph_run
            .run()
            .visual_clusters()
            .next()
            .map_or(size * 0.5, |c| c.advance());
        let gap = m.leading.max(0.0) / 2.0;
        Metrics {
            ascent: m.ascent + gap,
            descent: m.descent + gap,
            x_height: m.x_height.unwrap_or(m.ascent * 0.5),
            ch_width: zero,
            underline: (-m.underline_offset, m.underline_size.max(1.0)),
            strike: (-m.strikethrough_offset, m.strikethrough_size.max(1.0)),
        }
    }
}

/// Applies `text-transform`: 1 capitalize, 2 uppercase, 3 lowercase.
pub(crate) fn transform(text: &str, mode: i32) -> String {
    match mode {
        1 => {
            let mut out = String::with_capacity(text.len());
            let mut start = true;
            for c in text.chars() {
                if start && c.is_alphanumeric() {
                    out.extend(c.to_uppercase());
                } else {
                    out.push(c);
                }
                start = c.is_whitespace();
            }
            out
        }
        2 => text.to_uppercase(),
        3 => text.to_lowercase(),
        _ => text.to_owned(),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn shapes_and_caches_words() {
        let mut font = Font::new("\"Segoe UI\", sans-serif", 16.0, 400, false, false);
        assert!(
            font.metrics.ascent > 8.0 && font.metrics.descent > 2.0,
            "{:?}",
            font.metrics
        );
        let word = font.shape("budget");
        assert!(word.width > 20.0, "{}", word.width);
        assert_eq!(word.edges.first().map(|e| e.0), Some(0));
        assert_eq!(word.edges.last().map(|e| e.0), Some("budget".len()));
        assert!(Rc::ptr_eq(&word, &font.shape("budget")));
        assert!(font.shape(" ").width > 0.0);
    }

    #[test]
    fn letter_spacing_adds_one_advance_per_character() {
        let plain = Font::new("\"Segoe UI\", sans-serif", 16.0, 400, false, false).shape("RENEW");
        let mut font = Font::new("\"Segoe UI\", sans-serif", 16.0, 400, false, false);
        font.letter_spacing = 2.0;
        let spaced = font.shape("RENEW");
        assert!(
            (spaced.width - plain.width - 10.0).abs() < 0.01,
            "{} {}",
            spaced.width,
            plain.width
        );
        let last = |s: &Shaped| {
            s.runs
                .iter()
                .flat_map(|r| &r.glyphs)
                .map(|g| g.x)
                .fold(0.0, f32::max)
        };
        assert!((last(&spaced) - last(&plain) - 8.0).abs() < 0.01);
        assert_eq!(spaced.edges.last().map(|e| e.1), Some(spaced.width));
    }

    /// A DirectWrite font measures with the same edges and widths as its words drawn one by one, with letter
    /// spacing in the advance, and its metrics are real font metrics.
    #[test]
    fn direct_write_measures_words_and_spacing() {
        let mut font = Font::new("\"Segoe UI\", sans-serif", 16.0, 400, false, true);
        assert!(
            font.metrics.ascent > 8.0 && font.metrics.descent > 2.0 && font.metrics.ch_width > 4.0,
            "{:?}",
            font.metrics
        );
        let word = font.shape("budget");
        assert!(
            word.runs.is_empty(),
            "DirectWrite text has no glyphs for the tiles"
        );
        assert!(word.width > 20.0, "{}", word.width);
        assert_eq!(word.edges.first(), Some(&(0, 0.0)));
        assert_eq!(word.edges.last(), Some(&("budget".len(), word.width)));
        assert!(word.edges.windows(2).all(|w| w[0].1 <= w[1].1));

        // Each part measures alone as it draws alone, so "bud" + "get" add up to "budget" within a rounding.
        let parts = font.shape("bud").width + font.shape("get").width;
        assert!((parts - word.width).abs() < 0.5, "{parts} {}", word.width);

        let mut spaced = Font::new("\"Segoe UI\", sans-serif", 16.0, 400, false, true);
        spaced.letter_spacing = 2.0;
        let wide = spaced.shape("RENEW").width;
        let plain = Font::new("\"Segoe UI\", sans-serif", 16.0, 400, false, true)
            .shape("RENEW")
            .width;
        assert!((wide - plain - 10.0).abs() < 0.01, "{wide} {plain}");

        // A character outside the BMP is one cluster of two UTF-16 units: its edge sits at its byte offset.
        let emoji = font.shape("a😀b");
        assert_eq!(
            emoji.edges.iter().map(|e| e.0).collect::<Vec<_>>(),
            vec![0, 1, 5, 6]
        );
    }

    #[test]
    fn transforms() {
        assert_eq!(transform("hello world", 1), "Hello World");
        assert_eq!(transform("Hi", 2), "HI");
        assert_eq!(transform("Hi", 3), "hi");
    }
}
