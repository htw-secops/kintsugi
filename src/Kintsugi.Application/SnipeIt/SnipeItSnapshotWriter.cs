using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.SnipeIt;

/// <summary>
/// Keeps <c>snipe_it_assets</c> (IP-1320) from the two lists the hourly sync has already read. A read, never a write to Snipe,
/// so it happens in dry runs and when the breaker trips too. Same rule as the asset register and the Falcon pull: a list
/// shorter than <see cref="MinimumShare"/> of the rows held keeps every held row. See "Coverage: CrowdStrike and Snipe-IT
/// against Kintsugi" in src/CLAUDE.md.
/// </summary>
public static class SnipeItSnapshotWriter
{
    public const double MinimumShare = 0.5;

    /// <summary>Replaces the table, or returns the reason it kept it. A serial on a live and an archived asset keeps both rows.</summary>
    public static async Task<string?> WriteAsync(
        ISnipeItAssetSnapshotRepository repository, IUnitOfWork unitOfWork, IReadOnlyList<SnipeItAsset> live,
        IReadOnlyList<SnipeItAsset> archived, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var rows = live.Select(a => (Asset: a, Archived: false))
            .Concat(archived.Select(a => (Asset: a, Archived: true)))
            .GroupBy(x => x.Asset.Id).Select(g => g.First()) // a live asset wins over an archived one sharing its id
            .ToList();
        var held = await repository.GetAllForUpdateAsync(cancellationToken);
        if (rows.Count < held.Count * MinimumShare)
        {
            return $"Snipe-IT listed {rows.Count} assets where {held.Count} are held, fewer than half, so the coverage figures kept the earlier list.";
        }

        var byId = held.ToDictionary(r => r.AssetId);
        foreach (var (a, isArchived) in rows)
        {
            var archivedStatus = isArchived || string.Equals(a.StatusType, "archived", StringComparison.OrdinalIgnoreCase);
            if (byId.Remove(a.Id, out var row))
            {
                row.Replace(a.Serial, a.AssetTag, a.ModelName, a.StatusName, a.StatusType, archivedStatus, a.CategoryId, a.AssignedTo is not null, now);
            }
            else
            {
                await repository.AddAsync(
                    SnipeItAssetSnapshot.Create(a.Id, a.Serial, a.AssetTag, a.ModelName, a.StatusName, a.StatusType, archivedStatus, a.CategoryId, a.AssignedTo is not null, now),
                    cancellationToken);
            }
        }

        repository.Remove(byId.Values);
        try
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            unitOfWork.DiscardChanges();
            return $"The coverage snapshot of Snipe-IT could not be saved ({ex.GetBaseException().GetType().Name}); the earlier list stays.";
        }
    }
}
