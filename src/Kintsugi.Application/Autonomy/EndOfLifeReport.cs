using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.Vulnerabilities;

namespace Kintsugi.Application.Autonomy;

/// <param name="Status"><c>EndOfLife</c>, <c>EndsSoon</c>, <c>Supported</c> or <c>Unknown</c>. Unknown is never shown as supported.</param>
/// <param name="EndOfLife">The day security fixes stop (or stopped); null when none is published or the release is unknown.</param>
/// <param name="Note">Why a row is unknown, or what to know about its date. Written here, never taken from a host.</param>
public record EndOfLifeRowDto(string OperatingSystem, int Devices, string Status, DateOnly? EndOfLife, string? Note);

/// <param name="SourceFetchedUtc">When the dates were last read from endoflife.date; null when none could be.</param>
public record EndOfLifeReportDto(
    DateTimeOffset AsOfUtc,
    DateTimeOffset? SourceFetchedUtc,
    int DevicesChecked,
    int DevicesEndOfLife,
    int DevicesEndingSoon,
    int DevicesUnknown,
    IReadOnlyList<EndOfLifeRowDto> Rows,
    string SourceNote);

/// <summary>
/// Which devices run an operating system its vendor no longer fixes, or soon will stop fixing. Operating systems only: this
/// says nothing about applications, firmware or network devices.
/// </summary>
/// <remarks>
/// A device is matched to an endoflife.date release by what its agent reports (<see cref="Resolve"/>). Where that cannot be
/// done, or the dates could not be read, the device is <c>Unknown</c> and is counted as such: a gap in the data must not read as a
/// clean bill of health. The dates are endoflife.date's copy of the vendors' own; see <see cref="IEndOfLifeCatalog"/>.
/// </remarks>
public static class EndOfLifeReport
{
    /// <summary>A release whose end falls within this many days is "ends soon".</summary>
    public const int EndsSoonDays = 90;

    public const string SourceNote =
        "End dates come from endoflife.date, which copies the vendors' published dates. Windows 10 Extended Security Updates cannot be seen from here, "
        + "so a Windows 10 device on that programme reads as end of life. Applications, firmware and network devices are not covered.";

