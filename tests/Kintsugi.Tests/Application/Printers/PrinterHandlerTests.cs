using System.Security.Cryptography;
using System.Text;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Moq;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.Printers;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;
using Kintsugi.Domain.Exceptions;
using Kintsugi.Infrastructure.Persistence;
using Kintsugi.Infrastructure.Persistence.Repositories;

namespace Kintsugi.Tests.Application.Printers;

/// <summary>
/// The printer handlers against an InMemory database and the real repositories. Every name and address here is made up
/// (192.0.2.0/24 and 198.51.100.0/24 are documentation ranges): the repository is public.
/// </summary>
public class PrinterHandlerTests
{
    private readonly ApplicationDbContext _db = new(new DbContextOptionsBuilder<ApplicationDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private readonly Mock<IArtifactSigningService> _signing = new();
    private readonly Mock<ISender> _sender = new();
    private readonly Storage _storage = new();

    public PrinterHandlerTests()
    {
        _signing.Setup(s => s.Sign(It.IsAny<string>())).Returns((string text) => "sig:" + text.GetHashCode());
        _sender.Setup(s => s.Send(It.IsAny<GetPrintersQuery>(), It.IsAny<CancellationToken>()))
            .Returns((GetPrintersQuery q, CancellationToken ct) => new GetPrintersQueryHandler(Printers, Hosts).Handle(q, ct));
    }

    private PrinterRepository Printers => new(_db);
    private HostRepository Hosts => new(_db);

    private Host AddHost(string name, string os = "Windows 11 Pro", string? ip = "192.0.2.50")
    {
        var host = new Host(name, "SERIAL-" + name, os, ip);
        _db.Hosts.Add(host);
        _db.SaveChanges();
        return host;
    }

    private async Task<PrinterDriverPackage> AddPackage(string fileName = "example-pcl6.zip", string content = "driver")
    {
        await using var zip = Zip(content);
        await new AddPrinterDriverPackageCommandHandler(Printers, _storage, _db, _sender.Object)
            .Handle(new AddPrinterDriverPackageCommand(fileName, zip, "admin"), default);
        return _db.PrinterDriverPackages.Single(p => p.FileName == fileName);
    }

    private static MemoryStream Zip(string content) => new([0x50, 0x4B, 0x03, 0x04, .. Encoding.UTF8.GetBytes(content)]);

    private Task<PrintersScreenDto> Save(
        PrinterDriverPackage package, string name = "OFFICE-COPIER", IReadOnlyList<string>? networks = null, bool active = true,
        IReadOnlyList<string>? hosts = null, Guid? id = null, string? printDefaults = null) =>
        new SavePrinterCommandHandler(Printers, Hosts, _signing.Object, _db, _sender.Object).Handle(
            new SavePrinterCommand(id, name, "192.0.2.10", package.Id, "Example PCL6 Driver", false, PrinterDuplex.TwoSidedLongEdge, "A4",
                PrinterSecurePrint.None, [], "Example office", networks ?? ["192.0.2.0/24"], active, hosts ?? [], "admin", printDefaults),
            default);

    private Task<AgentPrintersDto> Fetch(Host host) =>
        new GetAgentPrintersQueryHandler(Printers, Hosts).Handle(new GetAgentPrintersQuery(host.SerialNumber), default);

    private Task<PrintersScreenDto> SaveOfficeAddresses(params string[] addresses) =>
        new SaveOfficePublicAddressesCommandHandler(Printers, _db, _sender.Object).Handle(new SaveOfficePublicAddressesCommand(addresses), default);

    private Task Report(Host host, params PrinterResultInput[] results) =>
        new ReportPrinterResultsCommandHandler(Printers, Hosts, _db).Handle(new ReportPrinterResultsCommand(host.SerialNumber, results), default);

    [Fact]
    public async Task Saving_SignsTheTextTheAgentRebuilds_WithThePackagesHash()
    {
        var package = await AddPackage();

        await Save(package);

        var printer = _db.Printers.Single();
        Assert.Equal("sig:" + printer.CanonicalText(package.Sha256).GetHashCode(), printer.Signature);
        Assert.Contains(package.Sha256, printer.CanonicalText(package.Sha256));
    }

    [Fact]
    public async Task PrintDefaults_AreSignedOnTheirOwn_ServedWithThePrinter_AndClearedByABlankSave()
    {
        const string ticket =
            "<psf:PrintTicket xmlns:psf=\"http://schemas.microsoft.com/windows/2003/08/printing/printschemaframework\" version=\"1\"/>";
        var package = await AddPackage();
        var pc = AddHost("PC-1");

        await Save(package, printDefaults: "﻿" + ticket);

        var printer = _db.Printers.Single();
        Assert.Equal(ticket, printer.PrintDefaults);
        Assert.Equal("sig:" + printer.PrintDefaultsCanonicalText()!.GetHashCode(), printer.PrintDefaultsSignature);
        // The printer's own signed text is untouched, so an agent that predates print defaults still verifies it.
        Assert.Equal("sig:" + printer.CanonicalText(package.Sha256).GetHashCode(), printer.Signature);
        var served = Assert.Single((await Fetch(pc)).Printers);
        Assert.Equal(ticket, served.PrintDefaults);
        Assert.Equal(printer.PrintDefaultsSignature, served.PrintDefaultsSignature);

        await Assert.ThrowsAsync<DomainException>(() => Save(package, id: printer.Id, printDefaults: "<not-a-ticket/>"));

        await Save(package, id: printer.Id);

        served = Assert.Single((await Fetch(pc)).Printers);
        Assert.Null(served.PrintDefaults);
        Assert.Null(served.PrintDefaultsSignature);
    }

    [Fact]
    public async Task ANameAlreadyTaken_IsAConflict_AndAnUnknownPc_SavesNothing()
    {
        var package = await AddPackage();
        await Save(package);

        await Assert.ThrowsAsync<ConflictException>(() => Save(package, name: "office-copier"));
        await Assert.ThrowsAsync<DomainException>(() => Save(package, name: "SECOND", hosts: ["NO-SUCH-PC"]));
        Assert.Single(_db.Printers);
    }

    [Fact]
    public async Task APcInTheOfficeGetsThePrinter_AndItIsTheDefault_OnlyWhileNetworksAreOn()
    {
        var pc = AddHost("PC-1");
        var package = await AddPackage();
        await Save(package, active: false);

        Assert.Empty((await Fetch(pc)).Printers);

        await Save(package, active: true, id: _db.Printers.Single().Id);
        var served = await Fetch(pc);

        var printer = Assert.Single(served.Printers);
        Assert.Equal("OFFICE-COPIER", served.DefaultPrinter);
        Assert.Equal(package.Sha256, printer.DriverSha256);
        Assert.NotNull(printer.Signature);
    }

    [Fact]
    public async Task APcOnTheList_GetsThePrinterAnywhere_ButNotAsTheDefault()
    {
        var pc = AddHost("PC-1", ip: "198.51.100.9");
        var package = await AddPackage();
        await Save(package, active: false, hosts: ["PC-1"]);

        var served = await Fetch(pc);

        Assert.Single(served.Printers);
        Assert.Null(served.DefaultPrinter);
    }

    [Fact]
    public async Task TheMostSpecificNetworkIsTheDefault()
    {
        var pc = AddHost("PC-1", ip: "192.0.2.5");
        var package = await AddPackage();
        await Save(package, name: "FLOOR", networks: ["192.0.2.0/24"]);
        await Save(package, name: "ROOM", networks: ["192.0.2.0/26"]);

        Assert.Equal("ROOM", (await Fetch(pc)).DefaultPrinter);
    }

    [Fact]
    public async Task OnceOfficeAddressesAreSaved_ANetworkMatchesOnlyAPcCheckingInFromOne()
    {
        // All three on the office's private range, as a home router can be too.
        var inOffice = AddHost("PC-OFFICE");
        var atHome = AddHost("PC-HOME");
        var unseen = AddHost("PC-UNSEEN");
        inOffice.RecordPublicIpAddress("203.0.113.7");
        atHome.RecordPublicIpAddress("198.51.100.200");
        await _db.SaveChangesAsync();
        var package = await AddPackage();
        await Save(package);
        Assert.Single((await Fetch(atHome)).Printers);

        var screen = await SaveOfficeAddresses("203.0.113.0/28");

        Assert.Equal(["203.0.113.0/28"], screen.OfficePublicAddresses);
        Assert.Equal(1, screen.Printers.Single().AppliesTo);
        Assert.Equal("OFFICE-COPIER", (await Fetch(inOffice)).DefaultPrinter);
        Assert.Empty((await Fetch(atHome)).Printers);
        Assert.Empty((await Fetch(unseen)).Printers);

        await SaveOfficeAddresses();
        Assert.Single((await Fetch(atHome)).Printers);
    }

    [Fact]
    public async Task TheOfficeAddresses_LeaveTheListAlone_AndABadOneSavesNothing()
    {
        var pc = AddHost("PC-1");
        pc.RecordPublicIpAddress("198.51.100.200");
        await _db.SaveChangesAsync();
        var package = await AddPackage();
        await Save(package, hosts: ["PC-1"]);
        await SaveOfficeAddresses("203.0.113.7");

        var served = await Fetch(pc);

        Assert.Single(served.Printers);
        Assert.Null(served.DefaultPrinter);
        await Assert.ThrowsAsync<DomainException>(() => SaveOfficeAddresses("203.0.113.8", "not-an-address"));
        Assert.Equal(["203.0.113.7/32"], (await Printers.GetSettingsAsync(default))!.OfficePublicAddresses);
    }

    [Fact]
    public async Task WindowsServer_AndOtherPlatforms_GetNothing_AndCannotBeListed()
    {
        var server = AddHost("SRV-1", os: "Windows Server 2022 Standard");
        var mac = AddHost("MAC-1", os: "macOS 15.1");
        var package = await AddPackage();
        await Save(package);

        Assert.Empty((await Fetch(server)).Printers);
        Assert.Empty((await Fetch(mac)).Printers);
        await Assert.ThrowsAsync<DomainException>(() => Save(package, name: "LISTED", hosts: ["SRV-1"]));
    }

    [Fact]
    public async Task ALaptopThatLeavesTheOffice_KeepsAPrinterItHadInstalled_ButNotOneThatOnlyFailed()
    {
        var laptop = AddHost("LAPTOP-1");
        var package = await AddPackage();
        await Save(package, name: "GOOD");
        await Save(package, name: "BAD");
        var good = _db.Printers.Single(p => p.Name == "GOOD").Id;
        var bad = _db.Printers.Single(p => p.Name == "BAD").Id;

        await Report(laptop, new PrinterResultInput(good, "Installed", "created"), new PrinterResultInput(bad, "Failed", "driver did not install"));
        laptop.Reregister("LAPTOP-1", "Windows 11 Pro", "198.51.100.20");
        await _db.SaveChangesAsync();

        var served = await Fetch(laptop);

        Assert.Equal(["GOOD"], served.Printers.Select(p => p.Name));
        Assert.Null(served.DefaultPrinter);
    }

    [Fact]
    public async Task AReport_IsTrustedOnlyForPrintersServedToThatPc()
    {
        var pc = AddHost("PC-1", ip: "198.51.100.9");
        var package = await AddPackage();
        await Save(package);
        var printer = _db.Printers.Single().Id;

        await Report(pc, new PrinterResultInput(printer, "Installed", "claimed"));

        Assert.Empty(_db.HostPrinterStates);
        Assert.Empty((await Fetch(pc)).Printers);
    }

    [Fact]
    public async Task TakingAPcOffTheList_EndsKeepingIt()
    {
        var pc = AddHost("PC-1", ip: "198.51.100.9");
        var package = await AddPackage();
        await Save(package, active: false, hosts: ["PC-1"]);
        var id = _db.Printers.Single().Id;
        await Report(pc, new PrinterResultInput(id, "Installed", "created"));

        await Save(package, active: false, hosts: [], id: id);

        Assert.Empty((await Fetch(pc)).Printers);
        Assert.Empty(_db.HostPrinterStates);
    }

    [Fact]
    public async Task TheScreenCountsWhereEachPrinterHasGot()
    {
        var one = AddHost("PC-1");
        AddHost("PC-2");
        var three = AddHost("PC-3");
        var package = await AddPackage();
        await Save(package);
        var id = _db.Printers.Single().Id;
        await Report(one, new PrinterResultInput(id, "Installed", null));
        await Report(three, new PrinterResultInput(id, "Failed", "port"));

        var row = (await new GetPrintersQueryHandler(Printers, Hosts).Handle(new GetPrintersQuery(), default)).Printers.Single();

        Assert.Equal((3, 1, 1), (row.AppliesTo, row.Installed, row.Failed));
        Assert.Equal(1, (await new GetPrintersQueryHandler(Printers, Hosts).Handle(new GetPrintersQuery(), default)).DriverPackages.Single().UsedBy);
    }

    [Fact]
    public async Task ADriverPackage_IsStoredUnderItsHash_AndMustBeAZip_AndUnique()
    {
        var package = await AddPackage(content: "abc");

        byte[] bytes = [0x50, 0x4B, 0x03, 0x04, .. Encoding.UTF8.GetBytes("abc")];
        Assert.Equal(Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), package.Sha256);
        Assert.True(_storage.Files.ContainsKey($"{PrinterDriverStorage.Directory}/{package.Sha256}.zip"));

        var handler = new AddPrinterDriverPackageCommandHandler(Printers, _storage, _db, _sender.Object);
        await Assert.ThrowsAsync<DomainException>(() => handler.Handle(
            new AddPrinterDriverPackageCommand("not-a-zip.zip", new MemoryStream("MZ......"u8.ToArray()), "admin"), default));
        await Assert.ThrowsAsync<ConflictException>(() => handler.Handle(
            new AddPrinterDriverPackageCommand("copy.zip", Zip("abc"), "admin"), default));
    }

