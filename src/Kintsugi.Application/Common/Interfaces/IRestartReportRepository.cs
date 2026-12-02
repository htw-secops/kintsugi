using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.Common.Interfaces;

public interface IRestartReportRepository
{
    Task<bool> ExistsAsync(Guid hostId, DateTimeOffset requiredAtUtc, CancellationToken cancellationToken);

    Task AddAsync(RestartReport report, CancellationToken cancellationToken);
}
