using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Infrastructure.Vulnerabilities;

/// <inheritdoc cref="IOsvClient" />
/// <remarks>
/// No API key and no documented rate limit, which makes this the cheap half of the assessment
/// compared with NVD's 5 requests per 30 seconds — one batch call covers hundreds of packages. It
/// is deliberately not put behind <see cref="NvdRateLimiter"/>: that limiter exists for NVD's
/// per-address window, and sharing it would make OSV wait out a limit that does not apply to it.
/// </remarks>
public class OsvClient : IOsvClient
{
    private const string QueryBatchUrl = "https://api.osv.dev/v1/querybatch";
    private const string VulnUrl = "https://api.osv.dev/v1/vulns/";

    /// <summary>
    /// How many packages go in one batch. OSV documents a ceiling of 1000; this is well under it
    /// because the response carries every matching identifier for every query, and a few hundred
    /// out-of-date packages produce a large document.
    /// </summary>
    public const int MaxBatchSize = 200;

    private const int MaxPages = 20;
    private static readonly JsonSerializerOptions JsonOptions = new() { AllowDuplicateProperties = false };
    private readonly HttpClient _httpClient;
    private readonly ILogger<OsvClient> _logger;

    public OsvClient(HttpClient httpClient, ILogger<OsvClient> logger)
    {
        _httpClient = httpClient;
        _httpClient.Timeout = TimeSpan.FromSeconds(120);
        _logger = logger;
    }

    public async Task<IReadOnlyList<OsvQueryResult>> QueryBatchAsync(
        IReadOnlyList<OsvPackageQuery> queries, CancellationToken cancellationToken)
    {
        if (queries.Count > MaxBatchSize)
            throw new ArgumentException($"At most {MaxBatchSize} queries may be batched.", nameof(queries));

        // Tokens belong to individual queries. Keep their original positions when only a
        // subset needs another page, and never expose a prefix of a failed result as complete.
        var answers = new OsvQueryResult[queries.Count];
        var pending = queries.Select((query, index) => new PendingQuery(query, index)).ToList();
        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            IReadOnlyList<JsonElement> page;
            try
            {
                page = await QueryPageAsync(pending, cancellationToken);
            }
            catch (ExternalServiceException ex) when (pending[0].Token is not null)
            {
                // A failed continuation doesn't invalidate completed queries on the first page.
                foreach (var item in pending)
                    answers[item.Index] = new OsvQueryResult(item.Query, [], Error: ex.Message);
                break;
            }

            var next = new List<PendingQuery>();
            foreach (var (item, result) in pending.Zip(page))
            {
                if (!item.TryAppend(result))
                    answers[item.Index] = new OsvQueryResult(item.Query, [], Error: "Incomplete or invalid OSV package result.");
                else if (item.Token is not null)
                    next.Add(item);
                else
                    answers[item.Index] = new OsvQueryResult(item.Query, item.Ids.ToArray(), item.ModifiedUtc);
            }
            pending = next;
        }

