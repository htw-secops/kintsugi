use std::sync::atomic::{AtomicBool, AtomicIsize, AtomicU32, Ordering};
use std::sync::mpsc::Sender;
use std::sync::{Mutex, OnceLock};

use anyhow::{Context, Result};
use windows_sys::Win32::Foundation::{HWND, LPARAM, WPARAM};
use windows_sys::Win32::System::Power::{RegisterPowerSettingNotification, POWERBROADCAST_SETTING};
use windows_sys::Win32::System::SystemServices::GUID_CONSOLE_DISPLAY_STATE;
use windows_sys::Win32::UI::Shell::{
    Shell_NotifyIconW, NIF_ICON, NIF_INFO, NIF_MESSAGE, NIF_TIP, NIIF_INFO, NIM_ADD, NIM_DELETE, NIM_MODIFY, NOTIFYICONDATAW,
};
use windows_sys::Win32::UI::WindowsAndMessaging::{
    CreateIcon, CreateWindowExW, DefWindowProcW, DestroyIcon, DispatchMessageW, GetCursorPos, GetMessageW, GetSystemMetrics, KillTimer,
    LoadIconW, PostMessageW, PostQuitMessage, RegisterWindowMessageW, SetTimer, TranslateMessage, HICON, IDI_APPLICATION, MSG,
    SM_CXSMICON, SM_CYSMICON, WM_APP, WM_DESTROY, WM_RBUTTONUP, WM_SETTINGCHANGE, WM_TIMER, WS_OVERLAPPED,
};
use windows_sys::Win32::UI::WindowsAndMessaging::{DEVICE_NOTIFY_WINDOW_HANDLE, PBT_POWERSETTINGCHANGE, WM_POWERBROADCAST};
use windows_sys::Win32::System::Shutdown::{ShutdownBlockReasonCreate, ShutdownBlockReasonDestroy};
use windows_sys::Win32::UI::WindowsAndMessaging::{ENDSESSION_LOGOFF, WM_QUERYENDSESSION};
use windows_sys::Win32::Foundation::POINT;
use winreg::enums::{HKEY_CURRENT_USER, KEY_READ};
use winreg::RegKey;

use crate::config;
use crate::logging;
use crate::self_service;
use crate::status::{AgentStatus, CheckInStatus, MenuAction};
use crate::tray_popup::{self, InstallState};
use crate::win32::{instance, register_class, wide, WindowClass};

const CLASS_NAME: &str = "KintsugiAgentTray";
const TOOLTIP: &str = "Software updates";
/// The same glyph the macOS and Linux agents embed (`menu-bar-icon.png`, `tray-icon.png`): a
/// single-colour shape on transparency, tinted at load time to suit the taskbar — see `load_icon`.
const TRAY_ICON_BYTES: &[u8] = include_bytes!("../assets/tray-icon.png");
/// What `WM_SETTINGCHANGE` carries in `lparam` when the light/dark theme changes — the one settings
/// change that means the icon has to be re-tinted.
const IMMERSIVE_COLOR_SET: &str = "ImmersiveColorSet";
/// The icon size to fall back to when `GetSystemMetrics(SM_CXSMICON)` answers 0, which it does only
/// on failure. 16 is the notification area's size at 100% scaling.
const DEFAULT_ICON_SIZE: i32 = 16;

/// The message the notification-area icon sends this window for every mouse event on it. Must be in
/// the `WM_APP` range: `WM_USER` is reserved for the *window class's* own use, and a control could
/// legitimately send one.
const WM_TRAY_ICON: u32 = WM_APP + 1;
/// Posted (from any thread) to tell the UI thread there's a new status waiting in `PENDING_STATUS`.
const WM_STATUS_CHANGED: u32 = WM_APP + 2;
/// Posted (from any thread) to tell the UI thread there's a balloon waiting in `PENDING_NOTIFICATION`.
const WM_NOTIFY_REQUESTED: u32 = WM_APP + 3;
/// Posted (from any thread) when something the popup shows has changed — a check-in starting or
/// ending, or a self-service install moving on — so an open popup redraws (see `tray_popup`).
const WM_POPUP_REFRESH: u32 = WM_APP + 4;
/// Posted (from any thread) when Kintsugi starts or stops installing Windows updates, so the UI thread registers or
/// withdraws the shutdown warning: Windows takes it only from the thread that created the window (see `set_installing`).
const WM_INSTALLING_CHANGED: u32 = WM_APP + 5;
/// Posted on every restart-prompt poll with the update card's latest word (`set_update_notice`), so the UI thread, which owns
/// the card's window, draws it (IP-1278).
const WM_UPDATE_NOTICE: u32 = WM_APP + 6;

/// What the last poll said about the update card, and whether the person was presenting: drained by the UI thread when it
/// handles `WM_UPDATE_NOTICE`. Only the latest matters, so a slot rather than a queue. The outer `Option` is "nothing new".
static PENDING_UPDATE_NOTICE: Mutex<Option<(Option<crate::update_notice::Notice>, bool)>> = Mutex::new(None);

/// What Windows shows on its "apps are preventing shutdown" page, beside "Shut down anyway", while Kintsugi installs
/// Windows updates. Short, because that page cuts a long reason off.
const SHUTDOWN_WARNING: &str = "Installing Windows security updates. Shutting down now cancels them, and they will have to install again.";

/// Whether Kintsugi is installing Windows updates, as the service last said (`restart_prompt::Reply::installing`).
static INSTALLING: AtomicBool = AtomicBool::new(false);

const ICON_ID: u32 = 1;

/// The tray window's timer that retries adding the icon until the taskbar accepts it, and how often.
/// A `NIM_ADD` that fails costs nothing, so the retry has no end: a tray without its icon is useless.
const ICON_RETRY_TIMER: usize = 1;
const ICON_RETRY_MS: u32 = 2_000;

/// How many `NIM_ADD`s have failed since the icon was last shown. Only the first failure of a run is
/// logged, and the success that ends it says how many there were. UI thread only, like `TRAY_ICON`.
static ICON_FAILURES: AtomicU32 = AtomicU32::new(0);

/// The `TaskbarCreated` message's number, which Explorer broadcasts to every top-level window when it
/// creates the taskbar: at sign-in, and again whenever Explorer restarts, which takes every
/// notification-area icon with it. Zero until `run` registers it, and if registering fails.
static TASKBAR_CREATED: AtomicU32 = AtomicU32::new(0);

/// The tray window's handle, published for the *other* threads that need to poke the UI.
///
/// `PostMessageW` is explicitly safe to call from any thread — it queues a message and returns
/// rather than calling into the window procedure — which is exactly why the cross-thread contract
/// here is "post a message, let the UI thread do the work". Everything that actually touches a
/// window happens on the thread that owns it.
static TRAY_HWND: AtomicIsize = AtomicIsize::new(0);

