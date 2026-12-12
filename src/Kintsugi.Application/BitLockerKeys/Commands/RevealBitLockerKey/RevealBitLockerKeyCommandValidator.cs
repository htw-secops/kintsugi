using FluentValidation;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.BitLockerKeys.Commands.RevealBitLockerKey;

public class RevealBitLockerKeyCommandValidator : AbstractValidator<RevealBitLockerKeyCommand>
{
    public RevealBitLockerKeyCommandValidator()
    {
        RuleFor(x => x.Reason).Must(r => (r?.Trim().Length ?? 0) >= BitLockerKeyRules.MinReasonLength)
            .WithMessage($"Say why the key is needed, in at least {BitLockerKeyRules.MinReasonLength} characters.");
        RuleFor(x => x.Reason).MaximumLength(BitLockerKeyReveal.MaxReasonLength)
            .WithMessage($"Keep the reason under {BitLockerKeyReveal.MaxReasonLength} characters.");
        RuleFor(x => x.Actor).NotEmpty();
    }
}
