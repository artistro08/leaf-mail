//! Dark colors for mail, applied at the paint step, as Spark does them.
//!
//! Spark's rule, per element: text whose WCAG contrast with the reference background `#1F2124` is below 4.5 gets
//! light ([`text`]), and a background whose contrast with that new text color is below 4.5 gets dark
//! ([`background`]). Only the CIE Lab lightness changes, so hue and chroma stay. Borders, gradients, images and
//! background images keep their colors. Layout, style and hit-testing do not change, so a toggle needs no relayout.
//! Inline `<svg>` takes the text rule through [`DarkScene`].

use std::any::Any;
use std::sync::Arc;

use anyrender::{
    AntiAliasing, BoxShadowKind, Filter, Glyph, GlyphPixelSnap, MaskMode, NonUniformRoundedRect,
    NormalizedCoord, Paint, PaintRef, PaintScene, RegisterResourceError, RenderContext, ResourceId,
};
use kurbo::{Affine, Rect, Shape, Stroke, Vec2};
use peniko::color::{DynamicColor, Oklab, Srgb};
use peniko::{BlendMode, Color, Fill, FontData, Gradient, StyleRef};

/// Samples per side of the grid that finds mail that is already dark.
const GRID: usize = 16;

/// Top part of the document that the grid covers, in CSS px.
const SAMPLE_HEIGHT: f32 = 2000.0;

/// A sample with a lightness below this is dark.
const DARK_L: f32 = 0.4;

/// The reference background that text must read on: Spark's dark thread background, `#1F2124`.
const REFERENCE: [f64; 3] = [31.0, 33.0, 36.0];

/// The WCAG contrast below which a color changes (AA for body text).
const MIN_CONTRAST: f64 = 4.5;

/// D65 white point of CIE XYZ, Y = 100.
const WHITE_XYZ: [f64; 3] = [95.047, 100.0, 108.883];

/// The text color of mail in dark mode: unchanged when it reads on the reference background, else made light against
/// it. Alpha stays.
pub(crate) fn text(color: Color) -> Color {
    if contrast(rgb(color), REFERENCE) >= MIN_CONTRAST {
        return color;
    }
    against(color, REFERENCE)
}

/// The background color of mail in dark mode, under the element's text whose dark color is `text`: unchanged when the
/// pair reads, else made dark against the text. Alpha stays.
pub(crate) fn background(color: Color, text: Color) -> Color {
    let text = rgb(text);
    if contrast(rgb(color), text) >= MIN_CONTRAST {
        return color;
    }
    against(color, text)
}

/// The paper under dark mail: a white page under black text, about `#1f1f1f`.
pub(crate) fn paper() -> Color {
    background(Color::WHITE, text(Color::BLACK))
}

/// The 0..255 channels of a color. Alpha is left out, as in Spark.
fn rgb(color: Color) -> [f64; 3] {
    let [r, g, b, _] = color.components;
    [r, g, b].map(|c| f64::from(c.clamp(0.0, 1.0)) * 255.0)
}

/// WCAG 2 relative luminance of 0..255 channels.
fn luminance([r, g, b]: [f64; 3]) -> f64 {
    let lin = |c: f64| {
        let c = c / 255.0;
        if c <= 0.03928 {
            c / 12.92
        } else {
            ((c + 0.055) / 1.055).powf(2.4)
        }
    };
    0.2126 * lin(r) + 0.7152 * lin(g) + 0.0722 * lin(b)
}

/// WCAG 2 contrast ratio of two colors, 1 to 21.
fn contrast(a: [f64; 3], b: [f64; 3]) -> f64 {
    let (a, b) = (luminance(a), luminance(b));
    (a.max(b) + 0.05) / (a.min(b) + 0.05)
}

