//! Known-bad apt sources and vendor keys, repaired from a signed list (IP-1340, part B).
//!
//! Two things made every `apt-get update` fail on real devices and so stopped everything patching there: a Google Cloud SDK
//! source pointing at `https://google.com` (rc 100), and Docker, Google and HashiCorp signing keys that were missing or had
//! expired (Google's cloud-sdk and endpoint-verification share one key in two keyring files, and writing only the first one
//! left the other source failing). Shane's answer (22 Dec) was that the agent fixes both itself, from a list.
//!
//! **The list is signed, and everything it can do is bounded.** The server serves `/api/apt-repair-list` (a file in its
//! repository, so a change is a pull request) signed with the artifact-signing key, the same one script verification pins.
//! The root service caches the response at each check-in ([`fetch`]) and every use re-verifies the signature
//! ([`load_verified`]), so a file edited on disk is refused. The list names **which sources to rewrite and to what**, and
//! **which vendor keys to refresh, each with its pinned primary-key fingerprint(s)**.
//!
//! **Only when `apt-get update` fails or warns** ([`after_update`], called by `os_update::refresh_package_lists`):
//! - a source line matching a `sources` entry, in a file whose path contains `inFilesMatching`, is rewritten after the
//!   file is backed up to `<file>.kintsugi-<yyyymmdd>` ([`backup_name`]);
//! - for `NO_PUBKEY`, `EXPKEYSIG`, `EXPIRED` or `is not signed` naming a host in `keys`, the key is downloaded over https and
//!   accepted **only if every primary key in the download has a fingerprint in the pinned list** ([`primary_fingerprints`]
//!   reads it from the OpenPGP packets itself, so no `gpg` is needed). It is written to **every** `signed-by` keyring that a
//!   source for that host names ([`keyring_paths`]), dearmored unless the keyring ends `.asc`, `0644`, root-owned;
//! - then `apt-get update` runs once more (by the caller).
//!
//! Nothing else under `/etc/apt` is touched, and a keyring is written only inside the three directories apt keyrings live in.
//! A failing source or key that is **not** on the list is reported ("apt source X fails: <first error line>") and left alone.
//! Each fix and each report is an `AptRepair` host event the device page shows, queued in a file and sent at the next
//! check-in ([`report_pending`]), so a repair made while the server was unreachable is not lost.

use std::collections::BTreeSet;
use std::fs;
use std::os::unix::fs::PermissionsExt;
use std::path::{Component, Path, PathBuf};

use anyhow::{bail, Context, Result};
use base64::Engine;
use serde::{Deserialize, Serialize};

use crate::config::{self, Config};
use crate::health::HealthEvent;
use crate::identity::{self, AgentIdentity};
use crate::logging;

/// A key download larger than this is not a signing key.
const MAX_KEY_BYTES: usize = 1024 * 1024;

/// The directories a key is allowed to be written into: where apt's keyrings live, and nothing else.
const KEYRING_DIRS: &[&str] = &["/usr/share/keyrings", "/etc/apt/keyrings", "/etc/apt/trusted.gpg.d"];

/// The most events kept waiting for the server, and the most unlisted problems reported in one run.
const MAX_PENDING: usize = 50;
const MAX_UNLISTED_PER_RUN: usize = 5;

// ----- the list -----

#[derive(Debug, Clone, PartialEq, Eq, Deserialize)]
pub struct RepairList {
    #[serde(default)]
    pub sources: Vec<SourceRule>,
    #[serde(default)]
    pub keys: Vec<KeyRule>,
}

#[derive(Debug, Clone, PartialEq, Eq, Deserialize)]
pub struct SourceRule {
    #[serde(rename = "match")]
    pub matches: String,
    #[serde(rename = "inFilesMatching")]
    pub in_files_matching: String,
    #[serde(rename = "replaceWith")]
    pub replace_with: String,
}

#[derive(Debug, Clone, PartialEq, Eq, Deserialize)]
pub struct KeyRule {
    pub host: String,
    pub url: String,
    pub fingerprints: Vec<String>,
}

/// `GET /api/apt-repair-list`: mirrors `AptRepairListDto` (hand-mirrored: `.claude/rules/hand-mirrored-dtos.md`).
#[derive(Debug, Serialize, Deserialize)]
struct Signed {
    content: String,
    signature: String,
}

/// Fetches the signed list and keeps it, if its signature checks out. Best-effort: a failure is logged and the cached copy
/// stays. Root half only, with an identity, on a host with apt.
pub fn fetch(client: &reqwest::blocking::Client, config: &Config, serial_number: &str, identity: &AgentIdentity) {
    if let Err(err) = try_fetch(client, config, serial_number, identity, &config::apt_repair_list_path()) {
        logging::warn(&format!("could not refresh the apt repair list: {err:#}"));
    }
}

fn try_fetch(client: &reqwest::blocking::Client, config: &Config, serial_number: &str, identity: &AgentIdentity, path: &Path) -> Result<()> {
    let response = crate::get_with_retry("the apt repair list", || client.get(config.apt_repair_list_url()).query(&[("serialNumber", serial_number)]))?;
    let signed: Signed = response.json().context("the apt repair list was not understood")?;
    parse_verified(identity, &signed)?;
    fs::write(path, serde_json::to_string(&signed)?).context("could not keep the apt repair list")
}

fn parse_verified(identity: &AgentIdentity, signed: &Signed) -> Result<RepairList> {
    identity::verify_artifact_signature(identity, &signed.content, &signed.signature)?;
    serde_json::from_str(&signed.content).context("the signed apt repair list is not valid")
}

