using MediatR;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.UpgradePaths;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.Warranties.Commands.LookUpWarranties;

/// <summary>
/// One warranty run: match every host against Microsoft's Surface export, ask HP about the hosts that are due, then
/// fill whatever no manufacturer dated from Snipe-IT's asset register, through the one Snipe-IT connection on
/// <see cref="SnipeItSettings"/> (IP-1136), whether or not its asset sync is switched on.
/// Run by <c>WarrantyLookupBackgroundService</c>. Returns null when there was nothing to do (no settings, or the
/// lookup switched off), otherwise what it also wrote to <see cref="WarrantySettings"/>.
/// </summary>
public record LookUpWarrantiesCommand : IRequest<WarrantyRunResult?>;

public record WarrantyRunResult(string Summary, string? Error);

public class LookUpWarrantiesCommandHandler : IRequestHandler<LookUpWarrantiesCommand, WarrantyRunResult?>
{
    /// <summary>How long a vendor's answer stands before the host is asked again. A care pack bought later extends a
    /// warranty, so a found date is re-asked too, not only a miss.</summary>
    public static readonly TimeSpan RecheckAfter = TimeSpan.FromDays(30);

    /// <summary>
    /// shortcut: HP is asked one serial per job, as GLPI's client (fixed against the live API in 2026-10) does,
    /// because nothing public shows how a batched job's results name their serial. A job takes seconds, so a run
    /// is capped and the rest wait for the next one. Batch once a live response shows the serial field.
    /// </summary>
    public const int HpLookupsPerRun = 100;

    private readonly IWarrantySettingsRepository _settings;
    private readonly IHostRepository _hosts;
    private readonly IHpWarrantyClient _hp;
    private readonly ISurfaceWarrantyClient _surface;
    private readonly ISnipeItWarrantyClient _snipeIt;
    private readonly IUnitOfWork _unitOfWork;
    private readonly ISnipeItSettingsRepository _snipeItSettings;

    public LookUpWarrantiesCommandHandler(
        IWarrantySettingsRepository settings, IHostRepository hosts, IHpWarrantyClient hp, ISurfaceWarrantyClient surface,
        ISnipeItWarrantyClient snipeIt, IUnitOfWork unitOfWork, ISnipeItSettingsRepository snipeItSettings)
    {
        _snipeItSettings = snipeItSettings;
        _snipeIt = snipeIt;
        _settings = settings;
        _hosts = hosts;
        _hp = hp;
        _surface = surface;
        _unitOfWork = unitOfWork;
    }

