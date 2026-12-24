using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.Common.Interfaces;

public interface IHostPackageDependantsRepository
{
    /// <summary>Makes the host's held rows exactly these: one per source package, the rest removed. Saved by the unit of work.</summary>
    Task ReplaceForHostAsync(Guid hostId, IReadOnlyDictionary<string, IReadOnlyList<string>> dependants, DateTimeOffset reportedAtUtc,
        CancellationToken cancellationToken);

    Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> GetForHostAsync(Guid hostId, CancellationToken cancellationToken);
}
