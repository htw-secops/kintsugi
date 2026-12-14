//! A repair for a Windows update that keeps failing with a code Kintsugi has no specific fix for.
//!
//! Before this, such a failure was only reported (`os_update::install_and_repair` returned it), so a person had to act
//! on every one. Now the same code failing again and again earns two escalating, different repairs, one per install, and
//! then stops and leaves the real output for a person:
//!
//! 1. the first sighting is only remembered: most unknown failures are a blip and the next install passes;
//! 2. the second in a row clears Windows Update's download cache ([`os_update::CLEAR_DOWNLOAD_CACHE`]) and installs again;
//! 3. the third runs `DISM /RestoreHealth` ([`os_update::RESTORE_HEALTH`]) and installs again;
//! 4. after that nothing: no endless loop, no more heavy work on a PC that DISM could not help.
//!
//! A step is taken at most once in [`STEP_SPACING_SECS`], so several installs in a day (the tray's, the silent pass, a
//! forced run) do not burn the whole ladder at once. It waits, and counts nothing, while `update_repair::repair_blocked`
//! says the PC is on a low battery, on a metered link or short of disk, like the damaged-store ladder. Failures that
//! have their own handling never come here: disk space, a pending restart, the damaged-store codes (`update_repair`),
//! and the service and download-cache codes (`os_update::repair_for`). A success deletes the record.
//!
//! The in-place repair install (`repair_install`) is not started from here: it is for broken servicing, which has its own
//! cue. The pure decision is [`next_step`]; the state is `update-unknown-repair.json`, written by the service only.

use serde::{Deserialize, Serialize};

use crate::config;
use crate::logging;

