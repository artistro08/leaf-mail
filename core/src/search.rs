//! Search keywords: the query of the search box as Spark's keywords.
//!
//! The grammar is in the v6 spec, "Search keywords": `from:`, `to:`, `cc:`, `subject:`, `has:`, `in:`, `is:`,
//! `since:`, plain words and quoted phrases. All terms must match. The search is local; no server search.

use rusqlite::types::Value;

/// One part of a search query.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum Term {
    /// The subject, the sender name or address, or the snippet contains the text.
    Text(String),
    /// The sender name or address contains the text.
    From(String),
    /// A To address or name contains the text.
    To(String),
    /// A Cc address or name contains the text.
    Cc(String),
    /// The subject contains the text.
    Subject(String),
    /// The message has attachments.
    HasAttachments,
    /// Matches no message: a value that the parser cannot use, for example `has:pdf`.
    Nothing,
    /// A view in lower case (`inbox`, `sent`, `drafts`, `snoozed`, `done`, `spam`, `trash`, `pinned`), else a user
    /// label name as typed.
    In(String),
    /// The read or pinned state.
    Is(IsKind),
    /// Mail on or after a local midnight. The value is the local calendar time in seconds: days since 1970-01-01
    /// times 86,400. The SQL changes it to Unix time with the time zone of the computer.
    Since(i64),
}

/// The values of `is:`.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum IsKind {
    /// Read mail.
    Read,
    /// Unread mail.
    Unread,
    /// Pinned (starred) mail.
    Pinned,
}

/// The views that `in:` takes. Other values are label names.
const VIEWS: [&str; 8] = [
    "inbox", "sent", "drafts", "snoozed", "done", "spam", "trash", "pinned",
];

const DAY: i64 = 86_400;

/// A word of the query. `key` is the part before the first colon, when the colon is outside quotes and no quote
/// comes before it.
struct Token {
    text: String,
    key: Option<usize>,
}

/// Splits the query on white space outside quotes. A straight or curly double quote opens and closes a quote.
fn tokens(query: &str) -> Vec<Token> {
    let mut out = vec![];
    let mut text = String::new();
    let (mut quoted, mut seen_quote, mut key, mut started) = (false, false, None, false);
    for c in query.chars() {
        match c {
            '"' | '“' | '”' => {
                quoted = !quoted;
                seen_quote = true;
                started = true;
            }
            c if c.is_whitespace() && !quoted => {
                if started {
                    out.push(Token { text, key });
                }
                (text, seen_quote, key, started) = (String::new(), false, None, false);
            }
            c => {
                if c == ':' && !quoted && !seen_quote && key.is_none() {
                    key = Some(text.len());
                }
                text.push(c);
                started = true;
            }
        }
    }
    if started {
        out.push(Token { text, key });
    }
    out
}

