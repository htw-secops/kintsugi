//! Linux's half of the browser update feature: finding Chrome and Edge installs, reading the version a running process
//! has, starting the update, and the root service's hourly pass and prompt answers. The rules, the server contract and the
//! relaunch schedule are in `browser_updates.rs`, which is the same file in all three agents. Read the Windows
//! `browser_probe.rs` first: this is the same shape.
//!
//! **Where installs are.** Only what the vendors ship for Linux, and nothing else is invented:
//! - the vendor package, `google-chrome-stable` (in `/opt/google/chrome`) and `microsoft-edge-stable` (in
//!   `/opt/microsoft/msedge`), asked of the host's own package manager (`dpkg-query` on apt hosts, `rpm -q` on dnf, yum
//!   and zypper hosts). Pacman and apk have no vendor package, so they find none. This install is [`Scope::Machine`];
//! - the Flatpak apps `com.google.Chrome` and `com.microsoft.Edge`, system-wide ([`Scope::Machine`]) and for every real
//!   user (uid 1000 up, a home folder on disk), asked with `flatpak info`. A per-user one is asked **as that user**
//!   ([`Scope::User`]), never as root against root's own Flatpak data.
//!
//! **The updater is the package manager, for that one package.** A package install gets the host's own manager with
//! `--only-upgrade` semantics (`apt-get install --only-upgrade <package>`, `dnf upgrade <package>`, ...): it never
//! uninstalls, reinstalls or downloads an installer by hand, and never touches another package (apart from what the
//! package itself depends on, which is the manager's call). A Flatpak gets `flatpak update <app id>`, `--system` as root
//! or `--user` as that person. The package name and app id come from the validated [`App`] and nowhere else, so no text
//! from the server is ever on a command line. Each command is killed after [`UPDATER_TIMEOUT`]. A manager that is busy
//! (another apt, an unattended upgrade) is not a failure: the cool-down is not spent and the next pass tries again.
//!
//! **The running version.** For a package install, a browser the update replaced keeps running from a file that is gone:
//! `/proc/<pid>/exe` reads `/opt/google/chrome/chrome (deleted)`. That is the signal, and the old file is still
//! executable through that link, so its own `--version` says what is running. A process whose exe is not deleted runs
//! the build on disk and is not old. Anything that cannot be read, or does not print a version, is left out: **nobody is
//! prompted on a guess**. Two guards, because `/proc` is partly the people's: the process must be in this process's mount
//! namespace (a user can mount their own file at `/opt/google/chrome/chrome` in a namespace of their own, run it and
//! delete it), and the old binary is run **as the process's owner**, never as root. Processes are deduplicated by inode,
//! so a browser's twenty helpers cost one `--version`. A Flatpak's running build is not read at all (its commit is in
//! `/.flatpak-info`, which names no version), so a Flatpak install gets the updater and never the relaunch notice.
//! Start time against install time was considered and rejected: it says a process is older than the upgrade, not older
//! than the fixed version.
//!
//! The relaunch is the person's own agent's (`browser_prompt`), in their own session.

use std::path::{Path, PathBuf};
use std::process::Command;
use std::time::Duration;

use anyhow::{Context, Result};

use crate::browser_updates::{self as core, due_updaters, evaluate, App, BrowserReply, Install, Saved, Scan, Scope, UpdaterRun};
use crate::config::{self, Config};
use crate::logging;
use crate::os_update::PackageManager;

/// Nothing is shown unless an administrator created `browser-relaunch-enabled` in the state directory (which only root can
/// write). Starting the update does not depend on it.
pub fn prompts_enabled() -> bool {
    config::browser_relaunch_flag_path().exists()
}

/// The poll rescans the host at most this often.
const RESCAN_SECS: i64 = 60;

/// One updater command is killed after this long.
const UPDATER_TIMEOUT: Duration = Duration::from_secs(10 * 60);

/// `--version` of a running browser's old binary, and the package manager's own queries.
const QUERY_TIMEOUT: Duration = Duration::from_secs(10);

/// How long apt waits for another process to release the dpkg lock before the pass gives up and tries next time.
const LOCK_WAIT: &str = "DPkg::Lock::Timeout=60";

/// The lowest uid of a real person on a Linux host.
const FIRST_USER_UID: u32 = 1000;

pub fn package_name(app: App) -> &'static str {
    match app {
        App::Chrome => "google-chrome-stable",
        App::Edge => "microsoft-edge-stable",
    }
}

fn install_dir(app: App) -> &'static str {
    match app {
        App::Chrome => "/opt/google/chrome",
        App::Edge => "/opt/microsoft/msedge",
    }
}

fn flatpak_id(app: App) -> &'static str {
    match app {
        App::Chrome => "com.google.Chrome",
        App::Edge => "com.microsoft.Edge",
    }
}

/// What starts the browser again, first one that exists. The vendor packages put a launcher in `/usr/bin`.
pub fn launchers(app: App) -> [&'static str; 2] {
    match app {
        App::Chrome => ["/usr/bin/google-chrome-stable", "/opt/google/chrome/google-chrome"],
        App::Edge => ["/usr/bin/microsoft-edge-stable", "/opt/microsoft/msedge/microsoft-edge"],
    }
}

/// The directory a package install's processes run from, to match `/proc/<pid>/exe` against.
pub fn binary_dir(app: App) -> &'static str {
    install_dir(app)
}

/// A real person on this host.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct User {
    pub uid: u32,
    pub gid: u32,
    pub home: PathBuf,
}

