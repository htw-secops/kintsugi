//! The restart policy the server sends this host, and how it becomes the engine's [`RestartPolicy`].
//!
//! The server resolves the policy for each host from its department and sends it in the check-in answer
//! (`HostRestartPolicyDto`, hand-mirrored by [`ServerRestartPolicy`]); the agent never learns the department. The service
//! keeps the last one it was sent in `restart-policy-config.json`, so the watch that runs every minute needs no network, and
//! an older server that sends none leaves the agreed defaults in place.
//!
//! **Every value is checked against the same limits the server enforces, one by one.** A value out of range, an unreadable
//! quiet-hours window or an unknown snooze word falls back to its default and nothing else is lost: a policy the agent
//! cannot make sense of must not stop it applying the rest, or stop it warning anybody.

use serde::{Deserialize, Serialize};

use crate::config;
use crate::restart_policy::{QuietHours, RestartPolicy, Snooze, Treatment};

/// `HostRestartPolicyDto` on the server (`Kintsugi.Application/RestartPolicy/RestartPolicyDtos.cs`).
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ServerRestartPolicy {
    /// The deadline in whole days, rounded up. A server that predates `deadline_hours` sends only this; a newer one sends
    /// both, so an agent older than 0.78.0, which requires this field, still reads the check-in answer.
    pub deadline_days: u32,
    /// The deadline in hours (`RestartPolicySettings.DeadlineHours`, 1 to 1440), read in place of the days when present.
    #[serde(default)]
    pub deadline_hours: Option<u32>,
    pub quiet_hours: String,
    #[serde(default)]
    pub snooze_options: Vec<String>,
    pub busy_extension_hours: u32,
    pub final_warning_minutes: u32,
    pub countdown_minutes: u32,
    pub defer_during_calls: bool,
    pub treatment: String,
    #[serde(default)]
    pub advance_notice_hours: u32,
    /// How far the fleet has switched the policy on: `off`, `prompts` or `enforce` (`RestartPolicySettings.Rollout`). Absent
    /// from a server that predates it, which leaves the switch files alone deciding, as before. See [`Rollout`].
    #[serde(default)]
    pub rollout: Option<String>,
    /// Up this many days counts as a restart needed (`RestartPolicySettings.MaxUptimeDays`); 0 or absent is off. See
    /// [`days_up_past_limit`].
    #[serde(default)]
    pub max_uptime_days: Option<u32>,
    /// The PC is a week or more out of date and standard-treated: the one-hour schedule (`RestartPolicy::urgent`). Absent from a
    /// server that predates it, which is the regular schedule. Every other field here stays the regular value.
    #[serde(default)]
    pub urgent: bool,
}

/// The server's own ceiling for `maxUptimeDays` (`RestartPolicySettings.MaxMaxUptimeDays`).
const MAX_UPTIME_DAYS: u32 = 90;

/// How many whole days the host has been up, when that has reached `max_days`: the restart is then needed as if Windows had
/// asked for one. `None` below the limit, and when the limit is unset, 0 or past the server's own ceiling, which is off.
pub fn days_up_past_limit(uptime_secs: u64, max_days: Option<u32>) -> Option<u32> {
    let max_days = max_days.filter(|days| (1..=MAX_UPTIME_DAYS).contains(days))?;
    let days_up = uptime_secs / 86_400;
    (days_up >= u64::from(max_days)).then(|| u32::try_from(days_up).unwrap_or(u32::MAX))
}

/// The fleet's uptime limit as the server last sent it, read from the saved file on every call like [`current_rollout`], so
/// setting it back to 0 stops the next restart.
pub fn current_max_uptime_days() -> Option<u32> {
    load_from(&config::restart_policy_config_path()).and_then(|policy| policy.max_uptime_days)
}

/// The fleet's switch, which [`crate::restart_watch`] adds to this host's own switch files: the prompts are on where either
/// says so, and so is enforcement. A word this agent does not know reads as [`Rollout::Off`], so a newer server can never
/// make an older agent restart more than it was told to.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Rollout {
    Off,
    Prompts,
    Enforce,
}

impl Rollout {
    pub fn parse(word: Option<&str>) -> Rollout {
        match word {
            Some("prompts") => Rollout::Prompts,
            Some("enforce") => Rollout::Enforce,
            _ => Rollout::Off,
        }
    }

    pub fn prompts(self) -> bool {
        self != Rollout::Off
    }

    pub fn enforces(self) -> bool {
        self == Rollout::Enforce
    }
}

