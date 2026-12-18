using MediatR;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.SoftwareTitles.Commands.AssignSoftwareTitle;
using Kintsugi.Application.SoftwareTitles.Commands.CreateSoftwareTitle;
using Kintsugi.Application.UpgradePaths;
using Kintsugi.Domain.Enums;
using Kintsugi.Domain.Exceptions;

namespace Kintsugi.Application.SoftwareTitles.Commands.ProhibitApplication;

public class ProhibitApplicationCommandHandler : IRequestHandler<ProhibitApplicationCommand, SoftwareScreenDto>
{
    private readonly ProhibitPlan _plan;
    private readonly ISoftwareTitleRepository _titles;
    private readonly ISender _sender;

    public ProhibitApplicationCommandHandler(
        ISoftwareTitleRepository titles, IHostRepository hosts, IInstalledApplicationRepository installed,
        IUpgradePathRepository upgradePaths, ISender sender)
    {
        _plan = new ProhibitPlan(titles, hosts, installed, upgradePaths);
        _titles = titles;
        _sender = sender;
    }

    public async Task<SoftwareScreenDto> Handle(ProhibitApplicationCommand request, CancellationToken cancellationToken)
    {
        var name = request.ApplicationName.Trim();
        var plan = await _plan.BuildAsync(name, cancellationToken);
        if (plan.Refusal is not null)
        {
            throw new DomainException(plan.Refusal);
        }

        var option = plan.Options.FirstOrDefault(o => string.Equals(o.OperatingSystem, request.OperatingSystem.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new DomainException(ProhibitPlan.NoHostMessage(name, request.OperatingSystem.Trim()));

        var viaManager = option.Source == ProhibitPlan.PackageManagerSource;
        await _sender.Send(
            new CreateSoftwareTitleCommand(
                name, viaManager ? option.PackageManager : null, viaManager ? null : option.OperatingSystem,
                viaManager ? option.PackageId : null, DetectAs: null, SoftwareMode.Prohibited, [], request.RequestedBy,
                WaitForPrinters: false),
            cancellationToken);

        var platform = viaManager ? PlatformBucket.ForPackageManager(option.PackageManager!) : option.OperatingSystem;
        var title = await _titles.FindAsync(name, platform, HostRole.EndUserDevice, cancellationToken)
            ?? throw new NotFoundException($"The software title for '{name}' was not found after it was created.");

        // Create and assign save separately. If the assignment fails the title exists unassigned, and an unassigned
        // title acts nowhere, so that is harmless: the Software screen shows it and can assign it.
        return await _sender.Send(new AssignSoftwareTitleCommand(title.Id, AllHosts: true, HostNames: [], request.RequestedBy), cancellationToken);
    }
}
