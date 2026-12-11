//! Office printers (IP-1089, this agent's half IP-1091): the queues an administrator put on this PC in the Printers screen,
//! installed, adopted and kept right at each hourly check-in, as SYSTEM. Replaces the NinjaOne printer script and Printer
//! Installer Client. The server's half is "Printers" in `src/CLAUDE.md`; the wire shapes are `PrinterDtos.cs` and
//! `PrinterAgentRequests.cs`, mirrored by hand here (see `.claude/rules/hand-mirrored-dtos.md`).
//!
//! **Nothing is acted on until it is checked here.** Each printer carries the server's signature over [`canonical_text`],
//! made when an administrator saved it. The agent rebuilds that text byte for byte and checks it with the key pinned at
//! enrolment, then checks the name, address and driver name against the same patterns `Printer.cs` holds, and the
//! duplex, paper and secure-print words against their closed lists. A printer that fails any of it is dropped and
//! reported `Failed` with the reason. The driver package must be the size and SHA-256 the signed text names.
//!
//! **Values reach PowerShell as data.** `printers.ps1` is embedded and run with `-File`, as `disk_cleanup.ps1` is; the only
//! thing written into its text is the path of its JSON input file, which is this agent's own. Everything from the server
//! goes into that file (UTF-8 with a BOM, which Windows PowerShell 5.1 needs to read anything that is not ASCII), after
//! the checks above. It is killed after [`BUDGET`].
//!
//! **What it may remove is this agent's own list and nothing else.** [`State::managed`] holds every queue name the
//! script reported installed, adopted or updated. A queue is removed only when it is on that list and no longer served,
//! or when a served, verified, successfully installed printer's signed `replaces` names it. Only the queue: ports and
//! drivers are never removed, as the NinjaOne script never removed them.
//!
//! **The default printer is the tray's to set**, because only the person's own process can set their default. The
//! service writes the server's `defaultPrinter` into `default-printer.json` in the state directory (users read, only
//! SYSTEM and Administrators write); the tray calls `SetDefaultPrinterW` once per sign-in when that names a printer
//! that exists ([`set_default_for_this_sign_in`]), and does nothing when it names none, so a PC at home keeps its own.
//!
//! **Print defaults** (a printer's captured print ticket, `Printer.PrintDefaults`) are signed apart from the printer, over
//! [`defaults_canonical_text`], so an agent from before them still verifies the printer. A ticket that fails its own check
//! refuses the whole printer. `printers.ps1` applies it with `Set-PrintConfiguration -PrintTicketXml`, in place of colour,
//! duplex and paper, while the queue is on the configured driver: the ticket holds that driver's whole DEVMODE, which is
//! the only way to reach a setting such as Fujifilm's Output Colour and Job Type.
//!
//! **The Fujifilm Secure Print User ID is the tray's too**, because it is per person: the driver keeps it in HKCU, under
//! the key its queue's `UserEntrySubPath` names, and refuses to send a Secure Print job without one. The service lists
//! the Fujifilm secure print queues in `default-printer.json`; the tray fills each one's empty User ID with the part of the
//! person's Google email before the `@` ([`fill_fujifilm_user_ids`]), and never changes one the person set.
//!
//! **When.** The timer check-in only, after the baselines and before the software-title pass, so in the same check-in
//! the printers are adopted before a Printer Installer Client removal row runs. Never on Windows Server. Reported every
//! run, even with nothing served, so the server knows the PC checked.

use std::fs;
use std::io::Read;
use std::path::{Path, PathBuf};
use std::process::Command;
use std::time::Duration;

use anyhow::{Context, Result};
use serde::{Deserialize, Deserializer, Serialize};

use crate::config::{self, Config};
use crate::identity::AgentIdentity;
use crate::logging;
use crate::os_update;

const SCRIPT: &str = include_str!("printers.ps1");

/// The longest `printers.ps1` may run before it is killed: a slow pnputil or spooler, never the check-in for good.
pub(crate) const BUDGET: Duration = Duration::from_secs(15 * 60);

/// `ReportPrinterResultsCommandValidator.MaxResults`: the agent acts on at most this many printers, so its report always
/// fits.
const MAX_PRINTERS: usize = 200;

/// Well under `ReportPrinterResultsCommandValidator.MaxDetailLength` (8000); the server keeps 1000 of it.
const MAX_DETAIL_CHARS: usize = 2000;

/// The longest a driver package download may take in all, under the script's [`BUDGET`] so the check-in is held for
/// no more than that: a server that trickles bytes fails the download rather than holding the service thread. reqwest's
/// blocking `.timeout()` restarts on every read, so it cannot bound a transfer; it is the stall limit
/// ([`DOWNLOAD_STALL`]) instead, as in `update_repair`. 200 MB in 10 minutes is about 330 KB/s.
const DOWNLOAD_DEADLINE: Duration = Duration::from_secs(10 * 60);
const DOWNLOAD_STALL: Duration = Duration::from_secs(2 * 60);

/// `PrinterDriverPackage.MaxBytes`.
const MAX_PACKAGE_BYTES: u64 = 200 * 1000 * 1000;

/// `Printer.MaxReplaces`.
const MAX_REPLACES: usize = 20;

/// `PrinterDuplex`'s member names, which are `Set-PrintConfiguration -DuplexingMode`'s own values.
const DUPLEX_MODES: [&str; 3] = ["OneSided", "TwoSidedLongEdge", "TwoSidedShortEdge"];

/// `Printer.PaperSizes`, Windows' own `-PaperSize` names.
const PAPER_SIZES: [&str; 5] = ["A4", "A3", "A5", "Letter", "Legal"];

/// `PrinterSecurePrint`'s member names.
const SECURE_PRINT: [&str; 3] = ["None", "Canon", "Fujifilm"];

/// `Printer.MaxPrintDefaultsLength`. A captured print ticket is about 6 KB.
const MAX_PRINT_DEFAULTS_CHARS: usize = 64 * 1024;

/// `GET /api/printers`: `AgentPrintersDto`.
#[derive(Debug, Clone, Default, PartialEq, Eq, Deserialize)]
#[serde(rename_all = "camelCase")]
struct ServedPrinters {
    #[serde(default)]
    printers: Vec<ServedPrinter>,
    #[serde(default)]
    default_printer: Option<String>,
}

/// `AgentPrinterDto`. The words (`duplex`, `paper`, `securePrint`) are strings, never enums, so one a newer server adds
/// refuses that printer rather than failing the whole list.
#[derive(Debug, Clone, PartialEq, Eq, Deserialize)]
#[serde(rename_all = "camelCase")]
struct ServedPrinter {
    id: String,
    name: String,
    address: String,
    driver_name: String,
    driver_sha256: String,
    driver_size_bytes: u64,
    color: bool,
    duplex: String,
    paper: String,
    secure_print: String,
    #[serde(default, deserialize_with = "null_as_empty")]
    replaces: Vec<String>,
    signature: String,
    /// The captured print ticket and the server's signature over [`defaults_canonical_text`], both absent from a server
    /// that predates them.
    #[serde(default)]
    print_defaults: Option<String>,
    #[serde(default)]
    print_defaults_signature: Option<String>,
}

fn null_as_empty<'de, D: Deserializer<'de>>(deserializer: D) -> std::result::Result<Vec<String>, D::Error> {
    Ok(Option::<Vec<String>>::deserialize(deserializer)?.unwrap_or_default())
}

/// `POST /api/printer-results`: `ReportPrinterResultsCommand`.
#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
struct ResultsRequest<'a> {
    serial_number: &'a str,
    results: &'a [PrinterResult],
}

/// `PrinterResultInput`. `state` is `PrinterInstallState`'s member name.
#[derive(Debug, Clone, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
struct PrinterResult {
    printer_id: String,
    state: &'static str,
    detail: String,
}

impl PrinterResult {
    fn installed(id: &str, detail: &str) -> PrinterResult {
        PrinterResult { printer_id: id.to_string(), state: "Installed", detail: cut(detail, MAX_DETAIL_CHARS) }
    }

    fn failed(id: &str, detail: &str) -> PrinterResult {
        PrinterResult { printer_id: id.to_string(), state: "Failed", detail: cut(detail, MAX_DETAIL_CHARS) }
    }
}

/// The queues this agent installed or adopted, kept in `printers.json`, written by the service only.
#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
struct State {
    #[serde(default)]
    managed: Vec<String>,
}

impl State {
    fn load() -> State {
        fs::read_to_string(config::printers_state_path()).ok().and_then(|text| serde_json::from_str(&text).ok()).unwrap_or_default()
    }

    fn save(&self) {
        let path = config::printers_state_path();
        if let Err(err) = serde_json::to_string_pretty(self).map_err(anyhow::Error::from).and_then(|text| fs::write(&path, text).map_err(Into::into)) {
            logging::warn(&format!("printers: could not write {}: {err:#}", path.display()));
        }
    }

