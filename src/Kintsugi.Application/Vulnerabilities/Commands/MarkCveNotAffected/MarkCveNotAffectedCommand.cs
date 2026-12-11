using MediatR;

namespace Kintsugi.Application.Vulnerabilities.Commands.MarkCveNotAffected;

/// <summary>Records that <paramref name="CveId"/> does not affect the product behind <paramref name="CpeMappingId"/>, at
/// any version, and removes the matches it already produced. See <c>CveNotAffected</c>.</summary>
/// <param name="DecidedBy">Set by the controller from the admin session, never taken from the body.</param>
public record MarkCveNotAffectedCommand(Guid CpeMappingId, string CveId, string Reason, string DecidedBy = "") : IRequest<Unit>;
