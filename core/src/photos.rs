//! Sender photos and logos: the lookup order and the disk cache.
//!
//! Order: the Google contact photo, the BIMI logo of the domain (DNS over HTTPS), Gravatar, the site icon, else
//! none. Personal mail domains get no BIMI logo and no site icon. The lookups run on `WORKERS` threads of their
//! own, never on the thread of a call.
//!
//! BIMI: <https://bimigroup.org/implementation-guide/>. DNS over HTTPS: <https://developers.google.com/speed/public-dns/docs/doh/json>.
//! Gravatar: <https://docs.gravatar.com/api/avatars/images/>.

use crate::account::Account;
use crate::model::Error;
use crate::oauth::sha256_hex;
use crate::service::{Endpoints, EventSink, lock};
use reqwest::blocking::Client;
use serde_json::{Value, json};
use std::collections::{HashMap, HashSet};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::mpsc::{Receiver, Sender, channel};
use std::sync::{Arc, Mutex};
use std::thread;
use std::time::{Duration, Instant, SystemTime};

/// Number of lookup threads. This is the most lookups that run at the same time.
const WORKERS: usize = 4;

/// Time that a found photo stays in the cache before the next lookup.
const HIT_KEEP: Duration = Duration::from_secs(7 * 24 * 60 * 60);

/// Time that a lookup without a result stays in the cache before the next lookup.
const MISS_KEEP: Duration = Duration::from_secs(24 * 60 * 60);

/// Size of the cache folder. Above it, the oldest files go first.
const CACHE_CAP: u64 = 50 * 1024 * 1024;

/// Largest image that a lookup keeps.
const MAX_IMAGE: usize = 1024 * 1024;

/// Mail domains of persons. Their logo or site icon is not the logo of the sender.
const PERSONAL: [&str; 32] = [
    "gmail.com",
    "googlemail.com",
    "outlook.com",
    "hotmail.com",
    "live.com",
    "msn.com",
    "yahoo.com",
    "ymail.com",
    "rocketmail.com",
    "icloud.com",
    "me.com",
    "mac.com",
    "aol.com",
    "proton.me",
    "protonmail.com",
    "pm.me",
    "gmx.com",
    "gmx.de",
    "gmx.net",
    "web.de",
    "mail.com",
    "zoho.com",
    "yandex.com",
    "yandex.ru",
    "mail.ru",
    "qq.com",
    "163.com",
    "126.com",
    "fastmail.com",
    "hey.com",
    "tutanota.com",
    "tuta.io",
];

/// Largest DNS over HTTPS reply.
const MAX_DNS: usize = 64 * 1024;

/// Smallest size that a cache file counts with: one disk block.
const BLOCK: u64 = 4096;

/// Time that a lookup that failed for the network waits before the next try.
const FAILED_WAIT: Duration = Duration::from_secs(10 * 60);

/// What a lookup found.
enum Found {
    Bitmap(Vec<u8>),
    Svg(Vec<u8>),
}

/// A lookup that failed for the network, a timeout or a server error. Its result is not known, so the cache
/// keeps what it has.
struct Failed;

/// Result of one lookup step: found, a real miss (`None`), or failed.
type Step<T> = std::result::Result<Option<T>, Failed>;

/// The cache file names of one key: bitmap, SVG and the mark of a lookup without a result.
const EXTENSIONS: [&str; 3] = ["img", "svg", "none"];

struct Job {
    account: Arc<Account>,
    email: String,
}

/// The photo cache in `<data>/photos` and its lookup threads.
pub(crate) struct Photos {
    dir: PathBuf,
    endpoints: Endpoints,
    /// `None` when the lookups are off (offline mode).
    http: Option<Client>,
    events: EventSink,
    closed: AtomicBool,
    jobs: Mutex<Option<Sender<Job>>>,
    /// Cache keys of the lookups that wait or run.
    busy: Mutex<HashSet<String>>,
    /// Cache keys of the lookups that failed, with the time of the failure.
    failed: Mutex<HashMap<String, Instant>>,
    /// Size of the cache folder as `evict` counts it. `None` until the first write reads the folder.
    size: Mutex<Option<u64>>,
}

/// Gives the cache key of `email` in the account with the address `owner`. The address, not the account number,
/// so a new sign-in of the same address keeps its photos.
fn key(owner: &str, email: &str) -> String {
    sha256_hex(format!("{}\n{email}", owner.to_lowercase()).as_bytes())
}

