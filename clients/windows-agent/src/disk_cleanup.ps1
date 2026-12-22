# =============================================================================
# Kintsugi's disk clean-up for Windows, run by the agent's service as SYSTEM (see disk_cleanup.rs).
# Ported from HTW-Infra/ninja-scripts "Windows clean up.ps1". What changed from that script:
#   - The settings arrive as variables the agent writes above this header: $DryRun, $keepSetupFolders,
#     $deleteProfiles, $profileDays, $removeOrphanFolders, $deleteOldDownloads, $downloadsDays, and
#     $emptyDownloadsOf: the profile folder whose owner the agent warned an hour ago, or ''. Nothing is
#     read from the environment and there is no one-shot live flag: the agent decides when to run.
#   - Each phase runs in its own try/catch, so one that fails is named in the result and the rest still run.
#     Every warning the old script raised as an alert is a "failed" entry here.
#   - Nothing is deleted by following a junction or link (Remove-Safely): the service is SYSTEM, and a user
#     can put a junction in a folder they own, such as their Temp or Downloads, or in C:\Windows\Temp.
#   - $Windows.~BT, ~WS, ~Q and Windows.old are kept while the agent says Windows setup is staged or a
#     restart is pending ($keepSetupFolders), as well as while a setup process runs.
#   - The orphaned-folder sweep runs only once the profile list was read and was not empty, so a failed
#     read can never make every profile folder look orphaned.
#   - The last line printed is RESULT=<json>, which is what the agent reads.
# Keep this file ASCII: Windows PowerShell 5.1 reads a script without a BOM in the ANSI code page, and the
# agent writes it with one, but an ASCII script reads the same either way.
# =============================================================================

# When this run began: the component store clean-up, last, is given what is left of its 50 minutes since now.
$started = Get-Date
$failed = New-Object System.Collections.Generic.List[string]
$removedProfiles = New-Object System.Collections.Generic.List[string]
$removedFolders = New-Object System.Collections.Generic.List[string]
$wouldRemoveProfiles = New-Object System.Collections.Generic.List[string]
$wouldRemoveFolders = New-Object System.Collections.Generic.List[string]
# Steps cut short by their time limit, named in the result: "<step>: stopped after 5 minutes".
$stoppedSteps = New-Object System.Collections.Generic.List[string]
# Each removal step and each Measure-Bytes call stops after this long (IP-1335): one huge folder measured for 40 minutes
# held a hand clean-up. The script's own total budget (disk_cleanup.rs) is unchanged.
$stepLimitSeconds = 300

function Add-Stopped {
    param([string]$Step)
    $stoppedSteps.Add("${Step}: stopped after 5 minutes")
    Write-Output "STOPPED ${Step}: stopped after 5 minutes"
}

function Add-Failure {
    param([string]$Phase, $Problem)
    $text = "$Problem" -replace '\s+', ' '
    if ($text.Length -gt 200) { $text = $text.Substring(0, 200) }
    $failed.Add("${Phase}: $text")
    Write-Output "FAILED ${Phase}: $text"
}

# True when $Path, or any folder above it, is a reparse point (a junction or a link). Deleting below one would
# delete wherever it points.
function Test-Redirected {
    param([string]$Path)
    $item = Get-Item -LiteralPath $Path -Force -ErrorAction SilentlyContinue
    while ($item) {
        if ($item.Attributes -band [System.IO.FileAttributes]::ReparsePoint) { return $true }
        if ($item -is [System.IO.DirectoryInfo]) { $item = $item.Parent } else { $item = $item.Directory }
    }
    return $false
}

# Bytes under an item, never following a junction or link. A stack rather than recursion, so a deep folder
# cannot overflow PowerShell's call depth.
function Measure-Bytes {
    param([System.IO.FileSystemInfo]$Item)
    $sum = [long]0
    $clock = [System.Diagnostics.Stopwatch]::StartNew()
    $stack = New-Object System.Collections.Generic.Stack[System.IO.FileSystemInfo]
    $stack.Push($Item)
    while ($stack.Count -gt 0) {
        if ($clock.Elapsed.TotalSeconds -gt $stepLimitSeconds) {
            Add-Stopped "Measuring $($Item.FullName)"
            break
        }
        $next = $stack.Pop()
        if ($next.Attributes -band [System.IO.FileAttributes]::ReparsePoint) { continue }
        if ($next -is [System.IO.DirectoryInfo]) {
            foreach ($child in @(Get-ChildItem -LiteralPath $next.FullName -Force -ErrorAction SilentlyContinue)) { $stack.Push($child) }
        } else {
            $sum += $next.Length
        }
    }
    return $sum
}

