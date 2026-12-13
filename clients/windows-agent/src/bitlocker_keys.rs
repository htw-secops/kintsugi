//! Escrows the system volume's BitLocker recovery passwords with the server (IP-1158), so that a TPM reset or a BIOS
//! update that drops a PC to the recovery screen is one reveal away from unlocking, not a lost disk. The server's half is
//! `Kintsugi.WebApi/Controllers/BitLockerKeysController.cs` and "BitLocker recovery keys" in src/CLAUDE.md; the state
//! word this follows is `disk_encryption::state`, and "Disk encryption" in clients/CLAUDE.md covers both.
//!
//! **A key crosses the wire once.** The exchange is two requests to `POST /api/bitlocker-keys`: the first names the
//! protector IDs only, the server answers `needed` (the IDs it does not hold, or holds but can no longer decrypt), and
//! only then is a second request sent carrying the recovery password for exactly those IDs. So an hourly check-in
//! sends no secret at all once the server has it, and a server whose Data Protection key ring was lost asks again for
//! every key of every host that still checks in.
//!
//! **A recovery password never reaches a log.** [`Protector`]'s `Debug` is written by hand and prints the ID only, the
//! wire structs derive no `Debug`, nothing here logs the script's stdout or a response body, and a test formats a
//! protector to prove it.

use std::fmt;
use std::time::Duration;

use anyhow::{Context, Result};
use serde::{Deserialize, Serialize};

use crate::config::{self, Config};
use crate::logging;
use crate::os_update::run_powershell_file_within;

/// Reads the recovery passwords of `%SystemDrive%` through WMI's `Win32_EncryptableVolume`, the same class and the same
/// numbers `disk_encryption::BITLOCKER_SCRIPT` reads, never `manage-bde -protectors -get`, whose text is translated on
/// a non-English Windows. `GetKeyProtectors` with `KeyProtectorType = 3` lists only numerical-password protectors (a
/// TPM or a startup key has no password to escrow); each ID is then asked for its `NumericalPassword`. The type is
/// passed as `[uint32]`, the parameter's CIM type, rather than left to PowerShell's default `Int32`. Prints `MOUNT=` once and one
/// `PROTECTOR=<id> <password>` line per protector whose read answered 0; anything that failed is left out, so a partial
/// answer escrows what it can.
const KEYS_SCRIPT: &str = r#"
$volume = Get-CimInstance -Namespace 'root\CIMV2\Security\MicrosoftVolumeEncryption' -ClassName Win32_EncryptableVolume -Filter "DriveLetter = '$env:SystemDrive'" -ErrorAction Stop | Select-Object -First 1
if (-not $volume) { exit 0 }
Write-Output ('MOUNT=' + $volume.DriveLetter)
$listed = Invoke-CimMethod -InputObject $volume -MethodName GetKeyProtectors -Arguments @{ KeyProtectorType = [uint32]3 } -ErrorAction Stop
if ($listed.ReturnValue -ne 0) { exit 0 }
foreach ($id in @($listed.VolumeKeyProtectorID)) {
    $read = Invoke-CimMethod -InputObject $volume -MethodName GetKeyProtectorNumericalPassword -Arguments @{ VolumeKeyProtectorID = $id } -ErrorAction SilentlyContinue
    if ($read -and $read.ReturnValue -eq 0) { Write-Output ('PROTECTOR=' + $id + ' ' + $read.NumericalPassword) }
}
"#;

/// The same budget as the state read, for the same reason: a hung WMI provider is killed rather than holding up the
/// check-in.
const KEYS_BUDGET: Duration = Duration::from_secs(60);

/// More than any real volume carries (Windows allows a handful of numerical passwords per volume). A longer answer is
/// cut here, and the server refuses past its own `MaxProtectors` (32), which stays above this.
pub const MAX_PROTECTORS: usize = 16;

/// One numerical-password protector of the system volume.
pub struct Protector {
    /// BitLocker's key protector ID: a GUID in braces, the same ID the recovery screen shows the start of.
    pub id: String,
    recovery_password: String,
}

/// Hand-written so that `{:?}` on a protector, or on anything holding one, cannot print the password.
impl fmt::Debug for Protector {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("Protector").field("id", &self.id).field("recovery_password", &"[redacted]").finish()
    }
}

/// What [`read`] found on the system volume.
#[derive(Debug)]
pub struct VolumeKeys {
    /// The drive letter with its colon, `C:`.
    pub mount_point: String,
    pub protectors: Vec<Protector>,
}

