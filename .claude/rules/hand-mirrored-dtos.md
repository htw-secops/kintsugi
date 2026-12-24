---
paths:
  - "src/Kintsugi.Application/**"
  - "src/Kintsugi.WebApi/**"
  - "web/lib/data/models/**"
  - "web/lib/domain/entities/enums.dart"
  - "clients/*/src/*.rs"
---

# Couplings: hand-mirrored DTO and enum shapes

A C# command or DTO shape is copied by hand into three Rust agents and into the Flutter client.
Nothing in CI cross-checks them, because the client and the agents are compiled separately.

- `AppearanceSettingsDto` / `UpdateAppearanceSettingsCommand` (colourMode, presetKey, accentHex, wallpaper as
  base64) are mirrored in `web/lib/data/repositories/appearance_repository_impl.dart` and
  `web/lib/domain/entities/appearance.dart`; the allowed values and the 1 MB / file-type rules are in
  `AppearanceSettings` on the server and `AppearanceSettings.wallpaperProblem` in the client.
- **`HostRestartPolicyDto.rollout`** (`off`, `prompts`, `enforce`) is mirrored by the Windows agent's
  `restart_config::ServerRestartPolicy.rollout` and read by `Rollout::parse`, where anything else is Off. The admin UI
  reads the settings' `rollout` by name (`RestartRollout.wireName`). Only Windows hosts are sent a restart policy.
- **`HostRestartPolicyDto.maxUptimeDays`** (0 is off, at most `RestartPolicySettings.MaxMaxUptimeDays`, 90) is mirrored by
  `restart_config::ServerRestartPolicy.max_uptime_days` (`Option`, absent is off) and held to the same ceiling by
  `days_up_past_limit`, where anything past it is off. The admin UI reads and writes `maxUptimeDays` in `restart_policy_mapper.dart`.
- **`HostRestartPolicyDto.urgent`** (last, defaulted false; set only for a standard-treatment PC a week or more out of date,
  `RestartUrgency`) is mirrored by `ServerRestartPolicy.urgent` (`#[serde(default)]`, read by `to_policy` only for the standard
  treatment). Every other field keeps the regular value, so an agent without it keeps the regular schedule. The admin UI does not
  read it.
- **`HostRestartPolicyDto.deadlineHours` and `deadlineDays` are both sent**, mirrored by `ServerRestartPolicy.deadline_hours`
  (`Option`, read first) and `deadline_days` (required by every agent before 0.78.0, so removing it from the DTO breaks their
  check-in parse). The admin UI and the update command carry hours only (`deadlineHours`).
- **`RecordHostLocationCommand` (`POST /api/host-location`) and `CreateHostResult.Location`** (`{enabled, intervalMinutes}`, from
  `LocationPolicyResolver`) are mirrored by the Windows agent's location report (IP-1219) and by the admin UI's
  `location_mapper.dart`. `source`, `trigger` and `status` are **camelCase strings** on the wire (`satellite|wifi|cellular|ipAddress|unknown`,
  `timer|wake|networkChange`, `ok|deviceLocationOff|serviceDisabled|accessDenied|noFix|error`), never ordinals: the C# enums are
  `LocationSource`, `LocationTrigger` and `LocationStatus`, read leniently (an unknown word maps to `unknown` / `timer` / `error`).
  The answer is `{accepted, skipped, location}`. An agent that predates `location` on the check-in answer ignores it.
- **`CreateHostResult.ExplainPackages` and `RegisterApplicationsCommand.PackageDependants`** (IP-1341) are mirrored by the Linux agent only
  (`RegisterHostResponse.explain_packages`, `RegisterApplicationsRequest.package_dependants`); the other agents ignore the first and never
  send the second, which is why both are optional. `MaxExplainedPackages` (10) and `HostPackageDependants.MaxDependants` (50) on the server
  are `MAX_EXPLAINED_PACKAGES` and `MAX_DEPENDANTS` in `package_dependants.rs`; raise the server's first. The admin UI reads the answer as
  `HostExploitedItem.neededBy` in `host_exploited_mapper.dart`, and Ubuntu's verdict (`vendorVerdict`, `releaseUpgrade`) the same way.
- Rust request/response structs mirror C# command/DTO shapes by hand with explicit `serde(rename)`
  — changing a command's JSON shape means changing the matching struct in **all three** agents.
- **`RegisterHostResponse` reads `suggestedCheckInMinute` and `removalRequested` at the top level of
  `CreateHostResult`**, and both are `#[serde(default)]`, so a field the server moves or nests is read as
  absent with no error. `removalRequested` sat only inside `host` from the first commit until 2026-12, and
  no agent ever uninstalled itself; `CheckInAnswerShapeTests` now pins it.
  `agentApiBaseUrl` (`CreateHostResult.AgentApiBaseUrl`, set by `HostsController.Create`) sits beside them and is read
  the same way: absent or null means the agent keeps its address. It is followed by each agent's `api_address::follow`.
