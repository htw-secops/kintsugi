using MediatR;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Moq;
using Kintsugi.Application.SoftwareTitles;
using Kintsugi.Application.SoftwareTitles.Commands.AssignSoftwareTitle;
using Kintsugi.Application.SoftwareTitles.Queries.GetSoftware;
using Kintsugi.Application.UpgradePaths;
using Kintsugi.Application.UpgradePaths.Queries.GetUpgradeStatuses;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;
using Kintsugi.Domain.Exceptions;
using Kintsugi.Infrastructure.Persistence.Migrations;

namespace Kintsugi.Tests.Application.SoftwareTitles;

/// <summary>
/// IP-1179: "all hosts except these" on a software title. An exempt host is neither served the title's action nor counted
/// pending; every other host, one that enrols later included, still is; titles stored before exclusions are unchanged.
/// </summary>
public class TitleExclusionTests
{
    private const string App = "ChatGPT desktop app";

    private readonly SoftwareTestbed _bed = new();
    private readonly Mock<ISender> _sender = new();

    public TitleExclusionTests()
    {
        _sender.Setup(s => s.Send(It.IsAny<GetSoftwareQuery>(), It.IsAny<CancellationToken>()))
            .Returns((GetSoftwareQuery q, CancellationToken ct) => Query().Handle(q, ct));
    }

    private GetSoftwareQueryHandler Query() => new(_bed.Titles, _bed.Secrets, _bed.Hosts, _bed.Installed, _bed.Failures, _bed.UpgradePaths);

    private AssignSoftwareTitleCommandHandler Assign() => new(_bed.Titles, _bed.Hosts, _bed.Context, _sender.Object);

    private Host AddHost(string name, string os = "Windows 11 Pro")
    {
        var host = new Host(name, "SERIAL-" + name, os);
        _bed.Context.Hosts.Add(host);
        _bed.Context.SaveChanges();
        return host;
    }

    /// <summary>A signed Prohibited custom title, detected as "OpenAI.Codex", with its signed removal script.</summary>
    private SoftwareTitle ProhibitedTitle()
    {
        _bed.Script(App, "Windows", SoftwareTestbed.ActionScript, signed: true);
        return _bed.AddTitle(
            SoftwareTitle.Create(App, "Windows", null, "Windows", null, "OpenAI.Codex", SoftwareMode.Prohibited, [], "admin"),
            assign: false);
    }

    private async Task<IReadOnlyList<UpgradeStatusDto>> WorkListAsync(string serial = "SERIAL-1") =>
        await new GetUpgradeStatusesQueryHandler(_bed.UpgradePaths, _bed.Hosts, _bed.Installed, _bed.Titles, _bed.Secrets, _bed.ForcedRuns, _bed.Failures, _bed.Printers)
            .Handle(new GetUpgradeStatusesQuery(serial), CancellationToken.None);

    // ---- The rule ----

    [Fact]
    public void AnExcludedHost_IsNotAssigned_AndEveryOtherHost_IncludingOneThatEnrolsLater_Is()
    {
        var title = SoftwareTitle.Create(App, "Windows", null, "Windows", null, null, SoftwareMode.Prohibited, [], "admin");
        var exempt = Guid.NewGuid();
        var other = Guid.NewGuid();

        title.Assign(true, [], "admin", [exempt]);

        Assert.False(title.IsAssignedTo(exempt, "Windows", HostRole.EndUserDevice));
        Assert.True(title.IsAssignedTo(other, "Windows", HostRole.EndUserDevice));
        Assert.True(title.IsAssignedTo(Guid.NewGuid(), "Windows", HostRole.EndUserDevice), "a host enrolled after the assignment is covered");
        Assert.False(title.AppliesTo(exempt, "Windows", HostRole.EndUserDevice, []));
    }

    [Fact]
    public void Exclusions_AreRefusedWithoutAllHosts_AndForAHostThatIsAlsoNamed()
    {
        var title = SoftwareTitle.Create(App, "Windows", null, "Windows", null, null, SoftwareMode.Prohibited, [], "admin");
        var host = Guid.NewGuid();

        var named = Assert.Throws<DomainException>(() => title.Assign(false, [Guid.NewGuid()], "admin", [host]));
        Assert.Equal(SoftwareTitle.ExclusionsNeedAllHosts, named.Message);
        Assert.Throws<DomainException>(() => title.Assign(true, [host], "admin", [host]));
        Assert.False(title.AssignedToAllHosts);
        Assert.Empty(title.ExcludedHostIds);
    }

    [Fact]
    public void ANewAssignment_ReplacesTheExclusions()
    {
        var title = SoftwareTitle.Create(App, "Windows", null, "Windows", null, null, SoftwareMode.Prohibited, [], "admin");
        var host = Guid.NewGuid();
        title.Assign(true, [], "admin", [host]);

        title.Assign(true, [], "admin");

        Assert.Empty(title.ExcludedHostIds);
        Assert.True(title.IsAssignedTo(host, "Windows", HostRole.EndUserDevice));
    }

