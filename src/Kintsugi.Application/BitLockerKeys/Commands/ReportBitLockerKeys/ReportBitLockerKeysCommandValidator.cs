using FluentValidation;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.BitLockerKeys.Commands.ReportBitLockerKeys;

/// <summary>The boundary check. No message repeats a value: a refused password must not come back in a 400 body that the
/// agent, or anything between, might log.</summary>
public class ReportBitLockerKeysCommandValidator : AbstractValidator<ReportBitLockerKeysCommand>
{
    public ReportBitLockerKeysCommandValidator()
    {
        RuleFor(x => x.SerialNumber).NotEmpty().MaximumLength(BitLockerRecoveryKey.MaxSerialNumberLength);
        RuleFor(x => x.MountPoint).Must(BitLockerKeyRules.IsMountPoint).WithMessage("The mount point is a drive letter and a colon, like C:.");
        // At least one: a report of none would mark every key superseded, and the agent sends none only by mistake.
        RuleFor(x => x.Protectors).Cascade(CascadeMode.Stop).NotEmpty()
            .Must(p => p.Count <= BitLockerKeyRules.MaxProtectors).WithMessage($"At most {BitLockerKeyRules.MaxProtectors} protectors in one report.");
        RuleForEach(x => x.Protectors).ChildRules(p =>
        {
            p.RuleFor(x => x.Id).Must(BitLockerKeyRules.IsProtectorId).WithMessage("A protector ID is a GUID in braces.");
            p.RuleFor(x => x.RecoveryPassword).Must(BitLockerKeyRules.IsRecoveryPassword).When(x => x.RecoveryPassword is not null)
                .WithMessage("A recovery password is 8 groups of 6 digits.");
        });
    }
}
