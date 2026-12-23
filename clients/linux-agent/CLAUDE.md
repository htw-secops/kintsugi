# The Linux agent

Loaded when Claude reads files under `clients/linux-agent/`. What the three agents share is in
`clients/CLAUDE.md`; this is what Linux forced to differ. The Wayland capture backend is its own
crate — see `clients/linux-agent-wayland/CLAUDE.md`.

## Building and testing from a non-Linux machine

**Working on the Linux agent from a non-Linux machine.** Far easier, because there is no
cross-compilation involved at all — a Linux container *is* the target:

```bash
docker run --rm -v "$PWD/clients/linux-agent":/w -w /w rust:1-slim cargo test
```

One thing that container will *not* do on an Apple Silicon Mac: build the
`x86_64-unknown-linux-musl` release CI ships. `rust:1-slim` is arm64 there, so its `musl-gcc` cannot
cross-compile `ring`'s C, and the failure looks alarming — a `cc-rs` error deep in a dependency
rather than anything about the target. Use `aarch64-unknown-linux-musl` to check the static-linking
property (it holds or fails for the same reasons), or `--platform linux/amd64` if the exact artifact
matters. And note `cargo build` for the *host* works on macOS too, which is the quickest syntax check
of all — see the coupling note on keeping it that way.

It links no C library and no GUI toolkit (see the `ksni` note in its `Cargo.toml`), so the stock
image needs nothing added. Every output-parsing function — `flatpak list`, `snap list`, the DMI
serial screening, `apt-get --just-print upgrade` and the four other package managers' listings —
takes a `&str` and has tests against captured real output, for exactly the reason the Windows
`winget list` parser does.


## The state directory, and two root entry points

**The state directory is `0711`, and `0700` silently kills the drop-box.** A queue at `1733` is
unreachable if nothing outside root can *traverse* its parent, so no user can write a request or a
heartbeat — and because the per-user process cannot list the directory either, `is_dir` on the
queue fails exactly as it would if the agent were not installed, which is what 0.5.0's warning
wrongly claimed. `0711` is traverse-only: root is still the only one who can list the directory or
read `identity/` (still `0700`, and deliberately). `install.sh` sets it, and
`config::repair_directory_modes` re-asserts both modes on every root check-in — required, not
belt-and-braces, because `self_update` replaces the binary and never re-runs the installer, so
hosts already in the field have no other repair path.

**`/etc/kintsugi-agent/config.toml` is `0600`** (`config::CONFIG_FILE_MODE`), re-asserted by the
same function and for the same reason. It carries the enrollment token until the host enrolls, and
the per-user process has no use for it: it makes no network call, `Config::load` treats an
unreadable file as absent, and the only thing it would have shown is `api_base_url` in its own log
line. It shipped `0644`, which handed the token to every local account.


**Two root entry points mean an explicit lock.** launchd and the Windows SCM both give mutual
exclusion for free (one instance per job; one resident service). systemd guarantees that per *unit*,
and the Linux agent has two — `kintsugi-agent.service` on the timer and `kintsugi-agent-queue.service`
on a `.path` watch — so `lock.rs` takes an advisory `flock` both of them hold. Without it a
queue-triggered patch can land inside an unattended cycle and two `apt-get` runs deadlock on the
dpkg lock with no useful error.


## A server patches nothing by itself (IP-1128)

