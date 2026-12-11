using MediatR;
using Kintsugi.Application.Common.Interfaces;

namespace Kintsugi.Application.BitLockerKeys.Commands.ReportBitLockerKeys;

/// <param name="Id">BitLocker's key protector ID, a GUID in braces.</param>
/// <param name="RecoveryPassword">The 48-digit password, sent only for an ID the server answered as needed; absent
/// otherwise.</param>
public record BitLockerProtectorInput(string Id, string? RecoveryPassword = null)
{
    /// <summary>Written by hand so that nothing printing this record (a log line, a test failure, a debugger) prints the
    /// password: a record's generated <c>ToString</c> lists every property.</summary>
    public override string ToString() => $"BitLockerProtectorInput {{ Id = {Id}, RecoveryPassword = {(RecoveryPassword is null ? "absent" : "[redacted]")} }}";
}

/// <summary>
/// The Windows agent's BitLocker escrow exchange (<c>POST /api/bitlocker-keys</c>, IP-1158), mirrored by hand in
/// <c>clients/windows-agent/src/bitlocker_keys.rs</c>. The first request names the system volume's numerical-password
/// protectors by ID; the answer's <c>needed</c> lists the IDs the server does not hold or cannot decrypt; a second request
/// carries <c>recoveryPassword</c> for exactly those. Sent with the agent's client certificate, never by a browser.
/// </summary>
public record ReportBitLockerKeysCommand(string SerialNumber, string MountPoint, IReadOnlyList<BitLockerProtectorInput> Protectors)
    : IRequest<BitLockerKeysAnswer>, IAgentScopedRequest
{
    public override string ToString() =>
        $"ReportBitLockerKeysCommand {{ SerialNumber = {SerialNumber}, MountPoint = {MountPoint}, Protectors = [{string.Join(", ", Protectors ?? [])}] }}";
}

/// <summary>The IDs the agent should send again with their password. Read by the agent's <c>EscrowAnswer</c>.</summary>
public record BitLockerKeysAnswer(IReadOnlyList<string> Needed);
