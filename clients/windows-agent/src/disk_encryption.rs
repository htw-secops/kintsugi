//! Whether the system volume is encrypted: BitLocker on `%SystemDrive%`. Sent on every check-in as
//! `RegisterHostRequest.diskEncryption`, which mirrors `CreateHostCommand.DiskEncryption`; the server
//! keeps it through `Host.RecordDiskEncryption`. The macOS agent reads FileVault and the Linux agent
//! LUKS, and all three answer in the same words — see "Disk encryption" in clients/CLAUDE.md.

use std::time::Duration;

use crate::config;
use crate::logging;
use crate::os_update::run_powershell_file_within;

/// Reads BitLocker through WMI's `Win32_EncryptableVolume` rather than `manage-bde -status`, whose
/// text is translated on a non-English Windows. Prints two numbers, each only when its method
/// answered: `GetProtectionStatus` (0 off, 1 on, 2 unknown — a locked volume) and
/// `GetConversionStatus` (0 fully decrypted, 1 fully encrypted, 2–5 encrypting or decrypting, or
/// paused part-way through either). A PC with no BitLocker provider at all (some Home editions)
/// fails the query, which is `"unknown"`, not `"off"`: nothing said the volume was decrypted.
const BITLOCKER_SCRIPT: &str = r#"
$volume = Get-CimInstance -Namespace 'root\CIMV2\Security\MicrosoftVolumeEncryption' -ClassName Win32_EncryptableVolume -Filter "DriveLetter = '$env:SystemDrive'" -ErrorAction Stop | Select-Object -First 1
if (-not $volume) { exit 0 }
$protection = Invoke-CimMethod -InputObject $volume -MethodName GetProtectionStatus -ErrorAction Stop
$conversion = Invoke-CimMethod -InputObject $volume -MethodName GetConversionStatus -ErrorAction Stop
if ($protection.ReturnValue -eq 0) { Write-Output ('PROTECTION=' + $protection.ProtectionStatus) }
if ($conversion.ReturnValue -eq 0) { Write-Output ('CONVERSION=' + $conversion.ConversionStatus) }
"#;

/// Generous for one WMI query and two method calls; a hung provider is killed rather than holding up
/// the check-in this answer rides on.
const BITLOCKER_BUDGET: Duration = Duration::from_secs(60);

/// `"on"`, `"off"`, `"suspended"` or `"unknown"`. Never an error, since the answer rides on the
/// check-in and must not hold it up — a check that could not tell says `"unknown"`.
///
/// **From a file, never inline** (IP-1166): `Win32_EncryptableVolume` on SYSTEM PowerShell's command line is the kind of
/// recon CrowdStrike Falcon blocks (see `os_update::run_powershell_file_within`). The exit code still means what it did:
/// the script's only failures are the `-ErrorAction Stop` throws, and an unhandled throw ends a `-File` run with 1, as
/// it ended a `-Command` one; either way the output then holds no numbers, which reads as `"unknown"`.
pub fn state() -> &'static str {
    match run_powershell_file_within(&config::disk_encryption_script_path(), BITLOCKER_SCRIPT, BITLOCKER_BUDGET) {
        Ok(output) if output.status.success() => from_bitlocker_status(&String::from_utf8_lossy(&output.stdout)),
        Ok(output) => {
            logging::warn(&format!(
                "could not read BitLocker's state: PowerShell exited with {}: {}",
                output.status,
                String::from_utf8_lossy(&output.stderr).trim()
            ));
            "unknown"
        }
        Err(err) => {
            logging::warn(&format!("could not run PowerShell to read BitLocker's state: {err:#}"));
            "unknown"
        }
    }
}

/// [`BITLOCKER_SCRIPT`]'s two numbers as one word. `suspended` is any volume holding encrypted data
/// with protection off: protectors suspended (`Suspend-BitLocker`, which BIOS updates do), part-way
/// through encrypting or decrypting, or encrypted under a clear key still waiting to be activated.
/// None of those protects the data, but none is a decrypted volume either, which is all `off` means.
fn from_bitlocker_status(stdout: &str) -> &'static str {
    let number = |key: &str| stdout.lines().find_map(|line| line.trim().strip_prefix(key)?.trim().parse::<u32>().ok());
    word(number("PROTECTION="), number("CONVERSION="))
}

/// `GetProtectionStatus` and `GetConversionStatus` as one word, each `None` when its method did not answer. Shared with
/// the `bitlocker` baseline item (`bitlocker::Volume::state`), so the item and the check-in never disagree about it.
pub(crate) fn word(protection: Option<u32>, conversion: Option<u32>) -> &'static str {
    match (protection, conversion) {
        (Some(1), _) => "on",
        (Some(0), Some(0)) => "off",
        (Some(0), Some(1..=5)) => "suspended",
        _ => "unknown",
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn protection_on_is_on() {
        assert_eq!(from_bitlocker_status("PROTECTION=1\r\nCONVERSION=1\r\n"), "on");
        assert_eq!(from_bitlocker_status("PROTECTION=1\r\n"), "on");
    }

    #[test]
    fn protection_off_on_a_fully_decrypted_volume_is_off() {
        assert_eq!(from_bitlocker_status("PROTECTION=0\r\nCONVERSION=0\r\n"), "off");
    }

    #[test]
    fn protection_off_on_a_volume_holding_encrypted_data_is_suspended() {
        for conversion in 1..=5 {
            assert_eq!(from_bitlocker_status(&format!("PROTECTION=0\r\nCONVERSION={conversion}\r\n")), "suspended", "{conversion}");
        }
    }

    #[test]
    fn anything_else_is_unknown() {
        // A locked volume, protection off with no conversion answer, a conversion status this does
        // not know, no BitLocker volume at all, and output that is not the script's.
        assert_eq!(from_bitlocker_status("PROTECTION=2\r\nCONVERSION=1\r\n"), "unknown");
        assert_eq!(from_bitlocker_status("PROTECTION=0\r\n"), "unknown");
        assert_eq!(from_bitlocker_status("PROTECTION=0\r\nCONVERSION=6\r\n"), "unknown");
        assert_eq!(from_bitlocker_status("CONVERSION=1\r\n"), "unknown");
        assert_eq!(from_bitlocker_status(""), "unknown");
        assert_eq!(from_bitlocker_status("PROTECTION=on\r\nCONVERSION=\r\n"), "unknown");
        assert_eq!(from_bitlocker_status("Volume C: [OS]\r\n    Protection Status:    Protection On\r\n"), "unknown");
    }

    /// IP-1166: `Win32_EncryptableVolume` is recon Falcon blocks on SYSTEM PowerShell's command line, so `state` runs the
    /// pass from `disk-encryption.ps1` and the command carries only that path.
    #[test]
    fn state_runs_the_pass_from_its_own_file_never_inline() {
        crate::os_update::assert_runs_from_its_own_file(&config::disk_encryption_script_path(), "disk-encryption.ps1", BITLOCKER_SCRIPT);
        let source = include_str!("disk_encryption.rs").replace("\r\n", "\n");
        let body = crate::os_update::function_body(&source, "\npub fn state() -> &'static str {");
        assert!(body.contains("run_powershell_file_within(&config::disk_encryption_script_path(), BITLOCKER_SCRIPT, BITLOCKER_BUDGET)"), "{body}");
        assert!(!body.contains("run_powershell_within(") && !body.contains("run_powershell("), "{body}");
    }

}
