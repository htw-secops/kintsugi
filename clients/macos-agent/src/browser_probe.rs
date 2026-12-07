//! macOS's half of the browser update feature: finding Chrome and Edge installs, the version a running browser has
//! loaded, choosing the browser's own updater (and whose context it runs in), and the hourly pass. The rules, the server
//! contract and the relaunch schedule are in `browser_updates.rs`, which is the same file in all three agents. The
//! service's glue (the request, the state file, the prompt answers) is `browser_service.rs`; the tray's half is
//! `browser_prompt.rs`.
//!
//! **UNCONFIRMED: nothing here has run on a real Mac.** There was none when this was written. What is believed, and
//! flagged where it is used: where each updater lives, its arguments, and that a running browser's helper processes
//! report their original `.../Versions/<version>/...` path after the bundle was replaced on disk. A wrong guess costs a
//! missing updater (logged: nothing is started) or a missing relaunch notice, never a wrong prompt: a version that cannot
//! be read is "not old". Run `kintsugi-agent --diagnose-browsers` on a Mac to see what is found.
//!
//! **Where installs are.** `/Applications/<Name>.app` and `<home>/Applications/<Name>.app` for every real account.
//! The disk version is the bundle's `CFBundleShortVersionString`. Whose install it is follows the bundle's owner: a bundle
//! in `/Applications` owned by an ordinary account (dragged there by that person) is that person's, because its updater
//! is theirs; one owned by root is the Mac's.
//!
//! **The running version** is read from the executable paths of the running processes inside that bundle: the helpers
//! live under `<Name> Framework.framework/Versions/<version>/`, and a browser that was updated on disk but not restarted
//! still runs the old ones. The listing is `ps`, which prints the path the process was started from.
//!
//! **An updater runs as the right account.** Chrome's system updater (root-owned, under `/Library`) runs as root. A
//! per-user one runs as that person (`launchctl asuser <uid> sudo -u #<uid>`), never as root against their home. Edge's
//! updater, Microsoft AutoUpdate's `msupdate`, is a per-user session tool, so it always runs as a signed-in person.

use std::os::unix::fs::MetadataExt;
use std::path::{Path, PathBuf};
use std::process::Command;
use std::time::Duration;

use anyhow::Result;

use crate::browser_updates::{self as core, evaluate, App, Install, Saved, Scan, Scope, UpdaterRun};
use crate::logging;

/// An updater is stopped after this long.
pub const UPDATER_BUDGET: Duration = Duration::from_secs(10 * 60);

/// The `.app` folder name, which is also the name of the main executable inside it.
pub fn app_name(app: App) -> &'static str {
    app.display_name()
}

/// The bundle identifier, used to ask the running app to quit.
pub fn bundle_id(app: App) -> &'static str {
    match app {
        App::Chrome => "com.google.Chrome",
        App::Edge => "com.microsoft.edgemac",
    }
}

fn framework_marker(app: App) -> String {
    format!("/{} Framework.framework/Versions/", app_name(app))
}

// -------------------------------------------------------------------------------------------------
// The Mac, as a table
// -------------------------------------------------------------------------------------------------

/// One running process: id, owner, executable path.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Proc {
    pub pid: u32,
    pub uid: u32,
    pub path: String,
}

/// How this Mac looks at itself, so that finding installs is tested with no browser and no account.
pub trait Host {
    /// Home folders of real accounts, `/Users/<name>`.
    fn profiles(&self) -> Vec<PathBuf>;
    fn is_file(&self, path: &Path) -> bool;
    /// Names of the folders directly under `path`.
    fn subdirs(&self, path: &Path) -> Vec<String>;
    /// `CFBundleShortVersionString` of the app bundle at `app_dir`, when it is there and readable.
    fn bundle_version(&self, app_dir: &Path) -> Option<String>;
    fn owner_uid(&self, path: &Path) -> Option<u32>;
    /// A file root may run: owned by root and writable by nobody else.
    fn root_trusted(&self, path: &Path) -> bool;
    /// The account at the console, when there is one.
    fn console_uid(&self) -> Option<u32>;
    /// Every process this Mac lists. Empty when it could not be read.
    fn processes(&self) -> Vec<Proc>;
}

/// `ps -axww -o pid=,uid=,comm=`: "  123   501 /Applications/Google Chrome.app/Contents/MacOS/Google Chrome".
pub fn parse_ps(text: &str) -> Vec<Proc> {
    text.lines()
        .filter_map(|line| {
            let line = line.trim_start();
            let (pid, rest) = line.split_once(char::is_whitespace)?;
            let (uid, path) = rest.trim_start().split_once(char::is_whitespace)?;
            Some(Proc { pid: pid.parse().ok()?, uid: uid.parse().ok()?, path: path.trim().to_string() })
        })
        .collect()
}

