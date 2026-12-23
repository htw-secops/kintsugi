# The Windows agent

Loaded when Claude reads files under `clients/windows-agent/`. What the three agents share is in
`clients/CLAUDE.md`; this is what Windows forced to differ.

## Building and testing from a non-Windows machine

**Working on the Windows agent from a non-Windows machine.** It can't be built natively, but it can
be fully type-checked *and its unit tests actually run*, via Docker + mingw + Wine:

```bash
docker run --rm --platform linux/amd64 -v "$PWD/clients/windows-agent":/w -w /w <image> \
    cargo test --target x86_64-pc-windows-gnu
```

where `<image>` is `rust:1-slim` plus `gcc-mingw-w64-x86-64` and `wine`, with
`CARGO_TARGET_X86_64_PC_WINDOWS_GNU_LINKER=x86_64-w64-mingw32-gcc` and
`CARGO_TARGET_X86_64_PC_WINDOWS_GNU_RUNNER=wine`. The `-gnu` target rather than `-msvc` because
`ring`'s build script compiles C and the MSVC headers can't be shipped; both exercise the same
`#[cfg(windows)]` code and the same `windows-sys` bindings. This is worth the setup — it is what
caught the `winget list` parser silently reporting zero applications.

**On an Apple Silicon Mac, drop the `--platform linux/amd64` and use `--no-run`.** That flag is what
makes the above unusable there: under qemu, `gcc`'s own `collect2` takes a SIGSEGV part-way through
`ring`'s C or a build script's link step, and the failure reads as a compiler bug rather than as
emulation. It is also unnecessary for the half that matters. Debian's `gcc-mingw-w64-x86-64` is
packaged **for arm64 as well**, so the cross-compiler runs natively and emits x86_64 Windows objects
— the whole agent compiles and *links* with no emulation at all:

```bash
docker run --rm --platform linux/arm64 -v "$PWD/clients/windows-agent":/w -w /w \
    -e CARGO_TARGET_X86_64_PC_WINDOWS_GNU_LINKER=x86_64-w64-mingw32-gcc \
    rust:1-slim bash -c 'apt-get update -qq && apt-get install -y -qq gcc-mingw-w64-x86-64 \
        && rustup target add x86_64-pc-windows-gnu \
        && cargo test --locked --no-run --target x86_64-pc-windows-gnu'
```

`--no-run` is the whole difference: it type-checks every module *and* the `#[cfg(test)]` ones, which
is what catches a signature or an FFI declaration that does not exist, while stopping short of
executing an x86_64 PE — the one step that genuinely needs Wine and therefore emulation. Running the
tests still wants an amd64 host (or Rosetta rather than qemu: `colima start --vm-type=vz
--vz-rosetta`, or Docker Desktop's "Use Rosetta for x86/64 emulation"). Note the Windows agent also
**cannot be checked on the macOS host at all**, not even partially: `winreg` is an unconditional
dependency and its `compile_error!` fires before anything else is compiled.


## Identity, the serial chain, and the tray

**The Windows tray process holds no identity and makes no network call.** On macOS the per-user
process talks to the server directly and runs patches itself (Homebrew refuses to run as root). On
Windows every upgrade needs elevation, so patches move to the service anyway — and once they have,
the tray process has no reason to hold the client private key either. So it goes through
`queue.rs` for all three privileged things: *what's pending*, *patch this application*, *install
Windows updates*. The security property is the macOS queue's, strengthened: **a request never
carries anything executable.** An app-patch request names an application; the service independently
re-fetches that application's upgrade path from the server and verifies its signature before running
anything. The worst a forged request can do is start an already-approved upgrade early.


**One blank field is not one missing serial, and the Windows agent walks a chain.** The registry key
above is the value an administrator sees on the sticker, but it is routinely *absent* on hardware
whose `Win32_BIOS.SerialNumber` carries that same serial — so reading only the registry reported no
serial on a machine that plainly has one. `choose_serial_number` therefore tries, in order: the
registry serial, `Win32_BIOS.SerialNumber`, `Win32_ComputerSystemProduct.IdentifyingNumber`,
`Win32_BaseBoard.SerialNumber` (SMBIOS type 2, reachable *only* via CIM — the registry key exposes
the baseboard's manufacturer, product and version and no serial at all),
`Win32_SystemEnclosure.SerialNumber`, `Win32_ComputerSystemProduct.UUID`, and only then the
`MachineGuid`. All five CIM fields come from one PowerShell pass (`FIRMWARE_IDENTITY_SCRIPT`), read
lazily — a host whose registry value is populated never spawns it. `SMBIOSAssetTag` sits beside the
chassis serial and is deliberately *not* read: an asset tag is administrator-assigned and frequently
identical across a purchase batch.

The order is by how well each field identifies *this physical machine*, and the two rungs at the
bottom are where the reasoning is easy to get backwards. `MachineGuid` is **last**, not second: it
identifies a Windows *installation*, sysprep regenerates it, and an image deployed *without* sysprep
gives every clone the same one — which are exactly the machines whose SMBIOS serial is a placeholder
too. The SMBIOS system UUID outranks it because it is per-machine and set per-VM by every hypervisor,
but it needs its own screening (`PLACEHOLDER_SYSTEM_UUIDS`): the all-`F` form means "field omitted",
and `03000200-0400-0500-0006-000700080009` is a constant shipped by some VMware and Dell firmware, so
accepting it would enroll a whole fleet as one host.


**Widening that chain re-identifies hosts, and `identity::load` will not notice.** It reads the
certificate off disk and compares nothing, so a host already enrolled under a fallback identity —
its `MachineGuid`, or a placeholder that used to pass screening — starts sending the newly-found
serial in request bodies while presenting a certificate whose CN is the old value.
`[RequireAgentIdentity]` then 403s every authenticated route, permanently, while the host still looks
enrolled. The remedy is the documented one (delete `identity/` and let it re-enroll), but nothing
prompts for it and `self_update` delivers the change unattended. So before shipping any change to
what `serial_number` returns: check the Hosts screen for GUID-shaped or placeholder-shaped serials,
because those are precisely the hosts that will need re-enrolling.


**The Windows identity directory is SYSTEM and Administrators only, and a service running as
anything else cannot read its own identity.** `identity::restrict_identity_permissions` strips
inheritance and grants exactly `S-1-5-18` and `S-1-5-32-544`, once, inside `enroll` — there is no
repair pass re-asserting it, unlike Linux's `config::repair_directory_modes`. The failure mode is
quiet in a specific way: `icacls` reads as perfectly correct, because it *is* correct for the two
SIDs it names. Check `sc.exe qc KintsugiAgent` before believing an ACL. `install.ps1` pins
`obj= LocalSystem` on both branches now, but nothing stops a hardening baseline changing it later.

`identity::load` used to answer that with `None` — the same answer it gives a host that has never
enrolled — so the agent reported "this agent has not enrolled an identity yet", re-enrolled every
check-in forever, spent a certificate issuance on the server each time, and died on the *write*,
naming `agent.crt` (the first file written) rather than whichever read actually failed. It now
separates `NotFound` from every other error and refuses to start an enrollment it knows will be
refused. The remedy is to delete the identity directory **outright** rather than its contents:
`create_dir_all` then recreates it inheriting from the parent, which is what clears stale per-file
permissions.

**The state directory around it is locked too, and unlike the identity directory it is re-locked on
every service start.** `%ProgramData%`'s own ACL lets `BUILTIN\Users` create files and folders in
every subfolder, and the service reads several files there that do not exist until it first writes
them — so a standard user could plant `self-update-restart-pending` (self-update held off, the
service restarted at every check-in), a `policy.json` stamped in the future (never refreshed, and it
brands the SYSTEM consent dialog), a future `health-reported`, or an `identity\` of their own while
the documented remedy above has it deleted. `identity::restrict_state_directory_permissions` cuts
inheritance and grants SYSTEM and Administrators full control and `Users` read, which the tray needs
for `policy.json`, `checkin-schedule.json` and `self-service.json`; the queue's explicit `Users`
modify survives it, and the queue is the only place the tray writes. `install.ps1` applies the same
grants before putting anything in the directory, and `service::run_loop` re-applies them first thing,
because self-update never re-runs `install.ps1`. It stops new files only: one a user created earlier
is still theirs, so a host suspected of it needs those removed by hand.


## Windows Server: one check, and nothing patched by itself (IP-1128)

**`system_info::is_server` is the only answer to "is this a server", and it reads `ProductType`.** There used to be
three: the product name containing "Server" (disk clean-up, feature upgrades, the unattended install, printers, the
restart watch, Windows Update policy), `InstallationType` (`update_repair`'s catalog step) and WMI's `ProductType`
(`hardware_check`). Three readings of one fact can disagree, and the name is a display string Microsoft has renamed
before. `HKLM\SYSTEM\CurrentControlSet\Control\ProductOptions\ProductType` is where WMI's number comes from (`WinNT`
is 1, a workstation; `LanmanNT` and `ServerNT` are servers), it sits beside the key `operating_system` already reads,
and the tray asks it whenever the popup opens, so it is cached for the life of the process. `hardware_check` still uses
its own pass's WMI number when it has one, through `is_server_product_type`, so the rule is written once. **A value
that cannot be read is a PC**, and is logged, but is **not reported**: `server_answer` is `None` and
`RegisterHostRequest.isServer` is omitted, so the server keeps the role it has rather than turning a known server into
an end-user device over one failed read (Roman's review of #290): that keeps every end-user device behaving as it did whatever the registry
says, at the price of an unreadable server being treated the way every server was before. **Windows 10/11 Enterprise
multi-session (Azure Virtual Desktop) reports `ProductType` 3 and so counts as a server** although people work at it: no
tray cycle, no silent pass, no feature upgrade, no repair. The old checks called it a PC (its name has no "Server", and
its `InstallationType` is "Client"). Accepted because HTW runs no AVD; if it ever does, treat `InstallationType` "Client"
as a workstation in `is_server` rather than adding a second check beside it.

**On a server the agent starts no patching of its own.** Before, the tray's prompted cycle had no server check at all:
an RDP login got the patch dialog, and when the delays ran out it patched and restarted the server mid-day. And the
service's silent pass patched every closed application each hour. Now:

- the tray's tick (`what_to_start` in `main.rs`) starts only an administrator's forced run: no due cycle, no dialog,
  no retry, and it never asks `presence` whether a prompt could be seen;
- "Install updates now" is greyed, and the status line says "Kintsugi patches this server from the admin console"
  (`tray_menu::patch_line`), except while a forced run shows its own progress;
- the service's silent pass (`silent_pass_hold`) returns before anything, the no-restart Windows updates included;
- the hourly browser update pass (`browser_probe::server_hold`) starts no Chrome or Edge updater.

**Priority updates need no gate of their own.** `priority_updates` only orders an install something else started (the
prompted cycle, the unattended install, a forced run); it never installs. On a server the first two are already closed,
so the only install it can order there is an administrator's forced run named `Windows`, which keeps its order.

Unchanged, deliberately: forced runs from the admin UI (the tray's and `run_forced_patch_runs_unattended`), software
titles, inventory, the Windows update search and its report, restart-needed reporting and the remote shell. Every
earlier "never on a server" rule (the unattended install, feature upgrades, disk clean-up, BIOS and drivers, repair
installs, printers, Windows Update policy) stays as it was, now asking `is_server`. The agent sends the answer as
`RegisterHostRequest.isServer`, and the server keeps it as `Host.Role`. How a server *is* patched (anytime, a weekly
window, or only on request) is the server's decision, not the agent's: see the next section.

## The server patch run: the server says when, the service does it (IP-1131)

**The service patches Windows Server only when the check-in answer says `serverPatching.patchNow`.** The Kintsugi server
decides it at every check-in from the server's mode (Anytime, a weekly window in an IANA zone, Manual), a waiting Do now
and maintenance mode (`ServerPatchDecision.PatchNow`), and sends it only to a server. The agent never repeats the rule:
the GCP VMs run on UTC, and the window written twice in two agents was the design rejected. Absent (an older server) or
false is no run, so a server stays as hands-off as IP-1128 left it. A PC ignores the field whatever it says
(`server_patch::should_run`).

**A run** (`Agent::run_server_patch`, last in `run_loop` after the hourly check-in, never after "Check In Now", which gives
up long before a run ends) is `server_patch::run`, one pure sequence shared byte for byte with the Linux agent:

1. Windows quality updates through the ordinary WUA install (`RequestHandler::install_os_updates`), whose script skips
   the Upgrades category, so a feature upgrade is never part of it;
2. every pending application on the verified work list, upgrades only (titles are `act_on_assigned`'s), **without** the
   silent pass's "is it open" check, each through `patch_application`, which re-verifies and reports it;
3. the finish time written to `server-run-finished` in the state directory, before any restart, and sent as
   `serverRunFinishedUtc` in every later registration, which is how the server clears Do now and shows Last patched;
4. `shutdown /r /t 60` (`os_update::restart`), **only if `os_update::reboot_pending()`**. No restart policy, no prompt:
   a server's restart was decided when the administrator chose its mode.

**One restart per need, never one per run** (review finding 1): a run that orders a restart keeps the time it did in
`server-run-restart-ordered` beside the finish time, and `server_patch::restart_decision` orders no second restart while
the OS still asks for one, whether the host has booted since (the flag outlived the reboot: logged, and left to an
administrator, who sees Restart Needed) or not (one is already under way). The guard is saved before the order (a `systemctl reboot` can stop the agent before a
later write) and removed if the order is refused, and it clears as soon as a run finds no restart needed, checked
**before** the installs: in Manual or Window mode no run may come between the reboot that met the need and the next Do
now, and a guard left over would skip the restart that run's updates really need. Without it a
server in Anytime mode, or inside its window, would restart every hour on a flag a restart cannot clear: a CBS or Windows Update key left by a failed or rolled-back update, which `reboot_pending` reads with no boot-time check.

Failures are reported exactly as on every other path, and a failed step does not stop the next. It keeps the service's
usual holds (`server_run_hold`): maintenance (which the server already folds into `patchNow`), a self-update waiting for
the service to restart, Windows shutting down or a restart already counting down, and a `wusa` from an earlier repair
still installing. Because the restart is only-if-needed, running at every check-in (Anytime, or every hour inside a
window) does no harm. Everything else a server stands down from stays down: feature upgrades, disk clean-up, BIOS and
drivers, repair installs, printers, the Windows Update policy and restart-policy prompts.

**The service also sends `lastBootUtc`** (`system_info::last_boot_utc`: the clock less `GetTickCount64`) on every
registration, server or not, which the Servers view shows as uptime, so an administrator can see whether a run restarted.


## Watchdog: jobs for children, a restart for a stuck loop (IP-1336)

**Scripts and installers the agent times out run in a Windows Job Object (`job.rs`), on chosen paths only.** At the timeout
`job::kill_job` ends the whole job *and then* `kill_tree` does what it always did. A job holds every descendant whatever
happens to its parent; `taskkill /T` walks from the process the agent started and cannot reach a grandchild whose parent
has gone (IP-1273 item 16: a PC sat 1 h 45 min behind an orphaned third-party uninstaller). `KILL_ON_JOB_CLOSE` means
**anything the script leaves running is killed when the script returns, and when the agent exits** (a self-update restart,
a crash, the watchdog's own exit). So an action script (`upgrade::run_bounded` with a timeout) must finish its own work:
`Start-Process` without `-Wait`, or a detached helper, does not survive it. Upgrades (timeout `None`) are
`Command::output` with no job and are unaffected.

*In a job:* `upgrade::run_bounded` with a timeout (action scripts and `run_package_manager`), and the opt-in
`os_update::run_powershell_within_job`, used only for `update_state::collect` and `security_install::crowdstrike_signature_ok` (the CrowdStrike
installer's signature and, since IP-1342, Falcon's cached uninstaller's), which start nothing. *Never in a job:* `os_update::run_within` and so `run_powershell_within` and the file form, which carry
servicing work that is meant to outlive its script: the repair install's setup (SetupHost, which "carries on by itself" after
its timeout and survives a service stop), DISM repairs, `wusa`, and the disk clean-up's `DISM /StartComponentCleanup`
(`disk_cleanup.rs`, IP-1210). Put a new caller in a job only if it starts no servicing child. If the job cannot be made or the
child cannot be assigned, that is logged and the child runs as before. Limits: the child is assigned just after it starts, so a
grandchild started in that instant is outside; an MSI install runs in the Windows Installer service, which is nobody's
descendant.

**A service loop that stops moving restarts the service (`watchdog.rs`).** `service::run_loop` records each pass
(`watchdog::mark_pass`, beside the location scheduler's); a thread checks every 5 minutes and, when no pass has been made
for more than **3 hours**, logs "watchdog: the service loop has not moved for <n> minutes; restarting the service" and
calls `process::exit(1)` without reporting Stopped, which the service control manager counts as a failure. The three hours
count from the latest of the last pass, the last time the watchdog's own one-second tick saw a gap over 120 seconds (the PC
slept, the loop's own wake rule; unsure means wait), and the last time `restart_watch::servicing_under_way` was true: a
four-hour feature upgrade is not a hang, so the watchdog never restarts while Windows servicing runs. The decision is the
pure `watchdog::stuck`.

**The failure actions that make that a restart are set by the agent too** (`watchdog::ensure_failure_actions`, every
service start, after the watchdog thread is running so a hung `sc.exe` is itself watched, idempotent through `sc.exe qfailure`, logged once when changed): `reset= 86400`, restart after 60 s, 60 s and
300 s, the very values `install.ps1` sets, so a PC installed before it gets them and the two never disagree.

**The tray's own forced-run poll is not watched.** Somebody is signed in then, the server's "Patch now not picked up" cause
(IP-1333) tells a person, and this restart takes the tray's helpers with it. Not built: killing a `Restart-Service` that
hangs (the agent's own stop already reports StopPending).

## Self-update and restarting the service

**The Windows service cannot restart itself, and the hand-off that does it has to be watched.** A
process that stops its own service is killed by that stop before it reaches the start, so
`self_update` spawns the *newly installed* binary as `kintsugi-agent.exe --restart-service`
(`self_update::run_restart_helper`), which stops the service through the SCM, waits for `Stopped`
for as long as a check-in can take, starts it, and logs every step to `service.log`. It used to be a
detached PowerShell running `Restart-Service -Force -ErrorAction SilentlyContinue`, and that left a
host on 0.5.2 for days with a 0.7.0 binary beside it, its tray (restarted separately, by `schtasks`)
on the new build and every "Check In Now" timing out because a 0.5.2 service does not know that
request kind. Two independent faults, neither of which logged anything: `DETACHED_PROCESS` gives
PowerShell no console and null standard handles, which its console host does not reliably start
under; and `Restart-Service` waits exactly two seconds for `Stopped`, then errors out — never
calling `Start` — unless the service is reporting `StopPending`, which this service's control handler
did not do while its loop polled the shutdown flag every two seconds. Three things now hold. The
control handler in `main.rs` reports `StopPending` (`service::STOP_WAIT_HINT`), which is also what
makes `install.ps1`'s own `Stop-Service` reliable; `self_removal`'s PowerShell helper, which cannot
be the native binary because it deletes it, runs with `CREATE_NO_WINDOW` and `NUL` handles instead.
And the install writes `config::self_update_restart_marker_path()` before handing off, which the
service deletes on every start — so a check-in that finds it is, by construction, the displaced
build still running out of `kintsugi-agent.exe.old`, and re-issues the restart instead of trying to
move a file it is executing. The tell for a host in that state is the hourly
`could not move the running binary aside to ...kintsugi-agent.exe.old: Access is denied` line; hosts
wedged by a release before this one need `Restart-Service KintsugiAgent` by hand.

**The leftover `.exe.old` is deleted at service start and again at every check-in.** An antivirus
scanner or indexer can hold the file open at the one moment the start-up attempt runs, and the old
code never tried again, so it stayed on disk until the next self-update.
`self_update::retry_clean_up_previous_update` does the retry, and skips it while the restart marker
exists: this process is then the displaced build running out of that file, and only a real service
start (which also removes the marker) proves the restart happened.

**The tray task starts the tray 30 seconds after sign-in and again every minute, so a crashed tray is back within a minute.**
`install.ps1` gives the logon trigger a repetition of one minute with no end, and the task's
`MultipleInstances IgnoreNew` makes each repeat a no-op while the tray is running. Task Scheduler's own
"restart if the task fails" setting (`-RestartCount`) was tried first and does not work for this: on
Windows 11 build 26300 it did not relaunch a process that was killed, nor one that exited with an
error, whether the task was started by hand or by a trigger. A trigger repeating every minute did
relaunch a killed process within 30 seconds and never ran two copies. That test used a time trigger and
the current user's account; the real form, a logon trigger on the `Users` group, was confirmed on the
HP test PC on 30 Nov 2026 (IP-993): a killed tray was back 40 seconds later. Only `install.ps1` registers
the task, and `self_update` only runs `schtasks /End` then `/Run`, so hosts installed before the
repetition existed (19 Nov 2026) kept a trigger with none. The service now brings the trigger up to
date at every start (`self_update::refresh_ui_task`, which holds `install.ps1`'s two values: change
both together), replacing only the trigger, so a running tray keeps running.

**The tray never exits because its icon could not be added** (IP-993). The logon task used to start
it two to six seconds after sign-in, before Explorer had made the taskbar, and `tray_menu::run`
treated the one failed `Shell_NotifyIconW(NIM_ADD)` as fatal: exit code 1, task result `0x1`, and
nothing in `agent.log`, because an error returned from `main` goes to a console this windowed process
does not have. On a host with no repetition that was no icon and no prompts for the whole session,
at every sign-in. Now a failed add is logged once with the Win32 error and retried every two seconds
(`show_icon`), the icon is added again whenever Explorer broadcasts `TaskbarCreated` (it restarted,
or rebuilt the taskbar for a DPI change), the trigger waits 30 seconds, and `run_ui_agent` logs
whatever ends the process. Balloons asked for before the icon exists are lost.

**Whether the tray is running is reported on every check-in, because nothing else would say** (IP-994,
0.38.0). A PC whose user has no tray has no icon and no prompts while its service checks in as
usual, so it read healthy. `presence::console_tray_running` looks for a `kintsugi-agent.exe` in the
console session whose token is not SYSTEM's: the remote-control session helper is the same
executable in the same session, as SYSTEM. It sends `trayRunning` only when it can tell, and never
within `TRAY_START_GRACE_SECS` of the sign-in, so a tray the logon task has not started yet is not
"missing". `kintsugi-agent.exe.old` counts as the tray too: a self-update moves the running binary
aside under that name and the image path Windows reports follows the rename, which the HP test
laptop showed as a running tray reported missing. The same answer goes to `tray-status` in the state
directory, the words `running` or `missing`, written only when known: NinjaOne's daily script reads
it to stop the `kintsugiAgent` field reading Active (see `install.ps1`), so those two words are a
contract with a script outside this repository. Only the console session is checked; an RDP-only
user is not reported.


## Remote control: the service, the SYSTEM session helper, and the pipe

**The other two agents need a different design, and Windows now has it.** On macOS the per-user
process holds the fleet identity, which is exactly what remote control needs — the screen and
keyboard belong to a GUI session the root daemon does not have. On Windows the per-user half holds no
identity and makes no network call at all, so it cannot open a socket; and the service, which does
hold the identity, cannot reach a desktop at all because of session 0 isolation. Neither half can do
this alone.

So Windows splits it, and `remote_ipc` is the boundary: the **service** holds both WebSockets and
relays bytes, a **session helper** does the asking, the capturing and the input, and a named pipe
joins them. The rejected alternative was handing the certificate and key to a per-user process so it
could behave like macOS — that would put the fleet private key in the address space of a process
running as whoever is logged in, which is precisely what the identity directory's ACL exists to
prevent.


**The helper runs as SYSTEM inside the user's session, and both halves of that are load-bearing.**
The first cut put this work in the tray process, and it could not answer a UAC prompt — the single
most common thing a support session needs. Two separate Windows rules stood in the way. `SendInput`
cannot reach a window at higher integrity than the sender, so an elevated installer could be watched
and not clicked. And a UAC prompt is drawn on a *different desktop object* (`Winlogon`), which a
thread attached to `Default` can neither read nor write — so the screen froze on the last frame until
somebody answered at the machine.

`session_launcher` therefore duplicates the **service's own** token, moves the copy into the console
session with `SetTokenInformation(TokenSessionId)` — which needs `SE_TCB_NAME`, so only SYSTEM can do
it — and launches the helper with it. `WTSQueryUserToken` is deliberately *not* used to build that
token: it would give the user's own token and a medium-integrity process, back where the tray was.
`remote_desktop` then keeps the capture thread attached to whichever desktop has input, following
Windows onto the secure desktop and back.


**Reading "a SYSTEM process doing input injection" as a step backwards gets it exactly wrong.** It is
a net improvement on three counts. It exists only while a session runs, spawned by the one process
holding this host's identity and only after the server asked. The pipe now has no interactive user on
either end, so its ACL grants Local System and Administrators and **nothing else** — which deletes,
rather than mitigates, the attack the tray design had to reason about, where a local process races to
answer a consent request and feeds the operator a fabricated screen. And the consent dialog is now a
SYSTEM-owned window, so UIPI works in our favour: user-level malware can neither click it nor
suppress it.


**`install.ps1` pinning `obj= LocalSystem` is now load-bearing twice over.** It was already needed so
the service could read the identity directory; it is now also what makes `SE_TCB_NAME` available, and
without it the helper cannot be launched into the session at all. A hardening baseline that moves the
service to a virtual account breaks remote control specifically, and the error names the privilege.


**Thread layout in the helper is dictated by one rule**: `SetThreadDesktop` refuses a thread that
owns any window. So the capture-and-input thread creates none and can follow desktops; the consent
dialog, the session banner and the support chat each get their own thread and attach once. The capture must also be
**rebuilt** on a desktop switch — its device contexts belong to the desktop they were made on, and a
stale one yields frames of the desktop the user is no longer looking at.


**The indicator moved from the tray to a banner, and that is an upgrade.** A `SYSTEM`-owned bar at
the top of the screen with an "End session" button is visible without being looked for, where a tray
item has to be clicked to be found — and UIPI stops a medium-integrity process clicking it *or
closing it to hide that a session is running*. The tray's remote-session entries were removed rather
than kept alongside, so there is one source of truth about whether a session exists.


**Windows reachability now follows the console session, not a connected process.** With capture in a
helper that exists only during a session, "a tray is connected" is gone as a signal, so the service
asks Windows: `console_session_with_user` is `WTSGetActiveConsoleSessionId` plus a
`WTSQueryUserToken` probe, and the control socket is held open exactly while the answer is yes. A
locked screen still counts, which is correct — the consent dialog appears on the lock screen, and if
nobody is there it times out and is recorded as a timeout.


**One restriction is left on Windows and no process can fix it.** While the secure desktop has input,
only that prompt is usable — that is what a secure desktop is *for*. The consent dialog says so, and
the elevated-window wording it used to carry is gone, because that gap actually closed.


**Windows captures with GDI, not Desktop Duplication, and Remote Desktop is why.** DXGI Desktop
Duplication is the modern API and gives dirty rectangles for free, but `DuplicateOutput` returns
`DXGI_ERROR_UNSUPPORTED` in an RDP session — and a fleet agent is very often reached over RDP, so the
modern API fails precisely on the hosts an administrator is already logged into remotely. `StretchBlt`
from the desktop DC works in both. The costs are named in `screen_capture`: no hardware video
overlays, some layered windows missed, and the cursor has to be drawn in by hand because `BitBlt`
does not include it.

**The remote shell's environment is a named list, not the service's block and not near-empty.** The
ConPTY shell starts from an empty block (so it inherits nothing the SCM started the service with),
then `remote_control::shell_environment` adds `SystemRoot`, `SystemDrive`, `ProgramFiles`, `PATH` and
each name in `SHELL_ENV_PASSTHROUGH` that the service has set (`COMPUTERNAME`, `windir`, `TEMP`,
`TMP`, `ProgramData`, `PATHEXT`, `ComSpec`, `PSModulePath` and so on). Windows' own tools need them:
`shutdown.exe` reads `COMPUTERNAME` and exits 203 without it, ordering nothing (it looked like a
restart that never happened), and `reg.exe` would not run until `PATHEXT` was set. Not the whole
block, because the service's environment can carry Kintsugi's own variables
(`PATCHING_AGENT_API_BASE_URL` and the like) that a person in the shell has no need of. Add a name to
the list, not a pass-through of everything.


## Remote control: Ctrl+Alt+Del, pasted text and the support chat

**Ctrl+Alt+Del is raised by the service with `SendSAS`, and the agent sets the policy that allows
it.** Windows ignores an injected Ctrl+Alt+Del — that is what makes the sequence trustworthy — so the
helper's `SendInput` cannot deliver it. `SendSAS` works for a *service*, so `remote_control::relay`
takes `secure-attention` off the session socket rather than forwarding it, and only while a screen
session has a helper. It is loaded from sas.dll at run time (windows-sys does not bind it), from
System32 only, since a bare name would let a DLL planted beside the executable run as SYSTEM. Even a
service is refused, silently, unless `HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System`
`SoftwareSASGeneration` allows services, so `secure_attention::raise` widens it on a press and never
otherwise: unset or 2 becomes 3, 0 becomes 1. **Unset is not 0**: it means "Ease of Access on the
secure desktop", which is how the sign-in screen's on-screen keyboard presses Ctrl+Alt+Del, and
writing 1 over it would take that away. A Group Policy that sets the value takes it back at its next
refresh, which is the organisation's call. `SendSAS` returns nothing, so the log can say only that it
was called.

**Pasted text is typed as characters, the opposite of every other key.** A key press is a scan code
so the host's layout decides what it means; a paste is somebody wanting particular characters, so
`KEYEVENTF_UNICODE` sends the UTF-16 units and no layout is consulted. Newline and tab are real Enter
and Tab presses — a dialog's default button reads `VK_RETURN`, not a typed character — and `\r` is
dropped, so CRLF is one Enter, along with every other control character — an Escape typed into a
dialog would dismiss it. Held keys are released first (a Shift left down would make the paste's Tab
a Shift+Tab), and keys, clicks and scrolls arriving while a paste is still being typed wait their
turn in the same queue (`Pending`), or an Enter pressed after a paste would submit the field before
the paste had finished. It goes out `TYPED_CHARS_PER_PASS` characters per pass of the helper's
loop rather than in one `SendInput`, which would outrun a slow application's 10,000-message queue and
freeze the picture, and on that loop's thread because it is attached to the input desktop — which is
what lets a paste reach a UAC credential prompt. `release_all` drops whatever is still queued, and a
desktop switch calls it *before* rebuilding the capture, which can fail: otherwise the rest of a
paste meant for Notepad would land in the UAC prompt that had just appeared, its newlines pressing
Enter on it.

**The support chat belongs to the helper, on a thread of its own like the banner, for the banner's
reasons** — it owns a window, so it cannot be the capture thread, and it stays on `winsta0\default`.
It is created hidden with the session; the administrator's first message shows it *without* taking
focus (they may be typing into something on this screen), the banner's **Chat** button shows it
*with* focus, its close box only hides it, and it is destroyed with the session. The loop reaches it
by channel plus a posted `WM_APP`, and drains what the user sent every pass into `IpcMessage::Chat`,
which the service forwards verbatim exactly as it does `DisplayInfo`. Being SYSTEM-owned, UIPI keeps
a medium-integrity process from typing into it, so malware cannot speak to the administrator as the
user. Its transcript and input are stock EDIT controls inside a `popup`-drawn frame, kept for the
caret, copying (a link the administrator sends) and screen readers that drawing by hand would lose.


## "Patch now" for the operating system: a forced run named `Windows`

An administrator's "Patch now" from the admin UI's Patch Health screen reaches this agent as an
ordinary forced patch run (`forced_patch_run`), with the application name `Windows` — the same name
a failed Windows update is filed under (`os_update::OS_FAILURE_APPLICATION_NAME`). No server change
carries it: `RequestForcedPatchRunsCommand` takes any name. `patch_cycle::run_forced` is where the
name means something. It is the only forced run that installs the Windows update (`Plan::narrowed_to`
drops it for an application's run, on purpose), and the only one that restarts the host — and only
when Windows says the update it installed needs it (`$installResult.RebootRequired`, read back from
the install script's output as `os_update::InstallOutcome::reboot_required` and carried to the tray in
`queue::reboot_required`). A Defender definitions update, the commonest thing Windows Update has
pending, never needs one, and a restart for a signature file is a cost with nothing bought.

**The host decides whether anybody is there, not the server — and the warning and the restart are
two different questions.** The *warning* before the install is a tray notification in one session, so
`presence::obstruction()` — locked workstation, display off, screen saver — is read when the run
starts: somebody who would see it gets five minutes; a screen nobody would see it on gets none, since
installing closes nothing (`forced_os_warning`). The *restart* closes every session's open work, so a
locked screen there is somebody with work open, not an empty desk. It is decided after the install,
right before restarting, never from the one check before an install that can take an hour. An
application's forced run is unchanged: it warns whatever the screen is doing.

**The restart is a queue request of its own** (`queue::RequestKind::Restart`), because the service is
the side allowed to restart the machine and the tray is not. The queue directory is writable by every
local user, so **the request is a prompt, never an instruction**, and the service decides whether and
when for itself (`queue::restart_decision`, pinned by tests):

- Only within `RESTART_AUTHORISATION_WINDOW` of a Windows update *the service itself* installed
  reporting `RebootRequired`, and once per install (`queue::RestartAuthorisation`, in the service's
  memory, never on disk). A request planted at any other time restarts nothing.
- Across **every** interactive session, read from session 0 (`presence::logged_on_sessions`,
  `WTSEnumerateSessionsW` + `WTSSessionInfoEx`), not just the requesting tray's — on a shared machine
  a switched-away user's tray must not restart the machine under somebody else. Anybody logged on
  but locked, disconnected or unreadable defers the restart (the update finishes at the next one);
  everybody at their desk gets `RESTART_DELAY_ATTENDED` (five minutes); nobody logged on at all gets
  `RESTART_DELAY_NOBODY_LOGGED_ON`. Failing to enumerate sessions defers.
- The request's body (a delay, which trays before 0.12.7 needed to send, and this one still sends for
  an older service) is ignored. No delay below `MIN_RESTART_DELAY_SECONDS` (60) or above
  `MAX_RESTART_DELAY_SECONDS` reaches `shutdown.exe`: `os_update::restart` refuses it as a last line,
  because `/t 0` closes every application at once with nothing saved.

The tray re-reads its own session's `presence::obstruction()` right before asking too, and on either
side's deferral tells the person to restart when convenient. The service runs a fixed
`shutdown.exe /r /t N /c <fixed message>`, so Windows shows its own countdown to whoever is signed in.
Whoever is at the machine can still `shutdown /a` — this is notice, not a lock. All of this is the
tray's path, while somebody is signed in; for a host nobody is, see "Patch now with nobody logged on".

The macOS and Linux agents do not act on this yet, which is why the admin UI only offers it for
Windows hosts: a forced run named `macOS` or `Linux` would match nothing there and be dropped quietly.

**`os_update::reboot_pending` reads the restart state live from the registry** (Component Based Servicing
`RebootPending` and Windows Update `RebootRequired`), so it also sees a restart left by an install this
agent never ran. `PendingFileRenameOperations` is left out on purpose: antivirus, Office and browser
updaters keep it non-empty most of the day, and the dialog states a pending restart as a fact. The confirm
dialog puts that fact in front of its usual sentence, never in place of it. Not run under Wine: the registry code is compile-checked only.

**The restart state is reported to the server, and only reported.** Every check-in sends `restartRequired` and
`restartBecause` (`service::RegisterHostRequest`, the same two fields the Linux agent sends), read live from those two
keys through `os_update::restart_state`, and straight after an install `os_update::report_patched` sends them too,
taking the install's own "a reboot is required" as a reason even before Windows has written the keys. An explicit
`false` is how the server learns the host restarted, so it is sent only when both keys were read and are absent. A key
that cannot be read (anything but "not found": access denied, an I/O error) is unknown: with no other key saying yes,
`restartRequired` is left out and the server keeps what it knew, because a `false` would clear a real pending restart
and its "since" time. A `true` stands even if the other key could not be read. Nothing here restarts the host.

## The restart policy, a dry run until it is switched on

`restart_policy.rs` decides when to ask, warn and restart a host that is waiting for a restart (pure, no side effects),
and `restart_watch.rs` runs it in the **service** once a minute against the real machine. **Until it is switched on it only
logs**: lines starting `restart policy (dry run):` in `agent.log` say what it would do, and nothing is shown or restarted.

**Two switches, each on where the fleet's rollout says so or where this host's own file exists.** The rollout is the admin
UI's Restart Policy page ("Switched on": Off, reminders only, or reminders and restart), sent in every check-in answer as
`restartPolicy.rollout` and saved with the rest of the policy (`restart_config::current_rollout`, read from the saved file on
every call). `prompts`/`enforce` turn the prompts on (`restart_watch::prompts_enabled`); only `enforce` lets the policy
restart the host (`enforcement_enabled`). The files `restart-prompts-enabled` and `restart-enforcement-enabled` in the state
directory still switch one host on alone, for a pilot, whatever the rollout says. An unknown word, or a server that sends
none, is Off, so neither a newer server nor an older one can make this agent restart more than it was told. The scheduled
patch cycle installs Windows updates and never restarts (`patch_cycle::execute`'s `restart_after_os` is false there), so
with NinjaOne's patching off it is this policy's deadline that restarts a PC; without the rollout on, a PC that installed
an update waits for its user. The
engine lives in the service, not the tray, because the deadline is enforced with no tray running and only the service
can restart the host. It reads: a restart needed (`os_update::reboot_pending`, or up for the policy's `maxUptimeDays`); idle, from each session's last input
(`presence::idle_seconds`, `WTSINFOEX_LEVEL1.LastInputTime`; nobody logged on is idle, unreadable is busy); a call, from
each signed-in person's camera and microphone records under `HKEY_USERS\<SID>\...\CapabilityAccessManager\ConsentStore`
(started, not stopped, and under 12 hours old, so a crashed program's leftover is not a call); device local time
(`GetLocalTime`); and whether this is a Windows Server (excluded). A cycle ends only after the flag has been clear for
two ticks, so one unreadable key cannot restart the deadline. State is `restart-policy.json`, written by the service.

**A cycle opens only after 15 readings in a row (`OPEN_AFTER_TICKS`, IP-1221).** Windows holds its restart key
(CBS `RebootPending`) for 25 s to 9 min 5 s while it services itself, then drops it with no restart: on one PC on 15 Dec
2026 that happened 13 times in a working day, and each one used to start a cycle and a reminder on the first one-minute
reading, so the person restarted five times for nothing. 15 clears the longest blip seen. A real pending restart stays
until the reboot, so the wait costs nothing; it is `CLEAR_TICKS_TO_END`'s idea at the start. `advance` counts readings,
not time, in `Saved::pending_ticks` (with `pending_since`, the first reading's time, both `#[serde(default)]` so a file
from an older agent loads), so a run that spans a sleep is not mistaken for a long one. While counting there is no cycle,
view, notice, order or policy step. The cycle then opens with `required_at` at the *first* reading, so the debounce never
moves a real restart's deadline. A run that stops short is logged once ("Windows asked for a restart for N minute(s),
then stopped; no reminder") and forgotten. The debounce is only where a cycle opens, not in `snapshot()`: an open cycle
still ends on two clear readings. Accepted costs: a restart Kintsugi's own install needs is reminded 15 minutes later, the
quiet-hours restart of an idle PC waits 15 readings too, and the admin UI may still show "Restart needed" for a blip,
because registration reads the key directly.
**The prompts are the tray's half, and off unless switched on as above** (a standard user cannot write the file, and the
saved policy is written by the service). The service answers these on the restart worker's own thread (`restart_watch::spawn_worker`, with the
minute tick), not `run_loop`, which a check-in or patch can hold for many minutes. Every 30 seconds the tray's poll
thread (`restart_prompt::spawn_ui`; cards are shown by a second thread, so "presenting" keeps being reported while one
is up, and the reminder and final warning are held while presenting) sends a `RequestKind::RestartPrompt` request, `"poll"` or `"poll presenting"` (whether the person has a full-screen app
or is presenting, `SHQueryUserNotificationState`, which only their own session can read; the service counts it as a call
for three minutes), and gets a JSON `restart_prompt::Reply` back: nothing, the reminder (Restart now, In 1 hour, In 4
hours, Tonight), the final warning (30 minutes, says WSL, Docker and virtual machines will close, with "I'm busy: 24
hours" while the one extension is unused, and never when the policy's extension is 0) or the countdown (five minutes, Restart now only; closing it brings it straight
back, and it does not tick live). The service leaves the screen in `restart-policy.json` (`Saved::view`): a reminder is
collected once, the final warning at most every five minutes, the countdown every time. A choice is another
`RestartPrompt` request (`restart-now`, `snooze-1h`, `snooze-4h`, `snooze-tonight`, `busy`) and **is a prompt, never an
instruction**: it is honoured only while a cycle is open, a snooze never reaches past the final warning, the extension
is once per cycle and logged, and **Restart now goes through `queue::restart_now_decision`** (Windows' own countdown, and a
locked, disconnected or unreadable session on a shared machine defers it). **When theirs is the only signed-in session,
that countdown is Windows' one minute** (`MIN_RESTART_DELAY_SECONDS`, never `/t 0`), not the five minutes the admin's
"Patch now" restart gives everybody at the desk (`queue::restart_decision`, `RESTART_DELAY_ATTENDED`, unchanged). Until
IP-1180 (11 Dec 2026) Restart now shared that rule, and a person setting up new PCs, which restart several times, saved
and closed everything, clicked it, and waited five minutes each time: they asked, after a card telling them to save their
work, so five more minutes was only waiting. A second person at the desk did not click anything, so they still get five. `agent.exe --preview-popups` shows the three cards on
any Windows PC.

