using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.Common.Interfaces;

public interface ILapsRepository
{
    /// <summary>The saved fleet policy, or null when none has been saved (<see cref="LapsSettings.Defaults"/> applies).</summary>
    Task<LapsSettings?> GetSettingsAsync(CancellationToken cancellationToken);

    Task AddSettingsAsync(LapsSettings settings, CancellationToken cancellationToken);

    Task<HostLocalAdmin?> GetHostAdminAsync(Guid hostId, CancellationToken cancellationToken);

    Task<IReadOnlyList<HostLocalAdmin>> GetAllHostAdminsAsync(CancellationToken cancellationToken);

    Task AddHostAdminAsync(HostLocalAdmin row, CancellationToken cancellationToken);

    /// <summary>A machine's escrowed passwords, newest first, matched by <b>serial number</b> (the certificate CN the agent route
    /// has checked), not host id, so a machine removed and enrolled again picks its rows back up. Tracked.</summary>
    Task<IReadOnlyList<LocalAdminPassword>> GetPasswordsForSerialAsync(string serialNumber, CancellationToken cancellationToken);

    /// <summary>The rows linked to <paramref name="hostId"/>, tracked, for the removal request to stamp.</summary>
    Task<IReadOnlyList<LocalAdminPassword>> GetTrackedPasswordsForHostAsync(Guid hostId, CancellationToken cancellationToken);

    Task<LocalAdminPassword?> GetPasswordAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>The lookup: by serial number or hostname (contains, case-insensitive), removed hosts included, at most
    /// <paramref name="limit"/>, newest first. Never tracked.</summary>
    Task<IReadOnlyList<LocalAdminPassword>> SearchPasswordsAsync(string term, int limit, CancellationToken cancellationToken);

    /// <summary>Rows retention may delete (<see cref="LocalAdminPassword.IsExpired"/>), tracked.</summary>
    Task<IReadOnlyList<LocalAdminPassword>> GetExpiredPasswordsAsync(DateTimeOffset cutoffUtc, CancellationToken cancellationToken);

    /// <summary>Appends to the reveal record, which nothing deletes from.</summary>
    Task AddRevealAsync(LocalAdminPasswordReveal reveal, CancellationToken cancellationToken);

    Task AddPasswordAsync(LocalAdminPassword password, CancellationToken cancellationToken);

    void RemovePasswords(IEnumerable<LocalAdminPassword> passwords);
}