        return answers;
    }

    private async Task<IReadOnlyList<JsonElement>> QueryPageAsync(
        List<PendingQuery> pending, CancellationToken cancellationToken)
    {
        var payload = new BatchRequest(pending.Select(p =>
            new BatchQuery(new BatchPackage(p.Query.Name, p.Query.Ecosystem), p.Query.Version, p.Token)).ToList());

        try
        {
            using var message = await _httpClient.PostAsJsonAsync(QueryBatchUrl, payload, cancellationToken);
            if (message.StatusCode != HttpStatusCode.OK)
            {
                // OSV rejects an unsupported ecosystem with a 400. Keep its explanation for
                // the administrator, but reject partial HTTP responses too.
                var body = await message.Content.ReadAsStringAsync(cancellationToken);
                throw new ExternalServiceException($"OSV answered {(int)message.StatusCode}: {Summarize(body)}");
            }

            var response = await message.Content.ReadFromJsonAsync<BatchResponse>(JsonOptions, cancellationToken);
            // Positional answers cannot be assigned to any package if the counts differ.
            if (response?.Results is not { } results || results.Count != pending.Count)
                throw new ExternalServiceException("OSV did not return one result per package query.");

            return results;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException && !cancellationToken.IsCancellationRequested)
        {
            throw new ExternalServiceException($"Could not read the OSV batch response: {ex.Message}", ex);
        }
    }

    private sealed class PendingQuery(OsvPackageQuery query, int index)
    {
        public OsvPackageQuery Query { get; } = query;
        public int Index { get; } = index;
        public HashSet<string> Ids { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, DateTimeOffset> ModifiedUtc { get; } = new(StringComparer.OrdinalIgnoreCase);
        public string? Token { get; private set; }
        private readonly HashSet<string> _tokens = new(StringComparer.Ordinal);

        public bool TryAppend(JsonElement result)
        {
            // OSV uses {} for no matches. An error object, explicit null, misspelled field or
            // unknown paging directive must never be interpreted as that legitimate empty result.
            if (result.ValueKind != JsonValueKind.Object ||
                result.EnumerateObject().Any(p => p.Name is not ("vulns" or "next_page_token" or "nextPageToken")))
                return false;

            var snake = result.TryGetProperty("next_page_token", out var token);
            var camel = result.TryGetProperty("nextPageToken", out var camelToken);
            if (snake && camel) return false;
            if (camel) token = camelToken;
            if ((snake || camel) && token.ValueKind != JsonValueKind.String) return false;
            var next = snake || camel ? token.GetString() : null;
            if (next == "") next = null;

            if (result.TryGetProperty("vulns", out var vulns))
            {
                if (vulns.ValueKind != JsonValueKind.Array) return false;
                foreach (var vuln in vulns.EnumerateArray())
                {
                    if (vuln.ValueKind != JsonValueKind.Object || vuln.TryGetProperty("error", out _)
                        || vuln.TryGetProperty("withdrawn", out _) || !vuln.TryGetProperty("id", out var raw)
                        || raw.ValueKind != JsonValueKind.String || raw.GetString() is not { } id
                        || !OsvAdvisory.IsValidIdentifier(id, Query.Ecosystem) || !Ids.Add(id))
                        return false;

                    if (vuln.TryGetProperty("modified", out var modified))
                    {
                        if (!TryReadRevision(modified, out var time))
                            return false;
                        ModifiedUtc.Add(id, time);
                    }
                }
            }

            if ((Token is not null || next is not null)
                && (vulns.ValueKind != JsonValueKind.Array || vulns.GetArrayLength() == 0))
                return false;
            if (next is not null && (string.IsNullOrWhiteSpace(next) || !_tokens.Add(next) || _tokens.Count >= MaxPages))
                return false;

            Token = next;
            return true;
        }
    }

    public async Task<OsvAdvisoryRecord> GetAdvisoryAsync(string osvId, CancellationToken cancellationToken)
    {
        if (!OsvAdvisory.IsValidIdentifier(osvId))
            throw new ExternalServiceException("Invalid OSV advisory identifier.");

        VulnRecord? record;
        try
        {
            using var message = await _httpClient.GetAsync(VulnUrl + Uri.EscapeDataString(osvId), cancellationToken);
            if (message.StatusCode != HttpStatusCode.OK)
                throw new ExternalServiceException($"OSV answered {(int)message.StatusCode} for {osvId}.");

            record = await message.Content.ReadFromJsonAsync<VulnRecord>(JsonOptions, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException && !cancellationToken.IsCancellationRequested)
        {
            throw new ExternalServiceException($"Could not read OSV record {osvId}: {ex.Message}", ex);
        }

        // /v1/vulns/{id} must return a complete record in one response. A paging
        // directive here would make the list of affected packages unsafe to use.
        if (record is null || !string.Equals(record.Id, osvId, StringComparison.Ordinal)
            || record.Withdrawn.ValueKind != JsonValueKind.Undefined || record.Error.ValueKind != JsonValueKind.Undefined
            || record.NextPageToken.ValueKind != JsonValueKind.Undefined || record.CamelToken.ValueKind != JsonValueKind.Undefined
            || record.Truncated.ValueKind != JsonValueKind.Undefined)
            throw new ExternalServiceException($"Missing, withdrawn or mismatched OSV record for {osvId}.");

        DateTimeOffset? modified = null;
        if (record.Modified.ValueKind != JsonValueKind.Undefined)
        {
            if (!TryReadRevision(record.Modified, out var revision))
                throw new ExternalServiceException($"Invalid OSV revision for {osvId}.");
            modified = revision;
        }

        var cves = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (OsvAdvisory.CveFromIdentifier(osvId) is { } direct) cves.Add(direct);
        foreach (var field in new[] { record.Upstream, record.Aliases })
        {
            if (field.ValueKind == JsonValueKind.Undefined) continue;
            if (field.ValueKind != JsonValueKind.Array)
                throw new ExternalServiceException($"Invalid OSV references for {osvId}.");

            foreach (var value in field.EnumerateArray())
            {
                if (value.ValueKind != JsonValueKind.String || value.GetString() is not { } id
                    || !OsvAdvisory.IsValidIdentifier(id))
                    throw new ExternalServiceException($"Invalid OSV reference for {osvId}.");

                if (OsvAdvisory.CveFromIdentifier(id) is { } cve) cves.Add(cve);
            }
        }

        if (cves.Count == 0)
        {
            // A distribution-only advisory may acquire a CVE later. It gives us no evidence
            // that an earlier match was fixed and cannot be cached as a permanent negative.
            _logger.LogDebug("OSV record {OsvId} names no CVE", osvId);
            throw new ExternalServiceException($"OSV record {osvId} names no CVE.");
        }

        // A notice-wide score cannot be attributed to each individual CVE. Only retain a
        // vector that fits the cache and vulnerability columns and belongs to one CVE.
        var vector = cves.Count == 1 ? record.Severity?
            .FirstOrDefault(s => s?.Type?.StartsWith("CVSS", StringComparison.OrdinalIgnoreCase) == true
                && s.Score is { Length: <= 255 } score && !score.Any(char.IsControl)
                && score.StartsWith("CVSS:", StringComparison.OrdinalIgnoreCase))?.Score : null;

        // An alias, a notice-wide affected list or a generic upstream CVE cannot describe
        // the scope of an individual Ubuntu fix. Keep unsupported scope distinct from an
        // empty set, even when this record can still supply a score for a direct hit.
        var evidence = modified is not null && cves.Count == 1 && osvId.StartsWith("UBUNTU-CVE-", StringComparison.Ordinal)
            ? OsvUbuntuEvidence.Parse(record.Affected) : null;
        return new OsvAdvisoryRecord(cves.ToArray(), vector, modified, evidence);
    }

    private static bool TryReadRevision(JsonElement element, out DateTimeOffset value)
    {
        value = default;
        return element.ValueKind == JsonValueKind.String && element.GetString() is { Length: >= 20 } text
            && text[10] == 'T' && (text.EndsWith('Z') || text[^6] is '+' or '-')
            && element.TryGetDateTimeOffset(out value) && value > default(DateTimeOffset) && value <= DateTimeOffset.UtcNow;
    }

    /// <summary>Keeps an error body short enough to sit in a table cell and a log line.</summary>
    private static string Summarize(string body) =>
        body.Length <= 200 ? body.Trim() : body[..200].Trim() + "…";

    private record BatchRequest([property: JsonPropertyName("queries")] IReadOnlyList<BatchQuery> Queries);

    private record BatchQuery(
        [property: JsonPropertyName("package")] BatchPackage Package,
        [property: JsonPropertyName("version")] string Version,
        [property: JsonPropertyName("page_token"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Token);

    private record BatchPackage(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("ecosystem")] string Ecosystem);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private record BatchResponse([property: JsonPropertyName("results")] IReadOnlyList<JsonElement>? Results);

    private record VulnRecord(
        [property: JsonPropertyName("id")] string? Id,
        [property: JsonPropertyName("aliases")] JsonElement Aliases,
        [property: JsonPropertyName("upstream")] JsonElement Upstream,
        [property: JsonPropertyName("modified")] JsonElement Modified,
        [property: JsonPropertyName("withdrawn")] JsonElement Withdrawn,
        [property: JsonPropertyName("error")] JsonElement Error,
        [property: JsonPropertyName("next_page_token")] JsonElement NextPageToken,
        [property: JsonPropertyName("nextPageToken")] JsonElement CamelToken,
        [property: JsonPropertyName("truncated")] JsonElement Truncated,
        [property: JsonPropertyName("affected")] JsonElement Affected,
        [property: JsonPropertyName("severity")] IReadOnlyList<OsvSeverity?>? Severity);

    private record OsvSeverity(
        [property: JsonPropertyName("type")] string? Type,
        [property: JsonPropertyName("score")] string? Score);
}
