//! Frees space on the system drive, by the rules of the clean-up HTW ran from NinjaOne (IP-1061, under IP-1045):
//! `disk_cleanup.ps1`, embedded here and run by the service as SYSTEM. **It deletes**: the component store's superseded
//! files, Windows Update's download cache, crash dumps, logs, temporary files, the Recycle Bin, upgrade leftovers
//! (`Windows.old`, `$Windows.~BT`), each user's Downloads older than the policy's days, **stale user profiles** (not used
//! for the policy's days, 15 by default) and **orphaned folders under `C:\Users`** that no profile owns. The script's
//! header lists what changed from Ninja's, chiefly that nothing is deleted by following a junction or link.
//!
//! **Two ways in, and the fleet switch gates only the first.**
//! - *Automatic*, after the hourly check-in ([`tick`]): when the patching policy's `windowsDiskCleanup.enabled` is on and
//!   either the system drive has less free than `freeSpaceGb`, or the component-store repair last waited for disk space
//!   (`update_repair` leaves `repair-short-of-space`). At most once in [`MIN_GAP_SECS`] (24 hours), whatever the trigger.
//! - *Requested*: an administrator's "Free up space now" on a device's report (Autonomy), which reaches the agent as the action
//!   `disk-cleanup` on a log-collection request (`hardware_check::DISK_CLEANUP`, [`run_requested`]). It runs whatever the
//!   switch says, with the policy's settings, so one PC can be tried before the fleet. It is not held by the 24-hour limit:
//!   that limit exists so a drive that stays full is not cleaned every hour, and a request is one deliberate run that the
//!   server already allows only one of at a time per PC. It still stamps the time, so the automatic trigger then waits.
//!
//! **Both are held by the same guards** ([`held`]): never on Windows Server (its disks are its owner's), never in
//! maintenance mode, and never while another change to Windows runs (a feature upgrade, a repair install, a Windows update
//! or a `wusa`), because the script stops Windows Update and empties its download folder. Setup's folders are kept while a
//! restart is pending, a repair install is staged or a feature upgrade runs (`$keepSetupFolders`): deleting
//! `$Windows.~BT` under a staged upgrade breaks it.
//!
//! **On the service thread, before the pre-download**, for the same reason: nothing else that touches Windows Update can
//! start beside it, and what it empties is downloaded again afterwards rather than deleted after being fetched. It is
//! killed at [`BUDGET`] (60 minutes), which holds the tray's queue for at most that long, like the silent pass.
//!
//! **What happened is told to the server as a `DiskCleanup` event** on the host-health-events route (no new route), which
//! the server keeps on the host's Activity timeline and leaves out of device health. Its detail names each profile and
//! folder removed. It is saved before it is sent ([`State::unsent`]) and sent again each hour until the server takes it,
//! so a run whose report fails is not lost. The whole output of the last run is in `disk-cleanup.log`.
//!
//! `kintsugi-agent.exe --preview-disk-cleanup` runs the script with `$DryRun` on this PC and prints what it would delete,
//! with the cached policy's settings. It deletes nothing, sends nothing and writes no state.

use std::path::Path;
use std::process::Command;
use std::time::Duration;

use anyhow::{Context as _, Result};
use serde::{Deserialize, Deserializer, Serialize};

use crate::config::{self, Config};
use crate::health::{self, HealthEvent};
use crate::logging;
use crate::os_update;
use crate::policy::{self, DiskCleanupPolicy};

const SCRIPT: &str = include_str!("disk_cleanup.ps1");

/// The longest a clean-up may run before it is killed. DISM's component cleanup is most of it.
pub(crate) const BUDGET: Duration = Duration::from_secs(60 * 60);

/// The automatic triggers run at most once in this long, measured from the start of the last run of either kind.
pub(crate) const MIN_GAP_SECS: u64 = 24 * 60 * 60;

/// The server's `HostEventKind.DiskCleanup`, which `ReportHostHealthEventsCommandValidator.AllowedKinds` accepts.
pub(crate) const EVENT_KIND: &str = "DiskCleanup";

