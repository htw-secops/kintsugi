namespace Kintsugi.Application.AiSettings;

/// <summary>
/// How many tokens a call that writes a whole script may answer with: research, and the repair pass
/// that writes the script again. Anthropic's required <c>max_tokens</c> and OpenAI's <c>max_output_tokens</c>.
/// </summary>
/// <remarks>
/// <para>
/// **The model's own limit, capped, not one number for every model.** It was 8192, then a fixed 16384.
/// That was too small for a long Windows script: Wispr Flow's redraft stopped at it on 2 Dec 2026, and the
/// engine rightly refused the half answer (<c>HitOutputLimit</c>), so the row kept its old script for good.
/// It was also too large for a model whose own limit is lower, which refuses such a request outright. So the
/// ceiling is what models.dev lists as the model's output limit, capped at <see cref="Max"/>, and
/// <see cref="Fallback"/> (the old constant) for a model the catalogue does not know.
/// </para>
/// <para>
/// A ceiling, not a target: only tokens written are billed. <see cref="Max"/> is bounded by time rather than
/// cost, because these calls are not streamed and the whole answer has to arrive inside <c>AiHttp</c>'s
/// timeout for one request. Raise the two together.
/// </para>
/// </remarks>
public static class AiScriptOutput
{
    /// <summary>For a model the catalogue does not list, or lists without an output limit.</summary>
    public const int Fallback = 16384;

    /// <summary>The most any script call asks for, whatever the model allows.</summary>
    public const int Max = 32768;

    /// <summary>
    /// The ceiling for <paramref name="model"/>. Matched by id across every provider ignoring a Vertex
    /// <c>@version</c>, as <see cref="AiPricing"/> matches prices. Where providers list different limits for one
    /// model the smallest is used, because asking for more than the model allows fails the whole call.
    /// </summary>
    public static int CeilingFor(AiCatalogDto catalog, string model)
    {
        var wanted = AiPricing.Normalise(model);
        var limits = catalog.Providers
            .SelectMany(p => p.Models)
            .Where(m => m.OutputLimit > 0 && string.Equals(AiPricing.Normalise(m.Id), wanted, StringComparison.OrdinalIgnoreCase))
            .Select(m => m.OutputLimit!.Value)
            .ToList();

        return limits.Count == 0 ? Fallback : (int)Math.Min(limits.Min(), Max);
    }

    /// <summary>Whether a catalogue was read with output limits at all. One cached before they were read has
    /// none, and would hold every model to <see cref="Fallback"/> until it next refreshed.</summary>
    public static bool HasOutputLimits(AiCatalogDto catalog) =>
        catalog.Providers.Any(p => p.Models.Any(m => m.OutputLimit > 0));
}