/// Tells if `domain` is a plain ASCII host name in lower case. Other names (for example IDN) get no lookup.
fn valid_domain(domain: &str) -> bool {
    !domain.is_empty()
        && domain
            .bytes()
            .all(|b| b.is_ascii_lowercase() || b.is_ascii_digit() || b == b'.' || b == b'-')
        && !domain.starts_with(['.', '-'])
        && !domain.ends_with(['.', '-'])
        && !domain.contains("..")
}

/// Tells if a status means that the server failed, so the result is not known.
fn server_failed(status: u16) -> bool {
    status >= 500 || status == 429
}

impl Photos {
    /// Makes the cache folder and starts the lookup threads. Without `http`, only the cache answers.
    pub(crate) fn new(
        dir: PathBuf,
        endpoints: Endpoints,
        http: Option<Client>,
        events: EventSink,
    ) -> Arc<Photos> {
        let _ = std::fs::create_dir_all(&dir);
        let (sender, receiver) = channel();
        let photos = Arc::new(Photos {
            dir,
            endpoints,
            jobs: Mutex::new(http.is_some().then_some(sender)),
            http,
            events,
            closed: AtomicBool::new(false),
            busy: Mutex::new(HashSet::new()),
            failed: Mutex::new(HashMap::new()),
            size: Mutex::new(None),
        });
        if photos.http.is_some() {
            let receiver = Arc::new(Mutex::new(receiver));
            for n in 0..WORKERS {
                let (photos, receiver) = (photos.clone(), receiver.clone());
                let _ = thread::Builder::new()
                    .name(format!("mail-photos-{n}"))
                    .spawn(move || photos.work(&receiver));
            }
        }
        photos
    }

    /// Stops the lookups. A lookup that runs ends without an event.
    pub(crate) fn close(&self) {
        self.closed.store(true, Ordering::SeqCst);
        lock(&self.jobs).take();
    }

    /// Finds the cache file of `email` in the account `owner`: its path and its age. The path of a miss has the
    /// extension `none`.
    fn cached(&self, owner: &str, email: &str) -> Option<(PathBuf, Duration)> {
        let key = key(owner, email);
        EXTENSIONS.iter().find_map(|ext| {
            let path = self.dir.join(format!("{key}.{ext}"));
            let modified = std::fs::metadata(&path).and_then(|m| m.modified()).ok()?;
            let age = SystemTime::now()
                .duration_since(modified)
                .unwrap_or_default();
            Some((path, age))
        })
    }

    /// Gives the reply of a cache file: `{path, type}` for a photo, `{}` for a miss or no file.
    fn reply(path: Option<&Path>) -> Value {
        match path.and_then(|p| Some((p, p.extension()?.to_str()?))) {
            Some((path, "img")) => json!({"path": path, "type": "bitmap"}),
            Some((path, "svg")) => json!({"path": path, "type": "svg"}),
            _ => json!({}),
        }
    }

    /// Gives the cached photo of an own address, of any age. It never starts a lookup, so the address goes
    /// to no photo service.
    pub(crate) fn own(&self, owner: &str, email: &str) -> Value {
        Photos::reply(self.cached(owner, email).as_ref().map(|(p, _)| p.as_path()))
    }

    /// Gives the cached photo of `email` (lower case) in `account`. When there is no current cache entry, it
    /// starts a lookup and adds `"pending": true`. The lookup ends with the event `photo`.
    pub(crate) fn get(&self, account: &Arc<Account>, email: &str) -> Value {
        let cached = self.cached(account.email(), email);
        let fresh = cached.as_ref().is_some_and(|(path, age)| {
            let keep = match path.extension().and_then(|e| e.to_str()) {
                Some("none") => MISS_KEEP,
                _ => HIT_KEEP,
            };
            *age < keep
        });
        let mut reply = Photos::reply(cached.as_ref().map(|(p, _)| p.as_path()));
        let valid = email
            .rsplit_once('@')
            .is_some_and(|(local, domain)| !local.is_empty() && valid_domain(domain));
        if !fresh && valid && self.queue(account, email) {
            reply["pending"] = json!(true);
        }
        reply
    }

