//! MIME parsing: turns raw RFC 822 bytes into the facts the rest of the core needs.

use base64::Engine;
use base64::engine::general_purpose::URL_SAFE_NO_PAD;
use lol_html::{RewriteStrSettings, element, rewrite_str};
use mail_parser::{AddressList, Message, MessageParser, MessagePart, PartKind, html_to_text};

/// Longest snippet in characters.
const SNIPPET_MAX_CHARS: usize = 200;

/// Longest `code_text` in characters.
const CODE_TEXT_MAX_CHARS: usize = 2000;

/// An embedded part that the HTML body references with `cid:`.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Inline {
    /// Content-ID without angle brackets.
    pub cid: String,
    /// Media type, for example `image/png`.
    pub mime: String,
    /// Decoded bytes.
    pub data: Vec<u8>,
}

/// A file attached to a message.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Attachment {
    /// Position for `attachment_bytes`.
    pub index: usize,
    /// File name. `attachment` when the sender gave none.
    pub name: String,
    /// Decoded size in bytes.
    pub size: usize,
    /// Media type, for example `application/pdf`.
    pub mime: String,
    /// True for a file inside an attached message. It travels inside that message's `.eml`.
    pub nested: bool,
}

/// Header facts that tell automatic mail from personal mail.
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct HeaderFacts {
    /// The message has a `List-Unsubscribe` or `List-Unsubscribe-Post` header.
    pub list_unsubscribe: bool,
    /// The message has a `List-Post` header.
    pub list_post: bool,
    /// The message has a `List-Id` header.
    pub list_id: bool,
    /// Value of the `Precedence` header.
    pub precedence: Option<String>,
    /// Value of the `Auto-Submitted` header.
    pub auto_submitted: Option<String>,
    /// The message has an `X-Auto-Response-Suppress` header.
    pub auto_response_suppress: bool,
    /// Value of the `X-AMAZON-MAIL-RELAY-TYPE` header (Amazon SES).
    pub amazon_relay_type: Option<String>,
}

/// The parsed form of one message.
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct Parsed {
    /// Display name of the sender. Empty when missing.
    pub from_name: String,
    /// Sender address in lowercase. Empty when missing.
    pub from_address: String,
    /// Recipient addresses in lowercase.
    pub to: Vec<String>,
    /// First `Reply-To` address in lowercase, when the message has one.
    pub reply_to: Option<String>,
    /// Copy recipient addresses in lowercase.
    pub cc: Vec<String>,
    /// Hidden recipient addresses in lowercase. Only drafts and sent copies have them.
    pub bcc: Vec<String>,
    /// The first id of the `In-Reply-To` header, without angle brackets.
    pub in_reply_to: Option<String>,
    /// The `X-Leaf-Unfinished` header of a draft of Leaf Mail: address text that was not valid yet, as JSON.
    pub unfinished: Option<String>,
    /// The `X-Leaf-Signature` header of a draft of Leaf Mail: the name of its signature.
    pub signature: Option<String>,
    /// The `X-Leaf-Forward` header of a forward draft of Leaf Mail: the `Message-ID` of the forwarded message.
    pub forward: Option<String>,
    /// The `X-Leaf-Forward-Attachments` header of a forward draft: the indexes of the kept attachments of the
    /// forwarded message. Empty without it.
    pub forward_attachments: Vec<usize>,
    /// Decoded subject. Empty when missing.
    pub subject: String,
    /// Send time in unix seconds. 0 when the Date header is missing or invalid.
    pub date: i64,
    /// Message-ID without angle brackets.
    pub message_id: Option<String>,
    /// Ids from the References header, without angle brackets.
    pub references: Vec<String>,
    /// Plain text body, when the message has one.
    pub text: Option<String>,
    /// HTML body, when the message has one.
    pub html: Option<String>,
    /// Parts that the HTML body can show with `cid:`. Some senders also list these parts as attachments.
    pub inline: Vec<Inline>,
    /// Files the user can save.
    pub attachments: Vec<Attachment>,
    /// The message holds a calendar part.
    pub has_calendar: bool,
    /// Header facts for categorization.
    pub headers: HeaderFacts,
    /// The emoji of a valid Gmail reaction (`text/vnd.google.email-reaction+json`), else `None`.
    pub reaction: Option<String>,
}

/// The media type of the part of a Gmail reaction.
const REACTION_TYPE: (&str, &str) = ("text", "vnd.google.email-reaction+json");

/// Most own reactions to one message, and most distinct To and Cc addresses, for a reaction (Gmail's limits).
const REACTION_LIMIT: usize = 20;

/// True for the part of a Gmail reaction. It is never a file to save.
fn is_reaction_part(part: &MessagePart) -> bool {
    part.is_content_type(REACTION_TYPE.0, REACTION_TYPE.1)
}

/// The emoji of the first reaction part, when its JSON is `{"version":1,"emoji":"…"}` with an integer version 1 and an
/// emoji with no ASCII letters or digits. Malformed gives `None`: the mail is ordinary mail.
fn reaction(message: &Message) -> Option<String> {
    let part = message.parts().find(|p| is_reaction_part(p))?;
    let json: serde_json::Value = serde_json::from_slice(&part.decoded()).ok()?;
    let version = json.get("version")?;
    let emoji = json.get("emoji")?.as_str()?;
    (version.as_u64() == Some(1) && is_emoji(emoji)).then(|| emoji.to_owned())
}

/// Longest emoji, in bytes, that a reaction takes. The longest ZWJ sequences are about 35 bytes.
const EMOJI_MAX_BYTES: usize = 64;

/// True for a string that can be the emoji of a reaction: not empty, short, no ASCII letters, digits or white space.
// ponytail: not a full TR51 one-emoji check. Add `unicode-segmentation` with a one-grapheme check if bad reactions
// pass.
pub fn is_emoji(emoji: &str) -> bool {
    !emoji.is_empty()
        && emoji.len() <= EMOJI_MAX_BYTES
        && !emoji
            .chars()
            .any(|c| c.is_ascii_alphanumeric() || c.is_whitespace() || c.is_control())
}

/// True when the user `me` may react to the message, by Gmail's rules that IMAP can see: not list mail, at most 20
/// distinct To and Cc addresses, `me` in To or Cc, no Reply-To other than the sender, and fewer than 20 own
/// reactions (`mine`).
pub fn can_react(p: &Parsed, me: &str, mine: usize) -> bool {
    let me = me.to_lowercase();
    let people: std::collections::HashSet<String> =
        p.to.iter().chain(&p.cc).map(|a| a.to_lowercase()).collect();
    !(p.headers.list_id || p.headers.list_post)
        && people.len() <= REACTION_LIMIT
        && people.contains(&me)
        && p.reply_to
            .as_ref()
            .is_none_or(|r| r.eq_ignore_ascii_case(&p.from_address))
        && mine < REACTION_LIMIT
}

