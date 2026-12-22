//! Why Windows Update offers a PC no feature upgrade up to the patching policy's target, and the repair of it (IP-1125).
//!
//! `feature_update::decide` ends in [`crate::feature_update::Decision::NotOffered`] when everything else allows an upgrade
//! and Windows Update simply offers none. Windows offers a *full* upgrade (Windows 10 to 11, 24H2 to 26H2) only to a PC
//! its compatibility appraiser has judged, and keeps the verdict per target release under
//! `HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\TargetVersionUpgradeExperienceIndicators`: one
//! subkey per release it judged (`GE24H2` and so on), each with `UpgEx` (Green, Yellow, Orange, Red), `RedReason`,
//! `GatedBlockId`, `GatedBlockReason` and `DestBuildNum`. A fleet PC on 24H2 sat there for months with only a `UNV`
//! subkey of empty values: its appraiser had never run, and failed when started by hand (0x80092003), so Windows never
//! judged it and never offered it anything. This reads the verdict and the appraiser's state, classifies them
//! ([`classify`], pure), and acts on the class ([`next_step`], pure):
//!
//! - **not eligible** (a red verdict: processor, TPM, Secure Boot): nothing is repaired, the reason is reported. Windows
//!   11's hardware requirements are never bypassed.
//! - **held by Microsoft** (a safeguard hold, `GatedBlockId`): wait, and report the hold.
//! - **no verdict** (no subkey but `UNV`, or a verdict beside an appraiser whose last run failed): repair the appraiser, on the
//!   feature upgrade's own worker thread: run it in full, and if that fails the system repair (`hardware_check`'s DISM
//!   and SFC) and the appraiser again. At most once every three days ([`RETRY_SECS`]); a failure goes to Failed Updates
//!   under `Windows`.
//! - **verdict fine, no offer**: wait.
//!
//! **The last rung, for a build Microsoft no longer services only** (the server says so on the check-in answer,
//! `host.windowsNoLongerServiced`, from `WindowsPatchCompliance`'s `UNSUPPORTED_OS`, so the rule lives in one place):
//! when Windows Update still offers nothing [`ISO_AFTER_SECS`] after the PC was first seen stuck and after the repair was
//! first tried (or with a fine verdict), the in-place upgrade from Kintsugi's own ISO (`repair_install::request_upgrade`),
//! capped at the target release. Setup brings its own appraiser, so a broken local one does not stop it.
//!
//! Never: a change to `AllowTelemetry` or any other diagnostic-data setting, anything downloaded but Kintsugi's own
//! signed ISO, an upgrade past the target, a restart. Holds are `decide`'s (maintenance mode, Windows Server, a waiting
//! update or restart, another install of Windows), mains power and `update_repair::repair_blocked`.

use std::fmt::Write as _;

use serde::{Deserialize, Serialize};

use crate::config::{self, Config};
use crate::feature_update::{self, Release};
use crate::{logging, os_update};

/// Where Windows keeps its upgrade verdicts, one subkey per release judged.
pub const INDICATORS_KEY: &str = r"SOFTWARE\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\TargetVersionUpgradeExperienceIndicators";

/// How long after a repair of the appraiser the next may run, whatever the first came to: one that worked and left no
/// verdict is no likelier to work an hour later. `feature_update::RETRY_AFTER_FAILURE_SECS`'s three days.
pub const RETRY_SECS: u64 = feature_update::RETRY_AFTER_FAILURE_SECS;

/// How long a PC on a build that is no longer serviced waits, stuck with no offer and after the first repair, before
/// Kintsugi upgrades it from its own ISO. Long enough for a repaired appraiser's verdict to reach Windows Update's
/// next searches; short enough that an unserviced PC is not left for weeks.
pub const ISO_AFTER_SECS: u64 = 3 * 24 * 60 * 60;

/// How long the appraiser may run before the budget kills it. A full run took 1202 s (20 minutes) as SYSTEM on a healthy
/// Windows 11 26H2 test laptop (10 Dec 2026), so a slower or busier PC needs room: one killed here would be sent to DISM and
/// SFC and filed on Failed Updates for nothing.
const APPRAISER_BUDGET: std::time::Duration = std::time::Duration::from_secs(60 * 60);

/// The longest step 2 can take: the appraiser, the system repair and the appraiser again, each to its budget. A step still
/// `running` after this was left by a service that stopped part-way (a restart, an update of the agent), so the report
/// calls it `interrupted` rather than say "repairing" for good. The next repair, three days after it started, replaces it.
const REPAIR_WORST_CASE_SECS: u64 = 2 * APPRAISER_BUDGET.as_secs() + crate::hardware_check::SYSTEM_REPAIR_BUDGET.as_secs();

/// Task Scheduler's "has not run yet" (`SCHED_S_TASK_HAS_NOT_RUN`), what the stuck PC's appraiser task said.
const TASK_HAS_NOT_RUN: u32 = 0x0004_1303;
/// Task Scheduler's "is running" (`SCHED_S_TASK_RUNNING`): not a failure.
const TASK_RUNNING: u32 = 0x0004_1301;

/// The longest reason kept: the report goes to the server inside `windowsUpdateState`, which it keeps only up to 4000
/// characters in all.
const MAX_REASON: usize = 160;

/// One subkey of [`INDICATORS_KEY`], as Windows wrote it. Every value may be missing or empty (the `UNV` subkey's are).
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct Indicator {
    pub name: String,
    pub upg_ex: Option<String>,
    pub red_reason: Option<String>,
    pub gated_block_id: Option<String>,
    pub gated_block_reason: Option<String>,
    pub dest_build: Option<u32>,
}

/// The appraiser's last run, from its scheduled tasks or this agent's own run, whichever is newer.
#[derive(Debug, Clone, Copy, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct AppraiserRun {
    /// Epoch seconds; `None` when it never ran.
    pub at: Option<u64>,
    /// Its result (0 is success). `None` when it never ran.
    pub result: Option<u32>,
}

impl AppraiserRun {
    /// A run that happened and failed. "Has not run" is not a failure: on a healthy Windows 11 26H2 PC (10 Dec 2026)
    /// the only appraiser task was `... Exp`, never run (267011), beside Green verdicts for 25H2 and 26H2, so the verdict
    /// came from elsewhere. It matters only when there is no verdict, which [`classify`] already calls no verdict.
    fn failed(&self) -> bool {
        matches!((self.at, self.result), (Some(_), Some(code)) if !matches!(code, 0 | TASK_RUNNING | TASK_HAS_NOT_RUN))
    }

    fn describe(&self) -> String {
        match (self.at, self.result) {
            (Some(at), Some(code)) if code == TASK_HAS_NOT_RUN => format!("has not run (task result 0x{code:08X}, {})", rfc3339(at)),
            (Some(at), Some(0)) => format!("last ran {} and succeeded", rfc3339(at)),
            (Some(at), Some(code)) => format!("last ran {} and failed with 0x{code:08X}", rfc3339(at)),
            _ => "has never run".to_string(),
        }
    }
}

/// What Windows' verdict comes to, for the newest release above this PC's and no newer than the target.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum Class {
    /// Red: this hardware cannot run the target. `verdict` is the subkey (`GE24H2`).
    NotEligible { verdict: String, reason: String },
    /// A safeguard hold Microsoft placed on this model.
    Held { verdict: String, reason: String },
    /// Windows has not judged this PC for a newer release, or the appraiser that judges it last ran and failed.
    NoVerdict { reason: String },
    /// Judged fine and still not offered.
    Fine { verdict: String },
}

impl Class {
    pub fn word(&self) -> &'static str {
        match self {
            Class::NotEligible { .. } => "notEligible",
            Class::Held { .. } => "heldByMicrosoft",
            Class::NoVerdict { .. } => "noVerdict",
            Class::Fine { .. } => "verdictFine",
        }
    }

    fn verdict(&self) -> Option<&str> {
        match self {
            Class::NotEligible { verdict, .. } | Class::Held { verdict, .. } | Class::Fine { verdict } => Some(verdict),
            Class::NoVerdict { .. } => None,
        }
    }

    fn reason(&self) -> Option<&str> {
        match self {
            Class::NotEligible { reason, .. } | Class::Held { reason, .. } | Class::NoVerdict { reason } => Some(reason),
            Class::Fine { .. } => None,
        }
    }
}

