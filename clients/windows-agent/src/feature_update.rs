//! Windows feature upgrades ("Windows 11, version 26H2"), installed up to the release an administrator named on the
//! patching policy (`windowsTargetRelease`, Settings > Patching Policy). Off while that is blank, which it is until
//! somebody sets it.
//!
//! **Windows Update's own feature upgrade, never a maker's tool or an ISO.** The check-in's search lists what Windows
//! Update offers this PC in the Upgrades category (`os_update::OsUpdateStatus::upgrades`); this takes the newest offered
//! release above the PC's own and no newer than the target, and installs it alone (`os_update::install_feature_upgrade`).
//! An upgrade Microsoft holds back from a model (a safeguard hold) is simply not offered, so it is not installed either.
//! When nothing is offered, `feature_repair` reads Windows' own verdict to find out why and repairs what it can, up to an
//! upgrade from Kintsugi's ISO for a build Microsoft no longer services ([`Decision::NotOffered`]).
//!
//! **Alone, in the background, and finished by a restart somebody else orders.** The ordinary install skips the Upgrades
//! category because in one batch a feature upgrade took the security update down with it. This runs on its own thread
//! after the hourly check-in (it is gigabytes and can take an hour or more), stages the upgrade, and stops: Windows
//! finishes it at the next restart, which the restart policy orders when it is switched on, like any update that needs one.
//!
//! **It waits for the ordinary work first.** Not while a Windows update is waiting (they go in first, so a PC is fully
//! patched on its old release before it moves), not while a restart is already pending (an upgrade staged on top of
//! another restart is two changes in one boot), not while any other install of Windows runs, never in maintenance mode or
//! on Windows Server, only on mains power, and not on a metered line or with too little disk or battery
//! (`update_repair::repair_blocked`, the same rules as the repair ladder's download). A failure waits three days
//! ([`RETRY_AFTER_FAILURE_SECS`]): it is on Failed Updates, filed under `Windows` like any failed Windows update.
//!
//! **Patch now lifts that wait, and only that** ([`lift_retry_pause`], IP-1177). An administrator's Patch now for the host
//! (the forced run named `Windows`, collected by the service) clears the last failure, and the service tries the upgrade at
//! once (`Agent::tick_feature_update_if_lifted`) under every other rule here; whatever still holds it is tried again at
//! the next hourly tick. The automatic path keeps its three days. Nothing else starts the wait but a try that ran and
//! failed: a try refused because another install was running ([`os_update::NotStarted`]) or cut short by a restart or
//! shutdown is not a failure of the upgrade, is not reported, and does not wait ([`record_failure`]), until the third such
//! shutdown in a row ([`SHUTDOWN_DROPS_BEFORE_REPORT`]), which is reported and waited for like any failure.

use std::sync::atomic::{AtomicBool, Ordering};

use serde::{Deserialize, Serialize};

use crate::config::{self, Config};
use crate::{logging, os_update};

/// Set while the worker thread installs an upgrade. `os_update::install` and the silent pass refuse while it is, and the
/// self-update waits, since restarting the service would lose the install's result.
static WORKER: AtomicBool = AtomicBool::new(false);

/// How long after a failed feature upgrade the next is tried. Longer than the ordinary install's day: an upgrade that fails
/// usually fails for the PC's own reasons (a driver, an application, space), which an hour or a day do not change.
pub const RETRY_AFTER_FAILURE_SECS: u64 = 3 * 24 * 60 * 60;

/// Whether a feature upgrade is installing now, or `feature_repair` is repairing Windows' upgrade check: both run DISM or
/// Windows Update's servicing, so everything that waits for one waits for the other.
pub fn running() -> bool {
    WORKER.load(Ordering::SeqCst)
}

/// The worker thread's claim on [`WORKER`], released when it is dropped, a panic included. `feature_repair` takes it for
/// the appraiser's repair, so `os_update::install`, the repair install and the self-update wait for that too.
pub(crate) struct Worker;

impl Worker {
    /// The claim, or `None` when another worker holds it.
    pub(crate) fn claim() -> Option<Worker> {
        (!WORKER.swap(true, Ordering::SeqCst)).then_some(Worker)
    }
}

impl Drop for Worker {
    fn drop(&mut self) {
        WORKER.store(false, Ordering::SeqCst);
    }
}

/// A feature release as `(year, half)`: `"26H2"` is `(26, 2)`. Ordered as releases are.
pub type Release = (u8, u8);

/// Reads Microsoft's spelling of a release, `YYH1` or `YYH2`, ignoring case and surrounding spaces. The server holds the
/// target to the same shape (`PatchingPolicySettings.IsWindowsRelease`).
pub fn parse_release(text: &str) -> Option<Release> {
    let text = text.trim().as_bytes();
    match text {
        [y1, y2, h, half] if y1.is_ascii_digit() && y2.is_ascii_digit() && h.eq_ignore_ascii_case(&b'h') && matches!(half, b'1' | b'2') => {
            Some(((y1 - b'0') * 10 + (y2 - b'0'), half - b'0'))
        }
        _ => None,
    }
}

/// The release an update's title names: its first word shaped like one ("Windows 11, version 26H2" → 26H2). Read from the
/// title because Windows Update gives no other field for it; the word is the same in every language Windows ships.
pub fn release_in_title(title: &str) -> Option<Release> {
    title
        .split(|c: char| !c.is_ascii_alphanumeric())
        .find_map(parse_release)
}

/// Which offered upgrade to install: the newest release above `current` and no newer than `target`. `None` when Windows
/// Update offers none in that range.
pub fn choose(offered: &[(String, String)], current: Release, target: Release) -> Option<&(String, String)> {
    offered
        .iter()
        .filter_map(|upgrade| release_in_title(&upgrade.1).map(|release| (release, upgrade)))
        .filter(|(release, _)| *release > current && *release <= target)
        .max_by_key(|(release, _)| *release)
        .map(|(_, upgrade)| upgrade)
}

