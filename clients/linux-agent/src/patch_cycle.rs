use std::time::Duration;

use crate::dialogs::{self, ConfirmChoice};
use crate::logging;
use crate::policy::PatchingPolicy;
use crate::queue::{Plan, PlannedApp, RequestHandler};
use crate::retry_state::RetryList;
use crate::running_apps;
use crate::schedule::{self, ScheduleState};
use crate::status::{AgentStatus, StatusReporter};

/// How much notice an automatic start gives, *in total* — the "no delays left" dialog is part of
/// it rather than something served before it, so a host nobody is sitting at waits five minutes
/// from that dialog appearing to patching starting, not five plus however long the dialog stood
/// there. `confirm_or_delay` measures what the dialog used and hands `execute` the remainder.
pub const WARNING_PERIOD: Duration = Duration::from_secs(5 * 60);

/// The shortest remainder still worth waiting out — see `remaining_warning`.
const MINIMUM_WARNING: Duration = Duration::from_secs(30);

/// What is left of the notice after the "no delays left" dialog has stood there for `stood_for`.
/// This is the rule that keeps an automatic start's warning five minutes *in total* rather than
/// five on top of however long that dialog was up, so somebody who reads it and clicks OK still
/// gets the rest of the period to save their work and a host with nobody at it waits five minutes
/// rather than ten.
///
/// A remainder under `MINIMUM_WARNING` comes back as none at all: when the dialog runs the period
/// out on its own the leftover is a second or two of rounding, and a notification promising "1
/// minute" that is really four seconds says less than saying nothing. Kept identical in the other
/// two agents.
fn remaining_warning(stood_for: Duration) -> Duration {
    let remaining = WARNING_PERIOD.saturating_sub(stood_for);
    if remaining < MINIMUM_WARNING {
        Duration::ZERO
    } else {
        remaining
    }
}

/// How a cycle presents itself.
///
/// The macOS agent has only the interactive shape, because its scheduler only ever runs inside a
/// logged-in user's session. Linux needs both: a graphical desktop gets the same confirm / warn /
/// progress flow every other platform gets, and a server — where there is no session, no display,
/// and nobody to ask — gets the same patching with none of it. See `run_unattended`.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum Presentation {
    Interactive { warning: Duration },
    Unattended,
    /// A forced run that is only software titles ("Run now" on an install or uninstall): no
    /// warning, no notifications and no progress, exactly as the root service's timer check-in
    /// would have run it — see `forced`. The menu still goes back to idle at the end.
    Silent,
}

impl Presentation {
    fn is_interactive(self) -> bool {
        matches!(self, Presentation::Interactive { .. })
    }

    /// How much notice this cycle gives before it starts. Zero for an unattended run, which has
    /// nobody to warn — see `run_unattended`.
    fn warning(self) -> Duration {
        match self {
            Presentation::Interactive { warning } => warning,
            Presentation::Unattended | Presentation::Silent => Duration::ZERO,
        }
    }

    /// Whether the progress window and the menu's progress line follow each step. Not for a silent
    /// run; an unattended one passes a reporter that goes nowhere anyway.
    fn shows_progress(self) -> bool {
        !matches!(self, Presentation::Silent)
    }

    fn notify(self, message: &str) {
        if self.is_interactive() {
            dialogs::notify("Kintsugi Patching", message);
        }
    }
}

/// Fetches the current work list. On the per-user side this is a `queue::RequestKind::Plan`
/// round-trip to the root service; on the root side the very same call runs inline. Either way
/// it is kept separate from, and always run *before*, any dialog — a confirm prompt (or the "no
/// delays left" acknowledgement) has no business appearing if the server can't even be reached to
/// say whether there's anything to patch, or if it says there isn't.
fn plan(handler: &mut impl RequestHandler) -> anyhow::Result<Plan> {
    handler.plan()
}

/// Runs one full due patch cycle: check what's actually pending, confirm (or delay) only if
/// there's real work, a 5-minute warning unless the user asked for patching to start now,
/// applications, then the OS if an update is available — in that order, per the policy. `report` is how the notification area (which this module knows
/// nothing about) is kept in sync with what's happening.
///
/// Returns without doing anything destructive if the server can't be reached, if there's nothing
/// to patch, or if the user chooses to delay — in every case, the next poll tick (or the next due
/// time) picks it back up; none of these are treated as failures.
pub fn run(handler: &mut impl RequestHandler, policy: &PatchingPolicy, state: &mut ScheduleState, report: &StatusReporter) {
    let work = match plan(handler) {
        Ok(work) => work,
        Err(err) => {
            // Deliberately no dialog and no state change here: the server being briefly
            // unreachable (a deploy, a network blip) isn't something the user needs to be
            // interrupted about, and it costs nothing to just try again at the next poll tick.
            logging::warn(&format!("could not check for pending patches, will retry at the next check: {err:#}"));
            return;
        }
    };
    let work = work.without_actions();

    // Whatever nobody has open is patched before anybody is asked anything — see `running_apps`.
    // Only what is open, and the OS update (which on most distributions pulls in a kernel and
    // wants a reboot), is left for the prompt; when that is nothing, the cycle completes without
    // one. The re-check is the root service's answer from the plan, since this process cannot read
    // another user's `/proc/<pid>/root` — see `PlannedApp::open`.
    // Only on a cycle's first ask. After a Delay or an unanswered prompt this runs again every delay
    // period, and an application that failed while shut would be patched, and reported failed,
    // each time: the repetition `SilentAttempts` exists to stop. What closes later is the silent
    // pass's; what is shut here goes to the prompt, as every row did before.
    let first_ask = !state.has_been_delayed();
    let work = if first_ask { patch_shut_applications(handler, work, report, &|app| app.open, &mut |_| {}) } else { work };

    // An open application is left to the silent pass, which patches it the hour it is shut, until one has
    // waited `schedule::OPEN_APP_GRACE_SECS`. Once anything is worth a question, it names every open one.
    // Unlike the other two agents, any pending OS update is asked about: apt and dnf only say a reboot is
    // needed after the install, so there is no telling the quiet ones apart beforehand.
    let waited_out = first_ask && state.open_apps_waited_out(&work.app_names(), schedule::now_epoch());
    if work.is_empty() || !(waited_out || work.os_update_available || !first_ask) {
        if work.is_empty() {
            logging::info("nothing left to patch that needs asking about at this check");
        } else {
            logging::info(&format!("not asking yet: {} open, and the silent pass patches each once it is shut", work.app_names().join(", ")));
        }
        state.register_completed(policy);
        report(AgentStatus::Idle { next_due_epoch: state.next_due_epoch() });
        return;
    }

    let warning = match confirm_or_delay(policy, state, &work.app_names(), work.os_update_available, report) {
        Ok(Decision::PatchNow) => Duration::ZERO,
        Ok(Decision::ProceedAfterWarning { remaining }) => remaining,
        // Both delaying answers stop here: `confirm_or_delay` has already moved the due time, and
        // the next tick picks the cycle back up — at once for an unanswered dialog, a delay period
        // later for an explicit "Delay".
        Ok(Decision::Delayed) | Ok(Decision::Unanswered) => return,
        Err(err) => {
            // Unlike macOS, where `osascript` is part of the operating system and a failure here
            // really does mean something is wrong, a Linux desktop may simply have no zenity or
            // kdialog installed. Proceeding is the right call: the policy says this host is due,
            // the user has been notified as far as this host is able to notify them, and refusing
            // to patch forever because a dialog program is missing would leave the machine
            // permanently unpatched — the one outcome worse than patching unannounced.
            logging::warn(&format!("could not show the patching confirmation dialog, proceeding without it: {err:#}"));
            WARNING_PERIOD
        }
    };

    execute(handler, policy, state, work, report, Presentation::Interactive { warning }, true);
}

