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
        return skip("a restart is already waiting; the upgrade follows it");
    }
    if let Some(reason) = inputs.other_install {
        return skip(reason);
    }
    if inputs.last_failed.is_some_and(|failed| inputs.now < failed.saturating_add(RETRY_AFTER_FAILURE_SECS)) {
        return skip("the last try failed less than three days ago, and the failure is on Failed Updates");
    }
    match &inputs.upgrade {
        Some((id, title)) => Decision::Install(id.clone(), title.clone()),
        None => Decision::NotOffered,
    }
}

/// What this keeps between hours: only when the last try failed.
#[derive(Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
struct State {
    #[serde(default)]
    last_failed: Option<u64>,
}

impl State {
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

/// This PC's own feature release, from `DisplayVersion` ("25H2"), which Windows 10 21H2 and every Windows 11 carry.
pub(crate) fn current_release() -> Option<Release> {
    use winreg::enums::{HKEY_LOCAL_MACHINE, KEY_READ, KEY_WOW64_64KEY};
    let key = winreg::RegKey::predef(HKEY_LOCAL_MACHINE)
        .open_subkey_with_flags(r"SOFTWARE\Microsoft\Windows NT\CurrentVersion", KEY_READ | KEY_WOW64_64KEY)
        .ok()?;
    let display: String = key.get_value("DisplayVersion").ok()?;
    parse_release(&display)
}

/// What the service knows at the hourly check-in, handed to [`tick`].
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

/// Starts a feature upgrade on its own thread when [`decide`] and the host's power, disk and network all allow it. Run
/// after each hourly check-in; cheap when the target is blank or reached.
pub fn tick(context: Context) {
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
    let state = State::load();
    let inputs = Inputs {
        target,
        current,
        upgrade: current.zip(target).and_then(|(current, target)| choose(context.offered, current, target)).cloned(),
        worker_running: running(),
        in_maintenance: context.in_maintenance,
        is_server: crate::system_info::operating_system().is_ok_and(|os| os.contains("Server")),
        has_identity: context.has_identity,
        quality_update_waiting: context.quality_update_waiting,
        restart_pending: os_update::reboot_pending(),
        other_install: other_install(),
        last_failed: state.last_failed,
        now: now_epoch(),
    };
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
    // Last, because they cost a PowerShell run.
    if crate::update_download::battery().is_some_and(|(on_battery, _)| on_battery) {
        logging::info("a Windows feature upgrade is due but waits: this PC is on battery");
        return;
    }
    if let Some(reason) = crate::update_repair::repair_blocked() {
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
        match os_update::install_feature_upgrade(&id) {
            Ok(outcome) => {
                state.last_failed = None;
                logging::info(&format!("the Windows feature upgrade to {title} is installed; a restart finishes it"));
                os_update::report_patched(&client, &config, &serial_number, outcome.reboot_required);
            }
            Err(err) => {
                state.last_failed = Some(now_epoch());
                let err = err.context(format!("the Windows feature upgrade to {title} failed"));
                logging::error(&format!("{err:#}"));
                os_update::report_failed(&client, &config, &serial_number, &err);
            }
        }
        state.save();
    });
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
    if let Some(reason) = crate::repair_install::blocks_updates() {
        return Some(reason);
    }
    if os_update::install_running() {
        return Some("a Windows update install is running");
    }
    None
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
}
