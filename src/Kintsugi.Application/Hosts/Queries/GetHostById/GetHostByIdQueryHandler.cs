using MediatR;
using Kintsugi.Application.Baselines;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.SnipeIt;

namespace Kintsugi.Application.Hosts.Queries.GetHostById;

public class GetHostByIdQueryHandler : IRequestHandler<GetHostByIdQuery, HostDto?>
{
    private readonly IHostRepository _hostRepository;
    private readonly IAssetRecordRepository _assetRecords;
    private readonly IBitLockerKeyRepository _bitLockerKeys;
    private readonly IPrinterRepository? _printers;
    private readonly ISnipeItSettingsRepository? _snipeIt;

    public GetHostByIdQueryHandler(
        IHostRepository hostRepository, IAssetRecordRepository assetRecords, IBitLockerKeyRepository bitLockerKeys,
        IPrinterRepository? printers = null, ISnipeItSettingsRepository? snipeIt = null)
    {
        _bitLockerKeys = bitLockerKeys;
        _hostRepository = hostRepository;
        _assetRecords = assetRecords;
        _printers = printers;
        _snipeIt = snipeIt;
    }

    public async Task<HostDto?> Handle(GetHostByIdQuery request, CancellationToken cancellationToken)
    {
        var host = await _hostRepository.GetByIdAsync(request.Id, cancellationToken);
        if (host is null)
        {
            return null;
        }

        var keys = await _bitLockerKeys.GetForHostAsync(host.Id, cancellationToken) ?? [];
        var dto = HostDto.FromEntity(host, asset: await _assetRecords.GetBySerialNumberAsync(host.SerialNumber, cancellationToken), includeHardware: true)
            .WithRecoveryKey(keys.Any(k => k.IsCurrent));

        // Where the server placed the PC for its monitors (IP-1137), the same decision the sync makes. Only for a Windows
        // PC (the sync's scope), and only once Settings > Snipe-IT has been saved: before that there is nothing it feeds.
        if (BaselineCompliance.IsWindows(host) && _printers is not null && _snipeIt is not null
            && await _snipeIt.GetAsync(cancellationToken) is { } snipe)
        {
            dto = dto with { Office = SnipeItOffice.Place(host, await _printers.GetSettingsAsync(cancellationToken), snipe) };
        }

        return dto;
    }
}
