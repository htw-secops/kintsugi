using Kintsugi.Application.AiSettings;

namespace Kintsugi.Application.Common.Interfaces;

/// <summary>
/// Asks the configured AI provider, with web search, for CVE-specific steps an administrator can take to contain a CVE
/// until it is patched, taken from the vendor's advisory, CISA or another authoritative source it read.
/// </summary>
/// <remarks>
/// <b>Display-only advice.</b> The answer is shown, labelled as a draft, with the sources it cited. It is never an input
/// to matching, to a script, to a signature or to anything an agent runs: the line <see cref="ICpeSuggestionClient"/> and
/// the Vanta sync draw is about facts that drive automation, and this drives none. Implemented on
/// <c>AiUpgradePathResearchClient</c> to share its per-provider dispatch and budget accounting.
/// </remarks>
public interface IContainmentAdviceClient
{
    /// <summary>The validated draft, or null when the model's answer was unusable (not JSON, no step, no https source).
    /// Throws when the provider call failed or the monthly AI budget is reached (<c>AiBudgetReachedException</c>).</summary>
    Task<ContainmentAdvice?> DraftAsync(AiProviderSettings settings, ContainmentAdviceRequest request, CancellationToken cancellationToken);
}

/// <summary>What the prompt is built from: facts about the CVE and the product, and why Kintsugi cannot patch it. Nothing
/// that names a host, serial, address, person or department.</summary>
/// <param name="Description">NVD's description: untrusted text, delimited in the prompt.</param>
/// <param name="AffectedProducts">Display names and versions, e.g. "7-Zip 23.01".</param>
/// <param name="Reasons">Why Kintsugi cannot patch it, in words (one per status that needs containment).</param>
public record ContainmentAdviceRequest(
    string CveId, string? CvssVector, string? KevRequiredAction, string? Description,
    IReadOnlyList<string> AffectedProducts, IReadOnlyList<string> Reasons);

public record ContainmentAdvice(IReadOnlyList<string> Steps, IReadOnlyList<string> Sources, string? Model);
