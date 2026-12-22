using Moq;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.Hosts.Commands.CreateHost;
using Kintsugi.Application.RestartPolicy;
using Kintsugi.Application.RestartPolicy.Commands.UpdateRestartPolicySettings;
using Kintsugi.Application.RestartPolicy.Queries.GetRestartPolicySettings;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;
using Kintsugi.Domain.Exceptions;

namespace Kintsugi.Tests.Application;

public class RestartPolicyResolverTests
{
    private static readonly RestartPolicySettings Fleet = RestartPolicySettings.Defaults();

    private static readonly IReadOnlyList<RestartDepartmentRule> Rules =
    [
        RestartDepartmentRule.Create("Engineering", RestartTreatment.AdvanceNotice, deadlineHours: 168, advanceNoticeHours: 48),
        RestartDepartmentRule.Create("IT", RestartTreatment.AdvanceNotice, deadlineHours: null, advanceNoticeHours: 24),
        RestartDepartmentRule.Create("Meeting Rooms", RestartTreatment.Exempt, deadlineHours: null, advanceNoticeHours: 24),
    ];

    [Fact]
    public void TheDefaultsAreTheAgreedValues()
    {
        var policy = RestartPolicyResolver.For(null, Fleet, []);

        Assert.Equal((72, 3, "22:00-05:00", 24, 30, 5, true, "standard", 0),
            (policy.DeadlineHours, policy.DeadlineDays, policy.QuietHours, policy.BusyExtensionHours, policy.FinalWarningMinutes, policy.CountdownMinutes, policy.DeferDuringCalls, policy.Treatment, policy.AdvanceNoticeHours));
        Assert.Equal(["1h", "4h", "tonight"], policy.SnoozeOptions);
    }

    [Fact]
    public void TheRolloutIsOffUntilChosen_AndReachesTheAgentAsItsLowerCaseWord()
    {
        Assert.Equal(RestartRollout.Off, Fleet.Rollout);
        Assert.Equal("off", RestartPolicyResolver.For(null, Fleet, []).Rollout);

        var enforcing = RestartPolicySettings.Defaults();
        enforcing.SetRollout(RestartRollout.Enforce);
        Assert.Equal("enforce", RestartPolicyResolver.For(null, enforcing, []).Rollout);
        // An exempt department is told the fleet's rollout too: the treatment, not the rollout, is what keeps it alone.
        var exempt = RestartPolicyResolver.For("Meeting Rooms", enforcing, Rules);
        Assert.Equal(("exempt", "enforce"), (exempt.Treatment, exempt.Rollout));

        var prompting = RestartPolicySettings.Defaults();
        prompting.SetRollout(RestartRollout.Prompts);
        Assert.Equal("prompts", RestartPolicyResolver.For(null, prompting, []).Rollout);
    }

    [Fact]
    public void TheUptimeLimitIsOffUntilSet_AndReachesEveryDepartment()
    {
        Assert.Equal(0, RestartPolicyResolver.For(null, Fleet, []).MaxUptimeDays);

        var weekly = RestartPolicySettings.Defaults();
        weekly.SetMaxUptimeDays(7);
        Assert.Equal(7, RestartPolicyResolver.For(null, weekly, []).MaxUptimeDays);
        // An exempt department is sent it too; its treatment is what keeps it from being restarted.
        var exempt = RestartPolicyResolver.For("Meeting Rooms", weekly, Rules);
        Assert.Equal(("exempt", 7), (exempt.Treatment, exempt.MaxUptimeDays));

        Assert.Throws<DomainException>(() => weekly.SetMaxUptimeDays(-1));
        Assert.Throws<DomainException>(() => weekly.SetMaxUptimeDays(RestartPolicySettings.MaxMaxUptimeDays + 1));
        Assert.Equal(7, weekly.MaxUptimeDays);
    }

