using MediatR;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.UpdateHistory.Commands.ReportUpdateHistory;

public class ReportUpdateHistoryCommandHandler : IRequestHandler<ReportUpdateHistoryCommand, int>
{
    private readonly IHostRepository _hosts;
    private readonly IHostUpdateHistoryRepository _history;
    private readonly IUnitOfWork _unitOfWork;
    private readonly UpdateHistoryFailureSync _failureSync;

    public ReportUpdateHistoryCommandHandler(
        IHostRepository hosts, IHostUpdateHistoryRepository history, IUnitOfWork unitOfWork, UpdateHistoryFailureSync failureSync)
    {
        _hosts = hosts;
        _history = history;
        _unitOfWork = unitOfWork;
        _failureSync = failureSync;
    }

    /// <returns>How many entries the host now has on record.</returns>
    public async Task<int> Handle(ReportUpdateHistoryCommand request, CancellationToken cancellationToken)
    {
        var host = await _hosts.GetBySerialNumberAsync(request.SerialNumber, cancellationToken);
        if (host is null || host.DeletedAtUtc is not null)
        {
            throw new NotFoundException($"No host is registered with serial number '{request.SerialNumber}'.");
        }

        foreach (var old in await _history.GetForHostAsync(host.Id, cancellationToken))
        {
            _history.Remove(old);
        }

        var stored = new List<HostUpdateHistoryEntry>();
        foreach (var e in request.Entries)
        {
            var entry = HostUpdateHistoryEntry.Create(
                    host.Id,
                    e.OccurredUtc,
                    e.UpdateId?.ToLowerInvariant(),
                    e.Title,
                    ReportUpdateHistoryCommandValidator.OperationNames[e.Operation],
                    ReportUpdateHistoryCommandValidator.ResultNames[e.Result],
                    string.IsNullOrEmpty(e.ErrorCode) ? null : e.ErrorCode,
                    e.InstalledOnBuild == host.OperatingSystemVersionId ? e.InstalledOnBuild : null);
            stored.Add(entry);
            await _history.AddAsync(entry, cancellationToken);
        }

        await _unitOfWork.SaveChangesAsync(cancellationToken);
        await _failureSync.SyncAsync(host, stored, DateTimeOffset.UtcNow, cancellationToken);
        await _unitOfWork.SaveChangesAsync(cancellationToken);
        return request.Entries.Count;
    }
}
