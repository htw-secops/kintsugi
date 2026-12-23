//! What the person sees and answers when a restart is needed, and how the tray and the service talk about it.
//!
//! The decision is the service's ([`crate::restart_watch`], from [`crate::restart_policy`]); this module is the tray's
//! half and the words they share. Once every [`POLL_INTERVAL`] the tray sends a [`crate::queue::RequestKind::RestartPrompt`]
//! "poll" (saying whether the person is presenting, which only their own session can tell) and gets back a
//! [`PromptView`]: nothing, the reminder, the final warning, or the countdown. A button press is a request of the same
//! kind. The request is **a prompt, never an instruction**: the service honours a choice only while a restart is actually
//! pending, a snooze never moves the deadline, and "Restart now" still goes through the restart safeguards.
//!
//! Switched off unless `restart-prompts-enabled` exists in the agent's state directory (see
//! [`crate::restart_watch::prompts_enabled`]), so nothing here reaches a host by surprise.
//!
//! A countdown window cannot be dismissed: closing it brings it straight back. It does not tick live, because the
//! window is a fixed card; it says when the restart will happen, and Windows' own countdown takes over when the restart
//! starts.

use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::mpsc::Sender;
use std::time::Duration;

use serde::{Deserialize, Serialize};

use crate::branding::Branding;
use crate::popup::{self, Button, ButtonStyle, Callout, Card, Tone, NO_FOCUS};
use crate::queue::{self, RequestKind};
use crate::restart_policy::{Action, RestartPolicy, RestartState, Snooze};
use crate::{config, logging, tray_menu};

/// How often the tray asks. A prompt is raised at most once per reminder period by the service, so this only has to be
/// short enough for the final warning and countdown to appear on time.
pub const POLL_INTERVAL: Duration = Duration::from_secs(30);

const EYEBROW: &str = "Software updates";

/// The one thing said in the final warning and the countdown that people running development tools must not miss.
pub const CLOSES_LONG_RUNNING: &str = "WSL, Docker and virtual machines will close.";

/// Which notice's card was answered. One OK is not every notice's: the Downloads warning's answer starts the hour before a
/// person's Downloads is emptied (`disk_cleanup::note_answered`), so no other card may stand in for it (IP-1333 review).
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "kebab-case")]
pub enum NoticeKind {
    /// "Your Downloads folder will be emptied" (`disk_cleanup`).
    Downloads,
    /// "Plug in your laptop" (`battery_notice`).
    PlugIn,
}

impl NoticeKind {
    fn word(self) -> &'static str {
        match self {
            NoticeKind::Downloads => "downloads",
            NoticeKind::PlugIn => "plug-in",
        }
    }

    fn parse(word: &str) -> Option<Self> {
        [NoticeKind::Downloads, NoticeKind::PlugIn].into_iter().find(|kind| kind.word() == word)
    }
}

/// What the person asked for.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Command {
    /// "Is there anything to show me?"
    Poll,
    RestartNow,
    Snooze(Snooze),
    /// "I'm busy": the once-per-cycle extension.
    Busy,
    /// The person answered a notice's card. Only the Downloads warning's starts the disk clean-up's hour
    /// (`disk_cleanup::note_answered`). `None` is the bare word of a tray from before kinds existed, which only ever drew
    /// that warning's card, and of a tray that was sent a notice with no kind by a service of that age (which reads the bare
    /// word and not the kind's).
    NoticeAnswered(Option<NoticeKind>),
}

impl Command {
    fn word(self) -> String {
        match self {
            Command::Poll => "poll".to_string(),
            Command::RestartNow => "restart-now".to_string(),
            Command::Snooze(choice) => format!("snooze-{}", choice.as_str()),
            Command::Busy => "busy".to_string(),
            Command::NoticeAnswered(None) => "notice-answered".to_string(),
            Command::NoticeAnswered(Some(kind)) => format!("notice-answered:{}", kind.word()),
        }
    }
}

/// The body of a prompt request: `"<command>"` or `"<command> presenting"`. Nothing else is read.
pub fn request_body(command: Command, presenting: bool) -> String {
    if presenting {
        format!("{} presenting", command.word())
    } else {
        command.word()
    }
}

/// The inverse of [`request_body`]. Anything that is not exactly one of the words is `None`, which the service answers
/// with nothing.
pub fn parse_request(body: &str) -> Option<(Command, bool)> {
    let mut words = body.split_whitespace();
    let command = match words.next()? {
        "poll" => Command::Poll,
        "restart-now" => Command::RestartNow,
        "busy" => Command::Busy,
        // Bare: a tray still running the build before kinds, whose only card was the Downloads warning's.
        "notice-answered" => Command::NoticeAnswered(None),
        other if other.starts_with("notice-answered:") => Command::NoticeAnswered(Some(NoticeKind::parse(&other["notice-answered:".len()..])?)),
        other => Command::Snooze(Snooze::parse(other.strip_prefix("snooze-")?)?),
    };
    let presenting = match words.next() {
        None => false,
        Some("presenting") => true,
        Some(_) => return None,
    };
    words.next().is_none().then_some((command, presenting))
}

/// What the tray should show now.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(tag = "view", rename_all = "snake_case")]
pub enum PromptView {
    None,
    /// The reminder, with the snooze choices the policy offers (`"1h"`, `"4h"`, `"tonight"`). For an advance-notice host
    /// `restart_at` is when the restart will happen, and `heads_up` marks the one early notice. `up_days` is set when the
    /// restart is needed only because the host has been up that many days (the policy's `maxUptimeDays`), not for updates.
    Notify {
        snoozes: Vec<String>,
        #[serde(default)]
        restart_at: Option<i64>,
        #[serde(default)]
        heads_up: bool,
        #[serde(default, skip_serializing_if = "Option::is_none")]
        up_days: Option<u32>,
        /// The PC is a week or more out of date: the reminder says so and gives the restart time, with no snooze choices.
        #[serde(default, skip_serializing_if = "std::ops::Not::not")]
        urgent: bool,
    },
    FinalWarning {
        restart_at: i64,
        can_extend: bool,
        /// The policy's "I'm busy" extension, for the button's label.
        #[serde(default = "default_extension_hours")]
        extension_hours: u32,
    },
    Countdown { restart_at: i64 },
}

fn default_extension_hours() -> u32 {
    24
}

