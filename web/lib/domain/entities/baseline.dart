import 'package:equatable/equatable.dart';

import 'enums.dart';

/// How many hosts are in each state for one item or across a baseline. [notReported] is a host the
/// baseline applies to that has sent nothing for it yet.
class ComplianceCounts extends Equatable {
  const ComplianceCounts({
    this.compliant = 0,
    this.drifted = 0,
    this.notApplicable = 0,
    this.error = 0,
    this.notReported = 0,
  });

  final int compliant;
  final int drifted;
  final int notApplicable;
  final int error;
  final int notReported;

  @override
  List<Object?> get props => [compliant, drifted, notApplicable, error, notReported];
}

/// A row of the Baselines screen.
class BaselineSummary extends Equatable {
  const BaselineSummary({
    required this.id,
    required this.name,
    required this.latestVersion,
    required this.signedVersion,
    required this.assignedToAllWindowsHosts,
    required this.applicableHostCount,
    required this.settingCount,
    required this.totals,
    this.assignedApplicationName,
    this.role = HostRole.endUserDevice,
  });

  final String id;
  final String name;
  final int latestVersion;

  /// The version agents are given, or null while nothing is signed.
  final int? signedVersion;
  final bool assignedToAllWindowsHosts;
  final int applicableHostCount;

  /// The signed version's judged items: settings and per-person items alike.
  final int settingCount;
  final ComplianceCounts totals;

  /// The "Windows hosts with this application installed" target, or null.
  final String? assignedApplicationName;

  /// The kind of host the baseline acts on (IP-1141): which side of the screen's switch lists it. Its counts are of
  /// hosts of this role only.
  final HostRole role;

  @override
  List<Object?> get props => [
        id,
        name,
        latestVersion,
        signedVersion,
        assignedToAllWindowsHosts,
        applicableHostCount,
        settingCount,
        totals,
        assignedApplicationName,
        role,
      ];
}

/// The item kinds the server's `BaselineItemRules` accepts.
abstract final class BaselineItemKinds {
  static const setting = 'setting';
  static const fact = 'fact';

  /// One Outlook signature per signed-in person (IP-871), judged once per *person* rather than per host.
  static const outlookSignature = 'outlook-signature';

  /// Whether the PC's Google Windows device management enrolment still syncs, judged once per host.
  static const googleMdm = 'google-mdm';

  /// Whether the system volume is BitLocker-encrypted with its recovery key escrowed, judged once per host
  /// (IP-1159). Enforce turns BitLocker on, or resumes an old suspension with no restart count.
  static const bitLocker = 'bitlocker';
}

/// A `bitlocker` item's two data fields, as the server's `BaselineItemRules.ParseBitLockerData` reads them:
/// `suspendedDays=<1 to 30>;encryptionMethod=<xts-aes-128|xts-aes-256>`.
class BitLockerItemData extends Equatable {
  const BitLockerItemData({required this.suspendedDays, required this.encryptionMethod});

  static const minSuspendedDays = 1;
  static const maxSuspendedDays = 30;
  static const encryptionMethods = ['xts-aes-128', 'xts-aes-256'];
  static const defaults = BitLockerItemData(suspendedDays: 3, encryptionMethod: 'xts-aes-128');

  /// How long an indefinite suspension may last before enforce resumes it.
  final int suspendedDays;
  final String encryptionMethod;

  static final _pattern = RegExp(r'^suspendedDays=([1-9][0-9]?);encryptionMethod=([a-z0-9-]+)$');

  /// The data's two fields, or null when it is not exactly the shape the server accepts.
  static BitLockerItemData? tryParse(String? data) {
    final match = data == null ? null : _pattern.firstMatch(data);
    if (match == null) return null;
    final days = int.parse(match.group(1)!);
    final method = match.group(2)!;
    if (days < minSuspendedDays || days > maxSuspendedDays || !encryptionMethods.contains(method)) return null;
    return BitLockerItemData(suspendedDays: days, encryptionMethod: method);
  }

  /// The data string, exactly as the server writes it (`BaselineItemRules.BitLockerData`).
  String get wire => 'suspendedDays=$suspendedDays;encryptionMethod=$encryptionMethod';

  @override
  List<Object?> get props => [suspendedDays, encryptionMethod];
}

/// One item of a signed baseline document, exactly as the server's `BaselineItem` writes it.
class BaselineItem extends Equatable {
  const BaselineItem({
    required this.key,
    required this.kind,
    required this.scope,
    required this.hive,
    required this.path,
    required this.valueName,
    this.valueType,
    this.data,
    this.secret,
    this.mode,
    this.reason,
    this.signatureName,
  });

  final String key;

  /// `setting`, `fact`, `outlook-signature`, `google-mdm` or `bitlocker`: see [BaselineItemKinds].
  final String kind;