/// Parses a query into terms. `today` is the local date (year, month, day), for the `since:` presets.
///
/// A token `key:value` with a known key (any case) is a keyword. The value can follow the colon after a space. A
/// key with no value adds nothing, as while the user types. Other tokens are text, `foo:bar` too.
pub fn parse(query: &str, today: (i32, u32, u32)) -> Vec<Term> {
    let tokens = tokens(query);
    let today = days(today.0, today.1, today.2);
    const KEYS: [&str; 8] = ["from", "to", "cc", "subject", "has", "in", "is", "since"];
    // True when the token starts with a known key, such as `to:bob`.
    let is_key = |t: &Token| {
        t.key
            .is_some_and(|at| KEYS.contains(&t.text[..at].to_lowercase().as_str()))
    };
    let mut terms = vec![];
    let mut i = 0;
    while i < tokens.len() {
        let token = &tokens[i];
        i += 1;
        let Some((key, value)) = token.key.and_then(|at| {
            let key = token.text[..at].to_lowercase();
            KEYS.contains(&key.as_str())
                .then(|| (key, token.text[at + 1..].to_string()))
        }) else {
            if !token.text.is_empty() {
                terms.push(Term::Text(token.text.clone()));
            }
            continue;
        };
        if key == "since" {
            // The words of the date: the value, then up to 3 more tokens. The longest date or preset wins.
            let words: Vec<&str> = (!value.is_empty())
                .then_some(value.as_str())
                .into_iter()
                .chain(
                    tokens[i..]
                        .iter()
                        .take_while(|t| !is_key(t))
                        .map(|t| t.text.as_str()),
                )
                .take(3)
                .collect();
            if words.is_empty() {
                continue;
            }
            let own = usize::from(!value.is_empty());
            let found = (1..=words.len())
                .rev()
                .find_map(|n| since(&words[..n].join(" "), today).map(|t| (n, t)));
            let (used, term) = match found {
                Some((n, t)) => (n, Term::Since(t)),
                None => (1, Term::Nothing),
            };
            i += used - own;
            terms.push(term);
            continue;
        }
        let value = match value.is_empty() {
            false => value,
            // An empty key never takes a next token that is a keyword itself (`from: to:bob`).
            true if i < tokens.len() && !is_key(&tokens[i]) => {
                i += 1;
                tokens[i - 1].text.clone()
            }
            true => continue,
        };
        let lower = value.to_lowercase();
        terms.push(match key.as_str() {
            "from" => Term::From(value),
            "to" => Term::To(value),
            "cc" => Term::Cc(value),
            "subject" => Term::Subject(value),
            "has" if lower == "attachments" || lower == "attachment" => Term::HasAttachments,
            "in" if VIEWS.contains(&lower.as_str()) => Term::In(lower),
            "in" => Term::In(value),
            "is" if lower == "read" => Term::Is(IsKind::Read),
            "is" if lower == "unread" => Term::Is(IsKind::Unread),
            "is" if lower == "pinned" => Term::Is(IsKind::Pinned),
            _ => Term::Nothing,
        });
    }
    terms
}

/// Gives the local calendar seconds of a `since:` value, a preset or a date. The week starts on Monday.
fn since(value: &str, today: i64) -> Option<i64> {
    let value = value.to_lowercase().replace(',', " ");
    let words: Vec<&str> = value.split_whitespace().collect();
    let (y, m, _) = civil(today);
    let day = match words.join(" ").as_str() {
        "today" => today,
        "yesterday" => today - 1,
        "this week" => today - monday_offset(today),
        "last week" => today - monday_offset(today) - 7,
        "this month" => days(y, m, 1),
        "last month" if m == 1 => days(y - 1, 12, 1),
        "last month" => days(y, m - 1, 1),
        "this year" => days(y, 1, 1),
        "last year" => days(y - 1, 1, 1),
        "last two days" => today - 2,
        "last two weeks" => today - 14,
        _ => date(&words)?,
    };
    Some(day * DAY)
}

/// Reads `2022-06-14`, `6/14/2022`, `14 June 2022` or `June 14 2022` (a month name or its first 3 letters).
fn date(words: &[&str]) -> Option<i64> {
    let num = |s: &str| s.parse::<u32>().ok();
    let (y, m, d) = match words {
        [one] => {
            let (parts, ymd) = match one.contains('/') {
                true => (one.split('/').collect::<Vec<_>>(), false),
                false => (one.split('-').collect::<Vec<_>>(), true),
            };
            match (parts.as_slice(), ymd) {
                ([y, m, d], true) => (num(y)?, num(m)?, num(d)?),
                ([m, d, y], false) => (num(y)?, num(m)?, num(d)?),
                _ => return None,
            }
        }
        [a, b, y] => match (num(a), num(b)) {
            (Some(d), None) => (num(y)?, month(b)?, d),
            (None, Some(d)) => (num(y)?, month(a)?, d),
            _ => return None,
        },
        _ => return None,
    };
    let y = i32::try_from(y).ok()?;
    let valid = (1..=12).contains(&m) && d >= 1 && d <= month_len(y, m) && y >= 1970;
    valid.then(|| days(y, m, d))
}

