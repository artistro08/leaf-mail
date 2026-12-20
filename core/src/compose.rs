//! Compose: prefill for reply and forward, and building the outgoing message.

use crate::mime::{Parsed, plain_text};
use crate::model::{Error, Result};
use base64::Engine;
use base64::engine::general_purpose::URL_SAFE_NO_PAD;
use lettre::Message;
use lettre::message::header::{ContentTransferEncoding, ContentType, HeaderName, HeaderValue};
use lettre::message::{Attachment, Mailbox, MultiPart, SinglePart};
use mail_parser::DateTime;
use serde::{Deserialize, Serialize};

/// Kind of compose window.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum ComposeKind {
    /// Empty message.
    New,
    /// Answer to the sender.
    Reply,
    /// Answer to the sender and all other recipients.
    ReplyAll,
    /// Send the message to new recipients.
    Forward,
}

/// Prefilled fields of the compose window.
#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
pub struct Draft {
    /// Main recipients.
    pub to: Vec<String>,
    /// Copy recipients.
    pub cc: Vec<String>,
    /// Subject line.
    pub subject: String,
    /// Plain text body. Empty for a reply and a forward.
    pub body: String,
    /// The quote: for a reply the "On <date>, <name> wrote:" line and the `> ` lines, for a forward the
    /// "---------- Forwarded message ----------" block. Empty for new mail. The app shows it collapsed, apart from the
    /// body.
    pub quote: String,
    /// The attachments of the original that a forward carries. The user can remove some.
    pub attachments: Vec<ComposeAttachment>,
}

/// An attachment of the original that a forward carries, as `mime::Parsed::attachments` lists it.
#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
pub struct ComposeAttachment {
    /// The index for `mime::attachment_bytes`.
    pub index: usize,
    /// File name.
    pub name: String,
    /// Decoded size in bytes.
    pub size: usize,
    /// Media type.
    pub mime: String,
}

/// A file that goes into the message as an attachment part.
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct File {
    /// The index of the file in the forwarded message. A draft keeps it in `X-Leaf-Forward-Attachments`.
    pub index: usize,
    /// File name.
    pub name: String,
    /// Media type.
    pub mime: String,
    /// The bytes.
    pub data: Vec<u8>,
}

/// A message the user wants to send.
#[derive(Debug, Clone, Default, PartialEq, Eq, Deserialize)]
pub struct Outgoing {
    /// Main recipients.
    pub to: Vec<String>,
    /// Copy recipients.
    pub cc: Vec<String>,
    /// Hidden recipients.
    pub bcc: Vec<String>,
    /// Subject line.
    pub subject: String,
    /// Plain text body.
    pub body: String,
    /// The HTML of `body` from the rich editor of the app, or `None` for plain text. It goes through the
    /// signature allowlist into the HTML part; `body` stays the text part.
    #[serde(default)]
    pub html: Option<String>,
    /// The quote of a reply, from `prefill`.
    pub quote: String,
    /// True when the user expanded the quote, so `body` holds it already.
    pub quote_shown: bool,
    /// The message answers `original`. A forward leaves this false and starts a new thread.
    pub reply: bool,
    /// The `In-Reply-To` id of a reopened draft, without angle brackets. It threads the message when the answered
    /// message is not stored.
    pub in_reply_to: Option<String>,
    /// The `References` ids of a reopened draft, used with `in_reply_to`.
    pub references: Vec<String>,
    /// The signature that goes after the body, from the store of the core. The app never gives its HTML.
    pub signature: Option<Signature>,
    /// The attachments of the forwarded message that the forward keeps.
    #[serde(skip)]
    pub files: Vec<File>,
    /// The emoji of a Gmail reaction. The message then holds the reaction part between its text and its HTML.
    #[serde(default)]
    pub reaction: Option<String>,
}

/// A signature of the account, as the core keeps it.
#[derive(Debug, Clone, Default, PartialEq, Eq, Deserialize)]
pub struct Signature {
    /// The value that names the signature: a sendAs address, or `local`. A draft keeps it in `X-Leaf-Signature`.
    pub send_as: String,
    /// Plain text. It goes after `-- ` in the text part.
    pub text: String,
    /// Sanitized HTML. It goes in `<div class="gmail_signature">` in the HTML part.
    pub html: String,
}

