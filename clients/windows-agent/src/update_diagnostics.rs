//! Why is this PC not getting Windows updates? The policy that steers Windows Update and the last update scan,
//! read-only, and sent on the check-in as `windowsUpdate` (`CreateHostCommand.WindowsUpdate`, server side
//! `WindowsUpdateReport`). The server judges it (`DETECTION_MISMATCH`, `WindowsPatchCompliance`); the agent only
//! reports. Nothing here ever writes the registry or changes a Windows Update setting.
//!
//! Deliberately not reported: the build and revision (the server already has them as `operatingSystemVersionId`) and
//! any "latest KB" (nothing on the machine can say it truthfully).
//!
//! A key that is not there is the normal case on an unmanaged PC, so every field is an `Option` and a missing key
//! is `None`, never an error. The server replaces the whole policy on each report, which is how a removed WSUS
//! policy stops showing.

use serde::Serialize;
use time::format_description::well_known::Rfc3339;
use time::OffsetDateTime;

/// Where Windows keeps the Windows Update policy (Group Policy, Intune, or a script).
const POLICY_KEY: &str = r"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate";
/// Windows keeps `UseWUServer` and `NoAutoUpdate` in this subkey of it, not in the key itself.
const AU_KEY: &str = r"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate\AU";
/// Windows' own record of its last successful detection: a UTC `yyyy-MM-dd HH:mm:ss` string.
const DETECT_KEY: &str = r"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\Results\Detect";

/// What the agent's own update search said: Windows' result code (2 is "succeeded") and how many updates it found.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct Scan {
    pub result_code: i32,
    pub updates_found: usize,
}

/// Mirrors the server's `WindowsUpdateReport` by hand (see `.claude/rules/hand-mirrored-dtos.md`).
#[derive(Debug, Default, Serialize, PartialEq, Eq)]
pub struct WindowsUpdateReport {
    #[serde(rename = "wsusServer", skip_serializing_if = "Option::is_none")]
    wsus_server: Option<String>,
    #[serde(rename = "useWsusServer", skip_serializing_if = "Option::is_none")]
    use_wsus_server: Option<bool>,
    #[serde(rename = "deferQualityUpdates", skip_serializing_if = "Option::is_none")]
    defer_quality_updates: Option<bool>,
    #[serde(rename = "deferQualityUpdatesDays", skip_serializing_if = "Option::is_none")]
    defer_quality_updates_days: Option<u32>,
    #[serde(rename = "targetReleaseVersion", skip_serializing_if = "Option::is_none")]
    target_release_version: Option<String>,
    #[serde(rename = "noAutoUpdate", skip_serializing_if = "Option::is_none")]
    no_auto_update: Option<bool>,
    #[serde(rename = "pauseQualityUpdates", skip_serializing_if = "Option::is_none")]
    pause_quality_updates: Option<bool>,
    #[serde(rename = "pauseFeatureUpdates", skip_serializing_if = "Option::is_none")]
    pause_feature_updates: Option<bool>,
    #[serde(skip_serializing_if = "Option::is_none")]
    scan: Option<ScanReport>,
}

#[derive(Debug, Serialize, PartialEq, Eq)]
struct ScanReport {
    #[serde(rename = "scannedAtUtc")]
    scanned_at_utc: String,
    #[serde(rename = "resultCode")]
    result_code: i32,
    #[serde(rename = "updatesFound")]
    updates_found: usize,
    #[serde(rename = "lastDetectUtc", skip_serializing_if = "Option::is_none")]
    last_detect_utc: Option<String>,
}

/// Registry reads, behind a trait so the rules below are tested against a map instead of a registry.
trait Values {
    fn dword(&self, key: &str, name: &str) -> Option<u32>;
    fn string(&self, key: &str, name: &str) -> Option<String>;
}

struct Registry;

impl Values for Registry {
    fn dword(&self, key: &str, name: &str) -> Option<u32> {
        open(key)?.get_value::<u32, _>(name).ok()
    }

    fn string(&self, key: &str, name: &str) -> Option<String> {
        open(key)?.get_value::<String, _>(name).ok()
    }
}

/// HKLM's 64-bit view, read only: `KEY_READ` cannot create or change anything.
fn open(path: &str) -> Option<winreg::RegKey> {
    use winreg::enums::{HKEY_LOCAL_MACHINE, KEY_READ, KEY_WOW64_64KEY};
    winreg::RegKey::predef(HKEY_LOCAL_MACHINE)
        .open_subkey_with_flags(path, KEY_READ | KEY_WOW64_64KEY)
        .ok()
}

/// The report for this check-in. `scan` is what the update search that ran just now found, or `None` when it failed.
pub fn read(scan: Option<Scan>) -> WindowsUpdateReport {
    build(&Registry, scan, OffsetDateTime::now_utc())
}

fn build(values: &dyn Values, scan: Option<Scan>, now: OffsetDateTime) -> WindowsUpdateReport {
    let flag = |key: &str, name: &str| values.dword(key, name).map(|v| v != 0);
    let text = |key: &str, name: &str| values.string(key, name).map(|v| v.trim().to_string()).filter(|v| !v.is_empty());

    // The target release is a pair: `TargetReleaseVersion` switches it on and `TargetReleaseVersionInfo` names it,
    // and a name left behind with the switch off pins nothing.
    let target = if flag(POLICY_KEY, "TargetReleaseVersion") == Some(true) {
        text(POLICY_KEY, "TargetReleaseVersionInfo")
    } else {
        None
    };

    WindowsUpdateReport {
        wsus_server: text(POLICY_KEY, "WUServer"),
        use_wsus_server: flag(AU_KEY, "UseWUServer"),
        defer_quality_updates: flag(POLICY_KEY, "DeferQualityUpdates"),
        defer_quality_updates_days: values.dword(POLICY_KEY, "DeferQualityUpdatesPeriodInDays"),
        target_release_version: target,
        no_auto_update: flag(AU_KEY, "NoAutoUpdate"),
        pause_quality_updates: flag(POLICY_KEY, "PauseQualityUpdates"),
        pause_feature_updates: flag(POLICY_KEY, "PauseFeatureUpdates"),
        scan: scan.and_then(|scan| {
            Some(ScanReport {
                scanned_at_utc: now.format(&Rfc3339).ok()?,
                result_code: scan.result_code,
                updates_found: scan.updates_found,
                last_detect_utc: text(DETECT_KEY, "LastSuccessTime").and_then(|t| parse_windows_time(&t)),
            })
        }),
    }
}

