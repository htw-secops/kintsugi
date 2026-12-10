using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;
using Kintsugi.Domain.Exceptions;

namespace Kintsugi.Tests.Domain;

/// <summary>
/// IP-1130: when a server may patch. The window is wall-clock time in an IANA zone, so it is pinned here against both of
/// Sydney's daylight-saving changes in 2026 (Sunday 5 April, 03:00 AEDT back to 02:00 AEST; Sunday 4 October, 02:00 AEST on to
/// 03:00 AEDT), a window that crosses midnight and the week's end, and Do now. Every instant below is written in UTC.
/// </summary>
public class ServerPatchDecisionTests
{
    private const string Sydney = "Australia/Sydney";

    private static DateTimeOffset Utc(int month, int day, int hour, int minute = 0) => new(2026, month, day, hour, minute, 0, TimeSpan.Zero);

    private static ServerPatchWindow Window(DayOfWeek day, int hour, int minute, int hours) =>
        new(day, new TimeOnly(hour, minute), hours, Sydney);

    // Sunday 22:00 Sydney for 2 hours is 12:00-14:00 UTC in winter (AEST, +10) and 11:00-13:00 UTC in summer (AEDT, +11):
    // the window stays at 22:00 on the wall, and moves in UTC.
    [Theory]
    [InlineData(6, 7, 11, 59, false)]   // winter, Sunday 7 June: 21:59 AEST
    [InlineData(6, 7, 12, 0, true)]     // 22:00 AEST opens it
    [InlineData(6, 7, 13, 59, true)]
    [InlineData(6, 7, 14, 0, false)]    // 00:00 Monday closes it
    [InlineData(12, 6, 10, 59, false)]  // summer, Sunday 6 December: 21:59 AEDT
    [InlineData(12, 6, 11, 0, true)]    // 22:00 AEDT opens it
    [InlineData(12, 6, 12, 59, true)]
    [InlineData(12, 6, 13, 0, false)]
    [InlineData(10, 4, 11, 0, true)]    // Sunday 4 October, the day summer time starts: 22:00 is already AEDT
    [InlineData(10, 4, 12, 30, true)]
    [InlineData(10, 4, 13, 0, false)]
    [InlineData(4, 5, 11, 30, false)]   // Sunday 5 April, the day summer time ends: 21:30 AEST
    [InlineData(4, 5, 12, 0, true)]     // 22:00 is AEST again
    [InlineData(4, 5, 14, 0, false)]
    public void AnEveningWindow_StaysAtItsWallClockTime_AcrossDaylightSaving(int month, int day, int hour, int minute, bool open)
    {
        Assert.Equal(open, Window(DayOfWeek.Sunday, 22, 0, 2).Contains(Utc(month, day, hour, minute)));
    }

    // Summer time starts at 02:00 AEST on Sunday 4 October (16:00 UTC Saturday): the clock skips to 03:00. A window from
    // 01:00 for 2 hours opens at 01:00 AEST (15:00 UTC) and is open 2 real hours, so it closes at 04:00 AEDT (17:00 UTC).
    [Theory]
    [InlineData(10, 3, 14, 59, false)]
    [InlineData(10, 3, 15, 0, true)]
    [InlineData(10, 3, 16, 30, true)]   // 03:30 AEDT, after the jump
    [InlineData(10, 3, 16, 59, true)]
    [InlineData(10, 3, 17, 0, false)]
    public void AWindowSpanningTheSkippedHour_IsStillItsLengthLong(int month, int day, int hour, int minute, bool open)
    {
        Assert.Equal(open, Window(DayOfWeek.Sunday, 1, 0, 2).Contains(Utc(month, day, hour, minute)));
    }

    // 02:30 never happens on 4 October. The window opens when the clock would have read it, 16:30 UTC (03:30 AEDT), and still
    // lasts its hour.
    [Theory]
    [InlineData(10, 3, 16, 29, false)]
    [InlineData(10, 3, 16, 30, true)]
    [InlineData(10, 3, 17, 29, true)]
    [InlineData(10, 3, 17, 30, false)]
    public void AWindowStartingInTheSkippedHour_OpensWhenTheClockWouldHaveReadIt(int month, int day, int hour, int minute, bool open)
    {
        Assert.Equal(open, Window(DayOfWeek.Sunday, 2, 30, 1).Contains(Utc(month, day, hour, minute)));
    }

    // Summer time ends at 03:00 AEDT on Sunday 5 April (16:00 UTC Saturday), and 02:00-03:00 happens twice. A window at 02:30
    // opens at the first 02:30 (AEDT, 15:30 UTC) and lasts one real hour, not until the second 02:30 ends.
    [Theory]
    [InlineData(4, 4, 15, 29, false)]
    [InlineData(4, 4, 15, 30, true)]    // the first 02:30, AEDT
    [InlineData(4, 4, 16, 29, true)]    // 02:29 AEST, the clock's second time round
    [InlineData(4, 4, 16, 30, false)]   // the second 02:30, AEST: an hour has passed
    public void AWindowStartingInTheRepeatedHour_OpensAtItsFirstOccurrence(int month, int day, int hour, int minute, bool open)
    {
        Assert.Equal(open, Window(DayOfWeek.Sunday, 2, 30, 1).Contains(Utc(month, day, hour, minute)));
    }