/// The version folder in a helper's path, when `path` is inside `app_dir` and names one.
pub fn running_version_of(path: &str, app_dir: &Path, app: App) -> Option<String> {
    path.strip_prefix(app_dir.to_str()?)?.strip_prefix('/')?;
    let rest = path.split_once(framework_marker(app).as_str())?.1;
    let version = rest.split('/').next()?;
    core::parse_version(version).map(|_| version.to_string())
}

/// The bundles of `app` that this account's processes run from (`.../<Name>.app`), each once.
pub fn own_bundles(procs: &[Proc], uid: u32, app: App) -> Vec<PathBuf> {
    let tail = format!("/{}.app", app_name(app));
    let mut found: Vec<PathBuf> = Vec::new();
    for process in procs.iter().filter(|p| p.uid == uid) {
        if let Some(end) = process.path.find(&format!("{tail}/")).map(|at| at + tail.len()) {
            let bundle = PathBuf::from(&process.path[..end]);
            if !found.contains(&bundle) {
                found.push(bundle);
            }
        }
    }
    found
}

// -------------------------------------------------------------------------------------------------
// Updaters
// -------------------------------------------------------------------------------------------------

/// Where an updater is looked for, relative to a `Library` folder (`/Library`, or `<home>/Library`), the executable's
/// path under it, and whether a folder of version numbers sits in between.
struct Candidate {
    base: &'static str,
    versioned: bool,
    exe: &'static str,
}

/// Chrome's updaters, newest design first. UNCONFIRMED: from memory of Google's own layout, not read on a Mac.
const CHROME_UPDATERS: [Candidate; 2] = [
    // GoogleUpdater, the successor of Keystone; believed for current Chrome (about 2024 on). Versioned folder.
    Candidate { base: "Google/GoogleUpdater", versioned: true, exe: "GoogleUpdater.app/Contents/MacOS/GoogleUpdater" },
    // Keystone (GoogleSoftwareUpdate), believed for older Chrome and for Macs that were never moved to GoogleUpdater.
    Candidate {
        base: "Google/GoogleSoftwareUpdate/GoogleSoftwareUpdate.bundle/Contents/Resources/GoogleSoftwareUpdateAgent.app/Contents/MacOS",
        versioned: false,
        exe: "GoogleSoftwareUpdateAgent",
    },
];

/// Microsoft AutoUpdate, which updates Edge. UNCONFIRMED path, from Microsoft's documentation of `msupdate`. It is
/// machine-wide: there is no per-user copy, so Edge always looks here whoever owns the install.
const EDGE_UPDATER: Candidate =
    Candidate { base: "Application Support/Microsoft/MAU2.0/Microsoft AutoUpdate.app/Contents/MacOS", versioned: false, exe: "msupdate" };

/// The Edge application id `msupdate` takes. UNCONFIRMED: from Microsoft's list of MAU application ids.
const EDGE_APP_ID: &str = "EDGE01";

/// The newest version folder under `dir` that holds `exe`.
fn newest_with(host: &dyn Host, dir: &Path, exe: &str) -> Option<PathBuf> {
    host.subdirs(dir)
        .into_iter()
        .filter_map(|name| Some((core::parse_version(&name)?, name)))
        .filter(|(_, name)| host.is_file(&dir.join(name).join(exe)))
        .max_by(|a, b| core::compare(&a.0, &b.0))
        .map(|(_, name)| dir.join(name).join(exe))
}

/// The updater of `app` for an install of `scope`: the first candidate that exists, and for a root-run one only if root
/// owns it and nobody else can write it.
fn find_updater(host: &dyn Host, app: App, scope: &Scope) -> Option<PathBuf> {
    let (library, candidates): (PathBuf, &[Candidate]) = match (app, scope) {
        (App::Chrome, Scope::Machine) => (PathBuf::from("/Library"), &CHROME_UPDATERS[..]),
        (App::Chrome, Scope::User { profile }) => (profile.join("Library"), &CHROME_UPDATERS[..]),
        (App::Edge, _) => (PathBuf::from("/Library"), std::slice::from_ref(&EDGE_UPDATER)),
    };
    let system = library == Path::new("/Library");
    candidates.iter().find_map(|candidate| {
        let base = library.join(candidate.base);
        let path = if candidate.versioned { newest_with(host, &base, candidate.exe)? } else { Some(base.join(candidate.exe)).filter(|p| host.is_file(p))? };
        (!system || host.root_trusted(&path)).then_some(path)
    })
}

/// Whose context an updater runs in.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum RunAs {
    Root,
    User(u32),
}

