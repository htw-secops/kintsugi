//! The tray's half of the browser relaunch prompt: what the person sees, and closing and reopening their own browser.
//! The decision and the schedule are the service's (`browser_probe::answer`, from `browser_updates`); this is the same
//! conversation as `restart_prompt`, on its own request kind ([`RequestKind::BrowserPrompt`]).
//!
//! Every 30 seconds, while an administrator has switched the feature on (`browser-relaunch-enabled`), the tray sends a
//! `poll` (saying whether the person is presenting) and gets a `BrowserReply`: nothing, the reminder, the final warning
//! or the countdown, and sometimes "relaunch these browsers now". A button press is a request of the same kind. It is **a
//! prompt, never an instruction**: it names no browser and no path, and the service honours it only while a relaunch is
//! pending. As in the restart prompt, the reminder and the final warning are held while the person is presenting; the
//! countdown never is.
//!
//! **The relaunch is done here, in the person's own session, and only to their own processes.** The service never closes
//! a window in somebody's session. A reply that lists browsers makes this process close the main windows of that
//! browser's processes **in this session** (`WM_CLOSE`, so the browser saves its session like a person closing it), wait
//! for them to exit, and start the same executable again with `--restore-last-session`, so the tabs come back. If the
//! processes are still there after [`CLOSE_WAIT`] (background mode keeps Chrome and Edge alive), the browser's own
//! `chrome://restart` / `edge://restart` is asked instead. Nothing is ever killed. A prompt is dropped when this session
//! has none of that browser running, since another person's browser is theirs to restart.

use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::mpsc::Sender;
use std::time::{Duration, Instant};

use crate::branding::Branding;
use crate::browser_probe::{exe_name, prompts_enabled, restart_url};
use crate::browser_updates::{self as core, App, BrowserReply, Command, Snooze, View};
use crate::popup::{self, Callout, Card, Tone};
use crate::queue::{self, RequestKind};
use crate::restart_prompt::{self, with_retries, CHOICE_ATTEMPTS, REMINDER_TIMEOUT_SECS, REQUEST_TIMEOUT};
use crate::{config, logging, tray_menu};

/// How often the tray asks, like the restart prompt.
const POLL_INTERVAL: Duration = Duration::from_secs(30);

/// How long the windows get to close before the browser's own restart is asked for instead.
const CLOSE_WAIT: Duration = Duration::from_secs(30);

const TITLE: &str = "Browser update";

/// Said wherever a browser is about to close: what happens to the person's tabs.
pub const TABS_NOTE: &str = "The browser will close and reopen, and your tabs are restored.";

// -------------------------------------------------------------------------------------------------
// The words
// -------------------------------------------------------------------------------------------------

fn apps_of(reply: &BrowserReply) -> Vec<App> {
    reply.apps.iter().filter_map(|word| App::parse(word)).collect()
}

/// `Google Chrome`, `Google Chrome and Microsoft Edge`.
fn apps_phrase(apps: &[App]) -> String {
    apps.iter().map(|app| app.display_name()).collect::<Vec<_>>().join(" and ")
}

fn cve_callout(reply: &BrowserReply) -> Option<Callout> {
    (!reply.cves.is_empty()).then(|| Callout { tone: Tone::Info, title: Some("Security fixes".to_string()), text: reply.cves.join(", ") })
}

/// The reminder. Built on the restart reminder's card, so the layout and the safe default focus are the same.
pub fn notify_card(reply: &BrowserReply, snoozes: &[Snooze]) -> Card {
    let apps = apps_phrase(&apps_of(reply));
    let mut card = restart_prompt::notify_card(&snoozes.iter().filter_map(|s| crate::restart_policy::Snooze::parse(s.as_str())).collect::<Vec<_>>(), None, false, None, false);
    card.eyebrow = TITLE.to_string();
    card.title = format!("Please restart {apps}");
    card.body = Some(format!("A security update for {apps} is ready, and it only protects you after the browser restarts. {TABS_NOTE} Finish anything you are typing on a web page first."));
    card.buttons[0].label = "Relaunch now".to_string();
    card.callout = cve_callout(reply);
    card.note = Some("You can choose a time that suits you. You will be reminded again.".to_string());
    card
}

/// The command a button on [`notify_card`] stands for.
pub fn notify_choice(index: usize, snoozes: &[Snooze]) -> Option<Command> {
    if index == 0 {
        Some(Command::RelaunchNow)
    } else {
        snoozes.get(index - 1).map(|choice| Command::Snooze(*choice))
    }
}