    [Fact]
    public void Exclusions_DoNotChangeTheSignedActionText()
    {
        var title = SoftwareTitle.Create(App, "Windows", null, "Windows", null, "OpenAI.Codex", SoftwareMode.Prohibited, [], "admin");
        title.Assign(true, [], "admin");
        var before = title.CanonicalActionText();

        title.Assign(true, [], "admin", [Guid.NewGuid(), Guid.NewGuid()]);

        Assert.Equal(before, title.CanonicalActionText());
        Assert.Equal("kintsugi-action-v1\nUninstall\n\n" + App + "\n" + App + "\n", before);
    }

    // ---- The work list: served or not ----

    [Fact]
    public async Task AnExemptHostWithTheApp_IsNotServedTheRemoval_AndAHostThatIsNotExempt_Is()
    {
        var title = ProhibitedTitle();
        var developer = AddHost("dev-1");
        _bed.Install("OpenAI.Codex");
        _bed.Install("OpenAI.Codex", host: developer);
        title.Assign(true, [], "admin", [developer.Id]);
        _bed.Context.SaveChanges();

        var served = Assert.Single(await WorkListAsync(), r => r.Action is not null);
        Assert.Equal(("Uninstall", App), (served.Action, served.ApplicationName));
        Assert.DoesNotContain(await WorkListAsync("SERIAL-dev-1"), r => r.Action is not null);
    }

    // ---- The Software screen: counted or not ----

    [Fact]
    public async Task AnExemptHost_IsNotCounted_AndTheScreenNamesIt()
    {
        var title = ProhibitedTitle();
        var developer = AddHost("dev-1");
        AddHost("clean-1");
        _bed.Install("OpenAI.Codex");                         // pc-1: pending
        _bed.Install("OpenAI.Codex", host: developer);        // exempt: not counted
        title.Assign(true, [], "admin", [developer.Id]);
        _bed.Context.SaveChanges();

        var dto = Assert.Single((await Query().Handle(new GetSoftwareQuery(), CancellationToken.None)).Titles);

        Assert.Equal((1, 1, 0), (dto.CompliantCount, dto.PendingCount, dto.FailedCount));
        Assert.True(dto.AssignedToAll);
        Assert.Equal(["dev-1"], dto.ExcludedHostNames);

        var developerState = SoftwareCompliance.StateOf(title, developer, [new InstalledApplication(developer.Id, "OpenAI.Codex", "1.0", null)], false);
        Assert.Equal(SoftwareHostState.NotAssigned, developerState);
    }

    // ---- The command: by host name, checked like the named hosts ----

    [Fact]
    public async Task Assign_TakesExemptHostsByName_AndChecksThemLikeNamedHosts()
    {
        var title = ProhibitedTitle();
        AddHost("dev-1");
        AddHost("mac-1", "macOS 15.1");

        var refused = await Assert.ThrowsAsync<DomainException>(() => Assign().Handle(
            new AssignSoftwareTitleCommand(title.Id, true, [], "admin@example.com", ["dev-1", "mac-1", "nope"]), CancellationToken.None));
        Assert.Contains("mac-1", refused.Message);
        Assert.Contains("nope", refused.Message);
        Assert.Contains("Nothing was assigned", refused.Message);
        Assert.Empty(title.ExcludedHostIds);
        Assert.False(title.AssignedToAllHosts);

        var screen = await Assign().Handle(
            new AssignSoftwareTitleCommand(title.Id, true, [], "admin@example.com", ["dev-1"]), CancellationToken.None);

        Assert.True(title.AssignedToAllHosts);
        Assert.Equal(["dev-1"], Assert.Single(screen.Titles).ExcludedHostNames);
    }

    [Fact]
    public async Task Assign_RefusesExemptHostsWithANamedList_RatherThanIgnoringThem()
    {
        var title = ProhibitedTitle();
        AddHost("dev-1");

        var refused = await Assert.ThrowsAsync<DomainException>(() => Assign().Handle(
            new AssignSoftwareTitleCommand(title.Id, false, ["pc-1"], "admin@example.com", ["dev-1"]), CancellationToken.None));
        Assert.Contains("all hosts", refused.Message);
        Assert.Empty(title.AssignedHostIds);

        var validation = new AssignSoftwareTitleCommandValidator().Validate(
            new AssignSoftwareTitleCommand(title.Id, false, ["pc-1"], null, ["dev-1"]));
        Assert.False(validation.IsValid);
        Assert.Contains(validation.Errors, e => e.PropertyName == nameof(AssignSoftwareTitleCommand.ExcludedHostNames));
    }

    [Fact]
    public async Task Assign_WithoutExemptHosts_BehavesAsBefore()
    {
        var title = ProhibitedTitle();

        var screen = await Assign().Handle(new AssignSoftwareTitleCommand(title.Id, true, [], "admin@example.com"), CancellationToken.None);

        Assert.True(title.AssignedToAllHosts);
        Assert.Empty(title.ExcludedHostIds);
        Assert.Empty(Assert.Single(screen.Titles).ExcludedHostNames);
    }

    // ---- Titles stored before exclusions ----

    [Fact]
    public void TheMigration_GivesEveryExistingTitleNoExclusions()
    {
        var column = Assert.Single(new AddSoftwareTitleExclusions().UpOperations.OfType<AddColumnOperation>());

        Assert.Equal(("software_titles", "ExcludedHostIds"), (column.Table, column.Name));
        Assert.False(column.IsNullable);
        Assert.Equal("'{}'::uuid[]", column.DefaultValueSql);
        Assert.Single(new AddSoftwareTitleExclusions().UpOperations);
    }
}
