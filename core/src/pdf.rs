//! Save as PDF: a conversation as US Letter pages, each a picture of the mail as the reader draws it in light colors.
//! [`crate::print`] prints the same pages on the paper of the printer.
//!
//! Each message gets a header block (its sender, recipients and date, as the app shows them) above its body. The
//! pages hold strips of these pictures, cut at a blank row near the bottom of the page, so a line of text is not cut
//! in two. The PDF is written by hand: one Flate-compressed RGB image per strip.

use std::io::Write as _;
use std::path::Path;
use std::thread;
use std::time::{Duration, Instant};

use crate::model::{Error, Result};
use crate::render::prepare::{self, Prepared};
use crate::render::{RenderedDoc, Renderer};

/// Margin on each side in points: half an inch.
pub(crate) const MARGIN: f64 = 36.0;

/// The pages of Save as PDF: US Letter, 8.5 x 11 in.
const LETTER: Paper = Paper {
    width: 612.0,
    height: 792.0,
    margin: MARGIN,
};

/// The least room between the margins, in points: one inch.
const MIN_ROOM: f64 = 72.0;

/// Device pixels per CSS px, so text stays sharp when printed or zoomed.
const SCALE: f32 = 2.0;

/// The longest wait for the remote images of all the messages.
const IMAGE_WAIT: Duration = Duration::from_secs(15);

/// A strip shorter than this, in points, moves to the next page instead.
const MIN_STRIP: f64 = 24.0;

/// One message of the PDF.
pub struct Message {
    /// The header lines, such as "From: Ann <ann@example.com>", as the app shows them.
    pub header: Vec<String>,
    /// The body, from [`prepare::to_html`].
    pub body: Prepared,
    /// True to load the remote images of the body, as the reader shows them for this message.
    pub load_remote: bool,
}

/// The size of a page and the margin on each side, in points.
pub(crate) struct Paper {
    pub(crate) width: f64,
    pub(crate) height: f64,
    pub(crate) margin: f64,
}

impl Paper {
    /// The width and the height between the margins, in points.
    fn room(&self) -> (f64, f64) {
        (
            self.width - 2.0 * self.margin,
            self.height - 2.0 * self.margin,
        )
    }

    /// The layout width of the mail in CSS px, which fills the page between the margins at 96 px per inch.
    fn layout_width(&self) -> f32 {
        (self.room().0 * 96.0 / 72.0) as f32
    }

    /// The height of a strip in points. Its width fills the page between the margins.
    pub(crate) fn height_of(&self, strip: &Strip) -> f64 {
        f64::from(strip.height) * self.room().0 / f64::from(strip.width)
    }
}

/// A part of a picture on a page: its RGB pixels, zlib-compressed at once so a long thread stays small, and size.
pub(crate) struct Strip {
    pub(crate) data: Vec<u8>,
    pub(crate) width: u32,
    pub(crate) height: u32,
}

/// Writes the PDF of `messages` under the `title` (the subject) to `path`.
///
/// # Errors
/// A message that cannot be laid out, or a file that cannot be written.
pub fn save(renderer: &Renderer, title: &str, messages: &[Message], path: &Path) -> Result<()> {
    let pages = lay_out(renderer, title, messages, &LETTER)?;
    std::fs::write(path, write_pdf(title, &pages))
        .map_err(|e| Error::Invalid(format!("cannot write {}: {e}", path.display())))
}

