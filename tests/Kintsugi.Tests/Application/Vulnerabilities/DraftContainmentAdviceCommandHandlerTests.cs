using Moq;
using Kintsugi.Application.AiSettings;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.Vulnerabilities;
using Kintsugi.Application.Vulnerabilities.Commands.DraftContainmentAdvice;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Tests.Application.Vulnerabilities;

public class DraftContainmentAdviceCommandHandlerTests
{
    private readonly Mock<IAiProviderSettingsResolver> _settings = new();
    private readonly Mock<IVulnerabilityRepository> _vulnerabilities = new();
    private readonly Mock<IUpgradePathRepository> _paths = new();
    private readonly Mock<IManagedApplicationRepository> _managed = new();
    private readonly Mock<IPatchFailureRepository> _failures = new();
    private readonly Mock<IHostRepository> _hosts = new();
    private readonly Mock<IForcedPatchRunRepository> _runs = new();
    private readonly Mock<IInstalledPackageRepository> _packages = new();
    private readonly Mock<IKevExposureRepository> _exposures = new();
    private readonly Mock<IAutomaticPatchGuard> _guard = new();
    private readonly Mock<ICveContainmentDraftRepository> _drafts = new();
    private readonly Mock<IContainmentAdviceClient> _client = new();
    private readonly Mock<IUnitOfWork> _unitOfWork = new();

    private readonly List<Vulnerability> _kev = [];
    private readonly List<Vulnerability> _critical = [];
    private readonly List<ApplicationCveMatch> _matches = [];
    private readonly List<InstallationPatchStatus> _installations = [];
    private readonly List<CveContainmentDraft> _existing = [];
    private readonly List<CveContainmentDraft> _added = [];
    private readonly Host _pc = new("pc", "SERIAL-PC", "Windows 11");
    private int _next = 1;

