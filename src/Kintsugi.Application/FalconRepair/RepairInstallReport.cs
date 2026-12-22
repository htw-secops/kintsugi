using System.Text.Json;

namespace Kintsugi.Application.FalconRepair;

public enum RepairInstallOutcome { Repaired, GaveUp }

/// <summary>
/// The Windows agent's word on its in-place repair install, from <c>windowsUpdateState.repairInstall</c> in the check-in (IP-1342): the stage
/// (<c>idle|wanted|running|staged</c>) and how the last one ended (<c>repaired</c> or <c>gaveUp</c>, with when). The CrowdStrike repair route
/// waits for it before it puts Falcon back, instead of guessing from a restart. Hand-mirrored with <c>repair_install::Report</c>; an outcome
/// word this does not know reads as none. See <c>.claude/rules/hand-mirrored-dtos.md</c>.
/// </summary>
public record RepairInstallReport(string? Stage, RepairInstallOutcome? Outcome, DateTimeOffset? OutcomeUtc)
{
    /// <summary>Reads the report out of the host's stored <c>WindowsUpdateStateJson</c>. Null when there is none or it is not well formed.</summary>
    public static RepairInstallReport? Read(string? windowsUpdateStateJson)
    {
        if (string.IsNullOrWhiteSpace(windowsUpdateStateJson))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(windowsUpdateStateJson);
            if (!doc.RootElement.TryGetProperty("repairInstall", out var report) || report.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            string? Text(string name) => report.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            RepairInstallOutcome? outcome = Text("outcome") switch
            {
                "repaired" => RepairInstallOutcome.Repaired,
                "gaveUp" => RepairInstallOutcome.GaveUp,
                _ => null,
            };
            DateTimeOffset? at = DateTimeOffset.TryParse(Text("outcomeUtc"), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var parsed) ? parsed : null;
            return new RepairInstallReport(Text("stage"), outcome, outcome is null ? null : at);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Whether the repair install ended after <paramref name="since"/>. An outcome from before the route's uninstall is history.</summary>
    public bool EndedAfter(DateTimeOffset since) => Outcome is not null && OutcomeUtc is { } at && at > since;
}
