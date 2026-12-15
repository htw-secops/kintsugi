using Moq;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.Vulnerabilities.Commands.RunVulnerabilityAssessment;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Tests.Application.Vulnerabilities;

/// <summary>The hourly KEV pass: a CVE CISA newly lists queues the products it names, and nothing else.</summary>
public class KevCheckOnlyTests
{
    private readonly Mock<IVulnerabilitySettingsProvider> _settingsProvider = new();
    private readonly Mock<IVulnerabilitySettingsRepository> _settingsRepository = new();
    private readonly Mock<IVulnerabilityRepository> _repository = new() { DefaultValue = DefaultValue.Empty };
    private readonly Mock<IKevCatalogClient> _kevCatalogClient = new();
    private readonly Mock<INvdClient> _nvdClient = new() { DefaultValue = DefaultValue.Empty };
    private readonly Mock<IOsvClient> _osvClient = new() { DefaultValue = DefaultValue.Empty };
    private readonly Mock<IInstalledPackageRepository> _packageRepository = new() { DefaultValue = DefaultValue.Empty };
    private readonly Mock<ICpeSuggestionClient> _cpeSuggestionClient = new() { DefaultValue = DefaultValue.Empty };
    private readonly Mock<IAiAgentSettingsRepository> _aiAgentSettingsRepository = new() { DefaultValue = DefaultValue.Empty };
    private readonly Mock<IUnitOfWork> _unitOfWork = new();
    private readonly Mock<IVulnerabilityRunProgress> _progress = new();

    private readonly List<Vulnerability> _added = new();

