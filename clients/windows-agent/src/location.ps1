# =============================================================================
# One location reading for Kintsugi's Windows agent, run by the service as SYSTEM (see location.rs).
# Windows' own Geolocator at high accuracy, the way an app asks for it. It reads, and changes nothing: the lfsvc
# service and the "turn off location" policies are put right by location.rs before this runs, never from here.
#
# Prints one JSON line, and nothing else:
#   status          ok | deviceLocationOff | serviceDisabled | accessDenied | noFix | error
#   latitude, longitude, accuracyMetres, source, capturedUtc    only with status ok
#   detail          a short reason, never a coordinate
# Kept ASCII: Windows PowerShell 5.1 reads a file without a BOM in the ANSI code page.
# =============================================================================
$ErrorActionPreference = 'Stop'

function Finish($status, $detail) {
    $o = [ordered]@{ status = $status; detail = $detail }
    [Console]::Out.WriteLine((ConvertTo-Json -InputObject $o -Compress))
    exit 0
}

function Short($problem) {
    $text = "$problem" -replace '\s+', ' '
    if ($text.Length -gt 200) { $text = $text.Substring(0, 200) }
    return $text.Trim()
}

# Which machine-wide policy, if any, switches location off: named in the detail when the reading fails.
function PolicyNote {
    try {
        $key = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\LocationAndSensors'
        $names = @()
        foreach ($name in 'DisableLocation', 'DisableWindowsLocationProvider') {
            $v = (Get-ItemProperty -Path $key -Name $name -ErrorAction SilentlyContinue).$name
            if ($v -eq 1) { $names += $name }
        }
        if ($names.Count -gt 0) { return 'policy ' + ($names -join ', ') }
    } catch { }
    return ''
}

try {
    $service = Get-Service -Name lfsvc -ErrorAction SilentlyContinue
    if ($service -and $service.StartType -eq 'Disabled') { Finish 'serviceDisabled' 'the Geolocation service (lfsvc) is disabled' }

    Add-Type -AssemblyName System.Runtime.WindowsRuntime
    $asTask = ([System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object {
        $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1'
    })[0]
    function Await($operation, $type, $milliseconds) {
        $task = $asTask.MakeGenericMethod($type).Invoke($null, @($operation))
        if (-not $task.Wait($milliseconds)) { return $null }
        return $task.Result
    }
    [void][Windows.Devices.Geolocation.Geolocator, Windows.Devices.Geolocation, ContentType = WindowsRuntime]
    [void][Windows.Devices.Geolocation.Geoposition, Windows.Devices.Geolocation, ContentType = WindowsRuntime]
    [void][Windows.Devices.Geolocation.GeolocationAccessStatus, Windows.Devices.Geolocation, ContentType = WindowsRuntime]

    $access = Await ([Windows.Devices.Geolocation.Geolocator]::RequestAccessAsync()) ([Windows.Devices.Geolocation.GeolocationAccessStatus]) 10000
    $note = PolicyNote
    if ($access -eq [Windows.Devices.Geolocation.GeolocationAccessStatus]::Denied) {
        # The device switch is the one thing Geolocator reports as its own status, so tell the two apart.
        $probe = New-Object Windows.Devices.Geolocation.Geolocator
        if ($probe.LocationStatus -eq [Windows.Devices.Geolocation.PositionStatus]::Disabled) {
            Finish 'deviceLocationOff' (Short ("Windows location is switched off. $note"))
        }
        Finish 'accessDenied' (Short ("Windows refused location access. $note"))
    }

    $locator = New-Object Windows.Devices.Geolocation.Geolocator
    $locator.DesiredAccuracy = [Windows.Devices.Geolocation.PositionAccuracy]::High
    $position = $null
    try {
        $operation = $locator.GetGeopositionAsync([TimeSpan]::Zero, [TimeSpan]::FromSeconds(30))
        $position = Await $operation ([Windows.Devices.Geolocation.Geoposition]) 35000
    } catch {
        if ($locator.LocationStatus -eq [Windows.Devices.Geolocation.PositionStatus]::Disabled) {
            Finish 'deviceLocationOff' (Short ("Windows location is switched off. $note"))
        }
        if ($_.Exception.InnerException -is [System.UnauthorizedAccessException] -or $_.Exception -is [System.UnauthorizedAccessException]) {
            Finish 'accessDenied' (Short ("Windows refused location access. $note"))
        }
        Finish 'noFix' (Short ("no position: $($_.Exception.Message) $note"))
    }
    if ($null -eq $position) {
        if ($locator.LocationStatus -eq [Windows.Devices.Geolocation.PositionStatus]::Disabled) {
            Finish 'deviceLocationOff' (Short ("Windows location is switched off. $note"))
        }
        Finish 'noFix' (Short ("no position within the time allowed. $note"))
    }

    $coordinate = $position.Coordinate
    $source = switch ($coordinate.PositionSource.ToString()) {
        'Satellite' { 'satellite' }
        'WiFi' { 'wifi' }
        'Cellular' { 'cellular' }
        'IPAddress' { 'ipAddress' }
        default { 'unknown' }
    }
    $o = [ordered]@{
        status         = 'ok'
        latitude       = [double]$coordinate.Point.Position.Latitude
        longitude      = [double]$coordinate.Point.Position.Longitude
        accuracyMetres = [double]$coordinate.Accuracy
        source         = $source
        capturedUtc    = $coordinate.Timestamp.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", [Globalization.CultureInfo]::InvariantCulture)
        detail         = ''
    }
    [Console]::Out.WriteLine((ConvertTo-Json -InputObject $o -Compress))
} catch {
    Finish 'error' (Short $_.Exception.Message)
}
