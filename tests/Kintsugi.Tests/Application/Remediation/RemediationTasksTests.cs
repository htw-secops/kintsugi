using Kintsugi.Application.Autonomy;
using Kintsugi.Application.Remediation;
using Kintsugi.Application.Vulnerabilities;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Tests.Application.Remediation;

public class RemediationTasksTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);

    private static ExposedApplicationDto App(string name, bool exploited, ExposureCriticality criticality, ExposureRoute route = ExposureRoute.KintsugiPatches, string? owner = null) =>
        new(name, route, owner, null, criticality, 9.8, "CVE-2026-0001", 3, exploited, false, 4);

    private static RemediationInputs Input(
        IReadOnlyList<ExposedApplicationDto>? apps = null, int devices = 0, int mappings = 0, int scripts = 0, IReadOnlyList<AutonomyCauseDto>? causes = null) =>
        new(apps ?? [], devices, mappings, scripts, causes ?? []);

    private static AutonomyCauseDto Cause(string key, int devices) =>
        new(key, "The installer reported a fatal error", "failure", true, devices, 10, 5, "It failed", null, 0, 0);

    [Fact]
    public void ASignedFix_ShowsWaitingForDevices_AndStillComesBackIfStarted()
    {
        var chrome = App("Chrome", true, ExposureCriticality.Critical) with { FixApproved = true };
        Assert.Equal("waiting", RemediationTasks.Build(Input(apps: [chrome]), [], Now).Single().Status);

        var started = RemediationTaskState.Create("app:chrome", "Update Chrome", "kev");
        started.Start("someone", Now);
        Assert.Equal("inProgress", RemediationTasks.Build(Input(apps: [chrome]), [started], Now).Single().Status);

        Assert.Equal("open", RemediationTasks.Build(Input(apps: [App("Chrome", true, ExposureCriticality.Critical)]), [], Now).Single().Status);
    }

    [Fact]
    public void EachTaskSaysWhoHasToAct()
    {
        var waiting = App("Chrome", true, ExposureCriticality.Critical) with { FixApproved = true };
        var unsigned = App("Zoom", false, ExposureCriticality.High);
        var tasks = RemediationTasks.Build(Input(apps: [waiting, unsigned], scripts: 1,
            causes: [Cause("disconnected", 3), Cause("failure:installer", 2), Cause("restart", 1)]), [], Now);

        Assert.Equal("automatic", tasks.Single(t => t.Key == "app:chrome").Needs);       // fix signed, devices only need time
        Assert.Equal("person", tasks.Single(t => t.Key == "app:zoom").Needs);            // no signed fix yet
        Assert.Equal("person", tasks.Single(t => t.Key == "scripts:unsigned").Needs);
        Assert.Equal("automatic", tasks.Single(t => t.Key == "cause:disconnected").Needs);
        Assert.Equal("person", tasks.Single(t => t.Key == "cause:failure:installer").Needs);
        Assert.Equal("automatic", tasks.Single(t => t.Key == "cause:restart").Needs);
    }

    [Fact]
    public void ATaskTheCheckClosedIsDoneAndSaysSo()
    {
        var state = RemediationTaskState.Create("app:chrome", "Update Chrome", "kev");
        state.MarkDone(RemediationTasks.CheckOwner, Now);

        var task = Assert.Single(RemediationTasks.Build(Input(), [state], Now));
        Assert.Equal(("done", true), (task.Needs, task.ClosedByCheck));
    }

    [Fact]
    public void ExploitedGoesInNow_AHighScoreInNext_AndEachTaskNamesItsFix()
    {
        var tasks = RemediationTasks.Build(Input(
            apps: [App("Chrome", true, ExposureCriticality.Critical), App("Zoom", false, ExposureCriticality.High), App("7-Zip", false, ExposureCriticality.Low),
                   App("Office", false, ExposureCriticality.Low, ExposureRoute.ManagedElsewhere, "NinjaOne")]),
            [], Now);

        Assert.Equal("now", tasks.Single(t => t.Key == "app:chrome").Group);
        Assert.Equal("kev", tasks.Single(t => t.Key == "app:chrome").Kind);
        Assert.Equal("next", tasks.Single(t => t.Key == "app:zoom").Group);
        Assert.Equal("later", tasks.Single(t => t.Key == "app:7-zip").Group);
        var office = tasks.Single(t => t.Key == "app:office");
        Assert.Equal("Ask NinjaOne to fix Office", office.Title);
        Assert.Equal("vendor", office.FixKind);
        Assert.Equal("Office", office.Target);   // so the web can open that application
    }

    [Fact]
    public void DevicesMappingsScriptsAndCausesBecomeTasks_AndDisconnectedIsBlocked()
    {
        var tasks = RemediationTasks.Build(Input(devices: 5, mappings: 2, scripts: 1,
            causes: [Cause("disconnected", 42), Cause("failure:installer", 18), Cause("maintenance", 0)]), [], Now);

        Assert.Equal("now", tasks.Single(t => t.Key == "devices:kev").Group);
        Assert.Equal("Confirm 2 CVE mappings", tasks.Single(t => t.Key == "mapping:awaiting").Title);
        Assert.Equal("Review and sign 1 script", tasks.Single(t => t.Key == "scripts:unsigned").Title);
        var blocked = tasks.Single(t => t.Key == "cause:disconnected");
        Assert.Equal(("blocked", "blocked"), (blocked.Group, blocked.Status));
        Assert.Equal(5, tasks.Count);   // the empty maintenance cause is not a task
    }

    [Fact]
    public void UnavailableKevReadingLeavesOtherWorkVisible()
    {
        var input = Input(scripts: 2) with { DevicesWithExploitedCve = null };
        var task = Assert.Single(RemediationTasks.Build(input, [], Now));
        Assert.Equal("scripts:unsigned", task.Key);
    }

    [Fact]
    public void WhatAnAdministratorDidIsRemembered()
    {
        var started = RemediationTaskState.Create("app:chrome", "Update Chrome", "kev");
        started.Start("Roman", Now);
        var doneToday = RemediationTaskState.Create("app:zoom", "Update Zoom", "cve");
        doneToday.MarkDone("Roman", Now);
        var doneBefore = RemediationTaskState.Create("app:7-zip", "Update 7-Zip", "cve");
        doneBefore.MarkDone("Roman", Now.AddDays(-2));
        var gone = RemediationTaskState.Create("app:slack", "Update Slack", "cve");
        gone.MarkDone("Roman", Now);

        var tasks = RemediationTasks.Build(
            Input(apps: [App("Chrome", true, ExposureCriticality.Critical), App("Zoom", false, ExposureCriticality.High), App("7-Zip", false, ExposureCriticality.Low)]),
            [started, doneToday, doneBefore, gone], Now);

        var chrome = tasks.Single(t => t.Key == "app:chrome");
        Assert.Equal(("inProgress", "Roman"), (chrome.Status, chrome.Owner));
        Assert.Equal(("done", "done"), (tasks.Single(t => t.Key == "app:zoom").Group, tasks.Single(t => t.Key == "app:zoom").Status));
        var again = tasks.Single(t => t.Key == "app:7-zip");
        Assert.True(again.Reopened);
        Assert.Equal("open", again.Status);
        // Done today, and the problem has gone: still listed, as done.
        var slack = tasks.Single(t => t.Key == "app:slack");
        Assert.Equal(("done", "Update Slack"), (slack.Group, slack.Title));
    }

    [Fact]
    public void DoneTodayIsTheSydneyDay_NotTheUtcDay()
    {
        // 18 Dec, 02:00 in Sydney (15:00 UTC on the 17th).
        var now = new DateTimeOffset(2026, 12, 17, 15, 0, 0, TimeSpan.Zero);
        var lateYesterday = RemediationTaskState.Create("app:zoom", "Update Zoom", "cve");
        lateYesterday.MarkDone("Roman", new DateTimeOffset(2026, 12, 17, 10, 0, 0, TimeSpan.Zero));   // 21:00 on the 17th in Sydney
        var earlyToday = RemediationTaskState.Create("app:7-zip", "Update 7-Zip", "cve");
        earlyToday.MarkDone("Roman", new DateTimeOffset(2026, 12, 17, 13, 30, 0, TimeSpan.Zero));     // 00:30 on the 18th in Sydney

        var tasks = RemediationTasks.Build(
            Input(apps: [App("Zoom", false, ExposureCriticality.High), App("7-Zip", false, ExposureCriticality.Low)]),
            [lateYesterday, earlyToday], now);

        Assert.True(tasks.Single(t => t.Key == "app:zoom").Reopened);
        Assert.Equal("done", tasks.Single(t => t.Key == "app:7-zip").Status);
    }
}
