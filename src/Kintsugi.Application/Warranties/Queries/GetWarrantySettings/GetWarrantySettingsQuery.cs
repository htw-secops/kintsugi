using MediatR;
using Kintsugi.Application.Common.Interfaces;

namespace Kintsugi.Application.Warranties.Queries.GetWarrantySettings;

public record GetWarrantySettingsQuery : IRequest<WarrantySettingsDto>;

public class GetWarrantySettingsQueryHandler : IRequestHandler<GetWarrantySettingsQuery, WarrantySettingsDto>
{
    private readonly IWarrantySettingsRepository _settings;
    private readonly IHostRepository _hosts;

    public GetWarrantySettingsQueryHandler(IWarrantySettingsRepository settings, IHostRepository hosts)
    {
        _settings = settings;
        _hosts = hosts;
    }

    public async Task<WarrantySettingsDto> Handle(GetWarrantySettingsQuery request, CancellationToken cancellationToken)
    {
        var s = await _settings.GetAsync(cancellationToken);
        var withDate = (await _hosts.GetAllAsync(cancellationToken)).Count(h => h.WarrantyEndsUtc is not null);

        return s is null
            ? new WarrantySettingsDto(false, null, false, null, null, false, false, false, false, null, false, false, null, null, null, null, withDate)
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
                s.SnipeItUrl,
                s.SnipeItToken is not null,
                s.IsSnipeItConfigured,
                s.SurfaceEnrolledUtc,
                s.LastRunUtc,
                s.LastRunSummary,
                s.LastError,
                withDate);
    }
}
