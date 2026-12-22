//! Tells the person at a laptop to plug in when Windows updates wait only for mains power (IP-1333).
//!
//! The agent installs Windows updates, feature upgrades and the repair ladder only on mains power
//! (`update_download::battery`, `feature_update::host_blocks`, `update_repair::repair_blocked`), so a laptop that is never
//! plugged in is never updated, and until now nobody said so. The server's Autonomy page names the hold ("Waiting for
//! mains power"); this is the other half: one card on the person's screen.
//!
//! **The service decides, the tray draws.** [`tick`] (hourly, after the check-in) and [`note_held`] keep
//! `battery-notice.json`: `battery_hold_since`, set when something is held by battery and cleared once the PC is on mains.
//! [`take_notice`] rides on the tray's 30-second poll like the disk clean-up's Downloads warning
//! (`disk_cleanup::take_notice`), so the request from the tray side is only a prompt: [`should_show`] decides, from the
//! service's own state and clock. The card shows when the hold has lasted [`HOLD_MIN_SECS`] (an hour), somebody is
//! signed in (the poll comes from their tray), the device's local time is 08:00 to 18:00, and none was shown in the last
//! [`NOTICE_GAP_SECS`] (4 hours, `battery_notice_at`). One OK button; nothing is asked of the person but a charger.
//! An older tray ignores the card and shows the same words as a balloon.

use std::sync::Mutex;

use serde::{Deserialize, Serialize};

use crate::{config, logging};

/// How long updates must have been held by battery before the person is told: a laptop unplugged for a meeting is not nagged.
pub(crate) const HOLD_MIN_SECS: u64 = 60 * 60;
/// The least time between two cards.
pub(crate) const NOTICE_GAP_SECS: u64 = 4 * 60 * 60;
/// Local time the card may show: 08:00 to 18:00.
pub(crate) const FROM_MINUTE: u32 = 8 * 60;
pub(crate) const TO_MINUTE: u32 = 18 * 60;

const TITLE: &str = "Plug in your laptop";
const TEXT: &str = "Windows updates are waiting and need mains power to install. Plug in your charger and leave it on: Kintsugi finishes the update by itself.";
const BODY: &str = "Windows updates are waiting and need mains power to install.";
const ACTION_TITLE: &str = "Plug in your charger";
const ACTION: &str = "Plug in your charger and leave it on: Kintsugi finishes the update by itself.";

#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(default)]
struct State {
    /// When the first pass saw something held by battery, epoch seconds. Cleared on mains.
    battery_hold_since: Option<u64>,
    /// When the card was last handed to the tray.
    battery_notice_at: Option<u64>,
}

impl State {
    fn load() -> State {
        std::fs::read_to_string(config::battery_notice_state_path()).ok().and_then(|text| serde_json::from_str(&text).ok()).unwrap_or_default()
    }

    fn save(&self) {
        let path = config::battery_notice_state_path();
        if let Err(err) = serde_json::to_string(self).map_err(anyhow::Error::from).and_then(|text| std::fs::write(&path, text).map_err(Into::into)) {
            logging::warn(&format!("battery notice: could not save {}: {err:#}", path.display()));
        }
    }
}

/// Guards `battery-notice.json`: the hourly tick and the tray's poll (on the restart worker) both write it.
static STATE_LOCK: Mutex<()> = Mutex::new(());

/// Whether to show the card now. Pure. A hold or a notice stamped later than `now` was written while the clock was
/// ahead: the hold then counts as not yet an hour old, and the notice as never shown (the stamp it is replaced by corrects it).
pub(crate) fn should_show(hold_since: Option<u64>, now: u64, local_minute: u32, last_notice: Option<u64>, someone_signed_in: bool) -> bool {
    let Some(since) = hold_since else { return false };
    if !someone_signed_in || !(FROM_MINUTE..TO_MINUTE).contains(&local_minute) {
        return false;
    }
    if now.saturating_sub(since) < HOLD_MIN_SECS || since > now {
        return false;
    }
    last_notice.is_none_or(|at| at > now || now - at >= NOTICE_GAP_SECS)
}

/// What the hourly pass learns: the PC is on battery with Windows updates (or a feature upgrade) waiting and room on the
/// disk, so battery alone holds them. `held_by_battery` false (on mains, or nothing waiting) ends the hold.
pub(crate) fn tick(held_by_battery: bool, on_battery: bool, now: u64) {
    let _guard = STATE_LOCK.lock().unwrap_or_else(|poisoned| poisoned.into_inner());
    let mut state = State::load();
    let before = state.clone();
    state.battery_hold_since = next_hold(state.battery_hold_since, held_by_battery, on_battery, now);
    if state != before {
        state.save();
    }
}

