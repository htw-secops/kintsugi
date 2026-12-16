using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.Common.Interfaces;

public interface IHostLocationRepository
{
    /// <summary>Which of these capture times the host already has a reading for, so a re-sent batch adds nothing.</summary>
    Task<IReadOnlySet<DateTimeOffset>> GetExistingCapturedAsync(Guid hostId, IReadOnlyCollection<DateTimeOffset> capturedUtc, CancellationToken cancellationToken);

    Task AddRangeAsync(IEnumerable<HostLocation> readings, CancellationToken cancellationToken);

    /// <summary>Each host's newest reading captured at or after <paramref name="sinceUtc"/>, one per host, read-only.</summary>
    Task<IReadOnlyList<HostLocation>> GetLatestPerHostAsync(DateTimeOffset sinceUtc, CancellationToken cancellationToken);

    /// <summary>A host's readings captured in the span, oldest first, read-only.</summary>
    Task<IReadOnlyList<HostLocation>> GetForHostAsync(Guid hostId, DateTimeOffset fromUtc, DateTimeOffset toUtc, CancellationToken cancellationToken);

    /// <summary>A host's newest reading at or after <paramref name="sinceUtc"/>, or null.</summary>
    Task<HostLocation?> GetLatestForHostAsync(Guid hostId, DateTimeOffset sinceUtc, CancellationToken cancellationToken);

    Task<int> DeleteOlderThanAsync(DateTimeOffset cutoffUtc, CancellationToken cancellationToken);
}