/// The `HICON` currently shown, so a re-tint on theme change can destroy the previous one. Only the
/// UI thread reads or writes it; an atomic rather than a `Cell` only because a static has to be
/// `Sync`. Zero while the system's own `IDI_APPLICATION` is showing, which is never ours to destroy.
static TRAY_ICON: AtomicIsize = AtomicIsize::new(0);

/// Set by the scheduler thread, drained by the UI thread when it handles `WM_STATUS_CHANGED`. Only
/// the latest matters — an intermediate progress step that was superseded before the UI got to it
/// has nothing to add.
static PENDING_STATUS: Mutex<Option<AgentStatus>> = Mutex::new(None);

/// Balloons waiting to be shown, oldest first. A queue rather than a single slot, unlike the status
/// above: a patch cycle emits one notification per application, and each is a distinct thing the
/// user is meant to see, so dropping all but the last would silently swallow most of them.
static PENDING_NOTIFICATIONS: Mutex<Vec<(String, String)>> = Mutex::new(Vec::new());

/// Sends the scheduler a `MenuAction`. Stored rather than passed because the window procedure is a
/// plain function pointer with no room for state.
static MENU_TX: OnceLock<Sender<MenuAction>> = OnceLock::new();

/// Whether a patch cycle is running, and whether a "Check In Now" is in flight. Both action items
/// are selectable only while neither is — greyed out mid-cycle, the same way the macOS agent's menu
/// items are, so a second cycle can't be started on top of a running one, and greyed out during a
/// check-in because the scheduler thread serves both actions: a click then would sit in the channel
/// and run the moment the check-in finished, which from the menu looks like an item that did nothing
/// and then, minutes later, did something unasked.
/// Greys "Patch Now" on its own, leaving "Check In Now" clickable — the only state where the two
/// actions diverge. Set while no patching policy has reached this host (see
/// `AgentStatus::WaitingForPolicy`): there is no schedule to patch against, but a check-in is
/// precisely what fetches one, so that button has to stay live or the state has no exit but waiting.
static AWAITING_POLICY: AtomicBool = AtomicBool::new(false);
static PATCHING: AtomicBool = AtomicBool::new(false);
static CHECKING_IN: AtomicBool = AtomicBool::new(false);

/// The three lines of menu text the icon currently shows: the check-in line, the status line and
/// the progress line. Owned by the UI thread; only ever read and written while handling a message,
/// which is single-threaded by construction.
static MENU_TEXT: Mutex<MenuText> = Mutex::new(MenuText::EMPTY);

#[derive(Clone)]
struct MenuText {
    check_in: String,
    status: String,
    progress: String,
}

impl MenuText {
    const EMPTY: MenuText = MenuText { check_in: String::new(), status: String::new(), progress: String::new() };
}

/// How each self-service install this process asked for is going, by title name, for the popup's
/// rows. Set by the popup's click and by `main::install_self_service` when the service answers.
static INSTALL_STATES: Mutex<Vec<(String, InstallState)>> = Mutex::new(Vec::new());

/// Sets up the notification-area icon and runs this thread's message loop for the rest of the
/// process's life — must be called on the main thread and never returns normally.
///
/// The macOS agent needs its UI on the main thread because Cocoa demands it. Windows has no such
/// rule — a window is owned by whichever thread created it — but the same shape is kept anyway: the
/// scheduler blocks on HTTP calls, five-minute warnings, and modal dialogs, and a message loop that
/// stops being pumped for that long makes the icon stop responding to clicks. So the scheduler runs
/// on a background thread and the UI keeps this one, exactly as on macOS.

pub fn run(menu_tx: Sender<MenuAction>) -> Result<()> {
    let _ = MENU_TX.set(menu_tx);

    // Before any window exists on this thread: the progress window is created here later, and the
    // menu and icon then draw at the display's real resolution too — see `popup`.
    crate::popup::enable_dpi_awareness();

    let class = tray_class();

    // SAFETY: a message-only-style hidden window (never shown) that exists solely to receive the
    // icon's notifications. Every pointer is null or a live NUL-terminated buffer.
    let hwnd = unsafe {
        let title = wide(TOOLTIP);
        CreateWindowExW(
            0,
            class.name(),
            title.as_ptr(),
            WS_OVERLAPPED,
            0,
            0,
            0,
            0,
            std::ptr::null_mut(),
            std::ptr::null_mut(),
            instance(),
            std::ptr::null(),
        )
    };

    if hwnd.is_null() {
        anyhow::bail!("could not create the notification-area window: {}", std::io::Error::last_os_error());
    }

    TRAY_HWND.store(hwnd as isize, Ordering::SeqCst);

    // SAFETY: a live NUL-terminated buffer. Registered before the first add, so a taskbar created
    // between the two is not missed.
    TASKBAR_CREATED.store(unsafe { RegisterWindowMessageW(wide("TaskbarCreated").as_ptr()) }, Ordering::SeqCst);

    // Not fatal when it fails (IP-993). The logon task starts this a few seconds after sign-in, often
    // before Explorer has made the taskbar, and a single failed add used to end the process with
    // exit code 1 and nothing in agent.log, leaving the user with no icon and no prompts all session.
    show_icon(hwnd);

    // Asks Windows to tell this window whenever the console display is switched on or off, which
    // is how `presence` knows whether a patching prompt would be seen. Windows sends the current
    // state immediately on registration. A failure is logged and nothing more: `presence` then
    // believes the display is on, which is the behaviour this agent had before the check existed.
    // SAFETY: the window is live for the life of this function, and the GUID is a static constant.
    let registration = unsafe { RegisterPowerSettingNotification(hwnd, &GUID_CONSOLE_DISPLAY_STATE, DEVICE_NOTIFY_WINDOW_HANDLE) };
    if registration == 0 {
        logging::warn("could not register for display power notifications; the display will be assumed on");
    }

    // Applied here rather than left to WM_STATUS_CHANGED: `post_to_ui_thread` is a no-op until
    // TRAY_HWND is set just above, and the scheduler thread reports its first status within
    // microseconds of being spawned — comfortably before this point. Without this drain that first
    // report is silently dropped and the menu falls back to "Loading patching status", which for a
    // host waiting on its first policy reads as a working agent that is merely slow. That is the
    // exact misreading this whole state exists to prevent.
    let pending = PENDING_STATUS.lock().ok().and_then(|mut pending| pending.take());
    if let Some(status) = pending {
        apply_status(status);
    }

    // SAFETY: runs on the thread that owns the window, which is what a message loop requires.
    let ended = unsafe {
        let mut msg: MSG = std::mem::zeroed();
        loop {
            let got = GetMessageW(&mut msg, std::ptr::null_mut(), 0, 0);
            if got <= 0 {
                break got;
            }
            // Esc, Tab and Return for the popup, whose buttons pass no key to it themselves.
            if tray_popup::handle_key(&msg) {
                continue;
            }
            TranslateMessage(&msg);
            DispatchMessageW(&msg);
        }
    };
    // -1 is GetMessageW failing; read the error before remove_icon's calls can overwrite it.
    let failure = (ended < 0).then(std::io::Error::last_os_error);

    remove_icon(hwnd);
    match failure {
        Some(err) => anyhow::bail!("the notification-area message loop failed: {err}"),
        None => Ok(()),
    }
}

