using Kintsugi.Application.UpgradePaths;

namespace Kintsugi.Tests.Application.UpgradePaths;

/// <summary>
/// <see cref="ScriptSyntaxCheck"/>: the five tails are the last lines of the AI-drafted Windows scripts signed
/// on 2026-12-01 (htw-secops/kintsugi-approvals #41, #47, #49, #51 and #52), each cut off where the stored
/// text ended. The rest pin that a whole script is never refused, which matters more: a false positive
/// here blocks signing.
/// </summary>
public class ScriptSyntaxCheckTests
{
    public const string FirefoxTail =
        "function Get-InstalledFirefox {\n" +
        "    $best = $null\n" +
        "    foreach ($e in $entries) {\n" +
        "        $v = $null\n" +
        "        try { $v = ConvertTo-VersionObject $e.DisplayVersion } catch { $v = [version]'0.0' }\n" +
        "        if ($null -eq $best -or $v -gt $bestVer) {\n" +
        "            $best = $e\n" +
        "            $bestVer = $v\n" +
        "        }\n" +
        "    }\n" +
        "    return $best\n" +
        "}\n" +
        "\n" +
        "function Close-FirefoxProcess {\n" +
        "    $procs = @(Get-Process -Name 'firefox' -ErrorAction SilentlyContinue)\n" +
        "    if ($procs.Count -eq 0) { return }\n" +
        "    Write-O";

    public static TheoryData<string, string> TruncatedTails => new()
    {
        { "#41 Google Workspace Sync", "function Get-Prop {\n    $item = Get-ItemProperty -LiteralPath $Path\n    $prop = $item.PSObject.Properties[$Name]\n    if ($null -eq $prop) {" },
        { "#47 VC++ v14", "function Show-Usage {\n    Write-Output $script:UsageText\n    exit 2\n}\n\nif (-not $mode) {" },
        { "#49 Firefox", FirefoxTail },
        { "#51 Python", "function Get-DisplayNamePattern {\n    param([string]$Series)\n    if ($Series) { return '^Python ' + [regex" },
        { "#52 GCPW", "try {\n    if ($mode -eq 'update-version') {\n        [Console]::Out.WriteLine((" },
    };

    [Theory]
    [MemberData(nameof(TruncatedTails))]
    public async Task TheFiveSignedTruncatedScripts_AreRefused(string _, string script)
    {
        var problem = await ScriptSyntaxCheck.FindProblemAsync(script, ScriptLanguage.PowerShell, CancellationToken.None);

        Assert.NotNull(problem);
        Assert.Contains("cannot be saved or signed", problem);
    }

    [Fact]
    public void TheFirefoxTail_NamesTheBlockLeftOpen()
    {
        Assert.Equal("the '{' opened on line 14 is never closed", ScriptSyntaxCheck.PowerShellProblem(FirefoxTail));
    }

    [Theory]
    [InlineData("Write-Output '{ not code'")]
    [InlineData("Write-Output \"brace { in $($env:USERNAME) text\"")]
    [InlineData("Write-Output \"nested $(if ($x) { \"(\" } else { ')' }) ok\"")]
    [InlineData("Write-Output 'it''s'; Write-Output \"say \"\"{\"\" `\" done\"")]
    [InlineData("# a comment with { and ( and '\nWrite-Output 1")]
    [InlineData("<# block { comment ' #>\nWrite-Output 1")]
    [InlineData("$text = @'\n{ ( [ '\n'@\nWrite-Output $text")]
    [InlineData("$text = @\"\n{ ( [ $($x) '\n\"@\nWrite-Output $text")]
    [InlineData("$p = ${env:ProgramFiles(x86)}\nWrite-Output $p")]
    [InlineData("Get-ChildItem C:\\ `\n    -Recurse")]
    [InlineData("$i++\n$j--")]
    [InlineData("Write-Output foo#bar")]
    // Typographic quotes are quotes to PowerShell, which is why 'Don\u2019t' (single-quoted) would not parse.
    [InlineData("Write-Output \"Don\u2019t\" \u2018x\u2019")]
    [InlineData("[System.Collections.Generic.List[string]]::new() | Out-Null\n& $exe /S 2>&1")]
    public void WholePowerShell_IsAccepted(string script)
    {
        Assert.Null(ScriptSyntaxCheck.PowerShellProblem(script));
    }