impl ServerRestartPolicy {
    /// The engine's policy for what the server sent, each value held to the server's own limits.
    pub fn to_policy(&self) -> RestartPolicy {
        let defaults = RestartPolicy::default();
        let in_range = |value: u32, low: u32, high: u32, fallback: u32| if (low..=high).contains(&value) { value } else { fallback };
        let treatment = Treatment::parse(&self.treatment);

        RestartPolicy {
            deadline_hours: self
                .deadline_hours
                .filter(|hours| (1..=60 * 24).contains(hours))
                .unwrap_or_else(|| in_range(self.deadline_days, 1, 60, defaults.deadline_hours / 24) * 24),
            quiet_hours: QuietHours::parse(&self.quiet_hours).unwrap_or(defaults.quiet_hours),
            snooze_options: self.snooze_options.iter().filter_map(|word| Snooze::parse(word)).collect(),
            busy_extension_hours: in_range(self.busy_extension_hours, 0, 168, defaults.busy_extension_hours),
            final_warning_minutes: in_range(self.final_warning_minutes, 5, 240, defaults.final_warning_minutes),
            countdown_minutes: in_range(self.countdown_minutes, 1, 30, defaults.countdown_minutes),
            defer_during_calls: self.defer_during_calls,
            treatment,
            advance_notice_hours: if treatment == Treatment::AdvanceNotice { in_range(self.advance_notice_hours, 1, 336, 24) } else { 0 },
            // Only the standard treatment, whatever the server says: an exempt or advance-notice host keeps its rule.
            urgent: self.urgent && treatment == Treatment::Standard,
            ..defaults
        }
    }
}

/// What the service saves after a check-in that carried a policy. Best effort: a failure is logged and the last one stays.
pub fn store(policy: &ServerRestartPolicy) {
    let path = config::restart_policy_config_path();
    let result = serde_json::to_string(policy).map_err(anyhow::Error::from).and_then(|text| std::fs::write(&path, text).map_err(Into::into));
    if let Err(err) = result {
        crate::logging::warn(&format!("could not save the restart policy the server sent: {err:#}"));
    }
}

fn load_from(path: &std::path::Path) -> Option<ServerRestartPolicy> {
    serde_json::from_str(&std::fs::read_to_string(path).ok()?).ok()
}

/// The policy to follow now: the server's last, or the agreed defaults when it has sent none (or the file is unreadable).
pub fn current_policy() -> RestartPolicy {
    load_from(&config::restart_policy_config_path()).map(|policy| policy.to_policy()).unwrap_or_default()
}

/// The fleet's switch as the server last sent it. Off when it has sent none or the file is unreadable: the switch files
/// then decide alone. Read from the saved file on every call, so a change reaches the minute watch at the next check-in
/// and the kill switch (the server's Off) is checked again right before a restart like the file is.
pub fn current_rollout() -> Rollout {
    load_from(&config::restart_policy_config_path()).map_or(Rollout::Off, |policy| Rollout::parse(policy.rollout.as_deref()))
}

#[cfg(test)]
mod tests {
    use super::*;

    fn standard() -> ServerRestartPolicy {
        ServerRestartPolicy {
            deadline_days: 3,
            deadline_hours: Some(72),
            quiet_hours: "22:00-05:00".to_string(),
            snooze_options: vec!["1h".into(), "4h".into(), "tonight".into()],
            busy_extension_hours: 24,
            final_warning_minutes: 30,
            countdown_minutes: 5,
            defer_during_calls: true,
            treatment: "standard".to_string(),
            advance_notice_hours: 0,
            rollout: None,
            max_uptime_days: None,
            urgent: false,
        }
    }

    #[test]
    fn up_past_the_limit_is_a_restart_needed_and_off_or_out_of_range_is_never() {
        const DAY: u64 = 86_400;
        assert_eq!(days_up_past_limit(7 * DAY - 1, Some(7)), None, "six days and 23:59:59 is not seven");
        assert_eq!(days_up_past_limit(7 * DAY, Some(7)), Some(7));
        assert_eq!(days_up_past_limit(30 * DAY + 5, Some(7)), Some(30), "the days said are the days up, not the limit");
        for off in [None, Some(0), Some(91)] {
            assert_eq!(days_up_past_limit(365 * DAY, off), None, "{off:?}");
        }

        let sent: ServerRestartPolicy = serde_json::from_str(
            r#"{"deadlineDays":1,"deadlineHours":8,"quietHours":"22:00-05:00","busyExtensionHours":0,"finalWarningMinutes":30,"countdownMinutes":5,"deferDuringCalls":true,"treatment":"standard","maxUptimeDays":7}"#,
        )
        .unwrap();
        assert_eq!(sent.max_uptime_days, Some(7));
        assert_eq!(standard().max_uptime_days, None, "a server that predates it sends none: off");
    }

