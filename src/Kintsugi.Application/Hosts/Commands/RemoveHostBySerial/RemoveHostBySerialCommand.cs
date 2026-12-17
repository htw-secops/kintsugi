using System.Text.Json.Serialization;
using FluentValidation;
using MediatR;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.Hosts.Commands.RequestHostRemoval;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Application.Hosts.Commands.RemoveHostBySerial;

/// <summary>
/// Removes a host by serial for another system (<c>POST /api/integration/v1/host-removal</c>, IP-1257): GW Tools' device
/// decommission. The removal itself is <see cref="RequestHostRemovalCommand"/>, the Hosts screen's delete, sent through
/// MediatR, so there is one removal path: the same soft delete, the same <c>RemovalRequested</c> flag the agent acts on and the
/// same BitLocker-key clock. This adds only the lookup by serial and the refusals around it.
/// </summary>
/// <param name="Serial">Any spelling; trimmed and upper-cased as the asset register does. Empty or over
/// <see cref="MaxSerialLength"/> characters is a 400.</param>
public record RemoveHostBySerialCommand(string? Serial) : IRequest<HostRemovalOutcome>
{
    public const int MaxSerialLength = 100;
}

/// <summary>The answer, snake_case and pinned per property, mirrored by hand on the caller's side
/// (<c>.claude/rules/hand-mirrored-dtos.md</c>). <c>result</c> is one of the <see cref="HostRemovalResult"/> constants.</summary>
public sealed record HostRemovalResponse(
    [property: JsonPropertyName("serial")] string Serial,
    [property: JsonPropertyName("result")] string Result);

/// <summary>What the handler decided: the wire answer, plus the host's id for the audit line the controller writes (the
/// Application project carries no logger, and the id is not part of the contract).</summary>
public sealed record HostRemovalOutcome(string Serial, string Result, Guid? HostId)
{
    public HostRemovalResponse ToResponse() => new(Serial, Result);
}

public static class HostRemovalResult
{
    /// <summary>A live host was found and its removal requested: if its agent is still running it uninstalls itself.</summary>
    public const string RemovalRequested = "removal_requested";

    /// <summary>The row exists with <c>DeletedAtUtc</c> set. Nothing changed.</summary>
    public const string AlreadyRemoved = "already_removed";

    /// <summary>No row. Nothing changed.</summary>
    public const string NotFound = "not_found";

    /// <summary>The host is a server. Nothing changed: a helpdesk decommission must never uninstall the agent from a server,
    /// which an administrator removes on the Hosts screen.</summary>
    public const string ServerRefused = "server_refused";
}

public class RemoveHostBySerialCommandValidator : AbstractValidator<RemoveHostBySerialCommand>
{
    public RemoveHostBySerialCommandValidator()
    {
        RuleFor(c => c.Serial)
            .Must(s => !string.IsNullOrWhiteSpace(s)).WithMessage("A serial is required.")
            .Must(s => s is null || s.Trim().Length <= RemoveHostBySerialCommand.MaxSerialLength)
            .WithMessage($"A serial is at most {RemoveHostBySerialCommand.MaxSerialLength} characters.");
    }
}

public class RemoveHostBySerialCommandHandler : IRequestHandler<RemoveHostBySerialCommand, HostRemovalOutcome>
{
    private readonly IHostRepository _hosts;
    private readonly ISender _sender;

    public RemoveHostBySerialCommandHandler(IHostRepository hosts, ISender sender)
    {
        _hosts = hosts;
        _sender = sender;
    }

    public async Task<HostRemovalOutcome> Handle(RemoveHostBySerialCommand request, CancellationToken cancellationToken)
    {
        var serial = request.Serial!.Trim().ToUpperInvariant();
        var host = await _hosts.GetBySerialNumberIncludingRemovedAsync(serial, cancellationToken);

        string result;
        if (host is null)
        {
            result = HostRemovalResult.NotFound;
        }
        else if (host.DeletedAtUtc is not null)
        {
            result = HostRemovalResult.AlreadyRemoved;
        }
        else if (host.Role == HostRole.Server)
        {
            result = HostRemovalResult.ServerRefused;
        }
        else
        {
            await _sender.Send(new RequestHostRemovalCommand(host.Id), cancellationToken);
            result = HostRemovalResult.RemovalRequested;
        }

        return new HostRemovalOutcome(serial, result, host?.Id);
    }
}
