//! Demo mailbox for tests and UI tests. Only built with the `test-fixtures` feature.

use crate::imap::Fetched;
use crate::model::{Error, Result};
use crate::store::{Mailbox, SenderRow, Store};
use crate::sync::{self, unix_now};
use mail_parser::DateTime;

/// Address of the demo account.
pub const ACCOUNT: &str = "me@example.com";

/// Address of the second demo account.
pub const ACCOUNT_2: &str = "work@example.com";

const HOUR: i64 = 3600;

/// A local wall time of the seed: the days before the seed day, the hour and the minute.
type At = (i64, u16, u16);

/// One demo message. `thread` and `uid` make the Gmail ids. `content` is the MIME part with its headers.
struct Seed {
    uid: u32,
    thread: u64,
    from: &'static str,
    to: &'static str,
    subject: &'static str,
    at: At,
    labels: &'static [&'static str],
    flags: &'static [&'static str],
    headers: &'static str,
    content: &'static str,
}

const HTML: &str = "Content-Type: text/html; charset=utf-8\r\n\r\n\
<html><body style=\"margin:0;font-family:sans-serif\">\r\n\
<a href=\"https://example.com/\" style=\"display:block;height:40px\">Open the contract on example.com</a>\r\n\
<table border=\"1\" cellpadding=\"6\" style=\"border-collapse:collapse;width:900px\">\r\n\
<tr><th>Item</th><th>Price</th></tr>\r\n\
<tr><td>Design</td><td><a href=\"https://example.com/price\" style=\"display:block\">$1,200</a></td></tr>\r\n\
<tr><td>Build</td><td>$3,400</td></tr>\r\n\
</table>\r\n<p>Thanks, Bob</p>\r\n\
<img alt=\"Stone Design\" width=\"96\" height=\"32\" src=\"data:image/png;base64,\
iVBORw0KGgoAAAANSUhEUgAAAGAAAAAgCAYAAADtwH1UAAAAZklEQVR42u3RMRHAIBBE0ZORiRJ8YQAbcUiNgaNJS3sN789svcWLkCTp7+0zK3b6X19kxU7/z2hZMQAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAKgEkSde0Ad6vlKEF2DbcAAAAAElFTkSuQmCC\">\r\n\
</body></html>\r\n";

const NEWSLETTER: &str = "Content-Type: text/html; charset=utf-8\r\n\r\n\
<html><body style=\"margin:0;font-family:sans-serif\">\r\n\
<img src=\"https://weekly.example/banner.png\" alt=\"Weekly News\">\r\n\
<h2>The top stories of the week.</h2>\r\n\
<p>Chip makers shipped more parts this quarter than in any quarter before, and most of the growth came from \
data centers. Prices for memory went up again, and analysts expect them to stay high until the new plants open \
next year. Phone sales stayed flat, but laptops grew for the third quarter in a row.</p>\r\n\
<p>Open source projects saw a record number of first-time contributors. Maintainers say that better onboarding \
guides and smaller starter issues made the biggest difference. Read the full stories on our site.</p>\r\n\
</body></html>\r\n";

/// Mail that is dark by itself: Leaf Mail must not invert it.
const DARK: &str = "Content-Type: text/html; charset=utf-8\r\n\r\n\
<html><body style=\"margin:0;background:#14161a;color:#e8eaed;font-family:sans-serif\">\r\n\
<div style=\"padding:24px\"><h2 style=\"color:#8ab4f8\">Site launch</h2>\r\n\
<p>The site goes live next week.</p>\r\n\
<p style=\"color:#9aa0a6\">Sent from the client portal.</p></div>\r\n</body></html>\r\n";

/// A very tall mail (about 40,000 px) with stripes everywhere, so every tile has ink.
const LONG: &str = "Content-Type: text/html; charset=utf-8\r\n\r\n\
<html><body style=\"margin:0;font-family:sans-serif\">\r\n\
<p>A long article for the weekend.</p>\r\n\
<div style=\"height:40000px;background:repeating-linear-gradient(#ffffff 0px,#ffffff 40px,#c8d4e8 40px,#c8d4e8 80px)\"></div>\r\n\
<p>The end.</p>\r\n</body></html>\r\n";

/// The newest mail of Carol: plain text, taller than the reader at the smallest window size.
const CAROL_LAST: &str = "Content-Type: text/plain; charset=utf-8\r\n\r\nGlad you like them.\r\n\r\n\
Day 1: we got there late and went to bed.\r\nDay 2: a long walk along the coast.\r\n\
Day 3: rain all day, so we stayed in.\r\nDay 4: the boat to the island.\r\nDay 5: a day at the beach.\r\n\
Day 6: the old town and the market.\r\nDay 7: a slow day by the pool.\r\nDay 8: the train back.\r\n\r\n\
Next time we want to stay longer.\r\nThe hotel was small but nice.\r\nThe food was the best part.\r\n\
We should go together next year.\r\nLet me know which month is good for you.\r\n\r\nCarol\r\n";

const PDF: &str = "Content-Type: multipart/mixed; boundary=\"mix\"\r\n\r\n\
--mix\r\nContent-Type: text/plain; charset=utf-8\r\n\r\nThe report is attached.\r\n\
--mix\r\nContent-Type: application/pdf; name=\"report.pdf\"\r\n\
Content-Disposition: attachment; filename=\"report.pdf\"\r\n\
Content-Transfer-Encoding: base64\r\n\r\nJVBERi0xLjQK\r\n--mix--\r\n";

const INVITE: &str = "Content-Type: multipart/alternative; boundary=\"inv\"\r\n\r\n\
--inv\r\nContent-Type: text/plain; charset=utf-8\r\n\r\nYou are invited to the team dinner.\r\n\
--inv\r\nContent-Type: text/calendar; method=REQUEST; charset=utf-8\r\n\r\n\
BEGIN:VCALENDAR\r\nMETHOD:REQUEST\r\nEND:VCALENDAR\r\n--inv--\r\n";

/// Fourteen messages in eleven threads. Thread 8 is from a new sender. Thread 9 gets a snooze. Threads 10 and 11
/// are archived with the user labels "Blocked" and "Work/Clients".
const SEEDS: [Seed; 14] = [
    Seed {
        uid: 1,
        thread: 1,
        from: "Alice Park <alice@example.com>",
        to: ACCOUNT,
        subject: "Lunch plans",
        at: (2, 21, 30),
        labels: &["\\Inbox"],
        flags: &["\\Seen"],
        headers: "",
        content: "Content-Type: text/plain; charset=utf-8\r\n\r\nLunch on Friday?\r\n",
    },
    Seed {
        uid: 2,
        thread: 1,
        from: "Alice Park <alice@example.com>",
        to: ACCOUNT,
        subject: "Re: Lunch plans",
        at: (1, 7, 30),
        labels: &["\\Inbox"],
        flags: &["\\Flagged"],
        headers: "",
        content: "Content-Type: text/plain; charset=utf-8\r\n\r\nNoon works for me.\r\n",
    },
    Seed {
        uid: 3,
        thread: 2,
        from: "Bob Stone <bob@example.com>",
        to: ACCOUNT,
        subject: "Contract review",
        at: (1, 17, 30),
        labels: &["\\Inbox"],
        flags: &[],
        headers: "",
        content: HTML,
    },
    Seed {
        uid: 4,
        thread: 3,
        from: "Carol White <carol@example.com>",
        to: ACCOUNT,
        subject: "Trip photos",
        at: (1, 18, 30),
        labels: &["\\Inbox"],
        flags: &["\\Seen"],
        headers: "",
        content: "Content-Type: text/plain; charset=utf-8\r\n\r\nHere are the photos from the trip.\r\nSee https://example.com/photos for all of them.\r\n",
    },
    Seed {
        uid: 5,
        thread: 3,
        from: "Me <me@example.com>",
        to: "carol@example.com",
        subject: "Re: Trip photos",
        at: (1, 19, 30),
        labels: &["\\Sent"],
        flags: &["\\Seen"],
        headers: "",
        content: "Content-Type: text/plain; charset=utf-8\r\n\r\nThey look great, thanks!\r\n",
    },
    Seed {
        uid: 6,
        thread: 3,
        from: "Carol White <carol@example.com>",
        to: ACCOUNT,
        subject: "Re: Trip photos",
        at: (1, 20, 30),
        labels: &["\\Inbox"],
        flags: &[],
        headers: "",
        content: CAROL_LAST,
    },
    Seed {
        uid: 7,
        thread: 4,
        from: "Dave Lee <dave@example.com>",
        to: ACCOUNT,
        subject: "Quarterly report",
        at: (1, 21, 30),
        labels: &["\\Inbox"],
        flags: &[],
        headers: "",
        content: PDF,
    },
    Seed {
        uid: 8,
        thread: 5,
        from: "Erin Cole <erin@example.com>",
        to: ACCOUNT,
        subject: "Team dinner",
        at: (1, 22, 30),
        labels: &["\\Inbox"],
        flags: &[],
        headers: "",
        content: INVITE,
    },
    Seed {
        uid: 9,
        thread: 6,
        from: "Bank <no-reply@bank.example>",
        to: ACCOUNT,
        subject: "Your statement is ready",
        at: (1, 23, 30),
        labels: &["\\Inbox"],
        flags: &[],
        headers: "Auto-Submitted: auto-generated\r\n",
        content: "Content-Type: text/plain; charset=utf-8\r\n\r\nYour monthly statement is ready to view.\r\n",
    },
    Seed {
        uid: 10,
        thread: 7,
        from: "Weekly News <news@weekly.example>",
        to: ACCOUNT,
        subject: "This week in tech",
        at: (0, 8, 30),
        labels: &["\\Inbox"],
        flags: &[],
        headers: "List-Unsubscribe: <https://weekly.example/unsubscribe>\r\n",
        content: NEWSLETTER,
    },
    Seed {
        uid: 11,
        thread: 8,
        from: "Sam New <sam@newcorp.example>",
        to: ACCOUNT,
        subject: "Hello from a new sender",
        at: (0, 10, 30),
        labels: &["\\Inbox"],
        flags: &[],
        headers: "",
        content: "Content-Type: text/html; charset=utf-8\r\n\r\n\
<html><body><p>Hi, we have not met yet.</p>\r\n\
<img src=\"https://newcorp.example/logo.png\" alt=\"New Corp\"></body></html>\r\n",
    },
    Seed {
        uid: 12,
        thread: 9,
        from: "Frank Hill <frank@example.com>",
        to: ACCOUNT,
        subject: "Read later",
        at: (1, 15, 30),
        labels: &["\\Inbox"],
        flags: &["\\Seen"],
        headers: "",
        content: LONG,
    },
    Seed {
        uid: 13,
        thread: 10,
        from: "Deals Daily <deals@shop.example>",
        to: ACCOUNT,
        subject: "Flash sale today",
        at: (0, 9, 30),
        labels: &["Blocked"],
        flags: &[],
        headers: "List-Unsubscribe: <https://shop.example/unsubscribe>\r\n",
        content: "Content-Type: text/plain; charset=utf-8\r\n\r\nEverything is 50% off today only.\r\n",
    },
    Seed {
        uid: 14,
        thread: 11,
        from: "Grace Kim <grace@client.example>",
        to: ACCOUNT,
        subject: "Project kickoff",
        at: (1, 1, 30),
        labels: &["Work/Clients", "\\Important"],
        flags: &["\\Seen"],
        headers: "",
        content: "Content-Type: text/plain; charset=utf-8\r\n\r\nThe kickoff is on Monday at 10.\r\n",
    },
];