    #[test]
    fn the_rollout_is_read_and_anything_unknown_or_missing_is_off() {
        assert_eq!(Rollout::parse(Some("enforce")), Rollout::Enforce);
        assert_eq!(Rollout::parse(Some("prompts")), Rollout::Prompts);
        for word in [None, Some("off"), Some("Enforce"), Some("everywhere")] {
            assert_eq!(Rollout::parse(word), Rollout::Off, "{word:?}");
        }
        assert!(Rollout::Enforce.prompts() && Rollout::Enforce.enforces());
        assert!(Rollout::Prompts.prompts() && !Rollout::Prompts.enforces());
        assert!(!Rollout::Off.prompts() && !Rollout::Off.enforces());

        let sent: ServerRestartPolicy = serde_json::from_str(
            r#"{"deadlineDays":3,"quietHours":"22:00-05:00","busyExtensionHours":24,"finalWarningMinutes":30,"countdownMinutes":5,"deferDuringCalls":true,"treatment":"standard","rollout":"enforce"}"#,
        )
        .unwrap();
        assert_eq!(Rollout::parse(sent.rollout.as_deref()), Rollout::Enforce);
        assert_eq!(standard().rollout, None, "a server that predates the rollout sends none");
    }

    #[test]
    fn the_servers_default_policy_is_the_engines_default() {
        assert_eq!(standard().to_policy(), RestartPolicy::default());
    }

    /// The JSON the server sends, in its camelCase names, with the fields an older or newer server may leave out.
    #[test]
    fn the_servers_json_is_read_and_missing_optional_fields_are_tolerated() {
        let json = r#"{"deadlineDays":7,"quietHours":"23:00-04:00","snoozeOptions":["1h"],"busyExtensionHours":12,
            "finalWarningMinutes":45,"countdownMinutes":10,"deferDuringCalls":false,"treatment":"advance-notice","adviceHours":9,"advanceNoticeHours":48}"#;

        let policy = serde_json::from_str::<ServerRestartPolicy>(json).unwrap().to_policy();

        assert_eq!((policy.deadline_hours, policy.busy_extension_hours, policy.final_warning_minutes, policy.countdown_minutes), (7 * 24, 12, 45, 10));
        assert!(!policy.defer_during_calls);
        assert_eq!(policy.snooze_options, vec![Snooze::OneHour]);
        assert_eq!(policy.quiet_hours, QuietHours::parse("23:00-04:00").unwrap());
        assert_eq!((policy.treatment, policy.advance_notice_hours), (Treatment::AdvanceNotice, 48));

