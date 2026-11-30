//! Reads a UEFI Common Platform Error Record (CPER), the binary that a WHEA-Logger fatal event (1 or
//! 18) carries as its `RawData`, so the investigation can say *what* failed instead of "a fatal hardware
//! error occurred".
//!
//! Event Viewer shows that record as hex and nothing else, so before this nobody, person or AI, could
//! read it. Pure and allocation-light: bytes in, a [`Record`] out, `None` for anything that is not a
//! CPER record. Every offset is bounds-checked, because the bytes come from an event log any local
//! administrator can write to. Layouts and GUIDs are from the UEFI specification, appendix N; the Linux
//! kernel's `include/linux/cper.h` has the same constants.
//!
//! What the HP test laptop showed (hardware_check.rs uses it): its fatal records are `BOOT` notifications
//! with six "Firmware Error Record Reference" sections each, which on these Intel laptops point at the
//! SoC's crash log. That reads as "the firmware recorded a crash after a hang or a hard power-off", not
//! as memory or processor, which is the most useful single fact about those machines.

use serde::Serialize;

const HEADER_LEN: usize = 128;
const DESCRIPTOR_LEN: usize = 72;
/// More sections than this in one record is not a record worth reading further: each is reported, and
/// the hardware object has a size cap of its own.
pub const MAX_SECTIONS: usize = 16;
const MAX_DETAIL: usize = 200;

/// One decoded record: how the platform raised it and what each section says.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Record {
    /// `MCE`, `CMC`, `NMI`, `PCIe`, `BOOT`, `INIT` or `other`.
    pub notify: &'static str,
    pub sections: Vec<Section>,
}

/// One section, in the shape it goes to the server in (`hardware.fatalErrors[].sections[]`).
#[derive(Debug, Clone, PartialEq, Eq, Serialize)]
pub struct Section {
    /// `processor`, `memory`, `pcie`, `firmware-crashlog` or `other`.
    pub kind: &'static str,
    /// `recoverable`, `fatal`, `corrected` or `informational`.
    pub severity: &'static str,
    /// The field-replaceable unit's own text, when the firmware filled it in.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub fru: Option<String>,
    /// What the section body says, when it says anything readable: the processor check types, the
    /// memory card/module/bank, the PCIe device and where it is.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub detail: Option<String>,
}

const SECTION_PROCESSOR_GENERIC: &str = "9876ccad-47b4-4bdb-b65e-16f193c4f3db";
const SECTION_PROCESSOR_X86: &str = "dc3ea0b0-a144-4797-b95b-53fa242b6e1d";
const SECTION_PROCESSOR_ARM: &str = "e19e3d16-bc11-11e4-9caa-c2051d5d46b0";
const SECTION_MEMORY: &str = "a5bc1114-6f64-4ede-b863-3e83ed7c83b1";
const SECTION_MEMORY_2: &str = "61ec04fc-48e6-d813-25c9-8daa44750b12";
const SECTION_PCIE: &str = "d995e954-bbc1-430f-ad91-b44dcb3c6f35";
const SECTION_FIRMWARE_REFERENCE: &str = "81212a96-09ed-4996-9471-8d729c8e69ed";

/// Parses one record. `None` when `bytes` is not one: too short, or the signature is not `CPER` and
/// `0xFFFFFFFF`. A section whose descriptor runs past the end stops the list; one whose body does is
/// kept without a detail.
pub fn parse(bytes: &[u8]) -> Option<Record> {
    if bytes.len() < HEADER_LEN || bytes.get(0..4)? != b"CPER" || u32_at(bytes, 6)? != 0xFFFF_FFFF {
        return None;
    }
    let count = (u16_at(bytes, 10)? as usize).min(MAX_SECTIONS);
    let notify = notify_name(&guid_at(bytes, 80)?);

    let sections = (0..count)
        .map_while(|i| {
            let at = HEADER_LEN + i * DESCRIPTOR_LEN;
            let descriptor = bytes.get(at..at + DESCRIPTOR_LEN)?;
            let offset = u32_at(descriptor, 0)? as usize;
            let length = u32_at(descriptor, 4)? as usize;
            let type_guid = guid_at(descriptor, 16)?;
            // Bit 1 of the descriptor's validation bits: the FRU text is valid.
            let fru = (descriptor[10] & 0x02 != 0).then(|| ascii(&descriptor[52..72])).flatten();
            let body = offset.checked_add(length).and_then(|end| bytes.get(offset..end));
            let (kind, detail) = describe(&type_guid, body);
            Some(Section { kind, severity: severity_name(u32_at(descriptor, 48)?), fru, detail: detail.map(|d| cut(&d, MAX_DETAIL)) })
        })
        .collect();

    Some(Record { notify, sections })
}