    /// After a run: what was removed comes off, what was installed goes on. A queue whose removal failed stays, so it is
    /// tried again next hour.
    fn after_run(&mut self, installed: &[String], removed: &[String]) {
        self.managed.retain(|name| !removed.iter().any(|r| r.eq_ignore_ascii_case(name)));
        for name in installed {
            if !self.managed.iter().any(|m| m.eq_ignore_ascii_case(name)) {
                self.managed.push(name.clone());
            }
        }
        self.managed.sort();
    }
}

/// `default-printer.json`: the queue to make the default, or none, and the Fujifilm secure print queues. Read by the tray.
#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub(crate) struct DefaultPrinter {
    #[serde(default)]
    pub printer: Option<String>,
    /// Verified printers whose secure print is `Fujifilm`, by queue name: the tray fills each one's Secure Print User ID
    /// ([`fill_fujifilm_user_ids`]).
    #[serde(default)]
    pub fujifilm_secure_print: Vec<String>,
}

/// The text a printer's signature covers, byte for byte `Printer.CanonicalTextFor` on the server; `PrinterTests`
/// `TheSignedTextIsFixed` and [`tests::the_signed_text_is_the_servers`] pin the same vector. `replaces` sorts ordinally,
/// which is what `sort` on `String`s does and what the server's `StringComparer.Ordinal` does.
#[allow(clippy::too_many_arguments)]
fn canonical_text(
    name: &str,
    address: &str,
    driver_name: &str,
    driver_sha256: &str,
    color: bool,
    duplex: &str,
    paper: &str,
    secure_print: &str,
    replaces: &[String],
) -> String {
    let mut sorted = replaces.to_vec();
    sorted.sort();
    format!(
        "kintsugi-printer-v1\n{name}\n{address}\n{driver_name}\n{driver_sha256}\n{}\n{duplex}\n{paper}\n{secure_print}\n{}",
        if color { "color" } else { "grayscale" },
        sorted.join(",")
    )
}

/// The text a printer's print defaults' signature covers, byte for byte `Printer.PrintDefaultsCanonicalTextFor`;
/// `PrinterTests.TheSignedDefaultsTextIsFixed` and [`tests::the_defaults_text_is_the_servers`] pin the same vector. The
/// name and driver tie the ticket to its printer, so one printer's ticket cannot be served as another's.
fn defaults_canonical_text(name: &str, driver_name: &str, print_ticket: &str) -> String {
    use sha2::{Digest, Sha256};
    let hash: String = Sha256::digest(print_ticket.as_bytes()).iter().map(|b| format!("{b:02x}")).collect();
    format!("kintsugi-printer-defaults-v1\n{name}\n{driver_name}\n{hash}")
}

/// `Printer.NamePattern`: `^[A-Za-z0-9][A-Za-z0-9 ._()+&-]{0,63}$`.
fn is_name(text: &str) -> bool {
    starts_alphanumeric(text) && text.len() <= 64 && text.bytes().all(|b| b.is_ascii_alphanumeric() || b" ._()+&-".contains(&b))
}

/// `Printer.AddressPattern`: `^[A-Za-z0-9](?:[A-Za-z0-9.-]{0,251}[A-Za-z0-9])?$`, an IPv4 address or a DNS name.
fn is_address(text: &str) -> bool {
    starts_alphanumeric(text)
        && text.len() <= 253
        && text.bytes().last().is_some_and(|b| b.is_ascii_alphanumeric())
        && text.bytes().all(|b| b.is_ascii_alphanumeric() || b == b'.' || b == b'-')
}

/// `Printer.DriverNamePattern`: `^[A-Za-z0-9][A-Za-z0-9 ._()+,&/-]{0,199}$`.
fn is_driver_name(text: &str) -> bool {
    starts_alphanumeric(text) && text.len() <= 200 && text.bytes().all(|b| b.is_ascii_alphanumeric() || b" ._()+,&/-".contains(&b))
}

fn starts_alphanumeric(text: &str) -> bool {
    text.bytes().next().is_some_and(|b| b.is_ascii_alphanumeric())
}

/// A package's SHA-256 as the server stores it: 64 lowercase hex digits. It becomes a folder name and part of a URL.
fn is_sha256(text: &str) -> bool {
    text.len() == 64 && text.bytes().all(|b| b.is_ascii_digit() || (b'a'..=b'f').contains(&b))
}

/// A GUID as .NET writes one (`d`), the only id the report may carry back.
fn is_guid(text: &str) -> bool {
    let parts: Vec<&str> = text.split('-').collect();
    parts.len() == 5 && parts.iter().zip([8, 4, 4, 4, 12]).all(|(part, len)| part.len() == len && part.bytes().all(|b| b.is_ascii_hexdigit()))
}

/// Everything about one printer that does not need the key: the patterns and closed lists, before the signature.
fn check_fields(p: &ServedPrinter) -> std::result::Result<(), String> {
    if !is_name(&p.name) {
        return Err("refused: the queue name is not one Kintsugi accepts".into());
    }
    if !is_address(&p.address) {
        return Err(format!("refused: '{}' is not an address Kintsugi accepts", p.address));
    }
    if !is_driver_name(&p.driver_name) {
        return Err("refused: the driver name is not one Kintsugi accepts".into());
    }
    if !is_sha256(&p.driver_sha256) || p.driver_size_bytes == 0 || p.driver_size_bytes > MAX_PACKAGE_BYTES {
        return Err("refused: the driver package's SHA-256 or size is not one Kintsugi accepts".into());
    }
    if !DUPLEX_MODES.contains(&p.duplex.as_str()) || !PAPER_SIZES.contains(&p.paper.as_str()) || !SECURE_PRINT.contains(&p.secure_print.as_str()) {
        return Err(format!("refused: duplex '{}', paper '{}' or secure print '{}' is not a setting this agent knows", p.duplex, p.paper, p.secure_print));
    }
    if p.replaces.len() > MAX_REPLACES || p.replaces.iter().any(|r| !is_name(r) || r.eq_ignore_ascii_case(&p.name)) {
        return Err("refused: a queue it replaces is not a name Kintsugi accepts".into());
    }
    if let Some(ticket) = &p.print_defaults {
        // PowerShell parses it as XML and the spooler checks it against the driver; this is only the shape.
        if ticket.chars().count() > MAX_PRINT_DEFAULTS_CHARS || !ticket.starts_with('<') || p.print_defaults_signature.is_none() {
            return Err("refused: the print defaults are not a signed print ticket".into());
        }
    }
    Ok(())
}

/// The patterns, then the signatures against the pinned key: the printer's, and its print defaults' when it has some.
fn verify(identity: &AgentIdentity, p: &ServedPrinter) -> std::result::Result<(), String> {
    check_fields(p)?;
    let text = canonical_text(&p.name, &p.address, &p.driver_name, &p.driver_sha256, p.color, &p.duplex, &p.paper, &p.secure_print, &p.replaces);
    crate::identity::verify_artifact_signature(identity, &text, &p.signature)
        .map_err(|err| format!("refused: the printer's signature does not match what Kintsugi signed ({err:#})"))?;
    if let (Some(ticket), Some(signature)) = (&p.print_defaults, &p.print_defaults_signature) {
        crate::identity::verify_artifact_signature(identity, &defaults_canonical_text(&p.name, &p.driver_name, ticket), signature)
            .map_err(|err| format!("refused: the print defaults' signature does not match what Kintsugi signed ({err:#})"))?;
    }
    Ok(())
}

/// One printer as `printers.ps1` reads it from its input file.
#[derive(Debug, Clone, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
struct ScriptPrinter {
    id: String,
    name: String,
    address: String,
    driver_name: String,
    /// The cached package and the folder it unpacks to, when the driver is not installed yet.
    #[serde(skip_serializing_if = "Option::is_none")]
    driver_zip: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    driver_dir: Option<String>,
    color: bool,
    duplex: String,
    paper: String,
    secure_print: String,
    replaces: Vec<String>,
    /// The verified print ticket, applied in place of colour, duplex and paper.
    #[serde(skip_serializing_if = "Option::is_none")]
    print_ticket: Option<String>,
}

#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
struct ScriptInput {
    printers: Vec<ScriptPrinter>,
    /// Managed queues no longer served, to remove.
    remove: Vec<String>,
}

/// The script's `RESULT=` line.
#[derive(Debug, Clone, Default, PartialEq, Eq, Deserialize)]
#[serde(rename_all = "camelCase", default)]
struct ScriptResult {
    error: Option<String>,
    #[serde(deserialize_with = "one_or_many_results")]
    results: Vec<ScriptPrinterResult>,
    #[serde(deserialize_with = "one_or_many")]
    removed: Vec<String>,
    #[serde(deserialize_with = "one_or_many")]
    remove_failed: Vec<String>,
}

#[derive(Debug, Clone, Default, PartialEq, Eq, Deserialize)]
#[serde(default)]
struct ScriptPrinterResult {
    id: String,
    name: String,
    ok: bool,
    detail: String,
}

