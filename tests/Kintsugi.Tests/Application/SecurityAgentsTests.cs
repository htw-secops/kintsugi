using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Moq;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.Hosts.Queries.GetHosts;
using Kintsugi.Application.SecurityAgents;
using Kintsugi.Application.SecurityAgents.Commands.ReportSecurityAgents;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;
using Kintsugi.Infrastructure.Security;

namespace Kintsugi.Tests.Application;

public class SecurityAgentsTests
{
    private const string Falcon = "crowdstrike_falcon";
    private const string Aid = "0123456789abcdef0123456789abcdef";
    private const string Cid = "0123456789ABCDEF0123456789ABCDEF-AB";

    private readonly Mock<IHostRepository> _hosts = new();
    private readonly Mock<ISecurityAgentRepository> _repo = new();
    private readonly List<HostSecurityAgent> _agents = [];
    private readonly List<HostSecurityAgentDeviceId> _ids = [];
    private readonly Host _host = new("pc", "S1", "Windows 11");

    public SecurityAgentsTests()
    {
        _hosts.Setup(r => r.GetBySerialNumberAsync("S1", It.IsAny<CancellationToken>())).ReturnsAsync(_host);
        _repo.Setup(r => r.GetForHostAsync(_host.Id, It.IsAny<CancellationToken>())).ReturnsAsync(() => _agents.ToList());
        _repo.Setup(r => r.GetDeviceIdsForHostAsync(_host.Id, It.IsAny<CancellationToken>())).ReturnsAsync(() => _ids.ToList());
        _repo.Setup(r => r.AddAsync(It.IsAny<HostSecurityAgent>(), It.IsAny<CancellationToken>()))
            .Callback<HostSecurityAgent, CancellationToken>((a, _) => _agents.Add(a)).Returns(Task.CompletedTask);
        _repo.Setup(r => r.AddDeviceIdAsync(It.IsAny<HostSecurityAgentDeviceId>(), It.IsAny<CancellationToken>()))
            .Callback<HostSecurityAgentDeviceId, CancellationToken>((d, _) => _ids.Add(d)).Returns(Task.CompletedTask);
        _repo.Setup(r => r.Remove(It.IsAny<HostSecurityAgent>())).Callback<HostSecurityAgent>(a => _agents.Remove(a));
    }

    private Task<int> Report(params SecurityAgentInput[] inputs) =>
        new ReportSecurityAgentsCommandHandler(
            _hosts.Object, _repo.Object, new Mock<IUnitOfWork>().Object,
            new Kintsugi.Application.SecurityAgentInstall.SecurityAgentInstallPlanner(new Mock<ISecurityAgentInstallRepository>().Object, new Mock<ISecurityAgentExpectations>().Object))
            .Handle(new ReportSecurityAgentsCommand("S1", inputs), CancellationToken.None);

    private static SecurityAgentInput Input(string status = "ok", string? reason = null, string? deviceId = Aid, string provider = Falcon) =>
        new(provider, status, reason, "7.10.1", deviceId, null, DateTimeOffset.UtcNow);

    private static ReportSecurityAgentsCommand Command(params SecurityAgentInput[] inputs) => new("S1", inputs);

    private static HostSecurityAgent Row(Host host, SecurityAgentStatus status, string? reason = null, string provider = Falcon)
    {
        var row = HostSecurityAgent.Create(host.Id, provider, DateTimeOffset.UtcNow);
        row.Report(status, reason, null, null, null, DateTimeOffset.UtcNow, null, DateTimeOffset.UtcNow);
        return row;
    }

    [Fact]
    public async Task AReport_StoresTheAgentAndItsDeviceId()
    {
        await Report(Input());

        var row = Assert.Single(_agents);
        Assert.Equal(SecurityAgentStatus.Ok, row.Status);
        Assert.Equal(Aid, row.DeviceId);
        Assert.Equal(Aid, Assert.Single(_ids).DeviceId);
    }

