//! The per-user agent's half of the browser relaunch notice: what the person sees, and closing and reopening their own
//! browser. The decision and the schedule are the root service's (`browser_probe::answer`, from `browser_updates`). Read
//! the Windows `browser_prompt.rs` first: this is the same conversation, on its own request kind
//! ([`RequestKind::BrowserPrompt`]), with zenity or kdialog for the words.
//!
//! Every [`POLL_INTERVAL`], while an administrator has switched the feature on (`browser-relaunch-enabled`) and a dialog
//! program exists, this process sends a `poll` and gets a `BrowserReply`: nothing, the reminder, the final warning or the
//! countdown, and sometimes "relaunch these browsers now". A button press is a request of the same kind. It is **a prompt,
//! never an instruction**: it names no browser and no path, and the service honours it only while a relaunch is pending.
//! A reply with `relaunch` makes this process close **its own user's** browser (`own_processes`: this uid, an executable
//! under the vendor's folder) and start it again with `--restore-last-session`. The service never touches a window.
//!
//! **The close is graceful and nothing is killed.** Only the browser's main process (the one with no `--type=` argument)
//! gets `SIGTERM`, which Chrome and Edge treat as a request to shut down and save the session, as they do when the desktop
//! session ends. The helpers follow it down. Then this waits [`CLOSE_WAIT`]; if anything of that user's is still running,
//! the browser is **not** started again (a second launch would only open a window in the old process) and nothing is
//! forced: the cycle orders it again. Never `SIGKILL`, never `pkill`. The warning step is the countdown the person has just
//! been shown. UNVERIFIED on a real Chrome or Edge: the `SIGTERM` handling and the restored tabs are from the browsers'
//! documented behaviour, not from a run.
//!
//! The browser is started with `systemd-run --user` when that exists, so it is not a child of this agent's unit: a
//! self-update restarts that unit, and its default would stop the person's browser with it.

use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::mpsc::Sender;
use std::time::{Duration, Instant};

use crate::browser_probe::{binary_dir, launchers, prompts_enabled};
use crate::browser_updates::{self as core, App, BrowserReply, Command, Snooze, View};
use crate::queue::{self, RequestKind};
use crate::{config, dialogs, logging, presence};

/// One poll is a request to a systemd unit, so a minute and only while the switch is on (see `forced_patch_run::POLL_INTERVAL`).
const POLL_INTERVAL: Duration = Duration::from_secs(60);
const CLOSE_WAIT: Duration = Duration::from_secs(30);
const REQUEST_TIMEOUT: Duration = Duration::from_secs(60);
/// How long the reminder stands before it is taken down unanswered.
const REMINDER_TIMEOUT_SECS: u64 = 10 * 60;
const CHOICE_ATTEMPTS: usize = 3;

/// Said wherever a browser is about to close: what happens to the person's tabs.
pub const TABS_NOTE: &str = "The browser will close and reopen, and your tabs are restored.";

// -------------------------------------------------------------------------------------------------
// The words
// -------------------------------------------------------------------------------------------------

fn apps_of(reply: &BrowserReply) -> Vec<App> {
    reply.apps.iter().filter_map(|word| App::parse(word)).collect()
}

/// `Google Chrome`, `Google Chrome and Microsoft Edge`.
fn apps_phrase(reply: &BrowserReply) -> String {
    apps_of(reply).iter().map(|app| app.display_name()).collect::<Vec<_>>().join(" and ")
}

fn cve_line(reply: &BrowserReply) -> String {
    if reply.cves.is_empty() {
        String::new()
    } else {
        format!("\n\nSecurity fixes: {}", reply.cves.join(", "))
    }
}

fn minutes_phrase(minutes: i64) -> String {
    if minutes <= 1 {
        "1 minute".to_string()
    } else {
        format!("{minutes} minutes")
    }
}

pub fn notify_text(reply: &BrowserReply) -> String {
    format!(
        "A security update for {} is ready, and it only protects you after the browser restarts. {TABS_NOTE} Finish anything you are typing on a web page first.{}",
        apps_phrase(reply),
        cve_line(reply)
    )
}

pub fn final_warning_text(reply: &BrowserReply, minutes_left: i64) -> String {
    format!(
        "{} will restart in {}. This security update has waited as long as it can. {TABS_NOTE} Save your work now: finish anything you are typing on a web page.",
        apps_phrase(reply),
        minutes_phrase(minutes_left)
    )
}