/// The build each Windows 11 release ships as. `None` for one this agent does not know: then no ISO upgrade is made to
/// it, rather than guess its build (`repair_install::Gate::cap`). Same table as `update_repair::feature_release`.
pub fn release_build(release: Release) -> Option<u32> {
    RELEASES.iter().find(|(r, _)| *r == release).map(|(_, b)| *b)
}

const RELEASES: [(Release, u32); 6] = [((21, 2), 22000), ((22, 2), 22621), ((23, 2), 22631), ((24, 2), 26100), ((25, 2), 26200), ((26, 2), 26300)];

/// "None", "0" and blank are what Windows writes for "nothing here".
fn something(value: &Option<String>) -> Option<&str> {
    value.as_deref().map(str::trim).filter(|v| !v.is_empty() && !v.eq_ignore_ascii_case("none") && *v != "0")
}

fn capped(text: &str) -> String {
    text.chars().take(MAX_REASON).collect()
}

/// The verdict that counts: a subkey (never `UNV`, which names no release) whose destination build is above this PC's
/// and no newer than the target's, the newest of them. A target whose build is unknown takes any destination above.
fn verdict_for<'a>(indicators: &'a [Indicator], current_build: u32, target: Release) -> Option<&'a Indicator> {
    let ceiling = release_build(target);
    indicators
        .iter()
        .filter(|i| !i.name.eq_ignore_ascii_case("UNV"))
        .filter_map(|i| i.dest_build.map(|dest| (dest, i)))
        .filter(|(dest, _)| *dest > current_build && ceiling.is_none_or(|ceiling| *dest <= ceiling))
        .max_by_key(|(dest, _)| *dest)
        .map(|(_, i)| i)
}

/// Classifies what Windows says about upgrading this PC. Pure; the fixtures in the tests are the shapes seen on real
/// PCs: a `UNV`-only key (the stuck 24H2 PC), green, red with a reason, and gated.
pub fn classify(indicators: &[Indicator], current_build: u32, target: Release, appraiser: AppraiserRun) -> Class {
    let verdict = verdict_for(indicators, current_build, target);
    if let Some(v) = verdict {
        if v.upg_ex.as_deref().is_some_and(|u| u.trim().eq_ignore_ascii_case("red")) {
            let reason = something(&v.red_reason).map_or_else(|| "Windows judged this PC unable to run it".to_string(), |r| format!("Windows says {r}"));
            return Class::NotEligible { verdict: v.name.clone(), reason: capped(&reason) };
        }
        if let Some(id) = something(&v.gated_block_id) {
            let reason = match something(&v.gated_block_reason) {
                Some(why) => format!("safeguard hold {id}: {why}"),
                None => format!("safeguard hold {id}"),
            };
            return Class::Held { verdict: v.name.clone(), reason: capped(&reason) };
        }
    }
    if verdict.is_none() {
        let what = if indicators.is_empty() {
            "Windows has no upgrade verdict for this PC"
        } else if indicators.iter().all(|i| i.name.eq_ignore_ascii_case("UNV")) {
            "Windows has no upgrade verdict for this PC (only an empty UNV entry)"
        } else {
            "Windows has no upgrade verdict for a release up to the target"
        };
        return Class::NoVerdict { reason: capped(&format!("{what}; its compatibility appraiser {}", appraiser.describe())) };
    }
    if appraiser.failed() {
        return Class::NoVerdict { reason: capped(&format!("Windows' compatibility appraiser {}", appraiser.describe())) };
    }
    Class::Fine { verdict: verdict.map(|v| v.name.clone()).unwrap_or_default() }
}

/// What this keeps between hours (`feature-upgrade-repair.json`). Each field is `default` so a file from an older
/// agent, or none, reads as nothing done yet.
#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct State {
    /// When this PC was first seen below the target with nothing offered. Cleared once it is offered one or reaches it.
    #[serde(default)]
    pub stuck_since: Option<u64>,
    /// When the appraiser's repair was first and last tried.
    #[serde(default)]
    pub repair_first: Option<u64>,
    #[serde(default)]
    pub repair_last: Option<u64>,
    /// When this agent last asked for the in-place upgrade from Kintsugi's ISO.
    #[serde(default)]
    pub iso_requested: Option<u64>,
    /// This agent's own last run of the appraiser.
    #[serde(default)]
    pub appraiser: Option<AppraiserRun>,
    /// The last step taken and what came of it, for the report.
    #[serde(default)]
    pub step: Option<Step>,
    /// The classification at the last hourly tick, for the report: `Class::word`, the verdict's subkey and the reason.
    #[serde(default)]
    pub class: Option<String>,
    #[serde(default)]
    pub verdict: Option<String>,
    #[serde(default)]
    pub reason: Option<String>,
    #[serde(default)]
    pub target: Option<String>,
    /// The appraiser's state as last read (its tasks or this agent's run, whichever is newer).
    #[serde(default)]
    pub appraiser_seen: Option<AppraiserRun>,
    /// Why the ISO rung was due and not tried at the last tick: `crowdstrikeFalcon` ([`FALCON_ISO_SKIP`]).
    #[serde(default)]
    pub iso_skipped: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Step {
    /// `appraiser` (the repair, with the system repair inside it when needed) or `isoUpgrade`.
    pub name: String,
    /// `running`, `succeeded`, `failed` or `requested`.
    pub outcome: String,
    pub at: u64,
    #[serde(default)]
    pub detail: Option<String>,
}

impl State {
    fn load() -> Self {
        std::fs::read_to_string(config::feature_upgrade_repair_path()).ok().and_then(|text| serde_json::from_str(&text).ok()).unwrap_or_default()
    }

    fn save(&self) {
        let written = serde_json::to_string(self).map_err(anyhow::Error::from).and_then(|text| std::fs::write(config::feature_upgrade_repair_path(), text).map_err(Into::into));
        if let Err(err) = written {
            logging::warn(&format!("could not save the feature upgrade repair's state: {err:#}"));
        }
    }
}

/// What to do about a PC that is not offered its upgrade.
#[derive(Debug, PartialEq, Eq)]
pub enum Next {
    /// Nothing now, for this reason (logged).
    Wait(String),
    /// Repair the appraiser (step 2).
    RepairAppraiser,
    /// The in-place upgrade from Kintsugi's ISO (step 3).
    IsoUpgrade,
}

/// Whether CrowdStrike Falcon is on this PC, from the security agent check the agent already ran this hour
/// (`security_agents::cached`). It decides only the ISO rung.
#[derive(Debug, Clone, Copy, Default, PartialEq, Eq)]
pub enum Falcon {
    /// The check found it missing, or does not list it.
    #[default]
    Absent,
    /// Running, stopped or degraded: installed either way.
    Present,
    /// No check since the service started, or the check could not tell.
    Unknown,
}

/// Reads [`Falcon`] from the security agent entries, `None` when there are none yet. Only `Missing` is absent: a stopped or
/// degraded sensor still has its boot driver installed, which is what rolled the ISO run back.
pub fn falcon_from(entries: Option<&[crate::security_agents::Entry]>) -> Falcon {
    use crate::security_agents::Status;
    let Some(entries) = entries else { return Falcon::Unknown };
    match entries.iter().find(|entry| entry.provider == crate::install_security_agent::PROVIDER).map(|entry| entry.status) {
        None | Some(Status::Missing) => Falcon::Absent,
        Some(Status::Unknown) => Falcon::Unknown,
        Some(Status::Ok | Status::Stopped | Status::Degraded) => Falcon::Present,
    }
}

/// Why the ISO rung is not tried on a PC with CrowdStrike Falcon: the one ISO run so far (a repair install, 3 to 4 Dec 2026)
/// rolled back because setup could not copy Falcon's `CSBoot.sys` into the new Windows, and the cause is not understood.
/// Said in the log, the report (`isoSkipped`) and a failed repair's Failed Updates text. The rung can come back once it is.
pub const FALCON_ISO_SKIP: &str =
    "Kintsugi's ISO upgrade was not tried: CrowdStrike Falcon is present and the one ISO run so far rolled back on it";

