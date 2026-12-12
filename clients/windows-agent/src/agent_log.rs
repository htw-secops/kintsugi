//! The agent's own log in a log collection (IP-1182): the service's `service.log` and each person's tray `agent.log`, beside
//! the System and Application event logs `log_collection` reads.
//!
//! **Why.** Two PCs stopped installing Windows for three days in December 2026 with nothing on Failed Updates, and what
//! would have said why (a cycle held, a forced run that found nothing to do, an install refused) is written only to these
//! two files. Windows' event logs hold none of it.
//!
//! **The shape is the event log's.** Each line becomes a [`LogEntry`] with the source [`SERVICE_SOURCE`] or
//! [`TRAY_SOURCE`], its level mapped as `logging` writes it (INFO, WARN, ERROR), so the server and the admin UI take it
//! with no change. A line with no timestamp is the rest of the line before it (an install's output runs over several).
//!
//! **Bounded.** Only the request's days, only the last [`MAX_TAIL_BYTES`] of each file (`service.log` is never rotated),
//! and at most [`MAX_ENTRIES_PER_FILE`] of the newest from each, so a chatty agent cannot crowd the event logs out of the
//! upload's shared entry cap. Read inside the same thread and the same 5-minute budget as the event logs.
//!
//! **Nothing secret leaves the PC.** What the agent logs is already scrubbed where it is written (an upgrade script's
//! output through `upgrade::redact`, the security agent install's secrets through its `Secret` type and
//! `security_agents::redact`), and every line is scrubbed again here before it is sent ([`scrub`]): the enrollment token's
//! value, anything shaped like a Falcon CID, a PEM block, a bearer token or JWT, and the value after a name such as
//! `token=` or `"password":`. **Read-only**: files are opened for reading and nothing is written.
//!
//! **A tray log is a file its person can write**, so it is read only where `install.ps1`'s tray writes it, under that
//! person's profile, and only through a handle that was checked once open ([`open_tray_log`]): its final path is still
//! there and it is a plain file with a single name, so a junction, symbolic link or hard link cannot point this SYSTEM
//! read at a file the person could not read themselves, not even by swapping one in after a check.
//!
//! **A tray log is not evidence of what Kintsugi did.** Its person can write to it, so any line from "Kintsugi tray" may
//! have been written by them; the service's `service.log` is the one only SYSTEM and administrators can change.

use std::io::{Read, Seek, SeekFrom};
use std::path::{Path, PathBuf};

use time::format_description::well_known::Rfc3339;
use time::OffsetDateTime;

use crate::log_collection::{Detail, LogEntry};

/// The `src` of a line from the service's `service.log`.
pub(crate) const SERVICE_SOURCE: &str = "Kintsugi agent";
/// The `src` of a line from a person's tray `agent.log`.
pub(crate) const TRAY_SOURCE: &str = "Kintsugi tray";

/// How much of the end of each file is read. Months of hourly check-ins fit in it.
const MAX_TAIL_BYTES: u64 = 16 * 1024 * 1024;
/// The most entries kept from one file, newest first; the upload's own cap (`MAX_ENTRIES`) is 20,000 for everything.
pub(crate) const MAX_ENTRIES_PER_FILE: usize = 5_000;
/// The longest message kept, as for an event.
const MAX_MSG: usize = 2000;

/// The tray log's path under a profile, as `config::user_state_dir` makes it.
const TRAY_LOG_UNDER_PROFILE: [&str; 5] = ["AppData", "Local", "Kintsugi", "kintsugi-agent", "agent.log"];

/// Every line of the service's and each tray's log since `since` (epoch seconds), scrubbed, newest first within each
/// file. A file that is missing or cannot be read adds nothing; this never fails the collection.
pub(crate) fn read(since: i64, detail: Detail) -> Vec<LogEntry> {
    let secrets: Vec<String> = crate::config::Config::load().enrollment_token.into_iter().collect();
    let mut entries = Vec::new();
    if let Some(text) = std::fs::File::open(crate::config::service_log_path()).ok().and_then(|file| read_tail(file, MAX_TAIL_BYTES)) {
        entries.extend(parse(&text, since, detail, SERVICE_SOURCE, &secrets));
    }
    for file in tray_logs() {
        if let Some(text) = read_tail(file, MAX_TAIL_BYTES) {
            entries.extend(parse(&text, since, detail, TRAY_SOURCE, &secrets));
        }
    }
    entries
}

