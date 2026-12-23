using Kintsugi.Application.Coverage;

namespace Kintsugi.Application.Hosts;

/// <summary>
/// What Snipe-IT says about a host (IP-1320), for the Hosts list's Snipe-IT column. <see cref="State"/> is
/// <c>matched</c>, <c>notInSnipe</c>, <c>duplicate</c> or <c>unmatchableSerial</c> (<see cref="SnipeMatch"/>). Null on
/// <see cref="HostDto"/> until the first Snipe-IT sync has run. Not the asset register's <c>Asset.Status</c>, which is that
/// register's own word. No person: Snipe's assignee is only ever the bool <see cref="CheckedOut"/>. Mirrored by hand in
/// <c>web/lib/data/models/host_mapper.dart</c> (<c>hostSnipeFromJson</c>).
/// </summary>
public sealed record HostSnipeDto(
    string State,
    string? StatusName,
    string? StatusType,
    string? AssetTag,
    string? ModelName,
    string? Link,
    bool Archived,
    bool CheckedOut,
    DateTimeOffset? PulledUtc)
{
    public static HostSnipeDto From(SnipeMatchResult result, string? snipeUrl, DateTimeOffset pulledUtc) =>
        result.Asset is { } a
            ? new HostSnipeDto(
                result.State, a.StatusName, a.Archived ? "archived" : a.StatusType, a.AssetTag, a.ModelName,
                SnipeMatch.LinkFor(snipeUrl, a.AssetId), a.Archived, a.CheckedOut, a.PulledUtc)
            : new HostSnipeDto(result.State, null, null, null, null, null, false, false, pulledUtc);
}