/// What [`next_step`] goes on besides the classification and the saved state.
#[derive(Debug, Clone, Copy, Default)]
pub struct Facts {
    /// The server's `windowsNoLongerServiced`.
    pub unserviced: bool,
    /// A repair install or ISO upgrade is already wanted, running or staged (`repair_install::under_way`).
    pub iso_busy: bool,
    pub falcon: Falcon,
    /// The investigation's system repair (DISM, SFC) is running (`hardware_check::system_repair_running`).
    pub system_repair_running: bool,
}

/// Whether the ISO rung is due: a build Microsoft no longer services, after a few days stuck, and after the repair was
/// tried when the verdict was missing. Never for not eligible or held.
pub fn iso_due(class: &Class, unserviced: bool, state: &State, now: u64) -> bool {
    let since = |at: Option<u64>, wait: u64| at.is_some_and(|at| now >= at.saturating_add(wait));
    let repair_had_its_chance = match class {
        Class::NotEligible { .. } | Class::Held { .. } => return false,
        Class::NoVerdict { .. } => since(state.repair_first, ISO_AFTER_SECS),
        Class::Fine { .. } => true,
    };
    unserviced && since(state.stuck_since, ISO_AFTER_SECS) && repair_had_its_chance
}

/// The escalation, pure. The ISO rung is asked for again only after RETRY_SECS, never while one is under way, and never on
/// a PC with CrowdStrike Falcon ([`FALCON_ISO_SKIP`]); the appraiser repair runs there as anywhere.
pub fn next_step(class: &Class, facts: Facts, state: &State, now: u64) -> Next {
    let since = |at: Option<u64>, wait: u64| at.is_some_and(|at| now >= at.saturating_add(wait));
    match class {
        Class::NotEligible { reason, .. } => return Next::Wait(format!("this PC is not eligible: {reason}; Kintsugi repairs nothing for it")),
        Class::Held { reason, .. } => return Next::Wait(format!("Microsoft is holding the upgrade back from this model ({reason})")),
        _ => {}
    }
    // Two DISM runs must not overlap: the investigation's system repair holds this one, as this one's worker holds it.
    if facts.system_repair_running {
        return Next::Wait("the investigation's system repair (DISM, SFC) is running; this waits for it".into());
    }
    let mut iso_held = None;
    if iso_due(class, facts.unserviced, state, now) {
        if facts.iso_busy {
            return Next::Wait("the in-place upgrade from Kintsugi's Windows ISO is under way".into());
        }
        match facts.falcon {
            Falcon::Present => iso_held = Some(FALCON_ISO_SKIP),
            Falcon::Unknown => iso_held = Some("Kintsugi's ISO upgrade waits for this hour's security agent check"),
            Falcon::Absent if state.iso_requested.is_none() || since(state.iso_requested, RETRY_SECS) => return Next::IsoUpgrade,
            Falcon::Absent => {}
        }
    }
    let wait = |base: &str| Next::Wait(iso_held.map_or_else(|| base.to_string(), |held| format!("{base}; {held}")));
    match class {
        Class::NoVerdict { .. } if state.repair_last.is_none() || since(state.repair_last, RETRY_SECS) => Next::RepairAppraiser,
        Class::NoVerdict { .. } => wait("Windows' upgrade check was repaired less than three days ago; Windows Update's next searches may offer the upgrade"),
        _ => wait("Windows judged this PC ready; waiting for Windows Update to offer the upgrade"),
    }
}

/// Reads the verdicts from the registry: HKLM's 64-bit view, `KEY_READ` only.
pub fn read_indicators() -> Vec<Indicator> {
    use winreg::enums::{HKEY_LOCAL_MACHINE, KEY_READ, KEY_WOW64_64KEY};
    let Ok(root) = winreg::RegKey::predef(HKEY_LOCAL_MACHINE).open_subkey_with_flags(INDICATORS_KEY, KEY_READ | KEY_WOW64_64KEY) else {
        return Vec::new();
    };
    let text = |key: &winreg::RegKey, name: &str| -> Option<String> {
        key.get_value::<String, _>(name).ok().or_else(|| key.get_value::<u32, _>(name).ok().map(|n| n.to_string()))
    };
    root.enum_keys()
        .flatten()
        .filter_map(|name| {
            let key = root.open_subkey_with_flags(&name, KEY_READ | KEY_WOW64_64KEY).ok()?;
            Some(Indicator {
                upg_ex: text(&key, "UpgEx"),
                red_reason: text(&key, "RedReason"),
                gated_block_id: text(&key, "GatedBlockId"),
                gated_block_reason: text(&key, "GatedBlockReason"),
                dest_build: text(&key, "DestBuildNum").and_then(|b| b.trim().parse().ok()),
                name,
            })
        })
        .collect()
}

/// The appraiser's scheduled tasks (`Microsoft Compatibility Appraiser` and, on 24H2, `... Exp`): one line each,
/// `TASK=<name>|<last run, epoch seconds or blank>|<last result>`. Read-only.
const TASKS_SCRIPT: &str = r#"
$ErrorActionPreference = 'SilentlyContinue'
Get-ScheduledTask -TaskPath '\Microsoft\Windows\Application Experience\' | Where-Object { $_.TaskName -like 'Microsoft Compatibility Appraiser*' } | ForEach-Object {
    $info = $_ | Get-ScheduledTaskInfo
    $at = ''
    if ($info.LastRunTime -and $info.LastRunTime.Year -gt 2000) { $at = ([DateTimeOffset]$info.LastRunTime).ToUnixTimeSeconds() }
    Write-Output ('TASK={0}|{1}|{2}' -f $_.TaskName, $at, [uint32]$info.LastTaskResult)
}
"#;

/// The newest run among the task lines [`TASKS_SCRIPT`] printed. A task that has not run counts only when none has.
pub fn parse_tasks(stdout: &str) -> AppraiserRun {
    let mut runs: Vec<AppraiserRun> = stdout
        .lines()
        .filter_map(|line| {
            let mut parts = line.trim().strip_prefix("TASK=")?.split('|');
            let (_name, at, result) = (parts.next()?, parts.next()?, parts.next()?);
            let result = result.trim().parse::<u64>().ok().and_then(|r| u32::try_from(r).ok());
            Some(AppraiserRun { at: at.trim().parse().ok(), result })
        })
        .collect();
    runs.sort_by_key(|run| run.at);
    runs.pop().unwrap_or_default()
}

fn read_tasks() -> AppraiserRun {
    match os_update::run_powershell_within(&format!("{}{TASKS_SCRIPT}", os_update::UTF8_OUTPUT), std::time::Duration::from_secs(60)) {
        Ok(output) => parse_tasks(&String::from_utf8_lossy(&output.stdout)),
        Err(err) => {
            logging::warn(&format!("could not read the compatibility appraiser's tasks: {err:#}"));
            AppraiserRun::default()
        }
    }
}

/// The newer of the two: the tasks' last run and this agent's own.
fn newest(tasks: AppraiserRun, own: Option<AppraiserRun>) -> AppraiserRun {
    match own {
        Some(own) if own.at > tasks.at => own,
        _ => tasks,
    }
}

/// Runs the appraiser in full, as its task does without `express`: `CompatTelRunner.exe -m:appraiser.dll
/// -f:DoScheduledTelemetryRun` from System32, killed at [`APPRAISER_BUDGET`]. Returns its exit code. Nothing it is given
/// comes from a server.
fn run_appraiser() -> anyhow::Result<u32> {
    let system_root = std::env::var_os("SystemRoot").unwrap_or_else(|| r"C:\Windows".into());
    let exe = std::path::Path::new(&system_root).join("System32").join("CompatTelRunner.exe");
    let mut command = std::process::Command::new(exe);
    command.args(["-m:appraiser.dll", "-f:DoScheduledTelemetryRun"]);
    let output = os_update::run_within(command, APPRAISER_BUDGET)?;
    // An exit code is a 32-bit HRESULT here (0x80092003 on the stuck PC); `code()` gives it signed.
    Ok(output.status.code().map_or(u32::MAX, |code| code as u32))
}

/// What step 2 came to, in words for the log and for Failed Updates.
struct RepairResult {
    ok: bool,
    appraiser: u32,
    detail: String,
}

