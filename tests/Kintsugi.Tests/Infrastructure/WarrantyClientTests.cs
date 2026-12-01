using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Infrastructure.Warranties;

namespace Kintsugi.Tests.Infrastructure;

/// <summary>
/// HP's and Microsoft's clients against a scripted HTTP handler. The response shapes are the ones GLPI's and
/// NN.HpWarranty's HP code and Microsoft's own sample read; neither vendor has been called from here yet.
/// </summary>
public class WarrantyClientTests
{
    private sealed class Script : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, string?, (HttpStatusCode Status, string Body)> _respond;

        public Script(Func<HttpRequestMessage, string?, (HttpStatusCode, string)> respond) => _respond = respond;

        public List<(HttpMethod Method, string Url, string? Auth, string? Body, string? SubscriptionKey)> Seen { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Seen.Add((request.Method, request.RequestUri!.ToString(), request.Headers.Authorization?.ToString(), body,
                request.Headers.TryGetValues("Ocp-Apim-Subscription-Key", out var key) ? key.Single() : null));
            var (status, text) = _respond(request, body);
            return new HttpResponseMessage(status) { Content = new StringContent(text, Encoding.UTF8, "application/json") };
        }
    }

    private const string HpResults = """
        [{"product":{"serialNumber":"5CD5428414"},"offers":[
          {"serviceObligationTypeCode":"W","serviceObligationLineItemEndDate":"2026-10-14","offerDescription":"Base"},
          {"serviceObligationTypeCode":"C","serviceObligationLineItemEndDate":"2028-10-14","offerDescription":"Care Pack"},
          {"serviceObligationTypeCode":"W"}]}]
        """;

    private static HpWarrantyClient Hp(Script script) =>
        new(new HttpClient(script), NullLogger<HpWarrantyClient>.Instance) { PollInterval = TimeSpan.Zero };

    [Fact]
    public async Task Hp_TokenThenOneJobPerSerial_PolledToCompletion_GivesTheLatestOfferEnd()
    {
        var polls = 0;
        var script = new Script((request, _) => request.RequestUri!.AbsolutePath switch
        {
            "/oauth/v1/token" => (HttpStatusCode.OK, """{"access_token":"tok","expires_in":3600}"""),
            "/productwarranty/v2/jobs" => (HttpStatusCode.OK, """{"jobId":"0b6c6f2e-1f7b-4a39-9f0e-111111111111"}"""),
            "/productwarranty/v2/jobs/0b6c6f2e-1f7b-4a39-9f0e-111111111111" =>
                (HttpStatusCode.OK, ++polls < 2 ? """{"status":"IN_PROGRESS"}""" : """{"status":"COMPLETED"}"""),
            "/productwarranty/v2/jobs/0b6c6f2e-1f7b-4a39-9f0e-111111111111/results" => (HttpStatusCode.OK, HpResults),
            var other => throw new InvalidOperationException(other),
        });

        var answers = await Hp(script).LookUpAsync("id", "secret", ["5CD5428414"], CancellationToken.None);

        Assert.Equal(new DateTimeOffset(2028, 10, 14, 0, 0, 0, TimeSpan.Zero), answers["5CD5428414"]);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("id:secret")), script.Seen[0].Auth);
        Assert.Equal("grant_type=client_credentials", script.Seen[0].Body);
        Assert.Equal("""[{"sn":"5CD5428414"}]""", script.Seen[1].Body);
        Assert.All(script.Seen.Skip(1), s => Assert.Equal("Bearer tok", s.Auth));
    }

    [Fact]
    public void Hp_NoDatedOffer_MeansHpDoesNotKnowTheSerial()
    {
        Assert.Null(HpWarrantyClient.LatestEndDate(JsonDocument.Parse("""[{"offers":[]}]""").RootElement));
        Assert.Null(HpWarrantyClient.LatestEndDate(JsonDocument.Parse("""[{"status":"not found"}]""").RootElement));
    }

    [Fact]
    public async Task Hp_AFailedJob_LeavesTheSerialOut_SoItIsAskedAgain()
    {
        var script = new Script((request, _) => request.RequestUri!.AbsolutePath switch
        {
            "/oauth/v1/token" => (HttpStatusCode.OK, """{"access_token":"tok"}"""),
            "/productwarranty/v2/jobs" => (HttpStatusCode.OK, """{"jobId":"job-1"}"""),
            _ => (HttpStatusCode.OK, """{"status":"FAILED"}"""),
        });

        Assert.Empty(await Hp(script).LookUpAsync("id", "secret", ["5CD5428414"], CancellationToken.None));
    }

    [Fact]
    public async Task Hp_RefusedCredentials_AreAnExternalServiceException_WithoutTheSecret()
    {
        var script = new Script((_, _) => (HttpStatusCode.Unauthorized, "{}"));

        var ex = await Assert.ThrowsAsync<ExternalServiceException>(() =>
            Hp(script).LookUpAsync("id", "s3cret-value", ["X"], CancellationToken.None));
        Assert.Contains("401", ex.Message);
        Assert.DoesNotContain("s3cret-value", ex.Message);
    }

    private static readonly SurfaceCredentials Credentials = new("contoso.onmicrosoft.com", "app-id", "app-secret", "sub-key");

    [Fact]
    public async Task Surface_EntraToken_SubscriptionKey_ThenTheCsvDownloadedWithNeither()
    {
        var script = new Script((request, _) => request.RequestUri!.Host switch
        {
            "login.microsoftonline.com" => (HttpStatusCode.OK, """{"access_token":"entra-token"}"""),
            "surface.ams.microsoft.com" => (HttpStatusCode.OK, """{"downloadUrl":"https://exports.example.net/w.csv?sig=x","expiresOn":"2026-12-02T00:00:00Z"}"""),
            "exports.example.net" => (HttpStatusCode.OK, "Serial number,Warranty end date\n012345678901,2027-01-31\n"),
            var other => throw new InvalidOperationException(other),
        });

        var export = await new SurfaceWarrantyClient(new HttpClient(script)).ExportAsync(Credentials, CancellationToken.None);

        Assert.Equal(new DateTimeOffset(2027, 1, 31, 0, 0, 0, TimeSpan.Zero), export!["012345678901"]);
        Assert.Equal("https://login.microsoftonline.com/contoso.onmicrosoft.com/oauth2/v2.0/token", script.Seen[0].Url);
        Assert.Contains("scope=76bd8628-ca60-441c-9d83-06503cbfd9c5%2F.default", script.Seen[0].Body);
        Assert.Equal(("Bearer entra-token", "sub-key"), (script.Seen[1].Auth, script.Seen[1].SubscriptionKey));
        Assert.Equal((null, null), (script.Seen[2].Auth, script.Seen[2].SubscriptionKey));
    }

    [Fact]
    public async Task Surface_404_MeansNoExportYet()
    {
        var script = new Script((request, _) => request.RequestUri!.Host == "login.microsoftonline.com"
            ? (HttpStatusCode.OK, """{"access_token":"t"}""")
            : (HttpStatusCode.NotFound, "{}"));

        Assert.Null(await new SurfaceWarrantyClient(new HttpClient(script)).ExportAsync(Credentials, CancellationToken.None));
    }

    [Fact]
    public void Surface_ParseExport_FindsTheColumnsByName_AndKeepsEachSerialsLatestEnd()
    {
        const string csv = "﻿Device name,\"Serial number\",Model,Coverage type,Extended date,Start date,End date\n"
            + "LAPTOP-1,012345678901,Surface Laptop 7,Limited warranty,2030-01-01,2025-01-01,2026-01-01\n"
            + "LAPTOP-1,012345678901,Surface Laptop 7,\"Extended Hardware Service, 3 years\",,2025-01-01,2028-01-01\n"
            + "laptop-2,ab0000000002,Surface Pro 11,Limited warranty,,2025-02-01,not a date\n";

        var parsed = SurfaceWarrantyClient.ParseExport(csv);

        // "Extended date" is not an end date column, so its 2030 is ignored.
        Assert.Equal(new DateTimeOffset(2028, 1, 1, 0, 0, 0, TimeSpan.Zero), parsed["012345678901"]);
        Assert.False(parsed.ContainsKey("AB0000000002"));
    }

    [Fact]
    public void Surface_ParseExport_WithoutTheColumnsItNeeds_NamesTheColumnsItGot()
    {
        var ex = Assert.Throws<ExternalServiceException>(() => SurfaceWarrantyClient.ParseExport("Device,Model\nA,B\n"));
        Assert.Contains("Its columns: Device, Model", ex.Message);
    }
}