pub fn countdown_text(reply: &BrowserReply, minutes_left: i64) -> String {
    format!(
        "Restarting {} in about {}. {TABS_NOTE} Save your work now: finish anything you are typing on a web page. This message returns if you close it.",
        apps_phrase(reply),
        minutes_phrase(minutes_left)
    )
}

const RELAUNCH: &str = "Relaunch now";

// -------------------------------------------------------------------------------------------------
// Talking to the service
// -------------------------------------------------------------------------------------------------

fn ask(command: Command, presenting: bool) -> anyhow::Result<BrowserReply> {
    let result = queue::submit(&config::queue_dir(), RequestKind::BrowserPrompt, &core::request_body(command, presenting), REQUEST_TIMEOUT)?;
    if !result.success {
        anyhow::bail!("the service could not answer the browser prompt request: {}", result.output.trim());
    }
    if result.output.trim().is_empty() {
        return Ok(BrowserReply::default());
    }
    Ok(serde_json::from_str(&result.output)?)
}

fn not_visible() -> bool {
    presence::obstruction().is_some()
}

/// Sends what the person chose, retrying, tells them what it did, and relaunches if the service says so.
fn act(command: Command) {
    let mut last = None;
    for attempt in 0..CHOICE_ATTEMPTS {
        if attempt > 0 {
            std::thread::sleep(Duration::from_secs(2));
        }
        match ask(command, not_visible()) {
            Ok(reply) => {
                if let Some(message) = &reply.message {
                    dialogs::notify("Browser update", message);
                }
                relaunch_in_background(&reply);
                return;
            }
            Err(err) => last = Some(err),
        }
    }
    if let Some(err) = last {
        logging::warn(&format!("could not send the browser choice to the service: {err:#}"));
    }
    dialogs::notify("Browser update", "Your choice could not be sent. Your browser will be asked to restart again soon.");
}

// -------------------------------------------------------------------------------------------------
// Closing and reopening the person's own browser
// -------------------------------------------------------------------------------------------------

static RELAUNCHING: AtomicBool = AtomicBool::new(false);

fn relaunch_in_background(reply: &BrowserReply) {
    let apps: Vec<App> = reply.relaunch.iter().filter_map(|word| App::parse(word)).collect();
    if apps.is_empty() || RELAUNCHING.swap(true, Ordering::SeqCst) {
        return;
    }
    std::thread::spawn(move || {
        for app in apps {
            relaunch(app);
        }
        RELAUNCHING.store(false, Ordering::SeqCst);
    });
}

/// This user's processes of `app`: (pid, is the main process). Matched by this uid and an executable under the vendor's
/// folder (a replaced file still reads `... (deleted)`), never by name alone.
fn own_processes(app: App) -> Vec<(i32, bool)> {
    use std::os::unix::fs::MetadataExt;
    // SAFETY: plain call, no arguments.
    let me = unsafe { libc::geteuid() };
    let Ok(entries) = std::fs::read_dir("/proc") else { return Vec::new() };
    let dir = std::path::Path::new(binary_dir(app));
    entries
        .flatten()
        .filter_map(|entry| {
            let pid: i32 = entry.file_name().to_string_lossy().parse().ok()?;
            let proc = entry.path();
            if std::fs::metadata(&proc).ok()?.uid() != me {
                return None;
            }
            let link = std::fs::read_link(proc.join("exe")).ok()?;
            let text = link.to_string_lossy();
            std::path::Path::new(text.strip_suffix(" (deleted)").unwrap_or(&text)).starts_with(dir).then_some(())?;
            let cmdline = std::fs::read(proc.join("cmdline")).unwrap_or_default();
            let helper = cmdline.split(|b| *b == 0).any(|argument| argument.starts_with(b"--type="));
            Some((pid, !helper))
        })
        .collect()
}

/// Whether every one of these processes is gone within `timeout`.
fn wait_for_exit(pids: &[i32], timeout: Duration) -> bool {
    let deadline = Instant::now() + timeout;
    loop {
        if pids.iter().all(|pid| !std::path::Path::new(&format!("/proc/{pid}")).exists()) {
            return true;
        }
        if Instant::now() >= deadline {
            return false;
        }
        std::thread::sleep(Duration::from_millis(500));
    }
}

