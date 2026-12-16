using Kintsugi.Application.PatchFailures;

namespace Kintsugi.Tests.Application;

public class OperatingSystemUpdateFailureTests
{
    /// <summary>What the Windows agent printed for KB5143579 on a PC nobody was signed in to, December 2026.</summary>
    private const string NoUserDownload =
        "the Windows Update install exited with exit code: 1: download result code 4, 0x80246016: 2026-12 Cumulative Update for Windows 11 (KB5143579)\r\nfailed 1 of 1 update(s)";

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
    // Patch Tuesday, 9 Dec 2026: the codes the agent's repair ladder took on then.
    [InlineData("Windows", "install result code 4, 0x800F0993: 2026-12 Security Update (KB5135566) (26300.10248)", "Windows' update files are damaged")]
    [InlineData("Windows", "the Windows Update install exited with exit code: 1: install result code 4, 0x80070306: 2026-12 Security Update (KB5135566) (26300.10248)\r\ninstall result code 4, 0x80240035: 2026-12 .NET Framework Security Update (KB5137299)", "Windows' update files are damaged")]
    [InlineData("Windows", "install result code 4, 0x800F0989: 2026-12 Security Update (KB5135566) (26300.10248)", "Windows' update files are damaged")]
    [InlineData("Windows", "install result code 4, 0x800736B3: 2026-12 Security Update (KB5135566) (26300.10248)", "Windows' update files are damaged")]
    // ...and the ladder's last word wins over them, as over the older codes.
    [InlineData("Windows", "NEEDS_REPAIR: KB5135566, 0x80070306 still fails after a second install failed, then DISM ran: install result code 4, 0x80070306: 2026-12 Security Update (KB5135566)", "Kintsugi will reinstall Windows over itself")]
    // IP-1153: the undocumented code six PCs failed the same update with in the days after, and the ladder stopping on a step
    // that was cut short.
    [InlineData("Windows", "the Windows Update install exited with exit code: 1: install result code 4, 0x800F0991: 2026-12 Security Update (KB5135566) (26300.10248)", "Windows' update files are damaged")]
    [InlineData("Windows", InterruptedByDeadline, "Kintsugi's repair of Windows Update was interrupted")]
    // IP-1182: a download refused with nobody signed in (0x80246016, WU_E_DM_UNAUTHORIZED_NO_USER), as an older agent
    // reports it and as the agent that installs the standalone package instead reports it when that failed too; and the
    // update agent finding nothing to download (0xC1900401, MOSETUP_E_UA_NO_PACKAGES_TO_DOWNLOAD).
    [InlineData("Windows", NoUserDownload, "The update would not download with nobody signed in")]
    [InlineData("Windows", "the update's standalone package from the Microsoft Update Catalog was tried instead and failed (wusa exit code 0x80070005: Access is denied): " + NoUserDownload, "The update would not download, and its standalone package failed")]
    [InlineData("Windows", "the Windows Update install exited with exit code: 1: install result code 4, 0xC1900401: 2026-12 Security Update (KB5135566) (26300.10248)", "Windows Update found nothing to download for the update")]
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

