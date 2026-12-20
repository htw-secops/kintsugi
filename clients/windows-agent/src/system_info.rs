use std::collections::{BTreeMap, HashMap, HashSet};
use std::net::UdpSocket;
use std::path::PathBuf;
use std::process::Command;

use anyhow::{Context, Result};
use serde::Serialize;
use winreg::enums::{HKEY_CURRENT_USER, HKEY_LOCAL_MACHINE, HKEY_USERS, KEY_READ, KEY_WOW64_32KEY, KEY_WOW64_64KEY};
use winreg::RegKey;

#[derive(Debug, Clone, PartialEq, Eq, Hash, Serialize)]
pub struct InstalledApp {
    pub name: String,
    pub version: String,
    /// Name of another reported app that manages this one (e.g. "winget" for a winget package).
    /// Must match that app's own `name` exactly — the backend links a child to its manager by
    /// matching this against another entry's `name` in the same report.
    #[serde(rename = "packageManager", skip_serializing_if = "Option::is_none")]
    pub package_manager: Option<String>,
    /// Whatever stably names this application: the package id for a winget/Chocolatey entry, or
    /// the application's own key name under the uninstall registry for a plain install. Both the
    /// AI-authored scripts and the server-written package-manager ones receive this as `--appId`
    /// and address the application by it, so it must not be a display name.
    #[serde(rename = "applicationIdentifier", skip_serializing_if = "Option::is_none")]
    pub application_identifier: Option<String>,
    /// The latest version available, when known independently of any upgrade research — for
    /// package-manager entries, read straight from that manager's own catalog. Lets the backend
    /// tell whether an update is available without having to research it separately.
    #[serde(rename = "availableVersion", skip_serializing_if = "Option::is_none")]
    pub available_version: Option<String>,
    /// The manager's own verdict on whether an update is pending, independent of any version
    /// string. Mirrors `ApplicationEntry.UpdateAvailable` on the server and the same field in the
    /// Linux agent, where Flatpak and Snap both ship rebuilds under an unchanged version (and
    /// Flatpak often has no version to print at all), so their verdict has to travel separately or
    /// the server's version comparison calls them current. Here only winget rows set it, from the
    /// Available column of the same listing (see `winget_rows`): the server's comparison is against
    /// one latest version per application name, which is wrong when several winget packages share a
    /// name. `choco outdated` is a separate command whose failure would read as "all current", so
    /// Chocolatey rows stay `None`.
    #[serde(rename = "updateAvailable", skip_serializing_if = "Option::is_none")]
    pub update_available: Option<bool>,
    /// `Some(true)` when this application was found only in per-user installs, never machine-wide.
    /// Such a row exists only while a user's registry hive is loaded, so its version is the lowest
    /// among whoever is signed in and changes with them (see [`keep_one_per_name`]). The server must
    /// not close a failure on it as already fixed: user A's failed update would look done the moment
    /// A signs out and only user B's newer copy is left. Never serialized as `false`: absent means
    /// machine-wide, or not a registry install at all.
    #[serde(rename = "perUserOnly", skip_serializing_if = "Option::is_none")]
    pub per_user_only: Option<bool>,
}

/// Returns the machine's hostname.
pub fn hostname() -> Result<String> {
    gethostname::gethostname()
        .into_string()
        .map_err(|raw| anyhow::anyhow!("hostname is not valid UTF-8: {raw:?}"))
}

/// Values a PC's SMBIOS serial number field is routinely filled with by manufacturers who didn't
/// bother — a real and common Windows failure mode with no macOS equivalent, where the serial is
/// always present and always unique.
///
/// This matters far more than a cosmetic blank field: the serial number is this host's identity.
/// `CaService` stamps it into the client certificate's subject CN, and `[RequireAgentIdentity]`
/// compares that CN against the serial each request body claims. Two machines sharing a
/// placeholder serial would share one host record, one certificate, and each other's reported
/// inventory and patch results.
///
/// Deliberately identical to the Linux agent's `PLACEHOLDER_SERIALS`: both agents read the same
/// SMBIOS field and inherit the same junk from the same board vendors, so a string worth screening
/// on one is worth screening on the other. Kept identical rather than trimmed, even though the
/// length floor in [`is_usable_serial_number`] makes `"0"`, `"na"`, `"n/a"` and `"oem"` unreachable
/// here (and covers Linux's `""` and `"1"`, which is why those two are absent) — the floor is the
/// kind of thing that gets relaxed later, and a list that has to be re-derived from another
/// platform's is how the two drift apart.
const PLACEHOLDER_SERIAL_NUMBERS: &[&str] = &[
    "to be filled by o.e.m.",
    "to be filled by o.e.m",
    "fill by oem",
    "oem",
    "system serial number",
    "chassis serial number",
    "default string",
    "none",
    "empty",
    "n/a",
    "na",
    "not applicable",
    "not specified",
    "0",
    "0123456789",
    "123456789",
    "xxxxxxx",
    "invalid",
    "unknown",
];

/// SMBIOS system UUIDs that are constants rather than identities, screened separately because the
/// UUID is a candidate identity in its own right (see [`choose_serial_number`]).
///
/// The all-zero form is caught by the filler screening in [`is_usable_serial_number`] on its own;
/// these two are not. `FFFFFFFF-...` means the vendor left the field out, and
/// `03000200-0400-0500-0006-000700080009` is a fixed value shipped by some VMware and Dell
/// firmware — structurally plausible, and identical on every machine carrying it, so accepting it
/// would enroll a whole fleet as one host.
const PLACEHOLDER_SYSTEM_UUIDS: &[&str] = &[
    "00000000-0000-0000-0000-000000000000",
    "ffffffff-ffff-ffff-ffff-ffffffffffff",
    "03000200-0400-0500-0006-000700080009",
];

fn is_usable_serial_number(candidate: &str) -> bool {
    let trimmed = candidate.trim();
    if trimmed.len() < 4 {
        return false;
    }
    let lowered = trimmed.to_lowercase();
    if PLACEHOLDER_SERIAL_NUMBERS.contains(&lowered.as_str()) {
        return false;
    }
    // A field padded out with a single repeated character ("0000000", "XXXXXXXX") is a placeholder
    // in every practical sense even when it isn't one of the exact strings above.
    if trimmed.chars().all(|c| c == trimmed.chars().next().unwrap_or(' ')) {
        return false;
    }
    // The same filler character set the Linux agent's `usable_serial` screens on, which catches
    // mixed fillers ("0-0-0-0", "0000.0000") that the single-character rule above lets through.
    !trimmed.chars().all(|c| matches!(c, '0' | 'x' | 'X' | '.' | '-' | ' '))
}

/// Screens a candidate SMBIOS system UUID: everything [`is_usable_serial_number`] rejects, plus the
/// vendor constants in [`PLACEHOLDER_SYSTEM_UUIDS`].
fn is_usable_system_uuid(candidate: &str) -> bool {
    is_usable_serial_number(candidate) && !PLACEHOLDER_SYSTEM_UUIDS.contains(&candidate.trim().to_lowercase().as_str())
}

/// Labels for the sources [`choose_serial_number`] picks between, so the log names exactly which
/// field this host's identity came from — the first question worth asking when a host enrolls under
/// something an administrator doesn't recognize.
const REGISTRY_SERIAL_SOURCE: &str = r"HKLM\HARDWARE\DESCRIPTION\System\BIOS\SystemSerialNumber";
const MACHINE_GUID_SOURCE: &str = r"HKLM\SOFTWARE\Microsoft\Cryptography\MachineGuid";

/// The firmware identity fields this host's SMBIOS tables carry, read in one pass by
/// [`read_firmware_identity`]. Every field is optional: a class can be absent, an instance can be
/// missing, and a vendor can leave any individual field blank — which is the whole reason
/// [`serial_number`] walks a chain rather than trusting one source.
#[derive(Debug, Default, PartialEq, Eq)]
struct FirmwareIdentity {
    /// The serial Windows reports on `Win32_BIOS` — in practice the system serial, and the value an
    /// administrator reads off the chassis sticker. Observed populated on hardware whose
    /// [`REGISTRY_SERIAL_SOURCE`] value is absent, which is why this chain exists at all.
    bios_serial: Option<String>,
    /// SMBIOS type 1 system serial (`Win32_ComputerSystemProduct.IdentifyingNumber`) — the same
    /// field [`REGISTRY_SERIAL_SOURCE`] is populated from, asked for the other way round.
    product_serial: Option<String>,
    /// SMBIOS type 2 baseboard serial, and reachable *only* here: the BIOS registry key exposes the
    /// baseboard's manufacturer, product and version and no serial at all, so the registry-only
    /// path could never have found it however hard it looked. Whitebox builds and plenty of OEM
    /// desktops leave the system serial blank with a real board serial present.
    baseboard_serial: Option<String>,
    /// SMBIOS type 3 chassis serial. `SMBIOSAssetTag` sits beside it on the same class and is
    /// deliberately *not* read: an asset tag is administrator-assigned, frequently identical across
    /// a purchase batch, and identity is the one thing that must not be shared.
    enclosure_serial: Option<String>,
    /// SMBIOS type 1 system UUID. Not a serial, but per-machine, populated on nearly all physical
    /// hardware, and set per-VM by every hypervisor — see [`choose_serial_number`] for why it
    /// outranks the `MachineGuid`.
    uuid: Option<String>,
}

/// Reads all five firmware identity fields in one PowerShell pass. Five separate `Get-CimInstance`
/// invocations would cost five process starts on the critical path of service startup (`Agent::new`
/// resolves the serial before it can do anything else), and this is only reached on a host whose
/// registry serial is already missing.
///
/// Three details are load-bearing:
///
/// * `-ErrorAction SilentlyContinue` per query rather than one `$ErrorActionPreference = 'Stop'` —
///   `Win32_SystemEnclosure` is absent on some virtual hardware, and stopping at the first failure
///   would throw away a `Win32_BIOS` serial that had already been read successfully.
/// * `Select-Object -First 1` — `Win32_SystemEnclosure` and `Win32_BaseBoard` are multi-instance
///   classes, and an unpinned query on a two-enclosure chassis makes `ConvertTo-Json` emit an
///   *array* where an object is expected. Exactly the shape of failure the `winget list` parser
///   below exists to survive, so it is pinned here and tolerated in [`parse_firmware_identity`].
/// * CIM, not WMI (`Get-WmiObject`) — the `wmic` CLI was removed in Windows 11 24H2 and
///   `Get-WmiObject` is deprecated alongside it; `Get-CimInstance` is what remains.
const FIRMWARE_IDENTITY_SCRIPT: &str = r#"
$product = Get-CimInstance Win32_ComputerSystemProduct -ErrorAction SilentlyContinue | Select-Object -First 1
$bios = Get-CimInstance Win32_BIOS -ErrorAction SilentlyContinue | Select-Object -First 1
$baseboard = Get-CimInstance Win32_BaseBoard -ErrorAction SilentlyContinue | Select-Object -First 1
$enclosure = Get-CimInstance Win32_SystemEnclosure -ErrorAction SilentlyContinue | Select-Object -First 1
[pscustomobject]@{
    biosSerial = $bios.SerialNumber
    productSerial = $product.IdentifyingNumber
    baseboardSerial = $baseboard.SerialNumber
    enclosureSerial = $enclosure.SerialNumber
    uuid = $product.UUID
} | ConvertTo-Json -Compress
"#;

/// Four CIM queries are seconds, but this runs in `Agent::new` on a service start, when WMI may itself still be starting
/// after a boot, and a pass killed here falls to the lower rungs of the serial chain (the UUID, `MachineGuid`). So it gets
/// the most generous of the inventory budgets, the hardware inventory's two minutes, not BitLocker's one. It had none
/// before IP-1166: `run_powershell` waited for ever, and a hung WMI provider held the service before its first check-in.
const FIRMWARE_IDENTITY_BUDGET: std::time::Duration = std::time::Duration::from_secs(120);

/// **From a file, never inline** (IP-1166): the four `Get-CimInstance` reads on SYSTEM PowerShell's command line are the
/// kind of recon CrowdStrike Falcon blocks (see `os_update::run_powershell_file_within`). The exit code means what it did:
/// every query is `SilentlyContinue` and the last command is `ConvertTo-Json`, so both forms exit 0 whatever was read.
/// The state directory exists by the time this runs: `install.ps1` makes it before its `--check-in`, and the service's
/// `logging::init` (whose log lives there) runs before `Agent::new`.
fn read_firmware_identity() -> FirmwareIdentity {
    match crate::os_update::run_powershell_file_within(&crate::config::firmware_identity_script_path(), FIRMWARE_IDENTITY_SCRIPT, FIRMWARE_IDENTITY_BUDGET) {
        Ok(output) if output.status.success() => parse_firmware_identity(&String::from_utf8_lossy(&output.stdout)),
        Ok(output) => {
            crate::logging::warn(&format!(
                "could not read this machine's SMBIOS identity fields — PowerShell exited with {}: {}",
                output.status,
                String::from_utf8_lossy(&output.stderr).trim()
            ));
            FirmwareIdentity::default()
        }
        Err(err) => {
            crate::logging::warn(&format!("could not run PowerShell to read this machine's SMBIOS identity fields: {err:#}"));
            FirmwareIdentity::default()
        }
    }
}

/// Parses [`FIRMWARE_IDENTITY_SCRIPT`]'s output. Takes a `&str` so the real captured shapes — an
/// object, an array, every field null — are exercised by tests, the same reason the `winget list`
/// and `choco list` parsers below do.
fn parse_firmware_identity(json: &str) -> FirmwareIdentity {
    let Ok(parsed) = serde_json::from_str::<serde_json::Value>(json.trim()) else {
        crate::logging::warn(&format!(
            "could not parse the SMBIOS identity fields PowerShell reported: {}",
            json.trim()
        ));
        return FirmwareIdentity::default();
    };

    // An array is tolerated rather than expected: the script pins one instance per class, but an
    // array is what an unpinned multi-instance query produces, and reading its first element beats
    // reporting nothing at all if that pinning is ever lost.
    let fields = match &parsed {
        serde_json::Value::Array(items) => items.first(),
        other => Some(other),
    };
    let Some(fields) = fields else {
        return FirmwareIdentity::default();
    };

    // `ConvertTo-Json` writes a blank or absent SMBIOS field as `null` or as an empty string
    // depending on the vendor; both mean "nothing here", and neither should reach the screening as
    // a candidate.
    let field = |name: &str| {
        fields
            .get(name)
            .and_then(serde_json::Value::as_str)
            .map(str::trim)
            .filter(|value| !value.is_empty())
            .map(str::to_string)
    };

    FirmwareIdentity {
        bios_serial: field("biosSerial"),
        product_serial: field("productSerial"),
        baseboard_serial: field("baseboardSerial"),
        enclosure_serial: field("enclosureSerial"),
        uuid: field("uuid"),
    }
}

/// Which source [`serial_number`] settled on, and the value it yielded.
#[derive(Debug, PartialEq, Eq)]
struct SerialNumberChoice<'a> {
    source: &'a str,
    value: &'a str,
}

/// The ordered choice at the heart of [`serial_number`], split out from the reading so the ordering
/// itself is unit-testable: none of these sources can be faked under mingw+Wine, which runs this
/// crate's tests but has neither a registry nor CIM (see the Cargo.toml notes and CLAUDE.md).
///
/// The order is by how well each field identifies *this physical machine*, and it deliberately puts
/// both hardware serials the vendor may have set ahead of anything Windows generated:
///
/// 1. the registry system serial — what an administrator sees on the sticker and in every asset
///    system, and the closest analogue to what the macOS agent reports;
/// 2. `Win32_BIOS.SerialNumber`, then `Win32_ComputerSystemProduct.IdentifyingNumber` — the same
///    field by two other routes, either of which can be populated where the registry value is not;
/// 3. the baseboard, then the chassis serial — a different physical part than the one the asset
///    system names, but a real vendor-set serial for this machine;
/// 4. the SMBIOS system UUID — not a serial, but per-machine and per-VM;
/// 5. the `MachineGuid`, last and reluctantly. See [`machine_guid`].
fn choose_serial_number<'a>(
    registry_serial: Option<&'a str>,
    firmware: &'a FirmwareIdentity,
    machine_guid: Option<&'a str>,
) -> Option<SerialNumberChoice<'a>> {
    let serial_candidates: [(&'a str, Option<&'a str>); 5] = [
        (REGISTRY_SERIAL_SOURCE, registry_serial),
        ("Win32_BIOS.SerialNumber", firmware.bios_serial.as_deref()),
        ("Win32_ComputerSystemProduct.IdentifyingNumber", firmware.product_serial.as_deref()),
        ("Win32_BaseBoard.SerialNumber", firmware.baseboard_serial.as_deref()),
        ("Win32_SystemEnclosure.SerialNumber", firmware.enclosure_serial.as_deref()),
    ];

    for (source, candidate) in serial_candidates {
        if let Some(value) = candidate.map(str::trim).filter(|value| is_usable_serial_number(value)) {
            return Some(SerialNumberChoice { source, value });
        }
    }

    if let Some(value) = firmware.uuid.as_deref().map(str::trim).filter(|value| is_usable_system_uuid(value)) {
        return Some(SerialNumberChoice { source: "Win32_ComputerSystemProduct.UUID", value });
    }

    machine_guid
        .map(str::trim)
        .filter(|value| is_usable_serial_number(value))
        .map(|value| SerialNumberChoice { source: MACHINE_GUID_SOURCE, value })
}

/// This host's stable unique identifier: the vendor-set hardware serial wherever one can be found,
/// and a Windows-generated identifier only when none can. See [`choose_serial_number`] for the
/// order and the reasoning behind it.
///
/// Returns an error rather than any fallback value if every source comes up empty. Enrolling under
/// a non-unique identifier is worse than not enrolling: it would silently merge this host's record
/// with another machine's.
///
/// Called exactly once per process, by `Agent::new` — which is what makes the PowerShell pass in
/// [`read_firmware_identity`] affordable.
pub fn serial_number() -> Result<String> {
    let registry_serial = smbios_serial_number();

    // Only asked for once the registry has come up empty: on a machine whose vendor set the field
    // properly there is nothing to go looking for, and this costs a process start.
    let firmware = match &registry_serial {
        Some(_) => FirmwareIdentity::default(),
        None => {
            crate::logging::warn(&format!(
                "{REGISTRY_SERIAL_SOURCE} holds no usable serial number (absent, or a manufacturer placeholder) — \
                 reading this machine's SMBIOS identity fields via CIM instead"
            ));
            read_firmware_identity()
        }
    };

    let machine_guid = machine_guid();

    let choice = choose_serial_number(registry_serial.as_deref(), &firmware, machine_guid.as_deref()).context(
        "could not determine a unique identifier for this machine — no SMBIOS serial number, system UUID or Windows \
         MachineGuid is usable, and enrolling under a non-unique one would merge this host's record with another machine's",
    )?;

    if choice.source != REGISTRY_SERIAL_SOURCE {
        crate::logging::warn(&format!(
            "this host's identity comes from {} rather than its SMBIOS system serial number",
            choice.source
        ));
    }

    if choice.source == MACHINE_GUID_SOURCE {
        crate::logging::warn(
            "no SMBIOS field on this machine carries a usable identity, so the MachineGuid is being used — which is \
             unique only if this machine's image was deployed with sysprep. Set a real serial number in the firmware \
             (or in the hypervisor's configuration) if hosts start sharing a record.",
        );
    }

    Ok(choice.value.to_string())
}

fn smbios_serial_number() -> Option<String> {
    let value: String = RegKey::predef(HKEY_LOCAL_MACHINE)
        .open_subkey_with_flags(r"HARDWARE\DESCRIPTION\System\BIOS", KEY_READ)
        .ok()?
        .get_value("SystemSerialNumber")
        .ok()?;

    is_usable_serial_number(&value).then(|| value.trim().to_string())
}

/// The last resort, and the weakest of them: `MachineGuid` identifies a Windows *installation*, not
/// a machine. Sysprep regenerates it, so an image deployed properly gives every clone its own — but
/// an image deployed *without* sysprep gives every clone the same one, and those are exactly the
/// machines whose SMBIOS serial is a vendor placeholder too. It is also lost on a rebuild, which
/// re-enrolls the host as a new record.
///
/// So it sits below every SMBIOS field including the system UUID, rather than immediately below the
/// registry serial as it once did. The Linux agent's equivalent fallback (`/etc/machine-id`) has the
/// same shape and the same caveat, one rung better handled: `systemd-firstboot` regenerates it when
/// an image is cloned properly.
fn machine_guid() -> Option<String> {
    // Under the 64-bit view explicitly: a 32-bit build of this agent would otherwise be redirected
    // to the WOW6432Node copy, which is a *different* GUID — so the same machine would enroll
    // twice if the agent's bitness ever changed.
    let value: String = RegKey::predef(HKEY_LOCAL_MACHINE)
        .open_subkey_with_flags(r"SOFTWARE\Microsoft\Cryptography", KEY_READ | KEY_WOW64_64KEY)
        .ok()?
        .get_value("MachineGuid")
        .ok()?;

    is_usable_serial_number(&value).then(|| value.trim().to_string())
}