/// Fills the compose window for `kind`. `me` is the address of the user.
pub fn prefill(kind: ComposeKind, original: Option<&Parsed>, me: &str) -> Draft {
    let Some(orig) = original.filter(|_| kind != ComposeKind::New) else {
        return Draft::default();
    };
    let me = me.to_lowercase();
    let sent_by_me = orig.from_address.eq_ignore_ascii_case(&me);
    // A lone CR ends a line too: `lines` would keep it in the line, and the send turns it into an unquoted line.
    let text = plain_text(orig).replace("\r\n", "\n").replace('\r', "\n");

    let mut to = Vec::new();
    let mut cc = Vec::new();
    match kind {
        ComposeKind::Reply | ComposeKind::ReplyAll => {
            if sent_by_me {
                // The user wrote the original, so the answer goes to its recipients.
                to.extend(orig.to.iter().cloned());
            } else {
                to.push(
                    orig.reply_to
                        .clone()
                        .unwrap_or_else(|| orig.from_address.clone()),
                );
            }
            if kind == ComposeKind::ReplyAll {
                if !sent_by_me {
                    to.extend(orig.to.iter().cloned());
                }
                cc.extend(orig.cc.iter().cloned());
            }
        }
        ComposeKind::New | ComposeKind::Forward => {}
    }
    // Keep the first place of an address. To wins over Cc.
    let mut seen = vec![me];
    let mut fresh = |list: &mut Vec<String>| {
        list.retain(|address| {
            let new = !address.is_empty() && !seen.contains(address);
            if new {
                seen.push(address.clone());
            }
            new
        });
    };
    fresh(&mut to);
    fresh(&mut cc);

    let date = (orig.date != 0).then(|| format_date(orig.date));
    let (prefix, strip, quote) = if kind == ComposeKind::Forward {
        let date_line = date.map_or_else(String::new, |d| format!("Date: {d}\n"));
        let quote = format!(
            "---------- Forwarded message ----------\nFrom: {}\n{date_line}Subject: {}\nTo: {}\n\n{text}",
            sender(orig),
            orig.subject,
            orig.to.join(", "),
        );
        ("Fwd", &["fwd:", "fw:"][..], quote)
    } else {
        let quoted: Vec<String> = text.lines().map(|line| format!("> {line}")).collect();
        let on = date.map_or_else(String::new, |d| format!("On {d}, "));
        let quote = format!("{on}{} wrote:\n{}", sender(orig), quoted.join("\n"));
        ("Re", &["re:"][..], quote)
    };
    Draft {
        to,
        cc,
        subject: format!("{prefix}: {}", strip_prefixes(&orig.subject, strip)),
        body: String::new(),
        quote,
        attachments: match kind {
            // The files inside an attached message travel inside its `.eml`, so they are not sent a second time.
            ComposeKind::Forward => orig
                .attachments
                .iter()
                .filter(|a| !a.nested)
                .map(|a| ComposeAttachment {
                    index: a.index,
                    name: a.name.clone(),
                    size: a.size,
                    mime: a.mime.clone(),
                })
                .collect(),
            _ => Vec::new(),
        },
    }
}

impl Outgoing {
    /// The quote when the user did not expand it into the body, so it still has to go in the message.
    fn hidden_quote(&self) -> Option<&str> {
        (!self.quote_shown && !self.quote.is_empty()).then_some(self.quote.as_str())
    }
}

/// Builds the message with a plain text part and an HTML part.
pub fn build(me: &str, out: &Outgoing, original: Option<&Parsed>) -> Result<Message> {
    if out.to.is_empty() && out.cc.is_empty() && out.bcc.is_empty() {
        return Err(Error::Invalid("the message has no recipient".into()));
    }
    message(me, out, original, None)
}

/// The headers of a draft that a sent message does not have.
pub struct DraftHeaders<'a> {
    /// The `Message-ID` of this save, without angle brackets. A save that must try again finds its draft by it.
    pub message_id: &'a str,
    /// The text of the address boxes that is not a valid address yet, as JSON `{"to","cc","bcc"}`, or empty. It
    /// goes in the `X-Leaf-Unfinished` header as base64url, so `draft_open` gives the text back.
    pub unfinished: &'a str,
}

/// Name of the header that keeps unfinished address text. See `DraftHeaders::unfinished`.
pub const UNFINISHED: &str = "X-Leaf-Unfinished";

/// Name of the header of a draft that names its signature, as base64url. `draft_open` gives the name back and takes
/// the signature off the body.
pub const SIGNATURE: &str = "X-Leaf-Signature";

/// Name of the header of a forward draft that names the forwarded message by its `Message-ID`, as base64url.
/// `draft_open` finds the message by it and splits the forwarded text off the body again.
pub const FORWARD: &str = "X-Leaf-Forward";

/// Name of the header of a forward draft that lists the kept attachments of the forwarded message, as `0,2`.
pub const FORWARD_ATTACHMENTS: &str = "X-Leaf-Forward-Attachments";

/// The line that starts a signature in the text part.
pub const SIGNATURE_LINE: &str = "\n\n-- \n";

/// The start of the signature block in the HTML part.
const SIGNATURE_HTML: &str = r#"<div class="gmail_signature">"#;

/// The start of the hidden quote of a reply in the HTML part, as `reply_quote_html` writes it.
const QUOTE_HTML: &str = r#"<div class="gmail_quote"><div dir="ltr" class="gmail_attr">"#;

/// Builds the RFC 822 bytes of a Gmail draft: the same message as `build`, but it can have no recipient, it keeps
/// `Bcc`, and an address that is not valid yet (the user still types it) is left out instead of an error.
pub fn build_draft(
    me: &str,
    out: &Outgoing,
    original: Option<&Parsed>,
    headers: &DraftHeaders,
) -> Result<Vec<u8>> {
    message(me, out, original, Some(headers)).map(|m| m.formatted())
}

