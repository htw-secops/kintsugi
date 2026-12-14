use std::collections::{HashMap, HashSet};
use std::fs;
use std::net::UdpSocket;
use std::path::{Path, PathBuf};
use std::process::Command;

use anyhow::{Context, Result};
use serde::Serialize;

#[derive(Debug, Clone, PartialEq, Eq, Hash, Serialize)]
pub struct InstalledApp {
    pub name: String,
    pub version: String,
    /// Name of another reported app that manages this one (e.g. "Flatpak"
    /// for a Flatpak application). Must match that app's own `name` exactly.
    #[serde(rename = "packageManager", skip_serializing_if = "Option::is_none")]
    pub package_manager: Option<String>,
    /// The manager's own identifier for this application — a Flatpak application ID
    /// ("org.mozilla.firefox") or a snap name ("firefox"). Always populated here, unlike the
    /// macOS agent's Homebrew entries which leave it unset: the server hands this straight back
    /// to the upgrade script as `--appId` (see the *UpgradeScript builders), and `upgrade`'s own
    /// `is_patchable` refuses to run a `Script` row that has none.
    #[serde(rename = "applicationIdentifier", skip_serializing_if = "Option::is_none")]
    pub application_identifier: Option<String>,
    /// The latest version available, when known independently of any upgrade research — read
    /// straight from the manager's own catalog. Lets the backend tell whether an update is
    /// available without having to research it separately (see
    /// `RegisterApplicationsCommandHandler.UpsertPackageManagerUpgradePathsAsync`).
    #[serde(rename = "availableVersion", skip_serializing_if = "Option::is_none")]
    pub available_version: Option<String>,
    /// The manager's own verdict on whether this installation has an update pending —
    /// `Some(true)` when `flatpak remote-ls --updates` / `snap refresh --list` names it,
    /// `Some(false)` when that listing ran and did not, `None` when the listing failed and the
    /// verdict is unknown. Carried separately from `available_version` because the verdict is
    /// the reliable half and the version is the optional one: Flatpak knows an update is pending
    /// from the remote's commit alone and prints a version only when the host's appstream cache
    /// happens to hold one, and both managers ship rebuilds under an unchanged version string.
    /// A server comparing version strings would call every one of those "current"; the server
    /// (`UpgradePathRepository.ComputeUpdateAvailable`) takes this verdict over its comparison
    /// whenever it is present.
    #[serde(rename = "updateAvailable", skip_serializing_if = "Option::is_none")]
    pub update_available: Option<bool>,
}

/// Returns the machine's local hostname (e.g. "web-01.example.com").
pub fn hostname() -> Result<String> {
    gethostname::gethostname()
        .into_string()
        .map_err(|raw| anyhow::anyhow!("hostname is not valid UTF-8: {raw:?}"))
}

/// Values firmware vendors ship in the DMI serial field instead of a real serial number. Exactly
/// the problem the Windows agent documents at length for `Win32_BIOS.SerialNumber`, and for the
/// same reason: both read the same SMBIOS structure, so both inherit whatever the board vendor
/// left in it. The serial *is* this host's identity — it becomes the certificate CN, which
/// `[RequireAgentIdentity]` compares against every request body — so two hosts sharing one would
/// share a host record, a certificate, and each other's data.
///
/// Virtual machines make this worse on Linux than it is on Macs: a bare `qemu-system-x86_64` with
/// no `-smbios` argument reports "Not Specified" for every guest on the host.
const PLACEHOLDER_SERIALS: &[&str] = &[
    "",
    "0",
    "1",
    "123456789",
    "to be filled by o.e.m.",
    "to be filled by o.e.m",
    "system serial number",
    "default string",
    "not specified",
    "not applicable",
    "none",
    "n/a",
    "na",
    "unknown",
    "invalid",
    "chassis serial number",
    "empty",
    "oem",
    "xxxxxxx",
    "0123456789",
    "00000000",
    "fill by oem",
];

/// Where the kernel exposes the SMBIOS/DMI system serial. Mode 0400 root-only, which is fine:
/// every caller of [`serial_number`] runs as root (see `queue` for why the per-user half of this
/// agent never needs the serial at all).
const DMI_SERIAL_PATH: &str = "/sys/class/dmi/id/product_serial";

/// systemd's per-installation identifier, and the fallback when DMI carries a placeholder. Stable
/// across reboots, regenerated when an image is cloned properly (`systemd-firstboot`), and present
/// on every systemd host — which this agent already requires, since its whole service layer is
/// systemd units. `/var/lib/dbus/machine-id` is checked too because a handful of distributions
/// still make `/etc/machine-id` the symlink rather than the file.
const MACHINE_ID_PATHS: &[&str] = &["/etc/machine-id", "/var/lib/dbus/machine-id"];

/// Returns this host's stable hardware identity: the SMBIOS system serial where the vendor
/// actually set one, and systemd's machine ID where it didn't.
///
/// Refuses to invent a value rather than falling back to something non-unique — see
/// [`PLACEHOLDER_SERIALS`] for what that would cost. macOS has no equivalent failure mode (its
/// serial is always present and always real), which is why only this agent and the Windows one
/// screen for it.
pub fn serial_number() -> Result<String> {
    if let Some(serial) = read_dmi_serial(Path::new(DMI_SERIAL_PATH)) {
        return Ok(serial);
    }

    crate::logging::warn(&format!(
        "{DMI_SERIAL_PATH} holds no usable serial number (a placeholder, empty, or unreadable) — falling back to the machine ID"
    ));

    for path in MACHINE_ID_PATHS {
        if let Some(machine_id) = read_machine_id(Path::new(path)) {
            crate::logging::info(&format!("using the machine ID from {path} as this host's serial number"));
            return Ok(machine_id);
        }
    }

    anyhow::bail!(
        "could not determine a unique identity for this host: {DMI_SERIAL_PATH} holds no real serial number and no machine ID \
         was readable at {}. Refusing to enroll rather than sharing an identity with another host — set a real serial in the \
         firmware/hypervisor, or run `systemd-machine-id-setup`.",
        MACHINE_ID_PATHS.join(" or ")
    )
}

/// The file-reading half of [`serial_number`]'s DMI check, split out so the placeholder screening
/// can be exercised directly. Returns `None` for anything that isn't a real, usable serial.
fn read_dmi_serial(path: &Path) -> Option<String> {
    let raw = fs::read_to_string(path).ok()?;
    usable_serial(&raw)
}

/// Screens one candidate serial. Deliberately strict: anything that survives becomes a
/// certificate CN, so it's better to fall through to the machine ID than to accept a value shared
/// with every other host from the same vendor.
fn usable_serial(raw: &str) -> Option<String> {
    let trimmed = raw.trim();
    if trimmed.is_empty() {
        return None;
    }

    let normalized = trimmed.to_lowercase();
    if PLACEHOLDER_SERIALS.contains(&normalized.as_str()) {
        return None;
    }

    // Catches the whole family of "0000...", "XXXX...", "....." fillers without needing every
    // length of each of them listed above.
    if trimmed.chars().all(|c| c == '0' || c == 'x' || c == 'X' || c == '.' || c == '-' || c == ' ') {
        return None;
    }

    Some(trimmed.to_string())
}

