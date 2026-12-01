//! The root daemon's side of the browser update feature: fetch the plan after the hourly check-in, run the pass, and answer
//! the tray's `RequestKind::BrowserPrompt`. The decisions are `browser_probe.rs` and `browser_updates.rs`; this file only
//! holds the request, the state file and the lock, like the Windows `browser_probe` service half.
//!
//! Fail open: a failed fetch, an empty plan or any panic is a warning and nothing else; the check-in and patching go on.

use std::sync::Mutex;

use anyhow::{Context, Result};

use crate::browser_probe::{self as probe, SystemHost, SystemRunner};
use crate::browser_updates::{self as core, BrowserReply, Saved};
use crate::config::{self, Config};
use crate::logging;

/// The relaunch prompt is off unless an administrator created `browser-relaunch-enabled` in the agent's directory (which
/// only root can write). Starting an updater does not depend on it.
pub fn prompts_enabled() -> bool {
    config::browser_relaunch_flag_path().exists()
}

/// A poll rescans the Mac at most this often (it is what notices that the person restarted the browser).
const RESCAN_SECS: i64 = 60;

/// Held for every load-modify-save of the state file.
static STATE_LOCK: Mutex<()> = Mutex::new(());

fn now_epoch() -> i64 {
    crate::schedule::now_epoch() as i64
}

fn local_minute_of_day() -> u32 {
    // SAFETY: plain libc calls on a zeroed `tm` that lives across them.
    unsafe {
        let now = libc::time(std::ptr::null_mut());
        let mut tm: libc::tm = std::mem::zeroed();
        libc::localtime_r(&now, &mut tm);
        (tm.tm_hour * 60 + tm.tm_min) as u32
    }
}

/// The state file is written by root and read by the tray (to see whether a cycle is open before it asks), so `0644`.
fn save(saved: &Saved, path: &std::path::Path) {
    use std::os::unix::fs::PermissionsExt;
    saved.save(path);
    let _ = std::fs::set_permissions(path, std::fs::Permissions::from_mode(0o644));
}

fn fetch_plan(client: &reqwest::blocking::Client, config: &Config, serial_number: &str) -> Result<Vec<core::Entry>> {
    let response = client
        .post(config.browser_updates_url())
        .header("Content-Type", "application/json")
        .body(core::plan_request_body(serial_number))
        .send()
        .context("the request could not be sent")?;
    anyhow::ensure!(response.status().is_success(), "the server rejected the request (HTTP {})", response.status());
    core::parse_plan_response(&response.text().context("could not read the response")?)
}

/// What the check-in calls after the security agent report: fetch the plan, look, run the updaters that are due. Never
/// fails and never panics out.
pub fn run(client: &reqwest::blocking::Client, config: &Config, serial_number: &str) {
    let attempt = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
        let plan = match fetch_plan(client, config, serial_number) {
            Ok(plan) => plan,
            Err(err) => {
                logging::warn(&format!("could not get the browser update plan, so nothing is done: {err:#}"));
                return;
            }
        };
        let _state = STATE_LOCK.lock().unwrap_or_else(|poisoned| poisoned.into_inner());
        let path = config::browser_updates_state_path();
        let mut saved = Saved::load(&path);
        let now = now_epoch();
        saved.set_plan(plan, now);
        if !saved.plan.is_empty() {
            probe::pass(&SystemHost, &SystemRunner, &mut saved, now, prompts_enabled());
        }
        save(&saved, &path);
    }));
    if attempt.is_err() {
        logging::warn("the browser update pass failed unexpectedly; the check-in goes on");
    }
}

/// Answers a `RequestKind::BrowserPrompt`: the tray's words in, a JSON [`BrowserReply`] out. Anything unreadable, and
/// everything while the prompts are off, gets "nothing". The request names no browser and no path: the open cycle does.
pub fn answer(body: &str) -> String {
    let nothing = || serde_json::to_string(&BrowserReply::default()).unwrap_or_default();
    let Some((command, presenting)) = core::parse_request(body) else { return nothing() };
    if !prompts_enabled() {
        return nothing();
    }
    let _state = STATE_LOCK.lock().unwrap_or_else(|poisoned| poisoned.into_inner());
    let path = config::browser_updates_state_path();
    let mut saved = Saved::load(&path);
    let now = now_epoch();
    if saved.cycle.is_some() && now - saved.scanned_at >= RESCAN_SECS {
        probe::refresh(&SystemHost, &mut saved, now, true);
    }
    let reply = core::answer_with(&mut saved, command, now, local_minute_of_day(), presenting);
    save(&saved, &path);
    serde_json::to_string(&reply).unwrap_or_else(|_| nothing())
}

/// `--diagnose-browsers [fixed-version]`: read-only. Writes no log, starts nothing, closes nothing.
pub fn diagnose(fixed: Option<&str>) -> String {
    probe::diagnose(&SystemHost, fixed, prompts_enabled())
}