/// Adds the icon, or starts (or keeps) the timer that tries again every `ICON_RETRY_MS` until the
/// taskbar takes it. Called by `run`, by that timer, and on `TaskbarCreated`.
fn show_icon(hwnd: HWND) {
    match add_icon(hwnd) {
        Ok(()) => {
            // SAFETY: the window is live and owned by this thread; killing a timer that was never
            // set is harmless.
            unsafe {
                KillTimer(hwnd, ICON_RETRY_TIMER);
            }
            match ICON_FAILURES.swap(0, Ordering::SeqCst) {
                0 => logging::info("notification-area icon created"),
                failed => logging::info(&format!("notification-area icon created after {failed} failed attempts")),
            }
        }
        Err(err) => {
            if ICON_FAILURES.fetch_add(1, Ordering::SeqCst) == 0 {
                logging::warn(&format!(
                    "could not add the notification-area icon, trying again every {}s until the taskbar is ready: {err:#}",
                    ICON_RETRY_MS / 1000
                ));
            }
            // SAFETY: as above. Setting a timer that already exists just resets it.
            unsafe {
                SetTimer(hwnd, ICON_RETRY_TIMER, ICON_RETRY_MS, None);
            }
        }
    }
}

/// Pushes a status update to the notification-area menu. Safe to call from any thread — the
/// scheduler thread is the only real caller — since the actual UI update is marshaled onto the UI
/// thread by posting a message, and only that thread ever touches the icon.
pub fn report_status(status: AgentStatus) {
    if let Ok(mut pending) = PENDING_STATUS.lock() {
        *pending = Some(status);
    }
    post_to_ui_thread(WM_STATUS_CHANGED);
}

/// Pushes the service's check-in schedule to the menu's "Next check-in" line, and greys both
/// actions while a "Check In Now" is in flight. Safe to call from any thread, like `report_status`.
///
/// Separate from `report_status` because the two describe different processes: the patch cycle is
/// this one's, the check-in is the service's, and either can be busy while the other is idle. The
/// popup is built from these statics each time it opens (see `panel`); the message posted at the
/// end only redraws one that is open now.
pub fn report_check_in(status: CheckInStatus) {
    let (line, checking_in) = match status {
        CheckInStatus::Scheduled { next_epoch: Some(epoch) } => (format!("Next check-in: {}", format_due(epoch)), false),
        CheckInStatus::Scheduled { next_epoch: None } => ("Next check-in: not scheduled yet".to_string(), false),
        CheckInStatus::InProgress => ("Checking in\u{2026}".to_string(), true),
    };

    if let Ok(mut text) = MENU_TEXT.lock() {
        text.check_in = line;
    }
    CHECKING_IN.store(checking_in, Ordering::SeqCst);
    post_to_ui_thread(WM_POPUP_REFRESH);
}

/// Records how a self-service install of `name` is going, for the popup's row. Safe to call from
/// any thread, like `report_status`.
pub fn report_install(name: &str, state: InstallState) {
    if let Ok(mut states) = INSTALL_STATES.lock() {
        states.retain(|(existing, _)| existing != name);
        states.push((name.to_string(), state));
    }
    post_to_ui_thread(WM_POPUP_REFRESH);
}

/// Hands a click in the popup to the scheduler thread. An install is marked as started here, on
/// the click, rather than when the scheduler gets to it: the scheduler may be busy with a check-in
/// or a patch cycle, and a button that did nothing visible until then would be clicked again.
pub(crate) fn act(action: MenuAction) {
    logging::info(&format!("{action:?} clicked in the notification-area popup"));
    if let MenuAction::Install(index) = action {
        match self_service::shown_name(index) {
            Some(name) => report_install(&name, InstallState::Installing),
            None => return,
        }
    }
    match MENU_TX.get().map(|tx| tx.send(action)) {
        Some(Ok(())) => {}
        Some(Err(err)) => logging::error(&format!("could not signal the scheduler thread: {err}")),
        None => logging::error(&format!("{action:?} clicked before the scheduler was wired up")),
    }
}

/// What the popup shows now, read from the same statics the menu used to be built from. Records
/// the offers it lists (`self_service::remember_shown`), so a click's index is resolved against
/// what is on screen, the same snapshot the macOS and Linux menus keep.
fn panel() -> tray_popup::Panel {
    let text = MENU_TEXT.lock().map(|text| text.clone()).unwrap_or(MenuText::EMPTY);
    // Two flags rather than one: "Check in now" stays clickable while this host is waiting for its
    // first policy, because it is the action that ends the wait. Everything else greys both.
    let actions_enabled = !PATCHING.load(Ordering::SeqCst) && !CHECKING_IN.load(Ordering::SeqCst);

    // Read fresh from the service's cache each time, so there is no copy to keep in step.
    let mut offers = self_service::load(&config::self_service_path());
    offers.truncate(tray_popup::MAX_OFFERS);
    self_service::remember_shown(&offers);
    let states = INSTALL_STATES.lock().map(|states| states.clone()).unwrap_or_default();
    let state_of = |name: &str| states.iter().find(|(existing, _)| existing == name).map(|(_, state)| *state);

    let status = if text.status.is_empty() { "Loading\u{2026}".to_string() } else { text.status };
    let check_in = if text.check_in.is_empty() { "Next check-in: not scheduled yet".to_string() } else { text.check_in };
    let (status, patch_enabled) = patch_line(
        crate::system_info::is_server(),
        status,
        PATCHING.load(Ordering::SeqCst),
        actions_enabled && !AWAITING_POLICY.load(Ordering::SeqCst),
    );
    tray_popup::Panel {
        lines: [status, text.progress, check_in].into_iter().filter(|line| !line.is_empty()).collect(),
        check_in_enabled: actions_enabled,
        patch_enabled,
        offers: offers.into_iter().map(|offer| {
            let state = state_of(&offer.name);
            (offer, state)
        }).collect(),
    }
}

