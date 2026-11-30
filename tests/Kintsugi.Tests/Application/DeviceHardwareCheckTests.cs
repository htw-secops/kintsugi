using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.DeviceInvestigations;
using Kintsugi.Application.DeviceReport;
using Kintsugi.Application.LogCollections;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;
using Kintsugi.Infrastructure.Firmware;

namespace Kintsugi.Tests.Application;

/// <summary>The server's half of an investigation that checks the hardware and fixes what it can (IP-1005): what an agent's
/// hardware facts are kept as, the BIOS against the maker's catalog, and what the report and the AI are told.</summary>
public class DeviceHardwareCheckTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 30, 6, 0, 0, TimeSpan.Zero);

    /// <summary>What the HP test laptop's own records decode as: found at start-up, every section Intel CrashLog.</summary>
    private static HardwareFacts CrashLogFacts(bool? onAc = true, double fullCharge = 48_925) => new(
        new HardwareMachine("HP", "HP ProBook 4 G1i 14 inch Notebook AI PC", "AT6F7AV", "8DEA", "X72 Ver. 01.05.04", "2026-08-13"),
        [new HardwareFatalError(Now.AddDays(-21), "BOOT", [new HardwareErrorSection("firmware-crashlog", "Fatal", null, null), new HardwareErrorSection("firmware-crashlog", "Fatal", null, null)])],
        [new HardwareShutdown(Now.AddDays(-21), onAc, 37)],
        new HardwareBattery(50_000, fullCharge, 39),
        [new HardwareDisk("SK hynix BC901", "NVMe", "Healthy", "OK", 0, 44, 0, 0, 900)],
        new HardwareMemoryTest(Now.AddHours(-1), null, null),
        new HardwareDeviceUpdates([new HardwareOfferedUpdate("HP Inc. System Driver Update (1.88.4838.0)", "abc", "OtherHardware")], true, null),
        [new HardwareAction("memory-test", "done", null), new HardwareAction("device-updates", "done", "HP Inc. System Driver Update (1.88.4838.0)")]);

    private static DeviceReportHardwareDto Hardware(HardwareFacts facts, string verdict = "Current") =>
        new(Now, facts, new BiosCheckDto(verdict, facts.Machine?.BiosVersion, "01.05.04", new DateOnly(2026, 8, 13), "HP"), ["memory-test", "device-updates"]);

    private static readonly IReadOnlyList<HealthEventFact> CrashHealth =
    [
        new(Now.AddDays(-21), HostEventKind.UnexpectedShutdown, "EventLog 6008", "The previous system shutdown was unexpected."),
        new(Now.AddDays(-21).AddMinutes(1), HostEventKind.HardwareErrorFatal, "WHEA-Logger 1", "A fatal hardware error has occurred."),
    ];

    [Fact]
    public void TheAgentsHardwareIsKeptAsAFreshBoundedCopy()
    {
        var uploaded = JsonDocument.Parse($$$"""
            {"machine": {"manufacturer": "HP", "board": "8DEA", "biosVersion": "{{{new string('x', 500)}}}", "injected": "<!channel>"},
             "fatalErrors": [{"occurredUtc": "2026-11-09T07:02:49Z", "notify": "BOOT", "sections": [{"kind": "firmware-crashlog", "severity": "Fatal"}]}],
             "battery": {"designMwh": 50000, "fullChargeMwh": 25000, "cycleCount": 400},
             "somethingNew": {"a": 1}}
            """).RootElement;

        var json = HardwareFacts.Sanitise(uploaded)!;
        var facts = HardwareFacts.Read(json)!;

        Assert.DoesNotContain("injected", json);
        Assert.DoesNotContain("somethingNew", json);
        Assert.Equal("8DEA", facts.Machine!.Board);
        Assert.Equal(201, facts.Machine.BiosVersion!.Length);
        Assert.Equal("firmware-crashlog", facts.FatalErrors![0].Sections![0].Kind);
        Assert.Equal(50, facts.Battery!.WearPercent);
    }

    [Fact]
    public void AnythingButAnObjectIsNoHardwareAndTheLogIsStillKept()
    {
        Assert.Null(HardwareFacts.Sanitise(null));
        Assert.Null(HardwareFacts.Sanitise(JsonDocument.Parse("\"text\"").RootElement));
        Assert.Null(HardwareFacts.Sanitise(JsonDocument.Parse("""{"battery": {"cycleCount": "many"}}""").RootElement));

        var sanitised = LogPayload.Sanitise(Gzip("""{"entries": [], "hardware": {"machine": {"manufacturer": "Dell", "board": "0B0B"}}}"""), 7, Now);
        Assert.Contains("0B0B", sanitised.HardwareJson);
        Assert.Null(LogPayload.Sanitise(Gzip("""{"entries": []}"""), 7, Now).HardwareJson);
    }

    [Fact]
    public void OnlyTheTwoKnownFixesCanBeAskedFor()
    {
        var collection = LogCollection.Request(Guid.NewGuid(), "Kintsugi (automatic)", 7, LogCollectionDetail.WarningsAndErrors, Now,
            hardwareCheck: true, actions: ["memory-test", "format-disk", "device-updates", "memory-test"]);

        Assert.Equal(["memory-test", "device-updates"], collection.ActionList);
    }

    [Theory]
    [InlineData("X72 Ver. 01.05.04", "01.05.04", "Current")]
    [InlineData("X72 Ver. 01.04.03", "01.05.04", "Behind")]
    [InlineData("N3QET53W (1.53 )", "1.53", "Current")]
    [InlineData("N3QET41W (1.41 )", "1.53", "Behind")]
    [InlineData("N3QET05W (1.5 )", "1.53", "Behind")]
    [InlineData("2.1.1", "2.1.1", "Current")]
    [InlineData("2.0.9", "2.1.1", "Behind")]
    [InlineData("2.2.0", "2.1.1", "Current")]
    [InlineData("A12", "2.1.1", "Unknown")]
    public void TheBiosIsComparedWithTheMakersNewestWhateverEachWritesItAs(string installed, string latest, string verdict) =>
        Assert.Equal(verdict, BiosCurrency.Judge(installed, new FirmwareRelease(latest, null, "HP")).Verdict);

    [Fact]
    public void NoCatalogAnswerIsUnknownNeverCurrent() =>
        Assert.Equal("Unknown", BiosCurrency.Judge("X72 Ver. 01.05.04", null).Verdict);

    [Fact]
    public void HpsCatalogGivesTheNewestRelease()
    {
        var release = FirmwareCatalogParsers.Hp("""
            <?xml version="1.0" encoding="utf-8"?><BIOS><SysId>8DEA</SysId>
            <Rel Ver="01.04.03" Date="2026-05-01" Bin="X72_01040300.bin" />
            <Rel Ver="01.05.04" Date="2026-08-13" Bin="X72_01050400.bin" />
            <Rel Ver="01.04.02" Date="2026-03-02" Bin="X72_01040200.bin" /></BIOS>
            """);

        Assert.Equal(new FirmwareRelease("01.05.04", new DateOnly(2026, 8, 13), "HP"), release);
    }

    [Fact]
    public void LenovosCatalogLeadsToTheBiosPackagesVersion()
    {
        var location = FirmwareCatalogParsers.LenovoBiosLocation("""
            <?xml version="1.0" encoding="utf-8"?><packages count="2">
            <package><location>https://download.lenovo.com/pccbbs/mobiles/n3qvd01w_2_.xml</location><category>Audio</category></package>
            <package><location>https://download.lenovo.com/pccbbs/mobiles/n3quj17w_2_.xml</location><category>BIOS UEFI</category></package>
            </packages>
            """);
        var release = FirmwareCatalogParsers.LenovoPackage("""
            <?xml version="1.0" encoding="utf-8"?>
            <Package name="BIOS_N3QUJ" id="n3quj17w" version="1.53" hide="False"><ReleaseDate>2026-11-20</ReleaseDate></Package>
            """);

        Assert.Equal("https://download.lenovo.com/pccbbs/mobiles/n3quj17w_2_.xml", location);
        Assert.Equal(new FirmwareRelease("1.53", new DateOnly(2026, 11, 20), "Lenovo"), release);
    }

    [Fact]
    public void DellsIndexLeadsToTheModelsNewestBiosEvenInUtf16()
    {
        var index = FirmwareCatalogParsers.DecodeXml(Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes("""
            <?xml version="1.0" encoding="utf-16"?><ManifestIndex>
            <GroupManifest><SupportedSystems><Brand><Model systemID="07E8" /></Brand></SupportedSystems>
            <ManifestInformation path="FOLDER14968537M/1/Inspiron_Desktop_07E8.cab" /></GroupManifest>
            </ManifestIndex>
            """)).ToArray());
        var model = """
            <Manifest>
            <SoftwareComponent releaseDate="November 20, 2020" vendorVersion="2.1.1"><ComponentType value="BIOS" /><SupportedSystems><Brand><Model systemID="07E8" /></Brand></SupportedSystems></SoftwareComponent>
            <SoftwareComponent releaseDate="March 1, 2020" vendorVersion="2.0.9"><ComponentType value="BIOS" /><SupportedSystems><Brand><Model systemID="07E8" /></Brand></SupportedSystems></SoftwareComponent>
            <SoftwareComponent releaseDate="March 1, 2021" vendorVersion="9.9.9"><ComponentType value="DRVR" /><SupportedSystems><Brand><Model systemID="07E8" /></Brand></SupportedSystems></SoftwareComponent>
            </Manifest>
            """;

        Assert.Equal("FOLDER14968537M/1/Inspiron_Desktop_07E8.cab", FirmwareCatalogParsers.DellManifestPath(index, "07e8"));
        Assert.Null(FirmwareCatalogParsers.DellManifestPath(index, "0B0B"));
        Assert.Equal(new FirmwareRelease("2.1.1", new DateOnly(2020, 11, 20), "Dell"), FirmwareCatalogParsers.DellBios(model, "07E8"));
    }

    [Theory]
    [InlineData("HP", "HP")]
    [InlineData("Hewlett-Packard", "HP")]
    [InlineData("LENOVO", "Lenovo")]
    [InlineData("Dell Inc.", "Dell")]
    [InlineData("Microsoft Corporation", null)]
    public void OnlyThreeMakersHaveACatalog(string manufacturer, string? maker) =>
        Assert.Equal(maker, FirmwareCatalogClient.Maker(manufacturer));

    [Fact]
    public void ACrashLogAfterAHangIsNamedForWhatItIsNotAsAMemoryFault()
    {
        var hypotheses = DeviceReportAnalyzer.Analyze("Windows", CrashHealth, [], null, Hardware(CrashLogFacts()));

        Assert.DoesNotContain(hypotheses, h => h.Title == "Hardware fault in the processor or memory");
        var hang = Assert.Single(hypotheses, h => h.Title.StartsWith("The device hung or lost power", StringComparison.Ordinal));
        Assert.Contains(hang.Evidence, e => e.Contains("Intel CrashLog", StringComparison.Ordinal));
        Assert.Contains(hang.Evidence, e => e.Contains("is the newest HP publishes", StringComparison.Ordinal));
        // The person is not asked about the battery: the device said it was on the charger.
        Assert.DoesNotContain(hypotheses, h => h.CheckNext.Any(s => s.Contains("Ask whether", StringComparison.Ordinal)));
        Assert.Equal("Unlikely", hypotheses.Single(h => h.Title == "The battery or the power supply").Confidence);
    }

    [Fact]
    public void AShutdownOnAWornBatteryPointsAtTheBattery()
    {
        var hypotheses = DeviceReportAnalyzer.Analyze("Windows", CrashHealth, [], null, Hardware(CrashLogFacts(onAc: false, fullCharge: 25_000)));

        var battery = hypotheses.Single(h => h.Title == "The battery or the power supply");
        Assert.Equal("Medium", battery.Confidence);
        Assert.Contains(battery.Evidence, e => e.Contains("1 of 1 shutdown happened on battery", StringComparison.Ordinal));
        Assert.Contains("Replace the battery.", battery.CheckNext);
    }

    [Fact]
    public void ADecodedMemoryErrorAndAFailingDiskAreNamed()
    {
        var facts = CrashLogFacts() with
        {
            FatalErrors = [new HardwareFatalError(Now.AddDays(-2), "MCE", [new HardwareErrorSection("memory", "Fatal", "DIMM A1", "bank 2")])],
            Disks = [new HardwareDisk("WDC SN740", "NVMe", "Warning", "Degraded", 97, 50, 12, 0, 20_000)],
        };

        var hypotheses = DeviceReportAnalyzer.Analyze("Windows", CrashHealth, [], null, Hardware(facts));

        Assert.Equal("High", hypotheses.Single(h => h.Title == "A memory fault").Confidence);
        Assert.Contains("DIMM A1", hypotheses.Single(h => h.Title == "A memory fault").Evidence[0]);
        Assert.Equal("High", hypotheses.Single(h => h.Title == "The disk is failing or worn out").Confidence);
    }

    [Fact]
    public void WithoutAHardwareCheckTheOldRulesStand()
    {
        var hypotheses = DeviceReportAnalyzer.Analyze("Windows", CrashHealth, [], null);

        Assert.Contains(hypotheses, h => h.Title == "Hardware fault in the processor or memory");
        Assert.Contains(hypotheses, h => h.Evidence.Any(e => e.Contains("does not read battery", StringComparison.Ordinal)));
    }

    [Fact]
    public void TheReportAndThePromptSayWhatKintsugiAlreadyDid()
    {
        var report = DeviceInvestigationWriterTests.Report() with { Hardware = Hardware(CrashLogFacts()) };

        var done = DeviceInvestigationWriter.Automated(report);
        var prompt = DeviceInvestigationWriter.Prompt(report, null, null);
        var rules = DeviceInvestigationWriter.FromRules(report, "no AI provider is configured.");
        var ai = DeviceInvestigationWriter.Parse("""{"likelyCause": "A hang", "confidence": "Medium", "explanation": "x", "steps": ["Give the maker the dates."]}""", "why", done)!;

        Assert.Contains(done, l => l.StartsWith("Checked the hardware: decoded 1 fatal-error record", StringComparison.Ordinal));
        Assert.Contains("Scheduled Windows Memory Diagnostic for the next restart, and told the person.", done);
        Assert.Contains(done, l => l.Contains("HP Inc. System Driver Update", StringComparison.Ordinal));
        Assert.Contains("Already done automatically by Kintsugi:", prompt);
        Assert.Contains("reported via BOOT: firmware-crashlog Fatal", prompt);
        Assert.Contains("Never tell anyone to do those again", prompt);
        Assert.Contains("Done automatically:", rules.Report);
        Assert.Contains("Done automatically:", ai.Report);
        Assert.True(ai.Report.IndexOf("Done automatically:", StringComparison.Ordinal) < ai.Report.IndexOf("What to do:", StringComparison.Ordinal));
    }

    [Fact]
    public void AFixAskedForButNotReportedIsSaidPlainly()
    {
        var report = DeviceInvestigationWriterTests.Report() with { Hardware = Hardware(CrashLogFacts() with { Actions = null }) };

        var done = DeviceInvestigationWriter.Automated(report);

        Assert.Contains(done, l => l.StartsWith("A memory test was asked for, but the agent did not report doing it", StringComparison.Ordinal));
    }

    [Fact]
    public void UpdatesAreOnByDefaultAndTheMemoryTestIsOptIn()
    {
        // The memory test switched the HP test laptop off with no result, so it is never on unless an administrator asks.
        var settings = DeviceInvestigationSettings.Create(true, null, null);
        Assert.Equal(["device-updates"], settings.Fixes);

        settings.Update(true, null, null, false, scheduleMemoryTest: true, installDeviceUpdates: true);
        Assert.Equal(["memory-test", "device-updates"], settings.Fixes);

        settings.Update(true, null, null, false, scheduleMemoryTest: false, installDeviceUpdates: false);
        Assert.Empty(settings.Fixes);
    }

    private static byte[] Gzip(string json)
    {
        using var output = new MemoryStream();
        using (var zip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true))
        {
            zip.Write(Encoding.UTF8.GetBytes(json));
        }

        return output.ToArray();
    }
}
