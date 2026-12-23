//! The hardware half of an unstable-device investigation: what this PC is, what its fatal hardware
//! errors were, whether it was on battery when it went down, how worn its battery and disks are, and
//! whether Windows' memory test and Windows Update's driver and firmware updates have anything to say. Plus the fixes
//! an investigation may ask for, each compiled in and taking no parameters.
//!
//! **Asked for by the server, on a log-collection request** (`hardwareCheck` and `actions`; see
//! `log_collection.rs`). The server sets them only on the automatic investigation of a Windows host, and
//! only with the switches an administrator turned on, so a release changes nothing by itself. The answer
//! rides in the same upload as the log, as `hardware`.
//!
//! **The checks are read-only and best-effort.** One PowerShell pass prints `KEY=value` lines (the
//! `update_state.rs` style); a part that fails leaves its field out and never fails the upload. It runs
//! beside the log read, inside the same five-minute budget.
//!
//! **The actions are the only things here that change the machine**, and each is gated, logged and
//! reported in `hardware.actions` as `done`, `skipped` or `failed`. The server asks for them one step of its
//! repair ladder at a time (`DeviceRepairLadder`: device updates, then the system repair, then the repair
//! install), each only when the device kept crashing after the step before:
//!
//! - `memory-test` schedules Windows Memory Diagnostic for the next restart, the same one-shot boot entry
//!   `mdsched.exe`'s "check at next restart" sets. Never on a server, and not when a test ran in the last
//!   30 days or one is already waiting. The person is told by a balloon on the tray icon (see
//!   [`take_notice`]), and the result is read back by `health.rs` at a later check-in.
//! - `device-updates` installs every driver and firmware update Windows Update itself offers for this
//!   device, by its update id, through `os_update`'s install script. It never downloads or runs a maker's
//!   tool, never on a server, never on battery or below half charge, and never restarts: what needs one
//!   (firmware always does) is finished at the person's next restart, which the restart-required reporting
//!   already covers.
//! - `system-repair` runs `DISM /Online /Cleanup-Image /RestoreHealth`, then `sfc /scannow`, then an online
//!   scan of the system volume (`Repair-Volume -Scan`), all Microsoft's own tools from System32. A scan that
//!   finds errors marks the volume dirty (`fsutil dirty set`), so Windows' own check fixes it at the next
//!   restart rather than on a volume in use. Never on a server or on battery; up to [`SYSTEM_REPAIR_BUDGET`].
//! - `maker-bios` installs an HP's newest BIOS from Kintsugi's signed copy of HP's SoftPaq through HP's own flasher
//!   ([`crate::maker_bios::install`]), for a BIOS the server found behind when Windows Update offers no newer one.
//!   Never on a server, never on battery or below half charge (the firmware rule), and never restarts: the flash is
//!   staged for the person's next restart, with BitLocker suspended for exactly that one.
//! - `repair-install` asks `repair_install` for an in-place repair install now ([`crate::repair_install::request`]),
//!   which then runs exactly as one wanted for broken servicing: Kintsugi's signed ISO, mains power only,
//!   `/noreboot`, and the restart prompts. Never on a server.
//! - `falcon-uninstall` is the CrowdStrike repair route's step (IP-1342): an administrator's click on one PC, which runs Falcon's
//!   own uninstaller and arms the repair install again ([`crate::falcon_uninstall`]). Never on a server.
//! - `disk-cleanup` is not part of an investigation: it is an administrator's "Free up space now" on the host page, sent on
//!   a log-collection request of its own. It runs `disk_cleanup`'s clean-up at once, which **deletes stale user profiles
//!   and orphaned folders under `C:\Users`** among the rest, whatever the fleet's switch says. Never on a server, in
//!   maintenance mode or while another change to Windows runs; see `disk_cleanup.rs`.
//!
//! An unknown action string is ignored: the request carries strings, not an enum, so an older agent skips
//! a newer action instead of failing to read the request.

use std::path::Path;
use std::sync::mpsc;
use std::sync::Mutex;
use std::time::Duration;

use serde::{Deserialize, Serialize};
use time::format_description::well_known::Rfc3339;
use time::OffsetDateTime;

use crate::cper;
use crate::os_update::{run_powershell_file_within, run_powershell_within, timed_out, UTF8_OUTPUT};
use crate::{config, logging};

pub const MEMORY_TEST: &str = "memory-test";
pub const DEVICE_UPDATES: &str = "device-updates";
pub const MAKER_BIOS: &str = "maker-bios";
pub const SYSTEM_REPAIR: &str = "system-repair";
pub const REPAIR_INSTALL: &str = "repair-install";
pub const DISK_CLEANUP: &str = "disk-cleanup";
pub const FALCON_UNINSTALL: &str = "falcon-uninstall";

/// The serialized `hardware` object is held under this, dropping the oldest fatal errors and shutdowns
/// first. `LogPayload.Sanitise` on the server re-checks the same figure.
pub const MAX_HARDWARE_BYTES: usize = 32 * 1024;

const MAX_FATAL_ERRORS: usize = 50;
const MAX_SHUTDOWNS: usize = 100;
const MAX_DISKS: usize = 16;
const MAX_DEVICE_UPDATES_OFFERED: usize = 16;
/// How many of the latest driver and firmware installs the report names.
const MAX_DEVICE_UPDATES_INSTALLED: usize = 5;
const MAX_TEXT: usize = 200;
const DAY: i64 = 86_400;

/// A memory test this recent counts as done.
const RECENT_TEST_SECS: i64 = 30 * DAY;
/// A test scheduled longer ago than this, with no result and no restart seen, is treated as lost and may
/// be scheduled again.
const SCHEDULE_VALID_SECS: i64 = 14 * DAY;
/// Device updates are installed only on mains power with at least this much charge.
const MIN_DEVICE_UPDATE_CHARGE: u8 = 50;
/// How long the device-update install may run before it is killed. It runs on the service thread, inside
/// the check-in, so a hung Windows Update must not hold that for long; a BIOS capsule is tens of megabytes
/// and a graphics driver can be hundreds.
pub const DEVICE_UPDATES_INSTALL_BUDGET: Duration = Duration::from_secs(30 * 60);
/// How long the system repair may run: DISM's RestoreHealth usually takes 15–30 minutes and SFC 10–20. It
/// runs on the service thread like the device updates, so check-ins wait behind it, which is why it is the
/// ladder's second step, asked for only after a device kept crashing. The server allows a collection that
/// carries fixes two hours (`LogCollection.CollectingTimeoutWithFixes`), so keep this and the log read under it.
pub const SYSTEM_REPAIR_BUDGET: Duration = Duration::from_secs(75 * 60);

/// The system repair. DISM and SFC are started with `Start-Process` (ShellExecute, so they hold none of this
/// PowerShell's handles) for the reason `os_update`'s DISM repair is: if the budget kills PowerShell they
/// finish by themselves, the safe direction for a servicing operation. Prints `KEY=value` lines for
/// [`system_repair_outcome`]; only fixed text is in it.
const SYSTEM_REPAIR_SCRIPT: &str = r#"
$ProgressPreference = 'SilentlyContinue'
$sys = Join-Path $env:SystemRoot 'System32'
function Invoke-Tool($exe, $arguments) {
    try {
        $p = Start-Process -FilePath (Join-Path $sys $exe) -ArgumentList $arguments -WindowStyle Hidden -Wait -PassThru -ErrorAction Stop
        return [string]$p.ExitCode
    } catch {
        return 'error ' + $_.Exception.Message
    }
}
Write-Output ('DISM=' + (Invoke-Tool 'Dism.exe' @('/Online', '/Cleanup-Image', '/RestoreHealth')))
Write-Output ('SFC=' + (Invoke-Tool 'sfc.exe' @('/scannow')))
try {
    $scan = Repair-Volume -DriveLetter $env:SystemDrive.TrimEnd(':') -Scan -ErrorAction Stop
    Write-Output ('SCAN=' + $scan)
    if ("$scan" -ne 'NoErrorsFound') {
        $null = & (Join-Path $sys 'fsutil.exe') dirty set $env:SystemDrive
        Write-Output ('DIRTY=' + $LASTEXITCODE)
    }
} catch {
    Write-Output ('SCAN=error ' + $_.Exception.Message)
}
"#;

/// What the tray shows when the memory test has been scheduled. It warns of the power-off because the HP
/// ProBook 4 G1i switched itself off at the end of both tests, the agent's and `mdsched.exe`'s (see
/// "Hardware checks and fixes" in this agent's CLAUDE.md).
pub const NOTICE_TITLE: &str = "Memory check at your next restart";
pub const NOTICE_TEXT: &str = "Windows will check this computer's memory the next time it restarts, which takes about 15 minutes. \
     When it finishes, the computer may switch itself off: press the power button to start it again.";

#[derive(Debug, Clone, Default, PartialEq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Hardware {
    #[serde(skip_serializing_if = "Option::is_none")]
    pub machine: Option<Machine>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub fatal_errors: Option<Vec<FatalError>>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub shutdowns: Option<Vec<Shutdown>>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub battery: Option<Battery>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub disks: Option<Vec<Disk>>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub memory_test: Option<MemoryTest>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub device_updates: Option<DeviceUpdates>,
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub actions: Vec<ActionResult>,
}

#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Machine {
    #[serde(skip_serializing_if = "Option::is_none")]
    pub manufacturer: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub model: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub sku: Option<String>,
    /// What the maker's BIOS catalog is keyed on: see [`board_for`].
    #[serde(skip_serializing_if = "Option::is_none")]
    pub board: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub bios_version: Option<String>,
    /// `YYYY-MM-DD`.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub bios_date: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct FatalError {
    pub occurred_utc: String,
    pub notify: &'static str,
    pub sections: Vec<cper::Section>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Shutdown {
    /// When Windows logged it: at the start of the next boot, as the device-health report does.
    pub occurred_utc: String,
    /// From the last power-source change (Kernel-Power 105) before the boot that logged it. `null` when
    /// there was none in the 30 days before.
    pub on_ac: Option<bool>,
    /// The charge at that change, which on battery is an upper bound on the charge at the shutdown.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub charge_percent: Option<u8>,
}

#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Battery {
    #[serde(skip_serializing_if = "Option::is_none")]
    pub design_mwh: Option<u64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub full_charge_mwh: Option<u64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub cycle_count: Option<u64>,
}

#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Disk {
    pub name: String,
    pub bus: String,
    pub health: String,
    pub operational: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub wear_percent: Option<u64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub temperature_c: Option<i64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub read_errors_uncorrected: Option<u64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub write_errors_uncorrected: Option<u64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub power_on_hours: Option<u64>,
}

#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct MemoryTest {
    /// Set while a test this agent scheduled is waiting for a restart, and kept after it while no result
    /// newer than it exists: then `lastRunUtc` is absent or older than this, which is "scheduled, no result".
    #[serde(skip_serializing_if = "Option::is_none")]
    pub scheduled_utc: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub last_run_utc: Option<String>,
    /// `false` when the last test found errors; absent when it was cancelled or could not finish.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub passed: Option<bool>,
}