/// Returns a human-readable OS name and version, e.g. "Windows 11 Pro 23H2 (22631)".
///
/// Read from the registry rather than from `GetVersionEx`/`RTL_OSVERSIONINFO`: those are subject
/// to application-compatibility shimming and famously report 6.2 for an unmanifested process,
/// whereas these values are what `winver` itself shows. The string only has to be recognizable to
/// a human and to contain "Windows" for `PlatformBucket.From` to bucket it — see
/// Kintsugi.Application/UpgradePaths/PlatformBucket.cs.
pub fn operating_system() -> Result<String> {
    let key = RegKey::predef(HKEY_LOCAL_MACHINE)
        .open_subkey_with_flags(r"SOFTWARE\Microsoft\Windows NT\CurrentVersion", KEY_READ | KEY_WOW64_64KEY)
        .context("could not open the Windows version registry key")?;

    let product_name: String = key.get_value("ProductName").context("no ProductName in the Windows version registry key")?;

    // DisplayVersion ("23H2") replaced ReleaseId ("2009") in Windows 10 20H2 onwards; older
    // installs only have the latter, and a very old one has neither.
    let display_version: Option<String> = key.get_value("DisplayVersion").ok().or_else(|| key.get_value("ReleaseId").ok());
    let build: Option<String> = key.get_value("CurrentBuildNumber").ok();

    // Windows 11 still reports "Windows 10 ..." as its ProductName; the build number is what
    // actually distinguishes them, so correct it rather than reporting something an administrator
    // would read as wrong.
    let build_number: Option<u32> = build.as_ref().and_then(|b| b.parse().ok());
    let product_name = match build_number {
        Some(number) if number >= 22000 && product_name.starts_with("Windows 10") => product_name.replacen("Windows 10", "Windows 11", 1),
        _ => product_name,
    };

    Ok(match (display_version, build) {
        (Some(version), Some(build)) => format!("{product_name} {version} ({build})"),
        (Some(version), None) => format!("{product_name} {version}"),
        (None, Some(build)) => format!("{product_name} ({build})"),
        (None, None) => product_name,
    })
}

/// The full build number including its update revision, e.g. `"22631.4317"` — the same thing
/// `winver` shows as "OS build 22631.4317".
///
/// Reported to the server as `operatingSystemVersionId`, and it is what makes an operating-system
/// vulnerability assessment honest rather than alarming. NVD evaluates Windows CVE ranges against
/// the revision, not the build: querying `10.0.22631.4317` returns 1355 CVEs where
/// `10.0.22631.6000` returns 793, so a server assuming revision zero would report nearly every
/// Windows CVE ever filed against a fully patched machine. [`operating_system`] carries only the
/// bare build (`"Windows 11 Pro 23H2 (22631)"`), so this is a separate reading rather than
/// something the server can recover from that string — see the server's `OperatingSystemSubject`,
/// which refuses to assess at all when this is absent.
///
/// `UBR` is a `REG_DWORD` and has existed since Windows 10; a machine old enough to lack it
/// answers `None`, and the server treats that the same way it treats an older agent.
pub fn operating_system_build() -> Option<String> {
    let key = RegKey::predef(HKEY_LOCAL_MACHINE)
        .open_subkey_with_flags(r"SOFTWARE\Microsoft\Windows NT\CurrentVersion", KEY_READ | KEY_WOW64_64KEY)
        .ok()?;

    let build: String = key.get_value("CurrentBuildNumber").ok()?;
    let ubr: u32 = key.get_value("UBR").ok()?;

    Some(format!("{}.{ubr}", build.trim()))
}

/// Whether this Windows is a server edition: `ProductType` is not 1 (a workstation). The one answer every "is this a
/// server" question in this agent asks (IP-1128), where there used to be three that could disagree — the product name
/// containing "Server" (a string Microsoft has localised and renamed before), `InstallationType` (`update_repair`) and
/// WMI's `Win32_OperatingSystem.ProductType` (`hardware_check`, which needs a PowerShell pass).
///
/// Read from `HKLM\SYSTEM\CurrentControlSet\Control\ProductOptions\ProductType`, the registry value WMI's number
/// comes from: `WinNT` is 1 (workstation), `LanmanNT` 2 (domain controller) and `ServerNT` 3 (server). A registry read
/// rather than WMI because it is the cheapest read this agent already makes (`operating_system` reads the key beside it)
/// and the tray asks it every time its popup opens. Cached: a machine does not change edition while the agent runs.
///
/// A value that cannot be read, or is none of the three, is **not** a server. That keeps an end-user device behaving
/// exactly as before whatever the registry says (IP-1128's hard limit), at the cost of a server whose key is unreadable
/// being treated as a PC — which is how every server was treated before this existed, and is logged. The check-in then
/// sends no `isServer` at all (see [`server_answer`]), so the server keeps the role it has.
///
/// Mirrored by the Linux agent's `system_info::is_server`, which instead counts a host as a PC when its default target is
/// `graphical.target` and `display-manager.service` is loaded, and as a server otherwise; macOS has no
/// server edition and never asks. Sent to the server through `server_answer` as `RegisterHostRequest.isServer`, kept as `Host.Role`.
pub fn is_server() -> bool {
    server_answer().unwrap_or(false)
}

/// What [`is_server`] decides from: `Some` when `ProductType` was read and recognised, `None` when it was not (logged
/// once). This is what the check-in sends as `RegisterHostRequest.isServer`, so a failed read is *omitted* there rather
/// than sent as `false`: the server keeps a stored role through a missing field, and a `false` would overwrite a known
/// server with an end-user device because one registry read failed (Roman's review of #290). Locally a failed read
/// still counts as a PC, through `is_server`.
pub fn server_answer() -> Option<bool> {
    static ANSWER: std::sync::OnceLock<Option<bool>> = std::sync::OnceLock::new();
    *ANSWER.get_or_init(|| {
        let product_type: Option<String> = RegKey::predef(HKEY_LOCAL_MACHINE)
            .open_subkey_with_flags(r"SYSTEM\CurrentControlSet\Control\ProductOptions", KEY_READ | KEY_WOW64_64KEY)
            .and_then(|key| key.get_value("ProductType"))
            .ok();
        let answer = product_type.as_deref().and_then(product_type_number).map(is_server_product_type);
        if answer.is_none() {
            crate::logging::warn(&format!(
                "could not tell whether this is Windows Server (ProductType {product_type:?}); treating it as a PC, and not reporting a role"
            ));
        }
        answer
    })
}

/// `ProductOptions\ProductType` as WMI's `Win32_OperatingSystem.ProductType` number. Case-insensitive and trimmed,
/// since the value is hand-editable; anything else is `None`.
fn product_type_number(value: &str) -> Option<u32> {
    match value.trim().to_ascii_lowercase().as_str() {
        "winnt" => Some(1),
        "lanmannt" => Some(2),
        "servernt" => Some(3),
        _ => None,
    }
}

/// The rule itself, on WMI's number: 1 is a workstation, and everything else (2, a domain controller; 3, a server) is a
/// server. `hardware_check` reads the same number from WMI and asks this rather than repeating it.
pub fn is_server_product_type(product_type: u32) -> bool {
    product_type != 1
}

/// When Windows last started, RFC 3339 UTC, for `RegisterHostRequest.lastBootUtc` (IP-1131): the clock now less
/// `GetTickCount64`, the milliseconds since the last boot. A restart resets it; a server never uses Fast Startup, whose
/// shutdown would not. `None` when the clock is earlier than the uptime allows, so a nonsense time is omitted.
pub fn last_boot_utc() -> Option<String> {
    crate::server_patch::rfc3339(last_boot_epoch()?)
}

/// [`last_boot_utc`] in epoch seconds, which the server run's restart guard compares with the restart it ordered.
pub fn last_boot_epoch() -> Option<i64> {
    // SAFETY: GetTickCount64 takes no arguments and cannot fail.
    let uptime_ms = unsafe { windows_sys::Win32::System::SystemInformation::GetTickCount64() };
    let now = std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH).ok()?.as_secs();
    crate::server_patch::boot_epoch(now, uptime_ms / 1000)
}

/// Returns the local IP address this machine would use to route outbound traffic. Uses a UDP
/// "connect" (no packets are actually sent — it only resolves the local route) so it works the
/// same whether the target is reachable or not, and needs no extra permissions.
pub fn local_ip_address() -> Result<String> {
    let socket = UdpSocket::bind("0.0.0.0:0").context("failed to bind local UDP socket")?;
    socket.connect("8.8.8.8:80").context("failed to resolve local outbound route")?;
    let addr = socket.local_addr().context("failed to read local socket address")?;
    Ok(addr.ip().to_string())
}

const UNINSTALL_KEY: &str = r"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";

/// Scans the Windows uninstall registry — the same source Settings > Apps and every other
/// inventory tool reads — for installed applications. The Windows counterpart to the macOS agent's
/// `/Applications` bundle scan.
///
/// Three separate views are read, because an application appears in exactly one of them and
/// missing a view means silently missing every application installed that way:
/// - HKLM under the 64-bit view: machine-wide 64-bit installs;
/// - HKLM under the 32-bit view (`WOW6432Node`): machine-wide 32-bit installs, still the majority
///   of desktop software;
/// - HKCU: per-user installs, which a standard user can perform without an administrator and which
///   therefore never appear in either HKLM view.
///
/// `managed_keys` names the applications a package manager has already reported (see
/// [`scan_package_managers`]); those are skipped, so a winget-installed application is reported
/// once — as winget-managed — rather than also as a separate unmanaged entry, which would give one
/// install two competing upgrade paths.
///
/// This mirrors what the macOS agent does with Homebrew casks and `/Applications`, but it cannot
/// mirror it *directly*, and that difference is the whole reason [`ManagedKeys`] exists: a cask's
/// artifact list literally names `/Applications/<Name>.app`, so both sides of that join are already
/// the same namespace. Here they are not — winget knows Firefox as `Mozilla.Firefox`, Chocolatey as
/// `firefox`, and the registry as `Mozilla Firefox 154.0.1 (x64 en-US)` — so the join has to be made
/// on every key each side can offer.
pub fn scan_installed_programs(managed_keys: &ManagedKeys) -> Vec<InstalledApp> {
    scan_program_inventory(managed_keys, None).apps
}

/// The extra versions carry no user identity, patch identifiers, upgrade targets or executable work.
#[derive(Debug, Serialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct ObservedVersion {
    name: String,
    version: String,
    per_user: bool,
    #[serde(skip)]
    publisher: Option<String>,
    /// Held by a running browser process after a newer version was staged (`browser_probe::stale_running`).
    /// Only these may be held open by the server when a later read is incomplete. Absent when false.
    #[serde(skip_serializing_if = "is_false")]
    running: bool,
}

fn is_false(value: &bool) -> bool {
    !*value
}

/// Reporting evidence only. Neither the uninstall key nor a user identity belongs in this list.
#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ApplicationPublisher {
    name: String,
    version: String,
    per_user: bool,
    publisher: String,
}

fn valid_publisher(value: &str) -> bool {
    let s = value.trim();
    !s.is_empty() && s.encode_utf16().count() <= 128 &&
        !s.chars().any(|c| c.is_control() || matches!(c, '@' | '\\' | '/' | ':')) &&
        !s.to_ascii_uppercase().contains("S-1-")
}

/// A package manager may own the primary row. Use the original installer's publisher
/// only if every observed copy at this exact scope and version agrees.
pub fn application_publishers(apps: &[InstalledApp], rows: &[ObservedVersion]) -> Vec<ApplicationPublisher> {
    let names: HashMap<_, _> = apps.iter().map(|a| (a.name.trim().to_lowercase(), a.name.as_str())).collect();
    let mut publishers = BTreeMap::new();
    for row in rows {
        let Some(&name) = names.get(&row.name.trim().to_lowercase()) else { continue };
        let value = row.publisher.as_deref().filter(|s| valid_publisher(s)).map(str::trim);
        let key = (name, row.version.as_str(), row.per_user);
        let previous = publishers.entry(key).or_insert(value);
        if *previous != value {
            *previous = None;
        }
        if publishers.len() > 512 {
            // Omit the optional evidence as a unit, never a truncated claim of agreement.
            return Vec::new();
        }
    }
    publishers.into_iter().filter_map(|((name, version, per_user), publisher)| {
        Some(ApplicationPublisher { name: name.into(), version: version.into(), per_user, publisher: publisher?.into() })
    }).collect()
}

pub struct ProgramInventory {
    pub apps: Vec<InstalledApp>,
    pub observations: Vec<ObservedVersion>,
    pub windows_packages: crate::msix_inventory::WindowsPackageInventory,
    pub loaded_user: bool,
    pub complete: bool,
    pub all_profiles_scanned: bool,
    pub recent_profiles: Option<RecentUserProfileInventory>,
}

/// A separate, reporting-only wire shape. A previous observation can outlive a live application
/// row, but must never create one, inherit this check-in's timestamp or supply a patch target.
#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct RecentUserProfileInventory {
    operating_system_version_id: String,
    oldest_observed_utc: String,
    all_profiles_covered: bool,
    applications: Vec<ProfileApplication>,
}

#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
struct ProfileApplication {
    name: String,
    version: String,
    observed_utc: String,
}

// Bound both populated and empty profiles. Names and versions must also fit the server's
// UTF-16 field limits. A partial profile is never cached as a successful observation.
const MAX_CACHED_PROFILES: usize = 64;
const MAX_CACHED_APPLICATIONS: usize = 512;
const PROFILE_MAX_AGE: i64 = 24 * 60 * 60;

type LoadedProfiles = HashMap<String, std::ops::Range<usize>>;

#[derive(Clone, PartialEq)]
struct ProfileList {
    build: Option<String>,
    // LocalProfileLoadTime changes even if a whole sign-in and sign-out occurred between scans.
    // A missing stamp still permits a live scan, but prevents reuse after sign-out.
    profiles: HashMap<String, Option<u64>>,
}

impl ProfileList {
    fn read() -> Option<Self> {
        let flags = KEY_READ | KEY_WOW64_64KEY;
        let list = RegKey::predef(HKEY_LOCAL_MACHINE)
            .open_subkey_with_flags(r"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList", flags).ok()?;
        let mut profiles = HashMap::new();
        let now = time::OffsetDateTime::now_utc().unix_timestamp();
        for item in list.enum_keys() {
            let sid = item.ok()?.to_ascii_uppercase();
            if !is_user_hive_sid(&sid) {
                continue;
            }
            // A backup or malformed profile key (for example SID.bak) cannot prove coverage.
            if !valid_profile_sid(&sid) {
                return None;
            }
            let load_time = list.open_subkey_with_flags(&sid, flags).ok().and_then(|key| {
                let high: u32 = key.get_value("LocalProfileLoadTimeHigh").ok()?;
                let low: u32 = key.get_value("LocalProfileLoadTimeLow").ok()?;
                let stamp = (u64::from(high) << 32) | u64::from(low);
                // FILETIME is in 100ns intervals since 1601. Keep every bit when comparing loads.
                let seconds = (stamp / 10_000_000) as i64 - 11_644_473_600;
                (0..=now).contains(&seconds).then_some(stamp)
            });
            profiles.insert(sid, load_time);
        }
        Some(Self { build: operating_system_build(), profiles })
    }
}

fn valid_profile_sid(sid: &str) -> bool {
    let Some(tail) = sid.strip_prefix("S-1-5-21-").or_else(|| sid.strip_prefix("S-1-12-1-")) else { return false };
    tail.split('-').count() == 4 && tail.split('-').all(|part| {
        part.len() <= 10 && part.bytes().all(|b| b.is_ascii_digit()) && part.parse::<u32>().is_ok()
    })
}

struct ProfileObservation {
    load_time: u64,
    observed: i64,
    // Also expire after a day of service time if the wall clock is set back.
    captured: std::time::Instant,
    applications: Vec<(String, String)>,
}

// Deliberately neither serializable nor shared with scan_installed_programs. Keys are local SIDs.
#[derive(Default)]
pub struct ProfileCache {
    build: String,
    profiles: HashMap<String, ProfileObservation>,
}

impl ProfileCache {
    fn update(
        &mut self,
        before: Option<ProfileList>,
        after: Option<ProfileList>,
        loaded: &LoadedProfiles,
        observations: &[ObservedVersion],
        now: i64,
    ) -> (bool, Option<RecentUserProfileInventory>) {
        // Rebuild from the verified profile list. Removed profiles, failed scans, and a changed or
        // unreadable build must not leave entries that a later successful check-in could resurrect.
        let mut previous = std::mem::take(self);
        let Some(list) = before.filter(|list| Some(list) == after.as_ref()) else { return (false, None) };
        if loaded.keys().any(|sid| !list.profiles.contains_key(sid)) {
            return (false, None);
        }
        // Both complete ProfileList reads agree and HKEY_USERS has no unmatched
        // hive. A computer with no user profiles has no signed-out copies to check.
        if list.profiles.is_empty() {
            return (true, None);
        }
        let all_live = loaded.len() == list.profiles.len();
        let Some(build) = list.build.filter(|build| build.split_once('.').is_some_and(|(major, revision)| {
            major.parse::<u32>().is_ok() && revision.parse::<u32>().is_ok() && build.len() <= 21
        })) else { return (all_live, None) };
        if list.profiles.len() > MAX_CACHED_PROFILES {
            return (all_live, None);
        }

        let mut profiles = HashMap::new();
        let mut count = 0;
        let mut oldest = None;
        let mut covered = true;
        let mut applications = BTreeMap::<(String, String), i64>::new();
        for (sid, stamp) in list.profiles {
            let observation = if let Some(range) = loaded.get(&sid) {
                // A fresh scan always supersedes the old one, including a verified empty uninstall key.
                let Some(load_time) = stamp else { continue };
                let Some(rows) = observations.get(range.clone()) else { return (false, None) };
                if rows.len() > MAX_CACHED_APPLICATIONS - count {
                    return (all_live, None);
                }
                if !rows.iter().all(|row| row.per_user && valid_profile_field(&row.name, 255) && valid_profile_field(&row.version, 64)) {
                    // One unreportable profile must not suppress other profiles' valid readings.
                    covered = false;
                    continue;
                }
                ProfileObservation {
                    load_time,
                    observed: now,
                    captured: std::time::Instant::now(),
                    applications: rows.iter().map(|row| (row.name.clone(), row.version.clone())).collect(),
                }
            } else {
                let Some(old) = previous.profiles.remove(&sid).filter(|old| {
                    previous.build == build && Some(old.load_time) == stamp
                        && (0..PROFILE_MAX_AGE).contains(&now.saturating_sub(old.observed))
                        && old.captured.elapsed().as_secs() < PROFILE_MAX_AGE as u64
                }) else {
                    covered = false;
                    continue;
                };
                if old.applications.len() > MAX_CACHED_APPLICATIONS - count {
                    return (all_live, None);
                }
                oldest = Some(oldest.map_or(old.observed, |at: i64| at.min(old.observed)));
                // The oldest scan bounds aggregate coverage. A newer observation
                // of this exact version can independently support a positive.
                for app in &old.applications {
                    let at = applications.entry(app.clone()).or_insert(old.observed);
                    *at = (*at).max(old.observed);
                }
                old
            };
            count += observation.applications.len();
            profiles.insert(sid, observation);
        }
        self.build = build.clone();
        self.profiles = profiles;
        let timestamp = |at| time::OffsetDateTime::from_unix_timestamp(at).ok()?
            .format(&time::format_description::well_known::Rfc3339).ok();
        let recent = oldest.and_then(|at| Some(RecentUserProfileInventory {
            operating_system_version_id: build,
            oldest_observed_utc: timestamp(at)?,
            all_profiles_covered: covered,
            applications: applications.into_iter().map(|((name, version), seen)| {
                Some(ProfileApplication { name, version, observed_utc: timestamp(seen)? })
            }).collect::<Option<Vec<_>>>()?,
        }));
        (all_live, recent)
    }
}

fn valid_profile_field(value: &str, max: usize) -> bool {
    value.len() <= 3 * max && !value.trim().is_empty() && value.encode_utf16().count() <= max && !value.chars().any(char::is_control)
        && !value.contains(['\\', '@']) && !value.to_ascii_uppercase().contains("S-1-")
}

pub fn scan_program_inventory(managed_keys: &ManagedKeys, profile_cache: Option<&mut ProfileCache>) -> ProgramInventory {
    let mut entries = Vec::new();
    let mut complete = true;
    let mut loaded = LoadedProfiles::new();
    for (root, flags) in [
        (HKEY_LOCAL_MACHINE, KEY_READ | KEY_WOW64_64KEY),
        (HKEY_LOCAL_MACHINE, KEY_READ | KEY_WOW64_32KEY),
        (HKEY_CURRENT_USER, KEY_READ),
    ] {
        match RegKey::predef(root).open_subkey_with_flags(UNINSTALL_KEY, flags) {
            Ok(key) => complete &= read_programs(&key, flags, root == HKEY_CURRENT_USER, &mut entries).0,
            Err(err) if root == HKEY_CURRENT_USER && err.kind() == std::io::ErrorKind::NotFound => {}
            Err(err) => {
                crate::logging::warn(&format!("could not read an uninstall registry view: {err}"));
                complete = false;
            }
        }
    }

    // SYSTEM sees signed-in users under HKEY_USERS. Do not mount other profiles, and never infer
    // that a per-user installation has been removed just because its owner is signed out.
    let before = profile_cache.as_ref().and_then(|_| ProfileList::read());
    let observed_at = time::OffsetDateTime::now_utc().unix_timestamp();
    let mut verified = true;
    if let Ok(users) = RegKey::predef(HKEY_USERS).open_subkey_with_flags("", KEY_READ) {
        for item in users.enum_keys() {
            let Ok(sid) = item else {
                complete = false;
                break;
            };
            if !is_user_hive_sid(&sid) {
                continue;
            }
            let start = entries.len();
            match users.open_subkey_with_flags(format!(r"{sid}\{UNINSTALL_KEY}"), KEY_READ) {
                Ok(key) => {
                    // RegEnumKeyEx is indexed. A concurrent install or removal can shift an
                    // entry past the cursor without producing a registry error.
                    let revision = || key.query_info().ok().map(|info| {
                        (info.sub_keys, info.last_write_time.dwHighDateTime, info.last_write_time.dwLowDateTime)
                    });
                    let initial = before.as_ref().and_then(|_| revision());
                    let (finished, values_read) = read_programs(&key, KEY_READ, true, &mut entries);
                    complete &= finished;
                    verified &= values_read && initial.is_some() && initial == revision();
                }
                // Missing uninstall key is a valid empty reading only while the hive itself exists.
                Err(err) if err.kind() == std::io::ErrorKind::NotFound => {
                    verified &= users.open_subkey_with_flags(&sid, KEY_READ).is_ok();
                }
                Err(_) => complete = false,
            }
            verified &= loaded.insert(sid.to_ascii_uppercase(), start..entries.len()).is_none();
        }
        if before.is_some() {
            let still_loaded: std::io::Result<HashSet<_>> = users.enum_keys()
                .filter(|item| item.as_ref().map_or(true, |sid| is_user_hive_sid(sid)))
                .map(|item| item.map(|sid| sid.to_ascii_uppercase())).collect();
            verified &= still_loaded.is_ok_and(|sids| sids.len() == loaded.len() && sids.iter().all(|sid| loaded.contains_key(sid)));
        }
    } else {
        complete = false;
    }
    let (apps, observations) = reduce_programs(entries, managed_keys);
    let (all_profiles_scanned, recent_profiles) = profile_cache.map_or((false, None), |cache| {
        let after = if complete && verified { ProfileList::read() } else { None };
        cache.update(before, after, &loaded, &observations, observed_at)
    });
    ProgramInventory { apps, observations, windows_packages: Default::default(), loaded_user: !loaded.is_empty(),
        complete, all_profiles_scanned, recent_profiles }
}