    // Saturday 23:00 for 3 hours runs into Sunday: Saturday 6 June 23:00 AEST is 13:00 UTC, and it closes at 02:00 Sunday.
    [Theory]
    [InlineData(6, 6, 12, 59, false)]
    [InlineData(6, 6, 13, 0, true)]
    [InlineData(6, 6, 15, 30, true)]    // 01:30 Sunday
    [InlineData(6, 6, 16, 0, false)]    // 02:00 Sunday
    public void AWindowCrossingMidnight_IsOpenOnTheNextDay(int month, int day, int hour, int minute, bool open)
    {
        Assert.Equal(open, Window(DayOfWeek.Saturday, 23, 0, 3).Contains(Utc(month, day, hour, minute)));
    }

    // Sunday is the first day of .NET's week, so a Sunday-night window runs past its end into Monday.
    [Theory]
    [InlineData(6, 7, 14, 0, true)]     // 00:00 Monday 8 June
    [InlineData(6, 7, 15, 59, true)]
    [InlineData(6, 7, 16, 0, false)]    // 02:00 Monday
    [InlineData(6, 8, 13, 0, false)]    // the same time a day later is not the window
    public void AWindowCrossingTheWeeksEnd_IsOpenOnMonday(int month, int day, int hour, int minute, bool open)
    {
        Assert.Equal(open, Window(DayOfWeek.Sunday, 23, 0, 3).Contains(Utc(month, day, hour, minute)));
    }

    [Fact]
    public void AnyOtherDay_IsOutsideTheWindow()
    {
        // Wednesday 10 June, 22:30 AEST.
        Assert.False(Window(DayOfWeek.Sunday, 22, 0, 2).Contains(Utc(6, 10, 12, 30)));
    }

    // The rule: !inMaintenance && (Anytime || (Window && inside the window) || Do now pending).
    [Theory]
    [InlineData(ServerPatchMode.Manual, false, false, false, false)]
    [InlineData(ServerPatchMode.Manual, false, true, false, true)]      // Do now
    [InlineData(ServerPatchMode.Manual, false, true, true, false)]      // maintenance holds even Do now
    [InlineData(ServerPatchMode.Anytime, false, false, false, true)]
    [InlineData(ServerPatchMode.Anytime, false, false, true, false)]    // and Anytime
    [InlineData(ServerPatchMode.Window, true, false, false, true)]
    [InlineData(ServerPatchMode.Window, true, false, true, false)]       // and the window
    [InlineData(ServerPatchMode.Window, false, false, false, false)]
    [InlineData(ServerPatchMode.Window, false, true, false, true)]       // Do now outside the window
    public void TheDecision(ServerPatchMode mode, bool insideWindow, bool doNow, bool inMaintenance, bool patchNow)
    {
        var now = insideWindow ? Utc(6, 7, 12, 30) : Utc(6, 10, 12, 30);

        Assert.Equal(patchNow, ServerPatchDecision.PatchNow(mode, Window(DayOfWeek.Sunday, 22, 0, 2), doNow, inMaintenance, now));
    }

    [Fact]
    public void WindowModeWithNoWindow_IsNeverInside()
    {
        Assert.False(ServerPatchDecision.PatchNow(ServerPatchMode.Window, null, doNowPending: false, inMaintenance: false, Utc(6, 7, 12, 30)));
    }

    private static Host Server()
    {
        var host = new Host("srv-1", "SERIAL-1", "Windows Server 2022");
        host.RecordRole(isServer: true);
        return host;
    }

    [Fact]
    public void ANewServer_IsManual_AndDoesNotPatch()
    {
        var host = Server();

        Assert.Equal(ServerPatchMode.Manual, host.PatchMode);
        Assert.False(ServerPatchDecision.PatchNow(host, Utc(6, 7, 12, 30)));
    }

    [Fact]
    public void DoNow_IsPending_UntilARunFinishesAfterIt()
    {
        var host = Server();
        var pressed = Utc(6, 10, 3);
        host.RequestPatchRun(pressed);

        Assert.True(host.PatchRunPending);
        Assert.True(ServerPatchDecision.PatchNow(host, pressed.AddMinutes(30)));

        // A run that finished before the press does not count.
        host.RecordServerRunFinished(pressed.AddMinutes(-5), pressed.AddMinutes(30));
        Assert.True(host.PatchRunPending);

        host.RecordServerRunFinished(pressed.AddMinutes(40), pressed.AddMinutes(90));
        Assert.False(host.PatchRunPending);
        Assert.Equal(pressed.AddMinutes(40), host.LastServerRunFinishedUtc);
        Assert.False(ServerPatchDecision.PatchNow(host, pressed.AddMinutes(90)));
    }

