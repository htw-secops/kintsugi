//! When to restart a Windows host that has installed updates and is waiting for a restart.
//!
//! **Pure decisions only.** Nothing here reads the registry, the clock, the screen or the network, and
//! nothing restarts anything: [`RestartPolicy::step`] is handed what is true right now ([`Inputs`]) and the
//! cycle's saved [`RestartState`], and answers what should happen ([`Decision`]). The service and tray that
//! gather the inputs, draw the prompts and run `shutdown.exe` are separate changes, and this is the part
//! with the rules, so every rule can be tested without a window or a reboot.
//!
//! The schedule, from the moment a restart became necessary (`required_at`):
//!
//! 1. **Quiet attempt.** If the device is idle in quiet hours (device local time) and nobody is in a call,
//!    restart silently. Allowed even while snoozed: asleep is the point of "tonight".
//! 2. **Notify.** Otherwise a prompt: Restart now, or Snooze (1h, 4h, tonight), at most once per
//!    `reminder_minutes`. A restart or shutdown the person does themselves ends the cycle.
//! 3. **Deadline** `deadline_hours` after `required_at`: the restart. The final warning appears `final_warning_minutes`
//!    before it, and a countdown that cannot be dismissed runs for its last `countdown_minutes`.
//! 4. **Never during a call or presentation** (`defer_during_calls`): when the deadline arrives in one, the
//!    deadline moves once by `call_grace_minutes`; after that the schedule runs regardless.
//! 5. **One "I'm busy" extension** of `busy_extension_hours` per cycle (none when it is 0), refused once used or once the
//!    countdown has started. A snooze never moves the deadline; it is cut short of the final warning.
//! 6. **No tray** means the same schedule through a standard Windows notification ([`Surface`]); the
//!    deadline is enforced all the same.
//! 7. **Excluded** hosts (servers, meeting rooms) get nothing: no prompt and no restart.
//!
//! Every number is a field of [`RestartPolicy`]; its `Default` holds the agreed values and is replaced by the
//! server's policy later. A staged feature upgrade is a pending restart like any other and is restarted by this policy on the
//! same schedule.
//!
//! Times are Unix seconds. `local_minute_of_day` is the device's local time (0..1440), supplied by the
//! caller, because quiet hours are the person's night and not UTC's.

// Used by the service and the tray in the follow-up changes; until then only the tests call it.
#![allow(dead_code)]

use serde::{Deserialize, Serialize};

const MINUTE: i64 = 60;
const HOUR: i64 = 60 * MINUTE;
#[cfg(test)]
const DAY: i64 = 24 * HOUR;
const MINUTES_PER_DAY: u32 = 24 * 60;
/// The urgent schedule (a PC a week or more out of date): the restart is this long after the urgency was first seen, the final
/// warning this long before it and the countdown for its last minutes. Fixed, not settings: Shane chose them.
const URGENT_DEADLINE_MINUTES: i64 = 60;
const URGENT_FINAL_WARNING_MINUTES: i64 = 30;
const URGENT_COUNTDOWN_MINUTES: i64 = 5;

/// A window of the day, in device local time, that may wrap past midnight (`22:00-05:00`).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct QuietHours {
    start_minute: u32,
    end_minute: u32,
}

impl QuietHours {
    /// Reads `"HH:MM-HH:MM"`. Anything else, or equal ends (an empty or all-day window), is `None`.
    pub fn parse(text: &str) -> Option<Self> {
        let (start, end) = text.split_once('-')?;
        let (start_minute, end_minute) = (parse_clock(start)?, parse_clock(end)?);
        (start_minute != end_minute).then_some(Self { start_minute, end_minute })
    }

    pub fn contains(self, minute_of_day: u32) -> bool {
        let minute = minute_of_day % MINUTES_PER_DAY;
        if self.start_minute < self.end_minute {
            (self.start_minute..self.end_minute).contains(&minute)
        } else {
            minute >= self.start_minute || minute < self.end_minute
        }
    }

    /// Seconds until the window next opens (`opens`) or closes, whole minutes from `minute_of_day`.
    fn seconds_until(self, minute_of_day: u32, opens: bool) -> i64 {
        let target = if opens { self.start_minute } else { self.end_minute };
        i64::from((target + MINUTES_PER_DAY - minute_of_day % MINUTES_PER_DAY) % MINUTES_PER_DAY) * MINUTE
    }
}

fn parse_clock(text: &str) -> Option<u32> {
    let (hours, minutes) = text.trim().split_once(':')?;
    let (hours, minutes): (u32, u32) = (hours.parse().ok()?, minutes.parse().ok()?);
    (hours < 24 && minutes < 60).then_some(hours * 60 + minutes)
}

/// What a person can answer a restart prompt with, besides "Restart now".
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub enum Snooze {
    OneHour,
    FourHours,
    /// Until quiet hours open, or, inside them, until they close.
    Tonight,
}

impl Snooze {
    /// The word the policy and the prompt requests use for this choice: the inverse of [`Snooze::parse`].
    pub fn as_str(self) -> &'static str {
        match self {
            Snooze::OneHour => "1h",
            Snooze::FourHours => "4h",
            Snooze::Tonight => "tonight",
        }
    }

    /// Reads `"1h"`, `"4h"` or `"tonight"`.
    pub fn parse(text: &str) -> Option<Self> {
        match text.trim().to_ascii_lowercase().as_str() {
            "1h" => Some(Snooze::OneHour),
            "4h" => Some(Snooze::FourHours),
            "tonight" => Some(Snooze::Tonight),
            _ => None,
        }
    }
}

/// How this host's department is treated, as the server resolved it (`HostRestartPolicyDto.Treatment`).
#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
pub enum Treatment {
    /// Reminders, then the final warning and a forced restart at the deadline.
    #[default]
    Standard,
    /// Restarted like everyone, but told early and exactly when (the reminders name the time, one heads-up goes out
    /// `advance_notice_hours` ahead), and never restarted silently before that time: a developer's overnight job is
    /// not something the announced time may be beaten to. The deadline may be the department's own.
    AdvanceNotice,
    /// No prompts and no restarts.
    Exempt,
}

impl Treatment {
    /// Reads `"standard"`, `"advance-notice"` or `"exempt"`; anything else is the standard policy.
    pub fn parse(word: &str) -> Self {
        match word {
            "advance-notice" => Treatment::AdvanceNotice,
            "exempt" => Treatment::Exempt,
            _ => Treatment::Standard,
        }
    }
}

