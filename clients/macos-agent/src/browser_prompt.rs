//! The per-user process's half of the browser relaunch notice: what the person sees, and closing and reopening their own
//! browser. The decision and the schedule are the root daemon's (`browser_service::answer`, from `browser_updates`); this
//! is the Windows tray's `browser_prompt.rs` on macOS's queue and cards.
//!
//! Every minute, while an administrator has switched the feature on (`browser-relaunch-enabled`) **and** the daemon's state
//! file shows an open relaunch cycle, this process sends a `poll` and gets a `BrowserReply`: nothing, the reminder, the
//! final warning or the countdown, and sometimes "relaunch these browsers now". (The cycle check is a file read: without
//! it every Mac would wake the root daemon every minute for nothing.) A button press is a request of the same kind
//! (`RequestKind::BrowserPrompt`). It is **a prompt, never an instruction**: it names no browser and no path, and the
//! daemon honours it only while a cycle is open.
//!
//! The words are drawn by the same `popup::choose` card every other question uses, from this thread (it is a child
//! process, so no AppKit here). The reminder and the final warning are held while the screen cannot be seen
//! (`presence::obstruction`); the countdown never is.
//!
//! **The relaunch is done here, in the person's own session, and only to their own processes.** A reply that lists
//! browsers makes this process ask the app to quit the way the person would (AppleScript `quit` by bundle id: the browser
//! saves its session), wait up to [`CLOSE_WAIT`] for its processes to end, and open the same bundle again with
//! `--restore-last-session`. If it is still running (an unsaved-form prompt, say) it is left alone. Nothing is ever
//! killed: no signal, no `killall`. A notice is dropped when this account has none of that browser running, since another
//! person's browser is theirs to restart. UNCONFIRMED: the AppleScript quit may ask for an Automation permission the
//! first time (TCC); if it is refused the quit fails, is logged, and the cycle's next notice comes as scheduled.

use std::process::Command;
use std::time::{Duration, Instant};

use crate::browser_probe::{self as probe, Host, SystemHost};
use crate::browser_updates::{self as core, App, BrowserReply, Command as Ask, Saved, Snooze, View};
use crate::popup::{self, Button, ButtonStyle, Callout, Card, Tone};
use crate::queue::{self, RequestKind};
use crate::{config, dialogs, logging, presence, schedule};

/// How often the process asks, while a cycle is open.
const POLL_INTERVAL: Duration = Duration::from_secs(60);

/// How long the browser gets to quit before it is left alone.
const CLOSE_WAIT: Duration = Duration::from_secs(30);

/// How long an unanswered reminder stays up. Unanswered is not a choice: the schedule asks again an hour later.
const REMINDER_TIMEOUT_SECS: u64 = 10 * 60;

const TITLE: &str = "Browser update";

/// Said wherever a browser is about to close: what happens to the person's tabs.
pub const TABS_NOTE: &str = "The browser will close and reopen, and your tabs are restored.";

// -------------------------------------------------------------------------------------------------
// The words
// -------------------------------------------------------------------------------------------------

fn apps_of(words: &[String]) -> Vec<App> {
    words.iter().filter_map(|word| App::parse(word)).collect()
}

/// `Google Chrome`, `Google Chrome and Microsoft Edge`.
fn apps_phrase(reply: &BrowserReply) -> String {
    apps_of(&reply.apps).iter().map(|app| app.display_name()).collect::<Vec<_>>().join(" and ")
}

/// Whole minutes left, at least one.
fn minutes_until(restart_at: i64, now: i64) -> i64 {
    ((restart_at - now).max(0) + 59) / 60
}

fn minutes_phrase(minutes: i64) -> String {
    if minutes == 1 { "1 minute".to_string() } else { format!("{minutes} minutes") }
}

fn cve_callout(reply: &BrowserReply) -> Option<Callout> {
    (!reply.cves.is_empty()).then(|| Callout { tone: Tone::Info, title: Some("Security fixes".to_string()), text: reply.cves.join(", ") })
}

fn save_work_callout() -> Callout {
    Callout { tone: Tone::Warning, title: Some("Save your work now".to_string()), text: "Finish anything you are typing on a web page.".to_string() }
}