/// How this host looks at itself, so that finding installs is tested with no browser, no package manager and no `/proc`.
pub trait Host {
    /// The host's own package manager, when it is one that has vendor packages for these browsers.
    fn package_manager(&self) -> Option<(PackageManager, PathBuf)>;
    fn flatpak(&self) -> Option<PathBuf>;
    /// The installed version of a package as the manager prints it, `None` when it is not installed.
    fn package_version(&self, manager: PackageManager, package: &str) -> Option<String>;
    fn users(&self) -> Vec<User>;
    /// `flatpak info` for an app: `None` when it is not installed there, else its `Version:` (`unknown` when it has none).
    /// `user` `None` is the system installation.
    fn flatpak_version(&self, user: Option<&User>, app_id: &str) -> Option<String>;
    /// The versions of the processes running from `dir` whose file has been replaced (see the module doc).
    fn running_versions(&self, app: App, dir: &Path) -> Vec<String>;
}

/// `1:131.0.6778.108-1` and `131.0.6778.108-1.el9` are `131.0.6778.108`: no epoch, no packaging revision.
pub fn clean_version(raw: &str) -> String {
    let raw = raw.trim();
    let raw = raw.split_once(':').map_or(raw, |(epoch, rest)| if epoch.bytes().all(|b| b.is_ascii_digit()) { rest } else { raw });
    raw.split(['-', '+', '~']).next().unwrap_or("").to_string()
}

/// Every install of `app`: the vendor package, the system Flatpak and each person's Flatpak.
pub fn find_installs(host: &dyn Host, app: App) -> Vec<Install> {
    let mut installs = Vec::new();
    if let Some((manager, path)) = host.package_manager() {
        if let Some(raw) = host.package_version(manager, package_name(app)) {
            let dir = PathBuf::from(install_dir(app));
            installs.push(Install { app, scope: Scope::Machine, running: host.running_versions(app, &dir), dir, updater: Some(path), disk: clean_version(&raw) });
        }
    }
    if let Some(flatpak) = host.flatpak() {
        if let Some(raw) = host.flatpak_version(None, flatpak_id(app)) {
            let dir = Path::new("/var/lib/flatpak/app").join(flatpak_id(app));
            installs.push(Install { app, scope: Scope::Machine, dir, updater: Some(flatpak), disk: clean_version(&raw), running: Vec::new() });
        }
        for user in host.users() {
            if let Some(raw) = host.flatpak_version(Some(&user), flatpak_id(app)) {
                // The install's own folder stands for "this person's Flatpak" so that two people's updaters are two runs.
                let dir = user.home.join(".local/share/flatpak/app").join(flatpak_id(app));
                installs.push(Install { app, scope: Scope::User { profile: user.home.clone() }, updater: Some(dir.clone()), dir, disk: clean_version(&raw), running: Vec::new() });
            }
        }
    }
    installs
}

fn installs_of(host: &dyn Host, apps: impl IntoIterator<Item = App>) -> Vec<Install> {
    apps.into_iter().flat_map(|app| find_installs(host, app)).collect()
}

/// Looks at the host against the saved plan: updates the cycle and returns what the plan calls for.
pub fn refresh(host: &dyn Host, saved: &mut Saved, now: i64, enabled: bool) -> Scan {
    let plan = saved.active_plan(now).to_vec();
    let scan = evaluate(&installs_of(host, plan.iter().map(|entry| entry.app)), &plan);
    saved.apply_scan(&scan.relaunch, now, enabled);
    scan
}

// -------------------------------------------------------------------------------------------------
// The updater commands
// -------------------------------------------------------------------------------------------------

/// One command of an update: nothing else is ever run.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Spec {
    pub program: PathBuf,
    pub args: Vec<String>,
    /// Run as this person (a per-user Flatpak); `None` is root.
    pub user: Option<User>,
    /// A failure of this one does not stop the next (refreshing the package index).
    pub optional: bool,
}

impl Spec {
    pub fn describe(&self) -> String {
        let who = self.user.as_ref().map_or(String::new(), |user| format!(" (as uid {})", user.uid));
        format!("{} {}{who}", self.program.display(), self.args.join(" "))
    }
}

fn args(list: &[&str]) -> Vec<String> {
    list.iter().map(|arg| arg.to_string()).collect()
}

fn root(program: &Path, list: &[&str], optional: bool) -> Spec {
    Spec { program: program.to_path_buf(), args: args(list), user: None, optional }
}