/// The last `max` bytes of `file`, from the first whole line in them. Reads through the handle it is given, so what was
/// checked when it was opened (`open_tray_log`) is what is read.
fn read_tail(mut file: std::fs::File, max: u64) -> Option<String> {
    let length = file.metadata().ok()?.len();
    let start = length.saturating_sub(max);
    file.seek(SeekFrom::Start(start)).ok()?;
    let mut bytes = Vec::with_capacity((length - start) as usize);
    file.take(max).read_to_end(&mut bytes).ok()?;
    let text = String::from_utf8_lossy(&bytes).into_owned();
    Some(if start > 0 { text.split_once('\n').map(|(_, rest)| rest.to_string()).unwrap_or_default() } else { text })
}

/// Each profile's tray log that is safe to read (see the module's last paragraph), already open.
fn tray_logs() -> Vec<std::fs::File> {
    let Some(users) = users_root() else { return Vec::new() };
    let Ok(profiles) = std::fs::read_dir(&users) else { return Vec::new() };
    profiles
        .flatten()
        // A junction ("Default User", "All Users") is not a profile of its own.
        .filter(|profile| profile.file_type().is_ok_and(|kind| kind.is_dir() && !kind.is_symlink()))
        .filter_map(|profile| open_tray_log(&profile.path()))
        .collect()
}

/// The folder the profiles are in: the Public profile's parent, as Windows places them, else `%SystemDrive%\Users`.
fn users_root() -> Option<PathBuf> {
    let public = std::env::var("PUBLIC").ok().filter(|v| !v.trim().is_empty()).map(PathBuf::from);
    public.and_then(|p| p.parent().map(Path::to_path_buf)).or_else(|| {
        let drive = std::env::var("SystemDrive").ok().filter(|v| !v.trim().is_empty()).unwrap_or_else(|| "C:".to_string());
        Some(PathBuf::from(format!(r"{drive}\Users")))
    })
}

/// `FILE_FLAG_OPEN_REPARSE_POINT`: open a symbolic link or junction itself rather than what it points at.
const OPEN_REPARSE_POINT: u32 = 0x0020_0000;
/// `FILE_ATTRIBUTE_REPARSE_POINT` and `FILE_ATTRIBUTE_DIRECTORY`.
const ATTRIBUTE_REPARSE_POINT: u32 = 0x400;
const ATTRIBUTE_DIRECTORY: u32 = 0x10;

/// The tray log under `profile`, opened once and checked on that same handle, or `None`. Checking a path and then opening
/// it again left a moment in which its person could swap in a junction or a link (IP-1182 review). So the file is opened
/// without following a reparse point at its last step, and the handle must be a plain file with one name whose final path
/// is exactly the tray log's place under the profile: a junction earlier in the path moves the final path, a symbolic link
/// at the end is itself a reparse point, and a hard link has two names. It is then read through this handle.
fn open_tray_log(profile: &Path) -> Option<std::fs::File> {
    use std::os::windows::fs::OpenOptionsExt;
    let real_profile = std::fs::canonicalize(profile).ok()?;
    let expected = TRAY_LOG_UNDER_PROFILE.iter().fold(real_profile, |path, part| path.join(part));
    let log = TRAY_LOG_UNDER_PROFILE.iter().fold(profile.to_path_buf(), |path, part| path.join(part));
    let file = std::fs::OpenOptions::new().read(true).custom_flags(OPEN_REPARSE_POINT).open(&log).ok()?;
    let (attributes, links) = handle_information(&file)?;
    let final_path = final_path(&file)?;
    acceptable(&final_path, &expected, attributes, links).then_some(file)
}

/// The rule [`open_tray_log`] applies to what the handle says, pure so its refusals are tested on their own.
fn acceptable(final_path: &Path, expected: &Path, attributes: u32, links: u32) -> bool {
    same_path(final_path, expected) && attributes & (ATTRIBUTE_REPARSE_POINT | ATTRIBUTE_DIRECTORY) == 0 && links == 1
}