    [Fact]
    public void AnUnknownRolloutIsRefused() =>
        Assert.Throws<DomainException>(() => RestartPolicySettings.Defaults().SetRollout((RestartRollout)7));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Sales")]
    [InlineData("Engineering Operations")]
    public void AHostWithNoDepartmentOrAnUnlistedOneGetsTheStandardPolicy(string? department)
    {
        var policy = RestartPolicyResolver.For(department, Fleet, Rules);

        Assert.Equal("standard", policy.Treatment);
        Assert.Equal(72, policy.DeadlineHours);
        Assert.Equal(0, policy.AdvanceNoticeHours);
    }

    [Theory]
    [InlineData("Engineering")]
    [InlineData("engineering")]
    [InlineData("  ENGINEERING ")]
    public void ADepartmentIsMatchedExactlyIgnoringCaseAndSpaces_AndGetsAdvanceNoticeAndItsOwnDeadline(string department)
    {
        var policy = RestartPolicyResolver.For(department, Fleet, Rules);

        Assert.Equal("advance-notice", policy.Treatment);
        Assert.Equal((168, 7), (policy.DeadlineHours, policy.DeadlineDays));
        Assert.Equal(48, policy.AdvanceNoticeHours);
        Assert.Equal(5, policy.CountdownMinutes);
    }

    [Fact]
    public void ARuleWithoutADeadlineKeepsTheFleetsOwn()
    {
        var policy = RestartPolicyResolver.For("it", Fleet, Rules);

        Assert.Equal("advance-notice", policy.Treatment);
        Assert.Equal(72, policy.DeadlineHours);
        Assert.Equal(24, policy.AdvanceNoticeHours);
    }

    [Fact]
    public void AnExemptDepartmentIsToldSo_WithNoAdvanceNotice()
    {
        var policy = RestartPolicyResolver.For("Meeting Rooms", Fleet, Rules);

        Assert.Equal("exempt", policy.Treatment);
        Assert.Equal(0, policy.AdvanceNoticeHours);
    }

    [Fact]
    public void ThePolicyCarriesTheFleetsNumbers_ChangedBySavingThem()
    {
        var custom = RestartPolicySettings.Create(8, "23:00-04:00", ["1h"], 12, 45, 10, true);

        var policy = RestartPolicyResolver.For(null, custom, []);

        Assert.Equal((8, "23:00-04:00", 12, 45, 10, true, "standard", 0),
            (policy.DeadlineHours, policy.QuietHours, policy.BusyExtensionHours, policy.FinalWarningMinutes, policy.CountdownMinutes, policy.DeferDuringCalls, policy.Treatment, policy.AdvanceNoticeHours));
        Assert.Equal(["1h"], policy.SnoozeOptions);
    }

    /// <summary>An agent older than Windows 0.78.0 reads only <c>deadlineDays</c>, refuses 0 and falls back to 3 days. Rounding
    /// up keeps it at or after the real deadline: never a restart sooner than the administrator chose.</summary>
    [Theory]
    [InlineData(1, 1)]
    [InlineData(8, 1)]
    [InlineData(24, 1)]
    [InlineData(25, 2)]
    [InlineData(72, 3)]
    [InlineData(1440, 60)]
    public void AnOlderAgentIsSentTheDeadlineInWholeDays_RoundedUp(int hours, int days) =>
        Assert.Equal(days, RestartPolicyResolver.For(null, RestartPolicySettings.Create(hours, "22:00-05:00", ["1h"], 24, 30, 5, true), []).DeadlineDays);
}

public class RestartPolicyValidationTests
{
    private readonly UpdateRestartPolicySettingsCommandValidator _validator = new();

    private static UpdateRestartPolicySettingsCommand Valid(params RestartDepartmentRuleInput[] rules) =>
        new(72, "22:00-05:00", ["1h", "4h", "tonight"], 24, 30, 5, true, rules);

    [Fact]
    public void TheDefaultsAndAnAdvanceNoticeRuleAreValid()
    {
        Assert.True(_validator.Validate(Valid()).IsValid);
        Assert.True(_validator.Validate(Valid(new RestartDepartmentRuleInput("Engineering", RestartTreatment.AdvanceNotice, 7, 48))).IsValid);
    }

