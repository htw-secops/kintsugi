using FluentValidation;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.SoftwareTitles.Commands.UpdateSoftwareTitle;

public class UpdateSoftwareTitleCommandValidator : AbstractValidator<UpdateSoftwareTitleCommand>
{
    public UpdateSoftwareTitleCommandValidator()
    {
        RuleFor(c => c.Id).NotEmpty();
        RuleFor(c => c.Mode).IsInEnum();
        RuleFor(c => c.DetectAs).MaximumLength(SoftwareTitle.MaxDetectAsLength);
        RuleFor(c => c.SecretNames).ValidSecretNames();
        // The title's OS is not in the command; the entity refuses a non-Windows title, and the mode is checked here so
        // the message lands under the field.
        RuleFor(c => c.WaitForPrinters)
            .Must((c, _) => c.Mode == Kintsugi.Domain.Enums.SoftwareMode.Prohibited)
            .When(c => c.WaitForPrinters)
            .WithMessage(c => SoftwareTitle.WhyCannotWaitForPrinters(c.Mode, "Windows"));
    }
}
