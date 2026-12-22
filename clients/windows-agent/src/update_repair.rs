//! The repair ladder for a Windows update that fails because Windows' component store is damaged
//! (0x800F081F, 0x800F0831 and the other [`os_update::DAMAGED_STORE_CODES`]), **or for any other install failure Kintsugi
//! has no repair for** (IP-1210, see [`store_failure`]). `os_update::install` hands such a failure here; a failure with a
//! repair of its own (a dead service, a bad download cache), one a restart or free space clears, and a network failure keep
//! the path they had.
//!
//! The steps, in order, stopping at the first that lets the install through:
//!
//! 1. **Retry once.** A store that was busy or half-way through something else often needs nothing more.
//! 2. **`DISM /RestoreHealth`**, then install again. The repair `os_update` already made.
//! 3. **The update's standalone `.msu` from the Microsoft Update Catalog**, installed with `wusa`, then install again.
//!    The package carries the files a damaged store is missing, which is why it works where DISM cannot.
//! 4. **Give up with `NEEDS_REPAIR`**: the failure names the KB and the code, and says an in-place repair install is
//!    needed. It travels to the server as the failed Windows update, where `OperatingSystemUpdateFailure` explains it.
//!
//! **A step that was cut short is not a repair that failed** (IP-1153). One that hit its deadline or lost the network
//! (`interrupted`) stops the ladder with `REPAIR_INTERRUPTED`, and it carries on at the next install. Only the third such
//! run in a row for the same update goes on as before (`INTERRUPTED_RUNS_STOPPED`), so no PC stays on the ladder.
//!
//! **A cut-short run resumes after the rung it was cut short at** (IP-1188). The fixed budgets (second install 60 minutes,
//! DISM and wusa 45) cut off a slow PC on every run, and starting again from the second install looped it there for ever:
//! one PC's first install alone took 4h35m. The work a cut-short step started keeps going without us (DISM and wusa are
//! started to outlive the kill, and the next run's own first install is the retry a cut-short install was), so repeating the
//! rung only repeats the loop. [`Rung`] says where the next run starts, saved with the interrupted-run count: a cut-short
//! second install resumes at DISM, DISM or the install after it at the standalone package, the package step itself at the
//! package again (a downloaded package is kept and checked again, and wusa answers an installed one as success), and the
//! install after the package at the end (`NEEDS_REPAIR`). The count and the resume point belong to the KB, not the code:
//! one PC's first install failed 0x800F081F and its second 0x800F0993 in one run ([`GaveUp::same_update`]). The catalog
//! not listing an update yet is a cut-short package step too ([`NotListedYet`]): Windows Update offers a KB before the
//! catalog lists it.
//!
//! **The catalog has no API.** Its search page and download dialog are read as text (`parse_search`, `parse_download`),
//! and the formats were taken from the live pages. If Microsoft changes them step 3 fails, which is safe: the ladder
//! goes on to step 4. Nothing that comes from the catalog is trusted on its word: a file is used only if its address is
//! an https Microsoft download host, its SHA-256 matches the one the catalog gave for it, and Windows says its
//! Authenticode signature is valid and Microsoft's. `wusa` then checks the package's own signature again.
//!
//! **A PC on a metered line repairs after waiting 3 days for an unmetered one** (IP-1210). Repair work downloads from
//! Windows Update and Microsoft and can cost several GB, so [`Steps::blocked`] holds it while the connection is metered, but
//! a PC that is always on 5G never leaves that state and was held every day for ever. The first time a KB is held for it,
//! `repair-metered-since.json` records the KB and the time ([`MeteredSince`]); once [`METERED_WAIT_SECS`] have passed for the
//! same KB the repair runs on the metered line. A low battery or a full disk still blocks. The in-place repair install's own
//! media download is not covered (`repair_install`).
//!
//! The ladder itself (`run_ladder`) is pure over the [`Steps`] it is given, so every case is tested without a machine.

use std::io::{Read, Write};
use std::path::{Path, PathBuf};
use std::time::{Duration, Instant};

use anyhow::{Context, Result};
use sha2::{Digest, Sha256};

use crate::{config, logging, os_update};

/// Leads the failure of an install whose repair was not started because the host is on a low battery, a metered line or a
/// full disk. It carries no HRESULT and no `NEEDS_REPAIR`, so `repair_install::is_servicing_broken` ignores it.
pub(crate) const REPAIR_BLOCKED: &str = "REPAIR_BLOCKED";

/// What leads the failure that reaches the server when every step failed. `OperatingSystemUpdateFailure` matches on it.
pub(crate) const NEEDS_REPAIR: &str = "NEEDS_REPAIR";

/// Leads the failure of an install whose repair stopped because a step was cut short: it hit its deadline, or the network
/// went (the PC slept, shut down or went offline). No HRESULT, for the reason [`REPAIR_BLOCKED`] has none, and no
/// `NEEDS_REPAIR`. `OperatingSystemUpdateFailure` matches on it.
pub(crate) const REPAIR_INTERRUPTED: &str = "REPAIR_INTERRUPTED";

/// What the DISM repair script prints when another DISM is still running after its wait (`os_update::RESTORE_HEALTH`).
const DISM_BUSY: &str = "DISM_BUSY";

/// [`Steps::dism`] found another DISM still running after waiting for it (the disk clean-up leaves its component store clean-up
/// running on purpose). Not a repair that failed and not a step cut short: [`run_ladder`] ends the attempt without escalating
/// and without counting it, so the next install tries again (IP-1210, Roman's review).
#[derive(Debug)]
struct DismBusy;

impl std::fmt::Display for DismBusy {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.write_str("another DISM was still running")
    }
}

impl std::error::Error for DismBusy {}

/// How many runs in a row an interrupted step stops the ladder for the same update (its KB, see `GaveUp::same_update`). The next one carries on through
/// the steps as before and may end in `NEEDS_REPAIR`, so a PC that always sleeps mid-DISM still gets there. Four PCs did on
/// KB5135566 in December 2026 with no step ever finishing, which sent them toward an in-place repair install that had rolled
/// back on CrowdStrike Falcon's CSBoot.sys on every PC it ran on.
const INTERRUPTED_RUNS_STOPPED: u32 = 2;

const CATALOG: &str = "https://www.catalog.update.microsoft.com";

/// Pages are small; a package is not. The 2026-11 cumulative update for 24H2 and 25H2 x64 (KB5132061) is 4.73 GB, and this
/// deadline covers the whole transfer (`copy_capped` checks it per chunk), so it allows that at about 1 MB/s.
const PAGE_TIMEOUT: Duration = Duration::from_secs(60);
const DOWNLOAD_TIMEOUT: Duration = Duration::from_secs(90 * 60);
/// reqwest's blocking `.timeout()` covers the wait for headers and then each `read()` afresh, so it cannot bound a transfer.
/// Set to this, it ends a stalled read; the total is `DOWNLOAD_TIMEOUT`, enforced in `copy_capped`.
const DOWNLOAD_STALL: Duration = Duration::from_secs(5 * 60);
/// Space wusa needs to unpack a package, as a multiple of its size, and what must stay free beyond that.
const UNPACK_FACTOR: u64 = 2;
const FREE_HEADROOM_BYTES: u64 = 2 << 30;
const MSU_INSTALL_BUDGET: Duration = Duration::from_secs(45 * 60);
const SIGNATURE_CHECK_BUDGET: Duration = Duration::from_secs(5 * 60);

/// How long the ladder is not run again for the same update and error after it ended in `NEEDS_REPAIR`. On a host whose
/// store never recovers, the extra installs, DISM and up to 2 x 8 GB of downloads would otherwise repeat every cycle.
/// A different KB (a newer update may install fine) or a different code starts the ladder afresh.
const GIVE_UP_FOR_SECS: u64 = 3 * 24 * 60 * 60;

/// A 24H2 cumulative update lists two files (a checkpoint and the update); a catalog answer with more is refused.
const MAX_CATALOG_FILES: usize = 2;
/// Nothing the catalog hands out is this big. The copy stops here and the response's own `Content-Length` is refused
/// above it, so a hostile or broken server cannot fill the system disk as SYSTEM before the hash is looked at. It was 4 GiB
/// until a live catalog answer for KB5132061 (x64) listed a 4,730,812,571-byte package; a test keeps it above that.
const MAX_PACKAGE_BYTES: u64 = 8 << 30;
/// The catalog's search and download pages are a few hundred KB at most.
const MAX_PAGE_BYTES: u64 = 4 << 20;

/// The longest step 3 can take: two PowerShell checks (`blocked`, `package_install_running`) and two page requests, then for
/// each file a download (its deadline plus one stalled read), a signature check and a `wusa` install. `os_update::PROMPTED_INSTALL_WORST_CASE` adds it to the rest of the ladder, so the tray and the
/// self-update restart helper wait for it.
pub(crate) const MSU_STEP_WORST_CASE: Duration = Duration::from_secs(
    4 * PAGE_TIMEOUT.as_secs()
        + MAX_CATALOG_FILES as u64 * (DOWNLOAD_TIMEOUT.as_secs() + DOWNLOAD_STALL.as_secs() + SIGNATURE_CHECK_BUDGET.as_secs() + MSU_INSTALL_BUDGET.as_secs()),
);

/// What a failed install says about a damaged component store.
#[derive(Debug, Clone, PartialEq, Eq)]
pub(crate) struct StoreFailure {
    /// The code as Windows prints it, "0x800F081F".
    pub hresult: String,
    /// The update that failed with it, "KB5132061", when the text names one.
    pub kb: Option<String>,
    /// That update's title as Windows Update printed it. Only the KB is read from it: the catalog words titles differently.
    pub title: Option<String>,
}

/// The first update in `failure` the repair ladder is for, or `None` when there is none (the ladder is not used).
/// `failure` is the install script's output (`install result code 4, 0x800F081F: <title>`) inside the error text.
///
/// Two passes. **First**, a line naming a damaged-store code ([`os_update::DAMAGED_STORE_CODES`]) wins, as it always did.
/// **Second** (IP-1210), the first *install* line (`install result code 4` or `5`, then `, 0x<8 hex>`) whose code is not in
/// [`NOT_FOR_THE_LADDER`] and is not a network code. Why: the ladder's first rung is a second install, so a one-off failure
/// clears there, and a code nobody has listed yet then gets DISM, the standalone package (wusa, not the Windows Update
/// client) and finally the in-place repair install, where it used to get nothing and never change: one PC failed a cumulative
/// update three times with 0x80070005 (access denied) and nothing ever happened. `download result code` lines and a search
/// exception never match, because only install lines are read.
pub(crate) fn store_failure(failure: &str) -> Option<StoreFailure> {
    failure_with(failure, &os_update::DAMAGED_STORE_CODES).or_else(|| any_install_failure(failure))
}

/// The install codes the second pass of [`store_failure`] leaves alone, lower case, each because the ladder cannot help or
/// something else already deals with it. `os_update::SERVICE_DIED_CODES` and `DOWNLOAD_CACHE_CODES` are left out too (see
/// [`for_the_ladder`]): they keep their own repair in `os_update::repair_for`.
const NOT_FOR_THE_LADDER: [&str; 11] = [
    // Succeeded: no failure at all.
    "0x00000000",
    // Not processed because another update in the batch failed: the one that failed is the one to repair.
    "0x80240035",
    // Shutting down: IP-1153 closes these.
    "0x8024001e",
    "0x8007045b",
    // ERROR_FAIL_REBOOT_REQUIRED: a restart clears it and DISM does not.
    "0x80070bc9",
    // WU_E_UH_POSTREBOOTSTILLPENDING: the update's post-reboot operation is still in progress, so it is waiting, not broken.
    "0x80242014",
    // WU_E_NOT_APPLICABLE: no applicable updates, so there is nothing to repair. (0x80242016, WU_E_UH_POSTREBOOTUNEXPECTEDSTATE,
    // is not here: it is the state after a post-reboot operation *finished* being unexpected, a real failure.)
    "0x80240017",
    // Cancelled, or another install is running: nothing is wrong with the PC.
    "0x8024000b",
    "0x80240016",
    // Disk full: `disk_cleanup`'s job, and the package step blocks on space itself.
    "0x80070070",
    "0x80070027",
];

/// Codes starting with these are Windows Update's network and server errors (WU_E_PT_*, WININET and WINHTTP): a repair of the
/// PC changes nothing.
const NETWORK_CODE_PREFIXES: [&str; 3] = ["0x80244", "0x80072e", "0x80072f"];
/// Network errors that do not start with one of those.
const NETWORK_CODES: [&str; 3] = ["0x80240438", "0x80240439", "0x80240440"];

/// Whether an install failure with `code` (lower case, `0x` and eight hex digits) is for the ladder in the second pass of
/// [`store_failure`].
fn for_the_ladder(code: &str) -> bool {
    !NOT_FOR_THE_LADDER.contains(&code)
        && !os_update::SERVICE_DIED_CODES.contains(&code)
        && !os_update::DOWNLOAD_CACHE_CODES.contains(&code)
        // Handled by `install_package_instead`, which asks for this code after the ladder has said no.
        && code != NO_USER_DOWNLOAD_CODE
        && !NETWORK_CODE_PREFIXES.iter().any(|prefix| code.starts_with(prefix))
        && !NETWORK_CODES.contains(&code)
}

/// The second pass of [`store_failure`]: the first install line whose code is [`for_the_ladder`].
fn any_install_failure(failure: &str) -> Option<StoreFailure> {
    for line in failure.lines() {
        let lower = line.to_ascii_lowercase();
        for marker in ["install result code 4, 0x", "install result code 5, 0x"] {
            let Some(found) = lower.find(marker) else { continue };
            let at = found + marker.len() - 2;
            if !lower.get(at + 2..at + 10).is_some_and(|hex| hex.bytes().all(|b| b.is_ascii_hexdigit())) {
                continue;
            }
            let code = &lower[at..at + 10];
            if !for_the_ladder(code) {
                continue;
            }
            return Some(store_failure_from(failure, line, &lower, at, code));
        }
    }
    None
}

/// The first update in `failure` whose download Windows Update refused because nobody was signed in
/// ([`NO_USER_DOWNLOAD_CODE`]), or `None`. Read the same way as [`store_failure`].
pub(crate) fn no_user_download(failure: &str) -> Option<StoreFailure> {
    failure_with(failure, &[NO_USER_DOWNLOAD_CODE])
}

/// 0x80246016, which the Windows SDK's wuerror.h names WU_E_DM_UNAUTHORIZED_NO_USER: Windows Update's download manager
/// refused the download because no user was signed in. Lower case, as the failure text is matched. See
/// [`install_package_instead`].
pub(crate) const NO_USER_DOWNLOAD_CODE: &str = "0x80246016";

/// The first update in `failure` that failed with one of `codes` (lower case).
fn failure_with(failure: &str, codes: &[&str]) -> Option<StoreFailure> {
    for line in failure.lines() {
        let lower = line.to_ascii_lowercase();
        let Some((code, at)) = codes.iter().find_map(|code| lower.find(code).map(|at| (*code, at))) else {
            continue;
        };
        return Some(store_failure_from(failure, line, &lower, at, code));
    }
    None
}

/// The failure at `at` in `line` (`lower` is its lower-case form), with the title after the code and its KB, or any KB in
/// the whole text when the title has none.
fn store_failure_from(failure: &str, line: &str, lower: &str, at: usize, code: &str) -> StoreFailure {
    let title = lower
        .contains("result code")
        .then(|| line[at + code.len()..].trim_start_matches(':').trim())
        .filter(|title| !title.is_empty())
        .map(str::to_string);
    let kb = title.as_deref().and_then(kb_in).or_else(|| kb_in(failure));
    StoreFailure { hresult: format!("0x{}", code[2..].to_ascii_uppercase()), kb, title }
}

/// The first "KB" followed by six to eight digits, upper case.
fn kb_in(text: &str) -> Option<String> {
    let bytes = text.as_bytes();
    (0..bytes.len().saturating_sub(2)).find_map(|start| {
        if !bytes[start..].starts_with(b"KB") && !bytes[start..].starts_with(b"kb") {
            return None;
        }
        let digits = bytes[start + 2..].iter().take_while(|b| b.is_ascii_digit()).count();
        ((6..=8).contains(&digits)).then(|| format!("KB{}", &text[start + 2..start + 2 + digits]))
    })
}

/// Each row of the catalog's search page: the update's id and its title.
/// A row looks like `<a id='GUID_link' ... onclick='goToDetails("GUID");' ...>\n  Title\n</a>`.
pub(crate) fn parse_search(html: &str) -> Vec<(String, String)> {
    html.split("onclick='goToDetails(\"")
        .skip(1)
        .filter_map(|chunk| {
            let (id, rest) = chunk.split_once('"')?;
            let title = rest.split_once('>')?.1.split_once("</a>")?.0;
            (os_update::is_update_id(id)).then(|| (id.to_string(), title.split_whitespace().collect::<Vec<_>>().join(" ")))
        })
        .collect()
}

/// What the catalog's rows are matched against: this PC's own Windows build and architecture.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) struct Target {
    pub build: u32,
    /// How the catalog spells the architecture in a title: "x64-based", "arm64-based" or "x86-based".
    pub arch: &'static str,
}