**A Linux host is a desktop only when its default target is `graphical.target` *and* `display-manager.service`
exists; everything else is a server** (`system_info::is_server`). The target alone is not enough: `graphical.target`
is systemd's default and Ubuntu Server's too, so a headless Ubuntu 24.04 VM reports it with no display manager and no X
or Wayland sessions at all. The first rule (target only) called the real Linux server a PC, which would have run the
unattended `apt` cycle on it at any hour; it was caught while enrolling it (IP-1132), before the agent went on. Every
display manager (gdm, sddm, lightdm) installs the `display-manager.service` alias when it is enabled, so "graphical and
a display manager" is a machine that boots to a login screen. It is read with `systemctl show -p LoadState
display-manager.service`, only when the target is graphical: `loaded` is a desktop, `not-found` a server, and any other
state (`masked`, a failed call) unknown. Both are the machine's own answers, so an SSH login does not change them, and
they are read once per check-in (`check_in`) and again by the silent pass, never cached: the root service is a new
process each hour. The rule (`server_from`) is pure and tested. A `systemctl` that cannot answer is **not** a server, so a desktop
is never stood down by a failed read, and its answer is **not reported**: `server_answer` is `None` and
`RegisterHostRequest.isServer` is omitted, so the server keeps the role it has. **Only the root service asks it.** The per-user process does not: on a
`multi-user.target` box where somebody starts a desktop session by hand, that session's per-user process could still
run its prompted cycle. Rare, and that person is at the keyboard to answer the prompt; gate the per-user scheduler on
`is_server` too if a real server ever runs a desktop.

**Before, a headless server was simply "nobody logged in".** `patch_unattended_if_nobody_is_logged_in` ran the whole
scheduled cycle (`apt`/`dnf` upgrade plus applications) whenever it fell due, at any hour, retried what failed, and
the silent pass patched every closed application each hour. On a server it now collects an administrator's forced
runs exactly as before and then stops (`UnattendedPlan`), logging one line saying why; the silent pass logs the same
reason and returns, and so does the browser update pass (`browser_probe::server_hold`, which a server's own patch run
replaces: IP-1131 installs every pending application, browsers included). A desktop nobody is logged in to is
unchanged. Software titles, inventory, the OS update search, restart-needed reporting and the remote shell are
untouched. The answer travels as
`RegisterHostRequest.isServer` and is kept by the server as `Host.Role`; how a server is patched is the server's
decision: see the next section.

## The server patch run (IP-1131)

**The root service patches a server only when the check-in answer says `serverPatching.patchNow`**, which the Kintsugi
server decides from the server's mode, window, a waiting Do now and maintenance, and sends only to a server. Absent or
false is no run; a desktop ignores the field (`server_patch::should_run`). `run_server_patch` is the last step of the
timer's check-in (after `self_update`, because it may end in a reboot that stops the unit), never of "Check In Now",
and only with an identity and a policy, so `run_daemon`'s retry, which repeats a check-in only while no policy exists,
can never repeat one. It is `server_patch::run`, the file shared byte for byte with the Windows agent:

1. the OS upgrade, then every pending application: the plan `run_unattended` would act on (`ServiceHandler::plan`,
   titles dropped), with no `is_due` gate, no per-user heartbeat check and no schedule change, the OS first as on
   Windows. Each step reports its own outcome;
2. the finish time written to `/var/lib/kintsugi-agent/server-run-finished`, before any reboot, and sent as
   `serverRunFinishedUtc` in every later registration, which clears Do now and is Last patched;
3. `systemctl reboot`, **only if `os_update::restart_state()` says a restart is required**: `/var/run/reboot-required`
   (or a newer kernel where nothing writes that flag) on Debian and Ubuntu, `needs-restarting -r` on the RHEL family.
   A host that cannot say is not restarted. Running at every check-in is harmless for the same reason.

**One restart per need, never one per run** (review finding 1): a run that orders a restart keeps the time it did in
`server-run-restart-ordered` beside the finish time, and `server_patch::restart_decision` orders no second restart while
the OS still asks for one, whether the host has booted since (the flag outlived the reboot: logged, and left to an
administrator, who sees Restart Needed) or not (one is already under way). The guard is saved before the order (a `systemctl reboot` can stop the agent before a
later write) and removed if the order is refused, and it clears as soon as a run finds no restart needed, checked
**before** the installs: in Manual or Window mode no run may come between the reboot that met the need and the next Do
now, and a guard left over would skip the restart that run's updates really need. Without it a
server in Anytime mode, or inside its window, would restart every hour on a flag a restart cannot clear: on plain Debian, a newer kernel in `/boot` that GRUB does not boot, which `restart_state_from` reports as required forever.

**The root service also sends `lastBootUtc`** (`system_info::last_boot_utc`: `btime` in `/proc/stat`) on every
registration, which the Servers view shows as uptime.


## Remote control: a fourth root unit, and two backends

**Linux takes the same split, and two things about it are specific to the platform.**

The first is that it needed **a fourth root unit**. The other three cannot hold a standing
connection — `kintsugi-agent.service` is a oneshot on a timer, `kintsugi-agent-queue.service` is a
oneshot on a path watch, and the per-user unit holds no identity — so remote control runs as
`kintsugi-agent --remote-control` under `kintsugi-agent-remote.service`, resident and
`Restart=always`. It deliberately does **not** take `lock.rs`'s advisory flock: that lock stops two
`apt-get` runs deadlocking on the dpkg lock, this unit installs nothing, and holding it would mean a
remote session blocked patching for as long as somebody was watching.

The second is **two capture and input backends, chosen at session start**, because X11 and Wayland
share nothing here. `backend.rs` picks one; everything downstream — `FrameEncoder`, the tiles,
`remote_ipc`, the server, the viewer — is identical either way.


**A Wayland host may be watchable and not drivable, and the viewer has to say so.** Capture and input
are one portal session — `NotifyPointerMotionAbsolute` names the stream it is positioning within, and
the portal only accepts a stream from the same session — but `RemoteDesktop` is optional and
**wlroots does not implement it**, so Sway, Hyprland and river hosts get ScreenCast alone. The
negotiation falls back to capture-only and reports `canControlInput: false`, which is what that flag
on the wire exists for. Without it an operator sees a live picture that ignores the mouse and
concludes the session is broken. Do not "fix" this by writing to `/dev/uinput` as root: that bypasses
the portal's consent entirely, which is the thing the portal exists to enforce.

**The Wayland check runs before the X11 one, and that ordering is the whole point.** Most Wayland
sessions also run XWayland and *do* set `DISPLAY`, so an X11 connection succeeds — and then the root
window is not the compositor's output, so `GetImage` returns black or a desktop containing only X11
clients. A plausible-looking wrong picture is far worse than an error, so `backend::is_wayland_session`
is asked first and `screen_capture::unavailable_reason` is now X11's alone.


**The host user is asked twice, deliberately.** Once by the agent (`dialogs::confirm_remote_control`,
which names the administrator) and once by the portal (which names only the application). Neither can
go: the agent's is the only one that can say *who* is asking, and the portal's is the compositor's own
security boundary. The portal's uses `PersistMode::ExplicitlyRevoked` with a stored restore token so
it is asked once per host rather than once per session; the agent's is asked every time and must
never be persisted.


**On Linux a host that cannot be controlled never connects at all.** The per-user process checks
`unavailable_reason` once and, if there is one, never opens the local socket — so the root unit never
opens its control socket and the server reports the host unreachable. That is the same mechanism as
"nobody is logged in", which means there is exactly one way for a host to be unavailable rather than
a session that starts and shows nothing.


**Three Linux-only costs, all named where they are paid.** `GetImage` transfers the whole root window
every frame (~8 MB at 1920x1080) and it is downscaled in software, which is why the frame rate is 8
rather than macOS's 15 — MIT-SHM would avoid the transfer and is deliberately not used, for one code
path rather than two. The consent dialog is zenity or kdialog, and **a host with neither cannot be
remote controlled at all**: no dialog program means consent cannot be asked for, which is the
opposite of what `confirm_patch` does with the same situation, where it proceeds rather than nags.
And kdialog has no way to make No the default button, so its labels are *reversed* — Deny is the Yes
button — which keeps Return and every unexpected exit status on the refusing side.


**A self-update had to learn about the new unit, and the gap it closes would have been invisible.**
`install_binary` replaces only the binary, so a host self-updating from a release that predates
remote control would get the new agent and no unit file to run it under — reporting as unreachable
forever with nothing to explain why, until somebody re-ran `install.sh` on every host.
`self_update::restart_remote_control_unit` therefore installs the unit **if and only if** the path
does not exist, and restarts it otherwise: it is also the one root unit a self-update must restart,
being the only long-running one, or it would go on executing the previous binary until reboot.
Writing units only when absent is what keeps it from ever clobbering a file an administrator edited.


## The notification-area menu stays a menu

The Windows and macOS trays open a drawn popup on a click (`tray_popup.rs`, IP-974 and IP-976);
this one keeps its ksni menu and carries the same content in it, deliberately (0.20.0, IP-976). Two
facts rule a panel out. This binary links no GUI toolkit, because the same static executable is the
headless root service (see the `ksni` note in `Cargo.toml`), and an X11-only panel would need a font
rasteriser and a font in every copy, servers included. And on Wayland only the panel that owns the
tray may place a window beside its icon — an ordinary client cannot position a window at all — so a
popup "above the icon" is not something this program can draw there. What it does instead:
`MENU_ON_ACTIVATE` makes a left click open the menu too, as either click opens the popup elsewhere;
the actions read "Check in now" and "Install updates now", as the popups do; and the offered titles
sit in the menu itself under a greyed "Install software" heading, each label following the install
(`offer_item`: "— Installing…" and "— Installed" greyed, "— Try again" clickable). A click marks its
row Installing in `INSTALL_STATES` and nothing more, because ksni redraws after a menu callback
returns and calling `Handle::update` from inside one would wait on itself; `report_install`, from
`main::install_self_service`'s thread, is the path that may call it.

## Installing OS updates on apt hosts, and the restart state

`os_update::install` is fixed Rust, not a signed script: it takes no input and runs only the package
manager's own upgrade verb, so there is nothing to sign and nothing an AI could change. On apt it does
six things beyond the upgrade itself, all in `os_update.rs`:

- **The upgrade is `upgrade --with-new-pkgs`, phased updates included** (IP-1339, `apt_upgrade_args`). A plain
  `upgrade` never installs a package that is new, so a new kernel (`linux-image-<abi>`) never installed. Still
  never `dist-upgrade` or `full-upgrade`, which can remove packages. The dry run that counts pending updates
  uses the same two options. A desktop gone more than a week catches up at its next check-in (`os_catch_up.rs`,
  see "Linux operating-system packages" in `clients/CLAUDE.md`).
- **Repairs a broken package state** (`apt-get -y -f install --no-remove`, `fix_broken_packages`) after the dpkg repair and
  before the index refresh. **`--no-remove` is required**: with `-y`, `-f install` removes whatever the resolver proposes
  (a vendor `.deb` with an unmet dependency, a security sensor, this agent), and with it apt aborts instead. It also
  carries the two `--force-conf*` options. Best-effort: a failure is logged and the upgrade reports the real one. A test
  requires every apt argument list in the module to say `--no-remove` or use a verb that cannot remove.
- **Waits for the dpkg lock** (`-o DPkg::Lock::Timeout=900` on `update`, `-f install` and `upgrade`). Without it a host
  busy with `unattended-upgrades` failed at once with "Could not get lock" and filed a failed update
  for something that cleared itself in a minute. It is a `-o` option, so an `apt` older than 1.9.11
  ignores it and behaves as before.
- **Repairs an interrupted install** (`dpkg --configure -a`, with the same `--force-conf*` options)
  before anything else, **waiting for the dpkg lock first**. dpkg has no `Lock::Timeout` of its own, so
  `run_waiting_for_dpkg_lock` retries it every 5 s for the same 900 s while — and only while — dpkg says
  the lock is held; it never removes a lock file or signals the holder. It used to run once, before
  anything waited, so a busy host skipped the repair. Best-effort; a failure is logged and the install
  then fails with dpkg's own message, which the server turns into "dpkg was interrupted".
- **Clears the download cache** (`apt-get clean`) after a successful install. Best-effort, but a
  non-zero exit is logged.
- **Never runs `autoremove`.** That is the one apt command that uninstalls software, and an unattended
  agent does not do that unasked. The cost is that old kernels can slowly fill `/boot`; a full disk is a
  failure Patch Health already explains.

**The restart state** (`restart_state`) is `None` on anything but apt, dnf and yum, and the server reads "not
reported" as "leave what you have", never as "no restart needed". On dnf and yum it is the exit code of
`needs-restarting -r` (1 with its "Reboot is required" sentence = needed, 0 = not, anything else or a
missing tool = not reported; dnf and yum exit 1 for their own errors too, hence the sentence). The confirm dialog
reads it too, and says a restart is already pending only when it is. On apt it is the flag file
`/var/run/reboot-required` (named packages from `.pkgs`, cut to 400 bytes as whole names plus "and N
more" — joined whole, a host months from a reboot went past the server's 500, which used to refuse the
check-in). Where `update-notifier-common` is not installed
(plain Debian), a missing flag proves nothing, so it compares the newest `/boot/vmlinuz-*` with the
running kernel instead. That comparison is used **only when the notify hook script is absent**: on
Ubuntu a person may have booted an older kernel on purpose, and "a newer one exists" would nag forever.
Kernel versions compare as numbers (`6.1.0-9` is older than `6.1.0-10`), and **only against kernels of the
running one's flavour** (`split_kernel_release`): Raspberry Pi OS installs `rpi-v8` and `rpi-2712` side by
side, and reading "2712" as a version told every Pi 4 it needed a restart that never cleared. It is sent on every check-in
(`restartRequired`, `restartBecause` on `RegisterHostRequest`, so the server learns when the host has
restarted) and straight after an install (`ReportOsPatchResultRequest`, so a new kernel shows at once).
The agent only reports it; it does not restart the host.

## Known-bad apt sources and vendor keys (`apt_repair.rs`, IP-1340)

A source pointing at `https://google.com` made `apt-get update` fail (rc 100) and so patched nothing on that device, and
Docker, Google and HashiCorp keys were missing or expired on two others. Google's cloud-sdk and endpoint-verification share
one key in **two keyring files**; writing only the first left the second source failing. Shane's answer (22 Dec) was that the
agent repairs these itself, from a signed list.