/// Gives the number of a month name (`june`) or of its first 3 letters (`jun`).
fn month(word: &str) -> Option<u32> {
    const MONTHS: [&str; 12] = [
        "january",
        "february",
        "march",
        "april",
        "may",
        "june",
        "july",
        "august",
        "september",
        "october",
        "november",
        "december",
    ];
    let word = word.trim_end_matches('.');
    if word.len() < 3 {
        return None;
    }
    MONTHS
        .iter()
        .position(|m| m.starts_with(word))
        .map(|i| i as u32 + 1)
}

fn month_len(y: i32, m: u32) -> u32 {
    match m {
        2 if (y % 4 == 0 && y % 100 != 0) || y % 400 == 0 => 29,
        2 => 28,
        4 | 6 | 9 | 11 => 30,
        _ => 31,
    }
}

/// Gives the days since Monday of a count of days since 1970-01-01 (a Thursday).
fn monday_offset(days: i64) -> i64 {
    (days + 3).rem_euclid(7)
}

/// Gives the days since 1970-01-01 of a date (the algorithm of Howard Hinnant).
fn days(y: i32, m: u32, d: u32) -> i64 {
    let (m, d) = (i64::from(m), i64::from(d));
    let y = i64::from(y) - i64::from(m <= 2);
    let era = y.div_euclid(400);
    let yoe = y - era * 400;
    let doy = (153 * (if m > 2 { m - 3 } else { m + 9 }) + 2) / 5 + d - 1;
    let doe = yoe * 365 + yoe / 4 - yoe / 100 + doy;
    era * 146_097 + doe - 719_468
}

/// Gives the year, the month and the day of a count of days since 1970-01-01.
fn civil(days: i64) -> (i32, u32, u32) {
    let z = days + 719_468;
    let era = z.div_euclid(146_097);
    let doe = z - era * 146_097;
    let yoe = (doe - doe / 1460 + doe / 36_524 - doe / 146_096) / 365;
    let doy = doe - (365 * yoe + yoe / 4 - yoe / 100);
    let mp = (5 * doy + 2) / 153;
    let d = doy - (153 * mp + 2) / 5 + 1;
    let m = if mp < 10 { mp + 3 } else { mp - 9 };
    (
        (yoe + era * 400 + i64::from(m <= 2)) as i32,
        m as u32,
        d as u32,
    )
}

/// Adds `n` copies of a text value.
fn bind(values: &mut Vec<Value>, text: &str, n: usize) {
    values.extend((0..n).map(|_| Value::Text(text.to_string())));
}

/// True when the terms have `in:` with this view.
pub fn has_in(terms: &[Term], view: &str) -> bool {
    terms.iter().any(|t| matches!(t, Term::In(v) if v == view))
}

