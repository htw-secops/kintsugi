using System.Text.Json;
using Kintsugi.Application.Hosts.Commands.CreateHost;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Tests.Application;

/// <summary>PR 6: the Windows Update policy and last scan a Windows agent reports, so "why is it behind" can be answered.</summary>
public class HostWindowsUpdateTests
{
    private static readonly DateTimeOffset Scanned = new(2026, 11, 30, 1, 0, 0, TimeSpan.Zero);

    /// <summary>The Windows agent's own JSON (`update_diagnostics::WindowsUpdateReport`) binds the way the API reads bodies.</summary>
    [Fact]
    public void TheAgentsJson_BindsIntoTheCommand()
    {
        const string json = """
            {"hostname":"h","serialNumber":"S1","windowsUpdate":{"wsusServer":"http://wsus.example.com:8530","useWsusServer":true,
             "deferQualityUpdates":true,"deferQualityUpdatesDays":14,"targetReleaseVersion":"24H2","noAutoUpdate":false,
             "pauseQualityUpdates":false,"pauseFeatureUpdates":true,
             "scan":{"scannedAtUtc":"2026-11-30T01:00:00Z","resultCode":2,"updatesFound":0,"lastDetectUtc":"2026-11-30T00:30:00Z"}}}
            """;

        var report = JsonSerializer.Deserialize<CreateHostCommand>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web))!.WindowsUpdate!;

        Assert.Equal("http://wsus.example.com:8530", report.WsusServer);
        Assert.Equal(14, report.DeferQualityUpdatesDays);
        Assert.True(report.PauseFeatureUpdates);
        Assert.Equal(0, report.Scan!.UpdatesFound);
        Assert.Equal(Scanned, report.Scan.ScannedAtUtc);
    }

    /// <summary>The agent reads DeferQualityUpdatesPeriodInDays as a u32 straight from the registry, so a value above 2^31-1
    /// (Windows stores any dword) arrives as a number an <c>int?</c> cannot bind. That was a 400 on every check-in, the host
    /// never registering at all. It must bind, and be kept as unknown like any other value out of range.</summary>
    [Theory]
    [InlineData(4294967295)]
    [InlineData(2147483648)]
    public void ADeferralTheAgentReadsAsAnUnsignedNumberAboveIntMax_BindsAndIsKeptAsUnknown(long days)
    {
        var json = $$$"""{"hostname":"h","serialNumber":"S1","windowsUpdate":{"deferQualityUpdates":true,"deferQualityUpdatesDays":{{{days}}}}}""";

        var command = JsonSerializer.Deserialize<CreateHostCommand>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var host = new Host("h", "S1");
        host.RecordWindowsUpdate(command.WindowsUpdate);

        Assert.Equal(true, host.WuDeferQualityUpdates);
        Assert.Null(host.WuDeferQualityUpdatesDays);
    }

    [Fact]
    public void AnOlderAgentWithNoFieldBindsAsNull()
    {
        var command = JsonSerializer.Deserialize<CreateHostCommand>("""{"hostname":"h","serialNumber":"S1"}""", new JsonSerializerOptions(JsonSerializerDefaults.Web));

        Assert.Null(command!.WindowsUpdate);
    }

    [Fact]
    public void PolicyKeysThatAreSet_AreStored()
    {
        var host = new Host("h", "S1");

        host.RecordWindowsUpdate(new WindowsUpdateReport("http://wsus.example.com", true, true, 14, "24H2", false, false, true,
            new WindowsUpdateScan(Scanned, 2, 3, Scanned.AddMinutes(-30))));

        Assert.Equal("http://wsus.example.com", host.WuWsusServer);
        Assert.True(host.WuUseWsusServer);
        Assert.True(host.WuDeferQualityUpdates);
        Assert.Equal(14, host.WuDeferQualityUpdatesDays);
        Assert.Equal("24H2", host.WuTargetReleaseVersion);
        Assert.True(host.WuPauseFeatureUpdates);
        Assert.Equal(3, host.WuScanUpdatesFound);
        Assert.Equal(2, host.WuScanResultCode);
        Assert.Equal(Scanned.AddMinutes(-30), host.WuLastDetectUtc);
    }

    /// <summary>A host with no policy keys reports an object of nulls; that clears what an earlier report said (an administrator removed the WSUS policy) and does not crash.</summary>
    [Fact]
    public void PolicyKeysThatAreMissing_ClearTheOldOnesAndKeepTheScan()
    {
        var host = new Host("h", "S1");
        host.RecordWindowsUpdate(new WindowsUpdateReport("http://wsus.example.com", true, Scan: new WindowsUpdateScan(Scanned, 2, 3)));

        host.RecordWindowsUpdate(new WindowsUpdateReport());

        Assert.Null(host.WuWsusServer);
        Assert.Null(host.WuUseWsusServer);
        Assert.Null(host.WuDeferQualityUpdates);
        Assert.Equal(3, host.WuScanUpdatesFound);   // a check-in whose search failed has no scan: the last good one stays
    }

    [Fact]
    public void NoReportAtAll_ChangesNothing()
    {
        var host = new Host("h", "S1");
        host.RecordWindowsUpdate(new WindowsUpdateReport("http://wsus.example.com"));

        host.RecordWindowsUpdate(null);

        Assert.Equal("http://wsus.example.com", host.WuWsusServer);
    }

    [Fact]
    public void ALongWsusAddressIsCutToItsColumn()
    {
        var host = new Host("h", "S1");

        host.RecordWindowsUpdate(new WindowsUpdateReport(new string('a', 400)));

        Assert.Equal(Host.MaxWuTextLength, host.WuWsusServer!.Length);
    }

    /// A silly number must not refuse the check-in (the validator once did, which would have taken the host stale):
    /// it is kept as unknown and the rest of the report is still recorded.
    [Fact]
    public void ANumberOutOfRangeIsKeptAsUnknown_AndTheRestOfTheReportStays()
    {
        var host = new Host("h", "S1");

        host.RecordWindowsUpdate(new WindowsUpdateReport("http://wsus.example.com", DeferQualityUpdatesDays: 5000, Scan: new WindowsUpdateScan(Scanned, 2, -1)));

        Assert.Equal("http://wsus.example.com", host.WuWsusServer);
        Assert.Null(host.WuDeferQualityUpdatesDays);
        Assert.Null(host.WuScanUpdatesFound);
        Assert.Equal(2, host.WuScanResultCode);
    }
}
