//! Wi-Fi networks (IP-1266, this agent's half IP-1268): the networks an administrator put on the Wi-Fi screen, written,
//! adopted and kept right at each hourly check-in, as SYSTEM. Replaces the NinjaOne "Deploy Wi-Fi Profile" script. The
//! server's half is "Wi-Fi networks" in `src/CLAUDE.md`; the wire shapes are mirrored by hand here (see
//! `.claude/rules/hand-mirrored-dtos.md`). The macOS and Linux agents' `wifi.rs` carry the part above the
//! `// ---- Windows ----` line byte for byte (`clients/CLAUDE.md`, "Wi-Fi networks: what the three agents share"):
//! change it in all three or in none, and check with `diff`.
//!
//! **Nothing is acted on until it is checked here.** Each network carries the server's signature over
//! [`canonical_text`], made when an administrator saved it. The agent rebuilds that text byte for byte, checks it with the
//! key pinned at enrolment, and re-applies every field rule by hand ([`check_fields`]). One that fails any of it is
//! reported `Failed` with the reason and not acted on.
//!
//! **The passphrase is never kept and never logged.** `wifi.json` holds no passphrase, and every detail and log line passes
//! through [`redact`].
//!
//! **A profile that is already current is never rewritten** ([`plan`]): rewriting the network a laptop is joined to can
//! drop the connection. It is written on a new revision, a changed name, a missing profile, or first adoption.
//!
//! **It removes only two kinds of profile**: one on its own list (`wifi.json`) whose network is no longer served, and an
//! SSID in a served network's signed `replaces`, or that network's own previous SSID after a rename, once the network has
//! been seen joined on this device (`ever_joined`). An SSID still served in any form, a refused one included, is never
//! removed ([`removals_after`]).
//!
//! **When.** The timer check-in only, in the privileged half. Never on a server, never without an identity. Reported every
//! run, even with nothing served; a failed fetch reports nothing and removes nothing.

use std::collections::BTreeMap;
use std::fs;
use std::path::Path;

use serde::{Deserialize, Deserializer, Serialize};

use crate::config::{self, Config};
use crate::identity::AgentIdentity;
use crate::logging;

/// The agent acts on at most this many networks; the rest are reported `Failed` ("refused: more than 50 networks"), so
/// the report always fits the server's 50 results.
const MAX_NETWORKS: usize = 50;

/// Well under the server's accepted length; the server keeps 1000 of it.
const MAX_DETAIL_CHARS: usize = 2000;

/// `WifiNetwork.MaxReplaces`.
const MAX_REPLACES: usize = 20;

/// `GET /api/wifi-networks`: the response.
#[derive(Debug, Clone, Default, PartialEq, Eq, Deserialize)]
#[serde(rename_all = "camelCase")]
struct FetchResponse {
    #[serde(default, deserialize_with = "null_as_empty")]
    networks: Vec<ServedNetwork>,
}

/// One served network. `security` is a string, never an enum, so a word a newer server adds fails that network only.
#[derive(Debug, Clone, PartialEq, Eq, Deserialize)]
#[serde(rename_all = "camelCase")]
struct ServedNetwork {
    id: String,
    revision: i64,
    ssid: String,
    security: String,
    passphrase: String,
    hidden: bool,
    #[serde(default, deserialize_with = "null_as_empty")]
    replaces: Vec<String>,
    signature: String,
}

fn null_as_empty<'de, D: Deserializer<'de>, T: Deserialize<'de>>(deserializer: D) -> Result<Vec<T>, D::Error> {
    Ok(Option::<Vec<T>>::deserialize(deserializer)?.unwrap_or_default())
}

/// `POST /api/wifi-results`: the request.
#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
struct Report<'a> {
    serial_number: &'a str,
    results: &'a [WifiResult],
}

/// One network's outcome. `state` is `Installed`, `Failed` or `NotApplicable`; `joined` is `None` when the device could
/// not tell. Only a managed network's joined state is ever reported, never the name of any other network.
#[derive(Debug, Clone, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
struct WifiResult {
    network_id: String,
    state: &'static str,
    revision: i64,
    joined: Option<bool>,
    detail: String,
}

impl WifiResult {
    fn new(network: &ServedNetwork, state: &'static str, joined: Option<bool>, detail: &str, passphrases: &[&str]) -> WifiResult {
        WifiResult {
            network_id: network.id.clone(),
            state,
            revision: network.revision,
            joined,
            detail: cut(&redact(detail, passphrases), MAX_DETAIL_CHARS),
        }
    }
}

/// The security types this agent knows: the PSK family. Open networks are refused outright, and Enterprise is not built.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum Security {
    Wpa2Personal,
    Wpa3Personal,
    Wpa2Wpa3Personal,
}

impl Security {
    fn parse(word: &str) -> Option<Security> {
        match word {
            "Wpa2Personal" => Some(Security::Wpa2Personal),
            "Wpa3Personal" => Some(Security::Wpa3Personal),
            "Wpa2Wpa3Personal" => Some(Security::Wpa2Wpa3Personal),
            _ => None,
        }
    }
}

/// A served network with the outcome of checking it: the security type it parsed to, or why it was refused.
type Checked = (ServedNetwork, Result<Security, String>);

/// The text a network's signature covers, byte for byte `WifiNetwork.CanonicalTextFor` on the server;
/// `WifiNetworkTests.TheSignedTextIsFixed` and [`tests::the_signed_text_is_the_servers`] pin the same vectors. `replaces`
/// sorts ordinally, which is what `sort` on `String`s does and what the server's `StringComparer.Ordinal` does.
fn canonical_text(id: &str, revision: i64, ssid: &str, security: &str, passphrase: &str, hidden: bool, replaces: &[String]) -> String {
    let mut sorted = replaces.to_vec();
    sorted.sort();
    let mut lines = vec![
        "kintsugi-wifi-v1".to_string(),
        id.to_string(),
        revision.to_string(),
        ssid.to_string(),
        security.to_string(),
        passphrase.to_string(),
        (if hidden { "hidden" } else { "broadcast" }).to_string(),
    ];
    lines.extend(sorted);
    lines.join("\n")
}

/// Two SSIDs are the same network when they match ignoring case: a Windows profile is named by its SSID, and those names
/// ignore case. Lower-casing both sides keeps a removal from ever missing a served name.
fn same_ssid(a: &str, b: &str) -> bool {
    a.to_lowercase() == b.to_lowercase()
}

/// `WifiNetwork`'s SSID rule: 1 to 32 bytes of UTF-8, no control characters, no leading or trailing space, not starting
/// with `-` (an SSID reaches `networksetup` and `nmcli` as an argument on the other two agents).
fn is_ssid(text: &str) -> bool {
    !text.is_empty()
        && text.len() <= 32
        && !text.chars().any(char::is_control)
        && !text.starts_with(' ')
        && !text.ends_with(' ')
        && !text.starts_with('-')
}

/// 8 to 63 characters, each printable ASCII (U+0020 to U+007E).
fn is_passphrase(text: &str) -> bool {
    (8..=63).contains(&text.chars().count()) && text.chars().all(|c| ('\u{20}'..='\u{7e}').contains(&c))
}

/// A GUID as `Guid.ToString()` writes it: lowercase, hyphenated. It is the key of `wifi.json` and, on Windows, seeds the
/// profile's MAC randomisation seed.
fn is_guid(text: &str) -> bool {
    text.len() == 36
        && text.char_indices().all(|(i, c)| match i {
            8 | 13 | 18 | 23 => c == '-',
            _ => c.is_ascii_digit() || ('a'..='f').contains(&c),
        })
}