/// The root check-in's silent pass: patches every pending application nobody has open, with
/// nothing shown anywhere, and leaves everything else for the next due cycle's prompt. Called from
/// `main::patch_shut_applications_silently` after every timer check-in, whether or not anybody is
/// logged in; on a host nobody is logged in to, `run_unattended` deals with whatever was open once
/// the cycle is due.
///
/// What it does not do is as deliberate as what it does:
///
/// - **No OS update.** It pulls in kernels and wants reboots; it stays with the due cycle and its
///   prompt (or, with nobody logged in, with `run_unattended`).
/// - **No `register_completed`.** This patches what happened to be shut, not the host. Counting it
///   as the cycle would push the prompt for whatever *is* open a whole interval out.
/// - **Failures are reported, not shown.** `ServiceHandler::patch_application` reports to the
///   server exactly as for a prompted cycle; nothing is put on anybody's screen about work nobody
///   asked for.
///
/// Kept identical in the other two agents, though on macOS it runs in the per-user process,
/// because Homebrew refuses to run as root — see "Patching what nobody has open" in
/// `clients/CLAUDE.md`.
///
/// `apps` is the root service's own plan without the OS update check (`ServiceHandler::planned_apps`),
/// and `signatures` the signature over each one's script or command by application name, which
/// `PlannedApp` deliberately never carries (see `queue::PlannedApp`).
pub fn run_silent(
    handler: &mut impl RequestHandler,
    apps: Vec<PlannedApp>,
    signatures: &std::collections::HashMap<String, String>,
    attempts_path: &std::path::Path,
) {
    let signature = |app: &PlannedApp| signatures.get(&app.application_name).map(String::as_str);
    // A row already tried at this target is the due cycle's — see `running_apps::SilentAttempts`.
    let mut attempts = running_apps::SilentAttempts::load(attempts_path);
    attempts.retain_pending(apps.iter().map(|app| (app.application_name.as_str(), app.latest_version.as_deref())));
    let now = schedule::now_epoch();
    let (tried, apps): (Vec<_>, Vec<_>) = apps
        .into_iter()
        .partition(|app| attempts.already_tried(&app.application_name, app.latest_version.as_deref(), signature(app), now));
    if !tried.is_empty() {
        logging::info(&format!(
            "already tried by an earlier silent pass, so left for the next patch cycle: {}",
            tried.iter().map(|app| app.application_name.as_str()).collect::<Vec<_>>().join(", ")
        ));
    }
    let work = Plan { apps, os_update_available: false };
    if work.is_empty() {
        attempts.save(attempts_path);
        return;
    }

    // Re-checked from /proc immediately before each application, because one upgrade can take
    // minutes and the next application may have been opened in the meantime.
    let left = patch_shut_applications(
        handler,
        work,
        &|_| {},
        &|app| running_apps::is_open_now(app.application_identifier.as_deref()),
        // Saved before each attempt rather than once at the end, so a pass cut short still
        // remembers what it started.
        &mut |app| {
            attempts.record(&app.application_name, app.latest_version.as_deref(), signature(app), schedule::now_epoch());
            attempts.save(attempts_path);
        },
    );
    attempts.save(attempts_path);
    if !left.apps.is_empty() {
        logging::info(&format!("left for the next patch cycle because they are open: {}", left.app_names().join(", ")));
    }
}

/// Patches every application in `work` the plan found shut, silently, and returns `work` with
/// only what is left: the applications that were open (or might have been — `running_apps`
/// answers "could not tell" as open) and the OS update, untouched.
///
/// `still_open` is asked again immediately before each application's turn; an application opened
/// since the plan goes to the prompt with the ones that were open all along. The menu is told, as
/// `PatchingInBackground`, but the progress window stays shut and no notification is posted.
fn patch_shut_applications(
    handler: &mut impl RequestHandler,
    work: Plan,
    report: &StatusReporter,
    still_open: &dyn Fn(&PlannedApp) -> Option<bool>,
    // Told of every application about to be attempted — the silent pass's `SilentAttempts::record`.
    attempted: &mut dyn FnMut(&PlannedApp),
) -> Plan {
    let Plan { apps, os_update_available } = work;
    let (shut, mut open) = running_apps::partition(apps, |app| app.open);

    for app in shut {
        if still_open(&app) != Some(false) {
            logging::info(&format!("{} was opened before its turn; leaving it for the prompt", app.application_name));
            open.push(app);
            continue;
        }
        report(AgentStatus::PatchingInBackground { current: app.application_name.clone() });
        logging::info(&format!("{} is not open, so patching it without asking", app.application_name));
        attempted(&app);
        match handler.patch_application(&app.application_name) {
            Ok(()) => logging::info(&format!("patched {} successfully", app.application_name)),
            Err(err) => logging::error(&format!("failed to patch {}: {err:#}", app.application_name)),
        }
    }

    Plan { apps: open, os_update_available }
}