/// The system volume's recovery passwords, or an empty list. Never an error: a failed read means nothing is escrowed
/// this time, and the check-in it runs beside is never failed or delayed by it.
///
/// **From a file, never inline** (IP-1186): `Win32_EncryptableVolume` on SYSTEM PowerShell's command line is the recon
/// CrowdStrike Falcon blocks (see `os_update::run_powershell_file_within` and `disk_encryption::state`, IP-1166). The
/// script text holds no secret: the passwords are only ever in its stdout.
pub fn read() -> Option<VolumeKeys> {
    match run_powershell_file_within(&config::bitlocker_keys_script_path(), KEYS_SCRIPT, KEYS_BUDGET) {
        Ok(output) if output.status.success() => parse(&String::from_utf8_lossy(&output.stdout)),
        // Only the exit status: stdout carries the passwords, and stderr is not needed to know the read failed.
        Ok(output) => {
            logging::warn(&format!("could not read the BitLocker recovery keys: PowerShell exited with {}", output.status));
            None
        }
        Err(err) => {
            logging::warn(&format!("could not run PowerShell to read the BitLocker recovery keys: {err:#}"));
            None
        }
    }
}

/// [`KEYS_SCRIPT`]'s output as a mount point and its protectors. A line whose ID or password is not the shape BitLocker
/// writes is dropped rather than sent, so the server's own check (`BitLockerKeyRules`) never has to refuse a request
/// that would also have carried good keys.
fn parse(stdout: &str) -> Option<VolumeKeys> {
    let mount_point = stdout.lines().find_map(|line| line.trim().strip_prefix("MOUNT="))?.trim().to_string();
    if !is_mount_point(&mount_point) {
        return None;
    }
    let mut protectors: Vec<Protector> = Vec::new();
    for line in stdout.lines() {
        let Some(rest) = line.trim().strip_prefix("PROTECTOR=") else { continue };
        let Some((id, password)) = rest.split_once(' ') else { continue };
        let (id, password) = (id.trim(), password.trim());
        if is_protector_id(id) && is_recovery_password(password) && !protectors.iter().any(|p| p.id.eq_ignore_ascii_case(id)) {
            protectors.push(Protector { id: id.to_string(), recovery_password: password.to_string() });
        }
    }
    protectors.truncate(MAX_PROTECTORS);
    Some(VolumeKeys { mount_point, protectors })
}

/// `C:`: a drive letter and a colon, which is what `Win32_EncryptableVolume.DriveLetter` holds. Mirrors
/// `BitLockerKeyRules.MountPointPattern`.
pub fn is_mount_point(value: &str) -> bool {
    let bytes = value.as_bytes();
    bytes.len() == 2 && bytes[0].is_ascii_alphabetic() && bytes[1] == b':'
}

/// A GUID in braces, `{8-4-4-4-12}` hex digits. Mirrors `BitLockerKeyRules.ProtectorIdPattern`.
pub fn is_protector_id(value: &str) -> bool {
    let Some(inner) = value.strip_prefix('{').and_then(|v| v.strip_suffix('}')) else { return false };
    let groups: Vec<&str> = inner.split('-').collect();
    groups.len() == 5
        && groups.iter().zip([8, 4, 4, 4, 12]).all(|(group, len)| group.len() == len && group.bytes().all(|b| b.is_ascii_hexdigit()))
}

/// Exactly 8 groups of 6 digits joined by hyphens: the 48-digit recovery password `manage-bde` shows. Mirrors
/// `BitLockerKeyRules.RecoveryPasswordPattern`.
pub fn is_recovery_password(value: &str) -> bool {
    let groups: Vec<&str> = value.split('-').collect();
    groups.len() == 8 && groups.iter().all(|group| group.len() == 6 && group.bytes().all(|b| b.is_ascii_digit()))
}

/// Mirrors `ReportBitLockerKeysCommand` (camelCase). No `Debug`: the second request carries passwords.
#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct EscrowRequest<'a> {
    serial_number: &'a str,
    mount_point: &'a str,
    protectors: Vec<WireProtector<'a>>,
}

/// Mirrors `BitLockerProtectorInput`. `recoveryPassword` is left out, not sent as null, in the first request.
#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct WireProtector<'a> {
    id: &'a str,
    #[serde(skip_serializing_if = "Option::is_none")]
    recovery_password: Option<&'a str>,
}

