using MediatR;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.Vulnerabilities.Commands.PatchKnownExploited;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Application.Vulnerabilities.Commands.DraftContainmentAdvice;

/// <summary>
/// Writes the AI's cited containment draft for known-exploited and Critical CVEs that are on the fleet and that
/// Kintsugi cannot fully patch. Run hourly by <c>ContainmentAdviceBackgroundService</c>. Returns how many it drafted and
/// what the service should log.
/// </summary>
/// <remarks>
/// <para>
/// <b>An hourly pass rather than a call when a row is opened</b>: a web-searching model call takes tens of seconds, which
/// is no way to make the panel wait and would need nginx timeout work.
/// </para>
/// <para>
/// <b>Why the AI is allowed here</b> (see "Fixing and containing a finding" in src/CLAUDE.md): the draft is advice that
/// is only ever displayed, labelled as a draft, with the sources it cited. It is never an input to matching or to anything
/// an agent runs. Bounds: at most <see cref="MaxPerRun"/> CVEs per pass, a CVE only when it has no draft newer than its
/// last NVD modification and no failed attempt in the last <see cref="RetryAfterFailure"/>, KEV first then score then
/// host count, and the pass stops at the AI budget. The prompt names no host, person or address (see
/// <see cref="IContainmentAdviceClient"/>).
/// </para>
/// </remarks>
public record DraftContainmentAdviceCommand : IRequest<DraftContainmentAdviceResult>
{
    public const int MaxPerRun = 5;

    public static readonly TimeSpan RetryAfterFailure = TimeSpan.FromHours(24);
}

/// <param name="Drafted">Drafts stored this pass.</param>
/// <param name="Warnings">What went wrong, for the service to log: the budget stop, or a CVE whose attempt failed.</param>
public record DraftContainmentAdviceResult(int Drafted, IReadOnlyList<string> Warnings);

public class DraftContainmentAdviceCommandHandler : IRequestHandler<DraftContainmentAdviceCommand, DraftContainmentAdviceResult>
{
    private readonly IAiProviderSettingsResolver _settings;
    private readonly IVulnerabilityRepository _vulnerabilities;
    private readonly CveRemediationPlanner _planner;
    private readonly ICveContainmentDraftRepository _drafts;
    private readonly IContainmentAdviceClient _client;
    private readonly IUnitOfWork _unitOfWork;

    public DraftContainmentAdviceCommandHandler(
        IAiProviderSettingsResolver settings, IVulnerabilityRepository vulnerabilities, CveRemediationPlanner planner,
        ICveContainmentDraftRepository drafts, IContainmentAdviceClient client, IUnitOfWork unitOfWork)
    {
        _settings = settings;
        _vulnerabilities = vulnerabilities;
        _planner = planner;
        _drafts = drafts;
        _client = client;
        _unitOfWork = unitOfWork;
    }

