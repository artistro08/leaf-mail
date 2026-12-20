//! Smart categorization: decides the Smart Inbox section of a message.
//!
//! The rules copy the client-side header classifier of Spark Desktop 3.33.2
//! (`RSMMessageClassificationHelper.messageCategory(byHeaderData:…)`), as found in
//! `.superpowers/sdd/2026-12-12-leaf-mail-v4/spark-categorization-re.md` §7. Spark also asks its server for a
//! category per sender. Leaf Mail has no such server, so only the local rules are here.

use crate::mime::Parsed;
use crate::model::Category;
use crate::store::SenderRow;
use fancy_regex::Regex;
use std::sync::LazyLock;

/// Spark's transactional subject pattern, verbatim. It is matched on the subject in lower case.
const TRANSACTIONAL_SUBJECT: &str = r"(?=\b[otnprf])(?:(?:order id:|tracking number:|order[ ]?#)|new login to|payment transaction|(?:order|reservation) .*(?:confirm|success|is paid)|tracking number|(?:forgot|reset) .*password|password .*reset)";

/// Spark's no-reply sender pattern, verbatim. It is matched on the sender address.
const NO_REPLY_SENDER: &str = r"(?=\b[dn])(?i)(?:(dont|no|(do[-_]?not))[-_]?reply|notif|digest)";

/// Spark's calendar senders.
const CALENDAR_SENDERS: &[&str] = &[
    "noreply@insideicloud.icloud.com",
    "calendar-notification@google.com",
];

/// Start of the domain of iCloud calendar invitations.
const CALENDAR_DOMAIN_START: &str = "imip.me.";

/// Words in the local part or the domain that make list mail a notification.
const LIST_NOTIFICATION_WORDS: &[&str] = &["notif", "notify", "notification", "update"];

/// Domains whose list mail is a notification, also with their subdomains.
const LIST_NOTIFICATION_DOMAINS: &[&str] = &["twitter.com", "linkedin.com", "facebookmail.com"];

/// Leaf Mail's own local parts of automatic senders, with `-`, `_` and `.` removed. Spark does not have them.
const AUTOMATIC_LOCAL_PARTS: &[&str] = &[
    "noreply",
    "donotreply",
    "notifications",
    "notification",
    "alerts",
    "mailerdaemon",
];

/// Characters of the subject that the categorizer reads.
const MAX_SUBJECT_CHARS: usize = 1000;
/// Characters of the sender address that the categorizer reads (the longest valid address has 320).
const MAX_ADDRESS_CHARS: usize = 320;

static TRANSACTIONAL: LazyLock<Regex> =
    LazyLock::new(|| Regex::new(TRANSACTIONAL_SUBJECT).expect("valid pattern"));
static NO_REPLY: LazyLock<Regex> =
    LazyLock::new(|| Regex::new(NO_REPLY_SENDER).expect("valid pattern"));

