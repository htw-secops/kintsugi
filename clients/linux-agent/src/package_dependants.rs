//! What needs a vulnerable package (IP-1341): the installed packages that depend on it.
//!
//! A finding on WebKitGTK or mozjs91 is often "cannot be removed" rather than "not patched": GNOME needs mozjs91, so the
//! package stays until the release moves. The server names the source packages it wants explained
//! (`CreateHostResult.ExplainPackages`, read in `RegisterHostResponse`), this module asks `apt-cache rdepends --installed`
//! about their binary packages, and the answer rides the next package report as `packageDependants`
//! (`RegisterApplicationsCommand.PackageDependants`).
//!
//! Debian family only: the binary-to-source map comes from dpkg, and `apt-cache` is apt's. Everything else answers nothing,
//! which the server reads as "no information", never as "nothing depends on it". **Read-only**: nothing here installs,
//! removes or changes a package.
//!
//! Every name that reaches a command line is the server's or dpkg's, so it is validated first (`valid_package_name`)
//! and the arguments are otherwise fixed. A name cannot start with `-`, so it cannot be read as an option.

use std::collections::{BTreeMap, BTreeSet};
use std::path::Path;
use std::process::Command;
use std::time::{Duration, Instant};

use anyhow::{Context, Result};

/// How many source packages one check-in explains. Mirrors the server's `ExplainPackages` limit and its validator.
pub const MAX_EXPLAINED_PACKAGES: usize = 10;

/// How many dependants are kept per source package. Mirrors the server's validator, which refuses more.
pub const MAX_DEPENDANTS: usize = 50;

/// At most this many binary packages of one source are asked about: a source such as `linux` builds hundreds, and
/// the first few already say what depends on it.
const MAX_BINARIES_PER_SOURCE: usize = 20;

/// One `dpkg-query` or `apt-cache` call may take this long before it is killed (with its process tree). This runs
/// inline in the check-in, before the package report is posted, so a hung call must not stall it.
const CALL_TIMEOUT: Duration = Duration::from_secs(10);

/// After this long in total the agent stops asking and sends what it has. Up to 200 calls could otherwise add up.
const OVERALL_BUDGET: Duration = Duration::from_secs(60);

/// A Debian package name: lower-case letters and digits, then those plus `+`, `-` and `.`, at least two characters.
/// (Debian policy 5.6.1.) Anything else is refused before it can reach a command line.
pub fn valid_package_name(name: &str) -> bool {
    let bytes = name.as_bytes();
    bytes.len() >= 2
        && bytes.len() <= 128
        && (bytes[0].is_ascii_lowercase() || bytes[0].is_ascii_digit())
        && bytes.iter().all(|b| b.is_ascii_lowercase() || b.is_ascii_digit() || matches!(b, b'+' | b'-' | b'.'))
}

/// A multiarch name ("libfoo:amd64") without its architecture.
fn without_architecture(name: &str) -> &str {
    name.split(':').next().unwrap_or(name)
}

/// Groups `dpkg-query -W -f='${binary:Package} ${source:Package}\n'` into source name → installed binary packages.
/// A malformed row is skipped, not fatal: this is explanation, not inventory.
pub fn binaries_by_source(listing: &str) -> BTreeMap<String, BTreeSet<String>> {
    let mut map: BTreeMap<String, BTreeSet<String>> = BTreeMap::new();
    for line in listing.lines() {
        let mut fields = line.split_whitespace();
        let (Some(binary), Some(source), None) = (fields.next(), fields.next(), fields.next()) else {
            continue;
        };
        let binary = without_architecture(binary);
        let source = without_architecture(source);
        if valid_package_name(binary) && valid_package_name(source) {
            map.entry(source.to_string()).or_default().insert(binary.to_string());
        }
    }
    map
}

/// The installed packages named by `apt-cache rdepends --installed` output for `own_binaries`, excluding the package's own
/// siblings (a `-dev` or `gir1.2-` package of the same source is part of it, not something that needs it).
///
/// ```text
/// libmozjs-91-0
/// Reverse Depends:
///   gnome-shell
///  |gjs
///   libmozjs-91-dev:amd64
/// ```
pub fn parse_rdepends(output: &str, own_binaries: &BTreeSet<String>) -> BTreeSet<String> {
    let mut dependants = BTreeSet::new();
    for line in output.lines() {
        // The package's own name and the "Reverse Depends:" header start in column 0; dependants are indented.
        if !line.starts_with(' ') {
            continue;
        }
        let name = without_architecture(line.trim().trim_start_matches('|').trim());
        if valid_package_name(name) && !own_binaries.contains(name) {
            dependants.insert(name.to_string());
        }
    }
    dependants
}

/// The installed dependants of each requested source package, at most [`MAX_DEPENDANTS`] each. A source with no
/// installed binaries, or whose query failed, is left out, so the server keeps its earlier answer for it.
pub fn collect(sources: &[String]) -> BTreeMap<String, Vec<String>> {
    match try_collect(sources) {
        Ok(map) => map,
        Err(err) => {
            crate::logging::warn(&format!("could not work out what depends on the vulnerable packages: {err:#}"));
            BTreeMap::new()
        }
    }
}

