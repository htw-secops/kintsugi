using MediatR;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.Vulnerabilities.Commands.RefreshUbuntuCveStatuses;

/// <summary>
/// The last step of a full assessment pass (IP-1341): ask Ubuntu what it says about the KEV-listed
/// and critical CVEs matched on an Ubuntu-family host's packages, so a finding can say "Ubuntu has
/// no fix" instead of looking like a patch run that failed.
/// </summary>
/// <remarks>
/// A command of its own, sent by the same background service straight after
/// <c>RunVulnerabilityAssessmentCommand</c> and under the same run slot, rather than a stage inside
/// that handler: it needs the OSV stage's committed matches and nothing else from it.
/// </remarks>
public record RefreshUbuntuCveStatusesCommand : IRequest<RefreshUbuntuCveStatusesResult>;

/// <param name="Problems">One line per failure, in the words the Vulnerabilities settings screen
/// shows. A failure changes nothing that was already held.</param>
/// <param name="RateLimited">ubuntu.com answered 429, so the pass stopped early and the rest waits for the next one. Not a
/// problem line: the caller logs it once as a warning.</param>
public record RefreshUbuntuCveStatusesResult(int Fetched, IReadOnlyList<string> Problems, bool RateLimited = false);

public class RefreshUbuntuCveStatusesCommandHandler : IRequestHandler<RefreshUbuntuCveStatusesCommand, RefreshUbuntuCveStatusesResult>
{
    /// <summary>At most this many fetches a pass: each is one HTTP call to ubuntu.com.</summary>
    public const int FetchesPerPass = 200;

    /// <summary>A verdict younger than this is not asked for again.</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromHours(24);

    /// <summary>A pause before each call after the first, so a pass of 200 is polite to ubuntu.com.</summary>
    public static readonly TimeSpan PauseBetweenCalls = TimeSpan.FromMilliseconds(250);

    private const string Stage = "Reading Ubuntu's verdicts on exploited and critical CVEs";

    private readonly IDistroCveStatusRepository _repository;
    private readonly IUbuntuCveClient _client;
    private readonly IUnitOfWork _unitOfWork;
    private readonly IVulnerabilityRunProgress _progress;
    private readonly TimeProvider _time;

    public RefreshUbuntuCveStatusesCommandHandler(
        IDistroCveStatusRepository repository, IUbuntuCveClient client, IUnitOfWork unitOfWork,
        IVulnerabilityRunProgress progress, TimeProvider time)
    {
        _repository = repository;
        _client = client;
        _unitOfWork = unitOfWork;
        _progress = progress;
        _time = time;
    }

    public async Task<RefreshUbuntuCveStatusesResult> Handle(RefreshUbuntuCveStatusesCommand request, CancellationToken cancellationToken)
    {
        var problems = new List<string>();
        IReadOnlyList<string> due;
        try
        {
            due = await _repository.GetCvesToFetchAsync(_time.GetUtcNow() - MaxAge, FetchesPerPass, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            problems.Add($"Choosing CVEs to ask Ubuntu about failed: {Innermost(ex)}");
            return new(0, problems);
        }

        var fetched = 0;
        var failed = 0;
        string? firstFailure = null;
        foreach (var cve in due)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (fetched + failed > 0) await Task.Delay(PauseBetweenCalls, cancellationToken);
            _progress.Report(Stage, cve, fetched + failed, due.Count);
            try
            {
                var now = _time.GetUtcNow();
                var answer = await _client.GetAsync(cve, cancellationToken);
                var rows = answer
                    .Select(s => DistroCveStatus.Create(cve, DistroCveStatus.Ubuntu, s.Release, s.SourcePackage, s.Status, s.FixedVersion, now, s.Pocket))
                    .ToList();
                await _repository.ReplaceAsync(cve, DistroCveStatus.Ubuntu, rows, cancellationToken);
                await _unitOfWork.SaveChangesAsync(cancellationToken);
                fetched++;
            }
            catch (UbuntuRateLimitedException)
            {
                // ubuntu.com asked for fewer requests: stop here, once, and leave the rest for the next pass.
                _unitOfWork.DiscardChanges();
                return new(fetched, problems, RateLimited: true);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Held verdicts stay as they were: the replace and the save are one unit, and a
                // failed one is discarded so the next CVE's save does not commit it half-way.
                _unitOfWork.DiscardChanges();
                failed++;
                firstFailure ??= Innermost(ex);
            }
        }

        if (failed > 0)
            problems.Add($"Asking Ubuntu about {failed} of {due.Count} CVEs failed ({firstFailure}).");
        return new(fetched, problems);
    }

    private static string Innermost(Exception ex)
    {
        while (ex.InnerException is not null) ex = ex.InnerException;
        return ex.Message;
    }
}
