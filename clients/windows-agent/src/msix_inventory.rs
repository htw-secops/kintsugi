//! MSIX/AppX applications in the inventory (IP-1179).
//!
//! **Nothing else in the inventory sees a Store or MSIX app that is not Microsoft's own.** Such an app has no
//! uninstall-registry entry, so [`crate::system_info::scan_installed_programs`] never reads it, and `winget list` run
//! as SYSTEM, as this service runs it, lists only SYSTEM's own packages. On a Windows 11 26H2 test PC the ChatGPT
//! desktop app (package `OpenAI.Codex`) installed for one user, and then provisioned for every user, was missing from
//! the SYSTEM `winget list` both times, while `Get-AppxPackage -AllUsers` saw it. So a Prohibited title for it read
//! compliant on a PC that had it: a check that always goes green. The Microsoft Store row
//! ([`crate::system_info::scan_microsoft_store`], IP-940) solved the same blindness for one package; this does it for
//! every third-party one.
//!
//! **What is reported.** One row per package name (`OpenAI.Codex`, `SpotifyAB.SpotifyMusic`), the part of the package
//! full name before its version, which the publisher chose and Windows does not translate. A display name would read
//! nicer but is often an `ms-resource:` reference that only the package's own resources can resolve, and a plain name
//! such as "ChatGPT" would collide with a browser web app's uninstall entry of the same name. Read from two places:
//! `Get-AppxPackage -AllUsers` for packages some user has installed, and the provisioned list
//! (`AppxAllUserStore\Applications`, the key [`crate::system_info::appx_package_names`] also reads) for packages every
//! new user gets. The registry key is read rather than `Get-AppxProvisionedPackage`, which goes through DISM and costs
//! seconds at every hourly check-in. Left out: Microsoft's own packages (publisher ids `8wekyb3d8bbwe` and
//! `cw5n1h2txyewy`: the inbox apps, dozens on every PC, and Teams and the Store, which already have rows), frameworks,
//! resource packages, `System`-signed packages, and packages staged but installed for nobody.
//!
//! **Never patched.** No `application_identifier`, deliberately, like the Store row: `is_patchable` needs one, and a
//! SYSTEM script cannot update a per-user MSIX package anyway (the 0x80070057 failures of IP-1170). A package no user
//! has as a provisioned copy is sent with `perUserOnly: true`. The rows exist so that software titles can detect them,
//! by name or by a "detect as" prefix, and so that the Applications screen shows what is on the PC.
//!
//! **Best effort, like the Store row.** A query that fails or does not finish reports no MSIX rows that hour, and is
//! logged; the rest of the inventory is unaffected. A name another source already reported is left to that source
//! (`service::collect_installed_applications`), so one application never arrives as two rows of one name.
//!
//! A separate, reporting-only extension binds already reported names to Store or System signed
//! package families. It includes other installed user versions and frameworks already reported by winget.
//! No package account, certificate subject, file path or command is sent. Failure leaves the Store
//! portion explicitly incomplete.

use std::collections::{BTreeMap, HashMap};

use crate::system_info::InstalledApp;

/// The query. Lines out: `INSTALLED<TAB><name><TAB><version><TAB><publisher id>` for a package at least one user has
/// installed, `PROVISIONED<TAB><full name>` for every provisioned package that is not a framework or resource package,
/// then `DONE`. The provisioned list is registry key names, which carry no "is a framework" flag, so the script leaves
/// out every name Windows lists as a framework or resource package (`-PackageTypeFilter Framework, Resource`: a
/// provisioned package is staged, so `-AllUsers` lists it even when no user has it yet), and [`split_full_name`] refuses
/// a resource-shaped name again (Roman's review of #357). Without `DONE` the output was
/// cut short and none of it is used. Windows PowerShell 5.1, as SYSTEM.
pub const MSIX_SCRIPT: &str = r#"
$ErrorActionPreference = 'Stop'
function Write-InstalledFamily($p) {
    if ($p.IsResourcePackage -or ("$($p.SignatureKind)" -notin @('Store','System'))) { return }
    if (-not @($p.PackageUserInformation | Where-Object { "$($_.InstallState)" -eq 'Installed' }).Count) { return }
    Write-Output ("FAMILY`t{0}`t{1}" -f $p.PackageFamilyName, $p.Version)
}
foreach ($p in @(Get-AppxPackage -AllUsers -PackageTypeFilter Main)) {
    Write-InstalledFamily $p
    if ($p.IsFramework -or $p.IsResourcePackage -or ("$($p.SignatureKind)" -eq 'System')) { continue }
    $users = @($p.PackageUserInformation | Where-Object { "$($_.InstallState)" -eq 'Installed' }).Count
    if ($users -eq 0) { continue }
    Write-Output ("INSTALLED`t{0}`t{1}`t{2}" -f $p.Name, $p.Version, $p.PublisherId)
}
$notApps = @{}
foreach ($p in @(Get-AppxPackage -AllUsers -PackageTypeFilter Framework, Resource)) {
    $notApps[$p.PackageFullName] = $true
    if ($p.IsFramework) { Write-InstalledFamily $p }
}
$key = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Appx\AppxAllUserStore\Applications'
if (Test-Path -LiteralPath $key) {
    foreach ($k in @(Get-ChildItem -LiteralPath $key)) {
        if ($notApps.ContainsKey($k.PSChildName)) {
            Write-Output ("FAMILY_PROVISIONED`t" + $k.PSChildName)
            continue
        }
        Write-Output ("PROVISIONED`t" + $k.PSChildName)
    }
}
Write-Output 'DONE'
"#;

