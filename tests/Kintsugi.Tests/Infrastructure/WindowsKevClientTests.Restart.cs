using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Globalization;
using System.Net;
using Kintsugi.Application.Vulnerabilities;
using Kintsugi.Infrastructure.Vulnerabilities;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Kintsugi.Tests.Infrastructure;

public sealed partial class WindowsKevClientTests
{
    private sealed class RestartClock : TimeProvider
    {
        public DateTimeOffset At = Now;
        public override DateTimeOffset GetUtcNow() => At;
    }

    private sealed class Restart : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory();
        private readonly IDataProtectionProvider _keys = new EphemeralDataProtectionProvider();
        public string Folder => Path.Combine(_root.FullName, ".kev-msrc");
        public RestartClock Time { get; } = new();

        public WindowsKevDocumentCache Disk(bool otherKey = false) => new(
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AgentPackages:Directory"] = _root.FullName
            }).Build(), otherKey ? new EphemeralDataProtectionProvider() : _keys, NullLogger<WindowsKevDocumentCache>.Instance);

        public void Dispose() => _root.Delete(true);
    }

    private static HttpResponseMessage Identified(string month, params object[] facts) =>
        Json(Document(facts).Replace("{\"ProductTree\"",
            "{\"DocumentTracking\":{\"Identification\":{\"ID\":{\"Value\":\"" + month + "\"}}},\"ProductTree\""));

    [Fact]
    public async Task AReleaseWithSeveralMegabytesOfRepeatedProductsFitsOneBoundedSlot()
    {
        using var restart = new Restart();
        var products = Enumerable.Range(0, 48).Select(i => new WindowsKevProduct(
            Subject, "servicing-" + i, new Version(Fixed), "KB5135566")).ToImmutableArray();
        var facts = Enumerable.Range(0, 800).Select(i => new WindowsKevAdvisory(
            $"CVE-2026-{10000 + i}", products, false)).ToFrozenDictionary(a => a.Cve);
        var month = new DateOnly(2026, 12, 1);
        await restart.Disk().WriteAsync(month, new WindowsKevDocument(Now, facts), CancellationToken.None);
        var file = Assert.Single(Directory.GetFiles(restart.Folder));
        Assert.InRange(new FileInfo(file).Length, 1L, 1024L * 1024L);
        var restored = await restart.Disk().ReadAsync(month, CancellationToken.None);
        Assert.NotNull(restored);
        Assert.Equal(Now, restored.ReceivedUtc);
        Assert.Equal(facts.Count, restored.Facts.Count);
        Assert.Equal(products.ToArray(), restored.Facts["CVE-2026-10799"].Products.ToArray());
    }

    [Fact]
    public async Task RestartReevaluatesCurrentRequestsAndDoesNotCacheThePreviousSelection()
    {
        using var restart = new Restart();
        var stub = new Stub(month => Identified(month, Advisory(), Advisory(Other), FrameworkAdvisory()));
        using var http = new HttpClient(stub);
        var requested = new Dictionary<string, DateTimeOffset> { [Cve] = Now };
        using (var cold = new WindowsKevClient(http, timeProvider: restart.Time, documents: restart.Disk()))
            Assert.True((await cold.ReadAsync(requested, CancellationToken.None)).Complete);
        requested.Remove(Cve);
        requested.Add(Other, Now);
        requested.Add(FrameworkCve, Now);
        using var warm = new WindowsKevClient(http, timeProvider: restart.Time, documents: restart.Disk());
        var after = await warm.ReadAsync(requested, CancellationToken.None);
        Assert.Equal("2026-Dec", Assert.Single(stub.Documents));
        var decisions = after.Evaluate(Subject, Fixed);
        Assert.DoesNotContain(decisions, d => d.Cve == Cve);
        Assert.False(Assert.Single(decisions, d => d.Cve == Other).Affected);
        Assert.True(Assert.Single(after.Evaluate(Subject, "10.0.26300.10000"), d => d.Cve == Other).Affected);
        var offer = Assert.Single(after.EvaluateFrameworkOffer("windows_11_24h2", FrameworkTitle));
        Assert.Equal(FrameworkCve, offer.Cve);
        Assert.Equal("KB5137282", offer.Kb);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NeitherDiskNorMemoryRestartsTheOriginalExpiry(bool priorMonth)
    {
        using var restart = new Restart();
        var original = Now.AddDays(14).AddMinutes(-30); // 31 December, 23:30 UTC.
        restart.Time.At = original;
        var stub = new Stub(month => Identified(month, Advisory()));
        using var http = new HttpClient(stub);
        var request = new Dictionary<string, DateTimeOffset> { [Cve] = priorMonth ? Now.AddMonths(-1) : Now };
        using (var cold = new WindowsKevClient(http, timeProvider: restart.Time, documents: restart.Disk()))
            await cold.ReadAsync(request, CancellationToken.None);

        var expiry = original.AddHours(priorMonth ? 24 : 1);
        restart.Time.At = expiry.AddSeconds(-1);
        using var warm = new WindowsKevClient(http, timeProvider: restart.Time, documents: restart.Disk());
        Assert.True((await warm.ReadAsync(request, CancellationToken.None)).Complete);
        Assert.Single(stub.Documents);
        restart.Time.At = expiry;
        Assert.True((await warm.ReadAsync(request, CancellationToken.None)).Complete);
        Assert.Equal(2, stub.Documents.Count);
    }

    [Theory]
    [InlineData("tampered")]
    [InlineData("swapped")]
    [InlineData("other-key")]
    [InlineData("oversized")]
    [InlineData("future")]
    [InlineData("missing-id")]
    [InlineData("no-storage")]
    public async Task InvalidOrUnavailableDiskEvidenceCannotRestoreAnEarlierDecision(string failure)
    {
        using var restart = new Restart();
        var stub = new Stub(month => failure == "missing-id" ? Json(Document(Advisory())) : Identified(month, Advisory()));
        using var http = new HttpClient(stub);
        if (failure == "no-storage") await File.WriteAllTextAsync(restart.Folder, "reserved");
        var request = new Dictionary<string, DateTimeOffset> { [Cve] = Now.AddDays(-1) };
        using (var cold = new WindowsKevClient(http, timeProvider: restart.Time, documents: restart.Disk()))
            Assert.True((await cold.ReadAsync(request, CancellationToken.None)).Complete);

        if (failure is "tampered" or "oversized")
        {
            var path = Assert.Single(Directory.GetFiles(restart.Folder));
            if (failure == "tampered")
            {
                var bytes = await File.ReadAllBytesAsync(path);
                bytes[^1] ^= 1;
                await File.WriteAllBytesAsync(path, bytes);
            }
            else
            {
                using var output = File.OpenWrite(path);
                output.SetLength(4 * 1024 * 1024 + 1);
            }
        }
        if (failure == "future") restart.Time.At = Now.AddMinutes(-1);
        if (failure == "swapped")
        {
            var path = Assert.Single(Directory.GetFiles(restart.Folder));
            var previous = Now.AddMonths(-1);
            var slot = (previous.Year * 12 + previous.Month - 1) % WindowsKevClient.HistoryMonths;
            File.Move(path, Path.Combine(restart.Folder, slot.ToString("D3", CultureInfo.InvariantCulture) + ".bin"));
            request[Cve] = previous;
        }
        var unavailable = new Stub(_ => new(HttpStatusCode.ServiceUnavailable));
        using var offline = new HttpClient(unavailable);
        using var warm = new WindowsKevClient(offline, timeProvider: restart.Time, documents: restart.Disk(failure == "other-key"));
        var reading = await warm.ReadAsync(request, CancellationToken.None);
        Assert.Single(unavailable.Documents);
        Assert.False(reading.Complete);
        Assert.Null(Assert.Single(reading.Evaluate(Subject, Fixed)).Affected);
    }

    [Fact]
    public async Task OlderDocumentsSurviveTheNetworkLimitAndTheNextPassContinuesForward()
    {
        using var restart = new Restart();
        var dates = Enumerable.Range(0, 19).ToDictionary(i => $"CVE-2025-{30000 + i}", i => Now.AddMonths(-i));
        var byMonth = dates.ToDictionary(p => p.Value.ToString("yyyy-MMM", CultureInfo.InvariantCulture), p => p.Key);
        var stub = new Stub(month => Identified(month, Advisory(byMonth[month])));
        using var http = new HttpClient(stub);
        var oldest = dates.Last();
        using (var before = new WindowsKevClient(http, timeProvider: restart.Time, documents: restart.Disk()))
            await before.ReadAsync(new Dictionary<string, DateTimeOffset> { [oldest.Key] = oldest.Value }, CancellationToken.None);
        stub.Documents.Clear();
        using (var first = new WindowsKevClient(http, timeProvider: restart.Time, documents: restart.Disk()))
        {
            var partial = await first.ReadAsync(dates, CancellationToken.None);
            Assert.Equal(16, stub.Documents.Count);
            Assert.True(partial.MoreDocumentsPending);
            Assert.Equal(2, partial.UnresolvedCount);
            Assert.False(Assert.Single(partial.Evaluate(Subject, Fixed), d => d.Cve == oldest.Key).Affected);
        }
        using var second = new WindowsKevClient(http, timeProvider: restart.Time, documents: restart.Disk());
        var reading = await second.ReadAsync(dates, CancellationToken.None);
        Assert.True(reading.Complete);
        Assert.False(reading.MoreDocumentsPending);
        Assert.Equal(18, stub.Documents.Count);
        Assert.Equal(19, Directory.GetFiles(restart.Folder).Length);
    }
}