/// Paths compared as Windows does, ignoring letter case.
fn same_path(a: &Path, b: &Path) -> bool {
    a.to_string_lossy().eq_ignore_ascii_case(&b.to_string_lossy())
}

/// `(attributes, number of names)` of the open file.
fn handle_information(file: &std::fs::File) -> Option<(u32, u32)> {
    use std::os::windows::io::AsRawHandle;
    use windows_sys::Win32::Storage::FileSystem::{GetFileInformationByHandle, BY_HANDLE_FILE_INFORMATION};
    // SAFETY: a zeroed BY_HANDLE_FILE_INFORMATION is a valid out buffer, and the handle is open for the call.
    let mut info: BY_HANDLE_FILE_INFORMATION = unsafe { std::mem::zeroed() };
    let ok = unsafe { GetFileInformationByHandle(file.as_raw_handle() as _, &mut info) } != 0;
    ok.then_some((info.dwFileAttributes, info.nNumberOfLinks))
}

/// The open file's final path, in the `\\?\C:\...` form `std::fs::canonicalize` gives.
fn final_path(file: &std::fs::File) -> Option<PathBuf> {
    use std::os::windows::ffi::OsStringExt;
    use std::os::windows::io::AsRawHandle;
    use windows_sys::Win32::Storage::FileSystem::GetFinalPathNameByHandleW;
    let mut buffer = vec![0u16; 1024];
    // SAFETY: the buffer's length is passed with it, and the handle is open for the call. Flags 0: the normalised name with
    // its drive letter (FILE_NAME_NORMALIZED | VOLUME_NAME_DOS).
    let length = unsafe { GetFinalPathNameByHandleW(file.as_raw_handle() as _, buffer.as_mut_ptr(), buffer.len() as u32, 0) } as usize;
    if length == 0 || length >= buffer.len() {
        return None;
    }
    Some(PathBuf::from(std::ffi::OsString::from_wide(&buffer[..length])))
}

/// The log's text as entries since `since`, newest first, at most [`MAX_ENTRIES_PER_FILE`]. A line is
/// `2026-12-08 20:32:11 UTC [INFO] message`, as `logging` writes it; one without that start belongs to the line before.
pub(crate) fn parse(text: &str, since: i64, detail: Detail, source: &str, secrets: &[String]) -> Vec<LogEntry> {
    let mut entries: Vec<LogEntry> = Vec::new();
    // Whether the last line read started an entry that is kept, so its continuation lines go with it.
    let mut keeping = false;
    for line in text.lines() {
        match header(line) {
            Some((at, sev, message)) => {
                keeping = at >= since && !(sev == "Info" && detail == Detail::WarningsAndErrors);
                if keeping {
                    entries.push(LogEntry { t: rfc3339(at), sev, src: source.to_string(), msg: message.to_string() });
                }
            }
            None if keeping => {
                if let Some(last) = entries.last_mut() {
                    if last.msg.chars().count() < MAX_MSG {
                        last.msg.push('\n');
                        last.msg.push_str(line.trim_end());
                    }
                }
            }
            None => {}
        }
    }
    entries.reverse();
    entries.truncate(MAX_ENTRIES_PER_FILE);
    for entry in &mut entries {
        entry.msg = scrub(entry.msg.trim(), secrets).chars().take(MAX_MSG).collect();
    }
    entries
}

/// `(epoch seconds, severity, message)` of a line that starts an entry.
fn header(line: &str) -> Option<(i64, &'static str, &str)> {
    let stamp = line.get(..23)?;
    // ASCII first, so the slices below cannot fall inside a character.
    if !stamp.is_ascii() || !stamp.ends_with(" UTC") {
        return None;
    }
    let at = OffsetDateTime::parse(&format!("{}T{}Z", &stamp[..10], &stamp[11..19]), &Rfc3339).ok()?.unix_timestamp();
    let rest = line[23..].strip_prefix(" [")?;
    let (level, message) = rest.split_once("] ")?;
    let sev = match level {
        "INFO" => "Info",
        "WARN" => "Warning",
        "ERROR" => "Error",
        _ => return None,
    };
    Some((at, sev, message))
}

fn rfc3339(at: i64) -> String {
    OffsetDateTime::from_unix_timestamp(at).ok().and_then(|t| t.format(&Rfc3339).ok()).unwrap_or_default()
}

const REDACTED: &str = "[redacted]";

