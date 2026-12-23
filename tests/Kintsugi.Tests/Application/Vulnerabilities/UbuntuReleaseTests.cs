using Kintsugi.Application.Vulnerabilities;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Tests.Application.Vulnerabilities;

public class UbuntuReleaseTests
{
    [Theory]
    [InlineData("ubuntu", "20.04", "focal")]
    [InlineData("ubuntu", "22.04", "jammy")]
    [InlineData("ubuntu", "24.04", "noble")]
    [InlineData("ubuntu", "26.04", "resolute")]
    [InlineData("pop", "22.04", "jammy")]
    [InlineData("pop", "24.04", "noble")]
    [InlineData("POP", "22.04", "jammy")]
    public void CodenameFor_MapsUbuntuAndPopByVersion(string id, string version, string expected) =>
        Assert.Equal(expected, UbuntuRelease.CodenameFor(id, version));

    [Theory]
    [InlineData("debian", "12")]
    [InlineData("ubuntu", "23.10")]
    [InlineData("ubuntu", null)]
    [InlineData(null, "22.04")]
    public void CodenameFor_GivesNothingForAnythingElse_SoNoVerdictIsGuessed(string? id, string? version) =>
        Assert.Null(UbuntuRelease.CodenameFor(id, version));

    [Theory]
    [InlineData("deferred", true)]
    [InlineData("ignored", true)]
    [InlineData("not-affected", false)]
    [InlineData("needed", false)]
    [InlineData("released", false)]
    public void NoVendorFix_IsTrueForTheStatusesThatMeanNoFixIsComing(string status, bool expected) =>
        Assert.Equal(expected, UbuntuRelease.NoVendorFix(status));

    [Theory]
    [InlineData("deferred", null, "Ubuntu: no fix released (deferred)")]
    [InlineData("ignored", null, "Ubuntu: no fix released (ignored)")]
    [InlineData("needed", null, "Ubuntu: no fix released (needed)")]
    [InlineData("not-affected", null, "Ubuntu: not affected")]
    [InlineData("released", "1.2-3ubuntu1", "Ubuntu: fixed in 1.2-3ubuntu1")]
    public void Describe_UsesTheCardsWording(string status, string? version, string expected) =>
        Assert.Equal(expected, UbuntuRelease.Describe(status, version));

    internal static byte[] Fixture()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Kintsugi.sln")))
            directory = directory.Parent;
        return File.ReadAllBytes(Path.Combine(
            directory!.FullName, "tests", "Kintsugi.Tests", "Infrastructure", "Fixtures", "ubuntu-cve-2024-9680.json"));
    }

    private static DistroCveStatus Esm(string release, string package = "mozjs91") =>
        DistroCveStatus.Create("CVE-2024-9680", "ubuntu", release, package, "released", "1.0+esm1", DateTimeOffset.UtcNow, "esm-infra");

    private static DistroCveStatus Row(string release, string status, string package = "mozjs91") =>
        DistroCveStatus.Create("CVE-2024-9680", "ubuntu", release, package, status, null, DateTimeOffset.UtcNow);

    [Fact]
    public void UpgradeThatClears_NamesTheNearestLaterLts_WhenThisReleaseWillNotBeFixed()
    {
        var result = UbuntuRelease.UpgradeThatClears("jammy", [Row("jammy", "ignored"), Row("noble", "not-affected", "firefox")]);

        Assert.Equal(("24.04", "noble", "not-affected"), result);
    }

    [Fact]
    public void UpgradeThatClears_SkipsAReleaseThatIsStillBroken_AndFindsTheNext()
    {
        var result = UbuntuRelease.UpgradeThatClears(
            "jammy", [Row("jammy", "deferred"), Row("noble", "deferred"), Row("resolute", "released")]);

        Assert.Equal("26.04", result?.Version);
    }

    [Theory]
    [InlineData("needed")]
    [InlineData("released")]
    public void UpgradeThatClears_IsNothing_WhenThisReleaseWillGetOrHasTheFix(string hostStatus) =>
        Assert.Null(UbuntuRelease.UpgradeThatClears("jammy", [Row("jammy", hostStatus), Row("noble", "released")]));

    [Fact]
    public void UpgradeThatClears_IsNothing_WhenNoLaterReleaseClearsIt() =>
        Assert.Null(UbuntuRelease.UpgradeThatClears("jammy", [Row("jammy", "ignored"), Row("noble", "ignored")]));

    [Fact]
    public void UpgradeThatClears_IsNothing_ForTheNewestRelease() =>
        Assert.Null(UbuntuRelease.UpgradeThatClears("resolute", [Row("resolute", "ignored")]));

    [Fact]
    public void UpgradeThatClears_IgnoresALaterRowForAPackageAlreadyNotAffectedOnThisRelease() =>
        // firefox is not-affected on jammy too, so its noble row says nothing about the package the host is stuck on.
        Assert.Null(UbuntuRelease.UpgradeThatClears(
            "jammy", [Row("jammy", "ignored"), Row("jammy", "not-affected", "firefox"), Row("noble", "not-affected", "firefox")]));

    [Fact]
    public void UpgradeThatClears_DoesNotFire_WhenAnyPackageOnTheLaterReleaseIsIgnoredDeferredOrNeeded()
    {
        foreach (var blocker in new[] { "ignored", "deferred", "needed", "needs-triage", "pending" })
            Assert.Null(UbuntuRelease.UpgradeThatClears(
                "jammy", [Row("jammy", "ignored"), Row("noble", "released", "foo"), Row("noble", blocker, "mozjs115")]));
    }

    [Fact]
    public void UpgradeThatClears_IsNothingForTheSavedRealCve20249680()
    {
        var rows = Kintsugi.Infrastructure.Vulnerabilities.UbuntuCveClient.Parse(Fixture())
            .Select(r => DistroCveStatus.Create("CVE-2024-9680", "ubuntu", r.Release, r.SourcePackage, r.Status, r.FixedVersion, DateTimeOffset.UtcNow))
            .ToList();

        Assert.Null(UbuntuRelease.UpgradeThatClears("jammy", rows));
    }

    [Theory]
    [InlineData("esm-infra", true)]
    [InlineData("esm-apps", true)]
    [InlineData("ESM-Infra", true)]
    [InlineData("security", false)]
    [InlineData("updates", false)]
    [InlineData(null, false)]
    public void AnEsmPocketIsOneWhoseNameStartsWithEsm(string? pocket, bool expected) =>
        Assert.Equal(expected, DistroCveStatus.Create("CVE-1", "ubuntu", "jammy", "p", "released", "1", DateTimeOffset.UtcNow, pocket).IsEsm);

    [Fact]
    public void Describe_SaysPlainlyThatAnEsmOnlyFixNeedsUbuntuPro() =>
        Assert.Equal(
            "Ubuntu: fixed in 1.0+esm1 through Ubuntu Pro (ESM) only: a patch run clears it only on a device attached to Ubuntu Pro",
            UbuntuRelease.Describe("released", "1.0+esm1", esm: true));

    [Fact]
    public void AFixReleasedOnlyInEsmOnALaterRelease_IsNotALaterReleaseFixingTheCve() =>
        Assert.Null(UbuntuRelease.UpgradeThatClears("jammy", [Row("jammy", "ignored", "foo"), Esm("noble", "foo")]));

    [Fact]
    public void ANormalFixOnALaterRelease_StillCounts_EvenBesideAnEsmOne() =>
        Assert.Equal("24.04", UbuntuRelease.UpgradeThatClears("jammy", [Row("jammy", "ignored", "foo"), Esm("noble", "bar"), Row("noble", "released", "foo")])?.Version);
}
