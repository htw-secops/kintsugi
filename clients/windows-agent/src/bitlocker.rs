//! A `bitlocker` baseline item (IP-1159): is the system volume encrypted, and is its recovery key escrowed? In
//! `enforce` mode it does one of two things, each only when every guard holds: it turns BitLocker on for a volume that
//! is off, or it resumes protection that has been suspended with no restart count for longer than the item allows.
//! The server's half is `BaselineItemRules.KindBitLocker`; the escrow it relies on is `bitlocker_keys` (IP-1158), and
//! "Disk encryption" in clients/CLAUDE.md covers all three.
//!
//! **Why it exists.** NinjaOne turned BitLocker on through a provisioning package and escrowed the key itself. With
//! Ninja going (IP-1157), a PC that is off stays off, and a PC whose protection a technician suspended by hand stays
//! suspended, with its key in the clear on the disk, until somebody notices.
//!
//! **Turning it on, in this order and no other** (`turn_on`):
//! 1. a numerical-password protector, unless the volume already has one (a spare left by an earlier attempt is reused,
//!    not added to);
//! 2. escrowed through `/api/bitlocker-keys` and **confirmed**: a fresh IDs-only question must come back with nothing
//!    `needed` (`bitlocker_keys::escrow_and_confirm`). **A disk whose key the server has not confirmed it holds is never
//!    encrypted**, since a recovery screen on it could not be unlocked;
//! 3. the TPM protector (one already there is fine);
//! 4. `Encrypt`, used space only, with the item's method.
//!
//! Any failure stops there and is reported; nothing is undone, because a spare protector on a decrypted volume protects
//! nothing and harms nothing, and nothing is tried again until the next check-in. Guards, all of them first: a TPM present,
//! enabled, activated and ready (`Win32_Tpm`); the system volume is the OS volume and fully decrypted; no repair install,
//! feature upgrade, Windows update or HP BIOS flash running, staged or waiting for its restart (`servicing`); and the
//! server answering.
//!
//! **Resuming a suspension** (`resume_if_stale`) happens only when Windows says the suspension has no restart count left
//! (`GetSuspendCount` answers 0) on a fully encrypted volume, the agent first saw it so more than `suspendedDays` ago,
//! nothing is being serviced, and the server confirms it holds the volume's recovery key. **A suspension with a restart
//! count is never resumed**: that is Windows Update, a repair install (IP-1154) or HP's BIOS flasher doing its job, and
//! Windows resumes it by itself. `GetSuspendCount` (Windows 8 and later) answers `ERROR_NOT_SUPPORTED` on a volume that
//! is not suspended, and the HP test laptop (build 26300, 11 Dec 2026) printed a count of 0 beside it, so the return
//! value decides, never the count alone. An answer that is not a plain success with a count is "cannot tell", and
//! "cannot tell" never resumes. Microsoft does not document what a count of 0 means on a suspended volume; it is read
//! as `Suspend-BitLocker -RebootCount 0`, "until resumed", which nobody here has yet watched Windows report. A volume part-way through encrypting or decrypting is reported and
//! left alone.
//!
//! **What is read**, as SYSTEM: `Win32_EncryptableVolume` for `%SystemDrive%` (`VolumeType`, `GetProtectionStatus`,
//! `GetConversionStatus`, `GetSuspendCount`) and `Win32_Tpm`, through WMI's numbers, never `manage-bde`'s translated text.
//! Nothing here prints a recovery password or a protector ID: `bitlocker_keys` reads and sends those, and logs neither.

use crate::baseline::{ItemResult, COMPLIANT, DRIFTED, ERROR, MAX_DETAIL_CHARS, MAX_OBSERVED_CHARS};
use crate::bitlocker_keys::EscrowStatus;

/// `BaselineItemRules.KindBitLocker`.
pub(crate) const KIND: &str = "bitlocker";

/// `BaselineItemRules.BitLockerMinSuspendedDays` / `BitLockerMaxSuspendedDays`: an item outside this range is refused
/// here too.
const MIN_SUSPENDED_DAYS: u64 = 1;
const MAX_SUSPENDED_DAYS: u64 = 30;

/// `BaselineItemRules.BitLockerEncryptionMethods`, with the number `Win32_EncryptableVolume.Encrypt` takes for each
/// (6 is XTS_AES_128, Windows' own default since 10 1511; 7 is XTS_AES_256). A method the server adds is refused here
/// until this list has it too.
pub(crate) const METHODS: [(&str, u32); 2] = [("xts-aes-128", 6), ("xts-aes-256", 7)];

/// `Win32_EncryptableVolume.VolumeType` of the volume Windows runs from.
const OS_VOLUME: u32 = 0;

/// `GetConversionStatus`: fully decrypted, fully encrypted, and the four in-between states.
const FULLY_DECRYPTED: u32 = 0;
const FULLY_ENCRYPTED: u32 = 1;

const DAY_SECS: u64 = 24 * 60 * 60;

/// What a `bitlocker` item's data says. Mirrors `BaselineItemRules.ParseBitLockerData`.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) struct Settings {
    pub suspended_days: u64,
    pub method: &'static str,
    pub method_number: u32,
}

/// `suspendedDays=<1 to 30>;encryptionMethod=<xts-aes-128|xts-aes-256>`, exactly as `BaselineItemRules.BitLockerData`
/// writes it, or None.
pub(crate) fn parse_data(data: Option<&str>) -> Option<Settings> {
    let (days, method) = data?.strip_prefix("suspendedDays=")?.split_once(";encryptionMethod=")?;
    if days.is_empty() || days.len() > 2 || days.starts_with('0') || !days.bytes().all(|b| b.is_ascii_digit()) {
        return None;
    }
    let suspended_days: u64 = days.parse().ok()?;
    if !(MIN_SUSPENDED_DAYS..=MAX_SUSPENDED_DAYS).contains(&suspended_days) {
        return None;
    }
    let &(method, method_number) = METHODS.iter().find(|(name, _)| *name == method)?;
    Some(Settings { suspended_days, method, method_number })
}

/// What `GetSuspendCount` said.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum Suspend {
    /// `ERROR_NOT_SUPPORTED`: protection is not suspended (or this is not the OS volume).
    NotSuspended,
    /// Suspended, with this many restarts before Windows resumes protection itself. 0 is none left: it stays suspended
    /// until somebody resumes it.
    Restarts(u32),
    /// Any other answer, or none. Never a reason to act.
    Unknown,
}

/// `HRESULT_FROM_WIN32(ERROR_NOT_SUPPORTED)` as WMI returns it, unsigned.
const NOT_SUPPORTED: u32 = 0x8007_0032;

impl Suspend {
    pub(crate) fn from_answer(return_value: Option<u32>, count: Option<u32>) -> Suspend {
        match (return_value, count) {
            (Some(0), Some(count)) if count <= 15 => Suspend::Restarts(count),
            (Some(NOT_SUPPORTED), _) => Suspend::NotSuspended,
            _ => Suspend::Unknown,
        }
    }
}

/// The system volume, as read.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) struct Volume {
    pub volume_type: Option<u32>,
    pub protection: Option<u32>,
    pub conversion: Option<u32>,
    pub suspend: Suspend,
    /// How many TPM-based protectors the volume has (TPM, TPM and PIN, TPM and startup key, all three), or `None` when
    /// any of the four reads failed. A resume needs at least one: without one, protection comes back on the recovery
    /// password alone, which is the recovery screen at every boot.
    pub tpm_protectors: Option<u32>,
}

