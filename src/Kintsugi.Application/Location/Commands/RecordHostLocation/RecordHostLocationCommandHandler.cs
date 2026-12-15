using MediatR;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Application.Location.Commands.RecordHostLocation;

public class RecordHostLocationCommandHandler : IRequestHandler<RecordHostLocationCommand, RecordHostLocationResult>
{
    /// <summary>How far ahead of the server's clock a reading may claim to be: agent clocks drift a little.</summary>
    private static readonly TimeSpan FutureTolerance = TimeSpan.FromMinutes(5);

    private readonly IHostRepository _hosts;
    private readonly ILocationSettingsRepository _settings;
    private readonly IHostLocationRepository _readings;
    private readonly IUnitOfWork _unitOfWork;

    public RecordHostLocationCommandHandler(
        IHostRepository hosts, ILocationSettingsRepository settings, IHostLocationRepository readings, IUnitOfWork unitOfWork)
    {
        _hosts = hosts;
        _settings = settings;
        _readings = readings;
        _unitOfWork = unitOfWork;
    }

    public async Task<RecordHostLocationResult> Handle(RecordHostLocationCommand request, CancellationToken cancellationToken)
    {
        var host = await _hosts.GetBySerialNumberAsync(request.SerialNumber, cancellationToken)
            ?? throw new NotFoundException($"No host is registered with serial number '{request.SerialNumber}'.");

        var now = DateTimeOffset.UtcNow;
        var settings = await _settings.GetAsync(cancellationToken) ?? LocationSettings.Defaults();
        var policy = LocationPolicyResolver.For(host, settings);

        var status = HostLocationWire.Parse<LocationStatus>(request.Status) ?? LocationStatus.Error;
        host.RecordLocationStatus(status, request.StatusDetail, now);

        var batch = request.Readings ?? [];
        var accepted = 0;

        // The server enforces "off": a disabled host's readings are all skipped, but the status above is still recorded, so
        // the page can say why nothing is arriving.
        if (policy.Enabled && batch.Count > 0)
        {
            var oldest = now.AddDays(-settings.RetentionDays);
            var newest = now.Add(FutureTolerance);
            var existing = await _readings.GetExistingCapturedAsync(
                host.Id, batch.Select(r => r.CapturedUtc.ToUniversalTime()).Distinct().ToList(), cancellationToken);
            var seen = new HashSet<DateTimeOffset>(existing);
            var toAdd = new List<HostLocation>();

            foreach (var reading in batch)
            {
                var captured = reading.CapturedUtc.ToUniversalTime();
                if (!HostLocation.IsPlausible(reading.Latitude, reading.Longitude, reading.AccuracyMetres)
                    || captured > newest
                    || captured < oldest
                    || !seen.Add(captured)) // already stored, or earlier in this very batch
                {
                    continue;
                }

                toAdd.Add(HostLocation.Record(
                    host.Id, captured, now, reading.Latitude, reading.Longitude, reading.AccuracyMetres,
                    HostLocationWire.Parse<LocationSource>(reading.Source) ?? LocationSource.Unknown,
                    HostLocationWire.Parse<LocationTrigger>(reading.Trigger) ?? LocationTrigger.Timer));
            }

            await _readings.AddRangeAsync(toAdd, cancellationToken);
            accepted = toAdd.Count;
        }

        await _unitOfWork.SaveChangesAsync(cancellationToken);
        return new RecordHostLocationResult(accepted, batch.Count - accepted, policy);
    }
}
