using FluentValidation;
using MediatR;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.Baselines.Commands.CreateBaseline;

public class CreateBaselineCommandHandler : IRequestHandler<CreateBaselineCommand, CreatedBaselineVersionDto>
{
    private readonly IBaselineRepository _baselines;
    private readonly IUnitOfWork _unitOfWork;

    public CreateBaselineCommandHandler(IBaselineRepository baselines, IUnitOfWork unitOfWork)
    {
        _baselines = baselines;
        _unitOfWork = unitOfWork;
    }

    public async Task<CreatedBaselineVersionDto> Handle(CreateBaselineCommand request, CancellationToken cancellationToken)
    {
        // Names are unique across both roles (BaselineConfiguration), so the one already there may be on the other side of the
        // switch (IP-1141). Then "add a version to it" would be wrong advice: a version keeps its baseline's role.
        if (await _baselines.GetByNameAsync(request.Name.Trim(), cancellationToken) is { } existing)
        {
            throw new ConflictException(existing.Role == request.Role
                ? $"A baseline named '{request.Name.Trim()}' already exists. Add a version to it instead."
                : $"A baseline named '{request.Name.Trim()}' already exists for {SoftwareTitle.RoleName(existing.Role)}. "
                    + $"Baseline names are shared by both sides, so give this one for {SoftwareTitle.RoleName(request.Role)} another name.");
        }

        var baseline = Baseline.Create(request.Name, request.CreatedBy, request.Role);
        var version = BaselineVersionFactory.Create(baseline, 1, request.Items, request.CreatedBy);

        await _baselines.AddAsync(baseline, cancellationToken);
        await _baselines.AddVersionAsync(version, cancellationToken);
        await _unitOfWork.SaveChangesAsync(cancellationToken);

        return new CreatedBaselineVersionDto(baseline.Id, version.Id, version.Number, version.DocumentSha256);
    }
}
