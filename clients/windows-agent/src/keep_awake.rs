//! Keeps Windows awake while the service installs (IP-1244).
//!
//! A forced run collected at one of a sleeping PC's brief wakes is no use if the PC sleeps again in the middle of the
//! install: that is the same failure as an update-repair step "cut short" (IP-1153). The agent never asked Windows to stay
//! awake before this. One RAII guard, held where an install passes through (`service::Agent::run_forced_patch_runs_unattended`,
//! its `install_os_updates` and `patch_application`, and `update_repair::run_ladder`), so there is nothing to forget to release.
//!
//! `PowerCreateRequest` rather than `SetThreadExecutionState`: that call ties the request to the calling thread and lapses
//! when the thread ends, and the install runs on whichever thread the service loop is on. A power request belongs to the
//! process, shows in `powercfg /requests` with the reason text, and ends with `PowerClearRequest` or the process.
//!
//! Never on battery (any charge): keeping a laptop awake on its own battery to install an update is not what anybody asked
//! for, and the repair ladder already refuses to run on a low one (`update_repair::repair_blocked`). Skipping the guard is not
//! skipping the install, and neither is a request that cannot be made: both are logged and the install goes on without it.

use std::sync::atomic::{AtomicBool, Ordering};

use windows_sys::Win32::Foundation::{CloseHandle, HANDLE, INVALID_HANDLE_VALUE};
use windows_sys::Win32::System::Power::{PowerClearRequest, PowerCreateRequest, PowerRequestSystemRequired, PowerSetRequest};
use windows_sys::Win32::System::Threading::{POWER_REQUEST_CONTEXT_SIMPLE_STRING, REASON_CONTEXT, REASON_CONTEXT_0};

/// What `powercfg /requests` shows against Kintsugi's SYSTEM request.
const REASON: &str = "Kintsugi is installing updates";

/// Set once the battery skip is logged, cleared back on mains. The guard is taken on every 60 s poll while the service's
/// claim gate is open (`service.rs`, before the fetch) and again per application in `patch_application`, so logging every
/// skip wrote up to 1,440 lines a day on a laptop left on battery (Roman's review of #430).
static BATTERY_SKIP_LOGGED: AtomicBool = AtomicBool::new(false);

/// Holds a "system required" power request until dropped. Hold it in a local (`let _awake = ...`), not `let _ = ...`,
/// which would drop it at once.
pub struct KeepAwake {
    request: Option<HANDLE>,
}

/// Whether to hold a request: only when the PC is not on battery. A reading that fails counts as mains, the direction
/// every other power check here takes.
fn may_hold(battery: Option<(bool, u8)>) -> bool {
    !battery.is_some_and(|(on_battery, _)| on_battery)
}

impl KeepAwake {
    pub fn acquire() -> Self {
        if !may_hold(crate::update_download::battery()) {
            if !BATTERY_SKIP_LOGGED.swap(true, Ordering::Relaxed) {
                crate::logging::info("the PC is on battery, so Windows is not asked to stay awake while Kintsugi installs (logged once until it is back on mains)");
            }
            return Self { request: None };
        }
        BATTERY_SKIP_LOGGED.store(false, Ordering::Relaxed);
        let mut reason = crate::win32::wide(REASON);
        let context = REASON_CONTEXT {
            Version: 0,
            Flags: POWER_REQUEST_CONTEXT_SIMPLE_STRING,
            Reason: REASON_CONTEXT_0 { SimpleReasonString: reason.as_mut_ptr() },
        };
        // SAFETY: `context` and the string it points to outlive the call; Windows copies the string.
        let handle = unsafe { PowerCreateRequest(&context) };
        if handle.is_null() || handle == INVALID_HANDLE_VALUE {
            crate::logging::warn(&format!("could not ask Windows to stay awake for this install (error {}); carrying on without it", std::io::Error::last_os_error()));
            return Self { request: None };
        }
        // SAFETY: `handle` is the request just created.
        if unsafe { PowerSetRequest(handle, PowerRequestSystemRequired) } == 0 {
            crate::logging::warn(&format!("could not ask Windows to stay awake for this install (error {}); carrying on without it", std::io::Error::last_os_error()));
            // SAFETY: closing the handle we created and will not use again.
            unsafe { CloseHandle(handle) };
            return Self { request: None };
        }
        Self { request: Some(handle) }
    }
}

impl Drop for KeepAwake {
    fn drop(&mut self) {
        if let Some(handle) = self.request.take() {
            // SAFETY: `handle` is our request, set above and released only here.
            unsafe {
                PowerClearRequest(handle, PowerRequestSystemRequired);
                CloseHandle(handle);
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn not_held_on_battery_at_any_charge() {
        assert!(!may_hold(Some((true, 100))));
        assert!(!may_hold(Some((true, 10))));
    }

    #[test]
    fn held_on_mains_or_when_the_reading_fails() {
        assert!(may_hold(Some((false, 50))));
        assert!(may_hold(None));
    }

    /// By hand, on a PC on mains power: `cargo test keep_awake -- --ignored hold_for_powercfg`, then `powercfg /requests`
    /// from another shell while it sleeps. SYSTEM lists "Kintsugi is installing updates" until the test ends, and not after.
    #[test]
    #[ignore = "holds a power request for 40 s so powercfg /requests can be read; needs mains power"]
    fn hold_for_powercfg() {
        let _awake = KeepAwake::acquire();
        assert!(_awake.request.is_some(), "no request was made: on battery, or Windows refused it");
        std::thread::sleep(std::time::Duration::from_secs(40));
    }
}