/// Starts the browser's launcher with its session restored, outside this agent's own unit when it can.
fn start(app: App) {
    let Some(launcher) = launchers(app).into_iter().find(|path| std::path::Path::new(path).is_file()) else {
        logging::warn(&format!("browser relaunch: no launcher found for {}", app.display_name()));
        return;
    };
    let run = ["/usr/bin/systemd-run", "/bin/systemd-run"].into_iter().find(|path| std::path::Path::new(path).is_file());
    let mut command = match run {
        Some(systemd_run) => {
            let mut command = std::process::Command::new(systemd_run);
            command.args(["--user", "--quiet", "--collect", "--setenv=DISPLAY", "--setenv=WAYLAND_DISPLAY", "--setenv=XAUTHORITY", launcher]);
            command
        }
        None => std::process::Command::new(launcher),
    };
    command.arg("--restore-last-session").stdin(std::process::Stdio::null()).stdout(std::process::Stdio::null()).stderr(std::process::Stdio::null());
    if let Err(err) = command.spawn() {
        logging::warn(&format!("browser relaunch: could not start {} again: {err}", app.display_name()));
    }
}

/// Closes this user's `app` gracefully, waits, and starts it again with its session restored. Never kills anything.
fn relaunch(app: App) {
    let mine = own_processes(app);
    let mains: Vec<i32> = mine.iter().filter(|(_, main)| *main).map(|(pid, _)| *pid).collect();
    if mains.is_empty() {
        return;
    }
    logging::info(&format!("browser relaunch: asking {} to close so it can update", app.display_name()));
    for pid in &mains {
        // SAFETY: a signal to a process of this user, found a moment ago; it has no memory effect here.
        unsafe { libc::kill(*pid, libc::SIGTERM) };
    }
    let all: Vec<i32> = mine.iter().map(|(pid, _)| *pid).collect();
    if wait_for_exit(&all, CLOSE_WAIT) {
        start(app);
    } else {
        logging::info(&format!("browser relaunch: {} did not exit in time; it is left running and asked again later", app.display_name()));
    }
}

// -------------------------------------------------------------------------------------------------
// Showing it
// -------------------------------------------------------------------------------------------------

/// Whether a dialog is on screen (or on its way) on the UI thread.
static CARD_UP: AtomicBool = AtomicBool::new(false);

fn show(reply: BrowserReply) -> anyhow::Result<()> {
    let now = crate::schedule::now_epoch() as i64;
    match reply.view.clone() {
        View::None => {}
        View::Notify { .. } => {
            logging::info("showing the browser relaunch reminder");
            match dialogs::ask(&notify_text(&reply), RELAUNCH, "Remind me in 1 hour", REMINDER_TIMEOUT_SECS)? {
                Some(true) => act(Command::RelaunchNow),
                Some(false) => act(Command::Snooze(Snooze::OneHour)),
                None => {}
            }
        }
        View::FinalWarning { restart_at } if restart_at > now => {
            logging::info("showing the final browser relaunch warning");
            let text = final_warning_text(&reply, minutes_until(restart_at, now));
            if dialogs::ask(&text, RELAUNCH, "Not now", (restart_at - now) as u64)? == Some(true) {
                act(Command::RelaunchNow);
            }
        }
        View::FinalWarning { .. } => {}
        View::Countdown { restart_at } => {
            logging::info("showing the browser relaunch countdown");
            loop {
                let now = crate::schedule::now_epoch() as i64;
                if now >= restart_at {
                    break;
                }
                match dialogs::ask(&countdown_text(&reply, minutes_until(restart_at, now)), RELAUNCH, "Close", (restart_at - now) as u64)? {
                    Some(true) => {
                        act(Command::RelaunchNow);
                        break;
                    }
                    Some(false) => std::thread::sleep(Duration::from_secs(30)),
                    None => break,
                }
            }
        }
    }
    Ok(())
}

fn minutes_until(at: i64, now: i64) -> i64 {
    ((at - now).max(0) + 59) / 60
}

/// Decides what to show now: the reminder and the final warning are held while the screen cannot be seen and shown when
/// that ends; the countdown is the last word and is never held or replaced by anything softer; a held warning or
/// countdown whose time has passed is dropped.
fn next_to_show(held: &mut Option<BrowserReply>, incoming: BrowserReply, hidden: bool, now: i64) -> Option<BrowserReply> {
    if incoming.view != View::None && !matches!(held.as_ref().map(|h| &h.view), Some(View::Countdown { .. })) {
        *held = Some(incoming);
    }
    if matches!(held.as_ref().map(|h| &h.view), Some(View::FinalWarning { restart_at } | View::Countdown { restart_at }) if *restart_at <= now) {
        *held = None;
    }
    match held.as_ref().map(|h| &h.view) {
        Some(View::Countdown { .. }) => held.take(),
        Some(_) if !hidden => held.take(),
        _ => None,
    }
}