impl Target {
    /// This PC. An error when the build cannot be read (better to give up than to pick a package for the wrong Windows) and
    /// on Windows Server, whose build numbers are shared with a client release and whose package is a different product.
    fn this_pc() -> Result<Target> {
        use winreg::enums::{HKEY_LOCAL_MACHINE, KEY_READ, KEY_WOW64_64KEY};
        let key = winreg::RegKey::predef(HKEY_LOCAL_MACHINE)
            .open_subkey_with_flags(r"SOFTWARE\Microsoft\Windows NT\CurrentVersion", KEY_READ | KEY_WOW64_64KEY)
            .context("could not read this PC's Windows build")?;
        // On a server the same build number belongs to another product (Server 2025 is build 26100, the same as Windows 11
        // 24H2), and `pick_update` would take the client package. `system_info::is_server` replaced this step's own
        // `InstallationType` reading (IP-1128).
        if crate::system_info::is_server() {
            anyhow::bail!("this is Windows Server, and the catalog step only knows the client editions");
        }
        let build: String = key.get_value("CurrentBuildNumber").context("could not read this PC's Windows build")?;
        let arch = if cfg!(target_arch = "aarch64") {
            "arm64-based"
        } else if cfg!(target_arch = "x86") {
            "x86-based"
        } else {
            "x64-based"
        };
        Ok(Target { build: build.trim().parse().context("could not read this PC's Windows build")?, arch })
    }
}

/// The feature release a Windows build is, as the catalog writes it in a title ("24H2", lower case here). Builds that
/// share a servicing branch (26100 and 26200 get the same cumulative update, listed once for each) are told apart by it.
fn feature_release(build: u32) -> Option<&'static str> {
    match build {
        26300 => Some("26h2"),
        26200 => Some("25h2"),
        26100 => Some("24h2"),
        22631 => Some("23h2"),
        22621 => Some("22h2"),
        19045 => Some("22h2"),
        _ => None,
    }
}

/// The one update that is this failure's, by KB, product and architecture, and by Windows release when the KB is listed
/// for more than one. Not by the failed update's title: Windows Update names an update "2026-11 Security Update (KB5132061)
/// (26200.9974)" where the catalog says "2026-11 Cumulative Update for Windows 11, version 25H2 for x64-based Systems
/// (KB5132061) (26200.9974)", so the two never agree. Checked against live catalog pages (see the tests): a KB is listed
/// once per product and architecture, so "KB5044284" gives a server row, an arm64 row and a Windows 11 x64 row, and a 25H2-era KB
/// gives a row for 24H2 and another for 25H2 as well. More than one match left, or none, is `None`: better to give up
/// than to install somebody else's update.
pub(crate) fn pick_update<'a>(rows: &'a [(String, String)], kb: &str, target: Target) -> Option<&'a str> {
    match matching_updates(rows, kb, target).as_slice() {
        [id] => Some(*id),
        _ => None,
    }
}

/// Every row [`pick_update`] would consider this failure's, after the release narrowing: none means the catalog does not list
/// the update for this PC (yet), more than one that it is not clear which is meant.
pub(crate) fn matching_updates<'a>(rows: &'a [(String, String)], kb: &str, target: Target) -> Vec<&'a str> {
    // Lower case, commas gone ("Windows 11, version 25H2" and "Windows 11 Version 24H2" are one phrase), one space.
    let normal = |text: &str| text.replace(',', " ").split_whitespace().collect::<Vec<_>>().join(" ").to_ascii_lowercase();
    let product = if target.build >= 22000 { "windows 11" } else { "windows 10" };
    let kb = kb.to_ascii_lowercase();
    let mut matching: Vec<&(String, String)> = rows
        .iter()
        .filter(|(_, row)| {
            let row = normal(row);
            row.contains(&kb) && row.contains(product) && row.contains(target.arch) && !row.contains("server")
        })
        .collect();
    if matching.len() > 1 {
        let release = feature_release(target.build);
        let build_marker = format!("({}.", target.build);
        matching.retain(|(_, row)| {
            let row = normal(row);
            release.is_some_and(|release| row.contains(&format!("version {release}"))) || row.contains(&build_marker)
        });
    }
    matching.into_iter().map(|(id, _)| id.as_str()).collect()
}

/// One file of the catalog's download dialog.
#[derive(Debug, Clone, PartialEq, Eq)]
pub(crate) struct CatalogFile {
    pub url: String,
    /// Base64, as the catalog gives it.
    pub sha256: String,
}

/// The files the download dialog offers, in its order (a checkpoint update comes before the update that needs it).
/// A file with no SHA-256, or an address that is not [`trusted_url`], makes the whole answer unusable: `None`.
pub(crate) fn parse_download(html: &str) -> Option<Vec<CatalogFile>> {
    let value = |key: &str| html.lines().find_map(|line| line.trim().strip_prefix(key)?.trim_start_matches([' ', '=']).trim().strip_prefix('\'')?.split_once('\'').map(|(v, _)| v.to_string()));
    let mut files = Vec::new();
    for index in 0.. {
        let Some(url) = value(&format!("downloadInformation[0].files[{index}].url")) else { break };
        let sha256 = value(&format!("downloadInformation[0].files[{index}].sha256"))?;
        if index >= MAX_CATALOG_FILES || !trusted_url(&url) || sha256.is_empty() {
            return None;
        }
        files.push(CatalogFile { url, sha256 });
    }
    (!files.is_empty()).then_some(files)
}

/// An https `.msu` on a Microsoft download host, with nothing in it that could be read as anything else (no port, no
/// credentials, no query).
pub(crate) fn trusted_url(url: &str) -> bool {
    let Some(rest) = url.strip_prefix("https://") else { return false };
    let Some((host, path)) = rest.split_once('/') else { return false };
    let host_ok = !host.is_empty()
        && host.bytes().all(|b| b.is_ascii_lowercase() || b.is_ascii_digit() || b == b'.' || b == b'-')
        && (host.ends_with(".delivery.mp.microsoft.com") || host.ends_with(".windowsupdate.com"));
    host_ok && path.ends_with(".msu") && path.bytes().all(|b| b.is_ascii_alphanumeric() || matches!(b, b'/' | b'.' | b'_' | b'-'))
}

/// The body of the download dialog's request. Only a validated id goes into it.
fn download_request_body(update_id: &str) -> String {
    let json = format!(r#"[{{"size":0,"languages":"","uidInfo":"{update_id}","updateID":"{update_id}"}}]"#);
    let encoded: String = json.bytes().map(|b| if b.is_ascii_alphanumeric() || matches!(b, b'-' | b'_' | b'.') { (b as char).to_string() } else { format!("%{b:02X}") }).collect();
    format!("updateIDs={encoded}")
}

/// A rung of the ladder, in order: where a run starts. A record from an older agent has none and means the top.
#[derive(Debug, Clone, Copy, Default, PartialEq, Eq, PartialOrd, Ord, serde::Serialize, serde::Deserialize)]
#[serde(rename_all = "lowercase")]
pub(crate) enum Rung {
    #[default]
    SecondInstall,
    Dism,
    Package,
    Done,
}

impl Rung {
    /// The rung in the words that finish "It carries on from ...".
    fn words(self) -> &'static str {
        match self {
            Rung::SecondInstall => "the second install",
            Rung::Dism => "DISM",
            Rung::Package => "the update's standalone package",
            Rung::Done => "the end of the repair steps",
        }
    }
}

/// What the ladder does at each step. Real ([`RealSteps`]) or scripted by a test.
pub(crate) trait Steps {
    /// One install of the pending updates, as `os_update` makes it.
    fn install(&mut self) -> Result<os_update::InstallOutcome>;
    /// `DISM /Online /Cleanup-Image /RestoreHealth`.
    fn dism(&mut self) -> Result<()>;
    /// Downloads, checks and installs the update's standalone package. True when Windows wants a restart to finish it.
    fn msu(&mut self, failure: &StoreFailure) -> Result<bool>;
    /// When the ladder last ended in `NEEDS_REPAIR` for this same update and code, if that was less than
    /// [`GIVE_UP_FOR_SECS`] ago, in words ("2 hours ago").
    fn recently_gave_up(&mut self, failure: &StoreFailure) -> Option<String>;
    /// Why repair work (a second install, DISM, a download of up to 8 GiB) must wait on this host right now: a low battery,
    /// a metered connection or too little free disk. `None` when nothing stands in the way, or it could not be read.
    ///
    /// `failure` is the update being repaired: a metered line stops blocking once it has held that update for
    /// [`METERED_WAIT_SECS`] (IP-1210).
    fn blocked(&mut self, failure: &StoreFailure) -> Option<String>;
    /// The ladder ended in `NEEDS_REPAIR` for this update and code: remember it.
    fn gave_up(&mut self, failure: &StoreFailure);
    /// An install went through: forget any earlier give-up.
    fn recovered(&mut self);
    /// How many runs in a row were stopped by an interrupted step for this same update ([`GaveUp::same_update`]), and the
    /// rung the next run starts from.
    fn interruptions(&mut self, failure: &StoreFailure) -> (u32, Rung);
    /// A step was interrupted and stopped this run, the `count`th in a row for this update: remember it, and that the
    /// next run starts from `resume`.
    fn interrupted(&mut self, failure: &StoreFailure, count: u32, resume: Rung);
}

/// Runs the ladder for `first`, the failure of the install that started it. `Ok` carries what fixed it, `Err` is the
/// `NEEDS_REPAIR` failure with the original one inside it.
pub(crate) fn run_ladder(first: anyhow::Error, store: &StoreFailure, steps: &mut dyn Steps) -> Result<(os_update::InstallOutcome, &'static str)> {
    // Held for every rung: a step cut short by the PC sleeping is the failure IP-1153 saw. Released on every way out, the
    // error returns included. See `keep_awake`, which also stands down on battery, as `steps.blocked` does for a low one.
    let _awake = crate::keep_awake::KeepAwake::acquire();
    let mut tried: Vec<String> = Vec::new();
    let label = store.kb.as_deref().map_or_else(|| store.hresult.clone(), |kb| format!("{kb}, {}", store.hresult));

    if let Some(when) = steps.recently_gave_up(store) {
        let message = format!(
            "{NEEDS_REPAIR}: {label} still fails. The repair steps were not run again: they ended the same way {when}, and run again only after {} days or for another update. This host needs an in-place repair install of Windows",
            GIVE_UP_FOR_SECS / 86_400
        );
        logging::warn(&message);
        return Err(first.context(message));
    }

    // Not NEEDS_REPAIR and not remembered: that would send a laptop on battery to an in-place repair install, and keep it
    // off the repair steps for three days over something an hour on the charger fixes.
    if let Some(why) = steps.blocked(store) {
        // A new error, not `first.context(..)`: `first` carries the HRESULT, and `repair_install::is_servicing_broken` matches
        // it, so two blocked boots would make a laptop on low battery want an in-place repair install.
        let what = store.kb.as_deref().unwrap_or("the update");
        let message = format!(
            "{REPAIR_BLOCKED}: the component store repair of {what} was not started: {why}. The install had failed with a damaged component store. It is tried again at the next install"
        );
        logging::warn(&format!("{message} ({})", short(&first)));
        return Err(anyhow::anyhow!(message));
    }

    // The third interrupted run in a row carries on as before: every `stops(..)` arm below is skipped. The rungs before
    // `resume` were cut short or passed by an earlier run (IP-1188) and are not repeated; this one carries on from there.
    let (earlier, resume) = steps.interruptions(store);
    let stops = |err: &anyhow::Error| earlier < INTERRUPTED_RUNS_STOPPED && interrupted(err);

    // At `Done` the earlier rungs say nothing of their own: the end's own note below says what was cut short.
    if resume > Rung::SecondInstall {
        if resume < Rung::Done {
            tried.push("the second install was not repeated: an earlier run got past it, and this run's first install took its place".to_string());
        }
    } else {
        logging::warn(&format!("the Windows update install failed with a damaged component store ({label}); trying a second install"));
        match steps.install() {
            Ok(outcome) => {
                steps.recovered();
                return Ok((outcome, "a second install"));
            }
            Err(err) if stops(&err) => return Err(stop_interrupted(store, steps, earlier + 1, Rung::Dism, "the second install", &err, false, &tried)),
            Err(err) => tried.push(format!("a second install failed ({})", short(&err))),
        }
    }

    if resume > Rung::Dism {
        if resume < Rung::Done {
            tried.push("DISM was not run again: an earlier run got past it, and a DISM that was cut short carries on by itself".to_string());
        }
    } else {
        logging::warn("still failing; repairing the component store with DISM and installing again");
        match steps.dism() {
            Ok(()) => match steps.install() {
                Ok(outcome) => {
                    steps.recovered();
                    return Ok((outcome, "DISM /RestoreHealth"));
                }
                Err(err) if stops(&err) => return Err(stop_interrupted(store, steps, earlier + 1, Rung::Package, "the install after DISM", &err, false, &tried)),
                Err(err) => tried.push(format!("DISM ran and the install still failed ({})", short(&err))),
            },
            // A busy DISM says nothing about the store: no package, no repair install, nothing remembered. Like `REPAIR_BLOCKED`
            // it carries no HRESULT, so two such boots cannot make `repair_install` want a repair install.
            Err(err) if err.chain().any(|cause| cause.is::<DismBusy>()) => {
                let what = store.kb.as_deref().unwrap_or("the update");
                let message = format!(
                    "{REPAIR_BLOCKED}: the component store repair of {what} was not finished: another DISM (the disk clean-up's component store clean-up, say) was still running. It is tried again at the next install"
                );
                logging::warn(&format!("{message} (after {})", if tried.is_empty() { "nothing else".to_string() } else { tried.join(", then ") }));
                return Err(anyhow::anyhow!(message));
            }
            Err(err) if stops(&err) => return Err(stop_interrupted(store, steps, earlier + 1, Rung::Package, "DISM", &err, false, &tried)),
            Err(err) => tried.push(format!("DISM did not finish ({})", short(&err))),
        }
    }

    if resume == Rung::Done {
        // With no KB the end comes from a cut-short DISM or the install after it (`stop_interrupted`): there is no package.
        if store.kb.is_some() {
            tried.push("the install after the standalone package was cut short last run, and this run's first install took its place".to_string());
        } else {
            tried.push("DISM, or the install after it, was cut short last run, and this run's first install took its place".to_string());
            tried.push("no KB number in the failure, so no standalone package to look for".to_string());
        }
    } else if store.kb.is_some() {
        logging::warn("still failing; trying the update's standalone package from the Microsoft Update Catalog");
        match steps.msu(store) {
            Ok(msu_wants_restart) => match steps.install() {
                Ok(mut outcome) => {
                    outcome.reboot_required |= msu_wants_restart;
                    steps.recovered();
                    return Ok((outcome, "the standalone package from the Microsoft Update Catalog"));
                }
                Err(err) if stops(&err) => {
                    return Err(stop_interrupted(store, steps, earlier + 1, Rung::Done, "the install after the standalone package", &err, msu_wants_restart, &tried))
                }
                // wusa may have installed it and asked for a restart (3010): that must still reach the caller, which
                // looks for this marker in a failure (`os_update::failure_needs_restart`), or the restart is lost.
                Err(err) if msu_wants_restart => tried.push(format!(
                    "the standalone package installed ({}) and the install still failed ({})",
                    os_update::REBOOT_REQUIRED_MARKER,
                    short(&err)
                )),
                Err(err) => tried.push(format!("the standalone package installed and the install still failed ({})", short(&err))),
            },
            // Too little room for the download is the host's state, not a repair that failed: like the battery, metered and
            // disk check at the top, it is not NEEDS_REPAIR (no three-day give-up, no in-place repair install) and the text
            // has no HRESULT. The second install and DISM already ran and are in the log; it is tried again next install.
            Err(err) if err.chain().any(|cause| cause.is::<NotEnoughSpace>()) => {
                let what = store.kb.as_deref().unwrap_or("the update");
                let message = format!(
                    "{REPAIR_BLOCKED}: the standalone package of {what} was not downloaded: {}. The install had failed with a damaged component store. It is tried again at the next install",
                    err.root_cause()
                );
                logging::warn(&format!("{message} (after {})", tried.join(", then ")));
                return Err(anyhow::anyhow!(message));
            }
            Err(err) if stops(&err) => return Err(stop_interrupted(store, steps, earlier + 1, Rung::Package, "the standalone package", &err, false, &tried)),
            Err(err) => tried.push(format!("the standalone package failed ({})", short(&err))),
        }
    } else {
        tried.push("no KB number in the failure, so no standalone package to look for".to_string());
    }

    let message = format!(
        "{NEEDS_REPAIR}: {label} still fails after {}. This host needs an in-place repair install of Windows",
        tried.join(", then ")
    );
    logging::error(&message);
    steps.gave_up(store);
    Err(first.context(message))
}

/// What leads the failure when the standalone package was tried for a download Windows Update refused and did not work.
/// `OperatingSystemUpdateFailure` matches on it.
pub(crate) const PACKAGE_INSTEAD_FAILED: &str = "the update's standalone package from the Microsoft Update Catalog was tried instead";

