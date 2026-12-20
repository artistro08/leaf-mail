//! Signatures of an account. A Google account gets its Gmail signatures from the sendAs list of the Gmail API. An
//! app-password account has one plain-text signature that the user types in Settings.
//!
//! Signature HTML is untrusted: anyone with access to the Gmail account can set it. The core sanitizes it once, at
//! the fetch, with an allowlist, and keeps only the result. The app gets the sanitized HTML to show the signature in
//! the editor. An edited signature comes back as part of the body HTML, which the core puts through
//! the same allowlist.
//!
//! Gmail API: <https://developers.google.com/workspace/gmail/api/reference/rest/v1/users.settings.sendAs/list>.

use crate::account::Account;
use crate::compose::{Signature, to_html};
use crate::model::{Error, Result};
use crate::people::Google;
use crate::store::Store;
use crate::sync::unix_now_ms;
use ammonia::UrlRelative;
use serde::{Deserialize, Serialize};
use serde_json::{Value, json};
use std::borrow::Cow;
use std::collections::{HashMap, HashSet};
use std::time::Duration;

/// The OAuth scope that reads the sendAs list.
pub(crate) const SCOPE: &str = "https://www.googleapis.com/auth/gmail.settings.basic";

/// The name of the signature of an app-password account.
pub(crate) const LOCAL: &str = "local";

/// Setting of the sanitized sendAs entries, as JSON.
const ENTRIES: &str = "signatures";

/// Setting of the plain-text signature of an app-password account.
const TEXT: &str = "signature_text";

/// Setting of the scope state: `granted`, `needs_scope`, or empty when it is not known.
const SCOPE_STATE: &str = "signature_scope";

/// Setting of the error text of the last fetch, or empty when it worked. A missing scope is not an error.
const FAILED: &str = "signatures_failed";

/// Setting of the time of the last fetch, in Unix milliseconds.
const SYNCED_AT: &str = "signatures_synced_at";

/// Setting of the version of the sanitizer rules of the stored signatures. Version 2 keeps `http` images. A store with
/// an older version gets its signatures again once.
const RULES: &str = "signatures_rules";

/// The version of the sanitizer rules. See `RULES`.
const RULES_VERSION: &str = "2";

/// One sendAs entry, as the store keeps it.
#[derive(Serialize, Deserialize)]
struct Entry {
    send_as: String,
    name: String,
    default: bool,
    /// Sanitized HTML.
    html: String,
    text: String,
}

/// Gives the scope state of a token reply: `granted` or `needs_scope`, or empty when the reply has no `scope`.
pub(crate) fn scope_state(scope: Option<&str>) -> &'static str {
    match scope {
        Some(scope) if scope.split_whitespace().any(|s| s == SCOPE) => "granted",
        Some(_) => "needs_scope",
        None => "",
    }
}

/// Keeps the scope state of a token reply. A reply without `scope` changes nothing.
pub(crate) fn note_scope(store: &Store, scope: Option<&str>) -> Result<()> {
    match scope_state(scope) {
        "" => Ok(()),
        state => store.set_setting(SCOPE_STATE, state),
    }
}

/// Clears the scope state, for a new sign-in. `note_scope` then sets it from the token reply.
pub(crate) fn forget_scope(store: &Store) -> Result<()> {
    store.set_setting(SCOPE_STATE, "")
}

