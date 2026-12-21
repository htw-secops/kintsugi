//! The service's record of the Windows install a shutdown would break, and what the tray's update card says about it
//! (IP-1278). See "The update card" in this agent's CLAUDE.md for why it is shaped like this.
//!
//! One small file, `update-notice.json` in the state directory, written only by the service. It holds the last install
//! of three kinds (a Windows update, a feature upgrade, an in-place repair install), the phase it reached, and when.
//! `restart_watch::answer` turns it into a [`Notice`] on every poll; the tray's `update_card` draws it. A file that is
//! missing or unreadable is "no record", never an error, and a failed write is logged while the install carries on.

use std::path::Path;
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::Mutex;

use serde::{Deserialize, Serialize};

use crate::feature_update::Release;

/// How long a finished phase stays on the card after it was reached. An administrator's "it finished an hour ago" is not
/// news to the person at the desk, and a card that never went away would be.
pub const DONE_WINDOW_SECS: u64 = 30 * 60;

/// How long "finishing" stays up after the restart an install needed. The check-in settles it within the hour in the
/// ordinary case; this is the end of it when a search never succeeds.
pub const FINISHING_LIMIT_SECS: u64 = 2 * 60 * 60;

/// Which install a record is about.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub enum Kind {
    Updates,
    FeatureUpgrade,
    Repair,
}

/// Where an install has got to, as the card tells it. `Finishing` is only ever shown: a record never holds it.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub enum Phase {
    Installing,
    Finishing,
    RestartNeeded,
    Completed,
    NotFinished,
    RolledBack,
}

/// What the service tells the tray (`restart_prompt::Reply::update`).
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Notice {
    /// The epoch the install started, which names it: a card closed for one run does not stay closed for the next.
    pub run: u64,
    pub phase: Phase,
    /// The install crossed a restart, so a person who signs in afterwards is told how it came out although they never saw
    /// it running.
    pub after_restart: bool,
}

/// The file's content.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct Record {
    pub run: u64,
    pub kind: Kind,
    pub phase: Phase,
    /// The epoch the phase was reached.
    pub at: u64,
    #[serde(default)]
    pub after_restart: bool,
    /// The PC's feature release when a feature upgrade started: what the check after the restart compares with.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub before: Option<Release>,
}

// ---------------------------------------------------------------------------------------------
// Pure logic.
// ---------------------------------------------------------------------------------------------

/// A fresh record for an install that has just started.
fn start(kind: Kind, now: u64, before: Option<Release>) -> Record {
    Record { run: now, kind, phase: Phase::Installing, at: now, after_restart: false, before }
}

/// Moves a record that is `kind` and still installing to `phase`. False when it is not.
fn finish(record: &mut Record, kind: Kind, phase: Phase, now: u64) -> bool {
    if record.kind != kind || record.phase != Phase::Installing || phase == Phase::Finishing || phase == Phase::Installing {
        return false;
    }
    record.phase = phase;
    record.at = now;
    true
}

/// Whether `record` is a `kind` install that needed a restart, which has happened since (`boot` is when the PC last
/// started): the check after the restart is due.
fn awaiting(record: &Record, kind: Kind, boot: u64) -> bool {
    record.kind == kind && record.phase == Phase::RestartNeeded && boot > record.at
}

/// Settles a `kind` record that is installing or waiting for its restart, after the restart. `RestartNeeded` is allowed: the
/// check after the restart can find another restart still wanted, which turns the card back to "safe to restart".
fn settle_record(record: &mut Record, kind: Kind, phase: Phase, now: u64) -> bool {
    let open = matches!(record.phase, Phase::Installing | Phase::RestartNeeded);
    if record.kind != kind || !open || matches!(phase, Phase::Installing | Phase::Finishing) {
        return false;
    }
    record.phase = phase;
    record.at = now;
    record.after_restart = true;
    true
}

