use std::time::Duration;

use crate::config::{self, Config};
use crate::dialogs::{self, ConfirmChoice};
use crate::identity::AgentIdentity;
use crate::logging;
use crate::os_update;
use crate::presence;
use crate::policy::PatchingPolicy;
use crate::queue::{self, RequestKind};
use crate::retry_state::RetryList;
use crate::running_apps;
use crate::schedule::{self, ScheduleState};
use crate::status::{AgentStatus, StatusReporter};
use crate::upgrade::{self, UpgradeStatus};

/// How much notice an automatic start gives, *in total* — the "no delays left" dialog is part of
/// it rather than something served before it, so a host nobody is sitting at waits five minutes
/// from that dialog appearing to patching starting, not five plus however long the dialog stood
/// there. `confirm_or_delay` measures what the dialog used and hands `execute` the remainder.
const WARNING_PERIOD: Duration = Duration::from_secs(5 * 60);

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
/// Whether a person dismissed the "no delays left" acknowledgement, as against it giving up on its
/// own after `WARNING_PERIOD`.
///
/// Split out and tested for the same reason `Decision::from_choice` is: the polarity is the whole
/// value of it, and getting it backwards means a password dialog going up on an unattended Mac
/// every cycle — or, worse, never going up on one somebody is sitting at. `acknowledge` returns
/// `Ok(())` for both outcomes, so how long it stood there is the only signal there is.
fn acknowledged_by_a_person(stood_for: Duration) -> bool {
    stood_for < WARNING_PERIOD
}

fn remaining_warning(stood_for: Duration) -> Duration {
    let remaining = WARNING_PERIOD.saturating_sub(stood_for);
    if remaining < MINIMUM_WARNING {
        Duration::ZERO
    } else {
        remaining
    }
}

/// Everything a patch cycle would actually do, worked out up front — before showing any dialog —
/// so a dialog only ever appears when there's real work behind it. See `plan`.
#[derive(Default)]
struct PendingWork {
    apps: Vec<UpgradeStatus>,
    os_update_available: bool,
    /// The version the macOS update would bring this host to, when `softwareupdate -l` said. Named
    /// in both dialogs rather than only counted — see `dialogs::confirm_card` — and sent to
    /// the server as the attempted version if the install fails.
    os_update_version: Option<String>,
    /// The labels that same `softwareupdate -l` offered, carried so `run_os_update` can ask whether
    /// the daemon's pre-fetch has staged them without running a second scan of its own.
    os_update_labels: Vec<String>,
}

impl PendingWork {
    /// The names the confirmation dialog lists, in the order they will be patched — see
    /// `dialogs::confirm_card`.
    fn app_names(&self) -> Vec<String> {
        self.apps.iter().map(|app| app.application_name.clone()).collect()
    }

    /// Narrows this plan to the applications an administrator actually forced, and drops the OS
    /// update with it.
    ///
    /// Both halves matter. "Force this application" names one row on one screen, so a forced run
    /// that also installed every other pending patch — and a macOS update, which reboots — would do
    /// enormously more than was asked, in the one situation where the person asking is least able
    /// to absorb the surprise. And the names are matched case-insensitively because that is how
    /// applications are matched everywhere else in this agent and on the server.
    ///
    /// Kept identical in the other two agents.
    fn narrowed_to(self, application_names: &[String]) -> PendingWork {
        let apps = self
            .apps
            .into_iter()
            .filter(|app| application_names.iter().any(|name| name.eq_ignore_ascii_case(&app.application_name)))
            .collect();

        PendingWork { apps, os_update_available: false, os_update_version: None, os_update_labels: Vec::new() }
    }

    /// This plan without any software title's install or uninstall rows — what a scheduled cycle
    /// (`run`, `run_now`) works through. Those rows belong to the root daemon's timer check-in
    /// (`upgrade::act_on_assigned`), which runs them silently with nobody needing to be asked, and
    /// to a forced run ("Run now"), which keeps them. Dropped *before* `is_empty` is asked, so a host
    /// whose only pending work is an install never puts up a confirm dialog for it. Kept identical
    /// in the other two agents.
    fn without_actions(self) -> PendingWork {
        PendingWork { apps: self.apps.into_iter().filter(|app| !app.is_action()).collect(), ..self }
    }

    /// Whether every item is a software title's action row and there is no OS update — a forced run
    /// that is only "Run now" on a title, which runs silently: no five-minute warning, no
    /// notifications and no progress window, the same as the timer check-in would have done it.
    fn is_only_actions(&self) -> bool {
        !self.os_update_available && !self.apps.is_empty() && self.apps.iter().all(UpgradeStatus::is_action)
    }

    fn total(&self) -> usize {
        self.apps.len() + usize::from(self.os_update_available)
    }

    fn is_empty(&self) -> bool {
        self.total() == 0
    }
}

/// Fetches the current work list from the backend and checks for a macOS update. Kept separate
/// from, and always run *before*, any dialog — a confirm prompt (or the "no delays left"
/// acknowledgement) has no business appearing if the server can't even be reached to say whether
/// there's anything to patch, or if it says there isn't.
///
/// Includes a software title's actionable install and uninstall rows — not the self-service ones,
/// which only the person at the keyboard asks for — so a forced run can find them; the two
/// scheduled entry points drop them again with `without_actions`.
///
/// `restarting_updates_only` is the scheduled cycle's: the macOS update counts as pending only when one may
/// restart (`os_update::OsUpdateStatus::may_restart`). As the Windows agent's `queue::PLAN_RESTARTING_UPDATES_ONLY`.
fn plan(
    client: &reqwest::blocking::Client,
    config: &Config,
    serial_number: &str,
    identity: &AgentIdentity,
    restarting_updates_only: bool,
) -> anyhow::Result<PendingWork> {
    let apps = plan_applications(client, config, serial_number, identity)?;

    let os_update = os_update::check().unwrap_or_else(|err| {
        logging::warn(&format!("could not check for macOS updates: {err:#}"));
        os_update::OsUpdateStatus::default()
    });

    Ok(PendingWork {
        apps,
        os_update_available: if restarting_updates_only { os_update.may_restart } else { os_update.available },
        os_update_version: os_update.latest_version,
        os_update_labels: os_update.labels,
    })
}

