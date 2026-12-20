using Kintsugi.Application.Vulnerabilities;
using Kintsugi.Domain.Entities;
using Kintsugi.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Kintsugi.Infrastructure.Vulnerabilities;

public sealed record KevEvidence(INvdKevIndex? Nvd, DateTimeOffset? NvdUtc,
    WindowsKevEvidence? Windows, DateTimeOffset? WindowsUtc,
    OfficeKevEvidence? Office = null, DateTimeOffset? OfficeUtc = null)
{
    public WingetCatalogue? Winget { get; init; }
    public static readonly TimeSpan MaximumAge = TimeSpan.FromHours(3);
    public static bool Fresh(DateTimeOffset? at, DateTimeOffset now) =>
        at is { } received && received <= now && now - received < MaximumAge;
}

/// <summary>A reader sees one immutable generation. No network calls in the ledger transaction.</summary>
public sealed class KevEvidenceStore
{
    private KevEvidence _current = new(null, null, null, null);
    private readonly Lock _publishing = new();
    private readonly TaskCompletionSource<DateTimeOffset?> _initialRefresh = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // NVD and Microsoft are published separately. One published part is not a complete startup pass.
    public Task<DateTimeOffset?> InitialRefresh => _initialRefresh.Task;
    internal void FinishInitialRefresh(DateTimeOffset? nextDue) => _initialRefresh.TrySetResult(nextDue);
    public KevEvidence Current => Volatile.Read(ref _current);
    public void Publish(KevEvidence evidence) => Update(_ => evidence);

    // Apply the completed source to the latest snapshot. A concurrent directory
    // refresh must survive an advisory read that started before it finished.
    internal KevEvidence Update(Func<KevEvidence, KevEvidence> change)
    {
        lock (_publishing)
        {
            var next = change(Current);
            Volatile.Write(ref _current, next);
            return next;
        }
    }
}

/// <summary>Startup and recurring passes use the same committed deadline.
/// The command still enforces the interval inside its transaction.</summary>
public static class KevRefreshSchedule
{
    public static async Task<DateTimeOffset?> ReadNextDueAsync(IServiceScopeFactory scopes, TimeProvider time,
        ILogger logger, CancellationToken ct, DateTimeOffset? attemptedUtc = null)
    {
        try
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5), time);
            using var request = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
            var prior = await db.KevExposureRefreshes.AsNoTracking().SingleOrDefaultAsync(request.Token);
            if (prior != null && (prior.Coverage == null || prior.Coverage.AssessmentVersion == KevCoverage.Version))
                return prior.NextDueUtc(attemptedUtc);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("Could not read the prior KEV schedule ({ErrorType})", ex.GetType().Name);
        }
        return null;
    }
}