/// Generous for one AppX query and one registry read; a hung one is killed rather than holding up the check-in.
const MSIX_BUDGET: std::time::Duration = std::time::Duration::from_secs(120);

/// Publisher ids of Microsoft's own packages: `8wekyb3d8bbwe` (Microsoft Corporation, the Store and inbox apps) and
/// `cw5n1h2txyewy` (Windows' system apps). Left out, see the module docs.
const MICROSOFT_PUBLISHER_IDS: [&str; 2] = ["8wekyb3d8bbwe", "cw5n1h2txyewy"];

/// The MSIX/AppX applications on this PC, for the inventory. Empty when the query fails, which is logged.
///
/// It runs inside every inventory collection, so on the hourly check-in and after each patch's version re-read. How long
/// it took is logged, so a PC where it is slow shows in that PC's own log (Roman's review of #357: on the test PC, warm,
/// the query and its tests finished in under two seconds).
pub fn scan() -> (Vec<InstalledApp>, Option<Families>) {
    let started = std::time::Instant::now();
    match crate::os_update::run_powershell_within(MSIX_SCRIPT, MSIX_BUDGET) {
        Ok(output) if output.status.success() => {
            let text = String::from_utf8_lossy(&output.stdout);
            match parse(&text) {
                Some(apps) => {
                    crate::logging::info(&format!(
                        "listed {} MSIX application(s) in {:.1}s",
                        apps.len(),
                        started.elapsed().as_secs_f64()
                    ));
                    (apps, Families::parse(&text))
                }
                None => {
                    crate::logging::warn("could not list the MSIX applications: the query's output was cut short");
                    (Vec::new(), None)
                }
            }
        }
        Ok(output) => {
            crate::logging::warn(&format!(
                "could not list the MSIX applications: PowerShell exited with {}: {}",
                output.status,
                String::from_utf8_lossy(&output.stderr).trim()
            ));
            (Vec::new(), None)
        }
        Err(err) => {
            crate::logging::warn(&format!("could not run PowerShell to list the MSIX applications: {err:#}"));
            (Vec::new(), None)
        }
    }
}

#[derive(Debug, Default, serde::Serialize)]
pub struct WindowsPackageInventory {
    pub complete: bool,
    families: Vec<PackageFamily>,
    /// Other versions installed for a user under the same signed package name.
    /// No change to the primary version, its scope, or its upgrade identifier.
    /// On a complete scan, [] distinguishes an observed absence from an older agent.
    #[serde(rename = "signedUserCopies")]
    signed_user_copies: Vec<PackageFamily>,
    /// A linked WinGet id must not restore evidence rejected for this primary row.
    #[serde(rename = "disputedTitles", skip_serializing_if = "Vec::is_empty")]
    disputed_titles: Vec<String>,
    /// Only product codes already present in this inventory and independently
    /// matched to the machine's Windows Installer registration.
    #[serde(rename = "installerCodes", skip_serializing_if = "Vec::is_empty")]
    pub installer_codes: Vec<String>,
}

#[derive(Debug, serde::Serialize)]
#[serde(rename_all = "camelCase")]
struct PackageFamily {
    name: String,
    version: String,
    per_user: bool,
    family: String,
}

/// Keep the Windows package name and publisher id together. Do not pick one
/// publisher when two families use the same name, even at different versions.
#[derive(Default)]
pub struct Families {
    // Every version here has a signed installation for a user. The flag records
    // whether this exact family and version was also found in provisioning.
    by_name: BTreeMap<String, Option<(String, BTreeMap<String, bool>)>>,
}

