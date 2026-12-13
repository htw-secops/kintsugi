using System.Text.Json;
using Kintsugi.Application.Hosts;
using Kintsugi.Application.SnipeIt;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Exceptions;
using Kintsugi.Infrastructure.Persistence;
using Kintsugi.Infrastructure.Persistence.Repositories;
using static Kintsugi.Tests.Application.Baselines.BaselineTestData;

namespace Kintsugi.Tests.Application.SnipeIt;

/// <summary>Settings > Snipe-IT's rules (IP-1136): the token never leaves, a blank one keeps it, and the field map can only
/// ever name a custom field.</summary>
public class SnipeItSettingsTests
{
    private const string Token = "made-up-snipe-token-0123456789";

    private static SnipeItSettingsValues Values(
        string? token = Token, bool enabled = false, IReadOnlyDictionary<string, string>? map = null, string? url = "https://snipe.example.com") =>
        new(url, token, enabled, true, 12, 13, 17, 3, map, null);

    [Fact]
    public async Task TheSettingsDto_NeverCarriesTheToken()
    {
        using ApplicationDbContext context = Context();
        var repository = new SnipeItSettingsRepository(context);
        var saved = await new UpdateSnipeItSettingsCommandHandler(repository, context).Handle(
            new UpdateSnipeItSettingsCommand("https://snipe.example.com", Token, true, true, 12, 13, 17, 3,
                new Dictionary<string, string> { [SnipeItFacts.Ram] = "_snipeit_memory_901" }, null),
            CancellationToken.None);
        var read = await new GetSnipeItSettingsQueryHandler(repository).Handle(new GetSnipeItSettingsQuery(), CancellationToken.None);

        foreach (var dto in new[] { saved, read })
        {
            Assert.True(dto.HasToken);
            Assert.DoesNotContain(Token, JsonSerializer.Serialize(dto));
        }

        Assert.DoesNotContain(Token, new UpdateSnipeItSettingsCommand(null, Token, false, true, null, null, null, null, null, null).ToString());
        Assert.DoesNotContain(Token, new Kintsugi.Application.Common.Interfaces.SnipeItConnection("https://snipe.example.com", Token).ToString());
    }

    [Fact]
    public void ABlankToken_KeepsTheStoredOne()
    {
        var settings = SnipeItSettings.Create(Values(), SnipeItFacts.Keys);
        settings.Update(Values(token: " "), SnipeItFacts.Keys);
        Assert.Equal(Token, settings.Token);
    }

    [Fact]
    public void ANewSnipeAddress_DropsTheStoredToken_SoItIsNeverSentToTheNewHost()
    {
        var settings = SnipeItSettings.Create(Values(), SnipeItFacts.Keys);

        // The same server, another path or case: still the same Snipe, the token stays.
        settings.Update(Values(token: null, url: "https://SNIPE.example.com/api/v1"), SnipeItFacts.Keys);
        Assert.Equal(Token, settings.Token);

        // Another host: the token was given for the old one.
        settings.Update(Values(token: null, url: "https://assets.example.net"), SnipeItFacts.Keys);
        Assert.Null(settings.Token);
        Assert.False(settings.IsConnected);

        // And the sync cannot be left on with no token.
        Assert.Throws<DomainException>(() =>
            settings.Update(Values(token: null, enabled: true, url: "https://other.example.org"), SnipeItFacts.Keys));

        // A new host with a new token keeps the new one.
        settings.Update(Values(token: "made-up-new-token", url: "https://assets.example.net"), SnipeItFacts.Keys);
        Assert.Equal("made-up-new-token", settings.Token);
    }

    [Fact]
    public void Unsaved_IsOffAndInDryRun_WithTheScriptsTabletPatterns()
    {
        var dto = GetSnipeItSettingsQueryHandler.ToDto(null);
        Assert.False(dto.Enabled);
        Assert.True(dto.DryRun);
        Assert.Contains("Surface Pro 7+", dto.TabletPatterns);
        Assert.Contains(dto.Facts, f => f.Key == SnipeItFacts.LastSynced);
    }