/// The command to start, as the program and its arguments: wrapped for the person's session when it runs as them.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct UpdaterCommand {
    pub run_as: RunAs,
    pub program: PathBuf,
    pub args: Vec<String>,
}

impl UpdaterCommand {
    /// The whole command line. For a person: `launchctl asuser <uid>` puts it in their session and `sudo -u #<uid>` drops
    /// to them, so it is never root's own context against their home. No shell is involved.
    pub fn argv(&self) -> Vec<String> {
        let own: Vec<String> = std::iter::once(self.program.to_string_lossy().into_owned()).chain(self.args.iter().cloned()).collect();
        match self.run_as {
            RunAs::Root => own,
            RunAs::User(uid) => ["/bin/launchctl", "asuser", &uid.to_string(), "/usr/bin/sudo", "-u", &format!("#{uid}"), "-H"]
                .into_iter()
                .map(str::to_string)
                .chain(own)
                .collect(),
        }
    }
}

/// The arguments for an updater, chosen by which updater it is. UNCONFIRMED, flagged per updater.
fn updater_args(app: App, scope: &Scope, exe: &Path) -> Option<Vec<String>> {
    let words = |list: &[&str]| list.iter().map(|w| w.to_string()).collect::<Vec<_>>();
    match exe.file_name()?.to_str()? {
        // UNCONFIRMED: GoogleUpdater's "wake" runs a check as its launchd job does; "--system" for the machine copy.
        "GoogleUpdater" if matches!(scope, Scope::Machine) => Some(words(&["--wake", "--system"])),
        "GoogleUpdater" => Some(words(&["--wake"])),
        // UNCONFIRMED: Keystone's agent, as its launchd job runs it.
        "GoogleSoftwareUpdateAgent" => Some(words(&["-runMode", "ifneeded"])),
        // UNCONFIRMED: msupdate installs the update for one application id.
        "msupdate" if app == App::Edge => Some(words(&["--install", "--apps", EDGE_APP_ID])),
        _ => None,
    }
}

/// Whose context the updater of this install runs in, or why it cannot run now.
fn run_as(host: &dyn Host, app: App, scope: &Scope) -> std::result::Result<RunAs, String> {
    let person = |profile: &Path| host.owner_uid(profile).filter(|uid| *uid != 0).map(RunAs::User).ok_or_else(|| "the owner of the home folder is not an ordinary account".to_string());
    match (app, scope) {
        (App::Chrome, Scope::Machine) => Ok(RunAs::Root),
        (_, Scope::User { profile }) => person(profile),
        // Edge's updater is a session tool: the person at the console, or nobody.
        (App::Edge, Scope::Machine) => host.console_uid().map(RunAs::User).ok_or_else(|| "nobody is signed in at the console".to_string()),
    }
}

/// The command for one chosen updater, or why there is none.
pub fn command_for(host: &dyn Host, run: &UpdaterRun) -> std::result::Result<UpdaterCommand, String> {
    let args = updater_args(run.app, &run.scope, &run.updater).ok_or_else(|| "the updater is not one this agent knows how to start".to_string())?;
    Ok(UpdaterCommand { run_as: run_as(host, run.app, &run.scope)?, program: run.updater.clone(), args })
}

// -------------------------------------------------------------------------------------------------
// Finding installs
// -------------------------------------------------------------------------------------------------

/// Every install of `app`: in `/Applications` and in each account's `Applications`.
pub fn find_installs(host: &dyn Host, app: App, procs: &[Proc]) -> Vec<Install> {
    let profiles = host.profiles();
    let mut places: Vec<(PathBuf, Option<PathBuf>)> = vec![(PathBuf::from("/Applications").join(format!("{}.app", app_name(app))), None)];
    places.extend(profiles.iter().map(|home| (home.join("Applications").join(format!("{}.app", app_name(app))), Some(home.clone()))));
    places
        .into_iter()
        .filter_map(|(dir, home)| {
            let disk = host.bundle_version(&dir)?;
            let scope = match home {
                Some(profile) => Scope::User { profile },
                // A bundle in /Applications that an ordinary account owns is theirs: so is its updater.
                None => match host.owner_uid(&dir).filter(|uid| *uid != 0).and_then(|uid| profiles.iter().find(|p| host.owner_uid(p) == Some(uid))) {
                    Some(profile) => Scope::User { profile: profile.clone() },
                    None => Scope::Machine,
                },
            };
            let updater = find_updater(host, app, &scope);
            let mut running: Vec<String> = procs.iter().filter_map(|p| running_version_of(&p.path, &dir, app)).collect();
            running.sort();
            running.dedup();
            Some(Install { app, scope, dir, updater, disk, running })
        })
        .collect()
}