/// Every value of the policy. `Default` is the agreed set, built from the same strings the server's policy
/// will carry, so the format is exercised here.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct RestartPolicy {
    /// From when the restart became necessary to the restart itself. Hours, not days, so a policy can give a working day
    /// (8 hours) rather than whole days; the server's `RestartPolicySettings.DeadlineHours`.
    pub deadline_hours: u32,
    pub quiet_hours: QuietHours,
    pub snooze_options: Vec<Snooze>,
    pub busy_extension_hours: u32,
    pub final_warning_minutes: u32,
    pub countdown_minutes: u32,
    pub defer_during_calls: bool,
    /// The extra time given once when the deadline arrives in a call or presentation.
    pub call_grace_minutes: u32,
    /// The least time between two prompts that nobody answered.
    pub reminder_minutes: u32,
    /// Group names (`servers`, `meeting-rooms`) whose members are left alone. Which groups a host is in is
    /// decided by the caller ([`Inputs::host_groups`]).
    pub excluded_groups: Vec<String>,
    pub treatment: Treatment,
    /// For [`Treatment::AdvanceNotice`]: how many hours before the deadline the one heads-up goes out. 0 for none.
    pub advance_notice_hours: u32,
    /// The server says this PC is a week or more out of date and its treatment is standard (`HostRestartPolicyDto.urgent`): the
    /// one-hour schedule applies, with no snooze, extension or call hold. See [`RestartPolicy::schedule`].
    pub urgent: bool,
}

impl Default for RestartPolicy {
    fn default() -> Self {
        Self {
            deadline_hours: 72,
            quiet_hours: QuietHours::parse("22:00-05:00").expect("the default quiet hours are valid"),
            snooze_options: ["1h", "4h", "tonight"].iter().filter_map(|s| Snooze::parse(s)).collect(),
            busy_extension_hours: 24,
            final_warning_minutes: 30,
            countdown_minutes: 5,
            defer_during_calls: true,
            call_grace_minutes: 30,
            reminder_minutes: 60,
            excluded_groups: vec!["servers".to_string(), "meeting-rooms".to_string()],
            treatment: Treatment::Standard,
            advance_notice_hours: 0,
            urgent: false,
        }
    }
}

/// How a restart cycle ended.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub enum Method {
    /// Silently, in quiet hours, by this agent.
    Quiet,
    /// The person restarted after a prompt.
    User,
    /// The person shut the device down.
    Shutdown,
    /// By this agent at the deadline.
    Forced,
}

/// How the person ended it themselves, as the caller read it from the boot time and the event log.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum UserEnd {
    Restart,
    Shutdown,
}

/// What one restart cycle remembers. Saved between steps; a new cycle (a new update waiting for a restart
/// after the last one finished) starts a fresh one with [`RestartState::new`].
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct RestartState {
    /// When the restart first became necessary: the start of the deadline.
    pub required_at: i64,
    pub snoozed_until: Option<i64>,
    pub snoozes_used: u32,
    pub extension_used: bool,
    pub call_grace_used: bool,
    /// Seconds added to the deadline because a grace or a first look came after it: both count from now,
    /// not from the old deadline.
    #[serde(default)]
    pub late_seconds: i64,
    /// Set by the first [`RestartPolicy::step`] of the cycle.
    #[serde(default)]
    pub seen: bool,
    pub last_notified_at: Option<i64>,
    /// Set when this agent decided to restart, so a restart that follows is credited to it and not to the person.
    pub restart_issued: Option<Method>,
    /// Set once the cycle is over; everything after is [`Decision::Nothing`].
    pub outcome: Option<Method>,
    /// Whether the one advance-notice heads-up of this cycle has been raised.
    #[serde(default)]
    pub heads_up_sent: bool,
    /// When this cycle was first seen urgent (while [`RestartPolicy::urgent`] holds). The urgent hour counts from here, or from
    /// `required_at` when that is later. Cleared when urgency goes: the cycle is then on the regular schedule again.
    #[serde(default)]
    pub urgent_since: Option<i64>,
}

impl RestartState {
    pub fn new(required_at: i64) -> Self {
        Self {
            required_at,
            snoozed_until: None,
            snoozes_used: 0,
            extension_used: false,
            call_grace_used: false,
            late_seconds: 0,
            seen: false,
            last_notified_at: None,
            restart_issued: None,
            outcome: None,
            heads_up_sent: false,
            urgent_since: None,
        }
    }
}

/// What is true right now, gathered by the caller.
#[derive(Debug, Clone)]
pub struct Inputs {
    pub now: i64,
    /// Device local time, minutes since midnight.
    pub local_minute_of_day: u32,
    /// No keyboard or mouse for a while, and nothing the person would lose by a restart.
    pub idle: bool,
    /// Camera or microphone in use, or a presentation or full-screen app running.
    pub in_call_or_presenting: bool,
    pub tray_running: bool,
    /// Set when the device has been restarted or shut down since `required_at`.
    pub ended: Option<UserEnd>,
    /// The groups this host belongs to, compared with [`RestartPolicy::excluded_groups`].
    pub host_groups: Vec<String>,
}

/// Where a prompt is shown.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Surface {
    /// The agent's own tray, with its buttons and countdown window.
    Tray,
    /// A standard Windows notification, for a host whose tray is not running.
    Notification,
}

/// What should happen now. `restart_at` is when the restart will happen, in Unix seconds.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum Action {
    Nothing,
    /// Restart the device now, silently.
    RestartQuietly,
    /// Ask: Restart now, or snooze with one of `snooze_options`.
    Notify,
    /// The one early notice for an advance-notice host: it says exactly when the restart will happen. Raised once per
    /// cycle, whether or not the reminders are snoozed.
    HeadsUp,
    /// The final warning, which says WSL, Docker and virtual machines will close.
    FinalWarning { restart_at: i64 },
    /// A countdown that cannot be dismissed, with a Restart now button.
    Countdown { restart_at: i64 },
    /// Restart the device now, at the deadline.
    ForceRestart,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Decision {
    pub action: Action,
    pub surface: Surface,
}

/// Why a request for an "I'm busy" extension was turned down.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum ExtensionRefused {
    /// The policy gives none (`busy_extension_hours` is 0): the restart happens at the deadline.
    NotOffered,
    AlreadyUsed,
    /// The countdown has started, or the cycle is over.
    TooLate,
}

/// What one cycle reports to the server: when it began, when it was due, how it ended, and what was used.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct RestartReport {
    pub required_at: i64,
    pub deadline_at: i64,
    pub method: Option<Method>,
    pub snoozes_used: u32,
    pub extension_used: bool,
    pub call_grace_used: bool,
}