/// Names whose value is never sent: matched in any letter case where the name starts a word, followed by `=` or `:`
/// (a closing quote between them is allowed, for JSON).
const SECRET_NAMES: [&str; 14] = [
    "token",
    "secret",
    "password",
    "passwd",
    "pwd",
    "apikey",
    "api_key",
    "api-key",
    "authorization",
    "cookie",
    "sig",
    "cid",
    "customerid",
    "customer_id",
];

/// Names whose value is everything to the end of the line, not one word: an HTTP header's (IP-1182, Roman's review).
const LINE_VALUE_NAMES: [&str; 2] = ["authorization", "cookie"];

/// `text` with anything that could be a credential replaced by `[redacted]`. See the module's comment for what.
pub(crate) fn scrub(text: &str, secrets: &[String]) -> String {
    let mut out = text.to_string();
    for secret in secrets.iter().map(|s| s.trim()).filter(|s| s.len() >= 8) {
        out = out.replace(secret, REDACTED);
    }
    out = crate::security_agents::redact(&out);
    out = redact_pem(&out);
    out = redact_after(&out, "bearer ", |_| true);
    out = redact_jwt(&out);
    redact_named_values(&out)
}

/// A PEM block, from its BEGIN line to its END line (or the end of the text).
fn redact_pem(text: &str) -> String {
    let mut out = String::new();
    let mut rest = text;
    while let Some(start) = rest.find("-----BEGIN ") {
        out.push_str(&rest[..start]);
        out.push_str(REDACTED);
        let after = &rest[start..];
        rest = match after.find("-----END ") {
            Some(end) => {
                let tail = &after[end + 9..];
                tail.find("-----").map_or("", |close| &tail[close + 5..])
            }
            None => "",
        };
    }
    out.push_str(rest);
    out
}

/// Whether `c` ends a value.
fn ends_value(c: char) -> bool {
    c.is_whitespace() || "\"'&,;)}]>".contains(c)
}

/// The value after each case-insensitive `marker` (which ends with its separator), when `wanted` says so.
fn redact_after(text: &str, marker: &str, wanted: impl Fn(&str) -> bool) -> String {
    let lower = text.to_ascii_lowercase();
    let mut out = String::new();
    let mut copied = 0;
    let mut from = 0;
    while let Some(found) = lower[from..].find(marker) {
        let value_start = from + found + marker.len();
        let value_len = text[value_start..].find(ends_value).unwrap_or(text.len() - value_start);
        let value = &text[value_start..value_start + value_len];
        if !value.is_empty() && wanted(value) {
            out.push_str(&text[copied..value_start]);
            out.push_str(REDACTED);
            copied = value_start + value_len;
        }
        from = value_start.max(from + found + 1);
    }
    out.push_str(&text[copied..]);
    out
}

/// A JSON Web Token: `eyJ`, then base64url with two dots.
fn redact_jwt(text: &str) -> String {
    let token_char = |c: char| c.is_ascii_alphanumeric() || c == '-' || c == '_' || c == '.';
    let mut out = String::new();
    let mut rest = text;
    while let Some(start) = rest.find("eyJ") {
        let run = rest[start..].find(|c: char| !token_char(c)).unwrap_or(rest.len() - start);
        let candidate = &rest[start..start + run];
        out.push_str(&rest[..start]);
        if candidate.matches('.').count() >= 2 && run >= 20 {
            out.push_str(REDACTED);
        } else {
            out.push_str(candidate);
        }
        rest = &rest[start + run..];
    }
    out.push_str(rest);
    out
}

