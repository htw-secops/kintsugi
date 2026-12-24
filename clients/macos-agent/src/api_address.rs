//! Which of the server's addresses this agent calls, and moving between them (IP-1110).
//!
//! An agent knows up to two addresses, both in `config.toml`: `api_base_url`, which it uses, and
//! `fallback_api_base_url`, which it tries when a check-in cannot reach the first at all. Some
//! networks block one port and not the other. A 5G service or a home router may refuse every
//! outbound connection to 8443, and a firewall that inspects TLS on 443 breaks the client
//! certificate there while leaving 8443 alone. With both known, an agent that moves onto either kind
//! of network swaps to the address that still works.
//!
//! The server names the address it wants in every check-in answer (`CreateHostResult.AgentApiBaseUrl`,
//! from `AGENT_API_BASE_URL`). An agent tries a different one with a real check-in and uses it only
//! if that check-in succeeds, so a server pointing at an address this network cannot reach never cuts
//! the agent off; either way the other address is kept as the fallback. Only the port and path may
//! change: an address on another host, or not https, is ignored, so a server can move its agents
//! between its own front doors and nowhere else. `PATCHING_AGENT_API_BASE_URL` set in the environment
//! is an administrator's explicit choice, and nothing here overrides it.
//!
//! A fresh install has no stored fallback, because it has never had a check-in answer to learn one
//! from, so on a network that blocks 8443 it would never check in at all (IP-1337). `fallback_for`
//! therefore derives one from `api_base_url` when none is stored: the same address with the port
//! swapped between 8443 and 443 (https only, any other port derives nothing). The derived address is
//! used exactly where a stored one is, for a check-in that cannot reach the primary and for
//! enrolment (`enrol_send`: a connect failure or timeout is retried once there, but only at an https
//! address on the same host, since the enrolment token goes with it; an answer of any kind, including a
//! rejection, is not retried). A TLS handshake failure counts as a connect failure in `reqwest`, so a
//! certificate error on 8443 is retried on 443 too; that is accepted, because the retry runs the same
//! certificate checks.
//!
//! The same module is in clients/windows-agent/src/api_address.rs and clients/linux-agent/src/api_address.rs;
//! keep the three in step.

use std::path::Path;

use anyhow::{Context, Result};

use crate::config::Config;
use crate::logging;

pub const PRIMARY_KEY: &str = "api_base_url";
pub const FALLBACK_KEY: &str = "fallback_api_base_url";

/// The two addresses to store.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Addresses {
    pub primary: String,
    pub fallback: Option<String>,
}

/// Whether two addresses name the same place. Compared as URLs where they parse, so case in the host,
/// a trailing slash and an explicit default port (`:443`) do not count as a difference.
pub fn same_address(a: &str, b: &str) -> bool {
    match (reqwest::Url::parse(a.trim()), reqwest::Url::parse(b.trim())) {
        (Ok(a), Ok(b)) => a == b,
        _ => a.trim().trim_end_matches('/') == b.trim().trim_end_matches('/'),
    }
}

/// Whether the server may move this agent from `current` to `candidate`: https, and the same host.
pub fn same_server(current: &str, candidate: &str) -> bool {
    match (reqwest::Url::parse(current.trim()), reqwest::Url::parse(candidate.trim())) {
        (Ok(current), Ok(candidate)) => {
            candidate.scheme() == "https"
                && matches!((current.host_str(), candidate.host_str()), (Some(a), Some(b)) if a.eq_ignore_ascii_case(b))
        }
        _ => false,
    }
}

/// What to store once the server has named `advertised` (already known to differ from `primary`),
/// given whether a check-in sent there succeeded. `None` when nothing changes.
pub fn after_advertised(primary: &str, fallback: Option<&str>, advertised: &str, reachable: bool) -> Option<Addresses> {
    if reachable {
        return Some(Addresses { primary: advertised.trim().to_string(), fallback: Some(primary.to_string()) });
    }
    if fallback.is_some_and(|fallback| same_address(fallback, advertised)) {
        return None;
    }
    Some(Addresses { primary: primary.to_string(), fallback: Some(advertised.trim().to_string()) })
}