/// For a download Windows Update refused because nobody was signed in ([`NO_USER_DOWNLOAD_CODE`], IP-1182): the update's
/// standalone package from the Microsoft Update Catalog instead, then one more install for anything else in the batch.
///
/// **Why the package.** The refusal is the download manager's: Windows Update would not fetch the content in a session with
/// no user. The package step ([`Steps::msu`]) never goes through it: it downloads over HTTPS from the catalog itself,
/// checks the hash and Microsoft's signature, and installs with `wusa` as SYSTEM, which needs nobody signed in. It is the
/// ladder's own third step, unchanged; none of the ladder's other steps run here (the store is not damaged, so a second
/// install, DISM or a repair install would fix nothing), and nothing is remembered: no give-up, no `NEEDS_REPAIR`.
///
/// `Err` is the first failure, with what was tried in front of it, so the server still sees the code. Waiting for a battery,
/// a metered line or disk space, or a failure with no KB in it, leaves the first failure as it was: the next install tries again.
pub(crate) fn install_package_instead(
    first: anyhow::Error,
    refused: &StoreFailure,
    steps: &mut dyn Steps,
) -> Result<(os_update::InstallOutcome, &'static str)> {
    let Some(kb) = refused.kb.as_deref() else {
        return Err(first);
    };
    if let Some(why) = steps.blocked(refused) {
        logging::warn(&format!("Windows Update refused to download {kb} with nobody signed in; its standalone package waits: {why}"));
        return Err(first);
    }
    logging::warn(&format!(
        "Windows Update refused to download {kb} with nobody signed in ({}); installing its standalone package from the Microsoft Update Catalog instead",
        refused.hresult
    ));
    let wants_restart = match steps.msu(refused) {
        Ok(wants_restart) => wants_restart,
        Err(err) => return Err(first.context(format!("{PACKAGE_INSTEAD_FAILED} and failed ({})", short(&err)))),
    };
    match steps.install() {
        Ok(mut outcome) => {
            outcome.reboot_required |= wants_restart;
            Ok((outcome, "the standalone package from the Microsoft Update Catalog"))
        }
        // wusa's restart must survive a failure of the rest of the batch (`os_update::failure_needs_restart`).
        Err(err) if wants_restart => Err(err.context(format!(
            "{PACKAGE_INSTEAD_FAILED} and installed {kb} ({}), and the install after it still failed",
            os_update::REBOOT_REQUIRED_MARKER
        ))),
        Err(err) => Err(err.context(format!("{PACKAGE_INSTEAD_FAILED} and installed {kb}, and the install after it still failed"))),
    }
}

/// Ends this run of the ladder because `step` was cut short: no further step (the killed one's DISM, wusa or Windows Update
/// work may still be running, as they are started to outlive the kill), no `NEEDS_REPAIR` and no give-up. A new error, not
/// `first.context(..)`, and `tried` goes to the log only: both carry HRESULTs, which `repair_install::is_servicing_broken`
/// matches, so two interrupted boots would make the PC want an in-place repair install. `restart` keeps a restart wusa
/// asked for (`os_update::failure_needs_restart`). `resume` is the rung the next run starts from (see [`Rung`]); with no KB
/// there is no package to look for, so a resume at the package is the end.
#[allow(clippy::too_many_arguments)]
fn stop_interrupted(store: &StoreFailure, steps: &mut dyn Steps, count: u32, resume: Rung, step: &str, err: &anyhow::Error, restart: bool, tried: &[String]) -> anyhow::Error {
    let resume = if resume == Rung::Package && store.kb.is_none() { Rung::Done } else { resume };
    let what = store.kb.as_deref().unwrap_or("the update");
    let restart = if restart { format!(" ({})", os_update::REBOOT_REQUIRED_MARKER) } else { String::new() };
    let message = format!(
        "{REPAIR_INTERRUPTED}: the component store repair of {what} was interrupted: {step} did not finish ({}){restart}. The PC may have slept, shut down or lost its network, and what it started may still be running. It carries on from {} at the next install",
        short(err),
        resume.words()
    );
    let before = if tried.is_empty() { String::new() } else { format!(", after {}", tried.join(", then ")) };
    logging::warn(&format!("{message} (interrupted run {count} in a row for {}{before})", store.hresult));
    steps.interrupted(store, count, resume);
    anyhow::anyhow!(message)
}

/// Whether a step was cut short rather than failing: it hit its deadline (`os_update::run_within`'s `TimedOut`, a stalled
/// read, the download's total deadline [`TookTooLong`]) or the network went (a connect or DNS error, a reset connection).
/// That says nothing about the component store: the PC slept, shut down or went offline part-way.
fn interrupted(err: &anyhow::Error) -> bool {
    err.chain().any(cut_short)
}

fn cut_short(cause: &(dyn std::error::Error + 'static)) -> bool {
    use std::io::ErrorKind;
    if cause.is::<TookTooLong>() || cause.is::<NotListedYet>() {
        return true;
    }
    if let Some(web) = cause.downcast_ref::<reqwest::Error>() {
        return web.is_connect() || web.is_timeout();
    }
    if let Some(io) = cause.downcast_ref::<std::io::Error>() {
        // reqwest's blocking read hands its own error back inside an io::Error, whose `source` skips it.
        return matches!(io.kind(), ErrorKind::TimedOut | ErrorKind::ConnectionReset | ErrorKind::ConnectionAborted)
            || io.get_ref().is_some_and(|inner| cut_short(inner));
    }
    false
}

/// The first line of an error, cut short: it goes into one sentence.
fn short(err: &anyhow::Error) -> String {
    let text = format!("{err:#}");
    let line = text.lines().next().unwrap_or_default();
    line.chars().take(160).collect()
}

/// The steps on a real host. Runs as SYSTEM in the service, like everything in `os_update`.
pub(crate) struct RealSteps;

impl Steps for RealSteps {
    fn install(&mut self) -> Result<os_update::InstallOutcome> {
        os_update::install_pending()
    }

    fn dism(&mut self) -> Result<()> {
        // `RESTORE_HEALTH` waits for the disk clean-up's DISM and says `DISM_BUSY` when it is still going (IP-1210 review).
        os_update::run_repair(&os_update::RESTORE_HEALTH).map_err(|err| if format!("{err:#}").contains(DISM_BUSY) { anyhow::Error::new(DismBusy) } else { err })
    }

    fn msu(&mut self, failure: &StoreFailure) -> Result<bool> {
        let kb = failure.kb.as_deref().context("no KB number")?;
        let target = Target::this_pc()?;
        let dir = config::update_repair_dir();
        std::fs::create_dir_all(&dir).context("could not create the folder for the package")?;
        // A package an earlier attempt left is kept for the next one, which hashes it again (`cached_or_fetched`), unless
        // it is more than a week old.
        if let Ok(entries) = std::fs::read_dir(&dir) {
            let now = std::time::SystemTime::now();
            for entry in entries.flatten() {
                if entry.metadata().and_then(|meta| meta.modified()).is_ok_and(|modified| package_expired(modified, now)) {
                    let _ = std::fs::remove_file(entry.path());
                }
            }
        }
        let result = fetch_check_and_install(kb, target, &dir);
        let short_of_space = result.as_ref().is_err_and(|err| err.chain().any(|cause| cause.is::<NotEnoughSpace>()));
        // Kept only when wusa did not take it, for the next attempt; installed, or short of room, it goes.
        if result.is_ok() || short_of_space {
            let _ = std::fs::remove_dir_all(&dir);
        }
        if short_of_space {
            let needed = result.as_ref().err().and_then(|err| err.chain().find_map(|cause| cause.downcast_ref::<NotEnoughSpace>())).map(NotEnoughSpace::needed);
            mark_short_of_space(needed);
        }
        result
    }

    fn recently_gave_up(&mut self, failure: &StoreFailure) -> Option<String> {
        GaveUp::load().filter(|saved| saved.matches(failure)).and_then(|saved| saved.ago(now_epoch()))
    }

    fn blocked(&mut self, failure: &StoreFailure) -> Option<String> {
        let reason = repair_blocked_reason()?;
        if reason == crate::update_download::Blocked::Metered {
            let saved = MeteredSince::load();
            let now = now_epoch();
            return match metered_wait(saved.as_ref(), failure.kb.as_deref(), now) {
                MeteredWait::Run => {
                    logging::info("the connection has been metered for 3 days; the repair runs on it");
                    None
                }
                MeteredWait::Hold { since, record } => {
                    if let Some(record) = record {
                        record.save();
                    }
                    Some(metered_words(since))
                }
            };
        }
        on_block(reason, || {
            // The 10 GB check: no figure of its own, so `disk_cleanup` aims for the policy's threshold.
            mark_short_of_space(None);
            discard_packages();
        });
        Some(blocked_words(reason).to_string())
    }

    fn gave_up(&mut self, failure: &StoreFailure) {
        GaveUp { kb: failure.kb.clone(), hresult: failure.hresult.clone(), at: Some(now_epoch()), interrupted: 0, resume: Rung::SecondInstall }.save();
    }

    fn recovered(&mut self) {
        clear_gave_up();
    }

    fn interruptions(&mut self, failure: &StoreFailure) -> (u32, Rung) {
        GaveUp::load().filter(|saved| saved.same_update(failure)).map_or((0, Rung::SecondInstall), |saved| (saved.interrupted, saved.resume))
    }

    fn interrupted(&mut self, failure: &StoreFailure, count: u32, resume: Rung) {
        GaveUp { kb: failure.kb.clone(), hresult: failure.hresult.clone(), at: None, interrupted: count, resume }.save();
    }
}

/// What the ladder remembers between check-ins, in `update-repair.json` beside the other state files, written by the
/// service only: which update and which code it is about, when it ended in `NEEDS_REPAIR` for them (epoch seconds), and
/// how many runs in a row an interrupted step stopped. One record: another update or code replaces it, and an install that
/// goes through deletes it. A file from an older agent has a number in `at` and no count, and reads as a give-up.
#[derive(Debug, Clone, PartialEq, Eq, serde::Serialize, serde::Deserialize)]
struct GaveUp {
    kb: Option<String>,
    hresult: String,
    /// `None` while the ladder has only been interrupted on it.
    at: Option<u64>,
    #[serde(default)]
    interrupted: u32,
    /// Where the next run starts after interrupted ones. A file an older agent wrote has none: from the top.
    #[serde(default)]
    resume: Rung,
}

impl GaveUp {
    /// The same update for the interruption count and the resume point: the same KB when both name one, whatever the code
    /// (one PC's first install failed 0x800F081F and its second 0x800F0993, same KB, same run, and a changed code must not
    /// send the ladder back to the top). Without a KB both the KB and the code must be equal. The give-up keeps [`Self::matches`].
    fn same_update(&self, failure: &StoreFailure) -> bool {
        match (&self.kb, &failure.kb) {
            (Some(saved), Some(now)) => saved == now,
            _ => self.kb == failure.kb && self.hresult == failure.hresult,
        }
    }

    fn matches(&self, failure: &StoreFailure) -> bool {
        self.kb == failure.kb && self.hresult == failure.hresult
    }

    /// "5 hours ago" while still inside [`GIVE_UP_FOR_SECS`], else `None`. A stamp from the future (the clock was ahead
    /// when it was written) counts as expired: trusting it would hold the ladder off until the clock caught up.
    fn ago(&self, now: u64) -> Option<String> {
        let age = now.checked_sub(self.at?).filter(|age| *age < GIVE_UP_FOR_SECS)?;
        Some(if age < 3600 { "less than an hour ago".to_string() } else if age < 86_400 { format!("{} hours ago", age / 3600) } else { format!("{} days ago", age / 86_400) })
    }

    fn load() -> Option<GaveUp> {
        serde_json::from_str(&std::fs::read_to_string(config::update_repair_state_path()).ok()?).ok()
    }

    fn save(&self) {
        let path = config::update_repair_state_path();
        if let Err(err) = serde_json::to_string(self).map_err(anyhow::Error::from).and_then(|text| std::fs::write(&path, text).map_err(Into::into)) {
            logging::warn(&format!("could not save {}: {err:#}", path.display()));
        }
    }
}

/// Forgets a give-up: an install went through, so the store is not as broken as it was.
pub(crate) fn clear_gave_up() {
    let path = config::update_repair_state_path();
    if path.exists() {
        let _ = std::fs::remove_file(path);
    }
    // An install that went through no longer needs the room the repair was short of.
    let _ = std::fs::remove_file(config::repair_short_of_space_marker_path());
    crate::reserved_storage::clear_request();
    // ...and no longer needs a metered line's wait counted either.
    let _ = std::fs::remove_file(config::repair_metered_since_path());
}

/// The repair waited for disk space (the 10 GB check, or too little room for the standalone package), or an install failed
/// for it (`os_update::install`). `disk_cleanup` reads this after the next check-in as a reason to free space, and deletes
/// it when it runs; an install that works deletes it too.
///
/// `needed` is the free bytes the package step wanted (`check_free_space`'s figure), written as decimal text so that, when
/// the clean-up still leaves the drive under it, `disk_cleanup` can turn hibernation off (IP-1210, Shane: "Turn hibernation
/// off"): `hiberfil.sys` is about 40% of the RAM and nothing else Kintsugi may delete is that big. The 10 GB pre-check and
/// a failed install pass none, and the file is left empty: `disk_cleanup` then aims for its own threshold.
pub(crate) fn mark_short_of_space(needed: Option<u64>) {
    crate::reserved_storage::request_for_repair();
    let path = config::repair_short_of_space_marker_path();
    let text = needed.map(|bytes| bytes.to_string()).unwrap_or_default();
    if let Err(err) = std::fs::write(&path, text) {
        logging::warn(&format!("could not write {}: {err}", path.display()));
    }
}

/// The marker as it stands: `None` when there is none, `Some(None)` when it is empty (or holds nothing readable), and
/// `Some(Some(bytes))` when it holds the figure [`mark_short_of_space`] wrote. Read by `disk_cleanup` before its run deletes it.
pub(crate) fn short_of_space_marker() -> Option<Option<u64>> {
    std::fs::read_to_string(config::repair_short_of_space_marker_path()).ok().map(|text| marker_bytes(&text))
}

/// What a marker's text says: the bytes, or nothing when it is empty.
fn marker_bytes(text: &str) -> Option<u64> {
    text.trim().parse::<u64>().ok()
}

/// How long the repair waits for an unmetered connection before it runs on a metered one (IP-1210, Shane: "repair after
/// 3 days"). A PC that is always on 5G never sees an unmetered line, and was held by `REPAIR_BLOCKED` every day for ever. The
/// repair's downloads are bounded (DISM, one package, [`MAX_PACKAGE_BYTES`]), so after three days the cost of waiting
/// outweighs the data. Equal to [`GIVE_UP_FOR_SECS`] by coincidence of the same reasoning, not by coupling.
const METERED_WAIT_SECS: u64 = 3 * 24 * 60 * 60;

/// When a PC was first held for a metered line for one update, in `repair-metered-since.json` beside the other state files
/// (`config::repair_metered_since_path`), written by the service only. One record: another update replaces it, and an
/// install that goes through deletes it ([`clear_gave_up`]).
#[derive(Debug, Clone, PartialEq, Eq, serde::Serialize, serde::Deserialize)]
struct MeteredSince {
    kb: Option<String>,
    /// Epoch seconds.
    since: u64,
}

impl MeteredSince {
    /// The same update as [`GaveUp::same_update`] counts it: the KB. Without one on either side both must have none.
    fn is_for(&self, kb: Option<&str>) -> bool {
        self.kb.as_deref() == kb
    }

    fn load() -> Option<MeteredSince> {
        serde_json::from_str(&std::fs::read_to_string(config::repair_metered_since_path()).ok()?).ok()
    }

    fn save(&self) {
        let path = config::repair_metered_since_path();
        if let Err(err) = serde_json::to_string(self).map_err(anyhow::Error::from).and_then(|text| std::fs::write(&path, text).map_err(Into::into)) {
            logging::warn(&format!("could not write {}: {err:#}", path.display()));
        }
    }
}

/// What a metered line means for the repair of one update right now.
#[derive(Debug, PartialEq, Eq)]
enum MeteredWait {
    /// It has waited long enough: run the repair on this line.
    Run,
    /// Still waiting since `since`; `record` is what to save first, when the record is missing or for another update.
    Hold { since: u64, record: Option<MeteredSince> },
}

/// The decision, pure so it is tested without a machine. A record for another update, or none, starts the wait now. A stamp
/// from the future (the clock was ahead when it was written) starts it again, as [`GaveUp::ago`] distrusts one.
fn metered_wait(saved: Option<&MeteredSince>, kb: Option<&str>, now: u64) -> MeteredWait {
    match saved.filter(|saved| saved.is_for(kb) && saved.since <= now) {
        Some(saved) if now - saved.since >= METERED_WAIT_SECS => MeteredWait::Run,
        Some(saved) => MeteredWait::Hold { since: saved.since, record: None },
        None => MeteredWait::Hold { since: now, record: Some(MeteredSince { kb: kb.map(str::to_string), since: now }) },
    }
}

/// The metered reason as the failure text on the Failed Updates screen words it: the wait and when it began (UTC date).
fn metered_words(since: u64) -> String {
    let date = i64::try_from(since)
        .ok()
        .and_then(|secs| time::OffsetDateTime::from_unix_timestamp(secs).ok())
        .map_or_else(|| "an unknown date".to_string(), |when| when.date().to_string());
    format!("{}. It runs on the metered connection once it has waited 3 days (since {date})", blocked_words(crate::update_download::Blocked::Metered))
}

fn now_epoch() -> u64 {
    std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH).map(|d| d.as_secs()).unwrap_or(0)
}

/// A line of PowerShell output is the answer when it contains `word`.
fn printed(stdout: &str, word: &str) -> bool {
    stdout.contains(word)
}

/// Words for [`repair_blocked`], as they appear in the failure text on the Failed Updates screen.
fn blocked_words(reason: crate::update_download::Blocked) -> &'static str {
    use crate::update_download::Blocked;
    match reason {
        Blocked::LowDisk => "there is too little free space on the system drive",
        Blocked::LowBattery => "the PC is on a low battery",
        Blocked::Metered => "the connection is metered",
    }
}

/// `Fixed` and `Variable` are the two costed kinds, as in `update_download`. A failure to read it (no connection profile, no
/// WinRT) leaves it unblocked, the same direction as every other check there.
const METERED_SCRIPT: &str = r#"
try {
    $null = [Windows.Networking.Connectivity.NetworkInformation, Windows.Networking.Connectivity, ContentType = WindowsRuntime]
    $connection = [Windows.Networking.Connectivity.NetworkInformation]::GetInternetConnectionProfile()
    if ($null -ne $connection) {
        $cost = "$($connection.GetConnectionCost().NetworkCostType)"
        if ($cost -eq 'Fixed' -or $cost -eq 'Variable') { 'metered' }
    }
} catch { }
"#;

