using System.Net;
using System.Text;
using Kintsugi.Application.AssetRegister.Queries.GetIntegrationHostHealth;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Hosts;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Exceptions;
using Kintsugi.Infrastructure.AssetRegister;
using Kintsugi.Infrastructure.OutlookSignatures;

namespace Kintsugi.Tests.Application.AssetRegister;

/// <summary>The pure rules behind the asset register (IP-1011): who may read host health, what each host's health
/// says, the agents' disk-encryption word, and the feed's snake_case wire shape.</summary>
public class AssetRegisterRulesTests
{
    private const string HostsPage = "https://kintsugi.example.com/hosts";
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    private static IReadOnlyList<WindowsPatchBaseline> Baselines() =>
        [WindowsPatchBaseline.Create("26100", 9974, Now.AddDays(-20)), WindowsPatchBaseline.Create("26200", 9974, Now.AddDays(-20))];

    private static Host Seen(string os = "Windows 11 Pro", string? versionId = "26200.9974", bool? updateAvailable = false)
    {
        var host = new Host("PC-1", " 5cg4123abc ", os, operatingSystemUpdateAvailable: updateAvailable, agentVersion: "0.44.0", operatingSystemVersionId: versionId);
        host.RecordHeartbeat(Kintsugi.Domain.Enums.HostStatus.Online);
        return host;
    }

    private static IntegrationHostHealth Health(Host host, bool failing = false) =>
        IntegrationHostHealth.Of(host, failing, Baselines(), HostsPage, Now);

    // ---- who may read host health ----

    [Fact]
    public void KevCallers_AreTheirOwnList_AndNullKeepsIt()
    {
        var settings = AssetRegisterSettings.Create(false, null, "https://x.example.com/", ["health@example.com"], kevCallers: [" KEV@Example.com ", "kev@example.com"]);

        Assert.Equal(["kev@example.com"], settings.KevCallerList);
        Assert.True(settings.IsKevCaller("Kev@example.com"));
        Assert.False(settings.IsKevCaller("health@example.com"));
        Assert.False(settings.IsHealthCaller("kev@example.com"));

        settings.Update(false, null, "https://x.example.com/", ["health@example.com"], kevCallers: null);
        Assert.Equal(["kev@example.com"], settings.KevCallerList);

        settings.Update(false, null, "https://x.example.com/", ["health@example.com"], kevCallers: []);
        Assert.Empty(settings.KevCallerList);
        Assert.False(settings.IsKevCaller("kev@example.com"));
    }

    [Fact]
    public void RemovalCallers_AreTheirOwnList_AndNullKeepsIt()
    {
        var settings = AssetRegisterSettings.Create(false, null, "https://x.example.com/", ["health@example.com"], ["horizon@example.com"], ["kev@example.com"], removalCallers: [" Remove@Example.com ", "remove@example.com"]);

        Assert.Equal(["remove@example.com"], settings.RemovalCallerList);
        Assert.True(settings.IsRemovalCaller("REMOVE@example.com"));
        // Being on any other list is not being allowed to remove hosts, and the reverse.
        Assert.False(settings.IsRemovalCaller("health@example.com"));
        Assert.False(settings.IsRemovalCaller("horizon@example.com"));
        Assert.False(settings.IsRemovalCaller("kev@example.com"));
        Assert.False(settings.IsHealthCaller("remove@example.com"));
        Assert.False(settings.IsHorizonCaller("remove@example.com"));
        Assert.False(settings.IsKevCaller("remove@example.com"));

        settings.Update(false, null, "https://x.example.com/", ["health@example.com"], removalCallers: null);
        Assert.Equal(["remove@example.com"], settings.RemovalCallerList);

        settings.Update(false, null, "https://x.example.com/", ["health@example.com"], removalCallers: []);
        Assert.Empty(settings.RemovalCallerList);
        Assert.False(settings.IsRemovalCaller("remove@example.com"));
    }

    [Fact]
    public void ANewSettingsRow_RefusesEveryRemovalCaller()
    {
        Assert.Empty(AssetRegisterSettings.Create(false, null, null, []).RemovalCallerList);
    }

