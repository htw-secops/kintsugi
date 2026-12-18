using System.Data.Common;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit.Abstractions;
using Kintsugi.Application.AssetRegister.Queries.GetIntegrationKevFindings;
using Kintsugi.Application.Autonomy.Commands.RecordKevExposures;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;
using Kintsugi.Infrastructure.Persistence;
using Kintsugi.Infrastructure.Persistence.Repositories;
using Kintsugi.Infrastructure.Vulnerabilities;

namespace Kintsugi.Tests.Infrastructure;

public partial class KevExposureRepositoryTests
{
    private readonly ITestOutputHelper _output;

    public KevExposureRepositoryTests(ITestOutputHelper output) => _output = output;

    private sealed class ScaleIndex(string first, string second) : INvdKevIndex
    {
        public IEnumerable<(KevProduct Product, string Cve)> ApplicationRules =>
            [(new("a", "google", "chrome"), first), (new("a", "google", "chrome"), second)];
        public int Calls { get; set; }
        public IReadOnlyDictionary<string, DateTimeOffset?> Published { get; } =
            new Dictionary<string, DateTimeOffset?> { [first] = null, [second] = null };
        public IReadOnlySet<string> Unresolved { get; } = new HashSet<string>();

        public IReadOnlyDictionary<string, bool?> Evaluate(KevProduct product, string version, string? platform)
        {
            Calls++;
            if (product.Product != "chrome") return new Dictionary<string, bool?>();
            var affected = version == "1" || version == "3";
            return new Dictionary<string, bool?> { [first] = affected, [second] = affected };
        }
    }