/// The one demo message in the Spam folder. It is older than the start of Gatekeeper, so "Not spam" puts it
/// in the Smart Inbox, not in New Senders.
const SPAM: Seed = Seed {
    uid: 15,
    thread: 12,
    from: "Prize Center <winner@prize.example>",
    to: ACCOUNT,
    subject: "You won a gift card",
    at: (1, 22, 30),
    labels: &[],
    flags: &[],
    headers: "",
    content: "Content-Type: text/plain; charset=utf-8\r\n\r\nClaim your $500 gift card now.\r\n",
};

/// The two demo Gmail drafts: a new message to Alice, and a reply to Bob in his thread.
const DRAFTS: [Seed; 2] = [
    Seed {
        uid: 16,
        thread: 13,
        from: "Me <me@example.com>",
        to: "alice@example.com",
        subject: "Weekend plans",
        at: (0, 9, 0),
        labels: &["\\Draft"],
        flags: &["\\Seen", "\\Draft"],
        headers: "",
        content: "Content-Type: text/plain; charset=utf-8\r\n\r\nAre you free on Saturday?\r\n",
    },
    Seed {
        uid: 17,
        thread: 2,
        from: "Me <me@example.com>",
        to: "bob@example.com",
        subject: "Re: Contract review",
        at: (0, 8, 0),
        labels: &["\\Draft"],
        flags: &["\\Seen", "\\Draft"],
        headers: "In-Reply-To: <seed9003@example.com>\r\nReferences: <seed9003@example.com>\r\n",
        content: "Content-Type: text/plain; charset=utf-8\r\n\r\nI will read it tonight.\r\n",
    },
];

/// Writes the demo mailbox: 14 messages in 11 threads, one message in Spam and two Gmail drafts.
///
/// The Smart Inbox gets every section: Pinned (Alice), Priority (Bob, HTML with a link and a table),
/// People (Carol plain text, Dave with a PDF, Erin invitation), Notifications (Bank) and Newsletters
/// (HTML with a remote image and long text). The table of Bob is 900 px wide, and the newest mail of Carol is long.
/// Gatekeeper is on, and Sam is a new sender, with an HTML mail that has a remote image. Frank is snoozed for one day, with a very tall HTML mail.
/// Deals Daily ("Blocked") and Grace ("Work/Clients") are archived with user labels, so Done stays empty.
/// Prize Center is in Spam. The Drafts view has "Weekend plans" to Alice and a reply to Bob's "Contract review".
pub fn seed(store: &Store) -> Result<()> {
    seed_at(store, unix_now())
}

/// Writes the demo mailbox as [`seed`] does, on the seed day of `now` (see [`seed_day`]). The mail gets fixed local
/// times of that day and the days before, so the date groups of the list do not change with the time of day or
/// with daylight saving time. The snooze of Frank ends one day after the real time.
pub fn seed_at(store: &Store, now: i64) -> Result<()> {
    let day = seed_day(now);
    // Spam stays row 15 and the drafts take rows 16 and 17, so the rows of older tests keep their ids.
    let all = SEEDS.iter().map(|s| (s, Mailbox::All));
    let drafts = DRAFTS.iter().map(|s| (s, Mailbox::All));
    for (s, mailbox) in all.chain([(&SPAM, Mailbox::Spam)]).chain(drafts) {
        save(store, s, mailbox, 9000, 100, stamp(day, s.at))?;
    }
    store.set_thread_priority(102, true)?;
    // Every sender except Sam has mail from before this time, so only Sam is new.
    store.set_gatekeeper(true, stamp(day, GATEKEEPER_START))?;
    let frank = store.thread(109, Mailbox::All)?;
    for m in frank {
        store.set_snooze(m.id, Some(unix_now() + 24 * HOUR))?;
    }
    Ok(())
}

/// The start of Gatekeeper in the seed: after all seed mail except the mail of Sam.
const GATEKEEPER_START: At = (0, 9, 30);

/// Gives the seed day of a time, as days since 1970-01-01: the local date of `now`, or the day before when `now`
/// is before noon. The newest seed mail is at 10:30 of the seed day, so it is never after `now`.
pub fn seed_day(now: i64) -> i64 {
    let (day, hour) = local::date_hour(now);
    if hour < 12 { day - 1 } else { day }
}

/// Gives the Unix time of a local wall time of the seed.
fn stamp(day: i64, at: At) -> i64 {
    local::unix(day - at.0, at.1, at.2)
}

/// Writes a new message from Carol into her thread, newer than all other mail. UI tests use it as mail that comes
/// in during a sync and moves a row.
pub fn carol_replies(store: &Store, now: i64) -> Result<()> {
    let reply = Seed {
        uid: 50,
        thread: 3,
        from: "Carol White <carol@example.com>",
        to: ACCOUNT,
        subject: "Re: Trip photos",
        at: (0, 0, 0),
        labels: &["\\Inbox"],
        flags: &[],
        headers: "",
        content: "Content-Type: text/plain; charset=utf-8\r\n\r\nOne more photo.\r\n",
    };
    save(store, &reply, Mailbox::All, 9000, 100, now)
}

/// Gmail id of the message that `carol_replies` writes.
pub const CAROL_REPLY: u64 = 9050;

/// Writes `count` new inbox threads from distinct senders, newer than all other mail, and gives their Gmail
/// ids. UI tests use it as many new messages that come in one sync. With `accept` false the senders stay new,
/// so the threads go to the Gatekeeper strip.
pub fn new_threads(store: &Store, count: u32, now: i64, accept: bool) -> Result<Vec<u64>> {
    store.in_tx(|| {
        (0..count)
            .map(|i| {
                let date = DateTime::from_timestamp(now + i64::from(i)).to_rfc822();
                let raw = format!(
                    "From: Sender {i} <sender{i}@example.org>\r\nTo: {ACCOUNT}\r\nSubject: New mail {i}\r\n\
                     Date: {date}\r\nMessage-ID: <new{i}@example.com>\r\nMIME-Version: 1.0\r\n\
                     Content-Type: text/plain; charset=utf-8\r\n\r\nNew body {i}.\r\n"
                );
                let msgid = 30_000 + u64::from(i);
                // Accepted, so the mail is in the Smart Inbox also while Gatekeeper is on.
                if accept {
                    let accepted = SenderRow {
                        accepted: true,
                        ..SenderRow::default()
                    };
                    store.set_sender(&format!("sender{i}@example.org"), &accepted)?;
                }
                let fetched = Fetched {
                    uid: 3000 + i,
                    msgid,
                    thrid: msgid,
                    flags: vec![],
                    labels: vec!["\\Inbox".into()],
                    body: Some(raw.into_bytes()),
                    received: None,
                };
                sync::save(store, fetched, true, Mailbox::All).map(|()| msgid)
            })
            .collect()
    })
}