    [Theory]
    [InlineData("asset_tag")]
    [InlineData("status_id")]
    [InlineData("rtd_location_id")]
    [InlineData("_snipeit_Has Spaces")]
    [InlineData("db_column")]
    public void TheFieldMap_CanOnlyNameACustomFieldColumn(string column) =>
        Assert.Throws<DomainException>(() => SnipeItSettings.Create(
            Values(map: new Dictionary<string, string> { [SnipeItFacts.Ram] = column }), SnipeItFacts.Keys));

    [Fact]
    public void TheFieldMap_RefusesAnUnknownFact_AndTwoFactsInOneField()
    {
        Assert.Throws<DomainException>(() => SnipeItSettings.Create(
            Values(map: new Dictionary<string, string> { ["shoeSize"] = "_snipeit_x_1" }), SnipeItFacts.Keys));
        Assert.Throws<DomainException>(() => SnipeItSettings.Create(
            Values(map: new Dictionary<string, string> { [SnipeItFacts.Ram] = "_snipeit_x_1", [SnipeItFacts.Cpu] = "_snipeit_x_1" }), SnipeItFacts.Keys));
    }

    [Fact]
    public void TheSync_CannotBeSwitchedOnWithoutAConnection_AndTheAddressMustBeHttps()
    {
        Assert.Throws<DomainException>(() => SnipeItSettings.Create(Values(token: null, enabled: true), SnipeItFacts.Keys));
        Assert.Throws<DomainException>(() => SnipeItSettings.Create(Values(url: "http://snipe.example.com"), SnipeItFacts.Keys));
        Assert.True(SnipeItSettings.Create(Values(enabled: true), SnipeItFacts.Keys).Enabled);
    }

    [Fact]
    public void TheFactWords_AreTheScripts_AndUnknownIsNull()
    {
        var host = new Host("PC-0001", "SERIAL0001", "Microsoft Windows 11 Pro", "192.0.2.10");
        var read = DateTimeOffset.UtcNow;
        host.RecordDiskEncryption("on", read);
        var inventory = HardwareInventory.FromStored("""
            {"machine":{"memoryBytes":17179869184,"systemDiskBytes":512110190592,"domainJoined":true,"diskSerials":["A1","B2"]},
             "cellular":{"simStatus":"notInserted","readyState":"SIM not inserted"}}
            """)!;
        var at = new DateTimeOffset(2026, 12, 10, 5, 0, 0, TimeSpan.Zero);

        Assert.Equal("16 GB", SnipeItFacts.ValueOf(SnipeItFacts.Ram, host, inventory, at));
        Assert.Equal("477 GB", SnipeItFacts.ValueOf(SnipeItFacts.Storage, host, inventory, at));
        Assert.Equal("Yes", SnipeItFacts.ValueOf(SnipeItFacts.DomainJoined, host, inventory, at));
        Assert.Equal("A1, B2", SnipeItFacts.ValueOf(SnipeItFacts.DiskSerials, host, inventory, at));
        Assert.Equal("Windows 11 Pro", SnipeItFacts.ValueOf(SnipeItFacts.OperatingSystem, host, inventory, at));
        Assert.Equal("Encrypted (On)", SnipeItFacts.ValueOf(SnipeItFacts.DiskEncryption, host, inventory, at));
        Assert.Equal("No - SIM Not Inserted (SIM not inserted)", SnipeItFacts.ValueOf(SnipeItFacts.SimStatus, host, inventory, at));
        Assert.Equal("Not Provisioned on SIM", SnipeItFacts.ValueOf(SnipeItFacts.SimPhoneNumber, host, inventory, at));
        Assert.Equal("2026-12-10 05:00 UTC", SnipeItFacts.ValueOf(SnipeItFacts.LastSynced, host, inventory, at));
        // Unknown is not a value: no CPU reported, nothing to write.
        Assert.Null(SnipeItFacts.ValueOf(SnipeItFacts.Cpu, host, inventory, at));
        // Past the 7-day hold (IP-1189), unknown is recorded.
        host.RecordDiskEncryption("unknown", read + Host.DiskEncryptionUnknownGrace + TimeSpan.FromMinutes(1));
        Assert.Null(SnipeItFacts.ValueOf(SnipeItFacts.DiskEncryption, host, inventory, at));
    }
}