**The policy restarts the host itself only when enforcement is switched on** (the rollout `enforce`, or
`restart-enforcement-enabled`; the rollout back to Off or the file deleted is the kill switch, checked again right before
every restart and every second during Windows' last minute). A quiet
restart (idle, quiet hours, no call) and the forced restart at the deadline go through `os_update::restart`
(`shutdown.exe /r /t 60`, so Windows shows its own last minute) on the policy's own authority, **not** through
`queue::restart_decision`: that one only restarts within ten minutes of an install the service ran and defers for a
locked or disconnected session, which is the quiet restart's whole case, and by the deadline the person has had the hourly
reminders and the final warning.
What stands in the way instead: **a forced restart needs the prompts on** (nobody was warned otherwise); **a restart is
never ordered before the person has had a whole countdown**, so a laptop that slept past its deadline wakes to a fresh
five minutes (`Saved::warned_since`) and not to an instant restart; an order is not repeated for ten minutes while
Windows counts down; **neither the policy's restart nor the reminder's Restart now happens while Kintsugi itself is
downloading or installing Windows updates** (`servicing_under_way`: the install mark, the hourly pre-download's mark
`update_download::running`, a feature upgrade, a repair install, a `wusa`).
Both run on the restart worker beside the service thread, and on Patch Tuesday, 9 Dec 2026, PCs were restarted under their
own install and ten filed "A system shutdown is in progress"; the policy's restart is ordered at the next tick after the
install, and Restart now tells the person to restart once it has finished. **Nor is any card or Windows message shown
meanwhile** (`Snapshot::servicing`, read only while a restart is pending): later that morning a person restarted from the
Start menu sixteen minutes into Kintsugi's install and cut it short, so while one runs the policy is not stepped at all, a
reminder that falls due is raised after it, and a warning seen before it no longer counts (a deadline passed meanwhile is
a fresh countdown afterwards). A countdown already on screen when an install begins stays up until its time; the tray
holds it, not the service. The other order is held too: no install starts
while a restart the service ordered counts down (`os_update::restart_under_way`), because Windows refuses an update
search for the whole countdown, not only once it goes off; that refusal is not filed as a failed update. And the report credits the policy (`Method::Quiet` / `Forced`) when the restart follows an order. A
host whose tray is not running gets the same reminder and warnings as a plain `msg.exe * /TIME:300` message from System32
(Pro, Enterprise and Education only, no buttons; a toast would need the person's own session), at most one every five
minutes.

**The numbers and the department's treatment come from the server** (`restart_config.rs`). Each check-in answer carries this
host's resolved policy (`restartPolicy`, the server's `HostRestartPolicyDto`; the department is applied there and never
sent), which the service saves in `restart-policy-config.json`; the minute-by-minute watch and the prompt answers read that
file, so they need no network, and a server that sends none (an older one) leaves the agreed defaults. **The deadline is in hours**
(`deadlineHours`, 1 to 1440, from 0.78.0): an RMM's 8 hours is a working day, which whole days could not say. The server
still sends `deadlineDays` rounded up beside it, because an agent before 0.78.0 requires that field to parse the answer at
all; this one reads the hours and falls back to the days only when they are absent or out of range. **Shortening the
deadline makes every PC that has already waited longer overdue at once**: `RestartPolicy::step` gives a fresh final
warning only to a cycle it sees for the first time, so a cycle already open goes straight to the five-minute countdown at
the next tick. Every value is held
to the server's own limits one by one and falls back alone, so an unreadable quiet-hours window cannot stop the rest of
the policy applying. Three treatments: **standard**; **exempt** (no prompts, no restarts); and **advance-notice** for
departments such as developers and IT, whose long-running work a surprise restart can undo: every reminder names the exact
time of the restart in the device's own clock ("Fri 5 Dec at 02:00", the deadline: the restart is at the deadline itself), one **heads-up**
goes out `advanceNoticeHours` before the deadline whether or not the reminders are snoozed, the department may have a
deadline of its own, and **it is never restarted silently before that time**, so the announced time is the time. The
warning, the countdown and the forced restart at the deadline are as for everyone.

**The restart is at the deadline, and the warning and countdown run before it** (IP-1331). `deadline_hours` after the
restart became necessary is the restart; the final warning appears `final_warning_minutes` before it and the countdown that
cannot be dismissed runs for its last `countdown_minutes` (`restart_policy.rs`, `step`; `restart_time` is the deadline).
Before, the countdown started at the deadline and the restart came after it, so 1 hour / 30 / 5 meant 65 minutes; now it is
one hour in total: the notice at once, the final warning at 30 minutes, the countdown at 55, the restart at 60 (Windows'
own 60-second `shutdown.exe` notice then follows the order). A final warning shorter than the countdown has no phase of its
own. The "I'm busy" extension is refused once the countdown has started; the call grace is checked when the countdown would
start and moves the restart by its length. An agent older than this change keeps the old timing until it updates.

**A PC a week or more out of date has the urgent schedule** (IP-1331 part G). The server sets `urgent` on the policy it sends (a
Windows client whose running build is behind a baseline row Microsoft released 7 or more days ago, or is no longer serviced; the
treatment is standard; see `RestartUrgency` in `src/CLAUDE.md`), and the other fields stay the regular values. While it is set:
`RestartState::urgent_since` is the first time the agent saw it for the cycle (cleared when the cycle ends or `urgent` goes false),
the restart is `max(required_at, urgent_since)` plus 60 minutes or the regular deadline, **whichever is earlier** (urgency never
delays a restart), with a final warning at 30 and the countdown at the last 5 minutes (fixed constants, `RestartPolicy::schedule`).
The notice comes at once when urgency starts, even mid-cycle (a regular cycle that turns urgent three hours in gets its full hour
from then, never an immediate restart); there is **no snooze, no "I'm busy" extension and no call hold** (a snooze taken earlier is
ignored); the quiet attempt (idle in quiet hours) still restarts sooner; the servicing hold, the confirmation and the loop guard
apply unchanged. The reminder says "This PC is more than a week behind on updates. It will restart on <time>." and offers only
Restart now. An older server never sends the flag, and an older agent ignores it.

**Around every restart the policy orders** (`restart_watch::carry_out`, IP-1331), in this order:
- **Windows' own servicing holds it** (`windows_servicing_busy`): a running `TiWorker.exe`, `TrustedInstaller.exe`,
  `dism.exe`, `DismHost.exe`, `SetupHost.exe` or `setupprep.exe`, or a process list that cannot be read, means "held, Windows
  is still installing (<name>)", logged at most every ten minutes, and a held tick orders nothing. After two hours of it
  without a break inside one open cycle (`Saved::windows_busy_since`) the policy restarts anyway and says so once, because a
  hung TiWorker must not block the restart that usually clears it. This is separate from `servicing_under_way`, which is
  Kintsugi's own install. It holds only the policy's own restarts (quiet, forced, uptime), never a person's Restart now.
- **The restart is confirmed** (`confirm_order`). At the first tick two minutes or more after an order the agent asks the
  System log for event 1074 since the order (`os_update::restart_logged_since`: `wevtutil.exe` from System32, fixed
  arguments, a timestamp the agent formats). **No event** means `shutdown /r` returned success and nothing happened (it
  did, on one PC on 21 Dec), so the restart is ordered once more through `os_update::restart_fallback` (PowerShell
  `Win32ShutdownTracker`, 60 seconds, restart and force, the same fixed message). Once per order. A failed query orders
  nothing more, and an event that is there with the PC still up means somebody ran `shutdown /a`, which is allowed: the
  ten-minute repeat applies as before.
- **It never loops** (`os_update::restart`'s `Origin`, `restart-loop.json`). A `Policy` restart made while Windows has a
  restart pending counts against the running build (`OperatingSystemVersionId`, "26200.9974"): the same build within 24
  hours of the first adds one, anything else starts again at 1, and when the count is already 3 the restart is refused
  ("held: restarted 3 times for the same pending update and Windows is still on <build>"), logged at most every ten minutes.
  The hold is filed once as a failed Windows update (`os_update::report_loop_hold`, from the check-in, under `Windows`) saying
  what is pending. It ends when the running build changes (checked at service start and each tick) or when Patch now for
  `Windows` is collected. **A person's Restart now (`Origin::Person`, through `queue::restart_now_decision`) is never counted or
  refused**, and nor is a restart with nothing pending (the uptime restart); a server patch run's own restart is `Person` on purpose (servers are excluded from the policy, and the run has its own one-restart-per-need guard), though no person asked.
  **An order counts only when the PC has booted since the last counted one** (`last_counted_at` against the boot time), so the
  policy's ten-minute repeat orders on a PC that stayed up (somebody ran `shutdown /a`, or the restart did not happen) are one
  restart, never three.

**A PC up too long needs a restart too** (0.84.0). The server's `maxUptimeDays` (Settings > Restart Policy, "Days without a
restart"; 0, the default, is off, at most 90) makes a host up that many days count as needing a restart even when Windows asks
for none (`restart_watch::up_too_long`, `restart_config::days_up_past_limit`). It opens the same cycle, with the same deadline,
reminders, warning and forced restart, and a real restart (uptime back to nothing) ends it. Uptime is `GetTickCount64`, which
counts sleep and survives a shutdown with Fast Startup, on purpose: a PC switched off every night has still not restarted.
`carry_out` re-checks it with the registry keys right before restarting. Only the reminder's words differ: when Windows asks
for no restart, the view carries `up_days` and the card says how many days instead of "Security updates are installed", which
would be untrue. The final warning, the countdown, the plain-message notices and `shutdown.exe`'s own message no longer
mention updates at all, so they are true for both. The cycle's report to the server does not say which it was.

**A finished restart cycle is reported to the server** (`restart_watch::report_to_server`, called from the check-in beside the
health report). When a cycle ends, `Saved::last_report` is kept and `report_sent` set false; the next check-in posts it to
`POST /api/restart-reports` (required at, deadline, how it ended by the server's `RestartMethod` name, snoozes, extension
and call grace, the times as RFC 3339 UTC) and sets `report_sent` once the server took it. A failed send is tried again at
the next check-in, and the server keeps one report per cycle, so a repeat is harmless. A cycle with no recorded ending is
dropped. Best-effort: it never fails the check-in. The server stores it as history and nothing acts on it.

**A person's own shutdown is warned, not stopped, while Kintsugi installs Windows updates.** On Patch Tuesday, 9 Dec 2026,
two people shut down from the Start menu partway through Kintsugi's install, and both installs were cancelled (0x800704C7,
0x800F0820) and ran again, with another restart. The service cannot show anything in a session, and holding the shutdown
in the service would not help: Windows Update cancels its install as soon as shutdown starts. So the tray does it. Every
restart-prompt poll answers `Reply::installing` (`restart_watch::installing_windows`: the install mark, a feature upgrade,
a repair install; not the download, which Windows keeps, nor the wusa check, which runs PowerShell), whether or not the
prompts are on. While it is true the tray registers `ShutdownBlockReasonCreate` on its window and answers
`WM_QUERYENDSESSION` with FALSE, so Windows stops a Shut down or Restart on its own "apps are preventing shutdown" page
with `tray_menu::SHUTDOWN_WARNING` and "Shut down anyway". A sign-out (`ENDSESSION_LOGOFF`) goes through, since the
service's install carries on with nobody signed in. A failed poll withdraws it, so a stopped service leaves nothing
behind. It lags the install by up to a poll (30 seconds) at each end, and a held power button or a flat battery still wins.

## The update card: don't restart while Windows updates (IP-1278)

While the service installs a Windows update, a feature upgrade or an in-place repair install, every signed-in person sees a
small card in the bottom-right corner telling them not to restart or turn off the PC. When the install ends the same card
says how it came out, and after the restart an install needs it says "finishing" at sign-in until the agent has checked the
result, then "completed". The shutdown warning above only catches a Start-menu shutdown; this reaches people before they
reach for the power button or close the lid. It is the permanent version of IP-1273's stop-gap PowerShell popup, which it
does not touch. Windows only: macOS hands its restarting updates to Apple's own restart screens, and Linux's per-user half has
no toolkit for a window it can pin (zenity and kdialog only, and Wayland lets no program place a window).

- **Only the three installs a shutdown would break or undo.** `os_update::install` (every prompted, forced, unattended and
  server-run Windows update), the feature upgrade (`feature_update.rs`) and the repair install and ISO upgrade
  (`repair_install.rs`, from the moment `Stage::Running` is saved). Not shown, each on purpose: the silent pass's no-restart
  installs (Defender definitions, several a day, minutes long, harmless to cut; a card for each would break "update often,
  alert only when needed", IP-1027), driver and firmware updates and the maker's BIOS (staged for the next restart, where the
  firmware shows its own screen), wusa packages, `feature_repair`'s appraiser repair (it holds the feature worker flag but
  installs nothing) and application upgrades (the silent pass exists to patch shut apps without telling anyone, the prompted
  cycle already shows its progress window, and an interrupted app installer does not stop the PC starting).
