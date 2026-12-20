//! Text selection on the text runs that litehtml drew. litehtml has no selection of its own.
//!
//! A position is a text element (its index in document order) and a byte offset in its text, so it stays valid when
//! the same layout is drawn again. The order of the elements is the reading order. Runs of one block that sit on
//! different lines join with a space, and blocks join with `\r\n`.

use kurbo::Rect;

use super::lite::TextRun;

/// A place in the text: the index of a text element and a byte offset in it.
#[derive(Clone, Copy, Debug, PartialEq, Eq, PartialOrd, Ord)]
pub(crate) struct Pos {
    pub(crate) index: i32,
    pub(crate) offset: usize,
}

/// The selectable runs of a drawing in reading order.
pub(crate) struct Runs<'a> {
    runs: Vec<&'a TextRun>,
}

impl<'a> Runs<'a> {
    /// The runs of document text, one per text element, in document order. Generated text, such as list numbers,
    /// is not selectable.
    pub(crate) fn new(all: &'a [TextRun]) -> Self {
        let mut runs: Vec<&TextRun> = all.iter().filter(|run| run.index >= 0).collect();
        runs.sort_by_key(|run| run.index);
        runs.dedup_by_key(|run| run.index);
        Self { runs }
    }

    fn get(&self, index: i32) -> Option<&'a TextRun> {
        self.runs
            .binary_search_by_key(&index, |run| run.index)
            .ok()
            .map(|at| self.runs[at])
    }

    /// The position at (`x`, `y`) CSS px: in the nearest run on the line at `y`. A point left or right of the line
    /// gives its start or end. `None` off every line, such as on empty paper.
    pub(crate) fn position_at(&self, x: f64, y: f64) -> Option<Pos> {
        let distance = |run: &TextRun| (run.rect.x0 - x).max(x - run.rect.x1).max(0.0);
        let run = self
            .runs
            .iter()
            .filter(|run| run.rect.y0 <= y && y < run.rect.y1)
            .min_by(|a, b| distance(a).total_cmp(&distance(b)))?;
        let offset = if x <= run.rect.x0 {
            0
        } else if x >= run.rect.x1 {
            run.text.len()
        } else {
            run.offset_at(x)
        };
        Some(Pos {
            index: run.index,
            offset,
        })
    }

    /// The word around a position: letters, digits and `_`. `None` when there is no word there.
    pub(crate) fn word_at(&self, at: Pos) -> Option<(Pos, Pos)> {
        let text = self.get(at.index)?.text.as_str();
        let is_word = |c: char| c.is_alphanumeric() || c == '_';
        let mut offset = at.offset.min(text.len());
        while !text.is_char_boundary(offset) {
            offset -= 1;
        }
        let start = text[..offset]
            .char_indices()
            .rev()
            .take_while(|&(_, c)| is_word(c))
            .last()
            .map_or(offset, |(i, _)| i);
        let end = text[offset..]
            .char_indices()
            .find(|&(_, c)| !is_word(c))
            .map_or(text.len(), |(i, _)| offset + i);
        let pos = |offset| Pos {
            index: at.index,
            offset,
        };
        (start < end).then(|| (pos(start), pos(end)))
    }

    /// All the text: from the first run with text to the end of the last one.
    pub(crate) fn all(&self) -> Option<(Pos, Pos)> {
        let has_text = |run: &&&TextRun| !run.text.trim().is_empty();
        let first = self.runs.iter().find(has_text)?;
        let last = self.runs.iter().rev().find(has_text)?;
        Some((
            Pos {
                index: first.index,
                offset: 0,
            },
            Pos {
                index: last.index,
                offset: last.text.len(),
            },
        ))
    }

    /// Each run between two positions, in order, with its selected byte range.
    fn span(&self, a: Pos, b: Pos) -> impl Iterator<Item = (&'a TextRun, usize, usize)> + '_ {
        let (a, b) = if a <= b { (a, b) } else { (b, a) };
        let from = self.runs.partition_point(|run| run.index < a.index);
        self.runs[from..]
            .iter()
            .take_while(move |run| run.index <= b.index)
            .map(move |run| {
                let start = if run.index == a.index { a.offset } else { 0 };
                let end = if run.index == b.index {
                    b.offset
                } else {
                    run.text.len()
                };
                (*run, start.min(run.text.len()), end.min(run.text.len()))
            })
            .filter(|(_, start, end)| start < end)
    }

    /// The boxes of the selection in CSS px: one per line of each block.
    pub(crate) fn rects(&self, a: Pos, b: Pos) -> Vec<Rect> {
        let mut rects: Vec<(i32, Rect)> = Vec::new();
        for (run, start, end) in self.span(a, b) {
            let rect = Rect::new(run.x_at(start), run.rect.y0, run.x_at(end), run.rect.y1);
            match rects.last_mut() {
                Some((block, last))
                    if *block == run.block && same_line(*last, rect) && rect.x0 >= last.x0 =>
                {
                    *last = last.union(rect);
                }
                _ => rects.push((run.block, rect)),
            }
        }
        rects.into_iter().map(|(_, rect)| rect).collect()
    }

    /// The text between two positions, with `\r\n` between blocks. Blocks of only white space are left out.
    pub(crate) fn text(&self, a: Pos, b: Pos) -> String {
        let mut parts: Vec<String> = Vec::new();
        let mut last: Option<(i32, Rect)> = None;
        for (run, start, end) in self.span(a, b) {
            let piece = run.text.get(start..end).unwrap_or_default();
            match last {
                Some((block, rect)) if block == run.block => {
                    let part = parts.last_mut().expect("a part per block");
                    let wraps = !same_line(rect, run.rect);
                    if wraps
                        && !part.ends_with(char::is_whitespace)
                        && !piece.starts_with(char::is_whitespace)
                    {
                        part.push(' ');
                    }
                    part.push_str(piece);
                }
                _ => parts.push(piece.to_owned()),
            }
            last = Some((run.block, run.rect));
        }
        parts.retain(|part| !part.trim().is_empty());
        parts.join("\r\n")
    }
}

/// True when two boxes overlap by at least half the height of the smaller one.
fn same_line(a: Rect, b: Rect) -> bool {
    let overlap = a.y1.min(b.y1) - a.y0.max(b.y0);
    overlap > 0.0 && overlap * 2.0 >= a.height().min(b.height())
}
