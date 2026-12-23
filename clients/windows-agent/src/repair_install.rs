//! The in-place repair install: Windows setup run over the installed Windows from Microsoft's own ISO, keeping apps,
//! files and settings, for a PC whose Windows Update cannot repair itself any more. Decided by Shane on 1 Dec 2026:
//! automatic, ending in the normal restart prompt like a cumulative update. The last rung after `os_update`'s own
//! repairs (DISM, and the component-store ladder where it is merged).
//!
//! **When.** An install that fails on broken servicing (`is_servicing_broken`) is noted with the time this boot
//! started. A failure noted in two different boots makes a repair install wanted: one that a restart cleared never
//! gets this far, and a repair install costs an hour or two and a restart.
//!
//! **What it runs.** The ISO comes from Kintsugi (WindowsRepairMediaController.cs), one per language, which an
//! administrator added from Microsoft's download page. Each medium carries this server's signature over its SHA-256,
//! build and language (`canonical_text`), checked against the key pinned at enrolment before a byte is downloaded,
//! and the ISO is used only if it hashes to that SHA-256. On the mounted ISO, `setup.exe` must carry a valid
//! Microsoft signature, and the install image's build must be this PC's build or newer and its language this PC's.
//! A medium that was tried and did not take is never tried again (`State::tried`); a newer one is. Until then every
//! report says it did not take and why (`State::tried_because`; for a rollback, read from setup's own logs).
//!
//! **How.** On a worker thread of its own, since a download is gigabytes and setup takes most of an hour: the service
//! thread checks in and drains the queue meanwhile. Setup starts only on mains power, with `/noreboot`, so nothing
//! restarts underneath anyone: once setup has staged the repair, `reboot_pending` (via `awaiting_restart`) says a restart
//! is needed and the restart prompts take it from there. Windows updates and self-update wait while setup runs or is
//! staged. After the restart `InstallDate` tells whether it took: an in-place install resets it.
//!
//! **Setup runs from a copy, never from the mounted ISO (IP-1154).** The first rollback's setup logged "The TPM reseal
//! failed, the error code is 0x80310030" (FVE_E_BOOTABLE_CDDVD: BitLocker saw bootable DVD media, which was this ISO,
//! mounted for the whole run). So the checks run on the mounted ISO, its contents are copied to `setup-media`, the ISO is
//! dismounted, and setup.exe's signature is checked again on the copy before it runs. After setup, its own logs are read
//! for that reseal line and for drivers it could not copy into the new Windows ([`after_setup`]); a reseal failure
//! suspends BitLocker for two restarts (decided 11 Dec 2026), and both go in the stage note and any rollback reason. Only
//! lines stamped from the run's start on are read ([`lines_since`]), since those logs outlive a run. Once the restart has
//! settled the outcome, BitLocker goes back on if this run suspended it and it is still off ([`bitlocker_after_restart`]).
//! A copy or dismount that fails [`MAX_COPY_FAILURES`] times in a row stops the hourly retries. **The copy stays until the
//! restart has settled the outcome** (`remove_media`): setup's SafeOS step applies the image from `setup-media` after the
//! restart, and the HP rolled back with 0x8007000D-0x2000C when the agent had deleted it at staging (18 Dec 2026).
//!
//! **The same install, as an upgrade (IP-1125).** `feature_repair` asks for one with [`request_upgrade`] for a PC on a
//! build Microsoft no longer services whose Windows Update will not offer the target release. Everything above is the
//! same (signed media, a Microsoft-signed setup, mains power, `/noreboot`, the restart policy, `InstallDate`, `tried`);
//! the differences are the medium (newer than this PC's build, never newer than the patching policy's
//! `windowsTargetRelease`: [`Gate::cap`]), that it waits in maintenance mode and never runs on Windows Server, and that
//! what becomes of it goes to `feature_repair`'s report and, on failure, to Failed Updates through `feature_update`
//! ([`take_upgrade_failure`]), never ahead of an unrelated update failure. **The cap applies to repair installs too**: no
//! ISO newer than the target or this PC's own build, whichever is newer, is ever used.

use std::fs;
use std::io::{Read, Seek, SeekFrom};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, Ordering};

use anyhow::{Context, Result};
use serde::{Deserialize, Serialize};
use sha2::{Digest, Sha256};

use crate::config::{self, Config};
use crate::identity::AgentIdentity;

/// Free space setup needs on the system drive beyond the ISO and the copy it runs from: its working copy (`$WINDOWS.~BT`)
/// and `Windows.old`.
const SETUP_HEADROOM_BYTES: u64 = 25 * 1024 * 1024 * 1024;

/// Free space needed before a go at setup, with `have` bytes of an ISO of `size` already downloaded: the rest of the
/// download, the copy of the ISO's contents setup runs from (`setup-media`, about the ISO's size), and setup's headroom.
/// The copy counts even when the ISO is already here.
fn space_needed(size: u64, have: u64) -> u64 {
    size.saturating_sub(have) + size + SETUP_HEADROOM_BYTES
}

/// How long setup may run before this agent stops waiting for it. Setup carries on by itself; a later tick finds it
/// still running (`SetupHost`) or finished.
const SETUP_BUDGET: std::time::Duration = std::time::Duration::from_secs(4 * 60 * 60);

/// Failed copies or dismounts in a row (the script's exit 3) before the hourly retries stop. A copy that fails every time,
/// say because a security agent blocks a file on the ISO, would otherwise copy gigabytes every hour for good.
const MAX_COPY_FAILURES: u32 = 3;

/// Two boot times closer than this are the same boot. `boot_epoch` is now minus uptime, read to the second at
/// different moments, so two readings of one boot differ by a second or two.
const SAME_BOOT_SECONDS: u64 = 300;

/// Whether the worker thread is running. A service restart starts with none, which is how a `Running` stage left by
/// an interrupted service is recognised.
static WORKER: AtomicBool = AtomicBool::new(false);

#[derive(Debug, Default, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
struct State {
    /// When each boot started (epoch seconds) in which an install failed on broken servicing, newest last, at most three.
    #[serde(default)]
    broken_in_boots: Vec<u64>,
    #[serde(default)]
    stage: Stage,
    /// SHA-256 of each medium a repair install was tried with and did not take.
    #[serde(default)]
    tried: Vec<String>,
    /// When the last medium was pushed onto `tried`, epoch seconds ([`State::mark_tried`]). A state saved by an older agent has
    /// none: [`State::load`] stamps it with the time of its first load, so [`UNEXPLAINED_RETRY_SECS`] starts then.
    #[serde(default)]
    tried_at: Option<u64>,
    /// SHA-256 of each medium given its one retry ([`State::give_back_unexplained`]), or that must never get one (an upgrade
    /// that did not take: its reason is in `upgrade_failure`, so `tried_because` cannot say it was explained).
    #[serde(default)]
    retried: Vec<String>,
    /// Why the last medium tried did not take. Said again while only tried media are on offer (`nothing_to_try`), which
    /// used to report "no Windows ISO" and hide a rollback behind it.
    #[serde(default)]
    tried_because: Option<String>,
    /// What to tell an administrator: it leads the next Windows update failure this host reports.
    #[serde(default)]
    note: Option<String>,
    /// Whether the install under way repairs this PC's Windows or upgrades it (`request_upgrade`).
    #[serde(default)]
    purpose: Purpose,
    /// Where an upgrade stands, in words, for the log. An upgrade never writes `note`, which leads unrelated failures.
    #[serde(default)]
    upgrade_note: Option<String>,
    /// An upgrade that failed or rolled back, waiting for `feature_update` to report it (`take_upgrade_failure`).
    #[serde(default)]
    upgrade_failure: Option<String>,
    /// What setup's logs said when it staged the last run ([`after_setup`]), kept for that run's rollback reason: the
    /// logs setup copies after a rollback may not hold the lines it wrote before the restart. Emptied when a run starts.
    #[serde(default)]
    suspects: Suspects,
    /// When the last run started, in local time as setup stamps its log lines ("2026-12-11 09:30:00"). Only lines from then
    /// on are read ([`lines_since`]): the Panther logs outlive a run, and an earlier run's reseal failure must neither
    /// suspend BitLocker nor be named as this run's. None in a state saved before it was kept: then every line is read.
    #[serde(default)]
    setup_started_at: Option<String>,
    /// Whether the one retry for a CSBoot.sys rollback has been given ([`State::give_back_csboot_rollback`], IP-1154). Stays true:
    /// a second CSBoot rollback is final.
    #[serde(default)]
    boot_driver_rule_retry: bool,
    /// Whether the one retry for a rollback with a setup result code and no driver named has been given
    /// ([`State::give_back_setup_code_once`], IP-1334). Stays true: a second such rollback is final.
    #[serde(default)]
    setup_code_retry: bool,
    /// Goes in a row whose copy or dismount failed (the script's exit 3); [`MAX_COPY_FAILURES`] of them stop the retries.
    #[serde(default)]
    copy_failures: u32,
    /// How the last repair install ended, for the server (`report`, IP-1342): the CrowdStrike repair route waits on it before it
    /// puts Falcon back. Only a repair's, never an upgrade's.
    #[serde(default)]
    settled: Option<Settled>,
    /// When the last repair install was asked for ([`request`]), epoch seconds: a "gave up" is recorded once per request.
    #[serde(default)]
    requested_at: Option<u64>,
}

/// How a repair install ended.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
enum SettledKind {
    /// A restart after setup showed Windows was reinstalled over itself (`InstallDate` moved).
    Repaired,
    /// It will not run (every medium on offer was tried, setup refused, copying failed) or Windows rolled it back.
    GaveUp,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
struct Settled {
    kind: SettledKind,
    at: u64,
}

/// The two lines in setup's logs that stood out in the first rollback (IP-1133, 3 Dec 2026), as one run found them.
#[derive(Debug, Default, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
struct Suspects {
    /// The code in "The TPM reseal failed, the error code is 0x80310030": BitLocker could not seal its key to the boot
    /// path setup made. Empty when the line gave no readable code.
    #[serde(default)]
    reseal_failed: Option<String>,
    /// Drivers setup could not copy into the new Windows (`uncopied_drivers`): CrowdStrike\CSBoot.sys on that PC.
    #[serde(default)]
    uncopied: Vec<String>,
    /// What this agent did about BitLocker because the reseal failed, in words ([`after_setup`]).
    #[serde(default)]
    bitlocker: Option<String>,
    /// What the script's boot-driver step did in the new Windows (`boot-drivers.json`, [`read_boot_drivers`]): only the
    /// `copied` and `failed` entries are kept, since `present` and `skipped` need no words.
    #[serde(default)]
    boot_drivers: Vec<BootDriver>,
}

/// One entry of `setup-logs\boot-drivers.json`, written by [`setup_script`]'s boot-driver step (IP-1154).
#[derive(Debug, Default, Clone, PartialEq, Eq, Serialize, Deserialize)]
struct BootDriver {
    /// Relative to the Windows folder, e.g. `System32\drivers\CrowdStrike\CSBoot.sys`.
    #[serde(default)]
    file: String,
    /// `copied`, `present`, `skipped` or `failed`.
    #[serde(default)]
    result: String,
    #[serde(default)]
    reason: Option<String>,
}

impl BootDriver {
    /// The path as the notes name it: without the leading `System32\drivers\`.
    fn short_name(&self) -> &str {
        let lower = self.file.to_ascii_lowercase();
        if lower.starts_with(r"system32\drivers\") { &self.file[r"system32\drivers\".len()..] } else { &self.file }
    }
}

impl Suspects {
    /// "copied CrowdStrike\CSBoot.sys into the new Windows", one per driver the boot-driver step copied.
    fn boot_copied_words(&self) -> Vec<String> {
        self.boot_drivers.iter().filter(|d| d.result == "copied").map(|d| format!("copied {} into the new Windows", d.short_name())).collect()
    }

    /// "CrowdStrike\CSBoot.sys missing from the new Windows", one per driver the step could not put there.
    fn boot_failed_words(&self) -> Vec<String> {
        self.boot_drivers.iter().filter(|d| d.result == "failed").map(|d| format!("{} missing from the new Windows", d.short_name())).collect()
    }

    /// "TPM reseal failed 0x80310030 (BitLocker suspended for two restarts)", when it did.
    fn reseal_words(&self) -> Option<String> {
        let code = self.reseal_failed.as_deref()?;
        let mut words = format!("TPM reseal failed {code}").trim_end().to_string();
        if let Some(bitlocker) = &self.bitlocker {
            words.push_str(&format!(" ({bitlocker})"));
        }
        Some(words)
    }

    /// Everything found, for the stage note and the log; None for a clean log.
    fn words(&self) -> Option<String> {
        let parts: Vec<String> = self
            .reseal_words()
            .into_iter()
            .chain(self.uncopied.iter().map(|d| format!("{d} not copied")))
            .chain(self.boot_copied_words())
            .chain(self.boot_failed_words())
            .collect();
        (!parts.is_empty()).then(|| parts.join(", "))
    }
}

#[derive(Debug, Default, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
enum Purpose {
    #[default]
    Repair,
    Upgrade,
}

/// What [`tick`] needs from the patching policy and the check-in answer.
#[derive(Debug, Clone, Copy, Default)]
pub struct Gate<'a> {
    /// The patching policy's `windowsTargetRelease`, blank or absent for none.
    pub target_release: Option<&'a str>,
    pub in_maintenance: bool,
    pub is_server: bool,
}

impl Gate<'_> {
    /// The newest build an ISO may install on a PC on `build`. With no target, any (a repair install, as before; an
    /// upgrade is never started without one). With a target, the target's build or this PC's own, whichever is newer, so
    /// a PC already past the target can still be repaired at its own build and is never moved further. A target whose
    /// build this agent does not know caps at this PC's own build.
    fn cap(&self, build: u32) -> Option<u32> {
        let target = self.target_release.map(str::trim).filter(|t| !t.is_empty())?;
        let target_build = crate::feature_update::parse_release(target).and_then(crate::feature_repair::release_build);
        Some(target_build.map_or(build, |target_build| target_build.max(build)))
    }

    /// Why an upgrade must not start now, if it must not.
    fn holds_upgrade(&self) -> Option<&'static str> {
        if self.is_server {
            Some("this is a Windows Server, which is upgraded by its owner")
        } else if self.in_maintenance {
            Some("this host is in maintenance mode")
        } else if self.target_release.is_none_or(|t| t.trim().is_empty()) {
            Some("the patching policy names no target release")
        } else {
            None
        }
    }
}

/// Whether a wanted upgrade may leave Wanted now.
#[derive(Debug, PartialEq, Eq)]
enum UpgradeGo {
    Proceed,
    /// Not now, for this reason; it stays Wanted.
    Wait(&'static str),
    /// Not at all: back to Idle, for this reason.
    CallOff(&'static str),
}

/// Where [`upgrade_may_leave_wanted`] is asked.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum Check {
    /// [`tick`], before a wanted upgrade leaves Wanted.
    Wanted,
    /// `prepare_and_run`, right before setup starts.
    BeforeSetup,
}

/// The check before an upgrade leaves Wanted, made by [`tick`] and again right before setup starts (the ISO's download
/// can take hours). Shane, 10 Dec 2026: no ISO upgrade on a PC with CrowdStrike Falcon, since the one ISO run so far rolled
/// back on its CSBoot.sys. `feature_repair` calls a wanted one off when it sees Falcon, but it runs after this each hour,
/// and Kintsugi's own security install can put Falcon on between the two, so this checks the hour's security agent
/// check itself. Present calls the upgrade off at either check, and only Absent lets it go on.
///
/// **Unknown waits in [`tick`] and calls off only right before setup.** After every service start the cache is empty
/// until the security agent check runs, which is after the install tick each hour (`service.rs`), so Unknown is the normal
/// answer there for one cycle. Calling the upgrade off then cost a non-Falcon PC `feature_repair`'s three-day backoff
/// after every reboot or agent self-update (the round-three review, 10 Dec 2026). Waiting keeps it Wanted for the next
/// hour, when the check has run. Right before setup, Unknown still calls it off, so the ISO never starts without an
/// Absent result.
fn upgrade_may_leave_wanted(gate: &Gate, falcon: crate::feature_repair::Falcon, check: Check) -> UpgradeGo {
    use crate::feature_repair::Falcon;
    const UNKNOWN: &str = "the security agent check could not say whether CrowdStrike Falcon is present";
    match (falcon, check) {
        (Falcon::Present, _) => return UpgradeGo::CallOff(crate::feature_repair::FALCON_ISO_SKIP),
        (Falcon::Unknown, Check::Wanted) => return UpgradeGo::Wait(UNKNOWN),
        (Falcon::Unknown, Check::BeforeSetup) => return UpgradeGo::CallOff(UNKNOWN),
        (Falcon::Absent, _) => {}
    }
    match gate.holds_upgrade() {
        Some(reason) => UpgradeGo::Wait(reason),
        None => UpgradeGo::Proceed,
    }
}

/// Falcon as the hour's security agent check last saw it, without running one (`security_agents::cached`).
fn falcon_now() -> crate::feature_repair::Falcon {
    crate::feature_repair::falcon_from(crate::security_agents::cached().as_deref())
}

#[derive(Debug, Default, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(tag = "kind", rename_all = "camelCase")]
enum Stage {
    #[default]
    Idle,
    /// Wanted, and waiting for media, space, power or the download.
    Wanted,
    /// Setup is running. `install_date_before` is `InstallDate` when it started.
    Running { sha256: String, started: u64, install_date_before: u64 },
    /// Setup staged the repair; a restart finishes it.
    Staged { sha256: String, started: u64, install_date_before: u64 },
}

/// The offer, as WindowsRepairMediaController.cs sends it (`AgentRepairMediaDto`).
#[derive(Debug, Clone, Deserialize)]
#[serde(rename_all = "camelCase")]
struct Offer {
    media: Vec<Medium>,
}

#[derive(Debug, Clone, PartialEq, Eq, Deserialize)]
#[serde(rename_all = "camelCase")]
struct Medium {
    file_name: String,
    sha256: String,
    size_bytes: u64,
    build: u32,
    language: String,
    signature: String,
}

/// The text a medium's signature covers, byte for byte `WindowsRepairMediaRules.CanonicalText` on the server; a test on
/// each side pins the same vector.
fn canonical_text(sha256: &str, build: u32, language: &str) -> String {
    format!("kintsugi-windows-media-v1\n{sha256}\n{build}\n{language}")
}

/// `WindowsRepairMediaRules.FileName`'s shape, checked before the name reaches a path or a URL.
fn is_media_file_name(name: &str) -> bool {
    let Some(rest) = name.strip_prefix("windows-").and_then(|r| r.strip_suffix(".iso")) else {
        return false;
    };
    let parts: Vec<&str> = rest.split('-').collect();
    matches!(parts.as_slice(), [build, lang, region, hash]
        if !build.is_empty() && build.bytes().all(|b| b.is_ascii_digit())
            && (2..=3).contains(&lang.len()) && lang.bytes().all(|b| b.is_ascii_lowercase())
            && region.len() == 2 && region.bytes().all(|b| b.is_ascii_uppercase())
            && hash.len() == 12 && hash.bytes().all(|b| b.is_ascii_hexdigit()))
}

/// Whether a failed install says Windows' servicing is broken rather than that one update failed: a damaged component
/// store (the codes `os_update` sends to DISM), the component-store ladder giving up (`NEEDS_REPAIR`), or every update
/// in the run coming back "not processed" (0x80240035), which one PC showed before and after a restart while DISM
/// itself crashed.
pub fn is_servicing_broken(failure: &str) -> bool {
    let lower = failure.to_ascii_lowercase();
    if failure.contains("NEEDS_REPAIR") || crate::os_update::DAMAGED_STORE_CODES.iter().any(|code| lower.contains(code)) {
        return true;
    }
    let results: Vec<&str> = lower.lines().filter(|line| line.contains(" result code ") && line.contains("0x")).collect();
    let failed: Vec<&&str> = results.iter().filter(|line| !line.contains("result code 2,") && !line.contains("result code 3,")).collect();
    !failed.is_empty() && failed.iter().all(|line| line.contains("0x80240035"))
}

impl State {
    fn load() -> State {
        let mut state: State = fs::read_to_string(config::repair_install_path())
            .ok()
            .and_then(|text| serde_json::from_str(&text).ok())
            .unwrap_or_default();
        // Saved only when something changed, so an ordinary read writes nothing.
        let unexplained = state.give_back_unexplained(now_epoch());
        let csboot = state.give_back_csboot_rollback();
        let setup_code = state.give_back_setup_code_once(now_epoch());
        if unexplained || csboot || setup_code {
            state.save();
        }
        state
    }

    /// Notes that a repair install with the medium `sha256` did not take: it is not tried again, until
    /// [`State::give_back_unexplained`] says otherwise.
    /// Records how a repair install ended. A "gave up" that is only the same still-waiting state said again is kept once per
    /// request, so its time stays the time it first gave up.
    fn settle(&mut self, kind: SettledKind) {
        if kind == SettledKind::GaveUp {
            if let Some(Settled { kind: SettledKind::GaveUp, at }) = self.settled {
                if at >= self.requested_at.unwrap_or(0) {
                    return;
                }
            }
        }
        self.settled = Some(Settled { kind, at: now_epoch() });
    }

    fn mark_tried(&mut self, sha256: String) {
        self.tried.push(sha256);
        self.tried_at = Some(now_epoch());
    }

    /// Setup refused this medium (`Outcome::Refused`): it is not tried again, and **never given back after a week**
    /// (IP-1210 review). A refusal's reason is setup's own ("setup exit code 0xC1900208", an ISO of the wrong build or
    /// language, a setup.exe not signed by Microsoft): it has a cause, but none of the phrases [`has_named_cause`] looks for,
    /// so without `retried` it would be judged unexplained and run again.
    fn refuse(&mut self, sha256: String, reason: String) {
        self.stage = Stage::Idle;
        self.mark_tried(sha256.clone());
        self.retried.push(sha256);
        self.note = Some(format!("an in-place repair install failed and is not tried again with the same ISO: {reason}"));
        self.tried_because = Some(reason);
        self.settle(SettledKind::GaveUp);
    }