/// The commands that update this one app, or none when the host cannot say how (a manager that is gone, a user that left).
pub fn updater_specs(host: &dyn Host, run: &UpdaterRun) -> Vec<Spec> {
    let app = run.app;
    match &run.scope {
        Scope::User { profile } => {
            let (Some(flatpak), Some(user)) = (host.flatpak(), host.users().into_iter().find(|user| &user.home == profile)) else { return Vec::new() };
            vec![Spec { program: flatpak, args: args(&["update", "--user", "-y", "--noninteractive", flatpak_id(app)]), user: Some(user), optional: false }]
        }
        Scope::Machine => {
            if run.updater.file_name().is_some_and(|name| name == "flatpak") {
                return vec![root(&run.updater, &["update", "--system", "-y", "--noninteractive", flatpak_id(app)], false)];
            }
            let Some((manager, path)) = host.package_manager().filter(|(_, path)| *path == run.updater) else { return Vec::new() };
            let package = package_name(app);
            let mut specs = Vec::new();
            match manager {
                PackageManager::Apt => {
                    // The index is refreshed first or `--only-upgrade` cannot see the new build on a host that rarely updates it.
                    specs.push(root(&path, &["-o", LOCK_WAIT, "update", "-qq"], true));
                    specs.push(root(
                        &path,
                        &["install", "--only-upgrade", "-y", "-o", LOCK_WAIT, "-o", "Dpkg::Options::=--force-confdef", "-o", "Dpkg::Options::=--force-confold", package],
                        false,
                    ));
                }
                PackageManager::Dnf => specs.push(root(&path, &["-y", "--refresh", "upgrade", package], false)),
                PackageManager::Yum => specs.push(root(&path, &["-y", "upgrade", package], false)),
                PackageManager::Zypper => specs.push(root(&path, &["--non-interactive", "update", package], false)),
                PackageManager::Pacman | PackageManager::Apk => {}
            }
            specs
        }
    }
}

/// A package manager that says another process holds its lock. Waiting for it is the next pass's job.
fn is_busy(output: &str) -> bool {
    let text = output.to_lowercase();
    ["could not get lock", "unable to lock", "is locked by another", "held by process", "holding the yum lock", "system management is locked", "waiting for cache lock"]
        .iter()
        .any(|needle| text.contains(needle))
}

/// Makes a command run as `user`: supplementary groups dropped, then gid, then uid, in the child before it executes.
fn run_as(command: &mut Command, user: &User) {
    use std::os::unix::process::CommandExt;
    let (uid, gid) = (user.uid, user.gid);
    // SAFETY: only async-signal-safe libc calls run between fork and exec, and nothing is allocated.
    unsafe {
        command.pre_exec(move || {
            if libc::setgroups(0, std::ptr::null()) != 0 || libc::setgid(gid) != 0 || libc::setuid(uid) != 0 {
                return Err(std::io::Error::last_os_error());
            }
            Ok(())
        });
    }
}

fn build(spec: &Spec) -> Command {
    let mut command = Command::new(&spec.program);
    command.args(&spec.args);
    match &spec.user {
        Some(user) => {
            command.env_clear().env("PATH", "/usr/bin:/bin").env("HOME", &user.home).env("LC_ALL", "C");
            let runtime = Path::new("/run/user").join(user.uid.to_string());
            if runtime.is_dir() {
                command.env("XDG_RUNTIME_DIR", runtime);
            }
            run_as(&mut command, user);
        }
        None => {
            command.env("DEBIAN_FRONTEND", "noninteractive").env("LC_ALL", "C").env("LANG", "C");
        }
    }
    command
}

#[derive(Debug, PartialEq, Eq)]
enum Outcome {
    Done,
    /// The package manager is in use: try again next pass.
    Busy,
    Failed(String),
}

fn tail(text: &str) -> String {
    let text = text.trim();
    let start = text.char_indices().rev().nth(399).map_or(0, |(index, _)| index);
    text[start..].replace('\n', " | ")
}

/// Runs the commands in order, each bounded. Stops at the first required one that fails.
fn execute(specs: &[Spec]) -> Outcome {
    for spec in specs {
        let finished = match crate::upgrade::run_bounded(build(spec), Some(UPDATER_TIMEOUT)) {
            Ok(finished) => finished,
            Err(err) if spec.optional => {
                logging::warn(&format!("browser updates: {} could not run: {err:#}", spec.describe()));
                continue;
            }
            Err(err) => return Outcome::Failed(format!("{err:#}")),
        };
        let Some(status) = finished.status else {
            return Outcome::Failed(format!("{} was stopped after {} minutes", spec.describe(), UPDATER_TIMEOUT.as_secs() / 60));
        };
        if status.success() {
            continue;
        }
        let output = format!("{}\n{}", String::from_utf8_lossy(&finished.stderr.bytes), String::from_utf8_lossy(&finished.stdout.bytes));
        if is_busy(&output) {
            return Outcome::Busy;
        }
        if spec.optional {
            logging::warn(&format!("browser updates: {} exited with {status}: {}", spec.describe(), tail(&output)));
            continue;
        }
        return Outcome::Failed(format!("{} exited with {status}: {}", spec.describe(), tail(&output)));
    }
    Outcome::Done
}

// -------------------------------------------------------------------------------------------------
// The service: the plan, the scan, the updaters, the prompt answers
// -------------------------------------------------------------------------------------------------

fn now_epoch() -> i64 {
    crate::schedule::now_epoch() as i64
}

/// Minutes since local midnight, for "Tonight".
fn local_minute_of_day(now: i64) -> u32 {
    // SAFETY: `localtime_r` writes only to the zeroed `tm` it is given.
    let tm = unsafe {
        let time = now as libc::time_t;
        let mut tm: libc::tm = std::mem::zeroed();
        libc::localtime_r(&time, &mut tm);
        tm
    };
    (tm.tm_hour * 60 + tm.tm_min).max(0) as u32 % 1440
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
/// pinned by tests; kept identical in the Windows agent's `browser_probe`.
fn server_hold(is_server: bool) -> Option<&'static str> {
    is_server.then_some("this is a server, patched only from the admin console")
}

