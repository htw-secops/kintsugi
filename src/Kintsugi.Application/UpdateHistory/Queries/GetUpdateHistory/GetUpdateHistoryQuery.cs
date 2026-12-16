using MediatR;

namespace Kintsugi.Application.UpdateHistory.Queries.GetUpdateHistory;

public record GetUpdateHistoryQuery(Guid HostId) : IRequest<UpdateHistoryDto>;