fn card(title: String, body: String, callout: Option<Callout>, note: Option<String>, buttons: Vec<Button>, focused: usize) -> Card {
    Card {
        eyebrow: TITLE.to_string(),
        title,
        body: Some(body),
        rows: Vec::new(),
        more: 0,
        callout,
        progress: None,
        field: None,
        note,
        footer_note: None,
        buttons,
        focused,
    }
}

fn relaunch_button() -> Button {
    Button { label: "Relaunch now".to_string(), style: ButtonStyle::Primary }
}

/// The reminder and what each of its buttons stands for, left to right. The primary button is last and the safe choice is
/// the one Return presses. Only "Tonight" and "In 1 hour" are offered: four pills do not fit the card's width.
pub fn notify_card(reply: &BrowserReply, offered: &[Snooze]) -> (Card, Vec<Ask>) {
    let apps = apps_phrase(reply);
    let mut buttons = Vec::new();
    let mut choices = Vec::new();
    for (snooze, label) in [(Snooze::Tonight, "Tonight"), (Snooze::OneHour, "In 1 hour")] {
        if offered.contains(&snooze) {
            buttons.push(Button { label: label.to_string(), style: ButtonStyle::Neutral });
            choices.push(Ask::Snooze(snooze));
        }
    }
    let focused = buttons.len().saturating_sub(1);
    buttons.push(relaunch_button());
    choices.push(Ask::RelaunchNow);
    let body = format!(
        "A security update for {apps} is ready, and it only protects you after the browser restarts. {TABS_NOTE} Finish anything you are typing on a web page first."
    );
    let note = Some("You can choose a time that suits you. You will be reminded again.".to_string());
    (card(format!("Please restart {apps}"), body, cve_callout(reply), note, buttons, focused), choices)
}

/// The final warning: the browser restarts at the deadline whatever happens.
pub fn final_warning_card(reply: &BrowserReply, minutes_left: i64) -> Card {
    let apps = apps_phrase(reply);
    card(
        format!("{apps} will restart in {}", minutes_phrase(minutes_left)),
        format!("This security update has waited as long as it can. {TABS_NOTE}"),
        Some(save_work_callout()),
        None,
        vec![relaunch_button()],
        0,
    )
}

/// The countdown: no way to put it off, and a button to get it over with.
pub fn countdown_card(reply: &BrowserReply, minutes_left: i64) -> Card {
    let apps = apps_phrase(reply);
    card(
        format!("Restarting {apps} in about {}", minutes_phrase(minutes_left)),
        TABS_NOTE.to_string(),
        Some(save_work_callout()),
        Some("This message returns if you close it. The browser closes and reopens when the time is up.".to_string()),
        vec![relaunch_button()],
        0,
    )
}

// -------------------------------------------------------------------------------------------------
// Talking to the daemon
// -------------------------------------------------------------------------------------------------

fn ask(command: Ask) -> anyhow::Result<BrowserReply> {
    // `presenting` is always false: this Mac has no reliable "presenting" signal; a hidden screen holds the notice instead.
    let result = queue::submit(&config::queue_dir(), RequestKind::BrowserPrompt, &core::request_body(command, false))?;
    if !result.success {
        anyhow::bail!("the daemon could not answer the browser prompt request: {}", result.output);
    }
    if result.output.trim().is_empty() {
        return Ok(BrowserReply::default());
    }
    Ok(serde_json::from_str(&result.output)?)
}

/// Sends what the person chose (twice if it fails once), tells them what it did, and relaunches if the daemon says so.
fn act(command: Ask) {
    let reply = ask(command).or_else(|_| {
        std::thread::sleep(Duration::from_secs(2));
        ask(command)
    });
    match reply {
        Ok(reply) => {
            if let Some(message) = &reply.message {
                dialogs::notify(TITLE, message);
            }
            relaunch_all(&reply);
        }
        Err(err) => {
            logging::warn(&format!("could not send the browser choice to the daemon: {err:#}"));
            dialogs::notify(TITLE, "Your choice could not be sent. Your browser will be asked to restart again soon.");
        }
    }
}

// -------------------------------------------------------------------------------------------------
// Closing and reopening the person's own browser
// -------------------------------------------------------------------------------------------------

