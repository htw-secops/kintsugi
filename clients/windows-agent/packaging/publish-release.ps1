<#
.SYNOPSIS
    Builds the release binary, bundles it with everything a brand-new install needs, and publishes
    that one bundle to the server.

.DESCRIPTION
    The counterpart to the macOS agent's packaging/publish-release.sh, and it does the same double
    duty: a human downloads the bundle from the Clients page for a fresh install, and an
    already-enrolled agent's own auto-update check downloads the very same file and just extracts
    the "kintsugi-agent.exe" entry out of it, ignoring the rest (see self_update.rs's extraction) -
    so there's only ever one artifact to build and publish, not two.

    The archive is a .tar.gz rather than a .zip, and that is load-bearing in two places: the server
    rewrites the archive's config.toml entry on every download (see AgentPackageArchiveRewriter,
    which reads gzip-tar specifically), and tar.exe has shipped in Windows since 10 1803 so
    extracting one needs nothing installed. Its top-level entry names matter too - self_update.rs
    looks for "kintsugi-agent.exe" by name.

    The bundled config.toml's enrollment_token is left blank on purpose: the server substitutes
    whatever AGENT_ENROLLMENT_TOKEN currently is on every download by a signed-in administrator,
    not just once at publish time, so a token rotation never makes an already-published package
    stale.

    Publishing straight to a server (no -OutputDir) requires a signed-in administrator: POST
    /api/agent-packages carries [RequireAdminSession], so on a server with authentication enabled
    the curl call needs that session's cookie, passed through -CurlArgs (e.g. -CurlArgs
    '--cookie','.AspNetCore.Cookies=...'). The supported route is -OutputDir, a GitHub release, and
    the Clients screen's "Refresh clients", which needs no cookie here at all.

    The version published is this crate's own Cargo.toml version, which CI stamps before calling
    this. By hand, stamp it the same way first (`bash .github/scripts/agent-version.sh windows --write`
    from Git Bash, and do not commit the result), or the archive is named <major>.<minor>.0. Run from
    a plain (non-elevated) shell; unlike install.ps1 this never needs administrator rights, since
    it's talking to the server over the network rather than touching this machine.

.EXAMPLE
    .\publish-release.ps1

.EXAMPLE
    .\publish-release.ps1 -ApiBaseUrl 'https://kintsugi.example.com:8443' -ReleaseNotes 'Fixes the winget listing parser'

.EXAMPLE
    .\publish-release.ps1 -OutputDir dist

    CI has no route to anyone's server, so the two halves of this script are separable: -Binary
    packages an already-built binary instead of running cargo, and -OutputDir writes the tarball to
    a directory and stops before publishing. The tar invocation below stays the single owner of the
    archive's top-level entry names either way, because those names are what self_update.rs
    extracts by - reimplementing the tar call in a workflow file would let the two drift apart
    silently. See .github/workflows/release-clients.yml.
#>
[CmdletBinding()]
param(
    [string] $ApiBaseUrl = $(if ($env:AGENT_API_BASE_URL) { $env:AGENT_API_BASE_URL } else { 'https://kintsugi.example.com:8443' }),
    [string] $ReleaseNotes = '',
    [string] $Binary = '',
    [string] $OutputDir = '',
    # Extra arguments for the curl.exe publish call - an administrator's session cookie, since
    # POST /api/agent-packages requires one on a server with authentication enabled. Ignored with
    # -OutputDir, which never contacts a server.
    [string[]] $CurlArgs = @()
)

# Keep this file pure ASCII, for the reason install.ps1 spells out at this same point: Windows
# PowerShell 5.1 reads a BOM-less .ps1 as cp1252, and a UTF-8 em dash becomes a smart quote it
# treats as a string delimiter. CI runs this one under pwsh, which decodes UTF-8 correctly, so only
# a local 5.1 run would hit it - but the two scripts it packages are run by 5.1 for real, and
# holding all three to one rule is what keeps the rule visible. Enforced by
# tests/packaging_scripts.rs.

$ErrorActionPreference = 'Stop'

$ScriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$ProjectDir = Split-Path -Parent $ScriptDir

