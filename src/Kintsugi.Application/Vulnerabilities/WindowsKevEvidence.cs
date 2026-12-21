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

/// <summary><see cref="ComponentAbsent"/>: the build is below the fix, but the device reports the only affected
/// component (IIS) as not installed. It is never a negative: it cannot close a finding or prove a fix.</summary>
public enum WindowsKevGap { None, Advisory, Release, Build, Component, FrameworkOffer, Channel, ComponentAbsent }

public sealed record WindowsKevDecision(
    string Cve, bool? Affected, string? FixedVersion = null, string? Kb = null, string? Reason = null,
    WindowsKevGap Gap = WindowsKevGap.None, bool ComponentEvidence = false);

/// <summary>One CVRF product and servicing channel. A missing fix never implies revision zero.</summary>
public sealed record WindowsKevProduct(
    string SubjectKey, string Variant, Version? FixedVersion, string? Kb,
    bool Hotpatch = false, bool KnownUnaffected = false);

/// <summary>Microsoft's fixed Edge version for a Chromium CVE, per release channel ("stable" or
/// "extended"). Edge is identified by its version alone; the channel is not reported.</summary>
public sealed record WindowsEdgeFix(string Channel, Version FixedVersion);

/// <summary>A Framework KB for one Windows release. Its component builds are not OS revisions.</summary>
public sealed record WindowsFrameworkFix(string SubjectKey, string Kb, DateOnly ReleaseMonth);

public sealed record WindowsKevAdvisory(
    string Cve, ImmutableArray<WindowsKevProduct> Products, bool RequiresComponent)
{
    public bool IisOnly { get; init; }
    public ImmutableArray<WindowsFrameworkFix> FrameworkFixes { get; init; } = [];
    public bool FrameworkIncomplete { get; init; }
    public ImmutableArray<WindowsEdgeFix> EdgeFixes { get; init; } = [];
    /// <summary>An affected Edge product without a usable fixed version. No Edge verdict is possible.</summary>
    public bool EdgeIncomplete { get; init; }
}

/// <summary>
/// An immutable snapshot for reporting only. Completeness measures the requested advisory set.
/// A complete set can still give an indeterminate decision for a particular installation.
/// </summary>
public sealed class WindowsKevEvidence
{
    private readonly ImmutableArray<Entry> _entries;
    private readonly ImmutableArray<FrameworkOffer> _frameworkOffers;
    private readonly FrozenDictionary<string, (ImmutableArray<WindowsEdgeFix> Fixes, bool Incomplete)> _edge;

