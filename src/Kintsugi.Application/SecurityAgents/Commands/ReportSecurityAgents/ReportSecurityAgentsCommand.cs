using System.Text.Json;
using System.Text.Json.Serialization;
using MediatR;
using Kintsugi.Application.Common.Interfaces;

namespace Kintsugi.Application.SecurityAgents.Commands.ReportSecurityAgents;

/// <param name="Provider">A provider id such as <c>crowdstrike_falcon</c>.</param>
/// <param name="Status"><c>ok</c>, <c>stopped</c>, <c>missing</c>, <c>degraded</c> or <c>unknown</c>.</param>
/// <param name="StatusReason">Null, or <c>access_denied</c>, <c>timeout</c>, <c>not_found</c>, <c>parse_error</c>,
/// <c>unsupported_platform</c>.</param>
/// <param name="DeviceId">The device's id in the vendor's tool. Never a tenant or customer id.</param>
/// <param name="CloudConnected">Null when the platform cannot say.</param>
/// <param name="Detail">Optional vendor-specific facts. Nothing depends on them.</param>
public record SecurityAgentInput(
    [property: JsonPropertyName("provider")] string Provider,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("status_reason")] string? StatusReason,
    [property: JsonPropertyName("version")] string? Version,
    [property: JsonPropertyName("device_id")] string? DeviceId,
    [property: JsonPropertyName("cloud_connected")] bool? CloudConnected,
    [property: JsonPropertyName("checked_at")] DateTimeOffset CheckedAt,
    [property: JsonPropertyName("detail")] JsonElement? Detail = null);

/// <summary>
/// The agent's report of every security agent it checked: the whole current list, so a provider missing from it
/// is one the agent no longer checks. Sent with the agent's client certificate (<c>POST /api/security-agents</c>).
/// An agent from before this existed never sends it. Its own route rather than a field on the check-in, so the
/// check-in does not change and the report can follow its own cache. <c>InstallEnabled</c> says whether the device has the
/// <c>security-agent-install-enabled</c> file; an older agent leaves it out (null).
/// </summary>
public record ReportSecurityAgentsCommand(
    string SerialNumber,
    [property: JsonPropertyName("security_agents")] IReadOnlyList<SecurityAgentInput> Agents,
    [property: JsonPropertyName("security_agent_install_enabled")] bool? InstallEnabled = null)
    : IRequest<int>, IAgentScopedRequest;