pub fn installs_of(host: &dyn Host, apps: impl IntoIterator<Item = App>) -> Vec<Install> {
    let procs = host.processes();
    apps.into_iter().flat_map(|app| find_installs(host, app, &procs)).collect()
}

/// Looks at the Mac against the saved plan: updates the cycle and returns what the plan calls for.
pub fn refresh(host: &dyn Host, saved: &mut Saved, now: i64, enabled: bool) -> Scan {
    let plan = saved.active_plan(now).to_vec();
    let installs = installs_of(host, plan.iter().map(|entry| entry.app));
    let scan = evaluate(&installs, &plan);
    saved.apply_scan(&scan.relaunch, now, enabled);
    scan
}

// -------------------------------------------------------------------------------------------------
// The hourly pass
// -------------------------------------------------------------------------------------------------

/// Starts an updater and waits for it (at most [`UPDATER_BUDGET`]).
pub trait Runner {
    fn run(&self, command: &UpdaterCommand) -> Result<()>;
}

/// What the service does after a plan was fetched: look, then start the updaters that are due. Never panics out.
pub fn pass(host: &dyn Host, runner: &dyn Runner, saved: &mut Saved, now: i64, enabled: bool) {
    let scan = refresh(host, saved, now, enabled);
    for note in &scan.notes {
        logging::info(&format!("browser updates: {note}"));
    }
    if !scan.relaunch.is_empty() && !enabled {
        logging::info("browser updates: a browser needs to be restarted to finish its update, but the relaunch prompt is off");
    }
    let due: Vec<UpdaterRun> = saved.updaters_due(&scan.updaters, now).into_iter().cloned().collect();
    for run in due {
        let name = run.app.display_name();
        let command = match command_for(host, &run) {
            Ok(command) => command,
            Err(why) => {
                logging::info(&format!("browser updates: the {name} updater waits: {why}"));
                continue;
            }
        };
        match runner.run(&command) {
            Ok(()) => {
                logging::info(&format!("browser updates: ran the {name} updater for a version below the fixed one"));
                saved.note_updater_started(&run, now);
            }
            Err(err) => logging::warn(&format!("browser updates: the {name} updater failed: {err:#}")),
        }
    }
    saved.updater_started.retain(|_, at| now - *at < 24 * 3600);
}

/// `--diagnose-browsers [fixed-version]`: the core's text, then the command each updater would be given.
pub fn diagnose(host: &dyn Host, fixed: Option<&str>, prompts_on: bool) -> String {
    let installs = installs_of(host, App::ALL);
    let mut out = core::describe(&installs, fixed, prompts_on);
    out.push_str("\nUpdater commands (macOS; the \"start ... /ua\" words above are the Windows ones):\n");
    let mut any = false;
    for install in &installs {
        let Some(fixed) = fixed.filter(|f| core::decide(&install.disk, &install.running, f) == core::Verdict::RunUpdater) else { continue };
        let plan = [core::Entry { app: install.app, fixed_version: fixed.to_string(), cves: Vec::new() }];
        for run in evaluate(std::slice::from_ref(install), &plan).updaters {
            any = true;
            let what = match command_for(host, &run) {
                Ok(command) => format!("would run: {}", command.argv().join(" ")),
                Err(why) => format!("would wait: {why}"),
            };
            out.push_str(&format!("  {} at {}: {what}\n", install.app.as_str(), install.dir.display()));
        }
    }
    if !any {
        out.push_str("  none\n");
    }
    out
}

// -------------------------------------------------------------------------------------------------
// The real Mac
// -------------------------------------------------------------------------------------------------

pub struct SystemHost;

impl Host for SystemHost {
    fn profiles(&self) -> Vec<PathBuf> {
        let Ok(entries) = std::fs::read_dir("/Users") else { return Vec::new() };
        entries
            .flatten()
            .filter(|entry| entry.path().is_dir())
            .filter(|entry| {
                let name = entry.file_name().to_string_lossy().into_owned();
                !name.starts_with('.') && name != "Shared" && name != "Guest"
            })
            .map(|entry| entry.path())
            .collect()
    }

    fn is_file(&self, path: &Path) -> bool {
        path.is_file()
    }

    fn subdirs(&self, path: &Path) -> Vec<String> {
        let Ok(entries) = std::fs::read_dir(path) else { return Vec::new() };
        entries.flatten().filter(|entry| entry.path().is_dir()).map(|entry| entry.file_name().to_string_lossy().into_owned()).collect()
    }

    fn bundle_version(&self, app_dir: &Path) -> Option<String> {
        // The same `plutil` read the inventory uses (`system_info::read_plist_as_json`), so a binary plist works too.
        let output = Command::new("plutil").args(["-convert", "json", "-o", "-"]).arg(app_dir.join("Contents/Info.plist")).output().ok()?;
        output.status.success().then(|| version_from_plist_json(&String::from_utf8_lossy(&output.stdout))).flatten()
    }

