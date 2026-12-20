using MediatR;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.Autonomy.Commands.RecordKevExposures;

/// <summary>Reconcile installed versions without closing an exposure on incomplete evidence.</summary>
public record RecordKevExposuresCommand : IRequest<DateTimeOffset?>;

public sealed class RecordKevExposuresCommandHandler(
    IKevExposureRepository exposures, IUnitOfWork unitOfWork, TimeProvider time)
    : IRequestHandler<RecordKevExposuresCommand, DateTimeOffset?>
{
    public Task<DateTimeOffset?> Handle(RecordKevExposuresCommand request, CancellationToken cancellationToken) =>
        exposures.WithRefreshSnapshotAsync(ReconcileAsync, cancellationToken);

    private async Task<DateTimeOffset?> ReconcileAsync(KevExposureRefresh stamp, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        // The new readers cannot use the previous release's marker. Let the
        // first refresh after a method change replace it immediately, still
        // inside the same snapshot and with the same monotonic write guard.
        var switchingMethod = stamp.Coverage is { AssessmentVersion: not KevCoverage.Version };
        if (now <= stamp.SyncedAtUtc || (!switchingMethod && now < stamp.NextDueUtc()))
            return null;
        var inventory = await exposures.LoadInventoryAsync(now, cancellationToken);
        if (inventory == null) return null;
        // Leave the still-current reading in place when the catalogue cannot
        // advance its deadline. Reserve the next subscriber read for fresh data.
        if (!switchingMethod && stamp.WaitingForCatalogue(now, inventory.CatalogueUtc)) return null;

        var held = (await exposures.GetAllAsync(cancellationToken)).ToDictionary(e => (e.HostId, e.Cve));
        var clocks = inventory.DeviceKeys == null ? [] :
            (await exposures.GetClocksAsync(cancellationToken)).ToDictionary(c => (c.DeviceKey, c.Cve));
        // PostgreSQL stores microseconds. Use exactly the same instant in the event and the feed.
        now = time.GetUtcNow();
        if (inventory.CatalogueUtc + KevExposureRefresh.CatalogueMaxAge <= now || inventory.EvidenceExpiresUtc <= now)
            return null;
        now = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMicrosecond));
        if (now <= stamp.SyncedAtUtc) return null;

        // Seed all simultaneous host identities before writing the first row. Deleting the older
        // host later must not move a surviving device's detection into the 48-hour grace period.
        KevDeviceClock? Observe(Guid hostId, string cve, DateTimeOffset first)
        {
            if (inventory.DeviceKeys?.GetValueOrDefault(hostId) is not { } device) return null;
            if (clocks.TryGetValue((device, cve), out var existing))
            {
                existing.Observe(first, now);
                return existing;
            }
            var clock = new KevDeviceClock(device, cve, first, now);
            clocks.Add((device, cve), clock);
            exposures.AddClock(clock);
            return clock;
        }

        foreach (var row in held.Values) Observe(row.HostId, row.Cve, row.FirstSeenUtc);
        var observations = inventory.Matches.GroupBy(m => (m.HostId, Cve: m.Cve.Trim().ToUpperInvariant())).ToList();
        var open = new HashSet<(string, string)>();
        var hasSignedUserCopies = false;
        foreach (var observation in observations)
        {
            var key = observation.Key;
            var cve = key.Cve;
            var products = observation.OrderBy(m => m.Product, StringComparer.Ordinal)
                .ThenBy(m => m.Version, StringComparer.Ordinal)
                .Select(m => new KevProductEvidence(m.Product, m.Version, m.EvidenceSource, m.SubjectKey, m.MappingId,
                    m.OperatingSystem, m.FixedVersion, m.Kb, m.PerUser, SignedUserCopy: m.SignedUserCopy,
                    FrameworkOffer: m.FrameworkOffer, RunningBrowser: m.RunningBrowser)).Distinct().ToArray();
            var match = products[0];
            var clock = Observe(key.HostId, cve, now);
            if (clock != null) open.Add((clock.DeviceKey, cve));
            if (!held.Remove(key, out var row))
            {
                row = HostKevExposure.Create(key.HostId, cve, now);
                await exposures.AddAsync(row, cancellationToken);
            }
            // A second affected product can keep this CVE current while an earlier one becomes
            // temporarily unobservable. Preserve the latter for closure checks only.
            if (inventory.HeldProducts != null)
                products = [.. products, .. inventory.HeldProducts[key]];
            hasSignedUserCopies |= products.Any(p => p.SignedUserCopy);
            row.Seen(now, match.Product, match.Version, clock?.FirstSeenUtc, match.Source, match.FixedVersion, match.Kb, products);
        }

        var heldCount = 0;
        foreach (var row in held.Values)
        {
            if (inventory.CanClose(row.HostId, row.Cve)) exposures.Remove(row);
            else if (inventory.FrameworkConfirmations?.Contains((row.HostId, row.Cve)) == true &&
                inventory.VerifiedClosures?.Contains((row.HostId, row.Cve)) == true)
            {
                // The host can supply evidence for this generation only. It cannot
                // erase the original observation or the device's detection clock.
                row.ConfirmFrameworkForReading(now);
                hasSignedUserCopies |= row.HasSignedUserCopy();
            }
            else
            {
                // Leave LastSeenUtc on its original generation. This keeps the clock without
                // republishing an unverified finding as though we had just observed it again.
                heldCount++;
                // Only a previously protected generation can contain a signed
                // finding that was not part of this refresh's observations.
                if (!hasSignedUserCopies && stamp.SignedUserCopiesUtc != null)
                    hasSignedUserCopies = row.HasSignedUserCopy();
            }
        }

        if (inventory.DeviceKeys != null)
        {
            var hosts = inventory.DeviceKeys.ToLookup(p => p.Value, p => p.Key);
            foreach (var (key, clock) in clocks)
            {
                if (open.Contains(key)) continue;
                var managed = hosts.Contains(clock.DeviceKey);
                if (inventory.Catalogue?.Contains(clock.Cve) == false ||
                    (managed && hosts[clock.DeviceKey].All(id => inventory.CanClose(id, clock.Cve))) ||
                    (!managed && now - clock.LastManagedUtc >= TimeSpan.FromDays(30)))
                    exposures.RemoveClock(clock);
                else if (managed) clock.Observe(clock.FirstSeenUtc, now);
            }
        }

        var coverage = inventory.Coverage is { } c ? c with { HeldFindings = heldCount } : null;
        stamp.Record(now, inventory.CatalogueUtc, observations.Count, coverage, inventory.EvidenceExpiresUtc, hasSignedUserCopies);
        if (inventory.Gaps != null)
            await exposures.RecordGapsAsync(now, inventory.Gaps, cancellationToken);
        await unitOfWork.SaveChangesAsync(cancellationToken);
        return now;
    }
}
