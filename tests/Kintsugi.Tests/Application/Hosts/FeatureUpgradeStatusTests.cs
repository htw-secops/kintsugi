using Moq;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.Hosts;
using Kintsugi.Application.Hosts.Commands.CreateHost;
using Kintsugi.Application.PatchFailures;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Tests.Application.Hosts;

/// <summary>IP-1125: why a PC below the target release is not being upgraded, from the agent's <c>featureUpgrade</c> report,
/// and the check-in's word that a build is no longer serviced.</summary>
public class FeatureUpgradeStatusTests
{
    private const string Pro24H2 = "Windows 11 Pro 24H2 (26100)";

    private static string State(string featureUpgrade) => $$"""{"editionId":"Professional","featureUpgrade":{{featureUpgrade}}}""";

    [Fact]
    public void NotEligibleNamesWindowsOwnReason()
    {
        var text = FeatureUpgradeStatus.Describe(State("""{"target":"26H2","class":"notEligible","verdict":"GE26H2","reason":"Windows says CpuFms Tpm"}"""), "Windows 10 Pro 22H2 (19045)");
        Assert.Equal("Not eligible for Windows 11: Windows says CpuFms Tpm", text);
        var eleven = FeatureUpgradeStatus.Describe(State("""{"target":"26H2","class":"notEligible"}"""), Pro24H2);
        Assert.Equal("Not eligible for Windows 11 26H2", eleven);
    }

    [Fact]
    public void EachClassAndTheIsoStepSayWhatIsHappening()
    {
        Assert.Equal("Microsoft is holding the upgrade back from this model (safeguard hold 56318982)",
            FeatureUpgradeStatus.Describe(State("""{"class":"heldByMicrosoft","reason":"safeguard hold 56318982"}"""), Pro24H2));
        Assert.Equal("Kintsugi is repairing Windows' upgrade check",
            FeatureUpgradeStatus.Describe(State("""{"class":"noVerdict","step":"appraiser","stepOutcome":"running"}"""), Pro24H2));
        Assert.Contains("the last repair failed",
            FeatureUpgradeStatus.Describe(State("""{"class":"noVerdict","step":"appraiser","stepOutcome":"failed"}"""), Pro24H2));
        Assert.Equal("Upgrading from Kintsugi's Windows ISO",
            FeatureUpgradeStatus.Describe(State("""{"class":"noVerdict","step":"isoUpgrade","stepOutcome":"running"}"""), Pro24H2));
        Assert.Equal("Upgrading from Kintsugi's Windows ISO: a restart finishes it",
            FeatureUpgradeStatus.Describe(State("""{"class":"verdictFine","step":"isoUpgrade","stepOutcome":"staged"}"""), Pro24H2));
        // An ISO step that stopped or failed is not "upgrading": the class says where things stand.
        Assert.Equal("Kintsugi is repairing Windows' upgrade check",
            FeatureUpgradeStatus.Describe(State("""{"class":"noVerdict","step":"isoUpgrade","stepOutcome":"failed"}"""), Pro24H2));
        Assert.Contains("waiting for Windows Update to offer it",
            FeatureUpgradeStatus.Describe(State("""{"target":"26H2","class":"verdictFine"}"""), Pro24H2));
    }

    [Fact]
    public void AFalconPcSaysWhyTheIsoUpgradeWasNotTried()
    {
        Assert.Equal(
            "Kintsugi is repairing Windows' upgrade check. Kintsugi's ISO upgrade was not tried: CrowdStrike Falcon is present and the one ISO run so far rolled back on it",
            FeatureUpgradeStatus.Describe(State("""{"class":"noVerdict","isoSkipped":"crowdstrikeFalcon"}"""), Pro24H2));
        Assert.EndsWith("rolled back on it",
            FeatureUpgradeStatus.Describe(State("""{"target":"26H2","class":"verdictFine","isoSkipped":"crowdstrikeFalcon"}"""), Pro24H2));
        Assert.Equal("Kintsugi is repairing Windows' upgrade check",
            FeatureUpgradeStatus.Describe(State("""{"class":"noVerdict","isoSkipped":"somethingElse"}"""), Pro24H2));
        Assert.Null(FeatureUpgradeStatus.Describe(State("""{"isoSkipped":"crowdstrikeFalcon"}"""), Pro24H2));

        var row = OperatingSystemUpdateFailure.Explain("Windows",
            "Windows' upgrade check (its compatibility appraiser) could not be repaired: the compatibility appraiser exited 0x80092003. Kintsugi tries again in three days. "
            + FeatureUpgradeStatus.FalconIsoSkip + ", so this PC needs a person");
        Assert.Equal("Windows' upgrade check could not be repaired", row!.Title);
        Assert.Contains("CrowdStrike Falcon", row.SuggestedFix);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("""{"editionId":"Professional"}""")]
    [InlineData("""{"featureUpgrade":"x"}""")]
    [InlineData("""{"featureUpgrade":{"class":"somethingNew"}}""")]
    public void AnythingElseIsNoStatus(string? json) => Assert.Null(FeatureUpgradeStatus.Describe(json, Pro24H2));