/// What the service answers: what to show, and a sentence for the person about what their choice did.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct Reply {
    pub view: PromptView,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub message: Option<String>,
    /// A one-off notice that has nothing to do with restarting for updates, carried on this poll because it is the tray's
    /// one regular conversation with the service: "a memory test will run at the next restart" as a balloon
    /// (`hardware_check::take_notice`), and "your Downloads will be emptied in the next hour" as a card
    /// (`disk_cleanup::take_notice`). Answered whether or not the restart prompts are on.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub notice: Option<Notice>,
    /// Kintsugi is installing Windows updates, which a shutdown would cancel (`restart_watch::installing_windows`), so the
    /// tray holds a shutdown on Windows' own warning meanwhile (`tray_menu::set_installing`). Answered whether or not the
    /// restart prompts are on, like `notice`; an older service never sends it, which reads as not installing.
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    pub installing: bool,
    /// The install the update card tells people about (`update_notice::notice`, IP-1278): "Updating Windows, don't restart",
    /// then how it ended. Answered whether or not the restart prompts are on, like `installing`; an older service sends none,
    /// which reads as no card.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub update: Option<crate::update_notice::Notice>,
}

/// A balloon's title and text.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct Notice {
    pub title: String,
    pub text: String,
    /// Set for a notice the person must not miss: shown as a popup card like the restart prompts instead of the balloon.
    /// An older tray ignores it and shows the balloon, so the notice still arrives.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub popup: Option<NoticePopup>,
    /// Which card this is, so the tray says which one was answered ([`Command::NoticeAnswered`]). A service from before
    /// kinds sends none; the tray then reports the bare answer, which counts as the Downloads warning's.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub kind: Option<NoticeKind>,
}

/// What a notice's card says beyond its title ([`notice_card`]).
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct NoticePopup {
    pub eyebrow: String,
    pub body: String,
    pub warning_title: String,
    /// What the person should do, in the card's warning panel.
    pub warning: String,
    /// Adds an "Open Downloads" button, which opens the person's own Downloads folder ([`open_downloads`]). An older tray
    /// ignores it and shows the card with OK alone.
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    pub open_downloads: bool,
}

/// How long a notice's card stays up unanswered: as long as the disk clean-up waits for the answer before it gives up
/// and runs with the days rule alone, so somebody away from their desk still finds it if they come back in time.
const NOTICE_POPUP_TIMEOUT_SECS: u64 = crate::disk_cleanup::WARNING_LEAD_SECS;

/// The button on a notice's card that opens Downloads, when [`NoticePopup::open_downloads`] puts it there.
pub const OPEN_DOWNLOADS_BUTTON: usize = 0;

/// A notice as a card: its title, the body, the warning panel, and OK, after "Open Downloads" when it has one. Laid out
/// like the restart prompts, the action filled on the left. No button has the focus: answering is what tells the service
/// the person read it, so a Return or Space typed as the card takes the foreground must not answer it for them.
pub fn notice_card(title: &str, popup: &NoticePopup) -> Card {
    let ok = Button { label: "OK".to_string(), style: ButtonStyle::Primary };
    let buttons = if popup.open_downloads {
        vec![Button { label: "Open Downloads".to_string(), style: ButtonStyle::Primary }, Button { style: ButtonStyle::Neutral, ..ok }]
    } else {
        vec![ok]
    };
    Card {
        eyebrow: popup.eyebrow.clone(),
        title: title.to_string(),
        body: Some(popup.body.clone()),
        rows: Vec::new(),
        more: 0,
        callout: Some(Callout { tone: Tone::Warning, title: Some(popup.warning_title.clone()), text: popup.warning.clone() }),
        progress: None,
        note: None,
        footer_note: None,
        buttons,
        focused: NO_FOCUS,
    }
}

/// `explorer.exe <profile>\Downloads`, from the Windows folder by full path: the folder the disk clean-up empties, which is
/// the profile's own `Downloads` rather than wherever the person may have moved theirs to.
fn open_downloads_command(system_root: &str, profile: &std::ffi::OsStr) -> (std::path::PathBuf, std::path::PathBuf) {
    (std::path::Path::new(system_root).join("explorer.exe"), std::path::Path::new(profile).join("Downloads"))
}

/// Opens this person's Downloads folder in File Explorer. The tray runs as them, so `USERPROFILE` is their profile.
fn open_downloads() {
    let Some(profile) = std::env::var_os("USERPROFILE") else {
        return logging::warn("could not open Downloads: USERPROFILE is not set");
    };
    let system_root = std::env::var("SystemRoot").unwrap_or_else(|_| r"C:\Windows".to_string());
    let (explorer, folder) = open_downloads_command(&system_root, &profile);
    if let Err(err) = std::process::Command::new(explorer).arg(&folder).spawn() {
        logging::warn(&format!("could not open {}: {err}", folder.display()));
    }
}

/// What the tray reports when the card of a notice of this kind is answered. No kind (a service from before them) sends the
/// bare word, the only one that service reads.
fn answered_command(kind: Option<NoticeKind>) -> Command {
    Command::NoticeAnswered(kind)
}

/// Shows a notice: its card on a thread of its own, so it is never queued behind a restart prompt the person has not
/// answered and is never held while they present, or else the balloon. A button pressed tells the service the person
/// read it ([`Command::NoticeAnswered`]); a timeout or the close box tells it nothing. A card that cannot be drawn falls
/// back to the balloon, which answers nothing either.
fn show_notice(notice: Notice) {
    let Some(popup) = notice.popup.clone() else {
        tray_menu::notify(&notice.title, &notice.text);
        return;
    };
    std::thread::spawn(move || {
        popup::enable_dpi_awareness();
        let answered = answered_command(notice.kind);
        match popup::run_modal(notice_card(&notice.title, &popup), NOTICE_POPUP_TIMEOUT_SECS, &Branding::current()) {
            Ok(Some(button)) => {
                if let Err(err) = with_retries(CHOICE_ATTEMPTS, Duration::from_secs(2), || ask(answered, presenting_now())) {
                    logging::warn(&format!("could not tell the service the notice was answered: {err:#}"));
                }
                if button == OPEN_DOWNLOADS_BUTTON && popup.open_downloads {
                    open_downloads();
                }
            }
            Ok(None) => logging::info("the notice's card closed unanswered"),
            Err(err) => {
                logging::warn(&format!("could not show the notice as a card, showing it as a balloon: {err:#}"));
                tray_menu::notify(&notice.title, &notice.text);
            }
        }
    });
}