  /// `machine` or `user`.
  final String scope;
  final String hive;
  final String path;
  final String valueName;
  final String? valueType;
  final String? data;

  /// The name of the secret that supplies the value; the value itself never reaches this client.
  final String? secret;

  /// `audit` or `enforce`. Null reads as audit, which is what the agent does with it.
  final String? mode;
  final String? reason;

  /// The signature's Windows file name: an `outlook-signature` item's only, null for every other kind.
  final String? signatureName;

  bool get isSetting => kind == BaselineItemKinds.setting;

  bool get isOutlookSignature => kind == BaselineItemKinds.outlookSignature;

  bool get isGoogleMdm => kind == BaselineItemKinds.googleMdm;

  bool get isBitLocker => kind == BaselineItemKinds.bitLocker;

  /// Judged once per signed-in person rather than once per host. Decided by kind, not by [scope], as
  /// the server's `BaselineItem.IsPerPerson` is: a user-scope *setting* is still judged per host.
  bool get isPerPerson => isOutlookSignature;

  /// Has a state to count (the server's `IsJudged`). Facts are only reported.
  bool get isJudged => isSetting || isGoogleMdm || isBitLocker || isPerPerson;

  /// [mode] as shown, with the default spelt out.
  String get modeLabel => mode ?? 'audit';

  /// What the item should read, as the screen shows it.
  String get expected => isOutlookSignature
      ? '$modeLabel · per user'
      : isGoogleMdm
          ? '$modeLabel · synced in the last ${data ?? '?'} days'
          : isBitLocker
              ? _bitLockerExpected
              : secret != null
              ? 'secret: $secret'
              : '${data ?? ''} (${valueType ?? '?'})';

  /// What the item checks: `HKLM\path\valueName`, the way a reader would type it into regedit; or, for an
  /// `outlook-signature` item, the signature's name, since the values it writes are the agent's fixed list
  /// (`BaselineItemRules.SignatureWrites`); or, for a `google-mdm` or `bitlocker` item, what it is about,
  /// since what it reads is fixed in the agent.
  String get location => isOutlookSignature
      ? 'Outlook signature "${signatureName ?? ''}"'
      : isGoogleMdm
          ? 'Google device management enrolment'
          : isBitLocker
              ? 'BitLocker on the system drive'
              : '$hive\\$path${valueName.isEmpty ? '' : '\\$valueName'}';

  String get _bitLockerExpected {
    final parsed = BitLockerItemData.tryParse(data);
    return parsed == null
        ? '$modeLabel · on, key escrowed'
        : '$modeLabel · on, key escrowed · ${parsed.encryptionMethod.toUpperCase()} · '
            'resume after ${parsed.suspendedDays} day${parsed.suspendedDays == 1 ? '' : 's'} suspended';
  }

  @override
  List<Object?> get props =>
      [key, kind, scope, hive, path, valueName, valueType, data, secret, mode, reason, signatureName];
}

class BaselineVersion extends Equatable {
  const BaselineVersion({
    required this.id,
    required this.number,
    required this.document,
    required this.documentSha256,
    required this.signed,
    this.signedBy,
    this.signedUtc,
    this.createdBy,
    required this.createdUtc,
  });

  final String id;
  final int number;

  /// The canonical JSON the signature covers, byte for byte. Signing hashes *this* string.
  final String document;
  final String documentSha256;
  final bool signed;
  final String? signedBy;
  final DateTime? signedUtc;
  final String? createdBy;
  final DateTime createdUtc;

  @override
  List<Object?> get props => [id, number, document, documentSha256, signed, signedBy, signedUtc, createdBy, createdUtc];
}

class BaselineItemCompliance extends Equatable {
  const BaselineItemCompliance({required this.item, required this.counts});

  final BaselineItem item;
  final ComplianceCounts counts;

  @override
  List<Object?> get props => [item, counts];
}

class BaselineHostCompliance extends Equatable {
  const BaselineHostCompliance({
    required this.hostId,
    required this.hostname,
    required this.counts,
    this.lastCheckedUtc,
  });

  final String hostId;
  final String hostname;
  final ComplianceCounts counts;
  final DateTime? lastCheckedUtc;

  @override
  List<Object?> get props => [hostId, hostname, counts, lastCheckedUtc];
}

class BaselineDetail extends Equatable {
  const BaselineDetail({
    required this.id,
    required this.name,
    required this.assignedToAllWindowsHosts,
    required this.assignedHostNames,
    required this.versions,
    required this.items,
    required this.hosts,
    this.assignedApplicationName,
    this.assignedApplicationHostCount = 0,
    this.role = HostRole.endUserDevice,
  });

  final String id;
  final String name;
  final bool assignedToAllWindowsHosts;
  final List<String> assignedHostNames;

  /// Newest first.
  final List<BaselineVersion> versions;