/// Every field rule in the wire contract, re-applied here whatever the server says.
fn check_fields(n: &ServedNetwork) -> Result<Security, String> {
    if !is_guid(&n.id) {
        return Err("refused: the network's id is not a lowercase GUID".to_string());
    }
    if n.revision < 1 {
        return Err("refused: the network's revision is below 1".to_string());
    }
    if !is_ssid(&n.ssid) {
        return Err("refused: the network's name is not a valid SSID (1 to 32 bytes, no control characters, no space at either end, not starting with '-')".to_string());
    }
    let Some(security) = Security::parse(&n.security) else {
        return Err(format!("refused: security type '{}' is not one this agent knows", cut(&n.security, 40)));
    };
    if !is_passphrase(&n.passphrase) {
        return Err("refused: the passphrase is not 8 to 63 printable ASCII characters".to_string());
    }
    if n.replaces.len() > MAX_REPLACES {
        return Err(format!("refused: more than {MAX_REPLACES} replaced networks"));
    }
    if n.replaces.iter().any(|r| !is_ssid(r)) {
        return Err("refused: a replaced network's name is not a valid SSID".to_string());
    }
    if n.replaces.iter().any(|r| same_ssid(r, &n.ssid)) {
        return Err("refused: a network cannot replace its own name".to_string());
    }
    Ok(security)
}

/// The field rules, then the signature against the key pinned at enrolment.
fn verify(identity: &AgentIdentity, n: &ServedNetwork) -> Result<Security, String> {
    let security = check_fields(n)?;
    let text = canonical_text(&n.id, n.revision, &n.ssid, &n.security, &n.passphrase, n.hidden, &n.replaces);
    crate::identity::verify_artifact_signature(identity, &text, &n.signature)
        .map_err(|err| format!("refused: the network's signature does not match what Kintsugi signed ({err:#})"))?;
    Ok(security)
}

/// Checks every served network, in order, with `verify`. Past the 50th, a repeated id and a repeated name (ignoring case)
/// are refused without being acted on, so two networks can never fight over one profile or one `wifi.json` entry. A
/// refused network is still *served*: [`plan`] and [`removals_after`] never remove its name.
fn screen(served: Vec<ServedNetwork>, verify: &dyn Fn(&ServedNetwork) -> Result<Security, String>) -> Vec<Checked> {
    let mut out: Vec<Checked> = Vec::with_capacity(served.len());
    for (index, network) in served.into_iter().enumerate() {
        let outcome = if index >= MAX_NETWORKS {
            Err(format!("refused: more than {MAX_NETWORKS} networks"))
        } else if out.iter().any(|(earlier, ok)| ok.is_ok() && (earlier.id == network.id || same_ssid(&earlier.ssid, &network.ssid))) {
            Err("refused: another network served to this device has the same id or name".to_string())
        } else {
            verify(&network)
        };
        out.push((network, outcome));
    }
    out
}

/// What this agent knows it manages, kept in `wifi.json`. It holds no passphrase.
#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
struct WifiState {
    /// By network id.
    networks: BTreeMap<String, Managed>,
}

#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
struct Managed {
    ssid: String,
    revision: i64,
    /// Seen joined at a check-in, since this SSID was written: the gate on every `replaces` removal.
    ever_joined: bool,
    /// Names this network had before a rename, still to be removed once `ever_joined`.
    retired: Vec<String>,
}

impl WifiState {
    /// Missing or unreadable means empty: the next run adopts what is there.
    fn load_from(path: &Path) -> WifiState {
        fs::read_to_string(path).ok().and_then(|text| serde_json::from_str(&text).ok()).unwrap_or_default()
    }

    fn save_to(&self, path: &Path) {
        if let Err(err) = serde_json::to_string_pretty(self).map_err(anyhow::Error::from).and_then(|text| fs::write(path, text).map_err(Into::into)) {
            logging::warn(&format!("wifi: could not write {}: {err:#}", path.display()));
        }
    }

    fn load() -> WifiState {
        WifiState::load_from(&config::wifi_state_path())
    }

    fn save(&self) {
        self.save_to(&config::wifi_state_path());
    }
}

/// What one run will do, decided from what was served and `wifi.json`, with nothing written yet.
#[derive(Debug, PartialEq, Eq)]
struct Plan<'a> {
    /// Verified networks to write: new, a new revision, a new name, or no profile on the device.
    writes: Vec<(&'a ServedNetwork, Security)>,
    /// Verified networks already current.
    keeps: Vec<(&'a ServedNetwork, Security)>,
    /// Entries whose network is no longer served at all: the id, and the profile SSID to remove, or `None` when that name
    /// is still served by another network, in which case the entry is only dropped.
    forget: Vec<(String, Option<String>)>,
}

/// `present(ssid)`: whether a profile with that SSID exists on the device, ignoring case.
fn plan<'a>(served: &'a [Checked], state: &WifiState, present: &dyn Fn(&str) -> bool) -> Plan<'a> {
    let mut plan = Plan { writes: Vec::new(), keeps: Vec::new(), forget: Vec::new() };
    for (network, outcome) in served {
        let Ok(security) = outcome else { continue };
        let write = match state.networks.get(&network.id) {
            None => true,
            Some(entry) => entry.revision != network.revision || entry.ssid != network.ssid || !present(&network.ssid),
        };
        if write {
            plan.writes.push((network, *security));
        } else {
            plan.keeps.push((network, *security));
        }
    }
    for (id, entry) in &state.networks {
        if served.iter().any(|(network, _)| network.id == *id) {
            continue;
        }
        let still_named = served.iter().any(|(network, _)| same_ssid(&network.ssid, &entry.ssid));
        plan.forget.push((id.clone(), if still_named { None } else { Some(entry.ssid.clone()) }));
    }
    plan
}

/// The state after a write or a keep (`write_ok` is true for a keep). A failed write leaves the entry untouched. A rename
/// retires the old name and starts `ever_joined` again: the new profile has not been seen joined.
fn apply_outcome(state: &mut WifiState, network: &ServedNetwork, write_ok: bool, joined: Option<bool>) {
    if !write_ok {
        return;
    }
    let entry = state.networks.entry(network.id.clone()).or_default();
    if !entry.ssid.is_empty() && entry.ssid != network.ssid {
        if !same_ssid(&entry.ssid, &network.ssid) && !entry.retired.iter().any(|r| same_ssid(r, &entry.ssid)) {
            entry.retired.push(entry.ssid.clone());
        }
        entry.ever_joined = false;
    }
    entry.ssid = network.ssid.clone();
    entry.revision = network.revision;
    entry.ever_joined |= joined == Some(true);
    // A name given up and taken back (A to B to A) is no longer to be removed.
    entry.retired.retain(|r| !same_ssid(r, &network.ssid));
}

/// The profiles to remove once a network has been joined: each SSID in its signed `replaces`, plus each of its `retired`
/// names, as `(network id, ssid)`. Never a name any served network has, a refused one included. The caller removes one only
/// while it is present, and on success (or when it is already gone) calls [`drop_retired`].
fn removals_after(state: &WifiState, served: &[Checked]) -> Vec<(String, String)> {
    let mut out: Vec<(String, String)> = Vec::new();
    for (network, outcome) in served {
        if outcome.is_err() {
            continue;
        }
        let Some(entry) = state.networks.get(&network.id) else { continue };
        if !entry.ever_joined {
            continue;
        }
        for ssid in network.replaces.iter().chain(entry.retired.iter()) {
            let served_name = served.iter().any(|(other, _)| same_ssid(&other.ssid, ssid));
            let already = out.iter().any(|(id, s)| *id == network.id && same_ssid(s, ssid));
            if !served_name && !already {
                out.push((network.id.clone(), ssid.clone()));
            }
        }
    }
    out
}