impl Families {
    pub(crate) fn parse(output: &str) -> Option<Self> {
        if output.lines().last()?.trim() != "DONE" { return None; }
        let mut result = Self::default();
        for line in output.lines().filter_map(|line| line.strip_prefix("FAMILY\t")) {
            let (family, version) = line.split_once('\t')?;
            let (name, publisher) = family.split_once('_')?;
            if !(3..=50).contains(&name.len()) ||
                !name.bytes().all(|b| b.is_ascii_alphanumeric() || b".-".contains(&b)) ||
                publisher.len() != 13 ||
                !publisher.bytes().all(|b| b"0123456789abcdefghjkmnpqrstvwxyz".contains(&b.to_ascii_lowercase())) ||
                !canonical_version(version) {
                return None;
            }
            let key = name.to_ascii_lowercase();
            let entry = result.by_name.entry(key).or_insert_with(|| Some((family.to_owned(), Default::default())));
            if let Some((seen, versions)) = entry {
                if family.eq_ignore_ascii_case(seen) {
                    versions.insert(version.to_owned(), false);
                } else {
                    *entry = None;
                }
            }
        }
        // Keep framework scope separate from the primary inventory reducer.
        // Provisioning alone never supplies a signature or an installed copy.
        for full in output.lines().filter_map(|line| line.strip_prefix("PROVISIONED\t")
            .or_else(|| line.strip_prefix("FAMILY_PROVISIONED\t"))) {
            let Some((name, version, publisher)) = split_full_name(full) else { continue };
            let Some(row) = result.by_name.get_mut(&name.to_ascii_lowercase()) else { continue };
            if let Some((family, versions)) = row {
                if !family.eq_ignore_ascii_case(&format!("{name}_{publisher}")) {
                    *row = None;
                } else if let Some(provisioned) = versions.get_mut(version) {
                    *provisioned = true;
                }
            }
        }
        Some(result)
    }

    pub fn bind(&self, apps: &[InstalledApp]) -> WindowsPackageInventory {
        let mut result = WindowsPackageInventory { complete: true, ..Default::default() };
        let mut primary = std::collections::HashSet::new();
        let mut overflow = false;
        for app in apps {
            // Match the server's first row per name. An additional version cannot
            // provide evidence about the primary copy, even for the same package.
            if !primary.insert(app.name.trim().to_lowercase()) { continue; }
            let store = app.name == crate::system_info::MICROSOFT_STORE_NAME;
            let key = if store { "microsoft.windowsstore".to_owned() } else { app.name.to_ascii_lowercase() };
            let Some(row) = self.by_name.get(&key) else { continue };
            // A registry program can share a display name with an unrelated
            // package. Neither can certify that an earlier user copy is gone.
            if app.application_identifier.is_some() && app.package_manager.as_deref() != Some(crate::system_info::WINGET_NAME) {
                result.complete = false;
                continue;
            }
            if result.families.len() + result.disputed_titles.len() == 512 { return WindowsPackageInventory::default(); }
            let per_user = app.per_user_only.unwrap_or(false);
            // WinGet can enumerate a different build from the one a signed-in or
            // signed-out user has installed. Only FAMILY supplied these versions.
            // PROVISIONED cannot introduce a copy and a second publisher vetoes all.
            if let Some((family, versions)) = row {
                if !compatible_family(app, family) && versions.keys().any(|v| v != &app.version) {
                    result.complete = false;
                } else if !overflow {
                    for version in versions.keys().filter(|v| **v != app.version) {
                        if result.signed_user_copies.len() == 512 {
                            result.signed_user_copies.clear();
                            result.complete = false;
                            overflow = true;
                            break;
                        }
                        result.signed_user_copies.push(PackageFamily {
                            name: app.name.clone(), version: version.clone(), per_user: true, family: family.clone(),
                        });
                    }
                }
            }
            // WinGet drops the upgrade id for names in AppxAllUserStore. The
            // same key can establish provisioning without contradicting the
            // signed user install. Never use provisioning alone as user proof.
            let withheld_by_winget = app.application_identifier.is_none() &&
                app.package_manager.as_deref() == Some(crate::system_info::WINGET_NAME);
            let binding = row.as_ref().filter(|(family, versions)| {
                let Some(&provisioned) = versions.get(&app.version) else { return false };
                let scope_matches = if per_user { !provisioned || withheld_by_winget } else { provisioned };
                scope_matches && (!store || family.eq_ignore_ascii_case("Microsoft.WindowsStore_8wekyb3d8bbwe"))
            });
            let Some((family, _)) = binding else {
                result.complete = false;
                result.disputed_titles.push(app.name.clone());
                continue;
            };
            result.families.push(PackageFamily {
                name: app.name.clone(),
                version: app.version.clone(),
                per_user,
                family: family.clone(),
            });
        }
        result
    }
}