    [Theory]
    [InlineData("Write-Output 'unclosed", "a string opened on line 1 is never closed")]
    [InlineData("Write-Output \"a $(Get-Date", "the '(' opened on line 1 is never closed")]
    [InlineData("$text = @'\nbody\n", "a here-string opened on line 1 is never closed")]
    [InlineData("<# never closed", "a block comment opened on line 1 is never closed")]
    [InlineData("Get-Process |", "the last statement ends with '|', so it carries on past the end of the script")]
    [InlineData("$list = 1,", "the last statement ends with ',', so it carries on past the end of the script")]
    [InlineData("$x =", "the last statement ends with '=', so it carries on past the end of the script")]
    [InlineData("Get-ChildItem `", "the last statement ends with '`', so it carries on past the end of the script")]
    [InlineData("if ($x) { )", "')' on line 1 does not close the '{' opened on line 1")]
    [InlineData("}", "'}' on line 1 closes nothing")]
    public void CutOrMalformedPowerShell_SaysWhat(string script, string expected)
    {
        Assert.Equal(expected, ScriptSyntaxCheck.PowerShellProblem(script));
    }

    [Fact]
    public async Task WholeBash_IsAccepted()
    {
        const string script = "#!/bin/bash\nset -euo pipefail\nif [ \"${1:-}\" = \"--update-version\" ]; then\n  cat <<EOF\n{ ( '\nEOF\nfi\n";

        Assert.Null(await ScriptSyntaxCheck.FindProblemAsync(script, ScriptLanguage.Bash, CancellationToken.None));
    }

    [Theory]
    [InlineData("#!/bin/bash\nif [ -n \"$x\" ]; then\n  echo hi\n")]
    [InlineData("#!/bin/bash\necho \"unclosed\n")]
    [InlineData("#!/bin/bash\ncurl -fsSL https://example.com |")]
    public async Task CutBash_IsRefused(string script)
    {
        var problem = await ScriptSyntaxCheck.FindProblemAsync(script, ScriptLanguage.Bash, CancellationToken.None);

        Assert.NotNull(problem);
        Assert.Contains("bash -n", problem);
    }

    // bash 4+ warns about it (the API image has 5.2); macOS's bash 3.2 says nothing, so there this proves nothing.
    [Fact]
    public async Task ABashHereDocumentCutBeforeItsDelimiter_IsRefused()
    {
        var version = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("bash", "-c \"echo ${BASH_VERSINFO[0]}\"") { RedirectStandardOutput = true })!;
        if (int.Parse((await version.StandardOutput.ReadToEndAsync()).Trim()) < 4)
        {
            return;
        }

        var problem = await ScriptSyntaxCheck.FindProblemAsync("#!/bin/bash\ncat <<EOF\nbody without its delimiter\n", ScriptLanguage.Bash, CancellationToken.None);

        Assert.NotNull(problem);
        Assert.Contains("end-of-file", problem);
    }

    public static TheoryData<string> ManagerNames => new()
    {
        PackageManagerCatalog.Homebrew, PackageManagerCatalog.AppStore, PackageManagerCatalog.Winget,
        PackageManagerCatalog.Chocolatey, PackageManagerCatalog.Flatpak, PackageManagerCatalog.Snap,
    };

    // The server writes these itself and signs them on Upgrade Scripts, so refusing one would stop a whole manager.
    [Theory]
    [MemberData(nameof(ManagerNames))]
    public async Task EveryServerWrittenScript_IsAccepted(string manager)
    {
        Assert.True(PackageManagerCatalog.TryGet(manager, out var recognized));

        Assert.Null(await ScriptSyntaxCheck.FindProblemAsync(recognized.BuildScript(), recognized.Language, CancellationToken.None));
    }

    // Reviewed, signed scripts that run on the fleet today: the widest sample of real AI-drafted text there is.
    [Fact]
    public async Task EveryApprovedScriptInTheRepository_IsAccepted()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Kintsugi.sln")))
        {
            directory = directory.Parent;
        }

        var scripts = Directory.GetFiles(Path.Combine(directory!.FullName, "approved-scripts"), "*.*", SearchOption.AllDirectories)
            .Where(path => path.EndsWith(".ps1", StringComparison.Ordinal) || path.EndsWith(".sh", StringComparison.Ordinal))
            .ToList();
        Assert.NotEmpty(scripts);

        foreach (var path in scripts)
        {
            var language = path.EndsWith(".ps1", StringComparison.Ordinal) ? ScriptLanguage.PowerShell : ScriptLanguage.Bash;
            var problem = await ScriptSyntaxCheck.FindProblemAsync(await File.ReadAllTextAsync(path), language, CancellationToken.None);
            Assert.True(problem is null, $"{path}: {problem}");
        }
    }
}