/// The same free space, battery and metered rules the pre-download uses, because the repair downloads from Windows Update
/// and Microsoft too, as SYSTEM, with nobody asked.
pub(crate) fn repair_blocked() -> Option<String> {
    repair_blocked_reason().map(|reason| blocked_words(reason).to_string())
}

fn repair_blocked_reason() -> Option<crate::update_download::Blocked> {
    use crate::update_download as download;
    download::blocked_reason(download::free_bytes_on_system_drive(), download::battery()).or_else(|| {
        let script = format!("{}{METERED_SCRIPT}", os_update::UTF8_OUTPUT);
        let answered = os_update::run_powershell_within(&script, PAGE_TIMEOUT).map(|output| printed(&String::from_utf8_lossy(&output.stdout), "metered"));
        answered.unwrap_or(false).then_some(download::Blocked::Metered)
    })
}

/// Whether a `wusa.exe` is running. A timeout kills the PowerShell that started one but not the wusa itself (it is started
/// with `Start-Process`, like DISM, so it finishes what it began: stopping a servicing operation half way is the worse
/// outcome), so the next install must not start while it works. A reading that fails counts as not running, as before.
pub(crate) fn package_install_running() -> bool {
    os_update::run_powershell_within("if (Get-Process -Name wusa -ErrorAction SilentlyContinue) { 'yes' }", PAGE_TIMEOUT)
        .map(|output| printed(&String::from_utf8_lossy(&output.stdout), "yes"))
        .unwrap_or(false)
}

/// No redirects: a catalog or download address that redirects is not one this module trusts, and `trusted_url` only
/// ever looked at the first address.
fn http_client(timeout: Duration) -> Result<reqwest::blocking::Client> {
    reqwest::blocking::Client::builder()
        .timeout(timeout)
        .redirect(reqwest::redirect::Policy::none())
        // The catalog answers a bare client with a page for a browser it recognises.
        .user_agent("Mozilla/5.0 (Windows NT 10.0; Win64; x64)")
        .build()
        .context("could not build an HTTP client")
}

/// The catalog has no row for this update and this PC yet. Windows Update offers a KB before the catalog lists it (a PC asked
/// for KB5143579 on 11 Dec 2026 and the 26H2 row appeared three days later), so this is a step cut short, not one that failed:
/// [`cut_short`] says so, and the package step is tried again at the next install.
#[derive(Debug)]
struct NotListedYet;

impl std::fmt::Display for NotListedYet {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.write_str("the catalog does not list this update for this PC yet")
    }
}

impl std::error::Error for NotListedYet {}

fn fetch_check_and_install(kb: &str, target: Target, dir: &Path) -> Result<bool> {
    let pages = http_client(PAGE_TIMEOUT)?;
    let search = read_page(pages.get(format!("{CATALOG}/Search.aspx?q={kb}")).send()?.error_for_status()?)?;
    let rows = parse_search(&search);
    let id = match matching_updates(&rows, kb, target).as_slice() {
        [id] => id.to_string(),
        [] => return Err(NotListedYet.into()),
        _ => anyhow::bail!("the catalog lists more than one matching update"),
    };
    let dialog = read_page(
        pages
            .post(format!("{CATALOG}/DownloadDialog.aspx"))
            .header("Content-Type", "application/x-www-form-urlencoded")
            .body(download_request_body(&id))
            .send()?
            .error_for_status()?,
    )?;
    let files = in_install_order(parse_download(&dialog).context("the catalog's download answer was not one that can be trusted")?);

    // All are downloaded and checked before the first is installed: a bad second file must not leave a half-installed pair.
    // A package an earlier attempt downloaded is used again when it still has the catalog's SHA-256 (`cached_or_fetched`),
    // and every file, kept or fresh, has its signature checked again here.
    let paths: Vec<PathBuf> = files.iter().map(|file| dir.join(package_file_name(&file.sha256))).collect();
    discard_packages_except(dir, &paths);
    let downloads = http_client(DOWNLOAD_STALL)?;
    for (index, (file, path)) in files.iter().zip(&paths).enumerate() {
        let room = |length| check_unpack_space(length, crate::update_download::free_bytes_on_system_drive());
        let reused = cached_or_fetched(path, &file.sha256, sha256_base64, room, |part| download(&downloads, &file.url, part, DOWNLOAD_TIMEOUT))
            .with_context(|| format!("package {index}"))?;
        if reused {
            logging::info(&format!("package {index} of {kb} was downloaded and checked by an earlier attempt; using it again"));
        }
        if let Err(err) = check_signature(path) {
            let _ = std::fs::remove_file(path);
            return Err(err);
        }
    }

    install_all(&paths, install_msu)
}

/// How long a downloaded package is kept for another attempt. A package that has not been used in a week belongs to an update
/// that has been superseded or installed some other way.
const KEEP_PACKAGE_SECS: u64 = 7 * 24 * 60 * 60;

/// A package's file name from the catalog's SHA-256 (base64), so a file is only ever taken for the package it was checked as.
/// The base64 is made safe for a file name, and for the single-quoted path `check_signature` puts in its script.
pub(crate) fn package_file_name(sha256: &str) -> String {
    let safe: String = sha256
        .chars()
        .filter_map(|c| match c {
            '+' => Some('-'),
            '/' => Some('_'),
            c if c.is_ascii_alphanumeric() => Some(c),
            _ => None,
        })
        .collect();
    format!("package-{safe}.msu")
}

/// The package at `path` when an earlier attempt left it and it still hashes to `sha256` (`Ok(true)`), or a fresh download
/// (`Ok(false)`). Each attempt used to download it again, up to 8 GiB, for as long as the install after it kept failing
/// (IP-1182, Roman's review). The check is today's: the kept file is hashed again and must match the catalog, which is asked
/// again on every attempt. A download goes to a `.part` file and becomes `path` only once its hash matches, so an
/// interrupted or wrong download is never mistaken for a checked one; one that does not match is deleted.
///
/// `room` is asked about a kept package's length before it is used again, as `download` asks before a fresh one: a reuse
/// skips the download, not the check. Without it a kept package went to wusa on whatever room the 10 GiB floor left, and
/// wusa failing to unpack for space read as a damaged store (IP-1182 review). `room` raises [`NotEnoughSpace`], so the
/// caller's answer is the same as for a download that had no room: `REPAIR_BLOCKED`, and the folder deleted.
pub(crate) fn cached_or_fetched(
    path: &Path,
    sha256: &str,
    hash: impl Fn(&Path) -> Result<String>,
    room: impl Fn(u64) -> Result<()>,
    fetch: impl FnOnce(&Path) -> Result<()>,
) -> Result<bool> {
    if path.exists() {
        if hash(path).ok().as_deref() == Some(sha256) {
            let length = std::fs::metadata(path).map(|meta| meta.len()).context("could not read the kept package's size")?;
            room(length)?;
            return Ok(true);
        }
        let _ = std::fs::remove_file(path);
    }
    let part = path.with_extension("part");
    let _ = std::fs::remove_file(&part);
    let fetched = fetch(&part).and_then(|()| hash(&part));
    match fetched {
        Ok(actual) if actual == sha256 => {
            std::fs::rename(&part, path).context("could not keep the checked package")?;
            Ok(false)
        }
        Ok(_) => {
            let _ = std::fs::remove_file(&part);
            anyhow::bail!("it does not match the catalog's SHA-256")
        }
        Err(err) => {
            let _ = std::fs::remove_file(&part);
            Err(err)
        }
    }
}

/// Deletes every file in `dir` but `keep`: another update's packages, and anything else left there.
fn discard_packages_except(dir: &Path, keep: &[PathBuf]) {
    let Ok(entries) = std::fs::read_dir(dir) else { return };
    for entry in entries.flatten() {
        let path = entry.path();
        if !keep.iter().any(|kept| kept == &path) {
            let _ = if path.is_dir() { std::fs::remove_dir_all(&path) } else { std::fs::remove_file(&path) };
        }
    }
}

/// What a block does besides waiting: low on disk, it frees what this module holds (`low_disk`, the kept packages among it),
/// since packages kept for the next attempt must never be what keeps a PC under the floor that blocks that attempt (IP-1182
/// review). A battery or a metered line keeps them: a download saved is the point then.
pub(crate) fn on_block(reason: crate::update_download::Blocked, low_disk: impl FnOnce()) {
    if reason == crate::update_download::Blocked::LowDisk {
        low_disk();
    }
}

/// Which kept packages go now: every one when the system drive is under `update_download::MIN_FREE_BYTES` (the repair's own
/// floor, which they would otherwise hold it under), else those past [`KEEP_PACKAGE_SECS`]. `files` is each file and when it
/// was written; a free-space reading that failed keeps them, as elsewhere here.
pub(crate) fn packages_to_discard(files: &[(PathBuf, std::time::SystemTime)], free: Option<u64>, now: std::time::SystemTime) -> Vec<PathBuf> {
    let low = free.is_some_and(|free| free < crate::update_download::MIN_FREE_BYTES);
    files.iter().filter(|(_, modified)| low || package_expired(*modified, now)).map(|(path, _)| path.clone()).collect()
}

/// After each hourly check-in (`service::run_loop`): the expiry and the low-disk rule above, run whether or not an install
/// does. They used to run only inside step 3, which a low disk stops before it starts, so nothing deleted them. Skipped
/// while a wusa is still installing one of them.
pub(crate) fn tidy_kept_packages() {
    let dir = config::update_repair_dir();
    let Ok(entries) = std::fs::read_dir(&dir) else { return };
    let files: Vec<(PathBuf, std::time::SystemTime)> = entries
        .flatten()
        .filter_map(|entry| Some((entry.path(), entry.metadata().and_then(|meta| meta.modified()).ok()?)))
        .collect();
    let gone = packages_to_discard(&files, crate::update_download::free_bytes_on_system_drive(), std::time::SystemTime::now());
    if gone.is_empty() || package_install_running() {
        return;
    }
    for path in &gone {
        let _ = if path.is_dir() { std::fs::remove_dir_all(path) } else { std::fs::remove_file(path) };
    }
    logging::info(&format!("deleted {} kept update package file(s): a week old, or the system drive is low", gone.len()));
}

/// Deletes the kept packages once nothing needs them: an install of Windows updates went through. Called by
/// `os_update::install` on success.
pub(crate) fn discard_packages() {
    let _ = std::fs::remove_dir_all(config::update_repair_dir());
}

/// Whether a kept package is too old to use again ([`KEEP_PACKAGE_SECS`]).
fn package_expired(modified: std::time::SystemTime, now: std::time::SystemTime) -> bool {
    now.duration_since(modified).is_ok_and(|age| age.as_secs() > KEEP_PACKAGE_SECS)
}

/// The catalog hands the two files of a 24H2-and-later update back in no stable order (the same update id came back
/// checkpoint first, then second, on consecutive requests). A checkpoint update has the lower KB number and must go in
/// first, which is Microsoft's own order. The sort is stable, and a file with no KB in its name keeps its place after those with one.
pub(crate) fn in_install_order(mut files: Vec<CatalogFile>) -> Vec<CatalogFile> {
    files.sort_by_key(|file| kb_number(&file.url).unwrap_or(u64::MAX));
    files
}

/// The number in the `kb5043080` of a package's file name.
fn kb_number(url: &str) -> Option<u64> {
    let name = url.rsplit('/').next()?.to_ascii_lowercase();
    let digits = &name[name.find("kb")? + 2..];
    digits.split(|c: char| !c.is_ascii_digit()).next()?.parse().ok()
}

/// Installs each package in turn; true when any asked for a restart. A later failure keeps an earlier restart: wusa has
/// already installed that package, and `os_update::failure_needs_restart` looks for the marker in the failure.
fn install_all(paths: &[PathBuf], mut install: impl FnMut(&Path) -> Result<bool>) -> Result<bool> {
    let mut restart = false;
    for path in paths {
        match install(path) {
            Ok(wants_restart) => restart |= wants_restart,
            Err(err) if restart => return Err(err.context(format!("an earlier package installed ({})", os_update::REBOOT_REQUIRED_MARKER))),
            Err(err) => return Err(err),
        }
    }
    Ok(restart)
}

/// A page's text, refused when it is longer than [`MAX_PAGE_BYTES`].
fn read_page(response: reqwest::blocking::Response) -> Result<String> {
    let mut bytes = Vec::new();
    copy_capped(response, &mut bytes, MAX_PAGE_BYTES, Instant::now() + PAGE_TIMEOUT).context("the catalog's page could not be read")?;
    Ok(String::from_utf8_lossy(&bytes).into_owned())
}

fn download(client: &reqwest::blocking::Client, url: &str, path: &Path, total: Duration) -> Result<()> {
    let started = Instant::now();
    let response = client.get(url).send().context("the download did not start")?.error_for_status()?;
    check_length(response.content_length(), MAX_PACKAGE_BYTES)?;
    // Free space is read after any earlier file was written, so two files are summed by what the first already took.
    check_free_space(response.content_length(), crate::update_download::free_bytes_on_system_drive())?;
    let mut file = std::fs::File::create(path).context("could not create the package file")?;
    copy_capped(response, &mut file, MAX_PACKAGE_BYTES, started + total).context("the download did not finish")?;
    file.flush()?;
    Ok(())
}

/// Refuses a response that says it is longer than `cap`. An absent length passes: the copy's own cap is the backstop.
fn check_length(length: Option<u64>, cap: u64) -> Result<()> {
    match length {
        Some(length) if length > cap => anyhow::bail!("the download says it is {length} bytes, over the {cap} limit"),
        _ => Ok(()),
    }
}

/// The disk is too small for the package. A type of its own so the ladder can tell it from a package that failed: the host
/// is fine, it only needs room, and that is [`REPAIR_BLOCKED`] (no give-up, no in-place repair install), not `NEEDS_REPAIR`.
#[derive(Debug)]
struct NotEnoughSpace(String, u64);

impl NotEnoughSpace {
    /// The free bytes the step needed on the system drive, which `disk_cleanup` aims for (IP-1210).
    fn needed(&self) -> u64 {
        self.1
    }
}

impl std::fmt::Display for NotEnoughSpace {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.write_str(&self.0)
    }
}

impl std::error::Error for NotEnoughSpace {}

/// The download, then wusa's unpacking of it, then headroom. A length that is absent or a read that failed passes, the same
/// direction as every other check here; the cap and the deadline are the backstop.
fn check_free_space(length: Option<u64>, free: Option<u64>) -> Result<()> {
    if let (Some(length), Some(free)) = (length, free) {
        let needed = length.saturating_mul(UNPACK_FACTOR + 1).saturating_add(FREE_HEADROOM_BYTES);
        if free < needed {
            return Err(NotEnoughSpace(format!("the package is {length} bytes and needs {needed} free on the system drive, which has {free}"), needed).into());
        }
    }
    Ok(())
}

/// A kept package's own share of [`check_free_space`]: it is already on the disk, so wusa's unpacking and the headroom.
fn check_unpack_space(length: u64, free: Option<u64>) -> Result<()> {
    if let Some(free) = free {
        let needed = length.saturating_mul(UNPACK_FACTOR).saturating_add(FREE_HEADROOM_BYTES);
        if free < needed {
            return Err(NotEnoughSpace(format!("the kept package is {length} bytes and needs {needed} free on the system drive to unpack, which has {free}"), needed).into());
        }
    }
    Ok(())
}

/// Copies at most `cap` bytes and fails if there is more, so nothing past the cap is ever written. Fails too once `deadline`
/// has passed, checked after every chunk: the HTTP client's own timeout restarts on every read, so a slow server could
/// otherwise keep a transfer going for hours.
pub(crate) fn copy_capped(mut reader: impl Read, writer: &mut impl Write, cap: u64, deadline: Instant) -> Result<u64> {
    let mut buffer = [0u8; 64 * 1024];
    let mut copied: u64 = 0;
    loop {
        let read = reader.read(&mut buffer)?;
        if read == 0 {
            return Ok(copied);
        }
        copied += read as u64;
        if copied > cap {
            anyhow::bail!("more than {cap} bytes");
        }
        writer.write_all(&buffer[..read])?;
        if Instant::now() > deadline {
            return Err(TookTooLong(copied).into());
        }
    }
}

/// [`copy_capped`] ran past its deadline. A type of its own so the ladder can tell a download the network was too slow for,
/// or that a sleep cut off, from a package that failed (`interrupted`).
#[derive(Debug)]
struct TookTooLong(u64);

impl std::fmt::Display for TookTooLong {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        write!(f, "took longer than the time allowed, after {} bytes", self.0)
    }
}

impl std::error::Error for TookTooLong {}

fn sha256_base64(path: &Path) -> Result<String> {
    use base64::Engine;
    let mut file = std::fs::File::open(path)?;
    let mut hasher = Sha256::new();
    let mut buffer = vec![0u8; 1 << 20];
    loop {
        let read = file.read(&mut buffer)?;
        if read == 0 {
            break;
        }
        hasher.update(&buffer[..read]);
    }
    Ok(base64::engine::general_purpose::STANDARD.encode(hasher.finalize()))
}

/// Windows' own verdict on the package's signature: valid, and Microsoft's. The path is the one this module made.
fn check_signature(path: &Path) -> Result<()> {
    let script = format!(
        "{}$s = Get-AuthenticodeSignature -LiteralPath '{}'\nWrite-Output (\"status=\" + $s.Status)\nWrite-Output (\"signer=\" + $s.SignerCertificate.Subject)\n",
        os_update::UTF8_OUTPUT,
        path.display()
    );
    let output = os_update::run_powershell_within(&script, SIGNATURE_CHECK_BUDGET)?;
    let text = String::from_utf8_lossy(&output.stdout);
    if signature_is_microsofts(&text) {
        Ok(())
    } else {
        anyhow::bail!("the package's signature is not a valid Microsoft one ({})", text.trim().replace('\n', "; "))
    }
}

