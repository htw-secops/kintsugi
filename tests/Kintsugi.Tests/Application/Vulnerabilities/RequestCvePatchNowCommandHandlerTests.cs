using Moq;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.HostActivity;
using Kintsugi.Application.Vulnerabilities;
using Kintsugi.Application.Vulnerabilities.Commands.RequestCvePatchNow;
using Kintsugi.Application.Vulnerabilities.Queries.GetCveRemediation;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Tests.Application.Vulnerabilities;

public class RequestCvePatchNowCommandHandlerTests
{
    private const string Cve = "CVE-2026-0001";
    private readonly Mock<IVulnerabilityRepository> _vulnerabilities = new();
    private readonly Mock<IUpgradePathRepository> _paths = new();
    private readonly Mock<IManagedApplicationRepository> _managed = new();
    private readonly Mock<IPatchFailureRepository> _failures = new();
    private readonly Mock<IHostRepository> _hosts = new();
    private readonly Mock<IForcedPatchRunRepository> _runs = new();
    private readonly Mock<IInstalledPackageRepository> _packages = new();
    private readonly Mock<IKevExposureRepository> _exposures = new();
    private readonly Mock<IAutomaticPatchGuard> _guard = new();
    private readonly Mock<IHostEventRecorder> _events = new();
    private readonly Mock<IUnitOfWork> _unitOfWork = new();
    private readonly Mock<ICveContainmentDraftRepository> _drafts = new();
    private readonly Mock<IAssetRecordRepository> _assets = new();

    private readonly Host _ready = new("ready", "SERIAL-1", "Windows 11");
    private readonly Host _raised = new("raised", "SERIAL-2", "Windows 11");
    private readonly Host _signedOff = new("unsigned", "SERIAL-3", "Windows 11");
    private readonly List<ForcedPatchRun> _added = [];
    private readonly List<ForcedPatchRun> _unexpired = [];
    private readonly Vulnerability _vulnerability = Vulnerability.Create(Cve);

