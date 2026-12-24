using System.Net;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Moq;
using Kintsugi.Application.Autonomy;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.FalconRepair;
using Kintsugi.Application.HostActivity;
using Kintsugi.Application.LogCollections;
using Kintsugi.Application.SecurityAgentInstall;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;
using Kintsugi.Domain.Exceptions;
using Kintsugi.Infrastructure.FalconRepair;
using Kintsugi.Infrastructure.Persistence;
using Kintsugi.Infrastructure.Persistence.Repositories;

namespace Kintsugi.Tests.Application.FalconRepair;

/// <summary>
/// The CrowdStrike repair route (IP-1342) against an InMemory database and the real repositories, with Falcon itself a mock. Nothing
/// here talks to a real tenant, and every id is made up.
/// </summary>
public class FalconRepairRouteTests
{
    private const string Device = "0123456789abcdef0123456789abcdef";
    private const string Failure = @"Windows rolled it back after the restart, setup result 0xC1900101-0x20017, and setup could not copy CrowdStrike\CSBoot.sys into the new Windows";

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly ApplicationDbContext _db = new(new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
    private readonly Clock _clock = new();
    private readonly Mock<IFalconRepairRouteClient> _falcon = new();
    private readonly Mock<IChatWebhookClient> _chat = new();
    private readonly Mock<IDeviceInvestigationRepository> _investigation = new();
    private readonly Host _host = new("pc-1", "SERIAL-1", "Windows 11 Pro");

    public FalconRepairRouteTests()
    {
        _db.Hosts.Add(_host);
        _db.FalconSettings.Add(FalconSettings.Create(true, "client", "secret", "https://api.crowdstrike.com", null));
        var row = HostSecurityAgent.Create(_host.Id, "crowdstrike_falcon", _clock.Now);
        row.Report(SecurityAgentStatus.Ok, null, "7.18.17106.0", Device, true, _clock.Now, null, _clock.Now);
        _db.HostSecurityAgents.Add(row);
        _db.PatchFailures.Add(PatchFailure.Open(_host.Id, "Windows", "Windows", null, null, Failure, _clock.Now));
        _db.SaveChanges();

        var n = 0;
        _falcon.Setup(f => f.CreateStaticHostGroupAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(() => $"group-{++n}");
        _falcon.Setup(f => f.CreateUninstallProtectionOffPolicyAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(() => $"policy-{++n}");
        _falcon.Setup(f => f.GetDevicePolicyAsync(Device, It.IsAny<CancellationToken>())).ReturnsAsync((FalconDevicePolicy?)null);
    }

    private FalconRepairRouteRepository Routes => new(_db);

    private Task<FalconRepairRouteDto> Click(Guid? hostId = null) =>
        new RequestFalconRepairRouteCommandHandler(
            new HostRepository(_db), new PatchFailureRepository(_db), new SecurityAgentRepository(_db), new FalconSettingsRepository(_db),
            Routes, new HostEventRecorder(new HostEventRepository(_db)), _db, _clock)
            .Handle(new RequestFalconRepairRouteCommand(hostId ?? _host.Id, "admin@example.com"), CancellationToken.None);

    private Task<FalconRepairRouteRunResult> Pass() =>
        new AdvanceFalconRepairRoutesCommandHandler(
            Routes, _falcon.Object, new HostRepository(_db), new LogCollectionRepository(_db), new SecurityAgentInstallRepository(_db),
            new HostEventRecorder(new HostEventRepository(_db)), _investigation.Object, _chat.Object, _db, _clock, new SecurityAgentRepository(_db))
            .Handle(new AdvanceFalconRepairRoutesCommand(), CancellationToken.None);

    private async Task<FalconRepairRoute> Only() => (await _db.FalconRepairRoutes.SingleAsync());

    /// <summary>A route sitting in <paramref name="state"/>, with the Falcon ids and uninstall time a real one would hold there.</summary>
    private async Task<FalconRepairRoute> RouteIn(FalconRepairRouteState state)
    {
        await Click();
        var route = await Only();
        if (state >= FalconRepairRouteState.Unprotected)
        {
            route.RecordObjects("group-1", "policy-1");
        }

        foreach (var step in Enum.GetValues<FalconRepairRouteState>().Where(s => s > FalconRepairRouteState.Requested && s <= state && s != FalconRepairRouteState.Failed))
        {
            route.MoveTo(step, _clock.Now);
        }

        await _db.SaveChangesAsync();
        return route;
    }

    private static string RepairState(string stage, string? outcome, DateTimeOffset? at) =>
        $"{{\"repairInstall\":{{\"stage\":\"{stage}\"{(outcome is null ? "" : $",\"outcome\":\"{outcome}\",\"outcomeUtc\":\"{at!.Value.UtcDateTime:yyyy-MM-ddTHH:mm:ssZ}\"")}}}}}";

    // ---- the trigger ------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(@"setup result 0xC1900101-0x20017, could not copy CrowdStrike\CSBoot.sys", true)]
    [InlineData("0xc1900101 CSDeviceControl.sys", true)]
    [InlineData("0xC1900101 and CSFirmwareAnalysis", true)]
    [InlineData("rolled back, 0xC1900101, CSAgent.sys missing", true)]
    [InlineData("0xC1900101 on a printer driver", false)]
    [InlineData("CSBoot.sys could not be copied", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void TheTriggerNeedsACrowdStrikeDriverAndTheSetupErrorTogether(string? text, bool expected) =>
        Assert.Equal(expected, FalconRepairTrigger.Matches(text));

    [Fact]
    public void OnlyAnOperatingSystemFailureCountsForTheTrigger()
    {
        var other = PatchFailure.Open(Guid.NewGuid(), "Some App", "Windows", null, null, Failure, DateTimeOffset.UtcNow);
        Assert.False(FalconRepairTrigger.Matches([other]));
        Assert.True(FalconRepairTrigger.Matches([PatchFailure.Open(Guid.NewGuid(), "Windows", "Windows", null, null, Failure, DateTimeOffset.UtcNow)]));
    }

    // ---- the click --------------------------------------------------------------------------------------------

    [Fact]
    public async Task NothingStartsARouteButAClickAndAPassWithNoRouteCallsNothing()
    {
        var result = await Pass();
        Assert.Equal(0, result.Advanced);
        Assert.Empty(_db.FalconRepairRoutes);
        _falcon.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task AClickOnABlockedPcOpensARouteAndRecordsWhoClicked()
    {
        var dto = await Click();
        Assert.Equal("Requested", dto.State);
        var route = await Only();
        Assert.Equal("admin@example.com", route.RequestedBy);
        Assert.Equal(Device, route.FalconDeviceIdBefore);
        Assert.Equal("7.18.17106.0", route.SensorVersionBefore);
        Assert.Contains(_db.HostEvents, e => e.Kind == HostEventKind.FalconRepairRoute && e.Actor == "admin@example.com");
    }

    [Fact]
    public async Task APcWhoseRepairWasNotBlockedByCrowdStrikeIsRefused()
    {
        foreach (var f in _db.PatchFailures) { _db.PatchFailures.Remove(f); }
        await _db.SaveChangesAsync();
        await Assert.ThrowsAsync<DomainException>(() => Click());
    }

    [Fact]
    public async Task OnlyOneRouteIsOpenPerHostAndThreeFleetWide()
    {
        await Click();
        await Assert.ThrowsAsync<ConflictException>(() => Click());

        for (var i = 0; i < 2; i++)
        {
            var other = new Host($"pc-x{i}", $"SERIAL-X{i}", "Windows 11 Pro");
            _db.Hosts.Add(other);
            var row = HostSecurityAgent.Create(other.Id, "crowdstrike_falcon", _clock.Now);
            row.Report(SecurityAgentStatus.Ok, null, "7.18.17106.0", $"device{i}", true, _clock.Now, null, _clock.Now);
            _db.HostSecurityAgents.Add(row);
            _db.PatchFailures.Add(PatchFailure.Open(other.Id, "Windows", "Windows", null, null, Failure, _clock.Now));
            await _db.SaveChangesAsync();
            await Click(other.Id);
        }

        var fourth = new Host("pc-x9", "SERIAL-X9", "Windows 11 Pro");
        _db.Hosts.Add(fourth);
        var r = HostSecurityAgent.Create(fourth.Id, "crowdstrike_falcon", _clock.Now);
        r.Report(SecurityAgentStatus.Ok, null, "7.18.17106.0", "device9", true, _clock.Now, null, _clock.Now);
        _db.HostSecurityAgents.Add(r);
        _db.PatchFailures.Add(PatchFailure.Open(fourth.Id, "Windows", "Windows", null, null, Failure, _clock.Now));
        await _db.SaveChangesAsync();
        await Assert.ThrowsAsync<ConflictException>(() => Click(fourth.Id));
    }

    [Fact]
    public async Task AServerAndAHostWithoutAGoodFalconRowAreRefused()
    {
        var row = await _db.HostSecurityAgents.SingleAsync();
        row.Report(SecurityAgentStatus.Missing, null, null, null, null, _clock.Now, null, _clock.Now);
        await _db.SaveChangesAsync();
        await Assert.ThrowsAsync<DomainException>(() => Click());
    }

    // ---- the state machine ------------------------------------------------------------------------------------

    private async Task CompleteUninstall(FalconRepairRoute route, string outcome = "done", string detail = "Falcon was uninstalled (exit code 0).")
    {
        var collection = await _db.LogCollections.SingleAsync(c => c.Id == route.UninstallCollectionId);
        Assert.Equal([LogCollection.FalconUninstallAction], collection.ActionList);
        collection.MarkClaimed(_clock.Now);
        var json = $"{{\"actions\":[{{\"action\":\"falcon-uninstall\",\"outcome\":\"{outcome}\",\"detail\":\"{detail}\"}}]}}";
        collection.Complete(_clock.Now, [1, 2, 3], 0, null, json);
        await _db.SaveChangesAsync();
    }

    [Fact]
    public async Task ARouteGoesAllTheWayFromTheClickToCleanedUp()
    {
        await Click();

        await Pass(); // Requested -> Unprotected
        var route = await Only();
        Assert.Equal(FalconRepairRouteState.Unprotected, route.State);
        Assert.Equal(("group-1", "policy-2"), (route.GroupId, route.PolicyId));
        _falcon.Verify(f => f.CreateStaticHostGroupAsync($"Kintsugi repair {route.Id:D} temporary", It.IsAny<CancellationToken>()));
        _falcon.Verify(f => f.AddHostToGroupAsync("group-1", Device, It.IsAny<CancellationToken>()));
        _falcon.Verify(f => f.CreateUninstallProtectionOffPolicyAsync($"Kintsugi repair {route.Id:D} temporary", "7.18.17106.0", It.IsAny<CancellationToken>()));
        _falcon.Verify(f => f.AssignGroupToPolicyAsync("policy-2", "group-1", It.IsAny<CancellationToken>()));
        _falcon.Verify(f => f.SetPolicyFirstInPrecedenceAsync("policy-2", It.IsAny<CancellationToken>()));

        // Falcon says the policy is not applied yet: wait. Then it is applied.
        await Pass();
        Assert.Equal(FalconRepairRouteState.Unprotected, (await Only()).State);
        _falcon.Setup(f => f.GetDevicePolicyAsync(Device, It.IsAny<CancellationToken>())).ReturnsAsync(new FalconDevicePolicy("policy-2", true, "DISABLED"));
        await Pass();
        route = await Only();
        Assert.Equal(FalconRepairRouteState.ProtectionOff, route.State);

        await Pass(); // asks the agent
        route = await Only();
        Assert.NotNull(route.UninstallCollectionId);
        await Pass(); // still waiting for the agent
        Assert.Equal(FalconRepairRouteState.ProtectionOff, (await Only()).State);

        await CompleteUninstall(route);
        await Pass(); // Uninstalled -> Repairing in one pass
        route = await Only();
        Assert.Equal(FalconRepairRouteState.Repairing, route.State);
        Assert.NotNull(route.UninstalledUtc);

        // A restart, however late, does not settle the repair: only the agent's own report of how it ended does (IP-1342 review).
        _host.RecordLastBoot(_clock.Now.AddMinutes(10), _clock.Now.AddMinutes(10));
        _host.RecordWindowsUpdateState(RepairState("staged", null, null));
        await _db.SaveChangesAsync();
        _clock.Now = _clock.Now.AddHours(3);
        await Pass();
        Assert.Equal(FalconRepairRouteState.Repairing, (await Only()).State);

        // An outcome from before the uninstall is history.
        _host.RecordWindowsUpdateState(RepairState("idle", "gaveUp", route.UninstalledUtc!.Value.AddDays(-2)));
        await _db.SaveChangesAsync();
        await Pass();
        Assert.Equal(FalconRepairRouteState.Repairing, (await Only()).State);

        _host.RecordWindowsUpdateState(RepairState("idle", "repaired", _clock.Now.AddMinutes(-5)));
        await _db.SaveChangesAsync();
        await Pass();
        route = await Only();
        Assert.Equal(FalconRepairRouteState.Reinstalling, route.State);

        await Pass(); // queues the reinstall
        route = await Only();
        var job = await _db.SecurityAgentInstallJobs.SingleAsync();
        Assert.Equal(route.ReinstallJobId, job.Id);
        Assert.Equal("7.18.17106.0", job.Version);
        Assert.NotNull(job.BypassReason);

        // The existing flow verifies the job; the route follows it.
        job.Start(_clock.Now);
        job.Installed(false, _clock.Now);
        job.Verify(_clock.Now);
        await _db.SaveChangesAsync();
        await Pass();
        Assert.True(FalconRepairRouteState.Verified == (await Only()).State, (await Only()).LastError);

        await Pass();
        route = await Only();
        Assert.Equal(FalconRepairRouteState.CleanedUp, route.State);
        Assert.False(route.IsOpen);
        _falcon.Verify(f => f.DeletePolicyAsync("policy-2", $"Kintsugi repair {route.Id:D} temporary", It.IsAny<CancellationToken>()), Times.Once);
        _falcon.Verify(f => f.DeleteHostGroupAsync("group-1", $"Kintsugi repair {route.Id:D} temporary", It.IsAny<CancellationToken>()), Times.Once);
        Assert.True(_db.HostEvents.Count(e => e.Kind == HostEventKind.FalconRepairRoute) >= 8, "every state change is an event");
    }

    [Fact]
    public async Task ProtectionThatNeverTurnsOffFailsTheRouteAfterAnHourAndCleansUp()
    {
        await Click();
        await Pass();
        _clock.Now = _clock.Now.AddMinutes(61);
        await Pass(); // Unprotected -> Failed
        var route = await Only();
        Assert.Equal(FalconRepairRouteState.Failed, route.State);
        Assert.Contains("within an hour", route.LastError);
        await Pass(); // clean-up
        route = await Only();
        Assert.True(route.CleanupDone);
        Assert.False(route.IsOpen);
        Assert.Empty(_db.SecurityAgentInstallJobs); // Falcon was never uninstalled, so nothing is put back
    }

    [Fact]
    public async Task APcThatNeverRunsTheUninstallFailsTheRouteAfter24HoursAndNothingIsReinstalled()
    {
        var route = await RouteIn(FalconRepairRouteState.ProtectionOff);
        _clock.Now = route.ProtectionOffUtc!.Value.AddHours(25);
        await Pass();
        Assert.Equal(FalconRepairRouteState.Failed, (await Only()).State);
        await Pass();
        Assert.True((await Only()).CleanupDone);
        Assert.Empty(_db.SecurityAgentInstallJobs);
    }

    [Fact]
    public async Task ARepairThatTakesPastThreeDaysFailsButFalconStillGoesBack()
    {
        var route = await RouteIn(FalconRepairRouteState.Repairing);
        _clock.Now = route.UninstalledUtc!.Value.AddDays(3).AddMinutes(1);
        await Pass();
        Assert.Equal(FalconRepairRouteState.Failed, (await Only()).State);
        await Pass();
        route = await Only();
        Assert.True(route.CleanupDone);
        var job = await _db.SecurityAgentInstallJobs.SingleAsync();
        Assert.Equal(route.ReinstallJobId, job.Id);
        _chat.Verify(c => c.PostAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never); // no webhook set in this test
    }

    [Fact]
    public async Task AFailedUninstallFailsTheRouteWithTheAgentsWords()
    {
        await Click();
        await Pass();
        _falcon.Setup(f => f.GetDevicePolicyAsync(Device, It.IsAny<CancellationToken>())).ReturnsAsync(new FalconDevicePolicy(null, false, "DISABLED"));
        await Pass();
        await Pass();
        await CompleteUninstall(await Only(), "failed", "Falcon's uninstaller exited with code 5.");
        await Pass();
        var route = await Only();
        Assert.Equal(FalconRepairRouteState.Failed, route.State);
        Assert.Contains("exited with code 5", route.LastError);
        Assert.Null(route.UninstalledUtc);
    }

    [Theory]
    [InlineData(FalconRepairRouteState.Requested)]
    [InlineData(FalconRepairRouteState.Unprotected)]
    [InlineData(FalconRepairRouteState.ProtectionOff)]
    [InlineData(FalconRepairRouteState.Repairing)]
    [InlineData(FalconRepairRouteState.Reinstalling)]
    [InlineData(FalconRepairRouteState.Verified)]
    public async Task EveryStateCleansUpWhateverTheRouteMadeAndClosesAfterAFailure(FalconRepairRouteState state)
    {
        var route = await RouteIn(state);
        route.Fail("test", _clock.Now);
        await _db.SaveChangesAsync();
        await Pass();
        route = await Only();
        Assert.True(route.CleanupDone);
        // Closed unless Falcon had been taken off: then it stays open until Falcon is back (finding 3).
        Assert.Equal(route.UninstalledUtc is not null, route.IsOpen);
        var expected = state >= FalconRepairRouteState.Unprotected ? Times.Once() : Times.Never();
        _falcon.Verify(f => f.DeletePolicyAsync("policy-1", It.IsAny<string>(), It.IsAny<CancellationToken>()), expected);
        _falcon.Verify(f => f.DeleteHostGroupAsync("group-1", It.IsAny<string>(), It.IsAny<CancellationToken>()), expected);
        // Falcon goes back exactly when it had been taken off.
        Assert.Equal(route.UninstalledUtc is null ? 0 : 1, _db.SecurityAgentInstallJobs.Count());
    }

    [Fact]
    public async Task ACleanUpFalconRefusesIsRetriedAndTheRouteStaysOpen()
    {
        var route = await RouteIn(FalconRepairRouteState.Verified);
        _falcon.Setup(f => f.DeletePolicyAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ThrowsAsync(new ExternalServiceException("Falcon is down"));
        await Pass();
        route = await Only();
        Assert.Equal(FalconRepairRouteState.Verified, route.State);
        Assert.Contains("Falcon is down", route.LastError);
        Assert.True(route.IsOpen);
        _falcon.Setup(f => f.DeletePolicyAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        await Pass();
        Assert.Equal(FalconRepairRouteState.CleanedUp, (await Only()).State);
    }

    [Fact]
    public async Task AMissingScopeFailsTheRouteAtTheStartAndSaysWhichInWords()
    {
        _falcon.Setup(f => f.CreateStaticHostGroupAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ThrowsAsync(new FalconScopeMissingException("Host groups: Write"));
        await Click();
        await Pass();
        var route = await Only();
        Assert.Equal(FalconRepairRouteState.Failed, route.State);
        Assert.Contains("Host groups: Write", route.LastError);
        var scopes = await new FalconRepairRouteQueryHandlers(new HostRepository(_db), new PatchFailureRepository(_db), Routes)
            .Handle(new GetFalconRepairScopesQuery(), CancellationToken.None);
        Assert.Contains("Host groups: Write", scopes.LastScopeProblem);
        Assert.Equal(["Host groups: Write", "Sensor update policies: Write"], scopes.Required);
    }

    // ---- the reinstall bypasses the kill switch, and only that ------------------------------------------------

    [Fact]
    public void TheRouteJobIgnoresTheKillSwitchAndThePinButNotAServerOrMaintenance()
    {
        var policy = SecurityAgentInstallPolicy.Create("crowdstrike_falcon", false, null, null, null, null, null, null);
        var now = DateTimeOffset.UtcNow;
        Assert.Equal("installs_off", SecurityAgentInstallPlanner.WhyNot(_host, policy, now));
        Assert.Null(SecurityAgentInstallPlanner.WhyNot(_host, policy, now, repairRouteJob: true));

        var server = new Host("srv-1", "SERIAL-S", "Windows Server 2022");
        Assert.Equal("server", SecurityAgentInstallPlanner.WhyNot(server, policy, now, repairRouteJob: true));
        var job = SecurityAgentInstallJob.ForRepairRoute(_host.Id, "crowdstrike_falcon", "Windows", "7.18.17106.0", Guid.NewGuid(), now);
        Assert.Contains("although installs are off", job.BypassReason);
        Assert.Null(SecurityAgentInstallJob.Create(_host.Id, "crowdstrike_falcon", "Windows", "7.18.17106.0", now).BypassReason);
    }

    [Fact]
    public async Task AHostWithAnOpenRouteGetsNoJobFromThePlanner()
    {
        await Click();
        var installs = new SecurityAgentInstallRepository(_db);
        await installs.AddPolicyAsync(SecurityAgentInstallPolicy.Create("crowdstrike_falcon", true, null, "7.18.17106", null, null, null, null), CancellationToken.None);
        var expectations = new Mock<ISecurityAgentExpectations>();
        expectations.Setup(e => e.ExpectedFor(It.IsAny<string>())).Returns(["crowdstrike_falcon"]);
        var row = HostSecurityAgent.Create(_host.Id, "crowdstrike_falcon", _clock.Now);
        row.Report(SecurityAgentStatus.Missing, null, null, null, null, _clock.Now, null, _clock.Now);
        await _db.SaveChangesAsync();

        await new SecurityAgentInstallPlanner(installs, expectations.Object, Routes).PlanAsync(_host, [row], _clock.Now, CancellationToken.None);
        await _db.SaveChangesAsync();
        Assert.Empty(_db.SecurityAgentInstallJobs);

        await new SecurityAgentInstallPlanner(installs, expectations.Object).PlanAsync(_host, [row], _clock.Now, CancellationToken.None);
        await _db.SaveChangesAsync();
        Assert.Single(_db.SecurityAgentInstallJobs);
    }

    // ---- the fourth review's lows ----------------------------------------------------------------------------

    [Fact]
    public async Task AnOkCheckTheServerReceivedBeforeTheClaimPlusTheGraceNeverClosesAFailedRouteWhateverTheClockOnThePcSaid()
    {
        var route = await FailedAfterALostClaimedRequest();
        var claimed = route.UninstallClaimedUtc!.Value;
        var row = await _db.HostSecurityAgents.SingleAsync();

        // A PC whose clock is fast dates an old Ok check 40 minutes after the claim; the server received it before the claim plus the grace.
        row.Report(SecurityAgentStatus.Ok, null, "7.18.17106.0", Device, true, claimed.AddMinutes(40), null, claimed.AddMinutes(5));
        await _db.SaveChangesAsync();
        await Pass();
        Assert.True((await Only()).IsOpen, "the server's receipt time says it is not newer");

        // Genuinely after both: closes.
        row.Report(SecurityAgentStatus.Ok, null, "7.18.17106.0", Device, true, claimed.AddMinutes(40), null, claimed.AddMinutes(45));
        await _db.SaveChangesAsync();
        await Pass();
        Assert.False((await Only()).IsOpen);
    }

    [Fact]
    public async Task ARequestThatIsClaimedBetweenTheReadAndTheWithdrawalIsTreatedAsClaimedAndTheRouteStaysOpen()
    {
        var route = await RouteIn(FalconRepairRouteState.ProtectionOff);
        var collection = LogCollection.Request(_host.Id, "admin@example.com", 7, LogCollectionDetail.WarningsAndErrors, _clock.Now, actions: [LogCollection.FalconUninstallAction]);
        route.RecordUninstallCollection(collection.Id);
        route.Fail("Cancelled by test.", _clock.Now);
        await _db.SaveChangesAsync();

        // The read sees it unclaimed; by the time of the delete a PC has claimed it.
        var claimedAt = _clock.Now.AddSeconds(-1);
        var collections = new Mock<ILogCollectionRepository>();
        collections.Setup(c => c.GetByIdAsync(collection.Id, It.IsAny<CancellationToken>())).ReturnsAsync(collection);
        collections.Setup(c => c.WithdrawIfUnclaimedAsync(collection, It.IsAny<CancellationToken>())).Returns(() =>
        {
            collection.MarkClaimed(claimedAt);
            return Task.FromResult(false);
        });
        var handler = new AdvanceFalconRepairRoutesCommandHandler(
            Routes, _falcon.Object, new HostRepository(_db), collections.Object, new SecurityAgentInstallRepository(_db),
            new HostEventRecorder(new HostEventRepository(_db)), _investigation.Object, _chat.Object, _db, _clock, new SecurityAgentRepository(_db));
        await handler.Handle(new AdvanceFalconRepairRoutesCommand(), CancellationToken.None);

        route = await Only();
        Assert.Equal(claimedAt, route.UninstallClaimedUtc);
        Assert.False(route.CleanupDone, "a PC is running the uninstall: the policy stays until it ends");
        Assert.True(route.IsOpen);
        _falcon.Verify(f => f.DeletePolicyAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AnIdIsSavedByTheConditionalSaveAndOnlyFillsAnEmptyColumn()
    {
        await Click();
        var route = await Only();
        var routes = Routes;
        Assert.True(await routes.SaveGroupIdAsync(route, "group-9", CancellationToken.None));
        Assert.False(await routes.SaveGroupIdAsync(route, "group-10", CancellationToken.None));
        Assert.True(await routes.SavePolicyIdAsync(route, "policy-9", CancellationToken.None));
        Assert.Equal(("group-9", "policy-9"), (route.GroupId, route.PolicyId));
    }

    // ---- the third review: a claimed request is never forgotten ------------------------------------------------

    /// <summary>The first request was claimed and its answer was lost (it timed out collecting), the route asked again, and then it failed with
    /// the second request still unclaimed: the second is withdrawn, but Falcon may already be gone from the first.</summary>
    private async Task<FalconRepairRoute> FailedAfterALostClaimedRequest()
    {
        var route = await ProtectionOffWithRequest();
        var first = await _db.LogCollections.SingleAsync();
        first.MarkClaimed(_clock.Now);
        await _db.SaveChangesAsync();
        var claimed = first.ClaimedUtc!.Value;
        _clock.Now = _clock.Now.AddHours(3); // past the collecting time: the first reads Failed
        await Pass(); // the first reads Failed and is forgotten
        await Pass(); // and asked again
        route = await Only();
        Assert.Equal(claimed, route.UninstallClaimedUtc);
        Assert.Equal(2, _db.LogCollections.Count());
        route.Fail("Cancelled by test.", _clock.Now);
        await _db.SaveChangesAsync();
        await Pass(); // withdraws the second, cleans up
        route = await Only();
        Assert.True(route.CleanupDone);
        return route;
    }

    [Fact]
    public async Task AFailedRouteWithAClaimedRequestAndNoAnswerStaysOpenAndNeverClosesOnAGuess()
    {
        _investigation.Setup(i => i.GetSettingsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(DeviceInvestigationSettings.Create(true, null, null, cveAlertWebhookUrl: "https://hooks.example.test/x"));
        var route = await FailedAfterALostClaimedRequest();
        Assert.True(route.IsOpen);
        Assert.False(route.ReinstallDone);
        Assert.Null(route.UninstalledUtc);

        // A report from before the claim says nothing, and neither does an Ok inside the uninstaller's own time.
        var row = await _db.HostSecurityAgents.SingleAsync();
        row.Report(SecurityAgentStatus.Ok, null, "7.18.17106.0", Device, true, route.UninstallClaimedUtc!.Value.AddMinutes(-30), null, _clock.Now);
        await _db.SaveChangesAsync();
        await Pass();
        Assert.True((await Only()).IsOpen);
        row.Report(SecurityAgentStatus.Ok, null, "7.18.17106.0", Device, true, route.UninstallClaimedUtc!.Value.AddMinutes(5), null, _clock.Now);
        await _db.SaveChangesAsync();
        await Pass();
        Assert.True((await Only()).IsOpen);

        // Nothing newer for a day: the people are told once, and the route stays open.
        row.Report(SecurityAgentStatus.Stopped, null, null, null, null, route.UninstallClaimedUtc!.Value.AddHours(1), null, _clock.Now);
        await _db.SaveChangesAsync();
        _clock.Now = route.UninstallClaimedUtc!.Value.AddHours(25);
        await Pass();
        await Pass();
        _chat.Verify(c => c.PostAsync(It.IsAny<string>(), It.Is<string>(t => t.Contains("has not said whether CrowdStrike was removed")), It.IsAny<CancellationToken>()), Times.Once);
        Assert.True((await Only()).IsOpen);
    }

    [Fact]
    public async Task AReportNewerThanTheClaimSettlesAFailedRoute_MissingIsReinstalledAndOkCloses()
    {
        var route = await FailedAfterALostClaimedRequest();
        var row = await _db.HostSecurityAgents.SingleAsync();
        row.Report(SecurityAgentStatus.Missing, null, null, null, null, route.UninstallClaimedUtc!.Value.AddMinutes(10), null, _clock.Now);
        await _db.SaveChangesAsync();
        await Pass();
        route = await Only();
        Assert.NotNull(route.UninstalledUtc);
        Assert.NotNull(route.ReinstallJobId);
        Assert.True(route.IsOpen, "open until it is back");
    }

    [Fact]
    public async Task AnOkReportWellAfterTheClaimClosesAFailedRouteWhoseUninstallNeverHappened()
    {
        var route = await FailedAfterALostClaimedRequest();
        var row = await _db.HostSecurityAgents.SingleAsync();
        row.Report(SecurityAgentStatus.Ok, null, "7.18.17106.0", Device, true, route.UninstallClaimedUtc!.Value.AddMinutes(30), null, _clock.Now);
        await _db.SaveChangesAsync();
        await Pass();
        route = await Only();
        Assert.False(route.IsOpen);
        Assert.Null(route.UninstalledUtc);
        Assert.Empty(_db.SecurityAgentInstallJobs);
    }

    // ---- the re-review's findings -----------------------------------------------------------------------------

    private async Task<Host> AddBlockedHost(string name, string serial, string device)
    {
        var other = new Host(name, serial, "Windows 11 Pro");
        _db.Hosts.Add(other);
        var row = HostSecurityAgent.Create(other.Id, "crowdstrike_falcon", _clock.Now);
        row.Report(SecurityAgentStatus.Ok, null, "7.18.17106.0", device, true, _clock.Now, null, _clock.Now);
        _db.HostSecurityAgents.Add(row);
        _db.PatchFailures.Add(PatchFailure.Open(other.Id, "Windows", "Windows", null, null, Failure, _clock.Now));
        await _db.SaveChangesAsync();
        return other;
    }

    [Fact]
    public async Task AFailureAfterThePrecedenceChangeKeepsTheStoredFalconIdsSoTheyCanStillBeDeleted()
    {
        // The change lands in Falcon, then the read-back dies with something nobody planned for (a pod shutdown, a database error).
        _falcon.Setup(f => f.SetPolicyFirstInPrecedenceAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("boom"));
        await Click();
        var result = await Pass();
        Assert.Contains(result.Notes, n => n.Contains("failed unexpectedly"));

        var route = await Only();
        Assert.Equal(("group-1", "policy-2"), (route.GroupId, route.PolicyId));
        Assert.Equal(FalconRepairRouteState.Requested, route.State);

        // And the next pass can clean them up when the route is stopped, which is what the ids are for.
        route.Fail("test", _clock.Now);
        await _db.SaveChangesAsync();
        await Pass();
        _falcon.Verify(f => f.DeletePolicyAsync("policy-2", It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        _falcon.Verify(f => f.DeleteHostGroupAsync("group-1", It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task OneRoutesUnexpectedFailureNeverStopsOrUndoesAnotherRoute()
    {
        var other = await AddBlockedHost("pc-2", "SERIAL-2", "device2");
        await Click();
        await Click(other.Id);
        var first = await Only2(_host.Id);
        // The first route's group cannot be made at all, in a way no handler expects; the second route's can.
        _falcon.Setup(f => f.CreateStaticHostGroupAsync($"Kintsugi repair {first.Id:D} temporary", It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("boom"));

        var result = await Pass();
        Assert.Contains(result.Notes, n => n.Contains("failed unexpectedly"));
        Assert.Equal(FalconRepairRouteState.Requested, (await Only2(_host.Id)).State);
        var second = await Only2(other.Id);
        Assert.Equal(FalconRepairRouteState.Unprotected, second.State);
        Assert.NotNull(second.GroupId);
    }

    private Task<FalconRepairRoute> Only2(Guid hostId) => _db.FalconRepairRoutes.SingleAsync(r => r.HostId == hostId);

    [Fact]
    public async Task AFalconTimeoutIsAnOrdinaryFalconFailureTheRouteRetries()
    {
        var stub = new Stub(r => r.RequestUri!.AbsolutePath == "/oauth2/token" ? Json("{\"access_token\":\"t\"}") : throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout"));
        var ex = await Assert.ThrowsAsync<ExternalServiceException>(() => ClientOver(stub).CreateStaticHostGroupAsync("n", CancellationToken.None));
        Assert.Contains("did not answer in time", ex.Message);
        // A caller's own cancellation is still a cancellation.
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ClientOver(stub).CreateStaticHostGroupAsync("n", cancelled.Token));
    }

    [Fact]
    public async Task ANotInstalledAnswerAfterTheRequestWentOutMeansTheFirstRunRemovedFalconSoItIsRecordedAndPutBack()
    {
        _investigation.Setup(i => i.GetSettingsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(DeviceInvestigationSettings.Create(true, null, null, cveAlertWebhookUrl: "https://hooks.example.test/x"));
        var route = await ProtectionOffWithRequest();
        await CompleteUninstall(route, "skipped", "CrowdStrike Falcon is not installed on this PC.");
        await Pass();
        route = await Only();
        Assert.Equal(FalconRepairRouteState.Repairing, route.State);
        Assert.NotNull(route.UninstalledUtc);
        _chat.Verify(c => c.PostAsync(It.IsAny<string>(), It.Is<string>(t => t.Contains("uninstalled")), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ANotInstalledAnswerAfterTheRouteHasFailedIsRecordedQueuedAndAlertedToo()
    {
        _investigation.Setup(i => i.GetSettingsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(DeviceInvestigationSettings.Create(true, null, null, cveAlertWebhookUrl: "https://hooks.example.test/x"));
        var route = await ProtectionOffWithRequest();
        var collection = await _db.LogCollections.SingleAsync();
        collection.MarkClaimed(_clock.Now);
        collection.Complete(_clock.Now, [1], 0, null, "{\"actions\":[{\"action\":\"falcon-uninstall\",\"outcome\":\"skipped\",\"detail\":\"CrowdStrike Falcon is not installed on this PC.\"}]}");
        route.Fail("Cancelled by test.", _clock.Now);
        await _db.SaveChangesAsync();
        await Pass();
        route = await Only();
        Assert.NotNull(route.UninstalledUtc);
        Assert.NotNull(route.ReinstallJobId);
        Assert.True(route.IsOpen, "open until it is back");
        _chat.Verify(c => c.PostAsync(It.IsAny<string>(), It.Is<string>(t => t.Contains("putting it back")), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ARequestThatFailedWithNoAnswerButWhosePcNowReportsNoCrowdStrikeIsTreatedAsRemoved()
    {
        var route = await ProtectionOffWithRequest();
        // The collection timed out collecting (the upload was lost) and the PC's own report says Falcon is gone.
        var collection = await _db.LogCollections.SingleAsync();
        collection.MarkClaimed(_clock.Now);
        route.Fail("Cancelled by test.", _clock.Now);
        await _db.SaveChangesAsync();
        _clock.Now = _clock.Now.AddHours(3);
        var row = await _db.HostSecurityAgents.SingleAsync();
        row.Report(SecurityAgentStatus.Missing, null, null, null, null, _clock.Now, null, _clock.Now);
        await _db.SaveChangesAsync();
        await Pass();
        route = await Only();
        Assert.NotNull(route.UninstalledUtc);
        Assert.NotNull(route.ReinstallJobId);
    }

    [Fact]
    public void OnlyTheAgentsNotInstalledWordsCountAsNotInstalled()
    {
        Assert.True(FalconUninstallAnswers.IsNotInstalled(new HardwareAction("falcon-uninstall", "skipped", "CrowdStrike Falcon is not installed on this PC.")));
        Assert.False(FalconUninstallAnswers.IsNotInstalled(new HardwareAction("falcon-uninstall", "skipped", "Windows setup is running, so Falcon is not removed under it.")));
        Assert.False(FalconUninstallAnswers.IsNotInstalled(new HardwareAction("falcon-uninstall", "failed", "CrowdStrike Falcon is not installed on this PC.")));
        Assert.True(FalconUninstallAnswers.RemovedFalcon(new HardwareAction("falcon-uninstall", "done", "x")));
        Assert.False(FalconUninstallAnswers.RemovedFalcon(null));
    }

    private Task<FalconRepairRouteDto> Close(string actor = "sara@example.com") =>
        new CloseFalconRepairRouteCommandHandler(Routes, new HostEventRecorder(new HostEventRepository(_db)), _db, _clock)
            .Handle(new CloseFalconRepairRouteCommand(_host.Id, actor), CancellationToken.None);

    [Fact]
    public async Task AFailedRouteThatCanNeverFinishIsClosedByAnAdministratorOnceItsCleanUpIsDone()
    {
        await Assert.ThrowsAsync<NotFoundException>(() => Close());
        var route = await RouteIn(FalconRepairRouteState.Repairing);
        await Assert.ThrowsAsync<ConflictException>(() => Close()); // still running: cancel it, not close it

        route.Fail("test", _clock.Now);
        await _db.SaveChangesAsync();
        await Assert.ThrowsAsync<ConflictException>(() => Close()); // failed, but not cleaned up yet
        await Pass();
        route = await Only();
        Assert.True(route.CleanupDone);
        Assert.True(route.IsOpen);
        Assert.True(route.CanBeClosedByAdmin);

        var dto = await Close("sara@example.com");
        Assert.False(dto.Open);
        route = await Only();
        Assert.Equal("sara@example.com", route.ClosedBy);
        Assert.NotNull(route.ClosedAtUtc);
        Assert.False(route.IsOpen);
        Assert.Contains(_db.HostEvents, e => e.Kind == HostEventKind.FalconRepairRoute && e.Actor == "sara@example.com" && e.Detail!.Contains("may still be without CrowdStrike"));
        // It no longer holds the host: a new route may start, and the host may be removed.
        await new HostRepository(_db).DeleteAsync(_host, CancellationToken.None);
    }

    // ---- the review's findings --------------------------------------------------------------------------------

    private async Task<FalconRepairRoute> ProtectionOffWithRequest()
    {
        await Click();
        await Pass();
        _falcon.Setup(f => f.GetDevicePolicyAsync(Device, It.IsAny<CancellationToken>())).ReturnsAsync(new FalconDevicePolicy("policy-2", true, "DISABLED"));
        await Pass();
        await Pass(); // asks the agent
        var route = await Only();
        Assert.NotNull(route.UninstallCollectionId);
        return route;
    }

    [Fact]
    public async Task TheUninstallRequestNeverOutlivesTheRoutesOwnDeadline()
    {
        var route = await ProtectionOffWithRequest();
        var collection = await _db.LogCollections.SingleAsync();
        Assert.True(collection.ExpiresUtc <= route.ProtectionOffUtc!.Value + FalconRepairRoute.UninstallWithin);
        // A deferred answer asks again, but only inside what is left of the 24 hours.
        _clock.Now = route.ProtectionOffUtc!.Value.AddHours(20);
        route.ForgetUninstallCollection();
        await _db.SaveChangesAsync();
        _db.LogCollections.Remove(collection);
        await _db.SaveChangesAsync();
        await Pass();
        var again = await _db.LogCollections.SingleAsync();
        Assert.Equal(route.ProtectionOffUtc.Value + FalconRepairRoute.UninstallWithin, again.ExpiresUtc);
    }

    [Fact]
    public async Task ARouteThatFailsWithAnUnclaimedUninstallRequestWithdrawsIt()
    {
        var route = await ProtectionOffWithRequest();
        route.Fail("Cancelled by test.", _clock.Now);
        await _db.SaveChangesAsync();
        await Pass();
        Assert.Empty(_db.LogCollections);
        route = await Only();
        Assert.True(route.CleanupDone);
        Assert.False(route.IsOpen, "nothing was removed, so nothing is owed");
        Assert.Empty(_db.SecurityAgentInstallJobs);
    }

    [Fact]
    public async Task ARouteThatFailsWhileThePcIsRunningTheUninstallWaitsForItBeforeItDeletesAnything()
    {
        var route = await ProtectionOffWithRequest();
        var collection = await _db.LogCollections.SingleAsync();
        collection.MarkClaimed(_clock.Now);
        route.Fail("Cancelled by test.", _clock.Now);
        await _db.SaveChangesAsync();

        await Pass();
        route = await Only();
        Assert.False(route.CleanupDone, "the policy that switches protection off stays while the uninstall runs");
        Assert.True(route.IsOpen);
        _falcon.Verify(f => f.DeletePolicyAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);

        // It finished, with Falcon removed: recorded, the reinstall queued, then cleaned up.
        collection.Complete(_clock.Now, [1], 0, null, "{\"actions\":[{\"action\":\"falcon-uninstall\",\"outcome\":\"done\"}]}");
        await _db.SaveChangesAsync();
        await Pass();
        route = await Only();
        Assert.NotNull(route.UninstalledUtc);
        Assert.NotNull(route.ReinstallJobId);
        Assert.True(route.CleanupDone);
        Assert.True(route.IsOpen, "open until Falcon is back");
    }

    [Fact]
    public async Task AFailedRouteStaysOpenUntilTheReinstallIsVerifiedAndAlertsWhenItFailsOnce()
    {
        _investigation.Setup(i => i.GetSettingsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(DeviceInvestigationSettings.Create(true, null, null, cveAlertWebhookUrl: "https://hooks.example.test/x"));
        var route = await RouteIn(FalconRepairRouteState.Repairing);
        route.Fail("test", _clock.Now);
        await _db.SaveChangesAsync();
        await Pass();
        route = await Only();
        var job = await _db.SecurityAgentInstallJobs.SingleAsync();
        Assert.True(route.CleanupDone);
        Assert.True(route.IsOpen);

        job.Start(_clock.Now);
        job.PrechecksFailed("unsupported_os", null);
        await _db.SaveChangesAsync();
        await Pass();
        await Pass();
        Assert.True((await Only()).IsOpen, "a failed job does not close the route");
        _chat.Verify(c => c.PostAsync(It.IsAny<string>(), It.Is<string>(t => t.Contains("has no CrowdStrike") && t.Contains("unsupported_os")), It.IsAny<CancellationToken>()), Times.Once);

        _clock.Now = _clock.Now.AddHours(25);
        await Pass();
        _chat.Verify(c => c.PostAsync(It.IsAny<string>(), It.Is<string>(t => t.Contains("has no CrowdStrike")), It.IsAny<CancellationToken>()), Times.Exactly(2));

        // Somebody puts it back by hand: Falcon reports ok after the uninstall, and the route closes.
        var row = await _db.HostSecurityAgents.SingleAsync();
        row.Report(SecurityAgentStatus.Ok, null, "7.18.17106.0", "newdevice", true, _clock.Now.AddMinutes(1), null, _clock.Now.AddMinutes(1));
        await _db.SaveChangesAsync();
        await Pass();
        Assert.False((await Only()).IsOpen);
    }

    [Fact]
    public async Task AFailedRouteWhoseReinstallIsVerifiedCloses()
    {
        var route = await RouteIn(FalconRepairRouteState.Reinstalling);
        route.Fail("test", _clock.Now);
        await _db.SaveChangesAsync();
        await Pass();
        var job = await _db.SecurityAgentInstallJobs.SingleAsync();
        job.Start(_clock.Now);
        job.Installed(false, _clock.Now);
        job.Verify(_clock.Now);
        await _db.SaveChangesAsync();
        await Pass();
        Assert.False((await Only()).IsOpen);
    }

    [Fact]
    public async Task ARouteStuckInRequestedFailsAndCleansUpAfterThirtyMinutes()
    {
        _falcon.Setup(f => f.AssignGroupToPolicyAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ThrowsAsync(new ExternalServiceException("Falcon is refusing"));
        await Click();
        await Pass();
        var route = await Only();
        Assert.Equal(FalconRepairRouteState.Requested, route.State);
        Assert.Contains("refusing", route.LastError);
        _clock.Now = _clock.Now.AddMinutes(31);
        await Pass();
        Assert.Equal(FalconRepairRouteState.Failed, (await Only()).State);
        await Pass();
        route = await Only();
        Assert.True(route.CleanupDone);
        Assert.False(route.IsOpen);
        _falcon.Verify(f => f.DeletePolicyAsync("policy-2", It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        _falcon.Verify(f => f.DeleteHostGroupAsync("group-1", It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task APrecedenceProblemFailsTheRouteAtOnceInsteadOfRetryingEveryTwoMinutes()
    {
        _falcon.Setup(f => f.SetPolicyFirstInPrecedenceAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ThrowsAsync(new FalconPrecedenceException("order is not what the route set"));
        await Click();
        await Pass();
        var route = await Only();
        Assert.Equal(FalconRepairRouteState.Failed, route.State);
        Assert.Contains("order is not", route.LastError);
        await Pass();
        Assert.True((await Only()).CleanupDone);
    }

    private Task<FalconRepairRouteDto> Cancel(string actor = "sara@example.com") =>
        new CancelFalconRepairRouteCommandHandler(Routes, new HostEventRecorder(new HostEventRepository(_db)), _db, _clock)
            .Handle(new CancelFalconRepairRouteCommand(_host.Id, actor), CancellationToken.None);

    [Fact]
    public async Task AnAdministratorCanCancelARouteAndTheOrdinaryCleanUpFollows()
    {
        await Assert.ThrowsAsync<NotFoundException>(() => Cancel());
        await Click();
        await Pass();
        var dto = await Cancel();
        Assert.Equal("Failed", dto.State);
        var route = await Only();
        Assert.Contains("Cancelled by sara@example.com", route.LastError);
        Assert.Contains(_db.HostEvents, e => e.Kind == HostEventKind.FalconRepairRoute && e.Actor == "sara@example.com");
        await Assert.ThrowsAsync<ConflictException>(() => Cancel());
        await Pass();
        route = await Only();
        Assert.True(route.CleanupDone);
        Assert.False(route.IsOpen);
        _falcon.Verify(f => f.DeletePolicyAsync("policy-2", It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task CancellingAfterTheUninstallPutsCrowdStrikeBack()
    {
        await RouteIn(FalconRepairRouteState.Repairing);
        await Cancel();
        await Pass();
        Assert.Single(_db.SecurityAgentInstallJobs);
        Assert.True((await Only()).IsOpen);
    }

    [Fact]
    public async Task AHostWithAnOpenRouteIsNotRemovedAndOneWithAFinishedRouteIsRemovedWithIt()
    {
        var route = await RouteIn(FalconRepairRouteState.Repairing);
        var hosts = new HostRepository(_db);
        await Assert.ThrowsAsync<ConflictException>(() => hosts.DeleteAsync(_host, CancellationToken.None));
        var removal = new Kintsugi.Application.Hosts.Commands.RequestHostRemoval.RequestHostRemovalCommandHandler(hosts, new BitLockerKeyRepository(_db), _db, Routes);
        await Assert.ThrowsAsync<ConflictException>(() => removal.Handle(new Kintsugi.Application.Hosts.Commands.RequestHostRemoval.RequestHostRemovalCommand(_host.Id), CancellationToken.None));

        route.Fail("test", _clock.Now);
        route.MarkCleanupDone();
        route.MarkReinstallDone();
        await _db.SaveChangesAsync();
        await hosts.DeleteAsync(_host, CancellationToken.None);
        await _db.SaveChangesAsync();
        Assert.Empty(_db.FalconRepairRoutes);
    }

    [Fact]
    public void TheAgentsRepairReportIsReadByTheNameItIsSentUnder()
    {
        // The same text the agent's test pins (the_repair_install_goes_under_the_name_the_server_reads).
        var report = RepairInstallReport.Read("{\"repairInstall\":{\"stage\":\"idle\",\"outcome\":\"gaveUp\",\"outcomeUtc\":\"2026-12-23T01:02:03Z\"}}")!;
        Assert.Equal(("idle", RepairInstallOutcome.GaveUp), (report.Stage, report.Outcome));
        Assert.True(report.EndedAfter(DateTimeOffset.Parse("2026-12-23T01:00:00Z")));
        Assert.False(report.EndedAfter(DateTimeOffset.Parse("2026-12-23T01:02:03Z")));
        var waiting = RepairInstallReport.Read("{\"repairInstall\":{\"stage\":\"staged\"}}")!;
        Assert.Null(waiting.Outcome);
        Assert.False(waiting.EndedAfter(DateTimeOffset.MinValue));
        Assert.Null(RepairInstallReport.Read("{\"repairInstall\":{\"outcome\":\"somethingNew\",\"outcomeUtc\":\"2026-12-23T01:02:03Z\"}}")!.Outcome);
        Assert.Null(RepairInstallReport.Read("not json"));
        Assert.Null(RepairInstallReport.Read("{}"));
    }

    // ---- Autonomy ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task AnOpenRouteIsAnAutonomyCauseOfItsOwnThatPatchNowCannotReachAndAClosedOneIsNot()
    {
        var route = await RouteIn(FalconRepairRouteState.Repairing);
        var causes = AutonomyCauseAnalyzer.Analyze([_host], [], new Dictionary<Guid, int>(), _clock.Now, openFalconRoutes: [route]);
        var cause = Assert.Single(causes, c => c.Key == AutonomyCauseAnalyzer.FalconRepair);
        var device = Assert.Single(cause.Devices);
        Assert.Equal((_host.Id, false), (device.HostId, device.PatchNowEligible));
        Assert.Contains("Repairing", device.Detail);

        Assert.DoesNotContain(AutonomyCauseAnalyzer.Analyze([_host], [], new Dictionary<Guid, int>(), _clock.Now, openFalconRoutes: []), c => c.Key == AutonomyCauseAnalyzer.FalconRepair);
        Assert.DoesNotContain(AutonomyCauseAnalyzer.Analyze([_host], [], new Dictionary<Guid, int>(), _clock.Now), c => c.Key == AutonomyCauseAnalyzer.FalconRepair);
    }

    // ---- the guard: only what the route made ------------------------------------------------------------------

    private sealed class Stub(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<string> Calls { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls.Add($"{request.Method} {request.RequestUri!.PathAndQuery}");
            return Task.FromResult(answer(request));
        }
    }

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static FalconRepairRouteClient ClientOver(Stub stub)
    {
        var settings = new Mock<IFalconSettingsRepository>();
        settings.Setup(s => s.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(FalconSettings.Create(true, "client", "secret", "https://api.crowdstrike.com", null));
        return new FalconRepairRouteClient(new HttpClient(stub), settings.Object);
    }

    private static HttpResponseMessage Route(HttpRequestMessage request, string existingName) =>
        request.RequestUri!.AbsolutePath == "/oauth2/token" ? Json("{\"access_token\":\"t\"}")
        : request.Method == HttpMethod.Get ? Json($"{{\"resources\":[{{\"id\":\"x\",\"name\":\"{existingName}\"}}]}}")
        : Json("{\"resources\":[]}");

    [Fact]
    public async Task APolicyNotCalledWhatTheRouteNamedItIsNeverDisabledOrDeleted()
    {
        var stub = new Stub(r => Route(r, "Our production policy"));
        var ex = await Assert.ThrowsAsync<ExternalServiceException>(() => ClientOver(stub).DeletePolicyAsync("abc", "Kintsugi repair 1 temporary", CancellationToken.None));
        Assert.Contains("left alone", ex.Message);
        Assert.DoesNotContain(stub.Calls, c => c.StartsWith("DELETE") || c.StartsWith("POST /policy"));
    }

    [Fact]
    public async Task AGroupNotCalledWhatTheRouteNamedItIsNeverDeleted()
    {
        var stub = new Stub(r => Route(r, "Finance PCs"));
        await Assert.ThrowsAsync<ExternalServiceException>(() => ClientOver(stub).DeleteHostGroupAsync("abc", "Kintsugi repair 1 temporary", CancellationToken.None));
        Assert.DoesNotContain(stub.Calls, c => c.StartsWith("DELETE"));
    }

    [Fact]
    public async Task OurOwnPolicyAndGroupAreDisabledAndDeleted()
    {
        var name = "Kintsugi repair 1 temporary";
        var stub = new Stub(r => Route(r, name));
        var client = ClientOver(stub);
        await client.DeletePolicyAsync("pol", name, CancellationToken.None);
        await client.DeleteHostGroupAsync("grp", name, CancellationToken.None);
        Assert.Contains(stub.Calls, c => c.StartsWith("POST /policy/entities/sensor-update-actions/v1?action_name=disable"));
        Assert.Contains(stub.Calls, c => c == "DELETE /policy/entities/sensor-update/v1?ids=pol");
        Assert.Contains(stub.Calls, c => c == "DELETE /devices/entities/host-groups/v1?ids=grp");
    }

    [Fact]
    public async Task AnObjectAlreadyGoneIsNotAnError()
    {
        var stub = new Stub(r => r.RequestUri!.AbsolutePath == "/oauth2/token" ? Json("{\"access_token\":\"t\"}") : Json("{}", HttpStatusCode.NotFound));
        var client = ClientOver(stub);
        await client.DeletePolicyAsync("pol", "n", CancellationToken.None);
        await client.DeleteHostGroupAsync("grp", "n", CancellationToken.None);
    }

    [Fact]
    public async Task A403NamesTheMissingScopeInWords()
    {
        var stub = new Stub(r => r.RequestUri!.AbsolutePath == "/oauth2/token" ? Json("{\"access_token\":\"t\"}") : Json("{}", HttpStatusCode.Forbidden));
        var ex = await Assert.ThrowsAsync<FalconScopeMissingException>(() => ClientOver(stub).CreateStaticHostGroupAsync("n", CancellationToken.None));
        Assert.Equal("Host groups: Write", ex.Scope);
        Assert.Contains("Grant it in the Falcon console", ex.Message);
        var policy = await Assert.ThrowsAsync<FalconScopeMissingException>(() => ClientOver(stub).CreateUninstallProtectionOffPolicyAsync("n", "7.18.17106.0", CancellationToken.None));
        Assert.Equal("Sensor update policies: Write", policy.Scope);
    }

    private static string Combined(params (string Id, long Precedence, bool Default)[] policies) =>
        "{\"resources\":[" + string.Join(",", policies.Select(p => $"{{\"id\":\"{p.Id}\",\"precedence\":{p.Precedence},\"platform_default\":{(p.Default ? "true" : "false")}}}")) + "]}";

    [Fact]
    public async Task ThePolicyIsCreatedWithUninstallProtectionDisabledAtTheSensorBuildNotItsVersionAndPrecedenceKeepsOthersInOrder()
    {
        string? created = null, precedence = null;
        var patched = false;
        var stub = new Stub(r =>
        {
            if (r.RequestUri!.AbsolutePath == "/oauth2/token") { return Json("{\"access_token\":\"t\"}"); }
            if (r.Method == HttpMethod.Post && r.RequestUri.AbsolutePath == "/policy/entities/sensor-update/v2") { created = r.Content!.ReadAsStringAsync().Result; return Json("{\"resources\":[{\"id\":\"new\"}]}"); }
            if (r.Method == HttpMethod.Get)
            {
                // The platform default is in Falcon's list and must be left out of the change; our policy is last until the PATCH.
                return Json(patched
                    ? Combined(("new", 1, false), ("b", 2, false), ("a", 3, false), ("def", 4, true))
                    : Combined(("b", 1, false), ("a", 2, false), ("new", 3, false), ("def", 4, true)));
            }

            if (r.Method == HttpMethod.Patch) { precedence = r.Content!.ReadAsStringAsync().Result; patched = true; }
            return Json("{\"resources\":[]}");
        });
        var client = ClientOver(stub);
        Assert.Equal("new", await client.CreateUninstallProtectionOffPolicyAsync("n", "7.18.17106.0", CancellationToken.None));
        Assert.Contains("\"uninstall_protection\":\"DISABLED\"", created);
        Assert.Contains("\"build\":\"17106\"", created);
        Assert.DoesNotContain("sensor_version", created);
        await client.SetPolicyFirstInPrecedenceAsync("new", CancellationToken.None);
        Assert.Contains("\"ids\":[\"new\",\"b\",\"a\"]", precedence);
        Assert.DoesNotContain("def", precedence);
    }

    [Fact]
    public async Task AListFalconDidNotSortByPrecedenceChangesNothing()
    {
        var stub = new Stub(r => r.RequestUri!.AbsolutePath == "/oauth2/token" ? Json("{\"access_token\":\"t\"}")
            : r.Method == HttpMethod.Get ? Json(Combined(("b", 5, false), ("a", 2, false))) : Json("{\"resources\":[]}"));
        await Assert.ThrowsAsync<FalconPrecedenceException>(() => ClientOver(stub).SetPolicyFirstInPrecedenceAsync("new", CancellationToken.None));
        Assert.DoesNotContain(stub.Calls, c => c.StartsWith("PATCH"));

        var noRank = new Stub(r => r.RequestUri!.AbsolutePath == "/oauth2/token" ? Json("{\"access_token\":\"t\"}")
            : r.Method == HttpMethod.Get ? Json("{\"resources\":[{\"id\":\"a\"}]}") : Json("{\"resources\":[]}"));
        await Assert.ThrowsAsync<FalconPrecedenceException>(() => ClientOver(noRank).SetPolicyFirstInPrecedenceAsync("new", CancellationToken.None));
        Assert.DoesNotContain(noRank.Calls, c => c.StartsWith("PATCH"));
    }

    [Fact]
    public async Task AnOrderFalconDidNotKeepIsReadBackAndRefused()
    {
        var stub = new Stub(r => r.RequestUri!.AbsolutePath == "/oauth2/token" ? Json("{\"access_token\":\"t\"}")
            : r.Method == HttpMethod.Get ? Json(Combined(("b", 1, false), ("a", 2, false))) : Json("{\"resources\":[]}"));
        var ex = await Assert.ThrowsAsync<FalconPrecedenceException>(() => ClientOver(stub).SetPolicyFirstInPrecedenceAsync("new", CancellationToken.None));
        Assert.Contains("stops and cleans up", ex.Message);
    }

    [Theory]
    [InlineData("7.18.17106.0", "17106")]
    [InlineData("7.18.17106", "17106")]
    [InlineData("17106", "17106")]
    public void TheSensorBuildIsReadFromTheReportedVersion(string reported, string build) =>
        Assert.Equal(build, FalconRepairRouteClient.SensorBuild(reported));

    [Theory]
    [InlineData("")]
    [InlineData("seven")]
    [InlineData("7.18")]
    public void AVersionWithNoBuildInItIsRefusedNotSent(string reported) =>
        Assert.Throws<FalconRepairFatalException>(() => FalconRepairRouteClient.SensorBuild(reported));

    [Fact]
    public void TheDevicesAppliedPolicyIsReadFromTheHostsApiAnswer()
    {
        using var doc = System.Text.Json.JsonDocument.Parse("{\"resources\":[{\"device_policies\":{\"sensor_update\":{\"policy_id\":\"p\",\"applied\":false,\"uninstall_protection\":\"DISABLED\"}}}]}");
        Assert.Equal(new FalconDevicePolicy("p", false, "DISABLED"), FalconRepairRouteClient.ReadDevicePolicy(doc.RootElement));
        using var none = System.Text.Json.JsonDocument.Parse("{\"resources\":[]}");
        Assert.Null(FalconRepairRouteClient.ReadDevicePolicy(none.RootElement));
    }
}
