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

// ---- macOS ----

use std::process::Command;

use anyhow::{Context as _, Result};

const NETWORKSETUP: &str = "/usr/sbin/networksetup";
const SECURITY: &str = "/usr/bin/security";
const IPCONFIG: &str = "/usr/sbin/ipconfig";
const WDUTIL: &str = "/usr/sbin/wdutil";
const SYSTEM_KEYCHAIN: &str = "/Library/Keychains/System.keychain";

/// Added to the detail of a network when this Mac could not say which network it is on: `ever_joined` then never becomes
/// true, so what a network replaces is never removed. The safe direction.
const JOINED_UNKNOWN: &str = "this Mac does not show which network it is on, so the networks this one replaces are kept";

/// What the check-in does with Wi-Fi: fetch, check, write, remove, report. Best-effort: it never fails the check-in.
/// Called from the root daemon's `register_and_report`, on the timer firing only (`main.rs`).
pub fn run(client: &reqwest::blocking::Client, config: &Config, identity: Option<&AgentIdentity>, serial_number: &str) {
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

    let mac = match Mac::find() {
        Ok(Some(mac)) => mac,
        Ok(None) => {
            // Nothing is written or removed: there is no interface to write to, and a network cannot be judged absent.
            for (index, (network, outcome)) in checked.iter().enumerate() {
                if outcome.is_ok() {
                    results.push((index, WifiResult::new(network, "NotApplicable", None, "no Wi-Fi interface", &passphrases)));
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

    prepare_state_file();
    let mut state = WifiState::load();
    // Read once, before anything is written: what is joined now is what the last hour left, and is what `ever_joined`
    // gates on. Only a managed network's name is ever looked up in it.
    let connections = Connections::read(&mac.device);
    // The preferred list, read once here and again after the writes. A list that cannot be read counts as "has it": not
    // knowing must not make `plan` rewrite a current entry.
    let listed = mac.list();
    let present_before = |ssid: &str| listed.as_ref().map_or(true, |names| names.iter().any(|name| same_ssid(name, ssid)));
    let plan = plan(&checked, &state, &present_before);
    let position = |id: &str| checked.iter().position(|(network, _)| network.id == id).unwrap_or(0);

    for (network, security) in &plan.writes {
        let had_entry = state.networks.contains_key(&network.id);
        let was_present = listed.as_ref().map_or(false, |names| names.iter().any(|name| same_ssid(name, &network.ssid)));
        let joined = connections.of(&network.ssid);
        match write_network(&mac, network, *security) {
            Ok(note) => {
                let mut parts = vec![match (had_entry, was_present) {
                    (false, true) => "adopted the existing entry".to_string(),
                    (true, true) => format!("updated to version {}", network.revision),
                    _ => "added".to_string(),
                }];
                parts.extend(note);
                if joined == Some(true) {
                    parts.push("joined".to_string());
                }
                if joined.is_none() {
                    parts.push(JOINED_UNKNOWN.to_string());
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
        let joined = connections.of(&network.ssid);
        apply_outcome(&mut state, network, true, joined);
        let mut detail = if joined == Some(true) { "already current; joined".to_string() } else { "already current".to_string() };
        if joined.is_none() {
            detail.push_str("; ");
            detail.push_str(JOINED_UNKNOWN);
        }
        results.push((position(&network.id), WifiResult::new(network, "Installed", joined, &detail, &passphrases)));
    }

    // A network no longer served: its entry off, then its record. One that will not come off stays on the list, so it is
    // tried again next hour.
    for (id, ssid) in &plan.forget {
        match ssid {
            None => {
                state.networks.remove(id);
            }
            Some(ssid) => match mac.delete(ssid) {
                Ok(()) => {
                    logging::info(&redact(&format!("wifi: removed the network '{ssid}' (no longer served)"), &passphrases));
                    state.networks.remove(id);
                }
                Err(why) => logging::warn(&redact(&format!("wifi: could not remove '{ssid}': {why}; tried again next hour"), &passphrases)),
            },
        }
    }

    // What a joined network replaces, and its own old names. The list is read again: the writes above changed it.
    for (id, ssid) in removals_after(&state, &checked) {
        if mac.absent(&ssid) {
            drop_retired(&mut state, &id, &ssid);
            continue;
        }
        match mac.delete(&ssid) {
            Ok(()) => {
                logging::info(&redact(&format!("wifi: removed the network '{ssid}' (replaced)"), &passphrases));
                drop_retired(&mut state, &id, &ssid);
            }
            Err(why) => logging::warn(&redact(&format!("wifi: could not remove '{ssid}': {why}; tried again next hour"), &passphrases)),
        }
    }

    state.save();
    secure_state_file();
    report(client, config, serial_number, results)
}

fn fetch(client: &reqwest::blocking::Client, config: &Config, serial_number: &str) -> Result<Vec<ServedNetwork>> {
    let response = crate::get_with_retry("this Mac's Wi-Fi networks", || client.get(config.wifi_networks_url()).query(&[("serialNumber", serial_number)]))?;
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
    // Posted directly, not through `post_with_retry`, which reads its answer as JSON: the server answers 204 (the Windows
    // agent's `wifi::report` does the same, and so do the printers).
    let response = client.post(config.wifi_results_url()).json(&request).send().map_err(|err| anyhow::anyhow!("the Wi-Fi report could not be sent: {err:#}"))?;
    anyhow::ensure!(response.status().is_success(), "the server rejected the Wi-Fi report (HTTP {})", response.status());
    let failed = results.iter().filter(|r| r.state == "Failed").count();
    logging::info(&format!("wifi: reported {} network(s), {failed} failed", results.len()));
    Ok(())
}

/// `wifi.json` is root's and mode 0600. It holds no passphrase, but it names the networks this Mac is managed onto. The
/// platform-free `save_to` writes with the process's umask, so the file is made 0600 before it is first written
/// and again after, rather than changing that shared half.
fn prepare_state_file() {
    use std::os::unix::fs::OpenOptionsExt;
    let path = config::wifi_state_path();
    if !path.exists() {
        let _ = fs::OpenOptions::new().write(true).create(true).truncate(false).mode(0o600).open(&path);
    }
    secure_state_file();
}

fn secure_state_file() {
    use std::os::unix::fs::PermissionsExt;
    let path = config::wifi_state_path();
    if path.exists() {
        if let Err(err) = fs::set_permissions(&path, fs::Permissions::from_mode(0o600)) {
            logging::warn(&format!("wifi: could not restrict {}: {err}", path.display()));
        }
    }
}

// ---- running the tools ----

/// Runs a tool with an argument list (never a shell) and returns stdout and stderr joined, with whether it succeeded.
fn run_tool(program: &str, args: &[&str]) -> std::io::Result<(bool, String)> {
    let output = Command::new(program).args(args).output()?;
    let mut text = String::from_utf8_lossy(&output.stdout).to_string();
    let err = String::from_utf8_lossy(&output.stderr);
    if !err.trim().is_empty() {
        text.push('\n');
        text.push_str(&err);
    }
    Ok((output.status.success(), text))
}

/// `networksetup` exits 0 on many failures and says so on a `** Error` line, so every call is checked for both.
fn has_error_line(output: &str) -> bool {
    output.contains("** Error")
}

/// `networksetup`'s output, or what went wrong: a non-zero exit or a `** Error` line. The text may echo an argument, so a
/// caller that logs or reports it passes it through [`redact`] (every one does).
fn networksetup(args: &[&str]) -> std::result::Result<String, String> {
    match run_tool(NETWORKSETUP, args) {
        Ok((success, text)) if success && !has_error_line(&text) => Ok(text),
        Ok((_, text)) => Err(text.trim().to_string()),
        Err(err) => Err(format!("could not run networksetup: {err}")),
    }
}

/// The device after `Hardware Port: Wi-Fi` (or `AirPort`, on very old builds) in `-listallhardwareports`.
fn parse_wifi_device(hardware_ports: &str) -> Option<String> {
    let mut want = false;
    for line in hardware_ports.lines() {
        let line = line.trim();
        if line == "Hardware Port: Wi-Fi" || line == "Hardware Port: AirPort" {
            want = true;
        } else if line.is_empty() || line.starts_with("Hardware Port:") {
            want = false;
        } else if want {
            if let Some(device) = line.strip_prefix("Device:") {
                let device = device.trim();
                if !device.is_empty() {
                    return Some(device.to_string());
                }
            }
        }
    }
    None
}

/// Every `Device:` in `-listallhardwareports`, for the fallback that asks each one whether it has a radio.
fn parse_devices(hardware_ports: &str) -> Vec<String> {
    hardware_ports.lines().filter_map(|line| line.trim().strip_prefix("Device:")).map(|d| d.trim().to_string()).filter(|d| !d.is_empty()).collect()
}

/// `-getairportpower <dev>` answers `Wi-Fi Power (en0): On` for a radio and `** Error: ... is not a Wi-Fi interface` for
/// anything else, so both halves are checked, or a Thunderbolt Bridge would qualify on a Mac with no Wi-Fi at all.
fn is_wifi_power_answer(output: &str, device: &str) -> bool {
    !has_error_line(output) && output.contains(&format!("Wi-Fi Power ({device})"))
}

/// `-listpreferredwirelessnetworks`: a header line, then one tab-indented SSID per line. An SSID with spaces stays whole.
fn parse_preferred(output: &str) -> Vec<String> {
    output.lines().skip(1).map(str::trim).filter(|line| !line.is_empty()).map(str::to_string).collect()
}

/// The `SSID : <value>` line of `ipconfig getsummary` or `wdutil info` (the first one; `BSSID` is a different key). `None`
/// when there is none, it is empty, or macOS redacts it as `<redacted>`.
fn parse_ssid(output: &str) -> Option<String> {
    for line in output.lines() {
        let Some((key, value)) = line.split_once(':') else { continue };
        if key.trim() != "SSID" {
            continue;
        }
        let value = value.trim();
        return if value.is_empty() || value.eq_ignore_ascii_case("<redacted>") { None } else { Some(value.to_string()) };
    }
    None
}

/// What the Mac is joined to, once per run; the log says which tool answered.
struct Connections {
    ssid: Option<String>,
}

impl Connections {
    /// `ipconfig getsummary <dev>` first; macOS 14 and later redact the SSID there from some callers, so then
    /// `wdutil info`, which needs root (this is the root daemon). Neither giving a value leaves it unknown.
    fn read(device: &str) -> Connections {
        if let Ok((true, text)) = run_tool(IPCONFIG, &["getsummary", device]) {
            if let Some(ssid) = parse_ssid(&text) {
                logging::info("wifi: the joined network was read from ipconfig getsummary");
                return Connections { ssid: Some(ssid) };
            }
        }
        if let Ok((true, text)) = run_tool(WDUTIL, &["info"]) {
            if let Some(ssid) = parse_ssid(&text) {
                logging::info("wifi: the joined network was read from wdutil info");
                return Connections { ssid: Some(ssid) };
            }
        }
        logging::info("wifi: neither ipconfig getsummary nor wdutil info showed the joined network");
        Connections { ssid: None }
    }

    /// `None` when this Mac could not say what it is joined to.
    fn of(&self, ssid: &str) -> Option<bool> {
        self.ssid.as_ref().map(|joined| same_ssid(joined, ssid))
    }
}

/// The security keywords `networksetup` is tried with, in order; the first it accepts wins.
fn keywords(security: Security) -> &'static [&'static str] {
    match security {
        Security::Wpa2Personal => &["WPA2"],
        Security::Wpa2Wpa3Personal => &["WPA2/WPA3", "WPA2"],
        // Only this: a WPA2 entry would not join a WPA3-only network, so a refusal is a failure, not a fallback.
        Security::Wpa3Personal => &["WPA3"],
    }
}

/// The Wi-Fi interface. Everything that touches the preferred list goes through it.
struct Mac {
    device: String,
}

impl Mac {
    /// `Ok(None)` is a Mac with no Wi-Fi interface; `Err` is not being able to ask.
    fn find() -> std::result::Result<Option<Mac>, String> {
        let ports = networksetup(&["-listallhardwareports"]).map_err(|why| format!("the network hardware could not be listed: {why}"))?;
        if let Some(device) = parse_wifi_device(&ports) {
            return Ok(Some(Mac { device }));
        }
        // For odd hardware-port names: ask each device whether it has a radio.
        for device in parse_devices(&ports) {
            if let Ok(power) = networksetup(&["-getairportpower", &device]) {
                if is_wifi_power_answer(&power, &device) {
                    return Ok(Some(Mac { device }));
                }
            }
        }
        Ok(None)
    }

    fn list(&self) -> std::result::Result<Vec<String>, String> {
        networksetup(&["-listpreferredwirelessnetworks", &self.device]).map(|text| parse_preferred(&text))
    }

    /// Whether the preferred list, read now, has no entry named `ssid`. A list that cannot be read counts as having it, so
    /// a name still there is never dropped from `retired` unremoved.
    fn absent(&self, ssid: &str) -> bool {
        self.list().map_or(false, |names| !names.iter().any(|name| same_ssid(name, ssid)))
    }

    /// Removes the entry, by the name it is stored under, then both shapes of its System keychain item. Already gone counts
    /// as removed.
    fn delete(&self, ssid: &str) -> std::result::Result<(), String> {
        let names = self.list().map_err(|why| format!("the preferred networks could not be listed: {why}"))?;
        for name in names.iter().filter(|name| same_ssid(name, ssid)) {
            networksetup(&["-removepreferredwirelessnetwork", &self.device, name])?;
        }
        forget_keychain_item(ssid);
        Ok(())
    }
}

/// The System keychain item holding a network's passphrase, in both shapes it has had (`-a` and `-s`). A missing one is
/// not an error: this is cleaning up.
fn forget_keychain_item(ssid: &str) {
    for flag in ["-a", "-s"] {
        let _ = run_tool(SECURITY, &["delete-generic-password", "-D", "AirPort network password", flag, ssid, SYSTEM_KEYCHAIN]);
    }
}

/// Writes the network: the old keychain item off (so a rotated passphrase cannot be shadowed by a stale one), then
/// `networksetup` with each keyword in turn, then a check that it is in the list. The preferred entry is not removed
/// first: removing the joined network drops the connection, and adding it in place replaces it.
/// `Ok(note)` says which keyword landed when that is not the plain one.
///
/// shortcut: the passphrase is briefly visible to local ps; move to a com.apple.wifi.managed profile once Macs are under
/// MDM. `networksetup` has no stdin form, so it is on argv for as long as the call runs.
///
/// `hidden` needs nothing here: macOS probes for remembered networks by name, so a non-broadcasting SSID in the list is
/// found the same as a visible one. Private Wi-Fi Address (MAC randomisation) cannot be set without MDM: see this agent's
/// CLAUDE.md, and IP-1236 for why the office cares.
fn write_network(mac: &Mac, network: &ServedNetwork, security: Security) -> std::result::Result<Option<String>, String> {
    forget_keychain_item(&network.ssid);
    let mut last = String::new();
    let mut landed = None;
    for keyword in keywords(security) {
        match networksetup(&["-addpreferredwirelessnetworkatindex", &mac.device, &network.ssid, "0", keyword, &network.passphrase]) {
            Ok(_) => {
                landed = Some(*keyword);
                break;
            }
            Err(why) => last = why,
        }
    }
    let Some(landed) = landed else {
        return Err(match security {
            Security::Wpa3Personal => "this Mac's networksetup cannot add a WPA3-only network; that needs MDM. Use WPA2/WPA3-Personal".to_string(),
            _ => format!("networksetup refused the network: {last}"),
        });
    };
    let names = mac.list().map_err(|why| format!("the preferred networks could not be read after adding: {why}"))?;
    if !names.iter().any(|name| same_ssid(name, &network.ssid)) {
        return Err("networksetup accepted the network but it is not in the preferred list".to_string());
    }
    Ok(match (security, landed) {
        (Security::Wpa2Wpa3Personal, "WPA2") => Some("written as WPA2: this macOS does not accept WPA2/WPA3".to_string()),
        (Security::Wpa2Wpa3Personal, keyword) => Some(format!("written as {keyword}")),
        _ => None,
    })
}

#[cfg(test)]
mod macos_tests {
    use super::*;

    const PORTS: &str = "\nHardware Port: Ethernet Adapter (en4)\nDevice: en4\nEthernet Address: aa:bb:cc:00:00:01\n\nHardware Port: Wi-Fi\nDevice: en0\nEthernet Address: aa:bb:cc:00:00:02\n\nHardware Port: Thunderbolt Bridge\nDevice: bridge0\nEthernet Address: N/A\n\nVLAN Configurations\n===================\n";

    #[test]
    fn the_wifi_device_is_the_one_after_the_wifi_port() {
        assert_eq!(parse_wifi_device(PORTS).as_deref(), Some("en0"));
        assert_eq!(parse_wifi_device(&PORTS.replace("Hardware Port: Wi-Fi", "Hardware Port: AirPort")).as_deref(), Some("en0"));
    }

    #[test]
    fn no_wifi_port_means_no_device_and_the_next_ports_device_is_not_taken() {
        let ports = "Hardware Port: Wi-Fi\n\nHardware Port: Thunderbolt Bridge\nDevice: bridge0\n";
        assert_eq!(parse_wifi_device(ports), None);
        assert_eq!(parse_wifi_device("Hardware Port: Ethernet\nDevice: en4\n"), None);
        assert_eq!(parse_wifi_device(""), None);
    }

    #[test]
    fn every_device_is_listed_for_the_fallback() {
        assert_eq!(parse_devices(PORTS), vec!["en4", "en0", "bridge0"]);
    }

    #[test]
    fn a_power_answer_counts_only_for_that_device_and_without_an_error() {
        assert!(is_wifi_power_answer("Wi-Fi Power (en1): On\n", "en1"));
        assert!(!is_wifi_power_answer("Wi-Fi Power (en1): On\n", "en0"));
        assert!(!is_wifi_power_answer("** Error: bridge0 is not a Wi-Fi interface.\n", "bridge0"));
        assert!(!is_wifi_power_answer("** Error: Wi-Fi Power (en1) is odd\n", "en1"));
    }

    #[test]
    fn the_preferred_list_drops_its_header_and_keeps_names_with_spaces() {
        let text = "Preferred networks on en0:\n\tExample Corp Wi-Fi\n\tCafe  Guest Net\n\tHome\n";
        assert_eq!(parse_preferred(text), vec!["Example Corp Wi-Fi", "Cafe  Guest Net", "Home"]);
        assert!(parse_preferred("Preferred networks on en0:\n").is_empty());
        assert!(parse_preferred("").is_empty());
    }

    #[test]
    fn an_error_line_is_a_failure_even_with_exit_zero() {
        assert!(has_error_line("** Error: Could not find network Foo.\n"));
        assert!(has_error_line("Failed to join.\n** Error: Failed to add\n"));
        assert!(!has_error_line("Preferred networks on en0:\n\tFoo\n"));
        assert!(!has_error_line(""));
    }

    #[test]
    fn the_ipconfig_summary_gives_the_ssid_unless_redacted_or_missing() {
        let real = "<dictionary> {\n  BSSID : aa:bb:cc:00:00:03\n  InterfaceType : WiFi\n  SSID : Example Net\n  Security : WPA2_PSK\n}\n";
        assert_eq!(parse_ssid(real).as_deref(), Some("Example Net"));
        assert_eq!(parse_ssid(&real.replace("Example Net", "<redacted>")), None);
        assert_eq!(parse_ssid("<dictionary> {\n  BSSID : aa:bb:cc:00:00:03\n  InterfaceType : WiFi\n}\n"), None);
        assert_eq!(parse_ssid(""), None);
    }

    #[test]
    fn wdutil_info_gives_the_first_ssid_line() {
        let text = "————————————————————————————————————\nWIFI\n————————————————————————————————————\n    MAC Address          : aa:bb:cc:00:00:02 (hw=aa:bb:cc:00:00:02)\n    Interface Name       : en0\n    Power                : On [On]\n    SSID                 : Example Net\n    BSSID                : aa:bb:cc:00:00:03\n    Security             : WPA2 Personal\n";
        assert_eq!(parse_ssid(text).as_deref(), Some("Example Net"));
        assert_eq!(parse_ssid(&text.replace("Example Net", "<redacted>")), None);
    }

    #[test]
    fn a_colon_inside_the_ssid_is_kept() {
        assert_eq!(parse_ssid("  SSID : Lab: 5G\n").as_deref(), Some("Lab: 5G"));
    }

    #[test]
    fn the_keywords_are_tried_in_the_order_each_type_allows() {
        assert_eq!(keywords(Security::Wpa2Personal), &["WPA2"]);
        assert_eq!(keywords(Security::Wpa2Wpa3Personal), &["WPA2/WPA3", "WPA2"]);
        assert_eq!(keywords(Security::Wpa3Personal), &["WPA3"]);
    }

    #[test]
    fn what_this_mac_is_joined_to_is_none_when_unknown() {
        let unknown = Connections { ssid: None };
        assert_eq!(unknown.of("Example Net"), None);
        let known = Connections { ssid: Some("example net".to_string()) };
        assert_eq!(known.of("Example Net"), Some(true));
        assert_eq!(known.of("Other"), Some(false));
    }

    fn live_net(security: &str, revision: i64) -> ServedNetwork {
        ServedNetwork {
            id: "6f1c2a9e-0000-4000-8000-000000001266".to_string(),
            revision,
            ssid: "Kintsugi Test 1266".to_string(),
            security: security.to_string(),
            passphrase: "made-up test phrase 1266".to_string(),
            hidden: true,
            replaces: Vec::new(),
            signature: "sig".to_string(),
        }
    }

    /// Run as root on a Mac with Wi-Fi: build the binary as yourself with `cargo test --locked --no-run`, then
    /// `sudo <that binary> live_wifi --ignored --nocapture`. Writes a made-up network through the real functions, adds it
    /// again, tries WPA2/WPA3, removes it, and checks the Mac's other preferred networks are as they were.
    #[test]
    #[ignore = "changes this Mac's preferred Wi-Fi networks: run by hand with sudo"]
    fn live_wifi_preferred_round_trip() {
        let mac = Mac::find().expect("find").expect("this Mac has no Wi-Fi interface");
        let name = "Kintsugi Test 1266";
        println!("device: {}", mac.device);
        let before = mac.list().expect("list");
        assert!(!before.iter().any(|n| same_ssid(n, name)), "the test network is already on this Mac");

        // Removes the test network however this test ends, a failed assert included, so a half-run never leaves it on the
        // Mac (the next run would stop at the check above). Made only after that check, so it never removes a network that
        // was there before the test.
        struct Cleanup<'a>(&'a Mac, &'static str);
        impl Drop for Cleanup<'_> {
            fn drop(&mut self) {
                if let Err(why) = self.0.delete(self.1) {
                    println!("CLEANUP FAILED, remove it by hand: networksetup -removepreferredwirelessnetwork {} '{}' ({why})", self.0.device, self.1);
                }
            }
        }
        let _cleanup = Cleanup(&mac, name);

        let connections = Connections::read(&mac.device);
        println!("joined (source is in the log line above if logging goes to stdout): {:?}", connections.ssid);

        // 1. Added, WPA2.
        let v1 = live_net("Wpa2Personal", 1);
        assert_eq!(write_network(&mac, &v1, Security::Wpa2Personal), Ok(None));
        assert!(mac.list().expect("list").iter().any(|n| same_ssid(n, name)));

        // 2. Added again (a new revision): still exactly one entry.
        let v2 = live_net("Wpa2Personal", 2);
        assert_eq!(write_network(&mac, &v2, Security::Wpa2Personal), Ok(None));
        let count = mac.list().expect("list").iter().filter(|n| same_ssid(n, name)).count();
        assert_eq!(count, 1, "adding it again must replace, not duplicate");

        // 3. WPA2/WPA3: which keyword landed?
        let v3 = live_net("Wpa2Wpa3Personal", 3);
        match write_network(&mac, &v3, Security::Wpa2Wpa3Personal) {
            Ok(None) => println!("KEYWORD: WPA2/WPA3 landed"),
            Ok(Some(note)) => println!("KEYWORD: {note}"),
            Err(why) => println!("KEYWORD: write failed: {why}"),
        }
        assert_eq!(mac.list().expect("list").iter().filter(|n| same_ssid(n, name)).count(), 1);

        // 4. Removed, and gone; removing again is not an error.
        mac.delete(name).expect("delete");
        assert!(!mac.list().expect("list").iter().any(|n| same_ssid(n, name)), "the test network is gone");
        mac.delete(name).expect("deleting what is already gone is not an error");

        // 5. Nothing else changed.
        assert_eq!(mac.list().expect("list"), before, "the Mac's other preferred networks changed");
    }
}
