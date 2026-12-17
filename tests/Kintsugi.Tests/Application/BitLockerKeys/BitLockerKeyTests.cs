using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Moq;
using Kintsugi.Application.BitLockerKeys;
using Kintsugi.Application.BitLockerKeys.Commands.ReportBitLockerKeys;
using Kintsugi.Application.BitLockerKeys.Commands.RevealBitLockerKey;
using Kintsugi.Application.BitLockerKeys.Queries;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.HostActivity;
using Kintsugi.Application.Hosts;
using Kintsugi.Application.Hosts.Commands.RequestHostRemoval;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;
using Kintsugi.Infrastructure.Persistence;
using Kintsugi.Infrastructure.Persistence.Repositories;
using Kintsugi.Infrastructure.Security;

namespace Kintsugi.Tests.Application.BitLockerKeys;

/// <summary>
/// BitLocker escrow and reveal (IP-1158) against an InMemory database and the real repositories. Every ID and password here
/// is made up: the repository is public, and a real recovery password must never be in it.
/// </summary>
public class BitLockerKeyTests
{
    private const string IdA = "{11111111-2222-3333-4444-555555555555}";
    private const string IdB = "{aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee}";
    private const string PwA = "111111-222222-333333-444444-555555-666666-777777-888888";
    private const string PwB = "000011-000022-000033-000044-000055-000066-000077-000088";

