using MediatR;
using Kintsugi.Application.ForcedPatchRuns;

namespace Kintsugi.Application.SoftwareTitles.Commands.InstallSoftwareTitleOnHost;

/// <summary>
/// The host page's "Install software": installs one Required or Self-service title on one host now, whether or
/// not the title is assigned to it. Run now cannot do this. It acts on every pending host at once and refuses
/// Self-service titles, so before this the only way to put a Self-service title such as HTW Capture on one
/// machine was to make it Required everywhere.
/// </summary>
/// <remarks>
/// It is a forced run for that host alone, by the title's name. What makes the agent act on a Self-service
/// title is on the work list's side (<c>GetUpgradeStatusesQueryHandler</c>): while the forced run lives, this
/// host is served the title's row as an ordinary install. So the agent still verifies the same signed script it
/// would run at check-in, and nothing new had to reach the agents.
/// </remarks>
/// <param name="RequestedBy">The signed-in administrator, from the session; never from the body.</param>
public record InstallSoftwareTitleOnHostCommand(Guid Id, Guid HostId, string? RequestedBy = null) : IRequest<RequestForcedPatchRunsResult>;