/// <summary>Runs independently of the five-minute ledger, so a publisher outage or a rate-limited
/// cold start cannot stall the Linux or installed-device reads. Scope lifetimes bound all clients.</summary>
public sealed class KevEvidenceBackgroundService(IServiceScopeFactory scopes, KevEvidenceStore store,
    TimeProvider time, ILogger<KevEvidenceBackgroundService> logger) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(RunDirectoryAsync(stoppingToken), RunAdvisoriesAsync(stoppingToken));

    private async Task RunAdvisoriesAsync(CancellationToken stoppingToken)
    {
        var nextDue = KevRefreshSchedule.ReadNextDueAsync(scopes, time, logger, stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                await RefreshAsync(scope.ServiceProvider, stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning("Could not refresh public KEV evidence ({ErrorType})", ex.GetType().Name);
            }
            finally
            {
                // Even a failed, disabled or empty pass must unblock the ledger.
                // Optional package identification is independent of this signal.
                if (!store.InitialRefresh.IsCompleted)
                    store.FinishInitialRefresh(await nextDue);
            }
            await Task.Delay(KevExposureRefresh.Interval, time, stoppingToken);
        }
    }

    private async Task RunDirectoryAsync(CancellationToken ct)
    {
        // Even synchronous extraction or cleanup cannot delay the advisory loop.
        await Task.Yield();
        while (!ct.IsCancellationRequested)
        {
            var fresh = await ReadDirectoryAsync(ct);
            if (fresh != null) store.Update(current => current with { Winget = fresh });
            await Task.Delay(TimeSpan.FromHours(fresh == null ? 1 : 12), time, ct);
        }
    }

    private async Task<WingetCatalogue?> ReadDirectoryAsync(CancellationToken ct)
    {
        try
        {
            using var scope = scopes.CreateScope();
            var services = scope.ServiceProvider;
            var db = services.GetRequiredService<ApplicationDbContext>();
            if (!await db.VulnerabilitySettings.AsNoTracking().AnyAsync(s => s.Enabled, ct) ||
                !await db.Hosts.AsNoTracking().AnyAsync(h => h.DeletedAtUtc == null &&
                    h.OperatingSystem != null && h.OperatingSystem.ToLower().Contains("windows"), ct)) return null;
            var directory = await services.GetRequiredService<WingetCatalogueClient>().ReadAsync(ct);
            var previous = store.Current;
            if (previous.Winget != null && directory.PublishedUtc < previous.Winget.PublishedUtc)
                throw new InvalidDataException("The WinGet catalogue moved backwards.");
            logger.LogInformation("Verified {PackageCount} WinGet identities published at {PublishedUtc}",
                directory.PackageCount, directory.PublishedUtc);
            return directory;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("WinGet identity refresh failed, retaining the previous timestamp ({ErrorType})", ex.GetType().Name);
            return null;
        }
    }

    public async Task RefreshAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<ApplicationDbContext>();
        var settings = await db.VulnerabilitySettings.AsNoTracking().Where(s => s.KevValidatedUtc != null && s.KevValidatedUtc == s.KevRefreshedUtc)
            .Select(s => new { s.Enabled, s.NvdApiKey, s.KevRefreshedUtc }).SingleOrDefaultAsync(cancellationToken);
        var now = time.GetUtcNow();
        if (settings is not { Enabled: true } || !KevEvidence.Fresh(settings.KevRefreshedUtc, now)) return;

        var evidence = store.Current;
        if (!KevEvidence.Fresh(evidence.NvdUtc, now) || now - evidence.NvdUtc >= TimeSpan.FromHours(1))
        {
            try
            {
                var ids = await db.Vulnerabilities.AsNoTracking().Where(v => v.KnownExploited)
                    .OrderByDescending(v => v.KevDateAddedUtc != null).ThenByDescending(v => v.KevDateAddedUtc)
                    .ThenBy(v => v.CveId).Select(v => v.CveId).ToListAsync(cancellationToken);
                // Bound the cold NVD read, including rate limiting and paging.
                // Its timeout must not cancel Office or Microsoft's own pass.
                using var budget = new CancellationTokenSource(
                    store.InitialRefresh.IsCompleted ? Timeout.InfiniteTimeSpan : TimeSpan.FromMinutes(2), time);
                using var request = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, budget.Token);
                var nvd = await services.GetRequiredService<INvdKevClient>().ReadKevAsync(settings.NvdApiKey, ids, request.Token);
                request.Token.ThrowIfCancellationRequested();
                evidence = store.Update(current => current with { Nvd = nvd, NvdUtc = time.GetUtcNow() });
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning("NVD KEV refresh failed, retaining the previous timestamp ({ErrorType})", ex.GetType().Name);
            }
        }

        if (!KevEvidence.Fresh(evidence.OfficeUtc, now) || now - evidence.OfficeUtc >= TimeSpan.FromHours(1))
        {
            try
            {
                var office = await services.GetRequiredService<OfficeKevClient>().ReadAsync(cancellationToken);
                evidence = store.Update(current => current with { Office = office, OfficeUtc = time.GetUtcNow() });
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning("Office security release refresh failed, retaining the previous timestamp ({ErrorType})", ex.GetType().Name);
            }
        }

        // MSRC limits each pass to a bounded number of months. Revisit the cache as it fills.
        // Unresolvable or pre-CVRF advisories cannot be repaired by polling every five minutes.
        if (evidence.Windows is { MoreDocumentsPending: false } && KevEvidence.Fresh(evidence.WindowsUtc, now) &&
            now - evidence.WindowsUtc < TimeSpan.FromHours(1)) return;
        // Google's entries are Chromium CVEs. Microsoft lists the ones it ships in Edge, with the fixed
        // Edge version, in the same monthly documents. Only the Windows OS path is limited to Microsoft's.
        var microsoft = await db.Vulnerabilities.AsNoTracking()
            .Where(v => v.KnownExploited && v.KevVendorProject != null &&
                (v.KevVendorProject.ToLower() == "microsoft" || v.KevVendorProject.ToLower() == "google"))
            .Select(v => new { v.CveId, v.PublishedUtc, v.KevDateAddedUtc }).ToListAsync(cancellationToken);
        if (microsoft.Count == 0) return;
        var published = microsoft.ToDictionary(v => v.CveId,
            v => evidence.Nvd?.Published.GetValueOrDefault(v.CveId) ?? v.PublishedUtc ?? v.KevDateAddedUtc ?? DateTimeOffset.MinValue);
        var windows = await services.GetRequiredService<IWindowsKevClient>().ReadAsync(published, cancellationToken);
        store.Update(current => current with { Windows = windows, WindowsUtc = time.GetUtcNow() });
    }
}