fn notify_name(guid: &str) -> &'static str {
    match guid {
        "e8f56ffe-919c-4cc5-ba88-65abe14913bb" => "MCE",
        "2dce8bb1-bdd7-450e-b9ad-9cf4ebd4f890" => "CMC",
        "5bad89ff-b7e6-42c9-814a-cf2485d6e98a" => "NMI",
        "cf93c01f-1a16-4dfc-b8bc-9c4daf67c104" => "PCIe",
        "3d61a466-ab40-409a-a698-f362d464b38f" => "BOOT",
        "cc5263e8-9308-454a-89d0-340bd39bc98e" => "INIT",
        _ => "other",
    }
}

fn severity_name(value: u32) -> &'static str {
    match value {
        0 => "recoverable",
        1 => "fatal",
        2 => "corrected",
        _ => "informational",
    }
}

/// The section's kind, and what its body says when it can be read.
fn describe(type_guid: &str, body: Option<&[u8]>) -> (&'static str, Option<String>) {
    match type_guid {
        SECTION_PROCESSOR_X86 => ("processor", body.and_then(x86_processor)),
        SECTION_PROCESSOR_GENERIC => ("processor", body.and_then(generic_processor)),
        SECTION_PROCESSOR_ARM => ("processor", Some("ARM processor".to_string())),
        SECTION_MEMORY | SECTION_MEMORY_2 => ("memory", body.and_then(memory)),
        SECTION_PCIE => ("pcie", body.and_then(pcie)),
        SECTION_FIRMWARE_REFERENCE => ("firmware-crashlog", body.and_then(firmware_reference)),
        _ => ("other", Some(format!("section type {type_guid}"))),
    }
}

/// The x86/x64 processor section: which checks the error-information structures report (UEFI N.2.4.2),
/// and the local APIC id when valid.
fn x86_processor(body: &[u8]) -> Option<String> {
    let validation = u64_at(body, 0)?;
    let count = ((validation >> 2) & 0x3F) as usize;
    let mut checks: Vec<&str> = Vec::new();
    for i in 0..count {
        let Some(kind) = guid_at(body, 64 + i * 64) else { break };
        let name = match kind.as_str() {
            "a55701f5-e3ef-43de-ac72-249b573fad2c" => "cache check",
            "fc06b535-5e1f-4562-9f25-0a3b9adb63c3" => "TLB check",
            "1cf3f8b3-c5b1-49a2-aa59-5eef92ffa63c" => "bus check",
            "48ab7f57-dc34-4f6c-a7d3-b0b5b0a74314" => "micro-architecture check",
            _ => "unknown check",
        };
        if !checks.contains(&name) {
            checks.push(name);
        }
    }
    let mut parts = vec![if checks.is_empty() { "x86 processor".to_string() } else { format!("x86 processor: {}", checks.join(", ")) }];
    if validation & 0x1 != 0 {
        parts.push(format!("APIC id {}", u64_at(body, 8)?));
    }
    Some(parts.join("; "))
}

/// The generic processor section (UEFI N.2.4.1): the error type bits and the processor id, when valid.
fn generic_processor(body: &[u8]) -> Option<String> {
    let validation = u64_at(body, 0)?;
    let mut parts = Vec::new();
    if validation & 0x4 != 0 {
        let error_type = *body.get(10)?;
        let names: Vec<&str> = [(0x01, "cache"), (0x02, "TLB"), (0x04, "bus"), (0x08, "micro-architecture")]
            .into_iter()
            .filter(|(bit, _)| error_type & bit != 0)
            .map(|(_, name)| name)
            .collect();
        if !names.is_empty() {
            parts.push(format!("{} error", names.join(", ")));
        }
    }
    if validation & 0x100 != 0 {
        parts.push(format!("processor {}", u64_at(body, 152)?));
    }
    (!parts.is_empty()).then(|| format!("processor: {}", parts.join("; ")))
}

