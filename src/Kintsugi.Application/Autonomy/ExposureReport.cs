using System.Globalization;
using System.Text;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.Autonomy;

/// <summary>One CVE that is still open on at least one device.</summary>
/// <param name="ListedUtc">The day CISA added it to its list. Null when the CVE row has no date.</param>
/// <param name="DueUtc">CISA's own due date for it (differs per entry), null when unknown.</param>
/// <param name="FirstSeenUtc">The earliest day Kintsugi saw it open on any device.</param>
/// <param name="Owner">Who is accountable, from <c>CveTreatment</c>. Null when nobody has been named.</param>
/// <param name="TargetDate">The day it should be fixed by, null when none has been agreed.</param>
/// <param name="InterimControl">What protects devices until then, null when none was stated.</param>
public record ExposureReportRowDto(
    string CveId,
    double? CvssScore,
    string Severity,
    DateTimeOffset? ListedUtc,
    DateTimeOffset? DueUtc,
    int Devices,
    DateTimeOffset? FirstSeenUtc,
    string? Owner = null,
    DateOnly? TargetDate = null,
    string? InterimControl = null);

public record ExposureBandDto(string Label, int Count);

/// <summary>
/// "What is outstanding, how old is it, and when will it be zero", in one answer. Every date says whose it is, because
/// the two honest ages differ: CISA's listing date is when the world knew, Kintsugi's first-seen date is only when
/// this system started to record it, and so understates age for anything open before recording began.
/// </summary>
/// <param name="AgeBands">Device-and-CVE pairs by days since CISA listed the CVE.</param>
/// <param name="SeverityBands">CVEs by CVSS band (NVD's, or one computed from the vector).</param>
/// <param name="CvesWithoutOwner">CVEs open with nobody named as accountable.</param>
/// <param name="CvesPastTarget">CVEs open whose agreed target date has passed.</param>
/// <param name="ZeroByUtc">An estimate from the recent trend of devices open. Null when the trend is not falling or there is too little history.</param>
public record ExposureReportDto(
    DateTimeOffset AsOfUtc,
    int DevicesOpen,
    int DevicesPastTarget,
    int CvesOpen,
    int DeviceCvePairs,
    DateTimeOffset? OldestListedUtc,
    DateTimeOffset? NewestListedUtc,
    DateTimeOffset? OldestFirstSeenUtc,
    DateTimeOffset? NewestFirstSeenUtc,
    IReadOnlyList<ExposureBandDto> AgeBands,
    IReadOnlyList<ExposureBandDto> SeverityBands,
    int CvesWithoutOwner,
    int CvesPastTarget,
    DateTimeOffset? ZeroByUtc,
    string ZeroByNote,
    IReadOnlyList<ExposureReportRowDto> Rows);

/// <summary>
/// Builds <see cref="ExposureReportDto"/> from what the KEV backlog already reads, so this report and the Autonomy
/// chart cannot disagree about what is open. Pure, so the rules are tested without a database.
/// </summary>
/// <remarks>
/// Only exploited (CISA KEV) CVEs that Kintsugi's own matching finds open are here: an application with no confirmed CPE
/// mapping, a Windows build with no update revision and network devices are not looked at, so the numbers are a floor.
/// The report's caller says so beside them.
/// </remarks>
public static class ExposureReport
{
    /// <summary>The same 14 days as <see cref="KevBacklog.TargetDays"/>, counted here from CISA's listing date.</summary>
    public const int TargetDays = KevBacklog.TargetDays;

    /// <summary>History used for the zero-by estimate.</summary>
    public const int TrendDays = 30;

    private const int MinTrendPoints = 7;

