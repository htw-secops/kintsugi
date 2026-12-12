using MediatR;

namespace Kintsugi.Application.SoftwareTitles.Commands.AssignSoftwareTitle;

/// <summary>
/// Sets who a title applies to: every host of its OS, a list of hosts by name, or both. Replaces the
/// previous assignment; an empty one stops the title acting anywhere without deleting it.
/// </summary>
/// <param name="AssignedBy">The signed-in administrator, from the session; never from the body.</param>
/// <param name="ExcludedHostNames">Hosts an all-hosts assignment leaves out (IP-1179), checked like
/// <paramref name="HostNames"/>. Null or empty is none; a non-empty list without <paramref name="AllHosts"/> is refused.
/// Like the rest of the assignment it replaces what was there, so a writer that leaves it out clears the exclusions.</param>
public record AssignSoftwareTitleCommand(
    Guid Id, bool AllHosts, IReadOnlyList<string> HostNames, string? AssignedBy = null, IReadOnlyList<string>? ExcludedHostNames = null)
    : IRequest<SoftwareScreenDto>;