    [Fact]
    public async Task ADeviceIdThatChanges_KeepsBothInTheHistory_AndASameIdOnlyMovesLastSeen()
    {
        await Report(Input());
        await Report(Input());
        Assert.Single(_ids);

        await Report(Input(deviceId: "ffffffffffffffffffffffffffffffff"));

        Assert.Equal(2, _ids.Count);
        Assert.Single(_agents);
        Assert.Equal("ffffffffffffffffffffffffffffffff", _agents[0].DeviceId);
    }

    [Fact]
    public async Task AProviderLeftOutOfTheReport_IsDropped_ButItsDeviceIdHistoryStays()
    {
        await Report(Input(), Input(provider: "other_edr", deviceId: null));
        Assert.Equal(2, _agents.Count);

        await Report(Input());

        Assert.Equal([Falcon], _agents.Select(a => a.Provider));
        Assert.Single(_ids);
    }

    [Fact]
    public async Task AnUnknownHost_IsNotFound()
    {
        _hosts.Setup(r => r.GetBySerialNumberAsync("S1", It.IsAny<CancellationToken>())).ReturnsAsync((Host?)null);
        await Assert.ThrowsAsync<NotFoundException>(() => Report(Input()));
    }

    [Theory]
    [InlineData("running", null, Aid, "an unknown status")]
    [InlineData("unknown", "because", Aid, "an unknown reason")]
    [InlineData("ok", null, Cid, "a customer id as the device id")]
    [InlineData("ok", null, "has spaces", "a device id with odd characters")]
    public void TheValidator_RefusesWhatItShould(string status, string? reason, string deviceId, string why)
    {
        var result = new ReportSecurityAgentsCommandValidator().Validate(Command(Input(status, reason, deviceId)));
        Assert.False(result.IsValid, why);
    }

    [Fact]
    public void TheValidator_RefusesACustomerIdInsideDetail_ATwiceReportedProvider_AndDetailThatIsNotAnObject()
    {
        var withCid = Input() with { Detail = JsonDocument.Parse($"{{\"x\":\"{Cid}\"}}").RootElement };
        var notObject = Input(provider: "b_edr") with { Detail = JsonDocument.Parse("[1]").RootElement };
        var validator = new ReportSecurityAgentsCommandValidator();

        Assert.False(validator.Validate(Command(withCid)).IsValid);
        Assert.False(validator.Validate(Command(notObject)).IsValid);
        Assert.False(validator.Validate(Command(Input(), Input())).IsValid);
        Assert.True(validator.Validate(Command(Input("unknown", "access_denied", null), Input(provider: "b_edr"))).IsValid);
    }

    [Fact]
    public void AnAccessDeniedAgent_IsUnknown_NotMissing()
    {
        var (state, reason) = SecurityAgentCoverage.Of([Falcon], [Row(_host, SecurityAgentStatus.Unknown, "access_denied")])!.Value;

        Assert.Equal(SecurityAgentCoverage.Unknown, state);
        Assert.Contains("access_denied", reason);
    }

    [Fact]
    public void Coverage_IsTheWorstExpectedProvider_AndAnUnreportedOneIsUnknown()
    {
        Assert.Equal(SecurityAgentCoverage.Missing,
            SecurityAgentCoverage.Of([Falcon, "b"], [Row(_host, SecurityAgentStatus.Ok), Row(_host, SecurityAgentStatus.Missing, provider: "b")])!.Value.State);
        Assert.Equal(SecurityAgentCoverage.Stopped, SecurityAgentCoverage.Of([Falcon], [Row(_host, SecurityAgentStatus.Stopped)])!.Value.State);
        Assert.Equal(SecurityAgentCoverage.Degraded, SecurityAgentCoverage.Of([Falcon], [Row(_host, SecurityAgentStatus.Degraded)])!.Value.State);
        Assert.Equal(SecurityAgentCoverage.Ok, SecurityAgentCoverage.Of([Falcon], [Row(_host, SecurityAgentStatus.Ok)])!.Value.State);
        Assert.Equal(SecurityAgentCoverage.Unknown, SecurityAgentCoverage.Of([Falcon], [])!.Value.State);
        // A provider nobody expects does not count against the host.
        Assert.Equal(SecurityAgentCoverage.Ok,
            SecurityAgentCoverage.Of([Falcon], [Row(_host, SecurityAgentStatus.Ok), Row(_host, SecurityAgentStatus.Stopped, provider: "extra")])!.Value.State);
        Assert.Null(SecurityAgentCoverage.Of([], [Row(_host, SecurityAgentStatus.Missing)]));
    }