/// Parses raw message bytes. Never fails: bad input gives empty fields.
pub fn parse(raw: &[u8]) -> Parsed {
    let Some(message) = MessageParser::new().parse(raw) else {
        return Parsed::default();
    };
    let sender = message.from().and_then(|list| list.first());
    let headers = message.headers();
    let header_text = |name: &str| {
        headers
            .value(name)
            .and_then(|value| value.as_text())
            .map(|text| text.trim().to_owned())
    };

    // A header of a Leaf Mail draft. The value is base64 text, so no header encoding or folding changes it.
    let leaf_header = |name: &str| {
        headers
            .get(name)
            .and_then(|h| {
                let text = String::from_utf8_lossy(h.raw_value()).replace(char::is_whitespace, "");
                URL_SAFE_NO_PAD.decode(text).ok()
            })
            .and_then(|bytes| String::from_utf8(bytes).ok())
    };

    let mut parsed = Parsed {
        from_name: sender.and_then(|m| m.name()).unwrap_or_default().to_owned(),
        from_address: sender
            .and_then(|m| m.address())
            .unwrap_or_default()
            .to_lowercase(),
        to: addresses(message.to()),
        reply_to: addresses(message.reply_to()).into_iter().next(),
        cc: addresses(message.cc()),
        bcc: addresses(message.bcc()),
        in_reply_to: message
            .in_reply_to()
            .and_then(|list| list.get(0).map(str::to_owned)),
        unfinished: leaf_header(crate::compose::UNFINISHED),
        signature: leaf_header(crate::compose::SIGNATURE),
        forward: leaf_header(crate::compose::FORWARD),
        forward_attachments: header_text(crate::compose::FORWARD_ATTACHMENTS)
            .map(|list| {
                list.split(',')
                    .filter_map(|i| i.trim().parse().ok())
                    .collect()
            })
            .unwrap_or_default(),
        subject: message.subject().unwrap_or_default().to_owned(),
        date: message
            .date()
            .filter(|date| date.is_valid())
            .map_or(0, |date| date.to_timestamp()),
        message_id: message.message_id().map(str::to_owned),
        references: message.references().map_or_else(Vec::new, |list| {
            (0..list.len())
                .filter_map(|i| list.get(i))
                .map(str::to_owned)
                .collect()
        }),
        text: join_bodies(message.text_body(), |kind| matches!(kind, PartKind::Text)),
        html: join_bodies(message.html_body(), |kind| matches!(kind, PartKind::Html)),
        inline: message
            .parts()
            .filter(|part| part.content_id().is_some() && is_binary(part))
            .map(|part| Inline {
                cid: part.content_id().unwrap_or_default().to_owned(),
                mime: media_type(&part),
                data: part.decoded().into_owned(),
            })
            .collect(),
        attachments: attachment_walk(&message)
            .into_iter()
            .enumerate()
            .filter(|(_, (part, _))| !is_cid_part(part) && !is_reaction_part(part))
            .map(|(index, (part, depth))| Attachment {
                index,
                name: part.attachment_name().unwrap_or("attachment").to_owned(),
                size: part.decoded_len(),
                mime: media_type(&part),
                nested: depth > 1,
            })
            .collect(),
        has_calendar: message.parts().any(|part| {
            part.is_content_type("text", "calendar") || part.is_content_type("application", "ics")
        }),
        headers: HeaderFacts {
            list_unsubscribe: headers.contains("List-Unsubscribe")
                || headers.contains("List-Unsubscribe-Post"),
            list_post: headers.contains("List-Post"),
            list_id: headers.contains("List-Id"),
            precedence: header_text("Precedence"),
            auto_submitted: header_text("Auto-Submitted"),
            auto_response_suppress: headers.contains("X-Auto-Response-Suppress"),
            amazon_relay_type: header_text("X-AMAZON-MAIL-RELAY-TYPE"),
        },
        reaction: reaction(&message),
    };
    if parsed.reaction.is_none() {
        parsed.reaction = outlook_reaction(parsed.text.as_deref(), parsed.html.as_deref());
    }
    parsed
}

/// Outlook's reaction names, in the `[like]` text and the image file names, and their emoji.
const OUTLOOK_REACTIONS: [(&str, &str); 6] = [
    ("like", "👍"),
    ("heart", "❤️"),
    ("laugh", "😆"),
    ("surprised", "😮"),
    ("sad", "😢"),
    ("celebrate", "🎉"),
];

/// How far into the HTML body Outlook's reaction banner can be. The quoted message comes after it.
const OUTLOOK_BANNER_BYTES: usize = 4096;

/// The emoji of an Outlook / Microsoft 365 reaction mail, else `None`. Outlook sends no reaction part: the plain text
/// starts with "[like]  Name reacted to your message:", and the HTML starts with a banner whose image is
/// `…/assets/reaction/like.png`, then the quoted message. The image name does not depend on the language, so the HTML
/// banner alone is enough; the text needs the English words. An emoji in the banner text wins over the name.
fn outlook_reaction(text: Option<&str>, html: Option<&str>) -> Option<String> {
    let emoji_of = |name: &str| {
        OUTLOOK_REACTIONS
            .iter()
            .find(|(key, _)| key.eq_ignore_ascii_case(name))
            .map(|(_, emoji)| (*emoji).to_owned())
    };
    // The banner: the top of the HTML, up to the rule or the header block of the quoted message.
    let banner = html.map(|html| {
        let mut end = OUTLOOK_BANNER_BYTES.min(html.len());
        while !html.is_char_boundary(end) {
            end -= 1;
        }
        // A reply that quotes a reaction mail has the banner inside its quote, so the scan ends at any quote mark,
        // in any case.
        let mut top = html[..end].to_ascii_lowercase();
        let quote = [
            "<hr",
            "divrplyfwdmsg",
            "<blockquote",
            "gmail_quote",
            "moz-cite-prefix",
            "appendonsend",
        ]
        .iter()
        .filter_map(|mark| top.find(mark))
        .min()
        .unwrap_or(top.len());
        top.truncate(quote);
        top
    });
    // An Outlook banner: the image of the reaction, and an emoji in its own text, when it has one.
    let from_html = banner.as_deref().and_then(|banner| {
        let start = banner.find("/assets/reaction/")? + "/assets/reaction/".len();
        let name = banner[start..].split('.').next()?;
        let emoji = emoji_of(name)?;
        let shown = banner.split(['<', '>']).map(str::trim).find(|cell| {
            is_emoji(cell)
                && cell
                    .chars()
                    .any(|c| matches!(c, '\u{2600}'..='\u{27BF}' | '\u{1F000}'..))
        });
        Some(shown.map_or(emoji, str::to_owned))
    });
    from_html.or_else(|| {
        let line = text?.lines().map(str::trim).find(|l| !l.is_empty())?;
        let rest = line.strip_prefix('[')?;
        let (name, words) = rest.split_once(']')?;
        words
            .contains("reacted to your message")
            .then(|| emoji_of(name))
            .flatten()
    })
}