/// Makes safe HTML from signature HTML with the allowlist of the spec. Elements that run code or load content go
/// with their content. Links keep only `http`, `https` and `mailto`. Images keep only `http`, `https` and `data:` PNG,
/// GIF, JPEG and WebP. `style` loses each declaration that can load content.
pub(crate) fn sanitize(html: &str) -> String {
    let tags = HashSet::from([
        "a",
        "b",
        "strong",
        "i",
        "em",
        "u",
        "s",
        "br",
        "p",
        "div",
        "span",
        "font",
        "img",
        "table",
        "thead",
        "tbody",
        "tr",
        "td",
        "th",
        "ul",
        "ol",
        "li",
        "blockquote",
        "hr",
        "h1",
        "h2",
        "h3",
        "h4",
        "h5",
        "h6",
        "small",
        "sup",
        "sub",
        "center",
    ]);
    let attributes = HashSet::from([
        "alt",
        "width",
        "height",
        "align",
        "valign",
        "color",
        "size",
        "face",
        "border",
        "cellpadding",
        "cellspacing",
        "bgcolor",
        "style",
    ]);
    let removed = HashSet::from([
        "script", "style", "iframe", "object", "embed", "svg", "math", "noscript", "template",
    ]);
    ammonia::Builder::default()
        .tags(tags)
        .clean_content_tags(removed)
        .generic_attributes(attributes)
        .tag_attributes(HashMap::from([
            ("a", HashSet::from(["href"])),
            ("img", HashSet::from(["src"])),
        ]))
        .url_schemes(HashSet::from(["http", "https", "mailto", "data"]))
        .url_relative(UrlRelative::Deny)
        .attribute_filter(|element, attribute, value| match (element, attribute) {
            ("a", "href") => link(value).then_some(Cow::Borrowed(value)),
            ("img", "src") => image_source(value).then_some(Cow::Borrowed(value)),
            (_, "style") => Some(Cow::Owned(clean_style(value))),
            _ => Some(Cow::Borrowed(value)),
        })
        .clean(html)
        .to_string()
}

/// True for an `http`, `https` or `mailto` link. The scheme comes from the URL parser, as a browser reads it, so
/// control characters and line breaks cannot hide a `data:` or `javascript:` scheme.
fn link(url: &str) -> bool {
    reqwest::Url::parse(url).is_ok_and(|u| ["http", "https", "mailto"].contains(&u.scheme()))
}

/// True for an `http` or `https` image, or a `data:` PNG, GIF, JPEG or WebP image. The signature is the user's own
/// content, and Gmail shows its `http` images too.
fn image_source(url: &str) -> bool {
    let Ok(url) = reqwest::Url::parse(url) else {
        return false;
    };
    match url.scheme() {
        "http" | "https" => true,
        "data" => url
            .path()
            .to_ascii_lowercase()
            .strip_prefix("image/")
            .is_some_and(|rest| {
                ["png", "gif", "jpeg", "webp"].iter().any(|t| {
                    rest.strip_prefix(t)
                        .is_some_and(|r| r.starts_with([';', ',']))
                })
            }),
        _ => false,
    }
}

/// Removes each declaration of a `style` value that can load content or run code. A declaration with an escape or a
/// comment goes too, because these can hide the words.
fn clean_style(style: &str) -> String {
    style
        .split(';')
        .filter(|declaration| {
            let plain: String = declaration
                .chars()
                .filter(|c| !c.is_whitespace())
                .collect::<String>()
                .to_ascii_lowercase();
            !(plain.contains('\\')
                || plain.contains("/*")
                || [
                    "url(",
                    "image(",
                    "image-set(",
                    "cross-fade(",
                    "expression(",
                    "@import",
                    "behavior",
                ]
                .iter()
                .any(|word| plain.contains(word)))
        })
        .collect::<Vec<_>>()
        .join(";")
}

/// Reads the stored entries of an account.
fn entries(store: &Store) -> Result<Vec<Entry>> {
    Ok(store
        .setting(ENTRIES)?
        .and_then(|json| serde_json::from_str(&json).ok())
        .unwrap_or_default())
}

/// True when the stored scope state of the account is `needs_scope`.
fn needs_scope(account: &Account) -> bool {
    account
        .with_store(|s| s.setting(SCOPE_STATE))
        .ok()
        .flatten()
        .as_deref()
        == Some("needs_scope")
}

/// Gives the signature state of an account: `ok`, `needs_scope` or `error`. An app-password account is always `ok`.
fn state(account: &Account) -> Result<&'static str> {
    if !account.oauth() {
        return Ok("ok");
    }
    if needs_scope(account) {
        return Ok("needs_scope");
    }
    Ok(match error(account)? {
        Some(_) => "error",
        None => "ok",
    })
}

/// The error text of the last fetch, or `None`.
fn error(account: &Account) -> Result<Option<String>> {
    Ok(account
        .with_store(|s| s.setting(FAILED))?
        .filter(|e| !e.is_empty()))
}

