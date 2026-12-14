//! The repair ladder's maker BIOS step (`maker-bios`, the server's `DeviceRepairLadder` step 2): an HP's newest BIOS
//! from Kintsugi's own signed copy of HP's SoftPaq, for an unstable PC whose BIOS is behind and Windows Update has not
//! offered the new one yet. Decided by Shane on 2 Dec 2026: automatic once a release is 14 days old, HP only, and only
//! for a device on the ladder. **No HP tool is installed or run**: the SoftPaq carries HP's own flasher,
//! `HpFirmwareUpdRec64.exe`, which is what a person double-clicking the SoftPaq would run.
//!
//! **What is checked before anything runs.** The offer comes from Kintsugi over this host's certificate
//! (`MakerBiosController.cs`). The package must be for this PC's own board, carry Kintsugi's signature over
//! `canonical_text` (maker, board, version, SHA-256) against the key pinned at enrolment, hash to that SHA-256, and be a
//! version the PC does not have and has not tried. Then on the PC, the SoftPaq must carry a valid Authenticode signature
//! from HP Inc. Server-side, the package was taken only from HP's hosts and only if it hashed to the SHA-256 in HP's own
//! catalog (`MakerBiosMirror`). The flasher it unpacks is **not** checked again: HP does not sign `HpFirmwareUpdRec64.exe`
//! itself (it is catalog-signed by Microsoft's hardware publisher, which Windows can verify only on a PC that already has
//! that catalog), so what vouches for it is the HP-signed SoftPaq it came out of, unpacked into the agent's own folder,
//! where only SYSTEM and Administrators can write. Found on the HP test laptop, 2 Dec 2026.
//!
//! **How.** In the hardware check, inline like `device-updates`, so the action's outcome is the flasher's own answer.
//! Only on mains power with half a charge (the same rule as Windows Update's firmware), never on a server, never while a
//! repair install is under way. BitLocker is suspended for exactly one restart, then the flasher runs with switches
//! compiled in here (`-s -b -r`: silent, BitLocker, **no restart**); nothing from the server or HP's catalog reaches its
//! command line. HP's flasher stages the BIOS for the next restart, which `awaiting_restart` reports so the restart
//! policy and prompts take it from there. Kintsugi never restarts the PC for it. A flasher that refuses resumes
//! BitLocker at once, and its exit code is put into words (128 is a BIOS setup password, which Kintsugi does not hold).
//!
//! **Which word it answers** follows the ladder's rule (`DeviceRepairLadder.StepResult`): `deferred` for a reason that
//! passes (Kintsugi or the download unreachable, a repair install under way), so the server asks again; `skipped` for
//! what asking again would not change (nothing offered for this model, already that version, tried before); `failed`
//! when HP's flasher or a check refused the package; `done` when it is staged, or already staged and waiting.
//!
//! **After the restart** (`tick`, after each check-in) the BIOS version says whether the flash took, and BitLocker is
//! resumed if this agent suspended it and it is still off. A package that did not take is never tried again.

use std::fs;
use std::io::Read;
use std::path::Path;
use std::time::Duration;

use anyhow::{Context, Result};
use serde::{Deserialize, Serialize};

use crate::config::{self, Config};
use crate::identity::AgentIdentity;
use crate::repair_install::{boot_epoch, now_epoch, sha256_of};

/// `MakerBiosRules.MaxBytes`: an HP BIOS SoftPaq is about 33 MB.
const MAX_PACKAGE_BYTES: u64 = 64 * 1024 * 1024;

/// How long unpacking and staging may take. HP's flasher stages in a minute or two; the flash itself is at the restart.
const FLASH_BUDGET: Duration = Duration::from_secs(20 * 60);

/// The offer, as MakerBiosController.cs sends it (`AgentMakerBiosDto`).
#[derive(Debug, Clone, Deserialize)]
#[serde(rename_all = "camelCase")]
struct Offer {
    packages: Vec<Package>,
}

