using Microsoft.EntityFrameworkCore;
using Moq;
using Kintsugi.Application.Applications.Commands.RegisterApplications;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.Hosts.Commands.CreateHost;
using Kintsugi.Application.Vulnerabilities;
using Kintsugi.Application.VulnerabilitySources.Queries;
using Kintsugi.Domain.Entities;
using Kintsugi.Infrastructure.Persistence;
using Kintsugi.Infrastructure.Persistence.Repositories;

namespace Kintsugi.Tests.Application.Vulnerabilities;

/// <summary>IP-1341: what needs a vulnerable package, asked of the agent and shown beside the finding.</summary>
public class PackageDependantsTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    private static ApplicationDbContext Context() =>
        new(new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static RegisterApplicationsCommand Report(IReadOnlyDictionary<string, IReadOnlyList<string>>? dependants) =>
        new("S1", [], PackageDependants: dependants);

    private static IReadOnlyDictionary<string, IReadOnlyList<string>> Answer(string source, params string[] dependants) =>
        new Dictionary<string, IReadOnlyList<string>> { [source] = dependants };

    // --- The report is validated (first place a hostile report can be refused) ---

    [Fact]
    public void ARealAnswer_IsAccepted() =>
        Assert.True(new RegisterApplicationsCommandValidator().Validate(Report(Answer("mozjs91", "gnome-shell", "gjs"))).IsValid);

    [Fact]
    public void NoAnswer_IsAccepted() =>
        Assert.True(new RegisterApplicationsCommandValidator().Validate(Report(null)).IsValid);

    [Theory]
    [InlineData("--version")]
    [InlineData("Bad Name")]
    [InlineData("a;b")]
    [InlineData("../etc")]
    public void ANameThatIsNotADebianPackageName_IsRefused_AsAKeyOrAsADependant(string bad)
    {
        var validator = new RegisterApplicationsCommandValidator();

        Assert.False(validator.Validate(Report(Answer(bad, "gjs"))).IsValid);
        Assert.False(validator.Validate(Report(Answer("mozjs91", bad))).IsValid);
    }

    [Fact]
    public void MoreThanTenPackagesOrFiftyDependants_AreRefused()
    {
        var validator = new RegisterApplicationsCommandValidator();
        var eleven = Enumerable.Range(0, 11).ToDictionary(i => $"pkg{i}x", _ => (IReadOnlyList<string>)["gjs"]);

        Assert.False(validator.Validate(Report(eleven)).IsValid);
        Assert.False(validator.Validate(Report(Answer("mozjs91", Enumerable.Range(0, 51).Select(i => $"dep{i}x").ToArray()))).IsValid);
        Assert.True(validator.Validate(Report(Answer("mozjs91", Enumerable.Range(0, 50).Select(i => $"dep{i}x").ToArray()))).IsValid);
    }

    // --- Stored latest per host, replaced per report ---

    [Fact]
    public async Task EachReport_ReplacesTheHostsWholeSet_AndLeavesOtherHostsAlone()
    {
        await using var db = Context();
        var repository = new HostPackageDependantsRepository(db);
        var host = Guid.NewGuid();
        var other = Guid.NewGuid();
        var t = DateTimeOffset.UtcNow;
        await repository.ReplaceForHostAsync(host, new Dictionary<string, IReadOnlyList<string>> { ["mozjs91"] = ["gjs"], ["webkit2gtk"] = ["epiphany"] }, t, Ct);
        await repository.ReplaceForHostAsync(other, Answer("mozjs91", "other-host-pkg"), t, Ct);
        await db.SaveChangesAsync(Ct);

        await repository.ReplaceForHostAsync(host, Answer("mozjs91", "gnome-shell", "gjs"), t.AddMinutes(1), Ct);
        await db.SaveChangesAsync(Ct);

        var held = await repository.GetForHostAsync(host, Ct);
        Assert.Equal(["mozjs91"], held.Keys);
        Assert.Equal(["gjs", "gnome-shell"], held["mozjs91"]);
        Assert.Equal(["other-host-pkg"], (await repository.GetForHostAsync(other, Ct))["mozjs91"]);
    }

    [Fact]
    public void TheEntity_KeepsAtMostFiftyDistinctDependants_InOrder()
    {
        var row = HostPackageDependants.Create(Guid.NewGuid(), "p",
            Enumerable.Range(0, 80).Select(i => $"dep{i:000}").Concat(["dep000"]), DateTimeOffset.UtcNow);

        Assert.Equal(50, row.Dependants.Length);
        Assert.Equal("dep000", row.Dependants[0]);
    }

    // --- The server asks only for what has a finding, worst first, at most ten ---

    private static async Task<CreateHostResult> CheckIn(Host host, IEnumerable<HostPackageFinding> findings)
    {
        var hosts = new Mock<IHostRepository>();
        hosts.Setup(r => r.GetBySerialNumberAsync(host.SerialNumber, It.IsAny<CancellationToken>())).ReturnsAsync(host);
        var distro = new Mock<IDistroCveStatusRepository>();
        distro.Setup(r => r.GetHostPackageFindingsAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(findings.ToList());
        var handler = new CreateHostCommandHandler(
            hosts.Object, Mock.Of<IUnitOfWork>(), Mock.Of<ICheckInLoadBalancer>(), Mock.Of<IPatchFailureRepository>(),
            Mock.Of<IRestartPolicyRepository>(), CheckInDoubles.Baselines(), Mock.Of<ILocationSettingsRepository>(), distro.Object);
        return await handler.Handle(new CreateHostCommand(host.Hostname, host.SerialNumber), Ct);
    }

    private static HostPackageFinding Finding(Guid host, string package, bool kev, double? score = null, string eco = "Ubuntu:22.04") =>
        new(host, $"CVE-2026-{package.Length}{package[0]}", eco, package, "1", null, kev, score);

    [Fact]
    public async Task ExplainPackages_AreTheFindingsSourcePackages_ExploitedFirstThenByScore()
    {
        var host = new Host("lap", "S1", "Ubuntu 22.04", operatingSystemId: "ubuntu", operatingSystemVersionId: "22.04");

        var result = await CheckIn(host, [
            Finding(host.Id, "critical-b", kev: false, 9.1), Finding(host.Id, "mozjs91", kev: true, 7.0),
            Finding(host.Id, "critical-a", kev: false, 9.8)]);

        Assert.Equal(["mozjs91", "critical-a", "critical-b"], result.ExplainPackages);
    }

    [Fact]
    public async Task ExplainPackages_AreCappedAtTen_AndAnotherDistroOrANonLinuxHostGetsNone()
    {
        var host = new Host("lap", "S1", "Ubuntu 22.04", operatingSystemId: "ubuntu", operatingSystemVersionId: "22.04");
        var many = Enumerable.Range(0, 15).Select(i => Finding(host.Id, $"pkg{i:00}", kev: true)).ToList();

        Assert.Equal(10, (await CheckIn(host, many)).ExplainPackages.Count);

        var mac = new Host("mac", "S2", "macOS 15");
        Assert.Empty((await CheckIn(mac, many)).ExplainPackages);
    }

    // --- Shown beside the finding ---

    [Fact]
    public async Task TheFindingRow_CarriesWhatNeedsItsPackage()
    {
        var host = new Host("laptop-01", "SER-1", "Ubuntu 22.04", operatingSystemId: "ubuntu", operatingSystemVersionId: "22.04");
        var now = DateTimeOffset.UtcNow;
        var stamp = new KevExposureRefresh();
        stamp.Record(now, now, 1, new KevCoverage { ManagedDevices = 1, AssessedDevices = 1, PendingDevices = 0, CatalogueUtc = now, AdvisoryUtc = now });
        var exposures = new Mock<IKevExposureRepository>();
        exposures.Setup(e => e.ReadAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new KevReading(stamp,
            [new(host.Id, host.SerialNumber, host.Hostname, now, "CVE-2024-9680", now.AddHours(-1), "mozjs91", "91.0-1", EvidenceSource: "osv")]));
        var hosts = new Mock<IHostRepository>();
        hosts.Setup(h => h.GetByIdAsync(host.Id, It.IsAny<CancellationToken>())).ReturnsAsync(host);
        var cve = Vulnerability.Create("CVE-2024-9680");
        cve.ApplyKevEntry(now, null, false, null, null);
        var vulns = new Mock<IVulnerabilityRepository>();
        vulns.Setup(v => v.GetHostVulnCheckSourcesAsync(host.Id, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        vulns.Setup(v => v.GetVulnerabilitiesByCveIdAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, Vulnerability> { ["CVE-2024-9680"] = cve });
        var dependants = new Mock<IHostPackageDependantsRepository>();
        dependants.Setup(d => d.GetForHostAsync(host.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase) { ["mozjs91"] = ["gjs", "gnome-shell"] });
        var distro = new Mock<IDistroCveStatusRepository>();
        distro.Setup(r => r.GetHostPackageFindingsAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        distro.Setup(r => r.GetAsync(It.IsAny<IReadOnlyCollection<string>>(), "ubuntu", It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var verdicts = new HostVendorVerdictReader(distro.Object);

        var dto = await new GetHostExploitedQueryHandler(hosts.Object, vulns.Object, exposures.Object, TimeProvider.System, verdicts, dependants.Object)
            .Handle(new GetHostExploitedQuery(host.Id), Ct);

        Assert.Equal(["gjs", "gnome-shell"], Assert.Single(dto.Items).NeededBy);
    }

    [Fact]
    public async Task AnApplicationFinding_NeverGetsADependantsList()
    {
        var host = new Host("laptop-01", "SER-1", "Windows 11");
        var now = DateTimeOffset.UtcNow;
        var stamp = new KevExposureRefresh();
        stamp.Record(now, now, 1, new KevCoverage { ManagedDevices = 1, AssessedDevices = 1, PendingDevices = 0, CatalogueUtc = now, AdvisoryUtc = now });
        var exposures = new Mock<IKevExposureRepository>();
        exposures.Setup(e => e.ReadAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new KevReading(stamp,
            [new(host.Id, host.SerialNumber, host.Hostname, now, "CVE-2026-1", now, "mozjs91", "1", EvidenceSource: "nvd-kev")]));
        var hosts = new Mock<IHostRepository>();
        hosts.Setup(h => h.GetByIdAsync(host.Id, It.IsAny<CancellationToken>())).ReturnsAsync(host);
        var cve = Vulnerability.Create("CVE-2026-1");
        cve.ApplyKevEntry(now, null, false, null, null);
        var vulns = new Mock<IVulnerabilityRepository>();
        vulns.Setup(v => v.GetHostVulnCheckSourcesAsync(host.Id, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        vulns.Setup(v => v.GetVulnerabilitiesByCveIdAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, Vulnerability> { ["CVE-2026-1"] = cve });
        var dependants = new Mock<IHostPackageDependantsRepository>();
        dependants.Setup(d => d.GetForHostAsync(host.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, IReadOnlyList<string>> { ["mozjs91"] = ["gjs"] });

        var dto = await new GetHostExploitedQueryHandler(hosts.Object, vulns.Object, exposures.Object, TimeProvider.System,
                new HostVendorVerdictReader(Mock.Of<IDistroCveStatusRepository>()), dependants.Object)
            .Handle(new GetHostExploitedQuery(host.Id), Ct);

        Assert.Null(Assert.Single(dto.Items).NeededBy);
    }
}
