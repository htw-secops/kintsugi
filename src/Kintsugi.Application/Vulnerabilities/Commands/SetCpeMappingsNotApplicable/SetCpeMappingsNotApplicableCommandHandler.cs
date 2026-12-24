using MediatR;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Application.Vulnerabilities.Commands.SetCpeMappingsNotApplicable;

public class SetCpeMappingsNotApplicableCommandHandler
    : IRequestHandler<SetCpeMappingsNotApplicableCommand, BulkCpeMappingResultDto>
{
    private readonly IVulnerabilityRepository _repository;
    private readonly IUnitOfWork _unitOfWork;

    public SetCpeMappingsNotApplicableCommandHandler(IVulnerabilityRepository repository, IUnitOfWork unitOfWork)
    {
        _repository = repository;
        _unitOfWork = unitOfWork;
    }

    public async Task<BulkCpeMappingResultDto> Handle(
        SetCpeMappingsNotApplicableCommand request, CancellationToken cancellationToken)
    {
        var mappings = await _repository.GetMappingsByIdsAsync(request.Ids, cancellationToken);
        var found = mappings.ToDictionary(m => m.Id);
        var skipped = new List<SkippedCpeMappingDto>();
        var applied = 0;

        foreach (var id in request.Ids.Distinct())
        {
            if (!found.TryGetValue(id, out var mapping))
            {
                skipped.Add(new SkippedCpeMappingDto(id, "(removed)", "This subject no longer exists."));
                continue;
            }

            if (mapping.Status == CpeMappingStatus.NotApplicable)
            {
                skipped.Add(new SkippedCpeMappingDto(id, mapping.DisplayName, "Already not applicable."));
                continue;
            }

            // Findings go with the decision, as in SetCpeMappingNotApplicableCommandHandler.
            _repository.RemoveAssessments(await _repository.GetAssessmentsForMappingAsync(id, cancellationToken));
            mapping.MarkNotApplicable(null);
            applied++;
        }

        if (applied > 0)
        {
            await _unitOfWork.SaveChangesAsync(cancellationToken);
        }

        return new BulkCpeMappingResultDto(applied, skipped);
    }
}
