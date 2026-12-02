using MediatR;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.RestartPolicy.Commands.ReportRestart;

public class ReportRestartCommandHandler : IRequestHandler<ReportRestartCommand, bool>
{
    private readonly IHostRepository _hosts;
    private readonly IRestartReportRepository _reports;
    private readonly IUnitOfWork _unitOfWork;

    public ReportRestartCommandHandler(IHostRepository hosts, IRestartReportRepository reports, IUnitOfWork unitOfWork)
    {
        _hosts = hosts;
        _reports = reports;
        _unitOfWork = unitOfWork;
    }

    public async Task<bool> Handle(ReportRestartCommand request, CancellationToken cancellationToken)
    {
        var host = await _hosts.GetBySerialNumberAsync(request.SerialNumber, cancellationToken)
            ?? throw new NotFoundException($"No host is registered with serial number '{request.SerialNumber}'.");

        if (await _reports.ExistsAsync(host.Id, request.RequiredAtUtc, cancellationToken))
        {
            return false;
        }

        await _reports.AddAsync(
            RestartReport.Record(host.Id, request.RequiredAtUtc, request.DeadlineAtUtc, request.Method, request.SnoozesUsed, request.ExtensionUsed, request.CallGraceUsed),
            cancellationToken);
        await _unitOfWork.SaveChangesAsync(cancellationToken);
        return true;
    }
}
