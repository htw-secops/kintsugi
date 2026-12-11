using MediatR;

namespace Kintsugi.Application.BitLockerKeys.Commands.RevealBitLockerKey;

/// <summary>
/// Reads one escrowed BitLocker recovery password (IP-1158). A command, not a query, as <c>RevealAssignedPersonCommand</c>
/// is: the read writes a <c>BitLockerKeyReveal</c> row, a <c>BitLockerKeyRevealed</c> host event when the host still
/// exists, and the key's last-revealed fields that IP-1160's rotation reads. The only route that ever returns a password.
/// </summary>
/// <param name="Reason">Why, as the administrator typed it. Required.</param>
/// <param name="Actor">The signed-in administrator, set by the controller from the session and never read from the body.</param>
public record RevealBitLockerKeyCommand(Guid Id, string Reason, string Actor) : IRequest<RevealedBitLockerKeyDto>;

/// <summary>The password, once. <c>ToString</c> is written by hand so nothing printing the record prints it.</summary>
public record RevealedBitLockerKeyDto(Guid Id, string ProtectorId, string RecoveryPassword)
{
    public override string ToString() => $"RevealedBitLockerKeyDto {{ Id = {Id}, ProtectorId = {ProtectorId}, RecoveryPassword = [redacted] }}";
}
