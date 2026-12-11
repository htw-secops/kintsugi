//! What this PC is made of, for the server's asset sync (IP-1135, the first of three cards replacing NinjaOne's
//! "Snipe bitbucket" script). The check-in carries it as `hardwareInventory`, mirrored by the server's
//! `CreateHostCommand.HardwareInventory` (`Kintsugi.Application/Hosts/HardwareInventory.cs`), which keeps it whole on the
//! host (`Host.RecordHardwareInventory`) and shows it on the host page.
//!
//! **Facts only, never a decision.** The NinjaOne script wrote Snipe itself, so it decided model names ("HP ProBook 440
//! G9 i5/16/512"), categories and the words in its SIM field. Here the agent reports what Windows says and the Kintsugi
//! server alone formats and writes Snipe (design A, decided 10 Dec 2026): no agent holds a Snipe token, and a wording
//! change is a server deploy rather than a fleet release. So `simStatus` and `esimProfileState` are fixed words, not the
//! script's sentences, and `model` is the model as the firmware gives it.
//!
//! **Every fact is optional, and absent means "could not tell", never "none".** A probe that fails leaves its field out;
//! the server keeps nothing it was not told and never reads an absence as a removal. Where an empty answer is a real
//! answer it is marked as read: `diskSerials` and `monitors` are present (possibly empty) only when the read worked. A PC
//! with no cellular hardware sends no `cellular` at all, never a "no SIM".
//!
//! **Sent when it changed, or once a day.** It is collected on every check-in (one PowerShell pass, a few seconds) and
//! sent when its JSON differs from the last one the server accepted or that one is a day old ([`due`]), so the server's
//! "reported at" time stays fresh without the report riding on every hourly check-in. What was accepted is kept in
//! `hardware-inventory.json` ([`crate::config::hardware_inventory_state_path`]) only after the server answered.
//!
//! What is deliberately not here: hostname, OS, LAN address, the logged-in user and BitLocker (every check-in already
//! carries them), the asset-tag file (Snipe owns the tag) and TechSmith keys (later).
//!
//! The PowerShell pass reads only, as SYSTEM, which the MDM bridge needs: its classes are declared
//! `InPartition("local-system")` and enumerate *empty*, not an error, for an elevated administrator. The two things it
//! may change are the script's own: on a PC with mobile broadband hardware it starts the WWAN service if it is stopped,
//! and on one whose eUICC subtree has not been created yet it starts the Local Profile Assistant (both are demand-start
//! services Windows starts itself when a person opens the cellular settings).

use std::path::Path;
use std::process::Command;
use std::time::Duration;

use serde::{Deserialize, Serialize};

use crate::hardware_check::{line_value, parse_machine, MACHINE_PROBE, SHOW_FUNCTION};
use crate::os_update::{run_within, POWERSHELL, UTF8_OUTPUT};
use crate::printers::with_bom;
use crate::{config, logging};

/// The longest text kept in any field, under the server's `HardwareInventory.MaxText` (255) so the server never has to
/// cut what a current agent sends. Raise the server's first.
pub const MAX_TEXT: usize = 200;
/// External monitors reported at most; the server's `HardwareInventory.MaxMonitors` (16) is the same.
pub const MAX_MONITORS: usize = 16;
/// Physical disk serials reported at most; the server's `HardwareInventory.MaxDiskSerials` (16) is the same.
pub const MAX_DISK_SERIALS: usize = 16;
/// The whole pass. A PC with a modem whose eUICC was never created waits up to 30 seconds for the LPA; anything far past
/// that is a hung WMI provider, and the check-in goes on without an inventory.
const BUDGET: Duration = Duration::from_secs(120);
/// How old the last accepted report may be before it is sent again unchanged.
const RESEND_AFTER_SECS: i64 = 24 * 60 * 60;

/// `VideoOutputTechnology` values that are a panel built into the PC: LVDS (6), embedded DisplayPort (11) and "internal"
/// (0x80000000, which WMI prints as an unsigned or a signed 32-bit number depending on the provider). The script skipped
/// the same three.
const INTERNAL_OUTPUTS: [i64; 4] = [6, 11, 0x8000_0000, -0x8000_0000];

#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct HardwareInventory {
    #[serde(skip_serializing_if = "Option::is_none")]
    pub machine: Option<MachineFacts>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub cellular: Option<Cellular>,
    /// External monitors, at most [`MAX_MONITORS`]. Absent when they could not be read; empty when none is attached.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub monitors: Option<Vec<Monitor>>,
}

#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct MachineFacts {
    /// `Win32_ComputerSystem.Manufacturer` as WMI gives it (`HP`, `LENOVO`, `Microsoft Corporation`).
    #[serde(skip_serializing_if = "Option::is_none")]
    pub manufacturer: Option<String>,
    /// `Win32_ComputerSystem.Model`, except on a Lenovo, where it is `Win32_BIOS.Description` (see [`model_for`]).
    #[serde(skip_serializing_if = "Option::is_none")]
    pub model: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub memory_bytes: Option<u64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub cpu: Option<String>,
    /// The size of the disk holding the system partition (`Get-Disk`'s `IsSystem`), as the script sized it.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub system_disk_bytes: Option<u64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub battery_present: Option<bool>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub domain_joined: Option<bool>,
    /// See [`disk_serials`]. Absent when `Get-PhysicalDisk` failed.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub disk_serials: Option<Vec<String>>,
}

#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Cellular {
    /// One of [`SIM_STATUSES`]: see [`sim_status`].
    pub sim_status: String,
    /// netsh's ready state, as it printed it (`Device Ready`, `SIM not inserted`), for the server's wording.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub ready_state: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub iccid: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub imsi: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub carrier: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub phone_number: Option<String>,
    /// The IMEI of the modem's first (physical SIM) executor.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub imei: Option<String>,
    /// A second IMEI, when the MDM bridge lists a second executor. See [`parse_cellular`].
    #[serde(skip_serializing_if = "Option::is_none")]
    pub esim_imei: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub eid: Option<String>,
    /// One of [`ESIM_PROFILE_STATES`], from `netsh mbn show slotstatus`.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub esim_profile_state: Option<String>,
}

