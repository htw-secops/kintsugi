using System.Collections.Frozen;
using Kintsugi.Application.Common.Exceptions;
using Microsoft.Extensions.Logging;

namespace Kintsugi.Infrastructure.Vulnerabilities;

public readonly record struct KevProduct(string Part, string Vendor, string Product, string? SoftwareEdition = null);

public interface INvdKevClient
{
    Task<INvdKevIndex> ReadKevAsync(string? apiKey, IReadOnlyCollection<string> cisaIds, CancellationToken cancellationToken);
}

public interface INvdKevIndex
{
    IReadOnlyDictionary<string, DateTimeOffset?> Published { get; }
    IReadOnlySet<string> Unresolved { get; }
    IEnumerable<(KevProduct Product, string Cve)> ApplicationRules { get; }
    IReadOnlyDictionary<string, bool?> Evaluate(KevProduct product, string version, string? platform);
}

/// <summary>Typed clients are recreated every refresh. Share the order in which
/// missing public CVEs were attempted, never the results or their freshness.</summary>
public sealed class NvdSupplementRotation
{
    private readonly object _gate = new();
    private readonly Dictionary<string, long> _attempted = new(StringComparer.Ordinal);
    private long _sequence;

    internal string[] Next(IEnumerable<string> missing)
    {
        var ids = missing.Distinct(StringComparer.Ordinal).ToArray();
        lock (_gate)
        {
            foreach (var resolved in _attempted.Keys.Except(ids, StringComparer.Ordinal).ToArray())
                _attempted.Remove(resolved);
            // A stable sort keeps the caller's newest-first order for untried IDs.
            // Even an unavailable supplement moves to the back of the queue.
            var batch = ids.OrderBy(id => _attempted.GetValueOrDefault(id)).Take(100).ToArray();
            foreach (var id in batch) _attempted[id] = ++_sequence;
            return batch;
        }
    }
}

/// <summary>
/// Download the public KEV subset once. A version-specific virtualMatchString omits some bounded
/// wildcard CPEs, even for widely used browsers. Never send the installed inventory to this endpoint.
/// Only the current CISA catalogue decides which entries actually count as KEVs.
/// </summary>
public partial class NvdClient
{
    public Task<INvdKevIndex> ReadKevAsync(string? apiKey, CancellationToken cancellationToken) =>
        ReadKevAsync(apiKey, [], cancellationToken);

    private static bool ValidId(string? id) => id is { Length: <= 32 } &&
        System.Text.RegularExpressions.Regex.IsMatch(id, @"\ACVE-[0-9]{4}-[0-9]{4,}\z");

