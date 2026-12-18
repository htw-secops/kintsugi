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
    private readonly Mock<IVulnCheckKevClient> _vulnCheck = new();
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

        CatalogLists();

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
            .Setup(r => r.GetKevCvesToScoreAsync(It.IsAny<DateTimeOffset>(), It.IsAny<DateTimeOffset>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<Vulnerability>());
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
        _vulnCheck.Object,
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
        .ReturnsAsync(new KevCatalog("2026.12.15", new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero),
            entries.Length > 0 ? entries : [Entry("CVE-2026-9999", "Unrelated", "Product")]));

    private static KevEntry Entry(string cve, string vendor, string product) =>
        new(cve, vendor, product, null, DateTimeOffset.UtcNow, null, false, null, null);

    [Theory]
    [InlineData("9999.01.01", "9999-01-01", "CVE-2026-1002", "CVE-2026-1003")] // future version
    [InlineData("2026.12.14", "2026-12-14", "CVE-2026-1002", "CVE-2026-1003")] // older version
    [InlineData("2026.12.16", "2026-12-14", "CVE-2026-1002", "CVE-2026-1003")] // old release
    [InlineData("2026.12.15", "2026-12-15", "CVE-2026-1002", "CVE-2026-1004")] // same version lost a row
    [InlineData("2026.12.16", "2026-12-16", "CVE-2026-1004", "CVE-2026-1005")] // two additions hide two losses
    [InlineData("2026.12.16", "2026-12-16", "CVE-2026-1002", "CVE-2026-1002")]
    [InlineData("2026.12.16", "2026-12-16", "CVE-2026-1002", "CVE-2026-3")]
    public async Task SuspiciousCatalogKeepsPreviousFlagsMetadataAndRefreshTime(
        string version, string release, string second, string third)
    {
        var settings = VulnerabilitySettings.Create(true, null, null, null, false);
        settings.RecordKevRefresh("2026.12.15");
        var refreshed = settings.KevRefreshedUtc;
        var ct = CancellationToken.None;
        var previous = new[] { Listed("CVE-2026-1001"), Listed("CVE-2026-1002"), Listed("CVE-2026-1003") };
        _settingsRepository.Setup(s => s.GetAsync(ct)).ReturnsAsync(settings);
        _repository.Setup(r => r.GetKnownExploitedAsync(ct)).ReturnsAsync(previous);
        _repository.Setup(r => r.GetVulnerabilitiesByCveIdAsync(It.IsAny<IReadOnlyCollection<string>>(), ct))
            .ReturnsAsync(previous.ToDictionary(v => v.CveId));
        _kevCatalogClient.Setup(c => c.GetCatalogAsync(ct)).ReturnsAsync(new KevCatalog(
            version, DateTimeOffset.Parse(release + "T00:00:00Z"),
            [Entry(previous[0].CveId, "Changed", "Product"), Entry(second, "A", "B"), Entry(third, "A", "B")]));

        var result = await Handler().Handle(new(KevCheckOnly: true), ct);

        Assert.False(result.Succeeded);
        Assert.Equal(0, result.KevEntries);
        Assert.Equal(refreshed, settings.KevRefreshedUtc);
        Assert.Equal("2026.12.15", settings.KevCatalogVersion);
        Assert.Empty(_added);
        Assert.All(previous, v =>
        {
            Assert.True(v.KnownExploited);
            Assert.Equal("Microsoft", v.KevVendorProject);
        });
    }

    [Fact]
    public async Task NewerCatalogCanWithdrawOneListingAndTheSameReleaseCanRefreshAgain()
    {
        var settings = VulnerabilitySettings.Create(true, null, null, null, false);
        settings.RecordKevRefresh("2026.12.15.2");
        var ct = CancellationToken.None;
        var retained = Listed("CVE-2026-1001");
        var withdrawn = Listed("CVE-2026-1002");
        _settingsRepository.Setup(s => s.GetAsync(ct)).ReturnsAsync(settings);
        _repository.Setup(r => r.GetKnownExploitedAsync(ct)).ReturnsAsync([retained, withdrawn]);
        _repository.Setup(r => r.GetVulnerabilitiesByCveIdAsync(It.IsAny<IReadOnlyCollection<string>>(), ct))
            .ReturnsAsync(new Dictionary<string, Vulnerability> { [retained.CveId] = retained });
        _kevCatalogClient.Setup(c => c.GetCatalogAsync(ct)).ReturnsAsync(new KevCatalog(
            "2026.12.15.10", new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero),
            [Entry(retained.CveId, "Updated", "Product")]));

        var handler = Handler();
        Assert.True((await handler.Handle(new(KevCheckOnly: true), ct)).Succeeded);
        Assert.True(retained.KnownExploited);
        Assert.Equal("Updated", retained.KevVendorProject);
        Assert.False(withdrawn.KnownExploited);
        Assert.Equal("2026.12.15.10", settings.KevCatalogVersion);

        _repository.Setup(r => r.GetKnownExploitedAsync(ct)).ReturnsAsync([retained]);
        Assert.True((await handler.Handle(new(KevCheckOnly: true), ct)).Succeeded);
    }

    [Fact]
    public async Task ANewlyListedCve_QueuesTheProductItNames_AndNothingElse()
    {
        var chrome = Confirmed("google", "chrome");
        var slack = Confirmed("slack", "slack");
        _repository.Setup(r => r.GetMappingsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new[] { chrome.Mapping, slack.Mapping });
        _repository.Setup(r => r.GetAssessmentsForMappingAsync(chrome.Mapping.Id, It.IsAny<CancellationToken>())).ReturnsAsync(new[] { chrome.Assessment });
        _repository.Setup(r => r.GetAssessmentsForMappingAsync(slack.Mapping.Id, It.IsAny<CancellationToken>())).ReturnsAsync(new[] { slack.Assessment });
        CatalogLists(Entry("CVE-2026-0001", "Google", "Chrome"));

        await Handler().Handle(new RunVulnerabilityAssessmentCommand(KevCheckOnly: true), CancellationToken.None);

        // Chrome was named, so NVD is asked about it and nothing else.
        _nvdClient.Verify(c => c.GetCvesForCpeAsync(It.Is<string>(n => n.Contains(":chrome:")), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Once);
        _nvdClient.Verify(c => c.GetCvesForCpeAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ACveAlreadyListed_QueuesNothing()
    {
        var chrome = Confirmed("google", "chrome");
        var known = Vulnerability.Create("CVE-2026-0001");
        known.ApplyKevEntry(DateTimeOffset.UtcNow, null, false, null, null);
        _repository.Setup(r => r.GetMappingsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new[] { chrome.Mapping });
        _repository.Setup(r => r.GetAssessmentsForMappingAsync(chrome.Mapping.Id, It.IsAny<CancellationToken>())).ReturnsAsync(new[] { chrome.Assessment });
        _repository
            .Setup(r => r.GetVulnerabilitiesByCveIdAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, Vulnerability>(StringComparer.OrdinalIgnoreCase) { ["CVE-2026-0001"] = known });
        CatalogLists(Entry("CVE-2026-0001", "Google", "Chrome"));

        await Handler().Handle(new RunVulnerabilityAssessmentCommand(KevCheckOnly: true), CancellationToken.None);

        Assert.NotNull(chrome.Assessment.LastAssessedUtc);
    }

    [Fact]
    public async Task AProductNamedOnlyInPart_IsNotQueued()
    {
        var office = Confirmed("microsoft", "office");
        _repository.Setup(r => r.GetMappingsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new[] { office.Mapping });
        _repository.Setup(r => r.GetAssessmentsForMappingAsync(office.Mapping.Id, It.IsAny<CancellationToken>())).ReturnsAsync(new[] { office.Assessment });
        CatalogLists(Entry("CVE-2026-0001", "Microsoft", "Office Word"));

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
        CatalogLists(Entry("CVE-2026-0001", "Google", "Chrome"));

        await Handler().Handle(new RunVulnerabilityAssessmentCommand(KevCheckOnly: true), CancellationToken.None);

        _nvdClient.Verify(c => c.GetCvesForCpeAsync(It.Is<string>(n => n.Contains(":chrome:")), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Once);
        _nvdClient.Verify(c => c.GetCvesForCpeAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Once);
        _repository.Verify(r => r.GetAssessmentsDueAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private static Vulnerability Listed(string cve)
    {
        var vulnerability = Vulnerability.Create(cve);
        vulnerability.ApplyKevEntry(DateTimeOffset.UtcNow.AddDays(-1), null, false, null, null, "Microsoft", "IIS", "IIS RCE");
        return vulnerability;
    }

    private static NvdCveRecord Scored(string cve, double score) =>
        new(cve, "A flaw.", score, "CVSS:3.1/AV:N", "CRITICAL", "3.1", DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow);

    private void ToScore(params Vulnerability[] vulnerabilities) => _repository
        .Setup(r => r.GetKevCvesToScoreAsync(It.IsAny<DateTimeOffset>(), It.IsAny<DateTimeOffset>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
        .ReturnsAsync(vulnerabilities);

    [Fact]
    public async Task AListingWithoutAScore_IsScoredFromNvdById_AndMarkedChecked()
    {
        var iis = Listed("CVE-2026-9");
        ToScore(iis);
        _nvdClient.Setup(c => c.GetCveAsync("CVE-2026-9", It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(Scored("CVE-2026-9", 9.8));
        CatalogLists();

        await Handler().Handle(new RunVulnerabilityAssessmentCommand(KevCheckOnly: true), CancellationToken.None);

        Assert.Equal(9.8, iis.CvssBaseScore);
        Assert.Equal("CRITICAL", iis.CvssSeverity);
        Assert.NotNull(iis.NvdCheckedUtc);
        Assert.True(iis.KnownExploited);
        _repository.Verify(r => r.GetKevCvesToScoreAsync(It.IsAny<DateTimeOffset>(), It.IsAny<DateTimeOffset>(), 10, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ACveNvdDoesNotHoldYet_IsMarkedChecked_SoItIsNotAskedAgainEveryPass()
    {
        var iis = Listed("CVE-2026-9");
        ToScore(iis);
        _nvdClient.Setup(c => c.GetCveAsync("CVE-2026-9", It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync((NvdCveRecord?)null);
        CatalogLists();

        await Handler().Handle(new RunVulnerabilityAssessmentCommand(KevCheckOnly: true), CancellationToken.None);

        Assert.Null(iis.CvssBaseScore);
        Assert.NotNull(iis.NvdCheckedUtc);
    }

    [Fact]
    public async Task NvdRefusing_StopsTheScoring_WithoutFailingTheRun_AndLeavesTheRestUnchecked()
    {
        var first = Listed("CVE-2026-8");
        var second = Listed("CVE-2026-9");
        ToScore(first, second);
        _nvdClient
            .Setup(c => c.GetCveAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Kintsugi.Application.Common.Exceptions.ExternalServiceException("rate limit"));
        CatalogLists();

        var result = await Handler().Handle(new RunVulnerabilityAssessmentCommand(KevCheckOnly: true), CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Null(first.NvdCheckedUtc);
        Assert.Null(second.NvdCheckedUtc);
        _nvdClient.Verify(c => c.GetCveAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    private static VulnCheckEntry Listed(string cve, bool canary = false) =>
        new(cve, "Rejetto", "hfs2", "Rejetto hfs2 Template Injection", DateTimeOffset.UtcNow.AddDays(-1), "Remote code execution.", canary);

    [Fact]
    public async Task WithoutAToken_VulnCheckIsNeverAsked()
    {
        _vulnCheck.SetupGet(c => c.IsConfigured).Returns(false);
        CatalogLists();

        await Handler().Handle(new RunVulnerabilityAssessmentCommand(KevCheckOnly: true), CancellationToken.None);

        _vulnCheck.Verify(c => c.GetRecentAsync(It.IsAny<DateTimeOffset>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AVulnCheckEntry_IsStoredBesideCisas_AndNeverMakesTheCveKnownExploited()
    {
        var created = new List<Vulnerability>();
        _repository.Setup(r => r.AddVulnerabilityAsync(It.IsAny<Vulnerability>(), It.IsAny<CancellationToken>()))
            .Callback<Vulnerability, CancellationToken>((v, _) => created.Add(v)).Returns(Task.CompletedTask);
        _vulnCheck.SetupGet(c => c.IsConfigured).Returns(true);
        _vulnCheck.Setup(c => c.GetRecentAsync(It.IsAny<DateTimeOffset>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { Listed("CVE-2026-9", canary: true) });
        CatalogLists();

        var result = await Handler().Handle(new RunVulnerabilityAssessmentCommand(KevCheckOnly: true), CancellationToken.None);

        var stored = created.Single(v => v.CveId == "CVE-2026-9");
        Assert.NotNull(stored.VulnCheckAddedUtc);
        Assert.Equal("Rejetto", stored.VulnCheckVendorProject);
        Assert.Equal("canary", stored.VulnCheckEvidence);
        Assert.False(stored.KnownExploited);
        Assert.True(result.Succeeded);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ThePassesThatReadVulnCheckAlongsideCisa_ReportACveTheyStampedFirst_SoItIsNotLostToTheQuarterHourlyPass(bool hourly)
    {
        _vulnCheck.SetupGet(c => c.IsConfigured).Returns(true);
        _vulnCheck.Setup(c => c.GetRecentAsync(It.IsAny<DateTimeOffset>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { Listed("CVE-2026-9", canary: false), Listed("CVE-2026-8", canary: false) });
        var known = Vulnerability.Create("CVE-2026-8");
        known.ApplyVulnCheckEntry(DateTimeOffset.UtcNow.AddHours(-1), "Rejetto", "hfs2", null, null, false);
        _repository
            .Setup(r => r.GetVulnerabilitiesByCveIdAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, Vulnerability>(StringComparer.OrdinalIgnoreCase) { ["CVE-2026-8"] = known });
        // The daily run reaches the package stage too, which the hourly pass never does.
        _repository.Setup(r => r.GetPackageAssessmentsDueAsync(It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<PackageAssessment>());
        CatalogLists();

        var result = await Handler().Handle(new RunVulnerabilityAssessmentCommand(KevCheckOnly: hourly), CancellationToken.None);

        // Only the CVE this server had no VulnCheck date for: the other was alerted on when it was first seen.
        Assert.Equal(new[] { "CVE-2026-9" }, result.NewVulnCheckCves);
    }

    [Fact]
    public async Task VulnCheckFailing_IsReported_AndDoesNotStopTheRun()
    {
        _vulnCheck.SetupGet(c => c.IsConfigured).Returns(true);
        _vulnCheck.Setup(c => c.GetRecentAsync(It.IsAny<DateTimeOffset>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Kintsugi.Application.Common.Exceptions.ExternalServiceException("VulnCheck answered 401 Unauthorized."));
        CatalogLists();

        var result = await Handler().Handle(new RunVulnerabilityAssessmentCommand(KevCheckOnly: true), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Contains("VulnCheck", result.Message);
        Assert.True(result.Attempted);
    }

    [Fact]
    public async Task ScoringStillRuns_WhenCisasListCannotBeFetched()
    {
        _kevCatalogClient
            .Setup(c => c.GetCatalogAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Kintsugi.Application.Common.Exceptions.ExternalServiceException("CISA is down"));

        await Handler().Handle(new RunVulnerabilityAssessmentCommand(KevCheckOnly: true), CancellationToken.None);

        _repository.Verify(
            r => r.GetKevCvesToScoreAsync(It.IsAny<DateTimeOffset>(), It.IsAny<DateTimeOffset>(), 10, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task TheQuarterHourlyPass_WithoutAToken_DoesNothingAtAll()
    {
        _vulnCheck.SetupGet(c => c.IsConfigured).Returns(false);

        var result = await Handler().Handle(new RunVulnerabilityAssessmentCommand(VulnCheckOnly: true), CancellationToken.None);

        Assert.False(result.Attempted);
        _kevCatalogClient.Verify(c => c.GetCatalogAsync(It.IsAny<CancellationToken>()), Times.Never);
        _repository.Verify(
            r => r.GetKevCvesToScoreAsync(It.IsAny<DateTimeOffset>(), It.IsAny<DateTimeOffset>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task TheQuarterHourlyPass_ReadsOnlyVulnCheck_AndNamesTheCvesItSawFirst()
    {
        _vulnCheck.SetupGet(c => c.IsConfigured).Returns(true);
        _vulnCheck.Setup(c => c.GetRecentAsync(It.IsAny<DateTimeOffset>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { Listed("CVE-2026-9", false) });

        var result = await Handler().Handle(new RunVulnerabilityAssessmentCommand(VulnCheckOnly: true), CancellationToken.None);

        Assert.Equal(new[] { "CVE-2026-9" }, result.NewVulnCheckCves);
        Assert.Contains(_added, v => v.CveId == "CVE-2026-9");
        _kevCatalogClient.Verify(c => c.GetCatalogAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ACveVulnCheckAlreadyListed_IsNotNamedAgain()
    {
        var known = Vulnerability.Create("CVE-2026-9");
        known.ApplyVulnCheckEntry(DateTimeOffset.UtcNow.AddHours(-1), "Rejetto", "hfs2", null, null, false);
        _repository
            .Setup(r => r.GetVulnerabilitiesByCveIdAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, Vulnerability>(StringComparer.OrdinalIgnoreCase) { ["CVE-2026-9"] = known });
        _vulnCheck.SetupGet(c => c.IsConfigured).Returns(true);
        _vulnCheck.Setup(c => c.GetRecentAsync(It.IsAny<DateTimeOffset>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { Listed("CVE-2026-9", false) });

        var result = await Handler().Handle(new RunVulnerabilityAssessmentCommand(VulnCheckOnly: true), CancellationToken.None);

        Assert.Empty(result.NewVulnCheckCves!);
    }

    [Fact]
    public async Task TheQuarterHourlyPass_AsksNvdAboutTheProductANewListingNames()
    {
        var chrome = Confirmed("google", "chrome");
        var slack = Confirmed("slack", "slack");
        _repository.Setup(r => r.GetMappingsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new[] { chrome.Mapping, slack.Mapping });
        _repository.Setup(r => r.GetAssessmentsForMappingAsync(chrome.Mapping.Id, It.IsAny<CancellationToken>())).ReturnsAsync(new[] { chrome.Assessment });
        _repository.Setup(r => r.GetAssessmentsForMappingAsync(slack.Mapping.Id, It.IsAny<CancellationToken>())).ReturnsAsync(new[] { slack.Assessment });
        _vulnCheck.SetupGet(c => c.IsConfigured).Returns(true);
        _vulnCheck.Setup(c => c.GetRecentAsync(It.IsAny<DateTimeOffset>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { new VulnCheckEntry("CVE-2026-9", "Google", "Chrome", null, DateTimeOffset.UtcNow, null, false) });

        await Handler().Handle(new RunVulnerabilityAssessmentCommand(VulnCheckOnly: true), CancellationToken.None);

        _nvdClient.Verify(c => c.GetCvesForCpeAsync(It.Is<string>(n => n.Contains(":chrome:")), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Once);
        _nvdClient.Verify(c => c.GetCvesForCpeAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Once);
    }
}
