using System.Net;
using System.Text;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Infrastructure.SnipeIt;

namespace Kintsugi.Tests.Infrastructure;

/// <summary>The Snipe-IT client against a scripted server (IP-1136): never a real Snipe. Paging, unescaping, pacing, 429s
/// and which failures are retried.</summary>
public class SnipeItClientTests
{
    private static readonly SnipeItConnection Connection = new("https://snipe.example.com/", "made-up-token");

    [Fact]
    public void ReadAsset_ReadsTheStatusLabelNameAndType()
    {
        using var doc = System.Text.Json.JsonDocument.Parse(
            """{"id":7,"serial":"S1","status_label":{"id":3,"name":"Retired - Awaiting Certificate","status_type":"archived","status_meta":"archived"}}""");

        var asset = SnipeItClient.ReadAsset(doc.RootElement)!;

        Assert.Equal(("Retired - Awaiting Certificate", "archived"), (asset.StatusName, asset.StatusType));
    }

    [Fact]
    public async Task ListArchivedAssets_AsksForTheArchivedStatus_WithPagingAfterTheQuery()
    {
        var script = new Script((_, _) => Json("""{"total":1,"rows":[{"id":9,"serial":"SN9","name":"Z","custom_fields":[]}]}"""));
        var (client, _, _) = Client(script);

        var assets = await client.ListArchivedAssetsAsync(Connection, CancellationToken.None);

        Assert.Single(assets);
        Assert.Equal("https://snipe.example.com/api/v1/hardware?status=Archived&limit=500&offset=0", script.Seen[0].Url);
    }

    private sealed class Script : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, int, HttpResponseMessage> _respond;

        public Script(Func<HttpRequestMessage, int, HttpResponseMessage> respond) => _respond = respond;