impl RestartPolicy {
    /// Whether this host is left alone: in any excluded group, compared without regard to case.
    pub fn is_excluded(&self, host_groups: &[String]) -> bool {
        host_groups.iter().any(|group| self.excluded_groups.iter().any(|excluded| excluded.eq_ignore_ascii_case(group)))
    }

    /// When the restart is due: `deadline_hours` after it became necessary, plus an extension and a call grace if used.
    pub fn deadline(&self, state: &RestartState) -> i64 {
        state.required_at
            + i64::from(self.deadline_hours) * HOUR
            + if state.extension_used { i64::from(self.busy_extension_hours) * HOUR } else { 0 }
            + if state.call_grace_used { i64::from(self.call_grace_minutes) * MINUTE } else { 0 }
            + state.late_seconds
    }

    /// Whether the urgent schedule is running for this cycle: the server said urgent and the agent has seen it.
    pub fn urgent_active(&self, state: &RestartState) -> bool {
        self.urgent && state.urgent_since.is_some()
    }

    /// When the restart is due, and the final warning and countdown lengths in seconds. Regular: [`deadline`] and the settings.
    /// Urgent: an hour from the later of when the restart became necessary and when urgency was first seen, with fixed 30- and
    /// 5-minute warnings, and **never later than the regular deadline**, so urgency never delays a restart.
    pub fn schedule(&self, state: &RestartState) -> (i64, i64, i64) {
        let regular = self.deadline(state);
        match state.urgent_since.filter(|_| self.urgent) {
            Some(since) => (
                (state.required_at.max(since) + URGENT_DEADLINE_MINUTES * MINUTE).min(regular),
                URGENT_FINAL_WARNING_MINUTES * MINUTE,
                URGENT_COUNTDOWN_MINUTES * MINUTE,
            ),
            None => (regular, i64::from(self.final_warning_minutes) * MINUTE, i64::from(self.countdown_minutes) * MINUTE),
        }
    }

    /// What should happen now. Changes `state` only for what it must remember: a prompt just raised, a grace
    /// just given, a restart just decided, the cycle's end.
    pub fn step(&self, state: &mut RestartState, input: &Inputs) -> Decision {
        let surface = if input.tray_running { Surface::Tray } else { Surface::Notification };
        let decision = |action| Decision { action, surface };

        if state.outcome.is_some() || self.treatment == Treatment::Exempt || self.is_excluded(&input.host_groups) {
            return decision(Action::Nothing);
        }
        if let Some(end) = input.ended {
            state.outcome = Some(state.restart_issued.unwrap_or(match end {
                UserEnd::Restart => Method::User,
                UserEnd::Shutdown => Method::Shutdown,
            }));
            return decision(Action::Nothing);
        }

        // Urgency is read each step: first seen starts the urgent hour, gone puts the cycle back on the regular schedule.
        if self.urgent {
            if state.urgent_since.is_none() {
                // The notice comes at once, whatever reminder or snooze the regular schedule had running.
                state.urgent_since = Some(input.now);
                state.last_notified_at = None;
                state.snoozed_until = None;
            }
        } else {
            state.urgent_since = None;
        }
        let urgent = self.urgent_active(state);

        let in_call = self.defer_during_calls && input.in_call_or_presenting;
        let (mut due, final_warning, countdown) = self.schedule(state);
        // A host first seen past its deadline (an agent started late, a restored state) has had no warning:
        // give it a fresh final warning, with the busy extension still available.
        if !state.seen {
            state.seen = true;
            if input.now >= due {
                state.late_seconds += input.now + final_warning - due;
                due = self.schedule(state).0;
            }
        }
        // Once: the countdown was about to start (or is running) in a call or a presentation. The grace counts from
        // now when that is later than the countdown's start, so it is always the full length.
        // Not on the urgent schedule: Shane asked for no call hold on those restarts.
        if !urgent && input.now >= due - countdown && in_call && !state.call_grace_used {
            state.call_grace_used = true;
            state.late_seconds += input.now - (due - countdown);
            due = self.deadline(state);
        }

        // The restart is at the deadline itself; the countdown runs for its last minutes, the final warning before that.
        if input.now >= due {
            state.restart_issued = Some(Method::Forced);
            return decision(Action::ForceRestart);
        }
        if input.now >= due - countdown {
            return decision(Action::Countdown { restart_at: due });
        }
        if input.now >= due - final_warning {
            return decision(Action::FinalWarning { restart_at: due });
        }

        if self.treatment == Treatment::AdvanceNotice
            && self.advance_notice_hours > 0
            && !state.heads_up_sent
            && input.now >= due - i64::from(self.advance_notice_hours) * HOUR
        {
            state.heads_up_sent = true;
            state.last_notified_at = Some(input.now);
            return decision(Action::HeadsUp);
        }

        // Never silently, for an advance-notice host: the time it was told is the time.
        if input.idle && !in_call && self.treatment != Treatment::AdvanceNotice && self.quiet_hours.contains(input.local_minute_of_day) {
            state.restart_issued = Some(Method::Quiet);
            return decision(Action::RestartQuietly);
        }
        // No snooze on the urgent schedule, one taken before urgency began included.
        if !urgent && state.snoozed_until.is_some_and(|until| until > input.now) {
            return decision(Action::Nothing);
        }
        let reminded_recently =
            state.last_notified_at.is_some_and(|at| input.now - at < i64::from(self.reminder_minutes) * MINUTE);
        if reminded_recently {
            return decision(Action::Nothing);
        }
        state.last_notified_at = Some(input.now);
        decision(Action::Notify)
    }

    /// When the restart will happen if nothing intervenes: the deadline. The countdown runs before it.
    pub fn restart_time(&self, state: &RestartState) -> i64 {
        self.schedule(state).0
    }

    /// Whether the reminders name the time of the restart: for an advance-notice host.
    pub fn shows_restart_time(&self) -> bool {
        self.treatment == Treatment::AdvanceNotice
    }

    /// The person chose Snooze. Returns when the prompt may come back, which is never later than the start of
    /// the final warning: a snooze does not move the deadline.
    pub fn snooze(&self, state: &mut RestartState, choice: Snooze, now: i64, local_minute_of_day: u32) -> i64 {
        // Not offered on the urgent schedule, and a request that still arrives (a stale card) postpones nothing.
        if self.urgent_active(state) {
            return now;
        }
        let wanted = now
            + match choice {
                Snooze::OneHour => HOUR,
                Snooze::FourHours => 4 * HOUR,
                Snooze::Tonight => self.quiet_hours.seconds_until(local_minute_of_day, !self.quiet_hours.contains(local_minute_of_day)),
            };
        let latest = self.deadline(state) - i64::from(self.final_warning_minutes) * MINUTE;
        let until = wanted.min(latest).max(now);
        state.snoozed_until = Some(until);
        state.snoozes_used += 1;
        until
    }