/// Step 2 itself, on the worker thread: the appraiser; if it fails, the system repair and the appraiser again.
fn repair() -> RepairResult {
    let attempt = |label: &str| match run_appraiser() {
        Ok(code) => (code, format!("{label} exited 0x{code:08X}")),
        Err(err) if os_update::timed_out(&err) => (u32::MAX, format!("{label} did not finish in {} minutes", APPRAISER_BUDGET.as_secs() / 60)),
        Err(err) => (u32::MAX, format!("{label} could not be started: {err:#}")),
    };
    logging::info("repairing Windows' upgrade check: running the compatibility appraiser");
    let (first, said) = attempt("the compatibility appraiser");
    if first == 0 {
        return RepairResult { ok: true, appraiser: 0, detail: said };
    }
    logging::info(&format!("{said}; running the system repair (DISM, SFC) and the appraiser again"));
    let repaired = match crate::hardware_check::run_system_repair() {
        Ok((_, detail)) => format!("system repair: {detail}"),
        Err(err) => format!("the system repair could not run: {err:#}"),
    };
    let (second, said_again) = attempt("the appraiser after it");
    RepairResult { ok: second == 0, appraiser: second, detail: format!("{said}; {repaired}; {said_again}") }
}

/// What `feature_update::tick` knows when it found no upgrade offered.
pub struct Context<'a> {
    pub config: &'a Config,
    pub client: &'a reqwest::blocking::Client,
    pub serial_number: &'a str,
    pub target: Release,
    pub target_text: &'a str,
    pub unserviced: bool,
}

/// The current build (`CurrentBuildNumber`).
fn current_build() -> Option<u32> {
    use winreg::enums::{HKEY_LOCAL_MACHINE, KEY_READ, KEY_WOW64_64KEY};
    let key = winreg::RegKey::predef(HKEY_LOCAL_MACHINE)
        .open_subkey_with_flags(r"SOFTWARE\Microsoft\Windows NT\CurrentVersion", KEY_READ | KEY_WOW64_64KEY)
        .ok()?;
    key.get_value::<String, _>("CurrentBuildNumber").ok()?.trim().parse().ok()
}

/// Called from `feature_update::tick` when every hold passed and nothing is offered. Classifies, saves what it found
/// for the report, and starts step 2 or asks for step 3 when [`next_step`] says so and the host's power, disk and
/// network allow it.
pub fn tick(context: Context) {
    let now = feature_update::now_epoch();
    let mut state = State::load();
    state.stuck_since.get_or_insert(now);
    let Some(build) = current_build() else {
        logging::warn("could not read this PC's Windows build; the feature upgrade's repair waits");
        return;
    };
    let appraiser = newest(read_tasks(), state.appraiser);
    let class = classify(&read_indicators(), build, context.target, appraiser);
    state.class = Some(class.word().to_string());
    state.verdict = class.verdict().map(str::to_string);
    state.reason = class.reason().map(str::to_string);
    state.target = Some(context.target_text.to_string());
    state.appraiser_seen = Some(appraiser);
    let falcon = falcon_from(crate::security_agents::cached().as_deref());
    if falcon == Falcon::Present {
        // An ISO upgrade asked for before Falcon was seen is called off while still only wanted.
        crate::repair_install::cancel_upgrade();
    }
    let facts = Facts {
        unserviced: context.unserviced,
        iso_busy: crate::repair_install::under_way(),
        falcon,
        system_repair_running: crate::hardware_check::system_repair_running(),
    };
    state.iso_skipped = (falcon == Falcon::Present && iso_due(&class, facts.unserviced, &state, now)).then(|| ISO_SKIPPED_FALCON.to_string());
    let next = next_step(&class, facts, &state, now);
    state.save();
    let falcon_note = (falcon == Falcon::Present && context.unserviced).then_some(FALCON_ISO_SKIP);

    let started = match next {
        Next::Wait(reason) => {
            logging::info(&format!("no Windows feature upgrade is offered: {reason}"));
            return;
        }
        next => next,
    };
    // Last, because they cost a PowerShell run.
    if crate::update_download::battery().is_some_and(|(on_battery, _)| on_battery) {
        logging::info("the Windows feature upgrade's repair waits: this PC is on battery");
        crate::battery_notice::note_held();
        return;
    }
    if let Some(reason) = crate::update_repair::repair_blocked() {
        logging::info(&format!("the Windows feature upgrade's repair waits: {reason}"));
        return;
    }
    match started {
        Next::IsoUpgrade => match crate::repair_install::request_upgrade() {
            Ok(()) => {
                logging::info(&format!("Windows Update still offers no feature upgrade to {}: upgrading from Kintsugi's Windows ISO", context.target_text));
                let mut state = State::load();
                state.iso_requested = Some(now);
                state.step = Some(Step { name: "isoUpgrade".into(), outcome: "requested".into(), at: now, detail: None });
                state.save();
            }
            Err(reason) => logging::info(&format!("the in-place upgrade from Kintsugi's Windows ISO waits: {reason}")),
        },
        Next::RepairAppraiser => {
            let Some(worker) = feature_update::Worker::claim() else { return };
            let (config, client, serial_number) = (context.config.clone(), context.client.clone(), context.serial_number.to_string());
            let mut state = State::load();
            state.repair_first.get_or_insert(now);
            state.repair_last = Some(now);
            state.step = Some(Step { name: "appraiser".into(), outcome: "running".into(), at: now, detail: None });
            state.save();
            std::thread::spawn(move || {
                let _worker = worker;
                let result = repair();
                let mut state = State::load();
                let at = feature_update::now_epoch();
                state.appraiser = Some(AppraiserRun { at: Some(at), result: Some(result.appraiser) });
                let outcome = if result.ok { "succeeded" } else { "failed" };
                state.step = Some(Step { name: "appraiser".into(), outcome: outcome.into(), at, detail: Some(capped(&result.detail)) });
                state.save();
                if result.ok {
                    logging::info(&format!("Windows' upgrade check is repaired ({}); the next hourly search looks for the upgrade again", result.detail));
                } else {
                    let falcon = falcon_note.map(|note| format!(". {note}, so this PC needs a person")).unwrap_or_default();
                    let err = anyhow::anyhow!("{FAILURE_MARKER}: {}. Kintsugi tries again in three days{falcon}", result.detail);
                    logging::error(&format!("{err:#}"));
                    os_update::report_failed(&client, &config, &serial_number, &err);
                }
            });
        }
        Next::Wait(_) => {}
    }
}

/// [`State::iso_skipped`]'s word for Falcon, which the server reads (`FeatureUpgradeStatus.cs`).
pub const ISO_SKIPPED_FALCON: &str = "crowdstrikeFalcon";

/// What a failed repair's report to Failed Updates starts with. `OperatingSystemUpdateFailure.cs` matches it ("Windows'
/// upgrade check could not be repaired").
pub const FAILURE_MARKER: &str = "Windows' upgrade check (its compatibility appraiser) could not be repaired";

/// Records that the in-place upgrade from Kintsugi's ISO failed or rolled back (`feature_update` reports it).
pub fn note_iso_failed() {
    let mut state = State::load();
    if let Some(step) = state.step.as_mut().filter(|step| step.name == "isoUpgrade") {
        step.outcome = "failed".into();
        step.at = feature_update::now_epoch();
        state.save();
    }
}

/// Forgets a stuck PC once it is offered an upgrade or reaches the target, so the next time starts afresh. Cheap: the
/// file is touched only when it holds something.
pub fn clear() {
    let path = config::feature_upgrade_repair_path();
    if path.exists() {
        let _ = std::fs::remove_file(path);
    }
}

/// The feature-upgrade part of `windowsUpdateState` (`update_state::UpdateState::feature_upgrade`): what the last tick
/// found and the last step taken. `None` when nothing is stuck. Small on purpose: the server keeps the whole state only
/// up to 4000 characters.
#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Report {
    #[serde(skip_serializing_if = "Option::is_none")]
    pub target: Option<String>,
    /// `notEligible`, `heldByMicrosoft`, `noVerdict` or `verdictFine` ([`Class::word`]).
    #[serde(skip_serializing_if = "Option::is_none")]
    pub class: Option<String>,
    /// The verdict's subkey (`GE24H2`), when there is one.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub verdict: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub reason: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub appraiser_run_utc: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub appraiser_result: Option<String>,
    /// Why the ISO rung was due and not tried: `crowdstrikeFalcon`.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub iso_skipped: Option<String>,
    /// `appraiser` or `isoUpgrade`.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub step: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub step_outcome: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub step_utc: Option<String>,
}