/// The fallback for `api_base_url` when none is stored: the same address with its port swapped between
/// 8443 and 443. `None` for an address that is not https, or is on any other port.
pub fn derive_fallback(api_base_url: &str) -> Option<String> {
    let mut url = reqwest::Url::parse(api_base_url.trim()).ok()?;
    if url.scheme() != "https" {
        return None;
    }
    let swapped = match url.port_or_known_default()? {
        8443 => 443,
        443 => 8443,
        _ => return None,
    };
    // `set_port(Some(443))` on an https URL stores no port at all, which is the same address.
    url.set_port(Some(swapped)).ok()?;
    // `Url` always prints a bare "/" path; keep the form the address was written in.
    let derived = url.to_string();
    Some(if url.path() == "/" && !api_base_url.trim().ends_with('/') { derived.trim_end_matches('/').to_string() } else { derived })
}

/// The address to try when `config.api_base_url` cannot be reached: the stored fallback, else one derived
/// from the primary. `None` when `PATCHING_AGENT_API_BASE_URL` set the address (an administrator's explicit
/// choice, which derives nothing).
pub fn fallback_for(config: &Config) -> Option<String> {
    if config.api_base_url_from_env {
        return None;
    }
    config.fallback_api_base_url.clone().or_else(|| derive_fallback(&config.api_base_url))
}

/// Whether a send failed because the server could not be reached at all (nothing connected, or nothing
/// answered in time), as opposed to the server answering with an error. A TLS handshake failure is reported
/// by `reqwest` as a connect error, so it counts here, on purpose: the retry is held to the same checks.
pub fn unreachable(err: &reqwest::Error) -> bool {
    err.is_connect() || err.is_timeout()
}

/// Sends an enrolment request to `config`'s address and, only when that cannot be reached, once to
/// the fallback (`fallback_for`). `send` makes the request against the config it is given. When the
/// fallback answers (with anything: a rejection is still an answer) both addresses are stored at `path` as
/// after a successful check-in. The first error is the one returned if the fallback fails too.
pub fn enrol_send<R>(
    config: &Config,
    path: &Path,
    send: impl Fn(&Config) -> std::result::Result<R, reqwest::Error>,
) -> std::result::Result<R, reqwest::Error> {
    let err = match send(config) {
        Ok(answer) => return Ok(answer),
        Err(err) if unreachable(&err) => err,
        Err(err) => return Err(err),
    };
    // The enrolment token goes to whatever address this picks, so a stored fallback somebody wrote by hand
    // (plain http, or another host) is not used for it: only https on the same host, as `follow` requires of
    // an address the server names. A derived fallback always passes.
    let Some(fallback) = fallback_for(config).filter(|fallback| same_server(&config.api_base_url, fallback)) else {
        return Err(err);
    };

    logging::warn(&format!("could not enrol at {}; trying the fallback address {fallback}", config.api_base_url));
    match send(&config.at(&fallback)) {
        Ok(answer) => {
            let addresses = Addresses { primary: fallback, fallback: Some(config.api_base_url.clone()) };
            switch(config, addresses, path, "the configured address could not be reached to enrol");
            Ok(answer)
        }
        Err(fallback_err) => {
            logging::warn(&format!("the fallback address {fallback} did not answer either: {fallback_err:#}"));
            Err(err)
        }
    }
}

/// The bare key a `key = value` line sets, or `None` for a comment, a blank line or a table header.
fn key_of(line: &str) -> Option<&str> {
    let line = line.trim_start();
    if line.starts_with('#') || line.starts_with('[') {
        return None;
    }
    line.split_once('=').map(|(key, _)| key.trim())
}

