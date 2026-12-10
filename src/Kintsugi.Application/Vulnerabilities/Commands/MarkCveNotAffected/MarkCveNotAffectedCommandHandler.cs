using MediatR;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.Vulnerabilities.Commands.MarkCveNotAffected;

public class MarkCveNotAffectedCommandHandler : IRequestHandler<MarkCveNotAffectedCommand, Unit>
{
    private readonly IVulnerabilityRepository _repository;
    private readonly IUnitOfWork _unitOfWork;

    public MarkCveNotAffectedCommandHandler(IVulnerabilityRepository repository, IUnitOfWork unitOfWork)
    {
        _repository = repository;
        _unitOfWork = unitOfWork;
    }

    public async Task<Unit> Handle(MarkCveNotAffectedCommand request, CancellationToken cancellationToken)
    {
        var mapping = await _repository.GetMappingAsync(request.CpeMappingId, cancellationToken)
            ?? throw new NotFoundException($"No CPE mapping with id {request.CpeMappingId}.");

        var decision = CveNotAffected.Record(mapping.Id, request.CveId, request.Reason, request.DecidedBy);
        if (await _repository.IsNotAffectedAsync(mapping.Id, decision.CveId, cancellationToken))
        {
            throw new ConflictException($"{decision.CveId} is already marked as not affecting {mapping.DisplayName}.");
        }

        await _repository.AddNotAffectedAsync(decision, cancellationToken);

        // At once rather than at the next run: until NVD is asked again, which can be days for a large fleet, the
        // KEV backlog and the known-exploited pass would go on acting on the match this decision says is wrong.
        await _repository.RemoveMatchesForCveAsync(mapping.Id, decision.CveId, cancellationToken);
        try
        {
            await _unitOfWork.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Two marks at once (a double click, two administrators) both pass the check above, and the unique index
            // refuses the second. Asked again rather than by reading the database's error, which this layer cannot
            // name: if the decision is there now, it is the other one's, and the answer is the check's 409.
            _unitOfWork.DiscardChanges();
            if (await _repository.IsNotAffectedAsync(mapping.Id, decision.CveId, cancellationToken))
            {
                throw new ConflictException($"{decision.CveId} is already marked as not affecting {mapping.DisplayName}.");
            }

            throw;
        }

        return Unit.Value;
    }
}
