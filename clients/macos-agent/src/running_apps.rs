//! Whether an application with a patch waiting is open right now — the one question that decides
//! whether patching it can go ahead without asking anybody.
//!
//! An upgrade quits what it replaces: an AI-researched script is told to quit the application
//! first, and Homebrew's own `start_upgrade` quits a cask's app before installing it. Done to an
//! application nobody has open, that costs the person at the desk nothing, so `patch_cycle`
//! patches those silently — at every check-in (`patch_cycle::run_silent`) and at the front of a
//! due cycle (`patch_cycle::run`) — and only the applications this module finds open are left for
//! the confirm/delay prompt.
//!
//! **Not knowing is answered as "open".** A process listing that failed, a Homebrew cask whose
//! bundles `brew info` would not name, a row this module has no way to match: each one leaves the
//! row to the prompt, which is exactly where every row went before this module existed. The
//! failure this guards against — quitting somebody's open application with no warning — is the
//! one thing the feature must never do, and a row prompted for unnecessarily costs a dialog.
//!
//! What "open" means, by the kind of row (each in the terms the inventory reported it in):
//!
//! - **A bundle** (standalone, App Store, a JDK): some process's executable lives inside a bundle
//!   whose inventory name, or `CFBundleIdentifier`, is the row's. The bundle is the *outermost*
//!   `.app`/`.jdk` in the path, because helpers are bundles inside bundles —
//!   `Google Chrome.app/Contents/Frameworks/…/Google Chrome Helper.app` is Chrome being open — and
//!   it is read through `system_info::bundle_name_and_identifier`, the inventory's own reader.
//!   Matching the identifier too is deliberately generous: every OpenJDK shares
//!   `net.java.openjdk.jdk`, so one running `java` holds back every JDK row, which costs a prompt.
//! - **A Homebrew cask**: a process is running from one of the bundles that cask places
//!   (`system_info::homebrew_cask_bundles`). A cask that names no bundle is not known to be shut.
//! - **A Homebrew formula**: a process's executable is under `<prefix>/Cellar/<formula>/`, which
//!   is where every keg lives and what `proc_pidpath` reports even for a binary launched through
//!   the `bin/` symlink.
//!
//! Every process on the Mac counts, not only this user's: an application left open in another
//! user's fast-user-switching session is quit by the upgrade all the same.
//!
//! Kept identical in intent in the other two agents; what each platform matches on differs and is
//! described in each one's copy. [`partition`] is the shared rule, and is the same in all three.

use std::collections::{HashMap, HashSet};
use std::path::{Component, Path, PathBuf};

use crate::system_info;
use crate::upgrade::UpgradeStatus;

/// Splits `apps` into those `is_open` says are shut — patchable now, without asking — and the
/// rest, in their original order. `None` from `is_open` ("could not tell") lands with the open
/// ones; see the module docs for why that is the rule the whole feature rests on. Kept identical
/// in the other two agents.
pub fn partition<T>(apps: Vec<T>, is_open: impl Fn(&T) -> Option<bool>) -> (Vec<T>, Vec<T>) {
    apps.into_iter().partition(|app| is_open(app) == Some(false))
}

/// What a process listing found: the outermost bundle each running executable sits in, with the
/// name and identifier the inventory gives that bundle, and the formulae running out of a keg.
#[derive(Debug, Default)]
struct Snapshot {
    bundle_paths: HashSet<PathBuf>,
    bundle_names: HashSet<String>,
    bundle_identifiers: HashSet<String>,
    formulae: HashSet<String>,
}

impl Snapshot {
    /// Builds a snapshot from executable paths, reading each distinct bundle once through
    /// `read_bundle`. Split from [`take_snapshot`] so the matching is tested without a process
    /// table or a real bundle.
    fn from_paths(paths: impl IntoIterator<Item = PathBuf>, read_bundle: impl Fn(&Path) -> Option<(String, Option<String>)>) -> Self {
        let mut snapshot = Snapshot::default();
        for path in paths {
            if let Some(formula) = cellar_formula(&path) {
                snapshot.formulae.insert(formula);
            }
            let Some(bundle) = outermost_bundle(&path) else { continue };
            if !snapshot.bundle_paths.insert(bundle.clone()) {
                continue;
            }
            if let Some((name, identifier)) = read_bundle(&bundle) {
                snapshot.bundle_names.insert(name);
                snapshot.bundle_identifiers.extend(identifier);
            }
        }
        snapshot
    }