/// Everything [`decide`] decides on, read by [`tick`].
#[derive(Debug, Clone)]
pub struct Inputs {
    pub target: Option<Release>,
    pub current: Option<Release>,
    /// What [`choose`] picked from the check-in's search.
    pub upgrade: Option<(String, String)>,
    pub worker_running: bool,
    pub in_maintenance: bool,
    pub is_server: bool,
    pub has_identity: bool,
    pub quality_update_waiting: bool,
    pub restart_pending: bool,
    /// Why another install of Windows is in the way (an update, the repair install, a `wusa`), if one is.
    pub other_install: Option<&'static str>,
    pub last_failed: Option<u64>,
    pub now: u64,
}

#[derive(Debug, PartialEq, Eq)]
pub enum Decision {
    /// Install this `(UpdateID, Title)`, subject to the host checks [`tick`] makes last (power, disk, metered).
    Install(String, String),
    /// Left for now, for this reason, which is logged.
    Skip(String),
    /// Off, or already on the target, or already installing: nothing to say every hour.
    Quiet,
    /// Everything allows an upgrade and Windows Update offers none: `feature_repair` finds out why.
    NotOffered,
}

/// The whole rule but the host's power, disk and network, which cost a PowerShell run and are read only when this says
/// install. Pure, so it is pinned by tests.
pub fn decide(inputs: &Inputs) -> Decision {
    let Some(target) = inputs.target else { return Decision::Quiet };
    let Some(current) = inputs.current else {
        return Decision::Skip("could not read this PC's Windows release".into());
    };
    if current >= target || inputs.worker_running {
        return Decision::Quiet;
    }
    let skip = |reason: &str| Decision::Skip(reason.to_string());
    if inputs.in_maintenance {
        return skip("this host is in maintenance mode");
    }
    if inputs.is_server {
        return skip("this is a Windows Server, which is upgraded by its owner");
    }
    if !inputs.has_identity {
        return skip("this agent has no identity, so the result could not be reported");
    }
    if inputs.quality_update_waiting {
        return skip("the ordinary Windows updates waiting go in first");
    }
    if inputs.restart_pending {
        // Also the upgrade's own restart, once it is staged: Windows Update then no longer offers it, and that restart finishes it.
        return skip("a restart is waiting, and comes first (if the upgrade is already staged, that restart finishes it)");
    }
    if let Some(reason) = inputs.other_install {
        return skip(reason);
    }
    if retry_paused(inputs).is_some() {
        return skip(RETRY_WAIT);
    }
    match &inputs.upgrade {
        Some((id, title)) => Decision::Install(id.clone(), title.clone()),
        None => Decision::NotOffered,
    }
}

/// [`decide`]'s reason while the three-day wait after a failure runs.
const RETRY_WAIT: &str = "the last try failed less than three days ago, and the failure is on Failed Updates";

/// When the last try failed, while the three-day wait after it still runs; `None` once it is over or with no failure.
fn retry_paused(inputs: &Inputs) -> Option<u64> {
    inputs.last_failed.filter(|failed| inputs.now < failed.saturating_add(RETRY_AFTER_FAILURE_SECS))
}

/// How many failed tries in a row under a restart or shutdown request (`upgrade::shutting_down`) are dropped before the
/// next is treated as a real failure: reported and waited for. `shutting_down` holds for 15 minutes after a request, so a
/// real failure that lands in that time is dropped too, and on a PC restarted that often it would never be seen (Roman's
/// review of #347).
pub const SHUTDOWN_DROPS_BEFORE_REPORT: u32 = 3;

/// What this keeps between hours: when the last try failed, and how many tries in a row a restart has cut short.
#[derive(Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
struct State {
    #[serde(default)]
    last_failed: Option<u64>,
    /// Failed tries in a row dropped because Windows was shutting down ([`record_failure`]). Defaulted, so a
    /// feature-update.json written before it still loads.
    #[serde(default)]
    shutdown_drops: u32,
    /// The upgrade staged and waiting for the restart that finishes it ([`decide_rollback`]). Defaulted, so a file written
    /// before it still loads.
    #[serde(default)]
    staged: Option<Staged>,
}

/// An upgrade that staged (it was reported patched with a restart required), kept until a boot shows whether it took.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
struct Staged {
    /// The release it stages, `"26H2"`.
    release: String,
    /// What the PC ran before: `DisplayVersion` (`"25H2"`) and the build with its revision (`"26200.9974"`).
    from_display_version: String,
    from_build: String,
    /// When it staged (epoch seconds): a boot later than this is the restart that was to finish it.
    at: u64,
}

impl State {
    /// An upgrade that installed: no wait, and the run of tries cut short by a restart is over.
    fn installed(&mut self) {
        self.last_failed = None;
        self.shutdown_drops = 0;
    }

    /// Forgets the last failure, so [`decide`] no longer waits for it. Whether there was one to forget.
    fn lift_pause(&mut self) -> bool {
        self.last_failed.take().is_some()
    }

    fn load() -> Self {
        std::fs::read_to_string(config::feature_update_state_path()).ok().and_then(|text| serde_json::from_str(&text).ok()).unwrap_or_default()
    }

    fn save(&self) {
        let written = serde_json::to_string(self).map_err(anyhow::Error::from).and_then(|text| std::fs::write(config::feature_update_state_path(), text).map_err(Into::into));
        if let Err(err) = written {
            logging::warn(&format!("could not save the feature upgrade's state: {err:#}"));
        }
    }
}

/// Lifts the three-day wait after a failed feature upgrade, for an administrator's Patch now (`service`'s
/// `forced_patch_runs`). Whether a wait was lifted, so the service tries the upgrade now only when there was one. Nothing
/// else is touched: [`decide`] and [`host_blocks`] still hold the upgrade for everything else they hold it for.
pub fn lift_retry_pause() -> bool {
    let mut state = State::load();
    if !state.lift_pause() {
        return false;
    }
    state.save();
    logging::info("an administrator's Patch now lifted the feature upgrade's three-day wait after its last failure");
    true
}

/// This PC's `DisplayVersion` ("25H2"), which Windows 10 21H2 and every Windows 11 carry.
fn display_version() -> Option<String> {
    use winreg::enums::{HKEY_LOCAL_MACHINE, KEY_READ, KEY_WOW64_64KEY};
    let key = winreg::RegKey::predef(HKEY_LOCAL_MACHINE)
        .open_subkey_with_flags(r"SOFTWARE\Microsoft\Windows NT\CurrentVersion", KEY_READ | KEY_WOW64_64KEY)
        .ok()?;
    key.get_value("DisplayVersion").ok()
}

