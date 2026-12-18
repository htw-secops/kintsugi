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

// ---- Windows ----

use std::ffi::c_void;
use std::ptr::{null, null_mut};

use anyhow::{Context as _, Result};
use windows_sys::core::GUID;
use windows_sys::Win32::Foundation::{ERROR_BAD_PROFILE, ERROR_INVALID_STATE, ERROR_NOT_FOUND, ERROR_SERVICE_NOT_ACTIVE, HANDLE};
use windows_sys::Win32::NetworkManagement::WiFi::{
    wlan_intf_opcode_current_connection, wlan_interface_state_connected, WlanCloseHandle, WlanDeleteProfile, WlanEnumInterfaces, WlanFreeMemory,
    WlanGetProfileList, WlanOpenHandle, WlanQueryInterface, WlanReasonCodeToString, WlanSetProfile, WLAN_CONNECTION_ATTRIBUTES,
    WLAN_INTERFACE_INFO_LIST, WLAN_PROFILE_INFO_LIST, WLAN_PROFILE_USER,
};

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

    let wlan = match open() {
        Ok(Opened::Ready(wlan)) => wlan,
        Ok(Opened::NotApplicable(why)) => {
            // Nothing is written or removed: there is no adapter to write to, and a profile cannot be judged absent.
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
    // gates on. Only a managed network's name is ever looked up in it.
    let connections = wlan.connections();
    let plan = plan(&checked, &state, &|ssid| wlan.present(ssid));
    let position = |id: &str| checked.iter().position(|(network, _)| network.id == id).unwrap_or(0);

    for (network, security) in &plan.writes {
        let had_entry = state.networks.contains_key(&network.id);
        let was_present = wlan.present(&network.ssid);
        let joined = connections.of(&network.ssid);
        match write_network(&wlan, network, *security) {
            Ok(note) => {
                let mut parts = vec![match (had_entry, was_present) {
                    (false, true) => "adopted the existing profile".to_string(),
                    (true, true) => format!("updated to version {}", network.revision),
                    _ => "added".to_string(),
                }];
                parts.extend(note.map(str::to_string));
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
        let joined = connections.of(&network.ssid);
        apply_outcome(&mut state, network, true, joined);
        let detail = if joined == Some(true) { "already current; joined" } else { "already current" };
        results.push((position(&network.id), WifiResult::new(network, "Installed", joined, detail, &passphrases)));
    }

    // A network no longer served: its profile off, then its entry. One that will not come off stays on the list, so it is
    // tried again next hour.
    for (id, ssid) in &plan.forget {
        match ssid {
            None => {
                state.networks.remove(id);
            }
            Some(ssid) => match wlan.delete(ssid) {
                Ok(()) => {
                    logging::info(&redact(&format!("wifi: removed the profile '{ssid}' (no longer served)"), &passphrases));
                    state.networks.remove(id);
                }
                Err(why) => logging::warn(&redact(&format!("wifi: could not remove '{ssid}': {why}; tried again next hour"), &passphrases)),
            },
        }
    }

    // What a joined network replaces, and its own old names.
    for (id, ssid) in removals_after(&state, &checked) {
        if wlan.absent(&ssid) {
            drop_retired(&mut state, &id, &ssid);
            continue;
        }
        match wlan.delete(&ssid) {
            Ok(()) => {
                logging::info(&redact(&format!("wifi: removed the profile '{ssid}' (replaced)"), &passphrases));
                drop_retired(&mut state, &id, &ssid);
            }
            Err(why) => logging::warn(&redact(&format!("wifi: could not remove '{ssid}': {why}; tried again next hour"), &passphrases)),
        }
    }

    state.save();
    report(client, config, serial_number, results)
}

fn fetch(client: &reqwest::blocking::Client, config: &Config, serial_number: &str) -> Result<Vec<ServedNetwork>> {
    let response = crate::service::get_with_retry("this PC's Wi-Fi networks", || client.get(config.wifi_networks_url()).query(&[("serialNumber", serial_number)]))?;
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

/// An open WLAN client handle and the adapters it found. Closing it is the `Drop`.
struct Wlan {
    handle: HANDLE,
    interfaces: Vec<GUID>,
}

impl Drop for Wlan {
    fn drop(&mut self) {
        // SAFETY: `handle` came from a successful `WlanOpenHandle` and is closed once.
        unsafe { WlanCloseHandle(self.handle, null()) };
    }
}

enum Opened {
    Ready(Wlan),
    NotApplicable(&'static str),
}

/// A failed `WlanSetProfile`: its error number, and the text this agent reports (the number plus Windows' own reason).
struct WriteError {
    code: u32,
    text: String,
}

/// What each adapter is joined to. `answered` is false only when every query failed with something other than "not
/// connected", which is the one case where joined is not known.
struct Connections {
    names: Vec<String>,
    answered: bool,
}

impl Connections {
    fn of(&self, ssid: &str) -> Option<bool> {
        if !self.answered {
            return None;
        }
        Some(self.names.iter().any(|name| same_ssid(name, ssid)))
    }
}

fn wide(text: &str) -> Vec<u16> {
    text.encode_utf16().chain(std::iter::once(0)).collect()
}

fn from_wide(buffer: &[u16]) -> String {
    let end = buffer.iter().position(|&c| c == 0).unwrap_or(buffer.len());
    String::from_utf16_lossy(&buffer[..end])
}

fn open() -> std::result::Result<Opened, String> {
    let mut negotiated = 0u32;
    let mut handle: HANDLE = null_mut();
    // SAFETY: both out-pointers are to locals that outlive the call.
    let rc = unsafe { WlanOpenHandle(2, null(), &mut negotiated, &mut handle) };
    if rc == ERROR_SERVICE_NOT_ACTIVE {
        return Ok(Opened::NotApplicable("the WLAN AutoConfig service is not running"));
    }
    if rc != 0 {
        return Err(format!("the WLAN API could not be opened (error {rc})"));
    }
    // From here the handle is closed by `Wlan`'s Drop, whichever way this returns.
    let mut wlan = Wlan { handle, interfaces: Vec::new() };
    let mut list: *mut WLAN_INTERFACE_INFO_LIST = null_mut();
    // SAFETY: `handle` is open and `list` is a local out-pointer.
    let rc = unsafe { WlanEnumInterfaces(handle, null(), &mut list) };
    if rc == ERROR_SERVICE_NOT_ACTIVE {
        return Ok(Opened::NotApplicable("the WLAN AutoConfig service is not running"));
    }
    if rc != 0 || list.is_null() {
        return Err(format!("the Wi-Fi adapters could not be listed (error {rc})"));
    }
    // SAFETY: on success `list` points at `dwNumberOfItems` consecutive entries, valid until it is freed just below.
    unsafe {
        let items = std::slice::from_raw_parts((*list).InterfaceInfo.as_ptr(), (*list).dwNumberOfItems as usize);
        wlan.interfaces = items.iter().map(|item| item.InterfaceGuid).collect();
        WlanFreeMemory(list as *const c_void);
    }
    if wlan.interfaces.is_empty() {
        return Ok(Opened::NotApplicable("no Wi-Fi adapter"));
    }
    Ok(Opened::Ready(wlan))
}

impl Wlan {
    /// One adapter's profiles: the name, and whether it is an all-user profile. Per-user profiles are listed too, so the
    /// caller can leave them alone.
    fn profiles(&self, guid: &GUID) -> std::result::Result<Vec<(String, bool)>, u32> {
        let mut list: *mut WLAN_PROFILE_INFO_LIST = null_mut();
        // SAFETY: `handle` is open, `guid` is a valid adapter GUID and `list` is a local out-pointer.
        let rc = unsafe { WlanGetProfileList(self.handle, guid, null(), &mut list) };
        if rc != 0 || list.is_null() {
            return Err(rc);
        }
        // SAFETY: on success `list` points at `dwNumberOfItems` consecutive entries, valid until freed here.
        let profiles = unsafe {
            let items = std::slice::from_raw_parts((*list).ProfileInfo.as_ptr(), (*list).dwNumberOfItems as usize);
            let profiles = items.iter().map(|item| (from_wide(&item.strProfileName), item.dwFlags & WLAN_PROFILE_USER == 0)).collect();
            WlanFreeMemory(list as *const c_void);
            profiles
        };
        Ok(profiles)
    }

    /// Whether an all-user profile named `ssid` (ignoring case) exists on every adapter. An adapter whose list cannot be
    /// read counts as having it: not knowing must not make [`plan`] rewrite a current profile.
    fn present(&self, ssid: &str) -> bool {
        self.interfaces.iter().all(|guid| match self.profiles(guid) {
            Ok(profiles) => profiles.iter().any(|(name, all_user)| *all_user && same_ssid(name, ssid)),
            Err(_) => true,
        })
    }

    /// Whether no adapter has an all-user profile named `ssid`. An adapter whose list cannot be read counts as having it,
    /// so a name still on one adapter is never dropped from `retired` unremoved.
    fn absent(&self, ssid: &str) -> bool {
        self.interfaces.iter().all(|guid| match self.profiles(guid) {
            Ok(profiles) => !profiles.iter().any(|(name, all_user)| *all_user && same_ssid(name, ssid)),
            Err(_) => false,
        })
    }

    /// `WlanSetProfile` on every adapter, all-user, overwriting by name: that is how the NinjaOne-made profile is adopted.
    /// The XML holds the passphrase, so it lives only in this memory, and the UTF-16 copy is cleared after the calls.
    fn set_profile(&self, xml: &str) -> std::result::Result<(), WriteError> {
        let mut text = wide(xml);
        let mut outcome = Ok(());
        for guid in &self.interfaces {
            let mut reason = 0u32;
            // SAFETY: `text` is NUL-terminated and outlives the call; the other pointers are null or locals.
            let rc = unsafe { WlanSetProfile(self.handle, guid, 0, text.as_ptr(), null(), 1, null(), &mut reason) };
            if rc != 0 {
                outcome = Err(WriteError { code: rc, text: format!("Windows refused the profile (error {rc}): {}", reason_text(reason)) });
                break;
            }
        }
        text.fill(0);
        outcome
    }

    /// What each adapter is connected to right now. `ERROR_INVALID_STATE` is "not connected", an answer.
    fn connections(&self) -> Connections {
        let mut names = Vec::new();
        let mut answered = false;
        for guid in &self.interfaces {
            let mut size = 0u32;
            let mut data: *mut c_void = null_mut();
            let mut value_type = 0;
            // SAFETY: `handle` is open, `guid` is valid and the out-pointers are locals.
            let rc = unsafe { WlanQueryInterface(self.handle, guid, wlan_intf_opcode_current_connection, null(), &mut size, &mut data, &mut value_type) };
            if rc == ERROR_INVALID_STATE {
                answered = true;
                continue;
            }
            if rc != 0 || data.is_null() {
                continue;
            }
            answered = true;
            // SAFETY: for this opcode `data` is a `WLAN_CONNECTION_ATTRIBUTES`, valid until freed here.
            unsafe {
                let attributes = &*(data as *const WLAN_CONNECTION_ATTRIBUTES);
                if attributes.isState == wlan_interface_state_connected {
                    names.push(from_wide(&attributes.strProfileName));
                }
                WlanFreeMemory(data as *const c_void);
            }
        }
        Connections { names, answered }
    }

    /// Removes the all-user profile named `ssid` from every adapter that has it, by the name it is stored under. Already
    /// gone counts as removed. A per-user profile is never touched.
    fn delete(&self, ssid: &str) -> std::result::Result<(), String> {
        for guid in &self.interfaces {
            let profiles = self.profiles(guid).map_err(|rc| format!("the profiles could not be listed (error {rc})"))?;
            for (name, all_user) in profiles {
                if !all_user || !same_ssid(&name, ssid) {
                    continue;
                }
                let name = wide(&name);
                // SAFETY: `name` is NUL-terminated and outlives the call.
                let rc = unsafe { WlanDeleteProfile(self.handle, guid, name.as_ptr(), null()) };
                if rc != 0 && rc != ERROR_NOT_FOUND {
                    return Err(format!("Windows would not remove it (error {rc})"));
                }
            }
        }
        Ok(())
    }
}

fn reason_text(reason: u32) -> String {
    let mut buffer = [0u16; 512];
    // SAFETY: the buffer's length in characters is what is passed.
    let rc = unsafe { WlanReasonCodeToString(reason, buffer.len() as u32, buffer.as_mut_ptr(), null()) };
    if rc != 0 {
        return format!("reason {reason}");
    }
    from_wide(&buffer)
}

/// Writes the profile. A `Wpa2Wpa3Personal` network that Windows refuses with `ERROR_BAD_PROFILE` (a Windows without WPA3
/// transition mode) is written again as WPA2-Personal, and the note says so. `Ok(note)` is that note, if any.
fn write_network(wlan: &Wlan, network: &ServedNetwork, security: Security) -> std::result::Result<Option<&'static str>, String> {
    match wlan.set_profile(&profile_xml(network, security)) {
        Ok(()) => Ok(None),
        Err(err) if err.code == ERROR_BAD_PROFILE && security == Security::Wpa2Wpa3Personal => match wlan.set_profile(&profile_xml(network, Security::Wpa2Personal)) {
            Ok(()) => Ok(Some("written as WPA2-Personal: this Windows does not accept WPA3 transition mode")),
            Err(err) => Err(err.text),
        },
        Err(err) => Err(err.text),
    }
}

fn xml_escape(text: &str) -> String {
    let mut out = String::with_capacity(text.len());
    for c in text.chars() {
        match c {
            '&' => out.push_str("&amp;"),
            '<' => out.push_str("&lt;"),
            '>' => out.push_str("&gt;"),
            '"' => out.push_str("&quot;"),
            '\'' => out.push_str("&apos;"),
            c => out.push(c),
        }
    }
    out
}

/// The all-user profile `WlanSetProfile` takes. The same shape the NinjaOne script wrote, plus the hidden flag from the
/// network. **MAC randomisation stays off** because the office usage tracker (IP-1236) matches laptops by MAC address; the
/// seed is the network id's first eight hex digits, so a rewrite produces the same XML. This text holds the passphrase: it
/// is never written to a file and never logged.
fn profile_xml(network: &ServedNetwork, security: Security) -> String {
    let (authentication, transition) = match security {
        Security::Wpa2Personal => ("WPA2PSK", ""),
        Security::Wpa3Personal => ("WPA3SAE", ""),
        Security::Wpa2Wpa3Personal => ("WPA3SAE", "<transitionMode xmlns=\"http://www.microsoft.com/networking/WLAN/profile/v4\">true</transitionMode>"),
    };
    let ssid = xml_escape(&network.ssid);
    let hex: String = network.ssid.bytes().map(|b| format!("{b:02X}")).collect();
    let seed = network.id.get(..8).and_then(|digits| u32::from_str_radix(digits, 16).ok()).unwrap_or(0);
    format!(
        "<?xml version=\"1.0\"?>\n\
<WLANProfile xmlns=\"http://www.microsoft.com/networking/WLAN/profile/v1\">\n\
  <name>{ssid}</name>\n\
  <SSIDConfig><SSID><hex>{hex}</hex><name>{ssid}</name></SSID><nonBroadcast>{hidden}</nonBroadcast></SSIDConfig>\n\
  <connectionType>ESS</connectionType>\n\
  <connectionMode>auto</connectionMode>\n\
  <MSM><security>\n\
    <authEncryption><authentication>{authentication}</authentication><encryption>AES</encryption><useOneX>false</useOneX>{transition}</authEncryption>\n\
    <sharedKey><keyType>passPhrase</keyType><protected>false</protected><keyMaterial>{passphrase}</keyMaterial></sharedKey>\n\
  </security></MSM>\n\
  <MacRandomization xmlns=\"http://www.microsoft.com/networking/WLAN/profile/v3\">\n\
    <enableRandomization>false</enableRandomization><randomizationSeed>{seed}</randomizationSeed>\n\
  </MacRandomization>\n\
</WLANProfile>\n",
        hidden = network.hidden,
        passphrase = xml_escape(&network.passphrase),
    )
}

#[cfg(test)]
mod windows_tests {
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

    #[test]
    fn the_profile_is_hidden_auto_and_not_randomised() {
        let xml = profile_xml(&net("Ab", "correct horse battery", true), Security::Wpa2Personal);
        assert!(xml.contains("<name>Ab</name>"));
        assert!(xml.contains("<hex>4162</hex>"), "uppercase hex of the UTF-8 bytes");
        assert!(xml.contains("<nonBroadcast>true</nonBroadcast>"));
        assert!(xml.contains("<connectionMode>auto</connectionMode>"));
        assert!(xml.contains("<authentication>WPA2PSK</authentication><encryption>AES</encryption><useOneX>false</useOneX></authEncryption>"));
        assert!(xml.contains("<keyType>passPhrase</keyType><protected>false</protected><keyMaterial>correct horse battery</keyMaterial>"));
        assert!(xml.contains("<enableRandomization>false</enableRandomization><randomizationSeed>1864116894</randomizationSeed>"), "0x6f1c2a9e");
        assert!(!xml.contains("transitionMode"));
        assert!(profile_xml(&net("Ab", "correct horse battery", false), Security::Wpa2Personal).contains("<nonBroadcast>false</nonBroadcast>"));
    }

    #[test]
    fn the_security_types_pick_their_authentication() {
        let n = net("Ab", "correct horse battery", true);
        assert!(profile_xml(&n, Security::Wpa3Personal).contains("<authentication>WPA3SAE</authentication>"));
        assert!(!profile_xml(&n, Security::Wpa3Personal).contains("transitionMode"));
        let both = profile_xml(&n, Security::Wpa2Wpa3Personal);
        assert!(both.contains("<authentication>WPA3SAE</authentication>"));
        assert!(both.contains("<transitionMode xmlns=\"http://www.microsoft.com/networking/WLAN/profile/v4\">true</transitionMode></authEncryption>"));
    }

    #[test]
    fn every_text_value_is_escaped_and_the_hex_is_of_the_raw_bytes() {
        let xml = profile_xml(&net("A&B <\"'>é", "p&ss<w>\"or'd1", true), Security::Wpa2Personal);
        assert!(xml.contains("<name>A&amp;B &lt;&quot;&apos;&gt;é</name>"));
        assert!(xml.contains("<keyMaterial>p&amp;ss&lt;w&gt;&quot;or&apos;d1</keyMaterial>"));
        assert!(xml.contains("<hex>412642203C2227 3EC3A9</hex>".replace(' ', "").as_str()));
    }

    #[test]
    fn the_xml_is_deterministic() {
        let n = net("Example", "correct horse battery", true);
        assert_eq!(profile_xml(&n, Security::Wpa2Personal), profile_xml(&n, Security::Wpa2Personal));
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

    fn netsh(args: &[&str]) -> String {
        let out = std::process::Command::new("netsh").args(args).output().expect("netsh");
        String::from_utf8_lossy(&out.stdout).to_string()
    }

    /// Run on the HP laptop as an administrator: `cargo test --locked live_wifi_profile_round_trip -- --ignored --nocapture`.
    /// Writes a made-up hidden network through the real functions, checks it, rewrites it, removes it. `netsh` appears
    /// here only to show what Windows holds (never `key=clear`); the agent itself never runs it.
    #[test]
    #[ignore = "writes a Wi-Fi profile on this PC: run by hand as an administrator"]
    fn live_wifi_profile_round_trip() {
        let wlan = match open().expect("open") {
            Opened::Ready(wlan) => wlan,
            Opened::NotApplicable(why) => panic!("not applicable here: {why}"),
        };
        let name = "Kintsugi Test 1266";
        assert!(!wlan.present(name), "the test network is already on this PC");
        println!("interfaces: {}", wlan.interfaces.len());
        let connections = wlan.connections();
        println!("joined to the test network now: {:?}; connected profile count: {}", connections.of(name), connections.names.len());
        println!("joined (would be) for the connected profile name, as the agent reads it: {:?}", connections.names.first().map(|n| connections.of(n)));

        // 1. Written: new, WPA2.
        let v1 = live_net("Wpa2Personal", 1);
        let served = vec![(v1.clone(), check_fields(&v1))];
        let p = plan(&served, &WifiState::default(), &|s| wlan.present(s));
        assert_eq!(p.writes.len(), 1);
        assert_eq!(write_network(&wlan, &v1, Security::Wpa2Personal), Ok(None));
        assert!(wlan.present(name));
        let mut st = WifiState::default();
        apply_outcome(&mut st, &v1, true, Some(false));
        println!("--- netsh wlan show profile (no key) ---\n{}", netsh(&["wlan", "show", "profile", &format!("name={name}")]));

        // 2. Current: kept.
        let served = vec![(v1.clone(), check_fields(&v1))];
        let p = plan(&served, &st, &|s| wlan.present(s));
        assert!(p.writes.is_empty() && p.keeps.len() == 1, "a current profile is kept");

        // 3. Revision 2: written, then kept.
        let v2 = live_net("Wpa2Personal", 2);
        let served = vec![(v2.clone(), check_fields(&v2))];
        assert_eq!(plan(&served, &st, &|s| wlan.present(s)).writes.len(), 1);
        assert_eq!(write_network(&wlan, &v2, Security::Wpa2Personal), Ok(None));
        apply_outcome(&mut st, &v2, true, Some(false));
        assert!(plan(&served, &st, &|s| wlan.present(s)).keeps.len() == 1, "kept after revision 2");

        // 4. Transition mode: was it accepted?
        let v3 = live_net("Wpa2Wpa3Personal", 3);
        match write_network(&wlan, &v3, Security::Wpa2Wpa3Personal) {
            Ok(None) => println!("TRANSITION MODE: accepted"),
            Ok(Some(note)) => println!("TRANSITION MODE: refused; fallback: {note}"),
            Err(why) => println!("TRANSITION MODE: write failed: {why}"),
        }
        println!("--- after the transition write ---\n{}", netsh(&["wlan", "show", "profile", &format!("name={name}")]));

        // 5. Removed, and gone.
        wlan.delete(name).expect("delete");
        assert!(!wlan.present(name), "the test network is gone");
        wlan.delete(name).expect("deleting what is already gone is not an error");
    }
}
