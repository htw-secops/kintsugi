using MediatR;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;

namespace Kintsugi.Application.Vulnerabilities.Commands.RemoveCveNotAffected;

/// <summary>Withdraws a <c>CveNotAffected</c> decision. The matches it removed come back only from NVD, so every version
/// of the product is put at the head of the assessment queue for the next run.</summary>
public record RemoveCveNotAffectedCommand(Guid Id) : IRequest<Unit>;

public class RemoveCveNotAffectedCommandHandler : IRequestHandler<RemoveCveNotAffectedCommand, Unit>
{
    private readonly IVulnerabilityRepository _repository;
    private readonly IUnitOfWork _unitOfWork;

    public RemoveCveNotAffectedCommandHandler(IVulnerabilityRepository repository, IUnitOfWork unitOfWork)
    {
        _repository = repository;
        _unitOfWork = unitOfWork;
    }

    public async Task<Unit> Handle(RemoveCveNotAffectedCommand request, CancellationToken cancellationToken)
    {
        var decision = await _repository.GetNotAffectedAsync(request.Id, cancellationToken)
            ?? throw new NotFoundException($"No not-affected decision with id {request.Id}.");

        _repository.RemoveNotAffected(decision);
        foreach (var assessment in await _repository.GetAssessmentsForMappingAsync(decision.CpeMappingId, cancellationToken))
        {
            assessment.MarkDue();
        }

        await _unitOfWork.SaveChangesAsync(cancellationToken);
        return Unit.Value;
    }
}