/// The application half of [`plan`], without the `softwareupdate -l` the silent pass has no use
/// for — it never installs a macOS update.
///
/// Includes a software title's actionable install and uninstall rows, which `plan` needs for a
/// forced run ("Run now"); `run_silent` drops them again, since an install is never a silent pass's.
fn plan_applications(
    client: &reqwest::blocking::Client,
    config: &Config,
    serial_number: &str,
    identity: &AgentIdentity,
) -> anyhow::Result<Vec<UpgradeStatus>> {
    let statuses = upgrade::fetch_upgrade_statuses(client, config, serial_number)?;
    Ok(statuses
        .into_iter()
        .filter(|status| {
            if status.is_action() {
                !status.self_service && upgrade::is_actionable(status, identity)
            } else {
                upgrade::is_patchable(status, identity)
            }
        })
        .collect())
}

/// Runs one full due patch cycle: check what's actually pending, confirm (or delay) only if
/// there's real work, a 5-minute warning unless the user asked for patching to start now,
/// applications, then the OS if an update is available — in that order, per the policy. `report` is how the menu bar (which this module knows nothing
/// about) is kept in sync with what's happening.
///
/// Returns without doing anything destructive if the server can't be reached, if there's nothing
/// to patch, or if the user chooses to delay — in every case, the next poll tick (or the next due
/// time) picks it back up; none of these are treated as failures.
pub fn run(
    client: &reqwest::blocking::Client,
    config: &Config,
    policy: &PatchingPolicy,
    state: &mut ScheduleState,
    serial_number: &str,
    identity: &AgentIdentity,
    report: &StatusReporter,
) {
    // Only a macOS update that may restart is asked about. One that never restarts is the daemon's to
    // install without asking (Safari, while shut), or rides along with the next update that does restart.
    let work = match plan(client, config, serial_number, identity, true) {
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
    // Only what is open, and the macOS update (a restart is never something that "won't affect
    // anybody"), is left for the prompt; when that is nothing, the cycle completes without one.
    // Only on a cycle's first ask. After a Delay or an unanswered prompt this runs again every delay
    // period, and an application that failed while shut would be patched, and reported failed,
    // each time: the repetition `SilentAttempts` exists to stop. What closes later is the silent
    // pass's; what is shut here goes to the prompt, as every row did before.
    let first_ask = !state.has_been_delayed();
    let work = if first_ask { patch_shut_applications(client, config, serial_number, work, identity, report, &mut |_| {}) } else { work };

    // An open application is left to the silent pass, which patches it the hour it is shut, until one has
    // waited `schedule::OPEN_APP_GRACE_SECS`. Once anything is worth a question, it names every open one.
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

    let (warning, user_present) = match confirm_or_delay(
        policy,
        state,
        &work.app_names(),
        work.os_update_available,
        work.os_update_version.as_deref(),
        report,
    ) {
        Ok(Decision::PatchNow) => (Duration::ZERO, true),
        Ok(Decision::ProceedAfterWarning { remaining, acknowledged }) => (remaining, acknowledged),
        // Both delaying answers stop here: `confirm_or_delay` has already moved the due time, and
        // the next tick picks the cycle back up — at once for an unanswered dialog, a delay period
        // later for an explicit "Delay".
        Ok(Decision::Delayed) | Ok(Decision::Unanswered) => return,
        Err(err) => {
            logging::warn(&format!("could not show the patching confirmation dialog, will retry at the next check: {err:#}"));
            return;
        }
    };

    execute(client, config, serial_number, policy, state, work, identity, report, warning, true, user_present, false);
}

/// The check-in's silent pass: patches every pending application nobody has open, with no dialog,
/// no notification and no progress window, and leaves everything else for the next due cycle's
/// prompt. Started by the scheduler a few minutes after each hourly check-in — see
/// `main::run_scheduler` for why after rather than at it.
///
/// What it does not do is as deliberate as what it does:
///
/// - **No macOS update.** It restarts the Mac, and on Apple silicon wants a password; neither is
///   something to do to somebody unasked, so it stays with the due cycle and its prompt.
/// - **No `register_completed`.** This patches what happened to be shut, not the host. Counting it
///   as the cycle would push the prompt for whatever *is* open a whole interval out.
/// - **No presence check.** `main::prompt_can_be_seen` holds a cycle whose dialog nobody would see;
///   this shows nothing, and a locked or sleeping Mac is the best time for it, not a reason to wait.
/// - **Failures are reported, not shown.** To the server exactly as a prompted cycle's are, so the
///   Failed Updates screen sees them; nothing is put on this Mac's screen about work nobody asked for.
///
/// Kept identical in the other two agents, though on Windows and Linux it runs in the privileged
/// half's check-in itself — see "Patching what nobody has open" in `clients/CLAUDE.md`.
pub fn run_silent(
    client: &reqwest::blocking::Client,
    config: &Config,
    _policy: &PatchingPolicy,
    state: &mut ScheduleState,
    serial_number: &str,
    identity: &AgentIdentity,
    report: &StatusReporter,
) {
    let apps = match plan_applications(client, config, serial_number, identity) {
        // Upgrades only: installs and removals are `act_on_assigned`'s, on the daemon's timer check-in.
        Ok(apps) => apps.into_iter().filter(|status| !status.is_action()).collect::<Vec<_>>(),
        Err(err) => {
            logging::warn(&format!("could not check for pending patches for the check-in's silent pass: {err:#}"));
            return;
        }
    };

    // Per-user rather than in the root-owned state directory, because this process is the one that
    // runs the pass. A row already tried at this target is the due cycle's — see `SilentAttempts`.
    let attempts_path = match config::user_state_dir() {
        Ok(dir) => dir.join("silent-attempts.json"),
        Err(err) => {
            logging::warn(&format!("skipping the check-in's silent pass: no state directory to record its attempts in: {err:#}"));
            return;
        }
    };
    let mut attempts = running_apps::SilentAttempts::load(&attempts_path);
    attempts.retain_pending(apps.iter().map(|app| (app.application_name.as_str(), app.latest_version.as_deref())));
    let now = schedule::now_epoch();
    let (tried, apps): (Vec<_>, Vec<_>) = apps
        .into_iter()
        .partition(|app| attempts.already_tried(&app.application_name, app.latest_version.as_deref(), app.run_signature(), now));
    if !tried.is_empty() {
        logging::info(&format!(
            "already tried by an earlier silent pass, so left for the next patch cycle: {}",
            tried.iter().map(|app| app.application_name.as_str()).collect::<Vec<_>>().join(", ")
        ));
    }
    let work = PendingWork { apps, ..PendingWork::default() };
    if work.is_empty() {
        attempts.save(&attempts_path);
        return;
    }

    // Saved before each attempt rather than once at the end, so a pass cut short — a self-update
    // restarting this process, a logout — still remembers what it started.
    let left = patch_shut_applications(client, config, serial_number, work, identity, report, &mut |app| {
        attempts.record(&app.application_name, app.latest_version.as_deref(), app.run_signature(), schedule::now_epoch());
        attempts.save(&attempts_path);
    });
    attempts.save(&attempts_path);
    if !left.apps.is_empty() {
        logging::info(&format!(
            "left for the next patch cycle because they are open: {}",
            left.app_names().join(", ")
        ));
    }
    report(AgentStatus::Idle { next_due_epoch: state.next_due_epoch() });
}

/// Patches every application in `work` that nobody has open, silently, and returns `work` with
/// only what is left: the applications that were open (or might have been — `running_apps`
/// answers "could not tell" as open) and the macOS update, untouched.
///
/// Each application is asked about again immediately before its turn rather than once for the
/// list, because one upgrade can take minutes and the next application may have been opened in
/// the meantime. The menu is told, as `PatchingInBackground`, so its actions grey while this owns
/// the schedule state — but the progress window stays shut and no notification is posted, which is
/// what makes this silent.
fn patch_shut_applications(
    client: &reqwest::blocking::Client,
    config: &Config,
    serial_number: &str,
    work: PendingWork,
    identity: &AgentIdentity,
    report: &StatusReporter,
    // Told of every application about to be attempted — the silent pass's `SilentAttempts::record`.
    attempted: &mut dyn FnMut(&UpgradeStatus),
) -> PendingWork {
    if work.apps.is_empty() {
        return work;
    }

    let PendingWork { apps, os_update_available, os_update_version, os_update_labels } = work;
    let probe = running_apps::Probe::new(&apps);
    let (shut, mut open) = running_apps::partition(apps, |app| probe.is_open(app));

    for app in shut {
        // Asked again now, for the reason above. An application opened since the split goes to
        // the prompt with the ones that were open all along.
        if probe.is_open(&app) != Some(false) {
            logging::info(&format!("{} was opened while other applications were patching; leaving it for the prompt", app.application_name));
            open.push(app);
            continue;
        }
        report(AgentStatus::PatchingInBackground { current: app.application_name.clone() });
        logging::info(&format!("{} is not open, so patching it without asking", app.application_name));
        attempted(&app);
        match patch_one_application(client, config, serial_number, &app, identity) {
            Ok(()) => logging::info(&format!("patched {} successfully", app.application_name)),
            Err(err) => logging::error(&format!("failed to patch {}: {err:#}", app.application_name)),
        }
    }

    PendingWork { apps: open, os_update_available, os_update_version, os_update_labels }
}

/// The menu bar's "Patch Now" button: skips the confirm/delay decision altogether, since asking
/// whether to delay makes no sense when the user just explicitly asked to patch right now, and
/// goes straight into patching once it's confirmed there's actually something to do. It also
/// skips the 5-minute warning, for the reason [`Decision`] gives — the same reason the dialog's
/// own "Patch Now" button does.
pub fn run_now(
    client: &reqwest::blocking::Client,
    config: &Config,
    policy: &PatchingPolicy,
    state: &mut ScheduleState,
    serial_number: &str,
    identity: &AgentIdentity,
    report: &StatusReporter,
) {
    logging::info("Patch Now triggered manually from the menu bar");

    let work = match plan(client, config, serial_number, identity, false) {
        Ok(work) => work,
        Err(err) => {
            logging::warn(&format!("could not check for pending patches: {err:#}"));
            dialogs::notify("Couldn't check for updates", "Try again in a few minutes. If it keeps happening, contact IT.");
            return;
        }
    };
    let work = work.without_actions();

    if work.is_empty() {
        dialogs::notify("You're up to date", "There are no updates to install right now.");
        state.register_completed(policy);
        report(AgentStatus::Idle { next_due_epoch: state.next_due_epoch() });
        return;
    }

    // The click came from the menu bar, so somebody is unambiguously at this Mac. The one cycle that says
    // how it went: somebody clicked for it and is waiting to hear.
    let (succeeded, failed) =
        execute(client, config, serial_number, policy, state, work, identity, report, Duration::ZERO, true, true, false);
    let (title, body) = summary(succeeded, failed);
    dialogs::notify(&title, &body);
}

/// An administrator's "patch this now", collected from the server by the scheduler loop — see
/// `forced_patch_run::collect`. This is the emergency path: a named application is patched on this
/// host at the next poll tick rather than at this host's next scheduled cycle.
///
/// It is the third entry point rather than a flag on one of the other two, because it answers the
/// confirm/delay question and the warning question differently from both:
///
/// - **No confirm/delay dialog.** That dialog exists to let the person at the desk move an
///   *automatic* cycle out of the way. An administrator forcing a run has already decided the
///   emergency outranks the interruption, so offering "Delay" would be offering something the
///   answer to has already been given — which is the whole of what was asked for here.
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
    client: &reqwest::blocking::Client,
    config: &Config,
    policy: &PatchingPolicy,
    state: &mut ScheduleState,
    serial_number: &str,
    identity: &AgentIdentity,
    report: &StatusReporter,
    application_names: &[String],
) {
    logging::info(&format!("running a forced patch cycle for: {}", application_names.join(", ")));

    let work = match plan(client, config, serial_number, identity, false) {
        Ok(work) => work,
        Err(err) => {
            // Nothing is lost by giving up quietly here *except* the instruction itself: the server
            // has already marked it collected, so the next tick will not bring it back. Said at
            // warn level for that reason — this is the one branch where "try again later" is not
            // true and an administrator may be waiting on a patch that is not coming.
            logging::warn(&format!("could not check what to patch for a forced run, so it has been dropped: {err:#}"));
            // For a retry run the entries are still there; wait before asking again (see `RetryList::defer`).
            state.retries_mut().defer(application_names, schedule::now_epoch());
            return;
        }
    };

    // A run named for the operating system is the one that installs the macOS update — see `forced_work`.
    let os_named = application_names.iter().any(|name| name.eq_ignore_ascii_case(os_update::OS_FAILURE_APPLICATION_NAME));
    let someone_there = os_named
        && match presence::obstruction() {
            None => true,
            Some(reason) => {
                logging::info(&format!("nobody would see the macOS update's warning or its password prompt ({reason}), so this forced run leaves it"));
                false
            }
        };
    let work = forced_work(work, application_names, someone_there);

    // A named application that is not on the work list has nothing left to retry (current already,
    // or its script is unsigned); forgetting it stops a due entry starting an empty run every minute.
    let missing: Vec<String> =
        application_names.iter().filter(|name| !work.apps.iter().any(|app| app.application_name.eq_ignore_ascii_case(name))).cloned().collect();
    state.retries_mut().forget(&missing);

    if work.is_empty() {
        // Not a failure, and deliberately not a notification: the usual cause is that the host is
        // already current on the application, or that its script is unsigned and therefore not
        // runnable at all (`upgrade::is_patchable`). Neither is something to interrupt the person
        // at this desk about for an instruction they did not raise.
        logging::info("forced patch run has nothing to do on this host — nothing patchable matched");
        return;
    }

    // The OS update is still in only when `forced_work` saw somebody at the Mac, so that is who will be
    // asked to authorize it: `user_present` is what lets `run_os_update` put the password prompt up.
    let user_present = work.os_update_available;

    // A run that is only software titles is silent, with no warning: an install or uninstall the
    // administrator assigned is meant to happen as soon as possible with no prompt, exactly as the
    // daemon's timer check-in would have done it — "Run now" only brings it forward.
    let silent = work.is_only_actions();
    let warning = if silent { Duration::ZERO } else { WARNING_PERIOD };
    execute(client, config, serial_number, policy, state, work, identity, report, warning, false, user_present, silent);
}