/// The popup's status line and whether "Install updates now" is enabled (IP-1128). On a server the button is always
/// greyed, because the tray starts no cycle there (`what_to_start` in main.rs), and while nothing is running the status
/// line says who patches it instead of "Next updates: <time>", a time at which nothing would happen. A forced run an
/// administrator started still shows its progress here as on any PC. Off a server both pass through untouched.
fn patch_line(is_server: bool, status: String, patching: bool, patch_enabled: bool) -> (String, bool) {
    match (is_server, patching) {
        (false, _) => (status, patch_enabled),
        (true, false) => (crate::SERVER_PATCHED_FROM_CONSOLE.to_string(), false),
        (true, true) => (status, false),
    }
}

/// Redraws the popup if it is open. Reading the self-service cache is the cost, so not when closed.
fn refresh_popup() {
    if tray_popup::is_open() {
        tray_popup::refresh(panel());
    }
}

/// Queues a balloon notification on the icon. Safe to call from any thread, for the same reason as
/// `report_status`. A no-op before `run` has created the icon (or after the process has started
/// shutting down) — a notification is never worth failing a patch over.
pub fn notify(title: &str, message: &str) {
    if let Ok(mut pending) = PENDING_NOTIFICATIONS.lock() {
        pending.push((title.to_string(), message.to_string()));
    }
    post_to_ui_thread(WM_NOTIFY_REQUESTED);
}

/// Called from the restart prompt's poll thread every 30 seconds. While Kintsugi installs Windows updates, a Shut down or
/// Restart stops on Windows' own page with [`SHUTDOWN_WARNING`]: on Patch Tuesday, 9 Dec 2026, two people shut down from
/// the Start menu partway through Kintsugi's install, and both installs were cancelled and had to run again. A warning,
/// never a lock: the page always offers "Shut down anyway", and a held power button always wins.
pub fn set_installing(installing: bool) {
    if INSTALLING.swap(installing, Ordering::SeqCst) != installing {
        post_to_ui_thread(WM_INSTALLING_CHANGED);
    }
}

/// Hands the update card the service's latest answer (`restart_prompt::Reply::update`), for the UI thread to draw
/// (`update_card::apply`): `None` takes the card down. Called from the restart prompt's poll thread on every poll, because
/// a card is up only while each poll says so, and a failed poll takes it down.
pub fn set_update_notice(notice: Option<crate::update_notice::Notice>, presenting: bool) {
    if let Ok(mut pending) = PENDING_UPDATE_NOTICE.lock() {
        *pending = Some((notice, presenting));
    }
    post_to_ui_thread(WM_UPDATE_NOTICE);
}

/// Registers or withdraws the shutdown warning to match [`INSTALLING`]. UI thread only.
fn apply_shutdown_warning(hwnd: HWND) {
    let installing = INSTALLING.load(Ordering::SeqCst);
    let text = wide(SHUTDOWN_WARNING);
    // SAFETY: the window is live and was created by this thread, and `text` is a live NUL-terminated buffer.
    let ok = unsafe { if installing { ShutdownBlockReasonCreate(hwnd, text.as_ptr()) } else { ShutdownBlockReasonDestroy(hwnd) } };
    match (ok != 0, installing) {
        (true, true) => logging::info("Kintsugi is installing Windows updates: a shutdown now shows Windows' warning first"),
        (true, false) => logging::info("Windows updates have finished installing: the shutdown warning is withdrawn"),
        (false, _) => logging::warn(&format!("could not change the shutdown warning: {}", std::io::Error::last_os_error())),
    }
}

fn post_to_ui_thread(message: u32) {
    let hwnd = TRAY_HWND.load(Ordering::SeqCst);
    if hwnd == 0 {
        return;
    }
    // SAFETY: PostMessageW is documented as callable from any thread; it queues the message for the
    // owning thread rather than invoking the window procedure here.
    unsafe {
        PostMessageW(hwnd as HWND, message, 0, 0);
    }
}

/// Builds the fixed part of a NOTIFYICONDATAW for this agent's single icon. Everything variable
/// (which fields are being set, and the balloon text) is filled in by the caller.
fn icon_data(hwnd: HWND) -> NOTIFYICONDATAW {
    // SAFETY: NOTIFYICONDATAW is a plain C struct of integers, handles, and fixed-size arrays; an
    // all-zero value is the documented starting point, with cbSize and the used fields set below.
    let mut data: NOTIFYICONDATAW = unsafe { std::mem::zeroed() };
    data.cbSize = std::mem::size_of::<NOTIFYICONDATAW>() as u32;
    data.hWnd = hwnd;
    data.uID = ICON_ID;
    data
}

fn copy_into(buffer: &mut [u16], value: &str) {
    let encoded = wide(value);
    // Truncated to fit, always leaving room for the terminator — Win32 reads these fixed-size
    // arrays until a NUL, so an unterminated one would run off the end of the struct.
    let limit = buffer.len().saturating_sub(1).min(encoded.len().saturating_sub(1));
    buffer[..limit].copy_from_slice(&encoded[..limit]);
    buffer[limit] = 0;
}

fn add_icon(hwnd: HWND) -> Result<()> {
    // A retry builds the icon again, so the one a failed attempt built is not leaked.
    destroy_current_icon();

    let mut data = icon_data(hwnd);
    data.uFlags = NIF_ICON | NIF_MESSAGE | NIF_TIP;
    data.uCallbackMessage = WM_TRAY_ICON;
    data.hIcon = current_icon();
    copy_into(&mut data.szTip, TOOLTIP);

    // SAFETY: data is fully initialized above and outlives the call, which copies what it needs.
    let added = unsafe { Shell_NotifyIconW(NIM_ADD, &data) };
    if added == 0 {
        // Shell_NotifyIconW does not always set the last error, so this can read "completed
        // successfully"; it is still the only clue Windows gives.
        anyhow::bail!("Shell_NotifyIconW(NIM_ADD) failed: {}", std::io::Error::last_os_error());
    }
    Ok(())
}

fn remove_icon(hwnd: HWND) {
    let data = icon_data(hwnd);
    // SAFETY: as above. Leaving the icon behind would strand a dead icon in the notification area
    // until the user hovered over it, so this runs on the way out of the message loop.
    unsafe {
        Shell_NotifyIconW(NIM_DELETE, &data);
    }
    destroy_current_icon();
}