    public async Task<DraftContainmentAdviceResult> Handle(DraftContainmentAdviceCommand request, CancellationToken cancellationToken)
    {
        // The same check the research scan uses: nothing to do when no AI provider is configured.
        if (await _settings.ResolveAsync(cancellationToken) is not { } settings)
        {
            return new DraftContainmentAdviceResult(0, []);
        }

        var now = DateTimeOffset.UtcNow;
        var automatic = (await _vulnerabilities.GetKnownExploitedAsync(cancellationToken))
            .Concat(await _vulnerabilities.GetCriticalAsync(PatchKnownExploitedCommand.CriticalScore, cancellationToken))
            .DistinctBy(v => v.CveId)
            .ToList();
        if (automatic.Count == 0)
        {
            return new DraftContainmentAdviceResult(0, []);
        }

        var plans = await _planner.PlanAsync(automatic.Select(v => v.CveId).ToList(), now, cancellationToken);
        var existing = (await _drafts.GetAllAsync(cancellationToken)).ToDictionary(d => d.CveId, StringComparer.OrdinalIgnoreCase);

        var candidates = automatic
            .Where(v => plans.TryGetValue(v.CveId, out var plan) && plan.NeedsContainment)
            .Where(v => !existing.TryGetValue(v.CveId, out var draft) || Due(draft, v, now))
            .OrderByDescending(v => v.KnownExploited)
            .ThenByDescending(v => v.CvssBaseScore ?? -1)
            .ThenByDescending(v => plans[v.CveId].Subjects.Sum(s => s.Statuses.Sum(c => c.HostCount)))
            .Take(DraftContainmentAdviceCommand.MaxPerRun)
            .ToList();

        var drafted = 0;
        var warnings = new List<string>();
        foreach (var vulnerability in candidates)
        {
            var plan = plans[vulnerability.CveId];
            var row = await _drafts.GetAsync(vulnerability.CveId, cancellationToken);
            var isNew = row is null;
            row ??= CveContainmentDraft.Create(vulnerability.CveId);

            try
            {
                var advice = await _client.DraftAsync(settings, BuildRequest(vulnerability, plan), cancellationToken);
                if (advice is null)
                {
                    row.RecordFailure("The answer could not be used: no steps, or no https source.", now);
                    warnings.Add($"{vulnerability.CveId}: the AI's answer could not be used");
                }
                else
                {
                    row.RecordDraft(advice.Steps, advice.Sources, advice.Model, now);
                    drafted++;
                }
            }
            catch (AiBudgetReachedException ex)
            {
                // Stops the pass: every later call would be refused the same way. Nothing is recorded, so the CVE is tried first next time.
                warnings.Add($"The AI budget is reached, so containment drafts stop: {ex.Message}");
                break;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The type, not the message: a provider's message can carry a URL or a key fragment.
                row.RecordFailure($"The AI call failed ({ex.GetType().Name}).", now);
                warnings.Add($"{vulnerability.CveId}: the AI call failed ({ex.GetType().Name})");
            }

            if (isNew)
            {
                await _drafts.AddAsync(row, cancellationToken);
            }

            await _unitOfWork.SaveChangesAsync(cancellationToken);
        }

        return new DraftContainmentAdviceResult(drafted, warnings);
    }

    /// <summary>Skip a CVE whose draft is newer than NVD's last change to it, and one whose last attempt failed under a day ago.</summary>
    private static bool Due(CveContainmentDraft draft, Vulnerability v, DateTimeOffset now)
    {
        if (draft.LastError is not null && draft.AttemptedUtc is { } attempted && now - attempted < DraftContainmentAdviceCommand.RetryAfterFailure)
        {
            return false;
        }

        return draft.DraftedUtc is not { } drafted || (v.LastModifiedUtc is { } modified && modified > drafted);
    }

    private static ContainmentAdviceRequest BuildRequest(Vulnerability v, CvePlan plan) => new(
        v.CveId, v.CvssVector, v.KevRequiredAction, v.Description,
        plan.Subjects.Select(s => $"{s.DisplayName} {s.Version}".Trim()).Distinct().ToList(),
        plan.Subjects.SelectMany(s => s.Statuses)
            .Where(c => c.HostCount > 0 && !CveRemediationPlanner.IsPatchable(c.Status))
            .Select(c => InWords(c.Status)).Distinct().ToList());

    private static string InWords(RemediationStatus status) => status switch
    {
        RemediationStatus.InMaintenance => "hosts are in maintenance mode",
        RemediationStatus.WaitingForSignature => "the update script is not signed yet",
        RemediationStatus.ScriptFailing => "the update script is failing",
        RemediationStatus.NotResearched => "no update has been researched for it yet",
        RemediationStatus.NoUpgradePath => "no way to update it automatically was found",
        RemediationStatus.ManagedElsewhere => "another tool patches it",
        RemediationStatus.PerUserInstall => "it is installed for one user only",
        RemediationStatus.ServerWindow => "it is on Windows Server, which is not updated unattended",
        RemediationStatus.DiskFull => "the disk is too full for the operating system update",
        RemediationStatus.NoFixYet => "no fixed version is available yet",
        _ => status.ToString(),
    };
}