/// A retired name is done with: removed, or found already gone. (`replaces` are not stored, so they are simply tried again
/// while present.)
fn drop_retired(state: &mut WifiState, network_id: &str, ssid: &str) {
    if let Some(entry) = state.networks.get_mut(network_id) {
        entry.retired.retain(|r| !same_ssid(r, ssid));
    }
}

/// The first `max` characters, on a char boundary.
fn cut(text: &str, max: usize) -> String {
    match text.char_indices().nth(max) {
        Some((at, _)) => text[..at].to_string(),
        None => text.to_string(),
    }
}

/// `text` with every served passphrase replaced by `[passphrase]`, longest first so one that contains another goes whole.
/// Every detail and every log line passes through here.
fn redact(text: &str, passphrases: &[&str]) -> String {
    let mut sorted: Vec<&str> = passphrases.iter().copied().filter(|p| !p.is_empty()).collect();
    sorted.sort_by_key(|p| std::cmp::Reverse(p.len()));
    let mut out = text.to_string();
    for passphrase in sorted {
        out = out.replace(passphrase, "[passphrase]");
    }
    out
}


#[cfg(test)]
mod tests {
    use super::*;

    fn id(n: u32) -> String {
        format!("6f1c2a9e-0000-4000-8000-{n:012}")
    }

    fn net(n: u32, ssid: &str) -> ServedNetwork {
        ServedNetwork {
            id: id(n),
            revision: 1,
            ssid: ssid.to_string(),
            security: "Wpa2Personal".to_string(),
            passphrase: "correct horse battery".to_string(),
            hidden: true,
            replaces: Vec::new(),
            signature: "sig".to_string(),
        }
    }

    fn ok(n: ServedNetwork) -> Checked {
        let security = check_fields(&n);
        (n, security)
    }

    fn entry(ssid: &str, revision: i64, ever_joined: bool, retired: &[&str]) -> Managed {
        Managed { ssid: ssid.to_string(), revision, ever_joined, retired: retired.iter().map(|s| s.to_string()).collect() }
    }

    fn state(entries: &[(u32, Managed)]) -> WifiState {
        WifiState { networks: entries.iter().map(|(n, m)| (id(*n), m.clone())).collect() }
    }

    /// Pinned on both ends: `WifiNetworkTests.TheSignedTextIsFixed` holds the same bytes. Change one side alone and every
    /// agent refuses every network.
    #[test]
    fn the_signed_text_is_the_servers() {
        assert_eq!(
            canonical_text(
                "6f1c2a9e-0000-4000-8000-000000000001",
                3,
                "Example Corp Wi-Fi",
                "Wpa2Wpa3Personal",
                "correct horse battery",
                true,
                &["Example Old".into(), "Example Guest".into()]
            ),
            "kintsugi-wifi-v1\n6f1c2a9e-0000-4000-8000-000000000001\n3\nExample Corp Wi-Fi\nWpa2Wpa3Personal\ncorrect horse battery\nhidden\nExample Guest\nExample Old"
        );
        assert_eq!(
            canonical_text("6f1c2a9e-0000-4000-8000-000000000001", 3, "Example Corp Wi-Fi", "Wpa2Wpa3Personal", "correct horse battery", false, &[]),
            "kintsugi-wifi-v1\n6f1c2a9e-0000-4000-8000-000000000001\n3\nExample Corp Wi-Fi\nWpa2Wpa3Personal\ncorrect horse battery\nbroadcast"
        );
    }

    #[test]
    fn a_good_network_passes_and_the_security_word_is_parsed() {
        assert_eq!(check_fields(&net(1, "Example Corp Wi-Fi")), Ok(Security::Wpa2Personal));
        for (word, expected) in [("Wpa3Personal", Security::Wpa3Personal), ("Wpa2Wpa3Personal", Security::Wpa2Wpa3Personal)] {
            let mut n = net(1, "Example");
            n.security = word.to_string();
            assert_eq!(check_fields(&n), Ok(expected));
        }
    }

    #[test]
    fn an_unknown_security_word_is_refused_by_name() {
        for word in ["Open", "Enterprise", "wpa2personal", ""] {
            let mut n = net(1, "Example");
            n.security = word.to_string();
            assert_eq!(check_fields(&n), Err(format!("refused: security type '{word}' is not one this agent knows")));
        }
    }

    #[test]
    fn every_field_rule_is_reapplied() {
        let bad = |change: &dyn Fn(&mut ServedNetwork)| {
            let mut n = net(1, "Example");
            change(&mut n);
            assert!(check_fields(&n).is_err(), "{n:?}");
        };
        bad(&|n| n.id = "6F1C2A9E-0000-4000-8000-000000000001".to_string());
        bad(&|n| n.id = "not-a-guid".to_string());
        bad(&|n| n.revision = 0);
        for ssid in ["", " lead", "trail ", "-dash", "tab\there", "new\nline", &"a".repeat(33), &"é".repeat(17)] {
            bad(&|n| n.ssid = ssid.to_string());
        }
        for passphrase in ["short", &"a".repeat(64), "has\ttab 123", "nön ascii 123"] {
            bad(&|n| n.passphrase = passphrase.to_string());
        }
        bad(&|n| n.replaces = (0..21).map(|i| format!("Old {i}")).collect());
        bad(&|n| n.replaces = vec!["-bad".to_string()]);
        bad(&|n| n.replaces = vec!["EXAMPLE".to_string()]);
        // The edges that are allowed.
        let mut n = net(1, &"a".repeat(32));
        n.passphrase = "a".repeat(63);
        n.replaces = (0..20).map(|i| format!("Old {i}")).collect();
        assert!(check_fields(&n).is_ok());
        n.passphrase = "a".repeat(8);
        n.ssid = "é".repeat(16);
        assert!(check_fields(&n).is_ok());
    }

    #[test]
    fn a_refusal_never_contains_the_passphrase() {
        let mut n = net(1, "Example");
        n.passphrase = "has\ttab secret".to_string();
        assert!(!check_fields(&n).unwrap_err().contains("secret"));
    }

    #[test]
    fn screen_refuses_past_fifty_and_repeats() {
        let served: Vec<ServedNetwork> = (0..52).map(|i| net(i, &format!("Net {i}"))).collect();
        let screened = screen(served, &|n| check_fields(n));
        assert_eq!(screened.iter().filter(|(_, o)| o.is_ok()).count(), 50);
        assert_eq!(screened[50].1, Err("refused: more than 50 networks".to_string()));
        assert_eq!(screened[51].1, Err("refused: more than 50 networks".to_string()));

        let screened = screen(vec![net(1, "Example"), net(2, "EXAMPLE"), net(1, "Other")], &|n| check_fields(n));
        assert!(screened[0].1.is_ok());
        assert!(screened[1].1.is_err(), "same name ignoring case");
        assert!(screened[2].1.is_err(), "same id");
    }