/// The final warning: the browser restarts at the deadline whatever happens. No extension for a browser.
pub fn final_warning_card(reply: &BrowserReply, minutes_left: i64) -> Card {
    let apps = apps_phrase(&apps_of(reply));
    let mut card = restart_prompt::final_warning_card(minutes_left, false, 0);
    card.eyebrow = TITLE.to_string();
    card.title = format!("{apps} will restart in {}", restart_prompt::minutes_phrase(minutes_left));
    card.body = Some(format!("This security update has waited as long as it can. {TABS_NOTE}"));
    card.callout = Some(Callout { tone: Tone::Warning, title: Some("Save your work now".to_string()), text: "Finish anything you are typing on a web page.".to_string() });
    card.buttons[0].label = "Relaunch now".to_string();
    card
}

/// The countdown: no way to put it off, and a button to get it over with.
pub fn countdown_card(reply: &BrowserReply, minutes_left: i64) -> Card {
    let apps = apps_phrase(&apps_of(reply));
    let mut card = restart_prompt::countdown_card(minutes_left);
    card.eyebrow = TITLE.to_string();
    card.title = format!("Restarting {apps} in about {}", restart_prompt::minutes_phrase(minutes_left));
    card.body = Some(TABS_NOTE.to_string());
    card.callout = Some(Callout { tone: Tone::Warning, title: Some("Save your work now".to_string()), text: "Finish anything you are typing on a web page.".to_string() });
    card.note = Some("This message returns if you close it. The browser closes and reopens when the time is up.".to_string());
    card.buttons[0].label = "Relaunch now".to_string();
    card
}

// -------------------------------------------------------------------------------------------------
// Talking to the service
// -------------------------------------------------------------------------------------------------

fn ask(command: Command, presenting: bool) -> anyhow::Result<BrowserReply> {
    let result = queue::submit(&config::queue_dir(), RequestKind::BrowserPrompt, &core::request_body(command, presenting), REQUEST_TIMEOUT)?;
    if !result.success {
        anyhow::bail!("the service could not answer the browser prompt request: {}", result.output);
    }
    if result.output.trim().is_empty() {
        return Ok(BrowserReply::default());
    }
    Ok(serde_json::from_str(&result.output)?)
}