- **The list** is `src/Kintsugi.WebApi/AptRepair/apt-repair-list.json` on the server, a file in the repository (a change is a
  pull request; there is no screen). `GET /api/apt-repair-list` signs it per request with the artifact-signing key and
  returns `{content, signature}`. The text carries `"kind": "apt-repair-list"` and a `version` that every change to the file raises: the agent refuses a text of another kind (the artifact key signs other documents too) and, at fetch, a version lower than the one it holds (a replay). Raise `version` in the same pull request as any change. The root service caches it at each check-in on an apt host (`apt_repair::fetch`) and
  **re-verifies the signature at every use** (`load_verified`), so a file edited on disk is ignored.
- **When**: only when `os_update::refresh_package_lists`'s `apt-get update` failed or printed `W:`/`E:` lines, and the list
  and an identity are present. After a repair that changed something, `apt-get update` runs once more.
- **The agent bounds what the text can say**: a `sources` rule needs a non-empty `match` and `inFilesMatching`, and a `replaceWith` that is `https://` and then no whitespace, control or bracket (it cannot add a line or `[trusted=yes]`); a key rule needs 40-hex fingerprints. A rule that fails is dropped and logged.
- **A source** matching a `sources` entry, in a file whose path contains `inFilesMatching`, is rewritten (whole addresses only:
  `https://google.com` does not touch `https://google.com.au`) after the file is copied to `<file>.kintsugi-<yyyymmdd>` (inert
  to apt, which reads only `.list` and `.sources`).