    private readonly ApplicationDbContext _db = new(new DbContextOptionsBuilder<ApplicationDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private readonly FakeProtector _protector = new();
    private readonly Host _host;

    public BitLockerKeyTests()
    {
        _host = new Host("pc-1", "SERIAL-1", "Windows 11 Pro");
        _host.RecordDiskEncryption("on", DateTimeOffset.UtcNow);
        _db.Hosts.Add(_host);
        _db.SaveChanges();
    }

    private BitLockerKeyRepository Keys => new(_db);

    private Task<BitLockerKeysAnswer> Report(params BitLockerProtectorInput[] protectors) =>
        new ReportBitLockerKeysCommandHandler(new HostRepository(_db), Keys, _protector, new HostEventRecorder(new HostEventRepository(_db)), _db)
            .Handle(new ReportBitLockerKeysCommand("SERIAL-1", "C:", protectors), CancellationToken.None);

    private Task<RevealedBitLockerKeyDto> Reveal(Guid id, string reason = "Recovery screen after a BIOS update", string actor = "admin@example.com") =>
        new RevealBitLockerKeyCommandHandler(Keys, _protector, new HostRepository(_db), new HostEventRecorder(new HostEventRepository(_db)), _db)
            .Handle(new RevealBitLockerKeyCommand(id, reason, actor), CancellationToken.None);

    private async Task EscrowBoth()
    {
        await Report(new(IdA), new(IdB));
        await Report(new(IdA, PwA), new(IdB, PwB));
    }

    [Fact]
    public async Task TheFirstReportNamesEveryKeyNotHeld_AndTheSecondStoresThemProtected()
    {
        var first = await Report(new(IdA), new(IdB));
        Assert.Equal([IdA.ToUpperInvariant(), IdB.ToUpperInvariant()], first.Needed);

        var second = await Report(new(IdA, PwA), new(IdB, PwB));
        Assert.Empty(second.Needed);

        var stored = await _db.BitLockerRecoveryKeys.ToListAsync();
        Assert.Equal(2, stored.Count);
        Assert.DoesNotContain(stored, k => k.ProtectedPassword == PwA || k.ProtectedPassword == PwB);
        Assert.All(stored, k => Assert.Equal(_host.Id, k.HostId));

        // Held now, so the next check-in sends no password at all.
        Assert.Empty((await Report(new(IdA), new(IdB))).Needed);
    }

    [Fact]
    public async Task AKeyHeldButUndecryptable_IsNeededAgain_AndTheResentCopyReplacesIt()
    {
        await EscrowBoth();
        _protector.LoseKeyRing();

        var answer = await Report(new(IdA), new(IdB));
        Assert.Equal([IdA.ToUpperInvariant(), IdB.ToUpperInvariant()], answer.Needed);

        Assert.Empty((await Report(new(IdA, PwA), new(IdB, PwB))).Needed);
        var key = await _db.BitLockerRecoveryKeys.SingleAsync(k => k.ProtectorId == IdA);
        Assert.Equal(PwA, (await Reveal(key.Id)).RecoveryPassword);
    }

    [Fact]
    public async Task APasswordSentForAKeyAlreadyHeld_DoesNotOverwriteIt()
    {
        await EscrowBoth();
        await Report(new(IdA, PwB), new(IdB));

        var key = await _db.BitLockerRecoveryKeys.SingleAsync(k => k.ProtectorId == IdA);
        Assert.Equal(PwA, (await Reveal(key.Id)).RecoveryPassword);
    }

    [Fact]
    public async Task AKeyNoLongerListed_IsSuperseded_AndListedOnesAreSeen()
    {
        await EscrowBoth();
        await Report(new BitLockerProtectorInput(IdA));

        var keys = await _db.BitLockerRecoveryKeys.ToDictionaryAsync(k => k.ProtectorId);
        Assert.True(keys[IdA].IsCurrent);
        Assert.False(keys[IdB.ToUpperInvariant()].IsCurrent);
        Assert.NotNull(keys[IdB.ToUpperInvariant()].SupersededUtc);

        // Listed again (a restored image): current once more.
        await Report(new(IdA), new(IdB));
        Assert.True((await _db.BitLockerRecoveryKeys.SingleAsync(k => k.ProtectorId == IdB.ToUpperInvariant())).IsCurrent);
    }

    [Fact]
    public async Task AReveal_RequestsRotation_AndTheAnswerListsTheKey()
    {
        await EscrowBoth();
        var key = await _db.BitLockerRecoveryKeys.SingleAsync(k => k.ProtectorId == IdA);
        Assert.Empty((await Report(new(IdA), new(IdB))).Rotate);

        await Reveal(key.Id);

        var stored = await _db.BitLockerRecoveryKeys.SingleAsync(k => k.Id == key.Id);
        Assert.NotNull(stored.RotationRequestedUtc);
        Assert.True(stored.RotationPending);
        Assert.Equal([IdA.ToUpperInvariant()], (await Report(new(IdA), new(IdB))).Rotate);
        Assert.True(Assert.Single(BitLockerKeyDto.Ordered([stored]).Where(k => k.ProtectorId == IdA.ToUpperInvariant())).RotationPending);
    }

    [Fact]
    public async Task Rotate_ListsOnlyCurrentKeysOfThisVolume_ThatThisReportNames()
    {
        await EscrowBoth();
        var a = await _db.BitLockerRecoveryKeys.SingleAsync(k => k.ProtectorId == IdA);
        var b = await _db.BitLockerRecoveryKeys.SingleAsync(k => k.ProtectorId == IdB.ToUpperInvariant());
        await Reveal(a.Id);
        await Reveal(b.Id);

        // B is no longer on the volume: superseded in this report, so not listed.
        var answer = await Report(new BitLockerProtectorInput(IdA));
        Assert.Equal([IdA.ToUpperInvariant()], answer.Rotate);

        // Another volume's report never names C:'s keys.
        var other = await new ReportBitLockerKeysCommandHandler(new HostRepository(_db), Keys, _protector, new HostEventRecorder(new HostEventRepository(_db)), _db)
            .Handle(new ReportBitLockerKeysCommand("SERIAL-1", "D:", [new(IdA)]), CancellationToken.None);
        Assert.Empty(other.Rotate);
    }

    [Fact]
    public async Task RevealingASupersededKey_AsksForRotationOnlyIfItComesBack()
    {
        await EscrowBoth();
        await Report(new BitLockerProtectorInput(IdA));
        var b = await _db.BitLockerRecoveryKeys.SingleAsync(k => k.ProtectorId == IdB.ToUpperInvariant());

        await Reveal(b.Id);

        var stored = await _db.BitLockerRecoveryKeys.SingleAsync(k => k.Id == b.Id);
        Assert.NotNull(stored.RotationRequestedUtc);
        Assert.False(stored.RotationPending, "off the PC, so nothing to rotate now");
        Assert.Empty((await Report(new BitLockerProtectorInput(IdA))).Rotate);

        // A disk restored from an older image lists it again: it is a used key, so it goes.
        Assert.Equal([IdB.ToUpperInvariant()], (await Report(new(IdA), new(IdB))).Rotate);
    }

    [Fact]
    public async Task ARevealedKeyLeftOutOfOneReport_IsAskedForAgainWhenItComesBack()
    {
        await EscrowBoth();
        var a = await _db.BitLockerRecoveryKeys.SingleAsync(k => k.ProtectorId == IdA);
        await Reveal(a.Id);

        // One read failed and the report left A out: superseded, and the timeline says only that it is gone.
        await Report(new BitLockerProtectorInput(IdB));
        var gone = await _db.HostEvents.SingleAsync(e => e.Kind == HostEventKind.BitLockerKeyRotated);
        Assert.DoesNotContain("replaced", gone.Detail);

        // The next report brings it back unrotated: it is pending again and listed in rotate.
        var back = await Report(new(IdA), new(IdB));
        Assert.Equal([IdA.ToUpperInvariant()], back.Rotate);
        Assert.True((await _db.BitLockerRecoveryKeys.SingleAsync(k => k.Id == a.Id)).RotationPending);
    }

    [Fact]
    public async Task ACompletedRotation_SupersedesTheKey_ClearsTheRequest_AndRecordsTheEvent()
    {
        const string idNew = "{cccccccc-dddd-eeee-ffff-000000000000}";
        const string pwNew = "000111-000222-000333-000444-000555-000666-000777-000888";
        await EscrowBoth();
        var a = await _db.BitLockerRecoveryKeys.SingleAsync(k => k.ProtectorId == IdA);
        await Reveal(a.Id);

        // The agent adds a new password and escrows it, both old and new still on the volume.
        Assert.Equal([idNew.ToUpperInvariant()], (await Report(new(IdA), new(IdB), new(idNew))).Needed);
        var escrowed = await Report(new(IdA), new(IdB), new(idNew, pwNew));
        Assert.Empty(escrowed.Needed);
        Assert.Equal([IdA.ToUpperInvariant()], escrowed.Rotate);
        Assert.DoesNotContain(await _db.HostEvents.ToListAsync(), e => e.Kind == HostEventKind.BitLockerKeyRotated);

        // Then deletes the old one.
        var after = await Report(new(IdB), new(idNew));
        Assert.Empty(after.Rotate);

        var stored = await _db.BitLockerRecoveryKeys.SingleAsync(k => k.Id == a.Id);
        Assert.False(stored.IsCurrent);
        Assert.False(stored.RotationPending);
        Assert.False(BitLockerKeyDto.From(stored).RotationPending);
        var rotated = await _db.HostEvents.SingleAsync(e => e.Kind == HostEventKind.BitLockerKeyRotated);
        Assert.Equal(_host.Id, rotated.HostId);
        Assert.Contains(IdA, rotated.Detail);
        Assert.Null(rotated.Actor);

        // A key superseded without a request records nothing.
        await Report(new BitLockerProtectorInput(idNew));
        Assert.Single(await _db.HostEvents.Where(e => e.Kind == HostEventKind.BitLockerKeyRotated).ToListAsync());
    }

    [Fact]
    public async Task AReportForAHostWhoseRemovalWasRequested_IsNotFound()
    {
        _host.RequestRemoval();
        await _db.SaveChangesAsync();

        await Assert.ThrowsAsync<NotFoundException>(() => Report(new BitLockerProtectorInput(IdA)));
    }

    [Fact]
    public void TheValidatorRefusesBadShapes_WithoutRepeatingAValue()
    {
        var validator = new ReportBitLockerKeysCommandValidator();
        Assert.True(validator.Validate(new ReportBitLockerKeysCommand("SERIAL-1", "C:", [new(IdA, PwA)])).IsValid);

        foreach (var bad in new[]
                 {
                     new ReportBitLockerKeysCommand("SERIAL-1", "C:", [new("11111111-2222-3333-4444-555555555555")]),
                     new ReportBitLockerKeysCommand("SERIAL-1", "C:", [new(IdA, "12345-222222-333333-444444-555555-666666-777777-888888")]),
                     new ReportBitLockerKeysCommand("SERIAL-1", "C:", [new(IdA, "111111-222222-333333-444444-555555-666666-777777")]),
                     new ReportBitLockerKeysCommand("SERIAL-1", "C:", [new(IdA, "١١١١١١-222222-333333-444444-555555-666666-777777-888888")]),
                     new ReportBitLockerKeysCommand("SERIAL-1", "C:\\", [new(IdA)]),
                     new ReportBitLockerKeysCommand("SERIAL-1", "C:", []),
                     new ReportBitLockerKeysCommand("", "C:", [new(IdA)]),
                 })
        {
            var result = validator.Validate(bad);
            Assert.False(result.IsValid, bad.ToString());
            Assert.DoesNotContain(result.Errors, e => e.ErrorMessage.Contains("222222") || e.ErrorMessage.Contains("1111"));
        }
    }

    [Fact]
    public void NoRecordThatCarriesAPassword_PrintsIt()
    {
        var printed = new ReportBitLockerKeysCommand("SERIAL-1", "C:", [new(IdA, PwA)]).ToString()
            + new RevealedBitLockerKeyDto(Guid.NewGuid(), IdA, PwA);
        Assert.DoesNotContain(PwA, printed);
        Assert.Contains("[redacted]", printed);
    }

    [Fact]
    public async Task AReveal_ReturnsThePassword_RecordsWhoAndWhy_AndSetsLastRevealed()
    {
        await EscrowBoth();
        var key = await _db.BitLockerRecoveryKeys.SingleAsync(k => k.ProtectorId == IdA);

        var revealed = await Reveal(key.Id, "  Ticket 42: recovery screen  ");

        Assert.Equal(PwA, revealed.RecoveryPassword);
        var reveal = await _db.BitLockerKeyReveals.SingleAsync();
        Assert.Equal(("admin@example.com", "Ticket 42: recovery screen", "SERIAL-1", "pc-1"), (reveal.RevealedBy, reveal.Reason, reveal.SerialNumber, reveal.Hostname));
        var hostEvent = await _db.HostEvents.SingleAsync();
        Assert.Equal((HostEventKind.BitLockerKeyRevealed, "admin@example.com"), (hostEvent.Kind, hostEvent.Actor));
        Assert.DoesNotContain(PwA, hostEvent.Detail);
        Assert.Contains(IdA, hostEvent.Detail);
        var stored = await _db.BitLockerRecoveryKeys.SingleAsync(k => k.Id == key.Id);
        Assert.Equal("admin@example.com", stored.LastRevealedBy);
        Assert.NotNull(stored.LastRevealedUtc);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ok ")]
    public void ARevealWithoutAReason_IsRefused(string? reason)
    {
        var result = new RevealBitLockerKeyCommandValidator().Validate(new RevealBitLockerKeyCommand(Guid.NewGuid(), reason!, "admin@example.com"));
        Assert.False(result.IsValid);
        Assert.False(new RevealBitLockerKeyCommandValidator().Validate(new RevealBitLockerKeyCommand(Guid.NewGuid(), new string('x', 501), "a")).IsValid);
    }

    [Fact]
    public async Task AnUndecryptableKey_IsAConflict_AndNothingIsRecorded()
    {
        await EscrowBoth();
        _protector.LoseKeyRing();
        var key = await _db.BitLockerRecoveryKeys.FirstAsync();

        await Assert.ThrowsAsync<ConflictException>(() => Reveal(key.Id));
        Assert.Empty(await _db.BitLockerKeyReveals.ToListAsync());
    }

    [Fact]
    public async Task RemovingTheHost_KeepsItsKeys_AndTheyCanStillBeFoundAndRevealed()
    {
        await EscrowBoth();

        await new RequestHostRemovalCommandHandler(new HostRepository(_db), Keys, new LapsRepository(_db), _db).Handle(new RequestHostRemovalCommand(_host.Id), CancellationToken.None);
        Assert.All(await _db.BitLockerRecoveryKeys.ToListAsync(), k => Assert.NotNull(k.HostRemovedUtc));

        // The agent confirms, and the row is hard-deleted: the keys stay, unlinked.
        await new HostRepository(_db).DeleteAsync(_host, CancellationToken.None);
        await _db.SaveChangesAsync();
        Assert.Empty(await _db.Hosts.ToListAsync());
        var keys = await _db.BitLockerRecoveryKeys.ToListAsync();
        Assert.Equal(2, keys.Count);
        Assert.All(keys, k => Assert.Null(k.HostId));

        var found = await new FindBitLockerKeysQueryHandler(Keys).Handle(new FindBitLockerKeysQuery(IdA[1..9]), CancellationToken.None);
        var dto = Assert.Single(found);
        Assert.True(dto.HostRemoved);
        Assert.Equal(("pc-1", "SERIAL-1"), (dto.Hostname, dto.SerialNumber));

        Assert.Equal(PwA, (await Reveal(dto.Id)).RecoveryPassword);
        var reveal = await _db.BitLockerKeyReveals.SingleAsync();
        Assert.Null(reveal.HostId);
        Assert.Equal("SERIAL-1", reveal.SerialNumber);
        Assert.Empty(await _db.HostEvents.ToListAsync());
    }

    [Fact]
    public async Task TheLookup_FindsByKeyIdPrefix_SerialOrHostname()
    {
        await EscrowBoth();
        var find = (string term) => new FindBitLockerKeysQueryHandler(Keys).Handle(new FindBitLockerKeysQuery(term), CancellationToken.None);

        Assert.Equal(IdB.ToUpperInvariant(), Assert.Single(await find("aaaaaaaa")).ProtectorId);
        Assert.Single(await find("{11111111"));
        Assert.Equal(2, (await find("serial-1")).Count);
        Assert.Equal(2, (await find("PC-1")).Count);
        Assert.Empty(await find("22222222"));
        Assert.False(new FindBitLockerKeysQueryValidator().Validate(new FindBitLockerKeysQuery("ab")).IsValid);
    }

    [Fact]
    public async Task PruningDeletesOnlyWhatIsPast12Months_AndKeepsTheReveals()
    {
        await EscrowBoth();
        var key = await _db.BitLockerRecoveryKeys.SingleAsync(k => k.ProtectorId == IdA);
        await Reveal(key.Id);
        await Report(new BitLockerProtectorInput(IdA)); // B superseded now
        var pruner = new BitLockerKeyPruner(Keys, _db);

        Assert.Equal(0, await pruner.PruneAsync(DateTimeOffset.UtcNow.AddMonths(11), CancellationToken.None));
        Assert.Equal(1, await pruner.PruneAsync(DateTimeOffset.UtcNow.AddMonths(12).AddDays(1), CancellationToken.None));
        Assert.Equal(IdA, (await _db.BitLockerRecoveryKeys.SingleAsync()).ProtectorId);

        // A removed host's current key goes 12 months after the removal, not before.
        await new RequestHostRemovalCommandHandler(new HostRepository(_db), Keys, new LapsRepository(_db), _db).Handle(new RequestHostRemovalCommand(_host.Id), CancellationToken.None);
        Assert.Equal(0, await pruner.PruneAsync(DateTimeOffset.UtcNow.AddMonths(11), CancellationToken.None));
        Assert.Equal(1, await pruner.PruneAsync(DateTimeOffset.UtcNow.AddMonths(12).AddDays(1), CancellationToken.None));
        Assert.Single(await _db.BitLockerKeyReveals.ToListAsync());
    }

    [Fact]
    public void NoListDto_CarriesAPassword()
    {
        var key = BitLockerRecoveryKey.Escrow(Guid.NewGuid(), "SERIAL-1", "pc-1", "C:", IdA, "P:" + PwA, DateTimeOffset.UtcNow);
        var json = JsonSerializer.Serialize(BitLockerKeyDto.From(key));
        Assert.DoesNotContain(PwA, json);
        Assert.DoesNotContain("password", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("protected", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(typeof(BitLockerKeyDto).GetProperties(), p => p.Name.Contains("Password"));
    }

    [Fact]
    public async Task TheHostsSignal_IsMissingOnlyForAWindowsHostWithBitLockerOnAndNoCurrentKey()
    {
        var dto = HostDto.FromEntity(_host);
        Assert.Equal(HostDto.RecoveryKeyMissing, dto.WithRecoveryKey(false).RecoveryKeyEscrow);
        Assert.Equal(HostDto.RecoveryKeyEscrowed, dto.WithRecoveryKey(true).RecoveryKeyEscrow);

        var mac = new Host("mac-1", "SERIAL-2", "macOS 15.0");
        mac.RecordDiskEncryption("on", DateTimeOffset.UtcNow);
        Assert.Null(HostDto.FromEntity(mac).WithRecoveryKey(false).RecoveryKeyEscrow);
        var off = new Host("pc-2", "SERIAL-3", "Windows 11 Pro");
        off.RecordDiskEncryption("off", DateTimeOffset.UtcNow);
        Assert.Null(HostDto.FromEntity(off).WithRecoveryKey(false).RecoveryKeyEscrow);

        await EscrowBoth();
        Assert.Contains(_host.Id, await Keys.GetHostIdsWithCurrentKeyAsync(CancellationToken.None));
    }

    [Fact]
    public void TheDataProtectionProtector_RoundTrips_AndAnotherKeyRingCannotOpenIt()
    {
        var protector = new DataProtectionBitLockerKeyProtector(new EphemeralDataProtectionProvider());
        var stored = protector.Protect(PwA);
        Assert.DoesNotContain("111111", stored);
        Assert.True(protector.TryUnprotect(stored, out var back));
        Assert.Equal(PwA, back);

        var otherRing = new DataProtectionBitLockerKeyProtector(new EphemeralDataProtectionProvider());
        Assert.False(otherRing.TryUnprotect(stored, out _));
        Assert.False(protector.TryUnprotect("not a payload", out _));
    }

    /// <summary>Reversible, with a switch that makes everything stored so far undecryptable, as a lost key ring does.</summary>
    private sealed class FakeProtector : IBitLockerKeyProtector
    {
        private int _ring = 1;

        public void LoseKeyRing() => _ring++;

        public string Protect(string recoveryPassword) => $"P{_ring}:" + new string(recoveryPassword.Reverse().ToArray());

        public bool TryUnprotect(string protectedPassword, out string recoveryPassword)
        {
            var prefix = $"P{_ring}:";
            recoveryPassword = protectedPassword.StartsWith(prefix) ? new string(protectedPassword[prefix.Length..].Reverse().ToArray()) : string.Empty;
            return protectedPassword.StartsWith(prefix);
        }
    }
}