/// What a forced run does: the named applications (`narrowed_to`), plus the macOS update when the run is
/// named for the operating system (`os_update::OS_FAILURE_APPLICATION_NAME`) and somebody is at the Mac.
///
/// The server raises that run for a Mac whose build has a known-exploited (CISA KEV) CVE and an update
/// waiting (`PatchKnownExploitedCommand`), with the same name Patch Health's Patch now sends; the Windows
/// agent's `run_forced` has read it the same way since that button existed. `narrowed_to` drops the OS
/// update for an application's run, so it is put back here, and only here. Only with somebody there: on
/// Apple silicon the install waits for its volume owner's password, a prompt with no timeout
/// (`os_update_eligibility`), and on any Mac it restarts, which nobody should meet at a dark screen. With
/// nobody there it is left for the next day's run or the scheduled cycle.
///
/// Kept apart from `run_forced` so the rule is tested without a window server.
fn forced_work(work: PendingWork, application_names: &[String], someone_there: bool) -> PendingWork {
    let os_named = application_names.iter().any(|name| name.eq_ignore_ascii_case(os_update::OS_FAILURE_APPLICATION_NAME));
    let keep_os = os_named && someone_there && work.os_update_available;
    let (version, labels) = (work.os_update_version.clone(), work.os_update_labels.clone());

    let mut narrowed = work.narrowed_to(application_names);
    if keep_os {
        narrowed.os_update_available = true;
        narrowed.os_update_version = version;
        narrowed.os_update_labels = labels;
    }
    narrowed
}