pub fn report() -> Option<Report> {
    report_from(&State::load(), crate::repair_install::upgrade_stage(), feature_update::now_epoch())
}

/// The report from the saved state, with the ISO upgrade's own stage (`requested`, `downloading`, `running`, `staged`)
/// standing in for a step that was only `requested`.
fn report_from(state: &State, iso_stage: Option<&'static str>, now: u64) -> Option<Report> {
    let class = state.class.clone()?;
    let appraiser = state.appraiser_seen.unwrap_or_default();
    let step = state.step.as_ref();
    let outcome = match (step, iso_stage) {
        (Some(step), Some(stage)) if step.name == "isoUpgrade" => Some(stage.to_string()),
        // Asked for, and no longer under way without having failed: called off, or no ISO left to try. Never "requested",
        // which the server shows as upgrading.
        (Some(step), None) if step.name == "isoUpgrade" && step.outcome == "requested" => Some("stopped".to_string()),
        // A repair that cannot still be running: its service stopped before it finished.
        (Some(step), _) if step.name == "appraiser" && step.outcome == "running" && now > step.at.saturating_add(REPAIR_WORST_CASE_SECS) => {
            Some("interrupted".to_string())
        }
        (Some(step), _) => Some(step.outcome.clone()),
        _ => None,
    };
    Some(Report {
        target: state.target.clone(),
        class: Some(class),
        verdict: state.verdict.clone(),
        reason: state.reason.clone(),
        appraiser_run_utc: appraiser.at.map(rfc3339),
        appraiser_result: appraiser.result.map(|code| format!("0x{code:08X}")),
        iso_skipped: state.iso_skipped.clone(),
        step: step.map(|s| s.name.clone()),
        step_outcome: outcome,
        step_utc: step.map(|s| rfc3339(s.at)),
    })
}

fn rfc3339(epoch: u64) -> String {
    time::OffsetDateTime::from_unix_timestamp(i64::try_from(epoch).unwrap_or(0))
        .ok()
        .and_then(|t| t.format(&time::format_description::well_known::Rfc3339).ok())
        .unwrap_or_else(|| epoch.to_string())
}

/// `kintsugi-agent.exe --diagnose-feature-upgrade`: read-only and offline. Prints the release, the cached target, each
/// verdict subkey, the appraiser's tasks, the classification, the saved state and what the agent would do next. Writes
/// nothing (no log, no state) and runs nothing but the read-only task query.
pub fn diagnose() -> String {
    let mut out = String::new();
    let current = feature_update::current_release();
    let build = current_build();
    let target_text = crate::policy::load_cached(&config::policy_cache_path()).and_then(|p| p.windows_target_release);
    let target = target_text.as_deref().and_then(feature_update::parse_release);
    let show = |r: Option<Release>| r.map_or_else(|| "unknown".to_string(), |(y, h)| format!("{y:02}H{h}"));
    let _ = writeln!(out, "This PC's release: {} (build {})", show(current), build.map_or_else(|| "unknown".into(), |b| b.to_string()));
    let _ = writeln!(out, "Target release (cached patching policy): {}", target_text.as_deref().unwrap_or("none set"));

    let indicators = read_indicators();
    let _ = writeln!(out, "\nUpgrade verdicts under HKLM\\{INDICATORS_KEY}:");
    if indicators.is_empty() {
        let _ = writeln!(out, "  (none)");
    }
    for i in &indicators {
        let v = |o: &Option<String>| o.clone().unwrap_or_else(|| "-".into());
        let _ = writeln!(
            out,
            "  {}: UpgEx={} RedReason={} GatedBlockId={} GatedBlockReason={} DestBuildNum={}",
            i.name,
            v(&i.upg_ex),
            v(&i.red_reason),
            v(&i.gated_block_id),
            v(&i.gated_block_reason),
            i.dest_build.map_or_else(|| "-".into(), |b| b.to_string())
        );
    }

    let tasks_output = os_update::run_powershell_within(&format!("{}{TASKS_SCRIPT}", os_update::UTF8_OUTPUT), std::time::Duration::from_secs(60));
    let _ = writeln!(out, "\nCompatibility appraiser tasks:");
    let tasks = match &tasks_output {
        Ok(output) => {
            let text = String::from_utf8_lossy(&output.stdout);
            for line in text.lines().filter(|l| l.trim().starts_with("TASK=")) {
                let _ = writeln!(out, "  {}", line.trim());
            }
            parse_tasks(&text)
        }
        Err(err) => {
            let _ = writeln!(out, "  could not be read: {err:#}");
            AppraiserRun::default()
        }
    };
    let state = State::load();
    let appraiser = newest(tasks, state.appraiser);
    let _ = writeln!(out, "  The appraiser {} (its tasks or this agent's own run, whichever is newer)", appraiser.describe());
    let _ = writeln!(out, "\nSaved state ({}): {}", config::feature_upgrade_repair_path().display(), serde_json::to_string(&state).unwrap_or_default());

    let (Some(target), Some(build), Some(current)) = (target, build, current) else {
        let _ = writeln!(out, "\nNo classification: the target or this PC's release could not be read.");
        return out;
    };
    if current >= target {
        let _ = writeln!(out, "\nThis PC is at or above the target: nothing to do.");
        return out;
    }
    let class = classify(&indicators, build, target, appraiser);
    let _ = writeln!(out, "\nClassification: {}{}", class.word(), class.reason().map(|r| format!(" ({r})")).unwrap_or_default());
    let mut stuck = state.clone();
    stuck.stuck_since.get_or_insert(feature_update::now_epoch());
    let now = feature_update::now_epoch();
    let busy = crate::repair_install::under_way();
    let falcon = crate::security_probe::probe();
    let falcon = falcon_from(Some(&crate::security_agents::check_all(
        &crate::security_agents::providers_with(Vec::new()),
        &falcon,
        crate::security_agents::CHECK_BUDGET,
        "diagnose",
    )
    .into_iter()
    .map(|(entry, _)| entry)
    .collect::<Vec<_>>()));
    let _ = writeln!(out, "CrowdStrike Falcon (this run's own security agent check): {falcon:?}");
    for (unserviced, label) in [(false, "a build Microsoft still services"), (true, "a build Microsoft no longer services")] {
        let facts = Facts { unserviced, iso_busy: busy, falcon, system_repair_running: false };
        let next = match next_step(&class, facts, &stuck, now) {
            Next::Wait(reason) => format!("wait: {reason}"),
            Next::RepairAppraiser => "repair the appraiser (run it in full; if it fails, DISM and SFC, then the appraiser again)".into(),
            Next::IsoUpgrade => format!("upgrade in place from Kintsugi's Windows ISO, no newer than {}", show(Some(target))),
        };
        let _ = writeln!(out, "Next, if Windows Update offers nothing and the server says this is {label}: {next}");
    }
    let _ = writeln!(out, "(The hourly holds still apply first: maintenance mode, Windows Server, waiting updates, a pending restart, another install, mains power, disk and a metered line.)");
    out
}

#[cfg(test)]
mod tests {
    use super::*;

    const BUILD_24H2: u32 = 26100;
    const TARGET: Release = (26, 2);
    const NOW: u64 = 2_000_000_000;
    const DAY: u64 = 24 * 60 * 60;

    fn ran_ok() -> AppraiserRun {
        AppraiserRun { at: Some(NOW - DAY), result: Some(0) }
    }

    /// What the stuck 24H2 PC had: one `UNV` subkey of empty values.
    fn unv_only() -> Vec<Indicator> {
        vec![Indicator { name: "UNV".into(), upg_ex: Some(String::new()), red_reason: Some(String::new()), ..Indicator::default() }]
    }

    fn verdict(upg_ex: &str, red: &str, gated: &str, gated_reason: &str, dest: u32) -> Indicator {
        Indicator {
            name: "GE26H2".into(),
            upg_ex: Some(upg_ex.into()),
            red_reason: Some(red.into()),
            gated_block_id: Some(gated.into()),
            gated_block_reason: Some(gated_reason.into()),
            dest_build: Some(dest),
        }
    }

    fn green() -> Vec<Indicator> {
        vec![verdict("Green", "None", "None", "None", 26300)]
    }