/// Under `ReportHostHealthEventsCommandValidator.MaxDetailLength` (1000), so a long list of profiles cannot get the
/// report refused.
const MAX_DETAIL_CHARS: usize = 990;

/// A report the server has not taken is dropped after this long: the server refuses events older than 35 days.
const UNSENT_FOR_SECS: u64 = 30 * 24 * 60 * 60;

/// The output kept in `disk-cleanup.log`, the end of it when longer.
const MAX_LOG_BYTES: usize = 2 * 1024 * 1024;

const GIB: u64 = 1024 * 1024 * 1024;

/// Why a clean-up ran, as the timeline's source says it.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum Trigger {
    LowSpace,
    RepairShortOfSpace,
    Requested,
}

impl Trigger {
    fn source(self) -> &'static str {
        match self {
            Trigger::LowSpace => "Kintsugi disk clean-up: the system drive was below the free-space threshold",
            Trigger::RepairShortOfSpace => "Kintsugi disk clean-up: a Windows update repair was waiting for disk space",
            Trigger::Requested => "Kintsugi disk clean-up: requested by an administrator",
        }
    }
}

/// What stops a clean-up, automatic or requested.
#[derive(Debug, Clone, PartialEq, Eq)]
pub(crate) enum Hold {
    Server,
    Maintenance,
    Busy(&'static str),
}

impl Hold {
    pub(crate) fn words(&self) -> String {
        match self {
            Hold::Server => "This is a Windows Server: Kintsugi does not clean up a server's disk.".to_string(),
            Hold::Maintenance => "The PC is in maintenance mode.".to_string(),
            Hold::Busy(what) => format!("Not while {what}."),
        }
    }

    /// Whether the reason goes away by itself, which a requested run reports as `deferred` rather than `skipped`.
    fn passes(&self) -> bool {
        !matches!(self, Hold::Server)
    }
}

/// Everything the decision reads, gathered so the rules are pure and tested.
#[derive(Debug, Clone)]
pub(crate) struct Facts {
    pub enabled: bool,
    pub free_space_gb: u32,
    pub free_bytes: Option<u64>,
    pub repair_short_of_space: bool,
    pub last_run: Option<u64>,
    pub now: u64,
    pub is_server: bool,
    pub in_maintenance: bool,
    pub busy: Option<&'static str>,
    pub has_identity: bool,
}

#[derive(Debug, PartialEq, Eq)]
pub(crate) enum Due {
    /// Nothing to do, the ordinary hour: switched off, enough space, or already run within the day. Logs nothing.
    No,
    Held(String),
    Run(Trigger),
}

/// What sets the automatic clean-up off, if anything. Free space that could not be read is not low.
pub(crate) fn trigger(enabled: bool, free_space_gb: u32, free_bytes: Option<u64>, repair_short_of_space: bool) -> Option<Trigger> {
    if !enabled {
        return None;
    }
    if free_bytes.is_some_and(|free| free < u64::from(free_space_gb) * GIB) {
        Some(Trigger::LowSpace)
    } else if repair_short_of_space {
        Some(Trigger::RepairShortOfSpace)
    } else {
        None
    }
}

/// Whether a run started less than [`MIN_GAP_SECS`] ago. A stamp later than now was written while the clock was ahead, and
/// counts as expired rather than holding the clean-up off until the clock catches up.
pub(crate) fn ran_recently(last_run: Option<u64>, now: u64) -> bool {
    last_run.is_some_and(|at| at <= now && now - at < MIN_GAP_SECS)
}

/// The guards both kinds of run obey.
pub(crate) fn held(facts: &Facts) -> Option<Hold> {
    if facts.is_server {
        Some(Hold::Server)
    } else if facts.in_maintenance {
        Some(Hold::Maintenance)
    } else {
        facts.busy.map(Hold::Busy)
    }
}

/// The automatic clean-up's decision.
pub(crate) fn due(facts: &Facts) -> Due {
    let Some(trigger) = trigger(facts.enabled, facts.free_space_gb, facts.free_bytes, facts.repair_short_of_space) else {
        return Due::No;
    };
    if ran_recently(facts.last_run, facts.now) {
        return Due::No;
    }
    if let Some(hold) = held(facts) {
        return Due::Held(hold.words());
    }
    if !facts.has_identity {
        return Due::Held("This agent has no identity, so what was deleted could not be reported.".to_string());
    }
    Due::Run(trigger)
}

/// The script as it is run: the settings as PowerShell variables, then the embedded file. Only booleans and numbers the
/// policy has already held to their limits reach it.
pub(crate) fn script_text(policy: &DiskCleanupPolicy, dry_run: bool, keep_setup_folders: bool) -> String {
    let flag = |on: bool| if on { "$true" } else { "$false" };
    format!(
        "{}$DryRun = {}\n$keepSetupFolders = {}\n$deleteProfiles = {}\n$profileDays = {}\n$removeOrphanFolders = {}\n$deleteOldDownloads = {}\n$downloadsDays = {}\n{SCRIPT}",
        os_update::UTF8_OUTPUT,
        flag(dry_run),
        flag(keep_setup_folders),
        flag(policy.delete_profiles),
        policy.profile_days,
        flag(policy.remove_orphan_folders),
        flag(policy.delete_old_downloads),
        policy.downloads_days,
    )
}

/// The script's `RESULT=` line.
#[derive(Debug, Clone, Default, PartialEq, Eq, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub(crate) struct CleanupResult {
    pub dry_run: bool,
    pub free_before: Option<u64>,
    pub free_after: Option<u64>,
    pub size: Option<u64>,
    #[serde(deserialize_with = "one_or_many")]
    pub failed: Vec<String>,
    #[serde(deserialize_with = "one_or_many")]
    pub removed_profiles: Vec<String>,
    #[serde(deserialize_with = "one_or_many")]
    pub removed_folders: Vec<String>,
    #[serde(deserialize_with = "one_or_many")]
    pub would_remove_profiles: Vec<String>,
    #[serde(deserialize_with = "one_or_many")]
    pub would_remove_folders: Vec<String>,
}