/// Lays out `messages` under the `title` as pages of `paper`. Waits for the remote images of the messages that load
/// them, at most [`IMAGE_WAIT`] for all of them together.
///
/// # Errors
/// No message, a message that cannot be laid out, or paper with less than [`MIN_ROOM`] between its margins.
pub(crate) fn lay_out(
    renderer: &Renderer,
    title: &str,
    messages: &[Message],
    paper: &Paper,
) -> Result<Vec<Vec<Strip>>> {
    if messages.is_empty() {
        return Err(Error::Invalid("no message to lay out".into()));
    }
    let room = paper.room();
    if room.0 < MIN_ROOM || room.1 < MIN_ROOM {
        return Err(Error::Invalid(
            "The paper is too small for an email.".into(),
        ));
    }
    let width = paper.layout_width();
    // All bodies open first, so their images load together.
    let mut docs = Vec::with_capacity(messages.len());
    for (i, message) in messages.iter().enumerate() {
        let header = header_html(if i == 0 { Some(title) } else { None }, &message.header);
        let header = RenderedDoc::new(renderer, &header, width, SCALE, false, false)?;
        let body = RenderedDoc::open_mail(
            renderer,
            &message.body,
            width,
            SCALE,
            message.load_remote,
            false,
            None,
        )?;
        docs.push((header, body));
    }
    let start = Instant::now();
    while docs.iter().any(|(_, body)| body.loading()) && start.elapsed() < IMAGE_WAIT {
        thread::sleep(Duration::from_millis(50));
    }
    let mut pages: Vec<Vec<Strip>> = vec![Vec::new()];
    let mut used = 0.0;
    for (header, mut body) in docs {
        body.refresh()?;
        for doc in [&header, &body] {
            paginate(doc, paper, &mut pages, &mut used)?;
        }
    }
    Ok(pages)
}

/// The zlib stream of `bytes`, as a Flate filter of the PDF reads it.
pub(crate) fn deflate(bytes: &[u8]) -> Vec<u8> {
    let mut encoder = flate2::write::ZlibEncoder::new(Vec::new(), flate2::Compression::default());
    encoder.write_all(bytes).expect("in memory");
    encoder.finish().expect("in memory")
}

/// The HTML of a header block: the title, when given, then one line for each of `lines`, and a rule under them.
fn header_html(title: Option<&str>, lines: &[String]) -> String {
    let title = title.map_or_else(String::new, |t| {
        format!(
            r#"<div style="font-size:20px;font-weight:600;margin-bottom:12px">{}</div>"#,
            prepare::escape(t)
        )
    });
    let lines: Vec<String> = lines.iter().map(|line| prepare::escape(line)).collect();
    format!(
        r#"<body style="margin:0;padding-top:8px;font-family:'Segoe UI',sans-serif;color:#000;background:#fff">{title}<div style="font-size:12px;color:#444;line-height:18px;padding-bottom:10px;border-bottom:1px solid #ccc;margin-bottom:12px">{}</div></body>"#,
        lines.join("<br>")
    )
}

/// Adds the picture of `doc` to the pages: on the last page while it has room, then on new pages. `used` is the
/// height in points that the last page already holds.
fn paginate(
    doc: &RenderedDoc,
    paper: &Paper,
    pages: &mut Vec<Vec<Strip>>,
    used: &mut f64,
) -> Result<()> {
    let (width, height) = (doc.width_px(), doc.height_px());
    if width == 0 || height == 0 {
        return Ok(());
    }
    // A mail wider than the layout prints smaller, so all of it fits across the page.
    let (across, room) = paper.room();
    let points_per_px = across / f64::from(width);
    let mut y = 0;
    while y < height {
        if room - *used < MIN_STRIP {
            pages.push(Vec::new());
            *used = 0.0;
        }
        let fits = (((room - *used) / points_per_px).floor() as u32).max(1);
        let take = fits.min(height - y).min(u32::from(u16::MAX));
        let mut bgra = vec![0; width as usize * take as usize * 4];
        doc.tile(y, take, &mut bgra)?;
        let rows = if y + take < height {
            blank_cut(&bgra, width, take)
        } else {
            take
        };
        bgra.truncate(width as usize * rows as usize * 4);
        pages.last_mut().expect("a page").push(Strip {
            data: deflate(&to_rgb(&bgra)),
            width,
            height: rows,
        });
        *used += f64::from(rows) * points_per_px;
        y += rows;
        if y < height {
            pages.push(Vec::new());
            *used = 0.0;
        }
    }
    Ok(())
}

/// The rows to keep of a strip that the page cuts: up to the lowest row of one color in its last quarter, so no line
/// of text is cut. A strip with no such row is cut at its end.
// ponytail: a long table on a side background has no row of one color, so a row of it can split across two pages;
// look for a row with no text instead if that shows up often.
fn blank_cut(bgra: &[u8], width: u32, rows: u32) -> u32 {
    let stride = width as usize * 4;
    let lowest = rows - rows / 4;
    (lowest..rows)
        .rev()
        .find(|&row| {
            let line = &bgra[row as usize * stride..(row as usize + 1) * stride];
            let (pixels, _) = line.as_chunks::<4>();
            pixels.iter().all(|px| *px == pixels[0])
        })
        .filter(|&row| row > 0)
        .unwrap_or(rows)
}

