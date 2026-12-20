//! Google contacts of an account: the People API sync and the own profile photo. The service runs the Google
//! sign-in, and the account keeps the access token.
//!
//! People API: <https://developers.google.com/people/api/rest/v1/people.connections/list> and
//! <https://developers.google.com/people/api/rest/v1/otherContacts/list>.

use crate::account::{Account, Env, GOOGLE_STATE as STATE};
use crate::creds::GOOGLE_SERVICE;
use crate::model::{Error, Result};
use crate::oauth;
use crate::photos::Photos;
use crate::service::lock;
use crate::store::Contact;
use crate::sync::unix_now_ms;
use serde_json::{Value, json};
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::{Arc, Mutex};
use std::thread;
use std::time::Duration;

/// Setting of the client ID of the Google OAuth client of older versions. Every account had a copy. The start moves it to
/// the app settings.
pub(crate) const CLIENT_ID: &str = "google_client_id";

/// Setting of the time of the last contacts sync, in Unix milliseconds.
const SYNCED_AT: &str = "contacts_synced_at";

/// Largest reply page of the People API.
const PAGE_REPLY: usize = 16 * 1024 * 1024;

/// A list of the People API that the sync reads.
struct Source {
    /// URL path after the People API base.
    path: &'static str,
    /// Query parameter that selects the fields.
    fields: &'static str,
    /// Name of the list in the reply.
    list: &'static str,
    /// Start of the resource names of the list.
    prefix: &'static str,
    /// Setting of the sync token.
    token: &'static str,
}

const SOURCES: [Source; 2] = [
    Source {
        path: "/people/me/connections",
        fields: "personFields",
        list: "connections",
        prefix: "people/",
        token: "contacts_sync_token",
    },
    Source {
        path: "/otherContacts",
        fields: "readMask",
        list: "otherContacts",
        prefix: "otherContacts/",
        token: "other_contacts_sync_token",
    },
];

/// Reads one person of the People API.
fn contact(person: &Value) -> Contact {
    let texts = |list: &str, field: &str| -> Vec<String> {
        person[list]
            .as_array()
            .into_iter()
            .flatten()
            .filter_map(|v| v[field].as_str().map(str::to_owned))
            .collect()
    };
    Contact {
        resource: person["resourceName"].as_str().unwrap_or_default().into(),
        name: texts("names", "displayName")
            .into_iter()
            .next()
            .unwrap_or_default(),
        emails: texts("emailAddresses", "value"),
        photo_url: person["photos"]
            .as_array()
            .into_iter()
            .flatten()
            .find(|p| !p["default"].as_bool().unwrap_or(false))
            .and_then(|p| p["url"].as_str().map(str::to_owned)),
        deleted: person["metadata"]["deleted"].as_bool().unwrap_or(false),
    }
}

/// The Google contacts of all accounts, and the Google sign-in that waits.
pub(crate) struct Google {
    pub(crate) env: Arc<Env>,
    photos: Arc<Photos>,
    /// Time between two contacts syncs.
    interval: Duration,
    /// The Google sign-in that waits: its number, and the account that it names. A new sign-in or a sign-out of
    /// that account changes it, so the old one stops.
    sign_in: Mutex<(u64, Option<u32>)>,
    next_sign_in: AtomicU64,
    closed: AtomicBool,
}

impl Google {
    pub(crate) fn new(env: Arc<Env>, photos: Arc<Photos>, interval: Duration) -> Google {
        Google {
            env,
            photos,
            interval,
            sign_in: Mutex::new((0, None)),
            next_sign_in: AtomicU64::new(1),
            closed: AtomicBool::new(false),
        }
    }

    /// Stops the sign-ins that wait. No event goes out after this.
    pub(crate) fn close(&self) {
        self.closed.store(true, Ordering::SeqCst);
    }

    /// Sends an event, except after `close`.
    pub(crate) fn event(&self, event: &Value) {
        if !self.closed.load(Ordering::SeqCst) {
            (self.env.events)(&event.to_string());
        }
    }

    /// Sends the event `contacts_status`.
    pub(crate) fn emit(&self, account: &Account, state: &str, error: Option<&Error>) {
        let mut event =
            json!({"event": "contacts_status", "account": account.number(), "state": state});
        if let Some(error) = error {
            event["error"] = json!(error);
        }
        self.event(&event);
    }

    /// Notes a new Google sign-in, which stops the one that waits. Gives its number.
    pub(crate) fn begin_sign_in(&self, account: Option<u32>) -> u64 {
        let number = self.next_sign_in.fetch_add(1, Ordering::SeqCst);
        *lock(&self.sign_in) = (number, account);
        number
    }