/// The cached list, if there is one and its signature still verifies against the pinned key.
pub fn load_verified(identity: &AgentIdentity, path: &Path) -> Option<RepairList> {
    let signed: Signed = serde_json::from_str(&fs::read_to_string(path).ok()?).ok()?;
    parse_verified(identity, &signed)
        .inspect_err(|err| logging::warn(&format!("ignoring the cached apt repair list: {err:#}")))
        .ok()
}

// ----- reading apt's complaints -----

/// What `apt-get update` complained about.
#[derive(Debug, Default, PartialEq, Eq)]
pub struct Problems {
    /// Hosts whose key is missing, expired or whose repository is "not signed".
    pub key_hosts: BTreeSet<String>,
    /// Sources that failed to fetch: (the address as apt printed it, the line).
    pub failing: Vec<(String, String)>,
}

/// The host of a URI: "https://download.docker.com/linux/ubuntu" → "download.docker.com".
pub fn host_of(uri: &str) -> Option<String> {
    let rest = uri.split_once("://")?.1;
    let authority = rest.split(['/', '?']).next()?;
    let host = authority.rsplit('@').next()?.split(':').next()?;
    (!host.is_empty()).then(|| host.to_ascii_lowercase())
}

/// Reads `apt-get update`'s output (stdout and stderr together).
pub fn parse_problems(output: &str) -> Problems {
    let mut problems = Problems::default();
    for line in output.lines().map(str::trim) {
        let key_problem = (line.contains("GPG error") || line.contains("is not signed"))
            && ["NO_PUBKEY", "EXPKEYSIG", "EXPIRED", "is not signed"].iter().any(|word| line.contains(word));
        if key_problem {
            let address = line
                .split_once("GPG error: ")
                .map(|(_, rest)| rest)
                .or_else(|| line.split_once("repository '").map(|(_, rest)| rest))
                .and_then(|rest| rest.split_whitespace().next());
            if let Some(host) = address.and_then(host_of) {
                problems.key_hosts.insert(host);
            }
            continue;
        }
        // "Err:3 https://google.com stable InRelease", "W: Failed to fetch https://...", "E: The repository '...' does not have a Release file."
        let address = if let Some(rest) = line.strip_prefix("Err:") {
            rest.split_whitespace().nth(1)
        } else if line.starts_with("W: Failed to fetch ") || line.starts_with("E: Failed to fetch ") {
            line.split_whitespace().nth(3)
        } else if line.starts_with("E: The repository '") && (line.contains("does not have a Release file") || line.contains("no longer has a Release file")) {
            line.split_once('\'').and_then(|(_, rest)| rest.split_whitespace().next())
        } else {
            None
        };
        if let Some(address) = address.filter(|a| host_of(a).is_some()) {
            problems.failing.push((address.to_string(), line.to_string()));
        }
    }
    problems
}

// ----- reading the sources -----

/// One source: the file it is in, where it fetches from, and the keyring files it says sign it.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct SourceEntry {
    pub file: PathBuf,
    pub uri: String,
    pub signed_by: Vec<String>,
}

/// Reads the sources out of one file's text, in either format: one-line (`deb [signed-by=...] URI suite comp`) or deb822
/// (`URIs:` and `Signed-By:` fields, one blank-line-separated stanza per source).
pub fn parse_sources(file: &Path, text: &str) -> Vec<SourceEntry> {
    let deb822 = file.extension().is_some_and(|e| e == "sources");
    let mut entries = Vec::new();
    if deb822 {
        for stanza in text.split("\n\n") {
            let (mut uris, mut signed_by) = (Vec::new(), Vec::new());
            for line in stanza.lines().filter(|l| !l.trim_start().starts_with('#')) {
                let Some((name, value)) = line.split_once(':') else { continue };
                match name.trim().to_ascii_lowercase().as_str() {
                    "uris" => uris.extend(value.split_whitespace().map(str::to_string)),
                    "signed-by" => signed_by.extend(split_keyrings(value)),
                    _ => {}
                }
            }
            for uri in uris {
                entries.push(SourceEntry { file: file.to_path_buf(), uri, signed_by: signed_by.clone() });
            }
        }
    } else {
        for line in text.lines().map(str::trim).filter(|l| !l.starts_with('#')) {
            let Some(rest) = line.strip_prefix("deb-src ").or_else(|| line.strip_prefix("deb ")) else { continue };
            let rest = rest.trim_start();
            let (options, rest) = match rest.strip_prefix('[').and_then(|r| r.split_once(']')) {
                Some((options, after)) => (options, after.trim_start()),
                None => ("", rest),
            };
            let Some(uri) = rest.split_whitespace().next() else { continue };
            let signed_by = options
                .split_whitespace()
                .filter_map(|option| option.strip_prefix("signed-by="))
                .flat_map(split_keyrings)
                .collect();
            entries.push(SourceEntry { file: file.to_path_buf(), uri: uri.to_string(), signed_by });
        }
    }
    entries
}

/// A `Signed-By` value is one or more keyring paths separated by commas or spaces; an inline key block is not a path.
fn split_keyrings(value: &str) -> Vec<String> {
    value.split([',', ' ']).map(str::trim).filter(|p| p.starts_with('/')).map(str::to_string).collect()
}

/// Every keyring a source for `host` names, in the order found, once each.
pub fn keyring_paths(entries: &[SourceEntry], host: &str) -> Vec<PathBuf> {
    let mut seen = Vec::new();
    for entry in entries.iter().filter(|e| host_of(&e.uri).as_deref() == Some(host)) {
        for keyring in &entry.signed_by {
            let path = PathBuf::from(keyring);
            if !seen.contains(&path) {
                seen.push(path);
            }
        }
    }
    seen
}

/// A keyring path this agent may write: absolute, directly inside one of [`KEYRING_DIRS`], no `..`.
pub fn keyring_path_is_allowed(path: &Path) -> bool {
    path.is_absolute()
        && !path.components().any(|c| matches!(c, Component::ParentDir))
        && path.parent().is_some_and(|parent| KEYRING_DIRS.iter().any(|dir| parent == Path::new(dir)))
        && path.file_name().is_some()
}

