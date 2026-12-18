using System.Collections.Frozen;
using Kintsugi.Application.Common.Exceptions;

namespace Kintsugi.Infrastructure.Vulnerabilities;

public readonly record struct KevProduct(string Part, string Vendor, string Product, string? SoftwareEdition = null);

public interface INvdKevClient
{
    Task<INvdKevIndex> ReadKevAsync(string? apiKey, CancellationToken cancellationToken);
}

public interface INvdKevIndex
{
    IReadOnlyDictionary<string, DateTimeOffset?> Published { get; }
    IReadOnlySet<string> Unresolved { get; }
    IReadOnlyDictionary<string, bool?> Evaluate(KevProduct product, string version, string? platform);
}

/// <summary>
/// Download the public KEV subset once. A version-specific virtualMatchString omits some bounded
/// wildcard CPEs, even for widely used browsers. Never send the installed inventory to this endpoint.
/// Only the current CISA catalogue decides which entries actually count as KEVs.
/// </summary>
public partial class NvdClient
{
    public async Task<INvdKevIndex> ReadKevAsync(string? apiKey, CancellationToken cancellationToken)
    {
        var published = new Dictionary<string, DateTimeOffset?>(StringComparer.OrdinalIgnoreCase);
        var unresolved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var index = new Dictionary<KevProduct, List<Advisory>>();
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
                if (item?.Cve is not { Id: { } id } cve ||
                    !System.Text.RegularExpressions.Regex.IsMatch(id, @"\ACVE-[0-9]{4}-[0-9]{4,}\z") ||
                    !published.TryAdd(id, ParseTimestamp(cve.Published)))
                    throw new ExternalServiceException("Invalid or repeated NVD KEV identifier.");

                var advisory = Compile(id, cve.Configurations);
                if (advisory == null)
                {
                    unresolved.Add(id);
                    continue;
                }
                foreach (var product in advisory.Products)
                {
                    if (!index.TryGetValue(product, out var list)) index.Add(product, list = []);
                    list.Add(advisory);
                }
            }
            if (published.Count == total)
                return new KevIndex(published.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase),
                    unresolved.ToFrozenSet(StringComparer.OrdinalIgnoreCase), index.ToFrozenDictionary());
        }
        throw new ExternalServiceException("NVD KEV page limit reached.");
    }

    private sealed record KevIndex(IReadOnlyDictionary<string, DateTimeOffset?> Published,
        IReadOnlySet<string> Unresolved, FrozenDictionary<KevProduct, List<Advisory>> ByProduct) : INvdKevIndex
    {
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
