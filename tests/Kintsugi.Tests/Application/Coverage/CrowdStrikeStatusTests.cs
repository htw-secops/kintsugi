using Kintsugi.Application.Coverage;
using Kintsugi.Application.SecurityAgents;
using Kintsugi.Domain.Entities;
using static Kintsugi.Tests.Application.Coverage.CoverageTestData;

namespace Kintsugi.Tests.Application.Coverage;

public class CrowdStrikeStatusTests
{
    private static string? Word(
        string? view = SecurityAgentCoverage.Ok, FalconDevice? device = null, bool cloud = true, DateTimeOffset? hostSeen = null, bool expected = true) =>
        CrowdStrikeStatus.Of(expected, view, "7.18", device, cloud, hostSeen ?? Now, Now)?.Word;

    private static FalconDevice Healthy(DateTimeOffset? seen = null) => ADevice("aid", lastSeen: seen ?? Now.AddHours(-2));

    [Fact]
    public void EveryWord_IsProducedByItsOwnCondition()
    {
        Assert.Equal(CrowdStrikeStatus.Contained, Word(device: ADevice("a", lastSeen: Now, containment: "contained")));
        Assert.Equal(CrowdStrikeStatus.Contained, Word(device: ADevice("a", lastSeen: Now, containment: "containment_pending")));
        Assert.Equal(CrowdStrikeStatus.NotInstalled, Word(SecurityAgentCoverage.Missing, Healthy()));
        Assert.Equal(CrowdStrikeStatus.Stopped, Word(SecurityAgentCoverage.Stopped, Healthy()));
        Assert.Equal(CrowdStrikeStatus.NotInCrowdStrike, Word(device: null));
        Assert.Equal(CrowdStrikeStatus.NotSeen, Word(device: Healthy(Now.AddDays(-8))));
        Assert.Equal(CrowdStrikeStatus.ReducedFunctionality, Word(device: ADevice("a", lastSeen: Now, reduced: true)));
        Assert.Equal(CrowdStrikeStatus.Degraded, Word(SecurityAgentCoverage.Degraded, Healthy()));
        Assert.Equal(CrowdStrikeStatus.Unknown, Word(SecurityAgentCoverage.Unknown, Healthy()));
        Assert.Equal(CrowdStrikeStatus.Ok, Word(device: Healthy()));
    }

    [Fact]
    public void TheSeverityOrder_PutsContainedFirst_ThenTheDeviceViewsMissingAndStopped_BeforeTheCloudGaps()
    {
        var contained = ADevice("a", lastSeen: Now.AddDays(-30), containment: "contained", reduced: true);
        Assert.Equal(CrowdStrikeStatus.Contained, Word(SecurityAgentCoverage.Missing, contained));
        Assert.Equal(CrowdStrikeStatus.NotInstalled, Word(SecurityAgentCoverage.Missing, null));
        Assert.Equal(CrowdStrikeStatus.Stopped, Word(SecurityAgentCoverage.Stopped, null));
        Assert.Equal(CrowdStrikeStatus.NotInCrowdStrike, Word(SecurityAgentCoverage.Degraded, null));
        Assert.Equal(CrowdStrikeStatus.NotSeen, Word(SecurityAgentCoverage.Degraded, ADevice("a", lastSeen: Now.AddDays(-9), reduced: true)));
        Assert.Equal(CrowdStrikeStatus.ReducedFunctionality, Word(SecurityAgentCoverage.Degraded, ADevice("a", lastSeen: Now, reduced: true)));
    }

    [Fact]
    public void NotSeen_ComparesWithTheHostsOwnCheckIn_SoAnOffHostIsNotFlagged_AndSevenDaysExactlyIsNot()
    {
        // The device last saw CrowdStrike 20 days ago and checked in to Kintsugi then too: simply off.
        Assert.Equal(CrowdStrikeStatus.Ok, Word(device: Healthy(Now.AddDays(-20)), hostSeen: Now.AddDays(-20)));
        Assert.Equal(CrowdStrikeStatus.Ok, Word(device: Healthy(Now.AddDays(-7)), hostSeen: Now));
        Assert.Equal(CrowdStrikeStatus.NotSeen, Word(device: Healthy(Now.AddDays(-7).AddSeconds(-1)), hostSeen: Now));
    }

    [Fact]
    public void WithoutCloudView_OnlyTheDeviceViewCounts_AndTheReasonSaysSo()
    {
        var contained = ADevice("a", lastSeen: Now.AddDays(-30), containment: "contained", reduced: true);
        Assert.Equal(CrowdStrikeStatus.Ok, Word(device: contained, cloud: false));
        Assert.Equal(CrowdStrikeStatus.Ok, Word(device: null, cloud: false));
        Assert.Equal(CrowdStrikeStatus.Stopped, Word(SecurityAgentCoverage.Stopped, null, cloud: false));
        var verdict = CrowdStrikeStatus.Of(true, SecurityAgentCoverage.Ok, "7.18", null, false, Now, Now)!;
        Assert.Contains("CrowdStrike's own view is not available", verdict.Reason);
    }

    [Fact]
    public void ThePlatformWhereFalconIsNotExpected_HasNoWord()
    {
        Assert.Null(Word(expected: false));
    }

    [Fact]
    public void TheReason_GivesBothViewsInPlainWords()
    {
        var verdict = CrowdStrikeStatus.Of(true, SecurityAgentCoverage.Ok, "7.18", Healthy(), true, Now, Now)!;
        Assert.Equal("On the device: running (7.18). In CrowdStrike: last seen 2 hours ago, normal.", verdict.Reason);
    }

    [Fact]
    public void TheCloudView_IsAvailableOnlyWhenEnabledConfiguredAndPulledWithin26Hours()
    {
        Assert.False(CrowdStrikeStatus.ViewAvailable(null, Now));

        var settings = FalconSettings.Create(true, "client-id", "client-secret", "https://api.crowdstrike.com", null);
        Assert.False(CrowdStrikeStatus.ViewAvailable(settings, Now)); // never pulled

        settings.RecordDevicePull(10, Now.AddHours(-26));
        Assert.True(CrowdStrikeStatus.ViewAvailable(settings, Now));
        settings.RecordDevicePull(10, Now.AddHours(-26).AddSeconds(-1));
        Assert.False(CrowdStrikeStatus.ViewAvailable(settings, Now)); // stale

        var disabled = FalconSettings.Create(false, "client-id", "client-secret", null, null);
        disabled.RecordDevicePull(10, Now);
        Assert.False(CrowdStrikeStatus.ViewAvailable(disabled, Now));

        // A failed pull keeps the last success, so the view stays until it is too old.
        var failed = FalconSettings.Create(true, "client-id", "client-secret", "https://api.crowdstrike.com", null);
        failed.RecordDevicePull(10, Now.AddHours(-3));
        failed.RecordDevicePullFailure("boom", Now);
        Assert.True(CrowdStrikeStatus.ViewAvailable(failed, Now));
    }
}