/// `status=Valid` and a signer that names Microsoft Corporation as the organisation.
pub(crate) fn signature_is_microsofts(output: &str) -> bool {
    let line = |key: &str| output.lines().find_map(|l| l.trim().strip_prefix(key)).map(str::trim);
    line("status=") == Some("Valid") && line("signer=").is_some_and(|subject| subject.split(',').any(|part| part.trim() == "O=Microsoft Corporation"))
}

/// Installs one package with `wusa`. 0 is done, 3010 is done and wants a restart, 2359302 (0x240006) is "already
/// installed", which is what this ladder wants as well, and so is 0x80240017 ("not applicable"): a checkpoint update
/// that the installed cumulative update has already superseded answers that, on nearly every PC this ladder runs on.
fn install_msu(path: &Path) -> Result<bool> {
    let script = format!(
        "{}$p = Start-Process -FilePath (Join-Path $env:SystemRoot 'System32\\wusa.exe') -ArgumentList '\"{}\"', '/quiet', '/norestart' -Wait -PassThru -WindowStyle Hidden\nWrite-Output (\"wusa exit code \" + $p.ExitCode)\nexit $p.ExitCode\n",
        os_update::UTF8_OUTPUT,
        path.display()
    );
    let output = os_update::run_powershell_within(&script, MSU_INSTALL_BUDGET)?;
    let code = output.status.code().unwrap_or(-1);
    logging::info(&format!("wusa installed {} (exit {code})", path.display()));
    msu_result(code)
}

/// What a `wusa` exit code means: whether a restart is wanted, or why it failed.
fn msu_result(code: i32) -> Result<bool> {
    match code {
        0 | 2_359_302 | WUSA_NOT_APPLICABLE => Ok(false),
        3010 => Ok(true),
        other => anyhow::bail!("wusa exited with {other} (0x{:08X})", other as u32),
    }
}

/// 0x80240017, `WU_E_NOT_APPLICABLE`, as the exit code `wusa` gives (a signed 32-bit number).
const WUSA_NOT_APPLICABLE: i32 = 0x8024_0017_u32 as i32;

#[cfg(test)]
mod tests {
    use super::*;
    use anyhow::anyhow;

    const FAILURE: &str = "the Windows Update install exited with exit code: 1: install result code 4, 0x800F081F: 2026-11 Cumulative Update for Windows 11 Version 24H2 for x64-based Systems (KB5132061)\ninstalled 1 update(s), result code 4\ninstall failed with result code 4";
    const TITLE: &str = "2026-11 Cumulative Update for Windows 11 Version 24H2 for x64-based Systems (KB5132061)";

    fn store() -> StoreFailure {
        store_failure(FAILURE).unwrap()
    }

    #[test]
    fn a_damaged_store_failure_names_the_code_the_kb_and_the_title() {
        assert_eq!(store(), StoreFailure { hresult: "0x800F081F".into(), kb: Some("KB5132061".into()), title: Some(TITLE.into()) });
    }

    #[test]
    fn the_other_damaged_store_code_is_recognised_too() {
        let text = "install result code 4, 0x800F0831: 2026-10 Security Update (KB5130001)";
        assert_eq!(store_failure(text).unwrap().hresult, "0x800F0831");
    }

    /// Fleet PCs' failures on Patch Tuesday, 9 Dec 2026, as the service reported them, and 0x800F0991 on the same update in
    /// the days after. Each went to a person until these codes joined the ladder; the .NET line beside it is only "not
    /// processed" and must not be what the ladder repairs.
    #[test]
    fn a_patch_tuesday_cumulative_update_failure_goes_up_the_ladder() {
        for code in ["0x80070306", "0x800F0993", "0x800F0989", "0x800736B3", "0x800F0991"] {
            let text = format!(
                "the Windows Update install exited with exit code: 1: install result code 4, {code}: 2026-12 Security Update (KB5135566) (26300.10248)\r\n\
                 install result code 4, 0x80240035: 2026-12 .NET Framework Security Update (KB5137299)\r\nfailed 2 of 2 update(s)"
            );
            let failure = store_failure(&text).unwrap_or_else(|| panic!("{code} is not on the ladder"));
            assert_eq!(failure.hresult, code);
            assert_eq!(failure.kb.as_deref(), Some("KB5135566"));
            assert!(crate::repair_install::is_servicing_broken(&text), "{code}: the repair install takes it too");
        }
    }

    #[test]
    fn a_failure_with_no_damaged_store_code_does_not_use_the_ladder() {
        assert_eq!(store_failure("install result code 4, 0x80070070: not enough space (KB5132061)"), None);
        assert_eq!(store_failure("the Windows Update install exited with exit code: 1: 0x800706BE"), None);
        assert_eq!(store_failure(""), None);
    }

    /// IP-1210: one PC failed a cumulative update three times with 0x80070005 and no repair handled the code, so nothing ever
    /// happened. Any install failure Kintsugi has no repair for goes on the ladder; its first rung is a second install.
    #[test]
    fn any_install_failure_without_a_repair_of_its_own_goes_on_the_ladder() {
        let text = "the Windows Update install exited with exit code: 1: install result code 4, 0x80070005: 2026-12 Cumulative Update for Windows 11 (KB5143579)\r\nfailed 1 of 1 update(s)";
        let failure = store_failure(text).expect("0x80070005 is on the ladder");
        assert_eq!(failure.hresult, "0x80070005");
        assert_eq!(failure.kb.as_deref(), Some("KB5143579"));
        assert_eq!(failure.title.as_deref(), Some("2026-12 Cumulative Update for Windows 11 (KB5143579)"));
        // "result code 5" is an install that was aborted: the same.
        assert_eq!(store_failure("install result code 5, 0x80070005: B (KB5143579)").unwrap().hresult, "0x80070005");
        // The first install line that qualifies, past one that does not.
        let batch = "install result code 4, 0x80240035: A (KB5000001)\ninstall result code 4, 0x80070005: B (KB5000002)";
        assert_eq!(store_failure(batch).unwrap().kb.as_deref(), Some("KB5000002"));
    }

    #[test]
    fn post_reboot_pending_and_not_applicable_are_not_for_the_ladder_but_the_unexpected_post_reboot_state_is() {
        for code in ["0x80242014", "0x80240017"] {
            assert_eq!(store_failure(&format!("install result code 4, {code}: B (KB5000002)")), None, "{code}");
        }
        assert_eq!(store_failure("install result code 4, 0x80242016: B (KB5000002)").unwrap().hresult, "0x80242016");
    }

    #[test]
    fn only_a_batch_not_processed_because_another_failed_is_not_for_the_ladder() {
        assert_eq!(store_failure("install result code 4, 0x80240035: 2026-12 .NET Framework Security Update (KB5137299)\nfailed 1 of 1 update(s)"), None);
    }

    #[test]
    fn download_lines_and_search_failures_never_reach_the_catch_all() {
        assert_eq!(store_failure("download result code 4, 0x80070005: Update (KB5143579)\ndownload failed with result code 4"), None);
        assert_eq!(store_failure("the update search failed: 0x80070005 (access denied)"), None);
        assert_eq!(store_failure("installed 1 update(s), result code 4\ninstall failed with result code 4"), None);
        // Not eight hex digits after the marker.
        assert_eq!(store_failure("install result code 4, 0x8007: B"), None);
    }

    /// What has a repair of its own, or is another module's, is left where it was: 0x8024200D keeps the cache clear.
    #[test]
    fn a_failure_with_its_own_repair_or_a_cause_the_ladder_cannot_fix_is_left_alone() {
        for code in NOT_FOR_THE_LADDER.iter().chain(os_update::SERVICE_DIED_CODES.iter()).chain(os_update::DOWNLOAD_CACHE_CODES.iter()) {
            let text = format!("install result code 4, {}: B (KB5000002)", code.to_ascii_uppercase());
            assert_eq!(store_failure(&text), None, "{code}");
        }
        // Network and server errors, by prefix and by name.
        for code in ["0x80244022", "0x80244010", "0x80072EE7", "0x80072F8F", "0x80240438", "0x80240439", "0x80240440"] {
            assert_eq!(store_failure(&format!("install result code 4, {code}: B (KB5000002)")), None, "{code}");
        }
        // The no-user download refusal is `install_package_instead`'s, whichever line it is on.
        assert_eq!(store_failure(NO_USER), None);
        assert_eq!(store_failure("install result code 4, 0x80246016: B (KB5000002)"), None);
    }

    /// A damaged-store code anywhere in the text is the first pass and wins over an earlier catch-all line.
    #[test]
    fn a_damaged_store_code_still_wins_over_a_catch_all_line_in_the_same_text() {
        for code in os_update::DAMAGED_STORE_CODES {
            let text = format!("install result code 4, 0x80070005: A (KB5000001)\ninstall result code 4, {}: B (KB5000002)", code.to_ascii_uppercase());
            let failure = store_failure(&text).unwrap();
            assert_eq!(failure.hresult, format!("0x{}", code[2..].to_ascii_uppercase()), "{code}");
            assert_eq!(failure.kb.as_deref(), Some("KB5000002"), "{code}");
        }
    }

    #[test]
    fn the_kb_is_found_in_the_text_when_the_line_has_none() {
        let text = "install result code 4, 0x800F081F: a cumulative update\nsee KB5132061";
        assert_eq!(store_failure(text).unwrap().kb.as_deref(), Some("KB5132061"));
    }

    /// What the catalog's search page really looks like, shortened: two rows for two architectures.
    const SEARCH: &str = r#"<a href="x" onclick='goToDetails(updateID)'>x</a>
<a id='a62b9737-1fe8-4df1-94b4-8ec61855a8d0_link' href= "javascript:void(0);" onclick='goToDetails("a62b9737-1fe8-4df1-94b4-8ec61855a8d0");' class="c">
    2026-11 Cumulative Update for Windows 11 Version 24H2 for x64-based Systems (KB5132061)
</a>
<a id='e25b84b6-b296-4bca-a2f1-91e179dc4acc_link' href= "javascript:void(0);" onclick='goToDetails("e25b84b6-b296-4bca-a2f1-91e179dc4acc");' class="c">
    2026-11 Cumulative Update for Windows 11 Version 24H2 for arm64-based Systems (KB5132061)
</a>"#;

    #[test]
    fn the_search_page_gives_each_row_an_id_and_a_tidy_title() {
        let rows = parse_search(SEARCH);
        assert_eq!(rows.len(), 2);
        assert_eq!(rows[0], ("a62b9737-1fe8-4df1-94b4-8ec61855a8d0".to_string(), TITLE.to_string()));
    }

    const X64_24H2: Target = Target { build: 26100, arch: "x64-based" };
    const X64_25H2: Target = Target { build: 26200, arch: "x64-based" };

    fn catalog_rows(titles: &[&str]) -> Vec<(String, String)> {
        titles.iter().enumerate().map(|(i, title)| (format!("{i:08x}-0000-4000-8000-000000000000"), title.to_string())).collect()
    }

    /// Search results copied from the live Microsoft Update Catalog on 1 Dec 2026 (titles only): KB5044284 is listed for the
    /// server, for Windows 11 on arm64 and for Windows 11 on x64, and a bare "only the x64 row" picked wrongly between two.
    #[test]
    fn a_kb_listed_for_server_and_arm64_picks_the_windows_11_x64_row() {
        let rows = catalog_rows(&[
            "2024-10 Cumulative Update for Microsoft server operating system version 24H2 for x64-based Systems (KB5044284)",
            "2024-10 Cumulative Update for Windows 11 Version 24H2 for arm64-based Systems (KB5044284)",
            "2024-10 Cumulative Update for Windows 11 Version 24H2 for x64-based Systems (KB5044284)",
        ]);
        assert_eq!(pick_update(&rows, "KB5044284", X64_24H2), Some(rows[2].0.as_str()));
        assert_eq!(pick_update(&rows, "KB5044284", Target { arch: "arm64-based", ..X64_24H2 }), Some(rows[1].0.as_str()));
    }

    /// Live too: a 25H2-era KB is listed for 24H2 and for 25H2, each with its own build in the title, and the titles word
    /// the release differently ("Version 24H2", "version 25H2" after a comma).
    #[test]
    fn a_kb_listed_for_two_releases_picks_the_one_this_pcs_build_belongs_to() {
        let rows = catalog_rows(&[
            "2025-10 Cumulative Update for Windows 11 Version 24H2 for x64-based Systems (KB5066835) (26100.6899)",
            "2025-10 Cumulative Update for Microsoft server operating system version 24H2 for x64-based Systems (KB5066835) (26100.6899)",
            "2025-10 Cumulative Update for Windows 11 Version 24H2 for arm64-based Systems (KB5066835) (26100.6899)",
            "2025-10 Cumulative Update for Windows 11, version 25H2 for arm64-based Systems (KB5066835) (26200.6899)",
            "2025-10 Cumulative Update for Windows 11, version 25H2 for x64-based Systems (KB5066835) (26200.6899)",
        ]);
        assert_eq!(pick_update(&rows, "KB5066835", X64_24H2), Some(rows[0].0.as_str()));
        assert_eq!(pick_update(&rows, "KB5066835", X64_25H2), Some(rows[4].0.as_str()));
        // A build this module has no release name for is told apart by the build in the title, or not at all.
        assert_eq!(pick_update(&rows, "KB5066835", Target { build: 26200, ..X64_25H2 }), Some(rows[4].0.as_str()));
        assert_eq!(pick_update(&rows, "KB5066835", Target { build: 26999, ..X64_25H2 }), None);
    }

    /// The failed update's own title is not used: Windows Update says "(KB…) (26200.9974)" and nothing else the catalog says.
    #[test]
    fn the_failed_updates_own_wording_does_not_matter() {
        let rows = catalog_rows(&["2026-11 Cumulative Update for Windows 11, version 25H2 for x64-based Systems (KB5132061) (26200.9974)"]);
        let failure = store_failure("install result code 4, 0x800F081F: 2026-11 Security Update (KB5132061) (26200.9974)").unwrap();
        assert_eq!(pick_update(&rows, failure.kb.as_deref().unwrap(), X64_25H2), Some(rows[0].0.as_str()));
    }

    #[test]
    fn nothing_is_picked_when_it_is_not_clear_which_row_is_meant() {
        let rows = parse_search(SEARCH);
        assert_eq!(pick_update(&rows, "KB9999999", X64_24H2), None, "another KB");
        assert_eq!(pick_update(&rows, "KB5132061", Target { build: 19045, ..X64_24H2 }), None, "a Windows 10 PC has no Windows 11 row");
        assert_eq!(pick_update(&rows, "KB5132061", Target { arch: "x86-based", ..X64_24H2 }), None);
        let server_only = catalog_rows(&["2026-11 Cumulative Update for Microsoft server operating system version 24H2 for x64-based Systems (KB5132061)"]);
        assert_eq!(pick_update(&server_only, "KB5132061", X64_24H2), None, "never a server package for a client PC");
        let twice = [rows[0].clone(), rows[0].clone()];
        assert_eq!(pick_update(&twice, "KB5132061", X64_24H2), None);
    }

    #[test]
    fn the_search_pages_row_is_picked_by_kb_product_and_architecture() {
        let rows = parse_search(SEARCH);
        assert_eq!(pick_update(&rows, "KB5132061", X64_24H2), Some("a62b9737-1fe8-4df1-94b4-8ec61855a8d0"));
    }

    const URL0: &str = "https://catalog.sf.dl.delivery.mp.microsoft.com/filestreamingservice/files/d8b7f92b-bd35-4b4c-96e5-46ce984b31e0/public/windows11.0-kb5043080-x64_95.msu";
    const URL1: &str = "https://catalog.sf.dl.delivery.mp.microsoft.com/filestreamingservice/files/72f34af9-6ab3-4bb0-9dfe-103e56a305fb/public/windows11.0-kb5044284-x64_ab.msu";

    fn dialog(url0: &str) -> String {
        format!(
            "downloadInformation[0].files[0] = new Object();\ndownloadInformation[0].files[0].url = '{url0}';\ndownloadInformation[0].files[0].digest = 'lTRJ';\ndownloadInformation[0].files[0].sha256 = 'gZYyYQ==';\ndownloadInformation[0].files[1].url = '{URL1}';\ndownloadInformation[0].files[1].sha256 = '5K6x';\n"
        )
    }

    #[test]
    fn the_download_dialog_gives_each_file_with_its_hash_in_order() {
        let files = parse_download(&dialog(URL0)).unwrap();
        assert_eq!(files, vec![CatalogFile { url: URL0.into(), sha256: "gZYyYQ==".into() }, CatalogFile { url: URL1.into(), sha256: "5K6x".into() }]);
    }

    #[test]
    fn a_dialog_with_an_untrusted_address_or_no_hash_is_refused_whole() {
        assert_eq!(parse_download(&dialog("https://evil.example.com/files/a.msu")), None);
        assert_eq!(parse_download(&dialog("http://catalog.sf.dl.delivery.mp.microsoft.com/a.msu")), None);
        assert_eq!(parse_download(&dialog(URL0).replace("files[1].sha256", "files[1].other")), None);
        assert_eq!(parse_download("nothing here"), None);
    }

    #[test]
    fn only_microsoft_download_hosts_and_plain_msu_paths_are_trusted() {
        assert!(trusted_url(URL0));
        assert!(trusted_url("https://download.windowsupdate.com/c/msdownload/update/software/secu/a.msu"));
        for bad in [
            "https://microsoft.com.evil.example/a.msu",
            "https://delivery.mp.microsoft.com.evil.example/a.msu",
            "https://user@catalog.sf.dl.delivery.mp.microsoft.com/a.msu",
            "https://catalog.sf.dl.delivery.mp.microsoft.com:8443/a.msu",
            "https://catalog.sf.dl.delivery.mp.microsoft.com/a.msu?x=1",
            "https://catalog.sf.dl.delivery.mp.microsoft.com/a.exe",
            "https://catalog.sf.dl.delivery.mp.microsoft.com/a b.msu",
        ] {
            assert!(!trusted_url(bad), "{bad}");
        }
    }

