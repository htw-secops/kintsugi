using MediatR;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.Vulnerabilities.Commands.SetCveTreatment;

public class SetCveTreatmentCommandHandler : IRequestHandler<SetCveTreatmentCommand, Unit>
{
    private readonly ICveTreatmentRepository _treatments;
    private readonly IVulnerabilityRepository _vulnerabilities;
    private readonly IUnitOfWork _unitOfWork;

    public SetCveTreatmentCommandHandler(ICveTreatmentRepository treatments, IVulnerabilityRepository vulnerabilities, IUnitOfWork unitOfWork)
    {
        _treatments = treatments;
        _vulnerabilities = vulnerabilities;
        _unitOfWork = unitOfWork;
    }

    public async Task<Unit> Handle(SetCveTreatmentCommand request, CancellationToken cancellationToken)
    {
        var cve = request.CveId.Trim().ToUpperInvariant();

        // Only a CVE Kintsugi holds a row for: the record is for one the fleet may be exposed to, not any string.
        var known = await _vulnerabilities.GetVulnerabilitiesByCveIdAsync([cve], cancellationToken);
        if (!known.ContainsKey(cve))
        {
            throw new NotFoundException($"Kintsugi holds no record of {cve}.");
        }

        var now = DateTimeOffset.UtcNow;
        var existing = await _treatments.GetAsync(cve, cancellationToken);
        if (existing is null)
        {
            await _treatments.AddAsync(CveTreatment.Record(cve, request.Owner, request.TargetDate, request.InterimControl, request.UpdatedBy, now), cancellationToken);
        }
        else
        {
            existing.Apply(request.Owner, request.TargetDate, request.InterimControl, request.UpdatedBy, now);
        }

        await _unitOfWork.SaveChangesAsync(cancellationToken);
        return Unit.Value;
    }
}
