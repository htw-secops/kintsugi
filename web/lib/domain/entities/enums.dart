/// Enumerations mirrored by hand from the API's own.
///
/// Declaration order is load-bearing: several of these arrive as ordinals rather than names (see
/// `lib/core/network/json_reader.dart` for which, and why that asymmetry must not be "fixed"
/// server-side), so a member inserted anywhere but the end silently re-maps every value. The
/// C# definitions are in `src/Kintsugi.Domain/Enums/`.
library;

/// Mirrors `AgentUpdateState`: where a host's agent stands against the newest one published for its
/// own platform. Computed by the server, which can see the published packages and when each appeared.
enum AgentUpdateState {
  /// Nothing to compare: no version reported, an operating system no agent runs on, or nothing
  /// published for its platform.
  unknown,
  current,

  /// Behind, for a reason that is not yet worrying: a new package, or the host is offline.
  behind,

  /// Online and still behind a day or more after the newer package was published.
  notUpdating;

  bool get isBehind => this == behind || this == notUpdating;
}

/// Mirrors `HostRole` (IP-1128): what the host's own agent detected it to be. A **name** on the wire
/// (`EndUserDevice`, `Server`), so declaration order here is free; anything unrecognised, or a server too
/// old to send it, reads as an end-user device, which is what every host was before servers existed.
enum HostRole {
  endUserDevice,
  server;

  /// The C# member's name, which is what arrives.
  String get wireName => switch (this) {
        HostRole.endUserDevice => 'EndUserDevice',
        HostRole.server => 'Server',
      };
}

/// Mirrors `ServerPatchMode` (IP-1130): when a server may patch itself. By name on the wire; `host_mapper.dart` reads a
/// name it does not know as [manual], the mode that does nothing by itself.
enum ServerPatchMode {
  manual,
  anytime,
  window;

  /// The C# member's name, which is what arrives and what the mode route is sent.
  String get wireName => switch (this) {
        ServerPatchMode.manual => 'Manual',
        ServerPatchMode.anytime => 'Anytime',
        ServerPatchMode.window => 'Window',
      };

  String get label => switch (this) {
        ServerPatchMode.manual => 'Manual',
        ServerPatchMode.anytime => 'Anytime',
        ServerPatchMode.window => 'Maintenance window',
      };

  /// Whether Do now means anything: Anytime patches at the next check-in anyway, and the server refuses it there.
  bool get takesDoNow => this != ServerPatchMode.anytime;
}

/// Mirrors `HostStatus`. Sent as an ordinal.
enum HostStatus {
  unknown,
  online,
  offline,
  decommissioned;

  /// The key the palette and the label lookup use, matching the CSS class names the old table
  /// built from `host.Status.ToString().ToLowerInvariant()`.
  String get key => name;

  String get label => switch (this) {
        HostStatus.unknown => 'Unknown',
        HostStatus.online => 'Online',
        HostStatus.offline => 'Offline',
        HostStatus.decommissioned => 'Decommissioned',
      };
}

/// Mirrors `UpgradePathStatus`. Sent as its name.
enum UpgradePathStatus { found, notFound, failed }

/// Mirrors `UpgradeMethod`. Sent as its name.
enum UpgradeMethod { unknown, directDownload, packageManagerCommand, manualSteps, script }

/// Mirrors `PatchFailureResolution`. Sent as an ordinal, so declaration order is load-bearing.
enum PatchFailureResolution {
  outstanding,
  patchSucceeded,
  dismissed,
  scriptRepaired,
  falsePositiveAutoResolved,
  noLongerApplicable;

  String get label => switch (this) {
        PatchFailureResolution.outstanding => 'Outstanding',
        PatchFailureResolution.patchSucceeded => 'Patched Since',
        PatchFailureResolution.dismissed => 'Dismissed',
        PatchFailureResolution.scriptRepaired => 'Repaired',
        PatchFailureResolution.falsePositiveAutoResolved => 'False Positive',
        PatchFailureResolution.noLongerApplicable => 'No Longer Patched',
      };
}

/// Mirrors `AiProvider`. Sent as an ordinal.
enum AiProvider {
  anthropic,
  openAI,
  ollama,
  gooseCli,
  claudeAgentSdk,
  routed;

