using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Application.Laps;

/// <param name="Mode">An ordinal on the wire (<see cref="LapsMode"/>).</param>
/// <param name="KeyFingerprint">SHA-256 of the key's SPKI, to compare with what KMS shows. Empty without a key.</param>
public record LapsSettingsDto(
    LapsMode Mode,
    IReadOnlyList<Guid> PilotHostIds,
    string AccountName,
    IReadOnlyList<string> RetireAccounts,
    bool AllowRetire,
    int RotateAfterDays,
    int RotateAfterRevealHours,
    string KmsKeyVersion,
    string KeyAlgorithm,
    string KeyFingerprint,
    bool PolicySigned,
    string? UpdatedBy,
    DateTimeOffset? UpdatedUtc)
{
    public static LapsSettingsDto From(LapsSettings s) => new(
        s.Mode, s.PilotHostIds, s.AccountName, s.RetireAccounts, s.AllowRetire, s.RotateAfterDays, s.RotateAfterRevealHours,
        s.KmsKeyVersion, s.KeyAlgorithm, s.KeyFingerprint, s.PolicySignature.Length > 0, s.UpdatedBy, s.UpdatedUtc);
}

/// <summary>The policy an agent acts on, signed (see <see cref="LapsSettings.CanonicalTextFor"/>). Sent only when the host is enabled.</summary>
public record LocalAdminPolicyDto(
    string AccountName,
    bool AllowRetire,
    IReadOnlyList<string> RetireAccounts,
    string KmsKeyVersion,
    string PublicKeyPem,
    string Signature);

/// <summary>What <c>POST /api/local-admin</c> answers.</summary>
/// <param name="Enabled">Whether this host is to run the rotation (the mode, plus the pilot list for Pilot).</param>
/// <param name="RotateNow">The server's due time has come (Rotate now, or a reveal's follow-up).</param>
/// <param name="ConfirmedGenerationId">The generation the server holds as current: the Windows retire gate compares it with the agent's own.</param>
public record LocalAdminAnswer(
    bool Enabled,
    LocalAdminPolicyDto? Policy,
    int RotateAfterDays,
    bool RotateNow,
    Guid? ConfirmedGenerationId)
{
    public static LocalAdminAnswer For(LapsSettings settings, Guid hostId, HostLocalAdmin? row, DateTimeOffset now)
    {
        var enabled = IsEnabledFor(settings, hostId);
        return new LocalAdminAnswer(
            enabled,
            enabled
                ? new LocalAdminPolicyDto(
                    settings.AccountName, settings.AllowRetire, settings.RetireAccounts, settings.KmsKeyVersion,
                    settings.PublicKeyPem, settings.PolicySignature)
                : null,
            settings.RotateAfterDays,
            enabled && row?.RotateNow(now) == true,
            row?.ConfirmedGenerationId);
    }

    /// <summary>One rule for "this host should rotate": the mode covers it and the policy is complete and signed.</summary>
    public static bool IsEnabledFor(LapsSettings settings, Guid hostId) =>
        settings.Mode != LapsMode.Off
        && settings.Covers(hostId)
        && settings.HasCompletePolicy
        && settings.PolicySignature.Length > 0;
}

/// <summary>One revealable generation on the host card. Never the password.</summary>
/// <param name="Generation">The token the reveal route takes: <c>current</c>, <c>previous</c> or <c>pending:&lt;id&gt;</c>.</param>
public record LocalAdminGenerationDto(string Generation, LocalAdminPasswordStatus Status, DateTimeOffset CreatedUtc, string AccountName);

/// <summary>One host's row on the LAPS screen, and the host page's card. Never a password.</summary>
public record HostLocalAdminDto(
    Guid HostId,
    string Hostname,
    string SerialNumber,
    bool Enabled,
    bool Eligible,
    string State,
    string Account,
    DateTimeOffset? LastRotatedUtc,
    DateTimeOffset? NextRotationUtc,
    bool RotatePending,
    string Proof,
    string ConsolePath,
    IReadOnlyList<string> LocalAdmins,
    IReadOnlyList<string> LegacyPresent,
    DateTimeOffset? LastReportUtc,
    string? LastError,
    bool Overdue,
    IReadOnlyList<LocalAdminGenerationDto> Generations)
{
    public static HostLocalAdminDto From(
        Host host, HostLocalAdmin row, LapsSettings settings, IReadOnlyList<LocalAdminPassword> passwords, DateTimeOffset now) => new(
        host.Id, host.Hostname, host.SerialNumber, LocalAdminAnswer.IsEnabledFor(settings, host.Id), row.Eligible, row.State, row.Account,
        row.LastRotatedUtc, row.NextRotationUtc(settings.RotateAfterDays), row.RotateDueUtc is not null, row.Proof, row.ConsolePath,
        row.LocalAdmins, row.LegacyPresent, row.LastReportUtc, row.LastError, row.IsOverdue(settings.RotateAfterDays, now),
        passwords
            .OrderByDescending(p => p.CreatedAtUtc)
            .Select(p => new LocalAdminGenerationDto(GenerationToken(p), p.Status, p.ConfirmedUtc ?? p.CreatedAtUtc, p.AccountName))
            .ToList());

    public static string GenerationToken(LocalAdminPassword p) => p.Status switch
    {
        LocalAdminPasswordStatus.Current => "current",
        LocalAdminPasswordStatus.Previous => "previous",
        _ => "pending:" + p.GenerationId,
    };
}

/// <summary>The password, once. <c>ToString</c> is written by hand so nothing printing the record prints it.</summary>
/// <param name="Announced">Whether the chat post went out. The reveal does not wait on chat: it is on the timeline either way.</param>
public record RevealedLocalAdminPasswordDto(string Password, string Account, string Generation, DateTimeOffset? RotatesBy, bool Announced)
{
    public override string ToString() =>
        $"RevealedLocalAdminPasswordDto {{ Account = {Account}, Generation = {Generation}, Password = [redacted] }}";
}

/// <summary>The escrow answer: the generation echoed back, which the agent waits for before it sets the password.</summary>
public record LocalAdminEscrowAnswer(Guid GenerationId);
