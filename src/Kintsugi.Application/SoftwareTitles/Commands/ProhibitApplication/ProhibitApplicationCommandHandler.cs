using MediatR;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.SoftwareTitles.Commands.AssignSoftwareTitle;
using Kintsugi.Application.SoftwareTitles.Commands.CreateSoftwareTitle;
using Kintsugi.Application.UpgradePaths;
using Kintsugi.Application.UpgradePaths.Commands.StartUpgradePathRefresh;
using Kintsugi.Domain.Enums;
using Kintsugi.Domain.Exceptions;

namespace Kintsugi.Application.SoftwareTitles.Commands.ProhibitApplication;

public class ProhibitApplicationCommandHandler : IRequestHandler<ProhibitApplicationCommand, SoftwareScreenDto>
{
    private readonly ProhibitPlan _plan;
    private readonly ISoftwareTitleRepository _titles;
    private readonly ISender _sender;
    private readonly IAiProviderSettingsResolver _ai;
    private readonly IAiBudgetService _budget;

    public ProhibitApplicationCommandHandler(
        ISoftwareTitleRepository titles, IHostRepository hosts, IInstalledApplicationRepository installed,
        IUpgradePathRepository upgradePaths, ISender sender, IAiProviderSettingsResolver ai, IAiBudgetService budget)
    {
        _plan = new ProhibitPlan(titles, hosts, installed, upgradePaths);
        _titles = titles;
        _sender = sender;
        _ai = ai;
        _budget = budget;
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
        var screen = await _sender.Send(new AssignSoftwareTitleCommand(title.Id, AllHosts: true, HostNames: [], request.RequestedBy), cancellationToken);

        // Only a custom title with no script at all. A package-manager title runs its bucket's shared script, and
        // re-researching an Unsigned, Ready or NoActionMode one would replace a script (maybe signed) that other hosts
        // rely on. The research asks for a removal-only script because a Prohibited title now exists for the name
        // (AiUpgradePathResearchClient); it is left Unsigned, and a person reviews and signs it as ever.
        if (viaManager || option.ScriptState != SoftwareScriptState.Missing)
        {
            return screen;
        }

        return await StartResearchAsync(name, platform, cancellationToken) is { } why ? screen with { ResearchNote = why } : screen;
    }

    /// <summary>Starts the Software screen's own "Send to AI" refresh, or says why it did not. The title already exists
    /// by now, so a refusal here never undoes the prohibit.</summary>
    private async Task<string?> StartResearchAsync(string name, string platform, CancellationToken cancellationToken)
    {
        try
        {
            await _budget.EnsureWithinBudgetAsync(cancellationToken);
        }
        catch (AiBudgetReachedException ex)
        {
            return $"Research for the removal script did not start. {ex.Message}";
        }

        if (await _ai.ResolveAsync(cancellationToken) is null)
        {
            return "Research for the removal script did not start: the AI agent is not configured or not enabled. Configure it under Settings, then use Send to AI on the Software screen.";
        }

        var started = await _sender.Send(new StartUpgradePathRefreshCommand(name, platform), cancellationToken);
        return started.Started ? null : "Research for the removal script did not start: one is already running for this application.";
    }
}
