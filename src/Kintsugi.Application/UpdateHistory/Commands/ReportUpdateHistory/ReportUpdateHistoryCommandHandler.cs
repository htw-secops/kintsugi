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

    public ReportUpdateHistoryCommandHandler(IHostRepository hosts, IHostUpdateHistoryRepository history, IUnitOfWork unitOfWork)
    {
        _hosts = hosts;
        _history = history;
        _unitOfWork = unitOfWork;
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

        foreach (var e in request.Entries)
        {
            await _history.AddAsync(
                HostUpdateHistoryEntry.Create(
                    host.Id,
                    e.OccurredUtc,
                    e.UpdateId?.ToLowerInvariant(),
                    e.Title,
                    ReportUpdateHistoryCommandValidator.OperationNames[e.Operation],
                    ReportUpdateHistoryCommandValidator.ResultNames[e.Result],
                    string.IsNullOrEmpty(e.ErrorCode) ? null : e.ErrorCode),
                cancellationToken);
        }

        await _unitOfWork.SaveChangesAsync(cancellationToken);
        return request.Entries.Count;
    }
}
