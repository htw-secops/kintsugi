using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Text.RegularExpressions;

namespace Kintsugi.Application.Vulnerabilities;

/// <summary>Reads public advisories once. All comparisons with inventory happen locally.</summary>
public interface IWindowsKevClient
{
    Task<WindowsKevEvidence> ReadAsync(
        IReadOnlyDictionary<string, DateTimeOffset> publishedByCve, CancellationToken cancellationToken);
}

public sealed record WindowsKevDecision(
    string Cve, bool? Affected, string? FixedVersion = null, string? Kb = null, string? Reason = null);

/// <summary>One CVRF product and servicing channel. A missing fix never implies revision zero.</summary>
public sealed record WindowsKevProduct(
    string SubjectKey, string Variant, Version? FixedVersion, string? Kb,
    bool Hotpatch = false, bool KnownUnaffected = false);

public sealed record WindowsKevAdvisory(
    string Cve, ImmutableArray<WindowsKevProduct> Products, bool RequiresComponent);

/// <summary>
/// An immutable snapshot for reporting only. Completeness measures the requested advisory set.
/// A complete set can still give an indeterminate decision for a particular installation.
/// </summary>
public sealed class WindowsKevEvidence
{
    private readonly ImmutableArray<Entry> _entries;

    public WindowsKevEvidence(IEnumerable<string> requestedCves, IEnumerable<WindowsKevAdvisory> advisories,
        bool moreDocumentsPending = false)
    {
        MoreDocumentsPending = moreDocumentsPending;
        var byCve = advisories.ToDictionary(a => a.Cve, StringComparer.OrdinalIgnoreCase);
        var entries = ImmutableArray.CreateBuilder<Entry>();
        var unresolved = 0;
        foreach (var cve in requestedCves.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal))
        {
            if (!byCve.TryGetValue(cve, out var advisory) || advisory.Products.IsDefault)
            {
                unresolved++;
                entries.Add(new(cve, null));
                continue;
            }

            if (advisory.Products.Any(p => p.FixedVersion == null && !p.KnownUnaffected))
                unresolved++;
            var releases = advisory.Products.GroupBy(p => p.SubjectKey, StringComparer.OrdinalIgnoreCase)
                .ToFrozenDictionary(g => g.Key, g => Release.For(g, advisory.RequiresComponent), StringComparer.OrdinalIgnoreCase);
            entries.Add(new(cve, releases));
        }
        _entries = entries.ToImmutable();
        UnresolvedCount = unresolved;
    }

    public bool Complete => !_entries.IsEmpty && UnresolvedCount == 0;
    public int UnresolvedCount { get; }
    public bool MoreDocumentsPending { get; }

    public IReadOnlyList<WindowsKevDecision> Evaluate(string subjectKey, string version)
    {
        var installed = ParseVersion(version);
        var decisions = ImmutableArray.CreateBuilder<WindowsKevDecision>(_entries.Length);
        foreach (var entry in _entries)
        {
            if (entry.Releases == null)
                decisions.Add(new(entry.Cve, null, Reason: "Microsoft advisory unavailable or incomplete."));
            else if (installed == null || string.IsNullOrWhiteSpace(subjectKey))
                decisions.Add(new(entry.Cve, null, Reason: "A Windows release, build and update revision are required."));
            else if (entry.Releases.Count == 0)
                decisions.Add(new(entry.Cve, false, Reason: "The advisory identifies other Microsoft products only."));
            else if (!entry.Releases.TryGetValue(subjectKey, out var release))
                decisions.Add(new(entry.Cve, null, Reason: "No Microsoft evidence for this Windows release."));
            else
                decisions.Add(release.Evaluate(entry.Cve, installed));
        }
        return decisions.MoveToImmutable();
    }

    public static Version? ParseVersion(string? value) =>
        value is { Length: <= 21 } && Regex.IsMatch(value, @"\A10\.0\.[1-9][0-9]{3,5}\.[0-9]{1,9}\z")
            && Version.TryParse(value, out var parsed) ? parsed : null;

    private sealed record Entry(string Cve, FrozenDictionary<string, Release>? Releases);

    // The subject carries neither architecture nor hotpatch enrolment. A verdict must hold for
    // every applicable configuration. Compute this once per release, independently of host count.
    private sealed record Release(
        Version? First = null, Version? Last = null, string? FixedVersion = null, string? Kb = null,
        bool RequiresComponent = false, bool SomeUnaffected = false, string? Unknown = null)
    {
        public static Release For(IGrouping<string, WindowsKevProduct> products, bool requiresComponent)
        {
            var variants = products.Select(p => p.Variant).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var covered = products.Key switch
            {
                var key when key.StartsWith("windows_11", StringComparison.Ordinal) =>
                    variants.SetEquals(["x64", "arm64"]),
                var key when key.StartsWith("windows_10", StringComparison.Ordinal) =>
                    variants.SetEquals(["x64", "x86", "arm64"]),
                var key when key.StartsWith("windows_server_", StringComparison.Ordinal) =>
                    variants.SetEquals(["server", "core"]),
                _ => false
            };
            if (!covered)
                return new(Unknown: "The advisory does not cover every architecture or installation type.");

            var affected = products.Where(p => !p.KnownUnaffected).ToArray();
            if (affected.Length == 0) return new();
            if (affected.Any(p => p.FixedVersion == null))
                return new(Unknown: "Microsoft did not provide a usable fix for every product and channel.");
            if (affected.GroupBy(p => p.Variant).Any(variant => variant.All(p => p.Hotpatch)))
                return new(Unknown: "Only a hotpatch is listed for at least one product.");

            var first = affected.Min(p => p.FixedVersion)!;
            var last = affected.Max(p => p.FixedVersion)!;
            if (first.Build != last.Build)
                return new(Unknown: "The listed fixes use different Windows builds.");

            // Show the conventional cumulative update only when its version and KB agree across
            // products. A lower hotpatch threshold cannot certify an ordinary installation.
            var display = affected.Where(p => !p.Hotpatch).ToArray();
            var fix = display.All(p => p.FixedVersion == display[0].FixedVersion) ? display[0].FixedVersion : null;
            var kb = fix != null && display.All(p => p.Kb == display[0].Kb) ? display[0].Kb : null;
            return new(first, last, fix?.ToString(), kb, requiresComponent, products.Any(p => p.KnownUnaffected));
        }

        public WindowsKevDecision Evaluate(string cve, Version installed)
        {
            if (Unknown != null) return new(cve, null, Reason: Unknown);
            if (First == null) return new(cve, false, Reason: "Microsoft marks this product unaffected.");
            if (installed.Build != First.Build)
                return new(cve, null, Reason: "The reported build does not match the listed Windows release.");
            if (installed >= Last) return new(cve, false, FixedVersion, Kb);
            if (installed >= First || SomeUnaffected)
                return new(cve, null, Reason: "Applicability depends on the servicing channel or architecture.");
            if (RequiresComponent)
                return new(cve, null, FixedVersion, Kb, "Windows version alone cannot establish the affected component.");
            return new(cve, true, FixedVersion, Kb);
        }
    }
}