fn canonical_version(version: &str) -> bool {
    version.split('.').count() == 4 && version.split('.').all(|part| {
        (part.len() == 1 || !part.starts_with('0')) &&
            part.bytes().all(|b| b.is_ascii_digit()) && part.parse::<u16>().is_ok()
    })
}

fn compatible_family(app: &InstalledApp, family: &str) -> bool {
    if !canonical_version(&app.version) { return false; }
    if app.name == crate::system_info::MICROSOFT_STORE_NAME && !family.eq_ignore_ascii_case("Microsoft.WindowsStore_8wekyb3d8bbwe") {
        return false;
    }
    if app.package_manager.as_deref().is_some_and(|manager| manager != crate::system_info::WINGET_NAME) {
        return false;
    }
    // A full package id is an independent publisher claim. A clipped column
    // or an id for another release cannot corroborate this set of copies.
    let Some(id) = app.application_identifier.as_deref() else { return true };
    if id.len() > 102 || !id.get(..5).is_some_and(|prefix| prefix.eq_ignore_ascii_case("MSIX\\")) { return false; }
    let parts: Vec<_> = id[5..].split('_').collect();
    matches!(parts.as_slice(), [name, version, "x86" | "x64" | "arm" | "arm64" | "neutral", "", publisher]
        if *version == app.version && family.eq_ignore_ascii_case(&format!("{name}_{publisher}")))
}

/// One package name's row as it is built up: the lowest version seen and whether any copy is provisioned.
struct Seen {
    name: String,
    version: String,
    provisioned: bool,
}

/// Parses [`MSIX_SCRIPT`]'s output into rows, in first-seen order. `None` when the `DONE` line is missing.
///
/// One row per package name (case-insensitive), at the **lowest** version among every user's copy and the
/// provisioned one, for the reason `keep_one_per_name` gives: a copy left behind is the one that matters to a patch
/// and vulnerability tool. Provisioned anywhere means not per-user only.
pub fn parse(stdout: &str) -> Option<Vec<InstalledApp>> {
    let mut done = false;
    let mut order: Vec<String> = Vec::new();
    let mut seen: HashMap<String, Seen> = HashMap::new();

    let mut add = |name: &str, version: &str, publisher_id: &str, provisioned: bool| {
        let name = name.trim();
        let version = version.trim();
        if name.is_empty() || version.is_empty() || is_microsofts(publisher_id) {
            return;
        }
        let key = name.to_lowercase();
        match seen.get_mut(&key) {
            Some(held) => {
                if version_is_lower(version, &held.version) {
                    held.version = version.to_string();
                }
                held.provisioned |= provisioned;
            }
            None => {
                order.push(key.clone());
                seen.insert(key, Seen { name: name.to_string(), version: version.to_string(), provisioned });
            }
        }
    };

    for line in stdout.lines() {
        let line = line.trim_end_matches('\r');
        if line.trim() == "DONE" {
            done = true;
            continue;
        }
        let fields: Vec<&str> = line.split('\t').collect();
        match fields.as_slice() {
            ["INSTALLED", name, version, publisher_id] => add(name, version, publisher_id, false),
            ["PROVISIONED", full_name] => {
                if let Some((name, version, publisher_id)) = split_full_name(full_name) {
                    add(name, version, publisher_id, true);
                }
            }
            _ => {}
        }
    }

    if !done {
        return None;
    }
    Some(
        order
            .into_iter()
            .filter_map(|key| seen.remove(&key))
            .map(|row| InstalledApp {
                name: row.name,
                version: row.version,
                package_manager: None,
                application_identifier: None,
                available_version: None,
                update_available: None,
                per_user_only: (!row.provisioned).then_some(true),
            })
            .collect(),
    )
}

/// A package full name's name, version and publisher id: `<name>_<version>_<arch>_<resource>_<publisher id>`. `None`
/// for anything not shaped like one, and for a **resource package**, whose resource part names what it holds
/// (`split.scale-125`, `split.language-fr`). Only an empty resource part (a plain package) or `~` (a bundle, as
/// `OpenAI.ChatGPT-Desktop_2026.709.1617.0_neutral_~_2p2nqsd0c76g0` is) is an application. A framework's name is shaped
/// like an application's, so the script leaves those out by what Windows says they are.
fn split_full_name(full_name: &str) -> Option<(&str, &str, &str)> {
    let parts: Vec<&str> = full_name.trim().split('_').collect();
    match parts.as_slice() {
        [name, version, arch, resource, publisher_id]
            if !name.is_empty()
                && !version.is_empty()
                && !arch.is_empty()
                && !publisher_id.is_empty()
                && (resource.is_empty() || *resource == "~") =>
        {
            Some((name, version, publisher_id))
        }
        _ => None,
    }
}

