using System.Text.Json;
using Kintsugi.Application.Horizon.Queries.GetHorizonFleet;
using Kintsugi.Application.Hosts;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;
using Moq;

namespace Kintsugi.Tests.Application.Horizon;

public class HorizonFleetTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 18, 9, 0, 0, TimeSpan.Zero);
    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static FleetHost Windows(string serial) => new(Guid.NewGuid(), serial, HostRole.EndUserDevice,
        "Windows 11 Pro 25H2 (26200)", null, "26200.8000", Now.AddMinutes(-5), false, null, null);

    private static FleetFailure Failure(Guid host, string application) =>
        new(host, application, "private diagnostic text", Now.AddDays(-8), Now.AddMinutes(-1));

    private static Task<HorizonFleet> Read(FleetInventory inventory)
    {
        var reader = new Mock<IHorizonFleetReader>();
        reader.Setup(r => r.ReadAsync(It.IsAny<CancellationToken>())).ReturnsAsync(inventory);
        return new GetHorizonFleetQueryHandler(reader.Object, new Clock()).Handle(new(), CancellationToken.None);
    }

    private static FleetInventory Data() => new([Windows("device-A")], [],
        [WindowsPatchBaseline.Create("26200", 8000, Now.AddDays(-1))],
        [new("DEVICE-A", "In Use", Now.AddHours(-1))], Now.AddHours(-1), 1);

    [Fact]
    public async Task OneDevicePerSerial_IndependentFailureAndRegisterCounts()
    {
        var first = Windows("device-A");
        var old = Windows("  DEVICE-a ") with { Seen = Now.AddDays(-30) };
        var other = Windows("device-B") with { Os = "Ubuntu", OsId = "ubuntu", Role = HostRole.Server };
        var inventory = Data() with
        {
            Hosts = [old, first, other, Windows(" ")],
            Failures = [Failure(first.Id, "Windows"), Failure(old.Id, "Browser"), Failure(first.Id, "Reader"),
                Failure(other.Id, "Linux"), Failure(Guid.NewGuid(), "removed")],
            Assets = [new(" DEVICE-A ", "In Use - Pending Return", Now), new("device-C", "In Use", Now)],
            RegisterCount = 2
        };
        var summary = await Read(inventory);
        Assert.Equal(2, summary.ManagedDevices);
        Assert.Equal(1, summary.Servers);
        Assert.Equal(1, summary.DuplicateHosts);
        Assert.Equal(1, summary.UnidentifiedHosts);
        Assert.Equal(2, summary.RecentDevices);
        Assert.Equal(1, summary.Windows.Devices);
        Assert.Equal(1, summary.Windows.Verdicts[WindowsPatchCompliance.Compliant]);
        Assert.Equal(2, summary.Failures.Devices);
        Assert.Equal(2, summary.Failures.OsDevices);
        Assert.Equal(2, summary.Failures.OsFailures);
        Assert.Equal(2, summary.Failures.SoftwareFailures);
        Assert.Equal(1, summary.Failures.ByPlatform["Windows"]);
        Assert.Equal(1, summary.Failures.ByPlatform["Linux"]);
        Assert.Equal(1, summary.Register!.Matched);
        Assert.Equal(1, summary.Register.Unmatched);
        Assert.Equal(1, summary.Register.InUseWithoutAgent);
        Assert.Equal(1, summary.Register.RecentUnmatched);
        Assert.Equal(1, summary.Register.ByStatus["in_use"]);
        var json = JsonSerializer.Serialize(summary);
        Assert.DoesNotContain("device-", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("private diagnostic", json);
        Assert.DoesNotContain("Browser", json);
    }

    [Fact]
    public async Task WindowsUsesItsOwnCurrentBaselineAndSevenDayClock_ExcludingServers()
    {
        var summary = await Read(Data() with
        {
            Hosts = [Windows("A"), Windows("B") with { Seen = Now.AddDays(-7) },
                Windows("C") with { Version = "26200.7900" },
                Windows("D") with { Role = HostRole.Server }, Windows("E") with { Seen = Now.AddDays(1) },
                Windows("F") with { Version = null }, Windows("G") with { Version = "26200.7999", Restart = true }]
        });
        Assert.Equal(6, summary.Windows.Devices);
        Assert.Equal(4, summary.Windows.Recent);
        Assert.Equal(1, summary.Windows.Verdicts[WindowsPatchCompliance.Compliant]);
        Assert.Equal(1, summary.Windows.Verdicts[WindowsPatchCompliance.Stale]);
        Assert.Equal(1, summary.Windows.Verdicts[WindowsPatchCompliance.Due]);
        Assert.Equal(1, summary.Windows.Verdicts[WindowsPatchCompliance.RebootRequired]);
        Assert.Equal(2, summary.Windows.Verdicts[WindowsPatchCompliance.Unknown]);
        Assert.Equal(6, summary.Windows.Verdicts.Values.Sum());
    }

    [Theory]
    [InlineData("NEEDS_REPAIR", -6, -1, 1)]
    [InlineData("NEEDS_REPAIR", -7, -7, 0)]
    [InlineData("NEEDS_REPAIR", -7, -1, 0)]
    [InlineData("NEEDS_REPAIR", -1, 1, 0)]
    [InlineData("NEEDS_REPAIR", -1, -2, 0)]
    [InlineData("in-place repair install is scheduled", -27, -2, 1)]
    [InlineData("in-place repair install is scheduled", -28, -28, 0)]
    public async Task OnlyCountRepairsInsideTheRelevantWindow(string details, int first, int last, int expected)
    {
        var data = Data();
        var failure = new FleetFailure(data.Hosts.Single().Id, "Windows", details, Now.AddDays(first), Now.AddDays(last));
        var result = await Read(data with { Failures = [failure] });
        Assert.Equal(1, result.Failures.OsFailures);
        Assert.Equal(expected, result.Failures.Repairing);
    }

    [Fact]
    public async Task MissingBaselineOrInventoryCannotCertifyAWindowsDevice()
    {
        var result = await Read(Data() with { Baselines = [] });
        Assert.Null(result.Windows.BaselineUtc);
        Assert.Equal(1, result.Windows.Verdicts[WindowsPatchCompliance.Unknown]);
        var empty = await Read(Data() with { Hosts = [], Failures = [Failure(Guid.NewGuid(), "Windows")] });
        Assert.Equal(0, empty.ManagedDevices);
        Assert.Empty(empty.Windows.Verdicts);
        Assert.Equal(0, empty.Failures.Devices);
    }

    [Fact]
    public async Task IncompleteRegisterDoesNotChangeOtherMeasuresOrProduceZeroMatches()
    {
        var data = Data();
        foreach (var invalid in new[] {
            data with { RegisterPulled = null },
            data with { RegisterCount = 2 },
            data with { RegisterPulled = Now.AddDays(-1) },
            data with { RegisterPulled = Now.AddMinutes(1) },
            data with { Assets = [new("device-A", null, Now.AddDays(-1))] },
            data with { Assets = [new("a", null, Now), new(" A ", null, Now)], RegisterCount = 2 },
            data with { Assets = [], RegisterCount = 0 }
        })
        {
            var summary = await Read(invalid);
            Assert.Null(summary.Register);
            Assert.Equal(1, summary.Windows.Devices);
        }
        var unknown = await Read(data with { Assets = [new("DEVICE-A", "Private free text", Now)] });
        Assert.Equal(1, unknown.Register!.ByStatus["other"]);
        Assert.DoesNotContain("Private free text", JsonSerializer.Serialize(unknown));
    }
}