/// Mirrors `BitLockerKeysAnswer`. `needed` absent is `None`: the ordinary escrow reads that as nothing needed, so an odd
/// answer never sends a password, but a confirmation ([`status_with`]) refuses it, because "the server holds everything"
/// is what lets the `bitlocker` item encrypt and a rotation delete a protector, and it must never be read into a missing
/// field. `rotate` absent is nothing to rotate, so an older server never has a protector deleted.
#[derive(Deserialize, Default)]
struct EscrowAnswer {
    #[serde(default)]
    needed: Option<Vec<String>>,
    /// Revealed keys the server wants replaced (IP-1160): see [`rotate_one`].
    #[serde(default)]
    rotate: Vec<String>,
}

/// The request with a password for exactly the IDs in `needed`, and none for the rest. With `needed` empty it is the
/// first request: IDs only.
fn request_body<'a>(serial_number: &'a str, keys: &'a VolumeKeys, needed: &[String]) -> EscrowRequest<'a> {
    EscrowRequest {
        serial_number,
        mount_point: &keys.mount_point,
        protectors: keys
            .protectors
            .iter()
            .map(|p| WireProtector {
                id: &p.id,
                recovery_password: needed.iter().any(|n| n.eq_ignore_ascii_case(&p.id)).then_some(p.recovery_password.as_str()),
            })
            .collect(),
    }
}

/// One POST, answered with what the server still needs and what it wants rotated. Logs nothing: the caller says what
/// failed, never with a body.
fn send(client: &reqwest::blocking::Client, config: &Config, body: &EscrowRequest<'_>) -> Result<EscrowAnswer> {
    let response = client.post(config.bitlocker_keys_url()).json(body).send().context("the request could not be sent")?;
    if !response.status().is_success() {
        anyhow::bail!("the server refused it (HTTP {})", response.status());
    }
    response.json::<EscrowAnswer>().context("the server's answer could not be read")
}

/// The exchange, run after each check-in when `disk_encryption` is `on` or `suspended` (an `off` volume has no
/// protectors, and an `unknown` one could not be read a moment ago). Best-effort: every failure is logged and
/// swallowed, and an older server's 404 costs one request an hour.
pub fn escrow(client: &reqwest::blocking::Client, config: &Config, serial_number: &str, disk_encryption: &str) {
    if !matches!(disk_encryption, "on" | "suspended") {
        return;
    }
    let Some(keys) = read() else { return };
    if keys.protectors.is_empty() {
        // Automatic device encryption with only a TPM protector looks like this, as does a read that failed part-way.
        logging::info("BitLocker is on but the system volume has no recovery password to escrow");
        return;
    }
    let first = match send(client, config, &request_body(serial_number, &keys, &[])) {
        Ok(answer) => answer,
        Err(err) => {
            logging::warn(&format!("could not tell the server which BitLocker recovery keys this PC has: {err:#}"));
            return;
        }
    };
    let needed = only_listed(first.needed.unwrap_or_default(), &keys);
    let rotate = if needed.is_empty() {
        first.rotate
    } else {
        match send(client, config, &request_body(serial_number, &keys, &needed)) {
            Ok(answer) => {
                logging::info(&format!("escrowed {} BitLocker recovery key(s) with the server", needed.len()));
                answer.rotate
            }
            Err(err) => {
                logging::warn(&format!("could not escrow the BitLocker recovery keys: {err:#}"));
                return;
            }
        }
    };

    // A revealed key is a used key (IP-1160): replace each one the server names, new password first.
    let rotate = only_listed(rotate, &keys);
    if rotate.is_empty() {
        return;
    }
    let rotator = crate::bitlocker::system::Rotator { client, config, serial_number };
    let before: Vec<String> = keys.protectors.iter().map(|p| p.id.clone()).collect();
    let rotated = rotate_all(&rotate, before, &rotator);
    if rotated > 0 {
        logging::info(&format!("rotated {rotated} revealed BitLocker recovery key(s)"));
        // Tell the server now, IDs only, so the old key is superseded at once rather than at the next check-in.
        if let Err(err) = escrow_status(client, config, serial_number) {
            logging::warn(&format!("could not tell the server the rotated keys are gone: {err:#}"));
        }
    }
}

/// Each key in `rotate`, in turn, each starting from what the one before left, so a replacement just confirmed is reused
/// rather than added to. Stops at the first failure: both of that key's passwords stay, the list the next would start from
/// is no longer what the volume has, and whatever failed (usually the escrow) would fail again, adding a password each
/// time. The server keeps asking at every check-in. How many were rotated.
pub(crate) fn rotate_all(rotate: &[String], mut before: Vec<String>, pc: &dyn Rotator) -> usize {
    let mut rotated = 0;
    for old in rotate {
        match rotate_one(old, rotate, &before, pc) {
            Ok(after) => {
                before = after;
                rotated += 1;
            }
            Err(why) => {
                logging::warn(&format!("could not rotate a revealed BitLocker recovery key; both passwords are kept: {why}"));
                break;
            }
        }
    }
    rotated
}