#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct DeviceUpdates {
    /// Every driver and firmware update Windows Update offers this device.
    pub offered: Vec<OfferedUpdate>,
    /// Whether the newest driver or firmware install came after the last boot, or one just installed
    /// asked for a restart.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub pending_restart: Option<bool>,
    /// The latest [`MAX_DEVICE_UPDATES_INSTALLED`] driver and firmware installs, newest first.
    pub last_installed: Vec<InstalledUpdate>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct OfferedUpdate {
    pub title: String,
    pub update_id: String,
    /// Windows Update's `DriverClass`: `Firmware`, `OtherHardware`, `Display` and so on.
    pub driver_class: String,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct InstalledUpdate {
    pub title: String,
    pub utc: String,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ActionResult {
    pub action: String,
    /// `done`, `skipped` (retrying would not change it), `deferred` (held back for a reason that passes; asked again) or
    /// `failed`.
    pub outcome: &'static str,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub detail: Option<String>,
}

/// What one pass read: the report, and the facts the actions are gated on.
#[derive(Debug, Clone, Default, PartialEq)]
pub struct Pass {
    pub hardware: Hardware,
    /// `Win32_OperatingSystem.ProductType`: 1 is a workstation, 2 and 3 a server.
    pub product_type: Option<u32>,
    pub boot_epoch: Option<i64>,
    /// The newest Windows Memory Diagnostic result: when, and whether it passed (`None` when cancelled
    /// or unfinished).
    pub last_memory_result: Option<(i64, Option<bool>)>,
    /// Whether the Windows Update search for driver updates finished, and why not when it did not.
    pub device_updates_searched: bool,
    pub device_updates_error: Option<String>,
}

/// The pass, started on a thread so it runs beside the log read. Its PowerShell is killed at `budget`.
pub fn start(since: i64, budget: Duration) -> mpsc::Receiver<Result<Pass, String>> {
    let (tx, rx) = mpsc::channel();
    std::thread::spawn(move || {
        let _ = tx.send(read(since, budget));
    });
    rx
}

/// Waits at most `wait` for the pass, runs the requested `actions`, and returns the `hardware` object to
/// upload, held under [`MAX_HARDWARE_BYTES`]. A pass that did not finish still reports the actions, each
/// skipped, since nothing is changed on facts that were not read.
///
/// `config` and `identity` are only for `maker-bios`, which fetches the package from Kintsugi and checks its signature;
/// `in_maintenance` is the check-in answer's, which only `disk-cleanup` reads.
pub fn finish(
    pass: mpsc::Receiver<Result<Pass, String>>,
    wait: Duration,
    actions: &[String],
    config: &crate::config::Config,
    identity: Option<&crate::identity::AgentIdentity>,
    in_maintenance: bool,
) -> Option<Hardware> {
    let pass = match pass.recv_timeout(wait) {
        Ok(Ok(pass)) => Some(pass),
        Ok(Err(reason)) => {
            logging::warn(&format!("hardware check: {reason}"));
            None
        }
        Err(_) => {
            logging::warn("hardware check: the checks did not finish within the log collection's time budget");
            None
        }
    };
    let mut hardware = match pass {
        Some(pass) => run(pass, actions, &Host { config, identity, in_maintenance }),
        None => Hardware {
            // Nothing ran, and the next check may finish: deferred, so the server asks for the step again.
            actions: requested(actions)
                .map(|action| deferred(action, "The hardware checks did not finish, so nothing was changed."))
                .collect(),
            ..Hardware::default()
        },
    };
    fit(&mut hardware, MAX_HARDWARE_BYTES).then_some(hardware)
}

/// Runs the pass from a file, never inline (IP-1163): it carries [`MACHINE_PROBE`]'s WMI/CIM reads, which CrowdStrike
/// Falcon refuses as SYSTEM PowerShell's `-Command` (see `os_update::run_powershell_file_within`). Its own path,
/// [`config::hardware_check_script_path`], so it never meets the hardware inventory's file.
fn read(since: i64, budget: Duration) -> Result<Pass, String> {
    let output = run_powershell_file_within(&config::hardware_check_script_path(), &script(since), budget).map_err(|e| {
        if timed_out(&e) {
            "the checks took longer than the time budget".to_string()
        } else {
            format!("Windows PowerShell could not be started: {e:#}")
        }
    })?;
    if !output.status.success() {
        return Err(format!("the checks failed: {}", String::from_utf8_lossy(&output.stderr).trim()));
    }
    Ok(parse(&String::from_utf8_lossy(&output.stdout)))
}

/// What this PC is, read the same way by the investigation's pass here and by the hardware inventory
/// (`hardware_inventory.rs`, IP-1135), so there is one set of machine probes rather than two. It leaves `$cs` and
/// `$bios` set for whatever follows, and needs the `Show` function both scripts define first. Plain text, not a
/// `format!` template: it is put into each script as a value, so its braces are single. Read back by
/// [`parse_machine`].
///
/// `BIOS_DESCRIPTION` is what Lenovo puts its marketing model in (`ThinkPad T14 Gen 3`), where `Win32_ComputerSystem.Model`
/// holds the machine type (`21AHS0AB00`); the inventory reports it as the model on a Lenovo, as the NinjaOne Snipe script
/// did. The investigation ignores it.
pub(crate) const MACHINE_PROBE: &str = r#"$cs = Get-CimInstance Win32_ComputerSystem
Show 'MANUFACTURER' $cs.Manufacturer
Show 'MODEL' $cs.Model
Show 'SKU' $cs.SystemSKUNumber
Show 'BASEBOARD' (Get-CimInstance Win32_BaseBoard).Product
$bios = Get-CimInstance Win32_BIOS
Show 'BIOS_VERSION' $bios.SMBIOSBIOSVersion
Show 'BIOS_DESCRIPTION' $bios.Description
if ($bios.ReleaseDate) { Show 'BIOS_DATE' $bios.ReleaseDate.ToString('yyyy-MM-dd') }
"#;

/// The `Show` helper every `KEY=value` pass here defines: prints a line only for a value that is there, with line
/// breaks flattened so one value is one line.
pub(crate) const SHOW_FUNCTION: &str = r#"function Show($name, $value) { if ($null -ne $value -and "$value" -ne '') { Write-Output ("$name=" + ("$value" -replace '[\r\n]+', ' ')) } }
"#;

/// The read-only PowerShell pass, from `since` (epoch seconds, the only interpolation besides fixed
/// numbers). Each line is `KEY=value`; a list is one line per item, `|`-separated with any free text
/// last. It changes nothing: the Windows Update search only searches.
///
/// - WHEA-Logger 1 and 18 carry the CPER record as their one byte-array property (`Properties[1]` for
///   event 1), printed as hex for `cper.rs`.
/// - Kernel-Power 105 is logged at every power-source change, with `AcOnline` and the capacities. It is
///   read for 30 days before `since`, so the shutdowns at the start of the period have one before them.
///   The provider is named because a smart-card driver logs a 105 of its own.
/// - Kernel-General 12 marks each boot: Windows logs a 105 of its own a few seconds into the boot that
///   records a crash, so the join looks before the boot, not before the 41.
/// - `BatteryStaticData` through `Get-WmiObject`: on the HP test laptop `Get-CimInstance` answers it
///   "Generic failure" and the WMI cmdlet reads it.
pub(crate) fn script(since: i64) -> String {
    format!(
        r#"{UTF8_OUTPUT}$ErrorActionPreference = 'SilentlyContinue'
$ProgressPreference = 'SilentlyContinue'
{SHOW_FUNCTION}function Utc($t) {{ $t.ToUniversalTime().ToString('o') }}
$start = [DateTimeOffset]::FromUnixTimeSeconds({since}).UtcDateTime

{MACHINE_PROBE}$os = Get-CimInstance Win32_OperatingSystem
Show 'PRODUCT_TYPE' $os.ProductType
if ($os.LastBootUpTime) {{ Show 'BOOT' (Utc $os.LastBootUpTime) }}

Get-WinEvent -FilterHashtable @{{ LogName = 'System'; ProviderName = 'Microsoft-Windows-WHEA-Logger'; Id = 1, 18; StartTime = $start }} -MaxEvents {MAX_FATAL_ERRORS} | ForEach-Object {{
  $raw = $null
  foreach ($p in $_.Properties) {{ if ($null -eq $raw -and $p.Value -is [byte[]]) {{ $raw = $p.Value }} }}
  if ($raw) {{ Show 'WHEA' ((Utc $_.TimeCreated) + '|' + [BitConverter]::ToString($raw).Replace('-', '')) }}
}}
Get-WinEvent -FilterHashtable @{{ LogName = 'System'; ProviderName = 'Microsoft-Windows-Kernel-Power'; Id = 105; StartTime = $start.AddDays(-30) }} -MaxEvents 2000 | ForEach-Object {{
  $d = @{{}}
  foreach ($p in ([xml]$_.ToXml()).Event.EventData.Data) {{ $d[$p.Name] = $p.'#text' }}
  Show 'POWER' ((Utc $_.TimeCreated) + '|' + $d['AcOnline'] + '|' + $d['RemainingCapacity'] + '|' + $d['FullChargeCapacity'])
}}
Get-WinEvent -FilterHashtable @{{ LogName = 'System'; ProviderName = 'Microsoft-Windows-Kernel-General'; Id = 12; StartTime = $start.AddDays(-1) }} -MaxEvents 2000 | ForEach-Object {{ Show 'BOOTSTART' (Utc $_.TimeCreated) }}
Get-WinEvent -FilterHashtable @{{ LogName = 'System'; Id = 41, 6008; StartTime = $start }} -MaxEvents 1000 |
  Where-Object {{ ($_.Id -eq 41 -and $_.ProviderName -eq 'Microsoft-Windows-Kernel-Power') -or ($_.Id -eq 6008 -and $_.ProviderName -eq 'EventLog') }} |
  ForEach-Object {{ Show 'SHUTDOWN' ((Utc $_.TimeCreated) + '|' + $_.Id) }}
Get-WinEvent -FilterHashtable @{{ LogName = 'System'; ProviderName = 'Microsoft-Windows-MemoryDiagnostics-Results'; Id = 1101, 1102, 1103, 1104, 1201, 1202 }} -MaxEvents 1 |
  ForEach-Object {{ Show 'MEMDIAG' ((Utc $_.TimeCreated) + '|' + $_.Id) }}

$static = Get-WmiObject -Namespace root\wmi -Class BatteryStaticData | Select-Object -First 1
if ($static) {{ Show 'BATTERY_DESIGN' $static.DesignedCapacity }} else {{ Show 'BATTERY_DESIGN' (Get-CimInstance Win32_PortableBattery | Select-Object -First 1).DesignCapacity }}
Show 'BATTERY_FULL' (Get-WmiObject -Namespace root\wmi -Class BatteryFullChargedCapacity | Select-Object -First 1).FullChargedCapacity
Show 'BATTERY_CYCLES' (Get-WmiObject -Namespace root\wmi -Class BatteryCycleCount | Select-Object -First 1).CycleCount

$disks = @(Get-PhysicalDisk)
foreach ($disk in ($disks | Select-Object -First {MAX_DISKS})) {{
  $r = $disk | Get-StorageReliabilityCounter
  Show 'DISK' ("$($disk.BusType)|$($disk.HealthStatus)|$($disk.OperationalStatus -join ',')|$($r.Wear)|$($r.Temperature)|$($r.ReadErrorsUncorrected)|$($r.WriteErrorsUncorrected)|$($r.PowerOnHours)|$($disk.FriendlyName)")
}}
if ($disks.Count -gt 0) {{ Write-Output 'DISKS_READ=1' }}

try {{
  $session = New-Object -ComObject Microsoft.Update.Session
  $result = $session.CreateUpdateSearcher().Search("IsInstalled=0 and Type='Driver' and IsHidden=0")
  foreach ($u in $result.Updates) {{ Show 'DEVICE_UPDATE' ($u.Identity.UpdateID + '|' + $u.DriverClass + '|' + $u.Title) }}
  Write-Output 'DEVICE_UPDATES_SEARCHED=1'
  $searcher = $session.CreateUpdateSearcher()
  $count = $searcher.GetTotalHistoryCount()
  if ($count -gt 0) {{
    # Newest first. Operation 1 is an install; result 2 succeeded, 3 succeeded with errors. A history entry
    # carries no update type (its Categories are empty), so a driver or firmware install is told by the
    # title Windows Update gives them: "<maker> <class> Driver Update (<version>)", firmware included.
    $searcher.QueryHistory(0, [Math]::Min($count, 500)) | Where-Object {{ $_.Operation -eq 1 -and ($_.ResultCode -eq 2 -or $_.ResultCode -eq 3) -and $_.Title -match 'Driver Update|Firmware' }} |
      Select-Object -First {MAX_DEVICE_UPDATES_INSTALLED} |
      # The history's dates are already UTC, with no kind set: ToUniversalTime would shift them.
      ForEach-Object {{ Show 'DEVICE_INSTALLED' ([DateTime]::SpecifyKind($_.Date, 'Utc').ToString('o') + '|' + $_.Title) }}
  }}
}} catch {{ Show 'DEVICE_UPDATES_ERROR' $_.Exception.Message }}
"#
    )
}

/// The text half of the pass, split out so it can be tested against sample output on any host.
pub(crate) fn parse(stdout: &str) -> Pass {
    let all = |key: &'static str| {
        stdout.lines().filter_map(move |line| line.trim().strip_prefix(key)?.strip_prefix('=')).map(str::trim).filter(|v| !v.is_empty())
    };
    let one = |key: &'static str| all(key).next().map(|v| cut(v, MAX_TEXT));
    let number = |key: &'static str| one(key).and_then(|v| v.parse::<u64>().ok());

    let machine = parse_machine(stdout);

    let mut fatal_errors: Vec<FatalError> = all("WHEA")
        .filter_map(|line| {
            let (time, hex) = line.split_once('|')?;
            let (_, occurred_utc) = utc(time)?;
            let record = cper::from_hex(hex).as_deref().and_then(cper::parse);
            Some(match record {
                Some(record) => FatalError { occurred_utc, notify: record.notify, sections: record.sections },
                None => FatalError { occurred_utc, notify: "other", sections: Vec::new() },
            })
        })
        .collect();
    fatal_errors.sort_by(|a, b| a.occurred_utc.cmp(&b.occurred_utc));

    let power: Vec<PowerChange> = all("POWER")
        .filter_map(|line| {
            let mut fields = line.split('|');
            let (at, _) = utc(fields.next()?)?;
            let on_ac = match fields.next()?.to_ascii_lowercase().as_str() {
                "true" => Some(true),
                "false" => Some(false),
                _ => None,
            };
            let remaining = fields.next().and_then(|v| v.parse::<u64>().ok());
            let full = fields.next().and_then(|v| v.parse::<u64>().ok());
            Some(PowerChange { at, on_ac, remaining, full })
        })
        .collect();
    let boots: Vec<i64> = all("BOOTSTART").filter_map(|t| utc(t).map(|(at, _)| at)).collect();
    let shutdown_events: Vec<(i64, String)> = all("SHUTDOWN").filter_map(|line| utc(line.split('|').next()?)).collect();

    let battery = Battery {
        design_mwh: number("BATTERY_DESIGN").filter(|&v| v > 0),
        full_charge_mwh: number("BATTERY_FULL").filter(|&v| v > 0),
        // 0 is what a battery that does not count its cycles reports.
        cycle_count: number("BATTERY_CYCLES").filter(|&v| v > 0),
    };

    let disks: Vec<Disk> = all("DISK")
        .filter_map(|line| {
            let fields: Vec<&str> = line.splitn(9, '|').collect();
            let &[bus, health, operational, wear, temperature, read_errors, write_errors, hours, name] = fields.as_slice() else { return None };
            Some(Disk {
                name: cut(name, MAX_TEXT),
                bus: cut(bus, MAX_TEXT),
                health: cut(health, MAX_TEXT),
                operational: cut(operational, MAX_TEXT),
                wear_percent: wear.parse().ok(),
                temperature_c: temperature.parse().ok().filter(|&t: &i64| t > 0),
                read_errors_uncorrected: read_errors.parse().ok(),
                write_errors_uncorrected: write_errors.parse().ok(),
                power_on_hours: hours.parse().ok(),
            })
        })
        .collect();

    let last_memory_result = all("MEMDIAG").find_map(|line| {
        let (time, id) = line.split_once('|')?;
        let (at, _) = utc(time)?;
        let passed = match id {
            "1101" | "1201" => Some(true),
            "1102" | "1202" => Some(false),
            _ => None,
        };
        Some((at, passed))
    });

    let offered: Vec<OfferedUpdate> = all("DEVICE_UPDATE")
        .filter_map(|line| {
            let mut fields = line.splitn(3, '|');
            let (id, class, title) = (fields.next()?, fields.next()?, fields.next()?);
            crate::os_update::is_update_id(id)
                .then(|| OfferedUpdate { title: cut(title, MAX_TEXT), update_id: id.to_string(), driver_class: cut(class, MAX_TEXT) })
        })
        .take(MAX_DEVICE_UPDATES_OFFERED)
        .collect();
    let mut installed: Vec<(i64, InstalledUpdate)> = all("DEVICE_INSTALLED")
        .filter_map(|line| {
            let (time, title) = line.split_once('|')?;
            let (at, utc) = utc(time)?;
            Some((at, InstalledUpdate { title: cut(title, MAX_TEXT), utc }))
        })
        .collect();
    installed.sort_by(|a, b| b.0.cmp(&a.0));
    installed.truncate(MAX_DEVICE_UPDATES_INSTALLED);
    let boot_epoch = one("BOOT").and_then(|t| utc(&t)).map(|(at, _)| at);
    let searched = one("DEVICE_UPDATES_SEARCHED").is_some();
    let device_updates = searched.then(|| DeviceUpdates {
        offered,
        pending_restart: match (installed.first(), boot_epoch) {
            (Some((at, _)), Some(boot)) => Some(*at > boot),
            (None, Some(_)) => Some(false),
            _ => None,
        },
        last_installed: installed.into_iter().map(|(_, update)| update).collect(),
    });

    let mut shutdowns = join_shutdowns(shutdown_events, &boots, &power);
    shutdowns = newest(shutdowns, MAX_SHUTDOWNS);

    // The event log parts always answer (an empty list is a quiet machine); the others only when read.
    let read_events = stdout.lines().any(|line| line.trim_start().starts_with("PRODUCT_TYPE=") || line.trim_start().starts_with("BOOT="));
    Pass {
        hardware: Hardware {
            machine: (machine != Machine::default()).then_some(machine),
            fatal_errors: read_events.then(|| newest(fatal_errors, MAX_FATAL_ERRORS)),
            shutdowns: read_events.then_some(shutdowns),
            battery: (battery != Battery::default()).then_some(battery),
            disks: one("DISKS_READ").is_some().then_some(disks),
            memory_test: None,
            device_updates,
            actions: Vec::new(),
        },
        product_type: number("PRODUCT_TYPE").map(|v| v as u32),
        boot_epoch,
        last_memory_result,
        device_updates_searched: searched,
        device_updates_error: one("DEVICE_UPDATES_ERROR"),
    }
}

/// The [`MACHINE_PROBE`] half of a pass's output. Shared with `hardware_inventory`, which reads the same lines.
pub(crate) fn parse_machine(stdout: &str) -> Machine {
    let one = |key: &str| line_value(stdout, key).map(|v| cut(v, MAX_TEXT));
    let manufacturer = one("MANUFACTURER");
    let model = one("MODEL");
    let sku = one("SKU");
    let baseboard = one("BASEBOARD");
    Machine {
        board: board_for(manufacturer.as_deref(), model.as_deref(), sku.as_deref(), baseboard.as_deref()),
        manufacturer,
        model,
        sku,
        bios_version: one("BIOS_VERSION"),
        bios_date: one("BIOS_DATE"),
    }
}

/// The first non-empty value of `KEY=value` in a pass's output, trimmed.
pub(crate) fn line_value<'a>(stdout: &'a str, key: &str) -> Option<&'a str> {
    stdout.lines().filter_map(|line| line.trim().strip_prefix(key)?.strip_prefix('=')).map(str::trim).find(|v| !v.is_empty())
}

