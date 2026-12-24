using MediatR;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.SecurityAgentInstall;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.SecurityAgents.Commands.ReportSecurityAgents;

public class ReportSecurityAgentsCommandHandler : IRequestHandler<ReportSecurityAgentsCommand, int>
{
    private readonly IHostRepository _hosts;
    private readonly ISecurityAgentRepository _agents;
    private readonly IUnitOfWork _unitOfWork;
    private readonly SecurityAgentInstallPlanner _installPlanner;

    public ReportSecurityAgentsCommandHandler(
        IHostRepository hosts, ISecurityAgentRepository agents, IUnitOfWork unitOfWork, SecurityAgentInstallPlanner installPlanner)
    {
        _installPlanner = installPlanner;
        _hosts = hosts;
        _agents = agents;
        _unitOfWork = unitOfWork;
    }

    /// <returns>How many security agents the host now has on record.</returns>
    public async Task<int> Handle(ReportSecurityAgentsCommand request, CancellationToken cancellationToken)
    {
        var host = await _hosts.GetBySerialNumberAsync(request.SerialNumber, cancellationToken);
        if (host is null || host.DeletedAtUtc is not null)
        {
            throw new NotFoundException($"No host is registered with serial number '{request.SerialNumber}'.");
        }

        var now = DateTimeOffset.UtcNow;
        var known = (await _agents.GetForHostAsync(host.Id, cancellationToken))
            .ToDictionary(a => a.Provider, StringComparer.OrdinalIgnoreCase);
        var history = (await _agents.GetDeviceIdsForHostAsync(host.Id, cancellationToken)).ToList();

        foreach (var input in request.Agents)
        {
            var provider = input.Provider.ToLowerInvariant();
            if (!known.Remove(provider, out var row))
            {
                row = HostSecurityAgent.Create(host.Id, provider, now);
                await _agents.AddAsync(row, cancellationToken);
            }

            var detail = input.Detail is { ValueKind: System.Text.Json.JsonValueKind.Object } d ? d.GetRawText() : null;
            row.Report(
                ReportSecurityAgentsCommandValidator.WireNames[input.Status], input.StatusReason, input.Version,
                input.DeviceId, input.CloudConnected, input.CheckedAt, detail, now, request.InstallEnabled);

            if (input.DeviceId is not null)
            {
                var seen = history.FirstOrDefault(h => h.Provider == provider && h.DeviceId == input.DeviceId);
                if (seen is null)
                {
                    var added = HostSecurityAgentDeviceId.Create(host.Id, provider, input.DeviceId, now);
                    history.Add(added);
                    await _agents.AddDeviceIdAsync(added, cancellationToken);
                }
                else
                {
                    seen.Seen(now);
                }
            }
        }

        // What is left was reported before and is not in this list: the agent no longer checks it. The device id
        // history stays: it is what finds the old records in the vendor's tool.
        foreach (var gone in known.Values)
        {
            _agents.Remove(gone);
        }

        await _unitOfWork.SaveChangesAsync(cancellationToken);

        // A host whose expected agent is missing gets an install job (when installs are switched on). Planned from the saved rows.
        await _installPlanner.PlanAsync(host, await _agents.GetForHostAsync(host.Id, cancellationToken), now, cancellationToken);
        await _unitOfWork.SaveChangesAsync(cancellationToken);
        return request.Agents.Count;
    }
}
