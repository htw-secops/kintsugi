//! Old kernels left installed (IP-1340, part C).
//!
//! Six devices booting a fixed kernel still showed three kernel KEVs each, from older kernels the OS update had left on disk.
//! The server now counts only the running kernel (`runningKernel` in the check-in), and this removes what it no longer counts:
//! **every kernel except the running one, the newest, and one fallback** (the newest below the running one), by ABI
//! (`6.8.0-138`, whatever the flavour).
//!
//! **When**: after a successful OS update run on an apt host, with **no restart pending** (a restart pending means the newest
//! kernel is not yet the running one, and the fallback must stay what it is until it is), and **never on a server**.
//! **How**: `apt-get -s purge <those>` first, and only if the simulation removes nothing but those packages does `apt-get -y
//! purge` run. A simulation that would remove anything else, or that cannot be read, purges nothing and logs why. Packages
//! whose names carry no `N.N.N-N` ABI (the `linux-image-generic` meta package, a Raspberry Pi kernel) are never candidates.

use std::collections::BTreeSet;
use std::process::Command;

use crate::logging;

/// The ABI as a sortable triple plus its build number: (6, 8, 0, 138).
pub type Abi = (u32, u32, u32, u32);

/// The ABI named by a kernel package or release: "linux-image-6.8.0-138-generic", "linux-modules-iwlwifi-6.8.0-138-generic" and
/// "6.8.0-138-generic" are all (6, 8, 0, 138). A `linux-*` package carries it after any run of other words (a dependant such as
/// `linux-modules-iwlwifi-<abi>` or `linux-objects-nvidia-535-<abi>` is part of its kernel, review finding 6). `None` for
/// anything else, which is what keeps meta packages and other kernels out of reach.
pub fn abi_of(name: &str) -> Option<Abi> {
    if !name.starts_with("linux-") {
        return release_abi(name);
    }
    name.match_indices('-').find_map(|(at, _)| release_abi(&name[at + 1..]))
}

/// "6.8.0-138-generic" → (6, 8, 0, 138).
fn release_abi(release: &str) -> Option<Abi> {
    let mut parts = release.splitn(2, '-');
    let version = parts.next()?;
    let rest = parts.next()?;
    let build: String = rest.chars().take_while(char::is_ascii_digit).collect();
    // The build number must end at a separator: "0ubuntu" is not a kernel ABI.
    if build.is_empty() || rest[build.len()..].starts_with(|c: char| c.is_ascii_alphanumeric()) {
        return None;
    }
    let mut numbers = version.split('.').map(|n| n.parse::<u32>().ok());
    let (major, minor, patch) = (numbers.next()??, numbers.next()??, numbers.next()??);
    if numbers.next().is_some() {
        return None;
    }
    Some((major, minor, patch, build.parse().ok()?))
}

/// The ABIs to keep: the running one, the newest installed, and the newest below the running one. Empty when the running
/// kernel's ABI cannot be read, so nothing is ever purged on a guess.
pub fn keep_set(running: Option<Abi>, installed: &BTreeSet<Abi>) -> BTreeSet<Abi> {
    let Some(running) = running else { return BTreeSet::new() };
    let mut keep = BTreeSet::from([running]);
    if let Some(newest) = installed.iter().max() {
        keep.insert(*newest);
    }
    if let Some(fallback) = installed.iter().filter(|abi| **abi < running).max() {
        keep.insert(*fallback);
    }
    keep
}

/// The installed packages to purge: those with a readable ABI that is not in the keep set. Sorted, once each.
pub fn purge_candidates(packages: &[String], running: Option<Abi>) -> Vec<String> {
    let installed: BTreeSet<Abi> = packages.iter().filter_map(|p| abi_of(p)).collect();
    let keep = keep_set(running, &installed);
    if keep.is_empty() {
        return Vec::new();
    }
    let mut candidates: Vec<String> = packages.iter().filter(|p| abi_of(p).is_some_and(|abi| !keep.contains(&abi))).cloned().collect();
    candidates.sort();
    candidates.dedup();
    candidates
}

/// The packages `apt-get -s purge` says it would remove: its `Remv` and `Purg` lines.
pub fn simulated_removals(output: &str) -> BTreeSet<String> {
    output
        .lines()
        .filter_map(|line| line.strip_prefix("Remv ").or_else(|| line.strip_prefix("Purg ")))
        .filter_map(|rest| rest.split_whitespace().next())
        .map(|name| name.split(':').next().unwrap_or(name).to_string())
        .collect()
}

/// The simulate-first rule: purge only if the simulation removes nothing but the candidates, and is not empty.
pub fn simulation_is_safe(output: &str, candidates: &[String]) -> bool {
    let removals = simulated_removals(output);
    !removals.is_empty() && removals.iter().all(|name| candidates.iter().any(|c| c == name))
}

/// Installed (`ii`) kernel packages from `dpkg-query -W -f '${db:Status-Abbrev} ${Package}\n'`.
pub fn parse_installed(output: &str) -> Vec<String> {
    output
        .lines()
        .filter_map(|line| line.strip_prefix("ii ").map(str::trim))
        .filter(|name| abi_of(name).is_some())
        .map(str::to_string)
        .collect()
}