    [Fact]
    public void ARunFinishTime_OnlyMovesForward_AndOneFarInTheFutureIsIgnored()
    {
        var host = Server();
        var now = Utc(6, 10, 3);

        host.RecordServerRunFinished(now.AddMinutes(-10), now);
        host.RecordServerRunFinished(now.AddMinutes(-20), now);
        host.RecordServerRunFinished(null, now);
        Assert.Equal(now.AddMinutes(-10), host.LastServerRunFinishedUtc);

        // An agent whose clock is a day ahead would otherwise clear every Do now pressed for the next day.
        host.RecordServerRunFinished(now.AddDays(1), now);
        Assert.Equal(now.AddMinutes(-10), host.LastServerRunFinishedUtc);
    }

    // IP-1131: the boot time behind the Servers view's uptime. Null keeps it, a later or earlier boot replaces it, and one
    // beyond the clock-skew allowance is a wrong agent clock, ignored rather than shown as negative uptime.
    [Fact]
    public void TheBootTime_IsKeptThroughNull_AndOneInTheFutureIsIgnored()
    {
        var host = Server();
        var now = Utc(6, 10, 3);

        host.RecordLastBoot(now.AddHours(-5), now);
        host.RecordLastBoot(null, now);
        Assert.Equal(now.AddHours(-5), host.LastBootUtc);

        host.RecordLastBoot(now.AddMinutes(-2), now);
        Assert.Equal(now.AddMinutes(-2), host.LastBootUtc);

        host.RecordLastBoot(now.AddHours(1), now);
        Assert.Equal(now.AddMinutes(-2), host.LastBootUtc);
    }

    [Fact]
    public void DoNow_IsRefused_InAnytimeMode_InMaintenance_AndOnAnEndUserDevice()
    {
        var anytime = Server();
        anytime.SetPatchMode(ServerPatchMode.Anytime, null);
        Assert.Throws<DomainException>(() => anytime.RequestPatchRun(Utc(6, 10, 3)));

        var held = Server();
        held.StartMaintenance(DateTimeOffset.UtcNow, until: null, reason: null);
        Assert.Throws<DomainException>(() => held.RequestPatchRun(DateTimeOffset.UtcNow));

        var laptop = new Host("pc-1", "SERIAL-2", "Windows 11");
        Assert.Throws<DomainException>(() => laptop.RequestPatchRun(Utc(6, 10, 3)));
        Assert.Null(laptop.PatchRunRequestedUtc);
    }

    [Fact]
    public void DoNow_IsAccepted_InWindowAndManualMode()
    {
        var host = Server();
        host.RequestPatchRun(Utc(6, 10, 3));
        host.SetPatchMode(ServerPatchMode.Window, Window(DayOfWeek.Sunday, 22, 0, 2));
        host.RequestPatchRun(Utc(6, 10, 4));

        Assert.Equal(Utc(6, 10, 4), host.PatchRunRequestedUtc);
    }

    [Fact]
    public void AnEndUserDevice_HasNoPatchMode()
    {
        var laptop = new Host("pc-1", "SERIAL-2", "Windows 11");

        Assert.Throws<DomainException>(() => laptop.SetPatchMode(ServerPatchMode.Anytime, null));
        Assert.Equal(ServerPatchMode.Manual, laptop.PatchMode);
    }

    [Fact]
    public void WindowMode_NeedsAWindow_AndAnotherModeKeepsTheSavedOne()
    {
        var host = Server();
        Assert.Throws<DomainException>(() => host.SetPatchMode(ServerPatchMode.Window, null));

        var window = Window(DayOfWeek.Sunday, 22, 0, 2);
        Assert.True(host.SetPatchMode(ServerPatchMode.Window, window));
        Assert.False(host.SetPatchMode(ServerPatchMode.Window, Window(DayOfWeek.Sunday, 22, 0, 2)));   // nothing changed

        Assert.True(host.SetPatchMode(ServerPatchMode.Manual, null));
        Assert.Equal(window, host.PatchWindow);
        Assert.False(ServerPatchDecision.PatchNow(host, Utc(6, 7, 12, 30)));   // inside the window, but Manual
    }

    [Theory]
    [InlineData(0, Sydney)]
    [InlineData(25, Sydney)]
    [InlineData(2, "Not/AZone")]
    [InlineData(2, "")]
    public void ABadWindow_IsRefused(int hours, string zone)
    {
        Assert.Throws<DomainException>(() => new ServerPatchWindow(DayOfWeek.Sunday, new TimeOnly(22, 0), hours, zone));
    }
}
