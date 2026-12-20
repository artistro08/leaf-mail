//! Finds the quoted history of a mail in its parsed HTML: the earlier messages of the thread under a reply.
//!
//! History is a `.gmail_quote_container` or `.gmail_quote` block, a `blockquote type="cite"`, a `.moz-cite-prefix` with
//! the `blockquote` after it, or an Outlook reply block (`#appendonsend` or `#divRplyFwdMsg`, with the divider right
//! before it and every later sibling in its parent). Forwarded content is never history. History hides only when it
//! trails the new text: an inline reply between quotes and a mail that is only a quote show whole.
//!
//! HTML with none of those blocks can still hold a plain-text quote, such as a reply that Leaf Mail sent: an "On …
//! wrote:" line and `>` lines, one per line of text. Its lines go through the plain-text rules of
//! [`crate::mime::split_plain_history`], and the history is everything from its first line to the end.

use std::collections::HashSet;
use std::rc::Rc;

use html5ever::local_name;
use markup5ever_rcdom::{Handle, NodeData, RcDom};

use super::dom;

/// The attribute of the empty block that the reader puts right before shown history.
pub const GAP_ATTRIBUTE: &str = "data-leaf-quote-gap";

/// Height of the gap in CSS px. The "Hide history" button of the app sits in it.
const GAP_HEIGHT: &str = "height:32px";

/// Starts of forwarded content, after white space, in English, German, French, Spanish, Italian, Portuguese and Dutch.
const FORWARD_STARTS: [&str; 9] = [
    "---------- Forwarded message",
    "Begin forwarded message:",
    "-------- Original Message --------",
    "---------- Weitergeleitete Nachricht",
    "---------- Mensaje reenviado",
    "---------- Message transféré",
    "---------- Messaggio inoltrato",
    "---------- Mensagem encaminhada",
    "---------- Doorgestuurd bericht",
];

/// The identity of a node, for sets.
fn key(node: &Handle) -> usize {
    Rc::as_ptr(node) as usize
}

/// The top-level history blocks of `dom` in document order, or nothing when the mail must show whole.
///
/// `forward` is true for a message whose subject starts with `Fw:`, `Fwd:` or `WG:`: its Outlook block is the
/// forwarded message, not history.
pub fn find(dom: &RcDom, forward: bool) -> Vec<Handle> {
    let mut found = Vec::new();
    let mut stack = vec![dom.document.clone()];
    while let Some(node) = stack.pop() {
        if let Some(block) = history_block(&node, forward) {
            found.extend(block);
            continue;
        }
        stack.extend(node.children.borrow().iter().rev().cloned());
    }
    if found.is_empty() {
        return plain_quote(dom, forward);
    }
    // Later siblings of an Outlook block can repeat a block that is in the list.
    let mut seen = HashSet::new();
    found.retain(|node| seen.insert(key(node)));
    if !trails(dom, &found) {
        return Vec::new();
    }
    found
}

/// A plain-text quote in HTML: the text node of its first line, and every node after it in document order up to the
/// body, as the outermost nodes that hold them. Nothing when the plain-text rules find no trailing history.
fn plain_quote(dom: &RcDom, forward: bool) -> Vec<Handle> {
    // Each line of text that is not blank, with its text node and whether it is the first line of the node.
    let mut lines: Vec<(Handle, bool, String)> = Vec::new();
    let mut stack = vec![dom.document.clone()];
    while let Some(node) = stack.pop() {
        if matches!(dom::tag(&node), Some("head" | "style" | "script" | "title")) {
            continue;
        }
        if let NodeData::Text { contents } = &node.data {
            let text = contents.borrow();
            let mut first = true;
            for line in text.lines().filter(|line| !line.trim().is_empty()) {
                lines.push((node.clone(), first, line.to_owned()));
                first = false;
            }
        }
        stack.extend(node.children.borrow().iter().rev().cloned());
    }
    // A bare `<https://…>` line is a link of the quote that a client wrapped or a lone CR split off without its `>`
    // (as older Leaf Mail versions sent it). No one answers inline with only a link in angle brackets.
    let text: Vec<String> = lines
        .iter()
        .map(|(_, _, line)| {
            let bare = line.trim();
            let link = bare.starts_with("<http")
                && bare.ends_with('>')
                && !bare.contains(char::is_whitespace);
            if link {
                format!("> {line}")
            } else {
                line.clone()
            }
        })
        .collect();
    let subject = if forward { "Fwd:" } else { "" };
    let Some(history) = crate::mime::split_plain_history(&text.join("\n"), subject).1 else {
        return Vec::new();
    };
    // In HTML, an "On … wrote:" line alone is too weak: a newsletter can quote someone that way.
    if !history
        .lines()
        .any(|line| line.trim_start().starts_with('>'))
    {
        return Vec::new();
    }
    // The history is the last lines, none of them blank.
    let (start, first, _) = &lines[lines.len() - history.lines().count()];
    // ponytail: history that starts inside a text node of several lines (text in a `pre`) stays; a text node split
    // would hide it.
    if !first {
        return Vec::new();
    }
    let mut block = vec![start.clone()];
    let mut node = start.clone();
    while let Some(parent) = dom::parent(&node) {
        let children = parent.children.borrow();
        let at = children.iter().position(|c| Rc::ptr_eq(c, &node));
        block.extend(
            at.into_iter()
                .flat_map(|at| children[at + 1..].iter().cloned()),
        );
        if matches!(dom::tag(&parent), Some("body") | None) {
            break;
        }
        drop(children);
        node = parent;
    }
    block
}

