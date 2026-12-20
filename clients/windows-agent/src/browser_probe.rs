//! Windows's half of the browser update feature: finding Chrome and Edge installs, reading the version a running process
//! has loaded, starting an updater (as the right person), and the service's hourly pass and prompt answers. The rules,
//! the server contract and the relaunch schedule are in `browser_updates.rs`, which is the same file in all three agents.
//!
//! **Where installs are.** Per machine: `Program Files` and `Program Files (x86)` (`Google\Chrome\Application`,
//! `Microsoft\Edge\Application`, their updaters under `Google\Update` and `Microsoft\EdgeUpdate`). Per user:
//! `C:\Users\<profile>\AppData\Local\...` for every real profile (not Public, Default, All Users, and never SYSTEM's own,
//! which is not under `C:\Users`). The service is SYSTEM, so HKCU and `%LOCALAPPDATA%` are SYSTEM's and say nothing about
//! people; the profile folders are read from disk.
//!
//! **The running version** is the folder of the `chrome.dll` / `msedge.dll` a running process of that install has loaded
//! (`Application\<version>\chrome.dll`), read with `EnumProcessModulesEx`. The browser keeps the old process, and so the
//! old DLL, until it restarts, while the new version folder is already on disk. A process that cannot be read is left out,
//! so nobody is prompted on a guess.
//!
//! **A per-user updater runs as that person.** `start_as_user` goes through the signed-in sessions
//! (`presence::user_sessions`), takes each one's user token with `WTSQueryUserToken`, matches its profile folder
//! (`GetUserProfileDirectoryW`) to the install's, and starts the updater with `CreateProcessAsUserW` and that person's own
//! environment block, hidden, on their desktop. Never as SYSTEM against SYSTEM's own profile. A profile nobody is signed in
//! to waits (logged) until they are. The relaunch is the tray's, in the person's own session: see `browser_prompt`.

use std::path::{Path, PathBuf};
use std::sync::Mutex;

use anyhow::{Context, Result};

use crate::browser_updates::{
    self as core, due_updaters, evaluate, App, BrowserReply, Install, Saved, Scan, Scope, UpdaterRun, UPDATER_ARGS,
};
use crate::config::{self, Config};
use crate::logging;

/// The same switch as the restart prompts: nothing is shown unless an administrator created `browser-relaunch-enabled`
/// in the state directory (which a standard user cannot write). Starting an updater does not depend on it.
pub fn prompts_enabled() -> bool {
    config::browser_relaunch_flag_path().exists()
}

/// The poll rescans the PC at most this often.
const RESCAN_SECS: i64 = 60;

fn rel_app_dir(app: App) -> &'static str {
    match app {
        App::Chrome => r"Google\Chrome\Application",
        App::Edge => r"Microsoft\Edge\Application",
    }
}

fn rel_updater(app: App) -> &'static str {
    match app {
        App::Chrome => r"Google\Update\GoogleUpdate.exe",
        App::Edge => r"Microsoft\EdgeUpdate\MicrosoftEdgeUpdate.exe",
    }
}

pub fn exe_name(app: App) -> &'static str {
    match app {
        App::Chrome => "chrome.exe",
        App::Edge => "msedge.exe",
    }
}

/// The DLL whose folder is the version a process runs.
fn dll_name(app: App) -> &'static str {
    match app {
        App::Chrome => "chrome.dll",
        App::Edge => "msedge.dll",
    }
}

/// The browser's own restart page, the fallback when closing the windows does not end its processes.
pub fn restart_url(app: App) -> &'static str {
    match app {
        App::Chrome => "chrome://restart",
        App::Edge => "edge://restart",
    }
}

/// How this PC looks at itself, so that finding installs is tested with no browser and no profile.
pub trait Host {
    /// Real profile folders, `C:\Users\<name>`.
    fn profiles(&self) -> Vec<PathBuf>;
    fn program_files(&self) -> Vec<PathBuf>;
    fn is_file(&self, path: &Path) -> bool;
    /// Names of the folders directly under `path`.
    fn subdirs(&self, path: &Path) -> Vec<String>;
    /// The version folders of the browser's DLL loaded by running processes whose image is under `app_dir`.
    fn running_versions(&self, app: App, app_dir: &Path) -> Vec<String>;
    /// The same, or `None` when the processes could not be listed or one of the browser's own processes could not
    /// be read. Reporting needs the difference: an unread process is not evidence that nothing old is running.
    fn running_versions_checked(&self, app: App, app_dir: &Path) -> Option<Vec<String>> {
        Some(self.running_versions(app, app_dir))
    }
}