/// What the root check-in calls after the security agent report: fetch the plan, look, run the updates that are due. Never
/// fails and never panics out; a failed fetch or an empty plan does nothing. Root only, with an identity.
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
        let path = config::browser_updates_state_path();
        let mut saved = Saved::load(&path);
        let now = now_epoch();
        saved.set_plan(plan, now);
        if saved.plan.is_empty() {
            saved.save(&path);
            return;
        }
        // The notice needs somebody's graphical session to show it in: a per-user agent with a recent heartbeat. A server
        // with nobody on it is updated and never prompted, and no deadline starts for it.
        let switch = prompts_enabled();
        let enabled = switch && crate::queue::live_ui_agent(&config::queue_dir(), crate::queue::HEARTBEAT_MAX_AGE).is_some();
        if switch && !enabled {
            logging::info("browser updates: the relaunch notice is on but nobody has a graphical session, so none is shown");
        }
        let host = SystemHost;
        let scan = refresh(&host, &mut saved, now, enabled);
        for note in &scan.notes {
            logging::info(&format!("browser updates: {note}"));
        }
        if !scan.relaunch.is_empty() && !switch {
            logging::info("browser updates: a browser needs to be restarted to finish its update, but the relaunch notice is off");
        }
        let due: Vec<UpdaterRun> = saved.updaters_due(&scan.updaters, now).into_iter().cloned().collect();
        for run in due {
            let specs = updater_specs(&host, &run);
            if specs.is_empty() {
                logging::info(&format!("browser updates: no way to update {} here ({}); nothing is done", run.app.display_name(), run.updater.display()));
                continue;
            }
            logging::info(&format!("browser updates: updating {} with {}", run.app.display_name(), specs.iter().map(Spec::describe).collect::<Vec<_>>().join("; ")));
            match execute(&specs) {
                Outcome::Done => {
                    logging::info(&format!("browser updates: the {} update finished", run.app.display_name()));
                    saved.note_updater_started(&run, now);
                }
                Outcome::Busy => logging::info(&format!("browser updates: the package manager is busy; the {} update is tried again next pass", run.app.display_name())),
                Outcome::Failed(why) => {
                    logging::warn(&format!("browser updates: the {} update failed: {why}", run.app.display_name()));
                    saved.note_updater_started(&run, now);
                }
            }
        }
        saved.updater_started.retain(|_, at| now - *at < 24 * 3600);
        saved.save(&path);
    }));
    if attempt.is_err() {
        logging::warn("the browser update pass failed unexpectedly; the check-in goes on");
    }
}

/// Answers a [`crate::queue::RequestKind::BrowserPrompt`]: the person's agent's words in, a JSON [`BrowserReply`] out.
/// Anything unreadable, and everything while the notice is off, gets "nothing". The request names no browser.
pub fn answer(body: &str) -> String {
    let nothing = || serde_json::to_string(&BrowserReply::default()).unwrap_or_default();
    let Some((command, presenting)) = core::parse_request(body) else { return nothing() };
    if !prompts_enabled() {
        return nothing();
    }
    let path = config::browser_updates_state_path();
    let mut saved = Saved::load(&path);
    let now = now_epoch();
    // Cheap enough once a minute, and it is what notices that the person has restarted the browser.
    if saved.cycle.is_some() && now - saved.scanned_at >= RESCAN_SECS {
        refresh(&SystemHost, &mut saved, now, true);
    }
    let reply = core::answer_with(&mut saved, command, now, local_minute_of_day(now), presenting);
    saved.save(&path);
    serde_json::to_string(&reply).unwrap_or_else(|_| nothing())
}

/// `--diagnose-browsers [fixed-version]`: read-only. Writes no log and changes nothing. It does run the package manager's
/// own queries, and the old binary's `--version` as its owner (see the module doc).
pub fn diagnose(fixed: Option<&str>) -> String {
    diagnose_with(&SystemHost, fixed, prompts_enabled())
}

fn diagnose_with(host: &dyn Host, fixed: Option<&str>, prompts_on: bool) -> String {
    let installs = installs_of(host, App::ALL);
    let mut out = core::describe(&installs, fixed, prompts_on);
    out.push_str("\nOn Linux the updater is the package manager for that one package, not the shared 'start ... /ua' wording above:\n");
    let Some(fixed) = fixed.filter(|f| core::parse_version(f).is_some()) else {
        out.push_str("  (give a fixed version to see the commands)\n");
        return out;
    };
    let mut any = false;
    for install in &installs {
        let plan = [core::Entry { app: install.app, fixed_version: fixed.to_string(), cves: Vec::new() }];
        for run in evaluate(std::slice::from_ref(install), &plan).updaters {
            any = true;
            let specs = updater_specs(host, &run);
            out.push_str(&format!("  {} ({}):\n", install.app.as_str(), match run.scope {
                Scope::Machine => "machine install, as root".to_string(),
                Scope::User { ref profile } => format!("Flatpak of the person with home {}, as them", profile.display()),
            }));
            if specs.is_empty() {
                out.push_str("    no command: this host cannot say how to update it\n");
            }
            for spec in specs {
                out.push_str(&format!("    {}\n", spec.describe()));
            }
        }
    }
    if !any {
        out.push_str("  no updater would run for this version\n");
    }
    out
}

// -------------------------------------------------------------------------------------------------
// The real host
// -------------------------------------------------------------------------------------------------

fn find_tool(name: &str) -> Option<PathBuf> {
    ["/usr/bin", "/bin", "/usr/sbin", "/sbin", "/usr/local/bin"].iter().map(|dir| Path::new(dir).join(name)).find(|path| path.is_file())
}