fn read_machine_id(path: &Path) -> Option<String> {
    let raw = fs::read_to_string(path).ok()?;
    let trimmed = raw.trim();
    // A machine ID is exactly 32 lowercase hex characters. An "uninitialized" one is empty, and
    // some container runtimes leave it as literal "uninitialized\n".
    (trimmed.len() == 32 && trimmed.chars().all(|c| c.is_ascii_hexdigit())).then(|| trimmed.to_string())
}

/// The maximum number of operating-system packages one inventory report will carry.
///
/// Deliberately below the server's own ceiling (`RegisterApplicationsCommandValidator.MaxPackages`,
/// 10000), and the asymmetry is the point: the package list travels in the same request as the
/// application inventory, so a report rejected for being one package over the line would take
/// this host's applications down with it and leave the Applications screen quietly wrong. A large
/// Debian desktop is around 2000 source packages, so nothing real comes near either figure — but
/// if one ever does, truncating here and saying so beats losing the whole report. Raise the
/// server's figure before raising this one, never after.
pub const MAX_REPORTED_PACKAGES: usize = 5000;

/// One operating-system package, as reported to the server for vulnerability assessment.
///
/// Mirrors `PackageEntry` in
/// Kintsugi.Application/Applications/Commands/RegisterApplications/RegisterApplicationsCommand.cs.
#[derive(Debug, Clone, PartialEq, Eq, Serialize)]
pub struct OsPackage {
    pub name: String,
    pub version: String,
    pub source: String,
    /// Whether `os_update::check()`'s pending-update listing named one of this *source* package's
    /// binaries. `None` when the check found no per-package listing to consult at all (pacman,
    /// apk, an unrecognized distribution, or a failed check) — the same "no answer" `None` the
    /// server already knows from `InstalledApplication.UpdateAvailable`, and which
    /// `GetHostsQueryHandler` falls back to the host's own `OperatingSystemUpdateAvailable` for.
    #[serde(rename = "updateAvailable", skip_serializing_if = "Option::is_none")]
    pub update_available: Option<bool>,
}

/// Every operating-system package installed on this host, named by **source** package.
///
/// # Why source packages, and not the binary ones `dpkg -l` shows
///
/// Distributions track CVEs against source packages, and so does the vulnerability database the
/// server asks. Verified against the live OSV API: on Ubuntu 22.04 the binary package `libssl3`
/// answers **0** vulnerabilities while its source package `openssl` answers **48**, and `libc6`
/// answers 0 where `glibc` answers 38. Reporting binary names would silently under-report
/// almost everything — which is worse than reporting nothing, because the screen would look
/// clean. So dpkg is asked for `${source:Package}`/`${source:Version}` and rpm's source name is
/// taken from `%{SOURCERPM}`.
///
/// The version matters as much as the name. A distribution's packaging revision is what carries a
/// backported security fix, and it is the whole reason this path exists rather than reusing the
/// CPE matching the server does for applications: `3.0.2-0ubuntu1.15` and `3.0.2-0ubuntu1.19` are
/// the same upstream 3.0.2 and answer 48 and 36 vulnerabilities respectively.
///
/// Best-effort. A host with neither dpkg nor rpm reports nothing, which is a valid inventory
/// rather than a failure — the server treats an empty list as "this host has no packages" and a
/// missing one as "this agent does not report them".
/// `pending_binaries` is `os_update::OsUpdateStatus::pending_package_names` — the upgradable
/// *binary* package names this host's manager just listed, before they are resolved to the source
/// packages below. `None` means the check found no per-package listing to consult at all; `Some`
/// (possibly empty) means it did, so every package gets a `Some(true)`/`Some(false)` verdict.
pub fn scan_os_packages(pending_binaries: Option<&[String]>) -> Vec<OsPackage> {
    let pending: Option<HashSet<&str>> = pending_binaries.map(|names| names.iter().map(String::as_str).collect());
    let pending = pending.as_ref();

    let mut packages: Vec<OsPackage> = scan_dpkg_packages(pending);
    if packages.is_empty() {
        packages = scan_rpm_packages(pending);
    }

    // Several binary packages routinely share one source package, so `openssl` and `libssl3`
    // arrive as two entries that must fold into one — and the fold has to combine
    // `update_available` (via `merge_update_available`) rather than keep whichever binary was
    // scanned first, or a pending `libssl3` could be silently dropped in favor of an
    // already-current `openssl-libs` reported for the same source and version.
    let mut index_by_key: HashMap<(String, String), usize> = HashMap::new();
    let mut merged: Vec<OsPackage> = Vec::new();
    for package in packages.drain(..) {
        let key = (package.name.clone(), package.version.clone());
        match index_by_key.get(&key) {
            Some(&index) => {
                merged[index].update_available = merge_update_available(merged[index].update_available, package.update_available);
            }
            None => {
                index_by_key.insert(key, merged.len());
                merged.push(package);
            }
        }
    }
    let mut packages = merged;

    if packages.len() > MAX_REPORTED_PACKAGES {
        crate::logging::warn(&format!(
            "this host has {} source packages; reporting the first {MAX_REPORTED_PACKAGES} so the inventory report is not rejected",
            packages.len()
        ));
        packages.truncate(MAX_REPORTED_PACKAGES);
    }

    packages
}

/// `Some(true)` if either side says an update is pending, `Some(false)` only when both sides
/// agree none is, `None` only when neither has an answer — the "any pending binary" rule stated
/// where `update_available` is folded across a source package's binaries.
fn merge_update_available(a: Option<bool>, b: Option<bool>) -> Option<bool> {
    match (a, b) {
        (Some(true), _) | (_, Some(true)) => Some(true),
        (Some(false), _) | (_, Some(false)) => Some(false),
        (None, None) => None,
    }
}

fn scan_dpkg_packages(pending: Option<&HashSet<&str>>) -> Vec<OsPackage> {
    // `${db:Status-Status}` is checked because `dpkg-query -W` also lists packages in the `rc`
    // state — removed, configuration files still present. Those are not installed software and
    // reporting vulnerabilities for them would be reporting them for something that is not on
    // the machine. `${Package}` (the *binary* name) is the extra field this scan didn't used to
    // need — it is how a pending `libssl3` gets attributed to its source package `openssl`.
    let output = match Command::new("dpkg-query")
        .args(["-W", "-f=${db:Status-Status}\t${source:Package}\t${source:Version}\t${Package}\n"])
        .output()
    {
        Ok(output) if output.status.success() => output,
        Ok(_) => return Vec::new(),
        Err(_) => return Vec::new(),
    };

    parse_dpkg_packages(&String::from_utf8_lossy(&output.stdout), pending)
}

/// The pure half of [`scan_dpkg_packages`].
pub(crate) fn parse_dpkg_packages(listing: &str, pending: Option<&HashSet<&str>>) -> Vec<OsPackage> {
    listing
        .lines()
        .filter_map(|line| {
            let mut fields = line.split('\t');
            let status = fields.next()?.trim();
            let name = fields.next()?.trim();
            let version = fields.next()?.trim();
            // Falls back to the source name when the fourth field is absent (a listing captured
            // before this field existed), rather than treating the whole line as malformed.
            let binary_name = fields.next().map(str::trim).unwrap_or(name);

            if status != "installed" || name.is_empty() || version.is_empty() {
                return None;
            }

            Some(OsPackage {
                name: name.to_string(),
                version: version.to_string(),
                source: "dpkg".to_string(),
                update_available: pending.map(|set| set.contains(binary_name)),
            })
        })
        .collect()
}