    [Fact]
    public void RemovalCallers_MustBeEmailAddresses_AndAtMostTheCap()
    {
        Assert.Throws<DomainException>(() => AssetRegisterSettings.Create(false, null, null, [], removalCallers: ["not-an-email"]));
        var atCap = Enumerable.Range(0, AssetRegisterSettings.MaxRemovalCallers).Select(i => $"u{i}@example.com").ToList();
        Assert.Equal(20, AssetRegisterSettings.Create(false, null, null, [], removalCallers: atCap).RemovalCallerList.Count);
        Assert.Throws<DomainException>(() => AssetRegisterSettings.Create(false, null, null, [], removalCallers: [.. atCap, "one-more@example.com"]));
    }

    [Fact]
    public void KevCallers_MustBeEmailAddresses_AndAtMostTheCap()
    {
        Assert.Throws<DomainException>(() => AssetRegisterSettings.Create(false, null, null, [], kevCallers: ["not-an-email"]));
        var tooMany = Enumerable.Range(0, AssetRegisterSettings.MaxKevCallers + 1).Select(i => $"u{i}@example.com").ToList();
        Assert.Throws<DomainException>(() => AssetRegisterSettings.Create(false, null, null, [], kevCallers: tooMany));
    }

    [Fact]
    public void NoCallersOrNoSettings_RefuseEveryone()
    {
        var empty = AssetRegisterSettings.Create(false, null, "https://kintsugi.example.com/x", null);

        Assert.False(empty.IsHealthCaller("reader@example.com"));
        Assert.Empty(empty.HealthCallerList);
    }

    [Fact]
    public void Callers_AreMatchedIgnoringCase_AndStoredOncePerAddress()
    {
        var settings = AssetRegisterSettings.Create(false, null, "aud", ["Reader@Example.com", " reader@example.com ", ""]);

        Assert.Equal(["reader@example.com"], settings.HealthCallerList);
        Assert.True(settings.IsHealthCaller("READER@example.com"));
        Assert.False(settings.IsHealthCaller("reader@example.com.evil.example"));
        Assert.False(settings.IsHealthCaller(null));
    }

    [Fact]
    public void TheHorizonList_IsItsOwn_AndANullSaveKeepsIt()
    {
        var settings = AssetRegisterSettings.Create(false, null, "aud", ["health@example.com"], ["Horizon@Example.com"]);

        Assert.True(settings.IsHorizonCaller("horizon@example.com"));
        Assert.False(settings.IsHorizonCaller("health@example.com"));
        Assert.False(settings.IsHealthCaller("horizon@example.com"));

        settings.Update(false, null, "aud", ["health@example.com"], null);
        Assert.Equal(["horizon@example.com"], settings.HorizonCallerList);

        settings.Update(false, null, "aud", ["health@example.com"], []);
        Assert.Empty(settings.HorizonCallerList);
    }

    [Theory]
    [InlineData(true, null, "needs a URL")]
    [InlineData(false, "http://register.example.com/feed", "https")]
    [InlineData(false, "https://user:pass@register.example.com/feed", "https")]
    public void ABadPullSetting_IsRefused(bool enabled, string? url, string expected)
    {
        var error = Assert.Throws<DomainException>(() => AssetRegisterSettings.Create(enabled, url, null, null));
        Assert.Contains(expected, error.Message);
    }

    [Fact]
    public void ACallerThatIsNotAnEmail_IsRefused() =>
        Assert.Throws<DomainException>(() => AssetRegisterSettings.Create(false, null, "aud", ["not an email"]));

    [Fact]
    public void ThePullsAudience_IsItsUrl()
    {
        var settings = AssetRegisterSettings.Create(true, " https://register.example.com/v1/register ", "other", null);
        Assert.Equal("https://register.example.com/v1/register", settings.TokenAudience);
    }

    // ---- what host health says ----

    [Fact]
    public void AHealthyHost_IsActiveAndOk_KeyedByItsUpperCasedSerial_WithADeepLink()
    {
        var health = Health(Seen());

        Assert.Equal("5CG4123ABC", health.Serial);
        Assert.Equal((IntegrationHostHealth.Active, IntegrationHostHealth.Ok), (health.AgentState, health.OsUpdateState));
        Assert.Equal("unknown", health.DiskEncryption); // an agent that never reported it
        Assert.Equal(HostsPage + "?search=5CG4123ABC", health.HostUrl);
    }