/// What a maker's BIOS catalog is keyed on: HP's baseboard product (`8DEA`), Lenovo's four-character
/// machine type (the start of `Win32_ComputerSystem.Model`, `21BR` from `21BRS0AB00`), and Dell's
/// `SystemSKUNumber`. Anyone else gets the baseboard product, for what it is worth.
pub(crate) fn board_for(manufacturer: Option<&str>, model: Option<&str>, sku: Option<&str>, baseboard: Option<&str>) -> Option<String> {
    let maker = manufacturer.unwrap_or("").to_ascii_lowercase();
    let board = if maker.contains("lenovo") {
        model.map(|m| m.chars().take(4).collect::<String>()).filter(|m| m.len() == 4 && m.chars().all(|c| c.is_ascii_alphanumeric()))
    } else if maker.contains("dell") {
        sku.map(str::to_string)
    } else {
        baseboard.map(str::to_string)
    };
    board.filter(|b| !b.is_empty())
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
struct PowerChange {
    at: i64,
    on_ac: Option<bool>,
    remaining: Option<u64>,
    full: Option<u64>,
}

/// Joins each unexpected shutdown to the power source before it. A crash leaves both a Kernel-Power 41
/// and an EventLog 6008, seconds apart in the same boot, so one boot is one shutdown. Each is anchored to
/// the boot that logged it (the latest Kernel-General 12 in the ten minutes before), and the last
/// power-source change before that boot gives `onAc` and the charge. Oldest first.
fn join_shutdowns(mut events: Vec<(i64, String)>, boots: &[i64], power: &[PowerChange]) -> Vec<Shutdown> {
    events.sort_by_key(|(at, _)| *at);
    let mut kept: Vec<(i64, i64, Shutdown)> = Vec::new();
    for (at, occurred_utc) in events {
        let anchor = boots.iter().copied().filter(|boot| *boot <= at && at - boot <= 600).max().unwrap_or(at);
        if kept.last().is_some_and(|(last_at, last_anchor, _)| *last_anchor == anchor || at - last_at <= 120) {
            continue;
        }
        let before = power.iter().filter(|change| change.at < anchor).max_by_key(|change| change.at);
        let charge_percent = before.and_then(|change| match (change.remaining, change.full) {
            (Some(remaining), Some(full)) if full > 0 => Some((remaining * 100 / full).min(100) as u8),
            _ => None,
        });
        kept.push((at, anchor, Shutdown { occurred_utc, on_ac: before.and_then(|change| change.on_ac), charge_percent }));
    }
    kept.into_iter().map(|(_, _, shutdown)| shutdown).collect()
}

/// The last `max` of an oldest-first list.
fn newest<T>(mut items: Vec<T>, max: usize) -> Vec<T> {
    let excess = items.len().saturating_sub(max);
    items.drain(..excess);
    items
}

/// What the actions need from the machine, behind a trait so the gating is tested without one.
trait Machinery {
    fn now(&self) -> i64;
    fn is_server(&self, pass: &Pass) -> bool;
    /// `(on mains, battery percent)`; percent `None` when there is no battery.
    fn power(&self) -> Option<(bool, Option<u8>)>;
    fn memory_test_state(&self) -> MemoryTestState;
    fn save_memory_test_state(&self, state: &MemoryTestState);
    fn schedule_memory_test(&self) -> anyhow::Result<()>;
    fn install_device_updates(&self, ids: &[&str]) -> anyhow::Result<crate::os_update::InstallOutcome>;
    /// Runs [`SYSTEM_REPAIR_SCRIPT`] and returns what it printed.
    fn repair_system(&self) -> anyhow::Result<String>;
    /// [`crate::repair_install::request`].
    fn request_repair_install(&self) -> Result<(), &'static str>;
    /// [`crate::maker_bios::install`]: the outcome and what to say.
    fn install_maker_bios(&self, board: &str, installed_bios: &str) -> (&'static str, String);
    /// [`crate::disk_cleanup::run_requested`]: the outcome word and its detail.
    fn clean_up_disk(&self) -> (&'static str, String);
    /// [`crate::falcon_uninstall::run`]: the outcome word and its detail.
    fn uninstall_falcon(&self) -> (&'static str, String);
    /// [`crate::feature_update::running`]: a feature upgrade, or `feature_repair`'s repair (which runs DISM), holds the worker.
    fn feature_upgrade_work_running(&self) -> bool;
}

/// Set while the `system-repair` action runs DISM and SFC, so `feature_repair` does not start its own DISM beside it
/// (`feature_repair::Facts::system_repair_running`). The other direction is the action's own check of
/// [`Machinery::feature_upgrade_work_running`]. Today both start on the service thread, one after the other, so they
/// could not overlap anyway; this keeps it so if either moves.
static SYSTEM_REPAIR_RUNNING: std::sync::atomic::AtomicBool = std::sync::atomic::AtomicBool::new(false);

/// Whether the `system-repair` action is running.
pub(crate) fn system_repair_running() -> bool {
    SYSTEM_REPAIR_RUNNING.load(std::sync::atomic::Ordering::SeqCst)
}

/// Marks the action as running until dropped, a panic included.
struct SystemRepairRunning;

impl SystemRepairRunning {
    fn start() -> Self {
        SYSTEM_REPAIR_RUNNING.store(true, std::sync::atomic::Ordering::SeqCst);
        SystemRepairRunning
    }
}

impl Drop for SystemRepairRunning {
    fn drop(&mut self) {
        SYSTEM_REPAIR_RUNNING.store(false, std::sync::atomic::Ordering::SeqCst);
    }
}

/// The requested actions this agent knows, each once.
fn requested(actions: &[String]) -> impl Iterator<Item = &'static str> + '_ {
    let mut seen = Vec::new();
    actions.iter().filter_map(move |action| {
        let known = [MEMORY_TEST, DEVICE_UPDATES, MAKER_BIOS, SYSTEM_REPAIR, REPAIR_INSTALL, DISK_CLEANUP, FALCON_UNINSTALL].into_iter().find(|known| *known == action.as_str());
        if known.is_none() {
            logging::info(&format!("hardware check: ignoring an action this agent does not know: {}", cut(action, 60)));
        }
        let known = known.filter(|known| !seen.contains(known))?;
        seen.push(known);
        Some(known)
    })
}

fn result(action: &str, outcome: &'static str, detail: &str) -> ActionResult {
    logging::info(&format!("hardware check: {action} {outcome}: {detail}"));
    ActionResult { action: action.to_string(), outcome, detail: Some(cut(detail, MAX_TEXT)) }
}

fn skipped(action: &str, detail: &str) -> ActionResult {
    result(action, "skipped", detail)
}

/// Held back for a reason that passes, such as running on battery: the server does not count the step as tried and asks
/// for it again (`DeviceRepairLadder.MaxAttempts`), where `skipped` is for what retrying would not change.
fn deferred(action: &str, detail: &str) -> ActionResult {
    result(action, "deferred", detail)
}

/// Runs the actions against the pass and fills in what depends on them: the memory test's state and
/// whether a device update is waiting for a restart.
fn run(mut pass: Pass, actions: &[String], machine: &dyn Machinery) -> Hardware {
    let mut results = Vec::new();
    let mut restart_needed = false;
    for action in requested(actions) {
        results.push(match action {
            MEMORY_TEST => memory_test(&pass, machine),
            MAKER_BIOS => maker_bios(&pass, machine),
            SYSTEM_REPAIR => system_repair(&pass, machine),
            REPAIR_INSTALL => repair_install(&pass, machine),
            DISK_CLEANUP => {
                let (outcome, detail) = machine.clean_up_disk();
                result(DISK_CLEANUP, outcome, &detail)
            }
            FALCON_UNINSTALL => falcon_uninstall(&pass, machine),
            _ => {
                let (result, needs_restart) = device_updates(&pass, machine);
                restart_needed |= needs_restart;
                result
            }
        });
    }

    let state = machine.memory_test_state();
    let now = machine.now();
    let last_result = pass.last_memory_result.map(|(at, _)| at);
    let scheduled = state.pending(now, pass.boot_epoch, last_result) || state.unfinished(pass.boot_epoch, last_result);
    let memory_test = MemoryTest {
        scheduled_utc: scheduled.then(|| state.scheduled_at.and_then(format_utc)).flatten(),
        last_run_utc: pass.last_memory_result.and_then(|(at, _)| format_utc(at)),
        passed: pass.last_memory_result.and_then(|(_, passed)| passed),
    };
    pass.hardware.memory_test = (memory_test != MemoryTest::default()).then_some(memory_test);
    if restart_needed {
        if let Some(updates) = pass.hardware.device_updates.as_mut() {
            updates.pending_restart = Some(true);
        }
    }
    pass.hardware.actions = results;
    pass.hardware
}

fn memory_test(pass: &Pass, machine: &dyn Machinery) -> ActionResult {
    let now = machine.now();
    if machine.is_server(pass) {
        return skipped(MEMORY_TEST, "This is a Windows Server: Kintsugi schedules nothing for a server's restart.");
    }
    if let Some((at, _)) = pass.last_memory_result.filter(|(at, _)| now - at < RECENT_TEST_SECS) {
        return skipped(MEMORY_TEST, &format!("Windows Memory Diagnostic already ran on {}.", day(at)));
    }
    let mut state = machine.memory_test_state();
    let last_result = pass.last_memory_result.map(|(at, _)| at);
    if state.pending(now, pass.boot_epoch, last_result) {
        return skipped(MEMORY_TEST, &format!("A memory test is already scheduled (since {}).", day(state.scheduled_at.unwrap_or(now))));
    }
    if state.unfinished(pass.boot_epoch, last_result) {
        let at = day(state.scheduled_at.unwrap_or(now));
        return skipped(MEMORY_TEST, &format!("The last memory test ({at}) left no result after the restart, so Kintsugi will not schedule another."));
    }
    match machine.schedule_memory_test() {
        Ok(()) => {
            state = MemoryTestState { scheduled_at: Some(now), notified: false };
            machine.save_memory_test_state(&state);
            result(
                MEMORY_TEST,
                "done",
                "Windows Memory Diagnostic will run at the next restart (one pass, about 15 minutes). Some computers switch off when it ends.",
            )
        }
        Err(err) => result(MEMORY_TEST, "failed", &format!("Could not schedule the memory test: {err:#}")),
    }
}

/// The driver and firmware install, and whether what it installed needs a restart to finish.
fn device_updates(pass: &Pass, machine: &dyn Machinery) -> (ActionResult, bool) {
    if machine.is_server(pass) {
        return (skipped(DEVICE_UPDATES, "This is a Windows Server: Kintsugi installs no driver or firmware update on a server."), false);
    }
    let Some(updates) = pass.hardware.device_updates.as_ref().filter(|_| pass.device_updates_searched) else {
        let why = pass.device_updates_error.as_deref().unwrap_or("the search did not run");
        return (result(DEVICE_UPDATES, "failed", &format!("Could not ask Windows Update for driver updates: {why}")), false);
    };
    if updates.offered.is_empty() {
        return (skipped(DEVICE_UPDATES, "Windows Update offers no driver or firmware update for this device."), false);
    }
    if let Err(reason) = power_allows_device_updates(machine.power()) {
        return (deferred(DEVICE_UPDATES, &reason), false);
    }
    let ids: Vec<&str> = updates.offered.iter().map(|offer| offer.update_id.as_str()).collect();
    let titles = updates.offered.iter().map(|offer| offer.title.as_str()).collect::<Vec<_>>().join(", ");
    match machine.install_device_updates(&ids) {
        Ok(outcome) if outcome.reboot_required => {
            (result(DEVICE_UPDATES, "done", &format!("Installed {titles}. Windows finishes them at the next restart.")), true)
        }
        Ok(_) => (result(DEVICE_UPDATES, "done", &format!("Installed {titles}.")), false),
        Err(err) => (result(DEVICE_UPDATES, "failed", &format!("Installing {titles} failed: {err:#}")), false),
    }
}

/// DISM, SFC and the disk scan. Only on mains power: on a laptop that may be crashing already, an hour of
/// disk and processor work on battery is the likeliest way to make it run flat part-way through.
fn system_repair(pass: &Pass, machine: &dyn Machinery) -> ActionResult {
    if machine.is_server(pass) {
        return skipped(SYSTEM_REPAIR, "This is a Windows Server: Kintsugi repairs no server's system files by itself.");
    }
    match machine.power() {
        Some((true, _)) => {}
        Some((false, _)) => return deferred(SYSTEM_REPAIR, "This computer is running on battery."),
        None => return deferred(SYSTEM_REPAIR, "Windows could not say whether this computer is on mains power."),
    }
    // Two DISM runs must not overlap. Deferred, so the server asks again rather than count the step as tried.
    if machine.feature_upgrade_work_running() {
        return deferred(
            SYSTEM_REPAIR,
            "A Windows feature upgrade, or Kintsugi's repair of Windows' upgrade check (which runs DISM), is running; the system repair waits for it.",
        );
    }
    let _running = SystemRepairRunning::start();
    match machine.repair_system() {
        Ok(stdout) => {
            let (outcome, detail) = system_repair_outcome(&stdout);
            result(SYSTEM_REPAIR, outcome, &detail)
        }
        Err(err) => result(SYSTEM_REPAIR, "failed", &format!("Could not run the system repair: {err:#}")),
    }
}

/// What the system repair's lines say, in words. `done` once DISM itself succeeded (0, or 3010 for "a
/// restart finishes it"): it is the repair, and SFC and the scan read best after it. SFC's exit code is
/// reported as it is, because Microsoft documents none of them.
pub(crate) fn system_repair_outcome(stdout: &str) -> (&'static str, String) {
    let value = |key: &str| stdout.lines().find_map(|line| line.trim().strip_prefix(key)?.strip_prefix('=')).map(str::trim);
    let dism = value("DISM").unwrap_or("did not run");
    let sfc = value("SFC").unwrap_or("did not run");
    let scan = match (value("SCAN"), value("DIRTY")) {
        (Some("NoErrorsFound"), _) => "found no errors".to_string(),
        (Some(found), Some("0")) => format!("found {found}, so Windows fixes the disk at the next restart"),
        (Some(found), Some(code)) => format!("found {found}, and marking the disk for a check at the next restart failed ({code})"),
        (Some(found), None) => found.to_string(),
        (None, _) => "did not run".to_string(),
    };
    let detail = format!("DISM {}; SFC {}; disk scan {scan}", describe_code(dism), describe_code(sfc));
    let outcome = if matches!(dism, "0" | "3010") { "done" } else { "failed" };
    (outcome, detail)
}

/// Runs [`SYSTEM_REPAIR_SCRIPT`] under [`SYSTEM_REPAIR_BUDGET`] and returns what it printed.
fn system_repair_output() -> anyhow::Result<String> {
    let output = run_powershell_within(&format!("{UTF8_OUTPUT}{SYSTEM_REPAIR_SCRIPT}"), SYSTEM_REPAIR_BUDGET)?;
    Ok(String::from_utf8_lossy(&output.stdout).into_owned())
}

/// The system repair for another caller, `feature_repair` (a broken compatibility appraiser): the same script, budget and
/// reading, returning [`system_repair_outcome`]'s `done` or `failed` and its words. The caller holds its own power and
/// server rules; this only runs it.
pub(crate) fn run_system_repair() -> anyhow::Result<(&'static str, String)> {
    Ok(system_repair_outcome(&system_repair_output()?))
}

fn describe_code(value: &str) -> String {
    match value.parse::<i64>() {
        Ok(0) => "finished".to_string(),
        Ok(3010) => "finished (a restart completes it)".to_string(),
        Ok(code) => format!("exit code {code}"),
        Err(_) => value.to_string(),
    }
}

/// The maker's BIOS, staged for the next restart. On the device-updates power rule, because it is the same kind of
/// change: a firmware flash that loses power part-way can leave the machine unable to start.
fn maker_bios(pass: &Pass, machine: &dyn Machinery) -> ActionResult {
    if machine.is_server(pass) {
        return skipped(MAKER_BIOS, "This is a Windows Server: Kintsugi installs no BIOS on a server.");
    }
    let Some((board, bios)) = pass.hardware.machine.as_ref().and_then(|m| Some((m.board.as_deref()?, m.bios_version.as_deref()?))) else {
        return skipped(MAKER_BIOS, "The hardware check could not read this PC's board or BIOS version.");
    };
    // On battery or with the power unknown the step has not had its chance yet: the server asks again.
    if let Err(reason) = power_allows_device_updates(machine.power()) {
        return deferred(MAKER_BIOS, &reason);
    }
    let (outcome, detail) = machine.install_maker_bios(board, bios);
    result(MAKER_BIOS, outcome, &detail)
}

/// Asks for an in-place repair install. Whether it can run (media, space, mains power) is `repair_install`'s
/// to find out after this check-in, and its outcome reaches the server with the next investigation.
fn repair_install(pass: &Pass, machine: &dyn Machinery) -> ActionResult {
    if machine.is_server(pass) {
        return skipped(REPAIR_INSTALL, "This is a Windows Server: Kintsugi reinstalls no server's Windows by itself.");
    }
    match machine.request_repair_install() {
        Ok(()) => result(
            REPAIR_INSTALL,
            "done",
            "It starts after this check-in on mains power from Kintsugi's Windows ISO, takes an hour or two, and finishes at a restart.",
        ),
        // One already wanted, running or staged is the step under way, so it counts as done: asking again would add nothing.
        Err(why) => result(REPAIR_INSTALL, "done", why),
    }
}

/// The CrowdStrike repair route's uninstall (IP-1342, `falcon_uninstall.rs`). An administrator's click on one PC, sent on a
/// log-collection request of its own, after the server switched uninstall protection off for that host. Never on a server,
/// which Kintsugi reinstalls no Windows on either.
fn falcon_uninstall(pass: &Pass, machine: &dyn Machinery) -> ActionResult {
    if machine.is_server(pass) {
        return skipped(FALCON_UNINSTALL, "This is a Windows Server: Kintsugi removes no server's CrowdStrike for a repair install.");
    }
    let (outcome, detail) = machine.uninstall_falcon();
    result(FALCON_UNINSTALL, outcome, &detail)
}

/// Device updates go on only with mains power and, with a battery, at least
/// [`MIN_DEVICE_UPDATE_CHARGE`]: a firmware capsule that loses power part-way can leave the machine
/// unable to start, and the same rule for every driver keeps it one rule.
fn power_allows_device_updates(power: Option<(bool, Option<u8>)>) -> Result<(), String> {
    match power {
        None => Err("Windows could not say whether this computer is on mains power.".to_string()),
        Some((false, _)) => Err("This computer is running on battery.".to_string()),
        Some((true, Some(percent))) if percent < MIN_DEVICE_UPDATE_CHARGE => {
            Err(format!("The battery is at {percent}%, below the {MIN_DEVICE_UPDATE_CHARGE}% a device update needs."))
        }
        Some((true, _)) => Ok(()),
    }
}

/// The memory test this agent scheduled, kept in the state directory so a second request does not
/// schedule it twice and the tray is told once.
#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct MemoryTestState {
    #[serde(default)]
    pub scheduled_at: Option<i64>,
    #[serde(default)]
    pub notified: bool,
}

impl MemoryTestState {
    /// Whether the scheduled test is still waiting: scheduled recently, with no restart and no result since.
    fn pending(&self, now: i64, boot_epoch: Option<i64>, last_result: Option<i64>) -> bool {
        self.scheduled_at.is_some_and(|at| {
            now - at < SCHEDULE_VALID_SECS && boot_epoch.is_none_or(|boot| boot < at) && last_result.is_none_or(|result| result < at)
        })
    }

    /// Whether the scheduled test has had its restart and left no result. On the HP ProBook 4 G1i, both
    /// this agent's test and `mdsched.exe`'s switched the machine off with nothing logged, so another test
    /// would only switch it off again: the state is kept for good, and only a newer result clears it.
    fn unfinished(&self, boot_epoch: Option<i64>, last_result: Option<i64>) -> bool {
        self.scheduled_at.is_some_and(|at| boot_epoch.is_some_and(|boot| boot > at) && last_result.is_none_or(|result| result < at))
    }

    fn load(path: &Path) -> Self {
        std::fs::read_to_string(path).ok().and_then(|text| serde_json::from_str(&text).ok()).unwrap_or_default()
    }

    fn save(&self, path: &Path) {
        if let Err(err) = serde_json::to_string(self).map_err(anyhow::Error::from).and_then(|json| Ok(std::fs::write(path, json)?)) {
            logging::warn(&format!("hardware check: could not save {}: {err:#}", path.display()));
        }
    }
}

/// Guards the state file: the check-in thread writes it when scheduling, the restart worker when the tray
/// has been told.
static STATE_LOCK: Mutex<()> = Mutex::new(());

/// The tray balloon for a memory test this agent scheduled, once: answered to the tray's restart-prompt
/// poll (`restart_watch::answer`) and marked as told. Nothing once the machine has restarted since, since
/// the test has then run or been lost.
pub fn take_notice() -> Option<crate::restart_prompt::Notice> {
    let _guard = STATE_LOCK.lock().unwrap_or_else(|poisoned| poisoned.into_inner());
    let path = config::memory_test_state_path();
    let mut state = MemoryTestState::load(&path);
    if state.notified || !state.pending(now_epoch(), Some(boot_epoch()), None) {
        return None;
    }
    state.notified = true;
    state.save(&path);
    logging::info("hardware check: telling the person a memory test will run at the next restart");
    Some(crate::restart_prompt::Notice { title: NOTICE_TITLE.to_string(), text: NOTICE_TEXT.to_string(), popup: None, kind: None })
}

fn now_epoch() -> i64 {
    std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH).map(|d| d.as_secs() as i64).unwrap_or(0)
}

/// When Windows last started, from the tick count (which counts time asleep too).
fn boot_epoch() -> i64 {
    // SAFETY: no arguments, no failure.
    let up = unsafe { windows_sys::Win32::System::SystemInformation::GetTickCount64() } / 1000;
    now_epoch() - up as i64
}

/// The real machine, what `maker-bios` needs to reach Kintsugi, and the check-in answer's `in_maintenance`, which only
/// the clean-up reads.
struct Host<'a> {
    config: &'a crate::config::Config,
    identity: Option<&'a crate::identity::AgentIdentity>,
    in_maintenance: bool,
}

impl Machinery for Host<'_> {
    fn now(&self) -> i64 {
        now_epoch()
    }

    fn is_server(&self, pass: &Pass) -> bool {
        // The pass's own WMI reading when it has one, through the same rule; otherwise the registry's (IP-1128).
        match pass.product_type {
            Some(product_type) => crate::system_info::is_server_product_type(product_type),
            None => crate::system_info::is_server(),
        }
    }

    fn power(&self) -> Option<(bool, Option<u8>)> {
        use windows_sys::Win32::System::Power::{GetSystemPowerStatus, SYSTEM_POWER_STATUS};
        // SAFETY: an all-zero SYSTEM_POWER_STATUS is a valid value, and the call fills it in.
        let mut status: SYSTEM_POWER_STATUS = unsafe { std::mem::zeroed() };
        if unsafe { GetSystemPowerStatus(&mut status) } == 0 || status.ACLineStatus == 255 {
            return None;
        }
        // BatteryFlag bit 128 is "no system battery"; 255 in either battery field is "unknown".
        let percent = if status.BatteryFlag != 255 && status.BatteryFlag & 128 != 0 {
            None
        } else if status.BatteryFlag == 255 || status.BatteryLifePercent == 255 {
            return None;
        } else {
            Some(status.BatteryLifePercent)
        };
        Some((status.ACLineStatus == 1, percent))
    }

    fn memory_test_state(&self) -> MemoryTestState {
        MemoryTestState::load(&config::memory_test_state_path())
    }

    fn save_memory_test_state(&self, state: &MemoryTestState) {
        let _guard = STATE_LOCK.lock().unwrap_or_else(|poisoned| poisoned.into_inner());
        state.save(&config::memory_test_state_path());
    }

    /// `bcdedit /bootsequence {memdiag}` is the one-shot that `mdsched.exe` sets: the next boot runs the
    /// memory test and the one after is Windows again. The pass count goes first and may fail; without it
    /// the test runs Windows' default of two passes, which only takes longer.
    fn schedule_memory_test(&self) -> anyhow::Result<()> {
        if let Err(err) = bcdedit(&["/set", "{memdiag}", "passcount", "1"]) {
            logging::warn(&format!("hardware check: could not set the memory test to one pass: {err:#}"));
        }
        bcdedit(&["/bootsequence", "{memdiag}"])
    }

    fn install_device_updates(&self, ids: &[&str]) -> anyhow::Result<crate::os_update::InstallOutcome> {
        crate::os_update::install_device_updates(ids)
    }

    fn repair_system(&self) -> anyhow::Result<String> {
        logging::info("hardware check: running the system repair (DISM, SFC, disk scan)");
        system_repair_output()
    }

    fn request_repair_install(&self) -> Result<(), &'static str> {
        crate::repair_install::request()
    }

    fn feature_upgrade_work_running(&self) -> bool {
        crate::feature_update::running()
    }

    fn install_maker_bios(&self, board: &str, installed_bios: &str) -> (&'static str, String) {
        match self.identity {
            Some(identity) => crate::maker_bios::install(self.config, identity, board, installed_bios),
            None => ("skipped", "This agent has no identity yet, so it cannot check Kintsugi's signature on a BIOS package.".to_string()),
        }
    }

    fn clean_up_disk(&self) -> (&'static str, String) {
        crate::disk_cleanup::run_requested(self.in_maintenance)
    }

    fn uninstall_falcon(&self) -> (&'static str, String) {
        crate::falcon_uninstall::run()
    }
}

