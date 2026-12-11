using Kintsugi.Application.Baselines;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Baselines.Commands.AssignBaseline;
using Kintsugi.Application.Baselines.Commands.CreateBaseline;
using Kintsugi.Application.Baselines.Commands.SignBaselineVersion;
using Kintsugi.Application.Baselines.Queries.GetAgentBaselines;
using Kintsugi.Application.Baselines.Queries.GetBaseline;
using Kintsugi.Application.Baselines.Queries.GetBaselines;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;
using Kintsugi.Domain.Exceptions;
using Kintsugi.Infrastructure.Persistence;
using Kintsugi.Infrastructure.Persistence.Repositories;
using static Kintsugi.Tests.Application.Baselines.BaselineTestData;

namespace Kintsugi.Tests.Application.Baselines;

/// <summary>
/// IP-1141: a baseline acts only on hosts of its own role. A laptop's idle lock is not served to a server, nor counted
/// against one, and a servers' baseline reaches no laptop. Over the real repositories, as <c>BaselineReportingTests</c>.
/// </summary>
public class ServerBaselineRulesTests : IAsyncLifetime
{
    private readonly ApplicationDbContext _context = Context();
    private BaselineRepository _baselines = default!;
    private HostRepository _hosts = default!;
    private InstalledApplicationRepository _applications = default!;
    private readonly Host _laptop = new("pc-1", "SERIAL-PC", "Windows 11 Pro");
    private readonly Host _server = new("srv-1", "SERIAL-SRV", "Windows Server 2025 Datacenter");

    public async Task InitializeAsync()
    {
        _baselines = new BaselineRepository(_context);
        _hosts = new HostRepository(_context);
        _applications = new InstalledApplicationRepository(_context);
        _server.RecordRole(isServer: true);
        await _hosts.AddAsync(_laptop, CancellationToken.None);
        await _hosts.AddAsync(_server, CancellationToken.None);
        await _context.SaveChangesAsync();
    }

    public Task DisposeAsync() => _context.DisposeAsync().AsTask();

    /// <summary>A signed baseline of <paramref name="role"/> assigned to every Windows host.</summary>
    private async Task<Guid> SignedForAllWindowsHosts(string name, HostRole role)
    {
        var created = await new CreateBaselineCommandHandler(_baselines, _context)
            .Handle(new CreateBaselineCommand(name, [Setting("idle.lock")], Role: role), CancellationToken.None);
        await new SignBaselineVersionCommandHandler(_baselines, SigningService(), _context)
            .Handle(new SignBaselineVersionCommand(created.VersionId, created.DocumentSha256), CancellationToken.None);
        await new AssignBaselineCommandHandler(_baselines, _hosts, _context)
            .Handle(new AssignBaselineCommand(created.BaselineId, true, []), CancellationToken.None);
        return created.BaselineId;
    }

    private async Task<IEnumerable<string>> ServedNames(string serial)
    {
        var served = await new GetAgentBaselinesQueryHandler(_baselines, _hosts, _applications)
            .Handle(new GetAgentBaselinesQuery(serial), CancellationToken.None);
        var names = new List<string>();
        foreach (var version in served.Baselines)
        {
            var baselineId = (await _baselines.GetVersionsAsync(
                (await _baselines.GetAllAsync(CancellationToken.None)).Select(b => b.Id).ToList(), CancellationToken.None))
                .Single(v => v.Id == version.VersionId).BaselineId;
            names.Add((await _baselines.GetAsync(baselineId, CancellationToken.None))!.Name);
        }

        return names.Order();
    }

    [Fact]
    public async Task AServer_IsServedNoEndUserBaseline_AndIsServedAServersOne()
    {
        await SignedForAllWindowsHosts("Example idle lock", HostRole.EndUserDevice);
        await SignedForAllWindowsHosts("Example server hardening", HostRole.Server);

        Assert.Equal(["Example server hardening"], await ServedNames("SERIAL-SRV"));
        Assert.Equal(["Example idle lock"], await ServedNames("SERIAL-PC"));
    }

    [Fact]
    public async Task AHostWhoseRoleChanges_IsServedTheOtherSet_OnItsNextFetch()
    {
        await SignedForAllWindowsHosts("Example idle lock", HostRole.EndUserDevice);
        await SignedForAllWindowsHosts("Example server hardening", HostRole.Server);

        _laptop.RecordRole(isServer: true);
        await _context.SaveChangesAsync();

        Assert.Equal(["Example server hardening"], await ServedNames("SERIAL-PC"));
    }