    fn owner_uid(&self, path: &Path) -> Option<u32> {
        std::fs::metadata(path).ok().map(|m| m.uid())
    }

    /// The file is a real file (a link is refused, not followed), and so is every folder above it a real folder: each owned
    /// by root and writable by nobody else. Root runs this path, so whoever can write any folder on the way to it can swap
    /// what root runs.
    fn root_trusted(&self, path: &Path) -> bool {
        let only_root_writes = |m: &std::fs::Metadata| only_root_can_write(m.uid(), m.gid(), m.mode());
        std::fs::symlink_metadata(path).is_ok_and(|m| m.is_file() && only_root_writes(&m))
            && path.ancestors().skip(1).all(|dir| std::fs::symlink_metadata(dir).is_ok_and(|m| m.is_dir() && only_root_writes(&m)))
    }

    fn console_uid(&self) -> Option<u32> {
        self.owner_uid(Path::new("/dev/console")).filter(|uid| *uid != 0)
    }

    fn processes(&self) -> Vec<Proc> {
        match Command::new("/bin/ps").args(["-axww", "-o", "pid=,uid=,comm="]).output() {
            Ok(output) if output.status.success() => parse_ps(&String::from_utf8_lossy(&output.stdout)),
            _ => Vec::new(),
        }
    }
}

/// Owned by root and writable by nobody who is not root. Group write counts when the group is gid 0 (`wheel`): Microsoft
/// AutoUpdate ships as `root:wheel 775`, and wheel's only member is root (administrators are in `admin`, gid 80, which is
/// refused below); adding anyone to wheel, or making it their primary group, takes root already.
/// Any other group with write, and any "other" write, is somebody who could swap what root runs.
fn only_root_can_write(uid: u32, gid: u32, mode: u32) -> bool {
    uid == 0 && mode & 0o002 == 0 && (mode & 0o020 == 0 || gid == 0)
}

/// `CFBundleShortVersionString` out of `plutil -convert json` output.
pub fn version_from_plist_json(text: &str) -> Option<String> {
    let json: serde_json::Value = serde_json::from_str(text).ok()?;
    json["CFBundleShortVersionString"].as_str().map(|v| v.trim().to_string()).filter(|v| !v.is_empty())
}

/// Runs the command with the repo's bounded runner, which stops it (and what it started) at the budget.
pub struct SystemRunner;

impl Runner for SystemRunner {
    fn run(&self, command: &UpdaterCommand) -> Result<()> {
        let argv = command.argv();
        let mut process = Command::new(&argv[0]);
        process.args(&argv[1..]);
        let finished = crate::upgrade::run_bounded(process, Some(UPDATER_BUDGET))?;
        match finished.status {
            None => anyhow::bail!("it did not finish within {} minutes and was stopped", UPDATER_BUDGET.as_secs() / 60),
            Some(status) if !status.success() => anyhow::bail!("it exited with {status}"),
            Some(_) => Ok(()),
        }
    }
}

#[cfg(test)]
mod tests {
    #[test]
    fn root_trust_allows_wheel_group_write_and_nothing_else() {
        // Microsoft AutoUpdate: root:wheel, mode 775.
        assert!(only_root_can_write(0, 0, 0o775));
        assert!(only_root_can_write(0, 0, 0o755));
        assert!(only_root_can_write(0, 0, 0o644));
        // Another group with write (admin is gid 80), "other" write, or a non-root owner is not trusted.
        assert!(!only_root_can_write(0, 80, 0o775));
        assert!(!only_root_can_write(0, 0, 0o757));
        assert!(!only_root_can_write(0, 0, 0o777));
        assert!(!only_root_can_write(501, 0, 0o755));
        assert!(only_root_can_write(0, 80, 0o755));
    }

    use super::*;
    use std::cell::RefCell;
    use std::collections::{HashMap, HashSet};

    const NOW: i64 = 1_800_000_000;
    const FIXED: &str = "131.0.6778.108";
    const CHROME: &str = "/Applications/Google Chrome.app";
    const EDGE: &str = "/Applications/Microsoft Edge.app";
    const KEYSTONE: &str = "/Library/Google/GoogleSoftwareUpdate/GoogleSoftwareUpdate.bundle/Contents/Resources/GoogleSoftwareUpdateAgent.app/Contents/MacOS/GoogleSoftwareUpdateAgent";
    const MAU: &str = "/Library/Application Support/Microsoft/MAU2.0/Microsoft AutoUpdate.app/Contents/MacOS/msupdate";

