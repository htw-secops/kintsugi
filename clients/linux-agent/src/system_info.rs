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

/// Below the server's 10000 (`RegisterApplicationsCommandValidator.MaxPackages`) so packages
/// cannot take the applications down with them. Over the cap, omit the entire package snapshot:
/// even an older server would replace all stored packages with whatever prefix we sent.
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
    /// Only for an exact installed source version in the trusted Ubuntu archive on Pop!_OS.
    #[serde(rename = "ubuntuArchive", skip_serializing_if = "Option::is_none")]
    pub ubuntu_archive: Option<String>,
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
/// A successful, genuinely empty listing is authoritative. Any error must reach the caller:
/// `RegisterApplicationsRequest` omits packages entirely in that case. In particular, never
/// consult a second manager because the native one failed or returned zero rows. Many hosts
/// have the other distribution's tools installed and an empty database for them.
///
/// `pending_binaries` names binaries from `os_update::check`, not sources. A failed update
/// check leaves `updateAvailable` unknown but does not invalidate a complete package listing.
pub fn scan_os_packages(os_id: Option<&str>, pending_binaries: Option<&[String]>) -> Result<Vec<OsPackage>> {
    let manager = crate::os_update::detect().map(|(manager, _)| manager);
    let database = package_database(os_id, manager).context("unsupported operating-system package inventory")?;
    // A foreign manager's pending list cannot say that the native packages are current.
    let pending: Option<HashSet<&str>> = pending_binaries
        .filter(|_| package_database(None, manager) == Some(database))
        .map(|names| names.iter().map(String::as_str).collect());
    match database {
        PackageDatabase::Dpkg => {
            let listing = package_listing(
                "dpkg-query",
                &["-W", "-f=${db:Status-Status}\t${source:Package}\t${source:Version}\t${Package}\n"],
            )?;
            let mut packages = parse_dpkg_packages(&listing, pending.as_ref()).context("invalid dpkg-query listing")?;
            if os_id == Some("pop") {
                crate::ubuntu_archive::collect(&mut packages);
            }
            Ok(packages)
        }
        PackageDatabase::Rpm => {
            let listing = package_listing(
                "rpm",
                &["-qa", "--qf", "%{SOURCERPM}\t%{NAME}\t%{EPOCHNUM}\t%{VERSION}\t%{RELEASE}\n"],
            )?;
            parse_rpm_packages(&listing, pending.as_ref()).context("invalid RPM listing")
        }
        PackageDatabase::Apk => {
            let installed = fs::File::open("/lib/apk/db/installed").context("cannot open apk's installed database")?;
            parse_apk_packages(std::io::BufReader::new(installed))
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum PackageDatabase {
    Dpkg,
    Rpm,
    Apk,
}

/// Prefer the distribution we actually reported to the server (see `OsvEcosystem.For`).
/// A minimal image may have dpkg or rpm without the higher-level update tool. Other
/// distributions can still report their inventory via the agent's existing manager detection.
fn package_database(os_id: Option<&str>, manager: Option<crate::os_update::PackageManager>) -> Option<PackageDatabase> {
    use crate::os_update::PackageManager;
    match os_id {
        Some("debian" | "ubuntu" | "pop") => Some(PackageDatabase::Dpkg),
        Some("rhel" | "redhat" | "rocky" | "almalinux" | "centos" | "fedora" | "ol" | "amzn" | "sles" | "sled" | "opensuse-leap") => {
            Some(PackageDatabase::Rpm)
        }
        Some("alpine") => Some(PackageDatabase::Apk),
        _ => match manager {
            Some(PackageManager::Apt) => Some(PackageDatabase::Dpkg),
            Some(PackageManager::Dnf | PackageManager::Yum | PackageManager::Zypper) => Some(PackageDatabase::Rpm),
            Some(PackageManager::Apk) => Some(PackageDatabase::Apk),
            Some(PackageManager::Pacman) | None => None,
        },
    }
}

fn package_listing(program: &str, args: &[&str]) -> Result<String> {
    // Capture to EOF. The bounded script runner keeps only an output tail, which could look
    // exactly like a smaller complete inventory. rpm can also diagnose database errors on
    // stderr while exiting successfully, so require a clean run as well as a successful exit.
    let binary = find_binary(program).with_context(|| format!("could not find {program}"))?;
    let output = Command::new(binary)
        .args(args)
        .env("LC_ALL", "C")
        .output()
        .with_context(|| format!("could not run {program}"))?;
    anyhow::ensure!(output.status.success(), "{program} exited with {}", output.status);
    anyhow::ensure!(output.stderr.is_empty(), "{program} reported diagnostics while reading the package database");
    String::from_utf8(output.stdout).with_context(|| format!("invalid UTF-8 from {program}"))
}

/// Both queries explicitly terminate every row. A partial last column can otherwise be a
/// perfectly plausible package name or version. A wrong field count anywhere loses the scan.
fn package_row<const N: usize>(line: &str) -> Result<[&str; N]> {
    let mut fields = line.strip_suffix('\n').context("unterminated package row")?.split('\t');
    let mut columns = [""; N];
    for column in &mut columns {
        *column = fields.next().context("missing package column")?;
    }
    anyhow::ensure!(fields.next().is_none(), "unexpected package column");
    Ok(columns)
}

fn package_name(value: &str) -> bool {
    value.bytes().any(|byte| byte.is_ascii_alphanumeric())
        && value.bytes().all(|byte| byte.is_ascii_alphanumeric() || matches!(byte, b'+' | b'-' | b'_' | b'.'))
}

fn package_version(value: &str) -> bool {
    value.bytes().any(|byte| byte.is_ascii_alphanumeric())
        && value.bytes().all(|byte| byte.is_ascii_alphanumeric() || matches!(byte, b'+' | b'-' | b'_' | b'.' | b':' | b'~' | b'^'))
}

fn parse_dpkg_packages(listing: &str, pending: Option<&HashSet<&str>>) -> Result<Vec<OsPackage>> {
    let mut sources = SourcePackages::default();
    for line in listing.split_inclusive('\n') {
        let [status, name, version, binary] = package_row::<4>(line)?;
        // dpkg-query -W also lists removed packages with configuration files still present.
        // Only known non-installed states are safe to ignore. Missing/unknown status is an error.
        match status {
            "installed" => {}
            "not-installed" | "config-files" | "half-installed" | "unpacked" | "half-configured"
            | "triggers-awaited" | "triggers-pending" => continue,
            _ => anyhow::bail!("unknown dpkg package status"),
        }
        anyhow::ensure!(package_name(binary), "invalid dpkg binary name");
        sources.add("dpkg", name, version, pending.map(|set| set.contains(binary)))?;
    }
    Ok(sources.packages)
}

fn parse_rpm_packages(listing: &str, pending: Option<&HashSet<&str>>) -> Result<Vec<OsPackage>> {
    let mut sources = SourcePackages::default();
    for line in listing.split_inclusive('\n') {
        let [source_rpm, binary, epoch, version, release] = package_row::<5>(line)?;
        anyhow::ensure!(package_name(binary) && package_version(version) && package_version(release), "invalid binary RPM");
        // A subpackage's version and release can differ from its source. The filename carries
        // the source NVR but no epoch, so read EPOCHNUM separately (zero for an absent epoch).
        let (name, version, release) = if source_rpm == "(none)" {
            // Only rpm's gpg-pubkey pseudo packages are known to have no source. Guessing the
            // source from an ordinary binary name can silently hide an affected package.
            anyhow::ensure!(binary == "gpg-pubkey", "missing source RPM");
            (binary, version, release)
        } else {
            let stem = source_rpm
                .strip_suffix(".src.rpm")
                .or_else(|| source_rpm.strip_suffix(".nosrc.rpm"))
                .context("invalid source RPM filename")?;
            let (name_version, release) = stem.rsplit_once('-').context("missing source RPM release")?;
            let (name, version) = name_version.rsplit_once('-').context("missing source RPM version")?;
            anyhow::ensure!(package_version(version) && package_version(release), "invalid source RPM version or release");
            (name, version, release)
        };
        anyhow::ensure!(!version.contains(':') && !release.contains(':'), "unexpected epoch in RPM version or release");
        let epoch = epoch.parse::<u32>().context("invalid RPM epoch")?;
        let evr = if epoch == 0 { format!("{version}-{release}") } else { format!("{epoch}:{version}-{release}") };
        sources.add("rpm", name, &evr, pending.map(|set| set.contains(binary)))?;
    }
    Ok(sources.packages)
}

/// Alpine's installed database includes file lists. Read it one line at a time, keeping only
/// the binary name (P), version (V) and source package (o, origin). An unsupported database
/// format, missing origin or unfinished record must never look like an empty Alpine host.
fn parse_apk_packages(reader: impl std::io::BufRead) -> Result<Vec<OsPackage>> {
    let mut sources = SourcePackages::default();
    let mut binary: Option<String> = None;
    let mut version: Option<String> = None;
    let mut origin: Option<String> = None;
    let mut in_record = false;
    for line in reader.lines() {
        let line = line?;
        if line.is_empty() {
            let binary = binary.take().context("missing apk binary")?;
            let version = version.take().context("missing apk version")?;
            let origin = origin.take().context("missing apk origin")?;
            anyhow::ensure!(package_name(&binary), "invalid apk binary name");
            sources.add("apk", &origin, &version, None)?;
            in_record = false;
            continue;
        }
        in_record = true;
        let (field, value) = line.split_once(':').context("malformed apk record")?;
        let slot = match field {
            "P" => &mut binary,
            "V" => &mut version,
            "o" => &mut origin,
            _ if field.len() == 1 => continue,
            _ => anyhow::bail!("unsupported apk record"),
        };
        anyhow::ensure!(slot.replace(value.to_string()).is_none(), "duplicate apk field");
    }
    anyhow::ensure!(!in_record && !sources.packages.is_empty(), "empty or truncated apk database");
    Ok(sources.packages)
}

#[derive(Default)]
struct SourcePackages {
    index_by_key: HashMap<(String, String), usize>,
    packages: Vec<OsPackage>,
}

impl SourcePackages {
    /// Apply the cap after merging binaries. Even at the cap another binary of an existing
    /// source can change its update verdict, so reading must continue until the end.
    fn add(&mut self, source: &str, name: &str, version: &str, update_available: Option<bool>) -> Result<()> {
        // Mirror RegisterApplicationsCommandValidator so a bad package cannot cost the
        // host its applications report as well. The package fields here are ASCII.
        anyhow::ensure!(package_name(name) && name.len() <= 255, "invalid {source} source package name");
        anyhow::ensure!(package_version(version) && version.len() <= 128, "invalid {source} source package version");
        let key = (name.to_string(), version.to_string());
        if let Some(&index) = self.index_by_key.get(&key) {
            let existing = &mut self.packages[index];
            existing.update_available = merge_update_available(existing.update_available, update_available);
        } else {
            anyhow::ensure!(self.packages.len() < MAX_REPORTED_PACKAGES, "more than {MAX_REPORTED_PACKAGES} source packages");
            self.index_by_key.insert(key, self.packages.len());
            self.packages.push(OsPackage {
                name: name.to_string(),
                version: version.to_string(),
                source: source.to_string(),
                ubuntu_archive: None,
                update_available,
            });
        }
        Ok(())
    }
}

/// An update to any installed binary counts as an update to its source package.
fn merge_update_available(a: Option<bool>, b: Option<bool>) -> Option<bool> {
    match (a, b) {
        (Some(true), _) | (_, Some(true)) => Some(true),
        (Some(false), _) | (_, Some(false)) => Some(false),
        (None, None) => None,
    }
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

/// The running kernel's release, for `RegisterHostRequest.runningKernel` (IP-1340): what `uname -r` prints, read from
/// `/proc/sys/kernel/osrelease`. `None` when it cannot be read or is not plain text, so the field is omitted.
pub fn running_kernel() -> Option<String> {
    let release = std::fs::read_to_string("/proc/sys/kernel/osrelease").ok()?;
    let release = release.trim();
    (!release.is_empty() && release.len() <= 128 && release.chars().all(|c| c.is_ascii_graphic())).then(|| release.to_string())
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
    flatpak_inventory().0
}

/// The boolean covers the installed listing. A failed update check only loses the update verdict.
pub fn flatpak_inventory() -> (Vec<InstalledApp>, bool) {
    let Some(flatpak) = find_binary("flatpak") else {
        return (Vec::new(), true);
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

    let complete = match run_capturing(&flatpak, &["list", "--system", "--app", "--columns=name,application,version"]) {
        Ok(stdout) => {
            let installed = parse_flatpak_list(&stdout, pending.as_ref());
            let parsed = flatpak_listing_complete(&stdout, installed.len());
            if !parsed {
                crate::logging::warn("could not verify the installed Flatpak application list");
            }
            let manager = !apps.is_empty();
            apps.extend(installed);
            manager && parsed
        }
        Err(err) => {
            crate::logging::warn(&format!("could not list installed Flatpak applications: {err:#}"));
            false
        }
    };

    (apps, complete)
}

fn flatpak_listing_complete(listing: &str, count: usize) -> bool {
    // Flatpak omits the trailing version column for some applications.
    !listing.contains('\u{fffd}')
        && listing.lines().all(|line| matches!(line.split('\t').count(), 2 | 3))
        && listing.lines().count() == count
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
    snap_inventory().0
}

pub fn snap_inventory() -> (Vec<InstalledApp>, bool) {
    let Some(snap) = find_binary("snap") else {
        return (Vec::new(), true);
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

    let complete = match run_capturing(&snap, &["list"]) {
        Ok(stdout) => {
            let installed = parse_snap_table(&stdout);
            let parsed = snap_listing_complete(&stdout, installed.len());
            if !parsed {
                crate::logging::warn("could not verify the installed Snap application list");
            }
            let manager = !apps.is_empty();
            apps.extend(installed.into_iter().map(|(name, version)| InstalledApp {
                version,
                package_manager: Some(SNAP_NAME.to_string()),
                application_identifier: Some(name.clone()),
                available_version: available_for(&name),
                update_available: verdict_for(&name),
                name,
            }));
            manager && parsed
        }
        Err(err) => {
            crate::logging::warn(&format!("could not list installed snaps: {err:#}"));
            false
        }
    };

    (apps, complete)
}

fn snap_listing_complete(listing: &str, count: usize) -> bool {
    // A failed or untranslated table cannot prove that every previous snap was removed.
    if listing.trim() == "No snaps are installed yet. Try 'snap install hello-world'." {
        return count == 0;
    }
    let mut lines = listing.lines();
    let Some(header) = lines.next() else {
        return false;
    };
    !listing.contains('\u{fffd}')
        && header.split_whitespace().take(3).eq(["Name", "Version", "Rev"])
        && lines.clone().count() == count
        && lines.all(|line| line.split_whitespace().count() >= 3)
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
        .env("LC_ALL", "C")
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
    fn inventory_uses_the_native_database_even_when_another_manager_is_installed() {
        use crate::os_update::PackageManager;
        assert_eq!(package_database(Some("debian"), Some(PackageManager::Dnf)).unwrap(), PackageDatabase::Dpkg);
        assert_eq!(package_database(Some("rocky"), Some(PackageManager::Apt)).unwrap(), PackageDatabase::Rpm);
        assert_eq!(package_database(Some("alpine"), None).unwrap(), PackageDatabase::Apk);
        assert_eq!(package_database(None, Some(PackageManager::Zypper)).unwrap(), PackageDatabase::Rpm);
        assert!(package_database(Some("arch"), Some(PackageManager::Pacman)).is_none());
        assert!(package_database(None, None).is_none());
    }

    #[test]
    fn a_failed_package_query_cannot_certify_even_plausible_output() {
        // Fixed local fixtures, independent of the machine's installed package tools.
        assert!(package_listing("/nonexistent/kintsugi-query", &[]).is_err());
        for command in [
            "exit 1",
            "printf 'installed\\topenssl\\t3.0\\tlibssl3\\n'; exit 1",
            "printf 'database read failed\\n' >&2",
            "printf '\\377\\n'",
        ] {
            assert!(package_listing("/bin/sh", &["-c", command]).is_err(), "{command}");
        }
        let empty = package_listing("/bin/sh", &["-c", "exit 0"]).unwrap();
        assert!(parse_dpkg_packages(&empty, None).unwrap().is_empty());
        assert!(parse_rpm_packages(&empty, None).unwrap().is_empty());
    }

    const DPKG_OPENSSL: &str = "installed\topenssl\t3.0.2-0ubuntu1.19\tlibssl3\n";

    #[test]
    fn dpkg_reports_installed_source_versions_and_looks_up_updates_by_binary_name() {
        let listing = concat!(
            "installed\topenssl\t3.0.2-0ubuntu1.19\tlibssl3\n",
            "config-files\tnano\t6.2-1\tnano\n",
            "unpacked\tdpkg\t1.21.22\tdpkg\n",
            "installed\tvim\t2:9.0.1378-2+deb12u2\tvim-common\n",
        );
        let pending = HashSet::from(["libssl3"]);
        let packages = parse_dpkg_packages(listing, Some(&pending)).unwrap();
        assert_eq!(packages.len(), 2);
        assert_eq!(packages[0].name, "openssl");
        assert_eq!(packages[0].version, "3.0.2-0ubuntu1.19");
        assert_eq!(packages[0].source, "dpkg");
        assert_eq!(packages[0].update_available, Some(true));
        assert_eq!(packages[1].name, "vim");
        assert_eq!(packages[1].version, "2:9.0.1378-2+deb12u2");
        assert_eq!(packages[1].update_available, Some(false));
        assert_eq!(parse_dpkg_packages(DPKG_OPENSSL, None).unwrap()[0].update_available, None);
        assert!(parse_dpkg_packages("config-files\tnano\t6.2-1\tnano\n", None).unwrap().is_empty());
    }

    #[test]
    fn one_malformed_or_truncated_dpkg_row_invalidates_the_whole_listing() {
        for row in [
            "installed\topenssl\t3.0.2\tlibss",
            "installed\topenssl\t3.0.2\n",
            "installed\t\t3.0.2\tlibssl3\n",
            "installed\tbad/source\t3.0.2\tlibssl3\n",
            "installed\topenssl\t\tlibssl3\n",
            "installed\topenssl\t?\tlibssl3\n",
            "installed\topenssl\t3.0.2\t\n",
            "installed\topenssl\t3.0.2\tlibssl3\textra\n",
            "unknown\topenssl\t3.0.2\tlibssl3\n",
            "garbage\n",
            "\n",
        ] {
            assert!(parse_dpkg_packages(&format!("{DPKG_OPENSSL}{row}"), None).is_err(), "{row:?}");
        }
    }

    const RPM_OPENSSL: &str = "openssl-3.0.7-27.el9.src.rpm\topenssl-libs\t1\t3.0.7\t27.el9\n";

    #[test]
    fn rpm_preserves_epoch_and_uses_the_source_version_even_when_the_binary_differs() {
        let listing = format!("{RPM_OPENSSL}xorg-x11-server-21.1.13-3.el9.nosrc.rpm\txorg-x11-server-Xwayland\t0\t23.2.4\t1.el9\n");
        let pending = HashSet::from(["openssl-libs"]);
        let packages = parse_rpm_packages(&listing, Some(&pending)).unwrap();
        assert_eq!(packages.len(), 2);
        assert_eq!(packages[0].name, "openssl");
        assert_eq!(packages[0].version, "1:3.0.7-27.el9");
        assert_eq!(packages[0].source, "rpm");
        assert_eq!(packages[0].update_available, Some(true));
        assert_eq!(packages[1].name, "xorg-x11-server");
        assert_eq!(packages[1].version, "21.1.13-3.el9");
        assert_eq!(packages[1].update_available, Some(false));
    }

    #[test]
    fn rpm_keeps_a_pseudo_package_with_no_source_rpm() {
        let packages = parse_rpm_packages("(none)\tgpg-pubkey\t0\t3228467c\t613798eb\n", None).unwrap();
        assert_eq!(packages.len(), 1);
        assert_eq!(packages[0].name, "gpg-pubkey");
        assert_eq!(packages[0].version, "3228467c-613798eb");
        assert_eq!(packages[0].update_available, None);
    }

    #[test]
    fn one_malformed_or_truncated_rpm_row_invalidates_the_whole_listing() {
        for row in [
            "openssl-3.0-2.src.rpm\topenssl-libs\t1\t3.0\t2",
            "openssl-3.0-2.src.rpm\topenssl-libs\t1\t3.0\n",
            "openssl-3.0-2.src.rpm\topenssl-libs\t?\t3.0\t2\n",
            "openssl-3.0-2.src.rpm\t\t0\t3.0\t2\n",
            "openssl--2.src.rpm\topenssl-libs\t0\t3.0\t2\n",
            "openssl-1:3.0-2.src.rpm\topenssl-libs\t1\t3.0\t2\n",
            "bad-source\topenssl-libs\t0\t3.0\t2\n",
            "(none)\topenssl-libs\t0\t3.0\t2\n",
            "(none)\tgpg-pubkey\t0\t3228467c\t\n",
            "garbage\n",
        ] {
            assert!(parse_rpm_packages(&format!("{RPM_OPENSSL}{row}"), None).is_err(), "{row:?}");
        }
    }

    #[test]
    fn source_package_cap_applies_after_merging_and_never_sends_a_prefix() {
        let mut listing = String::new();
        for i in 0..MAX_REPORTED_PACKAGES {
            listing.push_str(&format!("installed\tsource-{i}\t1\tbinary-{i}\n"));
        }
        listing.push_str("installed\tsource-0\t1\tanother-binary\n");
        let pending = HashSet::from(["another-binary"]);
        let at_cap = parse_dpkg_packages(&listing, Some(&pending)).unwrap();
        assert_eq!(at_cap.len(), MAX_REPORTED_PACKAGES);
        assert_eq!(at_cap[0].update_available, Some(true));
        // Another version of the same source is a distinct package.
        listing.push_str("installed\tsource-0\t2\tanother-binary\n");
        assert!(parse_dpkg_packages(&listing, Some(&pending)).is_err());
    }

    #[test]
    fn package_fields_exceeding_the_servers_limits_invalidate_the_inventory_only() {
        let long_name = "a".repeat(256);
        let long_version = "1".repeat(129);
        assert!(parse_dpkg_packages(&format!("installed\t{long_name}\t1\tbinary\n"), None).is_err());
        assert!(parse_dpkg_packages(&format!("installed\tsource\t{long_version}\tbinary\n"), None).is_err());
    }

    #[test]
    fn alpine_uses_the_installed_origin_and_revision_without_claiming_update_status() {
        let db = concat!(
            "P:libcrypto3\nV:3.3.2-r4\nA:x86_64\no:openssl\nF:usr/lib\nR:libcrypto.so.3\n\n",
            "P:libssl3\nV:3.3.2-r4\no:openssl\n\n",
        );
        let packages = parse_apk_packages(db.as_bytes()).unwrap();
        assert_eq!(packages.len(), 1);
        assert_eq!(packages[0].name, "openssl");
        assert_eq!(packages[0].source, "apk");
        assert_eq!(packages[0].version, "3.3.2-r4");
        assert_eq!(packages[0].update_available, None);
    }

    #[test]
    fn alpine_rejects_an_unknown_or_partial_database() {
        assert!(parse_apk_packages(&b""[..]).is_err());
        for record in [
            "P:libssl3\nV:3.3.2-r4\no:openssl\n",
            "P:libssl3\nV:3.3.2-r4\n\n",
            "P:libssl3\nV:3.3.2-r4\no:openssl\no:other\n\n",
            "unrecognised\n\n",
        ] {
            let db = format!("P:busybox\nV:1.36.1-r29\no:busybox\n\n{record}");
            assert!(parse_apk_packages(db.as_bytes()).is_err(), "{record:?}");
        }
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
    fn flatpak_scan_status_distinguishes_empty_missing_version_and_malformed_rows() {
        let valid = |text: &str| flatpak_listing_complete(text, parse_flatpak_list(text, None).len());
        assert!(valid(""));
        assert!(valid("Browser\torg.example.Browser\nTool\torg.example.Tool\t1.2\n"));
        assert!(!valid("Browser\torg.example.Browser\nlost-id\n"));
        assert!(!valid("Browser\t\t1.2\n"));
        assert!(!valid("Bad\torg.example.Bad\t1\tunexpected\n"));
    }

    #[test]
    fn snap_scan_status_requires_a_complete_installed_table() {
        let valid = |text: &str| snap_listing_complete(text, parse_snap_table(text).len());
        assert!(valid("Name  Version  Rev  Tracking\nexample  1.2  123  stable\n"));
        assert!(valid("No snaps are installed yet. Try 'snap install hello-world'.\n"));
        assert!(!valid("Name Version Rev\nexample 1.2\n"));
        assert!(!valid("Name Version Rev\nexample 1.2 12\nexample 1.2 13\n"));
        assert!(!valid("All snaps up to date.\n"));
        assert!(!valid(""));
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
