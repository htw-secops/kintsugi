//! The card in the corner of the screen while Windows installs an update (IP-1278): "Updating Windows. Please don't restart
//! or turn off your computer", which turns into how it came out. See "The update card" in this agent's CLAUDE.md.
//!
//! The service decides what the card says (`update_notice::notice`, carried on the restart prompt's 30-second poll); this
//! module draws it on the notification-area thread, like `progress_window`, and never on the restart prompt's modal thread.
//! `decide` is the pure half: which card, if any, given what this tray has already shown and whether the person closed it.

use std::cell::RefCell;

use crate::branding::Branding;
use crate::popup::{Button, ButtonStyle, Card, Modeless, NO_FOCUS};
use crate::update_notice::{Notice, Phase};

/// The small capitals above every card's title.
const EYEBROW: &str = "Windows update";

/// What this tray has shown, so a card the person closed stays closed for that install and a new install shows again.
#[derive(Debug, Default, PartialEq, Eq)]
pub struct Tracker {
    /// The install this tray has put an installing or finishing card up for. A finished phase is shown for it, whether or not
    /// the install crossed a restart.
    seen: Option<u64>,
    /// The install whose finished card the person closed.
    dismissed: Option<u64>,
    /// What is on screen now (the run and the phase), if the tray put a card up and has not taken it down.
    showing: Option<(u64, Phase)>,
}

impl Tracker {
    /// Whether the card on screen is a finished one, which a person can close.
    fn showing_finished(&self) -> bool {
        self.showing.is_some_and(|(_, phase)| is_finished(phase))
    }
}

fn is_finished(phase: Phase) -> bool {
    matches!(phase, Phase::RestartNeeded | Phase::Completed | Phase::NotFinished | Phase::RolledBack)
}

/// The card to show now, or `None` to hide it. `user_closed` says the finished card this tray had up is gone from the screen
/// without the tray taking it down: the person closed it.
///
/// - No notice: hide.
/// - Presenting, or a full-screen app: hide, and change nothing else (it is shown again when that ends).
/// - Installing or finishing: that card, and this install is the one seen.
/// - A finished phase: its card only for an install this tray showed an installing or finishing card for, or one that crossed a
///   restart (so someone signing in afterwards is told how it came out), and never once that install's card was closed.
pub fn decide(tracker: &mut Tracker, notice: Option<Notice>, presenting: bool, user_closed: bool) -> Option<Card> {
    if user_closed {
        if let Some((run, _)) = tracker.showing {
            tracker.dismissed = Some(run);
        }
        tracker.showing = None;
    }
    let shown = |tracker: &mut Tracker, notice: Notice| {
        tracker.showing = Some((notice.run, notice.phase));
        Some(card_for(notice.phase))
    };
    let Some(notice) = notice else {
        tracker.showing = None;
        return None;
    };
    if presenting {
        tracker.showing = None;
        return None;
    }
    match notice.phase {
        Phase::Installing | Phase::Finishing => {
            tracker.seen = Some(notice.run);
            shown(tracker, notice)
        }
        _ if tracker.dismissed == Some(notice.run) => {
            tracker.showing = None;
            None
        }
        _ if tracker.seen == Some(notice.run) || notice.after_restart => shown(tracker, notice),
        _ => {
            tracker.showing = None;
            None
        }
    }
}

/// What each phase says. Wording is the card's brief, word for word. No card names Kintsugi, the PC or anyone, or offers a
/// restart: restarts stay with the restart prompts and their policy. The two that say "don't restart" have no button, so
/// nothing can be closed by accident while an install runs; the others have OK, and no button has the focus (`NO_FOCUS`), since
/// the card appears unasked and Return must not close it.
pub fn card_for(phase: Phase) -> Card {
    let ok = || vec![Button { label: "OK".to_string(), style: ButtonStyle::Primary }];
    let (title, body, note, buttons) = match phase {
        Phase::Installing => (
            "Updating Windows",
            "Please don't restart or turn off your computer until this message says the update has finished. You can keep working in the meantime.",
            Some("This can take up to an hour. If it's a laptop, keep it plugged in with the lid open."),
            Vec::new(),
        ),
        Phase::Finishing => (
            "Finishing the Windows update",
            "Your computer restarted to install the update, and it's now being checked. Please don't restart or turn off your computer until this message says it has finished.",
            Some("This usually takes a few minutes."),
            Vec::new(),
        ),
        Phase::RestartNeeded => (
            "Windows update installed",
            "It's safe to restart now. Your computer needs a restart to finish the update.",
            Some("While it restarts, Windows shows its own progress screen. Leave it to finish, which can take a while."),
            ok(),
        ),
        Phase::Completed => ("Windows update completed", "You can restart or turn off your computer as normal.", None, ok()),
        Phase::NotFinished => (
            "The Windows update didn't finish",
            "You can keep using your computer, and restart or turn it off as normal. The update will be tried again later, and IT can see what happened.",
            None,
            ok(),
        ),
        Phase::RolledBack => (
            "The Windows update was undone",
            "Windows couldn't finish the update, so it put your computer back the way it was. Your files and apps are as you left them. IT can see what happened.",
            None,
            ok(),
        ),
    };
    Card {
        eyebrow: EYEBROW.to_string(),
        title: title.to_string(),
        body: Some(body.to_string()),
        rows: Vec::new(),
        more: 0,
        callout: None,
        progress: None,
        note: note.map(str::to_string),
        footer_note: None,
        buttons,
        focused: NO_FOCUS,
    }
}