/// The words `simStatus` may hold, a contract with the server (`HardwareInventory.SimStatuses`), which drops any other.
/// `modemDisabled` is cellular hardware Windows has no working modem for (switched off in Windows or a driver fault).
#[cfg_attr(not(test), allow(dead_code))]
pub const SIM_STATUSES: [&str; 4] = ["installed", "notInserted", "esimNoProfile", "modemDisabled"];
/// The words `esimProfileState` may hold (`HardwareInventory.EsimProfileStates`).
#[cfg_attr(not(test), allow(dead_code))]
pub const ESIM_PROFILE_STATES: [&str; 4] = ["active", "noProfile", "present", "slotEmpty"];

#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Monitor {
    /// The three-letter PnP maker code from the EDID (`DEL`, `HWP`), not a name: the server maps it.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub manufacturer_code: Option<String>,
    /// The EDID's friendly name (`DELL P2422H`). Absent when the monitor gives none.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub model: Option<String>,
    pub serial: String,
    /// The diagonal, from the EDID's image size in centimetres, rounded to whole inches. See [`inches_from_cm`].
    #[serde(skip_serializing_if = "Option::is_none")]
    pub diagonal_inches: Option<u32>,
    /// The largest mode the monitor lists. See [`native_resolution`].
    #[serde(skip_serializing_if = "Option::is_none")]
    pub width_pixels: Option<u32>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub height_pixels: Option<u32>,
}

/// What the server last accepted, kept so an unchanged inventory is not sent every hour.
#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
pub struct Sent {
    /// The inventory's JSON as sent.
    pub json: String,
    /// Epoch seconds.
    pub at: i64,
}

/// Reads this PC's inventory, or `None` when the pass could not run at all (logged). Best-effort: it never fails the
/// check-in.
///
/// The pass is written to [`config::hardware_inventory_script_path`] and run with `-File`, then deleted whether it
/// succeeded, failed or was killed at [`BUDGET`]: the pattern of `printers.rs::execute`. **Never inline**: as
/// `-Command <script>` CrowdStrike Falcon refused the process at creation ("Access is denied", a ReconCommands
/// detection) on the HP test laptop, which is right of it, since SYSTEM PowerShell with recon commands on its command
/// line is what a hijacked agent would run. There is no Falcon exclusion, by decision (IP-1134, 11 Dec 2026), so nothing
/// of the script may reach the command line: no `-Command`, no `-EncodedCommand`.
pub fn collect() -> Option<HardwareInventory> {
    let path = config::hardware_inventory_script_path();
    if let Err(err) = write_script(&path) {
        logging::warn(&format!("could not read the hardware inventory: could not write {}: {err}", path.display()));
        let _ = std::fs::remove_file(&path);
        return None;
    }
    let output = run_within(command(&path), BUDGET);
    let _ = std::fs::remove_file(&path);
    match output {
        Ok(output) if output.status.success() => Some(parse(&String::from_utf8_lossy(&output.stdout))),
        Ok(output) => {
            logging::warn(&format!("could not read the hardware inventory: {}", String::from_utf8_lossy(&output.stderr).trim()));
            None
        }
        Err(err) => {
            logging::warn(&format!("could not read the hardware inventory: {err:#}"));
            None
        }
    }
}

/// The pass, with a BOM so Windows PowerShell 5.1 reads the file as UTF-8 (see `printers::with_bom`).
fn write_script(path: &Path) -> std::io::Result<()> {
    std::fs::write(path, with_bom(&script()))
}

/// The launch, with the flags `printers.rs::execute` uses; the script is only ever the file at `path`.
fn command(path: &Path) -> Command {
    let mut command = Command::new(POWERSHELL);
    command.args(["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File"]).arg(path);
    command
}

/// The inventory to put on this check-in, if it is due: see [`due`].
pub fn to_send(inventory: Option<HardwareInventory>, now: i64) -> Option<HardwareInventory> {
    let inventory = inventory.filter(|inventory| *inventory != HardwareInventory::default())?;
    let json = serde_json::to_string(&inventory).ok()?;
    due(&json, load().as_ref(), now).then_some(inventory)
}

/// Records that the server accepted `inventory`, so it is not sent again for a day unless it changes.
pub fn accepted(inventory: &HardwareInventory, now: i64) {
    let Ok(json) = serde_json::to_string(inventory) else { return };
    let path = config::hardware_inventory_state_path();
    let written = serde_json::to_string(&Sent { json, at: now }).map_err(anyhow::Error::from).and_then(|text| std::fs::write(&path, text).map_err(Into::into));
    if let Err(err) = written {
        logging::warn(&format!("could not write {}: {err:#}", path.display()));
    }
}

fn load() -> Option<Sent> {
    std::fs::read_to_string(config::hardware_inventory_state_path()).ok().and_then(|text| serde_json::from_str(&text).ok())
}

/// Send when nothing was accepted yet, when the inventory differs from the last one accepted, or when that one is a day
/// old. A stamp later than now (written while the clock was ahead) counts as old, so a corrected clock cannot hold the
/// report back.
pub(crate) fn due(json: &str, last: Option<&Sent>, now: i64) -> bool {
    match last {
        None => true,
        Some(sent) => sent.json != json || now - sent.at >= RESEND_AFTER_SECS || sent.at > now,
    }
}

