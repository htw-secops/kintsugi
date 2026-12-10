using FluentValidation;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.Vulnerabilities.Commands.MarkCveNotAffected;

/// <summary>Repeats what <c>CveNotAffected.Record</c> enforces, so a bad request is a 400 under its field rather than a
/// domain error.</summary>
public class MarkCveNotAffectedCommandValidator : AbstractValidator<MarkCveNotAffectedCommand>
{
    public MarkCveNotAffectedCommandValidator()
    {
        RuleFor(x => x.CpeMappingId).NotEmpty();

        RuleFor(x => x.CveId)
            .Must(id => CveNotAffected.IsCveId(id?.Trim().ToUpperInvariant()))
            .WithMessage("That is not a CVE id.");

        RuleFor(x => x.Reason)
            .Must(r => !string.IsNullOrWhiteSpace(r))
            .WithMessage("Say why this CVE does not apply.")
            .MaximumLength(CveNotAffected.MaxReasonLength);
    }
}
