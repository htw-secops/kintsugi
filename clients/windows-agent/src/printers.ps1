# =============================================================================
# Kintsugi's office printers for Windows, run by the agent's service as SYSTEM (see printers.rs).
# Ported from steps 6 to 12 of HTW-Infra/ninja-scripts printer-deployment/Deploy-OfficePrinter.ps1. Kept from it:
#   - adoption by queue name, never by port (a TCP/IP port can linger with no queue);
#   - pnputil, then Add-PrinterDriver by name, then by the INF in the driver store that declares the model;
#   - on an ARM64 PC, Microsoft's inbox PCL6 class driver when the vendor's driver has no ARM64 build;
#   - a Standard TCP/IP port named IP_<address>, with WMI's Win32_TCPIPPrinterPort as the fallback;
#   - colour, duplex and paper through Set-PrintConfiguration, set only where they differ;
#   - Canon secure print in the queue's PrinterDriverData (SecurePrintEnable);
#   - verification before success, and a replaced queue removed only once the new one is verified.
# Added: a queue on another port is re-pointed to IP_<address>, and a queue on another driver is moved to the
# configured one (not when it is on the ARM64 fallback and the configured driver cannot be had). A printer's
# captured print ticket, when it has one, is applied in place of colour, duplex and paper. Fujifilm's AccountMode
# is no longer written: its drivers never read it. Fujifilm secure print is the ticket's Job Type and the User ID
# the tray fills for each person.
# Dropped: GitHub and GCS downloads, the PAT, subnet detection and the port-9100 scan. The agent fetched and
# checked everything (printers.rs), and the server decides which PC gets which printer.
#
# Everything arrives in the JSON file at $inputPath, written by the agent after it checked every value against
# the server's patterns. Nothing from the server is ever part of this script's text. The last line printed is
# RESULT=<json>, which is what the agent reads. The agent kills this script after 15 minutes.
# Keep this file ASCII: Windows PowerShell 5.1 reads a script without a BOM in the ANSI code page.
# =============================================================================

$ErrorActionPreference = 'Continue'
$ProgressPreference = 'SilentlyContinue'
$ARM64_FALLBACK_DRIVER = 'Microsoft PCL6 Class Driver'
$NINJA_DEFAULT_PRINTER_TASK = 'HTW-SetDefaultPrinter'

$results = New-Object System.Collections.Generic.List[object]
$removed = New-Object System.Collections.Generic.List[string]
$removeFailed = New-Object System.Collections.Generic.List[string]

# Write-Host, not Write-Output: inside a function, Write-Output becomes part of what the function returns.
function Say([string]$text) { Write-Host ($text -replace '[\r\n]+', ' ') }

function Short($problem) {
    $text = "$problem" -replace '\s+', ' '
    if ($text.Length -gt 300) { $text = $text.Substring(0, 300) }
    return $text.Trim()
}

function Test-Arm64 {
    try { return ((Get-CimInstance Win32_Processor -ErrorAction Stop | Select-Object -First 1).Architecture -eq 12) } catch { return $false }
}

