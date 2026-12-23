using Kintsugi.Application.LogCollections;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.Common.Interfaces;

public interface ILogCollectionRepository
{
    Task AddAsync(LogCollection collection, CancellationToken cancellationToken);

    /// <summary>One collection, tracked, with its content.</summary>
    Task<LogCollection?> GetByIdAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>The newest collection for a host still waiting for, or being read by, an agent (by its stored status;
    /// the caller checks <c>IsActiveAt</c>).</summary>
    Task<LogCollection?> GetOpenForHostAsync(Guid hostId, CancellationToken cancellationToken);

    /// <summary>The oldest request an agent can pick up now, tracked.</summary>
    Task<LogCollection?> GetCollectableForHostAsync(Guid hostId, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>The newest collection for a host, without its content: what the page polls.</summary>
    Task<LogCollectionSummary?> GetLatestSummaryForHostAsync(Guid hostId, CancellationToken cancellationToken);

    /// <summary>The newest completed collection for a host, with its content.</summary>
    Task<LogCollection?> GetLatestCompletedForHostAsync(Guid hostId, CancellationToken cancellationToken);

    /// <summary>The hardware facts from the newest completed collection that carried any, without the log: an administrator's
    /// own Collect logs, which asks for none, must not hide what the last investigation found.</summary>
    Task<LogCollectionHardware?> GetLatestHardwareForHostAsync(Guid hostId, CancellationToken cancellationToken);

    /// <summary>Whether any collection for the host, requested at or after <paramref name="sinceUtc"/>, carried the in-place repair
    /// install (<see cref="LogCollection.RepairInstallAction"/>), by whoever asked and whatever became of it.</summary>
    Task<bool> HasRepairInstallSinceAsync(Guid hostId, DateTimeOffset sinceUtc, CancellationToken cancellationToken);

    Task DeleteAsync(LogCollection collection, CancellationToken cancellationToken);

    /// <summary>Withdraws a request **only if no agent has claimed it**: <c>DELETE ... WHERE Status = 'Requested'</c>. False when a row was not deleted, which means a PC
    /// claimed it between the caller's read and now; <paramref name="collection"/> is then reloaded, so it shows the claim. An unconditional delete lost that claim (IP-1342 fourth review).</summary>
    Task<bool> WithdrawIfUnclaimedAsync(LogCollection collection, CancellationToken cancellationToken);

    Task<int> DeleteOlderThanAsync(DateTimeOffset cutoffUtc, CancellationToken cancellationToken);
}