/// Gives the SQL condition on the messages `m` for the terms, with its values in order for the `?` parameters.
/// Values are always bound, never put in the SQL text. `now` is the Unix time, for `in:snoozed` and `in:inbox`.
///
/// Without `in:trash` or `in:spam`, Trash and Spam stay out. The condition includes the mailbox, so the caller
/// adds no scope.
pub fn sql(terms: &[Term], now: i64) -> (String, Vec<Value>) {
    use crate::store::{SEEN, SENT_ONLY, THREAD_PINNED, USER_LABEL, has_label, is_draft};
    let (inbox, trash) = (has_label("\\Inbox"), has_label("\\Trash"));
    let mut parts = vec![];
    let mut values = vec![];
    if !has_in(terms, "spam") {
        parts.push("m.mailbox = 'all'".to_string());
    }
    if !has_in(terms, "trash") && !has_in(terms, "spam") {
        parts.push(format!("NOT {trash}"));
    }
    // An address of the JSON list `list` or its name (Google contact or sender name) contains the value.
    let person = |list: &str| {
        format!(
            "EXISTS (SELECT 1 FROM json_each(m.{list}) j WHERE instr(lower(j.value), lower(?)) > 0
             OR EXISTS (SELECT 1 FROM contacts c WHERE c.email = lower(j.value) AND instr(lower(c.name), lower(?)) > 0)
             OR EXISTS (SELECT 1 FROM messages n WHERE n.from_address = lower(j.value)
                 AND instr(lower(n.from_name), lower(?)) > 0))"
        )
    };
    for term in terms {
        let part = match term {
            Term::Text(t) => {
                bind(&mut values, t, 4);
                "(instr(lower(m.subject), lower(?)) > 0 OR instr(lower(m.from_name), lower(?)) > 0
                  OR instr(m.from_address, lower(?)) > 0 OR instr(lower(m.snippet), lower(?)) > 0)"
                    .to_string()
            }
            Term::From(t) => {
                bind(&mut values, t, 2);
                "(instr(lower(m.from_name), lower(?)) > 0 OR instr(m.from_address, lower(?)) > 0)"
                    .to_string()
            }
            Term::To(t) => {
                bind(&mut values, t, 3);
                person("to_json")
            }
            Term::Cc(t) => {
                bind(&mut values, t, 3);
                person("cc_json")
            }
            Term::Subject(t) => {
                bind(&mut values, t, 1);
                "instr(lower(m.subject), lower(?)) > 0".to_string()
            }
            Term::HasAttachments => "m.has_attachments".to_string(),
            Term::Nothing => "0".to_string(),
            Term::In(v) => match v.as_str() {
                "inbox" => {
                    format!("{inbox} AND (m.snoozed_until IS NULL OR m.snoozed_until <= {now})")
                }
                "sent" => has_label("\\Sent"),
                "drafts" => is_draft("m"),
                "snoozed" => format!("m.snoozed_until > {now}"),
                "done" => format!(
                    "NOT {inbox} AND NOT {SENT_ONLY} AND NOT EXISTS
                     (SELECT 1 FROM labels l WHERE l.msg_id = m.id AND {USER_LABEL})"
                ),
                "spam" => "m.mailbox = 'spam'".to_string(),
                "trash" => trash.clone(),
                "pinned" => THREAD_PINNED.to_string(),
                label => {
                    bind(&mut values, label, 1);
                    "EXISTS (SELECT 1 FROM labels l WHERE l.msg_id = m.id AND lower(l.label) = lower(?))".to_string()
                }
            },
            Term::Is(IsKind::Read) => SEEN.to_string(),
            Term::Is(IsKind::Unread) => format!("NOT {SEEN}"),
            Term::Is(IsKind::Pinned) => THREAD_PINNED.to_string(),
            Term::Since(t) => {
                values.push(Value::Integer(*t));
                "m.date >= unixepoch(?, 'unixepoch', 'utc')".to_string()
            }
        };
        parts.push(format!("({part})"));
    }
    (parts.join(" AND "), values)
}

#[cfg(test)]
mod tests {
    use super::*;

    const TODAY: (i32, u32, u32) = (2026, 12, 16);

    fn at(y: i32, m: u32, d: u32) -> Term {
        Term::Since(days(y, m, d) * DAY)
    }

    fn text(s: &str) -> Term {
        Term::Text(s.into())
    }

    #[test]
    fn parse_keywords_and_text() {
        let want = vec![
            Term::From("Alex".into()),
            Term::HasAttachments,
            text("lunch plans"),
            text("budget"),
        ];
        assert_eq!(
            parse("from: Alex has:attachments \"lunch plans\" budget", TODAY),
            want
        );
        assert_eq!(
            parse("from: Alex has:attachments “lunch plans” budget", TODAY),
            want
        );
        assert_eq!(parse("FROM:alex", TODAY), [Term::From("alex".into())]);
        assert_eq!(parse("foo:bar", TODAY), [text("foo:bar")]);
        assert_eq!(
            parse("subject:\"lunch plans\" to: Max cc:John", TODAY),
            [
                Term::Subject("lunch plans".into()),
                Term::To("Max".into()),
                Term::Cc("John".into())
            ]
        );
        // A key with no value while the user types adds nothing.
        assert_eq!(parse("budget from:", TODAY), [text("budget")]);
        // A key with no value never takes the next keyword as its value.
        assert_eq!(parse("from: to:bob", TODAY), [Term::To("bob".into())]);
        assert_eq!(parse("since: from:bob", TODAY), [Term::From("bob".into())]);
    }

