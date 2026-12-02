using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Infrastructure.Ai;

namespace Kintsugi.Tests.Infrastructure;

/// <summary>
/// <see cref="ClaudeAgentSdkClient"/> against a stand-in <c>claude</c> that prints a canned
/// <c>--output-format json</c> envelope, so the CLI's own <c>stop_reason</c> is what is under test.
/// </summary>
public sealed class ClaudeAgentSdkClientTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("kintsugi-claude-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private ClaudeAgentSdkClient ClientPrinting(string envelope)
    {
        var executable = Path.Combine(_directory, "claude");
        File.WriteAllText(Path.Combine(_directory, "envelope.json"), envelope);
        File.WriteAllText(executable, $"#!/bin/sh\ncat '{Path.Combine(_directory, "envelope.json")}'\n");
        File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["CLAUDE_CODE_EXECUTABLE"] = executable,
            ["CLAUDE_CONFIG_DIR"] = Path.Combine(_directory, "config"),
            ["CLAUDE_CODE_WORKING_DIRECTORY"] = Path.Combine(_directory, "workspace"),
        }).Build();
        return new ClaudeAgentSdkClient(configuration, NullLogger<ClaudeAgentSdkClient>.Instance);
    }

    // A "success" envelope over a cut-off answer: the CLI reports the last turn's max_tokens and nothing else does.
    [Fact]
    public async Task RunAsync_AnAnswerStoppedAtTheOutputLimit_IsAnError()
    {
        var client = ClientPrinting(
            """{"type":"result","subtype":"success","is_error":false,"result":"function Close-FirefoxProcess {\n    Write-O","stop_reason":"max_tokens"}""");

        var ex = await Assert.ThrowsAsync<ExternalServiceException>(() => client.RunAsync("write it", null, "token", CancellationToken.None));

        Assert.Contains("output limit", ex.Message);
    }

    [Fact]
    public async Task RunAsync_AFinishedAnswer_IsReturned()
    {
        var client = ClientPrinting("""{"type":"result","subtype":"success","is_error":false,"result":"Write-Output 1","stop_reason":"end_turn"}""");

        Assert.Equal("Write-Output 1", await client.RunAsync("write it", null, "token", CancellationToken.None));
    }
}