/// A subject of 200 characters, for the reader header: it wraps to more than one line.
pub const LONG_SUBJECT: &str = "Planning notes for the spring offsite: travel, rooms, the agenda for both days, \
the budget review, the dinner on the first night, and the list of people who must still confirm by the end of \
next week.";

/// Light HTML mail with no colors of its own: dark colors apply to it in the dark theme.
const LIGHT: &str = "Content-Type: text/html; charset=utf-8\r\n\r\n\
<html><body style=\"margin:0;font-family:sans-serif\">\r\n\
<p>The new screens are ready for review.</p>\r\n<p>Please send notes by Friday.</p>\r\n</body></html>\r\n";

/// Writes the reader threads of the first account, newer than the seed: a thread with [`LONG_SUBJECT`] (row 18),
/// a thread of two light HTML messages (rows 19 and 20), and a message with [`MANY_FILES`] (row 21). The senders
/// are accepted, so the threads stay in the Smart Inbox while Gatekeeper is on.
pub fn seed_reader(store: &Store, now: i64) -> Result<()> {
    let day = seed_day(now);
    let seeds = [
        Seed {
            uid: 60,
            thread: 60,
            from: "Pat Long <pat@example.net>",
            to: ACCOUNT,
            subject: LONG_SUBJECT,
            at: (0, 11, 0),
            labels: &["\\Inbox"],
            flags: &["\\Seen"],
            headers: "",
            content: "Content-Type: text/plain; charset=utf-8\r\n\r\nThe notes are below.\r\n",
        },
        Seed {
            uid: 61,
            thread: 61,
            from: "Erin Lee <erin@example.net>",
            to: ACCOUNT,
            subject: "Design review",
            at: (0, 11, 10),
            labels: &["\\Inbox"],
            flags: &["\\Seen"],
            headers: "",
            content: LIGHT,
        },
        Seed {
            uid: 62,
            thread: 61,
            from: "Erin Lee <erin@example.net>",
            to: ACCOUNT,
            subject: "Re: Design review",
            at: (0, 11, 20),
            labels: &["\\Inbox"],
            flags: &["\\Seen"],
            headers: "",
            content: LIGHT,
        },
        Seed {
            uid: 63,
            thread: 63,
            from: "Erin Lee <erin@example.net>",
            to: ACCOUNT,
            subject: "Files for the review",
            at: (0, 11, 30),
            labels: &["\\Inbox"],
            flags: &["\\Seen"],
            headers: "",
            content: MANY_FILES,
        },
    ];
    let accepted = SenderRow {
        accepted: true,
        ..SenderRow::default()
    };
    for address in ["pat@example.net", "erin@example.net"] {
        store.set_sender(address, &accepted)?;
    }
    for s in &seeds {
        save(store, s, Mailbox::All, 9000, 100, stamp(day, s.at))?;
    }
    Ok(())
}

/// Synthetic XHTML mail in the shape of a daily mail digest: an XHTML 1.0 doctype, the XHTML namespace, unclosed
/// `<meta>`, `<img>` and `<br>` tags, and a second `<style>` in the body with a bare `<` in a comment. The old renderer parsed
/// such mail as XML, which gave an empty document.
const XHTML: &str = "Content-Type: text/html; charset=utf-8\r\n\r\n\
<!DOCTYPE html PUBLIC \"-//W3C//DTD XHTML 1.0 Transitional//EN\" \"http://www.w3.org/TR/xhtml1/DTD/xhtml1-transitional.dtd\">\r\n\
<html xmlns=\"http://www.w3.org/1999/xhtml\"><head>\r\n\
<meta http-equiv=\"Content-Type\" content=\"text/html; charset=utf-8\">\r\n\
<meta name=\"viewport\" content=\"width=device-width\">\r\n\
<title>Your mail for today</title>\r\n\
<style>body{margin:0;font-family:Arial,sans-serif} .head{background:#2b3a67;color:#ffffff}</style>\r\n\
</head><body>\r\n\
<style>/* small screens <=430px */ @media (max-width:430px){ .card{width:100% !important} }</style>\r\n\
<p style=\"display:none\">Two pieces of mail are on the way.</p>\r\n\
<table width=\"100%\" cellpadding=\"0\" cellspacing=\"0\"><tr><td class=\"head\" height=\"120\" style=\"padding:24px;font-size:28px\">\
Your mail for today<br>Two pieces of mail are on the way</td></tr></table>\r\n\
<table class=\"card\" width=\"600\" cellpadding=\"12\" cellspacing=\"0\" style=\"border:1px solid #c8ccd8\">\r\n\
<tr><td><img src=\"data:image/gif;base64,R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7\" width=\"120\" height=\"80\" alt=\"Letter\">\
</td><td>A letter from the city water office.</td></tr>\r\n\
<tr><td><img src=\"data:image/gif;base64,R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7\" width=\"120\" height=\"80\" alt=\"Postcard\">\
</td><td>A postcard from the coast.</td></tr>\r\n\
</table>\r\n\
<p style=\"padding:0 24px\">Packages: none expected today.</p>\r\n\
</body></html>\r\n";

/// A Gmail reply: new text, then the earlier message in a `gmail_quote`.
const GMAIL_REPLY: &str = "Content-Type: text/html; charset=utf-8\r\n\r\n\
<div dir=\"ltr\"><p>The new beds go in on Saturday.</p></div>\
<div class=\"gmail_quote gmail_quote_container\"><div class=\"gmail_attr\">On Mon, Dec 14, 2026 at 9:00 AM \
Dana Post &lt;dana@example.org&gt; wrote:<br></div><blockquote class=\"gmail_quote\" style=\"margin:0 0 0 .8ex;\
border-left:1px #ccc solid;padding-left:1ex\"><p>Old plan: the beds go in next month.</p></blockquote></div>\r\n";

/// A plain-text reply: new text, then the earlier message after an "On … wrote:" line.
const PLAIN_REPLY: &str = "Content-Type: text/plain; charset=utf-8\r\n\r\n\
The 8:15 train is fine for me.\r\n\r\nOn Mon, Dec 14, 2026 at 9:00 AM Dana Post <dana@example.org> wrote:\r\n\
> Old question: which train do we take?\r\n";

/// A Gmail forward: its `gmail_quote` is the forwarded message, which always shows.
const GMAIL_FORWARD: &str = "Content-Type: text/html; charset=utf-8\r\n\r\n\
<div dir=\"ltr\"><p>See the list below.</p><div class=\"gmail_quote gmail_quote_container\">\
<div class=\"gmail_attr\">---------- Forwarded message ---------<br>From: Dana Post &lt;dana@example.org&gt;<br></div>\
<p>Forwarded book list for the club.</p></div></div>\r\n";

/// A mail with a PDF, to forward.
const PDF_MAIL: &str = "Content-Type: multipart/mixed; boundary=\"mix\"\r\n\r\n\
--mix\r\nContent-Type: text/plain; charset=utf-8\r\n\r\nThe quarter files are attached.\r\n\
--mix\r\nContent-Type: application/pdf; name=\"quarter.pdf\"\r\n\
Content-Disposition: attachment; filename=\"quarter.pdf\"\r\nContent-Transfer-Encoding: base64\r\n\r\n\
JVBERi0xLjQKMSAwIG9iaiA8PCA+PiBlbmRvYmoKJSVFT0YK\r\n--mix--\r\n";

/// A mail with an attached mail that holds a PDF.
const RFC822_MAIL: &str = "Content-Type: multipart/mixed; boundary=\"outer\"\r\n\r\n\
--outer\r\nContent-Type: text/plain; charset=utf-8\r\n\r\nSee the attached mail.\r\n\
--outer\r\nContent-Type: message/rfc822; name=\"Quarter report.eml\"\r\n\
Content-Disposition: attachment; filename=\"Quarter report.eml\"\r\n\r\n\
From: Bo <bo@example.org>\r\nSubject: Quarter report\r\nMIME-Version: 1.0\r\n\
Content-Type: multipart/mixed; boundary=\"inner\"\r\n\r\n\
--inner\r\nContent-Type: text/plain; charset=utf-8\r\n\r\nThe report is attached.\r\n\
--inner\r\nContent-Type: application/pdf; name=\"report.pdf\"\r\n\
Content-Disposition: attachment; filename=\"report.pdf\"\r\nContent-Transfer-Encoding: base64\r\n\r\n\
JVBERi0xLjQKMSAwIG9iaiA8PCA+PiBlbmRvYmoKJSVFT0YK\r\n--inner--\r\n\r\n--outer--\r\n";

