using Kintsugi.Infrastructure.ScriptApproval;

namespace Kintsugi.Tests.Infrastructure;

/// <summary>The archive download runs unattended in the 3-hour remediation check, so a stalled one has to end as a
/// reported failure, while a caller's own cancel (a shutdown) must stay a cancel.</summary>
public class GitHubScriptApprovalSourceClientTimeoutTests
{
    private sealed class NeverAnswers : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return new HttpResponseMessage();
        }
    }

    private static GitHubScriptApprovalSourceClient Client(TimeSpan timeout) =>
        new(new HttpClient(new NeverAnswers()), FakeGitHubSettings.Provider(), timeout);

    [Fact]
    public async Task A_stalled_download_is_reported_as_a_failure_not_a_cancel()
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Client(TimeSpan.FromMilliseconds(50)).GetCorpusAsync("abc123", CancellationToken.None));

        Assert.Contains("took longer than", ex.Message);
    }

    [Fact]
    public async Task A_cancel_from_the_caller_stays_a_cancel()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Client(TimeSpan.FromMinutes(5)).GetCorpusAsync("abc123", cts.Token));
    }
}