/// The platform memory section (UEFI N.2.5): card, module and bank when valid, and the error type.
/// The physical address is left out on purpose: it names nothing a person can replace.
fn memory(body: &[u8]) -> Option<String> {
    let validation = u64_at(body, 0)?;
    let mut parts = Vec::new();
    for (bit, at, name) in [(0x10, 34, "card"), (0x20, 36, "module"), (0x40, 38, "bank")] {
        if validation & bit != 0 {
            parts.push(format!("{name} {}", u16_at(body, at)?));
        }
    }
    if validation & 0x4000 != 0 {
        let error_type = match *body.get(72)? {
            1 => "no error",
            2 => "single-bit ECC",
            3 => "multi-bit ECC",
            4 => "single-symbol chipkill ECC",
            5 => "multi-symbol chipkill ECC",
            6 => "master abort",
            7 => "target abort",
            8 => "parity error",
            9 => "watchdog timeout",
            10 => "invalid address",
            11 => "mirror broken",
            12 => "memory sparing",
            13 => "scrub corrected error",
            14 => "scrub uncorrected error",
            15 => "physical memory map-out event",
            _ => "unknown error type",
        };
        parts.push(error_type.to_string());
    }
    (!parts.is_empty()).then(|| parts.join(", "))
}

/// The PCI Express section (UEFI N.2.7): the port type, the vendor and device id, and where the device
/// is as segment:bus:device.function, each when valid.
fn pcie(body: &[u8]) -> Option<String> {
    let validation = u64_at(body, 0)?;
    let mut parts = Vec::new();
    if validation & 0x1 != 0 {
        let port = match u32_at(body, 8)? {
            0 => "PCIe endpoint",
            1 => "legacy PCI endpoint",
            4 => "root port",
            5 => "upstream switch port",
            6 => "downstream switch port",
            7 => "PCIe to PCI bridge",
            8 => "PCI to PCIe bridge",
            9 => "root complex integrated endpoint",
            10 => "root complex event collector",
            _ => "unknown port type",
        };
        parts.push(port.to_string());
    }
    if validation & 0x8 != 0 {
        parts.push(format!(
            "vendor {:04x} device {:04x} at {:04x}:{:02x}:{:02x}.{:x}",
            u16_at(body, 24)?,
            u16_at(body, 26)?,
            u16_at(body, 33)?,
            *body.get(35)?,
            *body.get(32)?,
            *body.get(31)?
        ));
    }
    (!parts.is_empty()).then(|| format!("PCIe: {}", parts.join(", ")))
}

/// The Firmware Error Record Reference (UEFI N.2.10): which kind of firmware record it points at, and
/// from revision 2 the GUID naming that record's format. A body of zeros (revision 0 and nothing else)
/// says nothing.
fn firmware_reference(body: &[u8]) -> Option<String> {
    let record_type = *body.first()?;
    let revision = *body.get(1)?;
    if revision == 0 && record_type == 0 {
        return None;
    }
    let kind = match record_type {
        0 => "IPF SAL record".to_string(),
        1 => "SoC firmware record type 1".to_string(),
        2 => "SoC firmware record type 2".to_string(),
        other => format!("firmware record type {other}"),
    };
    match guid_at(body, 16).filter(|guid| revision >= 2 && guid != "00000000-0000-0000-0000-000000000000") {
        Some(guid) => Some(format!("{kind}, {guid}")),
        None => Some(kind),
    }
}

fn u16_at(bytes: &[u8], at: usize) -> Option<u16> {
    Some(u16::from_le_bytes(bytes.get(at..at + 2)?.try_into().ok()?))
}

fn u32_at(bytes: &[u8], at: usize) -> Option<u32> {
    Some(u32::from_le_bytes(bytes.get(at..at + 4)?.try_into().ok()?))
}

fn u64_at(bytes: &[u8], at: usize) -> Option<u64> {
    Some(u64::from_le_bytes(bytes.get(at..at + 8)?.try_into().ok()?))
}

/// A GUID as Windows stores it (the first three fields little-endian), in its usual lower-case text.
fn guid_at(bytes: &[u8], at: usize) -> Option<String> {
    let g = bytes.get(at..at + 16)?;
    let hex = |b: &[u8]| b.iter().map(|x| format!("{x:02x}")).collect::<String>();
    Some(format!("{:08x}-{:04x}-{:04x}-{}-{}", u32_at(g, 0)?, u16_at(g, 4)?, u16_at(g, 6)?, hex(&g[8..10]), hex(&g[10..16])))
}

/// Printable ASCII up to the first NUL, trimmed; `None` when that leaves nothing.
fn ascii(bytes: &[u8]) -> Option<String> {
    let text: String = bytes.iter().take_while(|&&b| b != 0).filter(|b| b.is_ascii_graphic() || **b == b' ').map(|&b| b as char).collect();
    let text = text.trim();
    (!text.is_empty()).then(|| text.to_string())
}

