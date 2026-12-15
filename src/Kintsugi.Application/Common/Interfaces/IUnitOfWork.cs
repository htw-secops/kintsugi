namespace Kintsugi.Application.Common.Interfaces;

public interface IUnitOfWork
{
    Task<int> SaveChangesAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Forgets every change not yet saved, so a caller whose save failed can record that failure in a fresh
    /// save instead of retrying the one that broke. Tracked entities are detached: read them again after.
    /// </summary>
    void DiscardChanges();

    /// <summary>
    /// Whether <paramref name="exception"/> (thrown by <see cref="SaveChangesAsync"/>) is the database refusing a duplicate on a
    /// unique index (Postgres 23505). For the rare handler whose retry or race legitimately meets its own earlier write, such as a
    /// location batch sent twice at once; every other failure stays a failure.
    /// </summary>
    bool IsUniqueViolation(Exception exception);
}