/// Windows writes `2026-11-30 01:23:45` in UTC with no zone.
fn parse_windows_time(text: &str) -> Option<String> {
    let format = time::macros::format_description!("[year]-[month]-[day] [hour]:[minute]:[second]");
    time::PrimitiveDateTime::parse(text, &format).ok()?.assume_utc().format(&Rfc3339).ok()
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::collections::HashMap;

    #[derive(Default)]
    struct Fake {
        dwords: HashMap<(&'static str, &'static str), u32>,
        strings: HashMap<(&'static str, &'static str), String>,
    }

    impl Values for Fake {
        fn dword(&self, key: &str, name: &str) -> Option<u32> {
            self.dwords.iter().find(|((k, n), _)| *k == key && *n == name).map(|(_, v)| *v)
        }
        fn string(&self, key: &str, name: &str) -> Option<String> {
            self.strings.iter().find(|((k, n), _)| *k == key && *n == name).map(|(_, v)| v.clone())
        }
    }

    fn now() -> OffsetDateTime {
        OffsetDateTime::from_unix_timestamp(1_795_000_000).unwrap()
    }

    #[test]
    fn a_wsus_and_deferral_policy_is_reported() {
        let mut values = Fake::default();
        values.strings.insert((POLICY_KEY, "WUServer"), " http://wsus.example.com:8530 ".to_string());
        values.dwords.insert((AU_KEY, "UseWUServer"), 1);
        values.dwords.insert((AU_KEY, "NoAutoUpdate"), 0);
        values.dwords.insert((POLICY_KEY, "DeferQualityUpdates"), 1);
        values.dwords.insert((POLICY_KEY, "DeferQualityUpdatesPeriodInDays"), 14);
        values.dwords.insert((POLICY_KEY, "PauseFeatureUpdates"), 1);
        values.dwords.insert((POLICY_KEY, "TargetReleaseVersion"), 1);
        values.strings.insert((POLICY_KEY, "TargetReleaseVersionInfo"), "24H2".to_string());

        let report = build(&values, None, now());

        assert_eq!(report.wsus_server.as_deref(), Some("http://wsus.example.com:8530"));
        assert_eq!(report.use_wsus_server, Some(true));
        assert_eq!(report.no_auto_update, Some(false));
        assert_eq!(report.defer_quality_updates, Some(true));
        assert_eq!(report.defer_quality_updates_days, Some(14));
        assert_eq!(report.pause_feature_updates, Some(true));
        assert_eq!(report.pause_quality_updates, None);
        assert_eq!(report.target_release_version.as_deref(), Some("24H2"));
    }

    #[test]
    fn missing_policy_keys_give_empty_fields_and_no_crash() {
        let report = build(&Fake::default(), None, now());

        assert_eq!(report, WindowsUpdateReport::default());
        // Nothing but an empty object goes on the wire, which the server reads as "no policy".
        assert_eq!(serde_json::to_string(&report).unwrap(), "{}");
    }

    #[test]
    fn a_target_release_name_with_the_switch_off_pins_nothing() {
        let mut values = Fake::default();
        values.dwords.insert((POLICY_KEY, "TargetReleaseVersion"), 0);
        values.strings.insert((POLICY_KEY, "TargetReleaseVersionInfo"), "23H2".to_string());

        assert_eq!(build(&values, None, now()).target_release_version, None);
    }

    #[test]
    fn a_blank_wsus_address_is_not_a_server() {
        let mut values = Fake::default();
        values.strings.insert((POLICY_KEY, "WUServer"), "  ".to_string());

        assert_eq!(build(&values, None, now()).wsus_server, None);
    }

    #[test]
    fn the_scan_carries_its_result_its_count_and_windows_own_last_detection() {
        let mut values = Fake::default();
        values.strings.insert((DETECT_KEY, "LastSuccessTime"), "2026-11-30 01:23:45".to_string());

        let report = build(&values, Some(Scan { result_code: 2, updates_found: 0 }), now());
        let json = serde_json::to_value(&report).unwrap();

        assert_eq!(json["scan"]["resultCode"], 2);
        assert_eq!(json["scan"]["updatesFound"], 0);
        assert_eq!(json["scan"]["lastDetectUtc"], "2026-11-30T01:23:45Z");
        assert!(json["scan"]["scannedAtUtc"].as_str().unwrap().ends_with('Z'));
    }

    #[test]
    fn a_failed_search_sends_no_scan_so_the_server_keeps_the_last_good_one() {
        assert_eq!(build(&Fake::default(), None, now()).scan, None);
    }

    #[test]
    fn a_garbled_last_detection_time_is_left_out() {
        let mut values = Fake::default();
        values.strings.insert((DETECT_KEY, "LastSuccessTime"), "yesterday".to_string());

        let report = build(&values, Some(Scan { result_code: 2, updates_found: 1 }), now());

        assert_eq!(report.scan.unwrap().last_detect_utc, None);
    }
}
