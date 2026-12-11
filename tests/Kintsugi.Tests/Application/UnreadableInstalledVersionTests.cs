using Kintsugi.Application.UpgradePaths;

namespace Kintsugi.Tests.Application;

/// <summary>
/// An application whose installed version cannot be read (no DisplayVersion in its uninstall entry, so winget says
/// "Unknown" and the agent's own fallback says "unknown") was offered its latest version at every check-in, installed,
/// and offered it again, because nothing about the reading changes after an install (IP-1152). These pin the rule
/// that settles it: <see cref="InstallationRules.UpdateAvailableSinceKintsugiInstall"/>.
/// </summary>
public class UnreadableInstalledVersionTests
{
    [Theory]
    [InlineData("Unknown")]
    [InlineData("unknown")]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData(null)]
    public void IsReadable_IsFalse_ForWhatAnAgentReportsWhenItCannotReadAVersion(string? version)
    {
        Assert.False(VersionComparer.IsReadable(version));
    }

    [Theory]
    [InlineData("595.0.0")]
    [InlineData("1")]
    [InlineData("2024.1 (build 5)")]
    [InlineData("v1.2")]
    public void IsReadable_IsTrue_ForAnythingHoldingAVersionNumber(string version)
    {
        Assert.True(VersionComparer.IsReadable(version));
    }

    [Theory]
    [InlineData("Unknown")]
    [InlineData("unknown")]
    public void AnUnknownVersionKintsugiInstalledTheLatestOf_IsNotOfferedAgain(string installed)
    {
        Assert.False(InstallationRules.UpdateAvailableSinceKintsugiInstall(installed, "595.0.0", "595.0.0"));
    }

    [Fact]
    public void AnUnknownVersion_IsStillOfferedAGenuinelyNewerRelease()
    {
        Assert.True(InstallationRules.UpdateAvailableSinceKintsugiInstall("Unknown", "596.0.0", "595.0.0"));
    }

    [Fact]
    public void AnUnknownVersion_IsNotOfferedAnOlderLatest()
    {
        // The catalogue moving backwards (a pulled release) must not reinstall an older copy over the newer one.
        Assert.False(InstallationRules.UpdateAvailableSinceKintsugiInstall("Unknown", "594.0.0", "595.0.0"));
    }

    [Fact]
    public void AnUnknownVersionKintsugiNeverInstalled_KeepsTheUsualVerdict()
    {
        // Nothing is known, so it is installed once as before rather than hidden.
        Assert.Null(InstallationRules.UpdateAvailableSinceKintsugiInstall("Unknown", "595.0.0", null));
    }

    [Theory]
    [InlineData("removed")]
    [InlineData("installed")]
    public void AnInstallThatReportedNoVersion_SettlesNothing(string reported)
    {
        Assert.Null(InstallationRules.UpdateAvailableSinceKintsugiInstall("Unknown", "595.0.0", reported));
    }

    [Fact]
    public void AReadableInstalledVersion_IsNeverSecondGuessed()
    {
        // The inventory can say, so it decides: an older copy put back by hand is offered the update again.
        Assert.Null(InstallationRules.UpdateAvailableSinceKintsugiInstall("590.0.0", "595.0.0", "595.0.0"));
    }

    [Fact]
    public void WithNoLatestVersion_NothingIsOffered()
    {
        Assert.False(InstallationRules.UpdateAvailableSinceKintsugiInstall("Unknown", null, "595.0.0"));
    }
}
