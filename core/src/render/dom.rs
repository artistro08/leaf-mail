//! The HTML of a mail as an html5ever tree, before litehtml sees it.
//!
//! The tree checks the size limits, takes out or marks the quoted history ([`super::history`]), and turns inline
//! `<svg>` into images, which litehtml cannot draw. Mail that needs none of that keeps its HTML as it is.

use std::cell::RefCell;
use std::rc::Rc;

use base64::Engine as _;
use html5ever::tendril::TendrilSink;
use html5ever::{
    Attribute, LocalName, QualName, local_name, ns, parse_document, serialize,
    serialize::{SerializeOpts, TraversalScope},
};
use markup5ever_rcdom::{Handle, Node, NodeData, RcDom, SerializableHandle};

/// The fragment that marks an image made from inline `<svg>`. Dark mode maps its colors, as vector art of the mail.
pub(crate) const INLINE_SVG: &str = "#leaf-inline-svg";

/// Parses a whole HTML document.
pub(crate) fn parse(html: &str) -> RcDom {
    parse_document(RcDom::default(), Default::default()).one(html)
}

/// Writes the document back as HTML, with its doctype.
pub(crate) fn to_html(dom: &RcDom) -> String {
    let mut out = Vec::new();
    let handle = SerializableHandle::from(dom.document.clone());
    // Writing to a Vec cannot fail.
    let _ = serialize(&mut out, &handle, SerializeOpts::default());
    String::from_utf8(out).unwrap_or_default()
}

/// The size limits of mail that litehtml gets. Mail past one of them shows as plain text.
pub(crate) struct Limits {
    /// The deepest element nesting.
    pub(crate) depth: usize,
    /// The most nodes.
    pub(crate) nodes: usize,
    /// The deepest nesting of tables: litehtml lays out the cells of a table up to three times, at every level.
    pub(crate) tables: usize,
    /// The most bytes of text. litehtml makes one element per word.
    pub(crate) text: usize,
}

/// True when the document is past one of the `limits`.
pub(crate) fn too_big(dom: &RcDom, limits: &Limits) -> bool {
    let (mut count, mut text) = (0usize, 0usize);
    let mut stack = vec![(dom.document.clone(), 0usize, 0usize)];
    while let Some((node, depth, tables)) = stack.pop() {
        count += 1;
        if let NodeData::Text { contents } = &node.data {
            text += contents.borrow().len();
        }
        if depth > limits.depth
            || tables > limits.tables
            || count > limits.nodes
            || text > limits.text
        {
            return true;
        }
        for child in node.children.borrow().iter() {
            let element = matches!(child.data, NodeData::Element { .. });
            let table = tag(child) == Some("table");
            stack.push((
                child.clone(),
                depth + usize::from(element),
                tables + usize::from(table),
            ));
        }
    }
    false
}

/// The local tag name of an element, or `None` for other nodes.
pub(crate) fn tag(node: &Node) -> Option<&str> {
    match &node.data {
        NodeData::Element { name, .. } => Some(&name.local),
        _ => None,
    }
}

/// The value of attribute `name` of an element.
pub(crate) fn attr(node: &Node, name: &str) -> Option<String> {
    match &node.data {
        NodeData::Element { attrs, .. } => attrs
            .borrow()
            .iter()
            .find(|a| &*a.name.local == name)
            .map(|a| a.value.to_string()),
        _ => None,
    }
}

/// The parent of a node.
pub(crate) fn parent(node: &Node) -> Option<Handle> {
    let weak = node.parent.take();
    let parent = weak.as_ref().and_then(|w| w.upgrade());
    node.parent.set(weak);
    parent
}

/// All the text under a node, in document order.
pub(crate) fn text_content(node: &Handle) -> String {
    let mut out = String::new();
    let mut stack = vec![node.clone()];
    while let Some(node) = stack.pop() {
        if let NodeData::Text { contents } = &node.data {
            out.push_str(&contents.borrow());
        }
        stack.extend(node.children.borrow().iter().rev().cloned());
    }
    out
}

/// Takes a node out of its parent.
pub(crate) fn detach(node: &Handle) {
    if let Some(parent) = parent(node) {
        parent
            .children
            .borrow_mut()
            .retain(|c| !Rc::ptr_eq(c, node));
    }
    node.parent.set(None);
}

/// Puts `new` right before `sibling` in the parent of `sibling`.
pub(crate) fn insert_before(sibling: &Handle, new: Handle) {
    let Some(parent) = parent(sibling) else {
        return;
    };
    let mut children = parent.children.borrow_mut();
    let at = children
        .iter()
        .position(|c| Rc::ptr_eq(c, sibling))
        .unwrap_or(children.len());
    new.parent.set(Some(Rc::downgrade(&parent)));
    children.insert(at, new);
}

