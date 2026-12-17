using FluentValidation;
using MediatR;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.HostActivity;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Application.Laps;

/// <summary>
/// <c>POST /api/local-admin</c>: the agent's report after each check-in (IP-1272). The answer says whether this host
/// rotates, the signed policy, and whether a rotation is wanted now.
/// </summary>
/// <param name="LastSetGenerationId">The generation the agent last set on the device. When it matches a Pending escrow the
/// server promotes it: the report is the confirmation that the password was set, and the only one.</param>
/// <param name="RetiredAccounts">Legacy accounts the agent deleted since its last report (slice 4).</param>
/// <remarks>No field here is a password or derived from one. <c>ToString</c> is the record's generated one: nothing in it is secret.</remarks>
public record ReportLocalAdminCommand(
    string SerialNumber,
    bool Eligible,
    string State,
    string AccountName,
    DateTimeOffset? LastRotatedUtc,
    string Proof,
    string ConsolePath,
    IReadOnlyList<string> LocalAdmins,
    IReadOnlyList<string> LegacyPresent,
    IReadOnlyList<string> RetiredAccounts,
    Guid? LastSetGenerationId,
    string? Error) : IRequest<LocalAdminAnswer>, IAgentScopedRequest;

public class ReportLocalAdminCommandValidator : AbstractValidator<ReportLocalAdminCommand>
{
    public ReportLocalAdminCommandValidator()
    {
        RuleFor(x => x.SerialNumber).NotEmpty().MaximumLength(100);
        RuleFor(x => x.State).Must(LapsRules.IsToken).WithMessage("The state is a short lower-case token.");
        // May be empty: a host that has no account yet (not eligible, policy-invalid) has nothing to name.
        RuleFor(x => x.AccountName).MaximumLength(HostLocalAdmin.MaxAccountLength);
        RuleFor(x => x.Proof).Must(p => p.Length == 0 || LapsRules.IsToken(p)).WithMessage("The proof is a short lower-case token.");
        RuleFor(x => x.ConsolePath).Must(p => p.Length == 0 || LapsRules.IsToken(p)).WithMessage("The console path is a short lower-case token.");
        RuleFor(x => x.LocalAdmins).NotNull().Must(l => l.Count <= HostLocalAdmin.MaxListEntries && l.All(LapsRules.IsListedName))
            .WithMessage("Local admins is a short list of names.");
        RuleFor(x => x.LegacyPresent).NotNull().Must(l => l.Count <= HostLocalAdmin.MaxListEntries && l.All(LapsRules.IsListedName))
            .WithMessage("Legacy present is a short list of names.");
        RuleFor(x => x.RetiredAccounts).NotNull().Must(l => l.Count <= LapsSettings.MaxRetireAccounts && l.All(LapsRules.IsListedName))
            .WithMessage("Retired accounts is a short list of names.");
        RuleFor(x => x.Error).MaximumLength(HostLocalAdmin.MaxErrorLength);
    }
}

public class ReportLocalAdminCommandHandler : IRequestHandler<ReportLocalAdminCommand, LocalAdminAnswer>
{
    private readonly IHostRepository _hosts;
    private readonly ILapsRepository _laps;
    private readonly IHostEventRecorder _events;
    private readonly IUnitOfWork _unitOfWork;

    public ReportLocalAdminCommandHandler(IHostRepository hosts, ILapsRepository laps, IHostEventRecorder events, IUnitOfWork unitOfWork)
    {
        _hosts = hosts;
        _laps = laps;
        _events = events;
        _unitOfWork = unitOfWork;
    }