  String get label => switch (this) {
        AiProvider.anthropic => 'Anthropic API (Claude)',
        AiProvider.openAI => 'OpenAI',
        AiProvider.ollama => 'Local LLM (Ollama)',
        AiProvider.gooseCli => 'Goose CLI',
        AiProvider.claudeAgentSdk => 'Claude Agent SDK (this server\'s Claude subscription)',
        AiProvider.routed => 'Any provider — routed per feature (Vertex, OpenRouter, LiteLLM, Groq, …)',
      };
}

/// Mirrors `AiWireProtocol`. Sent as an ordinal, so this order is the C# declaration order and new
/// members are appended, never inserted.
enum AiWireProtocol {
  openAiChatCompletions,
  openAiResponses,
  anthropic,
  google,
  ollama;

  String get label => switch (this) {
        AiWireProtocol.openAiChatCompletions => 'OpenAI-compatible (chat/completions)',
        AiWireProtocol.openAiResponses => 'OpenAI Responses',
        AiWireProtocol.anthropic => 'Anthropic Messages',
        AiWireProtocol.google => 'Google Gemini',
        AiWireProtocol.ollama => 'Ollama',
      };

  /// The three with a provider-hosted web search tool.
  bool get hasHostedSearch =>
      this == AiWireProtocol.openAiResponses || this == AiWireProtocol.anthropic || this == AiWireProtocol.google;
}

/// Mirrors `AiAuthMode`. Sent as an ordinal.
enum AiAuthMode {
  apiKey,
  none,
  googleCloud;

  String get label => switch (this) {
        AiAuthMode.apiKey => 'API key',
        AiAuthMode.none => 'None',
        AiAuthMode.googleCloud => 'Google Cloud (Workload Identity — no key stored)',
      };
}

/// Mirrors `AiFeature`. Sent as an ordinal; in a route URL, by name.
enum AiFeature {
  scriptResearch,
  scriptRepair,
  cpeSuggestion,
  failureClassification,
  deviceInvestigation,
  containmentAdvice;

  String get label => switch (this) {
        AiFeature.scriptResearch => 'Script research',
        AiFeature.scriptRepair => 'Script repair',
        AiFeature.cpeSuggestion => 'CPE suggestion',
        AiFeature.failureClassification => 'Failure classification',
        AiFeature.deviceInvestigation => 'Device investigation',
        AiFeature.containmentAdvice => 'Containment advice',
      };

  /// The C# member name, for the `routes/{feature}` path.
  String get wireName => switch (this) {
        AiFeature.scriptResearch => 'ScriptResearch',
        AiFeature.scriptRepair => 'ScriptRepair',
        AiFeature.cpeSuggestion => 'CpeSuggestion',
        AiFeature.failureClassification => 'FailureClassification',
        AiFeature.deviceInvestigation => 'DeviceInvestigation',
        AiFeature.containmentAdvice => 'ContainmentAdvice',
      };

  String get description => switch (this) {
        AiFeature.scriptResearch =>
          'Researches an application and writes its upgrade script — the only feature that searches the web. Required.',
        AiFeature.scriptRepair =>
          'The one self-correction pass over a script that failed shellcheck/PSScriptAnalyzer. No search. Falls back to script research.',
        AiFeature.cpeSuggestion =>
          'Proposes a CPE vendor/product for the vulnerability mapping queue. No search. Falls back to script repair, then research.',
        AiFeature.failureClassification =>
          'Names why a patch failed, only when the text rules cannot tell (50 a day at most). No search, no tools. Falls back to script repair, then research.',
        AiFeature.deviceInvestigation =>
          'Writes the likely cause and fix when Kintsugi investigates an unstable device by itself. No search, no tools. Falls back to script repair, then research.',
        AiFeature.containmentAdvice =>
          'Drafts cited, display-only steps to contain a known-exploited or Critical CVE Kintsugi cannot patch (five a pass at most). Searches the web, so it falls back to script research.',
      };
}

/// Mirrors `WebSearchBackend`. Sent as an ordinal.
enum WebSearchBackend {
  none,
  ollamaWeb,
  tavily,
  brave,
  searXng;

  String get label => switch (this) {
        WebSearchBackend.none => 'None',
        WebSearchBackend.ollamaWeb => 'Ollama web search (ollama.com key)',
        WebSearchBackend.tavily => 'Tavily',
        WebSearchBackend.brave => 'Brave Search',
        WebSearchBackend.searXng => 'SearXNG (self-hosted)',
      };