fn scan_rpm_packages(pending: Option<&HashSet<&str>>) -> Vec<OsPackage> {
    let output = match Command::new("rpm")
        .args(["-qa", "--qf", "%{SOURCERPM}\t%{NAME}\t%{VERSION}-%{RELEASE}\n"])
        .output()
    {
        Ok(output) if output.status.success() => output,
        Ok(_) => return Vec::new(),
        Err(_) => return Vec::new(),
    };

    parse_rpm_packages(&String::from_utf8_lossy(&output.stdout), pending)
}

/// The pure half of [`scan_rpm_packages`].
///
/// rpm has no field that gives the source package's *name* directly — `%{SOURCERPM}` is a whole
/// filename, `openssl-3.0.7-27.el9.src.rpm`, from which the name is everything before the
/// version. Split from the right, because a name legitimately contains hyphens
/// (`python3-libs-3.9.18-1.el9.src.rpm` has source name `python3`... and `xorg-x11-server` has
/// two). The version-release pair is shared between a source rpm and the binaries built from it,
/// so `%{VERSION}-%{RELEASE}` is already the right version to report. `%{NAME}` — the binary this
/// line is actually about — is already parsed for the source-rpm-less fallback below, and is
/// reused as-is to resolve `update_available`.
pub(crate) fn parse_rpm_packages(listing: &str, pending: Option<&HashSet<&str>>) -> Vec<OsPackage> {
    listing
        .lines()
        .filter_map(|line| {
            let mut fields = line.split('\t');
            let source_rpm = fields.next()?.trim();
            let binary_name = fields.next()?.trim();
            let version = fields.next()?.trim();

            if version.is_empty() {
                return None;
            }

            // A package built from no source rpm — `gpg-pubkey`, which rpm carries as a pseudo
            // package — falls back to its own name rather than being dropped, since it is still
            // something installed.
            let name = source_package_name(source_rpm).unwrap_or(binary_name);
            if name.is_empty() {
                return None;
            }

            Some(OsPackage {
                name: name.to_string(),
                version: version.to_string(),
                source: "rpm".to_string(),
                update_available: pending.map(|set| set.contains(binary_name)),
            })
        })
        .collect()
}

/// `openssl-3.0.7-27.el9.src.rpm` -> `openssl`. Two hyphen-separated fields are stripped from the
/// right (release, then version), which is rpm's own filename grammar and the only way to do this
/// that survives a name containing hyphens.
fn source_package_name(source_rpm: &str) -> Option<&str> {
    let stem = source_rpm.strip_suffix(".src.rpm")?;
    let without_release = stem.rsplit_once('-')?.0;
    let (name, _version) = without_release.rsplit_once('-')?;
    (!name.is_empty()).then_some(name)
}

/// Returns a human-readable OS name and version, e.g. "Ubuntu 24.04.1 LTS (Linux)".
///
/// The "(Linux)" suffix is not decoration and must not be dropped: `PlatformBucket.From` on the
/// server buckets a host by substring-matching this string, and its Linux arm looks for "linux",
/// "ubuntu", "debian", "centos" or "fedora". A perfectly ordinary `PRETTY_NAME` like
/// "openSUSE Leap 15.6" or "Alpine v3.20" matches none of them and would fall through to the
/// `generic` bucket — which is the shared-bucket hazard the `SplitPackageManagerPlatformBucket`
/// migration exists to have killed. Guaranteeing the word here fixes it for every distribution at
/// once, including ones nobody has thought of yet, rather than growing that substring list
/// forever.
pub fn operating_system() -> Result<String> {
    let pretty_name = read_os_release_pretty_name(Path::new("/etc/os-release"))
        .or_else(|| read_os_release_pretty_name(Path::new("/usr/lib/os-release")))
        .context("could not read PRETTY_NAME from /etc/os-release or /usr/lib/os-release")?;

    Ok(ensure_mentions_linux(&pretty_name))
}

fn read_os_release_pretty_name(path: &Path) -> Option<String> {
    parse_os_release_key(&fs::read_to_string(path).ok()?, "PRETTY_NAME")
}

/// The distribution's own machine-readable identity — os-release's `ID` and `VERSION_ID`, e.g.
/// `("ubuntu", "24.04")`. Either half is `None` when the file does not carry it; a rolling
/// release like Arch has an `ID` and no `VERSION_ID` at all.
///
/// Reported to the server as `operatingSystemId` / `operatingSystemVersionId`, alongside — not
/// instead of — the `PRETTY_NAME` [`operating_system`] returns. The two answer different
/// questions and neither substitutes for the other: `PRETTY_NAME` is prose for a human and is
/// what `PlatformBucket.From` buckets on, while these are the stable tokens the server's
/// vulnerability assessment hangs a CPE mapping off (see `OperatingSystemSubject`). Parsing them
/// back out of the prose is not an option — "Ubuntu 24.04.1 LTS", "openSUSE Leap 15.6" and
/// "Alpine v3.20" share no grammar, and the point release in the first is not a version NVD
/// indexes by.
pub fn os_release_identity() -> (Option<String>, Option<String>) {
    for path in ["/etc/os-release", "/usr/lib/os-release"] {
        let Ok(contents) = fs::read_to_string(Path::new(path)) else {
            continue;
        };

        let id = parse_os_release_key(&contents, "ID");
        let version_id = parse_os_release_key(&contents, "VERSION_ID");

        // The first file that exists wins outright, even if it names only one of the two:
        // /etc/os-release shadows /usr/lib/os-release rather than being merged with it, and
        // taking VERSION_ID from the second while ID came from the first could pair a
        // distribution with another's version.
        if id.is_some() || version_id.is_some() {
            return (id.map(|v| v.to_lowercase()), version_id);
        }
    }

    (None, None)
}

/// Pulls one key out of an os-release file. The format is shell-ish: `KEY=value`, with the value
/// optionally quoted, one per line, comments allowed.
pub(crate) fn parse_os_release_key(contents: &str, key: &str) -> Option<String> {
    let prefix = format!("{key}=");
    contents.lines().find_map(|line| {
        let value = line.trim().strip_prefix(&prefix)?;
        let unquoted = value.trim().trim_matches('"').trim_matches('\'').trim();
        (!unquoted.is_empty()).then(|| unquoted.to_string())
    })
}

/// Appends "(Linux)" unless the name already says it — see [`operating_system`] for why this
/// matters. "Debian GNU/Linux 12" and "Arch Linux" are left exactly as they are.
fn ensure_mentions_linux(pretty_name: &str) -> String {
    if pretty_name.to_lowercase().contains("linux") {
        pretty_name.to_string()
    } else {
        format!("{pretty_name} (Linux)")
    }
}

/// When the host last booted, RFC 3339 UTC, for `RegisterHostRequest.lastBootUtc` (IP-1131): `btime` in `/proc/stat`,
/// the kernel's own boot time in epoch seconds. `None` when it cannot be read, so the field is omitted.
pub fn last_boot_utc() -> Option<String> {
    crate::server_patch::rfc3339(last_boot_epoch()?)
}