/// The hold's start after a pass. On mains it ends; on battery with nothing waiting it also ends (nothing is held); held
/// keeps its first time.
pub(crate) fn next_hold(since: Option<u64>, held_by_battery: bool, on_battery: bool, now: u64) -> Option<u64> {
    if !on_battery || !held_by_battery {
        return None;
    }
    Some(since.unwrap_or(now))
}

/// Whether Windows updates wait on this PC: the check-in's search found one (`None`, unreadable, counts as none, so a failing
/// search never nags), it offers a feature upgrade, or the patching policy's target release is set and not reached. The last
/// is what a PC held by the feature upgrade's repair has: Windows Update offers it nothing, so the search finds nothing, yet
/// the repair waits for mains (IP-1333 review).
pub(crate) fn updates_waiting(
    search_found: Option<bool>,
    upgrade_offered: bool,
    target: Option<crate::feature_update::Release>,
    current: Option<crate::feature_update::Release>,
) -> bool {
    search_found == Some(true) || upgrade_offered || target.is_some_and(|target| current.is_some_and(|current| current < target))
}

/// A repair that waits because the PC is on battery says so here, so a PC held only by a repair is told too.
pub(crate) fn note_held() {
    tick(true, true, now_epoch());
}

/// The card for the tray's poll, once: stamps it shown. `None` unless [`should_show`] says so and the PC is still on battery.
pub fn take_notice() -> Option<crate::restart_prompt::Notice> {
    let _guard = STATE_LOCK.lock().unwrap_or_else(|poisoned| poisoned.into_inner());
    let mut state = State::load();
    state.battery_hold_since?;
    // One OK answers whichever notice's card is up, and the Downloads warning's answer starts the hour before files are deleted.
    if crate::disk_cleanup::warning_awaits_answer() {
        return None;
    }
    let now = now_epoch();
    // The tick is hourly; the charger may have gone in since.
    if !crate::update_download::battery().is_some_and(|(on_battery, _)| on_battery) {
        return None;
    }
    // A poll is the tray's, so somebody is signed in with it running; the sessions are asked all the same.
    let signed_in = crate::presence::user_sessions().is_ok_and(|sessions| !sessions.is_empty());
    if !should_show(state.battery_hold_since, now, crate::restart_watch::local_minute_of_day(), state.battery_notice_at, signed_in) {
        return None;
    }
    state.battery_notice_at = Some(now);
    state.save();
    logging::info("battery notice: asking the person to plug in, as Windows updates have waited over an hour for mains power");
    Some(notice())
}

/// The card, and for a tray too old to draw it the balloon with the same words.
pub(crate) fn notice() -> crate::restart_prompt::Notice {
    crate::restart_prompt::Notice {
        title: TITLE.to_string(),
        text: TEXT.to_string(),
        popup: Some(crate::restart_prompt::NoticePopup {
            eyebrow: "Power".to_string(),
            body: BODY.to_string(),
            warning_title: ACTION_TITLE.to_string(),
            warning: ACTION.to_string(),
            open_downloads: false,
        }),
        kind: Some(crate::restart_prompt::NoticeKind::PlugIn),
    }
}

fn now_epoch() -> u64 {
    std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH).map(|d| d.as_secs()).unwrap_or(0)
}

#[cfg(test)]
mod tests {
    use super::*;

    const NOW: u64 = 1_800_000_000;
    const NOON: u32 = 12 * 60;
    const HOUR: u64 = 3600;

    fn show(hold: Option<u64>, minute: u32, last: Option<u64>, signed_in: bool) -> bool {
        should_show(hold, NOW, minute, last, signed_in)
    }

    #[test]
    fn it_shows_after_an_hour_on_battery_in_the_working_day_when_somebody_is_there() {
        assert!(show(Some(NOW - HOUR), NOON, None, true));
        assert!(show(Some(NOW - 30 * HOUR), NOON, Some(NOW - NOTICE_GAP_SECS), true));
    }

    #[test]
    fn it_waits_for_the_hold_to_last_an_hour() {
        assert!(!show(Some(NOW - HOUR + 1), NOON, None, true));
        assert!(!show(None, NOON, None, true));
        // Written while the clock was ahead.
        assert!(!show(Some(NOW + 5), NOON, None, true));
    }

