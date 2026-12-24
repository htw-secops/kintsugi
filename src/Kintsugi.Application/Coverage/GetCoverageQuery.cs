using MediatR;
using Kintsugi.Application.Autonomy;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.SnipeIt.Commands.SyncSnipeItAssets;
using Kintsugi.Application.UpgradePaths;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Application.Coverage;

/// <summary>The Autonomy page's Coverage panel (IP-1320): five numbers, each with the list behind it.</summary>
public record GetCoverageQuery : IRequest<CoverageDto>;

/// <summary>
/// Each count runs over the same set its list does. Unlike the rest of the Autonomy page this counts servers in the two
/// CrowdStrike numbers ("all devices should be in both"); the Snipe-IT ones are end-user devices only, because servers are VMs
/// Snipe does not hold. See "Coverage: CrowdStrike and Snipe-IT against Kintsugi" in src/CLAUDE.md.
/// </summary>
public class GetCoverageQueryHandler : IRequestHandler<GetCoverageQuery, CoverageDto>
{
    /// <summary>A CrowdStrike device counts as present only if CrowdStrike saw it this recently.</summary>
    public static readonly TimeSpan CrowdStrikeWindow = TimeSpan.FromDays(14);

    /// <summary>A retired PC counts as "still online" if it checked in to Kintsugi this recently.</summary>
    public static readonly TimeSpan OnlineWindow = TimeSpan.FromDays(7);

    private readonly IHostRepository _hosts;
    private readonly ISecurityAgentRepository _agents;
    private readonly ISecurityAgentExpectations _expectations;
    private readonly IFalconDeviceRepository _devices;
    private readonly IFalconSettingsRepository _falcon;
    private readonly ISnipeItAssetSnapshotRepository _snipe;
    private readonly ISnipeItSettingsRepository _snipeSettings;
    private readonly TimeProvider _time;

    public GetCoverageQueryHandler(
        IHostRepository hosts, ISecurityAgentRepository agents, ISecurityAgentExpectations expectations, IFalconDeviceRepository devices,
        IFalconSettingsRepository falcon, ISnipeItAssetSnapshotRepository snipe, ISnipeItSettingsRepository snipeSettings, TimeProvider time)
    {
        _hosts = hosts;
        _agents = agents;
        _expectations = expectations;
        _devices = devices;
        _falcon = falcon;
        _snipe = snipe;
        _snipeSettings = snipeSettings;
        _time = time;
    }