    #[test]
    fn plan_writes_what_is_new_changed_or_missing_and_keeps_the_rest() {
        let served = vec![ok(net(1, "Current")), ok(net(2, "New")), ok({ let mut n = net(3, "Bumped"); n.revision = 2; n }), ok(net(4, "Renamed")), ok(net(5, "Missing"))];
        let st = state(&[
            (1, entry("Current", 1, false, &[])),
            (3, entry("Bumped", 1, false, &[])),
            (4, entry("Old name", 1, false, &[])),
            (5, entry("Missing", 1, false, &[])),
        ]);
        let p = plan(&served, &st, &|ssid| ssid != "Missing");
        let written: Vec<&str> = p.writes.iter().map(|(n, _)| n.ssid.as_str()).collect();
        let kept: Vec<&str> = p.keeps.iter().map(|(n, _)| n.ssid.as_str()).collect();
        assert_eq!(written, ["New", "Bumped", "Renamed", "Missing"]);
        assert_eq!(kept, ["Current"]);
        assert!(p.forget.is_empty());
    }

    #[test]
    fn plan_does_not_act_on_a_refused_network() {
        let mut bad = net(1, "Example");
        bad.security = "Open".to_string();
        let served = vec![ok(bad)];
        let p = plan(&served, &WifiState::default(), &|_| true);
        assert!(p.writes.is_empty() && p.keeps.is_empty() && p.forget.is_empty());
    }

    #[test]
    fn plan_forgets_only_what_is_no_longer_served() {
        let st = state(&[(1, entry("Gone", 1, true, &[])), (2, entry("Moved", 1, true, &[])), (3, entry("Held", 1, true, &[])), (4, entry("Kept", 1, false, &[]))]);
        let mut refused = net(9, "held");
        refused.security = "Open".to_string();
        let served = vec![ok(net(4, "Kept")), ok(net(8, "MOVED")), ok(refused)];
        let p = plan(&served, &st, &|_| true);
        assert_eq!(
            p.forget,
            vec![(id(1), Some("Gone".to_string())), (id(2), None), (id(3), None)],
            "a name served by another network, a refused one included, is dropped without being removed"
        );
    }

    #[test]
    fn a_failed_write_leaves_the_state_untouched() {
        let mut st = state(&[(1, entry("Old", 1, true, &[]))]);
        let before = st.clone();
        let mut n = net(1, "New");
        n.revision = 2;
        apply_outcome(&mut st, &n, false, Some(true));
        assert_eq!(st, before);
        apply_outcome(&mut st, &net(2, "Fresh"), false, Some(true));
        assert_eq!(st, before, "no entry is created either");
    }

    #[test]
    fn a_write_records_the_network_and_ever_joined_sticks() {
        let mut st = WifiState::default();
        let n = net(1, "Example");
        apply_outcome(&mut st, &n, true, Some(false));
        assert_eq!(st.networks[&id(1)], entry("Example", 1, false, &[]));
        apply_outcome(&mut st, &n, true, Some(true));
        assert!(st.networks[&id(1)].ever_joined);
        apply_outcome(&mut st, &n, true, Some(false));
        assert!(st.networks[&id(1)].ever_joined, "not joined this hour does not undo it");
        apply_outcome(&mut st, &n, true, None);
        assert!(st.networks[&id(1)].ever_joined);
    }

    #[test]
    fn a_rename_retires_the_old_name_and_it_is_removed_only_after_the_new_one_is_joined() {
        let mut st = state(&[(1, entry("Old name", 1, true, &[]))]);
        let mut n = net(1, "New name");
        n.revision = 2;
        apply_outcome(&mut st, &n, true, Some(false));
        assert_eq!(st.networks[&id(1)], entry("New name", 2, false, &["Old name"]));
        let served = vec![ok(n.clone())];
        assert!(removals_after(&st, &served).is_empty(), "not yet joined");

        apply_outcome(&mut st, &n, true, Some(true));
        assert_eq!(removals_after(&st, &served), vec![(id(1), "Old name".to_string())]);

        drop_retired(&mut st, &id(1), "OLD NAME");
        assert!(st.networks[&id(1)].retired.is_empty());
        assert!(removals_after(&st, &served).is_empty());
    }

    #[test]
    fn a_name_given_up_and_taken_back_is_not_retired() {
        let mut st = state(&[(1, entry("B", 2, false, &["A"]))]);
        let mut n = net(1, "A");
        n.revision = 3;
        apply_outcome(&mut st, &n, true, Some(true));
        assert_eq!(st.networks[&id(1)].retired, ["B"], "A is back in use; B is the one given up");
        assert!(st.networks[&id(1)].ever_joined);
    }

    #[test]
    fn replaces_are_removed_only_once_the_network_was_joined() {
        let mut n = net(1, "Example");
        n.replaces = vec!["Old A".to_string(), "Old B".to_string()];
        let served = vec![ok(n)];
        assert!(removals_after(&state(&[(1, entry("Example", 1, false, &[]))]), &served).is_empty());
        assert!(removals_after(&WifiState::default(), &served).is_empty());
        assert_eq!(
            removals_after(&state(&[(1, entry("Example", 1, true, &[]))]), &served),
            vec![(id(1), "Old A".to_string()), (id(1), "Old B".to_string())]
        );
    }

    #[test]
    fn a_served_name_is_never_removed_even_a_refused_one() {
        let mut a = net(1, "Example");
        a.replaces = vec!["other net".to_string(), "Retired".to_string()];
        let mut refused = net(2, "Other Net");
        refused.passphrase = "short".to_string();
        let served = vec![ok(a), ok(refused)];
        let st = state(&[(1, entry("Example", 1, true, &["RETIRED", "Gone"]))]);
        assert_eq!(removals_after(&st, &served), vec![(id(1), "Retired".to_string()), (id(1), "Gone".to_string())]);
    }

    #[test]
    fn nothing_is_removed_for_a_refused_network() {
        let mut bad = net(1, "Example");
        bad.security = "Open".to_string();
        bad.replaces = vec!["Old".to_string()];
        let served = vec![ok(bad)];
        assert!(removals_after(&state(&[(1, entry("Example", 1, true, &["Older"]))]), &served).is_empty());
    }

    #[test]
    fn redact_replaces_every_passphrase_longest_first() {
        assert_eq!(redact("key is abcdefgh and abcdefgh12 twice abcdefgh", &["abcdefgh", "abcdefgh12"]), "key is [passphrase] and [passphrase] twice [passphrase]");
        assert_eq!(redact("nothing here", &["abcdefgh", ""]), "nothing here");
    }

    #[test]
    fn a_result_detail_is_redacted_then_cut() {
        let n = net(1, "Example");
        let detail = format!("{} secretvalue {}", "x".repeat(1990), "y".repeat(100));
        let r = WifiResult::new(&n, "Failed", None, &detail, &["secretvalue"]);
        assert!(!r.detail.contains("secretvalue"));
        assert_eq!(r.detail.chars().count(), 2000);
    }

    #[test]
    fn cut_stops_on_a_char_boundary() {
        assert_eq!(cut("héllo", 2), "hé");
        assert_eq!(cut("abc", 5), "abc");
    }

