using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.Hosts;

/// <summary>
/// What the asset register says about a host (IP-1011), for the host page's Asset panel and the Hosts list's filters.
/// Null on <see cref="HostDto"/> when the register does not list the host's serial. Mirrored by hand in the admin UI's
/// <c>web/lib/data/models/host_mapper.dart</c>.
/// </summary>
/// <remarks>The holder is not here: the pull writes it into the host's assigned person, which the list carries only
/// as a short name and the page reads through a recorded Reveal. The office leader is a short name for the same reason.
/// <see cref="Checks"/> are shown as the register sent them, never recomputed.</remarks>
public record HostAssetDto(
    string? AssetTag,
    string? Status,
    DateOnly? StatusSince,
    string? Site,
    string? Office,
    string? OfficeLeaderShortName,
    string? DeviceType,
    DateOnly? RefreshDue,
    DateOnly? WarrantyEnd,
    IReadOnlyList<AssetCheck> Checks,
    IReadOnlyList<AssetWorkflow> Workflows,
    string? AssetUrl,
    string? RegisterUrl,
    DateTimeOffset ReceivedAtUtc)
{
    public static HostAssetDto? From(AssetRecord? record) => record is null
        ? null
        : new HostAssetDto(
            record.AssetTag,
            record.Status,
            record.StatusSince,
            record.Site,
            record.Office,
            record.OfficeLeaderShortName,
            record.DeviceType,
            record.RefreshDue,
            record.WarrantyEnd,
            record.Checks,
            record.Workflows,
            record.AssetUrl,
            record.RegisterUrl,
            record.ReceivedAtUtc);
}