    #[test]
    fn the_download_request_carries_only_the_id_and_is_form_encoded() {
        let body = download_request_body("a62b9737-1fe8-4df1-94b4-8ec61855a8d0");
        assert!(body.starts_with("updateIDs=%5B%7B%22size%22%3A0"));
        assert!(body.contains("a62b9737-1fe8-4df1-94b4-8ec61855a8d0"));
        assert!(!body.contains(['{', '"', ' ']));
    }

    #[test]
    fn a_signature_counts_only_when_valid_and_microsofts() {
        assert!(signature_is_microsofts("status=Valid\nsigner=CN=Microsoft Corporation, O=Microsoft Corporation, L=Redmond, S=Washington, C=US\n"));
        assert!(!signature_is_microsofts("status=HashMismatch\nsigner=CN=Microsoft Corporation, O=Microsoft Corporation\n"));
        assert!(!signature_is_microsofts("status=Valid\nsigner=CN=Evil, O=Not Microsoft Corporation\n"));
        assert!(!signature_is_microsofts("status=NotSigned\nsigner=\n"));
    }

    #[test]
    fn a_hash_is_base64_of_sha256() {
        let path = std::env::temp_dir().join(format!("kintsugi-repair-hash-{}.bin", std::process::id()));
        std::fs::write(&path, b"abc").unwrap();
        let hash = sha256_base64(&path).unwrap();
        let _ = std::fs::remove_file(&path);
        assert_eq!(hash, "ungWv48Bz+pBQUDeXa4iI7ADYaOWF3qctBD/YfIAFa0=");
    }

    #[test]
    fn a_copy_stops_at_the_cap() {
        let mut out = Vec::new();
        let later = Instant::now() + Duration::from_secs(60);
        assert_eq!(copy_capped(&b"abcd"[..], &mut out, 4, later).unwrap(), 4);
        let mut out = Vec::new();
        assert!(copy_capped(&b"abcde"[..], &mut out, 4, later).is_err());
        assert!(out.len() <= 5, "nothing far past the cap is written");
    }

    /// A slow server that never stalls a read still ends at the total deadline, which `.timeout()` alone would not do.
    #[test]
    fn a_copy_past_its_deadline_fails_even_while_data_keeps_coming() {
        struct Drip;
        impl Read for Drip {
            fn read(&mut self, buf: &mut [u8]) -> std::io::Result<usize> {
                std::thread::sleep(Duration::from_millis(20));
                buf[0] = 1;
                Ok(1)
            }
        }
        let mut out = Vec::new();
        let err = copy_capped(Drip, &mut out, MAX_PACKAGE_BYTES, Instant::now() + Duration::from_millis(100)).unwrap_err();
        assert!(format!("{err}").contains("longer than the time allowed"), "{err}");
        assert!(!out.is_empty() && out.len() < 100, "it stopped soon after the deadline: {}", out.len());
    }

    #[test]
    fn a_package_needs_room_to_download_unpack_and_leave_headroom() {
        const GB: u64 = 1 << 30;
        // The 4.73 GB package: about 14.2 GB for download plus unpack, plus 2 GB.
        let short = check_free_space(Some(4_730_812_571), Some(10 * GB)).unwrap_err();
        assert!(short.is::<NotEnoughSpace>(), "the old 10 GB floor was not enough, and it says so by type");
        assert!(check_free_space(Some(4_730_812_571), Some(17 * GB)).is_ok());
        assert!(check_free_space(None, Some(0)).is_ok());
        assert!(check_free_space(Some(GB), None).is_ok());
    }

    #[test]
    fn a_length_over_the_cap_is_refused_and_an_absent_one_is_not() {
        assert!(check_length(Some(MAX_PACKAGE_BYTES + 1), MAX_PACKAGE_BYTES).is_err());
        assert!(check_length(Some(MAX_PACKAGE_BYTES), MAX_PACKAGE_BYTES).is_ok());
        assert!(check_length(None, MAX_PACKAGE_BYTES).is_ok());
    }

    #[test]
    fn a_dialog_with_more_files_than_the_cap_is_refused() {
        let file = |i: usize| format!("downloadInformation[0].files[{i}].url = 'https://catalog.sf.dl.delivery.mp.microsoft.com/f{i}.msu';\ndownloadInformation[0].files[{i}].sha256 = 'AAAA';\n");
        let page = |n: usize| (0..n).map(file).collect::<String>();
        assert_eq!(parse_download(&page(MAX_CATALOG_FILES)).unwrap().len(), MAX_CATALOG_FILES);
        assert!(parse_download(&page(MAX_CATALOG_FILES + 1)).is_none());
    }

    /// A host with 10 to 16 GB free passes the 10 GB check, and then step 3 finds 3 x the package plus 2 GB does not fit. That is
    /// the disk's state, not a repair that failed: REPAIR_BLOCKED, nothing remembered, no HRESULT in the text.
    #[test]
    fn too_little_room_for_the_package_is_blocked_not_needs_repair() {
        let mut steps = Scripted::new(vec![false, false], false, None);
        steps.msu_no_room = true;

        let err = ladder(&mut steps).unwrap_err();

        let text = format!("{err:#}");
        assert!(text.starts_with(REPAIR_BLOCKED), "{text}");
        assert!(text.contains("was not downloaded") && text.contains("needs 21 free"), "{text}");
        assert!(!text.contains(NEEDS_REPAIR), "{text}");
        assert!(!text.contains("0x800F081F") && !text.contains("0x800f081f"), "{text}");
        assert!(!crate::repair_install::is_servicing_broken(&text), "{text}");
        assert!(!steps.remembered, "no three-day give-up for a full disk");
        assert_eq!(steps.calls, vec!["install", "dism", "msu"]);
    }

    /// A package that failed for any other reason is still NEEDS_REPAIR.
    #[test]
    fn a_package_that_failed_is_still_needs_repair() {
        let mut steps = Scripted::new(vec![false, false], false, None);
        let text = format!("{:#}", ladder(&mut steps).unwrap_err());
        assert!(text.contains(NEEDS_REPAIR), "{text}");
        assert!(steps.remembered);
    }

    /// DISM, a second install and a download of up to 8 GiB are not started on a low battery, a metered line or a full
    /// disk. Nothing is tried, nothing is remembered as given up (so it is not NEEDS_REPAIR and no in-place repair install is
    /// scheduled on it), and the next install tries again.
    #[test]
    fn a_blocked_host_is_left_alone_and_is_not_marked_as_needing_repair() {
        let mut steps = Scripted::new(vec![true], true, Some(false));
        steps.blocked = Some("the PC is on a low battery".to_string());

        let err = ladder(&mut steps).unwrap_err();

        let text = format!("{err:#}");
        assert!(text.contains("not started: the PC is on a low battery"), "{text}");
        assert!(text.starts_with(REPAIR_BLOCKED), "{text}");
        assert!(!text.contains(NEEDS_REPAIR), "{text}");
        // The HRESULT is left out: `is_servicing_broken` would match it and ask for an in-place repair install.
        assert!(!text.contains("0x800F081F") && !text.contains("0x800f081f"), "{text}");
        assert!(!crate::repair_install::is_servicing_broken(&text), "{text}");
        assert!(steps.calls.is_empty(), "nothing ran: {:?}", steps.calls);
        assert!(!steps.remembered);
    }

    const DAY: u64 = 24 * 60 * 60;
    const T0: u64 = 1_800_000_000;

    fn since(kb: Option<&str>, at: u64) -> MeteredSince {
        MeteredSince { kb: kb.map(str::to_string), since: at }
    }

    /// IP-1210 (Shane: "Repair after 3 days"): a PC always on 5G was held every day for ever. The first hold is recorded,
    /// and three days later the repair runs on the metered line.
    #[test]
    fn a_metered_line_is_waited_on_for_three_days_and_then_the_repair_runs() {
        // No record: held, and the wait starts now.
        assert_eq!(
            metered_wait(None, Some("KB5143579"), T0),
            MeteredWait::Hold { since: T0, record: Some(since(Some("KB5143579"), T0)) }
        );
        // A record younger than 3 days: held, nothing to save.
        let young = since(Some("KB5143579"), T0);
        assert_eq!(metered_wait(Some(&young), Some("KB5143579"), T0 + 3 * DAY - 1), MeteredWait::Hold { since: T0, record: None });
        // 3 days or older: runs.
        assert_eq!(metered_wait(Some(&young), Some("KB5143579"), T0 + 3 * DAY), MeteredWait::Run);
        assert_eq!(metered_wait(Some(&young), Some("KB5143579"), T0 + 30 * DAY), MeteredWait::Run);
    }

    #[test]
    fn another_update_or_a_stamp_from_the_future_starts_the_metered_wait_again() {
        let old = since(Some("KB5143579"), T0);
        let later = T0 + 10 * DAY;
        assert_eq!(metered_wait(Some(&old), Some("KB5150000"), later), MeteredWait::Hold { since: later, record: Some(since(Some("KB5150000"), later)) });
        // A record with a KB against a failure with none (and the reverse) is another update too.
        assert!(matches!(metered_wait(Some(&old), None, later), MeteredWait::Hold { record: Some(_), .. }));
        assert!(matches!(metered_wait(Some(&since(None, T0)), Some("KB5143579"), later), MeteredWait::Hold { record: Some(_), .. }));
        assert_eq!(metered_wait(Some(&since(None, T0)), None, later), MeteredWait::Run);
        // Written while the clock was ahead: not trusted.
        assert!(matches!(metered_wait(Some(&since(Some("KB5143579"), T0 + 5 * DAY)), Some("KB5143579"), T0), MeteredWait::Hold { since, record: Some(_) } if since == T0));
    }

    #[test]
    fn the_metered_reason_says_the_wait_and_when_it_began() {
        let words = metered_words(1_797_292_800);
        assert_eq!(words, "the connection is metered. It runs on the metered connection once it has waited 3 days (since 2026-12-15)");
    }

    #[test]
    fn the_metered_record_reads_back() {
        let record = since(Some("KB5143579"), T0);
        assert_eq!(serde_json::from_str::<MeteredSince>(&serde_json::to_string(&record).unwrap()).unwrap(), record);
    }

    /// The battery and the disk are not the metered line's to lift: they come from `repair_blocked_reason` first, so
    /// `RealSteps::blocked` never reaches the metered decision for them, and a scripted block still stops the ladder.
    #[test]
    fn a_low_battery_still_blocks_whatever_the_metered_record_says() {
        let mut steps = Scripted::new(vec![true], true, Some(false));
        steps.blocked = Some("the PC is on a low battery".to_string());
        assert!(ladder(&mut steps).is_err());
        assert!(steps.calls.is_empty());
        assert_eq!(metered_wait(Some(&since(Some("KB5132061"), T0)), Some("KB5132061"), T0 + 4 * DAY), MeteredWait::Run);
    }

    #[test]
    fn the_short_of_space_marker_holds_the_bytes_or_nothing() {
        assert_eq!(marker_bytes(""), None);
        assert_eq!(marker_bytes("17179869184"), Some(17_179_869_184));
        assert_eq!(marker_bytes(" 17179869184\r\n"), Some(17_179_869_184));
        assert_eq!(marker_bytes("not a number"), None);
    }

    /// The package step carries the figure it needed, which the marker keeps for `disk_cleanup`.
    #[test]
    fn the_space_error_carries_what_the_package_needed() {
        let err = check_free_space(Some(4_730_812_571), Some(1 << 30)).unwrap_err();
        let needed = err.chain().find_map(|cause| cause.downcast_ref::<NotEnoughSpace>()).map(NotEnoughSpace::needed);
        assert_eq!(needed, Some(4_730_812_571 * (UNPACK_FACTOR + 1) + FREE_HEADROOM_BYTES));
        let kept = check_unpack_space(4_730_812_571, Some(1 << 30)).unwrap_err();
        assert_eq!(kept.chain().find_map(|cause| cause.downcast_ref::<NotEnoughSpace>()).map(NotEnoughSpace::needed), Some(4_730_812_571 * UNPACK_FACTOR + FREE_HEADROOM_BYTES));
    }

    /// Roman's review of IP-1210: the clean-up leaves DISM running on purpose, and a DISM that was busy proves nothing about the
    /// store. The ladder ends this attempt: no package, no NEEDS_REPAIR, no give-up, no interruption count.
    #[test]
    fn a_busy_dism_ends_the_attempt_without_escalating() {
        let mut steps = Scripted::new(vec![false, true], false, Some(true));
        steps.dism_busy = true;

        let err = ladder(&mut steps).unwrap_err();

        let text = format!("{err:#}");
        assert!(text.starts_with(REPAIR_BLOCKED) && text.contains("another DISM"), "{text}");
        assert!(!text.contains(NEEDS_REPAIR) && !text.contains("0x800F081F") && !text.contains("0x800f081f"), "{text}");
        assert!(!crate::repair_install::is_servicing_broken(&text), "{text}");
        assert_eq!(steps.calls, vec!["install", "dism"], "no package step, no install after DISM");
        assert!(!steps.remembered && steps.interrupted_now.is_none() && !steps.forgot);
    }

    #[test]
    fn each_reason_a_repair_waits_is_said_in_words() {
        use crate::update_download::Blocked;
        assert!(blocked_words(Blocked::LowDisk).contains("free"));
        assert!(blocked_words(Blocked::LowBattery).contains("battery"));
        assert!(blocked_words(Blocked::Metered).contains("metered"));
    }

    #[test]
    fn the_metered_and_wusa_answers_are_read_from_what_powershell_printed() {
        assert!(printed("metered\r\n", "metered"));
        assert!(!printed("", "metered"));
        assert!(!printed("Unrestricted", "metered"));
        assert!(printed("yes", "yes") && !printed("no", "yes"));
    }

    /// A real catalog answer (30 Nov 2026) listed this package for KB5132061 on x64, and the old 4 GiB cap refused it.
    #[test]
    fn the_size_cap_allows_the_largest_package_seen() {
        const LARGEST_SEEN: u64 = 4_730_812_571;
        assert!(MAX_PACKAGE_BYTES > LARGEST_SEEN);
        assert!(check_length(Some(LARGEST_SEEN), MAX_PACKAGE_BYTES).is_ok());
        assert!(check_length(Some(MAX_PACKAGE_BYTES + 1), MAX_PACKAGE_BYTES).is_err());
        // About 1 MB/s over the whole transfer.
        assert!(DOWNLOAD_TIMEOUT.as_secs() >= LARGEST_SEEN / 1_000_000);
    }

    /// The whole of step 3 has to fit inside what the tray and the self-update helper wait for.
    #[test]
    fn the_ladder_fits_inside_what_callers_wait() {
        assert!(os_update::PROMPTED_INSTALL_WORST_CASE > MSU_STEP_WORST_CASE + Duration::from_secs((4 * 60 + 45) * 60));
    }