// Keep the live application's existing best-effort handling of optional values. A failed value
// read still disqualifies the profile from a completeness claim or subsequent reuse.
fn read_programs(key: &RegKey, flags: u32, per_user: bool, entries: &mut Vec<UninstallEntry>) -> (bool, bool) {
    let mut complete = true;
    let mut values_read = true;
    for item in key.enum_keys() {
        let Ok(name) = item else {
            complete = false;
            break;
        };
        let Ok(subkey) = key.open_subkey_with_flags(&name, flags) else {
            complete = false;
            continue;
        };
        if let Some(mut entry) = read_uninstall_entry(&subkey, &name, &mut values_read) {
            entry.per_user = per_user;
            entries.push(entry);
        }
    }
    (complete, values_read)
}

fn reduce_programs(entries: Vec<UninstallEntry>, managed: &ManagedKeys) -> (Vec<InstalledApp>, Vec<ObservedVersion>) {
    // Keep observations in scan order so a profile's range still names its own rows, even when
    // a manager claims some entries and the live inventory subsequently collapses duplicate names.
    let mut observations = Vec::with_capacity(entries.len());
    let mut remaining = Vec::new();
    let mut indices = Vec::new();
    for entry in entries {
        observations.push(ObservedVersion {
            name: entry.app.name.clone(), version: entry.app.version.clone(), per_user: entry.per_user,
            publisher: entry.publisher.clone(), running: false,
        });
        let id = entry.app.application_identifier.as_deref().unwrap_or_default();
        if !managed.claims(id, &entry.reported_name) && !managed.claims(id, &entry.app.name) {
            indices.push(observations.len() - 1);
            remaining.push(entry);
        }
    }
    let remaining = resolve_colliding_entries(remaining);
    for (index, entry) in indices.into_iter().zip(&remaining) {
        if observations[index].name != entry.app.name {
            observations[index].name.clone_from(&entry.app.name);
        }
    }
    (keep_one_per_name(remaining), observations)
}

/// Browser versions still running after a newer one was staged (`browser_probe::stale_running`), as
/// observations under the inventory's own title, so [`additional_versions`] reports each beside the
/// staged version and the publisher binds to it. A browser without an inventory row is dropped there.
pub fn running_browser_observations(stale: Vec<(crate::browser_updates::App, bool, String)>) -> Vec<ObservedVersion> {
    use crate::browser_updates::App;
    stale.into_iter().map(|(app, per_user, version)| {
        let (name, publisher) = match app {
            App::Chrome => ("Google Chrome", "Google LLC"),
            App::Edge => ("Microsoft Edge", "Microsoft Corporation"),
        };
        ObservedVersion { name: name.to_string(), version, per_user, publisher: Some(publisher.to_string()), running: true }
    }).collect()
}

pub fn additional_versions(apps: &[InstalledApp], observed: Vec<ObservedVersion>) -> Vec<ObservedVersion> {
    let mut primary = HashMap::new();
    for app in apps {
        primary.entry(app.name.trim().to_lowercase()).or_insert(app);
    }
    let mut seen = HashSet::new();
    observed.into_iter().filter(|item| {
        let key = item.name.trim().to_lowercase();
        primary.get(&key).is_some_and(|app| app.version != item.version || item.per_user != app.per_user_only.unwrap_or(false))
            && seen.insert((key, item.version.clone(), item.per_user))
    }).collect()
}

/// Whether a `HKEY_USERS` subkey name is a real user's hive: not `.DEFAULT`, not the `_Classes`
/// companion hive, and not the built-in service accounts (SYSTEM, LOCAL SERVICE, NETWORK SERVICE).
fn is_user_hive_sid(name: &str) -> bool {
    if name.eq_ignore_ascii_case(".DEFAULT") || name.to_ascii_lowercase().ends_with("_classes") {
        return false;
    }
    if !name.to_ascii_uppercase().starts_with("S-1-5-21-") && !name.to_ascii_uppercase().starts_with("S-1-12-1-") {
        // Only domain/local accounts (S-1-5-21-...) and Entra ID accounts (S-1-12-1-...) have a
        // profile worth reading; S-1-5-18/19/20 are service accounts.
        return false;
    }
    true
}

/// One entry per application name, keeping the **lowest** version where several views report the
/// same application, and preferring the machine-wide install over any per-user one. First-seen order
/// is preserved so the report stays stable between runs. An "unknown" version loses to any real one.
///
/// Lowest, never highest, because this is a patch and vulnerability tool: a machine-wide Chrome 120
/// that failed to patch beside one user's own Chrome 131 is a vulnerable machine, and reporting 131
/// would stop CVE matching flagging it, stop the patch being queued again, and let the failure
/// reconciler close the real failure as a false positive.
///
/// And machine-wide wins outright when there is one: a per-user entry exists only while that user's
/// registry hive is loaded (they are signed in), so letting it count would make a host's version for the
/// same application change between hourly check-ins with whoever happens to be logged on, and the
/// patch and reconcile cycle would churn on that flapping. A per-user install with no machine-wide
/// counterpart (Teams, a user's VS Code) is still reported, at its lowest version across the users
/// seen; that one is inherently only as steady as who is signed in.
fn keep_one_per_name(entries: Vec<UninstallEntry>) -> Vec<InstalledApp> {
    let mut index: HashMap<String, usize> = HashMap::new();
    let mut kept: Vec<UninstallEntry> = Vec::new();
    for entry in entries {
        let key = entry.app.name.to_lowercase();
        match index.get(&key) {
            Some(&i) => {
                let held = &kept[i];
                let replaces = match (entry.per_user, held.per_user) {
                    (false, true) => true,
                    (true, false) => false,
                    _ => version_is_lower(&entry.app.version, &held.app.version),
                };
                if replaces {
                    kept[i] = entry;
                }
            }
            None => {
                index.insert(key, kept.len());
                kept.push(entry);
            }
        }
    }
    kept.into_iter()
        .map(|entry| {
            let mut app = entry.app;
            if entry.per_user {
                app.per_user_only = Some(true);
            }
            app
        })
        .collect()
}

/// The first dotted run of digits in a version string, as numbers; `None` when there is none.
fn version_parts(version: &str) -> Option<Vec<u64>> {
    let run: String = version.trim().chars().skip_while(|c| !c.is_ascii_digit()).take_while(|c| c.is_ascii_digit() || *c == '.').collect();
    if run.is_empty() {
        return None;
    }
    Some(run.split('.').filter(|p| !p.is_empty()).map(|p| p.parse().unwrap_or(0)).collect())
}

/// Numeric, component-by-component comparison: whether `candidate` is a lower version than `current`.
/// A version that cannot be read is never lower than one that can.
fn version_is_lower(candidate: &str, current: &str) -> bool {
    match (version_parts(candidate), version_parts(current)) {
        (Some(_), None) => true,
        (None, _) => false,
        (Some(a), Some(b)) => {
            for i in 0..a.len().max(b.len()) {
                let (x, y) = (a.get(i).copied().unwrap_or(0), b.get(i).copied().unwrap_or(0));
                if x != y {
                    return x < y;
                }
            }
            false
        }
    }
}

/// One uninstall-registry entry, paired with the `DisplayName` exactly as the installer wrote it.
///
/// The raw name is carried alongside the reportable application because
/// [`resolve_colliding_names`] may have to put it back: stripping a version out of a name is only
/// safe while it leaves two applications with two names.
struct UninstallEntry {
    app: InstalledApp,
    reported_name: String,
    publisher: Option<String>,
    /// Read from HKCU or from a signed-in user's hive rather than from HKLM. See [`keep_one_per_name`].
    per_user: bool,
}

fn optional_uninstall_value<T>(result: std::io::Result<T>, values_read: &mut bool) -> Option<T> {
    match result {
        Ok(value) => Some(value),
        Err(err) => {
            *values_read &= err.kind() == std::io::ErrorKind::NotFound;
            None
        }
    }
}

/// Turns one uninstall-registry subkey into a reportable application, or `None` if it isn't one.
///
/// Most subkeys under this path are not applications a person installed: Windows updates, patch
/// entries, and every component an installer registered but hid. The filtering below is what the
/// `com.apple.` bundle-identifier check is on macOS — without it this reports several hundred
/// entries per host, most of them noise.
fn read_uninstall_entry(subkey: &RegKey, subkey_name: &str, values_read: &mut bool) -> Option<UninstallEntry> {
    let reported_name: String = optional_uninstall_value(subkey.get_value("DisplayName"), values_read)?;
    let reported_name = reported_name.trim().to_string();
    if reported_name.is_empty() {
        return None;
    }

    // SystemComponent=1 marks a component registered for uninstall bookkeeping but deliberately
    // hidden from Add/Remove Programs — a redistributable's internal entry, not an application. The one
    // exception is an Office 2010 suite's own Windows Installer product: see `is_office_2010_suite`.
    if optional_uninstall_value(subkey.get_value::<u32, _>("SystemComponent"), values_read) == Some(1)
        && !is_office_2010_suite(subkey_name, &reported_name) {
        return None;
    }

    // A ParentKeyName/ParentDisplayName marks a patch or language pack rolled up under another
    // entry; reporting it separately would show the same application several times at several
    // different versions.
    if optional_uninstall_value(subkey.get_value::<String, _>("ParentKeyName"), values_read).is_some()
        || optional_uninstall_value(subkey.get_value::<String, _>("ParentDisplayName"), values_read).is_some() {
        return None;
    }

    // ReleaseType names a Windows servicing entry ("Security Update", "Hotfix", "Update Rollup").
    // Those are the OS's business — reported through the OS-update path (see `os_update`), not as
    // patchable applications.
    if let Some(release_type) = optional_uninstall_value(subkey.get_value::<String, _>("ReleaseType"), values_read) {
        if !release_type.eq_ignore_ascii_case("Application") {
            return None;
        }
    }

    // The subkey name is the application's stable identifier — an MSI product code
    // ("{XXXXXXXX-...}") or the vendor's own key name. This is what the generated scripts receive
    // as --appId and look the application's registry entry back up by, so it is load-bearing: a
    // Script row with no identifier is never patchable at all (see `upgrade::is_patchable`).
    let application_identifier = subkey_name.trim().to_string();
    if application_identifier.is_empty() {
        return None;
    }

    // Read before the name is settled, because the name is normalized *against* it — and read as
    // an `Option` rather than straight into the "unknown" fallback below, or a nameless version
    // would have that literal stripped out of the display name.
    let display_version: Option<String> = optional_uninstall_value(subkey.get_value("DisplayVersion"), values_read)
        .map(|v: String| v.trim().to_string())
        .filter(|v| !v.is_empty());

    let name = display_name_without_version(&reported_name, display_version.as_deref());

    let version = display_version.unwrap_or_else(|| "unknown".to_string());

    Some(UninstallEntry {
        // Optional vendor evidence never determines inventory completeness or patchability.
        publisher: subkey.get_value::<String, _>("Publisher").ok().filter(|s| valid_publisher(s)),
        app: InstalledApp {
            name,
            version,
            package_manager: None,
            application_identifier: Some(application_identifier),
            available_version: None,
            update_available: None,
            per_user_only: None,
        },
        reported_name,
        per_user: false,
    })
}

/// Whether a hidden uninstall entry is an Office 2010 suite's own Windows Installer product, which is reported although
/// Windows hides it.
///
/// Office 2010 shows itself in Add/Remove Programs through a setup-controller entry (`Office14.STANDARD`) and hides the
/// Windows Installer products behind it. When that visible entry is lost (a half-finished removal, say), the suite is
/// still installed as far as Windows Update knows: it keeps offering Office 2010 updates, and they fail with 1603
/// because the install is incomplete. Kintsugi saw nothing of this, so the Prohibited title removing Office 2010
/// (Shane, 1 Dec 2026) could not reach a PC in that state. Where the visible entry does exist, both carry the same name
/// and `keep_one_per_name` reports one.
///
/// The product code says what it is (`{BRMMmmmm-PPPP-LLLL-p000-D000000FF1CE}`): major version 14 is Office 2010, and a
/// language of `0000` is the language-neutral product a suite is, never one of its language packs or proofing tools.
fn is_office_2010_suite(subkey_name: &str, display_name: &str) -> bool {
    let code = subkey_name.trim().to_ascii_uppercase();
    let parts: Vec<&str> = code.trim_start_matches('{').trim_end_matches('}').split('-').collect();
    let hex = |part: &str, len: usize| part.len() == len && part.bytes().all(|b| b.is_ascii_hexdigit());
    code.starts_with('{')
        && code.ends_with('}')
        && matches!(parts.as_slice(), [first, product, language, platform, last]
            if hex(first, 8) && first[2..4] == *"14"
                && hex(product, 4)
                && *language == "0000"
                && hex(platform, 4) && platform[1..] == *"000"
                && *last == "0000000FF1CE")
        && display_name.trim().ends_with(" 2010")
}

/// Puts a stripped name back the way the installer wrote it wherever two *different* entries
/// stripped down to the same one.
///
/// [`display_name_without_version`] holds the majors of an application family apart only while the
/// family's own `DisplayVersion` is what distinguishes them, and there are families where it is
/// not: a host carrying `Microsoft .NET Runtime - 8.0.11 (x64)` beside `Microsoft .NET Runtime -
/// 9.0.0 (x64)` strips both to one name, and one name is one `upgrade_paths` row carrying one
/// researched, signed script for two different major versions. That is exactly the failure the
/// anchored strip exists to avoid, so where it happens the strip is undone — both entries go back
/// to the names they had, which is no worse than before any of this existed.
///
/// Entries that stripped to the same name *from the same* `DisplayName` are one application seen
/// through more than one registry view and keep the stripped name; reverting those would revert
/// every application on the host that appears in two views.
fn resolve_colliding_entries(mut entries: Vec<UninstallEntry>) -> Vec<UninstallEntry> {
    let mut reported_names: HashMap<String, HashSet<String>> = HashMap::new();
    for entry in &entries {
        reported_names
            .entry(entry.app.name.to_lowercase())
            .or_default()
            .insert(entry.reported_name.to_lowercase());
    }

    for entry in &mut entries {
        if reported_names.get(&entry.app.name.to_lowercase()).is_some_and(|names| names.len() > 1) {
            entry.app.name = entry.reported_name.clone();
        }
    }

    entries
}

/// [`resolve_colliding_entries`], keeping only the applications.
#[cfg(test)]
fn resolve_colliding_names(entries: Vec<UninstallEntry>) -> Vec<InstalledApp> {
    resolve_colliding_entries(entries).into_iter().map(|entry| entry.app).collect()
}

/// Strips the version an installer baked into its own `DisplayName`, so one application keeps one
/// name across its releases.
///
/// A row in `upgrade_paths` is keyed by (`ApplicationName`, platform) and a human's "Sign Script"
/// review is recorded on that row, so a name that moves with the version is a fresh, unsigned row
/// every release: the reviewed script quietly stops applying, the host stops patching, and the
/// Upgrade Scripts screen shows the old name beside the new one with nothing to say they are the
/// same application. LibreOffice registers its `DisplayName` as `LibreOffice 26.8.0.3`, and it is
/// far from alone. Nothing else about the entry has to hold still for this to work — `UpgradePath`
/// only drops a `ScriptSignature` when the *script text* changes, so the MSI product code and the
/// version moving underneath a stable name cost nothing.
///
/// The strip is anchored on this entry's own `DisplayVersion` rather than on anything that merely
/// looks like a version, and that is what keeps it from doing harm:
/// - `Microsoft Visual C++ 2015-2022 Redistributable (x64) - 14.38.33130` loses the last token and
///   its dangling separator; the `2015-2022` naming a product line matches no version and stays.
/// - `Java 8 Update 411` (`DisplayVersion` `8.0.4110.9`) is left alone — a bare number is a word in
///   a product name far more often than it is a version, so a two-component floor keeps it.
/// - `Python 3.12.4 (64-bit)` (`DisplayVersion` `3.12.4150.0`) is left alone, and deliberately:
///   3.11 and 3.12 install side by side and are genuinely different applications, so collapsing
///   them onto one row carrying one researched script would be a worse failure than this one.
///
/// A *truncated* version in the name (`Foo 1.2` against a `DisplayVersion` of `1.2.3.4`) is the
/// other common shape and is matched too — but only on whole components, which is exactly what
/// holds the Python case above apart.
fn display_name_without_version(display_name: &str, display_version: Option<&str>) -> String {
    let name = display_name.trim();
    let Some(version) = display_version.map(str::trim).filter(|version| is_version_anchor(version)) else {
        return name.to_string();
    };

    let components: Vec<&str> = version.split('.').collect();
    let tokens: Vec<&str> = name.split_whitespace().collect();
    let Some(index) = tokens.iter().position(|token| token_names_version(token, &components)) else {
        return name.to_string();
    };

    // Whatever the version was glued on with goes with it. Left behind, a lone separator reads as
    // part of the name wherever the version sat in the middle (`Microsoft .NET Runtime - (x64)`)
    // and as a dangling dash where it sat at the end; a mid-name hit (`7-Zip 24.09 (x64)`) would
    // otherwise keep a double space.
    let mut kept = tokens;
    if index > 0 && is_separator_token(kept[index - 1]) {
        kept.drain(index - 1..=index);
    } else {
        kept.remove(index);
    }
    let stripped = kept.join(" ");
    let stripped = stripped.trim_matches(|c: char| c.is_whitespace() || matches!(c, '-' | '\u{2013}' | ',' | ':' | ';'));

    // A name that was nothing but its version is left as it was found: an entry has to be called
    // something, and reporting an empty name would drop the application from the inventory.
    if stripped.is_empty() {
        name.to_string()
    } else {
        stripped.to_string()
    }
}

/// Whether a token is punctuation joining two halves of a name rather than a word of it.
fn is_separator_token(token: &str) -> bool {
    !token.is_empty() && token.chars().all(|c| matches!(c, '-' | '\u{2013}' | ',' | ':' | ';' | '|'))
}

/// Whether a `DisplayVersion` is specific enough to strip a name by. A vendor may write anything at
/// all in that value, and a single-component or non-numeric one ("1", "Free Edition") would match
/// tokens that are not versions at all.
fn is_version_anchor(version: &str) -> bool {
    let mut components = version.split('.');
    matches!(
        (components.next(), components.next()),
        (Some(first), Some(second)) if is_numeric_component(first) && is_numeric_component(second)
    )
}

/// Whether one whitespace-separated token of a display name is the version in `version_components`,
/// in full or truncated to its leading components.
fn token_names_version(token: &str, version_components: &[&str]) -> bool {
    let candidate = token.trim_matches(|c: char| matches!(c, '(' | ')' | '[' | ']' | ',' | ';' | '-' | '_'));
    // "v1.2.3" makes the same claim as "1.2.3".
    let candidate = match candidate.strip_prefix('v').or_else(|| candidate.strip_prefix('V')) {
        Some(rest) if rest.starts_with(|c: char| c.is_ascii_digit()) => rest,
        _ => candidate,
    };

    let components: Vec<&str> = candidate.split('.').collect();
    // Two components minimum, and never more than the version has: a token matching only the first
    // component of a `DisplayVersion` is how `Java 8 Update 411` would lose the `8` it needs.
    if components.len() < 2 || components.len() > version_components.len() {
        return false;
    }

    components
        .iter()
        .zip(version_components)
        .all(|(component, version_component)| components_match(component, version_component))
}

/// Compares one dotted component numerically, so a zero-padded name (`7-Zip 24.09`) still matches
/// the `DisplayVersion` it was taken from (`24.9`).
fn components_match(component: &str, version_component: &str) -> bool {
    if !is_numeric_component(component) || !is_numeric_component(version_component) {
        return false;
    }

    match (component.parse::<u64>(), version_component.parse::<u64>()) {
        (Ok(left), Ok(right)) => left == right,
        // Longer than a u64 holds, which is not a version anybody ships; compared as written
        // rather than treated as equal.
        _ => component == version_component,
    }
}

fn is_numeric_component(component: &str) -> bool {
    !component.is_empty() && component.chars().all(|c| c.is_ascii_digit())
}

/// Name reported for winget's own entry, and the `packageManager` value every package it manages
/// is tagged with. Must match `PackageManagerCatalog.Winget` on the backend exactly — that name is
/// what the upgrade path's platform bucket is keyed by (see `PlatformBucket.ForPackageManager`).
pub(crate) const WINGET_NAME: &str = "winget";

/// As above, for Chocolatey — matching `PackageManagerCatalog.Chocolatey`.
const CHOCOLATEY_NAME: &str = "Chocolatey";

