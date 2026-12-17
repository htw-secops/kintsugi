using System.Text;
using Kintsugi.Application.Common.Interfaces;
using MediatR;

namespace Kintsugi.Application.PatchFailures.Commands.PostRepairWaitingAlert;

/// <summary>One drafted repair that is waiting for a person to sign it, and the exploited CVEs it would let Kintsugi fix.</summary>
public record RepairWaiting(string Application, string Platform, IReadOnlyList<string> CveIds);

/// <summary>Posts one message saying a script the AI drafted is waiting for a signature, and which exploited CVEs signing it
/// will fix. A draft is never run until a person signs it, so without this nobody would know it was waiting. It goes to the CVE
/// alert webhook when one is saved, else to the webhook the Failed Updates digest uses.</summary>
public record PostRepairWaitingAlertCommand(IReadOnlyList<RepairWaiting> Repairs) : IRequest<bool>;

public class PostRepairWaitingAlertCommandHandler : IRequestHandler<PostRepairWaitingAlertCommand, bool>
{
    /// <summary>The most repairs named in one message; the rest are counted.</summary>
    public const int MaxListed = 10;

    private const int MaxCvesPerRepair = 3;

    private readonly IDeviceInvestigationRepository _settings;
    private readonly IChatWebhookClient _chat;

    public PostRepairWaitingAlertCommandHandler(IDeviceInvestigationRepository settings, IChatWebhookClient chat)
    {
        _settings = settings;
        _chat = chat;
    }

    public async Task<bool> Handle(PostRepairWaitingAlertCommand request, CancellationToken cancellationToken)
    {
        // No webhook, no post: Failed Updates and Repair Drafts still show the draft.
        var settings = await _settings.GetSettingsAsync(cancellationToken);
        if ((settings?.CveAlertWebhookUrl ?? settings?.SlackWebhookUrl) is not { } webhook || request.Repairs.Count == 0)
        {
            return false;
        }

        var text = new StringBuilder("A script fix drafted by the AI is waiting for your signature. Nothing runs until you sign it:\n");
        foreach (var repair in request.Repairs.Take(MaxListed))
        {
            var cves = repair.CveIds.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(c => c, StringComparer.Ordinal).ToList();
            text.Append("• ").Append(Clean(repair.Application)).Append(" (").Append(Clean(repair.Platform)).Append("): signing it lets Kintsugi fix ")
                .Append(string.Join(", ", cves.Take(MaxCvesPerRepair).Select(Clean)))
                .AppendLine(cves.Count > MaxCvesPerRepair ? $" and {cves.Count - MaxCvesPerRepair} more" : "");
        }

        if (request.Repairs.Count > MaxListed)
        {
            text.Append("…and ").Append(request.Repairs.Count - MaxListed).AppendLine(" more.");
        }

        if (settings.ConsoleBaseUrl is { } console)
        {
            text.Append(console).Append("/#/applications/repair-drafts");
        }

        try
        {
            await _chat.PostAsync(webhook, text.ToString().TrimEnd(), cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Not retried: the draft is posted once, when it is made. Repair Drafts still lists it.
            return false;
        }

        return true;
    }

    /// <summary>An application name comes from what a host reports and a CVE id from a list, so this is outsiders' text going into a
    /// chat channel where <c>&lt;!channel&gt;</c> or a link would act. Letters, digits and a few joiners only, cut short.</summary>
    private static string Clean(string? value)
    {
        var kept = new string((value ?? string.Empty).Where(c => char.IsLetterOrDigit(c) || c is ' ' or '.' or '-' or '_' or '+').ToArray()).Trim();
        return kept.Length > 40 ? kept[..40] : kept;
    }
}