/// A failed patch whose backoff is over (`retry_state`), retried on the agent's own decision —
/// `run_forced` with nothing shown. The administrator's version of this notice exists because the
/// interruption was *chosen*; a retry is nobody's choice, and when the application is shut there is
/// nothing to save and nothing that closes, so "Updates start soon" three times a day for an
/// application that keeps failing only teaches people to ignore it. The failure is already with the
/// server (Failed Updates, Patch Health), which is where somebody is meant to see it.
///
/// An application that is open now is not touched, and its entry is dropped: the scheduled cycle asks
/// about it in the ordinary way, with the confirm dialog. Waiting here for it to close would ask what
/// is pending every 15 minutes for as long as it stayed open (on Windows that is a Windows Update
/// search each time). The operating system update is never part of a retry (`narrowed_to`).
///
/// Kept identical in the other two agents.
pub fn run_retry(
    client: &reqwest::blocking::Client,
    config: &Config,
    policy: &PatchingPolicy,
    state: &mut ScheduleState,
    serial_number: &str,
    identity: &AgentIdentity,
    report: &StatusReporter,
    application_names: &[String],
) {
    // The full plan, not the scheduled cycle's restarting-updates-only one: a retry names applications, and one whose update
    // needs no restart would otherwise look gone and be forgotten.
    let work = match plan(client, config, serial_number, identity, false) {
        Ok(work) => work,
        Err(err) => {
            // The entries are still there; wait before asking again (see `RetryList::defer`).
            logging::warn(&format!("could not check what to retry, will try again later: {err:#}"));
            state.retries_mut().defer(application_names, schedule::now_epoch());
            return;
        }
    };

    let work = work.narrowed_to(application_names);
    let probe = running_apps::Probe::new(&work.apps);
    let RetryWork { shut, open, missing } = split_for_retry(work, application_names, |app| probe.is_open(app));
    state.retries_mut().forget(&missing);
    state.retries_mut().forget(&open);

    if shut.apps.is_empty() {
        logging::info("nothing to retry quietly right now");
        return;
    }

    // No warning and no notifications: see above. `silent` also keeps the progress window shut.
    execute(client, config, serial_number, policy, state, shut, identity, report, Duration::ZERO, false, false, true);
}