/// The screen an engine decision calls for. The quiet and forced restarts are not screens at all.
pub fn view_for(action: &Action, policy: &RestartPolicy, state: &RestartState, now: i64) -> PromptView {
    match action {
        Action::Notify | Action::HeadsUp => {
            let urgent = policy.urgent_active(state);
            PromptView::Notify {
                // No snooze on the urgent schedule; it names the time instead, like an advance-notice host's.
                snoozes: if urgent { Vec::new() } else { policy.snooze_options.iter().map(|s| s.as_str().to_string()).collect() },
                restart_at: (policy.shows_restart_time() || urgent).then(|| policy.restart_time(state)),
                heads_up: *action == Action::HeadsUp,
                up_days: None,
                urgent,
            }
        }
        Action::FinalWarning { restart_at } => PromptView::FinalWarning {
            restart_at: *restart_at,
            can_extend: policy.busy_extension_hours > 0 && !policy.urgent_active(state) && !state.extension_used && now < policy.deadline(state),
            extension_hours: policy.busy_extension_hours,
        },
        Action::Countdown { restart_at } => PromptView::Countdown { restart_at: *restart_at },
        Action::Nothing | Action::RestartQuietly | Action::ForceRestart => PromptView::None,
    }
}

impl PromptView {
    /// The same view, with a reminder saying the restart is for `up_days` days without one rather than for updates.
    pub fn up_for(self, up_days: Option<u32>) -> PromptView {
        match self {
            PromptView::Notify { snoozes, restart_at, heads_up, urgent, .. } => PromptView::Notify { snoozes, restart_at, heads_up, up_days, urgent },
            other => other,
        }
    }
}

/// Whole minutes until `restart_at`, rounded up and never below one: "in 0 minutes" is not a thing to say.
pub fn minutes_until(restart_at: i64, now: i64) -> i64 {
    ((restart_at - now + 59) / 60).max(1)
}

pub fn minutes_phrase(minutes: i64) -> String {
    format!("{minutes} minute{}", if minutes == 1 { "" } else { "s" })
}

/// The reminder. Restart now is first and filled, but the keyboard focus is on the first snooze: Return should postpone,
/// not close somebody's work. `restart_time` is the exact time, already in words, for a host that is told it
/// ("Fri 5 Dec at 14:35"); `heads_up` is the one early notice, which leads with it. `up_days` says the restart is for that
/// many days without one, not for updates, which would be untrue then.
pub fn notify_card(snoozes: &[Snooze], restart_time: Option<&str>, heads_up: bool, up_days: Option<u32>, urgent: bool) -> Card {
    let mut buttons = vec![Button { label: "Restart now".to_string(), style: ButtonStyle::Primary }];
    buttons.extend(snoozes.iter().map(|choice| Button {
        label: match choice {
            Snooze::OneHour => "In 1 hour",
            Snooze::FourHours => "In 4 hours",
            Snooze::Tonight => "Tonight",
        }
        .to_string(),
        style: ButtonStyle::Neutral,
    }));
    let (title, body, note) = match restart_time {
        // A week or more behind on updates: say why, and when. No snooze is offered, so only Restart now is a choice.
        Some(time) if urgent => (
            format!("Your computer will restart on {time}"),
            format!("This PC is more than a week behind on updates. It will restart on {time}, whether or not you restart it yourself. Please save your work."),
            "You will be warned again shortly before.".to_string(),
        ),
        Some(time) => (
            if heads_up { format!("Heads-up: restart on {time}") } else { format!("Your computer will restart on {time}") },
            match up_days {
                Some(days) => format!("This computer has not restarted in {days} days, so it will restart on {time}, whether or not you restart it yourself. If you are deploying software or running a long job, plan around that time, or restart when it suits you before then."),
                None => format!("Security updates are installed, and this computer will restart on {time} to finish them, whether or not you restart it yourself. If you are deploying software or running a long job, plan around that time, or restart when it suits you before then."),
            },
            "You will be reminded as the time gets closer, and warned again shortly before.".to_string(),
        ),
        None => (
            "Please restart your computer".to_string(),
            match up_days {
                Some(days) => format!("This computer has not restarted in {days} days. Updates and fixes only take effect after a restart. Save your work, then restart, or choose a time that suits you."),
                None => "Security updates are installed, but they only protect this computer after a restart. Save your work, then restart, or choose a time that suits you.".to_string(),
            },
            "Restarting when you are away, overnight, is quietest. You will be reminded again.".to_string(),
        ),
    };
    Card {
        eyebrow: EYEBROW.to_string(),
        title,
        body: Some(body),
        rows: Vec::new(),
        more: 0,
        callout: None,
        progress: None,
        note: Some(note),
        footer_note: None,
        focused: if buttons.len() > 1 { 1 } else { 0 },
        buttons,
    }
}

/// The command a button on [`notify_card`] stands for.
pub fn notify_choice(index: usize, snoozes: &[Snooze]) -> Option<Command> {
    if index == 0 {
        Some(Command::RestartNow)
    } else {
        snoozes.get(index - 1).map(|choice| Command::Snooze(*choice))
    }
}

/// The final warning: a restart is coming at the deadline, whatever happens, and what it will close.
pub fn final_warning_card(minutes_left: i64, can_extend: bool, extension_hours: u32) -> Card {
    let mut buttons = vec![Button { label: "Restart now".to_string(), style: ButtonStyle::Primary }];
    if can_extend {
        buttons.push(Button { label: format!("I'm busy: {extension_hours} hours"), style: ButtonStyle::Neutral });
    }
    Card {
        eyebrow: EYEBROW.to_string(),
        title: format!("Your computer will restart in {}", minutes_phrase(minutes_left)),
        body: Some("This restart has waited as long as it can.".to_string()),
        rows: Vec::new(),
        more: 0,
        callout: Some(Callout { tone: Tone::Warning, title: Some("Save your work now".to_string()), text: CLOSES_LONG_RUNNING.to_string() }),
        progress: None,
        note: can_extend.then(|| format!("If this is a bad time you can ask for {extension_hours} more hours, once.")),
        footer_note: None,
        // Never "Restart now": Return on a warning nobody has read must not close their work. The extension, when
        // it is offered, is the safe button; with none, nothing is focused.
        focused: if can_extend { 1 } else { NO_FOCUS },
        buttons,
    }
}

/// The command a button on [`final_warning_card`] stands for.
pub fn final_warning_choice(index: usize) -> Command {
    if index == 0 {
        Command::RestartNow
    } else {
        Command::Busy
    }
}