/// The read-only pass (see the module docs for the two services it may start). One `KEY=value` line per fact, the
/// `hardware_check` style, with the list items and anything needing a rule (disk serials, netsh's text, monitors) printed
/// raw and decided in [`parse`], where it can be tested. Nothing is interpolated but fixed constants.
///
/// - The machine lines are [`MACHINE_PROBE`], shared with the investigation's hardware check.
/// - netsh is run through `cmd /c`, as the script did: under SYSTEM a direct `& netsh mbn ...` was seen answering
///   "'mbn' is not recognized". The interface name it is given is checked against a plain pattern first, since it is the
///   one value that reaches a command line and a local administrator can rename an adapter.
/// - The mobile broadband hardware pattern is the script's, with `5G` as a whole word: the script's bare `5G` also matched
///   "5GHz" in a Wi-Fi adapter's name.
/// - The LPA is started, and the eUICCs read again after 5, 10 and 15 seconds, only when the LPA was not running and a
///   modem is present (the script waited whenever the EID was empty): a PC whose eUICC answers nothing with the LPA
///   already running would otherwise spend 30 seconds of every check-in waiting.
/// - Monitors are read from the four WMI classes and printed as their raw codes; the filters are in [`parse_monitors`].
///   The script also raised every monitor's resolution to the graphics card's current one; that is not a fact about the
///   monitor (it is whatever the person set), so it is not ported.
pub(crate) fn script() -> String {
    format!(
        r#"{UTF8_OUTPUT}$ErrorActionPreference = 'SilentlyContinue'
$ProgressPreference = 'SilentlyContinue'
{SHOW_FUNCTION}{MACHINE_PROBE}if ($cs) {{ Show 'MEMORY_BYTES' $cs.TotalPhysicalMemory; Show 'DOMAIN' $cs.PartOfDomain }}
Show 'CPU' (Get-CimInstance Win32_Processor | Select-Object -First 1).Name
Show 'SYSTEM_DISK_BYTES' (Get-Disk | Where-Object IsSystem -eq $true | Select-Object -First 1).Size
try {{ $b = @(Get-CimInstance Win32_Battery -ErrorAction Stop); Show 'BATTERY' ([int]($b.Count -gt 0)) }} catch {{ }}
try {{
  $disks = @(Get-PhysicalDisk -ErrorAction Stop)
  foreach ($d in ($disks | Select-Object -First {MAX_DISK_SERIALS})) {{ Show 'PDISK' ("$($d.BusType)|$($d.AdapterSerialNumber)|$($d.SerialNumber)") }}
  Write-Output 'PDISKS_READ=1'
}} catch {{ }}

function Invoke-Netsh($netshArgs) {{ $out = cmd /c "netsh $netshArgs 2>&1"; if ($null -eq $out) {{ @() }} else {{ @($out) }} }}
$hw = $false
try {{
  $hw = [bool](Get-CimInstance Win32_PnPEntity -ErrorAction Stop | Where-Object {{
    $_.Name -match 'Snapdragon.*LTE|Surface Mobile Broadband|Generic Mobile Broadband|LTE Advanced|Mobile Broadband Adapter|\b5G\b' -or
    ($_.Description -match 'Mobile Broadband' -and $_.PNPClass -eq 'Net') }})
}} catch {{ }}
if ($hw) {{ Write-Output 'CELL_HARDWARE=1' }}
if ($hw) {{
  $svc = Get-Service -Name wwansvc
  if ($svc -and $svc.Status -ne 'Running') {{ Start-Service -Name wwansvc; Start-Sleep -Seconds 2 }}
}}
$ifOut = Invoke-Netsh 'mbn show interfaces'
foreach ($line in $ifOut) {{ Show 'NETSH_IF' $line }}
$ifText = $ifOut | Out-String
$modem = ($ifText -notmatch 'no Mobile Broadband interface|not running') -and ($ifText -match '(?m)^\s*Name\s*:')
$ifName = ''
if ($modem) {{
  $ad = Get-NetAdapter | Where-Object {{ $_.InterfaceDescription -match 'Mobile Broadband|WWAN' -and $_.Status -ne 'Not Present' }} | Select-Object -First 1
  if ($ad) {{ $ifName = $ad.Name }}
  if (-not $ifName) {{ $m = $ifOut | Select-String -Pattern '^\s*Name\s*:\s*(.+)$' | Select-Object -First 1; if ($m) {{ $ifName = $m.Matches.Groups[1].Value.Trim() }} }}
}}
function Read-Euicc {{
  foreach ($e in @(Get-CimInstance -Namespace 'root\cimv2\mdm\dmmap' -ClassName 'MDM_eUICCs_01')) {{ Show 'EUICC' ("$([int]($e.IsActive -eq $true))|$($e.Identifier)|$($e.InstanceID)") }}
}}
$euicc = @(Read-Euicc)
if ($euicc.Count -eq 0 -and $modem) {{
  $lpa = Get-Service -Name wlpasvc
  if ($lpa -and $lpa.Status -ne 'Running') {{
    Start-Service -Name wlpasvc
    foreach ($wait in 5, 10, 15) {{ Start-Sleep -Seconds $wait; $euicc = @(Read-Euicc); if ($euicc.Count -gt 0) {{ break }} }}
  }}
}}
$euicc | ForEach-Object {{ Write-Output $_ }}
foreach ($c in @(Get-CimInstance -Namespace 'root\cimv2\mdm\dmmap' -ClassName 'MDM_DeviceStatus_CellularIdentities01_01' | Select-Object -First 4)) {{
  Show 'CELL_ID' ("$($c.InstanceID)|$($c.IMSI)|$($c.ICCID)|$($c.PhoneNumber)|$($c.CommercializationOperator)")
}}
if ($ifName -match '^[A-Za-z0-9 _.\-]{{1,64}}$') {{
  foreach ($line in (Invoke-Netsh "mbn show readyinfo interface=`"$ifName`"")) {{ Show 'NETSH_READY' $line }}
  foreach ($line in (Invoke-Netsh "mbn show slotstatus interface=`"$ifName`"")) {{ Show 'NETSH_SLOT' $line }}
}}

try {{
  $ids = @(Get-CimInstance -Namespace root\wmi -ClassName WmiMonitorID -ErrorAction Stop)
  $params = @(Get-CimInstance -Namespace root\wmi -ClassName WmiMonitorBasicDisplayParams)
  $modes = @(Get-CimInstance -Namespace root\wmi -ClassName WmiMonitorListedSupportedSourceModes)
  $conns = @(Get-CimInstance -Namespace root\wmi -ClassName WmiMonitorConnectionParams)
  foreach ($m in ($ids | Select-Object -First 32)) {{
    $conn = $conns | Where-Object {{ $_.InstanceName -eq $m.InstanceName }} | Select-Object -First 1
    $par = $params | Where-Object {{ $_.InstanceName -eq $m.InstanceName }} | Select-Object -First 1
    $mode = $modes | Where-Object {{ $_.InstanceName -eq $m.InstanceName }} | Select-Object -First 1
    $res = (@($mode.MonitorSourceModes) | Where-Object {{ $_ }} | ForEach-Object {{ "$($_.HorizontalActivePixels)x$($_.VerticalActivePixels)" }}) -join ';'
    Write-Output ('MONITOR=' + "$($conn.VideoOutputTechnology)|$($par.MaxHorizontalImageSize)|$($par.MaxVerticalImageSize)|$res|" + (@($m.ManufacturerName) -join ',') + '|' + (@($m.UserFriendlyName) -join ',') + '|' + (@($m.SerialNumberID) -join ','))
  }}
  Write-Output 'MONITORS_READ=1'
}} catch {{ }}
"#
    )
}

/// The text half of the pass, split out so it can be tested against sample output on any host.
pub(crate) fn parse(stdout: &str) -> HardwareInventory {
    let all = |key: &'static str| {
        stdout.lines().filter_map(move |line| line.trim().strip_prefix(key)?.strip_prefix('=')).map(str::trim).filter(|v| !v.is_empty())
    };
    let one = |key: &str| line_value(stdout, key).map(|v| cut(v, MAX_TEXT)).filter(|v| !v.is_empty());
    let number = |key: &str| line_value(stdout, key).and_then(|v| v.parse::<u64>().ok()).filter(|&v| v > 0);
    let flag = |key: &str| match line_value(stdout, key).map(str::to_ascii_lowercase).as_deref() {
        Some("1" | "true") => Some(true),
        Some("0" | "false") => Some(false),
        _ => None,
    };

    let probe = parse_machine(stdout);
    let disks: Vec<(String, String, String)> = all("PDISK")
        .filter_map(|line| {
            let mut fields = line.splitn(3, '|');
            Some((fields.next()?.to_string(), fields.next()?.to_string(), fields.next().unwrap_or("").to_string()))
        })
        .collect();
    let machine = MachineFacts {
        model: model_for(probe.manufacturer.as_deref(), probe.model.as_deref(), one("BIOS_DESCRIPTION").as_deref()),
        manufacturer: probe.manufacturer,
        memory_bytes: number("MEMORY_BYTES"),
        cpu: one("CPU"),
        system_disk_bytes: number("SYSTEM_DISK_BYTES"),
        battery_present: flag("BATTERY"),
        domain_joined: flag("DOMAIN"),
        disk_serials: line_value(stdout, "PDISKS_READ").map(|_| disk_serials(&disks)),
    };

    HardwareInventory {
        machine: (machine != MachineFacts::default()).then_some(machine),
        cellular: parse_cellular(stdout),
        monitors: line_value(stdout, "MONITORS_READ").map(|_| parse_monitors(all("MONITOR"))),
    }
}

/// The model as the script reported it: `Win32_BIOS.Description` on a Lenovo, whose `Win32_ComputerSystem.Model` is the
/// machine type (`21AHS0AB00`) rather than a name anybody would recognise, and `Win32_ComputerSystem.Model` on anything
/// else. A Lenovo whose description is blank falls back to the machine type rather than to nothing.
pub(crate) fn model_for(manufacturer: Option<&str>, system_model: Option<&str>, bios_description: Option<&str>) -> Option<String> {
    let lenovo = manufacturer.is_some_and(|m| m.to_ascii_lowercase().contains("lenovo"));
    let chosen = if lenovo { bios_description.filter(|d| !d.trim().is_empty()).or(system_model) } else { system_model };
    chosen.map(|m| cut(m, MAX_TEXT)).filter(|m| !m.is_empty())
}

/// The script's `Get-DiskSerialNumbers`: on a PC with any NVMe disk, the NVMe disks' `AdapterSerialNumber` (an NVMe
/// drive's `SerialNumber` is often the namespace's EUI rather than the sticker); otherwise, with any SATA disk, the SATA
/// disks' `SerialNumber`; otherwise none. USB sticks and virtual disks are never listed. Blank serials are dropped.
pub(crate) fn disk_serials(disks: &[(String, String, String)]) -> Vec<String> {
    let of = |bus: &'static str| disks.iter().filter(move |(b, _, _)| b.eq_ignore_ascii_case(bus));
    let serials: Vec<String> = if of("NVMe").next().is_some() {
        of("NVMe").map(|(_, adapter, _)| cut(adapter, MAX_TEXT)).collect()
    } else if of("SATA").next().is_some() {
        of("SATA").map(|(_, _, serial)| cut(serial, MAX_TEXT)).collect()
    } else {
        Vec::new()
    };
    serials.into_iter().filter(|s| !s.is_empty()).take(MAX_DISK_SERIALS).collect()
}

/// The script's `Get-CellularFacts` and `Get-SimStatus`, from the pass's raw lines. `None` on a PC with no mobile
/// broadband hardware and no modem, which is most of a fleet: that PC has no SIM to speak of, so it says nothing.
///
/// - **The MDM bridge first, netsh only as the fallback.** `MDM_DeviceStatus_CellularIdentities01_01` (`CELL_ID`) gives the
///   IMEI (its `InstanceID`), IMSI, ICCID, phone number and carrier. Parsing `netsh mbn show readyinfo` for the ICCID was
///   what was wrong in the script before September 2026: as SYSTEM it exits 1 and an active eSIM read as "No SIM". netsh
///   still gives the ready state, and the ICCID, phone and carrier when the bridge has none.
/// - **The EID is `MDM_eUICCs_01`**: the active eUICC's `Identifier`, else its `InstanceID` (on that class the node name
///   *is* the EID; `Identifier` may be a hash of it). An inactive one only when none is active.
/// - **`esimImei` is the second executor's IMEI**, when the bridge lists a second `CellularIdentities` instance. The
///   script read it only by swapping SIM slots through WinRT as the signed-in user (a minute, and the cellular
///   registration torn down), off by default; that is not ported, and which executor holds the eSIM on a dual-IMEI modem
///   has not been checked on real hardware.
/// - `simStatus`: no modem but hardware is `modemDisabled`; an active eSIM profile, an ICCID, or a ready state of
///   `Device Ready`, `Ready to power up` or one asking for a SIM PIN is `installed`; an eSIM with no profile is
///   `esimNoProfile`; anything else `notInserted`. The script's sentences ("Yes - SIM Installed (Telstra)") are the
///   server's to write.
pub(crate) fn parse_cellular(stdout: &str) -> Option<Cellular> {
    let lines = |key: &'static str| {
        stdout.lines().filter_map(move |line| line.trim().strip_prefix(key)?.strip_prefix('=')).map(str::trim).collect::<Vec<&str>>()
    };
    let hardware = line_value(stdout, "CELL_HARDWARE").is_some();
    let interfaces = lines("NETSH_IF");
    let ready = lines("NETSH_READY");
    let slot = lines("NETSH_SLOT").join("\n");
    let modem = netsh_field(&interfaces, "Name").is_some()
        && !interfaces.iter().any(|l| l.contains("no Mobile Broadband interface") || l.contains("not running"));
    if !modem && !hardware {
        return None;
    }
    if !modem {
        return Some(Cellular { sim_status: "modemDisabled".to_string(), ..Cellular::default() });
    }

    let ids: Vec<Vec<String>> = lines("CELL_ID").iter().map(|l| l.splitn(5, '|').map(|f| cut(f, MAX_TEXT)).collect()).collect();
    let id_field = |row: usize, field: usize| ids.get(row).and_then(|r| r.get(field)).filter(|v| !v.is_empty()).cloned();
    let imei_like = |v: String| (v.len() >= 14 && v.chars().all(|c| c.is_ascii_digit())).then_some(v);

    let euiccs: Vec<(bool, String, String)> = lines("EUICC")
        .iter()
        .filter_map(|l| {
            let mut f = l.splitn(3, '|');
            Some((f.next()? == "1", f.next()?.trim().to_string(), f.next().unwrap_or("").trim().to_string()))
        })
        .collect();
    let eid = euiccs
        .iter()
        .find(|(active, _, _)| *active)
        .or_else(|| euiccs.first())
        .map(|(_, identifier, instance)| if identifier.is_empty() { instance.clone() } else { identifier.clone() })
        .map(|e| cut(&e, MAX_TEXT))
        .filter(|e| !e.is_empty());

    let esim_profile_state = if slot.contains("eSIM with an active profile") {
        Some("active")
    } else if slot.contains("eSIM with no active profiles") {
        Some("noProfile")
    } else if slot.contains("eSIM") {
        Some("present")
    } else if slot.contains("powered on but empty") {
        Some("slotEmpty")
    } else {
        None
    };
    let ready_state = netsh_field(&ready, "State");
    let iccid = id_field(0, 2).or_else(|| netsh_field(&ready, "SIM ICC Id"));
    let installed = esim_profile_state == Some("active")
        || iccid.is_some()
        || ready_state.as_deref().is_some_and(|s| s.contains("Device Ready") || s.contains("Ready to power up") || s.contains("SIM PIN"));
    let sim_status = if installed {
        "installed"
    } else if esim_profile_state == Some("noProfile") {
        "esimNoProfile"
    } else {
        "notInserted"
    };

    let imei = id_field(0, 0).and_then(imei_like).or_else(|| netsh_field(&interfaces, "Device Id").and_then(imei_like));
    let esim_imei = id_field(1, 0).and_then(imei_like).filter(|second| imei.as_ref() != Some(second));
    Some(Cellular {
        sim_status: sim_status.to_string(),
        ready_state,
        iccid,
        imsi: id_field(0, 1),
        carrier: id_field(0, 4).or_else(|| netsh_field(&interfaces, "Provider Name")),
        phone_number: id_field(0, 3).or_else(|| netsh_field(&ready, "Telephone number")).or_else(|| netsh_field(&ready, "Phone number")),
        imei,
        esim_imei,
        eid,
        esim_profile_state: esim_profile_state.map(str::to_string),
    })
}

