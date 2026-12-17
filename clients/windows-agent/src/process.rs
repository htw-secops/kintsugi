//! Whether a process that wrote a queue request is still the one that did — `queue::process_queue` drops a request
//! whose sender has gone (IP-1246).

/// How long after a request's timestamp a process with its pid may have been created and still be the sender. The
/// request name's epoch is when the sender wrote it, so the sender began before it; the slack covers the clock's
/// whole-second rounding and a creation time read a little late. A process created later than this is a new owner of
/// a reused pid.
const PID_REUSE_SLACK_SECS: u64 = 5;

/// Seconds since 1970 for a Windows FILETIME (100 ns ticks since 1601), or `None` for one before 1970.
fn filetime_to_unix(filetime: u64) -> Option<u64> {
    (filetime / 10_000_000).checked_sub(11_644_473_600)
}

/// The decision, apart from the Win32 calls so it can be tested: the process is the sender, and alive, only if it has
/// not exited and was not created after the request was written (which would make it a different process on a reused
/// pid). `created_epoch` is `None` when its creation time could not be read, which counts as alive.
pub fn same_live_process(still_active: bool, created_epoch: Option<u64>, requested_epoch: u64) -> bool {
    if !still_active {
        return false;
    }
    match created_epoch {
        Some(created) => created <= requested_epoch.saturating_add(PID_REUSE_SLACK_SECS),
        None => true,
    }
}

/// Whether `pid` is still the process that wrote a request at `requested_epoch`. Errs towards alive: only a process
/// that provably has gone (no such pid, an exit code, or a creation time after the request) is reported as gone, so a
/// failed read can never make the service drop a living tray's request. Pid 0 and any other pid `OpenProcess` refuses
/// as invalid also come back as `ERROR_INVALID_PARAMETER`, so a request naming one is dropped, which is intended.
#[cfg(windows)]
pub fn alive_since(pid: u32, requested_epoch: u64) -> bool {
    use windows_sys::Win32::Foundation::{CloseHandle, ERROR_INVALID_PARAMETER, FILETIME, STILL_ACTIVE};
    use windows_sys::Win32::System::Threading::{GetExitCodeProcess, GetProcessTimes, OpenProcess, PROCESS_QUERY_LIMITED_INFORMATION};

    // SAFETY: plain call; a null handle is checked.
    let process = unsafe { OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, pid) };
    if process.is_null() {
        // SAFETY: reads the calling thread's last error.
        let error = unsafe { windows_sys::Win32::Foundation::GetLastError() };
        // Only "no such pid" is proof; access denied and the rest leave it alive.
        return error != ERROR_INVALID_PARAMETER;
    }

    let mut exit_code = 0u32;
    // SAFETY: `process` is open with the access this needs; `exit_code` is a valid out-pointer.
    let exit_read = unsafe { GetExitCodeProcess(process, &mut exit_code) } != 0;
    let still_active = !exit_read || exit_code == STILL_ACTIVE as u32;

    let zero = FILETIME { dwLowDateTime: 0, dwHighDateTime: 0 };
    let (mut created, mut exited, mut kernel, mut user) = (zero, zero, zero, zero);
    // SAFETY: `process` is open with the access this needs; the four out-pointers are valid.
    let times_read = unsafe { GetProcessTimes(process, &mut created, &mut exited, &mut kernel, &mut user) } != 0;
    // SAFETY: opened above and not used again.
    unsafe { CloseHandle(process) };

    let created_epoch = times_read.then(|| filetime_to_unix(((created.dwHighDateTime as u64) << 32) | created.dwLowDateTime as u64)).flatten();
    same_live_process(still_active, created_epoch, requested_epoch)
}

/// Nothing to ask on other platforms, and the agent only runs on Windows: report alive, today's behaviour.
#[cfg(not(windows))]
pub fn alive_since(_pid: u32, _requested_epoch: u64) -> bool {
    true
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_running_process_created_before_the_request_is_the_sender() {
        assert!(same_live_process(true, Some(1_000), 1_500));
        assert!(same_live_process(true, Some(1_500), 1_500));
    }

    #[test]
    fn a_process_that_has_exited_is_gone() {
        assert!(!same_live_process(false, Some(1_000), 1_500));
        assert!(!same_live_process(false, None, 1_500));
    }

    #[test]
    fn a_process_created_after_the_request_is_a_reused_pid() {
        assert!(!same_live_process(true, Some(1_506), 1_500), "6 s later is past the slack");
        assert!(same_live_process(true, Some(1_505), 1_500), "5 s is within it");
    }

    #[test]
    fn an_unreadable_creation_time_counts_as_alive() {
        assert!(same_live_process(true, None, 1_500));
    }

    #[test]
    fn filetime_converts_to_unix_seconds() {
        assert_eq!(filetime_to_unix(116_444_736_000_000_000), Some(0));
        assert_eq!(filetime_to_unix(0), None);
    }

    #[cfg(windows)]
    #[test]
    fn this_process_is_alive_and_a_reused_pid_is_not() {
        let now = std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH).unwrap().as_secs();
        assert!(alive_since(std::process::id(), now));
        // This process was created long before an epoch of 1000, so a request "written" then names a pid reused since.
        assert!(!alive_since(std::process::id(), 1_000));
    }
}