fn try_collect(sources: &[String]) -> Result<BTreeMap<String, Vec<String>>> {
    let wanted: Vec<&String> = sources.iter().filter(|s| valid_package_name(s)).take(MAX_EXPLAINED_PACKAGES).collect();
    if wanted.is_empty() {
        return Ok(BTreeMap::new());
    }
    let dpkg_query = find_binary("dpkg-query").context("dpkg-query not found")?;
    let apt_cache = find_binary("apt-cache").context("apt-cache not found")?;
    let started = Instant::now();
    let listing = run(&dpkg_query, &["-W", "-f=${binary:Package} ${source:Package}\n"])?;
    let by_source = binaries_by_source(&listing);

    let mut answers = BTreeMap::new();
    for source in wanted {
        let Some(binaries) = by_source.get(source.as_str()) else { continue };
        let mut dependants = BTreeSet::new();
        for binary in binaries.iter().take(MAX_BINARIES_PER_SOURCE) {
            if started.elapsed() >= OVERALL_BUDGET {
                crate::logging::warn("stopped asking what depends on the vulnerable packages: out of time");
                return Ok(answers);
            }
            // Only real dependencies: without these apt-cache also lists packages that merely Break, Conflict with or
            // Replace this one, which do not need it.
            let output = run(
                &apt_cache,
                &[
                    "rdepends", "--installed", "--no-recommends", "--no-suggests", "--no-enhances",
                    "--no-conflicts", "--no-breaks", "--no-replaces", binary,
                ],
            );
            match output {
                Ok(text) => dependants.extend(parse_rdepends(&text, binaries)),
                Err(err) => crate::logging::warn(&format!("apt-cache rdepends {binary} failed: {err:#}")),
            }
        }
        answers.insert(source.clone(), dependants.into_iter().take(MAX_DEPENDANTS).collect());
    }
    Ok(answers)
}

fn find_binary(name: &str) -> Option<std::path::PathBuf> {
    ["/usr/bin", "/bin", "/usr/sbin", "/sbin"].into_iter().map(|dir| Path::new(dir).join(name)).find(|p| p.is_file())
}

fn run(program: &Path, args: &[&str]) -> Result<String> {
    run_with(program, args, CALL_TIMEOUT)
}

fn run_with(program: &Path, args: &[&str], timeout: Duration) -> Result<String> {
    let mut command = Command::new(program);
    command.args(args).env("LC_ALL", "C");
    let finished = crate::upgrade::run_bounded(command, Some(timeout))?;
    let status = finished.status.with_context(|| format!("{} timed out after {}ms", program.display(), timeout.as_millis()))?;
    anyhow::ensure!(status.success(), "{} exited with {status}", program.display());
    String::from_utf8(finished.stdout.bytes).context("invalid UTF-8")
}

#[cfg(test)]
mod tests {
    use super::*;

    fn set(names: &[&str]) -> BTreeSet<String> {
        names.iter().map(|s| s.to_string()).collect()
    }

    #[test]
    fn accepts_debian_package_names_and_refuses_anything_that_could_be_an_option_or_a_path() {
        for good in ["mozjs91", "libmozjs-91-0", "g++-12", "libstdc++6", "python3.10", "0ad"] {
            assert!(valid_package_name(good), "{good}");
        }
        for bad in ["", "a", "-rf", "--version", "Foo", "a b", "a;b", "../etc", "a:b", "a/b", "$(x)", "libfoo\n"] {
            assert!(!valid_package_name(bad), "{bad:?}");
        }
        assert!(!valid_package_name(&"a".repeat(129)));
    }

    #[test]
    fn groups_binary_packages_under_their_source_and_ignores_architecture_and_bad_rows() {
        let listing = "libmozjs-91-0:amd64 mozjs91\nlibmozjs-91-dev mozjs91\nbash bash\ngarbage\nthree fields here\n-evil mozjs91\n";

        let map = binaries_by_source(listing);

        assert_eq!(map["mozjs91"], set(&["libmozjs-91-0", "libmozjs-91-dev"]));
        assert_eq!(map["bash"], set(&["bash"]));
        assert_eq!(map.len(), 2);
    }

    #[test]
    fn reads_dependants_from_apt_cache_rdepends_and_leaves_out_the_packages_own_siblings() {
        let output = "libmozjs-91-0\nReverse Depends:\n  gnome-shell\n |gjs\n  libmozjs-91-dev:amd64\n  libmozjs-91-0\n  gnome-shell\n";

        let dependants = parse_rdepends(output, &set(&["libmozjs-91-0", "libmozjs-91-dev"]));

        assert_eq!(dependants, set(&["gjs", "gnome-shell"]));
    }

    #[test]
    fn an_answer_with_no_dependants_is_empty_not_an_error() {
        assert!(parse_rdepends("libfoo\nReverse Depends:\n", &set(&["libfoo"])).is_empty());
        assert!(parse_rdepends("", &set(&[])).is_empty());
    }

    #[test]
    fn refuses_to_query_for_a_name_the_server_should_never_send() {
        // Nothing valid to ask about means no command is run at all (and so none is needed to run this test).
        assert!(try_collect(&["--version".to_string(), "Bad Name".to_string()]).unwrap().is_empty());
        assert!(try_collect(&[]).unwrap().is_empty());
    }
}

#[cfg(test)]
mod bounded_tests {
    use super::*;

    #[test]
    fn a_call_that_hangs_is_killed_at_the_timeout_and_reported() {
        // `sleep` is far longer than the bound; run() must come back with an error rather than wait for it.
        let started = Instant::now();
        let result = run_with(Path::new("/bin/sleep"), &["30"], Duration::from_millis(300));

        assert!(result.is_err());
        assert!(started.elapsed() < Duration::from_secs(10));
    }
}