/// Windows PowerShell 5.1 writes a one-item list as the item itself in some shapes, and an empty one as null.
fn one_or_many<'de, D: Deserializer<'de>>(deserializer: D) -> std::result::Result<Vec<String>, D::Error> {
    #[derive(Deserialize)]
    #[serde(untagged)]
    enum Many {
        One(String),
        Many(Vec<String>),
    }
    Ok(match Option::<Many>::deserialize(deserializer)? {
        None => Vec::new(),
        Some(Many::One(one)) => vec![one],
        Some(Many::Many(many)) => many,
    })
}

/// The last `RESULT=` line of the output.
pub(crate) fn parse_result(stdout: &str) -> Option<CleanupResult> {
    let json = stdout.lines().rev().find_map(|line| line.trim().strip_prefix("RESULT="))?;
    serde_json::from_str(json).ok()
}

fn gb(bytes: u64) -> String {
    format!("{:.1} GB", bytes as f64 / GIB as f64)
}

/// Names joined while they fit in about `room` characters, then how many more.
fn names(list: &[String], room: usize) -> String {
    let mut text = String::new();
    for (shown, name) in list.iter().enumerate() {
        let next = if text.is_empty() { name.clone() } else { format!(", {name}") };
        if !text.is_empty() && text.chars().count() + next.chars().count() > room {
            return format!("{text} and {} more", list.len() - shown);
        }
        text.push_str(&next);
    }
    text
}

fn count(n: usize, one: &str, many: &str) -> String {
    format!("{n} {}", if n == 1 { one } else { many })
}