    #[derive(Default)]
    struct FakeHost {
        profiles: Vec<PathBuf>,
        files: HashSet<String>,
        dirs: HashMap<String, Vec<String>>,
        versions: HashMap<String, String>,
        owners: HashMap<String, u32>,
        untrusted: HashSet<String>,
        console: Option<u32>,
        procs: Vec<Proc>,
    }

    impl FakeHost {
        fn bundle(&mut self, dir: &str, version: &str, owner: u32) {
            self.versions.insert(dir.to_string(), version.to_string());
            self.owners.insert(dir.to_string(), owner);
        }
        fn file(&mut self, path: &str) {
            self.files.insert(path.to_string());
        }
        fn home(&mut self, path: &str, uid: u32) {
            self.profiles.push(PathBuf::from(path));
            self.owners.insert(path.to_string(), uid);
        }
        /// A helper process from the framework folder `version`, as `ps` prints it.
        fn helper(&mut self, bundle: &str, framework: &str, version: &str, uid: u32) {
            let path = format!("{bundle}/Contents/Frameworks/{framework} Framework.framework/Versions/{version}/Helpers/{framework} Helper.app/Contents/MacOS/{framework} Helper");
            self.procs.push(Proc { pid: 100, uid, path });
        }
    }

    impl Host for FakeHost {
        fn profiles(&self) -> Vec<PathBuf> {
            self.profiles.clone()
        }
        fn is_file(&self, path: &Path) -> bool {
            self.files.contains(path.to_str().unwrap())
        }
        fn subdirs(&self, path: &Path) -> Vec<String> {
            self.dirs.get(path.to_str().unwrap()).cloned().unwrap_or_default()
        }
        fn bundle_version(&self, app_dir: &Path) -> Option<String> {
            self.versions.get(app_dir.to_str().unwrap()).cloned()
        }
        fn owner_uid(&self, path: &Path) -> Option<u32> {
            self.owners.get(path.to_str().unwrap()).copied()
        }
        fn root_trusted(&self, path: &Path) -> bool {
            !self.untrusted.contains(path.to_str().unwrap())
        }
        fn console_uid(&self) -> Option<u32> {
            self.console
        }
        fn processes(&self) -> Vec<Proc> {
            self.procs.clone()
        }
    }

    #[derive(Default)]
    struct Recorder(RefCell<Vec<UpdaterCommand>>);

    impl Runner for Recorder {
        fn run(&self, command: &UpdaterCommand) -> Result<()> {
            self.0.borrow_mut().push(command.clone());
            Ok(())
        }
    }

    fn plan(app: App, fixed: &str) -> Vec<core::Entry> {
        vec![core::Entry { app, fixed_version: fixed.to_string(), cves: vec!["CVE-2026-0001".to_string()] }]
    }

    fn saved_with(plan: Vec<core::Entry>) -> Saved {
        let mut saved = Saved::default();
        saved.set_plan(plan, NOW);
        saved
    }

    #[test]
    fn chrome_below_fixed_with_the_new_version_on_disk_and_an_old_helper_running_needs_a_relaunch() {
        let mut host = FakeHost::default();
        host.bundle(CHROME, FIXED, 0);
        host.helper(CHROME, "Google Chrome", "131.0.6778.86", 501);
        let mut saved = saved_with(plan(App::Chrome, FIXED));

        let scan = refresh(&host, &mut saved, NOW, true);

        assert_eq!(scan.relaunch, vec![App::Chrome]);
        assert!(scan.updaters.is_empty());
        let cycle = saved.cycle.expect("a cycle opens");
        assert_eq!(cycle.deadline(), NOW + core::DEADLINE_SECS, "with a deadline three days out");
    }

    #[test]
    fn chrome_below_fixed_and_not_downloaded_chooses_the_system_updater_as_root_and_does_not_run_it_here() {
        let mut host = FakeHost::default();
        host.bundle(CHROME, "131.0.6778.86", 0);
        host.file(KEYSTONE);
        let installs = installs_of(&host, [App::Chrome]);
        let scan = evaluate(&installs, &plan(App::Chrome, FIXED));

        assert!(scan.relaunch.is_empty());
        let command = command_for(&host, &scan.updaters[0]).unwrap();
        assert_eq!(command.run_as, RunAs::Root);
        assert_eq!(command.argv(), vec![KEYSTONE.to_string(), "-runMode".into(), "ifneeded".into()]);
    }