/// [`last_boot_utc`] in epoch seconds, which the server run's restart guard compares with the restart it ordered.
pub fn last_boot_epoch() -> Option<i64> {
    boot_epoch_from_proc_stat(&std::fs::read_to_string("/proc/stat").ok()?)
}

/// The `btime` line of `/proc/stat`. A missing, non-numeric or zero value is `None`.
fn boot_epoch_from_proc_stat(text: &str) -> Option<i64> {
    text.lines()
        .find_map(|line| line.strip_prefix("btime "))
        .and_then(|value| value.trim().parse::<i64>().ok())
        .filter(|epoch| *epoch > 0)
}

/// Whether this host is a server (IP-1128): it is a desktop only when the default systemd target is `graphical.target`
/// **and** a display manager is installed and enabled (`display-manager.service` exists). Anything else is a server.
///
/// The target alone is not enough. `graphical.target` is systemd's own default and Ubuntu Server's too, so a headless
/// Ubuntu 24.04 VM reports it with no desktop at all: no display manager, no X or Wayland sessions. The first rule
/// (target only) called that VM a PC, which would have run the unattended `apt` cycle on it at any hour (found while
/// enrolling the real servers, IP-1132). `display-manager.service` is the alias every display manager (gdm, sddm,
/// lightdm, ...) installs when it is enabled, and a desktop somebody signs in to has one; it is also what
/// `graphical.target` itself pulls in to put a login screen up. So "graphical and a display manager" is a machine that
/// boots to a login screen, and that is a desktop. Both are the machine's own answers, so an SSH login does not change
/// them.
///
/// On a server this agent patches nothing by itself: `patch_unattended_if_nobody_is_logged_in` still collects an
/// administrator's forced runs but skips `run_unattended` and the retries, and the silent pass does nothing. Mirrored by
/// the Windows agent's `system_info::is_server`, which asks `ProductType`; sent (through `server_answer`) as `RegisterHostRequest.isServer`.
///
/// Asked on every check-in rather than cached: the root service is a fresh process each hour, and an administrator may
/// `systemctl set-default` in between. When `systemctl` cannot answer (not booted with systemd, a container) this is
/// **not** a server, so a desktop is never stood down by a failed read — the behaviour every Linux host had before
/// this existed. That costs a server the same failure in the other direction, and is logged; the check-in then sends no
/// `isServer` at all (see [`server_answer`]), so the server keeps the role it has.
pub fn is_server() -> bool {
    server_answer().unwrap_or(false)
}

/// What [`is_server`] decides from: `Some` when `systemctl` answered both questions it needed, `None` when it could not
/// (logged).
/// This is what the check-in sends as `RegisterHostRequest.isServer`, so a failed read is *omitted* there rather than
/// sent as `false`: the server keeps a stored role through a missing field, and a `false` would overwrite a known server
/// with an end-user device because one `systemctl` call failed (Roman's review of #290). Locally a failed read still
/// counts as a desktop, through `is_server`.
pub fn server_answer() -> Option<bool> {
    let default_target = systemctl_stdout(&["get-default"]);
    // Asked only when the target is graphical: a multi-user host is a server whatever else is installed.
    let answer = default_target.as_deref().and_then(|target| {
        server_from(target, || systemctl_stdout(&["show", "-p", "LoadState", "display-manager.service"]))
    });
    if answer.is_none() {
        crate::logging::warn(
            "could not read the default systemd target or whether a display manager is enabled; treating this host as a desktop, as before IP-1128, and not reporting a role",
        );
    }
    answer
}

/// `systemctl <args>`'s standard output, or `None` when it could not be run or exited non-zero.
fn systemctl_stdout(args: &[&str]) -> Option<String> {
    Command::new("systemctl")
        .args(args)
        .output()
        .ok()
        .filter(|output| output.status.success())
        .map(|output| String::from_utf8_lossy(&output.stdout).into_owned())
}

/// The rule, pure so it is pinned by tests. `default_target` is `systemctl get-default`'s output; `display_manager`
/// reads `systemctl show -p LoadState display-manager.service` and is called only for a graphical target.
///
/// - any target but `graphical.target` is a server;
/// - `graphical.target` with `LoadState=loaded` (a display manager is enabled) is a desktop;
/// - `graphical.target` with `LoadState=not-found` (none is) is a server: the headless Ubuntu Server case;
/// - an empty target, a failed `show`, or any other load state (`masked`, `error`, `bad-setting`) is `None`: unknown,
///   which the check-in leaves off the wire and the agent treats as a desktop, so a strange read never stands a desktop
///   down.
fn server_from(default_target: &str, display_manager: impl FnOnce() -> Option<String>) -> Option<bool> {
    let target = default_target.trim();
    if target.is_empty() {
        return None;
    }
    if target != "graphical.target" {
        return Some(true);
    }
    let shown = display_manager()?;
    match shown.lines().find_map(|line| line.trim().strip_prefix("LoadState="))?.trim() {
        "loaded" => Some(false),
        "not-found" => Some(true),
        _ => None,
    }
}

/// Returns the local IP address this machine would use to route outbound
/// traffic. Uses a UDP "connect" (no packets are actually sent — it only
/// resolves the local route) so it works the same whether the target is
/// reachable or not, and needs no extra permissions.
pub fn local_ip_address() -> Result<String> {
    let socket = UdpSocket::bind("0.0.0.0:0").context("failed to bind local UDP socket")?;
    socket
        .connect("8.8.8.8:80")
        .context("failed to resolve local outbound route")?;
    let addr = socket.local_addr().context("failed to read local socket address")?;
    Ok(addr.ip().to_string())
}

/// Names reported for the managers themselves, and the `packageManager` value every application
/// they manage is tagged with — the backend links a child to its manager by matching these
/// against another entry's `name` in the same report, and `PackageManagerCatalog` recognizes a
/// manager by this exact string. A rename on either side silently stops an entire manager's
/// applications resolving.
const FLATPAK_NAME: &str = "Flatpak";
const SNAP_NAME: &str = "Snap";