/// The value after each of [`SECRET_NAMES`] used as a name: `token=…`, `Password: …`, `"apiKey":"…"`.
fn redact_named_values(text: &str) -> String {
    let lower = text.to_ascii_lowercase();
    let bytes = lower.as_bytes();
    let mut cuts: Vec<(usize, usize)> = Vec::new();
    for name in SECRET_NAMES {
        let mut from = 0;
        while let Some(found) = lower[from..].find(name) {
            let at = from + found;
            from = at + name.len();
            // Starts a word: "enrollment_token" and "x-api-key" count, "design=" does not.
            if at > 0 && bytes[at - 1].is_ascii_alphanumeric() {
                continue;
            }
            let mut i = at + name.len();
            if bytes.get(i) == Some(&b'"') || bytes.get(i) == Some(&b'\'') {
                i += 1;
            }
            while bytes.get(i) == Some(&b' ') {
                i += 1;
            }
            if !matches!(bytes.get(i), Some(b'=') | Some(b':')) {
                continue;
            }
            i += 1;
            while bytes.get(i) == Some(&b' ') {
                i += 1;
            }
            let line_end = text[i..].find('\n').map_or(text.len(), |at| i + at);
            let (start, end) = match bytes.get(i) {
                // A quoted value is the whole of it, spaces included: `"password":"two words"`.
                // A quote with a backslash before it is part of the value (`"a\"b c"`), not its end (IP-1182 review).
                Some(&quote) if quote == b'"' || quote == b'\'' => {
                    let start = i + 1;
                    let close = (start..line_end).find(|&at| bytes[at] == quote && bytes[at - 1] != b'\\');
                    (start, close.unwrap_or(line_end))
                }
                // A header's value runs to the end of the line: `Authorization: Basic <base64>`, or a cookie's several
                // `a=b; c=d` pairs, which the first space or `;` would otherwise cut short.
                _ if LINE_VALUE_NAMES.contains(&name) => (i, line_end),
                _ => (i, text[i..].find(ends_value).map_or(text.len(), |at| i + at)),
            };
            if end > start && &text[start..end] != REDACTED {
                cuts.push((start, end));
            }
        }
    }
    cuts.sort();
    let mut out = String::new();
    let mut copied = 0;
    for (start, end) in cuts {
        // A cut that starts inside the last one extends it: "sig=a/cookie:s=1;t=2" redacts to the end of the line.
        if start < copied {
            copied = copied.max(end);
            continue;
        }
        out.push_str(&text[copied..start]);
        out.push_str(REDACTED);
        copied = end;
    }
    out.push_str(&text[copied..]);
    out
}

#[cfg(test)]
mod tests {
    use super::*;

    const LOG: &str = "2026-12-08 20:30:00 UTC [INFO] patch cycle starting
2026-12-08 20:32:11 UTC [ERROR] Windows update install reported failure: the Windows Update install exited with exit code: 1:
A system shutdown is in progress.
At line:4 char:1
2026-12-09 09:36:02 UTC [WARN] forced patch run has nothing to do on this host
2026-12-10 01:00:00 UTC [INFO] checked for Windows updates: available=true
";

    fn epoch(text: &str) -> i64 {
        OffsetDateTime::parse(text, &Rfc3339).unwrap().unix_timestamp()
    }

    #[test]
    fn lines_become_entries_newest_first_with_continuations_kept_and_levels_mapped() {
        let entries = parse(LOG, 0, Detail::Everything, SERVICE_SOURCE, &[]);
        assert_eq!(entries.len(), 4);
        assert_eq!(entries[0].t, "2026-12-10T01:00:00Z");
        assert_eq!(entries[0].sev, "Info");
        assert_eq!(entries[1].sev, "Warning");
        assert_eq!(entries[2].sev, "Error");
        assert_eq!(entries[2].src, SERVICE_SOURCE);
        assert!(entries[2].msg.ends_with("A system shutdown is in progress.\nAt line:4 char:1"), "{}", entries[2].msg);
    }

    #[test]
    fn only_the_requested_days_and_detail_are_kept() {
        let since = epoch("2026-12-09T00:00:00Z");
        let everything = parse(LOG, since, Detail::Everything, TRAY_SOURCE, &[]);
        assert_eq!(everything.len(), 2);
        let warnings = parse(LOG, 0, Detail::WarningsAndErrors, TRAY_SOURCE, &[]);
        assert_eq!(warnings.iter().map(|e| e.sev).collect::<Vec<_>>(), ["Warning", "Error"]);
        // A continuation of a line that was left out is left out with it.
        let errors_dropped = parse(LOG, epoch("2026-12-09T00:00:00Z"), Detail::WarningsAndErrors, TRAY_SOURCE, &[]);
        assert!(errors_dropped.iter().all(|e| !e.msg.contains("shutdown")));
    }