    /// True when the sign-in `number` must stop: the service closed, or a new sign-in or a sign-out came.
    pub(crate) fn sign_in_canceled(&self, number: u64) -> bool {
        self.closed.load(Ordering::SeqCst) || lock(&self.sign_in).0 != number
    }

    /// Stops the sign-in that waits when it names `account`.
    pub(crate) fn cancel_sign_in(&self, account: u32) {
        let mut sign_in = lock(&self.sign_in);
        if sign_in.1 == Some(account) {
            *sign_in = (0, None);
        }
    }

    /// Gives the contacts state of an account: `off`, `connected` or `reconnect`.
    pub(crate) fn state(&self, account: &Account) -> String {
        account
            .with_store(|s| s.setting(STATE))
            .ok()
            .flatten()
            .filter(|s| !s.is_empty())
            .unwrap_or_else(|| "off".into())
    }

    /// Gets the Google profile of an access token: `email`, `email_verified` and `picture`.
    pub(crate) fn userinfo(&self, access: &str) -> Result<Value> {
        let http = self
            .env
            .http
            .as_ref()
            .ok_or_else(|| Error::Network("offline".into()))?;
        let response = http
            .get(&self.env.google.userinfo)
            .bearer_auth(access)
            .send()
            .map_err(oauth::network)?;
        let status = response.status();
        let bytes = oauth::read_capped(response, oauth::SMALL_REPLY)?;
        if !status.is_success() {
            return Err(Error::Auth(format!(
                "Google refused the profile request (status {}).",
                status.as_u16()
            )));
        }
        serde_json::from_slice(&bytes)
            .map_err(|_| Error::Protocol("Google sent a bad profile.".into()))
    }

    /// Asks every account with a Google sign-in or contacts to sign in again. The tokens belong to the old OAuth
    /// client.
    pub(crate) fn client_changed(&self, accounts: &[Arc<Account>]) {
        for account in accounts {
            account.client_changed();
        }
    }

    /// Deletes the refresh token, the contacts, the sync state and the own photo of an account, and asks Google to
    /// revoke the token. The sign-out runs it.
    pub(crate) fn disconnect(&self, account: &Account) -> Result<()> {
        self.cancel_sign_in(account.number());
        account.forget_token();
        // The state goes first. A sync that runs checks it after it wrote the photo.
        account.with_store(|store| {
            store.in_tx(|| {
                store.clear_contacts()?;
                for key in [STATE, SYNCED_AT, SOURCES[0].token, SOURCES[1].token] {
                    store.set_setting(key, "")?;
                }
                Ok(())
            })
        })?;
        self.photos.forget(account.email(), account.email());
        let refresh = self.env.creds.get_in(GOOGLE_SERVICE, account.email())?;
        self.env.creds.delete_in(GOOGLE_SERVICE, account.email())?;
        if let (Some(refresh), Some(http)) = (refresh, self.env.http.clone()) {
            let endpoints = self.env.google.clone();
            // Not on the thread of the call: the request can take up to the HTTP timeout.
            let _ = thread::Builder::new()
                .name("mail-google-revoke".into())
                .spawn(move || oauth::revoke(&http, &endpoints, &refresh));
        }
        Ok(())
    }

    /// Gets a JSON reply of a Google API (People or Gmail). A 401 reply gets a new access token and tries once more.
    pub(crate) fn get(&self, account: &Account, url: &reqwest::Url) -> Result<(u16, Value)> {
        let http = self
            .env
            .http
            .as_ref()
            .ok_or_else(|| Error::Network("offline".into()))?;
        let mut rejected: Option<String> = None;
        loop {
            let token = account.access_token(rejected.as_deref())?;
            let response = http
                .get(url.clone())
                .bearer_auth(&token)
                .send()
                .map_err(oauth::network)?;
            let status = response.status().as_u16();
            if status == 401 && rejected.is_none() {
                rejected = Some(token);
                continue;
            }
            let bytes = oauth::read_capped(response, PAGE_REPLY)?;
            return Ok((
                status,
                serde_json::from_slice(&bytes).unwrap_or(Value::Null),
            ));
        }
    }

