using Moq;
using Kintsugi.Application.AiSettings;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.Vulnerabilities.Commands.RunVulnerabilityAssessment;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Tests.Application.Vulnerabilities;

/// <summary>
/// The suggestion stage confirms a mapping by itself only when the setting is on, NVD's dictionary
/// knows the pair, and the product name is exactly the name the fleet reports.
/// </summary>
public class AutoConfirmExactCpesTests
{
    [Theory]
    [InlineData(true, "Google Chrome", "google", "chrome", true, CpeMappingStatus.Confirmed)]
    [InlineData(false, "Google Chrome", "google", "chrome", true, CpeMappingStatus.Suggested)]
    // Not an exact name, so a person still decides.
    [InlineData(true, "Adobe Acrobat (64-bit)", "adobe", "acrobat_dc", true, CpeMappingStatus.Suggested)]
    // NVD's dictionary does not know the pair: discarded, never confirmed.
    [InlineData(true, "Google Chrome", "google", "chrome", false, CpeMappingStatus.Unmapped)]
    [InlineData(true, "Google Chrome", "google", "chrome", true, CpeMappingStatus.Suggested, true)]
    public async Task Only_an_exact_dictionary_checked_match_is_confirmed(
        bool autoConfirm, string name, string vendor, string product, bool inDictionary, CpeMappingStatus expected,
        bool reset = false)
    {
        var mapping = CpeMapping.Discover(CpeSubjectKind.Application, name, name);
        if (reset)
        {
            mapping.Confirm(vendor, product, CpeSuggestionSource.Manual);
            mapping.Reset();
        }

        var settings = new Mock<IVulnerabilitySettingsProvider>();
        settings.Setup(s => s.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VulnerabilitySettingsSnapshot(true, null, 24, 250, 4000, true, null, null, autoConfirm));

        var kev = new Mock<IKevCatalogClient>();
        kev.Setup(c => c.GetCatalogAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new KevCatalog(null, null, Array.Empty<KevEntry>()));

        var repository = new Mock<IVulnerabilityRepository>() { DefaultValue = DefaultValue.Empty };
        repository.Setup(r => r.GetMappingsByStatusAsync(CpeMappingStatus.Unmapped, It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { mapping });

        repository.Setup(r => r.GetKnownExploitedAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<Vulnerability>());
        repository.Setup(r => r.GetMappingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([mapping]);
        repository.Setup(r => r.GetInstalledApplicationSubjectsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<DiscoveredSubject>());
        repository.Setup(r => r.GetOperatingSystemFactsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<HostOperatingSystemFacts>());
        repository.Setup(r => r.GetInstalledVersionsBySubjectAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, IReadOnlyList<string>> { [mapping.SubjectKey] = ["2", "1", "1"] });
        var existing = CpeAssessment.Queue(mapping.Id, "1");
        repository.Setup(r => r.GetAssessmentsForMappingsAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([existing]);
        var queued = new List<CpeAssessment>();
        repository.Setup(r => r.AddAssessmentAsync(It.IsAny<CpeAssessment>(), It.IsAny<CancellationToken>()))
            .Callback<CpeAssessment, CancellationToken>((a, _) => queued.Add(a)).Returns(Task.CompletedTask);
        repository.Setup(r => r.GetKevCvesToScoreAsync(It.IsAny<DateTimeOffset>(), It.IsAny<DateTimeOffset>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<Vulnerability>());
        repository.Setup(r => r.GetAssessmentsDueAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => queued.ToArray());
        repository.Setup(r => r.GetNotAffectedCveIdsAsync(mapping.Id, "2", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HashSet<string>());

        var nvd = new Mock<INvdClient>() { DefaultValue = DefaultValue.Empty };
        nvd.Setup(n => n.CpeExistsAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(inDictionary);
        nvd.Setup(n => n.GetCvesForCpeAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var suggestions = new Mock<ICpeSuggestionClient>();
        suggestions.Setup(c => c.SuggestCpeAsync(It.IsAny<AiProviderSettings>(), name, "a", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CpeSuggestion(vendor, product, null));

        var resolver = new Mock<IAiProviderSettingsResolver>();
        resolver.Setup(r => r.ResolveAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiProviderSettings(AiProvider.Anthropic, "key", null, null));

        var handler = new RunVulnerabilityAssessmentCommandHandler(
            settings.Object,
            new Mock<IVulnerabilitySettingsRepository>().Object,
            repository.Object,
            kev.Object,
            new Mock<IVulnCheckKevClient>().Object,
            nvd.Object,
            new Mock<IOsvClient>() { DefaultValue = DefaultValue.Empty }.Object,
            new Mock<IInstalledPackageRepository>() { DefaultValue = DefaultValue.Empty }.Object,
            suggestions.Object,
            resolver.Object,
            new Mock<IUnitOfWork>().Object,
            new Mock<IVulnerabilityRunProgress>().Object);

        await handler.Handle(new RunVulnerabilityAssessmentCommand(), CancellationToken.None);

        Assert.Equal(expected, mapping.Status);
        // An auto-confirmed row must not look like a person confirmed it.
        if (expected == CpeMappingStatus.Confirmed)
        {
            Assert.Equal(CpeSuggestionSource.AiAutoConfirmed, mapping.SuggestionSource);
            Assert.Equal("2", Assert.Single(queued).Version);
            nvd.Verify(n => n.GetCvesForCpeAsync(mapping.ToCpeName("2"), null, It.IsAny<CancellationToken>()), Times.Once);
            repository.Verify(r => r.GetAssessmentsForMappingAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
        }
        else Assert.Empty(queued);
        Assert.Equal(reset, mapping.ReconfirmationPending);
    }
}
