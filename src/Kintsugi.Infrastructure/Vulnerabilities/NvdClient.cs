using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Infrastructure.Vulnerabilities;

/// <inheritdoc cref="INvdClient" />
/// <remarks>
/// <para>
/// Two endpoints of the NVD 2.0 API: <c>/rest/json/cves/2.0</c> for the CVEs affecting a CPE name,
/// and <c>/rest/json/cpes/2.0</c> for the dictionary that says whether a vendor and product exist.
/// Both answer anonymously; an API key only raises the rate.
/// </para>
/// <para>
/// <b>The rate limiter is a process-wide singleton and has to be.</b> NVD counts requests per
/// source address across a rolling 30-second window, so pacing held per scope — or per typed
/// client instance — would let the assessment loop and a reviewer's dictionary search each spend
/// the full allowance and collect 403s. See <see cref="NvdRateLimiter"/>, registered as a
/// singleton beside this client for the same reason <c>VantaAccessTokenProvider</c> is.
/// </para>
/// </remarks>
public partial class NvdClient : INvdClient, INvdKevClient
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false
    };

    private const string CveEndpoint = "https://services.nvd.nist.gov/rest/json/cves/2.0";
    private const string CpeEndpoint = "https://services.nvd.nist.gov/rest/json/cpes/2.0";

    /// <summary>NVD's documented ceiling for the CVE API. A page this size means even a very
    /// out-of-date application is usually one request, and never many.</summary>
    private const int CvePageSize = 2000;

    /// <summary>
    /// A hard stop on paging, well above anything a real product produces (the worst case measured
    /// against the live API was 3337 CVEs for Firefox at *any* version, which is not a query this
    /// makes). It exists so a malformed <c>totalResults</c> cannot spin forever, and reaching it is
    /// logged as a warning rather than passing silently — a truncated finding list that presents
    /// as complete is the failure this codebase refuses elsewhere.
    /// </summary>
    private const int MaxCvePages = 20;

    private readonly HttpClient _httpClient;
    private readonly NvdRateLimiter _rateLimiter;
    private readonly NvdSupplementRotation _supplements;
    private readonly ILogger<NvdClient> _logger;

    public NvdClient(HttpClient httpClient, NvdRateLimiter rateLimiter, ILogger<NvdClient> logger)
        : this(httpClient, rateLimiter, logger, new NvdSupplementRotation()) { }

    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    public NvdClient(HttpClient httpClient, NvdRateLimiter rateLimiter, ILogger<NvdClient> logger,
        NvdSupplementRotation supplements)
    {
        _httpClient = httpClient;
        _supplements = supplements;
        // NVD is habitually slow under load and answers a wide query in tens of seconds.
        _httpClient.Timeout = TimeSpan.FromSeconds(120);
        _httpClient.MaxResponseContentBufferSize = 64 * 1024 * 1024;
        _rateLimiter = rateLimiter;
        _logger = logger;
    }

    public async Task<IReadOnlyList<NvdCveRecord>> GetCvesForCpeAsync(string cpeName, string? apiKey, CancellationToken cancellationToken)
    {
        var subject = SplitCpe(cpeName);
        var records = new List<NvdCveRecord>();
        var startIndex = 0;
        int? expected = null;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (var page = 0; page < MaxCvePages; page++)
        {
            var url = $"{CveEndpoint}?cpeName={Uri.EscapeDataString(cpeName)}&isVulnerable&resultsPerPage={CvePageSize}&startIndex={startIndex}";
            var response = await GetAsync<CveResponse>(url, apiKey, cancellationToken);

            if (response?.Vulnerabilities is null || response.StartIndex != startIndex ||
                response.TotalResults is not { } total || total < startIndex + response.Vulnerabilities.Count ||
                (expected.HasValue && expected != total) || (response.Vulnerabilities.Count == 0 && startIndex < total))
            {
                throw new ExternalServiceException("Incomplete NVD page. Keeping the preceding assessment.");
            }

            expected = total;
            foreach (var item in response.Vulnerabilities)
            {
                if (string.IsNullOrWhiteSpace(item?.Cve?.Id) || !seen.Add(item.Cve.Id.Trim()))
                    throw new ExternalServiceException("Missing or duplicate NVD record. Keeping the preceding assessment.");

                if (subject is { } installed && DefinitelyOutsideAffectedVersions(installed, item.Cve.Configurations))
                {
                    continue;
                }

                var record = ToRecord(item.Cve);
                if (subject is { } product && Compile(record.CveId, item.Cve.Configurations) is { } advisory &&
                    advisory.Applies(product.Key, NumericVersion(product.Version), null) == true)
                    record = record with { VersionProven = true, AffectedBeforeVersion = advisory.UpperBound(product.Key) };
                records.Add(record);
            }

            startIndex += response.Vulnerabilities.Count;

            // Paging is not optional here. A three-year-old browser genuinely exceeds one page, and
            // stopping at the first would drop findings for precisely the most out-of-date installs
            // — the ones this whole feature exists to surface.
            if (startIndex == total)
            {
                return records;
            }
        }

        _logger.LogWarning(
            "Stopped paging NVD for {Cpe} after {Pages} pages ({Count} CVEs); the result list may be incomplete",
            cpeName, MaxCvePages, records.Count);

        throw new ExternalServiceException("NVD page limit reached. Keeping the preceding assessment.");
    }

    public async Task<NvdCveRecord?> GetCveAsync(string cveId, string? apiKey, CancellationToken cancellationToken)
    {
        var url = $"{CveEndpoint}?cveId={Uri.EscapeDataString(cveId)}";
        var response = await GetAsync<CveResponse>(url, apiKey, cancellationToken);
        // The score refresh records a successful lookup even when NVD has no record yet.
        // Leave malformed answers retryable and never copy another CVE's score.
        if (response is { TotalResults: 0, Vulnerabilities.Count: 0 }) return null;
        if (response is not { TotalResults: 1, Vulnerabilities: [{ Cve: { Id: { } id } cve }] } ||
            !string.Equals(id.Trim(), cveId, StringComparison.OrdinalIgnoreCase))
            throw new ExternalServiceException("Invalid NVD response for the requested CVE.");
        return ToRecord(cve);
    }

    public async Task<bool> CpeExistsAsync(string cpeMatchString, string? apiKey, CancellationToken cancellationToken)
    {
        var url = $"{CpeEndpoint}?cpeMatchString={Uri.EscapeDataString(cpeMatchString)}&resultsPerPage=1";
        var response = await GetAsync<CpeResponse>(url, apiKey, cancellationToken);
        return response is { TotalResults: > 0 };
    }

    public async Task<IReadOnlyList<CpeCandidate>> SearchCpeDictionaryAsync(string keyword, string? apiKey, CancellationToken cancellationToken)
    {
        // A single page is enough to rank candidates: the dictionary holds one entry per released
        // version, so a well-known product contributes hundreds of entries that all collapse to the
        // same triple, and anything not represented in the first page was never a serious answer.
        var url = $"{CpeEndpoint}?keywordSearch={Uri.EscapeDataString(keyword)}&resultsPerPage=500";
        var response = await GetAsync<CpeResponse>(url, apiKey, cancellationToken);

        if (response?.Products is null)
        {
            return Array.Empty<CpeCandidate>();
        }

        var candidates = new Dictionary<string, (string Part, string Vendor, string Product, string? Title, int Count)>();

        foreach (var product in response.Products)
        {
            var name = product.Cpe?.CpeName;
            if (string.IsNullOrWhiteSpace(name) || product.Cpe!.Deprecated)
            {
                // A deprecated entry names a product NVD has superseded; offering it to a reviewer
                // would map the fleet onto a CPE that new CVEs are no longer filed against.
                continue;
            }

            var parts = SplitCpe(name);
            if (parts is null)
            {
                continue;
            }

            var (part, vendor, prod, _) = parts.Value.Key;
            var key = $"{part}:{vendor}:{prod}";
            var title = product.Cpe.Titles?.FirstOrDefault(t => t.Lang == "en")?.Title;

            if (candidates.TryGetValue(key, out var existing))
            {
                candidates[key] = (part, vendor, prod, existing.Title ?? title, existing.Count + 1);
            }
            else
            {
                candidates[key] = (part, vendor, prod, title, 1);
            }
        }

        return candidates.Values
            .OrderByDescending(c => c.Count)
            .Select(c => new CpeCandidate(c.Part, c.Vendor, c.Product, c.Title, c.Count))
            .ToList();
    }

    private async Task<T?> GetAsync<T>(string url, string? apiKey, CancellationToken cancellationToken)
    {
        var hasKey = !string.IsNullOrWhiteSpace(apiKey);
        await _rateLimiter.WaitAsync(hasKey, cancellationToken);

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (hasKey)
        {
            // Attached per request rather than to DefaultRequestHeaders — the same rule the GitHub
            // and Vanta clients follow, and for the same reason: a typed client outlives one call,
            // and the key is editable on the settings page while this is running.
            request.Headers.Add("apiKey", apiKey);
        }

        try
        {
            using var response = await _httpClient.SendAsync(request, cancellationToken);

            if (response.StatusCode == HttpStatusCode.Forbidden || response.StatusCode == (HttpStatusCode)429)
            {
                // NVD answers an exceeded rate with 403 rather than 429, which is easy to misread
                // as an authentication failure and is worth naming as what it is.
                throw new ExternalServiceException(
                    "NVD refused the request for exceeding its rate limit. An API key raises the limit from 5 to 50 requests per 30 seconds.");
            }

            if (response.StatusCode != HttpStatusCode.OK)
            {
                throw new ExternalServiceException($"NVD answered {(int)response.StatusCode} {response.ReasonPhrase}.");
            }

            return await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw new ExternalServiceException($"Could not reach NVD: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Pulls the part, vendor and product out of a CPE 2.3 formatted string, honouring backslash
    /// escapes — a product token legitimately contains an escaped colon, and splitting naively
    /// would read the tail of one component as the head of the next.
    /// </summary>
    private readonly record struct Cpe(string Part, string Vendor, string Product, string Version,
        string Update, string Edition, string Language, string SoftwareEdition, string TargetSoftware,
        string Hardware, string Other)
    {
        public KevProduct Key => new(Part.ToLowerInvariant(), Vendor.ToLowerInvariant(), Product.ToLowerInvariant());
    }

    private static Cpe? SplitCpe(string cpeName)
    {
        var components = new List<string>();
        var current = new System.Text.StringBuilder();
        var escaped = false;

        foreach (var c in cpeName)
        {
            if (escaped)
            {
                current.Append(c);
                escaped = false;
            }
            else if (c == '\\')
            {
                escaped = true;
            }
            else if (c == ':')
            {
                components.Add(current.ToString());
                current.Clear();
            }
            else
            {
                current.Append(c);
            }
        }

        components.Add(current.ToString());

        // cpe:2.3:<part>:<vendor>:<product>:...
        return !escaped && components.Count == 13 && components[0] == "cpe" && components[1] == "2.3"
            ? new Cpe(components[2], components[3], components[4], components[5], components[6], components[7],
                components[8], components[9], components[10], components[11], components[12]) : null;
    }

    // NVD results can contain wildcard product entries whose bounds rule out
    // this version. This is a proof of exclusion only. A positive alternative, a negation, unrecognised
    // structure or version syntax, or no exact product evidence leaves the candidate in place. Environmental
    // prerequisites (vulnerable=false) never define the affected version of this product.
    private static bool DefinitelyOutsideAffectedVersions(Cpe installed, IReadOnlyList<Configuration>? configurations)
    {
        if (configurations is not { Count: > 0 } || NumericVersion(installed.Version) is not { } version)
            return false;

        var seenProduct = false;
        foreach (var config in configurations)
        {
            if (config is not { Negate: false, Nodes.Count: > 0 }) return false;
            foreach (var node in config.Nodes)
            {
                if (node is not { Negate: false, CpeMatch.Count: > 0 }) return false;
                foreach (var match in node.CpeMatch)
                {
                    if (match?.Vulnerable is null) return false;
                    if (match.Vulnerable == false) continue;
                    if (match.Criteria is null || SplitCpe(match.Criteria) is not { } affected) return false;
                    if (Wildcard(affected.Part) || Wildcard(affected.Vendor) || Wildcard(affected.Product)) return false;
                    if (!string.Equals(affected.Part, installed.Part, StringComparison.OrdinalIgnoreCase) ||
                        !string.Equals(affected.Vendor, installed.Vendor, StringComparison.OrdinalIgnoreCase) ||
                        !string.Equals(affected.Product, installed.Product, StringComparison.OrdinalIgnoreCase)) continue;

                    seenProduct = true;
                    if (!Outside(version, affected.Version, match)) return false;
                }
            }
        }

        return seenProduct;
    }

    private static bool Wildcard(string value) => value.Length == 0 || value.Contains('*') || value.Contains('?');

    private static bool Outside(uint[] installed, string exact, Criterion rule)
    {
        // Don't infer an order for prereleases, distro suffixes or vendor release channels.
        if (exact != "*")
        {
            return NumericVersion(exact) is { } target && Compare(installed, target) != 0;
        }

        if ((rule.VersionStartIncluding != null && rule.VersionStartExcluding != null) ||
            (rule.VersionEndIncluding != null && rule.VersionEndExcluding != null)) return false;

        var start = rule.VersionStartIncluding ?? rule.VersionStartExcluding;
        var end = rule.VersionEndIncluding ?? rule.VersionEndExcluding;
        var lower = NumericVersion(start);
        var upper = NumericVersion(end);
        if ((start != null && lower == null) || (end != null && upper == null) ||
            (lower != null && upper != null && Compare(lower, upper) > 0)) return false;

        if (lower != null)
        {
            var order = Compare(installed, lower);
            if (order < 0 || (order == 0 && rule.VersionStartExcluding != null)) return true;
        }
        if (upper != null)
        {
            var order = Compare(installed, upper);
            if (order > 0 || (order == 0 && rule.VersionEndExcluding != null)) return true;
        }
        return false;
    }

    private static uint[]? NumericVersion(string? value)
    {
        if (string.IsNullOrEmpty(value)) return null;
        var parts = value.Split('.');
        var result = new uint[parts.Length];
        for (var i = 0; i < parts.Length; i++)
        {
            if (!uint.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out result[i])) return null;
        }
        return result;
    }

    private static int Compare(uint[] a, uint[] b)
    {
        for (var i = 0; i < Math.Max(a.Length, b.Length); i++)
        {
            var order = (i < a.Length ? a[i] : 0).CompareTo(i < b.Length ? b[i] : 0);
            if (order != 0) return order;
        }
        return 0;
    }

    private static NvdCveRecord ToRecord(CveItem cve)
    {
        var description = cve.Descriptions?.FirstOrDefault(d => d.Lang == "en")?.Value
            ?? cve.Descriptions?.FirstOrDefault()?.Value;

        var metric = SelectMetric(cve.Metrics);

        return new NvdCveRecord(
            cve.Id!.Trim().ToUpperInvariant(),
            description,
            metric?.CvssData?.BaseScore,
            metric?.CvssData?.VectorString,
            // v3.x and v4 carry the band inside cvssData; v2 carries it on the enclosing element.
            metric?.CvssData?.BaseSeverity ?? metric?.BaseSeverity,
            metric?.CvssData?.Version,
            ParseTimestamp(cve.Published),
            ParseTimestamp(cve.LastModified),
            ActionableReferences(cve.References));
    }

    private static readonly string[] ActionableTags = ["Mitigation", "Vendor Advisory", "Patch"];

    /// <summary>
    /// The links an administrator can act on: https only (a link is only ever displayed and opened by a person, and a
    /// plain-http one is not worth sending them to), tagged Mitigation, Vendor Advisory or Patch, deduplicated, at most
    /// <see cref="Vulnerability.MaxReferences"/>. Only the tags that qualified it are kept.
    /// </summary>
    private static IReadOnlyList<NvdReference> ActionableReferences(IReadOnlyList<CveReference>? references)
    {
        var result = new List<NvdReference>();
        foreach (var reference in references ?? [])
        {
            if (!Uri.TryCreate(reference.Url?.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps
                || result.Any(r => r.Url == uri.AbsoluteUri))
            {
                continue;
            }

            var tags = (reference.Tags ?? []).Where(t => ActionableTags.Contains(t, StringComparer.OrdinalIgnoreCase)).Distinct().ToList();
            if (tags.Count == 0)
            {
                continue;
            }

            result.Add(new NvdReference(uri.AbsoluteUri, tags));
            if (result.Count == Vulnerability.MaxReferences)
            {
                break;
            }
        }

        return result;
    }

    /// <summary>
    /// Picks the score to keep. Newest CVSS revision first, because that is the one NVD itself
    /// leads with, and within a revision the "Primary" entry — NVD's own analysis — ahead of a
    /// secondary one supplied by the reporting party.
    /// </summary>
    private static CvssMetric? SelectMetric(CveMetrics? metrics)
    {
        if (metrics is null)
        {
            return null;
        }

        foreach (var candidates in new[] { metrics.CvssMetricV40, metrics.CvssMetricV31, metrics.CvssMetricV30, metrics.CvssMetricV2 })
        {
            if (candidates is null || candidates.Count == 0)
            {
                continue;
            }

            return candidates.FirstOrDefault(m => m.Type == "Primary") ?? candidates[0];
        }

        return null;
    }

    /// <summary>NVD stamps these without a zone offset (e.g. <c>2024-09-17T13:15:04.423</c>) and
    /// documents them as UTC, so they are read as UTC rather than as the server's local time.</summary>
    private static DateTimeOffset? ParseTimestamp(string? value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
            ? parsed
            : null;

    private record CveResponse(
        [property: JsonPropertyName("totalResults")] int? TotalResults,
        [property: JsonPropertyName("resultsPerPage")] int ResultsPerPage,
        [property: JsonPropertyName("startIndex")] int? StartIndex,
        [property: JsonPropertyName("vulnerabilities")] IReadOnlyList<CveWrapper>? Vulnerabilities);

    private record CveWrapper([property: JsonPropertyName("cve")] CveItem? Cve);

    private record CveItem(
        [property: JsonPropertyName("id")] string? Id,
        [property: JsonPropertyName("published")] string? Published,
        [property: JsonPropertyName("lastModified")] string? LastModified,
        [property: JsonPropertyName("descriptions")] IReadOnlyList<LocalizedText>? Descriptions,
        [property: JsonPropertyName("metrics")] CveMetrics? Metrics,
        [property: JsonPropertyName("references")] IReadOnlyList<CveReference>? References,
        [property: JsonPropertyName("configurations")] IReadOnlyList<Configuration>? Configurations);

    private record Configuration(bool Negate, IReadOnlyList<Node>? Nodes, string? Operator);
    private record Node(bool Negate, IReadOnlyList<Criterion>? CpeMatch, string? Operator);
    private record Criterion(bool? Vulnerable, string? Criteria, string? VersionStartIncluding,
        string? VersionStartExcluding, string? VersionEndIncluding, string? VersionEndExcluding);

    private record CveReference(
        [property: JsonPropertyName("url")] string? Url,
        [property: JsonPropertyName("tags")] IReadOnlyList<string>? Tags);

    private record LocalizedText(
        [property: JsonPropertyName("lang")] string? Lang,
        [property: JsonPropertyName("value")] string? Value);

    private record CveMetrics(
        [property: JsonPropertyName("cvssMetricV40")] IReadOnlyList<CvssMetric>? CvssMetricV40,
        [property: JsonPropertyName("cvssMetricV31")] IReadOnlyList<CvssMetric>? CvssMetricV31,
        [property: JsonPropertyName("cvssMetricV30")] IReadOnlyList<CvssMetric>? CvssMetricV30,
        [property: JsonPropertyName("cvssMetricV2")] IReadOnlyList<CvssMetric>? CvssMetricV2);

    private record CvssMetric(
        [property: JsonPropertyName("type")] string? Type,
        [property: JsonPropertyName("baseSeverity")] string? BaseSeverity,
        [property: JsonPropertyName("cvssData")] CvssData? CvssData);

    private record CvssData(
        [property: JsonPropertyName("version")] string? Version,
        [property: JsonPropertyName("vectorString")] string? VectorString,
        [property: JsonPropertyName("baseScore")] double? BaseScore,
        [property: JsonPropertyName("baseSeverity")] string? BaseSeverity);

    private record CpeResponse(
        [property: JsonPropertyName("totalResults")] int TotalResults,
        [property: JsonPropertyName("products")] IReadOnlyList<CpeProduct>? Products);

    private record CpeProduct([property: JsonPropertyName("cpe")] CpeItem? Cpe);

    private record CpeItem(
        [property: JsonPropertyName("cpeName")] string? CpeName,
        [property: JsonPropertyName("deprecated")] bool Deprecated,
        [property: JsonPropertyName("titles")] IReadOnlyList<CpeTitle>? Titles);

    private record CpeTitle(
        [property: JsonPropertyName("title")] string? Title,
        [property: JsonPropertyName("lang")] string? Lang);
}