/// This PC's own feature release, from `DisplayVersion` ("25H2").
pub(crate) fn current_release() -> Option<Release> {
    parse_release(&display_version()?)
}

/// What a boot after an upgrade staged shows.
#[derive(Debug, PartialEq, Eq)]
enum Rollback {
    /// Nothing staged.
    NoRecord,
    /// No boot since it staged, or a restart is still pending: look again at the next tick.
    Waiting,
    /// `DisplayVersion` is the staged release: it took. Clear the record.
    Succeeded,
    /// Booted, nothing pending, and still on the release it started from: it rolled back.
    RolledBack,
    /// Booted into a release that is neither: not this upgrade's to judge. Clear the record.
    Other,
}

/// Judges a staged upgrade, pure: the record, when the PC last booted, its `DisplayVersion` and whether a restart is still
/// pending. A success is recognised even while another restart is pending, a rollback only once nothing is.
fn decide_rollback(staged: Option<&Staged>, booted_at: u64, display_version: Option<&str>, restart_pending: bool) -> Rollback {
    let Some(staged) = staged else { return Rollback::NoRecord };
    let Some(display) = display_version else { return Rollback::Waiting };
    if booted_at <= staged.at {
        return Rollback::Waiting;
    }
    if display.trim().eq_ignore_ascii_case(&staged.release) {
        Rollback::Succeeded
    } else if restart_pending {
        Rollback::Waiting
    } else if display.trim().eq_ignore_ascii_case(&staged.from_display_version) {
        Rollback::RolledBack
    } else {
        Rollback::Other
    }
}

/// When this PC last booted (epoch seconds).
fn booted_at(now: u64) -> u64 {
    // SAFETY: GetTickCount64 takes no arguments and cannot fail.
    let uptime_secs = unsafe { windows_sys::Win32::System::SystemInformation::GetTickCount64() } / 1000;
    now.saturating_sub(uptime_secs)
}

/// The rollback text filed on Failed Updates.
fn rollback_text(staged: &Staged, build_now: &str) -> String {
    format!(
        "The Windows {} upgrade was staged on {} but Windows came back on {build_now} after the restart: it rolled back.",
        staged.release,
        date_of(staged.at)
    )
}

/// `YYYY-MM-DD` (UTC) of epoch seconds.
fn date_of(epoch_secs: u64) -> String {
    let z = (epoch_secs / 86_400) as i64 + 719_468;
    let era = z.div_euclid(146_097);
    let doe = z.rem_euclid(146_097);
    let yoe = (doe - doe / 1_460 + doe / 36_524 - doe / 146_096) / 365;
    let doy = doe - (365 * yoe + yoe / 4 - yoe / 100);
    let mp = (5 * doy + 2) / 153;
    let day = doy - (153 * mp + 2) / 5 + 1;
    let month = if mp < 10 { mp + 3 } else { mp - 9 };
    let year = yoe + era * 400 + i64::from(month <= 2);
    format!("{year:04}-{month:02}-{day:02}")
}

/// At each hourly tick: a staged upgrade that a boot has since shown rolled back is filed through [`record_failure`] (so the
/// three-day wait applies) on Failed Updates, once, and the record cleared; one that took is cleared quietly.
fn check_staged(context: &Context) {
    if running() {
        return;
    }
    let mut state = State::load();
    if state.staged.is_none() {
        return;
    }
    let now = now_epoch();
    let display = display_version();
    match decide_rollback(state.staged.as_ref(), booted_at(now), display.as_deref(), os_update::reboot_pending()) {
        Rollback::NoRecord | Rollback::Waiting => {}
        Rollback::Succeeded | Rollback::Other => {
            state.staged = None;
            state.save();
        }
        Rollback::RolledBack => {
            let staged = state.staged.take().expect("a record was judged");
            let build_now = crate::system_info::operating_system_build().unwrap_or_else(|| display.unwrap_or_default());
            let err = anyhow::anyhow!("{}", rollback_text(&staged, &build_now));
            // The shutdown check is skipped: this is a failure that ran, which a later restart does not excuse.
            if matches!(record_failure(&mut state, &err, || false, now), Failure::Real { .. }) {
                logging::error(&format!("{err:#}"));
                if context.has_identity {
                    os_update::report_failed_unchecked(context.client, context.config, context.serial_number, &err);
                }
            }
            state.save();
        }
    }
}

/// What the service knows at the hourly check-in, handed to [`tick`] and [`report`].
pub struct Context<'a> {
    pub config: &'a Config,
    pub client: &'a reqwest::blocking::Client,
    pub serial_number: &'a str,
    pub has_identity: bool,
    pub target: Option<&'a str>,
    pub in_maintenance: bool,
    pub quality_update_waiting: bool,
    pub offered: &'a [(String, String)],
    /// The server's word that this PC's build is no longer serviced (`host.windowsNoLongerServiced` on the check-in
    /// answer, from `WindowsPatchCompliance`'s `UNSUPPORTED_OS`): only then may `feature_repair` upgrade it from Kintsugi's ISO.
    pub unserviced: bool,
}

/// [`decide`]'s inputs, read from this PC, for a target the patching policy names.
fn inputs(context: &Context, target: Release, current: Option<Release>) -> Inputs {
    Inputs {
        target: Some(target),
        current,
        upgrade: current.and_then(|current| choose(context.offered, current, target)).cloned(),
        worker_running: running(),
        in_maintenance: context.in_maintenance,
        is_server: crate::system_info::is_server(),
        has_identity: context.has_identity,
        quality_update_waiting: context.quality_update_waiting,
        restart_pending: os_update::reboot_pending(),
        other_install: other_install(),
        last_failed: State::load().last_failed,
        now: now_epoch(),
    }
}

/// What on this PC holds back an upgrade [`decide`] would install: battery, then the repair ladder's disk, charge and
/// metered-line rules. Asked last, because each costs a PowerShell run.
fn host_blocks() -> Option<String> {
    if crate::update_download::battery().is_some_and(|(on_battery, _)| on_battery) {
        return Some("this PC is on battery".into());
    }
    crate::update_repair::repair_blocked()
}

