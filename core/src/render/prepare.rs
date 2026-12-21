//! Turns a parsed message into safe HTML for the renderer (html5ever and litehtml).

use std::cell::{Cell, RefCell};
use std::fmt::Write;

use base64::Engine;
use base64::engine::general_purpose::STANDARD;
use lol_html::html_content::ContentType;
use lol_html::{RewriteStrSettings, element, rewrite_str, text};

use mail_parser::html_to_text;

use super::lite::BLOCKED_SCHEME;
use crate::mime::{Inline, Parsed};

/// Elements that load content or run code. The rewriter removes them with their content.
/// A browser parser parses `noscript` content as elements, but the rewriter sees only text there. So it must go too.
const REMOVED_ELEMENTS: &str =
    "script, noscript, iframe, frame, frameset, object, embed, applet, link";

/// HTML ready for `RenderedDoc::new`.
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct Prepared {
    /// The safe HTML.
    pub html: String,
    /// The message references remote images.
    pub has_remote_images: bool,
    /// The text/plain part of the sender: the document shows it when the HTML is too big. See `render::too_big`.
    pub text: Option<String>,
    /// True to measure the text with DirectWrite, for the Direct2D presenter of the app. The tiles then draw
    /// no text.
    pub direct_write: bool,
}

/// Makes safe HTML from a message.
///
/// Plain text goes into a `<pre>` with links. Scripts, event attributes, frames and form actions are removed.
/// Image URLs stay only as `data:`, resolved `cid:`, and `http`/`https` when `show_images` is true.
/// The result starts with `<!DOCTYPE html>`, so the parser always uses HTML mode. See [`html_doctype`].
pub fn to_html(p: &Parsed, show_images: bool) -> Prepared {
    let prepared = rewrite(p, show_images);
    Prepared {
        html: html_doctype(&prepared.html),
        ..prepared
    }
}

/// The longest side in pixels that a blocked image with one side known guesses for the other side.
const PLACEHOLDER_SIDE: u32 = 24;

/// The size of the placeholder of a blocked image of which `width` or `height` is known: the image's own size, else
/// a size of the same shape that a browser would guess for a small image.
fn placeholder_size(width: Option<u32>, height: Option<u32>) -> Option<(u32, u32)> {
    match (width, height) {
        (Some(w), Some(h)) => Some((w, h)),
        (Some(w), None) => Some((w, w.min(PLACEHOLDER_SIDE))),
        (None, Some(h)) => Some((h.min(PLACEHOLDER_SIDE), h)),
        (None, None) => None,
    }
}

/// True for the alt text of an emoji or a symbol drawn as an image: a few characters, none of them a letter or a digit.
fn is_glyph(alt: &str) -> bool {
    !alt.is_empty() && alt.chars().count() <= 8 && !alt.chars().any(char::is_alphanumeric)
}

/// The URL of the placeholder of a blocked remote image of `width` x `height` CSS px. The renderer sizes the image
/// with it and paints a see-through gray over its box, or nothing when the placeholder is not `visible`.
fn placeholder(width: u32, height: u32, visible: bool) -> String {
    let clear = if visible { "" } else { ":clear" };
    format!("{BLOCKED_SCHEME}{width}x{height}{clear}")
}

