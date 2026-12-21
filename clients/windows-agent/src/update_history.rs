//! Windows' own update history, sent to the server so the host page's Update history tab can show it.
//!
//! Read-only: `IUpdateSearcher.QueryHistory` through PowerShell, the newest [`MAX_ENTRIES`] entries, once per hourly
//! check-in. The whole list is sent every time and the server replaces what it had, so it needs no persistent state. A
//! failed install in it is what the server files, explains and retries (`UpdateHistoryFailureSync`, see "Windows' own
//! update history" in src/CLAUDE.md), and the report is also what raises that retry, so an hourly send is needed even
//! when nothing changed. Errors are logged and swallowed: nothing here may stop a check-in.
//!
//! Hand-mirrored with `ReportUpdateHistoryCommand` (Kintsugi.Application/UpdateHistory/), camelCase.

use anyhow::{Context, Result};
use serde::Serialize;

use crate::config::Config;
use crate::logging;
use crate::os_update::{is_update_id, run_powershell_within, truncate_to_char_boundary, UTF8_OUTPUT};
use crate::update_diagnostics::Scan;

/// Scoped to a single scheduled pass. A clean scan can support a Framework
/// confirmation only if history arrives within five minutes of registration.
/// Keep the usual later send for other scans and failed registrations.
#[derive(Default)]
pub struct HourlyHistory {
    attempted: bool,
}

impl HourlyHistory {
    pub fn registered(&mut self, scan: Option<Scan>, available: Option<bool>, restart: Option<bool>, report: impl FnOnce()) {
        if matches!(scan, Some(Scan { result_code: 2, updates_found: 0 })) && available == Some(false) && restart == Some(false) {
            self.send_once(report);
        }
    }

    pub fn send_once(&mut self, report: impl FnOnce()) {
        if !self.attempted {
            self.attempted = true;
            report();
        }
    }
}

/// The server accepts 200; the newest 100 cover weeks of Windows Update.
const MAX_ENTRIES: usize = 100;
/// Under the server's title limit.
const MAX_TITLE_BYTES: usize = 512;
/// A COM query that hangs must not hold the service thread.
const BUDGET: std::time::Duration = std::time::Duration::from_secs(2 * 60);

// The history records attempts, including installations that have since been rolled back.
// Ask Windows Update independently, from the local store only. Keep the optional lookup
// separate so even a timeout still delivers the ordinary history and failure information.
const INSTALLED_BUDGET: std::time::Duration = std::time::Duration::from_secs(15);
const INSTALLED_SCRIPT: &str = r#"
$ErrorActionPreference = 'Stop'
$searcher = (New-Object -ComObject Microsoft.Update.Session).CreateUpdateSearcher()
$searcher.Online = $false
$result = $searcher.Search("IsInstalled=1 and Type='Software'")
if ([int]$result.ResultCode -ne 2 -or $result.Warnings.Count -ne 0) { return }
foreach ($u in $result.Updates) {
  if ($u.Title -cnotmatch '\A20[0-9]{2}-(?:0[1-9]|1[0-2]) \.NET Framework Security Update \(KB([0-9]{6,8})\)\z') { continue }
  if ($u.IsInstalled -ne $true -or $u.RebootRequired -ne $false) { continue }
  if ($u.KBArticleIDs.Count -ne 1 -or $u.KBArticleIDs.Item(0) -cne $Matches[1]) { continue }
  'I|{0}|{1}' -f $u.Identity.UpdateID, $u.Title
}
'DONE'
"#;

/// One line per entry: `H|<unix seconds>|<update id>|<operation>|<result code>|<0xHRESULT>|<title>`. The title is last
/// because it is the only field that can hold a `|`.
const SCRIPT: &str = r#"$ErrorActionPreference = 'Stop'
$searcher = (New-Object -ComObject Microsoft.Update.Session).CreateUpdateSearcher()
$count = [Math]::Min($searcher.GetTotalHistoryCount(), 100)
if ($count -gt 0) {
  $history = $searcher.QueryHistory(0, $count)
  if ($history.Count -ne $count) { 'INCOMPLETE' }
  foreach ($e in $history) {
    $when = [DateTimeOffset]::new([DateTime]::SpecifyKind($e.Date, [DateTimeKind]::Utc)).ToUnixTimeSeconds()
    $id = ''
    try { $id = $e.UpdateIdentity.UpdateID } catch { }
    $title = ([string]$e.Title) -replace '[\r\n|]+', ' '
    'H|{0}|{1}|{2}|{3}|0x{4:X8}|{5}' -f $when, $id, $e.Operation, $e.ResultCode, ([int]$e.HResult), $title
  }
}
'DONE'
"#;