/// The timeline's words for a run: the free space before and after, every profile and folder removed (or that a preview
/// would remove), and what failed.
pub(crate) fn summary(result: &CleanupResult) -> String {
    let mut parts = Vec::new();
    if result.dry_run {
        parts.push("Preview: nothing was deleted.".to_string());
    }
    match (result.free_before, result.free_after) {
        (Some(before), Some(after)) => parts.push(format!(
            "Free space on the system drive went from {} to {}{}.",
            gb(before),
            gb(after),
            result.size.map(|size| format!(" of {}", gb(size))).unwrap_or_default()
        )),
        (Some(before), None) => parts.push(format!("The system drive had {} free before.", gb(before))),
        _ => {}
    }
    let (profiles, folders, verb) = if result.dry_run {
        (&result.would_remove_profiles, &result.would_remove_folders, "Would remove")
    } else {
        (&result.removed_profiles, &result.removed_folders, "Removed")
    };
    if !profiles.is_empty() {
        parts.push(format!("{verb} {}: {}.", count(profiles.len(), "stale user profile", "stale user profiles"), names(profiles, 300)));
    }
    if !folders.is_empty() {
        parts.push(format!(
            "{verb} {} under C:\\Users that no profile owned: {}.",
            count(folders.len(), "orphaned folder", "orphaned folders"),
            names(folders, 250)
        ));
    }
    if !result.failed.is_empty() {
        let shown: Vec<String> = result.failed.iter().take(3).map(|failure| cut(failure, 100)).collect();
        let more = result.failed.len().saturating_sub(shown.len());
        parts.push(format!(
            "{} did not finish: {}{}.",
            count(result.failed.len(), "step", "steps"),
            shown.join("; "),
            if more > 0 { format!("; and {more} more") } else { String::new() }
        ));
    }
    if parts.is_empty() || parts == ["Preview: nothing was deleted."] {
        parts.push("Nothing to report.".to_string());
    }
    cut(&parts.join(" "), MAX_DETAIL_CHARS)
}

fn cut(text: &str, max: usize) -> String {
    if text.chars().count() <= max {
        text.to_string()
    } else {
        let mut kept: String = text.chars().take(max.saturating_sub(1)).collect();
        kept.push('…');
        kept
    }
}

/// What the service keeps between runs, in `disk-cleanup.json`.
#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
struct State {
    /// When the last run of either kind started, epoch seconds.
    last_run: Option<u64>,
    /// The last run's timeline event, until the server has taken it.
    unsent: Option<Unsent>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
struct Unsent {
    at: u64,
    source: String,
    detail: String,
}

impl State {
    fn load() -> State {
        std::fs::read_to_string(config::disk_cleanup_state_path()).ok().and_then(|text| serde_json::from_str(&text).ok()).unwrap_or_default()
    }

    fn save(&self) {
        let path = config::disk_cleanup_state_path();
        if let Err(err) = serde_json::to_string(self).map_err(anyhow::Error::from).and_then(|text| std::fs::write(&path, text).map_err(Into::into)) {
            logging::warn(&format!("disk clean-up: could not save {}: {err:#}", path.display()));
        }
    }
}

/// What the automatic clean-up needs from the service.
pub(crate) struct Context<'a> {
    pub client: &'a reqwest::blocking::Client,
    pub config: &'a Config,
    pub serial_number: &'a str,
    pub has_identity: bool,
    pub in_maintenance: bool,
}

/// After each hourly check-in: sends a report the server has not taken yet, then runs the clean-up if it is due. Cheap when
/// it is not: the free space and a file are read, and the guards only once something has set it off.
pub(crate) fn tick(context: &Context) {
    send_unsent(context);

    let Some(policy) = policy::load_cached(&config::policy_cache_path()).map(|cached| cached.windows_disk_cleanup.sanitised()) else {
        return;
    };
    let free_bytes = crate::update_download::free_bytes_on_system_drive();
    let short_of_space = config::repair_short_of_space_marker_path().exists();
    let now = now_epoch();
    let last_run = State::load().last_run;
    if trigger(policy.enabled, policy.free_space_gb, free_bytes, short_of_space).is_none() || ran_recently(last_run, now) {
        return;
    }

    let facts = Facts {
        enabled: policy.enabled,
        free_space_gb: policy.free_space_gb,
        free_bytes,
        repair_short_of_space: short_of_space,
        last_run,
        now,
        is_server: is_server(),
        in_maintenance: context.in_maintenance,
        busy: busy(),
        has_identity: context.has_identity,
    };
    match due(&facts) {
        Due::No => {}
        Due::Held(why) => logging::info(&format!("disk clean-up is due but held: {why}")),
        Due::Run(trigger) => {
            logging::info(&format!("disk clean-up: starting ({:?}, {} free)", trigger, free_bytes.map_or_else(|| "unknown".to_string(), gb)));
            let _ = run_live(&policy, trigger);
            send_unsent(context);
        }
    }
}

