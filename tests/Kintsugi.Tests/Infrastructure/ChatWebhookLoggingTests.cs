using System.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Infrastructure;
using Kintsugi.Infrastructure.Notifications;

namespace Kintsugi.Tests.Infrastructure;

/// <summary>A webhook address is a credential, and the framework's own HttpClient logging writes a request's address (its path, not
/// its query) to the log. The chat client must not be logged, or every post prints the address.</summary>
public class ChatWebhookLoggingTests
{
    private sealed class Capture : ILoggerProvider, ILogger
    {
        public List<string> Lines { get; } = new();
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Add(formatter(state, exception));
        public void Dispose()
        {
        }
    }

    private sealed class Ok : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
    }

    [Fact]
    public async Task APost_NeverWritesTheWebhookAddressToTheLog()
    {
        var capture = new Capture();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Database"] = "Host=localhost;Database=x;Username=x;Password=x" })
            .Build();
        var services = new ServiceCollection();
        services.AddLogging(b => b.AddProvider(capture));
        services.AddInfrastructure(configuration);
        // The real handler is replaced so nothing leaves the machine; the logging handlers the factory adds are the thing under test.
        services.AddHttpClient<IChatWebhookClient, ChatWebhookClient>().ConfigurePrimaryHttpMessageHandler(() => new Ok());

        await using var provider = services.BuildServiceProvider();
        await provider.GetRequiredService<IChatWebhookClient>()
            .PostAsync("https://hooks.example.com/services/T0SECRET/B0SECRET/xyzSECRET", "hello", CancellationToken.None);

        Assert.DoesNotContain(capture.Lines, l => l.Contains("SECRET"));
    }
}