    [Theory]
    [InlineData("")]
    [InlineData("22:00")]
    [InlineData("22:00-22:00")]
    [InlineData("25:00-05:00")]
    [InlineData("22:60-05:00")]
    [InlineData("10pm-5am")]
    [InlineData("08:00-18:00")]   // a working day, not a night
    [InlineData("12:00-13:00")]   // a lunch break: a locked laptop would restart at midday
    [InlineData("18:00-05:00")]   // 11 hours: longer than the 10 allowed
    [InlineData("10:00-02:00")]   // starts in the morning
    [InlineData("02:00-12:00")]   // starts late enough and is 10 hours, but ends at midday
    [InlineData("01:00-09:00")]   // ends after 08:00
    public void BadQuietHoursAreRefused(string quietHours) =>
        Assert.False(_validator.Validate(Valid() with { QuietHours = quietHours }).IsValid);

    [Theory]
    [InlineData("22:00-05:00")]
    [InlineData("18:00-04:00")]   // exactly 10 hours
    [InlineData("02:00-06:00")]   // starts at the latest allowed hour
    [InlineData("23:00-23:30")]
    public void NightTimeQuietHoursAreAccepted(string quietHours)
    {
        Assert.True(_validator.Validate(Valid() with { QuietHours = quietHours }).IsValid);
        Assert.True(RestartPolicySettings.IsValidQuietHours(quietHours));
    }

    [Fact]
    public void TheSafetyLimitsAreHeldByTheEntityAsWellAsTheValidator()
    {
        string[] one = ["1h"];
        Assert.Throws<DomainException>(() => RestartPolicySettings.Create(-1, "22:00-05:00", one, 24, 30, 5, true));   // deadline below 0
        Assert.Throws<DomainException>(() => RestartPolicySettings.Create(3, "22:00-05:00", one, 24, 30, -1, true));   // countdown below 0
        Assert.Throws<DomainException>(() => RestartPolicySettings.Create(3, "12:00-13:00", one, 24, 30, 5, true));   // not a night
        Assert.Throws<DomainException>(() => RestartPolicySettings.Create(3, "22:00-05:00", [], 24, 30, 5, true));    // no snooze offered
        Assert.Throws<DomainException>(() => RestartPolicySettings.Create(3, "22:00-05:00", one, 24, 30, 5, false));  // hold for calls off
        Assert.Throws<DomainException>(() => RestartDepartmentRule.Create("Engineering", RestartTreatment.AdvanceNotice, -1, 24));
    }

    [Fact]
    public void ASnoozeListThatIsMissingIsABadRequestNotAnError() =>
        Assert.False(_validator.Validate(Valid() with { SnoozeOptions = null! }).IsValid);

    [Fact]
    public void ValuesOutsideTheirLimitsAreRefused()
    {
        Assert.False(_validator.Validate(Valid() with { CountdownMinutes = -1 }).IsValid);
        Assert.False(_validator.Validate(Valid() with { DeferDuringCalls = false }).IsValid);
        Assert.False(_validator.Validate(Valid(new RestartDepartmentRuleInput("Engineering", RestartTreatment.AdvanceNotice, -1, 24))).IsValid);
        Assert.False(_validator.Validate(Valid() with { DeadlineHours = -1 }).IsValid);
        Assert.False(_validator.Validate(Valid() with { DeadlineHours = 1441 }).IsValid);
        Assert.False(_validator.Validate(Valid() with { BusyExtensionHours = -1 }).IsValid);
        Assert.False(_validator.Validate(Valid() with { FinalWarningMinutes = -1 }).IsValid);
        Assert.False(_validator.Validate(Valid() with { CountdownMinutes = 31 }).IsValid);
        Assert.False(_validator.Validate(Valid() with { SnoozeOptions = ["2h"] }).IsValid);
        Assert.False(_validator.Validate(Valid() with { SnoozeOptions = ["1h", "1h"] }).IsValid);
        Assert.False(_validator.Validate(Valid() with { SnoozeOptions = [] }).IsValid, "at least one snooze option is required");
        Assert.False(_validator.Validate(Valid() with { Rollout = (RestartRollout)7 }).IsValid);
        Assert.True(_validator.Validate(Valid() with { Rollout = RestartRollout.Enforce }).IsValid);
        Assert.False(_validator.Validate(Valid() with { MaxUptimeDays = -1 }).IsValid);
        Assert.False(_validator.Validate(Valid() with { MaxUptimeDays = 91 }).IsValid);
        Assert.True(_validator.Validate(Valid() with { MaxUptimeDays = 7 }).IsValid);
        Assert.True(_validator.Validate(Valid() with { DeadlineHours = 8 }).IsValid, "an RMM's 8 hours");
        Assert.True(_validator.Validate(Valid() with { BusyExtensionHours = 0 }).IsValid, "no extension: the restart happens at the deadline");
        Assert.Equal(0, RestartPolicySettings.Create(8, "22:00-05:00", ["1h"], 0, 30, 5, true).BusyExtensionHours);
    }

