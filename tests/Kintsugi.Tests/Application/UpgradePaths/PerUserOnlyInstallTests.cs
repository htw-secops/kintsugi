using Microsoft.EntityFrameworkCore;
using Moq;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.HostActivity.Queries.GetHostActivity;
using Kintsugi.Application.PatchFailures;
using Kintsugi.Application.UpgradePaths;
using Kintsugi.Application.UpgradePaths.Queries.GetUpgradeStatuses;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;
using Kintsugi.Infrastructure.Persistence;
using Kintsugi.Infrastructure.Persistence.Repositories;
using Kintsugi.Tests.Application.SoftwareTitles;

namespace Kintsugi.Tests.Application.UpgradePaths;

/// <summary>
/// IP-1176: an application the Windows agent found only in per-user installs is served no upgrade, because SYSTEM
/// cannot update one person's copy, while the same application installed machine-wide still is, a software title's
/// removal of it still is, and every screen still counts it as behind.
/// </summary>
public class PerUserOnlyInstallTests
{
    private static readonly string WingetBucket = PlatformBucket.ForPackageManager(PackageManagerCatalog.Winget);

    private static ApplicationDbContext CreateContext() =>
        new(new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    /// <summary>A Windows host with an AI-written (Windows bucket) Docker Desktop script, signed, and Docker Desktop at
    /// 4.93.0 installed as <paramref name="perUserOnly"/> says.</summary>
    private static Host DockerHost(ApplicationDbContext context, string serial, bool perUserOnly)
    {
        var host = new Host($"pc-{serial}", serial, "Windows 11 Pro");
        context.Hosts.Add(host);
        context.InstalledApplications.Add(new InstalledApplication(host.Id, "Docker Desktop", "4.93.0", "Docker Desktop", perUserOnly: perUserOnly));
        return host;
    }

    private static void DockerScript(ApplicationDbContext context)
    {
        var path = UpgradePath.Create("Docker Desktop", PlatformBucket.Windows, UpgradePathStatus.Found, "4.99.0", UpgradeMethod.Script,
            null, null, null, null, null, "# windows ai script");
        path.SignScript("sig");
        context.UpgradePaths.Add(path);
    }

    [Fact]
    public async Task APerUserOnlyApplication_IsServedNoUpgradeScript()
    {
        await using var context = CreateContext();
        DockerHost(context, "SERIAL-1", perUserOnly: true);
        DockerScript(context);
        await context.SaveChangesAsync();

        var result = await new UpgradePathRepository(context).GetStatusesAsync("SERIAL-1", CancellationToken.None);

        Assert.DoesNotContain(result, r => r.ApplicationName == "Docker Desktop");
    }

    /// Logi Tune and IAP Desktop failed through the server-written winget script: a per-user winget row is not served it.
    [Fact]
    public async Task APerUserOnlyWingetRow_IsNotServedTheWingetScript()
    {
        await using var context = CreateContext();
        var host = new Host("pc-1", "SERIAL-1", "Windows 11 Pro");
        context.Hosts.Add(host);
        var winget = new InstalledApplication(host.Id, "winget", "1.12");
        var tune = new InstalledApplication(host.Id, "Logi Tune", "3.4.0", "Logitech.LogiTune", updateAvailable: true, perUserOnly: true);
        tune.SetParent(winget.Id);
        context.InstalledApplications.AddRange(winget, tune);
        context.UpgradePaths.Add(UpgradePath.Create("Logi Tune", WingetBucket, UpgradePathStatus.Found, "3.6.0", UpgradeMethod.Script,
            null, null, null, null, null, WingetUpgradeScript.Build()));
        await context.SaveChangesAsync();

        var result = await new UpgradePathRepository(context).GetStatusesAsync("SERIAL-1", CancellationToken.None);

        Assert.DoesNotContain(result, r => r.ApplicationName == "Logi Tune");
    }

    /// The agent sends the flag only when no machine-wide copy exists, so a machine-wide install (alone, or beside a
    /// per-user one) is still served the script for the machine copy, and one host's per-user copy does not stop
    /// another host's machine-wide one being served.
    [Fact]
    public async Task TheSameApplicationInstalledMachineWide_IsStillServedTheScript()
    {
        await using var context = CreateContext();
        DockerHost(context, "SERIAL-1", perUserOnly: true);
        DockerHost(context, "SERIAL-2", perUserOnly: false);
        DockerScript(context);
        await context.SaveChangesAsync();
        var repository = new UpgradePathRepository(context);

        var served = Assert.Single(await repository.GetStatusesAsync("SERIAL-2", CancellationToken.None));

        Assert.Equal("Docker Desktop", served.ApplicationName);
        Assert.True(served.UpdateAvailable);
        Assert.Equal("# windows ai script", served.Script);
        Assert.Equal("Docker Desktop", served.ApplicationIdentifier);
        Assert.Empty(await repository.GetStatusesAsync("SERIAL-1", CancellationToken.None));
    }

    /// Kept visible: the Hosts, Patch Health and Autonomy counts, the CVE columns and the KEV backlog read
    /// GetInstallationPatchStatusesAsync, the Applications screen GetSummariesAsync, and Vanta GetOutdatedStatusesAsync.
    [Fact]
    public async Task APerUserOnlyApplication_StillCountsAsBehind_EverywhereItIsReported()
    {
        await using var context = CreateContext();
        var host = DockerHost(context, "SERIAL-1", perUserOnly: true);
        DockerScript(context);
        await context.SaveChangesAsync();
        var repository = new UpgradePathRepository(context);

        var status = Assert.Single(await repository.GetInstallationPatchStatusesAsync(CancellationToken.None));
        Assert.True(status.UpdateAvailable);
        Assert.True(status.PerUserOnly);
        Assert.Equal(host.Id, status.HostId);

        var summary = Assert.Single(await repository.GetSummariesAsync(CancellationToken.None));
        Assert.Equal(1, summary.UpdateAvailableHostCount);

        Assert.Single(await repository.GetOutdatedStatusesAsync(CancellationToken.None), s => s.ApplicationName == "Docker Desktop");
    }

    /// IP-1165 allows a per-user removal (msiexec /x {GUID}, or the exact AppData folder), and the hand-written Autumn v2
    /// removal depends on it: a Prohibited title's uninstall row is still served for a per-user-only application.
    [Fact]
    public async Task AProhibitedRemoval_OfAPerUserOnlyApplication_IsStillServed()
    {
        var bed = new SoftwareTestbed();
        bed.Context.InstalledApplications.Add(new InstalledApplication(bed.Host.Id, "Zoho Assist", "1.0", perUserOnly: true));
        bed.Context.SaveChanges();
        bed.Script("Zoho Assist", "Windows", SoftwareTestbed.ActionScript, signed: true, latestVersion: "1.2.3");
        bed.CustomTitle(SoftwareMode.Prohibited);

        var rows = await new GetUpgradeStatusesQueryHandler(
                bed.UpgradePaths, bed.Hosts, bed.Installed, bed.Titles, bed.Secrets, bed.ForcedRuns, bed.Failures, bed.Printers)
            .Handle(new GetUpgradeStatusesQuery("SERIAL-1"), CancellationToken.None);

        var row = Assert.Single(rows);
        Assert.Equal("Uninstall", row.Action);
        Assert.Equal("Zoho Assist", row.ApplicationName);
    }

    [Fact]
    public void FailedUpdates_SaysAPerUserOnlyApplicationIsInstalledForOnePerson_WhateverItsOutputSays()
    {
        var cause = ApplicationUpdateFailure.Explain(
            "Logi Tune", "the update script for Logi Tune exited successfully, but the application is still at version 3.4.0", installedPerUserOnly: true);

        Assert.Same(ApplicationUpdateFailure.PerUserOnly, cause);
        Assert.Equal("Installed for one person only", cause!.Title);
        Assert.Contains("SYSTEM, which cannot update a copy that belongs to one person", cause.Explanation);
        Assert.Contains("update themselves", cause.SuggestedFix);
        Assert.Contains("reinstall it for the whole PC", cause.SuggestedFix);
    }

    /// IP-1169's fixed Docker Desktop, DBeaver and Firefox scripts end with this line; it names the cause even on a row
    /// whose host no longer reports the application.
    [Fact]
    public void FailedUpdates_ReadsTheScriptsOwnPerUserLine()
    {
        var cause = ApplicationUpdateFailure.Explain(
            "DBeaver (current user)", "DBeaver is installed per user only (S-1-5-21-...); a machine-wide install was not found");

        Assert.Equal("Installed for one person only", cause!.Title);
    }

    [Fact]
    public void FailedUpdates_NeverCallsAnOperatingSystemUpdatePerUser()
    {
        Assert.Null(ApplicationUpdateFailure.Explain("Windows", "0x80070643", installedPerUserOnly: true));
    }

    [Fact]
    public void ARowOnFailedUpdates_CarriesThePerUserCause_FromTheInventory()
    {
        var row = new PatchFailureDto(
            Guid.NewGuid(), Guid.NewGuid(), "pc-1", "SERIAL-1", "Docker Desktop", PlatformBucket.Windows, "4.93.0", "4.99.0", "exit 1",
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 3, PatchFailureResolution.NoLongerApplicable, DateTimeOffset.UtcNow,
            true, true, UpgradeMethod.Script, InstalledPerUserOnly: true);

        Assert.Equal("Installed for one person only", row.CauseTitle);
        Assert.Equal(ApplicationUpdateFailure.PerUserOnly.SuggestedFix, row.SuggestedFix);
    }

    /// IP-1264: a removal or install keeps retrying, so "has stopped trying" is false for it; an update keeps the cause.
    [Theory]
    [InlineData("removed", false)]
    [InlineData("installed", false)]
    [InlineData("4.99.0", true)]
    public void ARowOnFailedUpdates_OnlyAnUpdateGetsThePerUserCause(string attempted, bool perUserCause)
    {
        var row = new PatchFailureDto(
            Guid.NewGuid(), Guid.NewGuid(), "pc-1", "SERIAL-1", "Windows PC Health Check", PlatformBucket.Windows, "4.93.0", attempted,
            "Uninstall failed with exit code: 1605\nwinget uninstall exited with 0x8A150030",
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 3, PatchFailureResolution.NoLongerApplicable, DateTimeOffset.UtcNow,
            true, true, UpgradeMethod.Script, InstalledPerUserOnly: true);

        Assert.Equal(perUserCause, row.CauseTitle == "Installed for one person only");
    }

    [Fact]
    public async Task FailedUpdates_ReadsThePerUserFlagFromTheHostsInventory()
    {
        await using var context = CreateContext();
        var host = DockerHost(context, "SERIAL-1", perUserOnly: true);
        var other = DockerHost(context, "SERIAL-2", perUserOnly: false);
        context.PatchFailures.AddRange(
            PatchFailure.Open(host.Id, "Docker Desktop", PlatformBucket.Windows, "4.93.0", "4.99.0", "exit 1", DateTimeOffset.UtcNow),
            PatchFailure.Open(other.Id, "Docker Desktop", PlatformBucket.Windows, "4.93.0", "4.99.0", "exit 1", DateTimeOffset.UtcNow));
        await context.SaveChangesAsync();

        var rows = await new PatchFailureRepository(context).GetAllAsync(CancellationToken.None);

        Assert.True(Assert.Single(rows, r => r.HostId == host.Id).InstalledPerUserOnly);
        Assert.False(Assert.Single(rows, r => r.HostId == other.Id).InstalledPerUserOnly);
    }

    /// The host page lists a per-user-only application Kintsugi tried and failed on, saying why it stopped, though the
    /// agent never says an update is pending for it.
    [Fact]
    public async Task ThePendingList_SaysAPerUserOnlyApplicationIsNotUpdatedByKintsugi()
    {
        var host = new Host("pc-1", "SERIAL-1", "Windows 11 Pro");
        var docker = new InstalledApplication(host.Id, "Docker Desktop", "4.93.0", perUserOnly: true);
        var never = new InstalledApplication(host.Id, "Notepad++ (user)", "8.0", perUserOnly: true);
        var hosts = new Mock<IHostRepository>();
        hosts.Setup(r => r.GetByIdAsync(host.Id, It.IsAny<CancellationToken>())).ReturnsAsync(host);
        var events = new Mock<IHostEventRepository>();
        events.Setup(r => r.GetForHostAsync(host.Id, It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var apps = new Mock<IInstalledApplicationRepository>();
        apps.Setup(r => r.GetByHostIdAsync(host.Id, It.IsAny<CancellationToken>())).ReturnsAsync([docker, never]);
        var failures = new Mock<IPatchFailureRepository>();
        failures.Setup(r => r.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync([
            new PatchFailureDto(
                Guid.NewGuid(), host.Id, "pc-1", "SERIAL-1", "Docker Desktop", PlatformBucket.Windows, "4.93.0", "4.99.0", "exit 1",
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 3, PatchFailureResolution.NoLongerApplicable, DateTimeOffset.UtcNow,
                true, true, UpgradeMethod.Script, InstalledPerUserOnly: true)]);

        var result = await new GetHostActivityQueryHandler(hosts.Object, events.Object, new Mock<IHostActivitySettingsRepository>().Object, apps.Object, failures.Object)
            .Handle(new GetHostActivityQuery(host.Id), CancellationToken.None);

        var row = Assert.Single(result.PendingUpdates);
        Assert.Equal("Docker Desktop", row.Name);
        Assert.False(row.Failed);
        Assert.Equal(GetHostActivityQueryHandler.PerUserOnlyNote, row.Note);
    }
}