    #[test]
    fn the_versioned_googleupdater_folder_wins_by_number_and_needs_its_executable() {
        let mut host = FakeHost::default();
        host.bundle(CHROME, "131.0.6778.86", 0);
        let base = "/Library/Google/GoogleUpdater";
        host.dirs.insert(base.to_string(), vec!["9.0.0.1".into(), "138.0.7204.50".into(), "junk".into(), "200.0.0.0".into()]);
        host.file(&format!("{base}/138.0.7204.50/GoogleUpdater.app/Contents/MacOS/GoogleUpdater"));
        host.file(&format!("{base}/9.0.0.1/GoogleUpdater.app/Contents/MacOS/GoogleUpdater"));
        host.file(KEYSTONE);

        let install = &installs_of(&host, [App::Chrome])[0];

        assert_eq!(install.updater, Some(PathBuf::from(format!("{base}/138.0.7204.50/GoogleUpdater.app/Contents/MacOS/GoogleUpdater"))), "200.0.0.0 has no executable");
        let run = &evaluate(std::slice::from_ref(install), &plan(App::Chrome, FIXED)).updaters[0];
        assert_eq!(command_for(&host, run).unwrap().args, vec!["--wake", "--system"]);
    }

    #[test]
    fn an_updater_root_cannot_trust_is_not_used() {
        let mut host = FakeHost::default();
        host.bundle(CHROME, "131.0.6778.86", 0);
        host.file(KEYSTONE);
        host.untrusted.insert(KEYSTONE.to_string());

        assert_eq!(installs_of(&host, [App::Chrome])[0].updater, None, "writable by somebody else: root will not run it");
    }

    #[test]
    fn at_or_above_fixed_nothing_is_done_and_an_unreadable_running_version_is_not_old() {
        let mut host = FakeHost::default();
        host.bundle(CHROME, "132.0.1.2", 0);
        host.file(KEYSTONE);
        host.helper(CHROME, "Google Chrome", "132.0.1.2", 501);
        host.procs.push(Proc { pid: 7, uid: 501, path: format!("{CHROME}/Contents/Frameworks/Google Chrome Framework.framework/Versions/garbage/x") });
        host.procs.push(Proc { pid: 8, uid: 501, path: format!("{CHROME}/Contents/MacOS/Google Chrome") });
        let scan = evaluate(&installs_of(&host, [App::Chrome]), &plan(App::Chrome, FIXED));

        assert!(scan.relaunch.is_empty() && scan.updaters.is_empty() && scan.notes.is_empty());
    }

    #[test]
    fn the_version_comes_from_the_number_parts_not_the_text() {
        let mut host = FakeHost::default();
        host.bundle(CHROME, "131.0.6778.108", 0);
        host.helper(CHROME, "Google Chrome", "131.0.6778.86", 501); // "86" > "108" as text
        let scan = evaluate(&installs_of(&host, [App::Chrome]), &plan(App::Chrome, FIXED));
        assert_eq!(scan.relaunch, vec![App::Chrome]);
    }

    #[test]
    fn a_per_user_install_is_updated_in_that_users_context_never_as_root() {
        let mut host = FakeHost::default();
        host.home("/Users/alice", 501);
        host.home("/Users/bob", 502);
        let alice = "/Users/alice/Applications/Google Chrome.app";
        host.bundle(alice, "131.0.6778.86", 501);
        let updater = "/Users/alice/Library/Google/GoogleSoftwareUpdate/GoogleSoftwareUpdate.bundle/Contents/Resources/GoogleSoftwareUpdateAgent.app/Contents/MacOS/GoogleSoftwareUpdateAgent";
        host.file(updater);

        let installs = installs_of(&host, [App::Chrome]);
        assert_eq!(installs.len(), 1, "bob has none");
        assert_eq!(installs[0].scope, Scope::User { profile: PathBuf::from("/Users/alice") });
        let run = &evaluate(&installs, &plan(App::Chrome, FIXED)).updaters[0];
        let argv = command_for(&host, run).unwrap().argv();

        assert_eq!(
            argv,
            ["/bin/launchctl", "asuser", "501", "/usr/bin/sudo", "-u", "#501", "-H", updater, "-runMode", "ifneeded"].map(String::from).to_vec()
        );
    }

    #[test]
    fn a_bundle_in_applications_owned_by_an_ordinary_account_is_that_accounts() {
        let mut host = FakeHost::default();
        host.home("/Users/alice", 501);
        host.bundle(CHROME, "131.0.6778.86", 501);

        assert_eq!(installs_of(&host, [App::Chrome])[0].scope, Scope::User { profile: PathBuf::from("/Users/alice") });
    }

    #[test]
    fn edge_uses_microsoft_autoupdate_in_the_console_users_session() {
        let mut host = FakeHost::default();
        host.bundle(EDGE, "130.0.2849.50", 0);
        host.file(MAU);
        host.console = Some(501);
        let run = &evaluate(&installs_of(&host, [App::Edge]), &plan(App::Edge, "131.0.2903.51")).updaters[0];

        let argv = command_for(&host, run).unwrap().argv();

        assert_eq!(&argv[..7], ["/bin/launchctl", "asuser", "501", "/usr/bin/sudo", "-u", "#501", "-H"]);
        assert_eq!(&argv[7..], [MAU, "--install", "--apps", "EDGE01"]);

        host.console = None;
        assert!(command_for(&host, run).is_err(), "nobody signed in: it waits, never root");
    }

