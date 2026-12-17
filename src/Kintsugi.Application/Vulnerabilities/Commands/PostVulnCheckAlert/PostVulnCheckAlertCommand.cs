using System.Text;
using System.Text.RegularExpressions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.Vulnerabilities.Queries.GetCveImpact;
using MediatR;

namespace Kintsugi.Application.Vulnerabilities.Commands.PostVulnCheckAlert;

/// <summary>Posts one message to the device-investigation webhook (Slack or Google Chat) naming the CVEs VulnCheck just listed
/// that may affect this fleet. It goes to the CVE alert webhook when one is saved, else to the webhook the Failed Updates
/// digest uses, so a channel can be chosen and changed on the Device Investigation screen.</summary>
public record PostVulnCheckAlertCommand(IReadOnlyList<string> CveIds) : IRequest<VulnCheckAlertOutcome>;

/// <param name="Posted">Whether a message went out.</param>
/// <param name="RefusedBy">The exception type name when the webhook did not accept it; never the message, which can carry the address.</param>
public record VulnCheckAlertOutcome(bool Posted, string? RefusedBy = null);

public partial class PostVulnCheckAlertCommandHandler : IRequestHandler<PostVulnCheckAlertCommand, VulnCheckAlertOutcome>
{
    /// <summary>The most CVEs named in one message; the rest are counted. A first run after the token is set can see a hundred.</summary>
    public const int MaxListed = 10;

    private readonly IDeviceInvestigationRepository _settings;
    private readonly ISender _sender;
    private readonly IChatWebhookClient _chat;

    public PostVulnCheckAlertCommandHandler(IDeviceInvestigationRepository settings, ISender sender, IChatWebhookClient chat)
    {
        _settings = settings;
        _sender = sender;
        _chat = chat;
    }

    [GeneratedRegex(@"^CVE-\d{4}-\d{4,}$", RegexOptions.IgnoreCase)]
    private static partial Regex CveShape();

    public async Task<VulnCheckAlertOutcome> Handle(PostVulnCheckAlertCommand request, CancellationToken cancellationToken)
    {
        // No webhook, no post: the Recently listed tab still shows the CVE.
        var settings = await _settings.GetSettingsAsync(cancellationToken);
        if ((settings?.CveAlertWebhookUrl ?? settings?.SlackWebhookUrl) is not { } webhook || request.CveIds.Count == 0)
        {
            return new VulnCheckAlertOutcome(false);
        }

        // The same answer the screen gives, so the alert and the screen cannot disagree. A CVE that is not impacted (every
        // condition checked) is left out; a doubtful one is in, as the screen's rule is that doubt means impacted.
        var hits = new List<CveImpactDto>();
        foreach (var id in request.CveIds.Where(i => CveShape().IsMatch(i)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var impact = await _sender.Send(new GetCveImpactQuery(id), cancellationToken);
            if (impact.Impacted)
            {
                hits.Add(impact);
            }
        }

        if (hits.Count == 0)
        {
            return new VulnCheckAlertOutcome(false);
        }

        hits = hits.OrderBy(h => h.Basis == CveImpactBasis.Confirmed ? 0 : 1).ThenBy(h => h.CveId, StringComparer.Ordinal).ToList();

        var text = new StringBuilder("VulnCheck just listed ")
            .Append(hits.Count).Append(hits.Count == 1 ? " CVE" : " CVEs").AppendLine(" as exploited that may affect this fleet:");
        foreach (var hit in hits.Take(MaxListed))
        {
            var what = $"{Clean(hit.Facts.Vendor)} {Clean(hit.Facts.Product)}".Trim();
            text.Append("• ").Append(hit.CveId.ToUpperInvariant()).Append(what.Length > 0 ? " (" + what + ")" : "").Append(": ")
                .Append(hit.Basis == CveImpactBasis.Confirmed ? "found on your devices" : "may affect you, not confirmed")
                .AppendLine(NothingToInstall(hit) ? ". No newer version is known, so mitigate it" : "");
        }

        if (hits.Count > MaxListed)
        {
            text.Append("…and ").Append(hits.Count - MaxListed).AppendLine(" more.");
        }

        if (settings.ConsoleBaseUrl is { } console)
        {
            text.Append(console).Append("/#/vulnerabilities (Recently listed)");
        }

        try
        {
            await _chat.PostAsync(webhook, text.ToString().TrimEnd(), cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Not retried: the CVE is "new" only on the pass that first saw it. The Recently listed tab still has it.
            return new VulnCheckAlertOutcome(false, ex.GetType().Name);
        }

        return new VulnCheckAlertOutcome(true);
    }

    /// <summary>True only when something is found and every affected installation is known to be current: nothing to patch,
    /// so a person has to mitigate. Any that is behind, or not known, keeps the message silent about it.</summary>
    private static bool NothingToInstall(CveImpactDto hit) =>
        hit.Basis == CveImpactBasis.Confirmed && hit.Fixes.Count > 0 && hit.Fixes.All(f => f.UpdateState == ImpactUpdateState.None);

    /// <summary>Vendor and product come from VulnCheck, which is outsiders' text going into a chat channel where <c>&lt;!channel&gt;</c>
    /// or a link would act. Letters, digits and a few joiners only, cut short.</summary>
    private static string Clean(string? value)
    {
        var kept = new string((value ?? string.Empty).Where(c => char.IsLetterOrDigit(c) || c is ' ' or '.' or '-' or '_' or '+').ToArray()).Trim();
        return kept.Length > 40 ? kept[..40] : kept;
    }
}