/// One `;` piece of an `Authentication-Results` value: its words outside comments and quoted strings, and the
/// text of its comments. A quoted string stays one opaque word, so it cannot add words.
struct ResultPiece {
    words: Vec<String>,
    comments: String,
}

/// Splits an `Authentication-Results` value (RFC 8601) at the `;` outside comments and quoted strings. Gives no
/// pieces when a quote or a comment does not close.
fn result_pieces(value: &str) -> Vec<ResultPiece> {
    let (mut pieces, mut outside, mut comments) = (Vec::new(), String::new(), String::new());
    let (mut depth, mut quoted, mut escaped) = (0u32, false, false);
    for c in value.chars() {
        if escaped {
            escaped = false;
            if depth > 0 {
                comments.push(c);
            }
            continue;
        }
        match c {
            '\\' if quoted || depth > 0 => escaped = true,
            '"' if depth == 0 => {
                quoted = !quoted;
                // The quoted text becomes the mark `"` in its word.
                if quoted {
                    outside.push('"');
                }
            }
            _ if quoted => {}
            '(' => {
                depth += 1;
                if depth == 1 {
                    outside.push(' ');
                } else {
                    comments.push(c);
                }
            }
            ')' if depth > 0 => {
                depth -= 1;
                comments.push(if depth == 0 { ' ' } else { c });
            }
            _ if depth > 0 => comments.push(c),
            ';' => pieces.push(ResultPiece {
                words: std::mem::take(&mut outside)
                    .split_whitespace()
                    .map(str::to_lowercase)
                    .collect(),
                comments: std::mem::take(&mut comments).to_lowercase(),
            }),
            _ => outside.push(c),
        }
    }
    // An unclosed quote or comment makes the value unreadable. No piece counts.
    if quoted || depth > 0 || escaped {
        return Vec::new();
    }
    pieces.push(ResultPiece {
        words: outside.split_whitespace().map(str::to_lowercase).collect(),
        comments: comments.to_lowercase(),
    });
    pieces
}

/// Tells if Gmail found that the message passed DMARC for `from_domain` (lower case), under an enforced policy
/// (`p=quarantine` or `p=reject`), as BIMI asks.
///
/// Only the topmost `Authentication-Results` header counts, and only when Gmail (`mx.google.com`) wrote it. Gmail
/// adds its header above all others, so a sender cannot forge it with a header of its own. Mail that Gmail did
/// not receive (imported or appended over IMAP) has a header of the sender on top. It is out of scope and can
/// give a wrong result here. Every `dmarc` result of the header must pass, and there must be one.
pub fn gmail_dmarc_pass(raw: &[u8], from_domain: &str) -> bool {
    let end = raw
        .windows(4)
        .position(|w| w == b"\r\n\r\n")
        .unwrap_or(raw.len());
    let head = String::from_utf8_lossy(&raw[..end])
        .replace("\r\n ", " ")
        .replace("\r\n\t", " ");
    let Some(value) = head.split("\r\n").find_map(|line| {
        let (name, value) = line.split_once(':')?;
        name.trim()
            .eq_ignore_ascii_case("authentication-results")
            .then_some(value)
    }) else {
        return false;
    };
    let pieces = result_pieces(value);
    if pieces
        .first()
        .and_then(|p| p.words.first())
        .is_none_or(|id| id != "mx.google.com")
    {
        return false;
    }
    let dmarc: Vec<&ResultPiece> = pieces[1..]
        .iter()
        .filter(|p| {
            p.words
                .first()
                .is_some_and(|m| m == "dmarc" || m.starts_with("dmarc="))
        })
        .collect();
    let from = format!("header.from={from_domain}");
    !dmarc.is_empty()
        && dmarc.iter().all(|p| {
            let policy = p.comments.split_whitespace();
            p.words[0] == "dmarc=pass"
                && p.words.contains(&from)
                && policy
                    .into_iter()
                    .any(|w| w == "p=reject" || w == "p=quarantine")
        })
}

/// Returns a short preview of the body: at most 200 characters, whitespace collapsed.
pub fn snippet(parsed: &Parsed) -> String {
    let text = plain_text(parsed).replace(is_filler, "");
    let collapsed = text.split_whitespace().collect::<Vec<_>>().join(" ");
    collapsed.chars().take(SNIPPET_MAX_CHARS).collect()
}

/// True for the invisible characters that mail pads its preheader with, such as `&#847;` and `&zwnj;`, so a snippet
/// keeps only words. The line and paragraph separators (U+2028, U+2029) of the spec's set stay: they are white
/// space, so the collapse turns them into a space and the words on each side stay apart.
fn is_filler(c: char) -> bool {
    matches!(c, '\u{034F}' | '\u{00AD}' | '\u{180E}' | '\u{200B}'..='\u{200F}' | '\u{202A}'..='\u{202E}' | '\u{2060}'..='\u{2064}' | '\u{FEFF}')
}

/// Names the attachments of a message for its notification: `none`, `images` when every attachment is an
/// image, else `files`. With no attachment, an inline (`cid:`) image, such as a pasted screenshot, gives `images`.
pub fn attachment_kind(parsed: &Parsed) -> &'static str {
    match &parsed.attachments[..] {
        [] if parsed.inline.iter().any(|i| i.mime.starts_with("image/")) => "images",
        [] => "none",
        files if files.iter().all(|a| a.mime.starts_with("image/")) => "images",
        _ => "files",
    }
}

/// Returns the body as plain text: the text part, or the HTML part with tags removed.
pub fn plain_text(parsed: &Parsed) -> String {
    match (&parsed.text, &parsed.html) {
        (Some(text), _) => text.clone(),
        (None, Some(html)) => html_to_text(html),
        (None, None) => String::new(),
    }
}