/// Writes the v7 mail of the first account, newer than the seed. Message IDs with the plain seed:
/// - 18 "Your mail for today", the [`XHTML`] mail of Dana Post (UID 90);
/// - 19 "Re: Garden plans", a Gmail reply with history (UID 92);
/// - 20 "Re: Train times", a plain-text reply with history (UID 93);
/// - 21 "Fwd: Book club", a Gmail forward (UID 94);
/// - 22 "Quarter files", a mail with `quarter.pdf` (UID 95);
/// - 23 "Fwd: Quarter report", a mail with an attached mail that holds `report.pdf` (UID 96);
/// - 24 "Fwd: Crestliner Stock Photos" from Brian Stoll at 11:01, 25 "Re: Snow" from Green, Jazmin at 10:03, and 26 an
///   automatic "Your visit summary" received at 09:50 with a Date header 3 hours ahead (UIDs 97 to 99): the scene of
///   `user-r15-spark.png`.
///
/// With the fake Google of a UI test, `seed_late_image` takes message 18 first, so each of these IDs is one higher.
///
/// The sender is accepted, so the mail stays in the Smart Inbox while Gatekeeper is on.
pub fn seed_v7(store: &Store, now: i64) -> Result<()> {
    let day = seed_day(now);
    let mail = |uid: u32, subject: &'static str, at: At, content: &'static str| Seed {
        uid,
        thread: u64::from(uid),
        from: "Dana Post <dana@example.org>",
        to: ACCOUNT,
        subject,
        at,
        labels: &["\\Inbox"],
        flags: &["\\Seen"],
        headers: "",
        content,
    };
    let seeds = [
        mail(90, "Your mail for today", (0, 11, 40), XHTML),
        mail(92, "Re: Garden plans", (0, 11, 41), GMAIL_REPLY),
        mail(93, "Re: Train times", (0, 11, 42), PLAIN_REPLY),
        mail(94, "Fwd: Book club", (0, 11, 43), GMAIL_FORWARD),
        mail(95, "Quarter files", (0, 11, 44), PDF_MAIL),
        mail(96, "Fwd: Quarter report", (0, 11, 45), RFC822_MAIL),
    ];
    let accepted = SenderRow {
        accepted: true,
        ..SenderRow::default()
    };
    store.set_sender("dana@example.org", &accepted)?;
    for s in &seeds {
        save(store, s, Mailbox::All, 9000, 100, stamp(day, s.at))?;
    }

    // The notification's Date header is 3 hours after Gmail received it.
    let plain = "Content-Type: text/plain; charset=utf-8\r\n\r\nSee the photos.\r\n";
    let person = |uid: u32, from: &'static str, subject: &'static str, at: At| Seed {
        from,
        subject,
        ..mail(uid, "", at, plain)
    };
    for s in [
        person(
            97,
            "Brian Stoll <brian@example.org>",
            "Fwd: Crestliner Stock Photos",
            (0, 11, 1),
        ),
        person(
            98,
            "\"Green, Jazmin\" <jazmin@example.org>",
            "Re: Snow",
            (0, 10, 3),
        ),
    ] {
        store.set_sender(
            s.from
                .split('<')
                .nth(1)
                .unwrap_or_default()
                .trim_end_matches('>'),
            &accepted,
        )?;
        save(store, &s, Mailbox::All, 9000, 100, stamp(day, s.at))?;
    }
    let notice = Seed {
        from: "MyChart <no-reply@chart.example>",
        subject: "Your visit summary",
        headers: "Auto-Submitted: auto-generated\r\n",
        ..mail(99, "", (0, 12, 50), plain)
    };
    store.set_sender("no-reply@chart.example", &accepted)?;
    save_received(
        store,
        &notice,
        (Mailbox::All, 9000, 100),
        stamp(day, notice.at),
        Some(stamp(day, (0, 9, 50))),
    )
}

/// A mail with three attachments: a PDF, a Word file and a file of a type no app has.
const THREE_FILES: &str = "Content-Type: multipart/mixed; boundary=\"mix\"\r\n\r\n\
--mix\r\nContent-Type: text/plain; charset=utf-8\r\n\r\nThe files for the project.\r\n\
--mix\r\nContent-Type: application/pdf; name=\"notes.pdf\"\r\n\
Content-Disposition: attachment; filename=\"notes.pdf\"\r\nContent-Transfer-Encoding: base64\r\n\r\nJVBERi0xLjQK\r\n\
--mix\r\nContent-Type: application/vnd.openxmlformats-officedocument.wordprocessingml.document; name=\"plan.docx\"\r\n\
Content-Disposition: attachment; filename=\"plan.docx\"\r\nContent-Transfer-Encoding: base64\r\n\r\nUEsDBAo=\r\n\
--mix\r\nContent-Type: application/octet-stream; name=\"data.zzz\"\r\n\
Content-Disposition: attachment; filename=\"data.zzz\"\r\nContent-Transfer-Encoding: base64\r\n\r\nAAEC\r\n\
--mix--\r\n";

/// A Gmail reaction with `emoji` and JSON `version`, in the shape of Google's example 1.
macro_rules! reaction {
    ($emoji:literal, $version:literal) => {
        concat!(
            "Content-Type: multipart/alternative; boundary=\"r\"\r\n\r\n",
            "--r\r\nContent-Type: text/plain; charset=utf-8\r\n\r\n",
            $emoji,
            "\r\n\r\nReacted via Gmail\r\n",
            "--r\r\nContent-Type: text/vnd.google.email-reaction+json; charset=utf-8\r\n\r\n",
            "{\"version\":",
            $version,
            ",\"emoji\":\"",
            $emoji,
            "\"}\r\n",
            "--r\r\nContent-Type: text/html; charset=utf-8\r\n\r\n<p>",
            $emoji,
            "</p><p>Reacted via Gmail</p>\r\n--r--\r\n"
        )
    };
}

/// The message of the reaction thread that the reactions answer.
const LUNCH: &str =
    "Content-Type: text/plain; charset=utf-8\r\n\r\nShall we have lunch on Friday?\r\n";

/// Headers of a reply to "Lunch plans" (UID 310).
const TO_LUNCH: &str = "Cc: Ben Ode <ben@example.org>\r\nIn-Reply-To: <seed9310@example.com>\r\nReferences: <seed9310@example.com>\r\n";

/// An Outlook / Microsoft 365 reaction (Outlook reactions): no reaction part, a "[like]" text line and a banner image,
/// then the quoted message.
const OUTLOOK_LIKE: &str = "Content-Type: multipart/alternative; boundary=\"o\"\r\n\r\n\
--o\r\nContent-Type: text/plain; charset=utf-8\r\n\r\n[like]  Dana Post reacted to your message:\r\n\
________________________________\r\nFrom: me@example.com\r\nSubject: Project files\r\n\r\nThe files for the project.\r\n\
--o\r\nContent-Type: text/html; charset=utf-8\r\n\r\n<table><tr><td>\
<img alt=\"like\" src=\"https://outlook-1.cdn.office.net/assets/reaction/like.png\"></td>\
<td><span>Dana Post</span> <span>reacted to your message:</span></td></tr></table>\
<hr><div id=\"divRplyFwdMsg\"><b>From:</b> me@example.com</div><div>The files for the project.</div>\r\n--o--\r\n";

/// Writes the v8 mail of the first account, newer than the seed (UIDs 304 to 331). With only the plain seed, the
/// message IDs follow the UIDs in this order from 18:
/// - 304 "Project files": `notes.pdf`, `plan.docx`, `data.zzz`;
/// - 310 "Lunch plans" from Ana Ruiz to me, Cc Ben Ode; reactions 311 Ana 👍, 312 Ben 👍, 313 my own ❤️; 314 a
///   reaction to a message not in the thread (orphan); 315 "Re: Dinner" in its own thread, a reaction with
///   `"version":2` (malformed);
/// - 320 "Re: Old photos": a thread of only one reaction;
/// - 330 "Club news": list mail;
/// - 331 "RE: Project files": Dana's Outlook 👍 to 304, last so the IDs before it stay.
///
/// The senders are accepted, so the mail stays in the Smart Inbox while Gatekeeper is on.
pub fn seed_v8(store: &Store, now: i64) -> Result<()> {
    let day = seed_day(now);
    let accepted = SenderRow {
        accepted: true,
        ..SenderRow::default()
    };
    let mail =
        |uid: u32, from: &'static str, subject: &'static str, at: At, content: &'static str| Seed {
            uid,
            thread: u64::from(uid),
            from,
            to: ACCOUNT,
            subject,
            at,
            labels: &["\\Inbox"],
            flags: &["\\Seen"],
            headers: "",
            content,
        };
    let ana = "Ana Ruiz <ana@example.org>";
    let ben = "Ben Ode <ben@example.org>";
    let reply =
        |uid: u32, from: &'static str, at: At, headers: &'static str, content: &'static str| Seed {
            thread: 310,
            headers,
            ..mail(uid, from, "Re: Lunch plans", at, content)
        };
    let seeds = [
        mail(
            304,
            "Dana Post <dana@example.org>",
            "Project files",
            (0, 11, 54),
            THREE_FILES,
        ),
        Seed {
            headers: "Cc: Ben Ode <ben@example.org>\r\n",
            ..mail(310, ana, "Lunch plans", (0, 11, 30), LUNCH)
        },
        reply(311, ana, (0, 11, 31), TO_LUNCH, reaction!("👍", "1")),
        reply(312, ben, (0, 11, 32), TO_LUNCH, reaction!("👍", "1")),
        Seed {
            to: "Ana Ruiz <ana@example.org>",
            labels: &["\\Inbox", "\\Sent"],
            ..reply(
                313,
                "Me <me@example.com>",
                (0, 11, 33),
                TO_LUNCH,
                reaction!("❤️", "1"),
            )
        },
        reply(
            314,
            ben,
            (0, 11, 34),
            "In-Reply-To: <gone@example.com>\r\nReferences: <gone@example.com>\r\n",
            reaction!("😮", "1"),
        ),
        Seed {
            thread: 315,
            subject: "Re: Dinner",
            ..reply(315, ben, (0, 11, 35), TO_LUNCH, reaction!("😂", "2"))
        },
        Seed {
            headers: "In-Reply-To: <photos@example.com>\r\nReferences: <photos@example.com>\r\n",
            ..mail(
                320,
                ben,
                "Re: Old photos",
                (0, 11, 20),
                reaction!("🎉", "1"),
            )
        },
        Seed {
            headers: "List-Id: Garden Club <club.garden.example>\r\nList-Post: <mailto:club@garden.example>\r\n",
            ..mail(
                330,
                "Garden Club <club@garden.example>",
                "Club news",
                (0, 11, 10),
                LUNCH,
            )
        },
        Seed {
            thread: 304,
            headers: "In-Reply-To: <seed9304@example.com>\r\nReferences: <seed9304@example.com>\r\n",
            ..mail(
                331,
                "Dana Post <dana@example.org>",
                "RE: Project files",
                (0, 11, 55),
                OUTLOOK_LIKE,
            )
        },
    ];
    for address in [
        "dana@example.org",
        "ana@example.org",
        "ben@example.org",
        "club@garden.example",
    ] {
        store.set_sender(address, &accepted)?;
    }
    for s in &seeds {
        save(store, s, Mailbox::All, 9000, 100, stamp(day, s.at))?;
    }
    Ok(())
}

