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

    private static JsonDocument Serialise(CreateHostResult result)
    {
        var options = new ServiceCollection().AddControllers().Services.BuildServiceProvider()
            .GetRequiredService<IOptions<JsonOptions>>().Value.JsonSerializerOptions;
        return JsonDocument.Parse(JsonSerializer.Serialize(result, options));
    }
}
