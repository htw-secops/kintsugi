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
//! only-if-needed, a second run (Anytime fires at every check-in, a window at every check-in inside it) does no harm: it
//! finds nothing to install and nothing to restart for.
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
    /// Whether the OS says a restart is needed now, read after the installs.
    fn restart_needed(&mut self) -> bool;
    /// Keeps the run's finish time (RFC 3339, UTC) for the next registration.
    fn record_finished(&mut self, finished_utc: &str);
    /// Restarts the host.
    fn restart(&mut self);
}

/// What a run did, for the log line and the tests.
#[derive(Debug, PartialEq, Eq)]
pub enum Outcome {
    /// Held by this reason; nothing ran and no finish was recorded.
    Held(String),
    /// Ran; `restarted` says whether a restart was ordered.
    Ran { restarted: bool },
}

/// One server run: OS updates, then applications, then the finish time, then a restart only if one is needed. `now_utc`
/// is called after the installs, so the finish time is when the run really finished.
pub fn run(steps: &mut impl Steps, now_utc: impl FnOnce() -> String) -> Outcome {
    if let Some(reason) = steps.hold() {
        return Outcome::Held(reason);
    }
    steps.install_os_updates();
    steps.patch_applications();
    // Before the restart: the registration after the reboot is the one that tells the server.
    steps.record_finished(&now_utc());
    let restarted = steps.restart_needed();
    if restarted {
        steps.restart();
    }
    Outcome::Ran { restarted }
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
    let booted = now_epoch.checked_sub(uptime_secs)?;
    rfc3339(i64::try_from(booted).ok()?)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[derive(Default)]
    struct Recorder {
        hold: Option<String>,
        restart_needed: bool,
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
        fn restart_needed(&mut self) -> bool {
            self.calls.push("restart-needed?".into());
            self.restart_needed
        }
        fn record_finished(&mut self, finished_utc: &str) {
            self.calls.push(format!("finished:{finished_utc}"));
        }
        fn restart(&mut self) {
            self.calls.push("restart".into());
        }
    }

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
        assert_eq!(run(&mut steps, || "2026-12-10T06:00:00Z".into()), Outcome::Ran { restarted: true });
        assert_eq!(steps.calls, ["os", "apps", "finished:2026-12-10T06:00:00Z", "restart-needed?", "restart"]);
    }

    #[test]
    fn no_restart_is_ordered_when_none_is_needed() {
        let mut steps = Recorder::default();
        assert_eq!(run(&mut steps, || "2026-12-10T06:00:00Z".into()), Outcome::Ran { restarted: false });
        assert_eq!(steps.calls, ["os", "apps", "finished:2026-12-10T06:00:00Z", "restart-needed?"]);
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
