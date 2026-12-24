//! The Windows half of Kintsugi's CrowdStrike repair route (IP-1342): take Falcon off one PC so a repair install that rolled
//! back on a CrowdStrike boot driver (`CSBoot.sys`, error 0xC1900101) can run again, then let Kintsugi's own security-agent
//! install put it back. The server half is `FalconRepairRoute*` (it switches uninstall protection off for this one host
//! first, and reinstalls afterwards); this file is only the `falcon-uninstall` log-collection action (`hardware_check`).
//!
//! The route was done by hand for two PCs on 21–22 Dec 2026, and what worked is what this does:
//!
//! 1. **The per-device flag file** (`config::security_install_flag_path`) is written with [`FLAG_CONTENT`], so this agent's
//!    security-agent install pass runs the reinstall job the server queues later. It is written only when absent: a flag an
//!    administrator made is theirs, is left as it is, and is never deleted by [`after_probe`].
//! 2. **Falcon's own cached uninstaller** (`FalconSensor_Windows.x64.exe` under `Package Cache`, found through its entry in
//!    Add/Remove Programs) is run with `/uninstall /quiet /norestart /log <file>` **as a direct child of the service**. From
//!    Task Scheduler it failed 0x80070005, and on battery a scheduled task never started at all (IP-1273 items 25 and 26), so
//!    there is no scheduled task here. It gets [`UNINSTALL_BUDGET`], and the bounded runner kills its tree after that.
//! 3. **`CSAgent` must be gone** afterwards, else the action fails: the repair would roll back on the same driver.
//! 4. **The repair install is armed again** exactly as a `repair-install` request does ([`crate::repair_install::request`]).
//! 5. **When a fresh check finds Falcon ok again** and the flag still says [`FLAG_CONTENT`], [`after_probe`] deletes it, so the
//!    install pass goes back to off, as it was put by hand on 22 Dec. "Fresh" is the point (IP-1342 review): the security-agent
//!    check is cached for 55 minutes, so one made before the uninstall still says ok. The flag therefore carries the time the
//!    uninstall finished (`uninstalled=<epoch>`), and only a check made after it, with `CSAgent` actually present, counts.
//!
//! Nothing here switches uninstall protection off: that is a Falcon-console setting the server changes, through the API, for
//! one host. With protection on, the uninstaller refuses and the action fails with its log's last lines.

use std::path::{Path, PathBuf};
use std::time::Duration;

use crate::{config, logging};

/// What the flag file's first line says while a repair route owns it. A second line, `uninstalled=<epoch seconds>`, is added when
/// the uninstall has finished ([`stamp_uninstalled`]).
pub const FLAG_CONTENT: &str = "falcon-repair-route";
const UNINSTALLED_KEY: &str = "uninstalled=";
/// The uninstaller's time limit. Falcon's own takes a minute or two; the rest is for a PC that is busy.
pub const UNINSTALL_BUDGET: Duration = Duration::from_secs(15 * 60);
/// How many of the uninstaller's last log lines go into the report.
const LOG_LINES: usize = 20;
const UNINSTALLER_FILE: &str = "FalconSensor_Windows.x64.exe";
const SENSOR_NAME: &str = "CrowdStrike Windows Sensor";
const CSAGENT_KEY: &str = r"SYSTEM\CurrentControlSet\Services\CSAgent";

/// The values of one Add/Remove Programs entry that name its uninstaller.
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct ArpEntry {
    pub display_name: String,
    pub uninstall_string: String,
    pub bundle_cache_path: String,
}

/// The first quoted token of an uninstall string, or, with no quotes, everything up to the first `.exe`.
fn program_of(uninstall_string: &str) -> &str {
    let text = uninstall_string.trim();
    match text.strip_prefix('"') {
        Some(rest) => rest.split('"').next().unwrap_or_default(),
        // Unquoted, the path may hold spaces ("Package Cache"): it ends at the first ".exe".
        None => text.to_ascii_lowercase().find(".exe").map_or_else(|| text.split_whitespace().next().unwrap_or_default(), |at| &text[..at + 4]),
    }
}