/// The nodes of the history block that starts at element `node`, or `None` when `node` does not start one.
fn history_block(node: &Handle, forward: bool) -> Option<Vec<Handle>> {
    let name = dom::tag(node)?;
    let classes = dom::attr(node, "class").unwrap_or_default();
    let has_class = |wanted: &str| classes.split_whitespace().any(|c| c == wanted);
    let element_id = dom::attr(node, "id").unwrap_or_default();

    let cite = name == "blockquote"
        && dom::attr(node, "type").is_some_and(|t| t.eq_ignore_ascii_case("cite"));
    let block = if has_class("gmail_quote_container") || has_class("gmail_quote") || cite {
        vec![node.clone()]
    } else if has_class("moz-cite-prefix") {
        let mut block = vec![node.clone()];
        block.extend(next_element(node).filter(|next| dom::tag(next) == Some("blockquote")));
        block
    } else if element_id == "appendonsend" || element_id == "divRplyFwdMsg" {
        if forward {
            return None;
        }
        // The divider right before the block, the block, and every later sibling in its parent.
        let mut block: Vec<Handle> = previous_element(node)
            .filter(is_divider)
            .into_iter()
            .collect();
        block.push(node.clone());
        let parent = dom::parent(node)?;
        let children = parent.children.borrow();
        let at = children.iter().position(|c| Rc::ptr_eq(c, node))?;
        block.extend(children[at + 1..].iter().cloned());
        block
    } else {
        return None;
    };
    let text: String = block.iter().map(dom::text_content).collect();
    let text = text.trim_start();
    let forwarded = FORWARD_STARTS.iter().any(|start| text.starts_with(start));
    (!forwarded).then_some(block)
}

/// True when the history only trails the mail: some text shows before it, and no text outside it comes after it.
fn trails(dom: &RcDom, history: &[Handle]) -> bool {
    let history: HashSet<usize> = history.iter().map(key).collect();
    let (mut before, mut seen) = (false, false);
    // Each entry is a node and whether it is inside history.
    let mut stack = vec![(dom.document.clone(), false)];
    while let Some((node, inside)) = stack.pop() {
        let inside = inside || history.contains(&key(&node));
        seen |= inside;
        if matches!(dom::tag(&node), Some("head" | "style" | "script" | "title")) {
            continue;
        }
        if let NodeData::Text { contents } = &node.data
            && !inside
            && !contents.borrow().trim().is_empty()
        {
            if seen {
                // New text after history: an inline reply.
                return false;
            }
            before = true;
        }
        stack.extend(
            node.children
                .borrow()
                .iter()
                .rev()
                .map(|c| (c.clone(), inside)),
        );
    }
    before
}

/// Removes the history blocks from the document.
pub fn remove(history: &[Handle]) {
    for node in history {
        dom::detach(node);
    }
}

/// Puts the empty gap block right before the first history block.
pub fn insert_gap(first: &Handle) {
    let gap = dom::element(
        local_name!("div"),
        &[(GAP_ATTRIBUTE, ""), ("style", GAP_HEIGHT)],
    );
    dom::insert_before(first, gap);
}

/// True for the Outlook divider before a reply block: an `hr`, or an element with a top border in its style.
fn is_divider(node: &Handle) -> bool {
    dom::tag(node) == Some("hr")
        || dom::attr(node, "style")
            .is_some_and(|style| style.to_ascii_lowercase().contains("border-top"))
}

/// The next sibling element, past text with only white space.
fn next_element(node: &Handle) -> Option<Handle> {
    sibling_element(node, 1)
}

/// The previous sibling element, past text with only white space.
fn previous_element(node: &Handle) -> Option<Handle> {
    sibling_element(node, -1)
}

