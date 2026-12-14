using Kintsugi.Application.UpgradePaths;

namespace Kintsugi.Tests.Application.UpgradePaths;

public class StrictModePropertyCheckTests
{
    // The helper from the Visual C++ v14 (x86) script that failed after a successful install (IP-1169).
    private const string UncheckedRegValue = """
        Set-StrictMode -Version Latest
        function Get-RegValue {
            param($Props, [string]$Name)
            $p = $Props.PSObject.Properties[$Name]
            if ($null -ne $p -and $null -ne $p.Value) { return [string]$p.Value }
            return ''
        }
        """;

    [Fact]
    public void APropertiesReadOnAVariableNeverCheckedForNull_IsAFinding()
    {
        var problems = StrictModePropertyCheck.FindProblems(UncheckedRegValue);

        var problem = Assert.Single(problems);
        Assert.StartsWith("Line 4: $Props.PSObject.Properties is read, but $Props is never checked for $null.", problem);
        Assert.Contains("GetValue('Name')", problem);
    }

    [Theory]
    [InlineData("if ($null -eq $Props) { return '' }")]
    [InlineData("if ($Props -eq $null) { return '' }")]
    [InlineData("if (-not $Props) { return '' }")]
    [InlineData("if (!$Props) { return '' }")]
    [InlineData("if ($Props) { }")]
    public void ANullCheckAnywhereInTheScript_IsEnough(string check)
    {
        var script = UncheckedRegValue.Replace("$p = $Props", check + "\n    $p = $Props");

        Assert.Empty(StrictModePropertyCheck.FindProblems(script));
    }

    [Fact]
    public void AVariableIsReportedOnceHoweverOftenItIsRead()
    {
        var script = UncheckedRegValue + "\n$q = $Props.PSObject.Properties['Other']\n";

        Assert.Single(StrictModePropertyCheck.FindProblems(script));
    }

    [Fact]
    public void ThePipelineVariable_IsNotChecked()
    {
        Assert.Empty(StrictModePropertyCheck.FindProblems("$items | ForEach-Object { $_.PSObject.Properties['Name'] }"));
    }

    // The fallback from the Docker Desktop and DBeaver scripts that threw "The property 'Key' cannot be found".
    [Fact]
    public void ReadingHkcu_IsAFinding()
    {
        var problems = StrictModePropertyCheck.FindProblems(
            "$script:UserUninstallRoot = 'HKCU:\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Uninstall'\n");

        var problem = Assert.Single(problems);
        Assert.StartsWith("Line 1: HKCU: is read, but every mode except --update-version runs as SYSTEM", problem);
    }

    [Fact]
    public void HkeyUsersIsNotHkcu()
    {
        Assert.Empty(StrictModePropertyCheck.FindProblems("Get-ChildItem -LiteralPath 'Registry::HKEY_USERS'\n"));
    }

    [Fact]
    public void CommentsAreNotCode()
    {
        var script = """
            # Only HKLM is read; HKCU: as SYSTEM is SYSTEM's own hive.
            <#
              $Props.PSObject.Properties[$Name] used to throw here.
            #>
            Write-Output 'ok'
            """;

        Assert.Empty(StrictModePropertyCheck.FindProblems(script));
    }

    [Fact]
    public void CodeAfterACommentBlockOnTheSameLineIsRead()
    {
        var problems = StrictModePropertyCheck.FindProblems("<# note #> $v = 'HKCU:\\Software'\n");

        Assert.Single(problems);
    }
}