fn message(
    me: &str,
    out: &Outgoing,
    original: Option<&Parsed>,
    extra: Option<&DraftHeaders>,
) -> Result<Message> {
    let draft = extra.is_some();
    let from = mailbox(me)?;
    let mut builder = Message::builder().from(from.clone()).subject(&out.subject);
    // A sent message names itself, so its outbox row finds Gmail's copy by the same id.
    if extra.is_none() {
        builder = builder.message_id(Some(format!("<{}@leaf.mail>", crate::oauth::random(18)?)));
    }
    if let Some(extra) = extra {
        // A draft goes to no one. The envelope only satisfies the builder.
        builder = builder
            .keep_bcc()
            .message_id(Some(format!("<{}>", extra.message_id)))
            .envelope(
                lettre::address::Envelope::new(Some(from.email.clone()), vec![from.email])
                    .map_err(|e| Error::Invalid(e.to_string()))?,
            );
        if !extra.unfinished.is_empty() {
            let name = HeaderName::new_from_ascii(UNFINISHED.into())
                .map_err(|e| Error::Invalid(e.to_string()))?;
            let value = URL_SAFE_NO_PAD.encode(extra.unfinished);
            builder = builder.raw_header(HeaderValue::new(name, value));
        }
        if let Some(id) = original
            .filter(|_| !out.reply)
            .and_then(|orig| orig.message_id.as_deref())
        {
            let name = HeaderName::new_from_ascii(FORWARD.into())
                .map_err(|e| Error::Invalid(e.to_string()))?;
            builder = builder.raw_header(HeaderValue::new(name, URL_SAFE_NO_PAD.encode(id)));
        }
        if !out.files.is_empty() {
            let name = HeaderName::new_from_ascii(FORWARD_ATTACHMENTS.into())
                .map_err(|e| Error::Invalid(e.to_string()))?;
            let list: Vec<String> = out.files.iter().map(|f| f.index.to_string()).collect();
            builder = builder.raw_header(HeaderValue::new(name, list.join(",")));
        }
        if let Some(signature) = &out.signature {
            let name = HeaderName::new_from_ascii(SIGNATURE.into())
                .map_err(|e| Error::Invalid(e.to_string()))?;
            let value = URL_SAFE_NO_PAD.encode(&signature.send_as);
            builder = builder.raw_header(HeaderValue::new(name, value));
        }
    }
    let parse = |address: &String| match mailbox(address) {
        Ok(m) => Ok(Some(m)),
        Err(_) if draft => Ok(None),
        Err(e) => Err(e),
    };
    for address in &out.to {
        if let Some(m) = parse(address)? {
            builder = builder.to(m);
        }
    }
    for address in &out.cc {
        if let Some(m) = parse(address)? {
            builder = builder.cc(m);
        }
    }
    for address in &out.bcc {
        if let Some(m) = parse(address)? {
            builder = builder.bcc(m);
        }
    }
    if let Some((orig, id)) = original
        .filter(|_| out.reply)
        .and_then(|orig| orig.message_id.as_deref().map(|id| (orig, id)))
    {
        let references: Vec<String> = orig
            .references
            .iter()
            .map(String::as_str)
            .chain([id])
            .map(|r| format!("<{r}>"))
            .collect();
        builder = builder
            .in_reply_to(format!("<{id}>"))
            .references(references.join(" "));
    } else if let Some(id) = &out.in_reply_to {
        // The answered message is not stored anymore, so the message keeps the thread headers of its draft.
        let references: Vec<String> = out.references.iter().map(|r| format!("<{r}>")).collect();
        builder = builder.in_reply_to(format!("<{id}>"));
        if !references.is_empty() {
            builder = builder.references(references.join(" "));
        }
    }
    // A text box of Windows ends lines with CR alone, so every line end becomes LF.
    let lf = |t: &str| t.replace("\r\n", "\n").replace('\r', "\n");
    // As in Gmail, the signature goes between the new text and a quote that the user did not expand.
    let body = lf(&out.body);
    // Empty HTML next to a body means the app's HTML is out of step, so the HTML part comes from the body.
    let body_html = out
        .html
        .as_deref()
        .filter(|html| !html.trim().is_empty())
        .map_or_else(|| to_html(&body), crate::signatures::sanitize);
    let (mut text, mut html) = match &out.signature {
        Some(signature) => (
            format!("{body}{SIGNATURE_LINE}{}", signature.text),
            format!("{body_html}{SIGNATURE_HTML}{}</div>", signature.html),
        ),
        None => (body, body_html),
    };
    if let Some(quote) = out.hidden_quote().map(lf) {
        text = format!("{text}\n\n{quote}");
        html.push_str(&if out.reply {
            reply_quote_html(&quote, original)
        } else {
            to_html(&quote)
        });
    }
    let body = match &out.reaction {
        None => MultiPart::alternative_plain_html(text, html),
        // Google's shape: text, the reaction, HTML. Clients without reactions show the last part they know.
        Some(emoji) => {
            let kind = ContentType::parse("text/vnd.google.email-reaction+json; charset=utf-8")
                .map_err(|e| Error::Invalid(e.to_string()))?;
            let json = serde_json::json!({"version": 1, "emoji": emoji}).to_string();
            MultiPart::alternative()
                .singlepart(SinglePart::plain(text))
                // Base64, so no soft line break can split an emoji sequence.
                .singlepart(
                    SinglePart::builder()
                        .header(kind)
                        .header(ContentTransferEncoding::Base64)
                        .body(json),
                )
                .singlepart(SinglePart::html(html))
        }
    };
    let body = match out.files.is_empty() {
        true => body,
        // The files go after the text in `multipart/mixed`.
        false => {
            out.files
                .iter()
                .try_fold(MultiPart::mixed().multipart(body), |mixed, file| {
                    let mime = ContentType::parse(&file.mime)
                        .or_else(|_| ContentType::parse("application/octet-stream"))
                        .map_err(|e| Error::Invalid(e.to_string()))?;
                    Ok::<_, Error>(mixed.singlepart(
                        Attachment::new(file.name.clone()).body(file.data.clone(), mime),
                    ))
                })?
        }
    };
    builder
        .multipart(body)
        .map_err(|e| Error::Invalid(e.to_string()))
}

