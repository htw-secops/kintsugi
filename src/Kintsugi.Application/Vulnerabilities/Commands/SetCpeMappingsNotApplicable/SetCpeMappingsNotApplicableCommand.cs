using MediatR;

namespace Kintsugi.Application.Vulnerabilities.Commands.SetCpeMappingsNotApplicable;

/// <summary>Marks several subjects not applicable at once — the queue's bulk dismiss.</summary>
public record SetCpeMappingsNotApplicableCommand(IReadOnlyList<Guid> Ids) : IRequest<BulkCpeMappingResultDto>;