    /// A repair install that did not take, with no cause found, is tried once more with the same ISO after
    /// [`UNEXPLAINED_RETRY_SECS`] (IP-1210). A cause Kintsugi could not name (setup interrupted, the PC lost power, nothing
    /// in the logs) is often not there next time, and without this the PC waits for a person to upload a newer ISO. Once
    /// only (`retried`): a second unexplained failure of the same ISO is a pattern. A named cause (`has_named_cause`: the
    /// Falcon CSBoot rollbacks) is never retried here; IP-1154 deals with those.
    ///
    /// Gives the last medium back by taking it off `tried`, so `choose` offers it again, and clears `tried_because`. A state
    /// with no `tried_at` (saved by an older agent) gets `now` and nothing is given back: its 7 days start now. True when the
    /// state changed and should be saved.
    fn give_back_unexplained(&mut self, now: u64) -> bool {
        let Some(last) = self.tried.last().cloned() else { return false };
        let Some(tried_at) = self.tried_at else {
            self.tried_at = Some(now);
            return true;
        };
        let explained = self.tried_because.as_deref().is_some_and(has_named_cause);
        if explained || self.retried.contains(&last) || now.saturating_sub(tried_at) < UNEXPLAINED_RETRY_SECS {
            return false;
        }
        crate::logging::info(&format!(
            "the in-place repair install did not take with its ISO {} days ago and no cause was found ({}); that ISO is tried once more",
            UNEXPLAINED_RETRY_SECS / 86_400,
            self.tried_because.as_deref().unwrap_or("no reason saved")
        ));
        self.tried.pop();
        self.retried.push(last);
        self.tried_because = None;
        // The note says it "is not tried again with the same ISO", which is no longer true until the retry has run.
        self.note = None;
        true
    }

    /// A repair install that rolled back on CrowdStrike's boot driver (`tried_because` names `CSBoot.sys`) is tried once more
    /// with the same ISO (IP-1154): this agent now copies a vendor folder's boot drivers into the new Windows
    /// (`BOOT_DRIVERS_PS`), which the agent that rolled back did not. Once only (`boot_driver_rule_retry`, which stays true):
    /// a second CSBoot rollback is final. Never for a medium setup refused (`retried` holds it), and `has_named_cause` keeps
    /// the unexplained give-back off these. Gives the last medium back by taking it off `tried` (and `retried`). True when
    /// the state changed and should be saved.
    fn give_back_csboot_rollback(&mut self) -> bool {
        if self.boot_driver_rule_retry {
            return false;
        }
        let Some(last) = self.tried.last().cloned() else { return false };
        let Some(because) = self.tried_because.as_deref() else { return false };
        // A refusal is on `retried` with setup's own reason, which has none of `has_named_cause`'s words; a rollback does,
        // even when the unexplained give-back already used its one retry on the same medium.
        let refused = self.retried.contains(&last) && !has_named_cause(because);
        // An upgrade's refusal or rollback pushes onto `tried` but never touches `tried_because`, which may belong to an older
        // medium: only a medium tried by a repair install is judged by it.
        if !because.to_ascii_lowercase().contains("csboot.sys") || refused || self.purpose != Purpose::Repair {
            return false;
        }
        crate::logging::info(&format!("the in-place repair install rolled back on CrowdStrike's boot driver ({because}); that ISO is tried once more"));
        self.tried.pop();
        self.retried.retain(|sha| *sha != last);
        self.tried_because = None;
        self.boot_driver_rule_retry = true;
        self.note = Some(
            "the in-place repair install is tried again with the same ISO: it rolled back on CrowdStrike's boot driver, which this agent now carries into the new Windows"
                .into(),
        );
        true
    }

    /// A repair install that rolled back with a setup result code (`0xC1900101-0x20017` and kin) and **no driver named** is tried
    /// once more with the same ISO after [`SETUP_CODE_RETRY_SECS`] (IP-1334). Four PCs rolled back that way and every second try
    /// with the same media worked; `has_named_cause` counts "setup result 0x" as a named cause, so neither the unexplained
    /// give-back (7 days, unnamed only) nor the CSBoot one ever retried it. Once only (`setup_code_retry`, which stays true):
    /// a second such rollback is final, and `rollback_note` says so. A rollback naming CSBoot.sys (or any driver setup could
    /// not copy or that is missing from the new Windows) keeps its own rule, and a refused medium (`retried` holds it, and its
    /// reason has no "setup result 0x") or an upgrade's is never given back. True when the state changed and should be saved.
    fn give_back_setup_code_once(&mut self, now: u64) -> bool {
        if self.setup_code_retry || self.purpose != Purpose::Repair {
            return false;
        }
        let Some(last) = self.tried.last().cloned() else { return false };
        let (Some(because), Some(tried_at)) = (self.tried_because.as_deref(), self.tried_at) else { return false };
        if !is_setup_code_rollback(because) || now.saturating_sub(tried_at) < SETUP_CODE_RETRY_SECS {
            return false;
        }
        crate::logging::info(&format!("the in-place repair install rolled back with a setup error and no driver named ({because}); that ISO is tried once more"));
        self.tried.pop();
        self.retried.retain(|sha| *sha != last);
        self.tried_because = None;
        self.setup_code_retry = true;
        self.note = Some("the in-place repair install is tried again with the same ISO: it rolled back with a setup error that named no driver, and the same media has worked on a second try".into());
        true
    }

    fn save(&self) {
        let path = config::repair_install_path();
        match serde_json::to_string_pretty(self) {
            Ok(text) => {
                if let Err(err) = fs::write(&path, text) {
                    crate::logging::warn(&format!("could not write {}: {err}", path.display()));
                }
            }
            Err(err) => crate::logging::warn(&format!("could not save the repair install state: {err}")),
        }
    }

    /// Notes a failed install in the boot that started at `boot`. True when anything changed.
    fn record_failure(&mut self, failure: &str, boot: u64) -> bool {
        if !is_servicing_broken(failure) {
            return false;
        }
        if self.broken_in_boots.iter().any(|seen| seen.abs_diff(boot) < SAME_BOOT_SECONDS) {
            return false;
        }
        self.broken_in_boots.push(boot);
        let keep_from = self.broken_in_boots.len().saturating_sub(3);
        self.broken_in_boots = self.broken_in_boots.split_off(keep_from);
        if self.stage == Stage::Idle && self.broken_in_boots.len() >= 2 {
            self.stage = Stage::Wanted;
            self.purpose = Purpose::Repair;
            self.note = Some(match &self.tried_because {
                // After one did not take, that is the news, and this failure's report goes out before `tick` looks for
                // an untried ISO. "...is scheduled" here filed it as "Kintsugi is reinstalling Windows over itself".
                Some(because) => format!(
                    "an in-place repair install was tried and did not take ({because}); Windows Update still fails on broken \
                     servicing, so another is wanted with an ISO this PC has not tried"
                ),
                None => "Windows Update failed on broken servicing before and after a restart, so an in-place repair install is scheduled".into(),
            });
        }
        true
    }

    /// Calls off an upgrade that is still only wanted, for `reason`. True when it did.
    fn call_off_upgrade(&mut self, reason: &str) -> bool {
        if self.stage != Stage::Wanted || self.purpose != Purpose::Upgrade {
            return false;
        }
        self.stage = Stage::Idle;
        self.purpose = Purpose::Repair;
        self.upgrade_note = Some(format!("the in-place upgrade from Kintsugi's Windows ISO was called off: {reason}"));
        true
    }

    /// Counts a go whose copy or dismount failed (`failed`), or starts the count again for one that got past them or never
    /// reached them. True when that makes [`MAX_COPY_FAILURES`] in a row: stop retrying.
    fn count_copy(&mut self, failed: bool) -> bool {
        self.copy_failures = if failed { self.copy_failures + 1 } else { 0 };
        self.copy_failures >= MAX_COPY_FAILURES
    }

    /// What a Windows update install has to wait for, if anything.
    fn blocks_updates(&self) -> Option<&'static str> {
        match self.stage {
            Stage::Running { .. } => Some("an in-place repair install of Windows is running; Windows updates wait for it"),
            Stage::Staged { .. } => Some("an in-place repair install of Windows is waiting for a restart; Windows updates wait for it"),
            _ => None,
        }
    }
}

/// Picks the medium for a PC in `language`: its own language, a build from `min` up to `cap`, not tried before, newest
/// first. A repair takes `min` as this PC's build; an upgrade takes the build after it.
fn choose<'a>(media: &'a [Medium], language: &str, min: u32, cap: Option<u32>, tried: &[String]) -> Option<&'a Medium> {
    media
        .iter()
        .filter(|m| m.language.eq_ignore_ascii_case(language) && m.build >= min && cap.is_none_or(|cap| m.build <= cap) && !tried.contains(&m.sha256))
        .max_by_key(|m| m.build)
}

/// Why `choose` found nothing: no ISO in this PC's language at its build or newer, or only ones already tried here. The
/// second leads with the marker OperatingSystemUpdateFailure.cs reads as "Windows could not repair itself" and says why
/// the last one did not take, rather than "no Windows ISO", which sent an administrator to add an ISO already there.
fn nothing_to_try(media: &[Medium], language: &str, build: u32, cap: Option<u32>, because: impl FnOnce() -> Option<String>) -> Outcome {
    let builds: Vec<String> = media
        .iter()
        .filter(|m| m.language.eq_ignore_ascii_case(language) && m.build >= build && cap.is_none_or(|cap| m.build <= cap))
        .map(|m| m.build.to_string())
        .collect();
    if builds.is_empty() {
        let range = match cap {
            Some(cap) => format!("from build {build} up to {cap}"),
            None => format!("at build {build} or newer"),
        };
        return Outcome::Waiting(format!("Kintsugi has no Windows ISO for {language} {range} yet (Clients screen, Windows repair media)"));
    }
    let because = because().map(|b| format!(": {b}")).unwrap_or_default();
    Outcome::Spent(format!(
        "an in-place repair install was tried and did not take with Kintsugi's Windows ISO for {language} at build {}{because}. \
         It is not tried again with that ISO; a newer one on the Clients screen is",
        builds.join(", ")
    ))
}

/// What `tick` saves as the reason when setup's logs give none: setup may not have copied them yet in the first minutes
/// after the restart that rolled it back, so `reason_to_give` reads them again rather than keep this.
const ROLLED_BACK: &str = "Windows rolled it back";

/// How long an ISO whose repair install did not take, with no cause found, waits before its one retry (IP-1210). A week: long
/// enough for what interrupted it (a power cut, a sleeping laptop, a person's restart) to be gone and for a newer ISO to
/// arrive first, short enough that a PC does not wait on a person for ever.
const UNEXPLAINED_RETRY_SECS: u64 = 7 * 24 * 60 * 60;

/// How long a repair install that rolled back with a setup result code waits for its one retry (IP-1334). A day: setup's
/// leftovers and a pending restart are gone by then, and nobody has to act.
const SETUP_CODE_RETRY_SECS: u64 = 24 * 60 * 60;

/// Whether a saved rollback reason is a setup result code with no driver named: the one case `give_back_setup_code_once`
/// retries. A CSBoot.sys rollback has its own rule, and so has any driver setup could not copy or left out of the new Windows.
fn is_setup_code_rollback(because: &str) -> bool {
    let lower = because.to_ascii_lowercase();
    lower.contains("setup result 0x") && !["csboot.sys", "could not copy", "missing from the new windows"].iter().any(|driver| lower.contains(driver))
}

/// What to tell an administrator when a repair install did not take. A second rollback with a setup code and no driver
/// named (the one retry, `setup_code_retry`, already given) says plainly that it rolled back twice and needs a person.
fn rollback_note(because: &str, setup_code_retry_given: bool) -> String {
    if setup_code_retry_given && is_setup_code_rollback(because) {
        format!("an in-place repair install rolled back twice ({because}); it is not tried again and this PC needs a person: replace or reimage it")
    } else {
        format!("an in-place repair install was tried and did not take ({because}); it is not tried again with the same ISO")
    }
}

/// Whether a saved rollback reason names a cause: a setup result code, a file setup could not copy, or a driver left out of
/// the new Windows. The words are the ones [`rollback_reason`] and `boot_failed_words` write. A refusal by setup
/// (`Outcome::Refused`) is not judged here: [`State::refuse`] puts it on `retried`. Anything else (the bare `ROLLED_BACK`, a
/// reason that is only the logs' folder) is unexplained.
fn has_named_cause(because: &str) -> bool {
    ["setup result 0x", "could not copy", "missing from the new Windows", "cannot repair this PC"].iter().any(|cause| because.contains(cause))
}

/// The reason to give while only tried media are left: the saved one, unless it is the bare `ROLLED_BACK` or there is
/// none (a state saved before `tried_because` existed). Then setup's logs are read again (`read_logs`).
fn reason_to_give(saved: Option<String>, read_logs: impl FnOnce() -> Option<String>) -> Option<String> {
    match saved {
        Some(reason) if reason != ROLLED_BACK => Some(reason),
        saved => read_logs().or(saved),
    }
}

/// How much of the end of a setup log is read. Setup's own log ran to 190 MB on the first PC to roll back, and what went
/// wrong is at its end: there the failed copy was 80 seconds before the last line. A failure further back is not named.
const LOG_TAIL_BYTES: u64 = 32 << 20;

/// What setup's logs (copied to `logs` by `/copylogs`) say about a rollback: setup's result, whether the TPM reseal failed,
/// and any driver it could not copy into the new Windows. On the first PC to roll back (4 Dec 2026, 0xC1900101-0x20017)
/// that was the reseal (0x80310030) and CrowdStrike Falcon's CSBoot.sys; which of them stopped the new Windows booting is
/// not known (IP-1133). `staged` is what the same run's logs said before the restart ([`after_setup`]), used where the
/// copied logs no longer say it. None when there is no rollback log. Only lines from `since`, the run's start, are read
/// ([`lines_since`]).
fn rollback_reason(logs: &Path, staged: &Suspects, since: Option<&str>) -> Option<String> {
    let mut reason = "Windows rolled it back after the restart".to_string();
    if let Some(code) = setup_result(&lines_since(&log_tail(&logs.join(r"Rollback\setupact.log"))?, since)) {
        reason.push_str(&format!(", setup result {code}"));
    }
    let mut found = suspects_in(&lines_since(&panther_logs(&logs.join("Panther")), since));
    found.reseal_failed = found.reseal_failed.or_else(|| staged.reseal_failed.clone());
    found.bitlocker = staged.bitlocker.clone();
    if found.uncopied.is_empty() {
        found.uncopied = staged.uncopied.clone();
    }
    // What the boot-driver step did: this run's own words from before the restart, else its file in the saved logs.
    found.boot_drivers = if staged.boot_drivers.is_empty() { read_boot_drivers(&logs.join("boot-drivers.json")) } else { staged.boot_drivers.clone() };
    if let Some(reseal) = found.reseal_words() {
        reason.push_str(&format!(", {reseal}"));
    }
    if !found.uncopied.is_empty() {
        reason.push_str(&format!(", and setup could not copy {} into the new Windows", found.uncopied.join(", ")));
    }
    for missing in found.boot_failed_words() {
        reason.push_str(&format!(", and {missing}"));
    }
    reason.push_str(&format!(" (setup's logs: {})", logs.display()));
    Some(reason)
}

/// The most entries of `boot-drivers.json` that are kept: a PC has a few dozen boot-start drivers at most.
const MAX_BOOT_DRIVERS: usize = 200;

/// Reads `boot-drivers.json`, written by the script's boot-driver step, keeping the `copied` and `failed` entries. A
/// file that is not there or does not parse gives none: the step is an addition to setup, never a reason to stop. The
/// script writes a JSON array (an empty one when there is no NewOS), and PowerShell 5.1 may add a byte order mark.
fn read_boot_drivers(path: &Path) -> Vec<BootDriver> {
    let Ok(text) = fs::read_to_string(path) else {
        return Vec::new();
    };
    let text = text.trim_start_matches('\u{feff}').trim();
    let all: Vec<BootDriver> = serde_json::from_str(text).or_else(|_| serde_json::from_str::<BootDriver>(text).map(|one| vec![one])).unwrap_or_default();
    all.into_iter().filter(|d| d.result == "copied" || d.result == "failed").take(MAX_BOOT_DRIVERS).collect()
}

/// The ends of setup's two Panther logs in `panther`, error log first. Empty for logs that are not there.
fn panther_logs(panther: &Path) -> String {
    ["setuperr.log", "setupact.log"].iter().filter_map(|name| log_tail(&panther.join(name))).collect::<Vec<_>>().join("\n")
}

/// The lines of a setup log stamped at or after `since`, the run's start in local time, which is how setup stamps them
/// ("2026-12-03 14:39:26, Error ..."). The Panther logs outlive a run: the first rollback's reseal line was still in the
/// live folder five days later (IP-1133), and Windows Update's own upgrade attempts write there too. A line with no stamp
/// of its own is dropped. With no `since` (a run started before it was kept), every line.
/// shortcut: when daylight saving ends, local times repeat for an hour, so a run started in the hour before the change
/// drops what it writes in the hour after; move to the run's UTC start if setup's logs ever carry an offset.
fn lines_since(log: &str, since: Option<&str>) -> String {
    let Some(since) = since else {
        return log.to_string();
    };
    let stamped = |stamp: &str| {
        stamp.bytes().enumerate().all(|(i, b)| match i {
            4 | 7 => b == b'-',
            10 => b == b' ',
            13 | 16 => b == b':',
            _ => b.is_ascii_digit(),
        })
    };
    log.lines().filter(|line| line.get(..19).is_some_and(|stamp| stamped(stamp) && stamp >= since)).collect::<Vec<_>>().join("\n")
}

/// The device's clock now, as setup stamps its log lines: "2026-12-11 09:30:00".
fn local_stamp_now() -> String {
    use windows_sys::Win32::Foundation::SYSTEMTIME;
    use windows_sys::Win32::System::SystemInformation::GetLocalTime;

    // SAFETY: an all-zero SYSTEMTIME is a valid value, and the call fills it in.
    let mut t: SYSTEMTIME = unsafe { std::mem::zeroed() };
    unsafe { GetLocalTime(&mut t) };
    format!("{:04}-{:02}-{:02} {:02}:{:02}:{:02}", t.wYear, t.wMonth, t.wDay, t.wHour, t.wMinute, t.wSecond)
}

/// Where setup keeps its logs while it runs and after it stages a repair: `$WINDOWS.~BT\Sources\Panther` on the system
/// drive. `/copylogs` copies them to `setup-logs` only when setup fails.
fn live_panther_dir() -> PathBuf {
    let drive = std::env::var("SystemDrive").ok().filter(|d| !d.trim().is_empty()).unwrap_or_else(|| "C:".into());
    PathBuf::from(format!(r"{drive}\$WINDOWS.~BT\Sources\Panther"))
}

/// The two suspects in setup's logs: the last "The TPM reseal failed, the error code is 0x80310030 and output flag is
/// 0x0" line, and the drivers whose copy into the new Windows failed (the `pSPCopyFile` lines that follow
/// `SPValidateMigratedServices`).
fn suspects_in(log: &str) -> Suspects {
    let reseal_failed = log.lines().rev().find(|line| line.contains("TPM reseal failed")).map(|line| {
        line.split_once("error code is ")
            .and_then(|(_, rest)| rest.split(|c: char| c.is_whitespace() || c == ',').next())
            .filter(|code| is_hex_code(code))
            .unwrap_or_default()
            .to_string()
    });
    Suspects { reseal_failed, uncopied: uncopied_drivers(log), bitlocker: None, boot_drivers: Vec::new() }
}

/// After setup staged the repair (exit 0 or 3): what its logs say, and, only when they say the TPM reseal failed,
/// BitLocker suspended on the system drive for two restarts (decided 11 Dec 2026, to get these PCs up to date). That is
/// NinjaOne's recipe, the one in-place setup that completed on this fleet. Never before setup and never on a clean log,
/// so a PC whose reseal worked keeps BitLocker on throughout. The drive is unprotected from here until the restart,
/// which can be days under `/noreboot`; Windows turns protection back on by itself after the two restarts. `suspend`
/// says whether it suspended (false: protection was not on); a failure is said and the repair goes on as before. Only lines
/// from `since`, this run's start, are read ([`lines_since`]), so an earlier run's reseal failure suspends nothing.
fn after_setup(log: &str, since: Option<&str>, suspend: impl FnOnce() -> Result<bool>) -> Suspects {
    let mut suspects = suspects_in(&lines_since(log, since));
    if suspects.reseal_failed.is_some() {
        suspects.bitlocker = Some(match suspend() {
            Ok(true) => BITLOCKER_SUSPENDED.into(),
            Ok(false) => "BitLocker was not on".into(),
            Err(err) => {
                crate::logging::warn(&format!("setup could not reseal BitLocker and suspending it failed: {err:#}"));
                "BitLocker could not be suspended".into()
            }
        });
    }
    suspects
}

/// The suspend pass, run as a file ([`suspend_bitlocker`]). Prints `SUSPENDED` or `NOT-ON` only on its success paths and
/// re-reads the protection it changed, since under `-File` the exit code is 0 unless the script throws or exits.
const SUSPEND_BITLOCKER_SCRIPT: &str = r#"$ErrorActionPreference = 'Stop'
if (-not (Get-Command Suspend-BitLocker -ErrorAction SilentlyContinue)) { 'NOT-ON'; exit 0 }
if ((Get-BitLockerVolume -MountPoint $env:SystemDrive).ProtectionStatus -ne 'On') { 'NOT-ON'; exit 0 }
Suspend-BitLocker -MountPoint $env:SystemDrive -RebootCount 2 | Out-Null
if ((Get-BitLockerVolume -MountPoint $env:SystemDrive).ProtectionStatus -ne 'Off') { throw 'protection is still on after Suspend-BitLocker' }
'SUSPENDED'"#;

/// The resume pass, run as a file ([`resume_bitlocker`]); the same marker-line rule as [`SUSPEND_BITLOCKER_SCRIPT`].
const RESUME_BITLOCKER_SCRIPT: &str = r#"$ErrorActionPreference = 'Stop'
if (-not (Get-Command Get-BitLockerVolume -ErrorAction SilentlyContinue)) { 'NOTHING'; exit 0 }
$volume = Get-BitLockerVolume -MountPoint $env:SystemDrive
if ($volume.ProtectionStatus -ne 'Off' -or $volume.VolumeStatus -ne 'FullyEncrypted') { 'NOTHING'; exit 0 }
Resume-BitLocker -MountPoint $env:SystemDrive | Out-Null
if ((Get-BitLockerVolume -MountPoint $env:SystemDrive).ProtectionStatus -ne 'On') { throw 'protection is still off after Resume-BitLocker' }
'RESUMED'"#;

