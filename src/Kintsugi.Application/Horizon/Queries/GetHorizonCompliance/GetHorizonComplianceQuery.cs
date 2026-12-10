using System.Text.Json.Serialization;
using MediatR;

namespace Kintsugi.Application.Horizon.Queries.GetHorizonCompliance;

/// <summary>Compliance per device for the Horizon board report: one row per end-user device, keyed by serial number.
/// Servers are left out (IP-1129, <c>Hosts.FleetFigures</c>): the report's figure is the fleet's.</summary>
public record GetHorizonComplianceQuery : IRequest<IReadOnlyList<HorizonComplianceRow>>;

/// <summary>
/// One device. The names are snake_case on the wire, as the Horizon report asks for them, and are a contract with that
/// report: rename one and the report reads nothing. <see cref="Build"/> is the running build with its update revision
/// (<c>"26200.9457"</c>), the same value <c>Host.OperatingSystemVersionId</c> holds. <see cref="ComplianceStatus"/> is
/// <c>WindowsPatchCompliance</c>'s verdict, so the report and the Hosts screen cannot disagree; null for a host that is
/// not Windows, which has no verdict. <see cref="RebootRequired"/> is false both for "no restart needed" and for an agent
/// that does not report it, because the server keeps no difference between the two.
/// </summary>
public record HorizonComplianceRow(
    [property: JsonPropertyName("serial")] string Serial,
    [property: JsonPropertyName("hostname")] string Hostname,
    [property: JsonPropertyName("build")] string? Build,
    [property: JsonPropertyName("compliance_status")] string? ComplianceStatus,
    [property: JsonPropertyName("reboot_required")] bool RebootRequired,
    [property: JsonPropertyName("last_seen")] DateTimeOffset? LastSeen);