    #[test]
    fn parse_since_dates_and_presets() {
        let june = at(2022, 6, 14);
        for q in [
            "since: 14 June 2022",
            "since:2022-06-14",
            "since: June 14 2022",
            "since: June 14, 2022",
            "since:6/14/2022",
            "since: 14 Jun 2022",
        ] {
            assert_eq!(parse(q, TODAY), std::slice::from_ref(&june), "{q}");
        }
        assert_eq!(parse("since: today", TODAY), [at(2026, 12, 16)]);
        assert_eq!(parse("since: Yesterday", TODAY), [at(2026, 12, 15)]);
        assert_eq!(parse("since: last week", TODAY), [at(2026, 12, 7)]);
        assert_eq!(parse("since: This Week", TODAY), [at(2026, 12, 14)]);
        assert_eq!(parse("since: this month", TODAY), [at(2026, 12, 1)]);
        assert_eq!(parse("since: last month", TODAY), [at(2026, 11, 1)]);
        assert_eq!(parse("since: this year", TODAY), [at(2026, 1, 1)]);
        assert_eq!(parse("since: last year", TODAY), [at(2025, 1, 1)]);
        assert_eq!(parse("since: last two days", TODAY), [at(2026, 12, 14)]);
        assert_eq!(parse("since: last two weeks", TODAY), [at(2026, 12, 2)]);
        assert_eq!(parse("since: blah", TODAY), [Term::Nothing]);
        // The words after a bad date stay text, but the search finds nothing anyway.
        assert!(parse("since: 31 June 2022", TODAY).contains(&Term::Nothing));
        // The words after the date stay text.
        assert_eq!(
            parse("since: today budget", TODAY),
            [at(2026, 12, 16), text("budget")]
        );
        assert_eq!(
            parse("since: last month report", TODAY),
            [at(2026, 11, 1), text("report")]
        );
        // January: last month is in the year before.
        assert_eq!(parse("since: last month", (2027, 1, 3)), [at(2026, 12, 1)]);
    }

    #[test]
    fn parse_in_and_is() {
        assert_eq!(parse("in:Sent", TODAY), [Term::In("sent".into())]);
        assert_eq!(
            parse("in: Work/Clients", TODAY),
            [Term::In("Work/Clients".into())]
        );
        assert_eq!(
            parse("in:\"My Label\"", TODAY),
            [Term::In("My Label".into())]
        );
        assert_eq!(parse("is:unread", TODAY), [Term::Is(IsKind::Unread)]);
        assert_eq!(parse("is: Read", TODAY), [Term::Is(IsKind::Read)]);
        assert_eq!(parse("is: Pinned", TODAY), [Term::Is(IsKind::Pinned)]);
        assert_eq!(parse("is:starred", TODAY), [Term::Nothing]);
        assert_eq!(parse("has:pdf", TODAY), [Term::Nothing]);
        assert_eq!(parse("has: Attachment", TODAY), [Term::HasAttachments]);
    }

    #[test]
    fn weekday_of_known_dates() {
        // 1970-01-01 was a Thursday, 2026-12-16 is a Wednesday.
        assert_eq!(monday_offset(0), 3);
        assert_eq!(monday_offset(days(2026, 12, 16)), 2);
        assert_eq!(days(1970, 1, 1), 0);
    }

    #[test]
    fn sql_binds_every_value() {
        let (text, values) = sql(&parse("subject: ' OR 1=1 -- budget", TODAY), 0);
        assert!(!text.contains("OR 1=1"));
        assert_eq!(text.matches('?').count(), values.len());
    }
}
