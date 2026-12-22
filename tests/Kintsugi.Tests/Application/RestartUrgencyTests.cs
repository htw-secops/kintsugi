using Kintsugi.Application.RestartPolicy;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Tests.Application;

public class RestartUrgencyTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 23, 0, 0, 0, TimeSpan.Zero);
    private const string Windows11 = "Windows 11 Enterprise 25H2 (26200)";

    /// <summary>Build 26200's minimum revision 9000, released <paramref name="daysAgo"/> days before <see cref="Now"/>.</summary>
    private static IReadOnlyList<WindowsPatchBaseline> Baselines(int daysAgo) =>
        [WindowsPatchBaseline.Create("26200", 9000, Now.AddDays(-daysAgo)), WindowsPatchBaseline.Create("26100", 7000, Now.AddDays(-daysAgo))];

    [Fact]
    public void SixDaysBehindIsNotUrgentAndSevenIs()
    {
        Assert.False(RestartUrgency.IsUrgent(Windows11, "26200.8999", false, Baselines(6), Now));
        Assert.True(RestartUrgency.IsUrgent(Windows11, "26200.8999", false, Baselines(7), Now));
        Assert.True(RestartUrgency.IsUrgent(Windows11, "26200.8999", false, Baselines(30), Now));
    }

    [Fact]
    public void AtOrAboveTheMinimumIsNotUrgent()
    {
        Assert.False(RestartUrgency.IsUrgent(Windows11, "26200.9000", false, Baselines(30), Now));
        Assert.False(RestartUrgency.IsUrgent(Windows11, "26200.9500", false, Baselines(30), Now));
    }

    [Fact]
    public void ABuildNoLongerServicedIsUrgent()
    {
        // Older than every baseline row.
        Assert.True(RestartUrgency.IsUrgent("Windows 10 Pro 22H2 (19045)", "19045.5000", false, Baselines(1), Now));
        // 24H2 Home and Pro after its end date; Enterprise stays serviced.
        Assert.True(RestartUrgency.IsUrgent("Windows 11 Pro 24H2 (26100)", "26100.7500", false, Baselines(1), Now));
        Assert.False(RestartUrgency.IsUrgent("Windows 11 Enterprise 24H2 (26100)", "26100.7500", false, Baselines(1), Now));
    }

    [Fact]
    public void AServerAHostWithNoRevisionAndAServicedBuildWithNoRowAreNotUrgent()
    {
        Assert.False(RestartUrgency.IsUrgent("Windows Server 2025 (26100)", "26100.1000", true, Baselines(30), Now), "a server");
        Assert.False(RestartUrgency.IsUrgent(Windows11, null, false, Baselines(30), Now), "no revision");
        Assert.False(RestartUrgency.IsUrgent(Windows11, "27000.1", false, Baselines(30), Now), "newer than every row: unknown, still serviced");
        Assert.False(RestartUrgency.IsUrgent("macOS 15.1", "15.1", false, Baselines(30), Now), "not Windows");
    }

    [Fact]
    public void ARestartPendingOrAStaleCheckInDoesNotChangeIt()
    {
        // Behind with the update installed and waiting for its restart is exactly the case: the running build is still the old one.
        Assert.True(RestartUrgency.IsUrgent(Windows11, "10.0.26200.8999", false, Baselines(10), Now));
    }

    [Fact]
    public void OnlyAStandardHostIsToldItIsUrgent()
    {
        var settings = RestartPolicySettings.Defaults();
        RestartDepartmentRule[] rules =
        [
            RestartDepartmentRule.Create("Engineering", RestartTreatment.AdvanceNotice, null, 24),
            RestartDepartmentRule.Create("Meeting Rooms", RestartTreatment.Exempt, null, 24),
        ];

        var regular = RestartPolicyResolver.For(null, settings, rules);
        Assert.False(regular.Urgent);

        var urgent = RestartPolicyResolver.For(null, settings, rules, urgent: true);
        Assert.True(urgent.Urgent);
        // Every other field keeps the regular value: an agent that predates the flag reads the regular schedule.
        Assert.Equal(
            (regular.DeadlineDays, regular.DeadlineHours, regular.BusyExtensionHours, regular.FinalWarningMinutes, regular.CountdownMinutes, regular.Treatment, string.Join(',', regular.SnoozeOptions)),
            (urgent.DeadlineDays, urgent.DeadlineHours, urgent.BusyExtensionHours, urgent.FinalWarningMinutes, urgent.CountdownMinutes, urgent.Treatment, string.Join(',', urgent.SnoozeOptions)));

        Assert.False(RestartPolicyResolver.For("Engineering", settings, rules, urgent: true).Urgent);
        Assert.False(RestartPolicyResolver.For("Meeting Rooms", settings, rules, urgent: true).Urgent);
    }
}
