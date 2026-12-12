using Kintsugi.Application.Hosts;
using Kintsugi.Application.SnipeIt;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Tests.Application.SnipeIt;

/// <summary>The NinjaOne script's model-name, manufacturer and chassis rules, ported (IP-1136). Snipe already holds models
/// named this way, so a change here renames models across the fleet.</summary>
public class SnipeItModelNameTests
{
    private const long GiB = 1024L * 1024 * 1024;

    [Theory]
    [InlineData("HP ProBook 440 G9", "12th Gen Intel(R) Core(TM) i5-1235U", 16L * GiB, 512_110_190_592L, "HP ProBook 440 G9 i5/16/512")]
    // 15.7 GiB of usable RAM rounds up to 16; a "1 TB" disk is 931 GiB and rounds up to 1000.
    [InlineData("Latitude 5440", "13th Gen Intel(R) Core(TM) i7-1365U", 16_856_084_480L, 1_000_204_886_016L, "Latitude 5440 i7/16/1000")]
    [InlineData("Surface Laptop 7", "Intel(R) Core(TM) Ultra 7 165U", 32L * GiB, 256_060_514_304L, "Surface Laptop 7 U165U/32/256")]
    [InlineData("Surface Pro X", "Microsoft SQ2 @ 3.15 GHz", 16L * GiB, 256_060_514_304L, "Surface Pro X SQ2/16/256")]
    [InlineData("ThinkPad T14", "AMD Ryzen 5 PRO 7540U w/ Radeon 740M Graphics", 12L * GiB, 512_110_190_592L, "ThinkPad T14 Ryzen5/12/512")]
    [InlineData("Some Box", "Intel(R) Celeron(R) N4020", 6L * GiB, 60L * GiB, "Some Box CPU/6/64")]
    // Past the largest common size, the closest one.
    [InlineData("Workstation", "Intel(R) Xeon(R) W-2245", 512L * GiB, 16_000L * GiB, "Workstation CPU/256/8000")]
    public void TheModelName_IsTheScripts(string model, string cpu, long ram, long disk, string expected) =>
        Assert.Equal(expected, SnipeItModelName.Format(model, cpu, ram, disk));

    [Theory]
    [InlineData("Virtual Machine")]
    [InlineData("VMware Virtual Platform")]
    [InlineData("Parallels ARM Virtual Machine")]
    [InlineData("  ")]
    [InlineData(null)]
    public void AVirtualMachineOrNoModel_HasNoModelName(string? model) =>
        Assert.Null(SnipeItModelName.Format(model, "Intel(R) Core(TM) i5-1235U", 16L * GiB, 256L * GiB));

    [Fact]
    public void AnUnknownPart_GivesNoModelName_RatherThanTheScriptsNA()
    {
        Assert.Null(SnipeItModelName.Format("HP ProBook 440 G9", "Intel(R) Core(TM) i5-1235U", 16L * GiB, null));
        Assert.Null(SnipeItModelName.Format("HP ProBook 440 G9", null, 16L * GiB, 256L * GiB));
        Assert.Null(SnipeItModelName.Format("HP ProBook 440 G9", "Intel(R) Core(TM) i5-1235U", null, 256L * GiB));
    }

    [Theory]
    [InlineData("HP Inc.", "HP")]
    [InlineData("Hewlett-Packard", "HP")]
    [InlineData("Dell Inc.", "Dell")]
    [InlineData("LENOVO", "Lenovo")]
    [InlineData("Microsoft Corporation", "Microsoft")]
    [InlineData("Example Maker Ltd", "Example Maker Ltd")]
    public void TheManufacturer_IsTheScriptsShortName(string wmi, string expected) =>
        Assert.Equal(expected, SnipeItModelName.Manufacturer(wmi));

    [Theory]
    [InlineData("Surface Pro 9", true, SnipeItChassis.Tablet)]
    [InlineData("surface pro 10 for business", null, SnipeItChassis.Tablet)]
    [InlineData("HP ProBook 440 G9", true, SnipeItChassis.Laptop)]
    [InlineData("HP Elite Mini 800 G9", false, SnipeItChassis.Desktop)]
    [InlineData("HP Elite Mini 800 G9", null, null)]
    public void TheChassis_IsATabletPattern_ElseTheBattery(string model, bool? battery, SnipeItChassis? expected) =>
        Assert.Equal(expected, SnipeItModelName.Chassis(
            new HardwareMachine(null, model, null, null, null, battery, null, null), SnipeItSettings.DefaultTabletPatterns));

    [Fact]
    public void TheTabletPatterns_AreTheSettings_NotFixed() =>
        Assert.Equal(SnipeItChassis.Tablet, SnipeItModelName.Chassis(
            new HardwareMachine(null, "Example Slate 3", null, null, null, true, null, null), ["Example Slate"]));
}
