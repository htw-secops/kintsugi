using FluentValidation;

namespace Kintsugi.Application.Applications.Commands.RegisterApplications;

public partial class RegisterApplicationsCommandValidator : AbstractValidator<RegisterApplicationsCommand>
{
    public RegisterApplicationsCommandValidator()
    {
        RuleFor(x => x.SerialNumber).NotEmpty().MaximumLength(128);
        RuleFor(x => x.Applications).NotNull();

        RuleForEach(x => x.Applications).ChildRules(app =>
        {
            app.RuleFor(a => a.Name).NotEmpty().MaximumLength(255);
            app.RuleFor(a => a.Version).NotEmpty().MaximumLength(64);
            app.RuleFor(a => a.PackageManager).MaximumLength(255);
            app.RuleFor(a => a.ApplicationIdentifier).MaximumLength(255);
            app.RuleFor(a => a.AvailableVersion).MaximumLength(64);
        });

        RuleFor(x => x.AdditionalApplicationVersions).Must(items => items == null || items.Count <= MaxPackages);
        RuleForEach(x => x.AdditionalApplicationVersions).NotNull().ChildRules(app =>
        {
            app.RuleFor(a => a.Name).NotEmpty().MaximumLength(255);
            app.RuleFor(a => a.Version).NotEmpty().MaximumLength(64);
        });

        // Deliberately generous, and deliberately *above* the agent's own cap.
        //
        // This is the same asymmetry ReportPatchFailureCommandValidator.MaxDetailsLength keeps
        // against each agent's MAX_REPORTED_FAILURE_BYTES, and it matters more here: the package
        // list travels in the same request as the application inventory, so a report rejected for
        // being one package over the line would take the host's applications down with it and
        // leave the Applications screen quietly wrong. A large Debian desktop is around 2000
        // source packages. New agents omit the package section if it would exceed
        // MAX_REPORTED_PACKAGES. Raise this figure before raising theirs,
        // never after.
        RuleFor(x => x.Packages)
            .Must(packages => packages is null || packages.Count <= MaxPackages)
            .WithMessage($"At most {MaxPackages} operating-system packages may be reported in one request.");

        RuleForEach(x => x.Packages).ChildRules(package =>
        {
            package.RuleFor(p => p.Name).NotEmpty().MaximumLength(255);
            // 128 rather than the applications' 64: a distribution version carries a packaging
            // revision and sometimes an epoch, e.g. "2:8.2.3995-1ubuntu2.24".
            package.RuleFor(p => p.Version).NotEmpty().MaximumLength(128);
            package.RuleFor(p => p.Source).NotEmpty().MaximumLength(16);
        });

        // What needs each package the server asked about (IP-1341). Names only, and held to the shape of a Debian package
        // name here as well as in the agent, because this is the first place a hostile report can be refused.
        RuleFor(x => x.PackageDependants)
            .Must(d => d is null || d.Count <= MaxExplainedPackages)
            .WithMessage($"At most {MaxExplainedPackages} packages may be explained in one report.");
        RuleFor(x => x.PackageDependants)
            .Must(d => d is null || d.All(e => DebianPackageName().IsMatch(e.Key) && e.Value is { Count: <= Kintsugi.Domain.Entities.HostPackageDependants.MaxDependants } list &&
                list.All(n => DebianPackageName().IsMatch(n))))
            .WithMessage($"Each package and each dependant must be a Debian package name, at most {Kintsugi.Domain.Entities.HostPackageDependants.MaxDependants} dependants each.");
    }

    /// <summary>How many source packages one report may explain. Mirrors <c>MAX_EXPLAINED_PACKAGES</c> in the Linux agent and the
    /// limit on <c>CreateHostResult.ExplainPackages</c>.</summary>
    public const int MaxExplainedPackages = 10;

    [System.Text.RegularExpressions.GeneratedRegex(@"^[a-z0-9][a-z0-9+.\-]{1,127}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex DebianPackageName();

    /// <summary>The server's ceiling on packages per report. See the rule above for why it sits
    /// above the agents' own cap rather than at it.</summary>
    public const int MaxPackages = 10000;
}