    /// Syncs the contacts of an account when it is connected and the last sync is older than the interval.
    /// An error waits for the next try. A refused token already set the state `reconnect`.
    pub(crate) fn sync_if_due(&self, account: &Account) {
        if self.state(account) != "connected" {
            return;
        }
        let last: i64 = account
            .with_store(|s| s.setting(SYNCED_AT))
            .ok()
            .flatten()
            .and_then(|v| v.parse().ok())
            .unwrap_or(0);
        if unix_now_ms() - last >= self.interval.as_millis() as i64 {
            let _ = self.sync(account);
        }
    }

    /// Syncs the own profile photo, the contacts and the other contacts of an account.
    pub(crate) fn sync(&self, account: &Account) -> Result<()> {
        let token = account.access_token(None)?;
        let email = account.email().to_lowercase();
        if let Some(picture) = self
            .userinfo(&token)
            .ok()
            .and_then(|p| p["picture"].as_str().map(str::to_owned))
        {
            self.photos.save_url(account.email(), &email, &picture);
            // A disconnect during the sync must not bring the photo back.
            if self.state(account) != "connected" {
                self.photos.forget(account.email(), &email);
            }
        }
        for source in &SOURCES {
            self.sync_source(account, source)?;
        }
        account.with_store(|s| s.set_setting(SYNCED_AT, &unix_now_ms().to_string()))
    }

    /// Syncs one list. With a sync token, only the changes come. An expired sync token gives a full sync.
    fn sync_source(&self, account: &Account, source: &Source) -> Result<()> {
        let mut token = account
            .with_store(|s| s.setting(source.token))?
            .filter(|t| !t.is_empty());
        loop {
            match self.fetch(account, source, token.as_deref())? {
                Some((contacts, next)) => {
                    return account.with_store(|store| {
                        store.in_tx(|| {
                            if store.setting(STATE)?.as_deref() != Some("connected") {
                                return Ok(());
                            }
                            store.apply_contacts(source.prefix, token.is_none(), &contacts)?;
                            store.set_setting(source.token, &next)
                        })
                    });
                }
                None if token.is_some() => token = None,
                None => return Err(Error::Protocol("Google refused the contacts list.".into())),
            }
        }
    }

    /// Reads all pages of one list. Gives the contacts and the next sync token, or `None` when the sync token
    /// expired.
    fn fetch(
        &self,
        account: &Account,
        source: &Source,
        sync_token: Option<&str>,
    ) -> Result<Option<(Vec<Contact>, String)>> {
        let base = format!("{}{}", self.env.google.people, source.path);
        let mut contacts = Vec::new();
        let mut page: Option<String> = None;
        loop {
            let mut url = reqwest::Url::parse(&base)
                .map_err(|e| Error::Invalid(format!("bad People API address: {e}")))?;
            {
                let mut query = url.query_pairs_mut();
                query
                    .append_pair(source.fields, "names,emailAddresses,photos")
                    .append_pair("pageSize", "1000")
                    .append_pair("requestSyncToken", "true");
                if let Some(token) = sync_token {
                    query.append_pair("syncToken", token);
                }
                if let Some(page) = &page {
                    query.append_pair("pageToken", page);
                }
            }
            let (status, reply) = self.get(account, &url)?;
            let expired = status == 410
                || (status == 400 && reply.to_string().contains("EXPIRED_SYNC_TOKEN"));
            if expired && sync_token.is_some() {
                return Ok(None);
            }
            if status != 200 {
                return Err(Error::Protocol(format!(
                    "Google refused the contacts request (status {status}). Check that the People API is on in \
                     your Google Cloud project."
                )));
            }
            contacts.extend(
                reply[source.list]
                    .as_array()
                    .into_iter()
                    .flatten()
                    .map(contact),
            );
            match reply["nextPageToken"].as_str() {
                Some(next) if !next.is_empty() => page = Some(next.to_owned()),
                _ => {
                    let next = reply["nextSyncToken"].as_str().unwrap_or_default();
                    return Ok(Some((contacts, next.to_owned())));
                }
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn reads_person_without_default_photo() {
        let person = json!({
            "resourceName": "people/c1",
            "names": [{"displayName": "Ann Lee"}],
            "emailAddresses": [{"value": "ann@a.com"}, {"value": "ann@b.com"}],
            "photos": [{"url": "d", "default": true}, {"url": "p"}],
        });
        let c = contact(&person);
        assert_eq!(c.name, "Ann Lee");
        assert_eq!(c.emails, ["ann@a.com", "ann@b.com"]);
        assert_eq!(c.photo_url.as_deref(), Some("p"));
        assert!(!c.deleted);
        assert!(contact(&json!({"metadata": {"deleted": true}})).deleted);
    }
}
