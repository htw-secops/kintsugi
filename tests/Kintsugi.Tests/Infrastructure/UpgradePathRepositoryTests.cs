using Microsoft.EntityFrameworkCore;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.UpgradePaths;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;
using Kintsugi.Infrastructure.Persistence;
using Kintsugi.Infrastructure.Persistence.Repositories;

namespace Kintsugi.Tests.Infrastructure;

/// <summary>
/// Exercises UpgradePathRepository's query logic against EF Core's InMemory provider rather than
/// real PostgreSQL — fast and dependency-free, at the cost of not proving the LINQ actually
/// translates to valid SQL (the repository's own style of loading candidates then matching them in
/// plain C# largely sidesteps that risk anyway). A real-Postgres pass (e.g. via Testcontainers)
/// would close that gap if it's ever worth the added test-run weight.
/// </summary>
public class UpgradePathRepositoryTests
{
    private static ApplicationDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        return new ApplicationDbContext(options);
    }

    /// <summary>How many of a host's installations are behind, from the tri-state list
    /// <see cref="UpgradePathRepository.GetInstallationPatchStatusesAsync"/> returns. Only a
    /// <c>true</c> verdict counts — unknown (<c>null</c>, no resolved path) is never counted as
    /// behind on a guess, the same rule <c>ComputeUpdateAvailable</c> applies.</summary>
    private static IReadOnlyDictionary<Guid, int> CountUpdatesByHost(IEnumerable<InstallationPatchStatus> statuses) =>
        statuses
            .Where(s => s.UpdateAvailable == true)
            .GroupBy(s => s.HostId)
            .ToDictionary(g => g.Key, g => g.Count());

    /// <summary>Where every Homebrew-managed row lives — see PlatformBucket.ForPackageManager.</summary>
    private static readonly string HomebrewBucket = PlatformBucket.ForPackageManager(PackageManagerCatalog.Homebrew);

    private static void AddHomebrewManagedApplication(ApplicationDbContext context, Guid hostId, string name, string version) =>
        AddManagedApplication(context, hostId, name, version, PackageManagerCatalog.Homebrew);

    /// <summary>
    /// Adds <paramref name="name"/> to a host alongside the package manager that manages it, linked
    /// as parent/child exactly the way RegisterApplicationsCommandHandler does — the link the
    /// repository's fallback lookup reads to know which manager's bucket to check.
    /// </summary>
    private static void AddManagedApplication(ApplicationDbContext context, Guid hostId, string name, string version, string packageManagerName, bool? updateAvailable = null)
    {
        var manager = new InstalledApplication(hostId, packageManagerName, "1.0");
        var managed = new InstalledApplication(hostId, name, version, updateAvailable: updateAvailable);
        managed.SetParent(manager.Id);
        context.InstalledApplications.AddRange(manager, managed);
    }

    /// <summary>Where every Flatpak-managed row lives, the same way as <see cref="HomebrewBucket"/>.</summary>
    private static readonly string FlatpakBucket = PlatformBucket.ForPackageManager(PackageManagerCatalog.Flatpak);

    private static UpgradePath FlatpakRow(string name, string? latestVersion) =>
        UpgradePath.Create(name, FlatpakBucket, UpgradePathStatus.Found, latestVersion, UpgradeMethod.Script, null, null, null, null, null, "#!/bin/bash\n...");

    [Fact]
    public async Task GetAsync_ReturnsNull_WhenNoMatchingRowExists()
    {
        await using var context = CreateContext();
        var repository = new UpgradePathRepository(context);

        var result = await repository.GetAsync("Firefox", "macOS", CancellationToken.None);

        Assert.Null(result);
    }

    [Fact]
    public async Task GetAsync_MatchesOnApplicationNameAndPlatformTogether()
    {
        await using var context = CreateContext();
        context.UpgradePaths.Add(UpgradePath.Create("Firefox", "macOS", UpgradePathStatus.Found, "128.0", UpgradeMethod.Script, null, null, null, null, null));
        context.UpgradePaths.Add(UpgradePath.Create("Firefox", "Windows", UpgradePathStatus.NotFound, null, UpgradeMethod.Unknown, null, null, null, null, null));
        await context.SaveChangesAsync();
        var repository = new UpgradePathRepository(context);

        var result = await repository.GetAsync("Firefox", "macOS", CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal("128.0", result!.LatestVersion);
    }

    [Fact]
    public async Task GetAsync_MatchesApplicationNameCaseInsensitively()
    {
        // The scan planner groups installed-application variants case-insensitively
        // (PrepareUpgradePathScanQueryHandler), so the casing it settles on for a given application
        // can differ from what's already stored — an exact, case-sensitive match here would miss the
        // existing row and cause a fresh scan to insert a duplicate instead of updating it.
        await using var context = CreateContext();
        context.UpgradePaths.Add(UpgradePath.Create("Rectangle", PlatformBucket.Generic, UpgradePathStatus.Found, "1.0", UpgradeMethod.PackageManagerCommand, null, "brew upgrade rectangle", null, null, null));
        await context.SaveChangesAsync();
        var repository = new UpgradePathRepository(context);

        var result = await repository.GetAsync("rectangle", PlatformBucket.Generic, CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal("Rectangle", result!.ApplicationName);
    }

    [Fact]
    public async Task GetByApplicationIdentifierAsync_ReturnsTheMatchingRow()
    {
        await using var context = CreateContext();
        context.UpgradePaths.Add(UpgradePath.Create(
            "Firefox", "macOS", UpgradePathStatus.Found, "128.0", UpgradeMethod.Script,
            null, null, null, null, null, "#!/bin/bash", "org.mozilla.firefox"));
        await context.SaveChangesAsync();
        var repository = new UpgradePathRepository(context);

        var result = await repository.GetByApplicationIdentifierAsync("org.mozilla.firefox", CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal("Firefox", result!.ApplicationName);
    }

    [Fact]
    public async Task GetAllForApplicationAsync_ReturnsEveryRowForThatName_AcrossEveryPlatformItsStoredUnder()
    {
        await using var context = CreateContext();
        context.UpgradePaths.Add(UpgradePath.Create("Firefox", "macOS", UpgradePathStatus.Found, "128.0", UpgradeMethod.PackageManagerCommand, null, "brew upgrade Firefox", null, null, null));
        context.UpgradePaths.Add(UpgradePath.Create("Firefox", PlatformBucket.Generic, UpgradePathStatus.Found, "129.0", UpgradeMethod.Script, null, null, null, null, null, "#!/bin/bash\n..."));
        context.UpgradePaths.Add(UpgradePath.Create("Slack", "macOS", UpgradePathStatus.Found, "4.0.0", UpgradeMethod.Script, null, null, null, null, null));
        await context.SaveChangesAsync();
        var repository = new UpgradePathRepository(context);

        var result = await repository.GetAllForApplicationAsync("firefox", CancellationToken.None);

        Assert.Equal(2, result.Count);
        Assert.All(result, r => Assert.Equal("Firefox", r.ApplicationName));
    }

    [Fact]
    public async Task Remove_DeletesTheRow_SoItNoLongerShadowsAReplacementUnderAnotherPlatform()
    {
        // Reproduces the exact cleanup RegisterApplicationsCommandHandler relies on: a legacy row
        // stored under the real OS platform must actually be gone, since GetSummariesAsync's
        // per-host platform lookup is tried before its Generic fallback and would otherwise keep
        // resolving to this stale row forever.
        await using var context = CreateContext();
        var legacyRow = UpgradePath.Create("Firefox", "macOS", UpgradePathStatus.Found, "128.0", UpgradeMethod.PackageManagerCommand, null, "brew upgrade Firefox", null, null, null);
        context.UpgradePaths.Add(legacyRow);
        await context.SaveChangesAsync();
        var repository = new UpgradePathRepository(context);

        repository.Remove(legacyRow);
        await context.SaveChangesAsync();

        Assert.Null(await repository.GetAsync("Firefox", "macOS", CancellationToken.None));
    }

    [Fact]
    public async Task FindExistingSignatureForScriptAsync_ReturnsTheSignature_FromAnyOtherRowWithIdenticalScriptContent()
    {
        // Every Homebrew script is byte-identical across every application (see
        // HomebrewUpgradeScript.Build) — this is what lets Firefox's row inherit wget's signature.
        await using var context = CreateContext();
        var wget = UpgradePath.Create("wget", PlatformBucket.Generic, UpgradePathStatus.Found, "1.21", UpgradeMethod.Script, null, null, null, null, null, "#!/bin/bash\nshared\n");
        wget.SignScript("signed:#!/bin/bash\nshared\n");
        context.UpgradePaths.Add(wget);
        context.UpgradePaths.Add(UpgradePath.Create("Firefox", PlatformBucket.Generic, UpgradePathStatus.Found, "128.0", UpgradeMethod.Script, null, null, null, null, null, "#!/bin/bash\nshared\n"));
        await context.SaveChangesAsync();
        var repository = new UpgradePathRepository(context);

        var signature = await repository.FindExistingSignatureForScriptAsync("#!/bin/bash\nshared\n", CancellationToken.None);

        Assert.Equal("signed:#!/bin/bash\nshared\n", signature);
    }

    [Fact]
    public async Task FindExistingSignatureForScriptAsync_ReturnsNull_WhenNoRowWithThatScriptIsSigned()
    {
        await using var context = CreateContext();
        context.UpgradePaths.Add(UpgradePath.Create("Firefox", PlatformBucket.Generic, UpgradePathStatus.Found, "128.0", UpgradeMethod.Script, null, null, null, null, null, "#!/bin/bash\nshared\n"));
        await context.SaveChangesAsync();
        var repository = new UpgradePathRepository(context);

        var signature = await repository.FindExistingSignatureForScriptAsync("#!/bin/bash\nshared\n", CancellationToken.None);

        Assert.Null(signature);
    }

    [Fact]
    public async Task GetUnsignedRowsWithScriptAsync_ReturnsEveryUnsignedRowSharingThatExactScript()
    {
        await using var context = CreateContext();
        var signedAlready = UpgradePath.Create("Slack", PlatformBucket.Generic, UpgradePathStatus.Found, "4.0.0", UpgradeMethod.Script, null, null, null, null, null, "#!/bin/bash\nshared\n");
        signedAlready.SignScript("signed:#!/bin/bash\nshared\n");
        context.UpgradePaths.Add(signedAlready);
        context.UpgradePaths.Add(UpgradePath.Create("Firefox", PlatformBucket.Generic, UpgradePathStatus.Found, "128.0", UpgradeMethod.Script, null, null, null, null, null, "#!/bin/bash\nshared\n"));
        context.UpgradePaths.Add(UpgradePath.Create("wget", PlatformBucket.Generic, UpgradePathStatus.Found, "1.21", UpgradeMethod.Script, null, null, null, null, null, "#!/bin/bash\nshared\n"));
        context.UpgradePaths.Add(UpgradePath.Create("Zoom", PlatformBucket.Generic, UpgradePathStatus.Found, "6.0.0", UpgradeMethod.Script, null, null, null, null, null, "#!/bin/bash\nsomething-else\n"));
        await context.SaveChangesAsync();
        var repository = new UpgradePathRepository(context);

        var result = await repository.GetUnsignedRowsWithScriptAsync("#!/bin/bash\nshared\n", CancellationToken.None);

        Assert.Equal(2, result.Count);
        Assert.Contains(result, r => r.ApplicationName == "Firefox");
        Assert.Contains(result, r => r.ApplicationName == "wget");
    }

    [Fact]
    public async Task GetStatusesAsync_IsScopedToOneHostBySerialNumber()
    {
        await using var context = CreateContext();
        var thisHost = new Host("host-1", "SERIAL-1", "macOS 15.0");
        var otherHost = new Host("host-2", "SERIAL-2", "macOS 15.0");
        context.Hosts.AddRange(thisHost, otherHost);
        context.InstalledApplications.Add(new InstalledApplication(thisHost.Id, "Firefox", "128.0"));
        context.InstalledApplications.Add(new InstalledApplication(otherHost.Id, "Slack", "4.0.0"));
        context.UpgradePaths.Add(UpgradePath.Create("Firefox", "macOS", UpgradePathStatus.Found, "129.0", UpgradeMethod.Script, null, null, null, null, null));
        context.UpgradePaths.Add(UpgradePath.Create("Slack", "macOS", UpgradePathStatus.Found, "4.1.0", UpgradeMethod.Script, null, null, null, null, null));
        await context.SaveChangesAsync();
        var repository = new UpgradePathRepository(context);

        var result = await repository.GetStatusesAsync("SERIAL-1", CancellationToken.None);

        Assert.Single(result);
        Assert.Equal("Firefox", result[0].ApplicationName);
    }

    /// <summary>The work list loads only the rows named like something on the host, so a row whose name differs from
    /// the inventory's only in case must still be among them: it always has been served.</summary>
    [Fact]
    public async Task GetStatusesAsync_StillServesARowWhoseNameDiffersOnlyInCase()
    {
        await using var context = CreateContext();
        var host = new Host("host-1", "SERIAL-1", "macOS 15.0");
        context.Hosts.Add(host);
        context.InstalledApplications.Add(new InstalledApplication(host.Id, "Mozilla Firefox", "128.0"));
        context.UpgradePaths.Add(UpgradePath.Create("mozilla FIREFOX", "macOS", UpgradePathStatus.Found, "129.0", UpgradeMethod.Script, null, null, null, null, null));
        context.UpgradePaths.Add(UpgradePath.Create("Slack", "macOS", UpgradePathStatus.Found, "4.1.0", UpgradeMethod.Script, null, null, null, null, null));
        await context.SaveChangesAsync();
        var repository = new UpgradePathRepository(context);

        var result = await repository.GetStatusesAsync("SERIAL-1", CancellationToken.None);

        var row = Assert.Single(result);
        Assert.Equal("Mozilla Firefox", row.ApplicationName);
        Assert.Equal("129.0", row.LatestVersion);
        Assert.Equal("mozilla FIREFOX", (await repository.ResolveForHostAsync("SERIAL-1", "MOZILLA firefox", CancellationToken.None))?.ApplicationName);
    }

    // What this returns is what an agent is told to patch, so leaving a marked application out is
    // what makes "another tool patches it" true on the host.
    [Fact]
    public async Task GetStatusesAsync_LeavesOutAnApplicationAnotherToolPatches()
    {
        await using var context = CreateContext();
        var host = new Host("host-1", "SERIAL-1", "macOS 15.0");
        context.Hosts.Add(host);
        context.InstalledApplications.Add(new InstalledApplication(host.Id, "Firefox", "128.0"));
        context.InstalledApplications.Add(new InstalledApplication(host.Id, "Falcon Sensor", "7.0"));
        context.UpgradePaths.Add(UpgradePath.Create("Firefox", "macOS", UpgradePathStatus.Found, "129.0", UpgradeMethod.Script, null, null, null, null, null));
        context.UpgradePaths.Add(UpgradePath.Create("Falcon Sensor", "macOS", UpgradePathStatus.Found, "7.1", UpgradeMethod.Script, null, null, null, null, null));
        context.ManagedApplications.Add(ManagedApplication.Create("falcon sensor", "CrowdStrike"));
        await context.SaveChangesAsync();
        var repository = new UpgradePathRepository(context);

        var result = await repository.GetStatusesAsync("SERIAL-1", CancellationToken.None);

        Assert.Equal("Firefox", Assert.Single(result).ApplicationName);
    }

    [Fact]
    public async Task GetStatusesAsync_LeavesOutAnApplicationMatchedByAManagedPattern()
    {
        await using var context = CreateContext();
        var host = new Host("host-1", "SERIAL-1", "Windows 11");
        context.Hosts.Add(host);
        context.InstalledApplications.Add(new InstalledApplication(host.Id, "Firefox", "128.0"));
        context.InstalledApplications.Add(new InstalledApplication(host.Id, "Microsoft.VCLibs.140.00", "14.0.30035.0"));
        context.UpgradePaths.Add(UpgradePath.Create("Firefox", "Windows", UpgradePathStatus.Found, "129.0", UpgradeMethod.Script, null, null, null, null, null));
        context.UpgradePaths.Add(UpgradePath.Create("Microsoft.VCLibs.140.00", "Windows", UpgradePathStatus.Found, "14.0.33519.0", UpgradeMethod.Script, null, null, null, null, null));
        context.ManagedApplications.Add(ManagedApplication.Create("Microsoft.VCLibs.*", "Microsoft Store"));
        await context.SaveChangesAsync();

        var result = await new UpgradePathRepository(context).GetStatusesAsync("SERIAL-1", CancellationToken.None);

        Assert.Equal("Firefox", Assert.Single(result).ApplicationName);
    }

    [Fact]
    public async Task GetStatusesAsync_GivesTheApplicationBackOnceItIsNoLongerMarked()
    {
        await using var context = CreateContext();
        var host = new Host("host-1", "SERIAL-1", "macOS 15.0");
        context.Hosts.Add(host);
        context.InstalledApplications.Add(new InstalledApplication(host.Id, "Falcon Sensor", "7.0"));
        context.UpgradePaths.Add(UpgradePath.Create("Falcon Sensor", "macOS", UpgradePathStatus.Found, "7.1", UpgradeMethod.Script, null, null, null, null, null));
        var marked = ManagedApplication.Create("Falcon Sensor", "CrowdStrike");
        context.ManagedApplications.Add(marked);
        await context.SaveChangesAsync();
        var repository = new UpgradePathRepository(context);
        Assert.Empty(await repository.GetStatusesAsync("SERIAL-1", CancellationToken.None));

        context.ManagedApplications.Remove(marked);
        await context.SaveChangesAsync();

        Assert.Single(await repository.GetStatusesAsync("SERIAL-1", CancellationToken.None));
    }

    [Fact]
    public async Task GetInstallationPatchStatusesAsync_GivesAMarkedApplicationNoVerdict_SoItIsNotCountedAsWaitingForAnUpdate()
    {
        await using var context = CreateContext();
        var host = new Host("host-1", "SERIAL-1", "macOS 15.0");
        context.Hosts.Add(host);
        context.InstalledApplications.Add(new InstalledApplication(host.Id, "Firefox", "128.0"));
        context.InstalledApplications.Add(new InstalledApplication(host.Id, "Falcon Sensor", "7.0"));
        context.UpgradePaths.Add(UpgradePath.Create("Firefox", "macOS", UpgradePathStatus.Found, "129.0", UpgradeMethod.Script, null, null, null, null, null));
        context.UpgradePaths.Add(UpgradePath.Create("Falcon Sensor", "macOS", UpgradePathStatus.Found, "7.1", UpgradeMethod.Script, null, null, null, null, null));
        context.ManagedApplications.Add(ManagedApplication.Create("Falcon Sensor", "CrowdStrike"));
        await context.SaveChangesAsync();
        var repository = new UpgradePathRepository(context);

        var statuses = await repository.GetInstallationPatchStatusesAsync(CancellationToken.None);

        Assert.True(statuses.Single(s => s.ApplicationName == "Firefox").UpdateAvailable);
        Assert.Null(statuses.Single(s => s.ApplicationName == "Falcon Sensor").UpdateAvailable);
    }

    [Fact]
    public async Task GetStatusesAsync_ReportsUpdateAvailable_WhenTheLatestVersionIsNewer()
    {
        await using var context = CreateContext();
        var host = new Host("host-1", "SERIAL-1", "macOS 15.0");
        context.Hosts.Add(host);
        context.InstalledApplications.Add(new InstalledApplication(host.Id, "Firefox", "128.0"));
        context.UpgradePaths.Add(UpgradePath.Create("Firefox", "macOS", UpgradePathStatus.Found, "129.0", UpgradeMethod.Script, null, null, null, null, null));
        await context.SaveChangesAsync();
        var repository = new UpgradePathRepository(context);

        var result = await repository.GetStatusesAsync("SERIAL-1", CancellationToken.None);

        Assert.True(result.Single().UpdateAvailable);
    }

    [Fact]
    public async Task GetStatusesAsync_FallsBackToThePackageManagersEntry_WhenNoPlatformSpecificOneExists()
    {
        await using var context = CreateContext();
        var host = new Host("host-1", "SERIAL-1", "macOS 15.0");
        context.Hosts.Add(host);
        AddHomebrewManagedApplication(context, host.Id, "SomeCli", "1.0.0");
        // A Homebrew-managed application's upgrade path lives under Homebrew's own bucket rather
        // than any OS one, so it's this fallback — not the (name, "macOS") lookup — that has to find it.
        context.UpgradePaths.Add(UpgradePath.Create(
            "SomeCli", HomebrewBucket, UpgradePathStatus.Found, "1.1.0", UpgradeMethod.Script,
            null, null, null, null, null, "#!/bin/bash\n..."));
        await context.SaveChangesAsync();
        var repository = new UpgradePathRepository(context);

        var result = await repository.GetStatusesAsync("SERIAL-1", CancellationToken.None);

        Assert.Single(result);
        Assert.Equal("1.1.0", result[0].LatestVersion);
    }

    [Fact]
    public async Task GetStatusesAsync_PrefersThePackageManagersEntry_OverTheOsScript_ForAnApplicationThatManagerOwns()
    {
        // Acrobat on 2 Dec 2026: winget owns the install, so the agent passes winget's package id as --appId,
        // but the Windows AI script reads --appId as a registry key and failed on 237 hosts.
        await using var context = CreateContext();
        var host = new Host("pc-1", "SERIAL-PC", "Windows 11 Pro");
        context.Hosts.Add(host);
        AddManagedApplication(context, host.Id, "Adobe Acrobat (64-bit)", "1.0.0", PackageManagerCatalog.Winget);
        context.UpgradePaths.Add(UpgradePath.Create(
            "Adobe Acrobat (64-bit)", PlatformBucket.Windows, UpgradePathStatus.Found, "2.0.0", UpgradeMethod.Script,
            null, null, null, null, null, "# windows ai script"));
        context.UpgradePaths.Add(UpgradePath.Create(
            "Adobe Acrobat (64-bit)", PlatformBucket.ForPackageManager(PackageManagerCatalog.Winget), UpgradePathStatus.Found, "3.0.0", UpgradeMethod.Script,
            null, null, null, null, null, "# winget script"));
        await context.SaveChangesAsync();
        var repository = new UpgradePathRepository(context);

        var result = await repository.GetStatusesAsync("SERIAL-PC", CancellationToken.None);

        var acrobat = Assert.Single(result, r => r.ApplicationName == "Adobe Acrobat (64-bit)");
        Assert.Equal("3.0.0", acrobat.LatestVersion);
    }

    [Fact]
    public async Task GetStatusesAsync_StillServesTheOsScript_ToAnApplicationNoPackageManagerOwns()
    {
        await using var context = CreateContext();
        var host = new Host("pc-1", "SERIAL-PC", "Windows 11 Pro");
        context.Hosts.Add(host);
        context.InstalledApplications.Add(new InstalledApplication(host.Id, "Vendor Tool", "1.0.0"));
        context.UpgradePaths.Add(UpgradePath.Create(
            "Vendor Tool", PlatformBucket.Windows, UpgradePathStatus.Found, "2.0.0", UpgradeMethod.Script,
            null, null, null, null, null, "# windows ai script"));
        await context.SaveChangesAsync();
        var repository = new UpgradePathRepository(context);

        var result = await repository.GetStatusesAsync("SERIAL-PC", CancellationToken.None);

        Assert.Equal("2.0.0", Assert.Single(result, r => r.ApplicationName == "Vendor Tool").LatestVersion);
    }

    [Fact]
    public async Task GetStatusesAsync_NeverHandsAMac_WingetsOwnPowerShellScript()
    {
        // A Mac that lists something named "winget" has no manager owning it, so the lookup used to fall back to the
        // bucket named after the application, which is winget's own PowerShell self-update row. It can only fail there.
        await using var context = CreateContext();
        var mac = new Host("mac-1", "SERIAL-MAC", "macOS 27.2.1");
        var windows = new Host("pc-1", "SERIAL-PC", "Windows 11 Pro");
        context.Hosts.AddRange(mac, windows);
        context.InstalledApplications.Add(new InstalledApplication(mac.Id, "winget", "1.0.0"));
        context.InstalledApplications.Add(new InstalledApplication(windows.Id, "winget", "1.0.0"));
        context.UpgradePaths.Add(UpgradePath.Create(
            "winget", PlatformBucket.ForPackageManager(PackageManagerCatalog.Winget), UpgradePathStatus.Found, "2.0.0", UpgradeMethod.Script,
            null, null, null, null, null, "# winget self-update"));
        await context.SaveChangesAsync();
        var repository = new UpgradePathRepository(context);

        Assert.DoesNotContain(await repository.GetStatusesAsync("SERIAL-MAC", CancellationToken.None), r => r.ApplicationName == "winget");
        Assert.Equal("2.0.0", Assert.Single(await repository.GetStatusesAsync("SERIAL-PC", CancellationToken.None), r => r.ApplicationName == "winget").LatestVersion);
    }

    [Fact]
    public async Task GetStatusesAsync_NeverHandsAMac_AnApplicationOwnedByWinget()
    {
        await using var context = CreateContext();
        var mac = new Host("mac-1", "SERIAL-MAC", "macOS 27.2.1");
        context.Hosts.Add(mac);
        AddManagedApplication(context, mac.Id, "Some App", "1.0.0", PackageManagerCatalog.Winget);
        context.UpgradePaths.Add(UpgradePath.Create(
            "Some App", PlatformBucket.ForPackageManager(PackageManagerCatalog.Winget), UpgradePathStatus.Found, "2.0.0", UpgradeMethod.Script,
            null, null, null, null, null, "# winget script"));
        await context.SaveChangesAsync();

        var result = await new UpgradePathRepository(context).GetStatusesAsync("SERIAL-MAC", CancellationToken.None);

        Assert.DoesNotContain(result, r => r.ApplicationName == "Some App");
    }

    [Fact]
    public async Task GetStatusesAsync_NeverHandsAWindowsHost_APackageManagerRowThatManagerDoesNotManage()
    {
        // The regression the per-manager bucket exists to prevent: a Windows host with an
        // application whose name matches a Homebrew formula used to fall back onto the shared
        // "generic" bucket and be handed a signed `#!/bin/bash` script — which its agent, seeing a
        // genuine signature, would have run.
        await using var context = CreateContext();
        var windowsHost = new Host("pc-1", "SERIAL-PC", "Windows 11 Pro");
        context.Hosts.Add(windowsHost);
        // Installed standalone on Windows — no package manager of its own.
        context.InstalledApplications.Add(new InstalledApplication(windowsHost.Id, "wget", "1.21"));
        context.UpgradePaths.Add(UpgradePath.Create(
            "wget", HomebrewBucket, UpgradePathStatus.Found, "1.24", UpgradeMethod.Script,
            null, null, null, null, null, "#!/bin/bash\nbrew update && brew upgrade \"$APP_NAME\"\n"));
        await context.SaveChangesAsync();
        var repository = new UpgradePathRepository(context);

        var result = await repository.GetStatusesAsync("SERIAL-PC", CancellationToken.None);

        Assert.Empty(result);
    }

    [Fact]
    public async Task GetStatusesAsync_ExcludesAnInstalledApplicationWithNoUpgradePathAtAll()
    {
        await using var context = CreateContext();
        var host = new Host("host-1", "SERIAL-1", "macOS 15.0");
        context.Hosts.Add(host);
        context.InstalledApplications.Add(new InstalledApplication(host.Id, "NeverResearched", "1.0.0"));
        await context.SaveChangesAsync();
        var repository = new UpgradePathRepository(context);

        var result = await repository.GetStatusesAsync("SERIAL-1", CancellationToken.None);

        Assert.Empty(result);
    }

    [Fact]
    public async Task GetStatusesAsync_OrdersUpdatesAvailableFirst_ThenAlphabeticallyByApplicationName()
    {
        await using var context = CreateContext();
        var host = new Host("host-1", "SERIAL-1", "macOS 15.0");
        context.Hosts.Add(host);
        context.InstalledApplications.AddRange(
            new InstalledApplication(host.Id, "Zed", "1.0.0"),
            new InstalledApplication(host.Id, "AlreadyCurrent", "2.0.0"),
            new InstalledApplication(host.Id, "Firefox", "128.0"));
        context.UpgradePaths.AddRange(
            UpgradePath.Create("Zed", "macOS", UpgradePathStatus.Found, "1.1.0", UpgradeMethod.Script, null, null, null, null, null),
            UpgradePath.Create("AlreadyCurrent", "macOS", UpgradePathStatus.Found, "2.0.0", UpgradeMethod.Script, null, null, null, null, null),
            UpgradePath.Create("Firefox", "macOS", UpgradePathStatus.Found, "129.0", UpgradeMethod.Script, null, null, null, null, null));
        await context.SaveChangesAsync();
        var repository = new UpgradePathRepository(context);

        var result = await repository.GetStatusesAsync("SERIAL-1", CancellationToken.None);

        Assert.Equal(new[] { "Firefox", "Zed", "AlreadyCurrent" }, result.Select(r => r.ApplicationName));
    }

    [Fact]
    public async Task GetSummariesAsync_AggregatesHostCountsAcrossMultipleHostsOnTheSameVersion()
    {
        await using var context = CreateContext();
        var hostA = new Host("host-a", "SERIAL-A", "macOS 15.0");
        var hostB = new Host("host-b", "SERIAL-B", "macOS 15.0");
        context.Hosts.AddRange(hostA, hostB);
        context.InstalledApplications.AddRange(
            new InstalledApplication(hostA.Id, "Firefox", "128.0"),
            new InstalledApplication(hostB.Id, "Firefox", "128.0"));
        context.UpgradePaths.Add(UpgradePath.Create("Firefox", "macOS", UpgradePathStatus.Found, "129.0", UpgradeMethod.Script, null, null, null, null, null));
        await context.SaveChangesAsync();
        var repository = new UpgradePathRepository(context);

        var result = await repository.GetSummariesAsync(CancellationToken.None);

        var summary = Assert.Single(result);
        Assert.Equal(2, summary.HostCount);
        Assert.Equal(0, summary.UpToDateHostCount);
        Assert.Equal(2, summary.UpdateAvailableHostCount);
    }

    [Fact]
    public async Task GetSummariesAsync_SaysWhetherEachRowHasASignedScript_WithoutCarryingTheScript()
    {
        // The Applications screen polls this every minute per tab, and the scripts were 12 MB of a 14 MB
        // answer on production (2026-11-27). What the list needs is only whether one exists and is signed.
        await using var context = CreateContext();
        var host = new Host("host-a", "SERIAL-A", "macOS 15.0");
        context.Hosts.Add(host);
        context.InstalledApplications.AddRange(
            new InstalledApplication(host.Id, "Signed", "1.0"),
            new InstalledApplication(host.Id, "Unsigned", "1.0"),
            new InstalledApplication(host.Id, "Download", "1.0"));
        var signed = UpgradePath.Create("Signed", "macOS", UpgradePathStatus.Found, "1.0", UpgradeMethod.Script, null, null, null, null, null, "#!/bin/bash\necho signed-script-body", "com.example.signed");
        signed.SignScript("signature-value");
        context.UpgradePaths.AddRange(
            signed,
            UpgradePath.Create("Unsigned", "macOS", UpgradePathStatus.Found, "1.0", UpgradeMethod.Script, null, null, null, null, null, "#!/bin/bash\necho unsigned-script-body", "com.example.unsigned"),
            UpgradePath.Create("Download", "macOS", UpgradePathStatus.Found, "1.0", UpgradeMethod.DirectDownload, "https://example.com/download.dmg", null, null, null, null));
        await context.SaveChangesAsync();

        var summaries = await new UpgradePathRepository(context).GetSummariesAsync(CancellationToken.None);

        var byName = summaries.ToDictionary(s => s.ApplicationName);
        Assert.True(byName["Signed"].HasScript);
        Assert.True(byName["Signed"].ScriptSigned);
        Assert.Equal(UpgradePathStatusKey.UpToDate, byName["Signed"].StatusKey);
        Assert.True(byName["Unsigned"].HasScript);
        Assert.False(byName["Unsigned"].ScriptSigned);
        Assert.Equal(UpgradePathStatusKey.ReviewAndSign, byName["Unsigned"].StatusKey);
        Assert.False(byName["Download"].HasScript);

        var json = System.Text.Json.JsonSerializer.Serialize(summaries);
        Assert.DoesNotContain("script-body", json);
        Assert.DoesNotContain("signature-value", json);
    }

    [Fact]
    public async Task GetSummariesAsync_SplitsHostCountsByVersion_WhenHostsAreOnDifferentVersions()
    {
        await using var context = CreateContext();
        var upToDateHost = new Host("host-a", "SERIAL-A", "macOS 15.0");
        var behindHost = new Host("host-b", "SERIAL-B", "macOS 15.0");
        context.Hosts.AddRange(upToDateHost, behindHost);
        context.InstalledApplications.AddRange(
            new InstalledApplication(upToDateHost.Id, "Firefox", "129.0"),
            new InstalledApplication(behindHost.Id, "Firefox", "128.0"));
        context.UpgradePaths.Add(UpgradePath.Create("Firefox", "macOS", UpgradePathStatus.Found, "129.0", UpgradeMethod.Script, null, null, null, null, null));
        await context.SaveChangesAsync();
        var repository = new UpgradePathRepository(context);

        var summary = (await repository.GetSummariesAsync(CancellationToken.None)).Single();

        Assert.Equal(2, summary.HostCount);
        Assert.Equal(1, summary.UpToDateHostCount);
        Assert.Equal(1, summary.UpdateAvailableHostCount);
        Assert.Equal(new[] { "host-a", "host-b" }, summary.HostNames);
        Assert.Equal(new[] { "host-b" }, summary.HostNamesNeedingUpdate);
    }

    [Fact]
    public async Task GetSummariesAsync_WithNoKnownLatestVersion_ReportsZeroForBothUpToDateAndUpdateAvailable()
    {
        // No LatestVersion means nothing concrete is known yet — report "unknown" (0/0) rather
        // than guessing that every host is either up to date or behind.
        await using var context = CreateContext();
        var host = new Host("host-1", "SERIAL-1", "macOS 15.0");
        context.Hosts.Add(host);
        context.InstalledApplications.Add(new InstalledApplication(host.Id, "Zoom", "6.0.0"));
        context.UpgradePaths.Add(UpgradePath.Create("Zoom", "macOS", UpgradePathStatus.NotFound, null, UpgradeMethod.Unknown, null, null, null, null, null));
        await context.SaveChangesAsync();
        var repository = new UpgradePathRepository(context);

        var summary = (await repository.GetSummariesAsync(CancellationToken.None)).Single();

        Assert.Equal(1, summary.HostCount);
        Assert.Equal(0, summary.UpToDateHostCount);
        Assert.Equal(0, summary.UpdateAvailableHostCount);
        Assert.Empty(summary.HostNamesNeedingUpdate);
    }

    [Fact]
    public async Task GetSummariesAsync_SplitsTheSameApplicationNameByPlatform()
    {
        await using var context = CreateContext();
        var macHost = new Host("mac-host", "SERIAL-MAC", "macOS 15.0");
        var winHost = new Host("win-host", "SERIAL-WIN", "Windows 11");
        context.Hosts.AddRange(macHost, winHost);
        context.InstalledApplications.AddRange(
            new InstalledApplication(macHost.Id, "Chrome", "128.0"),
            new InstalledApplication(winHost.Id, "Chrome", "128.0"));
        context.UpgradePaths.AddRange(
            UpgradePath.Create("Chrome", "macOS", UpgradePathStatus.Found, "129.0", UpgradeMethod.Script, null, null, null, null, null),
            UpgradePath.Create("Chrome", "Windows", UpgradePathStatus.Found, "128.0", UpgradeMethod.Script, null, null, null, null, null));
        await context.SaveChangesAsync();
        var repository = new UpgradePathRepository(context);

        var results = await repository.GetSummariesAsync(CancellationToken.None);

        Assert.Equal(2, results.Count);
        Assert.Equal(1, results.Single(r => r.Platform == "macOS").UpdateAvailableHostCount);
        Assert.Equal(1, results.Single(r => r.Platform == "Windows").UpToDateHostCount);
    }

    [Fact]
    public async Task GetSummariesAsync_WhenTwoRowsExistForTheSameApplicationDifferingOnlyByCasing_DoesNotThrow_AndReportsTheMostRecentlyCheckedOne()
    {
        // Reproduces a real production crash: the DB's uniqueness constraint on
        // (ApplicationName, Platform) is case-sensitive, so "Rectangle"/generic and
        // "rectangle"/generic can both exist at once (e.g. a scan settled on a different casing
        // than what was already stored — see GetAsync's case-insensitive match, added to stop this
        // from recurring). Building the by-name-and-platform lookup must tolerate that rather than
        // throwing "An item with the same key has already been added" on every page load.
        await using var context = CreateContext();
        var host = new Host("mac-host", "SERIAL-MAC", "macOS 15.0");
        context.Hosts.Add(host);
        AddHomebrewManagedApplication(context, host.Id, "rectangle", "1.0.0");

        // The stale row is created (and CheckedUtc stamped) first; a real time gap before creating
        // the fresh one — rather than a fabricated timestamp — is what makes "most recently checked"
        // deterministic here, since UpgradePath.CheckedUtc always stamps DateTimeOffset.UtcNow and
        // has no public way to set it to an arbitrary value.
        context.UpgradePaths.Add(UpgradePath.Create("Rectangle", HomebrewBucket, UpgradePathStatus.Found, "0.9.0", UpgradeMethod.PackageManagerCommand, null, "brew upgrade rectangle", null, null, null));
        await context.SaveChangesAsync();
        await Task.Delay(10);
        context.UpgradePaths.Add(UpgradePath.Create("rectangle", HomebrewBucket, UpgradePathStatus.Found, "1.0.0", UpgradeMethod.Script, null, null, null, null, null, "#!/bin/bash\n..."));
        await context.SaveChangesAsync();

        var repository = new UpgradePathRepository(context);

        var summary = (await repository.GetSummariesAsync(CancellationToken.None)).Single();

        Assert.Equal(UpgradeMethod.Script, summary.Method);
        Assert.Equal("1.0.0", summary.LatestVersion);
    }

    [Fact]
    public async Task GetSummariesAsync_ForAPackageManagerPath_ReportsTheStoredManagerBucket_NotTheInstalledHostsOsBucket()
    {
        // The row is persisted under its manager's bucket regardless of which OS bucket the
        // installed hosts fall into (see PrepareUpgradePathScanQueryHandler). The Applications page
        // round-trips this value back to the API (e.g. the per-row instructions panel) to look the
        // item back up by (name, platform) — reporting the installed hosts' OS bucket here instead
        // of the row's real key means that round trip can never find it.
        await using var context = CreateContext();
        var host = new Host("mac-host", "SERIAL-MAC", "macOS 15.0");
        context.Hosts.Add(host);
        AddHomebrewManagedApplication(context, host.Id, "firefox", "128.0");
        context.UpgradePaths.Add(UpgradePath.Create(
            "firefox", HomebrewBucket, UpgradePathStatus.Found, "128.0", UpgradeMethod.Script,
            null, null, null, null, null, "#!/bin/bash\n..."));
        await context.SaveChangesAsync();
        var repository = new UpgradePathRepository(context);

        var summary = (await repository.GetSummariesAsync(CancellationToken.None)).Single(s => s.ApplicationName == "firefox");

        Assert.Equal(HomebrewBucket, summary.Platform);
    }

    [Fact]
    public async Task GetSummariesAsync_ForOneApplicationManagedByTwoDifferentManagers_ReportsARowPerManager()
    {
        // A Mac installing VLC from Homebrew and a PC installing it from winget are two genuinely
        // different upgrade mechanisms with two different scripts — grouping by the host's OS bucket
        // alone used to collapse them into one row, which meant one of the two hosts was shown (and
        // handed) the wrong manager's upgrade path.
        await using var context = CreateContext();
        var mac = new Host("mac-host", "SERIAL-MAC", "macOS 15.0");
        var pc = new Host("pc-1", "SERIAL-PC", "Windows 11 Pro");
        context.Hosts.AddRange(mac, pc);
        AddHomebrewManagedApplication(context, mac.Id, "vlc", "3.0.20");
        AddManagedApplication(context, pc.Id, "vlc", "3.0.20", PackageManagerCatalog.Winget);
        context.UpgradePaths.AddRange(
            UpgradePath.Create("vlc", HomebrewBucket, UpgradePathStatus.Found, "3.0.21", UpgradeMethod.Script, null, null, null, null, null, "#!/bin/bash\n..."),
            UpgradePath.Create("vlc", PlatformBucket.ForPackageManager(PackageManagerCatalog.Winget), UpgradePathStatus.Found, "3.0.21", UpgradeMethod.Script, null, null, null, null, null, "winget...\n"));
        await context.SaveChangesAsync();
        var repository = new UpgradePathRepository(context);

        var summaries = (await repository.GetSummariesAsync(CancellationToken.None)).Where(s => s.ApplicationName == "vlc").ToList();

        Assert.Equal(2, summaries.Count);
        Assert.Contains(summaries, s => s.Platform == HomebrewBucket);
        Assert.Contains(summaries, s => s.Platform == PlatformBucket.ForPackageManager(PackageManagerCatalog.Winget));

        // And each row names only the hosts that resolved to *it*. The Applications page's host
        // filter reads this rather than the application-level host list, which is keyed on the name
        // alone and so spans both — filtering by the PC used to leave the pm:Homebrew row on screen.
        Assert.Equal(new[] { "mac-host" }, summaries.Single(s => s.Platform == HomebrewBucket).HostNames);
        Assert.Equal(
            new[] { "pc-1" },
            summaries.Single(s => s.Platform == PlatformBucket.ForPackageManager(PackageManagerCatalog.Winget)).HostNames);
    }

    [Fact]
    public async Task GetInstallationPatchStatusesAsync_CountsNoInstallationAsBehind_WhenNoneHasAKnownUpgradePath()
    {
        await using var context = CreateContext();
        var host = new Host("host-1", "SERIAL-1", "macOS 15.0");
        context.Hosts.Add(host);
        context.InstalledApplications.Add(new InstalledApplication(host.Id, "NeverResearched", "1.0.0"));
        await context.SaveChangesAsync();
        var repository = new UpgradePathRepository(context);

        var result = CountUpdatesByHost(await repository.GetInstallationPatchStatusesAsync(CancellationToken.None));

        Assert.Empty(result);
    }

    [Fact]
    public async Task GetInstallationPatchStatusesAsync_CountsEachOutdatedApplicationOnceForItsHost()
    {
        await using var context = CreateContext();
        var host = new Host("host-1", "SERIAL-1", "macOS 15.0");
        context.Hosts.Add(host);
        context.InstalledApplications.AddRange(
            new InstalledApplication(host.Id, "Firefox", "128.0"),
            new InstalledApplication(host.Id, "Zoom", "6.0.0"));
        context.UpgradePaths.AddRange(
            UpgradePath.Create("Firefox", "macOS", UpgradePathStatus.Found, "129.0", UpgradeMethod.Script, null, null, null, null, null),
            UpgradePath.Create("Zoom", "macOS", UpgradePathStatus.Found, "6.1.0", UpgradeMethod.Script, null, null, null, null, null));
        await context.SaveChangesAsync();
        var repository = new UpgradePathRepository(context);

        var result = CountUpdatesByHost(await repository.GetInstallationPatchStatusesAsync(CancellationToken.None));

        Assert.Equal(2, result[host.Id]);
    }

    [Fact]
    public async Task GetInstallationPatchStatusesAsync_ExcludesAnApplicationThatIsAlreadyUpToDate()
    {
        await using var context = CreateContext();
        var host = new Host("host-1", "SERIAL-1", "macOS 15.0");
        context.Hosts.Add(host);
        context.InstalledApplications.AddRange(
            new InstalledApplication(host.Id, "Firefox", "129.0"),
            new InstalledApplication(host.Id, "Zoom", "6.0.0"));
        context.UpgradePaths.AddRange(
            UpgradePath.Create("Firefox", "macOS", UpgradePathStatus.Found, "129.0", UpgradeMethod.Script, null, null, null, null, null),
            UpgradePath.Create("Zoom", "macOS", UpgradePathStatus.Found, "6.1.0", UpgradeMethod.Script, null, null, null, null, null));
        await context.SaveChangesAsync();
        var repository = new UpgradePathRepository(context);

        var result = CountUpdatesByHost(await repository.GetInstallationPatchStatusesAsync(CancellationToken.None));

        Assert.Equal(1, result[host.Id]);
    }

    [Fact]
    public async Task GetInstallationPatchStatusesAsync_WithNoKnownLatestVersion_DoesNotCountTheApplicationAsBehind()
    {
        await using var context = CreateContext();
        var host = new Host("host-1", "SERIAL-1", "macOS 15.0");
        context.Hosts.Add(host);
        context.InstalledApplications.Add(new InstalledApplication(host.Id, "Zoom", "6.0.0"));
        context.UpgradePaths.Add(UpgradePath.Create("Zoom", "macOS", UpgradePathStatus.NotFound, null, UpgradeMethod.Unknown, null, null, null, null, null));
        await context.SaveChangesAsync();
        var repository = new UpgradePathRepository(context);

        var result = CountUpdatesByHost(await repository.GetInstallationPatchStatusesAsync(CancellationToken.None));

        Assert.Empty(result);
    }

    [Fact]
    public async Task GetInstallationPatchStatusesAsync_FallsBackToThePackageManagersEntry_WhenNoPlatformSpecificOneExists()
    {
        await using var context = CreateContext();
        var host = new Host("host-1", "SERIAL-1", "macOS 15.0");
        context.Hosts.Add(host);
        AddHomebrewManagedApplication(context, host.Id, "SomeCli", "1.0.0");
        context.UpgradePaths.Add(UpgradePath.Create(
            "SomeCli", HomebrewBucket, UpgradePathStatus.Found, "1.1.0", UpgradeMethod.Script,
            null, null, null, null, null, "#!/bin/bash\n..."));
        await context.SaveChangesAsync();
        var repository = new UpgradePathRepository(context);

        var result = CountUpdatesByHost(await repository.GetInstallationPatchStatusesAsync(CancellationToken.None));

        Assert.Equal(1, result[host.Id]);
    }

    [Fact]
    public async Task GetInstallationPatchStatusesAsync_KeepsCountsSeparateAcrossHosts()
    {
        await using var context = CreateContext();
        var hostWithUpdate = new Host("host-1", "SERIAL-1", "macOS 15.0");
        var hostUpToDate = new Host("host-2", "SERIAL-2", "macOS 15.0");
        context.Hosts.AddRange(hostWithUpdate, hostUpToDate);
        context.InstalledApplications.AddRange(
            new InstalledApplication(hostWithUpdate.Id, "Firefox", "128.0"),
            new InstalledApplication(hostUpToDate.Id, "Firefox", "129.0"));
        context.UpgradePaths.Add(UpgradePath.Create("Firefox", "macOS", UpgradePathStatus.Found, "129.0", UpgradeMethod.Script, null, null, null, null, null));
        await context.SaveChangesAsync();
        var repository = new UpgradePathRepository(context);

        var result = CountUpdatesByHost(await repository.GetInstallationPatchStatusesAsync(CancellationToken.None));

        Assert.Equal(1, result[hostWithUpdate.Id]);
        Assert.False(result.ContainsKey(hostUpToDate.Id));
    }

    /// <summary>
    /// The case that showed a Linux host at 0 app updates: Flatpak knows a rebuild is pending but
    /// prints the same version string it already has (or none at all). The manager's verdict has to
    /// carry the day over the version comparison, in every query that answers "is this behind".
    /// </summary>
    [Fact]
    public async Task ManagerVerdict_CountsAnInstallationAsBehind_WhenTheVersionComparisonWouldNot()
    {
        await using var context = CreateContext();
        var host = new Host("host-1", "SERIAL-1", "Ubuntu 24.04.1 LTS (Linux)");
        context.Hosts.Add(host);
        // Same version installed as the row knows about — a rebuild — and a second one where the
        // row has no LatestVersion at all, because the host's appstream cache had nothing to print.
        AddManagedApplication(context, host.Id, "Firefox", "126.0", PackageManagerCatalog.Flatpak, updateAvailable: true);
        AddManagedApplication(context, host.Id, "Calculator", "49.2", PackageManagerCatalog.Flatpak, updateAvailable: true);
        context.UpgradePaths.AddRange(FlatpakRow("Firefox", "126.0"), FlatpakRow("Calculator", null));
        await context.SaveChangesAsync();
        var repository = new UpgradePathRepository(context);

        var counts = CountUpdatesByHost(await repository.GetInstallationPatchStatusesAsync(CancellationToken.None));
        var statuses = await repository.GetStatusesAsync("SERIAL-1", CancellationToken.None);
        var outdated = await repository.GetOutdatedStatusesAsync(CancellationToken.None);
        var summaries = await repository.GetSummariesAsync(CancellationToken.None);

        Assert.Equal(2, counts[host.Id]);
        Assert.All(statuses.Where(s => s.ApplicationName is "Firefox" or "Calculator"), s => Assert.True(s.UpdateAvailable));
        Assert.Equal(new[] { "Calculator", "Firefox" }, outdated.Select(s => s.ApplicationName).OrderBy(n => n));
        foreach (var summary in summaries.Where(s => s.ApplicationName is "Firefox" or "Calculator"))
        {
            Assert.Equal(1, summary.UpdateAvailableHostCount);
            Assert.Equal(0, summary.UpToDateHostCount);
            Assert.Equal(new[] { "host-1" }, summary.HostNamesNeedingUpdate);
        }
    }

    /// <summary>
    /// The other direction: a fleet-wide LatestVersion can be wrong for this host (the Snap Store's
    /// first stable entry may belong to another architecture), and the host's own manager saying
    /// "nothing pending" settles it — so the agent is not told to patch, and the host is not counted.
    /// </summary>
    [Fact]
    public async Task ManagerVerdict_CountsAnInstallationAsCurrent_WhenTheVersionComparisonWouldNot()
    {
        await using var context = CreateContext();
        var host = new Host("host-1", "SERIAL-1", "Ubuntu 24.04.1 LTS (Linux)");
        context.Hosts.Add(host);
        AddManagedApplication(context, host.Id, "Firefox", "125.0", PackageManagerCatalog.Flatpak, updateAvailable: false);
        context.UpgradePaths.Add(FlatpakRow("Firefox", "126.0"));
        await context.SaveChangesAsync();
        var repository = new UpgradePathRepository(context);

        var counts = CountUpdatesByHost(await repository.GetInstallationPatchStatusesAsync(CancellationToken.None));
        var statuses = await repository.GetStatusesAsync("SERIAL-1", CancellationToken.None);
        var summary = (await repository.GetSummariesAsync(CancellationToken.None)).Single(s => s.ApplicationName == "Firefox");

        Assert.False(counts.ContainsKey(host.Id));
        Assert.False(statuses.Single(s => s.ApplicationName == "Firefox").UpdateAvailable);
        Assert.Equal(1, summary.UpToDateHostCount);
        Assert.Equal(0, summary.UpdateAvailableHostCount);
        Assert.Empty(summary.HostNamesNeedingUpdate);
    }

    /// <summary>
    /// No verdict — the listing failed, or the agent is one that never reports one — leaves the
    /// version comparison in charge exactly as before, so nothing changes for macOS and Windows.
    /// </summary>
    [Fact]
    public async Task ManagerVerdict_WhenAbsent_LeavesTheVersionComparisonToDecide()
    {
        await using var context = CreateContext();
        var host = new Host("host-1", "SERIAL-1", "Ubuntu 24.04.1 LTS (Linux)");
        context.Hosts.Add(host);
        AddManagedApplication(context, host.Id, "Behind", "125.0", PackageManagerCatalog.Flatpak);
        AddManagedApplication(context, host.Id, "Current", "126.0", PackageManagerCatalog.Flatpak);
        context.UpgradePaths.AddRange(FlatpakRow("Behind", "126.0"), FlatpakRow("Current", "126.0"));
        await context.SaveChangesAsync();
        var repository = new UpgradePathRepository(context);

        var counts = CountUpdatesByHost(await repository.GetInstallationPatchStatusesAsync(CancellationToken.None));
        var statuses = await repository.GetStatusesAsync("SERIAL-1", CancellationToken.None);

        Assert.Equal(1, counts[host.Id]);
        Assert.True(statuses.Single(s => s.ApplicationName == "Behind").UpdateAvailable);
        Assert.False(statuses.Single(s => s.ApplicationName == "Current").UpdateAvailable);
    }

    /// <summary>
    /// Two hosts, one with a verdict and one without a LatestVersion to fall back on: the unknown one
    /// counts on neither side, so the two counts no longer have to sum to the host count.
    /// </summary>
    [Fact]
    public async Task GetSummariesAsync_LeavesAnInstallationWithNoVerdictAndNoLatestVersionOnNeitherSide()
    {
        await using var context = CreateContext();
        var behind = new Host("host-a", "SERIAL-A", "Ubuntu 24.04.1 LTS (Linux)");
        var unknown = new Host("host-b", "SERIAL-B", "Ubuntu 24.04.1 LTS (Linux)");
        context.Hosts.AddRange(behind, unknown);
        AddManagedApplication(context, behind.Id, "Calculator", "49.2", PackageManagerCatalog.Flatpak, updateAvailable: true);
        AddManagedApplication(context, unknown.Id, "Calculator", "49.2", PackageManagerCatalog.Flatpak);
        context.UpgradePaths.Add(FlatpakRow("Calculator", null));
        await context.SaveChangesAsync();
        var repository = new UpgradePathRepository(context);

        var summary = (await repository.GetSummariesAsync(CancellationToken.None)).Single(s => s.ApplicationName == "Calculator");

        Assert.Equal(2, summary.HostCount);
        Assert.Equal(1, summary.UpdateAvailableHostCount);
        Assert.Equal(0, summary.UpToDateHostCount);
        Assert.Equal(new[] { "host-a" }, summary.HostNamesNeedingUpdate);
    }

    private static UpgradePath HomebrewRow(string name, string script, string? signature = null)
    {
        var row = UpgradePath.Create(name, HomebrewBucket, UpgradePathStatus.Found, "1.0", UpgradeMethod.Script, null, null, null, null, null, script, name);
        if (signature is not null)
        {
            row.SignScript(signature);
        }

        return row;
    }

    [Fact]
    public async Task GetSignedPackageManagerScriptAsync_ReturnsNull_WhenNothingInTheBucketIsSigned()
    {
        // Unsigned rows do not count, and neither does a signed row in another bucket: the answer is
        // what *this* manager's fleet has been reviewed on, or nothing.
        await using var context = CreateContext();
        context.UpgradePaths.Add(HomebrewRow("firefox", "#!/bin/bash\n# unsigned\n"));
        var aiRow = UpgradePath.Create("Firefox", PlatformBucket.MacOs, UpgradePathStatus.Found, "1.0", UpgradeMethod.Script, null, null, null, null, null, "#!/bin/bash\n# ai\n");
        aiRow.SignScript("signed:ai");
        context.UpgradePaths.Add(aiRow);
        await context.SaveChangesAsync();

        var result = await new UpgradePathRepository(context).GetSignedPackageManagerScriptAsync(HomebrewBucket, CancellationToken.None);

        Assert.Null(result);
    }

    [Fact]
    public async Task GetSignedPackageManagerScriptAsync_ReturnsTheSignedScriptAndItsSignature()
    {
        await using var context = CreateContext();
        context.UpgradePaths.Add(HomebrewRow("firefox", "#!/bin/bash\n# reviewed\n", "signed:reviewed"));
        context.UpgradePaths.Add(HomebrewRow("slack", "#!/bin/bash\n# reviewed\n", "signed:reviewed"));
        context.UpgradePaths.Add(HomebrewRow("zoom", "#!/bin/bash\n# newer, unsigned\n"));
        await context.SaveChangesAsync();

        var result = await new UpgradePathRepository(context).GetSignedPackageManagerScriptAsync(HomebrewBucket, CancellationToken.None);

        Assert.Equal(new PackageManagerBucketScript("#!/bin/bash\n# reviewed\n", "signed:reviewed"), result);
    }

    [Fact]
    public async Task GetSignedPackageManagerScriptAsync_WhenTwoTextsAreSigned_ReturnsTheOneOnMoreRows()
    {
        // Only reachable by a human pasting and then signing a different script on one row. The
        // fleet mostly runs the other text, so that is what a new row joins.
        await using var context = CreateContext();
        context.UpgradePaths.Add(HomebrewRow("firefox", "#!/bin/bash\n# majority\n", "signed:majority"));
        context.UpgradePaths.Add(HomebrewRow("slack", "#!/bin/bash\n# majority\n", "signed:majority"));
        context.UpgradePaths.Add(HomebrewRow("odd-one-out", "#!/bin/bash\n# hand-edited\n", "signed:hand-edited"));
        await context.SaveChangesAsync();

        var result = await new UpgradePathRepository(context).GetSignedPackageManagerScriptAsync(HomebrewBucket, CancellationToken.None);

        Assert.Equal("#!/bin/bash\n# majority\n", result!.Script);
        Assert.Equal("signed:majority", result.Signature);
    }
    /// <summary>
    /// The Google Cloud SDK case (IP-1152): a winget package whose uninstall entry has no DisplayVersion is listed as
    /// "Unknown" with 595.0.0 in the Available column, so winget's own verdict says an update is pending, and says it
    /// again after every install. The host's ApplicationPatched event is what settles it.
    /// </summary>
    private static Host UnknownVersionWingetHost(ApplicationDbContext context, string latest)
    {
        var host = new Host("server-1", "SERIAL-1", "Microsoft Windows Server 2022");
        context.Hosts.Add(host);
        AddManagedApplication(context, host.Id, "Google Cloud SDK", "Unknown", PackageManagerCatalog.Winget, updateAvailable: true);
        context.UpgradePaths.Add(UpgradePath.Create(
            "Google Cloud SDK", PlatformBucket.ForPackageManager(PackageManagerCatalog.Winget), UpgradePathStatus.Found, latest,
            UpgradeMethod.Script, null, null, null, null, null, "winget...\n"));
        return host;
    }

    [Fact]
    public async Task GetStatusesAsync_UnknownInstalledVersion_IsOfferedBeforeKintsugiHasInstalledIt()
    {
        await using var context = CreateContext();
        UnknownVersionWingetHost(context, "595.0.0");
        await context.SaveChangesAsync();

        var result = await new UpgradePathRepository(context).GetStatusesAsync("SERIAL-1", CancellationToken.None);

        Assert.True(result.Single(s => s.ApplicationName == "Google Cloud SDK").UpdateAvailable);
    }

    [Fact]
    public async Task GetStatusesAsync_UnknownInstalledVersion_IsNotOfferedAgainAfterASuccessfulInstall()
    {
        await using var context = CreateContext();
        var host = UnknownVersionWingetHost(context, "595.0.0");
        context.HostEvents.Add(HostEvent.Record(
            host.Id, HostEventKind.ApplicationPatched, "Google Cloud SDK", DateTimeOffset.UtcNow.AddHours(-1), fromVersion: "Unknown", toVersion: "595.0.0"));
        await context.SaveChangesAsync();

        var result = await new UpgradePathRepository(context).GetStatusesAsync("SERIAL-1", CancellationToken.None);

        var row = result.Single(s => s.ApplicationName == "Google Cloud SDK");
        Assert.False(row.UpdateAvailable);
        // Still on the work list and still reading Unknown: settled, not hidden.
        Assert.Equal("Unknown", row.InstalledVersion);
    }

    [Fact]
    public async Task GetStatusesAsync_UnknownInstalledVersion_IsStillOfferedAGenuinelyNewerRelease()
    {
        await using var context = CreateContext();
        var host = UnknownVersionWingetHost(context, "596.0.0");
        context.HostEvents.Add(HostEvent.Record(
            host.Id, HostEventKind.ApplicationPatched, "Google Cloud SDK", DateTimeOffset.UtcNow.AddDays(-2), fromVersion: "Unknown", toVersion: "595.0.0"));
        await context.SaveChangesAsync();

        var result = await new UpgradePathRepository(context).GetStatusesAsync("SERIAL-1", CancellationToken.None);

        Assert.True(result.Single(s => s.ApplicationName == "Google Cloud SDK").UpdateAvailable);
    }

    [Fact]
    public async Task GetStatusesAsync_UnknownInstalledVersion_IsJudgedByTheNewestInstall_OnThisHostOnly()
    {
        await using var context = CreateContext();
        var host = UnknownVersionWingetHost(context, "596.0.0");
        var other = new Host("server-2", "SERIAL-2", "Microsoft Windows Server 2022");
        context.Hosts.Add(other);
        context.HostEvents.AddRange(
            HostEvent.Record(host.Id, HostEventKind.ApplicationPatched, "Google Cloud SDK", DateTimeOffset.UtcNow.AddDays(-3), toVersion: "596.0.0"),
            // The newest event is the latest word: a removal since then means nothing Kintsugi installed is there now.
            HostEvent.Record(host.Id, HostEventKind.ApplicationPatched, "Google Cloud SDK", DateTimeOffset.UtcNow.AddDays(-1), toVersion: "removed"),
            // Another host's install says nothing about this one.
            HostEvent.Record(other.Id, HostEventKind.ApplicationPatched, "Google Cloud SDK", DateTimeOffset.UtcNow, toVersion: "596.0.0"));
        await context.SaveChangesAsync();

        var result = await new UpgradePathRepository(context).GetStatusesAsync("SERIAL-1", CancellationToken.None);

        Assert.True(result.Single(s => s.ApplicationName == "Google Cloud SDK").UpdateAvailable);
    }

    [Fact]
    public async Task GetStatusesAsync_AReadableInstalledVersion_IsNotSettledByAnEarlierInstall()
    {
        await using var context = CreateContext();
        var host = new Host("host-1", "SERIAL-1", "macOS 15.0");
        context.Hosts.Add(host);
        context.InstalledApplications.Add(new InstalledApplication(host.Id, "Firefox", "128.0"));
        context.UpgradePaths.Add(UpgradePath.Create("Firefox", "macOS", UpgradePathStatus.Found, "129.0", UpgradeMethod.Script, null, null, null, null, null));
        context.HostEvents.Add(HostEvent.Record(host.Id, HostEventKind.ApplicationPatched, "Firefox", DateTimeOffset.UtcNow, toVersion: "129.0"));
        await context.SaveChangesAsync();

        var result = await new UpgradePathRepository(context).GetStatusesAsync("SERIAL-1", CancellationToken.None);

        Assert.True(result.Single().UpdateAvailable);
    }
}
