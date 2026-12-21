import 'package:flutter/material.dart';
import 'package:flutter_bloc/flutter_bloc.dart';

import '../../core/theme/kintsugi_palette.dart';
import '../../core/widgets/alert_box.dart';
import '../../core/widgets/buttons.dart';
import '../../core/widgets/form_bits.dart';
import '../../core/widgets/text_bits.dart';
import '../../domain/entities/wifi_network.dart';
import '../printers/printers_screen.dart' show confirmPrinterAction;
import 'wifi_bloc.dart';

/// Adds a network ([network] null) or edits one: every `SaveWifiNetworkRequest` field.
///
/// Sends [WifiSaved] to the [WifiBloc] above it and stays open until the server accepts the save, closing when
/// [WifiState.savedCount] moves. A refusal leaves everything as typed. **The password boxes start blank, also on an
/// edit**, because the server never returns one: blank on an edit keeps the stored password.
class WifiNetworkDialog extends StatefulWidget {
  const WifiNetworkDialog({super.key, this.network});

  final WifiNetwork? network;

  @override
  State<WifiNetworkDialog> createState() => _WifiNetworkDialogState();
}

class _WifiNetworkDialogState extends State<WifiNetworkDialog> {
  late final WifiNetwork? _n = widget.network;
  late final _ssid = TextEditingController(text: _n?.ssid ?? '');
  late final _password = TextEditingController();
  late final _confirm = TextEditingController();
  late final _hostNames = TextEditingController(text: (_n?.pilotHosts ?? const []).map((h) => h.name).join('\n'));
  final _replaceInput = TextEditingController();

  late WifiSecurity? _security = _n == null ? WifiSecurity.wpa2Personal : _n.security;
  late bool _hidden = _n?.hidden ?? false;
  late bool _windows = _n?.windows ?? true;
  late bool _macOs = _n?.macOs ?? true;
  late bool _linux = _n?.linux ?? true;

  /// A new network defaults to the pilot list, so nothing reaches the fleet before someone chooses it to.
  late bool _everyone = _n?.everyone ?? false;
  late final List<String> _replaces = [...?_n?.replaces];
  bool _showPassword = false;

  int? _savedCountAtSubmit;

  @override
  void initState() {
    super.initState();
    for (final c in [_ssid, _password, _confirm, _replaceInput]) {
      c.addListener(() => setState(() {}));
    }
  }

  @override
  void dispose() {
    for (final c in [_ssid, _password, _confirm, _hostNames, _replaceInput]) {
      c.dispose();
    }
    super.dispose();
  }

  static List<String> _lines(TextEditingController c) => [
        for (final line in c.text.split(RegExp(r'[\n,]')))
          if (line.trim().isNotEmpty) line.trim(),
      ];

  /// The replaces as they would be saved: the chips, plus whatever is typed and not yet added.
  List<String> get _allReplaces {
    final pending = _replaceInput.text.trim();
    return [..._replaces, if (pending.isNotEmpty && !_replaces.contains(pending)) pending];
  }

  void _addReplace() {
    final value = _replaceInput.text.trim();
    if (value.isEmpty) return;
    setState(() {
      if (!_replaces.contains(value)) _replaces.add(value);
      _replaceInput.clear();
    });
  }

  String? get _ssidProblem => _ssid.text.isEmpty ? null : wifiSsidProblem(_ssid.text);

  /// Null when the two password boxes are acceptable: an edit may leave both blank.
  String? get _passwordProblem {
    final pass = _password.text;
    if (pass.isEmpty && _confirm.text.isEmpty) return _n == null ? 'Enter a password.' : null;
    return wifiPasswordProblem(pass);
  }

  bool get _passwordsMatch => _password.text == _confirm.text;

  String? get _replacesProblem {
    final all = _allReplaces;
    if (all.length > wifiMaxReplaces) return 'At most $wifiMaxReplaces networks.';
    for (final r in all) {
      if (wifiSsidProblem(r, what: "'$r'") case final problem?) return problem;
      if (r.toLowerCase() == _ssid.text.toLowerCase()) return 'A network cannot replace itself.';
    }
    return null;
  }

  bool get _complete =>
      _ssid.text.isNotEmpty &&
      _ssidProblem == null &&
      _security != null &&
      _passwordProblem == null &&
      _passwordsMatch &&
      (_windows || _macOs || _linux) &&
      _replacesProblem == null;

  WifiNetworkDraft _draft() => WifiNetworkDraft(
        ssid: _ssid.text,
        security: _security!,
        password: _password.text,
        hidden: _hidden,
        windows: _windows,
        macOs: _macOs,
        linux: _linux,
        everyone: _everyone,
        hostNames: _lines(_hostNames),
        replaces: _allReplaces,
      );

  /// Whether this save changes what a device that already has the network writes.
  bool get _changesSignedFields {
    final n = _n;
    if (n == null) return false;
    final before = [...n.replaces]..sort();
    final after = [..._allReplaces]..sort();
    return _ssid.text != n.ssid ||
        _security != n.security ||
        _password.text.isNotEmpty ||
        _hidden != n.hidden ||
        before.join('\n') != after.join('\n');
  }

