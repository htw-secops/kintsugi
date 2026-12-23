using MediatR;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.Coverage;

/// <summary>What one device-list pull did: <see cref="Ran"/> is false while the integration is off (nothing was called).</summary>
public record FalconDevicePullResult(bool Ran, bool Succeeded, int Devices, string? Problem);

/// <summary>
/// One read of CrowdStrike's device list (IP-1320), hourly from <c>FalconDeviceBackgroundService</c>. Read-only: it never
/// writes to Falcon. Does nothing, and calls nothing, while <see cref="FalconSettings"/> is missing, not enabled or not
/// configured.
/// </summary>
/// <remarks>
/// **Only a full, healthy answer changes anything** (the asset register's rule, "The asset register" in src/CLAUDE.md): an
/// error, a short read (the source throws) or a list holding fewer than <see cref="MinimumShare"/> of the rows held keeps
/// every held row and records the problem on <see cref="FalconSettings"/>. A good answer replaces the whole table in one save.
/// See "Coverage: CrowdStrike and Snipe-IT against Kintsugi" in src/CLAUDE.md.
/// </remarks>
public record RefreshFalconDevicesCommand : IRequest<FalconDevicePullResult>;

public class RefreshFalconDevicesCommandHandler : IRequestHandler<RefreshFalconDevicesCommand, FalconDevicePullResult>
{
    public const double MinimumShare = 0.5;

    private readonly IFalconSettingsRepository _settings;
    private readonly IFalconDeviceRepository _devices;
    private readonly IFalconDeviceSource _source;
    private readonly IUnitOfWork _unitOfWork;
    private readonly TimeProvider _time;

    public RefreshFalconDevicesCommandHandler(
        IFalconSettingsRepository settings, IFalconDeviceRepository devices, IFalconDeviceSource source, IUnitOfWork unitOfWork, TimeProvider time)
    {
        _settings = settings;
        _devices = devices;
        _source = source;
        _unitOfWork = unitOfWork;
        _time = time;
    }

    public async Task<FalconDevicePullResult> Handle(RefreshFalconDevicesCommand request, CancellationToken cancellationToken)
    {
        var settings = await _settings.GetAsync(cancellationToken);
        if (settings is not { Enabled: true, IsConfigured: true })
        {
            return new FalconDevicePullResult(false, false, 0, null);
        }

        var now = _time.GetUtcNow();
        var held = await _devices.GetAllForUpdateAsync(cancellationToken);

        IReadOnlyList<FalconDeviceInfo> read;
        try
        {
            read = await _source.ListAsync(cancellationToken);
        }
        catch (ExternalServiceException ex)
        {
            return await Fail(settings, ex.Message, now, cancellationToken);
        }

        var fresh = read.Where(d => !string.IsNullOrWhiteSpace(d.DeviceId)).GroupBy(d => d.DeviceId.Trim()).Select(g => g.Last()).ToList();
        if (fresh.Count < held.Count * MinimumShare)
        {
            return await Fail(
                settings,
                $"CrowdStrike listed {fresh.Count} devices where {held.Count} are held, fewer than half. That looks like a partial answer, "
                + "so nothing was changed; the next pull tries again.",
                now, cancellationToken);
        }

        var byId = held.ToDictionary(d => d.DeviceId, StringComparer.Ordinal);
        foreach (var d in fresh)
        {
            var id = d.DeviceId.Trim();
            if (byId.Remove(id, out var row))
            {
                row.Replace(d.Hostname, d.Serial, d.Platform, d.ProductType, d.FirstSeenUtc, d.LastSeenUtc, d.Containment, d.ReducedFunctionality, d.AgentVersion);
            }
            else
            {
                await _devices.AddAsync(
                    FalconDevice.Create(id, d.Hostname, d.Serial, d.Platform, d.ProductType, d.FirstSeenUtc, d.LastSeenUtc, d.Containment, d.ReducedFunctionality, d.AgentVersion),
                    cancellationToken);
            }
        }

        // Whoever is left was not in this answer: CrowdStrike no longer lists them.
        _devices.Remove(byId.Values);
        settings.RecordDevicePull(fresh.Count, now);
        try
        {
            await _unitOfWork.SaveChangesAsync(cancellationToken);
            return new FalconDevicePullResult(true, true, fresh.Count, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _unitOfWork.DiscardChanges();
            var again = await _settings.GetAsync(cancellationToken) ?? throw new InvalidOperationException("The Falcon settings disappeared during a pull.", ex);
            // The exception type only: a database error can quote the values it refused.
            return await Fail(again, $"Saving the device list failed ({ex.GetBaseException().GetType().Name}). Nothing was changed.", now, cancellationToken);
        }
    }

    private async Task<FalconDevicePullResult> Fail(FalconSettings settings, string error, DateTimeOffset now, CancellationToken cancellationToken)
    {
        settings.RecordDevicePullFailure(error, now);
        await _unitOfWork.SaveChangesAsync(cancellationToken);
        return new FalconDevicePullResult(true, false, 0, settings.LastError);
    }
}