    // The texts the Windows agent reports, word for word from os_update.rs and repair_install.rs (and two seen in
    // production on 2 Dec 2026), and whether a person is needed yet.
    [Theory]
    [InlineData("tried to repair Windows' component store with DISM, which failed (powershell did not finish in time): the Windows Update install exited with exit code: 1: install result code 4, 0x800F081F: 2026-11 Security Update (KB5132061) (26200.9974)\r\nfailed 1 of 1 update(s)", "Windows' update files are damaged", true)]
    [InlineData("repaired with DISM, still failed: the Windows Update install exited with exit code: 1: install result code 4, 0x800F0831: 2026-11 Security Update (KB5132061) (26300.9974)", "Windows' update files are damaged", true)]
    [InlineData("an in-place repair install is staged and waiting for a restart: repaired with DISM, still failed: install result code 4, 0x800F081F: B", "Windows is repaired at the next restart", true)]
    [InlineData("an in-place repair install of Windows is waiting for a restart; Windows updates wait for it", "Windows is repaired at the next restart", true)]
    [InlineData("an in-place repair install of Windows is running; Windows updates wait for it", "Kintsugi is reinstalling Windows over itself", true)]
    [InlineData("Windows Update failed on broken servicing before and after a restart, so an in-place repair install is scheduled: tried to repair Windows' component store with DISM, which failed (powershell did not finish in time): the Windows Update install exited with exit code: 1: install result code 4, 0x800F081F: 2026-11 Security Update (KB5132061) (26200.9974)\r\nfailed 1 of 1 update(s)", "Kintsugi is reinstalling Windows over itself", true)]
    [InlineData("an in-place repair install is scheduled and waiting: it starts Windows setup only on mains power: install result code 4, 0x800F081F: B", "Kintsugi is reinstalling Windows over itself", true)]
    [InlineData("an in-place repair install is scheduled; preparing it failed and is retried hourly: could not ask Kintsugi for repair media: install result code 4, 0x800F081F: B", "Kintsugi is reinstalling Windows over itself", true)]
    [InlineData("an unstable-device investigation asked for an in-place repair install: install result code 4, 0x800F081F: B", "Kintsugi is reinstalling Windows over itself", true)]
    [InlineData("an in-place repair install is scheduled and waiting: Kintsugi has no Windows ISO for en-US at build 26300 or newer yet (Clients screen, Windows repair media): repaired with DISM, still failed: install result code 4, 0x800F081F: B", "Waiting for a Windows ISO", false)]
    [InlineData("an in-place repair install is scheduled and waiting: it needs 31 GB free on the system drive and there are 12 GB: install result code 4, 0x800F081F: B", "Not enough disk space", false)]
    [InlineData("an in-place repair install was tried and did not take (Windows rolled it back); it is not tried again with the same ISO: install result code 4, 0x800F081F: B", "Windows could not repair itself", false)]
    [InlineData("an in-place repair install failed and is not tried again with the same ISO: setup.exe exited 1: install result code 4, 0x80073712: B", "Windows could not repair itself", false)]
    // repair_install.rs's nothing_to_try once every ISO on offer was tried here: never "Waiting for a Windows ISO".
    [InlineData("an in-place repair install was tried and did not take with Kintsugi's Windows ISO for en-US at build 26300: Windows rolled it back after the restart, setup result 0xC1900101-0x20017, and setup could not copy CrowdStrike\\CSBoot.sys into the new Windows (setup's logs: C:\\ProgramData\\Kintsugi\\kintsugi-agent\\repair-media\\setup-logs). It is not tried again with that ISO; a newer one on the Clients screen is: NEEDS_REPAIR: KB5132061, 0x800F081F still fails: B", "Windows could not repair itself", false)]
    // repair_install.rs's record_failure wanting another repair install after one did not take: not "Kintsugi is reinstalling".
    [InlineData("an in-place repair install was tried and did not take (Windows rolled it back after the restart, setup result 0xC1900101-0x20017); Windows Update still fails on broken servicing, so another is wanted with an ISO this PC has not tried: NEEDS_REPAIR: KB5132061, 0x800F081F still fails: B", "Windows could not repair itself", false)]
    // Patch Tuesday, 9 Dec 2026: a cumulative update on a PC upgraded in place. The ladder takes it now, so not a person's yet.
    [InlineData("the Windows Update install exited with exit code: 1: install result code 4, 0x80070306: 2026-12 Security Update (KB5135566) (26300.10248)\r\ninstall result code 4, 0x80240035: 2026-12 .NET Framework Security Update (KB5137299)\r\nfailed 2 of 2 update(s)", "Windows' update files are damaged", true)]
    [InlineData("install result code 4, 0x800706BE: Windows 11, version 26H2", "Windows Update's service stopped", true)]
    [InlineData("restarted the Windows Update services, still failed: install result code 4, 0x800706BE: B", "Windows Update's service keeps stopping", false)]
    [InlineData("download result code 4, 0x80070002: Defender platform update", "A downloaded update was missing or damaged", true)]
    [InlineData("cleared Windows Update's download cache, still failed: download result code 4, 0x80070002: B", "An update would not download", false)]
    [InlineData("install result code 4, 0x80070BC9: B", "A restart is needed first", false)]
    // update_repair.rs's NEEDS_REPAIR is repair_install.rs's cue, so it is still Kintsugi's; once repair_install.rs puts
    // where it stopped in front of it, that wins.
    [InlineData("NEEDS_REPAIR: KB5132061, 0x800F081F still fails after a second install failed, then DISM ran. This host needs an in-place repair install of Windows: install result code 4, 0x800F081F: B", "Kintsugi will reinstall Windows over itself", true)]
    [InlineData("an in-place repair install is scheduled and waiting: Kintsugi has no Windows ISO for en-US at build 26300 or newer yet (Clients screen, Windows repair media): NEEDS_REPAIR: KB5132061, 0x800F081F still fails: B", "Waiting for a Windows ISO", false)]
    [InlineData("an in-place repair install failed and is not tried again with the same ISO: setup.exe exited 1: NEEDS_REPAIR: KB5132061, 0x800F081F still fails: B", "Windows could not repair itself", false)]
    [InlineData("install result code 4, 0x80070643: Update for Microsoft Office 2010 (KB2883019) 32-Bit Edition", "The installer reported a fatal error", false)]
    // Patch Tuesday, 9 Dec 2026: the search, then the downloads, cut short by a shutdown.
    [InlineData("the Windows Update install exited with exit code: 1: A system shutdown is in progress.\r\nAt line:28 char:1\r\n+ $result = $searcher.Search($criteria)", "Windows was shutting down", true)]
    [InlineData("the Windows Update install exited with exit code: 1: download result code 4, 0x8024001E: 2026-12 Security Update (KB5135566) (26200.10248)\r\ndownload result code 4, 0x8007045B: Windows Malicious Software Removal Tool x64 - v5.148 (KB890830)\r\nfailed 3 of 3 update(s)", "Windows was shutting down", true)]
    [InlineData("install result code 4, 0x800F081F: A\r\ndownload result code 4, 0x8007045B: B", "Windows' update files are damaged", true)]
    // The same morning: installs already running when the restart came, cancelled by Windows, the rest not processed.
    [InlineData("the Windows Update install exited with exit code: 1: install result code 4, 0x800704C7: 2026-12 Security Update (KB5135566) (26200.10248)\r\ninstall result code 4, 0x80240035: 2026-12 .NET Framework Security Update (KB5137282)\r\nfailed 2 of 3 update(s)", "Windows was shutting down", true)]
    [InlineData("the Windows Update install exited with exit code: 1: install result code 4, 0x800F0820: 2026-12 .NET Framework Security Update (KB5137299)\r\ninstall result code 4, 0x80240035: 2026-12 Security Update (KB5135566) (26300.10248)\r\nfailed 2 of 4 update(s)", "Windows was shutting down", true)]
    [InlineData("the Windows Update install exited with exit code: 1: install result code 2, 0x00000000: A\r\ninstall result code 5, 0x8024000B: Windows Malicious Software Removal Tool x64 - v5.148 (KB890830)\r\na reboot is required to finish\r\nfailed 1 of 2 update(s)", "Windows was shutting down", true)]
    // IP-1153: update_repair.rs's REPAIR_INTERRUPTED, a step cut short by its deadline or the network: Kintsugi's still.
    [InlineData(InterruptedByDeadline, "Kintsugi's repair of Windows Update was interrupted", true)]
    [InlineData(InterruptedOffline, "Kintsugi's repair of Windows Update was interrupted", true)]
    [InlineData(InterruptedWithRestart, "Kintsugi's repair of Windows Update was interrupted", true)]
    [InlineData("install result code 4, 0x800F0991: 2026-12 Security Update (KB5135566) (26300.10248)", "Windows' update files are damaged", true)]
    // IP-1182: the agent still has the standalone package to try for a refused download; once that failed too, and for an
    // update agent that found nothing to download, it is a person's.
    [InlineData(NoUserDownload, "The update would not download with nobody signed in", true)]
    [InlineData("the update's standalone package from the Microsoft Update Catalog was tried instead and failed (no standalone package): " + NoUserDownload, "The update would not download, and its standalone package failed", false)]
    [InlineData("install result code 4, 0xC1900401: 2026-12 Security Update (KB5135566) (26300.10248)", "Windows Update found nothing to download for the update", false)]
    public void AWindowsFailureIsAPersonsOnlyOnceTheAgentHasNoRepairLeft(string details, string title, bool kintsugiRepairs)
    {
        var cause = OperatingSystemUpdateFailure.Explain("Windows", details);

        Assert.Equal(title, cause!.Title);
        Assert.Equal(kintsugiRepairs, cause.KintsugiRepairs);
    }

