using MediatR;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;

namespace Kintsugi.Application.Vulnerabilities.Commands.ClearCveTreatment;

/// <summary>Removes the owner, target date and interim control recorded for a CVE.</summary>
public record ClearCveTreatmentCommand(string CveId) : IRequest<Unit>;

public class ClearCveTreatmentCommandHandler : IRequestHandler<ClearCveTreatmentCommand, Unit>
{
    private readonly ICveTreatmentRepository _treatments;
    private readonly IUnitOfWork _unitOfWork;

    public ClearCveTreatmentCommandHandler(ICveTreatmentRepository treatments, IUnitOfWork unitOfWork)
    {
        _treatments = treatments;
        _unitOfWork = unitOfWork;
    }

    public async Task<Unit> Handle(ClearCveTreatmentCommand request, CancellationToken cancellationToken)
    {
        var cve = request.CveId.Trim().ToUpperInvariant();
        var existing = await _treatments.GetAsync(cve, cancellationToken)
            ?? throw new NotFoundException($"Nothing is recorded for {cve}.");
        _treatments.Remove(existing);
        await _unitOfWork.SaveChangesAsync(cancellationToken);
        return Unit.Value;
    }
}