/// Windows PowerShell 5.1 writes a one-item list as the item itself in some shapes, and an empty one as null.
fn one_or_many<'de, D: Deserializer<'de>>(deserializer: D) -> std::result::Result<Vec<String>, D::Error> {
    #[derive(Deserialize)]
    #[serde(untagged)]
    enum Many {
        One(String),
        Many(Vec<String>),
    }
    Ok(match Option::<Many>::deserialize(deserializer)? {
        None => Vec::new(),
        Some(Many::One(one)) => vec![one],
        Some(Many::Many(many)) => many,
    })
}

fn one_or_many_results<'de, D: Deserializer<'de>>(deserializer: D) -> std::result::Result<Vec<ScriptPrinterResult>, D::Error> {
    #[derive(Deserialize)]
    #[serde(untagged)]
    enum Many {
        One(ScriptPrinterResult),
        Many(Vec<ScriptPrinterResult>),
    }
    Ok(match Option::<Many>::deserialize(deserializer)? {
        None => Vec::new(),
        Some(Many::One(one)) => vec![one],
        Some(Many::Many(many)) => many,
    })
}

/// The last `RESULT=` line of the output.
fn parse_result(stdout: &str) -> Option<ScriptResult> {
    let json = stdout.lines().rev().find_map(|line| line.trim().strip_prefix("RESULT="))?;
    serde_json::from_str(json).ok()
}

/// What the check-in does with printers: fetch, check, install, remove, report. Best-effort: it never fails the check-in.
pub fn run(client: &reqwest::blocking::Client, config: &Config, identity: Option<&AgentIdentity>, serial_number: &str) {
    if crate::system_info::operating_system().is_ok_and(|os| os.contains("Server")) {
        return;
    }
    let Some(identity) = identity else {
        return;
    };
    if let Err(err) = try_run(client, config, identity, serial_number) {
        logging::warn(&format!("printers: {err:#}"));
    }
}

fn try_run(client: &reqwest::blocking::Client, config: &Config, identity: &AgentIdentity, serial_number: &str) -> Result<()> {
    let served = fetch(client, config, serial_number)?;
    let mut state = State::load();
    let plan = plan(&served, &state, |p| verify(identity, p));
    let mut results = plan.refused.clone();

    // The default is written whatever happens below: it names a verified printer or none, and the tray checks the
    // printer exists before it acts.
    write_default(&DefaultPrinter { printer: plan.default_printer.clone(), fujifilm_secure_print: plan.fujifilm_secure_print.clone() });

    if !plan.printers.is_empty() || !plan.remove.is_empty() {
        let installed_drivers = if plan.printers.is_empty() { Vec::new() } else { installed_drivers() };
        let mut input = ScriptInput { printers: Vec::new(), remove: plan.remove.clone() };
        for p in &plan.printers {
            let mut entry = ScriptPrinter {
                id: p.id.clone(),
                name: p.name.clone(),
                address: p.address.clone(),
                driver_name: p.driver_name.clone(),
                driver_zip: None,
                driver_dir: None,
                color: p.color,
                duplex: p.duplex.clone(),
                paper: p.paper.clone(),
                secure_print: p.secure_print.clone(),
                replaces: p.replaces.clone(),
                print_ticket: p.print_defaults.clone(),
            };
            if !installed_drivers.iter().any(|d| d.eq_ignore_ascii_case(&p.driver_name)) {
                match ensure_package(config, identity, &p.driver_sha256, p.driver_size_bytes) {
                    Ok((zip, dir)) => {
                        entry.driver_zip = Some(zip.display().to_string());
                        entry.driver_dir = Some(dir.display().to_string());
                    }
                    Err(err) => {
                        results.push(PrinterResult::failed(&p.id, &format!("the driver package could not be had: {err:#}")));
                        continue;
                    }
                }
            }
            input.printers.push(entry);
        }

        match execute(&input) {
            Ok(outcome) => {
                for p in &input.printers {
                    match outcome.results.iter().find(|r| r.id == p.id) {
                        Some(r) if r.ok => results.push(PrinterResult::installed(&p.id, &r.detail)),
                        Some(r) => results.push(PrinterResult::failed(&p.id, &r.detail)),
                        None => results.push(PrinterResult::failed(&p.id, "the printer script said nothing about this printer")),
                    }
                }
                let installed: Vec<String> = outcome.results.iter().filter(|r| r.ok).map(|r| r.name.clone()).collect();
                state.after_run(&installed, &outcome.removed);
                state.save();
                if !outcome.remove_failed.is_empty() {
                    logging::warn(&format!("printers: could not remove {}; tried again next hour", outcome.remove_failed.join(", ")));
                }
            }
            Err(err) => {
                let detail = format!("the printer script did not finish: {err:#}");
                for p in &input.printers {
                    results.push(PrinterResult::failed(&p.id, &detail));
                }
            }
        }
    }

    report(client, config, serial_number, &results)
}

/// What one run will do, decided from what was served and this agent's own list, with nothing run yet.
#[derive(Debug, Default, PartialEq, Eq)]
struct Plan {
    /// Verified printers to install or keep right.
    printers: Vec<ServedPrinter>,
    /// Printers refused before anything ran, with the reason.
    refused: Vec<PrinterResult>,
    /// Managed queues no longer served.
    remove: Vec<String>,
    default_printer: Option<String>,
    /// Verified printers whose secure print is `Fujifilm`.
    fujifilm_secure_print: Vec<String>,
}

fn plan(served: &ServedPrinters, state: &State, verify: impl Fn(&ServedPrinter) -> std::result::Result<(), String>) -> Plan {
    let mut plan = Plan::default();
    if served.printers.len() > MAX_PRINTERS {
        logging::warn(&format!("printers: {} printers were served; acting on the first {MAX_PRINTERS}", served.printers.len()));
    }
    for p in served.printers.iter().take(MAX_PRINTERS) {
        if !is_guid(&p.id) {
            logging::warn(&format!("printers: refusing a printer whose id is not a GUID: {}", p.id));
            continue;
        }
        match verify(p) {
            Ok(()) if !plan.printers.iter().any(|q: &ServedPrinter| q.name.eq_ignore_ascii_case(&p.name)) => plan.printers.push(p.clone()),
            Ok(()) => plan.refused.push(PrinterResult::failed(&p.id, "refused: another printer served to this PC has the same queue name")),
            Err(reason) => plan.refused.push(PrinterResult::failed(&p.id, &reason)),
        }
    }
    // A name still served in any form is kept, a refused one included: a printer that failed its checks must not get
    // its queue removed by the same failure.
    let still_named = |name: &str| served.printers.iter().any(|p| p.name.eq_ignore_ascii_case(name));
    plan.remove = state.managed.iter().filter(|name| is_name(name) && !still_named(name)).cloned().collect();
    plan.default_printer = served
        .default_printer
        .as_ref()
        .filter(|name| plan.printers.iter().any(|p| p.name == **name))
        .cloned();
    plan.fujifilm_secure_print = plan.printers.iter().filter(|p| p.secure_print == "Fujifilm").map(|p| p.name.clone()).collect();
    plan
}

fn fetch(client: &reqwest::blocking::Client, config: &Config, serial_number: &str) -> Result<ServedPrinters> {
    let response = crate::service::get_with_retry("this PC's printers", || client.get(config.printers_url()).query(&[("serialNumber", serial_number)]))?;
    anyhow::ensure!(response.status().is_success(), "the server refused the printer list (HTTP {})", response.status());
    response.json().context("could not read the printer list")
}

fn report(client: &reqwest::blocking::Client, config: &Config, serial_number: &str, results: &[PrinterResult]) -> Result<()> {
    let request = ResultsRequest { serial_number, results };
    let response = client.post(config.printer_results_url()).json(&request).send().context("the printer report could not be sent")?;
    anyhow::ensure!(response.status().is_success(), "the server rejected the printer report (HTTP {})", response.status());
    let failed = results.iter().filter(|r| r.state == "Failed").count();
    logging::info(&format!("printers: reported {} printer(s), {failed} failed", results.len()));
    Ok(())
}

/// The drivers the spooler has, by name. An empty list when it cannot be read, which only costs a download.
fn installed_drivers() -> Vec<String> {
    let script = format!("{}Get-PrinterDriver -ErrorAction SilentlyContinue | ForEach-Object {{ Write-Output ('DRIVER=' + $_.Name) }}\n", os_update::UTF8_OUTPUT);
    match os_update::run_powershell_within(&script, Duration::from_secs(60)) {
        Ok(output) => String::from_utf8_lossy(&output.stdout).lines().filter_map(|line| line.trim().strip_prefix("DRIVER=")).map(str::to_string).collect(),
        Err(err) => {
            logging::warn(&format!("printers: could not list the installed printer drivers: {err:#}"));
            Vec::new()
        }
    }
}

