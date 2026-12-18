using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.Horizon.Queries.GetVendorCveAlerts;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;
using Moq;

namespace Kintsugi.Tests.Application.Horizon;

public class GetVendorCveAlertsQueryHandlerTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 9, 0, 0, TimeSpan.Zero);

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private readonly Mock<IVulnerabilityRepository> _vulnerabilities = new() { DefaultValue = DefaultValue.Empty };
    private readonly List<KevAlertRow> _rows = new();
    private readonly List<FleetCveSource> _fleet = new();

    public GetVendorCveAlertsQueryHandlerTests()
    {
        _vulnerabilities
            .Setup(r => r.GetKevAlertsAsync(It.IsAny<DateTimeOffset>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _rows);
        _vulnerabilities
            .Setup(r => r.GetFleetCveSourcesAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _fleet);
    }

    private Task<VendorCveAlertsResponse> Run(DateTimeOffset? since = null, bool expired = false)
    {
        var exposures = new Mock<IKevExposureRepository>();
        var when = expired ? Now.AddHours(-1) : Now;
        var matches = _fleet.Where(m => _rows.Any(r => r.IsCisa && r.CveId.Equals(m.CveId, StringComparison.OrdinalIgnoreCase)))
            .Select(m => new KevDetection(Guid.NewGuid(), "S1", "host", when, m.CveId, when, "Product", "1",
                Products: [new("Product", "1", m.Source == "package" ? "osv" : "nvd-kev",
                    null, null, m.Source == "operating_system", null, null)])).ToList();
        var stamp = new KevExposureRefresh();
        stamp.Record(when, when, matches.Count, new KevCoverage { ManagedDevices = 1, AssessedDevices = 1,
            AdvisoryUtc = when, CatalogueUtc = when });
        exposures.Setup(r => r.ReadAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new KevReading(stamp, matches));
        return new GetVendorCveAlertsQueryHandler(_vulnerabilities.Object, new FixedTime(Now), exposures.Object)
            .Handle(new GetVendorCveAlertsQuery(since), CancellationToken.None);
    }

    [Fact]
    public async Task ExpiredCisaReadingCannotFallBackToOldMatchesEvenIfListingDateIsMissing()
    {
        _rows.Add(Row("CVE-2026-1111") with { CisaAddedUtc = null, CisaListed = true, VulnCheckAddedUtc = Now });
        _fleet.Add(new("CVE-2026-1111", "package"));
        var response = await Run(expired: true);
        Assert.True(response.Partial);
        var alert = Assert.Single(response.Alerts);
        Assert.False(alert.AffectsFleet);
        Assert.Contains("cisa", alert.Sources);
        _vulnerabilities.Verify(r => r.GetFleetCveSourcesAsync(It.IsAny<IReadOnlyCollection<string>>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    private static KevAlertRow Row(string cve, string? vendor = "Microsoft", double? score = null) =>
        new(cve, vendor, "IIS", "IIS Remote Code Execution", Now.AddDays(-1), null, null, Now.AddDays(20), false, "Short.", "Patch it.",
            score, score is null ? null : "CRITICAL", Now.AddHours(-3));

    [Fact]
    public async Task ACveWithNothingOnTheFleet_IsStillAnAlert_ButDoesNotAffectIt()
    {
        _rows.Add(Row("CVE-2026-1"));

        var alert = Assert.Single((await Run()).Alerts);

        Assert.Equal("Microsoft", alert.Vendor);
        Assert.Equal("microsoft", alert.VendorKey);
        Assert.False(alert.AffectsFleet);
        Assert.Empty(alert.FleetSources);
        Assert.Null(alert.CvssScore);
    }

    [Fact]
    public async Task AFindingOnTheFleet_NamesWhereItWasFound()
    {
        _rows.AddRange(new[] { Row("CVE-2026-1", score: 9.8), Row("CVE-2026-3") });
        _fleet.Add(new FleetCveSource("cve-2026-1", "application"));

        var alerts = (await Run()).Alerts.ToDictionary(a => a.Cve);

        Assert.Equal(new[] { "application" }, alerts["CVE-2026-1"].FleetSources);
        Assert.Equal(9.8, alerts["CVE-2026-1"].CvssScore);
        Assert.False(alerts["CVE-2026-3"].AffectsFleet);
    }

    [Fact]
    public async Task TheFleetRaisesAnAlertToCritical_AndRansomwareOrAHighScoreRaisesAnotherToHigh_AndTheRestIsNormal()
    {
        _rows.Add(Row("CVE-2026-1"));
        _rows.Add(Row("CVE-2026-2") with { KnownRansomwareUse = true });
        _rows.Add(Row("CVE-2026-3", score: 9.8));
        _rows.Add(Row("CVE-2026-4", score: 5.0));
        _rows.Add(Row("CVE-2026-5"));
        _fleet.Add(new FleetCveSource("CVE-2026-1", "application"));

        var alerts = (await Run()).Alerts.ToDictionary(a => a.Cve);

        Assert.Equal("critical", alerts["CVE-2026-1"].Priority);
        Assert.Contains("application", alerts["CVE-2026-1"].PriorityReason);
        Assert.Equal("high", alerts["CVE-2026-2"].Priority);
        Assert.Equal("high", alerts["CVE-2026-3"].Priority);
        Assert.Contains("9.8", alerts["CVE-2026-3"].PriorityReason);
        Assert.Equal("normal", alerts["CVE-2026-4"].Priority);
        Assert.Equal("normal", alerts["CVE-2026-5"].Priority);
    }

    [Fact]
    public async Task TheExprtRating_IsAlwaysNull_NowThatCrowdStrikeIsNotRead()
    {
        _rows.Add(Row("CVE-2026-1"));

        Assert.Null(Assert.Single((await Run()).Alerts).ExprtRating);
    }

    [Fact]
    public async Task WithoutADate_ItAsksForTheLastTwoWeeks_AndWithOneItAsksForThatDate()
    {
        var response = await Run();
        Assert.Equal(Now.AddDays(-GetVendorCveAlertsQuery.DefaultDays), response.Since);

        var asked = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        Assert.Equal(asked, (await Run(asked)).Since);
        _vulnerabilities.Verify(r => r.GetKevAlertsAsync(asked, GetVendorCveAlertsQuery.MaxAlerts, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ACveOnlyVulnCheckLists_SaysSo_AndAFleetMatchStillMakesItCritical()
    {
        var vulnCheckOnly = Row("CVE-2026-1") with
        {
            CisaAddedUtc = null, VulnCheckAddedUtc = Now.AddDays(-2), VulnCheckEvidence = "canary", DueDateUtc = null,
        };
        _rows.AddRange(new[] { vulnCheckOnly, vulnCheckOnly with { CveId = "CVE-2026-2", VulnCheckEvidence = "reported" } });
        _fleet.Add(new FleetCveSource("CVE-2026-2", "application"));

        var alerts = (await Run()).Alerts.ToDictionary(a => a.Cve);

        Assert.Equal(new[] { "vulncheck" }, alerts["CVE-2026-1"].Sources);
        Assert.Null(alerts["CVE-2026-1"].CisaDateAdded);
        Assert.Equal(Now.AddDays(-2), alerts["CVE-2026-1"].DateAdded);
        Assert.Equal("canary", alerts["CVE-2026-1"].VulnCheckEvidence);
        Assert.Equal("normal", alerts["CVE-2026-1"].Priority);
        Assert.Contains("honeypots", alerts["CVE-2026-1"].PriorityReason);
        Assert.Equal("critical", alerts["CVE-2026-2"].Priority);
        Assert.Contains("reported", alerts["CVE-2026-2"].PriorityReason);
    }

    [Fact]
    public async Task ACveBothListAndTheEarlierDateIsTheOneShown()
    {
        _rows.Add(Row("CVE-2026-1") with { CisaAddedUtc = Now.AddDays(-1), VulnCheckAddedUtc = Now.AddDays(-19) });

        var alert = Assert.Single((await Run()).Alerts);

        Assert.Equal(new[] { "cisa", "vulncheck" }, alert.Sources);
        Assert.Equal(Now.AddDays(-19), alert.DateAdded);
        Assert.Equal(Now.AddDays(-1), alert.CisaDateAdded);
        Assert.Contains("CISA's and VulnCheck's", alert.PriorityReason);
    }

    [Theory]
    [InlineData("Microsoft Corp.", "microsoftcorp")]
    [InlineData("  ", null)]
    [InlineData(null, null)]
    [InlineData("F5", "f5")]
    public void TheVendorKey_KeepsLettersAndDigitsOnly(string? vendor, string? key) =>
        Assert.Equal(key, GetVendorCveAlertsQueryHandler.VendorKey(vendor));
}
