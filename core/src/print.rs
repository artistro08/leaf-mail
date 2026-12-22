//! Print: the pages of a conversation, as [`crate::pdf`] lays them out, sent to a Windows printer.
//!
//! The app shows the print dialog of Windows and gives the device context of the printer. Each page goes to it as one
//! bitmap, so a printed page looks as a page of Save as PDF does.

use std::ffi::c_void;
use std::io::{self, Read as _};
use std::path::Path;

use image::RgbImage;
use image::imageops::{FilterType, resize};

use crate::model::{Error, Result};
use crate::pdf::{self, Message, Paper, Strip};
use crate::render::Renderer;

/// The device context of a printer: a handle, never read as a pointer.
pub type Hdc = isize;

/// Points per inch.
const POINTS: f64 = 72.0;

// The device capabilities of `GetDeviceCaps`.
const HORZRES: i32 = 8;
const VERTRES: i32 = 10;
const LOGPIXELSX: i32 = 88;
const LOGPIXELSY: i32 = 90;
const PHYSICALWIDTH: i32 = 110;
const PHYSICALHEIGHT: i32 = 111;
const PHYSICALOFFSETX: i32 = 112;
const PHYSICALOFFSETY: i32 = 113;

/// The stretch mode that averages pixels, so scaled text stays smooth.
const HALFTONE: i32 = 4;
const SRCCOPY: u32 = 0x00CC_0020;

/// The Windows errors of a job that the user canceled, such as in the save dialog of a PDF printer.
const CANCELED: [Option<i32>; 2] = [Some(63), Some(1223)];

/// `DOCINFOW`.
#[repr(C)]
struct DocInfo {
    size: i32,
    name: *const u16,
    output: *const u16,
    datatype: *const u16,
    kind: u32,
}

/// `BITMAPINFOHEADER`. A 24-bit bitmap has no colors after it.
#[repr(C)]
#[derive(Default)]
struct BitmapInfo {
    size: u32,
    width: i32,
    height: i32,
    planes: u16,
    bits: u16,
    compression: u32,
    image_size: u32,
    x_per_meter: i32,
    y_per_meter: i32,
    used: u32,
    important: u32,
}

#[link(name = "gdi32")]
unsafe extern "system" {
    fn GetDeviceCaps(dc: Hdc, index: i32) -> i32;
    fn StartDocW(dc: Hdc, info: *const DocInfo) -> i32;
    fn EndDoc(dc: Hdc) -> i32;
    fn AbortDoc(dc: Hdc) -> i32;
    fn StartPage(dc: Hdc) -> i32;
    fn EndPage(dc: Hdc) -> i32;
    fn SetStretchBltMode(dc: Hdc, mode: i32) -> i32;
    fn StretchDIBits(
        dc: Hdc,
        x: i32,
        y: i32,
        width: i32,
        height: i32,
        source_x: i32,
        source_y: i32,
        source_width: i32,
        source_height: i32,
        bits: *const c_void,
        info: *const BitmapInfo,
        usage: u32,
        rop: u32,
    ) -> i32;
}

/// The sheet of a printer: its paper, and how points map to its device pixels.
struct Sheet {
    paper: Paper,
    /// Device pixels per point.
    scale: (f64, f64),
    /// The first pixel that the printer can print, from the corner of the paper.
    offset: (f64, f64),
}

