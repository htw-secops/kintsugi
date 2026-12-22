using Kintsugi.Application.Vulnerabilities;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Tests.Application.Vulnerabilities;

public class KernelPackagesTests
{
    [Theory]
    [InlineData("6.8.0-138.150~22.04.1", "6.8.0-138")]
    [InlineData("6.8.0-138.150", "6.8.0-138")]
    [InlineData("6.8.0-138-generic", "6.8.0-138")]
    [InlineData("6.8.0.138.150", "6.8.0-138")]
    [InlineData("5.15.0-1056-aws", "5.15.0-1056")]
    [InlineData("3.0.2-0ubuntu1.15", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void TheAbiComesOutOfAVersionOrARelease(string? input, string? expected) => Assert.Equal(expected, KernelPackages.Abi(input));

    [Theory]
    [InlineData("linux", true)]
    [InlineData("linux-hwe-6.8", true)]
    [InlineData("linux-oem-24.04", true)]
    [InlineData("linux-signed-hwe-6.8", true)]
    [InlineData("linux-meta-hwe-6.8", true)]
    [InlineData("linux-image-6.8.0-138-generic", true)]
    [InlineData("linux-modules-6.8.0-138-generic", true)]
    [InlineData("linux-headers-6.8.0-138", true)]
    [InlineData("linux-firmware", false)]
    [InlineData("linux-base", false)]
    [InlineData("openssl", false)]
    [InlineData(null, false)]
    public void OnlyKernelPackagesAreKernelPackages(string? name, bool expected) => Assert.Equal(expected, KernelPackages.IsKernelPackage(name));

    [Theory]
    [InlineData("linux", "6.8.0-138.150", "6.8.0-138-generic", false)]
    [InlineData("linux", "6.8.0-100.100", "6.8.0-138-generic", true)]
    [InlineData("linux-meta", "6.8.0.100.100", "6.8.0-138-generic", true)]
    [InlineData("linux", "6.8.0-100.100", null, false)]
    [InlineData("linux", "6.8.0-100.100", "", false)]
    [InlineData("linux", "weird", "6.8.0-138-generic", false)]
    [InlineData("linux-firmware", "20240318.git", "6.8.0-138-generic", false)]
    public void OnlyACertainDifferenceIsNotRunning(string name, string version, string? running, bool expected) =>
        Assert.Equal(expected, KernelPackages.IsInstalledNotRunning(name, version, running));

    [Fact]
    public void ADebianSourceVersionNeverShowsTheRunningKernelSoNothingIsHidden()
    {
        // Debian 12: source `linux` 6.1.119-1, running 6.1.0-28-amd64.
        Assert.False(KernelPackages.IsHidden("linux", "6.1.119-1", "6.1.0-28-amd64", ["6.1.119-1"]));
        Assert.False(KernelPackages.IsHidden("linux", "6.1.0-20.1", "6.1.0-28-amd64", ["6.1.0-20.1"]), "no package shows the running ABI");
        Assert.True(KernelPackages.IsHidden("linux", "6.1.0-20.1", "6.1.0-28-amd64", ["6.1.0-20.1", "6.1.0-28.1"]));
        Assert.False(KernelPackages.IsHidden("linux", "6.1.0-20.1", null, ["6.1.0-28.1"]));
    }

    [Fact]
    public void TheHostKeepsTheRunningKernelWhenACheckInSaysNothing()
    {
        var host = new Host("pc", "SERIAL");
        host.RecordRunningKernel("6.8.0-138-generic");
        host.RecordRunningKernel(null);
        host.RecordRunningKernel("  ");
        host.RecordRunningKernel(new string('x', Host.MaxRunningKernelLength + 1));
        Assert.Equal("6.8.0-138-generic", host.RunningKernel);
        host.RecordRunningKernel(" 6.8.0-140-generic ");
        Assert.Equal("6.8.0-140-generic", host.RunningKernel);
    }
}
