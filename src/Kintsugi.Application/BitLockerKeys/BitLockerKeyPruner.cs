using Kintsugi.Application.Common.Interfaces;

namespace Kintsugi.Application.BitLockerKeys;

/// <summary>Deletes escrowed keys past their retention, once a day from <c>HostEventPruneBackgroundService</c>.</summary>
public class BitLockerKeyPruner
{
    /// <summary>
    /// How long a superseded key, or a removed host's key, is kept. Long enough for a laptop left in a drawer or restored
    /// from an old image to come back; the owner said "keep" and 12 months is a pick (IP-1157), so change it here.
    /// </summary>
    public const int RetentionMonths = 12;

    private readonly IBitLockerKeyRepository _keys;
    private readonly IUnitOfWork _unitOfWork;

    public BitLockerKeyPruner(IBitLockerKeyRepository keys, IUnitOfWork unitOfWork)
    {
        _keys = keys;
        _unitOfWork = unitOfWork;
    }

    /// <returns>How many keys were deleted. Their reveals stay in <c>bitlocker_key_reveals</c>.</returns>
    public async Task<int> PruneAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var expired = await _keys.GetExpiredAsync(now.AddMonths(-RetentionMonths), cancellationToken);
        foreach (var key in expired)
        {
            _keys.Remove(key);
        }

        if (expired.Count > 0)
        {
            await _unitOfWork.SaveChangesAsync(cancellationToken);
        }

        return expired.Count;
    }
}