/// Every string by which a package manager's packages might be recognized in the uninstall
/// registry — the join that keeps one installed application from being reported twice.
///
/// A set of plain identifiers isn't enough, because no single identifier is shared by both sides:
/// winget reports `Mozilla.Firefox`, Chocolatey reports `firefox`, and the registry knows the same
/// install as a subkey called `Mozilla Firefox 154.0.1 (x64 en-US)` with a `DisplayName` of
/// `Mozilla Firefox`. So every key a manager can offer goes in, and a registry entry is skipped if
/// *either* its subkey name or its display name matches one of them.
///
/// Everything is stored lowercased and compared lowercased: winget and the registry routinely
/// disagree on the casing of the same name, and a case-sensitive miss here is silent — it produces
/// a duplicate rather than an error.
#[derive(Debug, Default)]
pub struct ManagedKeys(HashSet<String>);

impl ManagedKeys {
    pub fn insert(&mut self, key: &str) {
        let key = key.trim();
        if !key.is_empty() {
            self.0.insert(key.to_lowercase());
        }
    }

    /// Whether a package manager already reports the application behind this registry entry.
    pub fn claims(&self, subkey_name: &str, display_name: &str) -> bool {
        self.0.contains(&subkey_name.trim().to_lowercase()) || self.0.contains(&display_name.trim().to_lowercase())
    }

    fn extend(&mut self, other: ManagedKeys) {
        self.0.extend(other.0);
    }

    #[cfg(test)]
    fn len(&self) -> usize {
        self.0.len()
    }
}

/// Strips the `ARP\Machine\X64\` (or `ARP\User\...`) prefix winget puts on the id of a package it
/// only knows about because it found it in the uninstall registry — i.e. one with no entry in any
/// configured source.
///
/// What's left is the registry subkey name itself, which is the strongest possible join key: an
/// exact match rather than a name comparison. Anything without that prefix is a real catalog id and
/// is returned unchanged.
fn strip_arp_prefix(winget_id: &str) -> &str {
    if winget_id.starts_with("ARP\\") {
        winget_id.rsplit('\\').next().unwrap_or(winget_id)
    } else {
        winget_id
    }
}

/// Result of [`scan_package_managers`]: the package-manager-managed apps to report, plus the keys
/// those packages already account for.
pub struct PackageManagerScan {
    pub apps: Vec<InstalledApp>,
    /// Passed to [`scan_installed_programs`] so it doesn't report the same application a second
    /// time as a separate, unmanaged entry — the counterpart to the macOS agent's
    /// `cask_app_bundle_names`.
    pub managed_keys: ManagedKeys,
}

/// Reports winget and Chocolatey themselves (with their own versions) plus every package each one
/// manages, tagged accordingly. Returns an empty scan for a manager that isn't installed — most
/// PCs have neither, some have one, a few have both.
pub fn scan_package_managers() -> PackageManagerScan {
    let mut apps = Vec::new();
    let mut managed_keys = ManagedKeys::default();

    let winget = scan_winget();
    apps.extend(winget.apps);
    managed_keys.extend(winget.managed_keys);

    let chocolatey = scan_chocolatey();
    apps.extend(chocolatey.apps);
    managed_keys.extend(chocolatey.managed_keys);

    PackageManagerScan { apps, managed_keys }
}

/// One application's inventory entry, read from the one source the inventory takes it from, for
/// `upgrade::verify_installed_version`'s re-reads: `winget list --id` for a winget row, `choco list`
/// for a Chocolatey one, and the uninstall registry alone for anything else. The whole inventory
/// (`service::collect_installed_applications`) runs winget, Chocolatey and a PowerShell Store query
/// as well, too slow to repeat once a minute on the service thread. The entries come out exactly as
/// the inventory builds them (`winget_rows`, `parse_choco_list`, `scan_installed_programs`), so the
/// version text compares like for like. Empty when the source cannot be read, which a re-read takes
/// as no evidence.
pub fn installed_application(package_manager: Option<&str>, identifier: Option<&str>) -> Vec<InstalledApp> {
    match (package_manager, identifier) {
        (Some(manager), Some(id)) if manager.eq_ignore_ascii_case(WINGET_NAME) => run_package_manager(
            &winget_program(),
            &["list", "--id", id, "--exact", "--accept-source-agreements", "--disable-interactivity"],
        )
        .map(|listing| winget_rows(parse_winget_list(&listing), &HashSet::new()).apps)
        .unwrap_or_default(),
        (Some(manager), Some(id)) if manager.eq_ignore_ascii_case(CHOCOLATEY_NAME) => {
            run_package_manager("choco", &["list", id, "--exact", "--limit-output"])
                .map(|listing| parse_choco_list(&listing).into_iter().map(|(id, version)| chocolatey_app(id, version, None)).collect())
                .unwrap_or_default()
        }
        _ => scan_installed_programs(&ManagedKeys::default()),
    }
}

/// The name the Microsoft Store is reported under. A "Microsoft Store" software title is detected by
/// exactly this name (`SoftwareTitle.IsInstalledOn`, ignoring case), so the two have to agree: rename one
/// and every host that has the Store is served the title's install row again, every hour.
pub const MICROSOFT_STORE_NAME: &str = "Microsoft Store";

/// Whether the Microsoft Store app is on this PC: registered for any user, or provisioned so the
/// next user to sign in gets it. Nothing else in the inventory can see it: it is an AppX package
/// with no uninstall-registry entry, and winget run as SYSTEM does not list it. It matters because
/// the Store is what updates App Installer, and a PC whose Store a provisioning debloat script
/// removed stays on whatever winget it was imaged with, which is what patches most of this fleet's
/// applications. Reporting it lets one "Microsoft Store" title go to every Windows host and act
/// only on the ones without it (IP-940).
///
/// The provisioned list is read only when no user has the Store, since `Get-AppxProvisionedPackage`
/// goes through DISM and costs seconds on every hourly check-in otherwise.
const MICROSOFT_STORE_SCRIPT: &str = r#"
$installed = @(Get-AppxPackage -AllUsers -Name Microsoft.WindowsStore -ErrorAction Stop)
$version = if ($installed.Count) { "$($installed[0].Version)" } else {
    $provisioned = @(Get-AppxProvisionedPackage -Online -ErrorAction Stop | Where-Object { $_.DisplayName -eq 'Microsoft.WindowsStore' })
    if ($provisioned.Count) { "$($provisioned[0].Version)" } else { '' }
}
if ($version) { Write-Output ('VERSION=' + $version) } else { Write-Output 'ABSENT' }
"#;

/// Generous for one AppX query and, when nobody has the Store, one DISM read; a hung one is killed
/// rather than holding up the check-in's inventory report.
const MICROSOFT_STORE_BUDGET: std::time::Duration = std::time::Duration::from_secs(120);

/// The Microsoft Store as an inventory entry, or `None` when it is absent or could not be read.
/// No `application_identifier`, deliberately: `is_patchable` needs one, so Kintsugi never tries to
/// patch the Store, which updates itself.
pub fn scan_microsoft_store() -> Option<InstalledApp> {
    match crate::os_update::run_powershell_within(MICROSOFT_STORE_SCRIPT, MICROSOFT_STORE_BUDGET) {
        Ok(output) if output.status.success() => parse_microsoft_store(&String::from_utf8_lossy(&output.stdout)),
        Ok(output) => {
            crate::logging::warn(&format!(
                "could not tell whether the Microsoft Store is installed: PowerShell exited with {}: {}",
                output.status,
                String::from_utf8_lossy(&output.stderr).trim()
            ));
            None
        }
        Err(err) => {
            crate::logging::warn(&format!("could not run PowerShell to tell whether the Microsoft Store is installed: {err:#}"));
            None
        }
    }
}

/// Parses [`MICROSOFT_STORE_SCRIPT`]'s output: a `VERSION=` line is the Store, anything else is not.
fn parse_microsoft_store(stdout: &str) -> Option<InstalledApp> {
    let version = stdout.lines().find_map(|line| line.trim().strip_prefix("VERSION="))?.trim();
    if version.is_empty() {
        return None;
    }
    Some(InstalledApp {
        name: MICROSOFT_STORE_NAME.to_string(),
        version: version.to_string(),
        package_manager: None,
        application_identifier: None,
        available_version: None,
        update_available: None,
        per_user_only: None,
    })
}

fn empty_scan() -> PackageManagerScan {
    PackageManagerScan { apps: Vec::new(), managed_keys: ManagedKeys::default() }
}

/// How long one package-manager command may run before it is killed and treated as having failed
/// (IP-980). Unbounded, one hung `winget list` or `choco outdated` stopped every check-in at the
/// inventory, which comes before self-update, so the PC could never update itself out of it: it
/// kept registering (so it looked online) and reported nothing else, for days. Generous, because
/// `choco outdated` asks every package's source over the network.
const PACKAGE_MANAGER_BUDGET: std::time::Duration = std::time::Duration::from_secs(5 * 60);

/// Runs a package manager's CLI, returning its stdout on success. Chocolatey is invoked by its bare
/// name, since it installs itself onto the machine-wide PATH a SYSTEM service inherits; winget is
/// not on that PATH, so it arrives here as an absolute path from `winget_program`.
fn run_package_manager(program: &str, args: &[&str]) -> Option<String> {
    run_package_manager_within(program, args, PACKAGE_MANAGER_BUDGET)
}

/// [`run_package_manager`] with its budget as a parameter, for the tests. A command killed at the
/// budget reads exactly as one that failed: that manager's packages are left out of this inventory,
/// the registry scan still reports the applications, and the check-in carries on to self-update.
/// `upgrade::run_bounded` kills the whole process tree, because a child left holding the output pipe
/// would otherwise keep this waiting just the same.
fn run_package_manager_within(program: &str, args: &[&str], budget: std::time::Duration) -> Option<String> {
    let mut command = Command::new(program);
    command.args(args);
    match crate::upgrade::run_bounded(command, Some(budget)) {
        // A listing cut to fit the capture cap would be parsed as the whole of it.
        Ok(finished) if finished.status.is_some_and(|status| status.success()) && finished.stdout.dropped == 0 => {
            Some(String::from_utf8_lossy(&finished.stdout.bytes).to_string())
        }
        Ok(finished) => {
            let outcome = match finished.status {
                Some(status) if status.success() => "printed more than the agent keeps".to_string(),
                Some(status) => format!("exited with {status}"),
                None => format!("did not finish within {} minutes and was killed", budget.as_secs() / 60),
            };
            crate::logging::warn(&format!(
                "`{program} {}` {outcome}: {}",
                args.join(" "),
                String::from_utf8_lossy(&finished.stderr.bytes).trim()
            ));
            None
        }
        // Not a warning: "the manager isn't installed" is the ordinary case on most PCs, and the
        // caller reports an empty scan for it.
        Err(_) => None,
    }
}

/// Where to run winget from. `winget` on PATH is a per-user App Execution Alias
/// (`%LOCALAPPDATA%\Microsoft\WindowsApps\winget.exe`), so the SYSTEM service — which is what runs
/// every scheduled check-in — has no `winget` on its PATH at all, and the scan used to come back
/// empty without a word: no winget row, no winget-managed packages, and "Not checked yet" for
/// every one of them. SYSTEM can, however, list `Program Files\WindowsApps` (administrators
/// cannot), so the real binary inside the newest App Installer package is used when it exists,
/// falling back to the bare name for an interactive or otherwise PATH-equipped caller.
///
/// The server-written winget script (`WingetUpgradeScript.Build`, `Resolve-Winget`) makes the same
/// choice by the same rules for `--update`, so the binary that reports a package is the binary that
/// upgrades it. Change one and change the other.
fn winget_program() -> String {
    match find_packaged_winget() {
        Some(path) => {
            let path = path.to_string_lossy().into_owned();
            crate::logging::info(&format!("using packaged winget at {path}"));
            path
        }
        None => {
            crate::logging::info("no packaged winget under Program Files\\WindowsApps; trying `winget` on PATH");
            "winget".to_string()
        }
    }
}

fn find_packaged_winget() -> Option<PathBuf> {
    let program_files = std::env::var_os("ProgramFiles").map(PathBuf::from).unwrap_or_else(|| PathBuf::from(r"C:\Program Files"));
    let windows_apps = program_files.join("WindowsApps");
    let names: Vec<String> = match std::fs::read_dir(&windows_apps) {
        Ok(entries) => entries.flatten().map(|entry| entry.file_name().to_string_lossy().into_owned()).collect(),
        Err(err) => {
            crate::logging::warn(&format!("could not list {}: {err}", windows_apps.display()));
            return None;
        }
    };
    let native_arch = native_app_installer_arch(std::env::var("PROCESSOR_ARCHITECTURE").ok().as_deref());
    best_app_installer_dir(names.iter().map(String::as_str), native_arch, |name| windows_apps.join(name).join("winget.exe").is_file())
        .map(|name| windows_apps.join(name).join("winget.exe"))
}

/// The App Installer package architecture matching `PROCESSOR_ARCHITECTURE`. Anything but ARM64
/// is treated as x64, the only other architecture App Installer ships for.
fn native_app_installer_arch(processor_architecture: Option<&str>) -> &'static str {
    match processor_architecture {
        Some(arch) if arch.eq_ignore_ascii_case("ARM64") => "arm64",
        _ => "x64",
    }
}

/// Picks among `Microsoft.DesktopAppInstaller_<version>_<arch>__8wekyb3d8bbwe` directory names:
/// only those `has_winget` confirms actually hold winget.exe (so a half-removed newest package
/// falls back to the next one rather than to PATH), the host's own architecture first, then the
/// highest version compared numerically.
fn best_app_installer_dir<'a>(names: impl Iterator<Item = &'a str>, native_arch: &str, has_winget: impl Fn(&str) -> bool) -> Option<&'a str> {
    names
        .filter_map(|name| {
            let rest = name.strip_prefix("Microsoft.DesktopAppInstaller_")?;
            let (version, arch) = rest
                .strip_suffix("_x64__8wekyb3d8bbwe")
                .map(|v| (v, "x64"))
                .or_else(|| rest.strip_suffix("_arm64__8wekyb3d8bbwe").map(|v| (v, "arm64")))?;
            let key: Vec<u64> = version.split('.').map(|part| part.parse().ok()).collect::<Option<_>>()?;
            Some(((arch == native_arch, key), name))
        })
        .filter(|(_, name)| has_winget(name))
        .max_by(|a, b| a.0.cmp(&b.0))
        .map(|(_, name)| name)
}

fn scan_winget() -> PackageManagerScan {
    let winget = winget_program();
    let Some(version_output) = run_package_manager(&winget, &["--version"]) else {
        return empty_scan();
    };

    let mut apps = vec![InstalledApp {
        name: WINGET_NAME.to_string(),
        // winget prints its version as "v1.9.25200"; the leading "v" is stripped so it compares
        // against what the server-written script reports for winget's own row (which strips it too).
        version: version_output.trim().trim_start_matches('v').to_string(),
        package_manager: None,
        application_identifier: Some(WINGET_NAME.to_string()),
        available_version: None,
        update_available: None,
        per_user_only: None,
    }];

    let mut managed_keys = ManagedKeys::default();
    let mut per_user = per_user_msi_names();
    per_user.extend(appx_package_names());
    per_user.extend(per_user_registry_names());

    // --accept-source-agreements so a never-used winget doesn't block forever on a first-run
    // prompt; --disable-interactivity for the same reason. The listing is asked for in the fixed
    // "Name Id Version Available Source" column layout, which is the only machine-readable form
    // winget offers — it has no JSON output mode.
    if let Some(listing) = run_package_manager(
        &winget,
        &["list", "--accept-source-agreements", "--disable-interactivity"],
    ) {
        let rows = winget_rows(parse_winget_list(&listing), &per_user);
        apps.extend(rows.apps);
        managed_keys.extend(rows.managed_keys);
    }

    PackageManagerScan { apps, managed_keys }
}

/// Whether winget knows this row only from the uninstall registry, under a local id such as
/// `ARP\Machine\X64\{8960FCDD-66D4-4180-A172-1AD0DD1A075A}`, because no configured source has a
/// package that matches it.
fn is_arp_id(winget_id: &str) -> bool {
    winget_id.get(..4).is_some_and(|prefix| prefix.eq_ignore_ascii_case("ARP\\"))
}

/// The winget packages to report, and the keys they claim from [`scan_installed_programs`]. Split
/// from [`scan_winget`] so the rules can be tested without winget installed.
///
/// **A row whose id is `ARP\...` is left to the registry scan** (IP-958): it is neither reported as
/// a winget package nor claimed, so [`scan_installed_programs`] reports it like any other unmanaged
/// program, under its uninstall subkey name. That puts it in the server's `Windows` bucket, where
/// a researched vendor script and an admin's signature can patch it. As a winget row it could never
/// be patched: winget cannot upgrade by a local id, and `upgrade::reject_unsafe_script_argument`
/// refuses the backslashes in it, so PDFCreator on HTW-6WR924473K3 failed a patch every cycle.
///
/// `MSIX\...` rows are kept, though winget cannot upgrade them by that id either: an MSIX/AppX
/// package has no uninstall-registry entry, so there is nothing for the registry scan to fall back
/// to, and dropping the row would drop the application from the inventory altogether.
///
/// The exception is an `ARP\` row that Windows Installer holds for one user. The registry scan
/// would report it as machine-wide *with* an id, and a script running as SYSTEM cannot upgrade
/// another user's MSI (see [`per_user_msi_names`]), so it keeps the id-less winget row it had.
///
/// `per_user` holds the lowercased names of what is installed for users one at a time: per-user
/// MSIs, MSIX packages ([`appx_package_names`]) and names found only in user hives
/// ([`per_user_registry_names`]). Such a row is reported without an id.
fn winget_rows(packages: Vec<WingetPackage>, per_user: &HashSet<String>) -> PackageManagerScan {
    let mut apps = Vec::new();
    let mut managed_keys = ManagedKeys::default();

    for package in packages {
        let per_user = per_user.contains(&package.name.trim().to_lowercase());
        if is_arp_id(&package.id) && !per_user {
            continue;
        }

        // Three keys per package, because which one matches depends on how the package got
        // there: the catalog id, the registry subkey name hidden inside an `ARP\...` id (only a
        // per-user MSI's, now), and the display name — which for a winget-listed package is read
        // from the uninstall registry's own DisplayName, making it the reliable join for a
        // catalog package.
        managed_keys.insert(&package.id);
        managed_keys.insert(strip_arp_prefix(&package.id));
        managed_keys.insert(&package.name);

        // A per-user MSI or an MSIX package cannot be upgraded by this SYSTEM service, so it is reported
        // without an id, which keeps it out of every patch cycle (see `per_user_msi_names`, `appx_package_names`,
        // `per_user_registry_names`).
        if per_user {
            crate::logging::info(&format!(
                "winget lists {} as {}, but it is installed per user (an MSI held for one user, an MSIX package, or a name found only in a user's uninstall hive or SYSTEM's own profile); reported without an id, so it is not patched",
                package.name, package.id
            ));
        }

        // The verdict comes from the same `winget list` run that found the row, as SYSTEM, which is
        // the winget `--update` runs as: a blank Available column is that winget saying the upgrade
        // would do nothing. The server would otherwise compare this row against one LatestVersion per
        // application *name*, and several packages share a name ("Node.js" is OpenJS.NodeJS,
        // OpenJS.NodeJS.LTS and OpenJS.NodeJS.24): a PC on the newest Node 24 was told 26.12.1 was
        // waiting, ran `winget upgrade`, which found nothing, and failed a patch every cycle. A per-user
        // MSI's Available names the catalog package winget wrongly matched, so it says nothing.
        let update_available = (!per_user).then_some(package.available.is_some());

        apps.push(InstalledApp {
            name: package.name,
            version: package.version,
            package_manager: Some(WINGET_NAME.to_string()),
            application_identifier: (!per_user).then_some(package.id),
            available_version: package.available,
            update_available,
            per_user_only: per_user.then_some(true),
        });
    }

    PackageManagerScan { apps, managed_keys }
}

/// Where Windows Installer records which account each product is installed for: one subkey per SID
/// (`S-1-5-18` for a per-machine install), each holding `Products\<packed product code>`.
const MSI_USER_DATA_KEY: &str = r"SOFTWARE\Microsoft\Windows\CurrentVersion\Installer\UserData";
const LOCAL_SYSTEM_SID: &str = "S-1-5-18";

/// Read only the machine installation corresponding to each already reported
/// product code. No SID, cache path or other registry metadata is transmitted.
/// Avoid Win32_Product, whose enumeration can trigger installer repairs.
pub fn verified_installer_codes(apps: &[InstalledApp], publishers: &[ApplicationPublisher]) -> Vec<String> {
    let path = format!(r"{MSI_USER_DATA_KEY}\{LOCAL_SYSTEM_SID}\Products");
    let Ok(products) = RegKey::predef(HKEY_LOCAL_MACHINE).open_subkey_with_flags(path, KEY_READ | KEY_WOW64_64KEY) else {
        return Vec::new();
    };
    corroborated_products(apps, publishers, |packed| {
        let props = products.open_subkey_with_flags(format!(r"{packed}\InstallProperties"), KEY_READ | KEY_WOW64_64KEY).ok()?;
        Some((props.get_value("DisplayName").ok()?, props.get_value("DisplayVersion").ok()?, props.get_value("Publisher").ok()?))
    })
}

fn corroborated_products(
    apps: &[InstalledApp],
    publishers: &[ApplicationPublisher],
    mut properties: impl FnMut(&str) -> Option<(String, String, String)>,
) -> Vec<String> {
    if publishers.is_empty() || publishers.len() > 512 { return Vec::new(); }
    let mut seen = HashSet::new();
    let mut result = Vec::new();
    for app in apps {
        if !seen.insert(app.name.trim().to_lowercase()) || app.per_user_only == Some(true) || app.package_manager.is_some() {
            continue;
        }
        let Some(id) = app.application_identifier.as_deref() else { continue };
        let Some(packed) = packed_product_code(id) else { continue };
        let Some(row) = publishers.iter().find(|p| !p.per_user && p.name == app.name && p.version == app.version) else { continue };
        let Some((name, version, publisher)) = properties(&packed) else { continue };
        if version.trim() == app.version && publisher.trim().eq_ignore_ascii_case(&row.publisher)
            && (name.trim() == app.name || display_name_without_version(&name, Some(&version)) == app.name) {
            result.push(id.to_owned());
        }
    }
    result
}

