//! A Windows Job Object round every script or installer the agent runs (IP-1336).
//!
//! `taskkill /T` walks the tree from the process the agent started, so it cannot reach a grandchild whose parent
//! has already exited: one PC sat 1 h 45 min behind a third-party uninstaller that a script had started
//! and left (IP-1273, item 16), and the timeout killed only the script. A job holds every descendant whatever
//! happens to its parent, so ending the job ends them all. `KILL_ON_JOB_CLOSE` means the same when the agent itself
//! goes away or the [`Job`] is dropped.
//!
//! Never a reason to refuse to run: when the job cannot be made or the child cannot be assigned to it, that is
//! logged and the child runs as it always did, ended by `kill_tree` / `Child::kill` at its timeout.
//!
//! Known limit, as for `kill_tree`: the child is assigned just after it starts, so a grandchild started in those
//! first microseconds is outside the job; and an MSI install runs in the Windows Installer service, which is
//! nobody's descendant.

use std::os::windows::io::AsRawHandle;
use std::process::{Child, Command};

use anyhow::{Context, Result};
use windows_sys::Win32::Foundation::{CloseHandle, HANDLE};
use windows_sys::Win32::System::JobObjects::{
    AssignProcessToJobObject, CreateJobObjectW, JobObjectExtendedLimitInformation, SetInformationJobObject, TerminateJobObject,
    JOBOBJECT_EXTENDED_LIMIT_INFORMATION, JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE,
};

/// An owned Job Object handle. Dropping it closes the handle, and with `KILL_ON_JOB_CLOSE` that ends whatever is
/// still in the job.
pub struct Job {
    handle: HANDLE,
}

// SAFETY: a job handle is a kernel object reference usable from any thread.
unsafe impl Send for Job {}

impl Job {
    /// A new, empty job whose processes are all killed when its last handle closes.
    fn new() -> Result<Job> {
        // SAFETY: both arguments may be null (default security, unnamed).
        let handle = unsafe { CreateJobObjectW(std::ptr::null(), std::ptr::null()) };
        if handle.is_null() {
            return Err(std::io::Error::last_os_error()).context("CreateJobObjectW failed");
        }
        let job = Job { handle };
        // SAFETY: a zeroed struct is the documented starting point; only the flag is set, and the size passed is the struct's.
        let mut info: JOBOBJECT_EXTENDED_LIMIT_INFORMATION = unsafe { std::mem::zeroed() };
        info.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
        let set = unsafe {
            SetInformationJobObject(
                job.handle,
                JobObjectExtendedLimitInformation,
                &info as *const _ as *const _,
                std::mem::size_of::<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>() as u32,
            )
        };
        if set == 0 {
            return Err(std::io::Error::last_os_error()).context("SetInformationJobObject failed");
        }
        Ok(job)
    }

    fn assign(&self, child: &Child) -> Result<()> {
        // SAFETY: both handles are live: the job is owned by `self`, the process by `child`.
        if unsafe { AssignProcessToJobObject(self.handle, child.as_raw_handle() as HANDLE) } == 0 {
            return Err(std::io::Error::last_os_error()).context("AssignProcessToJobObject failed");
        }
        Ok(())
    }

    /// Ends every process in the job, the grandchildren included. Safe to call more than once.
    pub fn kill(&self) {
        // SAFETY: the handle is live. The exit code is arbitrary.
        unsafe { TerminateJobObject(self.handle, 1) };
    }
}

impl Drop for Job {
    fn drop(&mut self) {
        // SAFETY: the handle is owned here and closed once.
        unsafe { CloseHandle(self.handle) };
    }
}

/// Starts `command` and puts the child in a new job at once. The job is `None` when it could not be made or the child
/// could not be assigned (logged); the child is running either way. Only `spawn` failing is an error.
pub fn spawn_in_job(command: &mut Command) -> Result<(Child, Option<Job>)> {
    let child = command.spawn().context("failed to start the process")?;
    let job = match Job::new().and_then(|job| job.assign(&child).map(|()| job)) {
        Ok(job) => Some(job),
        Err(err) => {
            crate::logging::warn(&format!("the process is running outside a job object, so a timeout ends only its own tree: {err:#}"));
            None
        }
    };
    Ok((child, job))
}

/// Ends a timed-out child and everything it started: the whole job when there is one, then `kill_tree`'s own reach.
/// `kill_tree` runs after, not instead, because without a job it is all there is.
pub fn kill_job(job: &Option<Job>) {
    if let Some(job) = job {
        job.kill();
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::time::{Duration, Instant};

    /// The grandchild holds `held` open for writing through its redirect, so Windows refuses to delete it for as
    /// long as the grandchild lives. Gone when the delete works. A missing file is a broken test, not a dead grandchild.
    fn gone(held: &std::path::Path) -> bool {
        let until = Instant::now() + Duration::from_secs(10);
        while Instant::now() < until {
            match std::fs::remove_file(held) {
                Ok(()) => return true,
                Err(err) if err.kind() == std::io::ErrorKind::NotFound => panic!("the test's own file was never created: {err}"),
                Err(_) => std::thread::sleep(Duration::from_millis(100)),
            }
        }
        false
    }

    /// `cmd` starts a detached grandchild that holds `held` open and outlives it; `cmd` then exits. `raw_arg` because
    /// Rust would escape the quotes as `\"`, which cmd does not parse.
    fn start_grandchild(held: &std::path::Path) -> (Child, Option<Job>) {
        use std::os::windows::process::CommandExt;
        let _ = std::fs::remove_file(held);
        let mut command = Command::new("cmd");
        command.raw_arg(format!("/C start /b ping -n 60 127.0.0.1 > \"{}\"", held.display()));
        let (mut child, job) = spawn_in_job(&mut command).unwrap();
        let _ = child.wait();
        assert!(job.is_some(), "the job was made");
        let until = Instant::now() + Duration::from_secs(10);
        while !held.exists() && Instant::now() < until {
            std::thread::sleep(Duration::from_millis(100));
        }
        assert!(held.exists(), "the grandchild's redirect created the file before the kill");
        (child, job)
    }

    #[test]
    fn killing_the_job_ends_a_grandchild_whose_parent_has_already_exited() {
        let held = std::env::temp_dir().join(format!("kintsugi-job-test-{}.txt", std::process::id()));
        let (_child, job) = start_grandchild(&held);
        kill_job(&job);
        assert!(gone(&held), "the grandchild was still running after the job was killed");
    }

    #[test]
    fn dropping_the_job_ends_what_is_left() {
        let held = std::env::temp_dir().join(format!("kintsugi-job-drop-{}.txt", std::process::id()));
        let (_child, job) = start_grandchild(&held);
        drop(job);
        assert!(gone(&held), "the grandchild was still running after the job was dropped");
    }
}
