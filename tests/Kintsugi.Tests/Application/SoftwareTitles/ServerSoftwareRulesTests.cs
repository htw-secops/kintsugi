using MediatR;
using Moq;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.ForcedPatchRuns;
using Kintsugi.Application.ForcedPatchRuns.Commands.RequestForcedPatchRuns;
using Kintsugi.Application.SoftwareTitles;
using Kintsugi.Application.SoftwareTitles.Commands.AssignSoftwareTitle;
using Kintsugi.Application.SoftwareTitles.Commands.CreateSoftwareTitle;
using Kintsugi.Application.SoftwareTitles.Commands.InstallSoftwareTitleOnHost;
using Kintsugi.Application.SoftwareTitles.Queries.GetHostSoftware;
using Kintsugi.Application.SoftwareTitles.Queries.GetSoftware;
using Kintsugi.Application.UpgradePaths;
using Kintsugi.Application.UpgradePaths.Queries.GetUpgradeStatuses;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;
using Kintsugi.Domain.Exceptions;

namespace Kintsugi.Tests.Application.SoftwareTitles;

/// <summary>
/// IP-1141, "servers should have their own rules": a software title acts only on hosts of its own role. The end-user
/// set reaches no server — on the work list, in the Software screen's counts, through an assignment or a host-page push —
/// and the servers' set reaches no laptop. Every title here is made up; the repository is public.
/// </summary>
public class ServerSoftwareRulesTests
{
    private readonly SoftwareTestbed _bed = new();
    private readonly Mock<IArtifactSigningService> _signing = new();
    private readonly Mock<ISender> _sender = new();
    private readonly List<RequestForcedPatchRunsCommand> _forced = new();

    public ServerSoftwareRulesTests()
    {
        _signing.Setup(s => s.Sign(It.IsAny<string?>())).Returns<string?>(text => "signed:" + text);
        _sender.Setup(s => s.Send(It.IsAny<GetSoftwareQuery>(), It.IsAny<CancellationToken>()))
            .Returns<GetSoftwareQuery, CancellationToken>((q, ct) => Screen().Handle(q, ct));
        _sender.Setup(s => s.Send(It.IsAny<RequestForcedPatchRunsCommand>(), It.IsAny<CancellationToken>()))
            .Callback<IRequest<RequestForcedPatchRunsResult>, CancellationToken>((c, _) => _forced.Add((RequestForcedPatchRunsCommand)c))
            .ReturnsAsync(new RequestForcedPatchRunsResult(1, Array.Empty<string>()));
    }

    private GetSoftwareQueryHandler Screen() => new(_bed.Titles, _bed.Secrets, _bed.Hosts, _bed.Installed, _bed.Failures, _bed.UpgradePaths);

    private async Task<IReadOnlyList<UpgradeStatusDto>> WorkListAsync() =>
        await new GetUpgradeStatusesQueryHandler(_bed.UpgradePaths, _bed.Hosts, _bed.Installed, _bed.Titles, _bed.Secrets, _bed.ForcedRuns, _bed.Failures, _bed.Printers)
            .Handle(new GetUpgradeStatusesQuery("SERIAL-1"), CancellationToken.None);

    private static IEnumerable<string> ActionNames(IEnumerable<UpgradeStatusDto> rows) =>
        rows.Where(r => r.Action is not null).Select(r => r.ApplicationName).Order();

    /// <summary>A custom Windows title for every host of <paramref name="role"/>, with a signed script of its own.</summary>
    private SoftwareTitle Title(string name, SoftwareMode mode, HostRole role)
    {
        _bed.Script(name, "Windows", SoftwareTestbed.ActionScript, signed: true);
        var title = SoftwareTitle.Create(name, "Windows", null, "Windows", null, null, mode, [], "admin", role: role);
        title.Assign(true, [], "admin");
        return _bed.AddTitle(title, assign: false);
    }

    private void MakeTheHostAServer() => _bed.Host.RecordRole(isServer: true);

    // ---- The work list ----

    [Fact]
    public async Task AServer_GetsNoEndUserRows_AndDoesGetServersRows()
    {
        Title("Example Display Driver", SoftwareMode.Required, HostRole.EndUserDevice);
        Title("Example Remote Updater", SoftwareMode.Prohibited, HostRole.EndUserDevice);
        Title("Example Backup Agent", SoftwareMode.Required, HostRole.Server);
        _bed.Install("Example Remote Updater");
        MakeTheHostAServer();

        Assert.Equal(["Example Backup Agent"], ActionNames(await WorkListAsync()));
    }

