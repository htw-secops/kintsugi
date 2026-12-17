using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Moq;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.Hosts.Commands.RequestHostRemoval;
using Kintsugi.Application.HostActivity;
using Kintsugi.Application.Laps;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;
using Kintsugi.Domain.Exceptions;
using Kintsugi.Infrastructure.Persistence;
using Kintsugi.Infrastructure.Persistence.Repositories;

namespace Kintsugi.Tests.Application.Laps;

/// <summary>
/// Local administrator rotation and escrow, server half (IP-1272), against an InMemory database and the real repositories.
/// KMS is a fake that holds a throwaway RSA key made per test: no test calls a real KMS, and every password here is made up.
/// </summary>
public class LapsTests
{
    // The vectors slices 2 and 3 copy into the agents, character for character. See CanonicalText_* below.
    public const string VectorKeyVersion = "projects/p/locations/l/keyRings/r/cryptoKeys/k/cryptoKeyVersions/1";
    public const string VectorPem = "-----BEGIN PUBLIC KEY-----\nQUJD\n-----END PUBLIC KEY-----";

    private const string KeyVersion = VectorKeyVersion;

    private readonly ApplicationDbContext _db = new(new DbContextOptionsBuilder<ApplicationDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private readonly FakeKeyService _keys = new();
    private readonly Mock<IChatWebhookClient> _chat = new();
    private readonly Mock<IDeviceInvestigationRepository> _chatSettings = new();
    private readonly Mock<IArtifactSigningService> _signing = new();
    private readonly Host _host = new("pc-1", "SERIAL-1", "Windows 11 Pro");
    private readonly List<string> _posts = [];
    private readonly Mock<ILogger<UpdateLapsSettingsCommandHandler>> _logger = new();

    public LapsTests()
    {
        _db.Hosts.Add(_host);
        _db.SaveChanges();
        // The signature is a stand-in that depends on the text, so a changed policy changes it.
        _signing.Setup(s => s.Sign(It.IsAny<string>())).Returns((string t) => "sig-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(t)))[..16]);
        _signing.Setup(s => s.Verify(It.IsAny<string>(), It.IsAny<string>()))
            .Returns((string t, string sig) => sig == "sig-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(t)))[..16]);
        _chat.Setup(c => c.PostAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback((string _, string text, CancellationToken _) => _posts.Add(text)).Returns(Task.CompletedTask);
        _chatSettings.Setup(s => s.GetSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(DeviceInvestigationSettings.Create(true, "https://chat.example.com/hook", null));
    }

    private LapsRepository Laps => new(_db);

    private HostEventRecorder Events => new(new HostEventRepository(_db));

    private Task<LapsSettingsDto> Save(
        LapsMode mode = LapsMode.All, string account = "ith-admin", string key = KeyVersion, bool allowRetire = false,
        IReadOnlyList<string>? retire = null, IReadOnlyList<Guid>? pilot = null) =>
        new UpdateLapsSettingsCommandHandler(Laps, _keys, _signing.Object, _db, _logger.Object).Handle(
            new UpdateLapsSettingsCommand(mode, pilot ?? [], account, retire ?? [], allowRetire, 30, 24, key, "admin@example.com"), CancellationToken.None);

    private Task<LocalAdminAnswer> Report(Guid? lastSet = null, string state = "ok", params string[] retired) =>
        new ReportLocalAdminCommandHandler(new HostRepository(_db), Laps, Events, _db).Handle(
            new ReportLocalAdminCommand("SERIAL-1", true, state, "ith-admin", null, "logon", "local-ok", ["ith-admin"], [], retired, lastSet, null),
            CancellationToken.None);

    private Task<LocalAdminEscrowAnswer> Escrow(Guid generation, string account = "ith-admin", string key = KeyVersion, string? ciphertext = null) =>
        new EscrowLocalAdminPasswordCommandHandler(new HostRepository(_db), Laps, _db).Handle(
            new EscrowLocalAdminPasswordCommand("SERIAL-1", generation, account, key, ciphertext ?? _keys.Encrypt("Zx7-fake-password")), CancellationToken.None);

    /// <summary>Reveals by escrow row, as the route does. <paramref name="generation"/> picks the row: current, previous or pending:&lt;id&gt;.</summary>
    private async Task<RevealedLocalAdminPasswordDto> Reveal(string generation = "current", string reason = "Locked out of the laptop", string actor = "admin@example.com")
    {
        var rows = await _db.LocalAdminPasswords.AsNoTracking().ToListAsync();
        var row = generation switch
        {
            "current" => rows.FirstOrDefault(r => r.Status == LocalAdminPasswordStatus.Current),
            "previous" => rows.FirstOrDefault(r => r.Status == LocalAdminPasswordStatus.Previous),
            _ => rows.FirstOrDefault(r => r.GenerationId == Guid.Parse(generation["pending:".Length..])),
        };
        return await RevealRow(row?.Id ?? Guid.NewGuid(), reason, actor);
    }

    private Task<RevealedLocalAdminPasswordDto> RevealRow(Guid passwordId, string reason = "Locked out of the laptop", string actor = "admin@example.com") =>
        new RevealLocalAdminPasswordCommandHandler(Laps, new HostRepository(_db), _keys, Events, _chatSettings.Object, _chat.Object, _db)
            .Handle(new RevealLocalAdminPasswordCommand(passwordId, reason, actor), CancellationToken.None);

    private async Task<Guid> Rotate(string password = "Zx7-fake-password")
    {
        var generation = Guid.NewGuid();
        await Escrow(generation, ciphertext: _keys.Encrypt(password));
        await Report(generation);
        return generation;
    }

    // ---- The canonical text: pinned for the agents ----

    [Fact]
    public void CanonicalText_EmptyRetireList()
    {
        Assert.Equal(
            "kintsugi-laps-v1\nith-admin\n0\n\nprojects/p/locations/l/keyRings/r/cryptoKeys/k/cryptoKeyVersions/1\n"
            + "-----BEGIN PUBLIC KEY-----\nQUJD\n-----END PUBLIC KEY-----",
            LapsSettings.CanonicalTextFor("ith-admin", false, [], VectorKeyVersion, VectorPem + "\n"));
    }

    [Fact]
    public void CanonicalText_SeveralNamesInMixedCase_LowerCasedAndSorted_CrlfBecomesLf()
    {
        Assert.Equal(
            "kintsugi-laps-v1\nith-admin\n1\nitadmin,ithadmin,old_shared\nprojects/p/locations/l/keyRings/r/cryptoKeys/k/cryptoKeyVersions/1\n"
            + "-----BEGIN PUBLIC KEY-----\nQUJD\n-----END PUBLIC KEY-----",
            LapsSettings.CanonicalTextFor(
                "ith-admin", true, ["ITHAdmin", "Old_Shared", "itadmin"], VectorKeyVersion,
                "-----BEGIN PUBLIC KEY-----\r\nQUJD\r\n-----END PUBLIC KEY-----\r\n"));
    }

    // ---- Settings ----

    [Fact]
    public async Task ModeOffWithNoKey_SavesWithoutAskingKms()
    {
        var saved = await Save(LapsMode.Off, account: "", key: "");

        Assert.Equal(LapsMode.Off, saved.Mode);
        Assert.False(saved.PolicySigned);
        Assert.Equal(0, _keys.PublicKeyCalls);
    }

    [Fact]
    public async Task ModeCannotLeaveOff_AndTheDomainNamesWhatIsMissing()
    {
        var ex = Assert.Throws<DomainException>(() => LapsSettings.Create().Apply(
            LapsMode.All, [], "", [], false, 30, 24, "", "", "", "", "a", DateTimeOffset.UtcNow));
        Assert.Contains("the account name", ex.Message);
        Assert.Contains("the KMS key version", ex.Message);
        Assert.Contains("the key's public key", ex.Message);
        Assert.Contains("the policy signature", ex.Message);

        // And the form's own validator names the two it can see.
        var validator = new UpdateLapsSettingsCommandValidator();
        var result = validator.Validate(new UpdateLapsSettingsCommand(LapsMode.Pilot, [], "", [], false, 30, 24, "", "a"));
        Assert.Contains(result.Errors, e => e.ErrorMessage.Contains("account name"));
        Assert.Contains(result.Errors, e => e.ErrorMessage.Contains("KMS key version"));
    }

    [Fact]
    public async Task SavingAKeyFetchesItsPublicKey_AndSignsTheCanonicalText()
    {
        var saved = await Save(retire: ["ITHAdmin", "itadmin"], allowRetire: true);

        Assert.True(saved.PolicySigned);
        Assert.StartsWith("sha256:", saved.KeyFingerprint);
        var row = await _db.LapsSettings.SingleAsync();
        var firstSignature = row.PolicySignature;
        Assert.Equal(["ithadmin", "itadmin"], row.RetireAccounts);
        var expected = LapsSettings.CanonicalTextFor("ith-admin", true, new[] { "ithadmin", "itadmin" }, KeyVersion, _keys.Pem);
        _signing.Verify(s => s.Sign(expected), Times.Once);

        // Saving again with the same key does not ask KMS again, and re-signs.
        await Save(retire: ["itadmin"], allowRetire: false);
        Assert.Equal(1, _keys.PublicKeyCalls);
        Assert.NotEqual(firstSignature, (await _db.LapsSettings.SingleAsync()).PolicySignature);
    }

    [Fact]
    public async Task AKeyOfTheWrongAlgorithm_IsRefused()
    {
        _keys.Algorithm = "RSA_DECRYPT_OAEP_2048_SHA1";

        var ex = await Assert.ThrowsAsync<DomainException>(() => Save());
        Assert.Contains("RSA_DECRYPT_OAEP_3072_SHA256", ex.Message);
        Assert.Empty(await _db.LapsSettings.ToListAsync());
    }

    [Fact]
    public async Task NoKms_FailsClearlyWhenAKeyIsSaved()
    {
        _keys.Unavailable = true;

        var ex = await Assert.ThrowsAsync<ExternalServiceException>(() => Save());
        Assert.Contains("No Cloud KMS credentials", ex.Message);
    }

    [Theory]
    [InlineData("Administrator")]
    [InlineData("root")]
    [InlineData("guest")]
    [InlineData("DefaultAccount")]
    [InlineData("WDAGUtilityAccount")]
    [InlineData("a-name-that-is-over-twenty-chars")]
    [InlineData("1abc")]
    [InlineData("has space")]
    public void ForbiddenOrMalformedAccountNames_AreRefused(string name) =>
        Assert.False(LapsSettings.IsValidAccountName(name.ToLowerInvariant()));

    [Fact]
    public async Task TheRetireListMustNotNameTheManagedAccount_OrBeLong()
    {
        await Assert.ThrowsAsync<DomainException>(() => Save(retire: ["ith-admin"]));
        await Assert.ThrowsAsync<DomainException>(() => Save(retire: Enumerable.Range(0, 11).Select(i => $"old{i}").ToList()));
    }

    // ---- The report ----

    [Fact]
    public async Task APilotHostNotOnTheList_IsNotEnabled_AndGetsNoPolicy()
    {
        await Save(LapsMode.Pilot, pilot: [Guid.NewGuid()]);
        var answer = await Report();
        Assert.False(answer.Enabled);
        Assert.Null(answer.Policy);

        await Save(LapsMode.Pilot, pilot: [_host.Id]);
        answer = await Report();
        Assert.True(answer.Enabled);
        Assert.NotNull(answer.Policy);
        Assert.Equal(KeyVersion, answer.Policy!.KmsKeyVersion);
        Assert.Equal((await _db.LapsSettings.SingleAsync()).PolicySignature, answer.Policy.Signature);
    }

    [Fact]
    public async Task APendingEscrow_IsPromotedOnlyByAMatchingGeneration()
    {
        await Save();
        var generation = Guid.NewGuid();
        await Escrow(generation);

        await Report(Guid.NewGuid());
        Assert.Equal(LocalAdminPasswordStatus.Pending, (await _db.LocalAdminPasswords.SingleAsync()).Status);
        Assert.Null((await Report()).ConfirmedGenerationId);

        var answer = await Report(generation);
        Assert.Equal(generation, answer.ConfirmedGenerationId);
        Assert.Equal(LocalAdminPasswordStatus.Current, (await _db.LocalAdminPasswords.SingleAsync()).Status);
        Assert.Contains(await _db.HostEvents.ToListAsync(), e => e.Kind == HostEventKind.LocalAdminPasswordRotated);
    }

    [Fact]
    public async Task ConfirmingAGeneration_MakesTheOldCurrentPrevious_AndDeletesOlderRows()
    {
        await Save();
        var first = await Rotate("first");
        var second = await Rotate("second");
        var third = await Rotate("third");

        var rows = await _db.LocalAdminPasswords.ToListAsync();
        Assert.Equal(2, rows.Count);
        Assert.Equal(LocalAdminPasswordStatus.Current, rows.Single(r => r.GenerationId == third).Status);
        Assert.Equal(LocalAdminPasswordStatus.Previous, rows.Single(r => r.GenerationId == second).Status);
        Assert.DoesNotContain(rows, r => r.GenerationId == first);
    }

    [Fact]
    public async Task ANewEscrow_NeverDeletesAPending()
    {
        await Save();
        var crashed = Guid.NewGuid();
        await Escrow(crashed);
        await Escrow(Guid.NewGuid());

        Assert.Equal(2, await _db.LocalAdminPasswords.CountAsync(p => p.Status == LocalAdminPasswordStatus.Pending));
        Assert.Contains(await _db.LocalAdminPasswords.ToListAsync(), p => p.GenerationId == crashed);
    }

    [Fact]
    public async Task AnEscrowRetry_IsAnsweredTheSame_AndStoredOnce()
    {
        await Save();
        var generation = Guid.NewGuid();
        await Escrow(generation);
        var again = await Escrow(generation);

        Assert.Equal(generation, again.GenerationId);
        Assert.Equal(1, await _db.LocalAdminPasswords.CountAsync());
    }

    // ---- Escrow refusals ----

    [Fact]
    public async Task EscrowIsRefused_WhenTheHostIsNotEnabled()
    {
        await Assert.ThrowsAsync<ConflictException>(() => Escrow(Guid.NewGuid()));

        await Save(LapsMode.Pilot, pilot: [Guid.NewGuid()]);
        await Assert.ThrowsAsync<ConflictException>(() => Escrow(Guid.NewGuid()));
        Assert.Empty(await _db.LocalAdminPasswords.ToListAsync());
    }

    [Fact]
    public async Task EscrowIsRefused_ForAWrongKeyVersionOrAccount()
    {
        await Save();

        await Assert.ThrowsAsync<ConflictException>(() => Escrow(Guid.NewGuid(), key: KeyVersion.Replace("/1", "/2")));
        await Assert.ThrowsAsync<ConflictException>(() => Escrow(Guid.NewGuid(), account: "someone"));
        Assert.Empty(await _db.LocalAdminPasswords.ToListAsync());
    }

    [Fact]
    public async Task EscrowIsRefused_ForAHostThatReportedItselfNotEligible()
    {
        await Save();
        await new ReportLocalAdminCommandHandler(new HostRepository(_db), Laps, Events, _db).Handle(
            new ReportLocalAdminCommand("SERIAL-1", false, "not-eligible", "", null, "", "", [], [], [], null, null), CancellationToken.None);

        await Assert.ThrowsAsync<ConflictException>(() => Escrow(Guid.NewGuid()));
    }

    [Fact]
    public async Task MoreThanThreePendingEscrows_AreRefused()
    {
        await Save();
        for (var i = 0; i < LocalAdminPassword.MaxPendingPerHost; i++)
        {
            await Escrow(Guid.NewGuid());
        }

        await Assert.ThrowsAsync<ConflictException>(() => Escrow(Guid.NewGuid()));
        Assert.Equal(3, await _db.LocalAdminPasswords.CountAsync());
    }

    [Fact]
    public void TheValidatorRefusesAnythingButBase64_AndNeverRepeatsIt()
    {
        var result = new EscrowLocalAdminPasswordCommandValidator().Validate(
            new EscrowLocalAdminPasswordCommand("SERIAL-1", Guid.NewGuid(), "ith-admin", KeyVersion, "not base64!!"));
        Assert.False(result.IsValid);
        Assert.DoesNotContain(result.Errors, e => e.ErrorMessage.Contains("not base64!!"));
    }

    // ---- Reveal ----

    [Fact]
    public async Task ARevealReturnsThePassword_RecordsTheNameFromTheCommand_SchedulesARotation_AndAnnouncesWithoutIt()
    {
        await Save();
        await Rotate("Zx7-fake-password");
        var before = DateTimeOffset.UtcNow;

        var revealed = await Reveal(reason: "Locked out of the laptop");

        Assert.Equal("Zx7-fake-password", revealed.Password);
        Assert.Equal("ith-admin", revealed.Account);
        Assert.True(revealed.Announced);
        Assert.InRange(revealed.RotatesBy!.Value, before.AddHours(24).AddSeconds(-5), DateTimeOffset.UtcNow.AddHours(24).AddSeconds(5));
        Assert.Equal(revealed.RotatesBy, (await _db.HostLocalAdmins.SingleAsync()).RotateDueUtc);

        var evt = await _db.HostEvents.SingleAsync(e => e.Kind == HostEventKind.LocalAdminPasswordRevealed);
        Assert.Equal("admin@example.com", evt.Actor);
        Assert.Contains("Locked out of the laptop", evt.Detail);
        Assert.Contains((await _db.LocalAdminPasswords.SingleAsync(p => p.Status == LocalAdminPasswordStatus.Current)).GenerationId.ToString(), evt.Detail);
        Assert.DoesNotContain("Zx7-fake-password", evt.Detail);

        var post = Assert.Single(_posts);
        Assert.Equal("admin@example.com revealed the local admin password for pc-1: Locked out of the laptop", post);
        Assert.DoesNotContain("Zx7-fake-password", post);
        Assert.DoesNotContain("Zx7-fake-password", revealed.ToString());
    }

    [Fact]
    public async Task ARevealKeepsAnEarlierDueTime_AndRotateNowWins()
    {
        await Save();
        await Rotate();
        await Reveal();
        var due = (await _db.HostLocalAdmins.SingleAsync()).RotateDueUtc!.Value;

        await Reveal();
        Assert.Equal(due, (await _db.HostLocalAdmins.SingleAsync()).RotateDueUtc);

        await new RequestLocalAdminRotationCommandHandler(Laps, new HostRepository(_db), Events, _db)
            .Handle(new RequestLocalAdminRotationCommand(_host.Id, "admin@example.com"), CancellationToken.None);
        var row = await _db.HostLocalAdmins.SingleAsync();
        Assert.True(row.RotateDueUtc < due);
        Assert.True((await Report()).RotateNow);
        Assert.Contains(await _db.HostEvents.ToListAsync(), e => e.Kind == HostEventKind.LocalAdminRotateRequested && e.Actor == "admin@example.com");
    }

    [Fact]
    public async Task AConfirmedGeneration_ClearsADueTimeThatHasPassed()
    {
        await Save();
        await Rotate();
        await new RequestLocalAdminRotationCommandHandler(Laps, new HostRepository(_db), Events, _db)
            .Handle(new RequestLocalAdminRotationCommand(_host.Id, "admin@example.com"), CancellationToken.None);
        Assert.True((await Report()).RotateNow);

        await Rotate();

        Assert.Null((await _db.HostLocalAdmins.SingleAsync()).RotateDueUtc);
        Assert.False((await Report()).RotateNow);
    }

    [Fact]
    public async Task APreviousAndAPendingGenerationCanBeRevealed_AndAMissingOneIs404()
    {
        await Save();
        await Rotate("old-password");
        await Rotate("new-password");
        var pending = Guid.NewGuid();
        await Escrow(pending, ciphertext: _keys.Encrypt("pending-password"));

        Assert.Equal("new-password", (await Reveal("current")).Password);
        Assert.Equal("old-password", (await Reveal("previous")).Password);
        Assert.Equal("pending-password", (await Reveal($"pending:{pending}")).Password);
        await Assert.ThrowsAsync<NotFoundException>(() => Reveal($"pending:{Guid.NewGuid()}"));
    }

    [Fact]
    public async Task ARevealWhoseDecryptFails_RecordsNothing()
    {
        await Save();
        await Rotate();
        _keys.Unavailable = true;

        await Assert.ThrowsAsync<ExternalServiceException>(() => Reveal());

        Assert.DoesNotContain(await _db.HostEvents.ToListAsync(), e => e.Kind == HostEventKind.LocalAdminPasswordRevealed);
        Assert.Empty(_posts);
        Assert.Null((await _db.HostLocalAdmins.SingleAsync()).RotateDueUtc);
    }

    [Fact]
    public async Task AFailingChatPost_DoesNotFailTheReveal()
    {
        await Save();
        await Rotate();
        _chat.Setup(c => c.PostAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ThrowsAsync(new HttpRequestException("down"));

        var revealed = await Reveal();

        Assert.False(revealed.Announced);
        Assert.Contains(await _db.HostEvents.ToListAsync(), e => e.Kind == HostEventKind.LocalAdminPasswordRevealed);
    }

    [Theory]
    [InlineData("")]
    [InlineData("abc")]
    public void TheValidatorRefusesAShortReason(string reason) =>
        Assert.False(new RevealLocalAdminPasswordCommandValidator()
            .Validate(new RevealLocalAdminPasswordCommand(Guid.NewGuid(), reason, "admin@example.com")).IsValid);

    [Fact]
    public async Task NoListShapeCarriesCiphertextOrAPassword()
    {
        await Save();
        await Rotate("Zx7-fake-password");
        var card = await new GetHostLocalAdminQueryHandler(Laps, new HostRepository(_db)).Handle(new GetHostLocalAdminQuery(_host.Id), CancellationToken.None);
        var fleet = await new GetLocalAdminFleetQueryHandler(Laps, new HostRepository(_db)).Handle(new GetLocalAdminFleetQuery(), CancellationToken.None);

        var json = System.Text.Json.JsonSerializer.Serialize(new object?[] { card, fleet });
        Assert.DoesNotContain("Zx7-fake-password", json);
        Assert.DoesNotContain((await _db.LocalAdminPasswords.FirstAsync()).Ciphertext, json);
        Assert.Single(card!.Generations);
    }

    // ---- Retention and reporting ----

    [Fact]
    public async Task Prune_NeverDeletesTheLocalAdminKinds()
    {
        var old = DateTimeOffset.UtcNow.AddYears(-3);
        foreach (var kind in Enum.GetValues<HostEventKind>())
        {
            _db.HostEvents.Add(HostEvent.Record(_host.Id, kind, "x", old));
        }

        await _db.SaveChangesAsync();

        // The filter DeleteOlderThanAsync deletes by (InMemory cannot run ExecuteDelete itself).
        var deletable = await HostEventRepository.Prunable(_db.HostEvents, DateTimeOffset.UtcNow.AddDays(-1)).Select(e => e.Kind).ToListAsync();
        Assert.Equal(Enum.GetValues<HostEventKind>().Except(HostEvent.NeverPruned).OrderBy(k => k), deletable.OrderBy(k => k));
        Assert.DoesNotContain(HostEventKind.LocalAdminPasswordRevealed, deletable);
        Assert.Equal(4, HostEvent.NeverPruned.Count);
    }

    [Fact]
    public async Task RetiredAccountsReportedByTheAgent_AreOnTheTimeline()
    {
        await Save();
        await Report(null, "ok", "itadmin", "ITADMIN", "ithadmin");

        var retired = (await _db.HostEvents.ToListAsync()).Where(e => e.Kind == HostEventKind.LocalAdminAccountRetired).Select(e => e.Subject).OrderBy(s => s).ToList();
        Assert.Equal(["itadmin", "ithadmin"], retired);
    }

    [Fact]
    public void TheNewEventKindsAreAppended_NeverInserted()
    {
        var names = Enum.GetNames<HostEventKind>();
        Assert.Equal("BitLockerKeyRotated", names[^5]);
        Assert.Equal(["LocalAdminRotateRequested", "LocalAdminPasswordRevealed", "LocalAdminPasswordRotated", "LocalAdminAccountRetired"], names[^4..]);
        Assert.Equal(["Off", "Pilot", "All"], Enum.GetNames<LapsMode>());
    }

    [Fact]
    public void OverdueIsThirtyThreeDaysWithoutARotation_OrSevenWithoutAReport()
    {
        var row = HostLocalAdmin.For(Guid.NewGuid());
        var now = DateTimeOffset.UtcNow;
        row.Report(true, "ok", "ith-admin", now.AddDays(-32), "logon", "local-ok", [], [], null, now);
        Assert.False(row.IsOverdue(30, now));
        Assert.True(row.IsOverdue(30, now.AddDays(2)));
        Assert.True(row.IsOverdue(365, now.AddDays(8)));
    }

    // ---- Fix run: reveal record, surviving passwords, relink, prune, tampered policy ----

    /// <summary>What the database does when a removed host's agent confirms: the row goes, the passwords stay unlinked.</summary>
    private async Task RemoveHostForGood()
    {
        await new RequestHostRemovalCommandHandler(new HostRepository(_db), Mock.Of<IBitLockerKeyRepository>(), Laps, _db)
            .Handle(new RequestHostRemovalCommand(_host.Id), CancellationToken.None);
        _ = await _db.LocalAdminPasswords.ToListAsync(); // tracked, so the in-memory provider applies SET NULL as Postgres does
        _db.Hosts.Remove(_host);
        await _db.SaveChangesAsync();
    }

    [Fact]
    public async Task EveryReveal_AppendsARecordWithNoLinks_ThatSurvivesTheHostAndThePassword()
    {
        await Save();
        var generation = await Rotate("Zx7-fake-password");

        await Reveal(reason: "Locked out of the laptop", actor: "admin@example.com");
        await RemoveHostForGood();

        var reveal = await _db.LocalAdminPasswordReveals.SingleAsync();
        Assert.Equal("admin@example.com", reveal.RevealedBy);
        Assert.Equal("Locked out of the laptop", reveal.Reason);
        Assert.Equal("SERIAL-1", reveal.SerialNumber);
        Assert.Equal("pc-1", reveal.Hostname);
        Assert.Equal("ith-admin", reveal.AccountName);
        Assert.Equal(generation, reveal.GenerationId);
        Assert.Equal(LocalAdminPasswordStatus.Current, reveal.Status);
        Assert.Equal(_host.Id, reveal.HostId);
        Assert.Empty(await _db.HostEvents.ToListAsync()); // the timeline went with the host; the record did not

        // Retention of the escrow row never touches it.
        await new LocalAdminPasswordPruner(Laps, _db).PruneAsync(DateTimeOffset.UtcNow.AddYears(5), CancellationToken.None);
        Assert.Empty(await _db.LocalAdminPasswords.ToListAsync());
        Assert.Equal(1, await _db.LocalAdminPasswordReveals.CountAsync());
    }

    [Fact]
    public void TheRevealTable_HasNoForeignKeys()
    {
        var reveals = _db.Model.FindEntityType(typeof(LocalAdminPasswordReveal))!;
        Assert.Empty(reveals.GetForeignKeys());
        Assert.False(typeof(LocalAdminPasswordReveal).GetProperties().Any(p => p.PropertyType == typeof(LocalAdminPassword) || p.PropertyType == typeof(Host)));
    }

    [Fact]
    public async Task ARevealOfARemovedHostsPassword_Works_AndSchedulesNothing()
    {
        await Save();
        await Rotate("Zx7-fake-password");
        await RemoveHostForGood();

        var row = await _db.LocalAdminPasswords.SingleAsync();
        Assert.Null(row.HostId);
        Assert.NotNull(row.HostRemovedUtc);
        Assert.Equal("SERIAL-1", row.SerialNumber);

        var revealed = await RevealRow(row.Id);

        Assert.Equal("Zx7-fake-password", revealed.Password);
        Assert.Null(revealed.RotatesBy);
        Assert.Single(await _db.LocalAdminPasswordReveals.ToListAsync());
        Assert.Contains("pc-1", Assert.Single(_posts));
    }

    [Fact]
    public async Task AReturningMachine_RelinksItsPasswordsBySerial_AndIsDueARotation()
    {
        await Save();
        await Rotate("Zx7-fake-password");
        await RemoveHostForGood();

        // The same machine enrols again: a new host row, the same serial.
        var again = new Host("pc-1b", "SERIAL-1", "Windows 11 Pro");
        _db.Hosts.Add(again);
        await _db.SaveChangesAsync();
        var answer = await new ReportLocalAdminCommandHandler(new HostRepository(_db), Laps, Events, _db).Handle(
            new ReportLocalAdminCommand("SERIAL-1", true, "ok", "ith-admin", null, "logon", "local-ok", [], [], [], null, null), CancellationToken.None);

        var row = await _db.LocalAdminPasswords.SingleAsync();
        Assert.Equal(again.Id, row.HostId);
        Assert.Equal("pc-1b", row.Hostname);
        Assert.Null(row.HostRemovedUtc);
        Assert.True(answer.RotateNow, "a returning laptop always gets a fresh password");
    }

    [Fact]
    public async Task AReturningMachinesEscrow_RelinksAndCreatesTheRowItIsOwed()
    {
        await Save();
        await Rotate();
        await RemoveHostForGood();
        var again = new Host("pc-1b", "SERIAL-1", "Windows 11 Pro");
        _db.Hosts.Add(again);
        await _db.SaveChangesAsync();

        await new EscrowLocalAdminPasswordCommandHandler(new HostRepository(_db), Laps, _db).Handle(
            new EscrowLocalAdminPasswordCommand("SERIAL-1", Guid.NewGuid(), "ith-admin", KeyVersion, _keys.Encrypt("another")), CancellationToken.None);

        Assert.All(await _db.LocalAdminPasswords.ToListAsync(), p => Assert.Equal(again.Id, p.HostId));
        Assert.True((await _db.HostLocalAdmins.SingleAsync(h => h.HostId == again.Id)).RotateNow(DateTimeOffset.UtcNow));
    }

    [Fact]
    public async Task ThePendingLimit_IsPerSerial_NotPerHostRecord()
    {
        await Save();
        for (var i = 0; i < LocalAdminPassword.MaxPendingPerHost; i++)
        {
            await Escrow(Guid.NewGuid());
        }

        await RemoveHostForGood();
        var again = new Host("pc-1b", "SERIAL-1", "Windows 11 Pro");
        _db.Hosts.Add(again);
        await _db.SaveChangesAsync();

        await Assert.ThrowsAsync<ConflictException>(() => Escrow(Guid.NewGuid()));
    }

    [Fact]
    public async Task RemovalStampsTheClock_AndThePrunerDeletesTwelveMonthsOn_AndNotBefore()
    {
        await Save();
        await Rotate();
        await RemoveHostForGood();

        Assert.Equal(0, await new LocalAdminPasswordPruner(Laps, _db).PruneAsync(DateTimeOffset.UtcNow.AddMonths(11), CancellationToken.None));
        Assert.Equal(1, await new LocalAdminPasswordPruner(Laps, _db).PruneAsync(DateTimeOffset.UtcNow.AddMonths(13), CancellationToken.None));
        Assert.Equal(12, LocalAdminPasswordPruner.RetentionMonths);
        Assert.Equal(Kintsugi.Application.BitLockerKeys.BitLockerKeyPruner.RetentionMonths, LocalAdminPasswordPruner.RetentionMonths);
    }

    [Fact]
    public async Task APasswordOfALiveHost_IsNeverPruned()
    {
        await Save();
        await Rotate();

        Assert.Equal(0, await new LocalAdminPasswordPruner(Laps, _db).PruneAsync(DateTimeOffset.UtcNow.AddYears(10), CancellationToken.None));
    }

    [Fact]
    public async Task TheLookup_FindsBySerialOrHostname_RemovedHostsToo_WithNoPassword()
    {
        await Save();
        await Rotate("Zx7-fake-password");
        await RemoveHostForGood();
        var handler = new FindLocalAdminPasswordsQueryHandler(Laps);

        var bySerial = await handler.Handle(new FindLocalAdminPasswordsQuery("serial-1"), CancellationToken.None);
        var byName = await handler.Handle(new FindLocalAdminPasswordsQuery("PC-"), CancellationToken.None);

        Assert.Single(bySerial);
        Assert.Single(byName);
        Assert.True(bySerial[0].HostRemoved);
        Assert.Empty(await handler.Handle(new FindLocalAdminPasswordsQuery("nothing"), CancellationToken.None));
        Assert.False(new FindLocalAdminPasswordsQueryValidator().Validate(new FindLocalAdminPasswordsQuery("ab")).IsValid);
    }

    [Fact]
    public async Task ATamperedStoredKey_IsNotReSigned_ItIsFetchedFromKmsAgain()
    {
        await Save();
        var row = await _db.LapsSettings.SingleAsync();
        var genuine = row.PublicKeyPem;
        _db.Entry(row).Property(x => x.PublicKeyPem).CurrentValue = "-----BEGIN PUBLIC KEY-----\nQVRUQUNLRVI=\n-----END PUBLIC KEY-----";
        await _db.SaveChangesAsync();
        Assert.Equal(1, _keys.PublicKeyCalls);

        await Save(retire: ["itadmin"]);

        Assert.Equal(2, _keys.PublicKeyCalls);
        var healed = await _db.LapsSettings.SingleAsync();
        Assert.Equal(genuine, healed.PublicKeyPem);
        Assert.True(_signing.Object.Verify(healed.CanonicalText(), healed.PolicySignature));
        _logger.Verify(l => l.Log(LogLevel.Warning, It.IsAny<EventId>(), It.IsAny<It.IsAnyType>(), null, It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Once);
    }

    [Fact]
    public async Task AnUnsignedStoredPolicy_IsFetchedAgainToo()
    {
        await Save();
        var row = await _db.LapsSettings.SingleAsync();
        _db.Entry(row).Property(x => x.PolicySignature).CurrentValue = string.Empty;
        await _db.SaveChangesAsync();

        await Save();

        Assert.Equal(2, _keys.PublicKeyCalls);
    }

    [Fact]
    public async Task AnUntamperedPolicy_IsNotFetchedAgain()
    {
        await Save();
        await Save(retire: ["itadmin"]);

        Assert.Equal(1, _keys.PublicKeyCalls);
        _logger.Verify(l => l.Log(LogLevel.Warning, It.IsAny<EventId>(), It.IsAny<It.IsAnyType>(), null, It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Never);
    }

    [Fact]
    public async Task APendingRevealKeepsItsFullGenerationInTheEvent()
    {
        await Save();
        await Rotate();
        var pending = Guid.NewGuid();
        await Escrow(pending, ciphertext: _keys.Encrypt("pending-password"));

        await Reveal($"pending:{pending}");

        var detail = (await _db.HostEvents.SingleAsync(e => e.Kind == HostEventKind.LocalAdminPasswordRevealed)).Detail;
        Assert.Contains(pending.ToString(), detail);
        Assert.StartsWith("Pending ", detail);
        Assert.Equal(LocalAdminPasswordStatus.Pending, (await _db.LocalAdminPasswordReveals.SingleAsync()).Status);
    }

    [Fact]
    public async Task EveryListShape_SerialisesWithNoPasswordOrCiphertext()
    {
        await Save();
        await Rotate("Zx7-fake-password");
        var ciphertext = (await _db.LocalAdminPasswords.SingleAsync()).Ciphertext;
        var found = await new FindLocalAdminPasswordsQueryHandler(Laps).Handle(new FindLocalAdminPasswordsQuery("SERIAL"), CancellationToken.None);
        var card = await new GetHostLocalAdminQueryHandler(Laps, new HostRepository(_db)).Handle(new GetHostLocalAdminQuery(_host.Id), CancellationToken.None);

        var json = System.Text.Json.JsonSerializer.Serialize(new object?[] { found, card });

        Assert.DoesNotContain("Zx7-fake-password", json);
        Assert.DoesNotContain(ciphertext, json);
        Assert.DoesNotContain("password\"", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ciphertext", json, StringComparison.OrdinalIgnoreCase);
        foreach (var type in new[] { typeof(LocalAdminPasswordDto), typeof(HostLocalAdminDto), typeof(LocalAdminAnswer), typeof(LocalAdminPolicyDto) })
        {
            Assert.DoesNotContain(type.GetProperties(), p => p.Name.Contains("Password", StringComparison.OrdinalIgnoreCase) || p.Name.Contains("Ciphertext", StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public void TheRevealedDto_NeverPrintsThePassword()
    {
        var dto = new RevealedLocalAdminPasswordDto("Zx7-fake-password", "ith-admin", "SERIAL-1", Guid.NewGuid(), null, true);
        Assert.DoesNotContain("Zx7", dto.ToString());
        Assert.DoesNotContain("Zx7", new EscrowLocalAdminPasswordCommand("S", Guid.NewGuid(), "a", "k", "Zx7").ToString());
    }

    /// <summary>KMS as a RSA key held in memory. The agent's side is plain RSA-OAEP with SHA-256, so the fake encrypts that way.</summary>
    private sealed class FakeKeyService : ILapsKeyService
    {
        private readonly RSA _rsa = RSA.Create(2048);

        public string Algorithm { get; set; } = "RSA_DECRYPT_OAEP_3072_SHA256";

        public bool Unavailable { get; set; }

        public int PublicKeyCalls { get; private set; }

        public string Pem => _rsa.ExportSubjectPublicKeyInfoPem();

        public string Encrypt(string password) =>
            Convert.ToBase64String(_rsa.Encrypt(Encoding.UTF8.GetBytes(password), RSAEncryptionPadding.OaepSHA256));

        public Task<LapsPublicKey> GetPublicKeyAsync(string keyVersion, CancellationToken cancellationToken)
        {
            PublicKeyCalls++;
            return Unavailable
                ? throw new ExternalServiceException("No Cloud KMS credentials are available to this server.")
                : Task.FromResult(new LapsPublicKey(Pem, Algorithm));
        }

        public Task<string> DecryptAsync(string keyVersion, byte[] ciphertext, CancellationToken cancellationToken) =>
            Unavailable
                ? throw new ExternalServiceException("No Cloud KMS credentials are available to this server.")
                : Task.FromResult(Encoding.UTF8.GetString(_rsa.Decrypt(ciphertext, RSAEncryptionPadding.OaepSHA256)));
    }
}
