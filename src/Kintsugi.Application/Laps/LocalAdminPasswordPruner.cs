using Kintsugi.Application.BitLockerKeys;
using Kintsugi.Application.Common.Interfaces;

namespace Kintsugi.Application.Laps;

/// <summary>Deletes a removed host's escrowed local administrator passwords once they are past their retention, once a day from
/// <c>HostEventPruneBackgroundService</c> (IP-1272).</summary>
public class LocalAdminPasswordPruner
{
    /// <summary>The same 12 months as <see cref="BitLockerKeyPruner.RetentionMonths"/>, which says it is a pick and not the
    /// owner's decision. One constant so the two cannot drift.</summary>
    public const int RetentionMonths = BitLockerKeyPruner.RetentionMonths;

    private readonly ILapsRepository _laps;
    private readonly IUnitOfWork _unitOfWork;

    public LocalAdminPasswordPruner(ILapsRepository laps, IUnitOfWork unitOfWork)
    {
        _laps = laps;
        _unitOfWork = unitOfWork;
    }

    /// <returns>How many rows were deleted. Their reveals stay in <c>local_admin_password_reveals</c>, which nothing deletes from.</returns>
    public async Task<int> PruneAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var expired = await _laps.GetExpiredPasswordsAsync(now.AddMonths(-RetentionMonths), cancellationToken);
        if (expired.Count > 0)
        {
            _laps.RemovePasswords(expired);
            await _unitOfWork.SaveChangesAsync(cancellationToken);
        }

        return expired.Count;
    }
}