    #[test]
    fn state_round_trips_without_a_passphrase_and_unreadable_means_empty() {
        let dir = std::env::temp_dir().join(format!("kintsugi-wifi-test-{}", std::process::id()));
        fs::create_dir_all(&dir).unwrap();
        let path = dir.join("wifi.json");
        assert_eq!(WifiState::load_from(&path), WifiState::default(), "missing");
        let st = state(&[(1, entry("Example", 3, true, &["Old"]))]);
        st.save_to(&path);
        assert_eq!(WifiState::load_from(&path), st);
        let text = fs::read_to_string(&path).unwrap();
        assert!(text.contains("everJoined") && !text.to_lowercase().contains("passphrase"));
        fs::write(&path, "{ not json").unwrap();
        assert_eq!(WifiState::load_from(&path), WifiState::default(), "unreadable");
        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn the_wire_shapes_read_what_the_server_sends() {
        let json = r#"{"networks":[{"id":"6f1c2a9e-0000-4000-8000-000000000001","revision":3,"ssid":"Example","security":"Wpa2Personal","passphrase":"correct horse battery","hidden":true,"replaces":null,"signature":"c2ln"}]}"#;
        let parsed: FetchResponse = serde_json::from_str(json).unwrap();
        assert_eq!(parsed.networks.len(), 1);
        assert!(parsed.networks[0].replaces.is_empty());
        assert_eq!(serde_json::from_str::<FetchResponse>("{}").unwrap().networks.len(), 0);
        let result = WifiResult::new(&parsed.networks[0], "Installed", Some(true), "added", &[]);
        assert_eq!(
            serde_json::to_string(&Report { serial_number: "S1", results: &[result] }).unwrap(),
            r#"{"serialNumber":"S1","results":[{"networkId":"6f1c2a9e-0000-4000-8000-000000000001","state":"Installed","revision":3,"joined":true,"detail":"added"}]}"#
        );
    }
}

// ---- Linux ----

use std::io::Write as _;
use std::os::unix::fs::{OpenOptionsExt, PermissionsExt};
use std::path::PathBuf;
use std::process::Command;

use anyhow::{Context as _, Result};

/// Where NetworkManager reads system connections from. It ignores a file here that is not `0600` and root-owned.
const KEYFILE_DIR: &str = "/etc/NetworkManager/system-connections";

/// What the check-in does with Wi-Fi: fetch, check, write, remove, report. Best-effort: it never fails the check-in.
pub fn run(client: &reqwest::blocking::Client, config: &Config, identity: Option<&AgentIdentity>, serial_number: &str) {
    if crate::system_info::is_server() {
        return;
    }
    let Some(identity) = identity else {
        return;
    };
    if let Err(err) = try_run(client, config, identity, serial_number) {
        logging::warn(&format!("wifi: {err:#}"));
    }
}

fn try_run(client: &reqwest::blocking::Client, config: &Config, identity: &AgentIdentity, serial_number: &str) -> Result<()> {
    let served = fetch(client, config, serial_number)?;
    let checked = screen(served, &|network| verify(identity, network));
    let passphrases: Vec<&str> = checked.iter().map(|(network, _)| network.passphrase.as_str()).collect();
    // Indexed by position in what was served, so the report keeps that order and a cut to 50 drops only the surplus.
    let mut results: Vec<(usize, WifiResult)> = Vec::new();
    for (index, (network, outcome)) in checked.iter().enumerate() {
        if let Err(reason) = outcome {
            results.push((index, WifiResult::new(network, "Failed", None, reason, &passphrases)));
        }
    }

    let nm = match open() {
        Ok(Opened::Ready(nm)) => nm,
        Ok(Opened::NotApplicable(why)) => {
            // Nothing is written or removed: there is nothing to write to, and a connection cannot be judged absent.
            for (index, (network, outcome)) in checked.iter().enumerate() {
                if outcome.is_ok() {
                    results.push((index, WifiResult::new(network, "NotApplicable", None, why, &passphrases)));
                }
            }
            return report(client, config, serial_number, results);
        }
        Err(why) => {
            for (index, (network, outcome)) in checked.iter().enumerate() {
                if outcome.is_ok() {
                    results.push((index, WifiResult::new(network, "Failed", None, &why, &passphrases)));
                }
            }
            return report(client, config, serial_number, results);
        }
    };

    let mut state = WifiState::load();
    // Read once, before anything is written: what is joined now is what the last hour left, and is what `ever_joined`
    // gates on. Only a managed network's id is ever looked up in it.
    let active = nm.active();
    let joined_of = |id: &str| active.as_ref().map(|ids| ids.iter().any(|active| active == id));
    // `plan` asks by SSID; a served SSID maps to exactly one served network (`screen` refuses repeats), and that
    // network's connection is judged by its id.
    let plan = plan(&checked, &state, &|ssid| match checked.iter().find(|(network, _)| network.ssid == ssid) {
        Some((network, _)) => nm.present(&network.id),
        None => !nm.absent(ssid),
    });
    let position = |id: &str| checked.iter().position(|(network, _)| network.id == id).unwrap_or(0);
    // Adoption never touches a connection that belongs to any served network.
    let served_ids: Vec<&str> = checked.iter().map(|(network, _)| network.id.as_str()).collect();

    for (network, security) in &plan.writes {
        let had_entry = state.networks.contains_key(&network.id);
        let was_present = nm.present(&network.id);
        let joined = joined_of(&network.id);
        match nm.write(network, *security, &served_ids) {
            Ok(adopted) => {
                let mut parts = vec![if adopted > 0 {
                    "adopted the existing connection".to_string()
                } else if had_entry && was_present {
                    format!("updated to version {}", network.revision)
                } else {
                    "added".to_string()
                }];
                if joined == Some(true) {
                    parts.push("joined".to_string());
                }
                apply_outcome(&mut state, network, true, joined);
                results.push((position(&network.id), WifiResult::new(network, "Installed", joined, &parts.join("; "), &passphrases)));
            }
            Err(why) => {
                apply_outcome(&mut state, network, false, joined);
                logging::warn(&redact(&format!("wifi: could not write '{}': {why}", network.ssid), &passphrases));
                results.push((position(&network.id), WifiResult::new(network, "Failed", joined, &why, &passphrases)));
            }
        }
    }
    for (network, _) in &plan.keeps {
        let joined = joined_of(&network.id);
        apply_outcome(&mut state, network, true, joined);
        let detail = if joined == Some(true) { "already current; joined" } else { "already current" };
        results.push((position(&network.id), WifiResult::new(network, "Installed", joined, detail, &passphrases)));
    }

    // A network no longer served: its connection and keyfile off, then its entry. One that will not come off stays on the
    // list, so it is tried again next hour.
    for (id, ssid) in &plan.forget {
        match ssid {
            None => {
                state.networks.remove(id);
            }
            Some(ssid) => match nm.remove_managed(id) {
                Ok(()) => {
                    logging::info(&redact(&format!("wifi: removed the connection '{ssid}' (no longer served)"), &passphrases));
                    state.networks.remove(id);
                }
                Err(why) => logging::warn(&redact(&format!("wifi: could not remove '{ssid}': {why}; tried again next hour"), &passphrases)),
            },
        }
    }

    // What a joined network replaces, and its own old names.
    for (id, ssid) in removals_after(&state, &checked) {
        if nm.absent(&ssid) {
            drop_retired(&mut state, &id, &ssid);
            continue;
        }
        match nm.delete_ssid(&ssid) {
            Ok(()) => {
                logging::info(&redact(&format!("wifi: removed the connection '{ssid}' (replaced)"), &passphrases));
                drop_retired(&mut state, &id, &ssid);
            }
            Err(why) => logging::warn(&redact(&format!("wifi: could not remove '{ssid}': {why}; tried again next hour"), &passphrases)),
        }
    }

    // `WifiState::save_to` is shared byte for byte and writes with the umask, and `fs::write` keeps the mode of a file that
    // exists. So the file is created at 0600 first. It holds no passphrase, but it names the networks, and only root has any
    // business with it.
    let _ = fs::OpenOptions::new().write(true).create_new(true).mode(0o600).open(config::wifi_state_path());
    state.save();
    if let Err(err) = fs::set_permissions(config::wifi_state_path(), fs::Permissions::from_mode(0o600)) {
        logging::warn(&format!("wifi: could not set the mode of wifi.json: {err}"));
    }
    report(client, config, serial_number, results)
}

fn fetch(client: &reqwest::blocking::Client, config: &Config, serial_number: &str) -> Result<Vec<ServedNetwork>> {
    let response = crate::get_with_retry("this host's Wi-Fi networks", || client.get(config.wifi_networks_url()).query(&[("serialNumber", serial_number)]))?;
    anyhow::ensure!(response.status().is_success(), "the server refused the Wi-Fi network list (HTTP {})", response.status());
    let text = response.text().context("could not read the Wi-Fi network list")?;
    // Not `.json()` and no cause: serde's message for a wrong type quotes the value, and this body holds passphrases.
    let parsed: FetchResponse = serde_json::from_str(&text).map_err(|_| anyhow::anyhow!("could not read the Wi-Fi network list"))?;
    Ok(parsed.networks)
}

fn report(client: &reqwest::blocking::Client, config: &Config, serial_number: &str, mut results: Vec<(usize, WifiResult)>) -> Result<()> {
    results.sort_by_key(|(index, _)| *index);
    // A report holds at most 50 results, so a network served beyond the 50th is refused (`screen`) but cannot be reported.
    if results.len() > MAX_NETWORKS {
        logging::warn(&format!("wifi: {} networks were served; reporting the first {MAX_NETWORKS}", results.len()));
        results.truncate(MAX_NETWORKS);
    }
    let results: Vec<WifiResult> = results.into_iter().map(|(_, result)| result).collect();
    let request = Report { serial_number, results: &results };
    // Posted directly, as the printers do: the server answers 204, which `post_with_retry` would read as a body it cannot parse.
    let response = client.post(config.wifi_results_url()).json(&request).send().map_err(|err| anyhow::anyhow!("the Wi-Fi report could not be sent: {err:#}"))?;
    anyhow::ensure!(response.status().is_success(), "the server rejected the Wi-Fi report (HTTP {})", response.status());
    let failed = results.iter().filter(|r| r.state == "Failed").count();
    logging::info(&format!("wifi: reported {} network(s), {failed} failed", results.len()));
    Ok(())
}

/// `nmcli`, and the directory its keyfiles go in (a parameter only so a test can point it elsewhere).
struct Nm {
    nmcli: PathBuf,
    dir: PathBuf,
}

enum Opened {
    Ready(Nm),
    NotApplicable(&'static str),
}

/// A failed `nmcli`: its exit status (`None` when it could not be started or was killed) and what it said.
struct NmError {
    code: Option<i32>,
    text: String,
}

/// `/usr/bin/nmcli`, or the first one on `PATH`.
fn find_nmcli() -> Option<PathBuf> {
    let fixed = PathBuf::from("/usr/bin/nmcli");
    if fixed.is_file() {
        return Some(fixed);
    }
    std::env::split_paths(&std::env::var_os("PATH")?).map(|dir| dir.join("nmcli")).find(|candidate| candidate.is_file())
}

fn open() -> std::result::Result<Opened, String> {
    let Some(nmcli) = find_nmcli() else {
        return Ok(Opened::NotApplicable("NetworkManager is not installed"));
    };
    let nm = Nm { nmcli, dir: PathBuf::from(KEYFILE_DIR) };
    match nm.run(&["-t", "-f", "TYPE", "device"]) {
        Ok(output) => {
            if !output.lines().any(|line| line.trim() == "wifi") {
                return Ok(Opened::NotApplicable("no Wi-Fi device"));
            }
        }
        // Exit status 8 is nmcli's "NetworkManager is not running": nothing here can act on a connection.
        Err(err) if err.code == Some(8) => return Ok(Opened::NotApplicable("NetworkManager is not running")),
        Err(err) => return Err(format!("nmcli could not list the devices: {}", err.text)),
    }
    Ok(Opened::Ready(nm))
}

/// One `nmcli -t` line as its fields: split on a `:` that is not escaped, then `\:` and `\\` unescaped.
fn split_terse(line: &str) -> Vec<String> {
    let mut fields = vec![String::new()];
    let mut chars = line.chars();
    while let Some(c) = chars.next() {
        match c {
            '\\' => match chars.next() {
                Some(next @ ('\\' | ':')) => fields.last_mut().expect("never empty").push(next),
                Some(other) => {
                    let field = fields.last_mut().expect("never empty");
                    field.push('\\');
                    field.push(other);
                }
                None => fields.last_mut().expect("never empty").push('\\'),
            },
            ':' => fields.push(String::new()),
            c => fields.last_mut().expect("never empty").push(c),
        }
    }
    fields
}

/// A single value from `nmcli -g`, with `\:` and `\\` unescaped.
fn unescape_terse(value: &str) -> String {
    let mut out = String::with_capacity(value.len());
    let mut chars = value.chars().peekable();
    while let Some(c) = chars.next() {
        match (c, chars.peek().copied()) {
            ('\\', Some(next @ ('\\' | ':'))) => {
                out.push(next);
                chars.next();
            }
            (c, _) => out.push(c),
        }
    }
    out
}

/// The UUIDs of the Wi-Fi connections in `nmcli -t -f UUID,TYPE connection show`.
fn wifi_uuids(listing: &str) -> Vec<String> {
    listing
        .lines()
        .map(split_terse)
        .filter(|fields| fields.len() == 2 && fields[1] == "802-11-wireless" && !fields[0].is_empty())
        .map(|mut fields| fields.swap_remove(0))
        .collect()
}

/// The first field of every line: the UUIDs in `nmcli -t -f UUID connection show`.
fn first_fields(listing: &str) -> Vec<String> {
    listing.lines().filter(|line| !line.is_empty()).map(|line| split_terse(line).swap_remove(0)).collect()
}

/// GKeyFile's escaping of a value: `\` becomes `\\` and every space `\s`. The field rules leave no control characters.
fn keyfile_escape(text: &str) -> String {
    text.replace('\\', "\\\\").replace(' ', "\\s")
}

/// NetworkManager's `key-mgmt` for a security type. `Wpa2Wpa3Personal` is `wpa-psk`, which a transition-mode access point
/// accepts, so one profile joins either kind of access point.
fn key_mgmt(security: Security) -> &'static str {
    match security {
        Security::Wpa2Personal | Security::Wpa2Wpa3Personal => "wpa-psk",
        Security::Wpa3Personal => "sae",
    }
}

/// The keyfile NetworkManager reads. It holds the passphrase, so it goes only to the `0600` file ([`write_keyfile`]), and
/// the SSID is a byte list so no character in it can be misread. `cloned-mac-address=permanent` keeps the real MAC address
/// for the office usage tracker (IP-1236), and `autoconnect-priority=10` makes NetworkManager prefer this connection over
/// a leftover duplicate. Never `up`: autoconnect does the joining.
fn keyfile(network: &ServedNetwork, security: Security) -> String {
    let bytes: String = network.ssid.bytes().map(|b| format!("{b};")).collect();
    format!(
        "[connection]\n\
id={id}\n\
uuid={uuid}\n\
type=wifi\n\
autoconnect=true\n\
autoconnect-priority=10\n\
permissions=\n\
\n\
[wifi]\n\
mode=infrastructure\n\
ssid={bytes}\n\
hidden={hidden}\n\
cloned-mac-address=permanent\n\
\n\
[wifi-security]\n\
key-mgmt={key_mgmt}\n\
psk={psk}\n\
\n\
[ipv4]\n\
method=auto\n\
\n\
[ipv6]\n\
method=auto\n",
        id = keyfile_escape(&network.ssid),
        uuid = network.id,
        hidden = network.hidden,
        key_mgmt = key_mgmt(security),
        psk = keyfile_escape(&network.passphrase),
    )
}

/// Writes `content` to `<dir>/<name>` through a temp file in the same directory: created `O_CREAT|O_EXCL|O_NOFOLLOW` at
/// `0600`, so the passphrase is never readable by anyone else and a planted symlink is refused, then renamed over the
/// target. The temp name carries the process id, so a leftover from a crashed run never blocks this one.
fn write_keyfile(dir: &Path, name: &str, content: &str) -> std::io::Result<PathBuf> {
    let target = dir.join(name);
    let temp = dir.join(format!(".{name}.{}.tmp", std::process::id()));
    let mut file = fs::OpenOptions::new().write(true).create_new(true).custom_flags(libc::O_NOFOLLOW).mode(0o600).open(&temp)?;
    let written = file.write_all(content.as_bytes()).and_then(|()| file.sync_all()).and_then(|()| fs::rename(&temp, &target));
    if let Err(err) = written {
        let _ = fs::remove_file(&temp);
        return Err(err);
    }
    Ok(target)
}

impl Nm {
    /// Runs `nmcli` with `LC_ALL=C` and returns its output. **Never given a passphrase**: the keyfile carries that.
    fn run(&self, args: &[&str]) -> std::result::Result<String, NmError> {
        let output = Command::new(&self.nmcli).env("LC_ALL", "C").args(args).output().map_err(|err| NmError { code: None, text: format!("nmcli could not be run: {err}") })?;
        if output.status.success() {
            return Ok(String::from_utf8_lossy(&output.stdout).into_owned());
        }
        let said = String::from_utf8_lossy(&output.stderr);
        let said = said.trim();
        let text = if said.is_empty() { format!("nmcli failed ({})", output.status) } else { format!("nmcli failed: {said}") };
        Err(NmError { code: output.status.code(), text })
    }

