//! Storage of the app passwords, the Google refresh tokens and the Google client secret.

use crate::model::{Error, Result};
use serde::Deserialize;
use std::collections::HashMap;
use std::sync::Mutex;

/// Service name of the app password entries in Windows Credential Manager. The user name is the email address.
const SERVICE: &str = "Mail";

/// Service name of the Google refresh tokens: one per address, for mail and contacts. The user name is the address
/// of the account.
pub(crate) const GOOGLE_SERVICE: &str = "Mail.Google";

/// Service name of the Google contacts refresh tokens of older versions. The start moves them to `GOOGLE_SERVICE`.
pub(crate) const OLD_GOOGLE_SERVICE: &str = "Mail.GoogleContacts";

/// Service name of the Google OAuth client secret. The user name is `CLIENT_SECRET`.
pub(crate) const CLIENT_SERVICE: &str = "Mail.GoogleClient";

/// User name of the Google OAuth client secret.
pub(crate) const CLIENT_SECRET: &str = "client_secret";

/// Where the app password is kept.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum CredsKind {
    /// Windows Credential Manager, service `Mail`, user name = email address.
    Windows,
    /// Process memory only. Tests and the offline test mode use it.
    Memory,
}

/// Secret store. The key is a service name and a user name.
pub struct Creds {
    backend: Backend,
    /// Added to every service name, for example `.Debug`. Empty for the Release names.
    suffix: String,
}

/// Where the secrets are.
enum Backend {
    /// Windows Credential Manager.
    Windows,
    /// Process memory, by service name and user name.
    Memory(Mutex<HashMap<(String, String), String>>),
}

fn keyring_error(e: keyring::Error) -> Error {
    Error::Storage(format!("Credential Manager: {e}"))
}

impl Creds {
    /// Makes an empty store of the given kind, with the Release service names.
    pub fn new(kind: CredsKind) -> Creds {
        Creds::with_namespace(kind, None)
    }

    /// Makes an empty store of the given kind. A `namespace` such as `Debug` adds `.Debug` to every service name,
    /// so a Debug build never touches the secrets of the Release app.
    pub fn with_namespace(kind: CredsKind, namespace: Option<&str>) -> Creds {
        let backend = match kind {
            CredsKind::Windows => Backend::Windows,
            CredsKind::Memory => Backend::Memory(Mutex::default()),
        };
        let suffix = namespace
            .filter(|n| !n.is_empty())
            .map_or(String::new(), |n| format!(".{n}"));
        Creds { backend, suffix }
    }

    /// Gives the stored service name of `service`.
    fn service(&self, service: &str) -> String {
        format!("{service}{}", self.suffix)
    }

    /// Returns the password of `email`, or `None` when none is saved.
    pub fn get(&self, email: &str) -> Result<Option<String>> {
        self.get_in(SERVICE, email)
    }

    /// Saves the password of `email`.
    pub fn set(&self, email: &str, password: &str) -> Result<()> {
        self.set_in(SERVICE, email, password)
    }

    /// Deletes the password of `email`. A missing password is not an error.
    pub fn delete(&self, email: &str) -> Result<()> {
        self.delete_in(SERVICE, email)
    }

    /// Returns the secret of `user` in `service`, or `None` when none is saved.
    pub(crate) fn get_in(&self, service: &str, user: &str) -> Result<Option<String>> {
        let service = &self.service(service);
        match &self.backend {
            Backend::Windows => {
                match keyring::Entry::new(service, user).and_then(|e| e.get_password()) {
                    Ok(secret) => Ok(Some(secret)),
                    Err(keyring::Error::NoEntry) => Ok(None),
                    Err(e) => Err(keyring_error(e)),
                }
            }
            Backend::Memory(map) => Ok(crate::service::lock(map)
                .get(&(service.into(), user.into()))
                .cloned()),
        }
    }

    /// Saves the secret of `user` in `service`.
    pub(crate) fn set_in(&self, service: &str, user: &str, secret: &str) -> Result<()> {
        let service = &self.service(service);
        match &self.backend {
            Backend::Windows => keyring::Entry::new(service, user)
                .and_then(|e| e.set_password(secret))
                .map_err(keyring_error),
            Backend::Memory(map) => {
                crate::service::lock(map).insert((service.into(), user.into()), secret.into());
                Ok(())
            }
        }
    }