/// The countdown: no way to put it off, and a button to get it over with. Closing the window only brings it back.
pub fn countdown_card(minutes_left: i64) -> Card {
    Card {
        eyebrow: EYEBROW.to_string(),
        title: format!("Restarting in about {}", minutes_phrase(minutes_left)),
        body: None,
        rows: Vec::new(),
        more: 0,
        callout: Some(Callout { tone: Tone::Warning, title: Some("Save your work now".to_string()), text: CLOSES_LONG_RUNNING.to_string() }),
        progress: None,
        note: Some("This message returns if you close it. Your computer restarts when the time is up.".to_string()),
        footer_note: None,
        buttons: vec![Button { label: "Restart now".to_string(), style: ButtonStyle::Primary }],
        // Its one button restarts at once, so it is not the default either.
        focused: NO_FOCUS,
    }
}

/// "Fri 5 Dec at 14:35" for `epoch` (Unix seconds) shifted by `offset_seconds` from UTC. Pure, so the wording is tested.
pub fn format_with_offset(epoch: i64, offset_seconds: i64) -> String {
    let format = time::macros::format_description!("[weekday repr:short] [day padding:none] [month repr:short] at [hour]:[minute]");
    time::OffsetDateTime::from_unix_timestamp(epoch + offset_seconds)
        .ok()
        .and_then(|moment| moment.format(&format).ok())
        .unwrap_or_else(|| "the time shown by Windows".to_string())
}

/// How far the device's own clock is from UTC right now, read from Windows' local time and rounded to a quarter of an
/// hour (the zones that exist), so a second of skew between the two reads cannot show. A change of clocks between now and
/// a restart days away is not foreseen: the time is the device's, as it reads today.
fn local_offset_seconds() -> i64 {
    use windows_sys::Win32::Foundation::SYSTEMTIME;
    use windows_sys::Win32::System::SystemInformation::GetLocalTime;

    // SAFETY: an all-zero SYSTEMTIME is a valid value, and the call fills it in.
    let mut local: SYSTEMTIME = unsafe { std::mem::zeroed() };
    unsafe { GetLocalTime(&mut local) };
    let naive = time::Date::from_calendar_date(i32::from(local.wYear), time::Month::try_from(local.wMonth as u8).unwrap_or(time::Month::January), local.wDay as u8)
        .ok()
        .and_then(|date| time::Time::from_hms(local.wHour as u8, local.wMinute as u8, local.wSecond as u8).ok().map(|clock| date.with_time(clock).assume_utc().unix_timestamp()));
    match naive {
        Some(naive) => ((naive - now_epoch() + 450).div_euclid(900)) * 900,
        None => 0,
    }
}

/// `epoch` as the device's own clock will read it: "Fri 5 Dec at 14:35".
pub fn format_local(epoch: i64) -> String {
    format_with_offset(epoch, local_offset_seconds())
}

/// `SHQueryUserNotificationState` values that mean the person is presenting or has something full-screen:
/// `QUNS_BUSY` (a full-screen app), `QUNS_RUNNING_D3D_FULL_SCREEN` and `QUNS_PRESENTATION_MODE`.
pub fn is_presenting(notification_state: i32) -> bool {
    matches!(notification_state, 2..=4)
}

/// Whether the person in this session is presenting or has a full-screen app. Only their own session can say, which is
/// why it rides in the tray's poll. An unreadable answer is "not presenting".
pub fn presenting_now() -> bool {
    use windows_sys::Win32::UI::Shell::SHQueryUserNotificationState;

    let mut state: i32 = 0;
    // SAFETY: documented call writing one enum value to the pointer it is given.
    let hresult = unsafe { SHQueryUserNotificationState(&mut state) };
    hresult >= 0 && is_presenting(state)
}

/// How long the tray waits for the service to answer one prompt request. The service answers these on a thread of its
/// own (`restart_watch::spawn_worker`), so a normal answer takes seconds.
pub(crate) const REQUEST_TIMEOUT: Duration = Duration::from_secs(30);

/// How many times a choice is sent before the person is told it did not get through.
pub(crate) const CHOICE_ATTEMPTS: u32 = 3;

/// How long a reminder stays up unanswered. The service sends it once and asks again after its own reminder period.
pub(crate) const REMINDER_TIMEOUT_SECS: u64 = 10 * 60;

/// Whether a card is on screen (or on its way to it) on the UI thread. The poll thread keeps polling meanwhile, so
/// "presenting" is still reported, and keeps what it collected until the card is gone.
static CARD_UP: AtomicBool = AtomicBool::new(false);

pub(crate) fn now_epoch() -> i64 {
    std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH).map(|d| d.as_secs() as i64).unwrap_or(0)
}

/// Sends one request and reads the service's JSON answer.
fn ask(command: Command, presenting: bool) -> anyhow::Result<Reply> {
    let result = queue::submit(&config::queue_dir(), RequestKind::RestartPrompt, &request_body(command, presenting), REQUEST_TIMEOUT)?;
    if !result.success {
        anyhow::bail!("the service could not answer the restart prompt request: {}", result.output);
    }
    if result.output.trim().is_empty() {
        return Ok(Reply { view: PromptView::None, message: None, notice: None, installing: false, update: None });
    }
    Ok(serde_json::from_str(&result.output)?)
}

/// Runs `attempt` up to `attempts` times, pausing between tries, and answers the first success or the last error.
pub(crate) fn with_retries<T>(attempts: u32, pause: Duration, mut attempt: impl FnMut() -> anyhow::Result<T>) -> anyhow::Result<T> {
    let mut last = None;
    for tried in 0..attempts.max(1) {
        if tried > 0 {
            std::thread::sleep(pause);
        }
        match attempt() {
            Ok(value) => return Ok(value),
            Err(err) => last = Some(err),
        }
    }
    Err(last.expect("at least one attempt ran"))
}

/// What the person is told when a choice could not be delivered.
const NOT_DELIVERED: &str = "Your choice could not be sent. The restart will still happen on time; to restart now, use the Start menu.";

/// Sends what the person chose, retrying, and tells them on the tray icon what it did, or that it did not get through.
fn act(command: Command) {
    match with_retries(CHOICE_ATTEMPTS, Duration::from_secs(2), || ask(command, presenting_now())) {
        Ok(Reply { message: Some(message), .. }) => tray_menu::notify("Restart needed", &message),
        Ok(_) => {}
        Err(err) => {
            logging::warn(&format!("could not send the restart choice to the service: {err:#}"));
            tray_menu::notify("Restart needed", NOT_DELIVERED);
        }
    }
}