$versionLine = Select-String -LiteralPath (Join-Path $ProjectDir 'Cargo.toml') -Pattern '^version\s*=\s*"([^"]+)"' | Select-Object -First 1
if (-not $versionLine) {
    throw "Could not read the version from $ProjectDir\Cargo.toml"
}
$Version = $versionLine.Matches[0].Groups[1].Value

if ($Binary) {
    Write-Host "Packaging kintsugi-agent v$Version from $Binary..."
    $BuiltBinary = $Binary
} else {
    Write-Host "Building kintsugi-agent v$Version (release)..."
    Push-Location $ProjectDir
    try {
        & cargo build --release
        if ($LASTEXITCODE -ne 0) { throw "cargo build failed with exit code $LASTEXITCODE" }
    } finally {
        Pop-Location
    }

    $BuiltBinary = Join-Path $ProjectDir 'target\release\kintsugi-agent.exe'
}
if (-not (Test-Path -LiteralPath $BuiltBinary)) {
    throw "Expected build output not found at $BuiltBinary"
}

$WorkDir = Join-Path ([System.IO.Path]::GetTempPath()) ("kintsugi-publish-" + [System.Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $WorkDir -Force | Out-Null

try {
    Copy-Item -LiteralPath $BuiltBinary -Destination (Join-Path $WorkDir 'kintsugi-agent.exe')
    foreach ($name in @('config.toml', 'install.ps1', 'uninstall.ps1')) {
        Copy-Item -LiteralPath (Join-Path $ScriptDir $name) -Destination (Join-Path $WorkDir $name)
    }

    $ArchiveName = "kintsugi-agent-windows-$Version.tar.gz"
    $ArchivePath = Join-Path $WorkDir $ArchiveName

    # -C plus bare filenames, not full source paths, so the archive's top-level entries are exactly
    # "kintsugi-agent.exe", "config.toml", and so on - what both install.ps1's own instructions and
    # self_update.rs's extraction expect, rather than being nested under a temp-directory path.
    & tar.exe -czf $ArchivePath -C $WorkDir kintsugi-agent.exe config.toml install.ps1 uninstall.ps1
    if ($LASTEXITCODE -ne 0) { throw "tar failed with exit code $LASTEXITCODE" }

    # -OutputDir stops here: the archive is the deliverable, and there is no server to send it to.
    # The finally block below wipes $WorkDir, so it has to be copied out before that happens.
    if ($OutputDir) {
        New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null
        $Destination = Join-Path $OutputDir $ArchiveName
        Copy-Item -LiteralPath $ArchivePath -Destination $Destination -Force
        Write-Host "Wrote $Destination"
        return
    }

    Write-Host "Publishing $ArchiveName to $ApiBaseUrl..."

    # curl.exe, not `Invoke-RestMethod -Form`: that parameter only exists in PowerShell 6.1 and
    # later, and this script has to run under the Windows PowerShell 5.1 that every Windows machine
    # actually ships with. curl.exe has shipped in Windows since 10 1803, so this needs nothing
    # installed either - and it makes the invocation byte-for-byte the macOS publish script's.
    #
    # The platform is "windows" - the agent-package namespace, which is deliberately separate from
    # PlatformBucket's upgrade-path buckets on the server. self_update.rs asks for this same string.
    $body = & curl.exe --silent --show-error --write-out '\n%{http_code}' @CurlArgs `
        -F 'platform=windows' `
        -F "version=$Version" `
        -F "releaseNotes=$ReleaseNotes" `
        -F "file=@$ArchivePath;filename=$ArchiveName" `
        ($ApiBaseUrl.TrimEnd('/') + '/api/agent-packages')
    if ($LASTEXITCODE -ne 0) { throw "curl failed with exit code $LASTEXITCODE" }

    $lines = @($body)
    $httpStatus = $lines[-1]
    $responseBody = ($lines[0..($lines.Count - 2)] -join "`n")
    if ($httpStatus -eq '401') {
        throw "Publish failed (HTTP 401): publishing requires a signed-in administrator. Pass the session cookie via -CurlArgs, or use -OutputDir and publish through a GitHub release and the Clients screen's `"Refresh clients`"."
    }
    if ($httpStatus -ne '200') {
        throw "Publish failed (HTTP $httpStatus): $responseBody"
    }

    Write-Host "Published: $responseBody"
} finally {
    Remove-Item -LiteralPath $WorkDir -Recurse -Force -ErrorAction SilentlyContinue
}
