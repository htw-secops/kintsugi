using MediatR;
using Kintsugi.Application.Common.Interfaces;

namespace Kintsugi.Application.AssetRegister.Queries.GetAssetRegisterSettings;

public record GetAssetRegisterSettingsQuery : IRequest<AssetRegisterSettingsDto>;

public class GetAssetRegisterSettingsQueryHandler : IRequestHandler<GetAssetRegisterSettingsQuery, AssetRegisterSettingsDto>
{
    private readonly IAssetRegisterSettingsRepository _settings;
    private readonly IAssetRecordRepository _records;

    public GetAssetRegisterSettingsQueryHandler(IAssetRegisterSettingsRepository settings, IAssetRecordRepository records)
    {
        _settings = settings;
        _records = records;
    }

    public async Task<AssetRegisterSettingsDto> Handle(GetAssetRegisterSettingsQuery request, CancellationToken cancellationToken)
    {
        var stored = await _settings.GetAsync(cancellationToken);
        var held = await _records.CountAsync(cancellationToken);

        return stored is null
            ? new AssetRegisterSettingsDto(false, null, null, [], [], [], [], null, null, null, null, held)
            : new AssetRegisterSettingsDto(
                stored.Enabled,
                stored.EndpointUrl,
                stored.HealthAudience,
                stored.HealthCallerList,
                stored.HorizonCallerList,
                stored.KevCallerList,
                stored.RemovalCallerList,
                stored.LastPullUtc,
                stored.LastPullStatus,
                stored.LastPullCount,
                stored.LastError,
                held);
    }
}