/// Sends what the person chose, retrying, tells them what it did, and relaunches if the service says so.
fn act(command: Command) {
    match with_retries(CHOICE_ATTEMPTS, Duration::from_secs(2), || ask(command, restart_prompt::presenting_now())) {
        Ok(reply) => {
            if let Some(message) = &reply.message {
                tray_menu::notify(TITLE, message);
            }
            relaunch_in_background(&reply);
        }
        Err(err) => {
            logging::warn(&format!("could not send the browser choice to the service: {err:#}"));
            tray_menu::notify(TITLE, "Your choice could not be sent. Your browser will be asked to restart again soon.");
        }
    }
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

/// This session's processes of `app`: (pid, executable image path).
fn own_processes(app: App) -> Vec<(u32, String)> {
    use windows_sys::Win32::System::RemoteDesktop::ProcessIdToSessionId;
    use windows_sys::Win32::System::Threading::GetCurrentProcessId;

    let mut mine = 0u32;
    // SAFETY: a valid out-pointer.
    if unsafe { ProcessIdToSessionId(GetCurrentProcessId(), &mut mine) } == 0 {
        return Vec::new();
    }
    let Ok(processes) = crate::running_apps::running_processes() else { return Vec::new() };
    processes
        .into_iter()
        .filter(|(_, image)| image.rsplit('\\').next() == Some(exe_name(app)))
        .filter(|(pid, _)| {
            let mut session = u32::MAX;
            // SAFETY: a valid out-pointer.
            unsafe { ProcessIdToSessionId(*pid, &mut session) != 0 && session == mine }
        })
        .collect()
}

/// Asks every visible top-level window of these processes to close, as a click on its close box would.
fn close_windows(pids: &[u32]) {
    use windows_sys::Win32::Foundation::{BOOL, HWND, LPARAM};
    use windows_sys::Win32::UI::WindowsAndMessaging::{EnumWindows, GetWindowThreadProcessId, IsWindowVisible, PostMessageW, WM_CLOSE};

    unsafe extern "system" fn visit(hwnd: HWND, lparam: LPARAM) -> BOOL {
        // SAFETY: `lparam` is the pointer to the pid list below, which outlives the EnumWindows call.
        let pids = unsafe { &*(lparam as *const Vec<u32>) };
        let mut pid = 0u32;
        // SAFETY: a window handle EnumWindows gave us and a valid out-pointer.
        unsafe { GetWindowThreadProcessId(hwnd, &mut pid) };
        // SAFETY: as above; WM_CLOSE carries no pointers.
        if pids.contains(&pid) && unsafe { IsWindowVisible(hwnd) } != 0 {
            unsafe { PostMessageW(hwnd, WM_CLOSE, 0, 0) };
        }
        1
    }

    let pids = pids.to_vec();
    // SAFETY: `visit` only reads the list, which lives across the call.
    unsafe { EnumWindows(Some(visit), &pids as *const Vec<u32> as LPARAM) };
}

/// Whether every process has exited within `timeout`. A process that cannot be opened is gone.
fn wait_for_exit(pids: &[u32], timeout: Duration) -> bool {
    use windows_sys::Win32::Foundation::{CloseHandle, WAIT_OBJECT_0};
    use windows_sys::Win32::Storage::FileSystem::SYNCHRONIZE;
    use windows_sys::Win32::System::Threading::{OpenProcess, WaitForSingleObject};

    let deadline = Instant::now() + timeout;
    pids.iter().all(|pid| {
        // SAFETY: plain call; a null handle is checked.
        let process = unsafe { OpenProcess(SYNCHRONIZE, 0, *pid) };
        if process.is_null() {
            return true;
        }
        let left = deadline.saturating_duration_since(Instant::now()).as_millis().min(u128::from(u32::MAX - 1)) as u32;
        // SAFETY: an open process handle, closed straight after.
        let exited = unsafe { WaitForSingleObject(process, left) } == WAIT_OBJECT_0;
        unsafe { CloseHandle(process) };
        exited
    })
}

/// Closes this session's windows of `app`, waits, and starts it again with its session restored. Never kills anything.
fn relaunch(app: App) {
    let mine = own_processes(app);
    let mut exes: Vec<String> = mine.iter().map(|(_, image)| image.clone()).collect();
    exes.sort();
    exes.dedup();
    for exe in exes {
        let pids: Vec<u32> = mine.iter().filter(|(_, image)| *image == exe).map(|(pid, _)| *pid).collect();
        logging::info(&format!("browser relaunch: closing {} so it can update", app.display_name()));
        close_windows(&pids);
        let gone = wait_for_exit(&pids, CLOSE_WAIT);
        // Still there: a background process keeps the browser alive. Its own restart page is the graceful way.
        let argument = if gone { "--restore-last-session" } else { restart_url(app) };
        if !gone {
            logging::info(&format!("browser relaunch: {} did not exit, asking it to restart itself", app.display_name()));
        }
        if let Err(err) = std::process::Command::new(&exe).arg(argument).spawn() {
            logging::warn(&format!("browser relaunch: could not start {} again: {err}", app.display_name()));
        }
    }
}

// -------------------------------------------------------------------------------------------------
// Showing it
// -------------------------------------------------------------------------------------------------

/// Whether a card is on screen (or on its way) on the UI thread.
static CARD_UP: AtomicBool = AtomicBool::new(false);

fn show(reply: BrowserReply) -> anyhow::Result<()> {
    let branding = Branding::current();
    let now = restart_prompt::now_epoch();
    match reply.view.clone() {
        View::None => {}
        View::Notify { snoozes } => {
            let snoozes: Vec<Snooze> = snoozes.iter().filter_map(|word| Snooze::parse(word)).collect();
            logging::info("showing the browser relaunch reminder");
            if let Some(command) = popup::run_modal(notify_card(&reply, &snoozes), REMINDER_TIMEOUT_SECS, &branding)?.and_then(|index| notify_choice(index, &snoozes)) {
                act(command);
            }
        }
        View::FinalWarning { restart_at } if restart_at > now => {
            logging::info("showing the final browser relaunch warning");
            let card = final_warning_card(&reply, restart_prompt::minutes_until(restart_at, now));
            if popup::run_modal(card, (restart_at - now) as u64, &branding)?.is_some() {
                act(Command::RelaunchNow);
            }
        }
        View::FinalWarning { .. } => {}
        View::Countdown { restart_at } => {
            logging::info("showing the browser relaunch countdown");
            while restart_prompt::now_epoch() < restart_at {
                let now = restart_prompt::now_epoch();
                if popup::run_modal(countdown_card(&reply, restart_prompt::minutes_until(restart_at, now)), (restart_at - now) as u64, &branding)?.is_some() {
                    act(Command::RelaunchNow);
                    break;
                }
            }
        }
    }
    Ok(())
}

/// Decides what to show now: the reminder and the final warning are held while the person is presenting and shown when
/// that ends; the countdown is the last word and is never held or replaced by anything softer; a held warning or
/// countdown whose time has passed is dropped.
fn next_to_show(held: &mut Option<BrowserReply>, incoming: BrowserReply, presenting: bool, now: i64) -> Option<BrowserReply> {
    if incoming.view != View::None && !matches!(held.as_ref().map(|h| &h.view), Some(View::Countdown { .. })) {
        *held = Some(incoming);
    }
    if matches!(held.as_ref().map(|h| &h.view), Some(View::FinalWarning { restart_at } | View::Countdown { restart_at }) if *restart_at <= now) {
        *held = None;
    }
    match held.as_ref().map(|h| &h.view) {
        Some(View::Countdown { .. }) => held.take(),
        Some(_) if !presenting => held.take(),
        _ => None,
    }
}

fn poll(held: &mut Option<BrowserReply>, to_ui: &Sender<BrowserReply>) -> anyhow::Result<()> {
    let presenting = restart_prompt::presenting_now();
    let mut reply = ask(Command::Poll, presenting)?;
    relaunch_in_background(&reply);
    // Another person's browser is theirs to restart: no prompt for one this session does not run.
    if reply.view != View::None && !apps_of(&reply).iter().any(|app| !own_processes(*app).is_empty()) {
        reply.view = View::None;
    }
    if let Some(view) = next_to_show(held, reply, presenting, restart_prompt::now_epoch()) {
        if CARD_UP.swap(true, Ordering::SeqCst) {
            *held = Some(view);
        } else if to_ui.send(view).is_err() {
            CARD_UP.store(false, Ordering::SeqCst);
        }
    }
    Ok(())
}

/// Starts the tray's two threads: one that polls the service every [`POLL_INTERVAL`], and one that owns the popup windows.
/// Polls only while `browser-relaunch-enabled` exists, which saves a request every 30 seconds on every other PC.
pub fn spawn_ui() {
    let (to_ui, from_poll) = std::sync::mpsc::channel::<BrowserReply>();
    std::thread::spawn(move || {
        popup::enable_dpi_awareness();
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
        loop {
            std::thread::sleep(POLL_INTERVAL);
            if !prompts_enabled() {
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
    fn every_card_says_the_browser_closes_and_reopens_and_the_tabs_are_restored() {
        let snoozes = [Snooze::OneHour, Snooze::FourHours, Snooze::Tonight];
        let cards = [notify_card(&reply(View::None), &snoozes), final_warning_card(&reply(View::None), 30), countdown_card(&reply(View::None), 5)];
        for card in cards {
            let text = format!("{} {}", card.title, card.body.clone().unwrap_or_default());
            assert!(text.contains("Google Chrome and Microsoft Edge"), "{text}");
            if card.title.starts_with("Restarting") || card.title.contains("will restart") || card.title.starts_with("Please") {
                assert!(card.body.clone().unwrap_or_default().contains("close and reopen"), "{text}");
                assert!(card.body.clone().unwrap_or_default().contains("tabs are restored"), "{text}");
            }
            assert_eq!(card.buttons[0].label, "Relaunch now");
        }
        assert!(TABS_NOTE.contains("tabs are restored") && TABS_NOTE.contains("close and reopen"));
        let reminder = notify_card(&reply(View::None), &snoozes);
        assert_eq!(reminder.callout.unwrap().text, "CVE-2026-0001", "the CVE ids are in the text and nowhere else");
        assert_eq!(reminder.buttons.len(), 4);
    }

    #[test]
    fn the_buttons_map_to_the_commands() {
        let snoozes = [Snooze::OneHour, Snooze::Tonight];
        assert_eq!(notify_choice(0, &snoozes), Some(Command::RelaunchNow));
        assert_eq!(notify_choice(2, &snoozes), Some(Command::Snooze(Snooze::Tonight)));
        assert_eq!(notify_choice(3, &snoozes), None);
    }

    #[test]
    fn a_reminder_is_held_while_presenting_and_the_countdown_never_is() {
        let notify = reply(View::Notify { snoozes: vec![] });
        let mut held = None;
        assert!(next_to_show(&mut held, notify.clone(), true, 100).is_none());
        assert!(next_to_show(&mut held, reply(View::None), false, 100).is_some(), "shown when the presenting ends");

        let countdown = reply(View::Countdown { restart_at: 500 });
        assert!(next_to_show(&mut held, countdown, true, 100).is_some(), "not held");
        let mut held = Some(reply(View::Countdown { restart_at: 500 }));
        assert!(next_to_show(&mut held, notify, false, 100).unwrap().view == View::Countdown { restart_at: 500 }, "not replaced by anything softer");
        let mut stale = Some(reply(View::FinalWarning { restart_at: 50 }));
        assert!(next_to_show(&mut stale, reply(View::None), false, 100).is_none(), "a warning whose time has passed is dropped");
    }
}