/// What the card shows for `record`, if anything. `live` says the install of the record's kind is running in this service
/// right now, `boot` is when the PC last started.
pub fn current(record: &Record, now: u64, boot: u64, live: bool) -> Option<Notice> {
    let notice = |phase, after_restart| Some(Notice { run: record.run, phase, after_restart });
    match record.phase {
        // A service that restarted mid-install lost the install's own flag, and leaves no card.
        Phase::Installing => live.then(|| Notice { run: record.run, phase: Phase::Installing, after_restart: record.after_restart }),
        Phase::Finishing => None,
        Phase::RestartNeeded if boot > record.at => {
            // `abs_diff`, so a clock set back cannot hold the card longer.
            if now.abs_diff(boot) < FINISHING_LIMIT_SECS {
                notice(Phase::Finishing, true)
            } else {
                None
            }
        }
        Phase::RestartNeeded | Phase::Completed | Phase::NotFinished | Phase::RolledBack => {
            if now.abs_diff(record.at) < DONE_WINDOW_SECS {
                notice(record.phase, record.after_restart)
            } else {
                None
            }
        }
    }
}

/// What the check-in settles a Windows update install as, once the PC has restarted and the search has run: another
/// restart still wanted, updates still pending that may restart (it did not take), or nothing left (it did).
pub fn updates_verdict(reboot_pending: bool, may_restart: bool) -> Phase {
    if reboot_pending {
        Phase::RestartNeeded
    } else if may_restart {
        Phase::NotFinished
    } else {
        Phase::Completed
    }
}

/// What a feature upgrade came to, by the release before and after. `None` when either could not be read: no card.
pub fn release_verdict(before: Option<Release>, now: Option<Release>) -> Option<Phase> {
    match (before, now) {
        (Some(before), Some(now)) if before != now => Some(Phase::Completed),
        (Some(_), Some(_)) => Some(Phase::RolledBack),
        _ => None,
    }
}

// ---------------------------------------------------------------------------------------------
// The file.
// ---------------------------------------------------------------------------------------------

/// The record, or none: a missing or unreadable file is "nothing to show".
fn load(path: &Path) -> Option<Record> {
    serde_json::from_str(&std::fs::read_to_string(path).ok()?).ok()
}

fn save(path: &Path, record: &Record) {
    if let Some(parent) = path.parent() {
        let _ = std::fs::create_dir_all(parent);
    }
    let result = serde_json::to_string(record).map_err(|err| err.to_string()).and_then(|json| std::fs::write(path, json).map_err(|err| err.to_string()));
    if let Err(err) = result {
        crate::logging::warn(&format!("update card: could not save {}: {err}", path.display()));
    }
}

fn remove(path: &Path) {
    if let Err(err) = std::fs::remove_file(path) {
        if err.kind() != std::io::ErrorKind::NotFound {
            crate::logging::warn(&format!("update card: could not remove {}: {err}", path.display()));
        }
    }
}

/// Every change reads, edits and writes the file; installs on several threads and the check-in make them, so one at a time.
static FILE_LOCK: Mutex<()> = Mutex::new(());

fn lock() -> std::sync::MutexGuard<'static, ()> {
    FILE_LOCK.lock().unwrap_or_else(|poisoned| poisoned.into_inner())
}

fn name(kind: Kind) -> &'static str {
    match kind {
        Kind::Updates => "Windows update",
        Kind::FeatureUpgrade => "feature upgrade",
        Kind::Repair => "repair install",
    }
}

fn started_at(path: &Path, kind: Kind, now: u64, before: Option<Release>) {
    let _guard = lock();
    save(path, &start(kind, now, before));
    crate::logging::info(&format!("update card: the {} is installing", name(kind)));
}

/// True when it acted on the record.
fn finished_at(path: &Path, kind: Kind, phase: Phase, now: u64) -> bool {
    let _guard = lock();
    let Some(mut record) = load(path) else { return false };
    if finish(&mut record, kind, phase, now) {
        save(path, &record);
        crate::logging::info(&format!("update card: the {} ended as {phase:?}", name(kind)));
        return true;
    }
    false
}

