using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.Common.Interfaces;

/// <summary>What Falcon says is applied to one device's sensor update: the policy id, whether it has been applied, and the
/// uninstall protection in force (<c>ENABLED</c>, <c>DISABLED</c>, <c>MAINTENANCE_MODE</c>, or null when it does not say).</summary>
public record FalconDevicePolicy(string? PolicyId, bool Applied, string? UninstallProtection);

/// <summary>
/// The Falcon calls of the CrowdStrike repair route (IP-1342), and nothing else. Each one touches either the one device it is
/// given or an object the route made: the delete calls take the name the route gave the object and refuse to delete anything
/// Falcon says is called something else, so a stored id that was ever wrong cannot remove somebody's own policy or group.
/// Failures are <c>ExternalServiceException</c>; a 403 is a <c>FalconScopeMissingException</c> that names the scope in words.
/// </summary>
public interface IFalconRepairRouteClient
{
    Task<string> CreateStaticHostGroupAsync(string name, CancellationToken cancellationToken);

    Task AddHostToGroupAsync(string groupId, string deviceId, CancellationToken cancellationToken);

    /// <summary>A Windows sensor update policy with uninstall protection DISABLED and the given sensor version, not yet applied to anything.</summary>
    Task<string> CreateUninstallProtectionOffPolicyAsync(string name, string sensorVersion, CancellationToken cancellationToken);

    /// <summary>Enables the policy and assigns the group to it.</summary>
    Task AssignGroupToPolicyAsync(string policyId, string groupId, CancellationToken cancellationToken);

    /// <summary>Puts the policy first in Windows sensor update precedence, leaving every other policy (the platform default, which cannot be
    /// ordered, excepted) in the order Falcon lists it. Checks that order is really precedence order before it changes anything, and reads it
    /// back afterwards; either mismatch throws <c>FalconPrecedenceException</c>.</summary>
    Task SetPolicyFirstInPrecedenceAsync(string policyId, CancellationToken cancellationToken);

    Task<FalconDevicePolicy?> GetDevicePolicyAsync(string deviceId, CancellationToken cancellationToken);

    /// <summary>Disables, then deletes, the policy, but only if Falcon says it is called <paramref name="expectedName"/>. A policy already gone is not an error.</summary>
    Task DeletePolicyAsync(string policyId, string expectedName, CancellationToken cancellationToken);

    /// <summary>Deletes the group, but only if Falcon says it is called <paramref name="expectedName"/>. A group already gone is not an error.</summary>
    Task DeleteHostGroupAsync(string groupId, string expectedName, CancellationToken cancellationToken);
}

public interface IFalconRepairRouteRepository
{
    Task AddAsync(FalconRepairRoute route, CancellationToken cancellationToken);

    Task<FalconRepairRoute?> GetByIdAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Every route that is still open, tracked, oldest first.</summary>
    Task<IReadOnlyList<FalconRepairRoute>> GetOpenAsync(CancellationToken cancellationToken);

    /// <summary>The newest route for the host, open or not.</summary>
    Task<FalconRepairRoute?> GetLatestForHostAsync(Guid hostId, CancellationToken cancellationToken);

    /// <summary>Stores the Falcon group id on the route **without the concurrency token**, with <c>WHERE Id = @id AND GroupId IS NULL</c>, so an administrator's
    /// cancel that landed first can never make the save fail and lose the id of an object Falcon already made. The route is reloaded afterwards, so the caller
    /// sees whatever the other change was (IP-1342 fourth review). False when the id was already set.</summary>
    Task<bool> SaveGroupIdAsync(FalconRepairRoute route, string groupId, CancellationToken cancellationToken);

    /// <summary>The same for the policy id (<c>WHERE Id = @id AND PolicyId IS NULL</c>).</summary>
    Task<bool> SavePolicyIdAsync(FalconRepairRoute route, string policyId, CancellationToken cancellationToken);

    /// <summary>Forgets everything read or changed and not saved. After an unexpected failure on one route, so what that route half-did is
    /// not saved with the next one's changes.</summary>
    void DiscardUnsavedChanges();

    /// <summary>Whether this host has an open route: what stops its removal, and the hostname merge, while one is.</summary>
    Task<bool> HasOpenForHostAsync(Guid hostId, CancellationToken cancellationToken);

    /// <summary>Takes the one lock that serialises starting a route and the background pass, across server replicas too. With
    /// <paramref name="wait"/> false it returns null when somebody else holds it. Disposing releases it. It is a session lock, not a transaction: everything saved while it is held commits at once.</summary>
    Task<IFalconRepairRouteLock?> LockAsync(bool wait, CancellationToken cancellationToken);

    /// <summary>The newest failure on any route whose text says a Falcon scope is missing; what the Falcon settings screen shows.</summary>
    Task<FalconRepairRoute?> GetLatestScopeFailureAsync(CancellationToken cancellationToken);
}

/// <summary>The lock <see cref="IFalconRepairRouteRepository.LockAsync"/> takes. Disposing it releases it. It holds no transaction.</summary>
public interface IFalconRepairRouteLock : IAsyncDisposable
{
}
