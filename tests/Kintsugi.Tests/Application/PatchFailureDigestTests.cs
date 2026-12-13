using Kintsugi.Application.PatchFailures;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Tests.Application;

public class PatchFailureDigestTests
{
    // Tuesday 15 Dec 2026, 09:00 Sydney (AEDT, +11).
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 22, 0, 0, TimeSpan.Zero);
    private const string Link = "https://console.example";

    private static PatchFailureDto Row(
        string app = "Zoho Assist", string? platform = "pm:winget", double firstDaysAgo = 4, double lastDaysAgo = 1, int count = 5,
        DateTimeOffset? drafted = null, Guid? host = null, string details = "boom", string? category = null) =>
        new(Guid.NewGuid(), host ?? Guid.NewGuid(), "PC-1", "SER1", app, platform, "1", "2", details, Now.AddDays(-firstDaysAgo), Now.AddDays(-lastDaysAgo),
            count, PatchFailureResolution.Outstanding, null, true, true, UpgradeMethod.Script, FailureCategory: category, RepairDraftedUtc: drafted);

    [Fact]
    public void ADraft_IsListedForSignature_AndNewWhenDraftedAfterTheLastPost()
    {
        var drafted = Now.AddDays(-1);
        var rows = new[] { Row("Printer Installer Client", "Windows", drafted: drafted) };

        var fresh = PatchFailureDigest.Compose(rows, Now, Now.AddDays(-3), Link)!;
        Assert.Contains("*Waiting for your signature*", fresh);
        Assert.Contains("• Printer Installer Client (Windows): 1 PC, fix drafted 14 Dec (new)", fresh);
        Assert.Contains("<https://console.example/hosts#/applications/failed|Open Failed Updates>", fresh);

        var old = PatchFailureDigest.Compose(rows, Now, Now.AddHours(-1), Link)!;
        Assert.DoesNotContain("(new)", old);
    }

    [Fact]
    public void AGroupIsCountedPerPc_AndPlatformShownWithoutThePmPrefix()
    {
        var shared = Guid.NewGuid();
        var rows = new[] { Row(host: shared), Row(host: shared), Row(), Row() };
        var text = PatchFailureDigest.Compose(rows, Now, null, null)!;
        Assert.Contains("• Zoho Assist (winget): 3 PCs, failing since 11 Dec", text);
        Assert.DoesNotContain("<http", text);
    }

    [Theory]
    [InlineData(1, 1, false)]   // a day old
    [InlineData(4, 1, true)]    // 4 days old, failed yesterday
    [InlineData(8, 5, false)]   // last failed 5 days ago
    public void StuckRows_NeedThreeDaysOfFailureAndARecentOne(double first, double last, bool listed)
    {
        var text = PatchFailureDigest.Compose([Row(firstDaysAgo: first, lastDaysAgo: last)], Now, null, Link);
        Assert.Equal(listed, text is not null);
        if (listed)
        {
            Assert.Contains("*Kintsugi can't fix these by itself*", text);
        }
    }

    [Fact]
    public void AFirstTimeFailureThatRepeatsOnlyOnce_IsNotStuck_AndTheCauseIsShown()
    {
        Assert.Null(PatchFailureDigest.Compose([Row(count: 1)], Now, null, Link));
        var text = PatchFailureDigest.Compose([Row("Adobe Acrobat (64-bit)", category: "Shellexec install failed")], Now, null, Link)!;
        Assert.Contains("failing since 11 Dec. Shellexec install failed", text);
    }

    [Fact]
    public void AnOperatingSystemRow_IsNeverListed()
    {
        Assert.Null(PatchFailureDigest.Compose([Row("Windows", "Windows"), Row("Windows", "Windows", drafted: Now.AddDays(-1))], Now, null, Link));
    }

    [Fact]
    public void ANameAndCause_AreEscapedAndDefanged()
    {
        var text = PatchFailureDigest.Compose([Row("<!channel> https://x.example/a.exe", category: "see https://x.example/b.exe")], Now, null, Link)!;
        Assert.DoesNotContain("<!channel>", text);
        Assert.DoesNotContain("https://x.example", text);
        Assert.Contains("https[:]//x[.]example/a[.]exe", text);
        Assert.Contains("‹!channel›", text);
    }

    [Fact]
    public void ASectionIsCutAtFifteen_AndNoHostnameAppears()
    {
        var rows = Enumerable.Range(1, 17).Select(i => Row($"App {i:00}")).ToArray();
        var text = PatchFailureDigest.Compose(rows, Now, null, Link)!;
        Assert.Equal(15, text.Split('\n').Count(l => l.StartsWith('•')));
        Assert.Contains("…and 2 more", text);
        Assert.Contains("*Kintsugi: 17 application updates need you*", text);
        Assert.DoesNotContain("PC-1", text);
        Assert.DoesNotContain("SER1", text);
    }

    private static DateTimeOffset Sydney(int y, int mo, int d, int h, int mi, int offsetHours) =>
        new DateTimeOffset(y, mo, d, h, mi, 0, TimeSpan.FromHours(offsetHours)).ToUniversalTime();

    [Fact]
    public void IsDue_NothingNewOnATuesday_IsSilent_ButAMondayRemindsIfAnythingIsListed()
    {
        var tuesday = Sydney(2026, 12, 15, 9, 0, 11);
        var monday = Sydney(2026, 12, 14, 9, 0, 11);
        var lastWeek = monday.AddDays(-7);
        Assert.False(PatchFailureDigest.IsDue(tuesday, tuesday.AddDays(-1), anyNew: false, anyRows: true));
        Assert.True(PatchFailureDigest.IsDue(monday, lastWeek, anyNew: false, anyRows: true));
        Assert.False(PatchFailureDigest.IsDue(monday, lastWeek, anyNew: false, anyRows: false));
        Assert.True(PatchFailureDigest.IsDue(tuesday, null, anyNew: true, anyRows: true));
    }

    [Fact]
    public void IsDue_OncePerSydneyDay_AndNotBeforeEight()
    {
        var last = Sydney(2026, 12, 15, 8, 5, 11);
        Assert.False(PatchFailureDigest.IsDue(Sydney(2026, 12, 15, 17, 0, 11), last, true, true));
        Assert.True(PatchFailureDigest.IsDue(Sydney(2026, 12, 16, 8, 0, 11), last, true, true));
        Assert.False(PatchFailureDigest.IsDue(Sydney(2026, 12, 16, 7, 59, 11), last, true, true));
        // 22:30 UTC on the 15th is 09:30 on the 16th Sydney: a post at 23:30 Sydney on the 15th is yesterday, not today.
        Assert.True(PatchFailureDigest.IsDue(Sydney(2026, 12, 16, 9, 30, 11), Sydney(2026, 12, 15, 23, 30, 11), true, true));
    }

    [Fact]
    public void IsDue_TheSydneyDayBoundaryIsRightAcrossTheOctoberDstChange()
    {
        // Sunday 4 Oct 2026: clocks go 02:00 AEST to 03:00 AEDT. 08:00 on Monday 5 Oct is AEDT (+11).
        Assert.False(PatchFailureDigest.IsDue(Sydney(2026, 10, 5, 7, 59, 11), null, true, true));
        Assert.True(PatchFailureDigest.IsDue(Sydney(2026, 10, 5, 8, 0, 11), null, true, true));
        // 08:00 on Saturday 3 Oct is still AEST (+10): the same UTC instant as 09:00 AEDT would be 22:00Z, so 21:59Z is 07:59.
        Assert.False(PatchFailureDigest.IsDue(Sydney(2026, 10, 3, 7, 59, 10), null, true, true));
        Assert.True(PatchFailureDigest.IsDue(Sydney(2026, 10, 3, 8, 0, 10), null, true, true));
        // A post at 23:30 AEST on Saturday is a different Sydney day from 08:00 AEDT Monday and from 00:30 Sunday.
        Assert.False(PatchFailureDigest.IsDue(Sydney(2026, 10, 4, 9, 0, 11), Sydney(2026, 10, 4, 1, 0, 10), true, true));
        Assert.True(PatchFailureDigest.IsDue(Sydney(2026, 10, 4, 9, 0, 11), Sydney(2026, 10, 3, 23, 30, 10), true, true));
    }
}