/// The package for `sha256`, from the cache or downloaded with this PC's certificate, checked against the signed size
/// and hash. Returns the zip and the folder `printers.ps1` unpacks it into.
fn ensure_package(config: &Config, identity: &AgentIdentity, sha256: &str, size: u64) -> Result<(PathBuf, PathBuf)> {
    anyhow::ensure!(is_sha256(sha256), "not a SHA-256: {sha256}");
    let root = config::printer_drivers_dir();
    fs::create_dir_all(&root).with_context(|| format!("could not create {}", root.display()))?;
    crate::identity::restrict_to_system_and_administrators(&root);
    let folder = root.join(sha256);
    let zip = folder.join("driver.zip");
    let unpacked = folder.join("files");
    if fs::metadata(&zip).is_ok_and(|m| m.len() == size) && crate::repair_install::sha256_of(&zip).is_ok_and(|h| h == sha256) {
        return Ok((zip, unpacked));
    }
    // Anything else in the folder is from a package that did not check out, and goes with it.
    let _ = fs::remove_dir_all(&folder);
    fs::create_dir_all(&folder).with_context(|| format!("could not create {}", folder.display()))?;
    let partial = folder.join("driver.zip.partial");
    download(&config.printer_driver_url(sha256), identity, &partial, size)?;
    let got = crate::repair_install::sha256_of(&partial)?;
    if got != sha256 {
        let _ = fs::remove_file(&partial);
        anyhow::bail!("the downloaded package does not match the SHA-256 Kintsugi signed");
    }
    fs::rename(&partial, &zip).with_context(|| format!("could not move the package into {}", zip.display()))?;
    logging::info(&format!("printers: downloaded driver package {sha256} ({size} bytes)"));
    Ok((zip, unpacked))
}

/// Never more than `size` bytes (and never more than [`MAX_PACKAGE_BYTES`]), and never longer than
/// [`DOWNLOAD_DEADLINE`] in all.
fn download(url: &str, identity: &AgentIdentity, path: &Path, size: u64) -> Result<()> {
    let started = std::time::Instant::now();
    let client = crate::identity::build_client(DOWNLOAD_STALL, Some(identity))?;
    let response = client.get(url).send().context("the driver package download request failed")?;
    anyhow::ensure!(response.status().is_success(), "the driver package download was refused (HTTP {})", response.status());
    let mut file = fs::File::create(path).with_context(|| format!("could not create {}", path.display()))?;
    let copied = copy_package(response, &mut file, size, started + DOWNLOAD_DEADLINE)?;
    anyhow::ensure!(copied == size, "the driver package was {copied} bytes, not the {size} Kintsugi signed");
    Ok(())
}

/// The copy itself, apart from the network so it can be tested: `update_repair::copy_capped`, which stops past the cap
/// and fails once `deadline` has passed, checked after every chunk.
fn copy_package(reader: impl Read, writer: &mut impl std::io::Write, size: u64, deadline: std::time::Instant) -> Result<u64> {
    crate::update_repair::copy_capped(reader, writer, size.min(MAX_PACKAGE_BYTES), deadline).context("the driver package download did not finish")
}

/// The script as it is run: where its input is, then the embedded file. The path is this agent's own.
fn script_text(input_path: &Path) -> Result<String> {
    let text = input_path.to_str().context("a path that is not valid Unicode")?;
    anyhow::ensure!(!text.contains('\'') && !text.contains('"') && !text.contains('\n'), "a path with a quote in it: {text}");
    Ok(format!("{}$inputPath = '{text}'\n{SCRIPT}", os_update::UTF8_OUTPUT))
}

/// A script or its input as Windows PowerShell 5.1 reads a UTF-8 file: without the BOM it reads the file in the ANSI code
/// page. Shared with `os_update::write_powershell_file`, which writes the hardware inventory's and hardware check's passes.
pub(crate) fn with_bom(text: &str) -> Vec<u8> {
    let mut bytes = vec![0xEF, 0xBB, 0xBF];
    bytes.extend_from_slice(text.as_bytes());
    bytes
}

/// Writes the input and the script, each with a BOM, runs the script with `-File`, deletes both and reads the result.
/// The whole output is kept in `printers.log`.
fn execute(input: &ScriptInput) -> Result<ScriptResult> {
    let script_path = config::printers_script_path();
    let input_path = config::printers_input_path();
    fs::write(&input_path, with_bom(&serde_json::to_string(input)?)).with_context(|| format!("could not write {}", input_path.display()))?;
    fs::write(&script_path, with_bom(&script_text(&input_path)?)).with_context(|| format!("could not write {}", script_path.display()))?;

    let mut command = Command::new(os_update::POWERSHELL);
    command.args(["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File"]).arg(&script_path);
    let output = os_update::run_within(command, BUDGET);
    let _ = fs::remove_file(&script_path);
    let _ = fs::remove_file(&input_path);
    let output = output.map_err(|err| if os_update::timed_out(&err) { anyhow::anyhow!("it was stopped after {} minutes", BUDGET.as_secs() / 60) } else { err })?;

    let stdout = String::from_utf8_lossy(&output.stdout);
    let stderr = String::from_utf8_lossy(&output.stderr);
    let log = config::printers_log_path();
    if let Err(err) = fs::write(&log, cut(&format!("{stdout}\n--- errors ---\n{stderr}"), 256 * 1024)) {
        logging::warn(&format!("printers: could not write {}: {err}", log.display()));
    }
    let result = parse_result(&stdout).with_context(|| {
        let first_error = stderr.lines().find(|line| !line.trim().is_empty()).unwrap_or("no error output");
        format!("the script printed no result ({})", cut(first_error.trim(), 200))
    })?;
    if let Some(error) = &result.error {
        anyhow::bail!("{error}");
    }
    Ok(result)
}

fn write_default(file: &DefaultPrinter) {
    let path = config::default_printer_path();
    if let Err(err) = serde_json::to_string(file).map_err(anyhow::Error::from).and_then(|text| fs::write(&path, text).map_err(Into::into)) {
        logging::warn(&format!("printers: could not write {}: {err:#}", path.display()));
    }
}

/// The first `max` characters, on a char boundary.
fn cut(text: &str, max: usize) -> String {
    match text.char_indices().nth(max) {
        Some((at, _)) => text[..at].to_string(),
        None => text.to_string(),
    }
}

// ---- The tray's half: the default printer, once per sign-in. ----

/// Whether this sign-in has had its default set, by the logon session's id and the boot it belongs to. A logon id is
/// unique only until a restart, so the boot is kept beside it; the tray restarting after a self-update is the same
/// sign-in and is not set again.
#[derive(Debug, Clone, Copy, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
struct SignIn {
    boot: u64,
    logon_id: u64,
}

impl SignIn {
    /// The same sign-in, allowing a second or two for the boot time, which is worked out from the uptime.
    fn same_as(&self, other: &SignIn) -> bool {
        self.logon_id == other.logon_id && self.boot.abs_diff(other.boot) <= 5
    }
}

/// What the tray should do about the default printer, given `default-printer.json` and whether this sign-in has been
/// done. `None` is nothing.
fn default_to_set(file: Option<&DefaultPrinter>, already_this_sign_in: bool) -> Option<String> {
    if already_this_sign_in {
        return None;
    }
    file?.printer.as_ref().filter(|name| is_name(name)).cloned()
}

/// Run by the tray on a thread of its own: once a minute until it has set this sign-in's default, then never again in
/// this sign-in. Nothing happens while the file names no printer, or names one that is not installed (yet).
pub fn set_default_for_this_sign_in() {
    let Some(sign_in) = current_sign_in() else {
        logging::warn("printers: could not tell which sign-in this is; not setting a default printer");
        return;
    };
    let marker = match config::user_state_dir() {
        Ok(dir) => dir.join("default-printer-set.json"),
        Err(err) => {
            logging::warn(&format!("printers: no state folder for the default printer: {err:#}"));
            return;
        }
    };
    loop {
        let done = fs::read_to_string(&marker).ok().and_then(|text| serde_json::from_str::<SignIn>(&text).ok()).is_some_and(|s| s.same_as(&sign_in));
        if done {
            return;
        }
        if let Some(name) = default_to_set(read_default_file().as_ref(), false) {
            if printer_exists(&name) {
                if set_default(&name) {
                    logging::info(&format!("printers: made {name} the default printer for this sign-in"));
                } else {
                    logging::warn(&format!("printers: Windows would not make {name} the default printer"));
                }
                // Once per sign-in either way: a refusal is not retried every minute.
                if let Err(err) = serde_json::to_string(&sign_in).map_err(anyhow::Error::from).and_then(|t| fs::write(&marker, t).map_err(Into::into)) {
                    logging::warn(&format!("printers: could not write {}: {err:#}", marker.display()));
                }
                return;
            }
        }
        std::thread::sleep(Duration::from_secs(60));
    }
}

/// `default-printer.json` as the service last wrote it, or `None` before it has.
fn read_default_file() -> Option<DefaultPrinter> {
    fs::read_to_string(config::default_printer_path()).ok().and_then(|text| serde_json::from_str(&text).ok())
}

// ---- The tray's half: the Fujifilm Secure Print User ID, once per queue. ----