/// Writes "Late image" of Dana Post (UID 91) in the first account: a line of text, then an image of the fake server
/// of the test at `base` that comes after a delay (`/img/slow/late.png`). It has a width and no height, so the
/// height of the mail grows when the image arrives. Under it, a 100 x 100 animated GIF from the same server
/// (`/img/anim.gif`), as a GIF from a mail's server.
pub fn seed_late_image(store: &Store, now: i64, base: &str) -> Result<()> {
    let content = format!(
        "Content-Type: text/html; charset=utf-8\r\n\r\n\
<html><body style=\"margin:0;font-family:sans-serif\"><p>The photo is below.</p>\r\n\
<img src=\"{base}/img/slow/late.png\" style=\"display:block;width:300px\" alt=\"\">\
<img src=\"{base}/img/anim.gif\" style=\"display:block;width:100px;height:100px\" alt=\"\"></body></html>\r\n"
    );
    let date = DateTime::from_timestamp(stamp(seed_day(now), (0, 11, 45))).to_rfc822();
    let raw = format!(
        "From: Dana Post <dana@example.org>\r\nTo: {ACCOUNT}\r\nSubject: Late image\r\nDate: {date}\r\n\
         Message-ID: <seed9091@example.com>\r\nMIME-Version: 1.0\r\n{content}"
    );
    let fetched = Fetched {
        uid: 91,
        msgid: 9091,
        thrid: 191,
        flags: vec!["\\Seen".into()],
        labels: vec!["\\Inbox".into()],
        body: Some(raw.into_bytes()),
        received: None,
    };
    sync::save(store, fetched, true, Mailbox::All)
}

/// A short text and eight attachments with long names: more than the attachment strip of a card shows, so it
/// scrolls sideways.
const MANY_FILES: &str = "Content-Type: multipart/mixed; boundary=\"mix\"\r\n\r\n\
--mix\r\nContent-Type: text/plain; charset=utf-8\r\n\r\nThe files for the review.\r\n\
--mix\r\nContent-Type: application/pdf; name=\"part-1-of-the-review.pdf\"\r\n\
Content-Disposition: attachment; filename=\"part-1-of-the-review.pdf\"\r\n\
Content-Transfer-Encoding: base64\r\n\r\nJVBERi0xLjQK\r\n\
--mix\r\nContent-Type: application/pdf; name=\"part-2-of-the-review.pdf\"\r\n\
Content-Disposition: attachment; filename=\"part-2-of-the-review.pdf\"\r\n\
Content-Transfer-Encoding: base64\r\n\r\nJVBERi0xLjQK\r\n\
--mix\r\nContent-Type: application/pdf; name=\"part-3-of-the-review.pdf\"\r\n\
Content-Disposition: attachment; filename=\"part-3-of-the-review.pdf\"\r\n\
Content-Transfer-Encoding: base64\r\n\r\nJVBERi0xLjQK\r\n\
--mix\r\nContent-Type: application/pdf; name=\"part-4-of-the-review.pdf\"\r\n\
Content-Disposition: attachment; filename=\"part-4-of-the-review.pdf\"\r\n\
Content-Transfer-Encoding: base64\r\n\r\nJVBERi0xLjQK\r\n\
--mix\r\nContent-Type: application/pdf; name=\"part-5-of-the-review.pdf\"\r\n\
Content-Disposition: attachment; filename=\"part-5-of-the-review.pdf\"\r\n\
Content-Transfer-Encoding: base64\r\n\r\nJVBERi0xLjQK\r\n\
--mix\r\nContent-Type: application/pdf; name=\"part-6-of-the-review.pdf\"\r\n\
Content-Disposition: attachment; filename=\"part-6-of-the-review.pdf\"\r\n\
Content-Transfer-Encoding: base64\r\n\r\nJVBERi0xLjQK\r\n\
--mix\r\nContent-Type: application/pdf; name=\"part-7-of-the-review.pdf\"\r\n\
Content-Disposition: attachment; filename=\"part-7-of-the-review.pdf\"\r\n\
Content-Transfer-Encoding: base64\r\n\r\nJVBERi0xLjQK\r\n\
--mix\r\nContent-Type: application/pdf; name=\"part-8-of-the-review.pdf\"\r\n\
Content-Disposition: attachment; filename=\"part-8-of-the-review.pdf\"\r\n\
Content-Transfer-Encoding: base64\r\n\r\nJVBERi0xLjQK\r\n\
--mix--\r\n";

/// A short plain-text message.
const SHORT: &str = "Content-Type: text/plain; charset=utf-8\r\n\r\nSee you at the meeting.\r\n";

/// A message with an empty body.
const EMPTY: &str = "Content-Type: text/plain; charset=utf-8\r\n\r\n";

/// A message with only an attachment.
const ONLY_FILE: &str = "Content-Type: multipart/mixed; boundary=\"mix\"\r\n\r\n\
--mix\r\nContent-Type: application/pdf; name=\"plan.pdf\"\r\n\
Content-Disposition: attachment; filename=\"plan.pdf\"\r\n\
Content-Transfer-Encoding: base64\r\n\r\nJVBERi0xLjQK\r\n--mix--\r\n";

/// A plain-text message of 60 lines, taller than the reader.
const TALL_TEXT: &str = "Content-Type: text/plain; charset=utf-8\r\n\r\n\
Line 1 of the notes.\r\nLine 2 of the notes.\r\nLine 3 of the notes.\r\nLine 4 of the notes.\r\nLine 5 of the notes.\r\n\
Line 6 of the notes.\r\nLine 7 of the notes.\r\nLine 8 of the notes.\r\nLine 9 of the notes.\r\nLine 10 of the notes.\r\n\
Line 11 of the notes.\r\nLine 12 of the notes.\r\nLine 13 of the notes.\r\nLine 14 of the notes.\r\nLine 15 of the notes.\r\n\
Line 16 of the notes.\r\nLine 17 of the notes.\r\nLine 18 of the notes.\r\nLine 19 of the notes.\r\nLine 20 of the notes.\r\n\
Line 21 of the notes.\r\nLine 22 of the notes.\r\nLine 23 of the notes.\r\nLine 24 of the notes.\r\nLine 25 of the notes.\r\n\
Line 26 of the notes.\r\nLine 27 of the notes.\r\nLine 28 of the notes.\r\nLine 29 of the notes.\r\nLine 30 of the notes.\r\n\
Line 31 of the notes.\r\nLine 32 of the notes.\r\nLine 33 of the notes.\r\nLine 34 of the notes.\r\nLine 35 of the notes.\r\n\
Line 36 of the notes.\r\nLine 37 of the notes.\r\nLine 38 of the notes.\r\nLine 39 of the notes.\r\nLine 40 of the notes.\r\n\
Line 41 of the notes.\r\nLine 42 of the notes.\r\nLine 43 of the notes.\r\nLine 44 of the notes.\r\nLine 45 of the notes.\r\n\
Line 46 of the notes.\r\nLine 47 of the notes.\r\nLine 48 of the notes.\r\nLine 49 of the notes.\r\nLine 50 of the notes.\r\n\
Line 51 of the notes.\r\nLine 52 of the notes.\r\nLine 53 of the notes.\r\nLine 54 of the notes.\r\nLine 55 of the notes.\r\n\
Line 56 of the notes.\r\nLine 57 of the notes.\r\nLine 58 of the notes.\r\nLine 59 of the notes.\r\nLine 60 of the notes.\r\n";

