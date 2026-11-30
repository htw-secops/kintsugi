//! Whether a dialog put up right now would be seen by anybody.
//!
//! The scheduler (`main::run_scheduler`) asks this before starting an automatic patch cycle, and
//! holds the cycle while the answer is no. The delay countdown runs on the wall clock from the
//! moment the confirmation dialog appears (see `popup::DEADLINE_POLL_MS`), so the dialog has to
//! appear to somebody: a prompt raised behind the lock screen or to a monitor the power plan has
//! switched off would spend the whole delay budget before anyone knew it had been asked, and the
//! person would come back to "patching will begin in 5 minutes" without ever having been offered
//! a delay. The macOS agent is where this was measured (its `presence` module tells the story);
//! on Windows the per-user process does not tick through a sleep, so the case that remains is the
//! lock screen Windows resumes onto and a display the power plan has turned off at an empty desk.
//!
//! Three signals, each read from the thing that owns it rather than guessed from the clock:
//!
//! - **The input desktop.** When the workstation is locked the interactive window station's input
//!   desktop is `Winlogon`, which a process in the user's session cannot open — so
//!   `OpenInputDesktop` failing is the lock screen (or a UAC prompt, which is over as soon as it
//!   is answered). The same test `remote_desktop` uses to follow Windows onto the secure desktop,
//!   read here for the opposite purpose.
//! - **The console display's power state**, from `GUID_CONSOLE_DISPLAY_STATE` notifications the
//!   notification-area window registers for (`tray_menu::run`). Windows sends the current state
//!   on registration and every change after, so the atomic here is always what the display is
//!   doing; it starts as "on" so a registration that failed reads as the behaviour this agent had
//!   before the check existed.
//! - **The screen saver**, which covers the display without turning it off.
//!
//! Kept identical in intent in the other two agents; what each platform can actually read differs
//! and is described in each one's copy.

//! The service half ([`logged_on_sessions`]) asks a different question, from session 0, before it
//! restarts the host: is anybody logged on anywhere? See [`LogonState`].

use std::sync::atomic::{AtomicU8, Ordering};

use windows_sys::Win32::Foundation::BOOL;
use windows_sys::Win32::System::StationsAndDesktops::{CloseDesktop, OpenInputDesktop, DESKTOP_READOBJECTS};
use windows_sys::Win32::UI::WindowsAndMessaging::{SystemParametersInfoW, SPI_GETSCREENSAVERRUNNING};

/// The `Data` byte of a `GUID_CONSOLE_DISPLAY_STATE` notification: 0 off, 1 on, 2 dimmed.
pub const DISPLAY_OFF: u8 = 0;
pub const DISPLAY_ON: u8 = 1;

static DISPLAY_STATE: AtomicU8 = AtomicU8::new(DISPLAY_ON);

/// Records what Windows last said the console display is doing. Called from the tray window's
/// procedure on every `PBT_POWERSETTINGCHANGE` for the display-state GUID.
pub fn record_display_state(state: u8) {
    DISPLAY_STATE.store(state, Ordering::SeqCst);
}

/// Why a dialog shown right now would go unseen, or `None` when the display is on, the
/// workstation is unlocked and no screen saver is up. The reason is worded for the log line the
/// scheduler writes when it holds a cycle.
pub fn obstruction() -> Option<String> {
    if DISPLAY_STATE.load(Ordering::SeqCst) == DISPLAY_OFF {
        return Some("the display is off".to_string());
    }
    if workstation_is_locked() {
        return Some("the workstation is locked".to_string());
    }
    if screen_saver_is_running() {
        return Some("the screen saver is running".to_string());
    }
    None
}

fn workstation_is_locked() -> bool {
    // SAFETY: documented. No inheritance, and the least access that still tells us whether the
    // desktop can be opened at all; a non-null handle is closed at once.
    unsafe {
        let desktop = OpenInputDesktop(0, 0, DESKTOP_READOBJECTS);
        if desktop.is_null() {
            return true;
        }
        CloseDesktop(desktop);
        false
    }
}

fn screen_saver_is_running() -> bool {
    let mut running: BOOL = 0;
    // SAFETY: SPI_GETSCREENSAVERRUNNING writes one BOOL through pvParam, which points at a live
    // local for the length of the call. A failed call leaves it zero, which reads as "not running".
    unsafe {
        SystemParametersInfoW(SPI_GETSCREENSAVERRUNNING, 0, (&mut running as *mut BOOL).cast(), 0);
    }
    running != 0
}

