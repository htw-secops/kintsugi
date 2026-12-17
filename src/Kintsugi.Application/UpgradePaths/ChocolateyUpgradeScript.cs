namespace Kintsugi.Application.UpgradePaths;

/// <summary>
/// The fixed --appName/--appId/--update-version/--update/--install/--uninstall script for everything Chocolatey manages,
/// Chocolatey itself included — the second recognized Windows package manager alongside
/// <see cref="WingetUpgradeScript"/>. Never AI-generated.
/// </summary>
/// <remarks>
/// <para>
/// <c>--update-version</c> queries the Chocolatey Community Repository's OData v2 feed, which is a
/// plain HTTPS GET with no key and no rate limit worth designing around, so it runs happily on the
/// (Linux) API server under <c>pwsh</c>; <c>--update</c> shells out to <c>choco</c> on the managed
/// Windows host. Chocolatey addresses a package by its package id, which is what the Windows agent
/// reports as a Chocolatey entry's <c>applicationIdentifier</c> — so, as with every other
/// server-written script, the id is read from <c>--appId</c> at runtime rather than baked in,
/// keeping <see cref="Build"/>'s output byte-identical across every package.
/// </para>
/// <para>
/// Like <see cref="SnapUpgradeScript"/>, this is one text for Chocolatey's own row and every package
/// it manages with no branch between them, and for the same reason: <c>chocolatey</c> is itself an
/// ordinary package on the same feed, and the
/// Windows agent reports Chocolatey's own row with that id (<c>system_info::scan_chocolatey</c>), so
/// <c>choco upgrade chocolatey</c> is the same operation as <c>choco upgrade firefox</c> with a
/// different <c>--appId</c>. The manager's row and every package it manages therefore share one
/// script and one signature — which is what the Applications screen relies on when it shows the
/// manager's script once on behalf of the packages nested under it (see
/// <see cref="HomebrewUpgradeScript"/>). This script used to hard-code the id for the manager's row;
/// it no longer needs to.
/// </para>
/// </remarks>
public static class ChocolateyUpgradeScript
{
    /// <summary>Chocolatey requires elevation for anything that writes to its install root. The
    /// Windows agent runs <c>--update</c> from its SYSTEM service rather than the per-user tray
    /// process for exactly this reason — see <c>clients/windows-agent/src/queue.rs</c>.</summary>
    public static string Build()
    {
        return $$"""
            #Requires -Version 5.1
            Set-StrictMode -Version Latest
            $ErrorActionPreference = 'Stop'

            {{PowerShellUpgradeScript.ArgumentParsing}}

            function Get-LatestVersion {
                param([string] $PackageId)
                # OData v2 (the NuGet protocol Chocolatey's community feed speaks): filtering on
                # IsLatestVersion asks the feed itself which release is current, rather than pulling
                # every version down and sorting them here.
                #
                # tolower(Id), not Id: the feed's `eq` is case-sensitive, and a package's canonical
                # id is often capitalised while what gets reported and passed around here is not.
                # Comparing raw returned an empty feed for exactly those packages -- which, under
                # Set-StrictMode, surfaced as a confusing "property 'entry' cannot be found".
                $encodedId = [uri]::EscapeDataString($PackageId.ToLowerInvariant())
                $uri = "https://community.chocolatey.org/api/v2/Packages()?`$filter=tolower(Id) eq '$encodedId' and IsLatestVersion"
                $response = Invoke-WebRequest -Uri $uri -Headers @{ 'User-Agent' = 'kintsugi-agent' } -ErrorAction Stop

                # Walked as child nodes rather than via $xml.feed.entry: under Set-StrictMode,
                # reading a property that isn't there at all (an empty feed) throws instead of
                # returning $null, which turns "no such package" into an unrelated-looking error.
                $xml = [xml] $response.Content
                $entries = @($xml.feed.ChildNodes | Where-Object { $_.LocalName -eq 'entry' })
                if ($entries.Count -eq 0) { throw "no published version found for $PackageId" }

                $version = $entries[0].properties.Version
                if (-not $version) { throw "the feed returned no version for $PackageId" }
                return [string] $version
            }

            if ($Mode -eq 'update-version') {
                try {
                    $version = Get-LatestVersion -PackageId $AppId
                } catch {
                    [Console]::Error.WriteLine("could not determine the latest version: $_")
                    exit 1
                }
                [Console]::Out.WriteLine($version)
                exit 0
            }

            # Every other mode runs on the managed Windows host itself, where choco actually exists.
            if (-not (Get-Command choco -ErrorAction SilentlyContinue)) {
                [Console]::Error.WriteLine('chocolatey is not installed')
                exit 1
            }

            # --install / --uninstall: idempotent. Whether the package is there is read from its folder
            # under Chocolatey's lib directory rather than from `choco list`, whose meaning changed
            # between Chocolatey 1 (the remote feed) and 2 (local packages only).
            $chocoRoot = if ($env:ChocolateyInstall) { $env:ChocolateyInstall } else { Join-Path $env:ProgramData 'Chocolatey' }
            if ($Mode -eq 'install' -or $Mode -eq 'uninstall') {
                $installed = Test-Path -LiteralPath (Join-Path (Join-Path $chocoRoot 'lib') $AppId) -PathType Container
                if (($Mode -eq 'install' -and $installed) -or ($Mode -eq 'uninstall' -and -not $installed)) {
                    [Console]::Out.WriteLine("$AppId is already in the wanted state; nothing to do")
                    exit 0
                }
                if ($Mode -eq 'install') {
                    choco install $AppId -y --no-progress --limit-output
                } else {
                    choco uninstall $AppId -y --no-progress --limit-output
                }
                $code = $LASTEXITCODE
                if ($code -eq 0 -or $code -eq 1641 -or $code -eq 3010) {
                    exit 0
                }
                [Console]::Error.WriteLine("choco $Mode exited with $code")
                exit 1
            }

            # A version's leading numbers, or null when it has none: "1.2.3-beta" is 1.2.3, "8" is 8.0.
            function ConvertTo-ComparableVersion {
                param([string] $Text)
                $m = [regex]::Match($Text, '^\s*v?(\d+(\.\d+){0,3})')
                if (-not $m.Success) { return $null }
                $t = $m.Groups[1].Value
                if ($t -notmatch '\.') { $t = "$t.0" }
                $v = $null
                if ([version]::TryParse($t, [ref] $v)) { return $v }
                return $null
            }

            # -y accepts the prompts choco would otherwise block on forever unattended;
            # --no-progress keeps a download's progress redraws out of the captured log.
            # What choco printed is kept and echoed (stdout only: under 'Stop', Windows PowerShell 5.1 turns a
            # redirected stderr line into a terminating error), so a failure can say why, not only the code.
            $output = @(& choco upgrade $AppId -y --no-progress --limit-output)
            $code = $LASTEXITCODE
            foreach ($line in $output) { [Console]::Out.WriteLine([string] $line) }
            # 0 = upgraded (or already current - choco reports that as success), 1641/3010 = the
            # package's own installer asked for a reboot, which is not a failure of the upgrade.
            if ($code -ne 0 -and $code -ne 1641 -and $code -ne 3010) {
                foreach ($line in @($output | Select-Object -Last 8)) { [Console]::Error.WriteLine([string] $line) }
                [Console]::Error.WriteLine("choco upgrade exited with $code")
                exit 1
            }

            # An exit 0 is not proof: a pinned package, or one whose installer did nothing, also exits 0 and
            # stays behind, and the row would then read Update Available for ever with no failure to explain
            # it. So the installed version (from the package's own .nuspec, not `choco list`, whose meaning
            # changed between Chocolatey 1 and 2) is read and compared with the feed's. Either one that cannot
            # be read proves nothing, so it never turns a success into a failure.
            try {
                [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
                $nuspec = Join-Path (Join-Path (Join-Path $chocoRoot 'lib') $AppId) "$AppId.nuspec"
                $installedText = ''
                if (Test-Path -LiteralPath $nuspec -PathType Leaf) { $installedText = [string] ([xml] (Get-Content -LiteralPath $nuspec -Raw)).package.metadata.version }
                $installedVersion = ConvertTo-ComparableVersion $installedText
                $latestVersion = ConvertTo-ComparableVersion (Get-LatestVersion -PackageId $AppId)
            } catch {
                $installedVersion = $null
                $latestVersion = $null
            }
            if ($null -ne $installedVersion -and $null -ne $latestVersion -and $installedVersion -lt $latestVersion) {
                foreach ($line in @($output | Select-Object -Last 8)) { [Console]::Error.WriteLine([string] $line) }
                [Console]::Error.WriteLine("choco upgrade exited with $code but $AppId is at $installedText and the feed's latest is $latestVersion (a pinned package, or an installer that changed nothing)")
                exit 1
            }
            exit 0
            """;
    }
}