    #[test]
    fn each_file_keeps_only_its_newest_entries() {
        let text: String = (0..MAX_ENTRIES_PER_FILE + 10).map(|i| format!("2026-12-10 01:{:02}:{:02} UTC [INFO] line {i}\n", (i / 60) % 60, i % 60)).collect();
        let entries = parse(&text, 0, Detail::Everything, SERVICE_SOURCE, &[]);
        assert_eq!(entries.len(), MAX_ENTRIES_PER_FILE);
        assert_eq!(entries[0].msg, format!("line {}", MAX_ENTRIES_PER_FILE + 9));
    }

    #[test]
    fn a_line_that_is_not_the_loggers_is_not_an_entry() {
        assert!(header("2026-12-10 01:00:00 UTC [DEBUG] x").is_none());
        assert!(header("2026-13-10 01:00:00 UTC [INFO] x").is_none());
        assert!(header("not a log line at all, but long enough").is_none());
        assert!(header("short").is_none());
        assert!(header("2026-12-1é 01:00:00 UTC [INFO] x").is_none(), "a character across the cut is not a panic");
    }

    #[test]
    fn a_tail_starts_at_a_whole_line() {
        let dir = std::env::temp_dir().join(format!("kintsugi-agent-log-{}", std::process::id()));
        std::fs::create_dir_all(&dir).unwrap();
        let path = dir.join("service.log");
        std::fs::write(&path, LOG).unwrap();
        let tail = read_tail(std::fs::File::open(&path).unwrap(), 100).unwrap();
        assert!(tail.starts_with("2026-12-10 01:00:00 UTC"), "{tail}");
        assert_eq!(read_tail(std::fs::File::open(&path).unwrap(), 1 << 20).unwrap(), LOG);
        let _ = std::fs::remove_dir_all(&dir);
    }

    /// What the handle says decides, whatever the path looked like: elsewhere, a link, a folder or a second name is refused.
    #[test]
    fn a_tray_log_handle_is_refused_unless_it_is_a_plain_file_with_one_name_in_its_place() {
        let expected = Path::new(r"\\?\C:\Users\person\AppData\Local\Kintsugi\kintsugi-agent\agent.log");
        assert!(acceptable(expected, expected, 0x20, 1), "a plain file in its place");
        assert!(acceptable(Path::new(r"\\?\c:\users\PERSON\appdata\local\kintsugi\kintsugi-agent\AGENT.LOG"), expected, 0x20, 1), "letter case is not a difference");
        assert!(!acceptable(Path::new(r"\\?\C:\Windows\System32\config\agent.log"), expected, 0x20, 1), "a junction moved it");
        assert!(!acceptable(expected, expected, 0x20 | ATTRIBUTE_REPARSE_POINT, 1), "a symbolic link at the end");
        assert!(!acceptable(expected, expected, ATTRIBUTE_DIRECTORY, 1), "a folder");
        assert!(!acceptable(expected, expected, 0x20, 2), "a hard link to another file");
    }