/// Reports Flatpak itself (with its own version) plus every application installed into the
/// *system* installation, each tagged as managed by "Flatpak". Returns an empty list (not an
/// error) if Flatpak isn't installed.
///
/// System installations only, deliberately. A `flatpak --user` install belongs to one user's home
/// directory and is invisible to root — and even if it were reported, the root service is what
/// runs upgrades here (see `queue`), so it could never patch one. Reporting an application this
/// agent cannot act on would show up as a permanently out-of-date row nobody can fix.
pub fn scan_flatpak() -> Vec<InstalledApp> {
    let Some(flatpak) = find_binary("flatpak") else {
        return Vec::new();
    };

    let mut apps = Vec::new();

    match run_capturing(&flatpak, &["--version"]) {
        Ok(stdout) => match parse_flatpak_version(&stdout) {
            Some(version) => apps.push(InstalledApp {
                name: FLATPAK_NAME.to_string(),
                version,
                package_manager: None,
                application_identifier: Some("flatpak".to_string()),
                available_version: None,
                // Flatpak itself is a distribution package, updated by `os_update` with the rest
                // of the OS; nothing here can say whether a newer one is pending.
                update_available: None,
            }),
            None => crate::logging::warn(&format!("unexpected `flatpak --version` output format: {stdout:?}")),
        },
        Err(err) => crate::logging::warn(&format!("could not determine Flatpak's own version: {err:#}")),
    }

    // Refreshing the appstream cache first is what makes the version column below ever say
    // anything: `remote-ls` reads versions from the host's *cached* appstream data and never
    // fetches it, and on a fleet host nothing else fetches it either — `flatpak update` would, but
    // this agent is the thing that runs `flatpak update`, and only once a pending update has been
    // noticed. Best-effort: the verdict does not depend on it (see `parse_flatpak_updates`).
    if let Err(err) = run_capturing(&flatpak, &["update", "--system", "--appstream", "--noninteractive"]) {
        crate::logging::warn(&format!("could not refresh Flatpak appstream data: {err:#}"));
    }

    let pending = match run_capturing(&flatpak, &["remote-ls", "--system", "--updates", "--columns=application,version"]) {
        Ok(stdout) => Some(parse_flatpak_updates(&stdout)),
        Err(err) => {
            // Best-effort, exactly like `brew info` on macOS: this only enriches entries the
            // listing below already reports, so a failure here costs the update verdict and the
            // available-version column, not the scan. `None` rather than an empty map, because
            // "the listing failed" must reach the server as "unknown" and not as "nothing pending".
            crate::logging::warn(&format!("could not list available Flatpak updates: {err:#}"));
            None
        }
    };

    match run_capturing(&flatpak, &["list", "--system", "--app", "--columns=name,application,version"]) {
        Ok(stdout) => apps.extend(parse_flatpak_list(&stdout, pending.as_ref())),
        Err(err) => crate::logging::warn(&format!("could not list installed Flatpak applications: {err:#}")),
    }

    apps
}

/// Parses Flatpak's own version from `flatpak --version`, whose only line looks like
/// "Flatpak 1.14.4".
fn parse_flatpak_version(stdout: &str) -> Option<String> {
    stdout
        .lines()
        .next()?
        .split_whitespace()
        .nth(1)
        .map(str::to_string)
}

/// What a manager's own update listing said: every application id with an update pending, mapped
/// to the newer version when the listing printed one. An id absent from the map has nothing
/// pending *as far as that listing is concerned*, which is only meaningful when the listing ran —
/// callers pass `None` for a listing that failed.
type PendingUpdates = HashMap<String, Option<String>>;

/// Parses `flatpak remote-ls --updates --columns=application,version`. Only applications with an
/// update pending appear at all, so being listed *is* the verdict; the version is a bonus.
///
/// The version column is routinely missing, and its absence must not drop the row. `remote-ls`
/// reads versions from the host's cached appstream data, and when that cache has never been
/// fetched the column is empty — and flatpak's table printer then omits the trailing tab as well,
/// so the line is the bare application id. Requiring both columns (which this used to do) made
/// every pending update on such a host vanish from the report, and the Hosts screen showed 0 app
/// updates for a machine `flatpak remote-ls --updates` had plenty to say about. Verified against
/// Flatpak 1.14.10: `org.gnome.Calculator` alone before `flatpak update --appstream`, then
/// `org.gnome.Calculator\t50.0` after it.
fn parse_flatpak_updates(stdout: &str) -> PendingUpdates {
    stdout
        .lines()
        .filter_map(|line| {
            let mut columns = line.split('\t');
            let application = columns.next()?.trim();
            if application.is_empty() {
                return None;
            }
            let version = columns.next().map(str::trim).filter(|version| !version.is_empty());
            Some((application.to_string(), version.map(str::to_string)))
        })
        .collect()
}

/// Parses `flatpak list --columns=name,application,version`. Columns are tab-separated (a display
/// name legitimately contains spaces, so nothing else would do), and an application with no
/// version recorded — which happens for some remotes — is reported as "unknown" rather than
/// dropped, matching how the macOS agent treats a bundle with no version string.
///
/// `pending` is `None` when the update listing failed, which leaves every entry's verdict unknown
/// rather than declaring the whole installation current.
fn parse_flatpak_list(stdout: &str, pending: Option<&PendingUpdates>) -> Vec<InstalledApp> {
    stdout
        .lines()
        .filter_map(|line| {
            let mut columns = line.split('\t');
            let name = columns.next()?.trim();
            let application = columns.next()?.trim();
            let version = columns.next().unwrap_or("").trim();

            if name.is_empty() || application.is_empty() {
                return None;
            }

            Some(InstalledApp {
                name: name.to_string(),
                version: if version.is_empty() { "unknown".to_string() } else { version.to_string() },
                package_manager: Some(FLATPAK_NAME.to_string()),
                application_identifier: Some(application.to_string()),
                available_version: pending.and_then(|pending| pending.get(application).cloned().flatten()),
                update_available: pending.map(|pending| pending.contains_key(application)),
            })
        })
        .collect()
}

/// Reports snapd itself (as "Snap", with snapd's version) plus every installed snap, each tagged
/// as managed by "Snap". Returns an empty list (not an error) if snapd isn't installed.
pub fn scan_snap() -> Vec<InstalledApp> {
    let Some(snap) = find_binary("snap") else {
        return Vec::new();
    };

    let mut apps = Vec::new();

    // Asked first so snapd's own row below can carry its verdict too: snapd ships as the "snapd"
    // snap and turns up in this listing like any other.
    let pending = match run_capturing(&snap, &["refresh", "--list"]) {
        Ok(stdout) => Some(parse_snap_table(&stdout)),
        Err(err) => {
            // Same reasoning as the Flatpak listing: a failure costs the verdict and the
            // available-version column, not the scan, and reaches the server as "unknown".
            crate::logging::warn(&format!("could not list available snap refreshes: {err:#}"));
            None
        }
    };
    let verdict_for = |name: &str| pending.as_ref().map(|pending| pending.contains_key(name));
    let available_for = |name: &str| pending.as_ref().and_then(|pending| pending.get(name).cloned());

    match run_capturing(&snap, &["version"]) {
        Ok(stdout) => match parse_snap_version(&stdout) {
            Some(version) => apps.push(InstalledApp {
                name: SNAP_NAME.to_string(),
                version,
                package_manager: None,
                // "snapd" rather than "snap": snapd ships as a snap of that name and refreshes
                // itself like any other, so this is the id its own upgrade script needs.
                application_identifier: Some("snapd".to_string()),
                available_version: available_for("snapd"),
                update_available: verdict_for("snapd"),
            }),
            None => crate::logging::warn(&format!("unexpected `snap version` output format: {stdout:?}")),
        },
        Err(err) => crate::logging::warn(&format!("could not determine snapd's version: {err:#}")),
    }

    match run_capturing(&snap, &["list"]) {
        Ok(stdout) => {
            apps.extend(parse_snap_table(&stdout).into_iter().map(|(name, version)| InstalledApp {
                version,
                package_manager: Some(SNAP_NAME.to_string()),
                application_identifier: Some(name.clone()),
                available_version: available_for(&name),
                update_available: verdict_for(&name),
                name,
            }));
        }
        Err(err) => crate::logging::warn(&format!("could not list installed snaps: {err:#}")),
    }

    apps
}