  bool get needsKey => this == WebSearchBackend.ollamaWeb || this == WebSearchBackend.tavily || this == WebSearchBackend.brave;
}

/// Mirrors `AuthProvider`. Sent as an ordinal.
enum AuthProvider {
  googleWorkspace,
  microsoftEntra,
  genericOidc,
  clerk;

  String get label => switch (this) {
        AuthProvider.googleWorkspace => 'Google Workspace',
        AuthProvider.microsoftEntra => 'Microsoft Entra',
        AuthProvider.genericOidc => 'Generic OAuth2 / OIDC (Auth0, Okta, etc.)',
        AuthProvider.clerk => 'Clerk',
      };
}

/// Mirrors `AuditProvider`. Sent as an ordinal, like `AuthProvider`.
enum AuditProvider {
  datadog,
  grafanaLoki,
  googleCloudLogging,
  awsCloudWatch,
  azureMonitor,
  splunkHec,
  genericHttp;

  String get label => switch (this) {
        AuditProvider.datadog => 'Datadog',
        AuditProvider.grafanaLoki => 'Grafana Loki (Grafana Cloud or self-hosted)',
        AuditProvider.googleCloudLogging => 'Google Cloud Logging',
        AuditProvider.awsCloudWatch => 'AWS CloudWatch Logs',
        AuditProvider.azureMonitor => 'Azure Monitor (Log Analytics)',
        AuditProvider.splunkHec => 'Splunk (HTTP Event Collector)',
        AuditProvider.genericHttp => 'Other (generic HTTP endpoint)',
      };

  /// Whether the provider cannot be used without a secret. Mirrors
  /// `AuditSettings.RequiresSecret`: Loki and a generic endpoint may be unauthenticated; every
  /// other entry is a hosted service with a key. Decides whether the secret field says
  /// "required" or "optional", and nothing more — the server is what enforces it.
  bool get requiresSecret => this != AuditProvider.grafanaLoki && this != AuditProvider.genericHttp;
}

/// Mirrors `PatchingTimeUnit`. Sent as an ordinal — and this one's ordinal is read by all three
/// Rust agents (`policy.rs` parses `interval_unit` as a `u8`), so it is the clearest example of
/// why the wire format here is not ours to change.
enum PatchingTimeUnit {
  hours,
  days;

  String get label => switch (this) {
        PatchingTimeUnit.hours => 'Hours',
        PatchingTimeUnit.days => 'Days',
      };
}

/// Mirrors `AgentPackageImportOutcome`. Sent as an ordinal.
enum AgentPackageImportOutcome { imported, alreadyPublished, failed }

/// Mirrors `ScriptApprovalPublishOutcome`. Sent as its name, deliberately — see the comment on the
/// C# enum: this client reads the value straight out of the response to explain why signing did
/// not open a pull request, and an ordinal drifting as cases are reordered would be far worse than
/// an unrecognised name.
enum ScriptApprovalPublishOutcome {
  disabled,
  alreadyApproved,
  pullRequestAlreadyOpen,
  pullRequestOpened,
  failed,
  unknown,
}

/// Mirrors `RemoteControlConsent`. Sent as its name, like `UpgradePathStatus` — the C# enum carries
/// a converter. Safe there in a way it is not for the ordinal-encoded enums above, because no agent
/// reads this value at all: the agent is the one *reporting* it, as a name.
enum RemoteControlConsent {
  pending,
  granted,
  denied,
  timedOut,
  agentUnreachable,
  notRequired,
  unavailable;

  /// What the remote-control screen says happened. Phrased as the outcome rather than the state,
  /// because every one of these is something the administrator has to react to.
  String get label => switch (this) {
        RemoteControlConsent.pending => 'Waiting for the person at the keyboard to answer',
        RemoteControlConsent.granted => 'Allowed',
        RemoteControlConsent.denied => 'Refused by the person at the keyboard',
        RemoteControlConsent.timedOut => 'Nobody answered',
        RemoteControlConsent.agentUnreachable =>
          'This host is not reachable: its agent is not connected, which usually means it is asleep, '
              'switched off, or has nobody logged in',
        // A shell session, which asks nobody — see RemoteControlSessionKind.shell. Never shown as a
        // waiting state, because there is nothing to wait for.
        RemoteControlConsent.notRequired => 'Connected without asking the host',
        RemoteControlConsent.unavailable =>
          'This host cannot provide that kind of session right now: for a screen session that means '
              'nobody is logged in, so there is no desktop to share and nobody to ask',
      };
}