- **A key** for `NO_PUBKEY`, `EXPKEYSIG`, `EXPIRED` or `is not signed` naming a host in `keys` is downloaded over https
  (that host only, 1 MiB at most), and **accepted only if every primary key in the download has a pinned fingerprint and every packet is a public-keyring packet** (tags 6, 14, 13, 17, 2, 12 and 10; a secret key, tag 5 or 7, beside the pinned one would be trusted by a verifier that reads it, so any other tag is refused, as is a key body over 0xFFFF bytes). The
  fingerprint is computed from the OpenPGP packets (`primary_fingerprints`, version 4 keys, SHA-1 written in the file), so it
  needs no `gpg`; anything it cannot read is refused. It is written to **every** `signed-by` keyring that a source for that
  host names, **except a keyring a source for another host also names, or that `dpkg -S` says a package owns** (reported, left alone), dearmored unless the name ends `.asc`, `0644`, and **only inside `/usr/share/keyrings`, `/etc/apt/keyrings` or
  `/etc/apt/trusted.gpg.d`** (`keyring_path_is_allowed`). Nothing else under `/etc/apt` is touched.
- **Not on the list**: reported as "apt source X fails: <first error line>" and left alone, once per distinct message.
- **Events**: each fix and each report is an `AptRepair` host event (`HostEventKind.AptRepair`, through the health-events
  route, health group, never counted by the assessment), queued in `apt-repair-events.json` and sent at the next check-in, so a
  repair made while the server was unreachable is not lost.
- **Pinning**: a vendor that rotates its key makes the download fail the check, which is reported, until a pull request
  updates the pinned fingerprint. That is the intent. HashiCorp's current key was created in Sep 2026.

## Old kernels (`kernel_cleanup.rs`, IP-1340)

Six devices booting a fixed kernel still showed three kernel KEVs each, from older kernels left installed. Two halves, both on
Shane's "both" (22 Dec):

- **The server counts only the running kernel.** The check-in sends `runningKernel` (`system_info::running_kernel`, the text of
  `/proc/sys/kernel/osrelease`, which is `uname -r`; omitted when unreadable, which keeps the stored one). The server stores it on
  `Host.RunningKernel` and `KernelPackages.IsInstalledNotRunning` drops a kernel package (source `linux`, `linux-hwe-*`,
  `linux-oem-*`, `linux-signed*`, `linux-meta*`; binary `linux-image-*`, `linux-modules-*`, `linux-headers-*`) from the KEV
  inventory when its version's ABI (`6.8.0-138` from `6.8.0-138.150~22.04.1`, or `6.8.0.138.150` for a meta package) differs from
  the running ABI **only on a host where some installed kernel package's version carries the running ABI** (`IsHidden`): Debian's source `linux` is "6.1.119-1" against a running 6.1.0-28, so there nothing is hidden. An unknown running kernel, or a version it cannot read, counts as before.
- **The device removes the rest.** After a successful `os_update::install` on an apt host, **only with no restart pending and only when
  `server_answer()` is `Some(false)`** (a failed systemctl read is no purge), `kernel_cleanup::after_install` keeps three ABIs, whatever the flavour: the running one, the newest installed, and
  the newest below the running one (the fallback); every other `linux-*` package whose name carries a different ABI is a candidate, so a dependant such as
  `linux-modules-iwlwifi-<abi>` or `linux-objects-nvidia-*-<abi>` goes with its kernel. **Simulate first**: `apt-get -s purge <candidates>`, and only if
  its `Remv`/`Purg` lines name nothing outside the candidates does `apt-get -y purge` run. A running kernel whose ABI cannot be
  read keeps everything. A package with no `N.N.N-N` ABI in its name (`linux-image-generic`, a Raspberry Pi kernel) is never a
  candidate. This is the one place the agent removes packages: `autoremove` is still never run.