/// Parses the snapd version out of `snap version`, whose output is a small two-column table:
///
/// ```text
/// snap    2.63
/// snapd   2.63
/// series  16
/// ```
///
/// The `snapd` line, not the `snap` one: `snap` is the client binary's version and `snapd` is the
/// daemon's, and it's the daemon that ships as the refreshable "snapd" snap this reports against.
fn parse_snap_version(stdout: &str) -> Option<String> {
    stdout.lines().find_map(|line| {
        let mut fields = line.split_whitespace();
        (fields.next()? == "snapd").then(|| fields.next().map(str::to_string))?
    })
}

/// Parses the name/version columns out of `snap list` or `snap refresh --list`, which share one
/// layout: a header row, then one whitespace-separated row per snap whose first two fields are
/// always the name and the version (neither can contain a space). Unlike Flatpak's listing the
/// version is always printed, so this is a plain map rather than a [`PendingUpdates`] — but a
/// snap does get rebuilt under an unchanged version string (a new revision, same `Version`), so a
/// name being present here is still the verdict and the version only a hint.
///
/// `snap refresh --list` prints "All snaps up to date." and no table when nothing is pending; the
/// header check below is what makes that come back as an empty map rather than a bogus entry.
fn parse_snap_table(stdout: &str) -> HashMap<String, String> {
    stdout
        .lines()
        .skip_while(|line| !line.trim_start().starts_with("Name"))
        .skip(1)
        .filter_map(|line| {
            let mut fields = line.split_whitespace();
            let name = fields.next()?;
            let version = fields.next()?;
            Some((name.to_string(), version.to_string()))
        })
        .collect()
}

/// Locates a tool by name across the directories a root systemd service can actually count on.
/// `PATH` is deliberately not consulted: a unit started by systemd inherits a minimal environment
/// (systemd's own compiled-in default, typically without `/snap/bin`), not the interactive shell's
/// — the same reason the macOS agent hardcodes Homebrew's two possible prefixes rather than
/// looking `brew` up on `PATH`. `/snap/bin` in particular is where Ubuntu puts the `snap` client
/// and is absent from that default on several distributions.
///
/// `/usr/local/bin` comes after every root-owned system directory, for the reason the agent's
/// `upgrade::spawn_path` gives: it is not root's alone to write on every distribution.
fn find_binary(name: &str) -> Option<PathBuf> {
    ["/usr/bin", "/bin", "/usr/sbin", "/sbin", "/usr/local/bin", "/snap/bin"]
        .into_iter()
        .map(|dir| Path::new(dir).join(name))
        .find(|path| path.is_file())
}

/// Runs a command and returns its stdout, treating a non-zero exit as an error carrying stderr —
/// the shape every scan helper above wants, so none of them repeats it.
fn run_capturing(program: &Path, args: &[&str]) -> Result<String> {
    let output = Command::new(program)
        .args(args)
        .output()
        .with_context(|| format!("failed to run {}", program.display()))?;

    if !output.status.success() {
        anyhow::bail!(
            "{} {} exited with {}: {}",
            program.display(),
            args.join(" "),
            output.status,
            String::from_utf8_lossy(&output.stderr).trim()
        );
    }

    Ok(String::from_utf8_lossy(&output.stdout).to_string())
}

#[cfg(test)]
mod tests {
    use super::*;

    /// IP-1128: a desktop is `graphical.target` with a display manager enabled; anything else is a server, and anything
    /// unread is no answer.
    #[test]
    fn the_default_target_and_a_display_manager_say_whether_this_is_a_server() {
        let loaded = || Some("LoadState=loaded\n".to_string());
        let not_found = || Some("LoadState=not-found\n".to_string());

        // Graphical with an enabled display manager: a desktop.
        assert_eq!(server_from("graphical.target\n", loaded), Some(false));
        assert_eq!(server_from("  graphical.target  ", loaded), Some(false));
        // Graphical with none: a server. Ubuntu 24.04 Server reports exactly this (IP-1132).
        assert_eq!(server_from("graphical.target\n", not_found), Some(true));
        // Not graphical: a server, and the display manager is not even asked.
        assert_eq!(server_from("multi-user.target\n", || panic!("asked about a display manager on a multi-user host")), Some(true));
        assert_eq!(server_from("rescue.target", || panic!("asked")), Some(true));
        // Anything unread is unknown: omitted on the wire, a desktop locally.
        assert_eq!(server_from("", loaded), None);
        assert_eq!(server_from(" \n", loaded), None);
        assert_eq!(server_from("graphical.target\n", || None), None);
        assert_eq!(server_from("graphical.target\n", || Some("LoadState=masked\n".to_string())), None);
        assert_eq!(server_from("graphical.target\n", || Some(String::new())), None);
    }

    #[test]
    fn usable_serial_accepts_a_real_serial() {
        assert_eq!(usable_serial("  C02XY1234ABC \n"), Some("C02XY1234ABC".to_string()));
    }

    #[test]
    fn usable_serial_rejects_every_known_vendor_placeholder() {
        for placeholder in ["To Be Filled By O.E.M.", "Default string", "System Serial Number", "Not Specified", "0", "None", "  "] {
            assert_eq!(usable_serial(placeholder), None, "{placeholder:?} should not be accepted as a serial number");
        }
    }

    #[test]
    fn usable_serial_rejects_filler_runs_of_a_single_character() {
        assert_eq!(usable_serial("00000000000"), None);
        assert_eq!(usable_serial("XXXXXXXXXXX"), None);
        assert_eq!(usable_serial("..........."), None);
        assert_eq!(usable_serial("-----------"), None);
    }

    #[test]
    fn read_machine_id_accepts_only_a_well_formed_id() {
        let dir = std::env::temp_dir();
        let good = dir.join(format!("kintsugi-machine-id-good-{}", std::process::id()));
        let bad = dir.join(format!("kintsugi-machine-id-bad-{}", std::process::id()));

        fs::write(&good, "4f2a1b8c9d0e4f5a6b7c8d9e0f1a2b3c\n").unwrap();
        fs::write(&bad, "uninitialized\n").unwrap();

        assert_eq!(read_machine_id(&good), Some("4f2a1b8c9d0e4f5a6b7c8d9e0f1a2b3c".to_string()));
        assert_eq!(read_machine_id(&bad), None);

        let _ = fs::remove_file(&good);
        let _ = fs::remove_file(&bad);
    }

    #[test]
    fn parse_os_release_pretty_name_reads_a_quoted_value() {
        let contents = "NAME=\"Ubuntu\"\nVERSION=\"24.04.1 LTS (Noble Numbat)\"\nPRETTY_NAME=\"Ubuntu 24.04.1 LTS\"\nID=ubuntu\n";

        assert_eq!(parse_os_release_key(contents, "PRETTY_NAME").as_deref(), Some("Ubuntu 24.04.1 LTS"));
    }

    #[test]
    fn parse_os_release_pretty_name_reads_an_unquoted_value() {
        assert_eq!(parse_os_release_key("PRETTY_NAME=Arch Linux\n", "PRETTY_NAME").as_deref(), Some("Arch Linux"));
    }