- **One mechanism, extended; no new request kind.** The tray's 30-second `RestartPrompt` poll gains one field on the reply,
  `update: Option<update_notice::Notice>`, filled by `restart_watch::answer` whether or not the restart prompts are on (as
  `installing` is). An older service sends none, which reads as no card; `installing` and the shutdown warning are unchanged.
  Rejected: a one-shot "collect once" notice like the restart reminder (with several sessions only one tray would get it, so
  the card follows state instead), and a scheduled task in the user's session as the stop-gap used.
- **The service keeps one small file**, `update-notice.json` (`config::update_notice_path`, written only by the service): the
  last install of the three kinds, its `run` (the epoch it started), its phase and when it was reached. Missing or unreadable
  is "no record", never an error, and a failed write is logged while the install carries on. `started` writes a fresh record;
  `finished`, `settle` and `cancel` act only on the right kind and phase, so one install's end cannot touch another's card.
  The hooks sit inside each install's own running flag, so a poll never sees a gap. `current` is pure: an installing record
  shows only while the install is live in this service, so a service that stopped mid-install leaves no card. Updates:
  `os_update::install_running` **and** the run this process itself started (`update_notice::LIVE_RUN`, in memory, set by
  `started` and cleared by `finished` and `cancel`), because the hourly silent pass and the driver installs set the same flag
  and never write a record (Roman's review of #470). Feature upgrade: `feature_update::running`. Repair:
  `repair_install::busy`, which a repair's setup.exe keeps true across a service restart, where its card keeps showing; a record waiting for a restart that has
  happened since (`repair_install::boot_epoch() > at`) shows as "finishing" for two hours after the boot; every finished phase
  shows for 30 minutes after it was reached, by `abs_diff` so a clock set back cannot hold it. The record is kept after that,
  so a later restart still turns a "restart needed" into "finishing".
- **The check after the restart is the check-in's own search.** Right after the check-in's Windows Update search
  (`service::Agent::check_in`), a Windows update install that is awaiting its check settles as another restart wanted
  (`reboot_pending`), updates still pending that may restart (didn't finish), or nothing left (completed)
  (`update_notice::updates_verdict`); a feature upgrade compares `current_release()` with the release recorded when it started
  (same release is "undone"; an unreadable one drops the card); the repair install is settled by `repair_install::tick` from
  `InstallDate`, as it already was. A failed search settles nothing, and the two-hour limit ends the card.
- **The tray draws it on the notification-area thread** (`update_card.rs`, a thread-local `Modeless` like
  `progress_window`), never on the restart prompt's modal thread. `restart_prompt::poll` hands the reply's `update` to
  `tray_menu::set_update_notice`, which posts `WM_UPDATE_NOTICE`; a failed poll hands it `None`, so a stopped service takes the
  card down. `update_card::decide` is the pure half: an installing or finishing card marks the run as seen; a finished phase
  shows only for a run this tray saw or one that crossed a restart (so somebody signing in after it is told how it came out,
  and somebody who never saw it is not), and never once its card was closed; presenting or a full-screen app hides the card
  and changes nothing else. Several sessions each show their own card, and closing one does not close another.
- **The window is `popup::Modeless::create_pinned`.** Topmost, in the bottom-right corner of the primary display's work area
  with a 16 px margin (`corner_origin`, tested with a negative origin), re-anchored whenever its size changes, because
  `update` keeping the top-left would push a taller card under the taskbar. Shown with `SW_SHOWNOACTIVATE`, never taking
  focus, so it cannot swallow typing. **While its card has no buttons it cannot be closed**: the close box is greyed and
  `WM_CLOSE` (Alt+F4 too) is ignored; with an OK button both hide it. A card with no buttons draws no footer band. The OK
  button has no focus (`NO_FOCUS`), since the card appears unasked and Return must not close it by accident.
- **Never stuck on screen.** An installing card is up only while each 30-second poll says so, a failed poll takes it down,
  "finishing" ends two hours after the restart, and a finished card goes on OK, on the close box or 30 minutes after its phase.
  Accepted lags: up to 30 seconds at each end.
- **The wording** is in `update_card::card_for`, six cards under the eyebrow "Windows update", with the organisation's name and
  logo as every popup. No card says "Kintsugi", names the PC or anyone, or offers "Restart now" (restarts stay with the restart
  prompts and their policy); a test pins it. The prompted cycle's progress window is left alone and both can be up during a
  prompted cycle's Windows step: suppressing one would couple the two windows for a few minutes a month.
- `--preview-popups` shows all six, the two without buttons for four seconds each.
- **Not verified on a real PC**: how the card looks and sits at several DPI settings and with the taskbar on each edge. Run
  `--preview-popups` from the PR's Windows build artifact (`kintsugi-agent-windows-pr<N>`) before it ships.

## The in-place repair install (`repair_install.rs`)

The last rung for a PC whose Windows Update cannot repair itself: Windows setup from Microsoft's own ISO, run over the
installed Windows, keeping apps, files and settings. Automatic and ending in the normal restart prompt, by Shane's
decision (1 Dec 2026).

- **When.** `os_update::install` tells `repair_install` about every result. A failure on broken servicing
  (`is_servicing_broken`: a damaged-store code, `NEEDS_REPAIR` from the component-store ladder, or every update
  "not processed", 0x80240035) is noted with the time the current boot started. The same breakage in a second boot
  makes a repair install wanted. Breakage that a restart clears never gets that far, and a repair install costs an
  hour or two and a restart.
- **Where the ISO comes from.** Kintsugi's own copy, one per language, which an administrator adds from Microsoft's
  download page on the Clients screen (`WindowsRepairMediaController.cs`). The offer needs this host's certificate.
  Each medium carries the server's signature over `canonical_text` (SHA-256, build, language), checked against the
  pinned key before anything is downloaded. The ISO is used only if it hashes to that SHA-256, and only one in this
  PC's install language at its build or newer. The download resumes across check-ins (range requests) into
  `repair-media\`. Every go waits for 25 GB free beyond the ISO and the copy setup runs from (`space_needed`), counted
  even when the ISO is already downloaded.
- **What runs.** On a worker thread, never the service thread. Setup starts only on mains power. The mounted ISO's
  `setup.exe` must carry a valid Microsoft signature, and its install image must be this PC's build or newer and in
  its language. Then the ISO's contents are copied to `repair-media\setup-media\` (robocopy `/E /A-:R`, inside the
  agent's state folder, which standard users cannot write to), the ISO is dismounted, `setup.exe`'s signature is checked
  again on the copy, and that copy runs `setup.exe /auto upgrade /quiet /eula accept /noreboot /dynamicupdate disable
  /compat ignorewarning /telemetry disable /copylogs <setup-logs>`. **Nothing is mounted while setup runs** (IP-1154): see
  the evidence below. **The copy and the ISO stay until the restart has settled the outcome** (IP-1154, K5): setup's SafeOS
  "Apply image" step opens `setup-media\Sources\Install.wim` where it lies after the restart, and the HP rolled back with
  0x8007000D-0x2000C (`CApplyWIM` 0x80070003) when the agent had deleted it at staging. `tick` removes them after the restart
  (completed or rolled back), and a refused, called-off or failed-copy run removes them at once. A failed copy or dismount is the script's exit 3, which puts the install back to wanted rather than
  marking a good ISO tried. Three exit 3s in a row (`MAX_COPY_FAILURES`, `State::copy_failures`) stop the hourly retries:
  back to idle, the media deleted, and the note says why ("copying Kintsugi's Windows ISO for setup failed 3 times in a
  row (...)"), since a copy a security agent blocks every time would otherwise copy gigabytes every hour for good. Any
  other result starts the count again; a later request (broken servicing in another boot, the repair ladder, or
  `feature_repair` three days on) gets one more go. Dynamic Update is off because Windows Update is what is broken. `/noreboot` stages the
  repair, and `os_update::reboot_pending` then reports a restart through `awaiting_restart`, since setup sets neither
  registry key it reads. That restart is what the restart policy and prompts act on.
- **What setup's log said, and BitLocker** (`after_setup`, IP-1154). Once setup exits 0 or 3, the ends of
  `$WINDOWS.~BT\Sources\Panther\setuperr.log` and `setupact.log` are read for the two lines that stood out in the first
  rollback: `The TPM reseal failed, the error code is 0x80310030` (`suspects_in`), and a driver setup could not copy
  into the new Windows (`uncopied_drivers`). Both go in the stage note ("setup's log: TPM reseal failed 0x80310030
  (BitLocker suspended for two restarts), CrowdStrike\CSBoot.sys not copied"), in the agent's log, and are kept
  (`State::suspects`) for that run's rollback reason, where the logs `/copylogs` saves after a rollback do not say it.
  **When the reseal failed, BitLocker on the system drive is suspended with `-RebootCount 2`** before the repair is
  reported staged (decided 11 Dec 2026, to get these PCs up to date). That is NinjaOne's recipe, the only in-place setup
  that has completed on this fleet. The drive is unprotected from then until the restart, which can be days under
  `/noreboot`; Windows turns protection back on by itself after the two restarts. Never before setup and never on a
  clean log (`bitlocker_is_suspended_only_after_setups_log_shows_the_reseal_failed`), so a PC whose reseal worked keeps
  BitLocker on throughout. A suspend that fails is said in the note, and the repair goes on as before. A run that
  outlived `SETUP_BUDGET` and was settled by a later tick is not read.
  Both the suspend and the resume go through the file runner (`os_update::run_powershell_file_within`, each with its own
  file, see the IP-1166 table) and decide from a marker line the script prints on its success paths (`SUSPENDED`/`NOT-ON`,
  `RESUMED`/`NOTHING`), after re-reading the protection they changed, not from the exit code, which is 0 under `-File`
  unless the script throws (Roman's review of #374).
  **Only this run's lines count** (`lines_since`, the review of 11 Dec 2026). The Panther logs outlive a run: the first
  rollback's reseal line was still in the live folder five days later, and Windows Update's own upgrade attempts write
  there too. So the run's start is kept in local time, as setup stamps its lines (`State::setup_started_at`,
  `GetLocalTime`), and only lines stamped from then on are read, for the suspend, the stage note and the rollback reason
  alike; a line with no stamp is dropped. A state saved before it was kept has none, and every line is read for it.
  The hour that repeats when daylight saving ends is not handled (a `shortcut:` comment says so).
  **After the restart, BitLocker goes back on** (`bitlocker_after_restart`, as `maker_bios::tick` does): once `tick` has
  settled the outcome, whichever it was, if this run suspended BitLocker and the system drive's protection is still off
  with the volume fully encrypted, it is resumed and the agent's log says so. A resume that fails is logged and not
  tried again.
- **Boot-start drivers setup left out of the new Windows** (`BOOT_DRIVERS_PS`, IP-1154). In the same script, once setup
  exits 0 or 3 and before the run is reported staged, every service under `HKLM\SYSTEM\CurrentControlSet\Services` with
  `Start` 0 and `Type` 1 or 2 (kernel or file-system driver) is looked up in `$WINDOWS.~BT\NewOS\Windows`. Its `ImagePath`
  is resolved to a path under `System32\drivers\` (`\SystemRoot\...`, `System32\...` or `\??\C:\Windows\...`, case-insensitive,
  anything else skipped). A file whose live copy exists and is validly signed, and which is missing from NewOS, gets its
  folder made and is copied in (`Copy-Item`, SHA-256 compared with the live file, the copy deleted on a mismatch). A file
  already in NewOS is left alone, never overwritten, and drivers that start later are not touched, because setup may have
  dropped those on purpose (incompatible-driver blocks). The results (`copied`, `present`, `skipped`, `failed`, each with a
  reason) go to `setup-logs\boot-drivers.json`; `read_boot_drivers` keeps the `copied` and `failed` ones in
  `Suspects::boot_drivers`, and the stage note says "copied <file> into the new Windows" or "<file> missing from the new
  Windows". A `failed` one is also named in the rollback reason. A failed copy neither stops the restart nor cancels setup. It
  does not depend on the SPValidateMigratedServices line, which the second run never wrote. **Evidence (one PC, one run each):**
  with the ISO dismounted and no reseal failure, the run that left CSBoot.sys out of NewOS rolled back with
  0xC1900101-0x20017, and the run in which CSBoot.sys was copied into NewOS by hand after staging completed (`InstallDate`
  changed). Setup creates `drivers` but not the vendor sub-folder, so the copy failed with "path not found".
  **Only a vendor folder's drivers are carried (IP-1154, K4).** A driver in a folder *below* `System32\drivers`
  (`Test-InVendorFolder`: `drivers\CrowdStrike\CSBoot.sys`) is copied; one directly in `drivers` is `skipped` ("in the drivers
  folder itself, which setup carries or leaves out on purpose"), and so is one signed by exactly `Microsoft Windows` (signer
  common name, `Test-WindowsComponent`: Windows' own components, such as Defender's `drivers\wd`; a vendor's ELAM driver carries a
  different Microsoft publisher name and is still copied). **Defender's own `drivers\wd\` is the exception** (IP-1334,
  `Test-DefenderDriver`): a Start 0 driver there is copied although Microsoft-signed, with the same validly-signed, SHA-256 and
  never-overwrite rules and the same "never stop the run" handling, because one PC's rollback was fixed only by copying Defender's
  `wd` drivers into NewOS by hand (IP-1273 item 2). Everything else stays: other Microsoft-signed drivers skipped, and drivers directly
  in `drivers\` (WinSetupMon, wesp, wespelam, HpPair) skipped. Setup excludes WESP (`wesp.sys`, `wesp_elam.sys`, "a system
  object") deliberately: a run that copied them as well rolled back (two PCs), and with only CSBoot.sys copied the repair
  completed. **A CSBoot rollback is retried once by this agent** (`State::give_back_csboot_rollback`, run in `State::load`
  beside the unexplained give-back): when `tried_because` names `CSBoot.sys`, the last medium comes off `tried`, the note says
  it is tried again with the same ISO, and `boot_driver_rule_retry` stays true, so a second CSBoot rollback is final. Never for
  a medium setup refused, nor when the last run was an upgrade (`purpose`: its medium never touches `tried_because`). The Falcon skip on the ISO upgrade is unchanged: lifting it waits for a real PC completing with this
  rule and for the fleet results (IP-1133).
- **A rollback with a setup code and no driver named is tried once more after 24 hours** (IP-1334,
  `State::give_back_setup_code_once`, `SETUP_CODE_RETRY_SECS`, run in `State::load` beside the other two give-backs). When
  `tried_because` has "setup result 0x" and none of CSBoot.sys, "could not copy" or "missing from the new Windows"
  (`is_setup_code_rollback`), the last medium comes off `tried` after a day, the note says it is tried again with the same ISO,
  and `State::setup_code_retry` stays true, so a second such rollback is final: its note says it rolled back twice and the PC
  needs a person (replace or reimage) (`rollback_note`). Evidence: four PCs rolled back with 0xC1900101-0x20017 and no driver
  named, and every second try with the same media worked (IP-1273 T2, 3). Before this, `has_named_cause` counted a setup code
  as a named cause, so neither the CSBoot give-back nor the 7-day one ever retried it. A CSBoot rollback keeps its own rule, an
  unexplained one its 7 days, and a refusal or an upgrade is never given back here.
- **The PC stays awake from the start of `prepare_and_run` until setup has staged or failed** (IP-1334): the `KeepAwake` guard
  (`keep_awake.rs`) is held across the ISO download and `SETUP_BUDGET`, and dropped on every return. Evidence: a Surface that
  slept between short wakes for a day only progressed while awake (IP-1273 T7). Setup starts only on mains power, so the guard's
  own refusal to hold a request on battery never applies.
- **Not beside a setup somebody else started** (IP-1334, `other_setup_running`): before setup starts, a running `SetupHost.exe`
  or `setupprep.exe` (any folder, by file name) that is not one of this agent's own children makes it wait, `Outcome::Waiting`
  "Windows setup is already running on this PC". A process listing that fails waits too. Nothing of this agent's is running at that
  point (a setup it started earlier is `Stage::Running`, which `tick` handles), so the list of its own pids is empty there.
- **After a REPAIRED, the pending Windows updates install at once** (IP-1334): `repair_install::tick` returns true on the tick
  whose restart recorded the repair as having taken (an upgrade does not count), and `service::tick_repair_install` then runs
  `install_os_updates_after_repair`: a search, and if anything is pending `RequestHandler::install_os_updates`, the install a collected
  Windows forced run does. It keeps the PC awake, puts priority updates first, repairs and retries a failure, reports either outcome
  and never takes a feature upgrade, so the feature upgrade tick after it runs as usual. **It never orders a restart**: the restart
  policy does that on its hourly schedule (`reboot_pending` stays true). A restart refusal or a failure that left a restart is only
  logged. It runs only where the silent pass would (`install_straight_after_repair`: an identity, not a server, no self-update
  waiting) and never in maintenance mode. The tray's update progress card shows, as for any install: it is progress, not a warning.
  (The first version used the silent pass's no-restart entry point, which never installs the cumulative update items 1 and 11 were
  about, and used up the pass's one try per revision.)
- **What waits.** Windows update installs (`blocks_updates`) and self-update (`busy`) wait while setup runs or is
  staged. A service restart would lose setup's result, and an update would fight it.
- **How it ends.** After the restart, `InstallDate` decides: an in-place install resets it. Unchanged means Windows
  rolled the repair back, and that ISO is never tried again (`State::tried`); a newer one is. Whatever happened leads
  the next Windows update failure report (`State::note`), which is how the Failed Updates screen hears of it.
  Why it did not take is kept in `State::tried_because`: for a rollback, setup's result and any driver it could not
  copy into the new Windows, read from the end of setup's own logs in `repair-media\setup-logs` (`rollback_reason`).
  While every ISO on offer for the PC has been tried, each report says so with that reason (`nothing_to_try`, marker
  "in-place repair install was tried and did not take", the server's "Windows could not repair itself"). It used to
  say "no Windows ISO for en-US", which sent an administrator to add an ISO Kintsugi already had.
  The report of the next broken-servicing failure, which goes out before `tick` looks for an ISO, leads with the same
  reason (`record_failure`, 0.81.1): "...is scheduled" there was filed as "Kintsugi is reinstalling Windows over itself".
  **A repair install that did not take, with no cause found, is tried once more after 7 days** (IP-1210,
  `State::give_back_unexplained`, `UNEXPLAINED_RETRY_SECS`). A cause Kintsugi could not name (setup interrupted, the PC lost
  power, nothing in the logs: `tried_because` is none, the bare "Windows rolled it back", or only the logs' folder) is often not
  there next time, and without this the PC waited for a person to upload a newer ISO. `State::tried_at` (set by
  `mark_tried`, wherever a medium goes onto `tried`) says when; on `State::load` the last medium tried is taken off `tried`
  (so `choose` offers it again), put on `retried`, `tried_because` and the now-stale `note` cleared, and the state saved. Once
  only: a second unexplained failure of the same ISO is a pattern. **A named cause is never retried**: a rollback reason with
  "setup result 0x", "could not copy" or "missing from the new Windows" (the Falcon CSBoot rollbacks) is IP-1154's. A state
  saved before `tried_at` existed is stamped on its first load, so its 7 days start then. **A setup refusal and an upgrade that
  did not take go on `retried` at once** (`State::refuse`, `finish_upgrade`): a refusal's reason is setup's own words ("setup
  exit code 0xC1900208", a wrong build or language) with a cause but none of those phrases, and an upgrade's is in
  `upgrade_failure`, so neither could be judged by `tried_because`.
  A repair install that takes, or an update that installs, clears it. When the logs gave nothing at the restart (setup
  may not have copied them yet), only the bare "Windows rolled it back" is saved, and the logs are read again while only
  tried media are left (`reason_to_give`). `setup-logs` is emptied before each setup run, so an earlier run's logs are
  never read as this one's.
- **As an upgrade (IP-1125).** `request_upgrade` (from `feature_repair`) is the same install with `State::purpose`
  `Upgrade`: an ISO newer than this PC's build and no newer than the patching policy's target. It waits (`Gate::holds_upgrade`)
  in maintenance mode, on Windows Server and with no target. What becomes of it is `upgrade_note` (the log) and, on a refusal
  or rollback, `upgrade_failure`, which `feature_update::tick` reports under `Windows` (`UPGRADE_FAILURE_MARKER`): never the
  repair's `note`, which leads unrelated failure reports. No untried ISO in range sends it back to Idle, and `feature_repair`
  asks again in three days. **The target caps every ISO, repairs too** (`Gate::cap`): the target's build or this PC's own,
  whichever is newer, so a PC past the target is repaired at its own build and none is moved past it; a target whose build
  `feature_repair::release_build` does not know caps at this PC's build. A blank target leaves repairs uncapped, as before.
- **The first real run rolled back, and why is not established** (an HP ProBook 440 G9 running CrowdStrike Falcon,
  en-US 25H2 to the 26300 ISO, 3 to 4 Dec 2026; IP-1133). Setup staged under `/noreboot`, then Windows rolled back with
  0xC1900101-0x20017, a SafeOS boot failure. `InstallDate` caught it. Setup's logs held two suspects, 8 s apart:
  - it could not copy `drivers\CrowdStrike\CSBoot.sys` into the new Windows (0x80070003, path not found). Probably a
    side issue: SafeOS boots before the new Windows' drivers load, and CSBoot's ErrorControl is 1 (boot carries on);
  - `The TPM reseal failed, the error code is 0x80310030`: FVE_E_BOOTABLE_CDDVD, BitLocker saw bootable DVD media,
    which was this ISO, mounted for the whole run. The leading candidate: a key sealed to the wrong boot path meets
    SafeOS with a recovery screen or an unreadable C:. The NinjaOne setup runs that completed here suspended BitLocker
    for two restarts first.
  So setup now runs from a copy with nothing mounted, and every run records which of the two lines it hit and whether
  BitLocker was suspended. Falcon is not ruled out: the ISO upgrade's Falcon skip (`feature_repair.rs`) stays until a
  repair install completes on a Falcon PC with BitLocker on.
  **Update (12 Dec 2026): the reseal failure was a side effect of the mounted ISO, and the CSBoot.sys copy was the cause** (see
  "Boot-start drivers setup left out of the new Windows" above).

## Patch now with nobody logged on

The tray is what collects a forced run, and a tray runs only in somebody's session, so a host nobody
was signed in to used to keep the request for its 24 hours and let it expire. That is the host an
administrator most needs Patch now for, because the scheduled cycle is the tray's too: a laptop
sat on a failed LibreOffice upgrade with the fixed script signed and a Patch now waiting, and nothing
on the machine would run it. So the service collects forced runs itself, every
`UNATTENDED_FORCED_POLL_INTERVAL` (60s, the tray's own interval), **only while nobody at all is logged
on** (`service::nobody_logged_on`, read from `presence::logged_on_sessions`; see below for the one other case). Anybody logged on,
locked or disconnected included, has a tray polling while the PC is awake, and the tray owns the five-minute warning; a
session list that cannot be read counts as somebody, as it does for a restart. The two never race:
the tray's poll is a queue request the same service thread answers.

`Agent::run_forced_patch_runs_unattended` is `patch_cycle::run_forced` without the parts that need a
person: the same narrowing (`unattended_run`, pinned by a test: named applications on the verified
work list less self-service titles, and the Windows update only for a run named `Windows`), each
application through `patch_application`, which re-fetches, re-verifies and reports either outcome,
no warning, and for `Windows` a restart only through `queue::restart_decision` with the sessions read
again after the install. Nothing is collected while a self-update waits for the service to restart.
It does not retry a failure (`RetryList` is the tray's): it is on Failed Updates like any other, and
the next sign-in's scheduled cycle tries again.

**Also when everyone signed in is away and the tray has gone quiet (IP-1244).** A user who locks the PC and lets it sleep
left a forced run waiting all night: the tray, a desktop app, sleeps with the PC and stops polling, while the service still
wakes briefly (check-ins) but stood aside because a locked session counts as signed in. `service::service_may_claim` now
also lets the service claim when **every** session is `LogonState::Away` and the tray has not polled for `TRAY_SILENT_SECS`
(180 s, three missed polls). The tray's poll is any `RequestKind::ForcedPatchRuns` that `queue::process_queue` answers
(`RequestHandler::note_tray_forced_poll`), kept as `Agent::last_tray_forced_poll` in wall-clock seconds, not `Instant`,
because time asleep has to count, and started at the service's start so a booting service does not race a tray that has
not started yet. Not covered, deliberately: somebody `AtTheDesk` with no tray running, which would need the warning the
service cannot show; a failed session read counts as somebody. The log line says which case it was ("everyone signed in is
away and the tray hasn't asked for N s"). Everything after the gate is unchanged, so the restart is still deferred while
anyone is locked or disconnected (`queue::restart_decision`): a locked PC installs overnight and restarts once its user is
back.

**The service drops a queue request whose sender has gone (IP-1246).** A request is named `<epoch>-<pid>-<seq>.<kind>`
(`queue::write_request`), and every sender waits on its answer (`queue::submit`). The queue waits whenever the service is
busy (check-in, pre-download, the silent pass), so a tray that signed out, crashed or was stopped by a self-update could
leave a request that the service answered minutes later. Found on the HP: a dead tray's ForcedPatchRuns request was
answered a minute late, the server marked the run collected, and nothing ran it. `process_queue` now reads the sender from
the name (`queue::request_origin`) and, if `RequestHandler::requester_alive` says it has gone, logs "dropping ... the
process that asked (N) has gone", deletes the request and writes no result, before `run_request`, so a dropped
ForcedPatchRuns never reaches `note_tray_forced_poll` and a dead tray cannot hold off the service's own claim. Any kind
is dropped, not just forced runs: an AppPatch, OsUpdate or Restart for a dead tray is an unannounced install or restart.
`process::alive_since` is gone only if `OpenProcess` fails with `ERROR_INVALID_PARAMETER`, the exit code isn't
`STILL_ACTIVE`, or the process was created more than 5 s after the request (a reused pid); any other failure counts as
alive, so only a provably dead sender's request is dropped. A name that doesn't parse is processed as before. The two
prompt threads, `discard_stale` and `submit`'s own timeout clean-up are unchanged.

## Keeping the PC awake while the service installs (IP-1244)

Nothing in the agent used to ask Windows to stay awake, so a claim made at a brief wake could be cut short when the PC
slept again, the same failure as the repair ladder's interrupted steps (IP-1153). `keep_awake::KeepAwake` is an RAII
guard: `PowerCreateRequest` with the reason "Kintsugi is installing updates" and `PowerSetRequest(PowerRequestSystemRequired)`,
cleared and closed on drop, so every way out of the install, an error included, releases it. It is not
`SetThreadExecutionState`, which is per thread. It is acquired in four places, each the one a kind of install passes through:
`run_forced_patch_runs_unattended` (after the gate), `Agent::install_os_updates` (every Windows install, the tray-started
forced run's included), `Agent::patch_application` and `update_repair::run_ladder`. Guards nest harmlessly. **Not on battery,
at any charge** (`update_download::battery`): the install still runs, only the request is skipped; a request that cannot
be created is logged and the install goes on. `powercfg /requests` lists it under SYSTEM while it is held.

## The Windows update with nobody logged on

`Agent::install_os_update_while_nobody_logged_on`, after the hourly check-in and the silent pass. The scheduled cycle
is the tray's, so a PC nobody signed in to (a spare, a meeting-room PC, one sitting at the sign-in screen after a
restart) installed Windows updates only when an administrator pressed Patch now. An RMM's patching (NinjaOne's, say)
covers such PCs, and usually sets Windows' own automatic updates off by policy (`NoAutoUpdate`) to do it, so once that is
turned off nothing would. The rule is `unattended_os`, pure and pinned by tests:

- **Nothing waiting, or anybody logged on (locked and disconnected included), is the ordinary case and logs nothing.**
  "Waiting" is the check-in's own search (`Agent::os_update_waiting`), which already leaves feature upgrades out, so this
  never searches Windows Update a second time.
- **Held for maintenance mode** (`host.inMaintenance` in the check-in answer, read as `CheckInHost`; absent is not in
  maintenance), **on Windows Server** (nobody logged on is its normal state, and its restarts are its owner's), while a
  self-update waits for the service to restart, and without an identity (the result could not be reported).
- **A failure waits a day** (`UNATTENDED_OS_RETRY_SECS`, `unattended-os-update.json`): it is on Failed Updates already
  (`install_os_updates` reports either outcome), and the repair ladder and the in-place repair install keep their own
  clocks. A success clears it.
- **A restart only if the PC is still empty after the install**, through `queue::restart_decision`, which gives nobody
  logged on its own delay. Somebody who signed in during an install that can take an hour is not restarted under: the
  restart policy asks them, as it asks anyone whose PC is waiting for a restart.

The silent pass's no-restart installs and the tray's prompted cycle are unchanged; the tray never runs while this can.

## Feature upgrades up to a target release (`feature_update.rs`)

Settings > Patching Policy's "Windows feature release" (`windowsTargetRelease` on `GET /api/patching-policy`, kept in the
policy cache with the rest) names the newest release, `26H2` say, Kintsugi may move a PC to. Blank is off, and it is blank
until an administrator types one. Before this, nothing in Kintsugi installed a feature upgrade: the ordinary install skips
the Upgrades category, because in one batch a feature upgrade took a security update down with it.

- **Windows Update's own upgrade, found by the check-in's search.** `SEARCH_SCRIPT` lists each offered upgrade as
  `UPGRADE=<id> <title>` (`OsUpdateStatus::upgrades`, never counted as available), so nothing searches a second time.
  `choose` takes the newest release above the PC's own (`DisplayVersion`) and no newer than the target, the release read
  from the title's `YYH1`/`YYH2` word. An upgrade Microsoft holds back from a model is not offered, so it is not taken.
  Windows 10 22H2 to Windows 11 is the same rule, where Microsoft offers it to the hardware.
- **Alone.** `os_update::install_feature_upgrade` is the ordinary install script with `$upgradeId` set (every other
  install sets it `$null` and skips upgrades as before); it takes that one update only if it is still an upgrade, under
  `install_marked` and a four-hour budget (`FEATURE_UPGRADE_BUDGET`). It runs on a thread of its own (`WORKER`), because it
  is gigabytes and can take an hour or more. While it runs, `os_update::install` and the silent pass refuse, the
  repair install and the self-update wait, and the unattended install skips without counting a failure.
- **After the ordinary work** (`decide`, pure and tested): not while a Windows update is waiting (they go in first;
  an unknown search counts as waiting), not while a restart is pending (one change per boot), not while another install of
  Windows runs, never in maintenance mode or on Windows Server, and never without an identity. Then, because they cost a
  PowerShell run, mains power and `update_repair::repair_blocked` (disk, battery, the ladder's own rules).
- **Finished by a restart it does not order.** Staged and reported as patched with a restart required
  (`os_update::report_patched`); the restart policy restarts the PC when it is switched on, like any update that needs one, on its normal schedule.
  The staging is kept (`feature-update.json`, `staged`: release, the `DisplayVersion` and build it left, when), and the next
  tick after a boot later than that checks it (`decide_rollback`): `DisplayVersion` is the release, it took, and the record is
  cleared; no restart pending and still on the old `DisplayVersion`, it **rolled back**, and that is filed through the same
  failure path as any failed try (so the three-day wait applies) with "The Windows <release> upgrade was staged on <date> but
  Windows came back on <build> after the restart: it rolled back."; a restart still pending waits. A failure is reported under `Windows` like any failed Windows update and waits three days (`feature-update.json`).
- **Patch now lifts the three-day wait, and nothing else** (IP-1177). The service's `forced_patch_runs`, which both the
  tray's poll and the unattended one go through, sees the run named `Windows` (Patch now for the host), clears
  `last_failed` (`feature_update::lift_retry_pause`) and sets `feature_update_now`; `run_loop` then runs the ordinary
  `tick_feature_update` once (`tick_feature_update_if_lifted`), so every hold in `decide` and `host_blocks` still applies,
  and whatever still holds it is tried at the next hourly tick. The check-in reports `retryPausedSince` (epoch seconds)
  while the wait runs; the server offers Patch now on the host for it and lists the PC under the Autonomy cause
  `feature-upgrade-retry`, whose Patch now reaches them all. An older agent sends no `retryPausedSince`, so it is never
  offered a Patch now that would not lift its wait.
- **Only a try that ran and failed starts the wait** (`record_failure`). A refusal because another install of Windows was
  running (`os_update::NotStarted`, from `feature_upgrade_refusal`, which also gives `decide` its `other_install` reason,
  wusa included) and a try cut short by a restart or shutdown (`upgrade::shutting_down`) are neither reported nor waited
  for. Before IP-1177 both waited, and the shutdown case was never on Failed Updates because `report_failure` drops it,
  which is why most of the 25H2 PCs held in December 2026 had a wait and no failure row.
  `shutting_down` answers yes for 15 minutes after a restart request, so a real failure in that time is dropped too: the
  drops are counted in `feature-update.json` (`shutdown_drops`), and the third in a row (`SHUTDOWN_DROPS_BEFORE_REPORT`)
  starts the wait and is filed. Every failure that starts the wait is filed through `os_update::report_failed_unchecked`,
  which skips `report_failure`'s own shutdown check: `record_failure` has already asked once, and a second ask would drop
  the third, or any failure whose restart request lands between the two. A success or a failure that starts the wait
  resets the count; a refusal leaves it.
- **Reported at every check-in, so the admin UI can show it.** The search's upgrades never reach the server otherwise, and on
  10 Dec 2026 a 25H2 PC whose Windows Update listed "Windows 11, version 26H2" showed only a Defender update on Pending
  updates, so it read as if Kintsugi had missed the upgrade (it was held behind the ordinary updates, as designed).
  `feature_update::report` runs `decide` (plus the power and disk checks when it would install) against the
  check-in's own search and the cached policy, and the check-in sends the result as `pendingFeatureUpgrade` inside
  `windowsUpdateState` (`target`, the offered `title`, `waiting` with the reason, `installing`); absent with no target or
  the target reached. It sits beside `feature_repair`'s `featureUpgrade`, which explains only an upgrade Windows Update
  does not offer. The server turns it into a "Feature upgrade" row (`GetHostActivityQueryHandler.FeatureUpgradeRow`),
  using `feature_repair`'s explanation as the reason when nothing is offered. The other reasons are `decide`'s and
  `host_blocks`' own strings, so rewording one rewords the admin UI too. "Installing" is said only of an offered upgrade:
  the worker flag is also held by `feature_repair`'s appraiser repair.
- **Not verified on a real PC yet**: that Windows Update's search offers the upgrade to a PC with automatic updates off by
  policy, and how long staging takes. The pre-download pass (`update_download`) still leaves upgrades out, so the download
  happens inside the install.

### When Windows Update offers nothing (`feature_repair.rs`, IP-1125)

`decide` ends in `Decision::NotOffered` when every hold above passed and the search offers no upgrade up to the target.
On a fleet 24H2 Pro PC that was hourly for months: Windows offers a *full* upgrade (24H2 or Windows 10 to 26H2) only to a
PC its compatibility appraiser has judged, and that PC's appraiser had never run (task result 267011) and failed when run by
hand (0x80092003), likely after a debloat script removed its Microsoft Store. 25H2 PCs with the same policies were offered
26H2, probably as an enablement package that needs no verdict. So:

- **Classify** (`classify`, pure, fixtures for `UNV`-only, green, red and gated). The verdicts are the subkeys of
  `HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\TargetVersionUpgradeExperienceIndicators`, read
  `KEY_READ` only. The one that counts has a `DestBuildNum` above this PC's build and no newer than the target's, the newest
  of those; `UNV` names no release and never counts. `UpgEx` Red is **not eligible** (reported with `RedReason`; nothing is
  repaired, and Windows 11's hardware rules are never bypassed); a `GatedBlockId` other than None is **held by Microsoft**
  (wait); no such subkey, or one beside an appraiser whose last run *failed*, is **no verdict**; otherwise **verdict fine**
  (wait). The appraiser's state is its scheduled tasks' (`Microsoft Compatibility Appraiser*`, read by one PowerShell
  `Get-ScheduledTaskInfo` pass) or the agent's own last run, whichever is newer. **A task that has not run is not a
  failure** (`AppraiserRun::failed`): on the HP test laptop (Windows 11 26H2, 10 Dec 2026, read as SYSTEM) the only task was
  `Microsoft Compatibility Appraiser Exp`, never run (267011), beside Green `GE25H2` and `GE26H2` verdicts, with every value a
  string and `UNV` holding no values. Counting "never ran" as no verdict would have run a 20-minute appraiser on healthy PCs.
- **Repair, step 2** (no verdict only). `CompatTelRunner.exe -m:appraiser.dll -f:DoScheduledTelemetryRun` from System32
  (the full run, not the task's `express`), killed at 60 minutes (on the HP, as SYSTEM, it ran 1202 s and exited 0); if it does not exit 0, `hardware_check::run_system_repair`
  (the investigation's DISM RestoreHealth, SFC and disk scan, reused) and the appraiser again. On `feature_update`'s worker
  claim (`Worker::claim`), so `os_update::install`, the repair install and the self-update wait for it as for an upgrade.
  Mains power and `update_repair::repair_blocked` first. At most once every three days (`RETRY_SECS`), whatever it came to.
  A failure goes to Failed Updates under `Windows` (`FAILURE_MARKER`). The next hourly search then looks for the offer.
  **`AllowTelemetry` and every other diagnostic-data setting are never touched**, even if the appraiser needs them.
- **ISO upgrade, step 3**, only when the server's check-in answer says the build is no longer serviced
  (`host.windowsNoLongerServiced`, from `WindowsPatchCompliance`'s `UNSUPPORTED_OS`: see `src/CLAUDE.md`), never for not
  eligible or held, and only `ISO_AFTER_SECS` (three days) after the PC was first seen stuck and, for no verdict, after the
  first repair. `repair_install::request_upgrade` makes the in-place install wanted with purpose `Upgrade`; asked again at
  most every three days, never while one is under way. See "The in-place repair install" for the cap and the gate.
  **Never on a PC with CrowdStrike Falcon** (Shane, 10 Dec 2026, on Roman's review): the one ISO run so far rolled back
  with setup unable to copy Falcon's `CSBoot.sys` and to reseal BitLocker ("The in-place repair install", above), and
  the cause is not established. `falcon_from` reads the security agent check this hour already ran
  (`security_agents::cached`, never a check of its own, which would take the hour's report
  from `security_agents::run`): Ok, Stopped and Degraded are present, Missing is absent, and Unknown or no check yet since the
  service started holds the rung for the hour. Only that rung: the appraiser repair, DISM/SFC and Windows Update's own offer
  run on Falcon PCs as on any other. A skipped rung is `isoSkipped: "crowdstrikeFalcon"` in the report, `FALCON_ISO_SKIP` in
  the log and in a failed repair's Failed Updates text, and an ISO upgrade still only wanted is called off. **`repair_install`
  checks Falcon again itself** (`upgrade_may_leave_wanted`), before an upgrade leaves Wanted and right before setup starts:
  each hour moves the install along *before* `feature_repair` runs, and Kintsugi's own security install can put Falcon on in
  between, so `feature_repair`'s call-off alone could come an hour late. Present calls it off at both checks and only Absent
  lets it go on. **Unknown waits at the first and calls off only at the second** (`Check`): after every service start the
  cache is empty until the security agent check runs, which is after the install tick, so calling off there cost a
  non-Falcon PC `feature_repair`'s three-day backoff after every reboot or self-update. The ISO still never starts without
  an Absent result. **The rung can come back once the CSBoot.sys rollback is understood**: drop the `Falcon::Present` arms in
  `next_step` and `upgrade_may_leave_wanted`.
- **Two DISM runs never overlap.** The investigation's `system-repair` action is deferred while `feature_update::running()`
  (an upgrade, or this repair, holds the worker), and marks itself running (`hardware_check::system_repair_running`), which
  `next_step` waits for. Both start on the service thread one after the other today, so the second guard only keeps it so.
- **State and report.** `feature-upgrade-repair.json` (when first stuck, first and last repair, ISO request, the agent's own
  appraiser run, the last step, the last classification). Cleared once an upgrade is offered, the target is reached or the
  target is blanked (`nothing_to_move_to`), which also calls off an ISO upgrade still only wanted (`repair_install::cancel_upgrade`). `feature_repair::report` is
  `windowsUpdateState.featureUpgrade` (`update_state.rs`, kept as text by the server: the whole state must stay under 4000
  characters, so reasons are cut at 160). The server words it (`FeatureUpgradeStatus.cs`). A repair step still `running`
  past `REPAIR_WORST_CASE_SECS` (both appraiser runs and the system repair, each to its budget) was cut off by a service
  restart, and is reported `interrupted`.
- **`kintsugi-agent.exe --diagnose-feature-upgrade`**: offline and read-only (no log, no state written): the release, the
  cached target, every verdict subkey, the appraiser tasks, the classification and what would happen next for a serviced and
  an unserviced build. Run it as SYSTEM through a one-off scheduled task for the same answer the service gets, and
  capture it through PowerShell's pipeline (`& .\kintsugi-agent.exe --diagnose-feature-upgrade | Out-File diag.txt`): a
  `cmd /c ... > file` redirect gives this windowed program no handles, so `attach_parent_console` sends the text to the task's
  hidden console and the file stays empty. The same holds for every `--diagnose-*` flag.
- **Not verified on a stuck PC** (none is reachable until this ships): that a full appraiser run with `AllowTelemetry=0`
  can succeed at all (if it cannot, an unserviced PC still gets the ISO; a serviced one stays "repairing" and on Failed
  Updates), how long it takes there, and whether Windows Update offers the upgrade within days of a fresh verdict.
  `feature_repair::real_windows` (the read, and the ignored appraiser run) is what was run on the HP.

## Kintsugi owning Windows Update's policy (`windows_update_policy.rs`)

Settings > Patching Policy's "Kintsugi manages Windows Update" (`manageWindowsUpdate` on `GET /api/patching-policy`, in the
policy cache with the rest; off until ticked). Left alone, Windows downloads, installs and restarts on its own schedule. An
RMM that patches the OS itself stops that with two values under `HKLM\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate\AU`,
`NoAutoUpdate` = 1 and `AUOptions` = 1: NinjaOne's "NinjaOne manages OS patches" mode sets exactly those and nothing else
(checked on a Ninja-managed test PC, 2026-12-03). They do not stop Kintsugi's own installs (`os_update` drives Windows
Update's interface directly); they stop Windows installing too, and restarting behind the restart policy's back. Once the
RMM goes, nothing would set them, so `tick` (after every check-in, off the refreshed cache) sets the same two.

- **It puts back only what it wrote.** A value already holding 1 (the RMM's) is left alone and not recorded, so while both
  are installed they agree and neither undoes the other. A value Kintsugi changes is recorded with what was there before
  in `windows-update-policy.json`, the first time only. Switched off, on Windows Server, on removal (`self_removal::run`,
  before `remove_files` deletes that file) and on a manual uninstall (`--release-windows-update`, which
  `packaging/uninstall.ps1` runs before it deletes the binary), each recorded value that still holds 1 is put back, or
  deleted if it was not there; one somebody changed since is no longer Kintsugi's and is left alone. A restore that fails
  stays recorded and is tried next hour. **A PC must never be left with Windows' own updates off and nothing managing
  them**, which is why every way the agent leaves a PC goes through `release`.
- **Never on Windows Server**, whose updates and restarts are its owner's, as for the unattended install. No cached policy
  yet changes nothing either way, so a first check-in that fails cannot hand Windows Update back.
- **A Group Policy that sets these differently and this would undo each other every hour.** Nothing detects it; switch one
  off. The rules (`take`, `give_back`) are tested against a map, and `Registry` itself against a scratch key under HKCU.
- **A leftover that stops the target release being offered is cleared too** (IP-1333), only while `manageWindowsUpdate` is
  on **and** `windowsTargetRelease` is set, never on Windows Server. Under the parent key
  `HKLM\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate` (the two above are under its `AU` subkey):
  `DeferFeatureUpdates` = 1 or `DeferFeatureUpdatesPeriodInDays` > 0 deletes both; `TargetReleaseVersion` = 1 with a
  `TargetReleaseVersionInfo` older than the target (`YYH1`/`YYH2`, compared as `feature_update::choose` does) deletes
  `TargetReleaseVersion`, `TargetReleaseVersionInfo` and `ProductVersion`. A pin to the target or newer, or text that is
  not a release, is left alone. Each deleted value is recorded with what it held (`deleted` in
  `windows-update-policy.json`, the first time only) and `release` puts it back (switched off, removal,
  `--release-windows-update`) **unless it is there again by then**: somebody set it, so it is theirs. A value that cannot
  be deleted is not recorded, one that cannot be put back is kept to try next hour. With a blank target (management still on) the deferral or pin
  is somebody's choice, not something in the way: nothing is cleared, and what was deleted is put back (`feature_step`). **A Group Policy that sets these back would undo
  this every hour**, as it would the two above. The rules (`clear_feature_blocks`, `restore_feature_blocks`) run against a
  map; the registry's number and text round trip against a scratch key under HKCU.

## Disk clean-up (`disk_cleanup.rs`, `disk_cleanup.ps1`)

The clean-up HTW ran from NinjaOne, moved into the agent (IP-1061, 0.80.0). **It deletes people's data**: besides
Windows Update's cache, temporary files, the Recycle Bin, crash dumps, logs and setup leftovers, it deletes **user
profiles nobody has signed in to for N days** (15 by default) with everything in them, **folders under `C:\Users` no
profile owns**, and Downloads items untouched for N days. Each of those three has its own switch. Members of the local
Administrators group, built-in accounts, whoever is signed in and the newest profile are never deleted. The module docs
say the rest; what is easy to break:

- **Administrators are protected by group membership, never by name** (`S-1-5-32-544` read through the WinNT provider,
  by SID for a profile and by name for a folder with no profile). The NinjaOne script listed the organisation's own
  account names, which cannot be in a public file; the group covers a break-glass account whatever it is called. A group
  that cannot be read stops the profile and folder phases, rather than deleting with nobody protected.

- **Settings come from the patching policy** (`windowsDiskCleanup` on `GET /api/patching-policy`, `policy::DiskCleanupPolicy`,
  an `Option` so an older server's policy and an older agent's cache both read as off). The script takes them as
  `$deleteProfiles`, `$profileDays` and the rest, set by `disk_cleanup.rs` from validated numbers only, never text.
- **Two ways in, and the switch gates only the first.** Automatic after the hourly check-in (below `freeSpaceGb`, at 10% of
  the drive's size free or less, under the 10 GB `update_download` needs, or `repair-short-of-space` left because the
  component-store repair waited for space or `os_update::install` failed for it), at most once a day.
  Requested: the server's `disk-cleanup` action on a log-collection request (`hardware_check::DISK_CLEANUP`), from the
  device report's "Free up space now". It runs whatever the switch says and is not held by the day's limit, but stamps it.
- **An automatic run empties the warned person's Downloads, an hour after they answer a popup warning**
  (`disk_cleanup::step`). With Downloads in the policy, a run that is due first leaves the warning in `disk-cleanup.json`;
  the tray's restart-prompt poll takes it (`take_notice`, chained after `hardware_check`'s in `restart_watch::answer`) and
  stamps it shown. Pressing either of the card's buttons sends `notice-answered` (`Command::NoticeAnswered`, handled in
  `restart_watch::answer` before the restart prompts), which stamps it answered (`note_answered`), and the first check-in
  50 minutes or more after the *answer* runs with `$emptyDownloadsOf` set to that one profile folder. The hour runs from
  the answer and not from the card going up, because a card on a PC left locked overnight was never read (review
  of #255): a card that times out after its 50 minutes, or is closed with its close box, leaves the run to the days rule.
  For the same reason no button has the focus, so a Return typed as the card takes the foreground cannot answer it. Only a PC with
  exactly one person signed in, at the console, with a tray running, can be warned: with two, the warning could reach the
  other one. Anyone else's Downloads, and every Downloads when nobody could be warned or the tray never took it, keep the
  days rule. A warning over two hours old is given again. Both threads write the file, so every write goes through
  `update_state` under its lock. The warning is a card like the restart prompts (`Notice.popup`, `restart_prompt::notice_card`),
  on a thread of its own so it never waits behind an unanswered restart prompt and is never held while the person
  presents; it stays up 50 minutes. A tray too old for the card ignores `popup` and shows the balloon (`Notice.text`),
  which can never be answered, so it only ever leads to the days rule. The text names no storage product ("somewhere
  safe, such as your cloud storage"): the card goes to every customer's fleet.
- **The component store clean-up (DISM `/StartComponentCleanup`) is the script's last phase and is left running when its time is up** (IP-1210).
  It can take an hour on a slow PC and used to come first with `-Wait`, so the agent's kill at `BUDGET` (60 minutes) lost the whole run: one PC's
  14 Dec run was "stopped after 60 minutes" with nothing reported. Now `$started` is taken at the top, every other phase runs, and DISM is
  started with `Start-Process -PassThru -WindowStyle Hidden` (no `-Wait`, so it holds none of the script's pipe) and given `WaitForExit` for what is left
  of **50 minutes** since `$started`. Out of time it prints "Component store clean-up is still running after N minutes; it finishes by itself":
  not a failure, and not killed, since stopping a servicing operation half way is worse (the reasoning `update_repair` gives for DISM and wusa). A DISM
  already running is not started beside. The script now ends before the kill and reports every other phase.
- **Still short of space after the clean-up: hibernation is turned off** (IP-1210, Shane: "Turn hibernation off"). `update_repair::mark_short_of_space`
  writes the bytes its package step needed into `repair-short-of-space` (decimal text; empty for the 10 GB pre-check and a failed install). `run_live` reads
  the marker **before** deleting it. If it existed (whatever the trigger, but never `Requested`), and after the run free space is below the marker's bytes
  (or `freeSpaceGb` GiB when empty) and `hiberfil.sys` exists, it runs `powercfg.exe /hibernate off` and prepends "Hibernation was turned off to
  free <size>, because a Windows update repair needed <needed> and the clean-up left <free>" to the event's detail (`hibernation_to_turn_off`, pure and
  tested). Kintsugi never turns it back on. Same `held` guards as the clean-up: never on Windows Server, never in maintenance.
- **More room for an update that is short of space (IP-1335).** Three additions, from IP-1273 item 9 (a PC short of room got
  about 3 GB from Windows' own leftovers and 5.6 GB from turning reserved storage off; another went from 10.3 to 36.2 GB):
  - **Reserved storage** (`reserved_storage.rs`, after the hour's pre-download). When an update is held for space (the
    pre-download's `Blocked::LowDisk` this pass, or the repair's request below) and `DISM /Online
    /Get-ReservedStorageState` says it is on, `DISM /Online /Set-ReservedStorageState /State:Disabled` (System32, fixed
    arguments) turns it off and `reserved-storage.json` `{ turned_off_at }` records it. It goes back on (`/State:Enabled`) at
    once what it was off for is over (below), after 7 days at most, and on removal (`self_removal::run`).
    **Only what Kintsugi turned off**: no record, no change. DISM refusing (servicing pending) is logged and tried again next
    hour, not a failure. Never on a server. `decide` is pure and tested; DISM's reserved-storage calls were **not run off
    Windows**. **"Installed" is not "no low-disk hold"** (review, findings 1 to 3): freeing room lifts the drive over 10 GB, so
    the update is then merely Ready. The record keeps the ids of the updates held for space (`held_ids`), and it comes back
    on only when none of them is in this hour's *finished* pre-download list (`begin_pass` clears it at the start, so a pass
    that times out is "unknown" and changes nothing) and `os_update::reboot_pending()` is false, or at 7 days. The repair's
    shortage is its own request file, `reserved-storage-request`, written by `update_repair::mark_short_of_space` and removed
    by `clear_gave_up`: never `repair-short-of-space`, which `disk_cleanup::run_live` deletes every run.
  - **`C:\$WinREAgent`** is removed by the script once its newest file is over a day old (a Windows RE update writes there),
    through `Remove-Safely` and never through a junction. **Before `takeown /R` and `icacls /T`, for it and for the upgrade
    leftovers** (`Get-UnsafeToTakeOver`, review finding 4): the folder and every directory under it must not be a reparse
    point (walked without descending into one) and its owner must be SYSTEM, TrustedInstaller or Administrators, else it is
    skipped with the reason in the output. A folder a standard user made at the drive root is owned by them.
  - **A 5-minute limit per step**: each `Measure-Bytes` call and each removal loop (`Remove-Junk`, Downloads, `$WinREAgent`)
    stops at `$stepLimitSeconds` (300) on a `Stopwatch`, prints "stopped after 5 minutes" and lists it in the result's
    `stoppedSteps`. A single `rd /s /q` already running is not interrupted. The script's own 60-minute budget is unchanged.
  - **Decided, not built: capping a grown page file** (13 GB on one PC). It needs a restart and changes memory settings, and
    reserved storage plus the clean-up covered every PC in the push. A DISM repair cut off by its own timeout (item 32)
    needs nothing: IP-1188's resume carries it on at the next rung (`update_repair.rs`, `Rung`).
- **Held, both ways**: on Windows Server, in maintenance, while a feature upgrade, a repair install, a Windows update or a
  `wusa` runs. A requested run held for a reason that passes reports `deferred`, so the action is asked again; a server
  reports `skipped`. Setup's folders are kept while a restart is pending or an upgrade or repair install is staged.
- **On the service thread, before the pre-download, killed at 60 minutes.** It stops Windows Update and empties its cache,
  so nothing else that touches Windows Update may run beside it.
- **What it did reaches the server as a `DiskCleanup` host event** on `/api/host-health-events` (no new route), saved
  first and resent each hour until taken. The server keeps it on the Activity timeline and out of device health.
- **An Installer package is in use if any user's product or patch names it.** The orphaned-package phase reads
  `ProductsEx('', 's-1-1-0', 7)` and `PatchesEx(..., 15)` as well as `Products`/`Patches`, and keeps a package either
  names. `Products` lists only the caller's own per-user installs and applied patches: as SYSTEM, on the Windows 11
  test PC, it called 12 packages (0.87 GB) orphans that a signed-in user's installs and a superseded patch still needed,
  and deleting one breaks repairing, patching or removing that program. A failed read of the list or of any product's
  patches stops the phase, deleting nothing; a product's own unreadable `LocalPackage` does not, since an advertised
  entry has none and would block the phase for good. Kept in step with the NinjaOne copy of the script. Check a change
  here as SYSTEM, not as an elevated user, whose own installs hide the gap.
- **Nothing is deleted through a junction or link.** The script checks every path it recurses into and every profile
  folder before deleting, because a user can plant a junction in a folder they own and SYSTEM would follow it.
- `kintsugi-agent.exe --preview-disk-cleanup` (elevated) runs the script with `$DryRun` against the cached policy and
  prints what it would delete. Nothing is deleted, sent or saved. **Run the preview on a test PC, not the live clean-up**:
  a live run deletes the stale profiles on it.

## What the user sees: a windowed program, drawn by hand

**The binary is a windowed (GUI-subsystem) program, so Windows never opens a console for it.** It
used to be a console program that hid its own window, and Windows 11 broke that: a console program
the logon task starts opens in Windows Terminal, and `ShowWindow(GetConsoleWindow(), SW_HIDE)` hides
only a stand-in window, not the Terminal tab. Users got a terminal streaming `agent.log`, and closing
it killed the tray. Now `--check-in` and the service mode borrow their parent's console instead
(`main::attach_parent_console`); the tray and session helper never do. The cost: a shell does not
wait for a windowed program, so run `--check-in` by hand as `start /wait kintsugi-agent.exe
--check-in` or `Start-Process -Wait -NoNewWindow`, which is what `install.ps1` does.

**Every child process the tray or the session helper starts needs `CREATE_NO_WINDOW`.** A console
program started from a process with no console gets a console window of its own, so a missing flag
is a PowerShell window flashing at the user — today only `tray_menu::format_due`, once per menu
refresh. The service's own spawns run in session 0 where nobody sees them, so they are unaffected.

**A click on the notification-area icon opens a popup, not a menu** (`tray_popup.rs`, IP-974).
Either button opens it: a borderless panel just above the icon on the display it is on, closed by a
click elsewhere, Esc, or a second click on the icon. It shows the menu's three status lines, "Check in
now" and "Install updates now", and the titles offered as Self-service, each with an Install button
whose row follows the install (`tray_menu::report_install`, set on the click and again by
`main::install_self_service` when the service answers). It is built from the same statics the menu
was (`tray_menu::panel`) and redrawn while open on `WM_POPUP_REFRESH`. Two things here are easy to
undo by accident. Pressing the mouse on the icon deactivates the popup *before* the icon reports the
click, so without `REOPEN_GUARD` the click that closes it would open it again. And its buttons pass no
key to it, so the notification-area thread's message loop hands every key to
`tray_popup::handle_key` first. `--preview-popups` shows it first, with an example offer in each state.

**Every popup is drawn by `popup.rs`**, not by stock controls: without an application manifest
those render in the Windows 2000 style, and a user report about exactly that is why. A `popup::Card`
is plain data (title, body, list, callout, progress, buttons), so `dialogs.rs` and
`progress_window.rs` build one and test the wording without a window; `popup` measures and paints it
with GDI, rasterises its own antialiased rounded rectangles for the pill buttons (GDI's `RoundRect`
has no antialiasing), and keeps the buttons as owner-drawn BUTTON windows so focus, Space and screen
readers still work. The card's words reach screen readers through a STATIC laid over the drawing,
subclassed to paint the card's pixels instead of its text (`popup::text_wnd_proc`). The palette,
Arial and the pill buttons follow the operator's web style guide, so the popups match the admin UI's
family rather than Windows' own controls.

**`kintsugi-agent.exe --preview-popups [--organisation "<name>"] [--logo <file.png>]` shows every
popup in turn with example content** (`preview.rs`), touching no service, queue or network, so it
runs on any Windows PC whether or not the agent is installed. It exists because the real flow can't
summon them on demand, and how they look is the one thing the tests can't check. Every pull request's
Windows build is kept as a CI artifact for exactly this (`kintsugi-agent-windows-pr<N>`).

**The update card is a popup too** (`update_card.rs`, IP-1278): pinned to the bottom-right corner while Windows installs an
update, with no buttons until it ends. See "The update card" above.

**DPI awareness is per thread, deliberately.** Each thread that owns a popup calls
`popup::enable_dpi_awareness` before creating a window; the process stays unaware, because the
session helper's GDI capture and pointer mapping were built against that, and changing it for the
whole process would change the resolution of every remote session.

**The organisation's name and logo come from the server**, in the patching policy
(`organisationName`, `organisationLogoPng`, set at Settings > Patching Policy) — not from
`config.toml`, which self-update never replaces, and not compiled in, because the repository is
public. `branding.rs` decodes the logo with a size cap and image limits, since the SYSTEM session
helper reads the same cache for the consent dialog and the banner.

**A laptop held only by battery is told to plug in** (IP-1333, `battery_notice.rs`). The agent installs Windows updates,
feature upgrades and repairs only on mains (`update_download::battery`, `feature_update::host_blocks`,
`update_repair::repair_blocked`), so a laptop never plugged in was never updated and nobody said so (the server's Autonomy
page now names it, "Waiting for mains power"). After each check-in `Agent::tick_battery_notice` records when the hold began
(`battery_hold_since` in `battery-notice.json`: on battery, room on the disk, a Windows update or feature upgrade waiting, which includes a target release set and not yet reached, so a PC held only by the feature upgrade's repair counts;
cleared on mains or when nothing waits), and the feature upgrade's repair, which waits on battery too, notes it as well
(`battery_notice::note_held`). The card rides on the tray's poll like the Downloads warning, as `restart_watch::answer`'s
third notice after the memory test and the clean-up: the service decides (`should_show`, pure: the hold at least 60
minutes old, somebody signed in, the device's **local time 08:00 to 18:00**, none in the last 4 hours, `battery_notice_at`),
and the tray only draws it, so a request from the tray side is a prompt, never an instruction. **It does not show while the Downloads warning's card is up unanswered** (`disk_cleanup::warning_awaits_answer`). And the tray now says which card was answered (`notice-answered:downloads` / `notice-answered:plug-in`, the kind taken from the notice it drew, `restart_prompt::NoticeKind`), so only the Downloads warning's OK calls `disk_cleanup::note_answered` whichever card came first. A bare `notice-answered` from a tray still on the build before kinds counts as the Downloads warning, as it always did; the plug-in card also waits while that warning is unanswered, since an old tray cannot say which it answered. It also asks whether the
PC is still on battery, since the hold is only refreshed hourly. Title "Plug in your laptop", one OK button, 50 minutes
up; a tray too old to draw it shows the same words as a balloon. Never on a server. `agent.exe --preview-popups` shows it.

## Couplings nothing enforces

- `forced_patch_run`'s application name `Windows` is also `os_update::OS_FAILURE_APPLICATION_NAME`
  and the admin UI's `windowsPatchNowName` (`web/lib/presentation/patch_health/patch_health_model.dart`).
  Change one and "Patch now" is accepted by the server and dropped by the agent as an application it
  cannot find.
- `system_info::MICROSOFT_STORE_NAME` ("Microsoft Store") is the name of the Required software title
  that puts the Store back on PCs a provisioning debloat script removed it from (IP-940). The title is
  detected by that exact inventory name, so it is assigned to every Windows host and acts only on the
  ones without the Store. Rename either and every host with the Store gets the install row hourly.
  The entry has no application identifier on purpose, so Kintsugi never tries to patch the Store.
- Windows PowerShell 5.1 decodes a BOM-less `.ps1` using the system ANSI code page, not UTF-8. The
  Windows agent writes every script with a UTF-8 BOM for exactly that reason, and the
  server-written ones are kept ASCII-only as well.
- `session_launcher::HELPER_ARGUMENT` and the `--remote-session-helper` arm in `main` are the same
  string in two places. Rename one and the helper starts, fails to recognise its own mode, runs an
  ordinary check-in instead, and the session times out having produced no frame — with nothing in
  either log saying why.
- The Windows ConPTY path is **compile-checked but never executed** by anything here — the
  docker + mingw + wine arrangement has no console host, so `pty.rs`'s tests there cover the pure
  half only (command-line quoting, the environment block). The Unix agents' `pty.rs` does have live
  tests against a real shell for the behaviour the three share.
- **The Windows service's pipe has one instance, so a connection handed out twice is a session
  lost.** `ConnectNamedPipe` on an instance whose client is still connected does not wait for a new
  one — it returns `ERROR_PIPE_CONNECTED` for the client already there, which reads as success — so
  an accept loop that runs ahead of its consumer hands out the same client repeatedly, and dropping
  any copy runs `DisconnectNamedPipe` on the instance the others are using. Combined with a helper
  leaked by a `relay()` that returned `Err` (which is why `Relay` has a `Drop`), that cost the
  *next* screen session: the stale helper's connection was discarded and took the freshly launched
  helper's pipe with it, failing the first write with error 233 and losing the session before the
  request was even sent. `PipeListener::accept` now waits for the outstanding connection to be
  dropped, and `start_session_helper` drains the channel before launching. Keep both — either alone
  leaves a window.

## Device health

`health.rs` reads the System event log through PowerShell (`os_update::run_powershell`) and reports
Kernel-Power 41, EventLog 6008, WER 1001, WHEA-Logger fatal/corrected events, and Windows Memory
Diagnostic finding errors (MemoryDiagnostics-Results 1102/1202, as `HardwareErrorFatal` with source
"Windows Memory Diagnostic", so a failed test opens a new investigation) to
`/api/host-health-events` — see "Device health" in `src/CLAUDE.md`. Read-only, newest 20 per kind, a
one-line excerpt each. Called from `service.rs` on each check-in before the self-update. The time reached
is kept beside the other state files and written only after the server accepted the report. Needs the
`time` crate's `parsing` feature.

## Log collection

`log_collection.rs` answers an administrator's request for this PC's event log. On every check-in
(`service.rs`, right after the device-health report) it does one GET to `/api/log-collection-requests`;
nothing pending means it returns at once. A claimed request (`periodDays`, `detail`) makes it read the
**System** and **Application** logs through PowerShell (`os_update::run_powershell`, `Get-WinEvent`,
newest first, at most 25,000 events; Critical/Error/Warning, plus Information for "Everything") and
POST the gzipped JSON to `/api/log-collection-results`. Only an epoch integer and fixed strings go into
the script. Caps: 20,000 entries and 5 MiB of gzip; the oldest are dropped first and `truncatedBefore`
carries the oldest time kept. Strictly read-only: no files, no registry writes. Best-effort: every error
is logged and swallowed. `powershell.exe` is run by `os_update::run_powershell_within` with a 5 minute
deadline and is **killed** when it passes (output read on threads, `try_wait` polled), then a POST to
`/api/log-collection-failures` says so; a failed read is reported the same way, and so are output that
is empty or not JSON (the script prints `[]` for a real empty log) and a log that was read but did not
reach the server. The scripts start with `os_update::UTF8_OUTPUT`, because Windows PowerShell 5.1 writes
redirected output in the OEM code page and the agent decodes it as UTF-8. The request is consumed by the
GET, so it reaches the admin at the next hourly check-in, not instantly. Uses `flate2` with the pure-Rust
backend only.

**The agent's own log goes with it (IP-1182, `agent_log.rs`).** The service's `service.log` and each person's tray
`agent.log` (`%LOCALAPPDATA%\Kintsugi\kintsugi-agent`, under every profile in the Users folder) are read in the same
thread and budget, for the request's days and its detail (INFO is "Information"), and added as entries in the event
log's shape with the source **"Kintsugi agent"** or **"Kintsugi tray"**, so the server and the admin UI needed no
change. A line with no timestamp is the rest of the line before it. Only the last 16 MiB of each file is read
(`service.log` is never rotated) and at most 5,000 entries from each, so the upload's shared 20,000 is not taken from the
event logs. **Every line is scrubbed** (`agent_log::scrub`, tested by planting each kind): the enrollment token's value,
a Falcon CID shape, PEM blocks, bearer tokens and JWTs, and the value after names such as `token=` or `"password":`. What
is written to the log was already scrubbed where it is written (`upgrade::redact`, `security_agents::redact`); this is
the second pass. **A tray log is the person's file**, so it is read only when its path still resolves to that place under
that profile (no junction) and it has one link (no hard link): either would let a standard user point this SYSTEM read
at a file they cannot read. Those are checked **on the open handle** and the file is read through it (`open_tray_log`,
opened with `FILE_FLAG_OPEN_REPARSE_POINT`), never checked by path and opened again, which left a moment to swap one in.
The agent's log is read first, and **it is sent even when the event-log read fails**, with one "Kintsugi agent" Error
entry saying why the event logs are missing (`log_collection::combine`); only when both give nothing does the collection
fail as before. Why it exists: two PCs stopped installing Windows for three days with nothing on Failed
Updates, and every line that would say why (a held cycle, a forced run with nothing to do, an install refused) is in
these two files and not in Windows' event logs.

## Hardware checks and fixes for an unstable-device investigation

`hardware_check.rs` and `cper.rs` (0.43.0). The server's automatic investigation of an Unstable Windows
host adds `hardwareCheck: true` and `actions` (`memory-test`, `device-updates`) to the log-collection
request it already makes. `log_collection` then runs one read-only PowerShell pass **beside** the log read, inside the same
five-minute budget (38 seconds on the HP, most of it the Windows Update search), from a file rather than inline
(`os_update::run_powershell_file_within`, IP-1163: Falcon blocks its `MACHINE_PROBE` on the command line; see "Run from a
file, never inline" under the hardware inventory), runs the actions after
both, and uploads a `hardware` object with the log, capped at 32 KB by dropping the oldest fatal errors
and shutdowns. A log read that fails reports the failure and runs no action, so nothing changes without
its outcome reaching the server. The actions are the only things in log collection that change the
machine; each is logged and reported `done`, `skipped` or `failed`, and an unknown action string is
ignored. There is no WUA lock to take: everything here runs on the service thread, which is also the
only thread that installs Windows updates.

**Two more actions are the server's repair ladder (0.64.0, IP-1026)**, asked for one step at a time, each only after
the device kept crashing past the step before (`DeviceRepairLadder` in `src/CLAUDE.md`):
- `system-repair` runs `SYSTEM_REPAIR_SCRIPT`: DISM RestoreHealth, `sfc /scannow`, then `Repair-Volume -Scan` on the
  system drive, all from System32. DISM and SFC go through `Start-Process` for `os_update`'s reason (a budget that kills
  PowerShell leaves them to finish, the safe direction for servicing). A scan that finds anything runs `fsutil dirty
  set`, so Windows' own boot-time check fixes the volume at the next restart, never a fix on a volume in use. Mains
  power only (no charge floor: it changes no firmware), never on a server, and killed at `SYSTEM_REPAIR_BUDGET` (75
  minutes). `done` follows DISM's exit (0 or 3010); SFC's code is reported as it is, since Microsoft documents none.
  It is deferred while the feature-upgrade worker runs (an upgrade, or `feature_repair`'s DISM), so two DISM runs never
  overlap. It holds the service thread for that long, so check-ins wait behind it; the server gives a collection carrying
  fixes two hours (`CollectingTimeoutWithFixes`), and this budget plus the log read must stay under it. On the HP
  (2 Dec 2026) the script parsed cleanly and its scan answered `NoErrorsFound`; DISM and SFC were not run there.
- `repair-install` calls `repair_install::request`, which makes an in-place repair install `Wanted` at once (one already
  wanted, running or staged is reported `done` with the reason, since the step is under way). `tick` after the check-in
  does the rest exactly as for broken servicing. Never on a server. The outcome reaches the server only with the next
  investigation.
- `maker-bios` (0.65.0) is the ladder's second step, an HP's newest BIOS. See "The maker's BIOS" below.

**`deferred` is the fourth outcome, and the server counts on it** (0.64.0, Roman's review of #204). An action held back
for a reason that passes reports `deferred`, not `skipped`: device updates or the system repair on battery or with the
power state unknown, and every action when the hardware checks did not finish. The server then does not count the step
as tried and asks for it again (`DeviceRepairLadder.MaxAttempts`). `skipped` is kept for what retrying would not change:
a server, nothing offered, a memory test that ran recently or left no result.

**A WHEA fatal event is a CPER record, and nobody could read it before.** WHEA-Logger 1 carries only
`RawData` (`Properties[1]`; the pass takes whichever property is a byte array, for event 18), which
Event Viewer shows as hex, so "read the WHEA record" was a step neither a person nor the AI could do.
`cper.rs` parses the UEFI header (signature, section count, notification type) and each section
descriptor (type, severity, FRU text when its validation bit says so), and inside the bodies the x86
processor's check types, the memory card/module/bank and the PCIe device and its address. The HP test
laptop's fatal records (3 and 9 Nov 2026) are **`BOOT` notifications with six "Firmware Error Record
Reference" sections each**: SoC firmware record type 2, GUID `8f87f311-c998-4d9e-a0c4-6065518c4f6d`,
the record these Intel "AI PC" laptops write for the SoC's CrashLog. They mean "the firmware recorded a
crash after a hang or a hard power-off", not memory or processor, and that one fact is what the
investigation most needed. No public document we found ties that GUID to CrashLog by name, so the agent
sends the type and GUID as the section's `detail` and leaves naming it to the server. The fixtures in `tests/fixtures/cper/` are those two records with
every section body zeroed (the repository is public; platform, partition and FRU ids were zero already),
plus synthetic processor, memory and PCIe sections in the tests.

**"Was it on battery when it went down" comes from the log, not the user.** Kernel-Power 105 records
`AcOnline` and both capacities at every power-source change. Each 41/6008 pair (one crash logs both,
seconds apart in the same boot) is anchored to the boot that logged it (the Kernel-General 12 before
it) and joined to the last 105 **before that boot**: Windows logs a 105 of its own two seconds after
the 41, on battery with zero capacity, so joining to the last 105 before the 41 read every crash as
"on battery". Name the provider too, since a smart-card driver logs a 105 of its own. `chargePercent`
is the charge at that change, an upper bound on battery. Battery wear needs `Get-WmiObject` for
`BatteryStaticData`: `Get-CimInstance` answers it "Generic failure" on the HP.

**Firmware and driver updates come only from Windows Update, never from a maker's tool.** `device-updates`
installs every update Windows Update offers this device with `Type='Driver'`, of any `DriverClass`
(on the HP on 30 Nov 2026: "Intel SoftwareComponent Driver Update" and "HP Inc. System Driver Update",
both `OtherHardware`), because the owner wants an investigation to fix as much as it can by itself. HP,
Dell and Lenovo business models publish their BIOS the same way, as class `Firmware` (the HP got BIOS
01.05.04 as "HP Firmware Driver Update (1.5.4.0)"). Each update is signed by the maker and Microsoft,
Windows suspends BitLocker for exactly one reboot in its own firmware capsule flow, and nothing is
downloaded from or run by a third party, so there is no supply chain to defend here.
`os_update::install_device_updates` is the ordinary install script with `$driverIds` set: it searches
`Type='Driver'` and takes only the ids the pass saw offered a minute before. It is skipped on a server,
with nothing offered, on battery, or below 50% charge (the firmware rule, kept for every driver so it is
one rule), is killed after 30 minutes (a graphics driver can be hundreds of megabytes), and **never
restarts**: what needs a restart is finished at the person's next one, which `reboot_pending` and the
restart policy already see. A driver that needs no restart takes effect at once, as when Windows Update
installs it by itself. The report's `deviceUpdates.lastInstalled` is the latest five driver and firmware
installs from the update history, told apart by title ("<maker> <class> Driver Update (<version>)"),
because a history entry carries no update type. The server compares the BIOS against the maker's catalog
itself; a newer BIOS Windows Update does not offer is installed only by `maker-bios`, below, and only on an HP.

**The memory test is a one-shot boot entry.** `bcdedit /set {memdiag} passcount 1` (one pass, about 15
minutes; a failure there is logged and the test runs Windows' default two) then
`bcdedit /bootsequence {memdiag}`, the same as `mdsched.exe`'s "check at next restart": the next boot
runs memtest and the one after is Windows. It is skipped:
- on a server;
- when a result is under 30 days old;
- while one is pending: `memory-test.json` in the state directory says it was scheduled, with no restart
  and no result since, under 14 days ago (past that it may be scheduled again);
- for good after a test that left no result. See below.

The person is told once, by a balloon: `restart_watch::answer` puts `hardware_check::take_notice` on the
tray's 30-second `RestartPrompt` poll whether or not the restart prompts are on, and the tray shows it
with `tray_menu::notify`. A host with no tray running is told when one next polls, unless it has
restarted by then. The result is read back by `health.rs` (above).

**On the HP ProBook 4 G1i the test switches the machine off and leaves no result, so the action is
opt-in.** The server's "Schedule a memory test" switch is off by default (#171). This was tested on the
HP twice, 30 Nov and 1 Dec 2026, BIOS 01.05.04, 32 GB:
- once scheduled by this agent;
- once by Shane running `mdsched.exe` himself, "Restart now and check for problems".

Both times the same thing happened:
- Windows restarted cleanly (1074, 109 Reboot, 13).
- Boot manager used up the one-shot.
- The HP was then **off** until someone pressed the power button: 12 hours the first time, at most 16
  minutes after the restart the second.
- No MemoryDiagnostics-Results event of any id was logged, even after sign-in.
- There was no WHEA record, so neither power-off was a SoC crash.
- It was on AC, and BitLocker unlocked by TPM, with the expected 24641s after a cold boot.

Windows logs nothing from the memtest phase, and the measured-boot log is saved only for boots that reach
Windows, so whether the pass finished can't be told. Three things follow in `hardware_check.rs`:
- **No second test.** A test whose restart has happened with no newer result is *unfinished*
  (`MemoryTestState::unfinished`), and `memory-test` is then skipped for good with "The last memory test
  (<date>) left no result after the restart". Only a newer result clears it. On a test PC, delete
  `memory-test.json` to try again.
- **The report keeps saying so.** After the restart, `memoryTest` is still `{ scheduledUtc }`, with
  `lastRunUtc` absent or older than it. Within this shape the server can't tell "waiting for the restart"
  from "restarted, no result".
- **The balloon warns of the power-off:** "the computer may switch itself off: press the power button".

It stays available to try on Dell and Lenovo.

**Running the actions by hand on a test PC.** `hardware_check::real_windows::the_requested_actions_run_as_log_collection_runs_them`
is ignored, and with `KINTSUGI_HARDWARE_ACTIONS=memory-test,device-updates` it runs the actions for real
through `start` and `finish`, as log collection does, minus the HTTP. **Run it as SYSTEM** (a one-off
scheduled task), not from an SSH or remote PowerShell session. In one of those, Windows Update's COM API
refuses to download with `0x80070005` even when elevated. On the HP that read as both drivers failing,
and the same run as SYSTEM installed them. The service is SYSTEM, so the agent itself never meets this.

**Real-machine tests.** `log_collection::real_windows`, `hardware_check::real_windows` (it prints the
report it read) and `health::real_windows` run the real PowerShell scripts through `run_powershell` and parse what `Get-WinEvent` really returns. They are `cfg(windows)`, so they run on CI's Windows runner but not under Wine (Wine has no PowerShell: use `-- --skip real_windows` there). They check the format, not failures.

## CrowdStrike out of the way of a repair install (`falcon_uninstall.rs`, IP-1342)

The `falcon-uninstall` log-collection action, one step of the server's CrowdStrike repair route (`FalconRepairRoute*` in
`src/CLAUDE.md`): a repair install that rolled back on a CrowdStrike boot driver (`CSBoot.sys`, 0xC1900101) is run again
with Falcon off the PC, then Kintsugi's own security-agent install puts Falcon back. **Only an administrator's click on one
PC starts it**; the agent never decides. Done by hand for two PCs on 21 and 22 Dec 2026 (IP-1273), and this is that route.

- **Falcon's own cached uninstaller, as a direct child of the service.** `pick_uninstaller` reads the CrowdStrike Windows
  Sensor's Add/Remove Programs entry (both HKLM views) and takes `BundleCachePath`, else the program in `UninstallString`, but
  the registry only *names* a file and the service runs it as SYSTEM, so `validated_uninstaller` checks it again right before
  it runs (IP-1342 review): it is resolved (`canonicalize`), must be `FalconSensor_Windows.x64.exe` directly inside a bundle folder
  of **this machine's `%ProgramData%\Package Cache`** (`is_in_package_cache`; a user's `%LOCALAPPDATA%\Package Cache` or another drive is
  refused), neither it nor its folder may be a link, junction or other reparse point, and Windows must report a valid
  **CrowdStrike, Inc.** Authenticode signature on it (`security_install::crowdstrike_signature_ok`, the check the downloaded installer
  already gets). Any failure is `skipped` with the reason, and nothing runs. It then runs `/uninstall /quiet /norestart /log
  <falcon-uninstall.log in the state directory>` through `upgrade::run_bounded` (15 minutes, tree killed on timeout). **Not
  a scheduled task**: from Task Scheduler it failed 0x80070005, and on battery a scheduled task never started (IP-1273
  items 25, 26). IP-1336's job object was not merged when this was written; move to it when it is.
- **It does not switch uninstall protection off.** The server does that through the Falcon API, for that one host, before
  it sends the action. With protection on, the uninstaller refuses and the action fails with the last 20 lines of its log.
- **Done means `CSAgent` is gone** (its Services key), however the uninstaller ended: after the 15-minute kill with `CSAgent` already absent the action stamps the flag, arms the repair and answers `done`, not `failed` (`verdict`). Otherwise `failed`: the repair would roll back on the same driver. Then
  `repair_install::request` arms the repair install as a `repair-install` action does (one already wanted or running is
  fine). `skipped`: a server, Windows setup running, Falcon not installed, no uninstall entry, installer not on the disk.
- **The per-device security-install flag** (`security-agent-install-enabled`) is written with `falcon-repair-route` before
  the uninstaller runs, so the install pass will run the reinstall job the server queues. **Only when absent**: an
  administrator's own flag is left as it is. When the uninstall has finished the flag gains a second line,
  `uninstalled=<epoch>` (`stamp_uninstalled`). `falcon_uninstall::after_probe`, called after each security-agent report, deletes
  the flag only on a **fresh** check: one whose `checked_at` is after that stamp, that says Falcon is ok, with the `CSAgent`
  service key really present (`check_ends_the_hold`). **Why:** the security-agent check is cached for 55 minutes, so a check made
  before the uninstall still said ok and deleted the flag in the same cycle as the uninstall, and the reinstall job was never asked for
  (IP-1342 review). A flag with no stamp is left alone. After that the install pass goes back to off, as it was by hand on 22 Dec.
  **A failed uninstall removes the flag this call made** (`abandon_flag`: start error, timeout, `CSAgent` still there), since the stamp-only `after_probe` would never clear an unstamped one;
  a flag already there is not this call's to remove. **A second request after a lost answer says `done`** (`already_uninstalled`: flag ours, stamped, `CSAgent` gone),
  not "not installed": the first answer may never have reached the server, because removing the sensor can drop the network.
- **The rollback report already names the driver**: `rollback_reason` says "setup could not copy CrowdStrike\CSBoot.sys
  into the new Windows" with "setup result 0xC1900101-0x20017", which is what the server matches to offer the button.
- **The repair install's outcome is reported, for the server** (`repair_install::report`, `windowsUpdateState.repairInstall`):
  `{stage: idle|wanted|running|staged, outcome: repaired|gaveUp, outcomeUtc}`, in the check-in's existing `windowsUpdateState`, no new
  route. `repaired` is the restart that showed `InstallDate` moved; `gaveUp` is a rollback, a setup refusal, a failed copy or every medium
  on offer already tried (said once per request, so its time stays the first). Only a repair's, never an upgrade's. The route
  waits on it before Falcon goes back, instead of guessing from a restart. Pinned by `the_repair_install_goes_under_the_name_the_server_reads`
  here and `RepairInstallReportTests` on the server.
- Tests: the ARP pick (`the_sensors_cached_uninstaller_is_picked_from_its_entry`, `nothing_but_falcons_installer_...`),
  the command line, the log tail and the flag round trip. **The uninstall itself has not run against a real sensor from
  here**; `hardware_check`'s Fake covers the action's wiring.

## The maker's BIOS (`maker_bios.rs`, 0.65.0)

The repair ladder's second step (`maker-bios`): an HP's newest BIOS, for an unstable PC whose BIOS the server found
behind when Windows Update offers no newer one. Decided by Shane on 2 Dec 2026: automatic once a release is 14 days old,
HP only, ladder devices only. The server's half (where the package comes from, why nobody approves it) is "Maker BIOS
updates" in `src/CLAUDE.md`.

- **Inline in the hardware check, like `device-updates`**, so the action's outcome is HP's flasher's own answer: the
  log collection carries the identity for it (`log_collection` → `hardware_check::finish`). Gated there first: never on a
  server, mains power and half a charge (`power_allows_device_updates`), and a board and BIOS version the pass read. On
  battery or with the power unknown it answers `deferred`, as does Kintsugi or the download not answering and a repair
  install under way, so the server asks again; a package already staged answers `done`.
- **Checked before anything runs.** The offer (`/api/agent-packages/maker-bios`) must hold an `HP` package for this
  board, under `is_package_file_name`'s shape and at most 64 MB, carrying Kintsugi's signature over `canonical_text`
  against the pinned key. A version already installed, or a package tried before, is `skipped`. The download must be the
  signed size and hash. Then PowerShell checks the SoftPaq is Authenticode-valid and signed `O=HP Inc.`, and unpacks it
  (`-e -s -f <folder>`, confirmed on the HP test laptop). **The flasher it unpacks is not checked again, on purpose**:
  HP does not sign `HpFirmwareUpdRec64.exe` itself. It is catalog-signed by "Microsoft Windows Hardware Compatibility
  Publisher", so `Get-AuthenticodeSignature` says Valid only on a PC that already holds that catalog (the HP test laptop
  does, from Windows Update's HP firmware), and a check for HP's name refused it there too. What vouches for it is the
  HP-signed SoftPaq it came out of, unpacked into the agent's own folder, which only SYSTEM and Administrators can write.
- **BitLocker for exactly one restart, and never a restart.** The script suspends BitLocker on the system drive with
  `-RebootCount 1` and runs `HpFirmwareUpdRec64.exe -s -b -r` (silent, BitLocker, no restart), switches compiled in
  here: nothing from the server or HP's catalog reaches the command line. Exit 0 or 3010 is staged: HP's flasher puts
  the BIOS in the EFI system partition and the firmware flashes it at the next restart, which `awaiting_restart` reports
  to `reboot_pending` and `restart_state` (the flasher sets neither registry key), so the restart policy and prompts take
  it from there. Anything else resumes BitLocker at once and is put into words from the SoftPaq's own `.cva`:
  128 a BIOS setup password (Kintsugi holds none), 1602 a BIOS too old for this package, 282 already installed.
- **After the restart** (`tick`, after each check-in, no network) the BIOS version says whether it took; one that did not
  is never tried again (`maker-bios.json`'s `tried`). BitLocker is resumed if this agent suspended it and it is still
  off, since HP's `-b` may suspend it again for longer than one restart. The download folder is emptied as soon as the
  flasher returns.
- **Run on the HP test laptop as SYSTEM (2 Dec 2026), the script exactly as shipped.** HP's SoftPaq for it (sp174391,
  01.05.04) matched HP's catalog SHA-256, carried HP's signature, and unpacked with `-e -s -f` into
  `HpFirmwareUpdRec64.exe` and the BIOS image. The flasher's log (`HpFirmwareUpdRec64.log` beside it) showed what it
  does by itself: it checks AC power ("Silent Mode: System is on AC power"), reads whether a BIOS setup password is set
  through HP's WMI, copies `firmware.bin` to the EFI partition's `\EFI\HP\DEVFW\`, sets HP's firmware-update flag,
  takes no backup on a Sure Start machine, and **shows HP's own toast to the signed-in person to click and restart**,
  beside Kintsugi's restart prompts. It returned 3010 and BitLocker's suspend count was 1. **It re-flashes the same
  version** ("forcing EFI(Delay) flash") instead of returning the `.cva`'s 282, which is why the agent never runs it on a
  BIOS that already is the package's version. The flasher's text file lists `-f`, `-p`, `-s`, `-b` and `-?` but not
  `-r`; `-r` is in HP's own silent line (the `.cva`'s `SilentInstall`), and with it the flasher did not restart.
  That run is HP's own same-version flash; a flash to a newer release has still not been seen.

## Device baselines (audit, plus an enforce pilot)

`baseline.rs` fetches `GET /api/baseline` on each check-in, right after the health report, caches it
like `policy.json` (`baseline.json`), verifies each document against the pinned artifact-signing key
before reading anything (the cache included), reads each machine-scope item from HKLM's 64-bit view
with `KEY_READ`, and posts only what differs from the states the server sent back, plus every
correction. **Its machine write path is `write_machine_value`, and `ENFORCEABLE` bounds it**: a drifted
item in `enforce` mode is set back only when its exact path, value name and type are in that
compiled-in list and its data is within that entry's range, then read again and reported with "set
back by Kintsugi (was …)". The range is what stops a signed document enforcing a value's "off", such as
`InactivityTimeoutSecs` 0; data outside it is reported "not set back" and never written. Nothing else is
ever created, set or deleted, whatever a signed document says, so the list, not the signing key, is
what limits a SYSTEM write. Widening it is a reviewed change here and in the server's
`BaselineItemRules.EnforceableValues`; `BaselineEnforceTests` fails if the two differ.
User-scope items and items whose value is a secret are reported not-applicable without being read,
and anything under `HKLM\SAM` or `HKLM\SECURITY` is refused as an error without being read
(`is_protected_path`, the second check behind the server's `BaselineItemRules.ProtectedRoots`).
See "Device baselines" in `src/CLAUDE.md` for the server's half.

**One inventory entry per application name, and the lowest version wins.** `scan_installed_programs` reads the
two HKLM views, HKCU and every signed-in user's hive, then `keep_one_per_name` keeps one: a machine-wide entry beats
any per-user one outright, and among entries of the same kind the *lowest* version is kept. Highest would hide a
machine-wide Chrome 120 that failed to patch behind one user's own Chrome 131, which switches off CVE matching,
the patch queue and the failure reconciler for the vulnerable copy. Per-user entries exist only while that user is
signed in, so letting them outrank a machine-wide one would make a host's version flap between hourly check-ins.
An application found *only* per user is reported with `perUserOnly: true` (omitted otherwise): its version is the
lowest among whoever is signed in, so user A's failed update to 1.91 reads as done once A signs out and only user
B's 1.91 is left. The server stores it as `InstalledApplication.PerUserOnly`, and the failure reconciler never
closes a failure on such a row from the version alone.

**The inventory's winget and Chocolatey commands are killed after `PACKAGE_MANAGER_BUDGET` (5 minutes)**
(`system_info::run_package_manager`, IP-980). They ran with no time limit, and the inventory comes
before self-update in every check-in, so one hung `winget list` or `choco outdated` stopped the PC's
check-ins at the inventory for good: it went on registering every hour, so it looked online, and
never uploaded an inventory or updated itself out of it (NSW-8RB9234900E sat on 0.30.3 that way).
A command killed at the budget reads exactly as one that failed: that manager's packages are left
out of that one inventory, and the registry scan still reports the applications. It goes through
`upgrade::run_bounded`, which kills the whole process tree, because a child left holding the output
pipe would otherwise keep the scan waiting just the same.

**A per-user MSI can sit in HKLM's uninstall key, and winget names it after a catalog package anyway.** Whose
install an MSI is lives in `Installer\UserData\<SID>\Products\<packed product code>`, not in where its uninstall
entry is. `winget list` as SYSTEM pinned `Amazon.AWSCLI` on a user's own "AWS Command Line Interface v2 (User)"
(a different product from Amazon's MSI), so every cycle ran `winget upgrade` as SYSTEM, which cannot touch another
user's install, exited 0 and left the copy where it was: a failed patch every hour. `per_user_msi_names` finds
those entries and `scan_winget` reports them with `perUserOnly: true` and no id, which keeps them out of every
patch cycle while the server still shows them as behind. A name a machine-wide entry also carries is never
treated this way.

**A winget package installed for one person is flagged the same way** (IP-1176). A manifest with `Scope: user`
(Logi Tune, IAP Desktop) installs into the person's profile and registers under their HKCU, yet `winget list` as
SYSTEM names it with its catalog id, and claiming that name in `ManagedKeys` made the registry scan skip the person's
own entry before it could be flagged. Every hour `winget upgrade` as SYSTEM installed the package for SYSTEM and left
the person's copy where it was. `per_user_registry_names` collects the `DisplayName`s in every real user's hive
(`is_user_hive_sid`) and in SYSTEM's own HKCU, under both spellings `ManagedKeys::claims` matches (raw and
version-stripped), and drops any entry either spelling of which an HKLM view also carries; `scan_winget` adds them to
the per-user set, so such a row goes out with `perUserOnly: true` and no id, as a per-user MSI does, and the server
serves it nothing (`InstallationRules.IsServedAnUpgrade`). It only reads (`KEY_READ`): nothing from a user's hive or
SYSTEM's profile is run, passed or deleted (IP-1165), and SYSTEM's leftover copies stay where they are.

**A `winget list` row with an `ARP\...` id is not a winget package, and is left to the registry scan.** winget
gives that id to an uninstall entry no source matches (PDFCreator: `ARP\Machine\X64\{8960FCDD-...}`). It cannot
upgrade by it, and `upgrade::reject_unsafe_script_argument` refuses its backslashes, so as a winget row it failed a
patch every cycle. `winget_rows` now neither reports nor claims it, so `scan_installed_programs` reports it under its
subkey name and the server researches a `Windows`-bucket script for it like any unmanaged program. `MSIX\...` rows
stay winget rows: an AppX package has no uninstall entry to fall back to. An `ARP\` row that is a per-user MSI keeps
its id-less winget row, because the registry scan would report it machine-wide and patchable (IP-958).

## The hardware inventory (`hardware_inventory.rs`, IP-1135)

What the PC is made of, sent on the check-in as `hardwareInventory` for the server's Snipe-IT sync, which replaces
NinjaOne's "Snipe bitbucket" script (`HTW-Infra/ninja-scripts`, `ninja-updated/Snipe bitbucket.ps1`). The behaviour is
ported, not the code. The server's half is "What the PC is made of" in `src/CLAUDE.md`.

- **Facts, never a decision.** No Snipe token, no model name ("i5/16/512"), no category and no SIM sentence: the agent
  reports what Windows says, and the server formats and writes. `simStatus` and `esimProfileState` are closed word lists
  (`SIM_STATUSES`, `ESIM_PROFILE_STATES`) the server checks.
- **Every fact optional; absent is "could not tell".** `diskSerials` and `monitors` are present, maybe empty, only when
  their read worked. A PC with no mobile broadband hardware sends no `cellular`; one with hardware but no working modem
  sends `modemDisabled` and nothing else.
- **One machine probe, shared.** `hardware_check::MACHINE_PROBE` and `parse_machine` are what both the investigation's pass
  and this one read the maker and model through, plus `BIOS_DESCRIPTION`, which is the model on a Lenovo (its
  `Win32_ComputerSystem.Model` is the machine type), as the script did.
- **Cellular: the MDM bridge as SYSTEM first, netsh second** (memory `project_snipe_cellular_fields`): `MDM_eUICCs_01` for
  the EID, `MDM_DeviceStatus_CellularIdentities01_01` for IMEI, IMSI, ICCID, phone and carrier, `netsh mbn` for the ready
  state, the eSIM slot and the fallbacks. netsh's `readyinfo` alone read an active eSIM as no SIM. netsh goes through
  `cmd /c` (a direct `& netsh mbn` answered "'mbn' is not recognized" as SYSTEM), so the interface name is matched
  against `^[A-Za-z0-9 _.\-]{1,64}$` before it reaches that command line. Three deliberate differences from the script:
  `5G` matches only as a word (the script's matched "5GHz" Wi-Fi adapters); the 30-second wait for the eUICC runs only
  when the LPA had to be started; and the second IMEI is the bridge's second executor, never the script's WinRT slot swap
  (a minute as the signed-in user, tearing down the cellular registration). Which executor holds the eSIM on a dual-IMEI
  modem is **not verified on real hardware**.
- **Monitors: the script's filters, in Rust** (`parse_monitors`, tested): internal panels (`VideoOutputTechnology` 6, 11,
  0x80000000) out; a nameless panel of 17 inches or less out; a serial of zeros or under three characters out; at most 16.
  The diagonal comes from the EDID's centimetres; the resolution is the largest listed mode. The script also raised each
  monitor's resolution to the graphics card's current one, which is a setting, not a fact about the monitor, so that is
  not ported. WmiMonitorID's texts are printed as their UTF-16 codes and decoded here, so no text can break a line.
- **Run from a file, never inline** (IP-1156, IP-1163). `collect` writes the pass, with a BOM, to `hardware-inventory.ps1`
  (`config::hardware_inventory_script_path`, beside `hardware-inventory.json`), runs it with `-File` and deletes it after
  success, failure or the two-minute kill alike, through `os_update::run_powershell_file_within`: `printers.rs::execute`'s
  pattern and launch flags, lifted into one helper. As `-Command <script>` CrowdStrike Falcon refused the process at creation on the HP
  test laptop ("Access is denied", os error 5; a "ReconCommands" detection), on the command line's *content*: SYSTEM
  PowerShell with WMI, MDM-bridge and `netsh mbn` reads inline is what a hijacked agent would run, and the block is right.
  So there is **no Falcon exclusion, by decision** (IP-1134, 11 Dec 2026): one for `kintsugi-agent.exe` would blind Falcon
  on every PC to exactly that. The `-File` run launched, as Ninja's file-based "Snipe bitbucket" launcher always has.
  `collect_runs_the_pass_from_a_file_never_inline` pins that no `-Command`/`-EncodedCommand` and no script text reaches
  the command line. `hardware_check::read`, whose pass carries the same `MACHINE_PROBE`, goes through the same helper
  with a file of its own (`hardware-check.ps1`, `config::hardware_check_script_path`), so the two never share a path;
  `read_runs_the_pass_from_its_own_file_never_inline` pins it. IP-1166 moved the other three SYSTEM passes with WMI/CIM
  hardware reads the same way, each with its own file beside the others and a test pinning it through
  `os_update::assert_runs_from_its_own_file`:

  | Pass | When | File (`config::`) | Budget |
  |---|---|---|---|
  | `hardware_inventory::collect` | every check-in | `hardware-inventory.ps1` (`hardware_inventory_script_path`) | 2 min |
  | `hardware_check::read` | an unstable-device investigation | `hardware-check.ps1` (`hardware_check_script_path`) | the collection's |
  | `disk_encryption::state` (`Win32_EncryptableVolume`) | every check-in | `disk-encryption.ps1` (`disk_encryption_script_path`) | 60 s |
  | `bitlocker_keys::read` (`Win32_EncryptableVolume`, the recovery passwords) | every check-in that reports `on` or `suspended` | `bitlocker-keys.ps1` (`bitlocker_keys_script_path`) | 60 s |
  | `bitlocker::system::run` (every read and action of the `bitlocker` item: volume, TPM, add a password, TPM protector, encrypt, resume, delete a protector) | a check-in with a `bitlocker` item | `bitlocker.ps1` (`bitlocker_script_path`, one file: its calls run one after another) | 60 s read, the action budget otherwise |
  | `system_info::read_firmware_identity` (`Win32_ComputerSystemProduct`, BIOS, BaseBoard, SystemEnclosure) | `Agent::new`, only when the registry serial is missing | `firmware-identity.ps1` (`firmware_identity_script_path`) | 2 min |
  | `repair_install::suspend_bitlocker` | after setup's log shows a TPM reseal failure | `repair-bitlocker-suspend.ps1` (`repair_bitlocker_suspend_script_path`) | 120 s |
  | `repair_install::resume_bitlocker` | first tick after the restart, only when this run suspended | `repair-bitlocker-resume.ps1` (`repair_bitlocker_resume_script_path`) | 120 s |
  | `maker_bios::tick` (`Win32_BIOS`, BitLocker resume) | the first check-in after a staged HP BIOS's restart | `maker-bios-check.ps1` (`maker_bios_check_script_path`) | 60 s |

  The firmware pass had no budget before (`run_powershell` waits for ever); it got the inventory's two minutes rather
  than BitLocker's one because it runs at service start, when WMI may still be starting, and a pass killed there falls
  to the lower rungs of the serial chain. IP-1186 moved the two BitLocker passes the same way: they reached `main` inline (IP-1157, IP-1159) after the rule above was
  written, and no script text holds a secret (a protector ID is a GUID; the passwords are only in `bitlocker_keys::read`'s
  stdout). Their tests are `read_runs_the_pass_from_its_own_file_never_inline` and `every_script_runs_from_the_one_file_never_inline`.
  **Every one needs the state directory to exist, and the helper never makes
  it**: `install.ps1` makes and locks it before its first `--check-in`, and the service's `logging::init` (its log is
  there) runs before `Agent::new`, so even the firmware read at the first start has it. A write that fails is an error
  like a PowerShell that would not start: BitLocker says `unknown`, the firmware read finds nothing (the chain goes on to
  `MachineGuid`, as it always did when that pass failed), and the maker BIOS's read waits for the next check-in. The BIOS
  flash itself (`maker_bios::stage`) still runs inline and was left out on purpose: its command line carries no
  `Get-CimInstance`/WMI query, only the SoftPaq's signature check, BitLocker's cmdlets and HP's flasher.
  **The rule for new code: a SYSTEM PowerShell pass that
  inventories the machine (WMI/CIM hardware or system reads) goes through `run_powershell_file_within` with its own
  path in `config`, never `run_powershell_within`.** Under `-File` a script's exit code is 0 unless it exits or throws,
  where `-Command` also failed on a last command that set `$?` false; both passes run with `SilentlyContinue` and parse
  their `KEY=value` lines either way. Of IP-1166's three, BitLocker's is the only one that reads the exit code, and its
  only failures are `-ErrorAction Stop` throws, which end a `-File` run with 1 as before (and leave no numbers, which is
  `unknown` anyway); the firmware pass ends in `ConvertTo-Json` with every query `SilentlyContinue`, so exits 0 in both
  forms; `maker_bios::tick` ignores the code. So no script gained an explicit `exit`.
- **Sent when changed or a day old** (`due`): collected every check-in (one PowerShell pass, killed at two minutes),
  compared with `hardware-inventory.json`, which is written only after the server answered the check-in. An inventory with
  no fact in it is never sent.
- **Verified on one real PC only**: the HP test laptop, as SYSTEM with `-File` (10 Dec 2026, 4.3 s, correct machine
  facts, no monitor attached, no modem). An external monitor, a modem and which IMEI is the eSIM's are still untested.

## Turning BitLocker on: the `bitlocker` baseline item (`bitlocker.rs`, IP-1159)

Judged in `baseline::evaluate_with` like `google-mdm`, against `bitlocker::system::System`, which holds the check-in's
client so the item can use IP-1158's escrow exchange. Audit reads and reports; enforce does one of two things, and the
module docs list every guard. What is easy to break:

- **The order is the safety property.** Recovery password, escrow **confirmed** by a fresh IDs-only question
  (`bitlocker_keys::escrow_and_confirm`; the answer to the request that carried the password is not taken as proof),
  TPM protector, `Encrypt`. `nothing_is_encrypted_when_the_server_refuses_the_escrow` proves it with a fake server that
  does not keep the key. A protector added by a failed attempt is reused next time, never added to, and never deleted.
- **Only WMI, only fixed calls.** `ProtectKeyWithNumericalPassword`, `ProtectKeyWithTPM` (`FVE_E_PROTECTOR_EXISTS` is
  success), `Encrypt` with `EncryptionFlags` 1 and a method number from the compiled-in `METHODS` (6 or 7), and
  `EnableKeyProtectors`. Nothing from the document but that number reaches a script, and never `manage-bde`, whose text is
  translated.
- **Nothing while Windows is serviced** (`System::servicing`): `repair_install::pending` (wanted, running or staged),
  `feature_update::running`, `os_update::install_running`, `maker_bios::awaiting_restart`, and any `reboot_pending`, which
  is the only sign a feature upgrade is staged. A PC waiting for a restart is turned on after it.
- **The server guard is the baseline fetch.** `System::server_answered` is whether `baseline::refresh` got this
  check-in's copy from the server rather than the cache. The escrow status cannot be the guard: on a PC with no recovery
  password it asks the server nothing.
- **One item acts per check-in** (`claim_enforce`, a `Cell` on the one `System` built per check-in), the rest audit.
- **A resume needs a usable TPM and a TPM protector** (`TPMPROTECTORS=`, the count of key protector types 1, 4, 5 and 6,
  absent when any read failed). `EnableKeyProtectors` needs only some protector, so without these it could bring
  protection back on the recovery password alone. The HP answered `TPMPROTECTORS=1`.
- **A resume needs a plain 0 from `GetSuspendCount`.** On the HP (build 26300, 11 Dec 2026, protection on) the method
  answered `ERROR_NOT_SUPPORTED` (0x80070032) *and* printed a count of 0, so `Suspend::from_answer` reads the return value
  first. Microsoft documents the count as restarts left (0 to 15) and does not say what 0 means; it is read as
  `-RebootCount 0`, "until resumed". A suspended volume's answer has not been watched on a real PC: the card forbids
  suspending one.
- **Tests.** The decisions and their order run against `Fake` anywhere the agent builds; the scripts' output formats were
  read on the HP (`the_scripts_output_is_read` holds its real answer). No real protector was added, no volume encrypted and
  no suspension resumed by this agent yet: that is the reviewer's real-world acceptance, on the HP, with Shane's go-ahead.

**A third-party Store or MSIX app is reported by `msix_inventory.rs`, because nothing else sees it** (IP-1179). It has
no uninstall entry, and `winget list` as SYSTEM lists only SYSTEM's own packages: on the HP test laptop (Windows 11
26H2) the ChatGPT desktop app installed for one user never appeared in it, so a Prohibited title for it read compliant
on a PC that had it. One PowerShell pass after the Store row reads `Get-AppxPackage -AllUsers` (installed for some user)
and the provisioned list from `AppxAllUserStore\Applications` (not `Get-AppxProvisionedPackage`, which costs a DISM
start each hour), and reports one row per **package name** (`OpenAI.Codex`), the lowest version, with no identifier (so
never patched) and `perUserOnly` unless provisioned. Package names, not display names: a display name is often an
`ms-resource:` reference, and "ChatGPT" would collide with a browser web app's uninstall entry. Microsoft's own packages
(`8wekyb3d8bbwe`, `cw5n1h2txyewy`), frameworks, resource and `System` packages are left out; on the HP that left 11
rows. A name another source already reported keeps that source's row (`service::msix_rows_not_already_reported`), which
happens when SYSTEM has a staged copy and winget lists it. A query that fails or is cut short (no `DONE` line) reports no
MSIX rows that hour and logs why. A software title detects these rows by name or "detect as" prefix like any other.

The same pass collects optional reporting evidence for the primary installation
of each name. Keep Store and System signed package families only for installed
copies with the same name, version and scope. Require provisioning for that
specific family and version before reporting machine scope. An id-less per-user
WinGet row can match a signed user installation of the exact version even when
the package is also provisioned. Keep the row per-user with no upgrade id.
Include frameworks already on the list. Report conflicts in `disputedTitles` so a WinGet identifier
cannot reinstate the rejected family. Send other distinct versions installed for
a user in `signedUserCopies`, with their own family and version. A provisioned
package alone supplies no user copy. Multiple publishers invalidate the name.
Report an empty array on a successful scan with no other versions. More than
512 extra versions leaves the scan incomplete and discards all extra rows.
A failed or older scan cannot clear findings for these copies.
These observations never replace the primary version or resolve
its dispute. The separate publisher list
requires agreement across registry observations for one name, version and scope.
For a machine MSI the service can corroborate an already reported product code
against the machine Installer registry's name, version and publisher. These reads
never run an installer, grant patch authority or send a user identity.

Within the same Windows build and registration hour the service can repeat the
inventory once after a failed scan or a first sign-in. Leave the scheduled check-in
alone and skip the retry if the next one is within five minutes. This path runs
only the inventory report and never repeats the installation or policy passes.

`service::tests::real_inventory_as_the_check_in_sends_it` (ignored) prints the whole inventory; run it as SYSTEM.

## Read-only confirmation of installed Framework updates

On a scheduled pass with a successful empty update search and no restart pending,
send history immediately after registration and the removal check. Inventory,
maintenance and downloads could otherwise consume the five-minute window. The
ordinary history send still runs after downloads for other scans and failed
registrations. Attempt it only once per pass. Manual check-ins skip it.

After reading Windows Update history, `update_history.rs` can corroborate a successful
.NET Framework security installation using a separate offline Windows Update search.
The update ID, title and KB must agree. The machine must have booted since installation
and have no pending restart. Send the current build as optional `installedOnBuild` on
that history entry only. A timeout, ambiguous result or incomplete history omits
confirmation and still sends the ordinary history. The additional search has a
15-second budget. It cannot install updates, change update policy or start a retry.

## Why a PC is behind: the Windows Update policy and last scan

`update_diagnostics.rs` sends `windowsUpdate` on every check-in (`CreateHostCommand.WindowsUpdate`; the server's half, and
`DETECTION_MISMATCH`, is in "Hosts" in `src/CLAUDE.md`). It is **read-only**: `KEY_READ` on HKLM's 64-bit view, never a write,
and it never changes a Windows Update setting (the one module that does is `windows_update_policy.rs`, and only when the
patching policy says so: see "Kintsugi owning Windows Update's policy"). Two parts:

- **Policy**, from `HKLM\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate`: `WUServer`, `DeferQualityUpdates` and
  `DeferQualityUpdatesPeriodInDays`, `PauseQualityUpdates`, `PauseFeatureUpdates`, and the target release (`TargetReleaseVersionInfo`
  only while `TargetReleaseVersion` is 1: a name left behind with the switch off pins nothing). `UseWUServer` and
  `NoAutoUpdate` are read from the `AU` subkey, where Windows keeps them. A missing key is `None`, and the server replaces the
  whole policy each time, so a removed WSUS policy stops showing.
- **Scan**: what the agent's own update search (`os_update::check`, the `RESULT=` and `COUNT=` lines of `SEARCH_SCRIPT`) said:
  Windows' result code (2 is succeeded), how many updates it found, when, plus Windows' own `LastSuccessTime` from
  `Auto Update\Results\Detect` when that key exists. A search that fails sends no scan, so the server keeps the last good one;
  output with no `RESULT=` or no `COUNT=` is not a scan, because an invented "found 0" would read as a mismatch.

Not sent, on purpose: the build and revision (`operatingSystemVersionId` already is) and any "latest KB". The rules are tested
against a fake registry; the PowerShell output format was checked against a real Windows PC, but the registry reads
themselves (`Registry`) are only compile-checked: no test runs them.

## Managed Outlook signatures (per-person baseline items)

An `outlook-signature` item is the first baseline item judged per signed-in person rather than per
host. `baseline::evaluate` does not judge it: it collects it from the verified document and
`outlook_signature::check_people` takes over, after the host's own items and before the one report.
It lists the interactive sessions (`presence::user_sessions`), takes each one's token with
`WTSQueryUserToken`, its SID from `TokenUser` and its GCPW email, and posts them to
`/api/baseline-people`. **The server decides who each session is**; a 404 is an older server, and the
step is skipped. For each person it resolved who has a copy, the agent judges the item as that person
and adds the result to `/api/baseline-results` with `subject` = the email, only when it differs from
the states the server sent back for that person. A person with no copy is not reported and nothing of
theirs is touched. Nothing is ever deleted but one thing: when the copy says `reply: false` (the person
turned the signature off for replies at the source), a reply default that still names ours is removed,
which is Outlook's "(none)". A reply signature the person picked is never touched.

**Why impersonation.** The writes land in the person's profile and hive, which the person controls, so
a SYSTEM write there is a gift to anyone who can plant a junction or a hard link (the PowerShell
predecessor needed a reparse-point walk and delete-then-CreateNew for exactly that). Here every read and
write runs on a thread of its own under `ImpersonateLoggedOnUser`, so it has the person's rights and no
more: a planted link reaches only what they could write already. This is the opposite of
`session_launcher`, which keeps SYSTEM's rights on purpose. `Impersonation`'s `Drop` calls
`RevertToSelf` on any return or panic, and the thread ends straight after, so nothing else ever runs
under the person's token. The folder is `SHGetKnownFolderPath(FOLDERID_RoamingAppData)` for that
token, which honours folder redirection, and the hive is `RegOpenCurrentUser`, which is the
impersonated person's while impersonating (the service's predefined `HKEY_CURRENT_USER` is SYSTEM's).
Nothing on that thread logs.

**Why a fixed write list.** A signed document says *what* signature, never *where*: every target is
built from `baseline::SIGNATURE_WRITES` (`outlook_signature::build_target`) and checked against it
again before each write (`is_listed`), so a stolen signing key reaches the two signature files and four
default-signature values and nothing else. The only server-supplied part of any target is the
signature name, checked against the server's own rule first (`is_valid_signature_name`, the mirror of
`BaselineItemRules.IsValidSignatureName`). `<profile>` must be one key name and `<account>` eight hex
digits. Widening the list is a reviewed change here and in `BaselineItemRules.SignatureWrites`;
`OutlookSignatureItemTests` fails if the two differ, as `BaselineEnforceTests` does for `ENFORCEABLE`.

**What it checks and writes**, ported from HTW-Infra/ninja-scripts
`outlook-signature/Set-OutlookSignature.ps1` (worker 1.0.1):

- `<signatureName>.htm` as UTF-8 with BOM and `.txt` as UTF-16LE with BOM, compared byte for byte
  (by SHA-256) with exactly what would be written. The served copy's own `sha256` is checked first.
  **Every read of a file in the person's profile goes through `read_capped`**, which stops at
  `MAX_PERSON_FILE_BYTES` (1 MiB) + 1 byte however big the file is or claims to be. The person owns that
  folder, so without the cap any signed-in user could make the SYSTEM service allocate as much as they
  like. 1 MiB is twice the largest file this module writes (the UTF-16 `.txt` of a 256 KiB body), so a
  file over it cannot be the managed copy: it counts as different, and enforce rewrites it. Any new read
  of a person-controlled file belongs behind the same function, through `PersonStore::read_file`.
- The accounts that are the person's: any account whose `Account Name` or `Email` is the address, or
  GWSMO's own mailbox account, named exactly `Google Workspace` or `Google Apps`, in a profile named
  `<email> - …`. Account strings may be REG_SZ or REG_BINARY UTF-16LE (`account_text`).
- `New Signature` and `Reply-Forward Signature` on each matched account, and `MailSettings`'
  `NewSignature` and `ReplySignature` (REG_EXPAND_SZ) as the fallback. **Ours is always made the
  default**, replacing one the person chose — except the two reply defaults when the copy says
  `reply: false`. Then a reply default is right when it is anything but ours, and enforce removes it
  (`drop_value`, against the same write list) only while it still names ours.
- Outlook 16.0 only; no 16.0 profile is not applicable. The folder is always `Signatures`: the script
  honoured a localised folder name from `Common\General`, and the write list does not.

Enforce writes only what drifted, files before the registry (a default naming a file that failed to
write would leave the person with no signature), creates the folder if it is missing, reads it all back,
and reports "set by Kintsugi (was: …)". Audit reads and reports only. Observed text says what differs,
e.g. `htm differs; default on 1 of 2 accounts`.

**The GCPW key** is `HKLM\SOFTWARE\Google\GCPW\Users\<SID>`, value `email`, from the 64-bit view.
Confirmed against Chromium's GCPW source: `gcp_strings.cc` defines `kUserEmail = L"email"`, and
`reg_utils.cc` reads user properties from `kGcpUsersRootKeyName` (`Software\Google\GCPW\Users`) plus the
SID. It is keyed by SID because GCPW cuts local usernames short and they can collide. It is a hint the
server checks against its copies, never an identity it takes on trust; absent, it is sent as null.

**Tests.** The pure half (account matching, the name rule, target building and refusal, the encodings,
the guard, judging against a fake profile) runs anywhere the agent builds. `outlook_signature::tests::real_windows`
impersonates the test process's own user and round-trips the person's folder, hive and the guard; it is
`cfg(windows)` and runs on CI's Windows runner (skip it under Wine).

## The repair ladder for a damaged component store

`update_repair.rs`. **The ladder is entered by a damaged-store code, or by any install failure Kintsugi has no repair for** (IP-1210,
`update_repair::store_failure`). The first pass is the damaged-store codes below, as ever. The second takes the first
*install* line (`install result code 4` or `5`, then `, 0x<8 hex>`) whose code is not in `NOT_FOR_THE_LADDER` and not a network
code: the ladder's first rung is a second install, so a one-off clears there, and a code nobody has listed yet then gets DISM,
the standalone package (wusa, not the Windows Update client) and the in-place repair install, where it got nothing before
(0x80070005 on a PC that failed a cumulative update three times). Left out, each for a reason in its doc comment: 0x00000000,
0x80240035 (another update failed), 0x8024001e and 0x8007045b (shutting down: IP-1153), 0x80070bc9 (a restart clears it),
0x8024000b and 0x80240016 (cancelled, another install running), 0x80070070 and 0x80070027 (disk full: the clean-up's job), every
`SERVICE_DIED_CODES` and `DOWNLOAD_CACHE_CODES` code (they keep their own repair in `os_update::repair_for`, so 0x8024200D still
clears the download cache), 0x80246016 (`install_package_instead`'s), and the network codes (0x80244\*, 0x80072e\*, 0x80072f\*,
0x80240438, 0x80240439, 0x80240440). `download result code` lines and a search exception never match: only install lines are read.
When `os_update::install` fails with one of `DAMAGED_STORE_CODES` (0x800F081F, 0x800F0831, 0x80073712,
0x800F0922, and since December 2026 0x800F0993, 0x80070306, 0x800F0989, 0x800736B3 and the undocumented 0x800F0991) it does not make the single DISM repair any more; it runs a ladder and stops at the first step that lets the install
through: **1** a second install, **2** `DISM /RestoreHealth` and install again, **3** the update's standalone `.msu` from the
Microsoft Update Catalog, installed with `wusa`, and install again (what is left pending), **4** fail with
`NEEDS_REPAIR: <KB>, <code> still fails after ...`, the original failure inside it. Step 4 goes to the server as the failed
Windows update, where `OperatingSystemUpdateFailure` has a row for the marker ("Needs an in-place repair install"). The step
that fixed an install is logged ("was fixed by ..."); a fix is reported to the server as the ordinary success, with no field
for the step. Any other failure keeps its old path (`repair_for`: the Windows Update services restart, or none).

**A download refused because nobody was signed in gets step 3 alone (IP-1182).** 0x80246016 (WU_E_DM_UNAUTHORIZED_NO_USER
in the SDK's wuerror.h; Microsoft's published lists have only its neighbour 0x80246017) is Windows Update's download
manager refusing to fetch with no user signed in, so a PC patched by the unattended paths could fail it for ever.
`update_repair::install_package_instead` installs the update's standalone package (the same `Steps::msu`, which downloads
from the catalog itself and installs with `wusa` as SYSTEM), then installs once more for the rest of the batch. No second
install, no DISM, nothing remembered and no `NEEDS_REPAIR`: the store is not damaged. Blocked (battery, disk) or
no KB leaves the failure as it was; a package that fails puts `the update's standalone package from the Microsoft Update
Catalog was tried instead` in front of it, which `OperatingSystemUpdateFailure` matches.

**A checked package is kept for the next attempt (IP-1182, Roman's review).** Step 3 used to empty
`config::update_repair_dir()` before and after every attempt, so each install that failed again downloaded the package
again (up to 8 GiB; at most once a day here, since the tray's cycle and the unattended install are daily, and the hourly
silent pass never installs a cumulative update). Now each file is named for the catalog's SHA-256
(`package_file_name`), downloaded to a `.part` file that becomes the package only once its hash matches, and kept when
wusa did not take it. The next attempt asks the catalog again, hashes the kept file again (`cached_or_fetched`) and checks
its signature again, so nothing is trusted that this run did not check. Files for another update, or more than a week old,
are deleted, and the folder goes once the package installed, the disk is short, or any install of Windows updates works
(`update_repair::discard_packages`, from `os_update::install`). **Keeping them must not cost the space checks** (IP-1182
review): a reused package is checked for room to unpack (twice its size plus 2 GiB, `check_unpack_space`) before wusa
gets it, so too little room is `NotEnoughSpace` and `REPAIR_BLOCKED`, never a failed repair. A low-disk block deletes them
(`on_block`), and `tidy_kept_packages` runs after every hourly check-in to delete them all under the 10 GiB floor and the
week-old ones otherwise: the step that used to delete them never runs on a disk that low.

**The catalog has no API; its two pages are read as text, and the formats were taken from the live pages** (30 Nov 2026).
`Search.aspx?q=<KB>` lists a row per product, architecture and Windows release, and **the row is picked by KB, product and
architecture** (`pick_update`, against this PC's build and architecture read from the registry), never by the failed update's
title: Windows Update names it "2026-11 Security Update (KB5132061) (26200.9974)" and the catalog "2026-11 Cumulative Update for
Windows 11, version 25H2 for x64-based Systems (KB5132061) (26200.9974)", so they do not agree. Checked against live pages on
1 Dec 2026: KB5044284 lists a server row, a Windows 11 arm64 row and a Windows 11 x64 row; KB5066835 lists Windows 11 24H2 and
25H2, each for arm64 and x64, plus server. A "server" row is never taken for a client PC. When two rows are left, the PC's
feature release (`feature_release`: 26100 is 24H2, 26200 25H2, 26300 26H2, with the catalog's two spellings of "version") or
its build in the title's "(26200." tells them apart; more than one or none gives up rather than install somebody else's
update. `DownloadDialog.aspx` takes the `updateIDs` JSON and answers with `downloadInformation[0].files[N].url` and `.sha256`
(format re-checked live on 1 Dec 2026): a 24H2 cumulative update lists **two** files, a checkpoint update first, and both are
installed in that order. If Microsoft changes either page, step 3 fails and the ladder goes on to step 4, which is safe.

**Nothing from the catalog is trusted on its word.** A file is used only if its address is https on `*.delivery.mp.microsoft.com`
or `*.windowsupdate.com` with a plain `.msu` path (`trusted_url`), its SHA-256 equals the catalog's, and
`Get-AuthenticodeSignature` says Valid with `O=Microsoft Corporation`; every file is checked before the first is installed.
It is kept in `config::update_repair_dir()` inside the locked state directory, and kept for the next attempt only when wusa did not take it (see "A checked package is kept" above). Only a validated KB, an
update id and our own file paths reach a PowerShell script. The `.msu` Authenticode check was run on a real Windows 11 PC (1 Dec 2026) against the 533 MB checkpoint package for KB5132061 x64 from the live catalog: its SHA-256 matched the catalog's, and `Get-AuthenticodeSignature` said `Valid` with the signer `CN=Microsoft Corporation, O=Microsoft Corporation`, which is what `signature_is_microsofts` accepts. The package is a WIM (it starts `MSWIM`), not a CAB. Step 3 was run on a real PC (2 Dec 2026, an HP on Windows 11 26H2): the catalog search, both downloads, both hashes and both signatures were right, and it found the two faults fixed below.

**It waits when the host should not be worked on.** Before the ladder does anything, `Steps::blocked` asks the same questions `update_download` asks before it downloads: less than 10 GB free on the system drive, a battery at 30% or lower (and not on AC). If any holds, the install fails with `REPAIR_BLOCKED: the component store repair of <KB> was not started: <why>. ... It is tried again at the next install`. The text carries no HRESULT (the original failure goes to the log only), because `repair_install::is_servicing_broken` matches the code and two blocked boots would otherwise make a repair install wanted. No `NEEDS_REPAIR`, nothing remembered, no second install, no DISM, no download. Step 3's own space check (three times the package plus 2 GB, read when the download starts) is the same kind of answer: a host with 10 to 16 GB free passes the check above and then fails it, and that is `REPAIR_BLOCKED` too (`NotEnoughSpace`), not `NEEDS_REPAIR`, so it earns no three-day give-up and no in-place repair install. A reading that fails counts as nothing in the way. **Windows Server is refused by the catalog step** (`Target::this_pc`, through `system_info::is_server`): Server 2025 shares build 26100 with Windows 11 24H2, so `pick_update` would take the client package. And **a `wusa` left running after a timeout blocks the next install**: the timeout kills the PowerShell that started it, not wusa itself (started with `Start-Process`, like DISM, so it finishes what it began), so `os_update::install`, `install_without_restart` and `repair_install` (in `tick`, and again right before setup starts) refuse while `update_repair::package_install_running` sees one.

**Limits.** The catalog and download clients follow no redirects. A page is read to at most 4 MiB, a package to at most 8 GiB (`Content-Length` refused above it, and the copy stopped at it; it was 4 GiB until a live answer for KB5132061 x64 listed a 4.73 GB file) and each download has a total deadline of 90 minutes, checked after every chunk in `copy_capped` (reqwest's blocking `.timeout()` restarts on every read, so it cannot bound a transfer; the client's own timeout is a 5-minute stall limit instead), and a catalog answer with more than two files is refused. A download also needs free space: its length times three (download plus wusa's unpacking) plus 2 GB, read when the file starts, so the second file counts what the first took. The whole of step 3 is at most `MSU_STEP_WORST_CASE` (294 minutes), which `os_update::PROMPTED_INSTALL_WORST_CASE` (the tray's and the self-update helper's wait) adds to the other installs and DISM: 594 minutes, so a test pins that it stays above. **Each of the ladder's own installs is killed after `os_update::LADDER_INSTALL_BUDGET` (60 minutes)**, the figure that worst case counts; the first install, the one that failed, is `os_update::install`'s ordinary one and has no deadline of its own.

**The download-cache clear cannot hang or leave Windows Update stopped** (IP-1210, `os_update::CLEAR_DOWNLOAD_CACHE`, for 0x80070002, 0x80070003, 0x80246007, 0x8024200D, 0x80092004). It used to `Stop-Service wuauserv, bits`, which waits for ever on a busy service, then delete the folder's contents: one PC's clear "did not finish in time" and a kill there can leave both stopped. Now each service not already Stopped gets `.Stop()` (a request, not a wait) and is polled every 2 s for up to 120; still running means "Windows Update was busy and did not stop within 2 minutes", exit 1, nothing deleted. Otherwise `Download` is *renamed* to `Download.kintsugi-old` (any older one removed first with `cmd /c rd /s /q`) and an empty `Download` made, the services start again in `finally`, and only then is the old folder deleted. A delete cut short is harmless: the next clear removes it first. `run_clear_download_cache` also starts both services (60 s) when the 5-minute budget kills the script. Still only `SoftwareDistribution\Download`. If the rename works but the new `Download` cannot be created, the old folder is renamed back and the failure says so (IP-1210, Roman's review).

**`DISM /RestoreHealth` waits for a DISM already running** (IP-1210, Roman's review): the disk clean-up leaves `/StartComponentCleanup` running on purpose, and two DISMs cannot service the store at once, so the repair would fail on a healthy PC and send it down the package and repair-install rungs. `RESTORE_HEALTH` looks for a `Dism` process, waits up to 20 minutes (inside its unchanged 45-minute budget; it cannot match the clean-up's 50), and prints `DISM_BUSY` if one is still going. The ladder then ends the attempt with a `REPAIR_BLOCKED` text (no HRESULT), remembers nothing and does not escalate; the next install tries again. 0x80242014 (post-reboot operation still in progress) and 0x80240017 (not applicable) are in `NOT_FOR_THE_LADDER`; 0x80242016 (unexpected state after a finished post-reboot operation) is not.

**An interrupted step is not a failed repair (IP-1153).** A step that hit its deadline (`os_update::timed_out`, a stalled read, the download's 90 minutes, `TookTooLong`) or lost the network (a connect or DNS error, a reset connection) says nothing about the store: the PC slept, shut down or went offline part-way. `interrupted` tells it from a step that finished and failed, and the ladder stops there for this run: no further step (DISM, wusa and the install's own Windows Update work are started to outlive the kill, so the killed one may still be running), no `NEEDS_REPAIR`, no give-up, and a failure that leads with `REPAIR_INTERRUPTED` and carries no HRESULT (`tried` goes to the log only), for the reason `REPAIR_BLOCKED` has none. It carries on at the next install. Before this, four PCs on KB5135566 (December 2026) ended in `NEEDS_REPAIR` with every step "did not finish in time" or offline, and went on toward an in-place repair install that had rolled back on Falcon's CSBoot.sys every time it ran. **It is bounded**: `update-repair.json` counts interrupted runs for the same update (the KB; see `GaveUp::same_update`), and the third in a row (`INTERRUPTED_RUNS_STOPPED`, 2, have stopped) goes on through the steps exactly as before and may end in `NEEDS_REPAIR`, so a PC that always sleeps mid-DISM still gets there. A run that ends in `NEEDS_REPAIR` resets the count, an install that goes through deletes it, and one blocked at the top (battery, disk) leaves it as it was. A wusa restart (3010) before the interrupted install still travels in the text as `REBOOT_REQUIRED_MARKER`. **A cut-short run resumes after the rung it was cut short at (IP-1188).** The budgets are fixed (second install 60 minutes, DISM and wusa 45) and a slow PC is cut off by the same one on every run: one PC's first install alone took 4h35m, and its ladder looped on the second install. The work a cut-short step started keeps going without us (DISM and wusa outlive the kill, and the next run's own first install is the retry a cut-short install was), so repeating the rung only repeats the loop. `update-repair.json` therefore also keeps `resume`, a `Rung` (`secondinstall`, `dism`, `package`, `done`; absent in an older agent's file means the top), and `run_ladder` skips every rung before it, noting each in the `tried` text. The step that was cut short gives the rung: the second install resumes at DISM; DISM and the install after it at the package; the package step itself at the package again (a downloaded package is kept and hashed again, and wusa answers an installed one 2359302, which `msu_result` takes as success); the install after the package at `Done`, which goes straight to `NEEDS_REPAIR`. With no KB the package rung is `Done`. The third, carry-on run resumes from the same point. **The count and the resume point belong to the KB, not the code** (`GaveUp::same_update`): a first install failed 0x800F081F and its second 0x800F0993 in one run, and a changed code must not send the ladder back to the top. The give-up keeps KB and code (`GaveUp::matches`). **The catalog not listing the update yet is a cut-short package step** (`NotListedYet`, from `matching_updates` finding no row): Windows Update offers a KB before the catalog lists it (KB5143579 on 11 Dec 2026, the 26H2 row three days later), and that answer used to cost a PC its rung, the three-day give-up and a repair install. More than one matching row is still a plain failure. The budgets, `INTERRUPTED_RUNS_STOPPED` and `GIVE_UP_FOR_SECS` are unchanged. The server reads the marker as "Kintsugi's repair of Windows Update was interrupted", Kintsugi's to finish.

**A metered connection holds nothing (IP-1321, Shane 22 Dec 2026).** The fleet's cellular SIM laptops never left a metered line, so the IP-1210 three-day wait and the IP-1273 download hold both went. The agent no longer reads the connection cost anywhere; a low battery and a full disk still block. An old `repair-metered-since.json` is left on disk, harmless. The server's
`OperatingSystemUpdateFailure` has no row for `REPAIR_BLOCKED`, so nothing there changed. The repair install's own media download is not covered.

**It does not repeat itself every cycle.** When the ladder ends in `NEEDS_REPAIR` it writes `update-repair.json` (the KB, the code, the time; the same one record holds the interrupted-run count above, with no time). For the next three days (`GIVE_UP_FOR_SECS`) the same KB with the same code skips the second install, DISM and the download, and fails at once with the same `NEEDS_REPAIR` text ("... ended the same way 5 hours ago ..."), so the server's explanation and the in-place repair install's cue (`repair_install::is_servicing_broken` looks for `NEEDS_REPAIR`) are unchanged. A different KB, a different code, or three days start it afresh; skipping never moves the clock forward; a stamp from a clock that was ahead counts as expired. Any install that goes through (the ladder's or `os_update::install`'s own) deletes the file.

**The two files go in checkpoint first, and "not applicable" is success.** The catalog returns a 24H2-and-later update's two files in no stable order, so `in_install_order` sorts them by the KB number in the file name (the checkpoint is the lower one, Microsoft's own order). `wusa` answers a checkpoint that the installed cumulative update has superseded with 0x80240017 ("not applicable", exit 2149842967), on almost every PC this ladder runs on; `msu_result` counts it as done for that file, like 2359302 ("already installed"), and the main package goes on. Only the first install after it, which runs the real check, can fail the step.

**A restart that wusa asked for is not lost with a later failure.** wusa's 3010 means installed, restart wanted. If the install after it then fails, the `NEEDS_REPAIR` text carries `os_update::REBOOT_REQUIRED_MARKER` (and so does a failure of the second `.msu` after the first one's 3010, through `install_all`), which `os_update::failure_needs_restart` reads, so a forced run still restarts the host; the registry's own pending-restart keys report it to the server either way.

**A second 0x80240034 for one update clears the download cache and tries again at once** (IP-1334,
`os_update::retry_after_repeated_download_failure`, `DownloadFailures`). `download-failures.json` keeps, per update id, the last download failure's code and time, read from the install script's own
`download failed <id> 0x<code>` line (beside the unchanged `download result code` one the server classifies). A 0x80240034 line whose previous failure, within three days, had the same code runs `run_clear_download_cache` and the install once more, for the
ordinary install (`install_and_repair`, after `repair_for` finds nothing) and for a feature upgrade (`install_feature_upgrade`, inside
its running mark). The first one is retried the ordinary way; once cleared, the same run of failures does not clear again, and a gap of
three days makes the next a first. 0x80240034 is not in `DOWNLOAD_CACHE_CODES` on purpose: only the repeat clears. Evidence: a feature
upgrade failed to download twice with it on a healthy PC and clearing `SoftwareDistribution\Download` fixed it (IP-1273 items 24, 11).

**An update that rolled back at restart says which step** (IP-1334, `os_update::settle_pending_after_restart`). When an install
says a restart is required, `run_install` saves `pending-after-restart.json` (`restarting_updates_in`: the ids and KBs of the updates that
restart, from `installed update <id> restart=<n> kb=<KBs>` lines the install script now prints; the build; the time; never a Defender
definitions update, which keeps its id and is offered every day). At the first check-in after a later boot, if the search (which now
prints `ID=` for every update it offers) lists any of those ids again and the build has not moved, it rolled back (a feature upgrade's id is left out: `feature_update` reports its own): the newest
`CbsPersist_*.log` and the last 4 MB of `CBS.log` are read as plain files (`cbs_failure_in`: the last `Failed execution of queue item
Installer: <name> (` and the first HRESULT in its line or the next) and "<KB> rolled back at restart: Windows' '<installer>' step failed
(<HRESULT>)." is filed under `OS_FAILURE_APPLICATION_NAME` (or "...; the CBS log names no failing step."). `rolled-back-updates.json`
counts rollbacks per KB, so the second ends "It has rolled back twice."; an install that took forgets the count. The file is deleted once read
and the next install retries as usual. Evidence: Kintsugi showed only "InProgress 0x80242014" while CBS named the failing advanced
installer and 0x800F0922 (IP-1273 T1). Not testable off Windows: the CBS files themselves (the parser has tests on synthetic excerpts).

**Hand-over to the in-place repair install (`repair_install.rs`, #176).** `NEEDS_REPAIR` is the cue, and nothing here starts the repair install: `repair_install::note_failure` is told every failed install's text and schedules one only after the same servicing breakage in two different boots, which this ladder's repeated `NEEDS_REPAIR` (also while backed off) satisfies. While setup runs or is staged `os_update::install` returns before the ladder starts. The other way round, `repair_install::tick` does not start a wanted repair install while `os_update::install_running()` is true (the ladder included, and also after a caller such as the tray has given up waiting); the stage stays Wanted and the next tick tries again. After a repair install the next install that works clears the give-up.

## Security agent health (CrowdStrike Falcon first)

`security_agents.rs` (the same file in all three agents) and `security_probe.rs` (what Windows adds). After each
hourly check-in the service looks for the security agents and reports them to `POST /api/security-agents`, at most
about once an hour (`CACHE_TTL`, 55 minutes), each provider on its own thread with a ten-second deadline, so one that hangs or
panics is `unknown` and the others and the check-in go on. Read-only throughout: `sc.exe query`, `tasklist`,
file and registry reads, one `Get-Item` for a version. **Access denied is `unknown`, never `missing`**; `missing`
needs the services, the folders and the registry key all to say no. Windows reports `cloud_connected` as null,
because it has no reliable local answer. The AID is read from the first answering `AG` registry value; **the
customer id is never read**, and `redact` drops anything shaped like one from the log, the diagnostic and the
payload.

The Falcon paths were read on a real Windows 11 PC with sensor 8.11.21510.0 (1 Dec 2026), with
`kintsugi-agent.exe --diagnose-security-agents`: it prints what each provider tried and found, writes no log file
and sends nothing. Run it on a PC with another sensor version, and add the candidate path that answers. The
fixtures in `tests/fixtures/security/` are that output (the device id replaced) and real `sc query` output. The
`Registry` reads in `security_probe.rs` are compile-checked under Wine only; the real run on that PC is what
exercised them. Providers defined on the server (`GET /api/security-agent-providers`) are fetched with each check
and may only be a service, registry key, path or process; see the README's "Adding a security agent provider".


## Installing a missing security agent (CrowdStrike Falcon, switched off by default)

`install_security_agent.rs` is the platform-neutral core (the same file in all three agents, check with `cmp`):
wire types, strict parsing, the pre-check rules, `Secret`, `scrub` and the step order. `security_install.rs` is
what Windows adds: facts, free disk, "in a call", the download folder and running the installer. After each
hourly report the service runs one pass (`Agent::install_missing_security_agent`):

- **Gate.** Only when this PC's own check says `crowdstrike_falcon` is `missing`, and **only when the file
  `security-agent-install-enabled` exists in the state directory** (an administrator creates it, per device; nothing
  installs without it). Stopped, degraded and unknown send no request at all: this never installs over an
  existing install, repairs or uninstalls.
- **Order.** `next` (job?) then pre-checks (Windows 10 build 14393 or later, 11, x64 only; free disk of the
  system drive at least 3 x installer size + 500 MB; no other security provider reporting `ok`, the Defender ids are
  ignored; nobody in a call or presenting, `restart_watch::user_is_busy`) then `claim` (`wait` means do nothing)
  then download into a new file in the state directory, SHA-256 checked by the agent against the job's hash, then
  `<file> /install /quiet /norestart CID=<id> [ProvToken=<token>]`, then `report`, then the hour cache of the
  security agent check is dropped and that report is sent again. The file is deleted after every run.
  Busy is not a failure: nothing is sent and it is tried next cycle. Any answer that is not exactly the documented
  one runs nothing. Limits: installer 600 MB, `error` 1000 characters, installer 30 minutes.
- **Secrets.** The customer id and token live in `Secret` (prints `[redacted]`, zeroed on drop). They reach the
  installer as process arguments, which an administrator can see while it runs; the installer's own log is out of
  our hands. Everything logged and the `error` sent go through `scrub`. The claim answer is not read with
  `post_with_retry`, which logs bodies.
- **Restart.** Exit 3010 reports `restart_required` and writes `restart-after-security-install`, which
  `os_update::reboot_pending` and `restart_state` count until the next boot, so the restart policy takes it from there.
- **Diagnose.** `kintsugi-agent.exe --diagnose-security-install` prints the facts, each pre-check and what it would
  do. Offline, read-only.

- **Signature.** After the SHA-256 and before anything runs, `check_installer_signature` asks `Get-AuthenticodeSignature`: status `Valid` and the certificate's common name exactly `CrowdStrike, Inc.`, else `failed` / `signature_invalid` and the file is deleted. The hash only says the file is the server's; this says CrowdStrike made it, so a server whose Falcon address was changed cannot make the fleet run its file. The server also accepts only `api.*.crowdstrike.com` / `.crowdstrike.mil` as the Falcon API address.

**Not verified:** a real sensor installer has never been run (the arguments and exit codes are the vendor's
documented ones); a real Falcon was not used; the unit tests use a fake platform and a fake network, and the Wine run
cannot start a Windows installer or read the real registry and session state. The macOS floor and the arm64 rows in
the shared support table are unchecked. The install runs on the service's loop, so a slow installer holds up the
queue for up to 30 minutes.

## Browser updates for known-exploited vulnerabilities (Chrome and Edge)

`browser_updates.rs` is the **platform-neutral core and is the same file in all three agents** (std, serde, serde_json and
anyhow only; the one allowed difference is its `log` line). It holds the server contract (`POST /api/browser-updates`,
`{"browsers":[{"app","fixed_version","cves"}]}`, written in its module doc), the numeric version compare, `decide`
(relaunch, run the updater, or nothing) and the relaunch schedule. `browser_probe.rs` is Windows's half (finding installs,
running versions, starting updaters, the hourly pass and the prompt answers) and `browser_prompt.rs` the tray's.
**The hourly pass does nothing on Windows Server** (`browser_probe::server_hold`, IP-1128): it starts an updater by
itself, and a server is patched only from the admin console; its own patch run (IP-1131) takes the browsers too.
After each hourly check-in the service fetches the plan (a failure or an empty plan does nothing, and is logged) and
looks at every install of a listed browser: per machine (`Program Files`, `Program Files (x86)`) and per user
(`C:\Users\<profile>\AppData\Local`, every real profile; the service is SYSTEM, so HKCU is not anybody's).

- **Fixed version not on disk:** the browser's own updater, `GoogleUpdate.exe` or `MicrosoftEdgeUpdate.exe`
  `/ua /installsource scheduler`. A machine updater is started by the service. A per-user one is started **as that
  person** (`browser_probe::start_as_user`: `WTSQueryUserToken` per signed-in session, matched to the install's profile
  with `GetUserProfileDirectoryW`, `CreateProcessAsUserW` with their own environment block), never as SYSTEM against
  SYSTEM's profile; a profile nobody is signed in to waits. Once per updater per 55 minutes (`browser-updates.json`).
  It does not depend on the switch below.
- **Fixed version on disk but an older process still running:** the running version is the folder of the loaded
  `chrome.dll`/`msedge.dll` (`EnumProcessModulesEx`). This starts a relaunch cycle, on `restart_prompt`'s pattern:
  the tray polls through `RequestKind::BrowserPrompt`, the service answers with a view (reminder, final warning in the
  last hour, five-minute countdown), the deadline is three days from when the relaunch **first** became pending (kept in
  `browser-updates.json`), a snooze never passes it, presenting defers it once. A choice is a request that names nothing
  and is honoured only while a cycle is open. **The tray does the relaunch, in the person's own session and only to their
  own processes**: `WM_CLOSE` on the main windows (the browser saves its session), wait 30 seconds, start it again with
  `--restore-last-session`; if it is still running (background mode), ask `chrome://restart` / `edge://restart`. Nothing is
  killed. The words say the browser closes and reopens and the tabs are restored.
- **Off unless `browser-relaunch-enabled` exists in the state directory** (same pattern as `restart-prompts-enabled`).
  Off means no cycle and no deadline; the updater trigger still runs.
- **Limits:** one deadline for all users of a PC; a tray drops a prompt for a browser it has none of running, and the
  reminder period is spent when any tray collects it. None of this has been run on a real Windows PC with a real
  browser: the pure parts are tested, the Win32 calls are compile-checked (Wine has no sessions or browsers).
- `kintsugi-agent.exe --diagnose-browsers [fixed-version]` (for example `999.0.0.0`) prints each install found (machine or
  per-user with the profile folder name), the on-disk and running versions, the updater path and the decision. Read-only:
  no log, nothing started or closed.

## Priority updates (known-exploited KBs)

**The server serves a list of KB numbers to patch first, and the agent only uses it to sort.**
`priority_updates.rs` fetches `GET /api/priority-updates` (`{"kbs":["KB5132061"]}`, at most 200) with
the mutual-TLS client, one attempt with a 10 s timeout, once per pass (`update_download::run` and the
prompted install). It **fails open**: any error or bad JSON is a warning and an empty list, so patching
and the check-in go on in the normal order. Every entry must match `^KB[0-9]{6,8}$` before it is quoted
into PowerShell as `$priorityKbs` (it is checked again in `powershell_list`). The scripts match
`"KB" + $update.KBArticleIDs[i]`. Order becomes priority, then the Security category, then the rest, in
both the download pass and `INSTALL_SCRIPT`. The list never adds an update: the existing filters
(feature upgrades, `$onlyIds`, approval rings and policy) still decide what is handled. Not checked on
real Windows Update: that the installer keeps the collection order (it may reorder for dependencies).

## Printers (`printers.rs`, `printers.ps1`, 0.82.0)

Office printers from the admin UI's Printers screen (IP-1089, this half IP-1091), replacing the NinjaOne printer script
and Printer Installer Client. The server's half is "Printers" in `src/CLAUDE.md`. The module docs say the rest; what
is easy to break:

- **On the timer check-in only, after the baselines and before the software-title pass**, so in one check-in a PC has
  its printers adopted before a Printer Installer Client removal row runs. Never on Windows Server, never without an
  identity. Reported every run (`POST /api/printer-results`), even with nothing served; a failed fetch reports nothing
  and removes nothing.
- **Every printer is checked before anything runs**: `canonical_text` against the pinned key (pinned by
  `the_signed_text_is_the_servers` against `PrinterTests.TheSignedTextIsFixed`), then `Printer.cs`'s name, address and
  driver-name patterns re-done by hand (`is_name`, `is_address`, `is_driver_name`; no regex crate), the duplex, paper
  and secure-print words against their closed lists, and at most 20 replaces. One that fails is reported `Failed` with
  the reason and not acted on. The words cross as strings, so a word a newer server adds refuses one printer instead of
  failing the list. At most 200 printers are acted on (the validator's limit), and details are cut to 2000 characters.
- **Values reach PowerShell only through `printers-input.json`**, written with a UTF-8 BOM; the script's own text gets
  nothing but that path. `printers.ps1` is written with a BOM, run with `-File`, killed after 15 minutes, and its whole
  output is kept in `printers.log`. Keep it ASCII (a test checks).
- **Driver packages are downloaded only for a driver the spooler does not already have** (one `Get-PrinterDriver`
  first), from `/api/agent-packages/printer-drivers/<sha256>` with the fleet certificate, checked against the signed
  size and SHA-256, and cached as `printer-drivers\<sha256>\driver.zip`. The download has a total deadline of 10 minutes
  (`DOWNLOAD_DEADLINE`, under the script's 15), checked after every chunk by `update_repair::copy_capped`, because
  reqwest's blocking timeout restarts on every read and a server trickling bytes would otherwise hold the service thread;
  the client's own timeout is a two-minute stall limit. That folder is re-locked to SYSTEM and
  Administrators (`identity::restrict_to_system_and_administrators`) whenever it is used. The script unpacks the zip
  beside itself once, refusing any entry that would land outside the folder.
- **What the script kept from NinjaOne's**: adoption by queue name, pnputil then `Add-PrinterDriver` by name then by the
  INF in the driver store that declares the model, the ARM64 fallback to `Microsoft PCL6 Class Driver`, the
  `IP_<address>` Standard TCP/IP port with WMI's `Win32_TCPIPPrinterPort` as the fallback, `Set-PrintConfiguration` only
  where a setting differs, Canon `SecurePrintEnable` (Fujifilm's `AccountMode` is no longer written: its drivers never
  read it), and verification (queue there, on that
  driver and that port) before `Installed`. **Added**: an adopted queue on another port is re-pointed to
  `IP_<address>`, and one on another driver is moved to the configured one, unless it is on the ARM64 fallback and the
  configured driver still cannot be had. **A port already named `IP_<address>` that points at another host fails that
  printer before anything changes** (`Assert-PortAddress`, on the create and the adopt path alike): the queue would
  otherwise verify on the right port name while printing to another device. Kintsugi never edits a port it did not make,
  and PrintManagement has no cmdlet to (there is no `Set-PrinterPort`). A colour, duplex, paper or secure-print setting the driver refuses is a note in
  the detail, not a failure, as it was a warning in NinjaOne's.
- **It removes only queues, and only two kinds**: one on its own list (`printers.json`, every queue it reported
  installed) that is no longer served, and one a served, verified printer's signed `replaces` names, once that printer
  is verified. A name still served in any form, a refused one included, is never removed, so a tampered entry cannot
  cost a PC its queue. Ports and drivers are never removed. A queue whose removal failed stays on the list and is tried
  next hour.
- **The default printer is the tray's**: the service writes the server's `defaultPrinter` (only a verified printer's
  name, or null) to `default-printer.json` in the state directory; the tray (`set_default_for_this_sign_in`, a thread
  of its own) checks it once a minute until it names an installed queue, then calls `SetDefaultPrinterW` once and
  records the sign-in (the token's logon id plus the boot) in its own `default-printer-set.json`, so a tray restarted
  by a self-update does not set it again. A file naming none does nothing. The script unregisters NinjaOne's
  `HTW-SetDefaultPrinter` logon task whenever it is served at least one printer.
- **Print defaults and the Fujifilm Secure Print User ID (9 Dec 2026).** A printer's captured print ticket
  (`printDefaults`, signed apart over `defaults_canonical_text`; one that fails its check refuses the whole printer) is
  applied with `Set-PrintConfiguration -PrintTicketXml` in place of colour, duplex and paper, and only while the queue
  is on the configured driver: on the ARM64 fallback it would be another driver's DEVMODE. A Fujifilm driver rewrites
  part of its private DEVMODE on every apply, so what reads back never equals the ticket. The script therefore keeps
  `KintsugiPrintDefaults` (`<ticket SHA-256> <read-back SHA-256>`) in the queue's `PrinterDriverData`, gone with the
  queue, and applies again only when either changes. The User ID is per person, in HKCU under the key the queue's
  `PrinterDriverData\UserEntrySubPath` names (`Software\FUJIFILM\Print Driver Data\<driver>:<GUID>`, different for every
  install), so it is the tray's: the service lists the Fujifilm secure print queues in `default-printer.json`
  (`fujifilmSecurePrint`), and `fill_fujifilm_user_ids`, a thread of its own, fills an empty `UserInfo\SecurePrintUserID`
  once a minute with the person's Google email before the `@`. The email is GCPW's (`outlook_signature::own_gcpw_email`;
  `HKLM\SOFTWARE\Google\GCPW\Users` is readable by Users), because HTW's accounts are GCPW local accounts, for which
  `GetUserNameExW(NameUserPrincipal)` has nothing. The driver ignores a value in a key it did not set up itself unless the
  key's (default) value is its marker, REG_BINARY `40 00 00 00`, which the tray writes when it is absent. A User ID the
  person set is never changed, and nobody's saved preferences (`HKCU\Printers\DevModePerUser`) are touched, so a person
  who saved colour keeps it. Tested on the HP: the script as SYSTEM twice (applied, then left alone) and
  `live_fujifilm_user_id_is_filled_once_and_marked` on a fresh key. Not tested here: a job released at a Fujifilm device
  under a User ID with a dot in it.
- **Tested on the HP test laptop as SYSTEM (8 Dec 2026)**, with `printers.ps1` byte for byte as `script_text` builds
  it, made-up queues on 192.0.2.x, and a package zipped from the laptop's own driver store (Canon Generic Plus PCL6,
  taken out of the spooler first): a fresh install from the package (pnputil, then `Add-PrinterDriver`), adoption,
  a re-point (`IP_192.0.2.30` to `.31`), a driver switch, a driver name the package does not declare (`Failed`), a
  replaced queue removed after the new one verified, two managed queues removed when no longer served, the NinjaOne task
  unregistered, and a third run that changed nothing. The laptop's real queues were the same before and after. That
  run found the one bug a unit test could not: Windows PowerShell 5.1's `ConvertTo-Json` throws on a generic `List`
  wrapped in `@()`, so the script printed no result; it uses `.ToArray()`. The tray's half was run there too
  (`live_default_printer_is_set_once_per_sign_in`, ignored by default because it changes the default). Run again after
  review the same day with a port `IP_192.0.2.60` pointing at `.61`: a new queue for `.60` and an existing queue on that
  port both reported `Failed` with the port's message, the first not created and the second left exactly as it was. Not
  tested:
  the download from a real server (no server serves printers yet), the 15-minute kill, and ARM64 (no ARM PC).

## Wi-Fi (`wifi.rs`, 0.86)

Wi-Fi networks from the admin UI's Wi-Fi screen (IP-1266, this half IP-1268), replacing the NinjaOne "Deploy Wi-Fi
Profile" script. What all three agents share, and the server's half, is in `clients/CLAUDE.md` ("Wi-Fi networks: what the
three agents share") and "Wi-Fi networks" in `src/CLAUDE.md`. What is specific here:

- **The WLAN API, not `netsh` and not PowerShell**, so the passphrase is never in a file or on a command line. `netsh wlan
  add profile` reads an XML file, and that file holds the key in clear (`protected` false); `WlanSetProfile` takes the
  same XML from memory. The XML is built in `profile_xml`, converted to UTF-16, handed to the API on every adapter, and the
  UTF-16 copy is zeroed after. It is never logged: every detail and log line passes through `redact`, and a fetch that
  will not parse reports a fixed message (serde's own message for a wrong type quotes the value).
- **Adoption is by name.** `WlanSetProfile(..., all users, overwrite = TRUE)` replaces a profile with the same name, so the
  profile the NinjaOne script made is taken over the first time (a write where `wifi.json` has no entry but the profile is
  present: "adopted the existing profile"). A per-user profile is never listed as present, overwritten or removed
  (`dwFlags & WLAN_PROFILE_USER`). "Present" means present on every adapter.
- **Joined** is read once per run, before anything is written, from `wlan_intf_opcode_current_connection` on each adapter:
  connected and the profile name equals the SSID. `ERROR_INVALID_STATE` is "not connected", an answer; only every query
  failing with something else makes it unknown (null).
- **WPA2/WPA3 transition mode** is `WPA3SAE` plus a v4 `transitionMode` element. A Windows that refuses it with
  `ERROR_BAD_PROFILE` (1206) gets the profile again as `WPA2PSK`, and the detail says so. The HP laptop (Windows 11, build
  26300) accepted it, and `netsh` then showed WPA3 and WPA2 both under Security settings.
- **MAC randomisation is off** in every profile (`enableRandomization` false, with a seed taken from the network id so a
  rewrite produces the same XML), because the office usage tracker (IP-1236) matches laptops by MAC address.
- **No adapter, or `wlansvc` not running** (`ERROR_SERVICE_NOT_ACTIVE`): each verified network is reported
  `NotApplicable` and nothing is written, removed or saved. The report's `204` answer carries no body, which
  `post_with_retry` reports as a parse error after a successful POST; `report` treats that one error as accepted.
- **Tested on the HP test laptop as an administrator** with `live_wifi_profile_round_trip` (`#[ignore]`): a made-up hidden
  WPA2 network written through the real functions, present, kept when current, rewritten at revision 2 and then kept,
  rewritten as `Wpa2Wpa3Personal` (accepted), removed, gone, and removed again without error. `netsh wlan show profile`
  (no `key=clear`) showed an all-user profile, "Connect automatically", "Connect even if this network is not
  broadcasting" and "MAC Randomization: Disabled". The laptop's other profiles were identical before and after, and the
  test read the laptop's own connection as joined. Not tested: against a server (IP-1267), the NinjaOne-made profile
  adopted for real, ARM64, and a Windows without WPA3 (the 1206 fallback is not exercised).
