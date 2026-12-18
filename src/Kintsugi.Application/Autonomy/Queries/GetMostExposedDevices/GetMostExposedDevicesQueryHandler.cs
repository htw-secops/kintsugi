using MediatR;
using Kintsugi.Application.Common.Interfaces;

namespace Kintsugi.Application.Autonomy.Queries.GetMostExposedDevices;

public sealed class GetMostExposedDevicesQueryHandler(IKevExposureRepository exposures, TimeProvider time)
    : IRequestHandler<GetMostExposedDevicesQuery, MostExposedDevicesDto?>
{
    public const int MaxTake = 500;

    public async Task<MostExposedDevicesDto?> Handle(GetMostExposedDevicesQuery request, CancellationToken cancellationToken)
    {
        var reading = await exposures.ReadAsync(cancellationToken);
        if (reading == null || !reading.IsCurrent(time.GetUtcNow())) return null;
        return Top(reading, request.Take is >= 1 and <= MaxTake ? request.Take : 5);
    }

    // Managed yields one row per serial and CVE. Link a re-enrolled device to its most recent host.
    internal static MostExposedDevicesDto Top(KevReading reading, int take)
    {
        var exposed = reading.Managed().GroupBy(f => f.Serial)
            .Select(device =>
            {
                var latest = device.MaxBy(f => f.LastSeenUtc)!;
                return new MostExposedDeviceDto(latest.HostId, latest.Hostname, device.Count());
            })
            .OrderByDescending(d => d.ExploitedCveCount)
            .ThenBy(d => d.Hostname, StringComparer.OrdinalIgnoreCase)
            .ThenBy(d => d.HostId)
            .ToList();
        return new(exposed.Take(take).ToList(), exposed.Count, reading.Refresh.SyncedAtUtc, reading.Refresh.ValidUntilUtc);
    }
}
