using MediatR;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.ForcedPatchRuns;
using Kintsugi.Application.ForcedPatchRuns.Commands.RequestForcedPatchRuns;
using Kintsugi.Application.UpgradePaths;
using Kintsugi.Domain.Exceptions;

namespace Kintsugi.Application.SoftwareTitles.Commands.InstallSoftwareTitleOnHost;

public class InstallSoftwareTitleOnHostCommandHandler : IRequestHandler<InstallSoftwareTitleOnHostCommand, RequestForcedPatchRunsResult>
{
    private readonly ISoftwareTitleRepository _titles;
    private readonly IHostRepository _hosts;
    private readonly IInstalledApplicationRepository _installedApplications;
    private readonly IUpgradePathRepository _upgradePaths;
    private readonly ISender _sender;

    public InstallSoftwareTitleOnHostCommandHandler(
        ISoftwareTitleRepository titles,
        IHostRepository hosts,
        IInstalledApplicationRepository installedApplications,
        IUpgradePathRepository upgradePaths,
        ISender sender)
    {
        _titles = titles;
        _hosts = hosts;
        _installedApplications = installedApplications;
        _upgradePaths = upgradePaths;
        _sender = sender;
    }

    public async Task<RequestForcedPatchRunsResult> Handle(InstallSoftwareTitleOnHostCommand request, CancellationToken cancellationToken)
    {
        var title = await _titles.GetAsync(request.Id, cancellationToken)
            ?? throw new NotFoundException($"No software title with id '{request.Id}'.");
        var host = await _hosts.GetByIdAsync(request.HostId, cancellationToken)
            ?? throw new NotFoundException($"No host with id '{request.HostId}'.");

        // The same rule the work list serves a push by, so a push accepted here is one the host is then given.
        var inventory = await _installedApplications.GetByHostIdAsync(host.Id, cancellationToken);
        var refusal = title.WhyNotInstallableOn(PlatformBucket.From(host.OperatingSystem), host.Role, inventory);
        if (refusal is not null)
        {
            throw new DomainException(refusal);
        }

        if (title.IsInstalledOn(inventory))
        {
            throw new DomainException($"'{title.Name}' is already installed on {host.Hostname}.");
        }

        var script = await new SoftwareTitleScripts(_upgradePaths).ResolveAsync(title, cancellationToken);
        if (script.State != SoftwareScriptState.Ready)
        {
            throw new DomainException($"'{title.Name}' has no script an agent will run yet ({script.State}), so there is nothing to install.");
        }

        // Maintenance, a host being removed, a second press before collection and the timeline entry are all the
        // forced-run handler's, as for Run now and Patch now.
        return await _sender.Send(
            new RequestForcedPatchRunsCommand(title.Name, title.Platform, [host.Hostname], request.RequestedBy), cancellationToken);
    }
}
