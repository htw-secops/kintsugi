//! Whether the system volume is encrypted: FileVault, as `fdesetup status` reports it. Sent on every
//! check-in as `RegisterHostRequest.diskEncryption`, which mirrors `CreateHostCommand.DiskEncryption`;
//! the server keeps it through `Host.RecordDiskEncryption`. The Windows agent reads BitLocker and the
//! Linux agent LUKS, and all three answer in the same words — see "Disk encryption" in
//! clients/CLAUDE.md.

use std::process::Command;

use crate::logging;

const FDESETUP: &str = "/usr/bin/fdesetup";

/// `"on"`, `"off"` or `"unknown"`. Never `"suspended"`: FileVault has no state where the volume is
/// encrypted but its protection is switched off. Never an error either, since the answer rides on
/// the check-in and must not hold it up — a check that could not tell says `"unknown"`.
pub fn state() -> &'static str {
    match Command::new(FDESETUP).arg("status").output() {
        Ok(output) if output.status.success() => from_fdesetup_status(&String::from_utf8_lossy(&output.stdout)),
        Ok(output) => {
            logging::warn(&format!(
                "could not read FileVault's state: fdesetup status exited with {}: {}",
                output.status,
                String::from_utf8_lossy(&output.stderr).trim()
            ));
            "unknown"
        }
        Err(err) => {
            logging::warn(&format!("could not run {FDESETUP} status: {err}"));
            "unknown"
        }
    }
}

/// The first line decides it. Later lines add detail ("Encryption in progress: Percent completed =
/// …", "Deferred enablement appears to be active for user …") that does not change the answer.
fn from_fdesetup_status(stdout: &str) -> &'static str {
    let first = stdout.lines().next().unwrap_or_default().trim_start();
    if first.starts_with("FileVault is On") {
        "on"
    } else if first.starts_with("FileVault is Off") {
        "off"
    } else {
        "unknown"
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn on_and_off_are_read_from_the_first_line() {
        assert_eq!(from_fdesetup_status("FileVault is On.\n"), "on");
        assert_eq!(from_fdesetup_status("FileVault is On.\nEncryption in progress: Percent completed = 41.2\n"), "on");
        assert_eq!(from_fdesetup_status("FileVault is Off.\n"), "off");
        assert_eq!(from_fdesetup_status("FileVault is Off.\nDeferred enablement appears to be active for user 'sam'.\n"), "off");
    }

    #[test]
    fn anything_else_is_unknown() {
        assert_eq!(from_fdesetup_status(""), "unknown");
        assert_eq!(from_fdesetup_status("\n"), "unknown");
        assert_eq!(from_fdesetup_status("Error: unable to determine status.\n"), "unknown");
        // "On" further down is not an answer: only the first line is.
        assert_eq!(from_fdesetup_status("Something new\nFileVault is On.\n"), "unknown");
        assert_eq!(from_fdesetup_status("\u{fffd}\u{fffd}garbage"), "unknown");
    }
}
