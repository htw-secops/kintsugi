using System.Globalization;
using FluentValidation;
using MediatR;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.HostActivity;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;
using Kintsugi.Domain.Exceptions;

namespace Kintsugi.Application.Hosts.Commands.ServerPatching;

/// <summary>
/// Sets when one server may patch itself (IP-1130): <see cref="ServerPatchMode.Anytime"/>, <see cref="ServerPatchMode.Window"/>
/// with its weekly <paramref name="Window"/>, or <see cref="ServerPatchMode.Manual"/>. An end-user device is refused
/// (<see cref="Host.SetPatchMode"/>). The window's time zone is the admin's browser's, sent by the admin UI.
/// </summary>
/// <param name="Actor">The signed-in administrator, set by the controller and never read from the body.</param>
public record SetServerPatchModeCommand(Guid HostId, ServerPatchMode Mode, ServerPatchWindowDto? Window, string Actor) : IRequest;

/// <summary>Do now (IP-1130): the server patches, and restarts if it needs to, at its next check-in. Only in Window or
/// Manual mode, and not in maintenance mode (<see cref="Host.RequestPatchRun"/>).</summary>
public record RequestServerPatchRunCommand(Guid HostId, string Actor) : IRequest;

public class SetServerPatchModeCommandValidator : AbstractValidator<SetServerPatchModeCommand>
{
    public SetServerPatchModeCommandValidator()
    {
        RuleFor(x => x.Actor).NotEmpty();
        RuleFor(x => x.Mode).IsInEnum();
        RuleFor(x => x.Window).NotNull().When(x => x.Mode == ServerPatchMode.Window)
            .WithMessage("Maintenance window mode needs a window.");
        RuleFor(x => x.Window!.Day).Must(day => ServerPatchWindowInput.Day(day) is not null)
            .When(x => x.Window is not null).WithMessage("The day is a day of the week by name, such as Sunday.");
        RuleFor(x => x.Window!.Start).Must(start => ServerPatchWindowInput.Start(start) is not null)
            .When(x => x.Window is not null).WithMessage("The start is a time of day as HH:mm, such as 22:00.");
        RuleFor(x => x.Window!.Hours).InclusiveBetween(ServerPatchWindow.MinHours, ServerPatchWindow.MaxHours)
            .When(x => x.Window is not null);
        RuleFor(x => x.Window!.TimeZone).NotEmpty().MaximumLength(ServerPatchWindow.MaxTimeZoneLength)
            .When(x => x.Window is not null);
    }
}

public class RequestServerPatchRunCommandValidator : AbstractValidator<RequestServerPatchRunCommand>
{
    public RequestServerPatchRunCommandValidator()
    {
        RuleFor(x => x.Actor).NotEmpty();
    }
}

/// <summary>Reads the window's wire shape (<see cref="ServerPatchWindowDto"/>) strictly: a day by name only, never a number,
/// and a start as exactly <c>HH:mm</c>.</summary>
internal static class ServerPatchWindowInput
{
    public static DayOfWeek? Day(string? day) =>
        day is not null && !day.Any(char.IsDigit) && Enum.TryParse<DayOfWeek>(day.Trim(), ignoreCase: true, out var parsed) && Enum.IsDefined(parsed)
            ? parsed
            : null;

    public static TimeOnly? Start(string? start) =>
        TimeOnly.TryParseExact(start?.Trim(), "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed) ? parsed : null;

    public static ServerPatchWindow ToWindow(ServerPatchWindowDto dto) =>
        new(Day(dto.Day) ?? throw new DomainException("The day is a day of the week by name, such as Sunday."),
            Start(dto.Start) ?? throw new DomainException("The start is a time of day as HH:mm, such as 22:00."),
            dto.Hours,
            dto.TimeZone);
}

public class SetServerPatchModeCommandHandler : IRequestHandler<SetServerPatchModeCommand>
{
    private readonly IHostRepository _hosts;
    private readonly IHostEventRecorder _events;
    private readonly IUnitOfWork _unitOfWork;

    public SetServerPatchModeCommandHandler(IHostRepository hosts, IHostEventRecorder events, IUnitOfWork unitOfWork)
    {
        _hosts = hosts;
        _events = events;
        _unitOfWork = unitOfWork;
    }

    public async Task Handle(SetServerPatchModeCommand request, CancellationToken cancellationToken)
    {
        var host = await _hosts.GetByIdAsync(request.HostId, cancellationToken)
            ?? throw new NotFoundException($"No host is registered with id '{request.HostId}'.");

        // Only Window reads the window. Another mode with a window attached keeps the one already saved.
        var window = request.Mode == ServerPatchMode.Window && request.Window is { } dto ? ServerPatchWindowInput.ToWindow(dto) : null;
        if (!host.SetPatchMode(request.Mode, window))
        {
            return;   // Saving what is already set changes nothing and leaves no event.
        }

        // Maintenance mode's shortcut: the "Host details" event says who changed the mode and to what. Do now has its own kind.
        await _events.HostProfileChangedAsync(host.Id, request.Actor, Describe(host), DateTimeOffset.UtcNow, cancellationToken);
        await _unitOfWork.SaveChangesAsync(cancellationToken);
    }

    internal static string Describe(Host host) => host.PatchMode switch
    {
        ServerPatchMode.Window when host.PatchWindow is { } w =>
            $"patch mode set to maintenance window: {w.Day} {w.Start.ToString("HH:mm", CultureInfo.InvariantCulture)} for {w.Hours} h ({w.TimeZone})",
        ServerPatchMode.Anytime => "patch mode set to anytime",
        _ => "patch mode set to manual",
    };
}

public class RequestServerPatchRunCommandHandler : IRequestHandler<RequestServerPatchRunCommand>
{
    private readonly IHostRepository _hosts;
    private readonly IHostEventRecorder _events;
    private readonly IUnitOfWork _unitOfWork;

    public RequestServerPatchRunCommandHandler(IHostRepository hosts, IHostEventRecorder events, IUnitOfWork unitOfWork)
    {
        _hosts = hosts;
        _events = events;
        _unitOfWork = unitOfWork;
    }

    public async Task Handle(RequestServerPatchRunCommand request, CancellationToken cancellationToken)
    {
        var host = await _hosts.GetByIdAsync(request.HostId, cancellationToken)
            ?? throw new NotFoundException($"No host is registered with id '{request.HostId}'.");
        var now = DateTimeOffset.UtcNow;

        host.RequestPatchRun(now);
        await _events.ServerPatchRunRequestedAsync(
            host.Id, request.Actor, $"patches at its next check-in ({host.PatchMode.ToString().ToLowerInvariant()} mode)", now, cancellationToken);
        await _unitOfWork.SaveChangesAsync(cancellationToken);
    }
}