  String get _platformWords {
    final names = [if (_windows) 'Windows', if (_macOs) 'macOS', if (_linux) 'Linux'];
    return names.length <= 1 ? names.join() : '${names.sublist(0, names.length - 1).join(', ')} and ${names.last}';
  }

  Future<void> _save(WifiState state) async {
    final n = _n;
    if (n != null && n.onDevices > 0 && _changesSignedFields) {
      final ok = await confirmPrinterAction(
        context,
        title: 'Change ${n.ssid}?',
        message: "This changes '${n.ssid}' on ${n.onDevices} devices within an hour. A device can't join until the "
            'access point uses the same settings.',
        action: 'Save',
      );
      if (!ok || !mounted) return;
    }
    if (_everyone && !(n?.everyone ?? false)) {
      final ok = await confirmPrinterAction(
        context,
        title: 'Send to every device?',
        message: "Send '${_ssid.text}' to every $_platformWords device?",
        action: 'Send',
      );
      if (!ok || !mounted) return;
    }
    _savedCountAtSubmit = state.savedCount;
    context.read<WifiBloc>().add(WifiSaved(n?.id, _draft()));
  }

  @override
  Widget build(BuildContext context) => BlocConsumer<WifiBloc, WifiState>(
        listenWhen: (before, after) => before.savedCount != after.savedCount,
        listener: (context, state) {
          final submitted = _savedCountAtSubmit;
          if (submitted != null && state.savedCount > submitted) Navigator.of(context).pop();
        },
        builder: (context, state) {
          String? errorOf(String field) => state.saveFieldErrors[field]?.join(' ');
          final passwordError = (_password.text.isNotEmpty ? _passwordProblem : null) ?? errorOf('passphrase');
          final confirmError =
              _confirm.text.isNotEmpty && !_passwordsMatch ? 'The two passwords do not match.' : null;

          return AlertDialog(
            backgroundColor: context.palette.surface,
            shape: RoundedRectangleBorder(
              borderRadius: BorderRadius.circular(6),
              side: BorderSide(color: context.palette.border),
            ),
            title: Text(_n == null ? 'Add network' : 'Edit ${_n.ssid}', style: Theme.of(context).textTheme.titleLarge),
            content: SizedBox(
              width: 640,
              child: SingleChildScrollView(
                child: Column(
                  mainAxisSize: MainAxisSize.min,
                  crossAxisAlignment: CrossAxisAlignment.stretch,
                  children: [
                    if (state.saveError case final error?) ...[
                      AlertBox.error(error, key: const ValueKey('wifi-save-error')),
                      const SizedBox(height: 12),
                    ],
                    LabelledField(
                      label: 'SSID',
                      hints: const [
                        HintText('The network name, at most 32 bytes. Renaming makes devices forget the old name once they have joined.'),
                      ],
                      child: KintsugiTextField(
                        key: const ValueKey('wifi-ssid'),
                        controller: _ssid,
                        errorText: _ssidProblem ?? errorOf('ssid'),
                      ),
                    ),
                    const SizedBox(height: 12),
                    LabelledField(
                      label: 'Security',
                      hints: [
                        if (_security == WifiSecurity.wpa3Personal)
                          const HintText(
                            key: ValueKey('wifi-wpa3-note'),
                            'Macs without MDM cannot join a WPA3-only network and will report it as failed. '
                            'Use WPA2/WPA3-Personal for a mixed fleet.',
                          ),
                        if (errorOf('security') case final error?) _FieldError(error),
                      ],
                      child: KintsugiDropdown<WifiSecurity?>(
                        key: const ValueKey('wifi-security'),
                        value: _security,
                        items: <WifiSecurity?>[...WifiSecurity.values],
                        labelOf: (s) => s?.label ?? '',
                        onChanged: state.busy ? null : (s) => setState(() => _security = s),
                      ),
                    ),
                    const SizedBox(height: 12),
                    _Pair(
                      LabelledField(
                        label: 'Password',
                        hints: [
                          HintText(_n == null
                              ? '8 to 63 printable ASCII characters.'
                              : 'Leave blank to keep the current password'),
                        ],
                        child: KintsugiTextField(
                          key: const ValueKey('wifi-password'),
                          controller: _password,
                          obscureText: !_showPassword,
                          hintText: _n == null ? null : 'Leave blank to keep the current password',
                          errorText: passwordError,
                        ),
                      ),
                      LabelledField(
                        label: 'Confirm password',
                        child: KintsugiTextField(
                          key: const ValueKey('wifi-confirm'),
                          controller: _confirm,
                          obscureText: !_showPassword,
                          errorText: confirmError,
                        ),
                      ),
                    ),
                    KintsugiCheckbox(
                      key: const ValueKey('wifi-show-password'),
                      label: 'Show password',
                      value: _showPassword,
                      onChanged: (v) => setState(() => _showPassword = v),
                    ),
                    const SizedBox(height: 8),
                    SwitchListTile(
                      key: const ValueKey('wifi-hidden'),
                      contentPadding: EdgeInsets.zero,
                      title: Text("Hidden network (doesn't broadcast its name)", style: Theme.of(context).textTheme.bodyMedium),
                      value: _hidden,
                      onChanged: state.busy ? null : (v) => setState(() => _hidden = v),
                    ),
                    const SubHeadingTight('Platforms'),
                    Wrap(
                      spacing: 16,
                      children: [
                        _platform('wifi-windows', 'Windows', _windows, (v) => _windows = v, state),
                        _platform('wifi-macos', 'macOS', _macOs, (v) => _macOs = v, state),
                        _platform('wifi-linux', 'Linux', _linux, (v) => _linux = v, state),
                      ],
                    ),
                    if (!(_windows || _macOs || _linux))
                      const _FieldError('Pick at least one platform.')
                    else if (errorOf('windows') ?? errorOf('macos') ?? errorOf('linux') case final error?)
                      _FieldError(error),
                    const SizedBox(height: 12),
                    const SubHeadingTight('Send to'),
                    RadioGroup<bool>(
                      groupValue: _everyone,
                      onChanged: (v) {
                        if (!state.busy && v != null) setState(() => _everyone = v);
                      },
                      child: const Column(
                        crossAxisAlignment: CrossAxisAlignment.start,
                        children: [
                          RadioListTile<bool>(
                            key: ValueKey('wifi-send-pilot'),
                            contentPadding: EdgeInsets.zero,
                            dense: true,
                            title: Text('Pilot devices only'),
                            value: false,
                          ),
                          RadioListTile<bool>(
                            key: ValueKey('wifi-send-everyone'),
                            contentPadding: EdgeInsets.zero,
                            dense: true,
                            title: Text('Every device'),
                            value: true,
                          ),
                        ],
                      ),
                    ),
                    LabelledField(
                      label: 'Pilot devices',
                      hints: const [
                        HintText(
                          'Host names, one per line. Each must be a registered Windows, macOS or Linux device, not a '
                          'server, or nothing is saved. They get the network even when Every device is off.',
                        ),
                      ],
                      child: KintsugiTextField(
                        key: const ValueKey('wifi-hosts'),
                        controller: _hostNames,
                        minLines: 3,
                        maxLines: 8,
                        errorText: errorOf('hostnames'),
                      ),
                    ),
                    const SizedBox(height: 12),
                    LabelledField(
                      label: 'Replaces',
                      hints: [
                        const HintText('Devices forget these once they have joined this network.'),
                        if (_replacesProblem ?? errorOf('replaces') case final error?) _FieldError(error),
                      ],
                      child: Column(
                        crossAxisAlignment: CrossAxisAlignment.stretch,
                        children: [
                          if (_replaces.isNotEmpty)
                            Padding(
                              padding: const EdgeInsets.only(bottom: 6),
                              child: Wrap(
                                spacing: 6,
                                runSpacing: 4,
                                children: [
                                  for (final r in _replaces)
                                    InputChip(
                                      key: ValueKey('wifi-replace-$r'),
                                      label: Text(r),
                                      onDeleted: state.busy ? null : () => setState(() => _replaces.remove(r)),
                                    ),
                                ],
                              ),
                            ),
                          Row(
                            children: [
                              Expanded(
                                child: TextField(
                                  key: const ValueKey('wifi-replace-input'),
                                  controller: _replaceInput,
                                  onSubmitted: (_) => _addReplace(),
                                  decoration: const InputDecoration(hintText: 'An SSID, then Enter'),
                                ),
                              ),
                              const SizedBox(width: 8),
                              SecondaryButton(label: 'Add', onPressed: _replaceInput.text.trim().isEmpty ? null : _addReplace),
                            ],
                          ),
                        ],
                      ),
                    ),
                  ],
                ),
              ),
            ),
            actions: [
              SecondaryButton(label: 'Cancel', onPressed: state.busy ? null : () => Navigator.of(context).pop()),
              PrimaryButton(
                key: const ValueKey('wifi-save'),
                label: _n == null ? 'Add' : 'Save',
                busy: state.busy,
                onPressed: _complete ? () => _save(state) : null,
              ),
            ],
          );
        },
      );

  Widget _platform(String key, String label, bool value, void Function(bool) set, WifiState state) => SizedBox(
        width: 150,
        child: KintsugiCheckbox(
          key: ValueKey(key),
          label: label,
          value: value,
          onChanged: (v) {
            if (!state.busy) setState(() => set(v));
          },
        ),
      );
}

/// Two fields side by side.
class _Pair extends StatelessWidget {
  const _Pair(this.left, this.right);

  final Widget left;
  final Widget right;

  @override
  Widget build(BuildContext context) => Row(
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [Expanded(child: left), const SizedBox(width: 16), Expanded(child: right)],
      );
}

class _FieldError extends StatelessWidget {
  const _FieldError(this.message);

  final String message;

  @override
  Widget build(BuildContext context) =>
      Text(message, style: Theme.of(context).textTheme.bodySmall?.copyWith(color: context.palette.red));
}