- **`RegisterHostRequest` is the exception to "all three", deliberately, and the asymmetry is the
  point.** `operatingSystemId` is sent only by Linux (it is os-release's `ID`, which no other
  platform has) and `operatingSystemVersionId` only by Linux and Windows (VERSION_ID, and the
  build-with-update-revision respectively). macOS sends neither, because `sw_vers` already puts the
  exact version into `operatingSystem`. All three are `Option` + `skip_serializing_if` on the wire
  and nullable in `CreateHostCommand`, so an agent that omits them is not a protocol error — the
  server's `OperatingSystemSubject` reports such a host as one whose operating system it *cannot
  assess*, with the reason, rather than guessing. Do not "tidy" this by having every agent send
  every field: a Windows agent sending an invented `operatingSystemId`, or a server assuming
  revision `.0` for a missing Windows build, both turn "no answer" into a wrong answer — and NVD
  matches Windows CVEs on the revision, so `.0` reports nearly every Windows CVE ever filed
  against a fully patched machine. `trayRunning` (IP-994) is Windows-only for the same reason:
  null is "cannot tell", which `Host.RecordTrayRunning` keeps the last answer through and the admin
  UI's `HostSummary.trayRunning` shows as unknown, never as a missing tray.
- **The asset register's two wire shapes are mirrored by hand against the register's documented contract**
  (IP-1011), snake_case and pinned per property with `JsonPropertyName`: `AssetRegisterResponse` (what the pull
  reads; `snipe_url` lands in `AssetUrl`) and `IntegrationHostHealthResponse` (what host health answers). Nothing
  cross-checks them with the register. The admin UI mirrors `HostAssetDto` in `hostAssetFromJson` and
  `AssetRegisterSettingsDto` in `assetRegisterSettingsFromJson`; the settings' validation keys
  (`EndpointUrl`, `HealthAudience`, `HealthCallers[n]`, `HorizonCallers[n]`, `KevCallers[n]`, `RemovalCallers[n]`) are what put a field error under its box.
- **`HostRemovalResponse` (`POST /api/integration/v1/host-removal`, IP-1257) is mirrored by hand by GW Tools' decommission** (IP-1258), snake_case, pinned per property: `serial` (normalised) and `result`, a closed set of four words (`removal_requested`, `already_removed`, `not_found`, `server_refused`). The caller treats anything but a 200 with one of them as a failure, so a new word is a contract change on both cards.
- **`IntegrationKevFindingsResponse` (`GET /api/integration/v1/kev-findings`) is mirrored by hand by the caller's collector**, snake_case, pinned
  per property like host health. Only accept `source: kintsugi`, `source_ok: true` and a current `synced_at` through `valid_until` window,
  including for an empty `findings` list. An unavailable reading cannot certify a zero. Rows are open native CISA KEV detections.
  `found_at` and `first_seen_at` give the earliest open detection for a serial and CVE. Exclude rows without a serial from device totals.
  `kev_due_date` is optional catalogue metadata. Legacy scanner fields are null or false. Pub/Sub messages only prompt a fresh authenticated GET.
- **`KevBacklogDto`, `MostExposedDevicesDto` and `ExposureReportDto`** on `/api/admin/autonomy/v2/` mirror `web/lib/data/models/autonomy_mapper.dart`.
  All require `basis` equal to `KevBacklogSnapshot.NativeBasis` for the 48-hour detection policy. A null `today` or expired
  `validUntilUtc` means unavailable. Keep the versioned CSV, API and browser paths in step. Older tabs used a different clock.
  The backlog carries `topDevices` from that same reading. The Devices affected tab also needs a verified `totalDevices`.
  `RemediationDto.devicesValidUntilUtc` gates the live device task independently of the other tasks.
- **`RegisterHostRequest.isServer` (IP-1128) is sent by Windows and Linux, never macOS**, mirrored by
  `CreateHostCommand.IsServer` (`bool?`) and kept as `Host.Role`. Each agent sends `true` or `false` when it could read the
  answer and **omits the field when it could not** (`Option<bool>` with `skip_serializing_if`, from
  `system_info::server_answer`), because absent (a Mac, an older agent, a failed read) keeps the stored role and a `false`
  would overwrite a known server. Locally the agent still treats a failed read as a PC. `HostDto.Role` goes out by name (`EndUserDevice`, `Server`) and is read by
  `host_mapper.dart` against `HostRole.wireName`.
