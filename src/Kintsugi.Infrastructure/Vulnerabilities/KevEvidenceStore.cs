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
    private readonly TaskCompletionSource _initialRefresh = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // NVD and Microsoft are published separately. One published part is not a complete startup pass.
    public Task InitialRefresh => _initialRefresh.Task;
    internal void FinishInitialRefresh() => _initialRefresh.TrySetResult();
    public KevEvidence Current => Volatile.Read(ref _current);
    public void Publish(KevEvidence evidence) => Volatile.Write(ref _current, evidence);
}

/// <summary>Runs independently of the five-minute ledger, so a publisher outage or a rate-limited
/// cold start cannot stall the Linux or installed-device reads. Scope lifetimes bound all clients.</summary>
public sealed class KevEvidenceBackgroundService(IServiceScopeFactory scopes, KevEvidenceStore store,
    TimeProvider time, ILogger<KevEvidenceBackgroundService> logger) : BackgroundService
{
    private DateTimeOffset _nextDirectory;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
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
                // Even a failed, disabled or empty first pass must unblock independent package evidence.
                store.FinishInitialRefresh();
            }
            // The optional package directory cannot delay startup or the first
            // ledger refresh. Network and extraction both stay outside the ledger.
            if (time.GetUtcNow() >= _nextDirectory && !stoppingToken.IsCancellationRequested)
            {
                using var scope = scopes.CreateScope();
                await RefreshDirectoryAsync(scope.ServiceProvider, stoppingToken);
            }
            await Task.Delay(KevExposureRefresh.Interval, time, stoppingToken);
        }
    }

    internal async Task RefreshDirectoryAsync(IServiceProvider services, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        if (now < _nextDirectory) return;
        _nextDirectory = now.AddHours(1);
        try
        {
            var db = services.GetRequiredService<ApplicationDbContext>();
            if (!await db.VulnerabilitySettings.AsNoTracking().AnyAsync(s => s.Enabled, ct) ||
                !await db.Hosts.AsNoTracking().AnyAsync(h => h.DeletedAtUtc == null &&
                    h.OperatingSystem != null && h.OperatingSystem.ToLower().Contains("windows"), ct)) return;
            var directory = await services.GetRequiredService<WingetCatalogueClient>().ReadAsync(ct);
            var previous = store.Current;
            if (previous.Winget != null && directory.PublishedUtc < previous.Winget.PublishedUtc)
                throw new InvalidDataException("The WinGet catalogue moved backwards.");
            store.Publish(previous with { Winget = directory });
            _nextDirectory = now.AddHours(12);
            logger.LogInformation("Verified {PackageCount} WinGet identities published at {PublishedUtc}",
                directory.PackageCount, directory.PublishedUtc);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("WinGet identity refresh failed, retaining the previous timestamp ({ErrorType})", ex.GetType().Name);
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
                var nvd = await services.GetRequiredService<INvdKevClient>().ReadKevAsync(settings.NvdApiKey, ids, cancellationToken);
                evidence = evidence with { Nvd = nvd, NvdUtc = time.GetUtcNow() };
                store.Publish(evidence);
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
                evidence = evidence with { Office = office, OfficeUtc = time.GetUtcNow() };
                store.Publish(evidence);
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
        var microsoft = await db.Vulnerabilities.AsNoTracking()
            .Where(v => v.KnownExploited && v.KevVendorProject != null && v.KevVendorProject.ToLower() == "microsoft")
            .Select(v => new { v.CveId, v.PublishedUtc, v.KevDateAddedUtc }).ToListAsync(cancellationToken);
        if (microsoft.Count == 0) return;
        var published = microsoft.ToDictionary(v => v.CveId,
            v => evidence.Nvd?.Published.GetValueOrDefault(v.CveId) ?? v.PublishedUtc ?? v.KevDateAddedUtc ?? DateTimeOffset.MinValue);
        var windows = await services.GetRequiredService<IWindowsKevClient>().ReadAsync(published, cancellationToken);
        store.Publish(evidence with { Windows = windows, WindowsUtc = time.GetUtcNow() });
    }
}