/// [`to_html`] without the doctype step: the doctype of the sender stays.
pub(crate) fn rewrite(p: &Parsed, show_images: bool) -> Prepared {
    let source = match (&p.html, &p.text) {
        (Some(html), _) => html.clone(),
        (None, Some(text)) => plain_to_html(text),
        (None, None) => String::new(),
    };
    let urls = Urls {
        inline: &p.inline,
        show_images,
        remote: Cell::new(false),
    };
    let style_text = RefCell::new(String::new());

    let settings = RewriteStrSettings::new()
        .append_element_content_handler(element!(REMOVED_ELEMENTS, |el| {
            el.remove();
            Ok(())
        }))
        .append_element_content_handler(element!("meta", |el| {
            let refresh = el
                .get_attribute("http-equiv")
                .is_some_and(|v| v.trim().eq_ignore_ascii_case("refresh"));
            if refresh {
                el.remove();
            }
            Ok(())
        }))
        // A blocked remote image with a size shows a gray placeholder of that size, so the layout stays as it is with
        // the image. A tracking pixel keeps its space, but shows no gray. Without a size, as in a browser, the image
        // shows its alt text. A zero-size image, and an image with no size and no alt text, show nothing. An emoji or
        // a symbol drawn as an image always shows its alt text, the character.
        .append_element_content_handler(element!("img", |el| {
            let src = el.get_attribute("src").unwrap_or_default();
            // Only this handler writes a placeholder URL, never the mail.
            if src
                .trim_start()
                .to_ascii_lowercase()
                .starts_with(BLOCKED_SCHEME)
            {
                el.remove_attribute("src");
                return Ok(());
            }
            if show_images || !is_remote(&src) {
                return Ok(());
            }
            urls.remote.set(true);
            let alt = el.get_attribute("alt").unwrap_or_default();
            let alt = alt.trim();
            // The attribute value keeps its entities, so only the tag brackets need escapes.
            let alt_html = alt.replace('<', "&lt;").replace('>', "&gt;");
            if is_glyph(html_to_text(alt).trim()) {
                el.replace(&alt_html, ContentType::Html);
                return Ok(());
            }
            // A size in pixels, from the style first as in a browser: its last declaration wins. A percent or an em
            // size is not one.
            let style = el.get_attribute("style").unwrap_or_default();
            let declared = |name: &str| {
                style.rsplit(';').find_map(|declaration| {
                    let (property, value) = declaration.split_once(':')?;
                    property
                        .trim()
                        .eq_ignore_ascii_case(name)
                        .then(|| value.split('!').next().unwrap_or_default().to_owned())
                })
            };
            let pixels = |value: String| {
                value
                    .trim()
                    .trim_end_matches("px")
                    .parse::<f64>()
                    .ok()
                    .filter(|v| v.is_finite() && *v >= 0.0)
                    .map(|v| v.round() as u32)
            };
            let attribute = |name: &str| el.get_attribute(name).and_then(pixels);
            let styled = |name: &str| declared(name).and_then(pixels);
            let (width, height) = (
                styled("width").or_else(|| attribute("width")),
                styled("height").or_else(|| attribute("height")),
            );
            if width == Some(0) || height == Some(0) {
                el.remove();
                return Ok(());
            }
            // With both attributes, they are the size of the image, and the styles scale it as they would the image.
            let size = match (attribute("width"), attribute("height")) {
                (Some(w), Some(h)) => Some((w, h)),
                _ => placeholder_size(width, height),
            };
            let Some((w, h)) = size else {
                el.replace(&alt_html, ContentType::Html);
                return Ok(());
            };
            // A box of a pixel or two (a tracking pixel or a spacer line) shows no gray.
            let visible = w > 2 && h > 2;
            el.set_attribute("src", &placeholder(w, h, visible))?;
            Ok(())
        }))
        .append_element_content_handler(element!("*", |el| {
            let tag = el.tag_name();
            let names: Vec<String> = el.attributes().iter().map(|a| a.name()).collect();
            for name in names {
                let value = el.get_attribute(&name).unwrap_or_default();
                let kept = match name.as_str() {
                    n if n.starts_with("on") => None,
                    "action" | "formaction" => None,
                    // The placeholder of a blocked image, which the img handler wrote.
                    "src" if tag == "img" && value.starts_with(BLOCKED_SCHEME) => continue,
                    "src" | "background" | "poster" => urls.image(&value),
                    "href" | "xlink:href" if !matches!(tag.as_str(), "a" | "area") => {
                        urls.image(&value)
                    }
                    "srcset" => urls.srcset(&value),
                    "style" => Some(urls.css(&value.replace("&quot;", "'"))),
                    _ => continue,
                };
                match kept {
                    Some(kept) => el.set_attribute(&name, &kept)?,
                    None => el.remove_attribute(&name),
                }
            }
            Ok(())
        }))
        // The rewriter can split the text of a style element into chunks. Collect them, then write the result once.
        .append_element_content_handler(text!("style", |chunk| {
            style_text.borrow_mut().push_str(chunk.as_str());
            if chunk.last_in_text_node() {
                let css = urls.css(&style_text.take());
                chunk.replace(&css, ContentType::Html);
            } else {
                chunk.remove();
            }
            Ok(())
        }));

    // Strict mode stops on HTML that the rewriter cannot parse with certainty. Then show the text only.
    let html = rewrite_str(&source, settings).unwrap_or_else(|_| {
        let text = p.text.clone().unwrap_or_else(|| html_to_text(&source));
        plain_to_html(&text)
    });
    Prepared {
        html,
        has_remote_images: urls.remote.get(),
        text: p.text.clone(),
        direct_write: false,
    }
}