    [Fact]
    public void ZeroMeansAsSoonAsReady_ForTheDeadlineTheFinalWarningAndTheCountdown()
    {
        Assert.True(_validator.Validate(Valid() with { DeadlineHours = 0 }).IsValid);
        Assert.True(_validator.Validate(Valid() with { FinalWarningMinutes = 0 }).IsValid);
        Assert.True(_validator.Validate(Valid() with { CountdownMinutes = 0 }).IsValid);
        Assert.True(_validator.Validate(Valid() with { DeadlineHours = 0, FinalWarningMinutes = 0, CountdownMinutes = 0 }).IsValid);
        Assert.False(_validator.Validate(Valid() with { DeadlineHours = -1 }).IsValid);
        Assert.False(_validator.Validate(Valid() with { FinalWarningMinutes = -1 }).IsValid);
        Assert.False(_validator.Validate(Valid() with { CountdownMinutes = -1 }).IsValid);

        var settings = RestartPolicySettings.Create(0, "22:00-05:00", ["1h"], 24, 0, 0, true);
        Assert.Equal((0, 0, 0), (settings.DeadlineHours, settings.FinalWarningMinutes, settings.CountdownMinutes));
        Assert.Throws<DomainException>(() => RestartPolicySettings.Create(-1, "22:00-05:00", ["1h"], 24, 30, 5, true));
        Assert.Throws<DomainException>(() => RestartPolicySettings.Create(8, "22:00-05:00", ["1h"], 24, -1, 5, true));
        Assert.Throws<DomainException>(() => RestartPolicySettings.Create(8, "22:00-05:00", ["1h"], 24, 30, -1, true));

        Assert.Equal(0, RestartDepartmentRule.Create("Engineering", RestartTreatment.AdvanceNotice, 0, 24).DeadlineHours);
        Assert.True(_validator.Validate(Valid(new RestartDepartmentRuleInput("Engineering", RestartTreatment.AdvanceNotice, 0, 24))).IsValid);
    }

    [Fact]
    public void AnOlderAgentIsSentZeroDaysForAZeroDeadline_SoItKeepsItsOwnDefault() =>
        Assert.Equal(0, RestartPolicySettings.DeadlineDaysForOlderAgents(0));

    [Fact]
    public void RuleProblemsAreRefused_AndADepartmentCanHaveOnlyOneRule()
    {
        Assert.False(_validator.Validate(Valid(new RestartDepartmentRuleInput("", RestartTreatment.AdvanceNotice, null, 24))).IsValid);
        Assert.False(_validator.Validate(Valid(new RestartDepartmentRuleInput("Eng", RestartTreatment.AdvanceNotice, -1, 24))).IsValid);
        Assert.False(_validator.Validate(Valid(new RestartDepartmentRuleInput("Eng", RestartTreatment.AdvanceNotice, null, 0))).IsValid);
        Assert.False(_validator.Validate(Valid(new RestartDepartmentRuleInput("Eng", (RestartTreatment)99, null, 24))).IsValid);
        Assert.False(_validator.Validate(Valid(
            new RestartDepartmentRuleInput("Engineering", RestartTreatment.AdvanceNotice, null, 24),
            new RestartDepartmentRuleInput(" engineering ", RestartTreatment.Exempt, null, 24))).IsValid);
    }