/// bcdedit from System32 by full path, fixed arguments only.
fn bcdedit(args: &[&str]) -> anyhow::Result<()> {
    let system_root = std::env::var("SystemRoot").unwrap_or_else(|_| r"C:\Windows".to_string());
    let program = Path::new(&system_root).join("System32").join("bcdedit.exe");
    let output = std::process::Command::new(&program).args(args).output()?;
    if !output.status.success() {
        anyhow::bail!(
            "bcdedit {} exited with {}: {}{}",
            args.join(" "),
            output.status,
            String::from_utf8_lossy(&output.stdout).trim(),
            String::from_utf8_lossy(&output.stderr).trim()
        );
    }
    Ok(())
}

/// Holds `hardware` under `max` serialized bytes by dropping the oldest fatal error or shutdown, one at a
/// time. False when even with both lists empty it does not fit, so the object is not sent at all.
fn fit(hardware: &mut Hardware, max: usize) -> bool {
    loop {
        if serde_json::to_vec(hardware).map(|json| json.len()).unwrap_or(usize::MAX) <= max {
            return true;
        }
        let oldest_fatal = hardware.fatal_errors.as_ref().and_then(|list| list.first()).map(|e| e.occurred_utc.clone());
        let oldest_shutdown = hardware.shutdowns.as_ref().and_then(|list| list.first()).map(|s| s.occurred_utc.clone());
        match (oldest_fatal, oldest_shutdown) {
            (Some(fatal), Some(shutdown)) if shutdown < fatal => drop_first(&mut hardware.shutdowns),
            (Some(_), _) => drop_first(&mut hardware.fatal_errors),
            (None, Some(_)) => drop_first(&mut hardware.shutdowns),
            (None, None) => {
                logging::warn("hardware check: the hardware report is over its size cap even without its lists; not sending it");
                return false;
            }
        }
    }
}