/// Light HTML mail 1,600 px tall, taller than the reader.
const TALL_HTML: &str = "Content-Type: text/html; charset=utf-8\r\n\r\n\
<html><body style=\"margin:0;font-family:sans-serif\">\r\n\
<p>The full plan for the quarter.</p>\r\n\
<div style=\"height:1600px;background:repeating-linear-gradient(#ffffff 0px,#ffffff 40px,#e8eef8 40px,#e8eef8 80px)\"></div>\r\n\
<p>The end of the plan.</p>\r\n</body></html>\r\n";

/// Writes the roll-up threads of the first account, newer than the seed (message IDs with the plain seed):
/// "Roll-up plan", four short messages, the last two unread (18 to 21); "Read three", all read, with an empty
/// body, a body with only an attachment and a short message (22 to 24); "Tall single", one tall HTML message
/// (25); "Long four", all read: a long text, two short messages and a tall HTML message (26 to 29); "Tall preview",
/// one tall HTML message from the new sender Nia New (30).
pub fn seed_rollup(store: &Store, now: i64) -> Result<()> {
    let day = seed_day(now);
    let rows: [(u32, u64, &str, &str, At, bool, &str); 12] = [
        (
            70,
            70,
            "Roll-up plan",
            "Ann Roll <ann@example.net>",
            (0, 11, 30),
            true,
            SHORT,
        ),
        (
            71,
            70,
            "Re: Roll-up plan",
            "Ann Roll <ann@example.net>",
            (0, 11, 31),
            true,
            SHORT,
        ),
        (
            72,
            70,
            "Re: Roll-up plan",
            "Ann Roll <ann@example.net>",
            (0, 11, 32),
            false,
            SHORT,
        ),
        (
            73,
            70,
            "Re: Roll-up plan",
            "Ann Roll <ann@example.net>",
            (0, 11, 33),
            false,
            SHORT,
        ),
        (
            74,
            74,
            "Read three",
            "Ann Roll <ann@example.net>",
            (0, 11, 34),
            true,
            EMPTY,
        ),
        (
            75,
            74,
            "Re: Read three",
            "Ann Roll <ann@example.net>",
            (0, 11, 35),
            true,
            ONLY_FILE,
        ),
        (
            76,
            74,
            "Re: Read three",
            "Ann Roll <ann@example.net>",
            (0, 11, 36),
            true,
            SHORT,
        ),
        (
            77,
            77,
            "Tall single",
            "Ann Roll <ann@example.net>",
            (0, 11, 37),
            true,
            TALL_HTML,
        ),
        (
            78,
            78,
            "Long four",
            "Ann Roll <ann@example.net>",
            (0, 11, 38),
            true,
            TALL_TEXT,
        ),
        (
            79,
            78,
            "Re: Long four",
            "Ann Roll <ann@example.net>",
            (0, 11, 39),
            true,
            SHORT,
        ),
        (
            80,
            78,
            "Re: Long four",
            "Ann Roll <ann@example.net>",
            (0, 11, 40),
            true,
            SHORT,
        ),
        (
            81,
            78,
            "Re: Long four",
            "Ann Roll <ann@example.net>",
            (0, 11, 41),
            true,
            TALL_HTML,
        ),
    ];
    let accepted = SenderRow {
        accepted: true,
        ..SenderRow::default()
    };
    store.set_sender("ann@example.net", &accepted)?;
    for (uid, thread, subject, from, at, seen, content) in rows {
        let seed = Seed {
            uid,
            thread,
            from,
            to: ACCOUNT,
            subject,
            at,
            labels: &["\\Inbox"],
            flags: if seen { &["\\Seen"] } else { &[] },
            headers: "",
            content,
        };
        save(store, &seed, Mailbox::All, 9000, 100, stamp(day, at))?;
    }
    // A tall single message from a new sender, for a Gatekeeper preview.
    let nia = Seed {
        uid: 82,
        thread: 82,
        from: "Nia New <nia@example.net>",
        to: ACCOUNT,
        subject: "Tall preview",
        at: (0, 11, 42),
        labels: &["\\Inbox"],
        flags: &[],
        headers: "",
        content: TALL_HTML,
    };
    save(store, &nia, Mailbox::All, 9000, 100, stamp(day, nia.at))?;
    Ok(())
}

/// Writes one new inbox thread with a one-time code, newer than all other mail, and gives its Gmail id.
pub fn code_mail(store: &Store, now: i64) -> Result<Vec<u64>> {
    let date = DateTime::from_timestamp(now).to_rfc822();
    let raw = format!(
        "From: Example Security <security@example.org>\r\nTo: {ACCOUNT}\r\nSubject: Your sign-in code\r\n\
         Date: {date}\r\nMessage-ID: <code@example.com>\r\nMIME-Version: 1.0\r\n\
         Content-Type: text/plain; charset=utf-8\r\n\r\nYour verification code is 482913\r\n"
    );
    let msgid = 31_000;
    let accepted = SenderRow {
        accepted: true,
        ..SenderRow::default()
    };
    store.set_sender("security@example.org", &accepted)?;
    let fetched = Fetched {
        uid: 3100,
        msgid,
        thrid: msgid,
        flags: vec![],
        labels: vec!["\\Inbox".into()],
        body: Some(raw.into_bytes()),
        received: None,
    };
    sync::save(store, fetched, true, Mailbox::All)?;
    Ok(vec![msgid])
}

/// Writes one new message of a shape for the notification tests and gives its Gmail id: `preheader`, an HTML
/// mail whose preheader is padded with invisible filler; `image`, only an image; `attachment`, only a PDF;
/// `nosubject`, a text mail with no subject; `nobody`, an HTML mail whose body is not stored; `longsender`, a
/// mail whose sender name has over 120 characters; `gif`, an HTML mail from a person with an inline GIF of two
/// frames; `long`, an HTML mail from a person with over 500 KB of text, past the text limit of the renderer, so
/// the reader cuts it and says so; `stripes`, an HTML mail 4800 px tall of rounded red and blue bands of text on
/// green, with no white anywhere, so any white in it on screen is a part that did not draw. Other kinds give `Error::Invalid`.
pub fn kind_mail(store: &Store, now: i64, kind: &str) -> Result<Vec<u64>> {
    const PNG: &str = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==";
    // 8 x 8, red then green, 200 ms a frame, looping.
    const GIF: &str = "R0lGODlhCAAIAIEAAP8AAAAAAAAAAAAAACH/C05FVFNDQVBFMi4wAwEAAAAh+QQAFAAAACwAAAAACAAIAAAIDwABCBxIsKDBgwgTKkwYEAAh+QQBFAABACwAAAAACAAIAIEAoAAAAAAAAAAAAAAIDwABCBxIsKDBgwgTKkwYEAA7";
    let (subject, content) = match kind {
        "preheader" => (
            "Your package",
            format!(
                "Content-Type: text/html; charset=utf-8\r\n\r\n<html><body><div style=\"display:none\">Your package \
                 arrives today{}</div><p>Track it here</p></body></html>\r\n",
                "&#847;&zwnj;&nbsp;".repeat(150)
            ),
        ),
        "image" => (
            "Photo",
            format!(
                "Content-Type: multipart/mixed; boundary=\"b\"\r\n\r\n--b\r\nContent-Type: image/png; \
                 name=\"photo.png\"\r\nContent-Disposition: attachment; filename=\"photo.png\"\r\n\
                 Content-Transfer-Encoding: base64\r\n\r\n{PNG}\r\n--b--\r\n"
            ),
        ),
        "attachment" => (
            "Report",
            "Content-Type: multipart/mixed; boundary=\"b\"\r\n\r\n--b\r\nContent-Type: application/pdf; \
             name=\"report.pdf\"\r\nContent-Disposition: attachment; filename=\"report.pdf\"\r\n\
             Content-Transfer-Encoding: base64\r\n\r\nJVBERi0xLjQK\r\n--b--\r\n"
                .to_owned(),
        ),
        "nosubject" => (
            "",
            "Content-Type: text/plain; charset=utf-8\r\n\r\nAre you free on Friday?\r\n".to_owned(),
        ),
        "longsender" => (
            "Long sender",
            "Content-Type: text/plain; charset=utf-8\r\n\r\nThe time still shows.\r\n".to_owned(),
        ),
        "gif" => (
            "Dancing",
            format!(
                "Content-Type: multipart/related; boundary=\"b\"\r\n\r\n--b\r\nContent-Type: text/html; charset=utf-8\r\n\r\n\
                 <p>It moves.</p><img src=\"cid:anim\" width=\"64\" height=\"64\" alt=\"Dance\">\r\n--b\r\n\
                 Content-Type: image/gif\r\nContent-ID: <anim>\r\nContent-Transfer-Encoding: base64\r\n\r\n{GIF}\r\n--b--\r\n"
            ),
        ),
        "long" => (
            "Long read",
            format!(
                "Content-Type: text/html; charset=utf-8\r\n\r\n<p>{}</p>\r\n",
                "word ".repeat(101_000)
            ),
        ),
        "stripes" => (
            "Stripes",
            format!(
                "Content-Type: text/html; charset=utf-8\r\n\r\n<html><body style=\"margin:0;background:#208020;\
                 color:#ffff00\">{}</body></html>\r\n",
                (0..120)
                    .map(|i| format!(
                        "<div style=\"height:40px;overflow:hidden;border-radius:12px;background:{}\">{}</div>",
                        if i % 2 == 0 { "#c03030" } else { "#3030c0" },
                        "Band of the striped mail. ".repeat(12)
                    ))
                    .collect::<String>()
            ),
        ),
        "nobody" => (
            "Not downloaded",
            "Content-Type: text/html; charset=utf-8\r\n\r\n<p>Only the headers are stored.</p>\r\n".to_owned(),
        ),
        _ => return Err(Error::Invalid(format!("unknown new mail kind {kind}"))),
    };
    let date = DateTime::from_timestamp(now).to_rfc822();
    // "longsender" is a person with a name of over 120 characters. "nobody" is a person too, so its row is in
    // the timeline.
    let (name, address) = match kind {
        "longsender" => ("Long Sender Name ".repeat(7) + "Long", "long@example.org"),
        "nobody" => ("Nora Body".to_owned(), "nora@example.org"),
        "gif" => ("Gina Gif".to_owned(), "gina@example.org"),
        "long" => ("Lena Long".to_owned(), "lena@example.org"),
        _ => ("Parcel Post".to_owned(), "updates@parcel.example"),
    };
    let raw = format!(
        "From: {name} <{address}>\r\nTo: {ACCOUNT}\r\nSubject: {subject}\r\nDate: {date}\r\n\
         Message-ID: <kind-{kind}@example.com>\r\nMIME-Version: 1.0\r\n{content}"
    );
    let msgid = 32_000;
    let accepted = SenderRow {
        accepted: true,
        ..SenderRow::default()
    };
    store.set_sender(address, &accepted)?;
    let fetched = Fetched {
        uid: 3200,
        msgid,
        thrid: msgid,
        flags: vec![],
        labels: vec!["\\Inbox".into()],
        body: Some(raw.into_bytes()),
        received: None,
    };
    // "nobody" stores the headers only, as a message whose body the sync has not downloaded yet.
    sync::save(store, fetched, kind != "nobody", Mailbox::All)?;
    Ok(vec![msgid])
}