fn lower(path: &Path) -> String {
    path.to_string_lossy().to_lowercase()
}

/// The newest version folder that holds the browser's DLL (an empty leftover folder is not a version).
fn newest_version(host: &dyn Host, app: App, dir: &Path) -> Option<String> {
    host.subdirs(dir)
        .into_iter()
        .filter_map(|name| Some((core::parse_version(&name)?, name)))
        .filter(|(_, name)| host.is_file(&dir.join(name).join(dll_name(app))))
        .max_by(|a, b| core::compare(&a.0, &b.0))
        .map(|(_, name)| name)
}

/// Every install of `app`: per machine and per user.
pub fn find_installs(host: &dyn Host, app: App) -> Vec<Install> {
    let roots = core::dedupe_paths(host.program_files());
    let machine_updater = roots.iter().map(|root| root.join(rel_updater(app))).find(|path| host.is_file(path));
    let mut candidates: Vec<(Scope, PathBuf, Option<PathBuf>)> =
        roots.iter().map(|root| (Scope::Machine, root.join(rel_app_dir(app)), machine_updater.clone())).collect();
    for profile in host.profiles() {
        let local = profile.join(r"AppData\Local");
        let updater = Some(local.join(rel_updater(app))).filter(|path| host.is_file(path));
        candidates.push((Scope::User { profile }, local.join(rel_app_dir(app)), updater));
    }
    let mut seen = std::collections::HashSet::new();
    candidates
        .into_iter()
        .filter(|(_, dir, _)| seen.insert(lower(dir)))
        .filter_map(|(scope, dir, updater)| {
            let disk = newest_version(host, app, &dir)?;
            let running = host.running_versions(app, &dir);
            Some(Install { app, scope, dir, updater, disk, running })
        })
        .collect()
}

/// What the running-browser read found, and whether it was complete.
#[derive(Debug, Default, PartialEq, Eq)]
pub struct RunningBrowsers {
    /// A browser version a running process still holds after a newer one was staged on disk, and whether that
    /// install is one person's own.
    pub stale: Vec<(App, bool, String)>,
    /// Every install's processes were listed and every one of the browser's own processes was read. Only then can
    /// the server take the absence of an older running version as evidence that it has gone (a restart).
    pub complete: bool,
}

/// The uninstall entry already names a staged browser version, so without this the inventory reports the browser
/// as patched until it restarts (the case the relaunch prompt exists for). `system_info::running_browser_observations`
/// reports these as additional versions, so the server's known-exploited check sees the code actually running. Only
/// versions older than the newest on disk count. A process that cannot be read makes the read incomplete; the server
/// then keeps an earlier running-version finding open rather than reading the gap as a restart.
pub fn stale_running(host: &dyn Host) -> RunningBrowsers {
    let mut found = RunningBrowsers { stale: Vec::new(), complete: true };
    for install in installs_of(host, App::ALL) {
        let Some(running) = host.running_versions_checked(install.app, &install.dir) else {
            found.complete = false;
            continue;
        };
        let Some(disk) = core::parse_version(&install.disk) else { continue };
        let per_user = matches!(install.scope, Scope::User { .. });
        for version in running {
            if core::parse_version(&version).is_some_and(|running| core::compare(&running, &disk).is_lt())
                && !found.stale.contains(&(install.app, per_user, version.clone()))
            {
                found.stale.push((install.app, per_user, version));
            }
        }
    }
    found
}

/// Every install of every browser in `apps`.
fn installs_of(host: &dyn Host, apps: impl IntoIterator<Item = App>) -> Vec<Install> {
    apps.into_iter().flat_map(|app| find_installs(host, app)).collect()
}

/// Looks at the PC against the saved plan: updates the cycle and returns what the plan calls for.
pub fn refresh(host: &dyn Host, saved: &mut Saved, now: i64, enabled: bool) -> Scan {
    let plan = saved.active_plan(now).to_vec();
    let installs = installs_of(host, plan.iter().map(|entry| entry.app));
    let scan = evaluate(&installs, &plan);
    saved.apply_scan(&scan.relaunch, now, enabled);
    scan
}

// -------------------------------------------------------------------------------------------------
// The service: the plan, the scan, the updaters, the prompt answers
// -------------------------------------------------------------------------------------------------

/// Held for every load-modify-save of the state file: the hourly pass and the tray's polls run on different threads.
static STATE_LOCK: Mutex<()> = Mutex::new(());

fn now_epoch() -> i64 {
    crate::restart_prompt::now_epoch()
}