    /// Queues a lookup. Gives false when the lookups are off, or when the last lookup failed a short time ago.
    fn queue(&self, account: &Arc<Account>, email: &str) -> bool {
        let jobs = lock(&self.jobs);
        let Some(jobs) = jobs.as_ref() else {
            return false;
        };
        let key = key(account.email(), email);
        if lock(&self.failed)
            .get(&key)
            .is_some_and(|at| at.elapsed() < FAILED_WAIT)
        {
            return false;
        }
        if lock(&self.busy).insert(key) {
            let job = Job {
                account: account.clone(),
                email: email.to_owned(),
            };
            let _ = jobs.send(job);
        }
        true
    }

    fn work(&self, receiver: &Mutex<Receiver<Job>>) {
        loop {
            let job = lock(receiver).recv();
            let Ok(job) = job else {
                return;
            };
            if self.closed.load(Ordering::SeqCst) {
                return;
            }
            let owner = job.account.email();
            let key = key(owner, &job.email);
            // A failed lookup keeps the cache as it is, and the event gives the old photo.
            let path = match self.lookup(&job.account, &job.email) {
                Ok(found) => {
                    lock(&self.failed).remove(&key);
                    self.save(owner, &job.email, found.as_ref())
                }
                Err(Failed) => {
                    // Failures past their wait no longer block a lookup, so they go: offline, the map would grow.
                    let mut failed = lock(&self.failed);
                    failed.retain(|_, at| at.elapsed() < FAILED_WAIT);
                    failed.insert(key.clone(), Instant::now());
                    drop(failed);
                    self.cached(owner, &job.email).map(|(p, _)| p)
                }
            };
            lock(&self.busy).remove(&key);
            let mut event = Photos::reply(path.as_deref());
            event["event"] = json!("photo");
            event["account"] = json!(job.account.number());
            event["email"] = json!(job.email);
            if !self.closed.load(Ordering::SeqCst) {
                (self.events)(&event.to_string());
            }
        }
    }

    /// Runs the lookup order for one address. Stops at the first failure, so a short outage does not give a
    /// photo of a lower step.
    fn lookup(&self, account: &Account, email: &str) -> Step<Found> {
        let Some((_, domain)) = email.rsplit_once('@') else {
            return Ok(None);
        };
        let personal = PERSONAL.contains(&domain);
        let contact = account
            .with_store(|store| store.contact_photo(email))
            .ok()
            .flatten();
        if let Some(url) = contact
            && let Some(found) = self.fetch(&url)?
        {
            return Ok(Some(found));
        }
        if !personal && let Some(found) = self.bimi(account, email, domain)? {
            return Ok(Some(found));
        }
        let gravatar = format!(
            "{}/{}?d=404&s=128",
            self.endpoints.gravatar,
            sha256_hex(email.as_bytes())
        );
        if let Some(found) = self.fetch(&gravatar)? {
            return Ok(Some(found));
        }
        if personal {
            return Ok(None);
        }
        self.fetch(&format!("{}/{domain}.ico", self.endpoints.icons))
    }

    /// Gets an image. A status other than 200, no image type, an empty or a large file is a miss.
    fn fetch(&self, url: &str) -> Step<Found> {
        let Some(http) = &self.http else {
            return Err(Failed);
        };
        let response = http.get(url).send().map_err(|_| Failed)?;
        let status = response.status().as_u16();
        if server_failed(status) {
            return Err(Failed);
        }
        let kind = response
            .headers()
            .get("content-type")
            .and_then(|v| v.to_str().ok())
            .map(str::to_ascii_lowercase)
            .unwrap_or_default();
        if status != 200 || !kind.starts_with("image/") {
            return Ok(None);
        }
        let bytes = match crate::oauth::read_capped(response, MAX_IMAGE) {
            Ok(bytes) => bytes,
            Err(Error::Network(_)) => return Err(Failed),
            Err(_) => return Ok(None),
        };
        if bytes.is_empty() {
            return Ok(None);
        }
        Ok(Some(match kind.contains("svg") {
            true => Found::Svg(bytes),
            false => Found::Bitmap(bytes),
        }))
    }

