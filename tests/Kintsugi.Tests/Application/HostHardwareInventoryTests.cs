using System.Text.Json;
using System.Text.Json.Nodes;
using Kintsugi.Application.Hosts;
using Kintsugi.Application.Hosts.Commands.CreateHost;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Tests.Application;

/// <summary>
/// The Windows agent's hardware inventory on the check-in (IP-1135): the shape it arrives in, what is kept, and what the
/// boundary drops or cuts. The vector is the one the agent's <c>the_json_is_the_shape_the_server_reads</c> pins in
/// <c>clients/windows-agent/src/hardware_inventory.rs</c>: change one, change both.
/// </summary>
public class HostHardwareInventoryTests
{
    private const string AgentJson = """{"machine":{"manufacturer":"HP","model":"HP ProBook 440 G9","memoryBytes":17179869184,"cpu":"12th Gen Intel(R) Core(TM) i5-1235U","systemDiskBytes":512110190592,"batteryPresent":true,"domainJoined":false,"diskSerials":["ACE4_0000_0000_0001."]},"cellular":{"simStatus":"installed","readyState":"Device Ready","iccid":"8900000000000000001","imsi":"001010000000001","carrier":"Example Mobile","phoneNumber":"+61491570156","imei":"350000000000001","esimImei":"350000000000002","eid":"89049032000000000000000000000001","esimProfileState":"active"},"monitors":[{"manufacturerCode":"DEL","model":"DELL P2422H","serial":"ABC1234","diagonalInches":24,"widthPixels":1920,"heightPixels":1080}]}""";

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static CreateHostCommand CheckIn(string inventoryJson) =>
        JsonSerializer.Deserialize<CreateHostCommand>($$"""{"hostname":"pc","serialNumber":"S1","checkInMinute":5,"hardwareInventory":{{inventoryJson}}}""", Web)!;