/// A new HTML element with attributes.
pub(crate) fn element(name: LocalName, attrs: &[(&str, &str)]) -> Handle {
    let attrs = attrs
        .iter()
        .map(|&(name, value)| Attribute {
            name: QualName::new(None, ns!(), LocalName::from(name)),
            value: value.into(),
        })
        .collect();
    Node::new(NodeData::Element {
        name: QualName::new(None, ns!(html), name),
        attrs: RefCell::new(attrs),
        template_contents: RefCell::new(None),
        mathml_annotation_xml_integration_point: false,
    })
}

/// Replaces each top-level inline `<svg>` with an `<img>` of the same SVG as a data URL. Gives true when one changed.
///
/// The image keeps the `width`, `height`, `style` and `class` of the SVG. Its URL ends with [`INLINE_SVG`].
pub(crate) fn inline_svgs_to_images(dom: &RcDom) -> bool {
    let mut svgs = Vec::new();
    let mut stack = vec![dom.document.clone()];
    while let Some(node) = stack.pop() {
        if let NodeData::Element { name, .. } = &node.data
            && name.ns == ns!(svg)
            && name.local == local_name!("svg")
        {
            svgs.push(node.clone());
            continue;
        }
        stack.extend(node.children.borrow().iter().cloned());
    }
    for svg in &svgs {
        if let NodeData::Element { attrs, .. } = &svg.data {
            let mut attrs = attrs.borrow_mut();
            if !attrs.iter().any(|a| &*a.name.local == "xmlns") {
                attrs.push(Attribute {
                    name: QualName::new(None, ns!(), LocalName::from("xmlns")),
                    value: "http://www.w3.org/2000/svg".into(),
                });
            }
            if !attrs.iter().any(|a| &*a.name.local == "xmlns:xlink") {
                attrs.push(Attribute {
                    name: QualName::new(None, ns!(), LocalName::from("xmlns:xlink")),
                    value: "http://www.w3.org/1999/xlink".into(),
                });
            }
        }
        let mut bytes = Vec::new();
        let opts = SerializeOpts {
            traversal_scope: TraversalScope::IncludeNode,
            ..Default::default()
        };
        let _ = serialize(&mut bytes, &SerializableHandle::from(svg.clone()), opts);
        let src = format!(
            "data:image/svg+xml;base64,{}{INLINE_SVG}",
            base64::engine::general_purpose::STANDARD.encode(&bytes)
        );
        let kept: Vec<(&str, String)> = ["width", "height", "style", "class"]
            .into_iter()
            .filter_map(|name| attr(svg, name).map(|value| (name, value)))
            .collect();
        let mut img_attrs: Vec<(&str, &str)> = vec![("src", &src)];
        img_attrs.extend(kept.iter().map(|(name, value)| (*name, value.as_str())));
        insert_before(svg, element(local_name!("img"), &img_attrs));
        detach(svg);
    }
    !svgs.is_empty()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn round_trip_keeps_doctype_and_text() {
        let dom = parse("<!DOCTYPE html><p>Hi <b>there</b></p>");
        let html = to_html(&dom);
        assert!(html.starts_with("<!DOCTYPE html>"), "{html}");
        assert!(html.contains("<p>Hi <b>there</b></p>"), "{html}");
    }

    #[test]
    fn size_limits() {
        let limits = Limits {
            depth: 96,
            nodes: 30_000,
            tables: 10,
            text: 500_000,
        };
        let deep = format!("{}x{}", "<div>".repeat(200), "</div>".repeat(200));
        assert!(too_big(&parse(&deep), &limits));
        assert!(!too_big(&parse("<p>x</p>"), &limits));
        let wide = "<span>x</span>".repeat(20_000);
        assert!(too_big(&parse(&wide), &limits));
        let tables = |n: usize| {
            format!(
                "{}x{}",
                "<table><tr><td>".repeat(n),
                "</td></tr></table>".repeat(n)
            )
        };
        assert!(!too_big(&parse(&tables(10)), &limits));
        assert!(too_big(&parse(&tables(11)), &limits));
        let long = format!("<p>{}</p>", "word ".repeat(100_001));
        assert!(too_big(&parse(&long), &limits));
    }

    #[test]
    fn inline_svg_becomes_marked_image() {
        let dom =
            parse(r#"<p>a</p><svg width="20" height="10"><rect width="20" height="10"/></svg>"#);
        assert!(inline_svgs_to_images(&dom));
        let html = to_html(&dom);
        assert!(!html.contains("<svg"), "{html}");
        assert!(html.contains(r#"width="20""#), "{html}");
        assert!(html.contains(INLINE_SVG), "{html}");
    }
}