    fn keyfile_path(&self, id: &str) -> PathBuf {
        self.dir.join(format!("kintsugi-{id}.nmconnection"))
    }

    fn all_ids(&self) -> std::result::Result<Vec<String>, String> {
        self.run(&["-t", "-f", "UUID", "connection", "show"]).map(|out| first_fields(&out)).map_err(|err| err.text)
    }

    /// Whether this network's keyfile exists and NetworkManager lists its id. A list that cannot be read counts as present:
    /// not knowing must not make [`plan`] rewrite a current connection.
    fn present(&self, id: &str) -> bool {
        match self.all_ids() {
            Ok(ids) => self.keyfile_path(id).exists() && ids.iter().any(|known| known == id),
            Err(_) => true,
        }
    }

    /// The Wi-Fi connections whose SSID is `ssid` (ignoring case), by UUID.
    fn with_ssid(&self, ssid: &str) -> std::result::Result<Vec<String>, String> {
        let listing = self.run(&["-t", "-f", "UUID,TYPE", "connection", "show"]).map_err(|err| err.text)?;
        let mut found = Vec::new();
        for uuid in wifi_uuids(&listing) {
            // One that vanishes between the two calls is simply not there.
            let Ok(value) = self.run(&["-g", "802-11-wireless.ssid", "connection", "show", "uuid", &uuid]) else { continue };
            let name = unescape_terse(value.strip_suffix('\n').unwrap_or(&value));
            if same_ssid(&name, ssid) {
                found.push(uuid);
            }
        }
        Ok(found)
    }

