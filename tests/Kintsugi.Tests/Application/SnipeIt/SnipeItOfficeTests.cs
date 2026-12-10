using System.Net;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.Hosts;
using Kintsugi.Application.Hosts.Commands.CreateHost;
using Kintsugi.Application.SnipeIt;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Exceptions;
using Kintsugi.Application.Hosts.Queries.GetHostById;
using Kintsugi.Infrastructure.Persistence.Repositories;
using Kintsugi.WebApi.Controllers;
using static Kintsugi.Tests.Application.Baselines.BaselineTestData;

namespace Kintsugi.Tests.Application.SnipeIt;

/// <summary>
/// Which office the server places a PC in for its monitors (IP-1137), the bulk paste of office networks, and the new
/// settings' rules. Documentation addresses and invented ids only: the repo is public.
/// </summary>
public class SnipeItOfficeTests
{
    private const string OfficeAddress = "203.0.113.10";

    private static SnipeItSettings Snipe(params SnipeItOfficeNetwork[] networks) => SnipeItSettings.Create(
        new SnipeItSettingsValues(null, null, false, true, false, null, null, null, null, null, null, null, OfficeNetworks: networks),
        SnipeItFacts.Keys);

    private static Host Pc(string? lan, string? publicAddress)
    {
        var host = new Host("PC-0001", "SERIAL0001", "Windows 11 Pro", lan);
        host.RecordPublicIpAddress(publicAddress);
        return host;
    }

    private static readonly SnipeItSettings Offices = Snipe(
        new SnipeItOfficeNetwork("192.0.2.0/24", 71, "Office A"),
        new SnipeItOfficeNetwork("192.0.2.128/25", 72),
        new SnipeItOfficeNetwork("198.51.100.0/24", 73));

    [Fact]
    public void AnEmptyOfficeAddressList_PutsNoPcInAnOffice()
    {
        // Printers read an empty list as "no check"; monitors must not.
        var empty = PrinterSettings.Create([]);
        Assert.True(empty.Admits("198.51.100.200"));

        foreach (var printers in new[] { empty, null })
        {
            var place = SnipeItOffice.Place(Pc("192.0.2.10", OfficeAddress), printers, Offices);
            Assert.Equal(SnipeItOfficeStatus.NoOfficeAddresses, place.Status);
            Assert.Null(place.LocationId);
        }
    }

    [Theory]
    [InlineData("198.51.100.200")]
    [InlineData(null)]
    [InlineData("not an address")]
    public void APcNotOnAnOfficeAddress_IsNotInAnOffice_WhateverItsLanAddress(string? publicAddress)
    {
        // A home router on an office's private range must not place the PC in that office.
        var place = SnipeItOffice.Place(Pc("192.0.2.10", publicAddress), PrinterSettings.Create([OfficeAddress]), Offices);

        Assert.Equal(SnipeItOfficeStatus.NotOnOfficeAddress, place.Status);
        Assert.Null(place.LocationId);
    }

    [Theory]
    [InlineData("192.0.2.10", 71, "192.0.2.0/24")]
    [InlineData("192.0.2.200", 72, "192.0.2.128/25")] // in both: the longer prefix wins
    [InlineData("198.51.100.7", 73, "198.51.100.0/24")]
    public void TheLongestMatchingNetwork_ChoosesTheOffice(string lan, int location, string network)
    {
        var place = SnipeItOffice.Place(Pc(lan, OfficeAddress), PrinterSettings.Create([OfficeAddress]), Offices);

        Assert.Equal(SnipeItOfficeStatus.InOffice, place.Status);
        Assert.Equal((location, network), (place.LocationId!.Value, place.Network!));
    }

    [Fact]
    public void TheLongestMatch_DoesNotDependOnTheOrderTheNetworksWereEntered()
    {
        var reversed = Snipe(new SnipeItOfficeNetwork("192.0.2.128/25", 72), new SnipeItOfficeNetwork("192.0.2.0/24", 71));

        Assert.Equal(72, SnipeItOffice.Place(Pc("192.0.2.200", OfficeAddress), PrinterSettings.Create([OfficeAddress]), reversed).LocationId);
    }

