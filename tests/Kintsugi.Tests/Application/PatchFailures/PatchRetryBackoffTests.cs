using Kintsugi.Application.PatchFailures;
using Kintsugi.Application.UpgradePaths.Queries.GetUpgradeStatuses;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;
using Kintsugi.Tests.Application.SoftwareTitles;

namespace Kintsugi.Tests.Application.PatchFailures;

/// <summary>
/// A row that fails the same way every cycle is offered to the agent once a day, not every cycle:
/// <see cref="PatchRetryBackoff"/> as the work list applies it.
/// </summary>
public class PatchRetryBackoffTests
{
    private readonly SoftwareTestbed _bed = new();

    private async Task<IReadOnlyList<string>> WorkListNamesAsync() =>
        (await new GetUpgradeStatusesQueryHandler(_bed.UpgradePaths, _bed.Hosts, _bed.Installed, _bed.Titles, _bed.Secrets, _bed.ForcedRuns, _bed.Failures, _bed.Printers)
            .Handle(new GetUpgradeStatusesQuery("SERIAL-1"), CancellationToken.None))
        .Select(r => r.ApplicationName).ToList();

    /// <summary>Firefox 1.0 installed, 2.0 the latest, and a signed script to get there: a row the agent is told to patch.</summary>
    private void FirefoxIsBehind(string latest = "2.0")
    {
        _bed.Install("Firefox");
        _bed.Script("Firefox", "Windows", "# --appName --appId --update-version --update", signed: true, latestVersion: latest);
    }

    /// <summary>Firefox failing <paramref name="times"/> times trying to reach 2.0, the last of them <paramref name="ago"/> ago.</summary>
    private PatchFailure Failing(int times, TimeSpan? ago = null)
    {
        var at = DateTimeOffset.UtcNow - (ago ?? TimeSpan.FromHours(1));
        var failure = PatchFailure.Open(_bed.Host.Id, "Firefox", "Windows", "1.0", "2.0", "the script failed", at);
        for (var i = 1; i < times; i++)
        {
            failure.RecordAnotherFailure("Windows", "1.0", "2.0", "the script failed", at);
        }

        _bed.Context.PatchFailures.Add(failure);
        _bed.Context.SaveChanges();
        return failure;
    }

    [Fact]
    public async Task ARowStillGetsItsFreeAttempts_BeforeItBacksOff()
    {
        FirefoxIsBehind();
        Failing(PatchRetryBackoff.FreeAttempts - 1);

        Assert.Contains("Firefox", await WorkListNamesAsync());
    }

    [Fact]
    public async Task ARowThatKeepsFailing_IsLeftOffTheWorkList_UntilADayHasPassed()
    {
        FirefoxIsBehind();
        Failing(PatchRetryBackoff.FreeAttempts);

        Assert.DoesNotContain("Firefox", await WorkListNamesAsync());
    }

    [Fact]
    public async Task ABackedOffRow_ComesBack_OnceTheLastFailureIsOverADayOld()
    {
        FirefoxIsBehind();
        Failing(PatchRetryBackoff.FreeAttempts, ago: PatchRetryBackoff.Interval + TimeSpan.FromMinutes(1));

        Assert.Contains("Firefox", await WorkListNamesAsync());
    }

    [Fact]
    public async Task PatchNow_StillTriesABackedOffRow()
    {
        FirefoxIsBehind();
        Failing(PatchRetryBackoff.FreeAttempts);
        _bed.Push("Firefox");

        Assert.Contains("Firefox", await WorkListNamesAsync());
    }

    [Fact]
    public async Task ANewerTarget_IsWorthATry_EvenForABackedOffRow()
    {
        FirefoxIsBehind(latest: "3.0");
        Failing(PatchRetryBackoff.FreeAttempts); // failed trying to reach 2.0

        Assert.Contains("Firefox", await WorkListNamesAsync());
    }

    [Fact]
    public async Task ASignedRepair_GivesTheRowAFreshTry()
    {
        FirefoxIsBehind();
        // Signing a repair settles the path's failures as ScriptRepaired; the next failure reopens the row.
        Failing(PatchRetryBackoff.FreeAttempts).Resolve(PatchFailureResolution.ScriptRepaired);

        Assert.Contains("Firefox", await WorkListNamesAsync());
    }
}