/// Puts `<!DOCTYPE html>` in front of `html`, after it removes a leading BOM, white space, and all leading
/// `<?xml …?>` and `<!DOCTYPE …>` declarations (any case).
///
/// A browser parses a document as XML when it starts with `<?xml`, with an XHTML doctype, or with the XHTML namespace
/// on `<html>`. Mail is always HTML, and the XML parser loses mail with unclosed tags. This keeps the HTML
/// parser always.
pub fn html_doctype(html: &str) -> String {
    let mut rest = html.trim_start_matches('\u{feff}');
    loop {
        rest = rest.trim_start();
        let lower = rest.get(..9).unwrap_or(rest).to_ascii_lowercase();
        if !(lower.starts_with("<?xml") || lower.starts_with("<!doctype")) {
            break;
        }
        rest = rest.find('>').map_or("", |end| &rest[end + 1..]);
    }
    format!("<!DOCTYPE html>\n{rest}")
}

/// True for an `http` or `https` URL.
fn is_remote(url: &str) -> bool {
    url.trim()
        .split_once(':')
        .is_some_and(|(scheme, _)| matches!(scheme.to_ascii_lowercase().as_str(), "http" | "https"))
}

/// Decides which image URLs stay in the HTML.
struct Urls<'p> {
    inline: &'p [Inline],
    show_images: bool,
    remote: Cell<bool>,
}

impl Urls<'_> {
    /// Returns the URL to keep, or `None` to remove it. Records remote URLs.
    fn image(&self, url: &str) -> Option<String> {
        let url = url.trim();
        let (scheme, rest) = url.split_once(':')?;
        match scheme.to_ascii_lowercase().as_str() {
            "data" => Some(url.to_owned()),
            "cid" => {
                let cid = rest.trim_matches(['<', '>']);
                let part = self.inline.iter().find(|part| part.cid == cid)?;
                Some(format!(
                    "data:{};base64,{}",
                    safe_mime(&part.mime),
                    STANDARD.encode(&part.data)
                ))
            }
            "http" | "https" => {
                self.remote.set(true);
                self.show_images.then(|| url.to_owned())
            }
            _ => None,
        }
    }

    /// Filters a `srcset` value. Returns `None` when one candidate is not allowed.
    fn srcset(&self, value: &str) -> Option<String> {
        let kept: Vec<Option<String>> = srcset_candidates(value)
            .into_iter()
            .map(|(url, descriptor)| {
                let url = self.image(url)?;
                Some(format!("{url} {descriptor}").trim_end().to_owned())
            })
            .collect();
        let kept: Option<Vec<String>> = kept.into_iter().collect();
        kept.map(|candidates| candidates.join(", "))
    }

    /// Removes `@import` rules and filters every `url()` in a style sheet or a `style` attribute.
    fn css(&self, css: &str) -> String {
        let css = remove_imports(&drop_unsafe_parts(css));
        // ASCII lowercase keeps every byte position, so positions in `lower` are valid in `css`.
        let lower = css.to_ascii_lowercase();
        let mut out = String::with_capacity(css.len());
        let mut done = 0;
        while let Some(found) = lower[done..].find("url(") {
            let start = done + found;
            out.push_str(&css[done..start]);
            let body = &css[start + 4..];
            let quoted = body.trim_start();
            let (url, after) = match quoted.chars().next() {
                Some(quote @ ('"' | '\'')) => {
                    let inner = &quoted[1..];
                    let close = inner.find(quote).unwrap_or(inner.len());
                    (&inner[..close], &inner[close..])
                }
                _ => {
                    let close = quoted.find(')').unwrap_or(quoted.len());
                    (&quoted[..close], &quoted[close..])
                }
            };
            match self.image(url) {
                Some(url) => {
                    let _ = write!(out, "url(\"{}\")", url.replace('"', "%22"));
                }
                None => out.push_str("none"),
            }
            // `after` runs to the end of `css`, so its length gives its position.
            done = after
                .find(')')
                .map_or(css.len(), |i| css.len() - after.len() + i + 1);
        }
        out.push_str(&css[done..]);
        out
    }
}