impl Volume {
    /// The check-in's word for it (`disk_encryption::word`).
    pub(crate) fn state(&self) -> &'static str {
        crate::disk_encryption::word(self.protection, self.conversion)
    }

    /// Fully encrypted, protection off, and Windows says no restart will resume it.
    fn suspended_indefinitely(&self) -> bool {
        self.protection == Some(0) && self.conversion == Some(FULLY_ENCRYPTED) && self.suspend == Suspend::Restarts(0)
    }
}

/// `Win32_Tpm`, as read. Absent is `present: false`.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
pub(crate) struct Tpm {
    pub present: bool,
    pub enabled: bool,
    pub activated: bool,
    pub ready: bool,
}

impl Tpm {
    /// Why BitLocker cannot be turned on with this TPM, or None when it can.
    fn unusable(&self) -> Option<&'static str> {
        if !self.present {
            Some("this PC has no TPM")
        } else if !self.enabled {
            Some("the TPM is not enabled")
        } else if !self.activated {
            Some("the TPM is not activated")
        } else if !self.ready {
            Some("the TPM is not ready")
        } else {
            None
        }
    }
}

/// The PC and the server, behind a trait so the decisions and their order can be tested without either.
pub(crate) trait BitLockerSystem {
    fn volume(&self) -> Result<Volume, String>;
    fn tpm(&self) -> Result<Tpm, String>;
    /// Why Windows is being serviced in a way BitLocker must not be changed under, if it is.
    fn servicing(&self) -> Option<String>;
    /// The volume's numerical passwords and which of them the server still needs. IDs only.
    fn escrow_status(&self) -> Result<EscrowStatus, String>;
    /// Escrows the volume's numerical passwords and asks again: what is still needed afterwards.
    fn escrow_and_confirm(&self) -> Result<EscrowStatus, String>;
    fn add_numerical_password(&self) -> Result<(), String>;
    fn add_tpm_protector(&self) -> Result<(), String>;
    fn encrypt(&self, method_number: u32) -> Result<(), String>;
    fn resume(&self) -> Result<(), String>;
    fn now(&self) -> u64;
    /// When an indefinite suspension was first seen, if one was.
    fn suspension_first_seen(&self) -> Option<u64>;
    fn record_suspension(&self, first_seen: Option<u64>);
    /// Whether the server answered in this check-in, or why it is taken not to have. The turn-on guard: on a PC with no
    /// recovery password yet, the escrow status asks the server nothing, so it cannot be the check.
    fn server_answered(&self) -> Result<(), String>;
    /// Whether this item may act in this check-in. A host can be served several baselines, each with a `bitlocker` item:
    /// only the first one in enforce acts, so a failed turn-on is not tried again within the check-in and two encryption
    /// methods never race. The rest are judged as audit.
    fn claim_enforce(&self) -> bool {
        true
    }
}

/// What one `bitlocker` item is on this PC, after turning BitLocker on or resuming an old suspension if `enforce` and
/// every guard holds.
pub(crate) fn judge(key: &str, data: Option<&str>, enforce: bool, system: &dyn BitLockerSystem) -> ItemResult {
    let Some(settings) = parse_data(data) else {
        return result(
            key,
            ERROR,
            None,
            format!(
                "this agent reads a bitlocker item's data as suspendedDays=<{MIN_SUSPENDED_DAYS} to {MAX_SUSPENDED_DAYS}>;encryptionMethod=<{}>",
                METHODS.iter().map(|(name, _)| *name).collect::<Vec<_>>().join(" or ")
            ),
            false,
        );
    };
    let volume = match system.volume() {
        Ok(volume) => volume,
        Err(err) => return result(key, ERROR, None, format!("could not read BitLocker's state: {err}"), false),
    };
    let first_seen = track_suspension(&volume, system);

    match volume.state() {
        "on" => on(key, system),
        "off" if !enforce => result(key, DRIFTED, Some("off".into()), "BitLocker is off on the system volume".into(), false),
        "off" => turn_on(key, &volume, &settings, system),
        "suspended" => suspended(key, &volume, &settings, first_seen, enforce, system),
        // A Windows with no BitLocker provider reads like this too. An error, never not-applicable: that disk is still
        // unencrypted, and nothing here can tell it from a read that failed.
        _ => result(key, ERROR, None, "could not tell whether BitLocker is on: Windows did not say".into(), false),
    }
}

/// Keeps the date an indefinite suspension was first seen, and forgets it once the volume is anything else. A date
/// later than now was written while the clock was ahead and counts as now, so it can never make a resume come early.
fn track_suspension(volume: &Volume, system: &dyn BitLockerSystem) -> Option<u64> {
    let recorded = system.suspension_first_seen();
    if !volume.suspended_indefinitely() {
        if recorded.is_some() {
            system.record_suspension(None);
        }
        return None;
    }
    let now = system.now();
    match recorded {
        Some(seen) if seen <= now => Some(seen),
        _ => {
            system.record_suspension(Some(now));
            Some(now)
        }
    }
}

fn on(key: &str, system: &dyn BitLockerSystem) -> ItemResult {
    match system.escrow_status() {
        Ok(status) if status.protectors.is_empty() => result(
            key,
            DRIFTED,
            Some("on; no recovery password".into()),
            "BitLocker is on, but the system volume has no recovery password, so its recovery screen could not be unlocked from Kintsugi".into(),
            false,
        ),
        Ok(status) if status.needed.is_empty() => {
            result(key, COMPLIANT, Some("on; key escrowed".into()), "BitLocker is on and the server holds the recovery key".into(), false)
        }
        Ok(status) => result(
            key,
            DRIFTED,
            Some("on; key not escrowed".into()),
            format!("BitLocker is on, but the server does not hold {} of the volume's recovery password(s) yet", status.needed.len()),
            false,
        ),
        Err(err) => result(key, ERROR, Some("on".into()), format!("BitLocker is on; could not ask the server whether it holds the key: {err}"), false),
    }
}