#[derive(Debug, Clone, PartialEq, Eq, Deserialize)]
#[serde(rename_all = "camelCase")]
struct Package {
    file_name: String,
    maker: String,
    board: String,
    version: String,
    sha256: String,
    size_bytes: u64,
    signature: String,
}

#[derive(Debug, Default, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
struct State {
    /// A BIOS HP's flasher staged, waiting for the restart that applies it.
    #[serde(default)]
    staged: Option<Staged>,
    /// SHA-256 of each package that was tried and refused or did not take.
    #[serde(default)]
    tried: Vec<String>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
struct Staged {
    sha256: String,
    version: String,
    /// When it was staged (epoch seconds): a boot that started after this is the restart that applied it.
    staged_at: u64,
    /// Whether this agent suspended BitLocker for it, and so must see it back on.
    suspended_bitlocker: bool,
}

impl State {
    fn load() -> State {
        fs::read_to_string(config::maker_bios_path()).ok().and_then(|text| serde_json::from_str(&text).ok()).unwrap_or_default()
    }

    fn save(&self) {
        let path = config::maker_bios_path();
        match serde_json::to_string_pretty(self) {
            Ok(text) => {
                if let Err(err) = fs::write(&path, text) {
                    crate::logging::warn(&format!("could not write {}: {err}", path.display()));
                }
            }
            Err(err) => crate::logging::warn(&format!("could not save the maker BIOS state: {err}")),
        }
    }
}

/// The text a package's signature covers, byte for byte `MakerBiosRules.CanonicalText` on the server; a test on each
/// side pins the same vector.
fn canonical_text(maker: &str, board: &str, version: &str, sha256: &str) -> String {
    format!("kintsugi-maker-bios-v1\n{maker}\n{board}\n{version}\n{sha256}")
}

/// `MakerBiosRules.FileName`'s shape (`hp-8DEA-01.05.04-06b06b0b087b.exe`), checked before the name reaches a path or a URL.
fn is_package_file_name(name: &str) -> bool {
    let Some(rest) = name.strip_prefix("hp-").and_then(|r| r.strip_suffix(".exe")) else {
        return false;
    };
    let parts: Vec<&str> = rest.split('-').collect();
    matches!(parts.as_slice(), [board, version, hash]
        if (2..=8).contains(&board.len()) && board.bytes().all(|b| b.is_ascii_uppercase() || b.is_ascii_digit())
            && !version.is_empty() && version.bytes().all(|b| b.is_ascii_digit() || b == b'.')
            && !version.starts_with('.') && !version.ends_with('.') && !version.contains("..")
            && hash.len() == 12 && hash.bytes().all(|b| b.is_ascii_digit() || (b'a'..=b'f').contains(&b)))
}

/// The package for this PC's board, if Kintsugi offers one.
fn choose<'a>(packages: &'a [Package], board: &str) -> Option<&'a Package> {
    packages.iter().find(|p| p.maker == "HP" && p.board.eq_ignore_ascii_case(board))
}

/// Whether the installed BIOS is `version`: the version as a whole token of what Windows reports (`X72 Ver. 01.05.04`),
/// the server's `BiosCurrency` rule.
fn installed_is(installed: &str, version: &str) -> bool {
    let bytes = installed.as_bytes();
    installed.match_indices(version).any(|(at, _)| {
        let before = at.checked_sub(1).map(|i| bytes[i]);
        let after = bytes.get(at + version.len()).copied();
        !before.is_some_and(|b| b.is_ascii_digit() || b == b'.') && !after.is_some_and(|b| b.is_ascii_digit() || b == b'.')
    })
}