fn fetch_plan(client: &reqwest::blocking::Client, config: &Config, serial_number: &str) -> Result<Vec<core::Entry>> {
    let response = client
        .post(config.browser_updates_url())
        .header("Content-Type", "application/json")
        .body(core::plan_request_body(serial_number))
        .send()
        .context("the request could not be sent")?;
    anyhow::ensure!(response.status().is_success(), "the server rejected the request (HTTP {})", response.status());
    core::parse_plan_response(&response.text().context("could not read the response")?)
}

/// Why the browser update pass stands down on this host, or `None` to run it (IP-1128). On a server it does nothing: it
/// updates a browser by itself, and on a server only an administrator's forced run patches anything. Nothing is lost,
/// because a server's own patch run (IP-1131) installs every pending application, browsers included. Pure, so it is
/// pinned by tests; kept identical in the Linux agent's `browser_probe`.
fn server_hold(is_server: bool) -> Option<&'static str> {
    is_server.then_some("this is a server, patched only from the admin console")
}

/// What the service calls after each hourly check-in: fetch the plan, look, start the updaters that are due. Never fails
/// and never panics out; a failed fetch or an empty plan does nothing.
pub fn run(client: &reqwest::blocking::Client, config: &Config, serial_number: &str, is_server: bool) {
    if let Some(reason) = server_hold(is_server) {
        logging::info(&format!("browser updates: skipped: {reason}"));
        return;
    }
    let attempt = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
        let plan = match fetch_plan(client, config, serial_number) {
            Ok(plan) => plan,
            Err(err) => {
                logging::warn(&format!("could not get the browser update plan, so nothing is done: {err:#}"));
                return;
            }
        };
        let _state = STATE_LOCK.lock().unwrap_or_else(|poisoned| poisoned.into_inner());
        let path = config::browser_updates_state_path();
        let mut saved = Saved::load(&path);
        let now = now_epoch();
        saved.set_plan(plan, now);
        if saved.plan.is_empty() {
            saved.save(&path);
            return;
        }
        let enabled = prompts_enabled();
        let scan = refresh(&SystemHost, &mut saved, now, enabled);
        for note in &scan.notes {
            logging::info(&format!("browser updates: {note}"));
        }
        if !scan.relaunch.is_empty() && !enabled {
            logging::info("browser updates: a browser needs to be restarted to finish its update, but the relaunch prompt is off");
        }
        let due: Vec<UpdaterRun> = saved.updaters_due(&scan.updaters, now).into_iter().cloned().collect();
        for run in due {
            match start_updater(&run) {
                Ok(true) => {
                    logging::info(&format!("browser updates: started the {} updater for a version below the fixed one", run.app.display_name()));
                    saved.note_updater_started(&run, now);
                }
                Ok(false) => logging::info(&format!("browser updates: nobody from the profile of a per-user {} install is signed in; its updater waits", run.app.display_name())),
                Err(err) => logging::warn(&format!("browser updates: could not start the {} updater: {err:#}", run.app.display_name())),
            }
        }
        saved.updater_started.retain(|_, at| now - *at < 24 * 3600);
        saved.save(&path);
    }));
    if attempt.is_err() {
        logging::warn("the browser update pass failed unexpectedly; the check-in goes on");
    }
}

/// Answers a [`crate::queue::RequestKind::BrowserPrompt`]: the tray's words in, a JSON [`BrowserReply`] out. Anything
/// unreadable, and everything while the prompts are off, gets "nothing".
pub fn answer(body: &str) -> String {
    let nothing = || serde_json::to_string(&BrowserReply::default()).unwrap_or_default();
    let Some((command, presenting)) = core::parse_request(body) else { return nothing() };
    if !prompts_enabled() {
        return nothing();
    }
    let _state = STATE_LOCK.lock().unwrap_or_else(|poisoned| poisoned.into_inner());
    let path = config::browser_updates_state_path();
    let mut saved = Saved::load(&path);
    let now = now_epoch();
    // Cheap enough once a minute, and it is what notices that the person has restarted the browser.
    if saved.cycle.is_some() && now - saved.scanned_at >= RESCAN_SECS {
        refresh(&SystemHost, &mut saved, now, true);
    }
    let reply = core::answer_with(&mut saved, command, now, crate::restart_watch::local_minute_of_day(), presenting);
    saved.save(&path);
    serde_json::to_string(&reply).unwrap_or_else(|_| nothing())
}

/// `--diagnose-browsers [fixed-version]`: read-only. Writes no log, starts nothing, closes nothing.
pub fn diagnose(fixed: Option<&str>) -> String {
    core::describe(&installs_of(&SystemHost, App::ALL), fixed, prompts_enabled())
}