    /// `Some(true)`/`Some(false)` when this snapshot can say, `None` when it cannot.
    fn is_open(&self, app: &UpgradeStatus, cask_bundles: Option<&HashMap<String, Vec<PathBuf>>>) -> Option<bool> {
        if app.package_manager.as_deref() == Some(system_info::HOMEBREW_NAME) {
            let token = app.application_identifier.as_deref().unwrap_or(&app.application_name);
            if self.formulae.contains(token) {
                return Some(true);
            }
            return match cask_bundles {
                Some(casks) => match casks.get(token) {
                    // A cask that names nothing the scan looks at could be running from anywhere.
                    Some(bundles) if bundles.is_empty() => None,
                    Some(bundles) => Some(bundles.iter().any(|bundle| self.bundle_paths.contains(bundle))),
                    // Not a cask, so a formula — and not one running out of its keg.
                    None => Some(false),
                },
                // Formula or cask cannot be told apart without `brew info`, and a cask cannot be
                // matched without it either.
                None => None,
            };
        }

        let by_identifier = app.application_identifier.as_ref().is_some_and(|id| self.bundle_identifiers.contains(id));
        Some(by_identifier || self.bundle_names.contains(&app.application_name))
    }
}

/// The outermost `.app` or `.jdk` directory on `path`, if any.
fn outermost_bundle(path: &Path) -> Option<PathBuf> {
    let mut prefix = PathBuf::new();
    for component in path.components() {
        prefix.push(component);
        if let Component::Normal(name) = component {
            let name = Path::new(name);
            if matches!(name.extension().and_then(|ext| ext.to_str()), Some("app" | "jdk")) {
                return Some(prefix);
            }
        }
    }
    None
}

/// The formula a keg path belongs to: the component after `Cellar`.
fn cellar_formula(path: &Path) -> Option<String> {
    let mut components = path.components();
    while let Some(component) = components.next() {
        if component == Component::Normal("Cellar".as_ref()) {
            return components.next().and_then(|next| next.as_os_str().to_str()).map(str::to_string);
        }
    }
    None
}

/// Every running process's executable path. A process this one may not inspect, or one that
/// exits between the two calls, is simply absent; only the listing itself failing is an error.
fn running_executables() -> anyhow::Result<Vec<PathBuf>> {
    // SAFETY: a null buffer asks for the count only.
    let count = unsafe { libc::proc_listallpids(std::ptr::null_mut(), 0) };
    if count <= 0 {
        anyhow::bail!("proc_listallpids returned {count}");
    }
    // Headroom for processes started between the two calls.
    let mut pids = vec![0 as libc::pid_t; count as usize + 64];
    let bytes = (pids.len() * std::mem::size_of::<libc::pid_t>()) as libc::c_int;
    // SAFETY: the buffer is `bytes` long and lives across the call.
    let filled = unsafe { libc::proc_listallpids(pids.as_mut_ptr().cast(), bytes) };
    if filled <= 0 {
        anyhow::bail!("proc_listallpids returned {filled}");
    }
    pids.truncate(filled as usize);

    let mut paths = Vec::with_capacity(pids.len());
    let mut buffer = vec![0u8; libc::PROC_PIDPATHINFO_MAXSIZE as usize];
    for pid in pids.into_iter().filter(|pid| *pid > 0) {
        // SAFETY: the buffer is PROC_PIDPATHINFO_MAXSIZE long and lives across the call.
        let length = unsafe { libc::proc_pidpath(pid, buffer.as_mut_ptr().cast(), buffer.len() as u32) };
        if length > 0 {
            paths.push(PathBuf::from(String::from_utf8_lossy(&buffer[..length as usize]).into_owned()));
        }
    }
    Ok(paths)
}

fn take_snapshot() -> anyhow::Result<Snapshot> {
    Ok(Snapshot::from_paths(running_executables()?, system_info::bundle_name_and_identifier))
}

/// Answers "is this open?" for one pass of patching. The cask map is read once per pass —
/// casks do not move mid-cycle, and `brew info` takes a second or two — while the process table
/// is read afresh for every question, because a pass can run for many minutes and somebody may
/// open an application between the moment the list was split and the moment its turn comes.
pub struct Probe {
    cask_bundles: Option<HashMap<String, Vec<PathBuf>>>,
}

