using FluentValidation;

namespace Kintsugi.Application.Location.Commands.RecordHostLocation;

/// <summary>Refuses only a malformed request. A reading that is merely implausible is skipped by the handler, not refused here,
/// so one bad fix cannot make an agent resend the same batch forever.</summary>
public class RecordHostLocationCommandValidator : AbstractValidator<RecordHostLocationCommand>
{
    public const int MaxReadings = 500;

    public RecordHostLocationCommandValidator()
    {
        RuleFor(x => x.SerialNumber).NotEmpty().MaximumLength(128);
        RuleFor(x => x.Readings)
            .Must(r => r is null || r.Count <= MaxReadings)
            .WithMessage($"A report holds at most {MaxReadings} readings.");
    }
}