/// CIE Lab (D65) of 0..255 sRGB channels.
fn lab([r, g, b]: [f64; 3]) -> [f64; 3] {
    let lin = |c: f64| {
        let c = c / 255.0;
        if c > 0.04045 {
            ((c + 0.055) / 1.055).powf(2.4)
        } else {
            c / 12.92
        }
    };
    let (r, g, b) = (lin(r), lin(g), lin(b));
    let x = (0.412_456_4 * r + 0.357_576_1 * g + 0.180_437_5 * b) * 100.0;
    let y = (0.212_672_9 * r + 0.715_152_2 * g + 0.072_175 * b) * 100.0;
    let z = (0.019_333_9 * r + 0.119_192 * g + 0.950_304_1 * b) * 100.0;
    let f = |t: f64| {
        if t > 0.008_856 {
            t.cbrt()
        } else {
            7.787 * t + 16.0 / 116.0
        }
    };
    let (fx, fy, fz) = (
        f(x / WHITE_XYZ[0]),
        f(y / WHITE_XYZ[1]),
        f(z / WHITE_XYZ[2]),
    );
    [116.0 * fy - 16.0, 500.0 * (fx - fy), 200.0 * (fy - fz)]
}

/// 0..1 sRGB channels of CIE Lab (D65), clamped to the gamut.
fn from_lab([l, a, b]: [f64; 3]) -> [f64; 3] {
    let fy = (l + 16.0) / 116.0;
    let (fx, fz) = (a / 500.0 + fy, fy - b / 200.0);
    let inv = |f: f64| {
        let cube = f.powi(3);
        if cube > 0.008_856 {
            cube
        } else {
            (f - 16.0 / 116.0) / 7.787
        }
    };
    let x = inv(fx) * WHITE_XYZ[0] / 100.0;
    let y = inv(fy) * WHITE_XYZ[1] / 100.0;
    let z = inv(fz) * WHITE_XYZ[2] / 100.0;
    let r = 3.240_454_2 * x - 1.537_138_5 * y - 0.498_531_4 * z;
    let g = -0.969_266 * x + 1.876_010_8 * y + 0.041_556 * z;
    let b = 0.055_643_4 * x - 0.204_025_9 * y + 1.057_225_2 * z;
    let gamma = |c: f64| {
        let c = if c > 0.003_130_8 {
            1.055 * c.powf(1.0 / 2.4) - 0.055
        } else {
            12.92 * c
        };
        c.clamp(0.0, 1.0)
    };
    [gamma(r), gamma(g), gamma(b)]
}

/// `color` with a new Lab lightness that reads against `other`, keeping its Lab a and b and its alpha.
///
/// The lightness first compresses from 0..100 into `n..100`, where `n` is the lightness of the reference (about
/// 12.65). Against a light color (above the middle `50 + n/2`), anything above the middle reflects below it and spreads
/// over `n..50`. Against a dark one, anything below the middle reflects above it and spreads over `50 + n..100`.
fn against(color: Color, other: [f64; 3]) -> Color {
    let n = lab(REFERENCE)[0];
    let middle = 50.0 + n / 2.0;
    let high = 50.0 + n;
    let [l, a, b] = lab(rgb(color));
    let i = l * (100.0 - n) / 100.0 + n;
    let l = if lab(other)[0] > middle {
        let i = i.min(2.0 * middle - i);
        n + (i - n) * (50.0 - n) / (middle - n)
    } else {
        let i = i.max(2.0 * middle - i);
        100.0 - (100.0 - i) * (100.0 - high) / (100.0 - middle)
    };
    let [r, g, b] = from_lab([l, a, b]);
    Color::new([r as f32, g as f32, b as f32, color.components[3]])
}

/// Gives a color as `#rrggbb`.
pub(crate) fn hex(color: Color) -> String {
    let [r, g, b, _] = color.to_rgba8().to_u8_array();
    format!("#{r:02x}{g:02x}{b:02x}")
}

/// OKLab lightness of a color, from 0 to 1.
fn lightness(color: Color) -> f32 {
    color.convert::<Oklab>().components[0]
}

/// How a mail asks to be shown in dark mode, as Spark reads it from the HTML.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub(crate) enum Scheme {
    /// No word on it: the colors go through [`text`] and [`background`].
    #[default]
    Map,
    /// The mail declares a dark color scheme (`supported-color-schemes` or `color-scheme` meta with "dark"): it keeps
    /// its own colors.
    Own,
    /// The mail is light only (a `prefers-color-scheme` sheet, `X-UA-Compatible` without dark support, Amazon or
    /// Apple marketing mail): it keeps its colors on a white paper.
    Light,
}