fn my_uid() -> u32 {
    // SAFETY: getuid() cannot fail.
    unsafe { libc::getuid() }
}

fn own_bundles(app: App) -> Vec<std::path::PathBuf> {
    probe::own_bundles(&SystemHost.processes(), my_uid(), app)
}

fn relaunch_all(reply: &BrowserReply) {
    for app in apps_of(&reply.relaunch) {
        relaunch(app);
    }
}

/// Quits this account's `app` the way the person would, waits, and opens it again with its session restored. Never kills.
fn relaunch(app: App) {
    let bundles = own_bundles(app);
    if bundles.is_empty() {
        return;
    }
    logging::info(&format!("browser relaunch: asking {} to quit so it can update", app.display_name()));
    let script = format!("tell application id \"{}\" to quit", probe::bundle_id(app));
    match Command::new("osascript").arg("-e").arg(&script).output() {
        Ok(output) if output.status.success() => {}
        Ok(output) => logging::warn(&format!("browser relaunch: the quit request was refused: {}", String::from_utf8_lossy(&output.stderr).trim())),
        Err(err) => logging::warn(&format!("browser relaunch: could not run osascript: {err}")),
    }
    let started = Instant::now();
    while !own_bundles(app).is_empty() && started.elapsed() < CLOSE_WAIT {
        std::thread::sleep(Duration::from_secs(1));
    }
    if !own_bundles(app).is_empty() {
        logging::info(&format!("browser relaunch: {} did not quit (it may be asking about unsaved work), so it is left running", app.display_name()));
        return;
    }
    for bundle in bundles {
        if let Err(err) = Command::new("/usr/bin/open").arg("-a").arg(&bundle).args(["--args", "--restore-last-session"]).spawn() {
            logging::warn(&format!("browser relaunch: could not open {} again: {err}", app.display_name()));
        }
    }
}

// -------------------------------------------------------------------------------------------------
// Showing it
// -------------------------------------------------------------------------------------------------

fn show(reply: BrowserReply) -> anyhow::Result<()> {
    let now = schedule::now_epoch() as i64;
    match reply.view.clone() {
        View::None => {}
        View::Notify { snoozes } => {
            let offered: Vec<Snooze> = snoozes.iter().filter_map(|word| Snooze::parse(word)).collect();
            let (card, choices) = notify_card(&reply, &offered);
            logging::info("showing the browser relaunch reminder");
            if let Some(command) = popup::choose(&card, REMINDER_TIMEOUT_SECS)?.and_then(|index| choices.get(index).copied()) {
                act(command);
            }
        }
        View::FinalWarning { restart_at } if restart_at > now => {
            logging::info("showing the final browser relaunch warning");
            if popup::choose(&final_warning_card(&reply, minutes_until(restart_at, now)), (restart_at - now) as u64)?.is_some() {
                act(Ask::RelaunchNow);
            }
        }
        View::FinalWarning { .. } => {}
        View::Countdown { restart_at } => {
            logging::info("showing the browser relaunch countdown");
            loop {
                let now = schedule::now_epoch() as i64;
                if now >= restart_at {
                    break;
                }
                if popup::choose(&countdown_card(&reply, minutes_until(restart_at, now)), (restart_at - now) as u64)?.is_some() {
                    act(Ask::RelaunchNow);
                    break;
                }
            }
        }
    }
    Ok(())
}

/// Decides what to show now: the reminder and the final warning are held while the screen cannot be seen and shown when it
/// can; the countdown is the last word and is never held or replaced by anything softer; a held warning or countdown whose
/// time has passed is dropped.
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

fn poll(held: &mut Option<BrowserReply>) -> anyhow::Result<()> {
    let hidden = presence::obstruction().is_some();
    let mut reply = ask(Ask::Poll)?;
    relaunch_all(&reply);
    // Another person's browser is theirs to restart: no notice for one this account does not run.
    if reply.view != View::None && !apps_of(&reply.apps).iter().any(|app| !own_bundles(*app).is_empty()) {
        reply.view = View::None;
    }
    if let Some(view) = next_to_show(held, reply, hidden, schedule::now_epoch() as i64) {
        show(view)?;
    }
    Ok(())
}

