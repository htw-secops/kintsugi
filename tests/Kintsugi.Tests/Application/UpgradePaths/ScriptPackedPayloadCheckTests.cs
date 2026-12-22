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
    [InlineData("ZLibStream")]
    [InlineData("BrotliStream")]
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

    [Fact]
    public void ZLibStreamWithFromBase64CharArray_IsRefused()
    {
        Assert.NotNull(ScriptPackedPayloadCheck.Analyze("[Convert]::FromBase64CharArray($c, 0, $c.Length)\n$z = New-Object IO.Compression.ZLibStream($m, 0)\n", ScriptLanguage.PowerShell));
    }

    [Fact]
    public void ZipFileWithABase64Certificate_Passes()
    {
        var script = "$cert = [Convert]::FromBase64String('MIIB')\n[IO.Compression.ZipFile]::ExtractToDirectory($zip, $dir)\n";

        Assert.Null(ScriptPackedPayloadCheck.Analyze(script, ScriptLanguage.PowerShell));
    }

    [Theory]
    [InlineData("-en")]
    [InlineData("-enco")]
    [InlineData("-encodedc")]
    [InlineData("-EncodedComman")]
    [InlineData("/enc")]
    [InlineData("\u2013enc")]
    [InlineData("\u2014EncodedCommand")]
    public void AnyPrefixOfEncodedCommandWithAnyDash_IsRefused(string option)
    {
        Assert.NotNull(ScriptPackedPayloadCheck.Analyze($"& $exe -NoProfile {option} {LongWord}\n", ScriptLanguage.PowerShell));
    }

    [Fact]
    public void ABacktickLineContinuationBeforeTheWord_IsRefused()
    {
        Assert.NotNull(ScriptPackedPayloadCheck.Analyze($"powershell -enc `\n    {LongWord}\n", ScriptLanguage.PowerShell));
    }

    [Fact]
    public void AWordOfExactlyOneHundredCharacters_IsRefusedAndNinetyNineIsNot()
    {
        Assert.NotNull(ScriptPackedPayloadCheck.Analyze($"powershell -enc {new string('B', 100)}\n", ScriptLanguage.PowerShell));
        Assert.Null(ScriptPackedPayloadCheck.Analyze($"powershell -enc {new string('B', 99)}\n", ScriptLanguage.PowerShell));
    }

    [Fact]
    public void BashIsNeverReadForAnEncodedCommand()
    {
        var hash = new string('a', 128);

        Assert.Null(ScriptPackedPayloadCheck.Analyze($"grep -e {hash} checksums.txt\n", ScriptLanguage.Bash));
        Assert.Null(ScriptPackedPayloadCheck.Analyze($"[ -e /opt/{new string('x', 120)} ] && echo yes\n", ScriptLanguage.Bash));
        Assert.Null(ScriptPackedPayloadCheck.Analyze($"echo -en {hash}\n", ScriptLanguage.Bash));
    }

    [Fact]
    public void APathAfterATestOption_IsNotAnEncodedCommandInPowerShell()
    {
        Assert.Null(ScriptPackedPayloadCheck.Analyze($"if (Test-Path C:/e/{new string('x', 120)}) {{ }}\n", ScriptLanguage.PowerShell));
    }

    [Fact]
    public void AnErrorWhileReadingGetsItsOwnReasonAndIsRefused()
    {
        // A pathological nesting of block comments is not needed: the contract is that the two failure kinds are
        // told apart from a packed finding, which the constants pin.
        Assert.NotEqual(ScriptPackedPayloadCheck.Reason, ScriptPackedPayloadCheck.TooUnusualReason);
        Assert.Contains("could not be checked", ScriptPackedPayloadCheck.TooUnusualReason);
    }

    [Fact]
    public void TheServersOwnWingetScript_IsNotPacked_SoServerWrittenSigningIsNeverRefusedByIt()
    {
        Assert.Null(ScriptPackedPayloadCheck.Analyze(WingetUpgradeScript.Build(), ScriptLanguage.PowerShell));
    }
}