/// Lowercased display names of the uninstall entries under HKLM that are Windows Installer products
/// installed for one user, not for the machine.
///
/// Such a product's entry sits in HKLM's uninstall key beside the machine-wide ones, so the scan above
/// reads it as machine-wide and `winget list` (run as SYSTEM) pins a catalog id on it by name. But this
/// service upgrades as SYSTEM, and SYSTEM's msiexec cannot upgrade another user's install: winget
/// installs or finds the machine-wide package instead, exits 0, and the user's copy stays where it was.
/// That made a failed patch every cycle on a PC whose user had their own AWS CLI ("AWS Command Line
/// Interface v2 (User)", a different product from Amazon's own MSI) beside the machine-wide one.
/// Whose install it is comes from `Installer\UserData\<SID>\Products`; a name a non-MSI or per-machine
/// entry also carries is left out, so a per-user copy can never hide a machine-wide one of the same name.
/// Best effort: anything unreadable leaves the name out, which is the behaviour before this existed.
fn per_user_msi_names() -> HashSet<String> {
    let hklm = RegKey::predef(HKEY_LOCAL_MACHINE);
    let Ok(user_data) = hklm.open_subkey_with_flags(MSI_USER_DATA_KEY, KEY_READ | KEY_WOW64_64KEY) else {
        return HashSet::new();
    };
    let sids: Vec<String> = user_data.enum_keys().flatten().collect();
    let mut per_user = HashSet::new();
    let mut other = HashSet::new();

    for flags in [KEY_READ | KEY_WOW64_64KEY, KEY_READ | KEY_WOW64_32KEY] {
        let Ok(uninstall) = hklm.open_subkey_with_flags(UNINSTALL_KEY, flags) else {
            continue;
        };
        for subkey_name in uninstall.enum_keys().flatten() {
            let Ok(name) = uninstall.open_subkey_with_flags(&subkey_name, flags).and_then(|key| key.get_value::<String, _>("DisplayName")) else {
                continue;
            };
            let owners: Vec<&str> = match packed_product_code(&subkey_name) {
                Some(packed) => sids
                    .iter()
                    .filter(|sid| user_data.open_subkey_with_flags(format!(r"{sid}\Products\{packed}"), KEY_READ | KEY_WOW64_64KEY).is_ok())
                    .map(String::as_str)
                    .collect(),
                None => Vec::new(),
            };
            if is_installed_for_one_user_only(&owners) {
                per_user.insert(name.trim().to_lowercase());
            } else {
                other.insert(name.trim().to_lowercase());
            }
        }
    }

    per_user.retain(|name| !other.contains(name));
    per_user
}

/// Lowercased names of the applications whose uninstall entry is in a person's own hive (or SYSTEM's own
/// HKCU) and in neither HKLM view (IP-1176).
///
/// A winget package whose manifest says `Scope: user` (Logi Tune, IAP Desktop) is installed into the
/// person's profile and registered under their HKCU. `winget list` run as SYSTEM still names it and pins
/// its catalog id on it, so the row went out as an ordinary winget package, and claiming the name in
/// [`ManagedKeys`] made [`scan_installed_programs`] skip the person's own entry before it could be
/// flagged per user. Every hour the server-written winget script ran as SYSTEM, installed the package
/// for SYSTEM, and left the person's copy where it was. A copy SYSTEM itself was given that way sits in
/// SYSTEM's HKCU, which the scan of people's hives (`is_user_hive_sid`) leaves out, so it is read here too.
///
/// Matched the way [`ManagedKeys::claims`] matches a registry entry: under its raw `DisplayName` and the
/// version-stripped name [`scan_installed_programs`] would report it by. A name either spelling of which
/// an HKLM entry also carries is left out, so a per-user copy never hides a machine-wide one, which stays
/// an ordinary winget row. Read-only (`KEY_READ`): nothing read from a user's hive or SYSTEM's profile is
/// run, passed to anything or deleted (IP-1165). Best effort: an unreadable view adds nothing, which is
/// the behaviour before this existed.
fn per_user_registry_names() -> HashSet<String> {
    let mut machine = Vec::new();
    for flags in [KEY_READ | KEY_WOW64_64KEY, KEY_READ | KEY_WOW64_32KEY] {
        if let Ok(key) = RegKey::predef(HKEY_LOCAL_MACHINE).open_subkey_with_flags(UNINSTALL_KEY, flags) {
            machine.extend(display_names(&key, flags));
        }
    }

    let mut user = Vec::new();
    // The service runs as SYSTEM, so this is SYSTEM's own hive.
    if let Ok(key) = RegKey::predef(HKEY_CURRENT_USER).open_subkey_with_flags(UNINSTALL_KEY, KEY_READ) {
        user.extend(display_names(&key, KEY_READ));
    }
    if let Ok(users) = RegKey::predef(HKEY_USERS).open_subkey_with_flags("", KEY_READ) {
        for sid in users.enum_keys().flatten().filter(|sid| is_user_hive_sid(sid)) {
            if let Ok(key) = users.open_subkey_with_flags(format!(r"{sid}\{UNINSTALL_KEY}"), KEY_READ) {
                user.extend(display_names(&key, KEY_READ));
            }
        }
    }

    names_only_per_user(user, machine)
}

/// Every entry's `DisplayName` and `DisplayVersion` under one opened uninstall key. Only reads.
fn display_names(uninstall: &RegKey, flags: u32) -> Vec<(String, Option<String>)> {
    uninstall
        .enum_keys()
        .flatten()
        .filter_map(|subkey_name| {
            let subkey = uninstall.open_subkey_with_flags(&subkey_name, flags).ok()?;
            let name: String = subkey.get_value("DisplayName").ok()?;
            let version = subkey.get_value::<String, _>("DisplayVersion").ok();
            Some((name, version))
        })
        .collect()
}

/// Both spellings an entry is matched under: its raw `DisplayName` and the version-stripped name, lowercased.
fn entry_spellings(display_name: &str, display_version: Option<&str>) -> Vec<String> {
    let raw = display_name.trim();
    if raw.is_empty() {
        return Vec::new();
    }
    let version = display_version.map(str::trim).filter(|v| !v.is_empty());
    let mut spellings = vec![raw.to_lowercase(), display_name_without_version(raw, version).to_lowercase()];
    spellings.dedup();
    spellings
}

/// The rule of [`per_user_registry_names`] without the registry: every spelling of each per-user entry,
/// unless either spelling of it is also a machine-wide entry's.
fn names_only_per_user(
    user: impl IntoIterator<Item = (String, Option<String>)>,
    machine: impl IntoIterator<Item = (String, Option<String>)>,
) -> HashSet<String> {
    let machine: HashSet<String> = machine.into_iter().flat_map(|(name, version)| entry_spellings(&name, version.as_deref())).collect();
    user.into_iter()
        .map(|(name, version)| entry_spellings(&name, version.as_deref()))
        .filter(|spellings| !spellings.iter().any(|spelling| machine.contains(spelling)))
        .flatten()
        .collect()
}

/// Where Windows lists every MSIX/AppX package installed for any user, one subkey per package full name.
const APPX_ALL_USER_APPLICATIONS_KEY: &str = r"SOFTWARE\Microsoft\Windows\CurrentVersion\Appx\AppxAllUserStore\Applications";

/// Lowercased names of the MSIX/AppX packages installed on this PC (`MSTeams`, `Claude`).
///
/// An MSIX package is registered per user, and winget run as SYSTEM, as this service upgrades, cannot
/// upgrade it: the new Teams client (8 hosts) and the Claude desktop app (2) failed every cycle with
/// 0x80070057 in Dec 2026. Both update themselves. As SYSTEM, `winget list` names such a row by its package
/// name, which is the part of the full name before the first `_`, so that is what is matched. Best
/// effort: an unreadable key leaves nothing out, which is the behaviour before this existed.
fn appx_package_names() -> HashSet<String> {
    let Ok(applications) = RegKey::predef(HKEY_LOCAL_MACHINE).open_subkey_with_flags(APPX_ALL_USER_APPLICATIONS_KEY, KEY_READ | KEY_WOW64_64KEY) else {
        return HashSet::new();
    };
    applications.enum_keys().flatten().filter_map(|full_name| appx_package_name(&full_name)).collect()
}

/// The package name in an MSIX/AppX package full name (`<name>_<version>_<arch>_<resource>_<publisher id>`),
/// lowercased. `None` for a key that is not shaped like one.
fn appx_package_name(full_name: &str) -> Option<String> {
    let (name, rest) = full_name.split_once('_')?;
    (!name.is_empty() && rest.contains('_')).then(|| name.to_lowercase())
}

/// Whether Windows Installer holds a product for users only: registered under at least one SID and
/// not under Local System. No registration at all (not an MSI, or unreadable) is not per-user.
fn is_installed_for_one_user_only(owners: &[&str]) -> bool {
    !owners.is_empty() && !owners.iter().any(|sid| sid.eq_ignore_ascii_case(LOCAL_SYSTEM_SID))
}

/// Windows Installer's "packed" spelling of a product code, the key name it files a product under: the
/// first three groups reversed, the last two with each pair of characters swapped.
/// `{39F7F98F-3A8C-43B4-B6C3-778FB442B040}` is `F89F7F93C8A34B346B3C77F84B240B04`. `None` for anything
/// that is not a braced GUID, which is every uninstall entry that is not an MSI product.
/// `WingetUpgradeScript`'s `ConvertTo-PackedProductCode` is the same rule, with the same test vectors.
fn packed_product_code(subkey_name: &str) -> Option<String> {
    let inner = subkey_name.strip_prefix('{')?.strip_suffix('}')?;
    let groups: Vec<&str> = inner.split('-').collect();
    let shaped = groups.iter().map(|group| group.len()).eq([8, 4, 4, 4, 12]) && inner.chars().all(|c| c == '-' || c.is_ascii_hexdigit());
    if !shaped {
        return None;
    }
    let mut packed: String = groups[..3].iter().flat_map(|group| group.chars().rev()).collect();
    for group in &groups[3..] {
        let chars: Vec<char> = group.chars().collect();
        for pair in chars.chunks(2) {
            packed.push(pair[1]);
            packed.push(pair[0]);
        }
    }
    Some(packed.to_ascii_uppercase())
}

/// One row of `winget list`'s table output.
#[derive(Debug, PartialEq, Eq)]
struct WingetPackage {
    name: String,
    id: String,
    version: String,
    available: Option<String>,
}

/// Parses `winget list`'s fixed-width table.
///
/// Split out from the subprocess call so it can be exercised against real captured output rather
/// than only on a machine with winget installed. The table's columns are positional, not
/// delimited: a package's display name routinely contains spaces, so splitting on whitespace would
/// tear names apart. The header row's own column offsets are what defines the field boundaries,
/// which is why parsing starts by finding it.
fn parse_winget_list(output: &str) -> Vec<WingetPackage> {
    // Split on carriage returns as well as newlines. winget draws its "searching" spinner by
    // overwriting one line with bare `\r`s, so the spinner frames and the real header arrive as a
    // single `\n`-delimited line — which meant `str::lines()` never found a line *starting* with
    // "Name", and every package on the machine was silently dropped.
    let lines: Vec<&str> = output.split(['\r', '\n']).collect();

    // The header is the line starting with "Name" that also carries an "Id" column. Everything
    // before it is a progress spinner and first-run banner text. No header means winget printed
    // something other than a listing (an error, an empty result) — nothing to parse.
    let Some(header_index) = lines.iter().position(|line| line.trim_start().starts_with("Name") && line.contains("Id")) else {
        return Vec::new();
    };

    let header = lines[header_index];
    let (Some(id_start), Some(version_start)) = (header.find("Id"), header.find("Version")) else {
        return Vec::new();
    };
    let available_start = header.find("Available");
    // The listing's last column names the source a package came from ("winget", "msstore"). It has
    // to bound the Available column, or a package that *does* have an update reports its available
    // version with the source name glued onto the end.
    let source_start = header.find("Source");

    let mut packages = Vec::new();

    for line in lines.iter().skip(header_index + 1) {
        // The row of dashes separating the header from the data, and any trailing summary line.
        if line.trim().is_empty() || line.trim_start().starts_with('-') {
            continue;
        }

        let name = slice_columns(line, 0, id_start);
        let id = slice_columns(line, id_start, version_start);
        let version_end = available_start.or(source_start).unwrap_or(line.len());
        let version = slice_columns(line, version_start, version_end);

        if name.is_empty() || id.is_empty() || version.is_empty() {
            continue;
        }

        let available = available_start
            .map(|start| slice_columns(line, start, source_start.unwrap_or(line.len())))
            .filter(|value| !value.is_empty())
            // A real version always starts with a digit. Belt and braces alongside the Source
            // bound above: on a listing with no Source column at all, this is what keeps a stray
            // trailing token out of the reported available version.
            .filter(|value| value.starts_with(|c: char| c.is_ascii_digit()));

        packages.push(WingetPackage { name, id, version, available });
    }

    packages
}

/// Reads `line`'s bytes between two column offsets, tolerating a row shorter than the header (the
/// last columns are simply absent) and a multi-byte character straddling the boundary.
fn slice_columns(line: &str, start: usize, end: usize) -> String {
    let chars: Vec<char> = line.chars().collect();
    if start >= chars.len() {
        return String::new();
    }
    let end = end.min(chars.len());
    chars[start..end].iter().collect::<String>().trim().to_string()
}

fn scan_chocolatey() -> PackageManagerScan {
    let Some(version_output) = run_package_manager("choco", &["--version"]) else {
        return empty_scan();
    };

    let mut apps = vec![InstalledApp {
        name: CHOCOLATEY_NAME.to_string(),
        version: version_output.trim().to_string(),
        package_manager: None,
        application_identifier: Some("chocolatey".to_string()),
        available_version: None,
        update_available: None,
        per_user_only: None,
    }];

    let mut managed_keys = ManagedKeys::default();

    // --limit-output is Chocolatey's machine-readable mode: one "id|version" per line, no banner,
    // no summary. Unlike winget there's no column guessing to do.
    let installed = run_package_manager("choco", &["list", "--limit-output"])
        .map(|listing| parse_choco_list(&listing))
        .unwrap_or_default();

    // Asked for separately because `choco list` alone never reports what's available. Best-effort:
    // this reaches the network, so it's the piece most likely to fail, and a failure here just
    // means the backend learns the latest version from the upgrade script instead.
    let available: HashMap<String, String> = run_package_manager("choco", &["outdated", "--limit-output"])
        .map(|listing| parse_choco_outdated(&listing))
        .unwrap_or_default();

    for (id, version) in installed {
        // Chocolatey's own package is already reported above, as the manager itself.
        if id.eq_ignore_ascii_case("chocolatey") {
            continue;
        }

        // Chocolatey offers only its own package id — `choco list` has no display-name column, and
        // the id is often nothing like the name the underlying installer registers ("firefox" vs
        // "Mozilla Firefox"). So a Chocolatey package whose installer writes an unrelated
        // uninstall-registry entry is still reported twice: once here, once from the registry.
        // Closing that gap properly means reading the `.registry` snapshot Chocolatey writes under
        // `%ChocolateyInstall%\.chocolatey\<id>.<version>\`, which records the exact registry keys
        // that package created — worth doing if duplicates turn out to be common in practice.
        managed_keys.insert(&id);

        let available_version = available.get(&id).cloned();
        apps.push(chocolatey_app(id, version, available_version));
    }

    PackageManagerScan { apps, managed_keys }
}

/// A Chocolatey package as the inventory reports it, named by its id (`choco list` has no other name).
fn chocolatey_app(id: String, version: String, available_version: Option<String>) -> InstalledApp {
    InstalledApp {
        name: id.clone(),
        version,
        package_manager: Some(CHOCOLATEY_NAME.to_string()),
        available_version,
        update_available: None,
        per_user_only: None,
        application_identifier: Some(id),
    }
}

/// Parses `choco list --limit-output`: one `id|version` per line.
fn parse_choco_list(output: &str) -> Vec<(String, String)> {
    output
        .lines()
        .filter_map(|line| {
            let (id, version) = line.trim().split_once('|')?;
            (!id.is_empty() && !version.is_empty()).then(|| (id.to_string(), version.to_string()))
        })
        .collect()
}

/// Parses `choco outdated --limit-output`: one
/// `id|current version|available version|is pinned` per line.
fn parse_choco_outdated(output: &str) -> HashMap<String, String> {
    output
        .lines()
        .filter_map(|line| {
            let mut fields = line.trim().split('|');
            let id = fields.next()?;
            let _current = fields.next()?;
            let available = fields.next()?;
            (!id.is_empty() && !available.is_empty()).then(|| (id.to_string(), available.to_string()))
        })
        .collect()
}

#[cfg(test)]
mod tests {
    /// IP-1128: `ProductType` as Windows writes it. Only a workstation is not a server; a value nobody recognises is
    /// `None`, which `is_server` treats as a PC so an end-user device never changes behaviour on a strange registry.
    #[test]
    fn product_type_reads_the_three_registry_words_and_nothing_else() {
        assert_eq!(super::product_type_number("WinNT"), Some(1));
        assert_eq!(super::product_type_number("LanmanNT"), Some(2));
        assert_eq!(super::product_type_number("ServerNT"), Some(3));
        assert_eq!(super::product_type_number(" servernt "), Some(3));
        assert_eq!(super::product_type_number(""), None);
        assert_eq!(super::product_type_number("Server"), None);
    }

    #[test]
    fn only_a_workstation_is_not_a_server() {
        assert!(!super::is_server_product_type(1));
        assert!(super::is_server_product_type(2));
        assert!(super::is_server_product_type(3));
    }

    fn app(name: &str, version: &str, id: &str) -> InstalledApp {
        InstalledApp {
            name: name.to_string(),
            version: version.to_string(),
            package_manager: None,
            application_identifier: Some(id.to_string()),
            available_version: None,
            update_available: None,
            per_user_only: None,
        }
    }

    #[test]
    fn user_hive_filter_keeps_real_users_only() {
        assert!(is_user_hive_sid("S-1-5-21-1-2-3-1001"));
        assert!(is_user_hive_sid("S-1-12-1-1-2-3-4"));
        assert!(!is_user_hive_sid("S-1-5-21-1-2-3-1001_Classes"));
        assert!(!is_user_hive_sid(".DEFAULT"));
        assert!(!is_user_hive_sid("S-1-5-18"));
        assert!(!is_user_hive_sid("S-1-5-19"));
        assert!(!is_user_hive_sid("S-1-5-20"));
        assert!(valid_profile_sid("S-1-5-21-1-2-3-1001"));
        assert!(valid_profile_sid("S-1-12-1-1-2-3-4"));
        assert!(!valid_profile_sid("S-1-5-21-1-2-3-1001.bak"));
        assert!(!valid_profile_sid("S-1-5-21-1-2-3"));
        assert!(!valid_profile_sid("S-1-12-1-1-2-3-4294967296"));
    }

    fn entry(name: &str, version: &str, id: &str, per_user: bool) -> UninstallEntry {
        UninstallEntry { app: app(name, version, id), reported_name: name.to_string(), per_user, publisher: None }
    }

    #[test]
    fn publishers_are_specific_to_one_version_and_scope_and_omit_conflicts() {
        let mut machine = entry("Reader", "1.0", "local-key", false);
        machine.publisher = Some("Example Inc.".into());
        let mut user = entry("Reader", "1.0", "user-key", true);
        user.publisher = Some("Another".into());
        let mut old = entry("Reader", "0.9", "old-key", false);
        old.publisher = Some("Earlier".into());
        let (apps, mut observations) = reduce_programs(vec![machine, user, old], &ManagedKeys::default());
        let rows = application_publishers(&apps, &observations);
        assert_eq!(rows.len(), 3);
        assert_eq!(serde_json::to_value(&rows[1]).unwrap(), serde_json::json!({
            "name": "Reader", "version": "1.0", "perUser": false, "publisher": "Example Inc."
        }));
        assert_eq!(rows[2].publisher, "Another");
        observations.push(ObservedVersion {
            name: "reader".into(), version: "1.0".into(), per_user: false, publisher: Some("Conflict".into()), running: false,
        });
        assert_eq!(application_publishers(&apps, &observations).len(), 2);
        assert!(!serde_json::to_string(&observations).unwrap().contains("publisher"));
        for bad in ["", "user@example.org", "domain\\user", "S-1-12-1-2", "bad\nkey", "https://example.test"] {
            assert!(!valid_publisher(bad));
        }
        assert!(!valid_publisher(&"a".repeat(129)));
    }

    fn profile_list(profiles: &[(&str, u64)]) -> ProfileList {
        ProfileList {
            build: Some("26100.1234".into()),
            profiles: profiles.iter().map(|&(sid, stamp)| (sid.to_string(), Some(stamp))).collect(),
        }
    }

    fn profile_report(
        cache: &mut ProfileCache,
        list: &ProfileList,
        loaded: &[(&str, std::ops::Range<usize>)],
        rows: &[ObservedVersion],
        now: i64,
    ) -> (bool, Option<RecentUserProfileInventory>) {
        let loaded = loaded.iter().map(|(sid, range)| (sid.to_string(), range.clone())).collect();
        cache.update(Some(list.clone()), Some(list.clone()), &loaded, rows, now)
    }