/// One step per this long, so the ladder cannot be climbed in a day of retries.
const STEP_SPACING_SECS: u64 = 12 * 60 * 60;

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub(crate) struct State {
    /// The code as printed, lower case: `0x80240022`.
    code: String,
    /// How many installs in a row failed with it.
    seen: u32,
    /// When the last repair step ran, epoch seconds.
    last_step: Option<u64>,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum Step {
    /// Nothing this time (first sighting, too soon, or the ladder is finished).
    None,
    ClearDownloadCache,
    RestoreHealth,
}

/// The first `0x` code on a line that says `result code`, lower case, from the install script's output.
pub(crate) fn code_of(failure: &str) -> Option<String> {
    failure.lines().find(|line| line.to_ascii_lowercase().contains("result code")).and_then(|line| {
        let lower = line.to_ascii_lowercase();
        let at = lower.find("0x")?;
        let digits: String = lower[at + 2..].chars().take_while(char::is_ascii_hexdigit).collect();
        (digits.len() == 8).then(|| format!("0x{digits}"))
    })
}

/// Failures that are not this ladder's: handled elsewhere, or a restart/space matter that no repair changes.
fn is_other_handlings(failure: &str) -> bool {
    let lower = failure.to_ascii_lowercase();
    crate::os_update::out_of_space(failure)
        || lower.contains("0x80070bc9")
        || [crate::update_repair::NEEDS_REPAIR, crate::update_repair::REPAIR_BLOCKED, crate::update_repair::REPAIR_INTERRUPTED]
            .iter()
            .any(|marker| failure.contains(marker))
}

/// Pure: the state after one more failure with `code`, and the step to take.
pub(crate) fn next_step(previous: Option<&State>, code: &str, now: u64) -> (State, Step) {
    let same = previous.filter(|state| state.code == code);
    let seen = same.map_or(1, |state| state.seen + 1);
    // A stamp from the future (the clock was ahead) counts as old enough, like the damaged-store ladder's.
    let spaced = same.and_then(|state| state.last_step).is_none_or(|at| now.saturating_sub(at) >= STEP_SPACING_SECS || at > now);
    let step = match seen {
        2 if spaced => Step::ClearDownloadCache,
        3 if spaced => Step::RestoreHealth,
        _ => Step::None,
    };
    let last_step = if step == Step::None { same.and_then(|state| state.last_step) } else { Some(now) };
    // A step that is held for spacing is tried again at the next failure, not skipped: it keeps `seen` where it was.
    let seen = if matches!(seen, 2 | 3) && step == Step::None { seen - 1 } else { seen };
    (State { code: code.to_string(), seen, last_step }, step)
}

fn load() -> Option<State> {
    serde_json::from_str(&std::fs::read_to_string(config::update_unknown_repair_state_path()).ok()?).ok()
}

fn save(state: &State) {
    let path = config::update_unknown_repair_state_path();
    if let Err(err) = serde_json::to_string(state).map_err(anyhow::Error::from).and_then(|text| std::fs::write(&path, text).map_err(Into::into)) {
        logging::warn(&format!("could not save {}: {err:#}", path.display()));
    }
}

/// An install went through: forget the failures.
pub(crate) fn clear() {
    let _ = std::fs::remove_file(config::update_unknown_repair_state_path());
}

/// What `os_update::install_and_repair` asks after an install failed with a code nothing else handles. `Some` carries the
/// repair to run and the words for "what was tried"; `None` means leave the failure as it is.
pub(crate) fn decide(failure: &str) -> Option<(Step, &'static str)> {
    if is_other_handlings(failure) {
        return None;
    }
    let code = code_of(failure)?;
    if let Some(why) = crate::update_repair::repair_blocked() {
        logging::warn(&format!("the update failed with {code} again; the repair waits: {why}"));
        return None;
    }
    let now = std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH).map(|d| d.as_secs()).unwrap_or(0);
    let (state, step) = next_step(load().as_ref(), &code, now);
    save(&state);
    match step {
        Step::None => None,
        Step::ClearDownloadCache => Some((step, "cleared Windows Update's download cache")),
        Step::RestoreHealth => Some((step, "repaired the component store with DISM")),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    const DAY: u64 = 86_400;

    #[test]
    fn the_code_is_read_from_the_install_output() {
        assert_eq!(code_of("exit 1: install result code 4, 0x80240022: 2026-12 Update"), Some("0x80240022".to_string()));
        assert_eq!(code_of("failed to run powershell"), None);
        assert_eq!(code_of("install result code 4, 0x8024: short"), None);
    }

    #[test]
    fn the_ladder_climbs_once_per_spacing_and_then_stops() {
        let code = "0x80240022";
        let (s1, step1) = next_step(None, code, 1000);
        assert_eq!(step1, Step::None, "a first sighting is only remembered");
        let (s2, step2) = next_step(Some(&s1), code, 1000 + DAY);
        assert_eq!(step2, Step::ClearDownloadCache);
        let (s3, step3) = next_step(Some(&s2), code, 1000 + 2 * DAY);
        assert_eq!(step3, Step::RestoreHealth);
        let (s4, step4) = next_step(Some(&s3), code, 1000 + 3 * DAY);
        assert_eq!(step4, Step::None, "the ladder is finished");
        let (_, step5) = next_step(Some(&s4), code, 1000 + 9 * DAY);
        assert_eq!(step5, Step::None, "and never starts over by itself");
    }

    #[test]
    fn a_step_too_soon_after_the_last_waits_for_the_next_failure() {
        let code = "0x80240022";
        let (s1, _) = next_step(None, code, 0);
        let (s2, step) = next_step(Some(&s1), code, DAY);
        assert_eq!(step, Step::ClearDownloadCache);
        // Another failure within the hour: step 3 is held, not skipped.
        let (s3, held) = next_step(Some(&s2), code, DAY + 3600);
        assert_eq!(held, Step::None);
        let (_, later) = next_step(Some(&s3), code, DAY + STEP_SPACING_SECS + 10);
        assert_eq!(later, Step::RestoreHealth);
    }

    #[test]
    fn another_code_starts_again() {
        let (s1, _) = next_step(None, "0x80240022", 0);
        let (s2, _) = next_step(Some(&s1), "0x80240022", DAY);
        let (_, step) = next_step(Some(&s2), "0x80240fff", 2 * DAY);
        assert_eq!(step, Step::None);
    }

    #[test]
    fn failures_with_their_own_handling_are_not_this_ladders() {
        assert!(is_other_handlings("install result code 4, 0x80070070: U"));
        assert!(is_other_handlings("install result code 4, 0x80070BC9: U"));
        assert!(is_other_handlings("NEEDS_REPAIR: KB1 still fails"));
        assert!(!is_other_handlings("install result code 4, 0x80240022: U"));
    }
}