/// The notification area's "Patch Now" item: skips the confirm/delay decision altogether, since
/// asking whether to delay makes no sense when the user just explicitly asked to patch right now,
/// and goes straight into patching once it's confirmed there's actually something to do. It also
/// skips the 5-minute warning, for the reason [`Decision`] gives — the same reason the dialog's
/// own "Patch Now" button does.
pub fn run_now(handler: &mut impl RequestHandler, policy: &PatchingPolicy, state: &mut ScheduleState, report: &StatusReporter) {
    logging::info("Patch Now triggered manually from the notification area");

    let work = match plan(handler) {
        Ok(work) => work,
        Err(err) => {
            logging::warn(&format!("could not check for pending patches: {err:#}"));
            dialogs::notify("Kintsugi Patching", "Could not check for updates — is the server reachable?");
            return;
        }
    };
    let work = work.without_actions();

    if work.is_empty() {
        dialogs::notify("Kintsugi Patching", "Nothing to patch right now.");
        state.register_completed(policy);
        report(AgentStatus::Idle { next_due_epoch: state.next_due_epoch() });
        return;
    }

    // The one cycle that says how it went: somebody clicked for it and is waiting to hear.
    let (succeeded, failed) = execute(handler, policy, state, work, report, Presentation::Interactive { warning: Duration::ZERO }, true);
    dialogs::notify("Kintsugi Patching", &summary(succeeded, failed));
}

/// The root service's own cycle, for a host with nobody logged in to run the per-user half.
///
/// This has no counterpart on macOS or Windows, and it exists because of what a Linux fleet
/// actually looks like: on those platforms a managed host is somebody's desktop, and putting the
/// schedule in the per-user process costs nothing. Here most managed hosts are servers with no
/// graphical session at all, so the same design would mean the majority of the fleet silently
/// never patched — the exact class of quiet no-op this system is built to prevent.
///
/// Everything the interactive path does *for the user's benefit* is dropped rather than faked:
/// there is no confirmation (nobody to ask), no delay (a delay is a person asking for more time),
/// and no five-minute warning (nobody to warn). The policy's interval still governs when this
/// runs, and the same signed scripts still do the work.
///
/// Only ever called when no per-user agent has recently claimed this host — see
/// `main::run_daemon`.
pub fn run_unattended(handler: &mut impl RequestHandler, policy: &PatchingPolicy, state: &mut ScheduleState) {
    if !state.is_due() {
        return;
    }

    let work = match plan(handler) {
        Ok(work) => work,
        Err(err) => {
            logging::warn(&format!("could not check for pending patches, will retry at the next check-in: {err:#}"));
            return;
        }
    };
    // Software titles are acted on by this same check-in's own pass instead
    // (`upgrade::act_on_assigned`), which runs after this one.
    let work = work.without_actions();

    if work.is_empty() {
        logging::info("nothing to patch at this check");
        state.register_completed(policy);
        return;
    }

    logging::info(&format!(
        "no per-user agent is running on this host; patching unattended ({} application(s), os_update_available={})",
        work.apps.len(),
        work.os_update_available
    ));

    execute(handler, policy, state, work, &|_| {}, Presentation::Unattended, true);
}

/// An administrator's "patch this now" on a host somebody is logged in to — see
/// `forced_patch_run::spawn_poller` and `queue::RequestKind::ForcedPatchRuns`. This is the
/// emergency path: a named application is patched at the next poll rather than at this host's next
/// scheduled cycle.
///
/// It is a third entry point rather than a flag on one of the others, because it answers the
/// confirm/delay question and the warning question differently from all of them:
///
/// - **No confirm/delay dialog.** That dialog exists to let the person at the desk move an
///   *automatic* cycle out of the way. An administrator forcing a run has already decided the
///   emergency outranks the interruption, so offering "Delay" would be offering something the
///   answer to has already been given.
/// - **The full five-minute warning, all the same.** `run_now` skips it because the click came from
///   the very person the interruption falls on (see [`Decision`]); that reasoning does not hold
///   here, where the person deciding is somewhere else entirely. So the host gets the same notice a
///   scheduled cycle gives — "Patching will begin in 5 minutes. Please save your work." — with
///   nothing to click.
/// - **The schedule is not touched.** A forced run patches one application; the scheduled cycle
///   patches everything. Registering this as a completed cycle would push the real one a whole
///   interval into the future, so an emergency patch would silently cost this host its next
///   ordinary one. `execute`'s `reschedule` argument is what says so.
///
/// Kept identical in the other two agents.
pub fn run_forced(
    handler: &mut impl RequestHandler,
    policy: &PatchingPolicy,
    state: &mut ScheduleState,
    report: &StatusReporter,
    application_names: &[String],
) {
    forced(handler, policy, state, report, Presentation::Interactive { warning: WARNING_PERIOD }, application_names);
}

/// A failed patch whose backoff is over (`retry_state`), retried on the agent's own decision —
/// `run_forced` with nothing shown. The administrator's version of this notice exists because the
/// interruption was *chosen*; a retry is nobody's choice, and when the application is shut there is
/// nothing to save and nothing that closes, so a "patching will begin in 5 minutes" three times a day
/// for an application that keeps failing only teaches people to ignore it. The failure is already
/// with the server (Failed Updates, Patch Health), which is where somebody is meant to see it.
///
/// An application that is open now is not touched, and its entry is dropped: the scheduled cycle asks
/// about it in the ordinary way, with the confirm dialog. Waiting here for it to close would ask what
/// is pending every 15 minutes for as long as it stayed open (on Windows that is a Windows Update
/// search each time). The operating system update is never part of a retry (`narrowed_to`).
///
/// Kept identical in the other two agents.
pub fn run_retry(
    handler: &mut impl RequestHandler,
    policy: &PatchingPolicy,
    state: &mut ScheduleState,
    report: &StatusReporter,
    application_names: &[String],
) {
    let work = match plan(handler) {
        Ok(work) => work,
        Err(err) => {
            // The entries are still there; wait before asking again (see `RetryList::defer`).
            logging::warn(&format!("could not check what to retry, will try again later: {err:#}"));
            state.retries_mut().defer(application_names, schedule::now_epoch());
            return;
        }
    };

    let RetryWork { shut, open, missing } = split_for_retry(work, application_names);
    state.retries_mut().forget(&missing);
    state.retries_mut().forget(&open);

    if shut.is_empty() {
        logging::info("nothing to retry quietly right now");
        return;
    }

    // No warning, no notifications and no progress: see above.
    execute(handler, policy, state, shut, report, Presentation::Silent, false);
}

