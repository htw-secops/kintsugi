using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Application.Common.Interfaces;

public interface ISoftwareTitleRepository
{
    Task<IReadOnlyList<SoftwareTitle>> GetAllAsync(CancellationToken cancellationToken);

    Task<SoftwareTitle?> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>The title stored under this (name, platform bucket), ignoring the name's case. With an OS
    /// bucket as <paramref name="platform"/> it can only find a custom title, since a package-manager
    /// title's bucket is its manager's. Either role's: an end-user title and a servers' one may share a name and platform
    /// (IP-1141), and then share the one script stored under that (name, platform), so a lookup for the script needs no
    /// role. The end-user one when there are both.</summary>
    Task<SoftwareTitle?> FindAsync(string name, string platform, CancellationToken cancellationToken);

    /// <summary>The title stored under this (name, platform bucket, role) — the unique key — ignoring the name's case.</summary>
    Task<SoftwareTitle?> FindAsync(string name, string platform, HostRole role, CancellationToken cancellationToken);

    /// <summary>Whether any title names this secret — what stops a secret in use being deleted.</summary>
    Task<bool> AnyUsesSecretAsync(string secretName, CancellationToken cancellationToken);

    Task AddAsync(SoftwareTitle title, CancellationToken cancellationToken);

    void Remove(SoftwareTitle title);
}