/// Splits a `srcset` value into `(url, descriptor)` pairs, as the HTML standard does.
fn srcset_candidates(value: &str) -> Vec<(&str, &str)> {
    let mut candidates = Vec::new();
    let mut rest = value;
    loop {
        rest = rest.trim_start_matches(|c: char| c.is_whitespace() || c == ',');
        if rest.is_empty() {
            return candidates;
        }
        let end = rest.find(char::is_whitespace).unwrap_or(rest.len());
        let (url, after) = rest.split_at(end);
        if url.ends_with(',') {
            candidates.push((url.trim_end_matches(','), ""));
            rest = after;
        } else {
            let end = after.find(',').unwrap_or(after.len());
            candidates.push((url, after[..end].trim()));
            rest = &after[end..];
        }
    }
}

/// Removes each declaration or rule part that has a CSS escape or an `image-set()`.
///
/// Escapes can hide `url(` and `@import` from the filter. `image-set()` loads URLs from plain strings.
/// The parts end at `;`, `{` and `}`.
fn drop_unsafe_parts(css: &str) -> String {
    let mut out = String::with_capacity(css.len());
    let keep = |part: &str, out: &mut String| {
        let lower = part.to_ascii_lowercase();
        if !part.contains('\\') && !lower.contains("image-set(") {
            out.push_str(part);
        }
    };
    let mut start = 0;
    for (i, c) in css
        .char_indices()
        .filter(|(_, c)| matches!(c, ';' | '{' | '}'))
    {
        keep(&css[start..i], &mut out);
        out.push(c);
        start = i + 1;
    }
    keep(&css[start..], &mut out);
    out
}

/// Returns a media type that is safe in a `data:` URL, or `application/octet-stream`.
fn safe_mime(mime: &str) -> String {
    let mime = mime.trim().to_ascii_lowercase();
    let token = |s: &str| {
        !s.is_empty()
            && s.chars()
                .all(|c| c.is_ascii_alphanumeric() || matches!(c, '.' | '+' | '-'))
    };
    match mime.split_once('/') {
        Some((kind, sub)) if token(kind) && token(sub) => mime,
        _ => "application/octet-stream".to_owned(),
    }
}

/// Removes every `@import` rule, up to and including its `;`.
fn remove_imports(css: &str) -> String {
    let lower = css.to_ascii_lowercase();
    let mut out = String::with_capacity(css.len());
    let mut done = 0;
    while let Some(found) = lower[done..].find("@import") {
        let start = done + found;
        out.push_str(&css[done..start]);
        done = lower[start..]
            .find(';')
            .map_or(css.len(), |i| start + i + 1);
    }
    out.push_str(&css[done..]);
    out
}

/// Escapes plain text into a `<pre>` block and makes `http` and `https` URLs into links. The result starts with
/// `<!DOCTYPE html>`.
pub(crate) fn plain_to_html(text: &str) -> String {
    let mut out = String::from(
        "<!DOCTYPE html>\n<pre style=\"white-space:pre-wrap;overflow-wrap:anywhere;font-family:inherit\">",
    );
    let mut rest = text;
    while let Some(start) = ["https://", "http://"]
        .iter()
        .filter_map(|p| rest.find(p))
        .min()
    {
        out.push_str(&escape(&rest[..start]));
        let link = &rest[start..];
        let end = link
            .find(|c: char| c.is_whitespace() || matches!(c, '<' | '>' | '"'))
            .unwrap_or(link.len());
        // Punctuation at the end usually ends the sentence, not the URL.
        let url = link[..end].trim_end_matches(['.', ',', ';', ':', '!', '?', ')', ']', '\'']);
        rest = &link[url.len()..];
        let url = escape(url);
        let _ = write!(out, "<a href=\"{url}\">{url}</a>");
    }
    out.push_str(&escape(rest));
    out.push_str("</pre>");
    out
}

