using FluentValidation;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.RestartPolicy.Commands.ReportRestart;

public class ReportRestartCommandValidator : AbstractValidator<ReportRestartCommand>
{
    public ReportRestartCommandValidator()
    {
        RuleFor(x => x.SerialNumber).NotEmpty().MaximumLength(128);
        RuleFor(x => x.Method).IsInEnum();
        RuleFor(x => x.RequiredAtUtc).Must(t => t <= DateTimeOffset.UtcNow.AddMinutes(10)).WithMessage("A restart cannot have become necessary in the future.");
        RuleFor(x => x.DeadlineAtUtc).GreaterThanOrEqualTo(x => x.RequiredAtUtc);
        RuleFor(x => x.SnoozesUsed).InclusiveBetween(0, RestartReport.MaxSnoozes);
    }
}
