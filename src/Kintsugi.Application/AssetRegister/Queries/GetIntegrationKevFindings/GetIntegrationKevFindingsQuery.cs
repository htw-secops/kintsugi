using System.Text.Json.Serialization;
using MediatR;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.VulnerabilitySources;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Application.AssetRegister.Queries.GetIntegrationKevFindings;

/// <summary>Known-exploited findings for an integration caller (<c>GET /api/integration/v1/kev-findings</c>), read by an integration caller.</summary>
public record GetIntegrationKevFindingsQuery : IRequest<IntegrationKevFindingsResponse>;

/// <summary>
/// The answer, snake_case and pinned per property, mirrored by hand on the caller's side (see
/// <c>.claude/rules/hand-mirrored-dtos.md</c>). Vendor-neutral: each finding names its <c>source</c>, so a second scanner adds
/// rows and not fields. <c>synced_at</c> is when the source was last read <em>successfully</em> (a failed sync does not move it), and
/// <c>source_ok</c> is true only when that was within <see cref="FalconSettings.MaxSyncAge"/>, or when Kintsugi's own record of exposures
/// was refreshed within <see cref="GetIntegrationKevFindingsQueryHandler.OwnMaxAge"/>; with it false the
/// rows may be out of date, and a caller must not read an empty list as "nothing open".
/// </summary>
public sealed record IntegrationKevFindingsResponse(
    [property: JsonPropertyName("generated_at")] DateTimeOffset GeneratedAt,
    [property: JsonPropertyName("synced_at")] DateTimeOffset? SyncedAt,
    [property: JsonPropertyName("source_ok")] bool SourceOk,
    [property: JsonPropertyName("findings")] IReadOnlyList<IntegrationKevFinding> Findings);

/// <summary>
/// One open finding. <c>serial</c> is upper-cased and trimmed like host health's, and null when no Kintsugi host matched
/// (then only <c>hostname</c>, as the source names it, identifies the device). <c>found_at</c> is when the source first
/// found it on the device, null for a row synced before that was kept; <c>first_seen_at</c> is only when this server's sync
/// first saw it, so an age rule must use <c>found_at</c>. <c>exprt_rating</c> is the source's own risk word for the CVE (Falcon's
/// ExPRT: CRITICAL, HIGH, MEDIUM, LOW, UNKNOWN), and <c>kev_due_date</c> is CISA's due date for it, a plain calendar date (<c>2026-11-22</c>), not a moment: a collector
/// comparing "now" with a midnight would call a device overdue part-way through the due day itself. It is null whenever vulnerability
/// assessment has not written the CVE row, which is where it comes from, so it is null on a server with that switched off. Both are facts as received, null when
/// unknown, and neither is a fix-by date: the caller works that out. Null means unknown, never "not overdue".
/// </summary>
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
    [property: JsonPropertyName("mismatch")] bool Mismatch)
{
    /// <summary><c>source</c> of a row that comes from Kintsugi's own assessment.</summary>
    public const string KintsugiSource = "kintsugi";

    public const string Open = "open";
    public const string StaleDuplicate = "stale_duplicate";
    public const string Unmatched = "unmatched";
}

public class GetIntegrationKevFindingsQueryHandler : IRequestHandler<GetIntegrationKevFindingsQuery, IntegrationKevFindingsResponse>
{
    private readonly IKevFindingRepository _findings;
    private readonly IFalconSettingsRepository _settings;
    private readonly IHostRepository _hosts;
    private readonly IVulnerabilityRepository _vulnerabilities;
    private readonly IKevExposureRepository _exposures;
    private readonly TimeProvider _time;

    /// <summary>The own record is refreshed every 6 hours; twice that means a run was missed.</summary>
    public static readonly TimeSpan OwnMaxAge = TimeSpan.FromHours(12);

    public GetIntegrationKevFindingsQueryHandler(
        IKevFindingRepository findings, IFalconSettingsRepository settings, IHostRepository hosts,
        IVulnerabilityRepository vulnerabilities, IKevExposureRepository exposures, TimeProvider time)
    {
        _exposures = exposures;
        _vulnerabilities = vulnerabilities;
        _findings = findings;
        _settings = settings;
        _hosts = hosts;
        _time = time;
    }

    public async Task<IntegrationKevFindingsResponse> Handle(GetIntegrationKevFindingsQuery request, CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow();
        var settings = await _settings.GetAsync(cancellationToken);
        var grace = settings?.GraceHours ?? FalconSettings.DefaultGraceHours;
        var falconOk = settings?.IsCurrent(now) == true;

        var rows = await _findings.GetAllReadOnlyAsync(cancellationToken);
        var own = await _exposures.GetAllReadOnlyAsync(cancellationToken);
        var hostIds = rows.Where(r => r.HostId is not null).Select(r => r.HostId!.Value).Concat(own.Select(o => o.HostId)).ToHashSet();
        var hostsById = (await _hosts.GetByIdsAsync(hostIds, cancellationToken)).ToDictionary(h => h.Id);
        var serials = hostsById.ToDictionary(p => p.Key, p => AssetRecord.NormalizeSerial(p.Value.SerialNumber));

        // An empty own record cannot say it ran, so it never vouches for itself: nothing open and "not run" look alike.
        var ownOk = own.Count > 0 && now - own.Max(o => o.LastSeenUtc) <= OwnMaxAge;
        var sourceOk = falconOk || ownOk;

        var dueDates = (await _vulnerabilities.GetVulnerabilitiesByCveIdAsync(rows.Select(r => r.Cve).Concat(own.Select(o => o.Cve)).ToHashSet(), cancellationToken))
            .ToDictionary(v => v.Key, v => v.Value.KevDueDateUtc is { } due ? DateOnly.FromDateTime(due.UtcDateTime) : (DateOnly?)null, StringComparer.OrdinalIgnoreCase);

        var findings = rows
            .Select(f => new IntegrationKevFinding(
                f.Source, f.Cve,
                f.HostId is { } id && serials.TryGetValue(id, out var serial) ? serial : null,
                f.SourceHostname, f.Product, f.InstalledVersion, f.FixedVersion, f.Kb, f.FoundUtc, f.FirstSeenUtc,
                f.ExprtRating, dueDates.GetValueOrDefault(f.Cve),
                f.State switch
                {
                    KevFindingState.Open => IntegrationKevFinding.Open,
                    KevFindingState.StaleDuplicate => IntegrationKevFinding.StaleDuplicate,
                    _ => IntegrationKevFinding.Unmatched,
                },
                falconOk && KevMismatch.IsMismatch(f, grace, now)))
            .Concat(own.Select(o => new IntegrationKevFinding(
                IntegrationKevFinding.KintsugiSource, o.Cve,
                serials.GetValueOrDefault(o.HostId), hostsById.TryGetValue(o.HostId, out var h) ? h.Hostname : null,
                null, null, null, null, o.FirstSeenUtc, o.FirstSeenUtc, null, dueDates.GetValueOrDefault(o.Cve),
                IntegrationKevFinding.Open, false)))
            .OrderBy(f => f.Serial ?? f.Hostname, StringComparer.Ordinal)
            .ThenBy(f => f.Cve, StringComparer.Ordinal)
            .ToList();

        var syncedAt = new[] { settings?.LastSuccessUtc, own.Count > 0 ? own.Max(o => o.LastSeenUtc) : (DateTimeOffset?)null }.Max();
        return new IntegrationKevFindingsResponse(now, syncedAt, sourceOk, findings);
    }
}