    #[test]
    fn it_shows_only_between_eight_and_six_local_time() {
        assert!(!show(Some(NOW - HOUR), 7 * 60 + 59, None, true));
        assert!(show(Some(NOW - HOUR), 8 * 60, None, true));
        assert!(show(Some(NOW - HOUR), 17 * 60 + 59, None, true));
        assert!(!show(Some(NOW - HOUR), 18 * 60, None, true));
        assert!(!show(Some(NOW - HOUR), 0, None, true));
    }

    #[test]
    fn it_shows_only_to_somebody_signed_in() {
        assert!(!show(Some(NOW - HOUR), NOON, None, false));
    }

    #[test]
    fn it_shows_at_most_once_in_four_hours() {
        assert!(!show(Some(NOW - 9 * HOUR), NOON, Some(NOW - NOTICE_GAP_SECS + 1), true));
        assert!(show(Some(NOW - 9 * HOUR), NOON, Some(NOW - NOTICE_GAP_SECS), true));
        // A notice stamped in the future (the clock was ahead) does not silence it for ever.
        assert!(show(Some(NOW - 9 * HOUR), NOON, Some(NOW + 10 * HOUR), true));
    }

    #[test]
    fn the_hold_starts_on_battery_keeps_its_first_time_and_ends_on_mains() {
        assert_eq!(next_hold(None, true, true, 100), Some(100));
        assert_eq!(next_hold(Some(100), true, true, 5000), Some(100));
        assert_eq!(next_hold(Some(100), true, false, 5000), None, "plugged in");
        assert_eq!(next_hold(Some(100), false, true, 5000), None, "nothing waiting, or the disk is what holds it");
        assert_eq!(next_hold(None, false, true, 5000), None);
    }

    #[test]
    fn a_hold_stamped_by_a_repair_survives_the_next_hourly_pass() {
        // Hour 0: the repair waits on battery and notes it. Hour 1: the pass sees an unreached target as waiting, so the
        // hold keeps its first time instead of being cleared and restamped (which would never reach an hour).
        let first = next_hold(None, true, true, 1000);
        let next_pass = next_hold(first, true, true, 1000 + HOUR);
        let repair_again = next_hold(next_pass, true, true, 1000 + HOUR + 5);
        assert_eq!(repair_again, Some(1000));
        assert!(should_show(repair_again, 1000 + HOUR, NOON, None, true));
    }

    #[test]
    fn a_target_not_yet_reached_counts_as_updates_waiting() {
        let target = Some((26, 2));
        assert!(updates_waiting(None, false, target, Some((25, 2))), "the repair's PC: nothing offered, target not reached");
        assert!(!updates_waiting(None, false, target, Some((26, 2))), "reached");
        assert!(!updates_waiting(Some(false), false, target, None), "current unreadable: not assumed behind");
        assert!(!updates_waiting(None, false, None, Some((25, 2))), "no target");
        assert!(updates_waiting(Some(true), false, None, None));
        assert!(updates_waiting(None, true, None, None));
    }

    #[test]
    fn the_card_has_the_words_and_one_ok_button_and_an_older_tray_gets_the_balloon() {
        let notice = notice();
        let card = crate::restart_prompt::notice_card(&notice.title, notice.popup.as_ref().unwrap());
        assert_eq!(card.title, "Plug in your laptop");
        assert_eq!(notice.text, "Windows updates are waiting and need mains power to install. Plug in your charger and leave it on: Kintsugi finishes the update by itself.");
        assert_eq!(card.buttons.iter().map(|button| button.label.as_str()).collect::<Vec<_>>(), ["OK"]);
        assert_eq!(format!("{} {}", BODY, ACTION), TEXT);
        let older: serde_json::Value = serde_json::from_str(&serde_json::to_string(&notice).unwrap()).unwrap();
        assert_eq!(older["title"].as_str(), Some(TITLE));
    }

    #[test]
    fn the_notice_fits_a_tray_balloon() {
        // NOTIFYICONDATAW's szInfoTitle and szInfo hold 64 and 256 UTF-16 units, with the NUL.
        assert!(TITLE.encode_utf16().count() < 64 && TEXT.encode_utf16().count() < 256);
    }

    #[test]
    fn the_state_file_reads_what_it_wrote_and_tolerates_a_missing_field() {
        let state = State { battery_hold_since: Some(5), battery_notice_at: Some(9) };
        assert_eq!(serde_json::from_str::<State>(&serde_json::to_string(&state).unwrap()).unwrap(), state);
        assert_eq!(serde_json::from_str::<State>("{}").unwrap(), State::default());
    }
}