impl Probe {
    /// `apps` are the rows about to be asked about; `brew info` is only run when one of them is a
    /// Homebrew row.
    pub fn new(apps: &[UpgradeStatus]) -> Self {
        let any_homebrew = apps.iter().any(|app| app.package_manager.as_deref() == Some(system_info::HOMEBREW_NAME));
        Probe { cask_bundles: if any_homebrew { system_info::homebrew_cask_bundles() } else { None } }
    }

    /// `None` when it could not tell — see [`partition`] for what that means.
    pub fn is_open(&self, app: &UpgradeStatus) -> Option<bool> {
        match take_snapshot() {
            Ok(snapshot) => snapshot.is_open(app, self.cask_bundles.as_ref()),
            Err(err) => {
                crate::logging::warn(&format!("could not list running processes, so {} is treated as open: {err:#}", app.application_name));
                None
            }
        }
    }
}

/// Whether any process runs from a bundle called `name`, by the inventory's name for it or by its
/// directory — for a pending update that needs no restart (`main::install_updates_without_restart`),
/// whose listing gives a title (`Safari`) and nothing else to match on. `None` when it could not tell.
pub fn is_bundle_open(name: &str) -> Option<bool> {
    match take_snapshot() {
        Ok(snapshot) => Some(snapshot.has_bundle_named(name)),
        Err(err) => {
            crate::logging::warn(&format!("could not list running processes, so {name} is treated as open: {err:#}"));
            None
        }
    }
}

/// Whether `name` is an application in `/Applications`, the one kind of no-restart update whose use
/// [`is_bundle_open`] can see. A title that names none (Command Line Tools for Xcode, XProtect) can be in
/// use with no bundle running from it, a build calling the compilers say, so the silent pass leaves it
/// for the prompt. `/Applications/Safari.app` is a link into Safari's cryptex, which `exists` follows.
pub fn is_installed_application(name: &str) -> bool {
    !name.contains('/') && std::path::Path::new("/Applications").join(format!("{name}.app")).exists()
}

impl Snapshot {
    fn has_bundle_named(&self, name: &str) -> bool {
        self.bundle_names.contains(name) || self.bundle_paths.iter().any(|bundle| bundle.file_stem().is_some_and(|stem| stem == name))
    }
}

/// Whether nobody at all is signed in to this Mac: the gate for the daemon's own login-window pass
/// (`main::patch_applications_at_login_window`). Each signed-in GUI session has its own `loginwindow`
/// running as that user — fast-user-switched sessions that are in the background included — and at
/// the login window with nobody signed in the only one is root's. So one non-root `loginwindow` means
/// somebody is signed in, and their per-user agent runs the silent pass itself.
///
/// Not `self_removal::console_username`: `/dev/console` reads root at the login window even while a
/// fast-user-switched user is still signed in. **`false` whenever it cannot tell** (`ps` failing, or
/// no `loginwindow` listed), the same "could not tell is open" rule as [`Probe::is_open`] applied to sessions.
pub fn nobody_signed_in() -> bool {
    match std::process::Command::new("/bin/ps").args(["-axo", "uid=,comm="]).output() {
        Ok(output) if output.status.success() => nobody_signed_in_from(&String::from_utf8_lossy(&output.stdout)),
        Ok(output) => {
            crate::logging::warn(&format!("could not list sessions (ps exited {}), so somebody is treated as signed in", output.status));
            false
        }
        Err(err) => {
            crate::logging::warn(&format!("could not list sessions, so somebody is treated as signed in: {err}"));
            false
        }
    }
}

/// The pure half of [`nobody_signed_in`], over `ps -axo uid=,comm=` output. True only when at least one
/// line's command is `loginwindow` (its last path component) and every such line's uid is 0. Matched
/// on uid, not user name, because `ps` truncates long names.
fn nobody_signed_in_from(ps_output: &str) -> bool {
    let mut sessions = ps_output
        .lines()
        .filter_map(|line| {
            let line = line.trim_start();
            let (uid, command) = line.split_once(char::is_whitespace)?;
            let command = command.trim();
            (Path::new(command).file_name()? == "loginwindow").then_some(uid)
        })
        .peekable();
    sessions.peek().is_some() && sessions.all(|uid| uid == "0")
}