/// Returns the text that the app searches for a one-time code: the subject, a newline, then the new text of
/// the body, at most 2,000 characters. Quoted text is not included: lines that start with `>`, all text from an
/// "On ... wrote:" line (also when wrapped over up to 3 lines), and `blockquote` and `.gmail_quote` elements of an HTML body.
pub fn code_text(subject: &str, parsed: &Parsed) -> String {
    let body = match (&parsed.text, &parsed.html) {
        (Some(text), _) => text.clone(),
        (None, Some(html)) => html_without_quotes(html),
        (None, None) => String::new(),
    };
    let mut kept: Vec<&str> = Vec::new();
    for line in body.lines().map(str::trim) {
        if line.ends_with("wrote:") {
            // Gmail can wrap the "On ... wrote:" line, so its start can be up to 2 lines before. A "wrote:" line with
            // no "On" start is new text.
            let start = if line.starts_with("On ") {
                Some(kept.len())
            } else {
                kept.iter()
                    .rposition(|l| l.starts_with("On "))
                    .filter(|&i| kept.len() - i <= 2)
            };
            if let Some(start) = start {
                kept.truncate(start);
                break;
            }
        }
        if !line.starts_with('>') {
            kept.push(line);
        }
    }
    format!("{subject}\n{}", kept.join("\n"))
        .chars()
        .take(CODE_TEXT_MAX_CHARS)
        .collect()
}

/// CSS selectors of the HTML history blocks that `render::history` also finds. One-time codes skip them.
const HISTORY_SELECTOR: &str = ".gmail_quote_container, .gmail_quote, blockquote[type=cite], \
.moz-cite-prefix, #appendonsend, #divRplyFwdMsg";

/// Ends of an "On … wrote:" line in the languages that Spark reads: English, German, French, Spanish, Italian,
/// Portuguese and Dutch.
const WROTE_ENDS: [&str; 10] = [
    "wrote:",
    "writes:",
    "schrieb:",
    "geschrieben:",
    "a écrit :",
    "a écrit:",
    "escribió:",
    "ha scritto:",
    "escreveu:",
    "schreef:",
];

/// Verbs that German and Dutch put before the sender, as Gmail's "Am Mo., 1. Juni 2026 um 10:00 schrieb Ann <a@x>:".
/// A line that holds one and ends with `:` is an "On … wrote:" line too.
const WROTE_VERBS: [&str; 2] = [" schrieb ", " schreef "];

/// Starts of an "On … wrote:" line, in the same languages.
const WROTE_STARTS: [&str; 7] = ["On ", "Am ", "Le ", "El ", "Il ", "Em ", "Op "];

/// The first line of an Outlook header block, in the same languages.
const FROM_HEADERS: [&str; 6] = ["From:", "Von:", "De :", "De:", "Da:", "Van:"];

/// The other lines of an Outlook header block, in the same languages.
const OTHER_HEADERS: [&str; 26] = [
    "Sent:",
    "Date:",
    "To:",
    "Cc:",
    "Subject:",
    "Gesendet:",
    "Datum:",
    "An:",
    "Betreff:",
    "Envoyé :",
    "Envoyé:",
    "Date :",
    "À :",
    "Objet :",
    "Objet:",
    "Enviado:",
    "Fecha:",
    "Para:",
    "Asunto:",
    "Inviato:",
    "Data:",
    "Oggetto:",
    "Assunto:",
    "Verzonden:",
    "Aan:",
    "Onderwerp:",
];

/// "Original Message" in the same languages, inside a `-----` separator line.
const ORIGINAL_MESSAGE: [&str; 7] = [
    "original message",
    "ursprüngliche nachricht",
    "mensaje original",
    "message d'origine",
    "messaggio originale",
    "mensagem original",
    "oorspronkelijk bericht",
];

/// "Forwarded message" in the same languages, inside a `----------` separator line.
const FORWARDED_MESSAGE: [&str; 7] = [
    "forwarded message",
    "weitergeleitete nachricht",
    "mensaje reenviado",
    "message transféré",
    "messaggio inoltrato",
    "mensagem encaminhada",
    "doorgestuurd bericht",
];

/// True when a trimmed line is a dashed separator around one of `names`, as `-----Original Message-----`.
fn dashed(trimmed: &str, dashes: usize, names: &[&str]) -> bool {
    let lower = trimmed.to_lowercase();
    lower.starts_with(&"-".repeat(dashes)) && names.iter().any(|name| lower.contains(name))
}

/// Splits plain text into the new text and its trailing quoted history: from the first `>` line, "On … wrote:"
/// header (wrapped over up to 3 lines), `-----Original Message-----` line, `_____` separator before a header block, or
/// Outlook `From:` block, to the end. Headers and separators are read in English, German, French, Spanish, Italian,
/// Portuguese and Dutch, as Spark reads them.
///
/// Gives no history when forwarded content comes first (or the Outlook block of a forward, by `subject`), when new text
/// follows quoted lines (an inline reply), or when no new text comes before the history.
pub fn split_plain_history(text: &str, subject: &str) -> (String, Option<String>) {
    let whole = || (text.to_owned(), None);
    let forward = ["fw:", "fwd:", "wg:"]
        .iter()
        .any(|start| subject.trim_start().to_lowercase().starts_with(start));
    let lines: Vec<&str> = text.lines().collect();
    let header =
        |line: &str, wanted: &[&str]| wanted.iter().any(|w| line.trim_start().starts_with(w));
    let mut start = None;
    for (i, line) in lines.iter().enumerate() {
        let trimmed = line.trim();
        if dashed(trimmed, 10, &FORWARDED_MESSAGE)
            || trimmed.starts_with("Begin forwarded message:")
        {
            return whole();
        }
        let block_at = |at: usize| {
            lines.get(at).is_some_and(|l| header(l, &FROM_HEADERS))
                && lines
                    .get(at + 1)
                    .is_some_and(|next| header(next, &OTHER_HEADERS))
        };
        let outlook = block_at(i);
        // An Outlook separator: a line of underscores right before a header block.
        let separator = trimmed.len() >= 10 && trimmed.chars().all(|c| c == '_') && block_at(i + 1);
        if (outlook || separator) && forward {
            return whole();
        }
        // `-----Original Message-----`; Thunderbird's forward line has 8 dashes and is not history.
        let original = dashed(trimmed, 5, &ORIGINAL_MESSAGE) && !trimmed.starts_with("------");
        let wrote = WROTE_ENDS.iter().any(|end| trimmed.ends_with(end))
            || (trimmed.ends_with(':') && WROTE_VERBS.iter().any(|verb| trimmed.contains(verb)));
        if wrote {
            // Gmail can wrap the "On ... wrote:" line, so its start can be up to 2 lines before. The last "On " line
            // is the start, so new text such as "On it, thanks!" just above stays new.
            start = (i.saturating_sub(2)..=i).rev().find(|&j| {
                WROTE_STARTS
                    .iter()
                    .any(|on| lines[j].trim_start().starts_with(on))
            });
        } else if trimmed.starts_with('>') || original || outlook || separator {
            start = Some(i);
        }
        if start.is_some() {
            break;
        }
    }
    let Some(start) = start else {
        return whole();
    };
    let new = lines[..start].join("\n");
    // A quote line, then new text: an inline reply shows whole, also under an "On ... wrote:" line.
    let mut quoted_only = lines[start..]
        .iter()
        .skip_while(|l| !l.trim().starts_with('>'));
    let inline = quoted_only
        .find(|l| !(l.trim().starts_with('>') || l.trim().is_empty()))
        .is_some();
    if new.trim().is_empty() || inline {
        return whole();
    }
    (new.trim_end().to_owned(), Some(lines[start..].join("\n")))
}

