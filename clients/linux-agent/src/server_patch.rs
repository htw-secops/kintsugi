//! The server patch run (IP-1131): what a Windows or Linux agent on a **server** does when the check-in answer says
//! `serverPatching.patchNow`. One file, identical in `clients/windows-agent` and `clients/linux-agent` (`cmp` them): only
//! the steps differ, and each agent supplies its own through [`Steps`] (`service.rs` on Windows, `main.rs` on Linux).
//!
//! **The server decides, the agent obeys.** Whether a server may patch now (its mode, its weekly window in an IANA zone,
//! a waiting Do now, maintenance) is `ServerPatchDecision.PatchNow` in C#, sent at the top level of `CreateHostResult` as
//! `serverPatching { mode, patchNow }`, and only to a server. Nothing here repeats that rule: the GCP VMs run on UTC, and
//! writing the window twice in two agents was the design IP-1127 rejected.
//!
//! **A run** installs the OS's own updates (never a Windows feature upgrade), then every pending application on the work
//! list without asking whether it is open, and then restarts **only if the OS says it must**. Because the restart is
//! only-if-needed and guarded, a second run (Anytime fires at every check-in, a window at every check-in inside it) does no harm: it
//! finds nothing to install and nothing to restart for.
//!
//! **One restart per need, not one per run** (IP-1131 review finding 1). A run that orders a restart keeps the time it did
//! (`server-run-restart-ordered`, beside the finish time). If a later run still finds a restart needed although the host
//! has booted since that order, the flag outlived the reboot (a leftover CBS or Windows Update key, a Debian kernel GRUB
//! does not boot), and another restart would not clear it: the run logs it and leaves it to an administrator, who sees
//! Restart Needed on the host. One still needed with no boot since is a restart already under way: no second order.
//! The guard clears once the OS stops asking, checked first thing in every run, before the installs, so a guard whose
//! need a reboot met never outlives it into a later Do now. It is saved before the order and removed if the OS refuses
//! it. See [`restart_decision`].
//!
//! **The finish time** is kept in the state directory and sent as `serverRunFinishedUtc` in every later registration
//! (`CreateHostCommand.ServerRunFinishedUtc`). It is how the server clears a Do now (a finish after the request) and shows
//! Last patched. Written *before* any restart, so the registration after the reboot carries it.
//!
//! Also here, because both server agents send it and it is the same arithmetic: the host's last boot time, which the
//! Servers view turns into uptime, so an administrator can see whether a run's restart happened.

use serde::Deserialize;

/// `CreateHostResult.serverPatching` (`ServerPatchingDto`): present only for a server, absent (null) for an end-user
/// device and from a server built before IP-1130. `mode` is the server's `ServerPatchMode` by name (`Manual`, `Anytime`,
/// `Window`), read only for the log: the decision is `patch_now`. Both fields default, so a reshaped answer reads as
/// "don't patch" rather than failing the whole check-in parse.
#[derive(Debug, Clone, Default, PartialEq, Eq, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ServerPatching {
    #[serde(default)]
    pub mode: Option<String>,
    #[serde(default)]
    pub patch_now: bool,
}

/// Whether this check-in starts a server run. Only on a server (an end-user device ignores the field entirely, whatever
/// a server sends it), and only when the answer says `patchNow`: absent (an older server, or none sent) is no.
pub fn should_run(is_server: bool, answer: Option<&ServerPatching>) -> bool {
    is_server && answer.is_some_and(|answer| answer.patch_now)
}

/// The platform's half of a run. The order and the restart rule are [`run`]'s; each step reports its own failures to the
/// server exactly as the end-user paths do, so a failed step here is logged and the run goes on.
pub trait Steps {
    /// Why the run must not start, or `None`. Asked once, first.
    fn hold(&mut self) -> Option<String>;
    /// Installs every available OS update: Windows quality updates through the Windows Update Agent (never a feature
    /// upgrade), or the distribution's package manager.
    fn install_os_updates(&mut self);
    /// Installs every pending application on the verified work list, without the "is it open" check.
    fn patch_applications(&mut self);
    /// Whether the installs were cut short (the service stopping, Windows shutting down). A run cut short records no
    /// finish, so a Do now stays waiting and the next check-in runs again, and it touches neither the restart nor its guard.
    fn cut_short(&self) -> bool {
        false
    }
    /// Whether the OS says a restart is needed now, read live each time: before the installs when a guard exists (to clear
    /// one whose need a reboot met), and again after them to decide the restart.
    fn restart_needed(&mut self) -> bool;
    /// Keeps the run's finish time (RFC 3339, UTC) for the next registration.
    fn record_finished(&mut self, finished_utc: &str);
    /// When the host last booted, in epoch seconds, or `None` when it cannot be read.
    fn last_boot(&mut self) -> Option<i64>;
    /// When a run last ordered a restart that is still guarded ([`load_restart_ordered`]), in epoch seconds.
    fn restart_ordered_at(&mut self) -> Option<i64>;
    /// Keeps (`Some`) or clears (`None`) the restart guard ([`save_restart_ordered`]).
    fn set_restart_ordered_at(&mut self, ordered_at: Option<i64>);
    /// Orders the restart; `true` when the OS accepted the order.
    fn restart(&mut self) -> bool;
}

