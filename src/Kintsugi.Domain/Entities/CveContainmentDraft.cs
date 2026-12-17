using Kintsugi.Domain.Common;
using Kintsugi.Domain.Exceptions;

namespace Kintsugi.Domain.Entities;

/// <summary>
/// An AI-written draft of CVE-specific containment steps, one per CVE, with the sources it cited.
/// </summary>
/// <remarks>
/// <b>Display-only.</b> Nothing here is ever an input to matching, to a script, to a signature or to anything an agent
/// runs; the Vulnerabilities screen shows it labelled as a draft, with its sources, for an administrator to check
/// (see "Fixing and containing a finding" in src/CLAUDE.md). A failed attempt keeps the old draft (if any) and records
/// <see cref="AttemptedUtc"/> and a short <see cref="LastError"/>, so the pass backs off for a day instead of asking the
/// provider about the same CVE every hour.
/// </remarks>
public class CveContainmentDraft : BaseEntity
{
    public string CveId { get; private set; } = default!;

    /// <summary>Up to six steps, each at most 500 characters.</summary>
    public List<string> Steps { get; private set; } = new();

    /// <summary>Absolute https URLs the model cited. A draft with none is never stored.</summary>
    public List<string> Sources { get; private set; } = new();

    public string? Model { get; private set; }

    /// <summary>When the stored steps were written; null while only failed attempts exist.</summary>
    public DateTimeOffset? DraftedUtc { get; private set; }

    public DateTimeOffset? AttemptedUtc { get; private set; }

    public string? LastError { get; private set; }

    private CveContainmentDraft()
    {
    }

    public static CveContainmentDraft Create(string cveId)
    {
        if (string.IsNullOrWhiteSpace(cveId))
        {
            throw new DomainException("A containment draft needs a CVE identifier.");
        }

        return new CveContainmentDraft { CveId = cveId.Trim().ToUpperInvariant() };
    }

    public void RecordDraft(IEnumerable<string> steps, IEnumerable<string> sources, string? model, DateTimeOffset now)
    {
        Steps = steps.ToList();
        Sources = sources.ToList();
        Model = string.IsNullOrWhiteSpace(model) ? null : model.Trim();
        DraftedUtc = now;
        AttemptedUtc = now;
        LastError = null;
        MarkUpdated();
    }

    public void RecordFailure(string error, DateTimeOffset now)
    {
        AttemptedUtc = now;
        LastError = error.Length > 300 ? error[..300] : error;
        MarkUpdated();
    }
}