    [Fact]
    public void TheAgentsJsonIsRead()
    {
        var inventory = CheckIn(AgentJson).HardwareInventory!;

        Assert.Equal("HP", inventory.Machine!.Manufacturer);
        Assert.Equal("HP ProBook 440 G9", inventory.Machine.Model);
        Assert.Equal(17_179_869_184, inventory.Machine.MemoryBytes);
        Assert.Equal("12th Gen Intel(R) Core(TM) i5-1235U", inventory.Machine.Cpu);
        Assert.Equal(512_110_190_592, inventory.Machine.SystemDiskBytes);
        Assert.True(inventory.Machine.BatteryPresent);
        Assert.False(inventory.Machine.DomainJoined);
        Assert.Equal(["ACE4_0000_0000_0001."], inventory.Machine.DiskSerials!);

        Assert.Equal(
            new HardwareCellular("installed", "Device Ready", "8900000000000000001", "001010000000001", "Example Mobile", "+61491570156",
                "350000000000001", "350000000000002", "89049032000000000000000000000001", "active"),
            inventory.Cellular);
        Assert.Equal(new HardwareMonitor("DEL", "DELL P2422H", "ABC1234", 24, 1920, 1080), Assert.Single(inventory.Monitors!));

        // Stored in the agent's own shape, so what the page and the sync read back is the same JSON, checked.
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(AgentJson), JsonNode.Parse(inventory.ToJson()!)));
    }

    [Fact]
    public void ACheckInWithoutOneHasNone()
    {
        var command = JsonSerializer.Deserialize<CreateHostCommand>("""{"hostname":"pc","serialNumber":"S1"}""", Web)!;
        Assert.Null(command.HardwareInventory);
        Assert.Null(CheckIn("null").HardwareInventory);
        Assert.Null(CheckIn("{}").HardwareInventory);
        Assert.Null(CheckIn("[1,2]").HardwareInventory);
    }

    [Fact]
    public void ItIsKeptWithItsTime_AndNullKeepsWhatIsHeld()
    {
        var host = new Host("pc", "S1", "Windows 11 Pro");
        var first = new DateTimeOffset(2026, 12, 10, 1, 0, 0, TimeSpan.Zero);
        var json = CheckIn(AgentJson).HardwareInventory!.ToJson();

        host.RecordHardwareInventory(json, first);
        host.RecordHardwareInventory(null, first.AddHours(1));
        host.RecordHardwareInventory("  ", first.AddHours(2));
        host.RecordHardwareInventory(new string('x', Host.MaxHardwareInventoryLength + 1), first.AddHours(3));

        Assert.Equal(json, host.HardwareInventoryJson);
        Assert.Equal(first, host.HardwareInventoryReportedUtc);
    }

    [Fact]
    public void ANewOneReplacesTheHeldOneWhole()
    {
        var host = new Host("pc", "S1", "Windows 11 Pro");
        host.RecordHardwareInventory(CheckIn(AgentJson).HardwareInventory!.ToJson(), DateTimeOffset.UnixEpoch);

        var later = DateTimeOffset.UnixEpoch.AddDays(1);
        host.RecordHardwareInventory(CheckIn("""{"monitors":[]}""").HardwareInventory!.ToJson(), later);

        var held = HardwareInventory.FromStored(host.HardwareInventoryJson)!;
        Assert.Null(held.Machine);
        Assert.Empty(held.Monitors!);
        Assert.Equal(later, host.HardwareInventoryReportedUtc);
    }

    [Fact]
    public void TheHostPageGetsIt_AndTheListAndTheAgentDoNot()
    {
        var host = new Host("pc", "S1", "Windows 11 Pro");
        var at = new DateTimeOffset(2026, 12, 10, 1, 0, 0, TimeSpan.Zero);
        host.RecordHardwareInventory(CheckIn(AgentJson).HardwareInventory!.ToJson(), at);

        var page = HostDto.FromEntity(host, includeHardware: true);
        Assert.Equal("HP ProBook 440 G9", page.HardwareInventory!.Machine!.Model);
        Assert.Equal(at, page.HardwareInventoryReportedUtc);

        var list = HostDto.FromEntity(host);
        Assert.Null(list.HardwareInventory);
        Assert.Null(list.HardwareInventoryReportedUtc);

        // On the wire to the admin UI, camelCase as the web mapper reads it.
        var wire = JsonNode.Parse(JsonSerializer.Serialize(page, Web))!;
        Assert.Equal("DEL", (string?)wire["hardwareInventory"]!["monitors"]![0]!["manufacturerCode"]);
        Assert.NotNull(wire["hardwareInventoryReportedUtc"]);
    }

    [Fact]
    public void LongStringsAreCut_AndListsCapped()
    {
        var longText = new string('a', 400);
        var monitors = string.Join(",", Enumerable.Range(0, 40).Select(i => $$"""{"serial":"SER{{i:D4}}"}"""));
        var serials = string.Join(",", Enumerable.Range(0, 40).Select(i => $"\"D{i}\""));
        var inventory = CheckIn($$"""{"machine":{"cpu":"{{longText}}","diskSerials":[{{serials}}]},"monitors":[{{monitors}}] }""").HardwareInventory!;

        Assert.Equal(HardwareInventory.MaxText, inventory.Machine!.Cpu!.Length);
        Assert.Equal(HardwareInventory.MaxDiskSerials, inventory.Machine.DiskSerials!.Count);
        Assert.Equal(HardwareInventory.MaxMonitors, inventory.Monitors!.Count);
    }

    [Fact]
    public void ACutNeverLeavesHalfASurrogatePair()
    {
        // 254 letters then an emoji (two UTF-16 units) straddling the 255 line.
        var text = new string('a', HardwareInventory.MaxText - 1) + "\U0001F600" + "tail";
        var cpu = CheckIn("{\"machine\":{\"cpu\":\"" + text + "\"}}").HardwareInventory!.Machine!.Cpu!;

        Assert.Equal(HardwareInventory.MaxText - 1, cpu.Length);
        Assert.False(char.IsHighSurrogate(cpu[^1]));
    }

    [Fact]
    public void BadNumbersAndWrongTypesAreDropped_NotTheCheckIn()
    {
        var inventory = CheckIn("""
            {"machine":{"manufacturer":42,"model":"  ","memoryBytes":-1,"systemDiskBytes":1e30,"cpu":"Intel\u0000 Core","batteryPresent":"yes","domainJoined":true,"diskSerials":"not a list"},
             "cellular":{"simStatus":"No - SIM Not Inserted","esimProfileState":"weird","iccid":["x"],"carrier":"Example"},
             "monitors":[{"model":"no serial"},{"serial":"S1","diagonalInches":500,"widthPixels":-1920,"heightPixels":1080.5},"junk"]}
            """).HardwareInventory!;

        var machine = inventory.Machine!;
        Assert.Null(machine.Manufacturer);
        Assert.Null(machine.Model);
        Assert.Null(machine.MemoryBytes);
        Assert.Null(machine.SystemDiskBytes);
        Assert.Equal("Intel Core", machine.Cpu);
        Assert.Null(machine.BatteryPresent);
        Assert.True(machine.DomainJoined);
        Assert.Null(machine.DiskSerials);

        Assert.Equal(new HardwareCellular(null, null, null, null, "Example", null, null, null, null, null), inventory.Cellular);

        Assert.Equal(new HardwareMonitor(null, null, "S1", null, null, null), Assert.Single(inventory.Monitors!));
    }

    [Fact]
    public void ARowWrittenBeforeIsReadAgainstTodaysRules()
    {
        Assert.Null(HardwareInventory.FromStored(null));
        Assert.Null(HardwareInventory.FromStored("not json"));
        Assert.Null(HardwareInventory.FromStored("{}"));
        Assert.Null(HardwareInventory.FromStored("""{"cellular":{"simStatus":"made up"}}""")!.Cellular!.SimStatus);
    }

    [Fact]
    public void TheWordsAreTheAgents()
    {
        // clients/windows-agent/src/hardware_inventory.rs SIM_STATUSES and ESIM_PROFILE_STATES.
        Assert.Equal(["installed", "notInserted", "esimNoProfile", "modemDisabled"], HardwareInventory.SimStatuses);
        Assert.Equal(["active", "noProfile", "present", "slotEmpty"], HardwareInventory.EsimProfileStates);
        var agent = File.ReadAllText(Path.Combine(RepositoryRoot(), "clients", "windows-agent", "src", "hardware_inventory.rs"));
        Assert.Contains("""["installed", "notInserted", "esimNoProfile", "modemDisabled"]""", agent);
        Assert.Contains("""["active", "noProfile", "present", "slotEmpty"]""", agent);
        Assert.Contains($"pub const MAX_MONITORS: usize = {HardwareInventory.MaxMonitors};", agent);
        Assert.Contains($"pub const MAX_DISK_SERIALS: usize = {HardwareInventory.MaxDiskSerials};", agent);
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Kintsugi.sln")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Kintsugi.sln not found above the test's directory.");
    }
}
