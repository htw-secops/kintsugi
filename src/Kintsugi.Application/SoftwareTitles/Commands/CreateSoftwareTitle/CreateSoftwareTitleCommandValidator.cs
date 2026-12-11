using FluentValidation;
using Kintsugi.Application.UpgradePaths;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.SoftwareTitles.Commands.CreateSoftwareTitle;

public class CreateSoftwareTitleCommandValidator : AbstractValidator<CreateSoftwareTitleCommand>
{
    public CreateSoftwareTitleCommandValidator()
    {
        RuleFor(c => c.Name).NotEmpty().MaximumLength(SoftwareTitle.MaxNameLength);
        RuleFor(c => c.PackageManager).MaximumLength(64);
        RuleFor(c => c.Platform).MaximumLength(32);
        RuleFor(c => c.Platform).NotEmpty().When(c => string.IsNullOrWhiteSpace(c.PackageManager))
            .WithMessage("A custom title needs a platform: Windows, macOS or Linux.");
        RuleFor(c => c.PackageId).MaximumLength(SoftwareTitle.MaxPackageIdLength);
        RuleFor(c => c.PackageId).NotEmpty().When(c => !string.IsNullOrWhiteSpace(c.PackageManager))
            .WithMessage("A package-manager title needs the package id the manager knows it by.");
        RuleFor(c => c.DetectAs).MaximumLength(SoftwareTitle.MaxDetectAsLength);
        RuleFor(c => c.Mode).IsInEnum();
        RuleFor(c => c.Role).IsInEnum();
        RuleFor(c => c.SecretNames).ValidSecretNames();
        RuleFor(c => c.WaitForPrinters)
            .Must((c, _) => SoftwareTitle.WhyCannotWaitForPrinters(c.Mode, OperatingSystemOf(c)) is null)
            .When(c => c.WaitForPrinters)
            .WithMessage(c => SoftwareTitle.WhyCannotWaitForPrinters(c.Mode, OperatingSystemOf(c)));
    }

    /// <summary>The OS the title will be for, as the handler decides it: the manager's own, or the custom title's platform.
    /// Null for a manager Kintsugi does not know, which the handler refuses on its own.</summary>
    private static string? OperatingSystemOf(CreateSoftwareTitleCommand c) =>
        string.IsNullOrWhiteSpace(c.PackageManager)
            ? c.Platform?.Trim()
            : PackageManagerCatalog.TryGet(c.PackageManager.Trim(), out var manager) ? manager.OperatingSystem : null;
}