/// An administrator's "Free up space now", from log collection: the outcome word and its detail, in `hardware_check`'s
/// terms. The event for the timeline is sent by the next [`tick`], which follows the check-in this runs inside.
pub(crate) fn run_requested(in_maintenance: bool) -> (&'static str, String) {
    let policy = policy::load_cached(&config::policy_cache_path()).map(|cached| cached.windows_disk_cleanup).unwrap_or_default().sanitised();
    let facts = Facts {
        enabled: true,
        free_space_gb: policy.free_space_gb,
        free_bytes: None,
        repair_short_of_space: false,
        last_run: None,
        now: now_epoch(),
        is_server: is_server(),
        in_maintenance,
        busy: busy(),
        has_identity: true,
    };
    if let Some(hold) = held(&facts) {
        return (if hold.passes() { "deferred" } else { "skipped" }, hold.words());
    }
    match run_live(&policy, Trigger::Requested) {
        Ok(result) => ("done", summary(&result)),
        Err(err) => ("failed", format!("The clean-up did not finish: {err:#}")),
    }
}

/// Runs the clean-up for real and records it: the time first, so a run that is killed half way still counts against the
/// 24 hours, then the event to send.
fn run_live(policy: &DiskCleanupPolicy, trigger: Trigger) -> Result<CleanupResult> {
    let mut state = State::load();
    state.last_run = Some(now_epoch());
    state.save();
    // The repair's reason to clean is spent; it leaves the marker again if it is still short.
    let _ = std::fs::remove_file(config::repair_short_of_space_marker_path());

    let outcome = execute(policy, false, &config::disk_cleanup_script_path(), Some(&config::disk_cleanup_log_path()));
    let detail = match &outcome {
        Ok(result) => summary(result),
        Err(err) => cut(&format!("The clean-up did not finish: {err:#}"), MAX_DETAIL_CHARS),
    };
    logging::info(&format!("disk clean-up: {detail}"));
    state.unsent = Some(Unsent { at: now_epoch(), source: trigger.source().to_string(), detail });
    state.save();
    outcome
}

/// Writes the script with a BOM to `script_path`, runs it with `-File` (its 30 KB is near `-Command`'s limit), deletes it
/// and reads the result. The output goes to `log_path` when there is one.
fn execute(policy: &DiskCleanupPolicy, dry_run: bool, script_path: &Path, log_path: Option<&Path>) -> Result<CleanupResult> {
    let keep_setup_folders = os_update::reboot_pending() || crate::repair_install::busy() || crate::feature_update::running();
    let mut bytes = vec![0xEF, 0xBB, 0xBF];
    bytes.extend_from_slice(script_text(&policy.sanitised(), dry_run, keep_setup_folders).as_bytes());
    std::fs::write(script_path, bytes).with_context(|| format!("could not write {}", script_path.display()))?;

    let mut command = Command::new(os_update::POWERSHELL);
    command.args(["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File"]).arg(script_path);
    let output = os_update::run_within(command, BUDGET);
    let _ = std::fs::remove_file(script_path);
    let output = output.map_err(|err| {
        if os_update::timed_out(&err) {
            anyhow::anyhow!("it was stopped after {} minutes", BUDGET.as_secs() / 60)
        } else {
            err
        }
    })?;

    let stdout = String::from_utf8_lossy(&output.stdout);
    let stderr = String::from_utf8_lossy(&output.stderr);
    if let Some(path) = log_path {
        let mut text = format!("{stdout}\n--- errors ---\n{stderr}");
        if text.len() > MAX_LOG_BYTES {
            let mut start = text.len() - MAX_LOG_BYTES;
            while !text.is_char_boundary(start) {
                start += 1;
            }
            text = text.split_off(start);
        }
        if let Err(err) = std::fs::write(path, text) {
            logging::warn(&format!("disk clean-up: could not write {}: {err}", path.display()));
        }
    } else {
        println!("{stdout}");
        if !stderr.trim().is_empty() {
            println!("--- errors ---\n{stderr}");
        }
    }
    parse_result(&stdout).with_context(|| {
        let first_error = stderr.lines().find(|line| !line.trim().is_empty()).unwrap_or("no error output");
        format!("the script printed no result ({})", cut(first_error.trim(), 200))
    })
}