    #[test]
    fn signed_out_copies_keep_their_original_age_and_never_become_live_or_patchable() {
        let mut cache = ProfileCache::default();
        let list = profile_list(&[("A", 1), ("B", 2)]);
        let mut managed = ManagedKeys::default();
        managed.insert("Managed");
        let (apps, rows) = reduce_programs(vec![
            entry("Browser", "10", "machine", false),
            entry("Managed", "2", "private-id", true),
            entry("Browser", "1", "other-id", true),
            entry("Other", "3", "third-id", true),
        ], &managed);
        assert_eq!(apps[0].application_identifier.as_deref(), Some("machine"));
        assert_eq!(apps[0].version, "10");
        let (live, recent) = profile_report(&mut cache, &list, &[("A", 1..3), ("B", 3..4)], &rows, 60);
        assert!(live && recent.is_none());

        // Only B signs in again. No identity, registry identifier or work from either profile
        // can appear in the historical payload. A's manager-claimed and hidden copies both count.
        let (live, recent) = profile_report(&mut cache, &list, &[("B", 3..4)], &rows, 120);
        assert!(!live);
        assert_eq!(serde_json::to_value(recent.unwrap()).unwrap(), serde_json::json!({
            "operatingSystemVersionId": "26100.1234",
            "oldestObservedUtc": "1970-01-01T00:01:00Z",
            "allProfilesCovered": true,
            "applications": [
                {"name":"Browser","version":"1","observedUtc":"1970-01-01T00:01:00Z"},
                {"name":"Managed","version":"2","observedUtc":"1970-01-01T00:01:00Z"}
            ]
        }));
        for now in [180, 60 + PROFILE_MAX_AGE - 1] {
            let (live, recent) = profile_report(&mut cache, &list, &[], &[], now);
            let recent = recent.unwrap();
            assert!(!live && recent.all_profiles_covered);
            assert_eq!(recent.applications.len(), 3);
            assert_eq!(recent.oldest_observed_utc, "1970-01-01T00:01:00Z");
        }
        let recent = profile_report(&mut cache, &list, &[], &[], 60 + PROFILE_MAX_AGE).1.unwrap();
        assert!(!recent.all_profiles_covered);
        assert_eq!(recent.applications.len(), 1);
        assert_eq!(recent.oldest_observed_utc, "1970-01-01T00:02:00Z");
        assert!(profile_report(&mut cache, &list, &[], &[], 120 + PROFILE_MAX_AGE).1.is_none());
    }

    #[test]
    fn only_a_verified_empty_profile_list_without_loaded_users_is_complete() {
        let mut cache = ProfileCache::default();
        let empty = profile_list(&[]);
        let (live, recent) = profile_report(&mut cache, &empty, &[], &[], 100);
        assert!(live && recent.is_none());
        assert!(!profile_report(&mut cache, &empty, &[("A", 0..0)], &[], 101).0);
        assert!(!cache.update(None, None, &LoadedProfiles::new(), &[], 102).0);
        assert!(!cache.update(Some(empty), Some(profile_list(&[("A", 1)])), &LoadedProfiles::new(), &[], 103).0);
    }

    #[test]
    fn an_old_empty_profile_does_not_age_the_latest_observation_of_each_version() {
        let mut cache = ProfileCache::default();
        let list = profile_list(&[("A", 1), ("B", 2), ("C", 3)]);
        let (_, rows) = reduce_programs(vec![entry("Editor", "1", "id", true)], &ManagedKeys::default());
        profile_report(&mut cache, &list, &[("A", 0..0), ("B", 0..1)], &rows, 60);
        profile_report(&mut cache, &list, &[("C", 0..1)], &rows, 23 * 3600);
        let recent = profile_report(&mut cache, &list, &[], &[], PROFILE_MAX_AGE - 60).1.unwrap();
        assert!(recent.all_profiles_covered);
        assert_eq!(recent.oldest_observed_utc, "1970-01-01T00:01:00Z");
        assert_eq!(recent.applications.len(), 1);
        assert_eq!(recent.applications[0].observed_utc, "1970-01-01T23:00:00Z");
    }

    #[test]
    fn no_sign_in_is_unknown_and_only_a_completed_empty_scan_can_replace_the_previous_reading() {
        let mut cache = ProfileCache::default();
        let list = profile_list(&[("A", 1)]);
        let (live, recent) = profile_report(&mut cache, &list, &[], &[], 100);
        assert!(!live && recent.is_none());
        let (_, rows) = reduce_programs(vec![entry("Editor", "1", "id", true)], &ManagedKeys::default());
        assert!(profile_report(&mut cache, &list, &[("A", 0..1)], &rows, 110).0);
        let new_load = profile_list(&[("A", 2)]);
        let (live, recent) = profile_report(&mut cache, &new_load, &[("A", 0..0)], &[], 120);
        assert!(live && recent.is_none());
        let recent = profile_report(&mut cache, &new_load, &[], &[], 130).1.unwrap();
        assert!(recent.applications.is_empty() && recent.all_profiles_covered);
        assert_eq!(recent.oldest_observed_utc, "1970-01-01T00:02:00Z");
    }

    #[test]
    fn a_bad_replacement_drops_just_that_profiles_old_copy_and_keeps_coverage_partial() {
        let mut cache = ProfileCache::default();
        let list = profile_list(&[("A", 1), ("B", 2)]);
        let (_, mut rows) = reduce_programs(vec![
            entry("Editor", "1", "first", true), entry("Reader", "2", "second", true),
        ], &ManagedKeys::default());
        profile_report(&mut cache, &list, &[("A", 0..1), ("B", 1..2)], &rows, 100);
        rows[0].name = "example@example.com".into();
        profile_report(&mut cache, &list, &[("A", 0..1)], &rows, 110);
        let recent = profile_report(&mut cache, &list, &[], &[], 120).1.unwrap();
        assert!(!recent.all_profiles_covered);
        assert_eq!(recent.applications.len(), 1);
        assert_eq!(recent.applications.first().unwrap().name, "Reader");
        // A hive without a matching ProfileList entry is a race or an unsupported profile.
        let (live, recent) = profile_report(&mut cache, &list, &[("C", 0..0)], &[], 130);
        assert!(!live && recent.is_none() && cache.profiles.is_empty());
    }

    #[test]
    fn changed_or_unverified_profiles_cannot_resurrect_an_old_reading() {
        let list = profile_list(&[("A", 1)]);
        let mut changed_build = list.clone();
        changed_build.build = Some("26100.1235".into());
        let mut missing_build = list.clone();
        missing_build.build = None;
        let mut missing_stamp = list.clone();
        missing_stamp.profiles.insert("A".into(), None);
        for (current, now) in [
            (profile_list(&[("B", 2)]), 120), // removed
            (profile_list(&[("A", 2)]), 120), // signed in and out between scans
            (missing_stamp, 120), (changed_build, 120), (missing_build, 120),
            (list.clone(), 99), (list.clone(), 100 + PROFILE_MAX_AGE),
        ] {
            let mut cache = ProfileCache::default();
            profile_report(&mut cache, &list, &[("A", 0..0)], &[], 100);
            assert!(profile_report(&mut cache, &current, &[], &[], now).1.is_none());
            assert!(profile_report(&mut cache, &list, &[], &[], 140).1.is_none());
        }
        for after in [None, Some(profile_list(&[("A", 2)]))] {
            let mut cache = ProfileCache::default();
            profile_report(&mut cache, &list, &[("A", 0..0)], &[], 100);
            let (live, recent) = cache.update(Some(list.clone()), after, &LoadedProfiles::new(), &[], 110);
            assert!(!live && recent.is_none() && cache.profiles.is_empty());
        }
    }

    #[test]
    fn bounded_cache_never_substitutes_a_truncated_profile_for_a_complete_scan() {
        let list = profile_list(&[("A", 1), ("B", 2)]);
        let mut cache = ProfileCache::default();
        let mut rows: Vec<_> = (0..=MAX_CACHED_APPLICATIONS).map(|_| ObservedVersion {
            name: "Reader".into(), version: "1".into(), per_user: true, publisher: None, running: false,
        }).collect();
        profile_report(&mut cache, &list, &[("A", 0..MAX_CACHED_APPLICATIONS)], &rows, 100);
        assert_eq!(cache.profiles["A"].applications.len(), MAX_CACHED_APPLICATIONS);
        assert!(profile_report(&mut cache, &list, &[("B", 0..1)], &rows, 110).1.is_none());
        assert!(cache.profiles.is_empty());
        profile_report(&mut cache, &list, &[("A", 0..rows.len())], &rows, 120);
        assert!(cache.profiles.is_empty());
        rows[0].version = "1".repeat(65);
        profile_report(&mut cache, &list, &[("A", 0..1)], &rows, 130);
        assert!(cache.profiles.is_empty());
        let mut many = list.clone();
        for i in 0..MAX_CACHED_PROFILES {
            many.profiles.insert(i.to_string(), Some(1));
        }
        profile_report(&mut cache, &many, &[("A", 0..0)], &[], 140);
        assert!(cache.profiles.is_empty());
        assert!(!valid_profile_field(&"😀".repeat(128), 255));
        assert!(!valid_profile_field(r"C:\Users\example\tool", 255));
        assert!(!valid_profile_field("example@example.com", 255));
        assert!(!valid_profile_field("Product S-1-5-21-1-2-3-1001", 255));
    }

    #[test]
    fn an_unreadable_registry_value_is_not_a_missing_optional_value() {
        use std::io::{Error, ErrorKind};
        let mut verified = true;
        let missing = || Err::<String, _>(Error::from(ErrorKind::NotFound));
        assert!(optional_uninstall_value(missing(), &mut verified).is_none());
        assert!(verified);
        assert!(optional_uninstall_value::<String>(Err(Error::from(ErrorKind::PermissionDenied)), &mut verified).is_none());
        assert!(optional_uninstall_value(missing(), &mut verified).is_none());
        assert!(!verified);
    }

    #[test]
    fn reporting_retains_hidden_user_versions_without_changing_the_upgrade_target() {
        for claimed in [false, true] {
            let mut keys = ManagedKeys::default();
            if claimed {
                keys.insert("Google Chrome");
            }
            let (mut apps, observed) = reduce_programs(vec![
                entry("Google Chrome", "157.0", "machine", false),
                entry("google chrome", "147.0", "private-id", true),
                entry("Google Chrome", "147.0", "other-id", true),
            ], &keys);
            if claimed {
                assert!(apps.is_empty());
                apps.push(app("Google Chrome", "157.0", "Google.Chrome"));
            }
            assert_eq!(apps.len(), 1);
            assert_eq!(apps[0].version, "157.0");
            let extras = additional_versions(&apps, observed);
            assert_eq!(serde_json::to_value(&extras).unwrap(), serde_json::json!([
                {"name": "google chrome", "version": "147.0", "perUser": true}
            ]));
        }
    }

    #[test]
    fn a_running_browser_older_than_its_staged_update_is_an_additional_version() {
        use crate::browser_updates::App;
        let apps = vec![app("Google Chrome", "159.0.8154.108", "Google.Chrome"), app("Microsoft Edge", "159.0.4402.55", "Microsoft.Edge")];
        let mut observed = running_browser_observations(vec![
            (App::Chrome, false, "156.0.8078.80".to_string()),
            (App::Edge, false, "159.0.4402.55".to_string()),
        ]);
        let publishers = application_publishers(&apps, &observed);
        assert_eq!(serde_json::to_value(&publishers).unwrap(), serde_json::json!([
            {"name": "Google Chrome", "version": "156.0.8078.80", "perUser": false, "publisher": "Google LLC"},
            {"name": "Microsoft Edge", "version": "159.0.4402.55", "perUser": false, "publisher": "Microsoft Corporation"}
        ]));
        observed.push(running_browser_observations(vec![(App::Chrome, false, "156.0.8078.80".to_string())]).remove(0));
        // The staged version is the primary row; only the older running one is extra, and only once.
        assert_eq!(serde_json::to_value(additional_versions(&apps, observed)).unwrap(), serde_json::json!([
            {"name": "Google Chrome", "version": "156.0.8078.80", "perUser": false, "running": true}
        ]));
    }

    #[test]
    fn same_version_user_copy_is_evidence_for_later_signed_out_reports() {
        let (apps, observed) = reduce_programs(vec![
            entry("Browser", "1", "machine", false),
            entry("Browser", "1", "other", true),
        ], &ManagedKeys::default());
        let extra = additional_versions(&apps, observed);
        assert_eq!(extra.len(), 1);
        assert!(extra[0].per_user);
    }

    #[test]
    fn a_machine_wide_copy_is_never_hidden_by_a_newer_per_user_one() {
        // Machine-wide Chrome 120 failed to patch; one user has their own Chrome 131. The host must
        // still say 120, or CVE matching, the patch queue and the failure reconciler all go blind to it.
        let out = keep_one_per_name(vec![
            entry("Google Chrome", "120.0.6099.71", "machine", false),
            entry("google chrome", "131.0.6778.86", "user", true),
        ]);
        assert_eq!(out.len(), 1);
        assert_eq!(out[0].version, "120.0.6099.71");
        assert_eq!(out[0].application_identifier.as_deref(), Some("machine"));
    }

    #[test]
    fn the_machine_wide_copy_wins_whichever_order_the_views_are_read_in() {
        let out = keep_one_per_name(vec![
            entry("Google Chrome", "131.0", "user", true),
            entry("Google Chrome", "120.0", "machine", false),
        ]);
        assert_eq!(out[0].application_identifier.as_deref(), Some("machine"));
    }

    #[test]
    fn a_machine_wide_copy_wins_even_when_it_is_the_newer_one() {
        // Not "the lowest of everything": which user is signed in must not move the host's version.
        let out = keep_one_per_name(vec![
            entry("Teams", "1.7.0", "machine", false),
            entry("Teams", "1.6.0", "user", true),
        ]);
        assert_eq!(out[0].version, "1.7.0");
    }

    #[test]
    fn a_per_user_only_application_keeps_the_lowest_version_seen() {
        let out = keep_one_per_name(vec![
            entry("Visual Studio Code", "1.90.0", "a", true),
            entry("Visual Studio Code", "1.9.0", "b", true),
            entry("Visual Studio Code", "1.91.2", "c", true),
        ]);
        assert_eq!(out.len(), 1);
        assert_eq!(out[0].version, "1.9.0");
        assert_eq!(out[0].application_identifier.as_deref(), Some("b"));
        assert_eq!(out[0].per_user_only, Some(true));
    }

    /// The server must not close a failure on a per-user-only row: its version is only as steady as
    /// who is signed in. Machine-wide installs are not flagged, and the flag is left off the wire.
    #[test]
    fn only_a_per_user_only_application_is_flagged_for_the_server() {
        let out = keep_one_per_name(vec![
            entry("Teams", "1.7.0", "machine", false),
            entry("Teams", "1.6.0", "user", true),
            entry("Visual Studio Code", "1.90.0", "a", true),
            entry("7-Zip", "24.0", "z", false),
        ]);
        let flag = |name: &str| out.iter().find(|a| a.name == name).unwrap().per_user_only;
        assert_eq!(flag("Teams"), None, "a machine-wide copy decides, so the row is steady");
        assert_eq!(flag("Visual Studio Code"), Some(true));
        assert_eq!(flag("7-Zip"), None);
        let json = serde_json::to_value(out.iter().find(|a| a.name == "7-Zip").unwrap()).unwrap();
        assert!(json.get("perUserOnly").is_none(), "an unflagged row sends nothing");
        let json = serde_json::to_value(out.iter().find(|a| a.name == "Visual Studio Code").unwrap()).unwrap();
        assert_eq!(json["perUserOnly"], serde_json::json!(true));
    }

    #[test]
    fn the_two_machine_wide_views_keep_the_lower_version() {
        let out = keep_one_per_name(vec![
            entry("X", "2.0", "a", false),
            entry("X", "1.0", "b", false),
        ]);
        assert_eq!(out[0].version, "1.0");
    }

    #[test]
    fn first_seen_order_is_kept_between_runs() {
        let out = keep_one_per_name(vec![
            entry("B", "1.0", "b", false),
            entry("A", "1.0", "a", false),
            entry("b", "2.0", "b2", false),
        ]);
        assert_eq!(out.iter().map(|a| a.name.as_str()).collect::<Vec<_>>(), vec!["B", "A"]);
    }

    #[test]
    fn unknown_version_loses_to_a_real_one() {
        let out = keep_one_per_name(vec![entry("X", "unknown", "a", false), entry("X", "2.0", "b", false)]);
        assert_eq!(out.len(), 1);
        assert_eq!(out[0].version, "2.0");
        let out = keep_one_per_name(vec![entry("X", "2.0", "a", false), entry("X", "unknown", "b", false)]);
        assert_eq!(out[0].version, "2.0");
    }

    use super::*;

    #[test]
    fn best_app_installer_dir_picks_the_highest_version_numerically() {
        let names = [
            "Microsoft.DesktopAppInstaller_1.9.25200.0_x64__8wekyb3d8bbwe",
            "Microsoft.DesktopAppInstaller_1.29.380.0_x64__8wekyb3d8bbwe",
            "Microsoft.DesktopAppInstaller_1.29.380.0_neutral_~_8wekyb3d8bbwe",
            "Microsoft.WindowsTerminal_1.21.0.0_x64__8wekyb3d8bbwe",
        ];
        assert_eq!(
            best_app_installer_dir(names.iter().copied(), "x64", |_| true),
            Some("Microsoft.DesktopAppInstaller_1.29.380.0_x64__8wekyb3d8bbwe")
        );
    }

    /// IP-980: a package manager that never returns must cost one inventory, not every check-in.
    #[test]
    fn a_package_manager_command_that_hangs_is_killed_and_reads_as_a_failed_scan() {
        let started = std::time::Instant::now();

        let output = run_package_manager_within("ping", &["-n", "60", "127.0.0.1"], std::time::Duration::from_secs(1));

        assert_eq!(output, None);
        assert!(started.elapsed() < std::time::Duration::from_secs(15), "took {:?}", started.elapsed());
    }

    #[test]
    fn a_package_manager_command_that_finishes_in_time_returns_its_output() {
        let output = run_package_manager_within("cmd", &["/C", "echo v1.9.25200"], std::time::Duration::from_secs(30));

        assert_eq!(output.as_deref().map(str::trim), Some("v1.9.25200"));
    }

    #[test]
    fn a_package_manager_that_is_not_installed_reads_as_none() {
        assert_eq!(run_package_manager_within("kintsugi-no-such-package-manager", &["--version"], std::time::Duration::from_secs(5)), None);
    }

    #[test]
    fn best_app_installer_dir_accepts_arm64_and_ignores_unrelated_or_malformed_names() {
        let names = [
            "Microsoft.DesktopAppInstaller_1.29.380.0_arm64__8wekyb3d8bbwe",
            "Microsoft.DesktopAppInstaller_notaversion_x64__8wekyb3d8bbwe",
            "Contoso.DesktopAppInstaller_9.9.9.9_x64__8wekyb3d8bbwe",
        ];
        assert_eq!(
            best_app_installer_dir(names.iter().copied(), "x64", |_| true),
            Some("Microsoft.DesktopAppInstaller_1.29.380.0_arm64__8wekyb3d8bbwe")
        );
        assert_eq!(best_app_installer_dir(std::iter::empty(), "x64", |_| true), None);
    }

    #[test]
    fn best_app_installer_dir_skips_a_newest_folder_without_winget_rather_than_falling_to_path() {
        let names = [
            "Microsoft.DesktopAppInstaller_1.24.25200.0_x64__8wekyb3d8bbwe",
            "Microsoft.DesktopAppInstaller_1.25.390.0_x64__8wekyb3d8bbwe",
        ];
        assert_eq!(
            best_app_installer_dir(names.iter().copied(), "x64", |name| !name.contains("1.25.390.0")),
            Some("Microsoft.DesktopAppInstaller_1.24.25200.0_x64__8wekyb3d8bbwe")
        );
        assert_eq!(best_app_installer_dir(names.iter().copied(), "x64", |_| false), None);
    }

    #[test]
    fn best_app_installer_dir_prefers_the_hosts_own_architecture_over_a_newer_foreign_one() {
        let names = [
            "Microsoft.DesktopAppInstaller_1.24.0.0_x64__8wekyb3d8bbwe",
            "Microsoft.DesktopAppInstaller_1.25.0.0_arm64__8wekyb3d8bbwe",
        ];
        assert_eq!(
            best_app_installer_dir(names.iter().copied(), "x64", |_| true),
            Some("Microsoft.DesktopAppInstaller_1.24.0.0_x64__8wekyb3d8bbwe")
        );
        assert_eq!(
            best_app_installer_dir(names.iter().copied(), "arm64", |_| true),
            Some("Microsoft.DesktopAppInstaller_1.25.0.0_arm64__8wekyb3d8bbwe")
        );
    }

    #[test]
    fn native_app_installer_arch_reads_processor_architecture() {
        assert_eq!(native_app_installer_arch(Some("ARM64")), "arm64");
        assert_eq!(native_app_installer_arch(Some("arm64")), "arm64");
        assert_eq!(native_app_installer_arch(Some("AMD64")), "x64");
        assert_eq!(native_app_installer_arch(None), "x64");
    }

    #[test]
    fn is_usable_serial_number_accepts_a_real_serial() {
        assert!(is_usable_serial_number("5CD2145XYZ"));
        assert!(is_usable_serial_number("PF3K2N9B"));
    }

    #[test]
    fn is_usable_serial_number_rejects_manufacturer_placeholders() {
        // Every one of these has been observed shipped on real hardware. Accepting any of them
        // would give two machines the same identity — and so the same certificate CN, the same
        // host record, and each other's inventory.
        for placeholder in [
            "To Be Filled By O.E.M.",
            "Fill By OEM",
            "System Serial Number",
            "Chassis Serial Number",
            "Default string",
            "None",
            "Empty",
            "OEM",
            "NA",
            "0",
            "Unknown",
        ] {
            assert!(!is_usable_serial_number(placeholder), "{placeholder} should be rejected");
        }
    }

    #[test]
    fn is_usable_serial_number_rejects_a_single_repeated_character() {
        assert!(!is_usable_serial_number("00000000"));
        assert!(!is_usable_serial_number("XXXXXXXXXXXX"));
    }

    #[test]
    fn is_usable_serial_number_rejects_something_too_short_to_be_real() {
        assert!(!is_usable_serial_number(""));
        assert!(!is_usable_serial_number("   "));
        assert!(!is_usable_serial_number("AB"));
    }