fn cut(text: &str, max: usize) -> String {
    text.chars().take(max).collect()
}

/// Decodes the hex the PowerShell pass prints for `RawData`. `None` for an odd length or a non-hex digit.
pub fn from_hex(text: &str) -> Option<Vec<u8>> {
    let text = text.trim();
    if text.len() % 2 != 0 {
        return None;
    }
    (0..text.len()).step_by(2).map(|i| u8::from_str_radix(text.get(i..i + 2)?, 16).ok()).collect()
}

#[cfg(test)]
mod tests {
    use super::*;

    /// The two fatal records the HP test laptop logged on 3 and 9 November 2026, with every section body
    /// zeroed: only the header and the descriptors are the machine's own. Platform, partition and FRU
    /// ids were already zero in the originals.
    const HP_2026_11_03: &[u8] = include_bytes!("../tests/fixtures/cper/hp-boot-firmware-2026-11-03.bin");
    const HP_2026_11_09: &[u8] = include_bytes!("../tests/fixtures/cper/hp-boot-firmware-2026-11-09.bin");

    const BOOT: &str = "3d61a466-ab40-409a-a698-f362d464b38f";
    const MCE: &str = "e8f56ffe-919c-4cc5-ba88-65abe14913bb";

    fn guid_bytes(text: &str) -> [u8; 16] {
        let hex: String = text.chars().filter(|c| *c != '-').collect();
        let raw = from_hex(&hex).unwrap();
        let mut out = [0u8; 16];
        out[0..4].copy_from_slice(&[raw[3], raw[2], raw[1], raw[0]]);
        out[4..6].copy_from_slice(&[raw[5], raw[4]]);
        out[6..8].copy_from_slice(&[raw[7], raw[6]]);
        out[8..16].copy_from_slice(&raw[8..16]);
        out
    }