fn entry(key: &str, value: &str) -> String {
    // `toml::Value`'s Display quotes and escapes, so an address with a quote in it still parses back as itself.
    format!("{key} = {}", toml::Value::String(value.to_string()))
}

/// `contents` with `api_base_url` and `fallback_api_base_url` set to `addresses`, and every other line
/// (comments, the enrollment token) as it was. A missing fallback line goes straight after
/// `api_base_url`, which keeps it a top-level key even if a table follows; `fallback: None` removes it.
pub fn rewrite(contents: &str, addresses: &Addresses) -> String {
    let newline = if contents.contains("\r\n") { "\r\n" } else { "\n" };
    let mut lines: Vec<String> = Vec::new();
    let mut wrote_fallback = false;
    let mut primary_at = None;

    for line in contents.lines() {
        match key_of(line) {
            Some(PRIMARY_KEY) if primary_at.is_none() => {
                primary_at = Some(lines.len());
                lines.push(entry(PRIMARY_KEY, &addresses.primary));
            }
            Some(PRIMARY_KEY) => {}
            Some(FALLBACK_KEY) => {
                if let Some(fallback) = addresses.fallback.as_deref().filter(|_| !wrote_fallback) {
                    lines.push(entry(FALLBACK_KEY, fallback));
                    wrote_fallback = true;
                }
            }
            _ => lines.push(line.to_string()),
        }
    }

    let primary_at = primary_at.unwrap_or_else(|| {
        lines.insert(0, entry(PRIMARY_KEY, &addresses.primary));
        0
    });
    if let Some(fallback) = addresses.fallback.as_deref().filter(|_| !wrote_fallback) {
        lines.insert(primary_at + 1, entry(FALLBACK_KEY, fallback));
        lines.insert(primary_at + 1, "# Written by kintsugi-agent: the address it tries when api_base_url cannot be reached.".to_string());
    }

    let mut rewritten = lines.join(newline);
    rewritten.push_str(newline);
    rewritten
}

/// Stores `addresses` in the config file at `path`. Written beside it and renamed over it, so a crash
/// part-way can never leave a config without an address; on Unix the new file keeps the old one's
/// owner and mode (the Windows copy inherits the directory's ACL, as the original did).
pub fn store(path: &Path, addresses: &Addresses) -> Result<()> {
    let contents = std::fs::read_to_string(path).unwrap_or_default();
    let staging = path.with_extension("toml.partial");
    std::fs::write(&staging, rewrite(&contents, addresses)).with_context(|| format!("could not write {}", staging.display()))?;

    keep_owner_and_mode(path, &staging)
        .context("could not give the new config file the old one's owner and mode")
        .and_then(|()| std::fs::rename(&staging, path).with_context(|| format!("could not replace {}", path.display())))
        .inspect_err(|_| {
            let _ = std::fs::remove_file(&staging);
        })
}

#[cfg(unix)]
fn keep_owner_and_mode(original: &Path, staging: &Path) -> std::io::Result<()> {
    use std::os::unix::fs::MetadataExt;
    let Ok(metadata) = std::fs::metadata(original) else { return Ok(()) };
    std::fs::set_permissions(staging, metadata.permissions())?;
    std::os::unix::fs::chown(staging, Some(metadata.uid()), Some(metadata.gid()))
}

#[cfg(not(unix))]
fn keep_owner_and_mode(_original: &Path, _staging: &Path) -> std::io::Result<()> {
    Ok(())
}

/// `config` moved to `addresses`, stored at `path` (logged, and still used for this run, if that fails).
fn switch(config: &Config, addresses: Addresses, path: &Path, why: &str) -> Config {
    logging::info(&format!(
        "server address: {why}; now using {} with {} as the fallback",
        addresses.primary,
        addresses.fallback.as_deref().unwrap_or("nothing")
    ));
    if let Err(err) = store(path, &addresses) {
        logging::warn(&format!("could not store the server address in {}: {err:#}", path.display()));
    }
    Config { api_base_url: addresses.primary, fallback_api_base_url: addresses.fallback, ..config.clone() }
}