- **`CreateHostResult.serverPatching` (IP-1130) is `{ mode, patchNow }`, only for a server** (null for an end-user device),
  at the top level beside `restartPolicy`. `mode` goes by name (`ServerPatchMode`: `Manual`, `Anytime`, `Window`). The
  Windows and Linux agents read it (`server_patch::ServerPatching`, both fields `#[serde(default)]`) as absent-means-don't-patch: an older
  server sends none, and an end-user device ignores it. **`RegisterHostRequest.serverRunFinishedUtc`**
  (`CreateHostCommand.ServerRunFinishedUtc`, RFC 3339 UTC) is the agent's word that a server run finished; it clears a pending Do now.
  Sent by those two agents from `server_patch::load_finished`, omitted before the first run. **`RegisterHostRequest.lastBootUtc`**
  (IP-1131, `CreateHostCommand.LastBootUtc`, RFC 3339 UTC, Windows and Linux only, omitted when unreadable) is kept as `Host.LastBootUtc`
  through a null, sent to the admin UI as `HostDto.lastBootUtc` (`host_mapper.dart`, the Servers view's uptime) and dropped from the
  check-in answer by `ForAgent`, like the five patch-mode fields.
  The check-in answer's `host` omits all five of HostDto's patch-mode fields below, so an agent never reads them there.
  The admin UI reads `HostDto.patchMode` (unknown or absent is Manual), `patchWindow` (`ServerPatchWindowDto`: `day` by name, `start`
  as `HH:mm`, `hours`, `timeZone`), `patchRunRequestedUtc`, `patchRunPending` and `lastServerRunFinishedUtc` in
  `host_mapper.dart`, and writes the same window shape in `serverPatchModeToJson`.
- **`RegisterHostRequest.diskEncryption` is the opposite case: all three agents send it**, mirrored by
  `CreateHostCommand.DiskEncryption` (each agent's `disk_encryption.rs`; see "Disk encryption" in
  clients/CLAUDE.md). It is a **string, not an enum**, on both ends (`on`/`off`/`suspended`/`unknown`),
  so a fifth word a later agent sends is ignored by an older server's `Host.RecordDiskEncryption`
  rather than failing the parse of the whole check-in.
- **`FalconSettingsDto` (`GET`/`PUT /api/admin/falcon-settings`)** is read by `falconSettingsFromJson` in `settings_mapper.dart` and written by
  `FalconSettingsRepositoryImpl.update`. `browserUpdateApps` holds the server's `KevAppCatalog` keys (`chrome`, `edge`), repeated by hand in `falcon_screen.dart`.
- **`CreateHostCommand.WindowsUpdateState` is a Windows-only exception too.** The Windows agent's
  `update_state::UpdateState` (restart pending, last scan and result, Windows Update policy) is sent as a nested
  JSON object and kept by the server as the text it arrived as (`Host.WindowsUpdateStateJson`, 4000 characters, a
  longer one ignored rather than refused). Nothing judges it, and the build and revision are deliberately not in
  it: they travel as `operatingSystemVersionId`, which `WindowsPatchCompliance` reads. Renaming a field in the Rust
  struct changes what a later reader of the JSON finds; nothing cross-checks the two. **Three parts of it are read by
  name** (the third is `repairInstall`, below). `featureUpgrade` (`feature_repair::Report`) is `FeatureUpgradeStatus.Describe`'s (see `src/CLAUDE.md`).
  `pendingFeatureUpgrade` (`feature_update::Report`: `target`, `title`, `waiting`, `installing`) becomes the
  "Feature upgrade" row on a host's Pending updates in `GetHostActivityQueryHandler.FeatureUpgradeRow`, which the admin UI
  reads as `PendingUpdateDto`'s `kind` `FeatureUpgrade`, `note` and `installing` (`pendingUpdateFromJson`). Pinned on the
  agent by `the_pending_feature_upgrade_goes_under_the_name_the_server_reads` and on the server by `HostActivityTests`.
- **`windowsUpdateState.repairInstall` (IP-1342) is read by the CrowdStrike repair route**: `repair_install::Report` (`stage`, `outcome`
  `repaired|gaveUp`, `outcomeUtc`, camelCase) against `RepairInstallReport` in `Kintsugi.Application/FalconRepair/`. Pinned on the agent by
  `the_repair_install_goes_under_the_name_the_server_reads` and on the server by `RepairInstallReportTests`. A word the server does not know reads as no outcome.
- **`CreateHostCommand.HardwareInventory` is Windows-only too, and typed** (IP-1135). The `HardwareInventory` record
  (`Kintsugi.Application/Hosts/HardwareInventory.cs`: `machine`, `cellular`, `monitors`, camelCase) mirrors
  `clients/windows-agent/src/hardware_inventory.rs` field for field, and the admin UI reads it back from `HostDto` in
  `web/lib/data/models/hardware_inventory_mapper.dart`. One JSON vector pins all three (`HostHardwareInventoryTests`,
  `the_json_is_the_shape_the_server_reads`, `hardware_inventory_mapper_test.dart`). A field renamed on the agent is dropped
  silently by `HardwareInventory.Read`, which keeps only the names it knows. `simStatus` and `esimProfileState` are closed
  word lists on both ends (`SIM_STATUSES` / `SimStatuses`), so a new word needs the server first; the caps (255 characters,
  16 monitors, 16 disk serials) must stay at or above the agent's (200, 16, 16), which `TheWordsAreTheAgents` checks.
- **Settings > Snipe-IT's shapes** (IP-1136): `SnipeItSettingsDto` (with `SnipeItRunReport` inside it as `lastRun`),
  `SnipeItOptionsDto`, `SnipeItSyncStatusDto` and `UpdateSnipeItSettingsCommand` (`Kintsugi.Application/SnipeIt/`) are read
  and written by `web/lib/data/models/snipe_it_mapper.dart`, camelCase, pinned by `test/data/snipe_it_mapper_test.dart`. The
  field map's keys are `SnipeItFacts`' and are sent to the page in `facts`, so the client holds no copy of them. Snipe-IT's own
  JSON is read by hand in `SnipeItClient` (`custom_fields` keyed by label with `field` as the column, `rows`/`total`,
  `status`/`payload` on a write); nothing checks it against a live Snipe. IP-1137 added the monitor settings, `officeNetworks`
  (`SnipeItOfficeNetwork`) and `officeAddressesSaved` to the settings, `monitors` (`SnipeItMonitorSummary`) and a `kind`
  (`pc`/`monitor`) on each skip and plan entry to the report, `locations` to the options, and the paste answer
  (`SnipeItOfficeNetworkPaste`), all in the same mapper. `HostDto.office` (`SnipeItOfficePlacement`, its `status` a name) is
  read by `hostHardwareFromJson`. From Snipe the client now also reads `category`, `rtd_location` and `assigned_to`
  (`{id, name, type}`) on an asset. IP-1138 removed the tag-numbering switch and the new-asset status from the settings and the
  update command, replaced the report's `created` with `notInSnipe` (a count) and added `notInSnipeHosts`
  (`SnipeItNotInSnipe`: `hostname`, `serial`, `lastSeenUtc`), all in the same mapper; an older report without them reads as 0
  and empty.
- **`RemediationCountDto.Hosts` (`RemediationHostDto`: `hostId`, `hostname`, `lastLoggedInUser`, `assignedShortName`, `lastSeenUtc`, `assetStatus`, IP-1287)**
  is read by `cveRemediationFromJson` in `cve_remediation_mapper.dart`, absent or null reading as empty. `assetStatus` is filled by
  `GetCveRemediationQueryHandler` from the asset register, never by `CveRemediationPlanner` (its other callers must not pay a
  register read). `RemediationHostDto.SerialNumber` is `[JsonIgnore]` and cleared by the handler: the serial is not on the wire,
  and no host or user name goes into an AI prompt, a log line or a Vanta payload.
- **`HostExploitedDto` (`GET /api/hosts/{id}/exploited`)** is read by `hostExploitedFromJson` in `host_exploited_mapper.dart`, camelCase (`items[]`: `cve`, `vendor`, `product`, `name`, `listedBy`, `listedUtc`); every field defaults to empty or null when absent.
- **`RegisterApplicationsCommand.Packages` is a second such exception, and it carries a size
  coupling as well as a shape one.** Only the Linux agent sends it (macOS and Windows have no
  equivalent inventory), and it is `Option`/nullable on both ends so that null means "this agent
  does not report them" while an empty list means "this host has none" — a real difference on a
  mixed fleet, where the wrong reading would let an older agent wipe what a newer one reported
  from the same machine. The size coupling:
  `RegisterApplicationsCommandValidator.MaxPackages` (10000) must stay **above** the Linux
  agent's `system_info::MAX_REPORTED_PACKAGES` (5000), because the packages ride in the same
  request as the application inventory — a report rejected for being one package over the line
  takes that host's applications down with it and leaves the Applications screen quietly wrong,
  with nothing but a log line to say so. Raise the server's figure first, never the agent's. Same
  asymmetry, same direction, as `MaxDetailsLength` against `MAX_REPORTED_FAILURE_BYTES`.
- **The device-baseline DTOs are a third exception to "all three", and a temporary one.**
  `AgentBaselinesDto`, `BaselineDocument`/`BaselineItem` and `ReportBaselineResultsCommand`
  (`Kintsugi.Application/Baselines/`) are mirrored only by `clients/windows-agent/src/baseline.rs`,
  because baselines hold registry items in this step and only the Windows agent fetches them. The
  macOS and Linux agents gain the same structs when they gain a checker; until then they simply
  never call `GET /api/baseline`. The item state crosses the agent's wire as a *name*
  (`"Drifted"`) and the admin UI's as an *ordinal* (`web/lib/domain/entities/enums.dart`), so a
  reordered `BaselineItemState` breaks only the second, which `baseline_mapper_test.dart` pins.
  `baseline::MAX_OBSERVED_CHARS` (2000) stays below `HostBaselineItemState.MaxObservedLength`
  (2048), same direction as the other size couplings here: raise the server's first.
- **The per-person baseline shapes follow the same Windows-only rule** (IP-871). The Windows agent's
  `baseline.rs` mirrors:
  - `BaselineItem.signatureName`: optional, and absent for every kind but `outlook-signature`.
  - `ItemResultInput.subject`: optional, the person's email, absent for the host's own results.
  - `POST /api/baseline-people`: the request is `ResolveBaselinePeopleCommand`/`SessionInput`, and the
    response is `BaselinePeopleDto`, `BaselinePersonDto`, `PersonSignatureCopyDto` and
    `PersonItemStateDto` (`Kintsugi.Application/Baselines/Commands/ResolveBaselinePeople/`).

  `PersonSignatureCopyDto.reply` is `#[serde(default)]` true in the agent's `SignatureCopy`, so an
  older server that sends none still means "replies on". The source sends it as `reply` too
  (`SourceSignature.Reply`), nullable there for the same reason.

  The agent's half is `clients/windows-agent/src/outlook_signature.rs` (the people route) and
  `baseline.rs` (`signatureName`, `subject`). The compiled-in write list is a coupling of its own:
  `BaselineItemRules.SignatureWrites` against `baseline::SIGNATURE_WRITES`, held by
  `OutlookSignatureItemTests`. The admin UI mirrors these in `web/lib/data/models/`. Its tests are
  `baseline_mapper_test.dart` and `outlook_signature_source_mapper_test.dart`:
  - `OutlookSignatureSourceDto`: `outlookSignatureSourceFromJson` in `settings_mapper.dart`
  - `BaselinePersonRowDto`: `baselinePersonRowFromJson`. Its `state` is an ordinal, like
    `HostItemStateDto`'s, and `resolvedBy` is the plain string `gcpw`/`username`/null.
  - `BaselineItem.mode` and `signatureName`: `baselineItemFromJson`
  - `AssignedApplicationName` on the summary and detail DTOs, and `AssignedApplicationHostCount` on the
    detail (how many Windows hosts that target alone reaches; added in IP-875)
  - `applicationName` on the assignment request (`BaselineRepositoryImpl.assign`)

  `HostPersonResolution.MaxWindowsUserLength` (256) and `PersonSignature.MaxEmailLength` (254) bound
  what the people route accepts. An agent that sends longer is refused with a 400, not truncated, so
  keep the agent's own caps below them.
- **The log-collection request's `hardwareCheck` and `actions`, and the upload's `hardware` object, are
  Windows-only too** (the unstable-device investigation). Only `clients/windows-agent/src/log_collection.rs`
  reads the request fields (both optional: `hardwareCheck` an `Option<bool>`, `actions` strings, never an
  enum, so an action a newer server adds is skipped rather than failing the parse), and only
  `hardware_check.rs` writes `hardware`; the macOS and Linux agents never see either. The words inside are
  a contract with the server's analyzer: `notify` (`MCE|CMC|NMI|PCIe|BOOT|INIT|other`), section `kind`
  (`processor|memory|pcie|firmware-crashlog|other`), section `severity` (`recoverable|fatal|corrected|
  informational`), action `outcome` (`done|skipped|deferred|failed`; `deferred` is not counted as tried by `DeviceRepairLadder.StepResult`) and the action names `memory-test`,
  `device-updates`, `maker-bios`, `system-repair`, `repair-install` and `falcon-uninstall` (`hardware_check::MEMORY_TEST`/`DEVICE_UPDATES`/`MAKER_BIOS`/
  `SYSTEM_REPAIR`/`REPAIR_INSTALL`/`FALCON_UNINSTALL`, against `LogCollection`'s `…Action` constants and the writer's switch in
  `DeviceInvestigationWriter.Automated`). The size coupling: the agent holds
  `hardware` under `hardware_check::MAX_HARDWARE_BYTES` (32 KB), and `LogPayload.Sanitise` drops a larger
  one, so raise the server's figure first.
- **`PatchingPolicySettingsDto`'s `organisationName` and `organisationLogoPng` are read by the
  Windows and macOS agents** (each one's `RawPolicy` and `branding.rs`), for their end-user popups.
  The Linux agent's `RawPolicy` ignores unknown keys, so it is untouched until it brands its own
  dialogs. Both fields are `#[serde(default)]` in each agent's `PatchingPolicy` as well as
  `RawPolicy`, because that struct is also the on-disk `policy.json` cache, and a cache written by
  an older agent that failed to parse would leave the tray waiting for a policy until the next
  check-in. The logo's 64 KB cap (`PatchingPolicySettings.MaxOrganisationLogoBytes`) is repeated
  as `branding::MAX_LOGO_BYTES` in both agents: raise theirs first, or a larger logo is accepted
  by the server and silently left off every popup. The same goes for the 1024-pixel width and
  height cap: `PatchingPolicySettings.MaxOrganisationLogoPixels`, `branding::MAX_LOGO_PIXELS_ACROSS`,
  and `maxOrganisationLogoPixels` in the admin UI's `settings.dart`.
- **`PatchingPolicySettingsDto.windowsTargetRelease` is read by the Windows agent alone** (`policy.rs`'s `RawPolicy`
  and `PatchingPolicy`, `#[serde(default)]` in both for the cache's sake, then `feature_update::parse_release`). It is a
  string on both ends; the agent reads anything that is not `YYH1`/`YYH2` as no target, so a shape the server later allows
  turns upgrades off on an older agent rather than on. The admin UI mirrors it in `settings_mapper.dart`.
- **`PatchingPolicySettingsDto.manageWindowsUpdate` is read by the Windows agent alone** (`policy.rs`'s `RawPolicy` and
  `PatchingPolicy`, `#[serde(default)]` in both, so absent is off, then `windows_update_policy::tick`). A bool on every
  end; the admin UI mirrors it in `settings_mapper.dart`, reading absent as false.
- **`PatchingPolicySettingsDto.windowsDiskCleanup` is read by the Windows agent alone** (`policy.rs`'s
  `DiskCleanupPolicy`, an `Option` with `#[serde(default)]` for the cache's sake, so absent or null is off). Its seven keys
  (`enabled`, `freeSpaceGb`, `deleteProfiles`, `profileDays`, `removeOrphanFolders`, `deleteOldDownloads`,
  `downloadsDays`) are mirrored in `windowsDiskCleanupFromJson` and `patchingPolicyToJson` in `settings_mapper.dart`. The
  agent re-checks the numbers against the server's limits before they reach the script. The log-collection action word
  `disk-cleanup` is `LogCollection.DiskCleanupAction` against `hardware_check::DISK_CLEANUP`, and the host event kind
  `DiskCleanup` is `HostEventKind.DiskCleanup` against `disk_cleanup::EVENT_KIND` and the admin UI's `_kindNames`.
- **`UpgradeStatusDto`'s software-title fields** (`action`, `selfService`, `actionSignature`,
  `secrets[{name, value, signature}]`, all at the end and defaulted) are mirrored in each agent's
  `UpgradeStatus` (`upgrade.rs`) as `#[serde(default)]`, with `package_manager` added on Windows and
  Linux because the canonical action text needs it. `action` stays a **string** on both ends
  (`Option<String>` in Rust): an enum would fail to parse the whole work list the day a third action
  is added, where a string is just a value an older agent ignores. Two texts are coupled too, byte
  for byte: `SoftwareTitle.CanonicalActionText()` and `ScriptSecret.CanonicalTextFor()` against each
  agent's own rebuild of them, pinned by the same vectors (`SoftwareTitleTests`). A change on one
  side alone makes every agent refuse every action row, and nothing but those tests would say why.
- **The Software screen's DTOs** (`SoftwareScreenDto`, `SoftwareTitleDto`, `ScriptSecretSummaryDto`)
  are mirrored by the admin UI's mapper, and `SoftwareMode` / `SoftwareScriptState` cross the wire
  as **names** (`JsonStringEnumConverter`), not ordinals, so reordering them is safe; renaming one is
  not. `ScriptSecretSummaryDto` has no value field on purpose: secret values are write-only.
  `ProhibitPreviewDto` and `ProhibitOptionDto` (IP-1265, the Applications screen's Prohibit button) are read by
  `prohibitPreviewFromJson`; `source` crosses as `"packageManager"` or `"custom"`, and `scriptState` by name, an unknown
  one reading as not ready. The POST body is the name and the OS only: the plan is recomputed on the server. The POST's
  `SoftwareScreenDto.ResearchNote` (IP-1296, null on every other route) is read by `softwareOverviewFromJson` as `researchNote`.
  `SoftwareTitleDto.waitForPrinters` (IP-1092) is read by `softwareTitleFromJson` as false when absent, and
  the update body (`SoftwareRepositoryImpl.update`) and `SoftwareTitleDraft.toJson` always send it, because
  the server reads a missing `waitForPrinters` on a save as false and would clear it. No agent sees it: it
  decides whether the server serves the uninstall row, not what the row says. `SoftwareTitleDto.excludedHostNames`
  (IP-1179) is read the same way, as empty when absent, and `assign` always sends `excludedHostNames` for the same reason:
  the assignment replaces what is stored. No agent sees exclusions either.
- **The package entries are source-package names, and that is a contract not a convention.** The
  server hands them straight to OSV, which keys on source packages: `libssl3` answers 0
  vulnerabilities on Ubuntu 22.04 where `openssl` answers 48. An agent "helpfully" switched to
  binary names would under-report nearly everything with no error anywhere.
- Rust structs are not the only hand-mirrored copies of a C# shape any more: `web/lib/data/models/`
  maps every DTO the admin UI reads, and `web/lib/domain/entities/enums.dart` mirrors the enums in
  declaration order because several of them cross the wire as ordinals. Changing a DTO's JSON shape
  means changing the matching mapper as well as the three agents — and unlike the agents, nothing
  in CI cross-checks the two, because the client is compiled separately.
- The Vanta sync mirrors Vanta's own JSON shapes by hand in `VantaResources.cs`, the same way the
  Rust structs and `web/lib/data/models/` mirror this system's. Nothing validates them against
  `build-integrations.json`; a required field added upstream shows up as a rejected sync with
  Vanta's message in the settings screen's status line, which is the only place it will appear.
- `VantaResourceBuilder`'s package `externalUrl` builds the Applications screen's own deep link
  (`/applications?status=update-available&host=…`), so it is coupled to `UpgradePathStatusKey` and
  to `app_router.dart` reading those query parameters. Change either and every synced record links
  to an unfiltered page — a 200 that looks fine, which is why nothing would report it.
- **The device-investigation hardware check is Windows-only and crosses three places.** The server
  sends `LogCollectionRequestDto.HardwareCheck` and `Actions` (`"memory-test"`, `"device-updates"`,
  `"maker-bios"`, `"system-repair"`, `"repair-install"`, strings so an agent skips one it does not know); the Windows agent's `hardware_check.rs` answers
  with the upload's `hardware` object, which `HardwareFacts` (`Kintsugi.Application/LogCollections/`)
  mirrors field by field; and the admin UI reads it back from `DeviceReportHardwareDto` in
  `deviceHardwareCheckOrNullFromJson` (`web/lib/data/models/device_report_mapper.dart`, pinned by
  `test/data/device_hardware_mapper_test.dart`). A field renamed on the agent is silently dropped by
  `HardwareFacts.Sanitise`, which keeps only the names it knows, so the page goes quiet rather than
  wrong. The macOS and Linux agents ignore both request fields.
- **The maker BIOS offer is mirrored by hand with the Windows agent, and its signed text byte for byte.**
  `AgentMakerBiosDto` (`MakerBiosController.cs`: `packages[]` of `fileName`, `maker`, `board`, `version`, `sha256`,
  `sizeBytes`, `signature`) against `maker_bios::Offer`, and `MakerBiosRules.CanonicalText` against
  `maker_bios::canonical_text`, pinned by one vector on each side (`MakerBiosMirrorTests.TheSignedTextIsFixed`,
  `the_signed_text_is_the_servers`). `MakerBiosRules.FileName`'s shape is checked again by `is_package_file_name`, and
  `MaxBytes` (64 MB) by `MAX_PACKAGE_BYTES`: change one side alone and every agent refuses every package.
- **The security agent report is mirrored in all three agents, in snake_case, and the words are a contract.**
  `ReportSecurityAgentsCommand` (`Kintsugi.Application/SecurityAgents/`) against each agent's
  `security_agents.rs` `Entry` (one file, identical in the three crates): `security_agents[]` of `provider`,
  `status` (`ok|stopped|missing|degraded|unknown`), `status_reason` (`access_denied|timeout|not_found|parse_error|
  unsupported_platform`), `version`, `device_id`, `cloud_connected` (null is unknown), `checked_at`, optional
  `detail`. The report also carries a top-level optional boolean `security_agent_install_enabled` (whether the device's
  `security-agent-install-enabled` file exists; `ReportSecurityAgentsCommand.InstallEnabled`, stored on the rows, and
  `SecurityToolDto.InstallEnabled` / `SecurityTool.installEnabled` in the host list; an older agent leaves it out = null). The validator refuses a word it does not know, so a new status or reason needs the server first.
  The config-defined providers (`SecurityAgentProvidersDto`) are read by the same file's `parse_definitions`.
  The admin UI reads `securityAgents`, `securityAgentsReason` and `securityAgentDeviceIdChanged` from `HostDto`
  in `host_mapper.dart`.
- **The download report is mirrored by hand with the Windows agent.** `ReportUpdateDownloadsCommand` /
  `UpdateDownloadInput` (`Kintsugi.Application/UpdateDownloads/`, `POST /api/update-downloads`, camelCase) against
  `ReportUpdateDownloadsRequest` / `UpdateDownloadInput` in `clients/windows-agent/src/update_download.rs`. The state and
  detail words are a closed list in `ReportUpdateDownloadsCommandValidator`. `systemDriveFreeBytes` is optional on both
  ends (0.81.0 on): the agent leaves it out when the reading fails, never sends 0, and the server retries a disk-space
  failure on it, so a 0 would read as a disk that later freed everything.
- **The priority update list is mirrored by hand with the Windows agent.** `PriorityUpdatesDto`
  (`Kintsugi.Application/VulnerabilitySources/Queries/KevQueries.cs`, `GET /api/priority-updates`: `{"kbs":["KB5132061"]}`)
  against `clients/windows-agent/src/priority_updates.rs`. The agent keeps only `KB` plus 6 to 8 digits and at most 200
  entries, so a change to either side's pattern or cap changes what reaches the PowerShell script. The server now always answers
  an empty list (the KBs came from CrowdStrike), so the agent's list is empty until a source for them exists.
- **The browser update plan is mirrored by hand with the Windows agent**, in snake_case. `BrowserUpdatesDto`
  (`Kintsugi.Application/VulnerabilitySources/Queries/GetBrowserUpdatesQuery.cs`, `POST /api/browser-updates`):
  `browsers[]` of `app` (`chrome` or `edge`), `fixed_version` (2 to 4 numeric parts) and `cves` against
  `clients/windows-agent/src/browser_updates.rs`. The agent drops any other app, a bad version or a malformed CVE, so a
  new browser needs the agent first. `fixed_version` is the newest version Kintsugi knows for that browser, not a fix version.
- **The security agent install exchange is mirrored by hand in all three agents.** `NextSecurityAgentInstallCommand`,
  `ClaimSecurityAgentInstallCommand`, `GetSecurityAgentInstallerQuery`, `ReportSecurityAgentInstallCommand` and their
  answers (`Kintsugi.Application/SecurityAgentInstall/SecurityAgentInstallCommands.cs`, `/api/security-agent-install/...`)
  against `install_security_agent.rs`, which is **one file, byte-identical in the three agents** (`cmp` them). The
  `serialNumber` key is camelCase, every other key snake_case. The reason words (`SecurityAgentInstallJob.AgentReasons`)
  are a closed list on both sides: the server refuses a word it does not know, so a new reason needs the server first.
  The admin UI reads `SecurityAgentInstallJobDto` (camelCase) in `security_install_mapper.dart`.
  `installer.signature` is the server's signature over `SecurityAgentInstallSigning.SignedText` (provider, version, kind,
  SHA-256), and each agent rebuilds that text in `install_security_agent::signed_text`: byte for byte, or every Linux deb is
  refused. The Linux agent checks it for a deb; Windows and macOS check the vendor's signature and ignore it.
- **The printer list is mirrored by hand with the Windows agent, and its signed text byte for byte** (IP-1089).
  `AgentPrintersDto` (`printers[]`, `defaultPrinter`) and `AgentPrinterDto` (`id`, `name`, `address`, `driverName`,
  `driverSha256`, `driverSizeBytes`, `color`, `duplex`, `paper`, `securePrint`, `replaces`, `signature`,
  `printDefaults`, `printDefaultsSignature`;
  `Kintsugi.Application/Printers/PrinterDtos.cs`, `GET /api/printers`) and `ReportPrinterResultsCommand`
  (`results[]` of `printerId`, `state` `Installed|Failed`, `detail`; `POST /api/printer-results`) against
  `clients/windows-agent/src/printers.rs`. `duplex` (`OneSided|TwoSidedLongEdge|TwoSidedShortEdge`) and `securePrint`
  (`None|Canon|Fujifilm`) cross as names. `Printer.CanonicalTextFor` against the agent's rebuild, pinned by
  `PrinterTests.TheSignedTextIsFixed` and `the_signed_text_is_the_servers`, and `Printer.PrintDefaultsCanonicalTextFor`
  against `defaults_canonical_text`, pinned by `PrinterTests.TheSignedDefaultsTextIsFixed` and
  `the_defaults_text_is_the_servers` (`Printer.MaxPrintDefaultsLength` is `MAX_PRINT_DEFAULTS_CHARS`); the name, address and driver-name patterns
  on `Printer` are checked again by the agent before they reach PowerShell (`is_name`, `is_address`, `is_driver_name`,
  by hand), and `Printer.PaperSizes` and both enums' names are repeated there as closed lists (`PAPER_SIZES`,
  `DUPLEX_MODES`, `SECURE_PRINT`), so a new size or member needs the agent first or that printer is refused. The agent
  acts on at most `MaxResults` (200) printers and cuts each detail to 2000 characters, under `MaxDetailLength`. The
  driver package's 200 MB cap (`PrinterDriverPackage.MaxBytes`) is `printers::MAX_PACKAGE_BYTES`. The admin UI mirrors `PrintersScreenDto`,
  `PrinterDto`, `PrinterDriverPackageDto`, `PrinterHostDto`, `HostPrinterDto` and `PrinterImportDto` in
  `web/lib/data/models/printer_mapper.dart`, pinned by `web/test/data/printer_mapper_test.dart`, and writes
  `SavePrinterRequest` from `PrinterDraft.toJson` (`web/lib/domain/entities/printer.dart`) and
  `SaveOfficeAddressesRequest` (`{addresses}`) in `PrinterRepositoryImpl.saveOfficeAddresses`.
- **The BitLocker escrow exchange is mirrored by hand with the Windows agent** (IP-1158). `ReportBitLockerKeysCommand`
  (`serialNumber`, `mountPoint`, `protectors[]` of `id` and optional `recoveryPassword`) and `BitLockerKeysAnswer` (`needed`)
  in `Kintsugi.Application/BitLockerKeys/` against `EscrowRequest`, `WireProtector` and `EscrowAnswer` in
  `clients/windows-agent/src/bitlocker_keys.rs`, camelCase. `BitLockerKeyRules`' three patterns are repeated there as
  `is_protector_id`, `is_recovery_password` and `is_mount_point`, and `MaxProtectors` (32) stays above the agent's
  `MAX_PROTECTORS` (16): raise the server's first. `BitLockerKeysAnswer.rotate` (IP-1160) is `EscrowAnswer.rotate`,
  `#[serde(default)]`, so an older server rotates nothing; an older agent ignores it and the server keeps asking.
  `EscrowAnswer.needed` is an `Option`: the plain escrow reads absent as nothing needed, but a confirmation
  (`status_with`) refuses an answer without it. The admin UI mirrors `BitLockerKeyDto` and `RevealedBitLockerKeyDto` in
  `bitlocker_key_mapper.dart` (pinned by `test/data/bitlocker_key_mapper_test.dart`; `rotationPending` absent is false), and `HostDto.recoveryKeyEscrow`
  (`escrowed`, `missing`, or absent) in `host_mapper.dart`; an unknown word there is no signal, never a missing key.
- **The `bitlocker` baseline item's data is mirrored by hand three times** (IP-1159). `BaselineItemRules.BitLockerData` /
  `ParseBitLockerData` (`suspendedDays=<1-30>;encryptionMethod=<xts-aes-128|xts-aes-256>`, one spelling, both fields)
  against `bitlocker::parse_data` and `METHODS` in the Windows agent, held by `BitLockerItemTests.TheAgentsCopy_MatchesTheServersRules`,
  and against `BitLockerItemData` in `web/lib/domain/entities/baseline.dart`, which nothing cross-checks. A method the
  server adds is refused by an older agent, which reports the item as an error rather than guessing.
- **The Wi-Fi DTOs** (IP-1266) are mirrored by hand in `web/lib/data/models/wifi_network_mapper.dart`
  (`WifiNetworkDto`, `WifiNetworkHostDto`, `HostWifiDto`; pinned by `test/data/wifi_network_mapper_test.dart`) and, for
  `AgentWifiNetworksDto` and `ReportWifiResultsCommand`, in each agent's `wifi` module. `WifiSecurity` and `WifiInstallState`
  cross as **names** and `WifiSecurity` is inside the signed text, so a member is added, never renamed. The server holds the
  field rules (`WifiNetwork.ValidateSsid` and the passphrase rule) and every agent repeats them: SSID 1-32 UTF-8 bytes, no
  control characters, no leading or trailing space, no leading `-`; passphrase 8-63 printable ASCII; at most 20 replaces and
  50 results. `ReportWifiResultsCommandValidator.MaxDetailLength` (8000) stays above the agents' 2000. The admin DTOs have no
  passphrase on purpose: do not add one.
- **`HostDto.CrowdStrike`, `CrowdStrikeReason` and `Snipe` (`HostSnipeDto`), and `CoverageDto`** (IP-1320, `GET /api/admin/autonomy/coverage`) are read by hand in
  `web/lib/data/models/host_mapper.dart` (`hostSnipeFromJson`) and `autonomy_mapper.dart` (`fleetCoverageFromJson`), camelCase, pinned by
  `test/data/coverage_mapper_test.dart`. The CrowdStrike word goes by name (`CrowdStrikeStatus`: `contained`, `notInstalled`, `stopped`,
  `notInCrowdStrike`, `notSeen`, `reducedFunctionality`, `degraded`, `unknown`, `ok`), as does `Snipe.state` (`matched`, `notInSnipe`,
  `duplicate`, `unmatchableSerial`); labels and chip keys are `crowdStrikeLabel` and `crowdStrikeChipKey` in `hosts_format.dart`, so a new
  word needs those too (an unknown one reads as Unknown). `FalconSettingsDto.LastSyncDevices` is read in `settings_mapper.dart`. A list a
  server leaves out reads as empty. No person is on either DTO: Snipe's assignee is only `Snipe.CheckedOut`.
- **`HostDto.Membership`, `AutonomyDto.StockRetiring` and `CoverageDto.OnlineInCrowdStrikeSilentInKintsugi`** (IP-1343) are mirrored by
  `host_mapper.dart` (`membership`), `autonomy_mapper.dart` (`_stock`, `fleetCoverageFromJson`). The membership words are camelCase strings
  from `FleetMembershipRules.Word`; the Autonomy cause categories `Stock` and `Exposed` are read by name in `autonomy_screen.dart` and
  `autonomy_model.dart`. A newer server's field an older build lacks reads as absent: in use, no stock row, an empty sixth list.