    #[test]
    fn parse_dpkg_packages_reports_the_source_package_not_the_binary_one() {
        // The whole accuracy argument in one test. Verified against the live OSV API: on Ubuntu
        // 22.04 the binary `libssl3` answers 0 vulnerabilities while its source `openssl`
        // answers 48, and `libc6` answers 0 where `glibc` answers 38. dpkg-query is therefore
        // asked for ${source:Package}, and this pins that the parser reads that column.
        let listing = "installed\topenssl\t3.0.2-0ubuntu1.19\ninstalled\tglibc\t2.35-0ubuntu3.8\n";

        let packages = parse_dpkg_packages(listing, None);

        assert_eq!(packages.len(), 2);
        assert_eq!(packages[0].name, "openssl");
        assert_eq!(packages[0].version, "3.0.2-0ubuntu1.19");
        assert_eq!(packages[0].source, "dpkg");
        assert_eq!(packages[1].name, "glibc");
    }

    #[test]
    fn parse_dpkg_packages_skips_a_removed_package_whose_config_remains() {
        // `dpkg-query -W` lists `rc` packages too — removed, configuration files still present.
        // They are not installed software, and reporting vulnerabilities for them would report
        // them for something that is not on the machine.
        let listing = "installed\topenssl\t3.0.2-0ubuntu1.19\nconfig-files\tnano\t6.2-1\n";

        let packages = parse_dpkg_packages(listing, None);

        assert_eq!(packages.len(), 1);
        assert_eq!(packages[0].name, "openssl");
    }

    #[test]
    fn parse_dpkg_packages_ignores_a_malformed_line() {
        // An empty inventory is a valid report; a half-line must not become a package with an
        // empty name that the server then asks a vulnerability database about.
        let packages = parse_dpkg_packages("installed\topenssl\ninstalled\t\t3.0.2\n\n", None);

        assert!(packages.is_empty());
    }

    #[test]
    fn parse_dpkg_packages_resolves_update_available_from_the_binary_name() {
        // The line names the *source* package (openssl) but the pending-update list names the
        // *binary* (libssl3) — this is the resolution the whole feature depends on.
        let listing = "installed\topenssl\t3.0.2-0ubuntu1.19\tlibssl3\ninstalled\tglibc\t2.35-0ubuntu3.8\tlibc6\n";
        let pending: HashSet<&str> = ["libssl3"].into_iter().collect();

        let packages = parse_dpkg_packages(listing, Some(&pending));

        assert_eq!(packages[0].name, "openssl");
        assert_eq!(packages[0].update_available, Some(true));
        assert_eq!(packages[1].name, "glibc");
        assert_eq!(packages[1].update_available, Some(false));
    }

    #[test]
    fn parse_dpkg_packages_reports_update_available_none_when_nothing_was_checked() {
        let listing = "installed\topenssl\t3.0.2-0ubuntu1.19\tlibssl3\n";

        let packages = parse_dpkg_packages(listing, None);

        assert_eq!(packages[0].update_available, None);
    }

    #[test]
    fn parse_rpm_packages_takes_the_source_name_from_the_source_rpm() {
        let listing = "openssl-3.0.7-27.el9.src.rpm\topenssl-libs\t3.0.7-27.el9\n";

        let packages = parse_rpm_packages(listing, None);

        assert_eq!(packages.len(), 1);
        // Not "openssl-libs": OSV answers 0 for the binary and 10 for the source.
        assert_eq!(packages[0].name, "openssl");
        assert_eq!(packages[0].version, "3.0.7-27.el9");
        assert_eq!(packages[0].source, "rpm");
    }

    #[test]
    fn parse_rpm_packages_keeps_hyphens_inside_a_source_name() {
        // Two fields are stripped from the right — release, then version — which is rpm's own
        // filename grammar. Splitting from the left would turn this into "xorg".
        let listing = "xorg-x11-server-21.1.13-3.el9.src.rpm\txorg-x11-server-Xwayland\t21.1.13-3.el9\n";

        let packages = parse_rpm_packages(listing, None);

        assert_eq!(packages[0].name, "xorg-x11-server");
    }

    #[test]
    fn parse_rpm_packages_falls_back_for_a_package_with_no_source_rpm() {
        // gpg-pubkey is a pseudo package rpm carries with no source. Still installed, so it is
        // reported under its own name rather than dropped.
        let listing = "(none)\tgpg-pubkey\t3228467c-613798eb\n";

        let packages = parse_rpm_packages(listing, None);

        assert_eq!(packages.len(), 1);
        assert_eq!(packages[0].name, "gpg-pubkey");
    }

    #[test]
    fn parse_rpm_packages_resolves_update_available_from_the_binary_name() {
        let listing = "openssl-3.0.7-27.el9.src.rpm\topenssl-libs\t3.0.7-27.el9\n";
        let pending: HashSet<&str> = ["openssl-libs"].into_iter().collect();

        let packages = parse_rpm_packages(listing, Some(&pending));

        assert_eq!(packages[0].name, "openssl");
        assert_eq!(packages[0].update_available, Some(true));
    }

    #[test]
    fn scan_os_packages_merges_update_available_across_binaries_sharing_one_source() {
        // Two binaries built from the same source at the same version, only one of them pending
        // — the source package must read as pending overall, not as whichever happened first.
        let listing = "installed\topenssl\t3.0.2-0ubuntu1.19\tlibssl3\ninstalled\topenssl\t3.0.2-0ubuntu1.19\topenssl\n";
        let pending: HashSet<&str> = ["libssl3"].into_iter().collect();

        let packages = parse_dpkg_packages(listing, Some(&pending));
        // Reproduce the fold `scan_os_packages` applies over these two rows, since
        // `scan_os_packages` itself shells out and can't be called directly from a test.
        assert_eq!(packages.len(), 2);
        let merged = packages
            .into_iter()
            .fold(None, |acc: Option<bool>, p| merge_update_available(acc, p.update_available));
        assert_eq!(merged, Some(true));
    }

    #[test]
    fn parse_os_release_key_reads_the_distribution_identity() {
        // What the vulnerability assessment keys a CPE mapping on. Note VERSION_ID is "24.04"
        // while PRETTY_NAME says "24.04.1 LTS" — the point release is not a version NVD indexes
        // by, which is why this is reported rather than parsed back out of the prose.
        let contents = "NAME=\"Ubuntu\"\nVERSION=\"24.04.1 LTS (Noble Numbat)\"\nID=ubuntu\nVERSION_ID=\"24.04\"\n";

        assert_eq!(parse_os_release_key(contents, "ID").as_deref(), Some("ubuntu"));
        assert_eq!(parse_os_release_key(contents, "VERSION_ID").as_deref(), Some("24.04"));
    }

    #[test]
    fn parse_os_release_key_does_not_match_a_key_that_merely_ends_the_same_way() {
        // "VERSION_ID" must not be answered by "ID", nor "ID" by "VERSION_ID". The prefix match
        // is anchored at the start of the line, and this is what pins that.
        let contents = "VERSION_ID=\"24.04\"\n";

        assert_eq!(parse_os_release_key(contents, "ID"), None);
    }

    #[test]
    fn parse_os_release_pretty_name_returns_none_when_absent() {
        assert_eq!(parse_os_release_key("NAME=\"Whatever\"\nID=whatever\n", "PRETTY_NAME"), None);
    }

    /// The whole point of `ensure_mentions_linux` — a distribution whose PRETTY_NAME never says
    /// "Linux" must still land in `PlatformBucket.Linux` rather than `generic`.
    #[test]
    fn ensure_mentions_linux_adds_the_word_when_the_distribution_omits_it() {
        assert_eq!(ensure_mentions_linux("openSUSE Leap 15.6"), "openSUSE Leap 15.6 (Linux)");
        assert_eq!(ensure_mentions_linux("Alpine v3.20"), "Alpine v3.20 (Linux)");
    }

