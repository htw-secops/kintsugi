using Kintsugi.Domain.Common;
using Kintsugi.Domain.Exceptions;

namespace Kintsugi.Domain.Entities;

/// <summary>
/// Singleton: whether Kintsugi investigates an Unstable device by itself, and where it says what it found.
/// </summary>
/// <remarks>
/// <b>Off until an administrator turns it on</b>, like Vanta: it collects a device's log without anyone asking and
/// sends excerpts to the AI provider, which is a decision for each deployment. The webhook is a credential (anyone
/// holding a Slack incoming-webhook address can post to that channel), so it is write-only on the API, like every
/// other secret in settings.
/// </remarks>
public class DeviceInvestigationSettings : BaseEntity
{
    public bool Enabled { get; private set; }

    /// <summary>A Slack incoming webhook. A Google Chat space webhook takes the same <c>{"text": …}</c> post.</summary>
    public string? SlackWebhookUrl { get; private set; }

    /// <summary>Where the alert for a new exploited CVE goes, when that should be a different channel from
    /// <see cref="SlackWebhookUrl"/>. Blank means the same webhook. A credential like the other, so write-only on the API.</summary>
    public string? CveAlertWebhookUrl { get; private set; }

    /// <summary>The admin UI's own address, so the alert can link to the device report. Not
    /// <c>AGENT_API_BASE_URL</c>: see <c>VantaSettings.ConsoleBaseUrl</c>, which is the same thing for the same reason.</summary>
    public string? ConsoleBaseUrl { get; private set; }

    /// <summary>Whether an investigation of a Windows device schedules Windows Memory Diagnostic for its next restart. The agent
    /// tells the person first, and nothing forces the restart. **Off by default**: on the HP test laptop (ProBook 4 G1i) the
    /// test left the machine switched off and logged no result, twice, once scheduled by the agent and once by Microsoft's
    /// own <c>mdsched.exe</c> (1 Dec 2026). Turn it on to try another maker's models.</summary>
    public bool ScheduleMemoryTest { get; private set; }

    /// <summary>Whether an investigation of a Windows device installs the firmware and driver updates Windows Update offers it.
    /// Only what Windows Update offers, never a maker's tool, applied at the person's next restart. On by default (Shane,
    /// 30 Nov 2026: "kintsugi [should] try and fix it as much as possible").</summary>
    public bool InstallDeviceUpdates { get; private set; } = true;

    /// <summary>Whether the repair ladder's second step installs an HP device's newest BIOS from Kintsugi's own signed copy of
    /// HP's package, when Windows Update has not offered it yet: no maker tool on the device, and only a release at least 14
    /// days old. **Off by default** (Shane, 2 Dec 2026): it flashes firmware with nobody approving the package.</summary>
    public bool InstallMakerBios { get; private set; }

    /// <summary>Whether the repair ladder's third step runs on a Windows device that kept crashing: DISM, SFC and a disk
    /// scan. On by default, like the updates, because Shane wants Kintsugi to try every repair it can (2 Dec 2026); off,
    /// the ladder passes over it.</summary>
    public bool RepairSystemFiles { get; private set; } = true;

    /// <summary>Whether the repair ladder's fourth step runs: Windows reinstalled over itself from Kintsugi's ISO, keeping
    /// apps and files, finished at a restart. On by default for the same reason; off, the ladder passes over it.</summary>
    public bool ReinstallWindows { get; private set; } = true;

    /// <summary>When the daily Failed Updates digest last reached the webhook (IP-1192). Stamped only after the webhook
    /// accepted it, and kept here so a deploy cannot make it post twice in a day.</summary>
    public DateTimeOffset? FailureDigestPostedUtc { get; private set; }

    public void MarkFailureDigestPosted(DateTimeOffset postedUtc)
    {
        FailureDigestPostedUtc = postedUtc;
        MarkUpdated();
    }

    private DeviceInvestigationSettings()
    {
    }

    /// <param name="slackWebhookUrl">Null or blank keeps the stored one; the page never receives it to send back.</param>
    public static DeviceInvestigationSettings Create(
        bool enabled, string? slackWebhookUrl, string? consoleBaseUrl, bool scheduleMemoryTest = false, bool installDeviceUpdates = true,
        bool repairSystemFiles = true, bool reinstallWindows = true, bool installMakerBios = false, string? cveAlertWebhookUrl = null)
    {
        var settings = new DeviceInvestigationSettings();
        settings.Apply(enabled, slackWebhookUrl, consoleBaseUrl, scheduleMemoryTest, installDeviceUpdates, repairSystemFiles, reinstallWindows, installMakerBios, cveAlertWebhookUrl);
        return settings;
    }

    public void Update(
        bool enabled, string? slackWebhookUrl, string? consoleBaseUrl, bool clearSlackWebhook, bool scheduleMemoryTest = false, bool installDeviceUpdates = true,
        bool repairSystemFiles = true, bool reinstallWindows = true, bool installMakerBios = false, string? cveAlertWebhookUrl = null,
        bool clearCveAlertWebhook = false)
    {
        if (clearSlackWebhook)
        {
            SlackWebhookUrl = null;
        }

        if (clearCveAlertWebhook)
        {
            CveAlertWebhookUrl = null;
        }

        Apply(enabled, slackWebhookUrl, consoleBaseUrl, scheduleMemoryTest, installDeviceUpdates, repairSystemFiles, reinstallWindows, installMakerBios, cveAlertWebhookUrl);
        MarkUpdated();
    }

    /// <summary>The fixes an investigation of a Windows device asks its agent for, as <c>LogCollection</c> action names.</summary>
    public IReadOnlyList<string> Fixes =>
        [.. ScheduleMemoryTest ? [LogCollection.MemoryTestAction] : Array.Empty<string>(), .. InstallDeviceUpdates ? [LogCollection.DeviceUpdatesAction] : Array.Empty<string>()];

    private void Apply(
        bool enabled, string? slackWebhookUrl, string? consoleBaseUrl, bool scheduleMemoryTest, bool installDeviceUpdates, bool repairSystemFiles, bool reinstallWindows,
        bool installMakerBios, string? cveAlertWebhookUrl)
    {
        Enabled = enabled;
        InstallMakerBios = installMakerBios;
        ScheduleMemoryTest = scheduleMemoryTest;
        InstallDeviceUpdates = installDeviceUpdates;
        RepairSystemFiles = repairSystemFiles;
        ReinstallWindows = reinstallWindows;
        SlackWebhookUrl = HttpsUrl(slackWebhookUrl, "The Slack webhook") ?? SlackWebhookUrl;
        CveAlertWebhookUrl = HttpsUrl(cveAlertWebhookUrl, "The CVE alert webhook") ?? CveAlertWebhookUrl;
        ConsoleBaseUrl = HttpsUrl(consoleBaseUrl, "This server's address")?.TrimEnd('/');
    }

    public static string? HttpsUrl(string? value, string field)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
        {
            throw new DomainException($"{field} must be an absolute https:// URL.");
        }

        return trimmed;
    }
}