/// Swaps the shown icon for one tinted for the theme now in effect — the UI thread's response to
/// `WM_SETTINGCHANGE` announcing `ImmersiveColorSet`. The previous `HICON` is destroyed only after
/// the shell has been handed the new one; `Shell_NotifyIconW` copies what it needs, so the old
/// handle is not referenced afterwards.
fn retint_icon(hwnd: HWND) {
    let previous = TRAY_ICON.swap(0, Ordering::SeqCst);

    let mut data = icon_data(hwnd);
    data.uFlags = NIF_ICON;
    data.hIcon = current_icon();

    // SAFETY: as in add_icon.
    unsafe {
        Shell_NotifyIconW(NIM_MODIFY, &data);
        if previous != 0 {
            DestroyIcon(previous as HICON);
        }
    }
}

/// The icon to show right now: this agent's own glyph tinted for the taskbar, recorded in
/// `TRAY_ICON` for later destruction — or, if building it failed, the system's generic application
/// icon, which is what the notification area showed before the glyph was embedded and is still
/// better than no icon at all. That failure is logged, since it is the one thing that would make
/// this agent look like an unnamed program in the overflow menu.
fn current_icon() -> HICON {
    match load_icon(taskbar_uses_light_theme()) {
        Ok(icon) => {
            TRAY_ICON.store(icon as isize, Ordering::SeqCst);
            icon
        }
        Err(err) => {
            logging::warn(&format!("could not build the notification-area icon, showing the generic one: {err:#}"));
            // SAFETY: IDI_APPLICATION is a system-provided icon resource; loading it with a null
            // module handle is the documented way to get it, and the handle is owned by the system.
            unsafe { LoadIconW(std::ptr::null_mut(), IDI_APPLICATION) }
        }
    }
}

fn destroy_current_icon() {
    let icon = TRAY_ICON.swap(0, Ordering::SeqCst);
    if icon != 0 {
        // SAFETY: the handle came from CreateIcon in load_icon and nothing else holds it — the
        // shell copies the icon it is handed.
        unsafe {
            DestroyIcon(icon as HICON);
        }
    }
}

/// Whether the taskbar — and so the notification area this icon sits in — is drawn light.
///
/// `SystemUsesLightTheme` is the taskbar's setting; `AppsUseLightTheme` beside it governs
/// application windows and can differ, so it is deliberately not the one read. Missing (Windows 10
/// before 1903, or a value nothing has written) means the dark taskbar those builds always drew.
fn taskbar_uses_light_theme() -> bool {
    RegKey::predef(HKEY_CURRENT_USER)
        .open_subkey_with_flags(r"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", KEY_READ)
        .and_then(|key| key.get_value::<u32, _>("SystemUsesLightTheme"))
        .map(|value| value == 1)
        .unwrap_or(false)
}

/// Decodes the embedded glyph, scales it to the size the shell draws a notification-area icon at,
/// tints it black on a light taskbar or white on a dark one, and hands it to Win32 as an icon.
///
/// The tinting is what macOS does for free with a template image and what a Windows icon cannot ask
/// for: the glyph is black, and a black shape on the dark taskbar Windows 10 and 11 draw by default
/// is invisible — which would read as no icon at all, the very report that led here. Scaling
/// happens here rather than being left to the shell because the shell's own downscale of a 64px
/// bitmap to 16px is a nearest-neighbour affair that turns the glyph's thin strokes to noise.
fn load_icon(light_taskbar: bool) -> Result<HICON> {
    let decoded = image::load_from_memory_with_format(TRAY_ICON_BYTES, image::ImageFormat::Png)
        .context("failed to decode the embedded tray icon")?
        .into_rgba8();

    // SAFETY: GetSystemMetrics takes an index and returns an integer; 0 means failure, handled below.
    let (width, height) = unsafe { (GetSystemMetrics(SM_CXSMICON), GetSystemMetrics(SM_CYSMICON)) };
    let width = if width > 0 { width } else { DEFAULT_ICON_SIZE };
    let height = if height > 0 { height } else { DEFAULT_ICON_SIZE };

    let scaled = image::imageops::resize(&decoded, width as u32, height as u32, image::imageops::FilterType::Lanczos3);
    let tint = if light_taskbar { 0x00 } else { 0xFF };
    icon_from_rgba(scaled.as_raw(), width, height, Some(tint))
}

/// An icon from straight-alpha RGBA pixels, `tint` replacing every pixel's colour when given. Also
/// how `popup` gives its windows the organisation's logo in the title bar and taskbar.
pub(crate) fn icon_from_rgba(rgba: &[u8], width: i32, height: i32, tint: Option<u8>) -> Result<HICON> {
    let bitmaps = IconBitmaps::from_rgba(rgba, width as usize, height as usize, tint);

    // SAFETY: both buffers are laid out as CreateIcon documents — a 32bpp colour bitmap and a 1bpp
    // mask with WORD-aligned rows — and are sized for exactly `width` × `height`. CreateIcon copies
    // them; neither has to outlive the call.
    let icon = unsafe { CreateIcon(instance(), width, height, 1, 32, bitmaps.and_mask.as_ptr(), bitmaps.xor_color.as_ptr()) };
    if icon.is_null() {
        anyhow::bail!("CreateIcon failed for a {width}x{height} icon");
    }
    Ok(icon)
}

/// The two bitmaps `CreateIcon` wants, built from straight-alpha RGBA pixels.
///
/// The colour bitmap is 32bpp BGRA. Windows draws a 32bpp icon by its alpha channel, so the
/// glyph's soft edges survive; the AND mask is only consulted where alpha is unsupported and is
/// written the conventional way regardless — 1 where the pixel is fully transparent (keep the
/// background), 0 where anything is drawn — rather than left to chance.
struct IconBitmaps {
    xor_color: Vec<u8>,
    and_mask: Vec<u8>,
}

impl IconBitmaps {
    /// Bytes per row of the 1bpp mask. `CreateIcon` builds the mask with `CreateBitmap`, whose rows
    /// are WORD-aligned — not the DWORD alignment a DIB would use.
    fn mask_stride(width: usize) -> usize {
        (width.div_ceil(8) + 1) & !1
    }

    /// `tint` replaces every pixel's colour — the glyph is a single colour on transparency, so only
    /// its alpha carries the shape and the colour is whatever the taskbar needs it to be. `None`
    /// keeps the pixels' own colours, for a logo.
    fn from_rgba(rgba: &[u8], width: usize, height: usize, tint: Option<u8>) -> IconBitmaps {
        debug_assert_eq!(rgba.len(), width * height * 4);

        let mut xor_color = Vec::with_capacity(width * height * 4);
        let stride = Self::mask_stride(width);
        let mut and_mask = vec![0u8; stride * height];

        for (index, pixel) in rgba.chunks_exact(4).enumerate() {
            let alpha = pixel[3];
            match tint {
                Some(tint) => xor_color.extend_from_slice(&[tint, tint, tint, alpha]),
                // BGRA, the order a 32bpp bitmap stores its channels in.
                None => xor_color.extend_from_slice(&[pixel[2], pixel[1], pixel[0], alpha]),
            }
            if alpha == 0 {
                let (x, y) = (index % width, index / width);
                and_mask[y * stride + x / 8] |= 0x80 >> (x % 8);
            }
        }

        IconBitmaps { xor_color, and_mask }
    }
}