    #[test]
    fn a_unv_only_key_is_no_verdict_however_the_appraiser_last_ran() {
        let never = AppraiserRun { at: None, result: Some(TASK_HAS_NOT_RUN) };
        for appraiser in [never, ran_ok(), AppraiserRun { at: Some(NOW), result: Some(0x8009_2003) }] {
            match classify(&unv_only(), BUILD_24H2, TARGET, appraiser) {
                Class::NoVerdict { reason } => assert!(reason.contains("only an empty UNV entry"), "{reason}"),
                other => panic!("{other:?}"),
            }
        }
        assert!(matches!(classify(&[], BUILD_24H2, TARGET, ran_ok()), Class::NoVerdict { .. }), "no key at all");
    }

    #[test]
    fn a_green_verdict_with_a_working_appraiser_is_fine() {
        assert_eq!(classify(&green(), BUILD_24H2, TARGET, ran_ok()), Class::Fine { verdict: "GE26H2".into() });
    }

    #[test]
    fn a_green_verdict_beside_an_appraiser_that_last_failed_is_no_verdict_and_one_that_never_ran_is_fine() {
        let failed = AppraiserRun { at: Some(NOW), result: Some(0x8009_2003) };
        match classify(&green(), BUILD_24H2, TARGET, failed) {
            Class::NoVerdict { reason } => assert!(reason.contains("0x80092003"), "{reason}"),
            other => panic!("{other:?}"),
        }
        assert!(matches!(classify(&green(), BUILD_24H2, TARGET, AppraiserRun { at: Some(NOW), result: Some(1) }), Class::NoVerdict { .. }), "the express run's result 1");
        assert!(matches!(classify(&green(), BUILD_24H2, TARGET, AppraiserRun::default()), Class::Fine { .. }), "no run read at all");
        assert!(matches!(classify(&green(), BUILD_24H2, TARGET, AppraiserRun { at: None, result: Some(TASK_HAS_NOT_RUN) }), Class::Fine { .. }));
        assert!(matches!(classify(&green(), BUILD_24H2, TARGET, AppraiserRun { at: Some(NOW), result: Some(TASK_RUNNING) }), Class::Fine { .. }), "running is not a failure");
    }

    /// What a real, healthy Windows 11 26H2 PC held as SYSTEM (10 Dec 2026): every value a string, `UNV` with no
    /// values at all, and only the `Exp` task, never run. Seen from a 25H2 or 24H2 build below a 26H2 target, that is
    /// fine and waits for Windows Update; nothing is repaired.
    #[test]
    fn a_real_healthy_pcs_verdicts_with_its_never_run_task_are_fine() {
        let green = |name: &str, dest| Indicator {
            name: name.into(),
            upg_ex: Some("Green".into()),
            red_reason: Some("None".into()),
            gated_block_id: Some("None".into()),
            gated_block_reason: Some("None".into()),
            dest_build: Some(dest),
        };
        let real = vec![green("GE25H2", 26200), green("GE26H2", 26300), Indicator { name: "UNV".into(), ..Indicator::default() }];
        let task = parse_tasks("TASK=Microsoft Compatibility Appraiser Exp||267011\r\n");
        assert_eq!(classify(&real, 26200, TARGET, task), Class::Fine { verdict: "GE26H2".into() });
        assert_eq!(classify(&real, BUILD_24H2, TARGET, task), Class::Fine { verdict: "GE26H2".into() });
        assert_eq!(next_step(&classify(&real, BUILD_24H2, TARGET, task), Facts::default(), &stuck(10), NOW), Next::Wait("Windows judged this PC ready; waiting for Windows Update to offer the upgrade".into()));
    }

    #[test]
    fn a_red_verdict_is_not_eligible_with_windows_own_reason_and_wins_over_a_failed_appraiser() {
        let red = vec![verdict("Red", "CpuFms Tpm", "None", "None", 26300)];
        match classify(&red, 19045, TARGET, AppraiserRun::default()) {
            Class::NotEligible { verdict, reason } => {
                assert_eq!(verdict, "GE26H2");
                assert_eq!(reason, "Windows says CpuFms Tpm");
            }
            other => panic!("{other:?}"),
        }
        let red_no_reason = vec![verdict("RED", "None", "None", "None", 26300)];
        assert!(matches!(classify(&red_no_reason, 19045, TARGET, ran_ok()), Class::NotEligible { reason, .. } if reason.contains("unable")));
    }

    #[test]
    fn a_gated_verdict_is_held_by_microsoft() {
        let gated = vec![verdict("Yellow", "None", "56318982", "Printer driver", 26300)];
        match classify(&gated, BUILD_24H2, TARGET, ran_ok()) {
            Class::Held { reason, .. } => assert_eq!(reason, "safeguard hold 56318982: Printer driver"),
            other => panic!("{other:?}"),
        }
    }

    #[test]
    fn only_a_verdict_above_this_pc_and_no_newer_than_the_target_counts() {
        // A red verdict for a release past the target says nothing about the target.
        let past = vec![verdict("Red", "Tpm", "None", "None", 27000)];
        assert!(matches!(classify(&past, BUILD_24H2, TARGET, ran_ok()), Class::NoVerdict { .. }));
        // An old verdict for the PC's own release neither.
        let own = vec![verdict("Red", "Tpm", "None", "None", BUILD_24H2)];
        assert!(matches!(classify(&own, BUILD_24H2, TARGET, ran_ok()), Class::NoVerdict { .. }));
        // With two, the newest in range: 25H2 red, 26H2 green, target 26H2.
        let mut both = vec![verdict("Red", "Tpm", "None", "None", 26200)];
        both.extend(green());
        both[0].name = "GE25H2".into();
        assert_eq!(classify(&both, BUILD_24H2, TARGET, ran_ok()), Class::Fine { verdict: "GE26H2".into() });
        // Target 25H2 takes the 25H2 one.
        assert!(matches!(classify(&both, BUILD_24H2, (25, 2), ran_ok()), Class::NotEligible { verdict, .. } if verdict == "GE25H2"));
    }

    #[test]
    fn reasons_are_capped_for_the_report() {
        let long = vec![verdict("Red", &"x".repeat(1000), "None", "None", 26300)];
        assert!(matches!(classify(&long, BUILD_24H2, TARGET, ran_ok()), Class::NotEligible { reason, .. } if reason.chars().count() == MAX_REASON));
    }

    #[test]
    fn the_task_lines_give_the_newest_run() {
        let text = "TASK=Microsoft Compatibility Appraiser|1795000000|0\r\nTASK=Microsoft Compatibility Appraiser Exp||267011\r\nnoise\r\n";
        assert_eq!(parse_tasks(text), AppraiserRun { at: Some(1_795_000_000), result: Some(0) });
        let failed = "TASK=Microsoft Compatibility Appraiser Exp|1795000000|1\r\nTASK=Microsoft Compatibility Appraiser|1794000000|0\r\n";
        assert_eq!(parse_tasks(failed), AppraiserRun { at: Some(1_795_000_000), result: Some(1) });
        assert_eq!(parse_tasks("TASK=Microsoft Compatibility Appraiser Exp||267011"), AppraiserRun { at: None, result: Some(TASK_HAS_NOT_RUN) });
        assert_eq!(parse_tasks(""), AppraiserRun::default());
        // The full run's code on the stuck PC, as Task Scheduler prints it unsigned.
        assert_eq!(parse_tasks("TASK=x|1|2148081667").result, Some(0x8009_2003));
    }

    #[test]
    fn this_agents_own_run_counts_when_it_is_newer() {
        let tasks = AppraiserRun { at: Some(10), result: Some(TASK_HAS_NOT_RUN) };
        let own = AppraiserRun { at: Some(20), result: Some(0) };
        assert_eq!(newest(tasks, Some(own)), own);
        assert_eq!(newest(own, Some(tasks)), own);
        assert_eq!(newest(tasks, None), tasks);
    }

    fn no_verdict() -> Class {
        Class::NoVerdict { reason: "x".into() }
    }

    fn stuck(days_ago: u64) -> State {
        State { stuck_since: Some(NOW - days_ago * DAY), ..State::default() }
    }

    #[test]
    fn not_eligible_and_held_never_repair_or_upgrade() {
        let red = Class::NotEligible { verdict: "GE26H2".into(), reason: "Windows says Tpm".into() };
        let held = Class::Held { verdict: "GE26H2".into(), reason: "safeguard hold 1".into() };
        for class in [red, held] {
            for unserviced in [false, true] {
                assert!(matches!(next_step(&class, Facts { unserviced: unserviced, iso_busy: false, ..Facts::default() }, &stuck(30), NOW), Next::Wait(_)), "{class:?}");
            }
        }
    }