    struct Synthetic<'a> {
        type_guid: &'a str,
        severity: u32,
        fru: Option<&'a str>,
        body: Vec<u8>,
    }

    /// A record laid out the way the specification says: header, descriptors, bodies.
    fn record(notify: &str, sections: &[Synthetic]) -> Vec<u8> {
        let mut bytes = vec![0u8; HEADER_LEN + sections.len() * DESCRIPTOR_LEN];
        bytes[0..4].copy_from_slice(b"CPER");
        bytes[4..6].copy_from_slice(&0x0210u16.to_le_bytes());
        bytes[6..10].copy_from_slice(&0xFFFF_FFFFu32.to_le_bytes());
        bytes[10..12].copy_from_slice(&(sections.len() as u16).to_le_bytes());
        bytes[12..16].copy_from_slice(&1u32.to_le_bytes());
        bytes[80..96].copy_from_slice(&guid_bytes(notify));
        for (i, section) in sections.iter().enumerate() {
            let offset = bytes.len();
            bytes.extend_from_slice(&section.body);
            let at = HEADER_LEN + i * DESCRIPTOR_LEN;
            bytes[at..at + 4].copy_from_slice(&(offset as u32).to_le_bytes());
            bytes[at + 4..at + 8].copy_from_slice(&(section.body.len() as u32).to_le_bytes());
            bytes[at + 16..at + 32].copy_from_slice(&guid_bytes(section.type_guid));
            bytes[at + 48..at + 52].copy_from_slice(&section.severity.to_le_bytes());
            if let Some(fru) = section.fru {
                bytes[at + 10] = 0x02;
                bytes[at + 52..at + 52 + fru.len()].copy_from_slice(fru.as_bytes());
            }
        }
        let length = bytes.len() as u32;
        bytes[20..24].copy_from_slice(&length.to_le_bytes());
        bytes
    }

    fn put(body: &mut [u8], at: usize, value: &[u8]) {
        body[at..at + value.len()].copy_from_slice(value);
    }

    #[test]
    fn the_hp_laptops_records_are_boot_notifications_with_six_firmware_crash_log_sections() {
        for bytes in [HP_2026_11_03, HP_2026_11_09] {
            let record = parse(bytes).expect("a real CPER record");

            assert_eq!(record.notify, "BOOT");
            assert_eq!(record.sections.len(), 6);
            for section in &record.sections {
                assert_eq!(
                    section,
                    &Section { kind: "firmware-crashlog", severity: "fatal", fru: None, detail: None },
                    "the zeroed body says nothing beyond the descriptor"
                );
            }
        }
    }

    #[test]
    fn the_fixtures_keep_nothing_of_the_section_bodies() {
        for bytes in [HP_2026_11_03, HP_2026_11_09] {
            let kept = HEADER_LEN + 6 * DESCRIPTOR_LEN;
            assert!(bytes[kept..].iter().all(|&b| b == 0), "the repository is public: section bodies must stay zeroed");
            assert!(bytes[32..64].iter().all(|&b| b == 0), "no platform or partition id");
        }
    }

    #[test]
    fn a_firmware_reference_names_its_record_type_and_format() {
        let mut body = vec![0u8; 48];
        body[0] = 2;
        body[1] = 2;
        put(&mut body, 16, &guid_bytes("8f87f311-c998-4d9e-a0c4-6065518c4f6d"));
        let bytes = record(BOOT, &[Synthetic { type_guid: SECTION_FIRMWARE_REFERENCE, severity: 1, fru: None, body }]);

        let section = &parse(&bytes).unwrap().sections[0];

        assert_eq!(section.kind, "firmware-crashlog");
        assert_eq!(section.detail.as_deref(), Some("SoC firmware record type 2, 8f87f311-c998-4d9e-a0c4-6065518c4f6d"));
    }

    #[test]
    fn an_x86_processor_section_names_its_checks_once_each_and_the_apic_id() {
        let mut body = vec![0u8; 64 + 3 * 64];
        // APIC id valid, three error-information structures.
        put(&mut body, 0, &(0x1u64 | (3 << 2)).to_le_bytes());
        put(&mut body, 8, &4u64.to_le_bytes());
        put(&mut body, 64, &guid_bytes("a55701f5-e3ef-43de-ac72-249b573fad2c"));
        put(&mut body, 128, &guid_bytes("1cf3f8b3-c5b1-49a2-aa59-5eef92ffa63c"));
        put(&mut body, 192, &guid_bytes("a55701f5-e3ef-43de-ac72-249b573fad2c"));
        let bytes = record(MCE, &[Synthetic { type_guid: SECTION_PROCESSOR_X86, severity: 1, fru: Some("CPU0"), body }]);

        let record = parse(&bytes).unwrap();

        assert_eq!(record.notify, "MCE");
        assert_eq!(
            record.sections[0],
            Section { kind: "processor", severity: "fatal", fru: Some("CPU0".to_string()), detail: Some("x86 processor: cache check, bus check; APIC id 4".to_string()) }
        );
    }

    #[test]
    fn a_generic_processor_section_names_its_error_types() {
        let mut body = vec![0u8; 192];
        put(&mut body, 0, &(0x4u64 | 0x100).to_le_bytes());
        body[10] = 0x01 | 0x08;
        put(&mut body, 152, &2u64.to_le_bytes());
        let bytes = record(MCE, &[Synthetic { type_guid: SECTION_PROCESSOR_GENERIC, severity: 0, fru: None, body }]);

        let section = &parse(&bytes).unwrap().sections[0];

        assert_eq!((section.kind, section.severity), ("processor", "recoverable"));
        assert_eq!(section.detail.as_deref(), Some("processor: cache, micro-architecture error; processor 2"));
    }

    #[test]
    fn a_memory_section_names_the_card_module_and_bank_only_when_valid() {
        let mut body = vec![0u8; 80];
        put(&mut body, 0, &(0x10u64 | 0x20 | 0x4000).to_le_bytes());
        put(&mut body, 34, &1u16.to_le_bytes());
        put(&mut body, 36, &3u16.to_le_bytes());
        put(&mut body, 38, &7u16.to_le_bytes()); // bank, but its bit is not set
        body[72] = 3;
        let bytes = record("2dce8bb1-bdd7-450e-b9ad-9cf4ebd4f890", &[Synthetic { type_guid: SECTION_MEMORY, severity: 2, fru: Some("DIMM_A2"), body }]);

        let record = parse(&bytes).unwrap();

        assert_eq!(record.notify, "CMC");
        assert_eq!(
            record.sections[0],
            Section { kind: "memory", severity: "corrected", fru: Some("DIMM_A2".to_string()), detail: Some("card 1, module 3, multi-bit ECC".to_string()) }
        );
    }

    #[test]
    fn a_pcie_section_names_the_device_and_where_it_is() {
        let mut body = vec![0u8; 208];
        put(&mut body, 0, &(0x1u64 | 0x8).to_le_bytes());
        put(&mut body, 8, &4u32.to_le_bytes());
        put(&mut body, 24, &0x8086u16.to_le_bytes());
        put(&mut body, 26, &0x7ab8u16.to_le_bytes());
        body[31] = 0; // function
        body[32] = 0x1c; // device
        put(&mut body, 33, &0u16.to_le_bytes());
        body[35] = 0; // bus
        let bytes = record("cf93c01f-1a16-4dfc-b8bc-9c4daf67c104", &[Synthetic { type_guid: SECTION_PCIE, severity: 1, fru: None, body }]);

        let record = parse(&bytes).unwrap();

        assert_eq!(record.notify, "PCIe");
        assert_eq!(record.sections[0].detail.as_deref(), Some("PCIe: root port, vendor 8086 device 7ab8 at 0000:00:1c.0"));
    }

    #[test]
    fn an_unknown_notification_and_section_type_are_other() {
        let bytes = record("00000000-0000-0000-0000-000000000001", &[Synthetic { type_guid: "11111111-2222-3333-4444-555555555555", severity: 9, fru: None, body: vec![0; 8] }]);

        let record = parse(&bytes).unwrap();

        assert_eq!(record.notify, "other");
        assert_eq!(record.sections[0].kind, "other");
        assert_eq!(record.sections[0].severity, "informational");
        assert_eq!(record.sections[0].detail.as_deref(), Some("section type 11111111-2222-3333-4444-555555555555"));
    }

    #[test]
    fn anything_that_is_not_a_record_is_none() {
        assert_eq!(parse(&[]), None);
        assert_eq!(parse(&HP_2026_11_03[..127]), None, "shorter than the header");
        let mut wrong = HP_2026_11_03.to_vec();
        wrong[0] = b'X';
        assert_eq!(parse(&wrong), None);
        let mut no_end = HP_2026_11_03.to_vec();
        no_end[6] = 0;
        assert_eq!(parse(&no_end), None);
    }

    #[test]
    fn a_record_cut_short_keeps_the_sections_it_still_has() {
        // Header and the first two descriptors only: two sections, the second without its body.
        let cut_short = &HP_2026_11_09[..HEADER_LEN + 2 * DESCRIPTOR_LEN];
        assert_eq!(parse(cut_short).unwrap().sections.len(), 2);

        let mut many = record(BOOT, &[]);
        many[10..12].copy_from_slice(&5000u16.to_le_bytes());
        assert!(parse(&many).unwrap().sections.is_empty(), "a section count past the end of the buffer reads nothing");
    }

    #[test]
    fn a_body_that_runs_past_the_end_keeps_the_section_without_detail() {
        let mut bytes = record(MCE, &[Synthetic { type_guid: SECTION_MEMORY, severity: 1, fru: None, body: vec![0xFF; 80] }]);
        bytes.truncate(bytes.len() - 10);

        let section = &parse(&bytes).unwrap().sections[0];

        assert_eq!((section.kind, section.detail.as_deref()), ("memory", None));
    }

    #[test]
    fn sections_are_capped() {
        let sections: Vec<Synthetic> = (0..40).map(|_| Synthetic { type_guid: SECTION_FIRMWARE_REFERENCE, severity: 1, fru: None, body: Vec::new() }).collect();

        assert_eq!(parse(&record(BOOT, &sections)).unwrap().sections.len(), MAX_SECTIONS);
    }

    #[test]
    fn fru_text_is_printable_ascii_only_and_ignored_when_not_marked_valid() {
        let mut bytes = record(MCE, &[Synthetic { type_guid: SECTION_MEMORY, severity: 1, fru: Some("A1\u{7}\u{1b}x"), body: vec![0; 80] }]);
        assert_eq!(parse(&bytes).unwrap().sections[0].fru.as_deref(), Some("A1x"));

        bytes[HEADER_LEN + 10] = 0;
        assert_eq!(parse(&bytes).unwrap().sections[0].fru, None);
    }

    #[test]
    fn hex_from_the_powershell_pass_is_decoded_or_refused() {
        assert_eq!(from_hex("43504552ff"), Some(vec![0x43, 0x50, 0x45, 0x52, 0xff]));
        assert_eq!(from_hex(" 0a\r\n"), Some(vec![0x0a]));
        assert_eq!(from_hex("abc"), None);
        assert_eq!(from_hex("zz"), None);
        assert_eq!(from_hex(""), Some(Vec::new()));
    }
}
