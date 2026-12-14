using Kintsugi.Application.UpgradePaths;

namespace Kintsugi.Tests.Application.UpgradePaths;

/// <summary>
/// <see cref="WindowsPowerShellCompatibilityCheck"/>. The refused lines are taken from approved or proposed scripts that
/// could never update a PC under Windows PowerShell 5.1 (IP-1165); the accepted ones pin that what the prompt now asks
/// for, and text that only mentions a command, are not findings, since a false positive costs a repair pass.
/// </summary>
public class WindowsPowerShellCompatibilityCheckTests
{
    [Theory]
    [InlineData("$r = Invoke-WebRequest -Uri $url -MaximumRedirection 0 -SkipHttpErrorCheck -ErrorAction Stop", "-SkipHttpErrorCheck")]
    [InlineData("Invoke-RestMethod -Uri $u -SkipCertificateCheck", "-SkipCertificateCheck")]
    [InlineData("Invoke-RestMethod $u -ResponseHeadersVariable h -UseBasicParsing", "-ResponseHeadersVariable")]
    [InlineData("Invoke-WebRequest $u -UseBasicParsing -StatusCodeVariable code", "-StatusCodeVariable")]
    [InlineData("$data = $json | ConvertFrom-Json -AsHashtable", "ConvertFrom-Json -AsHashtable")]
    [InlineData("$items | ForEach-Object -Parallel { $_ }", "ForEach-Object -Parallel")]
    public void A_PowerShell_7_only_parameter_is_refused(string line, string name)
    {
        var problems = WindowsPowerShellCompatibilityCheck.FindProblems("Set-StrictMode -Version Latest\n" + line + "\n");

        var problem = Assert.Single(problems.Where(p => p.Contains(name, StringComparison.Ordinal)));
        Assert.StartsWith("Line 2:", problem);
    }

    [Fact]
    public void Invoke_WebRequest_without_UseBasicParsing_is_refused()
    {
        // PR #125's page fetch, which fails as SYSTEM on 5.1.
        const string script = "$resp = Invoke-WebRequest -Uri $Uri -UserAgent $script:UserAgent -TimeoutSec 60\n";

        var problem = Assert.Single(WindowsPowerShellCompatibilityCheck.FindProblems(script));
        Assert.Contains("-UseBasicParsing", problem, StringComparison.Ordinal);
    }

    [Fact]
    public void The_iwr_alias_is_checked_too()
    {
        Assert.Single(WindowsPowerShellCompatibilityCheck.FindProblems("iwr -Uri $u -OutFile $f\n"));
    }

    [Fact]
    public void UseBasicParsing_on_a_continuation_line_counts()
    {
        const string script =
            "Invoke-WebRequest -Uri $u `\n" +
            "    -OutFile $f `\n" +
            "    -UseBasicParsing\n";

        Assert.Empty(WindowsPowerShellCompatibilityCheck.FindProblems(script));
    }

    [Fact]
    public void A_splatted_call_is_accepted_when_the_script_sets_UseBasicParsing()
    {
        const string script =
            "$p = @{ Uri = $u; UseBasicParsing = $true }\n" +
            "Invoke-WebRequest @p\n";

        Assert.Empty(WindowsPowerShellCompatibilityCheck.FindProblems(script));
    }

    [Fact]
    public void A_splatted_call_is_refused_when_nothing_sets_UseBasicParsing()
    {
        const string script =
            "$p = @{ Uri = $u }\n" +
            "Invoke-WebRequest @p\n";

        Assert.Single(WindowsPowerShellCompatibilityCheck.FindProblems(script));
    }

    [Fact]
    public void Comments_and_messages_that_only_name_a_command_are_not_findings()
    {
        const string script =
            "# Invoke-WebRequest -Uri $u -SkipHttpErrorCheck is PowerShell 7 only\n" +
            "<#\n" +
            "   Invoke-WebRequest -Uri $u\n" +
            "#>\n" +
            "[Console]::Error.WriteLine('Invoke-WebRequest failed: ' + $_.Exception.Message)\n";

        Assert.Empty(WindowsPowerShellCompatibilityCheck.FindProblems(script));
    }

    [Fact]
    public void The_redirect_pattern_the_prompt_asks_for_passes()
    {
        const string script =
            "$request = [System.Net.HttpWebRequest]::Create('https://github.com/o/r/releases/latest')\n" +
            "$request.AllowAutoRedirect = $false\n" +
            "$request.Method = 'HEAD'\n" +
            "$response = $request.GetResponse()\n" +
            "try { $location = $response.Headers['Location'] } finally { $response.Dispose() }\n" +
            "$page = Invoke-WebRequest -Uri $location -UseBasicParsing\n" +
            "$groups = $list | Group-Object Name -AsHashTable\n";

        Assert.Empty(WindowsPowerShellCompatibilityCheck.FindProblems(script));
    }
}