/// After a successful OS update run on an apt host. Best-effort: nothing here fails the update it follows.
pub fn after_install() {
    // Only a host that says it is a desktop (review finding 5): `is_server()` is false when systemctl cannot be read, which
    // would let a server purge kernels. No answer is no purge.
    if crate::system_info::server_answer() != Some(false) {
        return;
    }
    // A restart pending, or a host that cannot say, leaves the kernels as they are.
    if !matches!(crate::os_update::restart_state(), Some(state) if !state.required) {
        return;
    }
    let running = std::fs::read_to_string("/proc/sys/kernel/osrelease").ok().and_then(|r| abi_of(r.trim()));
    let query = Command::new("dpkg-query")
        .args(["-W", "-f", "${db:Status-Abbrev} ${Package}\\n", "linux-*"])
        .env("LC_ALL", "C")
        .output();
    let Ok(query) = query else { return };
    let candidates = purge_candidates(&parse_installed(&String::from_utf8_lossy(&query.stdout)), running);
    if candidates.is_empty() {
        return;
    }
    let apt = |extra: &[&str]| {
        Command::new("apt-get")
            .args(extra)
            .args(&candidates)
            .env("DEBIAN_FRONTEND", "noninteractive")
            .env("LC_ALL", "C")
            .output()
    };
    let simulation = match apt(&["-s", "-o", "Debug::NoLocking=true", "purge"]) {
        Ok(output) if output.status.success() => String::from_utf8_lossy(&output.stdout).into_owned(),
        Ok(output) => {
            logging::warn(&format!("old kernels: the simulated purge failed, nothing removed: {}", String::from_utf8_lossy(&output.stderr).trim()));
            return;
        }
        Err(err) => {
            logging::warn(&format!("old kernels: could not simulate the purge: {err}"));
            return;
        }
    };
    if !simulation_is_safe(&simulation, &candidates) {
        logging::warn(&format!("old kernels: purging {} would remove something else too, so nothing was removed", candidates.join(" ")));
        return;
    }
    // Only what the simulation listed, by name; `-y` is safe because the simulation just showed nothing else goes.
    match apt(&["-y", "-o", "DPkg::Lock::Timeout=900", "-o", "Dpkg::Options::=--force-confold", "purge"]) {
        Ok(output) if output.status.success() => logging::info(&format!("old kernels: removed {}", candidates.join(" "))),
        Ok(output) => logging::warn(&format!("old kernels: the purge failed: {}", String::from_utf8_lossy(&output.stderr).trim())),
        Err(err) => logging::warn(&format!("old kernels: could not run the purge: {err}")),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn names(list: &[&str]) -> Vec<String> {
        list.iter().map(|s| s.to_string()).collect()
    }

    #[test]
    fn the_abi_comes_out_of_package_names_and_releases() {
        assert_eq!(abi_of("linux-image-6.8.0-138-generic"), Some((6, 8, 0, 138)));
        assert_eq!(abi_of("linux-image-unsigned-6.8.0-138-generic"), Some((6, 8, 0, 138)));
        assert_eq!(abi_of("linux-modules-extra-6.8.0-138-generic"), Some((6, 8, 0, 138)));
        assert_eq!(abi_of("linux-headers-6.8.0-138"), Some((6, 8, 0, 138)));
        assert_eq!(abi_of("6.8.0-138-generic"), Some((6, 8, 0, 138)));
        assert_eq!(abi_of("5.15.0-1056-aws"), Some((5, 15, 0, 1056)));
    }

    #[test]
    fn a_dependant_of_a_kernel_carries_its_abi_wherever_it_sits_in_the_name() {
        for name in ["linux-modules-iwlwifi-6.8.0-138-generic", "linux-objects-nvidia-535-server-6.8.0-138-generic", "linux-signatures-nvidia-6.8.0-138-generic", "linux-tools-6.8.0-138", "linux-hwe-6.8-headers-6.8.0-138"] {
            assert_eq!(abi_of(name), Some((6, 8, 0, 138)), "{name}");
        }
    }

    #[test]
    fn a_dependant_is_purged_with_its_kernel_and_kept_with_a_kept_one() {
        let packages = names(&[
            "linux-image-6.8.0-90-generic", "linux-modules-iwlwifi-6.8.0-90-generic", "linux-objects-nvidia-535-6.8.0-90-generic",
            "linux-image-6.8.0-120-generic", "linux-modules-iwlwifi-6.8.0-120-generic",
            "linux-image-6.8.0-138-generic", "linux-modules-iwlwifi-6.8.0-138-generic",
        ]);
        assert_eq!(
            purge_candidates(&packages, Some((6, 8, 0, 138))),
            names(&["linux-image-6.8.0-90-generic", "linux-modules-iwlwifi-6.8.0-90-generic", "linux-objects-nvidia-535-6.8.0-90-generic"])
        );
    }

    #[test]
    fn meta_packages_and_other_kernels_have_no_abi_and_so_are_never_candidates() {
        for name in ["linux-image-generic", "linux-headers-generic", "linux-image-virtual", "linux-firmware", "linux-libc-dev", "linux-image-generic-hwe-24.04", "6.6.51+rpt-rpi-v8", "linux-image-6.1.0-rpi7-rpi-v8", "openssl", "3.0.2-0ubuntu1.15", ""] {
            assert_eq!(abi_of(name), None, "{name}");
        }
    }

    #[test]
    fn abis_order_numerically_not_as_text() {
        assert!(abi_of("6.8.0-99-generic") < abi_of("6.8.0-138-generic"));
        assert!(abi_of("5.15.0-1056-aws") < abi_of("6.8.0-9-generic"));
    }

    fn installed() -> BTreeSet<Abi> {
        [(6, 8, 0, 90), (6, 8, 0, 100), (6, 8, 0, 120), (6, 8, 0, 138)].into_iter().collect()
    }

    #[test]
    fn running_the_newest_keeps_it_and_one_fallback() {
        let keep = keep_set(Some((6, 8, 0, 138)), &installed());
        assert_eq!(keep, BTreeSet::from([(6, 8, 0, 120), (6, 8, 0, 138)]));
    }

    #[test]
    fn running_an_older_one_keeps_it_the_newest_and_the_fallback_below_it() {
        let keep = keep_set(Some((6, 8, 0, 100)), &installed());
        assert_eq!(keep, BTreeSet::from([(6, 8, 0, 90), (6, 8, 0, 100), (6, 8, 0, 138)]));
    }

    #[test]
    fn an_unreadable_running_kernel_keeps_everything() {
        assert!(keep_set(None, &installed()).is_empty());
        assert!(purge_candidates(&names(&["linux-image-6.8.0-90-generic"]), None).is_empty());
    }

    #[test]
    fn every_package_of_an_old_abi_is_a_candidate_whatever_its_flavour() {
        let packages = names(&[
            "linux-image-6.8.0-90-generic", "linux-modules-6.8.0-90-generic", "linux-headers-6.8.0-90", "linux-headers-6.8.0-90-generic",
            "linux-image-6.8.0-100-generic", "linux-image-6.8.0-120-generic", "linux-image-6.8.0-138-generic", "linux-image-generic",
        ]);
        let candidates = purge_candidates(&packages, Some((6, 8, 0, 138)));
        assert_eq!(candidates, names(&["linux-headers-6.8.0-90", "linux-headers-6.8.0-90-generic", "linux-image-6.8.0-100-generic", "linux-image-6.8.0-90-generic", "linux-modules-6.8.0-90-generic"]));
    }

    #[test]
    fn the_running_kernel_and_one_fallback_leave_nothing_to_remove() {
        let packages = names(&["linux-image-6.8.0-120-generic", "linux-image-6.8.0-138-generic"]);
        assert!(purge_candidates(&packages, Some((6, 8, 0, 138))).is_empty());
        let three = names(&["linux-image-6.8.0-100-generic", "linux-image-6.8.0-120-generic", "linux-image-6.8.0-138-generic"]);
        assert_eq!(purge_candidates(&three, Some((6, 8, 0, 138))), names(&["linux-image-6.8.0-100-generic"]));
    }

    const SIMULATION: &str = "NOTE: This is only a simulation!\nReading package lists...\nThe following packages will be REMOVED:\n  linux-image-6.8.0-90-generic*\nRemv linux-image-6.8.0-90-generic [6.8.0-90.90]\nPurg linux-modules-6.8.0-90-generic [6.8.0-90.90]\n";

    #[test]
    fn the_simulation_lists_what_would_go() {
        assert_eq!(simulated_removals(SIMULATION), BTreeSet::from(["linux-image-6.8.0-90-generic".to_string(), "linux-modules-6.8.0-90-generic".to_string()]));
    }

    #[test]
    fn purge_runs_only_when_the_simulation_removes_nothing_else() {
        let candidates = names(&["linux-image-6.8.0-90-generic", "linux-modules-6.8.0-90-generic"]);
        assert!(simulation_is_safe(SIMULATION, &candidates));
        let more = format!("{SIMULATION}Remv linux-image-generic [6.8.0.138.150]\n");
        assert!(!simulation_is_safe(&more, &candidates), "something else would go");
        assert!(!simulation_is_safe("NOTE: This is only a simulation!\n", &candidates), "an empty or unreadable simulation purges nothing");
    }

    #[test]
    fn only_installed_kernel_packages_are_read() {
        let output = "ii  linux-image-6.8.0-90-generic\nrc  linux-image-6.8.0-80-generic\nii  linux-image-generic\nii  bash\nii  linux-headers-6.8.0-90\nii  linux-modules-iwlwifi-6.8.0-90-generic\n";
        assert_eq!(parse_installed(output), names(&["linux-image-6.8.0-90-generic", "linux-headers-6.8.0-90", "linux-modules-iwlwifi-6.8.0-90-generic"]));
    }
}