/// What a retry may do and what it must leave alone — see `run_retry`.
struct RetryWork {
    /// The named applications found shut: patched now, without anybody seeing it.
    shut: PendingWork,
    /// The named applications that are open, or that could not be told about (which counts as open,
    /// as everywhere): left for the scheduled cycle.
    open: Vec<String>,
    /// Named applications that are no longer on the work list (current already, or their script is
    /// unsigned): nothing left to retry, so they are forgotten, as `run_forced` does.
    missing: Vec<String>,
}

/// `work` must already be `narrowed_to` the names, which is also what drops the OS update.
fn split_for_retry(work: PendingWork, application_names: &[String], is_open: impl Fn(&UpgradeStatus) -> Option<bool>) -> RetryWork {
    let missing = application_names.iter().filter(|name| !work.apps.iter().any(|app| app.application_name.eq_ignore_ascii_case(name))).cloned().collect();
    let PendingWork { apps, os_update_available, os_update_version, os_update_labels } = work;
    let (shut, open) = running_apps::partition(apps, is_open);
    RetryWork {
        shut: PendingWork { apps: shut, os_update_available, os_update_version, os_update_labels },
        open: open.into_iter().map(|app| app.application_name).collect(),
        missing,
    }
}

fn execute(
    client: &reqwest::blocking::Client,
    config: &Config,
    serial_number: &str,
    policy: &PatchingPolicy,
    state: &mut ScheduleState,
    work: PendingWork,
    identity: &AgentIdentity,
    report: &StatusReporter,
    warning: Duration,
    // Whether finishing counts as this host's scheduled patch cycle. True for the two whole-host
    // cycles; false for a forced run, which patches one named application and must not push the
    // real cycle an interval into the future — see `run_forced`.
    reschedule: bool,
    // Whether a human answered the dialog that got us here, rather than it giving up on its own.
    // Only the macOS authorization prompt reads it — see `run_patches`.
    user_present: bool,
    // A forced run that is only software titles: no notifications and no progress window — see
    // `run_forced`. The warning is already zero for one.
    silent: bool,
) -> (usize, usize) {
    if !warning.is_zero() {
        let minutes = (warning.as_secs() + 59) / 60;
        let title = format!("Updates start in {minutes} minute{}", if minutes == 1 { "" } else { "s" });
        let body = match (dialogs::name_the_apps(&work.app_names()), work.os_update_available) {
            (Some(names), _) => format!("Save your work. {names} will close."),
            (None, true) => "Save your work. Your Mac will restart to finish the macOS update.".to_string(),
            (None, false) => "Save your work.".to_string(),
        };
        dialogs::notify(&title, &body);
        report(AgentStatus::Patching { current: format!("{title}. Save your work."), completed: 0, total: 0 });
        std::thread::sleep(warning);
    }

    // No notification here: the progress window opens with the first step and says the same.
    logging::info("patch cycle starting");

    let (succeeded, failed) = run_patches(client, config, serial_number, work, identity, report, user_present, state.retries_mut(), silent);

    // No summary notification here: a failure is already reported to the server, where IT sees it,
    // and "updates installed" tells nobody anything they need. Only `run_now` posts one.
    logging::info(&format!("patch cycle finished: {succeeded} succeeded, {failed} failed"));

    if reschedule {
        state.register_completed(policy);
    }
    report(AgentStatus::Idle { next_due_epoch: state.next_due_epoch() });
    (succeeded, failed)
}