# Why a Windows-owned folder must NOT be taken over with takeown /R and icacls /T, or $null when it may be (IP-1335 review,
# finding 4). Both recurse and, run as SYSTEM, a junction inside a folder a standard user made at the drive root would send
# them anywhere. So: the folder, and every directory under it, must not be a reparse point (walked without descending into
# one), and the folder's owner must be SYSTEM, TrustedInstaller or BUILTIN\Administrators, which a user's own folder is not.
# Anything that cannot be read, or not walked inside the step limit, is refused.
function Get-UnsafeToTakeOver {
    param([string]$Path)
    try {
        $sid = (Get-Acl -LiteralPath $Path -ErrorAction Stop).GetOwner([System.Security.Principal.SecurityIdentifier]).Value
    } catch { return "its owner could not be read" }
    $trusted = @('S-1-5-18', 'S-1-5-32-544', 'S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464')
    if ($trusted -notcontains $sid) { return "its owner is $sid, not SYSTEM, TrustedInstaller or Administrators" }
    $clock = [System.Diagnostics.Stopwatch]::StartNew()
    $stack = New-Object System.Collections.Generic.Stack[System.IO.DirectoryInfo]
    $root = Get-Item -LiteralPath $Path -Force -ErrorAction SilentlyContinue
    if (-not ($root -is [System.IO.DirectoryInfo])) { return "it is not a folder" }
    $stack.Push($root)
    while ($stack.Count -gt 0) {
        if ($clock.Elapsed.TotalSeconds -gt $stepLimitSeconds) { return "it could not be checked for links in 5 minutes" }
        $dir = $stack.Pop()
        if ($dir.Attributes -band [System.IO.FileAttributes]::ReparsePoint) { return "$($dir.FullName) is a junction or link" }
        try { $children = @(Get-ChildItem -LiteralPath $dir.FullName -Directory -Force -ErrorAction Stop) }
        catch { return "$($dir.FullName) could not be listed" }
        foreach ($child in $children) { $stack.Push($child) }
    }
    return $null
}

# Deletes one item without following a junction or link: a link is removed itself, and a folder goes through
# rd /s /q, which removes a nested junction itself and never what it points at. The path reaches cmd through
# an environment variable, which cmd expands once and never again, so a file name holding %...% or & is only
# ever a name.
function Remove-Safely {
    param([System.IO.FileSystemInfo]$Item)
    $env:KINTSUGI_CLEANUP_TARGET = $Item.FullName
    if ($Item -is [System.IO.DirectoryInfo]) {
        if ($Item.Attributes -band [System.IO.FileAttributes]::ReparsePoint) {
            cmd.exe /d /c 'rmdir "%KINTSUGI_CLEANUP_TARGET%"' *> $null
        } else {
            cmd.exe /d /c 'rd /s /q "%KINTSUGI_CLEANUP_TARGET%"' *> $null
        }
    } else {
        Remove-Item -LiteralPath $Item.FullName -Force -ErrorAction SilentlyContinue
    }
    $env:KINTSUGI_CLEANUP_TARGET = $null
}

# Deletes what matches a folder\pattern, or in a dry run says what it would delete. The folder must not be, or
# sit under, a junction or link.
function Remove-Junk {
    param([Parameter(Mandatory)][string[]]$Path)
    foreach ($p in $Path) {
        $parent = Split-Path -Path $p -Parent
        $pattern = Split-Path -Path $p -Leaf
        if (-not (Test-Path -LiteralPath $parent)) { continue }
        if (Test-Redirected $parent) {
            Write-Output "SKIPPING $p -- $parent is a junction or link."
            continue
        }
        $items = @(Get-ChildItem -LiteralPath $parent -Force -ErrorAction SilentlyContinue | Where-Object { $_.Name -like $pattern })
        $stepClock = [System.Diagnostics.Stopwatch]::StartNew()
        if ($DryRun) {
            $bytes = [long]0
            foreach ($item in $items) {
                if ($stepClock.Elapsed.TotalSeconds -gt $stepLimitSeconds) { Add-Stopped "Clean-up of $p"; break }
                $bytes += Measure-Bytes $item
            }
            Write-Output ("[DRY-RUN] Would delete: $p  ({0} items, {1:N1} MB)" -f $items.Count, ($bytes / 1MB))
        } else {
            foreach ($item in $items) {
                if ($stepClock.Elapsed.TotalSeconds -gt $stepLimitSeconds) { Add-Stopped "Clean-up of $p"; break }
                Remove-Safely $item
            }
        }
    }
}

$sys = $env:SystemDrive
if (-not $sys) { $sys = 'C:' }

function Get-SystemDisk { Get-CimInstance Win32_LogicalDisk -Filter "DeviceID='$sys'" }