    public async Task<CoverageDto> Handle(GetCoverageQuery request, CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow();
        var hosts = await _hosts.GetAllAsync(cancellationToken);
        var context = CoverageContext.Build(
            hosts, await _agents.GetAllAsync(cancellationToken), await _agents.GetAllDeviceIdsAsync(cancellationToken),
            await _devices.GetAllAsync(cancellationToken), await _falcon.GetAsync(cancellationToken),
            await _snipe.GetAllAsync(cancellationToken), _expectations, now);
        var snipeSettings = await _snipeSettings.GetAsync(cancellationToken);

        var inCrowdStrike = CoverageLists.Empty<CoverageFalconDeviceDto>();
        var inKintsugi = CoverageLists.Empty<CoverageHostDto>();
        var silent = CoverageLists.Empty<CoverageHostDto>();
        if (context.CrowdStrikeAvailable)
        {
            var since = now - CrowdStrikeWindow;
            inCrowdStrike = CoverageLists.Of<CoverageFalconDeviceDto>(context.Devices
                .Where(d => d.LastSeenUtc is { } seen && seen >= since && IsComputer(d) && context.Match.HostFor(d) is null)
                .OrderBy(d => d.Hostname, StringComparer.OrdinalIgnoreCase).ThenBy(d => d.DeviceId, StringComparer.Ordinal)
                .Select(d => new CoverageFalconDeviceDto(d.Hostname, d.Serial, d.Platform, d.ProductType, d.LastSeenUtc, d.AgentVersion))
                .ToList());

            inKintsugi = CoverageLists.Of<CoverageHostDto>(hosts
                .Select(h => (Host: h, Verdict: context.CrowdStrikeFor(h)))
                .Where(x => x.Verdict is { Word: CrowdStrikeStatus.NotInCrowdStrike or CrowdStrikeStatus.NotSeen })
                .OrderBy(x => x.Host.Hostname, StringComparer.OrdinalIgnoreCase)
                .Select(x => new CoverageHostDto(
                    x.Host.Id, x.Host.Hostname, x.Host.SerialNumber, PlatformBucket.From(x.Host.OperatingSystem), x.Verdict!.Word, x.Verdict.Reason, x.Host.LastSeenUtc))
                .ToList());

            // IP-1343: the agent is dead although the PC is on. The word NotSeen above is the other way round (CrowdStrike is the one that is silent).
            silent = CoverageLists.Of<CoverageHostDto>(hosts
                .Select(h => (Host: h, Seen: context.Match.DeviceFor(h)?.LastSeenUtc))
                .Where(x => FleetHygiene.IsDeadAgent(x.Host.LastSeenUtc, x.Seen, now))
                .OrderBy(x => x.Host.Hostname, StringComparer.OrdinalIgnoreCase)
                .Select(x => new CoverageHostDto(
                    x.Host.Id, x.Host.Hostname, x.Host.SerialNumber, PlatformBucket.From(x.Host.OperatingSystem), "deadAgent",
                    $"Seen by CrowdStrike {CrowdStrikeAgo(now - x.Seen!.Value)}, last checked in to Kintsugi {CrowdStrikeAgo(now - x.Host.LastSeenUtc!.Value)}: the agent isn't reaching the server.",
                    x.Host.LastSeenUtc))
                .ToList());
        }

        var notInSnipe = CoverageLists.Empty<CoverageHostDto>();
        var retired = CoverageLists.Empty<CoverageRetiredHostDto>();
        var deployed = CoverageLists.Empty<CoverageSnipeAssetDto>();
        if (context.SnipePulledUtc is not null)
        {
            var results = hosts.Select(h => (Host: h, Result: context.SnipeFor(h))).ToList();

            notInSnipe = CoverageLists.Of<CoverageHostDto>(results
                .Where(x => x.Host.Role == HostRole.EndUserDevice && x.Result.State is SnipeMatch.NotInSnipe or SnipeMatch.UnmatchableSerial)
                .OrderBy(x => x.Host.Hostname, StringComparer.OrdinalIgnoreCase)
                .Select(x => new CoverageHostDto(
                    x.Host.Id, x.Host.Hostname, x.Host.SerialNumber, PlatformBucket.From(x.Host.OperatingSystem), null,
                    x.Result.State == SnipeMatch.UnmatchableSerial ? "The serial can't be matched (a placeholder or too short)." : "No asset with this serial in Snipe-IT.",
                    x.Host.LastSeenUtc))
                .ToList());

            var online = now - OnlineWindow;
            retired = CoverageLists.Of<CoverageRetiredHostDto>(results
                .Where(x => x.Result is { State: SnipeMatch.Matched, Asset: { } a } && SnipeMatch.IsRetired(a) && x.Host.LastSeenUtc is { } seen && seen >= online)
                .OrderBy(x => x.Host.Hostname, StringComparer.OrdinalIgnoreCase)
                .Select(x => new CoverageRetiredHostDto(
                    x.Host.Id, x.Host.Hostname, x.Host.SerialNumber, x.Result.Asset!.StatusName ?? (x.Result.Asset.Archived ? "Archived" : null),
                    x.Result.Asset.AssetTag, SnipeMatch.LinkFor(snipeSettings?.Url, x.Result.Asset.AssetId), x.Host.LastSeenUtc))
                .ToList());

            var pcCategories = new[] { snipeSettings?.LaptopCategoryId, snipeSettings?.DesktopCategoryId, snipeSettings?.TabletCategoryId }
                .OfType<int>().ToHashSet();
            var hostSerials = hosts.Select(h => SnipeItSync.Key(h.SerialNumber)).Where(k => k.Length > 0).ToHashSet(StringComparer.Ordinal);
            deployed = CoverageLists.Of<CoverageSnipeAssetDto>(context.SnipeRows
                .Where(a => !a.Archived && a.CheckedOut && a.StatusType == "deployable" && a.CategoryId is { } c && pcCategories.Contains(c))
                .Where(a => !hostSerials.Contains(SnipeItSync.Key(a.Serial)))
                .OrderBy(a => a.AssetTag, StringComparer.OrdinalIgnoreCase).ThenBy(a => a.AssetId)
                .Select(a => new CoverageSnipeAssetDto(a.AssetTag, a.Serial, a.ModelName, a.StatusName, SnipeMatch.LinkFor(snipeSettings?.Url, a.AssetId),
                    string.IsNullOrWhiteSpace(a.Serial) || !SnipeItSync.IsUsableSerial(a.Serial) ? SnipeMatch.UnusableSerialReason : null))
                .ToList());
        }

        return new CoverageDto(
            context.CrowdStrikeAvailable, context.CrowdStrikePulledUtc, context.SnipePulledUtc, inCrowdStrike, inKintsugi, notInSnipe, retired, deployed, silent);
    }

    private static string CrowdStrikeAgo(TimeSpan span) => span.TotalHours < 1 ? $"{(int)span.TotalMinutes} minutes ago"
        : span.TotalDays < 1 ? $"{(int)span.TotalHours} hours ago" : $"{(int)span.TotalDays} days ago";

    /// <summary>Workstations, servers and domain controllers. Phones are left out: Kintsugi has no phone agent.</summary>
    private static bool IsComputer(FalconDevice device) =>
        !string.Equals(device.ProductType, "Mobile", StringComparison.OrdinalIgnoreCase)
        && !string.Equals(device.Platform, "iOS", StringComparison.OrdinalIgnoreCase)
        && !string.Equals(device.Platform, "Android", StringComparison.OrdinalIgnoreCase);
}