    // os-release ID -> endoflife.date product. Only distributions whose release names are checked against the site; anything else is Unknown.
    private static readonly Dictionary<string, string> LinuxProducts = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ubuntu"] = "ubuntu",
        ["debian"] = "debian",
        ["rhel"] = "rhel",
        ["rocky"] = "rocky-linux",
        ["almalinux"] = "almalinux",
        ["fedora"] = "fedora",
        ["linuxmint"] = "linuxmint",
        ["amzn"] = "amazon-linux",
        ["opensuse-leap"] = "opensuse",
        ["sles"] = "sles",
    };

    private static readonly Regex WindowsServer = new(@"\bWindows\s+Server\s+(\d{4})\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex WindowsClient = new(@"\bWindows\s+(10|11)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex WindowsRelease = new(@"\b(\d{2}H[12])\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex HomeOrPro = new(@"\b(Home|Pro)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex EnterpriseOrEducation = new(@"\b(Enterprise|Education)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>What to look up for one device: the endoflife.date product and the release names to try in order, or why it
    /// cannot be looked up.</summary>
    public record Target(string? Product, IReadOnlyList<string> Candidates, string? Reason);

    public static Target Resolve(string? operatingSystem, string? operatingSystemId, string? operatingSystemVersionId)
    {
        var os = operatingSystem?.Trim();
        if (string.IsNullOrEmpty(os))
        {
            return Unresolved("No operating system reported yet.");
        }

        if (!string.IsNullOrWhiteSpace(operatingSystemId))
        {
            if (!LinuxProducts.TryGetValue(operatingSystemId.Trim(), out var linux))
            {
                return Unresolved($"No end-of-life data is held for the distribution '{operatingSystemId.Trim()}'.");
            }

            var v = operatingSystemVersionId?.Trim();
            return string.IsNullOrEmpty(v) ? Unresolved("The agent reported no version for this distribution.") : new Target(linux, VersionCandidates(v), null);
        }

        if (os.Contains("Windows", StringComparison.OrdinalIgnoreCase))
        {
            return ResolveWindows(os);
        }

        var subject = OperatingSystemSubject.Derive(os, null, operatingSystemVersionId);
        return subject is { SubjectKey: "macos", Version: not null }
            ? new Target("macos", VersionCandidates(subject.Version), null)
            : Unresolved("This operating system is not one end-of-life dates are held for.");
    }

    private static Target ResolveWindows(string os)
    {
        var server = WindowsServer.Match(os);
        if (server.Success)
        {
            return new Target("windows-server", [server.Groups[1].Value], null);
        }

        var client = WindowsClient.Match(os);
        var release = WindowsRelease.Match(os);
        if (!client.Success || !release.Success)
        {
            return Unresolved("The Windows version or release (such as 24H2) could not be read from what the agent reported.");
        }

        var stem = $"{client.Groups[1].Value}-{release.Groups[1].Value.ToLowerInvariant()}";
        var edition = HomeOrPro.IsMatch(os) ? "w" : EnterpriseOrEducation.IsMatch(os) ? "e" : null;

        // Windows 11 is dated per edition (Home and Pro, then Enterprise and Education); Windows 10 22H2 has one date for all.
        return new Target("windows", edition is null ? [stem] : [$"{stem}-{edition}", stem], null);
    }

    private static string[] VersionCandidates(string version)
    {
        var parts = version.Split('.');
        return parts.Length > 2 ? [version, $"{parts[0]}.{parts[1]}", parts[0]] : parts.Length == 2 ? [version, parts[0]] : [version];
    }

    private static Target Unresolved(string reason) => new(null, [], reason);

    /// <param name="Devices">One entry per device: what its agent reported.</param>
    public static EndOfLifeReportDto Build(DateTimeOffset now, IEnumerable<(string? OperatingSystem, string? OperatingSystemId, string? OperatingSystemVersionId)> devices, EndOfLifeData catalog)
    {
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        var groups = new Dictionary<string, (string Label, string Status, DateOnly? Date, string? Note, int Count)>();
        var checkedCount = 0;

        foreach (var (os, osId, osVersion) in devices)
        {
            checkedCount++;
            var target = Resolve(os, osId, osVersion);
            string label, status, key;
            DateOnly? date = null;
            string? note = null;

            if (target.Product is null)
            {
                label = string.IsNullOrWhiteSpace(os) ? "No operating system reported" : os.Trim();
                (status, note, key) = ("Unknown", target.Reason, "?" + label + "|" + target.Reason);
            }
            else if (!catalog.Products.TryGetValue(target.Product, out var product))
            {
                label = string.IsNullOrWhiteSpace(os) ? target.Product : os.Trim();
                (status, note, key) = ("Unknown", "The end-of-life dates could not be read from endoflife.date and none are held.", "?" + label + "|source");
            }
            else
            {
                var release = target.Candidates.Select(c => product.Releases.FirstOrDefault(r => r.Name == c)).FirstOrDefault(r => r is not null);
                if (release is null)
                {
                    label = string.IsNullOrWhiteSpace(os) ? target.Product : os.Trim();
                    (status, note, key) = ("Unknown", $"endoflife.date has no release matching '{target.Candidates[0]}'.", "?" + label + "|release");
                }
                else
                {
                    label = $"{product.Label}: {Friendly(release.Label)}";
                    date = release.EndOfLifeFrom;
                    status = release.IsEol || date <= today ? "EndOfLife" : date <= today.AddDays(EndsSoonDays) ? "EndsSoon" : "Supported";
                    note = date is null && status == "Supported" ? "No end date is published." : null;
                    key = target.Product + "|" + release.Name;
                }
            }

            groups[key] = groups.TryGetValue(key, out var g) ? (g.Label, g.Status, g.Date, g.Note, g.Count + 1) : (label, status, date, note, 1);
        }

        var rows = groups.Values
            .Select(g => new EndOfLifeRowDto(g.Label, g.Count, g.Status, g.Date, g.Note))
            .OrderBy(r => Rank(r.Status)).ThenByDescending(r => r.Devices).ThenBy(r => r.OperatingSystem, StringComparer.Ordinal)
            .ToList();

        int Sum(string status) => rows.Where(r => r.Status == status).Sum(r => r.Devices);
        return new EndOfLifeReportDto(now, catalog.FetchedUtc, checkedCount, Sum("EndOfLife"), Sum("EndsSoon"), Sum("Unknown"), rows, SourceNote);
    }

    private static int Rank(string status) => status switch { "EndOfLife" => 0, "EndsSoon" => 1, "Unknown" => 2, _ => 3 };

    /// <summary>endoflife.date marks Windows 11 releases (W) and (E): say who each is for.</summary>
    private static string Friendly(string label) =>
        label.EndsWith(" (W)", StringComparison.Ordinal) ? label[..^4] + " (Home and Pro)"
        : label.EndsWith(" (E)", StringComparison.Ordinal) ? label[..^4] + " (Enterprise and Education)"
        : label;

    public static string ToCsv(EndOfLifeReportDto report)
    {
        var sb = new StringBuilder("operating_system,devices,status,end_of_life,note\n");
        foreach (var r in report.Rows)
        {
            sb.Append(Cell(r.OperatingSystem)).Append(',')
              .Append(r.Devices.ToString(CultureInfo.InvariantCulture)).Append(',')
              .Append(r.Status).Append(',')
              .Append(r.EndOfLife?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).Append(',')
              .Append(Cell(r.Note)).Append('\n');
        }

        return sb.ToString();
    }

    /// <summary>A cell that may hold text an agent reported: quoted when it has a comma, quote or line break, and an apostrophe in
    /// front of one that starts with = + - @, a tab or a return, so a spreadsheet reads it as text and never as a formula.</summary>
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
}