/// What the silent pass has already tried, so a row it cannot patch is not retried every hour.
///
/// The silent pass runs hourly; the prompted cycle runs once per patching interval. Without this, an
/// upgrade that fails — or a row the server keeps counting behind while its script correctly finds
/// nothing to do — would be retried, re-reported and (for anything an upgrade quits before failing)
/// re-quit every hour rather than once per cycle. So each `(application, target version)` the pass
/// attempts is written down with the signature of what it ran and when, and later passes skip it.
/// An entry whose row is no longer pending is dropped.
///
/// A skipped row is tried again by the pass itself, with nobody needing to be there, on any of three
/// things. A new target version. A different signature: somebody has signed a fix for the script
/// that failed, which used to reach an unattended machine only once a new version shipped, because
/// on Windows and macOS the due cycle needs somebody logged in. Or [`SILENT_RETRY_AFTER_SECS`] since
/// the last attempt, for a failure that was only ever transient (an installer busy, a download
/// dropped). An entry recorded with no signature — the OS passes' `silent-os-attempts.json`, where
/// nothing is signed — never expires, and is tried once per revision or label as before. Kept
/// identical in the other two agents.
#[derive(Debug, Default, PartialEq, Eq, serde::Serialize, serde::Deserialize)]
pub struct SilentAttempts {
    attempted: Vec<(String, Option<String>)>,
    /// The signature each entry of `attempted` ran with, index for index. Beside the tuple rather
    /// than in it, because serde reads a tuple at a fixed length and every file written before this
    /// existed would then fail to load; `load` pads a file that has none.
    #[serde(default)]
    signatures: Vec<Option<String>>,
    /// When each entry of `attempted` was tried, in epoch seconds, index for index.
    #[serde(default)]
    tried_at: Vec<u64>,
}

/// How long the silent pass leaves a signed row it has tried before trying it again at the same
/// target and signature: a day, so a row that keeps failing is re-reported daily rather than hourly.
pub const SILENT_RETRY_AFTER_SECS: u64 = 24 * 60 * 60;

impl SilentAttempts {
    /// What is on disk, or nothing tried yet when the file is missing or unreadable — which costs at
    /// most one extra attempt per row. A file from before signatures were kept reads as tried with
    /// none, at epoch 0: an application row, which now comes with a signature, is tried once more.
    pub fn load(path: &std::path::Path) -> Self {
        let mut attempts: Self =
            std::fs::read_to_string(path).ok().and_then(|text| serde_json::from_str(&text).ok()).unwrap_or_default();
        attempts.signatures.resize(attempts.attempted.len(), None);
        attempts.tried_at.resize(attempts.attempted.len(), 0);
        attempts
    }

    pub fn save(&self, path: &std::path::Path) {
        let written = serde_json::to_string(self).map_err(anyhow::Error::from).and_then(|text| Ok(std::fs::write(path, text)?));
        if let Err(err) = written {
            crate::logging::warn(&format!("could not record the silent pass's attempts at {}: {err:#}", path.display()));
        }
    }