/// RGB on white from premultiplied BGRA: transparent paper prints white.
fn to_rgb(bgra: &[u8]) -> Vec<u8> {
    bgra.as_chunks::<4>()
        .0
        .iter()
        .flat_map(|px| {
            let under = 255 - px[3];
            [
                px[2].saturating_add(under),
                px[1].saturating_add(under),
                px[0].saturating_add(under),
            ]
        })
        .collect()
}

/// A PDF text string: plain ASCII in parentheses, anything else as UTF-16 with its byte order mark, in hex.
fn pdf_text(text: &str) -> String {
    if text.chars().all(|c| c.is_ascii() && !c.is_ascii_control()) {
        let escaped = text
            .replace('\\', "\\\\")
            .replace('(', "\\(")
            .replace(')', "\\)");
        return format!("({escaped})");
    }
    let hex: String = text
        .encode_utf16()
        .map(|unit| format!("{unit:04X}"))
        .collect();
    format!("<FEFF{hex}>")
}

/// The bytes of a PDF of `pages` under `title`.
fn write_pdf(title: &str, pages: &[Vec<Strip>]) -> Vec<u8> {
    // Objects: 1 catalog, 2 page tree, 3 info, then per page its page and contents, then one image per strip.
    let mut objects: Vec<Vec<u8>> = vec![Vec::new(), Vec::new(), Vec::new()];
    let mut kids = Vec::new();
    for strips in pages {
        let page_id = objects.len() + 1;
        let first_image = page_id + 2;
        let mut content = String::new();
        let mut resources = String::new();
        let mut top = LETTER.height - MARGIN;
        for (i, strip) in strips.iter().enumerate() {
            let w = LETTER.room().0;
            let h = LETTER.height_of(strip);
            top -= h;
            content.push_str(&format!(
                "q {w:.3} 0 0 {h:.3} {MARGIN:.3} {top:.3} cm /Im{i} Do Q\n"
            ));
            resources.push_str(&format!("/Im{i} {} 0 R ", first_image + i));
        }
        objects.push(
            format!(
                "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {} {}] /Contents {} 0 R /Resources << /XObject << {resources}>> >> >>",
                LETTER.width,
                LETTER.height,
                page_id + 1
            )
            .into_bytes(),
        );
        objects.push(stream("", content.as_bytes()));
        for strip in strips {
            objects.push(stream(
                &format!(
                    "/Type /XObject /Subtype /Image /Width {} /Height {} /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /FlateDecode",
                    strip.width, strip.height
                ),
                &strip.data,
            ));
        }
        kids.push(format!("{page_id} 0 R"));
    }
    objects[0] = b"<< /Type /Catalog /Pages 2 0 R >>".to_vec();
    objects[1] = format!(
        "<< /Type /Pages /Kids [{}] /Count {} >>",
        kids.join(" "),
        kids.len()
    )
    .into_bytes();
    objects[2] = format!("<< /Title {} /Producer (Leaf Mail) >>", pdf_text(title)).into_bytes();

    let mut out = b"%PDF-1.4\n%\xE2\xE3\xCF\xD3\n".to_vec();
    let mut offsets = Vec::with_capacity(objects.len());
    for (i, object) in objects.iter().enumerate() {
        offsets.push(out.len());
        out.extend_from_slice(format!("{} 0 obj\n", i + 1).as_bytes());
        out.extend_from_slice(object);
        out.extend_from_slice(b"\nendobj\n");
    }
    let xref = out.len();
    out.extend_from_slice(
        format!("xref\n0 {}\n0000000000 65535 f \n", objects.len() + 1).as_bytes(),
    );
    for offset in offsets {
        out.extend_from_slice(format!("{offset:010} 00000 n \n").as_bytes());
    }
    out.extend_from_slice(
        format!(
            "trailer\n<< /Size {} /Root 1 0 R /Info 3 0 R >>\nstartxref\n{xref}\n%%EOF\n",
            objects.len() + 1
        )
        .as_bytes(),
    );
    out
}