// -------------------------------------------------------------------------------------------------
// Starting an updater
// -------------------------------------------------------------------------------------------------

/// Starts one updater and does not wait for it. `Ok(false)`: a per-user install nobody is signed in for.
fn start_updater(run: &UpdaterRun) -> Result<bool> {
    match &run.scope {
        Scope::Machine => {
            use std::os::windows::process::CommandExt;
            const CREATE_NO_WINDOW: u32 = 0x0800_0000;
            std::process::Command::new(&run.updater).args(UPDATER_ARGS).creation_flags(CREATE_NO_WINDOW).spawn().context("could not start the updater")?;
            Ok(true)
        }
        Scope::User { profile } => start_as_user(profile, &run.updater),
    }
}

/// Starts `exe` (with [`UPDATER_ARGS`]) in the session of whoever is signed in with this profile, as them and with their
/// environment. `Ok(false)` when nobody from that profile is signed in.
fn start_as_user(profile: &Path, exe: &Path) -> Result<bool> {
    use windows_sys::Win32::Foundation::{CloseHandle, HANDLE};
    use windows_sys::Win32::System::RemoteDesktop::WTSQueryUserToken;

    for (session, _) in crate::presence::user_sessions()? {
        let mut token: HANDLE = std::ptr::null_mut();
        // SAFETY: a valid out-pointer; needs SE_TCB_NAME, which the service has as SYSTEM.
        if unsafe { WTSQueryUserToken(session, &mut token) } == 0 {
            continue;
        }
        let started = match token_profile(token) {
            Some(dir) if lower(&dir) == lower(profile) => Some(create_as(token, exe)),
            _ => None,
        };
        // SAFETY: handed to us by WTSQueryUserToken and not used again.
        unsafe { CloseHandle(token) };
        if let Some(result) = started {
            return result.map(|()| true);
        }
    }
    Ok(false)
}

/// The profile folder of the person a token belongs to.
pub(crate) fn token_profile(token: windows_sys::Win32::Foundation::HANDLE) -> Option<PathBuf> {
    use windows_sys::Win32::UI::Shell::GetUserProfileDirectoryW;

    let mut buffer = [0u16; 520];
    let mut length = buffer.len() as u32;
    // SAFETY: `buffer` holds `length` UTF-16 units and lives across the call; a user token with query rights.
    if unsafe { GetUserProfileDirectoryW(token, buffer.as_mut_ptr(), &mut length) } == 0 {
        return None;
    }
    let end = buffer.iter().position(|&c| c == 0).unwrap_or(buffer.len());
    Some(PathBuf::from(String::from_utf16_lossy(&buffer[..end])))
}

/// `CreateProcessAsUserW` with the person's own token and environment block, hidden, on their default desktop.
fn create_as(token: windows_sys::Win32::Foundation::HANDLE, exe: &Path) -> Result<()> {
    use windows_sys::Win32::Foundation::CloseHandle;
    use windows_sys::Win32::System::Environment::{CreateEnvironmentBlock, DestroyEnvironmentBlock};
    use windows_sys::Win32::System::Threading::{CreateProcessAsUserW, CREATE_NO_WINDOW, CREATE_UNICODE_ENVIRONMENT, PROCESS_INFORMATION, STARTUPINFOW};

    use crate::win32::wide;

    let mut environment = std::ptr::null_mut();
    // SAFETY: a valid token and out-pointer. Without the person's own environment the updater would see SYSTEM's folders.
    if unsafe { CreateEnvironmentBlock(&mut environment, token, 0) } == 0 {
        anyhow::bail!("could not build the person's environment ({})", std::io::Error::last_os_error());
    }
    let exe_wide = wide(&exe.to_string_lossy());
    let mut command_line = wide(&format!("\"{}\" {}", exe.to_string_lossy(), UPDATER_ARGS.join(" ")));
    let mut desktop = wide(r"winsta0\default");
    // SAFETY: all-zero STARTUPINFOW/PROCESS_INFORMATION are valid; `cb` is set below.
    let mut startup: STARTUPINFOW = unsafe { std::mem::zeroed() };
    startup.cb = std::mem::size_of::<STARTUPINFOW>() as u32;
    startup.lpDesktop = desktop.as_mut_ptr();
    let mut information: PROCESS_INFORMATION = unsafe { std::mem::zeroed() };
    // SAFETY: a primary token, NUL-terminated strings with a mutable command line, an environment block that lives until
    // after the call, and correctly sized structures.
    let created = unsafe {
        CreateProcessAsUserW(
            token,
            exe_wide.as_ptr(),
            command_line.as_mut_ptr(),
            std::ptr::null(),
            std::ptr::null(),
            0,
            CREATE_NO_WINDOW | CREATE_UNICODE_ENVIRONMENT,
            environment,
            std::ptr::null(),
            &startup,
            &mut information,
        )
    };
    let error = std::io::Error::last_os_error();
    // SAFETY: built above and no longer needed.
    unsafe { DestroyEnvironmentBlock(environment) };
    if created == 0 {
        anyhow::bail!("could not start the updater as the signed-in person ({error})");
    }
    // SAFETY: handles CreateProcessAsUserW returned; the updater is not waited for.
    unsafe {
        CloseHandle(information.hThread);
        CloseHandle(information.hProcess);
    }
    Ok(())
}