    public WindowsKevEvidence(IEnumerable<string> requestedCves, IEnumerable<WindowsKevAdvisory> advisories,
        bool moreDocumentsPending = false)
    {
        MoreDocumentsPending = moreDocumentsPending;
        var byCve = advisories.ToDictionary(a => a.Cve, StringComparer.OrdinalIgnoreCase);
        var entries = ImmutableArray.CreateBuilder<Entry>();
        var offers = ImmutableArray.CreateBuilder<FrameworkOffer>();
        var unresolved = 0;
        var edge = new Dictionary<string, (ImmutableArray<WindowsEdgeFix>, bool)>(StringComparer.OrdinalIgnoreCase);
        foreach (var cve in requestedCves.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal))
        {
            if (!byCve.TryGetValue(cve, out var advisory) || advisory.Products.IsDefault)
            {
                unresolved++;
                entries.Add(new(cve, null));
                continue;
            }

            if (!advisory.EdgeFixes.IsDefaultOrEmpty || advisory.EdgeIncomplete)
                edge[cve] = (advisory.EdgeFixes.IsDefault ? [] : advisory.EdgeFixes, advisory.EdgeIncomplete);
            if (advisory.FrameworkIncomplete || advisory.Products.Any(p => p.FixedVersion == null && !p.KnownUnaffected))
                unresolved++;
            var releases = advisory.Products.GroupBy(p => p.SubjectKey, StringComparer.OrdinalIgnoreCase)
                .ToFrozenDictionary(g => g.Key, g => Release.For(g, advisory.RequiresComponent), StringComparer.OrdinalIgnoreCase);
            var framework = !advisory.FrameworkFixes.IsDefaultOrEmpty;
            if (framework)
            {
                foreach (var fix in advisory.FrameworkFixes)
                {
                    var title = FormattableString.Invariant($"{fix.ReleaseMonth:yyyy-MM} .NET Framework Security Update ({fix.Kb})");
                    var uniqueFix = !advisory.FrameworkIncomplete && releases.Count == 0 &&
                        advisory.FrameworkFixes.Count(f => f.SubjectKey.Equals(fix.SubjectKey, StringComparison.OrdinalIgnoreCase)) == 1;
                    offers.Add(new(fix.SubjectKey, title, new(cve, true, Kb: fix.Kb), uniqueFix));
                }
            }
            entries.Add(new(cve, releases, advisory.IisOnly, framework && releases.Count == 0));
        }
        _entries = entries.ToImmutable();
        _frameworkOffers = offers.ToImmutable();
        _edge = edge.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
        UnresolvedCount = unresolved;
    }

    public bool Complete => !_entries.IsEmpty && UnresolvedCount == 0;

    /// <summary>The requested CVEs for which Microsoft lists Microsoft Edge (Chromium-based).</summary>
    public IReadOnlyCollection<string> EdgeCves => _edge.Keys;
    // An Edge version below every channel's fix is affected, at or above every channel's fix is not.

    /// <summary>
    /// Microsoft publishes each Chromium CVE it ships in Edge with the fixed Edge version, per channel.
    /// NVD lists these CVEs against Google Chrome only. Below every channel's fix is affected, at or
    /// above every channel's fix is not; in between depends on a channel the device does not report.
    /// </summary>
    public IReadOnlyDictionary<string, bool?> EvaluateEdge(string version)
    {
        var installed = ParseEdgeVersion(version);
        var decisions = new Dictionary<string, bool?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (cve, (fixes, incomplete)) in _edge)
        {
            // A listing without a usable fix (Microsoft's 2021 Edge entries carry none) is not
            // evidence either way. It must not turn every Edge install into an open question.
            if (installed == null || incomplete || fixes.IsEmpty) continue;
            var first = fixes.Min(f => f.FixedVersion)!;
            var last = fixes.Max(f => f.FixedVersion)!;
            decisions[cve] = installed < first ? true : installed >= last ? false : null;
        }
        return decisions;
    }

    /// <summary>The fix to show for an affected Edge: the Stable channel's, the one Edge updates to.</summary>
    public string? EdgeFixedVersion(string cve) =>
        _edge.TryGetValue(cve, out var e) && e.Fixes.FirstOrDefault(f => f.Channel == "stable") is { } stable
            ? stable.FixedVersion.ToString() : null;

    public static Version? ParseEdgeVersion(string? value) =>
        value is { Length: <= 31 } && Regex.IsMatch(value, @"\A[1-9][0-9]{0,3}\.0\.[0-9]{1,6}\.[0-9]{1,6}\z")
            && Version.TryParse(value, out var parsed) ? parsed : null;
    public int UnresolvedCount { get; }
    public bool MoreDocumentsPending { get; }

    /// <summary>
    /// The caller supplies a current Windows Update offer. Only an exact release, month and KB
    /// can prove a finding. An absent or unrecognised offer says nothing about installation.
    /// </summary>
    public IReadOnlyList<WindowsKevDecision> EvaluateFrameworkOffer(string subjectKey, string title)
    {
        if (string.IsNullOrWhiteSpace(subjectKey) || string.IsNullOrWhiteSpace(title)) return [];
        var offered = title.Trim();
        return _frameworkOffers.Where(o => o.SubjectKey.Equals(subjectKey, StringComparison.OrdinalIgnoreCase)
                && o.Title.Equals(offered, StringComparison.OrdinalIgnoreCase))
            .Select(o => o.Decision).ToArray();
    }

    // A pending offer can identify a specific affected package among alternatives.
    // Installation of one alternative cannot prove the entire release is covered.
    public IEnumerable<(string Cve, string Kb)> FrameworkFixes(string subjectKey, string title) =>
        _frameworkOffers.Where(o => o.UniqueFix && o.SubjectKey.Equals(subjectKey, StringComparison.OrdinalIgnoreCase) &&
                o.Title.Equals(title, StringComparison.Ordinal))
            .Select(o => (o.Decision.Cve, o.Decision.Kb!));

    /// <summary>Only explicit IIS presence can resolve an IIS component requirement. All build,
    /// architecture and servicing checks still apply. A missing role never proves a fix.</summary>
    public IReadOnlyList<WindowsKevDecision> Evaluate(string subjectKey, string version, bool? iisPresent = null)
    {
        var installed = ParseVersion(version);
        var decisions = ImmutableArray.CreateBuilder<WindowsKevDecision>(_entries.Length);
        foreach (var entry in _entries)
        {
            if (entry.Releases == null)
                decisions.Add(new(entry.Cve, null, Reason: "Microsoft advisory unavailable or incomplete.", Gap: WindowsKevGap.Advisory));
            else if (installed == null || string.IsNullOrWhiteSpace(subjectKey))
                decisions.Add(new(entry.Cve, null, Reason: "A Windows release, build and update revision are required.", Gap: WindowsKevGap.Build));
            else if (entry.FrameworkOnly)
                decisions.Add(new(entry.Cve, null, Reason: "A current .NET Framework security update offer is required.",
                    Gap: _frameworkOffers.Any(o => o.Decision.Cve == entry.Cve && o.SubjectKey.Equals(subjectKey, StringComparison.OrdinalIgnoreCase))
                        ? WindowsKevGap.FrameworkOffer : WindowsKevGap.Release));
            else if (entry.Releases.Count == 0)
                decisions.Add(new(entry.Cve, false, Reason: "The advisory identifies other Microsoft products only."));
            else if (!entry.Releases.TryGetValue(subjectKey, out var release))
                decisions.Add(new(entry.Cve, null, Reason: "No Microsoft evidence for this Windows release.", Gap: WindowsKevGap.Release));
            else
                decisions.Add(release.Evaluate(entry.Cve, installed, entry.IisOnly ? iisPresent : null));
        }
        return decisions.MoveToImmutable();
    }

    public static Version? ParseVersion(string? value) =>
        value is { Length: <= 21 } && Regex.IsMatch(value, @"\A10\.0\.[1-9][0-9]{3,5}\.[0-9]{1,9}\z")
            && Version.TryParse(value, out var parsed) ? parsed : null;

    private sealed record Entry(string Cve, FrozenDictionary<string, Release>? Releases,
        bool IisOnly = false, bool FrameworkOnly = false);
    private sealed record FrameworkOffer(string SubjectKey, string Title, WindowsKevDecision Decision, bool UniqueFix);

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

        public WindowsKevDecision Evaluate(string cve, Version installed, bool? component)
        {
            if (Unknown != null) return new(cve, null, Reason: Unknown, Gap: WindowsKevGap.Channel);
            if (First == null) return new(cve, false, Reason: "Microsoft marks this product unaffected.");
            if (installed.Build != First.Build)
                return new(cve, null, Reason: "The reported build does not match the listed Windows release.", Gap: WindowsKevGap.Build);
            if (installed >= Last) return new(cve, false, FixedVersion, Kb);
            if (installed >= First || SomeUnaffected)
                return new(cve, null, Reason: "Applicability depends on the servicing channel or architecture.", Gap: WindowsKevGap.Channel);
            if (RequiresComponent && component == false)
                return new(cve, null, FixedVersion, Kb,
                    "The build is below Microsoft's fix, but the device reports the affected component is not installed.",
                    WindowsKevGap.ComponentAbsent);
            if (RequiresComponent && component != true)
                return new(cve, null, FixedVersion, Kb, "Windows version alone cannot establish the affected component.", WindowsKevGap.Component);
            return new(cve, true, FixedVersion, Kb, ComponentEvidence: RequiresComponent);
        }
    }
}