/// Runs a query and returns its stdout when it exits 0.
fn query(mut command: Command) -> Option<String> {
    command.env("LC_ALL", "C");
    let finished = crate::upgrade::run_bounded(command, Some(QUERY_TIMEOUT)).ok()?;
    finished.status.filter(|status| status.success())?;
    Some(String::from_utf8_lossy(&finished.stdout.bytes).into_owned())
}

pub struct SystemHost;

impl Host for SystemHost {
    fn package_manager(&self) -> Option<(PackageManager, PathBuf)> {
        crate::os_update::detect().filter(|(manager, _)| matches!(manager, PackageManager::Apt | PackageManager::Dnf | PackageManager::Yum | PackageManager::Zypper))
    }

    fn flatpak(&self) -> Option<PathBuf> {
        find_tool("flatpak")
    }

    fn package_version(&self, manager: PackageManager, package: &str) -> Option<String> {
        if manager == PackageManager::Apt {
            let mut command = Command::new(find_tool("dpkg-query")?);
            command.args(["-W", "-f=${db:Status-Status} ${Version}\\n", package]);
            let text = query(command)?;
            return text.trim().strip_prefix("installed ").map(str::to_string);
        }
        let mut command = Command::new(find_tool("rpm")?);
        command.args(["-q", "--qf", "%{VERSION}\\n", package]);
        query(command).map(|text| text.trim().to_string()).filter(|text| !text.is_empty())
    }

    fn users(&self) -> Vec<User> {
        let Ok(passwd) = std::fs::read_to_string("/etc/passwd") else { return Vec::new() };
        passwd.lines().filter_map(parse_passwd_line).filter(|user| user.home.is_dir()).collect()
    }

    fn flatpak_version(&self, user: Option<&User>, app_id: &str) -> Option<String> {
        let mut command = Command::new(self.flatpak()?);
        command.args(["info", if user.is_some() { "--user" } else { "--system" }, app_id]);
        if let Some(user) = user {
            command.env_clear().env("PATH", "/usr/bin:/bin").env("HOME", &user.home);
            run_as(&mut command, user);
        }
        let text = query(command)?;
        Some(parse_flatpak_version(&text).unwrap_or_else(|| "unknown".to_string()))
    }

    fn running_versions(&self, app: App, dir: &Path) -> Vec<String> {
        let Ok(entries) = std::fs::read_dir("/proc") else { return Vec::new() };
        let my_namespace = std::fs::read_link("/proc/self/ns/mnt").ok();
        let mut seen = std::collections::HashSet::new();
        let mut versions = Vec::new();
        for entry in entries.flatten() {
            let name = entry.file_name().to_string_lossy().into_owned();
            if !name.bytes().all(|b| b.is_ascii_digit()) {
                continue;
            }
            let proc = entry.path();
            let Ok(link) = std::fs::read_link(proc.join("exe")) else { continue };
            let Some(path) = deleted_exe_under(&link, dir) else { continue };
            // A user's own mount namespace can put their file at this path; only this namespace's file is the vendor's.
            if my_namespace.is_none() || std::fs::read_link(proc.join("ns/mnt")).ok() != my_namespace {
                continue;
            }
            let (Ok(exe), Ok(owner)) = (std::fs::metadata(proc.join("exe")), std::fs::metadata(&proc)) else { continue };
            use std::os::unix::fs::MetadataExt;
            // The owner was read a moment ago and a pid can be reused, so root's own processes are never queried: running
            // a binary as uid 0 on the strength of a stale read is exactly what this must not do.
            if !may_query_as(owner.uid()) {
                continue;
            }
            if !seen.insert((exe.dev(), exe.ino())) {
                continue;
            }
            let mut command = Command::new(proc.join("exe"));
            command.arg("--version").env_clear().env("LC_ALL", "C").env("PATH", "/usr/bin:/bin");
            run_as(&mut command, &User { uid: owner.uid(), gid: owner.gid(), home: PathBuf::new() });
            if let Some(version) = query(command).and_then(|text| version_in(&text)) {
                logging::info(&format!("browser updates: a running {} process is {version} ({})", app.display_name(), path.display()));
                versions.push(version);
            }
        }
        versions.sort();
        versions.dedup();
        versions
    }
}

/// Whether the old binary of a process owned by `uid` may be run for its `--version`: never as root.
fn may_query_as(uid: u32) -> bool {
    uid != 0
}

/// `/opt/google/chrome/chrome (deleted)` under `dir`: the file the process started from, which an update replaced.
fn deleted_exe_under(link: &Path, dir: &Path) -> Option<PathBuf> {
    let text = link.to_string_lossy();
    let path = PathBuf::from(text.strip_suffix(" (deleted)")?);
    path.starts_with(dir).then_some(path)
}

/// The first word of a `--version` line that is a version: `Google Chrome 131.0.6778.86 ` is `131.0.6778.86`.
fn version_in(text: &str) -> Option<String> {
    text.split_whitespace().find(|word| core::parse_version(word).is_some()).map(str::to_string)
}

/// `Version: 131.0.6778.108` in `flatpak info`.
fn parse_flatpak_version(text: &str) -> Option<String> {
    text.lines().find_map(|line| line.trim().strip_prefix("Version:")).map(|rest| rest.trim().to_string()).filter(|version| !version.is_empty())
}