/// The guards, then the four steps, each only after the one before it succeeded.
fn turn_on(key: &str, volume: &Volume, settings: &Settings, system: &dyn BitLockerSystem) -> ItemResult {
    let held = |tag: &str, why: String| {
        result(key, DRIFTED, Some(format!("off; not turned on: {tag}")), format!("BitLocker is off; not turned on: {why}"), false)
    };

    if volume.volume_type != Some(OS_VOLUME) {
        return held("not the OS volume", "Windows does not report the system drive as the OS volume".into());
    }
    if volume.conversion != Some(FULLY_DECRYPTED) {
        return held("not fully decrypted", "the volume is not fully decrypted".into());
    }
    match system.tpm() {
        Ok(tpm) => {
            if let Some(why) = tpm.unusable() {
                return held("no usable TPM", why.into());
            }
        }
        Err(err) => return held("no usable TPM", format!("could not read the TPM: {err}")),
    }
    if let Some(why) = system.servicing() {
        return held("Windows is being serviced", why);
    }
    // The server answering is a guard of its own: nothing is added to a PC whose key could not be escrowed now.
    if let Err(why) = system.server_answered() {
        return held("server unreachable", why);
    }
    let before = match system.escrow_status() {
        Ok(status) => status,
        Err(err) => return held("recovery key unchecked", format!("could not check the volume's recovery passwords with the server: {err}")),
    };

    // From here on something may have changed on the PC, so every outcome is reported.
    let stopped = |step: &str, why: String| {
        result(key, ERROR, Some("off".into()), format!("BitLocker is off; turning it on stopped at {step}: {why}. Nothing was encrypted"), true)
    };

    // 1. A recovery password, unless there is one already (a spare from an earlier attempt is reused).
    if before.protectors.is_empty() {
        if let Err(err) = system.add_numerical_password() {
            return stopped("adding a recovery password", err);
        }
    }
    // 2. Escrowed, and confirmed by a fresh question.
    match system.escrow_and_confirm() {
        Ok(status) if status.protectors.is_empty() => {
            return stopped("escrowing the recovery password", "no recovery password could be read back from the volume".into())
        }
        Ok(status) if !status.needed.is_empty() => {
            return stopped("escrowing the recovery password", "the server has not confirmed it holds the recovery key".into())
        }
        Ok(_) => {}
        Err(err) => return stopped("escrowing the recovery password", err),
    }
    // 3. The TPM protector.
    if let Err(err) = system.add_tpm_protector() {
        return stopped("adding the TPM protector", err);
    }
    // 4. Encrypt.
    if let Err(err) = system.encrypt(settings.method_number) {
        return stopped("starting encryption", err);
    }

    crate::logging::info(&format!("bitlocker: turned BitLocker on for the system volume ({}, used space only)", settings.method));
    let observed = system.volume().map(|v| progress(&v)).unwrap_or_else(|_| "encrypting".into());
    result(
        key,
        DRIFTED,
        Some(observed),
        format!(
            "turned BitLocker on: recovery key escrowed and confirmed by the server, TPM protector added, encrypting used space with {}",
            settings.method.to_ascii_uppercase()
        ),
        true,
    )
}

fn suspended(key: &str, volume: &Volume, settings: &Settings, first_seen: Option<u64>, enforce: bool, system: &dyn BitLockerSystem) -> ItemResult {
    match volume.conversion {
        Some(2) | Some(4) => {
            return result(key, DRIFTED, Some(progress(volume)), "BitLocker is encrypting the system volume; protection comes on when it finishes".into(), false)
        }
        Some(3) | Some(5) => {
            return result(key, DRIFTED, Some(progress(volume)), "BitLocker is decrypting the system volume; Kintsugi leaves that alone".into(), false)
        }
        _ => {}
    }

    match volume.suspend {
        Suspend::Restarts(0) => {}
        Suspend::Restarts(count) => {
            return result(
                key,
                DRIFTED,
                Some("suspended until a restart".into()),
                format!("protection is suspended for {count} more restart(s), as Windows Update or a BIOS update does; Windows resumes it, and Kintsugi never does"),
                false,
            )
        }
        Suspend::NotSuspended | Suspend::Unknown => {
            return result(
                key,
                DRIFTED,
                Some("protection off".into()),
                "protection is off and Windows gives no restart count for it, so it is left alone".into(),
                false,
            )
        }
    }

    // Indefinite: no restart will resume it.
    let since = first_seen.unwrap_or_else(|| system.now());
    let observed = Some(format!("suspended with no restart count since {}", date(since)));
    let due = since + settings.suspended_days * DAY_SECS;
    if !enforce {
        return result(key, DRIFTED, observed, "protection is suspended until somebody resumes it".into(), false);
    }
    if system.now() <= due {
        return result(
            key,
            DRIFTED,
            observed,
            format!("protection is suspended until somebody resumes it; Kintsugi resumes it after {} if it still is", date(due)),
            false,
        );
    }
    resume_if_stale(key, volume, settings, since, observed, system)
}

fn resume_if_stale(key: &str, volume: &Volume, settings: &Settings, since: u64, observed: Option<String>, system: &dyn BitLockerSystem) -> ItemResult {
    let held = |why: String| {
        result(
            key,
            DRIFTED,
            observed.clone(),
            format!("suspended with no restart count for more than {} day(s); not resumed: {why}", settings.suspended_days),
            false,
        )
    };
    if let Some(why) = system.servicing() {
        return held(why);
    }
    // EnableKeyProtectors needs only some protector, so a TPM that is gone, cleared or swapped, or a volume with no TPM
    // protector at all, would bring protection back on the recovery password alone: the recovery screen at every boot.
    match system.tpm() {
        Ok(tpm) => {
            if let Some(why) = tpm.unusable() {
                return held(why.into());
            }
        }
        Err(err) => return held(format!("could not read the TPM: {err}")),
    }
    match volume.tpm_protectors {
        Some(0) => return held("the volume has no TPM protector".into()),
        None => return held("could not read the volume's TPM protectors".into()),
        Some(_) => {}
    }
    // Protection back on is a recovery screen that may one day need this key, so the server must hold it first.
    match system.escrow_and_confirm() {
        Ok(status) if status.protectors.is_empty() => return held("the volume has no recovery password".into()),
        Ok(status) if !status.needed.is_empty() => return held("the server has not confirmed it holds the recovery key".into()),
        Ok(_) => {}
        Err(err) => return held(format!("the server could not confirm it holds the recovery key: {err}")),
    }
    if let Err(err) = system.resume() {
        return result(key, ERROR, observed, format!("could not resume BitLocker protection: {err}"), true);
    }
    match system.volume() {
        Ok(after) if after.state() == "on" => {
            system.record_suspension(None);
            crate::logging::info(&format!("bitlocker: resumed protection suspended with no restart count since {}", date(since)));
            result(
                key,
                COMPLIANT,
                Some("on; key escrowed".into()),
                format!(
                    "resumed by Kintsugi: protection had been suspended with no restart count since {}, more than {} day(s)",
                    date(since),
                    settings.suspended_days
                ),
                true,
            )
        }
        _ => result(key, ERROR, observed, "asked Windows to resume BitLocker protection, but it still reads as suspended".into(), true),
    }
}

/// Encrypting, decrypting or paused, without the percentage, so the observed value does not change every hour.
fn progress(volume: &Volume) -> String {
    match volume.conversion {
        Some(2) => "encrypting".into(),
        Some(3) => "decrypting".into(),
        Some(4) => "encryption paused".into(),
        Some(5) => "decryption paused".into(),
        _ => volume.state().into(),
    }
}

fn date(epoch: u64) -> String {
    match time::OffsetDateTime::from_unix_timestamp(epoch as i64) {
        Ok(t) => format!("{:04}-{:02}-{:02}", t.year(), u8::from(t.month()), t.day()),
        Err(_) => "an unknown date".into(),
    }
}

fn result(key: &str, state: &'static str, observed: Option<String>, detail: String, corrected: bool) -> ItemResult {
    ItemResult {
        key: key.to_owned(),
        state,
        observed: observed.map(|o| o.chars().take(MAX_OBSERVED_CHARS).collect()),
        detail: Some(detail.chars().take(MAX_DETAIL_CHARS).collect()),
        subject: None,
        corrected,
    }
}

/// When an indefinite suspension was first seen, in `bitlocker-suspension.json`.
#[derive(Debug, Clone, Copy, PartialEq, Eq, serde::Serialize, serde::Deserialize)]
#[serde(rename_all = "camelCase")]
pub(crate) struct SuspensionRecord {
    pub first_seen: u64,
}

/// The real PC and the real server.
#[cfg(windows)]
pub(crate) mod system {
    use std::time::Duration;

