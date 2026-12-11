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

use std::collections::HashMap;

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
foreach ($p in @(Get-AppxPackage -AllUsers -PackageTypeFilter Main)) {
    if ($p.IsFramework -or $p.IsResourcePackage -or ("$($p.SignatureKind)" -eq 'System')) { continue }
    $users = @($p.PackageUserInformation | Where-Object { "$($_.InstallState)" -eq 'Installed' }).Count
    if ($users -eq 0) { continue }
    Write-Output ("INSTALLED`t{0}`t{1}`t{2}" -f $p.Name, $p.Version, $p.PublisherId)
}
$notApps = @{}
foreach ($p in @(Get-AppxPackage -AllUsers -PackageTypeFilter Framework, Resource)) { $notApps[$p.PackageFullName] = $true }
$key = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Appx\AppxAllUserStore\Applications'
if (Test-Path -LiteralPath $key) {
    foreach ($k in @(Get-ChildItem -LiteralPath $key)) {
        if ($notApps.ContainsKey($k.PSChildName)) { continue }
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
pub fn scan() -> Vec<InstalledApp> {
    let started = std::time::Instant::now();
    match crate::os_update::run_powershell_within(MSIX_SCRIPT, MSIX_BUDGET) {
        Ok(output) if output.status.success() => match parse(&String::from_utf8_lossy(&output.stdout)) {
            Some(apps) => {
                crate::logging::info(&format!(
                    "listed {} MSIX application(s) in {:.1}s",
                    apps.len(),
                    started.elapsed().as_secs_f64()
                ));
                apps
            }
            None => {
                crate::logging::warn("could not list the MSIX applications: the query's output was cut short");
                Vec::new()
            }
        },
        Ok(output) => {
            crate::logging::warn(&format!(
                "could not list the MSIX applications: PowerShell exited with {}: {}",
                output.status,
                String::from_utf8_lossy(&output.stderr).trim()
            ));
            Vec::new()
        }
        Err(err) => {
            crate::logging::warn(&format!("could not run PowerShell to list the MSIX applications: {err:#}"));
            Vec::new()
        }
    }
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