    #[test]
    fn no_verdict_repairs_at_once_then_at_most_every_three_days() {
        assert_eq!(next_step(&no_verdict(), Facts { unserviced: false, iso_busy: false, ..Facts::default() }, &stuck(0), NOW), Next::RepairAppraiser);
        let tried = State { repair_first: Some(NOW - DAY), repair_last: Some(NOW - DAY), ..stuck(1) };
        assert!(matches!(next_step(&no_verdict(), Facts { unserviced: false, iso_busy: false, ..Facts::default() }, &tried, NOW), Next::Wait(_)));
        let almost = State { repair_last: Some(NOW - RETRY_SECS + 1), ..tried.clone() };
        assert!(matches!(next_step(&no_verdict(), Facts { unserviced: false, iso_busy: false, ..Facts::default() }, &almost, NOW), Next::Wait(_)));
        let due = State { repair_last: Some(NOW - RETRY_SECS), ..tried };
        assert_eq!(next_step(&no_verdict(), Facts { unserviced: false, iso_busy: false, ..Facts::default() }, &due, NOW), Next::RepairAppraiser);
    }

    #[test]
    fn a_fine_verdict_waits_and_never_repairs() {
        let fine = Class::Fine { verdict: "GE26H2".into() };
        assert!(matches!(next_step(&fine, Facts { unserviced: false, iso_busy: false, ..Facts::default() }, &stuck(30), NOW), Next::Wait(_)));
    }

    #[test]
    fn the_iso_is_only_for_a_build_that_is_no_longer_serviced() {
        let fine = Class::Fine { verdict: "GE26H2".into() };
        let long_tried = State { repair_first: Some(NOW - 10 * DAY), repair_last: Some(NOW - 10 * DAY), ..stuck(10) };
        assert_eq!(next_step(&fine, Facts { unserviced: false, iso_busy: false, ..Facts::default() }, &stuck(10), NOW), Next::Wait("Windows judged this PC ready; waiting for Windows Update to offer the upgrade".into()));
        assert_eq!(next_step(&no_verdict(), Facts { unserviced: false, iso_busy: false, ..Facts::default() }, &long_tried, NOW), Next::RepairAppraiser, "a serviced build is repaired, never upgraded from the ISO");
        assert_eq!(next_step(&fine, Facts { unserviced: true, iso_busy: false, ..Facts::default() }, &stuck(10), NOW), Next::IsoUpgrade);
        assert_eq!(next_step(&no_verdict(), Facts { unserviced: true, iso_busy: false, ..Facts::default() }, &long_tried, NOW), Next::IsoUpgrade);
    }

    #[test]
    fn the_iso_waits_a_few_days_stuck_and_after_the_first_repair() {
        let fine = Class::Fine { verdict: "GE26H2".into() };
        assert!(matches!(next_step(&fine, Facts { unserviced: true, iso_busy: false, ..Facts::default() }, &stuck(2), NOW), Next::Wait(_)), "not stuck long enough");
        assert!(matches!(next_step(&fine, Facts { unserviced: true, iso_busy: false, ..Facts::default() }, &State { stuck_since: Some(NOW - ISO_AFTER_SECS + 1), ..State::default() }, NOW), Next::Wait(_)));
        assert_eq!(next_step(&fine, Facts { unserviced: true, iso_busy: false, ..Facts::default() }, &State { stuck_since: Some(NOW - ISO_AFTER_SECS), ..State::default() }, NOW), Next::IsoUpgrade);
        // No verdict: the repair comes first, and the ISO only ISO_AFTER_SECS after it was first tried.
        assert_eq!(next_step(&no_verdict(), Facts { unserviced: true, iso_busy: false, ..Facts::default() }, &stuck(10), NOW), Next::RepairAppraiser, "never repaired yet");
        let recent = State { repair_first: Some(NOW - DAY), repair_last: Some(NOW - DAY), ..stuck(10) };
        assert!(matches!(next_step(&no_verdict(), Facts { unserviced: true, iso_busy: false, ..Facts::default() }, &recent, NOW), Next::Wait(_)));
        let old = State { repair_first: Some(NOW - ISO_AFTER_SECS), repair_last: Some(NOW - DAY), ..stuck(10) };
        assert_eq!(next_step(&no_verdict(), Facts { unserviced: true, iso_busy: false, ..Facts::default() }, &old, NOW), Next::IsoUpgrade);
    }

    #[test]
    fn the_iso_is_asked_for_once_every_three_days_and_never_while_one_is_under_way() {
        let fine = Class::Fine { verdict: "GE26H2".into() };
        assert!(matches!(next_step(&fine, Facts { unserviced: true, iso_busy: true, ..Facts::default() }, &stuck(10), NOW), Next::Wait(reason) if reason.contains("under way")));
        let asked = State { iso_requested: Some(NOW - DAY), ..stuck(10) };
        assert!(matches!(next_step(&fine, Facts { unserviced: true, iso_busy: false, ..Facts::default() }, &asked, NOW), Next::Wait(_)));
        let asked_long_ago = State { iso_requested: Some(NOW - RETRY_SECS), ..stuck(10) };
        assert_eq!(next_step(&fine, Facts { unserviced: true, iso_busy: false, ..Facts::default() }, &asked_long_ago, NOW), Next::IsoUpgrade);
    }

    fn falcon_entry(status: crate::security_agents::Status) -> crate::security_agents::Entry {
        crate::security_agents::Entry {
            provider: "crowdstrike_falcon".into(),
            status,
            status_reason: None,
            version: None,
            device_id: None,
            cloud_connected: None,
            checked_at: "2026-12-10T00:00:00Z".into(),
            detail: Default::default(),
        }
    }

    #[test]
    fn falcon_is_read_from_the_security_agent_check_and_only_missing_is_absent() {
        use crate::security_agents::Status;
        assert_eq!(falcon_from(None), Falcon::Unknown, "no check since the service started");
        assert_eq!(falcon_from(Some(&[])), Falcon::Absent, "not listed");
        assert_eq!(falcon_from(Some(&[falcon_entry(Status::Missing)])), Falcon::Absent);
        assert_eq!(falcon_from(Some(&[falcon_entry(Status::Unknown)])), Falcon::Unknown);
        for status in [Status::Ok, Status::Stopped, Status::Degraded] {
            assert_eq!(falcon_from(Some(&[falcon_entry(status)])), Falcon::Present, "{status:?}: the boot driver is installed");
        }
        let other = crate::security_agents::Entry { provider: "microsoft_defender".into(), ..falcon_entry(Status::Ok) };
        assert_eq!(falcon_from(Some(&[other])), Falcon::Absent);
    }

    /// Shane, 10 Dec 2026, on Roman's review: skip the ISO rung on a PC with Falcon, since the one ISO run so far rolled
    /// back on its CSBoot.sys. Only that rung: the appraiser repair still runs there.
    #[test]
    fn falcon_skips_the_iso_rung_and_only_it() {
        let fine = Class::Fine { verdict: "GE26H2".into() };
        let due = |falcon| Facts { unserviced: true, falcon, ..Facts::default() };
        // Absent: the ISO, as before.
        assert_eq!(next_step(&fine, due(Falcon::Absent), &stuck(10), NOW), Next::IsoUpgrade);
        // Present: not tried, and the reason says why.
        match next_step(&fine, due(Falcon::Present), &stuck(10), NOW) {
            Next::Wait(reason) => assert!(reason.ends_with(FALCON_ISO_SKIP), "{reason}"),
            other => panic!("{other:?}"),
        }
        // Unknown: waits for the check, never the ISO.
        assert!(matches!(next_step(&fine, due(Falcon::Unknown), &stuck(10), NOW), Next::Wait(reason) if reason.contains("security agent check")));
        // The appraiser repair still runs on a Falcon PC, whether or not the ISO rung would be due.
        assert_eq!(next_step(&no_verdict(), due(Falcon::Present), &stuck(10), NOW), Next::RepairAppraiser);
        let long_tried = State { repair_first: Some(NOW - 10 * DAY), repair_last: Some(NOW - 10 * DAY), ..stuck(10) };
        assert_eq!(next_step(&no_verdict(), due(Falcon::Present), &long_tried, NOW), Next::RepairAppraiser);
        assert_eq!(next_step(&no_verdict(), due(Falcon::Absent), &long_tried, NOW), Next::IsoUpgrade, "without Falcon the ISO comes first");
        // Between repairs a Falcon PC waits, saying both.
        let recent = State { repair_first: Some(NOW - 10 * DAY), repair_last: Some(NOW - DAY), ..stuck(10) };
        assert!(matches!(next_step(&no_verdict(), due(Falcon::Present), &recent, NOW), Next::Wait(reason) if reason.contains("repaired less than three days ago") && reason.ends_with(FALCON_ISO_SKIP)));
        // A serviced build never had the rung, so nothing is said about Falcon.
        assert!(matches!(next_step(&fine, Facts { falcon: Falcon::Present, ..Facts::default() }, &stuck(10), NOW), Next::Wait(reason) if !reason.contains("Falcon")));
    }

