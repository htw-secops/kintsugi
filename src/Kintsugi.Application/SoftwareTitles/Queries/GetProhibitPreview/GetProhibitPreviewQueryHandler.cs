using MediatR;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.UpgradePaths;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Application.SoftwareTitles.Queries.GetProhibitPreview;

public class GetProhibitPreviewQueryHandler : IRequestHandler<GetProhibitPreviewQuery, ProhibitPreviewDto>
{
    private readonly ProhibitPlan _plan;

    public GetProhibitPreviewQueryHandler(
        ISoftwareTitleRepository titles, IHostRepository hosts, IInstalledApplicationRepository installed, IUpgradePathRepository upgradePaths)
    {
        _plan = new ProhibitPlan(titles, hosts, installed, upgradePaths);
    }

    public Task<ProhibitPreviewDto> Handle(GetProhibitPreviewQuery request, CancellationToken cancellationToken) =>
        _plan.BuildAsync(request.ApplicationName, cancellationToken);
}