/// The PC, for [`rotate_one`]: behind a trait so the order can be tested with a fake that refuses the escrow.
pub(crate) trait Rotator {
    /// Adds a numerical-password protector and returns its ID.
    fn add_numerical_password(&self) -> Result<String, String>;
    /// [`escrow_and_confirm`]: what the volume has, and what the server still needs, after the exchange.
    fn escrow_and_confirm(&self) -> Result<EscrowStatus, String>;
    fn delete_protector(&self, id: &str) -> Result<(), String>;
}

/// Replaces one revealed key (IP-1160), **adding before deleting and deleting only once the server has confirmed it holds
/// the replacement**:
/// 1. a replacement: a numerical password the server has not asked to rotate. One already on the volume (a spare left by
///    an attempt whose escrow failed) is used rather than adding another each hour; otherwise one is added;
/// 2. escrowed, and confirmed by a fresh question ([`escrow_and_confirm`]);
/// 3. `DeleteKeyProtector` on the old one.
///
/// Never deleted first, never deleted while the replacement's escrow is unconfirmed, so the volume is never left without
/// a numerical password the server holds. On any failure both stay, and the server asks again at the next check-in. On
/// success, the volume's numerical passwords as they now are.
pub(crate) fn rotate_one(old: &str, rotate: &[String], before: &[String], pc: &dyn Rotator) -> Result<Vec<String>, String> {
    let same = |a: &str, b: &str| a.eq_ignore_ascii_case(b);
    if !before.iter().any(|id| same(id, old)) {
        return Err("the volume does not have that key".into());
    }
    let is_spare = |id: &str| !rotate.iter().any(|r| same(r, id));

    // 1. The replacement.
    let added = if before.iter().any(|id| is_spare(id)) {
        None
    } else {
        let id = pc.add_numerical_password().map_err(|err| format!("could not add a new recovery password: {err}"))?;
        if !is_protector_id(&id) {
            return Err("Windows did not say which protector it added".into());
        }
        Some(id)
    };

    // 2. Escrowed and confirmed.
    let status = pc.escrow_and_confirm().map_err(|err| format!("could not escrow the new recovery password: {err}"))?;
    let held = |id: &str| status.protectors.iter().any(|p| same(p, id)) && !status.needed.iter().any(|n| same(n, id));
    let confirmed = match &added {
        Some(id) => held(id),
        None => status.protectors.iter().any(|id| is_spare(id) && held(id)),
    };
    if !confirmed {
        return Err("the server has not confirmed it holds the new recovery password".into());
    }
    let remaining: Vec<String> = status.protectors.iter().filter(|id| !same(id, old)).cloned().collect();
    if remaining.len() == status.protectors.len() {
        return Ok(remaining);
    }

    // 3. Only now the old one.
    pc.delete_protector(old).map_err(|err| format!("could not delete the revealed recovery password: {err}"))?;
    Ok(remaining)
}

/// What the server holds of the system volume's recovery passwords: how many numerical-password protectors the volume
/// has, and which of them the server still lists as `needed`. The first half of the exchange alone, IDs only, so asking
/// sends no secret. Read by the `bitlocker` baseline item's audit (IP-1159).
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct EscrowStatus {
    pub protectors: Vec<String>,
    pub needed: Vec<String>,
}

pub fn escrow_status(client: &reqwest::blocking::Client, config: &Config, serial_number: &str) -> Result<EscrowStatus> {
    let keys = read().context("the system volume's recovery passwords could not be read")?;
    status_with(serial_number, &keys, &|body| send(client, config, body))
}