    public RequestCvePatchNowCommandHandlerTests()
    {
        foreach (var h in new[] { _ready, _raised, _signedOff }) { h.RecordHeartbeat(HostStatus.Online); }
        _assets.Setup(a => a.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _vulnerabilities.Setup(v => v.GetVulnerabilitiesByCveIdAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<string> ids, CancellationToken _) =>
                ids.Contains(Cve) ? new Dictionary<string, Vulnerability> { [Cve] = _vulnerability } : new Dictionary<string, Vulnerability>());
        _vulnerabilities.Setup(v => v.GetApplicationCveMatchesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([new ApplicationCveMatch("7-zip", "23.01", Cve)]);
        _vulnerabilities.Setup(v => v.GetOperatingSystemCveMatchesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _vulnerabilities.Setup(v => v.GetPackageCveMatchesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _hosts.Setup(h => h.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync([_ready, _raised, _signedOff]);
        _paths.Setup(p => p.GetInstallationPatchStatusesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
        [
            new InstallationPatchStatus(_ready.Id, "7-Zip", "23.01", true, "pm:winget", true),
            new InstallationPatchStatus(_raised.Id, "7-Zip", "23.01", true, "pm:winget", true),
            new InstallationPatchStatus(_signedOff.Id, "7-Zip", "23.01", true, "pm:winget", false),
        ]);
        _paths.Setup(p => p.GetPathStatusesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _managed.Setup(m => m.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _failures.Setup(f => f.GetAllOutstandingAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _packages.Setup(p => p.GetHostCountsByTripleAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new Dictionary<PackageTriple, int>());
        _unexpired.Add(ForcedPatchRun.Request(_raised.Id, "7-Zip", "pm:winget", DateTimeOffset.UtcNow, ForcedPatchRun.DefaultLifetime));
        _runs.Setup(r => r.GetUnexpiredAsync(It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>())).ReturnsAsync(() => _unexpired);
        _runs.Setup(r => r.AddAsync(It.IsAny<ForcedPatchRun>(), It.IsAny<CancellationToken>()))
            .Callback<ForcedPatchRun, CancellationToken>((run, _) => _added.Add(run));
    }

    private CveRemediationPlanner Planner() =>
        new(_vulnerabilities.Object, _paths.Object, _managed.Object, _failures.Object, _hosts.Object, _runs.Object, _packages.Object,
            _exposures.Object, _guard.Object, TimeProvider.System);

    private Task<CvePatchNowResultDto> PatchNow(string cve = Cve) =>
        new RequestCvePatchNowCommandHandler(_vulnerabilities.Object, Planner(), _runs.Object, _events.Object, _unitOfWork.Object)
            .Handle(new RequestCvePatchNowCommand(cve, "an administrator"), CancellationToken.None);

    [Fact]
    public async Task RaisesARunOnlyForHostsWaitingForTheirCycle_SkipsRaisedAndUnsigned_AndSavesOnce()
    {
        var result = await PatchNow();

        Assert.Equal(1, result.Raised);
        var run = Assert.Single(_added);
        Assert.Equal((_ready.Id, "7-Zip", "pm:winget"), (run.HostId, run.ApplicationName, run.Platform));
        _events.Verify(e => e.PatchNowRequestedAsync(_ready.Id, "7-Zip", "an administrator", It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()), Times.Once);
        _unitOfWork.Verify(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task APressWithNothingWaiting_RaisesNothing_AndDoesNotSave()
    {
        _unexpired.Add(ForcedPatchRun.Request(_ready.Id, "7-Zip", "pm:winget", DateTimeOffset.UtcNow, ForcedPatchRun.DefaultLifetime));

        Assert.Equal(0, (await PatchNow()).Raised);
        _unitOfWork.Verify(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AnUnknownCve_IsNotFound()
    {
        await Assert.ThrowsAsync<NotFoundException>(() => PatchNow("CVE-2026-9999"));
    }

    [Theory]
    [InlineData("CVE-2026-0001", true)]
    [InlineData("cve-2026-12345", true)]
    [InlineData("CVE-26-0001", false)]
    [InlineData("CVE-2026-001", false)]
    [InlineData("CVE-2026-0001; drop", false)]
    [InlineData("", false)]
    public void TheValidatorsAcceptOnlyACveId(string id, bool valid)
    {
        Assert.Equal(valid, new RequestCvePatchNowCommandValidator().Validate(new RequestCvePatchNowCommand(id, "x")).IsValid);
        Assert.Equal(valid, new GetCveRemediationQueryValidator().Validate(new GetCveRemediationQuery(id)).IsValid);
    }

    // ---- the remediation query ----

    private GetCveRemediationQueryHandler Query() => new(_vulnerabilities.Object, Planner(), _drafts.Object, _assets.Object);

    [Fact]
    public async Task TheRemediationQuery_ForAnUnknownCve_IsNotFound()
    {
        await Assert.ThrowsAsync<NotFoundException>(() => Query().Handle(new GetCveRemediationQuery("CVE-2026-9999"), CancellationToken.None));
    }

    [Fact]
    public async Task TheRemediationQuery_CountsPatchNowHosts_AndSaysWhenAnAutomaticCveIsForcedFrom()
    {
        var published = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        _vulnerability.ApplyNvdRecord("d", 9.8, "CVSS:3.1/AV:N/AC:L/PR:N/UI:N/S:U/C:H/I:H/A:H", "CRITICAL", "3.1", published, null);

        var dto = await Query().Handle(new GetCveRemediationQuery("cve-2026-0001"), CancellationToken.None);

        Assert.True(dto.AutomaticallyForced);
        Assert.Equal(published.AddDays(2), dto.ForcedFromUtc);
        Assert.Equal(1, dto.PatchNowHostCount);
        Assert.True(dto.NeedsContainment); // the unsigned host
        Assert.NotEmpty(dto.Steps);
        Assert.True(dto.DraftExpected);
    }

    [Fact]
    public async Task TheRemediationQuery_NamesTheHosts_WithAssetStatusFromTheRegisterBySerial_AndNullForAnUnlistedHost()
    {
        _ready.RecordLoggedInUser("test.user");
        _ready.SetProfile(assignedName: "Alex Example");
        _assets.Setup(a => a.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
        [
            AssetRecord.Create(" serial-1 ", new AssetFacts(null, "In use", null, null, null, null, null, null, null, null, null, null, null),
                DateTimeOffset.UtcNow),
        ]);

        var dto = await Query().Handle(new GetCveRemediationQuery(Cve), CancellationToken.None);

        var hosts = Assert.Single(dto.Subjects).Statuses.SelectMany(c => c.Hosts!).ToList();
        Assert.Equal(["raised", "ready", "unsigned"], hosts.Select(h => h.Hostname));
        var ready = hosts.Single(h => h.Hostname == "ready");
        Assert.Equal(("In use", "test.user", "Alex E."), (ready.AssetStatus, ready.LastLoggedInUser, ready.AssignedShortName));
        Assert.All(hosts.Where(h => h.Hostname != "ready"), h => Assert.Null(h.AssetStatus));
        // The serial rides internally only; it must not be on the wire.
        Assert.All(hosts, h => Assert.Null(h.SerialNumber));
        Assert.DoesNotContain("SERIAL", System.Text.Json.JsonSerializer.Serialize(dto));
    }

    [Fact]
    public async Task TheRemediationQuery_UsesDeviceDetectionTimeForKev_AndKeepsTheExistingDraft()
    {
        _vulnerability.ApplyKevEntry(new DateTimeOffset(2026, 12, 3, 0, 0, 0, TimeSpan.Zero), null, false, null, "Patch.");
        var draft = CveContainmentDraft.Create(Cve);
        draft.RecordDraft(["Block it."], ["https://vendor.example/advisory"], "model-x", DateTimeOffset.UtcNow);
        _drafts.Setup(d => d.GetAsync(Cve, It.IsAny<CancellationToken>())).ReturnsAsync(draft);

        var dto = await Query().Handle(new GetCveRemediationQuery(Cve), CancellationToken.None);

        Assert.True(dto.UsesDetectionClock);
        Assert.Null(dto.ForcedFromUtc);
        Assert.True(dto.CoverageIncomplete);
        Assert.Empty(dto.Subjects);
        Assert.Equal(0, dto.PatchNowHostCount);
        Assert.Equal(0, (await PatchNow()).Raised);
        Assert.Equal(["Block it."], dto.Draft!.Steps);
        Assert.False(dto.DraftExpected);

        var plain = Vulnerability.Create(Cve);
        plain.ApplyNvdRecord("d", 7.5, null, "HIGH", "3.1", null, null);
        _vulnerabilities.Setup(v => v.GetVulnerabilitiesByCveIdAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, Vulnerability> { [Cve] = plain });
        _drafts.Setup(d => d.GetAsync(Cve, It.IsAny<CancellationToken>())).ReturnsAsync((CveContainmentDraft?)null);

        var other = await Query().Handle(new GetCveRemediationQuery(Cve), CancellationToken.None);

        Assert.False(other.AutomaticallyForced);
        Assert.False(other.UsesDetectionClock);
        Assert.False(other.CoverageIncomplete);
        Assert.Null(other.ForcedFromUtc);
        Assert.False(other.DraftExpected);
    }

    [Theory]
    [InlineData("current", 1)]
    [InlineData("unverified", 0)]
    [InlineData("expired", 0)]
    [InlineData("held", 0)]
    [InlineData("per-user", 0)]
    [InlineData("different-version", 0)]
    [InlineData("no-mapping", 0)]
    [InlineData("package", 0)]
    [InlineData("different-device", 0)]
    public async Task KevRemediationOnlyTargetsAnOpenDeviceAndVerifiedFix(string scenario, int targets)
    {
        _vulnerability.ApplyKevEntry(DateTimeOffset.UtcNow.AddYears(-6), null, false, null, "Patch.");
        var now = DateTimeOffset.UtcNow;
        var sync = scenario == "expired" ? now.AddHours(-1) : now;
        var stamp = new KevExposureRefresh();
        stamp.Record(sync, sync, 1, new KevCoverage
        {
            CatalogueUtc = sync, AdvisoryUtc = sync, ManagedDevices = 3, AssessedDevices = 3, PendingDevices = 1
        });
        var product = new KevProductEvidence("7-Zip", scenario == "different-version" ? "22" : "23.01",
            scenario == "package" ? "osv" : "nvd-kev", "7-zip", scenario == "no-mapping" ? null : Guid.NewGuid(),
            false, null, null, PerUser: scenario == "per-user", Held: scenario == "held");
        var reading = new KevReading(stamp, [new(_ready.Id,
            scenario == "different-device" ? _raised.SerialNumber : _ready.SerialNumber,
            _ready.Hostname, sync, Cve, sync.AddHours(-1), "7-Zip", product.Version, Products: [product])]);
        _exposures.Setup(e => e.ReadAsync(It.IsAny<CancellationToken>())).ReturnsAsync(reading);
        _guard.Setup(g => g.HasVerifiedFixAsync(_ready, "7-Zip", "pm:winget", It.IsAny<InstallationPatchStatus>(),
            Cve, reading, It.IsAny<CancellationToken>())).ReturnsAsync(scenario != "unverified");

        var dto = await Query().Handle(new GetCveRemediationQuery(Cve), CancellationToken.None);
        Assert.True(dto.CoverageIncomplete);
        Assert.True(dto.UsesDetectionClock);
        Assert.Null(dto.ForcedFromUtc);
        Assert.Equal(targets, dto.PatchNowHostCount);
        if (scenario is "expired" or "held" or "different-device") Assert.Empty(dto.Subjects);
        else
        {
            var status = Assert.Single(Assert.Single(dto.Subjects).Statuses);
            Assert.Equal(1, status.HostCount);
            Assert.Equal(scenario switch
            {
                "current" => RemediationStatus.PatchingOnSchedule,
                "per-user" => RemediationStatus.PerUserInstall,
                _ => RemediationStatus.ReviewFix
            }, status.Status);
            Assert.Equal(targets == 0, dto.NeedsContainment);
        }
        Assert.Equal(targets, (await PatchNow()).Raised);
        if (targets > 0)
        {
            var run = Assert.Single(_added);
            Assert.Equal(_ready.Id, run.HostId);
            Assert.Equal(Cve, run.AutomaticCve);
            Assert.Equal(IAutomaticPatchGuard.ManualKevRequester, run.AutomaticRequester);
        }
        else Assert.Empty(_added);
        _vulnerabilities.Verify(v => v.GetApplicationCveMatchesAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public void BothNewRoutes_AreBehindTheAdminSession()
    {
        var controller = typeof(Kintsugi.WebApi.Controllers.AdminVulnerabilitiesController);

        Assert.NotNull(Attribute.GetCustomAttribute(controller, typeof(Kintsugi.WebApi.Filters.RequireAdminSessionAttribute)));
        foreach (var action in new[] { "GetRemediation", "PatchNow" })
        {
            Assert.NotNull(controller.GetMethod(action));
        }
    }
}
