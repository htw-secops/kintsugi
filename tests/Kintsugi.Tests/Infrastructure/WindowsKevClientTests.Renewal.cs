using System.Globalization;
using System.Net;
using Kintsugi.Infrastructure.Vulnerabilities;
using Microsoft.Extensions.Caching.Memory;

namespace Kintsugi.Tests.Infrastructure;

public sealed partial class WindowsKevClientTests
{
    private static Dictionary<string, DateTimeOffset> Months(int count) => Enumerable.Range(1, count)
        .ToDictionary(i => $"CVE-2025-{50000 + i}", i => Now.AddMonths(-i));

    private static string Month(DateTimeOffset date) => date.ToString("yyyy-MMM", CultureInfo.InvariantCulture);

    [Theory]
    [InlineData("unavailable")]
    [InlineData("network")]
    [InlineData("invalid")]
    [InlineData("unidentified")]
    [InlineData("wrong-month")]
    [InlineData("timeout")]
    [InlineData("expired")]
    [InlineData("cancel")]
    public async Task OnlyValidatedRenewalsCanReplaceThePreviousMonth(string condition)
    {
        using var restart = new Restart();
        using var caller = new CancellationTokenSource();
        var requests = new Dictionary<string, DateTimeOffset> { [Cve] = Now.AddMonths(-1) };
        var disk = restart.Disk();
        var renew = false;
        var stub = new Stub(month =>
        {
            if (!renew) return Identified(month, Advisory());
            switch (condition)
            {
                case "network": throw new HttpRequestException();
                case "invalid": return Json("{");
                case "unidentified": return Json(Document(Advisory(Other)));
                case "wrong-month": return Identified("2020-Jan", Advisory(Other));
                case "cancel":
                    caller.Cancel();
                    throw new OperationCanceledException(caller.Token);
                case "timeout":
                    restart.Time.ExpirePass();
                    throw new OperationCanceledException();
                case "expired":
                    restart.Time.At = Now.AddHours(24);
                    return new(HttpStatusCode.BadGateway);
                default: return new(HttpStatusCode.ServiceUnavailable);
            }
        });
        using var http = new HttpClient(stub);
        using var client = new WindowsKevClient(http, timeProvider: restart.Time, documents: disk);
        Assert.True((await client.ReadAsync(requests, caller.Token)).Complete);
        restart.Time.At = Now.AddHours(23);
        renew = true;
        if (condition == "cancel")
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.ReadAsync(requests, caller.Token));
        else
        {
            var evidence = await client.ReadAsync(requests, caller.Token);
            Assert.True(evidence.MoreDocumentsPending);
            Assert.Equal(condition == "expired" ? (bool?)null : true,
                Assert.Single(evidence.Evaluate(Subject, "10.0.26300.10000")).Affected);
        }
        Assert.Equal(2, stub.Documents.Count);
        var previous = await disk.ReadAsync(new DateOnly(2026, 11, 1), CancellationToken.None);
        Assert.NotNull(previous);
        Assert.Equal(Now, previous.ReceivedUtc);
        Assert.Equal(Cve, Assert.Single(previous.Facts.Keys));
    }

    [Fact]
    public async Task AnInterruptedRenewalCannotLeaveThePreviousRevisionAvailableForRestart()
    {
        using var restart = new Restart();
        var requests = new Dictionary<string, DateTimeOffset> { [Cve] = Now.AddMonths(-1) };
        var stub = new Stub(month =>
        {
            if (restart.Time.At == Now) return Identified(month, Advisory());
            // A process can stop at any point, including before the new file is written.
            Assert.Empty(Directory.GetFiles(restart.Folder, "*.bin"));
            return Identified(month, Advisory(Other));
        });
        using var http = new HttpClient(stub);
        using var client = new WindowsKevClient(http, timeProvider: restart.Time, documents: restart.Disk());
        Assert.True((await client.ReadAsync(requests, CancellationToken.None)).Complete);
        restart.Time.At = Now.AddHours(22);
        Assert.False((await client.ReadAsync(requests, CancellationToken.None)).Complete);
        Assert.Single(Directory.GetFiles(restart.Folder));
    }

    [Theory]
    [InlineData("disk")]
    [InlineData("timeout")]
    [InlineData("cancel")]
    public async Task AFailedWriteCannotResurrectAWithdrawnRevision(string failure)
    {
        using var restart = new Restart();
        using var caller = new CancellationTokenSource();
        var requests = new Dictionary<string, DateTimeOffset> { [Cve] = Now.AddMonths(-1) };
        var disk = restart.Disk(interrupt: () =>
        {
            if (restart.Time.At == Now) return;
            if (failure == "disk") throw new IOException("Storage unavailable");
            if (failure == "cancel") caller.Cancel();
            else restart.Time.ExpirePass();
        });
        var stub = new Stub(month => Identified(month, Advisory(restart.Time.At == Now ? Cve : Other)));
        using var http = new HttpClient(stub);
        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var client = new WindowsKevClient(http, cache, restart.Time, disk);
        var original = await client.ReadAsync(requests, caller.Token);
        Assert.True(Assert.Single(original.Evaluate(Subject, "10.0.26300.10000")).Affected);
        restart.Time.At = Now.AddHours(22);
        if (failure == "cancel")
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.ReadAsync(requests, caller.Token));
        else
            Assert.False((await client.ReadAsync(requests, caller.Token)).Complete);

        // Restart without the network before the original record would have expired.
        using var offline = new HttpClient(new Stub(_ => new(HttpStatusCode.ServiceUnavailable)));
        using var sameProcess = new WindowsKevClient(offline, cache, restart.Time);
        var retained = await sameProcess.ReadAsync(requests, CancellationToken.None);
        Assert.Null(Assert.Single(retained.Evaluate(Subject, "10.0.26300.10000")).Affected);
        using var next = new WindowsKevClient(offline, timeProvider: restart.Time, documents: restart.Disk());
        var after = await next.ReadAsync(requests, CancellationToken.None);
        Assert.Null(Assert.Single(after.Evaluate(Subject, "10.0.26300.10000")).Affected);
        Assert.Empty(Directory.GetFiles(restart.Folder, "*.bin"));
    }

    [Fact]
    public async Task ABlockedStagingSlotDefersOnlyTheEarlyRenewalAndCannotExtendExpiry()
    {
        using var restart = new Restart();
        var requests = new Dictionary<string, DateTimeOffset> { [Cve] = Now.AddMonths(-1) };
        var stub = new Stub(month => Identified(month, Advisory(Cve, restart.Time.At == Now ? null : [Fix("10.0.26300.12000")])));
        using var http = new HttpClient(stub);
        using var client = new WindowsKevClient(http, timeProvider: restart.Time, documents: restart.Disk());
        Assert.True((await client.ReadAsync(requests, CancellationToken.None)).Complete);
        var slot = Assert.Single(Directory.GetFiles(restart.Folder));
        Directory.CreateDirectory(slot + ".tmp");
        restart.Time.At = Now.AddHours(22);
        var waiting = await client.ReadAsync(requests, CancellationToken.None);
        Assert.True(waiting.MoreDocumentsPending);
        Assert.False(Assert.Single(waiting.Evaluate(Subject, Fixed)).Affected);
        Assert.Single(stub.Documents);
        Assert.True(File.Exists(slot));

        restart.Time.At = Now.AddHours(24);
        var refreshed = await client.ReadAsync(requests, CancellationToken.None);
        Assert.True(Assert.Single(refreshed.Evaluate(Subject, Fixed)).Affected);
        Assert.Equal(2, stub.Documents.Count);
        using var offline = new HttpClient(new Stub(_ => new(HttpStatusCode.ServiceUnavailable)));
        using var next = new WindowsKevClient(offline, timeProvider: restart.Time, documents: restart.Disk());
        var after = await next.ReadAsync(requests, CancellationToken.None);
        Assert.Null(Assert.Single(after.Evaluate(Subject, Fixed)).Affected);
    }

    [Fact]
    public async Task MemoryOnlyRecordsCanRenewWithoutRestoringAnAbandonedStagingFile()
    {
        using var restart = new Restart();
        var request = new Dictionary<string, DateTimeOffset> { [Cve] = Now.AddMonths(-1) };
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var stub = new Stub(month => Identified(month, Advisory()));
        using var http = new HttpClient(stub);
        using var first = new WindowsKevClient(http, cache, restart.Time, restart.Disk());
        Assert.True((await first.ReadAsync(request, CancellationToken.None)).Complete);
        var old = Assert.Single(Directory.GetFiles(restart.Folder));
        File.Move(old, old + ".tmp");
        restart.Time.At = Now.AddHours(22);
        using var offline = new HttpClient(new Stub(_ => new(HttpStatusCode.ServiceUnavailable)));
        using var failure = new WindowsKevClient(offline, cache, restart.Time, restart.Disk());
        var kept = await failure.ReadAsync(request, CancellationToken.None);
        Assert.True(kept.Complete);
        Assert.True(kept.MoreDocumentsPending);
        Assert.False(File.Exists(old));
        var retry = await first.ReadAsync(request, CancellationToken.None);
        Assert.True(retry.Complete);
        Assert.False(retry.MoreDocumentsPending);
        Assert.Equal(old, Assert.Single(Directory.GetFiles(restart.Folder)));
        Assert.Equal(2, stub.Documents.Count);
    }

    [Fact]
    public async Task AWithdrawalStopsCountingImmediatelyAndTriggersAnotherPublicationCheck()
    {
        using var restart = new Restart();
        var requests = new Dictionary<string, DateTimeOffset> { [Cve] = Now.AddMonths(-1) };
        var stub = new Stub(month => Identified(month, Advisory(restart.Time.At == Now ? Cve : Other)));
        using var http = new HttpClient(stub);
        using var client = new WindowsKevClient(http, timeProvider: restart.Time, documents: restart.Disk());
        var before = await client.ReadAsync(requests, CancellationToken.None);
        Assert.True(Assert.Single(before.Evaluate(Subject, "10.0.26300.10000")).Affected);
        restart.Time.At = Now.AddHours(22);
        var revised = await client.ReadAsync(requests, CancellationToken.None);
        Assert.True(revised.MoreDocumentsPending);
        Assert.Null(Assert.Single(revised.Evaluate(Subject, "10.0.26300.10000")).Affected);
        restart.Time.At = restart.Time.At.AddMinutes(5);
        var checkedAgain = await client.ReadAsync(requests, CancellationToken.None);
        Assert.False(checkedAgain.MoreDocumentsPending);
        Assert.Null(Assert.Single(checkedAgain.Evaluate(Subject, Fixed)).Affected);
        Assert.Equal(new[] { "2026-Nov", "2026-Nov", "2026-Oct", "2026-Dec" }, stub.Documents);
    }

    [Fact]
    public async Task ColdRequestsProgressPastAnUnavailableFirstBatch()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var requests = Months(32);
        var byMonth = requests.ToDictionary(p => Month(p.Value), p => p.Key);
        var failures = byMonth.Keys.Take(16).ToHashSet();
        var stub = new Stub(month => failures.Contains(month)
            ? new(HttpStatusCode.ServiceUnavailable) : Identified(month, Advisory(byMonth[month])));
        using var http = new HttpClient(stub);
        using var first = new WindowsKevClient(http, cache, new Clock());
        var cold = await first.ReadAsync(requests, CancellationToken.None);
        Assert.Equal(32, cold.UnresolvedCount);
        Assert.True(cold.MoreDocumentsPending);
        using var second = new WindowsKevClient(http, cache, new Clock());
        var partial = await second.ReadAsync(requests, CancellationToken.None);
        Assert.Equal(16, partial.UnresolvedCount);
        Assert.Equal(32, stub.Documents.Distinct().Count());
        Assert.True(partial.MoreDocumentsPending);
        failures.Clear();
        Assert.True((await second.ReadAsync(requests, CancellationToken.None)).Complete);
        Assert.Equal(48, stub.Documents.Count);
    }

    [Fact]
    public async Task RetryOrderCannotChangeWhichReleaseSuppliesALaggedPublication()
    {
        using var restart = new Restart();
        var requests = Months(3);
        var ids = requests.ToDictionary(p => Month(p.Value), p => p.Key);
        var lagged = ids["2026-Oct"];
        var stub = new Stub(month => month switch
        {
            "2026-Nov" when restart.Time.At > Now => new(HttpStatusCode.ServiceUnavailable),
            "2026-Nov" => Identified(month, Advisory(ids[month]), Advisory(lagged, [Fix("10.0.26300.12000")])),
            "2026-Oct" => Identified(month, Advisory(Other)),
            _ => Identified(month, Advisory(ids[month]), Advisory(lagged))
        });
        using var http = new HttpClient(stub);
        using var client = new WindowsKevClient(http, timeProvider: restart.Time);
        var original = (await client.ReadAsync(requests, CancellationToken.None)).Evaluate(Subject, Fixed);
        Assert.True(Assert.Single(original, d => d.Cve == lagged).Affected);
        restart.Time.At = Now.AddHours(22);
        for (var pass = 0; pass < 2; pass++)
        {
            var evidence = await client.ReadAsync(requests, CancellationToken.None);
            Assert.True(evidence.MoreDocumentsPending);
            Assert.Equal(original, evidence.Evaluate(Subject, Fixed));
            restart.Time.At = restart.Time.At.AddMinutes(5);
        }
    }

    [Fact]
    public async Task RestoringOneMonthDoesNotDelayRenewalsOfOtherMonths()
    {
        using var restart = new Restart();
        var requests = Months(2);
        var byMonth = requests.ToDictionary(p => Month(p.Value), p => p.Key);
        var stub = new Stub(month => Identified(month, Advisory(byMonth[month])));
        using var http = new HttpClient(stub);
        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var first = new WindowsKevClient(http, cache, restart.Time, restart.Disk());
        await first.ReadAsync(requests.Take(1).ToDictionary(), CancellationToken.None);
        using var other = new WindowsKevClient(http, timeProvider: restart.Time, documents: restart.Disk());
        await other.ReadAsync(requests.Skip(1).ToDictionary(), CancellationToken.None);
        stub.Documents.Clear();
        restart.Time.At = Now.AddHours(23);
        var reading = await first.ReadAsync(requests, CancellationToken.None);
        Assert.True(reading.Complete);
        Assert.True(reading.MoreDocumentsPending);
        Assert.Equal("2026-Nov", Assert.Single(stub.Documents));
        restart.Time.At = restart.Time.At.AddMinutes(5);
        var next = await first.ReadAsync(requests, CancellationToken.None);
        Assert.True(next.Complete);
        Assert.False(next.MoreDocumentsPending);
        Assert.Equal(new[] { "2026-Nov", "2026-Oct" }, stub.Documents);
    }

    [Fact]
    public async Task DailyExpiryNeverDropsValidHistoryWhenTheSourceIsAvailable()
    {
        using var restart = new Restart();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var requests = Months(104);
        requests.Add(Cve, Now);
        var ids = requests.ToDictionary(p => Month(p.Value), p => p.Key);
        var stub = new Stub(month => Identified(month, Advisory(ids[month])));
        using var http = new HttpClient(stub);
        var warm = false;
        var passes = 0;
        while (restart.Time.At < Now.AddDays(3))
        {
            // The service creates a fresh typed client per pass. Hold only the shared cache.
            using var client = new WindowsKevClient(http, cache, restart.Time, restart.Disk());
            var before = stub.Documents.Count;
            var result = await client.ReadAsync(requests, CancellationToken.None);
            var attempts = stub.Documents.Skip(before).ToArray();
            Assert.InRange(attempts.Length, 0, 16);
            Assert.Equal(attempts.Length, attempts.Distinct().Count());
            if (!result.MoreDocumentsPending) warm = true;
            if (warm)
            {
                Assert.Equal(0, result.UnresolvedCount);
                Assert.All(result.Evaluate(Subject, Fixed), decision => Assert.False(decision.Affected));
            }
            restart.Time.At = restart.Time.At.AddMinutes((result.MoreDocumentsPending ? 5 : 60) + 1);
            Assert.True(++passes < 160);
        }
        Assert.True(warm);
        foreach (var month in ids.Keys.Where(m => m != Month(Now)))
            Assert.InRange(stub.Documents.Count(m => m == month), 3, 4);
        Assert.InRange(stub.Documents.Count(m => m == Month(Now)), 65, 74);
    }

    [Fact]
    public async Task RequiredMonthsTakePriorityAndARevisedDocumentReplacesItsOldDecisions()
    {
        using var restart = new Restart();
        var requests = Months(16);
        var ids = requests.ToDictionary(p => Month(p.Value), p => p.Key);
        var revision = false;
        var stub = new Stub(month => Identified(month, Advisory(ids[month],
            revision ? [Fix("10.0.26300.12000")] : null)));
        using var http = new HttpClient(stub);
        var disk = restart.Disk();
        using var client = new WindowsKevClient(http, timeProvider: restart.Time, documents: disk);
        Assert.True((await client.ReadAsync(requests, CancellationToken.None)).Complete);
        stub.Documents.Clear();
        revision = true;
        restart.Time.At = Now.AddHours(23);
        requests.Add(Cve, Now);
        ids.Add(Month(Now), Cve);

        var refreshing = await client.ReadAsync(requests, CancellationToken.None);
        Assert.True(refreshing.Complete);
        Assert.True(refreshing.MoreDocumentsPending);
        Assert.Equal(16, stub.Documents.Count);
        Assert.Equal(Month(Now), stub.Documents[0]);
        foreach (var d in refreshing.Evaluate(Subject, Fixed))
            Assert.Equal(stub.Documents.Contains(Month(requests[d.Cve])), d.Affected);
        restart.Time.At = restart.Time.At.AddMinutes(5);
        var renewed = await client.ReadAsync(requests, CancellationToken.None);
        Assert.False(renewed.MoreDocumentsPending);
        Assert.All(renewed.Evaluate(Subject, Fixed), d => Assert.True(d.Affected));
        Assert.Equal(17, stub.Documents.Distinct().Count());
        using var restarted = new WindowsKevClient(http, timeProvider: restart.Time, documents: disk);
        var restored = await restarted.ReadAsync(requests, CancellationToken.None);
        Assert.All(restored.Evaluate(Subject, Fixed), d => Assert.True(d.Affected));
        Assert.Equal(17, stub.Documents.Count);
    }

    [Fact]
    public async Task FailedRenewalsDoNotStarveLaterMonthsOrExtendAnOriginalDeadline()
    {
        using var restart = new Restart();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var requests = Months(32);
        var ids = requests.ToDictionary(p => Month(p.Value), p => p.Key);
        var failures = new HashSet<string>();
        var stub = new Stub(month => failures.Contains(month)
            ? new(HttpStatusCode.ServiceUnavailable) : Identified(month, Advisory(ids[month])));
        using var http = new HttpClient(stub);
        using var first = new WindowsKevClient(http, cache, restart.Time, restart.Disk());
        Assert.True((await first.ReadAsync(requests, CancellationToken.None)).MoreDocumentsPending);
        Assert.True((await first.ReadAsync(requests, CancellationToken.None)).Complete);
        failures.UnionWith(stub.Documents.Take(16));
        stub.Documents.Clear();
        restart.Time.At = Now.AddHours(23);
        for (var pass = 0; pass < 2; pass++)
        {
            using var next = new WindowsKevClient(http, cache, restart.Time, restart.Disk());
            var reading = await next.ReadAsync(requests, CancellationToken.None);
            Assert.True(reading.Complete);
            Assert.True(reading.MoreDocumentsPending);
            restart.Time.At = restart.Time.At.AddMinutes(5);
        }
        Assert.Equal(32, stub.Documents.Distinct().Count());
        Assert.Equal(32, stub.Documents.Count);
        restart.Time.At = Now.AddHours(24);
        using var after = new WindowsKevClient(http, timeProvider: restart.Time, documents: restart.Disk());
        var expired = await after.ReadAsync(requests, CancellationToken.None);
        Assert.Equal(16, expired.UnresolvedCount);
        foreach (var d in expired.Evaluate(Subject, Fixed))
            Assert.Equal(failures.Contains(Month(requests[d.Cve])) ? (bool?)null : false, d.Affected);
    }
}