/// One interactive logon on this host, as the *service* sees it from outside every session.
///
/// [`obstruction`] above answers "would a dialog in *this* session be seen?" and only works from
/// inside a session (it opens that session's input desktop). The decision to restart the machine
/// needs a different question answered from session 0: "is there anybody logged on to this host,
/// in any session, who could lose unsaved work?" — because a restart closes every session's
/// applications, not only the session of whichever tray happened to pick up the forced run. On a
/// shared machine a switched-away user's tray would otherwise authorise a restart under somebody
/// else who is working at the console.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum LogonState {
    /// Connected and unlocked: a person is (or can be) looking at it, and Windows' own restart
    /// countdown will be shown to them.
    AtTheDesk,
    /// Logged on but locked, disconnected, or in a state the service cannot read. Nobody would see
    /// a countdown, and whatever is open there may be unsaved — so a restart is not safe.
    Away,
}

/// Reads one session's `WTSSessionInfoEx` into a [`LogonState`], or `None` for a session nobody is
/// logged on to (session 0, an RDP listener, the console before anyone signs in). Split out from
/// [`logged_on_sessions`] so the classification is pinned by tests rather than by a comment.
///
/// `lock_flags` is `WTSINFOEX_LEVEL1_W::SessionFlags`: 0 locked, 1 unlocked, anything else unknown.
/// Unknown is read as away — the safe side for a question whose wrong answer closes somebody's
/// unsaved work. (Windows 7 and Server 2008 R2 report the two flags inverted; neither is a
/// platform this agent supports.)
pub fn classify_session(session_id: u32, has_user: bool, connect_state: i32, lock_flags: i64) -> Option<LogonState> {
    use windows_sys::Win32::System::RemoteDesktop::WTSActive;

    if session_id == 0 || !has_user {
        return None;
    }
    if connect_state == WTSActive as i32 && lock_flags == 1 {
        Some(LogonState::AtTheDesk)
    } else {
        Some(LogonState::Away)
    }
}

/// Every interactive logon on this host, read by the service with `WTSEnumerateSessionsW` and
/// `WTSQuerySessionInformationW(WTSSessionInfoEx)`. An error means the answer is unknown, which
/// the caller (`queue::restart_decision`) treats as "somebody may be there".
pub fn logged_on_sessions() -> anyhow::Result<Vec<LogonState>> {
    Ok(logons()?.into_iter().map(|(_, state, _, _, _)| state).collect())
}

/// Who is logged on, for the check-in's `loggedInUser` (`service::RegisterHostRequest`): every
/// interactive session's account name, from the same enumeration the restart decision reads.
/// `None` when nobody is or the sessions cannot be read, which the server takes as "keep the last
/// user you heard" — the macOS and Linux agents send the same.
pub fn logged_on_users() -> Option<String> {
    describe_users(logons().ok()?.into_iter().map(|(_, _, user, _, _)| user).collect())
}

/// Distinct names, sorted and comma-joined (one person in two sessions is one name), or `None` for
/// nobody. Split out from [`logged_on_users`] so it is pinned by a test.
fn describe_users(mut users: Vec<String>) -> Option<String> {
    users.retain(|user| !user.is_empty());
    users.sort_unstable();
    users.dedup();
    (!users.is_empty()).then(|| users.join(", "))
}

/// Seconds since the most recent keyboard or mouse input in any interactive session: the least idle one, since
/// somebody at any desk is somebody at the machine. `None` when nobody is logged on. Read by the service, which
/// cannot see input itself but is told it per session. An error means unknown; the caller treats that as busy.
pub fn idle_seconds() -> anyhow::Result<Option<i64>> {
    Ok(logons()?.into_iter().map(|(.., idle)| idle).min())
}

/// Each interactive logon's session id and account name, locked or not: the people
/// `outlook_signature` keeps a signature in place for. Same enumeration, same error rule.
pub fn user_sessions() -> anyhow::Result<Vec<(u32, String)>> {
    Ok(logons()?.into_iter().map(|(session_id, _, user, _, _)| (session_id, user)).collect())
}

/// How long a console session may have been signed in with no tray before that counts as missing
/// rather than still starting. The logon task starts the tray 30 seconds after sign-in and again
/// every minute after that (`install.ps1`, `self_update::refresh_ui_task`), so three minutes is the
/// first start plus two retries.
pub const TRAY_START_GRACE_SECS: i64 = 180;