    use super::{BitLockerSystem, SuspensionRecord, Tpm, Volume};
    use crate::bitlocker_keys::{self, EscrowStatus};
    use crate::config::{self, Config};
    use crate::os_update::run_powershell_file_within;

    /// Reads the system volume. `SUSPEND=` carries `GetSuspendCount`'s return value and count, so `ERROR_NOT_SUPPORTED`
    /// (not suspended) can be told from a real count. `-ErrorAction SilentlyContinue` on that one call only: a Windows
    /// without it still reports the rest, and its silence reads as `Suspend::Unknown`.
    const VOLUME_SCRIPT: &str = r#"
$volume = Get-CimInstance -Namespace 'root\CIMV2\Security\MicrosoftVolumeEncryption' -ClassName Win32_EncryptableVolume -Filter "DriveLetter = '$env:SystemDrive'" -ErrorAction Stop | Select-Object -First 1
if (-not $volume) { exit 0 }
Write-Output ('VOLUMETYPE=' + $volume.VolumeType)
$protection = Invoke-CimMethod -InputObject $volume -MethodName GetProtectionStatus -ErrorAction Stop
$conversion = Invoke-CimMethod -InputObject $volume -MethodName GetConversionStatus -ErrorAction Stop
if ($protection.ReturnValue -eq 0) { Write-Output ('PROTECTION=' + $protection.ProtectionStatus) }
if ($conversion.ReturnValue -eq 0) { Write-Output ('CONVERSION=' + $conversion.ConversionStatus) }
$suspend = Invoke-CimMethod -InputObject $volume -MethodName GetSuspendCount -ErrorAction SilentlyContinue
if ($suspend) { Write-Output ('SUSPEND=' + $suspend.ReturnValue + ' ' + $suspend.SuspendCount) }
$tpmCount = 0; $tpmRead = $true
foreach ($type in 1, 4, 5, 6) {
    $listed = Invoke-CimMethod -InputObject $volume -MethodName GetKeyProtectors -Arguments @{ KeyProtectorType = [uint32]$type } -ErrorAction SilentlyContinue
    if ($listed -and $listed.ReturnValue -eq 0) { $tpmCount += @($listed.VolumeKeyProtectorID | Where-Object { $_ }).Count } else { $tpmRead = $false }
}
if ($tpmRead) { Write-Output ('TPMPROTECTORS=' + $tpmCount) }
"#;

    /// `IsEnabled`, `IsActivated` and `IsReadyInformation`, each only when its method answered 0. No TPM instance at
    /// all is `TPM=none`.
    const TPM_SCRIPT: &str = r#"
$tpm = Get-CimInstance -Namespace 'root\CIMV2\Security\MicrosoftTpm' -ClassName Win32_Tpm -ErrorAction Stop | Select-Object -First 1
if (-not $tpm) { Write-Output 'TPM=none'; exit 0 }
$enabled = Invoke-CimMethod -InputObject $tpm -MethodName IsEnabled -ErrorAction Stop
$activated = Invoke-CimMethod -InputObject $tpm -MethodName IsActivated -ErrorAction Stop
$ready = Invoke-CimMethod -InputObject $tpm -MethodName IsReadyInformation -ErrorAction Stop
if ($enabled.ReturnValue -eq 0) { Write-Output ('ENABLED=' + $enabled.IsEnabled) }
if ($activated.ReturnValue -eq 0) { Write-Output ('ACTIVATED=' + $activated.IsActivated) }
if ($ready.ReturnValue -eq 0) { Write-Output ('READY=' + $ready.IsReady) }
"#;

    /// One `Win32_EncryptableVolume` method on the system volume, its return value printed as `RESULT=` and, for a method
    /// that adds a protector, the new protector's ID as `ID=` (IP-1160's rotation must know which one it added; an ID is
    /// not a secret). The method and its arguments are fixed here; what changes is the encryption method, from `METHODS`,
    /// and a protector ID to delete, checked by `bitlocker_keys::is_protector_id` first.
    fn action_script(call: &str) -> String {
        format!(
            r#"
$volume = Get-CimInstance -Namespace 'root\CIMV2\Security\MicrosoftVolumeEncryption' -ClassName Win32_EncryptableVolume -Filter "DriveLetter = '$env:SystemDrive'" -ErrorAction Stop | Select-Object -First 1
if (-not $volume) {{ Write-Output 'RESULT=none'; exit 0 }}
$answer = {call}
Write-Output ('RESULT=' + $answer.ReturnValue)
if ($answer.ReturnValue -eq 0 -and $answer.VolumeKeyProtectorID) {{ Write-Output ('ID=' + $answer.VolumeKeyProtectorID) }}
"#
        )
    }

    /// Windows generates the password; `bitlocker_keys::read` reads it for the escrow, never this script.
    const ADD_PASSWORD: &str = "Invoke-CimMethod -InputObject $volume -MethodName ProtectKeyWithNumericalPassword -ErrorAction Stop";
    const ADD_TPM: &str = "Invoke-CimMethod -InputObject $volume -MethodName ProtectKeyWithTPM -ErrorAction Stop";
    const RESUME: &str = "Invoke-CimMethod -InputObject $volume -MethodName EnableKeyProtectors -ErrorAction Stop";

    /// `FVE_E_PROTECTOR_EXISTS`: a TPM protector is already there, which is what step 3 wants.
    const PROTECTOR_EXISTS: u32 = 0x8031_0031;
    /// `Encrypt`'s data-only flag: used space only, as Windows' own automatic device encryption does.
    const DATA_ONLY: u32 = 1;

    const READ_BUDGET: Duration = Duration::from_secs(60);
    const ACTION_BUDGET: Duration = Duration::from_secs(120);