/// The text of HTML without its `blockquote` and history elements. HTML that the rewriter cannot read gives no text,
/// so a quoted code cannot get through.
fn html_without_quotes(html: &str) -> String {
    let settings = RewriteStrSettings::new().append_element_content_handler(element!(
        &format!("blockquote, {HISTORY_SELECTOR}"),
        |el| {
            el.remove();
            Ok(())
        }
    ));
    rewrite_str(html, settings)
        .map(|html| html_to_text(&html))
        .unwrap_or_default()
}

/// Returns the decoded bytes of the attachment at `index`, as listed in `Parsed::attachments`.
pub fn attachment_bytes(raw: &[u8], index: usize) -> Option<Vec<u8>> {
    let message: Message = MessageParser::new().parse(raw)?;
    let (part, _) = attachment_walk(&message).into_iter().nth(index)?;
    Some(part.decoded().into_owned())
}

/// How deep the walk goes into attached messages.
const ATTACHED_DEPTH: usize = 3;

/// Lists the attachments of a message depth first: each attachment, and after an attached message (the `.eml`
/// entry) the attachments of that message, down to [`ATTACHED_DEPTH`] levels. The position in this list is the
/// attachment index. Each part comes with its depth: 1 for the files of the message itself.
fn attachment_walk<'m>(message: &'m Message) -> Vec<(MessagePart<'m>, usize)> {
    fn walk<'m>(
        message: mail_parser::MessageRef<'m>,
        depth: usize,
        out: &mut Vec<(MessagePart<'m>, usize)>,
    ) {
        for part in message.attachments() {
            let inner = match part.kind() {
                PartKind::Message(inner) if depth < ATTACHED_DEPTH => Some(inner),
                _ => None,
            };
            out.push((part, depth));
            if let Some(inner) = inner {
                walk(inner, depth + 1, out);
            }
        }
    }
    let mut out = Vec::new();
    walk(message.root(), 1, &mut out);
    out
}

/// Lists the lowercase addresses of an address header.
fn addresses(list: Option<AddressList>) -> Vec<String> {
    list.map_or_else(Vec::new, |list| {
        list.mailboxes()
            .filter_map(|m| m.address())
            .map(str::to_lowercase)
            .collect()
    })
}

/// Joins the text of the body parts of one kind. The body lists can hold a stand-in of the other kind.
fn join_bodies<'m>(
    parts: impl Iterator<Item = MessagePart<'m>>,
    wanted: impl Fn(PartKind) -> bool,
) -> Option<String> {
    let bodies: Vec<String> = parts
        .filter(|part| wanted(part.kind()))
        .filter_map(|part| part.text())
        .map(|text| text.into_owned())
        .collect();
    (!bodies.is_empty()).then(|| bodies.join("\n"))
}

/// Tells whether a part is an embedded binary that an HTML body can reference with `cid:`.
fn is_cid_part(part: &MessagePart) -> bool {
    part.content_id().is_some() && part.is_inline() && is_binary(part)
}

/// Tells whether a part holds binary data, for example an image.
fn is_binary(part: &MessagePart) -> bool {
    matches!(part.kind(), PartKind::Binary | PartKind::InlineBinary)
}

