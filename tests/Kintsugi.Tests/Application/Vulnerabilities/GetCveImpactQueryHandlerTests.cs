using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.Vulnerabilities;
using Kintsugi.Application.Vulnerabilities.Queries.GetCveImpact;
using Kintsugi.Application.Vulnerabilities.Queries.GetVulnerabilityOverview;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;
using MediatR;
using Moq;

namespace Kintsugi.Tests.Application.Vulnerabilities;

public class GetCveImpactQueryHandlerTests
{
    private const string Cve = "CVE-2026-142748";
    private static readonly DateTimeOffset Later = DateTimeOffset.UtcNow.AddHours(1);

    private readonly Mock<IVulnerabilityRepository> _vulnerabilities = new() { DefaultValue = DefaultValue.Empty };
    private readonly Mock<ISender> _sender = new();
    private readonly Dictionary<string, Vulnerability> _rows = new();
    private readonly List<CpeMapping> _mappings = new();
    private readonly Dictionary<Guid, AssessmentSummary> _summaries = new();
    private VulnerabilityFindingDto? _finding;
    private bool _partial;
    private readonly Mock<IUpgradePathRepository> _paths = new();
    private readonly List<InstallationPatchStatus> _installs = new();

    public GetCveImpactQueryHandlerTests()
    {
        _vulnerabilities.Setup(r => r.GetVulnerabilitiesByCveIdAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _rows);
        _vulnerabilities.Setup(r => r.GetMappingsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => _mappings);
        _vulnerabilities.Setup(r => r.GetAssessmentSummariesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => _summaries);
        _paths.Setup(r => r.GetInstallationPatchStatusesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => _installs);
        _sender.Setup(s => s.Send(It.IsAny<GetVulnerabilityOverviewQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new VulnerabilityOverviewDto(
                new VulnerabilitySummaryDto(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, null, null, null),
                _finding is null ? Array.Empty<VulnerabilityFindingDto>() : new[] { _finding },
                0, 1, _finding is null ? 0 : 1, Array.Empty<CveNotAffectedDto>(),
                new KevCoverage { ManagedDevices = 1, AssessedDevices = _partial ? 0 : 1,
                    CatalogueUtc = DateTimeOffset.UtcNow, AdvisoryUtc = DateTimeOffset.UtcNow }, true));
    }

    private Task<CveImpactDto> Run(string id = Cve) =>
        new GetCveImpactQueryHandler(_vulnerabilities.Object, _paths.Object, _sender.Object)
            .Handle(new GetCveImpactQuery(id), CancellationToken.None);

    private void Listed(double? score, string vendor = "Microsoft", string product = "IIS")
    {
        var v = Vulnerability.Create(Cve);
        v.ApplyKevEntry(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(14), false, "Short.", "Patch it.", vendor, product, "Name");
        if (score is not null)
        {
            v.ApplyNvdRecord("Description.", score, "CVSS:3.1/AV:N", "CRITICAL", "3.1", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        }

        _rows[Cve] = v;
    }

    private void Track(string vendor, string product, string? error = null, DateTimeOffset? assessed = null)
    {
        var mapping = CpeMapping.Discover(CpeSubjectKind.Application, product.ToLowerInvariant(), product);
        mapping.Confirm(vendor, product, CpeSuggestionSource.Manual);
        _mappings.Add(mapping);
        _summaries[mapping.Id] = new AssessmentSummary(0, 0, assessed ?? Later, error, assessed ?? Later);
    }

    private static VulnerabilityFindingDto Found(int hosts) =>
        new(Cve, null, 9.8, "CRITICAL", null, "3.1", false, null, true, null, null, false, null, null, hosts,
            new[] { new AffectedSubjectDto(Guid.NewGuid(), VulnerabilitySubjectKind.Application, "Acme Web", "1.2", hosts, "acme web") },
            new[] { "Windows" });

    [Fact]
    public async Task ARealMatch_IsAConfirmedYes_WithTheProductAndHostsToFix()
    {
        Listed(9.8);
        _finding = Found(3);

        var result = await Run();

        Assert.True(result.Impacted);
        Assert.Equal(CveImpactBasis.Confirmed, result.Basis);
        Assert.Contains("3 host", result.Headline);
        var fix = Assert.Single(result.Fixes);
        Assert.Equal(("Acme Web", "1.2", 3), (fix.Name, fix.Version, fix.HostCount));
        Assert.Equal("Patch it.", result.RequiredAction);
        Assert.DoesNotContain(result.Evidence, e => e.Source == "Product");
    }

    [Theory]
    [InlineData(new[] { false, false }, ImpactUpdateState.None)]
    [InlineData(new[] { false, true }, ImpactUpdateState.Available)]
    public async Task EachFix_SaysWhetherANewerVersionIsKnown(bool[] updateAvailable, string expected)
    {
        Listed(9.8);
        _finding = Found(2);
        _installs.AddRange(updateAvailable.Select(u => new InstallationPatchStatus(Guid.NewGuid(), "Acme Web", "1.2", u)));

        var result = await Run();

        Assert.Equal(expected, Assert.Single(result.Fixes).UpdateState);
    }

    [Fact]
    public async Task AFix_IsUnknownWhenAnInstallWasNeverResearched_OrNothingMatchesByName()
    {
        Listed(9.8);
        _finding = Found(2);
        _installs.Add(new InstallationPatchStatus(Guid.NewGuid(), "Acme Web", "1.2", false));
        _installs.Add(new InstallationPatchStatus(Guid.NewGuid(), "Acme Web", "1.2", null));
        Assert.Equal(ImpactUpdateState.Unknown, Assert.Single((await Run()).Fixes).UpdateState);

        _installs.Clear();
        _installs.Add(new InstallationPatchStatus(Guid.NewGuid(), "Another App", "1.2", false));
        Assert.Equal(ImpactUpdateState.Unknown, Assert.Single((await Run()).Fixes).UpdateState);
    }

    [Fact]
    public async Task AProductKintsugiDoesNotTrack_IsAssumedImpacted_AndSaysWhy()
    {
        Listed(9.8);

        var result = await Run();

        Assert.True(result.Impacted);
        Assert.Equal(CveImpactBasis.Assumed, result.Basis);
        Assert.Contains(result.Reasons, r => r.Contains("cannot verify every installed version of Microsoft IIS"));
        Assert.Contains(result.Evidence, e => e.Source == "Product" && e.Result == ImpactEvidenceResult.NotVisible);
    }

    [Fact]
    public async Task ACveNvdHasNotScored_IsAssumedImpacted_EvenForATrackedProduct()
    {
        Listed(null, "Acme", "Widget");
        Track("acme", "widget");

        var result = await Run();

        Assert.True(result.Impacted);
        Assert.Contains(result.Reasons, r => r.Contains("NVD has not scored"));
    }

    [Fact]
    public async Task ACveKintsugiHasNeverSeen_IsAssumedImpacted()
    {
        var result = await Run();

        Assert.True(result.Impacted);
        Assert.Equal(CveImpactBasis.Assumed, result.Basis);
        Assert.Contains(result.Reasons, r => r.Contains("has not seen this CVE"));
    }

    [Fact]
    public async Task AFailedOrOlderAssessment_IsAssumedImpacted()
    {
        Listed(9.8, "Acme", "Widget");
        Track("acme", "widget", error: "NVD refused");
        Assert.True((await Run()).Impacted);

        _mappings.Clear();
        _summaries.Clear();
        Track("acme", "widget", assessed: DateTimeOffset.UtcNow.AddDays(-3));
        Assert.True((await Run()).Impacted);
    }

    [Fact]
    public async Task PrefixPartialCoverageOrZeroInstallationsCannotCertifyAResult()
    {
        Listed(9.8, "Acme", "Widget");
        Track("acme", "widget_pro");
        Assert.Equal(CveImpactBasis.Assumed, (await Run()).Basis);
        Track("acme", "widget");
        _partial = true;
        _finding = Found(0);
        Assert.Equal(CveImpactBasis.Assumed, (await Run()).Basis);
        _partial = false;
        _summaries[_mappings.Last().Id] = new AssessmentSummary(1, 1, Later, null, null);
        Assert.Equal(CveImpactBasis.Assumed, (await Run()).Basis);
    }

    [Fact]
    public async Task EveryConditionMet_AndNoMatch_IsTheOnlyWayToANo()
    {
        Listed(9.8, "Acme", "Widget");
        Track("acme", "widget");

        var result = await Run();

        Assert.False(result.Impacted);
        Assert.Equal(CveImpactBasis.Checked, result.Basis);
        Assert.Empty(result.Reasons);
        Assert.StartsWith("Not impacted", result.Headline);
    }

    [Fact]
    public async Task AShortProductNameMatchesExactly_SoIisNeverMatchesALongerWord()
    {
        Listed(9.8);
        Track("microsoft", "iisexpress_tools");

        Assert.True((await Run()).Impacted);
    }

    [Fact]
    public async Task ACveOnlyVulnCheckLists_UsesItsVendorAndProduct_SoItCanBeANo()
    {
        var v = Vulnerability.Create(Cve);
        v.ApplyVulnCheckEntry(DateTimeOffset.UtcNow, "Acme", "Widget", "Name", "Short.", false);
        v.ApplyNvdRecord("Description.", 9.8, "CVSS:3.1/AV:N", "CRITICAL", "3.1", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        _rows[Cve] = v;
        Track("acme", "widget");

        var result = await Run();

        Assert.False(result.Impacted);
        Assert.Equal(CveImpactBasis.Checked, result.Basis);
        Assert.Equal("Acme", result.Facts.Vendor);
    }

    [Fact]
    public async Task ANotAnIdInput_IsRejected()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => Run("not-a-cve"));
    }
}

public class GetCveImpactListQueryHandlerTests
{
    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;
    private readonly Mock<IVulnerabilityRepository> _vulnerabilities = new() { DefaultValue = DefaultValue.Empty };

