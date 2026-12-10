using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Kintsugi.Application.Hosts;
using Kintsugi.Application.Hosts.Commands.CreateHost;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Tests.WebApi;

/// <summary>
/// The check-in answer as an agent receives it, serialised with the options the controller really uses
/// (<c>AddControllers()</c> with no <c>AddJsonOptions</c>, as in Program.cs). Every agent's RegisterHostResponse reads
/// <c>removalRequested</c> at the top level and defaults it to false, so the server's half is all that is checked here:
/// for its first three months it was only inside <c>host</c>, and no agent ever uninstalled itself.
/// </summary>
public class CheckInAnswerShapeTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RemovalRequested_IsAtTheTopLevel_WhereEveryAgentReadsIt(bool removed)
    {
        var host = new Host("host-1", "SERIAL-1");
        if (removed)
        {
            host.RequestRemoval();
        }

        using var json = Serialise(new CreateHostResult(HostDto.FromEntity(host), WasCreated: false, SuggestedCheckInMinute: null));

        Assert.Equal(removed, json.RootElement.GetProperty("removalRequested").GetBoolean());
    }

    // Each agent's RegisterHostResponse reads `agentApiBaseUrl` at the top level and follows it (api_address::follow),
    // and treats an absent or null one as "stay where you are" (IP-1110).
    [Theory]
    [InlineData("https://patch.example.test")]
    [InlineData(null)]
    public void AgentApiBaseUrl_IsAtTheTopLevel_WhereEveryAgentReadsIt(string? address)
    {
        var result = new CreateHostResult(HostDto.FromEntity(new Host("host-1", "SERIAL-1")), WasCreated: false, SuggestedCheckInMinute: null)
        {
            AgentApiBaseUrl = address,
        };

        using var json = Serialise(result);

        Assert.Equal(address, json.RootElement.GetProperty("agentApiBaseUrl").GetString());
    }

    // The Windows agent's CheckInHost reads `host.windowsNoLongerServiced` (service.rs), and only then may feature_repair.rs
    // upgrade the PC from Kintsugi's ISO (IP-1125). A renamed or moved field reads as false there, silently.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WindowsNoLongerServiced_IsOnTheHost_WhereTheWindowsAgentReadsIt(bool unserviced)
    {
        var dto = HostDto.FromEntity(new Host("host-1", "SERIAL-1")) with { WindowsNoLongerServiced = unserviced };

        using var json = Serialise(new CreateHostResult(dto, WasCreated: false, SuggestedCheckInMinute: null));

        Assert.Equal(unserviced, json.RootElement.GetProperty("host").GetProperty("windowsNoLongerServiced").GetBoolean());
    }

    // IP-1130: a server hears its mode by name and whether it may patch now at the top level, as `serverPatching`, beside
    // `restartPolicy`; the agents read it there from IP-1131. An end-user device gets null.
    [Fact]
    public void ServerPatching_IsAtTheTopLevel_ModeByName()
    {
        var result = new CreateHostResult(HostDto.FromEntity(new Host("srv-1", "SERIAL-1")), WasCreated: false, SuggestedCheckInMinute: null)
        {
            ServerPatching = new ServerPatchingDto(Kintsugi.Domain.Enums.ServerPatchMode.Window, PatchNow: true),
        };

        using var json = Serialise(result);
        var answer = json.RootElement.GetProperty("serverPatching");

        Assert.Equal("Window", answer.GetProperty("mode").GetString());
        Assert.True(answer.GetProperty("patchNow").GetBoolean());
    }

    [Fact]
    public void ServerPatching_IsNull_ForAnEndUserDevice()
    {
        using var json = Serialise(new CreateHostResult(HostDto.FromEntity(new Host("pc-1", "SERIAL-1")), WasCreated: false, SuggestedCheckInMinute: null));

        Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty("serverPatching").ValueKind);
    }

    // The admin UI reads these from HostDto in host_mapper.dart: the mode by name, the window's day by name and start as HH:mm.
    [Fact]
    public void TheHostDto_CarriesTheModeAndWindow_ByName()
    {
        var host = new Host("srv-1", "SERIAL-1");
        host.RecordRole(isServer: true);
        host.SetPatchMode(Kintsugi.Domain.Enums.ServerPatchMode.Window, new ServerPatchWindow(DayOfWeek.Sunday, new TimeOnly(22, 0), 2, "Australia/Sydney"));

        using var json = Serialise(new CreateHostResult(HostDto.FromEntity(host), WasCreated: false, SuggestedCheckInMinute: null));
        var dto = json.RootElement.GetProperty("host");

        Assert.Equal("Window", dto.GetProperty("patchMode").GetString());
        Assert.Equal("Sunday", dto.GetProperty("patchWindow").GetProperty("day").GetString());
        Assert.Equal("22:00", dto.GetProperty("patchWindow").GetProperty("start").GetString());
        Assert.Equal(2, dto.GetProperty("patchWindow").GetProperty("hours").GetInt32());
        Assert.Equal("Australia/Sydney", dto.GetProperty("patchWindow").GetProperty("timeZone").GetString());
        Assert.False(dto.GetProperty("patchRunPending").GetBoolean());
    }

    private static JsonDocument Serialise(CreateHostResult result)
    {
        var options = new ServiceCollection().AddControllers().Services.BuildServiceProvider()
            .GetRequiredService<IOptions<JsonOptions>>().Value.JsonSerializerOptions;
        return JsonDocument.Parse(JsonSerializer.Serialize(result, options));
    }
}