/// Reads a marker-line pass's result: a non-zero exit is an error carrying its output; on exit 0 a whole trimmed line
/// `yes` is `Ok(true)`, `no` is `Ok(false)`, and anything else is an error (a pass that printed nothing proves nothing).
fn marker_result(success: bool, stdout: &str, stderr: &str, yes: &str, no: &str) -> Result<bool> {
    let said = stdout.trim_start_matches('\u{feff}');
    if !success {
        anyhow::bail!("{} {}", said.trim(), stderr.trim());
    }
    let mut lines = said.lines().map(str::trim);
    if lines.clone().any(|line| line == yes) {
        Ok(true)
    } else if lines.any(|line| line == no) {
        Ok(false)
    } else {
        anyhow::bail!("no result line: {} {}", said.trim(), stderr.trim())
    }
}

/// What [`SUSPEND_BITLOCKER_SCRIPT`] said: true when it suspended protection, false when there was nothing to suspend.
fn suspend_result(success: bool, stdout: &str, stderr: &str) -> Result<bool> {
    marker_result(success, stdout, stderr, "SUSPENDED", "NOT-ON")
}

/// What [`RESUME_BITLOCKER_SCRIPT`] said: true when it turned protection back on, false when there was nothing to do.
fn resume_result(success: bool, stdout: &str, stderr: &str) -> Result<bool> {
    marker_result(success, stdout, stderr, "RESUMED", "NOTHING")
}

/// Suspends BitLocker on the system drive for two restarts ([`after_setup`]). False when there is nothing to suspend: no
/// BitLocker cmdlets (some Home editions) or protection not on. The same checks as `maker_bios`'s suspend. Runs from its
/// own file, never inline: Falcon blocks BitLocker cmdlets on the command line (Roman's review of #374).
fn suspend_bitlocker() -> Result<bool> {
    let output = crate::os_update::run_powershell_file_within(
        &config::repair_bitlocker_suspend_script_path(),
        SUSPEND_BITLOCKER_SCRIPT,
        std::time::Duration::from_secs(120),
    )?;
    suspend_result(output.status.success(), &String::from_utf8_lossy(&output.stdout), &String::from_utf8_lossy(&output.stderr))
}

/// What [`after_setup`] keeps in `Suspects::bitlocker` when it suspended BitLocker, which is how [`bitlocker_after_restart`]
/// knows this run did.
const BITLOCKER_SUSPENDED: &str = "BitLocker suspended for two restarts";

/// Once the restart has settled the outcome: BitLocker back on if this run suspended it and it is still off, as
/// `maker_bios::tick` does, since setup's own restarts need not be the two Windows counts. `resume` says whether it turned
/// protection back on (false: it was on already). Says so in the agent's log, and returns what it said.
fn bitlocker_after_restart(suspects: &Suspects, resume: impl FnOnce() -> Result<bool>) -> Option<String> {
    if suspects.bitlocker.as_deref() != Some(BITLOCKER_SUSPENDED) {
        return None;
    }
    match resume() {
        Ok(true) => {
            let said = "BitLocker, suspended for the in-place install, was still off after the restart, so it was turned back on";
            crate::logging::info(said);
            Some(said.into())
        }
        Ok(false) => None,
        Err(err) => {
            let said = format!("BitLocker, suspended for the in-place install, could not be turned back on after the restart: {err:#}");
            crate::logging::warn(&said);
            Some(said)
        }
    }
}

/// Turns BitLocker on the system drive back on if its protection is off: `maker_bios::tick`'s check. True when it did.
/// Runs from its own file, never inline, as [`suspend_bitlocker`].
fn resume_bitlocker() -> Result<bool> {
    let output = crate::os_update::run_powershell_file_within(
        &config::repair_bitlocker_resume_script_path(),
        RESUME_BITLOCKER_SCRIPT,
        std::time::Duration::from_secs(120),
    )?;
    resume_result(output.status.success(), &String::from_utf8_lossy(&output.stdout), &String::from_utf8_lossy(&output.stderr))
}

fn log_tail(path: &Path) -> Option<String> {
    let mut file = fs::File::open(path).ok()?;
    let length = file.metadata().ok()?.len();
    file.seek(SeekFrom::Start(length.saturating_sub(LOG_TAIL_BYTES))).ok()?;
    let mut bytes = Vec::new();
    file.read_to_end(&mut bytes).ok()?;
    Some(String::from_utf8_lossy(&bytes).into_owned())
}

/// Setup's result from the rollback log's "Reporting post reboot event -> [0xC1900101, 0x20017]", written the way
/// Microsoft's upgrade error codes are looked up: 0xC1900101-0x20017.
fn setup_result(log: &str) -> Option<String> {
    let line = log.lines().rev().find(|line| line.contains("Reporting post reboot event -> ["))?;
    let (code, extended) = line.split_once("-> [")?.1.split_once(']')?.0.split_once(',')?;
    let (code, extended) = (code.trim(), extended.trim());
    (is_hex_code(code) && is_hex_code(extended)).then(|| format!("{code}-{extended}"))
}

/// A code as setup writes it: 0x and one to eight hex digits.
fn is_hex_code(s: &str) -> bool {
    s.strip_prefix("0x").is_some_and(|h| (1..=8).contains(&h.len()) && h.bytes().all(|b| b.is_ascii_hexdigit()))
}

/// The drivers setup's log says it could not copy into the new Windows ("pSPCopyFile: Failed to open destination file
/// \\?\C:\$WINDOWS.~BT\NewOS\Windows\System32\drivers\CrowdStrike\CSBoot.sys. Error: 0x80070003"), named from `drivers\`
/// on, at most five.
fn uncopied_drivers(log: &str) -> Vec<String> {
    let mut drivers: Vec<String> = Vec::new();
    for line in log.lines().filter(|line| line.contains("Failed to open destination file")) {
        // ASCII lowercasing keeps every byte offset, so they index `line` too.
        let lower = line.to_ascii_lowercase();
        let (Some(start), Some(end)) = (lower.rfind(r"\drivers\"), lower.rfind(".sys")) else {
            continue;
        };
        let start = start + r"\drivers\".len();
        if end <= start {
            continue;
        }
        let name = &line[start..end + ".sys".len()];
        if !drivers.iter().any(|d| d.eq_ignore_ascii_case(name)) && drivers.len() < 5 {
            drivers.push(name.to_string());
        }
    }
    drivers
}

/// Called by `os_update::install` with a failure's text. Returns what to put ahead of it in the report, if anything.
pub fn note_failure(failure: &str) -> Option<String> {
    let mut state = State::load();
    if state.record_failure(failure, boot_epoch()) {
        state.save();
    }
    state.note
}

/// Asked for by an unstable-device investigation's repair ladder (`hardware_check`'s `repair-install`, the server's
/// `DeviceRepairLadder` step 3): a repair install is wanted now, rather than after broken servicing in two boots.
/// Everything after is as for any other: `tick` after the check-in finds media, waits for mains power, stages it, and
/// the restart prompts finish it. Refused, with the reason, while one is already under way.
pub fn request() -> std::result::Result<(), &'static str> {
    let mut state = State::load();
    match state.stage {
        Stage::Idle => {
            state.stage = Stage::Wanted;
            state.purpose = Purpose::Repair;
            state.requested_at = Some(now_epoch());
            state.note = Some("an unstable-device investigation asked for an in-place repair install".into());
            state.save();
            Ok(())
        }
        Stage::Wanted => Err("An in-place repair install is already scheduled."),
        Stage::Running { .. } => Err("An in-place repair install is already running."),
        Stage::Staged { .. } => Err("An in-place repair install is already waiting for a restart."),
    }
}

/// What the check-in tells the server about the repair install (`windowsUpdateState.repairInstall`, IP-1342): where it is and how
/// the last one ended. The server's CrowdStrike repair route waits for `outcome` before it puts Falcon back, rather than guessing
/// from a restart. Absent while nothing is under way and nothing has ever settled. Mirrors `RepairInstallReport` on the server.
#[derive(Debug, Clone, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Report {
    /// `idle`, `wanted`, `running` or `staged`.
    pub stage: &'static str,
    /// `repaired` or `gaveUp`; absent until a repair install has ended on this PC.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub outcome: Option<&'static str>,
    /// When it ended, RFC 3339 UTC.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub outcome_utc: Option<String>,
}

pub fn report() -> Option<Report> {
    report_of(&State::load())
}

fn report_of(state: &State) -> Option<Report> {
    let stage = match state.stage {
        Stage::Idle => "idle",
        Stage::Wanted => "wanted",
        Stage::Running { .. } => "running",
        Stage::Staged { .. } => "staged",
    };
    if stage == "idle" && state.settled.is_none() {
        return None;
    }
    let (outcome, outcome_utc) = match state.settled {
        Some(Settled { kind, at }) => (
            Some(match kind {
                SettledKind::Repaired => "repaired",
                SettledKind::GaveUp => "gaveUp",
            }),
            i64::try_from(at).ok().and_then(|at| time::OffsetDateTime::from_unix_timestamp(at).ok()).and_then(|t| t.format(&time::format_description::well_known::Rfc3339).ok()),
        ),
        None => (None, None),
    };
    Some(Report { stage, outcome, outcome_utc })
}

/// Asked for by `feature_repair` for a PC on a build Microsoft no longer services that Windows Update will not upgrade:
/// the same install from Kintsugi's ISO, as an upgrade to a build newer than this PC's and no newer than the target.
/// Refused while a repair install or another upgrade is under way.
pub fn request_upgrade() -> std::result::Result<(), &'static str> {
    let mut state = State::load();
    match state.stage {
        Stage::Idle => {
            state.stage = Stage::Wanted;
            state.purpose = Purpose::Upgrade;
            state.upgrade_note = Some("an in-place upgrade from Kintsugi's Windows ISO is scheduled".into());
            state.save();
            Ok(())
        }
        Stage::Wanted => Err("An in-place install from Kintsugi's ISO is already scheduled."),
        Stage::Running { .. } => Err("An in-place install from Kintsugi's ISO is already running."),
        Stage::Staged { .. } => Err("An in-place install from Kintsugi's ISO is already waiting for a restart."),
    }
}

/// Calls off an upgrade that is still only wanted: the PC reached the target, Windows Update offers the upgrade itself
/// now, or the target was cleared. One already running or staged is left to finish.
pub fn cancel_upgrade() {
    let mut state = State::load();
    if state.stage == Stage::Wanted && state.purpose == Purpose::Upgrade {
        state.stage = Stage::Idle;
        state.purpose = Purpose::Repair;
        state.upgrade_note = None;
        state.save();
        crate::logging::info("the in-place upgrade from Kintsugi's Windows ISO is no longer needed");
    }
}

/// An upgrade that failed or rolled back since the last call, for `feature_update` to report to Failed Updates.
pub fn take_upgrade_failure() -> Option<String> {
    let mut state = State::load();
    let failure = state.upgrade_failure.take()?;
    state.save();
    Some(failure)
}

/// Whether an install from the ISO, of either purpose, is wanted, running or staged.
pub fn under_way() -> bool {
    State::load().stage != Stage::Idle
}

/// Where an upgrade from the ISO stands, for `feature_repair`'s report: `scheduled`, `running` or `staged`; `None` when
/// none is under way.
pub fn upgrade_stage() -> Option<&'static str> {
    let state = State::load();
    if state.purpose != Purpose::Upgrade {
        return None;
    }
    match state.stage {
        Stage::Idle => None,
        Stage::Wanted => Some("scheduled"),
        Stage::Running { .. } => Some("running"),
        Stage::Staged { .. } => Some("staged"),
    }
}

/// Called by `os_update::install` after a successful install: the servicing is evidently not broken.
pub fn note_success() {
    let mut state = State::load();
    if state.stage == Stage::Idle && (!state.broken_in_boots.is_empty() || state.note.is_some() || state.tried_because.is_some()) {
        state.broken_in_boots.clear();
        state.note = None;
        state.tried_because = None;
        state.save();
    }
}

/// Why a Windows update install must not start now, if it must not: setup is running or staged.
pub fn blocks_updates() -> Option<&'static str> {
    State::load().blocks_updates()
}

/// Whether setup has staged a repair that only a restart finishes. Read by `os_update::reboot_pending`, which is what the
/// restart prompts and the tray's dialogs go by.
pub fn awaiting_restart() -> bool {
    matches!(State::load().stage, Stage::Staged { started, .. } if boot_epoch() <= started)
}

/// Whether a repair install is wanted, running or staged: anything but idle. The `bitlocker` baseline item does not turn
/// BitLocker on while one is, since setup moves the whole of Windows and its restart is not one to encrypt across.
pub fn pending() -> bool {
    !matches!(State::load().stage, Stage::Idle)
}

/// Whether a self-update must wait: restarting the service under setup would lose its result.
pub fn busy() -> bool {
    WORKER.load(Ordering::SeqCst) || matches!(State::load().stage, Stage::Running { .. })
}

/// Moves a repair install on: settles one a restart has finished, and starts the worker for one that is wanted. Run
/// after each hourly check-in; cheap when there is nothing to do.
///
/// True on the one tick whose restart settled a repair install as **REPAIRED** (`InstallDate` moved; an upgrade does not count):
/// `service::tick_repair_install` then installs the pending Windows updates at once (IP-1334).
pub fn tick(config: &Config, identity: Option<&AgentIdentity>, gate: Gate) -> bool {
    let mut repaired = false;
    tick_stage(config, identity, gate, &mut repaired);
    repaired
}

fn tick_stage(config: &Config, identity: Option<&AgentIdentity>, gate: Gate, repaired: &mut bool) {
    let mut state = State::load();
    match state.stage.clone() {
        Stage::Idle => {}
        Stage::Running { sha256, started, install_date_before } if !WORKER.load(Ordering::SeqCst) => {
            // Left by a service that stopped while setup ran. Setup outlives the PowerShell that started it.
            if setup_running() {
                return;
            }
            state.stage = Stage::Staged { sha256, started, install_date_before };
            state.save();
            // The install is staged, which is "safe to restart" on the update card, and the restart turns it into "finishing".
            crate::update_notice::finished(crate::update_notice::Kind::Repair, crate::update_notice::Phase::RestartNeeded);
        }
        Stage::Running { .. } => {}
        Stage::Staged { sha256, started, install_date_before } => {
            if boot_epoch() <= started {
                return;
            }
            let install_date = install_date().unwrap_or(0);
            let upgrade = state.purpose == Purpose::Upgrade;
            // The update card's last word on this install (IP-1278), once the restart has settled it.
            crate::update_notice::settle(
                crate::update_notice::Kind::Repair,
                if install_date > install_date_before { crate::update_notice::Phase::Completed } else { crate::update_notice::Phase::RolledBack },
            );
            if install_date > install_date_before {
                if upgrade {
                    crate::logging::info("the in-place upgrade from Kintsugi's Windows ISO finished");
                    state.upgrade_note = Some("the in-place upgrade from Kintsugi's Windows ISO finished".into());
                } else {
                    crate::logging::info("the in-place repair install finished: Windows was reinstalled over itself");
                    state.note = Some("an in-place repair install reinstalled Windows over itself; updates are being tried again".into());
                    *repaired = true;
                    state.broken_in_boots.clear();
                    state.tried_because = None;
                    state.settle(SettledKind::Repaired);
                }
            } else {
                let because = rollback_reason(&config::repair_media_dir().join("setup-logs"), &state.suspects, state.setup_started_at.as_deref())
                    .unwrap_or_else(|| ROLLED_BACK.into());
                state.mark_tried(sha256.clone());
                if upgrade {
                    // An upgrade's reason is in `upgrade_failure`, not `tried_because`, so it could not be judged unexplained.
                    state.retried.push(sha256);
                    crate::logging::warn(&format!("the in-place upgrade from Kintsugi's Windows ISO did not take: {because}"));
                    state.upgrade_failure = Some(format!("{UPGRADE_FAILURE_MARKER} ({because}); it is not tried again with the same ISO"));
                    state.upgrade_note = state.upgrade_failure.clone();
                } else {
                    crate::logging::warn(&format!("the in-place repair install did not take: {because}"));
                    state.note = Some(rollback_note(&because, state.setup_code_retry));
                    state.tried_because = Some(because);
                    state.settle(SettledKind::GaveUp);
                }
            }
            state.stage = Stage::Idle;
            state.purpose = Purpose::Repair;
            state.save();
            remove_media();
            bitlocker_after_restart(&state.suspects, resume_bitlocker);
        }
        Stage::Wanted => {
            if state.purpose == Purpose::Upgrade {
                match upgrade_may_leave_wanted(&gate, falcon_now(), Check::Wanted) {
                    UpgradeGo::Proceed => {}
                    UpgradeGo::Wait(reason) => {
                        crate::logging::info(&format!("the in-place upgrade from Kintsugi's Windows ISO waits: {reason}"));
                        return;
                    }
                    UpgradeGo::CallOff(reason) => {
                        if state.call_off_upgrade(reason) {
                            crate::logging::info(&format!("the in-place upgrade from Kintsugi's Windows ISO is called off: {reason}"));
                            state.save();
                        }
                        return;
                    }
                }
            }
            // Not while an update install (the repair ladder's too) runs: two installs of Windows must not overlap.
            // The stage stays Wanted, so the next tick tries again.
            if !may_start(update_install_busy()) {
                return;
            }
            let Some(identity) = identity.cloned() else {
                return;
            };
            if WORKER.swap(true, Ordering::SeqCst) {
                return;
            }
            let config = config.clone();
            let target_release = gate.target_release.map(str::to_string);
            std::thread::spawn(move || {
                let gate = Gate { target_release: target_release.as_deref(), ..Gate::default() };
                let result = prepare_and_run(&config, &identity, &gate);
                finish(result);
                WORKER.store(false, Ordering::SeqCst);
            });
        }
    }
}

/// An update install is running (the ladder included), or a `wusa` an earlier timeout left behind still works.
fn update_install_busy() -> bool {
    crate::os_update::install_running() || crate::feature_update::running() || crate::update_repair::package_install_running()
}

/// Whether a wanted repair install may start now.
fn may_start(update_install_running: bool) -> bool {
    !update_install_running
}