// ----- rewriting a source -----

/// Replaces `from` with `to` where `from` is a whole address: not followed by a character that would make it a longer host
/// (`https://google.com` must not rewrite `https://google.com.au`). `None` when nothing changed.
pub fn rewrite_uri(text: &str, from: &str, to: &str) -> Option<String> {
    let mut out = String::with_capacity(text.len());
    let mut rest = text;
    let mut changed = false;
    while let Some(at) = rest.find(from) {
        let after = &rest[at + from.len()..];
        let whole = after.chars().next().is_none_or(|c| !(c.is_ascii_alphanumeric() || c == '.' || c == '-'));
        out.push_str(&rest[..at]);
        if whole {
            out.push_str(to);
            changed = true;
        } else {
            out.push_str(from);
        }
        rest = after;
    }
    out.push_str(rest);
    changed.then_some(out)
}

/// `<file>.kintsugi-<yyyymmdd>`: apt ignores a file whose name does not end `.list` or `.sources`, so the backup is inert.
pub fn backup_name(file: &Path, yyyymmdd: &str) -> PathBuf {
    let mut name = file.as_os_str().to_os_string();
    name.push(format!(".kintsugi-{yyyymmdd}"));
    PathBuf::from(name)
}

/// What each source file would become: (path, new text). Pure.
pub fn plan_rewrites(list: &RepairList, files: &[(PathBuf, String)]) -> Vec<(PathBuf, String)> {
    let mut out = Vec::new();
    for (path, text) in files {
        let mut current = text.clone();
        for rule in list.sources.iter().filter(|r| path.to_string_lossy().contains(&r.in_files_matching)) {
            if let Some(next) = rewrite_uri(&current, &rule.matches, &rule.replace_with) {
                current = next;
            }
        }
        if current != *text {
            out.push((path.clone(), current));
        }
    }
    out
}

// ----- OpenPGP: reading a key's fingerprint without gpg -----

/// SHA-1, for v4 OpenPGP fingerprints only (an identifier here, never a security hash: the pinned value is what is trusted).
fn sha1(data: &[u8]) -> [u8; 20] {
    let mut h: [u32; 5] = [0x6745_2301, 0xEFCD_AB89, 0x98BA_DCFE, 0x1032_5476, 0xC3D2_E1F0];
    let mut message = data.to_vec();
    message.push(0x80);
    while message.len() % 64 != 56 {
        message.push(0);
    }
    message.extend_from_slice(&((data.len() as u64) * 8).to_be_bytes());
    for chunk in message.chunks(64) {
        let mut w = [0u32; 80];
        for (i, word) in chunk.chunks(4).enumerate() {
            w[i] = u32::from_be_bytes([word[0], word[1], word[2], word[3]]);
        }
        for i in 16..80 {
            w[i] = (w[i - 3] ^ w[i - 8] ^ w[i - 14] ^ w[i - 16]).rotate_left(1);
        }
        let [mut a, mut b, mut c, mut d, mut e] = h;
        for (i, wi) in w.iter().enumerate() {
            let (f, k) = match i {
                0..=19 => ((b & c) | (!b & d), 0x5A82_7999),
                20..=39 => (b ^ c ^ d, 0x6ED9_EBA1),
                40..=59 => ((b & c) | (b & d) | (c & d), 0x8F1B_BCDC),
                _ => (b ^ c ^ d, 0xCA62_C1D6u32),
            };
            let temp = a.rotate_left(5).wrapping_add(f).wrapping_add(e).wrapping_add(k).wrapping_add(*wi);
            e = d;
            d = c;
            c = b.rotate_left(30);
            b = a;
            a = temp;
        }
        for (slot, value) in h.iter_mut().zip([a, b, c, d, e]) {
            *slot = slot.wrapping_add(value);
        }
    }
    let mut out = [0u8; 20];
    for (i, word) in h.iter().enumerate() {
        out[i * 4..i * 4 + 4].copy_from_slice(&word.to_be_bytes());
    }
    out
}

fn hex_upper(bytes: &[u8]) -> String {
    bytes.iter().map(|b| format!("{b:02X}")).collect()
}

/// The fingerprint of every primary public key in `keyring` (binary OpenPGP, not armored), upper-case hex, in order. Only
/// version 4 keys are understood: any other version, a malformed packet, or a file with no primary key is an error, so a
/// key this cannot read can never be accepted.
pub fn primary_fingerprints(keyring: &[u8]) -> Result<Vec<String>> {
    let mut fingerprints = Vec::new();
    let mut at = 0;
    while at < keyring.len() {
        let header = keyring[at];
        if header & 0x80 == 0 {
            bail!("not an OpenPGP packet");
        }
        at += 1;
        let (tag, length) = if header & 0x40 != 0 {
            let first = *keyring.get(at).context("truncated packet")? as usize;
            at += 1;
            let length = match first {
                0..=191 => first,
                192..=223 => {
                    let second = *keyring.get(at).context("truncated packet")? as usize;
                    at += 1;
                    ((first - 192) << 8) + second + 192
                }
                255 => {
                    let bytes = keyring.get(at..at + 4).context("truncated packet")?;
                    at += 4;
                    u32::from_be_bytes([bytes[0], bytes[1], bytes[2], bytes[3]]) as usize
                }
                _ => bail!("a partial-length packet is not a key"),
            };
            (header & 0x3f, length)
        } else {
            let width = match header & 3 {
                0 => 1,
                1 => 2,
                2 => 4,
                _ => bail!("an indeterminate-length packet is not a key"),
            };
            let bytes = keyring.get(at..at + width).context("truncated packet")?;
            at += width;
            ((header >> 2) & 0x0f, bytes.iter().fold(0usize, |n, b| (n << 8) | *b as usize))
        };
        let body = keyring.get(at..at.checked_add(length).context("bad length")?).context("truncated packet")?;
        at += length;
        if tag == 6 {
            if body.first() != Some(&4) {
                bail!("only version 4 keys are understood");
            }
            let mut hashed = vec![0x99, (body.len() >> 8) as u8, body.len() as u8];
            hashed.extend_from_slice(body);
            fingerprints.push(hex_upper(&sha1(&hashed)));
        }
    }
    if fingerprints.is_empty() {
        bail!("no primary key in the download");
    }
    Ok(fingerprints)
}