fn show_balloon(hwnd: HWND, title: &str, message: &str) {
    let mut data = icon_data(hwnd);
    data.uFlags = NIF_INFO;
    data.dwInfoFlags = NIIF_INFO;
    copy_into(&mut data.szInfoTitle, title);
    copy_into(&mut data.szInfo, message);

    // SAFETY: as in add_icon.
    unsafe {
        Shell_NotifyIconW(NIM_MODIFY, &data);
    }
}

/// Applies a status to the menu text and the progress window — the UI thread's half of
/// `report_status`.
fn apply_status(status: AgentStatus) {
    let (status_line, progress_line, patching) = match &status {
        AgentStatus::Idle { next_due_epoch } => (
            format!("Next updates: {}", format_due(*next_due_epoch)),
            "Status: ready".to_string(),
            false,
        ),
        // Greyed like `Patching` (the third element), but with the progress window left closed
        // below: a prompt awaiting an answer is not progress, and a window claiming otherwise
        // would be sitting on top of the dialog it is describing.
        // Not greyed via the third element: this state greys only "Patch Now", through
        // AWAITING_POLICY below, which `panel` reads separately.
        AgentStatus::WaitingForPolicy => (
            "Next updates: not scheduled yet".to_string(),
            "Status: setting up, waiting for the first check-in".to_string(),
            false,
        ),
        AgentStatus::AwaitingAnswer => ("Waiting for your answer".to_string(), "Status: an update prompt is open".to_string(), true),
        AgentStatus::Patching { current, completed, total } => (
            current.clone(),
            if *total > 0 {
                format!("Progress: {} of {}", (*completed + 1).min(*total), total)
            } else {
                "Progress: starting soon".to_string()
            },
            true,
        ),
        AgentStatus::PatchingInBackground { current } => (
            format!("Updating in the background: {current}"),
            "Status: patching an application that is not open".to_string(),
            true,
        ),
    };

    if let Ok(mut text) = MENU_TEXT.lock() {
        text.status = status_line;
        text.progress = progress_line;
    }
    PATCHING.store(patching, Ordering::SeqCst);
    AWAITING_POLICY.store(matches!(&status, AgentStatus::WaitingForPolicy), Ordering::SeqCst);

    // A window, unlike the menu, is visible without the user having to think to go looking for it —
    // opened the moment there's something to show, closed again once idle.
    match &status {
        AgentStatus::Idle { .. }
        | AgentStatus::AwaitingAnswer
        | AgentStatus::WaitingForPolicy
        | AgentStatus::PatchingInBackground { .. } => crate::progress_window::hide(),
        AgentStatus::Patching { current, completed, total } => crate::progress_window::show_and_update(current, *completed, *total),
    }
}

fn tray_class() -> &'static WindowClass {
    static CLASS: OnceLock<WindowClass> = OnceLock::new();
    CLASS.get_or_init(|| {
        // SAFETY: tray_wnd_proc has the required window-procedure signature, and the class is
        // registered exactly once for the life of the process.
        unsafe { register_class(CLASS_NAME, tray_wnd_proc, std::ptr::null_mut()) }
    })
}

/// Field-by-field, because windows-sys's `GUID` derives no `PartialEq`.
fn guid_eq(a: &windows_sys::core::GUID, b: &windows_sys::core::GUID) -> bool {
    a.data1 == b.data1 && a.data2 == b.data2 && a.data3 == b.data3 && a.data4 == b.data4
}

unsafe extern "system" fn tray_wnd_proc(hwnd: HWND, msg: u32, wparam: WPARAM, lparam: LPARAM) -> isize {
    use windows_sys::Win32::UI::WindowsAndMessaging::WM_LBUTTONUP;

    match msg {
        WM_TRAY_ICON => {
            // The icon reports the mouse event in lparam, not wparam. Both buttons open the popup:
            // a notification-area icon with no primary window has nothing else a left click could
            // usefully do, and users reach for either. The cursor is where the icon is, including
            // when it sits in the overflow area rather than on the taskbar.
            let event = (lparam as u32) & 0xFFFF;
            if event == WM_LBUTTONUP || event == WM_RBUTTONUP {
                let mut cursor = POINT { x: 0, y: 0 };
                GetCursorPos(&mut cursor);
                tray_popup::toggle(panel(), cursor);
            }
            0
        }
        WM_STATUS_CHANGED => {
            let status = PENDING_STATUS.lock().ok().and_then(|mut pending| pending.take());
            if let Some(status) = status {
                apply_status(status);
                refresh_popup();
            }
            0
        }
        WM_POPUP_REFRESH => {
            refresh_popup();
            0
        }
        WM_INSTALLING_CHANGED => {
            apply_shutdown_warning(hwnd);
            0
        }
        WM_UPDATE_NOTICE => {
            let pending = PENDING_UPDATE_NOTICE.lock().ok().and_then(|mut pending| pending.take());
            if let Some((notice, presenting)) = pending {
                crate::update_card::apply(notice, presenting);
            }
            0
        }
        // FALSE holds a shutdown or restart on Windows' page, which shows the registered warning. A sign-out alone goes
        // through: the service's install carries on with nobody signed in.
        WM_QUERYENDSESSION if INSTALLING.load(Ordering::SeqCst) && (lparam as u32) & ENDSESSION_LOGOFF == 0 => {
            logging::info("a shutdown or restart was asked for while Kintsugi is installing Windows updates; Windows is showing the warning");
            0
        }
        WM_NOTIFY_REQUESTED => {
            let queued = PENDING_NOTIFICATIONS
                .lock()
                .map(|mut pending| std::mem::take(&mut *pending))
                .unwrap_or_default();
            for (title, message) in queued {
                show_balloon(hwnd, &title, &message);
            }
            0
        }
        WM_POWERBROADCAST => {
            // Only the display-state setting this window registered for (see `run`) is acted on;
            // the resume/suspend broadcasts every window gets carry no setting and fall through.
            if wparam == PBT_POWERSETTINGCHANGE as usize {
                let setting = lparam as *const POWERBROADCAST_SETTING;
                // SAFETY: for PBT_POWERSETTINGCHANGE, lparam points at a POWERBROADCAST_SETTING
                // that Windows keeps alive for the length of this call; Data is DataLength bytes.
                unsafe {
                    if !setting.is_null() && guid_eq(&(*setting).PowerSetting, &GUID_CONSOLE_DISPLAY_STATE) && (*setting).DataLength >= 1 {
                        crate::presence::record_display_state((*setting).Data[0]);
                    }
                }
            }
            // TRUE: the broadcast was handled.
            1
        }
        WM_SETTINGCHANGE => {
            // Broadcast to every top-level window for any system setting; the theme flip is the
            // one this icon cares about, named in lparam. A hidden WS_OVERLAPPED window still
            // receives broadcasts, which is the only reason this window can learn of it at all.
            if setting_changed_is(lparam, IMMERSIVE_COLOR_SET) {
                retint_icon(hwnd);
            }
            0
        }
        WM_TIMER if wparam == ICON_RETRY_TIMER => {
            show_icon(hwnd);
            0
        }
        WM_DESTROY => {
            PostQuitMessage(0);
            0
        }
        // A new taskbar has none of the old one's icons. Delete first, because Windows also sends
        // this when the taskbar is rebuilt for a DPI change with this icon still on it, and a
        // NIM_ADD for an icon that exists fails.
        _ if msg != 0 && msg == TASKBAR_CREATED.load(Ordering::SeqCst) => {
            logging::info("Explorer created the taskbar (TaskbarCreated); adding the notification-area icon to it");
            remove_icon(hwnd);
            show_icon(hwnd);
            0
        }
        _ => DefWindowProcW(hwnd, msg, wparam, lparam),
    }
}

