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

    /// <summary>A host's escrowed passwords, newest first.</summary>
    Task<IReadOnlyList<LocalAdminPassword>> GetPasswordsAsync(Guid hostId, CancellationToken cancellationToken);

    Task AddPasswordAsync(LocalAdminPassword password, CancellationToken cancellationToken);

    void RemovePasswords(IEnumerable<LocalAdminPassword> passwords);
}
