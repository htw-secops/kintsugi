//! Windows KB numbers the server wants patched first (updates that close known-exploited vulnerabilities).
//!
//! Server contract, mirrored by hand (the server side is written separately):
//! `GET {server}/api/priority-updates` over the same mutual-TLS client as `/api/security-agent-providers`.
//! Response JSON: `{"kbs":["KB5132061","KB5130001"]}`, at most [`MAX_KBS`] entries.
//!
//! **Priority only changes order.** The list is never used to select an update: the download and install
//! scripts sort what they would already handle, and an update that is not pending, is a feature upgrade,
//! or is outside the approval policy stays out. **Fail open:** any failure (no route, timeout, bad JSON)
//! is a warning and an empty list, and patching carries on in the normal order.
//!
//! Every KB is checked against `^KB[0-9]{6,8}$` here, before it can be quoted into a PowerShell script.

use std::sync::Mutex;
use std::time::Duration;

use crate::config::Config;

/// Most entries read from one response; the rest are ignored.
const MAX_KBS: usize = 200;

/// One attempt, short: this must never hold up a check-in or a patch pass.
const FETCH_TIMEOUT: Duration = Duration::from_secs(10);

/// The list from the last [`refresh`]. Empty until then, which is the normal order.
static CURRENT: Mutex<Vec<String>> = Mutex::new(Vec::new());

/// The current list, every entry already validated.
pub fn current() -> Vec<String> {
    CURRENT.lock().map(|list| list.clone()).unwrap_or_default()
}

/// Fetches the list once and keeps it for the passes that follow. Never fails: on any error the list is empty.
pub fn refresh(client: &reqwest::blocking::Client, config: &Config) {
    let list = match fetch(client, config) {
        Ok(list) => list,
        Err(err) => {
            crate::logging::warn(&format!("could not fetch the priority updates; patching in the normal order: {err:#}"));
            Vec::new()
        }
    };
    if let Ok(mut guard) = CURRENT.lock() {
        *guard = list;
    }
}

fn fetch(client: &reqwest::blocking::Client, config: &Config) -> anyhow::Result<Vec<String>> {
    let response = client.get(config.priority_updates_url()).timeout(FETCH_TIMEOUT).send()?;
    anyhow::ensure!(response.status().is_success(), "request rejected (HTTP {})", response.status());
    Ok(parse(&response.text()?))
}

/// `KB` and 6 to 8 digits, nothing else. Uppercase only: the server sends this form.
pub fn is_kb(value: &str) -> bool {
    value.strip_prefix("KB").is_some_and(|digits| (6..=8).contains(&digits.len()) && digits.bytes().all(|b| b.is_ascii_digit()))
}

/// The valid KBs of a response body, first [`MAX_KBS`] entries, without repeats. Bad JSON, a wrong shape
/// or invalid entries give fewer entries, never an error.
pub fn parse(body: &str) -> Vec<String> {
    let Ok(value) = serde_json::from_str::<serde_json::Value>(body) else {
        return Vec::new();
    };
    let mut kbs: Vec<String> = Vec::new();
    for kb in value.get("kbs").and_then(|v| v.as_array()).into_iter().flatten().take(MAX_KBS).filter_map(|v| v.as_str()) {
        if is_kb(kb) && !kbs.iter().any(|k| k == kb) {
            kbs.push(kb.to_string());
        }
    }
    kbs
}

/// The PowerShell array literal for `kbs`, for the scripts that read `$priorityKbs`. Entries that fail
/// [`is_kb`] are dropped again here, so a caller cannot put anything else into a script.
pub fn powershell_list(kbs: &[String]) -> String {
    format!("@({})", kbs.iter().filter(|kb| is_kb(kb)).map(|kb| format!("'{kb}'")).collect::<Vec<_>>().join(","))
}

/// Sort helper shared by the download and install scripts: true when one of the update's `KBArticleIDs`
/// (digits only) is in `$priorityKbs`.
pub const POWERSHELL_TEST: &str = r#"
function Test-PriorityKb($update) {
    foreach ($id in $update.KBArticleIDs) { if ($priorityKbs -contains ("KB" + $id)) { return $true } }
    return $false
}
"#;

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_valid_list_is_parsed() {
        assert_eq!(parse(r#"{"kbs":["KB5132061","KB5130001"]}"#), vec!["KB5132061", "KB5130001"]);
    }

    #[test]
    fn junk_entries_are_dropped_and_repeats_kept_once() {
        let body = r#"{"kbs":["KB5132061","kb5132061","KB12345","KB123456789","KB","5132061",42,null,"KB5132061 ","KB5132061"]}"#;
        assert_eq!(parse(body), vec!["KB5132061"]);
    }

    #[test]
    fn an_injection_string_is_dropped() {
        let body = r#"{"kbs":["KB1'; Remove-Item C:\\ #","KB5132061'; Remove-Item C:\\ #","KB5130001"]}"#;
        assert_eq!(parse(body), vec!["KB5130001"]);
        assert!(!powershell_list(&["KB1'; Remove-Item C:\\ #".to_string()]).contains("Remove-Item"));
    }

    #[test]
    fn bad_json_or_a_wrong_shape_gives_an_empty_list() {
        for body in ["", "not json", "[]", r#"{"kbs":"KB5132061"}"#, r#"{"other":[]}"#, "null"] {
            assert!(parse(body).is_empty(), "{body}");
        }
    }

    #[test]
    fn only_the_first_200_entries_are_read() {
        let entries: Vec<String> = (0..300).map(|i| format!("\"KB{}\"", 100000 + i)).collect();
        assert_eq!(parse(&format!(r#"{{"kbs":[{}]}}"#, entries.join(","))).len(), MAX_KBS);
    }

    #[test]
    fn the_script_list_is_quoted_and_empty_is_an_empty_array() {
        assert_eq!(powershell_list(&["KB5132061".into(), "KB5130001".into()]), "@('KB5132061','KB5130001')");
        assert_eq!(powershell_list(&[]), "@()");
    }
}