    /// Whether no Wi-Fi connection has this SSID. A list that cannot be read counts as having it, so a name still on the
    /// device is never dropped from `retired` unremoved.
    fn absent(&self, ssid: &str) -> bool {
        matches!(self.with_ssid(ssid), Ok(found) if found.is_empty())
    }

    /// The UUIDs of the active connections, read once per run. `None` only when the command fails.
    fn active(&self) -> Option<Vec<String>> {
        self.run(&["-t", "-f", "UUID", "connection", "show", "--active"]).ok().map(|out| first_fields(&out))
    }

    fn delete_uuid(&self, uuid: &str) -> std::result::Result<(), String> {
        self.run(&["connection", "delete", "uuid", uuid]).map(|_| ()).map_err(|err| err.text)
    }

    /// Writes the keyfile and has NetworkManager load it, then adopts: every other Wi-Fi connection with this SSID (the
    /// NinjaOne-made one) is deleted, except one that belongs to a served network. Returns how many were. The Ninja script
    /// deleted and re-added the connection on every run; here it happens once, on the run that first writes this network. If
    /// the device was joined through the old connection, that drops it for a moment and NetworkManager joins ours within
    /// seconds. **Never `connection up`**: activating would pull a laptop off the network it is on, and autoconnect joins.
    fn write(&self, network: &ServedNetwork, security: Security, served_ids: &[&str]) -> std::result::Result<usize, String> {
        let name = format!("kintsugi-{}.nmconnection", network.id);
        let path = write_keyfile(&self.dir, &name, &keyfile(network, security)).map_err(|err| format!("the keyfile could not be written: {err}"))?;
        self.run(&["connection", "load", &path.to_string_lossy()]).map_err(|err| err.text)?;
        let mut adopted = 0;
        for uuid in self.with_ssid(&network.ssid)? {
            if uuid == network.id || served_ids.contains(&uuid.as_str()) {
                continue;
            }
            self.delete_uuid(&uuid)?;
            adopted += 1;
        }
        Ok(adopted)
    }

    /// A managed network's connection, then its keyfile if that is still there. Already gone counts as removed.
    fn remove_managed(&self, id: &str) -> std::result::Result<(), String> {
        if self.all_ids()?.iter().any(|known| known == id) {
            self.delete_uuid(id)?;
        }
        match fs::remove_file(self.keyfile_path(id)) {
            Ok(()) => Ok(()),
            Err(err) if err.kind() == std::io::ErrorKind::NotFound => Ok(()),
            Err(err) => Err(format!("the keyfile could not be removed: {err}")),
        }
    }

    /// A replaced or retired SSID: every Wi-Fi connection with that SSID, by UUID.
    fn delete_ssid(&self, ssid: &str) -> std::result::Result<(), String> {
        for uuid in self.with_ssid(ssid)? {
            self.delete_uuid(&uuid)?;
        }
        Ok(())
    }
}

#[cfg(test)]
mod linux_tests {
    use super::*;

    fn net(ssid: &str, passphrase: &str, hidden: bool) -> ServedNetwork {
        ServedNetwork {
            id: "6f1c2a9e-0000-4000-8000-000000000001".to_string(),
            revision: 1,
            ssid: ssid.to_string(),
            security: "Wpa2Personal".to_string(),
            passphrase: passphrase.to_string(),
            hidden,
            replaces: Vec::new(),
            signature: "sig".to_string(),
        }
    }

    fn scratch(name: &str) -> PathBuf {
        let dir = std::env::temp_dir().join(format!("kintsugi-wifi-{name}-{}", std::process::id()));
        let _ = fs::remove_dir_all(&dir);
        fs::create_dir_all(&dir).unwrap();
        dir
    }

