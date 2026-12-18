using Kintsugi.Application.Autonomy.Commands.RecordKevExposures;
using Kintsugi.Application.Common.Interfaces;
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
        public readonly TaskCompletionSource<Action> Waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime == TimeSpan.FromMinutes(2))
                Waiting.TrySetResult(() => callback(state));
            return base.CreateTimer(callback, state, dueTime, period);
        }
    }

    [Theory]
    [InlineData("disabled")]
    [InlineData("error")]
    [InlineData("timeout")]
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
        if (outcome == "disabled")
            services.AddDbContext<ApplicationDbContext>(o => o.UseInMemoryDatabase(Guid.NewGuid().ToString()));
        await using var provider = services.BuildServiceProvider();
        var scopes = provider.GetRequiredService<IServiceScopeFactory>();
        using var ledger = new KevExposureBackgroundService(scopes, Mock.Of<IKevRefreshPublisher>(), store, clock,
            NullLogger<KevExposureBackgroundService>.Instance);
        using var evidence = new KevEvidenceBackgroundService(scopes, store, clock,
            NullLogger<KevEvidenceBackgroundService>.Instance);
        await ledger.StartAsync(CancellationToken.None);
        var timeout = await clock.Waiting.Task.WaitAsync(TestDeadline);
        store.Publish(new(null, clock.GetUtcNow(), null, null));
        Assert.False(store.InitialRefresh.IsCompleted);
        Assert.False(started.Task.IsCompleted);
        if (outcome == "cancel")
        {
            await ledger.StopAsync(CancellationToken.None).WaitAsync(TestDeadline);
            Assert.False(started.Task.IsCompleted);
            return;
        }
        if (outcome == "timeout") timeout();
        else await evidence.StartAsync(CancellationToken.None);
        await started.Task.WaitAsync(TestDeadline);
        Assert.Equal(outcome != "timeout", store.InitialRefresh.IsCompleted);
        await ledger.StopAsync(CancellationToken.None).WaitAsync(TestDeadline);
        await evidence.StopAsync(CancellationToken.None).WaitAsync(TestDeadline);
        sender.Verify(s => s.Send(It.IsAny<RecordKevExposuresCommand>(), It.IsAny<CancellationToken>()), Times.Once);
    }
}
