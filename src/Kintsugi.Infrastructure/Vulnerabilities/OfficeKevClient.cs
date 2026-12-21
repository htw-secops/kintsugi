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
        @"\Amicrosoft 365 apps for (business|enterprise)( - [a-z]{2,3}-(?:[a-z]{2}|[0-9]{3}))?\z",
        RegexOptions.CultureInvariant);

    // The Click-to-Run registration names the subscription and locale independently
    // of DisplayName. Never accept a language pack, neighbouring SKU or prefix.
    internal static bool MatchesRegistration(string subject, string? installer)
    {
        if (installer == null || Subscription.Match(subject) is not { Success: true } title ||
            !title.Groups[2].Success) return false;
        var sku = title.Groups[1].Value == "business" ? "O365BusinessRetail" : "O365ProPlusRetail";
        return string.Equals(installer, sku + title.Groups[2].Value, StringComparison.OrdinalIgnoreCase);
    }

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
        @"(?:\A| )(Current Channel|Monthly Enterprise Channel|Semi-Annual Enterprise Channel(?: \(receives Monthly Enterprise Channel builds\))?): Version ([0-9]{4}) \(Build ([1-9][0-9]{4}\.[1-9][0-9]{4})\)");
    private static readonly Regex Advisory = new(
        @"\A- \[(CVE-[0-9]{4}-[0-9]{4,12})\]\(https://(?:portal\.)?msrc\.microsoft\.com/(?:en-us/)?security-guidance/advisory/\1\)\z");

    private sealed record Channel(string ChannelId, string LatestVersion, Release[] OfficeVersions);
    private sealed record Release(string LegacyVersion, string BuildVersion, DateTimeOffset AvailabilityDate,
        string? ReleaseVersion);
    private sealed record Listing(string Name, DateOnly Date, bool Latest, string? Label);
    private sealed record Fix(DateOnly Published, Dictionary<string, Dictionary<Version, string>> Builds);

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
        var byVersion = new Dictionary<string, List<Listing>>();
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
                list.Add(new(channel.ChannelId, DateOnly.FromDateTime(row.AvailabilityDate.UtcDateTime),
                    row.LegacyVersion == channel.LatestVersion, row.ReleaseVersion));
            }
            if (!versions.Contains(channel.LatestVersion)) throw new InvalidDataException("Missing latest Office release.");
        }
        if (!Channels.All(seen.Contains)) throw new InvalidDataException("Missing production channel.");
        var fixes = ReadFixes(notes, DateOnly.FromDateTime(now.UtcDateTime), out var ambiguous, out var listed);
        // Only surviving fixes can establish a security release. Every section can
        // contradict one, including sections whose last advisory was withdrawn.
        var securityReleases = fixes.Values.Distinct().SelectMany(f => f.Builds.SelectMany(channel =>
            channel.Value.Select(b => (Name: channel.Key, Version: b.Key, Label: b.Value, f.Published))))
            .Distinct().Where(b => !ambiguous.Contains((b.Name, b.Version)))
            .ToDictionary(b => (b.Name, b.Version));
        // The two documents must agree on the exact security release in this channel.
        var baselines = securityReleases.Values
            .Where(b => byVersion.TryGetValue(b.Version.ToString(), out var rows) &&
                rows.Any(r => r.Name == b.Name && r.Label == b.Label && r.Date == b.Published))
            .ToLookup(b => b.Name);
        // The release service lists only recent builds. A production security build
        // stays in the notes after it drops out, so date it by those notes alone. Add it
        // only after the baselines above: it can never let another build inherit fixes.
        foreach (var retired in listed.Where(l => !byVersion.ContainsKey(l.Key.Version.ToString()))
            .GroupBy(l => l.Key.Version.ToString()).Where(g => !g.Any(l => ambiguous.Contains(l.Key))))
            byVersion.Add(retired.Key, [.. retired.Select(l => new Listing(l.Key.Name, l.Value.Date, false, l.Value.Label))]);
        var result = new Dictionary<string, FrozenSet<string>>();
        foreach (var (version, available) in byVersion)
        {
            // Reject preview, perpetual and unknown channels, even for a shared version.
            if (available.Any(a => !Channels.Contains(a.Name))) continue;
            var installed = Version.Parse(version);
            // A maintenance build remains cumulative when it stops being latest. Only carry
            // fixes through a strictly earlier security revision on the same release branch.
            // Require proof separately in every possible channel, including during a rollout.
            var sameLabel = available.All(a => a.Label == available[0].Label);
            var through = available.ToDictionary(a => a.Name, a => baselines[a.Name]
                .Where(b => sameLabel && b.Label == a.Label && b.Version.Build == installed.Build &&
                    b.Version < installed && b.Published < a.Date)
                .Select(b => b.Published).DefaultIfEmpty().Max());
            bool Includes(Listing release, Fix fix)
            {
                if (ambiguous.Contains((release.Name, installed)) ||
                    !fix.Builds.TryGetValue(release.Name, out var builds)) return false;
                if (builds.ContainsKey(installed)) return true;
                if (release.Date <= fix.Published || builds.Keys.Any(b => b >= installed)) return false;
                return release.Latest || through[release.Name] >= fix.Published ||
                    (securityReleases.TryGetValue((release.Name, installed), out var b) && b.Published > fix.Published);
            }

            var included = fixes.Where(f => available.All(a => Includes(a, f.Value))).Select(f => f.Key).ToFrozenSet();
            if (included.Count > 0) result.Add(version, included);
        }
        return new OfficeKevEvidence(result);
    }

    private static Dictionary<string, Fix> ReadFixes(string notes, DateOnly today,
        out HashSet<(string Name, Version Version)> ambiguous,
        out Dictionary<(string Name, Version Version), (DateOnly Date, string Label)> listed)
    {
        notes = notes.ReplaceLineEndings("\n");
        if (!notes.Contains("canonicalUrl: " + Notes + "\n", StringComparison.Ordinal) ||
            !notes.Contains("Microsoft 365 Apps for enterprise, Microsoft 365 Apps for business", StringComparison.Ordinal))
            throw new InvalidDataException("Unexpected Office security notes.");
        var fixes = new Dictionary<string, Fix>();
        listed = [];
        var releases = listed;
        ambiguous = [];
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
            var builds = new Dictionary<string, Dictionary<Version, string>>();
            var conflicting = false;
            foreach (Match match in SecurityBuild.Matches(lines[1]))
            {
                var name = match.Groups[1].Value switch
                {
                    "Current Channel" => "Current",
                    "Monthly Enterprise Channel" => "MonthlyEnterprise",
                    _ => "SemiAnnual"
                };
                if (!builds.TryGetValue(name, out var versions)) builds.Add(name, versions = []);
                var version = Version.Parse("16.0." + match.Groups[3].Value);
                var label = match.Groups[2].Value;
                var key = (name, version);
                if (!releases.TryAdd(key, (date, label)) && releases[key] != (date, label))
                    ambiguous.Add(key);
                if (!versions.TryAdd(version, label) && versions[version] != label) conflicting = true;
            }
            foreach (var line in lines.Skip(2).Where(l => l.Contains("CVE-", StringComparison.Ordinal)))
            {
                const string correction = " (Fix was updated for this CVE)";
                var corrected = line.EndsWith(correction, StringComparison.Ordinal);
                var match = Advisory.Match(corrected ? line[..^correction.Length] : line);
                if (!match.Success) throw new InvalidDataException("Invalid Office advisory reference.");
                var id = match.Groups[1].Value;
                if (!seen.Add(id) || corrected) fixes.Remove(id); // An earlier release may have been superseded.
                else if (!conflicting && Channels.All(builds.ContainsKey)) fixes.Add(id, new(date, builds));
            }
        }
        // Successfully parsed advisories can leave no usable fixes after corrections,
        // duplicates or missing channel evidence. Publish that empty set to withdraw
        // superseded proof. Throwing would keep the previous release in the cache.
        if (seen.Count == 0) throw new InvalidDataException("Missing Office security advisories.");
        return fixes;
    }
}
