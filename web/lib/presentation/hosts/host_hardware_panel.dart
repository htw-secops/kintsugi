import 'package:flutter/material.dart';
import 'package:intl/intl.dart';

import '../../core/di/locator.dart';
import '../../core/network/api_exception.dart';
import '../../core/widgets/alert_box.dart';
import '../../core/widgets/panel.dart';
import '../../core/widgets/text_bits.dart';
import '../../domain/entities/hardware_inventory.dart';
import '../../domain/usecases/host_usecases.dart';

/// The host page's Hardware panel (IP-1135): what the Windows agent last reported this PC is made of, and when. These
/// are the facts the Snipe-IT sync will write, so this is where to look when an asset record disagrees with a PC.
///
/// Loads itself from the single-host read, like `HostPrintersPanel`, and shows only when [GetHostHardware] is
/// registered, so a test that pumps the host page alone gets no panel rather than a locator error. The cellular and
/// monitor parts are hidden when there is nothing in them: most PCs have no modem, and a desktop with no monitor
/// attached at the last report has nothing to list.
class HostHardwarePanel extends StatefulWidget {
  const HostHardwarePanel({super.key, required this.hostId});

  final String hostId;

  static bool get available => locator.isRegistered<GetHostHardware>();

  @override
  State<HostHardwarePanel> createState() => _HostHardwarePanelState();
}

class _HostHardwarePanelState extends State<HostHardwarePanel> {
  HostHardware? _hardware;
  String? _error;

  @override
  void initState() {
    super.initState();
    _load();
  }

  @override
  void didUpdateWidget(HostHardwarePanel oldWidget) {
    super.didUpdateWidget(oldWidget);
    if (oldWidget.hostId != widget.hostId) {
      _hardware = null;
      _error = null;
      _load();
    }
  }

  Future<void> _load() async {
    final hostId = widget.hostId;
    bool current() => mounted && hostId == widget.hostId;
    try {
      final hardware = await locator<GetHostHardware>()(hostId);
      if (current()) setState(() => _hardware = hardware);
    } on ApiException catch (error) {
      if (current()) setState(() => _error = error.message);
    } catch (_) {
      if (current()) setState(() => _error = "The server's answer could not be read.");
    }
  }

  @override
  Widget build(BuildContext context) => KintsugiPanel(
        child: Padding(
          padding: const EdgeInsets.all(16),
          child: Column(
            crossAxisAlignment: CrossAxisAlignment.stretch,
            children: [
              Text('HARDWARE', style: Theme.of(context).textTheme.titleMedium),
              const SizedBox(height: 8),
              if (_error case final error?)
                AlertBox.error(error)
              else if (_hardware case final hardware?)
                ...hardwareContent(hardware)
              else
                const HintText('Loading...'),
            ],
          ),
        ),
      );
}

/// The panel's body for [hardware], split out so it can be tested without a locator.
List<Widget> hardwareContent(HostHardware hardware) {
  final office = hardware.office;
  // Where the server placed the PC, which decides whether and where its monitors are checked out in Snipe-IT (IP-1137).
  final placed = office == null
      ? const <Widget>[]
      : [
          _Fact('Office (Snipe-IT)', office.inOffice ? _officeLabel(office) : 'Not in an office', key: const Key('hardware-office')),
          HintText(office.reason),
          const SizedBox(height: 8),
        ];
  if (hardware.isEmpty) {
    return [
      ...placed,
      const HintText('Not reported yet. The Windows agent sends it at a check-in once it has been updated.'),
    ];
  }

  final machine = hardware.machine;
  final cellular = hardware.cellular;
  final monitors = hardware.monitors ?? const <HardwareMonitor>[];
  return [
    ...placed,
    if (hardware.reportedUtc case final at?)
      HintText('Reported by the agent ${DateFormat('d MMM yyyy, HH:mm').format(at.toLocal())}', key: const Key('hardware-reported')),
    if (machine != null) ...[
      const SizedBox(height: 8),
      _Fact('Manufacturer', machine.manufacturer),
      _Fact('Model', machine.model),
      _Fact('Processor', machine.cpu),
      _Fact('Memory', formatMemory(machine.memoryBytes)),
      _Fact('System disk', formatDiskSize(machine.systemDiskBytes)),
      _Fact('Battery', _yesNo(machine.batteryPresent)),
      _Fact('Domain joined', _yesNo(machine.domainJoined)),
      _Fact('Disk serials', machine.diskSerials?.join(', '), emptyText: machine.diskSerials == null ? null : 'None found'),
    ],
    if (cellular != null) ...[
      const SizedBox(height: 12),
      const _Heading('Cellular', key: Key('hardware-cellular')),
      _Fact('SIM', simStatusLabel(cellular.simStatus, cellular.readyState)),
      _Fact('Carrier', cellular.carrier),
      _Fact('Phone number', cellular.phoneNumber),
      _Fact('ICCID', cellular.iccid),
      _Fact('IMSI', cellular.imsi),
      _Fact('IMEI', cellular.imei),
      if (cellular.esimImei != null) _Fact('eSIM IMEI', cellular.esimImei),
      _Fact('EID', cellular.eid),
      _Fact('eSIM profile', esimProfileLabel(cellular.esimProfileState)),
    ],
    if (monitors.isNotEmpty) ...[
      const SizedBox(height: 12),
      const _Heading('External monitors', key: Key('hardware-monitors')),
      for (final monitor in monitors) _Fact(monitor.model ?? 'Unnamed monitor', describeMonitor(monitor)),
    ],
  ];
}