    public KevCheckOnlyTests()
    {
        _settingsProvider
            .Setup(s => s.GetAsync(It.IsAny<CancellationToken>()))
            // AutoSuggestCpes off, so nothing but the package stage does any work here.
            .ReturnsAsync(new VulnerabilitySettingsSnapshot(true, null, 24, 250, 4000, false, null, null));

        _kevCatalogClient
            .Setup(c => c.GetCatalogAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new KevCatalog(null, null, Array.Empty<KevEntry>()));

        // The database's answer, which is what the handler sees: rows added in this batch and not
        // yet saved are invisible to it, exactly as a real query is.
        _repository
            .Setup(r => r.GetVulnerabilitiesByCveIdAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, Vulnerability>(StringComparer.OrdinalIgnoreCase));

        _repository
            .Setup(r => r.AddVulnerabilityAsync(It.IsAny<Vulnerability>(), It.IsAny<CancellationToken>()))
            .Callback<Vulnerability, CancellationToken>((v, _) => _added.Add(v))
            .Returns(Task.CompletedTask);

        // The three stages that run before the package one, answered with nothing so this test is
        // only about the fourth.
        _repository
            .Setup(r => r.GetKnownExploitedAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<Vulnerability>());
        _repository
            .Setup(r => r.GetMappingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<CpeMapping>());
        _repository
            .Setup(r => r.GetInstalledApplicationSubjectsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<DiscoveredSubject>());
        _repository
            .Setup(r => r.GetOperatingSystemFactsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<HostOperatingSystemFacts>());
        _repository
            .Setup(r => r.GetInstalledVersionsBySubjectAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, IReadOnlyList<string>>());
        _repository
            .Setup(r => r.GetAssessmentsDueAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<CpeAssessment>());

        // The package stage's own reconcile: nothing to add and nothing stale, so `due` below is
        // exactly what the test hands it.
        _packageRepository
            .Setup(p => p.GetDistinctPackageTriplesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<PackageTriple>());
        _repository
            .Setup(r => r.GetQueuedPackageTriplesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<PackageTriple>());
        _repository
            .Setup(r => r.GetOsvAdvisoriesAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, OsvAdvisory>(StringComparer.OrdinalIgnoreCase));

        // A UBUNTU-CVE- identifier names its own CVE, but an unscored CVE still has its record
        // fetched for a vector. No vector here, which is a real answer for a distribution-only
        // advisory and keeps this test off the scoring path.
        _osvClient
            .Setup(c => c.GetAdvisoryAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string osvId, CancellationToken _) =>
                new OsvAdvisoryRecord(new[] { OsvAdvisory.CveFromIdentifier(osvId) ?? osvId }, null));
    }

    private RunVulnerabilityAssessmentCommandHandler Handler() => new(
        _settingsProvider.Object,
        _settingsRepository.Object,
        _repository.Object,
        _kevCatalogClient.Object,
        _nvdClient.Object,
        _osvClient.Object,
        _packageRepository.Object,
        _cpeSuggestionClient.Object,
        TestAiResolver.Over(_aiAgentSettingsRepository.Object),
        _unitOfWork.Object,
        _progress.Object);

    private (CpeMapping Mapping, CpeAssessment Assessment) Confirmed(string vendor, string product)
    {
        var mapping = CpeMapping.Discover(CpeSubjectKind.Application, product, product);
        mapping.Confirm(vendor, product, CpeSuggestionSource.Manual);
        var assessment = CpeAssessment.Queue(mapping.Id, "1.0");
        assessment.RecordAssessment(0, 0);
        return (mapping, assessment);
    }

    private void CatalogLists(params KevEntry[] entries) => _kevCatalogClient
        .Setup(c => c.GetCatalogAsync(It.IsAny<CancellationToken>()))
        .ReturnsAsync(new KevCatalog(null, null, entries));

    private static KevEntry Entry(string cve, string vendor, string product) =>
        new(cve, vendor, product, null, DateTimeOffset.UtcNow, null, false, null, null);

    [Fact]
    public async Task ANewlyListedCve_QueuesTheProductItNames_AndNothingElse()
    {
        var chrome = Confirmed("google", "chrome");
        var slack = Confirmed("slack", "slack");
        _repository.Setup(r => r.GetMappingsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new[] { chrome.Mapping, slack.Mapping });
        _repository.Setup(r => r.GetAssessmentsForMappingAsync(chrome.Mapping.Id, It.IsAny<CancellationToken>())).ReturnsAsync(new[] { chrome.Assessment });
        _repository.Setup(r => r.GetAssessmentsForMappingAsync(slack.Mapping.Id, It.IsAny<CancellationToken>())).ReturnsAsync(new[] { slack.Assessment });
        CatalogLists(Entry("CVE-2026-1", "Google", "Chrome"));

        await Handler().Handle(new RunVulnerabilityAssessmentCommand(KevCheckOnly: true), CancellationToken.None);

        // Chrome was named, so NVD is asked about it and nothing else.
        _nvdClient.Verify(c => c.GetCvesForCpeAsync(It.Is<string>(n => n.Contains(":chrome:")), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Once);
        _nvdClient.Verify(c => c.GetCvesForCpeAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ACveAlreadyListed_QueuesNothing()
    {
        var chrome = Confirmed("google", "chrome");
        var known = Vulnerability.Create("CVE-2026-1");
        known.ApplyKevEntry(DateTimeOffset.UtcNow, null, false, null, null);
        _repository.Setup(r => r.GetMappingsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new[] { chrome.Mapping });
        _repository.Setup(r => r.GetAssessmentsForMappingAsync(chrome.Mapping.Id, It.IsAny<CancellationToken>())).ReturnsAsync(new[] { chrome.Assessment });
        _repository
            .Setup(r => r.GetVulnerabilitiesByCveIdAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, Vulnerability>(StringComparer.OrdinalIgnoreCase) { ["CVE-2026-1"] = known });
        CatalogLists(Entry("CVE-2026-1", "Google", "Chrome"));

        await Handler().Handle(new RunVulnerabilityAssessmentCommand(KevCheckOnly: true), CancellationToken.None);

        Assert.NotNull(chrome.Assessment.LastAssessedUtc);
    }

    [Fact]
    public async Task AProductNamedOnlyInPart_IsNotQueued()
    {
        var office = Confirmed("microsoft", "office");
        _repository.Setup(r => r.GetMappingsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new[] { office.Mapping });
        _repository.Setup(r => r.GetAssessmentsForMappingAsync(office.Mapping.Id, It.IsAny<CancellationToken>())).ReturnsAsync(new[] { office.Assessment });
        CatalogLists(Entry("CVE-2026-1", "Microsoft", "Office Word"));

        await Handler().Handle(new RunVulnerabilityAssessmentCommand(KevCheckOnly: true), CancellationToken.None);

        Assert.NotNull(office.Assessment.LastAssessedUtc);
    }

    [Fact]
    public async Task TheHourlyPass_AsksNvdOnlyAboutTheNamedPair_NotTheHeadOfTheQueue()
    {
        var chrome = Confirmed("google", "chrome");
        var slack = Confirmed("slack", "slack");
        _repository.Setup(r => r.GetMappingsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new[] { chrome.Mapping, slack.Mapping });
        _repository.Setup(r => r.GetAssessmentsForMappingAsync(chrome.Mapping.Id, It.IsAny<CancellationToken>())).ReturnsAsync(new[] { chrome.Assessment });
        _repository.Setup(r => r.GetAssessmentsForMappingAsync(slack.Mapping.Id, It.IsAny<CancellationToken>())).ReturnsAsync(new[] { slack.Assessment });
        // The daily queue's head is a pair the new CVE does not name. The hourly pass must not touch it.
        _repository.Setup(r => r.GetAssessmentsDueAsync(It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(new[] { slack.Assessment });
        CatalogLists(Entry("CVE-2026-1", "Google", "Chrome"));

        await Handler().Handle(new RunVulnerabilityAssessmentCommand(KevCheckOnly: true), CancellationToken.None);

        _nvdClient.Verify(c => c.GetCvesForCpeAsync(It.Is<string>(n => n.Contains(":chrome:")), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Once);
        _nvdClient.Verify(c => c.GetCvesForCpeAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Once);
        _repository.Verify(r => r.GetAssessmentsDueAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