    /// Gets the BIMI logo of a domain. Only for a sender whose newest mail passed DMARC, as Gmail found, so a
    /// forged sender does not get the logo of a brand. When the newest mail of the sender is untrusted (Spam, New
    /// Senders, blocked), there is no lookup: a row in a list looks up its logo, so the DNS query and the logo fetch
    /// would tell the sender that the mail arrived before anyone opened it. A subdomain without a record falls back to
    /// the last two labels.
    // ponytail: "last two labels" is wrong for domains such as example.co.uk. Use the public suffix list if
    // these logos are missed.
    fn bimi(&self, account: &Account, email: &str, domain: &str) -> Step<Found> {
        let passed = account
            .with_store(|store| {
                Ok(store.sender_dmarc_pass(email)?
                    && !store.sender_untrusted(email, crate::sync::unix_now())?)
            })
            .unwrap_or(false);
        if !passed {
            return Ok(None);
        }
        let labels: Vec<&str> = domain.split('.').collect();
        let parent = (labels.len() > 2).then(|| labels[labels.len() - 2..].join("."));
        let mut url = None;
        for name in [Some(domain.to_owned()), parent].into_iter().flatten() {
            url = self.bimi_url(&name)?;
            if url.is_some() {
                break;
            }
        }
        let Some(url) = url else {
            return Ok(None);
        };
        // A logo URL from DNS must be HTTPS with a host name. A test DNS on plain HTTP can give other URLs.
        if !public_logo(&url) && self.endpoints.dns.starts_with("https://") {
            return Ok(None);
        }
        Ok(self.fetch(&url)?.filter(|f| matches!(f, Found::Svg(_))))
    }

    /// Gives the logo URL (`l=`) of the BIMI record of `domain`.
    fn bimi_url(&self, domain: &str) -> Step<String> {
        let name = format!("default._bimi.{domain}");
        let Ok(url) = reqwest::Url::parse_with_params(
            &self.endpoints.dns,
            [("name", name.as_str()), ("type", "TXT")],
        ) else {
            return Ok(None);
        };
        let Some(http) = &self.http else {
            return Err(Failed);
        };
        let response = http.get(url).send().map_err(|_| Failed)?;
        let status = response.status().as_u16();
        if server_failed(status) {
            return Err(Failed);
        }
        if status != 200 {
            return Ok(None);
        }
        let bytes = match crate::oauth::read_capped(response, MAX_DNS) {
            Ok(bytes) => bytes,
            Err(Error::Network(_)) => return Err(Failed),
            Err(_) => return Ok(None),
        };
        let Ok(reply) = serde_json::from_slice::<Value>(&bytes) else {
            return Ok(None);
        };
        let answers = reply["Answer"].as_array().into_iter().flatten();
        Ok(answers.into_iter().find_map(|answer| {
            // A TXT record can come in quoted parts: "part 1" "part 2".
            let text = answer["data"]
                .as_str()?
                .replace("\" \"", "")
                .replace('"', "");
            let mut tags = text.split(';').map(str::trim);
            if !tags.next()?.eq_ignore_ascii_case("v=BIMI1") {
                return None;
            }
            tags.find_map(|t| t.strip_prefix("l="))
                .filter(|l| !l.is_empty())
                .map(str::to_owned)
        }))
    }

    /// Gets the image at `url` and keeps it as the photo of `email` in the account `owner`. Keeps the old file
    /// when the download fails. The Google profile photo uses it.
    pub(crate) fn save_url(&self, owner: &str, email: &str, url: &str) {
        if let Ok(Some(found)) = self.fetch(url) {
            self.save(owner, email, Some(&found));
        }
    }

    /// Deletes the cache files of `email` in the account `owner`.
    pub(crate) fn forget(&self, owner: &str, email: &str) {
        let key = key(owner, &email.to_lowercase());
        for ext in EXTENSIONS {
            let _ = std::fs::remove_file(self.dir.join(format!("{key}.{ext}")));
        }
    }