/// Writes one demo message with the Unix time `date`. Its Gmail ids are `msgid_base + uid` and
/// `thread_base + thread`.
fn save(
    store: &Store,
    s: &Seed,
    mailbox: Mailbox,
    msgid_base: u64,
    thread_base: u64,
    date: i64,
) -> Result<()> {
    save_received(store, s, (mailbox, msgid_base, thread_base), date, None)
}

/// [`save`] with the time Gmail received the message apart from its Date header.
fn save_received(
    store: &Store,
    s: &Seed,
    (mailbox, msgid_base, thread_base): (Mailbox, u64, u64),
    date: i64,
    received: Option<i64>,
) -> Result<()> {
    let date = DateTime::from_timestamp(date).to_rfc822();
    let raw = format!(
        "From: {}\r\nTo: {}\r\nSubject: {}\r\nDate: {date}\r\nMessage-ID: <seed{}@example.com>\r\n\
         MIME-Version: 1.0\r\n{}{}",
        s.from,
        s.to,
        s.subject,
        msgid_base + u64::from(s.uid),
        s.headers,
        s.content
    );
    let fetched = Fetched {
        uid: s.uid,
        msgid: msgid_base + u64::from(s.uid),
        thrid: thread_base + s.thread,
        flags: s.flags.iter().map(ToString::to_string).collect(),
        labels: s.labels.iter().map(ToString::to_string).collect(),
        body: Some(raw.into_bytes()),
        received,
    };
    sync::save(store, fetched, true, mailbox)
}

/// The name of the extra label when there is only one: long enough to trim in the title bar of a narrow window.
pub const LONG_LABEL: &str = "Quarterly planning and budget review for the whole team";

/// Writes `extra` inbox threads, and `extra` or `labels` archived threads, whichever is more, from distinct senders
/// into the demo mailbox of the first account. The first `labels` archived threads each get their own user label.
/// With one label, it is [`LONG_LABEL`]. UI tests use it to check large lists, a long sidebar and a long title.
pub fn seed_extra(store: &Store, extra: u32, labels: u32, now: i64) -> Result<()> {
    let first = stamp(seed_day(now), (0, 8, 30));
    store.in_tx(|| {
        for i in 0..extra + extra.max(labels) {
            let uid = 1000 + i;
            let archived = i >= extra;
            let mut tags: Vec<String> = if archived { vec![] } else { vec!["\\Inbox".into()] };
            if archived && i - extra < labels {
                tags.push(if labels == 1 { LONG_LABEL.into() } else { format!("Extra {:02}", i - extra + 1) });
            }
            // Older than the start of Gatekeeper, so no sender is new.
            let date = DateTime::from_timestamp(first - i64::from(i) * 60).to_rfc822();
            let raw = format!(
                "From: Person {i} <person{i}@example.net>\r\nTo: {ACCOUNT}\r\nSubject: Extra mail {i}\r\n\
                 Date: {date}\r\nMessage-ID: <extra{i}@example.com>\r\nMIME-Version: 1.0\r\n\
                 Content-Type: text/plain; charset=utf-8\r\n\r\nExtra body {i}.\r\n"
            );
            let fetched = Fetched {
                uid,
                msgid: 20_000 + u64::from(uid),
                thrid: 20_000 + u64::from(uid),
                flags: vec!["\\Seen".into()],
                labels: tags,
                body: Some(raw.into_bytes()),
                received: None,
            };
            sync::save(store, fetched, true, Mailbox::All)?;
        }
        Ok(())
    })
}

/// Writes `count` read inbox threads of automatic mail for the first account, so the Notifications bundle has many
/// rows. Each comes from its own sender, older than the start of Gatekeeper.
pub fn seed_notifications(store: &Store, count: u32, now: i64) -> Result<()> {
    let first = stamp(seed_day(now), (0, 7, 30));
    store.in_tx(|| {
        for i in 0..count {
            let uid = 5000 + i;
            let date = DateTime::from_timestamp(first - i64::from(i) * 60).to_rfc822();
            let raw = format!(
                "From: Alerts {i} <no-reply{i}@alerts.example>\r\nTo: {ACCOUNT}\r\nSubject: Alert {i}\r\n\
                 Date: {date}\r\nMessage-ID: <alert{i}@example.com>\r\nMIME-Version: 1.0\r\n\
                 Auto-Submitted: auto-generated\r\n\
                 Content-Type: text/plain; charset=utf-8\r\n\r\nAlert body {i}.\r\n"
            );
            let fetched = Fetched {
                uid,
                msgid: 30_000 + u64::from(uid),
                thrid: 30_000 + u64::from(uid),
                flags: vec!["\\Seen".into()],
                labels: vec!["\\Inbox".into()],
                body: Some(raw.into_bytes()),
                received: None,
            };
            sync::save(store, fetched, true, Mailbox::All)?;
        }
        Ok(())
    })
}

/// The mail of the second account. Its rows sort between the rows of the first account: Budget draft is the
/// newest People row, Build failed the oldest Notifications row. Site launch has the label "Work/Clients" of
/// the first account too, and is HTML mail that is dark by itself.
const SEEDS_2: [Seed; 3] = [
    Seed {
        uid: 1,
        thread: 1,
        from: "Ivy Moss <ivy@example.org>",
        to: ACCOUNT_2,
        subject: "Budget draft",
        at: (0, 8, 30),
        labels: &["\\Inbox"],
        flags: &[],
        headers: "",
        content: "Content-Type: text/plain; charset=utf-8\r\n\r\nHere is the first budget draft.\r\n",
    },
    Seed {
        uid: 2,
        thread: 2,
        from: "Build Bot <ci@build.example>",
        to: ACCOUNT_2,
        subject: "Build failed",
        at: (1, 14, 30),
        labels: &["\\Inbox"],
        flags: &["\\Seen"],
        headers: "Auto-Submitted: auto-generated\r\n",
        content: "Content-Type: text/plain; charset=utf-8\r\n\r\nThe nightly build failed.\r\n",
    },
    Seed {
        uid: 3,
        thread: 3,
        from: "Jon Reyes <jon@client.example>",
        to: ACCOUNT_2,
        subject: "Site launch",
        at: (1, 0, 30),
        labels: &["Work/Clients"],
        flags: &["\\Seen"],
        headers: "",
        content: DARK,
    },
];

