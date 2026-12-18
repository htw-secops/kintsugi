using System.Text.Json;
using System.Text.RegularExpressions;
using Kintsugi.Application.Common.Interfaces;

namespace Kintsugi.Infrastructure.Vulnerabilities;

/// <summary>
/// The affected set of one current UBUNTU-CVE record. OSV's version query has already
/// returned the notice. Only the per-CVE record can narrow its scope for a missing ID.
/// </summary>
internal sealed class OsvUbuntuEvidence : IOsvPackageEvidence
{
    // Canonical publishes Ubuntu:22.04:LTS for an Ubuntu:22.04 query. Pro, FIPS
    // and other channels can have their own fix for the very same source and release.
    private static readonly Regex Ecosystem = new(
        @"\AUbuntu:(?:(?<channel>[A-Za-z][A-Za-z0-9-]*):)*(?<release>[0-9]{2}\.(?:04|10))(?::LTS)?\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private readonly List<Package> _packages = [];

    private sealed record Package(string Release, bool Specialised, string Name,
        List<Interval> Ranges, List<OsvDebianVersion> Versions);

    private readonly record struct Interval(OsvDebianVersion? Start, OsvDebianVersion? End, bool Inclusive)
    {
        public bool Contains(OsvDebianVersion version)
        {
            if (Start is { } start && version.CompareTo(start) < 0) return false;
            if (End is not { } end) return true;
            var order = version.CompareTo(end);
            return order < 0 || (Inclusive && order == 0);
        }
    }

    public OsvApplicability Evaluate(OsvPackageQuery query)
    {
        var ecosystem = Ecosystem.Match(query.Ecosystem);
        if (!ecosystem.Success || ecosystem.Groups["channel"].Success || !ValidName(query.Name)
            || !OsvDebianVersion.TryParse(query.Version, out var installed))
            return OsvApplicability.Unknown;

        var release = ecosystem.Groups["release"].Value;
        var hasSpecialisedMatch = false;
        var matched = false;
        var incomplete = false;
        foreach (var package in _packages)
        {
            if (package.Name != query.Name || package.Release != release) continue;
            if (package.Specialised)
            {
                hasSpecialisedMatch = true;
                continue;
            }

            matched = true;
            if (package.Ranges.Any(range => range.Contains(installed))
                || package.Versions.Any(version => version.CompareTo(installed) == 0))
                return OsvApplicability.Affected;

            // A list of observed vulnerable builds alone cannot bound an unlisted build.
            if (package.Ranges.Count == 0) incomplete = true;
        }

        // A fully validated Ubuntu record scoped to other sources/releases is unrelated.
        // If this source and release have only specialised channels, the base query cannot
        // identify which one applies. Never borrow their fix or infer a negative from them.
        if (incomplete || (!matched && hasSpecialisedMatch)) return OsvApplicability.Unknown;
        return OsvApplicability.OutsideScope;
    }

    public static OsvUbuntuEvidence? Parse(JsonElement affected)
    {
        if (affected.ValueKind != JsonValueKind.Array || affected.GetArrayLength() == 0) return null;
        var evidence = new OsvUbuntuEvidence();
        foreach (var item in affected.EnumerateArray())
        {
            // Dropping a malformed entry could turn the remaining, unrelated packages
            // into apparent proof that this source is outside the affected set.
            if (item.ValueKind != JsonValueKind.Object
                || item.EnumerateObject().Any(p => p.Name is not ("package" or "ranges" or "versions"
                    or "severity" or "database_specific" or "ecosystem_specific"))
                || !item.TryGetProperty("package", out var package)
                || package.ValueKind != JsonValueKind.Object || !TryString(package, "name", out var name)
                || !ValidName(name) || !MatchesSource(package, name) || !TryString(package, "ecosystem", out var value))
                return null;

            var ecosystem = Ecosystem.Match(value);
            if (!ecosystem.Success) return null;
            var scope = new Package(ecosystem.Groups["release"].Value, ecosystem.Groups["channel"].Success, name, [], []);
            if (item.TryGetProperty("ranges", out var ranges))
            {
                if (ranges.ValueKind != JsonValueKind.Array) return null;
                foreach (var range in ranges.EnumerateArray())
                    if (!TryReadRange(range, scope.Ranges)) return null;
            }

            if (item.TryGetProperty("versions", out var versions))
            {
                if (versions.ValueKind != JsonValueKind.Array) return null;
                foreach (var entry in versions.EnumerateArray())
                {
                    if (entry.ValueKind != JsonValueKind.String
                        || !OsvDebianVersion.TryParse(entry.GetString(), out var version)) return null;
                    // Canonical can enumerate thousands of builds already covered by the
                    // ranges. Validate them, retaining only a versions-only list in memory.
                    if (scope.Ranges.Count == 0) scope.Versions.Add(version);
                    else if (!scope.Ranges.Any(range => range.Contains(version))) return null;
                }
            }

            if (scope.Ranges.Count == 0 && scope.Versions.Count == 0) return null;
            evidence._packages.Add(scope);
        }
        return evidence;
    }

    private static bool TryReadRange(JsonElement range, List<Interval> intervals)
    {
        if (range.ValueKind != JsonValueKind.Object || !TryString(range, "type", out var type)
            || type != "ECOSYSTEM" || !range.TryGetProperty("events", out var events)
            || range.EnumerateObject().Any(p => p.Name is not ("type" or "events" or "database_specific"))
            || events.ValueKind != JsonValueKind.Array || events.GetArrayLength() == 0) return false;

        OsvDebianVersion? start = null, previousEnd = null;
        var open = false;
        foreach (var entry in events.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object || entry.EnumerateObject().Count() != 1) return false;
            var change = entry.EnumerateObject().First();
            if (change.Value.ValueKind != JsonValueKind.String
                || !OsvDebianVersion.TryParse(change.Value.GetString(), out var version)) return false;
            if (change.Name == "introduced")
            {
                // OSV reserves "0" for the beginning of time.
                start = change.Value.ValueEquals("0") ? null : version;
                if (open || (previousEnd is { } end && (start is null || version.CompareTo(end) <= 0))) return false;
                open = true;
            }
            else
            {
                if (!open || change.Name is not ("fixed" or "last_affected") || change.Value.ValueEquals("0")) return false;
                var inclusive = change.Name == "last_affected";
                if (start is { } from)
                {
                    var order = version.CompareTo(from);
                    if (order < 0 || (order == 0 && !inclusive)) return false;
                }
                intervals.Add(new Interval(start, version, inclusive));
                previousEnd = version;
                open = false;
            }
        }
        if (open) intervals.Add(new Interval(start, null, false));
        return true;
    }

    private static bool ValidName(string name) => name.Length > 0 && char.IsAsciiLetterOrDigit(name[0])
        && name.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '+' or '.' or '-');

    private static bool MatchesSource(JsonElement package, string name)
    {
        // The name and ecosystem are authoritative. If a purl is also supplied,
        // a different name, distribution or binary architecture is contradictory.
        const string prefix = "pkg:deb/ubuntu/";
        if (!package.TryGetProperty("purl", out var field)) return true;
        if (field.ValueKind != JsonValueKind.String || field.GetString() is not { } purl
            || !purl.StartsWith(prefix, StringComparison.Ordinal)) return false;
        var parts = purl[prefix.Length..].Split('?', 2);
        return Uri.UnescapeDataString(parts[0]) == name && (parts.Length == 1 || parts[1].Split('&')
            .All(q => !q.StartsWith("arch=", StringComparison.OrdinalIgnoreCase) || q == "arch=source"));
    }

    private static bool TryString(JsonElement item, string key, out string value)
    {
        value = "";
        if (!item.TryGetProperty(key, out var field) || field.ValueKind != JsonValueKind.String) return false;
        value = field.GetString()!;
        return true;
    }
}