/// A `Name : value` line from netsh's output, the label matched ignoring case and the spaces netsh pads it with.
pub(crate) fn netsh_field(lines: &[&str], label: &str) -> Option<String> {
    lines.iter().find_map(|line| {
        let (name, value) = line.split_once(':')?;
        (name.trim().eq_ignore_ascii_case(label)).then(|| cut(value, MAX_TEXT)).filter(|v| !v.is_empty())
    })
}

/// The script's monitor rules over the pass's `MONITOR=` lines (`vot|hcm|vcm|WxH;WxH|maker codes|name codes|serial codes`,
/// the three texts as WMI's UTF-16 code arrays). In order, a monitor is skipped when:
///
/// 1. it is a panel built into the PC ([`INTERNAL_OUTPUTS`]); one with no connection record is kept, as the script kept it;
/// 2. it has no friendly name and is 17 inches or smaller: a laptop panel that does not say how it is connected;
/// 3. its serial is all zeros or shorter than three characters, which is what a monitor with no real serial reports, and
///    an asset keyed on it would merge every such monitor into one.
///
/// At most [`MAX_MONITORS`] are kept.
pub(crate) fn parse_monitors<'a>(lines: impl Iterator<Item = &'a str>) -> Vec<Monitor> {
    lines
        .filter_map(|line| {
            let f: Vec<&str> = line.splitn(7, '|').collect();
            let &[vot, hcm, vcm, modes, maker, name, serial] = f.as_slice() else { return None };
            if vot.trim().parse::<i64>().is_ok_and(|v| INTERNAL_OUTPUTS.contains(&v)) {
                return None;
            }
            let model = from_codes(name);
            let inches = inches_from_cm(hcm.trim().parse().unwrap_or(0), vcm.trim().parse().unwrap_or(0));
            if model.is_none() && inches.is_some_and(|i| i <= 17) {
                return None;
            }
            let serial = from_codes(serial)?;
            if serial.chars().count() < 3 || serial.chars().all(|c| c == '0') {
                return None;
            }
            let resolution = native_resolution(modes);
            Some(Monitor {
                manufacturer_code: from_codes(maker),
                model,
                serial,
                diagonal_inches: inches,
                width_pixels: resolution.map(|(w, _)| w),
                height_pixels: resolution.map(|(_, h)| h),
            })
        })
        .take(MAX_MONITORS)
        .collect()
}

