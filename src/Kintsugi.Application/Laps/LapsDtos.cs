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

/// <summary>
/// One escrowed password as a list shows it (IP-1272): which machine, which generation, its status. <b>No password and no
/// ciphertext</b>; the id is what the reveal route takes. Found by serial or hostname, removed hosts included.
/// </summary>
public record LocalAdminPasswordDto(
    Guid Id,
    Guid GenerationId,
    Guid? HostId,
    string Hostname,
    string SerialNumber,
    string AccountName,
    LocalAdminPasswordStatus Status,
    DateTimeOffset CreatedUtc,
    DateTimeOffset? ConfirmedUtc,
    bool HostRemoved)
{
    public static LocalAdminPasswordDto From(LocalAdminPassword p) => new(
        p.Id, p.GenerationId, p.HostId, p.Hostname, p.SerialNumber, p.AccountName, p.Status, p.CreatedAtUtc, p.ConfirmedUtc,
        p.HostId is null || p.HostRemovedUtc is not null);

    /// <summary>Current first, then Previous, then Pending newest first: the order a card offers them.</summary>
    public static IReadOnlyList<LocalAdminPasswordDto> Ordered(IEnumerable<LocalAdminPassword> rows) => rows
        .OrderBy(p => p.Status == LocalAdminPasswordStatus.Current ? 0 : p.Status == LocalAdminPasswordStatus.Previous ? 1 : 2)
        .ThenByDescending(p => p.CreatedAtUtc)
        .Select(From)
        .ToList();
}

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
    IReadOnlyList<LocalAdminPasswordDto> Generations)
{
    public static HostLocalAdminDto From(
        Host host, HostLocalAdmin row, LapsSettings settings, IReadOnlyList<LocalAdminPassword> passwords, DateTimeOffset now) => new(
        host.Id, host.Hostname, host.SerialNumber, LocalAdminAnswer.IsEnabledFor(settings, host.Id), row.Eligible, row.State, row.Account,
        row.LastRotatedUtc, row.NextRotationUtc(settings.RotateAfterDays), row.RotateDueUtc is not null, row.Proof, row.ConsolePath,
        row.LocalAdmins, row.LegacyPresent, row.LastReportUtc, row.LastError, row.IsOverdue(settings.RotateAfterDays, now),
        LocalAdminPasswordDto.Ordered(passwords));
}

/// <summary>The password, once. <c>ToString</c> is written by hand so nothing printing the record prints it.</summary>
/// <param name="RotatesBy">When the host will replace it, or null for a removed host (the relink rule rotates it when the machine returns).</param>
/// <param name="Announced">Whether the chat post went out. The reveal does not wait on chat: it is recorded either way.</param>
public record RevealedLocalAdminPasswordDto(
    string Password, string Account, string SerialNumber, Guid GenerationId, DateTimeOffset? RotatesBy, bool Announced)
{
    public override string ToString() =>
        $"RevealedLocalAdminPasswordDto {{ Account = {Account}, SerialNumber = {SerialNumber}, GenerationId = {GenerationId}, Password = [redacted] }}";
}

/// <summary>The escrow answer: the generation echoed back, which the agent waits for before it sets the password.</summary>
public record LocalAdminEscrowAnswer(Guid GenerationId);