    [Theory]
    [InlineData("10.99.0.5")]
    [InlineData(null)]
    [InlineData("2001:db8::5")]
    public void AnOfficeAddressWithNoMatchingNetwork_IsNotPlaced(string? lan)
    {
        var place = SnipeItOffice.Place(Pc(lan, OfficeAddress), PrinterSettings.Create(["203.0.113.0/24"]), Offices);

        Assert.Equal(SnipeItOfficeStatus.NoMatchingNetwork, place.Status);
        Assert.Null(place.LocationId);
    }

    [Fact]
    public async Task ThePublicAddress_IsTakenFromTheConnection_NeverFromTheBody()
    {
        // The office decision trusts Host.PublicIpAddress because the agent cannot choose it: HostsController.Create
        // overwrites whatever the request body claimed with the connection's address (nginx's X-Forwarded-For).
        var sent = new List<CreateHostCommand>();
        var sender = new Mock<ISender>();
        sender.Setup(s => s.Send(It.IsAny<IRequest<CreateHostResult>>(), It.IsAny<CancellationToken>()))
            .Callback<IRequest<CreateHostResult>, CancellationToken>((c, _) => sent.Add((CreateHostCommand)c))
            .ReturnsAsync(new CreateHostResult(HostDto.FromEntity(Pc("192.0.2.10", null)), false, null));

        foreach (var (connection, expected) in new (IPAddress?, string?)[]
                 {
                     (IPAddress.Parse("198.51.100.7"), "198.51.100.7"),
                     (IPAddress.Parse("198.51.100.7").MapToIPv6(), "198.51.100.7"),
                     (null, null),
                 })
        {
            var http = new DefaultHttpContext();
            http.Connection.RemoteIpAddress = connection;
            var controller = new HostsController(sender.Object, Mock.Of<IAgentApiOptions>())
            {
                ControllerContext = new ControllerContext { HttpContext = http },
            };

            await controller.Create(new CreateHostCommand("PC-0001", "SERIAL0001") { PublicIpAddress = OfficeAddress }, CancellationToken.None);

            Assert.Equal(expected, sent[^1].PublicIpAddress);
        }
    }

    [Fact]
    public void ThePaste_ReadsEveryFormAndTheScriptsOwnTable()
    {
        const string paste = """
            # a comment line, then a blank one

            192.0.2.0/24 = 71
            198.51.100 = 73   # Office C
              "^203\.0\.113\." = 74  # Office D, as the script's hashtable wrote it
            192.0.2.200 = 75;
            """;

        var parsed = SnipeItOfficeNetworkParser.Parse(paste);

        Assert.Empty(parsed.Refused);
        Assert.Equal(
            new[]
            {
                new SnipeItOfficeNetwork("192.0.2.0/24", 71),
                new SnipeItOfficeNetwork("198.51.100.0/24", 73, "Office C"),
                new SnipeItOfficeNetwork("203.0.113.0/24", 74, "Office D, as the script's hashtable wrote it"),
                new SnipeItOfficeNetwork("192.0.2.200/32", 75),
            },
            parsed.Networks);
    }

    [Fact]
    public void ThePaste_RefusesEachBadLine_WithItsLineNumberAndReason()
    {
        const string paste = """
            $OfficeSubnets = @{
            192.0.2.0/24 = 71
            192.0.2.0/24 = 72
            192.0.2.5/24 = 73
            198.51.100.0/24 = zero
            198.51.100.0/24 = 0
            203.0.113.0/24
            10.1 = 5
            }
            """;

        var parsed = SnipeItOfficeNetworkParser.Parse(paste);

        Assert.Equal([new SnipeItOfficeNetwork("192.0.2.0/24", 71)], parsed.Networks);
        var refused = parsed.Refused.ToDictionary(r => r.LineNumber);
        Assert.Equal([1, 3, 4, 5, 6, 7, 8, 9], refused.Keys.Order());
        Assert.Contains("@{", refused[1].Reason);
        Assert.Contains("already on line 2", refused[3].Reason);
        Assert.Contains("first address", refused[4].Reason);
        Assert.Contains("'zero' is not a Snipe-IT location id", refused[5].Reason);
        Assert.Contains("above zero", refused[6].Reason);
        Assert.Contains("No '='", refused[7].Reason);
        Assert.Contains("not an IPv4 network", refused[8].Reason);
        Assert.Contains("No '='", refused[9].Reason);
        Assert.Equal("192.0.2.0/24 = 72", refused[3].Line);
    }