/// True when it acted on the record.
fn cancel_at(path: &Path, kind: Kind) -> bool {
    let _guard = lock();
    if load(path).is_some_and(|record| record.kind == kind && record.phase == Phase::Installing) {
        remove(path);
        crate::logging::info(&format!("update card: the {} never started, so there is no card", name(kind)));
        return true;
    }
    false
}

fn settle_at(path: &Path, kind: Kind, phase: Phase, now: u64) {
    let _guard = lock();
    let Some(mut record) = load(path) else { return };
    if settle_record(&mut record, kind, phase, now) {
        save(path, &record);
        crate::logging::info(&format!("update card: the {} was checked after the restart: {phase:?}", name(kind)));
    }
}

/// Starts a record: an install of `kind` is about to run. Call it while the install's own running flag is already set.
pub fn started(kind: Kind) {
    let before = if kind == Kind::FeatureUpgrade { crate::feature_update::current_release() } else { None };
    let now = crate::schedule::now_epoch();
    started_at(&crate::config::update_notice_path(), kind, now, before);
    // After the write: this process now owns the record's run, which `live` asks for.
    LIVE_RUN.store(now, Ordering::SeqCst);
}

/// The install of `kind` ended as `phase` (`RestartNeeded`, `Completed` or `NotFinished`). Does nothing unless the record is
/// that kind and still installing.
pub fn finished(kind: Kind, phase: Phase) {
    if finished_at(&crate::config::update_notice_path(), kind, phase, crate::schedule::now_epoch()) {
        LIVE_RUN.store(0, Ordering::SeqCst);
    }
}

/// Removes an installing record of `kind`: an install that never started.
pub fn cancel(kind: Kind) {
    if cancel_at(&crate::config::update_notice_path(), kind) {
        LIVE_RUN.store(0, Ordering::SeqCst);
    }
}

/// Whether the PC has restarted since a `kind` install that needed one: the check-in's search is due to settle it.
pub fn awaiting_check(kind: Kind) -> bool {
    load(&crate::config::update_notice_path()).is_some_and(|record| awaiting(&record, kind, crate::repair_install::boot_epoch()))
}

/// Settles a `kind` install after its restart.
pub fn settle(kind: Kind, phase: Phase) {
    settle_at(&crate::config::update_notice_path(), kind, phase, crate::schedule::now_epoch());
}

/// Settles a feature upgrade by the release now against the one before it started; an unreadable release drops the card.
pub fn settle_feature_upgrade() {
    let path = crate::config::update_notice_path();
    let before = load(&path).and_then(|record| record.before);
    match release_verdict(before, crate::feature_update::current_release()) {
        Some(phase) => settle(Kind::FeatureUpgrade, phase),
        None => {
            let _guard = lock();
            if load(&path).is_some_and(|record| record.kind == Kind::FeatureUpgrade) {
                remove(&path);
                crate::logging::info("update card: the feature upgrade's release could not be compared, so there is no card");
            }
        }
    }
}

/// The `run` of the record this service process wrote in [`started`] and has not yet finished or cancelled; 0 is none. In
/// memory only, so a stopped service, a power cut or a panic that skipped `finished` leaves no run for a later process to claim.
static LIVE_RUN: AtomicU64 = AtomicU64::new(0);

/// Whether the install `record` is about is running in this service now.
///
/// - Updates: the install flag **and** this process's own run. `os_update::install_running` is also set by the hourly silent
///   pass and the driver installs (`install_marked`), which never show a card, so the flag alone would put "Updating Windows"
///   up for a record a stopped service left `Installing`. The flag still matters: it clears on a panic (`InstallRunning`'s Drop).
/// - FeatureUpgrade: `feature_update::running`, a flag only that install holds.
/// - Repair: `repair_install::busy`, which only a repair holds, and which stays true across a service restart (setup.exe
///   outlives it), where the card should keep showing.
fn live(record: &Record) -> bool {
    match record.kind {
        Kind::Updates => crate::os_update::install_running() && LIVE_RUN.load(Ordering::SeqCst) == record.run,
        Kind::FeatureUpgrade => crate::feature_update::running(),
        Kind::Repair => crate::repair_install::busy(),
    }
}

