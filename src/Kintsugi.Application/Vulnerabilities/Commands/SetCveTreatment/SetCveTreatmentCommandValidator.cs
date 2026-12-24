using FluentValidation;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.Vulnerabilities.Commands.SetCveTreatment;

/// <summary>Repeats what <c>CveTreatment</c> enforces, so a bad request is a 400 under its field.</summary>
public class SetCveTreatmentCommandValidator : AbstractValidator<SetCveTreatmentCommand>
{
    public SetCveTreatmentCommandValidator()
    {
        RuleFor(x => x.CveId)
            .Must(id => CveNotAffected.IsCveId(id?.Trim().ToUpperInvariant()))
            .WithMessage("That is not a CVE id.");

        RuleFor(x => x.Owner)
            .Must(o => !string.IsNullOrWhiteSpace(o))
            .WithMessage("Name who is accountable.")
            .MaximumLength(CveTreatment.MaxOwnerLength);

        RuleFor(x => x.InterimControl).MaximumLength(CveTreatment.MaxInterimControlLength);
    }
}