    public GetCveImpactListQueryHandlerTests()
    {
        _vulnerabilities.Setup(r => r.GetFleetCveSourcesAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<FleetCveSource>());
        _vulnerabilities.Setup(r => r.GetMappingsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<CpeMapping>());
        _vulnerabilities.Setup(r => r.GetAssessmentSummariesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new Dictionary<Guid, AssessmentSummary>());
    }

    private static KevAlertRow Row(string cve, double? score, string vendor = "Acme", string product = "Widget", int daysAgo = 1) =>
        new(cve, vendor, product, "Name", Now.AddDays(-daysAgo), null, null, Now.AddDays(10), false, "Short.", "Patch.", score, null, Now.AddDays(-daysAgo));

    private Task<CveImpactListDto> Run(params KevAlertRow[] rows)
    {
        _vulnerabilities.Setup(r => r.GetKevAlertsAsync(It.IsAny<DateTimeOffset>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(rows);
        var exposures = new Mock<IKevExposureRepository>();
        var stamp = new KevExposureRefresh();
        var findings = rows.Where(r => r.CveId == "CVE-2026-3").Select(r => new KevDetection(Guid.NewGuid(),
            "S1", "host", Now, r.CveId, Now, "package", "1", Products:
                [new KevProductEvidence("package", "1", "osv", null, null, false, null, null)])).ToList();
        stamp.Record(Now, Now, findings.Count, new KevCoverage { CatalogueUtc = Now,
            AdvisoryUtc = Now, ManagedDevices = 1, AssessedDevices = 1 });
        exposures.Setup(r => r.ReadAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new KevReading(stamp, findings));
        return new GetCveImpactListQueryHandler(_vulnerabilities.Object, new FixedTime(Now), exposures.Object)
            .Handle(new GetCveImpactListQuery(), CancellationToken.None);
    }

    [Fact]
    public async Task OrdersConfirmedThenAssumedThenChecked_AndAgreesWithTheSingleRule()
    {
        var mapping = CpeMapping.Discover(CpeSubjectKind.Application, "widget", "Widget");
        mapping.Confirm("acme", "widget", CpeSuggestionSource.Manual);
        _vulnerabilities.Setup(r => r.GetMappingsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new[] { mapping });
        _vulnerabilities.Setup(r => r.GetAssessmentSummariesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<Guid, AssessmentSummary> { [mapping.Id] = new(0, 0, Now, null, Now) });
        _vulnerabilities.Setup(r => r.GetFleetCveSourcesAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { new FleetCveSource("CVE-2026-3", "package") });

        var result = await Run(
            Row("CVE-2026-1", 9.8),                     // tracked, scored, no match: a proved no
            Row("CVE-2026-2", 9.8, "Other", "Thing"),   // not tracked: assumed yes
            Row("CVE-2026-3", 9.8, "Other", "Thing"));  // a real match: confirmed

        Assert.Equal(new[] { "CVE-2026-3", "CVE-2026-2", "CVE-2026-1" }, result.Items.Select(i => i.CveId));
        Assert.Equal(new[] { CveImpactBasis.Confirmed, CveImpactBasis.Assumed, CveImpactBasis.Checked }, result.Items.Select(i => i.Basis));
        Assert.Equal(new[] { true, true, false }, result.Items.Select(i => i.Impacted));
        Assert.Contains("package", result.Items[0].FoundOn);
    }

    [Fact]
    public async Task ACveOnlyVulnCheckLists_ThatIsOnTheFleet_IsConfirmed_NotANo()
    {
        var mapping = CpeMapping.Discover(CpeSubjectKind.Application, "widget", "Widget");
        mapping.Confirm("acme", "widget", CpeSuggestionSource.Manual);
        _vulnerabilities.Setup(r => r.GetMappingsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new[] { mapping });
        _vulnerabilities.Setup(r => r.GetAssessmentSummariesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<Guid, AssessmentSummary> { [mapping.Id] = new(0, 0, Now, null, Now) });
        _vulnerabilities.Setup(r => r.GetFleetCveSourcesAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { new FleetCveSource("CVE-2026-9", "application") });

        // CISA has not listed it: only VulnCheck has.
        var row = Row("CVE-2026-9", 9.8) with { CisaAddedUtc = null, VulnCheckAddedUtc = Now.AddDays(-1) };
        var result = await Run(row);

        var item = Assert.Single(result.Items);
        Assert.Equal(CveImpactBasis.Confirmed, item.Basis);
        Assert.True(item.Impacted);
        Assert.Equal(new[] { "VulnCheck" }, item.ListedBy);
    }

    [Fact]
    public async Task ARowNamesEachListThatHasIt()
    {
        var both = await Run(Row("CVE-2026-1", 9.8) with { CisaAddedUtc = Now.AddDays(-1), VulnCheckAddedUtc = Now.AddDays(-2) });
        var cisaOnly = await Run(Row("CVE-2026-2", 9.8) with { CisaAddedUtc = Now.AddDays(-1), VulnCheckAddedUtc = null });

        Assert.Equal(new[] { "CISA", "VulnCheck" }, Assert.Single(both.Items).ListedBy);
        Assert.Equal(new[] { "CISA" }, Assert.Single(cisaOnly.Items).ListedBy);
    }

    [Fact]
    public async Task AnUnscoredCve_IsNeverANo()
    {
        var result = await Run(Row("CVE-2026-1", null));

        Assert.True(Assert.Single(result.Items).Impacted);
    }
}
