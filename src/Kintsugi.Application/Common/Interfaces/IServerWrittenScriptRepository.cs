using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.Common.Interfaces;

/// <summary>The hashes of every package-manager script text a build of this server has written
/// (<see cref="ServerWrittenScript"/>).</summary>
public interface IServerWrittenScriptRepository
{
    Task<IReadOnlyCollection<string>> GetHashesAsync(CancellationToken cancellationToken);

    Task AddAsync(ServerWrittenScript script, CancellationToken cancellationToken);
}
