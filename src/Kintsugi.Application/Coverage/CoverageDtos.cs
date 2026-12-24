namespace Kintsugi.Application.Coverage;

/// <summary>One of the Coverage panel's lists: the real <see cref="Count"/>, and at most <see cref="CoverageLists.MaxItems"/>
/// <see cref="Items"/> (<see cref="Truncated"/> says whether the count is higher). Mirrored by hand in
/// <c>web/lib/data/models/autonomy_mapper.dart</c> (<c>coverageFromJson</c>).</summary>
public sealed record CoverageListDto<T>(int Count, bool Truncated, IReadOnlyList<T> Items);

/// <summary>A CrowdStrike device no Kintsugi host matches. Hostname and serial are CrowdStrike's.</summary>
public sealed record CoverageFalconDeviceDto(
    string? Hostname, string? Serial, string? Platform, string? ProductType, DateTimeOffset? LastSeenUtc, string? AgentVersion);

/// <summary>A Kintsugi host. <see cref="Word"/> is its CrowdStrike word in the first list; <see cref="Reason"/> says why in the
/// Snipe-IT one.</summary>
public sealed record CoverageHostDto(
    Guid HostId, string Hostname, string Serial, string? Platform, string? Word, string? Reason, DateTimeOffset? LastSeenUtc);

/// <summary>A host Snipe-IT says is finished with that still checks in.</summary>
public sealed record CoverageRetiredHostDto(
    Guid HostId, string Hostname, string Serial, string? SnipeStatus, string? AssetTag, string? Link, DateTimeOffset? LastSeenUtc);

/// <summary>A deployed Snipe-IT asset no Kintsugi host has the serial of. No person: Snipe's assignee is never stored. <see cref="Reason"/>
/// is set when the asset's serial is empty or a placeholder, so no host could ever match it: the Snipe-IT record is what to fix.</summary>
public sealed record CoverageSnipeAssetDto(string? AssetTag, string? Serial, string? Model, string? Status, string? Link, string? Reason = null);

/// <summary>
/// <c>GET /api/admin/autonomy/coverage</c> (IP-1320; the sixth list, <see cref="OnlineInCrowdStrikeSilentInKintsugi"/>, IP-1343: a host
/// CrowdStrike saw in the last day, 24 hours or more after it last checked in to Kintsugi). When <see cref="CrowdStrikeAvailable"/> is false the first two lists are
/// empty and the UI shows "—"; when <see cref="SnipePulledUtc"/> is null the last three are.
/// </summary>
public sealed record CoverageDto(
    bool CrowdStrikeAvailable,
    DateTimeOffset? CrowdStrikePulledUtc,
    DateTimeOffset? SnipePulledUtc,
    CoverageListDto<CoverageFalconDeviceDto> InCrowdStrikeNotKintsugi,
    CoverageListDto<CoverageHostDto> InKintsugiNotCrowdStrike,
    CoverageListDto<CoverageHostDto> NotInSnipe,
    CoverageListDto<CoverageRetiredHostDto> RetiredButOnline,
    CoverageListDto<CoverageSnipeAssetDto> DeployedNotInKintsugi,
    CoverageListDto<CoverageHostDto>? OnlineInCrowdStrikeSilentInKintsugi = null);

public static class CoverageLists
{
    public const int MaxItems = 1000;

    public static CoverageListDto<T> Of<T>(IReadOnlyList<T> all) => new(all.Count, all.Count > MaxItems, all.Take(MaxItems).ToList());

    public static CoverageListDto<T> Empty<T>() => new(0, false, []);
}