/// Returns `type/subtype` of a part, or `application/octet-stream` when it has none.
fn media_type(part: &MessagePart) -> String {
    part.content_type().map_or_else(
        || "application/octet-stream".to_owned(),
        |ct| format!("{}/{}", ct.ctype(), ct.subtype().unwrap_or("octet-stream")).to_lowercase(),
    )
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn nested_rfc822_attachments_listed() {
        let raw = include_bytes!("../tests/fixtures/forward_rfc822.eml");
        let p = parse(raw);
        let names: Vec<&str> = p.attachments.iter().map(|a| a.name.as_str()).collect();
        assert_eq!(names, ["Quarter report.eml", "report.pdf"]);
        let pdf = &p.attachments[1];
        assert_eq!(pdf.mime, "application/pdf");
        let bytes = attachment_bytes(raw, pdf.index).unwrap();
        assert!(bytes.starts_with(b"%PDF-1.4"));
        assert_eq!(bytes.len(), pdf.size);
    }

    #[test]
    fn new_mail_reports_attachment_kind() {
        let image = b"Content-Type: multipart/mixed; boundary=\"b\"\r\n\r\n--b\r\n\
Content-Type: image/png; name=\"photo.png\"\r\nContent-Disposition: attachment; filename=\"photo.png\"\r\n\
Content-Transfer-Encoding: base64\r\n\r\niVBORw0KGgo=\r\n--b--\r\n";
        assert_eq!(attachment_kind(&parse(image)), "images");
        let pdf = include_bytes!("../tests/fixtures/attachment_pdf.eml");
        assert_eq!(attachment_kind(&parse(pdf)), "files");
        assert_eq!(
            attachment_kind(&parse(include_bytes!("../tests/fixtures/plain.eml"))),
            "none"
        );
        // A pasted screenshot is an inline image, not an attachment.
        let pasted = parse(include_bytes!("../tests/fixtures/html_cid.eml"));
        assert!(pasted.attachments.is_empty());
        assert_eq!(attachment_kind(&pasted), "images");
    }

    #[test]
    fn snippet_drops_filler() {
        let p = parse(include_bytes!("../tests/fixtures/preheader_filler.eml"));
        let s = snippet(&p);
        assert_eq!(s, "Your package arrives today Track it here");
        assert!(!s.contains(['\u{034F}', '\u{200C}', '\u{00AD}', '\u{FEFF}']));

        // Separators of lines are white space: the words stay apart.
        let lines = Parsed {
            text: Some("end\u{2028}Next".into()),
            ..Parsed::default()
        };
        assert_eq!(snippet(&lines), "end Next");
    }

    /// A preheader of only invisible filler must not fill the whole snippet: the notification summary is the text
    /// of the mail.
    #[test]
    fn filler_preheader_gave_blank_summary() {
        let p = parse(include_bytes!("../tests/fixtures/preheader_blank.eml"));
        let before_fix: String = plain_text(&p)
            .split_whitespace()
            .collect::<Vec<_>>()
            .join(" ")
            .chars()
            .take(SNIPPET_MAX_CHARS)
            .collect();
        assert!(!before_fix.is_empty());
        assert!(
            before_fix
                .chars()
                .all(|c| is_filler(c) || c.is_whitespace()),
            "{before_fix:?}"
        );
        assert_eq!(snippet(&p), "Track it here");
    }

    #[test]
    fn plain_history_splits() {
        let (text, quote) = split_plain_history("New\n\nOn Mon, A wrote:\n> Old", "Re: x");
        assert_eq!(text, "New");
        assert!(quote.unwrap().starts_with("On Mon"));

        let (text, quote) =
            split_plain_history("New\n-----Original Message-----\nFrom: A\nOld", "RE: x");
        assert_eq!(text, "New");
        assert!(quote.unwrap().starts_with("-----Original"));

        let (text, quote) = split_plain_history("New\nFrom: A\nSent: Monday\nOld", "RE: x");
        assert_eq!(text, "New");
        assert!(quote.unwrap().starts_with("From: A"));

        // A forward, an inline reply and a quote alone show whole.
        let whole = |text: &str, subject: &str| split_plain_history(text, subject).1.is_none();
        assert!(whole("See below\nFrom: A\nSent: Monday\nOld", "Fwd: x"));
        assert!(whole(
            "Hi\n---------- Forwarded message ---------\n> Old",
            "x"
        ));
        assert!(whole("> Q1\nA1\n> Q2\nA2", "Re: x"));
        assert!(whole("Hi\n> Q1\nA1", "Re: x"));
        assert!(whole("> Only old", "Re: x"));
        assert!(whole("Hi\nOn Mon, A wrote:\n> Q1\nA1\n> Q2\nA2", "Re: x"));

        // New text that starts with "On " just above the "On ... wrote:" line stays new.
        let (text, quote) =
            split_plain_history("Hi\nOn it, thanks!\nOn Mon, A wrote:\n> Old", "Re: x");
        assert_eq!(text, "Hi\nOn it, thanks!");
        assert!(quote.unwrap().starts_with("On Mon"));
    }

    /// Reply headers and separators in other languages, as Spark reads them, start the history too.
    #[test]
    fn plain_history_in_other_languages() {
        let starts = |text: &str, start: &str| {
            let (new, quote) = split_plain_history(text, "Re: x");
            assert_eq!(new, "Neu", "{text}");
            assert!(quote.is_some_and(|q| q.starts_with(start)), "{text}");
        };
        starts("Neu\nAm Mo., 1. Juni schrieb A:\n> Alt", "Am Mo.");
        starts("Neu\nLe lun. 1 juin, A a écrit :\n> Ancien", "Le lun.");
        starts("Neu\nEl lun, 1 jun, A escribió:\n> Viejo", "El lun");
        starts("Neu\nIl giorno lun, A ha scritto:\n> Vecchio", "Il giorno");
        starts("Neu\nEm seg, 1 de jun, A escreveu:\n> Antigo", "Em seg");
        starts("Neu\nOp ma 1 jun, A schreef:\n> Oud", "Op ma");
        starts(
            "Neu\n-----Ursprüngliche Nachricht-----\nVon: A\nAlt",
            "-----Urspr",
        );
        starts("Neu\nVon: A\nGesendet: Montag\nAlt", "Von: A");
        starts("Neu\nDe : A\nEnvoyé : lundi\nAncien", "De : A");
        starts(
            "Neu\n________________________________\nFrom: A\nSent: Monday\nOld",
            "_____",
        );
        // A forward in another language shows whole.
        assert!(
            split_plain_history(
                "Neu\n---------- Weitergeleitete Nachricht ---------\nVon: A\nAlt",
                "WG: x"
            )
            .1
            .is_none()
        );
    }

    #[test]
    fn code_text_cuts_only_at_an_on_wrote_line() {
        let parsed = |text: &str| Parsed {
            text: Some(text.into()),
            ..Parsed::default()
        };
        // No "On" line near "wrote:": the text after it is new text.
        let kept = code_text("Hi", &parsed("Sam wrote:\nYour code is 482913\n"));
        assert_eq!(kept, "Hi\nSam wrote:\nYour code is 482913");
        // A wrapped "On ... wrote:" line is cut with its start.
        let cut = code_text(
            "Hi",
            &parsed("Thanks\nOn Mon, Jan 1, 2024 Sam <sam@\nexample.com> wrote:\ncode 999999\n"),
        );
        assert_eq!(cut, "Hi\nThanks");
    }

    #[test]
    fn dmarc_pass_only_from_gmail_on_top() {
        let pass = b"Authentication-Results: mx.google.com;\r\n       dkim=pass header.i=@a.com;\r\n       \
                     dmarc=pass (p=REJECT) header.from=a.com\r\nFrom: x@a.com\r\n\r\nbody";
        assert!(gmail_dmarc_pass(pass, "a.com"));
        assert!(!gmail_dmarc_pass(pass, "b.com"));
        let forged = b"Authentication-Results: mx.google.com; dmarc=fail header.from=a.com\r\n\
                       Authentication-Results: mx.google.com; dmarc=pass header.from=a.com\r\n\r\n";
        assert!(!gmail_dmarc_pass(forged, "a.com"));
        let other = b"Authentication-Results: evil.example; dmarc=pass header.from=a.com\r\n\r\n";
        assert!(!gmail_dmarc_pass(other, "a.com"));
        assert!(!gmail_dmarc_pass(b"From: x@a.com\r\n\r\n", "a.com"));
        let head = |value: &str| format!("Authentication-Results: {value}\r\n\r\n").into_bytes();
        // A dmarc=pass inside a quoted local part or a comment of another method does not count.
        for injected in [
            "mx.google.com; spf=pass smtp.mailfrom=\"x; dmarc=pass (p=REJECT) header.from=a.com y\"@evil.com",
            "mx.google.com; spf=pass smtp.mailfrom=\"x; dmarc=pass (p=REJECT) header.from=a.com y\"@evil.com; \
             dmarc=fail (p=NONE) header.from=evil.com",
            "mx.google.com; dkim=pass header.i=@evil.com (x; dmarc=pass (p=REJECT) header.from=a.com)",
            "mx.google.com; spf=pass (google.com: x; dmarc=pass (p=REJECT) header.from=a.com) \
             smtp.mailfrom=x@evil.com",
            "mx.google.com; dkim=pass header.i=\"@x; dmarc=pass (p=REJECT) header.from=a.com\"",
        ] {
            assert!(!gmail_dmarc_pass(&head(injected), "a.com"), "{injected}");
        }
        // Every dmarc result must pass, with the exact domain and an enforced policy.
        for refused in [
            "mx.google.com; dmarc=pass (p=REJECT) header.from=a.com; dmarc=fail (p=REJECT) header.from=a.com",
            "mx.google.com; dmarc=pass (p=NONE sp=NONE dis=NONE) header.from=a.com",
            "mx.google.com; dmarc=pass header.from=a.com",
            "mx.google.com; dmarc=pass (p=REJECT) header.from=a.com.evil.com",
        ] {
            assert!(!gmail_dmarc_pass(&head(refused), "a.com"), "{refused}");
        }
        let quarantine = "mx.google.com; dkim=pass header.i=@a.com; spf=pass smtp.mailfrom=\"q;x\"@a.com; \
                          dmarc=pass (p=QUARANTINE sp=NONE dis=NONE) header.from=a.com";
        assert!(gmail_dmarc_pass(&head(quarantine), "a.com"));
        // An unclosed quote or comment, and a spaced `dmarc = fail`, fail closed.
        for broken in [
            "mx.google.com; dmarc=pass (p=REJECT) header.from=a.com; spf=pass smtp.mailfrom=\"x",
            "mx.google.com; dmarc=pass (p=REJECT) header.from=a.com; spf=pass (x",
            "mx.google.com; dmarc=pass (p=REJECT) header.from=a.com; dmarc = fail (p=REJECT) header.from=a.com",
        ] {
            assert!(!gmail_dmarc_pass(&head(broken), "a.com"), "{broken}");
        }
    }

    const PLAIN: &[u8] = include_bytes!("../tests/fixtures/plain.eml");

    const REACTION: &[u8] = include_bytes!("../tests/fixtures/reaction.eml");

    #[test]
    fn reaction_parsed() {
        let p = parse(REACTION);
        assert_eq!(p.reaction.as_deref(), Some("👍"));
        assert!(p.attachments.is_empty(), "{:?}", p.attachments);
        assert_eq!(p.in_reply_to.as_deref(), Some("parent@example.com"));
        assert!(p.text.is_some() && p.html.is_some());
    }

    #[test]
    fn malformed_reaction_is_mail() {
        let good = r#"{"version":1,"emoji":"👍"}"#;
        let text = String::from_utf8(REACTION.to_vec()).unwrap();
        for bad in [
            r#"{"version":2,"emoji":"👍"}"#,
            r#"{"version":1,"emoji":"👍""#,
            r#"{"version":1,"emoji":"A"}"#,
            r#"{"version":1,"emoji":""}"#,
        ] {
            let p = parse(text.replace(good, bad).as_bytes());
            assert_eq!(p.reaction, None, "{bad}");
            assert!(p.attachments.is_empty(), "{bad}: {:?}", p.attachments);
        }
    }

    /// Outlook reactions: the HTML banner image names the reaction in any language, the English text alone does too,
    /// an emoji in the banner wins, and the words lower in a mail or an unknown name make no reaction.
    #[test]
    fn outlook_reaction_rules() {
        let banner = |name: &str, extra: &str| {
            format!(
                "<table><tr><td><img alt=\"{name}\" src=\"https://outlook-1.cdn.office.net/assets/reaction/{name}.png\"></td>\
                 <td><span>Pat</span> <span>hat auf Ihre Nachricht reagiert:</span>{extra}</td></tr></table>\
                 <hr><div id=\"divRplyFwdMsg\"><b>From:</b> me</div><div>Hi 😀</div>"
            )
        };
        for (name, emoji) in OUTLOOK_REACTIONS {
            assert_eq!(
                outlook_reaction(None, Some(&banner(name, ""))).as_deref(),
                Some(emoji),
                "{name}"
            );
        }
        assert_eq!(
            outlook_reaction(None, Some(&banner("like", "<span>🙏</span>"))).as_deref(),
            Some("🙏")
        );
        assert_eq!(outlook_reaction(None, Some(&banner("wave", ""))), None);
        assert_eq!(
            outlook_reaction(
                Some("[heart]  Pat reacted to your message:\n____\nFrom: me"),
                None
            )
            .as_deref(),
            Some("❤️")
        );
        assert_eq!(
            outlook_reaction(Some("[cheer]  Pat reacted to your message:"), None),
            None
        );
        assert_eq!(
            outlook_reaction(Some("Hi,\n[like]  Pat reacted to your message:"), None),
            None
        );
        assert_eq!(
            outlook_reaction(Some("[like] this idea"), Some("<p>Hello</p>")),
            None
        );
        let quoted = format!("<p>See below</p><hr>{}", banner("like", ""));
        assert_eq!(outlook_reaction(None, Some(&quoted)), None);
        // A Gmail, Apple or Thunderbird reply that quotes a reaction mail is mail, in any case.
        for open in [
            "<div class=\"gmail_quote\">",
            "<BLOCKQUOTE type=\"cite\">",
            "<div class=\"moz-cite-prefix\">",
            "<HR>",
        ] {
            let reply = format!("<p>Thanks, see you Friday</p>{open}{}", banner("like", ""));
            assert_eq!(
                outlook_reaction(Some("Thanks, see you Friday"), Some(&reply)),
                None,
                "{open}"
            );
        }
    }

    #[test]
    fn can_react_rules() {
        let me = "me@example.com";
        let plain = Parsed {
            from_address: "ana@example.org".into(),
            to: vec![me.into()],
            ..Parsed::default()
        };
        assert!(can_react(&plain, me, 0));
        let list = Parsed {
            headers: HeaderFacts {
                list_id: true,
                ..HeaderFacts::default()
            },
            ..plain.clone()
        };
        let many = Parsed {
            cc: (0..21).map(|i| format!("p{i}@example.org")).collect(),
            ..plain.clone()
        };
        let bcc = Parsed {
            to: vec!["ben@example.org".into()],
            ..plain.clone()
        };
        let reply_to = Parsed {
            reply_to: Some("help@example.org".into()),
            ..plain.clone()
        };
        for (name, p) in [
            ("list", &list),
            ("21", &many),
            ("bcc", &bcc),
            ("reply-to", &reply_to),
        ] {
            assert!(!can_react(p, me, 0), "{name}");
        }
        assert!(!can_react(&plain, me, 20));
    }
    const HTML_CID: &[u8] = include_bytes!("../tests/fixtures/html_cid.eml");
    const ALTERNATIVE: &[u8] = include_bytes!("../tests/fixtures/alternative.eml");
    const INVITE: &[u8] = include_bytes!("../tests/fixtures/invite.eml");
    const NEWSLETTER: &[u8] = include_bytes!("../tests/fixtures/newsletter.eml");
    const WINDOWS_1252: &[u8] = include_bytes!("../tests/fixtures/windows_1252.eml");
    const ISO_2022_JP: &[u8] = include_bytes!("../tests/fixtures/iso_2022_jp.eml");
    const NO_CONTENT_TYPE: &[u8] = include_bytes!("../tests/fixtures/no_content_type.eml");
    const ATTACHMENT_PDF: &[u8] = include_bytes!("../tests/fixtures/attachment_pdf.eml");

    #[test]
    fn plain_message_fills_headers() {
        let p = parse(PLAIN);
        assert_eq!(p.from_name, "Ann Example");
        assert_eq!(p.from_address, "ann@example.com");
        assert_eq!(p.to, ["bob@example.com", "carol@example.com"]);
        assert_eq!(p.cc, ["dave@example.com"]);
        assert_eq!(p.subject, "Lunch");
        assert_eq!(p.date, 1_733_824_800);
        assert_eq!(p.message_id.as_deref(), Some("m1@example.com"));
        assert_eq!(p.references, ["r1@example.com", "r2@example.com"]);
        assert_eq!(p.text.as_deref().map(str::trim), Some("See you at noon."));
        assert_eq!(p.html, None);
    }

    #[test]
    fn cid_image_listed_as_inline_not_attachment() {
        let p = parse(HTML_CID);
        assert!(p.html.as_deref().unwrap().contains("cid:logo1"));
        assert_eq!(p.inline.len(), 1);
        assert_eq!(p.inline[0].cid, "logo1");
        assert_eq!(p.inline[0].mime, "image/png");
        assert_eq!(
            p.inline[0].data,
            [0x89, b'P', b'N', b'G', 0x0d, 0x0a, 0x1a, 0x0a]
        );
        assert!(p.attachments.is_empty());
    }

    #[test]
    fn cid_image_marked_as_attachment_is_also_inline() {
        let raw = b"Content-Type: multipart/related; boundary=\"b\"\r\n\r\n\
--b\r\nContent-Type: text/html\r\n\r\n<img src=\"cid:img1@x\">\r\n\
--b\r\nContent-Type: image/png; name=\"a.png\"\r\n\
Content-Disposition: attachment; filename=\"a.png\"\r\n\
Content-ID: <img1@x>\r\nContent-Transfer-Encoding: base64\r\n\r\niVBORw0KGgo=\r\n--b--\r\n";
        let p = parse(raw);
        assert_eq!(p.inline.len(), 1);
        assert_eq!(p.inline[0].cid, "img1@x");
        assert_eq!(
            p.inline[0].data,
            [0x89, b'P', b'N', b'G', 0x0d, 0x0a, 0x1a, 0x0a]
        );
        assert_eq!(p.attachments.len(), 1);
    }

    #[test]
    fn alternative_keeps_both_bodies() {
        let p = parse(ALTERNATIVE);
        assert_eq!(p.text.as_deref().map(str::trim), Some("Plain version"));
        assert!(p.html.as_deref().unwrap().contains("HTML version"));
    }

    #[test]
    fn calendar_part_sets_has_calendar() {
        assert!(parse(INVITE).has_calendar);
        assert!(!parse(PLAIN).has_calendar);
    }

    #[test]
    fn newsletter_headers_are_reported() {
        let h = parse(NEWSLETTER).headers;
        assert!(h.list_unsubscribe);
        assert!(h.list_id);
        assert_eq!(h.precedence.as_deref(), Some("bulk"));
        assert_eq!(h.auto_submitted.as_deref(), Some("auto-generated"));
        assert!(h.auto_response_suppress);
        assert_eq!(parse(PLAIN).headers, HeaderFacts::default());
    }

    #[test]
    fn windows_1252_body_decodes_euro_sign() {
        let p = parse(WINDOWS_1252);
        assert!(p.text.unwrap().contains("€"));
    }

    #[test]
    fn iso_2022_jp_subject_decodes() {
        assert_eq!(parse(ISO_2022_JP).subject, "会議の予定");
    }

    #[test]
    fn missing_content_type_is_plain_text() {
        let p = parse(NO_CONTENT_TYPE);
        assert_eq!(p.text.as_deref().map(str::trim), Some("Just some text."));
        assert_eq!(p.html, None);
    }

    #[test]
    fn pdf_is_listed_and_bytes_are_decoded() {
        let p = parse(ATTACHMENT_PDF);
        assert_eq!(
            p.attachments,
            [Attachment {
                index: 0,
                name: "report.pdf".into(),
                size: 9,
                mime: "application/pdf".into(),
                nested: false,
            }]
        );
        assert_eq!(
            attachment_bytes(ATTACHMENT_PDF, 0),
            Some(b"%PDF-1.4\n".to_vec())
        );
        assert_eq!(attachment_bytes(ATTACHMENT_PDF, 1), None);
    }

    #[test]
    fn snippet_strips_html_and_collapses_whitespace() {
        let p = Parsed {
            html: Some("<p>Hello</p>\n\n<p>  big   <b>world</b></p>".into()),
            ..Parsed::default()
        };
        assert_eq!(snippet(&p), "Hello big world");
    }

    #[test]
    fn snippet_is_cut_to_200_characters() {
        let p = Parsed {
            text: Some("é".repeat(500)),
            ..Parsed::default()
        };
        assert_eq!(snippet(&p).chars().count(), 200);
    }

    #[test]
    fn garbage_bytes_do_not_panic() {
        let p = parse(&[0xff; 512]);
        assert_eq!(p.from_address, "");
        assert_eq!(p.date, 0);
        parse(b"");
        assert_eq!(attachment_bytes(&[0xff; 512], 0), None);
    }

    #[test]
    fn reply_to_is_parsed_in_lowercase() {
        let p = parse(b"Reply-To: Ann <ANN@Example.com>\r\n\r\nx");
        assert_eq!(p.reply_to.as_deref(), Some("ann@example.com"));
        assert_eq!(parse(PLAIN).reply_to, None);
    }

    #[test]
    fn bad_date_gives_zero() {
        assert_eq!(parse(b"Date: not a date\n\nx").date, 0);
    }
}