/// What one go at the repair install came to.
#[derive(Debug)]
enum Outcome {
    /// Not yet: no media, no space, no power. The reason goes on the next report; the next tick tries again.
    Waiting(String),
    /// Every medium on offer for this PC was tried here and did not take. The next tick looks again for a newer one.
    Spent(String),
    /// Setup staged the repair, and what its logs said ([`after_setup`]).
    Staged { sha256: String, started: u64, install_date_before: u64, suspects: Suspects },
    /// This medium cannot repair this PC; it is not tried again.
    Refused { sha256: String, reason: String },
    /// Setup was still running when this agent stopped waiting; a later tick settles it.
    StillRunning,
    /// An upgrade called off right before setup, for this reason ([`upgrade_may_leave_wanted`]).
    CalledOff(&'static str),
    /// The copy or the dismount failed [`MAX_COPY_FAILURES`] times in a row, the last time saying this. Back to Idle, with
    /// the ISO not marked tried: a later request tries again.
    CopyFailed(String),
}

/// Why a go stopped after [`Outcome::CopyFailed`], for the note.
fn copy_failed_words(said: &str) -> String {
    format!("copying Kintsugi's Windows ISO for setup failed {MAX_COPY_FAILURES} times in a row ({said}), so it is not retried hourly")
}

fn finish(result: Result<Outcome>) {
    let mut state = State::load();
    if state.purpose == Purpose::Upgrade {
        finish_upgrade(&mut state, result);
        state.save();
        return;
    }
    match result {
        Ok(Outcome::Waiting(reason)) => {
            crate::logging::info(&format!("the in-place repair install is waiting: {reason}"));
            state.note = Some(format!("an in-place repair install is scheduled and waiting: {reason}"));
        }
        Ok(Outcome::Spent(reason)) => {
            crate::logging::info(&format!("the in-place repair install has no untried ISO: {reason}"));
            state.note = Some(reason);
            state.settle(SettledKind::GaveUp);
        }
        Ok(Outcome::Staged { sha256, started, install_date_before, suspects }) => {
            crate::logging::info("the in-place repair install is staged; a restart finishes it");
            state.stage = Stage::Staged { sha256, started, install_date_before };
            crate::update_notice::finished(crate::update_notice::Kind::Repair, crate::update_notice::Phase::RestartNeeded);
            state.note = Some(staged_note("an in-place repair install is staged and waiting for a restart", &suspects));
            state.suspects = suspects;
            // The media stay while staged: setup applies the image from `setup-media` after the restart. `tick` removes
            // them once the restart has settled the outcome (IP-1154, K5).
        }
        Ok(Outcome::Refused { sha256, reason }) => {
            crate::logging::warn(&format!("the in-place repair install failed: {reason}"));
            crate::update_notice::finished(crate::update_notice::Kind::Repair, crate::update_notice::Phase::NotFinished);
            state.refuse(sha256, reason);
            remove_media();
        }
        Ok(Outcome::StillRunning) => crate::logging::info("Windows setup is still running; the next check-in looks again"),
        // Only an upgrade is called off; a repair never gets this.
        Ok(Outcome::CalledOff(_)) => {}
        Ok(Outcome::CopyFailed(said)) => {
            let words = copy_failed_words(&said);
            crate::logging::warn(&format!("the in-place repair install stopped: {words}"));
            crate::update_notice::finished(crate::update_notice::Kind::Repair, crate::update_notice::Phase::NotFinished);
            state.stage = Stage::Idle;
            state.settle(SettledKind::GaveUp);
            state.note = Some(format!(
                "an in-place repair install stopped: {words}. A broken-servicing failure in another boot, or the repair ladder, asks for it again"
            ));
            remove_media();
        }
        Err(err) => {
            crate::logging::warn(&format!("could not prepare the in-place repair install; the next check-in tries again: {err:#}"));
            crate::update_notice::finished(crate::update_notice::Kind::Repair, crate::update_notice::Phase::NotFinished);
            state.note = Some(format!("an in-place repair install is scheduled; preparing it failed and is retried hourly: {err:#}"));
        }
    }
    state.save();
}

/// What one go at an upgrade came to, kept apart from the repair's `note` so it never leads an unrelated failure.
fn finish_upgrade(state: &mut State, result: Result<Outcome>) {
    let say = |text: String| {
        crate::logging::info(&text);
        Some(text)
    };
    match result {
        Ok(Outcome::Waiting(reason)) => state.upgrade_note = say(format!("the in-place upgrade from Kintsugi's Windows ISO is waiting: {reason}")),
        Ok(Outcome::Spent(reason)) => {
            // Back to idle: `feature_repair` asks again in three days, by when a newer ISO may be on the Clients screen.
            state.stage = Stage::Idle;
            state.purpose = Purpose::Repair;
            state.upgrade_note = say(format!("the in-place upgrade from Kintsugi's Windows ISO has no untried ISO: {reason}"));
        }
        Ok(Outcome::Staged { sha256, started, install_date_before, suspects }) => {
            state.stage = Stage::Staged { sha256, started, install_date_before };
            crate::update_notice::finished(crate::update_notice::Kind::Repair, crate::update_notice::Phase::RestartNeeded);
            state.upgrade_note = say(staged_note("the in-place upgrade from Kintsugi's Windows ISO is staged; a restart finishes it", &suspects));
            state.suspects = suspects;
            // Kept while staged, as for a repair: `tick` removes the media once the restart has settled the outcome.
        }
        Ok(Outcome::Refused { sha256, reason }) => {
            crate::logging::warn(&format!("the in-place upgrade from Kintsugi's Windows ISO failed: {reason}"));
            crate::update_notice::finished(crate::update_notice::Kind::Repair, crate::update_notice::Phase::NotFinished);
            state.stage = Stage::Idle;
            state.purpose = Purpose::Repair;
            state.mark_tried(sha256.clone());
            state.retried.push(sha256);
            state.upgrade_failure = Some(format!("{UPGRADE_FAILURE_MARKER} (setup failed: {reason}); it is not tried again with the same ISO"));
            state.upgrade_note = state.upgrade_failure.clone();
            remove_media();
        }
        Ok(Outcome::StillRunning) => crate::logging::info("Windows setup is still running; the next check-in looks again"),
        Ok(Outcome::CalledOff(reason)) => {
            if state.call_off_upgrade(reason) {
                crate::logging::info(&format!("the in-place upgrade from Kintsugi's Windows ISO is called off before setup: {reason}"));
            }
            remove_media();
        }
        Ok(Outcome::CopyFailed(said)) => {
            // Back to Idle, like Spent: `feature_repair` asks again in three days.
            state.stage = Stage::Idle;
            state.purpose = Purpose::Repair;
            crate::update_notice::finished(crate::update_notice::Kind::Repair, crate::update_notice::Phase::NotFinished);
            state.upgrade_note = say(format!("the in-place upgrade from Kintsugi's Windows ISO stopped: {}", copy_failed_words(&said)));
            remove_media();
        }
        Err(err) => {
            crate::update_notice::finished(crate::update_notice::Kind::Repair, crate::update_notice::Phase::NotFinished);
            state.upgrade_note = say(format!("could not prepare the in-place upgrade from Kintsugi's Windows ISO; the next check-in tries again: {err:#}"));
        }
    }
}

/// The stage note, with what setup's logs said when there was anything: "...; setup's log: TPM reseal failed 0x80310030
/// (BitLocker suspended for two restarts), CrowdStrike\CSBoot.sys not copied". `OperatingSystemUpdateFailure.cs` matches
/// the note's start, which this leaves as it was.
fn staged_note(note: &str, suspects: &Suspects) -> String {
    match suspects.words() {
        Some(words) => format!("{note}; setup's log: {words}"),
        None => note.to_string(),
    }
}

/// What a failed upgrade's report to Failed Updates starts with. `OperatingSystemUpdateFailure.cs` matches it ("Windows
/// could not be upgraded from Kintsugi's ISO").
pub const UPGRADE_FAILURE_MARKER: &str = "the in-place upgrade from Kintsugi's Windows ISO did not take";

fn prepare_and_run(config: &Config, identity: &AgentIdentity, gate: &Gate) -> Result<Outcome> {
    // From here until setup has staged or failed, across the ISO download and `SETUP_BUDGET`: a Surface that slept between short
    // wakes for a day only progressed while awake (IP-1273 T7). Held in a local so it is released on every return. Setup runs
    // on mains power only, so the guard's own "not on battery" rule never takes it away. See `keep_awake`.
    let _awake = crate::keep_awake::KeepAwake::acquire();
    let build = current_build().context("could not read this PC's Windows build")?;
    let language = install_language().context("could not read the language Windows was installed in")?;
    let State { tried, tried_because, purpose, suspects, setup_started_at, .. } = State::load();
    let cap = gate.cap(build);
    // An upgrade needs a build above this PC's and a target to cap it; a repair takes this PC's build or newer.
    let min = match purpose {
        Purpose::Repair => build,
        Purpose::Upgrade => {
            if cap.is_none_or(|cap| cap <= build) {
                return Ok(Outcome::Spent(format!("the target release allows no build newer than this PC's {build}")));
            }
            build + 1
        }
    };

    let client = crate::identity::build_client(std::time::Duration::from_secs(30), Some(identity))?;
    let response = client.get(config.repair_media_url()).send().context("could not ask Kintsugi for repair media")?;
    if !response.status().is_success() {
        anyhow::bail!("Kintsugi refused the repair media request (HTTP {})", response.status());
    }
    let offer: Offer = response.json().context("could not read Kintsugi's repair media")?;
    let Some(medium) = choose(&offer.media, &language, min, cap, &tried).cloned() else {
        return Ok(nothing_to_try(&offer.media, &language, min, cap, || {
            let because = reason_to_give(tried_because.clone(), || {
                rollback_reason(&config::repair_media_dir().join("setup-logs"), &suspects, setup_started_at.as_deref())
            });
            if because != tried_because {
                // Saved, so the next broken-servicing report (`record_failure`) gives it too.
                let mut state = State::load();
                state.tried_because = because.clone();
                state.save();
            }
            because
        }));
    };
    if !is_media_file_name(&medium.file_name) {
        anyhow::bail!("Kintsugi offered repair media under an unexpected name: {}", medium.file_name);
    }
    crate::identity::verify_artifact_signature(identity, &canonical_text(&medium.sha256, medium.build, &medium.language), &medium.signature)
        .context("refusing repair media this server did not sign")?;

    let folder = config::repair_media_dir();
    fs::create_dir_all(&folder).with_context(|| format!("could not create {}", folder.display()))?;
    let iso = folder.join(&medium.file_name);
    let partial = folder.join(format!("{}.partial", medium.file_name));
    let media = folder.join("setup-media");
    // A copy left by a go that failed part-way is not counted against the space check, nor mixed into the next copy.
    let _ = fs::remove_dir_all(&media);
    let have = if iso.exists() { medium.size_bytes } else { fs::metadata(&partial).map(|m| m.len()).unwrap_or(0) };
    let free = free_bytes_on_system_drive()?;
    let needed = space_needed(medium.size_bytes, have);
    if free < needed {
        return Ok(Outcome::Waiting(format!(
            "it needs {} GB free on the system drive and there are {} GB",
            needed >> 30,
            free >> 30
        )));
    }
    if !iso.exists() {
        let download = crate::identity::build_client(std::time::Duration::from_secs(4 * 60 * 60), Some(identity))?;
        download_resuming(&download, &config.repair_media_file_url(&medium.file_name), &partial, medium.size_bytes)?;
        if sha256_of(&partial)? != medium.sha256 {
            let _ = fs::remove_file(&partial);
            anyhow::bail!("the downloaded ISO does not match the SHA-256 Kintsugi signed; it is downloaded again");
        }
        fs::rename(&partial, &iso).context("could not move the downloaded ISO into place")?;
    }

    if !on_mains_power() {
        return Ok(Outcome::Waiting("it starts Windows setup only on mains power".into()));
    }
    // The ISO download above can take hours, and `tick` looked at the update install only before it. An install that began
    // meanwhile (Wanted does not block them) must finish first: two installs of Windows must not overlap.
    if update_install_busy() {
        return Ok(Outcome::Waiting("a Windows update install is running; setup starts after it".into()));
    }
    // Not beside a setup somebody else started (Windows Update's own, or a person's): two setups on one PC corrupt each other.
    if let Some(reason) = other_setup_running(crate::running_apps::running_processes().map_err(|err| format!("{err:#}")), &[]) {
        return Ok(Outcome::Waiting(reason));
    }
    // Falcon may have been installed during the download: the last look before setup.
    if purpose == Purpose::Upgrade {
        if let UpgradeGo::CallOff(reason) = upgrade_may_leave_wanted(gate, falcon_now(), Check::BeforeSetup) {
            return Ok(Outcome::CalledOff(reason));
        }
    }

    let started = now_epoch();
    let started_at = local_stamp_now();
    let install_date_before = install_date().unwrap_or(0);
    let mut state = State::load();
    state.stage = Stage::Running { sha256: medium.sha256.clone(), started, install_date_before };
    state.suspects = Suspects::default();
    state.setup_started_at = Some(started_at.clone());
    match state.purpose {
        Purpose::Repair => state.note = Some("an in-place repair install of Windows is running".into()),
        Purpose::Upgrade => state.upgrade_note = Some(format!("an in-place upgrade to build {} from Kintsugi's Windows ISO is running", medium.build)),
    }
    state.save();
    // The tray's update card (IP-1278): from the moment setup is marked running, for a repair and an ISO upgrade alike.
    crate::update_notice::started(crate::update_notice::Kind::Repair);

    let logs = folder.join("setup-logs");
    // Emptied first, so `rollback_reason` never reads an earlier run's logs as this one's.
    let _ = fs::remove_dir_all(&logs);
    let _ = fs::create_dir_all(&logs);
    // Nothing ran, or nothing that says the ISO is at fault: back to Wanted, and the next check-in tries again.
    let try_again = |err: anyhow::Error| {
        let mut state = State::load();
        state.stage = Stage::Wanted;
        state.save();
        Err(err)
    };
    let output = crate::os_update::run_powershell_within(&setup_script(&iso, &media, build, &language, &logs)?, SETUP_BUDGET);
    // Exit 3 is a failed copy or dismount; anything else got past them (setup ran, or still runs) or never reached them.
    let mut state = State::load();
    let stop_copying = state.count_copy(matches!(&output, Ok(output) if output.status.code() == Some(3)));
    state.save();
    let output = match output {
        Ok(output) => output,
        Err(err) if crate::os_update::timed_out(&err) => return Ok(Outcome::StillRunning),
        Err(err) => return try_again(err),
    };
    let said = String::from_utf8_lossy(&output.stdout).trim().to_string();
    crate::logging::info(&format!("Windows setup for the repair install finished (exit {}): {said}", output.status));
    match output.status.code() {
        Some(0) => {
            let mut suspects = after_setup(&panther_logs(&live_panther_dir()), Some(&started_at), suspend_bitlocker);
            suspects.boot_drivers = read_boot_drivers(&logs.join("boot-drivers.json"));
            let found = suspects.words().unwrap_or_else(|| "no TPM reseal failure and no driver left uncopied or missing".into());
            crate::logging::info(&format!("setup's log after staging the repair install: {found}"));
            Ok(Outcome::Staged { sha256: medium.sha256, started, install_date_before, suspects })
        }
        // The copy or the dismount failed (`setup_script`): the ISO is not marked tried for that, and it is retried hourly
        // until it has failed MAX_COPY_FAILURES times in a row.
        Some(3) if stop_copying => Ok(Outcome::CopyFailed(said)),
        Some(3) => try_again(anyhow::anyhow!("{said}")),
        _ => Ok(Outcome::Refused { sha256: medium.sha256, reason: format!("{said} (setup's logs: {})", logs.display()) }),
    }
}

/// Mounts the ISO and checks it, copies its contents to `media`, dismounts it, checks setup.exe again on the copy and runs
/// setup from there. Nothing is mounted while setup runs: the first rollback's setup could not reseal BitLocker because
/// this ISO was mounted as a bootable DVD (0x80310030, IP-1133), and ConfigMgr also runs setup from a copied folder.
/// `media` is inside the agent's state folder, which standard users cannot write to, and the second signature check
/// is on the very file that runs. Exit 0: setup staged the repair (its own exit code 0, or 3, which in-place upgrades
/// with `/noreboot` have been reported to return on success; the restart and `InstallDate` decide in the end). Exit 1:
/// setup failed. Exit 2: the ISO cannot repair this PC. Exit 3: the copy or the dismount failed, which is not the ISO's
/// fault, so it is tried again. Everything it is given is this agent's own: paths it made and numbers it read, so
/// nothing a server sends reaches the script's text.
fn setup_script(iso: &Path, media: &Path, build: u32, language: &str, logs: &Path) -> Result<String> {
    let quote = |path: &Path| -> Result<String> {
        let text = path.to_str().context("a path that is not valid Unicode")?;
        anyhow::ensure!(!text.contains('\''), "a path with a quote in it: {text}");
        Ok(format!("'{text}'"))
    };
    anyhow::ensure!(language.bytes().all(|b| b.is_ascii_alphanumeric() || b == b'-'), "an unexpected language tag: {language}");
    Ok(format!(
        r#"$ErrorActionPreference = 'Stop'
$iso = {iso}
$media = {media}
$logs = {logs}
$minBuild = {build}
$language = '{language}'
$mounted = $null
try {{
    $mounted = Mount-DiskImage -ImagePath $iso -PassThru
    $drive = ($mounted | Get-Volume).DriveLetter
    if (-not $drive) {{ Write-Output 'the ISO mounted without a drive letter'; exit 2 }}
    $root = "${{drive}}:\"
    $setup = Join-Path $root 'setup.exe'
    $signature = Get-AuthenticodeSignature -LiteralPath $setup
    if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch 'O=Microsoft Corporation') {{
        Write-Output "setup.exe on the ISO is not signed by Microsoft ($($signature.Status))"; exit 2
    }}
    $image = @('sources\install.wim', 'sources\install.esd') | ForEach-Object {{ Join-Path $root $_ }} | Where-Object {{ Test-Path -LiteralPath $_ }} | Select-Object -First 1
    if (-not $image) {{ Write-Output 'the ISO has no install image'; exit 2 }}
    $info = Get-WindowsImage -ImagePath $image -Index 1
    $imageBuild = [int]($info.Version.Split('.')[2])
    if ($imageBuild -lt $minBuild) {{ Write-Output "the ISO installs build $imageBuild, older than this PC's $minBuild"; exit 2 }}
    if (-not ($info.Languages | Where-Object {{ $_ -like "$language*" }})) {{ Write-Output "the ISO is in $($info.Languages -join ', '), not $language"; exit 2 }}
    # /A-:R: files on an ISO are read-only, and the copy must be deletable (`remove_media`). /R:2 /W:5, not robocopy's
    # default of a million retries 30 seconds apart. Exit 8 and above is a failed copy.
    robocopy $root $media /E /A-:R /R:2 /W:5 /NP /NFL /NDL /NJH /NJS | Out-Null
    if ($LASTEXITCODE -ge 8) {{ Write-Output "could not copy the ISO to $media (robocopy exit $LASTEXITCODE)"; exit 3 }}
    try {{ Dismount-DiskImage -ImagePath $iso | Out-Null }} catch {{ Write-Output "could not dismount the ISO: $($_.Exception.Message)"; exit 3 }}
    $mounted = $null
    $setup = Join-Path $media 'setup.exe'
    $signature = Get-AuthenticodeSignature -LiteralPath $setup
    if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch 'O=Microsoft Corporation') {{
        Write-Output "setup.exe copied from the ISO is not signed by Microsoft ($($signature.Status))"; exit 2
    }}
    $process = Start-Process -FilePath $setup -ArgumentList @('/auto', 'upgrade', '/quiet', '/eula', 'accept', '/noreboot', '/dynamicupdate', 'disable', '/compat', 'ignorewarning', '/telemetry', 'disable', '/copylogs', "`"$logs`"") -Wait -PassThru -WindowStyle Hidden
    Write-Output ('setup exit code 0x{{0:X8}}' -f $process.ExitCode)
    if ($process.ExitCode -eq 0 -or $process.ExitCode -eq 3) {{
{boot_drivers}
        exit 0
    }}
    exit 1
}} catch {{
    Write-Output $_.Exception.Message
    exit 2
}} finally {{
    if ($mounted) {{ Dismount-DiskImage -ImagePath $iso -ErrorAction SilentlyContinue | Out-Null }}
}}
"#,
        iso = quote(iso)?,
        media = quote(media)?,
        logs = quote(logs)?,
        boot_drivers = format!("{RESOLVE_DRIVER_PATH_PS}\n{BOOT_DRIVERS_PS}"),
    ))
}

/// PowerShell: the path of a boot-start driver's file relative to the Windows folder, or `$null` when its ImagePath is
/// not under `System32\drivers\`. Accepts `\SystemRoot\System32\drivers\...`, `System32\drivers\...` and
/// `\??\C:\Windows\System32\drivers\...` (the last only for the live Windows folder), in any case. Kept apart from the
/// script so a test can run it.
const RESOLVE_DRIVER_PATH_PS: &str = r#"function Get-DriverRelativePath([string]$imagePath, [string]$windir) {
    if (-not $imagePath) { return $null }
    $path = $imagePath.Trim().Trim('"')
    $win = $windir.TrimEnd('\')
    $ignore = [System.StringComparison]::OrdinalIgnoreCase
    if ($path.StartsWith('\SystemRoot\', $ignore)) { $rel = $path.Substring(12) }
    elseif ($path.StartsWith('\??\', $ignore)) {
        $rest = $path.Substring(4)
        if (-not $rest.StartsWith($win + '\', $ignore)) { return $null }
        $rel = $rest.Substring($win.Length + 1)
    }
    elseif ($path.StartsWith('System32\', $ignore)) { $rel = $path }
    else { return $null }
    if ($rel.Length -le 'System32\drivers\'.Length -or -not $rel.StartsWith('System32\drivers\', $ignore) -or $rel.Contains('..')) { return $null }
    return $rel
}

function Test-InVendorFolder([string]$rel) {
    if (-not $rel) { return $false }
    $prefix = 'System32\drivers\'
    if (-not $rel.StartsWith($prefix, [System.StringComparison]::OrdinalIgnoreCase)) { return $false }
    return $rel.Substring($prefix.Length).Contains('\')
}

# Defender's own boot drivers (`System32\drivers\wd\`, IP-1334): Microsoft-signed as Windows components, and the one case where a
# rollback was fixed only by copying them into NewOS by hand. Only that folder, so nothing else Microsoft ships is carried.
function Test-DefenderDriver([string]$rel) {
    if (-not $rel) { return $false }
    return $rel.StartsWith('System32\drivers\wd\', [System.StringComparison]::OrdinalIgnoreCase)
}

# The signer certificate's common name, as `GetNameInfo('SimpleName')` gives it. Exactly `Microsoft Windows` is a Windows
# component; a vendor's early-launch driver (CSBoot.sys) carries Microsoft's ELAM or hardware publisher signature instead.
function Test-WindowsComponent([string]$signerName) {
    return $signerName -ceq 'Microsoft Windows'
}"#;

/// PowerShell, run after setup exits 0 or 3 and before the repair is reported staged (IP-1154): every boot-start
/// (`Start` 0) kernel or file-system driver of the live Windows that setup left out of `$WINDOWS.~BT\NewOS` is copied in,
/// but only when it sits in a vendor folder below `System32\drivers` (`Test-InVendorFolder`).
/// Evidence: setup makes `drivers` but not `drivers\CrowdStrike`, so Falcon's boot driver CSBoot.sys was missing and the
/// first boot into the new Windows failed (0xC1900101-0x20017); with only that file copied in, it completed.
/// Setup leaves WESP (`drivers\wesp.sys`, `wesp_elam.sys`) out on purpose ("excluded from migration because it is a system
/// object"); a run that copied them as well rolled back (IP-1154, 15 and 17 Dec 2026), so drivers directly in `drivers` stay.
/// A driver signed as `Microsoft Windows` (exact common name; Windows' own components, as WESP is, including Defender's
/// `drivers\wd`) is skipped too, so a Microsoft sub-folder setup leaves out is not copied in either, **except Defender's own
/// `drivers\wd\` (`Test-DefenderDriver`, IP-1334)**: one PC's rollback was fixed only by copying those into NewOS by hand, so a
/// Start 0 driver there is copied with the same signature, SHA-256 and never-overwrite rules.
/// Only Start 0: drivers that start later may have been dropped on purpose. A file is never overwritten, and only a
/// validly signed live file is copied, then checked by SHA-256. The result goes to `boot-drivers.json` ([`read_boot_drivers`]).
/// A failure inside the step is output and never ends the run: setup has already staged.
const BOOT_DRIVERS_PS: &str = r#"        try {
            $results = New-Object System.Collections.ArrayList
            $newOs = Join-Path $env:SystemDrive '$WINDOWS.~BT\NewOS\Windows'
            if (Test-Path -LiteralPath $newOs) {
                foreach ($service in Get-ChildItem -LiteralPath 'HKLM:\SYSTEM\CurrentControlSet\Services') {
                    $rel = $null
                    try {
                        $values = Get-ItemProperty -LiteralPath $service.PSPath
                        if ($values.Start -ne 0 -or ($values.Type -ne 1 -and $values.Type -ne 2)) { continue }
                        $rel = Get-DriverRelativePath $values.ImagePath $env:SystemRoot
                        if (-not $rel) { continue }
                        $live = Join-Path $env:SystemRoot $rel
                        $target = Join-Path $newOs $rel
                        if (-not (Test-InVendorFolder $rel)) { [void]$results.Add([ordered]@{ file = $rel; result = 'skipped'; reason = 'in the drivers folder itself, which setup carries or leaves out on purpose' }); continue }
                        if (-not (Test-Path -LiteralPath $live -PathType Leaf)) { [void]$results.Add([ordered]@{ file = $rel; result = 'skipped'; reason = 'the live file does not exist' }); continue }
                        $driverSignature = Get-AuthenticodeSignature -LiteralPath $live
                        if ($driverSignature.Status -ne 'Valid') { [void]$results.Add([ordered]@{ file = $rel; result = 'skipped'; reason = "the live file's signature is $($driverSignature.Status)" }); continue }
                        if ((Test-WindowsComponent $driverSignature.SignerCertificate.GetNameInfo('SimpleName', $false)) -and -not (Test-DefenderDriver $rel)) { [void]$results.Add([ordered]@{ file = $rel; result = 'skipped'; reason = 'a Windows component, which setup carries or leaves out on purpose' }); continue }
                        if (Test-Path -LiteralPath $target) { [void]$results.Add([ordered]@{ file = $rel; result = 'present'; reason = '' }); continue }
                        $folder = Split-Path -Parent $target
                        if (-not (Test-Path -LiteralPath $folder)) { New-Item -ItemType Directory -Path $folder | Out-Null }
                        Copy-Item -LiteralPath $live -Destination $target
                        if ((Get-FileHash -LiteralPath $live -Algorithm SHA256).Hash -ne (Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash) {
                            Remove-Item -LiteralPath $target
                            [void]$results.Add([ordered]@{ file = $rel; result = 'failed'; reason = 'the copy did not match the live file' })
                        } else {
                            [void]$results.Add([ordered]@{ file = $rel; result = 'copied'; reason = '' })
                        }
                    } catch {
                        $name = if ($rel) { $rel } else { $service.PSChildName }
                        [void]$results.Add([ordered]@{ file = $name; result = 'failed'; reason = $_.Exception.Message })
                    }
                }
            }
            $json = ConvertTo-Json -InputObject @($results.ToArray()) -Depth 3
            [System.IO.File]::WriteAllText((Join-Path $logs 'boot-drivers.json'), $json, (New-Object System.Text.UTF8Encoding($false)))
        } catch {
            Write-Output "the boot-driver step failed: $($_.Exception.Message)"
        }"#;

/// Downloads `url` to `path`, carrying on from what is already there when the server answers a range request (the
/// controller serves the ISO with range processing). A server that ignores the range sends the whole file, which
/// replaces the partial one.
fn download_resuming(client: &reqwest::blocking::Client, url: &str, path: &Path, total: u64) -> Result<()> {
    let have = fs::metadata(path).map(|m| m.len()).unwrap_or(0);
    if have > total {
        fs::remove_file(path).context("could not remove an oversized partial download")?;
    } else if have == total {
        return Ok(());
    }
    let have = fs::metadata(path).map(|m| m.len()).unwrap_or(0);
    let mut request = client.get(url);
    if have > 0 {
        request = request.header(reqwest::header::RANGE, format!("bytes={have}-"));
    }
    let mut response = request.send().context("the repair ISO download request failed")?;
    let mut file = match response.status() {
        reqwest::StatusCode::PARTIAL_CONTENT => fs::OpenOptions::new().append(true).open(path)?,
        status if status.is_success() => fs::File::create(path)?,
        status => anyhow::bail!("the repair ISO download was refused (HTTP {status})"),
    };
    response.copy_to(&mut file).context("the repair ISO download stopped part-way; it resumes at the next check-in")?;
    Ok(())
}

pub(crate) fn sha256_of(path: &Path) -> Result<String> {
    let mut file = fs::File::open(path).with_context(|| format!("could not open {}", path.display()))?;
    let mut hasher = Sha256::new();
    let mut buffer = vec![0u8; 1 << 20];
    loop {
        let read = file.read(&mut buffer)?;
        if read == 0 {
            break;
        }
        hasher.update(&buffer[..read]);
    }
    Ok(format!("{:x}", hasher.finalize()))
}

/// Deletes the ISO, a partial download and the copy setup ran from, once what setup did is settled: after the restart (`tick`
/// completes or rolls the install back), or when it is refused, called off or its copy failed. **Not when it stages.** Setup
/// does not keep its own copy of the image in `$WINDOWS.~BT`: after the restart its SafeOS "Apply image" step opens
/// `setup-media\Sources\Install.wim` where it lies. The HP's run of 18 Dec 2026 deleted it at staging and rolled back with
/// 0x8007000D-0x2000C (`CApplyWIM`: could not open that file, 0x80070003) (IP-1154). `setup-logs` stays for whoever looks into
/// a rollback.
fn remove_media() {
    remove_media_in(&config::repair_media_dir());
}

fn remove_media_in(folder: &Path) {
    let _ = fs::remove_dir_all(folder.join("setup-media"));
    if let Ok(entries) = fs::read_dir(folder) {
        for entry in entries.flatten() {
            let path: PathBuf = entry.path();
            if path.extension().is_some_and(|e| e == "iso" || e == "partial") {
                let _ = fs::remove_file(path);
            }
        }
    }
}

pub(crate) fn now_epoch() -> u64 {
    std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH).map(|d| d.as_secs()).unwrap_or(0)
}

/// When this boot started, in epoch seconds.
pub(crate) fn boot_epoch() -> u64 {
    // SAFETY: GetTickCount64 takes no arguments and cannot fail.
    let uptime_ms = unsafe { windows_sys::Win32::System::SystemInformation::GetTickCount64() };
    now_epoch().saturating_sub(uptime_ms / 1000)
}

/// Whether the PC is on mains power. A desktop with no battery is; a status that cannot be read counts as battery, the
/// side that waits.
fn on_mains_power() -> bool {
    use windows_sys::Win32::System::Power::{GetSystemPowerStatus, SYSTEM_POWER_STATUS};
    let mut status: SYSTEM_POWER_STATUS = unsafe { std::mem::zeroed() };
    // SAFETY: a valid pointer to a struct of the right type.
    if unsafe { GetSystemPowerStatus(&mut status) } == 0 {
        return false;
    }
    // ACLineStatus 1 is online; BatteryFlag 128 is "no system battery".
    status.ACLineStatus == 1 || status.BatteryFlag == 128
}

fn current_version_key() -> Result<winreg::RegKey> {
    use winreg::enums::{HKEY_LOCAL_MACHINE, KEY_READ, KEY_WOW64_64KEY};
    winreg::RegKey::predef(HKEY_LOCAL_MACHINE)
        .open_subkey_with_flags(r"SOFTWARE\Microsoft\Windows NT\CurrentVersion", KEY_READ | KEY_WOW64_64KEY)
        .context("could not open Windows' CurrentVersion key")
}

pub(crate) fn current_build() -> Result<u32> {
    let build: String = current_version_key()?.get_value("CurrentBuildNumber")?;
    build.trim().parse().with_context(|| format!("an unexpected build number: {build}"))
}

/// `InstallDate` (epoch seconds), which an in-place install resets: the proof the repair took.
fn install_date() -> Result<u64> {
    let date: u32 = current_version_key()?.get_value("InstallDate")?;
    Ok(u64::from(date))
}

/// The language Windows was installed in, as a tag (`en-GB`): what the ISO's language has to be.
fn install_language() -> Result<String> {
    let output = crate::os_update::run_powershell_within(
        "[Globalization.CultureInfo]::GetCultureInfo([Convert]::ToInt32((Get-ItemProperty 'HKLM:\\SYSTEM\\CurrentControlSet\\Control\\Nls\\Language').InstallLanguage, 16)).Name",
        std::time::Duration::from_secs(60),
    )?;
    let tag = String::from_utf8_lossy(&output.stdout).trim().to_string();
    anyhow::ensure!(!tag.is_empty() && tag.bytes().all(|b| b.is_ascii_alphanumeric() || b == b'-'), "an unexpected language: {tag}");
    Ok(tag)
}

fn free_bytes_on_system_drive() -> Result<u64> {
    let output = crate::os_update::run_powershell_within(
        "(Get-Volume -DriveLetter $env:SystemDrive.Substring(0, 1)).SizeRemaining",
        std::time::Duration::from_secs(60),
    )?;
    let text = String::from_utf8_lossy(&output.stdout).trim().to_string();
    text.parse().with_context(|| format!("could not read the free space on the system drive: {text}"))
}

/// Whether a Windows setup that is not Kintsugi's own is running (IP-1334): `SetupHost.exe` or `setupprep.exe`, whatever folder
/// it runs from, among `processes` (`running_apps::running_processes`: id and normalised image path) and not one of `ours`, the
/// ids of setups this agent started. Nothing is started yet where it is asked, so `ours` is empty there; a setup this agent
/// started earlier is `Stage::Running`, which `tick` handles and never reaches here. A process listing that failed waits too: it
/// cannot say there is none. Returns the reason to wait.
fn other_setup_running(processes: std::result::Result<Vec<(u32, String)>, String>, ours: &[u32]) -> Option<String> {
    let processes = match processes {
        Ok(processes) => processes,
        Err(err) => return Some(format!("it could not tell whether Windows setup is already running on this PC ({err})")),
    };
    let setup = |image: &str| {
        let name = image.rsplit('\\').next().unwrap_or(image);
        name.eq_ignore_ascii_case("SetupHost.exe") || name.eq_ignore_ascii_case("setupprep.exe")
    };
    processes.iter().any(|(pid, image)| setup(image) && !ours.contains(pid)).then(|| "Windows setup is already running on this PC".to_string())
}

pub(crate) fn setup_running() -> bool {
    crate::os_update::run_powershell_within(
        "if (Get-Process -Name SetupHost -ErrorAction SilentlyContinue) { 'yes' }",
        std::time::Duration::from_secs(60),
    )
    .map(|output| String::from_utf8_lossy(&output.stdout).contains("yes"))
    .unwrap_or(true)
}

#[cfg(test)]
mod tests {
    use super::*;

    /// Pinned on both ends: WindowsRepairMediaMirrorTests.TheSignedTextIsFixed holds the same text.
    #[test]
    fn a_repair_install_does_not_start_while_an_update_install_runs() {
        assert!(!may_start(true));
        assert!(may_start(false));
    }

    #[test]
    fn the_install_running_mark_is_set_until_the_install_ends_and_cleared_even_by_a_panic() {
        let _guard = crate::os_update::MARK_TEST_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        assert!(!crate::os_update::install_running());
        let result = std::panic::catch_unwind(|| {
            let _mark = crate::os_update::InstallRunning::start();
            assert!(crate::os_update::install_running());
            panic!("the install failed");
        });
        assert!(result.is_err());
        assert!(!crate::os_update::install_running());
    }

    #[test]
    fn the_signed_text_is_the_servers() {
        assert_eq!(canonical_text(&"a".repeat(64), 26300, "en-GB"), format!("kintsugi-windows-media-v1\n{}\n26300\nen-GB", "a".repeat(64)));
    }

    #[test]
    fn only_the_servers_file_names_reach_a_path() {
        assert!(is_media_file_name("windows-26300-en-GB-1a2b3c4d5e6f.iso"));
        assert!(is_media_file_name("windows-26100-fil-PH-1a2b3c4d5e6f.iso"));
        for bad in ["windows-26300-en-GB-1a2b3c4d5e6f.iso.exe", "..\\windows-26300-en-GB-1a2b3c4d5e6f.iso", "windows-26300-en-GB-xyz.iso", "windows-x-en-GB-1a2b3c4d5e6f.iso", "windows-26300-EN-gb-1a2b3c4d5e6f.iso"] {
            assert!(!is_media_file_name(bad), "{bad}");
        }
    }

    fn line(code: &str) -> String {
        format!("the Windows Update install exited with exit code: 1: install result code 4, {code}: 2026-11 Security Update (KB5132061)\r\ninstalled 1 update(s), result code 4\r\ninstall failed with result code 4")
    }

    #[test]
    fn broken_servicing_is_a_damaged_store_the_ladder_giving_up_or_nothing_processed() {
        assert!(is_servicing_broken(&format!("repaired with DISM, still failed: {}", line("0x800F081F"))));
        assert!(is_servicing_broken("NEEDS_REPAIR: KB5132061, 0x800F0831 still fails after a retry, DISM and the standalone package"));
        // A fleet PC on 27 and 29 Nov 2026: every update not processed, before and after a restart.
        assert!(is_servicing_broken(
            "install result code 4, 0x80240035: 2026-10 .NET Framework Security Update (KB5127690)\r\ninstall result code 4, 0x80240035: 2026-11 Security Update (KB5132061) (26200.9974)\r\ninstalled 2 update(s), result code 4"
        ));
        // One update not processed beside one that failed for its own reason is not.
        assert!(!is_servicing_broken("install result code 4, 0x80240035: A\r\ninstall result code 4, 0x80070643: B"));
        // Succeeded lines beside the 0x80240035 ones do not count against it.
        assert!(is_servicing_broken("install result code 2, 0x00000000: A\r\ninstall result code 4, 0x80240035: B"));
        for code in ["0x80070643", "0x80070002", "0x800706BE", "0x80070070"] {
            assert!(!is_servicing_broken(&line(code)), "{code}");
        }
        assert!(!is_servicing_broken("A system shutdown is in progress."));
    }

    #[test]
    fn a_repair_install_is_wanted_only_after_the_same_breakage_in_two_boots() {
        let failure = line("0x800F081F");
        let mut state = State::default();

        assert!(state.record_failure(&failure, 1_000_000));
        assert_eq!(state.stage, Stage::Idle);
        assert!(!state.record_failure(&failure, 1_000_002), "the same boot, read a moment later");
        assert!(!state.record_failure(&line("0x80070643"), 2_000_000), "a different failure is not counted");
        assert_eq!(state.stage, Stage::Idle);

        assert!(state.record_failure(&failure, 2_000_000));
        assert_eq!(state.stage, Stage::Wanted);
        assert!(state.note.as_deref().unwrap().contains("before and after a restart"));

        for boot in [3_000_000, 4_000_000, 5_000_000] {
            state.record_failure(&failure, boot);
        }
        assert_eq!(state.broken_in_boots, vec![3_000_000, 4_000_000, 5_000_000]);
    }

    #[test]
    fn after_a_repair_install_that_did_not_take_the_next_report_leads_with_why() {
        let failure = line("0x800F081F");
        let because = "Windows rolled it back after the restart, setup result 0xC1900101-0x20017";
        let mut state = State { broken_in_boots: vec![1_000_000], tried_because: Some(because.into()), ..State::default() };

        assert!(state.record_failure(&failure, 2_000_000));
        assert_eq!(state.stage, Stage::Wanted);
        let note = state.note.clone().unwrap();
        assert!(note.starts_with(&format!("an in-place repair install was tried and did not take ({because}); ")), "{note}");
        assert!(!note.contains("is scheduled"), "OperatingSystemUpdateFailure.cs reads that as Kintsugi's to fix: {note}");
    }

    #[test]
    fn updates_wait_while_setup_runs_or_is_staged() {
        let running = State { stage: Stage::Running { sha256: "a".into(), started: 1, install_date_before: 1 }, ..State::default() };
        let staged = State { stage: Stage::Staged { sha256: "a".into(), started: 1, install_date_before: 1 }, ..State::default() };
        assert!(running.blocks_updates().unwrap().contains("running"));
        assert!(staged.blocks_updates().unwrap().contains("restart"));
        assert!(State { stage: Stage::Wanted, ..State::default() }.blocks_updates().is_none());
        assert!(State::default().blocks_updates().is_none());
    }

    fn medium(build: u32, language: &str, sha: &str) -> Medium {
        Medium { file_name: format!("windows-{build}-{language}-1a2b3c4d5e6f.iso"), sha256: sha.into(), size_bytes: 1, build, language: language.into(), signature: String::new() }
    }

    #[test]
    fn the_medium_is_this_pcs_language_at_its_build_or_newer_and_not_tried_before() {
        let media = [medium(26200, "en-GB", "old"), medium(26300, "en-GB", "new"), medium(26300, "en-US", "us")];

        assert_eq!(choose(&media, "en-GB", 26200, None, &[]).unwrap().sha256, "new");
        assert_eq!(choose(&media, "EN-gb", 26300, None, &[]).unwrap().sha256, "new");
        assert_eq!(choose(&media, "en-GB", 26200, None, &["new".into()]).unwrap().sha256, "old");
        assert!(choose(&media, "en-GB", 26300, None, &["new".into()]).is_none());
        assert!(choose(&media, "en-GB", 26400, None, &[]).is_none());
        assert!(choose(&media, "fr-FR", 26300, None, &[]).is_none());
    }

    #[test]
    fn no_iso_newer_than_the_cap_is_ever_chosen() {
        let media = [medium(26100, "en-GB", "24h2"), medium(26200, "en-GB", "25h2"), medium(26300, "en-GB", "26h2")];
        assert_eq!(choose(&media, "en-GB", 26100, Some(26200), &[]).unwrap().sha256, "25h2", "the target is 25H2");
        assert_eq!(choose(&media, "en-GB", 26101, Some(26300), &[]).unwrap().sha256, "26h2", "an upgrade from 24H2");
        assert!(choose(&media, "en-GB", 26101, Some(26100), &[]).is_none(), "an upgrade with nothing allowed above the PC");
        assert!(matches!(nothing_to_try(&media, "en-GB", 26301, Some(26300), || panic!("read")), Outcome::Waiting(text) if text.contains("from build 26301 up to 26300")));
    }

    #[test]
    fn the_cap_is_the_target_or_this_pcs_own_build_whichever_is_newer() {
        let gate = |target: Option<&'static str>| Gate { target_release: target, ..Gate::default() };
        assert_eq!(gate(None).cap(26100), None, "no target: a repair install as before");
        assert_eq!(gate(Some("  ")).cap(26100), None);
        assert_eq!(gate(Some("26H2")).cap(26100), Some(26300));
        assert_eq!(gate(Some("25H2")).cap(26300), Some(26300), "a PC past the target is repaired at its own build, never moved on");
        assert_eq!(gate(Some("27H1")).cap(26100), Some(26100), "a target this agent cannot place moves nothing");
    }

    fn security_check(falcon: crate::security_agents::Status) -> Vec<crate::security_agents::Entry> {
        vec![crate::security_agents::Entry {
            provider: crate::install_security_agent::PROVIDER.into(),
            status: falcon,
            status_reason: None,
            version: None,
            device_id: None,
            cloud_connected: None,
            checked_at: "2026-12-10T00:00:00Z".into(),
            detail: Default::default(),
        }]
    }

    /// The round-two review's case: an unserviced PC with Falcon missing gets the ISO upgrade asked for; Kintsugi's own
    /// security install puts Falcon on in the same hour; the next hour moves the install along (`tick_repair_install`)
    /// before `feature_repair` runs. The upgrade must be called off there, not started.
    #[test]
    fn an_upgrade_asked_for_before_falcon_was_installed_is_called_off_before_it_leaves_wanted() {
        use crate::feature_repair::{falcon_from, Falcon};
        use crate::security_agents::Status;
        let gate = Gate { target_release: Some("26H2"), ..Gate::default() };

        // Hour 1: Falcon missing, so feature_repair asked for the upgrade.
        let before = falcon_from(Some(&security_check(Status::Missing)));
        assert_eq!(before, Falcon::Absent);
        let mut state = State::default();
        state.stage = Stage::Wanted;
        state.purpose = Purpose::Upgrade;
        assert_eq!(upgrade_may_leave_wanted(&gate, before, Check::Wanted), UpgradeGo::Proceed, "it would have started then");

        // Later that hour, Kintsugi's security install puts Falcon on and the check is refreshed.
        let after = falcon_from(Some(&security_check(Status::Ok)));

        // Hour 2: the install is moved along first. It is called off, not started.
        match upgrade_may_leave_wanted(&gate, after, Check::Wanted) {
            UpgradeGo::CallOff(reason) => {
                assert_eq!(reason, crate::feature_repair::FALCON_ISO_SKIP);
                assert!(state.call_off_upgrade(reason));
            }
            other => panic!("{other:?}"),
        }
        assert_eq!(state.stage, Stage::Idle);
        assert_eq!(state.purpose, Purpose::Repair);
        assert_eq!(state.upgrade_failure, None, "nothing ran, so nothing failed");
        assert!(state.upgrade_note.as_deref().unwrap().contains("CrowdStrike Falcon"));
        assert!(state.blocks_updates().is_none() && !matches!(state.stage, Stage::Running { .. }));

        // The same check right before setup: Falcon installed during the download calls it off there too.
        let mut downloading = State { stage: Stage::Wanted, purpose: Purpose::Upgrade, ..State::default() };
        finish_upgrade(&mut downloading, Ok(Outcome::CalledOff(crate::feature_repair::FALCON_ISO_SKIP)));
        assert_eq!(downloading.stage, Stage::Idle);
        assert_eq!(downloading.upgrade_failure, None);
    }

    /// The round-three review: after every service start the security check has not run yet when the install tick does,
    /// so Falcon reads Unknown. A wanted upgrade waits for the next hour instead of being called off (which cost a
    /// non-Falcon PC three days after every reboot or self-update).
    #[test]
    fn falcon_unknown_keeps_a_wanted_upgrade_waiting_in_the_hourly_tick() {
        use crate::feature_repair::{falcon_from, Falcon};
        let gate = Gate { target_release: Some("26H2"), ..Gate::default() };
        // The first cycle after a service start: no check yet.
        let falcon = falcon_from(None);
        assert_eq!(falcon, Falcon::Unknown);
        assert!(matches!(upgrade_may_leave_wanted(&gate, falcon, Check::Wanted), UpgradeGo::Wait(reason) if reason.contains("CrowdStrike Falcon")));
        // A check that could not tell waits too.
        assert!(matches!(upgrade_may_leave_wanted(&gate, Falcon::Unknown, Check::Wanted), UpgradeGo::Wait(_)));
        // Present still calls it off there, and Absent goes on.
        assert!(matches!(upgrade_may_leave_wanted(&gate, Falcon::Present, Check::Wanted), UpgradeGo::CallOff(_)));
        assert_eq!(upgrade_may_leave_wanted(&gate, Falcon::Absent, Check::Wanted), UpgradeGo::Proceed);
    }

    /// Right before setup the ISO still never starts without an Absent result: Unknown calls it off there.
    #[test]
    fn falcon_unknown_still_calls_the_upgrade_off_right_before_setup() {
        use crate::feature_repair::Falcon;
        let gate = Gate { target_release: Some("26H2"), ..Gate::default() };
        assert!(matches!(upgrade_may_leave_wanted(&gate, Falcon::Unknown, Check::BeforeSetup), UpgradeGo::CallOff(reason) if reason.contains("CrowdStrike Falcon")));
        assert!(matches!(upgrade_may_leave_wanted(&gate, Falcon::Present, Check::BeforeSetup), UpgradeGo::CallOff(_)));
        assert_eq!(upgrade_may_leave_wanted(&gate, Falcon::Absent, Check::BeforeSetup), UpgradeGo::Proceed);
    }

    #[test]
    fn only_falcon_absent_lets_an_upgrade_leave_wanted() {
        use crate::feature_repair::Falcon;
        let gate = Gate { target_release: Some("26H2"), ..Gate::default() };
        assert!(matches!(upgrade_may_leave_wanted(&gate, Falcon::Present, Check::Wanted), UpgradeGo::CallOff(_)));
        assert_eq!(upgrade_may_leave_wanted(&gate, Falcon::Absent, Check::Wanted), UpgradeGo::Proceed);
        // The existing holds still wait rather than call off.
        assert!(matches!(upgrade_may_leave_wanted(&Gate { in_maintenance: true, ..gate }, Falcon::Absent, Check::Wanted), UpgradeGo::Wait(_)));
        // Calling off touches only a wanted upgrade: never a repair install, nor one already running.
        let mut repair = State { stage: Stage::Wanted, ..State::default() };
        assert!(!repair.call_off_upgrade("x"));
        assert_eq!(repair.stage, Stage::Wanted);
        let mut running = State { stage: Stage::Running { sha256: "a".into(), started: 1, install_date_before: 1 }, purpose: Purpose::Upgrade, ..State::default() };
        assert!(!running.call_off_upgrade("x"));
    }

    #[test]
    fn an_upgrade_waits_in_maintenance_on_a_server_and_without_a_target() {
        let open = Gate { target_release: Some("26H2"), ..Gate::default() };
        assert_eq!(open.holds_upgrade(), None);
        assert!(Gate { in_maintenance: true, ..open }.holds_upgrade().is_some());
        assert!(Gate { is_server: true, ..open }.holds_upgrade().is_some());
        assert!(Gate { target_release: None, ..open }.holds_upgrade().is_some());
        assert!(Gate { target_release: Some(""), ..open }.holds_upgrade().is_some());
    }

    #[test]
    fn an_upgrades_outcome_never_leads_an_unrelated_failure_and_a_failure_is_kept_for_its_report() {
        let mut state = State { stage: Stage::Wanted, purpose: Purpose::Upgrade, ..State::default() };
        finish_upgrade(&mut state, Ok(Outcome::Waiting("it starts Windows setup only on mains power".into())));
        assert_eq!(state.stage, Stage::Wanted);
        assert_eq!(state.note, None);
        assert!(state.upgrade_note.as_deref().unwrap().contains("mains power"));

        finish_upgrade(&mut state, Ok(Outcome::Refused { sha256: "a".into(), reason: "setup exit code 0xC1900208".into() }));
        assert_eq!(state.stage, Stage::Idle);
        assert_eq!(state.purpose, Purpose::Repair);
        assert_eq!(state.tried, vec!["a".to_string()]);
        assert_eq!(state.note, None);
        let failure = state.upgrade_failure.clone().unwrap();
        assert!(failure.starts_with(UPGRADE_FAILURE_MARKER) && failure.contains("0xC1900208"), "{failure}");

        let mut spent = State { stage: Stage::Wanted, purpose: Purpose::Upgrade, ..State::default() };
        finish_upgrade(&mut spent, Ok(Outcome::Spent("every ISO was tried".into())));
        assert_eq!(spent.stage, Stage::Idle, "asked for again by feature_repair in three days");
        assert_eq!(spent.upgrade_failure, None);
    }

    #[test]
    fn with_only_tried_media_left_the_report_says_the_repair_did_not_take_and_why_not_that_there_is_no_iso() {
        let media = [medium(26300, "en-US", "us"), medium(26300, "en-GB", "gb")];
        match nothing_to_try(&media, "en-US", 26200, None, || Some("Windows rolled it back after the restart".into())) {
            Outcome::Spent(text) => {
                // OperatingSystemUpdateFailure.cs reads this marker as "Windows could not repair itself", and checks "has no
                // windows iso for" ("Waiting for a Windows ISO") before it.
                assert!(text.contains("in-place repair install was tried and did not take"), "{text}");
                assert!(!text.to_ascii_lowercase().contains("has no windows iso for"), "{text}");
                assert!(text.contains("for en-US at build 26300: Windows rolled it back after the restart. It is not tried again"), "{text}");
            }
            other => panic!("{other:?}"),
        }
        assert!(matches!(nothing_to_try(&media, "en-US", 26200, None, || None), Outcome::Spent(text) if text.contains("at build 26300. It is not")));
        // None in this language at this build or newer is what "no Windows ISO" is for, and setup's logs are not read.
        assert!(matches!(nothing_to_try(&media, "de-DE", 26200, None, || panic!("read")), Outcome::Waiting(text) if text.contains("has no Windows ISO for de-DE at build 26200")));
        assert!(matches!(nothing_to_try(&media, "en-US", 26400, None, || panic!("read")), Outcome::Waiting(_)));
    }

    /// Lines from the first PC to roll back (3 and 4 Dec 2026), among neighbours that must not match.
    #[test]
    fn a_rollback_is_named_from_setups_own_logs() {
        let rollback = "2026-12-04 07:35:53, Info                  MOUPG  SetupHost: Tracing post reboot failure event\r\n\
                        2026-12-04 07:35:53, Info                  MOUPG  SetupHost: Reporting post reboot event -> [0xC1900101, 0x20017]\r\n\
                        2026-12-04 07:35:53, Info                  MOUPG  Finalize: Reporting result value: [0xC1900108]\r\n";
        assert_eq!(setup_result(rollback).as_deref(), Some("0xC1900101-0x20017"));
        assert_eq!(setup_result("SetupHost: Reporting post reboot event -> [0xC1900101; x, 0x20017]"), None);
        assert_eq!(setup_result("Finalize: Reporting result value: [0xC1900108]"), None);

        let panther = r"2026-12-03 14:39:18, Info SP SPValidateMigratedServices: validating presence of binary file: C:\$WINDOWS.~BT\NewOS\Windows\System32\drivers\CrowdStrike\CSBoot.sys
2026-12-03 14:39:18, Info SP pSPCopyFile: Failed to open destination file \\?\C:\$WINDOWS.~BT\NewOS\Windows\System32\drivers\CrowdStrike\CSBoot.sys. Error: 0x80070003
2026-12-03 14:39:18, Info SP pSPCopyFile: Failed to open destination file \\?\C:\$WINDOWS.~BT\NewOS\Windows\System32\DRIVERS\crowdstrike\csboot.SYS. Error: 0x80070003
2026-12-03 14:39:19, Info SP pSPCopyFile: Failed to open destination file \\?\C:\$WINDOWS.~BT\NewOS\Windows\System32\example.dll. Error: 0x80070003
2026-12-03 14:39:19, Info SP pSPCopyFile: Failed to open destination file \\?\C:\x.sys\drivers\example. Error: 0x80070003";
        assert_eq!(uncopied_drivers(panther), vec![r"CrowdStrike\CSBoot.sys".to_string()]);
    }

    #[test]
    fn a_rollback_saved_without_a_reason_reads_setups_logs_again() {
        let found = "Windows rolled it back after the restart, setup result 0xC1900101-0x20017";
        // A reason the logs gave, or setup's own words for a refusal, is kept and the logs are not read.
        assert_eq!(reason_to_give(Some(found.into()), || panic!("read")).as_deref(), Some(found));
        // The bare text `tick` saves when the logs were not there yet, or none at all: read them again.
        assert_eq!(reason_to_give(Some(ROLLED_BACK.into()), || Some(found.into())).as_deref(), Some(found));
        assert_eq!(reason_to_give(None, || Some(found.into())).as_deref(), Some(found));
        // Still nothing in them: keep what was saved.
        assert_eq!(reason_to_give(Some(ROLLED_BACK.into()), || None).as_deref(), Some(ROLLED_BACK));
        assert_eq!(reason_to_give(None, || None), None);
    }

    #[test]
    fn the_rollback_reason_comes_from_the_copied_logs_and_needs_a_rollback_log() {
        let logs = std::env::temp_dir().join(format!("kintsugi-setup-logs-test-{}", std::process::id()));
        let _ = fs::remove_dir_all(&logs);
        assert_eq!(rollback_reason(&logs, &Suspects::default(), None), None);
        fs::create_dir_all(logs.join("Rollback")).unwrap();
        fs::create_dir_all(logs.join("Panther")).unwrap();
        fs::write(logs.join(r"Rollback\setupact.log"), "x MOUPG  SetupHost: Reporting post reboot event -> [0xC1900101, 0x20017]\r\n").unwrap();
        fs::write(
            logs.join(r"Panther\setupact.log"),
            r"x SP pSPCopyFile: Failed to open destination file \\?\C:\$WINDOWS.~BT\NewOS\Windows\System32\drivers\CrowdStrike\CSBoot.sys. Error: 0x80070003",
        )
        .unwrap();
        let reason = rollback_reason(&logs, &Suspects::default(), None);
        let _ = fs::remove_dir_all(&logs);
        let reason = reason.unwrap();
        assert!(
            reason.starts_with(r"Windows rolled it back after the restart, setup result 0xC1900101-0x20017, and setup could not copy CrowdStrike\CSBoot.sys into the new Windows (setup's logs: "),
            "{reason}"
        );
    }

    #[test]
    fn the_state_file_round_trips() {
        let state = State {
            broken_in_boots: vec![1, 2],
            stage: Stage::Staged { sha256: "abc".into(), started: 3, install_date_before: 4 },
            tried: vec!["def".into()],
            tried_at: Some(5),
            retried: vec!["ghi".into()],
            tried_because: Some("w".into()),
            note: Some("n".into()),
            purpose: Purpose::Upgrade,
            upgrade_note: Some("u".into()),
            upgrade_failure: Some("f".into()),
            suspects: Suspects { reseal_failed: Some("0x80310030".into()), uncopied: vec![r"CrowdStrike\CSBoot.sys".into()], bitlocker: Some("b".into()), boot_drivers: vec![BootDriver { file: r"System32\drivers\CrowdStrike\CSBoot.sys".into(), result: "copied".into(), reason: Some("r".into()) }] },
            setup_started_at: Some("2026-12-11 09:30:00".into()),
            copy_failures: 2,
            boot_driver_rule_retry: true,
            settled: Some(Settled { kind: SettledKind::GaveUp, at: 6 }),
            requested_at: Some(7),
            setup_code_retry: true,
        };
        let text = serde_json::to_string(&state).unwrap();
        assert!(text.contains(r#""kind":"staged""#), "{text}");
        assert_eq!(serde_json::from_str::<State>(&text).unwrap(), state);
        assert_eq!(serde_json::from_str::<State>("{}").unwrap(), State::default());
        // A state saved by the agent before the CSBoot retry existed loads with the field false.
        let before: State = serde_json::from_str(r#"{"tried":["x"],"triedBecause":"could not copy CrowdStrike\\CSBoot.sys"}"#).unwrap();
        assert!(!before.boot_driver_rule_retry);
        // A staged run saved before the start and the copy count were kept: it loads, and every line is read for it.
        let older: State = serde_json::from_str(r#"{"stage":{"kind":"staged","sha256":"abc","started":3,"install_date_before":4},"suspects":{"resealFailed":"0x80310030"}}"#).unwrap();
        assert_eq!((older.setup_started_at, older.copy_failures, older.suspects.reseal_failed.as_deref()), (None, 0, Some("0x80310030")));
    }

    #[test]
    fn the_setup_script_carries_only_this_agents_own_values() {
        let script = setup_script(Path::new(r"C:\ProgramData\Kintsugi\kintsugi-agent\repair-media\windows-26300-en-GB-1a2b3c4d5e6f.iso"), Path::new(r"C:\ProgramData\Kintsugi\kintsugi-agent\repair-media\setup-media"), 26300, "en-GB", Path::new(r"C:\ProgramData\Kintsugi\kintsugi-agent\repair-media\setup-logs")).unwrap();
        assert!(script.contains("$minBuild = 26300"));
        assert!(script.contains("'/auto', 'upgrade', '/quiet'") && script.contains("'/noreboot'"));
        assert!(script.contains("O=Microsoft Corporation"));
        assert!(setup_script(Path::new(r"C:\it's\x.iso"), Path::new(r"C:\media"), 26300, "en-GB", Path::new(r"C:\logs")).is_err());
        assert!(setup_script(Path::new(r"C:\x.iso"), Path::new(r"C:\it's"), 26300, "en-GB", Path::new(r"C:\logs")).is_err());
        assert!(setup_script(Path::new(r"C:\x.iso"), Path::new(r"C:\media"), 26300, "en-GB'; rm", Path::new(r"C:\logs")).is_err());
    }

    /// IP-1154: setup runs from the copy, with the ISO dismounted first, so BitLocker never sees a bootable DVD while
    /// setup reseals it. setup.exe is checked on the ISO and again on the copy that runs.
    #[test]
    fn setup_runs_from_the_copy_with_the_iso_dismounted() {
        let script = setup_script(Path::new(r"C:\state\repair-media\windows-26300-en-GB-1a2b3c4d5e6f.iso"), Path::new(r"C:\state\repair-media\setup-media"), 26300, "en-GB", Path::new(r"C:\state\repair-media\setup-logs")).unwrap();
        let at = |text: &str| script.find(text).unwrap_or_else(|| panic!("{text} is not in the script"));
        assert!(script.contains(r"$media = 'C:\state\repair-media\setup-media'"));
        let copy = at("robocopy $root $media /E ");
        let dismount = at("try { Dismount-DiskImage");
        let from_copy = at("$setup = Join-Path $media 'setup.exe'");
        let start = at("Start-Process -FilePath $setup");
        assert!(at("Mount-DiskImage") < copy && copy < dismount && dismount < from_copy && from_copy < start, "{script}");
        // The image checks are made on the mounted ISO, before the copy; the signature check again on the copy.
        assert!(at("Get-WindowsImage") < copy);
        assert_eq!(script.matches("Get-AuthenticodeSignature -LiteralPath $setup").count(), 2);
        let setup_check = script.rfind("Get-AuthenticodeSignature -LiteralPath $setup").unwrap();
        assert!(setup_check > from_copy && setup_check < start);
        // `$mounted` cleared, so `finally` has nothing left to dismount, and a failed copy or dismount is exit 3.
        assert!(at("$mounted = $null\n    $setup = Join-Path $media") > dismount);
        assert!(script.contains("(robocopy exit $LASTEXITCODE)\"; exit 3") && script.contains("could not dismount the ISO: $($_.Exception.Message)\"; exit 3"));
        // Robocopy's 1 to 7 are successes (1: files copied); only 8 and above failed. `-ne 0` would fail every go.
        assert!(script.contains("if ($LASTEXITCODE -ge 8) {"), "{script}");
        // BitLocker is never touched before or during setup: only `after_setup` suspends it.
        assert!(!script.contains("BitLocker"));
    }

    /// IP-1154 (K2): after setup's exit-code check and before the script ends (which is what reports the run staged), boot-start
    /// drivers setup left out of NewOS are copied in. Nothing is overwritten, and only Start 0 is looked at.
    #[test]
    fn the_boot_driver_step_comes_after_setups_exit_check_and_never_overwrites() {
        let script = setup_script(Path::new(r"C:\s\x.iso"), Path::new(r"C:\s\setup-media"), 26300, "en-GB", Path::new(r"C:\s\setup-logs")).unwrap();
        let at = |text: &str| script.find(text).unwrap_or_else(|| panic!("{text} is not in the script"));
        let exit_check = at("if ($process.ExitCode -eq 0 -or $process.ExitCode -eq 3) {");
        let step = at("$newOs = Join-Path $env:SystemDrive");
        let done = at("        exit 0\n    }\n    exit 1");
        assert!(at("Start-Process -FilePath $setup") < exit_check && exit_check < step && step < done, "{script}");
        assert!(script.contains("$values.Start -ne 0"), "Start 0 only");
        assert!(script.contains("-Path $folder") && script.contains("Test-Path -LiteralPath $target) { [void]$results.Add([ordered]@{ file = $rel; result = 'present'"));
        assert!(!script.contains("-Force"), "never -Force on an existing target");
        assert!(script.contains("Get-FileHash") && script.contains("boot-drivers.json"));
        // A failure inside the step is its own try/catch: setup has staged, so the script still ends 0.
        assert!(script.contains("the boot-driver step failed"));
    }

    fn driver(file: &str, result: &str) -> BootDriver {
        BootDriver { file: file.into(), result: result.into(), reason: None }
    }

    #[test]
    fn boot_drivers_json_reaches_the_note_and_the_rollback_reason() {
        let dir = std::env::temp_dir().join(format!("kintsugi-boot-drivers-test-{}", std::process::id()));
        let _ = fs::remove_dir_all(&dir);
        fs::create_dir_all(&dir).unwrap();
        let file = dir.join("boot-drivers.json");
        // PowerShell's own shapes: a BOM, several entries, and a single one that is an object, not an array.
        fs::write(
            &file,
            "\u{feff}[{\"file\":\"System32\\\\drivers\\\\CrowdStrike\\\\CSBoot.sys\",\"result\":\"copied\",\"reason\":\"\"},\
             {\"file\":\"System32\\\\drivers\\\\a.sys\",\"result\":\"present\",\"reason\":\"\"},\
             {\"file\":\"System32\\\\drivers\\\\b.sys\",\"result\":\"failed\",\"reason\":\"x\"},\
             {\"file\":\"System32\\\\drivers\\\\c.sys\",\"result\":\"skipped\",\"reason\":null}]",
        )
        .unwrap();
        let read = read_boot_drivers(&file);
        assert_eq!(read.len(), 2, "present and skipped are not kept: {read:?}");
        let suspects = Suspects { boot_drivers: read, ..Suspects::default() };
        assert_eq!(suspects.words().as_deref(), Some(r"copied CrowdStrike\CSBoot.sys into the new Windows, b.sys missing from the new Windows"));
        assert_eq!(
            staged_note("an in-place repair install is staged", &suspects),
            r"an in-place repair install is staged; setup's log: copied CrowdStrike\CSBoot.sys into the new Windows, b.sys missing from the new Windows"
        );

        // A single object, an empty array, a missing file and rubbish all read cleanly.
        fs::write(&file, r#"{"file":"System32\\drivers\\z.sys","result":"copied","reason":""}"#).unwrap();
        assert_eq!(read_boot_drivers(&file).len(), 1);
        fs::write(&file, "[]").unwrap();
        assert!(read_boot_drivers(&file).is_empty());
        assert_eq!(Suspects::default().words(), None, "an empty array adds no text");
        assert_eq!(Suspects { boot_drivers: vec![driver("System32\\drivers\\a.sys", "present")], ..Suspects::default() }.words(), None);
        fs::write(&file, "not json").unwrap();
        assert!(read_boot_drivers(&file).is_empty());
        let _ = fs::remove_dir_all(&dir);
        assert!(read_boot_drivers(&file).is_empty());
    }

    #[test]
    fn a_driver_the_step_could_not_copy_is_named_in_the_rollback_reason_but_a_copied_one_is_not() {
        let logs = std::env::temp_dir().join(format!("kintsugi-setup-logs-bootdrv-test-{}", std::process::id()));
        let _ = fs::remove_dir_all(&logs);
        fs::create_dir_all(logs.join("Rollback")).unwrap();
        fs::write(logs.join(r"Rollback\setupact.log"), "x MOUPG  SetupHost: Reporting post reboot event -> [0xC1900101, 0x20017]\r\n").unwrap();
        let failed = Suspects { boot_drivers: vec![driver(r"System32\drivers\CrowdStrike\CSBoot.sys", "failed")], ..Suspects::default() };
        let reason = rollback_reason(&logs, &failed, None).unwrap();
        let copied = Suspects { boot_drivers: vec![driver(r"System32\drivers\CrowdStrike\CSBoot.sys", "copied")], ..Suspects::default() };
        let said_copied = rollback_reason(&logs, &copied, None).unwrap();
        let _ = fs::remove_dir_all(&logs);
        assert!(reason.contains(r", and CrowdStrike\CSBoot.sys missing from the new Windows (setup's logs: "), "{reason}");
        assert!(!said_copied.contains("missing"), "{said_copied}");
    }

    /// Runs the real PowerShell function: `real_windows` so a run without PowerShell (Wine) skips it.
    #[cfg(windows)]
    mod real_windows {
        use super::*;

        fn resolve(image_path: &str) -> String {
            let script = format!("{RESOLVE_DRIVER_PATH_PS}\n$r = Get-DriverRelativePath '{image_path}' 'C:\\Windows'\nif ($r) {{ $r }} else {{ 'NULL' }}");
            let output = crate::os_update::run_powershell_within(&script, std::time::Duration::from_secs(60)).unwrap();
            String::from_utf8_lossy(&output.stdout).trim().to_string()
        }

        /// Both BitLocker passes parse with PowerShell's own parser (no run).
        #[test]
        fn the_bitlocker_scripts_parse() {
            for (name, script) in [("suspend", SUSPEND_BITLOCKER_SCRIPT), ("resume", RESUME_BITLOCKER_SCRIPT)] {
                let file = std::env::temp_dir().join(format!("kintsugi-repair-bitlocker-{name}-parse-{}.ps1", std::process::id()));
                std::fs::write(&file, script).unwrap();
                let check = format!(
                    "$e = $null; [void][System.Management.Automation.Language.Parser]::ParseFile('{}', [ref]$null, [ref]$e); if ($e.Count -eq 0) {{ 'OK' }} else {{ $e | Out-String }}",
                    file.display()
                );
                let output = crate::os_update::run_powershell_within(&check, std::time::Duration::from_secs(60)).unwrap();
                let _ = std::fs::remove_file(&file);
                assert_eq!(String::from_utf8_lossy(&output.stdout).trim(), "OK", "{name}");
            }
        }

        #[test]
        fn the_vendor_folder_test_passes_csboot_and_skips_wesp() {
            let run = |rel: &str| {
                let script = format!("{RESOLVE_DRIVER_PATH_PS}\nTest-InVendorFolder '{rel}'");
                let output = crate::os_update::run_powershell_within(&script, std::time::Duration::from_secs(60)).unwrap();
                String::from_utf8_lossy(&output.stdout).trim().to_string()
            };
            assert_eq!(run(r"System32\drivers\CrowdStrike\CSBoot.sys"), "True");
            assert_eq!(run(r"system32\DRIVERS\Vendor\a.sys"), "True");
            assert_eq!(run(r"System32\drivers\wesp.sys"), "False");
            assert_eq!(run(r"System32\drivers\wesp_elam.sys"), "False");
            assert_eq!(run(""), "False");
        }

        #[test]
        fn only_defenders_wd_folder_is_a_defender_driver() {
            let run = |rel: &str| {
                let script = format!("{RESOLVE_DRIVER_PATH_PS}\nTest-DefenderDriver '{rel}'");
                let output = crate::os_update::run_powershell_within(&script, std::time::Duration::from_secs(60)).unwrap();
                String::from_utf8_lossy(&output.stdout).trim().to_string()
            };
            assert_eq!(run(r"System32\drivers\wd\WdBoot.sys"), "True");
            assert_eq!(run(r"system32\DRIVERS\WD\WdFilter.sys"), "True");
            for other in [r"System32\drivers\wdfilter.sys", r"System32\drivers\wesp.sys", r"System32\drivers\CrowdStrike\CSBoot.sys", r"System32\drivers\wdx\a.sys", ""] {
                assert_eq!(run(other), "False", "{other}");
            }
        }

        #[test]
        fn only_the_exact_microsoft_windows_signer_is_a_windows_component() {
            let run = |name: &str| {
                let script = format!("{RESOLVE_DRIVER_PATH_PS}\nTest-WindowsComponent '{name}'");
                let output = crate::os_update::run_powershell_within(&script, std::time::Duration::from_secs(60)).unwrap();
                String::from_utf8_lossy(&output.stdout).trim().to_string()
            };
            assert_eq!(run("Microsoft Windows"), "True");
            for other in ["Microsoft Windows Hardware Compatibility Publisher", "Microsoft Windows Early Launch Anti-malware Publisher", "Microsoft Windows Publisher", "microsoft windows", "CrowdStrike, Inc.", ""] {
                assert_eq!(run(other), "False", "{other}");
            }
        }

        /// The live wesp.sys, where CI's Windows image has one: its signer reads as a Windows component through the same call the step makes.
        #[test]
        fn the_live_wesp_driver_is_a_windows_component_when_present() {
            let wesp = std::path::Path::new(r"C:\Windows\System32\drivers\wesp.sys");
            if !wesp.exists() {
                return;
            }
            let script = format!(
                "{RESOLVE_DRIVER_PATH_PS}\n$s = Get-AuthenticodeSignature -LiteralPath '{}'\nTest-WindowsComponent $s.SignerCertificate.GetNameInfo('SimpleName', $false)",
                wesp.display()
            );
            let output = crate::os_update::run_powershell_within(&script, std::time::Duration::from_secs(60)).unwrap();
            assert_eq!(String::from_utf8_lossy(&output.stdout).trim(), "True");
        }

        #[test]
        fn the_three_image_path_forms_resolve_and_anything_else_is_skipped() {
            let want = r"System32\drivers\CrowdStrike\CSBoot.sys";
            assert_eq!(resolve(r"\SystemRoot\System32\drivers\CrowdStrike\CSBoot.sys"), want);
            assert_eq!(resolve(r"System32\drivers\CrowdStrike\CSBoot.sys"), want);
            assert_eq!(resolve(r"\??\C:\Windows\System32\drivers\CrowdStrike\CSBoot.sys"), want);
            assert_eq!(resolve(r"\??\c:\WINDOWS\system32\DRIVERS\CrowdStrike\CSBoot.sys"), r"system32\DRIVERS\CrowdStrike\CSBoot.sys");
            assert_eq!(resolve(r"\SystemRoot\System32\notepad.exe"), "NULL");
            assert_eq!(resolve(r"\??\D:\Windows\System32\drivers\a.sys"), "NULL");
            assert_eq!(resolve(r"\SystemRoot\System32\drivers\..\evil.sys"), "NULL");
            assert_eq!(resolve(r"\SystemRoot\System32\drivers\"), "NULL");
            assert_eq!(resolve(""), "NULL");
        }
    }

    #[test]
    fn the_space_check_counts_the_copy_setup_runs_from() {
        let iso = 7u64 << 30;
        assert_eq!(space_needed(iso, 0), iso + iso + SETUP_HEADROOM_BYTES, "nothing downloaded: the ISO, its copy and setup's room");
        assert_eq!(space_needed(iso, 3 << 30), (4u64 << 30) + iso + SETUP_HEADROOM_BYTES, "a partial download");
        assert_eq!(space_needed(iso, iso), iso + SETUP_HEADROOM_BYTES, "already downloaded: the copy still needs room");
    }

    /// The lines from the first PC to roll back (3 Dec 2026). The reseal line's message is as read from screenshots of
    /// its setuperr.log; the copy-failure lines are its setupact.log's, also in `a_rollback_is_named_from_setups_own_logs`.
    const RESEAL_FAILED: &str = "2026-12-03 14:39:26, Error                 CUpdateBootCode::DoExecute: The TPM reseal failed, the error code is 0x80310030 and output flag is 0x0";
    const CSBOOT_NOT_COPIED: &str = r"2026-12-03 14:39:18, Info SP SPValidateMigratedServices: validating presence of binary file: C:\$WINDOWS.~BT\NewOS\Windows\System32\drivers\CrowdStrike\CSBoot.sys
2026-12-03 14:39:18, Info SP pSPCopyFile: Failed to open destination file \\?\C:\$WINDOWS.~BT\NewOS\Windows\System32\drivers\CrowdStrike\CSBoot.sys. Error: 0x80070003";
    /// Neighbours that must not match. Their wording is made up, apart from the SPValidateMigratedServices line's form.
    const CLEAN: &str = "2026-12-03 14:39:26, Info                  CUpdateBootCode::DoExecute: TPM reseal done\r\n\
                         2026-12-03 14:39:32, Info                  BFSVC: Boot files updated\r\n\
                         2026-12-03 14:39:18, Info SP SPValidateMigratedServices: validating presence of binary file: C:\\$WINDOWS.~BT\\NewOS\\Windows\\System32\\drivers\\example.sys";

    #[test]
    fn setups_log_names_a_failed_tpm_reseal_and_a_driver_it_could_not_copy() {
        let both = suspects_in(&format!("{RESEAL_FAILED}\r\n{CSBOOT_NOT_COPIED}"));
        assert_eq!(both.reseal_failed.as_deref(), Some("0x80310030"));
        assert_eq!(both.uncopied, vec![r"CrowdStrike\CSBoot.sys".to_string()]);
        assert_eq!(both.words().as_deref(), Some(r"TPM reseal failed 0x80310030, CrowdStrike\CSBoot.sys not copied"));

        let reseal = suspects_in(RESEAL_FAILED);
        assert_eq!((reseal.reseal_failed.as_deref(), reseal.uncopied.len()), (Some("0x80310030"), 0));
        let csboot = suspects_in(CSBOOT_NOT_COPIED);
        assert_eq!((csboot.reseal_failed, csboot.uncopied.len()), (None, 1));

        assert_eq!(suspects_in(CLEAN), Suspects::default(), "a clean log gives neither");
        assert_eq!(suspects_in(CLEAN).words(), None);
        // A reseal line with no readable code still counts.
        assert_eq!(suspects_in("x: The TPM reseal failed, the error code is unknown").reseal_failed.as_deref(), Some(""));
        assert_eq!(suspects_in("x: The TPM reseal failed").words().as_deref(), Some("TPM reseal failed"));
    }

    /// Decided 11 Dec 2026: BitLocker is suspended only once setup's own log says the TPM reseal failed.
    #[test]
    fn bitlocker_is_suspended_only_after_setups_log_shows_the_reseal_failed() {
        // A clean log, or only a driver left uncopied: never suspended.
        assert_eq!(after_setup(CLEAN, None, || panic!("suspended on a clean log")).bitlocker, None);
        assert_eq!(after_setup(CSBOOT_NOT_COPIED, None, || panic!("suspended without a reseal failure")).bitlocker, None);

        let mut asked = 0;
        let staged = after_setup(&format!("{RESEAL_FAILED}\n{CSBOOT_NOT_COPIED}"), None, || {
            asked += 1;
            Ok(true)
        });
        assert_eq!(asked, 1);
        assert_eq!(staged.bitlocker.as_deref(), Some("BitLocker suspended for two restarts"));
        let note = staged_note("an in-place repair install is staged and waiting for a restart", &staged);
        assert_eq!(
            note,
            r"an in-place repair install is staged and waiting for a restart; setup's log: TPM reseal failed 0x80310030 (BitLocker suspended for two restarts), CrowdStrike\CSBoot.sys not copied"
        );

        // A suspend that fails is said, and the repair goes on staged.
        let failed = after_setup(RESEAL_FAILED, None, || anyhow::bail!("Suspend-BitLocker: access denied"));
        assert_eq!(failed.bitlocker.as_deref(), Some("BitLocker could not be suspended"));
        assert!(staged_note("x", &failed).ends_with("TPM reseal failed 0x80310030 (BitLocker could not be suspended)"));
        assert_eq!(after_setup(RESEAL_FAILED, None, || Ok(false)).bitlocker.as_deref(), Some("BitLocker was not on"));
        // Nothing found: the note is as before, which OperatingSystemUpdateFailure.cs matches.
        assert_eq!(staged_note("an in-place repair install is staged and waiting for a restart", &Suspects::default()), "an in-place repair install is staged and waiting for a restart");
    }

    #[test]
    fn a_rollback_reason_names_the_reseal_from_before_the_restart_when_the_copied_logs_do_not() {
        let logs = std::env::temp_dir().join(format!("kintsugi-setup-logs-reseal-test-{}", std::process::id()));
        let _ = fs::remove_dir_all(&logs);
        fs::create_dir_all(logs.join("Rollback")).unwrap();
        fs::write(logs.join(r"Rollback\setupact.log"), "x MOUPG  SetupHost: Reporting post reboot event -> [0xC1900101, 0x20017]\r\n").unwrap();
        let staged = after_setup(&format!("{RESEAL_FAILED}\n{CSBOOT_NOT_COPIED}"), None, || Ok(true));
        let from_staging = rollback_reason(&logs, &staged, None).unwrap();
        // Setup's own copied error log says it too.
        fs::create_dir_all(logs.join("Panther")).unwrap();
        fs::write(logs.join(r"Panther\setuperr.log"), RESEAL_FAILED).unwrap();
        let from_copied = rollback_reason(&logs, &Suspects::default(), None).unwrap();
        let _ = fs::remove_dir_all(&logs);
        assert!(
            from_staging.starts_with(r"Windows rolled it back after the restart, setup result 0xC1900101-0x20017, TPM reseal failed 0x80310030 (BitLocker suspended for two restarts), and setup could not copy CrowdStrike\CSBoot.sys into the new Windows (setup's logs: "),
            "{from_staging}"
        );
        assert!(from_copied.starts_with("Windows rolled it back after the restart, setup result 0xC1900101-0x20017, TPM reseal failed 0x80310030 (setup's logs: "), "{from_copied}");
    }

    /// What the server's CrowdStrike repair route waits on (IP-1342): the outcome is kept when a repair install ends, a "gave up"
    /// that is only the same wait said again keeps its first time, and a new request lets it be recorded afresh.
    #[test]
    fn how_a_repair_install_ended_is_reported_for_the_server() {
        let mut state = State::default();
        assert_eq!(report_of(&state), None, "idle with no history says nothing");

        state.stage = Stage::Wanted;
        state.requested_at = Some(100);
        assert_eq!(report_of(&state), Some(Report { stage: "wanted", outcome: None, outcome_utc: None }));

        state.settled = Some(Settled { kind: SettledKind::GaveUp, at: 150 });
        state.settle(SettledKind::GaveUp);
        assert_eq!(state.settled.unwrap().at, 150, "the same wait said again is not a new outcome");
        state.requested_at = Some(200);
        state.settle(SettledKind::GaveUp);
        assert!(state.settled.unwrap().at >= 200, "a new request is recorded afresh");

        state.settled = Some(Settled { kind: SettledKind::Repaired, at: 1_766_000_000 });
        state.stage = Stage::Idle;
        let report = report_of(&state).unwrap();
        assert_eq!((report.stage, report.outcome), ("idle", Some("repaired")));
        assert_eq!(report.outcome_utc.as_deref(), Some("2025-12-17T19:33:20Z"));

        state.stage = Stage::Idle;
        state.refuse("abc".into(), "setup exit code 0xC1900208".into());
        assert_eq!(report_of(&state).unwrap().outcome, Some("gaveUp"), "a refusal is a give-up");
    }

    #[test]
    fn removing_the_media_deletes_the_copy_and_keeps_setups_logs() {
        let folder = std::env::temp_dir().join(format!("kintsugi-repair-media-test-{}", std::process::id()));
        let _ = fs::remove_dir_all(&folder);
        fs::create_dir_all(folder.join(r"setup-media\sources")).unwrap();
        fs::create_dir_all(folder.join(r"setup-logs\Panther")).unwrap();
        for file in ["windows-26300-en-GB-1a2b3c4d5e6f.iso", "windows-26300-en-GB-1a2b3c4d5e6f.iso.partial", r"setup-media\setup.exe", r"setup-media\sources\install.wim", r"setup-logs\Panther\setupact.log"] {
            fs::write(folder.join(file), "x").unwrap();
        }
        // Read-only, as files copied from an ISO are when robocopy's /A-:R is missing.
        let wim = folder.join(r"setup-media\sources\install.wim");
        let mut permissions = fs::metadata(&wim).unwrap().permissions();
        permissions.set_readonly(true);
        fs::set_permissions(&wim, permissions).unwrap();

        remove_media_in(&folder);
        let left: Vec<bool> = ["setup-media", "windows-26300-en-GB-1a2b3c4d5e6f.iso", "windows-26300-en-GB-1a2b3c4d5e6f.iso.partial", r"setup-logs\Panther\setupact.log"]
            .iter()
            .map(|path| folder.join(path).exists())
            .collect();
        let _ = fs::remove_dir_all(&folder);
        assert_eq!(left, vec![false, false, false, true]);
    }

    /// IP-1154 K5: staging keeps the ISO's copy (setup applies the image from it after the restart); an abandoned staging and a
    /// settled outcome remove it. Points `ProgramData` at a temp folder for the call, so the lock keeps other such tests out.
    #[test]
    fn staging_keeps_the_media_and_a_settled_or_abandoned_run_removes_them() {
        use std::sync::Mutex;
        static ENV: Mutex<()> = Mutex::new(());
        let _lock = ENV.lock().unwrap_or_else(|e| e.into_inner());
        let root = std::env::temp_dir().join(format!("kintsugi-repair-staged-media-test-{}", std::process::id()));
        let previous = std::env::var_os("ProgramData");
        let _ = fs::remove_dir_all(&root);
        let media = root.join(r"Kintsugi\kintsugi-agent\repair-media");
        let fill = || {
            let _ = fs::remove_dir_all(&media);
            fs::create_dir_all(media.join(r"setup-media\sources")).unwrap();
            fs::create_dir_all(media.join("setup-logs")).unwrap();
            for file in ["windows-26300-en-GB-1a2b3c4d5e6f.iso", r"setup-media\sources\install.wim", r"setup-logs\boot-drivers.json"] {
                fs::write(media.join(file), "x").unwrap();
            }
        };
        let present = || ["windows-26300-en-GB-1a2b3c4d5e6f.iso", r"setup-media\sources\install.wim", r"setup-logs\boot-drivers.json"].map(|f| media.join(f).exists());
        let staged = || Outcome::Staged { sha256: "a".into(), started: 1, install_date_before: 2, suspects: Suspects::default() };
        std::env::set_var("ProgramData", &root);

        fill();
        finish(Ok(staged()));
        let repair_staged = present();
        fill();
        finish_upgrade(&mut State { purpose: Purpose::Upgrade, ..State::default() }, Ok(staged()));
        let upgrade_staged = present();
        fill();
        finish(Ok(Outcome::CopyFailed("could not copy the ISO".into())));
        let abandoned = present();
        fill();
        remove_media();
        let settled = present();

        match previous {
            Some(value) => std::env::set_var("ProgramData", value),
            None => std::env::remove_var("ProgramData"),
        }
        let _ = fs::remove_dir_all(&root);
        assert_eq!(repair_staged, [true, true, true], "a staged repair keeps the ISO's copy");
        assert_eq!(upgrade_staged, [true, true, true], "a staged upgrade keeps it too");
        assert_eq!(abandoned, [false, false, true], "an abandoned staging removes the media, keeps the logs");
        assert_eq!(settled, [false, false, true], "a settled outcome removes the media, keeps the logs");
    }

    /// A run that started at 09:30 on 11 Dec, and the lines its setup wrote, none of them a reseal failure.
    const STARTED: &str = "2026-12-11 09:30:00";
    const CLEAN_TAIL: &str = "2026-12-11 10:05:12, Info                  CUpdateBootCode::DoExecute: TPM reseal done\r\n\
                              2026-12-11 10:05:18, Info                  BFSVC: Boot files updated";

    /// The review of 11 Dec 2026: the Panther logs outlive a run (the 3 Dec reseal line was still there on 8 Dec), so an
    /// earlier run's line must neither suspend BitLocker nor be named as this run's, before the restart or after it.
    #[test]
    fn an_earlier_runs_reseal_failure_suspends_nothing_and_is_not_named_as_this_runs() {
        let staged = after_setup(&format!("{RESEAL_FAILED}\r\n{CSBOOT_NOT_COPIED}\r\n{CLEAN_TAIL}"), Some(STARTED), || panic!("suspended on an earlier run's line"));
        assert_eq!(staged, Suspects::default());
        let note = "an in-place repair install is staged and waiting for a restart";
        assert_eq!(staged_note(note, &staged), note);

        // After a rollback, the logs /copylogs saved get the same cut-off.
        let logs = std::env::temp_dir().join(format!("kintsugi-setup-logs-since-test-{}", std::process::id()));
        let _ = fs::remove_dir_all(&logs);
        fs::create_dir_all(logs.join("Rollback")).unwrap();
        fs::create_dir_all(logs.join("Panther")).unwrap();
        fs::write(logs.join(r"Rollback\setupact.log"), "2026-12-12 08:01:02, Info MOUPG  SetupHost: Reporting post reboot event -> [0xC1900101, 0x20017]\r\n").unwrap();
        fs::write(logs.join(r"Panther\setuperr.log"), format!("{RESEAL_FAILED}\r\n{CLEAN_TAIL}")).unwrap();
        let reason = rollback_reason(&logs, &staged, Some(STARTED));
        // A state saved before the start was kept reads every line, as before.
        let unbounded = rollback_reason(&logs, &Suspects::default(), None);
        let _ = fs::remove_dir_all(&logs);
        let reason = reason.unwrap();
        assert!(reason.starts_with("Windows rolled it back after the restart, setup result 0xC1900101-0x20017 (setup's logs: "), "{reason}");
        assert!(unbounded.unwrap().contains("TPM reseal failed 0x80310030"));
    }

    #[test]
    fn a_reseal_failure_stamped_from_the_runs_start_on_counts() {
        let this_run = RESEAL_FAILED.replace("2026-12-03 14:39:26", "2026-12-11 10:05:20");
        let mut asked = 0;
        let staged = after_setup(&format!("{RESEAL_FAILED}\r\n{CLEAN_TAIL}\r\n{this_run}"), Some(STARTED), || {
            asked += 1;
            Ok(true)
        });
        assert_eq!(asked, 1);
        assert_eq!(staged_note("x", &staged), "x; setup's log: TPM reseal failed 0x80310030 (BitLocker suspended for two restarts)");
        // The very second the run started counts; a line with no stamp of its own does not.
        let at_start = RESEAL_FAILED.replace("2026-12-03 14:39:26", STARTED);
        assert_eq!(suspects_in(&lines_since(&at_start, Some(STARTED))).reseal_failed.as_deref(), Some("0x80310030"));
        assert_eq!(lines_since("x: The TPM reseal failed\r\nx MOUPG  SetupHost: Reporting post reboot event -> [0xC1900101, 0x20017]", Some(STARTED)), "");
    }

    #[test]
    fn three_failed_copies_in_a_row_stop_the_retries_and_one_that_completes_starts_the_count_again() {
        let mut state = State::default();
        assert!(!state.count_copy(true));
        assert!(!state.count_copy(true));
        assert!(!state.count_copy(false), "a go that got past the copy");
        assert_eq!(state.copy_failures, 0);
        assert!(!state.count_copy(true));
        assert!(!state.count_copy(true));
        assert!(state.count_copy(true), "the third in a row");
        // What the note says when it stops.
        let said = r"could not copy the ISO to C:\state\repair-media\setup-media (robocopy exit 8)";
        assert_eq!(
            copy_failed_words(said),
            r"copying Kintsugi's Windows ISO for setup failed 3 times in a row (could not copy the ISO to C:\state\repair-media\setup-media (robocopy exit 8)), so it is not retried hourly"
        );
    }

    /// Roman's review of #374: the BitLocker cmdlets go through the file runner, as `bitlocker.rs` does, never inline.
    #[test]
    fn suspend_runs_from_its_own_file_never_inline() {
        crate::os_update::assert_runs_from_its_own_file(
            &config::repair_bitlocker_suspend_script_path(),
            "repair-bitlocker-suspend.ps1",
            SUSPEND_BITLOCKER_SCRIPT,
        );
        let source = include_str!("repair_install.rs").replace("\r\n", "\n");
        let body = crate::os_update::function_body(&source, "\nfn suspend_bitlocker() -> Result<bool> {");
        assert!(body.contains("run_powershell_file_within("), "{body}");
        assert!(body.contains("&config::repair_bitlocker_suspend_script_path(),\n        SUSPEND_BITLOCKER_SCRIPT,"), "{body}");
        assert!(!body.contains(concat!("run_powershell", "_within(")), "inline runner");
    }

    #[test]
    fn resume_runs_from_its_own_file_never_inline() {
        crate::os_update::assert_runs_from_its_own_file(
            &config::repair_bitlocker_resume_script_path(),
            "repair-bitlocker-resume.ps1",
            RESUME_BITLOCKER_SCRIPT,
        );
        let source = include_str!("repair_install.rs").replace("\r\n", "\n");
        let body = crate::os_update::function_body(&source, "\nfn resume_bitlocker() -> Result<bool> {");
        assert!(body.contains("run_powershell_file_within("), "{body}");
        assert!(body.contains("&config::repair_bitlocker_resume_script_path(),\n        RESUME_BITLOCKER_SCRIPT,"), "{body}");
        assert!(!body.contains(concat!("run_powershell", "_within(")), "inline runner");
    }

    /// The result is the marker line, not the exit code: under `-File` exit 0 proves nothing.
    #[test]
    fn the_suspend_result_comes_from_its_marker_line() {
        assert!(suspend_result(true, "SUSPENDED\r\n", "").unwrap());
        assert!(!suspend_result(true, "NOT-ON\r\n", "").unwrap());
        assert!(suspend_result(true, "\u{feff}SUSPENDED\r\n", "").unwrap());
        assert!(!suspend_result(true, "\u{feff}NOT-ON\r\n", "").unwrap());
        assert!(suspend_result(true, "", "").unwrap_err().to_string().contains("no result line"));
        assert!(suspend_result(true, "something else\r\n", "warning").is_err());
        assert!(suspend_result(true, "NOT-SUSPENDED", "").is_err(), "only a whole line counts");
        let failed = suspend_result(false, " access denied \r\n", " boom ").unwrap_err().to_string();
        assert_eq!(failed, "access denied boom");
        assert!(suspend_result(false, "SUSPENDED", "").is_err(), "a failed exit is an error whatever it printed");
        for line in ["throw 'protection is still on after Suspend-BitLocker'", "'SUSPENDED'"] {
            assert!(SUSPEND_BITLOCKER_SCRIPT.contains(line), "{line}");
        }
    }

    #[test]
    fn the_resume_result_comes_from_its_marker_line() {
        assert!(resume_result(true, "RESUMED\r\n", "").unwrap());
        assert!(!resume_result(true, "NOTHING\r\n", "").unwrap());
        assert!(resume_result(true, "\u{feff}RESUMED\r\n", "").unwrap());
        assert!(!resume_result(true, "\u{feff}NOTHING\r\n", "").unwrap());
        assert!(resume_result(true, "", "").unwrap_err().to_string().contains("no result line"));
        assert!(resume_result(true, "something else\r\n", "").is_err());
        assert_eq!(resume_result(false, "x", "y").unwrap_err().to_string(), "x y");
        for line in ["throw 'protection is still off after Resume-BitLocker'", "'RESUMED'"] {
            assert!(RESUME_BITLOCKER_SCRIPT.contains(line), "{line}");
        }
    }

    /// The 10:46 decision on IP-1154: after the restart, BitLocker goes back on if this run suspended it and it is still off,
    /// as `maker_bios::tick` does.
    #[test]
    fn bitlocker_is_turned_back_on_after_the_restart_only_if_this_run_suspended_it() {
        // Not suspended by this run (a clean log, protection not on, a suspend that failed): never touched.
        for bitlocker in [None, Some("BitLocker was not on"), Some("BitLocker could not be suspended")] {
            let suspects = Suspects { reseal_failed: Some("0x80310030".into()), bitlocker: bitlocker.map(Into::into), ..Suspects::default() };
            assert_eq!(bitlocker_after_restart(&suspects, || panic!("resumed after {bitlocker:?}")), None);
        }
        let suspended = after_setup(RESEAL_FAILED, None, || Ok(true));
        let mut asked = 0;
        let said = bitlocker_after_restart(&suspended, || {
            asked += 1;
            Ok(true)
        });
        assert_eq!(asked, 1);
        assert!(said.unwrap().ends_with("was still off after the restart, so it was turned back on"));
        // Already back on, by Windows' own count of restarts: nothing to say.
        assert_eq!(bitlocker_after_restart(&suspended, || Ok(false)), None);
        assert!(bitlocker_after_restart(&suspended, || anyhow::bail!("access denied")).unwrap().contains("could not be turned back on after the restart: access denied"));
    }

    /// IP-1334: a setup that is not Kintsugi's own holds the repair install back; a failed listing does too.
    #[test]
    fn a_setup_already_running_makes_the_repair_install_wait() {
        let proc = |pid: u32, image: &str| (pid, image.to_string());
        let calm = Ok(vec![proc(4, r"c:\windows\system32\svchost.exe"), proc(9, r"c:\program files\kintsugi\agent.exe")]);
        assert_eq!(other_setup_running(calm, &[]), None);
        for image in [r"c:\$windows.~bt\sources\setuphost.exe", r"C:\Windows\System32\SetupHost.EXE", r"c:\windows\uus\amd64\setupprep.exe", r"c:\x\setupprep.exe"] {
            let said = other_setup_running(Ok(vec![proc(7, image)]), &[]);
            assert_eq!(said.as_deref(), Some("Windows setup is already running on this PC"), "{image}");
        }
        assert_eq!(other_setup_running(Ok(vec![proc(7, r"c:\x\setuphost.exe")]), &[7]), None, "a child this agent started");
        assert!(other_setup_running(Ok(vec![proc(7, r"c:\x\setuphost.exe"), proc(8, r"c:\y\setupprep.exe")]), &[7]).is_some(), "another beside it");
        assert!(other_setup_running(Ok(vec![proc(7, r"c:\x\mysetuphost.exe.bak")]), &[]).is_none(), "not a look-alike");
        assert!(other_setup_running(Err("EnumProcesses failed".into()), &[]).is_some_and(|text| text.contains("could not tell")));
    }

    /// IP-1334: Defender's `drivers\wd\` boot drivers are copied though Microsoft-signed; everything else stays as it was.
    #[test]
    fn the_boot_driver_step_also_copies_defenders_wd_folder() {
        assert!(RESOLVE_DRIVER_PATH_PS.contains("function Test-DefenderDriver"));
        assert!(RESOLVE_DRIVER_PATH_PS.contains(r"'System32\drivers\wd\'"));
        let exempt = "-and -not (Test-DefenderDriver $rel)";
        assert!(BOOT_DRIVERS_PS.contains(exempt));
        // Still after the signature check and before anything is copied; the folder test, SHA-256 check and never-overwrite stay.
        assert!(BOOT_DRIVERS_PS.find("$driverSignature.Status -ne 'Valid'").unwrap() < BOOT_DRIVERS_PS.find(exempt).unwrap());
        assert!(BOOT_DRIVERS_PS.find(exempt).unwrap() < BOOT_DRIVERS_PS.find("Copy-Item").unwrap());
        assert!(BOOT_DRIVERS_PS.contains("Test-InVendorFolder $rel") && BOOT_DRIVERS_PS.contains("Get-FileHash"));
        assert!(BOOT_DRIVERS_PS.contains("if (Test-Path -LiteralPath $target) {"), "never overwritten");
        assert!(!BOOT_DRIVERS_PS.contains("-Force") && !BOOT_DRIVERS_PS.contains("wesp") && !BOOT_DRIVERS_PS.contains("WinSetupMon"));
    }

    /// IP-1154: only a driver in a vendor folder below `System32\drivers` is carried into the new Windows. Asserts the script
    /// text; `real_windows::the_vendor_folder_test_passes_csboot_and_skips_wesp` runs the function for real.
    #[test]
    fn the_boot_driver_step_copies_only_from_a_vendor_folder() {
        assert!(BOOT_DRIVERS_PS.contains("Test-InVendorFolder $rel"));
        assert!(BOOT_DRIVERS_PS.contains("in the drivers folder itself, which setup carries or leaves out on purpose"));
        let folder_test = BOOT_DRIVERS_PS.find("Test-InVendorFolder $rel").unwrap();
        assert!(folder_test < BOOT_DRIVERS_PS.find("Copy-Item").unwrap(), "decided before anything is copied");
        assert!(RESOLVE_DRIVER_PATH_PS.contains("function Test-InVendorFolder"));
        assert!(!BOOT_DRIVERS_PS.contains("-Force"));
        // A Windows component is skipped after the signature is read and before anything is copied.
        let component = BOOT_DRIVERS_PS.find("Test-WindowsComponent $driverSignature").unwrap();
        assert!(BOOT_DRIVERS_PS.find("$driverSignature = Get-AuthenticodeSignature").unwrap() < component);
        assert!(component < BOOT_DRIVERS_PS.find("Copy-Item").unwrap());
        assert!(BOOT_DRIVERS_PS.contains("a Windows component, which setup carries or leaves out on purpose"));
    }

    /// Review of IP-1154 K4: a medium an upgrade tried never takes the CSBoot give-back, whatever `tried_because` holds from an
    /// older repair install.
    #[test]
    fn an_upgrade_medium_is_not_given_back_for_an_older_repair_installs_csboot_reason() {
        // tried = [A: repair, CSBoot rollback; B: upgrade, refused]; the reason is still A's.
        let mut state = tried_once(Some(CSBOOT_ROLLBACK), Some(START));
        state.tried.push("iso-b".into());
        state.retried.push("iso-b".into());
        state.purpose = Purpose::Upgrade;
        assert!(!state.give_back_csboot_rollback());
        assert_eq!(state.tried, vec!["iso-a".to_string(), "iso-b".to_string()]);
        assert!(!state.boot_driver_rule_retry);
        // The same state as a repair install's is given back.
        state.purpose = Purpose::Repair;
        state.retried.clear();
        assert!(state.give_back_csboot_rollback());
    }

    const CSBOOT_ROLLBACK: &str = r"Windows rolled it back after the restart, setup result 0xC1900101-0x20017, and setup could not copy CrowdStrike\CSBoot.sys into the new Windows (setup's logs: C:\state)";

    /// IP-1154: the CSBoot rollbacks get their ISO back once.
    #[test]
    fn a_csboot_rollback_is_given_its_iso_back_once() {
        let mut state = tried_once(Some(CSBOOT_ROLLBACK), Some(START));
        assert!(state.give_back_csboot_rollback());
        assert!(state.tried.is_empty(), "choose offers it again");
        assert_eq!(state.tried_because, None);
        assert!(state.boot_driver_rule_retry);
        assert!(state.note.as_deref().unwrap().starts_with("the in-place repair install is tried again with the same ISO: it rolled back on CrowdStrike's boot driver"));
        // The unexplained give-back must not take a named cause.
        assert!(!tried_once(Some(CSBOOT_ROLLBACK), Some(START)).give_back_unexplained(START + 10 * WEEK));

        // It rolled back on CSBoot again: final, as before.
        state.tried.push("iso-a".into());
        state.tried_because = Some(CSBOOT_ROLLBACK.into());
        assert!(!state.give_back_csboot_rollback());
        assert_eq!(state.tried, vec!["iso-a".to_string()]);
    }

    #[test]
    fn only_a_csboot_rollback_that_was_not_refused_is_given_back() {
        let mut other = tried_once(Some("Windows rolled it back after the restart, setup result 0xC1900101-0x20017"), Some(START));
        assert!(!other.give_back_csboot_rollback(), "a reason that names no CSBoot");
        assert!(!other.boot_driver_rule_retry);
        assert!(!State::default().give_back_csboot_rollback(), "nothing tried");
        let mut none = tried_once(None, Some(START));
        assert!(!none.give_back_csboot_rollback());
        let mut refused = tried_once(None, Some(START));
        refused.refuse("iso-r".into(), "setup exit code 0xC1900208, CSBoot.sys in its words".into());
        assert!(!refused.give_back_csboot_rollback(), "a refused medium");
        assert_eq!(refused.tried.last().map(String::as_str), Some("iso-r"));
        // Case-insensitive; and a medium the unexplained give-back already retried is given back too (it is a named cause).
        let mut lower = tried_once(Some(CSBOOT_ROLLBACK.to_lowercase().as_str()), Some(START));
        lower.retried.push("iso-a".into());
        assert!(lower.give_back_csboot_rollback());
        assert!(lower.retried.is_empty());
    }

    const WEEK: u64 = UNEXPLAINED_RETRY_SECS;
    const DAY: u64 = SETUP_CODE_RETRY_SECS;
    const START: u64 = 1_800_000_000;
    const SETUP_CODE_ROLLBACK: &str = "Windows rolled it back after the restart, setup result 0xC1900101-0x20017 (setup's logs: C:\\logs)";

    fn tried_once(because: Option<&str>, at: Option<u64>) -> State {
        State { tried: vec!["iso-a".into()], tried_at: at, tried_because: because.map(str::to_string), ..State::default() }
    }

    /// IP-1334: a rollback with a setup result code and no driver named is tried once more after 24 hours, not before.
    #[test]
    fn a_setup_code_rollback_is_tried_once_more_after_a_day() {
        let mut state = tried_once(Some(SETUP_CODE_ROLLBACK), Some(START));
        assert!(!state.give_back_setup_code_once(START + DAY - 1), "not before 24 hours");
        assert_eq!(state.tried, vec!["iso-a".to_string()]);
        assert!(state.give_back_setup_code_once(START + DAY));
        assert!(state.tried.is_empty(), "the ISO is on offer again");
        assert!(state.setup_code_retry);
        assert_eq!(state.tried_because, None);
        assert!(state.note.as_deref().is_some_and(|note| note.contains("tried again with the same ISO")));
        // The same ISO rolls back a second time with a setup code: not given back again, and the note says it needs a person.
        state.mark_tried("iso-a".into());
        state.tried_because = Some(SETUP_CODE_ROLLBACK.into());
        state.tried_at = Some(START);
        assert!(!state.give_back_setup_code_once(START + 30 * DAY), "once only");
        let note = rollback_note(SETUP_CODE_ROLLBACK, state.setup_code_retry);
        assert!(note.contains("rolled back twice") && note.contains("replace or reimage"), "{note}");
        // The first rollback's note is the ordinary one.
        assert!(rollback_note(SETUP_CODE_ROLLBACK, false).contains("it is not tried again with the same ISO"));
        // The unexplained give-back still leaves it alone (a named cause), whatever its week.
        assert!(!tried_once(Some(SETUP_CODE_ROLLBACK), Some(START)).give_back_unexplained(START + 10 * WEEK));
    }

    /// IP-1334: only a setup code with no driver named. CSBoot and the other driver causes keep their rule, an unexplained
    /// one keeps its 7 days, and a refusal or an upgrade is never given back.
    #[test]
    fn the_setup_code_retry_leaves_other_rollbacks_alone() {
        for because in [
            "Windows rolled it back after the restart, setup result 0xC1900101-0x20017, and setup could not copy CrowdStrike\\CSBoot.sys into the new Windows",
            "Windows rolled it back after the restart, setup result 0xC1900101-0x20017, and CrowdStrike\\CSBoot.sys missing from the new Windows",
            "Windows rolled it back after the restart, setup result 0xC1900101-0x20017, and csboot.sys",
        ] {
            let mut state = tried_once(Some(because), Some(START));
            assert!(!state.give_back_setup_code_once(START + 10 * DAY), "{because}");
            assert_eq!(state.tried.len(), 1);
            assert!(!state.setup_code_retry);
        }
        // CSBoot gets its own give-back, which is unchanged.
        let mut csboot = tried_once(Some(CSBOOT_ROLLBACK), Some(START));
        assert!(csboot.give_back_csboot_rollback());
        // Unexplained: not a setup code, so not here; its own 7 days stand.
        for because in [ROLLED_BACK, "Windows rolled it back after the restart (setup's logs: C:\\logs)"] {
            let mut state = tried_once(Some(because), Some(START));
            assert!(!state.give_back_setup_code_once(START + 10 * DAY), "{because}");
            assert!(!state.give_back_unexplained(START + WEEK - 1));
            assert!(state.give_back_unexplained(START + WEEK));
        }
        let mut none = tried_once(None, Some(START));
        assert!(!none.give_back_setup_code_once(START + 10 * DAY));
        assert!(!State::default().give_back_setup_code_once(START + 10 * DAY), "nothing tried");
        assert!(!tried_once(Some(SETUP_CODE_ROLLBACK), None).give_back_setup_code_once(START + 10 * DAY), "no time recorded");
        let mut refused = tried_once(None, Some(START));
        refused.refuse("iso-r".into(), "setup exit code 0xC1900208".into());
        assert!(!refused.give_back_setup_code_once(START + 10 * DAY), "a refused medium");
        let mut upgrade = tried_once(Some(SETUP_CODE_ROLLBACK), Some(START));
        upgrade.purpose = Purpose::Upgrade;
        assert!(!upgrade.give_back_setup_code_once(START + 10 * DAY), "an upgrade");
    }

    /// IP-1210: a repair install that did not take with no cause found is tried once more after 7 days, with the same ISO.
    #[test]
    fn an_unexplained_repair_install_is_given_back_once_after_a_week() {
        // The case that prompted it: the saved reason is only the logs' folder, no cause.
        let because = "Windows rolled it back after the restart (setup's logs: C:\\state\\repair-media\\setup-logs)";
        let mut state = tried_once(Some(because), Some(START));
        assert!(!state.give_back_unexplained(START + WEEK - 1), "not before 7 days");
        assert_eq!(state.tried, vec!["iso-a".to_string()]);

        assert!(state.give_back_unexplained(START + WEEK));
        assert!(state.tried.is_empty(), "choose offers it again");
        assert_eq!(state.retried, vec!["iso-a".to_string()]);
        assert_eq!(state.tried_because, None);

        // It tried again, did not take again: a second unexplained failure of the same ISO is a pattern.
        state.mark_tried("iso-a".into());
        let later = state.tried_at.unwrap() + 30 * 86_400;
        assert!(!state.give_back_unexplained(later));
        assert_eq!(state.tried, vec!["iso-a".to_string()]);
    }

    #[test]
    fn no_reason_and_the_bare_rollback_are_unexplained() {
        for because in [None, Some(ROLLED_BACK), Some(" (setup's logs: C:\\x)")] {
            let mut state = tried_once(because, Some(START));
            assert!(state.give_back_unexplained(START + WEEK), "{because:?}");
        }
    }

    /// The CSBoot rollbacks and the other named causes are IP-1154's, never retried here.
    #[test]
    fn a_medium_with_a_named_cause_is_never_given_back() {
        for because in [
            "Windows rolled it back after the restart, setup result 0xC1900101-0x20017 (setup's logs: x)",
            "setup could not copy CrowdStrike\\CSBoot.sys into the new Windows",
            "CrowdStrike\\CSBoot.sys missing from the new Windows",
            "the ISO cannot repair this PC",
        ] {
            let mut state = tried_once(Some(because), Some(START));
            assert!(!state.give_back_unexplained(START + 10 * WEEK), "{because}");
            assert_eq!(state.tried.len(), 1);
            assert!(state.retried.is_empty());
        }
    }

    /// A state an older agent saved has no `tried_at`: its 7 days start at the first load, so nothing is given back then.
    #[test]
    fn an_older_state_is_stamped_and_not_given_back() {
        let mut state = tried_once(None, None);
        assert!(state.give_back_unexplained(START), "stamped, so it is saved");
        assert_eq!(state.tried_at, Some(START));
        assert_eq!(state.tried, vec!["iso-a".to_string()]);
        assert!(state.retried.is_empty());
        assert!(!state.give_back_unexplained(START + WEEK - 1));
        assert!(state.give_back_unexplained(START + WEEK));
        let old: State = serde_json::from_str(r#"{"tried":["x"]}"#).unwrap();
        assert_eq!((old.tried_at, old.retried.len()), (None, 0));
        // Nothing tried, nothing to stamp or give back.
        assert!(!State::default().give_back_unexplained(START));
    }

    /// Only the last medium tried is given back, and an upgrade that did not take never is: its reason is not in
    /// `tried_because`, so it could not be told from an unexplained one.
    #[test]
    fn only_the_last_tried_medium_is_given_back_and_never_a_failed_upgrade() {
        let mut state = State { tried: vec!["old".into(), "new".into()], tried_at: Some(START), ..State::default() };
        assert!(state.give_back_unexplained(START + WEEK));
        assert_eq!(state.tried, vec!["old".to_string()]);
        assert_eq!(state.retried, vec!["new".to_string()]);

        let mut upgraded = State { tried: vec!["iso-u".into()], tried_at: Some(START), retried: vec!["iso-u".into()], ..State::default() };
        assert!(!upgraded.give_back_unexplained(START + 10 * WEEK));
        assert_eq!(upgraded.tried, vec!["iso-u".to_string()]);
    }

    /// Review of IP-1210: setup's own refusals have a cause the four phrases do not name, so they must not be retried.
    #[test]
    fn a_refusal_by_setup_is_never_given_back() {
        for reason in ["setup exit code 0xC1900208 (setup's logs: C:\\x)", "the ISO installs build 26100, older than this PC's 26300"] {
            let mut state = State::default();
            state.refuse("iso-a".into(), reason.into());
            assert_eq!(state.tried, vec!["iso-a".to_string()]);
            assert_eq!(state.tried_because.as_deref(), Some(reason));
            assert!(!state.give_back_unexplained(state.tried_at.unwrap() + 10 * WEEK), "{reason}");
            assert_eq!(state.tried.len(), 1);
        }
    }

    #[test]
    fn a_given_back_medium_no_longer_leaves_a_note_saying_it_is_not_tried_again() {
        let mut state = tried_once(None, Some(START));
        state.note = Some("an in-place repair install was tried and did not take (x); it is not tried again with the same ISO".into());
        assert!(state.give_back_unexplained(START + WEEK));
        assert_eq!(state.note, None);
    }

    #[test]
    fn marking_a_medium_tried_stamps_the_time() {
        let mut state = State::default();
        state.mark_tried("iso-a".into());
        assert_eq!(state.tried, vec!["iso-a".to_string()]);
        assert!(state.tried_at.is_some_and(|at| at > 1_700_000_000));
    }
}