/// The diagonal in whole inches from the EDID's maximum image size in centimetres, as the script rounded it. `None` when
/// either side is missing (a projector, or a monitor that leaves the size out reports 0).
pub(crate) fn inches_from_cm(horizontal_cm: u32, vertical_cm: u32) -> Option<u32> {
    if horizontal_cm == 0 || vertical_cm == 0 {
        return None;
    }
    let diagonal = f64::from(horizontal_cm).hypot(f64::from(vertical_cm)) / 2.54;
    Some(diagonal.round() as u32).filter(|&i| i > 0)
}

/// The native resolution: the listed mode with the most pixels, as the script took it. A monitor lists its preferred
/// (native) timing among the others and no larger one, so the largest is the panel's own. `None` when nothing is listed.
pub(crate) fn native_resolution(modes: &str) -> Option<(u32, u32)> {
    modes
        .split(';')
        .filter_map(|mode| {
            let (w, h) = mode.trim().split_once('x')?;
            Some((w.parse::<u32>().ok()?, h.parse::<u32>().ok()?))
        })
        .filter(|&(w, h)| w > 0 && h > 0)
        .fold(None, |best: Option<(u32, u32)>, mode| match best {
            Some(b) if u64::from(b.0) * u64::from(b.1) >= u64::from(mode.0) * u64::from(mode.1) => Some(b),
            _ => Some(mode),
        })
}