    public async Task<INvdKevIndex> ReadKevAsync(string? apiKey, IReadOnlyCollection<string> cisaIds, CancellationToken cancellationToken)
    {
        var published = new Dictionary<string, DateTimeOffset?>(StringComparer.OrdinalIgnoreCase);
        var unresolved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var index = new Dictionary<KevProduct, List<Advisory>>();
        void Add(CveItem cve)
        {
            var id = cve.Id!;
            if (!published.TryAdd(id, ParseTimestamp(cve.Published)))
                throw new ExternalServiceException("Repeated NVD KEV identifier.");
            var advisory = Compile(id, cve.Configurations);
            if (advisory == null)
            {
                unresolved.Add(id);
                return;
            }
            foreach (var product in advisory.Products)
            {
                if (!index.TryGetValue(product, out var list)) index.Add(product, list = []);
                list.Add(advisory);
            }
        }

        int? expected = null;
        for (var page = 0; page < MaxCvePages; page++)
        {
            var start = published.Count;
            var response = await GetAsync<CveResponse>(
                $"{CveEndpoint}?hasKev&resultsPerPage=500&startIndex={start}", apiKey, cancellationToken);
            if (response?.Vulnerabilities is not { Count: > 0 } rows || response.StartIndex != start ||
                response.TotalResults is not { } total || total < start + rows.Count ||
                (expected.HasValue && total != expected))
                throw new ExternalServiceException("Incomplete NVD KEV page.");
            expected = total;

            foreach (var item in rows)
            {
                if (item?.Cve is not { } cve || !ValidId(cve.Id))
                    throw new ExternalServiceException("Invalid NVD KEV identifier.");
                Add(cve);
            }
            if (published.Count == total)
            {
                // NVD can publish a CVE and its affected versions before adding the hasKev
                // flag. Rotate missing public IDs across hourly refreshes, including
                // those with no configurations. No inventory leaves the server.
                var missing = _supplements.Next(cisaIds.Where(id => ValidId(id) && !published.ContainsKey(id)));
                if (missing.Length > 0)
                    foreach (var cve in await SupplementAsync(missing, apiKey, cancellationToken)) Add(cve);
                return new KevIndex(published.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase),
                    unresolved.ToFrozenSet(StringComparer.OrdinalIgnoreCase), index.ToFrozenDictionary());
            }
        }
        throw new ExternalServiceException("NVD KEV page limit reached.");
    }

    private async Task<IReadOnlyList<CveItem>> SupplementAsync(string[] requested, string? apiKey, CancellationToken cancellationToken)
    {
        // One request, including the shared anonymous rate limit window. An unavailable
        // supplement leaves the missing IDs unresolved without discarding complete pages.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(40));
        try
        {
            var response = await GetAsync<CveResponse>(
                $"{CveEndpoint}?cveIds={string.Join(',', requested)}", apiKey, timeout.Token);
            cancellationToken.ThrowIfCancellationRequested();
            if (response?.Vulnerabilities is not { } rows || response.StartIndex != 0 ||
                response.TotalResults != rows.Count || response.ResultsPerPage != rows.Count || rows.Count > requested.Length)
                throw new ExternalServiceException("Incomplete NVD CVE supplement.");
            var remaining = requested.ToHashSet(StringComparer.Ordinal);
            var accepted = new List<CveItem>(rows.Count);
            foreach (var row in rows)
            {
                if (row?.Cve is not { Id: { } id } cve || !remaining.Remove(id))
                    throw new ExternalServiceException("Unexpected or repeated NVD CVE supplement identifier.");
                accepted.Add(cve);
            }
            return accepted;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested &&
            ex is ExternalServiceException or System.Text.Json.JsonException or OperationCanceledException or IOException)
        {
            _logger.LogWarning("NVD KEV supplement unavailable, missing IDs remain unresolved ({ErrorType})", ex.GetType().Name);
            return [];
        }
    }

    private sealed record KevIndex(IReadOnlyDictionary<string, DateTimeOffset?> Published,
        IReadOnlySet<string> Unresolved, FrozenDictionary<KevProduct, List<Advisory>> ByProduct) : INvdKevIndex
    {
        // Compiled vulnerable products only. Environment prerequisites never identify an installation.
        public IEnumerable<(KevProduct Product, string Cve)> ApplicationRules =>
            ByProduct.Where(p => p.Key.Part == "a").SelectMany(p => p.Value.Select(a => (p.Key, a.Id)));

        public IReadOnlyDictionary<string, bool?> Evaluate(KevProduct product, string version, string? platform)
        {
            var key = product with { SoftwareEdition = null };
            if (!ByProduct.TryGetValue(key, out var rules)) return FrozenDictionary<string, bool?>.Empty;
            var installed = NumericVersion(version);
            return rules.ToDictionary(r => r.Id, r => r.Applies(key, installed, platform, product.SoftwareEdition), StringComparer.OrdinalIgnoreCase);
        }
    }

    // Each alternative must prove applicability to the actual product. Other nodes in a conjunction
    // are prerequisites. Unknown architecture, other installed products, and negations cannot prove it.
    private sealed record Advisory(string Id, IReadOnlySet<KevProduct> Products, IReadOnlyList<Alternative> Alternatives)
    {
        // Only a common, exclusive upper limit across every alternative can bound a safe
        // target. Disjoint, qualified, exact and unbounded alternatives stay review-only.
        public string? UpperBound(KevProduct product)
        {
            if (Alternatives.Any(a => a.Negated || a.Groups.Any(g => g.Negated))) return null;
            var rules = Alternatives.SelectMany(a => a.Groups).SelectMany(g => g.Rules)
                .Where(r => r.Product == product && r.Vulnerable).ToList();
            if (rules.Count == 0 || rules.Any(r => !r.Valid || r.Qualified || r.SoftwareEdition != "*" || r.Upper == null || !r.ExcludeUpper ||
                r.TargetSoftware != "*" || Compare(r.Upper, rules[0].Upper!) != 0)) return null;
            return string.Join(".", rules[0].Upper!);
        }

        public bool? Applies(KevProduct product, uint[]? version, string? platform, string? edition = null)
        {
            bool? result = false;
            foreach (var alternative in Alternatives)
            {
                var applies = alternative.Applies(product, version, platform, edition);
                if (applies == true) return true;
                if (applies == null) result = null;
            }
            return result;
        }
    }

    private sealed record Alternative(bool All, bool Negated, IReadOnlyList<Group> Groups)
    {
        public bool? Applies(KevProduct product, uint[]? version, string? platform, string? edition = null)
        {
            if (!Groups.Any(g => g.Targets(product))) return false;
            if (Negated) return null;
            bool? result = All;
            foreach (var group in Groups)
            {
                if (!All && !group.Targets(product)) continue;
                var applies = group.Applies(product, version, platform, edition);
                if (applies == !All) return !All;
                if (applies == null) result = null;
            }
            return result;
        }
    }

    private sealed record Group(bool All, bool Negated, IReadOnlyList<Rule> Rules)
    {
        public bool Targets(KevProduct product) => Rules.Any(r => r.Vulnerable && r.Product == product);

        public bool? Applies(KevProduct product, uint[]? version, string? platform, string? edition = null)
        {
            if (Negated) return null;
            var needsTarget = Targets(product);
            bool? result = All;
            foreach (var rule in Rules)
            {
                var target = rule.Vulnerable && rule.Product == product;
                if (!All && needsTarget && !target) continue;
                var applies = target ? rule.Test(version, platform, edition) : rule.Prerequisite(platform);
                if (applies == !All) return !All;
                if (applies == null) result = null;
            }
            return result;
        }
    }

    private sealed record Rule(KevProduct Product, bool Vulnerable, bool Qualified, string SoftwareEdition, string TargetSoftware,
        bool FamilyOnly, bool Valid, uint[]? Lower, bool ExcludeLower, uint[]? Upper, bool ExcludeUpper)
    {
        public bool? Test(uint[]? installed, string? platform, string? edition)
        {
            if (installed == null || !Valid || (Lower == null && Upper == null)) return null;
            if (Lower != null && Compare(installed, Lower) < (ExcludeLower ? 1 : 0)) return false;
            if (Upper != null && Compare(installed, Upper) > (ExcludeUpper ? -1 : 0)) return false;
            if (Qualified) return null;
            // Firefox ESR and Earth Pro have distinct CPE software editions. A matching
            // range for the ordinary release cannot establish exposure on that channel.
            if (SoftwareEdition != (edition ?? "*")) return null;
            if (TargetSoftware == "*") return true;
            var target = TargetSoftware switch
            {
                "windows" => "windows", "macos" or "mac_os_x" => "macos", "linux" => "linux",
                "android" => "android", "iphone_os" or "ios" => "ios", _ => null
            };
            return target == null || platform == null ? null : platform == target;
        }

        public bool? Prerequisite(string? platform)
        {
            if (Vulnerable || Product.Part != "o" || platform == null) return null;
            // NVD uses both '-' and '*' on generic OS-family prerequisites. The observed
            // family can satisfy those only when there is no release, edition or architecture
            // constraint. For a specific release only the wrong family can be ruled out.
            if (FamilyOnly)
            {
                var family = Product switch
                {
                    { Vendor: "microsoft", Product: "windows" } => "windows",
                    { Vendor: "apple", Product: "macos" or "mac_os_x" } => "macos",
                    { Vendor: "linux", Product: "linux_kernel" } => "linux",
                    { Vendor: "google", Product: "android" } => "android",
                    _ => null
                };
                if (family != null) return platform == family;
            }
            return Product switch
            {
                { Vendor: "microsoft" } when Product.Product.StartsWith("windows", StringComparison.Ordinal)
                    && platform != "windows" => false,
                { Vendor: "apple", Product: "macos" or "mac_os_x" } when platform != "macos" => false,
                { Vendor: "google", Product: "android" } when platform != "android" => false,
                _ => null
            };
        }
    }

    private static Advisory? Compile(string id, IReadOnlyList<Configuration>? configurations)
    {
        if (configurations is not { Count: > 0 }) return null;
        var products = new HashSet<KevProduct>();
        var alternatives = new List<Alternative>();
        foreach (var config in configurations)
        {
            if (config?.Nodes is not { Count: > 0 } nodes ||
                (config.Operator is not ("AND" or "OR") && (config.Operator != null || nodes.Count > 1))) return null;
            var groups = new List<Group>();
            foreach (var node in nodes)
            {
                if (node?.CpeMatch is not { Count: > 0 } matches ||
                    (node.Operator is not ("AND" or "OR") && (node.Operator != null || matches.Count > 1))) return null;
                var rules = new List<Rule>();
                foreach (var match in matches)
                {
                    if (match?.Vulnerable is not { } vulnerable || match.Criteria == null ||
                        SplitCpe(match.Criteria) is not { } cpe || Wildcard(cpe.Part) ||
                        Wildcard(cpe.Vendor) || Wildcard(cpe.Product)) return null;
                    if (vulnerable) products.Add(cpe.Key);
                    var qualified = cpe.Update != "*" || cpe.Edition != "*" || cpe.Language != "*" ||
                        cpe.Hardware != "*" || cpe.Other != "*";
                    var start = match.VersionStartIncluding ?? match.VersionStartExcluding;
                    var end = match.VersionEndIncluding ?? match.VersionEndExcluding;
                    var exact = cpe.Version != "*";
                    var lower = NumericVersion(exact ? cpe.Version : start);
                    var upper = exact ? lower : NumericVersion(end);
                    var valid = !(exact && (start != null || end != null)) &&
                        (start == null || lower != null) && (end == null || upper != null) &&
                        (match.VersionStartIncluding == null || match.VersionStartExcluding == null) &&
                        (match.VersionEndIncluding == null || match.VersionEndExcluding == null) &&
                        (lower == null || upper == null || Compare(lower, upper) < 0 ||
                            (Compare(lower, upper) == 0 && match.VersionStartExcluding == null && match.VersionEndExcluding == null));
                    var familyOnly = !qualified && cpe.SoftwareEdition == "*" && cpe.TargetSoftware == "*" && cpe.Version is "-" or "*" &&
                        start == null && end == null;
                    rules.Add(new(cpe.Key, vulnerable, qualified, cpe.SoftwareEdition.ToLowerInvariant(),
                        cpe.TargetSoftware.ToLowerInvariant(), familyOnly, valid,
                        lower, match.VersionStartExcluding != null, upper, match.VersionEndExcluding != null));
                }
                groups.Add(new(node.Operator == "AND", node.Negate, rules));
            }
            alternatives.Add(new(config.Operator == "AND", config.Negate, groups));
        }
        return products.Count > 0 ? new(id, products, alternatives) : null;
    }
}