    #[test]
    fn the_repair_waits_while_the_investigations_system_repair_runs() {
        let busy = Facts { system_repair_running: true, ..Facts::default() };
        assert!(matches!(next_step(&no_verdict(), busy, &stuck(0), NOW), Next::Wait(reason) if reason.contains("DISM")));
        assert_eq!(next_step(&no_verdict(), Facts::default(), &stuck(0), NOW), Next::RepairAppraiser);
    }

    #[test]
    fn the_report_says_when_the_iso_rung_was_skipped_for_falcon() {
        let state = State { class: Some("verdictFine".into()), iso_skipped: Some(ISO_SKIPPED_FALCON.into()), ..State::default() };
        let json = serde_json::to_string(&report_from(&state, None, NOW).unwrap()).unwrap();
        assert!(json.contains(r#""isoSkipped":"crowdstrikeFalcon""#), "{json}");
        let none = State { class: Some("verdictFine".into()), ..State::default() };
        assert!(!serde_json::to_string(&report_from(&none, None, NOW).unwrap()).unwrap().contains("isoSkipped"));
    }

    #[test]
    fn the_release_table_names_windows_11s_builds_and_nothing_it_does_not_know() {
        assert_eq!(release_build((26, 2)), Some(26300));
        assert_eq!(release_build((25, 2)), Some(26200));
        assert_eq!(release_build((24, 2)), Some(26100));
        assert_eq!(release_build((27, 1)), None);
    }

    #[test]
    fn the_report_is_small_and_carries_the_iso_stage() {
        let state = State {
            class: Some("noVerdict".into()),
            reason: Some("Windows has no upgrade verdict for this PC (only an empty UNV entry); its compatibility appraiser has never run".into()),
            target: Some("26H2".into()),
            appraiser_seen: Some(AppraiserRun { at: Some(1_795_000_000), result: Some(0x8009_2003) }),
            step: Some(Step { name: "isoUpgrade".into(), outcome: "requested".into(), at: 1_795_000_000, detail: None }),
            ..State::default()
        };
        let report = report_from(&state, Some("running"), NOW).unwrap();
        assert_eq!(report.step_outcome.as_deref(), Some("running"));
        assert_eq!(report.appraiser_result.as_deref(), Some("0x80092003"));
        let json = serde_json::to_string(&report).unwrap();
        assert!(json.len() < 600, "{json}");
        assert!(json.contains(r#""class":"noVerdict""#) && json.contains(r#""stepUtc":"#), "{json}");
        assert_eq!(report_from(&State::default(), None, NOW), None, "nothing stuck, nothing sent");
        let appraiser = State { step: Some(Step { name: "appraiser".into(), outcome: "failed".into(), at: 1, detail: None }), ..state };
        assert_eq!(report_from(&appraiser, Some("running"), NOW).unwrap().step_outcome.as_deref(), Some("failed"));
        let ended = State { step: Some(Step { name: "isoUpgrade".into(), outcome: "requested".into(), at: 1, detail: None }), ..appraiser.clone() };
        assert_eq!(report_from(&ended, None, NOW).unwrap().step_outcome.as_deref(), Some("stopped"), "never shown as upgrading once it is not under way");
        let failed = State { step: Some(Step { name: "isoUpgrade".into(), outcome: "failed".into(), at: 1, detail: None }), ..appraiser };
        assert_eq!(report_from(&failed, None, NOW).unwrap().step_outcome.as_deref(), Some("failed"));
    }

    #[test]
    fn a_repair_still_running_past_its_worst_case_is_reported_interrupted() {
        let running = |started: u64| State {
            class: Some("noVerdict".into()),
            step: Some(Step { name: "appraiser".into(), outcome: "running".into(), at: started, detail: None }),
            ..State::default()
        };
        let outcome = |state: &State| report_from(state, None, NOW).unwrap().step_outcome;
        assert_eq!(outcome(&running(NOW - 60)).as_deref(), Some("running"), "a repair under way");
        assert_eq!(outcome(&running(NOW - REPAIR_WORST_CASE_SECS)).as_deref(), Some("running"), "at the worst case it may still be finishing");
        assert_eq!(outcome(&running(NOW - REPAIR_WORST_CASE_SECS - 1)).as_deref(), Some("interrupted"));
        assert_eq!(outcome(&running(NOW - 10 * DAY)).as_deref(), Some("interrupted"), "left by a service restart");
        // The worst case is the appraiser twice and the system repair, each to its budget.
        assert_eq!(REPAIR_WORST_CASE_SECS, 2 * 60 * 60 + 75 * 60);
    }

    #[test]
    fn the_appraiser_budget_leaves_room_over_the_run_measured_on_a_real_pc() {
        // 1202 s as SYSTEM on the test laptop; the budget (3600 s) is about three times that, and never less than twice.
        assert!(APPRAISER_BUDGET.as_secs() >= 2 * 1202, "{APPRAISER_BUDGET:?}");
    }

    #[test]
    fn the_state_file_round_trips_and_an_empty_one_is_nothing_done() {
        let state = State { stuck_since: Some(1), repair_first: Some(2), repair_last: Some(3), iso_requested: Some(4), ..State::default() };
        assert_eq!(serde_json::from_str::<State>(&serde_json::to_string(&state).unwrap()).unwrap(), state);
        assert_eq!(serde_json::from_str::<State>("{}").unwrap(), State::default());
    }
}

/// Against the real machine. The first is read-only and runs on CI's Windows runner (it checks the format, not what a
/// runner happens to hold). The second **runs the compatibility appraiser**, so it is ignored and run only by hand on a
/// test PC, as SYSTEM through a one-off scheduled task: `kintsugi_agent-<hash>.exe
/// feature_repair::real_windows::the_appraiser --ignored --nocapture`. It never runs DISM or SFC.
#[cfg(all(test, windows))]
mod real_windows {
    use super::*;

    #[test]
    fn the_verdicts_and_the_appraiser_tasks_are_read() {
        let indicators = read_indicators();
        let output = os_update::run_powershell_within(&format!("{}{TASKS_SCRIPT}", os_update::UTF8_OUTPUT), std::time::Duration::from_secs(60))
            .expect("the task query should run");
        let text = String::from_utf8_lossy(&output.stdout);
        let tasks = parse_tasks(&text);
        // What this machine holds, for whoever reads the test log.
        println!("indicators: {indicators:#?}\ntask lines:\n{text}\nnewest: {tasks:?} ({})", tasks.describe());
        for line in text.lines().filter(|l| !l.trim().is_empty()) {
            assert!(line.trim().starts_with("TASK="), "the task query printed something else: {line}");
        }
    }

    #[test]
    #[ignore = "runs the compatibility appraiser"]
    fn the_appraiser_runs_and_its_exit_code_is_read() {
        let started = std::time::Instant::now();
        let code = run_appraiser().expect("the appraiser should start");
        println!("the compatibility appraiser exited 0x{code:08X} after {} s", started.elapsed().as_secs());
        let after = parse_tasks(&String::from_utf8_lossy(
            &os_update::run_powershell_within(&format!("{}{TASKS_SCRIPT}", os_update::UTF8_OUTPUT), std::time::Duration::from_secs(60)).unwrap().stdout,
        ));
        println!("its tasks now: {after:?}; indicators now: {:#?}", read_indicators());
    }
}
