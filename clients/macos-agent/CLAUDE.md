# The macOS agent

Loaded when Claude reads files under `clients/macos-agent/`. What the three agents share is in
`clients/CLAUDE.md`; this is what macOS forced to differ.

## Identity and file modes

**Only the macOS per-user process holds the agent identity, and that constrains its file mode.**
It reads the same `identity/` directory the root daemon writes, and it runs as whoever is logged in
— not root (Homebrew refusing to run as root is the whole reason macOS differs; the Windows and
Linux per-user halves hold no identity and go through their queue instead), and **not necessarily
an administrator**. So the directory is `root:staff 0750` and the key `root:staff 0640`: `staff` is
every local account's primary group.

It was `root:admin 0770`, on the assumption that the logged-in user is an administrator. On an
MDM-managed Mac they usually are not, and that failed half-visibly: the root daemon enrolled,
registered and reported its inventory, so the host looked healthy, while the per-user half could not
read the key, presented no certificate and drew a 403 on everything — no patch prompts, no Homebrew
patching, no remote control. Two consequences of the change are deliberate:

- **The group may read the identity and never write it.** With `admin` group write cost nothing,
  since an administrator is root already. A `staff` account is not, and this directory holds the
  pinned CA and the artifact-signing public key `verify_artifact_signature` checks every script
  against before root runs it — a group that could replace those could have root run a script it
  signed itself. Hence `0750`, not `0770`.
- **Any local account can read this host's private key**, and so make requests as this host
  (`[RequireAgentIdentity]` still pins them to its serial number). On a one-person Mac that is the
  person the menu bar already runs as; on a shared Mac it is everyone with an account. That was the
  trade chosen over granting access only to whoever is at the console, which would have left a new
  user's menu bar dead until the next hourly check-in.

`install.sh` sets that ownership, `identity.rs`'s `enroll` sets it again on every enrollment —
because macOS gives a new file its *directory's* group rather than the creating process's, so
deleting `identity/` to recover from a regenerated CA would otherwise recreate it under root's own
`wheel` — and `identity::repair_access` re-asserts it on every daemon run, files included, because a
host installed under `admin` holds an `admin` key and `self_update` never re-runs the installer.

`config.toml` stays `root:admin 0640`: the enrollment token in it is a credential no
non-administrator should read. The per-user process needs only `api_base_url` from it, so the daemon
copies that alone into a world-readable `server.toml` on every run (`config::write_server_file`, and
`install.sh` at install time), and `Config::load` reads `config.toml` where it can and `server.toml`
where it cannot. `Config::load_for_user_agent` waits up to a minute for one of them at start, because
a self-update restarts the per-user process a moment before the daemon that writes `server.toml`,
and the address is read once. `config::repair_config_file_mode` re-asserts the group and the mode on
every daemon run, since `self_update` never re-runs the installer and the file shipped `0644`.

**The two queue directories are drop-boxes, and root trusts nothing in them.** `queue/` and
`remote-shell/` are `root:staff 1730` (`queue::DROP_BOX_MODE`, re-asserted by
`queue::repair_drop_box`): any local account can leave a request, nobody but root can list either,
and the sticky bit stops one account unlinking another's. Every name in them was therefore chosen by
an account that is not root, so the root side reads an entry only through
`queue::read_entry_as_root` — `O_NOFOLLOW|O_NONBLOCK`, a regular file, and exactly one link, because
macOS has no `fs.protected_hardlinks` and an account can hard-link a file it cannot read into the
directory under a request's name. A result is written fresh under a name root has just unlinked, and
the per-user side believes a result only if root wrote it. This is the Linux agent's queue
discipline (see `clients/CLAUDE.md`), minus its login-session check, since here the `staff` group is
what limits who can write. Scripts the daemon runs are
staged under `config_dir()/scripts` (`0700`), not `/tmp` — see "A signed script is staged where
only the process running it can write" in `clients/CLAUDE.md`.


## The login-window pass: patching applications with nobody signed in

`patch_cycle::run_silent` lives in the per-user `--agent` process, so a Mac left at the login window
used to patch no application at all; it only pre-fetched OS updates and installed no-restart ones. The
root daemon now runs its own pass, `main::patch_applications_at_login_window`, straight after
`install_updates_without_restart`, inside the same gate (the hourly or boot firing, no queued request).

- **The gate is `running_apps::nobody_signed_in`**: every `loginwindow` in `ps -axo uid=,comm=` is root's,
  and there is at least one. Each signed-in session, fast-user-switched ones in the background included, has
  its own `loginwindow` as that user, and that user's agent runs the pass itself. Not
  `self_removal::console_username`: `/dev/console` reads root at the login window while a switched-away
  user is still signed in. Anything it cannot tell is "somebody is signed in".
- **Rows**: AI-researched only (`package_manager` is `None`), not a software title (`act_on_assigned`
  has those), `upgrade::runs_as_root` and `upgrade::is_patchable`, the signature check `plan_applications` uses. Homebrew
  refuses to run as root, and an App Store script does `launchctl asuser`, which fails with no store session
  and would fill Failed Updates; both wait for the per-user pass within the hour after somebody signs in.
  macOS updates that restart are out too: Apple silicon needs a volume owner's password.
- **Per row**: skipped when `login-window-attempts.json` (`config::login_window_attempts_path`, root's own,
  `SilentAttempts`) says it was tried; the whole pass stops if a request is queued or somebody has signed in;
  skipped unless `running_apps::Probe` says shut. Outcomes are reported as `DaemonRequestHandler::patch_application`
  does, and the inventory is re-reported once afterwards so the next user's agent doesn't ask for the same upgrade.

## macOS updates: root is not enough, and the download comes first

**On Apple silicon `softwareupdate -i` will not install a macOS update for root.** It wants a
*volume owner* — an APFS cryptographic user — to authorize it, via `--user <name> --stdinpass`, both
of which `man softwareupdate` marks "Apple silicon only". The root LaunchDaemon is not one, so
`os_update::install` used to download the whole update and then die on an interactive `Password:`
prompt, on a process with no terminal. It is the same masked-password wall root-requiring Homebrew
casks hit, and it is invisible in every way that matters: the exit status is a plain 1, and the
"Failed to authenticate" line is the last of a hundred thousand `Downloading: 95.60%` fragments.

**Everything about this failure is expensive because the authorization comes last.** A real run
spent **80 minutes** fetching 2.9GB before finding out it could not install it, and `-i -a` means
everything applicable — the same host was also offered macOS 27 at 11.7GB. So both ways of getting
the credentials wrong are checked in `patch_cycle::authorize_os_update`, in the per-user half,
*before* the request is submitted:

- **The prompt cannot be dismissed, so it is only ever put up for somebody who is there.**
  `dialogs::request_install_password` has no Cancel button and no timeout: Escape does nothing to an
  alert with no button named Cancel, an empty box is re-shown, and it returns only with a password
  (or an error, when there is no window server to draw on). It used to offer both, and both read as
  "skip the macOS update this time" — so a person who walked away for ten minutes, or reached for
  Cancel out of habit, left a Mac that had already downloaded everything sitting unpatched until the
  next cycle asked again. Like every window this agent draws it is a card from `popup.js` (see "What
  the user sees" below), which sits at `NSModalPanelWindowLevel` and joins every space, so it stays
  in front of whatever the person switches to rather than being buried the first time another window
  takes focus. The password is the script's return value on stdout with only osascript's own
  trailing newline stripped — a password ending in a space has to reach `softwareupdate` intact.
- **Nobody there to ask in the first place.** A cycle reaches the patching step unattended whenever
  the delay budget ran out with nobody at the desk — that is what spending the budget is *for* — and
  a prompt that never times out would hold the cycle, and the menu bar's "Patch Now" with it, until
  whoever comes back. So `execute` carries a `user_present` flag: true when the menu bar's "Patch Now"
  was clicked, and otherwise whatever `acknowledged_by_a_person` made of how long the "no delays
  left" dialog stood there. `dialogs::final_notice` returns `Ok(())` for a click and a timeout alike, so its
  duration is the only signal there is — which is why that predicate is split out and tested rather
  than left inline.
- **An account that is not a volume owner.** Being in `admin` is *not* the same thing: an account
  created by MDM, or migrated onto Apple silicon, can be an administrator with no secure token.
  `os_update::is_volume_owner` intersects the user's `GeneratedUID` (from `dscl`) with the UUIDs
  `diskutil apfs listUsers /` marks `Volume Owner: Yes`. A check that could not run is treated as a
  refusal, not as permission.

**The password is the one thing in the queue protocol that is not just a name**, and it travels in a
`<request>.auth` sidecar rather than the request body so that the sentence "a request never carries
anything executable" stays literally true of requests. `queue.rs`'s module docs hold the full
argument; the load-bearing parts are mode `0600` set atomically at creation (any local account can
open a file in the queue directory by name, so any of them could otherwise read it), `take_auth`
unlinking it as it reads, and `remove_request` — not a bare unlink — on every path that discards a request.

**`-R`, because a prepared update is not a patched one.** These updates carry `Action: restart`, and
`softwareupdate -i` without `-R` only reaches `SUMAC_PHASE_PREPARED` — staged, still listed by
`softwareupdate -l`, host still on the old version until somebody reboots. That was measured on a
real run, not inferred. An update that waits indefinitely for a person is not unattended patching,
so the daemon passes `-R`.

**What `-R` costs, stated plainly.** `man softwareupdate`: "If the user invoking this tool is logged
in then macOS will attempt to quit all applications, logout, and restart. If the user is not logged
in, macOS will trigger a forced reboot if necessary." The invoking user here is **root in a
LaunchDaemon**, which is not logged in — so the forced path is the likely one and unsaved work goes
with it. `--force` is deliberately not passed on top: it would remove even the chance that macOS
treats the `--user` account as logged in and closes applications gracefully. Both dialogs say the
Mac will restart itself, and `install_password_card` says it immediately above the password box,
because that is the last moment anyone can decline.

**The download happens before the prompt, and that ordering is what makes `-R` humane.** Everything
is fetched first with nobody being asked for anything. Only then does the per-user half prompt for
the password, and the `RequestKind::OsUpdate` that follows finds the assets on disk and finishes in
minutes — so the forced restart lands minutes after the person agreed to it.

**The fetch is the daemon's own work, not a step of the patch cycle** — `main::prefetch_os_updates`,
run at the end of each check-in. It was `RequestKind::OsDownload`, submitted by the cycle and waited
on, and that blocked the wrong thing: `MenuState::refresh_actions` disables "Check In Now" and
"Patch Now" for as long as a cycle runs, so fetching this host's 15GB left the menu bar dead for
**nine hours** showing "Downloading the macOS update", with no way to check in and no sign it was
not simply hung. Nothing about the fetch needs a user, so it does not belong behind a dialog.

Three things keep the pre-fetch from becoming its own nuisance, and each is load-bearing:

- **It runs last**, after registration, the inventory, the queue drain and the self-update.
- **It stands aside whenever the queue is non-empty** (`queue::has_pending_request`). launchd will
  not run two copies of the check-in job, so a request arriving mid-fetch waits for it — and nobody
  who just clicked "Patch Now" should be behind an hour of downloading.
- **It re-confirms what it believes it already has, every check-in** (`os_update::needs_prefetch`).
  This used to run only when macOS offered a label the record did not mention, with a seven-day
  backstop, on the reasoning that a pre-fetch costs gigabytes. It does not, when the asset is still
  there: `softwareupdate -d` on a staged label comes back `Downloaded:` in four to nine seconds,
  measured on this host for 26.7 and for Safari. And macOS discards staged assets on a schedule of
  its own — 26.7 was confirmed on disk on 19 September and gone by the 22nd, when the authorized
  install spent **two hours** downloading it again *after* the password was typed, which is the
  hour-late reboot this whole ordering exists to prevent. So the gigabytes are only spent when the
  asset is gone, and then spending them is the job. `StagedDownloads::refreshed` folds each attempt
  into the record: a label that was confirmed before and that `-d` printed nothing for this time (the
  `softwareupdate` blip below) stays believed, so one blip does not stop the cycle prompting for an
  update that is sitting ready; a label macOS no longer offers is dropped.
- **A failed attempt is recorded too, and backed off.** This is the same runaway from the other
  side: writing a record only on success left a failure with nothing behind it, and "nothing behind
  it" reads exactly like "nothing staged" — so the next hourly invocation retried all 15GB, and the
  one after that, for as long as the failure lasted. The record now carries `failed`,
  `failure_count` and `attempted_epoch`, and a failed label is left alone for an hour, then two,
  doubling to a day. The first retry is soon because the likeliest cause is momentary — the 19:46
  failure on this host was a `softwareupdate -l` blip — and a host that gave up for good on one of
  those would simply never update.

**The pre-fetch draws a progress bar in the menu bar, and does not grey it.** The download happens
in the *root* process and the menu bar lives in the per-user one, so the daemon publishes
`os_update::DownloadProgress` to `os-download-progress.json` (0644, root writes and the user reads,
like the staged record) and the scheduler tick turns it into `AgentStatus::PreFetching`. Three
things about that state are deliberate:

- **It does not set `patching`**, so "Check In Now" and "Patch Now" stay live. That is the whole
  difference between it and `Patching`, and the reason the download moved off the cycle at all.
- **It leaves the progress window closed.** The window is for holding somebody's attention through a
  patch run they agreed to; a background download they never asked about has no claim on the screen.
- **The bar spans the whole pre-fetch**, not the current label — `overall_percent`, so halfway
  through the second of two updates reads 75%. A bar that moved three times in an hour would say
  almost nothing.

Getting the percentages out means **streaming both of `softwareupdate`'s pipes** rather than
`Command::output`, which only returns at exit — an hour too late to draw anything. Both pipes,
because it splits its output across them and reading one while the other's buffer fills deadlocks
the child. `pump` parses the last *complete* reading out of everything received so far rather than
out of the latest chunk: a read landing mid-reading would otherwise turn `Downloading: 4` +
`1.00%` into a bar showing 1%. It reports whole percentages only — one download emitted 7,992
readings, and the menu bar wants at most 101 of them. A stale record (nothing written for two
minutes) reads as no download at all, because a daemon killed mid-fetch cannot tidy up after itself
and a bar frozen at 41% forever is worse than none.

**macOS will not tell you what is staged, so the agent remembers** — `os_update::StagedDownloads`,
written to `os-download-state.json` by root at 0644 and read by the per-user process.
`softwareupdate -l` lists an update until it is *installed*, staged or not, and
`/var/db/softwareupdate/journal.plist` records only what already installed. The record is a belief,
not a fact: being wrong costs an install that downloads what it thought was staged, which is where
this started rather than anywhere worse. `run_os_update` **declines to prompt at all** until the
record covers every macOS label offered — prompting first and downloading afterwards is the thing
this ordering exists to prevent. The labels it compares against ride on `OsUpdateStatus`, from the
same `softwareupdate -l` the cycle already ran: a second scan would be one more thing that can
momentarily come back empty, and an empty listing would have the cycle decline to prompt for an
update sitting ready on disk. That blip is not hypothetical — it is what failed the 19:46 download
in this host's log.

`RequestKind::OsDownload` still exists and the daemon still answers it, though nothing submits one.
It is the self-update window: the restart replaces both jobs, and a per-user process from before
0.14.3 can already have a request queued. A daemon that did not recognise it would leave that
process blocked for the full six-hour bound with a dialog on screen. Delete both once no fleet runs
an agent older than 0.14.3.

**An agent self-update is held back while a patch cycle is mid-flight.** Applying one restarts both
launchd jobs, and the per-user one is the half running the cycle. On `htw-m5pro-hobleyd` that
restart killed the password prompt one second after it appeared, having cost nine hours of
downloading to earn it:

```text
19:29:26  OsDownload request finished: success=true
19:29:26  self-update available: 0.14.1 -> 0.14.2
19:29:27  asking david.hobley to authorize the macOS install
19:29:28  restarting gui/501/au.com.sharpblue.kintsugiagent-ui to pick up the new binary
```

`queue::process_queue` returns the kinds it served, and serving anything but a `CheckIn` defers that
invocation's self-update — a `CheckIn` alone is not a cycle, and deferring for one would mean never
applying an agent update at all.

**`softwareupdate -d` is not the authorization-free step this section used to claim.** On Apple
silicon it downloads *and prepares*, and preparing wants the same volume owner installing does, so
the download step ends:

```text
Downloading macOS Tahoe 26.7
Downloaded: macOS Tahoe 26.7
Failed to authenticate
Password:
```

— exit 1, with everything it was asked to fetch already on disk. Measured on
`htw-m5pro-hobleyd`, twice: **eight seconds end to end**, the whole of it preparation, because the
asset had been staged by an earlier run. Two things follow, and `os_update::download` is both:

- **That exit 1 is reported as success**, naming in the log what was staged unprepared. It is the
  preparation that is outstanding, and `os_update::install` does it with the password in hand. As a
  failure it filed a Failed Updates row every cycle for work that had succeeded — and worse, ended
  the cycle before the install it exists to precede, so the Mac never updated at all.
- **The fetch runs one `-d <label>` per label, not one `-d -a`.** `-a` stops at the first update it
  cannot prepare, so everything behind it in the listing went unfetched — on that host, Safari and
  the 11.7GB macOS 27 — and `-i -a` would have downloaded them *after* the password was typed,
  which is the hour-late reboot this split exists to prevent. Labels come from `softwareupdate -l`
  and run to the end of their line, spaces and build suffix included (`macOS Tahoe 26.7-25G229`).

**Only a macOS label's failure stops the cycle.** A Safari label that will not download costs the
install a few minutes fetching 250MB; a macOS label that will not download costs it the 11.7GB this
whole ordering exists to move out from behind the password prompt. `is_macos_label` is the `macOS`
prefix of the label, which the listing's `Title:` line agrees with.

**`softwareupdate` separates its progress readings with a carriage return**, because it is
overwriting one line on a terminal rather than writing many. `condense_progress` looked for the next
`Downloading: ` immediately after a reading, met the `\r`, ended the run at one, and so emitted every
reading individually — it never condensed anything in production while its tests passed, because
every transcript in them was hand-written without a `\r`. macOS 27's download put **160KB and 7,992
readings** into `daemon.log` through the one function whose purpose is to stop that. Its tests now
carry the bytes `od -c` prints from that log line.

**The label is positional and the exit status is worthless**, both measured on that host after
being guessed wrong:

```text
softwareupdate -d --label "macOS Tahoe 26.7-25G229"  ->  unrecognized option `--label'   exit 0
softwareupdate -d "macOS Tahoe 26.7-25G229"          ->  Downloaded: ... Failed to auth   exit 1
softwareupdate -d "definitely-not-an-update-9.9"     ->  No such update                   exit 0
```

There is no `--label` flag (`softwareupdate`'s own usage: `<label> ...  specific updates`), and the
run that did nothing exits **zero** while the run that fetched everything exits **one**.

Confirmed under the daemon's own conditions — root, **no controlling tty** — rather than only from a
shell, because the two differ: given a terminal `softwareupdate` blocks on a real `Password:` prompt
*before* printing `Downloaded:`, and given none it fails straight past to the classifiable output
above. Reproduce it with the redirect **inside** the sudo'd shell, since sudo allocates a pty by
default and one placed outside would hand `softwareupdate` a terminal again:

```bash
sudo sh -c 'softwareupdate -d "macOS Tahoe 26.7-25G229" </dev/null >/tmp/su-probe.log 2>&1'
```
 So
`classify_download` ignores the status and reads the text, the same rule `check` follows for `-l`:
a line beginning `Downloaded` is the whole of the positive evidence, because it is the one line that
appears only when an asset reached the disk. **A line, not the string `Downloaded:`** — macOS prints
`Downloaded: macOS Tahoe 26.7` for a system update and `Downloaded Safari` for everything else, and
looking for the colon logged a completed 255MB Safari download as "fetched nothing" on the first
fleet run of this code. Had `--label` shipped, every label would have returned a usage
error that exits zero and the download step would have reported a fully fetched host having moved
no bytes at all.

Combined into one request, which is how this started, it was the other way round: authorize, wait
out a download that took 80 minutes on a real run, then get rebooted long after the dialog was
forgotten and unsaved work had accumulated since. `patch_cycle::run_os_update` submits the two in
order and is the only place that ordering is expressed; `dialogs::install_password_card` says
"has downloaded … restart in a few minutes" on the strength of it, so the two have to move
together. A prompt that goes unanswered after the download costs nothing extra — the assets stay
staged, and the next cycle's download step returns in seconds.

The split also keeps the password's life on disk to the length of an install rather than an install
plus a download, and `OsDownload` carries no sidecar at all.

**Nothing after the `softwareupdate` call is guaranteed to run**, because the reboot happens inside
it. The server re-derives the host's pending state from `softwareupdate -l` at the next check-in,
so that much is self-correcting. `process_queue` never removes the request — `is_stale`'s boot check
discards it unrun at the next boot, which is the case that check was written for. The credentials
are already gone, because `take_auth` unlinks the sidecar *before* the install starts rather than
after it returns. `InstallOutcome::restart_required` now covers only the case where the install came
back without rebooting (Intel, a Safari-only update, or a restart that turned out not to be needed);
the daemon still reports patched only when nothing is pending.

**The success report survives the reboot by being written down first.** Re-deriving the pending
flag is not the same as hearing that an install *succeeded*, and only the latter closes a Failed
Updates row: `ReportOperatingSystemPatchedCommandHandler` resolves the host's `macOS` rows on a
success report, and nothing else ever does. With `report_patched` never sent for an install that
rebooted, a download failure filed from this host on 17 September was still on the screen after the
successful install on the 22nd. So `main::install_os_updates` writes an `os_update::PendingInstall`
(`os-install-pending.json`: the version before, and when) *before* calling `softwareupdate`, and
`main::settle_pending_install` reads it on the next invocation — the `RunAtLoad` one after the
reboot. A host on a different version finished its install and reports it; a host that has booted
(`queue::boot_epoch`) and is on the same version did not, and the note is dropped silently; the same
version on the same boot is still pending and left alone. It runs **before** the registration POST,
because the server's `RecordOperatingSystemPatched` clears the pending flag and the registration
then sets it from this boot's own `-l` — which, on a host that was offered 26.7 and 27 together,
correctly says 27 is still pending. Reported after, it would wipe that answer for an hour.

**Read `softwareupdate -l` by label, not by position.** `OsUpdateStatus::latest_version` took the
first `Version:` in the output, which on a host offered Safari, macOS 26.7 and macOS 27 is *Safari's*
— the admin UI showed 27.0 as the pending macOS version of a Mac downloading 26.7. Only a line whose
`Title:` names macOS counts, and of those the highest, because `-a` installs all of them.


## What the user sees: one card, drawn by a script

**Every window is the Windows agent's card, drawn by `popup.js` through `osascript -l JavaScript`.**
The prompts used to be AppleScript's `display dialog` — a caution triangle, "Kintsugi Patching" in
the title, "delay this up to 8 more time(s)" — and a user's screenshot of that is what changed them,
after Windows had already been given the HTW look (logo and organisation name from `branding`, the
style guide's palette, Arial, pill buttons). `dialogs.rs` builds a `popup::Card`; `popup.rs` hands it
to the script as JSON in `argv` (never interpolated, so nothing is escaped for JavaScript) and reads
back a button's index, or the typed password. The progress window is the same script in
`modeless` mode, fed a card per line on stdin and closed by closing stdin. Keep `popup.js` in step
with the Windows `popup.rs` — same palette, sizes, and button order (safe left, primary right).

**A script rather than objc2 in this process, for the deadline.** A question is a child process, so
`popup::wait_until` can kill it when its wall-clock deadline passes even if the Mac slept through
most of it; an in-process window would need an NSTimer, which stops during sleep — the case the
deadline exists for. It also keeps modal questions off the main thread, which the menu bar owns,
and the window is the script's own, so no TCC Automation prompt (see the password prompt above).
`popup::wait_until` polls every second, which is also how long a click waits before the agent acts.

**The one window that is not a script is the menu bar popup** (`tray_popup.rs`, 0.27.0, IP-976),
and none of the reasons above applies to it: it has no deadline, it is not modal, and it asks
nothing TCC guards. What a script would cost is `osascript`'s half-second start on every click of a
menu bar icon. So it is AppKit on the main thread, like `chat_window`, built from the pieces
`popup.js` uses — custom `NSBox`es for the card, the bands and every pill, labels, borderless
`NSButton`s over the pills — so the two look alike without sharing code; keep its sizes and wording
in step with the Windows `tray_popup.rs` rather than with `popup.js`'s larger cards. Either click on
the icon opens it (`tray-icon` is built with no menu and reports the press), hanging under the icon
on that icon's display. It is a **non-activating** borderless `NSPanel` that still takes the
keyboard (`canBecomeKeyWindow`), so the app the person was in stays active, as with a menu; losing
the keyboard is how a click elsewhere closes it (`resignKeyWindow`), Esc arrives in its `keyDown:`,
and a second click on the icon closes it through `toggle`. Two things are easy to undo: the
non-activating style only works if it is set when the panel is created, and a press is acted on in
a later main-queue block (`tray_popup::pressed`) because acting redraws the popup, which would remove
the button AppKit is still clicking. It carries the remote-session block the menu had — who, "Chat
with support", "End remote session" — because that block is the only on-screen answer to "who is
controlling this Mac" (see `tray_menu::report_remote_session`). `--preview-popups` shows it first,
with an example offer in each state.

**Three JXA facts that each cost a wrong answer to find.** `NSInteger` properties come back from the
bridge as *strings* (`sender.tag === 0` is false), hence `Number()` round every one. The bridge does
not expose `initWithString:attributes:`, so attributed strings are built up from an empty mutable
one. And an `NSPanel` hides itself whenever its application deactivates unless `hidesOnDeactivate`
is cleared — for a background process, the moment the person clicks anywhere else. The card also
forces the light appearance on its own view: in dark mode the password box drew black on white.

**`kintsugi-agent --preview-popups [--organisation NAME] [--logo FILE.png]`** shows every window in
turn with sample content and changes nothing, which is how to check the look on a real Mac. To check
it with no screen at all, put a stand-in `osascript` first on `PATH` that renders `argv[4]`'s script
plus a `run` that draws `layout(...)`'s view into a PNG: that exercises the real JSON end to end.

## `pkg` casks leave Homebrew, because no process here can give `brew` a password

**A cask that installs through a `.pkg` is the one Homebrew row this agent can never patch, and the
fix is to stop it being a Homebrew row.** `brew upgrade` on such a cask runs its `uninstall` stanza
first, which removes root-owned files through `sudo`; the per-user process has no TTY and no
`SUDO_ASKPASS`, `brew` refuses to run as root at all, and every documented door around that is
closed (the failure's exact shape, and the four doors, are in `.claude/rules/package-manager-names.md`).
There is no way to get the root password to `brew` and none is coming. So
`system_info::pkg_casks_leaving_homebrew` takes such a cask out of Homebrew's records during the
inventory scan — `forget_cask` removes `$(brew --caskroom)/<token>` as Homebrew's owner, which is
the record and not the files, and is what `brew uninstall` itself ends with — and the same report
omits the Homebrew row and lets `scan_installed_bundles` report the bundle as a standalone
application with its `CFBundleIdentifier`. From there it is on the path every standalone bundle has
taken since the queue existed: the server researches a `macOS`-bucket script (`installer -pkg …
-target /`, told it runs as root from a LaunchDaemon), a human signs it, and `upgrade::runs_as_root`
sends the row to the root daemon, which asks nobody for anything. Nothing on the server changed
for it beyond the prompt knowing where bundles live: the bundle arrives as a new application, often
under a new name (`Microsoft Teams` for `microsoft-teams`, `temurin-26` for `temurin`), with no row
to resolve until "Find Upgrade Paths" writes one — unsigned.

**Homebrew's record of these was wrong anyway, which is the second reason not to keep it.** The
installer is the vendor's, the application updates itself or gets updated by hand, and the Caskroom
keeps saying whatever `brew` last installed: Nextcloud's cask said 34.0.1 while its receipt and the
bundle both said 34.0.4, so the agent was reporting an update that had already happened.

**Where the bundle is comes from two sources, both checked against the disk, and the decision has
three outcomes.** The cask's own `app`/`uninstall delete:` stanzas name it for most casks, but a
`pkg` cask's stanzas describe what its author believed and drift from what the installer writes:
`displaylink` deletes `/Applications/DisplayLink`, a folder from an older layout, while its receipt
names `DisplayLink Manager.app`. So the `pkgutil` receipts (`receipt_bundle_paths`) are read too,
through the cask's `pkgutil:` ids — re-spelled for the installed version
(`pkgutil_ids_for_installed_version`), because `brew info` describes the *catalog's* cask and says
`net.temurin.27.jdk` on a Mac whose receipt is `net.temurin.26.jdk`, and Homebrew's own copy of the
installed definition (`.metadata/…/Casks/<token>.json`) is an empty object for anything installed
from its API. A bundle on disk: the cask leaves and the scan reports the bundle. Bundles named and
none on disk: the cask leaves too — Homebrew is describing an install that is not there, as with
Acrobat Reader after Adobe's updater moved it into `Adobe Acrobat DC/Adobe Acrobat.app` under a new
name; the scan already reports what is really on disk, and keeping the record means a `brew upgrade`
that would *reinstall* it and fail. Nothing named anywhere the scan looks (a driver whose receipt
lists only a kext): the cask stays as it always was, unpatchable and visible, because leaving would
make it vanish from the inventory. Only a cask with a `pkg`/`installer` artifact qualifies at all
(`cask_installs_a_pkg`); one flagged by `cask_requires_root` for its uninstall stanza alone is
user-owned on disk and stays in Homebrew. The decision is a pure function of the `brew info` JSON
plus two probes (the disk, the receipts), which is how the tests pin every case without a Caskroom.

**Where the scan looks is one list, and it is longer than `/Applications`.** `scanned_bundle_path`
is the single definition: `/Applications/*.app`; `/Applications/<Folder>/*.app`, one level and no
deeper, because vendors ship suites in a folder and Adobe *moves* Reader into one — the scan used to
stop at the top level and lost Reader the day that happened; and
`/Library/Java/JavaVirtualMachines/*.jdk`, because a JDK is a root-owned, `.pkg`-installed bundle
patched exactly like the others and living nowhere near /Applications. The cask stanzas and
receipts are filtered through the same function, so a cask can only ever account for a bundle the
scan would otherwise have reported. **A `.jdk` is named by its directory, not its plist**
(`read_app_bundle`): Temurin 26's `CFBundleName` is "OpenJDK 26.0.2.1" — the version in the name,
so every update release would be a new application — and its `CFBundleIdentifier`
`net.java.openjdk.jdk` is shared by every OpenJDK build from every vendor and major. The directory
(`temurin-26.jdk`, `zulu-21.jdk`, `amazon-corretto-21.jdk`, Oracle's `jdk-21.jdk`) is what the
vendor's installer names the *feature line*, stays put across update releases, and tells vendors
and majors apart. The server's macOS prompt (`AiUpgradePathResearchClient`) names that path and
tells the script to stay on the line rather than jump majors; adding a fourth place to the scan
means the constant list, `scanned_bundle_path`, and that prompt.

## Remote control and the remote shell

**macOS needs a handoff for that, and it is a third root job.** Remote control lives in its per-user
process, because the screen belongs to a GUI session the root daemon has not got — so the per-user
process answers the request on the control socket it already holds, flushes that answer, and drops a
request naming the session id into `remote-shell/`. launchd's `WatchPaths` starts
`kintsugi-agent --remote-shell`, which opens the **media socket itself** and runs a root PTY on it.
That needs no server change at all, and the reason is worth holding onto: the two sockets of a
session are independent, and the server pairs a media socket by `(serialNumber, sessionId)` and
authenticates it by the certificate nginx verified — which the root daemon presents because it reads
the same `identity/` directory. Nothing server-side can tell, or needs to.

Three things about that follow. It is **its own launchd job**, not a fourth `queue::RequestKind`:
the main queue is drained by the check-in daemon, launchd never runs two instances of one job, and a
session held open for a support call would otherwise stall this host's check-ins, patches and
self-update for its whole length. A **forged request buys nothing** — the server refuses a media
socket for a session it did not create for this serial and has not seen answered, so the only id
that works is one an administrator has already opened a shell for; this is the main queue's "the
worst it can do is start an already-approved upgrade early" in its narrowest form, and it is why the
request carries a session id and nothing else. And **the root check-in installs that plist, not
`self_update`** — `remote_shell::install_job_if_absent`, called from `run_daemon` before anything
that can fail over the network, creating the drop-box (`root:staff 1730`, see "Identity and file modes") and `launchctl
bootstrap`ping the job when either is missing. Putting it in `self_update` is the obvious place and
it does not work, for a reason worth stating once: **a self-update is performed by the binary that
is already installed**, so an update path can only install a job the *previous* release knew about.
0.9.5 shipped exactly that mistake — its own `install_binary` installed the plist, 0.9.4's did not,
and every Mac that reached 0.9.5 by self-updating got a binary understanding `--remote-shell` with
no job to run it under. What that looks like is a terminal that never opens: the per-user process
cannot create the drop-box (its parent is root's), the server reports "the other end never
connected", and only the per-user log names a path. So this is the macOS spelling of Linux's
`config::repair_directory_modes`, and it is required for the same documented reason — `self_update`
never re-runs the installer, so a host in the field has no other repair path. Two consequences. The
job description is compiled into the binary (`remote_shell::LAUNCHD_JOB_PLIST`, an `include_str!` of
the packaged file), because a check-in has no archive to read from; and its *contents* are still
written **only when absent**, so an administrator's edits survive and a change to the packaged plist
reaches no host that already has one.

**Installing when absent was not enough, and what it missed is an ownership defect the whole
self-update shares.** `tar -xzf` run as root restores the uid and gid recorded *in the archive* —
whichever account built the release — and `fs::copy` on APFS is `fclonefileat`, which clones the
owner and the timestamps with the bytes. So every macOS self-update quietly replaced three
root-owned files with user-owned ones, and each failed in its own unrelated-looking way: **launchd
refuses a LaunchDaemon it does not find root-owned** (`Bootstrap failed: 5: Input/output error`,
which says nothing about ownership), so terminal sessions were requested and never served;
`AppStoreUpgradeScript` refuses a `kintsugi-mas` not owned by root, so App Store rows stopped
patching; and `/usr/local/bin/kintsugi-agent` — the binary launchd executes as root — became
writable by a local account, which is a root escalation for whoever owns it. packaging/install.sh
had this right with `install -o root -g wheel` all along; every self-update since undid it.
`extract_and_install` now passes `--no-same-owner` and `install_over` asserts `root:wheel`, but a
flag only helps future updates — so `self_update::repair_installed_ownership` and
`remote_shell::ensure_job_installed` re-assert both on every check-in, and the latter also
bootstraps the job whenever launchd has not got it. That is what makes a host that has *already*
self-updated into the broken state heal itself rather than needing a reinstall.

**The third repair is the quarantine flag, and it is the one with a deadline.** A release
downloaded through a browser carries `com.apple.quarantine` on every file in the archive, and BSD
`install` copies the attribute with the bytes. install.sh stripped it from the two binaries —
Gatekeeper refuses to run a quarantined executable — and from nothing else, on the reasoning that
nothing executes a plist. macOS 26 agreed and merely linted it; **macOS 27's launchd refuses to load
a quarantined plist** (`Could not import service ... error = 155: Refusing to execute/trust
quarantined program/file`, visible only in the unified log), so the first Mac to take that upgrade
came back with no check-in daemon and no menu bar agent, and nothing to report either absence. The
LaunchDaemon plist is the exposed file: install.sh keeps it across reinstalls to preserve the
check-in minute, and `checkin_schedule`'s rewrite is an in-place `fs::write`, which keeps existing
attributes — so a flag from the first install survived every later one. install.sh now clears all
four files, and `self_update::repair_quarantine_flags` clears them on every check-in; but the
repair runs inside the daemon that the flag stops from loading, so it only reaches a host that
takes this agent release *before* the OS upgrade. After it, the fix is by hand, as root:
`xattr -d com.apple.quarantine` on the plists, then `launchctl bootstrap` for `system/` and for
`gui/<uid>/`. `sfltool dumpbtm` is a false lead here — it shows the developer group as disabled,
which is the Login Items toggle and not what launchd is refusing on.


**Nothing is shown on the Mac while a shell session runs**, deliberately. The menu bar reports a
*screen* session, because somebody's screen is being watched; a root shell is not a session inside
anyone's desktop, the other two agents announce nothing either, and a notice the per-user process
raised it could not reliably clear — the session runs in a different process, on a socket that one
cannot see.


**Both TCC permissions fail silently, which is why they are checked before consent is asked.**
`CGEventPost` without Accessibility is dropped with no error and no return code — the session shows
the screen perfectly and ignores the mouse. ScreenCaptureKit without Screen Recording produces
either nothing or a desktop with every window missing. So `describe_restrictions` checks both up
front and the consent dialog lists whatever will not work, rather than leaving it to be discovered
mid-call.


**A paste is typed as characters, where a keystroke is sent as a position, and both are right.**
`ViewerInput::Key` carries a physical key (`virtual_key_for_hid`) so the host's layout decides the
character, which is what somebody typing means. A paste means text, and the same positions type
different text on a French host, so `TypeText` posts one key event per character carrying
`CGEventKeyboardSetUnicodeString` (`input_injection::keys_for_text` / `type_key`): a surrogate pair
stays in one event, `\n` and `\t` go as the real Return and Tab because applications act on those as
keys, and `\r` is dropped so a CRLF is one Return. Each event has no modifier flags, and a
`Queued::Release` goes ahead of the paste's keys, since a Command still held from the viewer would
turn the paste into shortcuts — queued rather than done on arrival, so a ⌘ meant for a C still
waiting behind an earlier paste is not let go before the C. The session loop types it `TYPED_KEYS_PER_PASS` keys at a time rather than in one go,
because the same loop sends the frames and a 4000-character paste would freeze the picture for as
long as it took. Keys and clicks that arrive while a paste is still being typed join the same queue
(`remote_control::Queued`) rather than being applied at once, or an Enter pressed after a paste
would submit the field before the paste finished. The queue dies with the session and is cleared on
a display switch.

**The support chat window is AppKit, so it lives on the main thread and the session reaches it the
way it reaches the menu bar.** `chat_window` keeps its state in a thread-local like
`progress_window`, and every call `remote_control` makes into it is a `dispatch` onto the main queue.
The user's replies come back on a channel `run_session` hands to `begin_session`; the loop drains it
each pass and sends a `ChatMessage`, because the session socket has one owner. The window opens on
the administrator's first message with `orderFrontRegardless`, so it does not take the keyboard
from whatever the user is typing into. It floats above other apps, and closing it only hides it:
`setReleasedWhenClosed(false)`, without which AppKit would free a window the thread-local still
holds. "Chat with support" in the menu bar popup's remote-session block is the user's own way in,
and exists exactly as long as that block does. `end_session` sits beside `report_remote_session(None)`
in the session thread's cleanup, so every way out of a session takes the window with it.
Screen sessions only: a root shell has no desktop to put a window on.


## Code signing, TCC, and why a grant outlives a release

**The signature in `publish-release.sh` is load-bearing, and `cargo build` alone is not enough.**
The linker signs an arm64 slice as "linker-signed" — no designated requirement — and signs an
x86_64 slice not at all, and TCC accepts neither as an identity. What that looks like is not an
error: System Settings shows the binary added and switched on under both Screen Recording and
Accessibility, and the process still fails both checks, however many times the rows are removed and
re-added, restarted or not. 0.6.0 shipped that way; the tell was the system `TCC.db` holding a
`csreq` naming two cdhashes that matched neither slice of the installed file.


**One certificate signs every build, and that is what makes a grant outlive a release.** TCC
records a binary's designated requirement when somebody grants Screen Recording or Accessibility
and re-checks the running process against it on every access. An *ad-hoc* signature's requirement is
`cdhash H"..."` per slice — a hash of that exact build — so it satisfied the grant it was given and
nothing afterwards: `self_update` replaces the binary unattended, so **every release used to orphan
both permissions across the whole fleet**, with System Settings still showing the agent switched on.
So `packaging/create-signing-identity.sh` mints one long-lived self-signed code-signing certificate
(`Kintsugi Agent Signing`) and `release-macos` signs every published build with it — so the
requirement is `identifier "kintsugi-agent" and certificate leaf = H"..."`, which every future
build satisfies. Four things follow.

- **The key lives in the repository's Actions secrets and nowhere else.** The release job is the
  only thing that builds the binary a host installs and self-updates to, so it is the only thing
  that needs to sign; a copy on somebody's laptop would be a second copy of a fleet credential for
  no gain, and a *second identity* there would be worse than none — a host hand-installed from a
  locally signed build and then self-updating from a differently-signed release loses its grants
  anyway, for a reason neither log explains. So the setup script pushes the PKCS#12 straight into
  `MACOS_SIGNING_CERTIFICATE_P12` / `_PASSWORD` and keeps nothing, `release-macos` **fails** when
  those are missing rather than quietly signing ad hoc, and `publish-release.sh` run by hand signs
  ad hoc and says so — what that produces is a package for one server, not the fleet's release, and
  a human is reading the warning. There is no backup of the key: losing it costs the fleet another
  re-grant, which is cheaper than a copy of it existing somewhere.
- **Signing asserts what it produced.** `publish-release.sh` refuses to publish a package whose
  requirement carries a `cdhash` clause, in the same spirit as the `lipo -archs` and
  not-dynamically-linked assertions elsewhere — a signature that quietly came out cdhash-only is a
  fleet-wide grant wipe that no log names. It asserts the *absence* of `cdhash` rather than any
  particular wording, because a self-signed leaf reads `certificate leaf = H"..."` and an
  Apple-anchored one says more, and betting on a spelling would fail a release over a good
  signature. The release job checks its own end too: an imported certificate with no trust behind
  it is *quiet* — `security import` reports "1 identity imported" and `find-identity -v` then finds
  0 valid ones — so it asserts the listing and then signs a throwaway file, because an identity
  `find-identity` lists can still be one `codesign` refuses. `install.sh` says the same thing about
  a packaged binary it is handed, as a diagnostic: there is nothing an installer can do about it.
- **Nothing on a managed Mac needs the certificate.** Validating a signature is not trusting its
  signer, and the requirement only compares the leaf's hash; only the thing that *signs* needs the
  private key and the `add-trusted-cert` line (without which `codesign` refuses the identity with
  `CSSMERR_TP_NOT_TRUSTED`) — which is the release job, for the length of one run, in a keychain it
  creates and throws away. A locally built agent is therefore ad-hoc signed and its grants last
  until the next `cargo build`; `install.sh` says so rather than leaving it to be discovered.
- **Moving to it costs one final re-grant per Mac**, since the requirement changed — both rows
  removed and re-added, and the per-user process relaunched
  (`launchctl kickstart -k gui/$(id -u)/au.com.sharpblue.kintsugiagent-ui`), because a process that
  was denied stays denied until it reconnects to WindowServer. After that a release should cost
  nothing. TCC keys its row on the path as well as the requirement, so it is the installed
  `/usr/local/bin/kintsugi-agent` that keeps its grants; a binary run out of `target/release` is a
  different row and asks again however it was signed.


**MDM pre-approval is now fillable and still unverified.**
`packaging/kintsugi-remote-control.mobileconfig.example` needs a `CodeRequirement` matched against
the binary's signature, and the stable requirement above is exactly what it was waiting on. What is
not established is that a PPPC profile honours a requirement naming a *self-signed* leaf — Apple's
guidance assumes a Developer ID, and nobody has tried this through MDM here, so verify it on one
enrolled Mac rather than deploying it fleet-wide (the file says so at length, including how far back
`kTCCServiceScreenCapture` is grantable at all). Until then both permissions need a human at each
Mac — once, rather than once per release — and Accessibility specifically **cannot be granted from
its prompt at all**: macOS only offers to open System Settings, where someone then has to find the
binary in a list (`/usr` is hidden in the file picker; ⌘⇧G and type `/usr/local/bin`).

## Device health

`health.rs` reads the unified log's "Previous shutdown cause" line (`/usr/bin/log show`) and the kernel
panic reports in `/Library/Logs/DiagnosticReports`, and reports them to `/api/host-health-events` — see
"Device health" in `src/CLAUDE.md`. Hardware comes from panic reports that name a part, the internal
disk's S.M.A.R.T. status and the battery condition (`system_profiler`), the last two reported when they
appear and every 7 days (state in `health-reported.conditions`); corrected errors are not exposed. Only
cause codes `0`, `3` and negative ones are reported (Apple does not document the codes). The unified log
keeps days, not months, so the first report may reach back less than 30 days. The module's logic is tested
without a Mac; the `log` call itself only runs on one, so CI's macOS runner is what compiles it.
Needs the `time` crate's `parsing` feature.

## Log collection

`log_collection.rs` answers an administrator's "collect this Mac's log" request. On every root-daemon
check-in, right after the health report, it does one `GET /api/log-collection-requests` (the server
consumes the request as it answers); with nothing pending that is all. With one, it reads
`/usr/bin/log show --style ndjson --start <t> --end <t>` **backwards in windows** (predicate: `error`/`fault`,
plus `default`/`info` for "Everything", which also passes `--info`; never debug) and adds the kernel panic reports in `/Library/Logs/DiagnosticReports` newer
than the period (one Critical entry each, file name plus the first ~1000 characters), then POSTs gzipped
JSON to `/api/log-collection-results` (`serialNumber`, `collectionId`; `Content-Type: application/gzip`).
If the log cannot be read it POSTs `/api/log-collection-failures` with one plain sentence.
Severity: fault = Critical, error = Error, default/info = Info; the unified log has no warning level, so
"Warning" is never produced.

- **Why backwards.** `log show --last Nd` streams oldest first, and the newest-20,000 cut can only be made when
  the stream ends. Timed on a real Mac, "Everything" for an hour is about 700,000 lines in seconds and errors
  for a day about 700,000 in 25 s, so a week of "Everything" or a month of errors needed 10 to 20 minutes and
  failed every time. Now `read_backwards` reads the newest hour (`log_time` writes the `--start/--end` values
  as `YYYY-MM-DD HH:MM:SS+0000`, UTC), then the hour before it, and stops at 20,000 entries, at the start of
  the period or when the time is up. A quiet window (fewer than 1,000 entries) doubles the next one, up to a
  day, so a month on a quiet Mac is a few dozen runs, not 720. If time runs out after at least one window,
  what was read is sent with `truncatedBefore` set; only a first window that cannot finish is a failure.
- **Caps:** newest 20,000 entries and a gzip body of at most 5 MiB; the oldest are dropped first and
  `truncatedBefore` is the time of the oldest entry kept. Messages are cut at 2000 characters, sources
  at 120.
- **Best-effort:** never fails a check-in, every error is only logged. Reading has a hard 5 minute budget;
  then the `log` process is killed and what was read is sent (see above). Not even the newest hour finishing
  sends a failure ("Reading the log took longer than 5 minutes."). A log that was read but did not reach the
  server (the upload is its own 120 s timeout, not the daemon's 15 s) is also reported as a failure, in one
  plain sentence with no URL, so the page does not wait out its 30-minute general error. A claimed request
  that could not be answered is not retried; the administrator asks again.
- **Read-only:** runs only `/usr/bin/log show` and reads panic report text (regular files, no links, no pipes).
- **Latency:** the check-in is hourly, so a request is answered up to an hour after it is raised, and a
  long request can use the whole 5 minute budget (so that check-in is long).
- **History:** the persistent log keeps a limited history (days on most Macs), so a long period may
  return less than asked for.
- **Real-Mac coverage.** The parsing, severity, caps, gzip and window logic is tested without a Mac (isolated
  stub crate, as for `health.rs`). The real `log show` and its ndjson field names (`timestamp`,
  `messageType`, `processImagePath`, `subsystem`, `eventMessage`) are exercised by the `real_macos` tests,
  which ran on CI's macOS runner and passed (344 tests on this PR's last CI run). The `--start/--end`
  window arguments, `--info` and a week of "Everything" are new and covered by `real_macos` tests that have
  not run on a Mac yet: the first CI run on this change is their first run.

**Real-machine tests.** `log_collection::real_macos` and `health::real_macos` run the real `/usr/bin/log` and `/usr/sbin/system_profiler` and check that the reader understands what they print. They are `cfg(target_os = "macos")`, so in practice they run only on CI's macOS runner (nobody needs a Mac to get them). A fresh runner has little to say about faults, so they check the *format* (fields, timestamps, the system_profiler type names), not detection of failures; a failure there means Apple's output differs from what the parsers expect.

## Security agent health

`security_agents.rs` is the shared core (the same file in all three agents; read its header). `security_probe.rs`
is the macOS half: a read-only look through `launchctl print system/<job>`, `ps -axco comm`, file checks and
`falconctl stats`. It runs in the root daemon's check-in, about once an hour (cached for 55 minutes), on any
check-in (a requested one included, as on Windows and Linux), and never fails the check-in.

**Falcon on macOS is partly confirmed.** Read on a real Falcon 8.11 Mac: the sensor is a system extension
(`com.crowdstrike.falcon.Agent`), the launchd system job is `X9E956P446.com.crowdstrike.falcon.Agent`, the process is
`com.crowdstrike.falcon.Agent`, `/Applications/Falcon.app` exists and `/Library/CS` does not (it is kept for older
sensors). **Still UNCONFIRMED**, not read on a real sensor: the `falconctl` paths, the commands `falconctl stats` and
`falconctl stats agent_info`, and the `key: value` names parsed from them (version, agent id, sensor operational, cloud
connection state, RFM state). Those carry an `UNCONFIRMED` comment. The fixtures in `tests/fixtures/security/` are
SYNTHETIC. A wrong guess costs a null field, never a wrong status. The customer id (CID) is never read and is redacted
from all output.

**Running.** The job running, the process found, or `falconctl stats` saying "Sensor operational: true" is running. A
job that is stopped is stopped. Files on disk with no job, no process and no word from `falconctl` is *unknown* (as on
Linux), never stopped: the names can drift between sensor versions, and a wrong "Stopped" shows red on every Mac.

To capture real fixtures, on a Mac with Falcon, as root (it writes no log file and changes nothing):

```
sudo /usr/local/bin/kintsugi-agent --diagnose-security-agents
```

Replace the agent id in the output, keep the rest, and also save `sudo launchctl print system/X9E956P446.com.crowdstrike.falcon.Agent`
and `sudo falconctl stats`. Then fix the candidates and the synthetic fixtures to match, and drop the `UNCONFIRMED`
comments for what was seen. Also run it on a Mac without Falcon: it must say missing.

## Installing a missing security agent (CrowdStrike Falcon, switched off by default)

`install_security_agent.rs` is the platform-neutral core (the same file in all three agents, check with `cmp`).
`security_install.rs` is the macOS half: facts (`sw_vers`, `uname -m` and `hw.optional.arm64`), free disk of the
volume holding the state directory (`statvfs`), the MDM check, the download folder and running the installer. The
root daemon runs one pass after the security agent report (same gate: hourly or boot firing, never a request).

- **Switch.** Only when the PR 7 check says `crowdstrike_falcon` is `missing` **and** the file
  `security-agent-install-enabled` exists in `/Library/Application Support/kintsugi-agent/` (an administrator creates
  it, per Mac; default off). Stopped, degraded and unknown send nothing.
- **MDM check (before `claim`).** `profiles -P -o stdout-xml` is read as text (`parse_mdm_profiles`, never executed).
  Both a system extension approval and a Full Disk Access (`SystemPolicyAllFiles`) entry for a bundle id starting
  `com.crowdstrike.falcon` must be there, else `prechecks_failed` / `mdm_profile_missing`. The core has no hook for
  this, so `MacHttp::post` does it when the core is about to send `claim` and stops the core. Unreadable profiles:
  nothing sent, nothing installed.
- **Install.** Download to a new 0600 file in `security-install/` (0700, root-owned, checked), SHA-256 checked by the
  core, then `/usr/sbin/installer -pkg <file> -target /`, then `falconctl license <CID> [<token>]` (the only place the
  secrets are an argument), then `falconctl stats` (exit 0 = installed). Output goes through the core's scrub. The file
  is deleted after the run. "In a call" has no detection here, so `busy` is always false. No restart is ever requested.
- **Diagnose.** `sudo kintsugi-agent --diagnose-security-install`: offline, read-only.

**NOT verified:** this code has never been compiled (the crate needs macOS; objc2), never run on a Mac, never seen a
real MDM profile or a real Falcon. The profile payload shapes, the `profiles` output and `falconctl license/stats`
are from memory. Only the pure parts (core, profile parsing, argument building, support rule) were tested, in a
scratch crate on Linux (26 tests).
- **Signature.** After the SHA-256 and before `installer` runs, `pkgutil --check-signature` must exit 0 with a `Status: signed...` line and the first certificate exactly `Developer ID Installer: CrowdStrike, Inc. (X9E956P446)`, else `failed` / `signature_invalid`. The server also accepts only CrowdStrike's own API hosts. Not compiled or run on a Mac; the `pkgutil` output shape is from memory (the pure parser is tested).


## Browser updates for known-exploited vulnerabilities (Chrome and Edge)

`browser_updates.rs` is the platform-neutral core and is **byte for byte the Windows agent's file** (do not edit it here;
its Windows-only bits, such as `UPDATER_ARGS`, sit unused behind `#[allow(dead_code)]` on the `mod` line). The server
contract, the version compare, `decide`, the relaunch cycle and `--diagnose-browsers`'s wording are explained in its header
and in "Browser updates" in the Windows `CLAUDE.md`. macOS's halves:

- `browser_probe.rs` (pure and tested, no objc2): finds `/Applications/<Name>.app` and `<home>/Applications/<Name>.app`;
  the disk version is `CFBundleShortVersionString` (read with `plutil`, as the inventory does). A bundle in `/Applications`
  owned by an ordinary account counts as that person's install. **The running version** comes from `ps` paths: helpers sit
  under `<Name> Framework.framework/Versions/<version>/`. A path that cannot be read is "not old".
- **The updater is the browser's own, never an installer we fetch.** Chrome: GoogleUpdater (`.../Google/GoogleUpdater/<version>/
  GoogleUpdater.app/...`, `--wake`, plus `--system` for the machine copy) or Keystone (`GoogleSoftwareUpdateAgent -runMode
  ifneeded`), under `/Library` or `<home>/Library`. Edge: Microsoft AutoUpdate's `msupdate --install --apps EDGE01`
  (machine-wide only). A root-run updater must be owned by root and not writable by anyone else (group write is accepted only when the group is gid 0, `wheel`: Microsoft AutoUpdate ships as `root:wheel 775`; `browser_probe::only_root_can_write`). **Who runs it:** Chrome's
  machine updater as root; any per-user one as that person (`launchctl asuser <uid> sudo -u #<uid> -H ...`), never root
  against a home folder; Edge's always in a signed-in person's session (the console user for a machine install). It waits
  (logged) when there is nobody to run it as. Once per updater per 55 minutes (`browser-updates.json`), at most 10 minutes
  per run (`upgrade::run_bounded`).
- `browser_service.rs` (root daemon): after the security agent report in `register_and_report`, with the same gates (identity,
  nothing served, nothing waiting), `run` fetches `POST /api/browser-updates` and runs the pass. Fail open. `answer` serves
  `RequestKind::BrowserPrompt`. The state file is made `0644` so the tray can see whether a cycle is open.
- `browser_prompt.rs` (per-user process): polls every minute, only when `browser-relaunch-enabled` exists **and** a cycle is
  open, shows the reminder, final warning and countdown as ordinary `popup::choose` cards, and does the relaunch itself:
  AppleScript `quit` by bundle id, wait 30 seconds, `open -a <bundle> --args --restore-last-session`. Only the person's own
  processes; nothing is killed; a browser that does not quit is left running. The words say the browser closes and reopens
  and the tabs are restored. The reminder offers "Tonight", "In 1 hour" and "Relaunch now" (four pills do not fit).
- **A poll must not cost a check-in.** Every daemon run is a check-in, so `run_daemon` answers a queue that holds only browser
  polls (`queue::only_browser_prompts`) and returns before anything else. Those requests are not logged.
- **Off unless `browser-relaunch-enabled` exists** in `/Library/Application Support/kintsugi-agent/`. Off means no cycle and
  no deadline; the updater still runs.
- `kintsugi-agent --diagnose-browsers [fixed-version]` (for example `999.0.0.0`) prints each install, its disk and running
  versions, the updater and the exact command that would run, and the decision. Read-only: no log, nothing started or closed.
  (The core's own "start ... /ua" line is the Windows wording; the macOS command is in the last section of the output.)

**UNCONFIRMED: nothing here has run on a Mac, and the crate was not compiled.** The pure logic (probe, cards, schedule) was
tested in a scratch crate with stubs; the real crate cannot build on Linux (objc2). Believed and not seen: the updater paths and
arguments above, `msupdate`'s need for a user session, the Edge application id, and that helpers keep reporting their
original `Versions/<old>` path after the bundle was replaced on disk (if the kernel reports the new path, a pending relaunch
is simply not detected: safe, but silent). The quit may raise a one-time Automation (TCC) prompt. Run `--diagnose-browsers`
on a Mac with Chrome and Edge, then fix the candidates.

## Wi-Fi (`wifi.rs`, 0.42)

Wi-Fi networks from the admin UI's Wi-Fi screen (IP-1266, this half IP-1269), replacing the NinjaOne `mac/wifi-profile.sh`.
What the three agents share (checking, `wifi.json`, the two kinds of removal, the states) is in `clients/CLAUDE.md`,
"Wi-Fi networks: what the three agents share"; the part of `wifi.rs` above `// ---- macOS ----` is the Windows file's, byte
for byte. `wifi::run` is called from the root daemon's `register_and_report`, inside the timer-only gate (nothing served,
nothing pending), with an identity, before `upgrade::act_on_assigned`. State is `wifi.json` beside `self-service.json`,
root, mode 0600 (`prepare_state_file` makes it so before the shared `save_to` writes it).

- **`networksetup`, not a profile.** A `com.apple.wifi.managed` profile is the better answer and the one to move to once
  Macs are under MDM, but there is none today, and `profiles install` from the command line needs a person to approve it in
  System Settings: fatal for an unattended root daemon. `networksetup` writes the system preferred list and the passphrase
  into the System keychain, so every user gets the network. Every call is `Command::new` with an argument list and an
  absolute path, never a shell.
- **`networksetup` exits 0 on failure.** `networksetup()` fails on a non-zero exit or any `** Error` line. The Wi-Fi device
  is the `Device:` after `Hardware Port: Wi-Fi` (or `AirPort`), else the first device that answers `-getairportpower` with
  `Wi-Fi Power (<dev>)` and no error. No device is `NotApplicable`, "no Wi-Fi interface".
- **The write**: delete the old System keychain item (`-a` and `-s` shapes, "not found" ignored, so a rotated passphrase
  cannot be shadowed by a stale item), then `-addpreferredwirelessnetworkatindex <dev> <ssid> 0 <keyword> <passphrase>`, then
  check the SSID is in the preferred list. The entry is **not** removed first: removing the network the Mac is joined to
  drops the connection, and adding in place replaces it.
- **Keywords, first accepted wins**: `Wpa2Personal` `WPA2`; `Wpa2Wpa3Personal` `WPA2/WPA3` then `WPA2` (the detail says
  which landed); `Wpa3Personal` `WPA3` only. A refusal of a WPA3-only network is `Failed`, "this Mac's networksetup cannot
  add a WPA3-only network; that needs MDM. Use WPA2/WPA3-Personal", not a quiet WPA2 entry that would never join it.
- **The passphrase is on `networksetup`'s argv** for as long as the call runs, visible to any local `ps`, and there is no
  stdin form. It is a `shortcut:` (comment on `write_network`) that goes when Macs are under MDM. It appears in no file, no
  log line and no report: every detail and log line goes through `redact`.
- **Private Wi-Fi Address (MAC randomisation) cannot be set without MDM.** `networksetup` has no switch for it, so a Mac
  keeps whatever the person chose for each network. The Windows agent turns randomisation off because the office usage
  tracker matches laptops by MAC address (IP-1236); on a Mac that has to wait for the profile.
- **`hidden` needs nothing**: macOS sends directed probes for remembered networks, so a non-broadcasting SSID in the list is
  found like any other.
- **Joined** is read once per run: `ipconfig getsummary <dev>` (`SSID : <value>`), and if that has no SSID or says
  `<redacted>`, `wdutil info` (root only). The log says which answered. Neither giving a value is `joined: null`, and then
  `ever_joined` never becomes true, so what a network replaces is never removed on that Mac, which is the safe direction;
  the detail says "this Mac does not show which network it is on, so the networks this one replaces are kept". **On macOS
  27.3 neither source shows it**: `ipconfig getsummary` prints `SSID : <redacted>` and `wdutil info` is redacted too, so a
  Mac there reports `joined: null` and never removes what a network replaces (the Wi-Fi screen shows "can't tell" for it).
  `system_profiler` redacts the name as well and scutil's AirPort key has an empty `SSID_STR`. Which source answers on an
  older macOS: not yet known; the live test (below) prints it.
- **Removal**: `-removepreferredwirelessnetwork <dev> <ssid>` by the name as stored (matched ignoring case), then both
  keychain shapes. Already gone counts as removed. The list is read once before the writes (a list that cannot be read counts
  as "has it", so a failed read never causes a rewrite) and again before the removals.
- **The live test** is `#[ignore]`, `live_wifi_preferred_round_trip`: it adds a made-up `Kintsugi Test 1266`, adds it again
  (one entry still), tries WPA2/WPA3, removes it, and asserts the Mac's other preferred networks are as they were. It needs
  root: build as yourself with `cargo test --locked --no-run`, then `sudo <test binary> live_wifi --ignored --nocapture`.