thread_local! {
    // Only ever touched from the notification-area thread, which created the window and pumps its messages: a window
    // belongs to its thread, so a thread-local is exactly the right scope, as for `progress_window`.
    static WINDOW: RefCell<Option<Modeless>> = const { RefCell::new(None) };
    static TRACKER: RefCell<Tracker> = RefCell::new(Tracker::default());
}

/// Puts the card up, updates it or takes it down, to match the service's latest answer. Called on every poll by
/// `tray_menu` (`WM_UPDATE_NOTICE`), on the UI thread: the only caller.
pub fn apply(notice: Option<Notice>, presenting: bool) {
    WINDOW.with(|window_cell| {
        TRACKER.with(|tracker_cell| {
            let mut window = window_cell.borrow_mut();
            let mut tracker = tracker_cell.borrow_mut();
            // SAFETY: this is the notification-area thread, which created the window and pumps messages for the life of the
            // process, and the only thread that touches it.
            let visible = window.as_ref().is_some_and(|window| unsafe { window.is_visible() });
            let user_closed = tracker.showing_finished() && !visible;
            let before = tracker.showing;
            let card = decide(&mut tracker, notice, presenting, user_closed);
            if tracker.showing != before {
                if let Some((run, phase)) = tracker.showing {
                    crate::logging::info(&format!("update card: showing {phase:?} for the install that began at {run}"));
                } else if before.is_some() {
                    crate::logging::info(if user_closed { "update card: closed by the person" } else { "update card: taken down" });
                }
            }
            match card {
                None => {
                    if let Some(window) = window.as_ref() {
                        // SAFETY: as above.
                        unsafe { window.hide() };
                    }
                }
                Some(card) => unsafe {
                    // SAFETY: as above.
                    match window.as_ref() {
                        Some(existing) => existing.update(card),
                        None => match Modeless::create_pinned(card, &Branding::current()) {
                            Some(created) => *window = Some(created),
                            None => {
                                crate::logging::warn("could not create the update card; the update will carry on without it");
                                return;
                            }
                        },
                    }
                    if let Some(window) = window.as_ref() {
                        window.show_without_focus();
                    }
                },
            }
        });
    });
}

#[cfg(test)]
mod tests {
    use super::*;

    const RUN: u64 = 1_000;

    fn notice(run: u64, phase: Phase, after_restart: bool) -> Option<Notice> {
        Some(Notice { run, phase, after_restart })
    }

    fn title(card: Option<Card>) -> Option<String> {
        card.map(|card| card.title)
    }

    #[test]
    fn no_notice_hides_the_card() {
        let mut tracker = Tracker::default();

        assert_eq!(decide(&mut tracker, None, false, false), None);
        assert_eq!(tracker.showing, None);
    }

    #[test]
    fn installing_and_finishing_show_their_cards_and_mark_the_install_seen() {
        let mut tracker = Tracker::default();

        assert_eq!(title(decide(&mut tracker, notice(RUN, Phase::Installing, false), false, false)).as_deref(), Some("Updating Windows"));
        assert_eq!(tracker.seen, Some(RUN));
        let mut other = Tracker::default();
        assert_eq!(
            title(decide(&mut other, notice(RUN, Phase::Finishing, true), false, false)).as_deref(),
            Some("Finishing the Windows update")
        );
        assert_eq!(other.seen, Some(RUN));
    }

    #[test]
    fn presenting_hides_the_card_and_changes_nothing_else_so_it_comes_back() {
        let mut tracker = Tracker::default();
        decide(&mut tracker, notice(RUN, Phase::Installing, false), false, false);

        assert_eq!(decide(&mut tracker, notice(RUN, Phase::Installing, false), true, false), None);
        assert_eq!((tracker.seen, tracker.dismissed), (Some(RUN), None));
        assert!(decide(&mut tracker, notice(RUN, Phase::Installing, false), false, false).is_some(), "shown again when it ends");
    }

    #[test]
    fn a_finished_card_for_an_install_this_tray_watched_is_shown() {
        let mut tracker = Tracker::default();
        decide(&mut tracker, notice(RUN, Phase::Installing, false), false, false);

        for phase in [Phase::RestartNeeded, Phase::Completed, Phase::NotFinished, Phase::RolledBack] {
            assert!(decide(&mut tracker, notice(RUN, phase, false), false, false).is_some(), "{phase:?}");
        }
    }