    #[test]
    fn is_usable_serial_number_ignores_surrounding_whitespace() {
        assert!(is_usable_serial_number("  5CD2145XYZ  "));
        assert!(!is_usable_serial_number("  None  "));
    }

    #[test]
    fn is_usable_serial_number_rejects_mixed_filler() {
        // Not a single repeated character, so the rule above lets these through; they are still
        // nobody's serial number. The Linux agent screens the same character set.
        assert!(!is_usable_serial_number("0-0-0-0"));
        assert!(!is_usable_serial_number("0000.0000"));
        assert!(!is_usable_serial_number("--------"));
    }

    #[test]
    fn is_usable_system_uuid_rejects_the_vendor_constants() {
        // The all-zero form is already filler; the other two are structurally plausible and shipped
        // on real (and virtual) hardware, so every host carrying one would enroll as the same host.
        for constant in [
            "00000000-0000-0000-0000-000000000000",
            "FFFFFFFF-FFFF-FFFF-FFFF-FFFFFFFFFFFF",
            "03000200-0400-0500-0006-000700080009",
        ] {
            assert!(!is_usable_system_uuid(constant), "{constant} should be rejected");
        }
    }

    #[test]
    fn is_usable_system_uuid_accepts_a_real_uuid() {
        assert!(is_usable_system_uuid("4C4C4544-0043-4410-8058-CAC04F573233"));
    }

    /// `ConvertTo-Json -Compress` output captured from a real Windows 11 host — the one whose
    /// registry `SystemSerialNumber` is absent while `Win32_BIOS.SerialNumber` carries the sticker
    /// serial, which is the case this whole chain was added for.
    const FIRMWARE_IDENTITY_SAMPLE: &str = concat!(
        r#"{"biosSerial":"5CD6106928","productSerial":"5CD6106928","baseboardSerial":"PGVQC02T4CX0AL","#,
        r#""enclosureSerial":"5CD6106928","uuid":"4C4C4544-0043-4410-8058-CAC04F573233"}"#,
        "\r\n",
    );

    #[test]
    fn the_microsoft_store_is_reported_under_its_name_with_no_identifier() {
        let app = parse_microsoft_store("VERSION=22510.1401.12.0\r\n").expect("a VERSION line is the Store");

        assert_eq!(app.name, "Microsoft Store", "a \"Microsoft Store\" software title is detected by this exact name");
        assert_eq!(app.version, "22510.1401.12.0");
        assert_eq!(app.application_identifier, None, "or is_patchable would let Kintsugi try to patch the Store");
        assert_eq!(app.package_manager, None);
    }

    #[test]
    fn an_absent_or_unreadable_microsoft_store_is_not_reported() {
        assert_eq!(parse_microsoft_store("ABSENT\r\n"), None);
        assert_eq!(parse_microsoft_store("VERSION=\r\n"), None);
        assert_eq!(parse_microsoft_store(""), None);
        assert_eq!(parse_microsoft_store("Get-AppxPackage : Access is denied.\r\n"), None);
    }

    #[test]
    fn the_microsoft_store_script_is_ascii() {
        // It reaches Windows PowerShell 5.1 through -Command, which has no byte-order mark to go by.
        assert!(MICROSOFT_STORE_SCRIPT.is_ascii());
    }

    #[test]
    fn parse_firmware_identity_reads_every_field() {
        assert_eq!(
            parse_firmware_identity(FIRMWARE_IDENTITY_SAMPLE),
            FirmwareIdentity {
                bios_serial: Some("5CD6106928".to_string()),
                product_serial: Some("5CD6106928".to_string()),
                baseboard_serial: Some("PGVQC02T4CX0AL".to_string()),
                enclosure_serial: Some("5CD6106928".to_string()),
                uuid: Some("4C4C4544-0043-4410-8058-CAC04F573233".to_string()),
            }
        );
    }

    #[test]
    fn parse_firmware_identity_reads_the_first_element_of_an_array() {
        // What an unpinned multi-instance query produces. The script pins `-First 1` so this should
        // not arise, but parsing it beats reporting no identity at all if that pinning is lost.
        let json = r#"[{"biosSerial":"5CD6106928","productSerial":null,"baseboardSerial":null,"enclosureSerial":null,"uuid":null},
                       {"biosSerial":"OTHER","productSerial":null,"baseboardSerial":null,"enclosureSerial":null,"uuid":null}]"#;