/// Sends the last run's event if the server has not taken it; drops one too old for the server to accept.
fn send_unsent(context: &Context) {
    let mut state = State::load();
    let Some(unsent) = state.unsent.clone() else { return };
    if now_epoch().saturating_sub(unsent.at) > UNSENT_FOR_SECS {
        state.unsent = None;
        state.save();
        return;
    }
    if !context.has_identity {
        return;
    }
    let Some(occurred_utc) = format_utc(unsent.at) else { return };
    let event = HealthEvent { occurred_utc, kind: EVENT_KIND, source: unsent.source.clone(), detail: Some(unsent.detail.clone()) };
    match health::post_events(context.client, context.config, context.serial_number, &[event]) {
        Ok(()) => {
            state.unsent = None;
            state.save();
        }
        Err(err) => logging::warn(&format!("disk clean-up: could not report the last run, trying again next hour: {err:#}")),
    }
}

/// `--preview-disk-cleanup`: what a clean-up would delete on this PC, printed. Deletes nothing, sends nothing, writes no
/// state; the script is staged in this account's own temp folder and removed.
pub fn preview() -> Result<()> {
    let policy = policy::load_cached(&config::policy_cache_path()).map(|cached| cached.windows_disk_cleanup).unwrap_or_default().sanitised();
    println!(
        "Preview with the patching policy's settings{}: delete stale profiles {} (unused for {} days), orphaned folders {}, Downloads older than {} days {}",
        if policy::load_cached(&config::policy_cache_path()).is_some() { "" } else { " (none cached: the defaults)" },
        policy.delete_profiles,
        policy.profile_days,
        policy.remove_orphan_folders,
        policy.downloads_days,
        policy.delete_old_downloads,
    );
    let script_path = std::env::temp_dir().join(format!("kintsugi-disk-cleanup-preview-{}.ps1", std::process::id()));
    let result = execute(&policy, true, &script_path, None)?;
    println!("\n{}", summary(&result));
    Ok(())
}

fn is_server() -> bool {
    crate::system_info::operating_system().is_ok_and(|os| os.contains("Server"))
}

/// What else is changing Windows right now, if anything.
fn busy() -> Option<&'static str> {
    if crate::feature_update::running() {
        Some("a Windows feature upgrade is installing")
    } else if crate::repair_install::busy() {
        Some("an in-place repair install of Windows is running")
    } else if os_update::install_running() {
        Some("a Windows update is installing")
    } else if crate::update_repair::package_install_running() {
        Some("a Windows update package (wusa) is installing")
    } else {
        None
    }
}

fn now_epoch() -> u64 {
    std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH).map(|d| d.as_secs()).unwrap_or(0)
}

fn format_utc(at: u64) -> Option<String> {
    let at = i64::try_from(at).ok()?;
    time::OffsetDateTime::from_unix_timestamp(at).ok()?.format(&time::format_description::well_known::Rfc3339).ok()
}

#[cfg(test)]
mod tests {
    use super::*;

    const NOW: u64 = 1_800_000_000;

    fn low_on_space() -> Facts {
        Facts {
            enabled: true,
            free_space_gb: 10,
            free_bytes: Some(4 * GIB),
            repair_short_of_space: false,
            last_run: None,
            now: NOW,
            is_server: false,
            in_maintenance: false,
            busy: None,
            has_identity: true,
        }
    }