    [Fact]
    public void Expectations_DefaultToFalconOnEveryPlatform_AndCanBeChangedOrSwitchedOff()
    {
        var empty = new SecurityAgentExpectations(new ConfigurationBuilder().Build());
        Assert.Equal([Falcon], empty.ExpectedFor("Windows"));
        Assert.Equal([Falcon], empty.ExpectedFor("Linux"));
        Assert.Empty(empty.ExpectedFor("generic"));

        var configured = new SecurityAgentExpectations(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["SecurityAgents:Expected:Windows:0"] = Falcon,
            ["SecurityAgents:Expected:Windows:1"] = "other_edr",
        }).Build());
        Assert.Equal([Falcon, "other_edr"], configured.ExpectedFor("Windows"));
    }

    [Fact]
    public void ConfigDefinedProviders_AreReadOnlyChecksOnly_AndOneThatDefinesACommandIsRefused()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["SecurityAgents:Providers:0:Id"] = "fake_edr",
            ["SecurityAgents:Providers:0:Checks:0:Kind"] = "service",
            ["SecurityAgents:Providers:0:Checks:0:Value"] = "FakeEdr",
            ["SecurityAgents:Providers:0:Checks:1:Kind"] = "path",
            ["SecurityAgents:Providers:0:Checks:1:Value"] = @"C:\Program Files\FakeEdr",
            ["SecurityAgents:Providers:1:Id"] = "sneaky_edr",
            ["SecurityAgents:Providers:1:Command"] = "powershell -c whoami",
            ["SecurityAgents:Providers:1:Checks:0:Kind"] = "service",
            ["SecurityAgents:Providers:1:Checks:0:Value"] = "X",
            ["SecurityAgents:Providers:2:Id"] = "exec_kind",
            ["SecurityAgents:Providers:2:Checks:0:Kind"] = "command",
            ["SecurityAgents:Providers:2:Checks:0:Value"] = "whoami",
            ["SecurityAgents:Providers:3:Id"] = "nested_cmd",
            ["SecurityAgents:Providers:3:Checks:0:Kind"] = "service",
            ["SecurityAgents:Providers:3:Checks:0:Value"] = "Y",
            ["SecurityAgents:Providers:3:Checks:0:Run"] = "whoami",
        }).Build();

        var definitions = new SecurityAgentExpectations(config).Definitions();

        var only = Assert.Single(definitions);
        Assert.Equal("fake_edr", only.Id);
        Assert.Equal(["service", "path"], only.Checks.Select(c => c.Kind));
    }

    [Fact]
    public async Task TheHostsList_ShowsAnExpectedAgentThatIsMissing_AndADeviceIdThatChanged()
    {
        var bare = new Host("bare", "S2", "Windows 11");
        var changed = new Host("changed", "S3", "Windows 11");
        var hosts = new Mock<IHostRepository>();
        hosts.Setup(r => r.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync([bare, changed]);

        var list = await HostsList(hosts.Object, [Row(bare, SecurityAgentStatus.Missing), Row(changed, SecurityAgentStatus.Ok)], [(changed.Id, Falcon)]);

        Assert.Equal(SecurityAgentCoverage.Missing, list["bare"].SecurityAgents);
        Assert.False(list["bare"].SecurityAgentDeviceIdChanged);
        Assert.Equal(SecurityAgentCoverage.Ok, list["changed"].SecurityAgents);
        Assert.True(list["changed"].SecurityAgentDeviceIdChanged);
    }

    [Fact]
    public async Task TheHostsList_CarriesEachSecurityTool_WithItsStatus_AndNothingForAHostThatHasNone()
    {
        var withTool = new Host("with", "S4", "Windows 11");
        var without = new Host("without", "S5", "Windows 11");
        var hosts = new Mock<IHostRepository>();
        hosts.Setup(r => r.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync([withTool, without]);

        var list = await HostsList(hosts.Object, [Row(withTool, SecurityAgentStatus.Stopped)], []);

        var tool = Assert.Single(list["with"].SecurityTools!);
        Assert.Equal(Falcon, tool.Provider);
        Assert.Equal("stopped", tool.Status);
        Assert.Empty(list["without"].SecurityTools!);
    }

    // ---- the per-device install switch (IP-1338) --------------------------------------------------------------------

    [Theory]
    [InlineData("true", true)]
    [InlineData("false", false)]
    [InlineData(null, null)]
    public async Task TheInstallSwitch_RoundTripsFromTheAgentsJson_ToTheStoredRow_AndTheHostsList(string? wire, bool? expected)
    {
        var field = wire is null ? "" : $",\"security_agent_install_enabled\":{wire}";
        var json = $"{{\"serialNumber\":\"S1\",\"security_agents\":[{{\"provider\":\"{Falcon}\",\"status\":\"ok\",\"status_reason\":null,\"version\":\"7.10.1\",\"device_id\":\"{Aid}\",\"cloud_connected\":null,\"checked_at\":\"2026-12-22T01:00:00Z\"}}]{field}}}";
        var body = JsonSerializer.Deserialize<ReportSecurityAgentsCommand>(json)!;

        Assert.Equal(expected, body.InstallEnabled);
        await new ReportSecurityAgentsCommandHandler(
                _hosts.Object, _repo.Object, new Mock<IUnitOfWork>().Object,
                new Kintsugi.Application.SecurityAgentInstall.SecurityAgentInstallPlanner(new Mock<ISecurityAgentInstallRepository>().Object, new Mock<ISecurityAgentExpectations>().Object))
            .Handle(body with { SerialNumber = "S1" }, CancellationToken.None); // the serial comes from the certificate, not the body

        var row = Assert.Single(_agents);
        Assert.Equal(expected, row.InstallEnabled); // null = an older agent that did not say
        var hosts = new Mock<IHostRepository>();
        hosts.Setup(r => r.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync([_host]);
        var list = await HostsList(hosts.Object, [row], []);
        Assert.Equal(expected, Assert.Single(list["pc"].SecurityTools!).InstallEnabled);
    }

    private static async Task<Dictionary<string, Kintsugi.Application.Hosts.HostDto>> HostsList(
        IHostRepository hosts, IReadOnlyList<HostSecurityAgent> rows, IReadOnlyList<(Guid, string)> changed)
    {
        var upgradePaths = new Mock<IUpgradePathRepository>();
        upgradePaths.Setup(r => r.GetInstallationPatchStatusesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var vulnerabilities = new Mock<IVulnerabilityRepository>();
        vulnerabilities.Setup(r => r.GetApplicationCveMatchesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        vulnerabilities.Setup(r => r.GetOperatingSystemCveMatchesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        vulnerabilities.Setup(r => r.GetPackageCveMatchesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var packages = new Mock<IAgentPackageRepository>();
        packages.Setup(r => r.GetLatestPerPlatformAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var failures = new Mock<IPatchFailureRepository>();
        failures.Setup(r => r.CountOutstandingByHostAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new Dictionary<Guid, int>());
        var events = new Mock<IHostEventRepository>();
        events.Setup(r => r.GetHealthEventsSinceAsync(It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var baselines = new Mock<IWindowsPatchBaselineRepository>();
        baselines.Setup(r => r.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);

        var result = await new GetHostsQueryHandler(
                hosts, upgradePaths.Object, vulnerabilities.Object, new Mock<IInstalledPackageRepository>().Object, packages.Object,
                failures.Object, events.Object, baselines.Object,
                SecurityAgentTestSupport.Repository(rows, changed), SecurityAgentTestSupport.Expecting(Falcon), Mock.Of<IAssetRecordRepository>(), Mock.Of<IBitLockerKeyRepository>(), CoverageTestSupport.Devices(), CoverageTestSupport.FalconSettings(), CoverageTestSupport.SnipeAssets(), CoverageTestSupport.SnipeSettings())
            .Handle(new GetHostsQuery(), CancellationToken.None);
        return result.ToDictionary(h => h.Hostname);
    }
}