/// What a retry may do and what it must leave alone — see `run_retry`.
struct RetryWork {
    /// The named applications the root service found shut: patched now, without anybody seeing it.
    shut: Plan,
    /// The named applications that are open, or that the service could not tell about (which counts
    /// as open, as everywhere): left for the scheduled cycle.
    open: Vec<String>,
    /// Named applications that are no longer on the work list (current already, or their script is
    /// unsigned): nothing left to retry, so they are forgotten, as `forced` does.
    missing: Vec<String>,
}

fn split_for_retry(work: Plan, application_names: &[String]) -> RetryWork {
    let work = work.narrowed_to(application_names);
    let missing = application_names.iter().filter(|name| !work.apps.iter().any(|app| app.application_name.eq_ignore_ascii_case(name))).cloned().collect();
    let (shut, open) = running_apps::partition(work.apps, |app| app.open);
    RetryWork {
        shut: Plan { apps: shut, os_update_available: false },
        open: open.into_iter().map(|app| app.application_name).collect(),
        missing,
    }
}

/// `run_forced` for a server with nobody logged in — the same instruction reaching this host
/// through `main::patch_unattended_if_nobody_is_logged_in` instead of through the queue.
///
/// The five-minute notice is dropped rather than served to nobody, exactly as `run_unattended`
/// drops it: the wait exists so a person can save their work, and sleeping five minutes on a
/// headless server only delays the emergency it was raised for. This is the one place the three
/// agents genuinely diverge on a forced run, and it is the same divergence they already have for a
/// scheduled one.
pub fn run_forced_unattended(
    handler: &mut impl RequestHandler,
    policy: &PatchingPolicy,
    state: &mut ScheduleState,
    application_names: &[String],
) {
    forced(handler, policy, state, &|_| {}, Presentation::Unattended, application_names);
}

fn forced(
    handler: &mut impl RequestHandler,
    policy: &PatchingPolicy,
    state: &mut ScheduleState,
    report: &StatusReporter,
    presentation: Presentation,
    application_names: &[String],
) {
    logging::info(&format!("running a forced patch cycle for: {}", application_names.join(", ")));

    let work = match plan(handler) {
        Ok(work) => work,
        Err(err) => {
            // Nothing is lost by giving up quietly here *except* the instruction itself: the server
            // has already marked it collected, so the next poll will not bring it back. Said at warn
            // level for that reason — this is the one branch where "try again later" is not true and
            // an administrator may be waiting on a patch that is not coming.
            logging::warn(&format!("could not check what to patch for a forced run, so it has been dropped: {err:#}"));
            // For a retry run the entries are still there; wait before asking again (see `RetryList::defer`).
            state.retries_mut().defer(application_names, schedule::now_epoch());
            return;
        }
    };

    let work = work.narrowed_to(application_names);

    // A named application that is not on the work list has nothing left to retry (current already,
    // or its script is unsigned); forgetting it stops a due entry starting an empty run every minute.
    let missing: Vec<String> =
        application_names.iter().filter(|name| !work.apps.iter().any(|app| app.application_name.eq_ignore_ascii_case(name))).cloned().collect();
    state.retries_mut().forget(&missing);

    if work.is_empty() {
        // Not a failure, and deliberately not a notification: the usual cause is that the host is
        // already current on the application, or that its script is unsigned and therefore not
        // runnable at all (`upgrade::is_patchable`). Neither is something to interrupt the person at
        // this desk about for an instruction they did not raise.
        logging::info("forced patch run has nothing to do on this host — nothing patchable matched");
        return;
    }

    // A run that is only software titles is silent: an install or uninstall the administrator
    // assigned is meant to happen as soon as possible with no prompt, exactly as the timer
    // check-in would have done it — "Run now" only brings it forward.
    let presentation = if work.is_only_actions() { Presentation::Silent } else { presentation };

    execute(handler, policy, state, work, report, presentation, false);
}

fn execute(
    handler: &mut impl RequestHandler,
    policy: &PatchingPolicy,
    state: &mut ScheduleState,
    work: Plan,
    report: &StatusReporter,
    presentation: Presentation,
    // Whether finishing counts as this host's scheduled patch cycle. True for the whole-host
    // cycles; false for a forced run, which patches one named application and must not push the
    // real cycle an interval into the future — see `run_forced`.
    reschedule: bool,
) -> (usize, usize) {
    if !presentation.warning().is_zero() {
        let warning = presentation.warning();
        let minutes = (warning.as_secs() + 59) / 60;
        let warning_message =
            format!("Patching will begin in {minutes} minute{}. Please save your work.", if minutes == 1 { "" } else { "s" });
        dialogs::notify("Kintsugi Patching", &warning_message);
        report(AgentStatus::Patching { current: warning_message, completed: 0, total: 0 });
        std::thread::sleep(warning);
    }

    presentation.notify("Patching has started — do not turn off your computer.");
    logging::info("patch cycle starting");

    let (succeeded, failed) = run_patches(handler, work, report, presentation, state.retries_mut());

    // No summary notification here: a failure is already reported to the server, where IT sees it,
    // and "patching complete" tells nobody anything they need. Only `run_now` posts one.
    logging::info(&format!("patch cycle finished: {}", summary(succeeded, failed)));

    if reschedule {
        state.register_completed(policy);
    }
    report(AgentStatus::Idle { next_due_epoch: state.next_due_epoch() });
    (succeeded, failed)
}

/// The notification at the end of a "Patch Now".
fn summary(succeeded: usize, failed: usize) -> String {
    if failed == 0 {
        format!("Patching complete — {succeeded} item(s) updated.")
    } else {
        format!("Patching finished with issues — {succeeded} succeeded, {failed} failed. Check the logs.")
    }
}

