using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.Common.Interfaces;

public interface IRestartPolicyRepository
{
    /// <summary>The saved fleet policy, or null when none has been saved (the defaults apply).</summary>
    Task<RestartPolicySettings?> GetSettingsAsync(CancellationToken cancellationToken);

    Task AddSettingsAsync(RestartPolicySettings settings, CancellationToken cancellationToken);

    Task<IReadOnlyList<RestartDepartmentRule>> GetRulesAsync(CancellationToken cancellationToken);

    /// <summary>Replaces every rule with <paramref name="rules"/>.</summary>
    Task ReplaceRulesAsync(IReadOnlyList<RestartDepartmentRule> rules, CancellationToken cancellationToken);
}