## Desktop restarts: two schedules (`restart_schedule.rs`, IP-1340)

A Linux desktop restarts itself into a new kernel on the same split as Windows (IP-1331 part G). Fixed in code: no server setting,
no server change, no DTO. Servers never restart this way; they keep `server_patch`. The push session chose "Linux follows Windows"
on 23 Dec under the owner's delegation and told him; he can overrule it.

- **Urgent** (the restart has been needed for 7 days or more): `restart_at` = now + 1 h. Notices at T-60 ("Updates are installed...
  at HH:MM"), T-30 and T-5; the root orders `shutdown -r +5 "..."` at T-5; restart at T.
- **Regular** (less): `restart_at` = now + 8 h. Each whole hour from the schedule's start, while more than an hour remains
  (T-8h to T-2h), the session asks "Restart now?" (`dialogs::ask_titled`, ten minutes). "Later", a closed window and the timeout do
  nothing, and `restart_at` never moves. Then the same T-60 / T-30 / T-5 tail; the T-60 one is the plain notice, not another question.
- **The anchor** is `Schedule.needed_since`: the first time the root tick saw `restart_state()` need a restart for this pending
  kernel (else this `because` text, `pending_kernel`). Kept across rewrites, agent restarts and power-off; reset when the need clears
  (the file is deleted) or the pending kernel changes. Never file times: dpkg keeps a package's build mtime on `/boot` files, so they
  would make a fresh kernel look weeks old. A device that was already waiting when this agent arrived therefore starts regular.
- **A missed schedule** (`restart_at` passed by more than 5 minutes: the device was off or asleep) is replaced by `restart_at` =
  now + 1 h, urgent, anchor kept: no restart without the hour's notice. A regular schedule that turns urgent while open is left alone.
- **Nobody signed in** (no live per-user heartbeat, and no live x11 or wayland session in `/run/systemd/sessions`): the schedule is
  due at once and the next tick orders `shutdown -r now`, in both. **Every order**, this one included, first waits for the package
  manager (dpkg/apt, dnf, yum, rpm or PackageKit running or locked: put back 10 minutes) and for the 30-minute spacing (kept in
  `restart-history.json`, so a restart that did not boot the new kernel is not repeated every few minutes).
- **The hour's notice counts from when the person arrived, not from when the schedule was written.** `Schedule.watched_since` is the
  first tick of the current unbroken stretch in which somebody was signed in (a fresh heartbeat, or a logind graphical session of
  `CLASS` starting `user`: `user`, `user-early`, `user-incomplete`, `user-light` and later ones count; a greeter, `manager` and a session with
  no class are not a person); a tick that sees nobody clears it. `shutdown -r +5` is ordered only when
  `watched_since <= restart_at - 60 min`; if somebody is signed in but arrived later (signed in after the schedule was written,
  booted with nobody at the first tick, signed out and back in), `restart_at` = now + 1 h, urgent, `watched_since` = now, anchor
  kept, with the notices from the start. Nobody signed in is unchanged: `shutdown -r now`, after the spacing and the installer hold,
  so a desktop left at the login screen restarts at once. "Restart now" also obeys the 30-minute spacing (refused and logged).
- **Logind decides when a person arrived.** When at least one live graphical user session exists and every one's `REALTIME=` (microseconds)
  is readable, `watched_since` is the **newest** session start, in seconds: a new session is always a new sign-in, however quickly it
  followed the last, and on a shared desktop the latest arrival decides. The heartbeat still counts as somebody signed in (never
  `shutdown -r now`) but never carries a stretch on; with no logind session, or an unreadable start, the tick-based stretch above applies.
- **A package manager starting during the five minutes cancels the order.** While a `shutdown -r +5` is well before the countdown fires (the history's
  last order under 270 seconds old, so the cancel cannot race the shutdown it recalls; the schedule still there) and the installer check turns busy, the root runs `shutdown -c`, removes
  that order from the history (it never happened, so neither the 30-minute spacing nor the loop guard counts it) and puts `restart_at` back
  as waiting. **Only a countdown of ours that is still pending in this boot is cancelled**: the history records each order's kind
  (`Countdown` for `+5`, `Immediate` for `now` and "Restart now"; an entry with no kind reads as `Immediate`), and the cancel needs the last
  order to be a `Countdown` given under 270 s ago and after `btime` in `/proc/stat`, `/run/systemd/shutdown/scheduled` to exist, and an installer busy. Otherwise
  no `shutdown -c` is run and the order stays on record, so the 30-minute spacing and the loop guard still count a restart that happened.
  If `shutdown -c` fails the order stays on record too.
- **The 30-minute spacing survives a change of running kernel.** `History.last_order_at` is what the spacing (and "Restart now") reads; a
  new running kernel empties `orders`, which is all the loop guard counts, and never `last_order_at`, so a computer restarted a moment ago
  is not restarted again whatever kernel it boots. A history file from before this field falls back to the newest of `orders`.
- **Waking or booting inside the last hour**: the root remembers its last tick. A gap of more than 5 minutes (or a fresh start) with
  `now >= restart_at - 1 h` and somebody signed in counts as missed: `restart_at` = now + 1 h, urgent, anchor kept.
- **The anchor is also in `restart-history.json`** (`needed_key`, `needed_since`), so the loop guard, which deletes the schedule file,
  does not lose it. It is cleared only when the need clears, and replaced when the key changes.
- **A panic in a tick** is caught and logged each minute; the loop goes on. Only one "Restart now?" question is open at a time.
- **Who runs it**: `restart_schedule::root_tick`, once a minute in the resident `--remote-control` unit (the hourly timer cannot hit
  "five minutes before"), which is the schedule's only writer; the per-user agent re-reads `restart-schedule.json` (`0644`) each tick and
  shows what is due. A host whose role `server_answer()` cannot say is treated as not restartable.
- **Holds**: never while the dpkg/apt lock is held or an apt, dpkg or unattended-upgrade process runs (`restart_at` +10 minutes and the
  "waiting for updates" notice); at most one order per 30 minutes; the loop guard (3 orders in 24 h for the same pending kernel stops
  them and files one `Linux` failure, "Kintsugi restarted this computer 3 times in 24 hours and the new kernel <kernel> is still not
  running"; cleared when the running kernel changes).
- **`RequestKind::RestartNow`** (`restart-now.request`, no body) is what "Restart now" sends to `kintsugi-agent-queue.service`. It runs
  `shutdown -r now` only if a schedule file exists, `restart_state()` still says a restart is needed, the host is a desktop, the loop
  guard has not stopped restarts and apt is idle; otherwise it does nothing and says why. The order is recorded like any other, so the
  guard counts it.

## Wi-Fi (`wifi.rs`, 0.34)

Networks from the admin UI's Wi-Fi screen (IP-1266, this half IP-1270), replacing the NinjaOne Linux Wi-Fi
profile creation script. What the three agents share is in `clients/CLAUDE.md`, "Wi-Fi networks"; everything above
`// ---- Linux ----` in `wifi.rs` is the Windows file's, byte for byte. It runs in the root unit's `register_and_report`, on
the timer check-in with an identity and a policy, just before `upgrade::act_on_assigned`. State is `wifi.json` in the state
directory (`config::wifi_state_path`), set to `0600` after every save.

- **A keyfile per network, so the passphrase is never on argv.** `nmcli connection add ... wifi-sec.psk <x>` would put it in
  `ps`. Instead the agent writes `/etc/NetworkManager/system-connections/kintsugi-<network id>.nmconnection` and runs
  `nmcli connection load <path>`. `nmcli` is never given a passphrase.
- **Permissions.** NetworkManager ignores a keyfile that is not root-owned `0600`, silently. The file is written to a temp
  file in the same directory (`O_CREAT|O_EXCL|O_NOFOLLOW`, `0600`, the pid in its name so a crashed run's leftover never
  blocks the next) and renamed over the target, so a reader never sees half a file and a planted symlink is refused.
- **The SSID is a byte list** (`ssid=65;98;`), so no character in it can be misread; `id=` carries the readable name.
  GKeyFile escaping is `\` and every space `\s`. `Wpa2Wpa3Personal` is `wpa-psk`, which a transition-mode access point
  accepts. `cloned-mac-address=permanent` keeps the real MAC address for the office usage tracker (IP-1236).
- **Adoption.** After a successful load, every other Wi-Fi connection with the same SSID (ignoring case) and a different UUID
  is deleted, unless it belongs to another served network. That is the Ninja-made one. The Ninja script did this on every run;
  here it happens once, on the run that first writes the network. If the device was joined through the old connection,
  NetworkManager joins ours within seconds.
- **Never `nmcli connection up`.** It would pull a laptop off the network it is on; autoconnect (priority 10) does the joining.
- **`present`** is the keyfile existing *and* the id in `nmcli -t -f UUID connection show`; a list that cannot be read counts as
  present, so not knowing never rewrites a current connection.
- **`NotApplicable`, quietly:** no `nmcli` ("NetworkManager is not installed"), NetworkManager not running (nmcli exit 8),
  or no `wifi` device in `nmcli -t -f TYPE device` ("no Wi-Fi device"). Servers are skipped before any of this.
- **Live test**, `live_wifi_keyfile_round_trip` (`#[ignore]`, needs root and a Wi-Fi device): writes a made-up network, reads
  the SSID back through `nmcli -g` (proves the byte list), rewrites it, adopts a duplicate, removes it, and asserts the
  device's other connections are unchanged. Status: **not yet run on a real device** (IP-1270 is still open for it), so the
  keyfile route, `present` and the netplan question (a keyfile that netplan moves would be rewritten every hour) are
  unproven. Roll this out to Windows and Mac pilot devices first.

## Couplings nothing enforces

- `x11rb`'s `randr` feature is what `describe_displays` needs for `GetMonitors`. It is pure Rust like
  the rest of x11rb, so it costs the Linux agent's no-C-library invariant nothing — but any *other*
  crate added for display enumeration would break the statically linked musl release for the whole
  fleet, not just remote control.
- `input_injection::evdev_keycode_for_hid` is the base table and `xtest_keycode_for_hid` is that plus
  `EVDEV_KEYCODE_OFFSET`. XTEST wants the offset form; the portal's `NotifyKeyboardKeycode` wants the
  raw kernel code. Getting it backwards types a key eight positions along the physical keyboard —
  wrong letters on Wayland hosts only, which reads as a broken keymap on the host rather than a bug
  in the agent. A test asserts the two agree for every usage.
- **The Linux agent compiles on macOS, and that is worth not breaking.** It is a Linux program, but
  `cargo build` on a Mac is the fastest way to check a change before waiting on a container — and the
  one place remote control needed a Linux-only facility (`libc::ucred`/`SO_PEERCRED`, for the peer
  check on the local socket) is `#[cfg(target_os = "linux")]` with a stub behind it purely for that
  reason. The stub can never run: only the root unit calls it, and there is no root unit off Linux.
- The Linux agent must keep linking no C library. `x11rb` is pure Rust (its whole tree is
  `rustix`/`linux-raw-sys`) and that is why it was chosen over the `x11`/`libxcb` bindings; the
  check that matters is CI's own, that the musl artifact is not dynamically linked. Adding anything
  that pulls a `-sys` crate here breaks the release for the whole fleet, not just remote control.

## Device health

`health.rs` reads the systemd journal on every check-in and reports unexpected shutdowns (a previous boot
whose journal ends with no shutdown marker) and kernel machine-check/EDAC lines to
`/api/host-health-events` — see "Device health" in `src/CLAUDE.md`. Read-only; sends a one-line excerpt per
event. With a volatile journal (no `/var/log/journal`, the Debian default) there is no earlier boot, so it falls
back to `last -x` (wtmp). It also reads the memory controller's EDAC counters (increase since the last
report; state in `health-reported.edac`) and kernel panic records in pstore. The time reached is kept in `/var/lib/kintsugi-agent/health-reported`, written only
after the server accepted the report.

## Security agent health

`security_agents.rs` (the same file in all three agents) and `security_probe.rs` (Linux's half) look for
CrowdStrike Falcon on every timer check-in, at most once an hour, from the root service only and only with an
identity, and report to `/api/security-agents`. Read-only: `systemctl show falcon-sensor`, a `/proc` scan,
`/opt/CrowdStrike`, and `falconctl -g --aid|--version|--rfm-state`. The customer id is never asked for.

**UNCONFIRMED: this was written with no Falcon sensor in reach.** The unit name, process names, install
directory, `falconctl` paths and the output shapes (`aid="...".`, `version = 7.xx.xxxxx`, `rfm-state=true.`) come
from CrowdStrike's public docs, and every constant says so. `cloud_connected` is always null: no reliable source
was found. The fixtures in `tests/fixtures/security/` are synthetic and say so on their first line.

To confirm: on a host with the sensor, as root, run `kintsugi-agent --diagnose-security-agents` (it writes no log
file and sends nothing), and save the output under `tests/fixtures/security/` with the device id replaced. Also
save the raw output of the three `falconctl -g` commands (not `--cid`). Then fix any constant the output
contradicts and swap the synthetic fixtures for the real ones.

## Installing a missing security agent (CrowdStrike Falcon, switched off by default)

`install_security_agent.rs` is the shared core (byte-identical to the Windows and macOS copies, check with `cmp`);
`security_install.rs` is Linux's half. After the security agent report, the root service runs one pass
(`security_install::run`), **only when** the PR 7 check says `crowdstrike_falcon` is `missing` **and** the file
`/var/lib/kintsugi-agent/security-agent-install-enabled` exists (root creates it per host; default off). The server
picks the package. The agent then installs it as root: `apt-get install -y <file>` (`dpkg -i` only without apt-get),
or `dnf`/`yum install -y`, `zypper --non-interactive install`, or `rpm -ivh`; then
`/opt/CrowdStrike/falconctl -s -f --cid=... [--provisioning-token=...]`; then `systemctl enable --now falcon-sensor`
(or `service falcon-sensor start`); then `falconctl -g --rfm-state`. **Signature checks are never turned off.** The id and
token appear only in the `falconctl` arguments, never in the package manager command, and never in a log or in `error`.
The installer is downloaded to a new `0600` file in `/var/lib/kintsugi-agent/security-install` (`0700`) and deleted after
every run. Restart: none needed. `kintsugi-agent --diagnose-security-install` prints facts and every pre-check (offline;
it may run `falcon-kernel-check` if present).

- **Distro and kernel checks live in `LinuxHttp`, not in the core.** The core has no hook for them, so when `next` returns a
  job and this host's distro is not one of ubuntu, debian, rhel, centos, rocky, almalinux, ol, amzn, sles
  (`unsupported_distro`) or the kernel fails (`unsupported_kernel`), the layer reports `prechecks_failed` itself and
  answers the core with "no job". Likewise reduced functionality mode after the install is turned into `failed` /
  `unsupported_kernel` in the report. A hook in the core (all three agents) would replace this.
- **The kernel check is coarse.** `falcon-kernel-check` is used when it is already on the host (it ships with the sensor,
  so on a clean host it is usually absent). Otherwise only kernel >= 3.10 is checked. An unsupported kernel above that
  floor is only caught after the install, by reduced functionality mode.
- **Busy is always false:** this agent has no call or presentation detection on Linux (`presence` only reads a locked
  screen from a user session).

- **Signature, two ways.** apt, dnf, yum and rpm check no signature on a local package file by default, so before any of them runs the agent checks it itself.
  - **An rpm** is checked with `rpm -K` against CrowdStrike's own public keys, which the agent carries (`keys/crowdstrike/*.asc`, `CROWDSTRIKE_KEYS` in `security_install.rs`). They go into a throw-away rpm database (`--dbpath`, a `0700` folder deleted afterwards), so the host's own keys neither help nor change. It must say `signatures OK`; an unsigned rpm, an rpm signed by another key, or a host without `rpm` is refused as `signature_invalid`. A **list** is pinned, not one key: CrowdStrike rotates about once a year and a sensor older than 7.24 is signed with an older key. The files came from CrowdStrike's `falcon-installer` and `ansible_collection_falcon` repositories (the current key, created 2025-03-25, has fingerprint `40B4B3B82AC91F10CC41DCB4F94CFD1230A0847E`); a test pins each file's SHA-256, so a changed file fails until a person has read its fingerprint. **When CrowdStrike publishes a new key, add it and keep the old ones.**
  - **A deb** has no CrowdStrike signature to check: CrowdStrike's own tooling imports a key for rpm only. The server signs `provider:version:kind:sha256` (`SecurityAgentInstallSigning.SignedText`, `install_security_agent::signed_text`) with the artifact-signing key the agent pinned at enrollment, and the agent checks it (`check_server_signature`) after it has hashed the download. No signature, or one made for another hash or version, is `signature_invalid`. So a deb is trusted because of the checksum CrowdStrike's API reported and this server's signature on it, not because CrowdStrike signed the file.
  The server also accepts only CrowdStrike's own API hosts.

**Not verified:** no real Falcon sensor, package manager, or distro install has run this; the commands and the
`rfm-state` shape are from the vendor's public docs. Only the unit tests (fake platform and network in the core,
pure functions here) have run. A slow installer holds up the check-in for up to 30 minutes.

## Log collection

`log_collection.rs` runs on every check-in, root side, right after the health report. One cheap GET to
`/api/log-collection-requests` (which consumes the request server-side); if an administrator asked for a log
it runs `journalctl --since @<epoch> -o json -n 25000 -r -p warning` (WarningsAndErrors) or `-p info`
(Everything, no debug) and POSTs a gzip of `{entries, truncatedBefore}` to `/api/log-collection-results`; if
reading fails, or the log was read but the upload did not arrive (one plain sentence, no URL), it POSTs
`/api/log-collection-failures`. Read-only: only `journalctl` is run (`LC_ALL=C`).
Caps: 20,000 entries (newest kept) and a 5 MiB gzip body; dropping oldest sets `truncatedBefore`. Best-effort:
never fails the check-in, and reading has a hard 5 minute budget (the child is killed, failure reported). No
`journalctl` or an empty journal is a valid empty result. Latency is up to the hourly check-in, and a
collection can only reach as far back as the host's journal retention (a volatile journal keeps little).


## Browser updates for known-exploited vulnerabilities (Chrome and Edge)

`browser_updates.rs` is the platform-neutral core and is **the same file in all three agents** (see the Windows
`CLAUDE.md` for the contract, the schedule and the rules; never edit it here). `browser_probe.rs` is the root half and
`browser_prompt.rs` the per-user agent's. After the security agent report in `register_and_report` (root, with an identity,
best-effort) the service fetches the plan (`POST /api/browser-updates`) and looks at every install of a listed browser.
**Not on a server** (`server_hold`, IP-1128): the pass returns before fetching anything, because it updates a browser by
itself and a server is patched only from the admin console. Its own patch run (IP-1131) takes the browsers with
everything else.