    fn temp_dir(name: &str) -> PathBuf {
        let dir = std::env::temp_dir().join(format!("kintsugi-update-repair-{name}-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();
        dir
    }

    /// A package an earlier attempt downloaded and that still has the catalog's hash is used again, not downloaded again
    /// (IP-1182, Roman's review).
    #[test]
    fn a_checked_package_from_an_earlier_attempt_is_used_again() {
        let dir = temp_dir("reuse");
        let path = dir.join(package_file_name("abc+/="));
        let mut downloads = 0;
        let fetch = |part: &Path| -> Result<()> {
            std::fs::write(part, b"package")?;
            Ok(())
        };
        let first = cached_or_fetched(&path, "hash-of-package", |_| Ok("hash-of-package".into()), |_| Ok(()), |p| {
            downloads += 1;
            fetch(p)
        });
        assert_eq!(first.unwrap(), false, "downloaded the first time");
        let second = cached_or_fetched(&path, "hash-of-package", |_| Ok("hash-of-package".into()), |_| Ok(()), |_| {
            downloads += 1;
            Ok(())
        });
        assert_eq!(second.unwrap(), true, "used again the second time");
        assert_eq!(downloads, 1);
        let _ = std::fs::remove_dir_all(&dir);
    }

    /// The kept file is hashed again: one that no longer matches is downloaded afresh, and a download that does not match is
    /// deleted rather than kept.
    #[test]
    fn a_kept_package_that_no_longer_matches_is_downloaded_again_and_a_bad_download_is_not_kept() {
        let dir = temp_dir("mismatch");
        let path = dir.join(package_file_name("sha"));
        std::fs::write(&path, b"changed").unwrap();
        let hash = |p: &Path| -> Result<String> { Ok(String::from_utf8(std::fs::read(p)?)?) };
        let reused = cached_or_fetched(&path, "good", hash, |_| Ok(()), |part| Ok(std::fs::write(part, b"good")?)).unwrap();
        assert!(!reused, "a file that no longer matches is not used");
        assert_eq!(std::fs::read(&path).unwrap(), b"good");

        let other = dir.join(package_file_name("other"));
        assert!(cached_or_fetched(&other, "good", hash, |_| Ok(()), |part| Ok(std::fs::write(part, b"bad")?)).is_err());
        assert!(!other.exists() && !other.with_extension("part").exists(), "nothing unchecked is left behind");
        let _ = std::fs::remove_dir_all(&dir);
    }

    /// A reuse skips the download, not the space check (IP-1182 review): with too little room to unpack it is NotEnoughSpace,
    /// which the ladder and the package-instead path answer with REPAIR_BLOCKED, not a failed repair.
    #[test]
    fn a_kept_package_is_not_used_again_without_room_to_unpack_it() {
        let dir = temp_dir("room");
        let path = dir.join(package_file_name("kept"));
        std::fs::write(&path, b"package").unwrap();
        let mut downloaded = false;
        let err = cached_or_fetched(&path, "h", |_| Ok("h".into()), |length| check_unpack_space(length, Some(FREE_HEADROOM_BYTES)), |_| {
            downloaded = true;
            Ok(())
        })
        .unwrap_err();
        assert!(err.chain().any(|cause| cause.is::<NotEnoughSpace>()), "not enough space, so REPAIR_BLOCKED");
        assert!(!downloaded, "nothing downloaded either");
        assert!(check_unpack_space(1 << 30, Some((1 << 30) * UNPACK_FACTOR + FREE_HEADROOM_BYTES)).is_ok());
        assert!(check_unpack_space(1 << 30, None).is_ok(), "a failed reading passes, as for a download");
        let _ = std::fs::remove_dir_all(&dir);
    }

    /// Kept packages never hold a PC under the floor that blocks the attempt that would use them (IP-1182 review): a low-disk
    /// block frees them, a battery or metered block keeps them, and the hourly tidy takes all of them under the floor and
    /// the week-old ones otherwise.
    #[test]
    fn a_low_disk_block_and_the_hourly_tidy_free_kept_packages() {
        use crate::update_download::{Blocked, MIN_FREE_BYTES};
        let mut freed = false;
        on_block(Blocked::LowDisk, || freed = true);
        assert!(freed, "a low disk frees the kept packages");
        for reason in [Blocked::LowBattery, Blocked::Metered] {
            let mut freed = false;
            on_block(reason, || freed = true);
            assert!(!freed, "only a low disk frees them");
        }

        let now = std::time::SystemTime::now();
        let fresh = (PathBuf::from("fresh.msu"), now);
        let old = (PathBuf::from("old.msu"), now - Duration::from_secs(KEEP_PACKAGE_SECS + 60));
        let files = [fresh.clone(), old.clone()];
        assert_eq!(packages_to_discard(&files, Some(MIN_FREE_BYTES - 1), now), vec![fresh.0.clone(), old.0.clone()], "under the floor, all go");
        assert_eq!(packages_to_discard(&files, Some(MIN_FREE_BYTES * 2), now), vec![old.0.clone()], "otherwise only the week-old one");
        assert_eq!(packages_to_discard(&files, None, now), vec![old.0], "a failed reading keeps the fresh one");
    }

    #[test]
    fn a_package_file_name_is_safe_and_a_week_old_package_goes() {
        let name = package_file_name("Ab+/c9==");
        assert_eq!(name, "package-Ab-_c9.msu");
        assert!(name.chars().all(|c| c.is_ascii_alphanumeric() || "-_.".contains(c)), "safe in check_signature's quotes");
        let now = std::time::SystemTime::now();
        assert!(!package_expired(now - Duration::from_secs(KEEP_PACKAGE_SECS - 60), now));
        assert!(package_expired(now - Duration::from_secs(KEEP_PACKAGE_SECS + 60), now));
    }

    /// Each call takes the next scripted answer; `None` is a failure.
    struct Scripted {
        /// When set, `msu` fails for lack of disk space, as `check_free_space` does.
        msu_no_room: bool,
        /// `dism` finds another DISM still running.
        dism_busy: bool,
        installs: Vec<bool>,
        dism_ok: bool,
        msu: Option<bool>,
        calls: Vec<&'static str>,
        /// What `recently_gave_up` answers, and what `gave_up` and `recovered` did.
        gave_up_ago: Option<String>,
        remembered: bool,
        forgot: bool,
        /// What `blocked` answers: why repair work must wait, if it must.
        blocked: Option<String>,
        /// The call (its index in `calls`) that is cut short, and with what error.
        cut_short: Option<(usize, anyhow::Error)>,
        /// What `interruptions` answers, and the count and resume rung `interrupted` was told.
        interrupted_before: u32,
        resume_before: Rung,
        interrupted_now: Option<u32>,
        resume_now: Option<Rung>,
    }

    impl Scripted {
        fn new(installs: Vec<bool>, dism_ok: bool, msu: Option<bool>) -> Scripted {
            Scripted {
                msu_no_room: false,
                dism_busy: false,
                installs,
                dism_ok,
                msu,
                calls: vec![],
                gave_up_ago: None,
                remembered: false,
                forgot: false,
                blocked: None,
                cut_short: None,
                interrupted_before: 0,
                resume_before: Rung::SecondInstall,
                interrupted_now: None,
                resume_now: None,
            }
        }

        /// Records the call, and hands back its error when it is the one cut short.
        fn call(&mut self, name: &'static str) -> Option<anyhow::Error> {
            self.calls.push(name);
            match self.cut_short.take() {
                Some((at, err)) if at == self.calls.len() - 1 => Some(err),
                other => {
                    self.cut_short = other;
                    None
                }
            }
        }
    }

    impl Steps for Scripted {
        fn install(&mut self) -> Result<os_update::InstallOutcome> {
            if let Some(err) = self.call("install") {
                return Err(err);
            }
            if self.installs.remove(0) { Ok(os_update::InstallOutcome { reboot_required: false }) } else { Err(anyhow!("0x800F081F again")) }
        }
        fn dism(&mut self) -> Result<()> {
            if let Some(err) = self.call("dism") {
                return Err(err);
            }
            if self.dism_busy {
                return Err(anyhow::Error::new(DismBusy));
            }
            if self.dism_ok { Ok(()) } else { Err(anyhow!("DISM exit code 0x800F081F")) }
        }
        fn msu(&mut self, _: &StoreFailure) -> Result<bool> {
            if let Some(err) = self.call("msu") {
                return Err(err);
            }
            if self.msu_no_room {
                return Err(anyhow::Error::from(NotEnoughSpace("the package is 4730812571 bytes and needs 21 free on the system drive, which has 12".into(), 21)).context("the download did not start"));
            }
            self.msu.ok_or_else(|| anyhow!("no standalone package"))
        }
        fn recently_gave_up(&mut self, _: &StoreFailure) -> Option<String> {
            self.gave_up_ago.clone()
        }
        fn blocked(&mut self, _: &StoreFailure) -> Option<String> {
            self.blocked.clone()
        }
        fn gave_up(&mut self, _: &StoreFailure) {
            self.remembered = true;
        }
        fn recovered(&mut self) {
            self.forgot = true;
        }
        fn interruptions(&mut self, _: &StoreFailure) -> (u32, Rung) {
            (self.interrupted_before, self.resume_before)
        }
        fn interrupted(&mut self, _: &StoreFailure, count: u32, resume: Rung) {
            self.interrupted_now = Some(count);
            self.resume_now = Some(resume);
        }
    }

    /// What the install script printed for KB5143579 on a PC nobody was signed in to, in December 2026 (IP-1182).
    const NO_USER: &str = "the Windows Update install exited with exit code: 1: download result code 4, 0x80246016: 2026-12 Cumulative Update for Windows 11 (KB5143579)\nfailed 1 of 1 update(s)";

    #[test]
    fn a_download_refused_for_no_signed_in_user_is_recognised_with_its_kb() {
        let refused = no_user_download(NO_USER).expect("recognised");
        assert_eq!(refused.hresult, "0x80246016");
        assert_eq!(refused.kb.as_deref(), Some("KB5143579"));
        assert!(store_failure(NO_USER).is_none(), "not a damaged store: the ladder is not for it");
        assert!(no_user_download(FAILURE).is_none());
    }

    /// The package goes round the download manager that refused, then one install takes the rest of the batch. None of the
    /// ladder's other steps run and nothing is remembered.
    #[test]
    fn a_refused_download_installs_the_standalone_package_instead() {
        let mut steps = Scripted::new(vec![true], true, Some(true));
        let (outcome, fixed) = install_package_instead(anyhow!("{NO_USER}"), &no_user_download(NO_USER).unwrap(), &mut steps).unwrap();
        assert!(fixed.contains("standalone package"));
        assert!(outcome.reboot_required, "wusa asked for a restart");
        assert_eq!(steps.calls, ["msu", "install"]);
        assert!(!steps.remembered && !steps.forgot && steps.interrupted_now.is_none());
    }

    #[test]
    fn a_package_that_fails_leaves_the_code_in_the_failure_and_says_what_was_tried() {
        let mut steps = Scripted::new(vec![], true, None);
        let err = install_package_instead(anyhow!("{NO_USER}"), &no_user_download(NO_USER).unwrap(), &mut steps).unwrap_err();
        let text = format!("{err:#}");
        assert!(text.starts_with(PACKAGE_INSTEAD_FAILED), "{text}");
        assert!(text.contains("0x80246016"), "the server still sees the code: {text}");
        assert!(!text.contains(NEEDS_REPAIR), "{text}");
        assert_eq!(steps.calls, ["msu"]);
    }

    #[test]
    fn a_restart_wusa_asked_for_survives_the_install_after_it_failing() {
        let mut steps = Scripted::new(vec![false], true, Some(true));
        let err = install_package_instead(anyhow!("{NO_USER}"), &no_user_download(NO_USER).unwrap(), &mut steps).unwrap_err();
        assert!(os_update::failure_needs_restart(&err), "{err:#}");
    }

    /// A battery, a metered line or a full disk waits, and with no KB there is no package to look for: the failure goes
    /// to the server as it was, and nothing runs.
    #[test]
    fn a_blocked_host_or_a_failure_with_no_kb_tries_nothing() {
        let mut blocked = Scripted::new(vec![], true, Some(false));
        blocked.blocked = Some("it is on battery".into());
        let err = install_package_instead(anyhow!("{NO_USER}"), &no_user_download(NO_USER).unwrap(), &mut blocked).unwrap_err();
        assert_eq!(format!("{err:#}"), NO_USER);
        assert!(blocked.calls.is_empty());

        let mut no_kb = Scripted::new(vec![], true, Some(false));
        let refused = StoreFailure { kb: None, ..no_user_download(NO_USER).unwrap() };
        install_package_instead(anyhow!("x"), &refused, &mut no_kb).unwrap_err();
        assert!(no_kb.calls.is_empty());
    }

    fn ladder(steps: &mut Scripted) -> Result<(os_update::InstallOutcome, &'static str)> {
        run_ladder(anyhow!("{FAILURE}"), &store(), steps)
    }

    #[test]
    fn a_failure_the_second_install_gets_through_is_fixed_at_step_one() {
        let mut steps = Scripted::new(vec![true], true, Some(false));
        let (_, fixed) = ladder(&mut steps).unwrap();
        assert_eq!(fixed, "a second install");
        assert_eq!(steps.calls, ["install"]);
    }

    #[test]
    fn a_failure_that_needs_dism_is_fixed_at_step_two() {
        let mut steps = Scripted::new(vec![false, true], true, Some(false));
        let (_, fixed) = ladder(&mut steps).unwrap();
        assert_eq!(fixed, "DISM /RestoreHealth");
        assert_eq!(steps.calls, ["install", "dism", "install"]);
    }

    #[test]
    fn a_failure_that_needs_the_package_is_fixed_at_step_three_and_keeps_its_restart() {
        let mut steps = Scripted::new(vec![false, false, true], true, Some(true));
        let (outcome, fixed) = ladder(&mut steps).unwrap();
        assert!(fixed.contains("standalone package"));
        assert!(outcome.reboot_required, "wusa asked for a restart");
        assert_eq!(steps.calls, ["install", "dism", "install", "msu", "install"]);
    }

    #[test]
    fn dism_failing_to_run_does_not_stop_the_package_step() {
        let mut steps = Scripted::new(vec![false, true], false, Some(false));
        let (_, fixed) = ladder(&mut steps).unwrap();
        assert!(fixed.contains("standalone package"));
        assert_eq!(steps.calls, ["install", "dism", "msu", "install"]);
    }

    #[test]
    fn when_every_step_fails_the_host_needs_repair_with_the_kb_and_the_code() {
        let mut steps = Scripted::new(vec![false, false], true, None);
        let err = ladder(&mut steps).unwrap_err();
        let text = format!("{err:#}");
        assert!(text.starts_with("NEEDS_REPAIR: KB5132061, 0x800F081F"), "{text}");
        assert!(text.contains("in-place repair install"));
        // The original failure is still in it, so the server's code markers still match.
        assert!(text.contains("install result code 4, 0x800F081F"));
    }

    #[test]
    fn with_no_kb_the_package_step_is_skipped_and_the_host_needs_repair() {
        let mut steps = Scripted::new(vec![false, false], true, Some(false));
        let no_kb = StoreFailure { kb: None, title: None, ..store() };
        let err = run_ladder(anyhow!("x"), &no_kb, &mut steps).unwrap_err();
        assert!(format!("{err:#}").starts_with("NEEDS_REPAIR: 0x800F081F"));
        assert_eq!(steps.calls, ["install", "dism", "install"]);
    }

    #[test]
    fn a_fix_is_remembered_as_a_recovery_and_a_give_up_is_remembered_too() {
        let mut fixed = Scripted::new(vec![false, true], true, Some(false));
        ladder(&mut fixed).unwrap();
        assert!(fixed.forgot && !fixed.remembered);

        let mut failed = Scripted::new(vec![false, false], true, None);
        ladder(&mut failed).unwrap_err();
        assert!(failed.remembered && !failed.forgot);
    }

    /// The same update failing the same way, after the ladder gave up on it a day ago, does not repeat DISM and the
    /// downloads. The failure still says NEEDS_REPAIR, so the server's explanation and the in-place repair install keep their cue.
    #[test]
    fn a_recent_give_up_for_the_same_update_skips_the_ladder_but_still_says_needs_repair() {
        let mut steps = Scripted::new(vec![], true, Some(true));
        steps.gave_up_ago = Some("a day ago".to_string());
        let err = ladder(&mut steps).unwrap_err();
        let text = format!("{err:#}");
        assert!(steps.calls.is_empty(), "no install, no DISM, no download: {:?}", steps.calls);
        assert!(text.starts_with("NEEDS_REPAIR: KB5132061, 0x800F081F"), "{text}");
        assert!(text.contains("a day ago") && text.contains("3 days"), "{text}");
        assert!(text.contains("install result code 4, 0x800F081F"), "the original failure is still in it");
        assert!(!steps.remembered, "skipping must not move the clock forward, or the ladder would never run again");
    }

    #[test]
    fn a_give_up_is_for_one_update_and_one_code_and_for_three_days() {
        let saved = GaveUp { kb: Some("KB5132061".into()), hresult: "0x800F081F".into(), at: Some(1_000_000), interrupted: 0, resume: Rung::SecondInstall };
        assert!(saved.matches(&store()));
        assert!(!saved.matches(&StoreFailure { kb: Some("KB5132062".into()), ..store() }), "a newer update starts afresh");
        assert!(!saved.matches(&StoreFailure { hresult: "0x80073712".into(), ..store() }), "another code starts afresh");
        assert_eq!(saved.ago(1_000_000 + 600).as_deref(), Some("less than an hour ago"));
        assert_eq!(saved.ago(1_000_000 + 5 * 3600).as_deref(), Some("5 hours ago"));
        assert_eq!(saved.ago(1_000_000 + 2 * 86_400 + 5).as_deref(), Some("2 days ago"));
        assert_eq!(saved.ago(1_000_000 + GIVE_UP_FOR_SECS), None, "three days is over");
        assert_eq!(saved.ago(999_000), None, "a stamp from a clock that was ahead counts as expired");
        let text = serde_json::to_string(&saved).unwrap();
        assert_eq!(serde_json::from_str::<GaveUp>(&text).unwrap(), saved);
        // What an older agent wrote is still a give-up, and an interrupted run's record is not one.
        let old = serde_json::from_str::<GaveUp>(r#"{"kb":"KB5132061","hresult":"0x800F081F","at":1000000}"#).unwrap();
        assert_eq!(old, saved);
        let interrupted = GaveUp { at: None, interrupted: 2, ..saved };
        assert_eq!(interrupted.ago(1_000_000 + 600), None);
        assert_eq!(serde_json::from_str::<GaveUp>(&serde_json::to_string(&interrupted).unwrap()).unwrap(), interrupted);
    }

    /// What `os_update::run_within` returns when it kills PowerShell at a step's deadline.
    fn deadline() -> anyhow::Error {
        std::io::Error::new(std::io::ErrorKind::TimedOut, "powershell did not finish in time").into()
    }

    /// A real connection error from reqwest, as the catalog or the download gives one when the PC has lost its network: a
    /// port on this PC that nothing listens on.
    fn no_network() -> anyhow::Error {
        anyhow::Error::from(connect_error()).context("the download did not start")
    }

    fn connect_error() -> reqwest::Error {
        let port = std::net::TcpListener::bind("127.0.0.1:0").unwrap().local_addr().unwrap().port();
        let err = reqwest::blocking::Client::new().get(format!("http://127.0.0.1:{port}/")).send().unwrap_err();
        assert!(err.is_connect(), "{err:#}");
        err
    }

    /// What the field showed: a download cut off at its 90 minutes after 581287704 bytes.
    fn download_deadline() -> anyhow::Error {
        anyhow::Error::from(TookTooLong(581_287_704)).context("the download did not finish")
    }

    #[test]
    fn a_step_cut_short_by_its_deadline_or_the_network_is_told_from_one_that_failed() {
        assert!(interrupted(&deadline()));
        assert!(interrupted(&deadline().context("an earlier package installed")));
        assert!(interrupted(&no_network()));
        assert!(interrupted(&download_deadline()));
        // A stalled read: reqwest's blocking body returns its error inside an io::Error.
        assert!(interrupted(&anyhow::Error::from(std::io::Error::new(std::io::ErrorKind::Other, connect_error()))));
        assert!(interrupted(&anyhow::Error::from(std::io::Error::from(std::io::ErrorKind::ConnectionReset))));

        assert!(!interrupted(&anyhow!("DISM exit code 0x800F081F")));
        assert!(!interrupted(&anyhow!("wusa exited with 1 (0x00000001)")));
        assert!(!interrupted(&anyhow!("the package's signature is not a valid Microsoft one")));
        assert!(!interrupted(&anyhow::Error::from(std::io::Error::from(std::io::ErrorKind::NotFound))));
    }

    /// A second install, DISM or the standalone package that hit its deadline, or lost the network, stops the ladder for this
    /// run. Four PCs on KB5135566 ended in NEEDS_REPAIR in December 2026 with no step ever finishing, and went on toward an
    /// in-place repair install. Not NEEDS_REPAIR, no give-up, no HRESULT, so `repair_install` does not count it.
    #[test]
    fn an_interrupted_step_stops_the_ladder_without_giving_up() {
        let cases: [(usize, fn() -> anyhow::Error, &[&str], &str, Rung); 6] = [
            (0, deadline, &["install"], "the second install did not finish (powershell did not finish in time)", Rung::Dism),
            (1, deadline, &["install", "dism"], "DISM did not finish", Rung::Package),
            (2, deadline, &["install", "dism", "install"], "the install after DISM did not finish", Rung::Package),
            (3, deadline, &["install", "dism", "install", "msu"], "the standalone package did not finish", Rung::Package),
            (3, no_network, &["install", "dism", "install", "msu"], "the standalone package did not finish (the download did not start", Rung::Package),
            (3, download_deadline, &["install", "dism", "install", "msu"], "after 581287704 bytes", Rung::Package),
        ];
        for (at, error, calls, says, resume) in cases {
            let mut steps = Scripted::new(vec![false, false, false], true, Some(false));
            steps.cut_short = Some((at, error()));

            let text = format!("{:#}", ladder(&mut steps).unwrap_err());

            assert!(text.starts_with(REPAIR_INTERRUPTED), "{text}");
            assert!(text.contains(says) && text.contains("KB5132061") && text.contains("It carries on from"), "{text}");
            assert!(!text.contains(NEEDS_REPAIR), "{text}");
            assert!(!text.to_ascii_lowercase().contains("0x800f081f"), "{text}");
            assert!(!crate::repair_install::is_servicing_broken(&text), "{text}");
            assert_eq!(steps.calls, calls, "nothing after the interrupted step: {text}");
            assert!(!steps.remembered && !steps.forgot, "no give-up: {text}");
            assert_eq!(steps.interrupted_now, Some(1), "{text}");
            assert_eq!(steps.resume_now, Some(resume), "{text}");
        }
    }

    /// A run that starts at `resume` after interruptions, with a step then cut short or not: which calls it made.
    fn resumed(resume: Rung, before: u32, installs: Vec<bool>, msu: Option<bool>) -> Scripted {
        let mut steps = Scripted::new(installs, true, msu);
        steps.interrupted_before = before;
        steps.resume_before = resume;
        steps
    }

    #[test]
    fn a_cut_short_rung_is_where_the_next_run_resumes_after() {
        // Second install cut: DISM next, and the second install is not repeated.
        let mut steps = resumed(Rung::Dism, 1, vec![false, false], Some(false));
        let text = format!("{:#}", ladder(&mut steps).unwrap_err());
        assert_eq!(steps.calls, ["dism", "install", "msu", "install"], "{text}");
        assert!(text.starts_with(NEEDS_REPAIR) && text.contains("the second install was not repeated"), "{text}");
        assert!(!text.contains("DISM was not run again"), "{text}");

        // DISM or the install after it cut: the package next, with no second install and no DISM.
        let mut steps = resumed(Rung::Package, 1, vec![true], Some(false));
        let (_, fixed) = ladder(&mut steps).unwrap();
        assert!(fixed.contains("standalone package"));
        assert_eq!(steps.calls, ["msu", "install"]);

        let mut steps = resumed(Rung::Package, 1, vec![false], Some(false));
        let text = format!("{:#}", ladder(&mut steps).unwrap_err());
        assert!(text.contains("the second install was not repeated") && text.contains("DISM was not run again"), "{text}");
    }

    #[test]
    fn a_cut_short_package_is_tried_again_and_stays_on_the_package_rung() {
        let mut steps = resumed(Rung::Package, 1, vec![], Some(false));
        steps.cut_short = Some((0, download_deadline()));
        let text = format!("{:#}", ladder(&mut steps).unwrap_err());
        assert!(text.starts_with(REPAIR_INTERRUPTED) && text.contains("from the update's standalone package"), "{text}");
        assert_eq!(steps.calls, ["msu"]);
        assert_eq!((steps.interrupted_now, steps.resume_now), (Some(2), Some(Rung::Package)));
    }

    #[test]
    fn the_install_after_the_package_cut_short_resumes_at_the_end() {
        let mut steps = Scripted::new(vec![false, false], true, Some(false));
        steps.cut_short = Some((4, deadline()));
        let text = format!("{:#}", ladder(&mut steps).unwrap_err());
        assert!(text.contains("from the end of the repair steps"), "{text}");
        assert_eq!(steps.resume_now, Some(Rung::Done));

        // The next run goes straight to NEEDS_REPAIR with gave_up, and runs nothing.
        let mut next = resumed(Rung::Done, 1, vec![], Some(true));
        let text = format!("{:#}", ladder(&mut next).unwrap_err());
        assert!(next.calls.is_empty(), "{:?}", next.calls);
        assert!(text.starts_with(NEEDS_REPAIR) && text.contains("the install after the standalone package was cut short last run"), "{text}");
        assert!(!text.contains("the second install was not repeated") && !text.contains("DISM was not run again"), "{text}");
        assert!(next.remembered);
    }

    #[test]
    fn with_no_kb_a_cut_short_dism_resumes_at_the_end_and_then_needs_repair() {
        let no_kb = StoreFailure { kb: None, title: None, ..store() };
        let mut steps = Scripted::new(vec![false], true, None);
        steps.cut_short = Some((1, deadline()));
        let err = run_ladder(anyhow!("x"), &no_kb, &mut steps).unwrap_err();
        assert!(format!("{err:#}").contains("from the end of the repair steps"), "{err:#}");
        assert_eq!(steps.resume_now, Some(Rung::Done));

        let mut next = resumed(Rung::Done, 1, vec![], None);
        let err = run_ladder(anyhow!("x"), &no_kb, &mut next).unwrap_err();
        let text = format!("{err:#}");
        assert!(text.starts_with(NEEDS_REPAIR), "{text}");
        assert!(text.contains("DISM, or the install after it, was cut short last run") && text.contains("no KB number in the failure"), "{text}");
        assert!(!text.contains("standalone package was cut short") && !text.contains("the second install was not repeated"), "{text}");
        assert!(next.calls.is_empty() && next.remembered);
    }

    #[test]
    fn the_third_interrupted_run_carries_on_from_the_resume_point() {
        let mut steps = resumed(Rung::Package, INTERRUPTED_RUNS_STOPPED, vec![false], Some(false));
        steps.cut_short = Some((0, deadline()));
        let text = format!("{:#}", ladder(&mut steps).unwrap_err());
        assert!(text.starts_with(NEEDS_REPAIR), "{text}");
        assert_eq!(steps.calls, ["msu"], "no second install and no DISM, even on the carry-on run");
        assert!(steps.remembered && steps.interrupted_now.is_none());
    }

    /// The count and the resume point are the KB's: a code that moved between installs does not send the ladder back to the
    /// top, another KB does, and the give-up still needs the code.
    #[test]
    fn the_same_kb_with_another_code_is_the_same_update_for_the_resume_point_only() {
        let saved = GaveUp { kb: Some("KB5132061".into()), hresult: "0x800F081F".into(), at: None, interrupted: 1, resume: Rung::Package };
        let other_code = StoreFailure { hresult: "0x800F0993".into(), ..store() };
        assert!(saved.same_update(&other_code));
        assert!(!saved.matches(&other_code), "the give-up keeps KB and code");
        assert!(!saved.same_update(&StoreFailure { kb: Some("KB5132062".into()), ..store() }), "another KB starts from the top");
        let no_kb = GaveUp { kb: None, ..saved.clone() };
        let none = StoreFailure { kb: None, title: None, ..store() };
        assert!(no_kb.same_update(&none));
        assert!(!no_kb.same_update(&StoreFailure { hresult: "0x800F0993".into(), ..none }), "no KB: the code must match too");
    }

    #[test]
    fn a_record_without_resume_loads_as_the_top() {
        let old = serde_json::from_str::<GaveUp>(r#"{"kb":"KB5132061","hresult":"0x800F081F","at":null,"interrupted":2}"#).unwrap();
        assert_eq!(old.resume, Rung::SecondInstall);
        let saved = GaveUp { resume: Rung::Dism, ..old };
        let text = serde_json::to_string(&saved).unwrap();
        assert!(text.contains(r#""resume":"dism""#), "{text}");
        assert_eq!(serde_json::from_str::<GaveUp>(&text).unwrap(), saved);
        assert!(Rung::SecondInstall < Rung::Dism && Rung::Dism < Rung::Package && Rung::Package < Rung::Done);
    }

    #[test]
    fn a_catalog_with_no_row_yet_is_cut_short_and_two_rows_are_a_failure() {
        // Listed for 24H2 and 25H2 only; this PC is on 26H2 (build 26300), so the release narrowing leaves nothing.
        let other_release = catalog_rows(&[
            "2026-12 Cumulative Update for Windows 11 Version 24H2 for x64-based Systems (KB5143579) (26100.9999)",
            "2026-12 Cumulative Update for Windows 11, version 25H2 for x64-based Systems (KB5143579) (26200.9999)",
        ]);
        let kb = "KB5143579";
        let big = Target { build: 26300, ..X64_25H2 };
        assert!(matching_updates(&other_release, kb, big).is_empty(), "no row for this PC's release");
        assert_eq!(pick_update(&other_release, kb, big), None);
        assert!(interrupted(&anyhow::Error::from(NotListedYet).context("the package step")));
        assert!(!interrupted(&anyhow!("the catalog lists more than one matching update")));

        let two = catalog_rows(&[
            "2026-12 Cumulative Update for Windows 11, version 25H2 for x64-based Systems (KB5143579) (26200.10251)",
            "2026-12 Cumulative Update for Windows 11, version 25H2 for x64-based Systems (KB5143579) (26200.10251) again",
        ]);
        assert_eq!(matching_updates(&two, kb, X64_25H2).len(), 2);
        assert_eq!(pick_update(&two, kb, X64_25H2), None);
        let listed = catalog_rows(&["2026-12 Cumulative Update for Windows 11, version 25H2 for x64-based Systems (KB5143579) (26200.10251)"]);
        assert_eq!(matching_updates(&listed, kb, X64_25H2), [listed[0].0.as_str()]);
    }

    /// wusa installed the package and asked for a restart, then the install after it ran out of time: the restart still reaches
    /// the caller.
    #[test]
    fn an_interrupted_install_after_the_package_keeps_its_restart() {
        let mut steps = Scripted::new(vec![false, false], true, Some(true));
        steps.cut_short = Some((4, deadline()));
        let err = ladder(&mut steps).unwrap_err();
        assert!(format!("{err:#}").starts_with(REPAIR_INTERRUPTED), "{err:#}");
        assert!(os_update::failure_needs_restart(&err), "{err:#}");
    }

    #[test]
    fn the_second_interrupted_run_in_a_row_still_stops_and_counts() {
        let mut steps = Scripted::new(vec![false], true, Some(false));
        steps.interrupted_before = 1;
        steps.cut_short = Some((1, deadline()));
        assert!(format!("{:#}", ladder(&mut steps).unwrap_err()).starts_with(REPAIR_INTERRUPTED));
        assert_eq!(steps.interrupted_now, Some(2));
    }

    /// The third interrupted run in a row behaves as before the change: the step counts as failed, the ladder goes on, and it
    /// can end in NEEDS_REPAIR, so a PC that sleeps through DISM every night still reaches the end.
    #[test]
    fn the_third_interrupted_run_in_a_row_carries_on_as_before() {
        let mut steps = Scripted::new(vec![false, false], true, None);
        steps.interrupted_before = INTERRUPTED_RUNS_STOPPED;
        steps.cut_short = Some((1, deadline()));

        let text = format!("{:#}", ladder(&mut steps).unwrap_err());

        assert!(text.starts_with(NEEDS_REPAIR), "{text}");
        assert!(text.contains("DISM did not finish (powershell did not finish in time)"), "{text}");
        assert_eq!(steps.calls, ["install", "dism", "msu"]);
        assert!(steps.remembered);
        assert_eq!(steps.interrupted_now, None);
    }

    /// A step that finished and failed is still a failed repair, as before: NEEDS_REPAIR, remembered, no interruption counted.
    #[test]
    fn steps_that_finished_and_failed_still_end_in_needs_repair() {
        let mut steps = Scripted::new(vec![false, false], false, None);
        let text = format!("{:#}", ladder(&mut steps).unwrap_err());
        assert!(text.starts_with(NEEDS_REPAIR), "{text}");
        assert!(steps.remembered);
        assert_eq!(steps.interrupted_now, None);
    }

    /// wusa said 3010 (installed, restart wanted), then the install failed again: the restart must not be lost with the
    /// failure, which is how `os_update::failure_needs_restart` finds it.
    #[test]
    fn a_restart_wusa_asked_for_survives_a_failure_after_it() {
        let mut steps = Scripted::new(vec![false, false, false], true, Some(true));
        let err = ladder(&mut steps).unwrap_err();
        assert!(os_update::failure_needs_restart(&err), "{err:#}");
        assert!(format!("{err:#}").starts_with("NEEDS_REPAIR"));

        let mut steps = Scripted::new(vec![false, false, false], true, Some(false));
        let err = ladder(&mut steps).unwrap_err();
        assert!(!os_update::failure_needs_restart(&err), "no restart was asked for, none is claimed");
    }

    fn file(name: &str) -> CatalogFile {
        CatalogFile { url: format!("https://catalog.sf.dl.delivery.mp.microsoft.com/filestreamingservice/files/{name}"), sha256: "x".into() }
    }

    const CHECKPOINT: &str = "windows11.0-kb5043080-x64_a1.msu";
    const MAIN: &str = "windows11.0-kb5132061-x64_b2.msu";

    #[test]
    fn the_checkpoint_goes_first_whichever_order_the_catalog_answers_in() {
        for names in [[CHECKPOINT, MAIN], [MAIN, CHECKPOINT]] {
            let ordered = in_install_order(names.iter().map(|n| file(n)).collect());
            assert_eq!(ordered, vec![file(CHECKPOINT), file(MAIN)], "from {names:?}");
        }
        assert_eq!(in_install_order(vec![file("odd.msu"), file(MAIN)]), vec![file(MAIN), file("odd.msu")], "no KB in the name goes last");
    }

    #[test]
    fn wusa_not_applicable_is_success_for_that_file_and_other_codes_still_fail() {
        assert_eq!(WUSA_NOT_APPLICABLE as u32, 2_149_842_967);
        for ok in [0, 2_359_302, WUSA_NOT_APPLICABLE] {
            assert!(!msu_result(ok).unwrap(), "{ok}");
        }
        assert!(msu_result(3010).unwrap());
        assert!(msu_result(0x8024_0016_u32 as i32).is_err());
        assert!(msu_result(1).is_err());
    }

    /// The HP: the checkpoint is not applicable, the main package installs, in either order the files came.
    #[test]
    fn a_checkpoint_that_is_not_applicable_does_not_stop_the_main_package() {
        for code_of in [|name: &str| if name.contains("5043080") { WUSA_NOT_APPLICABLE } else { 3010 }] {
            for names in [[CHECKPOINT, MAIN], [MAIN, CHECKPOINT]] {
                let paths: Vec<PathBuf> = in_install_order(names.iter().map(|n| file(n)).collect())
                    .iter()
                    .map(|f| PathBuf::from(f.url.rsplit('/').next().unwrap()))
                    .collect();
                let mut seen = Vec::new();
                let restart = install_all(&paths, |p| {
                    seen.push(p.display().to_string());
                    msu_result(code_of(&p.display().to_string()))
                })
                .unwrap();
                assert!(restart, "the main package's 3010 is kept");
                assert_eq!(seen, [CHECKPOINT, MAIN], "checkpoint first, then the main package");
            }
        }
    }

    #[test]
    fn a_restart_from_the_first_package_survives_the_second_failing() {
        let paths = [PathBuf::from("a.msu"), PathBuf::from("b.msu")];
        let err = install_all(&paths, |p| if p.ends_with("a.msu") { Ok(true) } else { anyhow::bail!("wusa exited with 1") }).unwrap_err();
        assert!(os_update::failure_needs_restart(&err), "{err:#}");
        let err = install_all(&paths, |p| if p.ends_with("a.msu") { Ok(false) } else { anyhow::bail!("wusa exited with 1") }).unwrap_err();
        assert!(!os_update::failure_needs_restart(&err), "no restart was asked for, none is claimed");
    }

    /// The ladder's installs are bounded at the 60 minutes the callers' worst case counts, and that is what is passed.
    #[test]
    fn the_ladders_installs_are_bounded_by_what_callers_wait_for() {
        assert_eq!(os_update::LADDER_INSTALL_BUDGET, Duration::from_secs(60 * 60));
        assert!(os_update::PROMPTED_INSTALL_WORST_CASE >= 4 * os_update::LADDER_INSTALL_BUDGET + Duration::from_secs(45 * 60) + MSU_STEP_WORST_CASE);
    }
}