  /// The signed version's items, empty until one is signed.
  final List<BaselineItemCompliance> items;
  final List<BaselineHostCompliance> hosts;

  /// The "Windows hosts with this application installed" target, or null.
  final String? assignedApplicationName;

  /// How many Windows hosts [assignedApplicationName] reaches on its own; [hosts] is the whole assignment.
  final int assignedApplicationHostCount;

  /// The kind of host the baseline acts on (IP-1141). Fixed once it exists.
  final HostRole role;

  /// "Windows host" for an end-user baseline, "Windows server" for a servers' one: how the assignment names its hosts.
  String get windowsHostNoun => role == HostRole.server ? 'Windows server' : 'Windows host';

  /// The version agents run: the newest signed one.
  BaselineVersion? get signedVersion => versions.where((v) => v.signed).firstOrNull;

  /// Whether the signed version holds an item judged per person, which is what offers the People view.
  bool get hasPerPersonItems => items.any((i) => i.item.isPerPerson);

  @override
  List<Object?> get props => [
        id,
        name,
        assignedToAllWindowsHosts,
        assignedHostNames,
        versions,
        items,
        hosts,
        assignedApplicationName,
        assignedApplicationHostCount,
        role,
      ];
}

class HostItemState extends Equatable {
  const HostItemState({
    required this.item,
    this.state,
    this.observedValue,
    this.detail,
    this.lastCheckedUtc,
    this.lastChangedUtc,
  });

  final BaselineItem item;

  /// Null until the host has reported this item. For a per-person item, the worst of the host's people.
  final BaselineItemState? state;
  final String? observedValue;
  final String? detail;
  final DateTime? lastCheckedUtc;
  final DateTime? lastChangedUtc;

  @override
  List<Object?> get props => [item, state, observedValue, detail, lastCheckedUtc, lastChangedUtc];
}

class HostFact extends Equatable {
  const HostFact({required this.key, this.value, this.lastCheckedUtc, this.lastChangedUtc});

  final String key;
  final String? value;
  final DateTime? lastCheckedUtc;
  final DateTime? lastChangedUtc;

  @override
  List<Object?> get props => [key, value, lastCheckedUtc, lastChangedUtc];
}

class BaselineHostDetail extends Equatable {
  const BaselineHostDetail({
    required this.hostId,
    required this.hostname,
    this.signedVersion,
    required this.items,
    required this.facts,
  });

  final String hostId;
  final String hostname;
  final int? signedVersion;
  final List<HostItemState> items;
  final List<HostFact> facts;

  bool get hasPerPersonItems => items.any((i) => i.item.isPerPerson);

  @override
  List<Object?> get props => [hostId, hostname, signedVersion, items, facts];
}

/// How the server matched a signed-in Windows session to a person (`HostPersonResolution.ResolvedBy`).
enum PersonResolution {
  /// The Google Credential Provider for Windows named the person's email.
  gcpw,

  /// The Windows username matched exactly one email's local part plus the configured suffix.
  username,

  /// Nobody: no match, or more than one. The row's reason says which.
  unresolved;

  String get label => switch (this) {
        PersonResolution.gcpw => 'GCPW',
        PersonResolution.username => 'Username',
        PersonResolution.unresolved => 'Unresolved',
      };
}

/// One row of a baseline's People view: one signed-in Windows session on one host, against one
/// per-person item of the served version. [state] and what follows are null until that person has
/// reported, and always for a session nobody was resolved to.
class BaselinePersonRow extends Equatable {
  const BaselinePersonRow({
    required this.hostId,
    required this.hostname,
    required this.windowsUser,
    this.email,
    required this.resolvedBy,
    this.reason,
    this.copyRenderedAtUtc,
    required this.itemKey,
    this.state,
    this.observed,
    this.detail,
    this.lastCheckedUtc,
    this.lastSeenUtc,
  });

  final String hostId;
  final String hostname;
  final String windowsUser;
  final String? email;
  final PersonResolution resolvedBy;

  /// Why the session resolved as it did, chiefly why it did not.
  final String? reason;

  /// When the source rendered this person's signature copy; null when the server holds none.
  final DateTime? copyRenderedAtUtc;
  final String itemKey;
  final BaselineItemState? state;
  final String? observed;
  final String? detail;
  final DateTime? lastCheckedUtc;

  /// When the agent last listed this session. A person's last row keeps counting for the host for up to
  /// 30 days after they sign out (IP-871), and this is how a reader tells such a row from a current one.
  final DateTime? lastSeenUtc;

  @override
  List<Object?> get props => [
        hostId,
        hostname,
        windowsUser,
        email,
        resolvedBy,
        reason,
        copyRenderedAtUtc,
        itemKey,
        state,
        observed,
        detail,
        lastCheckedUtc,
        lastSeenUtc,
      ];
}