/// Where the spooler keeps each queue's settings. A Fujifilm queue's `PrinterDriverData\UserEntrySubPath` names the
/// person's own key for it under HKCU, `Software\FUJIFILM\Print Driver Data\<driver>:<GUID>`, different on every install.
const PRINTERS_KEY: &str = r"SYSTEM\CurrentControlSet\Control\Print\Printers";

/// The (default) value the Fujifilm driver writes on a person's key once it has set it up. Without it the driver takes the
/// key for a new one and ignores a User ID already in it (found on the HP test laptop, December 2026).
const FUJIFILM_KEY_MARKER: [u8; 4] = [0x40, 0, 0, 0];

/// A `UserEntrySubPath` this agent will write under: the driver's own folder, so the value cannot steer the tray's writes
/// anywhere else in the person's hive.
fn is_fujifilm_user_key(sub_path: &str) -> bool {
    const PREFIX: &str = r"Software\FUJIFILM\";
    sub_path.len() > PREFIX.len()
        && sub_path.len() <= 255
        && sub_path.is_char_boundary(PREFIX.len())
        && sub_path[..PREFIX.len()].eq_ignore_ascii_case(PREFIX)
        && !sub_path.chars().any(char::is_control)
}

/// The User ID for a person: their Google email before the `@`, the name HTW has always told people to type there. Only
/// letters, digits and `. _ -`, so nothing odd reaches the printer.
fn secure_print_user_id(email: &str) -> Option<String> {
    let local = email.split_once('@')?.0.trim();
    (!local.is_empty() && local.len() <= 64 && local.bytes().all(|b| b.is_ascii_alphanumeric() || b"._-".contains(&b))).then(|| local.to_string())
}

/// What became of one queue's User ID this time round.
#[derive(Debug, PartialEq, Eq)]
enum UserIdFill {
    Wrote,
    AlreadySet,
    /// The queue, or the driver's settings for it, are not there yet.
    NotYet,
}

/// Run by the tray on a thread of its own, for as long as it runs. Once a minute, each queue `default-printer.json` lists
/// under `fujifilmSecurePrint` gets this person's Secure Print User ID if it has none; one the person set is never
/// changed. Each queue is done once per tray process, whatever the outcome, so a refusal is not retried every minute.
pub fn fill_fujifilm_user_ids() {
    let Some(user_id) = crate::outlook_signature::own_gcpw_email().as_deref().and_then(secure_print_user_id) else {
        logging::info("printers: this account has no Google sign-in, so a Fujifilm Secure Print User ID is left to the person");
        return;
    };
    let mut done: Vec<String> = Vec::new();
    loop {
        let queues = read_default_file().map(|f| f.fujifilm_secure_print).unwrap_or_default();
        for queue in queues.iter().filter(|q| is_name(q)) {
            if done.iter().any(|d| d.eq_ignore_ascii_case(queue)) {
                continue;
            }
            match fill_user_id(queue, &user_id) {
                Ok(UserIdFill::NotYet) => continue,
                Ok(UserIdFill::AlreadySet) => {}
                Ok(UserIdFill::Wrote) => logging::info(&format!("printers: filled the Secure Print User ID on {queue}")),
                Err(err) => logging::warn(&format!("printers: could not fill the Secure Print User ID on {queue}: {err}")),
            }
            done.push(queue.clone());
        }
        std::thread::sleep(Duration::from_secs(60));
    }
}

/// One queue: the driver's key for this person, marked as set up, with `UserInfo\SecurePrintUserID` filled when empty.
fn fill_user_id(queue: &str, user_id: &str) -> std::io::Result<UserIdFill> {
    use winreg::enums::{RegType, HKEY_CURRENT_USER, HKEY_LOCAL_MACHINE, KEY_READ};
    use winreg::{RegKey, RegValue};
    let Ok(driver_data) = RegKey::predef(HKEY_LOCAL_MACHINE).open_subkey_with_flags(format!(r"{PRINTERS_KEY}\{queue}\PrinterDriverData"), KEY_READ) else {
        return Ok(UserIdFill::NotYet);
    };
    let Ok(sub_path) = driver_data.get_value::<String, _>("UserEntrySubPath") else {
        return Ok(UserIdFill::NotYet);
    };
    if !is_fujifilm_user_key(&sub_path) {
        return Err(std::io::Error::other("its UserEntrySubPath is not under Software\\FUJIFILM, so it is not a Fujifilm driver's"));
    }
    let (key, _) = RegKey::predef(HKEY_CURRENT_USER).create_subkey(&sub_path)?;
    let (info, _) = key.create_subkey("UserInfo")?;
    if info.get_value::<String, _>("SecurePrintUserID").is_ok_and(|id| !id.trim().is_empty()) {
        return Ok(UserIdFill::AlreadySet);
    }
    if key.get_raw_value("").is_err() {
        key.set_raw_value("", &RegValue { bytes: FUJIFILM_KEY_MARKER.to_vec(), vtype: RegType::REG_BINARY })?;
    }
    info.set_value("SecurePrintUserID", &user_id)?;
    Ok(UserIdFill::Wrote)
}

fn wide(text: &str) -> Vec<u16> {
    text.encode_utf16().chain(std::iter::once(0)).collect()
}

fn printer_exists(name: &str) -> bool {
    use windows_sys::Win32::Foundation::HANDLE;
    use windows_sys::Win32::Graphics::Printing::{ClosePrinter, OpenPrinterW};
    let name = wide(name);
    let mut handle: HANDLE = std::ptr::null_mut();
    // SAFETY: `name` is NUL-terminated and outlives the call; a handle that opens is closed at once.
    unsafe {
        if OpenPrinterW(name.as_ptr(), &mut handle, std::ptr::null()) == 0 {
            return false;
        }
        ClosePrinter(handle);
    }
    true
}

fn set_default(name: &str) -> bool {
    let name = wide(name);
    // SAFETY: `name` is NUL-terminated and outlives the call.
    unsafe { windows_sys::Win32::Graphics::Printing::SetDefaultPrinterW(name.as_ptr()) != 0 }
}