/// HP's flasher's exit codes, from the SoftPaq's own `.cva` (`[ReturnCode]`), in words: `(outcome, detail)`. 0 and 3010
/// (staged, a restart finishes it) never get here. The `.cva`'s 282 ("same version") is not what HP's flasher 3.1.26
/// does: on the HP test laptop it logged "BIOS to be updated is the same version, so forcing EFI(Delay) flash" and
/// returned 3010. So `installed_is`, before anything is downloaded, is what keeps a current BIOS from being re-flashed.
fn flash_outcome(code: i64) -> (&'static str, String) {
    match code {
        282 => ("skipped", "HP's flasher says this BIOS is already installed (282).".into()),
        273 => ("skipped", "HP's flasher says the installed BIOS is newer than the package (273).".into()),
        128 => ("failed", "HP's flasher refused: a BIOS setup password is set (128). Kintsugi does not hold BIOS passwords.".into()),
        1602 => ("failed", "HP's flasher refused: this BIOS can only be installed over a newer one than this PC has (1602).".into()),
        290 => ("failed", "HP's flasher would not run with BitLocker on (290).".into()),
        code => ("failed", format!("HP's flasher failed (exit code {code}).")),
    }
}

/// Runs the step for a PC on `board` whose BIOS reports `installed_bios`, after the hardware check's own gates (not a
/// server, mains power). Returns the action's outcome and what to tell the server.
pub fn install(config: &Config, identity: &AgentIdentity, board: &str, installed_bios: &str) -> (&'static str, String) {
    // A flash whose restart has happened is settled first (the check-in runs this before its own `tick`), so a package
    // that did not take is in `tried` before it could be offered again.
    tick();
    let mut state = State::load();
    if state.staged.as_ref().is_some_and(|s| boot_epoch() <= s.staged_at) {
        return ("done", "A BIOS update is already staged and waiting for a restart.".into());
    }
    if crate::repair_install::busy() || crate::repair_install::awaiting_restart() {
        return ("deferred", "An in-place repair install of Windows is under way; the BIOS waits for it.".into());
    }
    let folder = config::maker_bios_dir();
    let result = stage(config, identity, board, installed_bios, &state.tried, &folder);
    let _ = fs::remove_dir_all(&folder);
    match result {
        Ok(Flashed { package, suspended }) => {
            state.staged = Some(Staged { sha256: package.sha256.clone(), version: package.version.clone(), staged_at: now_epoch(), suspended_bitlocker: suspended });
            state.save();
            ("done", format!("HP BIOS {} is staged and is applied at the next restart{}.", package.version, if suspended { ", with BitLocker suspended until then" } else { "" }))
        }
        Err(Refusal { outcome, detail, tried }) => {
            if let Some(sha256) = tried {
                state.tried.push(sha256);
                state.save();
            }
            (outcome, detail)
        }
    }
}

/// What a staging that worked leaves.
struct Flashed {
    package: Package,
    suspended: bool,
}

/// Why nothing was staged, and the package to remember as tried when it is the package's fault.
struct Refusal {
    outcome: &'static str,
    detail: String,
    tried: Option<String>,
}

fn refuse(outcome: &'static str, detail: impl Into<String>) -> Refusal {
    Refusal { outcome, detail: detail.into(), tried: None }
}

