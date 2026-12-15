using Moq;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.PatchFailures;
using Kintsugi.Application.UpgradePaths;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Tests.Application.PatchFailures;

/// <summary>
/// IP-1212: the Visual C++ 2005 x64 SP1 install (8.0.61000) leaves the RTM entry (8.0.50727.42) beside it under the same
/// name, so the lower one was "patched" and offered again every day. Only the highest version of a name is judged.
/// </summary>
public class SameNameLowerEntryTests
{
    private const string Name = "Microsoft Visual C++ 2005 Redistributable (x64)";
    private static readonly Guid Parent = Guid.NewGuid();
    private static readonly DateTimeOffset Now = new(2026, 12, 15, 5, 0, 0, TimeSpan.Zero);

    private static InstallationRules.Installation Row(string name, string version, bool perUserOnly = false) =>
        new(name, version, "Microsoft.VCRedist.2005.x64", Parent, null, perUserOnly);

    [Fact]
    public void TheRtmEntry_BesideTheLatest_IsNotServed_AndTheLatestIsCurrent()
    {
        var rtm = Row(Name, "8.0.50727.42");
        var sp1 = Row(Name, "8.0.61000");
        var host = new[] { rtm, sp1 };

        Assert.True(InstallationRules.IsSuperseded(rtm, host, "8.0.61000"));
        Assert.False(InstallationRules.IsSuperseded(sp1, host, "8.0.61000"));
    }

    [Fact]
    public void WhenTheHigherEntryIsStillBehindTheLatest_OnlyTheHigherOneIsServed()
    {
        var rtm = Row(Name, "8.0.50727.42");
        var middle = Row(Name, "8.0.50727.4053");
        var host = new[] { rtm, middle };

        Assert.True(InstallationRules.IsSuperseded(rtm, host, "8.0.61000"));
        Assert.False(InstallationRules.IsSuperseded(middle, host, "8.0.61000"));
    }

    [Fact]
    public void OneEntry_IsUnchanged()
    {
        var only = Row(Name, "8.0.50727.42");
        Assert.False(InstallationRules.IsSuperseded(only, [only], "8.0.61000"));
    }

    [Fact]
    public void TwoDifferentNames_AreBothJudged()
    {
        var x64 = Row(Name, "8.0.50727.42");
        var x86 = Row("Microsoft Visual C++ 2005 Redistributable", "8.0.61001") with { Identifier = "Microsoft.VCRedist.2005.x86" };
        var host = new[] { x64, x86 };

        Assert.False(InstallationRules.IsSuperseded(x64, host, "8.0.61000"));
        Assert.False(InstallationRules.IsSuperseded(x86, host, "8.0.61001"));
    }

    [Fact]
    public void ThePerUserOnlyOrUnreadableHigherEntry_ProvesNothing()
    {
        var rtm = Row(Name, "8.0.50727.42");
        Assert.False(InstallationRules.IsLowerEntryOfSameName(rtm, [rtm, Row(Name, "8.0.61000", perUserOnly: true)]));
        Assert.False(InstallationRules.IsLowerEntryOfSameName(rtm, [rtm, Row(Name, "Unknown")]));
    }

    [Fact]
    public async Task AFailureOnTheLowerEntry_ClosesTheWayAStaleRegistrationDoes()
    {
        var hostId = Guid.NewGuid();
        var failures = new Mock<IPatchFailureRepository>();
        var installed = new Mock<IInstalledApplicationRepository>();
        var paths = new Mock<IUpgradePathRepository>();
        paths.Setup(r => r.GetAllForApplicationAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var reconciler = new PatchFailureReconciler(failures.Object, installed.Object, paths.Object, Mock.Of<ISoftwareTitleRepository>(), Mock.Of<IHostRepository>());
        var winget = new InstalledApplication(hostId, "winget", "1.29.380", "winget");
        InstalledApplication Under(string version)
        {
            var app = new InstalledApplication(hostId, Name, version, "Microsoft.VCRedist.2005.x64");
            app.SetParent(winget.Id);
            return app;
        }

        var failure = PatchFailure.Open(hostId, Name, "pm:winget", "8.0.50727.42", "8.0.61000", "exited successfully, but the application is still at version 8.0.50727.42", Now.AddDays(-2));
        await reconciler.ReconcileAsync([failure], [winget, Under("8.0.50727.42"), Under("8.0.61000")], Now, CancellationToken.None);

        Assert.Equal(PatchFailureResolution.FalsePositiveAutoResolved, failure.Resolution);
    }
}