    [Fact]
    public async Task AnEndUserDevice_GetsNoServersRows()
    {
        Title("Example Display Driver", SoftwareMode.Required, HostRole.EndUserDevice);
        Title("Example Backup Agent", SoftwareMode.Required, HostRole.Server);

        Assert.Equal(["Example Display Driver"], ActionNames(await WorkListAsync()));
    }

    [Fact]
    public async Task AHostWhoseRoleChanges_GetsTheOtherSet_OnItsNextWorkList()
    {
        Title("Example Display Driver", SoftwareMode.Required, HostRole.EndUserDevice);
        Title("Example Backup Agent", SoftwareMode.Required, HostRole.Server);
        Assert.Equal(["Example Display Driver"], ActionNames(await WorkListAsync()));

        MakeTheHostAServer();
        Assert.Equal(["Example Backup Agent"], ActionNames(await WorkListAsync()));

        _bed.Host.RecordRole(isServer: false);
        Assert.Equal(["Example Display Driver"], ActionNames(await WorkListAsync()));
    }

    [Fact]
    public async Task AHostNamedInAnEndUserTitle_LeavesItWhenItIsDetectedAsAServer()
    {
        _bed.Script("Example Display Driver", "Windows", SoftwareTestbed.ActionScript, signed: true);
        _bed.CustomTitle(SoftwareMode.Required, name: "Example Display Driver");   // names pc-1 by id
        Assert.Single(ActionNames(await WorkListAsync()));

        MakeTheHostAServer();

        Assert.Empty(ActionNames(await WorkListAsync()));
    }

    [Fact]
    public async Task APushOfAnEndUserTitle_IsNotServedToAServer()
    {
        var title = Title("Example Viewer", SoftwareMode.SelfService, HostRole.EndUserDevice);
        title.Assign(false, [], "admin");
        _bed.Context.SaveChanges();
        _bed.Push("Example Viewer");
        Assert.Single(ActionNames(await WorkListAsync()));

        MakeTheHostAServer();

        Assert.Empty(ActionNames(await WorkListAsync()));
    }

    [Fact]
    public async Task TwoTitlesOfOneNameAndPlatform_OneForEachRole_EachReachOnlyTheirOwn()
    {
        // They share the one script stored under (name, platform), so only the assignment and mode differ.
        _bed.Script("Example Agent", "Windows", SoftwareTestbed.ActionScript, signed: true);
        var endUser = SoftwareTitle.Create("Example Agent", "Windows", null, "Windows", null, null, SoftwareMode.Prohibited, [], "admin");
        endUser.Assign(true, [], "admin");
        _bed.AddTitle(endUser, assign: false);
        var server = SoftwareTitle.Create("Example Agent", "Windows", null, "Windows", null, null, SoftwareMode.Required, [], "admin", role: HostRole.Server);
        server.Assign(true, [], "admin");
        _bed.AddTitle(server, assign: false);

        Assert.Empty(ActionNames(await WorkListAsync()));                   // not installed, and the laptop's rule removes it

        MakeTheHostAServer();
        var row = Assert.Single(await WorkListAsync(), r => r.Action is not null);
        Assert.Equal(("Example Agent", SoftwareTitle.InstallAction), (row.ApplicationName, row.Action));
    }

    // ---- The Software screen ----

    [Fact]
    public async Task TheScreen_CountsOnlyHostsOfEachTitlesRole_AndSaysWhichRoleItIs()
    {
        var server = new Host("srv-1", "SERIAL-SRV", "Windows Server 2025 Datacenter");
        server.RecordRole(isServer: true);
        _bed.Context.Hosts.Add(server);
        _bed.Context.SaveChanges();
        Title("Example Display Driver", SoftwareMode.Required, HostRole.EndUserDevice);
        Title("Example Backup Agent", SoftwareMode.Required, HostRole.Server);

        var titles = (await Screen().Handle(new GetSoftwareQuery(), CancellationToken.None)).Titles.ToDictionary(t => t.Name);

        var endUser = titles["Example Display Driver"];
        Assert.Equal((HostRole.EndUserDevice, 0, 1), (endUser.Role, endUser.CompliantCount, endUser.PendingCount));
        var servers = titles["Example Backup Agent"];
        Assert.Equal((HostRole.Server, 0, 1), (servers.Role, servers.CompliantCount, servers.PendingCount));
        Assert.Equal(
            SoftwareHostState.NotAssigned,
            SoftwareCompliance.StateOf(_bed.Context.SoftwareTitles.Single(t => t.Name == "Example Display Driver"), server, [], false));
    }