/// The feature upgrade this PC is moving to, as the check-in reports it (`update_state::UpdateState::pending_feature_upgrade`),
/// so the host's Pending updates tab can show it: the search's upgrades never reach the server otherwise, and a PC waiting
/// for one read as if Kintsugi had not seen it. Sent whenever a target is set and not reached, beside `feature_repair`'s
/// report, which explains only an upgrade Windows Update does not offer. Read by the server's
/// `GetHostActivityQueryHandler.FeatureUpgradeRow`.
#[derive(Debug, Clone, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Report {
    /// The patching policy's target, `"26H2"`.
    pub target: String,
    /// The offered upgrade Kintsugi would install ("Windows 11, version 26H2"); absent when none up to the target is offered.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub title: Option<String>,
    /// Why it has not started, in [`decide`]'s or [`host_blocks`]' words. Absent while it installs, or when it is due and
    /// starts straight after this check-in.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub waiting: Option<String>,
    #[serde(skip_serializing_if = "std::ops::Not::not")]
    pub installing: bool,
    /// When the last try failed (epoch seconds), while the three-day wait after it runs, whatever else holds the upgrade
    /// too. An administrator's Patch now lifts it (IP-1177), so the server offers Patch now for it and lists the PC under
    /// its own cause on the Autonomy page (`GetHostActivityQueryHandler.FeatureUpgradeRow`, `AutonomyCauseAnalyzer`).
    /// Sent only by an agent that lifts it, so the server never offers a Patch now that would not.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub retry_paused_since: Option<u64>,
}

/// Longest title passed on: Windows Update's own text, which the server keeps inside a 4000-character column.
const MAX_TITLE_LENGTH: usize = 256;

/// What [`Report::waiting`] says when Windows Update offers no upgrade up to the target. The server shows
/// `feature_repair`'s more specific report in its place when there is one.
const NOT_OFFERED: &str = "Windows Update offers this PC no feature upgrade up to the target";

/// The [`Report`] for this check-in: what [`tick`], run just after it, would do and why. `None` while the patching policy
/// names no target, or this PC is on it already.
pub fn report(context: &Context) -> Option<Report> {
    let target = context.target.and_then(parse_release)?;
    let inputs = inputs(context, target, current_release());
    let decision = decide(&inputs);
    let held = if matches!(decision, Decision::Install(..)) { host_blocks() } else { None };
    summarise(&inputs, &decision, held)
}

/// [`report`] without the reading, so it is pinned by tests.
fn summarise(inputs: &Inputs, decision: &Decision, held: Option<String>) -> Option<Report> {
    let target = inputs.target?;
    if inputs.current.is_some_and(|current| current >= target) {
        return None;
    }
    // The worker is also `feature_repair`'s appraiser repair, which runs only while nothing is offered: installing is said
    // only of an offered upgrade.
    let installing = inputs.worker_running && inputs.upgrade.is_some();
    let waiting = match decision {
        Decision::Skip(reason) => Some(reason.clone()),
        Decision::Install(..) => held,
        Decision::NotOffered => Some(NOT_OFFERED.into()),
        // The target is set and not reached, so the only quiet left is the worker running.
        Decision::Quiet => (!installing).then(|| NOT_OFFERED.into()),
    };
    Some(Report {
        target: format!("{:02}H{}", target.0, target.1),
        title: inputs.upgrade.as_ref().map(|(_, title)| title.chars().take(MAX_TITLE_LENGTH).collect()),
        waiting,
        installing,
        retry_paused_since: retry_paused(inputs),
    })
}

/// Starts a feature upgrade on its own thread when [`decide`] and the host's power, disk and network all allow it. Run
/// after each hourly check-in; cheap when the target is blank or reached.
pub fn tick(context: Context) {
    // An upgrade that staged and whose restart has happened: did it take, or roll back?
    check_staged(&context);
    // An in-place upgrade from Kintsugi's ISO that failed or rolled back goes to Failed Updates under `Windows`, like any
    // failed Windows update. Taken whatever the target now says, so it is never lost.
    if let Some(failure) = context.has_identity.then(crate::repair_install::take_upgrade_failure).flatten() {
        crate::feature_repair::note_iso_failed();
        let err = anyhow::anyhow!("{failure}");
        logging::error(&format!("{err:#}"));
        os_update::report_failed(context.client, context.config, context.serial_number, &err);
    }
    let target = context.target.and_then(parse_release);
    let current = current_release();
    if nothing_to_move_to(target, current) {
        // A blank target or one reached: the stuck PC's record (so its report stops saying "repairing") and any ISO upgrade
        // still only wanted are done with.
        crate::feature_repair::clear();
        crate::repair_install::cancel_upgrade();
    }
    let Some(target_release) = target else {
        return;
    };
    let inputs = inputs(&context, target_release, current);
    let (id, title) = match decide(&inputs) {
        Decision::Quiet => return,
        Decision::Skip(reason) => {
            logging::info(&format!("a Windows feature upgrade is due but waits: {reason}"));
            return;
        }
        Decision::NotOffered => {
            logging::info("a Windows feature upgrade is due but Windows Update offers this PC none up to the target; finding out why");
            crate::feature_repair::tick(crate::feature_repair::Context {
                config: context.config,
                client: context.client,
                serial_number: context.serial_number,
                target: target_release,
                target_text: context.target.unwrap_or_default().trim(),
                unserviced: context.unserviced,
            });
            return;
        }
        Decision::Install(id, title) => (id, title),
    };
    // Windows Update offers it now, so the stuck PC's record and any ISO upgrade still waiting are done with.
    crate::feature_repair::clear();
    crate::repair_install::cancel_upgrade();
    if let Some(reason) = host_blocks() {
        logging::info(&format!("a Windows feature upgrade is due but waits: {reason}"));
        return;
    }
    let Some(worker) = Worker::claim() else {
        return;
    };
    logging::info(&format!("starting the Windows feature upgrade to {title}"));
    let (config, client, serial_number) = (context.config.clone(), context.client.clone(), context.serial_number.to_string());
    std::thread::spawn(move || {
        let _worker = worker;
        let mut state = State::load();
        // The tray's update card (IP-1278), while this worker's flag is still set.
        // Not when the install is about to refuse (another install of Windows is running): `started` replaces the record, and
        // that other install's card would be lost to a feature upgrade that never ran. `install_feature_upgrade` asks again as it
        // starts, so two installs starting together in the window between the two asks could replace each other's record:
        // accepted, since both run on the service and the window is tiny.
        if os_update::feature_upgrade_refusal().is_none() {
            crate::update_notice::started(crate::update_notice::Kind::FeatureUpgrade);
        }
        let installed = os_update::install_feature_upgrade(&id);
        match &installed {
            Ok(_) => crate::update_notice::finished(crate::update_notice::Kind::FeatureUpgrade, crate::update_notice::Phase::RestartNeeded),
            // Nothing ran: no card, as there was none to show.
            Err(err) if err.downcast_ref::<os_update::NotStarted>().is_some() => crate::update_notice::cancel(crate::update_notice::Kind::FeatureUpgrade),
            Err(_) => crate::update_notice::finished(crate::update_notice::Kind::FeatureUpgrade, crate::update_notice::Phase::NotFinished),
        }
        match installed {
            Ok(outcome) => {
                state.installed();
                if outcome.reboot_required {
                    // Kept until a boot shows whether the restart finished it ([`check_staged`]).
                    state.staged = release_in_title(&title).zip(display_version()).map(|((year, half), from_display_version)| Staged {
                        release: format!("{year:02}H{half}"),
                        from_display_version,
                        from_build: crate::system_info::operating_system_build().unwrap_or_default(),
                        at: now_epoch(),
                    });
                }
                logging::info(&format!("the Windows feature upgrade to {title} is installed; a restart finishes it"));
                os_update::report_patched(&client, &config, &serial_number, outcome.reboot_required);
            }
            Err(err) => match record_failure(&mut state, &err, crate::upgrade::shutting_down, now_epoch()) {
                Failure::Dropped => {
                    // Not reported either: `upgrade::report_failure` drops a failure under a shutdown, and a refusal ran nothing.
                    logging::info(&format!(
                        "the Windows feature upgrade to {title} did not finish, through no fault of its own, and is tried again at the next tick ({} of {SHUTDOWN_DROPS_BEFORE_REPORT} in a row cut short by a restart): {err:#}",
                        state.shutdown_drops
                    ));
                }
                Failure::Real { under_shutdown } => {
                    let err = err.context(if under_shutdown {
                        format!("the Windows feature upgrade to {title} failed ({SHUTDOWN_DROPS_BEFORE_REPORT} tries in a row while a restart was requested)")
                    } else {
                        format!("the Windows feature upgrade to {title} failed")
                    });
                    logging::error(&format!("{err:#}"));
                    // Unchecked: `record_failure` has made the shutdown decision, and `report_failed` asking again would drop
                    // the third under a restart, or one whose restart request landed in between.
                    os_update::report_failed_unchecked(&client, &config, &serial_number, &err);
                }
            },
        }
        state.save();
    });
}