    public DraftContainmentAdviceCommandHandlerTests()
    {
        _pc.RecordHeartbeat(HostStatus.Online);
        _exposures.Setup(e => e.ReadAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            var stamp = new KevExposureRefresh();
            var now = DateTimeOffset.UtcNow;
            stamp.Record(now, now, _detections.Count, new KevCoverage { CatalogueUtc = now, AdvisoryUtc = now });
            return new KevReading(stamp, _detections);
        });
        _guard.Setup(g => g.HasVerifiedFixAsync(It.IsAny<Host>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<InstallationPatchStatus>(), It.IsAny<string>(), It.IsAny<KevReading>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _settings.Setup(s => s.ResolveAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiProviderSettings(AiProvider.Anthropic, "k", null, "m"));
        _vulnerabilities.Setup(v => v.GetKnownExploitedAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => _kev);
        _vulnerabilities.Setup(v => v.GetCriticalAsync(It.IsAny<double>(), It.IsAny<CancellationToken>())).ReturnsAsync(() => _critical);
        _vulnerabilities.Setup(v => v.GetApplicationCveMatchesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => _matches);
        _vulnerabilities.Setup(v => v.GetOperatingSystemCveMatchesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _vulnerabilities.Setup(v => v.GetPackageCveMatchesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _hosts.Setup(h => h.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync([_pc]);
        _paths.Setup(p => p.GetInstallationPatchStatusesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => _installations);
        _paths.Setup(p => p.GetPathStatusesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _managed.Setup(m => m.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _failures.Setup(f => f.GetAllOutstandingAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _runs.Setup(r => r.GetUnexpiredAsync(It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _packages.Setup(p => p.GetHostCountsByTripleAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new Dictionary<PackageTriple, int>());
        _drafts.Setup(d => d.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => _existing);
        _drafts.Setup(d => d.GetAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string id, CancellationToken _) => _existing.FirstOrDefault(d => d.CveId == id));
        _drafts.Setup(d => d.AddAsync(It.IsAny<CveContainmentDraft>(), It.IsAny<CancellationToken>()))
            .Callback<CveContainmentDraft, CancellationToken>((d, _) => _added.Add(d));
        _client.Setup(c => c.DraftAsync(It.IsAny<AiProviderSettings>(), It.IsAny<ContainmentAdviceRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ContainmentAdvice(["Do it."], ["https://vendor.example/"], "m"));
    }

    /// <summary>One CVE matched to its own unsigned application on the one PC, so it needs containment.</summary>
    private Vulnerability Cve(bool kev = false, double score = 9.8, int hosts = 1, DateTimeOffset? modified = null)
    {
        var id = $"CVE-2026-{_next++:D4}";
        var v = Vulnerability.Create(id);
        v.ApplyNvdRecord("A flaw.", score, "CVSS:3.1/AV:N/AC:L/PR:N/UI:N/S:U/C:H/I:H/A:H", "CRITICAL", "3.1", DateTimeOffset.UtcNow.AddDays(-30), modified ?? DateTimeOffset.UtcNow.AddDays(-20));
        if (kev)
        {
            v.ApplyKevEntry(DateTimeOffset.UtcNow.AddDays(-5), null, false, null, "Patch.");
            _kev.Add(v);
        }
        else
        {
            _critical.Add(v);
        }

        var app = $"App{id}";
        _matches.Add(new ApplicationCveMatch(app.ToLowerInvariant(), "1.0", id));
        for (var i = 0; i < hosts; i++)
        {
            var host = i == 0 ? _pc : new Host($"h{i}", $"S{id}{i}", "Windows 11");
            host.RecordHeartbeat(HostStatus.Online);
            _installations.Add(new InstallationPatchStatus(host.Id, app, "1.0", true, "pm:winget", Signed: false));
            if (kev)
                _detections.Add(new(host.Id, host.SerialNumber, host.Hostname, host.LastSeenUtc, id, DateTimeOffset.UtcNow.AddDays(-3),
                    app, "1.0", Products: [new(app, "1.0", "nvd-kev", app.ToLowerInvariant(), Guid.NewGuid(), false, null, null)]));
            if (i > 0)
            {
                _extraHosts.Add(host);
            }
        }

        _hosts.Setup(h => h.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => [_pc, .. _extraHosts]);
        return v;
    }

    private readonly List<Host> _extraHosts = [];
    private readonly List<KevDetection> _detections = [];

    private Task<DraftContainmentAdviceResult> Run() =>
        new DraftContainmentAdviceCommandHandler(
            _settings.Object, _vulnerabilities.Object,
            new CveRemediationPlanner(_vulnerabilities.Object, _paths.Object, _managed.Object, _failures.Object, _hosts.Object, _runs.Object, _packages.Object,
            _exposures.Object, _guard.Object, TimeProvider.System),
            _drafts.Object, _client.Object, _unitOfWork.Object)
            .Handle(new DraftContainmentAdviceCommand(), CancellationToken.None);

    [Fact]
    public async Task WithNoAiProvider_DoesNothing()
    {
        _settings.Setup(s => s.ResolveAsync(It.IsAny<CancellationToken>())).ReturnsAsync((AiProviderSettings?)null);
        Cve(kev: true);

        Assert.Equal(0, (await Run()).Drafted);
        _client.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task DraftsAKevAndACriticalCveThatNeedContainment_AndStoresTheDraft_CommittingPerCve()
    {
        var kev = Cve(kev: true);
        Cve();

        var result = await Run();

        Assert.Equal(2, result.Drafted);
        var stored = _added.Single(d => d.CveId == kev.CveId);
        Assert.Equal(["Do it."], stored.Steps);
        Assert.Equal(["https://vendor.example/"], stored.Sources);
        Assert.NotNull(stored.DraftedUtc);
        _unitOfWork.Verify(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task ACveThatNeedsNoContainment_IsNotDrafted()
    {
        var v = Cve(kev: true);
        _installations.Clear();
        _installations.Add(new InstallationPatchStatus(_pc.Id, $"App{v.CveId}", "1.0", true, "pm:winget", Signed: true)); // patching on schedule

        Assert.Equal(0, (await Run()).Drafted);
    }

    [Fact]
    public async Task AtMostFivePerRun_KevFirst_ThenScore_ThenHostCount()
    {
        var order = new List<string>();
        _client.Setup(c => c.DraftAsync(It.IsAny<AiProviderSettings>(), It.IsAny<ContainmentAdviceRequest>(), It.IsAny<CancellationToken>()))
            .Callback<AiProviderSettings, ContainmentAdviceRequest, CancellationToken>((_, r, _) => order.Add(r.CveId))
            .ReturnsAsync(new ContainmentAdvice(["Do it."], ["https://vendor.example/"], "m"));
        var lowScore = Cve(score: 9.0);
        var bigger = Cve(score: 9.5, hosts: 3);
        var smaller = Cve(score: 9.5, hosts: 1);
        var highest = Cve(score: 10.0);
        var kev = Cve(kev: true, score: 5.0);
        var extra = Cve(score: 9.1);

        var result = await Run();

        Assert.Equal(5, result.Drafted);
        Assert.Equal([kev.CveId, highest.CveId, bigger.CveId, smaller.CveId, extra.CveId], order);
        Assert.DoesNotContain(lowScore.CveId, order);
    }

    [Fact]
    public async Task ASkipsAFreshDraft_ButRedraftsWhenNvdChangedTheCveSince()
    {
        var fresh = Cve(kev: true, modified: DateTimeOffset.UtcNow.AddDays(-10));
        var stale = Cve(kev: true, modified: DateTimeOffset.UtcNow.AddDays(-1));
        foreach (var (v, drafted) in new[] { (fresh, DateTimeOffset.UtcNow.AddDays(-2)), (stale, DateTimeOffset.UtcNow.AddDays(-5)) })
        {
            var d = CveContainmentDraft.Create(v.CveId);
            d.RecordDraft(["old"], ["https://old.example/"], "m", drafted);
            _existing.Add(d);
        }

        var result = await Run();

        Assert.Equal(1, result.Drafted);
        _client.Verify(c => c.DraftAsync(It.IsAny<AiProviderSettings>(), It.Is<ContainmentAdviceRequest>(r => r.CveId == stale.CveId), It.IsAny<CancellationToken>()), Times.Once);
        Assert.Equal(["Do it."], _existing.Single(d => d.CveId == stale.CveId).Steps);
    }

    [Fact]
    public async Task AFailedAttempt_IsNotRetriedForADay_ThenIs()
    {
        var v = Cve(kev: true);
        var failed = CveContainmentDraft.Create(v.CveId);
        failed.RecordFailure("The AI call failed (X).", DateTimeOffset.UtcNow.AddHours(-3));
        _existing.Add(failed);

        Assert.Equal(0, (await Run()).Drafted);

        _existing.Clear();
        var old = CveContainmentDraft.Create(v.CveId);
        old.RecordFailure("The AI call failed (X).", DateTimeOffset.UtcNow.AddHours(-25));
        _existing.Add(old);

        Assert.Equal(1, (await Run()).Drafted);
        Assert.Null(old.LastError);
    }

    [Fact]
    public async Task TheBudgetStopsTheRun_AndRecordsNothingForTheCveItStoppedOn()
    {
        Cve(kev: true);
        Cve(kev: true);
        _client.Setup(c => c.DraftAsync(It.IsAny<AiProviderSettings>(), It.IsAny<ContainmentAdviceRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new AiBudgetReachedException("limit"));

        var result = await Run();

        Assert.Equal(0, result.Drafted);
        Assert.Single(result.Warnings);
        Assert.Empty(_added);
        _client.Verify(c => c.DraftAsync(It.IsAny<AiProviderSettings>(), It.IsAny<ContainmentAdviceRequest>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task OtherFailures_AreRecordedWithoutTheMessage_AndTheRunContinues()
    {
        var first = Cve(kev: true, score: 10);
        var second = Cve(kev: true, score: 9);
        _client.Setup(c => c.DraftAsync(It.IsAny<AiProviderSettings>(), It.Is<ContainmentAdviceRequest>(r => r.CveId == first.CveId), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("https://secret.example/?key=abc"));

        var result = await Run();

        Assert.Equal(1, result.Drafted);
        var failed = _added.Single(d => d.CveId == first.CveId);
        Assert.Equal("The AI call failed (InvalidOperationException).", failed.LastError);
        Assert.Null(failed.DraftedUtc);
        Assert.DoesNotContain("secret", failed.LastError);
        Assert.Contains(_added, d => d.CveId == second.CveId && d.DraftedUtc is not null);
    }

    [Fact]
    public async Task AnUnusableAnswer_IsRecordedAsAFailure()
    {
        var v = Cve(kev: true);
        _client.Setup(c => c.DraftAsync(It.IsAny<AiProviderSettings>(), It.IsAny<ContainmentAdviceRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ContainmentAdvice?)null);

        Assert.Equal(0, (await Run()).Drafted);
        Assert.NotNull(_added.Single(d => d.CveId == v.CveId).LastError);
    }

    [Fact]
    public async Task ThePromptRequestCarriesNoHostIdentity()
    {
        var v = Cve(kev: true);
        ContainmentAdviceRequest? seen = null;
        _client.Setup(c => c.DraftAsync(It.IsAny<AiProviderSettings>(), It.IsAny<ContainmentAdviceRequest>(), It.IsAny<CancellationToken>()))
            .Callback<AiProviderSettings, ContainmentAdviceRequest, CancellationToken>((_, r, _) => seen = r)
            .ReturnsAsync(new ContainmentAdvice(["Do it."], ["https://vendor.example/"], "m"));

        await Run();

        var all = string.Join(" ", seen!.AffectedProducts.Concat(seen.Reasons).Append(seen.Description));
        Assert.DoesNotContain("SERIAL-PC", all);
        Assert.DoesNotContain("pc", all.Split(' '));
        Assert.Contains($"App{v.CveId} 1.0", seen.AffectedProducts);
        Assert.Contains(seen.Reasons, r => r.Contains("not signed"));
    }
}