    // update_repair.rs's REPAIR_INTERRUPTED texts, as the agent words them.
    private const string InterruptedByDeadline =
        "REPAIR_INTERRUPTED: the component store repair of KB5135566 was interrupted: DISM did not finish (powershell did not finish in time). "
        + "The PC may have slept, shut down or lost its network, and what it started may still be running. It carries on from the update's standalone package at the next install";
    private const string InterruptedOffline =
        "REPAIR_INTERRUPTED: the component store repair of KB5135566 was interrupted: the standalone package did not finish (error sending request "
        + "for url (https://www.catalog.update.microsoft.com/Search.aspx?q=KB5135566): client error (Connect): dns error: No such host is known. "
        + "(os error 11001)). The PC may have slept, shut down or lost its network, and what it started may still be running. It carries on from the update's standalone package at the next install";
    private const string InterruptedWithRestart =
        "REPAIR_INTERRUPTED: the component store repair of KB5135566 was interrupted: the install after the standalone package did not finish "
        + "(powershell did not finish in time) (a reboot is required to finish). The PC may have slept, shut down or lost its network, and what it "
        + "started may still be running. It carries on from the end of the repair steps at the next install";

    [Theory]
    [InlineData("Windows", "the Windows Update install exited with exit code: 1: A system shutdown is in progress.", true)]
    [InlineData("Windows", "install result code 4, 0x800F0820: A\r\ninstall result code 4, 0x80240035: B", true)]
    // A shutdown beside a damaged store is the damaged store's row, and a restart does not fix that.
    [InlineData("Windows", "install result code 4, 0x800F081F: A\r\ndownload result code 4, 0x8007045B: B", false)]
    [InlineData("Windows", InterruptedByDeadline, false)]
    [InlineData("macOS", "A system shutdown is in progress.", false)]
    [InlineData("Slack", "A system shutdown is in progress.", false)]
    public void OnlyTheShutdownRowIsOneARestartCloses(string name, string details, bool expected) =>
        Assert.Equal(expected, OperatingSystemUpdateFailure.IsShutdown(name, details));

