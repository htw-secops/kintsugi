/// One open known-exploited (CISA KEV) finding that CrowdStrike reports for a device.
class KevFinding {
  const KevFinding({
    required this.source,
    required this.cve,
    this.kb,
    this.remediation,
    this.deviceId,
    this.firstSeenUtc,
    this.compliantSinceUtc,
    this.mismatch = false,
    this.product,
    this.installedVersion,
    this.fixedVersion,
    this.handling = 'report_only',
  });

  final String source;
  final String cve;

  /// The fixing update, e.g. `KB5132061`. Null for an application finding or one with no fix yet.
  final String? kb;

  /// The source's own wording, kept as it came.
  final String? remediation;
  final String? deviceId;
  final DateTime? firstSeenUtc;

  /// When Kintsugi first saw the device COMPLIANT with this finding open: the grace period runs from here.
  final DateTime? compliantSinceUtc;

  /// FALCON_MISMATCH: Kintsugi says COMPLIANT, CrowdStrike still has it open after the grace period.
  final bool mismatch;

  /// The affected product as CrowdStrike names it ("Chrome Enterprise"); null for an operating system finding.
  final String? product;
  final String? installedVersion;

  /// The version that fixes it, when the remediation names one.
  final String? fixedVersion;

  /// `os_update` (the KB goes first), `browser` (Chrome or Edge: updated and relaunched) or `report_only`
  /// (shown here, nothing is done).
  final String handling;
}

/// What a device's page shows about known-exploited findings.
class HostKevFindings {
  const HostKevFindings({
    this.open = const [],
    this.staleDuplicates = const [],
    this.falconMismatch = false,
    this.graceHours = 48,
    this.falconSynced = true,
    this.falconState = 'ok',
    this.falconError,
    this.falconLastSyncUtc,
  });

  final List<KevFinding> open;

  /// Findings on an old record of this device (it was reinstalled): reported, never counted against it.
  final List<KevFinding> staleDuplicates;
  final bool falconMismatch;
  final int graceHours;

  /// Falcon is set up and its last sync worked. False means "nothing open" is not known to be true.
  /// Defaults to true so an older server, which does not send it, keeps the old wording.
  final bool falconSynced;

  /// `ok`, `failed` (set up, but the last sync did not work) or `not_set_up`. Defaults to `ok` for an older server.
  final String falconState;
  final String? falconError;
  final DateTime? falconLastSyncUtc;
}