/// Parses an address. The error names the address.
fn mailbox(address: &str) -> Result<Mailbox> {
    address
        .trim()
        .parse()
        .map_err(|_| Error::Invalid(format!("invalid address: {address}")))
}

/// Gives the new text of a draft's HTML part, as `build` wrote it: the part before the signature block, else before
/// the hidden quote (`quote`, empty when the quote did not go apart). `None` when the quote went apart but its HTML is
/// not found, so the caller keeps the text body.
pub fn draft_body_html(html: &str, quote: &str) -> Option<String> {
    if let Some(at) = html.find(SIGNATURE_HTML) {
        return Some(html[..at].to_owned());
    }
    if quote.is_empty() {
        return Some(html.to_owned());
    }
    if let Some(at) = html.find(QUOTE_HTML) {
        return Some(html[..at].to_owned());
    }
    html.strip_suffix(&to_html(quote)).map(str::to_owned)
}

/// Makes the HTML part: escapes the text and turns line breaks into `<br>`.
pub fn to_html(text: &str) -> String {
    format!("<div>{}</div>", escape_lines(text))
}

/// Escapes the HTML special characters of a text and turns line breaks into `<br>`.
fn escape_lines(text: &str) -> String {
    text.replace('&', "&amp;")
        .replace('<', "&lt;")
        .replace('>', "&gt;")
        .replace('"', "&quot;")
        .replace("\r\n", "\n")
        .replace('\n', "<br>\n")
}

/// The HTML of the hidden quote of a reply, as Gmail writes it, so other mail clients (and the reader) collapse it: the
/// "On … wrote:" line in a `gmail_attr` block, then the answered message in a `gmail_quote` blockquote. The message is
/// its HTML, made safe by the signature allowlist, or else the quoted lines without their `> `. The text part keeps
/// the `> ` lines.
// ponytail: `cid:` images of the answered HTML go (the allowlist drops them); Gmail attaches them again.
fn reply_quote_html(quote: &str, original: Option<&Parsed>) -> String {
    let (attribution, lines) = quote.split_once('\n').unwrap_or((quote, ""));
    let message = match original.and_then(|orig| orig.html.as_deref()) {
        Some(html) => crate::signatures::sanitize(html),
        None => {
            let lines: Vec<&str> = lines
                .lines()
                .map(|line| {
                    line.strip_prefix("> ")
                        .or(line.strip_prefix('>'))
                        .unwrap_or(line)
                })
                .collect();
            escape_lines(&lines.join("\n"))
        }
    };
    format!(
        concat!(
            r#"<div class="gmail_quote"><div dir="ltr" class="gmail_attr">{}<br></div>"#,
            r#"<blockquote class="gmail_quote" style="margin:0px 0px 0px 0.8ex;border-left:1px solid rgb(204,204,204);padding-left:1ex">"#,
            "{}</blockquote></div>"
        ),
        escape_lines(attribution),
        message
    )
}

/// Formats the sender as `Name <address>`.
fn sender(orig: &Parsed) -> String {
    if orig.from_name.is_empty() {
        orig.from_address.clone()
    } else {
        format!("{} <{}>", orig.from_name, orig.from_address)
    }
}

/// Formats a unix time as an RFC 2822 date in UTC.
fn format_date(timestamp: i64) -> String {
    DateTime::from_timestamp(timestamp).to_rfc822()
}

