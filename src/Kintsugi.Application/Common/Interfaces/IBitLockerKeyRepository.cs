using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.Common.Interfaces;

public interface IBitLockerKeyRepository
{
    /// <summary>Every key escrowed under this serial number, current or not, tracked: what a report updates.</summary>
    Task<IReadOnlyList<BitLockerRecoveryKey>> GetForSerialAsync(string serialNumber, CancellationToken cancellationToken);

    /// <summary>Tracked, for a reveal.</summary>
    Task<BitLockerRecoveryKey?> GetByIdAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>One host's keys, read-only, for its host page.</summary>
    Task<IReadOnlyList<BitLockerRecoveryKey>> GetForHostAsync(Guid hostId, CancellationToken cancellationToken);

    /// <summary>Keys whose protector ID starts with <paramref name="term"/> (with or without the brace), or whose serial
    /// number or hostname contains it, ignoring case; removed hosts' keys included. At most <paramref name="limit"/>.</summary>
    Task<IReadOnlyList<BitLockerRecoveryKey>> SearchAsync(string term, int limit, CancellationToken cancellationToken);

    /// <summary>The hosts holding at least one current key: the "Key not escrowed" signal's other half.</summary>
    Task<IReadOnlySet<Guid>> GetHostIdsWithCurrentKeyAsync(CancellationToken cancellationToken);

    /// <summary>A host's keys, tracked, so its removal can start their retention clock.</summary>
    Task<IReadOnlyList<BitLockerRecoveryKey>> GetTrackedForHostAsync(Guid hostId, CancellationToken cancellationToken);

    /// <summary>Rows superseded, or whose host was removed, before <paramref name="cutoffUtc"/>, tracked for deletion.</summary>
    Task<IReadOnlyList<BitLockerRecoveryKey>> GetExpiredAsync(DateTimeOffset cutoffUtc, CancellationToken cancellationToken);

    Task AddAsync(BitLockerRecoveryKey key, CancellationToken cancellationToken);

    void Remove(BitLockerRecoveryKey key);

    Task AddRevealAsync(BitLockerKeyReveal reveal, CancellationToken cancellationToken);
}