/// The notification at the end of a "Patch Now". A failure does not say "check the logs", which is
/// advice for an administrator shown to somebody who cannot act on it. As the Windows agent's.
fn summary(succeeded: usize, failed: usize) -> (String, String) {
    let updates = |count: usize| format!("{count} update{}", if count == 1 { "" } else { "s" });
    if failed == 0 {
        let verb = if succeeded == 1 { "was" } else { "were" };
        return ("Updates installed".to_string(), format!("{} {verb} installed.", updates(succeeded)));
    }
    let installed = if succeeded > 0 { format!("{} installed. ", updates(succeeded)) } else { String::new() };
    (
        format!("{} didn't install", updates(failed)),
        format!("{installed}They'll be tried again next time. If this keeps happening, contact IT."),
    )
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
    ///
    /// `acknowledged` is whether somebody actually clicked OK, as against the dialog giving up on
    /// its own — the difference between a person at the keyboard and an empty desk. Patching
    /// proceeds either way (that is what spending the delay budget means), but a step that can only
    /// be completed by a human, like authorizing a macOS install, has nothing to gain from asking
    /// when nobody is there. See `run_patches`.
    ProceedAfterWarning { remaining: Duration, acknowledged: bool },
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
    os_update_version: Option<&str>,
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
        dialogs::final_notice(WARNING_PERIOD.as_secs() / 60, app_names, os_update_available, WARNING_PERIOD.as_secs())?;
        let stood_for = Duration::from_secs(schedule::now_epoch().saturating_sub(shown_at));
        return Ok(Decision::ProceedAfterWarning {
            remaining: remaining_warning(stood_for),
            acknowledged: acknowledged_by_a_person(stood_for),
        });
    }

    // Stamped before the dialog rather than after, because how long it stood there is what the
    // delay budget is charged for — including any of it the machine spent asleep.
    let shown_at = schedule::now_epoch();
    let choice = dialogs::confirm_patch(
        &policy.delay_label(),
        state.delays_remaining(policy),
        app_names,
        os_update_available,
        os_update_version,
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
///
/// Two of the three steps here run in the root daemon rather than this process — the OS update as
/// always, and every AI-researched application script since `upgrade::runs_as_root` (a root-owned
/// `/Applications` bundle cannot be replaced by the logged-in user). The daemon reports those
/// results to the server itself, since it is the side that knows they succeeded; this process
/// reports only what it ran, which is Homebrew.
fn run_patches(
    client: &reqwest::blocking::Client,
    config: &Config,
    serial_number: &str,
    work: PendingWork,
    identity: &AgentIdentity,
    report: &StatusReporter,
    user_present: bool,
    retries: &mut RetryList,
    silent: bool,
) -> (usize, usize) {
    let PendingWork { apps, os_update_available, os_update_version, os_update_labels } = work;
    let total = apps.len() + usize::from(os_update_available);
    let mut completed = 0;
    let mut succeeded = 0;
    let mut failed = 0;

    for app in &apps {
        let target = match &app.latest_version {
            Some(version) => format!("{} \u{2192} {version}", app.application_name),
            None => app.application_name.clone(),
        };
        if !silent {
            report(AgentStatus::Patching { current: target, completed, total });
        }

        match patch_one_application(client, config, serial_number, app, identity) {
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
        let (os_succeeded, os_failed) =
            run_os_update(os_update_version.as_deref(), &os_update_labels, user_present, completed, total, report);
        succeeded += os_succeeded;
        failed += os_failed;
    }

    (succeeded, failed)
}

/// Runs one application's upgrade in whichever process owns it, and reports the outcome to the
/// server from whichever side ran it. Shared by the prompted cycle (`run_patches`) and the silent
/// one (`patch_shut_applications`), so the two cannot drift on who reports what.
fn patch_one_application(
    client: &reqwest::blocking::Client,
    config: &Config,
    serial_number: &str,
    app: &UpgradeStatus,
    identity: &AgentIdentity,
) -> anyhow::Result<()> {
    // Which side reports this row's result to the server, success or failure: whichever one
    // actually runs the script. See `upgrade::report_patch_failure`.
    let ran_by_the_daemon = upgrade::runs_as_root(app);

    let outcome = if ran_by_the_daemon {
        logging::info(&format!(
            "attempting to patch {} (method {:?}) via the root daemon",
            app.application_name, app.method
        ));
        patch_via_daemon(app)
    } else {
        logging::info(&format!("attempting to patch {} (method {:?})", app.application_name, app.method));
        upgrade::patch_one(app, identity).inspect(|()| upgrade::report_outcome(client, config, serial_number, app, &Ok(())))
    };

    // Only for what this process ran itself. A daemon-run row's failure is reported by the daemon
    // (see `main::DaemonRequestHandler::patch_application`), which is the side that saw the script
    // fail and holds its full output; reporting it here as well would record every root-run
    // failure twice.
    if let Err(err) = &outcome {
        if !ran_by_the_daemon {
            upgrade::report_patch_failure(client, config, serial_number, app, err);
        }
    }
    outcome
}

/// How long the "you still need to restart" notice stands before dismissing itself. It is
/// information, not a decision, so it must never block the rest of a cycle waiting to be clicked.
const RESTART_NOTICE_TIMEOUT: Duration = Duration::from_secs(120);

/// Whether the macOS update may go ahead at all, and who would have to authorize the install.
enum OsUpdateEligibility {
    /// Proceed with no credentials. Intel, where `softwareupdate` needs none and would reject the
    /// flags that carry them.
    NoAuthorizationNeeded,
    /// Proceed, but the install half needs this account's password.
    NeedsAuthorizationFrom(String),
    /// Do not attempt it at all, for the reason given.
    Skip(String),
}

/// Everything that can rule the macOS update out **before a single byte is downloaded**.
///
/// All of it is cheap — a `sysctl`, a `dscl` read and a `diskutil` read — and all of it used to be
/// discovered at the far end of a multi-gigabyte fetch instead:
///
/// - **Nobody there.** A cycle reaches the patching step unattended whenever the delay budget ran
///   out with nobody at the desk; that is what spending the budget is *for*. The password prompt
///   has no timeout (see `dialogs::request_install_password`), so putting it up for an empty desk
///   would hold the cycle — and the menu bar's "Patch Now" with it — until whoever comes back.
/// - **An account that is not a volume owner.** Being in `admin` is *not* the same thing: an account
///   created by MDM, or migrated onto Apple silicon, can be an administrator with no secure token.
///   `--user` names "an owner user"; anything else fails with `Failed to authenticate`, and only
///   after the download. A check that could not run is treated as a refusal, not as permission.
fn os_update_eligibility(user_present: bool) -> OsUpdateEligibility {
    if !os_update::is_apple_silicon() {
        return OsUpdateEligibility::NoAuthorizationNeeded;
    }

    if !user_present {
        return OsUpdateEligibility::Skip(
            "nobody answered the confirmation dialog, so there would be nobody to authorize the install".to_string(),
        );
    }

    let Some(username) = config::console_username() else {
        return OsUpdateEligibility::Skip("could not determine which account is logged in".to_string());
    };

    match os_update::is_volume_owner(&username) {
        Ok(true) => OsUpdateEligibility::NeedsAuthorizationFrom(username),
        Ok(false) => OsUpdateEligibility::Skip(format!(
            "'{username}' is not a volume owner of the boot volume, so macOS will not let it authorize a \
             system update — an administrator who is one has to install this, or grant it a secure token"
        )),
        Err(err) => OsUpdateEligibility::Skip(format!("could not tell whether '{username}' is a volume owner: {err:#}")),
    }
}

/// Asks for authorization and installs, and returns `(succeeded, failed)` for the cycle's tally.
///
/// **The download is not here any more.** It used to be step one: a `RequestKind::OsDownload`
/// submitted to the daemon and waited on, so that the install that followed found the assets on
/// disk and the forced restart landed minutes after the person agreed to it rather than an hour and
/// a half. The ordering was right and still is — what was wrong was doing it *inside the cycle*.
/// `MenuState::refresh_actions` disables "Check In Now" and "Patch Now" for as long as a cycle
/// runs, so fetching this host's 15GB of pending updates left the menu bar dead for hours, showing
/// "Downloading the macOS update", with no way to check in and no sign it was not simply hung. It
/// is root-only work that needs no authorization to start and has no user waiting on it, so it now
/// happens on the daemon's own check-in — `main::prefetch_os_updates`.
///
/// What arrives here instead is the consequence: **this step declines to run at all until the bits
/// are staged.** Prompting first and downloading afterwards is the thing the split exists to
/// prevent, so a cycle that finds nothing staged says so and leaves it for the pre-fetch, which the
/// daemon runs hourly. The record it reads is the agent's own — macOS has no answer to "are the
/// bits here?" (see `os_update::StagedDownloads`) — and being wrong about it costs an install that
/// downloads, which is where this started rather than anywhere worse.
///
/// The prompt, once up, stays up until it is answered — no Cancel, no timeout — so the cycle does
/// not move past this step without a password or an error. That is deliberate (see
/// `dialogs::request_install_password`) and it is why `os_update_eligibility` checks that somebody
/// is there *before* the prompt goes up rather than after.
fn run_os_update(
    version: Option<&str>,
    offered: &[String],
    user_present: bool,
    completed: usize,
    total: usize,
    report: &StatusReporter,
) -> (usize, usize) {
    let username = match os_update_eligibility(user_present) {
        OsUpdateEligibility::NoAuthorizationNeeded => None,
        OsUpdateEligibility::NeedsAuthorizationFrom(username) => Some(username),
        // Not counted as a failure: nothing was attempted, and a Failed Updates row every cycle for
        // a Mac whose owner keeps declining would bury the failures that can be fixed.
        OsUpdateEligibility::Skip(reason) => {
            logging::info(&format!("skipping the macOS update this cycle: {reason}"));
            return (0, 0);
        }
    };

    // 1. Are the bits here? Not counted as a failure — nothing was attempted, the daemon's
    // pre-fetch is what fetches them, and a Failed Updates row every hour for a host that is simply
    // still downloading would bury the failures somebody can act on.
    if !os_update_is_staged(offered) {
        logging::info(
            "skipping the macOS install this cycle: the update has not been pre-fetched yet — \
             the daemon fetches it on its own check-in, and the next cycle will find it staged",
        );
        return (0, 0);
    }

    // 2. Authorize — with the bits already on disk, so the restart follows closely. The prompt has
    // no Cancel and no timeout (see `dialogs::request_install_password`), so this blocks the cycle
    // for as long as it takes somebody to type — which is why `os_update_eligibility` refused to
    // get this far with nobody at the desk.
    let auth = match username {
        None => None,
        Some(username) => match dialogs::request_install_password(&username, version) {
            Ok(password) => Some(os_update::InstallAuth { user: username, password }),
            // Not "declined" — there is no way to decline — but "could not ask": osascript would
            // not run, or there was no window server to draw the alert on.
            Err(err) => {
                logging::info(&format!("skipping the macOS install this cycle: could not ask for authorization: {err:#}"));
                return (0, 0);
            }
        },
    };

    // 3. Install, and restart. This is the step that does not come back.
    let current = "Installing the macOS update — this Mac will restart".to_string();
    report(AgentStatus::Patching { current, completed, total });

    logging::info("asking the root daemon to install the macOS updates and restart");
    match queue::submit_with_auth(&config::queue_dir(), RequestKind::OsUpdate, "", auth.as_ref()) {
        Ok(result) if result.success => {
            logging::info(&format!("macOS updates installed: {}", result.output.trim()));
            // Reaching here at all means the daemon's `-R` did *not* reboot us — the ordinary macOS
            // case never returns, because the restart happens inside `softwareupdate`. So this is
            // the leftover: something is still pending and nothing will restart on its own, which
            // the person who just authorized it needs telling.
            if result.output.contains(os_update::RESTART_REQUIRED_MARKER) {
                let _ = dialogs::restart_notice(RESTART_NOTICE_TIMEOUT.as_secs());
            }
            (1, 0)
        }
        Ok(result) => {
            logging::error(&format!("macOS update install failed: {}", result.output.trim()));
            (0, 1)
        }
        Err(err) => {
            logging::error(&format!("could not install the macOS updates: {err:#}"));
            (0, 1)
        }
    }
}

/// Whether the daemon's pre-fetch has left every pending macOS update on disk.
///
/// Reads the daemon's own record rather than asking macOS, which has no answer — see
/// `os_update::StagedDownloads`. Anything unreadable counts as "not staged": declining to prompt
/// costs a cycle, and prompting wrongly costs the console user an hour between their password and
/// the reboot it authorizes.
fn os_update_is_staged(offered: &[String]) -> bool {
    os_update::read_staged(&config::os_download_state_path())
        .is_some_and(|staged| staged.covers_the_macos_updates(offered))
}


/// Asks the root daemon to run this application's upgrade — by name only; the daemon fetches and
/// verifies the script itself, see `queue`. The daemon's own log has the script's full output; what
/// comes back here is its verdict and last word.
fn patch_via_daemon(app: &UpgradeStatus) -> anyhow::Result<()> {
    let result = queue::submit(&config::queue_dir(), RequestKind::AppPatch, &app.application_name)?;
    if !result.success {
        anyhow::bail!("the root daemon reported: {}", result.output.trim());
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    fn app(name: &str) -> UpgradeStatus {
        UpgradeStatus {
            application_name: name.to_string(),
            installed_version: "1.0".to_string(),
            latest_version: Some("2.0".to_string()),
            update_available: true,
            method: crate::upgrade::UpgradeMethod::Script,
            application_identifier: Some("com.example.app".to_string()),
            command: None,
            notes: None,
            script: Some("#!/bin/bash\n".to_string()),
            script_signature: None,
            command_signature: None,
            package_manager: None,
            action: None,
            self_service: false,
            action_signature: None,
            secrets: Vec::new(),
        }
    }

    fn action(name: &str) -> UpgradeStatus {
        UpgradeStatus { update_available: false, action: Some("Install".to_string()), ..app(name) }
    }

    /// A retry is nobody's choice, so it shows nothing: only what is known to be shut is patched, an
    /// open (or unknown) application is left for the scheduled cycle, and a name that is no longer patchable is
    /// forgotten rather than starting an empty run every minute. Pinned in all three agents.
    #[test]
    fn a_retry_patches_only_what_is_shut_and_leaves_the_rest() {
        let work = PendingWork {
            apps: vec![app("Shut"), app("Open"), app("Unknown")],
            os_update_available: false,
            os_update_version: None,
            os_update_labels: Vec::new(),
        };
        let names = ["shut".to_string(), "Open".to_string(), "Unknown".to_string(), "Gone".to_string()];
        let is_open = |app: &UpgradeStatus| match app.application_name.as_str() {
            "Shut" => Some(false),
            "Open" => Some(true),
            _ => None,
        };

        let split = split_for_retry(work, &names, is_open);

        assert_eq!(split.shut.app_names(), vec!["Shut".to_string()]);
        assert!(!split.shut.os_update_available, "a retry never installs the macOS update");
        assert_eq!(split.open, vec!["Open".to_string(), "Unknown".to_string()]);
        assert_eq!(split.missing, vec!["Gone".to_string()]);
    }

    /// A scheduled cycle never runs a software title: those belong to the daemon's timer check-in.
    /// Dropped before `is_empty`, so a host whose only pending work is an install is never asked
    /// to confirm anything. Pinned in all three agents.
    #[test]
    fn a_scheduled_cycle_drops_action_rows_before_deciding_whether_there_is_anything_to_do() {
        let work = PendingWork { apps: vec![action("Greenshot")], os_update_available: false, os_update_version: None, os_update_labels: Vec::new() };

        assert!(work.without_actions().is_empty());

        let mixed = PendingWork { apps: vec![action("Greenshot"), app("Firefox")], os_update_available: false, os_update_version: None, os_update_labels: Vec::new() };
        assert_eq!(mixed.without_actions().app_names(), vec!["Firefox".to_string()]);
    }

    /// "Run now" is a forced run, and it keeps the row it names — and runs silently when that is all
    /// there is.
    #[test]
    fn a_forced_run_keeps_the_action_rows_it_names_and_is_silent_when_that_is_all() {
        let work = PendingWork { apps: vec![action("Greenshot"), app("Firefox")], os_update_available: true, os_update_version: None, os_update_labels: Vec::new() };

        let narrowed = work.narrowed_to(&["greenshot".to_string()]);

        assert_eq!(narrowed.app_names(), vec!["Greenshot".to_string()]);
        assert!(narrowed.is_only_actions());

        let mixed = PendingWork { apps: vec![action("Greenshot"), app("Firefox")], os_update_available: false, os_update_version: None, os_update_labels: Vec::new() };
        assert!(!mixed.is_only_actions(), "an upgrade in the run brings the usual warning back");
    }

    /// The two properties a forced run rests on, and the only place either is enforced: it patches
    /// what was named and nothing else, and it never installs an OS update. `execute` and
    /// `run_patches` both read `os_update_available` off the plan, so clearing it here is what
    /// stops a forced run rebooting a machine over one application. Pinned in all three agents.
    /// The signal that decides whether a macOS authorization prompt is worth putting up at all.
    #[test]
    fn acknowledged_by_a_person_distinguishes_a_click_from_an_abandoned_dialog() {
        assert!(acknowledged_by_a_person(Duration::from_secs(4)), "read and dismissed at once");
        assert!(acknowledged_by_a_person(WARNING_PERIOD - Duration::from_secs(1)), "dismissed with a second to spare");
        assert!(!acknowledged_by_a_person(WARNING_PERIOD), "AppleScript gave up: nobody is there");
        // The machine slept with the dialog up, so it stood for longer than it was told to.
        assert!(!acknowledged_by_a_person(WARNING_PERIOD * 3));
    }

    #[test]
    fn narrowing_keeps_only_the_named_applications_and_drops_the_os_update() {
        let work = PendingWork { apps: vec![app("Firefox"), app("GIMP")], os_update_available: true, os_update_version: Some("26.7".to_string()), os_update_labels: vec!["macOS Tahoe 26.7-25G229".to_string()] };

        let narrowed = work.narrowed_to(&["gimp".to_string()]);

        assert_eq!(narrowed.app_names(), vec!["GIMP".to_string()], "matched case-insensitively");
        assert!(!narrowed.os_update_available, "a forced run patches one application, never the OS");
        assert_eq!(narrowed.total(), 1);
    }

    /// A run named for the OS installs the macOS update, and only with somebody there to authorize it.
    #[test]
    fn a_forced_run_named_for_macos_keeps_the_os_update_only_with_somebody_there() {
        let work = || PendingWork { apps: vec![app("Firefox")], os_update_available: true, os_update_version: Some("26.7".to_string()), os_update_labels: vec!["macOS Tahoe 26.7-25G229".to_string()] };
        let named = ["macOS".to_string()];

        let there = forced_work(work(), &named, true);
        assert!(there.os_update_available);
        assert_eq!(there.os_update_labels, vec!["macOS Tahoe 26.7-25G229".to_string()], "the labels the staged-download check reads");
        assert!(there.app_names().is_empty(), "the OS run patches no application");

        assert!(forced_work(work(), &named, false).is_empty(), "nobody at the Mac: left for later");
        assert!(!forced_work(work(), &["Firefox".to_string()], true).os_update_available, "an application's run still never installs the OS");

        let nothing_waiting = PendingWork { os_update_available: false, ..work() };
        assert!(forced_work(nothing_waiting, &named, true).is_empty());
    }

    #[test]
    fn narrowing_to_something_this_host_cannot_patch_leaves_nothing_to_do() {
        let work = PendingWork { apps: vec![app("Firefox")], os_update_available: true, os_update_version: Some("26.7".to_string()), os_update_labels: vec!["macOS Tahoe 26.7-25G229".to_string()] };

        assert!(work.narrowed_to(&["LibreOffice".to_string()]).is_empty());
    }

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
}