/// What the confirm-or-delay dialog settled on.
///
/// Whether the five-minute warning comes first turns on one question: is patching starting because
/// a person just asked for it, or because this host's schedule ran out of patience? The warning is
/// notice before an *automatic* start, so a click on "Patch Now" — which is that notice, given by
/// the very person the interruption falls on — starts patching there and then.
///
/// The two delaying variants differ in what the delay costs. An explicit "Delay" buys a fresh
/// period from now; an unanswered dialog has already spent one waiting for the answer, so it
/// counts down the budget without postponing anything further. Kept identical in the other two
/// agents.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum Decision {
    /// The user clicked "Patch Now": start immediately, with no warning and no further notice.
    PatchNow,
    /// There were no delays left to offer, so the acknowledgement has already been shown and
    /// patching proceeds. `remaining` is what is left of `WARNING_PERIOD` after however long that
    /// dialog stood there, which is what keeps the notice five minutes in total.
    ProceedAfterWarning { remaining: Duration },
    /// The user asked for more time. Nothing happens until the new due time arrives.
    Delayed,
    /// Nobody answered before the dialog gave up. Still a delay — the user was asked and said
    /// nothing — but the cycle is left due at once, so the next poll tick re-asks with the count
    /// decremented, and the budget running out lands on the branch above. See
    /// `ScheduleState::register_unanswered_prompt`.
    Unanswered,
}

impl Decision {
    /// Reads the dialog's answer as a decision. Split out from `confirm_or_delay` — which cannot
    /// be tested without a display — purely so the polarity of a timeout is pinned by a test
    /// rather than by a comment.
    fn from_choice(choice: ConfirmChoice) -> Self {
        match choice {
            // The click *is* the notice the warning exists to give, and it came from the one
            // person the interruption falls on — so patching starts now, as asked.
            ConfirmChoice::PatchNow => Decision::PatchNow,
            ConfirmChoice::Delay => Decision::Delayed,
            ConfirmChoice::TimedOut => Decision::Unanswered,
        }
    }
}

/// Asks whether this cycle proceeds, and on whose say-so — see [`Decision`] for what each answer
/// means and why an unanswered dialog is not a delay.
fn confirm_or_delay(
    policy: &PatchingPolicy,
    state: &mut ScheduleState,
    app_names: &[String],
    os_update_available: bool,
    report: &StatusReporter,
) -> anyhow::Result<Decision> {
    // Either dialog below stands there until it is answered, and the confirm one for a whole
    // delay period — so the menu is told a prompt is up, which greys its "Patch Now" item rather
    // than leaving it offering to ask a question that is on screen being asked. The cycle runs on
    // its own thread (`main::spawn_cycle`), so the scheduler is free to serve the menu meanwhile.
    report(AgentStatus::AwaitingAnswer);

    if !state.can_delay(policy) {
        // This dialog *is* the warning, not a preamble to it: it states the period and stands for
        // as much of it as the user leaves it up, and `execute` waits out whatever `remaining_warning`
        // says is left.
        let shown_at = schedule::now_epoch();
        dialogs::acknowledge(
            &format!(
                "The maximum number of delays has been used. Patching will begin in {} minutes — please save your work.",
                WARNING_PERIOD.as_secs() / 60
            ),
            WARNING_PERIOD.as_secs(),
        )?;
        let stood_for = Duration::from_secs(schedule::now_epoch().saturating_sub(shown_at));
        return Ok(Decision::ProceedAfterWarning { remaining: remaining_warning(stood_for) });
    }

    // Stamped before the dialog rather than after, because how long it stood there is what the
    // delay budget is charged for — including any of it the machine spent asleep.
    let shown_at = schedule::now_epoch();
    let choice = dialogs::confirm_patch(
        &policy.delay_label(),
        state.delays_remaining(policy),
        app_names,
        os_update_available,
        policy.delay_seconds(),
    )?;

    let decision = Decision::from_choice(choice);
    match decision {
        Decision::Delayed => {
            state.register_delay(policy);
            report(AgentStatus::Idle { next_due_epoch: state.next_due_epoch() });
        }
        // Nothing is reported here: the cycle is due again immediately, so the next tick either
        // re-asks or finds the budget gone and proceeds. Telling the menu "next patch due: now"
        // for the few seconds in between would say less than the line already there.
        Decision::Unanswered => state.register_unanswered_prompt(policy, shown_at),
        Decision::PatchNow | Decision::ProceedAfterWarning { .. } => {}
    }

    Ok(decision)
}