    /// "I'm busy": moves the deadline by `busy_extension_hours`, once per cycle and only before the countdown.
    /// Returns the new deadline. The caller logs it.
    pub fn request_busy_extension(&self, state: &mut RestartState, now: i64) -> Result<i64, ExtensionRefused> {
        if self.busy_extension_hours == 0 || self.urgent_active(state) {
            return Err(ExtensionRefused::NotOffered);
        }
        if state.extension_used {
            return Err(ExtensionRefused::AlreadyUsed);
        }
        if state.outcome.is_some() || now >= self.deadline(state) - i64::from(self.countdown_minutes) * MINUTE {
            return Err(ExtensionRefused::TooLate);
        }
        state.extension_used = true;
        Ok(self.deadline(state))
    }

    pub fn report(&self, state: &RestartState) -> RestartReport {
        RestartReport {
            required_at: state.required_at,
            deadline_at: self.restart_time(state),
            method: state.outcome,
            snoozes_used: state.snoozes_used,
            extension_used: state.extension_used,
            call_grace_used: state.call_grace_used,
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    /// A Monday-morning 09:00 start, in device local time, is minute 540.
    const REQUIRED_AT: i64 = 1_800_000_000;
    const DAYTIME: u32 = 14 * 60;
    const NIGHT: u32 = 23 * 60;

    fn policy() -> RestartPolicy {
        RestartPolicy::default()
    }

    fn inputs(now: i64) -> Inputs {
        Inputs { now, local_minute_of_day: DAYTIME, idle: false, in_call_or_presenting: false, tray_running: true, ended: None, host_groups: vec![] }
    }

    fn deadline() -> i64 {
        policy().deadline(&RestartState::new(REQUIRED_AT))
    }

    #[test]
    fn the_defaults_are_the_agreed_values_and_the_strings_parse() {
        let p = policy();
        assert_eq!((p.deadline_hours, p.busy_extension_hours, p.final_warning_minutes, p.countdown_minutes), (72, 24, 30, 5));
        assert_eq!(p.snooze_options, vec![Snooze::OneHour, Snooze::FourHours, Snooze::Tonight]);
        assert!(p.defer_during_calls);
        assert_eq!(p.excluded_groups, vec!["servers", "meeting-rooms"]);
        assert_eq!(deadline(), REQUIRED_AT + 3 * DAY);
    }

    #[test]
    fn quiet_hours_wrap_past_midnight_and_bad_text_is_refused() {
        let q = QuietHours::parse("22:00-05:00").unwrap();
        assert!(q.contains(22 * 60) && q.contains(0) && q.contains(4 * 60 + 59));
        assert!(!q.contains(5 * 60) && !q.contains(12 * 60) && !q.contains(21 * 60 + 59));
        let day = QuietHours::parse("01:00-06:00").unwrap();
        assert!(day.contains(3 * 60) && !day.contains(0) && !day.contains(6 * 60));
        for bad in ["", "22:00", "22:00-22:00", "25:00-05:00", "22:61-05:00", "a-b", "22:00-05:00-06:00"] {
            assert_eq!(QuietHours::parse(bad), None, "{bad:?}");
        }
        assert_eq!(Snooze::parse(" Tonight "), Some(Snooze::Tonight));
        assert_eq!(Snooze::parse("2h"), None);
    }

    /// Idle in quiet hours: restart silently, and a restart that follows is credited to the agent as quiet.
    #[test]
    fn idle_in_quiet_hours_restarts_silently_and_is_reported_as_quiet() {
        let p = policy();
        let mut state = RestartState::new(REQUIRED_AT);
        let mut at_night = Inputs { local_minute_of_day: NIGHT, idle: true, ..inputs(REQUIRED_AT + HOUR) };

        assert_eq!(p.step(&mut state, &at_night).action, Action::RestartQuietly);

        at_night.ended = Some(UserEnd::Restart);
        assert_eq!(p.step(&mut state, &at_night).action, Action::Nothing);
        assert_eq!(p.report(&state).method, Some(Method::Quiet));
    }

    #[test]
    fn a_quiet_restart_needs_idle_quiet_hours_and_no_call() {
        let p = policy();
        let ask = |idle, minute, call| {
            let mut state = RestartState::new(REQUIRED_AT);
            p.step(&mut state, &Inputs { idle, local_minute_of_day: minute, in_call_or_presenting: call, ..inputs(REQUIRED_AT + HOUR) }).action
        };
        assert_eq!(ask(true, NIGHT, false), Action::RestartQuietly);
        assert_eq!(ask(false, NIGHT, false), Action::Notify, "at the desk at night is asked, not restarted");
        assert_eq!(ask(true, DAYTIME, false), Action::Notify, "idle by day is asked");
        assert_eq!(ask(true, NIGHT, true), Action::Notify, "never during a call");
    }

    /// A prompt is raised once per reminder period, and a snooze silences it.
    #[test]
    fn a_prompt_is_raised_once_then_again_only_after_the_reminder_period() {
        let p = policy();
        let mut state = RestartState::new(REQUIRED_AT);
        let t = REQUIRED_AT + HOUR;

        assert_eq!(p.step(&mut state, &inputs(t)).action, Action::Notify);
        assert_eq!(p.step(&mut state, &inputs(t + 10 * MINUTE)).action, Action::Nothing);
        assert_eq!(p.step(&mut state, &inputs(t + HOUR)).action, Action::Notify);
    }

    /// The person restarts after a reminder: reported as user, and nothing is forced later.
    #[test]
    fn a_restart_by_the_person_after_a_reminder_is_reported_as_user_and_never_forced() {
        let p = policy();
        let mut state = RestartState::new(REQUIRED_AT);
        assert_eq!(p.step(&mut state, &inputs(REQUIRED_AT + HOUR)).action, Action::Notify);

        let after = Inputs { ended: Some(UserEnd::Restart), ..inputs(REQUIRED_AT + 2 * HOUR) };
        assert_eq!(p.step(&mut state, &after).action, Action::Nothing);
        assert_eq!(p.report(&state).method, Some(Method::User));

        // Past the old deadline, the finished cycle still does nothing.
        assert_eq!(p.step(&mut state, &inputs(deadline() + DAY)).action, Action::Nothing);
    }

    #[test]
    fn a_shutdown_by_the_person_counts_as_done_and_is_reported_as_shutdown() {
        let p = policy();
        let mut state = RestartState::new(REQUIRED_AT);
        let after = Inputs { ended: Some(UserEnd::Shutdown), ..inputs(REQUIRED_AT + HOUR) };

        assert_eq!(p.step(&mut state, &after).action, Action::Nothing);
        assert_eq!(p.report(&state).method, Some(Method::Shutdown));
    }

    /// Snoozes used up and the deadline reached: the warning, the countdown, then the forced restart.
    #[test]
    fn at_the_deadline_the_warning_then_the_countdown_then_a_forced_restart() {
        let p = policy();
        let mut state = RestartState::new(REQUIRED_AT);
        let due = deadline();
        // Snoozing as late as possible never moves the deadline.
        let until = p.snooze(&mut state, Snooze::FourHours, due - 5 * HOUR, DAYTIME);
        assert_eq!(until, due - 5 * HOUR + 4 * HOUR);
        let until = p.snooze(&mut state, Snooze::FourHours, due - HOUR, DAYTIME);
        assert_eq!(until, due - 30 * MINUTE, "a snooze stops short of the final warning");
        assert_eq!(state.snoozes_used, 2);

        assert_eq!(p.step(&mut state, &inputs(due - 31 * MINUTE)).action, Action::Nothing);
        assert_eq!(p.step(&mut state, &inputs(due - 29 * MINUTE)).action, Action::FinalWarning { restart_at: due });
        assert_eq!(p.step(&mut state, &inputs(due - 4 * MINUTE)).action, Action::Countdown { restart_at: due });
        assert_eq!(p.step(&mut state, &inputs(due)).action, Action::ForceRestart, "the restart is at the deadline itself");

        let ended = Inputs { ended: Some(UserEnd::Restart), ..inputs(due + 10 * MINUTE) };
        p.step(&mut state, &ended);
        assert_eq!(p.report(&state).method, Some(Method::Forced), "a restart this agent ordered is forced, not the person's");
    }

    /// Camera or microphone in use when the countdown would start: one 30-minute grace, then the schedule runs regardless.
    #[test]
    fn a_call_when_the_countdown_would_start_gets_one_grace_and_then_the_schedule_runs_regardless() {
        let p = policy();
        let mut state = RestartState::new(REQUIRED_AT);
        let due = deadline();
        let in_call = |now| Inputs { in_call_or_presenting: true, ..inputs(now) };

        p.step(&mut state, &inputs(REQUIRED_AT));
        assert_eq!(p.step(&mut state, &in_call(due - 5 * MINUTE)).action, Action::Notify, "held: no countdown, the warning is 30 minutes off again");
        assert!(state.call_grace_used);
        assert_eq!(p.deadline(&state), due + 30 * MINUTE, "the restart moved by the grace");
        assert_eq!(p.step(&mut state, &in_call(due)).action, Action::FinalWarning { restart_at: due + 30 * MINUTE });
        assert_eq!(p.step(&mut state, &in_call(due + 24 * MINUTE)).action, Action::FinalWarning { restart_at: due + 30 * MINUTE });
        // The grace is over and the call goes on: the countdown starts, and the restart follows it.
        assert_eq!(p.step(&mut state, &in_call(due + 26 * MINUTE)).action, Action::Countdown { restart_at: due + 30 * MINUTE });
        assert_eq!(p.step(&mut state, &in_call(due + 30 * MINUTE)).action, Action::ForceRestart);
        assert_eq!(p.report(&state).call_grace_used, true);
    }

    /// A call that starts during the countdown still gets the full grace, counted from the countdown's start and then from now.
    #[test]
    fn the_call_grace_counts_from_now_when_the_call_starts_after_the_countdown_began() {
        let p = policy();
        let mut state = RestartState::new(REQUIRED_AT);
        let due = deadline();
        let in_call = |now| Inputs { in_call_or_presenting: true, ..inputs(now) };

        p.step(&mut state, &inputs(REQUIRED_AT));
        assert!(matches!(p.step(&mut state, &inputs(due - 2 * MINUTE)).action, Action::Countdown { .. }));
        let now = due - MINUTE;
        // 4 minutes into the countdown: the restart moves by those 4 minutes and the 30 of grace.
        assert_eq!(p.step(&mut state, &in_call(now)).action, Action::Notify);
        assert_eq!(p.deadline(&state), now + 35 * MINUTE);
        assert_eq!(p.step(&mut state, &in_call(now + 6 * MINUTE)).action, Action::FinalWarning { restart_at: now + 35 * MINUTE });
        assert_eq!(p.step(&mut state, &in_call(now + 29 * MINUTE)).action, Action::FinalWarning { restart_at: now + 35 * MINUTE });
        assert!(matches!(p.step(&mut state, &in_call(now + 31 * MINUTE)).action, Action::Countdown { .. }));
    }

    /// An agent that first looks after the deadline (started late, state restored) warns first and does not restart at once.
    #[test]
    fn a_host_first_seen_past_its_deadline_gets_a_fresh_final_warning_with_the_extension_available() {
        let p = policy();
        let mut state = RestartState::new(REQUIRED_AT);
        let now = deadline() + 2 * DAY;

        assert_eq!(p.step(&mut state, &inputs(now)).action, Action::FinalWarning { restart_at: now + 30 * MINUTE });
        assert_eq!(p.request_busy_extension(&mut state, now + MINUTE), Ok(now + 30 * MINUTE + DAY));
        // Without the extension, the countdown and the restart follow as usual.
        let mut state = RestartState::new(REQUIRED_AT);
        p.step(&mut state, &inputs(now));
        assert!(matches!(p.step(&mut state, &inputs(now + 26 * MINUTE)).action, Action::Countdown { .. }));
        assert_eq!(p.step(&mut state, &inputs(now + 30 * MINUTE)).action, Action::ForceRestart);
    }

    #[test]
    fn a_call_is_ignored_when_the_policy_says_not_to_defer() {
        let p = RestartPolicy { defer_during_calls: false, ..policy() };
        let mut state = RestartState::new(REQUIRED_AT);
        let due = deadline();

        p.step(&mut state, &inputs(REQUIRED_AT));
        let in_call = Inputs { in_call_or_presenting: true, ..inputs(due - MINUTE) };
        assert_eq!(p.step(&mut state, &in_call).action, Action::Countdown { restart_at: due });
        assert!(!state.call_grace_used);
    }

    /// One 24-hour extension per cycle: the deadline moves, the second request is refused, and it is too late once the countdown runs.
    #[test]
    fn the_busy_extension_moves_the_deadline_once_and_a_second_request_is_refused() {
        let p = policy();
        let mut state = RestartState::new(REQUIRED_AT);
        let due = deadline();

        assert_eq!(p.request_busy_extension(&mut state, due - HOUR), Ok(due + DAY));
        assert_eq!(p.request_busy_extension(&mut state, due - HOUR), Err(ExtensionRefused::AlreadyUsed));
        assert_eq!(p.deadline(&state), due + DAY);
        // The old deadline is just another moment now: an ordinary reminder, no warning and no countdown.
        assert_eq!(p.step(&mut state, &inputs(due + MINUTE)).action, Action::Notify);
        assert_eq!(p.step(&mut state, &inputs(due + DAY - 29 * MINUTE)).action, Action::FinalWarning { restart_at: due + DAY });
        assert!(p.report(&state).extension_used);

        let mut late = RestartState::new(REQUIRED_AT);
        assert_eq!(p.request_busy_extension(&mut late, due - 5 * MINUTE), Err(ExtensionRefused::TooLate), "the countdown has started");
        assert_eq!(p.request_busy_extension(&mut late, due - 5 * MINUTE - 1), Ok(due + DAY), "a second before it, there is still time");
        let mut finished = RestartState::new(REQUIRED_AT);
        finished.outcome = Some(Method::User);
        assert_eq!(p.request_busy_extension(&mut finished, due - HOUR), Err(ExtensionRefused::TooLate));

        let none = RestartPolicy { busy_extension_hours: 0, ..policy() };
        let mut state = RestartState::new(REQUIRED_AT);
        assert_eq!(none.request_busy_extension(&mut state, due - HOUR), Err(ExtensionRefused::NotOffered));
        assert_eq!((none.deadline(&state), state.extension_used), (due, false), "the deadline stays put");
    }

    /// No tray: the same schedule on a standard notification, and the deadline is still enforced.
    #[test]
    fn without_the_tray_every_prompt_is_a_notification_and_the_deadline_is_still_enforced() {
        let p = policy();
        let mut state = RestartState::new(REQUIRED_AT);
        let due = deadline();
        let no_tray = |now| Inputs { tray_running: false, ..inputs(now) };

        let d = p.step(&mut state, &no_tray(REQUIRED_AT + HOUR));
        assert_eq!((d.action, d.surface), (Action::Notify, Surface::Notification));
        let d = p.step(&mut state, &no_tray(due - 10 * MINUTE));
        assert_eq!((d.action, d.surface), (Action::FinalWarning { restart_at: due }, Surface::Notification));
        let d = p.step(&mut state, &no_tray(due + 6 * MINUTE));
        assert_eq!((d.action, d.surface), (Action::ForceRestart, Surface::Notification));
        assert_eq!(p.step(&mut RestartState::new(REQUIRED_AT), &inputs(REQUIRED_AT + HOUR)).surface, Surface::Tray);
    }

    /// An excluded host gets nothing, however late: no prompt, no quiet restart, no forced restart.
    #[test]
    fn a_host_in_an_excluded_group_is_never_prompted_or_restarted() {
        let p = policy();
        for group in ["servers", "Meeting-Rooms"] {
            let mut state = RestartState::new(REQUIRED_AT);
            for (now, minute, idle) in [(REQUIRED_AT + HOUR, DAYTIME, false), (REQUIRED_AT + HOUR, NIGHT, true), (deadline() - 10 * MINUTE, DAYTIME, false), (deadline() + 10 * MINUTE, DAYTIME, false), (deadline() + 2 * DAY, NIGHT, true)] {
                let input = Inputs { host_groups: vec![group.to_string()], local_minute_of_day: minute, idle, ..inputs(now) };
                assert_eq!(p.step(&mut state, &input).action, Action::Nothing, "{group} at {now}");
            }
            assert_eq!(state, RestartState::new(REQUIRED_AT), "nothing is remembered for a host that is left alone");
        }
        assert!(!p.is_excluded(&["laptops".to_string()]));
        assert!(!p.is_excluded(&[]));
    }

    /// "Tonight" waits for quiet hours to open, or for them to close if the person is already in them.
    #[test]
    fn tonight_waits_for_quiet_hours_and_never_past_the_final_warning() {
        let p = policy();
        let now = REQUIRED_AT;
        let mut state = RestartState::new(REQUIRED_AT);

        assert_eq!(p.snooze(&mut state, Snooze::Tonight, now, DAYTIME), now + 8 * HOUR, "14:00 to 22:00");
        assert_eq!(p.snooze(&mut state, Snooze::Tonight, now, 23 * 60), now + 6 * HOUR, "23:00 to the 05:00 close");
        assert_eq!(p.snooze(&mut state, Snooze::OneHour, now, DAYTIME), now + HOUR);
        // Snoozed, a prompt waits; a quiet restart does not.
        assert_eq!(p.step(&mut state, &inputs(now + 10 * MINUTE)).action, Action::Nothing);
        let quiet = Inputs { idle: true, local_minute_of_day: NIGHT, ..inputs(now + 10 * MINUTE) };
        assert_eq!(p.step(&mut state, &quiet).action, Action::RestartQuietly);
    }

    #[test]
    fn the_report_carries_what_the_server_will_be_told() {
        let p = policy();
        let mut state = RestartState::new(REQUIRED_AT);
        p.snooze(&mut state, Snooze::OneHour, REQUIRED_AT, DAYTIME);
        p.request_busy_extension(&mut state, REQUIRED_AT + HOUR).unwrap();

        let report = p.report(&state);

        assert_eq!(report, RestartReport { required_at: REQUIRED_AT, deadline_at: REQUIRED_AT + 4 * DAY, method: None, snoozes_used: 1, extension_used: true, call_grace_used: false });
        let json = serde_json::to_value(&report).unwrap();
        assert_eq!(json["method"], serde_json::Value::Null);
    }

    fn advance_notice(hours: u32) -> RestartPolicy {
        RestartPolicy { treatment: Treatment::AdvanceNotice, advance_notice_hours: hours, deadline_hours: 7 * 24, ..policy() }
    }

    /// The one early notice comes `advance_notice_hours` before the deadline, whether or not the reminders are snoozed,
    /// and only once.
    #[test]
    fn an_advance_notice_host_gets_one_heads_up_before_the_deadline_even_when_snoozed() {
        let p = advance_notice(24);
        let mut state = RestartState::new(REQUIRED_AT);
        let due = p.deadline(&state);
        p.snooze(&mut state, Snooze::FourHours, due - 25 * HOUR, DAYTIME);

        assert_eq!(p.step(&mut state, &inputs(due - 24 * HOUR - MINUTE)).action, Action::Nothing, "snoozed, and not yet in the window");
        assert_eq!(p.step(&mut state, &inputs(due - 24 * HOUR)).action, Action::HeadsUp, "in the window, snooze or not");
        assert!(state.heads_up_sent);
        assert_eq!(p.step(&mut state, &inputs(due - 20 * HOUR)).action, Action::Notify, "an ordinary reminder after, not another heads-up");
        let mut later = RestartState::new(REQUIRED_AT);
        later.heads_up_sent = true;
        assert_ne!(p.step(&mut later, &inputs(due - 23 * HOUR)).action, Action::HeadsUp);
    }

    #[test]
    fn there_is_no_heads_up_for_a_standard_host_or_one_with_no_notice_hours() {
        for p in [policy(), advance_notice(0)] {
            let mut state = RestartState::new(REQUIRED_AT);
            let due = p.deadline(&state);
            assert_ne!(p.step(&mut state, &inputs(due - HOUR)).action, Action::HeadsUp);
            assert!(!state.heads_up_sent);
        }
    }

    /// The time an advance-notice host was told is the time: nothing beats it, least of all a silent restart overnight.
    #[test]
    fn an_advance_notice_host_is_never_restarted_quietly_before_its_time() {
        let p = advance_notice(24);
        let mut state = RestartState::new(REQUIRED_AT);
        let at_night = Inputs { local_minute_of_day: NIGHT, idle: true, ..inputs(REQUIRED_AT + HOUR) };

        assert_eq!(p.step(&mut state, &at_night).action, Action::Notify);
        assert_eq!(state.restart_issued, None);
        assert_eq!(policy().step(&mut RestartState::new(REQUIRED_AT), &at_night).action, Action::RestartQuietly, "a standard host still is");
    }

    #[test]
    fn an_advance_notice_host_still_gets_the_warning_the_countdown_and_the_forced_restart_at_the_announced_time() {
        let p = advance_notice(24);
        let mut state = RestartState::new(REQUIRED_AT);
        let due = p.deadline(&state);

        assert_eq!(due, REQUIRED_AT + 7 * DAY, "the department's own deadline");
        assert_eq!(p.restart_time(&state), due, "the countdown runs before the deadline, not after it");
        assert!(matches!(p.step(&mut state, &inputs(due - 10 * MINUTE)).action, Action::FinalWarning { .. }));
        assert!(matches!(p.step(&mut state, &inputs(due - 3 * MINUTE)).action, Action::Countdown { .. }));
        assert_eq!(p.step(&mut state, &inputs(due)).action, Action::ForceRestart);
    }

    #[test]
    fn an_exempt_host_is_never_prompted_or_restarted() {
        let p = RestartPolicy { treatment: Treatment::Exempt, ..policy() };
        let mut state = RestartState::new(REQUIRED_AT);
        let due = p.deadline(&state);

        for (now, minute, idle) in [(REQUIRED_AT + HOUR, DAYTIME, false), (REQUIRED_AT + HOUR, NIGHT, true), (due - 10 * MINUTE, DAYTIME, false), (due + DAY, DAYTIME, false)] {
            let input = Inputs { local_minute_of_day: minute, idle, ..inputs(now) };
            assert_eq!(p.step(&mut state, &input).action, Action::Nothing);
        }
        assert_eq!(state, RestartState::new(REQUIRED_AT));
    }

    #[test]
    fn the_treatment_words_the_server_sends_are_read() {
        assert_eq!(Treatment::parse("standard"), Treatment::Standard);
        assert_eq!(Treatment::parse("advance-notice"), Treatment::AdvanceNotice);
        assert_eq!(Treatment::parse("exempt"), Treatment::Exempt);
        assert_eq!(Treatment::parse("something new"), Treatment::Standard, "an unknown word is the standard policy, never a skip");
    }

    /// One hour in total: a notice at the start, the final warning at T-30, the countdown from T-5, the restart at T.
    #[test]
    fn an_hour_in_total_with_a_30_minute_warning_and_a_5_minute_countdown_before_the_restart() {
        let p = RestartPolicy { deadline_hours: 1, final_warning_minutes: 30, countdown_minutes: 5, ..policy() };
        let mut state = RestartState::new(REQUIRED_AT);
        let t = |minutes: i64| inputs(REQUIRED_AT + minutes * MINUTE);

        assert_eq!(p.step(&mut state, &t(0)).action, Action::Notify, "the notice");
        assert_eq!(p.step(&mut state, &t(29)).action, Action::Nothing, "reminded recently");
        assert_eq!(p.step(&mut state, &t(30)).action, Action::FinalWarning { restart_at: REQUIRED_AT + HOUR });
        assert_eq!(p.step(&mut state, &t(54)).action, Action::FinalWarning { restart_at: REQUIRED_AT + HOUR });
        assert_eq!(p.step(&mut state, &t(55)).action, Action::Countdown { restart_at: REQUIRED_AT + HOUR });
        assert_eq!(p.step(&mut state, &t(59)).action, Action::Countdown { restart_at: REQUIRED_AT + HOUR });
        assert_eq!(p.step(&mut state, &t(60)).action, Action::ForceRestart);
        assert_eq!(p.restart_time(&RestartState::new(REQUIRED_AT)), REQUIRED_AT + HOUR);
    }

    /// A final warning shorter than the countdown has no phase of its own: the countdown starts first.
    #[test]
    fn a_final_warning_shorter_than_the_countdown_is_simply_skipped() {
        let p = RestartPolicy { deadline_hours: 1, final_warning_minutes: 5, countdown_minutes: 10, ..policy() };
        let mut state = RestartState::new(REQUIRED_AT);
        p.step(&mut state, &inputs(REQUIRED_AT));
        assert_eq!(p.step(&mut state, &inputs(REQUIRED_AT + 49 * MINUTE)).action, Action::Nothing);
        assert_eq!(p.step(&mut state, &inputs(REQUIRED_AT + 50 * MINUTE)).action, Action::Countdown { restart_at: REQUIRED_AT + HOUR });
    }

    fn urgent_policy() -> RestartPolicy {
        RestartPolicy { urgent: true, ..policy() }
    }

    /// Urgent from the start: the notice at once, the final warning at 30, the countdown at 55 and the restart at 60 minutes,
    /// whatever the settings say (72 hours, 30 minutes, 5 minutes here).
    #[test]
    fn urgent_from_the_start_is_0_30_55_60() {
        let p = urgent_policy();
        let mut state = RestartState::new(REQUIRED_AT);
        let t = |minutes: i64| inputs(REQUIRED_AT + minutes * MINUTE);

        assert_eq!(p.step(&mut state, &t(0)).action, Action::Notify);
        assert_eq!(state.urgent_since, Some(REQUIRED_AT));
        assert_eq!(p.step(&mut state, &t(29)).action, Action::Nothing);
        assert_eq!(p.step(&mut state, &t(30)).action, Action::FinalWarning { restart_at: REQUIRED_AT + HOUR });
        assert_eq!(p.step(&mut state, &t(54)).action, Action::FinalWarning { restart_at: REQUIRED_AT + HOUR });
        assert_eq!(p.step(&mut state, &t(55)).action, Action::Countdown { restart_at: REQUIRED_AT + HOUR });
        assert_eq!(p.step(&mut state, &t(60)).action, Action::ForceRestart);
        assert_eq!(p.restart_time(&state), REQUIRED_AT + HOUR);
        assert_eq!(p.report(&state).deadline_at, REQUIRED_AT + HOUR);
    }

    /// A cycle that turns urgent part-way gets the whole hour from that moment, never an immediate restart.
    #[test]
    fn turning_urgent_three_hours_into_a_regular_cycle_gives_a_full_hour_from_then() {
        let regular = policy();
        let urgent = urgent_policy();
        let mut state = RestartState::new(REQUIRED_AT);
        let later = REQUIRED_AT + 3 * HOUR;

        assert_eq!(regular.step(&mut state, &inputs(REQUIRED_AT)).action, Action::Notify);
        assert_eq!(regular.step(&mut state, &inputs(later - MINUTE)).action, Action::Notify);
        assert_eq!(state.urgent_since, None);

        assert_eq!(urgent.step(&mut state, &inputs(later)).action, Action::Notify, "the notice at once, not a restart");
        assert_eq!(state.urgent_since, Some(later));
        assert_eq!(urgent.step(&mut state, &inputs(later + 29 * MINUTE)).action, Action::Nothing);
        assert_eq!(urgent.step(&mut state, &inputs(later + 30 * MINUTE)).action, Action::FinalWarning { restart_at: later + HOUR });
        assert_eq!(urgent.step(&mut state, &inputs(later + 55 * MINUTE)).action, Action::Countdown { restart_at: later + HOUR });
        assert_eq!(urgent.step(&mut state, &inputs(later + 60 * MINUTE)).action, Action::ForceRestart);
    }

    /// The PC caught up: the cycle is on the regular schedule again, and urgency coming back starts a new hour.
    #[test]
    fn urgent_ending_goes_back_to_the_regular_schedule() {
        let regular = policy();
        let urgent = urgent_policy();
        let mut state = RestartState::new(REQUIRED_AT);

        urgent.step(&mut state, &inputs(REQUIRED_AT));
        assert_eq!(urgent.step(&mut state, &inputs(REQUIRED_AT + 40 * MINUTE)).action, Action::FinalWarning { restart_at: REQUIRED_AT + HOUR });
        assert_eq!(regular.step(&mut state, &inputs(REQUIRED_AT + 41 * MINUTE)).action, Action::Nothing, "72 hours, not 60 minutes");
        assert_eq!(state.urgent_since, None);
        assert_eq!(regular.restart_time(&state), REQUIRED_AT + 3 * DAY);
        assert_eq!(regular.step(&mut state, &inputs(REQUIRED_AT + HOUR)).action, Action::Notify, "an ordinary hourly reminder, not a restart");

        let back = REQUIRED_AT + 2 * HOUR;
        urgent.step(&mut state, &inputs(back));
        assert_eq!(state.urgent_since, Some(back));
        assert_eq!(urgent.restart_time(&state), back + HOUR);
    }

    #[test]
    fn urgent_is_never_later_than_the_regular_deadline() {
        let p = RestartPolicy { urgent: true, deadline_hours: 1, ..policy() };
        let mut state = RestartState::new(REQUIRED_AT);
        // Urgency seen 30 minutes into a 1-hour regular cycle: its own hour would end at 90 minutes, the regular one at 60.
        p.step(&mut state, &inputs(REQUIRED_AT + 30 * MINUTE));
        assert_eq!(p.restart_time(&state), REQUIRED_AT + HOUR);
        assert_eq!(p.step(&mut state, &inputs(REQUIRED_AT + HOUR)).action, Action::ForceRestart);
    }

    /// No snooze (even one taken before), no extension, and no call hold while urgent.
    #[test]
    fn no_snooze_extension_or_call_hold_while_urgent() {
        let p = urgent_policy();
        let mut state = RestartState::new(REQUIRED_AT);
        // A snooze taken on the regular schedule before it turned urgent does not silence it.
        state.snoozed_until = Some(REQUIRED_AT + 5 * HOUR);
        assert_eq!(p.step(&mut state, &inputs(REQUIRED_AT)).action, Action::Notify);

        assert_eq!(p.snooze(&mut state, Snooze::FourHours, REQUIRED_AT + MINUTE, DAYTIME), REQUIRED_AT + MINUTE);
        assert_eq!((state.snoozes_used, state.snoozed_until), (0, None), "a stale snooze request changes nothing, and urgency cleared the old one");
        assert_eq!(p.request_busy_extension(&mut state, REQUIRED_AT + MINUTE), Err(ExtensionRefused::NotOffered));
        assert!(!state.extension_used);

        let in_call = |minutes: i64| Inputs { in_call_or_presenting: true, ..inputs(REQUIRED_AT + minutes * MINUTE) };
        assert_eq!(p.step(&mut state, &in_call(55)).action, Action::Countdown { restart_at: REQUIRED_AT + HOUR }, "no grace in a call");
        assert!(!state.call_grace_used);
        assert_eq!(p.step(&mut state, &in_call(60)).action, Action::ForceRestart);
    }

    #[test]
    fn the_quiet_restart_still_comes_sooner_when_urgent() {
        let p = urgent_policy();
        let mut state = RestartState::new(REQUIRED_AT);
        let at_night = Inputs { local_minute_of_day: NIGHT, idle: true, ..inputs(REQUIRED_AT + 10 * MINUTE) };
        assert_eq!(p.step(&mut state, &at_night).action, Action::RestartQuietly);
    }

    /// An exempt host is left alone, urgent or not (the server also never sets it, and the agent checks again).
    #[test]
    fn an_exempt_host_stays_alone_even_if_marked_urgent() {
        let p = RestartPolicy { urgent: true, treatment: Treatment::Exempt, ..policy() };
        let mut state = RestartState::new(REQUIRED_AT);
        assert_eq!(p.step(&mut state, &inputs(REQUIRED_AT + 2 * HOUR)).action, Action::Nothing);
    }
}