- **Installs found:** the vendor packages `google-chrome-stable` (`/opt/google/chrome`) and `microsoft-edge-stable`
  (`/opt/microsoft/msedge`), asked of the host's own manager (`dpkg-query`, or `rpm -q` on dnf, yum and zypper hosts; pacman
  and apk have no vendor package, so find none); and the Flatpaks `com.google.Chrome` / `com.microsoft.Edge`, system-wide and
  per person (uid 1000 up), the latter asked and updated **as that person**.
- **Fixed version not on disk:** the update is the package manager for that one package, never anything else:
  `apt-get install --only-upgrade -y <package>` (after an `apt-get update`), `dnf -y --refresh upgrade <package>`,
  `yum -y upgrade <package>`, `zypper --non-interactive update <package>`, or `flatpak update --system|--user -y
  --noninteractive <app id>`. Each command is killed after 10 minutes. The package name comes from the validated app key only.
  A busy package manager (lock held) is logged and retried next pass; anything else spends the 55-minute cool-down in
  `browser-updates.json`. This does not depend on the switch.
- **Fixed version on disk, older process running:** a package that was upgraded under a running browser leaves it running from a
  file that is gone (`/proc/<pid>/exe` ends in ` (deleted)`). The old file is still executable through that link, so its
  `--version` (run **as the process's owner**, and only for a process in this process's mount namespace, because a user can mount
  their own file at the vendor path in a namespace of their own) gives the running version. A process whose file is not deleted,
  or whose version cannot be read, counts as not old: nobody is prompted on a guess. A Flatpak's running build is not read, so a
  Flatpak gets the update and never the notice.