/// A WmiMonitorID text field, printed as its comma-separated UTF-16 codes: the codes up to the first 0, control
/// characters dropped, trimmed, cut to [`MAX_TEXT`]. `None` when nothing is left.
pub(crate) fn from_codes(codes: &str) -> Option<String> {
    let units: Vec<u16> = codes.split(',').map_while(|c| c.trim().parse::<u16>().ok()).take_while(|&c| c != 0).collect();
    let text: String = char::decode_utf16(units).filter_map(Result::ok).filter(|c| !c.is_control()).collect();
    Some(cut(&text, MAX_TEXT)).filter(|t| !t.is_empty())
}

fn cut(text: &str, max: usize) -> String {
    text.trim().chars().take(max).collect::<String>().trim().to_string()
}

#[cfg(test)]
mod tests {
    use super::*;

    fn codes(text: &str) -> String {
        text.encode_utf16().chain([0, 0, 0]).map(|c| c.to_string()).collect::<Vec<_>>().join(",")
    }

    fn monitor_line(vot: &str, hcm: u32, vcm: u32, modes: &str, maker: &str, name: &str, serial: &str) -> String {
        format!("{vot}|{hcm}|{vcm}|{modes}|{}|{}|{}", codes(maker), codes(name), codes(serial))
    }

    #[test]
    fn the_json_is_the_shape_the_server_reads() {
        // Pinned against HardwareInventoryTests.TheAgentsJsonIsRead on the server: rename a field on one side alone and
        // the server drops it silently.
        let inventory = HardwareInventory {
            machine: Some(MachineFacts {
                manufacturer: Some("HP".into()),
                model: Some("HP ProBook 440 G9".into()),
                memory_bytes: Some(17_179_869_184),
                cpu: Some("12th Gen Intel(R) Core(TM) i5-1235U".into()),
                system_disk_bytes: Some(512_110_190_592),
                battery_present: Some(true),
                domain_joined: Some(false),
                disk_serials: Some(vec!["ACE4_0000_0000_0001.".into()]),
            }),
            cellular: Some(Cellular {
                sim_status: "installed".into(),
                ready_state: Some("Device Ready".into()),
                iccid: Some("8900000000000000001".into()),
                imsi: Some("001010000000001".into()),
                carrier: Some("Example Mobile".into()),
                phone_number: Some("+61491570156".into()),
                imei: Some("350000000000001".into()),
                esim_imei: Some("350000000000002".into()),
                eid: Some("89049032000000000000000000000001".into()),
                esim_profile_state: Some("active".into()),
            }),
            monitors: Some(vec![Monitor {
                manufacturer_code: Some("DEL".into()),
                model: Some("DELL P2422H".into()),
                serial: "ABC1234".into(),
                diagonal_inches: Some(24),
                width_pixels: Some(1920),
                height_pixels: Some(1080),
            }]),
        };
        assert_eq!(
            serde_json::to_string(&inventory).unwrap(),
            r#"{"machine":{"manufacturer":"HP","model":"HP ProBook 440 G9","memoryBytes":17179869184,"cpu":"12th Gen Intel(R) Core(TM) i5-1235U","systemDiskBytes":512110190592,"batteryPresent":true,"domainJoined":false,"diskSerials":["ACE4_0000_0000_0001."]},"cellular":{"simStatus":"installed","readyState":"Device Ready","iccid":"8900000000000000001","imsi":"001010000000001","carrier":"Example Mobile","phoneNumber":"+61491570156","imei":"350000000000001","esimImei":"350000000000002","eid":"89049032000000000000000000000001","esimProfileState":"active"},"monitors":[{"manufacturerCode":"DEL","model":"DELL P2422H","serial":"ABC1234","diagonalInches":24,"widthPixels":1920,"heightPixels":1080}]}"#
        );
        // Unknown is absent, never null or empty.
        assert_eq!(serde_json::to_string(&HardwareInventory::default()).unwrap(), "{}");
    }

    #[test]
    fn a_desktop_with_no_modem_reports_its_machine_and_no_cellular() {
        let out = "MANUFACTURER=Dell Inc.\nMODEL=OptiPlex 7010\nSKU=0B3C\nBIOS_VERSION=1.2.3\nBIOS_DESCRIPTION=1.2.3\n\
                   MEMORY_BYTES=34359738368\nDOMAIN=True\nCPU=13th Gen Intel(R) Core(TM) i7-13700\nSYSTEM_DISK_BYTES=1024209543168\n\
                   BATTERY=0\nPDISK=SATA||  S5ABC123  \nPDISK=USB||USBSERIAL\nPDISKS_READ=1\n\
                   NETSH_IF=The Mobile Broadband Service (wwansvc) is not running.\nMONITORS_READ=1\n";
        let inventory = parse(out);
        let machine = inventory.machine.unwrap();
        assert_eq!(machine.manufacturer.as_deref(), Some("Dell Inc."));
        assert_eq!(machine.model.as_deref(), Some("OptiPlex 7010"));
        assert_eq!(machine.memory_bytes, Some(34_359_738_368));
        assert_eq!(machine.system_disk_bytes, Some(1_024_209_543_168));
        assert_eq!(machine.battery_present, Some(false));
        assert_eq!(machine.domain_joined, Some(true));
        assert_eq!(machine.disk_serials, Some(vec!["S5ABC123".to_string()]));
        assert_eq!(inventory.cellular, None, "no modem and no hardware says nothing, not \"no SIM\"");
        assert_eq!(inventory.monitors, Some(Vec::new()), "read, and none attached");
    }

    #[test]
    fn a_pass_that_read_nothing_reports_nothing_rather_than_none() {
        let inventory = parse("");
        assert_eq!(inventory, HardwareInventory::default());
        assert_eq!(serde_json::to_string(&inventory).unwrap(), "{}");
        // A failed disk read is absent, not an empty list; an unreadable flag is absent, not false.
        let machine = parse("MANUFACTURER=HP\nBATTERY=\nDOMAIN=maybe\n").machine.unwrap();
        assert_eq!((machine.disk_serials, machine.battery_present, machine.domain_joined), (None, None, None));
    }

    #[test]
    fn a_lenovo_is_named_by_its_bios_description() {
        assert_eq!(model_for(Some("LENOVO"), Some("21AHS0AB00"), Some("ThinkPad T14 Gen 3")).as_deref(), Some("ThinkPad T14 Gen 3"));
        assert_eq!(model_for(Some("LENOVO"), Some("21AHS0AB00"), Some("  ")).as_deref(), Some("21AHS0AB00"));
        assert_eq!(model_for(Some("HP"), Some("HP EliteBook 840 G10"), Some("U70 Ver. 01.02.03")).as_deref(), Some("HP EliteBook 840 G10"));
        assert_eq!(model_for(None, None, Some("anything")), None);
    }