/// Whether a `WM_SETTINGCHANGE`'s `lparam` names `setting`. The parameter is a pointer to a
/// NUL-terminated UTF-16 string — or null, for the many settings changes that name nothing.
fn setting_changed_is(lparam: LPARAM, setting: &str) -> bool {
    let text = lparam as *const u16;
    if text.is_null() {
        return false;
    }
    let expected = wide(setting);
    // SAFETY: Windows guarantees the string is NUL-terminated and lives for the duration of the
    // message; reading one u16 at a time up to and including the terminator stays inside it.
    // Comparing against a terminated buffer means the walk stops at the first mismatch or at
    // `expected`'s own terminator, whichever comes first.
    expected.iter().enumerate().all(|(index, &wanted)| unsafe { *text.add(index) } == wanted)
}

/// Renders `epoch` in the PC's own local time (not UTC) — what the person looking at the menu
/// actually keeps their clock in.
///
/// Shells out to PowerShell rather than using the `time` crate's own local-offset support, for the
/// same reason the macOS agent shells out to `date`: determining the local UTC offset isn't safely
/// reentrant in a multithreaded program (which this is), and that crate refuses to do it by default
/// rather than be unsound. Falls back to the raw epoch if that fails, which is ugly but never wrong.
///
/// `CREATE_NO_WINDOW` is not optional. This process is a windowed program with no console (see the
/// `windows_subsystem` attribute in `main.rs`), and Windows gives a console program started from
/// one a console window of its own — so without the flag every menu refresh would flash a
/// PowerShell window at the user, the exact thing that change exists to stop.
fn format_due(epoch: u64) -> String {
    use std::os::windows::process::CommandExt;
    use windows_sys::Win32::System::Threading::CREATE_NO_WINDOW;

    // "Thu 20 Nov, 9:00 AM" — day and month in words, so no reader has to wonder which way round
    // the numbers go. Words in the user's culture, so `UTF8_OUTPUT` first: "чт 20 нояб." in the OEM
    // code page would be decoded below as UTF-8 and reach the menu as replacement characters.
    let script = format!(
        "{}[DateTimeOffset]::FromUnixTimeSeconds({epoch}).ToLocalTime().ToString('ddd d MMM, h:mm tt')",
        crate::os_update::UTF8_OUTPUT
    );

    std::process::Command::new(crate::os_update::POWERSHELL)
        .args(["-NoProfile", "-NonInteractive", "-Command", &script])
        .creation_flags(CREATE_NO_WINDOW)
        .output()
        .ok()
        .filter(|output| output.status.success())
        .map(|output| String::from_utf8_lossy(&output.stdout).trim().to_string())
        .filter(|text| !text.is_empty())
        .unwrap_or_else(|| epoch.to_string())
}

#[cfg(test)]
mod tests {
    use super::*;
    use windows_sys::Win32::UI::WindowsAndMessaging::WM_USER;

    #[test]
    fn a_server_greys_install_updates_now_and_says_who_patches_it() {
        assert_eq!(patch_line(true, "Next updates: today 14:00".into(), false, true), (crate::SERVER_PATCHED_FROM_CONSOLE.to_string(), false));
        // A forced run shows its own progress line, and the button stays grey.
        assert_eq!(patch_line(true, "Updating Chrome".into(), true, false), ("Updating Chrome".to_string(), false));
    }

    #[test]
    fn a_pc_keeps_its_status_line_and_button_as_before() {
        for enabled in [true, false] {
            for patching in [true, false] {
                assert_eq!(patch_line(false, "Next updates: today 14:00".into(), patching, enabled), ("Next updates: today 14:00".to_string(), enabled));
            }
        }
    }

    #[test]
    fn copy_into_truncates_to_the_buffer_and_always_terminates() {
        // szInfo and friends are fixed-size arrays that Win32 reads until a NUL — an unterminated
        // one reads off the end of the struct.
        let mut buffer = [0xFFFFu16; 8];

        copy_into(&mut buffer, "a much longer string than fits");

        assert_eq!(buffer[7], 0);
        assert!(buffer[..7].iter().all(|&c| c != 0));
    }

    #[test]
    fn copy_into_writes_a_short_value_with_its_terminator() {
        let mut buffer = [0xFFFFu16; 8];

        copy_into(&mut buffer, "hi");

        assert_eq!(buffer[0], b'h' as u16);
        assert_eq!(buffer[1], b'i' as u16);
        assert_eq!(buffer[2], 0);
    }

    #[test]
    fn copy_into_handles_an_empty_value() {
        let mut buffer = [0xFFFFu16; 4];

        copy_into(&mut buffer, "");

        assert_eq!(buffer[0], 0);
    }

    #[test]
    fn the_tray_callback_message_is_in_the_wm_app_range() {
        // WM_USER is reserved for a window class's own messages and a control could legitimately
        // send one; only WM_APP and above is safe for an application to define.
        assert!(WM_TRAY_ICON >= WM_APP);
        assert!(WM_STATUS_CHANGED >= WM_APP);
        assert!(WM_NOTIFY_REQUESTED >= WM_APP);
        assert!(WM_POPUP_REFRESH >= WM_APP);
        assert!(WM_INSTALLING_CHANGED >= WM_APP);
        assert!(WM_UPDATE_NOTICE >= WM_APP);
        assert!(WM_APP > WM_USER);
    }