    /// Moves the refresh token of `email` from `OLD_GOOGLE_SERVICE` to `GOOGLE_SERVICE`. A token that is already in
    /// `GOOGLE_SERVICE` stays, and the old one goes.
    pub(crate) fn migrate_google(&self, email: &str) -> Result<()> {
        let Some(old) = self.get_in(OLD_GOOGLE_SERVICE, email)? else {
            return Ok(());
        };
        if self.get_in(GOOGLE_SERVICE, email)?.is_none() {
            self.set_in(GOOGLE_SERVICE, email, &old)?;
        }
        self.delete_in(OLD_GOOGLE_SERVICE, email)
    }

    /// Deletes the secret of `user` in `service`. A missing secret is not an error.
    pub(crate) fn delete_in(&self, service: &str, user: &str) -> Result<()> {
        let service = &self.service(service);
        match &self.backend {
            Backend::Windows => {
                match keyring::Entry::new(service, user).and_then(|e| e.delete_credential()) {
                    Ok(()) | Err(keyring::Error::NoEntry) => Ok(()),
                    Err(e) => Err(keyring_error(e)),
                }
            }
            Backend::Memory(map) => {
                crate::service::lock(map).remove(&(service.into(), user.into()));
                Ok(())
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn memory_round_trip() {
        let creds = Creds::new(CredsKind::Memory);
        assert_eq!(creds.get("a@b.c").unwrap(), None);
        creds.set("a@b.c", "pw").unwrap();
        assert_eq!(creds.get("a@b.c").unwrap(), Some("pw".into()));
        creds.delete("a@b.c").unwrap();
        creds.delete("a@b.c").unwrap();
        assert_eq!(creds.get("a@b.c").unwrap(), None);
    }

    #[test]
    fn services_are_apart() {
        let creds = Creds::new(CredsKind::Memory);
        creds.set("a@b.c", "pw").unwrap();
        creds.set_in(GOOGLE_SERVICE, "a@b.c", "token").unwrap();
        assert_eq!(creds.get("a@b.c").unwrap(), Some("pw".into()));
        creds.delete_in(GOOGLE_SERVICE, "a@b.c").unwrap();
        assert_eq!(creds.get("a@b.c").unwrap(), Some("pw".into()));
    }

    #[test]
    fn namespace_suffixes_every_service() {
        let creds = Creds::with_namespace(CredsKind::Memory, Some("Debug"));
        creds.set("a@b.c", "pw").unwrap();
        creds.set_in(GOOGLE_SERVICE, "a@b.c", "token").unwrap();
        assert_eq!(creds.service("Mail"), "Mail.Debug");
        assert_eq!(creds.service(GOOGLE_SERVICE), "Mail.Google.Debug");
        assert_eq!(creds.service(CLIENT_SERVICE), "Mail.GoogleClient.Debug");
        assert_eq!(creds.get("a@b.c").unwrap().as_deref(), Some("pw"));
        let Backend::Memory(map) = &creds.backend else {
            unreachable!()
        };
        let keys: Vec<String> = crate::service::lock(map)
            .keys()
            .map(|k| k.0.clone())
            .collect();
        assert!(keys.iter().all(|k| k.ends_with(".Debug")), "{keys:?}");
        // Without a namespace, the Release names stay.
        assert_eq!(Creds::new(CredsKind::Memory).service("Mail"), "Mail");
    }

    #[test]
    fn migrate_google_moves_old_token() {
        let creds = Creds::new(CredsKind::Memory);
        creds.set_in(OLD_GOOGLE_SERVICE, "a@b.c", "old").unwrap();
        creds.migrate_google("a@b.c").unwrap();
        assert_eq!(
            creds.get_in(GOOGLE_SERVICE, "a@b.c").unwrap(),
            Some("old".into())
        );
        assert_eq!(creds.get_in(OLD_GOOGLE_SERVICE, "a@b.c").unwrap(), None);

        // A newer token stays.
        creds.set_in(OLD_GOOGLE_SERVICE, "a@b.c", "older").unwrap();
        creds.migrate_google("a@b.c").unwrap();
        assert_eq!(
            creds.get_in(GOOGLE_SERVICE, "a@b.c").unwrap(),
            Some("old".into())
        );
        assert_eq!(creds.get_in(OLD_GOOGLE_SERVICE, "a@b.c").unwrap(), None);
        creds.migrate_google("x@b.c").unwrap();
    }
}