/// What a run did, for the log line and the tests.
#[derive(Debug, PartialEq, Eq)]
pub enum Outcome {
    /// Held by this reason; nothing ran and no finish was recorded.
    Held(String),
    /// The installs were cut short: no finish recorded, no restart, the guard untouched.
    CutShort,
    /// Ran to the end; `restart` says what was decided about restarting.
    Ran { restart: Restart },
}

/// What a finished run does about restarting ([`restart_decision`]).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Restart {
    /// The OS needs none: nothing ordered, and the guard is cleared.
    NotNeeded,
    /// Needed, and no earlier run's order stands: ordered now.
    Order,
    /// Needed, but a run already ordered one and the host has not booted since: it is under way (or was cancelled by
    /// somebody at the server), so no second order.
    AlreadyOrdered,
    /// Needed although the host has booted since a run ordered a restart: the flag outlived the reboot (a CBS or Windows
    /// Update key a failed update left behind, or a Debian kernel GRUB does not boot), so another restart would not clear
    /// it and every run would restart the server again. Left to an administrator, who sees Restart Needed on the host.
    StillNeededAfterRestart,
}

/// The restart guard (IP-1131 review finding 1). Pure, so it is pinned by tests. A server in Anytime mode, or inside its
/// window, runs at every hourly check-in; without this, a restart flag that survives the reboot restarts it every hour.
pub fn restart_decision(needed: bool, ordered_at: Option<i64>, last_boot: Option<i64>) -> Restart {
    match (needed, ordered_at) {
        (false, _) => Restart::NotNeeded,
        (true, None) => Restart::Order,
        (true, Some(ordered)) if last_boot.is_some_and(|booted| booted > ordered) => Restart::StillNeededAfterRestart,
        // Not booted since, or the boot time cannot be read: never a second order, which is the side that cannot loop.
        (true, Some(_)) => Restart::AlreadyOrdered,
    }
}

/// One server run: OS updates, then applications, then the finish time, then a restart only if one is needed and the
/// guard allows it ([`restart_decision`]). `now` (epoch seconds) is called after the installs, so the finish time is
/// when the run really finished.
pub fn run(steps: &mut impl Steps, now: impl Fn() -> i64) -> Outcome {
    if let Some(reason) = steps.hold() {
        return Outcome::Held(reason);
    }
    // Before the installs (review 2, finding 1): a guard whose need a reboot already met must not outlive it. In Manual or
    // Window mode no run may come between that reboot and the next Do now, and a guard left from the last order would
    // read as "still needed after our restart" and skip a restart the new updates really need. A flag that survived the
    // reboot still reads true here, so the loop protection holds.
    if steps.restart_ordered_at().is_some() && !steps.restart_needed() {
        steps.set_restart_ordered_at(None);
    }
    steps.install_os_updates();
    steps.patch_applications();
    if steps.cut_short() {
        return Outcome::CutShort;
    }
    // Before the restart: the registration after the reboot is the one that tells the server.
    if let Some(finished) = rfc3339(now()) {
        steps.record_finished(&finished);
    }
    let needed = steps.restart_needed();
    let ordered_at = steps.restart_ordered_at();
    let last_boot = if needed && ordered_at.is_some() { steps.last_boot() } else { None };
    let restart = restart_decision(needed, ordered_at, last_boot);
    match restart {
        Restart::NotNeeded if ordered_at.is_some() => steps.set_restart_ordered_at(None),
        Restart::Order => {
            // Saved before the order (review 2, finding 2): `systemctl reboot` can have systemd stop this process before a
            // write after it lands. Removed again if the OS refused the order, so it is still kept only for an accepted one.
            steps.set_restart_ordered_at(Some(now()));
            if !steps.restart() {
                steps.set_restart_ordered_at(None);
            }
        }
        _ => {}
    }
    Outcome::Ran { restart }
}

