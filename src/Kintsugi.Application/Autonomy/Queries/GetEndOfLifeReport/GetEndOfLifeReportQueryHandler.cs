using MediatR;
using Kintsugi.Application.Common.Interfaces;

namespace Kintsugi.Application.Autonomy.Queries.GetEndOfLifeReport;

public class GetEndOfLifeReportQueryHandler : IRequestHandler<GetEndOfLifeReportQuery, EndOfLifeReportDto>
{
    private readonly IHostRepository _hosts;
    private readonly IEndOfLifeCatalog _catalog;

    public GetEndOfLifeReportQueryHandler(IHostRepository hosts, IEndOfLifeCatalog catalog)
    {
        _hosts = hosts;
        _catalog = catalog;
    }

    public async Task<EndOfLifeReportDto> Handle(GetEndOfLifeReportQuery request, CancellationToken cancellationToken)
    {
        var devices = (await _hosts.GetAllAsync(cancellationToken))
            .Select(h => (h.OperatingSystem, h.OperatingSystemId, h.OperatingSystemVersionId))
            .ToList();

        var products = devices
            .Select(d => EndOfLifeReport.Resolve(d.OperatingSystem, d.OperatingSystemId, d.OperatingSystemVersionId).Product)
            .OfType<string>()
            .Distinct()
            .ToList();

        return EndOfLifeReport.Build(DateTimeOffset.UtcNow, devices, await _catalog.GetAsync(products, cancellationToken));
    }
}
