//! Whether the system volume is encrypted: whether the root filesystem sits on a dm-crypt (LUKS)
//! device. Sent on every check-in as `RegisterHostRequest.diskEncryption`, which mirrors
//! `CreateHostCommand.DiskEncryption`; the server keeps it through `Host.RecordDiskEncryption`. The
//! macOS agent reads FileVault and the Windows agent BitLocker, and all three answer in the same
//! words — see "Disk encryption" in clients/CLAUDE.md.

use std::process::Command;

use crate::logging;

/// `"on"`, `"off"` or `"unknown"`. Never `"suspended"`: dm-crypt has no state where the volume is
/// encrypted but unprotected. Never an error either, since the answer rides on the check-in and
/// must not hold it up — a check that could not tell says `"unknown"`, and so does a root this
/// cannot see through (ZFS native encryption, an overlay, a `/dev/root` alias).
pub fn state() -> &'static str {
    let Some(mounted) = run("findmnt", &["-n", "-o", "SOURCE", "/"]) else {
        return "unknown";
    };
    let Some(device) = root_device(&mounted) else {
        logging::warn(&format!("cannot tell whether / is encrypted: its source {:?} is not a block device", mounted.trim()));
        return "unknown";
    };
    // `-s` lists the device and everything beneath it (LVM, then the crypt mapping, then the
    // partition and disk); `-l` keeps lsblk from drawing a tree.
    match run("lsblk", &["-n", "-s", "-l", "-o", "TYPE", device]) {
        Some(types) => from_lsblk_types(&types),
        None => "unknown",
    }
}

fn run(program: &str, args: &[&str]) -> Option<String> {
    match Command::new(program).args(args).output() {
        Ok(output) if output.status.success() => Some(String::from_utf8_lossy(&output.stdout).into_owned()),
        Ok(output) => {
            logging::warn(&format!(
                "cannot tell whether / is encrypted: {program} exited with {}: {}",
                output.status,
                String::from_utf8_lossy(&output.stderr).trim()
            ));
            None
        }
        Err(err) => {
            logging::warn(&format!("cannot tell whether / is encrypted: could not run {program}: {err}"));
            None
        }
    }
}

/// `findmnt -n -o SOURCE /` as a device path, without the `[/@]` subvolume btrfs appends. `None`
/// for anything that is not under `/dev/`, which lsblk could only refuse.
fn root_device(stdout: &str) -> Option<&str> {
    let line = stdout.lines().next()?.trim();
    let device = line.split_once('[').map_or(line, |(device, _)| device);
    device.starts_with("/dev/").then_some(device)
}

/// `lsblk -n -s -l -o TYPE`'s answer: `on` when any layer under `/` is a `crypt` mapping, `off`
/// only when the answer reached a `disk` with none on the way — a clean answer, not just an empty
/// or unrecognised one.
fn from_lsblk_types(stdout: &str) -> &'static str {
    let types: Vec<&str> = stdout.lines().map(str::trim).collect();
    if types.contains(&"crypt") {
        "on"
    } else if types.contains(&"disk") {
        "off"
    } else {
        "unknown"
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn the_root_device_drops_a_btrfs_subvolume_and_refuses_what_is_not_a_device() {
        assert_eq!(root_device("/dev/nvme0n1p2\n"), Some("/dev/nvme0n1p2"));
        assert_eq!(root_device("/dev/mapper/luks-3f1c[/@]\n"), Some("/dev/mapper/luks-3f1c"));
        assert_eq!(root_device("/dev/mapper/vgubuntu-root\n"), Some("/dev/mapper/vgubuntu-root"));
        assert_eq!(root_device("rpool/ROOT/ubuntu_abc123\n"), None);
        assert_eq!(root_device("overlay\n"), None);
        assert_eq!(root_device(""), None);
    }

    #[test]
    fn a_crypt_layer_anywhere_under_root_is_on() {
        // LUKS directly on a partition, then LVM on LUKS (Ubuntu's "encrypt the installation").
        assert_eq!(from_lsblk_types("crypt\npart\ndisk\n"), "on");
        assert_eq!(from_lsblk_types("lvm\ncrypt\npart\ndisk\n"), "on");
    }

    #[test]
    fn a_clean_answer_with_no_crypt_layer_is_off() {
        assert_eq!(from_lsblk_types("part\ndisk\n"), "off");
        assert_eq!(from_lsblk_types("lvm\npart\ndisk\n"), "off");
        // RAID 1 lists both members' partitions and disks.
        assert_eq!(from_lsblk_types("raid1\npart\ndisk\npart\ndisk\n"), "off");
    }

    #[test]
    fn an_empty_or_unrecognised_answer_is_unknown() {
        assert_eq!(from_lsblk_types(""), "unknown");
        assert_eq!(from_lsblk_types("\n"), "unknown");
        assert_eq!(from_lsblk_types("loop\n"), "unknown");
        assert_eq!(from_lsblk_types("lsblk: something went wrong\n"), "unknown");
        assert_eq!(from_lsblk_types("\u{fffd}garbage"), "unknown");
    }
}