/// Prints `messages` on the printer of `dc` with the job name `title`. `ranges` holds the first and last page of each
/// range, from 1, or nothing for all pages. `output` is a file to print to in place of the port of the printer. A job
/// that the user cancels is not an error.
///
/// # Errors
/// A message that cannot be laid out, no page in the ranges, or a failure of the printer.
pub fn print(
    renderer: &Renderer,
    title: &str,
    messages: &[Message],
    dc: Hdc,
    ranges: &[(u32, u32)],
    output: Option<&Path>,
) -> Result<()> {
    let sheet = Sheet::of(dc)?;
    let pages = pdf::lay_out(renderer, title, messages, &sheet.paper)?;
    let chosen = chosen(pages.len(), ranges);
    if chosen.is_empty() {
        return Err(Error::Invalid(format!(
            "Those pages are not in this email. It ends at page {}.",
            pages.len()
        )));
    }

    let name = wide(title);
    let output = output.map(|path| wide(&path.to_string_lossy()));
    let info = DocInfo {
        size: size_of::<DocInfo>() as i32,
        name: name.as_ptr(),
        output: output.as_ref().map_or(std::ptr::null(), |o| o.as_ptr()),
        datatype: std::ptr::null(),
        kind: 0,
    };
    match run(
        dc,
        &info,
        &sheet,
        chosen.into_iter().map(|page| &pages[page]),
    ) {
        Err(e) if !CANCELED.contains(&e.raw_os_error()) => Err(printer_error(&e)),
        _ => Ok(()),
    }
}

/// Runs the print job `info` with `pages`. A failed page drops the job.
fn run<'a>(
    dc: Hdc,
    info: &DocInfo,
    sheet: &Sheet,
    pages: impl Iterator<Item = &'a Vec<Strip>>,
) -> io::Result<()> {
    // SAFETY: `info` and its strings live through the call.
    check(unsafe { StartDocW(dc, info) })?;
    for page in pages {
        sheet.print_page(dc, page).inspect_err(|_| {
            // SAFETY: a document is open on the DC.
            unsafe { AbortDoc(dc) };
        })?;
    }
    // SAFETY: a document is open on the DC, and its last page has ended.
    check(unsafe { EndDoc(dc) })
}

/// The last Windows error for a GDI call that did not give a positive number.
fn check(result: i32) -> io::Result<()> {
    if result > 0 {
        Ok(())
    } else {
        Err(io::Error::last_os_error())
    }
}

impl Sheet {
    /// Reads the paper of the printer. Its margin grows past half an inch where the printer cannot print that far out.
    fn of(dc: Hdc) -> Result<Self> {
        // SAFETY: GetDeviceCaps gives 0 for a DC that is not valid.
        let cap = |index| f64::from(unsafe { GetDeviceCaps(dc, index) });
        let scale = (cap(LOGPIXELSX) / POINTS, cap(LOGPIXELSY) / POINTS);
        if scale.0 <= 0.0 || scale.1 <= 0.0 {
            return Err(Error::Invalid("The printer did not open.".into()));
        }
        let size = (cap(PHYSICALWIDTH), cap(PHYSICALHEIGHT));
        let offset = (cap(PHYSICALOFFSETX), cap(PHYSICALOFFSETY));
        let margin = [
            offset.0 / scale.0,
            offset.1 / scale.1,
            (size.0 - offset.0 - cap(HORZRES)) / scale.0,
            (size.1 - offset.1 - cap(VERTRES)) / scale.1,
        ]
        .into_iter()
        .fold(pdf::MARGIN, f64::max);
        Ok(Self {
            paper: Paper {
                width: size.0 / scale.0,
                height: size.1 / scale.1,
                margin,
            },
            scale,
            offset,
        })
    }

    /// Prints a page of the open document.
    fn print_page(&self, dc: Hdc, strips: &[Strip]) -> io::Result<()> {
        // SAFETY: a document is open on the DC.
        check(unsafe { StartPage(dc) })?;
        // StartPage can reset the DC, so each page sets the mode.
        // SAFETY: the DC is open.
        unsafe { SetStretchBltMode(dc, HALFTONE) };
        if !strips.is_empty() {
            self.draw(dc, strips)?;
        }
        // SAFETY: a page is open on the DC.
        check(unsafe { EndPage(dc) })
    }

