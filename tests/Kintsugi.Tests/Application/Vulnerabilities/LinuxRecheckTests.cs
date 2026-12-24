using Moq;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.Vulnerabilities.Commands.RunVulnerabilityAssessment;
using Kintsugi.Domain.Entities;
using Kintsugi.WebApi.Vulnerabilities;

namespace Kintsugi.Tests.Application.Vulnerabilities;

/// <summary>IP-1341: counts refresh within minutes of a patch run, not at the next full pass.</summary>
public class LinuxRecheckTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 22, 1, 0, 0, TimeSpan.Zero);

    [Fact]
    public void TheTrigger_IsAHostThatPatchedAndThenReportedItsPackages()
    {
        var host = Guid.NewGuid();

        var hosts = LinuxRecheckBackgroundService.HostsToRecheck(
            [new HostPatchedAt(host, T0)], new Dictionary<Guid, DateTimeOffset>());

        Assert.Equal([host], hosts);
    }

    [Fact]
    public void TheTrigger_IsNothing_WhenThatPatchWasAlreadyRechecked()
    {
        var host = Guid.NewGuid();

        var hosts = LinuxRecheckBackgroundService.HostsToRecheck(
            [new HostPatchedAt(host, T0)], new Dictionary<Guid, DateTimeOffset> { [host] = T0 });

        Assert.Empty(hosts);
    }

    [Fact]
    public void TheTrigger_FiresAgain_ForALaterPatchOnTheSameHost()
    {
        var host = Guid.NewGuid();

        var hosts = LinuxRecheckBackgroundService.HostsToRecheck(
            [new HostPatchedAt(host, T0.AddHours(1))], new Dictionary<Guid, DateTimeOffset> { [host] = T0 });

        Assert.Equal([host], hosts);
    }

    [Fact]
    public async Task APackagesOnlyRun_AssessesTheHostsTriples_AndTouchesNoNvdOrCatalogueStage()
    {
        var triple = new PackageTriple("Ubuntu:22.04", "openssl", "3.0.2-0ubuntu1.20");
        var assessment = PackageAssessment.Queue(triple.Ecosystem, triple.Name, triple.Version);
        var hostId = Guid.NewGuid();

        var settings = new Mock<IVulnerabilitySettingsProvider>();
        settings.Setup(s => s.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VulnerabilitySettingsSnapshot(true, null, 24, 250, 4000, false, null, null));

        // Strict: any call to CISA, VulnCheck or NVD throws, which is the assertion.
        var kev = new Mock<IKevCatalogClient>(MockBehavior.Strict);
        var vulnCheck = new Mock<IVulnCheckKevClient>(MockBehavior.Strict);
        var nvd = new Mock<INvdClient>(MockBehavior.Strict);
        var osv = new Mock<IOsvClient>();
        osv.Setup(c => c.QueryBatchAsync(It.IsAny<IReadOnlyList<OsvPackageQuery>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<OsvPackageQuery> q, CancellationToken _) =>
                q.Select(x => new OsvQueryResult(x, [])).ToList());

        var packages = new Mock<IInstalledPackageRepository> { DefaultValue = DefaultValue.Empty };
        packages.Setup(p => p.GetPackageTriplesForHostsAsync(It.Is<IReadOnlyCollection<Guid>>(ids => ids.Contains(hostId)), It.IsAny<CancellationToken>()))
            .ReturnsAsync([triple]);
        packages.Setup(p => p.GetDistinctPackageTriplesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([triple]);

        var repository = new Mock<IVulnerabilityRepository> { DefaultValue = DefaultValue.Empty };
        repository.Setup(r => r.GetQueuedPackageTriplesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([triple]);
        repository.Setup(r => r.GetPackageAssessmentsForTriplesAsync(It.IsAny<IReadOnlyCollection<PackageTriple>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([assessment]);
        repository.Setup(r => r.GetVulnerabilitiesByCveIdAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, Vulnerability>(StringComparer.OrdinalIgnoreCase));
        repository.Setup(r => r.GetOsvAdvisoriesAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, OsvAdvisory>(StringComparer.OrdinalIgnoreCase));

        var handler = new RunVulnerabilityAssessmentCommandHandler(
            settings.Object, new Mock<IVulnerabilitySettingsRepository>().Object, repository.Object, kev.Object, vulnCheck.Object,
            nvd.Object, osv.Object, packages.Object, new Mock<ICpeSuggestionClient>().Object,
            TestAiResolver.Over(new Mock<IAiAgentSettingsRepository> { DefaultValue = DefaultValue.Empty }.Object),
            new Mock<IUnitOfWork>().Object, new Mock<IVulnerabilityRunProgress>().Object);

        var result = await handler.Handle(
            new RunVulnerabilityAssessmentCommand(PackagesOnly: true, PackagesOnlyHostIds: [hostId]), CancellationToken.None);

        Assert.True(result.Attempted);
        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(1, result.AssessmentsCompleted);
        Assert.NotNull(assessment.LastAssessedUtc);
        // The whole-queue read is the full pass's; the re-check reads only its own hosts' triples.
        repository.Verify(r => r.GetPackageAssessmentsDueAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        kev.VerifyNoOtherCalls();
        vulnCheck.VerifyNoOtherCalls();
        nvd.VerifyNoOtherCalls();
    }
}