fn drop_first<T>(list: &mut Option<Vec<T>>) {
    if let Some(list) = list.as_mut() {
        list.remove(0);
    }
}

/// RFC 3339 text to epoch seconds and whole-second UTC text.
fn utc(text: &str) -> Option<(i64, String)> {
    let time = OffsetDateTime::parse(text.trim(), &Rfc3339).ok()?;
    let at = time.unix_timestamp();
    Some((at, format_utc(at)?))
}

fn format_utc(at: i64) -> Option<String> {
    OffsetDateTime::from_unix_timestamp(at).ok()?.format(&Rfc3339).ok()
}

/// `YYYY-MM-DD` for a sentence.
fn day(at: i64) -> String {
    format_utc(at).map(|text| text[..10].to_string()).unwrap_or_default()
}

fn cut(text: &str, max: usize) -> String {
    text.trim().chars().take(max).collect()
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::cell::RefCell;

    /// What the pass printed on the HP test laptop (30 Nov 2026), trimmed, with one WHEA record put back
    /// together from the zeroed fixture and the disk's name kept.
    fn hp_output() -> String {
        let hex: String = include_bytes!("../tests/fixtures/cper/hp-boot-firmware-2026-11-09.bin").iter().map(|b| format!("{b:02X}")).collect();
        format!(
            "MANUFACTURER=HP\nMODEL=HP ProBook 4 G1i 14 inch Notebook AI PC\nSKU=AT6F7AV\nBASEBOARD=8DEA\n\
             BIOS_VERSION=X72 Ver. 01.05.04\nBIOS_DATE=2026-08-13\nPRODUCT_TYPE=1\nBOOT=2026-11-20T04:54:19.5000000Z\n\
             WHEA=2026-11-09T07:02:49.7423040Z|{hex}\n\
             POWER=2026-11-09T07:02:34.0000000Z|false|0|0\n\
             POWER=2026-11-09T06:25:05.0000000Z|false|43795|49122\n\
             POWER=2026-10-28T09:57:44.0000000Z|true|25140|49076\n\
             BOOTSTART=2026-11-09T07:02:26.0000000Z\nBOOTSTART=2026-11-03T19:23:45.0000000Z\n\
             SHUTDOWN=2026-11-09T07:02:39.7450371Z|6008\nSHUTDOWN=2026-11-09T07:02:32.8074791Z|41\n\
             SHUTDOWN=2026-11-03T19:24:02.0198542Z|6008\nSHUTDOWN=2026-11-03T19:23:54.9773382Z|41\n\
             BATTERY_DESIGN=56047\nBATTERY_FULL=48925\nBATTERY_CYCLES=39\n\
             DISK=NVMe|Healthy|OK|0|44||||SK hynix BC901 HFS512GEJ9X108N\nDISK=USB|Healthy|OK|0|0||||General UDisk\nDISKS_READ=1\n\
             DEVICE_UPDATE=0b3766e9-ec4b-4e0a-9a60-ac17f5936b19|OtherHardware|Intel SoftwareComponent Driver Update (1.0.0.265)\n\
             DEVICE_UPDATE=b59d36a2-a239-48bb-bb03-a204282a387d|OtherHardware|HP Inc. System Driver Update (1.88.4838.0)\n\
             DEVICE_UPDATES_SEARCHED=1\n\
             DEVICE_INSTALLED=2026-11-06T06:00:51.0000000Z|Microsoft Corporation AudioProcessingObject Driver Update (1.0.4.55794)\n\
             DEVICE_INSTALLED=2026-11-04T06:01:13.0000000Z|ASIX Net Driver Update (4.22.1.0)\n\
             DEVICE_INSTALLED=2026-11-04T06:01:12.0000000Z|Intel Corporation ComputeAccelerator Driver Update (32.0.100.4841)\n\
             DEVICE_INSTALLED=2026-11-04T06:01:07.0000000Z|ASIX Net Driver Update (4.20.2.0)\n\
             DEVICE_INSTALLED=2026-09-16T07:47:38.0000000Z|HP Firmware Driver Update (1.5.4.0)\n\
             DEVICE_INSTALLED=2026-09-16T07:47:36.0000000Z|HP Development Company, L.P. Keyboard Driver Update (8.10.52.511)\n"
        )
    }

    /// IP-1163: the pass carries `MACHINE_PROBE`, which Falcon blocks on SYSTEM PowerShell's command line, so `read` runs
    /// it from a file of its own in the state directory and the command carries only that file's path.
    #[test]
    fn read_runs_the_pass_from_its_own_file_never_inline() {
        use crate::os_update::{powershell_file_command, write_powershell_file, POWERSHELL};
        let path = config::hardware_check_script_path();
        let state = config::hardware_inventory_state_path().to_string_lossy().into_owned();
        let in_state_dir = state.strip_suffix("hardware-inventory.json").unwrap().to_string() + "hardware-check.ps1";
        assert_eq!(path.to_string_lossy(), in_state_dir, "in the agent's state directory");
        assert_ne!(path, config::hardware_inventory_script_path(), "never the hardware inventory's file");

        let command = powershell_file_command(&path);
        assert_eq!(command.get_program(), POWERSHELL);
        let args: Vec<String> = command.get_args().map(|arg| arg.to_string_lossy().into_owned()).collect();
        assert_eq!(args, ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", &path.to_string_lossy()]);
        for inline in ["-Command", "-EncodedCommand", "-c", "-ec", "-enc", "-e"] {
            assert!(!args.iter().any(|arg| arg.eq_ignore_ascii_case(inline)), "{inline}");
        }
        assert!(!args.iter().any(|arg| arg.contains("Get-CimInstance")), "no script text on the command line");

        // And `read` is the one that launches it: its body calls the file runner with this path and never the inline one.
        // A source check, because `read` itself spawns PowerShell and cannot run under Wine or on a CI runner's terms.
        let source = include_str!("hardware_check.rs").replace("\r\n", "\n");
        let start = source.find("\nfn read(since: i64, budget: Duration)").expect("read is where it was");
        let body = &source[start..start + source[start..].find("\n}\n").unwrap()];
        assert!(body.contains("run_powershell_file_within(&config::hardware_check_script_path(), &script(since), budget)"), "{body}");
        assert!(!body.contains("run_powershell_within("), "{body}");

        // What it writes: the BOM, then the pass unchanged, which still starts with the UTF-8 output line.
        let file = std::env::temp_dir().join(format!("kintsugi-hardware-check-test-{}.ps1", std::process::id()));
        write_powershell_file(&file, &script(1_700_000_000)).unwrap();
        let bytes = std::fs::read(&file).unwrap();
        let _ = std::fs::remove_file(&file);
        assert_eq!(&bytes[..3], &[0xEF, 0xBB, 0xBF]);
        assert!(bytes[3..].starts_with(UTF8_OUTPUT.as_bytes()));
        assert_eq!(&bytes[3..], script(1_700_000_000).as_bytes());
    }

    #[test]
    fn the_hp_laptops_pass_reads_as_the_report_the_server_expects() {
        let pass = parse(&hp_output());
        let json = serde_json::to_value(&pass.hardware).unwrap();

        assert_eq!(
            json["machine"],
            serde_json::json!({ "manufacturer": "HP", "model": "HP ProBook 4 G1i 14 inch Notebook AI PC", "sku": "AT6F7AV", "board": "8DEA", "biosVersion": "X72 Ver. 01.05.04", "biosDate": "2026-08-13" })
        );
        assert_eq!(json["fatalErrors"][0]["occurredUtc"], "2026-11-09T07:02:49Z");
        assert_eq!(json["fatalErrors"][0]["notify"], "BOOT");
        assert_eq!(json["fatalErrors"][0]["sections"].as_array().unwrap().len(), 6);
        assert_eq!(json["fatalErrors"][0]["sections"][0], serde_json::json!({ "kind": "firmware-crashlog", "severity": "fatal" }));
        assert_eq!(
            json["shutdowns"],
            serde_json::json!([
                { "occurredUtc": "2026-11-03T19:23:54Z", "onAc": true, "chargePercent": 51 },
                { "occurredUtc": "2026-11-09T07:02:32Z", "onAc": false, "chargePercent": 89 },
            ])
        );
        assert_eq!(json["battery"], serde_json::json!({ "designMwh": 56047, "fullChargeMwh": 48925, "cycleCount": 39 }));
        assert_eq!(
            json["disks"][0],
            serde_json::json!({ "name": "SK hynix BC901 HFS512GEJ9X108N", "bus": "NVMe", "health": "Healthy", "operational": "OK", "wearPercent": 0, "temperatureC": 44 })
        );
        assert_eq!(
            json["deviceUpdates"]["offered"],
            serde_json::json!([
                { "title": "Intel SoftwareComponent Driver Update (1.0.0.265)", "updateId": "0b3766e9-ec4b-4e0a-9a60-ac17f5936b19", "driverClass": "OtherHardware" },
                { "title": "HP Inc. System Driver Update (1.88.4838.0)", "updateId": "b59d36a2-a239-48bb-bb03-a204282a387d", "driverClass": "OtherHardware" },
            ])
        );
        assert_eq!(json["deviceUpdates"]["pendingRestart"], false, "the newest install is older than the last boot");
        let installed = json["deviceUpdates"]["lastInstalled"].as_array().unwrap();
        assert_eq!(installed.len(), 5, "the latest five, newest first");
        assert_eq!(installed[0], serde_json::json!({ "title": "Microsoft Corporation AudioProcessingObject Driver Update (1.0.4.55794)", "utc": "2026-11-06T06:00:51Z" }));
        assert_eq!(installed[4], serde_json::json!({ "title": "HP Firmware Driver Update (1.5.4.0)", "utc": "2026-09-16T07:47:38Z" }));
        assert!(json.get("memoryTest").is_none() && json.get("actions").is_none(), "absent until the actions have run");
        assert_eq!(pass.product_type, Some(1));
    }

    /// Windows logs a 105 of its own a few seconds into the boot that records a crash (here: on battery
    /// with zero capacity); the join must look before the boot, or every shutdown reads as on battery.
    #[test]
    fn the_power_change_logged_by_the_boot_itself_is_not_the_one_before_the_shutdown() {
        let power = [
            PowerChange { at: 1_000, on_ac: Some(true), remaining: Some(80), full: Some(100) },
            PowerChange { at: 2_008, on_ac: Some(false), remaining: Some(0), full: Some(0) },
        ];

        let shutdowns = join_shutdowns(vec![(2_006, "41".into()), (2_013, "6008".into())], &[2_000], &power);

        assert_eq!(shutdowns, vec![Shutdown { occurred_utc: "41".into(), on_ac: Some(true), charge_percent: Some(80) }]);
    }

    #[test]
    fn a_shutdown_with_no_power_change_before_it_is_unknown_and_a_lone_6008_is_kept() {
        let shutdowns = join_shutdowns(vec![(5_000, "a".into()), (90_000, "b".into())], &[], &[]);

        assert_eq!(shutdowns.len(), 2);
        assert_eq!(shutdowns[0].on_ac, None);
        assert_eq!(serde_json::to_value(&shutdowns[0]).unwrap(), serde_json::json!({ "occurredUtc": "a", "onAc": null }));
    }

    #[test]
    fn without_a_boot_event_the_41_and_6008_of_one_crash_are_still_one_shutdown() {
        let shutdowns = join_shutdowns(vec![(5_000, "41".into()), (5_007, "6008".into())], &[], &[]);

        assert_eq!(shutdowns.len(), 1);
    }

    #[test]
    fn the_board_is_what_each_makers_catalog_is_keyed_on() {
        assert_eq!(board_for(Some("HP"), Some("HP ProBook"), Some("AT6F7AV"), Some("8DEA")).as_deref(), Some("8DEA"));
        assert_eq!(board_for(Some("LENOVO"), Some("21BRS0AB00"), Some("LENOVO_MT_21BR"), Some("21BRS0AB00")).as_deref(), Some("21BR"));
        assert_eq!(board_for(Some("Dell Inc."), Some("Latitude 7450"), Some("0C8B"), Some("0XYZ12")).as_deref(), Some("0C8B"));
        assert_eq!(board_for(Some("LENOVO"), Some("x"), None, None), None);
        assert_eq!(board_for(None, None, None, None), None);
    }

    #[test]
    fn a_whea_record_that_is_not_cper_is_still_a_fatal_error() {
        let pass = parse("PRODUCT_TYPE=1\nWHEA=2026-11-09T07:02:49Z|00FF\nWHEA=2026-11-01T00:00:00Z|not hex\n");

        let fatal = pass.hardware.fatal_errors.unwrap();
        assert_eq!(fatal.len(), 2);
        assert_eq!(fatal[0].occurred_utc, "2026-11-01T00:00:00Z", "oldest first");
        assert!(fatal.iter().all(|e| e.notify == "other" && e.sections.is_empty()));
    }

    #[test]
    fn a_pass_that_printed_nothing_reports_nothing() {
        let pass = parse("");

        assert_eq!(pass.hardware, Hardware::default());
        assert_eq!(serde_json::to_string(&pass.hardware).unwrap(), "{}");
    }

    #[test]
    fn a_failed_windows_update_search_leaves_device_updates_out_and_says_why() {
        let pass = parse("PRODUCT_TYPE=1\nDEVICE_UPDATES_ERROR=Exception from HRESULT: 0x8024402C\n");

        assert_eq!(pass.hardware.device_updates, None);
        assert_eq!(pass.device_updates_error.as_deref(), Some("Exception from HRESULT: 0x8024402C"));
    }

    #[test]
    fn an_offered_update_id_that_is_not_a_guid_is_dropped() {
        let pass = parse("DEVICE_UPDATES_SEARCHED=1\nDEVICE_UPDATE=x');Remove-Item C:\\|Firmware|Evil\nDEVICE_UPDATE=0b6d3f9a-4c1e-4e2b-9a57-2f0c8d1e6b3a|Firmware|HP Firmware Driver Update (1.6.0.0)\n");

        let updates = pass.hardware.device_updates.unwrap();
        assert_eq!(
            updates.offered,
            vec![OfferedUpdate { title: "HP Firmware Driver Update (1.6.0.0)".into(), update_id: "0b6d3f9a-4c1e-4e2b-9a57-2f0c8d1e6b3a".into(), driver_class: "Firmware".into() }]
        );
        assert!(updates.last_installed.is_empty());
    }

    #[test]
    fn memory_diagnostic_results_read_as_passed_failed_or_unknown() {
        for (id, passed) in [("1101", Some(true)), ("1201", Some(true)), ("1102", Some(false)), ("1202", Some(false)), ("1103", None), ("1104", None)] {
            let pass = parse(&format!("MEMDIAG=2026-11-01T00:00:00Z|{id}\n"));
            assert_eq!(pass.last_memory_result.map(|(_, p)| p), Some(passed), "{id}");
        }
    }

    const NOW: i64 = 1_796_000_000;
    const UPDATE_ID: &str = "0b6d3f9a-4c1e-4e2b-9a57-2f0c8d1e6b3a";

    /// A machine whose answers are set by the test and whose changes are recorded.
    struct Fake {
        server: bool,
        power: Option<(bool, Option<u8>)>,
        state: RefCell<MemoryTestState>,
        schedule_fails: bool,
        install_fails: bool,
        install_needs_restart: bool,
        scheduled: RefCell<u32>,
        installed: RefCell<Vec<String>>,
        repair_output: &'static str,
        repairs: RefCell<u32>,
        repair_install: Result<(), &'static str>,
        repair_installs: RefCell<u32>,
        maker_bios: RefCell<Vec<(String, String)>>,
        cleanups: RefCell<u32>,
        falcon_uninstalls: RefCell<u32>,
        feature_work: bool,
    }

    impl Default for Fake {
        fn default() -> Self {
            Fake {
                server: false,
                power: Some((true, Some(80))),
                state: RefCell::default(),
                schedule_fails: false,
                install_fails: false,
                install_needs_restart: true,
                scheduled: RefCell::new(0),
                installed: RefCell::default(),
                repair_output: "DISM=0\nSFC=0\nSCAN=NoErrorsFound\n",
                repairs: RefCell::new(0),
                repair_install: Ok(()),
                repair_installs: RefCell::new(0),
                maker_bios: RefCell::default(),
                cleanups: RefCell::new(0),
                falcon_uninstalls: RefCell::new(0),
                feature_work: false,
            }
        }
    }

    impl Machinery for Fake {
        fn now(&self) -> i64 {
            NOW
        }
        fn is_server(&self, _: &Pass) -> bool {
            self.server
        }
        fn power(&self) -> Option<(bool, Option<u8>)> {
            self.power
        }
        fn memory_test_state(&self) -> MemoryTestState {
            self.state.borrow().clone()
        }
        fn save_memory_test_state(&self, state: &MemoryTestState) {
            *self.state.borrow_mut() = state.clone();
        }
        fn schedule_memory_test(&self) -> anyhow::Result<()> {
            if self.schedule_fails {
                anyhow::bail!("bcdedit /bootsequence {{memdiag}} exited with 1: The boot configuration data store could not be opened.");
            }
            *self.scheduled.borrow_mut() += 1;
            Ok(())
        }
        fn install_device_updates(&self, ids: &[&str]) -> anyhow::Result<crate::os_update::InstallOutcome> {
            if self.install_fails {
                anyhow::bail!("download result code 4, 0x80240022: HP Firmware");
            }
            self.installed.borrow_mut().extend(ids.iter().map(|id| id.to_string()));
            Ok(crate::os_update::InstallOutcome { reboot_required: self.install_needs_restart })
        }
        fn repair_system(&self) -> anyhow::Result<String> {
            *self.repairs.borrow_mut() += 1;
            Ok(self.repair_output.to_string())
        }
        fn request_repair_install(&self) -> Result<(), &'static str> {
            *self.repair_installs.borrow_mut() += 1;
            self.repair_install
        }
        fn feature_upgrade_work_running(&self) -> bool {
            self.feature_work
        }
        fn install_maker_bios(&self, board: &str, installed_bios: &str) -> (&'static str, String) {
            self.maker_bios.borrow_mut().push((board.to_string(), installed_bios.to_string()));
            ("done", "HP BIOS 01.05.04 is staged and is applied at the next restart.".to_string())
        }

        fn uninstall_falcon(&self) -> (&'static str, String) {
            *self.falcon_uninstalls.borrow_mut() += 1;
            ("done", "Falcon was uninstalled (exit code 0).".to_string())
        }

        fn clean_up_disk(&self) -> (&'static str, String) {
            *self.cleanups.borrow_mut() += 1;
            ("done", "Free space on the system drive went from 4.0 GB to 12.0 GB. Removed 1 stale user profile: alice.".to_string())
        }
    }

    fn pass_on(board: Option<&str>, bios: Option<&str>) -> Pass {
        let mut pass = pass_with_updates(false);
        pass.hardware.machine = Some(Machine { manufacturer: Some("HP".into()), board: board.map(Into::into), bios_version: bios.map(Into::into), ..Machine::default() });
        pass
    }

    #[test]
    fn the_makers_bios_is_installed_on_mains_power_with_half_a_charge_and_never_on_a_server() {
        let machine = Fake::default();
        let hardware = run(pass_on(Some("8DEA"), Some("X72 Ver. 01.04.03")), &actions(&[MAKER_BIOS]), &machine);
        assert_eq!((hardware.actions[0].action.as_str(), hardware.actions[0].outcome), (MAKER_BIOS, "done"));
        assert_eq!(*machine.maker_bios.borrow(), [("8DEA".to_string(), "X72 Ver. 01.04.03".to_string())]);

        // Power that passes is deferred, so the server asks again; a server never will be one, so it is skipped.
        for (machine, outcome) in [
            (Fake { power: Some((false, Some(90))), ..Fake::default() }, "deferred"),
            (Fake { power: Some((true, Some(30))), ..Fake::default() }, "deferred"),
            (Fake { power: None, ..Fake::default() }, "deferred"),
            (Fake { server: true, ..Fake::default() }, "skipped"),
        ] {
            let hardware = run(pass_on(Some("8DEA"), Some("X72 Ver. 01.04.03")), &actions(&[MAKER_BIOS]), &machine);
            assert_eq!(hardware.actions[0].outcome, outcome);
            assert!(machine.maker_bios.borrow().is_empty());
        }

        let machine = Fake::default();
        let hardware = run(pass_on(None, Some("X72 Ver. 01.04.03")), &actions(&[MAKER_BIOS]), &machine);
        assert_eq!(hardware.actions[0].outcome, "skipped");
        assert!(machine.maker_bios.borrow().is_empty());
    }

    #[test]
    fn a_free_up_space_request_runs_the_clean_up_once_and_reports_what_it_said() {
        let machine = Fake::default();
        let hardware = run(pass_with_updates(false), &actions(&[DISK_CLEANUP, DISK_CLEANUP]), &machine);
        assert_eq!(*machine.cleanups.borrow(), 1);
        assert_eq!(hardware.actions.len(), 1);
        assert_eq!(hardware.actions[0].action, DISK_CLEANUP);
        assert_eq!(hardware.actions[0].outcome, "done");
        assert!(hardware.actions[0].detail.as_deref().unwrap().contains("alice"));
    }

    #[test]
    fn the_falcon_uninstall_runs_once_for_a_pc_and_never_for_a_server() {
        let machine = Fake::default();
        let hardware = run(pass_with_updates(false), &actions(&[FALCON_UNINSTALL, FALCON_UNINSTALL]), &machine);
        assert_eq!(*machine.falcon_uninstalls.borrow(), 1);
        assert_eq!((hardware.actions[0].action.as_str(), hardware.actions[0].outcome), ("falcon-uninstall", "done"));
        let server = Fake { server: true, ..Fake::default() };
        assert_eq!(run(pass_with_updates(false), &actions(&[FALCON_UNINSTALL]), &server).actions[0].outcome, "skipped");
        assert_eq!(*server.falcon_uninstalls.borrow(), 0);
    }

    #[test]
    fn the_system_repair_runs_on_mains_power_only_and_says_what_each_tool_did() {
        let _flag = SYSTEM_REPAIR_FLAG_TEST_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        let machine = Fake::default();
        let hardware = run(pass_with_updates(false), &actions(&[SYSTEM_REPAIR]), &machine);
        assert_eq!(hardware.actions[0].action, SYSTEM_REPAIR);
        assert_eq!(hardware.actions[0].outcome, "done");
        assert_eq!(hardware.actions[0].detail.as_deref(), Some("DISM finished; SFC finished; disk scan found no errors"));

        let on_battery = Fake { power: Some((false, Some(90))), ..Fake::default() };
        assert_eq!(run(pass_with_updates(false), &actions(&[SYSTEM_REPAIR]), &on_battery).actions[0].outcome, "deferred", "asked again later");
        let server = Fake { server: true, ..Fake::default() };
        assert_eq!(run(pass_with_updates(false), &actions(&[SYSTEM_REPAIR]), &server).actions[0].outcome, "skipped");
        assert_eq!(*on_battery.repairs.borrow() + *server.repairs.borrow(), 0, "neither ran anything");
    }

    /// The tests that run the system repair action set the global running flag, so they take turns.
    static SYSTEM_REPAIR_FLAG_TEST_LOCK: std::sync::Mutex<()> = std::sync::Mutex::new(());

    /// Two DISM runs must not overlap (Roman's review of #278): the action waits while the feature-upgrade worker runs,
    /// and `feature_repair` waits while the action runs (`system_repair_running`, its `Facts`).
    #[test]
    fn the_system_repair_waits_for_the_feature_upgrade_worker_and_marks_itself_running() {
        let _flag = SYSTEM_REPAIR_FLAG_TEST_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        let busy = Fake { feature_work: true, ..Fake::default() };
        let held = run(pass_with_updates(false), &actions(&[SYSTEM_REPAIR]), &busy);
        assert_eq!(held.actions[0].outcome, "deferred", "asked again later, not counted as tried");
        assert!(held.actions[0].detail.as_deref().unwrap().contains("DISM"));
        assert_eq!(*busy.repairs.borrow(), 0, "no second DISM");

        assert!(!system_repair_running());
        {
            let _running = SystemRepairRunning::start();
            assert!(system_repair_running());
        }
        assert!(!system_repair_running(), "cleared when the run ends");
        let result = std::panic::catch_unwind(|| {
            let _running = SystemRepairRunning::start();
            panic!("the repair failed");
        });
        assert!(result.is_err());
        assert!(!system_repair_running(), "cleared by a panic too");
    }

    #[test]
    fn the_system_repair_outcome_follows_dism_and_names_a_disk_left_for_the_restart() {
        assert_eq!(
            system_repair_outcome("DISM=3010\nSFC=1\nSCAN=SpotFixNeeded\nDIRTY=0\n"),
            ("done", "DISM finished (a restart completes it); SFC exit code 1; disk scan found SpotFixNeeded, so Windows fixes the disk at the next restart".to_string())
        );
        let (outcome, detail) = system_repair_outcome("DISM=-2146498529\nSFC=0\nSCAN=error Access denied\n");
        assert_eq!(outcome, "failed");
        assert!(detail.starts_with("DISM exit code -2146498529; SFC finished; disk scan error Access denied"), "{detail}");
        assert_eq!(system_repair_outcome("").0, "failed", "nothing printed is not a repair");
    }

    #[test]
    fn a_repair_install_is_asked_for_except_on_a_server_and_one_under_way_counts_as_done() {
        let machine = Fake::default();
        let hardware = run(pass_with_updates(false), &actions(&[REPAIR_INSTALL]), &machine);
        assert_eq!(hardware.actions[0].outcome, "done");
        assert_eq!(*machine.repair_installs.borrow(), 1);

        let busy = Fake { repair_install: Err("An in-place repair install is already running."), ..Fake::default() };
        let hardware = run(pass_with_updates(false), &actions(&[REPAIR_INSTALL]), &busy);
        assert_eq!(hardware.actions[0].outcome, "done", "the step is under way");
        assert_eq!(hardware.actions[0].detail.as_deref(), Some("An in-place repair install is already running."));

        let server = Fake { server: true, ..Fake::default() };
        assert_eq!(run(pass_with_updates(false), &actions(&[REPAIR_INSTALL]), &server).actions[0].outcome, "skipped");
        assert_eq!(*server.repair_installs.borrow(), 0);
    }

    fn pass_with_updates(offered: bool) -> Pass {
        let offer = if offered { format!("DEVICE_UPDATE={UPDATE_ID}|Firmware|HP Firmware Driver Update (1.6.0.0)\n") } else { String::new() };
        let mut pass = parse(&format!("PRODUCT_TYPE=1\nDEVICE_UPDATES_SEARCHED=1\n{offer}"));
        pass.boot_epoch = Some(NOW - DAY);
        pass
    }

    fn actions(names: &[&str]) -> Vec<String> {
        names.iter().map(|n| n.to_string()).collect()
    }

    #[test]
    fn a_memory_test_is_scheduled_once_and_recorded() {
        let machine = Fake::default();

        let first = run(pass_with_updates(false), &actions(&[MEMORY_TEST]), &machine);
        let second = run(pass_with_updates(false), &actions(&[MEMORY_TEST]), &machine);

        assert_eq!(first.actions[0].outcome, "done");
        assert_eq!(*machine.scheduled.borrow(), 1, "the second request finds it already scheduled");
        assert_eq!(second.actions[0].outcome, "skipped");
        assert!(second.actions[0].detail.as_deref().unwrap().contains("already scheduled"));
        assert_eq!(machine.state.borrow().scheduled_at, Some(NOW));
        assert!(!machine.state.borrow().notified, "the tray has not been told yet");
        let scheduled = format_utc(NOW).unwrap();
        assert_eq!(first.memory_test, Some(MemoryTest { scheduled_utc: Some(scheduled), last_run_utc: None, passed: None }));
    }

    #[test]
    fn a_memory_test_is_not_scheduled_on_a_server_or_after_a_recent_one() {
        let server = Fake { server: true, ..Fake::default() };
        let skipped_on_server = run(pass_with_updates(false), &actions(&[MEMORY_TEST]), &server);
        assert_eq!(skipped_on_server.actions[0].outcome, "skipped");
        assert!(skipped_on_server.actions[0].detail.as_deref().unwrap().contains("Server"));

        let recent = Fake::default();
        let mut pass = pass_with_updates(false);
        pass.last_memory_result = Some((NOW - 10 * DAY, Some(true)));
        let hardware = run(pass, &actions(&[MEMORY_TEST]), &recent);
        assert_eq!(hardware.actions[0].outcome, "skipped");
        assert_eq!(*recent.scheduled.borrow() + *server.scheduled.borrow(), 0);
        assert_eq!(hardware.memory_test.unwrap().passed, Some(true));

        let old = Fake::default();
        let mut pass = pass_with_updates(false);
        pass.last_memory_result = Some((NOW - 40 * DAY, Some(true)));
        assert_eq!(run(pass, &actions(&[MEMORY_TEST]), &old).actions[0].outcome, "done", "a test 40 days ago is not recent");
    }

    #[test]
    fn a_scheduled_test_is_pending_until_a_restart_and_unfinished_after_one_with_no_result() {
        let state = MemoryTestState { scheduled_at: Some(NOW - 2 * DAY), notified: true };

        assert!(state.pending(NOW, Some(NOW - 3 * DAY), None), "no restart since it was scheduled");
        assert!(!state.pending(NOW, Some(NOW - DAY), None), "restarted since");
        assert!(!state.pending(NOW, None, Some(NOW - DAY)), "a result since");
        assert!(!MemoryTestState { scheduled_at: Some(NOW - 15 * DAY), notified: false }.pending(NOW, None, None), "too old");
        assert!(!MemoryTestState::default().pending(NOW, None, None));

        assert!(state.unfinished(Some(NOW - DAY), None), "restarted since, and no result");
        assert!(state.unfinished(Some(NOW - DAY), Some(NOW - 60 * DAY)), "the only result is older than the schedule");
        assert!(!state.unfinished(Some(NOW - DAY), Some(NOW - DAY + 900)), "the test left a result");
        assert!(!state.unfinished(Some(NOW - 3 * DAY), None), "not restarted yet: that is pending");
        assert!(!state.unfinished(None, None), "a boot time that could not be read says nothing");
        assert!(MemoryTestState { scheduled_at: Some(NOW - 90 * DAY), notified: true }.unfinished(Some(NOW - DAY), None), "for good");
        assert!(!MemoryTestState::default().unfinished(Some(NOW - DAY), None));
    }

    /// The HP ProBook 4 G1i on 30 Nov 2026: the test switched it off and Windows logged no result.
    #[test]
    fn a_test_that_left_no_result_is_not_scheduled_again_and_stays_in_the_report() {
        let scheduled_at = NOW - 2 * DAY;
        let machine = Fake { state: RefCell::new(MemoryTestState { scheduled_at: Some(scheduled_at), notified: true }), ..Fake::default() };

        let hardware = run(pass_with_updates(false), &actions(&[MEMORY_TEST]), &machine);

        assert_eq!(hardware.actions[0].outcome, "skipped");
        let detail = hardware.actions[0].detail.clone().unwrap();
        assert!(detail.contains(&day(scheduled_at)) && detail.contains("left no result"), "{detail}");
        assert_eq!(*machine.scheduled.borrow(), 0);
        assert_eq!(machine.state.borrow().scheduled_at, Some(scheduled_at), "the state is kept across the restart");
        let memory_test = hardware.memory_test.unwrap();
        assert_eq!(memory_test, MemoryTest { scheduled_utc: format_utc(scheduled_at), last_run_utc: None, passed: None });
        let json = serde_json::to_value(&memory_test).unwrap();
        assert_eq!(json, serde_json::json!({ "scheduledUtc": format_utc(scheduled_at).unwrap() }), "the same shape as before");
    }

    #[test]
    fn a_test_that_left_a_result_reports_the_result_and_not_the_schedule() {
        let machine = Fake { state: RefCell::new(MemoryTestState { scheduled_at: Some(NOW - 2 * DAY), notified: true }), ..Fake::default() };
        let mut pass = pass_with_updates(false);
        pass.last_memory_result = Some((NOW - DAY + 900, Some(true)));

        let hardware = run(pass, &actions(&[MEMORY_TEST]), &machine);

        assert!(hardware.actions[0].detail.as_deref().unwrap().contains("already ran"));
        let at = format_utc(NOW - DAY + 900);
        assert_eq!(hardware.memory_test, Some(MemoryTest { scheduled_utc: None, last_run_utc: at, passed: Some(true) }));
    }

    #[test]
    fn a_failed_schedule_is_reported_as_failed_and_not_recorded() {
        let machine = Fake { schedule_fails: true, ..Fake::default() };

        let hardware = run(pass_with_updates(false), &actions(&[MEMORY_TEST]), &machine);

        assert_eq!(hardware.actions[0].outcome, "failed");
        assert!(hardware.actions[0].detail.as_deref().unwrap().contains("could not be opened"));
        assert_eq!(*machine.state.borrow(), MemoryTestState::default());
    }

    #[test]
    fn what_windows_update_offers_is_installed_by_id_and_waits_for_a_restart_when_it_needs_one() {
        let machine = Fake::default();

        let hardware = run(pass_with_updates(true), &actions(&[DEVICE_UPDATES]), &machine);

        assert_eq!(*machine.installed.borrow(), vec![UPDATE_ID.to_string()]);
        assert_eq!(hardware.actions[0].outcome, "done");
        assert!(hardware.actions[0].detail.as_deref().unwrap().contains("next restart"));
        assert_eq!(hardware.device_updates.unwrap().pending_restart, Some(true));

        let live = Fake { install_needs_restart: false, ..Fake::default() };
        let hardware = run(pass_with_updates(true), &actions(&[DEVICE_UPDATES]), &live);
        assert_eq!(hardware.actions[0].detail.as_deref(), Some("Installed HP Firmware Driver Update (1.6.0.0)."));
        assert_ne!(hardware.device_updates.unwrap().pending_restart, Some(true));
    }

    #[test]
    fn nothing_is_installed_on_a_server_with_nothing_offered_or_without_enough_power() {
        // Power passes, so it defers (the server asks again); a server or nothing offered would not change, so it skips.
        let cases: [(Fake, bool, &str, &str); 6] = [
            (Fake { server: true, ..Fake::default() }, true, "Server", "skipped"),
            (Fake::default(), false, "offers no driver or firmware update", "skipped"),
            (Fake { power: Some((false, Some(95))), ..Fake::default() }, true, "on battery", "deferred"),
            (Fake { power: Some((true, Some(49))), ..Fake::default() }, true, "49%", "deferred"),
            (Fake { power: None, ..Fake::default() }, true, "mains power", "deferred"),
            (Fake { power: Some((false, None)), ..Fake::default() }, true, "on battery", "deferred"),
        ];
        for (machine, offered, why, outcome) in cases {
            let hardware = run(pass_with_updates(offered), &actions(&[DEVICE_UPDATES]), &machine);
            assert_eq!(hardware.actions[0].outcome, outcome, "{why}");
            assert!(hardware.actions[0].detail.as_deref().unwrap().contains(why), "{why}: {:?}", hardware.actions[0].detail);
            assert!(machine.installed.borrow().is_empty(), "{why}");
        }
        // A desktop on mains with no battery at all may install.
        let desktop = Fake { power: Some((true, None)), ..Fake::default() };
        assert_eq!(run(pass_with_updates(true), &actions(&[DEVICE_UPDATES]), &desktop).actions[0].outcome, "done");
    }

    #[test]
    fn device_updates_without_a_windows_update_search_are_a_failure_and_install_nothing() {
        let machine = Fake::default();
        let pass = parse("PRODUCT_TYPE=1\nDEVICE_UPDATES_ERROR=0x8024402C\n");

        let hardware = run(pass, &actions(&[DEVICE_UPDATES]), &machine);

        assert_eq!(hardware.actions[0].outcome, "failed");
        assert!(hardware.actions[0].detail.as_deref().unwrap().contains("0x8024402C"));
        assert!(machine.installed.borrow().is_empty());
    }

    #[test]
    fn a_failed_install_is_failed_and_nothing_waits_for_a_restart() {
        let machine = Fake { install_fails: true, ..Fake::default() };

        let hardware = run(pass_with_updates(true), &actions(&[DEVICE_UPDATES]), &machine);

        assert_eq!(hardware.actions[0].outcome, "failed");
        assert_ne!(hardware.device_updates.unwrap().pending_restart, Some(true));
    }

    #[test]
    fn unknown_and_repeated_actions_are_ignored() {
        let machine = Fake::default();

        let hardware = run(pass_with_updates(false), &actions(&["reflash-everything", MEMORY_TEST, MEMORY_TEST]), &machine);

        assert_eq!(hardware.actions.len(), 1);
        assert_eq!(hardware.actions[0].action, MEMORY_TEST);
        assert_eq!(*machine.scheduled.borrow(), 1);
    }

    #[test]
    fn checks_that_did_not_finish_defer_every_action() {
        let (tx, rx) = mpsc::channel();
        tx.send(Err("the checks took longer than the time budget".to_string())).unwrap();

        let config = crate::config::Config { api_base_url: "https://kintsugi.example.com".into(), fallback_api_base_url: None, api_base_url_from_env: false, enrollment_token: None };
        let hardware = finish(rx, Duration::from_secs(1), &actions(&[MEMORY_TEST, DEVICE_UPDATES, "firmware-update"]), &config, None, false).unwrap();

        assert_eq!(hardware.actions.iter().map(|a| (a.action.as_str(), a.outcome)).collect::<Vec<_>>(), vec![(MEMORY_TEST, "deferred"), (DEVICE_UPDATES, "deferred")]);
        assert_eq!(hardware.machine, None);
    }

    #[test]
    fn the_report_is_held_under_its_cap_by_dropping_the_oldest_entries() {
        let pass = parse(&hp_output());
        let mut hardware = pass.hardware;
        let record = hardware.fatal_errors.as_ref().unwrap()[0].clone();
        hardware.fatal_errors = Some(
            (0..200)
                .map(|i| FatalError { occurred_utc: format!("2026-10-{:02}T00:{:02}:00Z", 1 + i / 60, i % 60), ..record.clone() })
                .collect(),
        );
        let newest = hardware.fatal_errors.as_ref().unwrap().last().unwrap().occurred_utc.clone();
        assert!(serde_json::to_vec(&hardware).unwrap().len() > MAX_HARDWARE_BYTES);

        assert!(fit(&mut hardware, MAX_HARDWARE_BYTES));

        assert!(serde_json::to_vec(&hardware).unwrap().len() <= MAX_HARDWARE_BYTES);
        let kept = hardware.fatal_errors.as_ref().unwrap();
        assert!(!kept.is_empty() && kept.len() < 200);
        assert_eq!(kept.last().unwrap().occurred_utc, newest, "the newest survives");
        assert!(hardware.machine.is_some() && hardware.battery.is_some(), "only the lists shrink");
        assert!(hardware.shutdowns.as_ref().unwrap().len() <= 2);
    }

    #[test]
    fn a_report_that_cannot_fit_is_not_sent() {
        let mut hardware = Hardware { machine: Some(Machine { model: Some("x".repeat(100)), ..Machine::default() }), ..Hardware::default() };

        assert!(!fit(&mut hardware, 10));
    }

    #[test]
    fn the_script_only_reads_and_only_interpolates_the_start_time() {
        let a = script(1_234_567_890);
        let b = script(987_654_321);

        assert!(a.starts_with(UTF8_OUTPUT));
        assert_eq!(a.replace("1234567890", "#"), b.replace("987654321", "#"));
        for forbidden in ["Remove-", "Set-", "Stop-", "Restart-", "Clear-", "New-Item", "Out-File", "bcdedit", ".Install(", ".Download(", "CreateUpdateInstaller", "CreateUpdateDownloader"] {
            assert!(!a.contains(forbidden), "{forbidden}");
        }
        assert!(a.contains("ProviderName = 'Microsoft-Windows-Kernel-Power'; Id = 105"), "a smart-card driver logs a 105 of its own");
        assert!(a.contains("Search(\"IsInstalled=0 and Type='Driver' and IsHidden=0\")"));
        assert!(a.contains("$_.Title -match 'Driver Update|Firmware'"), "history entries carry no type, so drivers are told by title");
    }

    #[test]
    fn the_notice_says_when_and_how_long() {
        assert!(NOTICE_TEXT.contains("next time it restarts") && NOTICE_TEXT.contains("15 minutes"));
        assert!(NOTICE_TEXT.contains("switch itself off") && NOTICE_TEXT.contains("power button"), "the HP ProBook 4 G1i did");
        // A balloon's title holds 63 characters and its text 255.
        assert!(NOTICE_TITLE.chars().count() < 64 && NOTICE_TEXT.chars().count() < 256);
    }

    #[test]
    fn the_state_file_round_trips_and_a_bad_one_is_empty() {
        let dir = std::env::temp_dir().join(format!("kintsugi-memtest-{}", std::process::id()));
        std::fs::create_dir_all(&dir).unwrap();
        let path = dir.join("memory-test.json");

        assert_eq!(MemoryTestState::load(&path), MemoryTestState::default());
        MemoryTestState { scheduled_at: Some(NOW), notified: true }.save(&path);
        assert_eq!(MemoryTestState::load(&path), MemoryTestState { scheduled_at: Some(NOW), notified: true });
        std::fs::write(&path, "not json").unwrap();
        assert_eq!(MemoryTestState::load(&path), MemoryTestState::default());
        let _ = std::fs::remove_dir_all(&dir);
    }
}