    /// Draws the strips of a page between its margins.
    fn draw(&self, dc: Hdc, strips: &[Strip]) -> io::Result<()> {
        let page = page_image(strips)?;
        let (width, height) = (page.width() as i32, page.height() as i32);
        let bits = dib(&page, page.width() as usize);
        let info = BitmapInfo {
            size: size_of::<BitmapInfo>() as u32,
            width,
            height,
            planes: 1,
            bits: 24,
            ..BitmapInfo::default()
        };
        let across = self.paper.width - 2.0 * self.paper.margin;
        let down = across * f64::from(height) / f64::from(width);
        // SAFETY: `bits` holds `height` rows of `width` 24-bit pixels, padded to four bytes, as `info` says.
        check(unsafe {
            StretchDIBits(
                dc,
                (self.paper.margin * self.scale.0 - self.offset.0).round() as i32,
                (self.paper.margin * self.scale.1 - self.offset.1).round() as i32,
                (across * self.scale.0).round() as i32,
                (down * self.scale.1).round() as i32,
                0,
                0,
                width,
                height,
                bits.as_ptr().cast(),
                &info,
                0,
                SRCCOPY,
            )
        })
    }
}

/// The strips of a page as one picture, with the width of the widest one. The PDF printer of Windows joins bitmaps of
/// different widths on a page and cuts the wider ones, so a page can't go to a printer strip by strip.
fn page_image(strips: &[Strip]) -> io::Result<RgbImage> {
    let width = strips.iter().map(|strip| strip.width).max().unwrap_or(0);
    let mut height = 0;
    let mut page = Vec::new();
    for strip in strips {
        let mut rgb = Vec::new();
        flate2::read::ZlibDecoder::new(strip.data.as_slice()).read_to_end(&mut rgb)?;
        let mut rows = strip.height;
        if strip.width != width {
            let image =
                RgbImage::from_raw(strip.width, rows, rgb).ok_or(io::ErrorKind::InvalidData)?;
            let grown = f64::from(rows) * f64::from(width) / f64::from(strip.width);
            rows = (grown.round() as u32).max(1);
            rgb = resize(&image, width, rows, FilterType::CatmullRom).into_raw();
        }
        height += rows;
        page.append(&mut rgb);
    }
    RgbImage::from_raw(width, height, page).ok_or(io::ErrorKind::InvalidData.into())
}

/// The rows of a 24-bit Windows bitmap from RGB pixels: from the bottom up, in BGR, each padded to four bytes.
fn dib(rgb: &[u8], width: usize) -> Vec<u8> {
    let stride = (width * 3).next_multiple_of(4);
    let mut bits = Vec::with_capacity(rgb.len() / (width * 3) * stride);
    for row in rgb.chunks_exact(width * 3).rev() {
        bits.extend(
            row.as_chunks::<3>()
                .0
                .iter()
                .flat_map(|&[r, g, b]| [b, g, r]),
        );
        bits.resize(bits.len().next_multiple_of(stride), 0);
    }
    bits
}

/// The indexes of the pages to print, in order: those of `count` in one of `ranges` (from 1), or all for no range.
fn chosen(count: usize, ranges: &[(u32, u32)]) -> Vec<usize> {
    (0..count)
        .filter(|&page| {
            ranges.is_empty()
                || ranges
                    .iter()
                    .any(|&(from, to)| (from as usize..=to as usize).contains(&(page + 1)))
        })
        .collect()
}

/// The error for the user. GDI often fails without a Windows error, which would read as a success.
fn printer_error(error: &io::Error) -> Error {
    Error::Invalid(match error.raw_os_error() {
        None | Some(0) => "The printer could not print this email.".into(),
        Some(_) => format!("Could not print: {error}"),
    })
}