String _officeLabel(HostOffice office) {
  final location = office.locationName == null ? 'location ${office.locationId}' : '${office.locationName} (location ${office.locationId})';
  return office.network == null ? location : '$location, by ${office.network}';
}

/// RAM in binary gigabytes, the way Windows shows it (17179869184 is 16 GB).
String? formatMemory(int? bytes) => bytes == null ? null : '${(bytes / (1 << 30)).round()} GB';

/// A disk in decimal gigabytes, the way it is sold (512110190592 is 512 GB); a terabyte and over in TB.
String? formatDiskSize(int? bytes) {
  if (bytes == null) return null;
  final gb = bytes / 1e9;
  return gb >= 1000 ? '${(gb / 1000).toStringAsFixed(1)} TB' : '${gb.round()} GB';
}

/// The agent's SIM word in an administrator's words, with netsh's own ready state where it adds something.
String? simStatusLabel(String? status, String? readyState) => switch (status) {
      'installed' => 'Installed',
      'esimNoProfile' => 'eSIM present, no profile downloaded',
      'modemDisabled' => 'Cellular hardware, but no working modem in Windows (switched off, or a driver fault)',
      'notInserted' => readyState == null ? 'Not inserted' : 'Not inserted ($readyState)',
      _ => readyState,
    };

String? esimProfileLabel(String? state) => switch (state) {
      'active' => 'Active',
      'noProfile' => 'No profile',
      'present' => 'eSIM present',
      'slotEmpty' => 'Slot empty',
      _ => null,
    };

/// `DEL · 24" · 1920 × 1080 · serial ABC1234`, leaving out whatever the monitor did not say.
String describeMonitor(HardwareMonitor monitor) => [
      ?monitor.manufacturerCode,
      if (monitor.diagonalInches case final inches?) '$inches"',
      if (monitor.widthPixels != null && monitor.heightPixels != null) '${monitor.widthPixels} × ${monitor.heightPixels}',
      'serial ${monitor.serial}',
    ].join(' · ');

String? _yesNo(bool? value) => value == null ? null : (value ? 'Yes' : 'No');

class _Heading extends StatelessWidget {
  const _Heading(this.text, {super.key});

  final String text;

  @override
  Widget build(BuildContext context) => Padding(
        padding: const EdgeInsets.only(bottom: 4),
        child: Text(text.toUpperCase(), style: Theme.of(context).textTheme.labelSmall),
      );
}

class _Fact extends StatelessWidget {
  const _Fact(this.label, this.value, {this.emptyText, super.key});

  final String label;
  final String? value;

  /// Shown instead of a dash when the value is known to be empty rather than unknown.
  final String? emptyText;

  @override
  Widget build(BuildContext context) {
    final text = value == null || value!.isEmpty ? emptyText : value;
    return Padding(
      padding: const EdgeInsets.symmetric(vertical: 3),
      child: Row(
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          SizedBox(width: 140, child: Text(label, style: Theme.of(context).textTheme.bodySmall)),
          Expanded(child: text == null ? const NoValue() : Text(text)),
        ],
      ),
    );
  }
}