        public List<(HttpMethod Method, string Url, string? Auth, string? Body)> Seen { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Seen.Add((request.Method, request.RequestUri!.ToString(), request.Headers.Authorization?.ToString(), body));
            return _respond(request, Seen.Count);
        }
    }

    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static (SnipeItClient Client, HttpClient Http, List<TimeSpan> Waits) Client(Script script)
    {
        var waits = new List<TimeSpan>();
        var pacer = new SnipeItPacer(new FakeTimeProvider(), (wait, _) =>
        {
            waits.Add(wait);
            return Task.CompletedTask;
        });
        var http = new HttpClient(script);
        return (new SnipeItClient(http, pacer), http, waits);
    }

    [Fact]
    public async Task Assets_ArePagedWhole_Unescaped_AndKeyTheirCustomFieldsByColumn()
    {
        var script = new Script((request, _) => request.RequestUri!.Query.Contains("offset=0")
            ? Json("""
                {"total":2,"rows":[{"id":1,"serial":"SN1","name":"O&#039;Brien&#039;s PC","asset_tag":"T1","model":{"id":5,"name":"Model &amp; Co"},
                  "custom_fields":{"RAM":{"field":"_snipeit_memory_1","value":"16 GB"},"Owner":{"field":"_snipeit_owner_2","value":"&quot;x&quot;"}}}]}
                """)
            : Json("""{"total":2,"rows":[{"id":2,"serial":"SN2","name":"B","custom_fields":[]}]}"""));
        var (client, http, _) = Client(script);

        var assets = await client.ListAssetsAsync(Connection, CancellationToken.None);

        Assert.Equal(2, assets.Count);
        Assert.Equal("O'Brien's PC", assets[0].Name);
        Assert.Equal("Model & Co", assets[0].ModelName);
        Assert.Equal("\"x\"", assets[0].CustomFields["_snipeit_owner_2"]);
        Assert.Equal("16 GB", assets[0].CustomFields["_snipeit_memory_1"]);
        Assert.Empty(assets[1].CustomFields);
        Assert.Equal("https://snipe.example.com/api/v1/hardware?limit=500&offset=0", script.Seen[0].Url);
        Assert.Equal("https://snipe.example.com/api/v1/hardware?limit=500&offset=1", script.Seen[1].Url);
        // The token rides on each request, never on the shared client's default headers.
        Assert.All(script.Seen, s => Assert.Equal("Bearer made-up-token", s.Auth));
        Assert.Null(http.DefaultRequestHeaders.Authorization);
    }

    [Fact]
    public async Task AShortRead_OrAnErrorBody_FailsRatherThanReturningPart()
    {
        var shortRead = new Script((_, n) => n == 1
            ? Json("""{"total":3,"rows":[{"id":1,"serial":"A"}]}""")
            : Json("""{"total":3,"rows":[]}"""));
        var error = await Assert.ThrowsAsync<ExternalServiceException>(() => Client(shortRead).Client.ListAssetsAsync(Connection, CancellationToken.None));
        Assert.Contains("stopped at 1 of 3", error.Message);

        var errorBody = new Script((_, _) => Json("""{"status":"error","messages":"Unauthorized"}"""));
        await Assert.ThrowsAsync<ExternalServiceException>(() => Client(errorBody).Client.ListAssetsAsync(Connection, CancellationToken.None));
    }

    [Fact]
    public async Task A429_IsWaitedOut_ForItsRetryAfter_CappedAt75Seconds()
    {
        var script = new Script((_, n) =>
        {
            if (n == 1)
            {
                var limited = Json("{}", HttpStatusCode.TooManyRequests);
                limited.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(600));
                return limited;
            }

            return Json("""{"status":"success","payload":{"id":9}}""");
        });
        var (client, _, waits) = Client(script);

        // A write is retried on a 429: Snipe refused it before doing anything.
        await client.UpdateAssetAsync(Connection, 9, new Dictionary<string, object> { ["name"] = "PC-0001" }, CancellationToken.None);

        Assert.Equal(2, script.Seen.Count);
        Assert.Contains(TimeSpan.FromSeconds(75), waits);
        Assert.Equal(HttpMethod.Patch, script.Seen[1].Method);
        Assert.Equal("""{"name":"PC-0001"}""", script.Seen[1].Body);
    }

    [Fact]
    public async Task ATransportFailure_IsRetriedForAReadOnly_BecauseAWriteMayHaveLanded()
    {
        var reads = new Script((_, n) => n == 1
            ? throw new HttpRequestException("connection reset")
            : Json("""{"id":4,"serial":"A","name":"PC"}"""));
        Assert.Equal("PC", (await Client(reads).Client.GetAssetAsync(Connection, 4, CancellationToken.None)).Name);
        Assert.Equal(2, reads.Seen.Count);

        var writes = new Script((_, _) => throw new HttpRequestException("connection reset"));
        await Assert.ThrowsAsync<ExternalServiceException>(() =>
            Client(writes).Client.CreateAssetAsync(Connection, new Dictionary<string, object> { ["name"] = "PC" }, CancellationToken.None));
        Assert.Single(writes.Seen);
    }

    [Fact]
    public async Task AWriteSnipeRefusesWith200_IsAFailure_AndNoErrorCarriesTheToken()
    {
        var script = new Script((_, _) => Json("""{"status":"error","messages":{"asset_tag":["The asset tag has already been taken."]}}"""));
        var error = await Assert.ThrowsAsync<ExternalServiceException>(() =>
            Client(script).Client.CreateAssetAsync(Connection, new Dictionary<string, object> { ["name"] = "PC" }, CancellationToken.None));

        Assert.Contains("already been taken", error.Message);
        Assert.DoesNotContain("made-up-token", error.Message);

        var refused = new Script((_, _) => Json("{}", HttpStatusCode.Unauthorized));
        error = await Assert.ThrowsAsync<ExternalServiceException>(() => Client(refused).Client.GetAssetAsync(Connection, 1, CancellationToken.None));
        Assert.Contains("401", error.Message);
        Assert.DoesNotContain("made-up-token", error.Message);
    }

    [Fact]
    public async Task A429_HoldsBackEveryCaller_NotOnlyTheOneThatGotIt()
    {
        // The warranty lookup and the sync share one pacer; after a 429 the other must not keep sending into the ban.
        var time = new FakeTimeProvider();
        var waits = new List<TimeSpan>();
        var pacer = new SnipeItPacer(time, (wait, _) =>
        {
            waits.Add(wait);
            time.Advance(wait);
            return Task.CompletedTask;
        });
        var script = new Script((_, n) =>
        {
            if (n == 1)
            {
                var limited = Json("{}", HttpStatusCode.TooManyRequests);
                limited.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(40));
                return limited;
            }

            return Json("""{"id":4,"serial":"A","name":"PC"}""");
        });

        await new SnipeItClient(new HttpClient(script), pacer).GetAssetAsync(Connection, 4, CancellationToken.None);
        Assert.Contains(TimeSpan.FromSeconds(40), waits);

        // Another caller arriving during a fresh back-off waits for it too.
        waits.Clear();
        await pacer.DeferAsync(TimeSpan.FromSeconds(30), CancellationToken.None);
        await pacer.WaitTurnAsync(CancellationToken.None);
        Assert.Equal([TimeSpan.FromSeconds(30)], waits);
    }

    [Fact]
    public async Task ThePacer_SpacesRequestsAbout85AMinute()
    {
        var time = new FakeTimeProvider();
        var waits = new List<TimeSpan>();
        var pacer = new SnipeItPacer(time, (wait, _) =>
        {
            waits.Add(wait);
            time.Advance(wait);
            return Task.CompletedTask;
        });

        for (var i = 0; i < 4; i++)
        {
            await pacer.WaitTurnAsync(CancellationToken.None);
        }

        Assert.Equal(3, waits.Count);
        Assert.All(waits, w => Assert.Equal(TimeSpan.FromMinutes(1) / 85, w));
    }

    /// <summary>A clock that moves only when told.</summary>
    private sealed class FakeTimeProvider : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 10, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    [Fact]
    public async Task AnAsset_ReadsItsCategoryDefaultLocationAndWhatItIsCheckedOutTo()
    {
        // IP-1137: the monitor half needs all three. Made-up ids.
        var script = new Script((_, _) => Json("""
            {"total":2,"rows":[
              {"id":1,"serial":"M1","category":{"id":40,"name":"Monitors"},"rtd_location":{"id":71,"name":"Office A"},
               "assigned_to":{"id":71,"name":"Office A","type":"location"},"custom_fields":[]},
              {"id":2,"serial":"M2","category":{"id":40,"name":"Monitors"},"rtd_location":null,"assigned_to":null,"custom_fields":[]}]}
            """));
        var (client, _, _) = Client(script);

        var assets = await client.ListAssetsAsync(Connection, CancellationToken.None);

        Assert.Equal((40, 71), (assets[0].CategoryId, assets[0].RtdLocationId));
        Assert.Equal(new SnipeItAssignment("location", 71, "Office A"), assets[0].AssignedTo);
        Assert.Equal((40, (int?)null, (SnipeItAssignment?)null), (assets[1].CategoryId, assets[1].RtdLocationId, assets[1].AssignedTo));
    }

    [Fact]
    public async Task ACheckout_IsToALocation_AndAModelCarriesItsNumberOnlyWhenGiven()
    {
        var script = new Script((_, _) => Json("""{"status":"success","payload":{"id":9}}"""));
        var (client, _, _) = Client(script);

        await client.CheckoutToLocationAsync(Connection, 501, 71, CancellationToken.None);
        await client.CreateModelAsync(Connection, "View 27 27inch 2560x1440", 40, 7, 41, CancellationToken.None, "View 27");
        await client.CreateModelAsync(Connection, "PC model", 12, 7, 3, CancellationToken.None);

        Assert.Equal(HttpMethod.Post, script.Seen[0].Method);
        Assert.EndsWith("/api/v1/hardware/501/checkout", script.Seen[0].Url);
        Assert.Contains("\"checkout_to_type\":\"location\"", script.Seen[0].Body);
        Assert.Contains("\"assigned_location\":71", script.Seen[0].Body);
        Assert.Contains("\"model_number\":\"View 27\"", script.Seen[1].Body);
        Assert.DoesNotContain("model_number", script.Seen[2].Body);
    }

    [Fact]
    public async Task ACheckoutSnipeRefusesWith200_IsAFailure()
    {
        var script = new Script((_, _) => Json("""{"status":"error","messages":"That asset is not available for checkout!"}"""));
        var (client, _, _) = Client(script);

        var ex = await Assert.ThrowsAsync<ExternalServiceException>(() => client.CheckoutToLocationAsync(Connection, 501, 71, CancellationToken.None));

        Assert.Contains("not available for checkout", ex.Message);
    }
}