fn is_microsofts(publisher_id: &str) -> bool {
    MICROSOFT_PUBLISHER_IDS.iter().any(|id| id.eq_ignore_ascii_case(publisher_id.trim()))
}

/// Whether `candidate` is a lower dotted version than `current`. MSIX versions are always four numbers, so a part
/// that does not parse counts as 0.
fn version_is_lower(candidate: &str, current: &str) -> bool {
    let parse = |v: &str| v.split('.').map(|p| p.trim().parse::<u64>().unwrap_or(0)).collect::<Vec<_>>();
    let (a, b) = (parse(candidate), parse(current));
    for i in 0..a.len().max(b.len()) {
        let (x, y) = (a.get(i).copied().unwrap_or(0), b.get(i).copied().unwrap_or(0));
        if x != y {
            return x < y;
        }
    }
    false
}

#[cfg(test)]
mod tests {
    use super::*;

    fn row<'a>(apps: &'a [InstalledApp], name: &str) -> &'a InstalledApp {
        apps.iter().find(|app| app.name == name).unwrap_or_else(|| panic!("no row named {name}"))
    }

    #[test]
    fn signed_families_only_describe_the_reported_copy_without_granting_it_an_id() {
        let text = "INSTALLED\tExample.App\t1.2.3.4\tabcd1234efg56\r\n\
                    FAMILY\tExample.App_abcd1234efg56\t1.2.3.4\r\n\
                    FAMILY\tMicrosoft.Runtime_8wekyb3d8bbwe\t2.0.0.0\r\nDONE\r\n";
        let mut apps = parse(text).unwrap();
        let families = Families::parse(text).unwrap();
        let result = families.bind(&apps);
        assert!(result.complete);
        assert_eq!(serde_json::to_value(&result).unwrap(), serde_json::json!({
            "complete":true, "signedUserCopies":[],
            "families":[{"name":"Example.App","version":"1.2.3.4","perUser":true,"family":"Example.App_abcd1234efg56"}]
        }));
        assert_eq!(apps.len(), 1);
        assert_eq!(apps[0].application_identifier, None);
        let second = apps[0].clone();
        apps[0].version = "1.2.3.5".into();
        apps.push(second);
        assert!(families.bind(&apps).families.is_empty());
        apps[0].version = "1.2.3.4".into();
        apps[0].application_identifier = Some("uninstall-key".into());
        let collision = families.bind(&apps);
        assert!(collision.families.is_empty());
        assert!(collision.signed_user_copies.is_empty());
        assert!(!collision.complete);
    }

    #[test]
    fn signed_user_versions_do_not_disappear_when_winget_lists_a_different_version() {
        let mut primary = parse("PROVISIONED\tExample.Runtime_3.0.0.0_x64__1111111111111\nDONE").unwrap();
        primary[0].package_manager = Some(crate::system_info::WINGET_NAME.into());
        primary[0].per_user_only = Some(true);
        let observations = "FAMILY\tExample.Runtime_1111111111111\t2.0.0.0\n\
            FAMILY\tExample.Runtime_1111111111111\t1.0.0.0\n\
            FAMILY\tExample.Runtime_1111111111111\t2.0.0.0\n\
            FAMILY\tUnrelated.App_1111111111111\t2.0.0.0\n\
            PROVISIONED\tExample.Runtime_3.0.0.0_x64__1111111111111\nDONE";
        let signed = Families::parse(observations).unwrap();
        let report = serde_json::to_value(signed.bind(&primary)).unwrap();
        assert_eq!(report, serde_json::json!({
            "complete":false, "families":[], "disputedTitles":["Example.Runtime"],
            "signedUserCopies":[
                {"name":"Example.Runtime","version":"1.0.0.0","family":"Example.Runtime_1111111111111","perUser":true},
                {"name":"Example.Runtime","version":"2.0.0.0","family":"Example.Runtime_1111111111111","perUser":true}
            ]
        }));
        assert_eq!(primary[0].version, "3.0.0.0");
        assert!(primary[0].application_identifier.is_none());
        // A matching primary version does not absorb the second signed version.
        primary[0].version = "2.0.0.0".into();
        let bound = serde_json::to_value(signed.bind(&primary)).unwrap();
        assert_eq!(bound["families"][0]["version"], "2.0.0.0");
        assert_eq!(bound["signedUserCopies"].as_array().unwrap().len(), 1);
        assert_eq!(bound["signedUserCopies"][0]["version"], "1.0.0.0");
    }

    #[test]
    fn other_versions_require_an_installed_user_and_a_compatible_primary_identity() {
        let mut apps = parse("PROVISIONED\tExample.App_3.0.0.0_x64__1111111111111\nDONE").unwrap();
        let observations = "FAMILY\tExample.App_1111111111111\t1.0.0.0\n\
            PROVISIONED\tExample.App_2.0.0.0_x64__1111111111111\n";
        let scan = Families::parse(&format!("{observations}DONE")).unwrap();
        let other = scan.bind(&apps);
        assert_eq!(other.signed_user_copies.len(), 1);
        assert_eq!(other.signed_user_copies[0].version, "1.0.0.0");
        assert!(other.signed_user_copies[0].per_user);
        assert!(scan.bind(&[]).signed_user_copies.is_empty());
        for conflict in ["FAMILY\tExample.App_2222222222222\t4.0.0.0",
            "PROVISIONED\tExample.App_3.0.0.0_x64__2222222222222"] {
            let input = format!("{observations}{conflict}\nDONE");
            assert!(Families::parse(&input).unwrap().bind(&apps).signed_user_copies.is_empty());
        }
        apps[0].package_manager = Some("Other".into());
        assert!(scan.bind(&apps).signed_user_copies.is_empty());
        apps[0].package_manager = Some(crate::system_info::WINGET_NAME.into());
        for (id, expected) in [
            (r"MSIX\EXAMPLE.App_3.0.0.0_arm64__1111111111111", 1),
            (r"MSIX\Example.App_2.0.0.0_arm64__1111111111111", 0),
            (r"MSIX\Example.App_3.0.0.0_x64__2222222222222", 0),
            (r"MSIX\Example.App_3.0.0.0_x64_en-US_1111111111111", 0),
            (r"MSIX\Example.App_3.0.0.0_x64__11111111…", 0),
            ("Unrelated.Program", 0),
        ] {
            apps[0].application_identifier = Some(id.into());
            assert_eq!(scan.bind(&apps).signed_user_copies.len(), expected, "{id}");
        }
        apps[0].application_identifier = None;
        apps[0].version = "01.0.0.0".into();
        assert!(scan.bind(&apps).signed_user_copies.is_empty());
    }

    #[test]
    fn overflowing_the_user_version_limit_keeps_the_primary_and_no_partial_list() {
        let apps = parse("INSTALLED\tExample.App\t1.0.0.0\t1111111111111\nDONE").unwrap();
        for end in [512, 513] {
            let mut text = String::new();
            for n in 0..=end {
                text.push_str(&format!("FAMILY\tExample.App_1111111111111\t1.0.0.{n}\n"));
            }
            text.push_str("DONE");
            let report = Families::parse(&text).unwrap().bind(&apps);
            assert_eq!(report.complete, end == 512);
            assert_eq!(report.families.len(), 1);
            assert_eq!(report.signed_user_copies.len(), if end == 512 { 512 } else { 0 });
        }
    }

    #[test]
    fn provisioning_must_match_the_signed_version_and_publisher_of_the_primary_copy() {
        for (provisioned, accepted) in [
            ("example.app_1.0.0.0_neutral_~_abcd1234efg56", true),
            ("Example.App_2.0.0.0_x64__abcd1234efg56", false),
            ("Example.App_1.0.0.0_x64__2222222222222", false),
        ] {
            let output = format!("INSTALLED\tExample.App\t1.0.0.0\tabcd1234efg56\n\
                FAMILY\tExample.App_abcd1234efg56\t1.0.0.0\nPROVISIONED\t{provisioned}\nDONE");
            let apps = parse(&output).unwrap();
            assert_eq!(apps[0].version, "1.0.0.0");
            assert_eq!(apps[0].per_user_only, None, "the ordinary inventory reducer stays unchanged");
            let bound = Families::parse(&output).unwrap().bind(&apps);
            assert_eq!(bound.complete, accepted);
            assert_eq!(bound.families.len(), if accepted { 1 } else { 0 });
            if accepted {
                assert!(!bound.families[0].per_user);
                assert!(bound.disputed_titles.is_empty());
            } else {
                assert_eq!(serde_json::to_value(&bound).unwrap(), serde_json::json!({
                    "complete":false, "families":[], "signedUserCopies":[], "disputedTitles":["Example.App"]
                }));
            }
        }
    }

    #[test]
    fn a_framework_can_only_bind_to_the_exact_reported_winget_scope() {
        let family = "FAMILY\tExample.Runtime_1111111111111\t1.0.0.0\n";
        let provisioned = "FAMILY_PROVISIONED\tExample.Runtime_1.0.0.0_x64__1111111111111\n";
        let text = format!("{family}{provisioned}DONE");
        assert!(parse(&text).unwrap().is_empty(), "no new inventory rows for frameworks");
        let mut apps = parse("PROVISIONED\tExample.Runtime_1.0.0.0_x64__1111111111111\nDONE").unwrap();
        apps[0].package_manager = Some(crate::system_info::WINGET_NAME.into());
        apps[0].application_identifier = Some(r"MSIX\Example.Runtime_1.0.0.0_x64__1111111111111".into());
        let machine = Families::parse(&text).unwrap();
        assert_eq!(machine.bind(&apps).families.len(), 1);
        let user = Families::parse(&format!("{family}DONE")).unwrap();
        assert!(user.bind(&apps).families.is_empty());
        apps[0].per_user_only = Some(true);
        assert!(machine.bind(&apps).families.is_empty());
        assert!(user.bind(&apps).families[0].per_user);
    }

    #[test]
    fn missing_conflicting_and_malformed_family_identity_never_supply_evidence() {
        let apps = parse("INSTALLED\tExample.App\t1.2.3.4\tabcd1234efg56\nDONE\n").unwrap();
        let family = "FAMILY\tExample.App_abcd1234efg56\t1.2.3.4\n";
        assert!(Families::parse(family).is_none());
        for invalid in ["path\\file", "user@example.org", "test_S-1-5-21", "App_bad", "App_1111111111111\textra"] {
            assert!(Families::parse(&format!("FAMILY\t{invalid}\t1.2.3.4\nDONE")).is_none());
        }
        for invalid in ["1.0", "-1.0.0.0", "1.2.65536.4", "1.2.3.beta", "1.02.3.4"] {
            assert!(Families::parse(&format!("FAMILY\tExample.App_abcd1234efg56\t{invalid}\nDONE")).is_none());
        }
        let text = format!("{family}FAMILY\texample.app_8wekyb3d8bbwe\t1.2.3.5\nDONE");
        let conflict = Families::parse(&text).unwrap().bind(&apps);
        assert!(!conflict.complete);
        assert!(conflict.families.is_empty());
        assert!(Families::parse("DONE").unwrap().bind(&[]).complete);
        assert!(!WindowsPackageInventory::default().complete);
    }

    #[test]
    fn a_package_one_user_installed_is_reported_per_user_only_and_unpatchable() {
        let apps = parse("INSTALLED\tOpenAI.Codex\t26.1201.5006.0\t2p2nqsd0c76g0\r\nDONE\r\n").unwrap();
        assert_eq!(apps.len(), 1);
        let app = &apps[0];
        assert_eq!(app.name, "OpenAI.Codex");
        assert_eq!(app.version, "26.1201.5006.0");
        assert_eq!(app.per_user_only, Some(true));
        assert_eq!(app.application_identifier, None, "an identifier would make the row patchable");
        assert_eq!(app.package_manager, None);
        assert_eq!(app.update_available, None);
    }

    #[test]
    fn a_provisioned_package_is_reported_even_when_no_user_has_it_yet() {
        let apps = parse("PROVISIONED\tOpenAI.Codex_26.1201.5006.0_x64__2p2nqsd0c76g0\nDONE\n").unwrap();
        assert_eq!(apps.len(), 1);
        assert_eq!(apps[0].name, "OpenAI.Codex");
        assert_eq!(apps[0].version, "26.1201.5006.0");
        assert_eq!(apps[0].per_user_only, None, "provisioned is every user's, not one person's");
    }

    #[test]
    fn installed_and_provisioned_is_one_row_that_is_not_per_user_only() {
        let apps = parse(
            "INSTALLED\tOpenAI.Codex\t26.1201.5006.0\t2p2nqsd0c76g0\n\
             PROVISIONED\tOpenAI.Codex_26.1201.5006.0_x64__2p2nqsd0c76g0\n\
             DONE\n",
        )
        .unwrap();
        assert_eq!(apps.len(), 1);
        assert_eq!(apps[0].per_user_only, None);
    }

    #[test]
    fn the_lowest_version_of_a_package_is_kept() {
        let apps = parse(
            "INSTALLED\tOpenAI.Codex\t26.1201.5006.0\t2p2nqsd0c76g0\n\
             INSTALLED\tOpenAI.Codex\t26.927.100.0\t2p2nqsd0c76g0\n\
             INSTALLED\topenai.codex\t26.1210.1.0\t2p2nqsd0c76g0\n\
             DONE\n",
        )
        .unwrap();
        assert_eq!(apps.len(), 1);
        assert_eq!(row(&apps, "OpenAI.Codex").version, "26.927.100.0");
    }

    #[test]
    fn microsofts_own_packages_are_left_out() {
        let apps = parse(
            "INSTALLED\tMicrosoft.WindowsCalculator\t11.2508.4.0\t8wekyb3d8bbwe\n\
             INSTALLED\tMicrosoft.Windows.ShellExperienceHost\t10.0.26300.1\tcw5n1h2txyewy\n\
             PROVISIONED\tMicrosoft.WindowsStore_22509.1401.4.0_x64__8wekyb3d8bbwe\n\
             PROVISIONED\tMSTeams_26304.1207.5384.858_x64__8WEKYB3D8BBWE\n\
             INSTALLED\tSpotifyAB.SpotifyMusic\t1.270.497.0\tzpdnekdrzrea0\n\
             DONE\n",
        )
        .unwrap();
        let names: Vec<&str> = apps.iter().map(|app| app.name.as_str()).collect();
        assert_eq!(names, ["SpotifyAB.SpotifyMusic"]);
    }

    #[test]
    fn output_cut_short_is_not_read_as_nothing_installed() {
        assert!(parse("INSTALLED\tOpenAI.Codex\t26.1201.5006.0\t2p2nqsd0c76g0\n").is_none());
        assert!(parse("").is_none());
        assert_eq!(parse("DONE\n").unwrap().len(), 0);
    }

    #[test]
    fn malformed_lines_are_skipped() {
        let apps = parse(
            "WARNING: something\n\
             INSTALLED\tOnlyName\n\
             INSTALLED\t\t1.0.0.0\tabc\n\
             PROVISIONED\tNotAFullName\n\
             PROVISIONED\tName_1.0.0.0_x64\n\
             PROVISIONED\tOpenAI.ChatGPT-Desktop_2026.709.1617.0_neutral_~_2p2nqsd0c76g0\n\
             DONE\n",
        )
        .unwrap();
        let names: Vec<&str> = apps.iter().map(|app| app.name.as_str()).collect();
        assert_eq!(names, ["OpenAI.ChatGPT-Desktop"]);
        assert_eq!(apps[0].version, "2026.709.1617.0");
    }

    /// Roman's review of #357: a provisioned resource package's full name names what it holds, and is not an
    /// application. Real shapes: a resource split of an app, a language pack, and a bundle (`~`) beside a plain package,
    /// which are both applications.
    #[test]
    fn a_provisioned_resource_package_is_not_an_application_but_a_bundle_is() {
        let apps = parse(
            "PROVISIONED\tExample.App_1.2.3.0_neutral_split.scale-125_abcdefghijk12\n\
             PROVISIONED\tExample.App_1.2.3.0_neutral_split.language-fr_abcdefghijk12\n\
             PROVISIONED\tOpenAI.ChatGPT-Desktop_2026.709.1617.0_neutral_~_2p2nqsd0c76g0\n\
             PROVISIONED\tOpenAI.Codex_26.1201.5006.0_x64__2p2nqsd0c76g0\n\
             DONE\n",
        )
        .unwrap();
        let names: Vec<&str> = apps.iter().map(|app| app.name.as_str()).collect();
        assert_eq!(names, ["OpenAI.ChatGPT-Desktop", "OpenAI.Codex"]);
    }

    #[test]
    fn the_script_leaves_frameworks_and_resources_out_of_the_provisioned_list() {
        // A framework's full name looks like an application's, so this is the script's job, by Windows' own answer.
        assert!(MSIX_SCRIPT.contains("-PackageTypeFilter Framework, Resource"));
        assert!(MSIX_SCRIPT.contains("$notApps.ContainsKey($k.PSChildName)"));
    }

    #[test]
    fn first_seen_order_is_kept() {
        let apps = parse(
            "INSTALLED\tB.App\t1.0.0.0\tpub\n\
             INSTALLED\tA.App\t1.0.0.0\tpub\n\
             PROVISIONED\tB.App_1.0.0.0_x64__pub\n\
             DONE\n",
        )
        .unwrap();
        let names: Vec<&str> = apps.iter().map(|app| app.name.as_str()).collect();
        assert_eq!(names, ["B.App", "A.App"]);
    }

    #[test]
    fn the_script_is_ascii_for_windows_powershell() {
        assert!(MSIX_SCRIPT.is_ascii());
    }

    /// Runs the real query on this PC and prints what the inventory would report. `cfg(windows)`; not under Wine,
    /// which has no PowerShell.
    #[cfg(windows)]
    mod real_windows {
        #[test]
        fn the_query_runs_and_ends_with_done() {
            let output = crate::os_update::run_powershell_within(super::super::MSIX_SCRIPT, super::super::MSIX_BUDGET)
                .expect("PowerShell should start");
            let stdout = String::from_utf8_lossy(&output.stdout);
            assert!(output.status.success(), "{}", String::from_utf8_lossy(&output.stderr));
            let apps = super::super::parse(&stdout).expect("the query should end with DONE");
            for app in &apps {
                println!("{} {} per_user_only={:?}", app.name, app.version, app.per_user_only);
            }
        }
    }
}
