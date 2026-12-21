using FluentValidation;
using MediatR;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.SoftwareTitles.Commands.ProhibitApplication;

/// <summary>
/// The Applications screen's Prohibit button (IP-1265): makes a Prohibited software title for the application and
/// assigns it to every end-user host of the OS. Carries a name and an OS and nothing else — the source, package id
/// and hosts are recomputed on the server (<see cref="ProhibitPlan"/>), so none can be planted from the browser.
/// For a custom title whose script is Missing it also starts the AI research of a removal-only script (IP-1296), which
/// lands Unsigned; nothing here ever signs.
/// </summary>
/// <param name="RequestedBy">The signed-in administrator, from the session; never from the body.</param>
public record ProhibitApplicationCommand(string ApplicationName, string OperatingSystem, string? RequestedBy = null)
    : IRequest<SoftwareScreenDto>;

public class ProhibitApplicationCommandValidator : AbstractValidator<ProhibitApplicationCommand>
{
    public ProhibitApplicationCommandValidator()
    {
        RuleFor(c => c.ApplicationName).NotEmpty().MaximumLength(SoftwareTitle.MaxNameLength);
        RuleFor(c => c.OperatingSystem).NotEmpty().MaximumLength(32);
    }
}