    public async Task<LocalAdminAnswer> Handle(ReportLocalAdminCommand request, CancellationToken cancellationToken)
    {
        var host = await _hosts.GetBySerialNumberAsync(request.SerialNumber, cancellationToken);
        if (host is null || host.DeletedAtUtc is not null)
        {
            throw new NotFoundException($"No host is registered with serial number '{request.SerialNumber}'.");
        }

        var now = DateTimeOffset.UtcNow;
        var settings = await _laps.GetSettingsAsync(cancellationToken) ?? LapsSettings.Defaults();
        var row = await _laps.GetHostAdminAsync(host.Id, cancellationToken);
        if (row is null)
        {
            row = HostLocalAdmin.For(host.Id);
            await _laps.AddHostAdminAsync(row, cancellationToken);
        }

        row.Report(
            request.Eligible, request.State, request.AccountName, request.LastRotatedUtc, request.Proof, request.ConsolePath,
            request.LocalAdmins, request.LegacyPresent, request.Error, now);

        // By serial, not host id: a machine removed and enrolled again is a new host row with the same certificate CN, and its
        // escrowed passwords are still its passwords.
        var passwords = await _laps.GetPasswordsForSerialAsync(host.SerialNumber, cancellationToken);
        LocalAdminRelinker.Relink(passwords, host, row, now);

        if (request.LastSetGenerationId is { } generationId)
        {
            var pending = passwords.FirstOrDefault(p => p.GenerationId == generationId && p.Status == LocalAdminPasswordStatus.Pending);
            if (pending is not null)
            {
                // One promotion: the old Current becomes Previous and everything older goes, so the table never holds more
                // than the two generations a reveal can name plus whatever is still Pending. A Pending newer than the one
                // confirmed survives: the agent may have set it since.
                _laps.RemovePasswords(passwords.Where(p => p.Status == LocalAdminPasswordStatus.Previous
                    || (p.Status == LocalAdminPasswordStatus.Pending && p.Id != pending.Id && p.CreatedAtUtc < pending.CreatedAtUtc)));
                foreach (var current in passwords.Where(p => p.Status == LocalAdminPasswordStatus.Current))
                {
                    current.Demote();
                }

                pending.Promote(now);
                row.Confirmed(pending.GenerationId, now);
                await _events.LocalAdminPasswordRotatedAsync(host.Id, $"{pending.AccountName}, generation {pending.GenerationId}", now, cancellationToken);
            }
        }

        foreach (var name in request.RetiredAccounts.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            await _events.LocalAdminAccountRetiredAsync(host.Id, name, now, cancellationToken);
        }

        await _unitOfWork.SaveChangesAsync(cancellationToken);
        return LocalAdminAnswer.For(settings, host.Id, row, now);
    }
}

/// <summary>
/// <c>POST /api/local-admin-escrow</c>: one encrypted password, stored as Pending before the agent sets it on the device.
/// </summary>
/// <remarks>The ciphertext is not secret in the way a password is (it needs the KMS key), but it is still left out of
/// <c>ToString</c> so a log line stays short.</remarks>
public record EscrowLocalAdminPasswordCommand(
    string SerialNumber, Guid GenerationId, string AccountName, string KeyVersion, string Ciphertext)
    : IRequest<LocalAdminEscrowAnswer>, IAgentScopedRequest
{
    public override string ToString() => $"EscrowLocalAdminPasswordCommand {{ GenerationId = {GenerationId}, Ciphertext = [{Ciphertext?.Length ?? 0} chars] }}";
}

public class EscrowLocalAdminPasswordCommandValidator : AbstractValidator<EscrowLocalAdminPasswordCommand>
{
    public EscrowLocalAdminPasswordCommandValidator()
    {
        RuleFor(x => x.SerialNumber).NotEmpty().MaximumLength(100);
        RuleFor(x => x.GenerationId).NotEmpty();
        RuleFor(x => x.AccountName).NotEmpty().MaximumLength(HostLocalAdmin.MaxAccountLength);
        RuleFor(x => x.KeyVersion).NotEmpty().MaximumLength(LapsSettings.MaxKmsKeyVersionLength);
        RuleFor(x => x.Ciphertext).NotEmpty().MaximumLength(LocalAdminPassword.MaxCiphertextLength)
            .Must(IsBase64).WithMessage("The ciphertext is base64.");
    }

    private static bool IsBase64(string value) => Convert.TryFromBase64String(value ?? string.Empty, new byte[LocalAdminPassword.MaxCiphertextLength], out _);
}

public class EscrowLocalAdminPasswordCommandHandler : IRequestHandler<EscrowLocalAdminPasswordCommand, LocalAdminEscrowAnswer>
{
    private readonly IHostRepository _hosts;
    private readonly ILapsRepository _laps;
    private readonly IUnitOfWork _unitOfWork;