fn switched_on_with_an_open_cycle() -> bool {
    config::browser_relaunch_flag_path().exists() && Saved::load(&config::browser_updates_state_path()).cycle.is_some()
}

/// Starts the thread that polls the daemon every [`POLL_INTERVAL`] and shows what comes back.
pub fn spawn() {
    std::thread::spawn(|| {
        let mut held = None;
        let mut failing = false;
        loop {
            std::thread::sleep(POLL_INTERVAL);
            if !switched_on_with_an_open_cycle() {
                held = None;
                continue;
            }
            match poll(&mut held) {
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
    fn every_card_says_the_browser_closes_and_reopens_and_the_tabs_are_restored() {
        let (reminder, _) = notify_card(&reply(View::None), &Snooze::ALL);
        for card in [reminder, final_warning_card(&reply(View::None), 30), countdown_card(&reply(View::None), 5)] {
            let text = format!("{} {}", card.title, card.body.clone().unwrap_or_default());
            assert!(text.contains("Google Chrome and Microsoft Edge"), "{text}");
            let body = card.body.clone().unwrap_or_default();
            assert!(body.contains("close and reopen") && body.contains("tabs are restored"), "{text}");
            assert_eq!(card.buttons.last().unwrap().label, "Relaunch now");
            assert_eq!(card.buttons.last().unwrap().style, ButtonStyle::Primary);
        }
        assert!(TABS_NOTE.contains("tabs are restored") && TABS_NOTE.contains("close and reopen"));
    }

    #[test]
    fn the_cve_ids_are_in_the_text_and_nowhere_else() {
        let (reminder, _) = notify_card(&reply(View::None), &Snooze::ALL);
        assert_eq!(reminder.callout.unwrap().text, "CVE-2026-0001");
    }

    #[test]
    fn the_reminders_buttons_map_to_the_commands_and_the_safe_one_has_focus() {
        let (card, choices) = notify_card(&reply(View::None), &Snooze::ALL);
        let labels: Vec<&str> = card.buttons.iter().map(|b| b.label.as_str()).collect();
        assert_eq!(labels, ["Tonight", "In 1 hour", "Relaunch now"], "four pills do not fit, so 4 hours is not offered");
        assert_eq!(choices, vec![Ask::Snooze(Snooze::Tonight), Ask::Snooze(Snooze::OneHour), Ask::RelaunchNow]);
        assert_eq!(card.focused, 1, "Return snoozes");
        let (only, choices) = notify_card(&reply(View::None), &[]);
        assert_eq!((only.buttons.len(), choices), (1, vec![Ask::RelaunchNow]));
    }

    #[test]
    fn a_button_press_is_a_request_that_names_no_browser() {
        for command in [Ask::Poll, Ask::RelaunchNow, Ask::Snooze(Snooze::Tonight)] {
            let body = core::request_body(command, false);
            assert!(!body.contains("chrome") && !body.contains("edge") && !body.contains('/'), "{body}");
        }
    }

    #[test]
    fn minutes_round_up_and_read_well() {
        assert_eq!((minutes_until(100, 40), minutes_until(100, 100), minutes_until(400, 100)), (1, 0, 5));
        assert_eq!((minutes_phrase(1), minutes_phrase(5)), ("1 minute".to_string(), "5 minutes".to_string()));
    }

    #[test]
    fn a_reminder_is_held_while_the_screen_is_hidden_and_the_countdown_never_is() {
        let notify = reply(View::Notify { snoozes: vec![] });
        let mut held = None;
        assert!(next_to_show(&mut held, notify.clone(), true, 100).is_none());
        assert!(next_to_show(&mut held, reply(View::None), false, 100).is_some(), "shown when it can be seen");

        assert!(next_to_show(&mut held, reply(View::Countdown { restart_at: 500 }), true, 100).is_some(), "not held");
        let mut held = Some(reply(View::Countdown { restart_at: 500 }));
        assert!(next_to_show(&mut held, notify, false, 100).unwrap().view == View::Countdown { restart_at: 500 }, "not replaced by anything softer");
        let mut stale = Some(reply(View::FinalWarning { restart_at: 50 }));
        assert!(next_to_show(&mut stale, reply(View::None), false, 100).is_none(), "a warning whose time has passed is dropped");
    }
}
