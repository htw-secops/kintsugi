using Kintsugi.Application.Autonomy.Commands.RecordKevExposures;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.Vulnerabilities;
using Kintsugi.Domain.Entities;
using Kintsugi.Infrastructure.Persistence;
using Kintsugi.Infrastructure.Vulnerabilities;
using Kintsugi.WebApi.HostActivity;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Kintsugi.Tests.Infrastructure;

public class KevStartupTests
{
    private static readonly TimeSpan TestDeadline = TimeSpan.FromSeconds(10);

    private sealed class StartupClock : TimeProvider
    {
        private readonly DateTimeOffset _now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => _now;
        public readonly TaskCompletionSource<Action> Waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime == TimeSpan.FromMinutes(2))
                Waiting.TrySetResult(() => callback(state));
            return base.CreateTimer(callback, state, dueTime, period);
        }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task TheFirstReadingWaitsForWindowsEvenIfNvdOrTheScheduleFails(bool nvdTimeout, bool scheduleError)
    {
        var clock = new StartupClock();
        var store = new KevEvidenceStore();
        var now = clock.GetUtcNow();
        var settings = VulnerabilitySettings.Create(true, null, null, null, null);
        settings.RecordKevRefresh("test", now);
        var advisory = Vulnerability.Create("CVE-2026-12345");
        advisory.ApplyKevEntry(now.AddDays(-1), null, false, null, null, "Microsoft");
        var windowsEvidence = new WindowsKevEvidence([advisory.CveId], []);
        var windows = new Mock<IWindowsKevClient>();
        var startedWindows = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishWindows = new TaskCompletionSource<WindowsKevEvidence>(TaskCreationOptions.RunContinuationsAsynchronously);
        windows.Setup(c => c.ReadAsync(It.IsAny<IReadOnlyDictionary<string, DateTimeOffset>>(), It.IsAny<CancellationToken>()))
            .Returns((IReadOnlyDictionary<string, DateTimeOffset> _, CancellationToken ct) =>
            {
                startedWindows.TrySetResult();
                return finishWindows.Task.WaitAsync(ct);
            });
        var nvd = new Mock<INvdKevClient>();
        var index = new Mock<INvdKevIndex>();
        index.SetupGet(i => i.Published).Returns(new Dictionary<string, DateTimeOffset?> { [advisory.CveId] = now.AddDays(-2) });
        var fetching = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        nvd.Setup(c => c.ReadKevAsync(null, It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .Returns(async (string? _, IReadOnlyCollection<string> _, CancellationToken ct) =>
            {
                fetching.TrySetResult();
                if (nvdTimeout) await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return index.Object;
            });
        var first = new TaskCompletionSource<KevEvidence>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sender = new Mock<ISender>();
        sender.Setup(s => s.Send(It.IsAny<RecordKevExposuresCommand>(), It.IsAny<CancellationToken>()))
            .Returns(() => { first.TrySetResult(store.Current); return Task.FromResult<DateTimeOffset?>(null); });
        var name = Guid.NewGuid().ToString();
        await using var provider = new ServiceCollection().AddDbContext<ApplicationDbContext>(o => o.UseInMemoryDatabase(name))
            .AddSingleton(sender.Object).AddSingleton(nvd.Object).AddSingleton(windows.Object).BuildServiceProvider();
        var scopes = provider.GetRequiredService<IServiceScopeFactory>();
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.AddRange(settings, advisory);
            if (scheduleError)
            {
                // Force only the previous-generation SingleOrDefault query to fail.
                var extra = new KevExposureRefresh();
                db.Entry(extra).Property(r => r.Id).CurrentValue = 2;
                db.AddRange(new KevExposureRefresh(), extra);
            }
            await db.SaveChangesAsync();
        }
        using var ledger = new KevExposureBackgroundService(scopes, Mock.Of<IKevRefreshPublisher>(), store, clock,
            NullLogger<KevExposureBackgroundService>.Instance);
        using var evidence = new KevEvidenceBackgroundService(scopes, store, clock,
            NullLogger<KevEvidenceBackgroundService>.Instance);
        await ledger.StartAsync(CancellationToken.None);
        await evidence.StartAsync(CancellationToken.None);
        try
        {
            await fetching.Task.WaitAsync(TestDeadline);
            if (nvdTimeout) (await clock.Waiting.Task.WaitAsync(TestDeadline))();
            await startedWindows.Task.WaitAsync(TestDeadline);
            Assert.False(store.InitialRefresh.IsCompleted);
            Assert.False(first.Task.IsCompleted);
            var directory = new WingetCatalogue(now);
            store.Update(current => current with { Winget = directory });
            finishWindows.SetResult(windowsEvidence);
            var measured = await first.Task.WaitAsync(TestDeadline);
            Assert.Same(windowsEvidence, measured.Windows);
            Assert.Same(directory, measured.Winget);
            Assert.Equal(nvdTimeout ? null : now, measured.NvdUtc);
            Assert.Same(nvdTimeout ? null : index.Object, measured.Nvd);
            Assert.True(store.InitialRefresh.IsCompletedSuccessfully);
        }
        finally
        {
            await evidence.StopAsync(CancellationToken.None).WaitAsync(TestDeadline);
            await ledger.StopAsync(CancellationToken.None).WaitAsync(TestDeadline);
        }
    }

    private sealed class SlowDirectory : HttpMessageHandler
    {
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Started.TrySetResult();
            await Release.Task.WaitAsync(token);
            return new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable);
        }
    }

    [Fact]
    public async Task ABlockedDirectoryCannotDelayTheLedgerOrRenewAnEarlierDirectory()
    {
        var store = new KevEvidenceStore();
        var clock = new StartupClock();
        var now = clock.GetUtcNow();
        var prior = new WingetCatalogue(now.AddDays(-1));
        store.Publish(store.Current with { Winget = prior, OfficeUtc = now });
        var settings = VulnerabilitySettings.Create(true, null, null, null, null);
        settings.RecordKevRefresh("test", now);
        var handler = new SlowDirectory();
        using var http = new HttpClient(handler);
        var nvd = new Mock<INvdKevClient>();
        var index = Mock.Of<INvdKevIndex>();
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        nvd.Setup(c => c.ReadKevAsync(null, It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .Returns(() => { reading.TrySetResult(); return Task.FromResult(index); });
        var name = Guid.NewGuid().ToString();
        await using var provider = new ServiceCollection().AddDbContext<ApplicationDbContext>(o => o.UseInMemoryDatabase(name))
            .AddSingleton(nvd.Object).AddSingleton(new WingetCatalogueClient(http, clock)).BuildServiceProvider();
        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.AddRange(settings, new Host("test", "serial", "Windows 11"));
            await db.SaveChangesAsync();
        }
        using var worker = new KevEvidenceBackgroundService(provider.GetRequiredService<IServiceScopeFactory>(), store, clock,
            NullLogger<KevEvidenceBackgroundService>.Instance);
        await worker.StartAsync(CancellationToken.None);
        try
        {
            await Task.WhenAll(handler.Started.Task, reading.Task).WaitAsync(TestDeadline);
            await store.InitialRefresh.WaitAsync(TestDeadline);
            Assert.False(handler.Release.Task.IsCompleted);
            Assert.Same(index, store.Current.Nvd);
            Assert.Same(prior, store.Current.Winget);
            handler.Release.SetResult();
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None).WaitAsync(TestDeadline);
        }
    }

    [Theory]
    [InlineData("disabled")]
    [InlineData("error")]
    [InlineData("early")]
    [InlineData("expired")]
    [InlineData("due")]
    [InlineData("method-change")]
    [InlineData("cancel")]
    public async Task FirstLedgerPassWaitsForEvidenceButCannotBlockIndefinitely(string outcome)
    {
        var clock = new StartupClock();
        var store = new KevEvidenceStore();
        var services = new ServiceCollection();
        var sender = new Mock<ISender>();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sender.Setup(s => s.Send(It.IsAny<RecordKevExposuresCommand>(), It.IsAny<CancellationToken>()))
            .Returns(() => { started.TrySetResult(); return Task.FromResult<DateTimeOffset?>(null); });
        services.AddSingleton(sender.Object);
        var name = Guid.NewGuid().ToString();
        if (outcome != "error")
            services.AddDbContext<ApplicationDbContext>(o => o.UseInMemoryDatabase(name));
        await using var provider = services.BuildServiceProvider();
        if (outcome is "early" or "expired" or "method-change" or "due")
        {
            var now = clock.GetUtcNow();
            var prior = new KevExposureRefresh();
            var synced = now.AddMinutes(outcome == "due" ? -5 : -3);
            var coverage = new KevCoverage { AssessmentVersion = outcome == "method-change" ? "previous" : KevCoverage.Version };
            prior.Record(synced, synced, 1, coverage, outcome == "expired" ? now : now.AddMinutes(3));
            await using var scope = provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.Add(prior);
            await db.SaveChangesAsync();
        }
        var scopes = provider.GetRequiredService<IServiceScopeFactory>();
        using var ledger = new KevExposureBackgroundService(scopes, Mock.Of<IKevRefreshPublisher>(), store, clock,
            NullLogger<KevExposureBackgroundService>.Instance);
        using var evidence = new KevEvidenceBackgroundService(scopes, store, clock,
            NullLogger<KevEvidenceBackgroundService>.Instance);
        await ledger.StartAsync(CancellationToken.None);
        store.Publish(new(null, clock.GetUtcNow(), null, null));
        Assert.False(store.InitialRefresh.IsCompleted);
        Assert.False(started.Task.IsCompleted);
        if (outcome == "cancel")
        {
            await ledger.StopAsync(CancellationToken.None).WaitAsync(TestDeadline);
            Assert.False(started.Task.IsCompleted);
            return;
        }
        await evidence.StartAsync(CancellationToken.None);
        if (outcome is "early" or "expired")
        {
            var eligible = await clock.Waiting.Task.WaitAsync(TestDeadline);
            Assert.False(started.Task.IsCompleted);
            eligible();
        }
        await started.Task.WaitAsync(TestDeadline);
        Assert.True(store.InitialRefresh.IsCompletedSuccessfully);
        Assert.Equal(outcome is "early" or "expired", clock.Waiting.Task.IsCompleted);
        await ledger.StopAsync(CancellationToken.None).WaitAsync(TestDeadline);
        await evidence.StopAsync(CancellationToken.None).WaitAsync(TestDeadline);
        sender.Verify(s => s.Send(It.IsAny<RecordKevExposuresCommand>(), It.IsAny<CancellationToken>()), Times.Once);
    }
}