    /// The real PC for IP-1160's rotation (`bitlocker_keys::rotate_one`), on the same fixed WMI calls as the item.
    pub(crate) struct Rotator<'a> {
        pub client: &'a reqwest::blocking::Client,
        pub config: &'a Config,
        pub serial_number: &'a str,
    }

    impl bitlocker_keys::Rotator for Rotator<'_> {
        fn add_numerical_password(&self) -> Result<String, String> {
            let stdout = act(ADD_PASSWORD, &[])?;
            value(&stdout, "ID=").map(str::to_owned).ok_or_else(|| "Windows did not say which protector it added".into())
        }

        fn escrow_and_confirm(&self) -> Result<EscrowStatus, String> {
            bitlocker_keys::escrow_and_confirm(self.client, self.config, self.serial_number).map_err(|err| format!("{err:#}"))
        }

        fn delete_protector(&self, id: &str) -> Result<(), String> {
            // A GUID in braces and nothing else reaches the script, inside single quotes.
            if !bitlocker_keys::is_protector_id(id) {
                return Err("not a protector ID".into());
            }
            act(
                &format!("Invoke-CimMethod -InputObject $volume -MethodName DeleteKeyProtector -Arguments @{{ VolumeKeyProtectorID = '{id}' }} -ErrorAction Stop"),
                &[],
            )
            .map(|_| ())
        }
    }

    pub(crate) struct System<'a> {
        pub client: &'a reqwest::blocking::Client,
        pub config: &'a Config,
        pub serial_number: &'a str,
        /// The baselines came from the server in this check-in, not from the cache (`baseline::refresh`).
        pub server_answered: bool,
        /// A `bitlocker` item in enforce has acted in this check-in (`claim_enforce`).
        pub enforced: std::cell::Cell<bool>,
    }

    /// Every script of this module runs here, **from a file, never inline** (IP-1186): they read and drive
    /// `Win32_EncryptableVolume` and `Win32_Tpm`, the recon CrowdStrike Falcon blocks on SYSTEM PowerShell's command line
    /// (`os_update::run_powershell_file_within`, IP-1166). No script text carries a secret: a protector ID is a GUID, and
    /// a generated password is read by `bitlocker_keys::read`, never here.
    fn run(script: &str, budget: Duration) -> Result<String, String> {
        match run_powershell_file_within(&config::bitlocker_script_path(), script, budget) {
            Ok(output) if output.status.success() => Ok(String::from_utf8_lossy(&output.stdout).into_owned()),
            Ok(output) => Err(format!("PowerShell exited with {}: {}", output.status, String::from_utf8_lossy(&output.stderr).trim())),
            Err(err) => Err(format!("could not run PowerShell: {err:#}")),
        }
    }

    fn value<'s>(stdout: &'s str, key: &str) -> Option<&'s str> {
        stdout.lines().find_map(|line| line.trim().strip_prefix(key)).map(str::trim)
    }

    /// The method's output, when it answered 0 or one of `ok`.
    fn act(call: &str, ok: &[u32]) -> Result<String, String> {
        let stdout = run(&action_script(call), ACTION_BUDGET)?;
        match value(&stdout, "RESULT=").and_then(|v| v.parse::<u32>().ok()) {
            Some(code) if code == 0 || ok.contains(&code) => Ok(stdout),
            Some(code) => Err(format!("Windows answered 0x{code:08X}")),
            None => Err("Windows gave no answer".into()),
        }
    }

    impl BitLockerSystem for System<'_> {
        fn volume(&self) -> Result<Volume, String> {
            let stdout = run(VOLUME_SCRIPT, READ_BUDGET)?;
            Ok(super::parse_volume(&stdout))
        }

        fn tpm(&self) -> Result<Tpm, String> {
            let stdout = run(TPM_SCRIPT, READ_BUDGET)?;
            Ok(super::parse_tpm(&stdout))
        }

        fn servicing(&self) -> Option<String> {
            if crate::repair_install::pending() {
                Some("an in-place repair install of Windows is wanted, running or staged".into())
            } else if crate::feature_update::running() {
                Some("a Windows feature upgrade or its repair is running".into())
            } else if crate::os_update::install_running() {
                Some("Windows updates are installing".into())
            } else if crate::maker_bios::awaiting_restart() {
                Some("an HP BIOS update is staged for the next restart".into())
            } else if crate::os_update::reboot_pending() {
                Some("a restart is pending, which may finish a staged feature upgrade, update or BIOS".into())
            } else {
                None
            }
        }

        fn escrow_status(&self) -> Result<EscrowStatus, String> {
            bitlocker_keys::escrow_status(self.client, self.config, self.serial_number).map_err(|err| format!("{err:#}"))
        }

        fn escrow_and_confirm(&self) -> Result<EscrowStatus, String> {
            bitlocker_keys::escrow_and_confirm(self.client, self.config, self.serial_number).map_err(|err| format!("{err:#}"))
        }

        fn add_numerical_password(&self) -> Result<(), String> {
            act(ADD_PASSWORD, &[]).map(|_| ())
        }

        fn add_tpm_protector(&self) -> Result<(), String> {
            act(ADD_TPM, &[PROTECTOR_EXISTS]).map(|_| ())
        }

        fn encrypt(&self, method_number: u32) -> Result<(), String> {
            // Only a number from the compiled-in METHODS list reaches the script.
            if !super::METHODS.iter().any(|(_, n)| *n == method_number) {
                return Err(format!("encryption method {method_number} is not one this agent uses"));
            }
            act(
                &format!(
                    "Invoke-CimMethod -InputObject $volume -MethodName Encrypt -Arguments @{{ EncryptionMethod = [uint32]{method_number}; EncryptionFlags = [uint32]{DATA_ONLY} }} -ErrorAction Stop"
                ),
                &[],
            )
            .map(|_| ())
        }

        fn resume(&self) -> Result<(), String> {
            act(RESUME, &[]).map(|_| ())
        }

        fn server_answered(&self) -> Result<(), String> {
            if self.server_answered {
                Ok(())
            } else {
                Err("the server did not answer this check-in's baseline fetch, so the cached copy is in use".into())
            }
        }

        fn claim_enforce(&self) -> bool {
            !self.enforced.replace(true)
        }

        fn now(&self) -> u64 {
            std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH).map(|d| d.as_secs()).unwrap_or(0)
        }

        fn suspension_first_seen(&self) -> Option<u64> {
            let text = std::fs::read_to_string(config::bitlocker_suspension_path()).ok()?;
            serde_json::from_str::<SuspensionRecord>(&text).ok().map(|r| r.first_seen)
        }

        fn record_suspension(&self, first_seen: Option<u64>) {
            let path = config::bitlocker_suspension_path();
            let outcome = match first_seen {
                Some(first_seen) => serde_json::to_string(&SuspensionRecord { first_seen })
                    .map_err(std::io::Error::other)
                    .and_then(|json| std::fs::write(&path, json)),
                None => match std::fs::remove_file(&path) {
                    Err(err) if err.kind() == std::io::ErrorKind::NotFound => Ok(()),
                    other => other,
                },
            };
            if let Err(err) = outcome {
                crate::logging::warn(&format!("could not update {}: {err}", path.display()));
            }
        }
    }
}

/// `VOLUME_SCRIPT`'s output.
pub(crate) fn parse_volume(stdout: &str) -> Volume {
    let number = |key: &str| stdout.lines().find_map(|line| line.trim().strip_prefix(key)?.trim().parse::<u32>().ok());
    let suspend = stdout
        .lines()
        .find_map(|line| line.trim().strip_prefix("SUSPEND="))
        .map(|rest| {
            let mut parts = rest.split_whitespace();
            let return_value = parts.next().and_then(|v| v.parse::<u32>().ok());
            let count = parts.next().and_then(|v| v.parse::<u32>().ok());
            Suspend::from_answer(return_value, count)
        })
        .unwrap_or(Suspend::Unknown);
    Volume {
        volume_type: number("VOLUMETYPE="),
        protection: number("PROTECTION="),
        conversion: number("CONVERSION="),
        suspend,
        tpm_protectors: number("TPMPROTECTORS="),
    }
}

/// `TPM_SCRIPT`'s output. Anything not plainly `True` is false.
pub(crate) fn parse_tpm(stdout: &str) -> Tpm {
    let yes = |key: &str| stdout.lines().any(|line| line.trim().strip_prefix(key).is_some_and(|v| v.trim().eq_ignore_ascii_case("true")));
    if stdout.lines().any(|line| line.trim() == "TPM=none") {
        return Tpm::default();
    }
    Tpm { present: true, enabled: yes("ENABLED="), activated: yes("ACTIVATED="), ready: yes("READY=") }
}

#[cfg(test)]
mod tests {
    use std::cell::{Cell, RefCell};

    use super::*;

