using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Exceptions;

namespace Kintsugi.Tests.Domain;

public class FalconSettingsUrlTests
{
    [Theory]
    [InlineData("https://api.crowdstrike.com")]
    [InlineData("https://api.us-2.crowdstrike.com/")]
    [InlineData("https://api.eu-1.crowdstrike.com")]
    [InlineData("https://api.laggar.gcw.crowdstrike.com")]
    public void CrowdStrikesOwnApiHostsAreAccepted(string url) =>
        FalconSettings.Create(false, "id", "secret", url, null);

    [Theory]
    [InlineData("https://evil.example.com")]
    [InlineData("https://api.crowdstrike.com.evil.example.com")]
    [InlineData("https://evilcrowdstrike.com")]
    [InlineData("https://www.crowdstrike.com")]
    [InlineData("http://api.crowdstrike.com")]
    public void AnyOtherAddressIsRefused(string url) =>
        Assert.Throws<DomainException>(() => FalconSettings.Create(false, "id", "secret", url, null));
}
