using System.Text.Json;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Moq;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.Wifi;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;
using Kintsugi.Domain.Exceptions;
using Kintsugi.Infrastructure.Persistence;
using Kintsugi.Infrastructure.Persistence.Repositories;

namespace Kintsugi.Tests.Application.Wifi;

/// <summary>The Wi-Fi handlers against an InMemory database and the real repositories. Every name and key is made up.</summary>
public class WifiHandlerTests
{
    private const string Key = "correct horse battery";

    private readonly ApplicationDbContext _db = new(new DbContextOptionsBuilder<ApplicationDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private readonly Mock<IArtifactSigningService> _signing = new();
    private readonly Mock<ISender> _sender = new();

    public WifiHandlerTests()
    {
        _signing.Setup(s => s.Sign(It.IsAny<string>())).Returns((string text) => "sig:" + text.GetHashCode());
        _sender.Setup(s => s.Send(It.IsAny<GetWifiNetworkQuery>(), It.IsAny<CancellationToken>()))
            .Returns((GetWifiNetworkQuery q, CancellationToken ct) => new GetWifiNetworkQueryHandler(Networks, Hosts).Handle(q, ct));
    }

    private WifiNetworkRepository Networks => new(_db);
    private HostRepository Hosts => new(_db);

    private Host AddHost(string name, string os = "Windows 11 Pro")
    {
        var host = new Host(name, "SERIAL-" + name, os, "192.0.2.50");
        _db.Hosts.Add(host);
        _db.SaveChanges();
        return host;
    }

    private Task<WifiNetworkDto> Save(
        string ssid = "Example Corp Wi-Fi", string? pass = Key, Guid? id = null, bool everyone = false, IReadOnlyList<string>? hosts = null,
        bool windows = true, bool macOs = true, bool linux = true, bool hidden = true, WifiSecurity security = WifiSecurity.Wpa2Personal) =>
        new SaveWifiNetworkCommandHandler(Networks, Hosts, _signing.Object, _db, _sender.Object).Handle(
            new SaveWifiNetworkCommand(id, ssid, security, pass, hidden, windows, macOs, linux, everyone, hosts ?? [], [], "admin@example.com"), default);

    private Task<AgentWifiNetworksDto> Fetch(Host host) =>
        new GetAgentWifiNetworksQueryHandler(Networks, Hosts).Handle(new GetAgentWifiNetworksQuery(host.SerialNumber), default);

    private Task Report(Host host, params WifiResultInput[] results) =>
        new ReportWifiResultsCommandHandler(Networks, Hosts, _db).Handle(new ReportWifiResultsCommand(host.SerialNumber, results), default);

    private Task<IReadOnlyList<WifiNetworkDto>> List() => new GetWifiNetworksQueryHandler(Networks, Hosts).Handle(new GetWifiNetworksQuery(), default);

    // ---- save

    [Fact]
    public async Task Saving_SetsTheSignatureOverTheCanonicalText()
    {
        await Save();
        var n = _db.WifiNetworks.Single();
        Assert.Equal("sig:" + n.CanonicalText().GetHashCode(), n.Signature);
        Assert.Equal("admin@example.com", n.CreatedBy);
    }

    [Fact]
    public async Task Create_RequiresAPassphrase_UpdateKeepsItWhenBlank_AndResigns()
    {
        await Assert.ThrowsAsync<DomainException>(() => Save(pass: null));
        await Assert.ThrowsAsync<DomainException>(() => Save(pass: ""));

        var saved = await Save();
        var before = _db.WifiNetworks.Single().Signature;
        Assert.NotNull(before);
        await Save(id: saved.Id, pass: "", hidden: false);

        var n = _db.WifiNetworks.Single();
        Assert.Equal(Key, n.Passphrase);
        Assert.Equal(2, n.Revision); // hidden changed, so the revision moved but the key was kept
    }

    [Fact]
    public async Task Update_ChangingAPassword_RaisesTheRevision_AndTheSignatureFollows()
    {
        var saved = await Save();
        var first = _db.WifiNetworks.Single().Signature;
        var updated = await Save(id: saved.Id, pass: "a different passphrase");

        Assert.Equal(2, updated.Revision);
        Assert.NotEqual(first, _db.WifiNetworks.Single().Signature);
    }

    [Fact]
    public async Task ADuplicateSsidInOtherCase_IsAConflict()
    {
        await Save();
        await Assert.ThrowsAsync<ConflictException>(() => Save(ssid: "EXAMPLE CORP WI-FI"));
        Assert.Single(_db.WifiNetworks);
    }

    [Fact]
    public async Task ARaceOnTheUniqueIndex_IsAConflictToo_NotA500()
    {
        // Both saves passed the lookup; the lower(ssid) index refused the second. The handler turns that into the same 409.
        var unitOfWork = new Mock<IUnitOfWork>();
        var clash = new InvalidOperationException("duplicate key");
        unitOfWork.Setup(u => u.SaveChangesAsync(It.IsAny<CancellationToken>())).ThrowsAsync(clash);
        unitOfWork.Setup(u => u.IsUniqueViolation(clash)).Returns(true);

        var handler = new SaveWifiNetworkCommandHandler(Networks, Hosts, _signing.Object, unitOfWork.Object, _sender.Object);
        await Assert.ThrowsAsync<ConflictException>(() => handler.Handle(
            new SaveWifiNetworkCommand(null, "Example Corp Wi-Fi", WifiSecurity.Wpa2Personal, Key, false, true, true, true, false, [], [], "a"), default));
        unitOfWork.Verify(u => u.DiscardChanges(), Times.Once);
    }

    [Fact]
    public async Task AReportOfAFutureRevision_IsNeitherCurrentNorOlder()
    {
        var pc = AddHost("PC-1");
        var saved = await Save(everyone: true);
        await Report(pc, new WifiResultInput(saved.Id, "Installed", 9, true, null));

        var row = Assert.Single(await List());
        Assert.Equal(0, row.Current);
        Assert.Equal(0, row.Older);
        Assert.Equal(1, row.Served);
    }

    [Fact]
    public async Task ResavingTheSameNetworkUnderItsOwnNameInOtherCase_IsNotAConflict()
    {
        var saved = await Save();
        await Save(id: saved.Id, ssid: "example corp wi-fi");
        Assert.Equal("example corp wi-fi", _db.WifiNetworks.Single().Ssid);
    }

    [Fact]
    public async Task ThePilotListResolvesByName_AllOrNothing_AndRefusesServers()
    {
        var pc = AddHost("PC-1");
        AddHost("SRV-1", "Windows Server 2022");
        await Assert.ThrowsAsync<DomainException>(() => Save(hosts: ["PC-1", "NO-SUCH"]));
        await Assert.ThrowsAsync<DomainException>(() => Save(hosts: ["SRV-1"]));
        Assert.Empty(_db.WifiNetworks);

        var saved = await Save(hosts: ["PC-1"]);
        Assert.Equal([pc.Id], saved.PilotHosts.Select(h => h.Id));
    }

    [Fact]
    public async Task Delete_RemovesTheNetworkAndItsRows_AndAnUnknownIdIsNotFound()
    {
        var pc = AddHost("PC-1");
        var saved = await Save(everyone: true);
        await Report(pc, new WifiResultInput(saved.Id, "Installed", 1, true, null));
        Assert.Single(_db.HostWifiStates);

        await new DeleteWifiNetworkCommandHandler(Networks, _db).Handle(new DeleteWifiNetworkCommand(saved.Id), default);

        Assert.Empty(_db.WifiNetworks);
        Assert.Empty(_db.HostWifiStates);
        await Assert.ThrowsAsync<NotFoundException>(() =>
            new DeleteWifiNetworkCommandHandler(Networks, _db).Handle(new DeleteWifiNetworkCommand(saved.Id), default));
    }

    [Fact]
    public void TheSaveValidator_TurnsBadInputIntoA400NotA500()
    {
        var validator = new SaveWifiNetworkCommandValidator();
        SaveWifiNetworkCommand Cmd(string ssid = "Example", string? pass = Key, bool win = true) =>
            new(null, ssid, WifiSecurity.Wpa2Personal, pass, false, win, false, false, false, [], [], "a");

        Assert.True(validator.Validate(Cmd()).IsValid);
        Assert.False(validator.Validate(Cmd(ssid: "-x")).IsValid);
        Assert.False(validator.Validate(Cmd(pass: "short")).IsValid);
        Assert.False(validator.Validate(Cmd(pass: "pässword123")).IsValid);
        Assert.False(validator.Validate(Cmd(win: false)).IsValid);
    }

    // ---- ServedTo

    private static WifiNetwork Net(
        string ssid = "Example", bool windows = true, bool macOs = true, bool linux = true, bool everyone = true, Guid[]? pilot = null,
        bool signed = true)
    {
        var n = WifiNetwork.Create(ssid, WifiSecurity.Wpa2Personal, Key, false, windows, macOs, linux, everyone, pilot ?? [], [], null);
        if (signed)
        {
            n.SetSignature("sig");
        }

        return n;
    }

    [Fact]
    public void ServedTo_Rules()
    {
        var win = new Host("W", "S-W", "Windows 11 Pro", null);
        var mac = new Host("M", "S-M", "macOS 15", null);
        var lin = new Host("L", "S-L", "Ubuntu 24.04 Linux", null);
        var srv = new Host("SRV", "S-S", "Windows Server 2022", null);

        Assert.Single(WifiAssignment.ServedTo(win, [Net()]));
        Assert.Single(WifiAssignment.ServedTo(mac, [Net()]));
        Assert.Single(WifiAssignment.ServedTo(lin, [Net()]));
        Assert.Empty(WifiAssignment.ServedTo(srv, [Net()]));
        Assert.Empty(WifiAssignment.ServedTo(win, [Net(windows: false)]));
        Assert.Single(WifiAssignment.ServedTo(mac, [Net(windows: false)]));
        Assert.Empty(WifiAssignment.ServedTo(win, [Net(signed: false)]));
        Assert.Empty(WifiAssignment.ServedTo(win, [Net(everyone: false)]));
        Assert.Single(WifiAssignment.ServedTo(win, [Net(everyone: false, pilot: [win.Id])]));
        Assert.Empty(WifiAssignment.ServedTo(mac, [Net(everyone: false, pilot: [win.Id])]));
        Assert.Equal(["a", "B", "c"], WifiAssignment.ServedTo(win, [Net("c"), Net("B"), Net("a")]).Select(n => n.Ssid));
    }

    [Fact]
    public void ServedTo_ARemovedHostGetsNothing()
    {
        var win = new Host("W", "S-W", "Windows 11 Pro", null);
        win.RequestRemoval();
        Assert.Empty(WifiAssignment.ServedTo(win, [Net()]));
    }

    // ---- agent fetch and report

    [Fact]
    public async Task TheAgentFetch_CarriesThePassphrase_AndAnUnknownHostGetsNone()
    {
        var pc = AddHost("PC-1");
        await Save(everyone: true);

        var served = Assert.Single((await Fetch(pc)).Networks);
        Assert.Equal(Key, served.Passphrase);
        Assert.Equal(_db.WifiNetworks.Single().Signature, served.Signature);
        Assert.Empty((await new GetAgentWifiNetworksQueryHandler(Networks, Hosts)
            .Handle(new GetAgentWifiNetworksQuery("NO-SUCH-SERIAL"), default)).Networks);
        Assert.DoesNotContain(Key, served.ToString());
    }

    [Fact]
    public async Task TheReport_IsTrustedOnlyForServedNetworks_AndUnservedRowsAreDeleted()
    {
        var pc = AddHost("PC-1");
        var served = await Save(ssid: "Served", everyone: true);
        var other = await Save(ssid: "Other", everyone: false);

        await Report(pc,
            new WifiResultInput(served.Id, "Installed", 1, true, "ok"),
            new WifiResultInput(other.Id, "Installed", 1, true, "sneaky"),
            new WifiResultInput(Guid.NewGuid(), "Installed", 1, true, "nothing"));

        var row = Assert.Single(_db.HostWifiStates);
        Assert.Equal(served.Id, row.WifiNetworkId);

        // The network stops being served: the next report clears the row.
        await Save(id: served.Id, ssid: "Served", everyone: false);
        await Report(pc);
        Assert.Empty(_db.HostWifiStates);
    }

    [Fact]
    public async Task TheReport_JoinedTrueFalseAndNull()
    {
        var pc = AddHost("PC-1");
        var n = await Save(everyone: true);

        await Report(pc, new WifiResultInput(n.Id, "Installed", 1, true, null));
        var stamp = _db.HostWifiStates.Single().LastJoinedUtc;
        Assert.NotNull(stamp);

        await Report(pc, new WifiResultInput(n.Id, "Installed", 1, false, null));
        Assert.Equal(stamp, _db.HostWifiStates.Single().LastJoinedUtc);
        await Report(pc, new WifiResultInput(n.Id, "Installed", 1, null, null));
        Assert.Equal(stamp, _db.HostWifiStates.Single().LastJoinedUtc);
        Assert.Equal(1, _db.HostWifiStates.Single().LastJoinedRevision);
    }

    [Fact]
    public async Task TheReport_CutsDetailTo1000_AndAnUnknownHostIsANoOp()
    {
        var pc = AddHost("PC-1");
        var n = await Save(everyone: true);
        await Report(pc, new WifiResultInput(n.Id, "Failed", 1, null, new string('d', 7000)));
        Assert.Equal(1000, _db.HostWifiStates.Single().Detail!.Length);

        await new ReportWifiResultsCommandHandler(Networks, Hosts, _db).Handle(
            new ReportWifiResultsCommand("NO-SUCH", [new WifiResultInput(n.Id, "Installed", 1, true, null)]), default);
        Assert.Single(_db.HostWifiStates);
    }

    [Fact]
    public void TheReportValidator()
    {
        var validator = new ReportWifiResultsCommandValidator();
        ReportWifiResultsCommand Cmd(params WifiResultInput[] r) => new("S", r);
        var ok = new WifiResultInput(Guid.NewGuid(), "NotApplicable", 1, null, "x");

        Assert.True(validator.Validate(Cmd(ok)).IsValid);
        Assert.False(validator.Validate(Cmd(ok with { State = "Bogus" })).IsValid);
        Assert.False(validator.Validate(Cmd(ok with { State = "installed" })).IsValid);
        Assert.False(validator.Validate(Cmd(ok with { Revision = 0 })).IsValid);
        Assert.False(validator.Validate(Cmd(ok with { Detail = new string('d', 8001) })).IsValid);
        Assert.True(validator.Validate(Cmd(ok with { Detail = new string('d', 8000) })).IsValid);
        Assert.True(validator.Validate(Cmd(Enumerable.Repeat(ok, 50).ToArray())).IsValid);
        Assert.False(validator.Validate(Cmd(Enumerable.Repeat(ok, 51).ToArray())).IsValid);
    }

    // ---- counts and DTOs

    [Fact]
    public async Task TheCounts()
    {
        var current = AddHost("PC-1");
        var older = AddHost("PC-2");
        var failed = AddHost("PC-3");
        var na = AddHost("PC-4");
        AddHost("PC-5"); // waiting
        AddHost("SRV", "Windows Server 2022"); // not served
        var saved = await Save(everyone: true);
        // Move to revision 2 so "older" exists.
        await Report(older, new WifiResultInput(saved.Id, "Installed", 1, true, null));
        saved = await Save(id: saved.Id, pass: "a different passphrase", everyone: true);

        await Report(current, new WifiResultInput(saved.Id, "Installed", 2, true, null));
        await Report(older, new WifiResultInput(saved.Id, "Installed", 1, false, null));
        await Report(failed, new WifiResultInput(saved.Id, "Failed", 2, null, "bad"));
        await Report(na, new WifiResultInput(saved.Id, "NotApplicable", 2, null, null));

        var row = Assert.Single(await List());
        Assert.Equal(5, row.Served);
        Assert.Equal(1, row.Current);
        Assert.Equal(1, row.Older);
        Assert.Equal(1, row.Failed);
        Assert.Equal(1, row.NotApplicable);
        Assert.Equal(1, row.Waiting);
        Assert.Equal(1, row.JoinedCurrent);
        Assert.Equal(2, row.InstalledAnyRevision);
        Assert.Equal(2, row.Revision);

        var hosts = await new GetWifiNetworkHostsQueryHandler(Networks, Hosts).Handle(new GetWifiNetworkHostsQuery(saved.Id), default);
        Assert.Equal(5, hosts.Count);
        Assert.Contains(hosts, h => h.Hostname == "PC-5" && h.State == "Waiting");

        var forHost = await new GetHostWifiQueryHandler(Networks, Hosts).Handle(new GetHostWifiQuery(failed.Id), default);
        Assert.Equal("Failed", Assert.Single(forHost).State);
    }

    [Fact]
    public async Task NoAdminDto_HasAPassphrase()
    {
        var pc = AddHost("PC-1");
        var saved = await Save(everyone: true, hosts: ["PC-1"]);
        await Report(pc, new WifiResultInput(saved.Id, "Installed", 1, true, "ok"));

        object[] dtos =
        [
            await List(),
            saved,
            await new GetWifiNetworkHostsQueryHandler(Networks, Hosts).Handle(new GetWifiNetworkHostsQuery(saved.Id), default),
            await new GetHostWifiQueryHandler(Networks, Hosts).Handle(new GetHostWifiQuery(pc.Id), default)
        ];
        foreach (var dto in dtos)
        {
            var json = JsonSerializer.Serialize(dto, JsonSerializerOptions.Web);
            Assert.DoesNotContain("passphrase", json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(Key, json);
        }
    }
}