/// Mirrors `RemoteControlSessionKind`. A name on the wire, like [RemoteControlConsent] beside it.
enum RemoteControlSessionKind {
  screen,
  shell;

  /// What the request body carries. The server parses this case-insensitively, but it is written
  /// the way the C# member is spelled so a reader can match the two up.
  String get wireName => switch (this) {
        RemoteControlSessionKind.screen => 'Screen',
        RemoteControlSessionKind.shell => 'Shell',
      };

  String get label => switch (this) {
        RemoteControlSessionKind.screen => 'Screen control',
        RemoteControlSessionKind.shell => 'Terminal',
      };
}

/// Mirrors `CpeSubjectKind`. Ordinal on the wire, so declaration order matches the C# enum and new
/// members are appended, never inserted — see `.claude/rules/hand-mirrored-dtos.md`.
enum CpeSubjectKind {
  application,
  operatingSystem;

  String get label => switch (this) {
        CpeSubjectKind.application => 'Application',
        CpeSubjectKind.operatingSystem => 'Operating system',
      };
}

/// Mirrors `CpeMappingStatus`. Ordinal on the wire; append only.
enum CpeMappingStatus {
  unmapped,
  suggested,
  confirmed,
  notApplicable;

  String get label => switch (this) {
        CpeMappingStatus.unmapped => 'Not mapped',
        CpeMappingStatus.suggested => 'Awaiting review',
        CpeMappingStatus.confirmed => 'Mapped',
        CpeMappingStatus.notApplicable => 'Not applicable',
      };

  /// What the mapping screen says this state means for coverage. Spelled out rather than left to
  /// a colour, because "nothing has been assessed for this" is the part of the picture a
  /// vulnerability screen most easily hides.
  String get description => switch (this) {
        CpeMappingStatus.unmapped =>
          'Nothing has been assessed for this — no CPE has been confirmed, so NVD has never been asked about it.',
        CpeMappingStatus.suggested =>
          'A CPE has been proposed and confirmed to exist in NVD’s dictionary, but nothing is assessed '
              'until somebody accepts it.',
        CpeMappingStatus.confirmed => 'Assessed against NVD at every version the fleet has installed.',
        CpeMappingStatus.notApplicable =>
          'Deliberately not assessed. Excluded from the not-assessed count, because this is a decision '
              'rather than a gap.',
      };
}

/// How much the mapping queue's own evidence backs a proposed vendor and product. Computed by
/// `CpeConfidence` on the server and never stored, so it moves the moment a mapping does. Ordinal
/// on the wire; append only.
enum CpeConfidence {
  none,
  low,
  medium,
  high;

  String get label => switch (this) {
        CpeConfidence.none => '—',
        CpeConfidence.low => 'Low',
        CpeConfidence.medium => 'Medium',
        CpeConfidence.high => 'High',
      };

  /// How the Confidence column's own filter names each band.
  String get filterLabel => switch (this) {
        CpeConfidence.none => 'Nothing proposed',
        CpeConfidence.low => 'Low confidence',
        CpeConfidence.medium => 'Medium confidence',
        CpeConfidence.high => 'High confidence',
      };

  /// Reuses the mapping-status colours rather than inventing a scale: high is the green a
  /// confirmed row already has, low the red of a failed check, so the two columns read as one
  /// picture instead of two palettes.
  String get statusKey => switch (this) {
        CpeConfidence.none => 'mapping-unmapped',
        CpeConfidence.low => 'check-failed',
        CpeConfidence.medium => 'mapping-suggested',
        CpeConfidence.high => 'mapping-confirmed',
      };
}

/// Mirrors `CpeSuggestionSource`. Ordinal on the wire; append only.
enum CpeSuggestionSource {
  none,
  ai,
  dictionary,
  manual,
  aiAutoConfirmed;