/// Writes the demo mailbox of the second account: three messages in three threads, with Gatekeeper on.
///
/// Its message ids (1 to 3) and thread ids (101 to 103) are also ids of the first account, as with two real
/// accounts. The app must tell the rows apart by their account.
pub fn seed_second(store: &Store, now: i64) -> Result<()> {
    let day = seed_day(now);
    store.in_tx(|| {
        for s in &SEEDS_2 {
            save(store, s, Mailbox::All, 9500, 100, stamp(day, s.at))?;
        }
        Ok(())
    })?;
    store.set_gatekeeper(true, stamp(day, GATEKEEPER_START))
}

/// Converts between Unix times and the local time of Windows, with its daylight saving rules.
mod local {
    const DAY: i64 = 86_400;

    /// `SYSTEMTIME` of Windows.
    #[repr(C)]
    #[derive(Default)]
    struct SystemTime {
        year: u16,
        month: u16,
        _weekday: u16,
        day: u16,
        hour: u16,
        minute: u16,
        second: u16,
        _ms: u16,
    }

    #[cfg(windows)]
    #[link(name = "kernel32")]
    unsafe extern "system" {
        fn SystemTimeToTzSpecificLocalTime(
            zone: *const std::ffi::c_void,
            utc: *const SystemTime,
            local: *mut SystemTime,
        ) -> i32;
        fn TzSpecificLocalTimeToSystemTime(
            zone: *const std::ffi::c_void,
            local: *const SystemTime,
            utc: *mut SystemTime,
        ) -> i32;
    }

    /// Gives the local date (days since 1970-01-01) and the local hour of a Unix time.
    pub(super) fn date_hour(unix: i64) -> (i64, u16) {
        let local = convert(&system(unix), true);
        (days(&local), local.hour)
    }

    /// Gives the Unix time of a local wall time on a local date (days since 1970-01-01).
    pub(super) fn unix(day: i64, hour: u16, minute: u16) -> i64 {
        let local = SystemTime {
            hour,
            minute,
            ..system(day * DAY)
        };
        let utc = convert(&local, false);
        days(&utc) * DAY
            + i64::from(utc.hour) * 3600
            + i64::from(utc.minute) * 60
            + i64::from(utc.second)
    }

    /// Converts UTC to local time, or local time to UTC. Without Windows, or when Windows fails, the time stays.
    fn convert(time: &SystemTime, to_local: bool) -> SystemTime {
        #[cfg(windows)]
        {
            let mut out = SystemTime::default();
            let zone = std::ptr::null();
            // SAFETY: both pointers point to live structs of the Windows layout. A null zone is the current zone.
            let done = unsafe {
                if to_local {
                    SystemTimeToTzSpecificLocalTime(zone, time, &mut out)
                } else {
                    TzSpecificLocalTimeToSystemTime(zone, time, &mut out)
                }
            };
            if done != 0 {
                return out;
            }
        }
        #[cfg(not(windows))]
        let _ = to_local;
        SystemTime {
            year: time.year,
            month: time.month,
            day: time.day,
            hour: time.hour,
            minute: time.minute,
            second: time.second,
            ..SystemTime::default()
        }
    }

    /// Gives the UTC calendar time of a Unix time.
    fn system(unix: i64) -> SystemTime {
        let secs = unix.rem_euclid(DAY);
        let (year, month, day) = civil(unix.div_euclid(DAY));
        SystemTime {
            year: year as u16,
            month: month as u16,
            day: day as u16,
            hour: (secs / 3600) as u16,
            minute: (secs % 3600 / 60) as u16,
            second: (secs % 60) as u16,
            ..SystemTime::default()
        }
    }

    /// Gives the days since 1970-01-01 of the date of a calendar time (the algorithm of Howard Hinnant).
    fn days(time: &SystemTime) -> i64 {
        let (month, day) = (i64::from(time.month), i64::from(time.day));
        let year = i64::from(time.year) - i64::from(month <= 2);
        let era = year.div_euclid(400);
        let yoe = year - era * 400;
        let doy = (153 * (if month > 2 { month - 3 } else { month + 9 }) + 2) / 5 + day - 1;
        let doe = yoe * 365 + yoe / 4 - yoe / 100 + doy;
        era * 146_097 + doe - 719_468
    }

    /// Gives the year, the month and the day of a count of days since 1970-01-01.
    fn civil(days: i64) -> (i64, i64, i64) {
        let z = days + 719_468;
        let era = z.div_euclid(146_097);
        let doe = z - era * 146_097;
        let yoe = (doe - doe / 1460 + doe / 36_524 - doe / 146_096) / 365;
        let doy = doe - (365 * yoe + yoe / 4 - yoe / 100);
        let mp = (5 * doy + 2) / 153;
        let day = doy - (153 * mp + 2) / 5 + 1;
        let month = if mp < 10 { mp + 3 } else { mp - 9 };
        (yoe + era * 400 + i64::from(month <= 2), month, day)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::model::View;

    #[test]
    fn seed_fills_every_view() {
        let store = Store::open_in_memory().unwrap();
        seed(&store).unwrap();
        let now = unix_now();
        assert_eq!(store.list(&View::Smart, now).unwrap().len(), 7);
        assert_eq!(store.new_sender_count(now).unwrap(), 1);
        assert_eq!(store.list(&View::Snoozed, now).unwrap().len(), 1);
        assert!(store.list(&View::Done, now).unwrap().is_empty());
        assert_eq!(store.labels().unwrap().len(), 2);
        assert_eq!(store.list(&View::Spam, now).unwrap().len(), 1);
        let drafts = store.list(&View::Drafts, now).unwrap();
        let to: Vec<&str> = drafts.iter().map(|d| d.to[0].as_str()).collect();
        assert_eq!(to, ["Alice Park", "Bob Stone"]);
    }

    #[test]
    fn extra_seed_adds_rows_and_labels() {
        let store = Store::open_in_memory().unwrap();
        seed(&store).unwrap();
        seed_extra(&store, 0, 5, unix_now()).unwrap();
        let now = unix_now();
        let smart = store.list(&View::Smart, now).unwrap().len();
        let done = store.list(&View::Done, now).unwrap().len();
        assert_eq!(store.labels().unwrap().len(), 7);

        seed_extra(&store, 30, 0, unix_now()).unwrap();
        assert_eq!(store.list(&View::Smart, now).unwrap().len(), smart + 30);
        assert_eq!(store.list(&View::Done, now).unwrap().len(), done + 30);
    }

    #[test]
    fn one_extra_label_has_a_long_name() {
        let store = Store::open_in_memory().unwrap();
        seed(&store).unwrap();
        seed_extra(&store, 0, 1, unix_now()).unwrap();
        let labels = store.labels().unwrap();
        assert!(
            labels.iter().any(|label| label.name == LONG_LABEL),
            "{labels:?}"
        );
    }

    #[test]
    fn notifications_seed_fills_the_bundle() {
        use crate::model::Section;
        let store = Store::open_in_memory().unwrap();
        seed(&store).unwrap();
        let now = unix_now();
        let count = |store: &Store| {
            store
                .list(&View::Smart, now)
                .unwrap()
                .iter()
                .filter(|row| row.section == Some(Section::Notifications))
                .count()
        };
        let before = count(&store);
        seed_notifications(&store, 20, now).unwrap();
        assert_eq!(count(&store), before + 20);
    }

    #[test]
    fn local_times_round_trip_on_every_day_of_a_year() {
        // 2026-01-01 to 2026-12-31 holds both daylight saving changes of the zone of this PC, if it has them.
        for day in 20_454..20_819 {
            for (hour, minute) in [(0, 30), (1, 30), (8, 30), (10, 30), (12, 0), (23, 30)] {
                let unix = local::unix(day, hour, minute);
                assert_eq!(
                    local::date_hour(unix),
                    (day, hour),
                    "day {day} {hour}:{minute}"
                );
            }
        }
    }

    #[test]
    fn seed_day_is_the_last_local_noon() {
        let day = 20_454;
        assert_eq!(seed_day(local::unix(day, 12, 0)), day);
        assert_eq!(seed_day(local::unix(day, 23, 59)), day);
        assert_eq!(seed_day(local::unix(day, 11, 59)), day - 1);
        assert_eq!(seed_day(local::unix(day, 0, 30)), day - 1);
    }

    #[test]
    fn seed_mail_is_never_after_now() {
        let now = local::unix(20_454, 12, 0);
        let newest = SEEDS.iter().map(|s| stamp(seed_day(now), s.at)).max();
        assert_eq!(newest, Some(local::unix(20_454, 10, 30)));
        assert!(newest < Some(now));
    }

    #[test]
    fn second_seed_ids_collide_with_first() {
        let store = Store::open_in_memory().unwrap();
        seed_second(&store, unix_now()).unwrap();
        let smart = store.list(&View::Smart, unix_now()).unwrap();
        let ids: Vec<i64> = smart.iter().map(|s| s.id).collect();
        assert_eq!(ids, [1, 2]);
        assert_eq!(smart[0].thread_id, 101);
        assert_eq!(store.new_sender_count(unix_now()).unwrap(), 0);
        assert_eq!(store.labels().unwrap().len(), 1);
    }
}