/// `name:x:1000:1000:Gecos:/home/name:/bin/bash`: a person is uid 1000 up, below the `nobody` range.
fn parse_passwd_line(line: &str) -> Option<User> {
    let fields: Vec<&str> = line.split(':').collect();
    let (uid, gid) = (fields.get(2)?.parse::<u32>().ok()?, fields.get(3)?.parse::<u32>().ok()?);
    let home = PathBuf::from(*fields.get(5)?);
    (FIRST_USER_UID..60000).contains(&uid).then_some(User { uid, gid, home }).filter(|user| user.home.is_absolute())
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::collections::HashMap;

    /// IP-1128: the pass stands down on a server, and runs on a PC exactly as before.
    #[test]
    fn the_pass_stands_down_on_a_server_and_runs_elsewhere() {
        assert!(server_hold(true).is_some());
        assert_eq!(server_hold(false), None);
    }

    const NOW: i64 = 1_800_000_000;
    const FIXED: &str = "131.0.6778.108";

    /// A host made of tables.
    #[derive(Default)]
    struct FakeHost {
        manager: Option<(PackageManager, PathBuf)>,
        flatpak: Option<PathBuf>,
        packages: HashMap<String, String>,
        users: Vec<User>,
        /// (home or "" for system, app id) -> version
        flatpaks: HashMap<(String, String), String>,
        running: HashMap<String, Vec<String>>,
    }

    impl FakeHost {
        fn apt() -> Self {
            Self { manager: Some((PackageManager::Apt, PathBuf::from("/usr/bin/apt-get"))), ..Self::default() }
        }
        fn package(&mut self, app: App, version: &str) -> &mut Self {
            self.packages.insert(package_name(app).to_string(), version.to_string());
            self
        }
        fn run(&mut self, app: App, versions: &[&str]) -> &mut Self {
            self.running.insert(install_dir(app).to_string(), versions.iter().map(|v| v.to_string()).collect());
            self
        }
        fn alice() -> User {
            User { uid: 1001, gid: 1001, home: PathBuf::from("/home/alice") }
        }
    }

    impl Host for FakeHost {
        fn package_manager(&self) -> Option<(PackageManager, PathBuf)> {
            self.manager.clone()
        }
        fn flatpak(&self) -> Option<PathBuf> {
            self.flatpak.clone()
        }
        fn package_version(&self, _manager: PackageManager, package: &str) -> Option<String> {
            self.packages.get(package).cloned()
        }
        fn users(&self) -> Vec<User> {
            self.users.clone()
        }
        fn flatpak_version(&self, user: Option<&User>, app_id: &str) -> Option<String> {
            self.flatpaks.get(&(user.map_or(String::new(), |u| u.home.display().to_string()), app_id.to_string())).cloned()
        }
        fn running_versions(&self, _app: App, dir: &Path) -> Vec<String> {
            self.running.get(dir.to_str().unwrap()).cloned().unwrap_or_default()
        }
    }

    fn plan(app: App, fixed: &str) -> Vec<core::Entry> {
        vec![core::Entry { app, fixed_version: fixed.to_string(), cves: vec!["CVE-2026-0001".to_string()] }]
    }

    fn scan(host: &FakeHost, app: App, fixed: &str) -> Scan {
        evaluate(&find_installs(host, app), &plan(app, fixed))
    }

    #[test]
    fn a_process_owned_by_root_is_never_queried_for_its_version() {
        assert!(!may_query_as(0));
        assert!(may_query_as(1000));
    }

    #[test]
    fn chrome_below_fixed_updated_on_disk_but_an_old_process_running_needs_the_relaunch_notice() {
        let mut host = FakeHost::apt();
        host.package(App::Chrome, "131.0.6778.108-1").run(App::Chrome, &["131.0.6778.86"]);

        let scan = scan(&host, App::Chrome, FIXED);

        assert_eq!(scan.relaunch, vec![App::Chrome]);
        assert!(scan.updaters.is_empty(), "there is nothing left to download");
    }

    #[test]
    fn the_relaunch_notice_opens_a_cycle_with_a_three_day_deadline_when_the_switch_is_on() {
        let mut host = FakeHost::apt();
        host.package(App::Chrome, "131.0.6778.108-1").run(App::Chrome, &["131.0.6778.86"]);
        let mut saved = Saved::default();
        saved.set_plan(plan(App::Chrome, FIXED), NOW);

        refresh(&host, &mut saved, NOW, true);

        let cycle = saved.cycle.expect("a cycle is open");
        assert_eq!(cycle.deadline(), NOW + core::DEADLINE_SECS);
        assert_eq!(cycle.apps, vec![App::Chrome]);
    }

    #[test]
    fn chrome_below_fixed_and_not_installed_gets_the_single_package_upgrade() {
        let mut host = FakeHost::apt();
        host.package(App::Chrome, "131.0.6778.86-1");

        let scan = scan(&host, App::Chrome, FIXED);
        let specs = updater_specs(&host, &scan.updaters[0]);

        assert!(scan.relaunch.is_empty());
        assert_eq!(specs.len(), 2);
        assert_eq!(specs[0].describe(), "/usr/bin/apt-get -o DPkg::Lock::Timeout=60 update -qq");
        assert!(specs[0].optional && !specs[1].optional);
        assert_eq!(
            specs[1].describe(),
            "/usr/bin/apt-get install --only-upgrade -y -o DPkg::Lock::Timeout=60 -o Dpkg::Options::=--force-confdef -o Dpkg::Options::=--force-confold google-chrome-stable"
        );
    }

    #[test]
    fn edge_and_the_other_managers_name_only_their_one_package() {
        for (manager, path, expect) in [
            (PackageManager::Dnf, "/usr/bin/dnf", "/usr/bin/dnf -y --refresh upgrade microsoft-edge-stable"),
            (PackageManager::Yum, "/usr/bin/yum", "/usr/bin/yum -y upgrade microsoft-edge-stable"),
            (PackageManager::Zypper, "/usr/bin/zypper", "/usr/bin/zypper --non-interactive update microsoft-edge-stable"),
        ] {
            let mut host = FakeHost { manager: Some((manager, PathBuf::from(path))), ..FakeHost::default() };
            host.package(App::Edge, "130.0.2849.50");
            let scan = scan(&host, App::Edge, "131.0.2903.51");
            let specs = updater_specs(&host, &scan.updaters[0]);
            assert_eq!(specs.len(), 1);
            assert_eq!(specs[0].describe(), expect);
        }
    }

    #[test]
    fn at_or_above_fixed_nothing_is_done_and_an_unchanged_running_browser_is_not_old() {
        let mut host = FakeHost::apt();
        host.package(App::Chrome, "132.0.1.2-1");
        assert!(scan(&host, App::Chrome, FIXED).updaters.is_empty());

        host.package(App::Chrome, "131.0.6778.108-1").run(App::Chrome, &["131.0.6778.108"]);
        let at_fixed = scan(&host, App::Chrome, FIXED);
        assert!(at_fixed.relaunch.is_empty() && at_fixed.updaters.is_empty());

        // Nothing readable about the running browser: treated as not old, so nobody is prompted on a guess.
        host.run(App::Chrome, &[]);
        assert!(scan(&host, App::Chrome, FIXED).relaunch.is_empty());
    }

    #[test]
    fn versions_compare_part_by_part_through_the_probe() {
        let mut host = FakeHost::apt();
        host.package(App::Chrome, "1:131.0.10000.5-1");
        assert!(scan(&host, App::Chrome, "131.0.9.0").updaters.is_empty(), "10000 is more than 9, as a number");
        host.package(App::Chrome, "99.0.1-1");
        assert_eq!(scan(&host, App::Chrome, "131.0").updaters.len(), 1, "99 is below 131, not above it as text");
        assert_eq!(clean_version("1:131.0.6778.108-1ubuntu2"), "131.0.6778.108");
        assert_eq!(clean_version("131.0.6778.108-1.el9"), "131.0.6778.108");
    }

    #[test]
    fn a_per_user_flatpak_is_found_and_updated_as_that_person() {
        let alice = FakeHost::alice();
        let mut host = FakeHost { flatpak: Some(PathBuf::from("/usr/bin/flatpak")), users: vec![alice.clone(), User { uid: 1002, gid: 1002, home: PathBuf::from("/home/bob") }], ..FakeHost::default() };
        host.flatpaks.insert(("/home/alice".to_string(), "com.google.Chrome".to_string()), "131.0.6778.86".to_string());

        let scan = scan(&host, App::Chrome, FIXED);

        assert_eq!(scan.updaters.len(), 1, "bob has none");
        assert_eq!(scan.updaters[0].scope, Scope::User { profile: alice.home.clone() });
        let specs = updater_specs(&host, &scan.updaters[0]);
        assert_eq!(specs.len(), 1);
        assert_eq!(specs[0].user, Some(alice), "as the person, never as root");
        assert_eq!(specs[0].describe(), "/usr/bin/flatpak update --user -y --noninteractive com.google.Chrome (as uid 1001)");
    }

    #[test]
    fn two_peoples_flatpaks_are_two_updater_runs_and_the_system_one_is_a_third() {
        let bob = User { uid: 1002, gid: 1002, home: PathBuf::from("/home/bob") };
        let mut host = FakeHost { flatpak: Some(PathBuf::from("/usr/bin/flatpak")), users: vec![FakeHost::alice(), bob], ..FakeHost::default() };
        for home in ["/home/alice", "/home/bob", ""] {
            host.flatpaks.insert((home.to_string(), "com.microsoft.Edge".to_string()), "130.0.1.1".to_string());
        }

        let scan = scan(&host, App::Edge, "131.0.2903.51");

        assert_eq!(scan.updaters.len(), 3);
        let system = scan.updaters.iter().find(|run| run.scope == Scope::Machine).unwrap();
        assert_eq!(updater_specs(&host, system)[0].describe(), "/usr/bin/flatpak update --system -y --noninteractive com.microsoft.Edge");
    }

    #[test]
    fn a_flatpak_is_never_asked_about_a_running_browser() {
        let mut host = FakeHost { flatpak: Some(PathBuf::from("/usr/bin/flatpak")), ..FakeHost::default() };
        host.flatpaks.insert((String::new(), "com.google.Chrome".to_string()), "131.0.6778.108".to_string());
        let installs = find_installs(&host, App::Chrome);
        assert!(installs[0].running.is_empty());
        assert!(scan(&host, App::Chrome, FIXED).relaunch.is_empty());
    }

    #[test]
    fn a_host_without_a_vendor_package_manager_finds_nothing_and_a_missing_manager_gives_no_command() {
        let host = FakeHost::default();
        assert!(find_installs(&host, App::Chrome).is_empty());

        let mut apt = FakeHost::apt();
        apt.package(App::Chrome, "131.0.6778.86-1");
        let run = scan(&apt, App::Chrome, FIXED).updaters[0].clone();
        assert!(updater_specs(&host, &run).is_empty(), "the manager is gone: nothing is run");
    }

    #[test]
    fn with_the_switch_off_there_is_no_cycle_and_no_prompt_but_the_updater_is_still_due() {
        let mut host = FakeHost::apt();
        host.package(App::Chrome, "131.0.6778.86-1").package(App::Edge, "131.0.2903.51-1").run(App::Edge, &["130.0.0.1"]);
        let mut saved = Saved::default();
        saved.set_plan([plan(App::Chrome, FIXED), plan(App::Edge, "131.0.2903.51")].concat(), NOW);

        let off = refresh(&host, &mut saved, NOW, false);

        assert_eq!(due_updaters(&off.updaters, &saved.updater_started, NOW).len(), 1, "the updater does not wait for the switch");
        assert_eq!(updater_specs(&host, &off.updaters[0]).len(), 2);
        assert_eq!(off.relaunch, vec![App::Edge]);
        assert_eq!(saved.cycle, None, "but nobody is prompted, and no deadline has started");

        refresh(&host, &mut saved, NOW, true);
        assert!(saved.cycle.is_some());
    }

    #[test]
    fn a_cooldown_holds_an_updater_and_a_stale_plan_is_not_acted_on() {
        let mut host = FakeHost::apt();
        host.package(App::Chrome, "131.0.6778.86-1");
        let mut saved = Saved::default();
        saved.set_plan(plan(App::Chrome, FIXED), NOW);
        let scan = refresh(&host, &mut saved, NOW, true);
        saved.updater_started.insert(scan.updaters[0].key.clone(), NOW);
        assert!(due_updaters(&scan.updaters, &saved.updater_started, NOW + 60).is_empty());

        saved.set_plan(plan(App::Chrome, FIXED), NOW - core::PLAN_MAX_AGE_SECS - 1);
        let stale = refresh(&host, &mut saved, NOW, true);
        assert!(stale.updaters.is_empty() && stale.relaunch.is_empty());
    }

    #[test]
    fn an_entry_for_another_browser_or_a_bad_version_is_ignored_and_commands_hold_only_the_app_key() {
        let body = r#"{"browsers":[{"app":"firefox","fixed_version":"130.0","cves":[]},
            {"app":"chrome","fixed_version":"131.x.1","cves":[]},
            {"app":"chrome; rm -rf /","fixed_version":"131.0.1.1","cves":[]},
            {"app":"edge","fixed_version":"131.0.2903.51","cves":["CVE-2026-0002"]}]}"#;
        let entries = core::parse_plan_response(body).unwrap();
        assert_eq!(entries.len(), 1);
        assert_eq!(entries[0].app, App::Edge);

        let mut host = FakeHost::apt();
        host.package(App::Edge, "130.0.2849.50-1");
        let run = evaluate(&find_installs(&host, App::Edge), &entries).updaters[0].clone();
        let line = updater_specs(&host, &run).iter().map(Spec::describe).collect::<Vec<_>>().join(" ");
        assert!(line.contains("microsoft-edge-stable"));
        assert!(!line.contains("CVE") && !line.contains("131.0.2903.51") && !line.contains("rm -rf"), "{line}");
    }

    #[test]
    fn a_busy_package_manager_is_recognised() {
        assert!(is_busy("E: Could not get lock /var/lib/dpkg/lock-frontend. It is held by process 1234"));
        assert!(is_busy("System management is locked by the application with pid 99"));
        assert!(!is_busy("E: Unable to locate package google-chrome-stable"));
    }

    #[test]
    fn the_diagnosis_lists_the_command_that_would_run() {
        let mut host = FakeHost::apt();
        host.package(App::Chrome, "131.0.6778.86-1");
        let text = diagnose_with(&host, Some(FIXED), false);
        assert!(text.contains("apt-get install --only-upgrade"), "{text}");
        assert!(text.contains("on disk: 131.0.6778.86"), "{text}");
        assert!(diagnose_with(&host, None, false).contains("give a fixed version"));
    }

    #[test]
    fn the_proc_helpers_read_what_they_should() {
        let dir = Path::new("/opt/google/chrome");
        assert_eq!(deleted_exe_under(Path::new("/opt/google/chrome/chrome (deleted)"), dir), Some(PathBuf::from("/opt/google/chrome/chrome")));
        assert_eq!(deleted_exe_under(Path::new("/opt/google/chrome/chrome"), dir), None, "not replaced: it runs what is on disk");
        assert_eq!(deleted_exe_under(Path::new("/home/x/chrome (deleted)"), dir), None);
        assert_eq!(version_in("Google Chrome 131.0.6778.86 \n").as_deref(), Some("131.0.6778.86"));
        assert_eq!(version_in("usage: nothing"), None);
        assert_eq!(parse_flatpak_version("ID: com.google.Chrome\n  Version: 131.0.6778.108\n").as_deref(), Some("131.0.6778.108"));
        let user = parse_passwd_line("alice:x:1001:1001:Alice:/home/alice:/bin/bash").unwrap();
        assert_eq!((user.uid, user.home), (1001, PathBuf::from("/home/alice")));
        assert!(parse_passwd_line("daemon:x:1:1::/usr/sbin:/usr/sbin/nologin").is_none());
        assert!(parse_passwd_line("nobody:x:65534:65534::/nonexistent:/usr/sbin/nologin").is_none());
        assert!(local_minute_of_day(NOW) < 1440);
    }
}
