using System.Text.Json;

namespace Kintsugi.Application.Hosts;

/// <summary>
/// Why a Windows PC below the patching policy's target release is not being upgraded, in an administrator's words, from the
/// <c>featureUpgrade</c> part of the agent's <c>windowsUpdateState</c> (<c>feature_repair.rs</c>'s <c>Report</c>, IP-1125).
/// The agent sends it only while Windows Update offers the PC no upgrade up to the target. Shown on the host's page
/// (<see cref="HostDto.WindowsUpgrade"/>) and after the <see cref="WindowsPatchCompliance.UnsupportedOs"/> reason.
/// </summary>
/// <remarks>
/// The state is kept as text (<c>Host.WindowsUpdateStateJson</c>), so nothing here is trusted to be well formed: anything
/// unreadable is no status, never an error on the Hosts list. The class words are <c>feature_repair::Class::word</c>:
/// <c>notEligible</c>, <c>heldByMicrosoft</c>, <c>noVerdict</c>, <c>verdictFine</c>. The ISO step's outcomes are
/// <c>requested</c>, <c>scheduled</c>, <c>running</c> and <c>staged</c> while it is under way.
/// </remarks>
public static class FeatureUpgradeStatus
{
    /// <summary>The longest agent text passed on, so a strange value cannot fill the Hosts list.</summary>
    private const int MaxReason = 160;

    public static string? Describe(string? windowsUpdateStateJson, string? operatingSystem)
    {
        if (string.IsNullOrWhiteSpace(windowsUpdateStateJson))
        {
            return null;
        }

        JsonElement upgrade;
        try
        {
            using var document = JsonDocument.Parse(windowsUpdateStateJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("featureUpgrade", out var found)
                || found.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            upgrade = found.Clone();
        }
        catch (JsonException)
        {
            return null;
        }

        var target = Text(upgrade, "target");
        var reason = Text(upgrade, "reason");
        var step = Text(upgrade, "step");
        var outcome = Text(upgrade, "stepOutcome");
        var release = operatingSystem?.Contains("Windows 10", StringComparison.OrdinalIgnoreCase) == true || target is null
            ? "Windows 11"
            : $"Windows 11 {target}";

        if (step == "isoUpgrade" && outcome is "requested" or "scheduled" or "running" or "staged")
        {
            return outcome == "staged"
                ? "Upgrading from Kintsugi's Windows ISO: a restart finishes it"
                : "Upgrading from Kintsugi's Windows ISO";
        }

        var status = Text(upgrade, "class") switch
        {
            "notEligible" => reason is null ? $"Not eligible for {release}" : $"Not eligible for {release}: {reason}",
            "heldByMicrosoft" => reason is null
                ? "Microsoft is holding the upgrade back from this model"
                : $"Microsoft is holding the upgrade back from this model ({reason})",
            "noVerdict" when step == "appraiser" && outcome == "failed" =>
                "Kintsugi is repairing Windows' upgrade check: the last repair failed and is tried again every three days",
            "noVerdict" => "Kintsugi is repairing Windows' upgrade check",
            "verdictFine" => $"Windows says this PC is ready for {release}; waiting for Windows Update to offer it",
            _ => null,
        };

        // The agent skips the ISO rung on a PC with CrowdStrike Falcon (feature_repair.rs, FALCON_ISO_SKIP): the one ISO run
        // so far rolled back on Falcon's CSBoot.sys, and why is not understood yet (Shane, 10 Dec 2026).
        return status is not null && Text(upgrade, "isoSkipped") == "crowdstrikeFalcon"
            ? $"{status}. {FalconIsoSkip}"
            : status;
    }

    /// The agent's <c>feature_repair::FALCON_ISO_SKIP</c>, word for word.
    public const string FalconIsoSkip =
        "Kintsugi's ISO upgrade was not tried: CrowdStrike Falcon is present and the one ISO run so far rolled back on it";

    private static string? Text(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var text = value.GetString()?.Trim();
        return string.IsNullOrEmpty(text) ? null : text.Length <= MaxReason ? text : text[..MaxReason];
    }
}