    [Fact]
    public void AnUnsupportedBuildsReasonCarriesItAndTheHostPageShowsIt()
    {
        var host = new Host("h", "S1", Pro24H2, operatingSystemVersionId: "26100.9000");
        host.RecordHeartbeat(Kintsugi.Domain.Enums.HostStatus.Online);
        host.RecordWindowsUpdateState(State("""{"target":"26H2","class":"noVerdict"}"""));
        var baselines = new[] { WindowsPatchBaseline.Create("26200", 9000, DateTimeOffset.UtcNow.AddDays(-5)) };

        var dto = HostDto.FromEntity(host, windowsBaselines: baselines);

        Assert.Equal(WindowsPatchCompliance.UnsupportedOs, dto.PatchCompliance);
        Assert.EndsWith(". Kintsugi is repairing Windows' upgrade check", dto.PatchComplianceReason);
        Assert.Equal("Kintsugi is repairing Windows' upgrade check", dto.WindowsUpgrade);
    }

    [Theory]
    [InlineData(Pro24H2, "26100.9000", true)]
    [InlineData("Windows 11 Pro 25H2 (26200)", "26200.9000", false)]
    [InlineData("Windows 10 Pro 22H2 (19045)", "19045.6000", true)]
    [InlineData("Ubuntu 24.04", null, false)]
    public async Task TheCheckInAnswerSaysWhetherTheBuildIsNoLongerServiced(string os, string? version, bool expected)
    {
        var hosts = new Mock<IHostRepository>();
        var handler = new CreateHostCommandHandler(hosts.Object, Mock.Of<IUnitOfWork>(), Mock.Of<ICheckInLoadBalancer>(), Mock.Of<IPatchFailureRepository>(),
            Mock.Of<IRestartPolicyRepository>(),
            CheckInDoubles.Baselines(WindowsPatchBaseline.Create("26200", 9000, DateTimeOffset.UtcNow.AddDays(-5)), WindowsPatchBaseline.Create("26300", 100, DateTimeOffset.UtcNow.AddDays(-5))), Mock.Of<ILocationSettingsRepository>());

        var result = await handler.Handle(new CreateHostCommand("h", "S1", OperatingSystem: os, OperatingSystemVersionId: version), CancellationToken.None);

        Assert.Equal(expected, result.Host.WindowsNoLongerServiced);
        Assert.Null(result.Host.WindowsUpgrade);
    }

    [Fact]
    public void FailedUpdatesExplainsBothRepairFailuresBeforeTheCodesInsideThem()
    {
        var appraiser = OperatingSystemUpdateFailure.Explain("Windows",
            "Windows' upgrade check (its compatibility appraiser) could not be repaired: the compatibility appraiser exited 0x80092003; system repair: DISM exit code 0x80070005; the appraiser after it exited 0x80092003. Kintsugi tries again in three days");
        Assert.Equal("Windows' upgrade check could not be repaired", appraiser!.Title);
        Assert.True(appraiser.KintsugiRepairs);

        var iso = OperatingSystemUpdateFailure.Explain("Windows",
            "the in-place upgrade from Kintsugi's Windows ISO did not take (Windows rolled it back after the restart, setup result 0xC1900101-0x20017, and setup could not copy CrowdStrike\\CSBoot.sys into the new Windows); it is not tried again with the same ISO");
        Assert.Equal("Windows could not be upgraded from Kintsugi's ISO", iso!.Title);
        Assert.False(iso.KintsugiRepairs);

        Assert.True(OperatingSystemUpdateFailure.IsFeatureUpgradeRepair("Windows", "the in-place upgrade from Kintsugi's Windows ISO did not take (x)"));
        Assert.False(OperatingSystemUpdateFailure.IsFeatureUpgradeRepair("Windows", "install result code 4, 0x800F081F"));
        Assert.False(OperatingSystemUpdateFailure.IsFeatureUpgradeRepair("macOS", "the in-place upgrade from Kintsugi's Windows ISO did not take"));
    }
}
