using Kintsugi.Application.UpgradePaths;

namespace Kintsugi.Tests.Application.UpgradePaths;

public class ScriptPackedPayloadCheckTests
{
    private static readonly string LongWord = new('A', 120);

    [Fact]
    public void Base64PlusGZipStream_IsRefused()
    {
        var script = """
            $bytes = [Convert]::FromBase64String($blob)
            $ms = New-Object IO.MemoryStream(,$bytes)
            $gz = New-Object IO.Compression.GZipStream($ms, [IO.Compression.CompressionMode]::Decompress)
            """;

        Assert.Equal(ScriptPackedPayloadCheck.Reason, ScriptPackedPayloadCheck.Analyze(script, ScriptLanguage.PowerShell));
    }

    [Theory]
    [InlineData("DeflateStream")]
    [InlineData("System.IO.Compression.ZipFile")]
    public void Base64PlusOtherCompression_IsRefused(string compression)
    {
        var script = $"$b = [Convert]::FromBase64String($x)\n$c = {compression}\n";

        Assert.NotNull(ScriptPackedPayloadCheck.Analyze(script, ScriptLanguage.PowerShell));
    }

    [Theory]
    [InlineData("-EncodedCommand")]
    [InlineData("-enc")]
    [InlineData("-ec")]
    [InlineData("-e")]
    public void AnEncodedCommandWithALongWord_IsRefused(string option)
    {
        var script = $"powershell.exe -NoProfile {option} {LongWord}\n";

        Assert.Equal(ScriptPackedPayloadCheck.Reason, ScriptPackedPayloadCheck.Analyze(script, ScriptLanguage.PowerShell));
    }

    [Fact]
    public void AnEncodedCommandWithAShortWord_Passes()
    {
        Assert.Null(ScriptPackedPayloadCheck.Analyze("powershell -enc SGVsbG8=\n", ScriptLanguage.PowerShell));
    }

    [Fact]
    public void ExecutionPolicyIsNotAnEncodedCommand()
    {
        Assert.Null(ScriptPackedPayloadCheck.Analyze($"powershell -ExecutionPolicy Bypass -File {LongWord}.ps1\n", ScriptLanguage.PowerShell));
    }

    [Fact]
    public void APlainScript_Passes()
    {
        Assert.Null(ScriptPackedPayloadCheck.Analyze("Write-Output 'hello'\nGet-ChildItem C:\\Temp\n", ScriptLanguage.PowerShell));
    }

    [Fact]
    public void Base64AloneWithNoCompression_Passes()
    {
        var script = "$cert = [Convert]::FromBase64String('MIIB')\n$x = New-Object Security.Cryptography.X509Certificates.X509Certificate2(,$cert)\n";

        Assert.Null(ScriptPackedPayloadCheck.Analyze(script, ScriptLanguage.PowerShell));
    }

    [Fact]
    public void PackedWordsInsideComments_Pass()
    {
        var script = $"# FromBase64String and GZipStream are not used here\n<# powershell -enc {LongWord} #>\nWrite-Output 'ok'\n";

        Assert.Null(ScriptPackedPayloadCheck.Analyze(script, ScriptLanguage.PowerShell));
    }

    [Fact]
    public void ABlankScript_Passes()
    {
        Assert.Null(ScriptPackedPayloadCheck.Analyze(null, ScriptLanguage.Bash));
        Assert.Null(ScriptPackedPayloadCheck.Analyze("  ", ScriptLanguage.PowerShell));
    }
}