    [Fact]
    public async Task TheScreens_CountOnlyHostsOfTheBaselinesRole()
    {
        var endUser = await SignedForAllWindowsHosts("Example idle lock", HostRole.EndUserDevice);
        var server = await SignedForAllWindowsHosts("Example server hardening", HostRole.Server);

        var rows = (await new GetBaselinesQueryHandler(_baselines, _hosts, _applications).Handle(new GetBaselinesQuery(), CancellationToken.None))
            .ToDictionary(b => b.Id);
        Assert.Equal((HostRole.EndUserDevice, 1, 1), (rows[endUser].Role, rows[endUser].ApplicableHostCount, rows[endUser].Totals.NotReported));
        Assert.Equal((HostRole.Server, 1, 1), (rows[server].Role, rows[server].ApplicableHostCount, rows[server].Totals.NotReported));

        var detail = await new GetBaselineQueryHandler(_baselines, _hosts, _applications).Handle(new GetBaselineQuery(endUser), CancellationToken.None);
        Assert.Equal(HostRole.EndUserDevice, detail.Role);
        Assert.Equal(["pc-1"], detail.Hosts.Select(h => h.Hostname));
    }

    [Fact]
    public async Task AssigningAHostOfTheOtherRole_IsRefused_AndNothingIsAssigned()
    {
        var endUser = await SignedForAllWindowsHosts("Example idle lock", HostRole.EndUserDevice);

        var refusal = await Assert.ThrowsAsync<DomainException>(() => new AssignBaselineCommandHandler(_baselines, _hosts, _context)
            .Handle(new AssignBaselineCommand(endUser, false, ["pc-1", "srv-1"]), CancellationToken.None));

        Assert.Equal("'Example idle lock' is a baseline for end-user devices, and these are not: srv-1. Nothing was assigned.", refusal.Message);
        var baseline = (await _baselines.GetAsync(endUser, CancellationToken.None))!;
        Assert.True(baseline.AssignedToAllWindowsHosts);
        Assert.Empty(baseline.AssignedHostIds);
    }

    [Fact]
    public async Task ANameTakenOnTheOtherSide_IsRefused_SayingWhichSideHasIt()
    {
        await SignedForAllWindowsHosts("Example idle lock", HostRole.EndUserDevice);
        var create = new CreateBaselineCommandHandler(_baselines, _context);

        var otherSide = await Assert.ThrowsAsync<ConflictException>(() =>
            create.Handle(new CreateBaselineCommand("Example idle lock", [Setting("idle.lock")], Role: HostRole.Server), CancellationToken.None));
        Assert.Equal(
            "A baseline named 'Example idle lock' already exists for end-user devices. Baseline names are shared by both sides, "
            + "so give this one for servers another name.",
            otherSide.Message);

        var sameSide = await Assert.ThrowsAsync<ConflictException>(() =>
            create.Handle(new CreateBaselineCommand("Example idle lock", [Setting("idle.lock")]), CancellationToken.None));
        Assert.EndsWith("Add a version to it instead.", sameSide.Message);
    }

    [Fact]
    public void AppliesTo_IsFalseForAHostOfTheOtherRole_WhicheverTargetNamesIt()
    {
        var hostId = Guid.NewGuid();
        var baseline = Baseline.Create("Example idle lock", "admin");
        baseline.Assign(true, [hostId], "admin", "Example Add-in");

        Assert.Equal(HostRole.EndUserDevice, baseline.Role);
        Assert.True(baseline.AppliesTo(hostId, true, HostRole.EndUserDevice, true));
        Assert.False(baseline.AppliesTo(hostId, true, HostRole.Server, true));

        var forServers = Baseline.Create("Example server hardening", "admin", HostRole.Server);
        forServers.Assign(true, [], "admin");
        Assert.True(forServers.AppliesTo(Guid.NewGuid(), true, HostRole.Server));
        Assert.False(forServers.AppliesTo(Guid.NewGuid(), true, HostRole.EndUserDevice));
        Assert.Throws<DomainException>(() => Baseline.Create("x", "admin", (HostRole)7));
    }
}