/// Whether `path` is the vendor's installer in a `Package Cache` folder: the one file name, directly under a folder of the
/// cache. Anything else is not run, whatever a registry value says, because the service runs this as SYSTEM.
fn is_cached_falcon_installer(path: &str) -> bool {
    let normalised = path.replace('/', r"\");
    let parts: Vec<&str> = normalised.split('\\').filter(|part| !part.is_empty()).collect();
    let Some((file, folders)) = parts.split_last() else { return false };
    file.eq_ignore_ascii_case(UNINSTALLER_FILE)
        && !folders.iter().any(|part| *part == "..")
        && folders.iter().rev().nth(1).is_some_and(|part| part.eq_ignore_ascii_case("Package Cache"))
}

/// The Falcon sensor's cached uninstaller, from its Add/Remove Programs entry: the bundle's own `BundleCachePath` when it
/// names the cached installer, else the program in `UninstallString`.
pub fn pick_uninstaller(entries: &[ArpEntry]) -> Option<PathBuf> {
    entries
        .iter()
        .filter(|entry| entry.display_name.trim().to_ascii_lowercase().starts_with(&SENSOR_NAME.to_ascii_lowercase()))
        .flat_map(|entry| [entry.bundle_cache_path.trim(), program_of(&entry.uninstall_string)])
        .find(|candidate| is_cached_falcon_installer(candidate))
        .map(PathBuf::from)
}

/// `/uninstall /quiet /norestart /log <file>`, as the hand route ran it.
pub fn uninstall_args(log: &Path) -> Vec<String> {
    ["/uninstall", "/quiet", "/norestart", "/log"].into_iter().map(String::from).chain([log.display().to_string()]).collect()
}

/// The last `count` non-empty lines of a log, joined with " | ". The uninstaller's log is UTF-16 on some builds, so a text
/// with NUL bytes between letters is read as such.
pub fn log_tail(bytes: &[u8], count: usize) -> String {
    let text = if bytes.starts_with(&[0xFF, 0xFE]) || bytes.iter().skip(1).step_by(2).take(16).all(|b| *b == 0) && bytes.len() > 1 {
        let units: Vec<u16> = bytes.chunks_exact(2).map(|pair| u16::from_le_bytes([pair[0], pair[1]])).collect();
        String::from_utf16_lossy(&units)
    } else {
        String::from_utf8_lossy(bytes).into_owned()
    };
    let lines: Vec<&str> = text.trim_start_matches('\u{feff}').lines().map(str::trim).filter(|line| !line.is_empty()).collect();
    lines[lines.len().saturating_sub(count)..].join(" | ")
}

/// Writes the flag with [`FLAG_CONTENT`] unless a file is already there. True when this call made it.
pub fn write_flag(path: &Path) -> std::io::Result<bool> {
    match std::fs::OpenOptions::new().write(true).create_new(true).open(path) {
        Ok(mut file) => {
            std::io::Write::write_all(&mut file, FLAG_CONTENT.as_bytes())?;
            Ok(true)
        }
        Err(err) if err.kind() == std::io::ErrorKind::AlreadyExists => Ok(false),
        Err(err) => Err(err),
    }
}

/// Whether the flag is there and its first line says it is the repair route's.
pub fn flag_is_ours(path: &Path) -> bool {
    std::fs::read_to_string(path).is_ok_and(|text| text.lines().next().is_some_and(|line| line.trim() == FLAG_CONTENT))
}

/// Adds the time the uninstall finished to the flag, when it is the route's. False when it is not (an administrator's flag is not touched).
pub fn stamp_uninstalled(path: &Path, epoch: u64) -> bool {
    flag_is_ours(path) && std::fs::write(path, format!("{FLAG_CONTENT}\n{UNINSTALLED_KEY}{epoch}\n")).is_ok()
}

/// When the uninstall finished, from the flag. None when the flag is not the route's or has no stamp: [`after_probe`] then waits.
pub fn uninstalled_at(path: &Path) -> Option<u64> {
    if !flag_is_ours(path) {
        return None;
    }
    std::fs::read_to_string(path).ok()?.lines().find_map(|line| line.trim().strip_prefix(UNINSTALLED_KEY)?.trim().parse().ok())
}

/// Whether a security-agent check that says Falcon is ok may end the route's hold on the install switch: it must have been made
/// after the uninstall finished, or it is the 55-minute cache still describing the PC as it was.
pub fn check_ends_the_hold(checked_at_rfc3339: &str, uninstalled_epoch: u64, falcon_present: bool) -> bool {
    use time::format_description::well_known::Rfc3339;
    falcon_present
        && time::OffsetDateTime::parse(checked_at_rfc3339, &Rfc3339).is_ok_and(|checked| checked.unix_timestamp() > i64::try_from(uninstalled_epoch).unwrap_or(i64::MAX))
}

/// Deletes the flag when it is the repair route's. True when it did.
pub fn clear_flag_if_ours(path: &Path) -> bool {
    flag_is_ours(path) && std::fs::remove_file(path).is_ok()
}

/// What the service calls after each security-agent report: a **fresh** check that finds Falcon ok again ends the route's hold on the
/// install switch. Anything else leaves the flag, so the reinstall job still runs. Fresh means made after the uninstall finished
/// ([`check_ends_the_hold`]) and with `CSAgent` really present, so neither the 55-minute cache nor a half-finished uninstall can delete it.
pub fn after_probe(entries: &[crate::security_agents::Entry]) {
    let flag = config::security_install_flag_path();
    let Some(uninstalled) = uninstalled_at(&flag) else {
        return;
    };
    let ok = entries.iter().any(|entry| {
        entry.provider == crate::install_security_agent::PROVIDER
            && entry.status == crate::security_agents::Status::Ok
            && check_ends_the_hold(&entry.checked_at, uninstalled, csagent_present())
    });
    if ok && clear_flag_if_ours(&flag) {
        logging::info("falcon repair route: Falcon is back, so the per-device security install switch is off again");
    }
}

/// Whether `canonical` (already resolved by the file system) is `<root>\<one folder>\FalconSensor_Windows.x64.exe`: the vendor's file
/// directly inside a bundle folder of the machine's own `Package Cache`, and nowhere else. `root` is `%ProgramData%\Package Cache`
/// resolved the same way. Pure, so the rule is tested without a disk.
pub fn is_in_package_cache(canonical: &Path, root: &Path) -> bool {
    let name_ok = canonical.file_name().is_some_and(|n| n.to_string_lossy().eq_ignore_ascii_case(UNINSTALLER_FILE));
    let bundle = canonical.parent();
    name_ok && bundle.and_then(Path::parent).is_some_and(|parent| parent == root) && bundle.is_some_and(|b| b != root)
}

/// The path Falcon's uninstaller will be run from, or why not. The registry value only *names* it (HKLM, admin-writable, but
/// the service runs this as SYSTEM): it is resolved, must be inside **this machine's** `%ProgramData%\Package Cache` (not
/// `%LOCALAPPDATA%\Package Cache`, which a user can write), must not be or sit behind a link or junction, and must carry a valid
/// CrowdStrike signature, all checked right before it runs (IP-1342 review).
fn validated_uninstaller(named: &Path) -> Result<PathBuf, String> {
    let program_data = std::env::var("ProgramData").ok().filter(|v| !v.trim().is_empty()).unwrap_or_else(|| r"C:\ProgramData".to_string());
    let root = std::fs::canonicalize(Path::new(&program_data).join("Package Cache")).map_err(|_| "this PC has no Package Cache folder".to_string())?;
    let canonical = std::fs::canonicalize(named).map_err(|_| "Falcon's cached uninstaller is named in Add/Remove Programs but is not on the disk".to_string())?;
    if !canonical.is_file() {
        return Err("Falcon's cached uninstaller is not a file".to_string());
    }
    if !is_in_package_cache(&canonical, &root) {
        return Err("Falcon's uninstaller is not in this PC's Package Cache, so Kintsugi will not run it".to_string());
    }
    for path in [canonical.as_path(), canonical.parent().unwrap_or(&canonical)] {
        if is_reparse_point(path) {
            return Err("Falcon's uninstaller or its folder is a link, so Kintsugi will not run it".to_string());
        }
    }
    crate::security_install::crowdstrike_signature_ok(&canonical).map_err(|why| format!("Falcon's uninstaller is not signed by CrowdStrike: {why}"))?;
    Ok(canonical)
}

/// A symbolic link, junction or other reparse point (FILE_ATTRIBUTE_REPARSE_POINT). Unreadable counts as one.
fn is_reparse_point(path: &Path) -> bool {
    use std::os::windows::fs::MetadataExt;
    const REPARSE_POINT: u32 = 0x400;
    std::fs::symlink_metadata(path).map_or(true, |m| m.file_attributes() & REPARSE_POINT != 0)
}

fn read_arp() -> Vec<ArpEntry> {
    use winreg::enums::{HKEY_LOCAL_MACHINE, KEY_READ, KEY_WOW64_32KEY, KEY_WOW64_64KEY};
    use winreg::RegKey;
    let mut entries = Vec::new();
    for view in [KEY_WOW64_64KEY, KEY_WOW64_32KEY] {
        let Ok(root) = RegKey::predef(HKEY_LOCAL_MACHINE).open_subkey_with_flags(r"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall", KEY_READ | view) else {
            continue;
        };
        for name in root.enum_keys().flatten() {
            let Ok(key) = root.open_subkey_with_flags(&name, KEY_READ) else { continue };
            let value = |field: &str| key.get_value::<String, _>(field).unwrap_or_default();
            entries.push(ArpEntry { display_name: value("DisplayName"), uninstall_string: value("UninstallString"), bundle_cache_path: value("BundleCachePath") });
        }
    }
    entries
}

fn csagent_present() -> bool {
    use winreg::enums::{HKEY_LOCAL_MACHINE, KEY_READ, KEY_WOW64_64KEY};
    winreg::RegKey::predef(HKEY_LOCAL_MACHINE).open_subkey_with_flags(CSAGENT_KEY, KEY_READ | KEY_WOW64_64KEY).is_ok()
}

/// The action. `(outcome, detail)` for `hardware_check`: `done`, `failed` or `skipped`.
/// Whether an uninstall request has nothing left to do because an earlier one already did it: the flag is the route's, it is stamped
/// `uninstalled=` (the uninstall finished) and `CSAgent` is gone. Then this answers `done` instead of "not installed": an earlier answer
/// that never reached the server (removing the sensor can drop the network) must not read as a PC that never had Falcon (IP-1342 re-review).
pub fn already_uninstalled(flag_is_ours: bool, uninstalled_stamp: Option<u64>, falcon_present: bool) -> bool {
    flag_is_ours && uninstalled_stamp.is_some() && !falcon_present
}

/// What the uninstaller's end means, from how it ended and whether `CSAgent` is still there. **`CSAgent` gone is removed, however it ended**: a
/// 15-minute kill can land after the sensor is already off (the uninstaller hangs on its own clean-up), and an answer of "failed" for a PC that
/// really lost Falcon leaves the route guessing (IP-1342 third review).
pub fn verdict(timed_out: bool, falcon_present: bool) -> Verdict {
    match (falcon_present, timed_out) {
        (false, _) => Verdict::Removed,
        (true, true) => Verdict::TimedOut,
        (true, false) => Verdict::StillThere,
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Verdict {
    Removed,
    TimedOut,
    StillThere,
}

/// Removes the flag when *this call* made it, and does nothing otherwise: a failed uninstall must not leave the per-device install switch on
/// for good (the stamp-only `after_probe` would never clear it), and a flag an administrator made, or an earlier call made, is not ours to remove.
pub fn abandon_flag(path: &Path, made_by_this_call: bool) -> bool {
    made_by_this_call && std::fs::remove_file(path).is_ok()
}

/// The action. `(outcome, detail)` for `hardware_check`: `done`, `failed` or `skipped`.
pub fn run() -> (&'static str, String) {
    let flag = config::security_install_flag_path();
    if already_uninstalled(flag_is_ours(&flag), uninstalled_at(&flag), csagent_present()) {
        return ("done", "Falcon had already been uninstalled by an earlier request, and is still off. The repair install was armed then.".to_string());
    }
    if crate::repair_install::setup_running() {
        return ("skipped", "Windows setup is running, so Falcon is not removed under it.".to_string());
    }
    let entries = read_arp();
    let uninstaller = pick_uninstaller(&entries);
    if uninstaller.is_none() && !csagent_present() {
        return ("skipped", "CrowdStrike Falcon is not installed on this PC.".to_string());
    }
    let Some(uninstaller) = uninstaller else {
        return ("skipped", "Falcon is installed but its Add/Remove Programs entry names no cached uninstaller, so Kintsugi cannot run it.".to_string());
    };
    let uninstaller = match validated_uninstaller(&uninstaller) {
        Ok(path) => path,
        Err(why) => return ("skipped", why),
    };
    let made = match write_flag(&flag) {
        Ok(made) => {
            if made {
                logging::info("falcon repair route: the per-device security install switch is on until Falcon is back");
            }
            made
        }
        Err(err) => return ("failed", format!("Could not write the security install switch file, so nothing was removed: {err}")),
    };
    let log = config::falcon_uninstall_log_path();
    let _ = std::fs::remove_file(&log);
    logging::info("falcon repair route: running Falcon's own uninstaller");
    let mut command = std::process::Command::new(&uninstaller);
    command.args(uninstall_args(&log));
    let finished = match crate::upgrade::run_bounded(command, Some(UNINSTALL_BUDGET)) {
        Ok(finished) => finished,
        Err(err) => {
            abandon_flag(&flag, made);
            return ("failed", format!("Could not start Falcon's uninstaller: {err:#}"));
        }
    };
    let tail = log_tail(&std::fs::read(&log).unwrap_or_default(), LOG_LINES);
    let code = finished.status.map_or_else(|| "timed out".to_string(), |status| status.code().map_or_else(|| "none".to_string(), |code| code.to_string()));
    match verdict(finished.status.is_none(), csagent_present()) {
        Verdict::Removed => {}
        Verdict::TimedOut => {
            abandon_flag(&flag, made);
            return ("failed", format!("Falcon's uninstaller did not finish in {} minutes and was stopped. Its log: {tail}", UNINSTALL_BUDGET.as_secs() / 60));
        }
        Verdict::StillThere => {
            abandon_flag(&flag, made);
            return ("failed", format!("Falcon's uninstaller exited with code {code} but the CSAgent service is still there. Its log: {tail}"));
        }
    }
    // From here the security-agent check must be newer than this, or `after_probe` would take the cache's old "ok" for Falcon back.
    stamp_uninstalled(&flag, crate::repair_install::now_epoch());
    // Armed exactly as a `repair-install` request does; one already wanted or running is the step under way.
    let armed = match crate::repair_install::request() {
        Ok(()) => "The repair install is wanted again.".to_string(),
        Err(why) => why.to_string(),
    };
    ("done", format!("Falcon was uninstalled (exit code {code}). {armed} Log: {tail}"))
}

#[cfg(test)]
mod tests {
    use super::*;

    fn entry(name: &str, uninstall: &str, bundle: &str) -> ArpEntry {
        ArpEntry { display_name: name.into(), uninstall_string: uninstall.into(), bundle_cache_path: bundle.into() }
    }

    const CACHED: &str = r"C:\ProgramData\Package Cache\{3f2a1c9e-0000-4000-8000-000000000001}\FalconSensor_Windows.x64.exe";

    #[test]
    fn the_sensors_cached_uninstaller_is_picked_from_its_entry() {
        let entries = [
            entry("Microsoft Edge", r#""C:\Program Files (x86)\Microsoft\Edge\setup.exe" --uninstall"#, ""),
            entry("CrowdStrike Windows Sensor", &format!("\"{CACHED}\" /uninstall"), CACHED),
        ];
        assert_eq!(pick_uninstaller(&entries), Some(PathBuf::from(CACHED)));
        // No BundleCachePath: the program in UninstallString, quoted or not.
        assert_eq!(pick_uninstaller(&[entry("CrowdStrike Windows Sensor", &format!("\"{CACHED}\" /uninstall"), "")]), Some(PathBuf::from(CACHED)));
        let unquoted = r"C:\ProgramData\Package Cache\{x}\FalconSensor_Windows.x64.exe";
        assert_eq!(pick_uninstaller(&[entry("crowdstrike windows sensor", &format!("{unquoted} /uninstall"), "")]), Some(PathBuf::from(unquoted)));
    }

    #[test]
    fn nothing_but_falcons_installer_in_the_package_cache_is_picked() {
        let sensor = |uninstall: &str, bundle: &str| pick_uninstaller(&[entry("CrowdStrike Windows Sensor", uninstall, bundle)]);
        assert_eq!(sensor("", ""), None);
        assert_eq!(sensor(r"MsiExec.exe /X{AAAA}", ""), None);
        assert_eq!(sensor(r#""C:\Temp\FalconSensor_Windows.x64.exe" /uninstall"#, ""), None, "not in the Package Cache");
        assert_eq!(sensor(r#""C:\ProgramData\Package Cache\{x}\evil.exe" /uninstall"#, ""), None, "not the vendor's file name");
        assert_eq!(sensor("", r"C:\ProgramData\Package Cache\..\..\FalconSensor_Windows.x64.exe"), None, "no parent steps");
        assert_eq!(sensor("", r"C:\Package Cache\FalconSensor_Windows.x64.exe"), None, "directly in the cache folder is not a bundle folder");
        // An entry that is not the sensor is never read, whatever it says.
        assert_eq!(pick_uninstaller(&[entry("Other Product", "", CACHED)]), None);
        // A bad bundle path falls back to a good uninstall string.
        assert_eq!(sensor(&format!("\"{CACHED}\" /uninstall"), r"C:\Temp\x.exe"), Some(PathBuf::from(CACHED)));
    }

    #[test]
    fn the_uninstall_command_line_is_the_one_run_by_hand() {
        assert_eq!(
            uninstall_args(Path::new(r"C:\ProgramData\Kintsugi\kintsugi-agent\falcon-uninstall.log")),
            ["/uninstall", "/quiet", "/norestart", "/log", r"C:\ProgramData\Kintsugi\kintsugi-agent\falcon-uninstall.log"]
        );
    }

    #[test]
    fn the_log_tail_keeps_the_last_lines_in_either_encoding() {
        let text: String = (1..=30).map(|n| format!("line {n}\r\n\r\n")).collect();
        let tail = log_tail(text.as_bytes(), 20);
        assert!(tail.starts_with("line 11 | line 12") && tail.ends_with("line 30"), "{tail}");
        assert_eq!(tail.matches(" | ").count(), 19);
        let mut wide = vec![0xFF, 0xFE];
        wide.extend("one\r\ntwo\r\n".encode_utf16().flat_map(u16::to_le_bytes));
        assert_eq!(log_tail(&wide, 20), "one | two");
        assert_eq!(log_tail(b"", 20), "");
    }

    #[test]
    fn only_the_vendors_file_in_a_bundle_folder_of_the_machines_package_cache_is_in_it() {
        let root = Path::new(r"C:\ProgramData\Package Cache");
        let ok = Path::new(r"C:\ProgramData\Package Cache\{3f2a1c9e}\FalconSensor_Windows.x64.exe");
        assert!(is_in_package_cache(ok, root));
        assert!(is_in_package_cache(Path::new(r"C:\ProgramData\Package Cache\{x}\falconsensor_windows.x64.EXE"), root));
        // A user's own Package Cache, another drive, the folder itself, a deeper folder, the wrong file: none.
        assert!(!is_in_package_cache(Path::new(r"C:\Users\a\AppData\Local\Package Cache\{x}\FalconSensor_Windows.x64.exe"), root));
        assert!(!is_in_package_cache(Path::new(r"D:\ProgramData\Package Cache\{x}\FalconSensor_Windows.x64.exe"), root));
        assert!(!is_in_package_cache(Path::new(r"C:\ProgramData\Package Cache\FalconSensor_Windows.x64.exe"), root));
        assert!(!is_in_package_cache(Path::new(r"C:\ProgramData\Package Cache\{x}\sub\FalconSensor_Windows.x64.exe"), root));
        assert!(!is_in_package_cache(Path::new(r"C:\ProgramData\Package Cache\{x}\other.exe"), root));
    }

    #[test]
    fn a_check_made_before_the_uninstall_never_ends_the_hold() {
        let uninstalled = 1_766_000_000; // 2025-12-17T19:33:20Z
        assert!(!check_ends_the_hold("2025-12-17T19:30:00Z", uninstalled, true), "the 55-minute cache, made before");
        assert!(!check_ends_the_hold("2025-12-17T19:33:20Z", uninstalled, true), "not strictly after");
        assert!(check_ends_the_hold("2025-12-17T19:40:00Z", uninstalled, true));
        assert!(!check_ends_the_hold("2025-12-17T19:40:00Z", uninstalled, false), "CSAgent must really be there");
        assert!(!check_ends_the_hold("yesterday", uninstalled, true), "an unreadable time is not fresh");
    }

    #[test]
    fn the_flag_carries_the_uninstall_time_and_only_a_stamped_routes_flag_can_be_cleared_by_a_probe() {
        let folder = std::env::temp_dir().join(format!("kintsugi-falcon-stamp-test-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&folder);
        std::fs::create_dir_all(&folder).unwrap();
        let flag = folder.join("security-agent-install-enabled");

        assert_eq!(uninstalled_at(&flag), None);
        assert!(!stamp_uninstalled(&flag, 5), "no flag, nothing to stamp");
        assert!(write_flag(&flag).unwrap());
        assert_eq!(uninstalled_at(&flag), None, "before the uninstall has finished, a probe waits");
        assert!(stamp_uninstalled(&flag, 1_766_000_000));
        assert!(flag_is_ours(&flag), "the stamp does not make it someone else's");
        assert_eq!(uninstalled_at(&flag), Some(1_766_000_000));

        std::fs::write(&flag, "uninstalled=5\n").unwrap();
        assert_eq!(uninstalled_at(&flag), None, "an administrator's flag is never the route's");
        assert!(!stamp_uninstalled(&flag, 9));
        let _ = std::fs::remove_dir_all(&folder);
    }

    #[test]
    fn an_uninstaller_killed_after_falcon_was_already_gone_is_done_not_failed() {
        assert_eq!(verdict(true, false), Verdict::Removed, "the kill came after the sensor was off");
        assert_eq!(verdict(false, false), Verdict::Removed);
        assert_eq!(verdict(true, true), Verdict::TimedOut);
        assert_eq!(verdict(false, true), Verdict::StillThere);
    }

    #[test]
    fn a_second_request_after_a_lost_answer_says_done_not_not_installed() {
        assert!(already_uninstalled(true, Some(1_766_000_000), false));
        assert!(!already_uninstalled(true, None, false), "no stamp: the uninstall never finished");
        assert!(!already_uninstalled(true, Some(1), true), "Falcon is back: an ordinary run");
        assert!(!already_uninstalled(false, Some(1), false), "an administrator's flag, not the route's");
    }

    #[test]
    fn a_failed_uninstall_removes_the_flag_it_made_and_only_that_one() {
        let folder = std::env::temp_dir().join(format!("kintsugi-falcon-abandon-test-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&folder);
        std::fs::create_dir_all(&folder).unwrap();
        let flag = folder.join("security-agent-install-enabled");

        assert!(write_flag(&flag).unwrap());
        assert!(abandon_flag(&flag, true));
        assert!(!flag.exists());

        // A flag already there (an administrator's, or an earlier call's) is left, as a call that did not make it must.
        std::fs::write(&flag, "").unwrap();
        assert!(!write_flag(&flag).unwrap());
        assert!(!abandon_flag(&flag, false));
        assert!(flag.exists());
        let _ = std::fs::remove_dir_all(&folder);
    }

    #[test]
    fn the_flag_round_trips_and_a_flag_that_is_not_ours_is_left_alone() {
        let folder = std::env::temp_dir().join(format!("kintsugi-falcon-flag-test-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&folder);
        std::fs::create_dir_all(&folder).unwrap();
        let flag = folder.join("security-agent-install-enabled");

        assert!(!flag_is_ours(&flag));
        assert!(!clear_flag_if_ours(&flag));
        assert!(write_flag(&flag).unwrap(), "written when absent");
        assert_eq!(std::fs::read_to_string(&flag).unwrap(), FLAG_CONTENT);
        assert!(flag_is_ours(&flag));
        assert!(!write_flag(&flag).unwrap(), "a second write changes nothing");
        assert!(clear_flag_if_ours(&flag));
        assert!(!flag.exists());

        // An administrator's flag, whatever it holds, is never taken over or deleted.
        std::fs::write(&flag, "").unwrap();
        assert!(!write_flag(&flag).unwrap());
        assert!(!flag_is_ours(&flag));
        assert!(!clear_flag_if_ours(&flag));
        assert!(flag.exists());
        let _ = std::fs::remove_dir_all(&folder);
    }
}