    /// Writes the result of a lookup to the cache and deletes the other files of the key. Gives the new path,
    /// or `None` when the write failed.
    fn save(&self, owner: &str, email: &str, found: Option<&Found>) -> Option<PathBuf> {
        let key = key(owner, email);
        let (ext, bytes): (&str, &[u8]) = match found {
            Some(Found::Bitmap(bytes)) => ("img", bytes),
            Some(Found::Svg(bytes)) => ("svg", bytes),
            None => ("none", b""),
        };
        let path = self.dir.join(format!("{key}.{ext}"));
        let temp = self.dir.join(format!("{key}.tmp"));
        let written = std::fs::create_dir_all(&self.dir)
            .and_then(|()| std::fs::write(&temp, bytes))
            .and_then(|()| std::fs::rename(&temp, &path));
        if written.is_err() {
            let _ = std::fs::remove_file(&temp);
            return None;
        }
        for other in EXTENSIONS.iter().filter(|e| **e != ext) {
            let _ = std::fs::remove_file(self.dir.join(format!("{key}.{other}")));
        }
        // The size counts every write and no delete of a replaced file, so it can only be too high. Then the
        // folder is read again.
        let mut size = lock(&self.size);
        let total = size.get_or_insert_with(|| evict(&self.dir, CACHE_CAP));
        *total += (bytes.len() as u64).max(BLOCK);
        if *total > CACHE_CAP {
            *size = Some(evict(&self.dir, CACHE_CAP));
        }
        Some(path)
    }
}

/// Deletes the misses older than their keep time, then the oldest files of `dir` until the files take at most
/// `cap` bytes. A file counts at least one block. Gives the size of the files that are left.
fn evict(dir: &Path, cap: u64) -> u64 {
    let Ok(entries) = std::fs::read_dir(dir) else {
        return 0;
    };
    let now = SystemTime::now();
    let mut files: Vec<(SystemTime, u64, PathBuf)> = entries
        .flatten()
        .filter_map(|e| {
            let meta = e.metadata().ok().filter(|m| m.is_file())?;
            let modified = meta.modified().ok()?;
            let path = e.path();
            let expired = now.duration_since(modified).unwrap_or_default() >= MISS_KEEP;
            if expired && path.extension().is_some_and(|x| x == "none") {
                let _ = std::fs::remove_file(&path);
                return None;
            }
            Some((modified, meta.len().max(BLOCK), path))
        })
        .collect();
    let mut total: u64 = files.iter().map(|f| f.1).sum();
    if total > cap {
        files.sort();
        for (_, len, path) in files {
            if total <= cap {
                break;
            }
            if std::fs::remove_file(path).is_ok() {
                total -= len;
            }
        }
    }
    total
}

/// True for an HTTPS URL whose host is a name. An IP address can point into the local network.
fn public_logo(url: &str) -> bool {
    reqwest::Url::parse(url)
        .is_ok_and(|u| u.scheme() == "https" && matches!(u.host(), Some(url::Host::Domain(_))))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn evict_deletes_expired_misses_then_oldest() {
        let dir = std::env::temp_dir().join(format!("mail-evict-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();
        let now = SystemTime::now();
        let day = 24 * 60 * 60;
        for (name, age) in [
            ("old.img", 30),
            ("mid.img", 20),
            ("new.img", 10),
            ("gone.none", 2 * day),
            ("kept.none", 5),
        ] {
            let path = dir.join(name);
            std::fs::write(&path, [0; 10]).unwrap();
            let file = std::fs::File::options().write(true).open(&path).unwrap();
            file.set_modified(now - Duration::from_secs(age)).unwrap();
        }

        // Each small file counts as one block.
        assert_eq!(evict(&dir, 3 * BLOCK), 3 * BLOCK);

        assert!(!dir.join("gone.none").exists());
        assert!(!dir.join("old.img").exists());
        assert!(dir.join("mid.img").exists());
        assert!(dir.join("new.img").exists());
        assert!(dir.join("kept.none").exists());
        std::fs::remove_dir_all(&dir).unwrap();
    }

    #[test]
    fn logo_host_must_be_a_name() {
        assert!(public_logo("https://brand.com/logo.svg"));
        for bad in [
            "http://brand.com/logo.svg",
            "https://93.184.216.34/logo.svg",
            "https://[::1]/logo.svg",
            "https://0x7f.1/logo.svg",
            "not a url",
        ] {
            assert!(!public_logo(bad), "{bad}");
        }
    }

    #[test]
    fn domain_check() {
        assert!(valid_domain("mail.example-1.com"));
        for bad in [
            "",
            "a..b",
            ".a.com",
            "a.com.",
            "b\u{fc}cher.de",
            "BAD.com",
            "a_b.com",
            "a/b",
        ] {
            assert!(!valid_domain(bad), "{bad}");
        }
    }
}