    [Fact]
    public void TheSettings_NormaliseAndSortTheNetworks_AndRefuseADuplicateOrABadLocation()
    {
        var settings = Snipe(new SnipeItOfficeNetwork("198.51.100.0/24", 73), new SnipeItOfficeNetwork(" 192.0.2 ", 71, " Office A "));
        Assert.Equal(
            [new SnipeItOfficeNetwork("192.0.2.0/24", 71, "Office A"), new SnipeItOfficeNetwork("198.51.100.0/24", 73)],
            settings.OfficeNetworks);

        Assert.Throws<DomainException>(() => Snipe(new SnipeItOfficeNetwork("192.0.2.0/24", 71), new SnipeItOfficeNetwork("192.0.2", 72)));
        Assert.Throws<DomainException>(() => Snipe(new SnipeItOfficeNetwork("192.0.2.0/24", 0)));
        Assert.Throws<DomainException>(() => Snipe(new SnipeItOfficeNetwork("192.0.2.7/24", 71)));
        // IPAddress.Parse reads "10.1" as 10.0.0.1; an office network written that way is a typo, not a /32.
        Assert.Throws<DomainException>(() => Snipe(new SnipeItOfficeNetwork("10.1", 71)));
    }

    [Theory]
    [InlineData("MON", true)]
    [InlineData("M0N_1.a-b", true)]
    [InlineData("-MON", false)]
    [InlineData("MON TAG", false)]
    [InlineData("MON/1", false)]
    public void TheMonitorTagPrefix_IsAPlainWord(string prefix, bool allowed)
    {
        SnipeItSettings Make() => SnipeItSettings.Create(
            new SnipeItSettingsValues(null, null, false, true, false, null, null, null, null, null, null, null, MonitorTagPrefix: prefix),
            SnipeItFacts.Keys);

        if (allowed)
        {
            Assert.Equal(prefix, Make().MonitorTagPrefix);
        }
        else
        {
            Assert.Throws<DomainException>(Make);
        }
    }

    [Fact]
    public void TheMonitorUserField_MustBeACustomField_AndMonitorsNeedAllFourSettings()
    {
        Assert.Throws<DomainException>(() => SnipeItSettings.Create(
            new SnipeItSettingsValues(null, null, false, true, false, null, null, null, null, null, null, null, MonitorUserColumn: "assigned_to"),
            SnipeItFacts.Keys));

        var partial = SnipeItSettings.Create(
            new SnipeItSettingsValues(null, null, false, true, false, null, null, null, null, null, null, null, 40, 41, 42), SnipeItFacts.Keys);
        Assert.False(partial.MonitorsConfigured);
        var whole = SnipeItSettings.Create(
            new SnipeItSettingsValues(null, null, false, true, false, null, null, null, null, null, null, null, 40, 41, 42, "MON"), SnipeItFacts.Keys);
        Assert.True(whole.MonitorsConfigured);
    }

    [Fact]
    public async Task TheHostPage_GetsThePlacement_ForAWindowsPc_OnceSnipeItIsSaved()
    {
        await using var context = Context();
        var pc = Pc("192.0.2.200", OfficeAddress);
        var mac = new Host("MAC-0001", "SERIAL0002", "macOS 15.1", "192.0.2.10");
        mac.RecordPublicIpAddress(OfficeAddress);
        context.Hosts.AddRange(pc, mac);
        await context.SaveChangesAsync();
        var handler = new GetHostByIdQueryHandler(new HostRepository(context), Mock.Of<IAssetRecordRepository>(), new PrinterRepository(context),
            new SnipeItSettingsRepository(context));

        Assert.Null((await handler.Handle(new GetHostByIdQuery(pc.Id), CancellationToken.None))!.Office);

        context.SnipeItSettings.Add(Offices);
        context.PrinterSettings.Add(PrinterSettings.Create([OfficeAddress]));
        await context.SaveChangesAsync();

        var office = (await handler.Handle(new GetHostByIdQuery(pc.Id), CancellationToken.None))!.Office!;
        Assert.Equal((SnipeItOfficeStatus.InOffice, 72), (office.Status, office.LocationId!.Value));
        Assert.Null((await handler.Handle(new GetHostByIdQuery(mac.Id), CancellationToken.None))!.Office);
    }
}