/// Reads the [`Scheme`] of a mail from its DOM.
pub(crate) fn scheme(dom: &markup5ever_rcdom::RcDom) -> Scheme {
    use super::dom::{attr, tag, text_content};
    let mut dark_meta = false;
    let mut dark_css = false;
    let mut light = false;
    let mut x_ua = false;
    let mut stack = vec![dom.document.clone()];
    while let Some(node) = stack.pop() {
        stack.extend(node.children.borrow().iter().cloned());
        let lower = |name: &str| attr(&node, name).unwrap_or_default().to_ascii_lowercase();
        match tag(&node) {
            Some("meta") => {
                let name = lower("name");
                dark_meta |= (name == "supported-color-schemes" || name == "color-scheme")
                    && lower("content").contains("dark");
                x_ua |= lower("http-equiv") == "x-ua-compatible";
            }
            Some("style" | "link") if lower("media").contains("prefers-color-scheme") => {
                light = true;
            }
            Some("style") => {
                let css = text_content(&node).to_ascii_lowercase();
                dark_css |= css.match_indices("color-scheme").any(|(at, _)| {
                    css[at..]
                        .split([';', '}'])
                        .next()
                        .is_some_and(|rule| rule.contains("dark"))
                });
            }
            Some("img") if lower("src").contains("ssl-images-amazon") => light = true,
            _ => {}
        }
        light |= matches!(lower("id").as_str(), "aapl-desktop" | "aapl-mobile");
    }
    if dark_meta {
        Scheme::Own
    } else if light || (x_ua && !dark_css) {
        Scheme::Light
    } else {
        Scheme::Map
    }
}

/// Tells how the mail paints its own paper, from the opaque fills of its drawing.
///
/// Samples a 16 x 16 grid over the first `min(height, 2000)` CSS px. Each sample takes the last opaque fill that
/// covers it. The root background covers everything.
///
/// Gives whether the mail has a background of its own (at least half the samples are on a fill), and the paper of
/// mail that is already dark: when at least half the samples have an OKLab lightness below 0.4, the dark color that
/// comes most often, so a dark wrapper table in a clear body gets no white frame. Without a fill, a sample is on the
/// white paper.
pub(crate) fn own_paper(fills: &[(Rect, Color)], width: f32, height: f32) -> (bool, Option<Color>) {
    let height = height.min(SAMPLE_HEIGHT);
    let step = |size: f32, i: usize| f64::from((i as f32 + 0.5) * size / GRID as f32);
    let mut covered = 0usize;
    let mut dark: Vec<([u8; 4], usize)> = Vec::new();
    for row in 0..GRID {
        for column in 0..GRID {
            let point = kurbo::Point::new(step(width, column), step(height, row));
            let fill = fills.iter().rev().find(|(rect, _)| rect.contains(point));
            covered += usize::from(fill.is_some());
            let color = fill.map_or(Color::WHITE, |&(_, color)| color);
            if lightness(color) < DARK_L {
                let key = color.to_rgba8().to_u8_array();
                match dark.iter_mut().find(|(k, _)| *k == key) {
                    Some((_, count)) => *count += 1,
                    None => dark.push((key, 1)),
                }
            }
        }
    }
    let samples: usize = dark.iter().map(|(_, count)| count).sum();
    let own_dark = (samples * 2 >= GRID * GRID).then(|| {
        dark.iter()
            .max_by_key(|(_, count)| *count)
            .map_or_else(paper, |&([r, g, b, _], _)| Color::from_rgb8(r, g, b))
    });
    (covered * 2 >= GRID * GRID, own_dark)
}

/// A gradient with every stop through [`text`]. `None` for other paints.
fn mapped_gradient(paint: &PaintRef<'_>) -> Option<Gradient> {
    let Paint::Gradient(gradient) = paint else {
        return None;
    };
    let mut gradient = (*gradient).clone();
    for stop in gradient.stops.0.iter_mut() {
        stop.color = DynamicColor::from_alpha_color(text(stop.color.to_alpha_color::<Srgb>()));
    }
    Some(gradient)
}