        assert_eq!(parse_firmware_identity(json).bios_serial, Some("5CD6106928".to_string()));
    }

    #[test]
    fn parse_firmware_identity_treats_null_and_blank_fields_as_absent() {
        // A vendor that left the field out gives `null`; one that wrote whitespace into it gives an
        // empty string. Neither should reach the screening as a candidate.
        let json = r#"{"biosSerial":null,"productSerial":"","baseboardSerial":"   ","enclosureSerial":null,"uuid":null}"#;

        assert_eq!(parse_firmware_identity(json), FirmwareIdentity::default());
    }

    #[test]
    fn parse_firmware_identity_returns_nothing_for_output_that_is_not_json() {
        // PowerShell writing an error to stdout, or nothing at all. Reporting no fields sends
        // `serial_number` on to the MachineGuid rather than panicking on the critical startup path.
        assert_eq!(parse_firmware_identity(""), FirmwareIdentity::default());
        assert_eq!(parse_firmware_identity("Get-CimInstance : Access denied"), FirmwareIdentity::default());
    }

    #[test]
    fn choose_serial_number_prefers_the_registry_serial() {
        let firmware = FirmwareIdentity { bios_serial: Some("5CD6106928".to_string()), ..Default::default() };
        let choice = choose_serial_number(Some("PF3K2N9B"), &firmware, Some("9d8f6b1e-0000-4a11-b2c3-5566778899aa")).unwrap();

        assert_eq!(choice.value, "PF3K2N9B");
        assert_eq!(choice.source, REGISTRY_SERIAL_SOURCE);
    }

    #[test]
    fn choose_serial_number_falls_through_a_placeholder_registry_value_to_the_bios_serial() {
        // The case this chain exists for: the registry value is absent or junk while `Win32_BIOS`
        // carries the serial printed on the chassis.
        let firmware = FirmwareIdentity { bios_serial: Some("5CD6106928".to_string()), ..Default::default() };

        for registry in [None, Some("To Be Filled By O.E.M."), Some("Default string")] {
            let choice = choose_serial_number(registry, &firmware, Some("9d8f6b1e-0000-4a11-b2c3-5566778899aa")).unwrap();
            assert_eq!(choice.value, "5CD6106928", "registry value {registry:?} should have been skipped");
            assert_eq!(choice.source, "Win32_BIOS.SerialNumber");
        }
    }

    #[test]
    fn choose_serial_number_walks_the_whole_chain_in_order() {
        let firmware = FirmwareIdentity {
            bios_serial: Some("Default string".to_string()),
            product_serial: None,
            baseboard_serial: Some("PGVQC02T4CX0AL".to_string()),
            enclosure_serial: Some("5CD6106928".to_string()),
            uuid: Some("4C4C4544-0043-4410-8058-CAC04F573233".to_string()),
        };
        let choice = choose_serial_number(None, &firmware, Some("9d8f6b1e-0000-4a11-b2c3-5566778899aa")).unwrap();

        // The baseboard serial, not the chassis one and not the UUID: a real vendor-set serial
        // outranks both, and the order between them is fixed so a host cannot change identity
        // depending on which field a later firmware update happens to fill in.
        assert_eq!(choice.value, "PGVQC02T4CX0AL");
        assert_eq!(choice.source, "Win32_BaseBoard.SerialNumber");
    }

    #[test]
    fn choose_serial_number_prefers_the_system_uuid_over_the_machine_guid() {
        // The MachineGuid identifies a Windows installation; the UUID identifies the machine (and,
        // under a hypervisor, the VM). See `machine_guid` for why that ordering matters.
        let firmware = FirmwareIdentity { uuid: Some("4C4C4544-0043-4410-8058-CAC04F573233".to_string()), ..Default::default() };
        let choice = choose_serial_number(None, &firmware, Some("9d8f6b1e-0000-4a11-b2c3-5566778899aa")).unwrap();

        assert_eq!(choice.value, "4C4C4544-0043-4410-8058-CAC04F573233");
        assert_eq!(choice.source, "Win32_ComputerSystemProduct.UUID");
    }

    #[test]
    fn choose_serial_number_falls_back_to_the_machine_guid_when_the_uuid_is_a_constant() {
        let firmware = FirmwareIdentity {
            enclosure_serial: Some("Chassis Serial Number".to_string()),
            uuid: Some("03000200-0400-0500-0006-000700080009".to_string()),
            ..Default::default()
        };
        let choice = choose_serial_number(None, &firmware, Some("9d8f6b1e-0000-4a11-b2c3-5566778899aa")).unwrap();

        assert_eq!(choice.value, "9d8f6b1e-0000-4a11-b2c3-5566778899aa");
        assert_eq!(choice.source, MACHINE_GUID_SOURCE);
    }

    #[test]
    fn choose_serial_number_refuses_to_invent_an_identity() {
        // Every source a placeholder and no MachineGuid: `serial_number` turns this into an error
        // and the agent does not enroll, rather than sharing a record with another machine.
        let firmware = FirmwareIdentity {
            bios_serial: Some("To Be Filled By O.E.M.".to_string()),
            product_serial: Some("Not Specified".to_string()),
            baseboard_serial: Some("Default string".to_string()),
            enclosure_serial: Some("0000000000".to_string()),
            uuid: Some("00000000-0000-0000-0000-000000000000".to_string()),
        };

        assert_eq!(choose_serial_number(Some("None"), &firmware, None), None);
    }

    const WINGET_LIST_SAMPLE: &str = concat!(
        "   -\r   \\\r",
        "Name                           Id                            Version      Available    Source\n",
        "-----------------------------------------------------------------------------------------------\n",
        "Mozilla Firefox                Mozilla.Firefox               153.0        154.0.1      winget\n",
        "VLC media player               VideoLAN.VLC                  3.0.21       3.0.23       winget\n",
        "7-Zip 24.09 (x64)              7zip.7zip                     24.09                     winget\n",
        "Some Local Thing               ARP\\Machine\\X64\\SomeThing      1.0.0\n",
    );

    #[test]
    fn parse_winget_list_reads_names_containing_spaces_intact() {
        let packages = parse_winget_list(WINGET_LIST_SAMPLE);

        // Splitting on whitespace — the obvious first instinct — would turn this into "Mozilla".
        assert_eq!(packages[0].name, "Mozilla Firefox");
        assert_eq!(packages[0].id, "Mozilla.Firefox");
        assert_eq!(packages[0].version, "153.0");
    }

    #[test]
    fn parse_winget_list_reports_an_available_version_only_when_there_is_one() {
        let packages = parse_winget_list(WINGET_LIST_SAMPLE);

        assert_eq!(packages[0].available.as_deref(), Some("154.0.1"));
        // 7-Zip is current, so winget prints the source name in that column instead — which must
        // not be mistaken for a version, or the backend would think an upgrade to "winget" exists.
        let seven_zip = packages.iter().find(|p| p.id == "7zip.7zip").expect("7-Zip should be listed");
        assert_eq!(seven_zip.available, None);
    }

    #[test]
    fn parse_winget_list_skips_the_banner_and_separator_rows() {
        let packages = parse_winget_list(WINGET_LIST_SAMPLE);

        assert_eq!(packages.len(), 4);
        assert!(packages.iter().all(|p| !p.name.starts_with('-')));
    }

    #[test]
    fn parse_winget_list_handles_a_row_shorter_than_the_header() {
        let packages = parse_winget_list(WINGET_LIST_SAMPLE);

        // The last row has no Available or Source column at all — a naive fixed-offset slice would
        // panic on it.
        let local = packages.last().expect("the short row should still be parsed");
        assert_eq!(local.name, "Some Local Thing");
        assert_eq!(local.version, "1.0.0");
        assert_eq!(local.available, None);
    }

    #[test]
    fn parse_winget_list_returns_nothing_for_output_with_no_header() {
        assert!(parse_winget_list("winget: command failed\n").is_empty());
        assert!(parse_winget_list("").is_empty());
    }

    /// The same vectors as `WingetScript_PacksAProductCodeTheWayWindowsInstallerStoresIt` on the server,
    /// read off a real host's `Installer\UserData` and `Classes\Installer\Products`.
    #[test]
    fn packed_product_code_matches_what_windows_installer_files_a_product_under() {
        assert_eq!(packed_product_code("{39F7F98F-3A8C-43B4-B6C3-778FB442B040}").as_deref(), Some("F89F7F93C8A34B346B3C77F84B240B04"));
        assert_eq!(packed_product_code("{6A470C74-8F7F-44AA-B3D6-F0781D4C8351}").as_deref(), Some("47C074A6F7F8AA443B6D0F87D1C43815"));
        assert_eq!(packed_product_code("{a054eca7-c4c2-405b-8cb3-253e5a4c5609}").as_deref(), Some("7ACE450A2C4CB504C83B52E3A5C46590"));
    }

    #[test]
    fn packed_product_code_refuses_anything_that_is_not_a_braced_guid() {
        assert_eq!(packed_product_code("Mozilla Firefox 154.0.1 (x64 en-US)"), None);
        assert_eq!(packed_product_code("39F7F98F-3A8C-43B4-B6C3-778FB442B040"), None);
        assert_eq!(packed_product_code("{39F7F98F3A8C43B4B6C3778FB442B040}"), None);
        assert_eq!(packed_product_code("{39F7F98F-3A8C-43B4-B6C3-778FB442B04Z}"), None);
        assert_eq!(packed_product_code("{}"), None);
    }

    #[test]
    fn installer_registration_must_corroborate_the_machine_copy_and_exact_publisher_and_version() {
        let id = "{39F7F98F-3A8C-43B4-B6C3-778FB442B040}";
        let installed = app("Example Editor", "2.1", id);
        let pubs = [ApplicationPublisher {
            name: installed.name.clone(), version: installed.version.clone(), per_user: false, publisher: "Example Inc.".into()
        }];
        let props = |code: &str| {
            assert_eq!(code, "F89F7F93C8A34B346B3C77F84B240B04");
            Some(("Example Editor 2.1".to_owned(), "2.1".to_owned(), "EXAMPLE INC.".to_owned()))
        };
        let apps = std::slice::from_ref(&installed);
        assert_eq!(corroborated_products(apps, &pubs, props), vec![id.to_owned()]);
        assert!(corroborated_products(apps, &[], |_| panic!("missing publisher")).is_empty());
        assert!(corroborated_products(apps, &pubs, |_| None).is_empty());
        for (name, version, publisher) in [
            ("Example Editor", "2.0", "Example Inc."), ("Example Reader", "2.1", "Example Inc."),
            ("Example Editor", "2.1", "Other Inc."), ("Example Editor 2.2", "2.1", "Example Inc."),
        ] {
            assert!(corroborated_products(apps, &pubs, |_| Some((name.into(), version.into(), publisher.into()))).is_empty());
        }
        let mut user = installed.clone();
        user.per_user_only = Some(true);
        let mut managed = installed.clone();
        managed.package_manager = Some(WINGET_NAME.into());
        for other in [user, managed, app("Example Editor", "2.1", "non-msi")] {
            assert!(corroborated_products(&[other, installed.clone()], &pubs, |_| panic!("not a machine MSI")).is_empty());
        }
    }

    #[test]
    fn only_a_product_registered_for_users_and_not_for_local_system_is_per_user() {
        assert!(is_installed_for_one_user_only(&["S-1-5-21-1-2-3-1001"]));
        assert!(!is_installed_for_one_user_only(&["S-1-5-18"]));
        assert!(!is_installed_for_one_user_only(&["S-1-5-18", "S-1-5-21-1-2-3-1001"]));
        // Not an MSI, or nothing readable: leave it as it was, patchable.
        assert!(!is_installed_for_one_user_only(&[]));
    }

    /// The keys a winget listing contributes, through the same `winget_rows` that `scan_winget` uses,
    /// with no per-user MSIs on the host.
    fn managed_keys_from_winget(listing: &str) -> ManagedKeys {
        winget_rows(parse_winget_list(listing), &HashSet::new()).managed_keys
    }

    /// A catalog row and an `ARP\` row, as `winget list` printed them on HTW-6WR924473K3 (IP-958).
    const WINGET_LIST_WITH_ARP_ROW: &str = concat!(
        "Name             Id                                                       Version Available Source\n",
        "--------------------------------------------------------------------------------------------------\n",
        "Mozilla Firefox  Mozilla.Firefox                                          153.0   154.0.1   winget\n",
        "PDFCreator       ARP\\Machine\\X64\\{8960FCDD-66D4-4180-A172-1AD0DD1A075A}   5.0.3\n",
    );

    #[test]
    fn an_arp_row_is_not_reported_as_a_winget_package() {
        let scan = winget_rows(parse_winget_list(WINGET_LIST_WITH_ARP_ROW), &HashSet::new());

        assert!(scan.apps.iter().all(|app| app.name != "PDFCreator"), "{:?}", scan.apps);
        assert!(scan.apps.iter().all(|app| !app.application_identifier.as_deref().is_some_and(is_arp_id)));
    }

    #[test]
    fn an_arp_row_leaves_its_registry_entry_to_the_registry_scan() {
        // Neither the subkey name winget's id ends in, nor the display name, nor the id itself:
        // any one of them would hide the entry from `scan_installed_programs` and the application
        // would vanish from the inventory instead of moving to the Windows bucket.
        let keys = managed_keys_from_winget(WINGET_LIST_WITH_ARP_ROW);

        assert!(!keys.claims("{8960FCDD-66D4-4180-A172-1AD0DD1A075A}", "PDFCreator"));
        assert!(!keys.claims(r"ARP\Machine\X64\{8960FCDD-66D4-4180-A172-1AD0DD1A075A}", "PDFCreator"));
    }

    #[test]
    fn a_catalog_row_beside_an_arp_row_is_unchanged() {
        let scan = winget_rows(parse_winget_list(WINGET_LIST_WITH_ARP_ROW), &HashSet::new());

        assert_eq!(
            scan.apps,
            vec![InstalledApp {
                name: "Mozilla Firefox".to_string(),
                version: "153.0".to_string(),
                package_manager: Some(WINGET_NAME.to_string()),
                application_identifier: Some("Mozilla.Firefox".to_string()),
                available_version: Some("154.0.1".to_string()),
                update_available: Some(true),
                per_user_only: None,
            }]
        );
        assert!(scan.managed_keys.claims("Mozilla Firefox 154.0.1 (x64 en-US)", "Mozilla Firefox"));
        assert!(scan.managed_keys.claims("Mozilla.Firefox", "Something Else"));
    }

    #[test]
    fn a_winget_row_carries_its_own_listings_verdict() {
        // HTWHPBCD5428415, 1 Dec 2026: the newest Node 24 under OpenJS.NodeJS.24 has nothing to
        // upgrade to, while another package named "Node.js" (OpenJS.NodeJS) is at 26.12.1.
        let listing = concat!(
            "Name     Id                 Version  Available Source\n",
            "-----------------------------------------------------\n",
            "Node.js  OpenJS.NodeJS.24   24.22.3            winget\n",
            "Git      Git.Git            2.50.0   2.51.0    winget\n",
        );
        let scan = winget_rows(parse_winget_list(listing), &HashSet::new());
        let verdicts: Vec<_> = scan.apps.iter().map(|app| (app.name.as_str(), app.update_available)).collect();

        assert_eq!(verdicts, vec![("Node.js", Some(false)), ("Git", Some(true))]);
    }

    /// `winget list` as SYSTEM, naming two `Scope: user` packages and one machine-wide one (IP-1176).
    const WINGET_LIST_WITH_USER_SCOPE_ROWS: &str = concat!(
        "Name         Id                        Version  Available Source\n",
        "----------------------------------------------------------------\n",
        "Logi Tune    Logitech.LogiTune         3.4.0    3.6.0     winget\n",
        "IAP Desktop  Google.IAPDesktop         2.45.1   2.47.0    winget\n",
        "Git          Git.Git                   2.50.0   2.51.0    winget\n",
    );

    fn hive_entry(name: &str, version: &str) -> (String, Option<String>) {
        (name.to_string(), Some(version.to_string()))
    }

    #[test]
    fn a_winget_row_found_only_in_a_users_hive_goes_out_per_user_only_and_without_an_id() {
        // Logi Tune only in a person's hive; IAP Desktop only in SYSTEM's own HKCU, its name carrying its version.
        let per_user = names_only_per_user(
            [hive_entry("Logi Tune", "3.4.0"), hive_entry("IAP Desktop 2.45.1", "2.45.1")],
            [hive_entry("Git", "2.50.0")],
        );
        let scan = winget_rows(parse_winget_list(WINGET_LIST_WITH_USER_SCOPE_ROWS), &per_user);

        for name in ["Logi Tune", "IAP Desktop"] {
            let app = scan.apps.iter().find(|app| app.name == name).expect("still reported as a winget row");
            assert_eq!(app.per_user_only, Some(true), "{name}");
            assert_eq!(app.application_identifier, None, "{name}: no id, so nothing is served for it");
            assert_eq!(app.update_available, None, "{name}");
            assert_eq!(app.package_manager.as_deref(), Some(WINGET_NAME), "{name}");
        }
        // Still claimed, so the person's own entry is not reported a second time by the registry scan.
        assert!(scan.managed_keys.claims("Logi Tune", "Logi Tune"));

        let git = scan.apps.iter().find(|app| app.name == "Git").unwrap();
        assert_eq!(git.per_user_only, None);
        assert_eq!(git.application_identifier.as_deref(), Some("Git.Git"));
    }

    #[test]
    fn a_winget_row_also_found_machine_wide_stays_an_ordinary_winget_row() {
        // The same names in a user hive *and* HKLM, under either spelling: the machine copy is served as before.
        let per_user = names_only_per_user(
            [hive_entry("Logi Tune", "3.4.0"), hive_entry("IAP Desktop", "2.45.1")],
            [hive_entry("Logi Tune", "3.5.0"), hive_entry("IAP Desktop 2.46.0", "2.46.0")],
        );
        assert!(per_user.is_empty(), "{per_user:?}");

        let scan = winget_rows(parse_winget_list(WINGET_LIST_WITH_USER_SCOPE_ROWS), &per_user);
        for (name, id) in [("Logi Tune", "Logitech.LogiTune"), ("IAP Desktop", "Google.IAPDesktop")] {
            let app = scan.apps.iter().find(|app| app.name == name).unwrap();
            assert_eq!(app.per_user_only, None, "{name}");
            assert_eq!(app.application_identifier.as_deref(), Some(id), "{name}");
            assert_eq!(app.update_available, Some(true), "{name}");
        }
    }

    #[test]
    fn a_per_user_registry_name_is_matched_under_both_spellings() {
        let per_user = names_only_per_user([hive_entry("IAP Desktop 2.45.1", "2.45.1"), (" ".to_string(), None)], []);

        assert_eq!(per_user, HashSet::from(["iap desktop 2.45.1".to_string(), "iap desktop".to_string()]));
    }

    #[test]
    fn a_per_user_msi_row_carries_no_verdict() {
        let per_user = HashSet::from(["mozilla firefox".to_string()]);
        let scan = winget_rows(parse_winget_list(WINGET_LIST_WITH_ARP_ROW), &per_user);

        let firefox = scan.apps.iter().find(|app| app.name == "Mozilla Firefox").expect("kept as a winget row");
        assert_eq!(firefox.update_available, None);
    }

    #[test]
    fn an_msix_row_is_still_reported_as_a_winget_package() {
        // An MSIX package has no uninstall entry for the registry scan to fall back to.
        let listing = concat!(
            "Name              Id                                                             Version\n",
            "--------------------------------------------------------------------------------------------\n",
            "Windows Terminal  MSIX\\Microsoft.WindowsTerminal_1.21.3231.0_x64__8wekyb3d8bbwe  1.21.3231.0\n",
        );
        let scan = winget_rows(parse_winget_list(listing), &HashSet::new());

        assert_eq!(scan.apps.len(), 1);
        assert_eq!(scan.apps[0].package_manager.as_deref(), Some(WINGET_NAME));
        assert!(scan.managed_keys.claims("anything", "Windows Terminal"));
    }

    #[test]
    fn provisioned_winget_row_keeps_the_independently_observed_signed_user_copy() {
        use crate::msix_inventory::Families;

        // Both scans see this exact registry key. WinGet suppresses the upgrade id
        // and the AppX scan also sees a signed installation for a user.
        let full = "Example.Runtime_1.0.0.0_x64__1111111111111";
        let per_user = HashSet::from([appx_package_name(full).unwrap()]);
        let package = WingetPackage {
            name: "Example.Runtime".into(), version: "1.0.0.0".into(),
            id: format!(r"MSIX\{full}"), available: None,
        };
        let scan = winget_rows(vec![package], &per_user);
        let apps = &scan.apps;
        assert_eq!(apps[0].per_user_only, Some(true));
        assert!(apps[0].application_identifier.is_none());
        let user = "FAMILY\tExample.Runtime_1111111111111\t1.0.0.0\n";
        for kind in ["PROVISIONED", "FAMILY_PROVISIONED"] {
            let report = Families::parse(&format!("{user}{kind}\t{full}\nDONE")).unwrap().bind(apps);
            assert_eq!(serde_json::to_value(report).unwrap(), serde_json::json!({
                "complete": true, "signedUserCopies": [], "families": [{
                    "name": "Example.Runtime", "version": "1.0.0.0", "perUser": true, "family": "Example.Runtime_1111111111111"
                }]
            }));
        }

        for observation in ["", "FAMILY\tExample.Runtime_1111111111111\t2.0.0.0\n", "FAMILY\tExample.Runtime_2222222222222\t1.0.0.0\n"] {
            let report = Families::parse(&format!("{observation}PROVISIONED\t{full}\nDONE")).unwrap().bind(apps);
            assert_eq!(serde_json::to_value(&report).unwrap()["families"], serde_json::json!([]));
            if !observation.is_empty() { assert!(!report.complete); }
        }
    }

    #[test]
    fn an_msix_package_is_named_by_what_comes_before_its_version() {
        assert_eq!(appx_package_name("MSTeams_26304.1207.5384.858_x64__8wekyb3d8bbwe").as_deref(), Some("msteams"));
        assert_eq!(appx_package_name("Claude_18.19841.1.0_x64__pzs8sxrjxfjjc").as_deref(), Some("claude"));
        assert_eq!(
            appx_package_name("Microsoft.WindowsTerminal_3001.25.3131.0_neutral_~_8wekyb3d8bbwe").as_deref(),
            Some("microsoft.windowsterminal")
        );
        assert_eq!(appx_package_name("NotAPackage"), None);
        assert_eq!(appx_package_name("_1.0_x64__abc"), None);
        assert_eq!(appx_package_name("Name_only"), None);
    }

    #[test]
    fn an_msix_package_winget_matched_to_a_catalog_id_is_reported_without_one() {
        // As SYSTEM, winget names the new Teams client by its package name and pins the catalog id on it;
        // upgrading it there fails 0x80070057 every cycle.
        let listing = concat!(
            "Name     Id               Version              Available            Source\n",
            "--------------------------------------------------------------------------\n",
            "MSTeams  Microsoft.Teams  25255.703.3978.7153  26304.1207.5384.858  winget\n",
            "Git      Git.Git          2.50.0               2.51.0               winget\n",
        );
        let per_user = HashSet::from(["msteams".to_string()]);
        let scan = winget_rows(parse_winget_list(listing), &per_user);

        let teams = scan.apps.iter().find(|app| app.name == "MSTeams").expect("kept as a winget row");
        assert_eq!(teams.application_identifier, None);
        assert_eq!(teams.per_user_only, Some(true));
        let git = scan.apps.iter().find(|app| app.name == "Git").expect("kept as a winget row");
        assert_eq!(git.application_identifier.as_deref(), Some("Git.Git"));
    }

    #[test]
    fn a_per_user_msi_known_only_by_an_arp_id_keeps_its_id_less_winget_row() {
        // The registry scan would report it machine-wide with its product code as the id, which
        // would make it patchable by a SYSTEM script that cannot touch another user's MSI.
        let per_user = HashSet::from(["pdfcreator".to_string()]);
        let scan = winget_rows(parse_winget_list(WINGET_LIST_WITH_ARP_ROW), &per_user);

        let pdf_creator = scan.apps.iter().find(|app| app.name == "PDFCreator").expect("kept as a winget row");
        assert_eq!(pdf_creator.application_identifier, None);
        assert_eq!(pdf_creator.per_user_only, Some(true));
        assert!(scan.managed_keys.claims("{8960FCDD-66D4-4180-A172-1AD0DD1A075A}", "Something Else"));
    }

    #[test]
    fn is_arp_id_matches_only_the_local_arp_prefix() {
        assert!(is_arp_id(r"ARP\Machine\X64\{8960FCDD-66D4-4180-A172-1AD0DD1A075A}"));
        assert!(is_arp_id(r"ARP\User\X64\Some Vendor App"));
        assert!(is_arp_id(r"arp\Machine\X86\Thing"));
        assert!(!is_arp_id(r"MSIX\Microsoft.WindowsTerminal_1.21.3231.0_x64__8wekyb3d8bbwe"));
        assert!(!is_arp_id("Mozilla.Firefox"));
        assert!(!is_arp_id("ARPTool.ARPTool"));
        assert!(!is_arp_id("ARP"));
    }

    #[test]
    fn the_identifier_the_registry_scan_gives_an_arp_application_is_a_safe_script_argument() {
        // What `read_uninstall_entry` reports as the id: the uninstall subkey name, the tail of
        // winget's ARP id. Asked of the agent's own rule rather than a restatement of it, so this
        // breaks if that rule ever starts refusing a subkey name.
        let arp_id = r"ARP\Machine\X64\{8960FCDD-66D4-4180-A172-1AD0DD1A075A}";
        let subkey = strip_arp_prefix(arp_id);
        assert_eq!(subkey, "{8960FCDD-66D4-4180-A172-1AD0DD1A075A}");
        assert!(crate::upgrade::reject_unsafe_script_argument("--appId", subkey).is_ok());
        // And the winget row's id is what it refused, which is the failure this card ends.
        assert!(crate::upgrade::reject_unsafe_script_argument("--appId", arp_id).is_err());
    }

    #[test]
    fn strip_arp_prefix_recovers_the_registry_subkey_name() {
        // winget gives a package it only found in the uninstall registry an id of this shape. The
        // tail is the registry subkey name itself, which is an exact join key rather than a name
        // comparison.
        assert_eq!(strip_arp_prefix(r"ARP\Machine\X64\{90160000-008C-0000-1000-0000000FF1CE}"), "{90160000-008C-0000-1000-0000000FF1CE}");
        assert_eq!(strip_arp_prefix(r"ARP\User\X64\Some Vendor App"), "Some Vendor App");
    }

    #[test]
    fn strip_arp_prefix_leaves_a_real_catalog_id_alone() {
        assert_eq!(strip_arp_prefix("Mozilla.Firefox"), "Mozilla.Firefox");
        assert_eq!(strip_arp_prefix("7zip.7zip"), "7zip.7zip");
    }

    #[test]
    fn a_winget_managed_application_is_claimed_by_its_registry_display_name() {
        // THE regression this join exists for. winget knows the package as "Mozilla.Firefox"; the
        // registry knows the same install as a subkey called "Mozilla Firefox 154.0.1 (x64 en-US)".
        // Matching identifier-to-identifier — which is what the macOS cask join does, because there
        // both sides *are* the same namespace — never matches here, so the application would be
        // reported twice: once winget-managed with a signed script, and once standalone with a
        // competing AI-researched one.
        let keys = managed_keys_from_winget(WINGET_LIST_SAMPLE);

        assert!(keys.claims(r"Mozilla Firefox 154.0.1 (x64 en-US)", "Mozilla Firefox"));
    }

    #[test]
    fn an_application_winget_only_knows_from_arp_is_not_claimed() {
        let keys = managed_keys_from_winget(WINGET_LIST_SAMPLE);

        // The last row's id is ARP-derived, so the registry scan reports it instead (IP-958).
        assert!(!keys.claims(r"SomeThing", "Some Local Thing"));
    }

    #[test]
    fn the_join_is_case_insensitive() {
        // winget and the registry routinely disagree on casing for the same application, and a
        // case-sensitive miss is silent — it produces a duplicate, not an error.
        let keys = managed_keys_from_winget(WINGET_LIST_SAMPLE);

        assert!(keys.claims("vlc media player", "VLC MEDIA PLAYER"));
    }

    #[test]
    fn an_unmanaged_application_is_not_claimed() {
        // The other half of the property: the join must not be so loose that it swallows genuinely
        // unmanaged applications, which would drop them from the inventory entirely.
        let keys = managed_keys_from_winget(WINGET_LIST_SAMPLE);

        assert!(!keys.claims("{11111111-2222-3333-4444-555555555555}", "Some Unrelated Application"));
    }

    #[test]
    fn a_chocolatey_managed_application_is_claimed_by_its_package_id() {
        let mut keys = ManagedKeys::default();
        for (id, _) in parse_choco_list("firefox|154.0.1\n") {
            keys.insert(&id);
        }

        assert!(keys.claims("firefox", "firefox"));
        // The documented residual: Chocolatey exposes only its package id, so an entry the
        // underlying installer registered under the vendor's own name isn't recognized. See
        // scan_chocolatey.
        assert!(!keys.claims(r"Mozilla Firefox 154.0.1 (x64 en-US)", "Mozilla Firefox"));
    }

    #[test]
    fn managed_keys_ignores_blank_keys() {
        // A listing row with an empty column must not contribute a key that matches every registry
        // entry with an empty display name.
        let mut keys = ManagedKeys::default();
        keys.insert("");
        keys.insert("   ");

        assert_eq!(keys.len(), 0);
        assert!(!keys.claims("", ""));
    }

    #[test]
    fn parse_choco_list_reads_id_and_version() {
        let parsed = parse_choco_list("firefox|154.0.1\r\n7zip|24.9.0\r\n");

        assert_eq!(parsed, vec![("firefox".to_string(), "154.0.1".to_string()), ("7zip".to_string(), "24.9.0".to_string())]);
    }

    #[test]
    fn parse_choco_list_ignores_lines_that_are_not_id_version_pairs() {
        let parsed = parse_choco_list("Chocolatey v2.7.4\nfirefox|154.0.1\n\n");

        assert_eq!(parsed, vec![("firefox".to_string(), "154.0.1".to_string())]);
    }

    #[test]
    fn parse_choco_outdated_takes_the_available_version_not_the_installed_one() {
        // The columns are id|current|available|pinned — reading the wrong one would report every
        // outdated package as already current.
        let parsed = parse_choco_outdated("firefox|153.0|154.0.1|false\n");

        assert_eq!(parsed.get("firefox"), Some(&"154.0.1".to_string()));
    }

    #[test]
    fn display_name_without_version_strips_the_version_an_installer_baked_into_its_name() {
        // The case this exists for: LibreOffice's own DisplayName carries its version, so every
        // release used to arrive as a new application with an unsigned upgrade path.
        assert_eq!(display_name_without_version("LibreOffice 26.8.0.3", Some("26.8.0.3")), "LibreOffice");
        assert_eq!(display_name_without_version("Foo v1.2.3", Some("1.2.3")), "Foo");
    }

    #[test]
    fn display_name_without_version_takes_the_separator_the_version_was_glued_on_with() {
        assert_eq!(
            display_name_without_version("Microsoft Visual C++ 2015-2022 Redistributable (x64) - 14.38.33130", Some("14.38.33130")),
            "Microsoft Visual C++ 2015-2022 Redistributable (x64)"
        );
        // A hit in the middle of the name must not leave the double space behind either.
        assert_eq!(display_name_without_version("7-Zip 24.09 (x64)", Some("24.9")), "7-Zip (x64)");
    }

    #[test]
    fn display_name_without_version_takes_a_lone_separator_with_the_version() {
        // Left behind, the dash reads as part of the name rather than as the join it was.
        assert_eq!(display_name_without_version("Microsoft .NET Runtime - 8.0.11 (x64)", Some("8.0.11")), "Microsoft .NET Runtime (x64)");
    }

    #[test]
    fn display_name_without_version_matches_a_version_truncated_to_whole_components() {
        // Plenty of installers name themselves after the release and record a build number.
        assert_eq!(display_name_without_version("Foo 1.2", Some("1.2.3.4")), "Foo");
    }

    #[test]
    fn display_name_without_version_keeps_a_number_that_is_part_of_the_product_name() {
        // `8` is a component of the DisplayVersion but not the version, and dropping it would
        // report a different application. The two-component floor is what keeps it.
        assert_eq!(display_name_without_version("Java 8 Update 411", Some("8.0.4110.9")), "Java 8 Update 411");
        assert_eq!(display_name_without_version("Microsoft Office 365", Some("16.0.17328.20550")), "Microsoft Office 365");
        // 2015-2022 names a product line, not a version.
        assert_eq!(
            display_name_without_version("Microsoft Visual C++ 2015-2022 Redistributable (x64)", Some("14.38.33130")),
            "Microsoft Visual C++ 2015-2022 Redistributable (x64)"
        );
    }

    #[test]
    fn display_name_without_version_keeps_a_version_that_is_not_this_entrys_own() {
        // Python 3.11 and 3.12 install side by side and are genuinely different applications, so
        // the name is only stripped by a version the entry itself declares — and `3.12.4` is not
        // a component-wise prefix of `3.12.4150.0`.
        assert_eq!(display_name_without_version("Python 3.12.4 (64-bit)", Some("3.12.4150.0")), "Python 3.12.4 (64-bit)");
    }

    #[test]
    fn display_name_without_version_leaves_a_name_alone_without_a_usable_anchor() {
        // No DisplayVersion at all, and the ones a vendor writes prose into: nothing here is
        // specific enough to remove a word by.
        assert_eq!(display_name_without_version("LibreOffice 26.8.0.3", None), "LibreOffice 26.8.0.3");
        assert_eq!(display_name_without_version("LibreOffice 26.8.0.3", Some("unknown")), "LibreOffice 26.8.0.3");
        assert_eq!(display_name_without_version("Some Tool 1", Some("1")), "Some Tool 1");
    }

    #[test]
    fn display_name_without_version_never_reports_an_empty_name() {
        // An entry whose whole DisplayName is its version still has to be called something.
        assert_eq!(display_name_without_version("1.2.3", Some("1.2.3")), "1.2.3");
    }

    #[test]
    fn an_office_2010_suite_is_reported_though_windows_hides_it() {
        // A fleet PC on 1 Dec 2026: Windows Update kept offering KB2883019 for this product, invisible to Kintsugi.
        assert!(is_office_2010_suite("{90140000-0012-0000-0000-0000000FF1CE}", "Microsoft Office Standard 2010"));
        assert!(is_office_2010_suite("{90140000-0011-0000-1000-0000000FF1CE}", "Microsoft Office Professional Plus 2010"));
        assert!(is_office_2010_suite("{90140000-001c-0000-0000-0000000ff1ce}", "Microsoft Access Runtime 2010"));
        // A language pack, proofing tools or shared MUI is not the suite.
        assert!(!is_office_2010_suite("{90140000-0012-0409-0000-0000000FF1CE}", "Microsoft Office Standard 2010"));
        assert!(!is_office_2010_suite("{90140000-001F-0C09-0000-0000000FF1CE}", "Microsoft Office Proofing Tools 2010"));
        // Another Office version, or something else's hidden component.
        assert!(!is_office_2010_suite("{90160000-0012-0000-0000-0000000FF1CE}", "Microsoft Office Standard 2016"));
        assert!(!is_office_2010_suite("{90150000-0012-0000-0000-0000000FF1CE}", "Microsoft Office Standard 2013"));
        assert!(!is_office_2010_suite("{9A25302D-30C0-39D9-BD6F-21E6EC160475}", "Microsoft Visual C++ 2010 x86 Redistributable"));
        assert!(!is_office_2010_suite("Office14.STANDARD", "Microsoft Office Standard 2010"));
        assert!(!is_office_2010_suite("{90140000-0012-0000-0000-0000000FF1CE}", "Microsoft Office Standard"));
    }

    fn uninstall_entry(reported_name: &str, version: &str) -> UninstallEntry {
        UninstallEntry {
            app: InstalledApp {
                name: display_name_without_version(reported_name, Some(version)),
                version: version.to_string(),
                package_manager: None,
                application_identifier: Some(reported_name.to_string()),
                available_version: None,
                update_available: None,
                per_user_only: None,
            },
            reported_name: reported_name.to_string(),
            per_user: false,
            publisher: None,
        }
    }

    #[test]
    fn resolve_colliding_names_undoes_a_strip_that_merged_two_applications() {
        // Two .NET majors install side by side and are distinguished only by the version in their
        // names, so stripping it would key one upgrade_paths row — one researched, signed script —
        // for both. Both go back to the names the installers wrote.
        let resolved = resolve_colliding_names(vec![
            uninstall_entry("Microsoft .NET Runtime - 8.0.11 (x64)", "8.0.11"),
            uninstall_entry("Microsoft .NET Runtime - 9.0.0 (x64)", "9.0.0"),
            uninstall_entry("LibreOffice 26.8.0.3", "26.8.0.3"),
        ]);

        let names: Vec<&str> = resolved.iter().map(|app| app.name.as_str()).collect();
        assert_eq!(
            names,
            vec!["Microsoft .NET Runtime - 8.0.11 (x64)", "Microsoft .NET Runtime - 9.0.0 (x64)", "LibreOffice"]
        );
    }

    #[test]
    fn resolve_colliding_names_keeps_the_strip_for_one_application_seen_through_two_registry_views() {
        // The same DisplayName twice is HKLM's 64-bit and 32-bit views of one install, not two
        // applications — reverting those would revert nearly every application on the host.
        let resolved = resolve_colliding_names(vec![
            uninstall_entry("LibreOffice 26.8.0.3", "26.8.0.3"),
            uninstall_entry("LibreOffice 26.8.0.3", "26.8.0.3"),
        ]);

        assert_eq!(resolved.iter().map(|app| app.name.as_str()).collect::<Vec<_>>(), vec!["LibreOffice", "LibreOffice"]);
    }

    #[test]
    fn parse_choco_outdated_ignores_a_malformed_line() {
        let parsed = parse_choco_outdated("Chocolatey v2.7.4\nfirefox|153.0|154.0.1|false\nbroken|only-two\n");

        assert_eq!(parsed.len(), 1);
        assert!(parsed.contains_key("firefox"));
    }

    /// IP-1166: the four CIM reads are recon Falcon blocks on SYSTEM PowerShell's command line, so
    /// `read_firmware_identity` runs the pass from `firmware-identity.ps1`, with a budget it never had before.
    #[test]
    fn the_firmware_identity_pass_runs_from_its_own_file_never_inline() {
        crate::os_update::assert_runs_from_its_own_file(
            &crate::config::firmware_identity_script_path(),
            "firmware-identity.ps1",
            FIRMWARE_IDENTITY_SCRIPT,
        );
        let source = include_str!("system_info.rs").replace("\r\n", "\n");
        let body = crate::os_update::function_body(&source, "\nfn read_firmware_identity() -> FirmwareIdentity {");
        assert!(
            body.contains("run_powershell_file_within(&crate::config::firmware_identity_script_path(), FIRMWARE_IDENTITY_SCRIPT, FIRMWARE_IDENTITY_BUDGET)"),
            "{body}"
        );
        assert!(!body.contains("run_powershell_within(") && !body.contains("run_powershell("), "{body}");
        assert_eq!(FIRMWARE_IDENTITY_BUDGET, std::time::Duration::from_secs(120));
    }

}