    private sealed class CountReads : DbCommandInterceptor
    {
        public int Count { get; set; }
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Count++;
            return ValueTask.FromResult(result);
        }
    }

    /// <summary>Use an isolated PostgreSQL database and synthetic data only. Gate on work and
    /// results rather than variable runner speed. Emit timings for comparing runs.</summary>
    [PostgreSqlFact]
    [Trait("Category", "KevPostgreSql")]
    public async Task FleetRefreshReusesVersionRulesAndFeedReadsStayBounded()
    {
        var reads = new CountReads();
        await using var db = new ApplicationDbContext(PostgreSqlOptions().AddInterceptors(reads).Options);
        await db.Database.MigrateAsync();
        var settings = VulnerabilitySettings.Create(true, null, null, null, null);
        settings.RecordKevRefresh("2026.01.12");
        var first = Vulnerability.Create("CVE-2026-90001");
        var second = Vulnerability.Create("CVE-2026-90002");
        foreach (var v in new[] { first, second })
            v.ApplyKevEntry(DateTimeOffset.UtcNow.AddDays(-10), null, false, null, null);
        db.AddRange(settings, first, second);
        for (var i = 0; i < 800; i++)
        {
            var host = i < 40
                ? new Host($"device-{i}", $"SYNTH-{i}", "Debian 12 (Linux)", operatingSystemId: "debian", operatingSystemVersionId: "12")
                : new Host($"device-{i}", $"SYNTH-{i}", "macOS 15.0");
            db.AddRange(host, Receipt(host));
        }
        for (var i = 1; i <= 44; i++)
        {
            var mapping = CpeMapping.Discover(CpeSubjectKind.Application, $"app-{i}", $"App-{i}");
            mapping.Confirm("example", $"app_{i}", CpeSuggestionSource.Manual);
            db.Add(mapping);
        }
        for (var i = 1; i <= 500; i++)
        {
            var package = PackageAssessment.Queue("Debian:12", $"pkg-{i}", "1");
            package.RecordAssessment(i == 1 ? 1 : 0, i == 1 ? 1 : 0);
            db.Add(package);
            if (i == 1) db.Add(PackageVulnerabilityMatch.Create(package.Id, first.Id));
        }
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO patching.installed_applications
                ("Id", "HostId", "Name", "Version", "PerUserOnly", "CreatedAtUtc")
            SELECT gen_random_uuid(), h."Id", CASE WHEN n = 0 THEN 'Google Chrome' ELSE 'App-' || n END,
                   (1 + split_part(h."SerialNumber", '-', 2)::int % 4)::text, false, now()
            FROM patching.hosts h CROSS JOIN generate_series(0, 44) n;
            INSERT INTO patching.installed_packages
                ("Id", "HostId", "Name", "Version", "Source", "CreatedAtUtc")
            SELECT gen_random_uuid(), h."Id", 'pkg-' || n, '1', 'dpkg', now()
            FROM patching.hosts h CROSS JOIN generate_series(1, 500) n
            WHERE h."OperatingSystemId" = 'debian';
            """);

        var clock = new Clock();
        var index = new ScaleIndex(first.CveId, second.CveId);
        var store = new KevEvidenceStore();
        store.Publish(new(index, clock.Now, null, null));
        var repo = Repo(db, store);
        var handler = new RecordKevExposuresCommandHandler(repo, db, clock);
        var feed = new GetIntegrationKevFindingsQueryHandler(repo, clock);

        for (var pass = 1; pass <= 2; pass++)
        {
            index.Calls = 0;
            reads.Count = 0;
            var started = Stopwatch.GetTimestamp();
            var sync = await handler.Handle(new(), Ct);
            var duration = Stopwatch.GetElapsedTime(started);
            Assert.NotNull(sync);
            _output.WriteLine($"Refresh {pass} took {duration.TotalMilliseconds:F1} ms, {reads.Count} commands, {index.Calls} rule evaluations.");
            // 45 products x four versions x two platforms, plus macOS.
            Assert.Equal(361, index.Calls);
            db.ChangeTracker.Clear();
            var response = await feed.Handle(new(), Ct);
            Assert.True(response.SourceOk);
            Assert.True(response.Partial); // Unmapped Debian OS, despite fully checked apps and packages.
            Assert.Equal(sync, response.SyncedAt);
            Assert.Equal(800, response.Coverage!.ManagedDevices);
            Assert.Equal(36000, response.Coverage.AssessedApplications);
            Assert.Equal(36000, response.Coverage.ScreenedApplications);
            Assert.Equal(800, response.Coverage.AssessedApplicationsWithoutMapping);
            Assert.Equal(20000, response.Coverage.AssessedPackages);
            Assert.Equal(820, response.Findings.Count);
            Assert.Equal(420, response.Findings.Select(f => f.Serial).Distinct().Count());
            Assert.Equal(820, response.Findings.DistinctBy(f => (f.Serial, f.Cve)).Count());
            if (pass == 1) clock.Now += KevExposureRefresh.Interval;
        }

        var times = new List<double>();
        var bytes = 0;
        for (var pass = 0; pass < 26; pass++)
        {
            reads.Count = 0;
            var started = Stopwatch.GetTimestamp();
            var response = await feed.Handle(new(), Ct);
            bytes = JsonSerializer.SerializeToUtf8Bytes(response, JsonSerializerOptions.Web).Length;
            if (pass > 0) times.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            Assert.Equal(820, response.Findings.Count);
            Assert.InRange(reads.Count, 1, 3);
        }
        times.Sort();
        _output.WriteLine($"Feed (25 warm reads) p50 {times[12]:F1} ms, p95 {times[23]:F1} ms, {reads.Count} commands, {bytes} bytes.");

        times.Clear();
        for (var pass = 0; pass < 26; pass++)
        {
            reads.Count = 0;
            var started = Stopwatch.GetTimestamp();
            var review = await Review(db, clock);
            bytes = JsonSerializer.SerializeToUtf8Bytes(review, JsonSerializerOptions.Web).Length;
            if (pass > 0) times.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            Assert.True(review.Available);
            Assert.False(review.RegisterCurrent);
            Assert.Equal(40, review.Items.Count);
            Assert.Equal(40, review.Items.Select(item => item.Serial).Distinct().Count());
            Assert.All(review.Items, item => Assert.Empty(item.CandidateCves));
            Assert.InRange(reads.Count, 1, 6);
        }
        times.Sort();
        _output.WriteLine($"Coverage review (25 warm reads) p50 {times[12]:F1} ms, p95 {times[23]:F1} ms, {reads.Count} commands, {bytes} bytes.");

        // Additional consumers use their own, restricted read paths. Exercise SQL translation.
        var repository = new VulnerabilityRepository(db);
        Assert.Empty(await repository.GetFleetCveSourcesAsync([first.CveId], Ct));
        Assert.Empty(await repository.GetNotAffectedListAsync(Ct));
        Assert.Empty(await repository.GetAssessmentSummariesAsync(Ct));
    }
}