    #[test]
    fn the_keyfile_has_the_exact_shape() {
        let text = keyfile(&net("Ab", "correct horse", true), Security::Wpa2Personal);
        assert_eq!(
            text,
            "[connection]\nid=Ab\nuuid=6f1c2a9e-0000-4000-8000-000000000001\ntype=wifi\nautoconnect=true\nautoconnect-priority=10\npermissions=\n\n\
[wifi]\nmode=infrastructure\nssid=65;98;\nhidden=true\ncloned-mac-address=permanent\n\n\
[wifi-security]\nkey-mgmt=wpa-psk\npsk=correct\\shorse\n\n[ipv4]\nmethod=auto\n\n[ipv6]\nmethod=auto\n"
        );
    }

    #[test]
    fn an_ssid_with_a_space_and_a_multibyte_character_is_a_byte_list() {
        // "é" is 0xC3 0xA9 (195, 169), the space is 32.
        let text = keyfile(&net("Caf\u{e9} 1", "correct horse", false), Security::Wpa2Personal);
        assert!(text.contains("\nid=Caf\u{e9}\\s1\n"), "the id keeps the character and escapes the space");
        assert!(text.contains("\nssid=67;97;102;195;169;32;49;\n"), "{text}");
        assert!(text.contains("\nhidden=false\n"));
    }

    #[test]
    fn a_passphrase_is_escaped_the_gkeyfile_way() {
        let text = keyfile(&net("Ab", "  a\\b; c  ", false), Security::Wpa2Personal);
        assert!(text.contains("\npsk=\\s\\sa\\\\b;\\sc\\s\\s\n"), "{text}");
    }

    #[test]
    fn each_security_type_has_its_key_management() {
        assert_eq!(key_mgmt(Security::Wpa2Personal), "wpa-psk");
        assert_eq!(key_mgmt(Security::Wpa3Personal), "sae");
        assert_eq!(key_mgmt(Security::Wpa2Wpa3Personal), "wpa-psk");
        let n = net("Ab", "correct horse", false);
        assert!(keyfile(&n, Security::Wpa3Personal).contains("\nkey-mgmt=sae\n"));
        assert!(keyfile(&n, Security::Wpa2Wpa3Personal).contains("\nkey-mgmt=wpa-psk\n"));
    }

    #[test]
    fn terse_lines_are_split_and_unescaped() {
        assert_eq!(split_terse("abc:802-11-wireless"), vec!["abc", "802-11-wireless"]);
        assert_eq!(split_terse("a\\:b:c\\\\d"), vec!["a:b", "c\\d"]);
        assert_eq!(split_terse(""), vec![""]);
        assert_eq!(unescape_terse("Cafe\\: 1\\\\2"), "Cafe: 1\\2");
        assert_eq!(unescape_terse("plain"), "plain");
    }

    #[test]
    fn only_wifi_connections_are_listed() {
        let listing = "11111111-1111-4111-8111-111111111111:802-11-wireless\n22222222-2222-4222-8222-222222222222:802-3-ethernet\n\
33333333-3333-4333-8333-333333333333:802-11-wireless\n\nlo-ish:loopback\n";
        assert_eq!(wifi_uuids(listing), vec!["11111111-1111-4111-8111-111111111111", "33333333-3333-4333-8333-333333333333"]);
        assert_eq!(first_fields("aa:bar\nbb:baz\n\n"), vec!["aa", "bb"]);
    }

    #[test]
    fn the_keyfile_is_written_0600_and_replaced_by_rename() {
        let dir = scratch("write");
        let path = write_keyfile(&dir, "kintsugi-x.nmconnection", "one").unwrap();
        assert_eq!(fs::metadata(&path).unwrap().permissions().mode() & 0o777, 0o600);
        write_keyfile(&dir, "kintsugi-x.nmconnection", "two").unwrap();
        assert_eq!(fs::read_to_string(&path).unwrap(), "two");
        assert_eq!(fs::metadata(&path).unwrap().permissions().mode() & 0o777, 0o600);
        let names: Vec<_> = fs::read_dir(&dir).unwrap().map(|e| e.unwrap().file_name()).collect();
        assert_eq!(names.len(), 1, "no temp file is left behind: {names:?}");
        fs::remove_dir_all(&dir).unwrap();
    }

    #[test]
    fn a_planted_symlink_is_refused() {
        let dir = scratch("symlink");
        let victim = dir.join("victim");
        fs::write(&victim, "untouched").unwrap();
        let temp = dir.join(format!(".kintsugi-x.nmconnection.{}.tmp", std::process::id()));
        std::os::unix::fs::symlink(&victim, &temp).unwrap();
        assert!(write_keyfile(&dir, "kintsugi-x.nmconnection", "secret").is_err());
        assert_eq!(fs::read_to_string(&victim).unwrap(), "untouched");
        assert!(!dir.join("kintsugi-x.nmconnection").exists());
        fs::remove_dir_all(&dir).unwrap();
    }

    /// Needs root and NetworkManager with a Wi-Fi device: `sudo <test binary> live_wifi --ignored --nocapture`.
    #[test]
    #[ignore]
    fn live_wifi_keyfile_round_trip() {
        let Ok(Opened::Ready(nm)) = open() else { panic!("NetworkManager with a Wi-Fi device is needed") };
        let snapshot = |nm: &Nm| {
            let mut lines: Vec<String> = nm.run(&["-t", "-f", "UUID,TYPE", "connection", "show"]).ok().unwrap().lines().map(str::to_string).collect();
            lines.sort();
            lines
        };
        let before = snapshot(&nm);
        let mut network = net("Kintsugi Test 1266", "made-up passphrase 1266", true);
        network.id = "6f1c2a9e-1266-4000-8000-000000001266".to_string();

        // However the test ends, a failed assert included, the test connection, its duplicate and its keyfile go, so the run
        // can be repeated.
        struct Cleanup<'a>(&'a Nm, String);
        impl Drop for Cleanup<'_> {
            fn drop(&mut self) {
                let _ = self.0.remove_managed(&self.1);
                let _ = self.0.delete_ssid("Kintsugi Test 1266");
            }
        }
        let _cleanup = Cleanup(&nm, network.id.clone());
        let ssid_of = |nm: &Nm| unescape_terse(nm.run(&["-g", "802-11-wireless.ssid", "connection", "show", "uuid", &network.id]).ok().unwrap().trim_end_matches('\n'));

        assert!(!nm.present(&network.id));
        nm.write(&network, Security::Wpa2Personal, &[&network.id]).unwrap();
        assert!(nm.present(&network.id));
        assert_eq!(ssid_of(&nm), "Kintsugi Test 1266", "the byte list reads back as the SSID");

        network.revision = 2;
        nm.write(&network, Security::Wpa2Personal, &[&network.id]).unwrap();
        assert!(nm.present(&network.id));

        // A Ninja-style duplicate with the same SSID, made by nmcli: adoption deletes it.
        nm.run(&["connection", "add", "type", "wifi", "con-name", "Kintsugi Test 1266", "ssid", "Kintsugi Test 1266", "autoconnect", "no"]).ok().unwrap();
        assert_eq!(nm.with_ssid("Kintsugi Test 1266").unwrap().len(), 2);
        assert_eq!(nm.write(&network, Security::Wpa2Personal, &[&network.id]).unwrap(), 1);
        assert_eq!(nm.with_ssid("Kintsugi Test 1266").unwrap(), vec![network.id.clone()]);

        nm.remove_managed(&network.id).unwrap();
        assert!(!nm.present(&network.id));
        assert!(!nm.keyfile_path(&network.id).exists());
        assert!(nm.with_ssid("Kintsugi Test 1266").unwrap().is_empty());

        println!("joined (active connection ids read): {:?}", nm.active().map(|ids| ids.len()));
        assert_eq!(snapshot(&nm), before, "the device's other connections are unchanged");
    }
}