    public async Task<WarrantyRunResult?> Handle(LookUpWarrantiesCommand request, CancellationToken cancellationToken)
    {
        var settings = await _settings.GetAsync(cancellationToken);
        if (settings is null || !settings.Enabled)
        {
            return null;
        }

        var now = DateTimeOffset.UtcNow;
        var hosts = await _hosts.GetAllAsync(cancellationToken);
        var answers = new Dictionary<Guid, (string? Source, DateTimeOffset? Ends)>();
        var summary = new List<string>();
        var errors = new List<string>();

        if (settings.IsSurfaceConfigured)
        {
            var credentials = new SurfaceCredentials(
                settings.SurfaceTenantId!, settings.SurfaceClientId!, settings.SurfaceClientSecret!, settings.SurfaceSubscriptionKey!);
            try
            {
                if (settings.SurfaceEnrolledUtc is null)
                {
                    await _surface.EnrollAsync(credentials, cancellationToken);
                    settings.MarkSurfaceEnrolled(now);
                }

                var export = await _surface.ExportAsync(credentials, cancellationToken);
                if (export is null)
                {
                    summary.Add("Microsoft: enrolled, waiting for Microsoft's first scan (up to five business days)");
                }
                else
                {
                    // Every host, every run: the export is one download, and it is the only way a Surface is told apart.
                    foreach (var host in hosts)
                    {
                        if (export.TryGetValue(Key(host.SerialNumber), out var ends))
                        {
                            answers[host.Id] = (WarrantySettings.SourceMicrosoft, ends);
                        }
                    }

                    summary.Add($"Microsoft: {answers.Count} of {export.Count} Surfaces in the export matched a host");
                }
            }
            catch (ExternalServiceException ex)
            {
                errors.Add($"Microsoft: {ex.Message}");
            }
        }

        if (settings.IsHpConfigured)
        {
            // HP is asked about everything Microsoft did not claim and that is not a Mac: no agent reports the
            // manufacturer, so HP's own "not found" is what tells a Dell or a VM apart.
            var due = hosts
                .Where(h => !answers.ContainsKey(h.Id)
                    && h.WarrantySource != WarrantySettings.SourceMicrosoft
                    && PlatformBucket.From(h.OperatingSystem) != PlatformBucket.MacOs
                    && (h.WarrantyCheckedUtc is null || h.WarrantyCheckedUtc < now - RecheckAfter))
                .OrderBy(h => h.WarrantyCheckedUtc ?? DateTimeOffset.MinValue)
                .Take(HpLookupsPerRun)
                .ToList();

            try
            {
                var found = due.Count == 0
                    ? new Dictionary<string, DateTimeOffset?>()
                    : await _hp.LookUpAsync(settings.HpClientId!, settings.HpClientSecret!, due.Select(h => h.SerialNumber).ToList(), cancellationToken);

                int dated = 0, unknown = 0;
                foreach (var host in due)
                {
                    if (!found.TryGetValue(host.SerialNumber, out var ends))
                    {
                        continue;
                    }

                    if (ends is not null)
                    {
                        answers[host.Id] = (WarrantySettings.SourceHp, ends);
                        dated++;
                    }
                    else
                    {
                        // HP no longer knowing a serial it once dated is more likely HP's hiccup than the warranty
                        // vanishing, so the date already held is kept and only the check time moves.
                        answers[host.Id] = host.WarrantySource == WarrantySettings.SourceHp
                            ? (WarrantySettings.SourceHp, host.WarrantyEndsUtc)
                            : (null, null);
                        unknown++;
                    }
                }

                var failed = due.Count - dated - unknown;
                summary.Add($"HP: asked about {due.Count}; {dated} found, {unknown} not HP's" + (failed > 0 ? $", {failed} failed and will be asked again" : string.Empty));
            }
            catch (ExternalServiceException ex)
            {
                errors.Add($"HP: {ex.Message}");
            }
        }

        if (SnipeItConnection.From(await _snipeItSettings.GetAsync(cancellationToken)) is { } snipe)
        {
            try
            {
                var register = await _snipeIt.ListWarrantiesAsync(snipe.BaseUrl, snipe.Token, cancellationToken);
                var dated = 0;
                foreach (var host in hosts)
                {
                    // A manufacturer's date, from this run or an earlier one, always wins over the register's.
                    var vendorDated = answers.TryGetValue(host.Id, out var answer)
                        ? answer.Source is not null
                        : host.WarrantySource is WarrantySettings.SourceHp or WarrantySettings.SourceMicrosoft;
                    if (vendorDated || !register.TryGetValue(Key(host.SerialNumber), out var ends))
                    {
                        continue;
                    }

                    dated++;
                    // Rewriting an unchanged date would touch every such host every run, so only a change is kept.
                    if (answers.ContainsKey(host.Id) || host.WarrantySource != WarrantySettings.SourceSnipeIt || host.WarrantyEndsUtc != ends)
                    {
                        answers[host.Id] = (WarrantySettings.SourceSnipeIt, ends);
                    }
                }

                summary.Add($"Snipe-IT: {dated} hosts no manufacturer dated have a warranty there");
            }
            catch (ExternalServiceException ex)
            {
                errors.Add($"Snipe-IT: {ex.Message}");
            }
        }

        if (answers.Count > 0)
        {
            foreach (var host in await _hosts.GetByIdsAsync(answers.Keys, cancellationToken))
            {
                var (source, ends) = answers[host.Id];
                host.RecordWarranty(source, ends, now);
            }
        }

        var result = new WarrantyRunResult(
            summary.Count == 0 ? "Nothing was asked." : string.Join("; ", summary),
            errors.Count == 0 ? null : string.Join("; ", errors));
        settings.RecordRun(result.Summary, result.Error, now);
        await _unitOfWork.SaveChangesAsync(cancellationToken);
        return result;
    }

    private static string Key(string serial) => serial.Trim().ToUpperInvariant();
}
