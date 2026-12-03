using Kintsugi.Application.PatchFailures;

namespace Kintsugi.Tests.Application;

public class OperatingSystemUpdateFailureTests
{
    [Theory]
    [InlineData("Windows", "Windows Update")]
    [InlineData("macOS", "macOS update")]
    [InlineData("Linux", "Linux system update")]
    public void TheThreeAgentNamesAreOperatingSystemUpdates(string name, string display)
    {
        Assert.True(OperatingSystemUpdateFailure.IsOperatingSystem(name));
        Assert.Equal(display, OperatingSystemUpdateFailure.DisplayName(name));
    }

    [Theory]
    [InlineData("Slack")]
    [InlineData("windows")]
    [InlineData("Windows Terminal")]
    public void AnApplicationIsNotAnOperatingSystemUpdate(string name)
    {
        Assert.False(OperatingSystemUpdateFailure.IsOperatingSystem(name));
        Assert.Null(OperatingSystemUpdateFailure.Explain(name, "exit code 1"));
    }

    [Theory]
    [InlineData("Windows", "the Windows Update install exited with exit code: 1: 0x80070070 There is not enough space on the disk", "Not enough disk space")]
    [InlineData("Windows", "exited with exit code: 1: 0x80070643 Fatal error during installation", "The installer reported a fatal error")]
    [InlineData("Windows", "Windows Update exit code: 3010", "A restart is needed first")]
    [InlineData("Windows", "Windows failed to install the following update with error 0x80073D02: 9N9PHDT62W94-AD2F1837.myHP", "An app was open and blocked the update")]
    [InlineData("Windows", "error 0x80072EE2", "Windows Update could not be reached")]
    // What the Windows agent prints since it reports each update's own code: the batch's "result
    // code 4" alone matches nothing, and the per-update line is what names the cause.
    [InlineData("Windows", "the Windows Update install exited with exit code: 1: install result code 4, 0x80073712: 2026-11 Security Update (KB5132061) (26200.9974)\r\ninstalled 1 update(s), result code 4\r\ninstall failed with result code 4", "Windows' update files are damaged")]
    // The repair ladder's last word wins over the damaged-store codes that are also in the text.
    [InlineData("Windows", "NEEDS_REPAIR: KB5132061, 0x800F081F still fails after a second install failed, then DISM ran. This host needs an in-place repair install of Windows: install result code 4, 0x800F081F: 2026-11 Cumulative Update (KB5132061)", "Kintsugi will reinstall Windows over itself")]
    [InlineData("Windows", "install result code 4, 0x800F0993: 2026-10 Cumulative Update (KB5127648)", "An earlier base update is missing")]
    [InlineData("Windows", "download result code 4, 0x80070306: 2026-10 Cumulative Update (KB5127648)", "An earlier base update is missing")]
    [InlineData("macOS", "softwareupdate: not authorized to install", "macOS would not authorise the install")]
    [InlineData("Linux", "E: Could not get lock /var/lib/dpkg/lock-frontend - open (11: Resource temporarily unavailable)", "Another package manager is running")]
    [InlineData("Linux", "E: dpkg was interrupted, you must manually run 'dpkg --configure -a'", "An earlier install was interrupted")]
    [InlineData("Linux", "W: GPG error: NO_PUBKEY 4EB27DB2A3B88B8B", "A repository's signing key is missing or expired")]
    public void KnownMessagesGetAPlainCause(string name, string details, string title)
    {
        var cause = OperatingSystemUpdateFailure.Explain(name, details);

        Assert.NotNull(cause);
        Assert.Equal(title, cause!.Title);
        Assert.False(string.IsNullOrWhiteSpace(cause.Explanation));
        Assert.False(string.IsNullOrWhiteSpace(cause.SuggestedFix));
    }

    [Fact]
    public void AWindowsMessageDoesNotMatchALinuxRule()
    {
        var cause = OperatingSystemUpdateFailure.Explain("Windows", "E: Could not get lock /var/lib/dpkg/lock-frontend");

        Assert.Equal("The update ran and failed", cause!.Title);
    }

    [Fact]
    public void AnUnrecognisedMessageIsSaidHonestlyRatherThanGuessed()
    {
        var cause = OperatingSystemUpdateFailure.Explain("Linux", "something nobody has seen before");

        Assert.Equal("The update ran and failed", cause!.Title);
        Assert.Contains("does not recognise", cause.Explanation);
    }

    [Fact]
    public void TheDtoCarriesTheCauseSoTheScreenNeedsNoRulesOfItsOwn()
    {
        var dto = new PatchFailureDto(
            Guid.NewGuid(), Guid.NewGuid(), "host", "SN", "Windows", null, "Windows 11", null,
            "exit code: 1: 0x80070070", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 2,
            Kintsugi.Domain.Enums.PatchFailureResolution.Outstanding, null, false, false, default);

        Assert.True(dto.IsOperatingSystemUpdate);
        Assert.Equal("Windows Update", dto.DisplayName);
        Assert.Equal("Not enough disk space", dto.CauseTitle);
        Assert.NotNull(dto.SuggestedFix);
    }
}