/// Gives the `signatures` reply: `{source, state, error, items: [{send_as, name, default, text, html}]}`. `html` is the
/// sanitized HTML of a Gmail signature, or null for the plain-text signature of an app-password account. `error` is
/// the text of the last failed fetch, or null.
pub(crate) fn list(account: &Account) -> Result<Value> {
    let state = state(account)?;
    if !account.oauth() {
        let text = account.with_store(|s| s.setting(TEXT))?.unwrap_or_default();
        let items = match text.trim().is_empty() {
            true => vec![],
            false => vec![json!({"send_as": LOCAL, "name": "", "default": true, "text": text})],
        };
        return Ok(json!({"source": "local", "state": state, "items": items}));
    }
    let items: Vec<Value> = account
        .with_store(entries)?
        .into_iter()
        .map(
            |e| json!({"send_as": e.send_as, "name": e.name, "default": e.default, "text": e.text, "html": e.html}),
        )
        .collect();
    Ok(json!({"source": "gmail", "state": state, "error": error(account)?, "items": items}))
}

/// Saves the plain-text signature of an app-password account.
pub(crate) fn set_text(account: &Account, text: &str) -> Result<()> {
    account.with_store(|s| s.set_setting(TEXT, text))
}

/// Gives the stored signature `send_as` of an account: a sendAs address of a Google account, or `local`. An unknown
/// name gives `None`, so the message goes without a signature.
pub(crate) fn lookup(account: &Account, send_as: &str) -> Result<Option<Signature>> {
    if send_as == LOCAL {
        let text = account.with_store(|s| s.setting(TEXT))?.unwrap_or_default();
        let text = text.replace("\r\n", "\n").replace('\r', "\n");
        return Ok((!text.trim().is_empty()).then(|| Signature {
            send_as: LOCAL.into(),
            html: to_html(&text),
            text,
        }));
    }
    Ok(account
        .with_store(entries)?
        .into_iter()
        .find(|e| e.send_as == send_as)
        .map(|e| Signature {
            send_as: e.send_as,
            text: e.text,
            html: e.html,
        }))
}

impl Google {
    /// Gets the sendAs list of a Google account, sanitizes the signatures and stores them, then sends the event
    /// `signatures_status`. A token without the scope, or a 403 `insufficientPermissions`, gives the state
    /// `needs_scope`. The mail of the account never stops for it, and the account does not go to `reconnect`.
    pub(crate) fn refresh_signatures(&self, account: &Account) -> Result<()> {
        if !account.oauth() || account.reconnecting() {
            return Ok(());
        }
        if needs_scope(account) {
            return Ok(());
        }
        let before = state(account)?;
        let mut changed = false;
        let url = reqwest::Url::parse(&format!(
            "{}/users/me/settings/sendAs",
            self.env.google.gmail
        ))
        .map_err(|e| Error::Invalid(format!("bad Gmail API address: {e}")))?;
        let result = match self.get(account, &url) {
            // The account must sign in again. Its own state shows that.
            Err(Error::Auth(_)) if account.reconnecting() => return Ok(()),
            Err(e) => Err(e),
            Ok((200, reply)) => {
                let entries: Vec<Entry> = reply["sendAs"]
                    .as_array()
                    .into_iter()
                    .flatten()
                    .filter_map(|e| {
                        let html = sanitize(e["signature"].as_str().unwrap_or_default());
                        Some(Entry {
                            send_as: e["sendAsEmail"].as_str()?.to_owned(),
                            name: e["displayName"].as_str().unwrap_or_default().to_owned(),
                            default: e["isDefault"].as_bool().unwrap_or(false),
                            text: mail_parser::html_to_text(&html).trim().to_owned(),
                            html,
                        })
                    })
                    .collect();
                let json = serde_json::to_string(&entries)?;
                changed = account.with_store(|s| s.setting(ENTRIES))?.as_deref() != Some(&json);
                account.with_store(|store| {
                    store.in_tx(|| {
                        store.set_setting(ENTRIES, &json)?;
                        store.set_setting(SCOPE_STATE, "granted")?;
                        store.set_setting(FAILED, "")?;
                        store.set_setting(RULES, RULES_VERSION)?;
                        store.set_setting(SYNCED_AT, &unix_now_ms().to_string())
                    })
                })?;
                Ok("ok")
            }
            Ok((403, reply))
                if ["insufficientPermissions", "ACCESS_TOKEN_SCOPE_INSUFFICIENT"]
                    .iter()
                    .any(|r| reply.to_string().contains(r)) =>
            {
                account.with_store(|s| s.set_setting(SCOPE_STATE, "needs_scope"))?;
                Ok("needs_scope")
            }
            Ok((status, _)) => Err(Error::Protocol(format!(
                "Gmail refused the signatures request (status {status}). Check that the Gmail API is on in your \
                 Google Cloud project."
            ))),
        };
        let after = match &result {
            Ok(state) => state,
            // The next try waits for the next interval (a day), as after a fetch that worked.
            Err(e) => {
                account.with_store(|s| {
                    s.in_tx(|| {
                        s.set_setting(FAILED, &e.to_string())?;
                        s.set_setting(RULES, RULES_VERSION)?;
                        s.set_setting(SYNCED_AT, &unix_now_ms().to_string())
                    })
                })?;
                "error"
            }
        };
        // Only a change goes to the app, so a failure every day does not rebuild Settings.
        if after != before || changed {
            self.signatures_event(account, after);
        }
        result.map(|_| ())
    }

