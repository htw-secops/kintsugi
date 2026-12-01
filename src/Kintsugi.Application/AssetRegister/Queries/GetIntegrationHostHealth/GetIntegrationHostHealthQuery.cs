using System.Text.Json.Serialization;
using MediatR;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.Hosts;
using Kintsugi.Application.PatchFailures;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.AssetRegister.Queries.GetIntegrationHostHealth;

/// <summary>Host health for an integration caller (<c>GET /api/integration/v1/host-health</c>, IP-1011).</summary>
/// <param name="HostsPageUrl">This server's Hosts page as the caller reached it (<c>https://…/hosts</c>), for each
/// host's deep link.</param>
public record GetIntegrationHostHealthQuery(string HostsPageUrl) : IRequest<IntegrationHostHealthResponse>;

/// <summary>
/// The answer, in the asset register's documented snake_case shape, pinned per property. Mirrored by hand on the
/// caller's side; nothing checks the two agree.
/// </summary>
public sealed record IntegrationHostHealthResponse(
    [property: JsonPropertyName("generated_at")] DateTimeOffset GeneratedAt,
    [property: JsonPropertyName("hosts")] IReadOnlyList<IntegrationHostHealth> Hosts);

/// <summary>
/// One host's health, keyed by serial (upper-cased and trimmed, as the register keys it). Deliberately less than the
/// Hosts list: no inventory, no assigned person, no application or vulnerability detail — the caller is another
/// system, and what it needs is whether the agent is there and whether the OS is being kept up to date.
/// </summary>
public sealed record IntegrationHostHealth(
    [property: JsonPropertyName("serial")] string Serial,
    [property: JsonPropertyName("hostname")] string Hostname,
    [property: JsonPropertyName("agent_state")] string AgentState,
    [property: JsonPropertyName("agent_version")] string? AgentVersion,
    [property: JsonPropertyName("last_seen")] DateTimeOffset? LastSeen,
    [property: JsonPropertyName("os_update_state")] string OsUpdateState,
    [property: JsonPropertyName("restart_required_since")] DateTimeOffset? RestartRequiredSince,
    [property: JsonPropertyName("last_logged_in_user")] string? LastLoggedInUser,
    [property: JsonPropertyName("disk_encryption")] string DiskEncryption,
    [property: JsonPropertyName("host_url")] string HostUrl)
{
    public const string Active = "active";
    public const string Inactive = "inactive";
    public const string Removed = "removed";

    public const string Ok = "ok";
    public const string Pending = "pending";
    public const string Reboot = "reboot";
    public const string Failing = "failing";
    public const string OldBuild = "old_build";

    /// <summary>An agent silent this long is <see cref="Inactive"/>: installed, not reporting. A week rather than the
    /// Hosts list's three days, because the register reads this as "lost the agent", not "shut for the weekend".</summary>
    public const int InactiveAfterDays = 7;

    /// <summary>
    /// The one rule, pure. <c>os_update_state</c> takes the worst that applies, in this order: a Windows build no longer
    /// serviced (<see cref="OldBuild"/>, which no update fixes), an OS update that ran and failed and nobody has
    /// resolved (<see cref="Failing"/>), updates installed but waiting on a restart (<see cref="Reboot"/>), an update
    /// available or a Windows revision behind the baseline (<see cref="Pending"/>), else <see cref="Ok"/>.
    /// </summary>
    public static IntegrationHostHealth Of(
        Host host, bool osUpdateFailing, IReadOnlyList<WindowsPatchBaseline> baselines, string hostsPageUrl, DateTimeOffset now)
    {
        var serial = AssetRecord.NormalizeSerial(host.SerialNumber);

        var agentState = host.DeletedAtUtc is not null || host.RemovalRequested ? Removed
            : host.LastSeenUtc is null || now - host.LastSeenUtc.Value > TimeSpan.FromDays(InactiveAfterDays) ? Inactive
            : Active;

        var compliance = WindowsPatchCompliance.Of(host.OperatingSystem, host.OperatingSystemVersionId, host.LastSeenUtc, baselines, now);
        // UnsupportedOs also covers an edition past its own end of servicing (24H2 Home and Pro), which has a baseline row
        // and so is not IsNoLongerServiced; that one skips the stale check, so an old build stays old while offline.
        var osUpdateState = WindowsPatchCompliance.IsNoLongerServiced(host.OperatingSystem, host.OperatingSystemVersionId, baselines)
                            || compliance?.State == WindowsPatchCompliance.UnsupportedOs ? OldBuild
            : osUpdateFailing ? Failing
            : host.RestartRequiredSinceUtc is not null ? Reboot
            : host.OperatingSystemUpdateAvailable == true
              || compliance?.State is WindowsPatchCompliance.Due or WindowsPatchCompliance.NonCompliant ? Pending
            : Ok;

        return new IntegrationHostHealth(
            serial,
            host.Hostname,
            agentState,
            host.AgentVersion,
            host.LastSeenUtc,
            osUpdateState,
            host.RestartRequiredSinceUtc,
            host.LastLoggedInUser,
            host.DiskEncryption ?? "unknown",
            $"{hostsPageUrl}?search={Uri.EscapeDataString(serial)}");
    }
}

public class GetIntegrationHostHealthQueryHandler : IRequestHandler<GetIntegrationHostHealthQuery, IntegrationHostHealthResponse>
{
    private readonly IHostRepository _hosts;
    private readonly IPatchFailureRepository _failures;
    private readonly IWindowsPatchBaselineRepository _baselines;

    public GetIntegrationHostHealthQueryHandler(IHostRepository hosts, IPatchFailureRepository failures, IWindowsPatchBaselineRepository baselines)
    {
        _hosts = hosts;
        _failures = failures;
        _baselines = baselines;
    }

    public async Task<IntegrationHostHealthResponse> Handle(GetIntegrationHostHealthQuery request, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var hosts = await _hosts.GetAllIncludingRemovedAsync(cancellationToken);
        var failing = (await _failures.GetAllOutstandingAsync(cancellationToken))
            .Where(f => OperatingSystemUpdateFailure.IsOperatingSystem(f.ApplicationName))
            .Select(f => f.HostId)
            .ToHashSet();
        var baselines = await _baselines.GetAllAsync(cancellationToken);

        // One row per serial: should two rows ever share one (a removal not yet confirmed beside the re-enrolled host),
        // the live one is the answer.
        var rows = hosts
            .OrderBy(h => h.DeletedAtUtc is not null || h.RemovalRequested)
            .ThenByDescending(h => h.LastSeenUtc)
            .DistinctBy(h => AssetRecord.NormalizeSerial(h.SerialNumber))
            .Select(h => IntegrationHostHealth.Of(h, failing.Contains(h.Id), baselines, request.HostsPageUrl, now))
            .OrderBy(h => h.Serial, StringComparer.Ordinal)
            .ToList();

        return new IntegrationHostHealthResponse(now, rows);
    }
}