fn status_with(serial_number: &str, keys: &VolumeKeys, send: &dyn Fn(&EscrowRequest<'_>) -> Result<EscrowAnswer>) -> Result<EscrowStatus> {
    let protectors: Vec<String> = keys.protectors.iter().map(|p| p.id.clone()).collect();
    if protectors.is_empty() {
        return Ok(EscrowStatus { protectors, needed: Vec::new() });
    }
    let needed = send(&request_body(serial_number, keys, &[]))?
        .needed
        .context("the server's answer did not say which recovery keys it still needs")?;
    let needed = only_listed(needed, keys);
    Ok(EscrowStatus { protectors, needed })
}

/// Escrows the system volume's recovery passwords and asks again, IDs only, to see that the server now holds them:
/// the IDs the volume has and the server still lists as `needed` after the exchange. Empty means every one is held.
/// The `bitlocker` item encrypts only after this answers with nothing outstanding, and IP-1160's rotation deletes an
/// old protector only after it does, so **a key the server has not confirmed it holds is never relied on**.
pub fn escrow_and_confirm(client: &reqwest::blocking::Client, config: &Config, serial_number: &str) -> Result<EscrowStatus> {
    let keys = read().context("the system volume's recovery passwords could not be read")?;
    confirm_with(serial_number, &keys, &|body| send(client, config, body))
}

fn confirm_with(serial_number: &str, keys: &VolumeKeys, send: &dyn Fn(&EscrowRequest<'_>) -> Result<EscrowAnswer>) -> Result<EscrowStatus> {
    let first = status_with(serial_number, keys, send)?;
    if first.needed.is_empty() {
        return Ok(first);
    }
    send(&request_body(serial_number, keys, &first.needed))?;
    // The answer to the request that carried the passwords is not taken as proof: only a fresh question is.
    status_with(serial_number, keys, send)
}

/// `needed`, less any ID this volume does not have, so an odd answer can neither send a password for something else nor
/// count as outstanding forever.
fn only_listed(needed: Vec<String>, keys: &VolumeKeys) -> Vec<String> {
    needed.into_iter().filter(|id| keys.protectors.iter().any(|p| p.id.eq_ignore_ascii_case(id))).collect()
}

#[cfg(test)]
mod tests {
    use super::*;

    /// IP-1186: the password read runs from `bitlocker-keys.ps1`, and the command carries only that path.
    #[test]
    fn read_runs_the_pass_from_its_own_file_never_inline() {
        crate::os_update::assert_runs_from_its_own_file(&config::bitlocker_keys_script_path(), "bitlocker-keys.ps1", KEYS_SCRIPT);
        let source = include_str!("bitlocker_keys.rs").replace("\r\n", "\n");
        let body = crate::os_update::function_body(&source, "\npub fn read() -> Option<VolumeKeys> {");
        assert!(body.contains("run_powershell_file_within(&config::bitlocker_keys_script_path(), KEYS_SCRIPT, KEYS_BUDGET)"), "{body}");
        assert!(!source.contains(concat!("run_powershell", "_within(")) && !source.contains(concat!("run_powershell", "(")), "inline runner");
    }

    // Made up: real IDs and passwords never go in this public repository.
    const ID_A: &str = "{11111111-2222-3333-4444-555555555555}";
    const ID_B: &str = "{AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE}";
    const PW_A: &str = "111111-222222-333333-444444-555555-666666-777777-888888";
    const PW_B: &str = "000011-000022-000033-000044-000055-000066-000077-000088";

    fn keys() -> VolumeKeys {
        parse(&format!("MOUNT=C:\r\nPROTECTOR={ID_A} {PW_A}\r\nPROTECTOR={ID_B} {PW_B}\r\n")).unwrap()
    }

    #[test]
    fn the_scripts_output_is_read_as_a_mount_point_and_protectors() {
        let keys = keys();
        assert_eq!(keys.mount_point, "C:");
        assert_eq!(keys.protectors.iter().map(|p| p.id.as_str()).collect::<Vec<_>>(), [ID_A, ID_B]);
        assert_eq!(keys.protectors[0].recovery_password, PW_A);
    }

    #[test]
    fn a_volume_with_no_recovery_password_is_an_empty_list_and_no_volume_is_none() {
        assert!(parse("MOUNT=C:\r\n").unwrap().protectors.is_empty());
        assert!(parse("").is_none());
        assert!(parse("MOUNT=\r\n").is_none());
        assert!(parse("MOUNT=C:\\\r\n").is_none());
    }

    #[test]
    fn a_line_that_is_not_the_shape_bitlocker_writes_is_dropped_and_a_repeat_is_kept_once() {
        let keys = parse(&format!(
            "MOUNT=C:\r\nPROTECTOR={ID_A} 12345\r\nPROTECTOR=not-a-guid {PW_A}\r\nPROTECTOR={ID_B}\r\nPROTECTOR={ID_B} {PW_B}\r\nPROTECTOR={ID_B} {PW_B}\r\n"
        ))
        .unwrap();
        assert_eq!(keys.protectors.iter().map(|p| p.id.as_str()).collect::<Vec<_>>(), [ID_B]);
    }

    #[test]
    fn the_password_check_wants_exactly_eight_groups_of_six_digits() {
        assert!(is_recovery_password(PW_A));
        for bad in [
            "",
            "111111-222222-333333-444444-555555-666666-777777",
            "111111-222222-333333-444444-555555-666666-777777-888888-999999",
            "11111-222222-333333-444444-555555-666666-777777-888888",
            "1111111-222222-333333-444444-555555-666666-777777-88888",
            "11111a-222222-333333-444444-555555-666666-777777-888888",
            "111111 222222 333333 444444 555555 666666 777777 888888",
            "111111-222222-333333-444444-555555-666666-777777-888888\n",
            "１１１１１１-222222-333333-444444-555555-666666-777777-888888",
        ] {
            assert!(!is_recovery_password(bad), "{bad:?}");
        }
    }

    #[test]
    fn the_id_check_wants_a_guid_in_braces() {
        assert!(is_protector_id(ID_A));
        assert!(is_protector_id(&ID_B.to_lowercase()));
        for bad in ["", "11111111-2222-3333-4444-555555555555", "{11111111-2222-3333-4444-55555555555}", "{11111111-2222-3333-4444-55555555555G}", "{11111111222233334444555555555555}"] {
            assert!(!is_protector_id(bad), "{bad:?}");
        }
    }

    #[test]
    fn debug_never_prints_a_recovery_password() {
        let keys = keys();
        let printed = format!("{keys:?} {:?} {:#?}", keys.protectors[0], keys.protectors);
        assert!(printed.contains(ID_A));
        assert!(printed.contains("[redacted]"));
        for password in [PW_A, PW_B, "333333", "000033"] {
            assert!(!printed.contains(password), "{printed}");
        }
    }

    #[test]
    fn the_first_request_carries_ids_only() {
        let keys = keys();
        let json = serde_json::to_value(request_body("SERIAL-1", &keys, &[])).unwrap();
        assert_eq!(
            json,
            serde_json::json!({ "serialNumber": "SERIAL-1", "mountPoint": "C:", "protectors": [{ "id": ID_A }, { "id": ID_B }] })
        );
    }

    #[test]
    fn the_second_request_carries_a_password_for_the_needed_ids_alone() {
        let keys = keys();
        let json = serde_json::to_value(request_body("SERIAL-1", &keys, &[ID_B.to_lowercase()])).unwrap();
        assert_eq!(
            json,
            serde_json::json!({
                "serialNumber": "SERIAL-1",
                "mountPoint": "C:",
                "protectors": [{ "id": ID_A }, { "id": ID_B, "recoveryPassword": PW_B }]
            })
        );
        assert!(!json.to_string().contains(PW_A));
    }

    #[test]
    fn an_answer_with_no_needed_list_needs_nothing() {
        assert!(serde_json::from_str::<EscrowAnswer>("{}").unwrap().needed.is_none());
        assert!(serde_json::from_str::<EscrowAnswer>("{}").unwrap().rotate.is_empty(), "an older server rotates nothing");
        assert_eq!(serde_json::from_str::<EscrowAnswer>(&format!(r#"{{"needed":[],"rotate":["{ID_A}"]}}"#)).unwrap().rotate, [ID_A]);
        assert_eq!(serde_json::from_str::<EscrowAnswer>(&format!(r#"{{"needed":["{ID_A}"]}}"#)).unwrap().needed.unwrap(), [ID_A]);
    }

    /// A fake server for `confirm_with`: what it holds, and whether it keeps what it is sent.
    struct FakeServer {
        held: std::cell::RefCell<Vec<String>>,
        keeps: bool,
        requests: std::cell::RefCell<Vec<serde_json::Value>>,
    }

    impl FakeServer {
        fn new(held: &[&str], keeps: bool) -> Self {
            FakeServer { held: std::cell::RefCell::new(held.iter().map(|s| s.to_string()).collect()), keeps, requests: Default::default() }
        }

        fn answer(&self, body: &EscrowRequest<'_>) -> Result<EscrowAnswer> {
            let json = serde_json::to_value(body).unwrap();
            self.requests.borrow_mut().push(json);
            let mut needed = Vec::new();
            for p in &body.protectors {
                let held = self.held.borrow().iter().any(|h| h.eq_ignore_ascii_case(p.id));
                match (held, p.recovery_password) {
                    (true, _) => {}
                    (false, Some(_)) if self.keeps => self.held.borrow_mut().push(p.id.to_string()),
                    (false, _) => needed.push(p.id.to_string()),
                }
            }
            Ok(EscrowAnswer { needed: Some(needed), rotate: Vec::new() })
        }
    }

    #[test]
    fn a_key_the_server_already_holds_is_confirmed_without_sending_a_password() {
        let server = FakeServer::new(&[ID_A, ID_B], true);
        let status = confirm_with("SERIAL-1", &keys(), &|b| server.answer(b)).unwrap();
        assert!(status.needed.is_empty());
        assert_eq!(server.requests.borrow().len(), 1);
        assert!(!server.requests.borrow()[0].to_string().contains("recoveryPassword"));
    }

    #[test]
    fn a_new_key_is_sent_and_then_asked_about_again() {
        let server = FakeServer::new(&[ID_A], true);
        let status = confirm_with("SERIAL-1", &keys(), &|b| server.answer(b)).unwrap();
        assert!(status.needed.is_empty());
        let requests = server.requests.borrow();
        assert_eq!(requests.len(), 3, "ask, send, ask again");
        assert!(requests[1].to_string().contains(PW_B) && !requests[1].to_string().contains(PW_A));
        assert!(!requests[2].to_string().contains("recoveryPassword"));
    }

    #[test]
    fn a_server_that_does_not_keep_the_key_leaves_it_outstanding() {
        let server = FakeServer::new(&[ID_A], false);
        let status = confirm_with("SERIAL-1", &keys(), &|b| server.answer(b)).unwrap();
        assert_eq!(status.needed, [ID_B]);
    }

    #[test]
    fn a_needed_id_this_volume_does_not_have_is_ignored() {
        let status = status_with("SERIAL-1", &keys(), &|_| {
            Ok(EscrowAnswer { needed: Some(vec!["{99999999-9999-9999-9999-999999999999}".to_string()]), rotate: Vec::new() })
        })
        .unwrap();
        assert!(status.needed.is_empty());
        assert_eq!(status.protectors, [ID_A, ID_B]);
    }

    #[test]
    fn an_answer_without_needed_is_never_a_confirmation() {
        // A 200 whose body says nothing about what the server still needs (a proxy's page, an older or broken server).
        assert!(status_with("SERIAL-1", &keys(), &|_| Ok(EscrowAnswer::default())).is_err());
        assert!(confirm_with("SERIAL-1", &keys(), &|_| Ok(EscrowAnswer::default())).is_err());
    }

    #[test]
    fn a_server_that_cannot_be_reached_is_an_error_not_a_confirmation() {
        assert!(confirm_with("SERIAL-1", &keys(), &|_| anyhow::bail!("connection refused")).is_err());
    }

    /// A fake PC for `rotate_one`: what the volume has, what the server holds, and every call in order.
    struct FakePc {
        volume: std::cell::RefCell<Vec<String>>,
        held: std::cell::RefCell<Vec<String>>,
        server_keeps: bool,
        fail: Option<String>,
        calls: std::cell::RefCell<Vec<String>>,
    }

    const ID_NEW: &str = "{CCCCCCCC-DDDD-EEEE-FFFF-000000000000}";

    impl FakePc {
        fn new(volume: &[&str], held: &[&str]) -> Self {
            FakePc {
                volume: std::cell::RefCell::new(volume.iter().map(|s| s.to_string()).collect()),
                held: std::cell::RefCell::new(held.iter().map(|s| s.to_string()).collect()),
                server_keeps: true,
                fail: None,
                calls: Default::default(),
            }
        }
        fn call(&self, name: &str) -> Result<(), String> {
            self.calls.borrow_mut().push(name.to_string());
            if self.fail.as_deref() == Some(name) {
                return Err("refused".into());
            }
            Ok(())
        }
        fn calls(&self) -> Vec<String> {
            self.calls.borrow().clone()
        }
    }

    impl Rotator for FakePc {
        fn add_numerical_password(&self) -> Result<String, String> {
            self.call("add")?;
            self.volume.borrow_mut().push(ID_NEW.to_string());
            Ok(ID_NEW.to_string())
        }
        fn escrow_and_confirm(&self) -> Result<EscrowStatus, String> {
            self.call("escrow")?;
            let protectors = self.volume.borrow().clone();
            if self.server_keeps {
                self.held.borrow_mut().extend(protectors.iter().cloned());
            }
            let needed = protectors.iter().filter(|p| !self.held.borrow().contains(p)).cloned().collect();
            Ok(EscrowStatus { protectors, needed })
        }
        fn delete_protector(&self, id: &str) -> Result<(), String> {
            self.call(&format!("delete {id}"))?;
            self.volume.borrow_mut().retain(|p| p != id);
            Ok(())
        }
    }

    fn rotate(pc: &FakePc, old: &str) -> Result<Vec<String>, String> {
        let before = pc.volume.borrow().clone();
        rotate_one(old, &[old.to_string()], &before, pc)
    }

    #[test]
    fn a_revealed_key_is_replaced_in_order_add_escrow_delete() {
        let pc = FakePc::new(&[ID_A], &[ID_A]);
        rotate(&pc, ID_A).unwrap();
        assert_eq!(pc.calls(), ["add", "escrow", &format!("delete {ID_A}")]);
        assert_eq!(*pc.volume.borrow(), [ID_NEW]);
    }

    #[test]
    fn nothing_is_deleted_when_the_server_refuses_the_escrow() {
        let pc = FakePc { server_keeps: false, ..FakePc::new(&[ID_A], &[ID_A]) };
        assert!(rotate(&pc, ID_A).unwrap_err().contains("not confirmed"));
        assert_eq!(pc.calls(), ["add", "escrow"]);
        assert_eq!(*pc.volume.borrow(), [ID_A, ID_NEW], "both passwords stay");
    }

    #[test]
    fn nothing_is_deleted_when_adding_or_escrowing_fails() {
        for step in ["add", "escrow"] {
            let pc = FakePc { fail: Some(step.to_string()), ..FakePc::new(&[ID_A], &[ID_A]) };
            assert!(rotate(&pc, ID_A).is_err(), "{step}");
            assert!(!pc.calls().iter().any(|c| c.starts_with("delete")), "{step}: {:?}", pc.calls());
            assert!(pc.volume.borrow().contains(&ID_A.to_string()));
        }
    }

    #[test]
    fn a_failed_delete_leaves_both_and_is_an_error() {
        let pc = FakePc { fail: Some(format!("delete {ID_A}")), ..FakePc::new(&[ID_A], &[ID_A]) };
        assert!(rotate(&pc, ID_A).is_err());
        assert_eq!(*pc.volume.borrow(), [ID_A, ID_NEW]);
    }

    #[test]
    fn a_spare_left_by_an_earlier_attempt_is_used_rather_than_adding_another() {
        // Last hour's attempt added ID_B and its escrow failed; this time the server takes it.
        let pc = FakePc::new(&[ID_A, ID_B], &[ID_A]);
        rotate(&pc, ID_A).unwrap();
        assert_eq!(pc.calls(), ["escrow", &format!("delete {ID_A}")]);
        assert_eq!(*pc.volume.borrow(), [ID_B]);
    }

    #[test]
    fn a_spare_whose_escrow_the_server_refuses_is_not_a_replacement() {
        // Last hour's attempt added ID_B and its escrow failed; the server still refuses it.
        let pc = FakePc { server_keeps: false, ..FakePc::new(&[ID_A, ID_B], &[ID_A]) };
        assert!(rotate(&pc, ID_A).unwrap_err().contains("not confirmed"));
        assert_eq!(pc.calls(), ["escrow"], "no second password added, and nothing deleted");
        assert_eq!(*pc.volume.borrow(), [ID_A, ID_B]);
    }

    #[test]
    fn the_first_failed_rotation_stops_the_rest() {
        let pc = FakePc { server_keeps: false, ..FakePc::new(&[ID_A, ID_B], &[ID_A, ID_B]) };
        let both = [ID_A.to_string(), ID_B.to_string()];
        let before = pc.volume.borrow().clone();
        assert_eq!(rotate_all(&both, before, &pc), 0);
        assert_eq!(pc.calls(), ["add", "escrow"], "one password added for A, none for B, nothing deleted");
    }

    #[test]
    fn two_revealed_keys_are_never_each_others_replacement() {
        let pc = FakePc::new(&[ID_A, ID_B], &[ID_A, ID_B]);
        let both = [ID_A.to_string(), ID_B.to_string()];
        let before = pc.volume.borrow().clone();
        let after = rotate_one(ID_A, &both, &before, &pc).unwrap();
        assert_eq!(pc.calls(), ["add", "escrow", &format!("delete {ID_A}")]);
        assert_eq!(after, [ID_B, ID_NEW]);
        // The second starts from what the first left, so the new password is reused rather than another added.
        rotate_one(ID_B, &both, &after, &pc).unwrap();
        assert_eq!(pc.calls(), ["add", "escrow", &format!("delete {ID_A}"), "escrow", &format!("delete {ID_B}")]);
        assert_eq!(*pc.volume.borrow(), [ID_NEW], "the new one replaced both, and was confirmed before either went");
    }

    #[test]
    fn a_key_the_volume_does_not_have_is_left_alone() {
        let pc = FakePc::new(&[ID_B], &[ID_B]);
        assert!(rotate_one(ID_A, &[ID_A.to_string()], &[ID_B.to_string()], &pc).is_err());
        assert!(pc.calls().is_empty());
    }
}