/// What [`record_failure`] made of a failed try.
#[derive(Debug, PartialEq, Eq)]
enum Failure {
    /// No wait, no report: tried again at the next tick.
    Dropped,
    /// Starts the three-day wait and is reported (`os_update::report_failed_unchecked`, never re-asking `shutting_down`).
    /// `under_shutdown` when it is the [`SHUTDOWN_DROPS_BEFORE_REPORT`]th in a row under a restart request, which the
    /// failure's text then says.
    Real { under_shutdown: bool },
}

/// Records a failed try in `state`, and says whether it starts the three-day wait: only one that ran and failed for the
/// upgrade's own reasons, which is also the only kind filed on Failed Updates. Not one refused because another install of
/// Windows was running ([`os_update::NotStarted`]), which leaves the count alone, and not one Windows cut short by a restart
/// or shutdown (`shutting_down`, asked only for a failure that ran), which is counted, until the
/// [`SHUTDOWN_DROPS_BEFORE_REPORT`]th in a row is taken as real. Both used to start the wait, and neither was on Failed
/// Updates: a refusal was reported, but a try killed by a shutdown was not (`upgrade::report_failure` drops it), so the
/// wait's reason pointed at a failure nobody could find. A failure that starts the wait resets the count.
fn record_failure(state: &mut State, err: &anyhow::Error, shutting_down: impl FnOnce() -> bool, now: u64) -> Failure {
    if err.downcast_ref::<os_update::NotStarted>().is_some() {
        return Failure::Dropped;
    }
    let under_shutdown = shutting_down();
    if under_shutdown && state.shutdown_drops + 1 < SHUTDOWN_DROPS_BEFORE_REPORT {
        state.shutdown_drops += 1;
        return Failure::Dropped;
    }
    state.shutdown_drops = 0;
    state.last_failed = Some(now);
    Failure::Real { under_shutdown }
}

/// Whether there is no release to move this PC to: no target (blank, or not a release) or one this PC has reached. Then
/// `feature_repair`'s record of a stuck PC is cleared. A release that cannot be read is not "reached": nothing is cleared
/// on a misread.
fn nothing_to_move_to(target: Option<Release>, current: Option<Release>) -> bool {
    match target {
        None => true,
        Some(target) => current.is_some_and(|current| current >= target),
    }
}

/// Another install of Windows that must finish first, if one is running.
fn other_install() -> Option<&'static str> {
    os_update::feature_upgrade_refusal()
}

pub(crate) fn now_epoch() -> u64 {
    std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH).map_or(0, |d| d.as_secs())
}

#[cfg(test)]
mod tests {
    use super::*;

    const UPGRADE_26H2: &str = "11111111-2222-3333-4444-555555555555";
    const UPGRADE_25H2: &str = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";

    fn offered() -> Vec<(String, String)> {
        vec![
            (UPGRADE_25H2.to_string(), "Windows 11, version 25H2".to_string()),
            (UPGRADE_26H2.to_string(), "Windows 11, version 26H2".to_string()),
        ]
    }

    #[test]
    fn a_release_is_read_in_microsofts_spelling_and_nothing_else() {
        assert_eq!(parse_release("26H2"), Some((26, 2)));
        assert_eq!(parse_release(" 25h1 "), Some((25, 1)));
        for text in ["", "26H3", "2026H2", "H226", "26-H2", "version 26H2"] {
            assert_eq!(parse_release(text), None, "{text:?}");
        }
        assert!(parse_release("26H1").unwrap() < parse_release("26H2").unwrap());
        assert!(parse_release("25H2").unwrap() < parse_release("26H1").unwrap());
    }