fn poll(held: &mut Option<BrowserReply>, to_ui: &Sender<BrowserReply>) -> anyhow::Result<()> {
    let hidden = not_visible();
    let mut reply = ask(Command::Poll, hidden)?;
    relaunch_in_background(&reply);
    // Another person's browser is theirs to restart: no prompt for one this user does not run.
    if reply.view != View::None && !apps_of(&reply).iter().any(|app| !own_processes(*app).is_empty()) {
        reply.view = View::None;
    }
    if let Some(view) = next_to_show(held, reply, hidden, crate::schedule::now_epoch() as i64) {
        if CARD_UP.swap(true, Ordering::SeqCst) {
            *held = Some(view);
        } else if to_ui.send(view).is_err() {
            CARD_UP.store(false, Ordering::SeqCst);
        }
    }
    Ok(())
}

/// Starts the agent's two threads: one that polls the service every [`POLL_INTERVAL`], and one that owns the dialogs, so
/// the polling goes on while one is up (the service counts a countdown as shown only while it is being polled). Polls only
/// while `browser-relaunch-enabled` exists and a dialog program is installed: without one nothing could be shown, and a
/// countdown nobody saw must never end in a relaunch.
pub fn spawn_ui() {
    let (to_ui, from_poll) = std::sync::mpsc::channel::<BrowserReply>();
    std::thread::spawn(move || {
        for reply in from_poll {
            if let Err(err) = show(reply) {
                logging::warn(&format!("could not show the browser relaunch prompt: {err:#}"));
            }
            CARD_UP.store(false, Ordering::SeqCst);
        }
    });
    std::thread::spawn(move || {
        let mut held = None;
        let mut failing = false;
        let mut said_no_dialog = false;
        loop {
            std::thread::sleep(POLL_INTERVAL);
            if !prompts_enabled() {
                continue;
            }
            if !dialogs::can_ask() {
                if !said_no_dialog {
                    said_no_dialog = true;
                    logging::info("browser relaunch: no dialog program (zenity or kdialog), so no relaunch notice is polled for here");
                }
                continue;
            }
            match poll(&mut held, &to_ui) {
                Ok(()) => failing = false,
                Err(err) if !failing => {
                    failing = true;
                    logging::warn(&format!("the browser relaunch poll failed: {err:#}"));
                }
                Err(_) => {}
            }
        }
    });
}

#[cfg(test)]
mod tests {
    use super::*;

    fn reply(view: View) -> BrowserReply {
        BrowserReply { view, apps: vec!["chrome".into(), "edge".into()], cves: vec!["CVE-2026-0001".into()], relaunch: vec![], message: None }
    }

    #[test]
    fn every_notice_says_the_browser_closes_and_reopens_and_the_tabs_are_restored() {
        let texts = [notify_text(&reply(View::None)), final_warning_text(&reply(View::None), 30), countdown_text(&reply(View::None), 5)];
        for text in texts {
            assert!(text.contains("Google Chrome and Microsoft Edge"), "{text}");
            assert!(text.contains("close and reopen"), "{text}");
            assert!(text.contains("tabs are restored"), "{text}");
        }
        assert!(notify_text(&reply(View::None)).contains("CVE-2026-0001"));
        assert!(final_warning_text(&reply(View::None), 30).contains("30 minutes"));
    }

    #[test]
    fn a_reminder_is_held_while_the_screen_is_hidden_and_the_countdown_never_is() {
        let notify = reply(View::Notify { snoozes: vec![] });
        let mut held = None;
        assert!(next_to_show(&mut held, notify.clone(), true, 100).is_none());
        assert!(next_to_show(&mut held, reply(View::None), false, 100).is_some(), "shown when the screen is back");

        assert!(next_to_show(&mut held, reply(View::Countdown { restart_at: 500 }), true, 100).is_some(), "not held");
        let mut held = Some(reply(View::Countdown { restart_at: 500 }));
        assert!(next_to_show(&mut held, notify, false, 100).unwrap().view == View::Countdown { restart_at: 500 }, "not replaced by anything softer");
        let mut stale = Some(reply(View::FinalWarning { restart_at: 50 }));
        assert!(next_to_show(&mut stale, reply(View::None), false, 100).is_none(), "a warning whose time has passed is dropped");
    }

    #[test]
    fn minutes_round_up_and_never_show_zero() {
        assert_eq!(minutes_until(1000, 1000 - 61), 2);
        assert_eq!(minutes_until(1000, 1000), 0);
        assert_eq!(minutes_phrase(0), "1 minute");
    }
}