/// Whether the person signed in at the console has a tray running, for the check-in's
/// `trayRunning` (`service::RegisterHostRequest`, IP-994). A host whose user has no tray gets no
/// icon and no patch prompts, yet its service checks in as usual, so without this it reads healthy.
///
/// `None` is "nothing to report", never "missing": nobody signed in at the console, a sign-in
/// younger than [`TRAY_START_GRACE_SECS`], or sessions or processes that could not be read. The
/// server keeps the last answer through a `None`, as it does `loggedInUser`.
///
/// A tray is a `kintsugi-agent.exe` in the console session that is not SYSTEM's. The remote-control
/// session helper is the same executable in the same session, but runs as SYSTEM
/// (`session_launcher`), so it never counts.
pub fn console_tray_running() -> Option<bool> {
    use windows_sys::Win32::System::RemoteDesktop::WTSGetActiveConsoleSessionId;

    // SAFETY: no arguments. u32::MAX (no console session) matches no logon below.
    let console = unsafe { WTSGetActiveConsoleSessionId() };
    let signed_in_for = logons().ok()?.into_iter().find(|(session_id, ..)| *session_id == console).map(|(_, _, _, secs, _)| secs)?;
    let found = match crate::running_apps::running_processes() {
        Ok(processes) => processes.iter().any(|(pid, image)| is_tray_image(image) && is_users_process_in(*pid, console)),
        Err(err) => {
            crate::logging::warn(&format!("could not list running processes, so whether a tray is running is not reported: {err:#}"));
            return None;
        }
    };
    judge_tray(signed_in_for, found)
}

/// The console session's id, or `None` when there is none (nobody at the console, or the session is 0). The one session a plain
/// Windows message is sent to.
pub fn console_session_id() -> Option<u32> {
    use windows_sys::Win32::System::RemoteDesktop::WTSGetActiveConsoleSessionId;

    // SAFETY: no arguments; u32::MAX means "no console session".
    let id = unsafe { WTSGetActiveConsoleSessionId() };
    (id != 0 && id != u32::MAX).then_some(id)
}

/// The rule [`console_tray_running`] applies, split out so it is pinned by tests.
fn judge_tray(signed_in_for_secs: i64, tray_found: bool) -> Option<bool> {
    if tray_found {
        Some(true)
    } else if signed_in_for_secs >= TRAY_START_GRACE_SECS {
        Some(false)
    } else {
        None
    }
}

/// Whether a [`running_apps::running_processes`](crate::running_apps::running_processes) image is
/// this agent's executable. That list is lower-cased. `.exe.old` counts: a self-update moves the
/// running binary aside under that name, and a tray started before it reads as running from there
/// (the image path follows the rename, seen on the HP test laptop) until its task restarts it.
fn is_tray_image(image: &str) -> bool {
    let name = image.rsplit('\\').next().unwrap_or(image);
    name == "kintsugi-agent.exe" || name == "kintsugi-agent.exe.old"
}

/// Whether `pid` runs in `session` under any account but SYSTEM. A process the service cannot open
/// or read is not counted.
fn is_users_process_in(pid: u32, session: u32) -> bool {
    use windows_sys::Win32::Foundation::{CloseHandle, HANDLE};
    use windows_sys::Win32::Security::{GetTokenInformation, IsWellKnownSid, TokenUser, WinLocalSystemSid, TOKEN_QUERY, TOKEN_USER};
    use windows_sys::Win32::System::RemoteDesktop::ProcessIdToSessionId;
    use windows_sys::Win32::System::Threading::{OpenProcess, OpenProcessToken, PROCESS_QUERY_LIMITED_INFORMATION};

    let mut process_session = 0u32;
    // SAFETY: a valid out-pointer.
    if unsafe { ProcessIdToSessionId(pid, &mut process_session) } == 0 || process_session != session {
        return false;
    }
    // SAFETY: plain call; a null handle is checked.
    let process = unsafe { OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, pid) };
    if process.is_null() {
        return false;
    }
    let mut token: HANDLE = std::ptr::null_mut();
    // SAFETY: `process` is open with the access OpenProcessToken needs; `token` is a valid out-pointer.
    let opened = unsafe { OpenProcessToken(process, TOKEN_QUERY, &mut token) };
    // SAFETY: opened above and not used again.
    unsafe { CloseHandle(process) };
    if opened == 0 {
        return false;
    }
    // A TOKEN_USER and its SID; u64s so the struct at the start is aligned. 256 bytes is far more than
    // any SID needs (68 at most) plus the header.
    let mut buffer = [0u64; 32];
    let mut needed = 0u32;
    // SAFETY: `buffer` is `size_of_val(&buffer)` bytes and lives across the call.
    let read = unsafe { GetTokenInformation(token, TokenUser, buffer.as_mut_ptr().cast(), std::mem::size_of_val(&buffer) as u32, &mut needed) };
    // SAFETY: opened above and not used again.
    unsafe { CloseHandle(token) };
    if read == 0 {
        return false;
    }
    // SAFETY: Windows wrote a TOKEN_USER at the start of the aligned buffer, whose SID points inside it.
    let user = unsafe { &*(buffer.as_ptr().cast::<TOKEN_USER>()) };
    // SAFETY: a SID Windows just returned, inside `buffer`.
    unsafe { IsWellKnownSid(user.User.Sid, WinLocalSystemSid) == 0 }
}