/// Removes any leading run of the given prefixes (lowercase) from a subject.
fn strip_prefixes<'a>(subject: &'a str, prefixes: &[&str]) -> &'a str {
    let mut rest = subject.trim();
    loop {
        let lower = rest.to_ascii_lowercase();
        let Some(len) = prefixes
            .iter()
            .find(|prefix| lower.starts_with(**prefix))
            .map(|prefix| prefix.len())
        else {
            return rest;
        };
        rest = rest[len..].trim_start();
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    const ME: &str = "me@example.com";

    fn original() -> Parsed {
        Parsed {
            from_name: "Ann Example".into(),
            from_address: "ann@example.com".into(),
            to: vec!["me@example.com".into(), "bob@example.com".into()],
            cc: vec!["Carol@example.com".to_lowercase(), "ann@example.com".into()],
            subject: "Hello".into(),
            date: 1_796_895_000,
            message_id: Some("m1@example.com".into()),
            references: vec!["r1@example.com".into()],
            text: Some("Line one\nLine two".into()),
            ..Parsed::default()
        }
    }

    fn rendered(msg: &Message) -> String {
        String::from_utf8_lossy(&msg.formatted()).into_owned()
    }

    #[test]
    fn reaction_message_shape() {
        let out = Outgoing {
            to: vec!["ann@example.com".into()],
            subject: "Re: Hello".into(),
            body: "👍\n\nme@example.com reacted to your message.".into(),
            reply: true,
            reaction: Some("👍".into()),
            ..Outgoing::default()
        };
        let raw = build(ME, &out, Some(&original())).unwrap().formatted();
        let parsed = mail_parser::MessageParser::new().parse(&raw).unwrap();
        // The root is the alternative; its parts follow in order.
        let kinds: Vec<String> = parsed
            .parts()
            .skip(1)
            .map(|part| {
                let ct = part.content_type().unwrap();
                format!("{}/{}", ct.ctype(), ct.subtype().unwrap_or_default())
            })
            .collect();
        assert_eq!(
            kinds,
            [
                "text/plain",
                "text/vnd.google.email-reaction+json",
                "text/html"
            ]
        );
        let p = crate::mime::parse(&raw);
        assert_eq!(p.reaction.as_deref(), Some("👍"));
        assert_eq!(p.in_reply_to.as_deref(), Some("m1@example.com"));
        assert_eq!(
            p.references.last().map(String::as_str),
            Some("m1@example.com")
        );
        let json = parsed
            .parts()
            .find(|part| part.is_content_type("text", "vnd.google.email-reaction+json"))
            .unwrap();
        let value: serde_json::Value = serde_json::from_slice(&json.decoded()).unwrap();
        assert_eq!(value, serde_json::json!({"version": 1, "emoji": "👍"}));
    }

    #[test]
    fn reply_prefixes_re_once() {
        for subject in ["Hello", "RE: Hello", "re: Re: Hello"] {
            let p = Parsed {
                subject: subject.into(),
                ..original()
            };
            let d = prefill(ComposeKind::Reply, Some(&p), ME);
            assert_eq!(d.subject, "Re: Hello");
            assert_eq!(d.to, ["ann@example.com"]);
            assert!(d.cc.is_empty());
        }
    }

    #[test]
    fn prefixes_are_stripped_only_for_the_matching_kind() {
        let p = Parsed {
            subject: "Fwd: Hello".into(),
            ..original()
        };
        assert_eq!(
            prefill(ComposeKind::Reply, Some(&p), ME).subject,
            "Re: Fwd: Hello"
        );
        let p = Parsed {
            subject: "Re: Hello".into(),
            ..original()
        };
        assert_eq!(
            prefill(ComposeKind::Forward, Some(&p), ME).subject,
            "Fwd: Re: Hello"
        );
    }

    #[test]
    fn reply_to_own_message_goes_to_its_recipients() {
        let p = Parsed {
            from_address: ME.into(),
            to: vec!["ann@example.com".into(), String::new()],
            ..original()
        };
        let d = prefill(ComposeKind::Reply, Some(&p), ME);
        assert_eq!(d.to, ["ann@example.com"]);
    }

    #[test]
    fn missing_date_is_left_out_of_the_quote() {
        let p = Parsed {
            date: 0,
            ..original()
        };
        let d = prefill(ComposeKind::Reply, Some(&p), ME);
        assert!(
            d.quote
                .starts_with("Ann Example <ann@example.com> wrote:\n> Line one")
        );
        let d = prefill(ComposeKind::Forward, Some(&p), ME);
        assert!(!d.quote.contains("Date:"));
    }

    #[test]
    fn reply_goes_to_reply_to_address() {
        let p = Parsed {
            reply_to: Some("list@example.com".into()),
            ..original()
        };
        assert_eq!(
            prefill(ComposeKind::Reply, Some(&p), ME).to,
            ["list@example.com"]
        );
    }

    #[test]
    fn reply_all_to_own_message_keeps_its_cc() {
        let p = Parsed {
            from_address: ME.into(),
            to: vec!["ann@example.com".into()],
            cc: vec!["carol@example.com".into()],
            ..original()
        };
        let d = prefill(ComposeKind::ReplyAll, Some(&p), ME);
        assert_eq!(d.to, ["ann@example.com"]);
        assert_eq!(d.cc, ["carol@example.com"]);
    }

    #[test]
    fn forward_prefill_lists_attachments() {
        let raw = include_bytes!("../tests/fixtures/attachment_pdf.eml");
        let source = crate::mime::parse(raw);
        let d = prefill(ComposeKind::Forward, Some(&source), ME);
        assert_eq!(d.attachments.len(), 1);
        assert_eq!(d.attachments[0].name, source.attachments[0].name);
        assert_eq!(d.attachments[0].size, source.attachments[0].size);
        assert!(
            prefill(ComposeKind::Reply, Some(&source), ME)
                .attachments
                .is_empty()
        );
        let json = serde_json::to_value(&d).unwrap();
        assert!(json.get("drops_attachments").is_none());
    }

    /// The forward carries the kept files of `raw` in `multipart/mixed`, with the same bytes.
    fn forward_with(raw: &[u8], keep: usize) -> (crate::mime::Parsed, Vec<u8>) {
        let source = crate::mime::parse(raw);
        let listed = source
            .attachments
            .iter()
            .find(|a| a.index == keep)
            .unwrap()
            .clone();
        let out = Outgoing {
            to: vec!["bob@example.com".into()],
            subject: "Fwd: x".into(),
            files: vec![File {
                index: keep,
                name: listed.name.clone(),
                mime: listed.mime.clone(),
                data: crate::mime::attachment_bytes(raw, keep).unwrap(),
            }],
            ..Outgoing::default()
        };
        let sent = build(ME, &out, Some(&source)).unwrap().formatted();
        let parsed = crate::mime::parse(&sent);
        let file = parsed
            .attachments
            .iter()
            .find(|a| a.name == listed.name)
            .expect("the file is in the forward");
        (
            parsed.clone(),
            crate::mime::attachment_bytes(&sent, file.index).unwrap(),
        )
    }

    #[test]
    fn forward_message_carries_attachment() {
        let raw = include_bytes!("../tests/fixtures/attachment_pdf.eml");
        let (sent, bytes) = forward_with(raw, 0);
        assert_eq!(
            sent.attachments[0].size,
            crate::mime::parse(raw).attachments[0].size
        );
        assert_eq!(bytes, crate::mime::attachment_bytes(raw, 0).unwrap());
    }

    #[test]
    fn forward_keeps_nested_attachment_bytes() {
        let raw = include_bytes!("../tests/fixtures/forward_rfc822.eml");
        let (_, bytes) = forward_with(raw, 1);
        assert_eq!(bytes, crate::mime::attachment_bytes(raw, 1).unwrap());
        assert!(bytes.starts_with(b"%PDF-1.4"));
    }

    #[test]
    fn forward_sends_inner_files_once() {
        let raw = include_bytes!("../tests/fixtures/forward_rfc822.eml");
        let parsed = crate::mime::parse(raw);
        assert!(parsed.attachments.iter().any(|a| a.nested));
        let d = prefill(ComposeKind::Forward, Some(&parsed), ME);
        let top: Vec<usize> = parsed
            .attachments
            .iter()
            .filter(|a| !a.nested)
            .map(|a| a.index)
            .collect();
        assert_eq!(
            d.attachments.iter().map(|a| a.index).collect::<Vec<_>>(),
            top
        );
    }

    #[test]
    fn reply_all_excludes_me_and_dedups() {
        let d = prefill(ComposeKind::ReplyAll, Some(&original()), ME);
        assert_eq!(d.to, ["ann@example.com", "bob@example.com"]);
        assert_eq!(d.cc, ["carol@example.com"]);
    }

    #[test]
    fn forward_prefixes_fwd_and_keeps_body() {
        let p = Parsed {
            subject: "FW: Fwd: Hello".into(),
            ..original()
        };
        let d = prefill(ComposeKind::Forward, Some(&p), ME);
        assert_eq!(d.subject, "Fwd: Hello");
        assert!(d.to.is_empty());
        assert!(d.quote.contains("---------- Forwarded message ----------"));
        assert!(d.quote.contains("From: Ann Example <ann@example.com>"));
        assert!(d.quote.contains("Date: Thu, 10 Dec 2026 09:30:00 +0000"));
        assert!(d.quote.contains("Subject: FW: Fwd: Hello"));
        assert!(d.quote.contains("To: me@example.com, bob@example.com"));
        assert!(d.quote.ends_with("Line one\nLine two"));
    }

    #[test]
    fn forward_prefill_puts_message_in_quote() {
        let d = prefill(ComposeKind::Forward, Some(&original()), ME);
        assert_eq!(d.body, "");
        assert!(
            d.quote
                .starts_with("---------- Forwarded message ----------\nFrom: Ann Example"),
            "{}",
            d.quote
        );
        assert!(d.quote.ends_with("Line one\nLine two"));
        let out = Outgoing {
            to: vec!["bob@example.com".into()],
            body: "FYI".into(),
            quote: d.quote.clone(),
            ..Outgoing::default()
        };
        assert_eq!(sent_text(&out).trim_end(), format!("FYI\n\n{}", d.quote));
    }

    #[test]
    fn new_is_empty() {
        assert_eq!(prefill(ComposeKind::New, None, ME), Draft::default());
    }

    #[test]
    fn quoted_body_prefixes_lines_with_gt() {
        let d = prefill(ComposeKind::Reply, Some(&original()), ME);
        assert!(d.quote.contains(
            "On Thu, 10 Dec 2026 09:30:00 +0000, Ann Example <ann@example.com> wrote:\n> Line one\n> Line two"
        ));
    }

    #[test]
    fn quote_prefixes_lines_after_a_lone_cr() {
        let p = Parsed {
            text: Some("Line one\rLine two".into()),
            ..original()
        };
        let d = prefill(ComposeKind::Reply, Some(&p), ME);
        assert!(d.quote.ends_with("> Line one\n> Line two"), "{:?}", d.quote);
    }

    #[test]
    fn quote_falls_back_to_html_text() {
        let p = Parsed {
            text: None,
            html: Some("<p>Hi <b>there</b></p>".into()),
            ..original()
        };
        assert!(
            prefill(ComposeKind::Reply, Some(&p), ME)
                .quote
                .contains("> Hi there")
        );
    }

    #[test]
    fn reply_quote_is_apart_from_body() {
        let d = prefill(ComposeKind::Reply, Some(&original()), ME);
        assert_eq!(d.body, "");
        assert!(d.quote.starts_with("On Thu, 10 Dec 2026"));
        assert!(d.quote.ends_with("> Line one\n> Line two"));
        let d = prefill(ComposeKind::Forward, Some(&original()), ME);
        assert_eq!(d.body, "");
    }

    fn sent_text(out: &Outgoing) -> String {
        let parsed = crate::mime::parse(&build(ME, out, None).unwrap().formatted());
        parsed.text.unwrap_or_default().replace("\r\n", "\n")
    }

    /// The HTML part of a sent message.
    fn sent_html(out: &Outgoing, original: Option<&Parsed>) -> String {
        let parsed = crate::mime::parse(&build(ME, out, original).unwrap().formatted());
        parsed.html.unwrap_or_default()
    }

    /// The HTML of the rich editor is the HTML part, made safe, with the signature once after it and the
    /// hidden quote after that. The text part stays the plain body.
    #[test]
    fn rich_body_html_goes_in_the_html_part() {
        let d = prefill(ComposeKind::Reply, Some(&original()), ME);
        let out = Outgoing {
            to: vec!["ann@example.com".into()],
            body: "Hi bold".into(),
            html: Some(r#"<div>Hi <b>bold</b><script>x()</script></div>"#.into()),
            quote: d.quote,
            reply: true,
            signature: Some(Signature {
                send_as: "local".into(),
                text: "Me".into(),
                html: "<div>Me</div>".into(),
            }),
            ..Outgoing::default()
        };
        let html = sent_html(&out, Some(&original()));
        assert!(html.contains("Hi <b>bold</b>"), "{html}");
        assert!(!html.contains("script"), "{html}");
        assert_eq!(html.matches("gmail_signature").count(), 1, "{html}");
        assert!(
            html.find("gmail_signature") < html.find(r#"class="gmail_quote""#),
            "{html}"
        );
        let text = sent_text(&out);
        assert!(text.starts_with("Hi bold\n\n-- \nMe"), "{text}");
        // No markup from the rich editor; the quote's "Ann Example <ann@example.com> wrote:" keeps its brackets.
        assert!(!text.contains("<b>") && !text.contains("<div"), "{text}");
    }

    /// Review fix: empty HTML from the app gives the HTML part of the body, not an empty part.
    #[test]
    fn empty_html_falls_back_to_the_body() {
        let out = Outgoing {
            to: vec!["ann@example.com".into()],
            body: "Hi there".into(),
            html: Some("  ".into()),
            ..Outgoing::default()
        };
        assert!(sent_html(&out, None).contains("Hi there"));
    }

    /// The draft card sends the draft's own rich text. Its HTML loses the signature and the hidden
    /// quote, which the send adds again.
    #[test]
    fn draft_body_html_drops_signature_and_quote() {
        let d = prefill(ComposeKind::Reply, Some(&original()), ME);
        let mut out = Outgoing {
            to: vec!["ann@example.com".into()],
            body: "Hi bold".into(),
            html: Some("<div>Hi <b>bold</b></div>".into()),
            quote: d.quote.clone(),
            reply: true,
            signature: Some(Signature {
                send_as: "local".into(),
                text: "Me".into(),
                html: "<div>Me</div>".into(),
            }),
            ..Outgoing::default()
        };
        let signed = sent_html(&out, Some(&original()));
        assert_eq!(
            draft_body_html(&signed, &d.quote).as_deref(),
            Some("<div>Hi <b>bold</b></div>")
        );
        out.signature = None;
        let quoted = sent_html(&out, Some(&original()));
        assert_eq!(
            draft_body_html(&quoted, &d.quote).as_deref(),
            Some("<div>Hi <b>bold</b></div>")
        );
        assert_eq!(draft_body_html("<p>x</p>", "").as_deref(), Some("<p>x</p>"));
        assert_eq!(draft_body_html("<p>x</p>", "> gone"), None);
    }

    #[test]
    fn reply_quote_is_a_gmail_quote_block() {
        let d = prefill(ComposeKind::Reply, Some(&original()), ME);
        let out = Outgoing {
            to: vec!["ann@example.com".into()],
            body: "Thanks".into(),
            quote: d.quote,
            reply: true,
            ..Outgoing::default()
        };
        let start = concat!(
            r#"<div class="gmail_quote"><div dir="ltr" class="gmail_attr">"#,
            "On Thu, 10 Dec 2026 09:30:00 +0000, Ann Example &lt;ann@example.com&gt; wrote:<br></div>",
            r#"<blockquote class="gmail_quote" style="margin:0px 0px 0px 0.8ex;border-left:1px solid rgb(204,204,204);padding-left:1ex">"#,
        );
        // Plain original: its lines without `> `.
        let html = sent_html(&out, Some(&original()));
        assert!(html.contains(start), "{html}");
        assert!(html.contains("Line one<br>"), "{html}");
        assert!(html.contains("Line two</blockquote></div>"), "{html}");
        assert!(!html.contains("&gt; Line"), "{html}");
        // HTML original: its HTML, made safe.
        let rich = Parsed {
            html: Some("<p>Line <b>one</b></p><script>x()</script>".into()),
            ..original()
        };
        let html = sent_html(&out, Some(&rich));
        assert!(
            html.contains("<p>Line <b>one</b></p></blockquote>"),
            "{html}"
        );
        assert!(!html.contains("script"), "{html}");
        // The text part keeps the `> ` lines.
        assert!(sent_text(&out).contains("> Line one\n> Line two"));
    }

    #[test]
    fn forward_quote_stays_plain() {
        let d = prefill(ComposeKind::Forward, Some(&original()), ME);
        let out = Outgoing {
            to: vec!["bob@example.com".into()],
            body: "FYI".into(),
            quote: d.quote,
            ..Outgoing::default()
        };
        let html = sent_html(&out, None);
        assert!(!html.contains("gmail_quote"), "{html}");
        assert!(
            html.contains("---------- Forwarded message ----------"),
            "{html}"
        );
    }

    #[test]
    fn send_appends_quote_when_not_shown() {
        let out = Outgoing {
            to: vec!["ann@example.com".into()],
            body: "Thanks".into(),
            quote: "Ann wrote:\n> Line one".into(),
            ..Outgoing::default()
        };
        assert_eq!(
            sent_text(&out).trim_end(),
            "Thanks\n\nAnn wrote:\n> Line one"
        );
    }

    #[test]
    fn signature_goes_between_body_and_hidden_quote() {
        let out = Outgoing {
            to: vec!["ann@example.com".into()],
            body: "Thanks".into(),
            quote: "Ann wrote:\n> Line one".into(),
            signature: Some(Signature {
                send_as: "me@example.com".into(),
                text: "Me".into(),
                html: "<b>Me</b>".into(),
            }),
            ..Outgoing::default()
        };
        assert_eq!(
            sent_text(&out).trim_end(),
            "Thanks\n\n-- \nMe\n\nAnn wrote:\n> Line one"
        );
        let parsed = crate::mime::parse(&build(ME, &out, None).unwrap().formatted());
        let html = parsed.html.unwrap_or_default();
        let (thanks, sig, quote) = (
            html.find("Thanks").unwrap(),
            html.find("<b>Me</b>").unwrap(),
            html.find("Ann wrote:").unwrap(),
        );
        assert!(thanks < sig && sig < quote, "{html}");
    }

    #[test]
    fn send_turns_lone_cr_into_line_ends() {
        let out = Outgoing {
            to: vec!["ann@example.com".into()],
            body: "One\rTwo\r\nThree".into(),
            ..Outgoing::default()
        };
        assert_eq!(sent_text(&out).trim_end(), "One\nTwo\nThree");
        let html = rendered(&build(ME, &out, None).unwrap());
        assert!(html.contains("One<br>"));
    }

    #[test]
    fn send_keeps_body_when_quote_shown() {
        let out = Outgoing {
            to: vec!["ann@example.com".into()],
            body: "Thanks\n\nAnn wrote:\n> Line one".into(),
            quote: "Ann wrote:\n> Line one".into(),
            quote_shown: true,
            ..Outgoing::default()
        };
        assert_eq!(
            sent_text(&out).trim_end(),
            "Thanks\n\nAnn wrote:\n> Line one"
        );
    }

    #[test]
    fn reply_sets_in_reply_to_and_references() {
        let out = Outgoing {
            to: vec!["ann@example.com".into()],
            subject: "Re: Hello".into(),
            body: "Thanks <3 & bye\nSecond".into(),
            reply: true,
            ..Outgoing::default()
        };
        let text = rendered(&build(ME, &out, Some(&original())).unwrap());
        assert!(text.contains("In-Reply-To: <m1@example.com>"));
        assert!(text.contains("References: <r1@example.com> <m1@example.com>"));
        assert!(text.contains("Subject: Re: Hello"));
        assert!(text.contains("multipart/alternative"));
        assert!(text.contains("Thanks &lt;3 &amp; bye<br>"));
    }

    #[test]
    fn forward_has_no_threading_headers() {
        let out = Outgoing {
            to: vec!["ann@example.com".into()],
            ..Outgoing::default()
        };
        let text = rendered(&build(ME, &out, Some(&original())).unwrap());
        assert!(!text.contains("In-Reply-To"));
        assert!(!text.contains("References"));
    }

    #[test]
    fn subject_cannot_inject_headers() {
        let out = Outgoing {
            to: vec!["ann@example.com".into()],
            subject: "x\r\nBcc: evil@x.com".into(),
            ..Outgoing::default()
        };
        let text = rendered(&build(ME, &out, None).unwrap());
        let head = text.split("\r\n\r\n").next().unwrap();
        assert!(head.lines().all(|line| !line.starts_with("Bcc:")));
        assert_eq!(head.matches("Subject:").count(), 1);
    }

    #[test]
    fn non_ascii_subject_and_body_are_encoded() {
        let out = Outgoing {
            to: vec!["ann@example.com".into()],
            subject: "Café ✓".into(),
            body: "Café ✓".into(),
            ..Outgoing::default()
        };
        let msg = build(ME, &out, None).unwrap();
        assert!(msg.formatted().is_ascii());
        let parsed = crate::mime::parse(&msg.formatted());
        assert_eq!(parsed.subject, "Café ✓");
        assert_eq!(parsed.text.as_deref().map(str::trim), Some("Café ✓"));
    }

    #[test]
    fn new_message_has_no_threading_headers() {
        let out = Outgoing {
            to: vec!["ann@example.com".into()],
            ..Outgoing::default()
        };
        let text = rendered(&build(ME, &out, None).unwrap());
        assert!(!text.contains("In-Reply-To"));
    }

    #[test]
    fn bad_address_names_the_address() {
        let out = Outgoing {
            to: vec!["not an address".into()],
            ..Outgoing::default()
        };
        match build(ME, &out, None) {
            Err(Error::Invalid(m)) => assert!(m.contains("not an address")),
            other => panic!("unexpected: {other:?}"),
        }
    }

    #[test]
    fn no_recipient_is_invalid() {
        assert!(matches!(
            build(ME, &Outgoing::default(), None),
            Err(Error::Invalid(_))
        ));
    }
}
