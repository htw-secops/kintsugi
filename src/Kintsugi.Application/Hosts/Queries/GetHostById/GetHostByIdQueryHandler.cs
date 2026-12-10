using MediatR;
using Kintsugi.Application.Common.Interfaces;

namespace Kintsugi.Application.Hosts.Queries.GetHostById;

public class GetHostByIdQueryHandler : IRequestHandler<GetHostByIdQuery, HostDto?>
{
    private readonly IHostRepository _hostRepository;
    private readonly IAssetRecordRepository _assetRecords;

    public GetHostByIdQueryHandler(IHostRepository hostRepository, IAssetRecordRepository assetRecords)
    {
        _hostRepository = hostRepository;
        _assetRecords = assetRecords;
    }

    public async Task<HostDto?> Handle(GetHostByIdQuery request, CancellationToken cancellationToken)
    {
        var host = await _hostRepository.GetByIdAsync(request.Id, cancellationToken);
        return host is null
            ? null
            : HostDto.FromEntity(host, asset: await _assetRecords.GetBySerialNumberAsync(host.SerialNumber, cancellationToken), includeHardware: true);
    }
}