    /// Gets the signatures of a Google account when the last fetch is older than `interval`, or when the stored
    /// signatures have older sanitizer rules. The contacts thread runs it. An error waits for the next try.
    pub(crate) fn signatures_if_due(&self, account: &Account, interval: Duration) {
        if !account.oauth() || account.reconnecting() || needs_scope(account) {
            return;
        }
        let setting = |key| account.with_store(|s| s.setting(key)).ok().flatten();
        let last: i64 = setting(SYNCED_AT).and_then(|v| v.parse().ok()).unwrap_or(0);
        let old_rules = setting(RULES).as_deref() != Some(RULES_VERSION);
        if old_rules || unix_now_ms() - last >= interval.as_millis() as i64 {
            let _ = self.refresh_signatures(account);
        }
    }

    /// Sends the event `signatures_status`.
    fn signatures_event(&self, account: &Account, state: &str) {
        self.event(
            &json!({"event": "signatures_status", "account": account.number(), "state": state}),
        );
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn scope_state_reads_the_token_reply() {
        assert_eq!(scope_state(Some(&format!("openid {SCOPE}"))), "granted");
        assert_eq!(
            scope_state(Some("https://mail.google.com/ openid")),
            "needs_scope"
        );
        assert_eq!(scope_state(None), "");
    }

    #[test]
    fn style_loses_only_unsafe_declarations() {
        assert_eq!(
            clean_style("color: red; background: URL(https://t.example/p); width: 1px"),
            "color: red; width: 1px"
        );
        assert_eq!(clean_style("background: u\\72l(x)"), "");
        assert_eq!(clean_style("width: expression(alert(1))"), "");
    }

    #[test]
    fn images_keep_only_web_and_data_pictures() {
        assert!(image_source("https://x.example/logo.png"));
        assert!(image_source("http://x.example/logo.png"));
        assert!(image_source("data:image/png;base64,AA=="));
        assert!(!image_source("ftp://x.example/logo.png"));
        assert!(!image_source("data:image/svg+xml;base64,AA=="));
        assert!(!image_source("data:text/html,<b>"));
    }

    #[test]
    fn sanitize_keeps_http_images() {
        let html = sanitize(concat!(
            "<img src=\"http://example.com/logo.png\">",
            "<img src=\"javascript:alert(1)\">",
            "<img src=\"ftp://example.com/a.png\">",
            "<img src=\"data:image/svg+xml;base64,AA==\">",
        ));

        assert!(
            html.contains("src=\"http://example.com/logo.png\""),
            "{html}"
        );
        for gone in ["javascript:", "ftp:", "svg"] {
            assert!(!html.contains(gone), "{gone} in {html}");
        }
    }
}