  String get label => switch (this) {
        CpeSuggestionSource.none => '',
        CpeSuggestionSource.ai => 'Suggested by AI',
        CpeSuggestionSource.dictionary => 'From NVD’s dictionary',
        CpeSuggestionSource.manual => 'Entered by hand',
        CpeSuggestionSource.aiAutoConfirmed => 'Confirmed automatically',
      };
}


/// Mirrors `VulnerabilitySubjectKind` — what a finding was matched against.
///
/// Deliberately not [CpeSubjectKind], even though the first two members line up with it (and
/// their ordinals match on purpose). That one is about what a CPE mapping maps; a distribution
/// package has no CPE mapping at all — it is matched against its distribution's own advisories,
/// keyed by source-package name, with nothing for a human to confirm. Ordinal on the wire;
/// append only.
enum VulnerabilitySubjectKind {
  application,
  operatingSystem,
  operatingSystemPackage;

  String get label => switch (this) {
        VulnerabilitySubjectKind.application => 'Application',
        VulnerabilitySubjectKind.operatingSystem => 'Operating system',
        VulnerabilitySubjectKind.operatingSystemPackage => 'OS package',
      };

  /// Where the answer came from, shown beside a finding so a reader knows which claim they are
  /// looking at. The distinction is not cosmetic: a package's answer accounts for the
  /// distribution's backported fixes, and an application's does not have to.
  String get sourceLabel => switch (this) {
        VulnerabilitySubjectKind.application ||
        VulnerabilitySubjectKind.operatingSystem =>
          'Matched by version range against the National Vulnerability Database.',
        VulnerabilitySubjectKind.operatingSystemPackage =>
          'Matched against this distribution’s own security advisories, so a backported fix counts '
              'as fixed.',
      };
}

/// What one host found when it checked one baseline item. Mirrors `BaselineItemState`, which crosses
/// to this client as an **ordinal**, so the declaration order here is load-bearing: append, never
/// insert. (The agent's wire carries the member *name* instead; see `baseline.rs`.)
enum BaselineItemState {
  compliant,
  drifted,
  notApplicable,
  error;

  String get label => switch (this) {
        BaselineItemState.compliant => 'Compliant',
        BaselineItemState.drifted => 'Drifted',
        BaselineItemState.notApplicable => 'Not applicable',
        BaselineItemState.error => 'Error',
      };

  /// The [StatusChip] colour key: green, amber, muted, red.
  String get statusKey => switch (this) {
        BaselineItemState.compliant => 'up-to-date',
        BaselineItemState.drifted => 'update-available',
        BaselineItemState.notApplicable => 'mapping-not-applicable',
        BaselineItemState.error => 'patch-failed',
      };
}

/// Mirrors `SoftwareMode`: what a software title wants to be true on the hosts it is assigned to.
/// Crosses the wire as its **name** (`JsonStringEnumConverter`), in both directions, so the order
/// here is free — [wireName] is what is sent and what [softwareModeFromJson] matches.
enum SoftwareMode {
  /// Installed silently at the next hourly check-in wherever it is missing.
  required,

  /// Offered in the agent's tray (the popup on Windows, the "Install Software" menu on macOS and
  /// Linux); never installed unasked.
  selfService,

  /// Removed silently at the next hourly check-in wherever it is found.
  prohibited;

  String get wireName => switch (this) {
        SoftwareMode.required => 'Required',
        SoftwareMode.selfService => 'SelfService',
        SoftwareMode.prohibited => 'Prohibited',
      };

  String get label => switch (this) {
        SoftwareMode.required => 'Required',
        SoftwareMode.selfService => 'Self-service',
        SoftwareMode.prohibited => 'Prohibited',
      };

  /// What the mode does, in the words the Add Software dialog and the row's form show under it.
  String get description => switch (this) {
        SoftwareMode.required => 'Installed silently at the next hourly check-in where it is missing.',
        SoftwareMode.selfService =>
          'Offered in the agent\'s tray (the popup on Windows, the "Install Software" menu on macOS '
          'and Linux); installed only when a user picks it.',
        SoftwareMode.prohibited =>
          'Removed silently at the next hourly check-in where it is found, and no longer patched there.',
      };
}

/// Mirrors `SoftwareScriptState`: whether the script a title acts through can act yet. Sent as its
/// **name**.
enum SoftwareScriptState {
  /// Signed, and it supports the mode's `--install` / `--uninstall`.
  ready,