/// A UTF-16 string that ends in 0.
fn wide(text: &str) -> Vec<u16> {
    text.encode_utf16().filter(|&c| c != 0).chain([0]).collect()
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::render::prepare::Prepared;
    use std::time::{Duration, Instant};

    #[link(name = "gdi32")]
    unsafe extern "system" {
        fn CreateDCW(
            driver: *const u16,
            device: *const u16,
            port: *const u16,
            mode: *const c_void,
        ) -> Hdc;
        fn DeleteDC(dc: Hdc) -> i32;
    }

    /// The chosen pages: all of them for no range, else those in a range, in page order and once each.
    #[test]
    fn page_ranges() {
        assert_eq!(chosen(3, &[]), [0, 1, 2]);
        assert_eq!(chosen(5, &[(4, 9), (1, 2), (2, 2)]), [0, 1, 3, 4]);
        assert!(chosen(2, &[(3, 4)]).is_empty());
    }

    /// The rows of a DIB run from the bottom up, in BGR, each padded to four bytes.
    #[test]
    fn dib_rows_are_bottom_up_and_padded() {
        // 1 x 2: a red row over a blue row.
        assert_eq!(
            dib(&[255, 0, 0, 0, 0, 255], 1),
            [255, 0, 0, 0, 0, 0, 255, 0]
        );
    }

    /// A page is one picture as wide as its widest strip: a narrower strip grows with its shape kept.
    #[test]
    fn strips_of_a_page_join_at_one_width() {
        let strip = |width: u32, height: u32, color: [u8; 3]| Strip {
            data: pdf::deflate(&color.repeat((width * height) as usize)),
            width,
            height,
        };
        let page = page_image(&[strip(2, 1, [255, 0, 0]), strip(4, 3, [0, 0, 255])]).unwrap();
        assert_eq!(page.dimensions(), (4, 5));
        assert_eq!(page.get_pixel(3, 1).0, [255, 0, 0]);
        assert_eq!(page.get_pixel(0, 2).0, [0, 0, 255]);
    }

    /// A mail prints through the PDF printer that Windows 11 has, to a file with no dialog. The mail is wider than its
    /// header: that printer joins bitmaps of different widths on a page into one and cuts the wider one, so a page must
    /// be one bitmap with the width of the mail.
    #[test]
    fn prints_to_the_windows_pdf_printer() {
        let renderer = Renderer::new().unwrap();
        let messages = [Message {
            header: vec!["From: Ann <ann@example.com>".into()],
            body: Prepared {
                html:
                    "<body style=\"margin:0\"><div style=\"width:900px\">A wide mail.</div></body>"
                        .into(),
                ..Prepared::default()
            },
            load_remote: false,
        }];
        let path = std::env::temp_dir().join(format!("leaf-mail-print-{}.pdf", std::process::id()));
        let device = wide("Microsoft Print to PDF");
        // SAFETY: the name is a wide string that ends in 0, and the other parameters may be null.
        let dc = unsafe {
            CreateDCW(
                std::ptr::null(),
                device.as_ptr(),
                std::ptr::null(),
                std::ptr::null(),
            )
        };
        assert!(dc != 0, "Microsoft Print to PDF is not installed");

        let missing = print(&renderer, "Notes", &messages, dc, &[(90, 99)], Some(&path));
        let printed = print(&renderer, "Notes", &messages, dc, &[], Some(&path));
        // SAFETY: the DC is from CreateDCW above, and no document is open on it.
        unsafe { DeleteDC(dc) };
        assert!(missing.is_err(), "no page is in the range");
        printed.unwrap();

        // The spooler writes the file after the document ends.
        let start = Instant::now();
        let mut pdf = Vec::new();
        while !pdf.trim_ascii_end().ends_with(b"%%EOF") && start.elapsed() < Duration::from_secs(30)
        {
            std::thread::sleep(Duration::from_millis(100));
            pdf = std::fs::read(&path).unwrap_or_default();
        }
        let _ = std::fs::remove_file(&path);
        assert!(pdf.starts_with(b"%PDF"), "{} bytes", pdf.len());
        let text = String::from_utf8_lossy(&pdf);
        assert!(text.contains("/Width 1800"), "the wide mail is cut");
    }
}