#[derive(Debug, Clone, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
struct Entry {
    occurred_utc: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    update_id: Option<String>,
    title: String,
    operation: &'static str,
    result: &'static str,
    #[serde(skip_serializing_if = "Option::is_none")]
    error_code: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    installed_on_build: Option<String>,
    #[serde(skip)]
    zero_hresult: bool,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct Request<'a> {
    serial_number: &'a str,
    entries: Vec<Entry>,
}

/// Reads the script's output. Without the `DONE` line the read was cut short and nothing is sent: a partial list would
/// replace the server's whole one. A line that does not parse, or an operation that is neither install nor uninstall, is skipped.
fn parse(output: &str) -> Option<Vec<Entry>> {
    if !output.lines().any(|line| line.trim() == "DONE") {
        return None;
    }
    let mut entries: Vec<Entry> = output.lines().filter_map(|line| parse_line(line.trim())).collect();
    entries.truncate(MAX_ENTRIES);
    Some(entries)
}

fn parse_line(line: &str) -> Option<Entry> {
    let mut parts = line.strip_prefix("H|")?.splitn(6, '|');
    let seconds: i64 = parts.next()?.parse().ok()?;
    let id = parts.next()?.trim();
    let operation = match parts.next()?.trim() {
        "1" => "INSTALL",
        "2" => "UNINSTALL",
        _ => return None,
    };
    let result = match parts.next()?.trim() {
        "1" => "IN_PROGRESS",
        "2" => "SUCCEEDED",
        "3" => "SUCCEEDED_WITH_ERRORS",
        "4" => "FAILED",
        "5" => "ABORTED",
        _ => return None,
    };
    let code = parts.next()?.trim().to_ascii_uppercase();
    let title = parts.next()?.trim();
    let occurred = time::OffsetDateTime::from_unix_timestamp(seconds).ok()?;
    let title = if title.is_empty() { "Windows update" } else { title };
    Some(Entry {
        occurred_utc: occurred.format(&time::format_description::well_known::Rfc3339).ok()?,
        update_id: is_update_id(id).then(|| id.to_string()),
        title: truncate_to_char_boundary(title, MAX_TITLE_BYTES),
        operation,
        result,
        // A success carries no error; 0x00000000 is "no error" on the others too.
        error_code: (result != "SUCCEEDED" && is_hresult(&code) && code != "0X00000000").then(|| format!("0x{}", &code[2..])),
        installed_on_build: None,
        zero_hresult: code == "0X00000000",
    })
}

/// `0x` and 1 to 16 hex digits, the server's rule.
fn is_hresult(code: &str) -> bool {
    code.strip_prefix("0X").is_some_and(|digits| (1..=16).contains(&digits.len()) && digits.chars().all(|c| c.is_ascii_hexdigit()))
}

fn eligible(entry: &Entry) -> bool {
    entry.operation == "INSTALL" && entry.result == "SUCCEEDED" && entry.zero_hresult && entry.update_id.is_some()
        && entry.title.contains(" .NET Framework Security Update (KB")
}

fn confirm_installed(entries: &mut [Entry], output: &str, build: &str, boot: i64) {
    let mut lines = output.lines();
    if lines.next_back() != Some("DONE") {
        return;
    }
    let mut installed = Vec::new();
    for line in lines {
        let Some((id, title)) = line.strip_prefix("I|").and_then(|item| item.split_once('|')) else { return };
        if !is_update_id(id) || title.is_empty() || installed.len() >= MAX_ENTRIES {
            return;
        }
        installed.push((id, title));
    }
    for entry in entries.iter_mut().filter(|e| eligible(e)) {
        let Some(id) = &entry.update_id else { continue };
        let Ok(when) = time::OffsetDateTime::parse(&entry.occurred_utc, &time::format_description::well_known::Rfc3339) else { continue };
        let mut matches = installed.iter().filter(|(key, title)| id.eq_ignore_ascii_case(key) || entry.title == *title);
        if let Some((key, title)) = matches.next() {
            if when.unix_timestamp() < boot && id.eq_ignore_ascii_case(key) && entry.title == *title && matches.next().is_none() {
                entry.installed_on_build = Some(build.to_string());
            }
        }
    }
}

fn check_installed(entries: &mut [Entry]) {
    if !entries.iter().any(eligible) || crate::os_update::restart_state(false).required != Some(false) {
        return;
    }
    let Some(boot) = crate::system_info::last_boot_epoch() else { return };
    let Some(build) = crate::system_info::operating_system_build() else { return };
    let Ok(output) = run_powershell_within(&format!("{UTF8_OUTPUT}{INSTALLED_SCRIPT}"), INSTALLED_BUDGET) else { return };
    if !output.status.success() || !output.stderr.is_empty() || crate::os_update::restart_state(false).required != Some(false)
        || crate::system_info::operating_system_build().as_ref() != Some(&build) {
        return;
    }
    if let Ok(result) = std::str::from_utf8(&output.stdout) {
        confirm_installed(entries, result, &build, boot);
    }
}