    #[test]
    fn a_drive_under_the_threshold_runs_and_one_at_or_over_it_does_not() {
        assert_eq!(due(&low_on_space()), Due::Run(Trigger::LowSpace));
        assert_eq!(due(&Facts { free_bytes: Some(10 * GIB), ..low_on_space() }), Due::No);
        assert_eq!(due(&Facts { free_bytes: Some(10 * GIB - 1), ..low_on_space() }), Due::Run(Trigger::LowSpace));
        // The threshold is the policy's, in GB.
        assert_eq!(due(&Facts { free_space_gb: 3, ..low_on_space() }), Due::No);
    }

    #[test]
    fn free_space_that_could_not_be_read_is_not_low() {
        assert_eq!(due(&Facts { free_bytes: None, ..low_on_space() }), Due::No);
    }

    #[test]
    fn a_repair_that_waited_for_space_runs_it_on_a_drive_over_the_threshold() {
        let facts = Facts { free_bytes: Some(14 * GIB), repair_short_of_space: true, ..low_on_space() };
        assert_eq!(due(&facts), Due::Run(Trigger::RepairShortOfSpace));
        assert_eq!(due(&Facts { free_bytes: None, ..facts }), Due::Run(Trigger::RepairShortOfSpace));
    }

    #[test]
    fn switched_off_nothing_sets_it_off() {
        assert_eq!(due(&Facts { enabled: false, ..low_on_space() }), Due::No);
        assert_eq!(due(&Facts { enabled: false, repair_short_of_space: true, ..low_on_space() }), Due::No);
    }

    #[test]
    fn once_a_day_at_most_whatever_set_it_off() {
        let ran = |ago: u64| Facts { last_run: Some(NOW - ago), ..low_on_space() };
        assert_eq!(due(&ran(60)), Due::No);
        assert_eq!(due(&Facts { repair_short_of_space: true, ..ran(23 * 3600) }), Due::No);
        assert_eq!(due(&ran(MIN_GAP_SECS)), Due::Run(Trigger::LowSpace));
        // A stamp from a clock that was ahead does not hold it off.
        assert_eq!(due(&Facts { last_run: Some(NOW + 3600), ..low_on_space() }), Due::Run(Trigger::LowSpace));
    }

    #[test]
    fn servers_maintenance_and_other_windows_changes_hold_it() {
        let words = |facts: Facts| match due(&facts) {
            Due::Held(why) => why,
            other => panic!("{other:?}"),
        };
        assert!(words(Facts { is_server: true, ..low_on_space() }).contains("Windows Server"));
        assert!(words(Facts { in_maintenance: true, ..low_on_space() }).contains("maintenance"));
        assert!(words(Facts { busy: Some("a Windows feature upgrade is installing"), ..low_on_space() }).contains("feature upgrade"));
        assert!(words(Facts { has_identity: false, ..low_on_space() }).contains("identity"));
    }

    #[test]
    fn a_request_is_skipped_on_a_server_and_deferred_for_what_passes() {
        assert_eq!(held(&low_on_space()), None);
        let server = held(&Facts { is_server: true, ..low_on_space() }).unwrap();
        assert!(!server.passes());
        assert!(held(&Facts { in_maintenance: true, ..low_on_space() }).unwrap().passes());
        assert!(held(&Facts { busy: Some("a Windows update is installing"), ..low_on_space() }).unwrap().passes());
    }

    #[test]
    fn the_settings_reach_the_script_as_variables_ahead_of_it() {
        let policy = DiskCleanupPolicy { profile_days: 30, delete_old_downloads: false, ..DiskCleanupPolicy::default() };
        let text = script_text(&policy, true, false);
        assert!(text.starts_with(os_update::UTF8_OUTPUT));
        let head: Vec<&str> = text.lines().skip(1).take(7).collect();
        assert_eq!(
            head,
            [
                "$DryRun = $true",
                "$keepSetupFolders = $false",
                "$deleteProfiles = $true",
                "$profileDays = 30",
                "$removeOrphanFolders = $true",
                "$deleteOldDownloads = $false",
                "$downloadsDays = 30",
            ]
        );
        assert!(text.ends_with(SCRIPT));
    }

