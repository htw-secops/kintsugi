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
    [InlineData("not-affected", true)]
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
}