    #[test]
    fn disk_serials_prefer_nvme_adapters_then_sata_then_nothing() {
        let d = |b: &str, a: &str, s: &str| (b.to_string(), a.to_string(), s.to_string());
        assert_eq!(disk_serials(&[d("NVMe", "ACE4_01.", "eui.1"), d("SATA", "", "S5X"), d("NVMe", "", "eui.2")]), vec!["ACE4_01."]);
        assert_eq!(disk_serials(&[d("SATA", "", " S5X "), d("USB", "", "U1")]), vec!["S5X"]);
        assert!(disk_serials(&[d("USB", "", "U1"), d("Virtual", "", "V1")]).is_empty());
    }

    #[test]
    fn monitors_keep_external_ones_and_apply_the_scripts_filters() {
        let lines = [
            monitor_line("10", 53, 30, "1920x1080;2560x1440;1280x720", "DEL", "DELL P2422H", "ABC1234"),
            // Built in: eDP, LVDS, and "internal" in both spellings.
            monitor_line("11", 31, 17, "1920x1200", "AUO", "", "0"),
            monitor_line("6", 31, 17, "1920x1200", "LGD", "", "12345"),
            monitor_line("2147483648", 31, 17, "1920x1200", "BOE", "", "12345"),
            monitor_line("-2147483648", 31, 17, "1920x1200", "BOE", "", "12345"),
            // Nameless and 17" or smaller: a panel that does not say how it is connected.
            monitor_line("", 34, 19, "1920x1080", "SHP", "", "SER999"),
            // Serials that are no serial.
            monitor_line("10", 60, 34, "3840x2160", "SAM", "LS27A600U", "0000000"),
            monitor_line("10", 60, 34, "3840x2160", "SAM", "LS27A600U", "12"),
            // No connection record and no size: kept.
            monitor_line("", 0, 0, "", "HWP", "HP E24 G5", "CN4123ABC"),
        ];
        let monitors = parse_monitors(lines.iter().map(String::as_str));
        assert_eq!(monitors.len(), 2);
        assert_eq!(
            monitors[0],
            Monitor {
                manufacturer_code: Some("DEL".into()),
                model: Some("DELL P2422H".into()),
                serial: "ABC1234".into(),
                diagonal_inches: Some(24),
                width_pixels: Some(2560),
                height_pixels: Some(1440),
            }
        );
        assert_eq!((monitors[1].serial.as_str(), monitors[1].diagonal_inches, monitors[1].width_pixels), ("CN4123ABC", None, None));
    }

    #[test]
    fn a_large_nameless_monitor_is_kept() {
        let line = monitor_line("5", 60, 34, "1920x1080", "ACI", "", "L9LMQS123456");
        let monitors = parse_monitors(std::iter::once(line.as_str()));
        assert_eq!((monitors[0].model.clone(), monitors[0].diagonal_inches), (None, Some(27)));
    }

    #[test]
    fn the_monitor_list_is_capped() {
        let lines: Vec<String> = (0..40).map(|i| monitor_line("10", 53, 30, "1920x1080", "DEL", "DELL P2422H", &format!("SER{i:04}"))).collect();
        assert_eq!(parse_monitors(lines.iter().map(String::as_str)).len(), MAX_MONITORS);
    }

    #[test]
    fn size_comes_from_centimetres() {
        assert_eq!(inches_from_cm(53, 30), Some(24)); // 60.9 cm: a 24" panel
        assert_eq!(inches_from_cm(60, 34), Some(27));
        assert_eq!(inches_from_cm(31, 17), Some(14));
        assert_eq!(inches_from_cm(0, 30), None);
        assert_eq!(inches_from_cm(30, 0), None);
    }

    #[test]
    fn the_native_resolution_is_the_largest_mode() {
        assert_eq!(native_resolution("1920x1080;3840x2160;2560x1440"), Some((3840, 2160)));
        assert_eq!(native_resolution("1920x1200;1920x1080"), Some((1920, 1200)));
        assert_eq!(native_resolution("0x0;junk;"), None);
        assert_eq!(native_resolution(""), None);
    }

    #[test]
    fn edid_text_stops_at_the_first_zero_and_drops_control_characters() {
        assert_eq!(from_codes(&codes("DELL P2422H")).as_deref(), Some("DELL P2422H"));
        assert_eq!(from_codes("65,66,10,67,0,68"), Some("ABC".to_string()));
        assert_eq!(from_codes("0,0,0"), None);
        assert_eq!(from_codes(""), None);
    }

    /// What a Surface Pro with an active eSIM printed, the identifiers replaced with made-up ones.
    fn surface_output() -> String {
        "CELL_HARDWARE=1\n\
         NETSH_IF=There is 1 interface on the system:\n\
         NETSH_IF=Name               : Mobile\n\
         NETSH_IF=Device Id          : 350000000000009\n\
         NETSH_IF=Provider Name      : Netsh Carrier\n\
         EUICC=0|HASHED|89049032000000000000000000000002\n\
         EUICC=1||89049032000000000000000000000001\n\
         CELL_ID=350000000000001|001010000000001|8900000000000000001||Example Mobile\n\
         NETSH_READY=Ready info for interface Mobile:\n\
         NETSH_READY=    State            : Device Ready\n\
         NETSH_READY=    Telephone number : +61491570156\n\
         NETSH_SLOT=Slot 0 : Slot state: eSIM with an active profile\n"
            .to_string()
    }

    #[test]
    fn cellular_reads_the_bridge_first_and_netsh_second() {
        let cellular = parse_cellular(&surface_output()).unwrap();
        assert_eq!(
            cellular,
            Cellular {
                sim_status: "installed".into(),
                ready_state: Some("Device Ready".into()),
                iccid: Some("8900000000000000001".into()),
                imsi: Some("001010000000001".into()),
                carrier: Some("Example Mobile".into()),
                phone_number: Some("+61491570156".into()),
                imei: Some("350000000000001".into()),
                esim_imei: None,
                eid: Some("89049032000000000000000000000001".into()),
                esim_profile_state: Some("active".into()),
            }
        );
    }