/// What the tray's card should say now: asked on every poll.
pub fn notice() -> Option<Notice> {
    let record = load(&crate::config::update_notice_path())?;
    current(&record, crate::schedule::now_epoch(), crate::repair_install::boot_epoch(), live(&record))
}

#[cfg(test)]
mod tests {
    use super::*;

    fn record(kind: Kind, phase: Phase, at: u64) -> Record {
        Record { run: 100, kind, phase, at, after_restart: false, before: None }
    }

    fn shown(record: &Record, now: u64, boot: u64, live: bool) -> Option<(Phase, bool)> {
        current(record, now, boot, live).map(|notice| (notice.phase, notice.after_restart))
    }

    #[test]
    fn the_wire_form_is_pinned() {
        let notice = Notice { run: 1, phase: Phase::Finishing, after_restart: true };

        assert_eq!(serde_json::to_string(&notice).unwrap(), r#"{"run":1,"phase":"finishing","afterRestart":true}"#);
        assert_eq!(serde_json::from_str::<Notice>(r#"{"run":1,"phase":"restartNeeded","afterRestart":false}"#).unwrap().phase, Phase::RestartNeeded);
    }

    #[test]
    fn an_installing_record_shows_only_while_the_install_is_live() {
        let installing = record(Kind::Updates, Phase::Installing, 100);

        assert_eq!(shown(&installing, 200, 0, true), Some((Phase::Installing, false)));
        assert_eq!(shown(&installing, 200, 0, false), None, "a service that restarted mid-install leaves no card");
    }

    #[test]
    fn a_restart_turns_restart_needed_into_finishing_for_two_hours_after_the_boot() {
        let waiting = record(Kind::Updates, Phase::RestartNeeded, 1_000);
        let boot = 5_000;

        assert_eq!(shown(&waiting, boot + 10, boot, false), Some((Phase::Finishing, true)));
        assert_eq!(shown(&waiting, boot + FINISHING_LIMIT_SECS - 1, boot, false), Some((Phase::Finishing, true)));
        assert_eq!(shown(&waiting, boot + FINISHING_LIMIT_SECS, boot, false), None);
    }

    #[test]
    fn restart_needed_with_no_restart_since_is_shown_for_thirty_minutes() {
        let waiting = record(Kind::Updates, Phase::RestartNeeded, 10_000);

        assert_eq!(shown(&waiting, 10_000 + DONE_WINDOW_SECS - 1, 5_000, false), Some((Phase::RestartNeeded, false)));
        assert_eq!(shown(&waiting, 10_000 + DONE_WINDOW_SECS, 5_000, false), None);
    }

    #[test]
    fn every_finished_phase_is_shown_for_thirty_minutes_and_then_not() {
        for phase in [Phase::Completed, Phase::NotFinished, Phase::RolledBack] {
            let done = Record { after_restart: true, ..record(Kind::Repair, phase, 10_000) };

            assert_eq!(shown(&done, 10_000, 0, false), Some((phase, true)));
            assert_eq!(shown(&done, 10_000 + DONE_WINDOW_SECS - 1, 0, false), Some((phase, true)));
            assert_eq!(shown(&done, 10_000 + DONE_WINDOW_SECS, 0, false), None);
        }
    }

    #[test]
    fn a_clock_set_back_cannot_hold_a_finished_card_longer() {
        let done = record(Kind::Updates, Phase::Completed, 100_000);

        assert_eq!(shown(&done, 100_000 - DONE_WINDOW_SECS - 5, 0, false), None);
        let waiting = record(Kind::Updates, Phase::RestartNeeded, 1_000);
        assert_eq!(shown(&waiting, 50_000 - FINISHING_LIMIT_SECS - 5, 50_000, false), None);
    }

    #[test]
    fn the_record_is_kept_after_its_window_so_a_later_restart_still_finishes_it() {
        let waiting = record(Kind::Updates, Phase::RestartNeeded, 1_000);
        let long_after = 1_000 + 10 * DONE_WINDOW_SECS;

        assert_eq!(shown(&waiting, long_after, 500, false), None, "not shown without a restart");
        let boot = long_after - 60;
        assert_eq!(shown(&waiting, long_after, boot, false), Some((Phase::Finishing, true)), "shown again once restarted");
    }

    #[test]
    fn finished_acts_only_on_the_right_kind_and_an_installing_record() {
        let mut record = record(Kind::Updates, Phase::Installing, 100);

        assert!(!finish(&mut record, Kind::Repair, Phase::Completed, 200), "another kind");
        assert!(!finish(&mut record, Kind::Updates, Phase::Finishing, 200), "never finishing");
        assert_eq!(record.phase, Phase::Installing);
        assert!(finish(&mut record, Kind::Updates, Phase::RestartNeeded, 200));
        assert_eq!((record.phase, record.at, record.run), (Phase::RestartNeeded, 200, 100));
        assert!(!finish(&mut record, Kind::Updates, Phase::Completed, 300), "no longer installing");
    }

    #[test]
    fn settle_acts_on_installing_or_restart_needed_of_the_right_kind_and_marks_the_restart() {
        let mut waiting = record(Kind::FeatureUpgrade, Phase::RestartNeeded, 100);
        assert!(!settle_record(&mut waiting, Kind::Updates, Phase::Completed, 900), "another kind");
        assert!(settle_record(&mut waiting, Kind::FeatureUpgrade, Phase::Completed, 900));
        assert_eq!((waiting.phase, waiting.at, waiting.after_restart), (Phase::Completed, 900, true));
        assert!(!settle_record(&mut waiting, Kind::FeatureUpgrade, Phase::RolledBack, 950), "already settled");

        let mut installing = record(Kind::Repair, Phase::Installing, 100);
        assert!(settle_record(&mut installing, Kind::Repair, Phase::RolledBack, 900));
        assert_eq!(installing.phase, Phase::RolledBack);
        assert!(!settle_record(&mut record(Kind::Repair, Phase::Installing, 1), Kind::Repair, Phase::Finishing, 2));
        let mut again = record(Kind::Updates, Phase::RestartNeeded, 100);
        assert!(settle_record(&mut again, Kind::Updates, Phase::RestartNeeded, 900), "another restart still wanted");
        assert_eq!((again.at, again.after_restart), (900, true));
        assert!(!awaiting(&again, Kind::Updates, 500), "settled, so not asked again until the next restart");
    }

    #[test]
    fn the_check_is_due_only_after_a_restart_of_a_restart_needed_record_of_that_kind() {
        let waiting = record(Kind::Updates, Phase::RestartNeeded, 1_000);

        assert!(awaiting(&waiting, Kind::Updates, 1_001));
        assert!(!awaiting(&waiting, Kind::Updates, 1_000), "no restart since");
        assert!(!awaiting(&waiting, Kind::FeatureUpgrade, 5_000));
        assert!(!awaiting(&record(Kind::Updates, Phase::Installing, 1_000), Kind::Updates, 5_000));
    }

    #[test]
    fn the_check_ins_choice_is_a_pure_function() {
        assert_eq!(updates_verdict(true, true), Phase::RestartNeeded);
        assert_eq!(updates_verdict(true, false), Phase::RestartNeeded);
        assert_eq!(updates_verdict(false, true), Phase::NotFinished);
        assert_eq!(updates_verdict(false, false), Phase::Completed);
    }

    #[test]
    fn a_feature_upgrade_is_judged_by_the_release_before_and_after() {
        assert_eq!(release_verdict(Some((24, 2)), Some((25, 2))), Some(Phase::Completed));
        assert_eq!(release_verdict(Some((24, 2)), Some((24, 2))), Some(Phase::RolledBack));
        assert_eq!(release_verdict(None, Some((24, 2))), None);
        assert_eq!(release_verdict(Some((24, 2)), None), None);
    }

    fn scratch(name: &str) -> std::path::PathBuf {
        let dir = std::env::temp_dir().join(format!("kintsugi-update-notice-{name}-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();
        dir.join("update-notice.json")
    }

    #[test]
    fn the_file_round_trips_and_an_unreadable_one_reads_as_none() {
        let path = scratch("roundtrip");
        assert_eq!(load(&path), None, "missing");

        started_at(&path, Kind::FeatureUpgrade, 500, Some((24, 2)));
        let saved = load(&path).unwrap();
        assert_eq!((saved.run, saved.kind, saved.phase, saved.before), (500, Kind::FeatureUpgrade, Phase::Installing, Some((24, 2))));
        finished_at(&path, Kind::FeatureUpgrade, Phase::RestartNeeded, 900);
        assert_eq!(load(&path).unwrap().phase, Phase::RestartNeeded);
        settle_at(&path, Kind::FeatureUpgrade, Phase::Completed, 2_000);
        let settled = load(&path).unwrap();
        assert_eq!((settled.phase, settled.at, settled.after_restart, settled.run), (Phase::Completed, 2_000, true, 500));

        std::fs::write(&path, "not json {").unwrap();
        assert_eq!(load(&path), None, "unreadable");
        let _ = std::fs::remove_dir_all(path.parent().unwrap());
    }

    #[test]
    fn cancel_removes_only_an_installing_record_of_that_kind() {
        let path = scratch("cancel");
        started_at(&path, Kind::Updates, 100, None);

        cancel_at(&path, Kind::Repair);
        assert!(load(&path).is_some(), "another kind");
        cancel_at(&path, Kind::Updates);
        assert!(load(&path).is_none());

        started_at(&path, Kind::Updates, 100, None);
        finished_at(&path, Kind::Updates, Phase::Completed, 200);
        cancel_at(&path, Kind::Updates);
        assert!(load(&path).is_some(), "a finished record stays");
        let _ = std::fs::remove_dir_all(path.parent().unwrap());
    }

    /// A stopped service leaves an `Updates` record `Installing`; the next silent pass sets the same install flag without ever
    /// writing a record. That must not read as the record's install running.
    #[test]
    fn an_updates_record_is_live_only_for_the_run_this_process_started() {
        let _guard = crate::os_update::MARK_TEST_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        let left_behind = record(Kind::Updates, Phase::Installing, 100);
        let running = crate::os_update::InstallRunning::start();

        LIVE_RUN.store(0, Ordering::SeqCst);
        assert!(!live(&left_behind), "the flag is set by somebody else's install and this process started no run");
        assert_eq!(current(&left_behind, 200, 0, live(&left_behind)), None);
        LIVE_RUN.store(99, Ordering::SeqCst);
        assert!(!live(&left_behind), "another run");
        LIVE_RUN.store(100, Ordering::SeqCst);
        assert!(live(&left_behind), "this process's run, with the flag set");
        assert_eq!(current(&left_behind, 200, 0, live(&left_behind)).map(|notice| notice.phase), Some(Phase::Installing));

        drop(running);
        assert!(!live(&left_behind), "the flag clearing ends it, as a panic through InstallRunning's Drop does");
        LIVE_RUN.store(0, Ordering::SeqCst);
    }

    #[test]
    fn a_new_start_replaces_the_record() {
        let path = scratch("replace");
        started_at(&path, Kind::Updates, 100, None);
        finished_at(&path, Kind::Updates, Phase::Completed, 150);
        started_at(&path, Kind::Repair, 300, None);

        let saved = load(&path).unwrap();
        assert_eq!((saved.kind, saved.run, saved.phase), (Kind::Repair, 300, Phase::Installing));
        let _ = std::fs::remove_dir_all(path.parent().unwrap());
    }
}
