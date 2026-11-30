using MediatR;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.UpdateDownloads.Commands.ReportUpdateDownloads;

public class ReportUpdateDownloadsCommandHandler : IRequestHandler<ReportUpdateDownloadsCommand, int>
{
    private readonly IHostRepository _hosts;
    private readonly IHostUpdateDownloadRepository _downloads;
    private readonly IUnitOfWork _unitOfWork;

    public ReportUpdateDownloadsCommandHandler(IHostRepository hosts, IHostUpdateDownloadRepository downloads, IUnitOfWork unitOfWork)
    {
        _hosts = hosts;
        _downloads = downloads;
        _unitOfWork = unitOfWork;
    }

    /// <returns>How many updates the host now has on record.</returns>
    public async Task<int> Handle(ReportUpdateDownloadsCommand request, CancellationToken cancellationToken)
    {
        var host = await _hosts.GetBySerialNumberAsync(request.SerialNumber, cancellationToken);
        if (host is null || host.DeletedAtUtc is not null)
        {
            throw new NotFoundException($"No host is registered with serial number '{request.SerialNumber}'.");
        }

        var now = DateTimeOffset.UtcNow;
        var known = (await _downloads.GetForHostAsync(host.Id, cancellationToken))
            .ToDictionary(d => d.UpdateId, StringComparer.OrdinalIgnoreCase);

        foreach (var update in request.Updates)
        {
            var state = ReportUpdateDownloadsCommandValidator.WireNames[update.State];
            var detail = string.IsNullOrEmpty(update.Detail) ? null : update.Detail;
            if (known.Remove(update.UpdateId, out var existing))
            {
                existing.Report(update.Title, state, detail, now);
            }
            else
            {
                await _downloads.AddAsync(
                    HostUpdateDownload.Create(host.Id, update.UpdateId.ToLowerInvariant(), update.Title, state, detail, now), cancellationToken);
            }
        }

        // What is left was reported before and is not in this list: installed or superseded, so no longer pending.
        foreach (var gone in known.Values)
        {
            _downloads.Remove(gone);
        }

        await _unitOfWork.SaveChangesAsync(cancellationToken);
        return request.Updates.Count;
    }
}
