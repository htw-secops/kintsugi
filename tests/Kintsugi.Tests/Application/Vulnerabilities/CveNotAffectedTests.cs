using Microsoft.EntityFrameworkCore;
using Moq;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.Vulnerabilities.Commands.MarkCveNotAffected;
using Kintsugi.Application.Vulnerabilities.Commands.RemoveCveNotAffected;
using Kintsugi.Application.Vulnerabilities.Commands.RunVulnerabilityAssessment;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;
using Kintsugi.Domain.Exceptions;
using Kintsugi.Infrastructure.Persistence;
using Kintsugi.Infrastructure.Persistence.Repositories;

namespace Kintsugi.Tests.Application.Vulnerabilities;

/// <summary>
/// An administrator saying a CVE does not affect a product, whatever NVD answers. The case that prompted it: NVD's API
/// matched CVE-2011-0609 (Flash Player, 2011) against every Acrobat version, so the fleet's one known-exploited finding
/// could never be patched away.
/// </summary>
public class CveNotAffectedTests
{
    private const string Flash = "CVE-2011-0609";
    private const string Real = "CVE-2024-1111";

    private static ApplicationDbContext CreateContext() =>
        new(new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static Vulnerability Exploited(string cveId)
    {
        var vulnerability = Vulnerability.Create(cveId);
        vulnerability.ApplyKevEntry(DateTimeOffset.UtcNow, null, false, null, null);
        return vulnerability;
    }

    [Fact]
    public void A_decision_needs_a_cve_id_and_a_reason_and_stores_the_id_upper_case()
    {
        var mappingId = Guid.NewGuid();

        var decision = CveNotAffected.Record(mappingId, " cve-2011-0609 ", " Flash bug; Acrobat 11 and later have no Flash ", "admin@example.com");

        Assert.Equal(Flash, decision.CveId);
        Assert.Equal("Flash bug; Acrobat 11 and later have no Flash", decision.Reason);
        Assert.Throws<DomainException>(() => CveNotAffected.Record(mappingId, "2011-0609", "why", "admin"));
        Assert.Throws<DomainException>(() => CveNotAffected.Record(mappingId, Flash, "  ", "admin"));
        Assert.Throws<DomainException>(() => CveNotAffected.Record(Guid.Empty, Flash, "why", "admin"));
    }

    /// <summary>Two installed versions both matched to the false CVE, one also to a real one.</summary>
    private static async Task<(CpeMapping Mapping, CpeAssessment Newest, CpeAssessment Older)> SeedAcrobatAsync(ApplicationDbContext context)
    {
        var flash = Exploited(Flash);
        var real = Vulnerability.Create(Real);
        context.Vulnerabilities.AddRange(flash, real);

        var mapping = CpeMapping.Discover(CpeSubjectKind.Application, "adobe acrobat (64-bit)", "Adobe Acrobat (64-bit)");
        mapping.Confirm("adobe", "acrobat", CpeSuggestionSource.Manual);
        context.CpeMappings.Add(mapping);
        var newest = CpeAssessment.Queue(mapping.Id, "26.003.22210");
        var older = CpeAssessment.Queue(mapping.Id, "26.003.22182");
        newest.RecordAssessment(1, 1);
        older.RecordAssessment(2, 1);
        context.CpeAssessments.AddRange(newest, older);
        var one = new Host("one", "S01");
        var two = new Host("two", "S02");
        context.AddRange(one, two, new InstalledApplication(one.Id, mapping.DisplayName, newest.Version),
            new InstalledApplication(two.Id, mapping.DisplayName, older.Version));
        var settings = VulnerabilitySettings.Create(true, null, null, null, null);
        settings.RecordKevRefresh("sample");
        var stamp = new KevExposureRefresh();
        var now = DateTimeOffset.UtcNow;
        stamp.Record(now, now, 2, new KevCoverage { CatalogueUtc = now });
        context.AddRange(settings, stamp);
        foreach (var (host, assessment) in new[] { (one, newest), (two, older) })
        {
            var row = HostKevExposure.Create(host.Id, Flash, now);
            row.Seen(now, mapping.DisplayName, assessment.Version, products:
                [new(mapping.DisplayName, assessment.Version, "nvd-kev", mapping.SubjectKey, mapping.Id, false, null, null)]);
            context.Add(row);
        }
        context.VulnerabilityMatches.AddRange(
            VulnerabilityMatch.Create(newest.Id, flash.Id),
            VulnerabilityMatch.Create(older.Id, flash.Id),
            VulnerabilityMatch.Create(older.Id, real.Id));
        await context.SaveChangesAsync();
        return (mapping, newest, older);
    }

    [Fact]
    public async Task AnInstalledVersionWithOnlyAHistoricalCpeMatchIsNotExcluded()
    {
        await using var context = CreateContext();
        var (mapping, newest, older) = await SeedAcrobatAsync(context);
        var prior = await context.HostKevExposures.SingleAsync(e => e.InstalledVersion == older.Version);
        prior.Seen(prior.LastSeenUtc.AddHours(-1), mapping.DisplayName, older.Version);
        await context.SaveChangesAsync();
        var handler = new MarkCveNotAffectedCommandHandler(new VulnerabilityRepository(context), context);
        await handler.Handle(new(mapping.Id, Flash, "Review", "admin"), CancellationToken.None);
        var decision = await context.CveNotAffected.SingleAsync();
        Assert.True(decision.AppliesTo(mapping, newest.Version));
        Assert.False(decision.AppliesTo(mapping, older.Version));
        Assert.Equal(1, older.KnownExploitedCount);
    }

    [Fact]
    public async Task Marking_removes_the_cve_from_every_version_at_once_and_leaves_the_rest()
    {
        await using var context = CreateContext();
        var (mapping, newest, older) = await SeedAcrobatAsync(context);
        var handler = new MarkCveNotAffectedCommandHandler(new VulnerabilityRepository(context), context);

        await handler.Handle(new MarkCveNotAffectedCommand(mapping.Id, "cve-2011-0609", "Flash Player bug", "admin@example.com"), CancellationToken.None);

        var remaining = await context.VulnerabilityMatches.ToListAsync();
        Assert.Single(remaining);
        Assert.Equal((0, 0), (newest.MatchCount, newest.KnownExploitedCount));
        Assert.Equal((1, 0), (older.MatchCount, older.KnownExploitedCount));
        var decision = Assert.Single(await context.CveNotAffected.ToListAsync());
        Assert.Equal((Flash, "admin@example.com"), (decision.CveId, decision.DecidedBy));
        var repository = new VulnerabilityRepository(context);
        var row = Assert.Single(await repository.GetNotAffectedListAsync(CancellationToken.None));
        Assert.False(row.NeedsReview);
        Assert.Equal(new[] { older.Version, newest.Version }, row.Versions);
        Assert.True(decision.AppliesTo(mapping, newest.Version));
        Assert.False(decision.AppliesTo(mapping, "9.4.2"));
        Assert.Empty(await repository.GetNotAffectedCveIdsAsync(mapping.Id, "9.4.2", CancellationToken.None));
        mapping.Confirm("another", "product", CpeSuggestionSource.Manual);
        await context.SaveChangesAsync();
        Assert.False(decision.AppliesTo(mapping, newest.Version));
        Assert.True(Assert.Single(await repository.GetNotAffectedListAsync(CancellationToken.None)).NeedsReview);
        Assert.Empty(await repository.GetNotAffectedCveIdsAsync(mapping.Id, newest.Version, CancellationToken.None));

        await Assert.ThrowsAsync<ConflictException>(() =>
            handler.Handle(new MarkCveNotAffectedCommand(mapping.Id, Flash, "again", "someone else"), CancellationToken.None));
    }

    /// <summary>A double click, or two administrators at once: both pass the "already exists" check and the unique index
    /// refuses the second save. That is the same 409, not a 500; any other failed save still fails as itself.</summary>
    [Fact]
    public async Task Two_marks_at_once_answer_409_not_500()
    {
        var mapping = CpeMapping.Discover(CpeSubjectKind.Application, "adobe acrobat (64-bit)", "Adobe Acrobat (64-bit)");
        var repository = new Mock<IVulnerabilityRepository> { DefaultValue = DefaultValue.Empty };
        repository.Setup(r => r.GetMappingAsync(mapping.Id, It.IsAny<CancellationToken>())).ReturnsAsync(mapping);
        repository.SetupSequence(r => r.IsNotAffectedAsync(mapping.Id, Flash, It.IsAny<CancellationToken>()))
            .ReturnsAsync(false)    // the check: the other administrator's decision is not saved yet
            .ReturnsAsync(true)     // after the refused save: it is now
            .ReturnsAsync(false)
            .ReturnsAsync(false);
        var unitOfWork = new Mock<IUnitOfWork>();
        unitOfWork.Setup(u => u.SaveChangesAsync(It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("unique index"));
        var handler = new MarkCveNotAffectedCommandHandler(repository.Object, unitOfWork.Object);
        var command = new MarkCveNotAffectedCommand(mapping.Id, Flash, "Flash Player bug", "admin");

        await Assert.ThrowsAsync<ConflictException>(() => handler.Handle(command, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => handler.Handle(command, CancellationToken.None));
        unitOfWork.Verify(u => u.DiscardChanges(), Times.Exactly(2));
    }

    [Fact]
    public async Task Marking_an_unknown_product_is_not_found()
    {
        await using var context = CreateContext();
        var handler = new MarkCveNotAffectedCommandHandler(new VulnerabilityRepository(context), context);

        await Assert.ThrowsAsync<NotFoundException>(() =>
            handler.Handle(new MarkCveNotAffectedCommand(Guid.NewGuid(), Flash, "why", "admin"), CancellationToken.None));
    }

    /// <summary>The removed matches come back only from NVD, so undoing puts every version at the head of the queue.</summary>
    [Fact]
    public async Task Undoing_puts_every_version_back_in_the_queue()
    {
        await using var context = CreateContext();
        var (mapping, newest, older) = await SeedAcrobatAsync(context);
        var repository = new VulnerabilityRepository(context);
        await new MarkCveNotAffectedCommandHandler(repository, context)
            .Handle(new MarkCveNotAffectedCommand(mapping.Id, Flash, "Flash Player bug", "admin"), CancellationToken.None);
        var decision = await context.CveNotAffected.SingleAsync();

        await new RemoveCveNotAffectedCommandHandler(repository, context).Handle(new RemoveCveNotAffectedCommand(decision.Id), CancellationToken.None);

        Assert.Empty(await context.CveNotAffected.ToListAsync());
        Assert.Null(newest.LastAssessedUtc);
        Assert.Null(older.LastAssessedUtc);
    }

    /// <summary>The next run asks NVD again and gets the false match back; it must not be stored.</summary>
    [Fact]
    public async Task The_assessment_run_drops_a_cve_marked_not_affected_from_nvds_answer()
    {
        var repository = new Mock<IVulnerabilityRepository> { DefaultValue = DefaultValue.Empty };
        var nvd = new Mock<INvdClient> { DefaultValue = DefaultValue.Empty };
        var settings = new Mock<IVulnerabilitySettingsProvider>();
        var kev = new Mock<IKevCatalogClient>();
        settings.Setup(s => s.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VulnerabilitySettingsSnapshot(true, null, 24, 250, 4000, false, null, null));
        kev.Setup(c => c.GetCatalogAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new KevCatalog(null, null, Array.Empty<KevEntry>()));

        var mapping = CpeMapping.Discover(CpeSubjectKind.Application, "adobe acrobat (64-bit)", "Adobe Acrobat (64-bit)");
        mapping.Confirm("adobe", "acrobat", CpeSuggestionSource.Manual);
        var assessment = CpeAssessment.Queue(mapping.Id, "26.003.22210");
        // The other stages answered with nothing, so this run is only the NVD stage.
        repository.Setup(r => r.GetKevCvesToScoreAsync(It.IsAny<DateTimeOffset>(), It.IsAny<DateTimeOffset>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<Vulnerability>());
        repository.Setup(r => r.GetKnownExploitedAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<Vulnerability>());
        repository.Setup(r => r.GetInstalledApplicationSubjectsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<DiscoveredSubject>());
        repository.Setup(r => r.GetOperatingSystemFactsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<HostOperatingSystemFacts>());
        repository.Setup(r => r.GetInstalledVersionsBySubjectAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, IReadOnlyList<string>> { ["adobe acrobat (64-bit)"] = new[] { "26.003.22210" } });
        repository.Setup(r => r.GetQueuedPackageTriplesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<PackageTriple>());
        repository.Setup(r => r.GetPackageAssessmentsDueAsync(It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<PackageAssessment>());
        repository.Setup(r => r.GetOsvAdvisoriesAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, OsvAdvisory>(StringComparer.OrdinalIgnoreCase));
        repository.Setup(r => r.GetMappingsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new[] { mapping });
        repository.Setup(r => r.GetAssessmentsDueAsync(It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(new[] { assessment });
        // Decided while NVD was being asked, as an administrator can during an hour-long run: the run must still drop it.
        var decided = false;
        repository.Setup(r => r.GetNotAffectedCveIdsAsync(mapping.Id, assessment.Version, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => decided ? new HashSet<string> { Flash } : new HashSet<string>());
        repository.Setup(r => r.GetVulnerabilitiesByCveIdAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, Vulnerability>(StringComparer.OrdinalIgnoreCase));
        var added = new List<Vulnerability>();
        repository.Setup(r => r.AddVulnerabilityAsync(It.IsAny<Vulnerability>(), It.IsAny<CancellationToken>()))
            .Callback<Vulnerability, CancellationToken>((v, _) => added.Add(v)).Returns(Task.CompletedTask);
        IReadOnlyCollection<Guid>? stored = null;
        repository.Setup(r => r.ReplaceMatchesAsync(assessment.Id, It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>(),
                It.IsAny<DateTimeOffset?>(), It.IsAny<IReadOnlyDictionary<Guid, string?>?>()))
            .Callback<Guid, IReadOnlyCollection<Guid>, CancellationToken, DateTimeOffset?, IReadOnlyDictionary<Guid, string?>?>(
                (_, ids, _, _, _) => stored = ids).Returns(Task.CompletedTask);
        nvd.Setup(n => n.GetCvesForCpeAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Callback(() => decided = true)
            .ReturnsAsync(new[]
            {
                new NvdCveRecord(Flash, null, 9.3, null, null, null, null, null),
                new NvdCveRecord(Real, null, 7.8, null, null, null, null, null),
            });

        var packages = new Mock<IInstalledPackageRepository> { DefaultValue = DefaultValue.Empty };
        packages.Setup(p => p.GetDistinctPackageTriplesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<PackageTriple>());

        var handler = new RunVulnerabilityAssessmentCommandHandler(
            settings.Object, new Mock<IVulnerabilitySettingsRepository>().Object, repository.Object, kev.Object, new Mock<IVulnCheckKevClient>().Object, nvd.Object,
            new Mock<IOsvClient> { DefaultValue = DefaultValue.Empty }.Object,
            packages.Object,
            new Mock<ICpeSuggestionClient> { DefaultValue = DefaultValue.Empty }.Object,
            TestAiResolver.Over(new Mock<IAiAgentSettingsRepository> { DefaultValue = DefaultValue.Empty }.Object),
            new Mock<IUnitOfWork>().Object, new Mock<IVulnerabilityRunProgress>().Object);

        await handler.Handle(new RunVulnerabilityAssessmentCommand(), CancellationToken.None);

        Assert.Equal(new[] { added.Single(v => v.CveId == Real).Id }, stored);
        Assert.Equal(1, assessment.MatchCount);
    }
}