/// The epoch second a run last ordered a restart, from `path`; `None` when there is no guard or the file is unreadable.
pub fn load_restart_ordered(path: &std::path::Path) -> Option<i64> {
    std::fs::read_to_string(path).ok()?.trim().parse().ok()
}

/// Keeps (`Some`) or removes (`None`) the guard file. Best-effort: losing it costs at most one more restart.
pub fn save_restart_ordered(path: &std::path::Path, ordered_at: Option<i64>) -> std::io::Result<()> {
    match ordered_at {
        Some(epoch) => std::fs::write(path, epoch.to_string()),
        None => match std::fs::remove_file(path) {
            Err(err) if err.kind() == std::io::ErrorKind::NotFound => Ok(()),
            other => other,
        },
    }
}

/// The last run's finish time from `path`, or `None` when there has been none or the file is unreadable. Only a value
/// that parses as RFC 3339 is sent, so a damaged file cannot fail the check-in's validation on the server.
pub fn load_finished(path: &std::path::Path) -> Option<String> {
    let text = std::fs::read_to_string(path).ok()?;
    let text = text.trim();
    time::OffsetDateTime::parse(text, &time::format_description::well_known::Rfc3339).ok()?;
    Some(text.to_string())
}

/// Writes the finish time to `path`. Best-effort: a failure means the server is not told, so a Do now stays waiting and
/// the next check-in runs again, which the only-if-needed restart makes harmless.
pub fn save_finished(path: &std::path::Path, finished_utc: &str) -> std::io::Result<()> {
    std::fs::write(path, finished_utc)
}

/// `epoch` seconds as RFC 3339 UTC (`2026-12-10T06:00:00Z`), the shape `DateTimeOffset` reads.
pub fn rfc3339(epoch: i64) -> Option<String> {
    time::OffsetDateTime::from_unix_timestamp(epoch).ok()?.format(&time::format_description::well_known::Rfc3339).ok()
}

/// The last boot as RFC 3339 UTC, from the clock now and how long the host has been up, both in seconds. `None` for an
/// uptime longer than the clock (a clock that is badly wrong), so a nonsense boot time is omitted rather than sent.
/// Windows works the boot out this way (`GetTickCount64`); Linux reads `btime`, which is already the boot, so the Linux
/// copy of this file leaves it unused.
#[cfg_attr(not(windows), allow(dead_code))]
pub fn boot_time_utc(now_epoch: u64, uptime_secs: u64) -> Option<String> {
    rfc3339(boot_epoch(now_epoch, uptime_secs)?)
}