/// Escapes the HTML special characters of a text.
pub(crate) fn escape(text: &str) -> String {
    text.replace('&', "&amp;")
        .replace('<', "&lt;")
        .replace('>', "&gt;")
        .replace('"', "&quot;")
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::mime::Inline;

    fn html(body: &str) -> Parsed {
        Parsed {
            html: Some(body.into()),
            ..Parsed::default()
        }
    }

    #[test]
    fn prepare_removes_scripts_and_on_attributes() {
        let out = to_html(
            &html(r#"<p onclick="x()" ONLOAD="y()">Hi</p><script>alert(1)</script>"#),
            false,
        )
        .html;
        assert!(out.contains("Hi"));
        assert!(!out.to_lowercase().contains("onclick"));
        assert!(!out.to_lowercase().contains("onload"));
        assert!(!out.contains("<script"));
        assert!(!out.contains("alert"));
    }

    #[test]
    fn prepare_removes_unsafe_elements() {
        let out = to_html(
            &html(concat!(
                r#"<link rel="stylesheet" href="https://t.example/a.css">"#,
                r#"<meta http-equiv="refresh" content="0;url=https://t.example">"#,
                r#"<iframe src="https://t.example"></iframe><object data="x"></object><embed src="x">"#,
                r#"<form action="https://t.example/post"><input name="a"></form>"#,
                r#"<style>p{color:red}</style>"#,
            )),
            true,
        )
        .html;
        for gone in [
            "<link", "refresh", "<iframe", "<object", "<embed", "action=",
        ] {
            assert!(!out.contains(gone), "{gone} in {out}");
        }
        assert!(out.contains("<form"));
        assert!(out.contains("p{color:red}"));
    }

    #[test]
    fn prepare_inlines_cid_images_as_data_uris() {
        let p = Parsed {
            inline: vec![Inline {
                cid: "logo1".into(),
                mime: "image/png".into(),
                data: vec![1, 2, 3],
            }],
            ..html(r#"<img src="cid:logo1"><img src="cid:missing">"#)
        };
        let out = to_html(&p, false);
        assert!(out.html.contains(r#"src="data:image/png;base64,AQID""#));
        assert!(!out.html.contains("cid:"));
        assert!(!out.has_remote_images);
    }

    #[test]
    fn prepare_blocks_remote_images_and_reports_them() {
        let p = html(concat!(
            r#"<img src="https://t.example/p.gif" srcset="https://t.example/p2.gif 2x">"#,
            r#"<div style="background:url('http://t.example/bg.png') red">x</div>"#,
            r#"<style>body{background-image:url(https://t.example/b.png)}</style>"#,
        ));
        let blocked = to_html(&p, false);
        assert!(blocked.has_remote_images);
        assert!(!blocked.html.contains("t.example"), "{}", blocked.html);
        assert!(blocked.html.contains("red"));

        let shown = to_html(&p, true);
        assert!(shown.has_remote_images);
        assert!(shown.html.contains(r#"src="https://t.example/p.gif""#));
        assert!(shown.html.contains("https://t.example/p2.gif 2x"));
        assert!(shown.html.contains("http://t.example/bg.png"));
        assert!(shown.html.contains("https://t.example/b.png"));

        assert!(!to_html(&html("<p>no images</p>"), false).has_remote_images);
    }

    #[test]
    fn prepare_replaces_blocked_image_with_placeholder() {
        let p = html(
            r#"<p>a<img src="https://t.example/p.gif" alt="Logo &amp; <b>" width="600" height="200">b</p>"#,
        );
        let blocked = to_html(&p, false);
        assert!(blocked.has_remote_images);
        assert!(!blocked.html.contains("t.example"), "{}", blocked.html);
        let logo = placeholder(600, 200, true);
        assert!(
            blocked.html.contains(&format!(r#"<img src="{logo}""#)),
            "{}",
            blocked.html
        );

        let blocked = |img: &str| to_html(&html(img), false).html;
        for pixel in [
            r#"<img src="https://t.example/o.gif" width="0" height="0">"#,
            r#"<img src="https://t.example/o.gif" width="1" height="0">"#,
            r#"<img src="https://t.example/o.gif" alt="">"#,
        ] {
            assert!(!blocked(pixel).contains("<img"), "{}", blocked(pixel));
        }
        let cases = [
            (r#"width="600" height="300" alt="""#, (600, 300, true)),
            (r#"width="600" height="2" alt="""#, (600, 2, false)),
            (r#"width="1" height="1""#, (1, 1, false)),
            (r#"width="600" height="300""#, (600, 300, true)),
            (
                r#"alt="A" style="width:120px;height:40px !important""#,
                (120, 40, true),
            ),
            (r#"width="600.0" height="200" alt="A""#, (600, 200, true)),
            (
                r#"alt="A" style="width:100%;width:120px;height:40px""#,
                (120, 40, true),
            ),
            (r#"width="12" alt="icon""#, (12, 12, true)),
            (r#"width="600" alt="Hero""#, (600, PLACEHOLDER_SIDE, true)),
            (r#"height="40" alt="A""#, (PLACEHOLDER_SIDE, 40, true)),
            (r#"alt="Icon" style="height:20px""#, (20, 20, true)),
            (
                r#"width="600" height="200" alt="A" style="width:120px;height:40px !important""#,
                (600, 200, true),
            ),
        ];
        for (attributes, (w, h, visible)) in cases {
            let out = blocked(&format!(
                r#"<img src="https://t.example/a.png" {attributes}>"#
            ));
            assert!(
                out.contains(&placeholder(w, h, visible)),
                "{attributes}: {out}"
            );
        }
        // Without a size, the image shows its alt text, as in a browser.
        for attributes in [
            r#"alt="Sale &amp; more" style="width:100%;max-width:600px""#,
            r#"alt="Sale &amp; more" width="100%""#,
            r#"alt="Sale &amp; more" style="height:1.2em""#,
        ] {
            let out = blocked(&format!(
                r#"<p>x<img src="https://t.example/a.png" {attributes}>y</p>"#
            ));
            assert!(out.contains("xSale &amp; morey"), "{attributes}: {out}");
        }

        let shown = to_html(&p, true);
        assert!(
            shown.html.contains(r#"<img src="https://t.example/p.gif""#),
            "{}",
            shown.html
        );
    }

    /// A blocked emoji image shows its character. Mail cannot write a placeholder URL itself.
    #[test]
    fn blocked_emoji_shows_its_character_and_mail_cannot_fake_placeholders() {
        let emoji = to_html(
            &html(
                r#"<p>Thanks <img src="https://t.example/e.png" alt="😀" style="height:1.2em"></p>"#,
            ),
            false,
        );
        assert!(emoji.html.contains("Thanks 😀"), "{}", emoji.html);
        let entity = to_html(
            &html(
                r#"<p>Hi <img src="https://t.example/e.png" alt="&#128512;" width="20" height="20"></p>"#,
            ),
            false,
        );
        assert!(entity.html.contains("Hi &#128512;"), "{}", entity.html);
        for show in [false, true] {
            let fake = to_html(
                &html(concat!(
                    r#"<img src="leaf-blocked:10000x10000"><img src=" LEAF-BLOCKED:9x9">"#,
                    r#"<div style="background:url(leaf-blocked:5x5)" background="leaf-blocked:5x5">x</div>"#,
                )),
                show,
            );
            assert!(
                !fake.html.to_lowercase().contains("leaf-blocked"),
                "{}",
                fake.html
            );
        }
    }

    #[test]
    fn prepare_strips_file_urls_even_with_images_shown() {
        let out = to_html(
            &html(concat!(
                r#"<img src="file:///C:/secret.png" srcset="FILE:///C:/a.png 1x, https://t.example/b.png 2x">"#,
                r#"<td background="file:///C:/bg.png" style="background:url(file:///C:/c.png)">x</td>"#,
                r#"<style>p{background:url("file:///C:/d.png")}</style>"#,
                r#"<img src="relative.png"><img src="javascript:alert(1)">"#,
            )),
            true,
        )
        .html;
        let lower = out.to_lowercase();
        assert!(!lower.contains("file:"), "{out}");
        assert!(!lower.contains("relative.png"), "{out}");
        assert!(!lower.contains("javascript:"), "{out}");
    }

    #[test]
    fn prepare_removes_noscript_content() {
        let out = to_html(
            &html(concat!(
                r#"<noscript><iframe src="https://evil.example/page"></iframe>"#,
                r#"<img src="https://t.example/p.gif"><link rel=stylesheet href="https://t.example/a.css"></noscript>"#,
                "<p>kept</p>",
            )),
            false,
        )
        .html;
        assert!(
            !out.contains("noscript") && !out.contains("example"),
            "{out}"
        );
        assert!(out.contains("kept"));
    }

    #[test]
    fn prepare_drops_css_with_escapes_or_image_set() {
        let out = to_html(
            &html(concat!(
                r#"<div style="color:blue;background:\75 rl(file:///C:/x)">x</div>"#,
                r#"<style>@\69 mport "https://t.example/a.css"; p{background:image-set("https://t.example/x" 1x)} "#,
                r#"q{background:-webkit-image-set("https://t.example/y" 1x)} b{color:red}</style>"#,
            )),
            true,
        )
        .html;
        assert!(!out.contains('\\') && !out.contains("image-set"), "{out}");
        assert!(
            !out.contains("t.example") && !out.contains("file:"),
            "{out}"
        );
        assert!(
            out.contains("color:blue") && out.contains("b{color:red}"),
            "{out}"
        );
    }

    #[test]
    fn prepare_cleans_cid_media_type() {
        let p = Parsed {
            inline: vec![Inline {
                cid: "a".into(),
                mime: "image/x</style><img/src=x>".into(),
                data: vec![1, 2, 3],
            }],
            ..html(r#"<style>p{background:url(cid:a)}</style><img src="cid:a">"#)
        };
        let out = to_html(&p, false).html;
        assert!(!out.contains("<img/src"), "{out}");
        assert_eq!(
            out.matches("data:application/octet-stream;base64,AQID")
                .count(),
            2,
            "{out}"
        );
        let p = Parsed {
            inline: vec![Inline {
                mime: "IMAGE/SVG+XML".into(),
                ..p.inline[0].clone()
            }],
            ..p
        };
        assert!(
            to_html(&p, false)
                .html
                .contains("data:image/svg+xml;base64,")
        );
    }

    #[test]
    fn prepare_removes_css_import() {
        let out = to_html(
            &html(r#"<style>@import url(https://t.example/a.css); @IMPORT "x.css"; p{color:red}</style>"#),
            true,
        )
        .html;
        assert!(!out.to_lowercase().contains("@import"), "{out}");
        assert!(!out.contains("a.css") && !out.contains("x.css"), "{out}");
        assert!(out.contains("p{color:red}"));
    }

    #[test]
    fn xhtml_doctype_becomes_html() {
        let eml = include_bytes!("../../tests/fixtures/xhtml_body_style.eml");
        let out = to_html(&crate::mime::parse(eml), false).html;
        assert!(out.starts_with("<!DOCTYPE html>\n"), "{out}");
        assert!(!out.contains("XHTML") && !out.contains("<?xml"), "{out}");
        assert!(out.contains("Hello there"), "{out}");

        let xml = "<?xml version=\"1.0\"?>\n<!DOCTYPE html PUBLIC \"-//W3C//DTD XHTML 1.0 Strict//EN\" \"x.dtd\">\n<html><p>Hi</p></html>";
        let out = to_html(&html(xml), false).html;
        assert!(out.starts_with("<!DOCTYPE html>\n<html>"), "{out}");
        assert!(!out.contains("XHTML") && !out.contains("<?xml"), "{out}");

        assert_eq!(
            html_doctype("\u{feff} \r\n<!doctype HTML>\n<?XML x?><p>Hi</p>"),
            "<!DOCTYPE html>\n<p>Hi</p>"
        );

        let plain = Parsed {
            text: Some("Hi".into()),
            ..Parsed::default()
        };
        assert!(
            to_html(&plain, false)
                .html
                .starts_with("<!DOCTYPE html>\n<pre")
        );
    }

    #[test]
    fn prepare_wraps_plain_text_and_linkifies() {
        let p = Parsed {
            text: Some("Hi <you> & see https://example.com.\nBye".into()),
            ..Parsed::default()
        };
        let out = to_html(&p, false).html;
        assert!(out.contains("<pre"));
        assert!(out.contains(r#"<a href="https://example.com">https://example.com</a>."#));
        assert!(out.contains("Hi &lt;you&gt; &amp; see"));
    }
}