    [Fact]
    public void ARepairThatHasNotWorkedWithinAWeekGoesBackToAPerson()
    {
        const string details = "repaired with DISM, still failed: install result code 4, 0x800F081F: 2026-11 Security Update (KB5132061)";
        var first = new DateTimeOffset(2026, 12, 2, 0, 0, 0, TimeSpan.Zero);

        Assert.True(OperatingSystemUpdateFailure.IsKintsugiRepairing("Windows", details, first, first.AddDays(6)));
        Assert.False(OperatingSystemUpdateFailure.IsKintsugiRepairing("Windows", details, first, first.AddDays(7)));
        Assert.False(OperatingSystemUpdateFailure.IsKintsugiRepairing("Slack", details, first, first));
    }

    [Fact]
    public void AShutdownThatKeepsInterruptingGoesBackToAPersonAfterTwoDays()
    {
        const string details = "the Windows Update install exited with exit code: 1: A system shutdown is in progress.";
        var first = new DateTimeOffset(2026, 12, 8, 18, 21, 0, TimeSpan.Zero);

        Assert.True(OperatingSystemUpdateFailure.IsKintsugiRepairing("Windows", details, first, first.AddDays(1)));
        Assert.False(OperatingSystemUpdateFailure.IsKintsugiRepairing("Windows", details, first, first.AddDays(2)));
    }

    [Fact]
    public void AScheduledRepairInstallHasFourWeeksFromTheFirstFailure()
    {
        // Production's own case: failing since 19 Nov, the repair install scheduled once there was an ISO on 2 Dec.
        const string details = "Windows Update failed on broken servicing before and after a restart, so an in-place repair install is scheduled: install result code 4, 0x800F081F: 2026-11 Security Update (KB5132061)";
        var first = new DateTimeOffset(2026, 11, 19, 0, 31, 0, TimeSpan.Zero);

        Assert.True(OperatingSystemUpdateFailure.IsKintsugiRepairing("Windows", details, first, first.AddDays(14)));
        Assert.True(OperatingSystemUpdateFailure.IsKintsugiRepairing("Windows", details, first, first.AddDays(27)));
        Assert.False(OperatingSystemUpdateFailure.IsKintsugiRepairing("Windows", details, first, first.AddDays(28)));
    }
}