    public static ExposureReportDto Build(
        DateTimeOffset now,
        IReadOnlyList<Host> hosts,
        IReadOnlyDictionary<Guid, HashSet<string>> openByHost,
        IReadOnlyDictionary<string, Vulnerability> cves,
        IReadOnlyDictionary<(Guid HostId, string Cve), DateTimeOffset> firstSeen,
        IReadOnlyList<(DateTimeOffset DayUtc, int DevicesOpen)> history,
        IReadOnlyDictionary<string, CveTreatment>? treatments = null)
    {
        var today = now.UtcDateTime.Date;
        var pairs = new List<(Guid HostId, string Cve, Vulnerability Row)>();
        foreach (var host in hosts)
        {
            if (!openByHost.TryGetValue(host.Id, out var open))
            {
                continue;
            }

            foreach (var cve in open)
            {
                // Only an exploited CVE belongs in a report of exploited CVEs; the exposure helper can also carry others.
                if (cves.TryGetValue(cve, out var row) && row.KnownExploited)
                {
                    pairs.Add((host.Id, cve.ToUpperInvariant(), row));
                }
            }
        }

        var devices = pairs.Select(p => p.HostId).Distinct().Count();
        var pastTarget = pairs
            .Where(p => p.Row.KevDateAddedUtc is { } listed && listed.UtcDateTime.Date.AddDays(TargetDays) < today)
            .Select(p => p.HostId).Distinct().Count();

        var rows = pairs
            .GroupBy(p => p.Cve)
            .Select(g =>
            {
                var row = g.First().Row;
                var seen = g.Select(p => firstSeen.TryGetValue((p.HostId, p.Cve), out var s) ? s : (DateTimeOffset?)null)
                    .Where(s => s is not null).Select(s => s!.Value).DefaultIfEmpty().Min();
                return new ExposureReportRowDto(
                    g.Key,
                    row.CvssBaseScore,
                    BandOf(row.CvssBaseScore),
                    row.KevDateAddedUtc,
                    row.KevDueDateUtc,
                    g.Select(p => p.HostId).Distinct().Count(),
                    seen == default ? null : seen,
                    treatments?.GetValueOrDefault(g.Key)?.Owner,
                    treatments?.GetValueOrDefault(g.Key)?.TargetDate,
                    treatments?.GetValueOrDefault(g.Key)?.InterimControl);
            })
            .OrderByDescending(r => r.Devices).ThenBy(r => r.ListedUtc ?? DateTimeOffset.MaxValue).ThenBy(r => r.CveId, StringComparer.Ordinal)
            .ToList();

        var listed = rows.Where(r => r.ListedUtc is not null).Select(r => r.ListedUtc!.Value).ToList();
        var seenDates = rows.Where(r => r.FirstSeenUtc is not null).Select(r => r.FirstSeenUtc!.Value).ToList();

        var (zeroBy, note) = ZeroBy(today, devices, history);

        return new ExposureReportDto(
            now,
            devices,
            pastTarget,
            rows.Count,
            pairs.Count,
            listed.Count == 0 ? null : listed.Min(),
            listed.Count == 0 ? null : listed.Max(),
            seenDates.Count == 0 ? null : seenDates.Min(),
            seenDates.Count == 0 ? null : seenDates.Max(),
            AgeBands(pairs.Select(p => p.Row.KevDateAddedUtc), today),
            SeverityBands(rows),
            rows.Count(r => r.Owner is null),
            rows.Count(r => r.TargetDate is { } t && t < DateOnly.FromDateTime(today)),
            zeroBy,
            note,
            rows);
    }

    /// <summary>NVD's bands. A CVE with no score is its own band: it is open, and an unscored one must not read as low.</summary>
    public static string BandOf(double? score) => score switch
    {
        null => "Unscored",
        >= 9.0 => "Critical",
        >= 7.0 => "High",
        >= 4.0 => "Medium",
        _ => "Low",
    };

    private static IReadOnlyList<ExposureBandDto> SeverityBands(IReadOnlyList<ExposureReportRowDto> rows) =>
        new[] { "Critical", "High", "Medium", "Low", "Unscored" }
            .Select(b => new ExposureBandDto(b, rows.Count(r => r.Severity == b)))
            .ToList();

    private static IReadOnlyList<ExposureBandDto> AgeBands(IEnumerable<DateTimeOffset?> listedDates, DateTime today)
    {
        int upTo14 = 0, upTo30 = 0, upTo60 = 0, upTo90 = 0, over90 = 0, unknown = 0;
        foreach (var listed in listedDates)
        {
            if (listed is not { } l)
            {
                unknown++;
                continue;
            }

            var age = (today - l.UtcDateTime.Date).Days;
            if (age <= 14) upTo14++;
            else if (age <= 30) upTo30++;
            else if (age <= 60) upTo60++;
            else if (age <= 90) upTo90++;
            else over90++;
        }

        return new[]
        {
            new ExposureBandDto("0-14 days", upTo14),
            new ExposureBandDto("15-30 days", upTo30),
            new ExposureBandDto("31-60 days", upTo60),
            new ExposureBandDto("61-90 days", upTo90),
            new ExposureBandDto("Over 90 days", over90),
            new ExposureBandDto("No listing date", unknown),
        };
    }

