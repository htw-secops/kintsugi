using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Infrastructure.Ai.Engine;

namespace Kintsugi.Infrastructure.Vulnerabilities;

/// <summary>Send a refresh hint after a commit. Host identifiers and findings stay on the authenticated feed.</summary>
public sealed class KevRefreshPublisher(
    IConfiguration configuration, IHttpClientFactory clients, GoogleCloudAccessTokenProvider tokens) : IKevRefreshPublisher
{
    public async Task PublishAsync(DateTimeOffset syncedAt, CancellationToken cancellationToken)
    {
        var topic = configuration["KINTSUGI_KEV_TOPIC"]?.Trim();
        if (string.IsNullOrEmpty(topic)) return;
        if (!Regex.IsMatch(topic, @"\Aprojects/[a-z0-9-]+/topics/[A-Za-z][A-Za-z0-9._~-]{2,254}\z"))
            throw new InvalidOperationException("Expected a Pub/Sub topic name of projects/.../topics/...");

        var data = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(new
        {
            type = "kintsugi.kev.refreshed.v1",
            synced_at = syncedAt.ToUniversalTime(),
        }));
        using var client = clients.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(8);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"https://pubsub.googleapis.com/v1/{topic}:publish");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await tokens.GetAsync(cancellationToken));
        request.Content = JsonContent.Create(new { messages = new[] { new { data } } });
        using var result = await client.SendAsync(request, cancellationToken);
        result.EnsureSuccessStatusCode();
    }
}
