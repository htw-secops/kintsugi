using System.Text.Json;
using System.Text.Json.Serialization;
using Kintsugi.Domain.Entities;
using MediatR;
using Kintsugi.Application.Common.Interfaces;

namespace Kintsugi.Application.AssetRegister.Queries.GetIntegrationKevFindings;

/// <summary>Known-exploited findings for an integration caller (<c>GET /api/integration/v1/kev-findings</c>).</summary>
public record GetIntegrationKevFindingsQuery : IRequest<IntegrationKevFindingsResponse>;

/// <summary>Only a committed native assessment can certify a zero. All dates use UTC.</summary>
public sealed record IntegrationKevFindingsResponse(
    [property: JsonPropertyName("generated_at")] DateTimeOffset GeneratedAt,
    [property: JsonPropertyName("synced_at")] DateTimeOffset? SyncedAt,
    [property: JsonPropertyName("valid_until")] DateTimeOffset? ValidUntil,
    [property: JsonPropertyName("source_ok")] bool SourceOk,
    [property: JsonPropertyName("findings")] IReadOnlyList<IntegrationKevFinding> Findings,
    [property: JsonIgnore] KevCoverage? Coverage = null)
{
    private static readonly JsonSerializerOptions Wire = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    [JsonPropertyName("coverage")]
    public JsonElement? CoverageDetails => Coverage == null ? null : JsonSerializer.SerializeToElement(Coverage, Wire);

    [JsonPropertyName("partial")]
    public bool Partial => !SourceOk || Coverage?.Partial != false;

    [JsonPropertyName("assessment_version")]
    public string? AssessmentVersion => Coverage?.AssessmentVersion;

    [JsonPropertyName("source")]
    public string Source => IntegrationKevFinding.KintsugiSource;
}

/// <summary>One open native detection. found_at is the first observation of the current exposure.
/// The catalogue due date is metadata only. Preserve the existing integration wire shape.</summary>
public sealed record IntegrationKevFinding(
    [property: JsonPropertyName("source")] string Source,
    [property: JsonPropertyName("cve")] string Cve,
    [property: JsonPropertyName("serial")] string? Serial,
    [property: JsonPropertyName("hostname")] string? Hostname,
    [property: JsonPropertyName("product")] string? Product,
    [property: JsonPropertyName("installed_version")] string? InstalledVersion,
    [property: JsonPropertyName("fixed_version")] string? FixedVersion,
    [property: JsonPropertyName("kb")] string? Kb,
    [property: JsonPropertyName("found_at")] DateTimeOffset? FoundAt,
    [property: JsonPropertyName("first_seen_at")] DateTimeOffset FirstSeenAt,
    [property: JsonPropertyName("exprt_rating")] string? ExprtRating,
    [property: JsonPropertyName("kev_due_date")] DateOnly? KevDueDate,
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("mismatch")] bool Mismatch,
    [property: JsonPropertyName("asset_status")] string? AssetStatus,
    [property: JsonPropertyName("last_seen_at")] DateTimeOffset? LastSeenAt,
    [property: JsonPropertyName("cvss_vector")] string? CvssVector,
    [property: JsonPropertyName("evidence_source")] string? EvidenceSource = null)
{
    /// <summary><c>source</c> of a row that comes from Kintsugi's own assessment.</summary>
    public const string KintsugiSource = "kintsugi";

    public const string Open = "open";
}

public sealed class GetIntegrationKevFindingsQueryHandler(IKevExposureRepository exposures, TimeProvider time)
    : IRequestHandler<GetIntegrationKevFindingsQuery, IntegrationKevFindingsResponse>
{
    public async Task<IntegrationKevFindingsResponse> Handle(GetIntegrationKevFindingsQuery request, CancellationToken cancellationToken)
    {
        var reading = await exposures.ReadAsync(cancellationToken);
        var now = time.GetUtcNow();
        if (reading == null || !reading.IsCurrent(now))
            return new(now, reading?.Refresh.SyncedAtUtc, reading?.Refresh.ValidUntilUtc, false, [], reading?.Refresh.Coverage);

        var findings = reading.Managed().Concat(reading.Findings.Where(f => string.IsNullOrWhiteSpace(f.Serial)))
            .OrderBy(f => f.Serial ?? f.Hostname, StringComparer.Ordinal)
            .ThenBy(f => f.Cve, StringComparer.Ordinal)
            .Select(f => new IntegrationKevFinding(IntegrationKevFinding.KintsugiSource, f.Cve,
                f.Serial, f.Hostname, f.Product, string.IsNullOrWhiteSpace(f.Version) ? null : f.Version, f.FixedVersion, f.Kb, f.FoundAt, f.FoundAt,
                null, f.CatalogueDueDate, IntegrationKevFinding.Open, false, f.AssetStatus, f.LastSeenUtc, f.CvssVector, f.EvidenceSource))
            .ToList();
        return new(now, reading.Refresh.SyncedAtUtc, reading.Refresh.ValidUntilUtc, true, findings, reading.Refresh.Coverage);
    }
}