# The package, unpacked once beside its zip. Each entry must land inside the folder: a zip can name ..\ paths.
function Expand-DriverPackage([string]$zip, [string]$dir) {
    $marker = Join-Path $dir '.unpacked'
    if (Test-Path -LiteralPath $marker) { return }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    if (Test-Path -LiteralPath $dir) { Remove-Item -LiteralPath $dir -Recurse -Force }
    $root = [IO.Directory]::CreateDirectory($dir).FullName.TrimEnd('\') + '\'
    $archive = [IO.Compression.ZipFile]::OpenRead($zip)
    try {
        foreach ($entry in $archive.Entries) {
            $target = [IO.Path]::GetFullPath((Join-Path $root $entry.FullName))
            if (-not $target.StartsWith($root, [StringComparison]::OrdinalIgnoreCase)) { throw "the package names a path outside its folder: $($entry.FullName)" }
            if ($entry.FullName.EndsWith('/') -or $entry.FullName.EndsWith('\')) { [void][IO.Directory]::CreateDirectory($target); continue }
            [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target))
            [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $target, $true)
        }
    } finally { $archive.Dispose() }
    Set-Content -LiteralPath $marker -Value 'ok' -Encoding ASCII
}

# The driver in the spooler, by name: the installed one, or installed from the package. Returns the driver the
# queue should use (the ARM64 fallback when the vendor's cannot be had there), or throws.
function Ensure-Driver($p, $notes) {
    $name = [string]$p.driverName
    if (Get-PrinterDriver -Name $name -ErrorAction SilentlyContinue) { return $name }
    if (-not $p.driverZip) { throw "driver '$name' is not installed and no package was downloaded for it" }
    Expand-DriverPackage $p.driverZip $p.driverDir
    $pnp = & pnputil.exe /add-driver (Join-Path $p.driverDir '*.inf') /subdirs /install 2>&1
    Say "pnputil for '$name': $(Short ($pnp -join ' '))"
    # pnputil only stages the package: a network printer has no device to bind it, so the spooler cannot see it
    # until Add-PrinterDriver pulls it in by model name.
    Start-Sleep -Seconds 2
    if (-not (Get-PrinterDriver -Name $name -ErrorAction SilentlyContinue)) {
        try {
            Add-PrinterDriver -Name $name -ErrorAction Stop
        } catch {
            Say "Add-PrinterDriver '$name' by name failed: $(Short $_.Exception.Message)"
            # A vendor pack can stage several INFs (print, scan, fax), so the INF is chosen by its model line, then
            # found under its own name in the driver store.
            $sourceInf = Get-ChildItem -LiteralPath $p.driverDir -Filter *.inf -Recurse -ErrorAction SilentlyContinue |
                Where-Object { Select-String -LiteralPath $_.FullName -Pattern ('"' + $name + '"') -SimpleMatch -Quiet } |
                Select-Object -First 1
            $storeInf = $null
            if ($sourceInf) {
                $storeInf = Get-ChildItem -LiteralPath "$env:WINDIR\System32\DriverStore\FileRepository" -Directory -ErrorAction SilentlyContinue |
                    Where-Object { $_.Name -like ($sourceInf.Name + '_*') } |
                    Sort-Object LastWriteTime -Descending |
                    ForEach-Object { Join-Path $_.FullName $sourceInf.Name } |
                    Where-Object { Test-Path -LiteralPath $_ } |
                    Select-Object -First 1
            }
            if ($storeInf) {
                try { Add-PrinterDriver -Name $name -InfPath $storeInf -ErrorAction Stop } catch { Say "Add-PrinterDriver '$name' from $storeInf failed: $(Short $_.Exception.Message)" }
            } else {
                Say "no INF in the package declares '$name'"
            }
        }
        Start-Sleep -Seconds 2
    }
    if (Get-PrinterDriver -Name $name -ErrorAction SilentlyContinue) { return $name }
    # Most vendor packs are x86/x64 only: on Windows on ARM they stage without complaint and never register.
    if (Test-Arm64) {
        try { Add-PrinterDriver -Name $ARM64_FALLBACK_DRIVER -ErrorAction Stop } catch { }
        if (Get-PrinterDriver -Name $ARM64_FALLBACK_DRIVER -ErrorAction SilentlyContinue) {
            $notes.Add("ARM64 PC: '$name' has no ARM64 build, so Windows' '$ARM64_FALLBACK_DRIVER' is used")
            return $ARM64_FALLBACK_DRIVER
        }
    }
    throw "driver '$name' could not be installed from its package (the INF must declare exactly that name)"
}

# A port already named IP_<address> must print to <address>. One that points somewhere else (made by hand, or by
# another tool) fails the printer before anything changes: the queue would verify on the right port name while its
# jobs went to another device. Kintsugi never edits a port it did not make, and PrintManagement has no cmdlet to.
function Assert-PortAddress([string]$portName, [string]$address) {
    $port = Get-PrinterPort -Name $portName -ErrorAction SilentlyContinue
    if ($port -and "$($port.PrinterHostAddress)" -ne $address) {
        $points = if ($port.PrinterHostAddress) { "points at $($port.PrinterHostAddress)" } else { 'is not a Standard TCP/IP port' }
        throw "port $portName already exists and $points, not $address; the queue was not installed or changed. Delete or correct that port on this PC"
    }
}

# The Standard TCP/IP port IP_<address>, created when missing (Assert-PortAddress has checked one that exists).
function Ensure-Port([string]$portName, [string]$address, $notes) {
    if (Get-PrinterPort -Name $portName -ErrorAction SilentlyContinue) { return }
    try {
        Add-PrinterPort -Name $portName -PrinterHostAddress $address -ErrorAction Stop
    } catch {
        if ($_.Exception.Message -like '*already exists*' -or $_.Exception.Message -like '*0x800700b7*') { return }
        Say "Add-PrinterPort $portName failed, trying WMI: $(Short $_.Exception.Message)"
        try {
            Set-WmiInstance -Class Win32_TCPIPPrinterPort -Arguments @{ Name = $portName; HostAddress = $address; Protocol = 1; PortNumber = 9100; SNMPEnabled = $false } -ErrorAction Stop | Out-Null
        } catch {
            throw "could not create port ${portName}: $(Short $_.Exception.Message)"
        }
    }
}

function Get-TicketHash([string]$xml) {
    $sha = [Security.Cryptography.SHA256]::Create()
    try { return (($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($xml.TrimStart([char]0xFEFF).Trim())) | ForEach-Object { $_.ToString('x2') }) -join '') }
    finally { $sha.Dispose() }
}

function Set-Defaults($p, [string]$driver, $notes) {
    $cur = Get-PrintConfiguration -PrinterName $p.name -ErrorAction SilentlyContinue
    $driverData = "HKLM:\SYSTEM\CurrentControlSet\Control\Print\Printers\$($p.name)\PrinterDriverData"
    # The ticket is the configured driver's whole DEVMODE, private settings included (Fujifilm's Output Colour and
    # Job Type), so it is applied only while the queue is on that driver, not on the ARM64 fallback. A Fujifilm
    # driver rewrites part of its private DEVMODE on every apply, so what reads back never equals the ticket (found
    # on the HP test laptop). So the hash of the ticket and of what read back straight after applying it are kept
    # on the queue, in KintsugiPrintDefaults (gone with the queue), and it is applied again only when either
    # changes: a new ticket from the server, or a default somebody changed on this PC since.
    if ($p.printTicket -and $driver -eq $p.driverName) {
        $ticket = ([string]$p.printTicket).TrimStart([char]0xFEFF).Trim()
        $want = Get-TicketHash $ticket
        $record = (Get-ItemProperty -LiteralPath $driverData -Name KintsugiPrintDefaults -ErrorAction SilentlyContinue).KintsugiPrintDefaults
        $now = if ($cur) { Get-TicketHash ([string]$cur.PrintTicketXML) } else { '' }
        if ("$record" -ne "$want $now") {
            try {
                Set-PrintConfiguration -PrinterName $p.name -PrintTicketXml $ticket -ErrorAction Stop
                $notes.Add('print defaults applied')
                try {
                    $after = Get-TicketHash ([string](Get-PrintConfiguration -PrinterName $p.name -ErrorAction Stop).PrintTicketXML)
                    if (-not (Test-Path -LiteralPath $driverData)) { New-Item -Path $driverData -Force -ErrorAction Stop | Out-Null }
                    Set-ItemProperty -LiteralPath $driverData -Name KintsugiPrintDefaults -Value "$want $after" -Type String -Force -ErrorAction Stop
                } catch { Say "$($p.name): print defaults applied, but not recorded, so they are applied again next hour: $(Short $_.Exception.Message)" }
            } catch { $notes.Add("print defaults not applied: $(Short $_.Exception.Message)") }
        }
    } else {
        $wantColor = [bool]$p.color
        if (-not $cur -or $cur.Color -ne $wantColor) {
            try { Set-PrintConfiguration -PrinterName $p.name -Color $wantColor -ErrorAction Stop } catch { $notes.Add("colour not set: $(Short $_.Exception.Message)") }
        }
        if (-not $cur -or "$($cur.DuplexingMode)" -ne $p.duplex) {
            try { Set-PrintConfiguration -PrinterName $p.name -DuplexingMode $p.duplex -ErrorAction Stop } catch { $notes.Add("duplex not set: $(Short $_.Exception.Message)") }
        }
        if (-not $cur -or "$($cur.PaperSize)" -ne $p.paper) {
            try { Set-PrintConfiguration -PrinterName $p.name -PaperSize $p.paper -ErrorAction Stop } catch { $notes.Add("paper not set (some drivers refuse it here): $(Short $_.Exception.Message)") }
        }
    }
    if ($p.securePrint -eq 'Canon') {
        try {
            if (-not (Test-Path -LiteralPath $driverData)) { New-Item -Path $driverData -Force -ErrorAction Stop | Out-Null }
            Set-ItemProperty -LiteralPath $driverData -Name 'SecurePrintEnable' -Value 1 -Type DWord -Force -ErrorAction Stop
        } catch { $notes.Add("secure print (SecurePrintEnable) not set: $(Short $_.Exception.Message)") }
    }
}

function Install-OnePrinter($p, [bool]$arm64) {
    $notes = New-Object System.Collections.Generic.List[string]
    $portName = 'IP_' + $p.address
    Assert-PortAddress $portName $p.address
    $existing = Get-Printer -Name $p.name -ErrorAction SilentlyContinue
    $driver = $p.driverName
    $how = 'installed'
    if ($existing) {
        $how = 'adopted'
        $changes = New-Object System.Collections.Generic.List[string]
        # A queue on the ARM64 fallback stays there unless the configured driver can now be had.
        $onFallback = $arm64 -and $existing.DriverName -eq $ARM64_FALLBACK_DRIVER
        if ($existing.DriverName -ne $p.driverName) {
            try {
                $driver = Ensure-Driver $p $notes
            } catch {
                if (-not $onFallback) { throw }
                $driver = $ARM64_FALLBACK_DRIVER
            }
            if ($existing.DriverName -ne $driver) {
                Set-Printer -Name $p.name -DriverName $driver -ErrorAction Stop
                $changes.Add("driver $($existing.DriverName) -> $driver")
            }
        }
        if ($existing.PortName -ne $portName) {
            Ensure-Port $portName $p.address $notes
            Set-Printer -Name $p.name -PortName $portName -ErrorAction Stop
            $changes.Add("port $($existing.PortName) -> $portName")
        }
        if ($changes.Count -gt 0) { $how = 'updated (' + ($changes -join ', ') + ')' }
    } else {
        $driver = Ensure-Driver $p $notes
        Ensure-Port $portName $p.address $notes
        try {
            Add-Printer -Name $p.name -DriverName $driver -PortName $portName -ErrorAction Stop
        } catch {
            if (-not ($_.Exception.Message -like '*already exists*' -or $_.Exception.Message -like '*0x800700b7*')) { throw }
        }
    }
    Set-Defaults $p $driver $notes

    $verify = Get-Printer -Name $p.name -ErrorAction SilentlyContinue
    if (-not $verify) { throw "the queue is not there after installing it" }
    if ($verify.DriverName -ne $driver) { throw "the queue is on driver '$($verify.DriverName)', not '$driver'" }
    if ($verify.PortName -ne $portName) { throw "the queue is on port '$($verify.PortName)', not '$portName'" }
    $detail = "$how; driver $($verify.DriverName); port $($verify.PortName)"
    if ($notes.Count -gt 0) { $detail += '; ' + ($notes -join '; ') }
    return $detail
}

function Remove-Queue([string]$name, [string]$why) {
    if (-not (Get-Printer -Name $name -ErrorAction SilentlyContinue)) { return }
    try {
        Remove-Printer -Name $name -ErrorAction Stop
        $removed.Add($name)
        Say "removed queue '$name' ($why)"
    } catch {
        $removeFailed.Add($name)
        Say "could not remove queue '${name}': $(Short $_.Exception.Message)"
    }
}

try {
    $in = Get-Content -LiteralPath $inputPath -Raw -Encoding UTF8 | ConvertFrom-Json
} catch {
    Say "the input file could not be read: $(Short $_.Exception.Message)"
    Write-Output ('RESULT=' + (ConvertTo-Json -Compress -InputObject @{ error = "the input file could not be read: $(Short $_.Exception.Message)"; results = @(); removed = @(); removeFailed = @() }))
    exit 2
}

$arm64 = Test-Arm64
$served = @($in.printers | ForEach-Object { [string]$_.name })

foreach ($p in @($in.printers)) {
    try {
        $detail = Install-OnePrinter $p $arm64
        $results.Add(@{ id = [string]$p.id; name = [string]$p.name; ok = $true; detail = $detail })
        Say "$($p.name): $detail"
    } catch {
        $message = Short $_.Exception.Message
        $results.Add(@{ id = [string]$p.id; name = [string]$p.name; ok = $false; detail = $message })
        Say "$($p.name): failed: $message"
    }
}

# A queue a printer replaces goes only once that printer is verified, so a failed install never leaves nobody a
# printer. Only the queue: the shared TCP/IP port and the driver stay, as in the NinjaOne script.
foreach ($p in @($in.printers)) {
    $ok = $results | Where-Object { $_.id -eq [string]$p.id -and $_.ok } | Select-Object -First 1
    if (-not $ok) { continue }
    foreach ($old in @($p.replaces)) {
        if ([string]::IsNullOrWhiteSpace($old) -or $served -contains $old) { continue }
        Remove-Queue ([string]$old) "replaced by '$($p.name)'"
    }
}

# Queues this agent installed or adopted that it is no longer served. The agent's own list, never anyone else's.
foreach ($old in @($in.remove)) {
    if ([string]::IsNullOrWhiteSpace($old) -or $served -contains $old) { continue }
    Remove-Queue ([string]$old) 'no longer served by Kintsugi'
}

# NinjaOne's logon task set the default printer too; the tray does that now, and two would fight.
if ($served.Count -gt 0) {
    try {
        if (Get-ScheduledTask -TaskName $NINJA_DEFAULT_PRINTER_TASK -ErrorAction SilentlyContinue) {
            Unregister-ScheduledTask -TaskName $NINJA_DEFAULT_PRINTER_TASK -Confirm:$false -ErrorAction Stop
            Say "unregistered NinjaOne's scheduled task $NINJA_DEFAULT_PRINTER_TASK"
        }
    } catch { Say "could not unregister ${NINJA_DEFAULT_PRINTER_TASK}: $(Short $_.Exception.Message)" }
}

# ToArray, not @(): Windows PowerShell 5.1's ConvertTo-Json throws "Argument types do not match" on a generic List
# wrapped that way, and the agent would read no result at all (found on the HP test laptop).
Write-Output ('RESULT=' + (ConvertTo-Json -Compress -Depth 4 -InputObject @{ results = $results.ToArray(); removed = $removed.ToArray(); removeFailed = $removeFailed.ToArray() }))
exit 0