    /// <summary>
    /// A straight line through the last <see cref="TrendDays"/> days of "devices open", run forward to zero. It is an
    /// estimate and is named one: patching is not linear, and new CISA listings can raise the count again. Nothing is
    /// promised when the line is flat or rising, or when there are fewer than seven recorded days.
    /// </summary>
    public static (DateTimeOffset? ZeroBy, string Note) ZeroBy(
        DateTime today, int devicesOpenNow, IReadOnlyList<(DateTimeOffset DayUtc, int DevicesOpen)> history)
    {
        if (devicesOpenNow == 0)
        {
            return (new DateTimeOffset(today, TimeSpan.Zero), "Nothing is open now.");
        }

        var points = history
            .Where(h => h.DayUtc.UtcDateTime.Date >= today.AddDays(-TrendDays))
            .Select(h => (X: (h.DayUtc.UtcDateTime.Date - today).TotalDays, Y: (double)h.DevicesOpen))
            .Append((X: 0d, Y: (double)devicesOpenNow))
            .ToList();
        if (points.Count < MinTrendPoints)
        {
            return (null, $"Not enough history to estimate: {points.Count} recorded day(s), {MinTrendPoints} needed.");
        }

        var meanX = points.Average(p => p.X);
        var meanY = points.Average(p => p.Y);
        var variance = points.Sum(p => (p.X - meanX) * (p.X - meanX));
        if (variance == 0)
        {
            return (null, "Not enough history to estimate.");
        }

        var slope = points.Sum(p => (p.X - meanX) * (p.Y - meanY)) / variance;
        if (slope >= 0)
        {
            return (null, "The number of devices open is not falling, so no date is given.");
        }

        var daysLeft = devicesOpenNow / -slope;
        if (daysLeft > 365)
        {
            return (null, "At the recent pace this is more than a year away, so no date is given.");
        }

        var date = new DateTimeOffset(today.AddDays(Math.Ceiling(daysLeft)), TimeSpan.Zero);
        return (date, $"Estimate only: a straight line through the last {TrendDays} days of devices open. New CISA listings can move it.");
    }

    /// <summary>
    /// The rows as CSV. Owner and interim control are typed by an administrator, so a cell is quoted when it holds a comma,
    /// quote or line break, and one that starts with = + - @ (or a tab or return) gets a leading apostrophe, so a
    /// spreadsheet reads it as text and never as a formula.
    /// </summary>
    public static string ToCsv(ExposureReportDto report)
    {
        var sb = new StringBuilder();
        sb.Append("cve,cvss_score,severity,cisa_listed,cisa_due,devices_open,kintsugi_first_seen,owner,target_date,interim_control\n");
        foreach (var r in report.Rows)
        {
            sb.Append(r.CveId).Append(',')
              .Append(r.CvssScore?.ToString("0.0", CultureInfo.InvariantCulture)).Append(',')
              .Append(r.Severity).Append(',')
              .Append(Day(r.ListedUtc)).Append(',')
              .Append(Day(r.DueUtc)).Append(',')
              .Append(r.Devices.ToString(CultureInfo.InvariantCulture)).Append(',')
              .Append(Day(r.FirstSeenUtc)).Append(',')
              .Append(Cell(r.Owner)).Append(',')
              .Append(r.TargetDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).Append(',')
              .Append(Cell(r.InterimControl)).Append('\n');
        }

        return sb.ToString();
    }

    public static string Cell(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return "";
        }

        if (value[0] is '=' or '+' or '-' or '@' or '\t' or '\r')
        {
            value = "'" + value;
        }

        return value.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? "\"" + value.Replace("\"", "\"\"") + "\"" : value;
    }

    private static string Day(DateTimeOffset? value) => value?.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "";
}
