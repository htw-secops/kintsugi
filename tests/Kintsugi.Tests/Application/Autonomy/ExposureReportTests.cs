using Kintsugi.Application.Autonomy;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Tests.Application.Autonomy;

public class ExposureReportTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);

    private static Host Pc(string name)
    {
        var host = new Host(name, "S-" + name, "Windows 11 Pro");
        host.RecordHeartbeat(HostStatus.Online);
        return host;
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

    private static readonly IReadOnlyDictionary<(Guid, string), DateTimeOffset> NoSeen = new Dictionary<(Guid, string), DateTimeOffset>();

    [Fact]
    public void Build_CountsDevicesAndCves_GivesOldestAndNewestListing_AndBandsThem()
    {
        var a = Pc("a");
        var b = Pc("b");
        var cves = new Dictionary<string, Vulnerability>
        {
            ["CVE-1"] = Kev("CVE-1", 100, 9.8),
            ["CVE-2"] = Kev("CVE-2", 5, 5.0),
            ["CVE-3"] = Kev("CVE-3", 20),
        };
        var open = new Dictionary<Guid, HashSet<string>>
        {
            [a.Id] = ["CVE-1", "CVE-2"],
            [b.Id] = ["CVE-1", "CVE-3"],
        };

        var r = ExposureReport.Build(Now, [a, b], open, cves, NoSeen, []);

        Assert.Equal(2, r.DevicesOpen);
        Assert.Equal(3, r.CvesOpen);
        Assert.Equal(4, r.DeviceCvePairs);
        Assert.Equal(Now.AddDays(-100), r.OldestListedUtc);
        Assert.Equal(Now.AddDays(-5), r.NewestListedUtc);
        Assert.Equal(2, r.DevicesPastTarget);   // both carry a CVE listed more than 14 days ago
        Assert.Equal(1, r.AgeBands.Single(x => x.Label == "0-14 days").Count);
        Assert.Equal(1, r.AgeBands.Single(x => x.Label == "15-30 days").Count);
        Assert.Equal(2, r.AgeBands.Single(x => x.Label == "Over 90 days").Count);
        Assert.Equal(1, r.SeverityBands.Single(x => x.Label == "Critical").Count);
        Assert.Equal(1, r.SeverityBands.Single(x => x.Label == "Medium").Count);
        Assert.Equal(1, r.SeverityBands.Single(x => x.Label == "Unscored").Count);   // an unscored CVE is not "low"
        Assert.Equal("CVE-1", r.Rows[0].CveId);   // on the most devices first
    }

    [Fact]
    public void Build_LeavesOutACveThatIsNotExploited_AndOneWithNoRow()
    {
        var a = Pc("a");
        var plain = Vulnerability.Create("CVE-PLAIN");   // never flagged exploited
        var open = new Dictionary<Guid, HashSet<string>> { [a.Id] = ["CVE-PLAIN", "CVE-MISSING"] };

        var r = ExposureReport.Build(Now, [a], open, new Dictionary<string, Vulnerability> { ["CVE-PLAIN"] = plain }, NoSeen, []);

        Assert.Equal(0, r.DevicesOpen);
        Assert.Empty(r.Rows);
        Assert.Null(r.OldestListedUtc);
    }

    [Fact]
    public void Build_TakesTheEarliestFirstSeenAcrossDevices()
    {
        var a = Pc("a");
        var b = Pc("b");
        var open = new Dictionary<Guid, HashSet<string>> { [a.Id] = ["CVE-1"], [b.Id] = ["CVE-1"] };
        var seen = new Dictionary<(Guid, string), DateTimeOffset>
        {
            [(a.Id, "CVE-1")] = Now.AddDays(-3),
            [(b.Id, "CVE-1")] = Now.AddDays(-9),
        };

        var r = ExposureReport.Build(Now, [a, b], open, new Dictionary<string, Vulnerability> { ["CVE-1"] = Kev("CVE-1", 40) }, seen, []);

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
    public void ToCsv_WritesAHeaderAndOneLinePerCve_WithEmptyCellsForWhatIsUnknown()
    {
        var a = Pc("a");
        var r = ExposureReport.Build(
            Now, [a], new Dictionary<Guid, HashSet<string>> { [a.Id] = ["CVE-1"] },
            new Dictionary<string, Vulnerability> { ["CVE-1"] = Kev("CVE-1", 10, 7.5) }, NoSeen, []);

        var lines = ExposureReport.ToCsv(r).TrimEnd('\n').Split('\n');

        Assert.Equal("cve,cvss_score,severity,cisa_listed,cisa_due,devices_open,kintsugi_first_seen,owner,target_date,interim_control", lines[0]);
        Assert.Equal("CVE-1,7.5,High,2026-12-07,2026-12-28,1,,,,", lines[1]);
    }

    [Fact]
    public void Build_CarriesTheOwnerTargetAndControl_AndCountsWhatIsMissingOrLate()
    {
        var a = Pc("a");
        var cves = new Dictionary<string, Vulnerability> { ["CVE-2026-1001"] = Kev("CVE-2026-1001", 30), ["CVE-2026-1002"] = Kev("CVE-2026-1002", 30), ["CVE-2026-1003"] = Kev("CVE-2026-1003", 30) };
        var open = new Dictionary<Guid, HashSet<string>> { [a.Id] = ["CVE-2026-1001", "CVE-2026-1002", "CVE-2026-1003"] };
        var treatments = new Dictionary<string, CveTreatment>
        {
            ["CVE-2026-1001"] = CveTreatment.Record("CVE-2026-1001", "Platform team", new DateOnly(2026, 12, 10), "Blocked at the proxy", "sara", Now),   // late
            ["CVE-2026-1002"] = CveTreatment.Record("CVE-2026-1002", "Desktop team", new DateOnly(2026, 12, 31), null, "sara", Now),                      // on time
        };

        var r = ExposureReport.Build(Now, [a], open, cves, NoSeen, [], treatments);

        Assert.Equal(1, r.CvesWithoutOwner);   // CVE-3
        Assert.Equal(1, r.CvesPastTarget);     // CVE-1 only; a missing date is not late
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
        var a = Pc("a");
        var treatments = new Dictionary<string, CveTreatment>
        {
            ["CVE-2026-1001"] = CveTreatment.Record("CVE-2026-1001", "Platform, EMEA", new DateOnly(2026, 12, 31), "=cmd", "sara", Now),
        };
        var r = ExposureReport.Build(
            Now, [a], new Dictionary<Guid, HashSet<string>> { [a.Id] = ["CVE-2026-1001"] },
            new Dictionary<string, Vulnerability> { ["CVE-2026-1001"] = Kev("CVE-2026-1001", 10, 7.5) }, NoSeen, [], treatments);

        var line = ExposureReport.ToCsv(r).TrimEnd('\n').Split('\n')[1];

        Assert.EndsWith(",\"Platform, EMEA\",2026-12-31,'=cmd", line);
    }
}
