using Kintsugi.Application.Vulnerabilities;
using Kintsugi.Application.Vulnerabilities.Commands.PostVulnCheckAlert;
using MediatR;

namespace Kintsugi.WebApi.Vulnerabilities;

/// <summary>
/// Posts the alert for the CVEs a pass saw VulnCheck-dated for the first time. Every pass that reads VulnCheck calls it, because
/// the read stamps the date: a pass that stamped a CVE and said nothing would leave the quarter-hourly pass with nothing "new".
/// Call it after the pass's slot is released, so a slow webhook never holds up the next pass.
/// </summary>
internal static class VulnCheckAlertPoster
{
    public static async Task PostAsync(ISender sender, VulnerabilityRunResultDto result, ILogger logger, CancellationToken cancellationToken)
    {
        if (result.NewVulnCheckCves is not { Count: > 0 } added)
        {
            return;
        }

        var alert = await sender.Send(new PostVulnCheckAlertCommand(added), cancellationToken);
        if (alert.RefusedBy is not null)
        {
            logger.LogWarning("The VulnCheck alert was not accepted by the webhook ({Reason})", alert.RefusedBy);
        }
    }
}
