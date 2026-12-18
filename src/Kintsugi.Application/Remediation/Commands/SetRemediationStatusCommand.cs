using FluentValidation;
using MediatR;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.Remediation.Commands;

/// <param name="Action">"start", "done" or "reopen". Reopen forgets the task, so it is open again.</param>
/// <param name="Owner">The signed-in administrator, set by the controller from the session.</param>
public record SetRemediationStatusCommand(string Key, string Title, string Kind, string Action, string? Owner) : IRequest;

public class SetRemediationStatusCommandValidator : AbstractValidator<SetRemediationStatusCommand>
{
    public SetRemediationStatusCommandValidator()
    {
        RuleFor(c => c.Key).NotEmpty().MaximumLength(RemediationTaskState.MaxKeyLength);
        RuleFor(c => c.Title).NotEmpty().MaximumLength(RemediationTaskState.MaxTitleLength);
        RuleFor(c => c.Kind).NotEmpty().MaximumLength(RemediationTaskState.MaxKindLength);
        RuleFor(c => c.Action).Must(a => a is "start" or "done" or "reopen").WithMessage("Action must be start, done or reopen.");
    }
}

public class SetRemediationStatusCommandHandler : IRequestHandler<SetRemediationStatusCommand>
{
    private readonly IRemediationRepository _states;
    private readonly IUnitOfWork _unitOfWork;

    public SetRemediationStatusCommandHandler(IRemediationRepository states, IUnitOfWork unitOfWork)
    {
        _states = states;
        _unitOfWork = unitOfWork;
    }

    public async Task Handle(SetRemediationStatusCommand request, CancellationToken cancellationToken)
    {
        var state = await _states.GetByKeyAsync(request.Key, cancellationToken);

        if (request.Action == "reopen")
        {
            if (state is not null)
            {
                _states.Remove(state);
                await _unitOfWork.SaveChangesAsync(cancellationToken);
            }

            return;
        }

        if (state is null)
        {
            state = RemediationTaskState.Create(request.Key, request.Title, request.Kind);
            await _states.AddAsync(state, cancellationToken);
        }

        var now = DateTimeOffset.UtcNow;
        if (request.Action == "start")
        {
            state.Start(request.Owner, now);
        }
        else
        {
            state.MarkDone(request.Owner, now);
        }

        await _unitOfWork.SaveChangesAsync(cancellationToken);
    }
}