    #[test]
    fn the_release_is_found_in_the_title_whatever_surrounds_it() {
        assert_eq!(release_in_title("Windows 11, version 26H2"), Some((26, 2)));
        assert_eq!(release_in_title("Feature update to Windows 11, version 25H2"), Some((25, 2)));
        assert_eq!(release_in_title("Windows 11, Version 24H2 (KB5044284)"), Some((24, 2)));
        assert_eq!(release_in_title("2026-11 Cumulative Update (KB5132061)"), None);
    }

    #[test]
    fn the_newest_offered_release_up_to_the_target_is_chosen() {
        let offered = offered();
        assert_eq!(choose(&offered, (24, 2), (26, 2)).map(|u| u.0.as_str()), Some(UPGRADE_26H2));
        assert_eq!(choose(&offered, (24, 2), (25, 2)).map(|u| u.0.as_str()), Some(UPGRADE_25H2), "never past the target");
        assert_eq!(choose(&offered, (26, 2), (26, 2)), None, "nothing above the PC's own release");
        // Windows 10's last release to Windows 11's, when Microsoft offers it to the model.
        assert_eq!(choose(&offered, (22, 2), (26, 2)).map(|u| u.0.as_str()), Some(UPGRADE_26H2));
        assert_eq!(choose(&[("x".into(), "Some other upgrade".into())], (24, 2), (26, 2)), None);
    }

    fn due() -> Inputs {
        Inputs {
            target: Some((26, 2)),
            current: Some((25, 2)),
            upgrade: Some((UPGRADE_26H2.into(), "Windows 11, version 26H2".into())),
            worker_running: false,
            in_maintenance: false,
            is_server: false,
            has_identity: true,
            quality_update_waiting: false,
            restart_pending: false,
            other_install: None,
            last_failed: None,
            now: 10_000_000,
        }
    }

    #[test]
    fn a_pc_below_the_target_with_the_upgrade_offered_installs_it() {
        assert_eq!(decide(&due()), Decision::Install(UPGRADE_26H2.into(), "Windows 11, version 26H2".into()));
    }

    #[test]
    fn no_target_the_target_reached_or_one_already_installing_says_nothing() {
        assert_eq!(decide(&Inputs { target: None, ..due() }), Decision::Quiet);
        assert_eq!(decide(&Inputs { current: Some((26, 2)), ..due() }), Decision::Quiet);
        assert_eq!(decide(&Inputs { current: Some((27, 1)), ..due() }), Decision::Quiet, "a PC ahead of the target is never moved back");
        assert_eq!(decide(&Inputs { worker_running: true, ..due() }), Decision::Quiet);
    }

    #[test]
    fn everything_that_comes_first_holds_it_with_a_reason() {
        for held in [
            Inputs { current: None, ..due() },
            Inputs { in_maintenance: true, ..due() },
            Inputs { is_server: true, ..due() },
            Inputs { has_identity: false, ..due() },
            Inputs { quality_update_waiting: true, ..due() },
            Inputs { restart_pending: true, ..due() },
            Inputs { other_install: Some("a Windows update install is running"), ..due() },
        ] {
            assert!(matches!(decide(&held), Decision::Skip(_)), "{held:?}");
        }
    }

    #[test]
    fn nothing_offered_with_every_hold_passed_is_handed_to_the_repair_and_only_then() {
        assert_eq!(decide(&Inputs { upgrade: None, ..due() }), Decision::NotOffered);
        // Any hold comes first, so the repair never runs where the upgrade itself could not.
        for held in [
            Inputs { in_maintenance: true, upgrade: None, ..due() },
            Inputs { is_server: true, upgrade: None, ..due() },
            Inputs { has_identity: false, upgrade: None, ..due() },
            Inputs { quality_update_waiting: true, upgrade: None, ..due() },
            Inputs { restart_pending: true, upgrade: None, ..due() },
            Inputs { other_install: Some("an in-place repair install of Windows is running"), upgrade: None, ..due() },
            Inputs { last_failed: Some(due().now - 3600), upgrade: None, ..due() },
        ] {
            assert!(matches!(decide(&held), Decision::Skip(_)), "{held:?}");
        }
        assert_eq!(decide(&Inputs { current: Some((26, 2)), upgrade: None, ..due() }), Decision::Quiet, "at the target");
        assert_eq!(decide(&Inputs { worker_running: true, upgrade: None, ..due() }), Decision::Quiet, "a repair already running");
    }

    #[test]
    fn the_worker_claim_is_one_at_a_time_and_released_on_drop() {
        let first = Worker::claim();
        if first.is_none() {
            return; // another test holds it; the claim's exclusivity is what this checks
        }
        assert!(running());
        assert!(Worker::claim().is_none());
        drop(first);
        assert!(!running());
        assert!(Worker::claim().is_some());
    }

    #[test]
    fn a_blank_target_or_one_reached_clears_the_stuck_record_and_nothing_else_does() {
        assert!(nothing_to_move_to(None, Some((24, 2))), "the target was blanked");
        assert!(nothing_to_move_to(None, None));
        assert!(nothing_to_move_to(Some((26, 2)), Some((26, 2))), "reached");
        assert!(nothing_to_move_to(Some((25, 2)), Some((26, 2))), "already past it");
        assert!(!nothing_to_move_to(Some((26, 2)), Some((24, 2))), "still stuck below it");
        assert!(!nothing_to_move_to(Some((26, 2)), None), "a release that cannot be read clears nothing");
    }

    #[test]
    fn a_failure_waits_three_days() {
        let now = due().now;
        assert!(matches!(decide(&Inputs { last_failed: Some(now - 3600), ..due() }), Decision::Skip(_)));
        assert!(matches!(decide(&Inputs { last_failed: Some(now - RETRY_AFTER_FAILURE_SECS + 1), ..due() }), Decision::Skip(_)));
        assert!(matches!(decide(&Inputs { last_failed: Some(now - RETRY_AFTER_FAILURE_SECS), ..due() }), Decision::Install(..)));
    }