/// The real pass on the machine the tests run on (CI's Windows runner): it must run inside the budget and
/// print what the parser reads. A runner has no battery and no WHEA events; the format is the point.
#[cfg(all(test, windows))]
mod real_windows {
    use super::*;

    /// `read` writes its pass into the agent's state directory (IP-1163), which the service and `install.ps1` create and
    /// lock on an installed PC; a CI runner has none. The helper deliberately does not create it, since one made there
    /// would inherit `%ProgramData%`'s ACL, so a real-machine test makes it first.
    fn state_directory_exists() {
        std::fs::create_dir_all(config::hardware_check_script_path().parent().unwrap()).expect("the state directory");
    }

    #[test]
    fn the_real_pass_runs_and_is_understood() {
        state_directory_exists();
        // The health report's first look-back, so a test machine's last crash is likely in it.
        let since = now_epoch() - 30 * DAY;

        let pass = read(since, Duration::from_secs(5 * 60)).expect("the hardware pass should run");

        assert!(pass.product_type.is_some(), "Win32_OperatingSystem is always readable");
        assert!(pass.hardware.fatal_errors.is_some() && pass.hardware.shutdowns.is_some());
        let mut hardware = pass.hardware;
        assert!(fit(&mut hardware, MAX_HARDWARE_BYTES));
        // What this machine reports, for whoever reads the test log.
        println!("{}", serde_json::to_string_pretty(&hardware).unwrap());
    }

    /// What `log_collection` does with an investigation's request, minus the HTTP: the same pass, the same
    /// actions, the same cap. **It changes the machine** when `KINTSUGI_HARDWARE_ACTIONS` names actions
    /// (`memory-test,device-updates`), so it is ignored and run only by hand on a test PC, elevated:
    /// `kintsugi_agent-<hash>.exe hardware_check::real_windows::the_requested_actions --ignored --nocapture`.
    #[test]
    #[ignore = "changes the machine when KINTSUGI_HARDWARE_ACTIONS is set"]
    fn the_requested_actions_run_as_log_collection_runs_them() {
        state_directory_exists();
        let actions: Vec<String> = std::env::var("KINTSUGI_HARDWARE_ACTIONS").unwrap_or_default().split(',').map(str::trim).filter(|a| !a.is_empty()).map(String::from).collect();

        let config = crate::config::Config::load();
        let hardware = finish(start(now_epoch() - 30 * DAY, Duration::from_secs(5 * 60)), Duration::from_secs(5 * 60 + 15), &actions, &config, crate::identity::load(&crate::config::identity_dir()).ok().flatten().as_ref(), false)
            .expect("the report fits its cap");

        println!("{}", serde_json::to_string_pretty(&hardware).unwrap());
    }
}
