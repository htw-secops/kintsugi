using MediatR;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.Autonomy.Queries.GetMostExposedDevices;

/// <summary>Managed serials with current CISA KEV detections, worst first. Null when the inventory is unavailable.</summary>
/// <param name="Take">How many to return, 1 to 500; 5 when outside that.</param>
public record GetMostExposedDevicesQuery(int Take = 5) : IRequest<MostExposedDevicesDto?>;

public record MostExposedDeviceDto(Guid HostId, string Hostname, int ExploitedCveCount);

/// <param name="Devices">The worst devices, most CVEs first.</param>
/// <param name="TotalDevices">How many devices have at least one exploited CVE open, so the card can say how many more there are.</param>
public record MostExposedDevicesDto(IReadOnlyList<MostExposedDeviceDto> Devices, int TotalDevices,
    DateTimeOffset SyncedAtUtc, DateTimeOffset ValidUntilUtc)
{
    public string Basis => KevBacklogSnapshot.NativeBasis;
}