fn stage(config: &Config, identity: &AgentIdentity, board: &str, installed_bios: &str, tried: &[String], folder: &Path) -> std::result::Result<Flashed, Refusal> {
    let failed = |err: anyhow::Error| refuse("failed", format!("{err:#}"));
    // Kintsugi or the network not answering passes: the step is asked for again rather than counted as tried.
    let deferred = |err: anyhow::Error| refuse("deferred", format!("{err:#}"));
    let client = crate::identity::build_client(Duration::from_secs(30), Some(identity)).map_err(failed)?;
    let response = client.get(config.maker_bios_url()).send().context("could not ask Kintsugi for BIOS packages").map_err(deferred)?;
    if !response.status().is_success() {
        return Err(refuse("deferred", format!("Kintsugi refused the BIOS package request (HTTP {}).", response.status())));
    }
    let offer: Offer = response.json().context("could not read Kintsugi's BIOS packages").map_err(deferred)?;
    let Some(package) = choose(&offer.packages, board).cloned() else {
        return Err(refuse("skipped", format!("Kintsugi offers no BIOS package for this model (board {board}).")));
    };
    if !is_package_file_name(&package.file_name) || package.size_bytes > MAX_PACKAGE_BYTES {
        return Err(refuse("failed", format!("Kintsugi offered a BIOS package under an unexpected name or size: {}", package.file_name)));
    }
    crate::identity::verify_artifact_signature(identity, &canonical_text(&package.maker, &package.board, &package.version, &package.sha256), &package.signature)
        .context("refusing a BIOS package this server did not sign")
        .map_err(failed)?;
    // HP's flasher re-flashes a BIOS that is already this version rather than refusing (see `flash_outcome`).
    if installed_is(installed_bios, &package.version) {
        return Err(refuse("skipped", format!("The BIOS is already {}.", package.version)));
    }
    if tried.contains(&package.sha256) {
        return Err(refuse("skipped", format!("HP BIOS {} was tried on this PC before and did not take; it is not tried again.", package.version)));
    }

    let _ = fs::remove_dir_all(folder);
    fs::create_dir_all(folder).with_context(|| format!("could not create {}", folder.display())).map_err(failed)?;
    let file = folder.join(&package.file_name);
    download(&config.maker_bios_file_url(&package.file_name), identity, &file, package.size_bytes).map_err(deferred)?;
    if sha256_of(&file).map_err(failed)? != package.sha256 {
        return Err(refuse("deferred", "The downloaded BIOS package does not match the SHA-256 Kintsugi signed; it is downloaded again."));
    }

    let output = match crate::os_update::run_powershell_within(&flash_script(&file, &folder.join("unpacked")).map_err(failed)?, FLASH_BUDGET) {
        Ok(output) => output,
        Err(err) if crate::os_update::timed_out(&err) => {
            return Err(Refusal {
                outcome: "failed",
                detail: format!("HP's flasher did not finish within {} minutes.", FLASH_BUDGET.as_secs() / 60),
                tried: Some(package.sha256),
            })
        }
        Err(err) => return Err(failed(err)),
    };
    let said = String::from_utf8_lossy(&output.stdout);
    let value = |key: &str| said.lines().find_map(|line| line.trim().strip_prefix(key)?.strip_prefix('=')).map(str::trim);
    crate::logging::info(&format!("maker BIOS: the flash script exited {}: {}", output.status, said.trim()));
    let suspended = value("SUSPENDED") == Some("True");
    match output.status.code() {
        Some(0) => Ok(Flashed { package, suspended }),
        Some(1) => {
            let (outcome, detail) = flash_outcome(value("CODE").and_then(|c| c.parse().ok()).unwrap_or(-1));
            Err(Refusal { outcome, detail, tried: (outcome == "failed").then_some(package.sha256) })
        }
        _ => Err(Refusal {
            outcome: "failed",
            detail: format!("HP's package was refused before flashing: {}", value("RESULT").unwrap_or("no reason given")),
            tried: Some(package.sha256),
        }),
    }
}

/// Downloads the package from Kintsugi, never more than `size` bytes (and never more than [`MAX_PACKAGE_BYTES`]).
fn download(url: &str, identity: &AgentIdentity, path: &Path, size: u64) -> Result<()> {
    let client = crate::identity::build_client(Duration::from_secs(10 * 60), Some(identity))?;
    let response = client.get(url).send().context("the BIOS package download request failed")?;
    anyhow::ensure!(response.status().is_success(), "the BIOS package download was refused (HTTP {})", response.status());
    let mut file = fs::File::create(path).with_context(|| format!("could not create {}", path.display()))?;
    let copied = std::io::copy(&mut response.take(size.min(MAX_PACKAGE_BYTES) + 1), &mut file).context("the BIOS package download stopped part-way")?;
    anyhow::ensure!(copied == size, "the BIOS package was {copied} bytes, not the {size} Kintsugi said");
    Ok(())
}