    #[test]
    fn with_no_bridge_answer_netsh_fills_in() {
        let out = "NETSH_IF=Name : Cellular\nNETSH_IF=Device Id : 350000000000009\nNETSH_IF=Provider Name : Netsh Carrier\n\
                   NETSH_READY=State : SIM not inserted\nNETSH_SLOT=Slot 0 : Slot state: powered on but empty\n";
        let cellular = parse_cellular(out).unwrap();
        assert_eq!(cellular.sim_status, "notInserted");
        assert_eq!(cellular.ready_state.as_deref(), Some("SIM not inserted"));
        assert_eq!(cellular.imei.as_deref(), Some("350000000000009"));
        assert_eq!(cellular.carrier.as_deref(), Some("Netsh Carrier"));
        assert_eq!(cellular.esim_profile_state.as_deref(), Some("slotEmpty"));
        assert_eq!((cellular.iccid, cellular.eid), (None, None));
    }

    #[test]
    fn an_esim_with_no_profile_and_a_second_executor() {
        let out = "NETSH_IF=Name : Mobile\nEUICC=0||89049032000000000000000000000003\n\
                   CELL_ID=350000000000001|||| \nCELL_ID=350000000000002||||\n\
                   NETSH_READY=State : Not initialized\nNETSH_SLOT=Slot 1 : Slot state: eSIM with no active profiles\n";
        let cellular = parse_cellular(out).unwrap();
        assert_eq!(cellular.sim_status, "esimNoProfile");
        assert_eq!(cellular.esim_profile_state.as_deref(), Some("noProfile"));
        assert_eq!(cellular.eid.as_deref(), Some("89049032000000000000000000000003"), "an inactive eUICC when none is active");
        assert_eq!(cellular.esim_imei.as_deref(), Some("350000000000002"));
        assert_eq!(cellular.carrier, None, "a blank carrier is unknown, not \"\"");
    }

    #[test]
    fn hardware_with_no_working_modem_is_modem_disabled_and_no_hardware_is_nothing() {
        let disabled = parse_cellular("CELL_HARDWARE=1\nNETSH_IF=There is no Mobile Broadband interface\n").unwrap();
        assert_eq!(disabled, Cellular { sim_status: "modemDisabled".into(), ..Cellular::default() });
        assert_eq!(parse_cellular("NETSH_IF=The Mobile Broadband Service (wwansvc) is not running.\n"), None);
        assert_eq!(parse_cellular(""), None, "an empty netsh answer is not a modem, unlike the script's reading");
    }

    #[test]
    fn every_status_word_is_one_the_server_knows() {
        for out in [surface_output(), "CELL_HARDWARE=1\n".to_string(), "NETSH_IF=Name : M\n".to_string()] {
            let cellular = parse_cellular(&out).unwrap();
            assert!(SIM_STATUSES.contains(&cellular.sim_status.as_str()), "{}", cellular.sim_status);
            assert!(cellular.esim_profile_state.as_deref().is_none_or(|s| ESIM_PROFILE_STATES.contains(&s)));
        }
    }

    #[test]
    fn sent_when_changed_or_a_day_old() {
        let sent = Sent { json: "{\"a\":1}".into(), at: 1_000_000 };
        assert!(due("{\"a\":1}", None, 1_000_000), "nothing accepted yet");
        assert!(!due("{\"a\":1}", Some(&sent), 1_000_000 + 3600), "unchanged, an hour later");
        assert!(due("{\"a\":2}", Some(&sent), 1_000_000 + 3600), "changed");
        assert!(due("{\"a\":1}", Some(&sent), 1_000_000 + RESEND_AFTER_SECS), "a day old");
        assert!(due("{\"a\":1}", Some(&sent), 1_000_000 - 60), "a stamp from a clock that was ahead");
    }

    /// IP-1134: Falcon blocks the pass when it is on the command line, so the command carries only the file's path.
    #[test]
    fn collect_runs_the_pass_from_a_file_never_inline() {
        let path = config::hardware_inventory_script_path();
        let command = command(&path);
        assert_eq!(command.get_program(), POWERSHELL);
        let args: Vec<String> = command.get_args().map(|arg| arg.to_string_lossy().into_owned()).collect();
        assert_eq!(args, ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", &path.to_string_lossy()]);
        let state = config::hardware_inventory_state_path().to_string_lossy().into_owned();
        let in_state_dir = state.strip_suffix("hardware-inventory.json").unwrap().to_string() + "hardware-inventory.ps1";
        assert_eq!(path.to_string_lossy(), in_state_dir, "beside the inventory's state, in the agent's state directory");
        for inline in ["-Command", "-EncodedCommand", "-c", "-ec", "-enc", "-e"] {
            assert!(!args.iter().any(|arg| arg.eq_ignore_ascii_case(inline)), "{inline}");
        }
        assert!(!args.iter().any(|arg| arg.contains("Get-CimInstance")), "no script text on the command line");

        // What collect writes: the BOM, then the pass, which itself starts with the UTF-8 output line.
        let file = std::env::temp_dir().join(format!("kintsugi-hardware-inventory-test-{}.ps1", std::process::id()));
        write_script(&file).unwrap();
        let bytes = std::fs::read(&file).unwrap();
        let _ = std::fs::remove_file(&file);
        assert_eq!(&bytes[..3], &[0xEF, 0xBB, 0xBF]);
        assert!(bytes[3..].starts_with(UTF8_OUTPUT.as_bytes()));
        assert_eq!(&bytes[3..], script().as_bytes());
    }

    #[test]
    fn the_script_reads_the_scripts_sources_and_shares_the_machine_probe() {
        let s = script();
        assert!(s.starts_with(UTF8_OUTPUT));
        assert!(s.contains(MACHINE_PROBE) && s.contains(SHOW_FUNCTION));
        for source in ["MDM_eUICCs_01", "MDM_DeviceStatus_CellularIdentities01_01", "WmiMonitorID", "WmiMonitorBasicDisplayParams", "WmiMonitorListedSupportedSourceModes", "WmiMonitorConnectionParams", "AdapterSerialNumber"] {
            assert!(s.contains(source), "{source}");
        }
        // Reads only, but for the two demand-start services the script also started.
        for forbidden in ["Remove-", "Set-", "Stop-", "Restart-", "Clear-", "New-Item", "Out-File", "schtasks", "SetCurrentSlot"] {
            assert!(!s.contains(forbidden), "{forbidden}");
        }
        assert_eq!(s.matches("Start-Service").count(), 2);
        assert!(s.contains("{1,64}"), "format! must leave the pattern's braces single");
    }
}
