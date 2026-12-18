using MediatR;

namespace Kintsugi.Application.Autonomy.Queries.GetSystemUpdateStatus;

/// <summary>Where the Macs, or the Linux machines, stand on operating system updates. <paramref name="System"/> is "macOS" or "Linux".</summary>
public record GetSystemUpdateStatusQuery(string System) : IRequest<SystemUpdateStatusDto>;