/// Shows what the service asked for, and sends what the person chose. A countdown that is closed comes straight back.
fn show(view: PromptView) -> anyhow::Result<()> {
    let branding = Branding::current();
    match view {
        PromptView::None => {}
        PromptView::Notify { snoozes, restart_at, heads_up, up_days, urgent } => {
            let snoozes: Vec<Snooze> = snoozes.iter().filter_map(|word| Snooze::parse(word)).collect();
            logging::info(if heads_up { "showing the restart heads-up" } else { "showing the restart reminder" });
            let time = restart_at.map(format_local);
            let card = notify_card(&snoozes, time.as_deref(), heads_up, up_days, urgent);
            if let Some(command) = popup::run_modal(card, REMINDER_TIMEOUT_SECS, &branding)?.and_then(|index| notify_choice(index, &snoozes)) {
                act(command);
            }
        }
        PromptView::FinalWarning { restart_at, can_extend, extension_hours } => {
            let now = now_epoch();
            if restart_at <= now {
                return Ok(());
            }
            logging::info("showing the final restart warning");
            let card = final_warning_card(minutes_until(restart_at, now), can_extend, extension_hours);
            if let Some(index) = popup::run_modal(card, (restart_at - now) as u64, &branding)? {
                act(final_warning_choice(index));
            }
        }
        PromptView::Countdown { restart_at } => {
            logging::info("showing the restart countdown");
            while now_epoch() < restart_at {
                let now = now_epoch();
                if popup::run_modal(countdown_card(minutes_until(restart_at, now)), (restart_at - now) as u64, &branding)?.is_some() {
                    act(Command::RestartNow);
                    break;
                }
            }
        }
    }
    Ok(())
}

/// Decides what to show now, from what the service just sent and what is still being held from before. The reminder
/// and the final warning are held while the person is presenting or has a full-screen app, and shown when that ends;
/// the countdown is the last word and is never held. A held warning or countdown whose time has passed is dropped.
pub(crate) fn next_to_show(held: &mut Option<PromptView>, incoming: PromptView, presenting: bool, now: i64) -> Option<PromptView> {
    match incoming {
        PromptView::None => {}
        // A countdown is not replaced by anything softer.
        other if !matches!(held, Some(PromptView::Countdown { .. })) => *held = Some(other),
        _ => {}
    }
    if matches!(held, Some(PromptView::FinalWarning { restart_at, .. } | PromptView::Countdown { restart_at }) if *restart_at <= now) {
        *held = None;
    }
    match held {
        Some(PromptView::Countdown { .. }) => held.take(),
        Some(_) if !presenting => held.take(),
        _ => None,
    }
}

/// One poll. Runs on the poll thread, which never shows a card: it hands one to the UI thread and goes on polling, so
/// "presenting" is reported while a card is up.
fn poll(held: &mut Option<PromptView>, to_ui: &Sender<PromptView>) -> anyhow::Result<()> {
    let presenting = presenting_now();
    let mut reply = ask(Command::Poll, presenting)?;
    tray_menu::set_installing(reply.installing);
    tray_menu::set_update_notice(reply.update.take(), presenting);
    if let Some(notice) = reply.notice.take() {
        logging::info(&format!("showing a notice from the service: {}", notice.title));
        show_notice(notice);
    }
    if let Some(view) = next_to_show(held, reply.view, presenting, now_epoch()) {
        if CARD_UP.swap(true, Ordering::SeqCst) {
            // A card is up already: keep this one for when it is gone.
            *held = Some(view);
        } else if to_ui.send(view).is_err() {
            CARD_UP.store(false, Ordering::SeqCst);
        }
    }
    Ok(())
}