    /// Somebody who signs in after an install that did not cross a restart is not told about it.
    #[test]
    fn a_finished_phase_for_an_unseen_install_is_shown_only_if_it_crossed_a_restart() {
        let mut tracker = Tracker::default();

        assert_eq!(decide(&mut tracker, notice(RUN, Phase::Completed, false), false, false), None);
        assert_eq!(tracker.showing, None);
        assert_eq!(title(decide(&mut tracker, notice(RUN, Phase::Completed, true), false, false)).as_deref(), Some("Windows update completed"));
        assert_eq!(title(decide(&mut Tracker::default(), notice(RUN, Phase::RolledBack, true), false, false)).as_deref(), Some("The Windows update was undone"));
    }

    #[test]
    fn a_closed_finished_card_stays_closed_for_that_install_and_a_new_install_shows_again() {
        let mut tracker = Tracker::default();
        decide(&mut tracker, notice(RUN, Phase::Installing, false), false, false);
        decide(&mut tracker, notice(RUN, Phase::Completed, false), false, false);
        assert!(tracker.showing_finished());

        // The next poll finds the card gone from the screen.
        assert_eq!(decide(&mut tracker, notice(RUN, Phase::Completed, false), false, true), None);
        assert_eq!(tracker.dismissed, Some(RUN));
        assert_eq!(decide(&mut tracker, notice(RUN, Phase::Completed, false), false, false), None, "still closed");

        let second = RUN + 5_000;
        assert!(decide(&mut tracker, notice(second, Phase::Installing, false), false, false).is_some(), "a second run shows again");
        assert!(decide(&mut tracker, notice(second, Phase::Completed, false), false, false).is_some());
    }

    #[test]
    fn closing_a_card_for_an_older_run_does_not_hide_a_newer_runs_finished_card() {
        let mut tracker = Tracker { dismissed: Some(RUN), seen: Some(RUN + 10), ..Tracker::default() };

        assert!(decide(&mut tracker, notice(RUN + 10, Phase::NotFinished, false), false, false).is_some());
    }

    #[test]
    fn the_cards_the_window_has_no_say_in_are_not_marked_closed_when_the_tray_hid_them_itself() {
        let mut tracker = Tracker::default();
        decide(&mut tracker, notice(RUN, Phase::Installing, false), false, false);
        decide(&mut tracker, notice(RUN, Phase::Completed, false), false, false);
        // Presenting takes it down; the next poll must not read the empty screen as the person closing it.
        decide(&mut tracker, notice(RUN, Phase::Completed, false), true, false);

        assert!(!tracker.showing_finished());
        assert!(decide(&mut tracker, notice(RUN, Phase::Completed, false), false, false).is_some());
    }

    #[test]
    fn the_six_cards_say_what_the_brief_says_and_the_two_that_say_dont_restart_have_no_button() {
        let expect = [
            (Phase::Installing, "Updating Windows", 0),
            (Phase::Finishing, "Finishing the Windows update", 0),
            (Phase::RestartNeeded, "Windows update installed", 1),
            (Phase::Completed, "Windows update completed", 1),
            (Phase::NotFinished, "The Windows update didn't finish", 1),
            (Phase::RolledBack, "The Windows update was undone", 1),
        ];
        for (phase, title, buttons) in expect {
            let card = card_for(phase);

            assert_eq!(card.title, title);
            assert_eq!(card.eyebrow, "Windows update");
            assert_eq!(card.buttons.len(), buttons, "{title}");
            if buttons == 1 {
                assert_eq!(card.buttons[0].label, "OK");
            }
            assert_eq!(card.focused, NO_FOCUS, "{title}: Return must not close a card that appears unasked");
        }
    }

    #[test]
    fn no_card_says_kintsugi_or_offers_a_restart() {
        for phase in [Phase::Installing, Phase::Finishing, Phase::RestartNeeded, Phase::Completed, Phase::NotFinished, Phase::RolledBack] {
            let card = card_for(phase);
            let mut words = vec![card.eyebrow.clone(), card.title.clone()];
            words.extend(card.body.clone());
            words.extend(card.note.clone());
            words.extend(card.buttons.iter().map(|button| button.label.clone()));

            for word in words {
                assert!(!word.to_lowercase().contains("kintsugi"), "{phase:?}: {word}");
                assert!(!word.contains("Restart now"), "{phase:?}: {word}");
            }
        }
    }

    #[test]
    fn the_installing_and_finishing_wording_is_exact() {
        let installing = card_for(Phase::Installing);
        assert_eq!(
            installing.body.as_deref(),
            Some("Please don't restart or turn off your computer until this message says the update has finished. You can keep working in the meantime.")
        );
        assert_eq!(installing.note.as_deref(), Some("This can take up to an hour. If it's a laptop, keep it plugged in with the lid open."));
        assert_eq!(card_for(Phase::Finishing).note.as_deref(), Some("This usually takes a few minutes."));
        assert_eq!(card_for(Phase::Completed).body.as_deref(), Some("You can restart or turn off your computer as normal."));
    }
}
