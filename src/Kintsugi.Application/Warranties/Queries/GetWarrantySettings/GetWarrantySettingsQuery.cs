using MediatR;
using Kintsugi.Application.Common.Interfaces;

namespace Kintsugi.Application.Warranties.Queries.GetWarrantySettings;

public record GetWarrantySettingsQuery : IRequest<WarrantySettingsDto>;

public class GetWarrantySettingsQueryHandler : IRequestHandler<GetWarrantySettingsQuery, WarrantySettingsDto>
{
    private readonly IWarrantySettingsRepository _settings;
    private readonly IHostRepository _hosts;
    private readonly ISnipeItSettingsRepository _snipeIt;

    public GetWarrantySettingsQueryHandler(IWarrantySettingsRepository settings, IHostRepository hosts, ISnipeItSettingsRepository snipeIt)
    {
        _settings = settings;
        _snipeIt = snipeIt;
        _hosts = hosts;
    }

    public async Task<WarrantySettingsDto> Handle(GetWarrantySettingsQuery request, CancellationToken cancellationToken)
    {
        var s = await _settings.GetAsync(cancellationToken);
        // The Snipe-IT fallback's connection is Settings > Snipe-IT's (IP-1136); the page shows it, read-only.
        var snipe = await _snipeIt.GetAsync(cancellationToken);
        var withDate = (await _hosts.GetAllAsync(cancellationToken)).Count(h => h.WarrantyEndsUtc is not null);

        return s is null
            ? new WarrantySettingsDto(false, null, false, null, null, false, false, false, false,
                snipe?.Url, snipe?.Token is not null, snipe?.IsConnected == true, null, null, null, null, withDate)
            : new WarrantySettingsDto(
                s.Enabled,
                s.HpClientId,
                s.HpClientSecret is not null,
                s.SurfaceTenantId,
                s.SurfaceClientId,
                s.SurfaceClientSecret is not null,
                s.SurfaceSubscriptionKey is not null,
                s.IsHpConfigured,
                s.IsSurfaceConfigured,
                snipe?.Url,
                snipe?.Token is not null,
                snipe?.IsConnected == true,
                s.SurfaceEnrolledUtc,
                s.LastRunUtc,
                s.LastRunSummary,
                s.LastError,
                withDate);
    }
}
