using MediatR;
using Kintsugi.Application.Common.Interfaces;

namespace Kintsugi.Application.Hosts.Queries.GetHostById;

public class GetHostByIdQueryHandler : IRequestHandler<GetHostByIdQuery, HostDto?>
{
    private readonly IHostRepository _hostRepository;
    private readonly IAssetRecordRepository _assetRecords;
    private readonly IBitLockerKeyRepository _bitLockerKeys;

    public GetHostByIdQueryHandler(IHostRepository hostRepository, IAssetRecordRepository assetRecords, IBitLockerKeyRepository bitLockerKeys)
    {
        _bitLockerKeys = bitLockerKeys;
        _hostRepository = hostRepository;
        _assetRecords = assetRecords;
    }

    public async Task<HostDto?> Handle(GetHostByIdQuery request, CancellationToken cancellationToken)
    {
        var host = await _hostRepository.GetByIdAsync(request.Id, cancellationToken);
        if (host is null)
        {
            return null;
        }

        var keys = await _bitLockerKeys.GetForHostAsync(host.Id, cancellationToken) ?? [];
        return HostDto.FromEntity(host, asset: await _assetRecords.GetBySerialNumberAsync(host.SerialNumber, cancellationToken))
            .WithRecoveryKey(keys.Any(k => k.IsCurrent));
    }
}
