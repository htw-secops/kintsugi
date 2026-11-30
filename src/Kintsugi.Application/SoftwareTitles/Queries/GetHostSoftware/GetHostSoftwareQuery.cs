using MediatR;

namespace Kintsugi.Application.SoftwareTitles.Queries.GetHostSoftware;

/// <summary>What the host page's Install software dialog lists: every Required and Self-service title for the
/// host's OS, assigned to it or not, with where the host stands on each.</summary>
public record GetHostSoftwareQuery(Guid HostId) : IRequest<IReadOnlyList<HostSoftwareTitleDto>>;
