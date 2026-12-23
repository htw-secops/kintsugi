using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.SecurityAgentInstall;
using Kintsugi.Application.SecurityAgents.Commands.ReportSecurityAgents;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Tests.Application.SecurityAgentInstall;

public class SecurityAgentInstallTests
{
    private const string Falcon = "crowdstrike_falcon";
    private const string Cid = "0123456789ABCDEF0123456789ABCDEF-AB";
    private const string Token = "prov-token-123";
    private const string Aid = "0123456789abcdef0123456789abcdef";
    private static readonly byte[] Bytes = Encoding.UTF8.GetBytes("pretend this is a sensor installer");
    private static readonly string BytesSha = Convert.ToHexString(SHA256.HashData(Bytes)).ToLowerInvariant();

    // ---- fakes -------------------------------------------------------------------------------------------------

    private sealed class Clock : TimeProvider
    {
        // Not a fixed date: the report handler stamps jobs with the real clock, so a fixed one in the past made every new job "not before
        // now" (24 tests failed from 10:00 UTC on 1 Dec 2026). An hour ahead is always later than any stamp made during a test.
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow.AddHours(1);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Repo : ISecurityAgentInstallRepository
    {
        public SecurityAgentInstallPolicy? Policy { get; set; }
        public List<SecurityAgentInstallJob> Jobs { get; } = [];
        public List<SecurityAgentInstaller> Installers { get; } = [];
        public Task<SecurityAgentInstallPolicy?> GetPolicyAsync(CancellationToken ct) => Task.FromResult(Policy);
        public Task AddPolicyAsync(SecurityAgentInstallPolicy policy, CancellationToken ct) { Policy = policy; return Task.CompletedTask; }
        public Task<SecurityAgentInstallJob?> GetJobAsync(Guid id, CancellationToken ct) => Task.FromResult(Jobs.FirstOrDefault(j => j.Id == id));
        public Task<IReadOnlyList<SecurityAgentInstallJob>> GetJobsForHostAsync(Guid hostId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<SecurityAgentInstallJob>>(Jobs.Where(j => j.HostId == hostId).OrderByDescending(j => j.CreatedAtUtc).ToList());
        public Task<IReadOnlyList<SecurityAgentInstallJob>> GetJobsAsync(SecurityInstallStatus status, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<SecurityAgentInstallJob>>(Jobs.Where(j => j.Status == status).ToList());
        public Task<int> CountStartedSinceAsync(DateTimeOffset since, CancellationToken ct) => Task.FromResult(Jobs.Count(j => j.LastStartedUtc >= since));
        public Task AddJobAsync(SecurityAgentInstallJob job, CancellationToken ct) { Jobs.Add(job); return Task.CompletedTask; }
        public Task<SecurityAgentInstaller?> GetInstallerAsync(Guid id, CancellationToken ct) => Task.FromResult(Installers.FirstOrDefault(i => i.Id == id));
        public Task<SecurityAgentInstaller?> FindInstallerAsync(string provider, string sha256, CancellationToken ct) =>
            Task.FromResult(Installers.FirstOrDefault(i => i.Provider == provider && i.Sha256 == sha256));
        public Task AddInstallerAsync(SecurityAgentInstaller installer, CancellationToken ct) { Installers.Add(installer); return Task.CompletedTask; }
        public Task<IReadOnlyList<SecurityAgentInstaller>> GetInstallersToCacheAsync(CancellationToken ct)
        {
            var wanted = Jobs.Where(j => j.Status == SecurityInstallStatus.Queued && j.InstallerId != null).Select(j => j.InstallerId!.Value).ToHashSet();
            return Task.FromResult<IReadOnlyList<SecurityAgentInstaller>>(Installers.Where(i => !i.Cached && i.RejectedReason == null && wanted.Contains(i.Id)).ToList());
        }
    }

    private sealed class Storage : IAgentPackageStorage
    {
        public Dictionary<string, byte[]> Files { get; } = [];
        public Task<(long FileSizeBytes, string Sha256Hex)> SaveAsync(string platform, string fileName, Stream content, CancellationToken ct)
        {
            using var ms = new MemoryStream();
            content.CopyTo(ms);
            Files[platform + "/" + fileName] = ms.ToArray();
            return Task.FromResult((ms.Length, Convert.ToHexString(SHA256.HashData(ms.ToArray())).ToLowerInvariant()));
        }

        public Stream OpenRead(string platform, string fileName) => new MemoryStream(Files[platform + "/" + fileName]);
        public void Delete(string platform, string fileName) => Files.Remove(platform + "/" + fileName);
    }

    /// <summary>A second provider for the same job system: only this class and one registration would be new for a real one.</summary>
    private sealed class FakeProvider(string id) : ISecurityAgentInstallProvider
    {
        public string Id => id;
        public byte[] Served { get; set; } = Bytes;
        public string AdvertisedSha { get; set; } = BytesSha;
        public bool Down { get; set; }
        public bool PlainError { get; set; }
        public FalconFailureKind DownKind { get; set; } = FalconFailureKind.Other;
        public HashSet<string> Devices { get; } = [];
        public InstallerQuery? LastQuery { get; private set; }
        public bool HasInstaller { get; set; } = true;

        public Task<InstallerOffer?> FindInstallerAsync(InstallerQuery query, CancellationToken ct)
        {
            LastQuery = query;
            if (Down) throw new FalconConnectionException("vendor down", DownKind);
            return Task.FromResult<InstallerOffer?>(HasInstaller ? new InstallerOffer(query.Version, "exe", "setup.exe", AdvertisedSha, Bytes.Length) : null);
        }

        public Task<Stream> OpenInstallerAsync(string sha256, CancellationToken ct) => Task.FromResult<Stream>(new MemoryStream(Served));
        public Task<string> GetCustomerIdAsync(CancellationToken ct) => PlainError ? throw new ExternalServiceException("The installer is larger than the limit.") : Down ? throw new FalconConnectionException("vendor down", DownKind) : Task.FromResult(Cid);
        public Task<bool> DeviceExistsAsync(string deviceId, CancellationToken ct) =>
            Down ? throw new FalconConnectionException("vendor down", DownKind) : Task.FromResult(Devices.Contains(deviceId));
    }

    private sealed class FalconSettingsFake : IFalconSettingsRepository
    {
        public FalconSettings? Row { get; set; } = FalconSettings.Create(false, "client-id", "s3cret-value", "https://api.us-2.crowdstrike.com", null);
        public Task<FalconSettings?> GetAsync(CancellationToken ct) => Task.FromResult(Row);
        public Task AddAsync(FalconSettings settings, CancellationToken ct) { Row = settings; return Task.CompletedTask; }
    }

    private sealed class Alerts : IDeviceInvestigationRepository
    {
        public DeviceInvestigationSettings? Settings { get; set; }
        public Task<DeviceInvestigationSettings?> GetSettingsAsync(CancellationToken ct) => Task.FromResult(Settings);
        public Task AddSettingsAsync(DeviceInvestigationSettings settings, CancellationToken ct) => Task.CompletedTask;
        public Task AddAsync(DeviceInvestigation investigation, CancellationToken ct) => Task.CompletedTask;
        public Task<DeviceInvestigation?> GetLatestForHostAsync(Guid hostId, CancellationToken ct) => Task.FromResult<DeviceInvestigation?>(null);
        public Task<IReadOnlyList<DeviceInvestigation>> GetForHostSinceAsync(Guid hostId, DateTimeOffset sinceUtc, CancellationToken ct) => Task.FromResult<IReadOnlyList<DeviceInvestigation>>([]);
        public Task<IReadOnlyList<DeviceInvestigation>> GetUnfinishedAsync(DateTimeOffset alertSinceUtc, CancellationToken ct) => Task.FromResult<IReadOnlyList<DeviceInvestigation>>([]);
    }

    private sealed class Chat : IChatWebhookClient
    {
        public List<(string Url, string Text)> Posts { get; } = [];
        public Task PostAsync(string webhookUrl, string text, CancellationToken ct) { Posts.Add((webhookUrl, text)); return Task.CompletedTask; }
    }

    // ---- fixture -----------------------------------------------------------------------------------------------

    private readonly FalconSettingsFake _falconSettings = new();
    private readonly Alerts _alerts = new();
    private readonly Chat _chat = new();

    private readonly Clock _clock = new();
    private readonly Repo _repo = new();
    private readonly Storage _storage = new();
    private readonly FakeProvider _provider = new(Falcon);
    private readonly Mock<IHostRepository> _hosts = new();
    private readonly Mock<ISecurityAgentRepository> _agentsRepo = new();
    private readonly Mock<IUnitOfWork> _uow = new();
    private readonly Mock<IArtifactSigningService> _signing = new();
    private readonly List<HostSecurityAgent> _agents = [];
    private readonly Host _host = new("pc", "S1", "Windows 11");
    private string _provId = Falcon;

    public SecurityAgentInstallTests()
    {
        _hosts.Setup(r => r.GetBySerialNumberAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string serial, CancellationToken _) => serial == "S1" ? _host : null);
        _agentsRepo.Setup(r => r.GetForHostAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid id, CancellationToken _) => _agents.Where(a => a.HostId == id).ToList());
        _agentsRepo.Setup(r => r.AddAsync(It.IsAny<HostSecurityAgent>(), It.IsAny<CancellationToken>()))
            .Callback<HostSecurityAgent, CancellationToken>((a, _) => _agents.Add(a)).Returns(Task.CompletedTask);
        _agentsRepo.Setup(r => r.GetDeviceIdsForHostAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _repo.Policy = Policy();
        // A stand-in signature that shows exactly which text was signed.
        _signing.Setup(x => x.Sign(It.IsAny<string?>())).Returns((string? text) => "signed:" + text);
    }

    private static SecurityAgentInstallPolicy Policy(bool enabled = true, int perHour = 20, string provider = Falcon, string? token = Token) =>
        SecurityAgentInstallPolicy.Create(provider, enabled, perHour, "7.18.17106", "7.18.17106", "7.18.17106", token, null);

    private IEnumerable<ISecurityAgentInstallProvider> Providers => [_provider];

    private static ISecurityAgentExpectations Expecting(params string[] providers)
    {
        var e = new Mock<ISecurityAgentExpectations>();
        e.Setup(x => x.ExpectedFor(It.IsAny<string>())).Returns(providers);
        return e.Object;
    }

    private void SetAgent(SecurityAgentStatus status, string? deviceId = null, string provider = Falcon)
    {
        _agents.RemoveAll(a => a.Provider == provider);
        var row = HostSecurityAgent.Create(_host.Id, provider, _clock.Now);
        row.Report(status, null, null, deviceId, null, _clock.Now, null, _clock.Now);
        _agents.Add(row);
    }

    private Task Report(params SecurityAgentInput[] inputs) =>
        new ReportSecurityAgentsCommandHandler(_hosts.Object, _agentsRepo.Object, _uow.Object,
                new SecurityAgentInstallPlanner(_repo, Expecting(_provId)))
            .Handle(new ReportSecurityAgentsCommand("S1", inputs), CancellationToken.None);

    private Task ReportMissing(string provider = Falcon) =>
        Report(new SecurityAgentInput(provider, "missing", null, null, null, null, _clock.Now));

    private static InstallFacts Facts(string platform = "windows", string arch = "x64") =>
        new(platform, arch, "Windows 11", "10.0.22631", null, null, null, null);

    private Task<NextInstallDto> Next(string serial = "S1", InstallFacts? facts = null) =>
        new NextSecurityAgentInstallCommandHandler(_hosts.Object, _agentsRepo.Object, _repo, Providers, _uow.Object, _clock, _signing.Object, _falconSettings, NullLogger<NextSecurityAgentInstallCommandHandler>.Instance)
            .Handle(new NextSecurityAgentInstallCommand(serial, facts ?? Facts()), CancellationToken.None);

    private Task<ClaimInstallDto> Claim(Guid job, string serial = "S1") =>
        new ClaimSecurityAgentInstallCommandHandler(_hosts.Object, _repo, Providers, _uow.Object, _clock)
            .Handle(new ClaimSecurityAgentInstallCommand(serial, job), CancellationToken.None);

    private Task ReportInstall(Guid job, string status, string? reason = null, string? error = null, bool restart = false) =>
        new ReportSecurityAgentInstallCommandHandler(_hosts.Object, _repo, Providers, _storage, _uow.Object, _clock)
            .Handle(new ReportSecurityAgentInstallCommand("S1", job, status, reason, error, restart), CancellationToken.None);

    private Task<InstallMaintenanceResult> Maintain() =>
        new RunSecurityAgentInstallMaintenanceCommandHandler(_repo, _agentsRepo.Object, Providers, _storage, _uow.Object, _clock, _falconSettings, _alerts, _chat)
            .Handle(new RunSecurityAgentInstallMaintenanceCommand(), CancellationToken.None);

    /// <summary>Missing -> job queued -> installer cached -> offered. Returns the offered job id.</summary>
    private async Task<Guid> Offered()
    {
        SetAgent(SecurityAgentStatus.Missing);
        await ReportMissing();
        Assert.Null((await Next()).Job); // first ask: the server starts fetching the installer, nothing to offer yet
        await Maintain();
        return (await Next()).Job!.Id;
    }

    // ---- creating jobs -----------------------------------------------------------------------------------------

    [Fact]
    public async Task AHostReportingTheAgentMissing_GetsOneQueuedJob_AtThePinnedVersion()
    {
        await ReportMissing();
        await ReportMissing();

        var job = Assert.Single(_repo.Jobs);
        Assert.Equal(SecurityInstallStatus.Queued, job.Status);
        Assert.Equal("7.18.17106", job.Version);
        Assert.Equal("Windows", job.Platform);
    }

    [Fact]
    public async Task KillSwitchOff_NoJobIsCreated_AndAQueuedJobDoesNotStart()
    {
        await ReportMissing();
        var job = _repo.Jobs.Single();
        _repo.Policy = Policy(enabled: false, perHour: 20);
        await ReportMissing();
        Assert.Single(_repo.Jobs);

        Assert.Null((await Next()).Job);
        Assert.Equal("wait", (await Claim(job.Id)).State);
        Assert.Equal(SecurityInstallStatus.Queued, job.Status);
    }

    [Fact]
    public async Task NoPolicy_OrNoPinnedVersionForThePlatform_NoJob()
    {
        _repo.Policy = null;
        await ReportMissing();
        _repo.Policy = SecurityAgentInstallPolicy.Create(Falcon, true, null, null, "7.1.1", null, null, null);
        await ReportMissing();

        Assert.Empty(_repo.Jobs);
    }

    [Fact]
    public async Task AServer_AndAMeetingRoomDevice_AreLeftAlone()
    {
        var server = new Host("srv", "S2", "Windows Server 2022");
        var room = new Host("room-pc", "S3", "Windows 11");
        room.SetProfile(department: "Meeting Room");

        Assert.Equal("server", SecurityAgentInstallPlanner.WhyNot(server, _repo.Policy!, _clock.Now));
        Assert.Equal("excluded", SecurityAgentInstallPlanner.WhyNot(room, _repo.Policy!, _clock.Now));
        Assert.Null(SecurityAgentInstallPlanner.WhyNot(_host, _repo.Policy!, _clock.Now));
    }

    [Fact]
    public async Task AHostInMaintenance_IsLeftAlone()
    {
        _host.StartMaintenance(_clock.Now, null, "fixing it");
        await ReportMissing();
        Assert.Empty(_repo.Jobs);
    }

    [Theory]
    [InlineData("stopped", "sensor_stopped")]
    [InlineData("degraded", "sensor_degraded")]
    [InlineData("unknown", "sensor_unknown")]
    public async Task AnAgentThatIsStoppedDegradedOrUnknown_IsNeverInstalledOver_AndTheHostIsFlaggedForIt(string status, string reason)
    {
        await Report(new SecurityAgentInput(Falcon, status, null, null, null, null, _clock.Now));
        await Report(new SecurityAgentInput(Falcon, status, null, null, null, null, _clock.Now));

        var job = Assert.Single(_repo.Jobs);
        Assert.Equal(SecurityInstallStatus.PrechecksFailed, job.Status);
        Assert.Equal(reason, job.Reason);
        Assert.True(job.FlaggedForIt);
        Assert.Null((await Next()).Job);
    }

    [Fact]
    public async Task ASensorThatIsOk_GetsNothing()
    {
        await Report(new SecurityAgentInput(Falcon, "ok", null, "7.1", Aid, null, _clock.Now));
        Assert.Empty(_repo.Jobs);
    }

    // ---- the installer -----------------------------------------------------------------------------------------

    [Fact]
    public async Task InstallerWhoseHashMatches_IsCached_AndOffered_WithItsHashAndSize()
    {
        var id = await Offered();

        var offer = (await Next()).Job!;
        Assert.Equal(id, offer.Id);
        Assert.Equal(BytesSha, offer.Installer.Sha256);
        Assert.Equal(Bytes.Length, offer.Installer.SizeBytes);
        Assert.Single(_storage.Files);
    }

    [Fact]
    public async Task OfferedInstaller_CarriesTheServersSignatureOverProviderVersionKindAndHash()
    {
        await Offered();

        var offer = (await Next()).Job!;

        // Byte for byte what each agent's signed_text() builds; the agents' tests pin the same string.
        var text = $"kintsugi-security-installer:v1:{offer.Provider}:{offer.Version}:{offer.Installer.Kind}:{BytesSha}";
        Assert.Equal("signed:" + text, offer.Installer.Signature);
    }

    [Fact]
    public async Task InstallerWhoseHashDoesNotMatch_IsDeleted_NeverOffered_AndTheJobIsFlagged()
    {
        _provider.Served = Encoding.UTF8.GetBytes("something else entirely!!!!!!!!!!!!!");
        SetAgent(SecurityAgentStatus.Missing);
        await ReportMissing();
        await Next();

        var result = await Maintain();

        Assert.Equal(1, result.Rejected);
        Assert.Contains(result.Problems, p => p.Contains("refused", StringComparison.OrdinalIgnoreCase)); // what the service logs as an error
        Assert.Empty(_storage.Files);
        Assert.Null((await Next()).Job);
        var job = _repo.Jobs.Single();
        Assert.Equal(SecurityInstallStatus.Failed, job.Status);
        Assert.Equal("hash_mismatch", job.Reason);
        Assert.True(job.FlaggedForIt);
        Assert.NotNull((await _repo.GetInstallerAsync(job.InstallerId!.Value, default))!.RejectedReason);
    }

    [Fact]
    public async Task TheInstallerIsFetchedFromTheVendorOnce_ForManyDevices()
    {
        var opens = 0;
        var counting = new Mock<ISecurityAgentInstallProvider>();
        counting.Setup(p => p.Id).Returns(Falcon);
        counting.Setup(p => p.FindInstallerAsync(It.IsAny<InstallerQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new InstallerOffer("7.18.17106", "exe", "setup.exe", BytesSha, Bytes.Length));
        counting.Setup(p => p.OpenInstallerAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(() => { opens++; return Task.FromResult<Stream>(new MemoryStream(Bytes)); });

        for (var i = 0; i < 3; i++)
        {
            var host = new Host($"pc{i}", $"S1", "Windows 11");
            _repo.Jobs.Add(SecurityAgentInstallJob.Create(host.Id, Falcon, "Windows", "7.18.17106", _clock.Now));
        }

        var installer = SecurityAgentInstaller.Create(Falcon, "Windows", "7.18.17106", "exe", "setup.exe", BytesSha, Bytes.Length);
        _repo.Installers.Add(installer);
        foreach (var j in _repo.Jobs) j.AssignInstaller(installer.Id);

        var maintenance = new RunSecurityAgentInstallMaintenanceCommandHandler(_repo, _agentsRepo.Object, [counting.Object], _storage, _uow.Object, _clock, _falconSettings, _alerts, _chat);
        await maintenance.Handle(new RunSecurityAgentInstallMaintenanceCommand(), default);
        await maintenance.Handle(new RunSecurityAgentInstallMaintenanceCommand(), default);

        Assert.Equal(1, opens);
    }

    [Fact]
    public async Task NoInstallerForTheDevice_IsPrechecksFailed_WithTheReason()
    {
        _provider.HasInstaller = false;
        SetAgent(SecurityAgentStatus.Missing);
        await ReportMissing();

        Assert.Null((await Next()).Job);

        var job = _repo.Jobs.Single();
        Assert.Equal(SecurityInstallStatus.PrechecksFailed, job.Status);
        Assert.Equal("unsupported_os", job.Reason);
    }

    [Fact]
    public async Task AnUnsupportedArchitecture_IsPrechecksFailed_WithoutAskingTheVendor()
    {
        SetAgent(SecurityAgentStatus.Missing);
        await ReportMissing();

        Assert.Null((await Next(facts: Facts(arch: "x86"))).Job);

        Assert.Equal("unsupported_architecture", _repo.Jobs.Single().Reason);
        Assert.Null(_provider.LastQuery);
    }

    [Fact]
    public async Task TheVendorBeingDown_ChangesNothing_AndTheJobStaysQueued()
    {
        SetAgent(SecurityAgentStatus.Missing);
        await ReportMissing();
        _provider.Down = true;

        Assert.Null((await Next()).Job);
        Assert.Equal(SecurityInstallStatus.Queued, _repo.Jobs.Single().Status);
    }

    // ---- the claim, the limit and the secrets ------------------------------------------------------------------

    [Fact]
    public async Task Claim_GivesTheCustomerIdAndToken_AndStartsTheJob()
    {
        var id = await Offered();

        var claim = await Claim(id);

        Assert.Equal("go", claim.State);
        Assert.Equal(Cid, claim.CustomerId);
        Assert.Equal(Token, claim.ProvisioningToken);
        Assert.Equal(SecurityInstallStatus.Installing, _repo.Jobs.Single().Status);
        Assert.DoesNotContain(Cid, claim.ToString());
    }

    [Fact]
    public async Task TheHourlyLimit_MakesTheRestWait_UntilTheNextWindow()
    {
        _repo.Policy = Policy(perHour: 1);
        var first = await Offered();
        var other = SecurityAgentInstallJob.Create(Guid.NewGuid(), Falcon, "Windows", "7.18.17106", _clock.Now);
        other.Start(_clock.Now); // another device started one just now
        _repo.Jobs.Add(other);

        Assert.Equal("wait", (await Claim(first)).State);
        Assert.Equal(SecurityInstallStatus.Queued, _repo.Jobs.First(j => j.Id == first).Status);

        _clock.Now = _clock.Now.AddMinutes(61);
        Assert.Equal("go", (await Claim(first)).State);
    }

    [Fact]
    public async Task ACustomerIdInTheInstallersOutput_NeverReachesTheJob()
    {
        var id = await Offered();
        await Claim(id);

        await ReportInstall(id, "failed", "install_failed", $"setup failed: CID={Cid} ProvToken={Token} and again {Cid.ToLowerInvariant()}");

        var job = _repo.Jobs.Single();
        Assert.DoesNotContain(Cid, job.Error!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Token, job.Error!);
        Assert.Contains("[redacted]", job.Error);
    }

    [Fact]
    public async Task IfTheCustomerIdCannotBeFetchedToScrubWith_TheErrorTextIsDropped_NotStored()
    {
        var id = await Offered();
        await Claim(id);
        _provider.Down = true;

        await ReportInstall(id, "failed", "install_failed", $"CID={Cid}");

        Assert.Null(_repo.Jobs.Single().Error);
    }

    [Fact]
    public void AnyCustomerIdShape_IsScrubbed_EvenOneTheServerDoesNotHold()
    {
        var text = InstallHandlerSupportScrub("fail 00112233445566778899aabbccddeeff-1a here");
        Assert.DoesNotContain("00112233", text);
    }

    private static string InstallHandlerSupportScrub(string text) =>
        (string)typeof(SecurityAgentInstallPlanner).Assembly.GetType("Kintsugi.Application.SecurityAgentInstall.InstallHandlerSupport")!
            .GetMethod("Scrub")!.Invoke(null, [text, new string?[] { null }])!;

    // ---- reports, retries and the audit trail ------------------------------------------------------------------

    [Theory]
    [InlineData("mdm_profile_missing")]
    [InlineData("unsupported_kernel")]
    [InlineData("conflicting_agent")]
    [InlineData("low_disk")]
    [InlineData("unsupported_os")]
    [InlineData("unsupported_architecture")]
    public async Task PrechecksThatFail_AreRecordedWithTheirReason_AndFlagged(string reason)
    {
        SetAgent(SecurityAgentStatus.Missing);
        await ReportMissing();
        await Next();
        await Maintain();
        var id = (await Next()).Job!.Id;

        await ReportInstall(id, "prechecks_failed", reason);

        var job = _repo.Jobs.Single();
        Assert.Equal(SecurityInstallStatus.PrechecksFailed, job.Status);
        Assert.Equal(reason, job.Reason);
        Assert.True(job.FlaggedForIt);
    }

    [Fact]
    public async Task AFailedInstall_IsRetriedAfterADelay_AtMostTwice_ThenFlagged()
    {
        var id = await Offered();
        var job = _repo.Jobs.Single();

        await Claim(id);
        await ReportInstall(id, "failed", "install_failed", "boom 1");
        Assert.Equal(SecurityInstallStatus.Queued, job.Status);
        _clock.Now = _clock.Now.AddMinutes(30);
        Assert.Equal("wait", (await Claim(id)).State); // still inside the one-hour delay
        _clock.Now = _clock.Now.AddMinutes(91);
        Assert.Equal("go", (await Claim(id)).State);
        await ReportInstall(id, "failed", "install_failed", "boom 2");
        Assert.Equal(SecurityInstallStatus.Queued, job.Status);
        _clock.Now = _clock.Now.AddHours(5);
        Assert.Equal("go", (await Claim(id)).State);
        await ReportInstall(id, "failed", "install_failed", "boom 3");

        Assert.Equal(SecurityInstallStatus.Failed, job.Status);
        Assert.True(job.FlaggedForIt);
        Assert.Equal(3, job.Attempts);
    }

    [Fact]
    public async Task AHashMismatchOnTheDevice_IsNotRetried_DropsTheStoredCopy_AndIsFlagged()
    {
        var id = await Offered();
        await Claim(id);

        await ReportInstall(id, "failed", "hash_mismatch");

        var job = _repo.Jobs.Single();
        Assert.Equal(SecurityInstallStatus.Failed, job.Status);
        Assert.True(job.FlaggedForIt);
        Assert.Empty(_storage.Files);
        Assert.False((await _repo.GetInstallerAsync(job.InstallerId!.Value, default))!.Cached);
    }

    [Fact]
    public async Task AnInstallerIsServedOnlyWhileTheJobIsInstalling_AndOnlyToItsOwnHost()
    {
        var id = await Offered();
        var handler = new GetSecurityAgentInstallerQueryHandler(_hosts.Object, _repo, _storage);

        await Assert.ThrowsAsync<ConflictException>(() => handler.Handle(new GetSecurityAgentInstallerQuery("S1", id), default));
        await Claim(id);
        var file = await handler.Handle(new GetSecurityAgentInstallerQuery("S1", id), default);
        Assert.Equal(BytesSha, file.Sha256);

        var other = new Host("other", "S9", "Windows 11");
        _hosts.Setup(r => r.GetBySerialNumberAsync("S9", It.IsAny<CancellationToken>())).ReturnsAsync(other);
        await Assert.ThrowsAsync<NotFoundException>(() => handler.Handle(new GetSecurityAgentInstallerQuery("S9", id), default));
        await Assert.ThrowsAsync<NotFoundException>(() => Claim(id, "S9"));
    }

    [Fact]
    public async Task AnAgentThatReportsForADifferentState_IsRefused()
    {
        var id = await Offered();

        await Assert.ThrowsAsync<ConflictException>(() => ReportInstall(id, "installed")); // never claimed
    }

    // ---- verification ------------------------------------------------------------------------------------------

    [Fact]
    public async Task InstalledThenTheAgentIsOkWithADeviceId_AndFalconKnowsIt_IsVerified()
    {
        var id = await Offered();
        await Claim(id);
        await ReportInstall(id, "installed");
        _clock.Now = _clock.Now.AddMinutes(2);
        SetAgent(SecurityAgentStatus.Ok, Aid);
        _provider.Devices.Add(Aid);

        var result = await Maintain();

        Assert.Equal(1, result.Verified);
        var job = _repo.Jobs.Single();
        Assert.Equal(SecurityInstallStatus.Verified, job.Status);
        Assert.NotNull(job.VerifiedUtc);
    }

    [Fact]
    public async Task InstalledButNeverInFalconWithin90Minutes_Fails_AndIsFlagged()
    {
        var id = await Offered();
        await Claim(id);
        await ReportInstall(id, "installed");
        SetAgent(SecurityAgentStatus.Ok, Aid); // the agent says ok, Falcon does not know the id

        await Maintain();
        Assert.Equal(SecurityInstallStatus.Installed, _repo.Jobs.Single().Status);

        _clock.Now = _clock.Now.AddMinutes(91);
        var result = await Maintain();

        Assert.Equal(1, result.TimedOut);
        var job = _repo.Jobs.Single();
        Assert.Equal(SecurityInstallStatus.Failed, job.Status);
        Assert.Equal("verification_timeout", job.Reason);
        Assert.True(job.FlaggedForIt);
    }

    [Fact]
    public async Task AnInstallThatWasClaimedAndNeverReported_TimesOutAndIsRetried()
    {
        var id = await Offered();
        await Claim(id);

        _clock.Now = _clock.Now.AddMinutes(61);
        await Maintain();

        var job = _repo.Jobs.Single();
        Assert.Equal(SecurityInstallStatus.Queued, job.Status);
        Assert.Equal("installer_timeout", job.Reason);
    }

    [Fact]
    public async Task ARestartNeededByTheInstaller_IsRecordedOnTheJob()
    {
        var id = await Offered();
        await Claim(id);

        await ReportInstall(id, "installed", restart: true);

        Assert.True(_repo.Jobs.Single().RestartRequired);
    }

    [Fact]
    public async Task AFlaggedJobBlocksANewOne_UntilAPersonClearsIt()
    {
        var id = await Offered();
        await Claim(id);
        await ReportInstall(id, "failed", "hash_mismatch");
        await ReportMissing();
        Assert.Single(_repo.Jobs);

        var handlers = new SecurityAgentInstallAdminHandlers(_repo, _uow.Object);
        await handlers.Handle(new ClearSecurityAgentInstallFlagCommand(id), default);
        await ReportMissing();

        Assert.Equal(2, _repo.Jobs.Count);
    }

    // ---- a second provider -------------------------------------------------------------------------------------

    [Fact]
    public async Task ASecondProvider_RunsTheWholeFlow_WithNoChangeToTheJobSystem()
    {
        var acme = new FakeProvider("acme_edr");
        _provId = "acme_edr";
        _repo.Policy = Policy(provider: "acme_edr");
        var providers = new ISecurityAgentInstallProvider[] { _provider, acme };
        SetAgent(SecurityAgentStatus.Missing, provider: "acme_edr");
        await ReportMissing("acme_edr");

        var next = new NextSecurityAgentInstallCommandHandler(_hosts.Object, _agentsRepo.Object, _repo, providers, _uow.Object, _clock, _signing.Object, _falconSettings, NullLogger<NextSecurityAgentInstallCommandHandler>.Instance);
        await next.Handle(new NextSecurityAgentInstallCommand("S1", Facts()), default);
        await new RunSecurityAgentInstallMaintenanceCommandHandler(_repo, _agentsRepo.Object, providers, _storage, _uow.Object, _clock, _falconSettings, _alerts, _chat)
            .Handle(new RunSecurityAgentInstallMaintenanceCommand(), default);
        var offer = (await next.Handle(new NextSecurityAgentInstallCommand("S1", Facts()), default)).Job!;
        var claim = await new ClaimSecurityAgentInstallCommandHandler(_hosts.Object, _repo, providers, _uow.Object, _clock)
            .Handle(new ClaimSecurityAgentInstallCommand("S1", offer.Id), default);

        Assert.Equal("acme_edr", offer.Provider);
        Assert.Equal("go", claim.State);
        Assert.Null(_provider.LastQuery); // the Falcon fake was never asked
        Assert.NotNull(acme.LastQuery);
    }

    [Fact]
    public void ThePolicyRefusesToTurnOnWithNoPinnedVersion_AndNeverReturnsItsToken()
    {
        Assert.Throws<Kintsugi.Domain.Exceptions.DomainException>(() =>
            SecurityAgentInstallPolicy.Create(Falcon, true, null, null, null, null, null, null));
        Assert.Throws<Kintsugi.Domain.Exceptions.DomainException>(() =>
            SecurityAgentInstallPolicy.Create(Falcon, true, null, "7.1'; drop", null, null, null, null));

        var dto = new SecurityAgentInstallAdminHandlers(_repo, _uow.Object)
            .Handle(new GetSecurityAgentInstallPolicyQuery(), default).Result;
        Assert.True(dto.HasProvisioningToken);
        Assert.DoesNotContain(Token, System.Text.Json.JsonSerializer.Serialize(dto));
    }

    // ---- a Falcon connection that is failing (IP-1338) ---------------------------------------------------------

    private const string Hook = "https://hooks.slack.com/services/T000/B000/XXXX";

    [Fact]
    public async Task WhenTheVendorCannotBeAsked_NextStillSaysNoJob_ButTheJobAndTheSettingsKeepTheWords()
    {
        SetAgent(SecurityAgentStatus.Missing);
        await ReportMissing();
        _provider.Down = true;

        var next = await Next();

        Assert.Null(next.Job);
        var job = Assert.Single(_repo.Jobs);
        Assert.Equal(SecurityInstallStatus.Queued, job.Status); // still queued: the next cycle asks again
        Assert.Equal("vendor down", job.Error);
        Assert.Equal("vendor down", _falconSettings.Row!.LastError);
        Assert.NotNull(_falconSettings.Row.LastErrorUtc);
    }

    [Fact]
    public async Task ABackgroundFailureAlertsOnceOnTheThirdPass_AndNotAgainUntilAPassHasWorked()
    {
        _alerts.Settings = DeviceInvestigationSettings.Create(false, null, null, cveAlertWebhookUrl: Hook);
        _falconSettings.Row!.RecordConnectionError("an earlier failure", _clock.Now); // a failure is open, so the pass asks Falcon
        _provider.Down = true;

        await Maintain();
        await Maintain();
        Assert.Empty(_chat.Posts);

        await Maintain();
        var post = Assert.Single(_chat.Posts);
        Assert.Equal(Hook, post.Url);
        Assert.Equal("Kintsugi cannot reach CrowdStrike: vendor down. Security agent installs and Falcon tagging are paused until it works.", post.Text);

        await Maintain();
        await Maintain();
        Assert.Single(_chat.Posts); // still failing: said once

        _provider.Down = false;
        await Maintain(); // a pass that worked: the run of failures is over
        Assert.Equal(0, _falconSettings.Row.FailedPasses);
        Assert.False(_falconSettings.Row.ConnectionAlertSent);

        _provider.Down = true;
        _falconSettings.Row.RecordConnectionError("failing again", _clock.Now);
        await Maintain();
        await Maintain();
        await Maintain();
        Assert.Equal(2, _chat.Posts.Count); // a new run of failures alerts again
    }

    [Theory]
    [InlineData(FalconFailureKind.Auth, "CrowdStrike refused Kintsugi's API client:")]
    [InlineData(FalconFailureKind.Permission, "CrowdStrike refused Kintsugi's API client:")]
    [InlineData(FalconFailureKind.Server, "CrowdStrike is having a problem on its side:")]
    [InlineData(FalconFailureKind.Network, "Kintsugi cannot reach CrowdStrike:")]
    [InlineData(FalconFailureKind.Redirect, "Kintsugi cannot reach CrowdStrike:")]
    [InlineData(FalconFailureKind.RateLimit, "Kintsugi cannot reach CrowdStrike:")]
    [InlineData(FalconFailureKind.Other, "Kintsugi cannot reach CrowdStrike:")]
    public async Task TheAlertLeadInIsChosenByTheKindOfFailure(FalconFailureKind kind, string leadIn)
    {
        _alerts.Settings = DeviceInvestigationSettings.Create(false, null, null, cveAlertWebhookUrl: Hook);
        _falconSettings.Row!.RecordConnectionError("an earlier failure", _clock.Now);
        _provider.Down = true;
        _provider.DownKind = kind;

        await Maintain();
        await Maintain();
        await Maintain();

        Assert.Equal($"{leadIn} vendor down. Security agent installs and Falcon tagging are paused until it works.", Assert.Single(_chat.Posts).Text);
    }

    [Fact]
    public async Task TheRecoveryProbe_AsksTheFalconProviderByItsId_NotTheFirstRegisteredOne()
    {
        _falconSettings.Row!.RecordConnectionError("an earlier failure", _clock.Now);
        var other = new FakeProvider("acme_edr") { Down = true };
        var providers = new ISecurityAgentInstallProvider[] { other, _provider };

        await new RunSecurityAgentInstallMaintenanceCommandHandler(_repo, _agentsRepo.Object, providers, _storage, _uow.Object, _clock, _falconSettings, _alerts, _chat)
            .Handle(new RunSecurityAgentInstallMaintenanceCommand(), default);

        Assert.Equal(0, _falconSettings.Row.FailedPasses); // the first provider is down; the Falcon one answered
    }

    [Fact]
    public async Task AnErrorThatIsNotAConnectionFailure_NeverCountsAsAFailedPass_NorAppearsInTheAlert()
    {
        _alerts.Settings = DeviceInvestigationSettings.Create(false, null, null, cveAlertWebhookUrl: Hook);
        _falconSettings.Row!.RecordConnectionError("an earlier failure", _clock.Now);
        _provider.PlainError = true; // e.g. "installer is larger than the limit", "no installer at the pinned version"

        for (var i = 0; i < 5; i++)
        {
            await Maintain();
        }

        Assert.Equal(0, _falconSettings.Row.FailedPasses);
        Assert.Empty(_chat.Posts);
    }

    [Fact]
    public async Task WithNoWebhook_TheFailureIsOnlyOnTheSettings()
    {
        _falconSettings.Row!.RecordConnectionError("an earlier failure", _clock.Now);
        _provider.Down = true;

        for (var i = 0; i < 4; i++)
        {
            await Maintain();
        }

        Assert.Empty(_chat.Posts);
        Assert.NotNull(_falconSettings.Row.LastError);
    }

    [Fact]
    public async Task APassWithNoFalconCallAndNoOpenFailure_ChangesNothing()
    {
        _provider.Down = true; // would fail, but nothing asks it

        await Maintain();

        Assert.Equal(0, _falconSettings.Row!.FailedPasses);
        Assert.Null(_falconSettings.Row.LastError);
    }
}
