using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Application.SecurityAgents;

/// <summary>
/// One word for a host's security agent coverage, worked out from what the host's agent last reported and
/// which providers the server expects. Pure, like <c>WindowsPatchCompliance</c>.
/// </summary>
public static class SecurityAgentCoverage
{
    public const string Ok = "OK";
    public const string Missing = "MISSING";
    public const string Stopped = "STOPPED";
    public const string Degraded = "DEGRADED";
    public const string Unknown = "UNKNOWN";

    /// <summary>The worst state among the expected providers, with the provider that caused it. Null when nothing
    /// is expected. An expected provider that was never reported is UNKNOWN, not MISSING: an older agent says
    /// nothing, and "nothing" is not "not installed".</summary>
    public static (string State, string Reason)? Of(IReadOnlyList<string> expected, IReadOnlyCollection<HostSecurityAgent> reported)
    {
        if (expected.Count == 0)
        {
            return null;
        }

        (string State, string Reason) worst = (Ok, "All expected security agents are running.");
        foreach (var provider in expected)
        {
            var row = reported.FirstOrDefault(r => string.Equals(r.Provider, provider, StringComparison.OrdinalIgnoreCase));
            var (state, reason) = row is null
                ? (Unknown, $"{provider}: not reported yet.")
                : (StateOf(row.Status), $"{provider}: {row.Status.ToString().ToLowerInvariant()}" + (row.StatusReason is null ? "." : $" ({row.StatusReason})."));
            if (Rank(state) > Rank(worst.State))
            {
                worst = (state, reason);
            }
        }

        return worst;
    }

    private static string StateOf(SecurityAgentStatus status) => status switch
    {
        SecurityAgentStatus.Ok => Ok,
        SecurityAgentStatus.Stopped => Stopped,
        SecurityAgentStatus.Missing => Missing,
        SecurityAgentStatus.Degraded => Degraded,
        _ => Unknown,
    };

    private static int Rank(string state) => state switch
    {
        Missing => 4,
        Stopped => 3,
        Degraded => 2,
        Unknown => 1,
        _ => 0,
    };
}