try {
    Write-Output "--- KINTSUGI DISK CLEAN-UP ---"
    Write-Output "MODE: $(if ($DryRun) { 'PREVIEW -- nothing is deleted' } else { 'LIVE -- deleting' })"

    $diskBefore = Get-SystemDisk
    $freeSpaceBefore = $diskBefore.FreeSpace
    $userPaths = @(Get-ChildItem -Path "$sys\Users" -Directory -ErrorAction SilentlyContinue)

    # ==========================================
    # PHASE 1: WINDOWS SYSTEM JUNK
    # ==========================================
    Write-Output "`n--- Phase 1: Windows System Junk ---"
    try {
        Write-Output "Clearing Windows Update cache..."
        if ($DryRun) {
            Write-Output "[DRY-RUN] Would stop wuauserv, purge $env:WINDIR\SoftwareDistribution\Download\*, restart wuauserv."
        } else {
            Stop-Service -Name "wuauserv" -Force -ErrorAction SilentlyContinue
            Remove-Junk "$env:WINDIR\SoftwareDistribution\Download\*"
            Start-Service -Name "wuauserv" -ErrorAction SilentlyContinue
        }
    } catch { Add-Failure 'Windows Update cache' $_ }

    try {
        Write-Output "Clearing Crash Dumps and Error Reports..."
        Remove-Junk "$env:ProgramData\Microsoft\Windows\WER\ReportArchive\*"
        Remove-Junk "$env:ProgramData\Microsoft\Windows\WER\ReportQueue\*"
        Remove-Junk "$env:WINDIR\Minidump\*"
        Remove-Junk "$env:WINDIR\MEMORY.DMP"
    } catch { Add-Failure 'Crash dumps' $_ }

    # --- Delivery Optimization cache: only under real disk pressure --------
    # This cache is what lets a site pull a Windows update once instead of once per device, and Windows
    # evicts it by itself when the disk runs low, so it is cleared only below 15% free.
    try {
        $doMinFreePct = 15
        $doSizeKnown = ($null -ne $diskBefore -and $diskBefore.Size -gt 0)
        $doFreePct = if ($doSizeKnown) { [math]::Round(($freeSpaceBefore / $diskBefore.Size) * 100, 1) } else { -1 }
        $doCacheBytes = [long]0
        foreach ($doPath in @(
            (Join-Path $env:WINDIR 'SoftwareDistribution\DeliveryOptimization'),
            (Join-Path $env:WINDIR 'ServiceProfiles\NetworkService\AppData\Local\Microsoft\Windows\DeliveryOptimization\Cache')
        )) {
            try {
                $doItem = Get-Item -LiteralPath $doPath -Force -ErrorAction SilentlyContinue
                if ($doItem) { $doCacheBytes += Measure-Bytes $doItem }
            } catch { }
        }
        $doCacheGB = $doCacheBytes / 1GB
        if (-not $doSizeKnown) {
            Write-Output ("Delivery Optimization cache: KEEPING {0:N2} GB -- could not determine disk size." -f $doCacheGB)
        } elseif ($doFreePct -ge $doMinFreePct) {
            Write-Output ("Delivery Optimization cache: KEEPING {0:N2} GB -- {1}% free is above the {2}% threshold." -f $doCacheGB, $doFreePct, $doMinFreePct)
        } elseif (-not (Get-Command "Delete-DeliveryOptimizationCache" -ErrorAction SilentlyContinue)) {
            Write-Output ("Delivery Optimization cache: {0}% free, but Delete-DeliveryOptimizationCache is unavailable on this build." -f $doFreePct)
        } elseif ($DryRun) {
            Write-Output ("[DRY-RUN] Would clear the Delivery Optimization cache ({0:N2} GB) -- only {1}% free, below the {2}% threshold." -f $doCacheGB, $doFreePct, $doMinFreePct)
        } else {
            Write-Output ("Clearing Delivery Optimization cache ({0:N2} GB) -- only {1}% free." -f $doCacheGB, $doFreePct)
            Delete-DeliveryOptimizationCache -Force -ErrorAction SilentlyContinue
        }
    } catch { Add-Failure 'Delivery Optimization cache' $_ }

    try {
        Write-Output "Clearing CBS Logs..."
        Remove-Junk "$env:WINDIR\Logs\CBS\*.cab"
        Remove-Junk "$env:WINDIR\Logs\CBS\*.log"

        if (Test-Path -LiteralPath "$sys\inetpub\logs\LogFiles") {
            Write-Output "Clearing IIS Logs..."
            foreach ($site in @(Get-ChildItem -LiteralPath "$sys\inetpub\logs\LogFiles" -Directory -ErrorAction SilentlyContinue)) {
                Remove-Junk (Join-Path $site.FullName '*.log')
            }
        }
    } catch { Add-Failure 'Logs' $_ }

    try {
        Write-Output "Emptying System & User Temp folders..."
        Remove-Junk "$env:WINDIR\Temp\*"
        if (Test-Path -LiteralPath "$sys\Temp") { Remove-Junk "$sys\Temp\*" }
        foreach ($user in $userPaths) {
            Remove-Junk (Join-Path $user.FullName "AppData\Local\Temp\*")
        }
    } catch { Add-Failure 'Temp folders' $_ }

    try {
        Write-Output "Emptying the Recycle Bin..."
        if ($DryRun) {
            Write-Output "[DRY-RUN] Would empty the Recycle Bin."
        } else {
            Clear-RecycleBin -Force -ErrorAction SilentlyContinue
        }
    } catch { Add-Failure 'Recycle Bin' $_ }

    # ==========================================
    # PHASE 1b: WINDOWS UPGRADE LEFTOVERS
    # ==========================================
    # A running or staged OS setup owns $Windows.~BT and ~WS: they are its live image, not leftovers. Deleting
    # them under a running setup destroyed one on a NinjaOne-managed PC (2026-09-10), so they are kept while a
    # setup process runs, and while the agent says setup is staged or a restart is pending.
    Write-Output "`n--- Phase 1b: Windows Upgrade Leftovers ---"
    try {
        $liveSetup = @(Get-Process -Name ('setup', 'SetupHost', 'SetupPlatform', 'setupprep', 'Windows10UpgraderApp') -ErrorAction SilentlyContinue)
        $setupNames = ($liveSetup | ForEach-Object { "$($_.Name)($($_.Id))" }) -join ", "
        foreach ($leftover in @("$sys\Windows.old", "$sys\`$Windows.~BT", "$sys\`$Windows.~WS", "$sys\`$WINDOWS.~Q")) {
            if (-not (Test-Path -LiteralPath $leftover)) { continue }
            if ($keepSetupFolders) {
                Write-Output "KEEPING $leftover -- Windows setup is staged or a restart is pending."
            } elseif ($liveSetup.Count -and $leftover -ne "$sys\Windows.old") {
                Write-Output "KEEPING $leftover -- an OS setup is running ($setupNames)."
            } elseif (Test-Redirected $leftover) {
                Write-Output "SKIPPING $leftover -- it is a junction or link, not a Windows folder."
            } elseif ($unsafe = Get-UnsafeToTakeOver $leftover) {
                Write-Output "SKIPPING $leftover -- $unsafe."
            } elseif ($DryRun) {
                $bytes = Measure-Bytes (Get-Item -LiteralPath $leftover -Force)
                Write-Output ("[DRY-RUN] Would remove upgrade leftover: $leftover  ({0:N2} GB)" -f ($bytes / 1GB))
            } else {
                Write-Output "Removing upgrade leftover: $leftover ..."
                & "$env:WINDIR\System32\takeown.exe" /F $leftover /R /A /D Y *> $null
                & "$env:WINDIR\System32\icacls.exe" $leftover /grant "*S-1-5-32-544:F" /T /C *> $null
                Remove-Safely (Get-Item -LiteralPath $leftover -Force)
                if (Test-Path -LiteralPath $leftover) { Add-Failure 'Upgrade leftovers' "$leftover could not all be removed" }
            }
        }
    } catch { Add-Failure 'Upgrade leftovers' $_ }

    # C:\$WinREAgent: what a Windows RE update leaves behind, a few GB on the PCs of the December 2026 push (IP-1335). A
    # Windows RE update in progress writes there, so it goes only once its newest file is more than a day old. Never through
    # a junction or link (Test-Redirected, Remove-Safely).
    try {
        $reAgent = "$sys\`$WinREAgent"
        if (Test-Path -LiteralPath $reAgent) {
            if (Test-Redirected $reAgent) {
                Write-Output "SKIPPING $reAgent -- it is a junction or link, not a Windows folder."
            } elseif ($unsafe = Get-UnsafeToTakeOver $reAgent) {
                Write-Output "SKIPPING $reAgent -- $unsafe."
            } else {
                $reClock = [System.Diagnostics.Stopwatch]::StartNew()
                $newest = [datetime]::MinValue
                $reStopped = $false
                $reStack = New-Object System.Collections.Generic.Stack[System.IO.FileSystemInfo]
                $reStack.Push((Get-Item -LiteralPath $reAgent -Force))
                while ($reStack.Count -gt 0) {
                    if ($reClock.Elapsed.TotalSeconds -gt $stepLimitSeconds) { $reStopped = $true; Add-Stopped 'WinREAgent age check'; break }
                    $reNext = $reStack.Pop()
                    if ($reNext.LastWriteTime -gt $newest) { $newest = $reNext.LastWriteTime }
                    if ($reNext -is [System.IO.DirectoryInfo] -and -not ($reNext.Attributes -band [System.IO.FileAttributes]::ReparsePoint)) {
                        foreach ($reChild in @(Get-ChildItem -LiteralPath $reNext.FullName -Force -ErrorAction SilentlyContinue)) { $reStack.Push($reChild) }
                    }
                }
                if ($reStopped) {
                    Write-Output "KEEPING $reAgent -- its age could not be checked in time."
                } elseif ($newest -gt (Get-Date).AddDays(-1)) {
                    Write-Output "KEEPING $reAgent -- its newest file is less than a day old (a Windows RE update may be running)."
                } elseif ($DryRun) {
                    $bytes = Measure-Bytes (Get-Item -LiteralPath $reAgent -Force)
                    Write-Output ("[DRY-RUN] Would remove Windows RE leftover: $reAgent  ({0:N2} GB)" -f ($bytes / 1GB))
                } else {
                    Write-Output "Removing Windows RE leftover: $reAgent ..."
                    & "$env:WINDIR\System32\takeown.exe" /F $reAgent /R /A /D Y *> $null
                    & "$env:WINDIR\System32\icacls.exe" $reAgent /grant "*S-1-5-32-544:F" /T /C *> $null
                    Remove-Safely (Get-Item -LiteralPath $reAgent -Force)
                    if (Test-Path -LiteralPath $reAgent) { Add-Failure 'Windows RE leftovers' "$reAgent could not all be removed" }
                }
            }
        }
    } catch { Add-Failure 'Windows RE leftovers' $_ }

    # ==========================================
    # PHASE 1c: PER-USER THUMBNAIL & ICON CACHES
    # ==========================================
    # These regenerate by themselves; copies Explorer holds open are skipped.
    Write-Output "`n--- Phase 1c: Thumbnail & Icon Caches ---"
    try {
        foreach ($user in $userPaths) {
            $explorerCache = Join-Path $user.FullName "AppData\Local\Microsoft\Windows\Explorer"
            if (Test-Path -LiteralPath $explorerCache) {
                Remove-Junk (Join-Path $explorerCache "thumbcache_*.db")
                Remove-Junk (Join-Path $explorerCache "iconcache_*.db")
            }
        }
    } catch { Add-Failure 'Thumbnail caches' $_ }

    # ==========================================
    # PHASE 1d: STALE WINDOWS LOGS
    # ==========================================
    Write-Output "`n--- Phase 1d: Stale Windows Logs ---"
    try {
        Remove-Junk "$env:WINDIR\Logs\WindowsUpdate\*"
        Remove-Junk "$env:WINDIR\Logs\DISM\*.log"
        if (Test-Path -LiteralPath "$env:WINDIR\Panther") {
            Remove-Junk "$env:WINDIR\Panther\*.log"
            Remove-Junk "$env:WINDIR\Panther\UnattendGC\*"
        }
    } catch { Add-Failure 'Windows logs' $_ }

    # ==========================================
    # PHASE 1e: ORPHANED WINDOWS INSTALLER CACHE
    # ==========================================
    # C:\Windows\Installer keeps the .msi/.msp packages Windows needs to repair, change or remove a product.
    # Only packages no installed product or patch still references are deleted: the "in use" set comes from
    # the Windows Installer database itself, the technique PatchCleaner uses.
    #
    # The set is read for EVERY user. `Products` and `Patches`, which the NinjaOne script used, list only
    # per-machine products, the caller's own per-user ones and applied patches. Run as SYSTEM, as the agent
    # runs this, that misses whatever the people who sign in installed for themselves, and superseded patches
    # Windows still keeps; on the Windows 11 test PC it named 12 packages (0.87 GB) in use as orphans.
    # `ProductsEx`/`PatchesEx` for all users and contexts cover both, and the older lists are kept in the
    # union rather than trusted alone: a package either names is kept.
    Write-Output "`n--- Phase 1e: Orphaned Windows Installer Cache ---"
    try {
        $installerDir = Join-Path $env:WINDIR "Installer"
        if (Test-Path -LiteralPath $installerDir) {
            $cacheFiles = @(Get-ChildItem -Path "$installerDir\*" -Include "*.msi", "*.msp" -File -ErrorAction SilentlyContinue)
            $cacheTotal = ($cacheFiles | Measure-Object -Property Length -Sum).Sum
            Write-Output ("Installer cache holds {0} packages ({1:N2} GB)." -f $cacheFiles.Count, ($cacheTotal / 1GB))

            $msi = New-Object -ComObject WindowsInstaller.Installer
            try {
                $msiType = $msi.GetType()
                $getProp = [System.Reflection.BindingFlags]::GetProperty
                $used = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
                $products = $msiType.InvokeMember('Products', $getProp, $null, $msi, $null)
                foreach ($product in $products) {
                    try {
                        $lp = $msiType.InvokeMember('ProductInfo', $getProp, $null, $msi, @($product, 'LocalPackage'))
                        if ($lp) { [void]$used.Add([System.IO.Path]::GetFullPath($lp)) }
                    } catch { }
                    try {
                        $patches = $msiType.InvokeMember('Patches', $getProp, $null, $msi, @($product))
                        foreach ($patch in $patches) {
                            try {
                                $plp = $msiType.InvokeMember('PatchInfo', $getProp, $null, $msi, @($patch, 'LocalPackage'))
                                if ($plp) { [void]$used.Add([System.IO.Path]::GetFullPath($plp)) }
                            } catch { }
                        }
                    } catch { }
                }

                # Every user's products (UserSid s-1-1-0) in every context (7: per-user managed, per-user unmanaged,
                # per-machine), and each one's patches in every state (15: applied, superseded, obsoleted, registered).
                # A failed read of the product list or of any product's patches stops the deletion: the per-caller
                # lists alone are what missed packages still in use, and a product whose patches cannot be read would
                # have its .msp files taken for orphans. A product whose own LocalPackage cannot be read has no cached
                # package to keep (an advertised or half-registered entry: one such per-machine product on the
                # Windows 11 test PC), so that alone does not, or the phase would never run there.
                # Kept in step with the NinjaOne copy of this fix (ninja-scripts, "Windows clean up.ps1").
                $allUsersProducts = 0
                $allUsersReadFailed = $false
                try {
                    foreach ($product in $msiType.InvokeMember('ProductsEx', $getProp, $null, $msi, @('', 's-1-1-0', 7))) {
                        $allUsersProducts++
                        $productType = $product.GetType()
                        try {
                            $lp = $productType.InvokeMember('InstallProperty', $getProp, $null, $product, @('LocalPackage'))
                            if ($lp) { [void]$used.Add([System.IO.Path]::GetFullPath($lp)) }
                        } catch { }
                        try {
                            $code = $productType.InvokeMember('ProductCode', $getProp, $null, $product, $null)
                            $sid = $productType.InvokeMember('UserSid', $getProp, $null, $product, $null)
                            $context = $productType.InvokeMember('Context', $getProp, $null, $product, $null)
                            foreach ($patch in $msiType.InvokeMember('PatchesEx', $getProp, $null, $msi, @($code, $sid, $context, 15))) {
                                $plp = $patch.GetType().InvokeMember('PatchProperty', $getProp, $null, $patch, @('LocalPackage'))
                                if ($plp) { [void]$used.Add([System.IO.Path]::GetFullPath($plp)) }
                            }
                        } catch { $allUsersReadFailed = $true }
                    }
                } catch { $allUsersReadFailed = $true }

                # SAFETY: no referenced packages, or every user's products and patches not read in full, means the
                # enumeration went wrong, so nothing is deleted.
                if ($used.Count -eq 0) {
                    Add-Failure 'Installer cache' 'Windows Installer returned no referenced packages, so nothing was deleted'
                } elseif ($allUsersProducts -eq 0 -or $allUsersReadFailed) {
                    Add-Failure 'Installer cache' 'could not read every user''s installed products and patches, so nothing was deleted'
                } else {
                    Write-Output "$($used.Count) packages are still referenced by installed products/patches."
                    $orphans = @($cacheFiles | Where-Object { -not $used.Contains($_.FullName) })
                    $orphanBytes = ($orphans | Measure-Object -Property Length -Sum).Sum
                    Write-Output ("Found {0} orphaned packages ({1:N2} GB)." -f $orphans.Count, ($orphanBytes / 1GB))
                    if ($DryRun) {
                        Write-Output "[DRY-RUN] 10 largest orphans:"
                        foreach ($orphan in ($orphans | Sort-Object Length -Descending | Select-Object -First 10)) {
                            Write-Output ("    {0}  ({1:N1} MB)" -f $orphan.Name, ($orphan.Length / 1MB))
                        }
                    } else {
                        $done = 0
                        $freedBytes = [long]0
                        foreach ($orphan in $orphans) {
                            $len = $orphan.Length
                            Remove-Item -LiteralPath $orphan.FullName -Force -ErrorAction SilentlyContinue
                            if (-not (Test-Path -LiteralPath $orphan.FullName)) { $freedBytes += $len }
                            $done++
                            if (($done % 200) -eq 0) {
                                Write-Output ("  ...{0}/{1} packages processed ({2:N2} GB reclaimed so far)." -f $done, $orphans.Count, ($freedBytes / 1GB))
                            }
                        }
                        Write-Output ("Orphaned installer packages: {0} processed, {1:N2} GB reclaimed." -f $done, ($freedBytes / 1GB))
                    }
                }
            } finally {
                [System.Runtime.InteropServices.Marshal]::ReleaseComObject($msi) | Out-Null
            }
        }
    } catch { Add-Failure 'Installer cache' $_ }

    # ==========================================
    # PHASE 1f: OLD DOWNLOADS
    # ==========================================
    # Removes top-level items in each user's Downloads that nothing has touched in $downloadsDays days. A
    # folder only goes if NOTHING inside it was created or modified in that window: extracting a zip keeps
    # the archive's old dates on every file, so judging files one by one would gut a folder unpacked
    # yesterday. CreationTime is checked beside LastWriteTime for the same reason. The one profile in
    # $emptyDownloadsOf loses everything in Downloads, whatever its age: its owner was warned an hour ago
    # (disk_cleanup.rs, step).
    Write-Output "`n--- Phase 1f: Downloads Older Than $downloadsDays Days ---"
    try {
        if (-not $deleteOldDownloads) {
            Write-Output "Downloads are kept: switched off in Kintsugi's settings."
        } else {
            $downloadsCutoff = (Get-Date).AddDays(-$downloadsDays)

            # True if the item, or anything under it, was created or modified after $Since. A folder that
            # cannot be listed counts as touched: if we cannot see inside it we cannot prove it is old. A
            # stack rather than recursion, like Measure-Bytes; junctions and links are not followed.
            function Test-TouchedSince {
                param([System.IO.FileSystemInfo]$Item, [datetime]$Since)
                $stack = New-Object System.Collections.Generic.Stack[System.IO.FileSystemInfo]
                $stack.Push($Item)
                while ($stack.Count -gt 0) {
                    $next = $stack.Pop()
                    if ($next.CreationTime -gt $Since -or $next.LastWriteTime -gt $Since) { return $true }
                    if ($next -isnot [System.IO.DirectoryInfo]) { continue }
                    if ($next.Attributes -band [System.IO.FileAttributes]::ReparsePoint) { continue }
                    try { $children = @(Get-ChildItem -LiteralPath $next.FullName -Force -ErrorAction Stop) }
                    catch { return $true }
                    foreach ($child in $children) { $stack.Push($child) }
                }
                return $false
            }

            foreach ($user in $userPaths) {
                # Public\Downloads is shared, not any one user's.
                if ($user.Name -eq 'Public') { continue }
                $downloads = Join-Path $user.FullName 'Downloads'
                if (-not (Test-Path -LiteralPath $downloads)) { continue }
                if (Test-Redirected $downloads) {
                    Write-Output "SKIPPING $downloads -- it is a junction or link."
                    continue
                }

                $emptying = $emptyDownloadsOf -and ($user.FullName -eq $emptyDownloadsOf)

                # desktop.ini gives the folder its icon and name. Reparse points (junctions, cloud
                # placeholders) are left alone.
                $stale = @(Get-ChildItem -LiteralPath $downloads -Force -ErrorAction SilentlyContinue | Where-Object {
                    $_.Name -ne 'desktop.ini' -and
                    -not ($_.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -and
                    ($emptying -or -not (Test-TouchedSince -Item $_ -Since $downloadsCutoff))
                })
                if (-not $stale.Count) { continue }

                $staleBytes = [long]0
                $locked = 0
                $dlClock = [System.Diagnostics.Stopwatch]::StartNew()
                foreach ($item in $stale) {
                    if ($dlClock.Elapsed.TotalSeconds -gt $stepLimitSeconds) { Add-Stopped "Downloads of $($user.Name)"; break }
                    $staleBytes += Measure-Bytes $item
                    if ($DryRun) { continue }
                    Remove-Safely $item
                    if (Test-Path -LiteralPath $item.FullName) { $locked++ }
                }

                if ($emptying -and -not $DryRun) {
                    Write-Output ("{0}: emptied Downloads as warned: deleted {1} of {2} item(s) ({3:N2} GB); {4} locked or in use." -f $user.Name, ($stale.Count - $locked), $stale.Count, ($staleBytes / 1GB), $locked)
                } elseif ($DryRun) {
                    Write-Output ("[DRY-RUN] {0}: would delete {1} item(s) older than {2} days from Downloads ({3:N2} GB)." -f $user.Name, $stale.Count, $downloadsDays, ($staleBytes / 1GB))
                } else {
                    Write-Output ("{0}: deleted {1} of {2} item(s) older than {3} days from Downloads; {4} locked or in use." -f $user.Name, ($stale.Count - $locked), $stale.Count, $downloadsDays, $locked)
                }
            }
        }
    } catch { Add-Failure 'Old downloads' $_ }

    # ==========================================
    # PHASE 2: STALE USER PROFILES
    # ==========================================
    Write-Output "`n--- Phase 2: Stale User Profiles ---"
    # Windows' own folders and accounts, and gaia, the local account the Google Credential Provider (GCPW) creates.
    # No organisation's own account names belong here: this file is public. Administrators are protected below by
    # group membership instead, which also covers a break-glass account whatever it is called.
    $WhiteList = @("gaia", "Public", "Default", "Administrator", "Default User", "All Users")
    $AdminSids = @()
    $ActiveProfilePaths = @()
    $profilesRead = $false
    try {
        $CutoffDate = (Get-Date).AddDays(-$profileDays)
        Write-Output "Cutoff Date: $CutoffDate (keeping profiles used in the last $profileDays days)"

        # PROTECTION 0: every member of the local Administrators group (S-1-5-32-544, whatever it is called in this
        # language), by SID for a profile and by name for a folder with no profile. Read through the WinNT provider,
        # which unlike Get-LocalGroupMember does not fail on a member whose account no longer resolves. If the group
        # cannot be read this throws, the catch below names it, and neither profiles nor folders are touched: the
        # profile list is never read, so the orphan sweep stays off too.
        $adminGroupName = (New-Object System.Security.Principal.SecurityIdentifier('S-1-5-32-544')).Translate([System.Security.Principal.NTAccount]).Value.Split('\')[-1]
        $adminGroup = [ADSI]"WinNT://$env:COMPUTERNAME/$adminGroupName,group"
        foreach ($member in @($adminGroup.psbase.Invoke('Members'))) {
            $sidBytes = $member.GetType().InvokeMember('objectSid', 'GetProperty', $null, $member, $null)
            $AdminSids += (New-Object System.Security.Principal.SecurityIdentifier($sidBytes, 0)).Value
            $WhiteList += $member.GetType().InvokeMember('Name', 'GetProperty', $null, $member, $null)
        }
        if ($AdminSids.Count -eq 0) { throw "the local Administrators group read as empty" }
        Write-Output "Protected administrators: $($AdminSids.Count) member(s) of $adminGroupName"

        # PROTECTION 1: whoever is signed in now.
        $LoggedInUsers = Get-CimInstance Win32_Process -Filter "Name='explorer.exe'" |
                         Invoke-CimMethod -MethodName GetOwner |
                         Select-Object -ExpandProperty User -Unique -ErrorAction SilentlyContinue
        if ($LoggedInUsers) { $WhiteList += $LoggedInUsers }

        # PROTECTION 2: the user shown on the sign-in screen.
        $LastLoggedOnSAM = (Get-ItemProperty -Path "HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Authentication\LogonUI" -Name "LastLoggedOnSAMUser" -ErrorAction SilentlyContinue).LastLoggedOnSAMUser
        if ($LastLoggedOnSAM) {
            $LoginScreenUser = $LastLoggedOnSAM.Split('\')[-1]
            $WhiteList += $LoginScreenUser
            Write-Output "Protected Login Screen User: $LoginScreenUser"
        }

        $Profiles = @(Get-CimInstance -ClassName Win32_UserProfile -ErrorAction Stop | Where-Object { $_.Special -eq $false })

        # PROTECTION 3: the most recently used profile of all, for a PC nobody has used in a while.
        $NewestProfile = $Profiles | Sort-Object LastUseTime -Descending | Select-Object -First 1
        if ($NewestProfile) {
            $NewestProfileName = $NewestProfile.LocalPath.Split('\')[-1]
            $WhiteList += $NewestProfileName
            Write-Output "Protected Most Recent Profile: $NewestProfileName"
        }

        foreach ($prof in $Profiles) {
            $ActiveProfilePaths += $prof.LocalPath
        }
        $profilesRead = $Profiles.Count -gt 0

        foreach ($prof in $Profiles) {
            $Path = $prof.LocalPath
            $ProfileName = $Path.Split('\')[-1]

            if ($WhiteList -contains $ProfileName -or $AdminSids -contains $prof.SID) {
                Write-Output "[-] Skipped '$ProfileName': an administrator, on the whitelist or protected."
                continue
            }

            # Its true age: when Windows last used it, else when its hive or folder last changed.
            $LastUsed = $prof.LastUseTime
            if (-not $LastUsed -and (Test-Path -LiteralPath "$Path\ntuser.dat")) {
                $LastUsed = (Get-Item -LiteralPath "$Path\ntuser.dat" -Force -ErrorAction SilentlyContinue).LastWriteTime
            }
            if (-not $LastUsed) {
                $LastUsed = (Get-Item -LiteralPath $Path -Force -ErrorAction SilentlyContinue).LastWriteTime
            }
            if (-not $LastUsed) {
                Write-Output "[-] Skipped '$ProfileName': could not tell when it was last used."
                continue
            }
            $DaysOld = [Math]::Round(((Get-Date) - $LastUsed).TotalDays, 1)

            if ($LastUsed -ge $CutoffDate) {
                Write-Output "[-] Skipped '$ProfileName': used $DaysOld days ago (under the threshold)."
                continue
            }

            # PROTECTION 4: a profile loaded right now.
            if ($prof.Loaded -eq $true) {
                Add-Failure 'Stale profiles' "'$ProfileName' ($DaysOld days old) is loaded; it can be removed after a restart"
                continue
            }

            if (-not $deleteProfiles) {
                Write-Output "[-] Kept '$ProfileName' ($DaysOld days old): deleting profiles is switched off."
                continue
            }

            if ($DryRun) {
                Write-Output "[DRY-RUN] Candidate profile: '$ProfileName' ($DaysOld days old)"
                $wouldRemoveProfiles.Add($ProfileName)
                continue
            }

            try {
                Write-Output "[ACTION] Deleting '$ProfileName' ($DaysOld days old)..."
                $prof | Remove-CimInstance -ErrorAction Stop
                $folder = Get-Item -LiteralPath $Path -Force -ErrorAction SilentlyContinue
                if ($folder) { Remove-Safely $folder }
                $removedProfiles.Add($ProfileName)
                Write-Output "[SUCCESS] Removed '$ProfileName'."
            } catch {
                Add-Failure 'Stale profiles' "could not delete '$ProfileName': $($_.Exception.Message)"
            }
        }
    } catch { Add-Failure 'Stale profiles' $_ }

    # ==========================================
    # PHASE 3: ORPHANED C:\Users FOLDERS
    # ==========================================
    # A folder in C:\Users that no profile points at. Only once the profile list was read and was not empty:
    # with no list every profile's folder would look orphaned.
    Write-Output "`n--- Phase 3: Orphaned Users Folders ---"
    try {
        if (-not $removeOrphanFolders) {
            Write-Output "Orphaned folders are kept: switched off in Kintsugi's settings."
        } elseif (-not $profilesRead) {
            Add-Failure 'Orphaned folders' 'the profile list could not be read, so no folder was removed'
        } else {
            foreach ($Folder in @(Get-ChildItem -Path "$sys\Users" -Directory -Force -ErrorAction SilentlyContinue)) {
                $FolderName = $Folder.Name
                $FolderPath = $Folder.FullName
                if ($WhiteList -contains $FolderName -or $ActiveProfilePaths -contains $FolderPath) { continue }
                if ($Folder.Attributes -band [System.IO.FileAttributes]::ReparsePoint) { continue }

                if ($DryRun) {
                    Write-Output "[DRY-RUN] Orphaned directory candidate: '$FolderName'"
                    $wouldRemoveFolders.Add($FolderName)
                    continue
                }

                Write-Output "[ACTION] Found orphaned directory: '$FolderName'. Purging..."
                Remove-Safely $Folder
                if (Test-Path -LiteralPath $FolderPath) {
                    Add-Failure 'Orphaned folders' "could not remove all of '$FolderName'"
                } else {
                    $removedFolders.Add($FolderName)
                    Write-Output "[SUCCESS] Removed orphaned folder: '$FolderName'."
                }
            }
        }
    } catch { Add-Failure 'Orphaned folders' $_ }
}
catch {
    Add-Failure 'Clean-up' $_
}

# ==========================================
# LAST PHASE: COMPONENT STORE CLEAN-UP
# ==========================================
# DISM /StartComponentCleanup can take an hour on a slow PC, so it runs after every other phase and is given only what is
# left of 50 minutes since the script began. The agent kills the script at 60 minutes, which used to lose the whole run's
# result when DISM came first. It is started without -Wait and not killed when the time is up: stopping a servicing
# operation half way is worse than letting it finish, so it carries on by itself. -WindowStyle Hidden, not -NoNewWindow,
# so it holds none of this script's output pipe and the agent is not kept waiting on it after the script ends.
try {
    Write-Output "`n--- Last phase: Component store clean-up ---"
    if ($DryRun) {
        Write-Output "[DRY-RUN] Would run DISM /Online /Cleanup-Image /StartComponentCleanup."
    } elseif (Get-Process -Name Dism -ErrorAction SilentlyContinue) {
        Write-Output "Component store clean-up skipped: a DISM process is already running."
    } else {
        Write-Output "Running DISM Component Cleanup (it gets what is left of 50 minutes)..."
        $dism = Start-Process -FilePath "$env:WINDIR\System32\DISM.exe" -ArgumentList "/Online /Cleanup-Image /StartComponentCleanup /Quiet" -WindowStyle Hidden -PassThru
        # Keeps the process handle, so ExitCode can be read after WaitForExit(ms) without -Wait.
        $null = $dism.Handle
        $leftMs = [int][Math]::Max(0, (50 * 60 - ((Get-Date) - $started).TotalSeconds) * 1000)
        if ($dism.WaitForExit($leftMs)) {
            if ($dism.ExitCode -ne 0 -and $dism.ExitCode -ne 3010) { Add-Failure 'Component store clean-up' "DISM exit code $($dism.ExitCode)" }
        } else {
            $minutes = [int]((Get-Date) - $started).TotalMinutes
            Write-Output "Component store clean-up is still running after $minutes minutes; it finishes by itself"
        }
    }
} catch { Add-Failure 'Component store clean-up' $_ }

$diskAfter = $null
try { $diskAfter = Get-SystemDisk } catch { }
$result = [ordered]@{
    dryRun              = [bool]$DryRun
    freeBefore          = $freeSpaceBefore
    freeAfter           = $diskAfter.FreeSpace
    size                = $diskAfter.Size
    failed              = $failed.ToArray()
    removedProfiles     = $removedProfiles.ToArray()
    removedFolders      = $removedFolders.ToArray()
    wouldRemoveProfiles = $wouldRemoveProfiles.ToArray()
    wouldRemoveFolders  = $wouldRemoveFolders.ToArray()
    stoppedSteps        = $stoppedSteps.ToArray()
}
Write-Output ("`n=== {0} ===" -f $(if ($DryRun) { 'PREVIEW COMPLETE (nothing was deleted)' } else { 'CLEAN-UP COMPLETE' }))
Write-Output ("RESULT=" + (ConvertTo-Json -InputObject $result -Compress))
