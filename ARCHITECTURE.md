# Architecture: the flows

This file is the *shape* of the system — who talks to whom, in what order, and where a step can
stop. The **reasoning** behind each decision lives in the `CLAUDE.md` beside the code
(`src/`, `web/`, `clients/`, `nginx/`, and each agent's own), and this file names those rather than
restating them. Where a diagram and a `CLAUDE.md` disagree, the `CLAUDE.md` is the one that has
been kept current by the people editing that code.

Six flows are drawn: an agent **enrolling**, an agent **checking in**, an agent **patching**, and
on the server side **client updates**, **script creation and approval**, and **vulnerability
management**. Remote control, the Vanta sync, the asset register and audit shipping are out of scope
here; see `src/CLAUDE.md` and `clients/CLAUDE.md`.

## The participants

| | |
|---|---|
| **Agent (per-user)** | Menu-bar / tray process. Decides *when* to patch, shows the dialogs. On macOS it holds the fleet identity; on Windows and Linux it holds none and makes no network call. |
| **Agent (root)** | LaunchDaemon (macOS), Windows service, systemd oneshot (Linux). Enrols, checks in, and runs whatever needs privilege. |
| **nginx** | Terminates TLS, verifies the agent's client certificate against the fleet CA, and forwards the verified CN as `X-Agent-Cert-Cn`. Also serves the compiled Flutter bundle. |
| **API** | ASP.NET Core 10, Clean Architecture, MediatR handlers. |
| **Coordinator + background service** | In-memory, one run at a time. Every long server-side job is started by a `POST` and watched by polling a `*-status` route. |
| **Admin UI** | Flutter web, served as static files by nginx. It polls; nothing is pushed to it. |

**Every agent arrow in this file goes through nginx, and that is the authentication.** nginx
requires a client certificate on an *exact-match* regex —
`^/api/(host|applications|patching-policy|upgrade-paths|patch-results|os-patch-results|host-removed)$`
— and `[RequireAgentIdentity]` then compares the forwarded CN against the `serialNumber` in the
request body, so a valid certificate cannot report data for another host. A route missing from that
regex is certless, and nothing in the C# will say so. See the root `CLAUDE.md` and `nginx/CLAUDE.md`.

---

## 1. Enrolment: the one route with no certificate

```mermaid
sequenceDiagram
    autonumber
    participant Root as Agent - root
    participant Nginx as nginx
    participant Api as API
    participant Ca as CaService + ArtifactSigningService

    Note over Root: First run. No identity on disk.
    Root->>Root: generate a keypair and a CSR
    Root->>Nginx: POST /api/host/enroll {serialNumber, csrPem, enrollmentToken}
    Note over Nginx: Outside the client-cert regex, deliberately —<br/>an unenrolled agent has no certificate yet.
    Nginx->>Api: forward
    Api->>Api: constant-time compare of the enrollment token
    alt token does not match
        Api-->>Root: 403 ForbiddenException — nothing is minted
    else token matches
        Api->>Ca: issue a certificate from the CSR, CN = serialNumber
        Ca-->>Api: cert PEM, fleet CA PEM, artifact-signing public key PEM
        Api-->>Root: EnrollAgentResult
        Root->>Root: persist the identity and pin the signing public key
    end
```

Two key hierarchies, kept apart on purpose: `CaService` mints *identities*,
`ArtifactSigningService` signs *content*. The pinned signing key is the only key an agent will ever
verify a script against — which is why an imported approval is re-signed locally rather than
relayed (flow 5c). The serial number **is** the identity: Windows and Linux screen it against a
placeholder list and refuse to enrol rather than invent one. See `src/CLAUDE.md` and
`clients/CLAUDE.md`.

---

## 2. Check-in

Drawn in the macOS shape, which is the only one with two processes and a queue between them. The
platform deltas are tabled below the diagram.

```mermaid
sequenceDiagram
    autonumber
    participant Launchd as launchd
    participant Root as Agent - root daemon
    participant Nginx as nginx
    participant Api as API
    participant Queue as Queue dir

    Launchd->>Root: at boot, hourly at this host's assigned minute, or on WatchPaths
    Root->>Root: repair binary ownership, ensure the remote-shell job
    Root->>Root: checkin_schedule::load_or_assign

    Root->>Root: collect hostname, serial, OS, IP, pending OS updates
    Root->>Nginx: POST /api/host (client cert)
    Nginx->>Api: forward + X-Agent-Cert-Cn
    Api->>Api: RequireAgentIdentity — CN must equal body serialNumber
    Api-->>Root: RegisterHostResponse {removalRequested, suggestedCheckInMinute}

    alt removalRequested
        Root->>Root: self_removal — tear down the jobs
        Root->>Nginx: POST /api/host-removed
        Nginx->>Api: forward
        Api->>Api: hard-delete the soft-deleted row
        Note over Root: Returns here. The plist is gone,<br/>so the schedule is NOT rewritten.
    else normal check-in
        Root->>Root: scan installed applications (bundles, Homebrew, App Store by receipt)
        Root->>Nginx: POST /api/applications {serialNumber, applications}
        Nginx->>Api: forward
        Api->>Api: delete and recreate this host's installed_applications rows
        Api->>Api: seed or update upgrade_paths for recognized package managers
        Api-->>Root: 200

        Root->>Queue: process_queue — drain requests left by the per-user process
        Note over Root,Queue: OS updates, AI-researched rows and App Store rows.<br/>Each request is re-fetched from the server, never trusted.

        Root->>Nginx: GET /api/agent-packages/macos/latest
        Nginx->>Api: forward
        Api-->>Root: version + signed sha256
        Note over Root: self_update — only after everything above succeeded. See flow 4.
    end

    Root->>Root: checkin_schedule::apply(suggested minute or its own)
    Note over Root: The last thing on EVERY exit path, including failure —<br/>the packaged plist carries no schedule until this writes one.
```

Four things that are easy to draw wrong and are load-bearing:

- `suggestedCheckInMinute` comes **back from the server**, which is how check-in load is spread
  across the hour. The agent adopts it.
- `checkin_schedule::apply` runs on the failure path too. A first run that failed used to return
  early and leave the host with nothing to retry it until a reboot.
- `self_update` runs **last**, and only after registration and inventory succeeded.
- The row a `removalRequested` host confirms is soft-deleted, not gone. An agent that cannot
  authenticate can neither learn it should uninstall nor confirm, so the row lingers holding its
  hostname and serial in unique indexes — see `ReclaimHostnameAsync` in `src/CLAUDE.md`.

### What differs per platform

| | macOS | Windows | Linux |
|---|---|---|---|
| Who checks in | root LaunchDaemon, re-invoked by launchd | resident service | systemd oneshot on a `.timer` |
| Who holds the identity | the **per-user** process has it too | root only | root only |
| Patching policy | the per-user process fetches it (`policy::load_or_fetch`) | root fetches on every check-in, writes `policy.json` `0644`; per-user only `load_cached`s | same as Windows |
| Nobody logged in | nothing patches | shell reachable, nothing patches | **the root service patches unattended** when the per-user heartbeat is stale |
| Inventory | bundles + Homebrew + App Store | uninstall registry (3 views) + winget + Chocolatey | Flatpak + Snap as applications; dpkg/rpm reported separately as `packages` |
| Extra OS facts | none — `sw_vers` already exact | `CurrentBuildNumber` + `UBR` | os-release `ID` + `VERSION_ID` |
| BitLocker key escrow (IP-1158) | none: FileVault is reported, never escrowed | after registering, when BitLocker is on or suspended: `POST /api/bitlocker-keys` with protector IDs, then once more with the passwords the answer's `needed` names | none: LUKS is reported, never escrowed |

The macOS per-user fetch is the deliberate exception, and only because that process holds an
identity. Reintroducing a per-user fetch on Windows or Linux reproduces the 0.5.0 bug where every
Linux host with a desktop 403'd once a minute while reporting healthy check-ins — see
`clients/CLAUDE.md`.

---

## 3. Patching

```mermaid
sequenceDiagram
    autonumber
    participant User as Logged-in user
    participant Agent as Agent - per-user
    participant Root as Agent - root
    participant Nginx as nginx
    participant Api as API

    Note over Agent: Poll tick. is_due compares wall clock<br/>against a persisted absolute epoch.
    Agent->>Nginx: GET /api/upgrade-paths?serialNumber=...
    Nginx->>Api: forward + X-Agent-Cert-Cn
    Api->>Api: resolve each row by (application, platform bucket)
    Api-->>Agent: UpgradeStatusDto[] — script, signature, method, packageManager
    Agent->>Agent: is_patchable — updateAvailable AND signature verifies<br/>against the pinned artifact-signing key
    Agent->>Agent: os_update::check_available

    Agent->>Agent: patch_shut_applications — every application nobody has open,<br/>patched now with no dialog (same per-application branch as below)

    alt nothing left but shut applications
        Agent->>Agent: register_completed, back to Idle
    else open applications, or an OS update
        Agent->>User: confirm dialog — Patch Now / Delay
        alt Delay clicked
            Agent->>Agent: register_delay — a fresh period from now
        else nobody answered
            Agent->>Agent: register_unanswered_prompt — charge the periods that elapsed,<br/>leave the cycle due now
        else Patch Now, or no delays left
            Note over Agent: The no-delays-left dialog IS the five-minute warning —<br/>whatever is left of it is served here.
            loop each patchable application
                alt upgrade::runs_as_root
                    Agent->>Root: queue a request naming the application
                    Root->>Nginx: GET /api/upgrade-paths (re-fetch, do not trust the request)
                    Nginx->>Api: forward
                    Api-->>Root: the row
                    Root->>Root: re-verify the signature, re-ask runs_as_root
                    Root->>Root: run script --appName --appId --update
                    alt succeeded
                        Root->>Nginx: POST /api/patch-results
                    else failed
                        Root->>Nginx: POST /api/patch-failures (tail-truncated to 4000 bytes)
                    end
                    Nginx->>Api: forward
                else runs as the logged-in user (Homebrew)
                    Agent->>Agent: patch_one — re-verify the signature, then run
                    alt succeeded
                        Agent->>Nginx: POST /api/patch-results
                    else failed
                        Agent->>Nginx: POST /api/patch-failures
                    end
                    Nginx->>Api: forward
                end
            end
            opt OS update available
                Note over Agent,Root: macOS only: the console user must be a volume owner, or nothing<br/>is attempted at all. See clients/macos-agent/CLAUDE.md.
                Agent->>Root: queue an OS-download request
                Root->>Root: softwareupdate -d -a (no authorization needed)
                Agent->>Agent: only now ask the console user for their password
                Agent->>Root: queue an OS-update request (+ credentials)
                Root->>Root: softwareupdate -i -a -R / Windows Update / apt, dnf, ...<br/>macOS: -R reboots from inside the call, so the branches below<br/>are only reached when it returns without restarting.
                alt installed, nothing pending
                    Root->>Nginx: POST /api/os-patch-results
                else failed
                    Root->>Nginx: POST /api/patch-failures (application "macOS")
                end
                Nginx->>Api: forward
            end
            Agent->>Agent: register_completed, back to Idle
        end
    end
```

- **Only what is open is asked about.** Applications nobody has open are patched before the
  dialog, and by a silent pass after every hourly check-in that never installs the OS update and
  never counts as the cycle; "could not tell" counts as open. Where each agent runs that pass, and
  why, is "Patching what nobody has open" in `clients/CLAUDE.md`.
- **The signature is verified twice on purpose.** `is_patchable` filters the work list;
  `patch_one` re-verifies immediately before executing. The one function that actually runs
  something is the one that must never skip the check.
- **Only the process that ran the script reports the result.** `runs_as_root` is the branch;
  reporting from both sides would record every root-run failure twice.
- **Only a real execution failure reaches `/api/patch-failures`.** No identity, no signed
  patchable path, the daemon's `runs_as_root` refusal, an unreachable server, an OS update that was
  never authorized — those are configuration problems, and a queue full of them hides the ones the
  AI can fix. An OS update that *ran* and failed is reported, under the application name `macOS`;
  `clients/CLAUDE.md` has why it reuses this route.
- A `PatchFailure` is **one row per (host, application)**, folded on repeat with a first-seen date
  and a count. `Platform` is resolved by the server, never sent by the agent.

Where a failure goes next is flow 5: the Failed Updates screen's fix panel appends the captured
output and the current script to the ordinary research prompt, and signing the repair resolves
every outstanding failure for that (application, platform).

### Forcing a run out of cycle

The Installed Applications screen's "Patch now" raises an instruction against the hosts the table
is filtered to, for an emergency nobody is willing to wait a patching interval for. It is the same
flow above with the confirm/delay step removed and the work list narrowed to one application —
everything else, the signature check included, is unchanged.

```mermaid
sequenceDiagram
    autonumber
    participant Admin as Administrator
    participant Web as Admin UI
    participant Api as API
    participant Agent as Agent - per-user
    participant Root as Agent - root

    Admin->>Web: Patch now, on a row, with the table filtered
    Web->>Web: resolve the filter to the hosts behind on *this* row
    Web->>Api: POST /api/admin/applications/forced-patch-runs<br/>{applicationName, platform, hostNames}
    Api->>Api: host names to host ids; one forced_patch_runs row each,<br/>expiring in 24h; renew rather than duplicate
    Api-->>Web: requested, notRequested[]

    Note over Agent: Its own poll, on its own clock. Nothing is pushed.
    Agent->>Api: GET /api/forced-patch-runs?serialNumber=...
    Api->>Api: hand over everything collectable AND stamp it collected
    Api-->>Agent: ForcedPatchRunDto[] — a name and a platform, no script
    Agent->>Agent: plan() — the ordinary work list, is_patchable and all
    Agent->>Agent: narrowed_to(names) — drop every other application,<br/>and the OS update with them
    Agent->>Admin: five-minute warning, with nothing to click
    Agent->>Root: the ordinary per-application patch path (above)
    Note over Agent: register_completed is NOT called —<br/>the scheduled cycle stays exactly as due as it was.
```

- **Nothing is pushed.** The latency is the agent's own poll: within a minute on a host somebody is
  logged in to (five on Linux — see `clients/CLAUDE.md`), within a minute on a Windows PC with nobody
  logged on (the service collects it and runs it with no warning — see the Windows `CLAUDE.md`), at
  the next hourly check-in on a Linux server with nobody on it, and never on a Mac until somebody
  logs in, because the macOS agent has no patching schedule outside the per-user process.
- **Reading consumes.** The server stamps a row collected as it answers, so an instruction is
  handed over exactly once; a row still collectable would start a fresh five-minute warning on
  every poll. The cost is that an agent that dies between collecting and patching has lost it.
- **It is an urgency override, not a trust override.** The instruction carries a name. The agent
  re-fetches its work list and re-verifies the script's signature, so a forced run cannot make an
  unsigned script runnable — and the screen disables the button on a row whose script is unsigned
  rather than letting the press look like it did something.

### Software titles: install, offer and remove

The Software screen (Applications ▸ Software) adds no flow of its own. A title rides this one: the
server appends an **action row** to the same `GET /api/upgrade-paths` work list the agent already
fetches, and Run now is a forced run by the title's name.

```mermaid
sequenceDiagram
    autonumber
    participant Admin as Administrator
    participant Api as API
    participant Root as Agent - root

    Admin->>Api: POST /api/admin/software {name, packageManager | platform, packageId, mode, secretNames}
    Api->>Api: sign the canonical action text (and, on PUT secrets/{name}, each secret value)
    Note over Root: hourly timer check-in only, never "Check In Now"
    Root->>Api: GET /api/upgrade-paths?serialNumber=...
    Api->>Api: upgrade rows, then one action row per title that applies<br/>and is not yet where its mode wants it
    Api-->>Root: ... + {action: Install | Uninstall, selfService, actionSignature,<br/>secrets[], updateAvailable: false, script, scriptSignature}
    Root->>Root: verify script, action and every secret signature
    Root->>Root: run script --install | --uninstall with KINTSUGI_SECRET_* in its environment
    Root->>Api: report success / failure, then upload inventory again
```

- **`updateAvailable: false` is what keeps old agents safe.** An agent that predates actions sees an
  app with nothing to patch and ignores the row.
- **Self-service rows are offered, not run.** The agent writes them to its tray's cache, and a user's
  pick goes through the ordinary `AppPatch` queue request.
- Why the id and the secret values are signed, why App Store titles are refused, why a Prohibited
  title drops the app's upgrade rows, and why `ManagedApplication` is not consulted: `src/CLAUDE.md`,
  "Software titles". The agents' side (timer-only pass, timeout, redaction): `clients/CLAUDE.md`.

---

### Printers: placed and kept on Windows PCs

The Printers screen adds a fetch of its own to the Windows agent's hourly check-in, after baselines and before the
software-title pass, so in one check-in a PC's printers are in place before any uninstall row runs.

```mermaid
sequenceDiagram
    autonumber
    participant Admin as Administrator
    participant Api as API
    participant Root as Agent - root (Windows)
    participant Tray as Agent - per-user (tray)

    Admin->>Api: POST /api/admin/printer-drivers (zip), stored as printer-drivers/<sha256>.zip
    Admin->>Api: POST /api/admin/printers {name, address, driver, settings, replaces, networks, hostNames, printDefaults}
    Api->>Api: sign the canonical printer text, and the print defaults on their own (networks and PCs are not signed)
    Note over Root: hourly timer check-in only, never Windows Server
    Root->>Api: GET /api/printers?serialNumber=...
    Api->>Api: PrinterAssignment.ServedTo: office network (when switched on,<br/>checking in from an office address), the printer's PC list, or installed here before
    Api-->>Root: {printers[...signature], defaultPrinter}
    Root->>Root: verify each signature and re-check each field's pattern
    Root->>Api: GET /api/agent-packages/printer-drivers/<sha256> (fleet certificate)
    Root->>Root: printers.ps1: install or adopt, re-point, switch driver, apply the print defaults,<br/>remove only queues it manages or a signed printer replaces
    Root->>Api: POST /api/printer-results {printerId, Installed | Failed, detail}
    Api->>Api: keep results only for printers served now; drop rows for the rest
    Note over Tray: at each sign-in
    Tray->>Tray: SetDefaultPrinterW(the default the service wrote to the state directory)
    Note over Tray: once a minute
    Tray->>Tray: fill an empty Fujifilm Secure Print User ID (HKCU) with the person's name
```

- **The report feeds the screen and the PIC gate.** `HostPrinterState` is what the Printers screen counts and what a
  Prohibited title with "Wait until the PC's printers are in place" reads before it serves its uninstall row.
- Why the printer is signed and who gets it is not, why "installed here before" keeps a visited office's printer on
  a laptop, and why a report is trusted only for printers served now: `src/CLAUDE.md`, "Printers". The agent's side
  (the script, what it may remove, the default printer): `clients/windows-agent/CLAUDE.md`.

---

## 4. Client updates: getting a new agent build onto the fleet

Two halves that meet at `agent_packages`. CI publishes to GitHub Releases and never touches the
server; the server **pulls**.

```mermaid
sequenceDiagram
    autonumber
    participant Ci as GitHub Actions
    participant Gh as GitHub Releases
    participant Ui as Admin UI
    participant Nginx as nginx
    participant Api as API
    participant Sign as ArtifactSigningService
    participant Store as Package storage
    participant Agent as Agent - root

    Note over Ci: A merge to main whose stamped agent version<br/>is not already released.
    Ci->>Ci: build per platform, notes from agent-release-notes.sh
    Ci->>Gh: tag and upload macos-agent-v0.5.0.tar.gz etc.

    Ui->>Api: POST /api/admin/clients/refresh (RequireAdminSession)
    Api->>Gh: list releases, latest per platform
    loop each platform not already published at that version
        Api->>Gh: download the archive
        Api->>Api: record the upstream sha256 as provenance
        Api->>Api: rewrite config.toml's api_base_url to this server
        Api->>Store: save the rewritten archive, compute its sha256
        Api->>Sign: sign that sha256
        Sign-->>Api: base64 DER ECDSA-SHA256 signature
        Api->>Api: publish the agent_packages row
    end
    Api-->>Ui: the whole Clients screen state, plus per-platform outcomes

    Note over Agent: Later, at the end of a check-in (flow 2).
    Agent->>Nginx: GET /api/agent-packages/{platform}/latest
    Nginx->>Api: forward
    Api-->>Agent: version, sha256, sha256Signature
    alt version differs from its own
        Agent->>Agent: verify the signed checksum against the pinned signing key
        Agent->>Nginx: GET /api/agent-packages/{platform}/download, presenting its client cert
        Note over Nginx: Outside the exact-match regex, so no cert is REQUIRED —<br/>but ssl_verify_client optional still verifies one that is offered.
        Nginx->>Api: forward + X-Agent-Cert-Verified: SUCCESS
        Note over Api: That header is the whole branch.<br/>SUCCESS returns the archive byte-for-byte.<br/>Anything else gets the enrollment token substituted<br/>into config.toml, which changes the bytes.
        Api-->>Agent: archive
        Agent->>Agent: hash the download, compare against the signed checksum
        Agent->>Agent: extract and install over the running binary
    end
```

- `/api/agent-packages` is anonymous **by design**: a self-updating agent has to see what is
  published before it can prove anything, and the signed checksum is the protection. The
  enrollment-token rewrite is why an anonymous download and an agent download are different bytes,
  and why only the agent's copy can match the signed hash.
- Replacing a running binary differs: macOS and Linux stage beside the target and rename over it;
  Windows renames the *old* image aside, copies in, and deletes the displaced copy at next service
  start, restoring the old one if the copy fails.
- `/api/admin/clients/windows/bootstrap-script` renders a live `AGENT_ENROLLMENT_TOKEN` into a
  silent installer, which is exactly why it sits under `/api/admin/` behind `[RequireAdminSession]`.
- An agent's version is stamped by CI from the commit (`.github/scripts/agent-version.sh`), into
  `Cargo.toml` and `Cargo.lock` both because CI passes `--locked` everywhere; no pull request edits
  it. See `clients/CLAUDE.md`.

---

## 5. Script creation, signing and approval

### 5a. Finding a script

```mermaid
sequenceDiagram
    autonumber
    participant Ui as Admin UI
    participant Api as API
    participant Coord as UpgradePathScanCoordinator
    participant Bg as UpgradePathScanBackgroundService
    participant Ai as AI provider
    participant Db as Database

    Ui->>Api: POST /api/upgrade-paths/scan (RequireAdminSession)
    Api->>Coord: TryRequestStart
    alt already running
        Coord-->>Api: false
        Api-->>Ui: already in progress
    else accepted
        Coord-->>Api: true, releases the semaphore
        Api-->>Ui: StartUpgradePathScanResult — accepted
        Bg->>Coord: WaitForSignalAsync returns
        Bg->>Db: PrepareUpgradePathScan — the work list
        loop each application without a Found row
            alt a recognized package manager owns it
                Bg->>Db: resolve the bucket's already-reviewed script<br/>(PackageManagerBucketScript), builder only if the bucket is empty
                Bg->>Bg: run that script's --update-version on the server
            else standalone application
                Bg->>Ai: one call — research and author the script
                Ai-->>Bg: script + notes
                Note over Bg: NOT run on the server — unreviewed.<br/>Its version is checked when a human signs it (5b).
            end
            Bg->>Db: upsert the upgrade_paths row, UNSIGNED
            Bg->>Coord: ReportItem
        end
    end
    loop while running
        Ui->>Api: GET /api/upgrade-paths/scan-status
        Api->>Coord: read the counters
        Api-->>Ui: total, completed, resolved, notFound, failed, skipped
    end
```

`POST` + poll a `*-status` route is the shape of **every** long server-side job here: the scan
above, `check-updates`, a single-row `refresh`, and the vulnerability run in flow 6. The UI polls
because the coordinators were built to be polled; there is no push channel. See `web/CLAUDE.md`.

An AI-researched row lives under an OS bucket (`macOS`, `Windows`, `Linux`); a package-manager row
lives under its manager's bucket (`pm:Homebrew`, `pm:winget`, ...), because what a `brew upgrade`
row depends on is the manager, not the OS. Every builder returns **byte-identical** content for
every application — the name and id arrive as `--appName`/`--appId` at runtime — which is what lets
one review cover every application a manager handles.

### 5b. Signing, and what a signature reaches

```mermaid
sequenceDiagram
    autonumber
    participant Human as Administrator
    participant Ui as Admin UI
    participant Api as API
    participant Sign as ArtifactSigningService
    participant Db as Database
    participant Gh as Approval repository

    Note over Human: A generated or hand-pasted script is UNSIGNED.<br/>No agent will run it. Generation never signs.
    opt hand-edited
        Ui->>Api: POST /api/upgrade-paths/save (RequireAdminSession)
        Api->>Db: store the script, drop any signature the bytes no longer match
    end

    Human->>Ui: read the script, press Sign Script
    Ui->>Api: POST /api/upgrade-paths/sign-script {applicationName, platform, scriptSha256, patchFailureId?}
    Note over Api: 409 unless SHA-256(stored script) == scriptSha256 — the bytes the reviewer was shown
    Api->>Sign: sign the script bytes
    Sign-->>Api: signature
    Api->>Db: store it on this row
    Api->>Db: propagate to every UNSIGNED sibling row holding the same bytes
    opt patchFailureId was supplied (the Failed Updates screen)
        Api->>Db: resolve every outstanding failure for that (application, platform) as ScriptRepaired
    end
    Api->>Db: SaveChangesAsync

    Note over Api,Gh: Only after the save. Every failure below is reported, never thrown —<br/>a GitHub outage must not stop a reviewed script patching the fleet it was reviewed for.
    Api->>Gh: does approved-scripts/{sha256}/metadata.json exist on the default branch?
    alt it exists
        Gh-->>Api: yes
        Api-->>Ui: AlreadyApproved — nothing written
    else new content
        Api->>Gh: open a pull request adding the script,<br/>metadata.json and signatures/{fingerprint}.json
        Gh-->>Api: pull request URL
        Api-->>Ui: the URL, shown beside the row
    end
```

- **The pull request is a record and a distribution channel, not a gate.** The signature is
  effective locally the moment it is saved — the human at the console reviewed it.
- **The default branch is the trust root, and nothing else is.** The signer's public key travels in
  the same repository as the script it vouches for, so verifying an entry proves it is internally
  consistent and *names* its signer, not that the signer was authorized. Branch protection on that
  branch is the only real control. The UI says so; keep it saying so.
- Layout is content-addressed because a package-manager script is byte-identical across every
  application that manager handles, so one review covers all of them; one signature file per signer
  means two servers approving the same bytes never conflict.

### 5c. Taking an approval from another server

```mermaid
sequenceDiagram
    autonumber
    participant Ui as Admin UI
    participant Api as API
    participant Gh as Approval repository
    participant Sign as ArtifactSigningService
    participant Db as Database

    Ui->>Api: POST /api/admin/upgrade-scripts/refresh
    Api->>Gh: read approved-scripts/** from the default branch
    loop each entry
        Api->>Api: verify the entry against the public key it carries
        alt this server already has a row on those exact bytes, unsigned
            Api->>Sign: re-sign the same bytes with the LOCAL key
            Sign-->>Api: signature
            Api->>Db: bless the row — automatic
        else content this server does not have
            Api-->>Ui: offer it for Adopt, with the signer's fingerprint beside it
        end
    end
    opt a human presses Adopt
        Ui->>Api: POST /api/admin/upgrade-scripts/adopt
        Api->>Api: refuse if the row already carries a signature (agents may be running it)
        Api->>Sign: sign locally
        Api->>Db: write the script and the local signature
    end
```

**A remote signature is never served to an agent.** Each agent pinned exactly one signing key at
enrolment — its own server's — so the importing server re-signs the same bytes locally. That is why
this feature needed no change in any of the three agents.

Blessing is automatic because no new content arrives; adoption is a button because a merge to that
repository is enough to *offer* new executable content to every server that refreshes.
`TakeServerWrittenScript` — for when a deployment's builder text differs from what a bucket runs —
writes the new text **unsigned** for the same reason.

---

## 6. Vulnerability management

One bounded, resumable run. Five stages, each committing before the next, and **a failing stage does
not abort the run** — they fail for unrelated reasons, and an unconfigured AI provider must not stop
a KEV refresh that needs no AI.

```mermaid
sequenceDiagram
    autonumber
    participant Ui as Admin UI
    participant Api as API
    participant Coord as VulnerabilityRunCoordinator
    participant Bg as VulnerabilityAssessmentBackgroundService
    participant Kev as CISA KEV
    participant Ai as AI provider
    participant Nvd as NVD
    participant Osv as OSV
    participant Db as Database

    alt an administrator presses Run
        Ui->>Api: POST /api/admin/vulnerabilities/run (RequireAdminSession)
        Api->>Coord: TryRequestStart — one run at a time
        Api-->>Ui: 202 accepted, or 409 if one is already running
    else the schedule comes round
        Bg->>Coord: TryStartScheduledRun, every SyncIntervalHours<br/>after a two-minute startup delay
    end
    Bg->>Coord: WaitForSignalAsync returns

    rect rgba(128, 128, 128, 0.12)
    Note over Bg,Kev: Stage 1 — KEV refresh
    Bg->>Kev: fetch the Known Exploited Vulnerabilities catalogue
    Bg->>Bg: validate release, count, unique CVEs and allowable withdrawals
    Bg->>Db: apply only a validated catalogue and commit its freshness marker
    Note over Bg,Db: A failed fetch withdraws nothing —<br/>the download failed is not the same fact as CISA delisted this.
    Bg->>Db: commit
    end

    rect rgba(128, 128, 128, 0.12)
    Note over Bg,Db: Stage 2 — discovery
    Bg->>Db: every distinct installed application name becomes a CpeMapping, Unmapped
    Bg->>Db: every host's OS facts become an OperatingSystemSubject mapping
    Bg->>Db: queue a CpeAssessment per (confirmed mapping, distinct installed version)
    Bg->>Db: commit
    end

    rect rgba(128, 128, 128, 0.12)
    Note over Bg,Nvd: Stage 3 — suggestion, only when AutoSuggestCpes is on
    loop up to 25 Unmapped mappings
        Bg->>Ai: what vendor and product tokens does NVD index this under?
        Ai-->>Bg: vendor, product — a SEARCH TERM, never a claim about vulnerability
        Bg->>Nvd: CpeExistsAsync on the proposed match string
        alt NVD's dictionary does not contain it
            Bg->>Bg: discard the proposal
        else it exists
            Bg->>Db: record it as Suggested — still NOT assessed
        end
    end
    Bg->>Db: commit
    end

    rect rgba(128, 128, 128, 0.12)
    Note over Bg,Nvd: Stage 4 — application and OS assessment
    Bg->>Db: take the least recently assessed pairs, up to AssessmentsPerRun
    loop each (confirmed mapping, version)
        Bg->>Nvd: query cpeName with the installed version and isVulnerable
        Nvd-->>Bg: all pages of candidate CVEs and configurations
        Bg->>Bg: check product, version bounds and prerequisites
        Bg->>Db: save candidates and separate proof of applicability
        Note over Bg,Db: A failed check leaves the preceding matches pending.
        Bg->>Db: commit this pair
    end
    end

    rect rgba(128, 128, 128, 0.12)
    Note over Bg,Osv: Stage 5 — Linux distribution packages
    Bg->>Db: queue a PackageAssessment per (ecosystem, source package, version)
    loop batches, ONE ECOSYSTEM PER BATCH
        Bg->>Osv: query by {name, ecosystem}, never by purl
        Note over Osv: An unrecognized ecosystem fails the WHOLE batch with 400,<br/>which is why batches are not mixed.
        Osv-->>Bg: advisories
        Bg->>Bg: follow continuations and revalidate advisory revisions
        Bg->>Db: replace complete matches, keep incomplete packages pending
    end
    end

    Bg->>Coord: done, with the count still remaining
    loop while running
        Ui->>Api: GET /api/admin/vulnerabilities/run
        Api-->>Ui: stage counters, problems, assessmentsRemaining
    end
```

### The human step in the middle

The general CVE queue needs confirmed CPE mappings. Native KEV reporting also recognises
a small set of exact product identities and uses Microsoft and distribution advisories.
A reporting identity cannot confirm a mapping or authorise a patch.
Known component and parent mismatches remain visible in CVE Mapping for review.
The assessment queue, stored match queries and patch checks ignore these pairs.

```mermaid
sequenceDiagram
    autonumber
    participant Human as Reviewer
    participant Ui as Admin UI
    participant Api as API
    participant Nvd as NVD

    Human->>Ui: open CVE Mapping (/vulnerabilities/mapping)
    opt search by hand
        Ui->>Api: GET /api/admin/vulnerabilities/cpe-dictionary?q=...
        Note over Api,Nvd: Its own nginx location with a 180s read timeout —<br/>the general /api block's 60s would turn a correct<br/>31-second rate-limit wait into a 504.
        Api->>Nvd: keyword search
        Nvd-->>Api: candidates, ranked by NVD, not by us
        Api-->>Ui: candidates — the screen says why these are candidates and not an answer
    end
    Human->>Ui: Confirm, or Not applicable
    Ui->>Api: POST /api/admin/vulnerabilities/mappings/{id}/confirm
    Api->>Nvd: CpeExistsAsync AGAIN — a reviewer can type a correction, and a typo<br/>attributes another product's CVEs to this one
    alt NVD does not have it
        Api-->>Ui: rejected
    else confirmed
        Api-->>Ui: confirmed — assessed on the next run
    end
```

### Facts the diagrams above depend on

- **A CISA listing identifies the CVE.** Kintsugi compares installed versions with NVD
  configurations, Windows builds with Microsoft's release documents and Linux source packages
  with the distribution's OSV advisories. Unknown versions, ambiguous prerequisites and
  incomplete responses contribute to the coverage gap.
  The [Windows HTTP.sys driver](https://learn.microsoft.com/en-us/troubleshoot/developer/webapps/iis/health-diagnostic-performance/httpsys-registry-windows)
  is a kernel component on Windows clients and servers. An advisory for IIS still needs
  evidence that the optional role is installed. A .NET Framework security update is
  a separate component. An exact, current Windows Update offer must agree with the
  Microsoft release, month and KB. A conflicting installation needs verification.
  Neither the OS revision nor an absent offer establishes that the Framework is fixed.
- **The coverage review is restricted to administrators.** CVE Reporting reads
  `GET /api/admin/vulnerabilities/kev-coverage-gaps`. The review and detections share a
  committed timestamp. A missing or expired review reports unavailability. A current
  partial zero can still show gaps. In-use assets without a matching serial appear only
  for a fresh, successful, complete register pull. The authenticated integration feed
  and notifications contain no candidate CVEs or register-only identities.
- **A candidate is a request for verification.** A prior build with no current receipt
  can prioritise another check. A recent signed-out Windows application can establish a
  positive version match for 24 hours from its own observation. The oldest profile
  limits the overall coverage claim. A prior observation has no patch authority
  and cannot establish a removal. An older dpkg inventory needs a matching, current
  distribution report before it can support a positive. It cannot certify closure.
- **Linux checks follow the source version.** If an Ubuntu notice covers several CVEs,
  check unresolved IDs against the individual Ubuntu records with Debian version ordering.
  Pop!_OS stays a distinct distribution. Only matching source versions with trusted local
  Ubuntu archive evidence use the corresponding Ubuntu release. Other packages stay
  outside the supported set.
- **Detection and coverage are recorded together.** A five-minute worker reconciles open
  detections in one repeatable-read transaction. It keeps an unresolved earlier detection
  out of current counts while retaining its clock. A re-enrolled serial keeps the earliest
  open detection per CVE. Only a verified closure or withdrawal ends that episode while managed.
  At startup it waits for the bounded advisory reads to finish. The previous
  generation keeps its original expiry during this wait. When a reading is
  close to expiry the worker starts the next pass up to 30 seconds early.
  Older Microsoft advisory documents renew in batches before their daily expiry.
- **Windows can report several signed user versions of one package.** A partial
  scan can confirm one version while another stays on hold. Each version retains
  its own evidence under the same device and CVE clock. These observations cannot
  authorise an update. Deploy the API and its `GuardSignedUserCopies` migration
  before the agent. While any of these findings are open or held, PostgreSQL
  rejects refreshes from older servers. Restore a compatible API to resume
  reporting. See [the rollback procedure](src/CLAUDE.md#signed-windows-user-versions-and-rollback).
- **Microsoft 365 Apps has channel-specific fixes.** The server reads Microsoft's public
  [security releases](https://learn.microsoft.com/en-us/officeupdates/microsoft365-apps-security-updates)
  and [build list](https://config.office.com/releases/v1.0/OfficeReleases). It requires
  the exact Windows subscription build and evidence of the fix on every possible channel.
  Microsoft's [cumulative update policy](https://learn.microsoft.com/en-us/microsoft-365-apps/updates/overview-update-channels)
  applies within a channel. Missing records, previews and conflicting version evidence
  cannot prove closure. A correction or a repeated advisory withdraws the previous
  fix evidence even if no usable fixes remain. A failed download keeps the original
  expiry. These releases cannot start a detection or authorise an update.
- **A device counts once from its oldest open detection.** It becomes overdue after 48
  elapsed hours. The integration feed includes its generation, expiry, assessment version
  and coverage. A partial reading can report positives. A zero requires complete evidence.
  Subscribers receive only a timestamp and event type, then fetch the authenticated reading.
- **The release needs fresh inventory.** Inventory timestamps belong to successful reports,
  separately from heartbeats. The next Windows and Linux agents also describe inventory gaps.
  Missing profiles, unsupported platforms, unknown versions and unavailable public evidence
  remain explicit until resolved.
  Before receipts were available, each full application report recreated the installed rows.
  An unchanged primary installation observed within 24 hours can support an explicit
  version check. It cannot clear a detection, supply a platform or establish full inventory.

- **`NvdRateLimiter` is a singleton because the limit belongs to the server**, not to a component.
  NVD counts per source address and answers an overrun with a 403, which reads like an auth failure.
- **A verified match and a verified fix are separate checks.** The CVE remediation panel
  and the hourly pass require a current host and version, confirmed product mapping and
  a known safe target before offering a KEV update. Automatic requests are checked again at
  agent pickup. Reporting-only matches remain available for investigation. See
  "Fixing and containing a finding" in `src/CLAUDE.md`.

---

## Where to read next

| Flow | Owning file |
|---|---|
| Layering, auth gap, buckets, approval, vulnerability assessment | `src/CLAUDE.md` |
| Polling, tables, enums on the wire, the Vulnerabilities screens | `web/CLAUDE.md` |
| Queue, check-in scheduling, patch cycles, per-platform differences | `clients/CLAUDE.md` and each agent's own |
| Location precedence, client-certificate verification, 495/496 | `nginx/CLAUDE.md` |
| Couplings with two ends in different directories | `.claude/rules/` |