    /// IP-1177: Patch now lifts the wait, and a due PC then installs at once.
    #[test]
    fn patch_now_lifts_the_wait_and_a_due_pc_installs() {
        let now = due().now;
        let mut state = State { last_failed: Some(now - 3600), ..State::default() };
        assert!(matches!(decide(&Inputs { last_failed: state.last_failed, ..due() }), Decision::Skip(_)), "waiting before Patch now");
        assert!(state.lift_pause());
        assert_eq!(state, State::default());
        assert_eq!(decide(&Inputs { last_failed: state.last_failed, ..due() }), Decision::Install(UPGRADE_26H2.into(), "Windows 11, version 26H2".into()));
        assert!(!state.lift_pause(), "nothing left to lift, so the service does not try it again");
    }

    /// Only the wait: whatever else holds the upgrade still holds it after Patch now.
    #[test]
    fn patch_now_lifts_nothing_but_the_wait() {
        let lifted = || Inputs { last_failed: None, ..due() };
        for held in [
            Inputs { restart_pending: true, ..lifted() },
            Inputs { quality_update_waiting: true, ..lifted() },
            Inputs { in_maintenance: true, ..lifted() },
            Inputs { is_server: true, ..lifted() },
            Inputs { other_install: Some("a Windows update install is running"), ..lifted() },
        ] {
            assert!(matches!(decide(&held), Decision::Skip(_)), "{held:?}");
        }
        // On battery, metered or short of disk is [`host_blocks`]' to say, after `decide`: the report says why it waits.
        let on_battery = summary(lifted(), Some("this PC is on battery")).unwrap();
        assert_eq!((on_battery.waiting.as_deref(), on_battery.installing), (Some("this PC is on battery"), false));
    }