/// Picks the category of a message. First match wins: sender override, calendar, transactional subject,
/// Amazon SES notification, list mail (notification or newsletter by sender), no-reply sender, machine-sent,
/// personal.
pub fn categorize(p: &Parsed, sender: Option<&SenderRow>) -> Category {
    // A reaction answers a message, named by In-Reply-To or else References; a sender override does not change that.
    if p.reaction.is_some() && (p.in_reply_to.is_some() || !p.references.is_empty()) {
        return Category::Reaction;
    }
    if let Some(category) = sender.and_then(|s| s.category_override) {
        return category;
    }

    // The patterns can take quadratic time, so a hostile header gets cut first.
    let address = capped(&p.from_address, MAX_ADDRESS_CHARS);
    let address = address.as_str();
    let subject = capped(&p.subject, MAX_SUBJECT_CHARS);
    let (local, domain) = address.rsplit_once('@').unwrap_or((address, ""));
    let h = &p.headers;

    if p.has_calendar
        || p.attachments
            .iter()
            .any(|a| a.name.to_lowercase().ends_with(".ics"))
        || CALENDAR_SENDERS.contains(&address)
        || domain.starts_with(CALENDAR_DOMAIN_START)
    {
        return Category::Invitation;
    }

    if matches(&TRANSACTIONAL, &subject) {
        return Category::Notification;
    }

    if h.amazon_relay_type
        .as_deref()
        .is_some_and(|v| v.eq_ignore_ascii_case("notification"))
    {
        return Category::Notification;
    }

    let precedence = h.precedence.as_deref().map(|v| v.trim().to_lowercase());
    if h.list_unsubscribe
        || h.list_post
        || h.list_id
        || matches!(precedence.as_deref(), Some("bulk" | "list"))
    {
        let notification = LIST_NOTIFICATION_WORDS
            .iter()
            .any(|w| local.contains(w) || domain.contains(w))
            || LIST_NOTIFICATION_DOMAINS.iter().any(|d| {
                domain
                    .strip_suffix(d)
                    .is_some_and(|start| start.is_empty() || start.ends_with('.'))
            });
        return if notification {
            Category::Notification
        } else {
            Category::Newsletter
        };
    }

    if matches(&NO_REPLY, address) || is_automatic_local_part(local) {
        return Category::Notification;
    }

    let auto_submitted = h
        .auto_submitted
        .as_deref()
        .is_some_and(|v| !v.trim().eq_ignore_ascii_case("no"));
    if auto_submitted || h.auto_response_suppress {
        return Category::Notification;
    }
    Category::Personal
}

/// Gives the first `max` characters of `text` in lower case.
fn capped(text: &str, max: usize) -> String {
    text.chars().take(max).collect::<String>().to_lowercase()
}

/// True when `pattern` matches in `text`. A pattern that runs out of its backtrack limit gives false.
fn matches(pattern: &Regex, text: &str) -> bool {
    pattern.is_match(text).unwrap_or(false)
}