/// The paint with its color mapped. A gradient takes `gradient` from [`mapped_gradient`]. Images and other paints do
/// not change.
fn recolor<'b>(paint: PaintRef<'b>, gradient: &'b Option<Gradient>) -> PaintRef<'b> {
    match (paint, gradient) {
        (Paint::Solid(color), _) => Paint::Solid(text(color)),
        (Paint::Gradient(_), Some(gradient)) => Paint::Gradient(gradient),
        (paint, _) => paint,
    }
}

/// A [`PaintScene`] that forwards every call to the wrapped scene with every color through [`text`]. Images keep their
/// pixels.
///
/// The drawing maps its own colors as it paints. It uses this scene only for inline `<svg>` of the mail, which
/// anyrender_svg paints, so its vector art turns dark as the rest of the mail.
pub(crate) struct DarkScene<'s, S: PaintScene> {
    inner: &'s mut S,
}

impl<'s, S: PaintScene> DarkScene<'s, S> {
    /// Wraps a scene.
    pub(crate) fn new(inner: &'s mut S) -> Self {
        Self { inner }
    }
}

impl<S: PaintScene> RenderContext for DarkScene<'_, S> {
    fn try_register_custom_resource(
        &mut self,
        resource: Box<dyn Any>,
    ) -> Result<ResourceId, RegisterResourceError> {
        self.inner.try_register_custom_resource(resource)
    }

    fn unregister_resource(&mut self, resource_id: ResourceId) {
        self.inner.unregister_resource(resource_id);
    }

    fn renderer_specific_context(&self) -> Option<Box<dyn Any>> {
        self.inner.renderer_specific_context()
    }
}