    [Fact]
    public void TheDomainRefusesTheSameThings()
    {
        Assert.Throws<DomainException>(() => RestartPolicySettings.Create(0, "22:00-05:00", [], 24, 30, 5, true));
        Assert.Throws<DomainException>(() => RestartPolicySettings.Create(3, "nope", [], 24, 30, 5, true));
        Assert.Throws<DomainException>(() => RestartDepartmentRule.Create("  ", RestartTreatment.Exempt, null, 24));
        Assert.Equal("Engineering", RestartDepartmentRule.Create("  Engineering ", RestartTreatment.Exempt, null, 24).Department);
    }
}

public class RestartPolicyHandlerTests
{
    private readonly Mock<IRestartPolicyRepository> _repository = new();
    private readonly Mock<IHostRepository> _hosts = new();
    private readonly Mock<IUnitOfWork> _unit = new();

    private static Host HostIn(string name, string? department)
    {
        var host = new Host(name, $"S-{name}", "Windows 11 Pro 25H2 (26200)");
        host.SetProfile(department: department);
        return host;
    }

    [Fact]
    public async Task NothingSavedYetReadsAsTheDefaults_WithTheDepartmentsInUse()
    {
        _repository.Setup(r => r.GetSettingsAsync(It.IsAny<CancellationToken>())).ReturnsAsync((RestartPolicySettings?)null);
        _repository.Setup(r => r.GetRulesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _hosts.Setup(r => r.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync([HostIn("a", "Engineering"), HostIn("b", "engineering "), HostIn("c", "IT"), HostIn("d", null)]);

        var dto = await new GetRestartPolicySettingsQueryHandler(_repository.Object, _hosts.Object).Handle(new GetRestartPolicySettingsQuery(), CancellationToken.None);

        Assert.Equal(72, dto.DeadlineHours);
        Assert.Equal(["Engineering", "IT"], dto.KnownDepartments);
        Assert.Empty(dto.DepartmentRules);
    }

    [Fact]
    public async Task SavingTheFirstTimeAddsTheSettings_AndReplacesTheRules()
    {
        RestartPolicySettings? added = null;
        IReadOnlyList<RestartDepartmentRule>? replaced = null;
        _repository.Setup(r => r.GetSettingsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => added);
        _repository.Setup(r => r.AddSettingsAsync(It.IsAny<RestartPolicySettings>(), It.IsAny<CancellationToken>()))
            .Callback<RestartPolicySettings, CancellationToken>((s, _) => added = s).Returns(Task.CompletedTask);
        _repository.Setup(r => r.ReplaceRulesAsync(It.IsAny<IReadOnlyList<RestartDepartmentRule>>(), It.IsAny<CancellationToken>()))
            .Callback<IReadOnlyList<RestartDepartmentRule>, CancellationToken>((rules, _) => replaced = rules).Returns(Task.CompletedTask);
        _repository.Setup(r => r.GetRulesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => replaced ?? []);
        _hosts.Setup(r => r.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);

        var dto = await new UpdateRestartPolicySettingsCommandHandler(_repository.Object, _hosts.Object, _unit.Object).Handle(
            new UpdateRestartPolicySettingsCommand(8, "23:00-04:00", ["1h"], 12, 45, 10, true, [new("Engineering", RestartTreatment.AdvanceNotice, 168, 48)], RestartRollout.Prompts, 7),
            CancellationToken.None);

        Assert.Equal(8, added!.DeadlineHours);
        Assert.Equal("1h", added.SnoozeOptions);
        Assert.Equal((RestartRollout.Prompts, RestartRollout.Prompts), (added.Rollout, dto.Rollout));
        Assert.Equal((7, 7), (added.MaxUptimeDays, dto.MaxUptimeDays));
        Assert.Equal("Engineering", Assert.Single(replaced!).Department);
        Assert.Equal(new RestartDepartmentRuleDto("Engineering", RestartTreatment.AdvanceNotice, 168, 48), Assert.Single(dto.DepartmentRules));
        _unit.Verify(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task SavingAgainUpdatesTheSameSettings()
    {
        var existing = RestartPolicySettings.Defaults();
        existing.SetRollout(RestartRollout.Enforce);
        existing.SetMaxUptimeDays(7);
        _repository.Setup(r => r.GetSettingsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(existing);
        _repository.Setup(r => r.GetRulesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _hosts.Setup(r => r.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);

        await new UpdateRestartPolicySettingsCommandHandler(_repository.Object, _hosts.Object, _unit.Object).Handle(
            new UpdateRestartPolicySettingsCommand(10, "22:00-05:00", ["1h", "4h", "tonight"], 24, 30, 5, true, []), CancellationToken.None);

        Assert.Equal(10, existing.DeadlineHours);
        // A request that names no rollout switches it off rather than leaving whatever was there.
        Assert.Equal(RestartRollout.Off, existing.Rollout);
        Assert.Equal(0, existing.MaxUptimeDays);
        _repository.Verify(r => r.AddSettingsAsync(It.IsAny<RestartPolicySettings>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}

/// <summary>What the agent is sent: its own resolved policy in the check-in response, never the department.</summary>
public class RestartPolicyInCheckInTests
{
    private static async Task<CreateHostResult> CheckIn(string os, string? department, IReadOnlyList<RestartDepartmentRule> rules)
    {
        var host = new Host("pc", "S1", os);
        host.SetProfile(department: department);
        var hosts = new Mock<IHostRepository>();
        hosts.Setup(r => r.GetBySerialNumberAsync("S1", It.IsAny<CancellationToken>())).ReturnsAsync(host);
        var policy = new Mock<IRestartPolicyRepository>();
        policy.Setup(r => r.GetSettingsAsync(It.IsAny<CancellationToken>())).ReturnsAsync((RestartPolicySettings?)null);
        policy.Setup(r => r.GetRulesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(rules);

        return await new CreateHostCommandHandler(hosts.Object, Mock.Of<IUnitOfWork>(), Mock.Of<ICheckInLoadBalancer>(), Mock.Of<IPatchFailureRepository>(), policy.Object, CheckInDoubles.Baselines(), Mock.Of<ILocationSettingsRepository>())
            .Handle(new CreateHostCommand("pc", "S1", CheckInMinute: 7, OperatingSystem: os), CancellationToken.None);
    }

    [Fact]
    public async Task AWindowsHostInADepartmentWithARuleIsToldItsOwnPolicy_AndItsDepartmentIsNotInTheAnswer()
    {
        var result = await CheckIn("Windows 11 Pro 25H2 (26200)", "Engineering", [RestartDepartmentRule.Create("engineering", RestartTreatment.AdvanceNotice, 168, 48)]);

        Assert.Equal("advance-notice", result.RestartPolicy!.Treatment);
        Assert.Equal((168, 7), (result.RestartPolicy.DeadlineHours, result.RestartPolicy.DeadlineDays));
        // Both on the wire: 0.78.0 and later read the hours, and an older agent needs the days to parse the answer at all.
        var json = System.Text.Json.JsonSerializer.Serialize(result.RestartPolicy, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        Assert.Contains("\"deadlineHours\":168", json);
        Assert.Contains("\"deadlineDays\":7", json);
        Assert.Equal(48, result.RestartPolicy.AdvanceNoticeHours);
        Assert.Null(result.Host.Department);
        Assert.DoesNotContain("Engineering", System.Text.Json.JsonSerializer.Serialize(result));
    }

    [Fact]
    public async Task AWindowsHostInNoRuleGetsTheStandardPolicy()
    {
        var result = await CheckIn("Windows 11 Pro 25H2 (26200)", "Sales", [RestartDepartmentRule.Create("Engineering", RestartTreatment.AdvanceNotice, null, 24)]);

        Assert.Equal("standard", result.RestartPolicy!.Treatment);
    }

    [Theory]
    [InlineData("macOS 15.1")]
    [InlineData("Ubuntu 24.04")]
    public async Task OnlyWindowsHostsAreSentOne(string os) => Assert.Null((await CheckIn(os, "Engineering", [])).RestartPolicy);
}