    #[test]
    fn the_posted_messages_are_distinct() {
        let messages = [WM_TRAY_ICON, WM_STATUS_CHANGED, WM_NOTIFY_REQUESTED, WM_POPUP_REFRESH, WM_INSTALLING_CHANGED, WM_UPDATE_NOTICE];
        for (index, message) in messages.iter().enumerate() {
            assert!(!messages[index + 1..].contains(message));
        }
    }

    #[test]
    fn notify_before_the_icon_exists_queues_rather_than_dropping() {
        // The scheduler can emit a notification before the UI thread has finished setting up; those
        // should be shown once it has, not silently lost.
        if let Ok(mut pending) = PENDING_NOTIFICATIONS.lock() {
            pending.clear();
        }

        notify("Software updates", "queued before the icon existed");

        let queued = PENDING_NOTIFICATIONS.lock().unwrap();
        assert_eq!(queued.len(), 1);
        assert_eq!(queued[0].1, "queued before the icon existed");
    }

    /// The icon ships in the binary, so a corrupt or wrongly-formatted asset is a build-time
    /// mistake this catches rather than something a user discovers — the same test the Linux
    /// agent keeps over the same bytes.
    #[test]
    fn the_embedded_icon_decodes_to_a_square_rgba_glyph() {
        let decoded = image::load_from_memory_with_format(TRAY_ICON_BYTES, image::ImageFormat::Png)
            .expect("the embedded tray icon should decode")
            .into_rgba8();

        assert!(decoded.width() > 0);
        assert_eq!(decoded.width(), decoded.height());
        // A glyph on transparency: some pixels drawn, some not. All-opaque would mean the asset
        // was flattened onto a background and would paint a square on the taskbar.
        assert!(decoded.pixels().any(|p| p[3] == 0));
        assert!(decoded.pixels().any(|p| p[3] == 255));
    }

    #[test]
    fn mask_rows_are_word_aligned() {
        // CreateIcon hands the mask to CreateBitmap, whose scanlines start on a WORD boundary. A
        // DWORD-aligned (DIB-style) stride would shear every row of a 16- or 24-pixel icon.
        assert_eq!(IconBitmaps::mask_stride(8), 2);
        assert_eq!(IconBitmaps::mask_stride(16), 2);
        assert_eq!(IconBitmaps::mask_stride(20), 4);
        assert_eq!(IconBitmaps::mask_stride(24), 4);
        assert_eq!(IconBitmaps::mask_stride(32), 4);
    }

    #[test]
    fn from_rgba_tints_the_colour_and_keeps_the_alpha() {
        // Two pixels wide, one high: an opaque black pixel and a half-transparent one. Whatever the
        // source colour, the output carries the tint; the alpha — the shape — is untouched.
        let rgba = [0, 0, 0, 255, 10, 20, 30, 128];

        let bitmaps = IconBitmaps::from_rgba(&rgba, 2, 1, Some(0xFF));

        assert_eq!(bitmaps.xor_color, vec![0xFF, 0xFF, 0xFF, 255, 0xFF, 0xFF, 0xFF, 128]);
    }

    #[test]
    fn from_rgba_without_a_tint_keeps_the_colour_in_bgra_order() {
        let bitmaps = IconBitmaps::from_rgba(&[10, 20, 30, 255], 1, 1, None);

        assert_eq!(bitmaps.xor_color, vec![30, 20, 10, 255]);
    }

    #[test]
    fn from_rgba_masks_exactly_the_fully_transparent_pixels() {
        // 9 pixels wide so the mask spans two bytes per row, two rows so the stride is exercised.
        // Only pixel (0, 0) and pixel (8, 1) are fully transparent; a half-transparent pixel is
        // drawn, not masked.
        let mut rgba = vec![0u8; 9 * 2 * 4];
        for pixel in rgba.chunks_exact_mut(4) {
            pixel[3] = 255;
        }
        // Row-major, 4 bytes per pixel, alpha last: (x, y) → (y * 9 + x) * 4 + 3.
        rgba[3] = 0; // (0, 0)
        rgba[(9 + 8) * 4 + 3] = 0; // (8, 1)
        rgba[4 + 3] = 128; // (1, 0), partially transparent

        let bitmaps = IconBitmaps::from_rgba(&rgba, 9, 2, Some(0x00));

        let stride = IconBitmaps::mask_stride(9);
        assert_eq!(stride, 2);
        assert_eq!(bitmaps.and_mask.len(), stride * 2);
        assert_eq!(bitmaps.and_mask[0], 0b1000_0000, "(0, 0) is the top bit of row 0");
        assert_eq!(bitmaps.and_mask[1], 0, "(1, 0) is drawn, not masked");
        assert_eq!(bitmaps.and_mask[stride], 0, "row 1's first byte has no transparent pixel");
        assert_eq!(bitmaps.and_mask[stride + 1], 0b1000_0000, "(8, 1) is the top bit of row 1's second byte");
    }

    /// The bitmaps `from_rgba` lays out are only right if Win32 agrees they are: a wrong stride or
    /// depth is a null handle from `CreateIcon`, which `current_icon` would quietly paper over with
    /// the generic icon — the very state being fixed. Both tints, since that is the whole range.
    #[test]
    fn the_embedded_glyph_becomes_an_icon_for_either_taskbar() {
        for light_taskbar in [true, false] {
            let icon = load_icon(light_taskbar).expect("CreateIcon should accept the glyph");
            assert!(!icon.is_null());
            // SAFETY: the handle was just created by CreateIcon and nothing else holds it.
            unsafe {
                DestroyIcon(icon);
            }
        }
    }

    #[test]
    fn setting_changed_is_reads_the_lparam_string_and_tolerates_null() {
        let theme = wide(IMMERSIVE_COLOR_SET);
        assert!(setting_changed_is(theme.as_ptr() as LPARAM, IMMERSIVE_COLOR_SET));

        let other = wide("Policy");
        assert!(!setting_changed_is(other.as_ptr() as LPARAM, IMMERSIVE_COLOR_SET));

        // A prefix of the name is a different setting, and so is the name with more on the end.
        let prefix = wide("ImmersiveColor");
        assert!(!setting_changed_is(prefix.as_ptr() as LPARAM, IMMERSIVE_COLOR_SET));
        let longer = wide("ImmersiveColorSetX");
        assert!(!setting_changed_is(longer.as_ptr() as LPARAM, IMMERSIVE_COLOR_SET));

        // Most WM_SETTINGCHANGE broadcasts name nothing at all.
        assert!(!setting_changed_is(0, IMMERSIVE_COLOR_SET));
    }
}