/// Accepts a downloaded key only if it has a primary key and **every** primary key's fingerprint is pinned.
pub fn key_is_pinned(keyring: &[u8], pinned: &[String]) -> Result<()> {
    let pinned: BTreeSet<String> = pinned.iter().map(|f| f.replace(' ', "").to_ascii_uppercase()).collect();
    for fingerprint in primary_fingerprints(keyring)? {
        if !pinned.contains(&fingerprint) {
            bail!("the key's fingerprint {fingerprint} is not the pinned one");
        }
    }
    Ok(())
}

const ARMOR_BEGIN: &str = "-----BEGIN PGP PUBLIC KEY BLOCK-----";

/// Binary OpenPGP from either form of a downloaded key.
pub fn dearmor(download: &[u8]) -> Result<Vec<u8>> {
    let Ok(text) = std::str::from_utf8(download) else { return Ok(download.to_vec()) };
    let Some((_, after)) = text.split_once(ARMOR_BEGIN) else { return Ok(download.to_vec()) };
    let body: String = after
        .lines()
        .skip_while(|l| !l.trim().is_empty()) // the armor headers, up to the blank line
        .skip(1)
        .take_while(|l| !l.starts_with('=') && !l.starts_with("-----"))
        .map(str::trim)
        .collect();
    base64::engine::general_purpose::STANDARD.decode(body).context("the armored key is not valid base64")
}

fn crc24(data: &[u8]) -> u32 {
    let mut crc: u32 = 0xB704CE;
    for byte in data {
        crc ^= (*byte as u32) << 16;
        for _ in 0..8 {
            crc <<= 1;
            if crc & 0x100_0000 != 0 {
                crc ^= 0x186_4CFB;
            }
        }
    }
    crc & 0xFF_FFFF
}

/// ASCII armor, for a keyring whose name ends `.asc`.
pub fn armor(binary: &[u8]) -> String {
    let encoded = base64::engine::general_purpose::STANDARD.encode(binary);
    let mut out = format!("{ARMOR_BEGIN}\n\n");
    for line in encoded.as_bytes().chunks(64) {
        out.push_str(std::str::from_utf8(line).unwrap_or_default());
        out.push('\n');
    }
    let crc = crc24(binary).to_be_bytes();
    out.push_str(&format!("={}\n-----END PGP PUBLIC KEY BLOCK-----\n", base64::engine::general_purpose::STANDARD.encode(&crc[1..])));
    out
}

/// What goes into a keyring file: armored when its name ends `.asc`, binary otherwise.
pub fn keyring_bytes(path: &Path, binary: &[u8]) -> Vec<u8> {
    if path.extension().is_some_and(|e| e == "asc") { armor(binary).into_bytes() } else { binary.to_vec() }
}

// ----- the plan -----

/// What to do about one update's output. Pure.
#[derive(Debug, Default, PartialEq, Eq)]
pub struct Plan {
    pub rewrites: Vec<(PathBuf, String)>,
    /// (the rule, the keyrings to write): a rule with no keyring named by any source has nothing to write and is reported.
    pub keys: Vec<(KeyRule, Vec<PathBuf>)>,
    /// Problems not on the list: reported, left alone. "apt source X fails: <first error line>".
    pub unlisted: Vec<(String, String)>,
}

pub fn plan(output: &str, list: &RepairList, files: &[(PathBuf, String)]) -> Plan {
    let problems = parse_problems(output);
    let entries: Vec<SourceEntry> = files.iter().flat_map(|(path, text)| parse_sources(path, text)).collect();
    let rewrites = plan_rewrites(list, files);
    let mut plan = Plan { rewrites, ..Plan::default() };

    for host in &problems.key_hosts {
        match list.keys.iter().find(|rule| rule.host == *host) {
            Some(rule) => {
                let keyrings: Vec<PathBuf> = keyring_paths(&entries, host);
                plan.keys.push((rule.clone(), keyrings));
            }
            None => plan.unlisted.push((format!("apt source {host}"), format!("apt source {host} fails: the signing key is missing or expired, and {host} is not on the repair list"))),
        }
    }
    for (address, line) in &problems.failing {
        let repaired = plan.rewrites.iter().any(|(path, _)| {
            files.iter().any(|(p, text)| p == path && text.contains(address.as_str()))
        }) || list.sources.iter().any(|rule| address.starts_with(&rule.matches));
        if !repaired {
            let host = host_of(address).unwrap_or_default();
            if !problems.key_hosts.contains(&host) {
                plan.unlisted.push((format!("apt source {address}"), format!("apt source {address} fails: {line}")));
            }
        }
    }
    plan.unlisted.truncate(MAX_UNLISTED_PER_RUN);
    plan
}

// ----- doing it -----

fn write_atomically(path: &Path, bytes: &[u8], mode: u32) -> Result<()> {
    let mut temporary = path.as_os_str().to_os_string();
    temporary.push(".kintsugi-tmp");
    let temporary = PathBuf::from(temporary);
    fs::write(&temporary, bytes)?;
    fs::set_permissions(&temporary, fs::Permissions::from_mode(mode))?;
    fs::rename(&temporary, path)?;
    Ok(())
}

