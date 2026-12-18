using MediatR;

namespace Kintsugi.Application.Autonomy.Queries.GetWindowsUpdateStatus;

/// <summary>Where the Windows PCs stand against the newest monthly update, with the PCs that are not current.</summary>
public record GetWindowsUpdateStatusQuery : IRequest<WindowsUpdateStatusDto>;