fn sibling_element(node: &Handle, step: isize) -> Option<Handle> {
    let parent = dom::parent(node)?;
    let children = parent.children.borrow();
    let mut at = children.iter().position(|c| Rc::ptr_eq(c, node))? as isize;
    loop {
        at += step;
        let sibling = children.get(usize::try_from(at).ok()?)?;
        if dom::tag(sibling).is_some() {
            return Some(sibling.clone());
        }
        if !dom::text_content(sibling).trim().is_empty() {
            return None;
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    /// The text of `html` after its history is removed.
    fn without_history(html: &str) -> (bool, String) {
        let dom = dom::parse(html);
        let found = find(&dom, false);
        remove(&found);
        (!found.is_empty(), dom::text_content(&dom.document))
    }

    #[test]
    fn leaf_mail_gmail_quote_rolls_up() {
        // The shape that Leaf Mail's compose writes for a reply (`compose::reply_quote_html`).
        let (found, text) = without_history(concat!(
            "<div>Thanks<br>\n</div><div class=\"gmail_signature\">Sam Sample</div>",
            r#"<div class="gmail_quote"><div dir="ltr" class="gmail_attr">"#,
            "On Mon, 1 Jun 2026 09:00:00 +0000, Ann Example &lt;ann@example.com&gt; wrote:<br></div>",
            r#"<blockquote class="gmail_quote" style="margin:0px 0px 0px 0.8ex;border-left:1px solid rgb(204,204,204);padding-left:1ex">"#,
            "Line one<br>\nLine two</blockquote></div>",
        ));
        assert!(found);
        assert!(
            text.contains("Thanks") && text.contains("Sam Sample"),
            "{text:?}"
        );
        assert!(
            !text.contains("wrote:") && !text.contains("Line"),
            "{text:?}"
        );
    }

    #[test]
    fn plain_text_quote_in_html_rolls_up() {
        // The shape that Leaf Mail sends: the text, the signature, then the quote as `<br>` lines.
        let (found, text) = without_history(concat!(
            "<div>Thanks<br>\n</div><div class=\"gmail_signature\">Sam Sample</div>",
            "<div>On Mon, 1 Jun 2026 09:00:00 +0000, Ann Example &lt;ann@example.com&gt; wrote:<br>\n",
            "&gt; Line one<br>\n&gt;<br>\n&lt;https://example.com/long&gt;<br>\n&gt; Line two</div>",
        ));
        assert!(found);
        assert!(
            text.contains("Thanks") && text.contains("Sam Sample"),
            "{text:?}"
        );
        assert!(
            !text.contains("wrote:") && !text.contains("Line"),
            "{text:?}"
        );
    }

    #[test]
    fn plain_text_inline_reply_in_html_shows_whole() {
        let (found, _) = without_history(
            "<div>Hi<br>\nOn Mon, Ann wrote:<br>\n&gt; Question one<br>\nAnswer<br>\n&gt; Question two</div>",
        );
        assert!(!found);
    }

    #[test]
    fn wrote_line_without_quote_lines_is_not_history_in_html() {
        let (found, _) = without_history(
            "<p>News</p><p>On Monday, the mayor wrote:</p><p>We open the park.</p>",
        );
        assert!(!found);
    }

    #[test]
    fn trailing_gmail_quote_rolls_up() {
        let (found, text) = without_history(
            r#"<p>New reply text</p><div class="gmail_quote">On Mon, Bo wrote:<blockquote>Old</blockquote></div>"#,
        );
        assert!(found);
        assert!(
            text.contains("New reply text") && !text.contains("Old"),
            "{text:?}"
        );
    }

    #[test]
    fn moz_prefix_takes_the_blockquote_after_it() {
        let (found, text) = without_history(
            r#"<p>New</p><div class="moz-cite-prefix">Bo wrote:</div> <blockquote type="cite">Old</blockquote>"#,
        );
        assert!(found);
        assert!(
            !text.contains("Bo wrote") && !text.contains("Old"),
            "{text:?}"
        );
    }

    #[test]
    fn outlook_block_takes_divider_and_later_siblings() {
        let html =
            r#"<div><p>New</p><hr><div id="divRplyFwdMsg">From: Bo</div><p>Old body</p></div>"#;
        let (found, text) = without_history(html);
        assert!(found);
        assert!(
            text.contains("New") && !text.contains("From: Bo") && !text.contains("Old body"),
            "{text:?}"
        );

        // In a forward, the Outlook block is the forwarded message.
        let dom = dom::parse(html);
        assert!(find(&dom, true).is_empty());
    }

    #[test]
    fn inline_reply_and_quote_only_show_whole() {
        let inline = r#"<blockquote type="cite">Q1</blockquote><p>A1</p><blockquote type="cite">Q2</blockquote>"#;
        assert!(!without_history(inline).0);
        let only = r#"<div class="gmail_quote">On Mon, Bo wrote:<blockquote>Only old text.</blockquote></div>"#;
        assert!(!without_history(only).0);
    }

    #[test]
    fn forwarded_message_is_not_history() {
        let html = r#"<p>FYI</p><div class="gmail_quote">---------- Forwarded message ---------<br>Body</div>"#;
        assert!(!without_history(html).0);
    }

    #[test]
    fn gap_goes_right_before_history() {
        let dom = dom::parse(r#"<p>New</p><div class="gmail_quote">Old</div>"#);
        let found = find(&dom, false);
        insert_gap(&found[0]);
        let html = dom::to_html(&dom);
        let gap = html.find(GAP_ATTRIBUTE).unwrap();
        assert!(
            gap > html.find("New").unwrap() && gap < html.find("Old").unwrap(),
            "{html}"
        );
    }
}