    [Fact]
    public async Task APackageInUse_CannotBeDeleted_AndAnUnusedOneTakesItsFileWithIt()
    {
        var used = await AddPackage("used.zip", "one");
        var spare = await AddPackage("spare.zip", "two");
        await Save(used);
        var handler = new DeletePrinterDriverPackageCommandHandler(Printers, _storage, _db, _sender.Object);

        await Assert.ThrowsAsync<ConflictException>(() => handler.Handle(new DeletePrinterDriverPackageCommand(used.Id), default));
        await handler.Handle(new DeletePrinterDriverPackageCommand(spare.Id), default);

        Assert.Equal(["used.zip"], _db.PrinterDriverPackages.Select(p => p.FileName));
        Assert.False(_storage.Files.ContainsKey($"{PrinterDriverStorage.Directory}/{spare.Sha256}.zip"));
    }

    private const string NinjaConfig = """
        {
          "version": "1.0",
          "printers": [
            { "subnet": "192.0.2", "office": "Example North", "printer_name": "NTH-COPIER", "printer_ip": "192.0.2.200",
              "driver_name": "Example PCL6 Driver", "driver_family": "Canon", "driver_package": "drivers/example-pcl6.zip",
              "default_color": "Grayscale", "default_duplex": "TwoSidedLongEdge", "default_paper": "A4", "secure_print": true,
              "replaces": ["NTH-OLD"] },
            { "subnet": "198.51.100", "office": "Example South", "printer_name": "STH-COPIER", "printer_ip": "198.51.100.200",
              "driver_name": "Other Driver", "driver_family": "Ricoh", "driver_package": "drivers/not-uploaded.zip" },
            { "subnet": "203.0.113", "office": "Example West", "printer_name": "WST-COPIER", "printer_ip": null,
              "driver_name": "Example PCL6 Driver", "driver_package": "drivers/example-pcl6.zip" }
          ],
          "unknown_subnet_printers": [
            { "office": "Example East", "printer_name": "EST-ACCOUNTS", "printer_ip": "192.0.2.201",
              "driver_name": "Example PCL6 Driver", "driver_package": "drivers/example-pcl6.zip", "default_color": "Color" }
          ]
        }
        """;

