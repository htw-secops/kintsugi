using MediatR;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.SoftwareTitles.Queries.GetSoftware;
using Kintsugi.Application.UpgradePaths;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Exceptions;

namespace Kintsugi.Application.SoftwareTitles.Commands.AssignSoftwareTitle;

/// <remarks>The validation is <c>AssignBaselineCommandHandler</c>'s, copied rather than shared so the
/// two can change apart: all or nothing, every named host must be on the title's OS, and of the title's role.</remarks>
public class AssignSoftwareTitleCommandHandler : IRequestHandler<AssignSoftwareTitleCommand, SoftwareScreenDto>
{
    private readonly ISoftwareTitleRepository _titles;
    private readonly IHostRepository _hosts;
    private readonly IUnitOfWork _unitOfWork;
    private readonly ISender _sender;

    public AssignSoftwareTitleCommandHandler(ISoftwareTitleRepository titles, IHostRepository hosts, IUnitOfWork unitOfWork, ISender sender)
    {
        _titles = titles;
        _hosts = hosts;
        _unitOfWork = unitOfWork;
        _sender = sender;
    }

    public async Task<SoftwareScreenDto> Handle(AssignSoftwareTitleCommand request, CancellationToken cancellationToken)
    {
        var title = await _titles.GetAsync(request.Id, cancellationToken)
            ?? throw new NotFoundException($"No software title with id '{request.Id}'.");

        var problems = new List<string>();
        var hostIds = await ResolveAsync(title, request.HostNames, "", problems, cancellationToken);
        var excludedIds = await ResolveAsync(title, request.ExcludedHostNames ?? Array.Empty<string>(), "exempt hosts ", problems, cancellationToken);

        // IP-1179: exclusions mean "every host but these", so they need "every host". The validator says it first; this
        // keeps the handler's own message beside the others when a caller skips validation.
        if (request.ExcludedHostNames is { Count: > 0 } && !request.AllHosts)
        {
            problems.Add(SoftwareTitle.ExclusionsNeedAllHosts.Replace(" Nothing was assigned.", ""));
        }

        if (problems.Count > 0)
        {
            throw new DomainException(string.Join(" ", problems) + " Nothing was assigned.");
        }

        title.Assign(request.AllHosts, hostIds, request.AssignedBy, excludedIds);
        await _unitOfWork.SaveChangesAsync(cancellationToken);
        return await _sender.Send(new GetSoftwareQuery(), cancellationToken);
    }

    /// <summary>The ids of the named hosts, with what is wrong with any added to <paramref name="problems"/>. One rule for
    /// named and exempt hosts alike: registered, on the title's OS and of its role. An exempt host that could never be
    /// assigned is a mistake worth saying out loud, as a named one is.</summary>
    /// <param name="kind">"" for named hosts (the messages read as they always have) or "exempt hosts " for exempt ones.</param>
    private async Task<List<Guid>> ResolveAsync(
        SoftwareTitle title, IEnumerable<string> names, string kind, List<string> problems, CancellationToken cancellationToken)
    {
        var ids = new List<Guid>();
        var unknown = new List<string>();
        var wrongOs = new List<string>();
        var wrongRole = new List<string>();
        foreach (var name in names.Select(n => n.Trim()).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var host = await _hosts.GetByHostnameAsync(name, cancellationToken);
            if (host is null || host.DeletedAtUtc is not null)
            {
                unknown.Add(name);
            }
            // A host of another OS would never be served the title (SoftwareTitle.IsAssignedTo checks the
            // OS too), so naming one is a mistake worth saying out loud rather than a silent no-op.
            else if (!PlatformBucket.From(host.OperatingSystem).Equals(title.OperatingSystem, StringComparison.OrdinalIgnoreCase))
            {
                wrongOs.Add($"{name} ({host.OperatingSystem ?? "unknown OS"})");
            }
            // Likewise a host of the other role (IP-1141): an end-user title is never served to a server, nor the reverse.
            else if (host.Role != title.Role)
            {
                wrongRole.Add(name);
            }
            else
            {
                ids.Add(host.Id);
            }
        }

        // All or nothing: assigning to "most of" a list someone typed would quietly leave a device out.
        if (unknown.Count > 0)
        {
            problems.Add($"No {(kind.Length == 0 ? "host" : "exempt host")} is registered as: " + string.Join(", ", unknown) + ".");
        }

        if (wrongOs.Count > 0)
        {
            problems.Add($"'{title.Name}' is for {title.OperatingSystem} hosts, and these {kind}are not: " + string.Join(", ", wrongOs) + ".");
        }

        if (wrongRole.Count > 0)
        {
            problems.Add($"'{title.Name}' is a rule for {SoftwareTitle.RoleName(title.Role)}, and these {kind}are not: "
                + string.Join(", ", wrongRole) + ".");
        }

        return ids;
    }
}