    public EscrowLocalAdminPasswordCommandHandler(IHostRepository hosts, ILapsRepository laps, IUnitOfWork unitOfWork)
    {
        _hosts = hosts;
        _laps = laps;
        _unitOfWork = unitOfWork;
    }

    public async Task<LocalAdminEscrowAnswer> Handle(EscrowLocalAdminPasswordCommand request, CancellationToken cancellationToken)
    {
        var host = await _hosts.GetBySerialNumberAsync(request.SerialNumber, cancellationToken);
        if (host is null || host.DeletedAtUtc is not null)
        {
            throw new NotFoundException($"No host is registered with serial number '{request.SerialNumber}'.");
        }

        // Refusals are 409s the agent reads as "do not rotate": an escrow the server will not take must never be followed
        // by a password the server cannot reveal. No message repeats a value from the request.
        var settings = await _laps.GetSettingsAsync(cancellationToken) ?? LapsSettings.Defaults();
        if (!LocalAdminAnswer.IsEnabledFor(settings, host.Id))
        {
            throw new ConflictException("Local admin rotation is not enabled for this host.");
        }

        var row = await _laps.GetHostAdminAsync(host.Id, cancellationToken);
        if (row is { Eligible: false, LastReportUtc: not null })
        {
            throw new ConflictException("This host reported that it is not eligible for local admin rotation.");
        }

        if (!string.Equals(request.KeyVersion, settings.KmsKeyVersion, StringComparison.Ordinal))
        {
            throw new ConflictException("The key version is not the one in the server's settings. The agent's policy is out of date.");
        }

        if (!string.Equals(request.AccountName, settings.AccountName, StringComparison.Ordinal))
        {
            throw new ConflictException("The account name is not the one in the server's settings. The agent's policy is out of date.");
        }

        // By serial (see the report), and so is the Pending limit: a machine that was removed and came back keeps its count.
        var passwords = await _laps.GetPasswordsForSerialAsync(host.SerialNumber, cancellationToken);
        if (LocalAdminRelinker.Relink(passwords, host, row, DateTimeOffset.UtcNow) && row is null)
        {
            // A machine with no report row yet (a new host record for a returning laptop): the rotation it is owed needs one.
            row = HostLocalAdmin.For(host.Id);
            row.RequestRotationNow(DateTimeOffset.UtcNow);
            await _laps.AddHostAdminAsync(row, cancellationToken);
        }

        // A retry of an escrow the server already holds, after a response that was lost: answered the same, stored once.
        if (passwords.Any(p => p.GenerationId == request.GenerationId))
        {
            return new LocalAdminEscrowAnswer(request.GenerationId);
        }

        // Never deletes a Pending: it may be live, if the agent crashed between setting it and reporting it.
        if (passwords.Count(p => p.Status == LocalAdminPasswordStatus.Pending) >= LocalAdminPassword.MaxPendingPerHost)
        {
            throw new ConflictException("This host has too many escrowed passwords that were never confirmed. Not rotating until an administrator looks.");
        }

        await _laps.AddPasswordAsync(
            LocalAdminPassword.Escrow(host.Id, host.SerialNumber, host.Hostname, request.GenerationId, request.AccountName, request.KeyVersion, request.Ciphertext),
            cancellationToken);
        await _unitOfWork.SaveChangesAsync(cancellationToken);
        return new LocalAdminEscrowAnswer(request.GenerationId);
    }
}

/// <summary>
/// The relink rule (IP-1272): an agent's report or escrow for a serial whose stored passwords have a null or different host id
/// points them at the host now reporting, and makes that host due a rotation immediately. A returning laptop always gets a
/// fresh password, which also covers one revealed while the host was removed (no rotation could be scheduled then).
/// </summary>
internal static class LocalAdminRelinker
{
    /// <returns>Whether any row was relinked.</returns>
    public static bool Relink(IEnumerable<LocalAdminPassword> passwords, Host host, HostLocalAdmin? row, DateTimeOffset now)
    {
        var stale = passwords.Where(p => p.HostId != host.Id).ToList();
        foreach (var p in stale)
        {
            p.Relink(host.Id, host.Hostname);
        }

        if (stale.Count > 0)
        {
            row?.RequestRotationNow(now);
        }

        return stale.Count > 0;
    }
}