- **The notice is off unless `browser-relaunch-enabled` exists in the state directory**, and is not started for a host nobody
  has a graphical session on (no live per-user heartbeat), so a server is updated and never prompted. The per-user agent polls
  every 60 seconds through `RequestKind::BrowserPrompt` (one systemd unit start per poll, so only while the switch exists)
  and only if zenity or kdialog is installed: without a way to show it a countdown nobody saw could end in a relaunch.
  Reminder, final warning and countdown are zenity/kdialog dialogs (`dialogs::ask`); the safe button ("Remind me", "Not now",
  "Close") is the default and closing the window. A press is a request naming no browser, honoured only while a cycle is open.
- **Relaunch, in the person's own session and only their own processes:** `SIGTERM` to the browser's main process (no `--type=`
  argument), which Chrome and Edge treat as "shut down and save the session"; wait 30 seconds; start the launcher with
  `--restore-last-session` through `systemd-run --user` (so a self-update restarting the agent's unit does not stop the new
  browser). If something is still running after the wait, nothing is started or forced; the cycle orders it again. Never
  `SIGKILL`, never `pkill`.
- **`kintsugi-agent --diagnose-browsers [fixed-version]`** prints the installs, on-disk and running versions, the decision (the
  core's `describe`, whose "start ... /ua" words are the shared Windows text) and then the Linux commands that would run. It
  writes no log and changes nothing, but it does run the package queries and the old binary's `--version`.
- **Not verified on a real host:** nothing here has run against a real Chrome or Edge, a real desktop session, Flatpak, rpm
  hosts, or zenity/kdialog. The pure parts (finding installs, the commands chosen, the schedule, the words) are tested with
  fakes; `SIGTERM` saving the session, `--version` of a deleted binary, `flatpak info`'s `Version:` line and `systemd-run
  --user` are from documentation and must be checked on a real machine.
