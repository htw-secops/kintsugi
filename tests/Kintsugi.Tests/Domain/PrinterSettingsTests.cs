using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Exceptions;

namespace Kintsugi.Tests.Domain;

/// <summary>Documentation ranges only (RFC 5737): the repository is public, and HTW's real addresses go in through the UI.</summary>
public class PrinterSettingsTests
{
    [Fact]
    public void NoAddresses_AdmitsEveryPc_SoDeployingChangesNothing()
    {
        var settings = PrinterSettings.Create([]);

        Assert.True(settings.Admits("198.51.100.200"));
        Assert.True(settings.Admits(null));
    }

    [Fact]
    public void WithAddresses_OnlyAPcCheckingInFromOneIsAdmitted()
    {
        var settings = PrinterSettings.Create(["203.0.113.7", "192.0.2.0/28", " "]);

        Assert.Equal(["203.0.113.7/32", "192.0.2.0/28"], settings.OfficePublicAddresses);
        Assert.True(settings.Admits("203.0.113.7"));
        Assert.True(settings.Admits("192.0.2.14"));
        Assert.True(settings.Admits("::ffff:203.0.113.7"));
        Assert.False(settings.Admits("192.0.2.16"));
        Assert.False(settings.Admits(null));
        Assert.False(settings.Admits("not an address"));
    }

    [Fact]
    public void AnythingButAnAddressOrNetwork_IsRefused()
    {
        Assert.Throws<DomainException>(() => PrinterSettings.Create(["203.0.113.7", "office"]));
        Assert.Throws<DomainException>(() => PrinterSettings.Create(Enumerable.Range(1, 51).Select(i => $"203.0.113.{i}")));
    }
}