/// Applications first, then the OS — per the policy's intent, application updates are the
/// frequent, low-risk case, while an OS update is the more disruptive one (likely to need a
/// restart) best left until everything else is already current. Returns (succeeded, failed)
/// counts across both.
fn run_patches(
    handler: &mut impl RequestHandler,
    work: Plan,
    report: &StatusReporter,
    presentation: Presentation,
    retries: &mut RetryList,
) -> (usize, usize) {
    let Plan { apps, os_update_available } = work;
    let total = apps.len() + usize::from(os_update_available);
    let mut completed = 0;
    let mut succeeded = 0;
    let mut failed = 0;

    for app in &apps {
        let target = match &app.latest_version {
            Some(version) => format!("{} \u{2192} {version}", app.application_name),
            None => app.application_name.clone(),
        };
        presentation.notify(&format!("Patching {target}\n{}", dialogs::progress_bar(completed, total)));
        if presentation.shows_progress() {
            report(AgentStatus::Patching { current: target, completed, total });
        }

        logging::info(&format!("attempting to patch {}", app.application_name));
        // A software title waits longer for its answer than an upgrade — see `run_action`.
        let outcome = if app.action.is_some() {
            handler.run_action(&app.application_name)
        } else {
            handler.patch_application(&app.application_name)
        };
        match outcome {
            Ok(()) => {
                succeeded += 1;
                logging::info(&format!("patched {} successfully", app.application_name));
                retries.record_success(&app.application_name);
            }
            Err(err) => {
                failed += 1;
                logging::error(&format!("failed to patch {}: {err:#}", app.application_name));
                retries.record_failure(&app.application_name, schedule::now_epoch());
            }
        }
        completed += 1;
    }

    if os_update_available {
        let current = "Installing system updates — this may take a while".to_string();
        presentation.notify(&format!("{current}\n{}", dialogs::progress_bar(completed, total)));
        report(AgentStatus::Patching { current, completed, total });

        logging::info("attempting to install OS updates");
        match handler.install_os_updates() {
            Ok(()) => {
                succeeded += 1;
                logging::info("OS updates installed successfully");
            }
            Err(err) => {
                failed += 1;
                logging::error(&format!("could not install OS updates: {err:#}"));
            }
        }
    }

    (succeeded, failed)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_notice_left_up_for_the_whole_period_leaves_nothing_to_wait_out() {
        assert_eq!(remaining_warning(WARNING_PERIOD), Duration::ZERO);
        assert_eq!(remaining_warning(WARNING_PERIOD * 2), Duration::ZERO, "and an overrun is not negative time");
    }

    #[test]
    fn a_notice_read_and_dismissed_leaves_the_rest_of_the_period_to_run() {
        assert_eq!(remaining_warning(Duration::from_secs(60)), WARNING_PERIOD - Duration::from_secs(60));
    }

    /// The common unattended case, where the dialog gives up a moment either side of the period:
    /// what is left is rounding, not notice.
    #[test]
    fn a_remainder_of_a_few_seconds_is_no_remainder_at_all() {
        assert_eq!(remaining_warning(WARNING_PERIOD - Duration::from_secs(5)), Duration::ZERO);
    }

    #[test]
    fn clicking_patch_now_starts_immediately_rather_than_after_the_warning() {
        assert_eq!(Decision::from_choice(ConfirmChoice::PatchNow), Decision::PatchNow);
    }

    /// The dialog's own giveup *is* one delay period, so an unanswered dialog has already spent
    /// the time a delay buys: it counts down the budget and is re-asked at once, rather than
    /// postponing by a second period on top — which is what made the count fall once every two.
    #[test]
    fn an_unanswered_dialog_spends_a_delay_without_postponing_the_cycle_again() {
        assert_eq!(Decision::from_choice(ConfirmChoice::TimedOut), Decision::Unanswered);
    }

    #[test]
    fn clicking_delay_defers_the_cycle() {
        assert_eq!(Decision::from_choice(ConfirmChoice::Delay), Decision::Delayed);
    }
    use crate::queue::PlannedApp;

    /// Stands in for either side of the queue: the tests below care about what a cycle *asks for*
    /// and in what order, which is identical whether the answer comes from a round-trip to the
    /// root service or from running the work inline.
    #[derive(Default)]
    struct RecordingHandler {
        plan: Plan,
        actions: Vec<String>,
        fail_patches: bool,
    }

    impl RequestHandler for RecordingHandler {
        fn plan(&mut self) -> anyhow::Result<Plan> {
            self.actions.push("plan".to_string());
            Ok(self.plan.clone())
        }

        fn patch_application(&mut self, application_name: &str) -> anyhow::Result<()> {
            self.actions.push(format!("patch:{application_name}"));
            if self.fail_patches {
                anyhow::bail!("the upgrade script exited non-zero");
            }
            Ok(())
        }

        fn run_action(&mut self, application_name: &str) -> anyhow::Result<()> {
            self.actions.push(format!("action:{application_name}"));
            Ok(())
        }

        fn install_os_updates(&mut self) -> anyhow::Result<()> {
            self.actions.push("os-update".to_string());
            Ok(())
        }

        fn check_in(&mut self) -> anyhow::Result<String> {
            self.actions.push("check-in".to_string());
            Ok("checked in".to_string())
        }

        fn forced_patch_runs(&mut self) -> anyhow::Result<Vec<crate::forced_patch_run::ForcedPatchRun>> {
            // Never reached from here: a forced run is what *starts* a cycle, so it is collected
            // before `run_forced` is called rather than from inside it. Present for the trait.
            self.actions.push("forced-patch-runs".to_string());
            Ok(Vec::new())
        }
    }

    fn policy() -> PatchingPolicy {
        PatchingPolicy::for_test(1, 1, 3)
    }

    fn scratch_state(name: &str, policy: &PatchingPolicy) -> ScheduleState {
        // Its own directory, because the retry list lives in a file beside the schedule's.
        let dir = std::env::temp_dir().join(format!("kintsugi-patch-cycle-{name}-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        ScheduleState::load_or_default(&dir.join("schedule.json"), policy)
    }

    fn plan_with(apps: &[&str], os_update_available: bool) -> Plan {
        Plan {
            apps: apps
                .iter()
                .map(|name| PlannedApp { application_name: name.to_string(), latest_version: Some("2.0".to_string()), ..Default::default() })
                .collect(),
            os_update_available,
        }
    }

    fn planned(name: &str, open: Option<bool>) -> PlannedApp {
        PlannedApp { application_name: name.to_string(), open, ..Default::default() }
    }

    /// A retry is nobody's choice, so it shows nothing: only what is known to be shut is patched, an
    /// open (or unknown) application is left for the scheduled cycle, and a name that is no longer patchable is
    /// forgotten rather than starting an empty run every minute. Pinned in all three agents.
    #[test]
    fn a_retry_patches_only_what_is_shut_and_leaves_the_rest() {
        let work = Plan {
            apps: vec![planned("Shut", Some(false)), planned("Open", Some(true)), planned("Unknown", None), planned("Other", Some(false))],
            os_update_available: true,
        };
        let names = ["shut".to_string(), "Open".to_string(), "Unknown".to_string(), "Gone".to_string()];

        let split = split_for_retry(work, &names);

        assert_eq!(split.shut.app_names(), vec!["Shut".to_string()]);
        assert!(!split.shut.os_update_available, "a retry never installs the operating system update");
        assert_eq!(split.open, vec!["Open".to_string(), "Unknown".to_string()]);
        assert_eq!(split.missing, vec!["Gone".to_string()]);
    }

    #[test]
    fn a_retry_of_a_shut_application_patches_it_and_nothing_else() {
        let mut handler = RecordingHandler {
            plan: Plan { apps: vec![planned("Shut", Some(false)), planned("Open", Some(true))], os_update_available: true },
            ..Default::default()
        };
        let policy = policy();
        let mut state = scratch_state("retry-silent", &policy);

        run_retry(&mut handler, &policy, &mut state, &|_| {}, &["Shut".to_string(), "Open".to_string()]);

        assert_eq!(handler.actions, vec!["plan".to_string(), "patch:Shut".to_string()]);
    }

    #[test]
    fn only_applications_known_to_be_shut_are_patched_without_asking() {
        let mut handler = RecordingHandler::default();
        let work = Plan {
            apps: vec![planned("Shut", Some(false)), planned("Open", Some(true)), planned("Unknown", None)],
            os_update_available: true,
        };

        let left = patch_shut_applications(&mut handler, work, &|_| {}, &|app| app.open, &mut |_| {});

        assert_eq!(handler.actions, vec!["patch:Shut"]);
        assert_eq!(left.app_names(), ["Open", "Unknown"], "could-not-tell goes to the prompt with the open ones");
        assert!(left.os_update_available, "the OS update is never patched silently");
    }

    #[test]
    fn an_application_opened_before_its_turn_is_left_for_the_prompt() {
        let mut handler = RecordingHandler::default();
        let work = Plan { apps: vec![planned("Firefox", Some(false)), planned("GIMP", Some(false))], os_update_available: false };

        let left = patch_shut_applications(&mut handler, work, &|_| {}, &|app| Some(app.application_name == "GIMP"), &mut |_| {});

        assert_eq!(handler.actions, vec!["patch:Firefox"]);
        assert_eq!(left.app_names(), ["GIMP"]);
    }

    /// `plan_with`, plus one software title's install item.
    fn plan_with_action(apps: &[&str], action: &str, os_update_available: bool) -> Plan {
        let mut plan = plan_with(apps, os_update_available);
        plan.apps.push(PlannedApp { application_name: action.to_string(), action: Some("Install".to_string()), ..Default::default() });
        plan
    }

    /// A scheduled cycle never runs a software title: those belong to the root service's timer
    /// pass. Dropped before `is_empty`, so a host whose only pending work is an install is never
    /// asked to confirm anything. Pinned in all three agents.
    #[test]
    fn a_scheduled_cycle_drops_action_items_before_deciding_whether_there_is_anything_to_do() {
        let policy = policy();
        let mut state = scratch_state("drops-actions", &policy);
        state.force_due_for_test();
        let mut handler = RecordingHandler { plan: plan_with_action(&["Firefox"], "Greenshot", false), ..Default::default() };

        run_unattended(&mut handler, &policy, &mut state);

        assert_eq!(handler.actions, vec!["plan", "patch:Firefox"]);

        let mut state = scratch_state("only-actions", &policy);
        state.force_due_for_test();
        let mut handler = RecordingHandler { plan: plan_with_action(&[], "Greenshot", true), ..Default::default() };
        run_unattended(&mut handler, &policy, &mut state);
        assert_eq!(handler.actions, vec!["plan", "os-update"]);
    }

    /// "Run now" is a forced run: it keeps the title it names, sends it with the longer wait, and
    /// runs silently when that is all there is.
    #[test]
    fn a_forced_run_keeps_the_action_it_names_and_waits_for_it_as_an_action() {
        let policy = policy();
        let mut state = scratch_state("forced-action", &policy);
        let mut handler = RecordingHandler { plan: plan_with_action(&["Firefox"], "Greenshot", true), ..Default::default() };

        run_forced(&mut handler, &policy, &mut state, &|_| {}, &["greenshot".to_string()]);

        assert_eq!(handler.actions, vec!["plan", "action:Greenshot"], "silent, so no five-minute wait before it either");
    }

    #[test]
    fn only_a_run_of_nothing_but_actions_is_silent() {
        assert!(plan_with_action(&[], "Greenshot", false).is_only_actions());
        assert!(!plan_with_action(&["Firefox"], "Greenshot", false).is_only_actions());
        assert!(!plan_with_action(&[], "Greenshot", true).is_only_actions());
        assert!(!plan_with(&[], false).is_only_actions());
    }

    #[test]
    fn run_unattended_does_nothing_at_all_until_the_cycle_is_due() {
        let policy = policy();
        // A fresh state is deliberately not due until one full interval has passed — see
        // `ScheduleState::load_or_default`.
        let mut state = scratch_state("not-due", &policy);
        let mut handler = RecordingHandler { plan: plan_with(&["Firefox"], true), ..Default::default() };

        run_unattended(&mut handler, &policy, &mut state);

        assert!(handler.actions.is_empty(), "nothing should even be asked for before the cycle is due");
    }

    #[test]
    fn run_unattended_patches_applications_before_the_os() {
        let policy = policy();
        let mut state = scratch_state("ordering", &policy);
        state.force_due_for_test();
        let mut handler = RecordingHandler { plan: plan_with(&["Firefox", "GIMP"], true), ..Default::default() };

        run_unattended(&mut handler, &policy, &mut state);

        assert_eq!(
            handler.actions,
            vec!["plan", "patch:Firefox", "patch:GIMP", "os-update"],
            "applications come first, the OS last"
        );
    }

    #[test]
    fn run_unattended_reschedules_and_stops_when_there_is_nothing_to_do() {
        let policy = policy();
        let mut state = scratch_state("empty", &policy);
        state.force_due_for_test();
        let mut handler = RecordingHandler { plan: Plan::default(), ..Default::default() };

        run_unattended(&mut handler, &policy, &mut state);

        assert_eq!(handler.actions, vec!["plan"]);
        assert!(!state.is_due(), "an empty cycle still counts as completed, so the next one is a full interval away");
    }

    /// One application failing must not abandon the rest of the cycle — including the OS update,
    /// which is the step most likely to matter.
    #[test]
    fn run_unattended_carries_on_after_a_failed_application() {
        let policy = policy();
        let mut state = scratch_state("failure", &policy);
        state.force_due_for_test();
        let mut handler = RecordingHandler {
            plan: plan_with(&["Firefox", "GIMP"], true),
            fail_patches: true,
            ..Default::default()
        };

        run_unattended(&mut handler, &policy, &mut state);

        assert_eq!(handler.actions, vec!["plan", "patch:Firefox", "patch:GIMP", "os-update"]);
        assert!(!state.is_due(), "a cycle that finished with failures is still a finished cycle");
    }

    /// The three properties of a forced run that separate it from every other cycle, on the one
    /// path a test can actually drive: `run_forced_unattended` skips the five-minute sleep, so the
    /// narrowing, the dropped OS update and the untouched schedule are all observable without a
    /// test that waits.
    #[test]
    fn a_forced_run_patches_only_what_was_named_and_never_the_os() {
        let policy = policy();
        let mut state = scratch_state("forced-narrowing", &policy);
        state.force_due_for_test();
        let mut handler = RecordingHandler { plan: plan_with(&["Firefox", "GIMP"], true), ..Default::default() };

        run_forced_unattended(&mut handler, &policy, &mut state, &["gimp".to_string()]);

        assert_eq!(
            handler.actions,
            vec!["plan", "patch:GIMP"],
            "only the named application, matched case-insensitively, and never the OS update"
        );
    }

    #[test]
    fn a_forced_run_leaves_the_scheduled_cycle_exactly_as_due_as_it_found_it() {
        let policy = policy();
        let mut state = scratch_state("forced-schedule", &policy);
        state.force_due_for_test();
        let mut handler = RecordingHandler { plan: plan_with(&["Firefox"], false), ..Default::default() };

        run_forced_unattended(&mut handler, &policy, &mut state, &["Firefox".to_string()]);

        assert!(
            state.is_due(),
            "a forced run patches one application; counting it as the scheduled cycle would cost this host its next real one"
        );
    }

    #[test]
    fn a_forced_run_for_something_this_host_cannot_patch_does_nothing_at_all() {
        let policy = policy();
        let mut state = scratch_state("forced-nothing", &policy);
        state.force_due_for_test();
        let mut handler = RecordingHandler { plan: plan_with(&["Firefox"], true), ..Default::default() };

        run_forced_unattended(&mut handler, &policy, &mut state, &["LibreOffice".to_string()]);

        assert_eq!(handler.actions, vec!["plan"], "nothing matched, so nothing runs — the OS update included");
    }

    #[test]
    fn run_patches_counts_successes_and_failures_separately() {
        let mut handler = RecordingHandler { fail_patches: true, ..Default::default() };

        let (succeeded, failed) = run_patches(&mut handler, plan_with(&["Firefox", "GIMP"], true), &|_| {}, Presentation::Unattended, &mut RetryList::default());

        // Both applications fail; the OS update (which this handler always succeeds at) does not.
        assert_eq!((succeeded, failed), (1, 2));
    }

    /// Writes a retry list whose entry for `name` has been due since the epoch, as if its backoff
    /// were long over, and loads a schedule state beside it.
    fn state_with_a_due_retry(name: &str, application: &str, policy: &PatchingPolicy) -> (ScheduleState, std::path::PathBuf) {
        let dir = std::env::temp_dir().join(format!("kintsugi-patch-cycle-{name}-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();
        let retry_file = dir.join("retry_state.json");
        std::fs::write(&retry_file, format!(r#"{{"entries":{{"{application}":{{"retries_done":0,"next_attempt_epoch":1}}}}}}"#)).unwrap();
        (ScheduleState::load_or_default(&dir.join("schedule.json"), policy), retry_file)
    }

    #[test]
    fn a_failed_patch_is_written_to_the_retry_file_and_the_cycle_still_completes() {
        let policy = policy();
        let mut state = scratch_state("retry-written", &policy);
        state.force_due_for_test();
        let mut handler = RecordingHandler { plan: plan_with(&["Firefox"], false), fail_patches: true, ..Default::default() };

        run_unattended(&mut handler, &policy, &mut state);

        let file = std::fs::read_to_string(state.retry_file_for_test()).unwrap();
        assert!(file.contains("firefox") && file.contains("next_attempt_epoch"), "{file}");
        assert!(!state.is_due(), "the scheduled cycle is done and its next one is a full interval away");
    }

    #[test]
    fn a_due_retry_runs_without_touching_the_schedule_or_the_delay_budget() {
        let policy = policy();
        let (mut state, retry_file) = state_with_a_due_retry("retry-runs", "firefox", &policy);
        let (next_due, delays) = (state.next_due_epoch(), state.delays_remaining(&policy));
        let mut handler = RecordingHandler { plan: plan_with(&["Firefox"], true), ..Default::default() };

        assert_eq!(state.due_retries(), vec!["firefox".to_string()]);
        let due = state.due_retries();
        run_forced_unattended(&mut handler, &policy, &mut state, &due);

        assert_eq!(handler.actions, vec!["plan", "patch:Firefox"], "the application only, not the OS update");
        assert_eq!((state.next_due_epoch(), state.delays_remaining(&policy)), (next_due, delays));
        assert!(state.due_retries().is_empty());
        assert!(!std::fs::read_to_string(retry_file).unwrap().contains("firefox"), "a success clears the entry");
    }

    #[test]
    fn a_retry_that_fails_again_waits_for_the_next_step_of_the_backoff() {
        let policy = policy();
        let (mut state, retry_file) = state_with_a_due_retry("retry-again", "firefox", &policy);
        let mut handler = RecordingHandler { plan: plan_with(&["Firefox"], false), fail_patches: true, ..Default::default() };

        let due = state.due_retries();
        run_forced_unattended(&mut handler, &policy, &mut state, &due);

        let file = std::fs::read_to_string(retry_file).unwrap();
        assert!(file.contains("\"retries_done\": 1"), "{file}");
        assert!(state.due_retries().is_empty(), "the next retry is an hour away");
    }

    #[test]
    fn a_retry_for_an_application_that_is_no_longer_patchable_is_dropped() {
        let policy = policy();
        let (mut state, retry_file) = state_with_a_due_retry("retry-gone", "firefox", &policy);
        let mut handler = RecordingHandler { plan: plan_with(&["GIMP"], false), ..Default::default() };

        let due = state.due_retries();
        run_forced_unattended(&mut handler, &policy, &mut state, &due);

        assert_eq!(handler.actions, vec!["plan"]);
        assert!(!std::fs::read_to_string(retry_file).unwrap().contains("firefox"));
    }

    #[test]
    fn finishing_a_scheduled_cycle_does_not_forget_a_failure() {
        let policy = policy();
        let (mut state, _) = state_with_a_due_retry("retry-survives", "firefox", &policy);

        state.register_completed(&policy);

        // The in-memory list, not the file: `ScheduleState::save` never writes `retry_state.json`,
        // so the file would still name firefox even if `register_completed` cleared the list.
        assert_eq!(state.due_retries(), vec!["firefox".to_string()]);
    }
}
