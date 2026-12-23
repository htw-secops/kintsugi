using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.Common.Interfaces;

public interface IForcedPatchRunRepository
{
    /// <summary>The row already outstanding for this (host, application, platform), if there is one
    /// — what a second press of "Patch now" renews rather than duplicating. Deliberately excludes a
    /// row an agent has already collected: that instruction has been delivered and is being carried
    /// out, so forcing the same application again is a new instruction, not an extension of the old
    /// one. See the remarks on <see cref="Domain.Entities.ForcedPatchRun.Renew"/>, which is the
    /// other half of that decision.</summary>
    Task<ForcedPatchRun?> GetOutstandingAsync(Guid hostId, string applicationName, string platform, CancellationToken cancellationToken);

    /// <summary>Everything one host should be handed right now: raised, not yet collected, not yet
    /// expired. The caller stamps them collected — see <c>ClaimForcedPatchRunsCommandHandler</c>.</summary>
    Task<IReadOnlyList<ForcedPatchRun>> GetCollectableForHostAsync(Guid hostId, DateTimeOffset asOfUtc, CancellationToken cancellationToken);

    /// <summary>Every instruction to this host that has not expired, collected or not. Collected rows count
    /// because an agent claims its forced runs before it fetches the work list it acts from, so the work list
    /// reading only uncollected ones would never see a push — see <c>GetUpgradeStatusesQueryHandler</c>.</summary>
    Task<IReadOnlyList<ForcedPatchRun>> GetUnexpiredForHostAsync(Guid hostId, DateTimeOffset asOfUtc, CancellationToken cancellationToken);

    /// <summary>Every unexpired instruction for every host, collected or not: <see cref="GetUnexpiredForHostAsync"/> for the
    /// whole fleet in one read, for the remediation planner.</summary>
    Task<IReadOnlyList<ForcedPatchRun>> GetUnexpiredAsync(DateTimeOffset asOfUtc, CancellationToken cancellationToken);

    /// <summary>The newest run of this name for the host that an agent has collected (whenever it was raised, expired or not),
    /// or null: what the chase pass reads to see whether a Patch now was carried out and the PC is still behind.</summary>
    Task<ForcedPatchRun?> GetLatestCollectedAsync(Guid hostId, string applicationName, CancellationToken cancellationToken);

    Task AddAsync(ForcedPatchRun run, CancellationToken cancellationToken);
}