fn complete_history(text: &str, count: usize) -> bool {
    text.lines().last() == Some("DONE") && text.lines().count() == count + 1 && !text.contains('\u{fffd}')
}

fn read() -> Result<Vec<Entry>> {
    let output = run_powershell_within(&format!("{UTF8_OUTPUT}{SCRIPT}"), BUDGET).context("could not read the Windows Update history")?;
    let text = String::from_utf8_lossy(&output.stdout);
    let mut entries = parse(&text).with_context(|| format!("the Windows Update history read did not finish (exit {:?})", output.status.code()))?;
    // A line skipped by the best-effort history parser might be a later removal.
    if output.status.success() && output.stderr.is_empty() && complete_history(&text, entries.len()) {
        check_installed(&mut entries);
    }
    Ok(entries)
}

/// Reads the history and sends it. Never fails the caller.
pub fn run(client: &reqwest::blocking::Client, config: &Config, serial_number: &str) {
    let entries = match read() {
        Ok(entries) => entries,
        Err(err) => return logging::warn(&format!("update history: {err:#}")),
    };
    let sent = entries.len();
    let response = client.post(config.update_history_url()).json(&Request { serial_number, entries }).send();
    match response {
        Ok(r) if r.status().is_success() => logging::info(&format!("update history: sent {sent} entries")),
        Ok(r) => logging::warn(&format!("update history: the server rejected the report (HTTP {})", r.status())),
        Err(err) => logging::warn(&format!("update history: the report could not be sent: {err}")),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    const ID: &str = "0b7a5f26-3a5c-4c1a-9a47-6c1d8a8d9a11";
    const FRAMEWORK: &str = "2026-12 .NET Framework Security Update (KB5137282)";

    #[test]
    fn clean_registration_sends_once_before_slow_work_and_never_replaces_that_history_later() {
        let mut history = HourlyHistory::default();
        let mut events = vec!["registered"];
        let scan = Scan { result_code: 2, updates_found: 0 };
        history.registered(Some(scan), Some(false), Some(false), || events.push("history"));
        events.extend(["inventory", "maintenance", "download"]);
        history.send_once(|| events.push("duplicate"));
        assert_eq!(events, ["registered", "history", "inventory", "maintenance", "download"]);
    }

    #[test]
    fn ordinary_history_keeps_its_fallback_on_failed_registration_or_ineligible_scan() {
        let clean = Scan { result_code: 2, updates_found: 0 };
        for (scan, available, restart) in [
            (None, Some(false), Some(false)),
            (Some(Scan { result_code: 3, ..clean }), Some(false), Some(false)),
            (Some(Scan { updates_found: 1, ..clean }), Some(false), Some(false)),
            (Some(clean), Some(true), Some(false)),
            (Some(clean), None, Some(false)),
            (Some(clean), Some(false), Some(true)),
            (Some(clean), Some(false), None),
        ] {
            let mut history = HourlyHistory::default();
            history.registered(scan, available, restart, || panic!("unexpected early report"));
            let mut sent = 0;
            history.send_once(|| sent += 1);
            assert_eq!(sent, 1);
        }
        let mut failed_registration = HourlyHistory::default();
        let mut sent = 0;
        failed_registration.send_once(|| sent += 1);
        assert_eq!(sent, 1);
    }

    #[test]
    fn a_short_history_or_a_skipped_line_disables_confirmation_without_losing_the_history() {
        let row = format!("H|1765700000|{ID}|1|2|0x00000000|{FRAMEWORK}");
        assert!(complete_history(&format!("{row}\r\nDONE\r\n"), 1));
        for text in [format!("INCOMPLETE\n{row}\nDONE"), format!("{row}\nH|broken\nDONE"),
            format!("{row}\nDONE\ntrailing"), format!("{row}\u{fffd}\nDONE")] {
            let rows = parse(&text).unwrap();
            assert_eq!(rows.len(), 1);
            assert!(!complete_history(&text, rows.len()));
        }
    }

    #[test]
    fn only_a_separate_installed_read_after_boot_can_corroborate_a_framework_update() {
        let history = format!("H|1765700000|{ID}|1|2|0x00000000|{FRAMEWORK}\nDONE");
        let mut rows = parse(&history).unwrap();
        assert!(!serde_json::to_string(&rows).unwrap().contains("installedOnBuild"));
        let installed = format!("I|{}|{FRAMEWORK}\r\nDONE\r\n", ID.to_ascii_uppercase());
        confirm_installed(&mut rows, &installed, "26100.1234", 1765700001);
        let json = serde_json::to_value(&rows).unwrap();
        assert_eq!(json[0]["installedOnBuild"], "26100.1234");
        assert!(json[0].get("zeroHresult").is_none());
        assert!(INSTALLED_SCRIPT.contains("$searcher.Online = $false"));
        assert!(INSTALLED_SCRIPT.contains("IsInstalled=1"));
        assert!(INSTALLED_SCRIPT.contains("KBArticleIDs"));
    }

    #[test]
    fn incomplete_or_ambiguous_installed_results_preserve_the_ordinary_history_only() {
        let history = format!("H|1765700000|{ID}|1|2|0x00000000|{FRAMEWORK}\nDONE");
        let row = format!("I|{ID}|{FRAMEWORK}");
        for output in [
            "DONE".to_string(), row.clone(), format!("{row}\nDONE\nunexpected"),
            format!("{row}\nmalformed\nDONE"), format!("{row}\n{row}\nDONE"),
            format!("{}\nDONE", row.replace("5137282", "5137283")),
            format!("{}\nDONE", row.replace("0b7a5f26", "0b7a5f27")),
            format!("{row}\n{}\nDONE", row.replace("0b7a5f26", "0b7a5f27")),
        ] {
            let mut rows = parse(&history).unwrap();
            let before = rows.clone();
            confirm_installed(&mut rows, &output, "26100.1234", 1765700001);
            assert_eq!(rows, before);
        }
    }

    #[test]
    fn a_partial_failed_or_not_yet_rebooted_install_cannot_supply_proof() {
        let installed = format!("I|{ID}|{FRAMEWORK}\nDONE");
        for (op, result, code, boot) in [(1, 2, "0x00000000", 1765700000), (1, 3, "0x00000000", 1765700001),
            (1, 2, "0x80070070", 1765700001), (1, 4, "0x80070070", 1765700001), (2, 2, "0x00000000", 1765700001)] {
            let mut rows = parse(&format!("H|1765700000|{ID}|{op}|{result}|{code}|{FRAMEWORK}\nDONE")).unwrap();
            confirm_installed(&mut rows, &installed, "26100.1234", boot);
            assert!(rows[0].installed_on_build.is_none());
        }
    }

    #[test]
    fn a_failed_install_keeps_its_code_and_a_success_has_none() {
        let out = format!("H|1765700000|{ID}|1|4|0x80070070|2026-12 Cumulative Update\nH|1765600000|{ID}|1|2|0x00000000|Defender\nDONE\n");
        let entries = parse(&out).unwrap();
        assert_eq!(entries.len(), 2);
        assert_eq!((entries[0].operation, entries[0].result), ("INSTALL", "FAILED"));
        assert_eq!(entries[0].error_code.as_deref(), Some("0x80070070"));
        assert_eq!(entries[0].update_id.as_deref(), Some(ID));
        assert_eq!(entries[1].result, "SUCCEEDED");
        assert_eq!(entries[1].error_code, None);
        assert!(entries[0].occurred_utc.starts_with("2025-12-14T"));
    }

    #[test]
    fn succeeded_with_errors_keeps_its_wire_word() {
        let entries = parse("H|1765700000||1|3|0x800F0922|Update\nDONE").unwrap();
        assert_eq!(entries[0].result, "SUCCEEDED_WITH_ERRORS");
        assert_eq!(entries[0].update_id, None);
    }

    #[test]
    fn a_read_that_did_not_finish_sends_nothing() {
        assert!(parse("H|1765700000||1|4|0x80070070|Update\n").is_none());
    }

    #[test]
    fn other_operations_and_bad_lines_are_skipped() {
        let out = "H|1765700000||3|2|0x0|Other\nnoise\nH|x||1|2|0x0|Bad\nH|1765700000||1|9|0x0|Bad result\nDONE";
        assert!(parse(out).unwrap().is_empty());
    }

    #[test]
    fn a_title_with_a_bar_and_a_long_title_are_kept_safely() {
        let long = "é".repeat(600);
        let entries = parse(&format!("H|1765700000||2|2|0x0|a|b {long}\nDONE")).unwrap();
        assert_eq!(entries[0].operation, "UNINSTALL");
        assert!(entries[0].title.starts_with("a|b"));
        assert!(entries[0].title.len() <= MAX_TITLE_BYTES);
    }

    #[test]
    fn at_most_a_hundred_entries_and_the_wire_names_are_camel_case() {
        let out: String = (0..150).map(|i| format!("H|{}||1|2|0x0|U{i}\n", 1765000000 + i)).collect::<String>() + "DONE";
        assert_eq!(parse(&out).unwrap().len(), MAX_ENTRIES);
        let json = serde_json::to_string(&Request { serial_number: "S", entries: parse("H|1765700000||1|4|0x80070070|U\nDONE").unwrap() }).unwrap();
        assert!(json.contains("\"serialNumber\"") && json.contains("\"occurredUtc\"") && json.contains("\"errorCode\""));
    }
}