// -------------------------------------------------------------------------------------------------
// The real PC
// -------------------------------------------------------------------------------------------------

/// Folders under `C:\Users` that are not people.
const NOT_PROFILES: [&str; 5] = ["public", "default", "default user", "all users", "defaultuser0"];

pub struct SystemHost;

impl Host for SystemHost {
    fn profiles(&self) -> Vec<PathBuf> {
        let drive = std::env::var("SystemDrive").unwrap_or_else(|_| "C:".to_string());
        let Ok(entries) = std::fs::read_dir(format!(r"{drive}\Users")) else { return Vec::new() };
        entries
            .flatten()
            .filter(|entry| entry.path().is_dir())
            .filter(|entry| !NOT_PROFILES.iter().any(|skip| entry.file_name().to_string_lossy().eq_ignore_ascii_case(skip)))
            .map(|entry| entry.path())
            .collect()
    }

    fn program_files(&self) -> Vec<PathBuf> {
        ["ProgramFiles", "ProgramFiles(x86)", "ProgramW6432"].iter().filter_map(|name| std::env::var_os(name)).map(PathBuf::from).collect()
    }

    fn is_file(&self, path: &Path) -> bool {
        path.is_file()
    }

    fn subdirs(&self, path: &Path) -> Vec<String> {
        let Ok(entries) = std::fs::read_dir(path) else { return Vec::new() };
        entries.flatten().filter(|entry| entry.path().is_dir()).map(|entry| entry.file_name().to_string_lossy().into_owned()).collect()
    }

    fn running_versions(&self, app: App, app_dir: &Path) -> Vec<String> {
        read_running(app, app_dir, false).unwrap_or_default()
    }

    fn running_versions_checked(&self, app: App, app_dir: &Path) -> Option<Vec<String>> {
        read_running(app, app_dir, true)
    }
}

/// The running versions of one install. With `strict`, a failed process list or an unreadable browser process is
/// `None`; without it they are left out, as the relaunch has always done.
fn read_running(app: App, app_dir: &Path, strict: bool) -> Option<Vec<String>> {
    let folder = crate::running_apps::normalize(&app_dir.to_string_lossy());
    let processes = match crate::running_apps::running_processes() {
        Ok(processes) => processes,
        Err(_) if strict => return None,
        Err(_) => return Some(Vec::new()),
    };
    let mut versions = Vec::new();
    for (pid, image) in &processes {
        if !crate::running_apps::is_under(image, &folder) || image.rsplit('\\').next() != Some(exe_name(app)) {
            continue;
        }
        match read_loaded_version(*pid, dll_name(app)) {
            Ok(Some(version)) => versions.push(version),
            // Helper processes (crashpad, for one) never load the browser DLL: read, nothing to report.
            Ok(None) => {}
            Err(()) if strict => return None,
            Err(()) => {}
        }
    }
    versions.sort();
    versions.dedup();
    Some(versions)
}

