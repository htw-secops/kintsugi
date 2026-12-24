using Kintsugi.Domain.Entities;

namespace Kintsugi.Tests.Domain;

/// <summary>What the integration feed's <c>synced_at</c> and <c>source_ok</c> rest on: the last successful read, never a failed one.</summary>
public class FalconSettingsSyncTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 9, 6, 0, 0, TimeSpan.Zero);

    private static FalconSettings Configured() => FalconSettings.Create(true, "id", "secret", "https://api.crowdstrike.com", null);

    [Fact]
    public void AFailedSync_MovesLastSyncUtc_ButNotTheLastSuccess()
    {
        var settings = Configured();
        settings.RecordSync(3, 0, 0, T0);

        settings.RecordSyncFailure("Falcon is down", T0.AddHours(1));

        Assert.Equal(T0.AddHours(1), settings.LastSyncUtc);
        Assert.Equal(T0, settings.LastSuccessUtc);
        Assert.False(settings.IsCurrent(T0.AddHours(1)));
    }

    [Fact]
    public void ASuccessfulSync_IsCurrent_OnlyWhileItIsRecent()
    {
        var settings = Configured();
        settings.RecordSync(3, 0, 0, T0);

        Assert.True(settings.IsCurrent(T0.AddMinutes(10)));
        Assert.True(settings.IsCurrent(T0 + FalconSettings.MaxSyncAge));
        // A timer that stopped: the status still says ok, the read is old.
        Assert.False(settings.IsCurrent(T0 + FalconSettings.MaxSyncAge + TimeSpan.FromMinutes(1)));
    }

    [Fact]
    public void NeverSynced_IsNotCurrent()
    {
        Assert.False(Configured().IsCurrent(T0));
        Assert.Null(Configured().LastSuccessUtc);
    }

    [Fact]
    public void ASuccess_ClearsTheErrorAndItsTime_AndRecordsWhenItWorked()
    {
        var settings = Configured();
        var at = DateTimeOffset.Parse("2026-12-22T01:00:00Z");
        settings.RecordConnectionError("CrowdStrike redirected the request.", at.AddHours(-1));
        Assert.NotNull(settings.LastErrorUtc);

        settings.RecordConnected(at);

        Assert.Null(settings.LastError);
        Assert.Null(settings.LastErrorUtc);
        Assert.Equal(at, settings.LastConnectedUtc);
    }

    [Fact]
    public void TheAlertIsDueOnTheThirdFailedPass_UntilItIsMarkedSent_AndAGoodPassStartsAgain()
    {
        var settings = Configured();

        Assert.False(settings.RecordFailedPass());
        Assert.False(settings.RecordFailedPass());
        Assert.True(settings.RecordFailedPass());
        Assert.True(settings.RecordFailedPass(), "still due while the post has not gone out");
        settings.MarkConnectionAlertSent();
        Assert.False(settings.RecordFailedPass());

        settings.RecordGoodPass();

        Assert.Equal(0, settings.FailedPasses);
        Assert.False(settings.ConnectionAlertSent);
        Assert.False(settings.RecordFailedPass());
    }
}