/// The last boot in epoch seconds, from the clock now and the uptime; `None` for an uptime longer than the clock.
#[cfg_attr(not(windows), allow(dead_code))]
pub fn boot_epoch(now_epoch: u64, uptime_secs: u64) -> Option<i64> {
    i64::try_from(now_epoch.checked_sub(uptime_secs)?).ok()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[derive(Default)]
    struct Recorder {
        hold: Option<String>,
        cut_short: bool,
        restart_needed: bool,
        /// What the OS says before the installs, when it differs from after them; `None` is the same as after.
        needed_before_installs: Option<bool>,
        restart_fails: bool,
        last_boot: Option<i64>,
        ordered_at: Option<i64>,
        calls: Vec<String>,
    }

    impl Steps for Recorder {
        fn hold(&mut self) -> Option<String> {
            self.hold.clone()
        }
        fn install_os_updates(&mut self) {
            self.calls.push("os".into());
        }
        fn patch_applications(&mut self) {
            self.calls.push("apps".into());
        }
        fn cut_short(&self) -> bool {
            self.cut_short
        }
        fn restart_needed(&mut self) -> bool {
            self.calls.push("restart-needed?".into());
            let installed = self.calls.iter().any(|call| call == "os");
            if installed { self.restart_needed } else { self.needed_before_installs.unwrap_or(self.restart_needed) }
        }
        fn record_finished(&mut self, finished_utc: &str) {
            self.calls.push(format!("finished:{finished_utc}"));
        }
        fn last_boot(&mut self) -> Option<i64> {
            self.last_boot
        }
        fn restart_ordered_at(&mut self) -> Option<i64> {
            self.ordered_at
        }
        fn set_restart_ordered_at(&mut self, ordered_at: Option<i64>) {
            self.calls.push(format!("guard:{ordered_at:?}"));
            self.ordered_at = ordered_at;
        }
        fn restart(&mut self) -> bool {
            self.calls.push("restart".into());
            !self.restart_fails
        }
    }

    /// 2026-12-10T06:00:00Z
    const NOW: i64 = 1_796_882_400;

    fn answer(patch_now: bool) -> ServerPatching {
        ServerPatching { mode: Some("Manual".into()), patch_now }
    }

    #[test]
    fn patch_now_false_or_absent_runs_nothing() {
        assert!(!should_run(true, None), "an older server sends no serverPatching");
        assert!(!should_run(true, Some(&answer(false))));
        assert!(should_run(true, Some(&answer(true))));
    }

    #[test]
    fn an_end_user_device_ignores_the_field() {
        assert!(!should_run(false, Some(&answer(true))));
        assert!(!should_run(false, None));
    }

    #[test]
    fn the_answer_is_read_from_the_servers_names_and_a_missing_patch_now_is_no() {
        let read: ServerPatching = serde_json::from_str(r#"{"mode":"Window","patchNow":true}"#).unwrap();
        assert_eq!(read, ServerPatching { mode: Some("Window".into()), patch_now: true });
        let partial: ServerPatching = serde_json::from_str(r#"{"mode":"Anytime"}"#).unwrap();
        assert!(!partial.patch_now);
    }

    #[test]
    fn a_run_installs_the_os_then_the_applications_then_restarts_only_when_needed() {
        let mut steps = Recorder { restart_needed: true, ..Default::default() };
        assert_eq!(run(&mut steps, || NOW), Outcome::Ran { restart: Restart::Order });
        assert_eq!(steps.calls, ["os", "apps", "finished:2026-12-10T06:00:00Z", "restart-needed?", "guard:Some(1796882400)", "restart"]);
    }

    #[test]
    fn no_restart_is_ordered_when_none_is_needed() {
        let mut steps = Recorder::default();
        assert_eq!(run(&mut steps, || NOW), Outcome::Ran { restart: Restart::NotNeeded });
        assert_eq!(steps.calls, ["os", "apps", "finished:2026-12-10T06:00:00Z", "restart-needed?"]);
    }

    // The restart guard (review finding 1): a flag that outlives the reboot must not restart the server every hour.
    #[test]
    fn needed_and_booted_since_our_last_restart_orders_no_restart() {
        assert_eq!(restart_decision(true, Some(NOW - 3600), Some(NOW - 3500)), Restart::StillNeededAfterRestart);
        let mut steps = Recorder { restart_needed: true, ordered_at: Some(NOW - 3600), last_boot: Some(NOW - 3500), ..Default::default() };
        assert_eq!(run(&mut steps, || NOW), Outcome::Ran { restart: Restart::StillNeededAfterRestart });
        assert!(!steps.calls.contains(&"restart".to_string()));
        assert_eq!(steps.ordered_at, Some(NOW - 3600), "the guard stays until the OS stops asking");
    }

    #[test]
    fn needed_and_not_booted_since_orders_no_second_restart() {
        assert_eq!(restart_decision(true, Some(NOW - 60), Some(NOW - 86_400)), Restart::AlreadyOrdered);
        assert_eq!(restart_decision(true, Some(NOW - 60), None), Restart::AlreadyOrdered, "an unreadable boot never restarts again");
        let mut steps = Recorder { restart_needed: true, ordered_at: Some(NOW - 60), last_boot: Some(NOW - 86_400), ..Default::default() };
        assert_eq!(run(&mut steps, || NOW), Outcome::Ran { restart: Restart::AlreadyOrdered });
        assert!(!steps.calls.contains(&"restart".to_string()));
    }

    #[test]
    fn needed_with_no_earlier_order_restarts() {
        assert_eq!(restart_decision(true, None, Some(NOW - 86_400)), Restart::Order);
        assert_eq!(restart_decision(true, None, None), Restart::Order);
    }

    #[test]
    fn not_needed_clears_the_guard() {
        assert_eq!(restart_decision(false, Some(NOW - 3600), Some(NOW - 3500)), Restart::NotNeeded);
        let mut steps = Recorder { ordered_at: Some(NOW - 3600), last_boot: Some(NOW - 3500), ..Default::default() };
        assert_eq!(run(&mut steps, || NOW), Outcome::Ran { restart: Restart::NotNeeded });
        assert_eq!(steps.ordered_at, None);
        assert!(steps.calls.contains(&"guard:None".to_string()));
    }

    // Review 2, finding 1: a guard whose need a reboot met is cleared before the installs, so a restart the new updates
    // need is ordered (Manual mode: no run came between the reboot and this Do now).
    #[test]
    fn an_earlier_guard_not_needed_before_the_installs_but_needed_after_them_orders_a_restart() {
        let mut steps = Recorder {
            needed_before_installs: Some(false),
            restart_needed: true,
            ordered_at: Some(NOW - 30 * 86_400),
            last_boot: Some(NOW - 30 * 86_400 + 120),
            ..Default::default()
        };
        assert_eq!(run(&mut steps, || NOW), Outcome::Ran { restart: Restart::Order });
        assert_eq!(steps.calls.first().map(String::as_str), Some("restart-needed?"));
        assert!(steps.calls.contains(&"restart".to_string()));
        assert_eq!(steps.ordered_at, Some(NOW));
    }

    // Review 2, finding 2: the guard is saved before the order and removed if the OS refuses it.
    #[test]
    fn the_guard_is_saved_before_the_order_and_removed_when_the_order_fails() {
        let mut steps = Recorder { restart_needed: true, restart_fails: true, ..Default::default() };
        assert_eq!(run(&mut steps, || NOW), Outcome::Ran { restart: Restart::Order });
        let tail: Vec<&str> = steps.calls.iter().rev().take(3).rev().map(String::as_str).collect();
        assert_eq!(tail, ["guard:Some(1796882400)", "restart", "guard:None"]);
        assert_eq!(steps.ordered_at, None, "a refused order leaves no guard, so the next run orders it again");
    }

    #[test]
    fn a_run_cut_short_records_no_finish_and_leaves_the_restart_and_its_guard_alone() {
        let mut steps = Recorder { cut_short: true, restart_needed: true, ordered_at: Some(NOW - 60), ..Default::default() };
        assert_eq!(run(&mut steps, || NOW), Outcome::CutShort);
        assert_eq!(steps.calls, ["restart-needed?", "os", "apps"]);
        assert_eq!(steps.ordered_at, Some(NOW - 60));
    }

    #[test]
    fn the_guard_is_persisted_read_back_and_removed() {
        let dir = std::env::temp_dir().join(format!("kintsugi-server-guard-{}", std::process::id()));
        let _ = std::fs::create_dir_all(&dir);
        let path = dir.join("server-run-restart-ordered");
        let _ = std::fs::remove_file(&path);
        assert_eq!(load_restart_ordered(&path), None);
        save_restart_ordered(&path, Some(NOW)).unwrap();
        assert_eq!(load_restart_ordered(&path), Some(NOW));
        save_restart_ordered(&path, None).unwrap();
        assert_eq!(load_restart_ordered(&path), None);
        save_restart_ordered(&path, None).unwrap();
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn a_held_run_does_nothing_and_records_no_finish() {
        let mut steps = Recorder { hold: Some("maintenance".into()), restart_needed: true, ..Default::default() };
        assert_eq!(run(&mut steps, || unreachable!()), Outcome::Held("maintenance".into()));
        assert!(steps.calls.is_empty());
    }

    #[test]
    fn the_finish_time_is_persisted_and_read_back_and_a_damaged_file_is_none() {
        let dir = std::env::temp_dir().join(format!("kintsugi-server-patch-{}", std::process::id()));
        let _ = std::fs::create_dir_all(&dir);
        let path = dir.join("server-run-finished");
        let _ = std::fs::remove_file(&path);
        assert_eq!(load_finished(&path), None);
        save_finished(&path, "2026-12-10T06:00:00Z").unwrap();
        assert_eq!(load_finished(&path).as_deref(), Some("2026-12-10T06:00:00Z"));
        std::fs::write(&path, "yesterday").unwrap();
        assert_eq!(load_finished(&path), None);
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn the_boot_time_is_now_less_the_uptime_and_an_impossible_uptime_is_none() {
        // 2026-12-10T06:00:00Z
        let now = 1_796_882_400;
        assert_eq!(boot_time_utc(now, 3600).as_deref(), Some("2026-12-10T05:00:00Z"));
        assert_eq!(boot_time_utc(now, 0).as_deref(), Some("2026-12-10T06:00:00Z"));
        assert_eq!(boot_time_utc(10, 20), None);
    }
}