  /// Present but not signed, so no agent will run it.
  unsigned,

  /// Signed, but written before `--install` / `--uninstall` existed: the manager's script needs
  /// taking and signing again from Upgrade Scripts.
  noActionMode,

  /// No script at all: a custom title nobody has researched or written one for yet.
  missing;

  String get wireName => switch (this) {
        SoftwareScriptState.ready => 'Ready',
        SoftwareScriptState.unsigned => 'Unsigned',
        SoftwareScriptState.noActionMode => 'NoActionMode',
        SoftwareScriptState.missing => 'Missing',
      };

  String get label => switch (this) {
        SoftwareScriptState.ready => 'Ready',
        SoftwareScriptState.unsigned => 'Unsigned',
        SoftwareScriptState.noActionMode => 'No action mode',
        SoftwareScriptState.missing => 'Missing',
      };

  /// The [StatusChip] colour key: green when agents can act, amber for a script a human has to
  /// sign, red for one that does not exist.
  String get statusKey => switch (this) {
        SoftwareScriptState.ready => 'up-to-date',
        SoftwareScriptState.unsigned || SoftwareScriptState.noActionMode => 'review-sign',
        SoftwareScriptState.missing => 'check-failed',
      };
}

/// Mirrors `RestartRollout`: how far the restart policy is switched on across the fleet. Crosses the wire as its **name**
/// (`JsonStringEnumConverter`), like [RestartTreatment]. A PC with its own switch file is switched on whatever this says.
enum RestartRollout {
  /// Nothing shown and nothing restarted (the agent only logs what it would do).
  off,

  /// Reminders and warnings shown; a PC restarts only when somebody presses Restart now.
  prompts,

  /// Reminders and warnings, and the PC is restarted at the deadline, or quietly when idle in quiet hours.
  enforce;

  String get wireName => switch (this) {
        RestartRollout.off => 'Off',
        RestartRollout.prompts => 'Prompts',
        RestartRollout.enforce => 'Enforce',
      };

  String get label => switch (this) {
        RestartRollout.off => 'Off: nothing is shown or restarted',
        RestartRollout.prompts => 'Reminders only: PCs restart when the person chooses',
        RestartRollout.enforce => 'Reminders, then restart at the deadline',
      };
}

/// Mirrors `RestartTreatment`: what a department's hosts get from the restart policy instead of the standard one. Crosses
/// the wire as its **name** (`JsonStringEnumConverter`), in both directions, so [wireName] is what is sent and what the
/// mapper matches.
enum RestartTreatment {
  /// Restarted like everyone else, but told early and exactly when.
  advanceNotice,

  /// No prompts and no restarts.
  exempt;

  String get wireName => switch (this) {
        RestartTreatment.advanceNotice => 'AdvanceNotice',
        RestartTreatment.exempt => 'Exempt',
      };

  String get label => switch (this) {
        RestartTreatment.advanceNotice => 'Told the exact restart time in advance',
        RestartTreatment.exempt => 'Never restarted by Kintsugi',
      };
}

/// Where one host stands on one software title, as the host page's Install software dialog shows it.
/// Mirrors `HostSoftwareState`, which crosses as its name.
enum HostSoftwareState {
  installed,

  /// The title installs through a package manager this host does not have.
  notApplicable,

  /// An install was asked for and the host has not picked it up yet.
  requested,
  failed,
  notInstalled;

  String get wireName => switch (this) {
        HostSoftwareState.installed => 'Installed',
        HostSoftwareState.notApplicable => 'NotApplicable',
        HostSoftwareState.requested => 'Requested',
        HostSoftwareState.failed => 'Failed',
        HostSoftwareState.notInstalled => 'NotInstalled',
      };

  String get label => switch (this) {
        HostSoftwareState.installed => 'Installed',
        HostSoftwareState.notApplicable => 'N/A',
        HostSoftwareState.requested => 'Requested',
        HostSoftwareState.failed => 'Failed',
        HostSoftwareState.notInstalled => 'Not installed',
      };

  String get statusKey => switch (this) {
        HostSoftwareState.installed => 'up-to-date',
        HostSoftwareState.requested => 'update-available',
        HostSoftwareState.failed => 'patch-failed',
        HostSoftwareState.notApplicable || HostSoftwareState.notInstalled => 'unknown',
      };
}
