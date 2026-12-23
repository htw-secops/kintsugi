//! Frees space on the system drive, by the rules of the clean-up HTW ran from NinjaOne (IP-1061, under IP-1045):
//! `disk_cleanup.ps1`, embedded here and run by the service as SYSTEM. **It deletes**: the component store's superseded
//! files, Windows Update's download cache, crash dumps, logs, temporary files, the Recycle Bin, upgrade leftovers
//! (`Windows.old`, `$Windows.~BT`), each user's Downloads older than the policy's days, **stale user profiles** (not used
//! for the policy's days, 15 by default) and **orphaned folders under `C:\Users`** that no profile owns. The script's
//! header lists what changed from Ninja's, chiefly that nothing is deleted by following a junction or link.
//!
//! **Two ways in, and the fleet switch gates only the first.**
//! - *Automatic*, after the hourly check-in ([`tick`]): when the patching policy's `windowsDiskCleanup.enabled` is on and
//!   the system drive has less free than `freeSpaceGb`, or 10% of its size or less, or a Windows update needs more room:
//!   under the 10 GB `update_download` needs, or an install or the component-store repair failed for space (both leave
//!   `repair-short-of-space`). At most once in [`MIN_GAP_SECS`] (24 hours), whatever the trigger.
//!
//! **An automatic run empties the Downloads of the person it warned, an hour after the warning** ([`step`]). When it is due
//! and Downloads is in the policy, it first leaves a popup card like the restart prompts ([`take_notice`]) telling the one person signed in that
//! their Downloads will be emptied in the next hour and to move what they need somewhere safe, and runs at the first
//! check-in at least [`WARNING_LEAD_SECS`] after they answered it ([`note_answered`]), deleting everything in that one
//! profile's Downloads rather than only what is older than the policy's days. The hour runs from the answer, not from
//! when the card went up: a card on a locked screen overnight was never read, so a card nobody answers (it times out,
//! or is closed with its close box) leaves the run to the days rule alone. Only one person signed in, at the console, with a tray
//! running, can be warned: on a PC with two people signed in, or nobody, or no tray, the run goes ahead at once with the
//! days rule alone, because emptying a Downloads nobody was told about is the one thing this must not do. A requested run
//! never warns and never empties.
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
//! **The component store clean-up (DISM `/StartComponentCleanup`) runs last, and is left running when its time is up** (IP-1210).
//! It can take an hour on a slow PC and used to come first, unbounded, so the agent's kill at [`BUDGET`] lost the whole run's
//! result: one PC's clean-up on 14 Dec was "stopped after 60 minutes" having freed nothing it could report. Now every other
//! phase runs first, and DISM is started without waiting and given what is left of 50 minutes since the script began; if
//! it is still going then the script says so, reports, and ends before the kill. It is not killed: stopping a servicing
//! operation half way is worse than letting it finish, the same reasoning `update_repair` gives for DISM and wusa. A DISM
//! already running is not started beside.
//!
//! **A PC still short of space for a Windows update repair has hibernation turned off** (IP-1210, Shane: "Turn hibernation
//! off"). `update_repair` leaves `repair-short-of-space` holding the bytes its package step needed (or empty, for the 10 GB
//! pre-check and a failed install). If that marker existed when an automatic run started, and after the run free space is still
//! below that figure (the policy's `freeSpaceGb` when the marker is empty) and `hiberfil.sys` exists, the run turns
//! hibernation off with `powercfg /hibernate off` and says how much it freed ([`hibernation_to_turn_off`]). Kintsugi never
//! turns it back on: a PC with no room for its own updates is worse off than one that cannot hibernate. Never on a
//! requested run or a preview, and under the same [`held`] guards as the rest.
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

/// The longest a clean-up may run before it is killed. DISM's component cleanup is most of it, and it is last: the script
/// gives it only what is left of 50 minutes, so the script ends before this kill.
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

/// How long after the person answered the warning an automatic run may empty Downloads, and how long the card waits for
/// that answer (`restart_prompt::NOTICE_POPUP_TIMEOUT_SECS`). Under an hour, because the check-ins that run it are an
/// hour apart: a full hour would make a warning answered at once wait two.
pub(crate) const WARNING_LEAD_SECS: u64 = 50 * 60;

/// A warning older than this no longer covers emptying Downloads (the run was held since, or space came back), and a new
/// one is given: long enough for one held check-in, short enough that "in the next hour" stays roughly true.
const WARNING_STALE_SECS: u64 = 2 * 60 * 60;

const NOTICE_TITLE: &str = "Your Downloads folder will be emptied";
/// The card's words ([`notice`]). [`NOTICE_TEXT`] says the same in one balloon, for a tray too old to draw the card.
const NOTICE_BODY: &str = "This computer is running out of disk space. In the next hour, Kintsugi will delete everything in your Downloads folder to make room.";
const NOTICE_WARNING: &str = "Move any files you need to keep somewhere safe now, such as your cloud storage. Anything still in Downloads will be deleted.";
const NOTICE_TEXT: &str = "This computer is running out of disk space. In the next hour, Kintsugi will delete everything in your Downloads folder. Move any files you need to keep somewhere safe now, such as your cloud storage.";

/// Why a clean-up ran, as the timeline's source says it.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum Trigger {
    LowSpace,
    TenPercentFree,
    UpdateShortOfSpace,
    Requested,
}