    #[test]
    fn the_script_names_every_variable_the_agent_sets_and_prints_a_result() {
        for name in ["$DryRun", "$keepSetupFolders", "$deleteProfiles", "$profileDays", "$removeOrphanFolders", "$deleteOldDownloads", "$downloadsDays"] {
            assert!(SCRIPT.matches(name).count() > 1, "{name} is set but never read");
        }
        assert!(SCRIPT.contains("RESULT="));
        assert!(SCRIPT.is_ascii(), "Windows PowerShell 5.1 reads the file in the ANSI code page");
    }

    #[test]
    fn the_result_is_the_last_result_line_and_takes_powershells_list_shapes() {
        let stdout = "RESULT={\"dryRun\":true}\nsome output\nRESULT={\"dryRun\":false,\"freeBefore\":4294967296,\"freeAfter\":12884901888,\"size\":274877906944,\
                      \"failed\":[],\"removedProfiles\":\"alice\",\"removedFolders\":[\"old\",\"older\"],\"wouldRemoveProfiles\":null}\r\n";
        let result = parse_result(stdout).unwrap();
        assert!(!result.dry_run);
        assert_eq!(result.free_before, Some(4 * GIB));
        assert_eq!(result.removed_profiles, ["alice"]);
        assert_eq!(result.removed_folders, ["old", "older"]);
        assert!(result.would_remove_profiles.is_empty() && result.would_remove_folders.is_empty() && result.failed.is_empty());
        assert_eq!(parse_result("no result here"), None);
        assert_eq!(parse_result("RESULT=not json"), None);
    }

    #[test]
    fn the_summary_names_every_profile_and_folder_removed() {
        let result = CleanupResult {
            free_before: Some(4 * GIB),
            free_after: Some(12 * GIB),
            size: Some(256 * GIB),
            removed_profiles: vec!["alice".into(), "bob".into()],
            removed_folders: vec!["old.user".into()],
            failed: vec!["Recycle Bin: access denied".into()],
            ..CleanupResult::default()
        };
        assert_eq!(
            summary(&result),
            "Free space on the system drive went from 4.0 GB to 12.0 GB of 256.0 GB. Removed 2 stale user profiles: alice, bob. \
             Removed 1 orphaned folder under C:\\Users that no profile owned: old.user. 1 step did not finish: Recycle Bin: access denied."
        );
        let preview = CleanupResult { dry_run: true, would_remove_profiles: vec!["carol".into()], ..CleanupResult::default() };
        assert_eq!(summary(&preview), "Preview: nothing was deleted. Would remove 1 stale user profile: carol.");
        assert_eq!(summary(&CleanupResult::default()), "Nothing to report.");
    }

    #[test]
    fn a_long_list_still_fits_the_servers_detail_limit() {
        let many: Vec<String> = (0..500).map(|n| format!("user.with.a.long.name.{n}")).collect();
        let failures: Vec<String> = (0..20).map(|n| format!("Phase {n}: {}", "x".repeat(300))).collect();
        let result = CleanupResult { removed_profiles: many.clone(), removed_folders: many, failed: failures, ..CleanupResult::default() };
        let text = summary(&result);
        assert!(text.chars().count() <= MAX_DETAIL_CHARS, "{}", text.chars().count());
        assert!(text.contains(" more"), "{text}");
        assert!(text.contains("20 steps did not finish"), "{text}");
    }

    #[test]
    fn the_state_reads_back_and_an_unreadable_file_is_empty() {
        let state = State { last_run: Some(NOW), unsent: Some(Unsent { at: NOW, source: "s".into(), detail: "d".into() }) };
        let text = serde_json::to_string(&state).unwrap();
        assert_eq!(serde_json::from_str::<State>(&text).unwrap(), state);
        assert_eq!(serde_json::from_str::<State>("{}").unwrap(), State::default());
    }

    #[test]
    fn the_event_time_is_rfc3339_utc() {
        assert_eq!(format_utc(1_800_000_000).as_deref(), Some("2027-01-15T08:00:00Z"));
    }
}
