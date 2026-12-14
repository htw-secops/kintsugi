//! Windows' own update history, sent to the server so the host page's Update history tab can show it.
//!
//! Read-only: `IUpdateSearcher.QueryHistory` through PowerShell, the newest [`MAX_ENTRIES`] entries, once an hour after
//! the check-in. The whole list is sent every time and the server replaces what it had, so it needs no state here. A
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

/// The server accepts 200; the newest 100 cover weeks of Windows Update.
const MAX_ENTRIES: usize = 100;
/// Under the server's title limit.
const MAX_TITLE_BYTES: usize = 512;
/// A COM query that hangs must not hold the service thread.
const BUDGET: std::time::Duration = std::time::Duration::from_secs(2 * 60);

/// One line per entry: `H|<unix seconds>|<update id>|<operation>|<result code>|<0xHRESULT>|<title>`. The title is last
/// because it is the only field that can hold a `|`.
const SCRIPT: &str = r#"$ErrorActionPreference = 'Stop'
$searcher = (New-Object -ComObject Microsoft.Update.Session).CreateUpdateSearcher()
$count = [Math]::Min($searcher.GetTotalHistoryCount(), 100)
if ($count -gt 0) {
  foreach ($e in $searcher.QueryHistory(0, $count)) {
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
    })
}

/// `0x` and 1 to 16 hex digits, the server's rule.
fn is_hresult(code: &str) -> bool {
    code.strip_prefix("0X").is_some_and(|digits| (1..=16).contains(&digits.len()) && digits.chars().all(|c| c.is_ascii_hexdigit()))
}

fn read() -> Result<Vec<Entry>> {
    let output = run_powershell_within(&format!("{UTF8_OUTPUT}{SCRIPT}"), BUDGET).context("could not read the Windows Update history")?;
    let text = String::from_utf8_lossy(&output.stdout);
    parse(&text).with_context(|| format!("the Windows Update history read did not finish (exit {:?})", output.status.code()))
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