impl<S: PaintScene> PaintScene for DarkScene<'_, S> {
    fn reset(&mut self) {
        self.inner.reset();
    }

    fn push_layer(
        &mut self,
        fill: Fill,
        blend: impl Into<BlendMode>,
        alpha: f32,
        transform: Affine,
        clip: &impl Shape,
        filter: Option<Arc<Filter>>,
        backdrop_filter: Option<Arc<Filter>>,
    ) {
        self.inner
            .push_layer(fill, blend, alpha, transform, clip, filter, backdrop_filter);
    }

    fn push_clip_layer(&mut self, fill: Fill, transform: Affine, clip: &impl Shape) {
        self.inner.push_clip_layer(fill, transform, clip);
    }

    fn push_mask_layer(
        &mut self,
        fill: Fill,
        mode: MaskMode,
        transform: Affine,
        clip: &impl Shape,
    ) {
        self.inner.push_mask_layer(fill, mode, transform, clip);
    }

    fn pop_layer(&mut self) {
        self.inner.pop_layer();
    }

    fn stroke<'a>(
        &mut self,
        style: &Stroke,
        transform: Affine,
        brush: impl Into<PaintRef<'a>>,
        brush_transform: Option<Affine>,
        shape: &impl Shape,
        anti_aliasing: AntiAliasing,
    ) {
        let brush = brush.into();
        let gradient = mapped_gradient(&brush);
        self.inner.stroke(
            style,
            transform,
            recolor(brush, &gradient),
            brush_transform,
            shape,
            anti_aliasing,
        );
    }

    fn fill<'a>(
        &mut self,
        style: Fill,
        transform: Affine,
        brush: impl Into<PaintRef<'a>>,
        brush_transform: Option<Affine>,
        shape: &impl Shape,
        anti_aliasing: AntiAliasing,
    ) {
        let brush = brush.into();
        let gradient = mapped_gradient(&brush);
        self.inner.fill(
            style,
            transform,
            recolor(brush, &gradient),
            brush_transform,
            shape,
            anti_aliasing,
        );
    }

    fn draw_glyphs<'a, 's: 'a>(
        &'s mut self,
        font: &'a FontData,
        font_size: f32,
        pixel_snap: GlyphPixelSnap,
        normalized_coords: &'a [NormalizedCoord],
        embolden: Vec2,
        style: impl Into<StyleRef<'a>>,
        brush: impl Into<PaintRef<'a>>,
        brush_alpha: f32,
        transform: Affine,
        glyph_transform: Option<Affine>,
        glyphs: impl Iterator<Item = Glyph> + Clone,
        anti_aliasing: AntiAliasing,
    ) {
        // Both convert here, so the call below can take the shorter life of the mapped gradient.
        let (style, brush): (StyleRef<'a>, PaintRef<'a>) = (style.into(), brush.into());
        let gradient = mapped_gradient(&brush);
        self.inner.draw_glyphs(
            font,
            font_size,
            pixel_snap,
            normalized_coords,
            embolden,
            style,
            recolor(brush, &gradient),
            brush_alpha,
            transform,
            glyph_transform,
            glyphs,
            anti_aliasing,
        );
    }

    fn draw_box_shadow(
        &mut self,
        transform: Affine,
        box_shape: &NonUniformRoundedRect,
        offset: Vec2,
        spread: f64,
        std_dev: f64,
        color: Color,
        kind: BoxShadowKind,
    ) {
        self.inner.draw_box_shadow(
            transform,
            box_shape,
            offset,
            spread,
            std_dev,
            text(color),
            kind,
        );
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn rgb(hex: u32) -> Color {
        Color::from_rgb8((hex >> 16) as u8, (hex >> 8) as u8, hex as u8)
    }

    fn rgb8(color: Color) -> [u8; 3] {
        let [r, g, b, _] = color.to_rgba8().to_u8_array();
        [r, g, b]
    }

    fn near(actual: [u8; 3], expected: [u8; 3], tolerance: u8) -> bool {
        actual
            .iter()
            .zip(expected)
            .all(|(a, e)| a.abs_diff(e) <= tolerance)
    }

    /// Lab lightness of a color, 0 to 100.
    fn lab_l(color: Color) -> f64 {
        lab(super::rgb(color))[0]
    }

    /// Black text becomes white, and a white page under it the paper near the reference (Lab L about 12.65).
    #[test]
    fn white_maps_to_paper_and_black_to_light_text() {
        assert_eq!(hex(text(Color::BLACK)), "#ffffff");
        let paper = lab_l(paper());
        assert!((paper - 12.65).abs() < 0.5, "paper L {paper}");
        assert!(near(rgb8(super::paper()), [0x1f; 3], 2));
    }

    /// Only the lightness changes: the Lab hue angle stays.
    #[test]
    fn hue_is_kept() {
        for color in [0xe8f0fe, 0xfce8e6, 0xe6f4ea] {
            let hue = |c: Color| {
                let [_, a, b] = lab(super::rgb(c));
                b.atan2(a).to_degrees()
            };
            let before = hue(rgb(color));
            let after = hue(background(rgb(color), Color::WHITE));
            let diff = (before - after).rem_euclid(360.0);
            let diff = diff.min(360.0 - diff);
            assert!(diff < 3.0, "#{color:06x}: hue {before} -> {after}");
        }
    }

    /// Dark grays become light text in reverse order: darker text comes out lighter, from 62.65 to 100.
    #[test]
    fn lightness_order_is_reversed_and_kept() {
        let lights: Vec<f64> = (0..=90u8)
            .map(|v| lab_l(text(Color::from_rgb8(v, v, v))))
            .collect();
        assert!(
            lights.windows(2).all(|pair| pair[1] <= pair[0] + 1e-9),
            "{lights:?}"
        );
        assert!(
            lights.iter().all(|l| (62.0..=100.01).contains(l)),
            "{lights:?}"
        );
    }

    /// Alpha stays, and the channels stay in the gamut.
    #[test]
    fn alpha_is_kept_and_out_of_gamut_chroma_is_lowered() {
        let color = text(Color::from_rgba8(0, 0, 255, 128));
        assert_eq!(
            color.components[3],
            Color::from_rgba8(0, 0, 255, 128).components[3]
        );
        assert!(
            color.components[..3]
                .iter()
                .all(|v| (0.0..=1.0).contains(v))
        );
    }

    /// The white label of a saturated button reads on it, so both keep their colors.
    #[test]
    fn light_label_on_saturated_button_keeps_its_color() {
        let blue = rgb(0x1a73e8);
        let label = text(Color::WHITE);
        assert_eq!(hex(label), "#ffffff");
        assert_eq!(hex(background(blue, label)), "#1a73e8");
        // A pale background under the same light label gets dark.
        assert!(lab_l(background(rgb(0xe8f0fe), label)) <= 50.0);
    }

    #[test]
    fn own_paper_from_fills() {
        // No fill: transparent paper, not dark.
        assert_eq!(own_paper(&[], 300.0, 300.0), (false, None));
        // A small button does not make a background.
        let button = (Rect::new(10.0, 10.0, 60.0, 30.0), rgb(0x1a73e8));
        assert_eq!(own_paper(&[button], 300.0, 300.0), (false, None));
        // A light wrapper covers the mail: its own background, not dark.
        let light = (Rect::new(0.0, 0.0, 300.0, 300.0), rgb(0xf4f4f4));
        assert_eq!(own_paper(&[light], 300.0, 300.0), (true, None));
        // A dark wrapper: dark paper of its color.
        let dark = (Rect::new(0.0, 0.0, 300.0, 300.0), rgb(0x111111));
        let (own, paper) = own_paper(&[light, dark], 300.0, 300.0);
        assert!(own);
        assert_eq!(paper.map(hex).as_deref(), Some("#111111"));
    }

    /// `#333` body text becomes a light gray (Lab L about 84.2), as in Spark; light text keeps its color.
    #[test]
    fn dark_gray_text_gets_near_white() {
        let gray = lab_l(text(rgb(0x333333)));
        assert!((gray - 84.2).abs() < 1.0, "{gray}");
        for color in [0xffffff, 0xdddddd, 0xffcc00] {
            assert_eq!(hex(text(rgb(color))), hex(rgb(color)));
        }
    }

    /// A dark button with a white label keeps both colors: the pair reads already.
    #[test]
    fn dark_button_keeps_its_colors() {
        let label = text(Color::WHITE);
        assert_eq!(hex(background(rgb(0x222222), label)), "#222222");
        assert_eq!(hex(background(rgb(0x3e3e3e), label)), "#3e3e3e");
    }

    /// The near-white backgrounds of a newsletter (page, card, header) under black text all land near the paper.
    #[test]
    fn near_white_backgrounds_stay_close() {
        let light = text(Color::BLACK);
        let shades =
            [0xffffff, 0xf7f7f7, 0xededed, 0xdadada].map(|hex| lab_l(background(rgb(hex), light)));
        assert!(
            shades.windows(2).all(|pair| pair[0] <= pair[1]),
            "{shades:?}"
        );
        assert!(shades[3] - shades[0] < 10.0, "{shades:?}");
    }

    /// Light backgrounds under dark text get dark, and white is the paper.
    #[test]
    fn light_backgrounds_get_dark() {
        let light = text(Color::BLACK);
        assert!(near(
            rgb8(background(Color::WHITE, light)),
            rgb8(paper()),
            1
        ));
        assert!(lab_l(background(rgb(0xf2f2f2), light)) < 25.0);
        // A dark background under light text keeps its color.
        assert_eq!(hex(background(rgb(0x111111), light)), "#111111");
    }

    /// The scheme of a mail from its HTML: dark meta keeps its own colors; light-only mail stays light.
    #[test]
    fn schemes() {
        let of = |html: &str| scheme(&super::super::dom::parse(html));
        assert_eq!(of("<p>Hi</p>"), Scheme::Map);
        assert_eq!(
            of(r#"<meta name="supported-color-schemes" content="light dark"><p>Hi</p>"#),
            Scheme::Own
        );
        assert_eq!(
            of(r#"<meta name="color-scheme" content="dark"><p>Hi</p>"#),
            Scheme::Own
        );
        assert_eq!(
            of(r#"<style media="(prefers-color-scheme: dark)">p{}</style><p>Hi</p>"#),
            Scheme::Light
        );
        assert_eq!(
            of(r#"<meta http-equiv="X-UA-Compatible" content="IE=edge"><p>Hi</p>"#),
            Scheme::Light
        );
        assert_eq!(
            of(concat!(
                r#"<meta http-equiv="X-UA-Compatible" content="IE=edge">"#,
                r#"<style>:root{color-scheme:light dark}</style><p>Hi</p>"#
            )),
            Scheme::Map
        );
        assert_eq!(
            of(r#"<img src="https://images.example/ssl-images-amazon/a.png">"#),
            Scheme::Light
        );
        assert_eq!(of(r#"<div id="aapl-desktop">Hi</div>"#), Scheme::Light);
    }
}