    #[test]
    fn firefox_and_bad_entries_are_ignored() {
        let plan_json = r#"{"browsers":[{"app":"firefox","fixed_version":"130.0","cves":[]},{"app":"chrome","fixed_version":"x.y","cves":[]},{"app":"edge","fixed_version":"131.0.2903.51","cves":["CVE-2026-0002","nope; rm -rf /"]}]}"#;
        let entries = core::parse_plan_response(plan_json).unwrap();
        assert_eq!(entries.len(), 1);
        assert_eq!(entries[0].app, App::Edge);
        assert_eq!(entries[0].cves, vec!["CVE-2026-0002"]);

        let mut host = FakeHost::default();
        host.bundle("/Applications/Firefox.app", "100.0", 0);
        assert!(installs_of(&host, App::ALL).is_empty());
    }

    #[test]
    fn with_the_switch_off_there_is_no_cycle_and_no_prompt_but_the_updater_still_runs_once() {
        let mut host = FakeHost::default();
        host.bundle(CHROME, "131.0.6778.86", 0);
        host.file(KEYSTONE);
        host.bundle(EDGE, "131.0.2903.51", 0);
        host.helper(EDGE, "Microsoft Edge", "130.0.0.1", 501);
        let mut saved = saved_with([plan(App::Chrome, FIXED), plan(App::Edge, "131.0.2903.51")].concat());
        let runner = Recorder::default();

        pass(&host, &runner, &mut saved, NOW, false);

        assert_eq!(runner.0.borrow().len(), 1, "the Chrome updater");
        assert_eq!(saved.cycle, None, "nobody is prompted and no deadline started");
        pass(&host, &runner, &mut saved, NOW + 60, false);
        assert_eq!(runner.0.borrow().len(), 1, "the cool-down holds it back");
        pass(&host, &runner, &mut saved, NOW + core::UPDATER_COOLDOWN_SECS + 1, true);
        assert_eq!(runner.0.borrow().len(), 2, "and it is due again after it");
        assert!(saved.cycle.is_some(), "switched on: the Edge relaunch opens a cycle");
    }

    #[test]
    fn a_stale_plan_is_not_acted_on() {
        let mut host = FakeHost::default();
        host.bundle(CHROME, "131.0.6778.86", 0);
        host.file(KEYSTONE);
        let mut saved = Saved::default();
        saved.set_plan(plan(App::Chrome, FIXED), NOW - core::PLAN_MAX_AGE_SECS - 1);
        let runner = Recorder::default();

        pass(&host, &runner, &mut saved, NOW, true);

        assert!(runner.0.borrow().is_empty());
    }

    #[test]
    fn ps_lines_with_spaces_in_the_path_are_read() {
        let procs = parse_ps("  1   0 /sbin/launchd\n 4242  501 /Applications/Google Chrome.app/Contents/MacOS/Google Chrome\nnot a line\n");
        assert_eq!(procs.len(), 2);
        assert_eq!(procs[1], Proc { pid: 4242, uid: 501, path: "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome".into() });
        assert_eq!(own_bundles(&procs, 501, App::Chrome), vec![PathBuf::from(CHROME)]);
        assert!(own_bundles(&procs, 502, App::Chrome).is_empty(), "another person's browser is theirs");
        assert!(own_bundles(&procs, 501, App::Edge).is_empty());
    }

    #[test]
    fn the_plist_version_is_read_from_json() {
        assert_eq!(version_from_plist_json(r#"{"CFBundleShortVersionString":" 131.0.6778.108 ","CFBundleVersion":"6778.108"}"#), Some("131.0.6778.108".into()));
        assert_eq!(version_from_plist_json("{}"), None);
        assert_eq!(version_from_plist_json("not json"), None);
    }

    #[test]
    fn diagnose_prints_the_installs_the_command_and_the_decision() {
        let mut host = FakeHost::default();
        host.bundle(CHROME, "131.0.6778.86", 0);
        host.file(KEYSTONE);
        let text = diagnose(&host, Some(FIXED), false);
        assert!(text.contains("on disk: 131.0.6778.86"), "{text}");
        assert!(text.contains(&format!("would run: {KEYSTONE} -runMode ifneeded")), "{text}");
        assert!(text.contains("switch is absent") || text.contains("absent"), "{text}");
        assert!(diagnose(&FakeHost::default(), None, true).contains("no install found"));
    }
}