/// A stream object with the dictionary entries `dict` and the bytes `data`.
fn stream(dict: &str, data: &[u8]) -> Vec<u8> {
    let mut out = format!("<< {dict} /Length {} >>\nstream\n", data.len()).into_bytes();
    out.extend_from_slice(data);
    out.extend_from_slice(b"\nendstream");
    out
}

#[cfg(test)]
mod tests {
    use super::*;

    /// A long mail fills more than one page, with its header block, and the file is a PDF with a matching page tree
    /// and cross-reference table.
    #[test]
    fn long_mail_saves_as_pages() {
        let renderer = Renderer::new().unwrap();
        let body = Prepared {
            html: format!("<body>{}</body>", "<p>A line of the mail.</p>".repeat(200)),
            ..Prepared::default()
        };
        let path = std::env::temp_dir().join(format!("leaf-mail-pdf-{}.pdf", std::process::id()));
        let messages = [Message {
            header: vec![
                "From: Ann <ann@example.com>".into(),
                "Date: Dec 21, 2026".into(),
            ],
            body,
            load_remote: false,
        }];
        save(&renderer, "Notes — été", &messages, &path).unwrap();
        let pdf = std::fs::read(&path).unwrap();
        let _ = std::fs::remove_file(&path);

        assert!(pdf.starts_with(b"%PDF-1.4"));
        assert!(pdf.ends_with(b"%%EOF\n"));
        let text = String::from_utf8_lossy(&pdf);
        let pages = text.matches("/Type /Page /Parent").count();
        assert!(pages >= 2, "{pages} pages");
        assert!(text.contains(&format!("/Count {pages}")));
        // The startxref offset points at the xref table.
        let at: usize = text
            .rsplit("startxref\n")
            .next()
            .unwrap()
            .lines()
            .next()
            .unwrap()
            .parse()
            .unwrap();
        assert!(pdf[at..].starts_with(b"xref"));
        // A title with non-ASCII characters is UTF-16 hex.
        assert!(text.contains("/Title <FEFF"));
    }

    /// Printed pages follow the paper: every page stays inside the margins of a landscape sheet, and paper with no room
    /// between its margins is an error.
    #[test]
    fn pages_fit_the_paper() {
        let renderer = Renderer::new().unwrap();
        let messages = [Message {
            header: vec!["From: Ann <ann@example.com>".into()],
            body: Prepared {
                html: format!("<body>{}</body>", "<p>A line of the mail.</p>".repeat(100)),
                ..Prepared::default()
            },
            load_remote: false,
        }];
        let landscape = Paper {
            width: 792.0,
            height: 612.0,
            margin: 36.0,
        };
        let pages = lay_out(&renderer, "Notes", &messages, &landscape).unwrap();
        assert!(pages.len() >= 2, "{} pages", pages.len());
        for page in &pages {
            let height: f64 = page.iter().map(|strip| landscape.height_of(strip)).sum();
            assert!(height > 0.0 && height <= 540.01, "{height} points of 540");
        }
        // 10 in between the margins at 96 CSS px per inch, two device pixels each.
        assert_eq!(pages[0][0].width, 1920);

        let label = Paper {
            width: 80.0,
            height: 80.0,
            margin: 36.0,
        };
        assert!(lay_out(&renderer, "Notes", &messages, &label).is_err());
    }

    /// The cut is at the lowest row of one color in the last quarter, and at the end when there is none.
    #[test]
    fn strips_cut_at_a_blank_row() {
        let width = 2;
        // Rows 0..8: row 6 is one color, the others are two colors.
        let mut bgra = Vec::new();
        for row in 0..8 {
            let second = if row == 6 { 255 } else { 0 };
            bgra.extend_from_slice(&[255, 255, 255, 255, second, second, second, 255]);
        }
        assert_eq!(blank_cut(&bgra, width, 8), 6);
        bgra[6 * 8 + 4..6 * 8 + 8].copy_from_slice(&[0, 0, 0, 255]);
        assert_eq!(blank_cut(&bgra, width, 8), 8);
    }

    #[test]
    fn pdf_text_escapes() {
        assert_eq!(pdf_text(r"a (b) \c"), r"(a \(b\) \\c)");
        assert_eq!(pdf_text("é"), "<FEFF00E9>");
    }
}