    /// IP-1186: every BitLocker script runs from `bitlocker.ps1` through `system::run`, and nothing in this file starts
    /// PowerShell inline.
    #[test]
    fn every_script_runs_from_the_one_file_never_inline() {
        crate::os_update::assert_runs_from_its_own_file(
            &crate::config::bitlocker_script_path(),
            "bitlocker.ps1",
            "Get-CimInstance -ClassName Win32_Tpm | Out-Null",
        );
        let source = include_str!("bitlocker.rs").replace("\r\n", "\n");
        let body = crate::os_update::function_body(&source, "\n    fn run(script: &str, budget: Duration) -> Result<String, String> {");
        assert!(body.contains("run_powershell_file_within(&config::bitlocker_script_path(), script, budget)"), "{body}");
        assert!(!source.contains(concat!("run_powershell", "_within(")) && !source.contains(concat!("run_powershell", "(")), "inline runner");
    }

    const DATA: &str = "suspendedDays=3;encryptionMethod=xts-aes-128";
    const NOW: u64 = 1_800_000_000;

    fn off() -> Volume {
        Volume { volume_type: Some(0), protection: Some(0), conversion: Some(0), suspend: Suspend::NotSuspended, tpm_protectors: Some(0) }
    }

    fn on() -> Volume {
        Volume { volume_type: Some(0), protection: Some(1), conversion: Some(1), suspend: Suspend::NotSuspended, tpm_protectors: Some(1) }
    }

    fn suspended(restarts: u32) -> Volume {
        Volume { volume_type: Some(0), protection: Some(0), conversion: Some(1), suspend: Suspend::Restarts(restarts), tpm_protectors: Some(1) }
    }

    fn ready() -> Tpm {
        Tpm { present: true, enabled: true, activated: true, ready: true }
    }

    /// A fake PC and server that records every action in order. `escrow_keeps` false is a server that refuses the key.
    struct Fake {
        volume: RefCell<Volume>,
        tpm: Result<Tpm, String>,
        servicing: Option<String>,
        reachable: bool,
        escrow_keeps: bool,
        protectors: RefCell<Vec<String>>,
        held: RefCell<Vec<String>>,
        first_seen: Cell<Option<u64>>,
        now: u64,
        fail: Option<&'static str>,
        actions: RefCell<Vec<String>>,
    }

    impl Fake {
        fn new(volume: Volume) -> Fake {
            Fake {
                volume: RefCell::new(volume),
                tpm: Ok(ready()),
                servicing: None,
                reachable: true,
                escrow_keeps: true,
                protectors: RefCell::new(Vec::new()),
                held: RefCell::new(Vec::new()),
                first_seen: Cell::new(None),
                now: NOW,
                fail: None,
                actions: RefCell::new(Vec::new()),
            }
        }

        fn status(&self) -> EscrowStatus {
            let protectors = self.protectors.borrow().clone();
            let needed = protectors.iter().filter(|p| !self.held.borrow().contains(p)).cloned().collect();
            EscrowStatus { protectors, needed }
        }

        fn did(&self, action: &str) -> Result<(), String> {
            self.actions.borrow_mut().push(action.to_string());
            if self.fail == Some(action) {
                return Err("refused".into());
            }
            Ok(())
        }

        fn actions(&self) -> Vec<String> {
            self.actions.borrow().clone()
        }
    }

    impl BitLockerSystem for Fake {
        fn volume(&self) -> Result<Volume, String> {
            Ok(*self.volume.borrow())
        }
        fn tpm(&self) -> Result<Tpm, String> {
            self.tpm.clone()
        }
        fn servicing(&self) -> Option<String> {
            self.servicing.clone()
        }
        /// As `bitlocker_keys::status_with`: a volume with no recovery password asks the server nothing.
        fn escrow_status(&self) -> Result<EscrowStatus, String> {
            if self.protectors.borrow().is_empty() {
                return Ok(self.status());
            }
            if !self.reachable {
                return Err("connection refused".into());
            }
            Ok(self.status())
        }
        fn server_answered(&self) -> Result<(), String> {
            if self.reachable {
                Ok(())
            } else {
                Err("the server did not answer this check-in".into())
            }
        }
        fn escrow_and_confirm(&self) -> Result<EscrowStatus, String> {
            self.did("escrow")?;
            if !self.reachable {
                return Err("connection refused".into());
            }
            if self.escrow_keeps {
                let protectors = self.protectors.borrow().clone();
                self.held.borrow_mut().extend(protectors);
            }
            Ok(self.status())
        }
        fn add_numerical_password(&self) -> Result<(), String> {
            self.did("add-password")?;
            let next = self.protectors.borrow().len();
            self.protectors.borrow_mut().push(format!("{{0000000{next}-0000-0000-0000-000000000000}}"));
            Ok(())
        }
        fn add_tpm_protector(&self) -> Result<(), String> {
            self.did("add-tpm")
        }
        fn encrypt(&self, method_number: u32) -> Result<(), String> {
            self.did(&format!("encrypt-{method_number}"))?;
            *self.volume.borrow_mut() = Volume { conversion: Some(2), ..off() };
            Ok(())
        }
        fn resume(&self) -> Result<(), String> {
            self.did("resume")?;
            *self.volume.borrow_mut() = on();
            Ok(())
        }
        fn now(&self) -> u64 {
            self.now
        }
        fn suspension_first_seen(&self) -> Option<u64> {
            self.first_seen.get()
        }
        fn record_suspension(&self, first_seen: Option<u64>) {
            self.first_seen.set(first_seen);
        }
    }

    #[test]
    fn the_data_is_read_exactly_as_the_server_writes_it() {
        assert_eq!(parse_data(Some(DATA)), Some(Settings { suspended_days: 3, method: "xts-aes-128", method_number: 6 }));
        assert_eq!(parse_data(Some("suspendedDays=30;encryptionMethod=xts-aes-256")).map(|s| (s.suspended_days, s.method_number)), Some((30, 7)));
        assert_eq!(parse_data(Some("suspendedDays=1;encryptionMethod=xts-aes-128")).map(|s| s.suspended_days), Some(1));
        for bad in [
            "",
            "suspendedDays=0;encryptionMethod=xts-aes-128",
            "suspendedDays=31;encryptionMethod=xts-aes-128",
            "suspendedDays=03;encryptionMethod=xts-aes-128",
            "suspendedDays=;encryptionMethod=xts-aes-128",
            "suspendedDays=3;encryptionMethod=aes-128",
            "suspendedDays=3;encryptionMethod=XTS-AES-128",
            "suspendedDays=3",
            "encryptionMethod=xts-aes-128;suspendedDays=3",
            "suspendedDays=3;encryptionMethod=xts-aes-128;",
            " suspendedDays=3;encryptionMethod=xts-aes-128",
            "suspendedDays=+3;encryptionMethod=xts-aes-128",
        ] {
            assert_eq!(parse_data(Some(bad)), None, "{bad:?}");
        }
        assert_eq!(parse_data(None), None);
    }

    #[test]
    fn bad_data_is_an_error_and_nothing_is_read() {
        let fake = Fake::new(off());
        let result = judge("disk", Some("suspendedDays=99;encryptionMethod=xts-aes-128"), true, &fake);
        assert_eq!(result.state, ERROR);
        assert!(fake.actions().is_empty());
    }

    #[test]
    fn audit_reports_on_and_escrowed_as_compliant_and_changes_nothing() {
        let fake = Fake::new(on());
        fake.protectors.borrow_mut().push("{A}".into());
        fake.held.borrow_mut().push("{A}".into());
        let result = judge("disk", Some(DATA), false, &fake);
        assert_eq!((result.state, result.observed.as_deref()), (COMPLIANT, Some("on; key escrowed")));
        assert!(fake.actions().is_empty());
    }