    #[test]
    fn ensure_mentions_linux_leaves_a_name_that_already_says_it_alone() {
        assert_eq!(ensure_mentions_linux("Debian GNU/Linux 12 (bookworm)"), "Debian GNU/Linux 12 (bookworm)");
        assert_eq!(ensure_mentions_linux("Arch Linux"), "Arch Linux");
    }

    /// Every OS string this agent can produce has to reach `PlatformBucket.Linux`, whose Linux arm
    /// matches on these substrings. Encoded here so a change to `ensure_mentions_linux` can't
    /// silently drop a distribution into the `generic` bucket.
    #[test]
    fn every_os_string_matches_the_servers_linux_bucket_rule() {
        for pretty_name in ["Ubuntu 24.04.1 LTS", "openSUSE Leap 15.6", "Alpine v3.20", "Rocky 9.4", "Debian GNU/Linux 12"] {
            let reported = ensure_mentions_linux(pretty_name).to_lowercase();
            assert!(
                ["linux", "ubuntu", "debian", "centos", "fedora"].iter().any(|needle| reported.contains(needle)),
                "{reported:?} would fall through to PlatformBucket.Generic"
            );
        }
    }

    #[test]
    fn parse_flatpak_version_takes_the_second_field() {
        assert_eq!(parse_flatpak_version("Flatpak 1.14.4\n").as_deref(), Some("1.14.4"));
        assert_eq!(parse_flatpak_version(""), None);
    }

    #[test]
    fn parse_flatpak_list_reads_tab_separated_columns_including_names_with_spaces() {
        let stdout = "Firefox\torg.mozilla.firefox\t125.0.3\nGNU Image Manipulation Program\torg.gimp.GIMP\t2.10.36\n";
        let mut pending = PendingUpdates::new();
        pending.insert("org.mozilla.firefox".to_string(), Some("126.0".to_string()));

        let apps = parse_flatpak_list(stdout, Some(&pending));

        assert_eq!(apps.len(), 2);
        assert_eq!(apps[0].name, "Firefox");
        assert_eq!(apps[0].version, "125.0.3");
        assert_eq!(apps[0].application_identifier.as_deref(), Some("org.mozilla.firefox"));
        assert_eq!(apps[0].available_version.as_deref(), Some("126.0"));
        assert_eq!(apps[0].update_available, Some(true));
        assert_eq!(apps[0].package_manager.as_deref(), Some("Flatpak"));
        // A display name containing spaces must survive intact — the reason these columns are
        // split on tabs rather than whitespace.
        assert_eq!(apps[1].name, "GNU Image Manipulation Program");
        assert_eq!(apps[1].available_version, None);
        // The listing ran and did not name GIMP, so GIMP is current — a definite answer, not an
        // unknown one.
        assert_eq!(apps[1].update_available, Some(false));
    }

    /// The case that showed 0 app updates on a real host: flatpak knows an update is pending but
    /// has no version to print for it. The verdict must survive without the version.
    #[test]
    fn parse_flatpak_list_reports_a_pending_update_whose_version_is_unknown() {
        let pending = parse_flatpak_updates("org.gnome.Calculator\n");

        let apps = parse_flatpak_list("Calculator\torg.gnome.Calculator\t49.2\n", Some(&pending));

        assert_eq!(apps[0].update_available, Some(true));
        assert_eq!(apps[0].available_version, None);
    }

    /// A failed listing is not "nothing pending": the server must be told the verdict is unknown
    /// so it falls back to its own version comparison rather than marking every app current.
    #[test]
    fn parse_flatpak_list_leaves_the_verdict_unknown_when_the_update_listing_failed() {
        let apps = parse_flatpak_list("Firefox\torg.mozilla.firefox\t125.0.3\n", None);

        assert_eq!(apps[0].update_available, None);
        assert_eq!(apps[0].available_version, None);
    }

    #[test]
    fn parse_flatpak_list_reports_a_missing_version_as_unknown() {
        let apps = parse_flatpak_list("Some App\torg.example.App\t\n", Some(&PendingUpdates::new()));

        assert_eq!(apps.len(), 1);
        assert_eq!(apps[0].version, "unknown");
    }

    #[test]
    fn parse_flatpak_updates_maps_application_ids_to_versions() {
        let updates = parse_flatpak_updates("org.mozilla.firefox\t126.0\norg.gimp.GIMP\t2.10.38\n");

        assert_eq!(updates.get("org.mozilla.firefox"), Some(&Some("126.0".to_string())));
        assert_eq!(updates.len(), 2);
    }

    /// Captured from Flatpak 1.14.10 before and after `flatpak update --appstream`: with no
    /// appstream cache the version column is empty and the table printer drops the tab with it.
    /// Both lines must count as a pending update.
    #[test]
    fn parse_flatpak_updates_keeps_an_update_whose_version_column_is_missing() {
        let updates = parse_flatpak_updates("org.gnome.Calculator\norg.mozilla.firefox\t126.0\norg.gimp.GIMP\t\n");

        assert_eq!(updates.len(), 3);
        assert_eq!(updates.get("org.gnome.Calculator"), Some(&None));
        assert_eq!(updates.get("org.gimp.GIMP"), Some(&None));
        assert_eq!(updates.get("org.mozilla.firefox"), Some(&Some("126.0".to_string())));
    }

    #[test]
    fn parse_snap_version_takes_the_snapd_line_not_the_snap_one() {
        let stdout = "snap    2.62\nsnapd   2.63\nseries  16\nubuntu  24.04\n";

        assert_eq!(parse_snap_version(stdout).as_deref(), Some("2.63"));
    }

    #[test]
    fn parse_snap_table_skips_the_header_row() {
        let stdout = concat!(
            "Name      Version    Rev    Tracking       Publisher   Notes\n",
            "core22    20240408   1380   latest/stable  canonical   base\n",
            "firefox   125.0.3-1  4173   latest/stable  mozilla     -\n",
        );

        let snaps = parse_snap_table(stdout);

        assert_eq!(snaps.len(), 2);
        assert_eq!(snaps.get("firefox").map(String::as_str), Some("125.0.3-1"));
        assert_eq!(snaps.get("Name"), None);
    }

    /// `snap refresh --list` prints a sentence and no table when everything is current — the case
    /// that would otherwise produce a phantom "All/snaps" entry.
    #[test]
    fn parse_snap_table_returns_nothing_when_everything_is_up_to_date() {
        assert!(parse_snap_table("All snaps up to date.\n").is_empty());
    }

    #[test]
    fn the_boot_time_is_read_from_btime_in_proc_stat() {
        let stat = "cpu  10 0 5 100 0 0 0 0 0 0\nintr 1 2 3\nctxt 42\nbtime 1796882400\nprocesses 7\n";
        assert_eq!(boot_epoch_from_proc_stat(stat), Some(1_796_882_400));
        assert_eq!(boot_epoch_from_proc_stat("cpu 1 2 3\n"), None);
        assert_eq!(boot_epoch_from_proc_stat("btime soon\n"), None);
        assert_eq!(boot_epoch_from_proc_stat("btime 0\n"), None);
    }
}
