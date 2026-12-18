using System.Collections.Frozen;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Kintsugi.Infrastructure.Vulnerabilities;

/// <summary>Evidence of included fixes only. A missing fix cannot prove that a component
/// such as Outlook or Project is installed or that a particular build is vulnerable.</summary>
public sealed class OfficeKevEvidence
{
    private readonly FrozenDictionary<string, FrozenSet<string>> _fixed;
    internal OfficeKevEvidence(Dictionary<string, FrozenSet<string>> fixes) => _fixed = fixes.ToFrozenDictionary();

    private static readonly Regex Subscription = new(
        @"\Amicrosoft 365 apps for (?:business|enterprise)(?: - [a-z]{2,3}-(?:[a-z]{2}|[0-9]{3}))?\z",
        RegexOptions.CultureInvariant);

    public IReadOnlySet<string> FixedIn(string subject, string version) =>
        Subscription.IsMatch(subject) && _fixed.TryGetValue(version, out var fixes)
            ? fixes : FrozenSet<string>.Empty;
}

/// <summary>Microsoft's security notes name the CVEs and builds. The release service
/// identifies production builds and their channels. Never send an inventory or CVE list.</summary>
public sealed class OfficeKevClient(HttpClient http, TimeProvider time)
{
    private const string Releases = "https://config.office.com/releases/v1.0/OfficeReleases";
    private const string Notes = "https://learn.microsoft.com/en-us/officeupdates/microsoft365-apps-security-updates";
    private static readonly string[] Channels = ["Current", "MonthlyEnterprise", "SemiAnnual"];
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web)
        { AllowDuplicateProperties = false, PropertyNameCaseInsensitive = false };
    private static readonly Regex Build = new(@"\A16\.0\.[1-9][0-9]{4}\.[1-9][0-9]{4}\z");
    private static readonly Regex SecurityBuild = new(
        @"(?:\A| )(Current Channel|Monthly Enterprise Channel|Semi-Annual Enterprise Channel(?: \(receives Monthly Enterprise Channel builds\))?): Version [0-9]{4} \(Build ([1-9][0-9]{4}\.[1-9][0-9]{4})\)");
    private static readonly Regex Advisory = new(
        @"\A- \[(CVE-[0-9]{4}-[0-9]{4,12})\]\(https://(?:portal\.)?msrc\.microsoft\.com/(?:en-us/)?security-guidance/advisory/\1\)\z");

    private sealed record Channel(string ChannelId, string LatestVersion, Release[] OfficeVersions);
    private sealed record Release(string LegacyVersion, string BuildVersion, DateTimeOffset AvailabilityDate);
    private sealed record Fix(DateOnly Published, Dictionary<string, HashSet<Version>> Builds);

    public async Task<OfficeKevEvidence> ReadAsync(CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        var releaseText = await DownloadAsync(Releases, "application/json", deadline.Token);
        var notes = await DownloadAsync(Notes + "?accept=text/markdown", "text/markdown", deadline.Token);
        return Parse(releaseText, notes, time.GetUtcNow());
    }

    private async Task<string> DownloadAsync(string url, string mediaType, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.ParseAdd(mediaType);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentRange != null ||
            !string.Equals(response.Content.Headers.ContentType?.MediaType, mediaType, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Incomplete Office release response.");
        await response.Content.LoadIntoBufferAsync(1024 * 1024, token);
        return await response.Content.ReadAsStringAsync(token);
    }

    private static OfficeKevEvidence Parse(string releases, string notes, DateTimeOffset now)
    {
        var channels = JsonSerializer.Deserialize<Channel[]>(releases, Wire)
            ?? throw new InvalidDataException("Missing Office release list.");
        var seen = new HashSet<string>();
        var byVersion = new Dictionary<string, List<(string Name, DateOnly Date, bool Latest)>>();
        foreach (var channel in channels)
        {
            if (channel == null || string.IsNullOrWhiteSpace(channel.ChannelId) || !seen.Add(channel.ChannelId) ||
                channel.OfficeVersions is not { Length: > 0 })
                throw new InvalidDataException("Invalid Office channel.");
            var versions = new HashSet<string>();
            foreach (var row in channel.OfficeVersions)
            {
                if (row?.LegacyVersion == null || !Build.IsMatch(row.LegacyVersion) ||
                    row.LegacyVersion != "16.0." + row.BuildVersion || !versions.Add(row.LegacyVersion) ||
                    row.AvailabilityDate == default || row.AvailabilityDate > now)
                    throw new InvalidDataException("Invalid Office release.");
                if (!byVersion.TryGetValue(row.LegacyVersion, out var list))
                    byVersion.Add(row.LegacyVersion, list = []);
                list.Add((channel.ChannelId, DateOnly.FromDateTime(row.AvailabilityDate.UtcDateTime),
                    row.LegacyVersion == channel.LatestVersion));
            }
            if (!versions.Contains(channel.LatestVersion)) throw new InvalidDataException("Missing latest Office release.");
        }
        if (!Channels.All(seen.Contains)) throw new InvalidDataException("Missing production channel.");
        var fixes = ReadFixes(notes, DateOnly.FromDateTime(now.UtcDateTime));
        var securityReleases = fixes.Values.Distinct().SelectMany(f => f.Builds.SelectMany(channel =>
            channel.Value.Select(version => (channel.Key, Version: version, f.Published))))
            .ToLookup(x => (x.Key, x.Version), x => x.Published);
        var result = new Dictionary<string, FrozenSet<string>>();
        foreach (var (version, available) in byVersion)
        {
            // Reject preview, perpetual and unknown channels, even for a shared version.
            if (available.Any(a => !Channels.Contains(a.Name))) continue;
            var installed = Version.Parse(version);
            // Security updates are cumulative within each channel. Accept an exact fix,
            // or a later documented security release / current release beyond every
            // branch listed for that same channel. Never compare across channels.
            var included = fixes.Where(f => available.All(a =>
                f.Value.Builds.TryGetValue(a.Name, out var builds) &&
                (builds.Contains(installed) || (a.Date > f.Value.Published && builds.All(b => installed > b) &&
                    (a.Latest || securityReleases[(a.Name, installed)].Any(d => d > f.Value.Published))))))
                .Select(f => f.Key).ToFrozenSet();
            if (included.Count > 0) result.Add(version, included);
        }
        return new OfficeKevEvidence(result);
    }

    private static Dictionary<string, Fix> ReadFixes(string notes, DateOnly today)
    {
        notes = notes.ReplaceLineEndings("\n");
        if (!notes.Contains("canonicalUrl: " + Notes + "\n", StringComparison.Ordinal) ||
            !notes.Contains("Microsoft 365 Apps for enterprise, Microsoft 365 Apps for business", StringComparison.Ordinal))
            throw new InvalidDataException("Unexpected Office security notes.");
        var fixes = new Dictionary<string, Fix>();
        var seen = new HashSet<string>();
        DateOnly? previous = null;
        var sections = notes.Split("\n## ");
        foreach (var section in sections.Skip(1))
        {
            var lines = section.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (lines.Length < 2 || !DateOnly.TryParseExact(lines[0], "MMMM d, yyyy",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) || date > today || date >= previous)
                throw new InvalidDataException("Invalid Office security release date.");
            if (previous == null && today.DayNumber - date.DayNumber > 60)
                throw new InvalidDataException("Outdated Office security notes.");
            previous = date;
            if (lines.Length == 2 && lines[1] == "There are no security updates for any channel this month.") continue;
            if (lines.Length < 3) throw new InvalidDataException("Missing Office release details.");
            var builds = new Dictionary<string, HashSet<Version>>();
            foreach (Match match in SecurityBuild.Matches(lines[1]))
            {
                var name = match.Groups[1].Value switch
                {
                    "Current Channel" => "Current",
                    "Monthly Enterprise Channel" => "MonthlyEnterprise",
                    _ => "SemiAnnual"
                };
                if (!builds.TryGetValue(name, out var versions)) builds.Add(name, versions = []);
                versions.Add(Version.Parse("16.0." + match.Groups[2].Value));
            }
            foreach (var line in lines.Skip(2).Where(l => l.Contains("CVE-", StringComparison.Ordinal)))
            {
                const string correction = " (Fix was updated for this CVE)";
                var corrected = line.EndsWith(correction, StringComparison.Ordinal);
                var match = Advisory.Match(corrected ? line[..^correction.Length] : line);
                if (!match.Success) throw new InvalidDataException("Invalid Office advisory reference.");
                var id = match.Groups[1].Value;
                if (!seen.Add(id) || corrected) fixes.Remove(id); // An earlier release may have been superseded.
                else if (Channels.All(builds.ContainsKey)) fixes.Add(id, new(date, builds));
            }
        }
        // Successfully parsed advisories can leave no usable fixes after corrections,
        // duplicates or missing channel evidence. Publish that empty set to withdraw
        // superseded proof. Throwing would keep the previous release in the cache.
        if (seen.Count == 0) throw new InvalidDataException("Missing Office security advisories.");
        return fixes;
    }
}