    #[test]
    fn audit_says_when_the_key_is_not_escrowed_or_there_is_none() {
        let fake = Fake::new(on());
        fake.protectors.borrow_mut().push("{A}".into());
        let result = judge("disk", Some(DATA), false, &fake);
        assert_eq!((result.state, result.observed.as_deref()), (DRIFTED, Some("on; key not escrowed")));

        let fake = Fake::new(on());
        let result = judge("disk", Some(DATA), true, &fake);
        assert_eq!((result.state, result.observed.as_deref()), (DRIFTED, Some("on; no recovery password")));
        assert!(fake.actions().is_empty(), "enforce adds nothing to a volume that is on");
    }

    #[test]
    fn audit_never_turns_bitlocker_on() {
        let fake = Fake::new(off());
        let result = judge("disk", Some(DATA), false, &fake);
        assert_eq!((result.state, result.observed.as_deref()), (DRIFTED, Some("off")));
        assert!(fake.actions().is_empty());
    }

    #[test]
    fn enforce_turns_bitlocker_on_in_order_password_escrow_tpm_encrypt() {
        let fake = Fake::new(off());
        let result = judge("disk", Some("suspendedDays=3;encryptionMethod=xts-aes-256"), true, &fake);
        assert_eq!(fake.actions(), ["add-password", "escrow", "add-tpm", "encrypt-7"]);
        assert_eq!((result.state, result.observed.as_deref(), result.corrected), (DRIFTED, Some("encrypting"), true));
        assert!(result.detail.unwrap().contains("XTS-AES-256"));
    }

    #[test]
    fn nothing_is_encrypted_when_the_server_refuses_the_escrow() {
        let fake = Fake { escrow_keeps: false, ..Fake::new(off()) };
        let result = judge("disk", Some(DATA), true, &fake);
        assert_eq!(fake.actions(), ["add-password", "escrow"]);
        assert!(!fake.actions().iter().any(|a| a.starts_with("encrypt") || a == "add-tpm"));
        assert_eq!((result.state, result.corrected), (ERROR, true));
        assert!(result.detail.unwrap().contains("has not confirmed"));
    }

    #[test]
    fn nothing_is_encrypted_when_the_escrow_fails_part_way() {
        let fake = Fake { fail: Some("escrow"), ..Fake::new(off()) };
        judge("disk", Some(DATA), true, &fake);
        assert_eq!(fake.actions(), ["add-password", "escrow"]);
    }

    #[test]
    fn a_failed_step_stops_the_ones_after_it() {
        for (failing, expected) in [
            ("add-password", vec!["add-password"]),
            ("add-tpm", vec!["add-password", "escrow", "add-tpm"]),
            ("encrypt-6", vec!["add-password", "escrow", "add-tpm", "encrypt-6"]),
        ] {
            let fake = Fake { fail: Some(failing), ..Fake::new(off()) };
            let result = judge("disk", Some(DATA), true, &fake);
            assert_eq!(fake.actions(), expected, "{failing}");
            assert_eq!(result.state, ERROR, "{failing}");
            assert!(result.corrected, "an attempt is always reported");
        }
    }

    #[test]
    fn a_spare_recovery_password_from_an_earlier_attempt_is_reused_not_added_to() {
        let fake = Fake::new(off());
        fake.protectors.borrow_mut().push("{SPARE}".into());
        judge("disk", Some(DATA), true, &fake);
        assert_eq!(fake.actions(), ["escrow", "add-tpm", "encrypt-6"]);
    }

    #[test]
    fn each_guard_stops_enforce_before_anything_is_changed() {
        let cases: Vec<(&str, Fake)> = vec![
            ("no TPM", Fake { tpm: Ok(Tpm::default()), ..Fake::new(off()) }),
            ("TPM not enabled", Fake { tpm: Ok(Tpm { enabled: false, ..ready() }), ..Fake::new(off()) }),
            ("TPM not activated", Fake { tpm: Ok(Tpm { activated: false, ..ready() }), ..Fake::new(off()) }),
            ("TPM not ready", Fake { tpm: Ok(Tpm { ready: false, ..ready() }), ..Fake::new(off()) }),
            ("TPM unreadable", Fake { tpm: Err("WMI".into()), ..Fake::new(off()) }),
            ("not the OS volume", Fake::new(Volume { volume_type: Some(1), ..off() })),
            ("volume type unknown", Fake::new(Volume { volume_type: None, ..off() })),
            ("servicing", Fake { servicing: Some("a repair install is staged".into()), ..Fake::new(off()) }),
            ("server unreachable", Fake { reachable: false, ..Fake::new(off()) }),
        ];
        for (why, fake) in cases {
            let result = judge("disk", Some(DATA), true, &fake);
            assert!(fake.actions().is_empty(), "{why}: {:?}", fake.actions());
            assert_eq!(result.state, DRIFTED, "{why}");
            assert!(result.observed.unwrap().starts_with("off; not turned on: "), "{why}");
            assert!(result.detail.unwrap().contains("not turned on"), "{why}");
        }
    }

    #[test]
    fn a_volume_that_is_encrypting_or_decrypting_is_left_alone() {
        for (conversion, observed) in [(2, "encrypting"), (3, "decrypting"), (4, "encryption paused"), (5, "decryption paused")] {
            let fake = Fake::new(Volume { conversion: Some(conversion), suspend: Suspend::Restarts(0), ..off() });
            fake.first_seen.set(Some(0));
            let result = judge("disk", Some(DATA), true, &fake);
            assert_eq!(result.observed.as_deref(), Some(observed));
            assert!(fake.actions().is_empty());
            assert_eq!(fake.first_seen.get(), None, "only an indefinite suspension of an encrypted volume is timed");
        }
    }

    #[test]
    fn a_suspension_with_a_restart_count_is_never_resumed_however_old() {
        for restarts in [1, 2, 15] {
            let fake = Fake { now: NOW + 365 * DAY_SECS, ..Fake::new(suspended(restarts)) };
            fake.first_seen.set(Some(NOW));
            let result = judge("disk", Some("suspendedDays=1;encryptionMethod=xts-aes-128"), true, &fake);
            assert!(fake.actions().is_empty(), "{restarts}");
            assert_eq!(result.observed.as_deref(), Some("suspended until a restart"));
            assert_eq!(fake.first_seen.get(), None);
        }
    }

    #[test]
    fn a_suspension_windows_cannot_count_is_never_resumed() {
        for suspend in [Suspend::Unknown, Suspend::NotSuspended] {
            let fake = Fake { now: NOW + 365 * DAY_SECS, ..Fake::new(Volume { suspend, ..suspended(0) }) };
            fake.first_seen.set(Some(NOW));
            judge("disk", Some(DATA), true, &fake);
            assert!(fake.actions().is_empty(), "{suspend:?}");
        }
    }

    #[test]
    fn an_indefinite_suspension_is_timed_from_when_it_was_first_seen_and_resumed_only_after_suspended_days() {
        let fake = Fake::new(suspended(0));
        fake.protectors.borrow_mut().push("{A}".into());

        // First seen now: recorded, not resumed.
        let result = judge("disk", Some(DATA), true, &fake);
        assert_eq!(fake.first_seen.get(), Some(NOW));
        assert!(fake.actions().is_empty());
        assert_eq!(result.state, DRIFTED);

        // Exactly three days on: still not.
        let fake = Fake { now: NOW + 3 * DAY_SECS, ..fake };
        judge("disk", Some(DATA), true, &fake);
        assert!(fake.actions().is_empty());

        // A second past: the key is confirmed escrowed, then protection resumed.
        let fake = Fake { now: NOW + 3 * DAY_SECS + 1, ..fake };
        let result = judge("disk", Some(DATA), true, &fake);
        assert_eq!(fake.actions(), ["escrow", "resume"]);
        assert_eq!((result.state, result.corrected), (COMPLIANT, true));
        assert_eq!(fake.first_seen.get(), None);
    }