    /// Through the real open: a plain tray log is read through the handle that was checked, a profile with none gives
    /// nothing, and once the file has a second name it is refused.
    #[test]
    fn a_real_tray_log_is_opened_once_and_checked_on_its_handle() {
        let root = std::env::temp_dir().join(format!("kintsugi-tray-log-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&root);
        let profile = root.join("person");
        let log = TRAY_LOG_UNDER_PROFILE.iter().fold(profile.clone(), |path, part| path.join(part));
        std::fs::create_dir_all(log.parent().unwrap()).unwrap();
        std::fs::write(&log, LOG).unwrap();

        let opened = open_tray_log(&profile).expect("a plain tray log in its place");
        assert_eq!(read_tail(opened, 1 << 20).as_deref(), Some(LOG), "read through the handle that was checked");

        let other = root.join("other");
        std::fs::create_dir_all(&other).unwrap();
        assert!(open_tray_log(&other).is_none(), "no tray log there");

        std::fs::hard_link(&log, root.join("second-name.log")).unwrap();
        assert!(open_tray_log(&profile).is_none(), "a file with two names is refused");
        let _ = std::fs::remove_dir_all(&root);
    }

    /// Plants each kind of secret in a line and checks none of it reaches the upload.
    #[test]
    fn nothing_secret_survives_the_scrub() {
        let token = "enrol-9f8e7d6c5b4a3210";
        let cid = "0123456789ABCDEF0123456789ABCDEF-12";
        let jwt = "eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiJ4In0.c2lnbmF0dXJlLWJ5dGVz";
        let planted = [
            format!("config read; enrollment token {token} in use"),
            format!("installer said CCID={cid}"),
            "GET https://example.test/x?sv=1&sig=AbCdEf0123%2B&se=2 failed".to_string(),
            "request rejected: {\"password\":\"hunter2hunter2\",\"user\":\"x\"}".to_string(),
            "Authorization: Bearer abcdef0123456789abcdef".to_string(),
            format!("session token {jwt} expired"),
            "client_secret=s3cr3t-value; api-key: k-123456".to_string(),
            "-----BEGIN PRIVATE KEY-----\nMIIEvQIBADANBg\n-----END PRIVATE KEY----- after".to_string(),
        ];
        // The messages name positions, never the text: printing a planted secret is the very leak
        // CodeQL's rust/cleartext-logging flags, test or not.
        for (i, line) in planted.iter().enumerate() {
            let scrubbed = scrub(line, &[token.to_string()]);
            for (j, secret) in [token, cid, jwt, "AbCdEf0123", "hunter2hunter2", "abcdef0123456789abcdef", "s3cr3t-value", "k-123456", "MIIEvQIBADANBg"].into_iter().enumerate() {
                assert!(!scrubbed.contains(secret), "secret {j} survived the scrub of planted line {i}");
            }
            assert!(scrubbed.contains(REDACTED), "planted line {i} was not redacted");
        }
        // What an administrator needs stays.
        let plain = "could not take session 3's token for a user: access denied; signature check passed for KB5143579";
        assert_eq!(scrub(plain, &[]), plain);
        assert_eq!(scrub("design=wide config: on", &[]), "design=wide config: on");
    }

    /// Roman's three cases (IP-1182 review): a header's value is the whole rest of its line, and a quoted value is the whole
    /// of its quotes. Messages name positions only, as above.
    #[test]
    fn a_headers_whole_value_and_a_quoted_value_with_spaces_are_redacted() {
        let cases = [
            ("Authorization: Basic dXNlcjpwYXNzd29yZA==", ["Basic", "dXNlcjpwYXNzd29yZA=="]),
            ("Cookie: session=s3ss10n-id; csrf=c5rf-t0ken", ["s3ss10n-id", "c5rf-t0ken"]),
            ("rejected: {\"password\":\"two words\",\"user\":\"x\"}", ["two words", "words"]),
        ];
        for (i, (line, secrets)) in cases.iter().enumerate() {
            let scrubbed = scrub(line, &[]);
            for (j, secret) in secrets.iter().enumerate() {
                assert!(!scrubbed.contains(secret), "secret {j} survived the scrub of case {i}");
            }
        }
        assert_eq!(scrub("Cookie: a=b; c=d\nnext line stays", &[]), "Cookie: [redacted]\nnext line stays", "only to the end of its line");
        assert_eq!(scrub("{\"password\":\"two words\",\"user\":\"x\"}", &[]), "{\"password\":\"[redacted]\",\"user\":\"x\"}");
    }

    /// Two cuts that overlap make one, and an escaped quote does not end a quoted value (IP-1182 review).
    #[test]
    fn overlapping_cuts_merge_and_an_escaped_quote_stays_inside_the_value() {
        let overlapping = scrub("sig=a/cookie:s=1;t=2", &[]);
        assert!(!overlapping.contains("t=2"), "the cookie's value was cut short in case 0");
        assert_eq!(overlapping, "sig=[redacted]");
        let escaped = scrub("{\"password\":\"a\\\"b c\",\"user\":\"x\"}", &[]);
        assert!(!escaped.contains("b c"), "part of the quoted value survived in case 1");
        assert_eq!(escaped, "{\"password\":\"[redacted]\",\"user\":\"x\"}");
    }

    #[test]
    fn a_line_is_scrubbed_on_its_way_into_an_entry() {
        let text = "2026-12-10 01:00:00 UTC [WARN] check-in failed: token=abc123secret\n";
        let entries = parse(text, 0, Detail::Everything, SERVICE_SOURCE, &[]);
        assert_eq!(entries[0].msg, "check-in failed: token=[redacted]");
    }
}