/// Sends this check-in to the configured address and, only if that fails and a fallback is known, once
/// to the fallback, swapping the two when the fallback answers. `send(base, retry)` sends the check-in
/// to one address, with the usual retries when `retry`. Returns the answer and, when the addresses
/// changed, the config to use from here on.
pub fn register<R>(config: &Config, path: &Path, send: impl Fn(&str, bool) -> Result<R>) -> Result<(R, Option<Config>)> {
    let err = match send(&config.api_base_url, true) {
        Ok(answer) => return Ok((answer, None)),
        Err(err) => err,
    };
    let Some(fallback) = fallback_for(config) else {
        return Err(err);
    };
    let fallback = fallback.as_str();

    logging::warn(&format!("could not check in at {}; trying the fallback address {fallback}", config.api_base_url));
    match send(fallback, false) {
        Ok(answer) => {
            let addresses = Addresses { primary: fallback.to_string(), fallback: Some(config.api_base_url.clone()) };
            Ok((answer, Some(switch(config, addresses, path, "the configured address could not be reached"))))
        }
        Err(fallback_err) => {
            logging::warn(&format!("the fallback address {fallback} did not answer either: {fallback_err:#}"));
            Err(err)
        }
    }
}

/// Follows the address the server named in its check-in answer. `probe(base)` sends a check-in there,
/// once. Returns the config to use from here on when the stored addresses changed.
pub fn follow(config: &Config, path: &Path, advertised: Option<&str>, probe: impl Fn(&str) -> Result<()>) -> Option<Config> {
    let advertised = advertised.map(str::trim).filter(|advertised| !advertised.is_empty())?;
    if config.api_base_url_from_env || same_address(&config.api_base_url, advertised) {
        return None;
    }
    if !same_server(&config.api_base_url, advertised) {
        logging::warn(&format!(
            "the server named {advertised} as its address, which is not https on the host this agent uses ({}); ignoring it",
            config.api_base_url
        ));
        return None;
    }

    let reachable = probe(advertised)
        .inspect_err(|err| logging::warn(&format!("the server's address {advertised} could not be reached from here: {err:#}")))
        .is_ok();
    let addresses = after_advertised(&config.api_base_url, config.fallback_api_base_url.as_deref(), advertised, reachable)?;
    let why = if reachable { "moved to the address the server named" } else { "kept the address that works here" };
    Some(switch(config, addresses, path, why))
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::cell::RefCell;

    const OLD: &str = "https://patch.example.test:8443";
    const NEW: &str = "https://patch.example.test";

    fn config(primary: &str, fallback: Option<&str>) -> Config {
        Config {
            api_base_url: primary.to_string(),
            fallback_api_base_url: fallback.map(str::to_string),
            api_base_url_from_env: false,
            enrollment_token: Some("token".to_string()),
        }
    }

    fn temp_config(name: &str, contents: &str) -> std::path::PathBuf {
        let dir = std::env::temp_dir().join(format!("kintsugi-api-address-{}-{name}", std::process::id()));
        std::fs::create_dir_all(&dir).unwrap();
        let path = dir.join("config.toml");
        std::fs::write(&path, contents).unwrap();
        path
    }

    #[test]
    fn same_address_ignores_case_a_trailing_slash_and_the_default_port() {
        assert!(same_address("https://Patch.example.test/", NEW));
        assert!(same_address("https://patch.example.test:443", NEW));
        assert!(!same_address(OLD, NEW));
    }

    #[test]
    fn the_server_may_change_the_port_but_not_the_host_or_the_scheme() {
        assert!(same_server(OLD, NEW));
        assert!(same_server(OLD, "https://PATCH.example.test:9443"));
        assert!(!same_server(OLD, "https://elsewhere.example.test"));
        assert!(!same_server(OLD, "http://patch.example.test"));
        assert!(!same_server(OLD, "not a url"));
    }

    #[test]
    fn a_reachable_address_becomes_primary_and_the_old_one_the_fallback() {
        assert_eq!(
            after_advertised(OLD, None, NEW, true),
            Some(Addresses { primary: NEW.to_string(), fallback: Some(OLD.to_string()) })
        );
    }

    #[test]
    fn an_unreachable_address_is_kept_as_the_fallback_once() {
        assert_eq!(
            after_advertised(OLD, None, NEW, false),
            Some(Addresses { primary: OLD.to_string(), fallback: Some(NEW.to_string()) })
        );
        assert_eq!(after_advertised(OLD, Some(NEW), NEW, false), None);
    }

    #[test]
    fn rewrite_changes_only_the_address_lines() {
        let before = "# comment\napi_base_url = \"https://patch.example.test:8443\"\n\nenrollment_token = \"t\"\n";
        let after = rewrite(before, &Addresses { primary: NEW.to_string(), fallback: Some(OLD.to_string()) });
        assert_eq!(
            after,
            "# comment\napi_base_url = \"https://patch.example.test\"\n\
             # Written by kintsugi-agent: the address it tries when api_base_url cannot be reached.\n\
             fallback_api_base_url = \"https://patch.example.test:8443\"\n\nenrollment_token = \"t\"\n"
        );
        // Run again with the two swapped: both lines are replaced where they stand, and nothing is added.
        let swapped = rewrite(&after, &Addresses { primary: OLD.to_string(), fallback: Some(NEW.to_string()) });
        assert_eq!(swapped.matches("api_base_url = ").count(), 2);
        assert!(swapped.contains("\napi_base_url = \"https://patch.example.test:8443\"\n"));
        assert!(swapped.contains("\nfallback_api_base_url = \"https://patch.example.test\"\n"));
    }

    #[test]
    fn rewrite_keeps_windows_line_endings_and_adds_a_missing_address_first() {
        let after = rewrite("enrollment_token = \"t\"\r\n[table]\r\nkey = 1\r\n", &Addresses { primary: NEW.to_string(), fallback: None });
        assert_eq!(after, "api_base_url = \"https://patch.example.test\"\r\nenrollment_token = \"t\"\r\n[table]\r\nkey = 1\r\n");
        let parsed: toml::Value = toml::from_str(&after).unwrap();
        assert_eq!(parsed["api_base_url"].as_str(), Some(NEW));
    }

    #[test]
    fn store_writes_a_file_the_agent_reads_back() {
        let path = temp_config("store", "api_base_url = \"https://patch.example.test:8443\"\nenrollment_token = \"t\"\n");
        store(&path, &Addresses { primary: NEW.to_string(), fallback: Some(OLD.to_string()) }).unwrap();
        let parsed: toml::Value = toml::from_str(&std::fs::read_to_string(&path).unwrap()).unwrap();
        assert_eq!(parsed["api_base_url"].as_str(), Some(NEW));
        assert_eq!(parsed["fallback_api_base_url"].as_str(), Some(OLD));
        assert_eq!(parsed["enrollment_token"].as_str(), Some("t"));
        assert!(!path.with_extension("toml.partial").exists());
    }

    #[test]
    fn register_uses_the_fallback_only_when_the_address_fails_and_then_swaps() {
        let path = temp_config("failover", "api_base_url = \"https://patch.example.test:8443\"\n");
        let tried = RefCell::new(Vec::new());
        let (answer, moved) = register(&config(OLD, Some(NEW)), &path, |base, retry| {
            tried.borrow_mut().push((base.to_string(), retry));
            if base == OLD { anyhow::bail!("blocked") } else { Ok(7) }
        })
        .unwrap();
        assert_eq!(answer, 7);
        assert_eq!(*tried.borrow(), vec![(OLD.to_string(), true), (NEW.to_string(), false)]);
        let moved = moved.unwrap();
        assert_eq!((moved.api_base_url.as_str(), moved.fallback_api_base_url.as_deref()), (NEW, Some(OLD)));
        assert_eq!(moved.enrollment_token.as_deref(), Some("token"));
    }

    #[test]
    fn register_changes_nothing_when_the_address_works_or_there_is_no_fallback() {
        let path = temp_config("no-failover", "");
        let (_, moved) = register(&config(OLD, Some(NEW)), &path, |_, _| Ok(())).unwrap();
        assert!(moved.is_none());
        assert!(register(&config(OLD, None), &path, |_, _| -> Result<()> { anyhow::bail!("blocked") }).is_err());
    }

    #[test]
    fn follow_moves_to_a_reachable_address_and_ignores_another_host() {
        let path = temp_config("follow", "api_base_url = \"https://patch.example.test:8443\"\n");
        let moved = follow(&config(OLD, None), &path, Some(NEW), |_| Ok(())).unwrap();
        assert_eq!((moved.api_base_url.as_str(), moved.fallback_api_base_url.as_deref()), (NEW, Some(OLD)));

        let probed = RefCell::new(0);
        let probe = |_: &str| -> Result<()> {
            *probed.borrow_mut() += 1;
            Ok(())
        };
        assert!(follow(&config(OLD, None), &path, Some("https://elsewhere.example.test"), probe).is_none());
        assert!(follow(&config(OLD, None), &path, Some("https://patch.example.test:8443/"), probe).is_none());
        assert!(follow(&config(OLD, None), &path, None, probe).is_none());
        assert_eq!(*probed.borrow(), 0);
    }

    #[test]
    fn a_fallback_is_derived_by_swapping_8443_and_443() {
        assert_eq!(derive_fallback("https://patch.example.test:8443").as_deref(), Some("https://patch.example.test"));
        assert_eq!(derive_fallback("https://patch.example.test").as_deref(), Some("https://patch.example.test:8443"));
        assert_eq!(derive_fallback("https://patch.example.test:443/").as_deref(), Some("https://patch.example.test:8443/"));
        assert_eq!(derive_fallback("https://patch.example.test:8443/base").as_deref(), Some("https://patch.example.test/base"));
    }

    #[test]
    fn no_fallback_is_derived_for_another_port_or_plain_http() {
        assert_eq!(derive_fallback("https://patch.example.test:9000"), None);
        assert_eq!(derive_fallback("http://patch.example.test:8443"), None);
        assert_eq!(derive_fallback("http://patch.example.test"), None);
        assert_eq!(derive_fallback("not a url"), None);
    }

    #[test]
    fn a_stored_fallback_wins_and_the_environment_override_derives_nothing() {
        assert_eq!(fallback_for(&config(OLD, None)).as_deref(), Some(NEW));
        assert_eq!(fallback_for(&config(OLD, Some("https://other.example.test"))).as_deref(), Some("https://other.example.test"));
        let pinned = Config { api_base_url_from_env: true, ..config(OLD, None) };
        assert_eq!(fallback_for(&pinned), None);
    }

    #[test]
    fn register_uses_a_derived_fallback_when_none_is_stored() {
        let path = temp_config("derived", "api_base_url = \"https://patch.example.test:8443\"\n");
        let (answer, moved) = register(&config(OLD, None), &path, |base, _| if base == OLD { anyhow::bail!("blocked") } else { Ok(1) }).unwrap();
        assert_eq!(answer, 1);
        let moved = moved.unwrap();
        assert_eq!((moved.api_base_url.as_str(), moved.fallback_api_base_url.as_deref()), (NEW, Some(OLD)));
    }

    /// A real connect failure: nothing listens on port 1 of the loopback address.
    fn refused() -> reqwest::Error {
        reqwest::blocking::Client::new().get("http://127.0.0.1:1/").send().unwrap_err()
    }

    #[test]
    fn enrolment_retries_at_the_fallback_after_a_connect_failure_and_stores_both() {
        let path = temp_config("enrol", "api_base_url = \"https://patch.example.test:8443\"\n");
        let tried = RefCell::new(Vec::new());
        let answer = enrol_send(&config(OLD, None), &path, |c| {
            tried.borrow_mut().push(c.api_base_url.clone());
            if c.api_base_url == OLD { Err(refused()) } else { Ok(5) }
        })
        .unwrap();
        assert_eq!(answer, 5);
        assert_eq!(*tried.borrow(), vec![OLD.to_string(), NEW.to_string()]);
        let parsed: toml::Value = toml::from_str(&std::fs::read_to_string(&path).unwrap()).unwrap();
        assert_eq!(parsed["api_base_url"].as_str(), Some(NEW));
        assert_eq!(parsed["fallback_api_base_url"].as_str(), Some(OLD));
    }

    #[test]
    fn enrolment_does_not_retry_when_the_server_answered_or_the_address_is_pinned() {
        let path = temp_config("enrol-no-retry", "");
        let tried = RefCell::new(0);
        // The server answering (even with a rejection) is `Ok` at this level, so there is one send only.
        assert!(enrol_send(&config(OLD, None), &path, |_| { *tried.borrow_mut() += 1; Ok(()) }).is_ok());
        assert_eq!(*tried.borrow(), 1);

        let pinned = Config { api_base_url_from_env: true, ..config(OLD, None) };
        assert!(enrol_send(&pinned, &path, |_| -> std::result::Result<(), reqwest::Error> { *tried.borrow_mut() += 1; Err(refused()) }).is_err());
        assert_eq!(*tried.borrow(), 2);

        // Port 9000 derives nothing, so a connect failure is final.
        assert!(enrol_send(&config("https://patch.example.test:9000", None), &path, |_| -> std::result::Result<(), reqwest::Error> { *tried.borrow_mut() += 1; Err(refused()) }).is_err());
        assert_eq!(*tried.borrow(), 3);
    }

    #[test]
    fn enrolment_never_retries_at_a_hand_written_http_or_other_host_fallback() {
        let path = temp_config("enrol-unsafe", "");
        for unsafe_fallback in ["http://patch.example.test", "https://elsewhere.example.test", "http://elsewhere.example.test:8443"] {
            let tried = RefCell::new(Vec::new());
            let result = enrol_send(&config(OLD, Some(unsafe_fallback)), &path, |c| -> std::result::Result<(), reqwest::Error> {
                tried.borrow_mut().push(c.api_base_url.clone());
                Err(refused())
            });
            assert!(result.is_err());
            assert_eq!(*tried.borrow(), vec![OLD.to_string()], "{unsafe_fallback} must not receive the enrolment token");
        }
    }

    #[test]
    fn enrolment_retries_at_a_stored_https_fallback_on_the_same_host() {
        let path = temp_config("enrol-stored", "");
        let tried = RefCell::new(Vec::new());
        let result = enrol_send(&config(OLD, Some("https://patch.example.test:9443")), &path, |c| {
            tried.borrow_mut().push(c.api_base_url.clone());
            if c.api_base_url == OLD { Err(refused()) } else { Ok(()) }
        });
        assert!(result.is_ok());
        assert_eq!(tried.borrow().len(), 2);
    }

    #[test]
    fn follow_never_overrides_an_address_set_in_the_environment() {
        let path = temp_config("env", "");
        let pinned = Config { api_base_url_from_env: true, ..config(OLD, None) };
        assert!(follow(&pinned, &path, Some(NEW), |_| Ok(())).is_none());
        assert!(register(&Config { fallback_api_base_url: Some(NEW.to_string()), ..pinned }, &path, |base, _| {
            if base == OLD { anyhow::bail!("blocked") } else { Ok(()) }
        })
        .is_err());
    }
}
