using System.Net;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;
using Kintsugi.Domain.Exceptions;

namespace Kintsugi.Tests.Domain;

public class PrinterTests
{
    private const string Sha = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    private static readonly PrinterDriverPackage Package = PrinterDriverPackage.Create("example-pcl6.zip", Sha, 1024, "admin");

    private static Printer Make(
        string name = "OFFICE-COPIER", string address = "192.0.2.10", string driver = "Example PCL6 Driver", string paper = "A4",
        IEnumerable<string>? replaces = null, IEnumerable<string>? networks = null, bool active = true) =>
        Printer.Create(name, address, Package, driver, false, PrinterDuplex.TwoSidedLongEdge, paper, PrinterSecurePrint.Canon,
            replaces ?? [], "Example office", networks ?? ["192.0.2.0/24"], active, [], "admin");

    /// <summary>
    /// The text every Windows agent rebuilds before it trusts a printer. <c>printers.rs</c>'s
    /// <c>the_signed_text_is_the_servers</c> asserts these exact bytes: change one side alone and every agent refuses every
    /// printer.
    /// </summary>
    [Fact]
    public void TheSignedTextIsFixed()
    {
        var printer = Make(replaces: ["OLD-B", "OLD-A"]);

        Assert.Equal(
            "kintsugi-printer-v1\nOFFICE-COPIER\n192.0.2.10\nExample PCL6 Driver\n" + Sha + "\ngrayscale\nTwoSidedLongEdge\nA4\nCanon\nOLD-A,OLD-B",
            printer.CanonicalText(Sha));
    }

    private const string Ticket =
        "<psf:PrintTicket xmlns:psf=\"http://schemas.microsoft.com/windows/2003/08/printing/printschemaframework\" version=\"1\"/>";

    /// <summary>
    /// The text the print defaults' signature covers. <c>printers.rs</c>'s <c>the_defaults_text_is_the_servers</c> asserts
    /// the same bytes, the ticket's SHA-256 included.
    /// </summary>
    [Fact]
    public void TheSignedDefaultsTextIsFixed()
    {
        var printer = Make();
        Assert.Null(printer.PrintDefaultsCanonicalText());

        printer.SetPrintDefaults(Ticket);

        Assert.Equal(
            "kintsugi-printer-defaults-v1\nOFFICE-COPIER\nExample PCL6 Driver\na03476d109f6336490b53dfd335e3ca8c88d3040f3fa820f3590716006e76bf3",
            printer.PrintDefaultsCanonicalText());
    }

    [Fact]
    public void PrintDefaults_AreAPrintTicket_StoredWithoutTheBomPowerShellLeaves()
    {
        Assert.Equal(Ticket, Printer.NormalisePrintDefaults("﻿" + Ticket + "\r\n"));
        Assert.Null(Printer.NormalisePrintDefaults("  "));
        Assert.Null(Printer.NormalisePrintDefaults(null));

        foreach (var bad in new[]
                 {
                     "not xml",
                     "<PrintTicket/>",
                     "<psf:PrintCapabilities xmlns:psf=\"http://schemas.microsoft.com/windows/2003/08/printing/printschemaframework\"/>",
                     "<!DOCTYPE x [<!ENTITY e \"boom\">]>" + Ticket,
                     Ticket + "<second/>",
                     Ticket.Replace("/>", ">" + new string(' ', Printer.MaxPrintDefaultsLength) + "</psf:PrintTicket>"),
                 })
        {
            Assert.Throws<DomainException>(() => Printer.NormalisePrintDefaults(bad));
        }
    }

    [Fact]
    public void Renaming_RemovesTheOldQueue()
    {
        var printer = Make();

        printer.Update("OFFICE-COPIER-2", "192.0.2.10", Package, "Example PCL6 Driver", false, PrinterDuplex.TwoSidedLongEdge, "A4",
            PrinterSecurePrint.None, [], null, ["192.0.2.0/24"], true, [], "admin");

        Assert.Equal(["OFFICE-COPIER"], printer.Replaces);
    }

    [Theory]
    [InlineData("bad\\name", "192.0.2.10", "Driver", "A4")]
    [InlineData("comma,name", "192.0.2.10", "Driver", "A4")]
    [InlineData("NAME", "192.0.2.10; calc", "Driver", "A4")]
    [InlineData("NAME", "192.0.2.10", "Driver\"; calc", "A4")]
    [InlineData("NAME", "192.0.2.10", "Driver", "Tabloid")]
    public void ValuesTheAgentsScriptCouldMisreadAreRefused(string name, string address, string driver, string paper)
    {
        Assert.Throws<DomainException>(() => Make(name, address, driver, paper));
    }

    [Fact]
    public void APrinterCannotReplaceItself()
    {
        Assert.Throws<DomainException>(() => Make(replaces: ["office-copier"]));
    }

    [Theory]
    [InlineData("192.0.2", "192.0.2.0/24")]
    [InlineData("192.0.2.7", "192.0.2.7/32")]
    [InlineData(" 198.51.100.0/23 ", "198.51.100.0/23")]
    public void NetworksAreStoredAsCidrs(string typed, string stored)
    {
        Assert.Equal(stored, Printer.NormaliseNetwork(typed));
    }

    [Theory]
    [InlineData("192.0.2.7/24")]
    [InlineData("not-a-network")]
    [InlineData("2001:db8::/32")]
    public void ANetworkThatIsNotAnIpv4BaseAddressIsRefused(string typed)
    {
        Assert.Throws<DomainException>(() => Printer.NormaliseNetwork(typed));
    }

    [Fact]
    public void NetworksMatchOnlyWhileActive_AndSayHowSpecifically()
    {
        var active = Make(networks: ["192.0.2.0/24", "192.0.2.0/26"]);
        var inactive = Make(networks: ["192.0.2.0/24"], active: false);

        Assert.Equal(26, active.NetworkMatch(IPAddress.Parse("192.0.2.5")));
        Assert.Equal(24, active.NetworkMatch(IPAddress.Parse("192.0.2.200")));
        Assert.Null(active.NetworkMatch(IPAddress.Parse("198.51.100.5")));
        Assert.Null(inactive.NetworkMatch(IPAddress.Parse("192.0.2.5")));
    }

    [Fact]
    public void AStateRemembersThatThePrinterWasOnceInstalled()
    {
        var state = HostPrinterState.Record(Guid.NewGuid(), Guid.NewGuid(), PrinterInstallState.Installed, "created", DateTimeOffset.UtcNow);

        state.Update(PrinterInstallState.Failed, new string('x', 5000), DateTimeOffset.UtcNow);

        Assert.True(state.EverInstalled);
        Assert.Equal(HostPrinterState.MaxDetailLength, state.Detail!.Length);
    }
}