fn download_key(rule: &KeyRule) -> Result<Vec<u8>> {
    let url = rule.url.as_str();
    if !url.starts_with("https://") || host_of(url).as_deref() != Some(rule.host.as_str()) {
        bail!("the list's key address is not https on {}", rule.host);
    }
    let client = reqwest::blocking::Client::builder().timeout(std::time::Duration::from_secs(30)).build()?;
    let response = client.get(url).send()?.error_for_status()?;
    let bytes = response.bytes()?;
    if bytes.len() > MAX_KEY_BYTES {
        bail!("the download is too large to be a key");
    }
    Ok(bytes.to_vec())
}

/// Reads every apt source file: `sources.list`, `sources.list.d/*.list` and `*.sources`. Regular files only.
fn read_source_files() -> Vec<(PathBuf, String)> {
    let mut paths = vec![PathBuf::from("/etc/apt/sources.list")];
    if let Ok(entries) = fs::read_dir("/etc/apt/sources.list.d") {
        let mut found: Vec<PathBuf> = entries
            .filter_map(|e| e.ok().map(|e| e.path()))
            .filter(|p| p.extension().is_some_and(|e| e == "list" || e == "sources"))
            .collect();
        found.sort();
        paths.extend(found);
    }
    paths
        .into_iter()
        .filter(|p| fs::symlink_metadata(p).is_ok_and(|m| m.is_file()))
        .filter_map(|p| Some((p.clone(), fs::read_to_string(&p).ok()?)))
        .collect()
}

fn today() -> String {
    time::OffsetDateTime::now_utc()
        .format(&time::macros::format_description!("[year][month][day]"))
        .unwrap_or_else(|_| "00000000".to_string())
}

fn event(source: impl Into<String>, detail: impl Into<String>) -> HealthEvent {
    let truncate = |text: String, max: usize| text.chars().take(max).collect::<String>();
    HealthEvent {
        occurred_utc: time::OffsetDateTime::now_utc().format(&time::format_description::well_known::Rfc3339).unwrap_or_default(),
        kind: "AptRepair",
        source: truncate(source.into(), 250),
        detail: Some(truncate(detail.into(), 900)),
    }
}

/// Called with `apt-get update`'s output when it failed or warned. Returns whether it changed something, so the caller runs
/// `apt-get update` once more. Needs the cached list and the identity that verifies it; with neither, it does nothing.
pub fn after_update(output: &str) -> bool {
    let Some(identity) = identity::load(&config::identity_dir()) else { return false };
    let Some(list) = load_verified(&identity, &config::apt_repair_list_path()) else { return false };
    let files = read_source_files();
    let plan = plan(output, &list, &files);
    let mut events = Vec::new();
    let mut changed = false;

    for (path, text) in &plan.rewrites {
        let result = (|| -> Result<()> {
            let backup = backup_name(path, &today());
            if !backup.exists() {
                fs::copy(path, &backup)?;
            }
            let mode = fs::metadata(path)?.permissions().mode() & 0o777;
            write_atomically(path, text.as_bytes(), mode)
        })();
        match result {
            Ok(()) => {
                changed = true;
                logging::info(&format!("apt repair: rewrote a known-bad source in {}", path.display()));
                events.push(event(format!("apt source repaired: {}", path.display()), "A known-bad source address was rewritten from the signed repair list; the original is kept beside it."));
            }
            Err(err) => events.push(event(format!("apt source {} fails", path.display()), format!("could not rewrite it: {err:#}"))),
        }
    }

    for (rule, keyrings) in &plan.keys {
        let allowed: Vec<&PathBuf> = keyrings.iter().filter(|p| keyring_path_is_allowed(p)).collect();
        if allowed.is_empty() {
            events.push(event(format!("apt key for {} not refreshed", rule.host), "no source for this host names a keyring this agent may write"));
            continue;
        }
        let result = download_key(rule).and_then(|download| dearmor(&download)).and_then(|binary| {
            key_is_pinned(&binary, &rule.fingerprints)?;
            for path in &allowed {
                write_atomically(path, &keyring_bytes(path, &binary), 0o644)?;
            }
            Ok(())
        });
        match result {
            Ok(()) => {
                changed = true;
                logging::info(&format!("apt repair: refreshed the signing key for {} in {} keyring(s)", rule.host, allowed.len()));
                events.push(event(format!("apt key refreshed: {}", rule.host), format!("written to {} keyring(s), fingerprint matched the pinned one", allowed.len())));
            }
            Err(err) => events.push(event(format!("apt key for {} not refreshed", rule.host), format!("{err:#}"))),
        }
    }

    for (source, detail) in &plan.unlisted {
        events.push(event(source.clone(), detail.clone()));
    }
    queue_events(events);
    changed
}

// ----- telling the server -----

#[derive(Debug, Default, Serialize, Deserialize)]
struct Pending {
    #[serde(default)]
    events: Vec<PendingEvent>,
    /// The details already reported for something left alone, so the same failure is not filed every hour.
    #[serde(default)]
    reported: Vec<String>,
}

#[derive(Debug, Serialize, Deserialize)]
struct PendingEvent {
    occurred_utc: String,
    source: String,
    detail: Option<String>,
}

fn queue_events(events: Vec<HealthEvent>) {
    if events.is_empty() {
        return;
    }
    let path = config::apt_repair_events_path();
    let mut pending: Pending = fs::read_to_string(&path).ok().and_then(|t| serde_json::from_str(&t).ok()).unwrap_or_default();
    for e in events {
        let key = format!("{}|{}", e.source, e.detail.clone().unwrap_or_default());
        if pending.reported.contains(&key) {
            continue;
        }
        pending.reported.push(key);
        pending.events.push(PendingEvent { occurred_utc: e.occurred_utc, source: e.source, detail: e.detail });
    }
    let overflow = pending.events.len().saturating_sub(MAX_PENDING);
    pending.events.drain(..overflow);
    let keep = pending.reported.len().saturating_sub(200);
    pending.reported.drain(..keep);
    if let Err(err) = serde_json::to_string(&pending).map_err(anyhow::Error::from).and_then(|text| Ok(fs::write(&path, text)?)) {
        logging::warn(&format!("could not queue an apt repair event: {err:#}"));
    }
}