    [Fact]
    public void TheDeepLink_EscapesTheSerial() =>
        Assert.Equal(HostsPage + "?search=A%26B%20C", IntegrationHostHealth.Of(new Host("x", "a&b c"), false, [], HostsPage, Now).HostUrl);

    [Fact]
    public void AgentState_IsRemovedOnceRemovalIsAsked_AndInactiveAfterAWeekSilent()
    {
        var removed = Seen();
        removed.RequestRemoval();
        Assert.Equal(IntegrationHostHealth.Removed, Health(removed).AgentState);

        var neverSeen = new Host("PC-2", "S2");
        Assert.Equal(IntegrationHostHealth.Inactive, Health(neverSeen).AgentState);

        var seenRecently = Seen();
        Assert.Equal(IntegrationHostHealth.Active, IntegrationHostHealth.Of(seenRecently, false, Baselines(), HostsPage, DateTimeOffset.UtcNow.AddDays(6)).AgentState);
        Assert.Equal(IntegrationHostHealth.Inactive, IntegrationHostHealth.Of(seenRecently, false, Baselines(), HostsPage, DateTimeOffset.UtcNow.AddDays(8)).AgentState);
    }

    [Fact]
    public void OsUpdateState_TakesTheWorstThatApplies()
    {
        Assert.Equal(IntegrationHostHealth.Pending, Health(Seen(updateAvailable: true)).OsUpdateState);
        Assert.Equal(IntegrationHostHealth.Pending, Health(Seen(versionId: "26200.9000")).OsUpdateState); // behind the baseline

        var reboot = Seen(updateAvailable: true);
        reboot.RecordRestartState(true, "updates installed", Now);
        Assert.Equal(IntegrationHostHealth.Reboot, Health(reboot).OsUpdateState);
        Assert.Equal(IntegrationHostHealth.Failing, Health(reboot, failing: true).OsUpdateState);

        var old = Seen(versionId: "22631.4000");
        Assert.Equal(IntegrationHostHealth.OldBuild, Health(old, failing: true).OsUpdateState);
        Assert.Equal(IntegrationHostHealth.OldBuild, Health(Seen(versionId: "26100.9974")).OsUpdateState); // 24H2 Pro, past 13 Oct 2026
        Assert.Equal(IntegrationHostHealth.Ok, Health(Seen("Windows 11 Enterprise", "26100.9974")).OsUpdateState);
        Assert.Equal(IntegrationHostHealth.Ok, Health(Seen("Windows Server 2022 Standard", "20348.2000")).OsUpdateState);
        Assert.Equal(IntegrationHostHealth.Ok, Health(Seen("macOS 15.1", null)).OsUpdateState);
    }

    // ---- the agents' disk-encryption word ----

    [Fact]
    public void DiskEncryption_KeepsTheLastAnswerOnNull_AndIgnoresAWordItDoesNotKnow()
    {
        var host = new Host("PC-1", "S1");
        host.RecordDiskEncryption("suspended", DateTimeOffset.UtcNow);
        host.RecordDiskEncryption(null, DateTimeOffset.UtcNow);
        host.RecordDiskEncryption("partly", DateTimeOffset.UtcNow);
        host.RecordDiskEncryption("ON", DateTimeOffset.UtcNow);

        Assert.Equal("suspended", host.DiskEncryption);
        Assert.Equal("suspended", HostDto.FromEntity(host).DiskEncryption);
    }