        let bare = r#"{"deadlineDays":3,"quietHours":"22:00-05:00","busyExtensionHours":24,"finalWarningMinutes":30,"countdownMinutes":5,"deferDuringCalls":true,"treatment":"standard"}"#;
        assert!(serde_json::from_str::<ServerRestartPolicy>(bare).unwrap().to_policy().snooze_options.is_empty());
    }

    /// A value the agent cannot accept falls back on its own, and the rest of the policy still applies.
    #[test]
    fn a_value_out_of_range_or_unreadable_falls_back_alone() {
        let policy = ServerRestartPolicy {
            deadline_days: 0,
            deadline_hours: None,
            quiet_hours: "nonsense".to_string(),
            snooze_options: vec!["2h".into(), "4h".into()],
            busy_extension_hours: 999,
            final_warning_minutes: 5,
            countdown_minutes: 31,
            treatment: "who knows".to_string(),
            ..standard()
        }
        .to_policy();
        let defaults = RestartPolicy::default();

        assert_eq!(policy.deadline_hours, defaults.deadline_hours);
        assert_eq!(policy.quiet_hours, defaults.quiet_hours);
        assert_eq!(policy.busy_extension_hours, defaults.busy_extension_hours);
        assert_eq!(policy.countdown_minutes, defaults.countdown_minutes);
        assert_eq!(policy.final_warning_minutes, 5, "in range, so kept");
        assert_eq!(policy.snooze_options, vec![Snooze::FourHours], "an unknown word is dropped, not the whole list");
        assert_eq!(policy.treatment, Treatment::Standard);
    }

    /// A newer server sends hours and days; the hours win. An older one sends days alone, and they still work.
    #[test]
    fn the_deadline_is_read_in_hours_and_an_older_servers_days_still_work() {
        let both = r#"{"deadlineDays":1,"deadlineHours":8,"quietHours":"22:00-05:00","busyExtensionHours":24,"finalWarningMinutes":30,"countdownMinutes":5,"deferDuringCalls":true,"treatment":"standard"}"#;
        assert_eq!(serde_json::from_str::<ServerRestartPolicy>(both).unwrap().to_policy().deadline_hours, 8);

        let days_only = ServerRestartPolicy { deadline_days: 2, deadline_hours: None, ..standard() };
        assert_eq!(days_only.to_policy().deadline_hours, 48);

        let no_extension = ServerRestartPolicy { busy_extension_hours: 0, ..standard() };
        assert_eq!(no_extension.to_policy().busy_extension_hours, 0, "0 is none, not out of range");

        for out_of_range in [0, 60 * 24 + 1] {
            let policy = ServerRestartPolicy { deadline_days: 2, deadline_hours: Some(out_of_range), ..standard() };
            assert_eq!(policy.to_policy().deadline_hours, 48, "{out_of_range} hours falls back to the days");
        }
    }

    #[test]
    fn urgent_is_read_only_for_a_standard_host_and_an_older_server_sends_none() {
        let urgent = |treatment: &str, urgent| ServerRestartPolicy { treatment: treatment.to_string(), urgent, ..standard() }.to_policy().urgent;
        assert!(urgent("standard", true));
        assert!(!urgent("standard", false));
        assert!(!urgent("exempt", true) && !urgent("advance-notice", true), "a department's rule is kept");
        assert!(urgent("who knows", true), "an unknown word is the standard treatment");

        let sent: ServerRestartPolicy = serde_json::from_str(
            r#"{"deadlineDays":1,"deadlineHours":8,"quietHours":"22:00-05:00","busyExtensionHours":0,"finalWarningMinutes":30,"countdownMinutes":5,"deferDuringCalls":true,"treatment":"standard","urgent":true}"#,
        )
        .unwrap();
        assert!(sent.urgent && sent.to_policy().urgent);
        assert_eq!((sent.to_policy().deadline_hours, sent.to_policy().final_warning_minutes, sent.to_policy().countdown_minutes), (8, 30, 5), "the regular values stay");
        let older: ServerRestartPolicy = serde_json::from_str(
            r#"{"deadlineDays":1,"quietHours":"22:00-05:00","busyExtensionHours":0,"finalWarningMinutes":30,"countdownMinutes":5,"deferDuringCalls":true,"treatment":"standard"}"#,
        )
        .unwrap();
        assert!(!older.urgent);
    }

    #[test]
    fn advance_notice_hours_apply_only_to_an_advance_notice_host_and_are_kept_in_range() {
        let notice = |hours, treatment: &str| ServerRestartPolicy { advance_notice_hours: hours, treatment: treatment.to_string(), ..standard() }.to_policy();

        assert_eq!(notice(48, "advance-notice").advance_notice_hours, 48);
        assert_eq!(notice(0, "advance-notice").advance_notice_hours, 24, "an advance-notice host always gets a heads-up");
        assert_eq!(notice(400, "advance-notice").advance_notice_hours, 24);
        assert_eq!(notice(48, "standard").advance_notice_hours, 0);
        assert_eq!(notice(48, "exempt").treatment, Treatment::Exempt);
    }

    #[test]
    fn what_is_saved_is_what_is_read_and_a_missing_or_damaged_file_means_the_defaults() {
        let dir = std::env::temp_dir().join(format!("kintsugi-restart-config-{}", std::process::id()));
        std::fs::create_dir_all(&dir).unwrap();
        let path = dir.join("restart-policy-config.json");
        let policy = ServerRestartPolicy { deadline_days: 7, treatment: "advance-notice".to_string(), advance_notice_hours: 48, ..standard() };

        std::fs::write(&path, serde_json::to_string(&policy).unwrap()).unwrap();
        assert_eq!(load_from(&path), Some(policy));
        std::fs::write(&path, "not json").unwrap();
        assert_eq!(load_from(&path), None);
        assert_eq!(load_from(&dir.join("missing.json")), None);
        let _ = std::fs::remove_dir_all(&dir);
    }
}