    /// Forgets every attempt whose `(name, version)` is not among `pending` — patched since, or
    /// moved on to a newer target.
    pub fn retain_pending<'a>(&mut self, pending: impl IntoIterator<Item = (&'a str, Option<&'a str>)>) {
        let pending: Vec<(&str, Option<&str>)> = pending.into_iter().collect();
        let old = std::mem::take(self);
        for ((entry, signature), tried_at) in old.attempted.into_iter().zip(old.signatures).zip(old.tried_at) {
            if pending.iter().any(|(n, v)| n.eq_ignore_ascii_case(&entry.0) && *v == entry.1.as_deref()) {
                self.attempted.push(entry);
                self.signatures.push(signature);
                self.tried_at.push(tried_at);
            }
        }
    }

    /// Whether the pass leaves this row alone: tried at this target with this signature, and — when
    /// there is a signature — less than [`SILENT_RETRY_AFTER_SECS`] before `now`. A stamp *after*
    /// `now` counts as expired: it was written while the clock was ahead (a flat CMOS battery, a VM
    /// resumed from an old snapshot), and trusting it would hold the row back until the corrected
    /// clock caught up with the wrong one. A clock that was behind costs one early retry instead.
    pub fn already_tried(&self, name: &str, version: Option<&str>, signature: Option<&str>, now: u64) -> bool {
        self.position(name, version).is_some_and(|i| {
            self.signatures[i].as_deref() == signature
                && (signature.is_none() || now.checked_sub(self.tried_at[i]).is_some_and(|age| age < SILENT_RETRY_AFTER_SECS))
        })
    }

    /// Written down at `now`, replacing an earlier attempt at the same target.
    pub fn record(&mut self, name: &str, version: Option<&str>, signature: Option<&str>, now: u64) {
        match self.position(name, version) {
            Some(i) => {
                self.signatures[i] = signature.map(str::to_string);
                self.tried_at[i] = now;
            }
            None => {
                self.attempted.push((name.to_string(), version.map(str::to_string)));
                self.signatures.push(signature.map(str::to_string));
                self.tried_at.push(now);
            }
        }
    }

    fn position(&self, name: &str, version: Option<&str>) -> Option<usize> {
        self.attempted.iter().position(|(n, v)| n.eq_ignore_ascii_case(name) && v.as_deref() == version)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::upgrade::UpgradeMethod;

    fn row(name: &str, identifier: Option<&str>, package_manager: Option<&str>) -> UpgradeStatus {
        UpgradeStatus {
            application_name: name.to_string(),
            installed_version: "1.0".to_string(),
            latest_version: Some("2.0".to_string()),
            update_available: true,
            method: UpgradeMethod::Script,
            application_identifier: identifier.map(str::to_string),
            command: None,
            notes: None,
            script: None,
            script_signature: None,
            command_signature: None,
            package_manager: package_manager.map(str::to_string),
            action: None,
            self_service: false,
            action_signature: None,
            secrets: Vec::new(),
        }
    }

    #[test]
    fn nobody_is_signed_in_only_when_root_owns_every_loginwindow() {
        let root = "    0 /usr/sbin/cfprefsd\n    0 /System/Library/CoreServices/loginwindow.app/Contents/MacOS/loginwindow\n";
        assert!(nobody_signed_in_from(root));
        assert!(nobody_signed_in_from("0 loginwindow\n"));
        // A signed-in user, and a fast-user-switched one in the background beside root's.
        assert!(!nobody_signed_in_from("  501 loginwindow\n"));
        assert!(!nobody_signed_in_from("    0 loginwindow\n  501 loginwindow\n"));
        // Could not tell: nothing listed, nothing parsable.
        assert!(!nobody_signed_in_from("    0 /usr/sbin/cfprefsd\n  501 Finder\n"));
        assert!(!nobody_signed_in_from(""));
        assert!(!nobody_signed_in_from("ps: illegal option\nloginwindow\n"));
        // A command merely containing the name is not the login window.
        assert!(!nobody_signed_in_from("0 /tmp/not-loginwindow\n"));
    }

    fn snapshot(paths: &[&str]) -> Snapshot {
        Snapshot::from_paths(paths.iter().map(PathBuf::from), |bundle| {
            let stem = bundle.file_stem()?.to_str()?.to_string();
            Some((stem.clone(), Some(format!("com.example.{}", stem.to_lowercase().replace(' ', "")))))
        })
    }

    #[test]
    fn a_helper_inside_a_bundle_counts_as_the_bundle_being_open() {
        let running = snapshot(&["/Applications/Google Chrome.app/Contents/Frameworks/Chrome.framework/Helpers/Google Chrome Helper.app/Contents/MacOS/Google Chrome Helper"]);
        assert_eq!(running.is_open(&row("Google Chrome", None, None), None), Some(true));
        assert_eq!(running.is_open(&row("Google Chrome Helper", None, None), None), Some(false));
    }

    /// Safari runs out of a cryptex since macOS 13, not /Applications; and a bundle whose Info.plist
    /// could not be read still counts by its directory, since "could not tell" must not read as shut.
    #[test]
    fn a_bundle_named_by_an_update_title_is_found_by_name_or_directory() {
        let safari = "/System/Volumes/Preboot/Cryptexes/App/System/Applications/Safari.app/Contents/MacOS/Safari";
        assert!(snapshot(&[safari]).has_bundle_named("Safari"));
        assert!(Snapshot::from_paths([PathBuf::from(safari)], |_| None).has_bundle_named("Safari"));
        assert!(!snapshot(&["/Applications/Slack.app/Contents/MacOS/Slack"]).has_bundle_named("Safari"));
    }

    /// Only a title naming an application can be checked for being in use, so only that kind is
    /// installed without asking. Command Line Tools has no bundle, and could be mid-build.
    #[test]
    fn only_a_title_naming_an_installed_application_is_installed_without_asking() {
        assert!(is_installed_application("Safari"));
        assert!(!is_installed_application("Command Line Tools for Xcode"));
        assert!(!is_installed_application("../Applications/Safari"));
    }

    #[test]
    fn a_bundle_is_matched_by_identifier_as_well_as_by_name() {
        let running = snapshot(&["/Applications/Folder/Slack.app/Contents/MacOS/Slack"]);
        assert_eq!(running.is_open(&row("Slack for Desktop", Some("com.example.slack"), None), None), Some(true));
        assert_eq!(running.is_open(&row("Zoom", Some("us.zoom.xos"), None), None), Some(false));
    }

    #[test]
    fn a_formula_is_open_when_something_runs_out_of_its_keg() {
        let running = snapshot(&["/opt/homebrew/Cellar/node/24.1.0/bin/node"]);
        let casks = HashMap::new();
        assert_eq!(running.is_open(&row("node", Some("node"), Some("Homebrew")), Some(&casks)), Some(true));
        assert_eq!(running.is_open(&row("git", Some("git"), Some("Homebrew")), Some(&casks)), Some(false));
    }

    #[test]
    fn a_cask_is_open_when_one_of_its_bundles_is() {
        let running = snapshot(&["/Applications/Firefox.app/Contents/MacOS/firefox"]);
        let casks = HashMap::from([
            ("firefox".to_string(), vec![PathBuf::from("/Applications/Firefox.app")]),
            ("iterm2".to_string(), vec![PathBuf::from("/Applications/iTerm.app")]),
        ]);
        assert_eq!(running.is_open(&row("firefox", Some("firefox"), Some("Homebrew")), Some(&casks)), Some(true));
        assert_eq!(running.is_open(&row("iterm2", Some("iterm2"), Some("Homebrew")), Some(&casks)), Some(false));
    }

    #[test]
    fn a_homebrew_row_is_not_known_to_be_shut_without_brew_info_or_a_bundle_to_check() {
        let running = snapshot(&[]);
        assert_eq!(running.is_open(&row("firefox", Some("firefox"), Some("Homebrew")), None), None);
        let casks = HashMap::from([("font-fira-code".to_string(), Vec::new())]);
        assert_eq!(running.is_open(&row("font-fira-code", Some("font-fira-code"), Some("Homebrew")), Some(&casks)), None);
    }

    #[test]
    fn a_jdk_is_its_directory() {
        assert_eq!(
            outermost_bundle(Path::new("/Library/Java/JavaVirtualMachines/temurin-26.jdk/Contents/Home/bin/java")),
            Some(PathBuf::from("/Library/Java/JavaVirtualMachines/temurin-26.jdk"))
        );
        assert_eq!(outermost_bundle(Path::new("/usr/bin/ssh")), None);
    }

    #[test]
    fn an_attempt_is_skipped_until_its_target_moves_on_or_it_stops_being_pending() {
        let mut attempts = SilentAttempts::default();
        attempts.record("Firefox", Some("2.0"), Some("sig-a"), 1_000);
        attempts.record("GIMP", None, Some("sig-b"), 1_000);
        assert!(attempts.already_tried("firefox", Some("2.0"), Some("sig-a"), 1_000));
        assert!(!attempts.already_tried("Firefox", Some("3.0"), Some("sig-a"), 1_000), "a new target version is a new attempt");

        attempts.retain_pending([("Firefox", Some("3.0")), ("GIMP", None)]);
        assert!(!attempts.already_tried("Firefox", Some("2.0"), Some("sig-a"), 1_000), "the old target is forgotten");
        assert!(attempts.already_tried("GIMP", None, Some("sig-b"), 1_000), "still pending, still skipped");

        attempts.retain_pending(std::iter::empty());
        assert_eq!(attempts, SilentAttempts::default(), "nothing pending, nothing remembered");
    }

    #[test]
    fn an_attempt_is_tried_again_once_a_fix_is_signed_or_a_day_has_passed() {
        let mut attempts = SilentAttempts::default();
        attempts.record("Firefox", Some("2.0"), Some("sig-a"), 1_000);
        assert!(!attempts.already_tried("Firefox", Some("2.0"), Some("sig-fixed"), 1_000), "a newly signed fix is a new attempt");

        let a_day_later = 1_000 + SILENT_RETRY_AFTER_SECS;
        assert!(attempts.already_tried("Firefox", Some("2.0"), Some("sig-a"), a_day_later - 1));
        assert!(!attempts.already_tried("Firefox", Some("2.0"), Some("sig-a"), a_day_later), "a day on, a transient failure is tried again");

        attempts.record("Firefox", Some("2.0"), Some("sig-fixed"), a_day_later);
        assert!(attempts.already_tried("Firefox", Some("2.0"), Some("sig-fixed"), a_day_later), "the new attempt replaces the old");
        assert!(!attempts.already_tried("Firefox", Some("2.0"), Some("sig-a"), a_day_later));

        // An OS update has nothing signed, and keeps its once-per-revision rule however long ago it was.
        attempts.record("Security Update", Some("200"), None, 1_000);
        assert!(attempts.already_tried("Security Update", Some("200"), None, 1_000 + 10 * SILENT_RETRY_AFTER_SECS));
    }

    #[test]
    fn an_attempt_stamped_by_a_clock_that_was_ahead_is_tried_again() {
        let mut attempts = SilentAttempts::default();
        // Recorded while the clock read a year ahead, and read again once it has been put right.
        let ahead = 1_000 + 365 * SILENT_RETRY_AFTER_SECS;
        attempts.record("Firefox", Some("2.0"), Some("sig-a"), ahead);
        assert!(!attempts.already_tried("Firefox", Some("2.0"), Some("sig-a"), 1_000), "a stamp from the future does not hold the row back");
        assert!(attempts.already_tried("Firefox", Some("2.0"), Some("sig-a"), ahead), "the same moment is still just tried");

        // An OS update's entry never expires, whichever way the clock moved.
        attempts.record("Security Update", Some("200"), None, ahead);
        assert!(attempts.already_tried("Security Update", Some("200"), None, 1_000));
    }

    #[test]
    fn a_file_written_before_signatures_were_kept_still_loads() {
        let path = std::env::temp_dir().join(format!("kintsugi-silent-attempts-test-{}.json", std::process::id()));
        std::fs::write(&path, r#"{"attempted":[["Firefox","2.0"],["Security Update",null]]}"#).unwrap();
        let mut attempts = SilentAttempts::load(&path);

        assert!(!attempts.already_tried("Firefox", Some("2.0"), Some("sig-a"), 1_000), "an application is tried once more, now with its signature");
        assert!(attempts.already_tried("Security Update", None, None, 1_000), "an OS update is still tried once");

        attempts.record("Firefox", Some("2.0"), Some("sig-a"), 1_000);
        attempts.retain_pending([("Firefox", Some("2.0")), ("Security Update", None)]);
        attempts.save(&path);
        let reloaded = SilentAttempts::load(&path);
        let _ = std::fs::remove_file(&path);
        assert_eq!(reloaded, attempts);
        assert!(reloaded.already_tried("Firefox", Some("2.0"), Some("sig-a"), 1_000));
        assert!(reloaded.already_tried("Security Update", None, None, 1_000));
    }

    #[test]
    fn partition_sends_could_not_tell_to_the_prompt() {
        let apps = vec![row("Shut", None, None), row("Open", None, None), row("Unknown", None, None)];
        let (shut, rest) = partition(apps, |app| match app.application_name.as_str() {
            "Shut" => Some(false),
            "Open" => Some(true),
            _ => None,
        });
        assert_eq!(shut.iter().map(|app| app.application_name.as_str()).collect::<Vec<_>>(), ["Shut"]);
        assert_eq!(rest.iter().map(|app| app.application_name.as_str()).collect::<Vec<_>>(), ["Open", "Unknown"]);
    }

    /// Against this Mac's real process table: the test binary itself is running, and lists at
    /// least itself.
    #[test]
    fn the_real_process_table_lists_this_process() {
        let paths = running_executables().expect("proc_listallpids works");
        let me = std::env::current_exe().unwrap();
        assert!(paths.iter().any(|path| path == &me || path.canonicalize().ok() == me.canonicalize().ok()));
    }
}