    // ---- IP-1189: unknown holds the last definite state for 7 days ----

    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("on")]
    [InlineData("off")]
    [InlineData("suspended")]
    public void DiskEncryption_UnknownWithinGrace_KeepsDefiniteStateAndReadTime(string state)
    {
        var host = new Host("PC-1", "S1");
        host.RecordDiskEncryption(state, T0);
        host.RecordDiskEncryption("unknown", T0.AddDays(1));

        Assert.Equal(state, host.DiskEncryption);
        Assert.Equal(T0, host.DiskEncryptionReadUtc);
    }

    [Fact]
    public void DiskEncryption_UnknownAtExactlySevenDays_StillHolds()
    {
        var host = new Host("PC-1", "S1");
        host.RecordDiskEncryption("on", T0);
        host.RecordDiskEncryption("unknown", T0 + Host.DiskEncryptionUnknownGrace);

        Assert.Equal("on", host.DiskEncryption);
    }

    [Fact]
    public void DiskEncryption_UnknownAfterGrace_IsRecorded_AndReadTimeStays()
    {
        var host = new Host("PC-1", "S1");
        host.RecordDiskEncryption("on", T0);
        host.RecordDiskEncryption("unknown", T0.AddDays(8));

        Assert.Equal("unknown", host.DiskEncryption);
        Assert.Equal(T0, host.DiskEncryptionReadUtc);
    }

    [Fact]
    public void DiskEncryption_UnknownWithNoEarlierState_IsUnknown()
    {
        var host = new Host("PC-1", "S1");
        host.RecordDiskEncryption("unknown", T0);

        Assert.Equal("unknown", host.DiskEncryption);
        Assert.Null(host.DiskEncryptionReadUtc);
    }

    [Fact]
    public void DiskEncryption_DefiniteReplacesDefinite_AndMovesReadTime_NullAndUnknownWordsKeepBoth()
    {
        var host = new Host("PC-1", "S1");
        host.RecordDiskEncryption("on", T0);
        host.RecordDiskEncryption("off", T0.AddDays(2));
        Assert.Equal("off", host.DiskEncryption);
        Assert.Equal(T0.AddDays(2), host.DiskEncryptionReadUtc);

        host.RecordDiskEncryption(null, T0.AddDays(3));
        host.RecordDiskEncryption("partly", T0.AddDays(3));
        Assert.Equal("off", host.DiskEncryption);
        Assert.Equal(T0.AddDays(2), host.DiskEncryptionReadUtc);
    }

    // ---- the feed's wire shape ----

    [Fact]
    public async Task TheClient_ReadsTheRegistersSnakeCase()
    {
        const string body = """
            {"status":"ok","generated_at":"2026-12-01T09:40:00+11:00","devices":[{"serial":"5CG4123ABC","asset_tag":"A-1",
             "snipe_url":"https://assets.example.com/hardware/1","register_url":"https://register.example.com/d/5CG4123ABC",
             "status":"In Use","status_since":"2026-10-14","holder":{"name":"Pat Example","email":"pat@example.com"},
             "site":"Site","office":"Office","office_leader":"Sam Example","device_type":"Admin Laptop","refresh_due":"2030-10-14",
             "warranty_end":"2029-10-14","checks":[{"key":"wrong_holder","label":"L","tag":"Wrong holder"}],
             "workflows":[{"kind":"claim","state":"Waiting","since":"2026-11-28","url":"https://register.example.com/d/5CG4123ABC"}]}]}
            """;

        var response = await Client(HttpStatusCode.OK, body).FetchAsync("https://register.example.com/v1/register", CancellationToken.None);

        var device = Assert.Single(response.Devices!)!;
        Assert.Equal(("ok", "A-1", "https://assets.example.com/hardware/1"), (response.Status, device.AssetTag, device.AssetUrl));
        Assert.Equal(("Pat Example", "Sam Example", "Admin Laptop"), (device.Holder!.Name, device.OfficeLeader, device.DeviceType));
        Assert.Equal("Wrong holder", device.Checks!.Single()!.Tag);
        Assert.Equal("2026-11-28", device.Workflows!.Single()!.Since);
    }

    [Fact]
    public async Task TheClient_TurnsA401IntoAnError_WithoutTheToken()
    {
        var error = await Assert.ThrowsAsync<ExternalServiceException>(() =>
            Client(HttpStatusCode.Unauthorized, "").FetchAsync("https://register.example.com/v1/register", CancellationToken.None));

        Assert.Contains("asset register refused", error.Message);
        Assert.DoesNotContain("test-id-token", error.Message);
    }

    private static AssetRegisterClient Client(HttpStatusCode status, string body) =>
        new(new HttpClient(new Respond(status, body)), new Tokens());

    private sealed class Tokens : IGoogleIdTokenProvider
    {
        public Task<string> GetAsync(string audience, CancellationToken cancellationToken) => Task.FromResult("test-id-token");
    }

    private sealed class Respond(HttpStatusCode status, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
    }
}