/// Sends the queued events at the check-in. The queue is cleared only when the server accepted them.
pub fn report_pending(client: &reqwest::blocking::Client, config: &Config, serial_number: &str) {
    let path = config::apt_repair_events_path();
    let Some(mut pending) = fs::read_to_string(&path).ok().and_then(|t| serde_json::from_str::<Pending>(&t).ok()) else { return };
    if pending.events.is_empty() {
        return;
    }
    let events: Vec<HealthEvent> = pending
        .events
        .iter()
        .map(|e| HealthEvent { occurred_utc: e.occurred_utc.clone(), kind: "AptRepair", source: e.source.clone(), detail: e.detail.clone() })
        .collect();
    match crate::health::send_events(client, config, serial_number, &events) {
        Ok(()) => {
            logging::info(&format!("reported {} apt repair event(s)", events.len()));
            pending.events.clear();
            if let Ok(text) = serde_json::to_string(&pending) {
                let _ = fs::write(&path, text);
            }
        }
        Err(err) => logging::warn(&format!("could not report the apt repair events: {err:#}")),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn list() -> RepairList {
        serde_json::from_str(
            r#"{"sources":[{"match":"https://google.com","inFilesMatching":"google-cloud-sdk","replaceWith":"https://packages.cloud.google.com/apt"}],
            "keys":[{"host":"packages.cloud.google.com","url":"https://packages.cloud.google.com/apt/doc/apt-key.gpg","fingerprints":["35BAA0B33E9EB396F59CA838C0BA5CE6DC6315A3"]},
                    {"host":"download.docker.com","url":"https://download.docker.com/linux/ubuntu/gpg","fingerprints":["9DC858229FC7DD38854AE2D88D81803C0EBFCD88"]}]}"#,
        )
        .unwrap()
    }

    #[test]
    fn the_list_in_the_servers_shape_parses() {
        let list = list();
        assert_eq!(list.sources[0].in_files_matching, "google-cloud-sdk");
        assert_eq!(list.keys.len(), 2);
    }

    // ----- apt's warnings -----

    const NO_PUBKEY: &str = "Get:1 https://packages.cloud.google.com/apt cloud-sdk InRelease\n\
        Err:1 https://packages.cloud.google.com/apt cloud-sdk InRelease\n  The following signatures couldn't be verified because the public key is not available: NO_PUBKEY C0BA5CE6DC6315A3\n\
        W: GPG error: https://packages.cloud.google.com/apt cloud-sdk InRelease: The following signatures couldn't be verified because the public key is not available: NO_PUBKEY C0BA5CE6DC6315A3\n\
        E: The repository 'https://packages.cloud.google.com/apt cloud-sdk InRelease' is not signed.\n";

    #[test]
    fn a_missing_key_names_its_host_once() {
        let problems = parse_problems(NO_PUBKEY);
        assert_eq!(problems.key_hosts.iter().collect::<Vec<_>>(), ["packages.cloud.google.com"]);
    }

    #[test]
    fn expired_keys_and_unsigned_repositories_are_key_problems() {
        let expired = "W: GPG error: https://download.docker.com/linux/ubuntu jammy InRelease: The following signatures were invalid: EXPKEYSIG 7EA0A9C3F273FCD8 Docker Release (CE deb)\n";
        assert!(parse_problems(expired).key_hosts.contains("download.docker.com"));
        let unsigned = "E: The repository 'https://apt.releases.hashicorp.com jammy Release' is not signed.\n";
        assert!(parse_problems(unsigned).key_hosts.contains("apt.releases.hashicorp.com"));
        let keyexpired = "W: GPG error: https://apt.releases.hashicorp.com jammy InRelease: The following signatures were invalid: KEYEXPIRED 1700000000\n";
        assert!(parse_problems(keyexpired).key_hosts.contains("apt.releases.hashicorp.com"));
    }

    #[test]
    fn an_expired_release_file_is_not_a_key_problem() {
        let output = "E: Release file for https://example.org/ubuntu/dists/jammy/InRelease is expired (invalid since 3d). Updates for this repository will not be applied.\n";
        assert!(parse_problems(output).key_hosts.is_empty());
    }

    #[test]
    fn a_failing_source_is_found_by_its_address() {
        let output = "Err:7 https://google.com stable InRelease\n  404  Not Found [IP: 142.250.1.1 443]\nE: Failed to fetch https://google.com/dists/stable/InRelease  404  Not Found\nE: The repository 'https://google.com stable InRelease' does not have a Release file.\n";
        let problems = parse_problems(output);
        assert_eq!(problems.failing[0].0, "https://google.com");
        assert!(problems.failing.iter().all(|(address, _)| address == "https://google.com"));
    }

    #[test]
    fn a_clean_update_has_no_problems() {
        assert_eq!(parse_problems("Hit:1 http://archive.ubuntu.com/ubuntu jammy InRelease\nReading package lists...\n"), Problems::default());
    }

    #[test]
    fn hosts_come_out_of_addresses() {
        assert_eq!(host_of("https://Download.Docker.com/linux/ubuntu").as_deref(), Some("download.docker.com"));
        assert_eq!(host_of("http://user@example.org:8080/x").as_deref(), Some("example.org"));
        assert_eq!(host_of("not a uri"), None);
    }

    // ----- sources and keyrings -----

    const GCLOUD_LIST: &str = "deb [signed-by=/usr/share/keyrings/cloud.google.gpg] https://google.com cloud-sdk main\n";
    const ENDPOINT_LIST: &str = "# endpoint verification\ndeb [arch=amd64 signed-by=/usr/share/keyrings/google-endpoint.gpg] https://packages.cloud.google.com/apt endpoint-verification main\ndeb [signed-by=/usr/share/keyrings/cloud.google.gpg] https://packages.cloud.google.com/apt cloud-sdk main\n";
    const DOCKER_SOURCES: &str = "Types: deb\nURIs: https://download.docker.com/linux/ubuntu\nSuites: jammy\nComponents: stable\nSigned-By: /etc/apt/keyrings/docker.asc\n";

    fn files() -> Vec<(PathBuf, String)> {
        vec![
            (PathBuf::from("/etc/apt/sources.list.d/google-cloud-sdk.list"), GCLOUD_LIST.to_string()),
            (PathBuf::from("/etc/apt/sources.list.d/endpoint-verification.list"), ENDPOINT_LIST.to_string()),
            (PathBuf::from("/etc/apt/sources.list.d/docker.sources"), DOCKER_SOURCES.to_string()),
        ]
    }

    #[test]
    fn one_key_in_two_keyring_files_writes_to_both() {
        let entries: Vec<SourceEntry> = files().iter().flat_map(|(p, t)| parse_sources(p, t)).collect();
        let paths = keyring_paths(&entries, "packages.cloud.google.com");
        assert_eq!(paths, [PathBuf::from("/usr/share/keyrings/google-endpoint.gpg"), PathBuf::from("/usr/share/keyrings/cloud.google.gpg")]);
    }

    #[test]
    fn deb822_signed_by_is_read_and_inline_keys_are_not_paths() {
        let entries = parse_sources(Path::new("/etc/apt/sources.list.d/docker.sources"), DOCKER_SOURCES);
        assert_eq!(keyring_paths(&entries, "download.docker.com"), [PathBuf::from("/etc/apt/keyrings/docker.asc")]);
        assert!(split_keyrings("-----BEGIN PGP PUBLIC KEY BLOCK-----").is_empty());
    }

    #[test]
    fn a_keyring_may_only_be_written_in_the_three_keyring_directories() {
        assert!(keyring_path_is_allowed(Path::new("/usr/share/keyrings/cloud.google.gpg")));
        assert!(keyring_path_is_allowed(Path::new("/etc/apt/keyrings/docker.asc")));
        assert!(keyring_path_is_allowed(Path::new("/etc/apt/trusted.gpg.d/x.gpg")));
        assert!(!keyring_path_is_allowed(Path::new("/etc/passwd")));
        assert!(!keyring_path_is_allowed(Path::new("/etc/apt/sources.list.d/x.list")));
        assert!(!keyring_path_is_allowed(Path::new("/usr/share/keyrings/../../../etc/shadow")));
        assert!(!keyring_path_is_allowed(Path::new("/usr/share/keyrings/sub/dir.gpg")));
        assert!(!keyring_path_is_allowed(Path::new("relative.gpg")));
    }

    #[test]
    fn the_known_bad_source_is_rewritten_only_in_the_files_the_rule_names() {
        let rewrites = plan_rewrites(&list(), &files());
        assert_eq!(rewrites.len(), 1);
        assert_eq!(rewrites[0].0, PathBuf::from("/etc/apt/sources.list.d/google-cloud-sdk.list"));
        assert_eq!(rewrites[0].1, "deb [signed-by=/usr/share/keyrings/cloud.google.gpg] https://packages.cloud.google.com/apt cloud-sdk main\n");
    }

    #[test]
    fn a_longer_host_is_not_rewritten() {
        assert_eq!(rewrite_uri("deb https://google.com.au x main", "https://google.com", "https://y"), None);
        assert_eq!(rewrite_uri("deb https://google.com/apt x main", "https://google.com", "https://y").as_deref(), Some("deb https://y/apt x main"));
    }

    #[test]
    fn the_backup_is_named_for_the_day() {
        assert_eq!(
            backup_name(Path::new("/etc/apt/sources.list.d/google-cloud-sdk.list"), "20261223"),
            PathBuf::from("/etc/apt/sources.list.d/google-cloud-sdk.list.kintsugi-20261223")
        );
    }

    // ----- fingerprints -----

    #[test]
    fn sha1_matches_the_standard_vectors() {
        assert_eq!(hex_upper(&sha1(b"abc")), "A9993E364706816ABA3E25717850C26C9CD0D89D");
        assert_eq!(hex_upper(&sha1(b"")), "DA39A3EE5E6B4B0D3255BFEF95601890AFD80709");
        assert_eq!(hex_upper(&sha1(&[b'a'; 1000])), "291E9A6C66994949B57BA5E650361E98FC36B1BA");
    }

    /// A made-up but well-formed v4 public-key packet (tag 6, new format): version 4, creation time, RSA(1), two small MPIs.
    fn key_packet() -> Vec<u8> {
        let body: Vec<u8> = vec![4, 0, 0, 0, 1, 1, 0, 8, 0xAB, 0, 8, 0x03];
        let mut packet = vec![0xC0 | 6, body.len() as u8];
        packet.extend_from_slice(&body);
        packet
    }

    fn fingerprint_of(packet: &[u8]) -> String {
        // The fingerprint of the packet's body, worked out here from the definition rather than by the code under test.
        let body = &packet[2..];
        let mut hashed = vec![0x99, 0, body.len() as u8];
        hashed.extend_from_slice(body);
        hex_upper(&sha1(&hashed))
    }

    #[test]
    fn a_primary_key_packet_has_the_fingerprint_the_definition_gives() {
        let packet = key_packet();
        assert_eq!(primary_fingerprints(&packet).unwrap(), [fingerprint_of(&packet)]);
    }

    #[test]
    fn subkeys_and_signatures_add_no_fingerprints_and_every_primary_counts() {
        let mut keyring = key_packet();
        keyring.extend_from_slice(&[0xC0 | 14, 3, 4, 0, 0]); // a subkey: not a primary
        keyring.extend_from_slice(&[0xC0 | 2, 2, 4, 0]); // a signature
        assert_eq!(primary_fingerprints(&keyring).unwrap().len(), 1);
        let mut second = key_packet();
        second[5] = 9; // a different creation time, so a different key
        keyring.extend_from_slice(&second);
        assert_eq!(primary_fingerprints(&keyring).unwrap().len(), 2);
    }

    #[test]
    fn old_format_packets_are_read_too() {
        let body: Vec<u8> = vec![4, 0, 0, 0, 1, 1, 0, 8, 0xAB, 0, 8, 0x03];
        let mut packet = vec![0x80 | (6 << 2), body.len() as u8];
        packet.extend_from_slice(&body);
        assert_eq!(primary_fingerprints(&packet).unwrap(), [fingerprint_of(&[0, 0].iter().chain(body.iter()).copied().collect::<Vec<u8>>())]);
    }

    #[test]
    fn a_key_the_list_does_not_pin_is_refused() {
        let packet = key_packet();
        let pinned = fingerprint_of(&packet);
        assert!(key_is_pinned(&packet, &[pinned.clone()]).is_ok());
        assert!(key_is_pinned(&packet, &[pinned.to_ascii_lowercase()]).is_ok(), "case is not significant");
        let error = key_is_pinned(&packet, &["35BAA0B33E9EB396F59CA838C0BA5CE6DC6315A3".to_string()]).unwrap_err();
        assert!(format!("{error}").contains("not the pinned one"));
        let mut two = packet.clone();
        let mut other = key_packet();
        other[5] = 9;
        two.extend_from_slice(&other);
        assert!(key_is_pinned(&two, &[pinned]).is_err(), "every primary key must be pinned, not just the first");
    }

    #[test]
    fn something_that_is_not_a_key_is_never_accepted() {
        for bytes in [&b""[..], b"<html>not found</html>", &[0xC0 | 6, 3, 4, 0][..], &[0xC0 | 6, 2, 5, 0][..], &[0xC0 | 2, 2, 4, 0][..]] {
            assert!(key_is_pinned(bytes, &["00".repeat(20)]).is_err(), "{bytes:?}");
        }
    }

    #[test]
    fn armor_round_trips_and_binary_passes_through() {
        let binary = key_packet();
        let armored = armor(&binary);
        assert!(armored.starts_with(ARMOR_BEGIN) && armored.contains("-----END PGP PUBLIC KEY BLOCK-----"));
        assert_eq!(dearmor(armored.as_bytes()).unwrap(), binary);
        assert_eq!(dearmor(&binary).unwrap(), binary);
        assert_eq!(crc24(b"123456789"), 0x21CF02, "the CRC-24 check value");
    }

    #[test]
    fn an_asc_keyring_is_armored_and_a_gpg_one_is_binary() {
        let binary = key_packet();
        assert_eq!(keyring_bytes(Path::new("/etc/apt/keyrings/docker.asc"), &binary), armor(&binary).into_bytes());
        assert_eq!(keyring_bytes(Path::new("/usr/share/keyrings/cloud.google.gpg"), &binary), binary);
    }

    // ----- the plan -----

    #[test]
    fn a_missing_google_key_plans_both_keyrings_and_the_bad_source_plans_a_rewrite() {
        let output = format!("{NO_PUBKEY}Err:7 https://google.com stable InRelease\n");
        let plan = plan(&output, &list(), &files());
        assert_eq!(plan.rewrites.len(), 1);
        assert_eq!(plan.keys.len(), 1);
        assert_eq!(plan.keys[0].0.host, "packages.cloud.google.com");
        assert_eq!(plan.keys[0].1.len(), 2);
        assert!(plan.unlisted.is_empty(), "{:?}", plan.unlisted);
    }

    #[test]
    fn a_failing_source_or_key_that_is_not_listed_is_reported_and_left_alone() {
        let output = "Err:4 https://repo.example.org/apt stable InRelease\n  Could not resolve 'repo.example.org'\nW: GPG error: https://apt.other.net jammy InRelease: NO_PUBKEY ABCDEF0123456789\nE: The repository 'https://apt.other.net jammy InRelease' is not signed.\n";
        let plan = plan(output, &list(), &files()[2..]);
        assert!(plan.rewrites.is_empty() && plan.keys.is_empty());
        let details: Vec<&str> = plan.unlisted.iter().map(|(_, d)| d.as_str()).collect();
        assert!(details.iter().any(|d| d.starts_with("apt source https://repo.example.org/apt fails: Err:4 https://repo.example.org/apt")), "{details:?}");
        assert!(details.iter().any(|d| d.contains("apt.other.net") && d.contains("not on the repair list")), "{details:?}");
    }

    #[test]
    fn the_cached_list_is_refused_when_its_signature_does_not_verify() {
        let dir = std::env::temp_dir().join(format!("kintsugi-aptlist-{}", std::process::id()));
        fs::create_dir_all(&dir).unwrap();
        let path = dir.join("apt-repair-list.json");
        fs::write(&path, r#"{"content":"{\"sources\":[],\"keys\":[]}","signature":"AAAA"}"#).unwrap();
        let identity = AgentIdentity { certificate_pem: String::new(), private_key_pem: String::new(), artifact_signing_public_key_pem: String::new() };
        assert!(load_verified(&identity, &path).is_none());
        let _ = fs::remove_dir_all(&dir);
    }
}
