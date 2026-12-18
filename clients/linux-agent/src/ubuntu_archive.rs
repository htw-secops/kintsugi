//! Optional package-level evidence on Pop!_OS. A shared version number, package name or
//! ID_LIKE alone must never map an entire distribution onto Ubuntu's security advisories.
use std::collections::HashSet;
use std::process::Command;

use crate::system_info::{parse_os_release_key, OsPackage, MAX_REPORTED_PACKAGES};

const READ_ARCHIVE: &str = include_str!("ubuntu_archive.py");

fn suite(release: &str) -> Option<&'static str> {
    let get = |key| parse_os_release_key(release, key);
    match (get("ID").as_deref(), get("VERSION_ID").as_deref(), get("UBUNTU_CODENAME").as_deref()) {
        (Some("pop"), Some("22.04"), Some("jammy")) => Some("jammy"),
        (Some("pop"), Some("24.04"), Some("noble")) => Some("noble"),
        _ => None,
    }
}

fn annotate(packages: &mut [OsPackage], archive: &str, bytes: &[u8]) {
    let Ok(keys) = serde_json::from_slice::<Vec<(String, String)>>(bytes) else { return };
    if keys.len() > MAX_REPORTED_PACKAGES {
        return;
    }
    let verified: HashSet<_> = keys.iter().map(|(name, version)| (name.as_str(), version.as_str())).collect();
    if verified.len() != keys.len() {
        return;
    }
    for package in packages {
        if package.source == "dpkg" && verified.contains(&(package.name.as_str(), package.version.as_str())) {
            package.ubuntu_archive = Some(archive.to_string());
        }
    }
}

pub fn collect(packages: &mut [OsPackage]) {
    let Ok(release) = std::fs::read_to_string("/etc/os-release") else { return };
    let Some(archive) = suite(&release) else { return };
    // Isolated system interpreter, no user paths, site hooks, shell or interpolated command.
    // Missing python-apt, an error or a timeout leaves the complete dpkg inventory intact.
    let result = Command::new("/usr/bin/python3")
        .env_clear().env("PATH", "/usr/bin:/bin").env("LC_ALL", "C.UTF-8")
        .args(["-I", "-S", "-B", "-c", READ_ARCHIVE, archive]).output();
    if let Ok(output) = result {
        if output.status.success() && output.stderr.is_empty() {
            annotate(packages, archive, &output.stdout);
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn the_installed_source_version_and_release_must_match_exactly() {
        assert_eq!(suite("ID=pop\nVERSION_ID=22.04\nUBUNTU_CODENAME=jammy"), Some("jammy"));
        assert_eq!(suite("ID=pop\nVERSION_ID=22.04\nUBUNTU_CODENAME=noble"), None);
        assert_eq!(suite("ID=pop\nVERSION_ID=22.04"), None);
        assert_eq!(suite("ID=other\nVERSION_ID=22.04\nUBUNTU_CODENAME=jammy"), None);
        let mut packages = [OsPackage {
            name: "openssl".into(), version: "3.0.2-1".into(), source: "dpkg".into(),
            update_available: None, ubuntu_archive: None,
        }];
        for bad in [r#"[["openssl","3.0.2-2"]]"#, r#"[["openssl","3.0.2-1"],["openssl","3.0.2-1"]]"#, "[", "[]"] {
            annotate(&mut packages, "jammy", bad.as_bytes());
            assert_eq!(packages[0].ubuntu_archive, None);
        }
        annotate(&mut packages, "jammy", br#"[["openssl","3.0.2-1"]]"#);
        assert_eq!(packages[0].ubuntu_archive.as_deref(), Some("jammy"));
        assert_eq!(serde_json::to_value(&packages[0]).unwrap()["ubuntuArchive"], "jammy");
    }

    #[test]
    fn archives_must_be_trusted_unambiguous_and_appropriate_for_the_installed_release() {
        // Exercise the actual embedded reader with entirely synthetic package records.
        let fixture = r#"
from types import SimpleNamespace as Obj
def source(version, *origins):
    return Obj(installed=Obj(source_name="pkg", source_version=version, origins=origins))
def repo(archive="jammy", trusted=True, origin="Ubuntu"):
    return Obj(archive=archive, origin=origin, site="mirror", trusted=trusted, label="Ubuntu", component="main")
local = Obj(archive="now", origin="", site="")
packages = [
    source("1", local, repo("jammy-security")), source("2", local),
    source("3", repo(trusted=False)), source("4", repo("noble")),
    source("5", repo(), repo(origin="Pop")), source("6", repo()), source("6", local),
    source("7", repo("jammy-proposed")), source("8", repo("jammy-updates")),
    source("9", repo("jammy-backports")), Obj(installed=None)]
assert evidence(packages, "jammy") == [("pkg", "1"), ("pkg", "8")]
"#;
        let script = format!("__name__ = 'test'\n{READ_ARCHIVE}\n{fixture}");
        assert!(Command::new("python3").args(["-I", "-S", "-B", "-c", &script]).status().unwrap().success());
    }
}