/// Checks the SoftPaq is HP's, unpacks it, suspends BitLocker for one restart, and runs the flasher it unpacked (see the
/// module docs for why the flasher's own signature is not checked).
/// Exit 0: staged. Exit 1: the flasher refused (`CODE=`), BitLocker resumed. Exit 2: refused before flashing
/// (`RESULT=`). Everything it is given is this agent's own: two paths it made, so nothing a server sends reaches the
/// script's text.
fn flash_script(package: &Path, unpack_to: &Path) -> Result<String> {
    let quote = |path: &Path| -> Result<String> {
        let text = path.to_str().context("a path that is not valid Unicode")?;
        anyhow::ensure!(!text.contains('\'') && !text.contains('"'), "a path with a quote in it: {text}");
        Ok(format!("'{text}'"))
    };
    Ok(format!(
        r#"{utf8}$ErrorActionPreference = 'Stop'
$package = {package}
$unpackTo = {unpack_to}
$suspended = $false
function Test-HpSigned([string] $path) {{
    $signature = Get-AuthenticodeSignature -LiteralPath $path
    return ($signature.Status -eq 'Valid' -and $signature.SignerCertificate.Subject -match 'O=HP Inc\.')
}}
try {{
    if (-not (Test-HpSigned $package)) {{ Write-Output 'RESULT=the SoftPaq is not signed by HP Inc.'; exit 2 }}
    $unpack = Start-Process -FilePath $package -ArgumentList @('-e', '-s', '-f', "`"$unpackTo`"") -Wait -PassThru -WindowStyle Hidden
    $flasher = Get-ChildItem -LiteralPath $unpackTo -Recurse -File -ErrorAction SilentlyContinue |
        Where-Object {{ $_.Name -eq 'HpFirmwareUpdRec64.exe' -or $_.Name -eq 'HpFirmwareUpdRec.exe' }} |
        Sort-Object {{ $_.Name -ne 'HpFirmwareUpdRec64.exe' }} | Select-Object -First 1
    if (-not $flasher) {{ Write-Output "RESULT=HP's flasher was not in the SoftPaq (unpacking exited $($unpack.ExitCode))"; exit 2 }}
    if (Get-Command Get-BitLockerVolume -ErrorAction SilentlyContinue) {{
        $volume = Get-BitLockerVolume -MountPoint $env:SystemDrive -ErrorAction SilentlyContinue
        if ($volume -and $volume.ProtectionStatus -eq 'On') {{
            Suspend-BitLocker -MountPoint $env:SystemDrive -RebootCount 1 | Out-Null
            $suspended = $true
        }}
    }}
    Write-Output "SUSPENDED=$suspended"
    $flash = Start-Process -FilePath $flasher.FullName -ArgumentList @('-s', '-b', '-r') -WorkingDirectory $flasher.DirectoryName -Wait -PassThru -WindowStyle Hidden
    Write-Output "CODE=$($flash.ExitCode)"
    if ($flash.ExitCode -eq 0 -or $flash.ExitCode -eq 3010) {{ exit 0 }}
    if ($suspended) {{ Resume-BitLocker -MountPoint $env:SystemDrive | Out-Null; Write-Output 'RESUMED=True' }}
    exit 1
}} catch {{
    Write-Output ('RESULT=' + $_.Exception.Message)
    if ($suspended) {{ Resume-BitLocker -MountPoint $env:SystemDrive -ErrorAction SilentlyContinue | Out-Null; Write-Output 'RESUMED=True' }}
    exit 2
}}
"#,
        utf8 = crate::os_update::UTF8_OUTPUT,
        package = quote(package)?,
        unpack_to = quote(unpack_to)?,
    ))
}

/// Whether a staged BIOS is waiting for the restart that applies it. Read by `os_update::reboot_pending` and
/// `restart_state`, since HP's flasher sets neither registry key they read.
pub fn awaiting_restart() -> bool {
    State::load().staged.is_some_and(|s| boot_epoch() <= s.staged_at)
}

/// [`tick`]'s read after the restart: the BIOS version, and BitLocker resumed if this agent suspended it and it is still
/// off. Only a bool reaches it.
fn tick_script(suspended_bitlocker: bool) -> String {
    format!(
        r#"{utf8}$ErrorActionPreference = 'SilentlyContinue'
Write-Output ('BIOS=' + (Get-CimInstance Win32_BIOS).SMBIOSBIOSVersion)
if (${resume} -and (Get-Command Get-BitLockerVolume)) {{
    $volume = Get-BitLockerVolume -MountPoint $env:SystemDrive
    if ($volume -and $volume.ProtectionStatus -eq 'Off' -and $volume.VolumeStatus -eq 'FullyEncrypted') {{
        Resume-BitLocker -MountPoint $env:SystemDrive | Out-Null
        Write-Output 'RESUMED=True'
    }}
}}
"#,
        utf8 = crate::os_update::UTF8_OUTPUT,
        resume = suspended_bitlocker,
    )
}

/// After a restart: whether the staged BIOS took, and BitLocker back on if this agent suspended it. Run after each
/// check-in; cheap when nothing is staged.
pub fn tick() {
    let mut state = State::load();
    let Some(staged) = state.staged.clone() else {
        return;
    };
    if boot_epoch() <= staged.staged_at {
        return;
    }
    // From a file, never inline (IP-1166): `Win32_BIOS` on SYSTEM PowerShell's command line is the kind of recon
    // CrowdStrike Falcon blocks (see `os_update::run_powershell_file_within`). The exit code is not read here, so `-File`'s
    // more lenient one changes nothing; a file that cannot be written is an `Err`, and the next check-in tries again.
    let said = match crate::os_update::run_powershell_file_within(&crate::config::maker_bios_check_script_path(), &tick_script(staged.suspended_bitlocker), Duration::from_secs(60)) {
        Ok(output) => String::from_utf8_lossy(&output.stdout).into_owned(),
        Err(err) => {
            crate::logging::warn(&format!("maker BIOS: could not read the BIOS after the restart; the next check-in tries again: {err:#}"));
            return;
        }
    };
    let bios = said.lines().find_map(|line| line.trim().strip_prefix("BIOS=")).unwrap_or("").trim().to_string();
    if said.lines().any(|line| line.trim() == "RESUMED=True") {
        crate::logging::info("maker BIOS: BitLocker was still suspended after the restart, so it was resumed");
    }
    if installed_is(&bios, &staged.version) {
        crate::logging::info(&format!("maker BIOS: HP BIOS {} took ({bios})", staged.version));
    } else {
        crate::logging::warn(&format!("maker BIOS: HP BIOS {} did not take; the BIOS is {bios}. It is not tried again.", staged.version));
        state.tried.push(staged.sha256);
    }
    state.staged = None;
    state.save();
}

#[cfg(test)]
mod tests {
    use super::*;

    /// Pinned on both ends: MakerBiosMirrorTests.TheSignedTextIsFixed holds the same text.
    #[test]
    fn the_signed_text_is_the_servers() {
        assert_eq!(canonical_text("HP", "8DEA", "01.05.04", &"a".repeat(64)), format!("kintsugi-maker-bios-v1\nHP\n8DEA\n01.05.04\n{}", "a".repeat(64)));
    }

    #[test]
    fn only_the_servers_file_names_reach_a_path() {
        assert!(is_package_file_name("hp-8DEA-01.05.04-06b06b0b087b.exe"));
        for bad in [
            "hp-8DEA-01.05.04-06b06b0b087b.exe.ps1",
            "..\\hp-8DEA-01.05.04-06b06b0b087b.exe",
            "hp-8dea-01.05.04-06b06b0b087b.exe",
            "hp-8DEA-01..05-06b06b0b087b.exe",
            "hp-8DEA-01.05.04-06B06B0B087B.exe",
            "dell-0C00-1.36.0-06b06b0b087b.exe",
            "hp-8DEA-01.05.04-06b06b0b087.exe",
        ] {
            assert!(!is_package_file_name(bad), "{bad}");
        }
    }

    fn package(maker: &str, board: &str) -> Package {
        Package {
            file_name: format!("hp-{board}-01.05.04-06b06b0b087b.exe"),
            maker: maker.into(),
            board: board.into(),
            version: "01.05.04".into(),
            sha256: "a".repeat(64),
            size_bytes: 33_584_704,
            signature: "sig".into(),
        }
    }

    #[test]
    fn only_this_boards_hp_package_is_chosen() {
        let offer = [package("HP", "8AB8"), package("HP", "8DEA")];
        assert_eq!(choose(&offer, "8dea").map(|p| p.board.as_str()), Some("8DEA"));
        assert!(choose(&offer, "8A3E").is_none());
        assert!(choose(&[package("Dell", "8DEA")], "8DEA").is_none());
    }

    #[test]
    fn the_installed_bios_is_matched_on_the_whole_version() {
        assert!(installed_is("X72 Ver. 01.05.04", "01.05.04"));
        assert!(!installed_is("X72 Ver. 01.05.040", "01.05.04"));
        assert!(!installed_is("X72 Ver. 101.05.04", "01.05.04"));
        assert!(!installed_is("X72 Ver. 01.04.03", "01.05.04"));
        assert!(!installed_is("", "01.05.04"));
    }

    #[test]
    fn hps_exit_codes_are_put_into_words() {
        assert_eq!(flash_outcome(128).0, "failed");
        assert!(flash_outcome(128).1.contains("BIOS setup password"));
        assert!(flash_outcome(1602).1.contains("newer one"));
        assert_eq!(flash_outcome(282).0, "skipped");
        assert_eq!(flash_outcome(273).0, "skipped");
        assert_eq!(flash_outcome(7).1, "HP's flasher failed (exit code 7).");
    }

    #[test]
    fn the_flash_script_holds_only_the_agents_own_paths_and_never_restarts() {
        let script = flash_script(Path::new(r"C:\ProgramData\Kintsugi\kintsugi-agent\maker-bios\hp.exe"), Path::new(r"C:\ProgramData\Kintsugi\kintsugi-agent\maker-bios\unpacked")).unwrap();
        assert!(script.contains(r"$package = 'C:\ProgramData\Kintsugi\kintsugi-agent\maker-bios\hp.exe'"));
        assert!(script.contains("@('-s', '-b', '-r')"));
        assert!(script.contains("-RebootCount 1"));
        // Only the SoftPaq is checked for HP's signature: HP's flasher is catalog-signed by Microsoft, not by HP.
        assert_eq!(script.matches("Test-HpSigned $").count(), 1);
        assert!(script.contains("Test-HpSigned $package"));
        assert!(!script.contains("Restart-Computer") && !script.contains("shutdown"));
        assert!(flash_script(Path::new(r"C:\it's\hp.exe"), Path::new(r"C:\x")).is_err());
    }

    #[test]
    fn the_state_reads_back_and_an_older_file_reads_as_empty() {
        let state = State {
            staged: Some(Staged { sha256: "a".repeat(64), version: "01.05.04".into(), staged_at: 100, suspended_bitlocker: true }),
            tried: vec!["b".repeat(64)],
        };
        assert_eq!(serde_json::from_str::<State>(&serde_json::to_string(&state).unwrap()).unwrap(), state);
        assert_eq!(serde_json::from_str::<State>("{}").unwrap(), State::default());
    }

    /// IP-1166: `Win32_BIOS` is recon Falcon blocks on SYSTEM PowerShell's command line, so `tick` runs its read from
    /// `maker-bios-check.ps1`, the script unchanged (the UTF-8 line first, only the bool interpolated).
    #[test]
    fn the_read_after_the_restart_runs_from_its_own_file_never_inline() {
        for resume in [true, false] {
            let script = tick_script(resume);
            assert!(script.starts_with(crate::os_update::UTF8_OUTPUT));
            assert!(script.contains(&format!("if (${resume} -and")), "{script}");
            crate::os_update::assert_runs_from_its_own_file(&crate::config::maker_bios_check_script_path(), "maker-bios-check.ps1", &script);
        }
        let source = include_str!("maker_bios.rs").replace("\r\n", "\n");
        let body = crate::os_update::function_body(&source, "\npub fn tick() {");
        assert!(
            body.contains("run_powershell_file_within(&crate::config::maker_bios_check_script_path(), &tick_script(staged.suspended_bitlocker), Duration::from_secs(60))"),
            "{body}"
        );
        assert!(!body.contains("run_powershell_within(") && !body.contains("run_powershell("), "{body}");
    }

}