impl Trigger {
    fn source(self) -> &'static str {
        match self {
            Trigger::LowSpace => "Kintsugi disk clean-up: the system drive was below the free-space threshold",
            Trigger::TenPercentFree => "Kintsugi disk clean-up: the system drive had 10% of its space free or less",
            Trigger::UpdateShortOfSpace => "Kintsugi disk clean-up: a Windows update needed more disk space",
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
    pub size_bytes: Option<u64>,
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

/// What sets the automatic clean-up off, if anything. Free space that could not be read is not low. `short_of_space` is
/// the `repair-short-of-space` marker: an install or the repair failed for room.
pub(crate) fn trigger(enabled: bool, free_space_gb: u32, free_bytes: Option<u64>, size_bytes: Option<u64>, short_of_space: bool) -> Option<Trigger> {
    if !enabled {
        return None;
    }
    if free_bytes.is_some_and(|free| free < u64::from(free_space_gb) * GIB) {
        Some(Trigger::LowSpace)
    } else if free_bytes.zip(size_bytes).is_some_and(|(free, size)| size > 0 && free.saturating_mul(10) <= size) {
        Some(Trigger::TenPercentFree)
    } else if short_of_space || free_bytes.is_some_and(|free| free < crate::update_download::MIN_FREE_BYTES) {
        Some(Trigger::UpdateShortOfSpace)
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
    let Some(trigger) = trigger(facts.enabled, facts.free_space_gb, facts.free_bytes, facts.size_bytes, facts.repair_short_of_space) else {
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

/// The warning that one person's Downloads is about to be emptied, from when it is left for the tray until the run.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub(crate) struct Warning {
    /// The profile folder of the person warned, whose Downloads alone is emptied.
    pub profile: String,
    pub queued_at: u64,
    /// When the tray took the warning to show it. `None` until then.
    pub shown_at: Option<u64>,
    /// When the person answered the card, with OK or Open Downloads: the hour runs from here. `None` until then, and for
    /// good if the card times out, is closed with its close box, or was shown as a balloon by a tray too old for it.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub answered_at: Option<u64>,
}

/// What an automatic run that is due does about Downloads.
#[derive(Debug, PartialEq, Eq)]
pub(crate) enum Step {
    /// Leave the warning for the tray and run nothing yet.
    Warn,
    /// A warning is out and its hour is not up.
    Wait,
    /// Run now, emptying this profile's Downloads when it is named.
    Run(Option<String>),
}

/// The Downloads warning's decision, once [`due`] says run. `can_warn`: exactly one person is signed in, at the console,
/// with a tray to show the warning. A warning stamped later than now was written while the clock was ahead, and counts
/// as stale rather than as an hour that never ends.
pub(crate) fn step(downloads_on: bool, warning: Option<&Warning>, can_warn: bool, now: u64) -> Step {
    if !downloads_on {
        return Step::Run(None);
    }
    if let Some(warning) = warning {
        let since = warning.answered_at.or(warning.shown_at).unwrap_or(warning.queued_at);
        if since <= now && now - since < WARNING_STALE_SECS {
            return match warning.answered_at {
                // An hour since the answer, or the card is still up waiting for one.
                _ if now - since < WARNING_LEAD_SECS => Step::Wait,
                // Nobody answered it (or the tray never took it), so nobody is known to have read it: the days rule alone.
                None => Step::Run(None),
                Some(_) => Step::Run(Some(warning.profile.clone())),
            };
        }
    }
    if can_warn {
        Step::Warn
    } else {
        Step::Run(None)
    }
}

/// `text` as a PowerShell single-quoted string. PowerShell ends one at any of four quote characters besides `'`, and
/// reads each doubled as itself, so a profile named with a curly apostrophe cannot end the string early.
fn ps_quote(text: &str) -> String {
    let mut quoted = String::from("'");
    for c in text.chars() {
        if matches!(c, '\'' | '\u{2018}' | '\u{2019}' | '\u{201A}' | '\u{201B}') {
            quoted.push(c);
        }
        quoted.push(c);
    }
    quoted.push('\'');
    quoted
}

/// The script as it is run: the settings as PowerShell variables, then the embedded file. Only booleans and numbers the
/// policy has already held to their limits reach it, and the warned profile's path, which Windows gave and [`ps_quote`]
/// quotes.
pub(crate) fn script_text(policy: &DiskCleanupPolicy, dry_run: bool, keep_setup_folders: bool, empty_downloads_of: Option<&str>) -> String {
    let flag = |on: bool| if on { "$true" } else { "$false" };
    format!(
        "{}$DryRun = {}\n$keepSetupFolders = {}\n$deleteProfiles = {}\n$profileDays = {}\n$removeOrphanFolders = {}\n$deleteOldDownloads = {}\n$downloadsDays = {}\n$emptyDownloadsOf = {}\n{SCRIPT}",
        os_update::UTF8_OUTPUT,
        flag(dry_run),
        flag(keep_setup_folders),
        flag(policy.delete_profiles),
        policy.profile_days,
        flag(policy.remove_orphan_folders),
        flag(policy.delete_old_downloads),
        policy.downloads_days,
        ps_quote(empty_downloads_of.unwrap_or_default()),
    )
}

/// What turning hibernation off was for, when the run decided to ([`hibernation_to_turn_off`]).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) struct HibernationOff {
    /// What the Windows update repair needed free, in bytes.
    pub needed: u64,
    /// What the clean-up left free.
    pub free: u64,
    /// The size of `hiberfil.sys`, which turning hibernation off gives back.
    pub freed: u64,
}

/// Whether this run turns hibernation off. `marker` is what `repair-short-of-space` held *before* the run deleted it
/// (`update_repair::short_of_space_marker`: `None` no marker, `Some(None)` empty, `Some(Some(bytes))` a figure), `free_after`
/// what the run left free, and `hiberfile` the size of `hiberfil.sys` read beforehand, `None` when there is none. Never on a
/// requested run (an administrator asked to free space, not to change how the PC sleeps). The caller never asks on a preview.
pub(crate) fn hibernation_to_turn_off(trigger: Trigger, marker: Option<Option<u64>>, free_space_gb: u32, free_after: Option<u64>, hiberfile: Option<u64>) -> Option<HibernationOff> {
    if trigger == Trigger::Requested {
        return None;
    }
    let needed = marker?.unwrap_or(u64::from(free_space_gb) * GIB);
    let free = free_after?;
    let freed = hiberfile?;
    (free < needed).then_some(HibernationOff { needed, free, freed })
}

/// The sentence added to the run's detail when hibernation was turned off.
fn hibernation_words(off: &HibernationOff) -> String {
    format!(
        "Hibernation was turned off to free {}, because a Windows update repair needed {} and the clean-up left {}.",
        gb(off.freed),
        gb(off.needed),
        gb(off.free)
    )
}

/// `hiberfil.sys`'s size, or `None` when there is no such file (hibernation already off) or it cannot be read.
fn hiberfil_bytes() -> Option<u64> {
    let drive = std::env::var("SystemDrive").unwrap_or_else(|_| "C:".to_string());
    std::fs::metadata(format!("{drive}\\hiberfil.sys")).ok().map(|meta| meta.len())
}

/// `powercfg /hibernate off`, from System32, within a minute. `true` when it said so.
fn turn_hibernation_off() -> bool {
    let root = std::env::var("SystemRoot").unwrap_or_else(|_| "C:\\Windows".to_string());
    let mut command = Command::new(format!("{root}\\System32\\powercfg.exe"));
    command.args(["/hibernate", "off"]);
    match os_update::run_within(command, Duration::from_secs(60)) {
        Ok(output) if output.status.success() => true,
        Ok(output) => {
            logging::warn(&format!("disk clean-up: powercfg /hibernate off failed ({}): {}", output.status, String::from_utf8_lossy(&output.stderr).trim()));
            false
        }
        Err(err) => {
            logging::warn(&format!("disk clean-up: powercfg /hibernate off did not run: {err:#}"));
            false
        }
    }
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
    /// Steps the script cut short at their 5-minute limit ("<step>: stopped after 5 minutes", IP-1335).
    #[serde(deserialize_with = "one_or_many")]
    pub stopped_steps: Vec<String>,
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
    /// The Downloads warning, until the run it announced.
    warning: Option<Warning>,
}

/// Guards `disk-cleanup.json`: the tray's poll stamps the warning shown (`take_notice`, on the restart worker) while the
/// service thread runs the clean-up.
static STATE_LOCK: std::sync::Mutex<()> = std::sync::Mutex::new(());

/// The state, read under [`STATE_LOCK`]: a read beside a write could see half a file, which reads as no state at all.
fn read_state() -> State {
    let _guard = STATE_LOCK.lock().unwrap_or_else(|poisoned| poisoned.into_inner());
    State::load()
}

/// Loads the state, changes it and saves it, under [`STATE_LOCK`], so neither thread saves over what the other wrote.
fn update_state<T>(change: impl FnOnce(&mut State) -> T) -> T {
    let _guard = STATE_LOCK.lock().unwrap_or_else(|poisoned| poisoned.into_inner());
    let mut state = State::load();
    let out = change(&mut state);
    state.save();
    out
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
    let space = crate::update_download::system_drive_space();
    let (free_bytes, size_bytes) = (space.map(|(free, _)| free), space.map(|(_, size)| size));
    let short_of_space = config::repair_short_of_space_marker_path().exists();
    let now = now_epoch();
    let state = read_state();
    if trigger(policy.enabled, policy.free_space_gb, free_bytes, size_bytes, short_of_space).is_none() || ran_recently(state.last_run, now) {
        return;
    }

    let facts = Facts {
        enabled: policy.enabled,
        free_space_gb: policy.free_space_gb,
        free_bytes,
        size_bytes,
        repair_short_of_space: short_of_space,
        last_run: state.last_run,
        now,
        is_server: crate::system_info::is_server(),
        in_maintenance: context.in_maintenance,
        busy: busy(),
        has_identity: context.has_identity,
    };
    let trigger = match due(&facts) {
        Due::No => return,
        Due::Held(why) => return logging::info(&format!("disk clean-up is due but held: {why}")),
        Due::Run(trigger) => trigger,
    };
    let profile = if policy.delete_old_downloads { who_to_warn() } else { None };
    match step(policy.delete_old_downloads, state.warning.as_ref(), profile.is_some(), now) {
        Step::Wait => {}
        Step::Warn => {
            let profile = profile.unwrap_or_default();
            logging::info(&format!("disk clean-up: due ({trigger:?}); warning {profile} that their Downloads will be emptied in the next hour"));
            update_state(|state| state.warning = Some(Warning { profile, queued_at: now, shown_at: None, answered_at: None }));
        }
        Step::Run(empty_downloads_of) => {
            logging::info(&format!("disk clean-up: starting ({:?}, {} free)", trigger, free_bytes.map_or_else(|| "unknown".to_string(), gb)));
            update_state(|state| state.warning = None);
            let _ = run_live(&policy, trigger, empty_downloads_of.as_deref());
            send_unsent(context);
        }
    }
}

/// The profile folder of the one person who can be warned: the only person signed in, at the console, with a tray
/// running to show the warning. With two people signed in, the warning could reach the wrong one, and the other's
/// Downloads would be emptied unwarned.
fn who_to_warn() -> Option<String> {
    let sessions = crate::presence::user_sessions().ok()?;
    let [(session, _)] = sessions.as_slice() else { return None };
    if crate::presence::console_session_id() != Some(*session) || crate::presence::console_tray_running() != Some(true) {
        return None;
    }
    session_profile(*session)
}

/// The profile folder of whoever is signed in to `session`, from their token.
fn session_profile(session: u32) -> Option<String> {
    use windows_sys::Win32::Foundation::{CloseHandle, HANDLE};
    use windows_sys::Win32::System::RemoteDesktop::WTSQueryUserToken;

    let mut token: HANDLE = std::ptr::null_mut();
    // SAFETY: a valid out-pointer; needs SE_TCB_NAME, which the service has as SYSTEM.
    if unsafe { WTSQueryUserToken(session, &mut token) } == 0 {
        return None;
    }
    let profile = crate::browser_probe::token_profile(token);
    // SAFETY: handed to us by WTSQueryUserToken and not used again.
    unsafe { CloseHandle(token) };
    profile.map(|path| path.to_string_lossy().into_owned())
}

/// The Downloads warning for the tray's poll (`restart_watch::answer`), once: stamps it shown. Its hour starts only when
/// the person answers the card ([`note_answered`]).
pub fn take_notice() -> Option<crate::restart_prompt::Notice> {
    let _guard = STATE_LOCK.lock().unwrap_or_else(|poisoned| poisoned.into_inner());
    let mut state = State::load();
    let warning = state.warning.as_mut().filter(|warning| warning.shown_at.is_none())?;
    warning.shown_at = Some(now_epoch());
    logging::info(&format!("disk clean-up: the tray is showing {} that their Downloads will be emptied in the next hour", warning.profile));
    state.save();
    Some(notice())
}

/// The person answered the warning's card (`restart_prompt::show_notice`, by way of `restart_watch::answer`): stamps it,
/// which starts its hour. Only a warning shown and not yet answered: a late answer to one the run already gave up on
/// stamps nothing.
pub fn note_answered() {
    let now = now_epoch();
    update_state(|state| {
        if let Some(warning) = state.warning.as_mut().filter(|warning| warning.shown_at.is_some() && warning.answered_at.is_none()) {
            warning.answered_at = Some(now);
            logging::info(&format!("disk clean-up: {} answered the warning; their Downloads will be emptied in the next hour", warning.profile));
        }
    });
}

impl Warning {
    /// Shown to the person and not answered yet: an OK pressed on any notice's card now would be read as its answer
    /// (`restart_prompt::Command::NoticeAnswered` names no notice).
    pub(crate) fn awaits_answer(&self) -> bool {
        self.shown_at.is_some() && self.answered_at.is_none()
    }
}

/// Whether the Downloads warning's card may be on the person's screen unanswered. The plug-in card (`battery_notice`) waits
/// for it: one OK would answer both, and the answer decides when a person's files are deleted.
pub(crate) fn warning_awaits_answer() -> bool {
    read_state().warning.as_ref().is_some_and(Warning::awaits_answer)
}

/// The warning as the tray shows it: a card like the restart prompts, or the balloon on a tray too old for the card.
fn notice() -> crate::restart_prompt::Notice {
    crate::restart_prompt::Notice {
        title: NOTICE_TITLE.to_string(),
        text: NOTICE_TEXT.to_string(),
        popup: Some(crate::restart_prompt::NoticePopup {
            eyebrow: "Disk space".to_string(),
            body: NOTICE_BODY.to_string(),
            warning_title: "Keep what you need".to_string(),
            warning: NOTICE_WARNING.to_string(),
            open_downloads: true,
        }),
        kind: Some(crate::restart_prompt::NoticeKind::Downloads),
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
        size_bytes: None,
        repair_short_of_space: false,
        last_run: None,
        now: now_epoch(),
        is_server: crate::system_info::is_server(),
        in_maintenance,
        busy: busy(),
        has_identity: true,
    };
    if let Some(hold) = held(&facts) {
        return (if hold.passes() { "deferred" } else { "skipped" }, hold.words());
    }
    match run_live(&policy, Trigger::Requested, None) {
        Ok(result) => ("done", summary(&result)),
        Err(err) => ("failed", format!("The clean-up did not finish: {err:#}")),
    }
}

/// Runs the clean-up for real and records it: the time first, so a run that is killed half way still counts against the
/// 24 hours, then the event to send. `empty_downloads_of`: the warned profile, whose Downloads is emptied.
fn run_live(policy: &DiskCleanupPolicy, trigger: Trigger, empty_downloads_of: Option<&str>) -> Result<CleanupResult> {
    update_state(|state| state.last_run = Some(now_epoch()));
    // Read before it is deleted: whether the repair was short of space, and by how much, decides about hibernation below.
    let short_of_space = crate::update_repair::short_of_space_marker();
    let hiberfile = hiberfil_bytes();
    // The update's reason to clean is spent; the marker is left again if it is still short.
    let _ = std::fs::remove_file(config::repair_short_of_space_marker_path());

    let outcome = execute(policy, false, empty_downloads_of, &config::disk_cleanup_script_path(), Some(&config::disk_cleanup_log_path()));
    let mut detail = match &outcome {
        Ok(result) => summary(result),
        Err(err) => format!("The clean-up did not finish: {err:#}"),
    };
    if let (Some(profile), Ok(_)) = (empty_downloads_of, &outcome) {
        detail = format!("Emptied the Downloads folder in {profile}, except files in use, an hour after the person signed in answered the warning. {detail}");
    }
    if let Ok(result) = &outcome {
        if let Some(off) = hibernation_to_turn_off(trigger, short_of_space, policy.free_space_gb, result.free_after, hiberfile) {
            if turn_hibernation_off() {
                detail = format!("{} {detail}", hibernation_words(&off));
            }
        }
    }
    let detail = cut(&detail, MAX_DETAIL_CHARS);
    logging::info(&format!("disk clean-up: {detail}"));
    update_state(|state| state.unsent = Some(Unsent { at: now_epoch(), source: trigger.source().to_string(), detail }));
    outcome
}

/// Writes the script with a BOM to `script_path`, runs it with `-File` (its 30 KB is near `-Command`'s limit), deletes it
/// and reads the result. The output goes to `log_path` when there is one.
fn execute(policy: &DiskCleanupPolicy, dry_run: bool, empty_downloads_of: Option<&str>, script_path: &Path, log_path: Option<&Path>) -> Result<CleanupResult> {
    let keep_setup_folders = os_update::reboot_pending() || crate::repair_install::busy() || crate::feature_update::running();
    let mut bytes = vec![0xEF, 0xBB, 0xBF];
    bytes.extend_from_slice(script_text(&policy.sanitised(), dry_run, keep_setup_folders, empty_downloads_of).as_bytes());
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
    let Some(unsent) = read_state().unsent else { return };
    if now_epoch().saturating_sub(unsent.at) > UNSENT_FOR_SECS {
        update_state(|state| state.unsent = None);
        return;
    }
    if !context.has_identity {
        return;
    }
    let Some(occurred_utc) = format_utc(unsent.at) else { return };
    let event = HealthEvent { occurred_utc, kind: EVENT_KIND, source: unsent.source.clone(), detail: Some(unsent.detail.clone()) };
    match health::post_events(context.client, context.config, context.serial_number, &[event]) {
        Ok(()) => update_state(|state| state.unsent = None),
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
    let result = execute(&policy, true, None, &script_path, None)?;
    println!("\n{}", summary(&result));
    Ok(())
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
            size_bytes: None,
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
        assert_eq!(due(&Facts { free_space_gb: 3, free_bytes: Some(12 * GIB), ..low_on_space() }), Due::No);
    }

    #[test]
    fn a_drive_with_a_tenth_of_its_size_free_or_less_runs_over_the_threshold() {
        let drive = |free: u64, size: u64| Facts { free_bytes: Some(free), size_bytes: Some(size), ..low_on_space() };
        assert_eq!(due(&drive(25 * GIB, 250 * GIB)), Due::Run(Trigger::TenPercentFree));
        assert_eq!(due(&drive(25 * GIB + 1, 250 * GIB)), Due::No);
        assert_eq!(due(&drive(30 * GIB, 1000 * GIB)), Due::Run(Trigger::TenPercentFree));
        // Under the policy's threshold, that is the reason given.
        assert_eq!(due(&drive(4 * GIB, 250 * GIB)), Due::Run(Trigger::LowSpace));
        // A size that could not be read, or reads as nothing, sets nothing off.
        assert_eq!(due(&Facts { free_bytes: Some(25 * GIB), ..low_on_space() }), Due::No);
        assert_eq!(due(&drive(25 * GIB, 0)), Due::No);
    }

    #[test]
    fn under_the_room_windows_updates_need_it_runs_whatever_the_threshold() {
        let facts = Facts { free_space_gb: 3, ..low_on_space() };
        assert_eq!(due(&Facts { free_bytes: Some(crate::update_download::MIN_FREE_BYTES - 1), ..facts.clone() }), Due::Run(Trigger::UpdateShortOfSpace));
        assert_eq!(due(&Facts { free_bytes: Some(crate::update_download::MIN_FREE_BYTES), ..facts }), Due::No);
    }

    #[test]
    fn free_space_that_could_not_be_read_is_not_low() {
        assert_eq!(due(&Facts { free_bytes: None, ..low_on_space() }), Due::No);
    }

    #[test]
    fn an_update_that_failed_for_space_runs_it_on_a_drive_over_the_threshold() {
        let facts = Facts { free_bytes: Some(14 * GIB), repair_short_of_space: true, ..low_on_space() };
        assert_eq!(due(&facts), Due::Run(Trigger::UpdateShortOfSpace));
        assert_eq!(due(&Facts { free_bytes: None, ..facts }), Due::Run(Trigger::UpdateShortOfSpace));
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
        let text = script_text(&policy, true, false, None);
        assert!(text.starts_with(os_update::UTF8_OUTPUT));
        let head: Vec<&str> = text.lines().skip(1).take(8).collect();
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
                "$emptyDownloadsOf = ''",
            ]
        );
        assert!(text.ends_with(SCRIPT));
        let warned = script_text(&policy, false, false, Some(r"C:\Users\pat"));
        assert!(warned.contains("\n$emptyDownloadsOf = 'C:\\Users\\pat'\n"));
    }

    #[test]
    fn a_profile_path_cannot_end_its_string_early() {
        assert_eq!(ps_quote(r"C:\Users\o'brien"), r"'C:\Users\o''brien'");
        // PowerShell ends a single-quoted string at the curly quotes too.
        assert_eq!(ps_quote("C:\\Users\\o\u{2019}brien"), "'C:\\Users\\o\u{2019}\u{2019}brien'");
        assert_eq!(ps_quote("\u{2018}\u{201A}\u{201B}"), "'\u{2018}\u{2018}\u{201A}\u{201A}\u{201B}\u{201B}'");
        assert_eq!(ps_quote(""), "''");
    }

    fn shown(ago: u64) -> Warning {
        Warning { profile: r"C:\Users\pat".to_string(), queued_at: NOW - ago - 20, shown_at: Some(NOW - ago), answered_at: None }
    }

    /// Shown a few minutes before it was answered, `ago` seconds before now.
    fn answered(ago: u64) -> Warning {
        Warning { answered_at: Some(NOW - ago), ..shown(ago + 300) }
    }

    #[test]
    fn a_due_run_warns_first_and_empties_downloads_after_the_hour() {
        assert_eq!(step(true, None, true, NOW), Step::Warn);
        assert_eq!(step(true, Some(&answered(60)), true, NOW), Step::Wait);
        assert_eq!(step(true, Some(&answered(WARNING_LEAD_SECS - 1)), true, NOW), Step::Wait);
        assert_eq!(step(true, Some(&answered(WARNING_LEAD_SECS)), true, NOW), Step::Run(Some(r"C:\Users\pat".to_string())));
        // Whoever is signed in by then: the person warned is the one emptied.
        assert_eq!(step(true, Some(&answered(WARNING_LEAD_SECS)), false, NOW), Step::Run(Some(r"C:\Users\pat".to_string())));
        // Answered late in the card's time: the hour runs from the answer, not from when it went up.
        let late = Warning { answered_at: Some(NOW - 600), ..shown(WARNING_LEAD_SECS) };
        assert_eq!(step(true, Some(&late), true, NOW), Step::Wait);
    }

    #[test]
    fn a_card_nobody_answered_empties_nothing() {
        // Still up, waiting for an answer.
        assert_eq!(step(true, Some(&shown(WARNING_LEAD_SECS - 1)), true, NOW), Step::Wait);
        // It timed out on a locked screen, or was closed with its close box: the days rule alone, never the empty-all.
        assert_eq!(step(true, Some(&shown(WARNING_LEAD_SECS)), true, NOW), Step::Run(None));
        assert_eq!(step(true, Some(&shown(WARNING_LEAD_SECS)), false, NOW), Step::Run(None));
    }

    #[test]
    fn nobody_to_warn_runs_at_once_with_the_days_rule_alone() {
        assert_eq!(step(true, None, false, NOW), Step::Run(None));
        // Downloads switched off: nothing in it is deleted, so nothing to warn of.
        assert_eq!(step(false, None, true, NOW), Step::Run(None));
        assert_eq!(step(false, Some(&answered(WARNING_LEAD_SECS)), true, NOW), Step::Run(None));
    }

    #[test]
    fn a_warning_the_tray_never_showed_empties_nothing() {
        let queued = |ago: u64| Warning { profile: "p".to_string(), queued_at: NOW - ago, shown_at: None, answered_at: None };
        assert_eq!(step(true, Some(&queued(60)), true, NOW), Step::Wait, "the tray polls every 30 seconds");
        assert_eq!(step(true, Some(&queued(WARNING_LEAD_SECS)), true, NOW), Step::Run(None));
    }

    #[test]
    fn a_stale_warning_is_given_again_and_a_future_one_counts_as_stale() {
        assert_eq!(step(true, Some(&answered(WARNING_STALE_SECS)), true, NOW), Step::Warn);
        assert_eq!(step(true, Some(&answered(WARNING_STALE_SECS)), false, NOW), Step::Run(None));
        let ahead = Warning { answered_at: Some(NOW + 3600), ..shown(0) };
        assert_eq!(step(true, Some(&ahead), true, NOW), Step::Warn);
    }

    #[test]
    fn an_older_agents_state_reads_with_no_warning() {
        let state: State = serde_json::from_str(r#"{"last_run":5,"unsent":null}"#).unwrap();
        assert_eq!(state, State { last_run: Some(5), ..State::default() });
        // A warning written before answers were counted reads as unanswered, so it can only fall back to the days rule.
        let state: State = serde_json::from_str(r#"{"last_run":5,"unsent":null,"warning":{"profile":"p","queued_at":1,"shown_at":2}}"#).unwrap();
        assert_eq!(state.warning.unwrap().answered_at, None);
    }

    #[test]
    fn a_warning_awaits_its_answer_from_shown_until_answered() {
        let mut warning = Warning { profile: "p".into(), queued_at: 1, shown_at: None, answered_at: None };
        assert!(!warning.awaits_answer(), "not yet shown");
        warning.shown_at = Some(2);
        assert!(warning.awaits_answer());
        warning.answered_at = Some(3);
        assert!(!warning.awaits_answer());
    }

    #[test]
    fn the_warning_is_a_card_like_the_restart_prompt_that_return_cannot_answer() {
        let notice = notice();
        let card = crate::restart_prompt::notice_card(&notice.title, notice.popup.as_ref().unwrap());
        assert_eq!(card.title, "Your Downloads folder will be emptied");
        assert!(card.body.unwrap().contains("In the next hour") && card.callout.as_ref().unwrap().text.contains("somewhere safe"));
        assert_eq!(card.callout.unwrap().tone, crate::popup::Tone::Warning);
        assert_eq!(card.buttons.iter().map(|button| button.label.as_str()).collect::<Vec<_>>(), ["Open Downloads", "OK"]);
        assert_eq!(card.buttons[crate::restart_prompt::OPEN_DOWNLOADS_BUTTON].label, "Open Downloads");
        assert_eq!(card.buttons[crate::restart_prompt::OPEN_DOWNLOADS_BUTTON].style, crate::popup::ButtonStyle::Primary);
        // Answering starts the hour, so a stray Return or Space as the card takes the foreground must not answer it.
        assert_eq!(card.focused, crate::popup::NO_FOCUS);
        // An older tray reads the reply without the card and shows the balloon.
        let json = serde_json::to_string(&notice).unwrap();
        let older: serde_json::Value = serde_json::from_str(&json).unwrap();
        assert_eq!((older["title"].as_str(), older["text"].as_str()), (Some(NOTICE_TITLE), Some(NOTICE_TEXT)));
        assert_eq!(serde_json::from_str::<crate::restart_prompt::Notice>(&json).unwrap(), notice);
        let balloon: crate::restart_prompt::Notice = serde_json::from_str(r#"{"title":"t","text":"x"}"#).unwrap();
        assert_eq!(balloon.popup, None);
    }

    #[test]
    fn the_notice_fits_a_tray_balloon() {
        // NOTIFYICONDATAW's szInfoTitle and szInfo hold 64 and 256 UTF-16 units, with the NUL.
        assert!(NOTICE_TITLE.encode_utf16().count() < 64);
        assert!(NOTICE_TEXT.encode_utf16().count() < 256);
        assert!(NOTICE_TEXT.contains("somewhere safe") && NOTICE_TEXT.contains("next hour"));
    }

    #[test]
    fn the_script_names_every_variable_the_agent_sets_and_prints_a_result() {
        for name in ["$DryRun", "$keepSetupFolders", "$deleteProfiles", "$profileDays", "$removeOrphanFolders", "$deleteOldDownloads", "$downloadsDays", "$emptyDownloadsOf"] {
            assert!(SCRIPT.matches(name).count() > 1, "{name} is set but never read");
        }
        assert!(SCRIPT.contains("RESULT="));
        assert!(SCRIPT.is_ascii(), "Windows PowerShell 5.1 reads the file in the ANSI code page");
    }

    #[test]
    fn the_script_removes_winre_agent_leftovers_only_once_a_day_old_and_never_through_a_link() {
        assert!(SCRIPT.contains("$WinREAgent"));
        let at = SCRIPT.find("WinREAgent\"").expect("the step");
        let step = &SCRIPT[at..at + 2500];
        assert!(step.contains("Test-Redirected $reAgent"), "no junction or link");
        assert!(step.contains("AddDays(-1)"), "a day old");
        assert!(step.contains("Remove-Safely"));
    }

    #[test]
    fn takeown_and_icacls_only_run_after_the_link_and_owner_check() {
        assert!(SCRIPT.contains("function Get-UnsafeToTakeOver"));
        let helper = &SCRIPT[SCRIPT.find("function Get-UnsafeToTakeOver").unwrap()..SCRIPT.find("function Remove-Safely").unwrap()];
        assert!(helper.contains("ReparsePoint"), "directories under it are checked for links");
        assert!(helper.contains("S-1-5-18") && helper.contains("S-1-5-32-544") && helper.contains("S-1-5-80-956008885"), "SYSTEM, Administrators, TrustedInstaller");
        assert!(helper.contains("GetOwner"));
        // Both steps: the check comes before takeown in the same step, and every takeown follows one.
        assert_eq!(SCRIPT.matches("takeown.exe").count(), 2);
        assert_eq!(SCRIPT.matches("Get-UnsafeToTakeOver $").count(), 2);
        for step in ["$leftover", "$reAgent"] {
            let check = SCRIPT.find(&format!("Get-UnsafeToTakeOver {step}")).expect("checked");
            let take = SCRIPT[check..].find("takeown.exe").expect("then taken over") + check;
            let icacls = SCRIPT[check..].find("icacls.exe").unwrap() + check;
            assert!(check < take && take < icacls);
            assert!(SCRIPT[check..take].contains("SKIPPING"), "and says why when it skips");
        }
    }

    #[test]
    fn every_removal_step_and_every_measure_has_a_five_minute_limit() {
        assert!(SCRIPT.contains("$stepLimitSeconds = 300"));
        let measure = &SCRIPT[SCRIPT.find("function Measure-Bytes").unwrap()..SCRIPT.find("function Remove-Safely").unwrap()];
        assert!(measure.contains("Stopwatch") && measure.contains("$stepLimitSeconds"), "Measure-Bytes checks the clock in its loop");
        let junk = &SCRIPT[SCRIPT.find("function Remove-Junk").unwrap()..SCRIPT.find("$sys = $env:SystemDrive").unwrap()];
        assert_eq!(junk.matches("$stepClock.Elapsed.TotalSeconds -gt $stepLimitSeconds").count(), 2, "both the preview and the removal loop");
        assert!(SCRIPT.contains("stopped after 5 minutes") && SCRIPT.contains("stoppedSteps"));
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
        let state = State { last_run: Some(NOW), unsent: Some(Unsent { at: NOW, source: "s".into(), detail: "d".into() }), warning: Some(shown(60)) };
        let text = serde_json::to_string(&state).unwrap();
        assert_eq!(serde_json::from_str::<State>(&text).unwrap(), state);
        assert_eq!(serde_json::from_str::<State>("{}").unwrap(), State::default());
    }

    #[test]
    fn the_event_time_is_rfc3339_utc() {
        assert_eq!(format_utc(1_800_000_000).as_deref(), Some("2027-01-15T08:00:00Z"));
    }

    /// IP-1210: DISM `/StartComponentCleanup` used to run first with `-Wait`, so the kill at the budget lost every other
    /// phase's result. It is the last phase, started without waiting, and given what is left of 50 minutes.
    #[test]
    fn the_component_store_clean_up_is_last_and_is_left_running_when_its_time_is_up() {
        let script = SCRIPT;
        let dism = script.find("/StartComponentCleanup /Quiet").expect("DISM is run");
        for phase in ["Phase 1:", "Phase 1b:", "Phase 1e:", "Phase 1f:", "Phase 2:", "Phase 3:"] {
            assert!(script.find(phase).unwrap() < dism, "{phase} runs before DISM");
        }
        assert!(dism < script.rfind("RESULT=").unwrap(), "DISM is before the result is printed");
        assert!(script.contains("$started = Get-Date"));
        assert!(script.find("$started = Get-Date").unwrap() < script.find("Phase 1:").unwrap(), "the clock starts at the top");
        let line = script.lines().find(|line| line.contains("/StartComponentCleanup /Quiet")).unwrap();
        assert!(line.contains("-PassThru") && !line.contains("-Wait") && !line.contains("-NoNewWindow"), "{line}");
        assert!(script.contains("$dism.WaitForExit($leftMs)") && script.contains("50 * 60"));
        assert!(script.contains("Get-Process -Name Dism"), "not started beside a DISM already running");
        assert!(script.contains("Component store clean-up is still running after $minutes minutes; it finishes by itself"));
        assert!(!script.contains("$dism.Kill") && !script.contains("Stop-Process"), "a servicing operation is never killed");
        assert!(BUDGET > Duration::from_secs(50 * 60), "the script ends before the agent's kill");
    }

    const BIG: u64 = 40 * GIB;

    #[test]
    fn hibernation_is_turned_off_when_the_repair_was_short_and_the_clean_up_left_it_short() {
        // The marker's own figure.
        let off = hibernation_to_turn_off(Trigger::UpdateShortOfSpace, Some(Some(16 * GIB)), 15, Some(10 * GIB), Some(BIG));
        assert_eq!(off, Some(HibernationOff { needed: 16 * GIB, free: 10 * GIB, freed: BIG }));
        // Whatever set the run off: the marker existing is what counts.
        assert!(hibernation_to_turn_off(Trigger::LowSpace, Some(Some(16 * GIB)), 15, Some(10 * GIB), Some(BIG)).is_some());
        // An empty marker aims for the policy's free space.
        let empty = hibernation_to_turn_off(Trigger::UpdateShortOfSpace, Some(None), 15, Some(14 * GIB), Some(BIG)).unwrap();
        assert_eq!(empty.needed, 15 * GIB);
        assert!(hibernation_to_turn_off(Trigger::UpdateShortOfSpace, Some(None), 15, Some(15 * GIB), Some(BIG)).is_none(), "at the figure is enough");
    }

    #[test]
    fn hibernation_is_left_alone_with_no_marker_no_hiberfile_enough_space_or_a_request() {
        assert_eq!(hibernation_to_turn_off(Trigger::LowSpace, None, 15, Some(GIB), Some(BIG)), None, "no marker");
        assert_eq!(hibernation_to_turn_off(Trigger::UpdateShortOfSpace, Some(Some(16 * GIB)), 15, Some(GIB), None), None, "hiberfil.sys absent");
        assert_eq!(hibernation_to_turn_off(Trigger::UpdateShortOfSpace, Some(Some(16 * GIB)), 15, Some(20 * GIB), Some(BIG)), None, "enough space after");
        assert_eq!(hibernation_to_turn_off(Trigger::UpdateShortOfSpace, Some(Some(16 * GIB)), 15, None, Some(BIG)), None, "free space unreadable");
        assert_eq!(hibernation_to_turn_off(Trigger::Requested, Some(Some(16 * GIB)), 15, Some(GIB), Some(BIG)), None, "never on a requested run");
    }

    #[test]
    fn the_detail_says_what_hibernation_freed_and_why() {
        let words = hibernation_words(&HibernationOff { needed: 16 * GIB, free: 10 * GIB, freed: 32 * GIB });
        assert_eq!(words, "Hibernation was turned off to free 32.0 GB, because a Windows update repair needed 16.0 GB and the clean-up left 10.0 GB.");
    }
}