/// This process's logon session (the token's `AuthenticationId`) and the boot it is in.
fn current_sign_in() -> Option<SignIn> {
    use windows_sys::Win32::Foundation::{CloseHandle, HANDLE};
    use windows_sys::Win32::Security::{GetTokenInformation, TokenStatistics, TOKEN_QUERY, TOKEN_STATISTICS};
    use windows_sys::Win32::System::Threading::{GetCurrentProcess, OpenProcessToken};
    let mut token: HANDLE = std::ptr::null_mut();
    // SAFETY: the token handle is closed before returning; the buffer is a TOKEN_STATISTICS of the size passed.
    unsafe {
        if OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &mut token) == 0 {
            return None;
        }
        let mut stats: TOKEN_STATISTICS = std::mem::zeroed();
        let mut returned = 0u32;
        let ok = GetTokenInformation(
            token,
            TokenStatistics,
            (&mut stats as *mut TOKEN_STATISTICS).cast(),
            std::mem::size_of::<TOKEN_STATISTICS>() as u32,
            &mut returned,
        );
        CloseHandle(token);
        if ok == 0 {
            return None;
        }
        let id = stats.AuthenticationId;
        Some(SignIn { boot: crate::repair_install::boot_epoch(), logon_id: ((id.HighPart as u32 as u64) << 32) | u64::from(id.LowPart) })
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    const SHA: &str = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    /// Pinned on both ends: `PrinterTests.TheSignedTextIsFixed` holds the same bytes. Change one side alone and every
    /// agent refuses every printer.
    #[test]
    fn the_signed_text_is_the_servers() {
        assert_eq!(
            canonical_text("OFFICE-COPIER", "192.0.2.10", "Example PCL6 Driver", SHA, false, "TwoSidedLongEdge", "A4", "Canon", &["OLD-B".into(), "OLD-A".into()]),
            format!("kintsugi-printer-v1\nOFFICE-COPIER\n192.0.2.10\nExample PCL6 Driver\n{SHA}\ngrayscale\nTwoSidedLongEdge\nA4\nCanon\nOLD-A,OLD-B")
        );
        assert!(canonical_text("P", "192.0.2.1", "D", SHA, true, "OneSided", "A4", "None", &[]).ends_with("\ncolor\nOneSided\nA4\nNone\n"));
    }

    /// The same values `PrinterTests.ValuesTheAgentsScriptCouldMisreadAreRefused` refuses, and their neighbours.
    #[test]
    fn the_patterns_are_the_servers() {
        for good in ["OFFICE-COPIER", "Level 2 (Colour) & Mono_1.x+", "A"] {
            assert!(is_name(good), "{good}");
        }
        for bad in ["bad\\name", "comma,name", "-leading", " leading", "", "x!", "name\n", "quote'", "star*", &"a".repeat(65)] {
            assert!(!is_name(bad), "{bad:?}");
        }
        assert!(is_name(&"a".repeat(64)));

        for good in ["192.0.2.10", "printer-1.example.com", "a"] {
            assert!(is_address(good), "{good}");
        }
        for bad in ["192.0.2.10; calc", "192.0.2.10.", "-x", "x y", "", "a_b", &"a".repeat(254)] {
            assert!(!is_address(bad), "{bad:?}");
        }

        for good in ["FF Apeos C325z/328df PCL 6", "Example PCL6 Driver", "Canon Generic Plus UFR II"] {
            assert!(is_driver_name(good), "{good}");
        }
        for bad in ["Driver\"; calc", "Driver'", "$(calc)", "", "x\ny", &"a".repeat(201)] {
            assert!(!is_driver_name(bad), "{bad:?}");
        }

        assert!(is_sha256(SHA));
        assert!(!is_sha256(&SHA.to_uppercase()) && !is_sha256("..\\x") && !is_sha256(&SHA[1..]));
        assert!(is_guid("0b9f1c2e-3d4a-4b5c-8d6e-7f8091a2b3c4"));
        assert!(!is_guid("0b9f1c2e-3d4a-4b5c-8d6e") && !is_guid("not-a-guid"));
    }

    fn served(name: &str) -> ServedPrinter {
        ServedPrinter {
            id: "0b9f1c2e-3d4a-4b5c-8d6e-7f8091a2b3c4".into(),
            name: name.into(),
            address: "192.0.2.10".into(),
            driver_name: "Example PCL6 Driver".into(),
            driver_sha256: SHA.into(),
            driver_size_bytes: 1024,
            color: false,
            duplex: "TwoSidedLongEdge".into(),
            paper: "A4".into(),
            secure_print: "None".into(),
            replaces: vec![],
            signature: "c2ln".into(),
            print_defaults: None,
            print_defaults_signature: None,
        }
    }

    #[test]
    fn the_servers_list_parses_and_a_null_replaces_reads_empty() {
        let json = format!(
            r#"{{"printers":[{{"id":"0b9f1c2e-3d4a-4b5c-8d6e-7f8091a2b3c4","name":"OFFICE-COPIER","address":"192.0.2.10","driverName":"Example PCL6 Driver","driverSha256":"{SHA}","driverSizeBytes":1024,"color":false,"duplex":"TwoSidedLongEdge","paper":"A4","securePrint":"None","replaces":null,"signature":"c2ln"}}],"defaultPrinter":"OFFICE-COPIER"}}"#
        );
        let parsed: ServedPrinters = serde_json::from_str(&json).unwrap();
        assert_eq!(parsed.printers, vec![served("OFFICE-COPIER")]);
        assert_eq!(parsed.default_printer.as_deref(), Some("OFFICE-COPIER"));
        assert_eq!(serde_json::from_str::<ServedPrinters>(r#"{"printers":[],"defaultPrinter":null}"#).unwrap(), ServedPrinters::default());
        // A word a newer server adds is a string, so it refuses that printer later rather than failing the whole list here.
        let newer = json.replace("\"TwoSidedLongEdge\"", "\"Booklet\"");
        assert_eq!(serde_json::from_str::<ServedPrinters>(&newer).unwrap().printers[0].duplex, "Booklet");
    }

    #[test]
    fn the_report_is_the_servers_shape() {
        let results = [PrinterResult::installed("0b9f1c2e-3d4a-4b5c-8d6e-7f8091a2b3c4", "installed"), PrinterResult::failed("x", &"é".repeat(3000))];
        let json = serde_json::to_value(ResultsRequest { serial_number: "SERIAL", results: &results }).unwrap();
        assert_eq!(json["serialNumber"], "SERIAL");
        assert_eq!(json["results"][0]["printerId"], "0b9f1c2e-3d4a-4b5c-8d6e-7f8091a2b3c4");
        assert_eq!(json["results"][0]["state"], "Installed");
        assert_eq!(json["results"][1]["state"], "Failed");
        assert_eq!(json["results"][1]["detail"].as_str().unwrap().chars().count(), MAX_DETAIL_CHARS);
        assert_eq!(serde_json::to_value(ResultsRequest { serial_number: "S", results: &[] }).unwrap()["results"], serde_json::json!([]));
    }

    #[test]
    fn fields_outside_the_servers_rules_are_refused_before_the_signature() {
        assert!(check_fields(&served("OFFICE-COPIER")).is_ok());
        let mut bad = served("OFFICE-COPIER");
        bad.address = "192.0.2.10; calc".into();
        assert!(check_fields(&bad).unwrap_err().contains("address"));
        let mut bad = served("OFFICE-COPIER");
        bad.duplex = "Booklet".into();
        assert!(check_fields(&bad).is_err());
        let mut bad = served("OFFICE-COPIER");
        bad.replaces = vec!["office-copier".into()];
        assert!(check_fields(&bad).is_err(), "a printer replacing itself");
        let mut bad = served("OFFICE-COPIER");
        bad.replaces = (0..21).map(|i| format!("OLD-{i}")).collect();
        assert!(check_fields(&bad).is_err());
        let mut bad = served("OFFICE-COPIER");
        bad.driver_size_bytes = MAX_PACKAGE_BYTES + 1;
        assert!(check_fields(&bad).is_err());
    }

    #[test]
    fn a_refused_printer_is_reported_failed_and_its_managed_queue_is_kept() {
        let mut tampered = served("TAMPERED");
        tampered.id = "1b9f1c2e-3d4a-4b5c-8d6e-7f8091a2b3c4".into();
        let list = ServedPrinters { printers: vec![served("OFFICE-COPIER"), tampered], default_printer: Some("TAMPERED".into()) };
        let state = State { managed: vec!["TAMPERED".into(), "GONE".into(), "office-copier".into()] };
        let plan = plan(&list, &state, |p| if p.name == "TAMPERED" { Err("refused: signature".into()) } else { Ok(()) });
        assert_eq!(plan.printers.iter().map(|p| p.name.as_str()).collect::<Vec<_>>(), ["OFFICE-COPIER"]);
        assert_eq!(plan.refused, vec![PrinterResult::failed("1b9f1c2e-3d4a-4b5c-8d6e-7f8091a2b3c4", "refused: signature")]);
        // Only the managed queue nobody serves goes; a refused printer's queue and a served one's (any case) stay.
        assert_eq!(plan.remove, vec!["GONE".to_string()]);
        // The default must be a verified printer.
        assert_eq!(plan.default_printer, None);
    }

    #[test]
    fn nothing_served_removes_every_managed_queue_and_nothing_else() {
        let state = State { managed: vec!["A".into(), "B".into()] };
        let plan = plan(&ServedPrinters::default(), &state, |_| Ok(()));
        assert_eq!(plan.remove, vec!["A".to_string(), "B".to_string()]);
        assert!(plan.printers.is_empty() && plan.refused.is_empty() && plan.default_printer.is_none());
        assert_eq!(plan_with_nothing_managed(), Plan::default());
    }

    fn plan_with_nothing_managed() -> Plan {
        plan(&ServedPrinters::default(), &State::default(), |_| Ok(()))
    }

    #[test]
    fn a_second_printer_with_the_same_queue_name_is_refused() {
        let mut twin = served("office-copier");
        twin.id = "2b9f1c2e-3d4a-4b5c-8d6e-7f8091a2b3c4".into();
        let list = ServedPrinters { printers: vec![served("OFFICE-COPIER"), twin], default_printer: Some("OFFICE-COPIER".into()) };
        let plan = plan(&list, &State::default(), |_| Ok(()));
        assert_eq!(plan.printers.len(), 1);
        assert_eq!(plan.refused.len(), 1);
        assert_eq!(plan.default_printer.as_deref(), Some("OFFICE-COPIER"));
    }

    #[test]
    fn the_managed_list_takes_what_was_installed_and_drops_what_was_removed() {
        let mut state = State { managed: vec!["OLD".into(), "KEEP".into()] };
        state.after_run(&["NEW".into(), "keep".into()], &["old".into()]);
        assert_eq!(state.managed, vec!["KEEP".to_string(), "NEW".to_string()]);
        assert_eq!(serde_json::from_str::<State>("{}").unwrap(), State::default());
    }

    #[test]
    fn the_scripts_result_takes_powershells_list_shapes() {
        let one = r#"RESULT={"results":{"id":"a","name":"P","ok":true,"detail":"installed"},"removed":"OLD","removeFailed":null}"#;
        let parsed = parse_result(&format!("noise\n{one}\n")).unwrap();
        assert_eq!(parsed.results.len(), 1);
        assert!(parsed.results[0].ok);
        assert_eq!(parsed.removed, vec!["OLD".to_string()]);
        assert!(parsed.remove_failed.is_empty());
        let many = r#"RESULT={"results":[{"id":"a","name":"P","ok":false,"detail":"x"},{"id":"b","name":"Q","ok":true,"detail":"y"}],"removed":[],"removeFailed":[]}"#;
        assert_eq!(parse_result(many).unwrap().results.len(), 2);
        assert_eq!(parse_result(r#"RESULT={"error":"bad input"}"#).unwrap().error.as_deref(), Some("bad input"));
        assert!(parse_result("no result").is_none());
    }

    #[test]
    fn the_input_reaches_the_script_as_a_file_and_never_as_its_text() {
        let script = script_text(Path::new(r"C:\ProgramData\Kintsugi\kintsugi-agent\printers-input.json")).unwrap();
        assert!(script.contains(r"$inputPath = 'C:\ProgramData\Kintsugi\kintsugi-agent\printers-input.json'"));
        assert!(script.ends_with(SCRIPT));
        assert!(script_text(Path::new(r"C:\it's\input.json")).is_err());
        assert!(SCRIPT.is_ascii(), "Windows PowerShell 5.1 reads a script without a BOM in the ANSI code page");
        assert_eq!(&with_bom("x")[..3], &[0xEF, 0xBB, 0xBF]);
        // The script's own fixed names, which nothing from the server can change.
        assert!(SCRIPT.contains("'IP_' + $p.address"));
        assert!(SCRIPT.contains("$NINJA_DEFAULT_PRINTER_TASK = 'HTW-SetDefaultPrinter'"));
        assert!(SCRIPT.contains("$ARM64_FALLBACK_DRIVER = 'Microsoft PCL6 Class Driver'"));
        // Never a port or a driver removed.
        assert!(!SCRIPT.contains("Remove-PrinterPort") && !SCRIPT.contains("Remove-PrinterDriver"));
    }

    #[test]
    fn the_input_file_names_what_the_script_reads() {
        let input = ScriptInput {
            printers: vec![ScriptPrinter {
                id: "a".into(),
                name: "P".into(),
                address: "192.0.2.10".into(),
                driver_name: "D".into(),
                driver_zip: None,
                driver_dir: None,
                color: true,
                duplex: "OneSided".into(),
                paper: "A4".into(),
                secure_print: "Canon".into(),
                replaces: vec!["OLD".into()],
                print_ticket: None,
            }],
            remove: vec!["GONE".into()],
        };
        let json = serde_json::to_value(&input).unwrap();
        for key in ["id", "name", "address", "driverName", "color", "duplex", "paper", "securePrint", "replaces"] {
            assert!(json["printers"][0].get(key).is_some(), "{key}");
            assert!(SCRIPT.contains(&format!("$p.{key}")), "printers.ps1 reads {key}");
        }
        assert!(json["printers"][0].get("driverZip").is_none() && json["printers"][0].get("printTicket").is_none());
        assert!(SCRIPT.contains("$p.printTicket"));
        assert!(SCRIPT.contains("$p.driverZip") && SCRIPT.contains("$p.driverDir") && SCRIPT.contains("$in.remove"));
        assert_eq!(json["remove"], serde_json::json!(["GONE"]));
    }

    #[test]
    fn the_default_is_set_once_per_sign_in_and_only_when_named() {
        let named = DefaultPrinter { printer: Some("OFFICE-COPIER".into()), ..Default::default() };
        assert_eq!(default_to_set(Some(&named), false).as_deref(), Some("OFFICE-COPIER"));
        assert_eq!(default_to_set(Some(&named), true), None);
        assert_eq!(default_to_set(Some(&DefaultPrinter::default()), false), None);
        assert_eq!(default_to_set(None, false), None);
        assert_eq!(default_to_set(Some(&DefaultPrinter { printer: Some("bad\\name".into()), ..Default::default() }), false), None);
        // A file written before the Fujifilm list reads as none.
        assert_eq!(serde_json::from_str::<DefaultPrinter>(r#"{"printer":null}"#).unwrap(), DefaultPrinter::default());

        let sign_in = SignIn { boot: 1000, logon_id: 42 };
        assert!(sign_in.same_as(&SignIn { boot: 1002, logon_id: 42 }), "the boot time jitters by a second");
        assert!(!sign_in.same_as(&SignIn { boot: 1000, logon_id: 43 }));
        assert!(!sign_in.same_as(&SignIn { boot: 90_000, logon_id: 42 }), "a logon id is reused after a restart");
    }

    fn sign_text(text: &str) -> String {
        use base64::Engine;
        use p256::ecdsa::signature::Signer;
        let key = p256::ecdsa::SigningKey::from_bytes(&[0x11; 32].into()).unwrap();
        let signature: p256::ecdsa::Signature = key.sign(text.as_bytes());
        base64::engine::general_purpose::STANDARD.encode(signature.to_der().as_bytes())
    }

    fn signed(p: &ServedPrinter) -> ServedPrinter {
        let text = canonical_text(&p.name, &p.address, &p.driver_name, &p.driver_sha256, p.color, &p.duplex, &p.paper, &p.secure_print, &p.replaces);
        ServedPrinter { signature: sign_text(&text), ..p.clone() }
    }

    const TICKET: &str =
        r#"<psf:PrintTicket xmlns:psf="http://schemas.microsoft.com/windows/2003/08/printing/printschemaframework" version="1"/>"#;

    /// Pinned on both ends: `PrinterTests.TheSignedDefaultsTextIsFixed` holds the same bytes, the ticket's SHA-256 included.
    #[test]
    fn the_defaults_text_is_the_servers() {
        assert_eq!(
            defaults_canonical_text("OFFICE-COPIER", "Example PCL6 Driver", TICKET),
            "kintsugi-printer-defaults-v1\nOFFICE-COPIER\nExample PCL6 Driver\na03476d109f6336490b53dfd335e3ca8c88d3040f3fa820f3590716006e76bf3"
        );
    }

    /// The defaults carry their own signature: checked when present, and a printer without them verifies as before.
    #[test]
    fn print_defaults_are_checked_against_their_own_signature() {
        let good = signed(&served("OFFICE-COPIER"));
        assert_eq!(verify(&identity(), &good), Ok(()), "a server that sends no print defaults");
        let with = ServedPrinter {
            print_defaults: Some(TICKET.into()),
            print_defaults_signature: Some(sign_text(&defaults_canonical_text("OFFICE-COPIER", "Example PCL6 Driver", TICKET))),
            ..good.clone()
        };
        assert_eq!(verify(&identity(), &with), Ok(()));

        let refused = [
            ServedPrinter { print_defaults: Some(TICKET.replace("version=\"1\"", "version=\"2\"")), ..with.clone() },
            ServedPrinter { print_defaults_signature: None, ..with.clone() },
            ServedPrinter { print_defaults_signature: Some(sign_text(&defaults_canonical_text("OTHER-COPIER", "Example PCL6 Driver", TICKET))), ..with.clone() },
            ServedPrinter { print_defaults: Some(format!("<{}", "x".repeat(MAX_PRINT_DEFAULTS_CHARS))), ..with.clone() },
            ServedPrinter { print_defaults: Some("not a ticket".into()), ..with.clone() },
        ];
        for printer in refused {
            let reason = verify(&identity(), &printer).unwrap_err();
            assert!(reason.starts_with("refused:") && reason.contains("print defaults"), "{reason}");
        }

        // A verified ticket reaches the script; only Fujifilm secure print queues reach the tray's list.
        let fujifilm = signed(&ServedPrinter { id: "1b9f1c2e-3d4a-4b5c-8d6e-7f8091a2b3c4".into(), secure_print: "Fujifilm".into(), ..served("SECURE-COPIER") });
        let plan = plan(&ServedPrinters { printers: vec![with, fujifilm], default_printer: None }, &State::default(), |p| verify(&identity(), p));
        assert_eq!(plan.printers[0].print_defaults.as_deref(), Some(TICKET));
        assert_eq!(plan.fujifilm_secure_print, vec!["SECURE-COPIER".to_string()]);
    }

    #[test]
    fn the_secure_print_user_id_is_the_email_before_the_at_and_only_under_fujifilms_key() {
        assert_eq!(secure_print_user_id("jo.citizen@example.com").as_deref(), Some("jo.citizen"));
        assert_eq!(secure_print_user_id(" jo_c-1@example.com").as_deref(), Some("jo_c-1"));
        for bad in ["no-at-sign", "@example.com", "jo citizen@example.com", "jo'c@example.com", "jö@example.com"] {
            assert_eq!(secure_print_user_id(bad), None, "{bad}");
        }

        assert!(is_fujifilm_user_key(r"Software\FUJIFILM\Print Driver Data\FF Apeos C4571 PCL 6:{0B9F1C2E-3D4A-4B5C-8D6E-7F8091A2B3C4}"));
        assert!(is_fujifilm_user_key(r"SOFTWARE\fujifilm\x"));
        for bad in [r"Software\FUJIFILM\", r"Software\Microsoft\Windows\CurrentVersion\Run", r"Software\FUJIFILMX\y", "Software\\FUJIFILM\\a\nb", ""] {
            assert!(!is_fujifilm_user_key(bad), "{bad:?}");
        }
        // The script no longer writes Fujifilm's AccountMode, which its drivers never read.
        assert!(!SCRIPT.contains("'AccountMode'"));
    }

    fn identity() -> AgentIdentity {
        use p256::pkcs8::EncodePublicKey;
        let key = p256::ecdsa::SigningKey::from_bytes(&[0x11; 32].into()).unwrap();
        AgentIdentity {
            certificate_pem: String::new(),
            private_key_pem: String::new(),
            artifact_signing_public_key_pem: key.verifying_key().to_public_key_pem(Default::default()).unwrap(),
        }
    }

    /// What a database edit looks like from here: a signed printer with any signed field changed after signing.
    #[test]
    fn a_printer_changed_after_signing_is_refused() {
        let mut good = served("OFFICE-COPIER");
        good.replaces = vec!["OLD-B".into(), "OLD-A".into()];
        let good = signed(&good);
        assert_eq!(verify(&identity(), &good), Ok(()));
        // The order of the replaced queues does not matter: both ends sort them.
        assert_eq!(verify(&identity(), &ServedPrinter { replaces: vec!["OLD-A".into(), "OLD-B".into()], ..good.clone() }), Ok(()));

        let tampered = [
            ServedPrinter { address: "192.0.2.99".into(), ..good.clone() },
            ServedPrinter { driver_name: "Another Driver".into(), ..good.clone() },
            ServedPrinter { driver_sha256: "f".repeat(64), ..good.clone() },
            ServedPrinter { color: true, ..good.clone() },
            ServedPrinter { secure_print: "Fujifilm".into(), ..good.clone() },
            ServedPrinter { replaces: vec!["OLD-A".into(), "OLD-B".into(), "SOMEONE-ELSES".into()], ..good.clone() },
            ServedPrinter { name: "OFFICE-COPIER-2".into(), ..good.clone() },
            ServedPrinter { signature: "not base64!".into(), ..good.clone() },
        ];
        for printer in tampered {
            let reason = verify(&identity(), &printer).unwrap_err();
            assert!(reason.starts_with("refused:"), "{reason}");
        }
        // And the plan reports it failed rather than acting on it.
        let list = ServedPrinters { printers: vec![ServedPrinter { address: "192.0.2.99".into(), ..good.clone() }], default_printer: None };
        let plan = plan(&list, &State::default(), |p| verify(&identity(), p));
        assert!(plan.printers.is_empty());
        assert_eq!(plan.refused.len(), 1);
        assert!(plan.refused[0].detail.contains("signature"));
    }

    /// A line `printers.ps1` printed as SYSTEM on the HP test laptop (made-up queues), escapes and all.
    #[test]
    fn a_result_the_script_printed_on_a_real_pc_parses() {
        let line = r#"RESULT={"removeFailed":[],"removed":["KINTSUGI-TEST-OLD"],"results":[{"detail":"installed; driver Canon Generic Plus PCL6; port IP_192.0.2.10","ok":true,"name":"KINTSUGI-TEST-NEW","id":"5dc049a4-344f-4375-b33c-a80f15b96acd"},{"detail":"updated (port IP_192.0.2.30 -> IP_192.0.2.31); driver Generic Universal PCL; port IP_192.0.2.31","ok":true,"name":"KINTSUGI-TEST-REPOINT","id":"d93f0754-ac8c-4701-bec7-3e7e377d4779"},{"detail":"driver 'No Such Driver X1' could not be installed from its package (the INF must declare exactly that name)","ok":false,"name":"KINTSUGI-TEST-BADDRIVER","id":"b63cf1aa-b360-4fbd-934e-80ce35de5576"}]}"#;
        let parsed = parse_result(line).unwrap();
        assert_eq!(parsed.removed, vec!["KINTSUGI-TEST-OLD".to_string()]);
        assert_eq!(parsed.results.len(), 3);
        assert!(parsed.results[1].detail.contains("IP_192.0.2.30 -> IP_192.0.2.31"));
        assert!(!parsed.results[2].ok && parsed.results[2].detail.starts_with("driver 'No Such Driver X1'"));
    }

    /// The tray's half on a real PC, as the signed-in person: `cargo test -- --ignored live_default_printer` with
    /// `default-printer.json` already naming an installed queue. It sets that person's default, so run it on a test PC.
    #[test]
    #[ignore]
    fn live_default_printer_is_set_once_per_sign_in() {
        assert!(current_sign_in().is_some());
        assert!(printer_exists("Microsoft Print to PDF"));
        assert!(!printer_exists("KINTSUGI-NO-SUCH-QUEUE"));
        let marker = config::user_state_dir().unwrap().join("default-printer-set.json");
        let _ = fs::remove_file(&marker);
        set_default_for_this_sign_in();
        let written: SignIn = serde_json::from_str(&fs::read_to_string(&marker).unwrap()).unwrap();
        assert!(written.same_as(&current_sign_in().unwrap()));
        // The second call in the same sign-in returns at once without touching the default.
        set_default_for_this_sign_in();
    }

    /// The tray's Fujifilm half on a real PC, as the signed-in person, with the queue named:
    /// `KINTSUGI_TEST_FUJIFILM_QUEUE=<queue> cargo test -- --ignored live_fujifilm`. It deletes that person's driver key
    /// for the queue, as somebody who never printed to it has none, then fills it. Run it on a test PC.
    #[test]
    #[ignore]
    fn live_fujifilm_user_id_is_filled_once_and_marked() {
        use winreg::enums::{HKEY_CURRENT_USER, HKEY_LOCAL_MACHINE};
        use winreg::RegKey;
        let queue = std::env::var("KINTSUGI_TEST_FUJIFILM_QUEUE").expect("name a Fujifilm queue installed on this PC");
        let user_id = crate::outlook_signature::own_gcpw_email().as_deref().and_then(secure_print_user_id).expect("an account signed in with Google");
        let driver_data = RegKey::predef(HKEY_LOCAL_MACHINE).open_subkey(format!(r"{PRINTERS_KEY}\{queue}\PrinterDriverData")).unwrap();
        let sub_path: String = driver_data.get_value("UserEntrySubPath").unwrap();
        let _ = RegKey::predef(HKEY_CURRENT_USER).delete_subkey_all(&sub_path);

        assert_eq!(fill_user_id(&queue, &user_id).unwrap(), UserIdFill::Wrote);
        assert_eq!(fill_user_id(&queue, &user_id).unwrap(), UserIdFill::AlreadySet);
        let key = RegKey::predef(HKEY_CURRENT_USER).open_subkey(&sub_path).unwrap();
        assert_eq!(key.get_raw_value("").unwrap().bytes, FUJIFILM_KEY_MARKER);
        assert_eq!(key.open_subkey("UserInfo").unwrap().get_value::<String, _>("SecurePrintUserID").unwrap(), user_id);
        assert_eq!(fill_user_id("KINTSUGI-NO-SUCH-QUEUE", &user_id).unwrap(), UserIdFill::NotYet);
    }

    /// A server that keeps sending, slowly, fails at the deadline rather than holding the service thread; one that
    /// sends more than the signed size is cut off.
    #[test]
    fn a_trickling_download_fails_at_its_deadline() {
        struct Drip;
        impl Read for Drip {
            fn read(&mut self, buf: &mut [u8]) -> std::io::Result<usize> {
                std::thread::sleep(Duration::from_millis(20));
                buf[0] = 1;
                Ok(1)
            }
        }
        let mut out = Vec::new();
        let err = copy_package(Drip, &mut out, 1024, std::time::Instant::now() + Duration::from_millis(100)).unwrap_err();
        assert!(format!("{err:#}").contains("longer than the time allowed"), "{err:#}");
        assert!(out.len() < 100, "it stopped soon after the deadline: {}", out.len());

        let later = std::time::Instant::now() + Duration::from_secs(60);
        assert_eq!(copy_package(&b"abcd"[..], &mut Vec::new(), 4, later).unwrap(), 4);
        assert!(copy_package(&b"abcde"[..], &mut Vec::new(), 4, later).is_err(), "more than the signed size");
        assert!(DOWNLOAD_DEADLINE < BUDGET, "the download stays under the script's own budget");
    }

    /// The port check runs before anything changes, on both paths, with a fixed message and no cmdlet that does not exist.
    #[test]
    fn a_port_pointing_elsewhere_fails_the_printer_before_anything_changes() {
        assert!(!SCRIPT.contains("Set-PrinterPort"), "PrintManagement has no Set-PrinterPort");
        let install = SCRIPT.find("function Install-OnePrinter").unwrap();
        let check = SCRIPT[install..].find("Assert-PortAddress $portName $p.address").map(|at| install + at).unwrap();
        let first_change = SCRIPT[install..].find("Get-Printer -Name $p.name").map(|at| install + at).unwrap();
        assert!(check < first_change, "checked before the queue is looked at or changed");
        assert!(SCRIPT.contains("already exists and $points, not $address; the queue was not installed or changed"));
    }

    #[test]
    fn cut_keeps_whole_characters() {
        assert_eq!(cut("héllo", 2), "hé");
        assert_eq!(cut("hi", 10), "hi");
    }
}
