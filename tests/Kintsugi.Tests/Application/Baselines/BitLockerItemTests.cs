using System.Text.RegularExpressions;
using Kintsugi.Application.Baselines;
using static Kintsugi.Tests.Application.Baselines.BaselineTestData;

namespace Kintsugi.Tests.Application.Baselines;

/// <summary>The <c>bitlocker</c> item's rules (IP-1159): it names a policy, how long an indefinite suspension may last and
/// the encryption method, and nothing about what the agent reads or does, which is fixed in <c>bitlocker.rs</c>.</summary>
public class BitLockerItemTests
{
    private static bool Valid(BaselineItem item) => new BaselineItemValidator().Validate(item).IsValid;

    [Theory]
    [InlineData("audit", "suspendedDays=3;encryptionMethod=xts-aes-128")]
    [InlineData("enforce", "suspendedDays=1;encryptionMethod=xts-aes-128")]
    [InlineData("enforce", "suspendedDays=30;encryptionMethod=xts-aes-256")]
    [InlineData("audit", "suspendedDays=14;encryptionMethod=xts-aes-256")]
    public void AValidItem_IsAccepted(string mode, string data)
    {
        Assert.True(Valid(BitLocker(data, mode)));
        Assert.True(new BaselineItemsValidator().Validate(new[] { BitLocker(data, mode), GoogleMdm(), Setting("copilot.off"), Fact("edition") }).IsValid);
    }

    [Fact]
    public void TheDefaults_AreThreeDaysAndXtsAes128()
    {
        Assert.Equal("suspendedDays=3;encryptionMethod=xts-aes-128", BaselineItemRules.BitLockerDefaultData);
        Assert.Equal((3, "xts-aes-128"), BaselineItemRules.ParseBitLockerData(BaselineItemRules.BitLockerDefaultData));
        Assert.Equal(BaselineItemRules.BitLockerDefaultData, BaselineItemRules.BitLockerData(3, "xts-aes-128"));
    }

    public static IEnumerable<object[]> Broken() => new[]
    {
        new object[] { "user scope", BitLocker() with { Scope = "user", Hive = "HKCU" } },
        new object[] { "HKCU", BitLocker() with { Hive = "HKCU" } },
        new object[] { "another path", BitLocker() with { Path = @"SOFTWARE\Microsoft\Enrollments" } },
        new object[] { "path in other case", BitLocker() with { Path = @"software\policies\microsoft\fve" } },
        new object[] { "a value name", BitLocker() with { ValueName = "EncryptionMethodWithXtsOs" } },
        new object[] { "a value type", BitLocker() with { ValueType = "dword" } },
        new object[] { "a secret", BitLocker() with { Secret = "BITLOCKER" } },
        new object[] { "a signature name", BitLocker() with { SignatureName = "Example" } },
        new object[] { "no mode", BitLocker() with { Mode = null } },
        new object[] { "another mode", BitLocker() with { Mode = "decrypt" } },
    };

    [Theory]
    [MemberData(nameof(Broken))]
    public void AnythingElse_IsRefused(string why, BaselineItem item) => Assert.False(Valid(item), why);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("3")]
    [InlineData("suspendedDays=0;encryptionMethod=xts-aes-128")]
    [InlineData("suspendedDays=31;encryptionMethod=xts-aes-128")]
    [InlineData("suspendedDays=03;encryptionMethod=xts-aes-128")]
    [InlineData("suspendedDays=+3;encryptionMethod=xts-aes-128")]
    [InlineData("suspendedDays=3.0;encryptionMethod=xts-aes-128")]
    [InlineData("suspendedDays=3")]
    [InlineData("encryptionMethod=xts-aes-128")]
    [InlineData("encryptionMethod=xts-aes-128;suspendedDays=3")]
    [InlineData("suspendedDays=3;encryptionMethod=aes-128")]
    [InlineData("suspendedDays=3;encryptionMethod=aes-256")]
    [InlineData("suspendedDays=3;encryptionMethod=XTS-AES-128")]
    [InlineData("suspendedDays=3;encryptionMethod=xts-aes-128;")]
    [InlineData(" suspendedDays=3;encryptionMethod=xts-aes-128")]
    [InlineData("suspendedDays=3;encryptionMethod=xts-aes-128\n")]
    [InlineData("suspendedDays=3; encryptionMethod=xts-aes-128")]
    [InlineData("suspendedDays=٣;encryptionMethod=xts-aes-128")]
    public void Data_OutsideTheRanges_OrNotExactlyTheShape_IsRefused(string? data) =>
        Assert.False(Valid(BitLocker() with { Data = data }));

    [Fact]
    public void ABaseline_HoldsAtMostOneBitLockerItem()
    {
        var result = new BaselineItemsValidator().Validate(new[] { BitLocker(), BitLocker() with { Key = "disk.bitlocker.2" } });

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.ErrorMessage.Contains("at most one bitlocker"));
    }

    [Fact]
    public void ABitLockerItem_IsJudgedOncePerHost()
    {
        var item = BitLocker();

        Assert.True(item.IsBitLocker);
        Assert.True(item.IsMachineJudged);
        Assert.True(item.IsJudged);
        Assert.False(item.IsPerPerson);
        Assert.False(item.IsSetting);
        Assert.False(item.IsGoogleMdm);
    }

    /// <summary>The item acts through WMI, never through a registry write, so neither enforce's check nor the list of
    /// enforceable values may grow because of it.</summary>
    [Fact]
    public void AnEnforcedBitLockerItem_IsNotEnforceableAsARegistryValue_AndTheListDoesNotGrow()
    {
        Assert.False(BaselineItemRules.IsEnforceable(BitLocker(mode: "enforce")));
        Assert.Null(BaselineItemRules.FindEnforceable(BitLocker(mode: "enforce")));
        Assert.Equal(11, BaselineItemRules.EnforceableValues.Count);
        Assert.DoesNotContain(BaselineItemRules.EnforceableValues, v => v.Path.Contains("FVE", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The agent repeats the ranges and the methods (<c>bitlocker.rs</c>) and refuses again before acting, so the
    /// two copies must agree.</summary>
    [Fact]
    public void TheAgentsCopy_MatchesTheServersRules()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !Directory.Exists(Path.Combine(directory.FullName, "clients", "windows-agent")))
            directory = directory.Parent;
        Assert.NotNull(directory);
        var source = File.ReadAllText(Path.Combine(directory!.FullName, "clients", "windows-agent", "src", "bitlocker.rs"));

        Assert.Equal(BaselineItemRules.BitLockerMinSuspendedDays.ToString(),
            Regex.Match(source, @"const MIN_SUSPENDED_DAYS: u64 = (\d+);").Groups[1].Value);
        Assert.Equal(BaselineItemRules.BitLockerMaxSuspendedDays.ToString(),
            Regex.Match(source, @"const MAX_SUSPENDED_DAYS: u64 = (\d+);").Groups[1].Value);
        var methods = Regex.Match(source, @"const METHODS: \[\(&str, u32\); \d+\] = \[(?<entries>[^\]]*)\];");
        Assert.True(methods.Success, "bitlocker.rs no longer declares METHODS in the shape this test reads");
        var names = Regex.Matches(methods.Groups["entries"].Value, "\"([a-z0-9-]+)\"").Select(m => m.Groups[1].Value);
        Assert.Equal(BaselineItemRules.BitLockerEncryptionMethods, names);
        Assert.Equal(BaselineItemRules.KindBitLocker, Regex.Match(source, @"pub\(crate\) const KIND: &str = ""([a-z-]+)"";").Groups[1].Value);
    }
}