    #[test]
    fn the_report_says_when_the_wait_began_while_it_runs() {
        let now = due().now;
        let paused = summary(Inputs { last_failed: Some(now - 3600), ..due() }, None).unwrap();
        assert_eq!(paused.waiting.as_deref(), Some(RETRY_WAIT));
        assert_eq!(paused.retry_paused_since, Some(now - 3600));
        assert!(serde_json::to_string(&paused).unwrap().ends_with(&format!(r#","retryPausedSince":{}}}"#, now - 3600)));
        // Also behind another hold, since Patch now lifts it either way.
        let behind = summary(Inputs { last_failed: Some(now - 3600), quality_update_waiting: true, ..due() }, None).unwrap();
        assert_eq!(behind.retry_paused_since, Some(now - 3600));
        assert_eq!(summary(Inputs { last_failed: Some(now - RETRY_AFTER_FAILURE_SECS), ..due() }, None).unwrap().retry_paused_since, None, "over");
        assert_eq!(summary(due(), None).unwrap().retry_paused_since, None);
    }

    #[test]
    fn the_wait_is_unchanged_without_patch_now() {
        let now = due().now;
        let state = State { last_failed: Some(now - 3600), ..State::default() };
        assert!(matches!(decide(&Inputs { last_failed: state.last_failed, ..due() }), Decision::Skip(_)));
        assert_eq!(RETRY_AFTER_FAILURE_SECS, 3 * 24 * 60 * 60);
    }

    #[test]
    fn only_a_try_that_ran_and_failed_starts_the_wait() {
        let now = due().now;
        let failed = anyhow::anyhow!("the Windows Update install exited with exit code: 1: 0xC1900101");
        let mut state = State::default();
        assert_eq!(record_failure(&mut state, &failed, || false, now), Failure::Real { under_shutdown: false });
        assert_eq!(state.last_failed, Some(now));

        let mut state = State { shutdown_drops: 1, ..State::default() };
        let refused: anyhow::Error = os_update::NotStarted("a Windows update install is running".into()).into();
        assert_eq!(record_failure(&mut state, &refused, || panic!("a refusal ran nothing, so the event log is not asked"), now), Failure::Dropped);
        let refused = refused.context("the Windows feature upgrade to Windows 11, version 26H2 failed");
        assert_eq!(record_failure(&mut state, &refused, || false, now), Failure::Dropped, "found through context");
        assert_eq!(state, State { shutdown_drops: 1, ..State::default() }, "a refusal neither waits nor touches the count");
    }

    /// Roman's review of #347: a real failure inside `shutting_down`'s 15 minutes is dropped, so on a PC restarted a lot
    /// it would never be seen. Two in a row are dropped; the third is reported and waited for.
    #[test]
    fn the_third_failure_in_a_row_under_a_restart_is_reported_and_waited_for() {
        let now = due().now;
        let failed = anyhow::anyhow!("the Windows Update install exited with exit code: 1");
        let mut state = State::default();
        assert_eq!(record_failure(&mut state, &failed, || true, now), Failure::Dropped);
        assert_eq!(record_failure(&mut state, &failed, || true, now), Failure::Dropped);
        assert_eq!((state.shutdown_drops, state.last_failed), (2, None), "no wait yet");
        assert_eq!(record_failure(&mut state, &failed, || true, now), Failure::Real { under_shutdown: true });
        assert_eq!(state, State { last_failed: Some(now), shutdown_drops: 0, staged: None }, "waits, and the count starts again");
        assert_eq!(SHUTDOWN_DROPS_BEFORE_REPORT, 3);
    }

    #[test]
    fn two_drops_then_a_success_leave_no_wait_and_no_count() {
        let now = due().now;
        let failed = anyhow::anyhow!("the Windows Update install exited with exit code: 1");
        let mut state = State::default();
        record_failure(&mut state, &failed, || true, now);
        record_failure(&mut state, &failed, || true, now);
        assert_eq!(state.shutdown_drops, 2);
        state.installed();
        assert_eq!(state, State::default());
        // So the next drop is the first again, not the third.
        assert_eq!(record_failure(&mut state, &failed, || true, now), Failure::Dropped);
        assert_eq!(state.shutdown_drops, 1);
    }

    #[test]
    fn a_state_file_from_before_the_count_still_loads() {
        let old: State = serde_json::from_str(r#"{"last_failed":1765328400}"#).unwrap();
        assert_eq!(old, State { last_failed: Some(1_765_328_400), shutdown_drops: 0, staged: None });
        assert_eq!(serde_json::from_str::<State>("{}").unwrap(), State::default());
    }

    fn summary(inputs: Inputs, held: Option<&str>) -> Option<Report> {
        summarise(&inputs, &decide(&inputs), held.map(str::to_string))
    }

    /// The case a 25H2 PC was in on 10 Dec 2026: 26H2 offered, held behind the ordinary updates, and nothing on the
    /// server said so.
    #[test]
    fn an_upgrade_held_behind_the_ordinary_updates_is_reported_with_the_reason() {
        let report = summary(Inputs { quality_update_waiting: true, ..due() }, None).unwrap();
        assert_eq!(report.target, "26H2");
        assert_eq!(report.title.as_deref(), Some("Windows 11, version 26H2"));
        assert_eq!(report.waiting.as_deref(), Some("the ordinary Windows updates waiting go in first"));
        assert!(!report.installing);
        assert_eq!(
            serde_json::to_string(&report).unwrap(),
            r#"{"target":"26H2","title":"Windows 11, version 26H2","waiting":"the ordinary Windows updates waiting go in first"}"#
        );
    }

    #[test]
    fn a_due_upgrade_reports_what_holds_it_on_this_pc_or_nothing() {
        assert_eq!(summary(due(), Some("this PC is on battery")).unwrap().waiting.as_deref(), Some("this PC is on battery"));
        let starting = summary(due(), None).unwrap();
        assert_eq!((starting.waiting, starting.installing), (None, false));
    }

    #[test]
    fn one_installing_says_so_and_one_not_offered_has_no_title() {
        let installing = summary(Inputs { worker_running: true, ..due() }, None).unwrap();
        assert_eq!((installing.waiting.as_deref(), installing.installing), (None, true));
        assert_eq!(serde_json::to_string(&installing).unwrap(), r#"{"target":"26H2","title":"Windows 11, version 26H2","installing":true}"#);

        let not_offered = summary(Inputs { upgrade: None, ..due() }, None).unwrap();
        assert_eq!(not_offered.title, None);
        assert!(not_offered.waiting.unwrap().starts_with("Windows Update offers this PC no feature upgrade"));

        // The worker with nothing offered is feature_repair's appraiser repair, not an upgrade installing.
        let repairing = summary(Inputs { upgrade: None, worker_running: true, ..due() }, None).unwrap();
        assert!(!repairing.installing);
        assert_eq!(repairing.waiting.as_deref(), Some(NOT_OFFERED));
    }

    #[test]
    fn nothing_is_reported_without_a_target_or_once_it_is_reached() {
        assert_eq!(summary(Inputs { target: None, ..due() }, None), None);
        assert_eq!(summary(Inputs { current: Some((26, 2)), ..due() }, None), None);
        assert_eq!(summary(Inputs { current: Some((27, 1)), ..due() }, None), None);
        // A release it cannot read is not "reached": the reason says so.
        assert!(summary(Inputs { current: None, ..due() }, None).unwrap().waiting.is_some());
    }

    #[test]
    fn a_long_title_is_cut() {
        let long = "x".repeat(MAX_TITLE_LENGTH + 50) + " 26H2";
        let report = summary(Inputs { upgrade: Some((UPGRADE_26H2.into(), long)), ..due() }, None).unwrap();
        assert_eq!(report.title.unwrap().chars().count(), MAX_TITLE_LENGTH);
        assert_eq!(summary(Inputs { target: Some((25, 1)), current: Some((24, 2)), ..due() }, None).unwrap().target, "25H1");
    }

    fn staged() -> Staged {
        Staged { release: "26H2".into(), from_display_version: "25H2".into(), from_build: "26200.9974".into(), at: 1_000 }
    }

    #[test]
    fn a_staged_upgrade_that_took_is_cleared_and_one_that_rolled_back_is_found() {
        let staged = staged();
        // Booted after it staged, no restart pending.
        assert_eq!(decide_rollback(Some(&staged), 2_000, Some("26H2"), false), Rollback::Succeeded);
        assert_eq!(decide_rollback(Some(&staged), 2_000, Some("25H2"), false), Rollback::RolledBack);
        assert_eq!(decide_rollback(Some(&staged), 2_000, Some("26h2 "), false), Rollback::Succeeded, "spelling and spaces");
        assert_eq!(decide_rollback(Some(&staged), 2_000, Some("24H2"), false), Rollback::Other);
    }

    #[test]
    fn a_staged_upgrade_waits_for_a_boot_and_for_a_pending_restart_to_finish() {
        let staged = staged();
        assert_eq!(decide_rollback(Some(&staged), 900, Some("25H2"), false), Rollback::Waiting, "no boot since it staged");
        assert_eq!(decide_rollback(Some(&staged), 1_000, Some("25H2"), false), Rollback::Waiting, "booted before, or as, it staged");
        assert_eq!(decide_rollback(Some(&staged), 2_000, Some("25H2"), true), Rollback::Waiting, "restart still pending");
        assert_eq!(decide_rollback(Some(&staged), 2_000, None, false), Rollback::Waiting, "DisplayVersion unreadable");
        assert_eq!(decide_rollback(Some(&staged), 2_000, Some("26H2"), true), Rollback::Succeeded, "it took, whatever else is pending");
        assert_eq!(decide_rollback(None, 2_000, Some("25H2"), false), Rollback::NoRecord);
    }

    #[test]
    fn a_rollback_is_filed_through_the_three_day_wait_with_the_dated_text() {
        let staged = Staged { at: 1_800_000_000, ..staged() };
        assert_eq!(
            rollback_text(&staged, "26200.9974"),
            "The Windows 26H2 upgrade was staged on 2027-01-15 but Windows came back on 26200.9974 after the restart: it rolled back."
        );
        let mut state = State { staged: Some(staged), ..State::default() };
        let err = anyhow::anyhow!("rolled back");
        assert_eq!(record_failure(&mut state, &err, || false, 5_000), Failure::Real { under_shutdown: false });
        assert_eq!(state.last_failed, Some(5_000), "the three-day wait starts");
    }

    #[test]
    fn the_staged_record_is_saved_with_the_state_and_an_older_file_still_loads() {
        let state = State { staged: Some(staged()), ..State::default() };
        let text = serde_json::to_string(&state).unwrap();
        assert_eq!(serde_json::from_str::<State>(&text).unwrap(), state);
        assert_eq!(serde_json::from_str::<State>(r#"{"last_failed":5,"shutdown_drops":1}"#).unwrap().staged, None);
        assert_eq!(date_of(0), "1970-01-01");
        assert_eq!(date_of(951_782_400), "2000-02-29");
    }
}