/// Starts the tray's two threads: one that polls the service every [`POLL_INTERVAL`], and one that owns the popup
/// windows (a prompt stands on screen until it is answered, and per-thread DPI awareness is set on the thread that
/// creates windows like every other). Does nothing visible unless the service has the prompts switched on.
pub fn spawn_ui() {
    let (to_ui, from_poll) = std::sync::mpsc::channel::<PromptView>();
    std::thread::spawn(move || {
        popup::enable_dpi_awareness();
        for view in from_poll {
            if let Err(err) = show(view) {
                logging::warn(&format!("could not show the restart prompt: {err:#}"));
            }
            CARD_UP.store(false, Ordering::SeqCst);
        }
    });
    std::thread::spawn(move || {
        let mut held = None;
        let mut failing = false;
        loop {
            std::thread::sleep(POLL_INTERVAL);
            match poll(&mut held, &to_ui) {
                Ok(()) => failing = false,
                Err(err) => {
                    // Nothing says an install is still running, so a stopped service leaves no shutdown warning behind.
                    tray_menu::set_installing(false);
                    // And no update card either: nothing says the install is still running.
                    tray_menu::set_update_notice(None, false);
                    // Once per outage: a stopped service would otherwise fill the log every 30 seconds.
                    if !failing {
                        failing = true;
                        logging::warn(&format!("the restart prompt poll failed: {err:#}"));
                    }
                }
            }
        }
    });
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::restart_policy::RestartPolicy;

    fn popup(open_downloads: bool) -> NoticePopup {
        NoticePopup { eyebrow: "E".to_string(), body: "B".to_string(), warning_title: "W".to_string(), warning: "w".to_string(), open_downloads }
    }

    #[test]
    fn a_notice_card_has_ok_alone_unless_it_opens_downloads() {
        let plain = notice_card("T", &popup(false));
        assert_eq!(plain.buttons, [Button { label: "OK".to_string(), style: ButtonStyle::Primary }]);
        assert_eq!(plain.focused, NO_FOCUS);
        let card = notice_card("T", &popup(true));
        assert_eq!(card.buttons.iter().map(|b| (b.label.as_str(), b.style)).collect::<Vec<_>>(), [("Open Downloads", ButtonStyle::Primary), ("OK", ButtonStyle::Neutral)]);
        assert_eq!((card.buttons[OPEN_DOWNLOADS_BUTTON].label.as_str(), card.focused), ("Open Downloads", NO_FOCUS));
        // A popup from before the button reads as one without it.
        let older: NoticePopup = serde_json::from_str(r#"{"eyebrow":"E","body":"B","warning_title":"W","warning":"w"}"#).unwrap();
        assert!(!older.open_downloads);
    }

    #[test]
    fn open_downloads_opens_the_profiles_own_downloads_in_explorer_by_full_path() {
        let (program, folder) = open_downloads_command(r"C:\Windows", std::ffi::OsStr::new(r"C:\Users\pat"));
        assert_eq!(program, std::path::PathBuf::from(r"C:\Windows\explorer.exe"));
        assert_eq!(folder, std::path::PathBuf::from(r"C:\Users\pat\Downloads"));
    }

    #[test]
    fn the_words_for_a_notice_answered_name_its_kind_and_the_bare_one_is_the_old_trays() {
        assert_eq!(request_body(Command::NoticeAnswered(Some(NoticeKind::Downloads)), false), "notice-answered:downloads");
        assert_eq!(request_body(Command::NoticeAnswered(Some(NoticeKind::PlugIn)), false), "notice-answered:plug-in");
        assert_eq!(request_body(Command::NoticeAnswered(None), false), "notice-answered");
        assert_eq!(parse_request("notice-answered"), Some((Command::NoticeAnswered(None), false)));
        // The kind rides on the notice as JSON, and a service from before kinds sends none.
        let notice: Notice = serde_json::from_str(r#"{"title":"t","text":"x"}"#).unwrap();
        assert_eq!(notice.kind, None);
        assert_eq!(answered_command(notice.kind), Command::NoticeAnswered(None));
        let json = serde_json::to_string(&crate::battery_notice::notice()).unwrap();
        assert!(json.contains(r#""kind":"plug-in""#), "{json}");
        assert_eq!(answered_command(serde_json::from_str::<Notice>(&json).unwrap().kind), Command::NoticeAnswered(Some(NoticeKind::PlugIn)));
    }

    #[test]
    fn a_request_body_round_trips_and_nothing_else_is_read() {
        for command in [Command::Poll, Command::RestartNow, Command::Busy, Command::Snooze(Snooze::OneHour), Command::Snooze(Snooze::FourHours), Command::Snooze(Snooze::Tonight)] {
            for presenting in [false, true] {
                assert_eq!(parse_request(&request_body(command, presenting)), Some((command, presenting)), "{command:?}");
            }
        }
        for kind in [None, Some(NoticeKind::Downloads), Some(NoticeKind::PlugIn)] {
            assert_eq!(parse_request(&request_body(Command::NoticeAnswered(kind), true)), Some((Command::NoticeAnswered(kind), true)), "{kind:?}");
        }
        for bad in ["notice-answered:", "notice-answered:memory-test", "notice-answered:Downloads", "notice-answered downloads", "notice-answered:downloads extra", "", "restart", "snooze-2h", "snooze-", "poll yes", "poll presenting extra", "restart-now; shutdown /s", "POLL"] {
            assert_eq!(parse_request(bad), None, "{bad:?}");
        }
    }

    #[test]
    fn a_view_survives_the_json_it_crosses_the_queue_in() {
        let reply = Reply {
            view: PromptView::FinalWarning { restart_at: 1_800_000_000, can_extend: true, extension_hours: 12 },
            message: Some("ok".to_string()),
            notice: Some(Notice { title: "t".to_string(), text: "x".to_string(), popup: None, kind: None }),
            installing: true,
            update: Some(crate::update_notice::Notice { run: 7, phase: crate::update_notice::Phase::Installing, after_restart: false }),
        };

        let json = serde_json::to_string(&reply).unwrap();

        assert_eq!(serde_json::from_str::<Reply>(&json).unwrap(), reply);
        assert_eq!(serde_json::to_value(PromptView::None).unwrap(), serde_json::json!({ "view": "none" }));
        let from_an_older_service = serde_json::from_str::<Reply>(r#"{"view":{"view":"none"}}"#).unwrap();
        assert_eq!((from_an_older_service.message, from_an_older_service.installing), (None, false));
        assert_eq!(from_an_older_service.update, None, "an older service's reply is no card");
        let without = serde_json::to_string(&Reply { view: PromptView::None, message: None, notice: None, installing: false, update: None }).unwrap();
        assert!(!without.contains("update"), "no field when there is no card: {without}");
        let with = serde_json::from_str::<Reply>(r#"{"view":{"view":"none"},"update":{"run":1,"phase":"finishing","afterRestart":true}}"#).unwrap();
        assert_eq!(with.update, Some(crate::update_notice::Notice { run: 1, phase: crate::update_notice::Phase::Finishing, after_restart: true }));
    }

    #[test]
    fn only_a_prompt_the_person_can_answer_is_a_screen() {
        let policy = RestartPolicy::default();
        let state = RestartState::new(1_000);
        let now = 2_000;

        assert_eq!(view_for(&Action::Nothing, &policy, &state, now), PromptView::None);
        assert_eq!(view_for(&Action::RestartQuietly, &policy, &state, now), PromptView::None);
        assert_eq!(view_for(&Action::ForceRestart, &policy, &state, now), PromptView::None);
        assert_eq!(view_for(&Action::Notify, &policy, &state, now), PromptView::Notify { snoozes: vec!["1h".into(), "4h".into(), "tonight".into()], restart_at: None, heads_up: false, up_days: None, urgent: false });
        assert_eq!(view_for(&Action::Countdown { restart_at: 9 }, &policy, &state, now), PromptView::Countdown { restart_at: 9 });
    }

    #[test]
    fn the_busy_button_is_offered_only_while_the_one_extension_is_available() {
        let policy = RestartPolicy::default();
        let mut state = RestartState::new(1_000);
        let warning = Action::FinalWarning { restart_at: 500_000 };

        assert_eq!(view_for(&warning, &policy, &state, 2_000), PromptView::FinalWarning { restart_at: 500_000, can_extend: true, extension_hours: 24 });
        state.extension_used = true;
        assert_eq!(view_for(&warning, &policy, &state, 2_000), PromptView::FinalWarning { restart_at: 500_000, can_extend: false, extension_hours: 24 });
        let late = policy.deadline(&state) + 1;
        state.extension_used = false;
        assert_eq!(view_for(&warning, &policy, &state, late), PromptView::FinalWarning { restart_at: 500_000, can_extend: false, extension_hours: 24 }, "too late once the deadline is past");
        let none = RestartPolicy { busy_extension_hours: 0, ..RestartPolicy::default() };
        assert_eq!(view_for(&warning, &none, &state, 2_000), PromptView::FinalWarning { restart_at: 500_000, can_extend: false, extension_hours: 0 }, "a policy with no extension offers no button");
    }

    #[test]
    fn minutes_round_up_and_are_never_zero() {
        assert_eq!(minutes_until(1_000 + 29 * 60 + 1, 1_000), 30);
        assert_eq!(minutes_until(1_000 + 60, 1_000), 1);
        assert_eq!(minutes_until(1_000 + 1, 1_000), 1);
        assert_eq!(minutes_until(900, 1_000), 1);
        assert_eq!(minutes_phrase(1), "1 minute");
        assert_eq!(minutes_phrase(5), "5 minutes");
    }

    /// The reminder offers one button per snooze the policy lists, Return postpones, and each button maps back.
    #[test]
    fn the_reminder_has_a_button_per_choice_and_focuses_a_postpone_not_the_restart() {
        let snoozes = [Snooze::OneHour, Snooze::FourHours, Snooze::Tonight];

        let card = notify_card(&snoozes, None, false, None, false);

        assert_eq!(card.buttons.iter().map(|b| b.label.as_str()).collect::<Vec<_>>(), ["Restart now", "In 1 hour", "In 4 hours", "Tonight"]);
        assert_eq!(card.buttons[0].style, ButtonStyle::Primary);
        assert_eq!(card.focused, 1);
        assert_eq!(notify_choice(0, &snoozes), Some(Command::RestartNow));
        assert_eq!(notify_choice(2, &snoozes), Some(Command::Snooze(Snooze::FourHours)));
        assert_eq!(notify_choice(4, &snoozes), None);
        assert_eq!(notify_card(&[], None, false, None, false).buttons.len(), 1, "no snoozes offered: only Restart now");
    }

    /// Goal 6: the final warning says what will close. So does the countdown, which is the last thing seen.
    #[test]
    fn the_final_warning_and_the_countdown_say_wsl_docker_and_virtual_machines_will_close() {
        for card in [final_warning_card(30, true, 24), countdown_card(5)] {
            let callout = card.callout.expect("a callout");
            assert!(callout.text.contains("WSL, Docker and virtual machines"), "{}", callout.text);
            assert_eq!(callout.tone, Tone::Warning);
        }
    }

    #[test]
    fn the_final_warning_offers_the_extension_once_and_names_the_time_left() {
        let with = final_warning_card(30, true, 24);
        let without = final_warning_card(1, false, 24);

        assert_eq!(with.title, "Your computer will restart in 30 minutes");
        assert_eq!(with.buttons.len(), 2);
        assert_eq!(with.buttons[1].label, "I'm busy: 24 hours");
        assert_eq!(without.title, "Your computer will restart in 1 minute");
        assert_eq!(without.buttons.len(), 1);
        assert_eq!((final_warning_choice(0), final_warning_choice(1)), (Command::RestartNow, Command::Busy));
    }

    #[test]
    fn the_countdown_has_only_a_restart_button_and_says_it_comes_back() {
        let card = countdown_card(5);

        assert_eq!(card.buttons.len(), 1);
        assert_eq!(card.title, "Restarting in about 5 minutes");
        assert!(card.note.unwrap().contains("returns if you close it"));
    }

    #[test]
    fn full_screen_and_presentation_states_count_as_presenting() {
        // QUNS_NOT_PRESENT 1, BUSY 2, RUNNING_D3D_FULL_SCREEN 3, PRESENTATION_MODE 4, ACCEPTS_NOTIFICATIONS 5, QUIET_TIME 6, APP 7.
        assert_eq!((1..=7).filter(|state| is_presenting(*state)).collect::<Vec<_>>(), vec![2, 3, 4]);
        assert!(!is_presenting(0));
    }

    #[test]
    fn the_final_warning_and_the_countdown_never_focus_a_restart_button() {
        let busy = final_warning_card(30, true, 24);
        assert_eq!(busy.buttons[busy.focused].label, "I'm busy: 24 hours");
        for card in [final_warning_card(5, false, 24), countdown_card(5)] {
            assert!(card.buttons.get(card.focused).is_none(), "nothing is focused, so Return presses nothing");
        }
    }

    #[test]
    fn a_choice_is_retried_and_the_last_error_comes_back_when_none_gets_through() {
        let mut calls = 0;
        let ok = with_retries(3, Duration::ZERO, || {
            calls += 1;
            if calls < 3 { anyhow::bail!("busy") } else { Ok(calls) }
        });
        assert_eq!(ok.unwrap(), 3);

        let mut calls = 0;
        let failed: anyhow::Result<()> = with_retries(3, Duration::ZERO, || {
            calls += 1;
            anyhow::bail!("down {calls}")
        });
        assert_eq!(calls, 3);
        assert_eq!(failed.unwrap_err().to_string(), "down 3");
    }

    #[test]
    fn a_reminder_and_a_final_warning_are_held_while_presenting_and_shown_when_it_ends() {
        let reminder = PromptView::Notify { snoozes: vec!["1h".into()], restart_at: None, heads_up: false, up_days: None, urgent: false };
        let warning = PromptView::FinalWarning { restart_at: 10_000, can_extend: true, extension_hours: 24 };
        let mut held = None;

        assert_eq!(next_to_show(&mut held, reminder.clone(), true, 100), None);
        assert_eq!(next_to_show(&mut held, PromptView::None, true, 160), None, "still presenting");
        assert_eq!(next_to_show(&mut held, PromptView::None, false, 200), Some(reminder));
        assert_eq!(next_to_show(&mut held, PromptView::None, false, 230), None, "shown once");

        assert_eq!(next_to_show(&mut held, warning.clone(), true, 300), None);
        assert_eq!(next_to_show(&mut held, PromptView::None, false, 330), Some(warning));
    }

    #[test]
    fn the_countdown_is_never_held_and_a_stale_warning_is_dropped() {
        let countdown = PromptView::Countdown { restart_at: 5_000 };
        let mut held = Some(PromptView::FinalWarning { restart_at: 1_000, can_extend: false, extension_hours: 24 });

        assert_eq!(next_to_show(&mut held, PromptView::None, true, 1_001), None, "the warning's time has passed");
        assert_eq!(next_to_show(&mut held, countdown.clone(), true, 4_000), Some(countdown));

        let mut held = Some(PromptView::Countdown { restart_at: 5_000 });
        let softer = PromptView::Notify { snoozes: vec![], restart_at: None, heads_up: false, up_days: None, urgent: false };
        assert_eq!(next_to_show(&mut held, softer, true, 4_000), Some(PromptView::Countdown { restart_at: 5_000 }), "nothing replaces a countdown");
    }

    #[test]
    fn a_reminder_for_a_host_that_is_told_the_time_leads_with_it_and_the_heads_up_says_so() {
        let snoozes = [Snooze::OneHour];

        let reminder = notify_card(&snoozes, Some("Fri 5 Dec at 02:00"), false, None, false);
        let heads_up = notify_card(&snoozes, Some("Fri 5 Dec at 02:00"), true, None, false);

        assert_eq!(reminder.title, "Your computer will restart on Fri 5 Dec at 02:00");
        assert_eq!(heads_up.title, "Heads-up: restart on Fri 5 Dec at 02:00");
        for card in [&reminder, &heads_up] {
            assert!(card.body.as_ref().unwrap().contains("plan around that time"));
            assert!(card.body.as_ref().unwrap().contains("Fri 5 Dec at 02:00"));
            assert_eq!(card.buttons.len(), 2, "still Restart now and the snooze");
        }
        assert_eq!(notify_card(&snoozes, None, false, None, false).title, "Please restart your computer", "a standard host is not told a time");
    }

    #[test]
    fn a_restart_needed_only_for_uptime_says_so_and_never_claims_updates() {
        let snoozes = [Snooze::OneHour];
        for card in [notify_card(&snoozes, None, false, Some(9), false), notify_card(&snoozes, Some("Fri 5 Dec at 02:00"), false, Some(9), false)] {
            let body = card.body.unwrap();
            assert!(body.contains("has not restarted in 9 days"), "{body}");
            assert!(!body.contains("Security updates"), "{body}");
        }
        assert!(notify_card(&snoozes, None, false, None, false).body.unwrap().starts_with("Security updates"));

        let reminder = PromptView::Notify { snoozes: vec![], restart_at: None, heads_up: false, up_days: None, urgent: false };
        assert_eq!(reminder.clone().up_for(Some(9)), PromptView::Notify { snoozes: vec![], restart_at: None, heads_up: false, up_days: Some(9), urgent: false });
        assert_eq!(PromptView::Countdown { restart_at: 5 }.up_for(Some(9)), PromptView::Countdown { restart_at: 5 });
        // Absent on the wire when not set, so an older tray reads exactly what it did.
        assert!(!serde_json::to_string(&reminder).unwrap().contains("up_days"));
    }

    #[test]
    fn the_time_is_written_in_the_devices_own_clock_and_words() {
        // 2026-12-05 02:00:00 UTC is a Saturday; a zone 10 hours ahead reads it as 12:00 the same day.
        let epoch = 1_796_436_000;
        assert_eq!(format_with_offset(epoch, 0), "Sat 5 Dec at 02:00");
        assert_eq!(format_with_offset(epoch, 10 * 3600), "Sat 5 Dec at 12:00");
        assert_eq!(format_with_offset(epoch, -5 * 3600), "Fri 4 Dec at 21:00");
        assert_eq!(format_with_offset(epoch, 9 * 1800), "Sat 5 Dec at 06:30", "half-hour zones");
    }

    #[test]
    fn an_advance_notice_host_is_told_the_restart_time_in_every_reminder_and_a_standard_one_is_not() {
        let state = RestartState::new(1_000);
        let standard = RestartPolicy::default();
        let notice = RestartPolicy { treatment: crate::restart_policy::Treatment::AdvanceNotice, advance_notice_hours: 24, deadline_hours: 7 * 24, ..RestartPolicy::default() };

        let told = view_for(&Action::HeadsUp, &notice, &state, 2_000);
        let reminded = view_for(&Action::Notify, &notice, &state, 2_000);

        // The restart is the deadline itself (7 days after it became necessary); the countdown runs before it.
        let expected = Some(1_000 + 7 * 86_400);
        assert!(matches!(told, PromptView::Notify { restart_at, heads_up: true, .. } if restart_at == expected), "{told:?}");
        assert!(matches!(reminded, PromptView::Notify { restart_at, heads_up: false, .. } if restart_at == expected), "{reminded:?}");
        assert!(matches!(view_for(&Action::Notify, &standard, &state, 2_000), PromptView::Notify { restart_at: None, .. }));
    }

    #[test]
    fn a_reply_from_an_older_service_without_the_new_fields_still_reads() {
        let reply: Reply = serde_json::from_str(r#"{"view":{"view":"notify","snoozes":["1h"]}}"#).unwrap();
        assert_eq!(reply.view, PromptView::Notify { snoozes: vec!["1h".into()], restart_at: None, heads_up: false, up_days: None, urgent: false });
        let warning: Reply = serde_json::from_str(r#"{"view":{"view":"final_warning","restart_at":9,"can_extend":true}}"#).unwrap();
        assert_eq!(warning.view, PromptView::FinalWarning { restart_at: 9, can_extend: true, extension_hours: 24 });
    }

    #[test]
    fn the_urgent_reminder_says_why_names_the_time_and_offers_no_snooze() {
        let policy = RestartPolicy { urgent: true, ..RestartPolicy::default() };
        let mut state = RestartState::new(1_000);
        policy.step(&mut state, &crate::restart_policy::Inputs { now: 1_000, local_minute_of_day: 840, idle: false, in_call_or_presenting: false, tray_running: true, ended: None, host_groups: vec![] });

        let view = view_for(&Action::Notify, &policy, &state, 1_000);
        assert_eq!(view, PromptView::Notify { snoozes: vec![], restart_at: Some(1_000 + 3_600), heads_up: false, up_days: None, urgent: true });

        let card = notify_card(&[], Some("Fri 5 Dec at 14:35"), false, None, true);
        assert_eq!(card.buttons.len(), 1, "only Restart now");
        assert!(card.body.unwrap().contains("This PC is more than a week behind on updates. It will restart on Fri 5 Dec at 14:35"));
        assert!(!matches!(view_for(&Action::FinalWarning { restart_at: 4_600 }, &policy, &state, 1_000), PromptView::FinalWarning { can_extend: true, .. }));
        // A regular standard host is not told a time or a reason.
        assert!(matches!(view_for(&Action::Notify, &RestartPolicy::default(), &RestartState::new(1_000), 1_000), PromptView::Notify { restart_at: None, urgent: false, .. }));
    }
}