    // ---- Creating and assigning ----

    private Task<SoftwareScreenDto> Create(string name, HostRole role) =>
        new CreateSoftwareTitleCommandHandler(_bed.Titles, _bed.Secrets, _bed.UpgradePaths, _signing.Object, _bed.Context, _sender.Object)
            .Handle(new CreateSoftwareTitleCommand(name, null, "Windows", null, null, SoftwareMode.Required, [], "admin@example.com", Role: role),
                CancellationToken.None);

    [Fact]
    public async Task Create_MakesATitleOfTheRoleAskedFor_AndAllowsOneNamePerRole()
    {
        await Create("Example Agent", HostRole.EndUserDevice);
        var screen = await Create("Example Agent", HostRole.Server);

        Assert.Equal([HostRole.EndUserDevice, HostRole.Server], screen.Titles.Select(t => t.Role).Order());
        var conflict = await Assert.ThrowsAsync<ConflictException>(() => Create("example agent", HostRole.Server));
        Assert.Contains("on servers", conflict.Message);
    }

    [Fact]
    public void Create_WithNoRole_IsAnEndUserTitle_AsEveryTitleBeforeItWas()
    {
        Assert.Equal(HostRole.EndUserDevice, new CreateSoftwareTitleCommand("A", null, "Windows", null, null, SoftwareMode.Required, []).Role);
    }

    [Fact]
    public async Task Assign_RefusesAHostOfTheOtherRole_AndAssignsNothing()
    {
        var server = new Host("srv-1", "SERIAL-SRV", "Windows Server 2025 Datacenter");
        server.RecordRole(isServer: true);
        _bed.Context.Hosts.Add(server);
        _bed.Context.SaveChanges();
        await Create("Example Agent", HostRole.EndUserDevice);
        var title = _bed.Context.SoftwareTitles.Single();
        var handler = new AssignSoftwareTitleCommandHandler(_bed.Titles, _bed.Hosts, _bed.Context, _sender.Object);

        var refusal = await Assert.ThrowsAsync<DomainException>(() =>
            handler.Handle(new AssignSoftwareTitleCommand(title.Id, false, ["pc-1", "srv-1"]), CancellationToken.None));

        Assert.Equal(
            "'Example Agent' is a rule for end-user devices, and these are not: srv-1. Nothing was assigned.",
            refusal.Message);
        Assert.Empty(title.AssignedHostIds);
    }

    // ---- The host page ----

    [Fact]
    public async Task TheHostPage_OffersAServerOnlyServersTitles_AndRefusesAPushOfAnyOther()
    {
        var endUser = Title("Example Viewer", SoftwareMode.SelfService, HostRole.EndUserDevice);
        Title("Example Backup Agent", SoftwareMode.SelfService, HostRole.Server);
        MakeTheHostAServer();
        _bed.Context.SaveChanges();

        var offered = await new GetHostSoftwareQueryHandler(_bed.Titles, _bed.Hosts, _bed.Installed, _bed.Failures, _bed.ForcedRuns, _bed.UpgradePaths)
            .Handle(new GetHostSoftwareQuery(_bed.Host.Id), CancellationToken.None);
        Assert.Equal(["Example Backup Agent"], offered.Select(t => t.Name));

        var refusal = await Assert.ThrowsAsync<DomainException>(() =>
            new InstallSoftwareTitleOnHostCommandHandler(_bed.Titles, _bed.Hosts, _bed.Installed, _bed.UpgradePaths, _sender.Object)
                .Handle(new InstallSoftwareTitleOnHostCommand(endUser.Id, _bed.Host.Id), CancellationToken.None));
        Assert.Equal("'Example Viewer' is a rule for end-user devices, and this host is a server.", refusal.Message);
        Assert.Empty(_forced);
    }
}