/// True when the local part is one of Leaf Mail's automatic names.
fn is_automatic_local_part(local: &str) -> bool {
    let local = local
        .chars()
        .filter(|c| !matches!(c, '-' | '_' | '.'))
        .collect::<String>()
        .to_lowercase();
    AUTOMATIC_LOCAL_PARTS.contains(&local.as_str())
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::mime::{self, HeaderFacts};

    /// Parses a fixture of `tests/fixtures/categorize`.
    macro_rules! fixture {
        ($name:literal) => {
            mime::parse(include_bytes!(concat!(
                "../tests/fixtures/categorize/",
                $name,
                ".eml"
            )))
        };
    }

    fn from(address: &str) -> Parsed {
        Parsed {
            from_address: address.into(),
            ..Parsed::default()
        }
    }

    fn list_mail(address: &str) -> Parsed {
        Parsed {
            from_address: address.into(),
            headers: HeaderFacts {
                list_unsubscribe: true,
                ..HeaderFacts::default()
            },
            ..Parsed::default()
        }
    }

    /// A reaction is a reaction even from a sender with an override; with no In-Reply-To and no References it is
    /// mail.
    #[test]
    fn reaction_category_wins_over_override() {
        let sender = SenderRow {
            category_override: Some(Category::Newsletter),
            ..SenderRow::default()
        };
        let reaction = mime::parse(include_bytes!("../tests/fixtures/reaction.eml"));
        assert_eq!(categorize(&reaction, Some(&sender)), Category::Reaction);
        let no_parent = Parsed {
            in_reply_to: None,
            references: vec![],
            ..reaction
        };
        assert_ne!(categorize(&no_parent, Some(&sender)), Category::Reaction);
    }

    /// Outlook reactions: an Outlook / Microsoft 365 reaction mail is a reaction with its emoji, also when only
    /// References names its message.
    #[test]
    fn outlook_reaction_is_a_reaction() {
        let reaction = fixture!("outlook_reaction");
        assert_eq!(reaction.reaction.as_deref(), Some("👍"));
        assert_eq!(
            reaction.in_reply_to.as_deref(),
            Some("original-1@example.com")
        );
        assert_eq!(categorize(&reaction, None), Category::Reaction);
        let by_references = Parsed {
            in_reply_to: None,
            ..reaction
        };
        assert_eq!(categorize(&by_references, None), Category::Reaction);
    }

    #[test]
    fn sender_override_still_wins() {
        let p = fixture!("sender_override");
        assert_eq!(categorize(&p, None), Category::Invitation);
        let s = SenderRow {
            category_override: Some(Category::Newsletter),
            ..SenderRow::default()
        };
        assert_eq!(categorize(&p, Some(&s)), Category::Newsletter);
    }

    #[test]
    fn calendar_part_or_ics_attachment_is_invitation() {
        assert_eq!(
            categorize(
                &mime::parse(include_bytes!("../tests/fixtures/invite.eml")),
                None
            ),
            Category::Invitation
        );
        let p = fixture!("calendar_reply_ics");
        assert!(!p.has_calendar);
        assert_eq!(categorize(&p, None), Category::Invitation);
    }

    #[test]
    fn calendar_sender_is_invitation() {
        assert_eq!(
            categorize(&fixture!("calendar_sender"), None),
            Category::Invitation
        );
        for a in [
            "calendar-notification@google.com",
            "noreply@insideicloud.icloud.com",
            "ann@imip.me.com",
        ] {
            assert_eq!(categorize(&list_mail(a), None), Category::Invitation, "{a}");
        }
        assert_eq!(categorize(&from("ann@imip.me"), None), Category::Personal);
    }

    #[test]
    fn transactional_subject_is_notification() {
        assert_eq!(
            categorize(&fixture!("transactional_subject"), None),
            Category::Notification
        );
        for subject in [
            "Order ID: 4521",
            "Your tracking number: 1Z999",
            "order#4521 shipped",
            "New login to your account",
            "Payment transaction completed",
            "Your reservation 88 is paid",
            "Order 4521 confirmed",
            "Forgot your password?",
            "Reset your password",
            "Password reset requested",
            "Your tracking number",
        ] {
            let p = Parsed {
                subject: subject.into(),
                ..list_mail("ann@example.com")
            };
            assert_eq!(categorize(&p, None), Category::Notification, "{subject}");
        }
        for subject in ["Reorder #5", "Lunch order", "Your password"] {
            let p = Parsed {
                subject: subject.into(),
                ..from("ann@example.com")
            };
            assert_eq!(categorize(&p, None), Category::Personal, "{subject}");
        }
    }

    #[test]
    fn amazon_relay_notification_is_notification() {
        assert_eq!(
            categorize(&fixture!("amazon_relay_notification"), None),
            Category::Notification
        );
        let p = Parsed {
            headers: HeaderFacts {
                amazon_relay_type: Some("Transactional".into()),
                ..HeaderFacts::default()
            },
            ..from("ann@example.com")
        };
        assert_eq!(categorize(&p, None), Category::Personal);
    }

    #[test]
    fn list_mail_from_notification_sender_is_notification() {
        assert_eq!(
            categorize(&fixture!("list_notification_sender"), None),
            Category::Notification
        );
        for a in [
            "notif@x.com",
            "ann@notify.x.com",
            "notification-center@x.com",
            "product-updates@x.com",
            "ann@twitter.com",
            "ann@linkedin.com",
            "ann@facebookmail.com",
        ] {
            assert_eq!(
                categorize(&list_mail(a), None),
                Category::Notification,
                "{a}"
            );
        }
    }

    #[test]
    fn list_mail_from_social_subdomain_is_notification() {
        for a in [
            "ann@e.linkedin.com",
            "ann@mail.twitter.com",
            "ann@a.b.facebookmail.com",
        ] {
            assert_eq!(
                categorize(&list_mail(a), None),
                Category::Notification,
                "{a}"
            );
        }
        for a in ["ann@notlinkedin.com", "ann@linkedin.com.example"] {
            assert_eq!(categorize(&list_mail(a), None), Category::Newsletter, "{a}");
        }
    }

    #[test]
    fn categorize_ignores_case() {
        assert_eq!(
            categorize(&from("Calendar-Notification@Google.COM"), None),
            Category::Invitation
        );
        assert_eq!(
            categorize(&list_mail("Ann@E.LinkedIn.com"), None),
            Category::Notification
        );
        assert_eq!(
            categorize(&from("DoNotReply@X.com"), None),
            Category::Notification
        );
        let p = Parsed {
            subject: "PASSWORD RESET".into(),
            ..from("ann@example.com")
        };
        assert_eq!(categorize(&p, None), Category::Notification);
    }

    #[test]
    fn long_hostile_subject_is_fast() {
        let p = Parsed {
            subject: "order ".repeat(35_000),
            from_address: format!("{}@x.com", "no".repeat(50_000)),
            ..Parsed::default()
        };
        let start = std::time::Instant::now();
        categorize(&p, None);
        let took = start.elapsed();
        assert!(took < std::time::Duration::from_millis(50), "{took:?}");
    }

    #[test]
    fn list_mail_is_newsletter() {
        assert_eq!(
            categorize(&fixture!("list_newsletter"), None),
            Category::Newsletter
        );
        assert_eq!(
            categorize(
                &mime::parse(include_bytes!("../tests/fixtures/newsletter.eml")),
                None
            ),
            Category::Newsletter
        );
        for headers in [
            HeaderFacts {
                list_id: true,
                ..HeaderFacts::default()
            },
            HeaderFacts {
                list_post: true,
                ..HeaderFacts::default()
            },
            HeaderFacts {
                precedence: Some(" BULK ".into()),
                ..HeaderFacts::default()
            },
            HeaderFacts {
                precedence: Some("list".into()),
                ..HeaderFacts::default()
            },
        ] {
            let p = Parsed {
                headers: headers.clone(),
                ..from("news@weekly.example")
            };
            assert_eq!(categorize(&p, None), Category::Newsletter, "{headers:?}");
        }
        let p = Parsed {
            headers: HeaderFacts {
                precedence: Some("junk".into()),
                ..HeaderFacts::default()
            },
            ..from("ann@example.com")
        };
        assert_eq!(categorize(&p, None), Category::Personal);
    }

    #[test]
    fn noreply_sender_is_notification() {
        assert_eq!(
            categorize(&fixture!("noreply_sender"), None),
            Category::Notification
        );
        for a in [
            "noreply@x.com",
            "no-reply@x.com",
            "no_reply@x.com",
            "dontreply@x.com",
            "do-not-reply@x.com",
            "donotreply@x.com",
            "do_not_reply@x.com",
            "notifications@x.com",
            "digest@x.com",
            // Leaf Mail's own names.
            "alerts@x.com",
            "mailer-daemon@x.com",
            "no.reply@x.com",
            "No_Reply@x.com",
            "NoReply@X.com",
        ] {
            assert_eq!(categorize(&from(a), None), Category::Notification, "{a}");
        }
        for a in ["annotify@x.com", "weeklydigest@x.com"] {
            assert_eq!(categorize(&from(a), None), Category::Personal, "{a}");
        }
    }

    #[test]
    fn machine_sent_is_notification() {
        assert_eq!(
            categorize(&fixture!("machine_sent"), None),
            Category::Notification
        );
        let p = Parsed {
            headers: HeaderFacts {
                auto_response_suppress: true,
                ..HeaderFacts::default()
            },
            ..from("ann@example.com")
        };
        assert_eq!(categorize(&p, None), Category::Notification);
        let p = Parsed {
            headers: HeaderFacts {
                auto_submitted: Some(" No ".into()),
                ..HeaderFacts::default()
            },
            ..from("ann@example.com")
        };
        assert_eq!(categorize(&p, None), Category::Personal);
    }

    #[test]
    fn default_is_personal() {
        assert_eq!(
            categorize(&fixture!("default_personal"), None),
            Category::Personal
        );
    }
}
