using Kintsugi.Application.Autonomy;
using Kintsugi.Domain.Entities;
using Kintsugi.Application.Common.Interfaces;

namespace Kintsugi.Tests.Application.Autonomy;

public class ExposureReportTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);

    private static KevDetection Detection(string serial, string cve, int hours) =>
        new(Guid.NewGuid(), serial, serial, Now, cve, Now.AddHours(-hours), null, null);

    private static KevReading Reading(params KevDetection[] findings)
    {
        var stamp = new KevExposureRefresh();
        stamp.Record(Now, Now, findings.Length, new KevCoverage
        {
            ManagedDevices = 3, AssessedDevices = 3, OperatingSystems = 3, AssessedOperatingSystems = 3,
            CatalogueUtc = Now.AddMinutes(-6), AdvisoryUtc = Now
        });
        return new(stamp, findings);
    }

    /// <summary>An exploited CVE that CISA listed this many days ago, with a score when given.</summary>
    private static Vulnerability Kev(string id, int listedDaysAgo, double? score = null)
    {
        var v = Vulnerability.Create(id);
        v.ApplyKevEntry(Now.AddDays(-listedDaysAgo), Now.AddDays(-listedDaysAgo + 21), false, null, null);
        if (score is not null)
        {
            v.ApplyNvdRecord(null, score, null, null, "3.1", null, null);
        }

        return v;
    }

    [Fact]
    public void Build_CountsDevicesAndCves_GivesListingMetadata_AndBandsByDetection()
    {
        var cves = new Dictionary<string, Vulnerability>
        {
            ["CVE-1"] = Kev("CVE-1", 100, 9.8),
            ["CVE-2"] = Kev("CVE-2", 5, 5.0),
            ["CVE-3"] = Kev("CVE-3", 20),
        };
        var r = ExposureReport.Build(Now, Reading(
            Detection("A", "CVE-1", 48), Detection("A", "CVE-2", 24),
            Detection("B", "CVE-1", 49), Detection("B", "CVE-3", 1)), cves, []);

        Assert.Equal(2, r.DevicesOpen);
        Assert.Equal(3, r.CvesOpen);
        Assert.Equal(4, r.DeviceCvePairs);
        Assert.Equal(Now.AddDays(-100), r.OldestListedUtc);
        Assert.Equal(Now.AddDays(-5), r.NewestListedUtc);
        Assert.Equal(1, r.DevicesPastTarget);
        Assert.Equal(1, r.AgeBands.Single(x => x.Label == "Under 24 hours").Count);
        Assert.Equal(2, r.AgeBands.Single(x => x.Label == "24–48 hours").Count);
        Assert.Equal(1, r.AgeBands.Single(x => x.Label == "Over 48 hours").Count);
        Assert.Equal(1, r.SeverityBands.Single(x => x.Label == "Critical").Count);
        Assert.Equal(1, r.SeverityBands.Single(x => x.Label == "Medium").Count);
        Assert.Equal(1, r.SeverityBands.Single(x => x.Label == "Unscored").Count);   // an unscored CVE is not "low"
        Assert.Equal("CVE-1", r.Rows[0].CveId);   // on the most devices first
    }

    [Fact]
    public void MissingCatalogueMetadataDoesNotChangeAnOpenDetection()
    {
        var r = ExposureReport.Build(Now, Reading(Detection("A", "CVE-1", 1)), new Dictionary<string, Vulnerability>(), []);
        Assert.Equal(1, r.DevicesOpen);
        Assert.Null(r.OldestListedUtc);
        Assert.Equal("Unscored", r.Rows.Single().Severity);
    }

    [Fact]
    public void Build_TakesTheEarliestFirstSeenAcrossDevices()
    {
        var r = ExposureReport.Build(Now, Reading(Detection("A", "CVE-1", 72), Detection("B", "CVE-1", 216)),
            new Dictionary<string, Vulnerability> { ["CVE-1"] = Kev("CVE-1", 40) }, []);

        Assert.Equal(Now.AddDays(-9), r.Rows.Single().FirstSeenUtc);
        Assert.Equal(Now.AddDays(-9), r.OldestFirstSeenUtc);
        Assert.Equal(Now.AddDays(-9), r.NewestFirstSeenUtc);
    }

    private static List<(DateTimeOffset, int)> Falling(int days, int start, int perDay) =>
        Enumerable.Range(1, days).Select(i => (new DateTimeOffset(Now.UtcDateTime.Date.AddDays(-(days - i + 1)), TimeSpan.Zero), start - perDay * (i - 1))).ToList();

    [Fact]
    public void ZeroBy_RunsAFallingLineToZero_AndSaysItIsAnEstimate()
    {
        // 10 days, 20 down to 11, today 10: one device a day, so about ten days left.
        var (date, note) = ExposureReport.ZeroBy(Now.UtcDateTime.Date, 10, Falling(10, 20, 1));

        Assert.Equal(new DateTimeOffset(2026, 12, 27, 0, 0, 0, TimeSpan.Zero), date);
        Assert.Contains("Estimate", note);
    }

    [Fact]
    public void ZeroBy_GivesNoDateWhenFlatRisingOrThin()
    {
        Assert.Null(ExposureReport.ZeroBy(Now.UtcDateTime.Date, 10, Falling(10, 10, 0)).ZeroBy);
        Assert.Null(ExposureReport.ZeroBy(Now.UtcDateTime.Date, 30, Falling(10, 10, -2)).ZeroBy);
        var thin = ExposureReport.ZeroBy(Now.UtcDateTime.Date, 10, Falling(3, 12, 1));
        Assert.Null(thin.ZeroBy);
        Assert.Contains("history", thin.Note);
    }

    [Fact]
    public void ZeroBy_IsTodayWhenNothingIsOpen()
    {
        Assert.Equal(new DateTimeOffset(Now.UtcDateTime.Date, TimeSpan.Zero), ExposureReport.ZeroBy(Now.UtcDateTime.Date, 0, []).ZeroBy);
    }

    [Fact]
    public void ToCsv_PreservesTheDetectionTime()
    {
        var r = ExposureReport.Build(Now, Reading(Detection("A", "CVE-1", 1)),
            new Dictionary<string, Vulnerability> { ["CVE-1"] = Kev("CVE-1", 10, 7.5) }, []);

        var lines = ExposureReport.ToCsv(r).TrimEnd('\n').Split('\n');

        Assert.Equal("cve,cvss_score,severity,cisa_listed,cisa_due,devices_open,kintsugi_first_seen,owner,target_date,interim_control", lines[0]);
        Assert.Equal("CVE-1,7.5,High,2026-12-07,2026-12-28,1,2026-12-17T11:00:00.0000000+00:00,,,", lines[1]);
    }

    [Fact]
    public void Build_CarriesTheOwnerTargetAndControl_AndCountsWhatIsMissingOrLate()
    {
        var cves = new Dictionary<string, Vulnerability> { ["CVE-2026-1001"] = Kev("CVE-2026-1001", 30), ["CVE-2026-1002"] = Kev("CVE-2026-1002", 30), ["CVE-2026-1003"] = Kev("CVE-2026-1003", 30) };
        var treatments = new Dictionary<string, CveTreatment>
        {
            ["CVE-2026-1001"] = CveTreatment.Record("CVE-2026-1001", "Platform team", new DateOnly(2026, 12, 10), "Blocked at the proxy", "sara", Now),   // late
            ["CVE-2026-1002"] = CveTreatment.Record("CVE-2026-1002", "Desktop team", new DateOnly(2026, 12, 31), null, "sara", Now),                      // on time
        };

        var r = ExposureReport.Build(Now, Reading(Detection("a", "CVE-2026-1001", 1), Detection("a", "CVE-2026-1002", 1), Detection("a", "CVE-2026-1003", 1)), cves, [], treatments);

        Assert.Equal(1, r.CvesWithoutOwner);   // CVE-2026-1003
        Assert.Equal(1, r.CvesPastTarget);     // CVE-2026-1001 only; a missing date is not late
        var one = r.Rows.Single(x => x.CveId == "CVE-2026-1001");
        Assert.Equal("Platform team", one.Owner);
        Assert.Equal(new DateOnly(2026, 12, 10), one.TargetDate);
        Assert.Equal("Blocked at the proxy", one.InterimControl);
        Assert.Null(r.Rows.Single(x => x.CveId == "CVE-2026-1003").Owner);
    }

    [Theory]
    [InlineData(null, "")]
    [InlineData("plain", "plain")]
    [InlineData("a, b", "\"a, b\"")]
    [InlineData("say \"hi\"", "\"say \"\"hi\"\"\"")]
    [InlineData("=HYPERLINK(\"x\")", "\"'=HYPERLINK(\"\"x\"\")\"")]
    [InlineData("-1+2", "'-1+2")]
    [InlineData("@SUM(A1)", "'@SUM(A1)")]
    [InlineData("two\nlines", "\"two\nlines\"")]
    public void Cell_QuotesWhatNeedsIt_AndNeutralisesAFormula(string? input, string expected) =>
        Assert.Equal(expected, ExposureReport.Cell(input));

    [Fact]
    public void ToCsv_WritesTheTreatmentColumns()
    {
        var treatments = new Dictionary<string, CveTreatment>
        {
            ["CVE-2026-1001"] = CveTreatment.Record("CVE-2026-1001", "Platform, EMEA", new DateOnly(2026, 12, 31), "=cmd", "sara", Now),
        };
        var r = ExposureReport.Build(Now, Reading(Detection("a", "CVE-2026-1001", 1)),
            new Dictionary<string, Vulnerability> { ["CVE-2026-1001"] = Kev("CVE-2026-1001", 10, 7.5) }, [], treatments);

        var line = ExposureReport.ToCsv(r).TrimEnd('\n').Split('\n')[1];

        Assert.EndsWith(",\"Platform, EMEA\",2026-12-31,'=cmd", line);
    }
}