/// The version folder of `dll` as loaded by process `pid` (`...\Application\<version>\chrome.dll`), `Ok(None)` when the
/// process was read and has not loaded it, `Err` when it could not be opened or its modules listed (it may have exited).
fn read_loaded_version(pid: u32, dll: &str) -> Result<Option<String>, ()> {
    use windows_sys::Win32::Foundation::{CloseHandle, HMODULE};
    use windows_sys::Win32::System::ProcessStatus::{K32EnumProcessModulesEx, K32GetModuleFileNameExW, LIST_MODULES_ALL};
    use windows_sys::Win32::System::Threading::{OpenProcess, PROCESS_QUERY_INFORMATION, PROCESS_VM_READ};

    // SAFETY: plain call; a null handle is checked.
    let process = unsafe { OpenProcess(PROCESS_QUERY_INFORMATION | PROCESS_VM_READ, 0, pid) };
    if process.is_null() {
        return Err(());
    }
    let mut modules: Vec<HMODULE> = vec![std::ptr::null_mut(); 4096];
    let mut needed = 0u32;
    let bytes = (modules.len() * std::mem::size_of::<HMODULE>()) as u32;
    // SAFETY: `modules` is `bytes` long and lives across the call.
    let listed = unsafe { K32EnumProcessModulesEx(process, modules.as_mut_ptr(), bytes, &mut needed, LIST_MODULES_ALL) };
    let mut found = None;
    if listed != 0 {
        modules.truncate((needed.min(bytes) as usize) / std::mem::size_of::<HMODULE>());
        let mut buffer = vec![0u16; 1024];
        for module in modules {
            // SAFETY: `buffer` holds `len` UTF-16 units and lives across the call.
            let length = unsafe { K32GetModuleFileNameExW(process, module, buffer.as_mut_ptr(), buffer.len() as u32) } as usize;
            let path = String::from_utf16_lossy(&buffer[..length.min(buffer.len())]);
            let mut parts = path.rsplit('\\');
            if parts.next().is_some_and(|name| name.eq_ignore_ascii_case(dll)) {
                found = parts.next().map(str::to_string);
                break;
            }
        }
    }
    // SAFETY: opened above and not used again.
    unsafe { CloseHandle(process) };
    if listed == 0 { Err(()) } else { Ok(found) }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::collections::{HashMap, HashSet};

    /// IP-1128: the pass stands down on a server, and runs on a PC exactly as before.
    #[test]
    fn the_pass_stands_down_on_a_server_and_runs_elsewhere() {
        assert!(server_hold(true).is_some());
        assert_eq!(server_hold(false), None);
    }

    const NOW: i64 = 1_800_000_000;
    const FIXED: &str = "131.0.6778.108";
    const PF: &str = r"C:\Program Files";
    const PF86: &str = r"C:\Program Files (x86)";

    /// A PC made of tables. Paths are compared lower-cased, as Windows does.
    #[derive(Default)]
    struct FakeHost {
        profiles: Vec<PathBuf>,
        roots: Vec<PathBuf>,
        files: HashSet<String>,
        dirs: HashMap<String, Vec<String>>,
        running: HashMap<String, Vec<String>>,
        /// Install folders whose browser processes could not be read.
        unreadable: HashSet<String>,
    }

    impl FakeHost {
        fn pc() -> Self {
            Self { roots: vec![PathBuf::from(PF), PathBuf::from(PF86)], ..Self::default() }
        }

        /// A browser installed under `base` (a folder holding `Google\...`), with these version folders and an updater.
        fn install(&mut self, app: App, base: &str, versions: &[&str], updater_base: &str) {
            let dir = PathBuf::from(base).join(rel_app_dir(app));
            for version in versions {
                self.files.insert(lower(&dir.join(version).join(dll_name(app))));
            }
            self.dirs.insert(lower(&dir), versions.iter().map(|v| v.to_string()).collect());
            self.files.insert(lower(&PathBuf::from(updater_base).join(rel_updater(app))));
        }

        fn run(&mut self, app: App, base: &str, versions: &[&str]) {
            self.running.insert(lower(&PathBuf::from(base).join(rel_app_dir(app))), versions.iter().map(|v| v.to_string()).collect());
        }
    }

    impl Host for FakeHost {
        fn profiles(&self) -> Vec<PathBuf> {
            self.profiles.clone()
        }
        fn program_files(&self) -> Vec<PathBuf> {
            self.roots.clone()
        }
        fn is_file(&self, path: &Path) -> bool {
            self.files.contains(&lower(path))
        }
        fn subdirs(&self, path: &Path) -> Vec<String> {
            self.dirs.get(&lower(path)).cloned().unwrap_or_default()
        }
        fn running_versions(&self, _app: App, app_dir: &Path) -> Vec<String> {
            self.running.get(&lower(app_dir)).cloned().unwrap_or_default()
        }
        fn running_versions_checked(&self, app: App, app_dir: &Path) -> Option<Vec<String>> {
            (!self.unreadable.contains(&lower(app_dir))).then(|| self.running_versions(app, app_dir))
        }
    }

    fn plan(app: App, fixed: &str) -> Vec<core::Entry> {
        vec![core::Entry { app, fixed_version: fixed.to_string(), cves: vec!["CVE-2026-0001".to_string()] }]
    }

    fn scan(host: &FakeHost, app: App, fixed: &str) -> Scan {
        evaluate(&find_installs(host, app), &plan(app, fixed))
    }

    #[test]
    fn a_running_version_older_than_the_staged_one_is_reported_once_per_install_scope() {
        let mut host = FakeHost::pc();
        host.install(App::Chrome, PF, &["156.0.8078.80", "159.0.8154.108"], PF86);
        host.run(App::Chrome, PF, &["156.0.8078.80", "156.0.8078.80", "159.0.8154.108"]);
        host.install(App::Edge, PF86, &["159.0.4402.55"], PF86);
        host.run(App::Edge, PF86, &["159.0.4402.55"]);
        let profile = PathBuf::from(r"C:\Users\person");
        host.profiles.push(profile.clone());
        let user = profile.join(r"AppData\Local");
        host.install(App::Chrome, &user.to_string_lossy(), &["155.0.1.1", "159.0.8154.108"], &user.to_string_lossy());
        host.run(App::Chrome, &user.to_string_lossy(), &["155.0.1.1"]);

        assert_eq!(stale_running(&host), RunningBrowsers {
            stale: vec![
                (App::Chrome, false, "156.0.8078.80".to_string()),
                (App::Chrome, true, "155.0.1.1".to_string()),
            ],
            complete: true,
        });
    }

    #[test]
    fn nothing_running_or_an_unparseable_version_is_a_complete_read_with_nothing_stale() {
        let mut host = FakeHost::pc();
        host.install(App::Chrome, PF, &["156.0.8078.80", "159.0.8154.108"], PF86);
        assert_eq!(stale_running(&host), RunningBrowsers { stale: vec![], complete: true });
        host.run(App::Chrome, PF, &["not-a-version"]);
        assert_eq!(stale_running(&host), RunningBrowsers { stale: vec![], complete: true });
    }

    /// An unread process is not a restart: the server must not close a running-version finding on it.
    #[test]
    fn an_unreadable_browser_process_makes_the_read_incomplete_but_keeps_what_was_read() {
        let mut host = FakeHost::pc();
        host.install(App::Chrome, PF, &["156.0.8078.80", "159.0.8154.108"], PF86);
        host.run(App::Chrome, PF, &["156.0.8078.80"]);
        host.install(App::Edge, PF86, &["150.0.1.1", "159.0.4402.55"], PF86);
        host.run(App::Edge, PF86, &["150.0.1.1"]);
        host.unreadable.insert(lower(&PathBuf::from(PF86).join(rel_app_dir(App::Edge))));
        assert_eq!(stale_running(&host), RunningBrowsers {
            stale: vec![(App::Chrome, false, "156.0.8078.80".to_string())],
            complete: false,
        });
    }

    #[test]
    fn chrome_below_fixed_with_the_update_downloaded_needs_a_relaunch() {
        let mut host = FakeHost::pc();
        host.install(App::Chrome, PF, &["131.0.6778.86", "131.0.6778.108"], PF86);
        host.run(App::Chrome, PF, &["131.0.6778.86"]);

        let scan = scan(&host, App::Chrome, FIXED);

        assert_eq!(scan.relaunch, vec![App::Chrome]);
        assert!(scan.updaters.is_empty(), "the updater has nothing to fetch");
    }

    #[test]
    fn chrome_below_fixed_with_nothing_downloaded_starts_the_machine_updater_found_in_the_other_program_files() {
        let mut host = FakeHost::pc();
        host.install(App::Chrome, PF, &["131.0.6778.86"], PF86);

        let scan = scan(&host, App::Chrome, FIXED);

        assert!(scan.relaunch.is_empty());
        assert_eq!(scan.updaters.len(), 1);
        assert_eq!((scan.updaters[0].scope.clone(), scan.updaters[0].updater.clone()), (Scope::Machine, PathBuf::from(r"C:\Program Files (x86)\Google\Update\GoogleUpdate.exe")));
    }

    #[test]
    fn edge_has_its_own_updater() {
        let mut host = FakeHost::pc();
        host.install(App::Edge, PF86, &["130.0.2849.50"], PF86);

        let scan = scan(&host, App::Edge, "131.0.2903.51");

        assert_eq!(scan.updaters[0].updater, PathBuf::from(r"C:\Program Files (x86)\Microsoft\EdgeUpdate\MicrosoftEdgeUpdate.exe"));
    }

    #[test]
    fn at_or_above_fixed_nothing_is_done() {
        let mut host = FakeHost::pc();
        host.install(App::Chrome, PF, &["132.0.1.2"], PF86);
        host.run(App::Chrome, PF, &["131.0.6778.108"]);
        let at_fixed = scan(&host, App::Chrome, FIXED);
        assert!(at_fixed.relaunch.is_empty() && at_fixed.updaters.is_empty());
    }

    #[test]
    fn a_per_user_install_is_found_for_every_profile_and_its_updater_is_the_persons_own() {
        let mut host = FakeHost::pc();
        host.profiles = vec![PathBuf::from(r"C:\Users\alice"), PathBuf::from(r"C:\Users\bob")];
        let alice = r"C:\Users\alice\AppData\Local";
        host.install(App::Chrome, alice, &["131.0.6778.86"], alice);

        let scan = scan(&host, App::Chrome, FIXED);

        assert_eq!(scan.updaters.len(), 1, "bob has none");
        assert_eq!(scan.updaters[0].scope, Scope::User { profile: PathBuf::from(r"C:\Users\alice") }, "started as that person, not as SYSTEM");
        assert_eq!(scan.updaters[0].updater, PathBuf::from(r"C:\Users\alice\AppData\Local\Google\Update\GoogleUpdate.exe"));
    }

    #[test]
    fn a_per_user_install_waiting_for_a_restart_is_a_relaunch_and_the_machine_one_alongside_is_judged_on_its_own() {
        let mut host = FakeHost::pc();
        host.profiles = vec![PathBuf::from(r"C:\Users\alice")];
        let alice = r"C:\Users\alice\AppData\Local";
        host.install(App::Chrome, alice, &["131.0.6778.108"], alice);
        host.run(App::Chrome, alice, &["131.0.6778.86"]);
        host.install(App::Chrome, PF, &["131.0.6778.86"], PF86);

        let scan = scan(&host, App::Chrome, FIXED);

        assert_eq!(scan.relaunch, vec![App::Chrome]);
        assert_eq!(scan.updaters.len(), 1);
        assert_eq!(scan.updaters[0].scope, Scope::Machine);
    }

    #[test]
    fn a_folder_without_the_browser_dll_is_not_a_version_and_garbage_names_are_skipped() {
        let mut host = FakeHost::pc();
        host.install(App::Chrome, PF, &["131.0.6778.86", "junk"], PF86);
        let dir = PathBuf::from(PF).join(rel_app_dir(App::Chrome));
        host.dirs.get_mut(&lower(&dir)).unwrap().push("140.0.0.0".to_string()); // no chrome.dll in it

        assert_eq!(find_installs(&host, App::Chrome)[0].disk, "131.0.6778.86");
    }

    #[test]
    fn two_folders_of_one_machine_updater_are_started_once() {
        let mut host = FakeHost::pc();
        host.install(App::Chrome, PF, &["131.0.6778.86"], PF86);
        host.install(App::Chrome, PF86, &["131.0.6778.86"], PF86);

        assert_eq!(scan(&host, App::Chrome, FIXED).updaters.len(), 1);
    }

    #[test]
    fn with_the_switch_off_there_is_no_cycle_and_no_prompt_but_the_updater_is_still_due() {
        let mut host = FakeHost::pc();
        host.install(App::Chrome, PF, &["131.0.6778.86"], PF86);
        host.install(App::Edge, PF86, &["131.0.2903.51"], PF86);
        host.run(App::Edge, PF86, &["130.0.0.1"]);
        let mut saved = Saved::default();
        saved.set_plan([plan(App::Chrome, FIXED), plan(App::Edge, "131.0.2903.51")].concat(), NOW);

        let scan = refresh(&host, &mut saved, NOW, false);

        assert_eq!(scan.updaters.len(), 1, "the updater does not wait for the switch");
        assert_eq!(due_updaters(&scan.updaters, &saved.updater_started, NOW).len(), 1);
        assert_eq!(scan.relaunch, vec![App::Edge]);
        assert_eq!(saved.cycle, None, "but nobody is prompted, and no deadline has started");

        let on = refresh(&host, &mut saved, NOW, true);
        assert_eq!(on.relaunch, vec![App::Edge]);
        assert!(saved.cycle.is_some());
    }

    #[test]
    fn a_stale_plan_is_not_acted_on() {
        let mut host = FakeHost::pc();
        host.install(App::Chrome, PF, &["131.0.6778.86"], PF86);
        let mut saved = Saved::default();
        saved.set_plan(plan(App::Chrome, FIXED), NOW - core::PLAN_MAX_AGE_SECS - 1);

        let scan = refresh(&host, &mut saved, NOW, true);

        assert!(scan.updaters.is_empty() && scan.relaunch.is_empty());
    }
}
