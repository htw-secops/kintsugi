using FluentValidation;
using MediatR;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.HostActivity;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Application.Laps;

public record GetLocalAdminFleetQuery : IRequest<IReadOnlyList<HostLocalAdminDto>>;

public class GetLocalAdminFleetQueryHandler : IRequestHandler<GetLocalAdminFleetQuery, IReadOnlyList<HostLocalAdminDto>>
{
    private readonly ILapsRepository _laps;
    private readonly IHostRepository _hosts;

    public GetLocalAdminFleetQueryHandler(ILapsRepository laps, IHostRepository hosts)
    {
        _laps = laps;
        _hosts = hosts;
    }

    public async Task<IReadOnlyList<HostLocalAdminDto>> Handle(GetLocalAdminFleetQuery request, CancellationToken cancellationToken)
    {
        var settings = await _laps.GetSettingsAsync(cancellationToken) ?? LapsSettings.Defaults();
        var rows = await _laps.GetAllHostAdminsAsync(cancellationToken);
        var hosts = (await _hosts.GetByIdsAsync(rows.Select(r => r.HostId).ToList(), cancellationToken)).ToDictionary(h => h.Id);
        var now = DateTimeOffset.UtcNow;
        // The fleet list carries no generations: the host card asks for those, and a list of every ciphertext row is not a list.
        return rows
            .Where(r => hosts.ContainsKey(r.HostId))
            .Select(r => HostLocalAdminDto.From(hosts[r.HostId], r, settings, [], now))
            .OrderBy(d => d.Hostname, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}

/// <summary>One host's card. Null when the host has never reported (the card then says so).</summary>
public record GetHostLocalAdminQuery(Guid HostId) : IRequest<HostLocalAdminDto?>;

public class GetHostLocalAdminQueryHandler : IRequestHandler<GetHostLocalAdminQuery, HostLocalAdminDto?>
{
    private readonly ILapsRepository _laps;
    private readonly IHostRepository _hosts;

    public GetHostLocalAdminQueryHandler(ILapsRepository laps, IHostRepository hosts)
    {
        _laps = laps;
        _hosts = hosts;
    }

    public async Task<HostLocalAdminDto?> Handle(GetHostLocalAdminQuery request, CancellationToken cancellationToken)
    {
        var host = await _hosts.GetByIdAsync(request.HostId, cancellationToken)
            ?? throw new NotFoundException($"No host with id '{request.HostId}'.");
        var row = await _laps.GetHostAdminAsync(host.Id, cancellationToken);
        if (row is null)
        {
            return null;
        }

        var settings = await _laps.GetSettingsAsync(cancellationToken) ?? LapsSettings.Defaults();
        return HostLocalAdminDto.From(host, row, settings, await _laps.GetPasswordsForSerialAsync(host.SerialNumber, cancellationToken), DateTimeOffset.UtcNow);
    }
}

/// <param name="Actor">The signed-in administrator, from the session.</param>
public record RequestLocalAdminRotationCommand(Guid HostId, string Actor) : IRequest;

public class RequestLocalAdminRotationCommandValidator : AbstractValidator<RequestLocalAdminRotationCommand>
{
    public RequestLocalAdminRotationCommandValidator() => RuleFor(x => x.Actor).NotEmpty();
}

public class RequestLocalAdminRotationCommandHandler : IRequestHandler<RequestLocalAdminRotationCommand>
{
    private readonly ILapsRepository _laps;
    private readonly IHostRepository _hosts;
    private readonly IHostEventRecorder _events;
    private readonly IUnitOfWork _unitOfWork;

    public RequestLocalAdminRotationCommandHandler(ILapsRepository laps, IHostRepository hosts, IHostEventRecorder events, IUnitOfWork unitOfWork)
    {
        _laps = laps;
        _hosts = hosts;
        _events = events;
        _unitOfWork = unitOfWork;
    }

    public async Task Handle(RequestLocalAdminRotationCommand request, CancellationToken cancellationToken)
    {
        var host = await _hosts.GetByIdAsync(request.HostId, cancellationToken)
            ?? throw new NotFoundException($"No host with id '{request.HostId}'.");
        var row = await _laps.GetHostAdminAsync(host.Id, cancellationToken)
            ?? throw new NotFoundException("This host has not reported its local administrator yet, so there is nothing to rotate.");

        var now = DateTimeOffset.UtcNow;
        row.RequestRotationNow(now);
        await _events.LocalAdminRotateRequestedAsync(host.Id, request.Actor, now, cancellationToken);
        await _unitOfWork.SaveChangesAsync(cancellationToken);
    }
}

/// <summary>
/// The lookup (IP-1272), as BitLocker's: by serial number or hostname, removed hosts included, because a removed laptop's
/// password can still be wanted. At most <see cref="LapsRules.MaxSearchResults"/>. Never a password.
/// </summary>
public record FindLocalAdminPasswordsQuery(string Search) : IRequest<IReadOnlyList<LocalAdminPasswordDto>>;

public class FindLocalAdminPasswordsQueryValidator : AbstractValidator<FindLocalAdminPasswordsQuery>
{
    public FindLocalAdminPasswordsQueryValidator()
    {
        RuleFor(x => x.Search).Must(s => (s?.Trim().Length ?? 0) >= LapsRules.MinSearchLength)
            .WithMessage($"Type at least {LapsRules.MinSearchLength} characters of a serial number or hostname.");
        RuleFor(x => x.Search).MaximumLength(LapsRules.MaxSearchLength);
    }
}

public class FindLocalAdminPasswordsQueryHandler : IRequestHandler<FindLocalAdminPasswordsQuery, IReadOnlyList<LocalAdminPasswordDto>>
{
    private readonly ILapsRepository _laps;

    public FindLocalAdminPasswordsQueryHandler(ILapsRepository laps) => _laps = laps;

    public async Task<IReadOnlyList<LocalAdminPasswordDto>> Handle(FindLocalAdminPasswordsQuery request, CancellationToken cancellationToken) =>
        LocalAdminPasswordDto.Ordered(await _laps.SearchPasswordsAsync(request.Search.Trim(), LapsRules.MaxSearchResults, cancellationToken));
}

/// <param name="PasswordId">The escrow row, from the host card or the lookup: one reveal route for linked and removed hosts alike.</param>
/// <param name="Reason">Why, as the administrator typed it. Required.</param>
/// <param name="Actor">The signed-in administrator, set by the controller from the session and never read from the body.</param>
public record RevealLocalAdminPasswordCommand(Guid PasswordId, string Reason, string Actor) : IRequest<RevealedLocalAdminPasswordDto>;

public class RevealLocalAdminPasswordCommandValidator : AbstractValidator<RevealLocalAdminPasswordCommand>
{
    public RevealLocalAdminPasswordCommandValidator()
    {
        RuleFor(x => x.Reason).Must(r => (r?.Trim().Length ?? 0) >= LapsRules.MinReasonLength)
            .WithMessage($"Say why the password is needed, in at least {LapsRules.MinReasonLength} characters.");
        RuleFor(x => x.Reason).MaximumLength(LapsRules.MaxReasonLength).WithMessage($"Keep the reason under {LapsRules.MaxReasonLength} characters.");
        RuleFor(x => x.Actor).NotEmpty();
    }
}

public class RevealLocalAdminPasswordCommandHandler : IRequestHandler<RevealLocalAdminPasswordCommand, RevealedLocalAdminPasswordDto>
{
    private readonly ILapsRepository _laps;
    private readonly IHostRepository _hosts;
    private readonly ILapsKeyService _keys;
    private readonly IHostEventRecorder _events;
    private readonly IDeviceInvestigationRepository _chatSettings;
    private readonly IChatWebhookClient _chat;
    private readonly IUnitOfWork _unitOfWork;

    public RevealLocalAdminPasswordCommandHandler(
        ILapsRepository laps, IHostRepository hosts, ILapsKeyService keys, IHostEventRecorder events,
        IDeviceInvestigationRepository chatSettings, IChatWebhookClient chat, IUnitOfWork unitOfWork)
    {
        _laps = laps;
        _hosts = hosts;
        _keys = keys;
        _events = events;
        _chatSettings = chatSettings;
        _chat = chat;
        _unitOfWork = unitOfWork;
    }

    public async Task<RevealedLocalAdminPasswordDto> Handle(RevealLocalAdminPasswordCommand request, CancellationToken cancellationToken)
    {
        var chosen = await _laps.GetPasswordAsync(request.PasswordId, cancellationToken)
            ?? throw new NotFoundException($"No local administrator password is escrowed with id '{request.PasswordId}'.");

        // The decrypt is the read, and it is recorded by Cloud Audit Logs as well. If it fails, nothing was read, so nothing is
        // recorded here (as for a BitLocker key that cannot be decrypted).
        var password = await _keys.DecryptAsync(chosen.KeyVersion, Convert.FromBase64String(chosen.Ciphertext), cancellationToken);

        var settings = await _laps.GetSettingsAsync(cancellationToken) ?? LapsSettings.Defaults();
        var now = DateTimeOffset.UtcNow;
        var reason = request.Reason.Trim();
        var host = chosen.HostId is { } hostId ? await _hosts.GetByIdAsync(hostId, cancellationToken) : null;

        // The lasting record first, in the same unit of work as the timeline event: no foreign keys, nothing deletes from it.
        await _laps.AddRevealAsync(LocalAdminPasswordReveal.Record(chosen, request.Actor, reason, now), cancellationToken);

        DateTimeOffset? rotatesBy = null;
        if (host is not null)
        {
            // A revealed password has been read by a person: it rotates within the configured hours, or sooner if already due.
            // A removed host's has no host to schedule it on; the relink rule rotates it when the machine returns.
            var row = await _laps.GetHostAdminAsync(host.Id, cancellationToken);
            row?.RequestRotation(now.AddHours(settings.RotateAfterRevealHours));
            rotatesBy = row?.RotateDueUtc;
            await _events.LocalAdminPasswordRevealedAsync(
                host.Id, request.Actor, $"{chosen.Status} {chosen.GenerationId}: {reason}", now, cancellationToken);
        }

        await _unitOfWork.SaveChangesAsync(cancellationToken);

        // Announced after the save and never allowed to fail the reveal: the record exists either way. Never the password.
        var announced = false;
        try
        {
            if ((await _chatSettings.GetSettingsAsync(cancellationToken))?.SlackWebhookUrl is { } webhook)
            {
                await _chat.PostAsync(webhook, $"{request.Actor} revealed the local admin password for {chosen.Hostname}: {reason}", cancellationToken);
                announced = true;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Only the type goes back to the controller's log: the message can carry the webhook address.
        }

        return new RevealedLocalAdminPasswordDto(password, chosen.AccountName, chosen.SerialNumber, chosen.GenerationId, rotatesBy, announced);
    }
}