/// Seconds since a session's last input, from its two FILETIMEs (100 ns ticks). No recorded input (0 or less) is
/// unknown, not "idle for ever": it reads as 0, which is busy, the safe side for a restart.
fn idle_for_secs(current_time: i64, last_input_time: i64) -> i64 {
    if last_input_time <= 0 {
        return 0;
    }
    ((current_time - last_input_time) / 10_000_000).max(0)
}

/// Each interactive logon's session id, state, account name, how many seconds ago it signed in and how many
/// seconds since its last keyboard or mouse input. See [`logged_on_sessions`] for what an error means.
fn logons() -> anyhow::Result<Vec<(u32, LogonState, String, i64, i64)>> {
    use windows_sys::Win32::System::RemoteDesktop::{
        WTSEnumerateSessionsW, WTSFreeMemory, WTSQuerySessionInformationW, WTSSessionInfoEx, WTSINFOEXW,
        WTS_CURRENT_SERVER_HANDLE, WTS_SESSION_INFOW,
    };

    let mut sessions: *mut WTS_SESSION_INFOW = std::ptr::null_mut();
    let mut count: u32 = 0;
    // SAFETY: documented call; on success Windows allocates `count` entries at `sessions`, which
    // are read only within that bound and freed with WTSFreeMemory below.
    if unsafe { WTSEnumerateSessionsW(WTS_CURRENT_SERVER_HANDLE, 0, 1, &mut sessions, &mut count) } == 0 {
        anyhow::bail!("WTSEnumerateSessionsW failed: {}", std::io::Error::last_os_error());
    }

    let mut logons = Vec::new();
    let mut failure = None;
    for index in 0..count as usize {
        // SAFETY: index < count, the length Windows reported for this allocation.
        let session_id = unsafe { (*sessions.add(index)).SessionId };
        if session_id == 0 {
            continue;
        }

        let mut buffer: windows_sys::core::PWSTR = std::ptr::null_mut();
        let mut bytes: u32 = 0;
        // SAFETY: documented call; on success `buffer` points at a WTSINFOEXW Windows allocated,
        // read only when it is at least that large and freed with WTSFreeMemory straight after.
        let queried = unsafe { WTSQuerySessionInformationW(WTS_CURRENT_SERVER_HANDLE, session_id, WTSSessionInfoEx, &mut buffer, &mut bytes) };
        if queried == 0 || buffer.is_null() || (bytes as usize) < std::mem::size_of::<WTSINFOEXW>() {
            // Any failure — even a session that logged off between the two calls — makes the whole
            // answer unknown rather than quietly one session short: the caller defers the restart,
            // and a deferred restart costs nothing but time.
            failure.get_or_insert_with(|| format!("WTSQuerySessionInformationW failed for session {session_id}: {}", std::io::Error::last_os_error()));
            if !buffer.is_null() {
                unsafe { WTSFreeMemory(buffer.cast()) };
            }
            continue;
        }

        let Some(info_ptr) = std::ptr::NonNull::new(buffer.cast::<WTSINFOEXW>()) else {
            continue;
        };
        // SAFETY: non-null (above) and Windows reported at least size_of::<WTSINFOEXW>() bytes, so
        // one whole struct is readable; copied out unaligned so nothing depends on the allocation's
        // alignment, and the buffer is freed straight after. Level 1 is the only level Windows
        // defines, so the union's one member is the one to read.
        let info: WTSINFOEXW = unsafe { std::ptr::read_unaligned(info_ptr.as_ptr()) };
        unsafe { WTSFreeMemory(buffer.cast()) };
        // SAFETY: reading the union's only defined member (Level 1), from a plain-data copy.
        let level1 = unsafe { info.Data.WTSInfoExLevel1 };
        let has_user = level1.UserName.first().is_some_and(|&c| c != 0);
        if let Some(state) = classify_session(level1.SessionId, has_user, level1.SessionState as i32, level1.SessionFlags as i64) {
            let name = &level1.UserName;
            let end = name.iter().position(|&c| c == 0).unwrap_or(name.len());
            // Both FILETIMEs (100 ns ticks) from the same structure, so no clock conversion is needed.
            let signed_in_for = (level1.CurrentTime - level1.LogonTime) / 10_000_000;
            let idle_for = idle_for_secs(level1.CurrentTime, level1.LastInputTime);
            logons.push((level1.SessionId, state, String::from_utf16_lossy(&name[..end]), signed_in_for, idle_for));
        }
    }
    // SAFETY: allocated by WTSEnumerateSessionsW above and not used again.
    unsafe { WTSFreeMemory(sessions.cast()) };

    match failure {
        Some(message) => Err(anyhow::anyhow!(message)),
        None => Ok(logons),
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use windows_sys::Win32::System::RemoteDesktop::{WTSActive, WTSConnected, WTSDisconnected};

    #[test]
    fn a_session_with_no_recorded_input_is_busy_not_idle_for_ever() {
        assert_eq!(idle_for_secs(5_000_000_000, 0), 0);
        assert_eq!(idle_for_secs(5_000_000_000, -1), 0);
        assert_eq!(idle_for_secs(5_000_000_000, 2_000_000_000), 300);
        assert_eq!(idle_for_secs(1_000, 2_000), 0, "a clock that went backwards is not negative idle time");
    }

    #[test]
    fn logged_on_users_are_distinct_sorted_and_none_when_nobody() {
        let users = vec!["zoe".to_string(), "alice".to_string(), "zoe".to_string(), String::new()];
        assert_eq!(describe_users(users).as_deref(), Some("alice, zoe"));
        assert_eq!(describe_users(Vec::new()), None);
        assert_eq!(describe_users(vec![String::new()]), None);
    }

    #[test]
    fn an_unlocked_active_session_is_somebody_at_the_desk() {
        assert_eq!(classify_session(1, true, WTSActive as i32, 1), Some(LogonState::AtTheDesk));
    }

    /// The finding this exists for: a locked screen is somebody logged on with work open, not an
    /// empty desk.
    #[test]
    fn a_locked_or_disconnected_session_is_somebody_away_not_nobody() {
        assert_eq!(classify_session(1, true, WTSActive as i32, 0), Some(LogonState::Away), "locked");
        assert_eq!(classify_session(2, true, WTSDisconnected as i32, 1), Some(LogonState::Away), "switched away / RDP dropped");
        assert_eq!(classify_session(3, true, WTSActive as i32, -1), Some(LogonState::Away), "lock state unknown");
    }

    /// IP-994: a missing tray is reported only once the logon task has had time to start one.
    #[test]
    fn a_missing_tray_counts_only_after_the_logon_task_has_had_time_to_start_one() {
        assert_eq!(judge_tray(5, true), Some(true), "a tray found is running however new the sign-in");
        assert_eq!(judge_tray(TRAY_START_GRACE_SECS - 1, false), None, "still starting");
        assert_eq!(judge_tray(TRAY_START_GRACE_SECS, false), Some(false));
        assert_eq!(judge_tray(8 * 60 * 60, false), Some(false));
    }

    #[test]
    fn only_this_agents_own_executable_is_a_tray() {
        assert!(is_tray_image(r"c:\program files\kintsugi\kintsugi-agent.exe"));
        assert!(is_tray_image(r"c:\program files\kintsugi\kintsugi-agent.exe.old"), "a tray a self-update moved aside");
        assert!(is_tray_image("kintsugi-agent.exe"));
        assert!(!is_tray_image(r"c:\tools\not-kintsugi-agent.exe"));
        assert!(!is_tray_image(r"c:\windows\explorer.exe"));
    }

    #[test]
    fn session_zero_and_sessions_without_a_user_are_nobody() {
        assert_eq!(classify_session(0, true, WTSActive as i32, 1), None, "services");
        assert_eq!(classify_session(1, false, WTSConnected as i32, -1), None, "the console before anyone signs in");
    }
}