    #[test]
    fn audit_never_resumes_an_old_suspension() {
        let fake = Fake { now: NOW + 30 * DAY_SECS, ..Fake::new(suspended(0)) };
        fake.first_seen.set(Some(NOW));
        fake.protectors.borrow_mut().push("{A}".into());
        judge("disk", Some(DATA), false, &fake);
        assert!(fake.actions().is_empty());
    }

    #[test]
    fn an_old_suspension_is_not_resumed_without_a_confirmed_key_or_while_windows_is_serviced() {
        let old = |fake: Fake| {
            fake.first_seen.set(Some(NOW));
            fake.protectors.borrow_mut().push("{A}".into());
            Fake { now: NOW + 10 * DAY_SECS, ..fake }
        };
        let refused = old(Fake { escrow_keeps: false, ..Fake::new(suspended(0)) });
        judge("disk", Some(DATA), true, &refused);
        assert_eq!(refused.actions(), ["escrow"]);

        let unreachable = old(Fake { reachable: false, ..Fake::new(suspended(0)) });
        judge("disk", Some(DATA), true, &unreachable);
        assert!(!unreachable.actions().contains(&"resume".to_string()));

        let none = Fake { now: NOW + 10 * DAY_SECS, ..Fake::new(suspended(0)) };
        none.first_seen.set(Some(NOW));
        judge("disk", Some(DATA), true, &none);
        assert!(!none.actions().contains(&"resume".to_string()), "no recovery password at all");

        let serviced = old(Fake { servicing: Some("an HP BIOS update is staged".into()), ..Fake::new(suspended(0)) });
        judge("disk", Some(DATA), true, &serviced);
        assert!(serviced.actions().is_empty());
    }

    #[test]
    fn an_old_suspension_is_not_resumed_without_a_usable_tpm_or_a_tpm_protector() {
        let old = |fake: Fake| {
            fake.first_seen.set(Some(NOW));
            fake.protectors.borrow_mut().push("{A}".into());
            Fake { now: NOW + 10 * DAY_SECS, ..fake }
        };
        let cases: Vec<(&str, Fake)> = vec![
            ("TPM not ready", old(Fake { tpm: Ok(Tpm { ready: false, ..ready() }), ..Fake::new(suspended(0)) })),
            ("no TPM", old(Fake { tpm: Ok(Tpm::default()), ..Fake::new(suspended(0)) })),
            ("TPM unreadable", old(Fake { tpm: Err("WMI".into()), ..Fake::new(suspended(0)) })),
            ("no TPM protector", old(Fake::new(Volume { tpm_protectors: Some(0), ..suspended(0) }))),
            ("TPM protectors unreadable", old(Fake::new(Volume { tpm_protectors: None, ..suspended(0) }))),
        ];
        for (why, fake) in cases {
            let result = judge("disk", Some(DATA), true, &fake);
            assert!(fake.actions().is_empty(), "{why}: {:?}", fake.actions());
            assert_eq!(result.state, DRIFTED, "{why}");
            assert!(result.detail.unwrap().contains("not resumed"), "{why}");
        }
    }

    #[test]
    fn the_server_guard_is_real_on_a_pc_with_no_recovery_password_yet() {
        // escrow_status asks the server nothing here, so only server_answered can stop it.
        let fake = Fake { reachable: false, ..Fake::new(off()) };
        assert!(fake.escrow_status().is_ok());
        let result = judge("disk", Some(DATA), true, &fake);
        assert!(fake.actions().is_empty());
        assert_eq!(result.observed.as_deref(), Some("off; not turned on: server unreachable"));
    }

    #[test]
    fn a_first_seen_date_in_the_future_counts_as_now() {
        let fake = Fake::new(suspended(0));
        fake.first_seen.set(Some(NOW + 100 * DAY_SECS));
        fake.protectors.borrow_mut().push("{A}".into());
        judge("disk", Some(DATA), true, &fake);
        assert_eq!(fake.first_seen.get(), Some(NOW));
        assert!(fake.actions().is_empty());
    }

    #[test]
    fn the_scripts_output_is_read() {
        assert_eq!(
            parse_volume("VOLUMETYPE=0\r\nPROTECTION=1\r\nCONVERSION=1\r\nSUSPEND=2147942450 \r\n"),
            Volume { volume_type: Some(0), protection: Some(1), conversion: Some(1), suspend: Suspend::NotSuspended, tpm_protectors: None }
        );
        // The HP test laptop's own answer (build 26300, protection on): a count of 0 beside ERROR_NOT_SUPPORTED, which
        // must never read as an indefinite suspension.
        assert_eq!(
            parse_volume("VOLUMETYPE=0\r\nPROTECTION=1\r\nCONVERSION=1\r\nSUSPEND=2147942450 0\r\n").suspend,
            Suspend::NotSuspended
        );
        assert_eq!(parse_volume("PROTECTION=0\r\nCONVERSION=1\r\nSUSPEND=0 0\r\n").suspend, Suspend::Restarts(0));
        assert_eq!(parse_volume("SUSPEND=0 2\r\n").suspend, Suspend::Restarts(2));
        assert_eq!(parse_volume("TPMPROTECTORS=1\r\n").tpm_protectors, Some(1));
        // The HP's whole answer once TPMPROTECTORS was added (11 Dec 2026): one TPM protector.
        assert_eq!(
            parse_volume("VOLUMETYPE=0\r\nPROTECTION=1\r\nCONVERSION=1\r\nSUSPEND=2147942450 0\r\nTPMPROTECTORS=1\r\n").tpm_protectors,
            Some(1)
        );
        assert_eq!(parse_volume("TPMPROTECTORS=0\r\n").tpm_protectors, Some(0));
        assert_eq!(parse_volume("PROTECTION=1\r\n").tpm_protectors, None, "a failed read is not none");
        assert_eq!(parse_volume("SUSPEND=0 \r\n").suspend, Suspend::Unknown);
        assert_eq!(parse_volume("SUSPEND=0 16\r\n").suspend, Suspend::Unknown);
        assert_eq!(parse_volume("SUSPEND=2147483648 0\r\n").suspend, Suspend::Unknown);
        assert_eq!(parse_volume("").suspend, Suspend::Unknown);

        assert_eq!(parse_tpm("ENABLED=True\r\nACTIVATED=True\r\nREADY=True\r\n"), ready());
        assert_eq!(parse_tpm("ENABLED=True\r\nACTIVATED=True\r\nREADY=False\r\n"), Tpm { ready: false, ..ready() });
        assert_eq!(parse_tpm("ENABLED=True\r\n"), Tpm { present: true, enabled: true, ..Tpm::default() });
        assert_eq!(parse_tpm("TPM=none\r\n"), Tpm::default());
    }

    #[test]
    fn the_methods_are_the_servers() {
        assert_eq!(METHODS.map(|(name, _)| name), ["xts-aes-128", "xts-aes-256"]);
    }
}