    private Task<PrinterImportDto> Import(bool dryRun, params string[] hosts) =>
        new ImportPrintersCommandHandler(Printers, Hosts, _signing.Object, _db)
            .Handle(new ImportPrintersCommand(NinjaConfig, hosts, dryRun, "admin"), default);

    [Fact]
    public async Task TheNinjaImport_DryRunSavesNothing_AndSaysWhyEachSkippedRowWasSkipped()
    {
        await AddPackage();

        var result = await Import(dryRun: true);

        Assert.Empty(_db.Printers);
        Assert.Null(result.Rows.Single(r => r.Name == "NTH-COPIER").Skipped);
        Assert.Null(result.Rows.Single(r => r.Name == "EST-ACCOUNTS").Skipped);
        Assert.Contains("not-uploaded.zip", result.Rows.Single(r => r.Name == "STH-COPIER").Skipped);
        Assert.Contains("printer_ip", result.Rows.Single(r => r.Name == "WST-COPIER").Skipped);
    }

    [Fact]
    public async Task TheNinjaImport_ArrivesWithNetworksOff_ReachingOnlyTheNamedTestPc()
    {
        var office = AddHost("OFFICE-PC", ip: "192.0.2.77");
        var test = AddHost("TEST-PC", ip: "198.51.100.77");
        await AddPackage();

        await Import(dryRun: false, "TEST-PC");

        var north = _db.Printers.Single(p => p.Name == "NTH-COPIER");
        Assert.Equal(["192.0.2.0/24"], north.Networks);
        Assert.False(north.NetworksActive);
        Assert.Equal((false, PrinterSecurePrint.Canon, "A4"), (north.Color, north.SecurePrint, north.Paper));
        Assert.Equal(["NTH-OLD"], north.Replaces);
        Assert.NotNull(north.Signature);

        var east = _db.Printers.Single(p => p.Name == "EST-ACCOUNTS");
        Assert.Empty(east.Networks);
        Assert.True(east.Color);

        Assert.Empty((await Fetch(office)).Printers);
        Assert.Equal(["EST-ACCOUNTS", "NTH-COPIER"], (await Fetch(test)).Printers.Select(p => p.Name));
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
}
