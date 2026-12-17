import 'package:flutter/material.dart';
import 'package:flutter_bloc/flutter_bloc.dart';

import '../../core/di/locator.dart';
import '../../core/widgets/alert_box.dart';
import '../../core/widgets/buttons.dart';
import '../../core/widgets/form_bits.dart';
import '../../core/widgets/kintsugi_table.dart';
import '../../core/widgets/page_scaffold.dart';
import '../../core/widgets/text_bits.dart';
import '../../domain/entities/snipe_it.dart';
import '../../domain/usecases/snipe_it_usecases.dart';
import 'settings_state.dart';
import 'snipe_it_bloc.dart';

/// Settings > Snipe-IT (IP-1136): this server's one Snipe-IT connection (the warranty lookup reads it too), and the
/// hourly sync that writes each Windows PC's facts into its Snipe asset, and (IP-1137) the external monitors of a PC in an
/// office into Snipe at that office's location. Vanta's layout: the form on the left, the run on
/// the right, and below them what the last run did or, in a dry run, would have done.
class SnipeItSettingsScreen extends StatelessWidget {
  const SnipeItSettingsScreen({super.key});

  @override
  Widget build(BuildContext context) => BlocProvider(
        create: (_) => SnipeItBloc(
          getSettings: locator<GetSnipeItSettings>(),
          updateSettings: locator<UpdateSnipeItSettings>(),
          getOptions: locator<GetSnipeItOptions>(),
          allowNextRun: locator<AllowNextSnipeItRun>(),
          startSync: locator<StartSnipeItSync>(),
          getSyncStatus: locator<GetSnipeItSyncStatus>(),
          parseOfficeNetworks: locator<ParseSnipeItOfficeNetworks>(),
        )..add(const SnipeItRequested()),
        child: const SnipeItForm(),
      );
}

/// The form and everything under it, without the bloc: a test pumps it under its own bloc.
class SnipeItForm extends StatefulWidget {
  const SnipeItForm({super.key});

  @override
  State<SnipeItForm> createState() => _SnipeItFormState();
}

class _SnipeItFormState extends State<SnipeItForm> {
  final _url = TextEditingController();
  final _token = TextEditingController();
  final _tabletPatterns = TextEditingController();
  bool _enabled = false;
  bool _dryRun = true;

  /// 0 is "not set": the dropdowns need a non-null value for every item.
  int _laptop = 0;
  int _desktop = 0;
  int _tablet = 0;
  int _fieldset = 0;

  /// Fact key → column; an absent key is "not sent".
  Map<String, String> _fieldMap = {};

  // Monitors (IP-1137). 0 and '' are "not set", as above.
  final _monitorPrefix = TextEditingController();
  final _newNetwork = TextEditingController();
  final _newLocationId = TextEditingController();
  final _paste = TextEditingController();
  int _monitorCategory = 0;
  int _monitorFieldset = 0;
  int _monitorStatus = 0;
  String _monitorUser = '';
  int _newLocationPick = 0;
  String? _newNetworkError;
  List<SnipeItOfficeNetwork> _networks = [];

  @override
  void dispose() {
    _url.dispose();
    _token.dispose();
    _tabletPatterns.dispose();
    _monitorPrefix.dispose();
    _newNetwork.dispose();
    _newLocationId.dispose();
    _paste.dispose();
    super.dispose();
  }

  void _hydrate(SnipeItSettings s) {
    _url.text = s.url ?? '';
    // Never repopulate the token: the server never sends it.
    _token.clear();
    _tabletPatterns.text = s.tabletPatterns.join('\n');
    setState(() {
      _enabled = s.enabled;
      _dryRun = s.dryRun;
      _laptop = s.laptopCategoryId ?? 0;
      _desktop = s.desktopCategoryId ?? 0;
      _tablet = s.tabletCategoryId ?? 0;
      _fieldset = s.fieldsetId ?? 0;
      _fieldMap = Map.of(s.fieldMap);
      _monitorCategory = s.monitorCategoryId ?? 0;
      _monitorFieldset = s.monitorFieldsetId ?? 0;
      _monitorStatus = s.monitorStatusId ?? 0;
      _monitorUser = s.monitorUserColumn ?? '';
      _networks = List.of(s.officeNetworks);
    });
    _monitorPrefix.text = s.monitorTagPrefix ?? '';
  }

  /// Adds what a paste read to the table: a network already there takes the pasted location.
  void _addPasted(SnipeItOfficeNetworkPaste paste) {
    setState(() {
      final byNetwork = {for (final n in _networks) n.network: n};
      for (final n in paste.networks) {
        byNetwork[n.network] = n;
      }
      _networks = byNetwork.values.toList();
    });
    if (paste.networks.isNotEmpty) {
      _paste.clear();
      _edited();
    }
  }

  void _addNetwork(List<SnipeItChoice> locations) {
    final network = _newNetwork.text.trim();
    final id = locations.isEmpty ? int.tryParse(_newLocationId.text.trim()) ?? 0 : _newLocationPick;
    if (network.isEmpty || id <= 0) {
      setState(() => _newNetworkError = 'Enter a network and pick its Snipe-IT location.');
      return;
    }
    if (_networks.any((n) => n.network == network)) {
      setState(() => _newNetworkError = '$network is already in the table.');
      return;
    }
    final name = locations.where((l) => l.id == id).map((l) => l.name).firstOrNull;
    setState(() {
      _networks = [..._networks, SnipeItOfficeNetwork(network, id, name)];
      _newNetworkError = null;
    });
    _newNetwork.clear();
    _newLocationId.clear();
    _edited();
  }

  void _edited() => context.read<SnipeItBloc>().add(const SnipeItEdited());

  static int? _id(int value) => value == 0 ? null : value;

  void _save() => context.read<SnipeItBloc>().add(SnipeItSaveRequested(SnipeItSettingsUpdate(
        url: _url.text.trim(),
        token: _token.text.isEmpty ? null : _token.text,
        enabled: _enabled,
        dryRun: _dryRun,
        laptopCategoryId: _id(_laptop),
        desktopCategoryId: _id(_desktop),
        tabletCategoryId: _id(_tablet),
        fieldsetId: _id(_fieldset),
        fieldMap: _fieldMap,
        tabletPatterns: [
          for (final line in _tabletPatterns.text.split('\n'))
            if (line.trim().isNotEmpty) line.trim(),
        ],
        monitorCategoryId: _id(_monitorCategory),
        monitorFieldsetId: _id(_monitorFieldset),
        monitorStatusId: _id(_monitorStatus),
        monitorTagPrefix: _monitorPrefix.text.trim().isEmpty ? null : _monitorPrefix.text.trim(),
        monitorUserColumn: _monitorUser.isEmpty ? null : _monitorUser,
        officeNetworks: _networks,
      )));

  Widget _check(String label, bool value, ValueChanged<bool> set) => KintsugiCheckbox(
        label: label,
        value: value,
        onChanged: (next) {
          setState(() => set(next));
          _edited();
        },
      );

  /// A picker over Snipe's own list. Before "Load from Snipe-IT" it offers only the stored id, so nothing is lost by
  /// saving without loading.
  Widget _picker(String label, int value, List<SnipeItChoice>? choices, ValueChanged<int> set, String property,
      SettingsState<SnipeItSettings> state) {
    final names = {for (final c in choices ?? const <SnipeItChoice>[]) c.id: c.name};
    final items = <int>{0, if (value != 0) value, ...names.keys}.toList();
    return LabelledField(
      label: label,
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          KintsugiDropdown<int>(
            value: value,
            items: items,
            labelOf: (id) => id == 0 ? 'Not set' : (names[id] == null ? 'id $id' : '${names[id]} (id $id)'),
            onChanged: (next) {
              setState(() => set(next));
              _edited();
            },
          ),
          if (state.errorFor(property) != null) HintText(state.errorFor(property)!),
        ],
      ),
    );
  }

  /// A location's label: Snipe's name when the list is loaded, else the label stored with it, else its id.
  static String _locationLabel(int id, String? stored, List<SnipeItChoice> locations) {
    final name = locations.where((l) => l.id == id).map((l) => l.name).firstOrNull ?? stored;
    return name == null ? 'id $id' : '$name (id $id)';
  }

  Widget _networkRow(SnipeItOfficeNetwork entry, List<SnipeItChoice> locations) => Padding(
        padding: const EdgeInsets.symmetric(vertical: 2),
        child: Row(
          children: [
            SizedBox(width: 150, child: Text(entry.network)),
            const SizedBox(width: 8),
            Expanded(
              child: locations.isEmpty
                  ? Text(_locationLabel(entry.locationId, entry.locationName, locations))
                  : KintsugiDropdown<int>(
                      value: entry.locationId,
                      items: <int>{entry.locationId, ...locations.map((l) => l.id)}.toList(),
                      labelOf: (id) => _locationLabel(id, id == entry.locationId ? entry.locationName : null, locations),
                      onChanged: (id) {
                        final name = locations.where((l) => l.id == id).map((l) => l.name).firstOrNull;
                        setState(() => _networks = [
                              for (final n in _networks) n.network == entry.network ? SnipeItOfficeNetwork(n.network, id, name) : n,
                            ]);
                        _edited();
                      },
                    ),
            ),
            IconButton(
              tooltip: 'Remove ${entry.network}',
              icon: const Icon(Icons.close, size: 18),
              onPressed: () {
                setState(() => _networks = [for (final n in _networks) if (n.network != entry.network) n]);
                _edited();
              },
            ),
          ],
        ),
      );

  List<Widget> _monitorSection(SnipeItState state, SnipeItSettings? settings, SnipeItOptions? options) {
    final locations = options?.locations ?? const <SnipeItChoice>[];
    final paste = state.paste;
    return [
      const SizedBox(height: 16),
      const SubHeadingTight('Monitors'),
      const HintText('The external monitors of a PC in an office are recorded in Snipe-IT and checked out to that '
          'office\'s location. A PC elsewhere leaves its monitors as they are. Nothing is synced until the category, '
          'fieldset, status and tag prefix are set.'),
      if (settings != null && !settings.officeAddressesSaved)
        const AlertBox.info('No office internet addresses are saved on the Printers page, so no PC counts as in an '
            'office and no monitor is synced. Add them there.'),
      const SizedBox(height: 8),
      _picker('Monitor category', _monitorCategory, options?.categories, (v) => _monitorCategory = v, 'MonitorCategoryId',
          state.settings),
      _picker('Fieldset for new monitor models', _monitorFieldset, options?.fieldsets, (v) => _monitorFieldset = v,
          'MonitorFieldsetId', state.settings),
      _picker('Status for new monitors', _monitorStatus, options?.statusLabels, (v) => _monitorStatus = v,
          'MonitorStatusId', state.settings),
      LabelledField(
        label: 'Monitor asset tag prefix',
        child: KintsugiTextField(
          controller: _monitorPrefix,
          errorText: state.settings.errorFor('MonitorTagPrefix'),
          onChanged: (_) => _edited(),
        ),
      ),
      const HintText('A monitor\'s name and tag are the prefix, a dash and its serial.'),
      _monitorUserRow(options?.fields, state.settings),
      const HintText('A serial Snipe-IT holds in another category (a PC, say) is skipped and listed, never overwritten. '
          'A monitor checked out to someone or somewhere else is not moved: check it in in Snipe-IT first.'),
      const SizedBox(height: 16),
      const SubHeadingTight('Office networks'),
      const HintText('Which office a PC is in: its LAN address in one of these networks, once its internet address is '
          'one of the Printers page\'s office addresses. The longest match wins. The location is where its monitors '
          'are checked out to.'),
      if (state.settings.errorFor('OfficeNetworks') != null) AlertBox.error(state.settings.errorFor('OfficeNetworks')!),
      const SizedBox(height: 8),
      if (_networks.isEmpty) const HintText('No office networks yet.'),
      for (final entry in _networks) _networkRow(entry, locations),
      const SizedBox(height: 8),
      Row(
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          SizedBox(
            width: 150,
            child: KintsugiTextField(controller: _newNetwork, hintText: '192.0.2.0/24'),
          ),
          const SizedBox(width: 8),
          Expanded(
            child: locations.isEmpty
                ? KintsugiTextField(controller: _newLocationId, hintText: 'Snipe-IT location id')
                : KintsugiDropdown<int>(
                    value: _newLocationPick,
                    items: [0, ...locations.map((l) => l.id)],
                    labelOf: (id) => id == 0 ? 'Pick a location' : _locationLabel(id, null, locations),
                    onChanged: (id) => setState(() => _newLocationPick = id),
                  ),
          ),
          const SizedBox(width: 8),
          SecondaryButton(label: 'Add', onPressed: () => _addNetwork(locations)),
        ],
      ),
      if (_newNetworkError != null) HintText(_newNetworkError!),
      const SizedBox(height: 12),
      LabelledField(
        label: 'Paste networks (network = location id, one per line)',
        child: KintsugiTextField(controller: _paste, minLines: 3, maxLines: 12),
      ),
      const HintText('Each line is network = location id, with an optional # label after it. The NinjaOne script\'s '
          'own table can be pasted as it is. Lines are added to the table above; nothing is saved until Save Settings.'),
      Align(
        alignment: Alignment.centerLeft,
        child: SecondaryButton(
          label: 'Add Pasted Lines',
          busy: state.pasting,
          onPressed: () => context.read<SnipeItBloc>().add(SnipeItOfficeNetworksPasted(_paste.text)),
        ),
      ),
      if (state.pasteError != null) AlertBox.error(state.pasteError!),
      if (paste != null) ...[
        HintText('${paste.networks.length} added from the last paste, ${paste.refused.length} refused.'),
        for (final line in paste.refused) Text('Line ${line.lineNumber}: ${line.line}: ${line.reason}'),
      ],
    ];
  }

  Widget _monitorUserRow(List<SnipeItCustomField>? fields, SettingsState<SnipeItSettings> state) {
    final names = {for (final f in fields ?? const <SnipeItCustomField>[]) f.dbColumnName: f.name};
    final items = <String>{'', if (_monitorUser.isNotEmpty) _monitorUser, ...names.keys}.toList();
    return LabelledField(
      label: 'Field for the monitor\'s user',
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          KintsugiDropdown<String>(
            value: _monitorUser,
            items: items,
            labelOf: (column) => column.isEmpty ? 'Not sent' : (names[column] == null ? column : '${names[column]} ($column)'),
            onChanged: (next) {
              setState(() => _monitorUser = next);
              _edited();
            },
          ),
          if (state.errorFor('MonitorUserColumn') != null) HintText(state.errorFor('MonitorUserColumn')!),
        ],
      ),
    );
  }

  Widget _fieldRow(SnipeItFact fact, List<SnipeItCustomField>? fields) {
    final current = _fieldMap[fact.key] ?? '';
    final names = {for (final f in fields ?? const <SnipeItCustomField>[]) f.dbColumnName: f.name};
    final items = <String>{'', if (current.isNotEmpty) current, ...names.keys}.toList();
    return LabelledField(
      label: fact.label,
      child: KintsugiDropdown<String>(
        value: current,
        items: items,
        labelOf: (column) => column.isEmpty ? 'Not sent' : (names[column] == null ? column : '${names[column]} ($column)'),
        onChanged: (next) {
          setState(() {
            _fieldMap = Map.of(_fieldMap);
            if (next.isEmpty) {
              _fieldMap.remove(fact.key);
            } else {
              _fieldMap[fact.key] = next;
            }
          });
          _edited();
        },
      ),
    );
  }

  @override
  Widget build(BuildContext context) => BlocListener<SnipeItBloc, SnipeItState>(
        // Each paste the server read is added to the table once.
        listenWhen: (previous, current) => current.pasteCount != previous.pasteCount && current.paste != null,
        listener: (context, state) => _addPasted(state.paste!),
        child: _form(context),
      );

  Widget _form(BuildContext context) => BlocConsumer<SnipeItBloc, SnipeItState>(
        // Hydrate on the first read and after a save only, so "Refresh Status" and a finished run keep an edit in
        // progress.
        listenWhen: (previous, current) =>
            current.settings.value != null &&
            (previous.settings.value == null || (current.settings.saved && !previous.settings.saved)),
        listener: (context, state) => _hydrate(state.settings.value!),
        builder: (context, state) {
          final settings = state.settings.value;
          final options = state.options;
          return PageScaffold(
            title: 'Snipe-IT',
            subtitle: 'This server\'s one Snipe-IT connection, and the hourly sync that keeps each Windows PC\'s '
                'Snipe-IT asset up to date from what its agent reports. The warranty lookup reads the same '
                'connection. Macs are left to their own sync.',
            children: [
              if (state.settings.error != null) AlertBox.error(state.settings.error!),
              if (state.settings.saved) const AlertBox.success('Settings saved.'),
              SettingsColumns(
                form: SettingsFormPanel(
                  children: [
                    const SubHeadingTight('Connection'),
                    LabelledField(
                      label: 'Address (https://…)',
                      child: KintsugiTextField(
                        controller: _url,
                        errorText: state.settings.errorFor('Url'),
                        onChanged: (_) => _edited(),
                      ),
                    ),
                    LabelledField(
                      label: 'API token',
                      child: KintsugiTextField(
                        controller: _token,
                        obscureText: true,
                        hintText: settings?.hasToken ?? false ? 'Stored — leave blank to keep it' : null,
                        errorText: state.settings.errorFor('Token'),
                        onChanged: (_) => _edited(),
                      ),
                    ),
                    const HintText(
                      'Use a token from a Snipe-IT user that can view, create and edit assets and create models and '
                      'manufacturers, and nothing else. Changing the address to another server drops the stored token, '
                      'so enter the token for the new one too.',
                    ),
                    const SizedBox(height: 8),
                    _check('Sync Windows PCs to Snipe-IT every hour', _enabled, (v) => _enabled = v),
                    _check('Dry run: plan only, write nothing', _dryRun, (v) => _dryRun = v),
                    const HintText(
                      'A dry run stores what it would change below. Compare it with what is in Snipe-IT now before '
                      'switching dry run off.',
                    ),
                    const SizedBox(height: 16),
                    const SubHeadingTight('New PC models'),
                    const HintText(
                      'The sync never creates a PC: one Snipe-IT does not have is listed under "Not in Snipe-IT" for a '
                      'technician to record with its sticker tag. These settings are for a PC already in Snipe-IT '
                      'whose model changed (more RAM, a bigger disk) to a model Snipe-IT does not have yet.',
                    ),
                    Align(
                      alignment: Alignment.centerLeft,
                      child: SecondaryButton(
                        label: 'Load from Snipe-IT',
                        busy: state.optionsLoading,
                        onPressed: settings?.isConnected ?? false
                            ? () => context.read<SnipeItBloc>().add(const SnipeItOptionsRequested())
                            : null,
                      ),
                    ),
                    if (state.optionsError != null) AlertBox.error(state.optionsError!),
                    if (!(settings?.isConnected ?? false))
                      const HintText('Save the address and token first; the lists come from Snipe-IT itself.'),
                    const SizedBox(height: 8),
                    _picker('Laptop category', _laptop, options?.categories, (v) => _laptop = v, 'LaptopCategoryId',
                        state.settings),
                    _picker('Desktop category', _desktop, options?.categories, (v) => _desktop = v,
                        'DesktopCategoryId', state.settings),
                    _picker('Tablet category', _tablet, options?.categories, (v) => _tablet = v, 'TabletCategoryId',
                        state.settings),
                    _picker('Fieldset for new models', _fieldset, options?.fieldsets, (v) => _fieldset = v,
                        'FieldsetId', state.settings),
                    const HintText(
                      'The sync never changes the tag, location, status or checkout of a PC\'s asset.',
                    ),
                    LabelledField(
                      label: 'Tablet models (one per line)',
                      child: KintsugiTextField(
                        controller: _tabletPatterns,
                        minLines: 3,
                        maxLines: 10,
                        errorText: state.settings.errorFor('TabletPatterns'),
                        onChanged: (_) => _edited(),
                      ),
                    ),
                    const HintText('A model whose name contains one of these is a tablet; otherwise a battery '
                        'makes it a laptop and none a desktop.'),
                    const SizedBox(height: 16),
                    const SubHeadingTight('Fields'),
                    const HintText('Which Snipe-IT custom field each fact is written to. A fact the PC could not '
                        'report is never written, so it never clears a field.'),
                    const SizedBox(height: 8),
                    for (final fact in settings?.facts ?? const <SnipeItFact>[]) _fieldRow(fact, options?.fields),
                    if (state.settings.errorFor('FieldMap') != null) AlertBox.error(state.settings.errorFor('FieldMap')!),
                    ..._monitorSection(state, settings, options),
                    const SizedBox(height: 8),
                    Align(
                      alignment: Alignment.centerLeft,
                      child: PrimaryButton(
                        label: 'Save Settings',
                        busy: state.settings.saving,
                        onPressed: state.settings.loading ? null : _save,
                      ),
                    ),
                  ],
                ),
                aside: SnipeItRunPanel(state: state),
              ),
              if (settings?.lastRun != null) SnipeItLastRun(report: settings!.lastRun!),
            ],
          );
        },
      );
}

/// Sync now, the breaker's override, and how the last run went in numbers.
class SnipeItRunPanel extends StatelessWidget {
  const SnipeItRunPanel({super.key, required this.state});

  final SnipeItState state;

  @override
  Widget build(BuildContext context) {
    final settings = state.settings.value;
    final report = settings?.lastRun;
    final bloc = context.read<SnipeItBloc>();
    return SettingsAside(
      title: 'Sync',
      children: [
        if (settings != null && !settings.enabled) const HintText('Switched off.'),
        if (settings != null && settings.enabled)
          HintText(settings.dryRun ? 'On, in dry run: nothing is written.' : 'On: writes to Snipe-IT.'),
        const SizedBox(height: 8),
        PrimaryButton(
          label: 'Sync Now',
          busy: state.sync.running,
          onPressed: settings?.enabled ?? false ? () => bloc.add(const SnipeItSyncRequested()) : null,
        ),
        if (state.sync.running) const HintText('Running. A run is paced to spare Snipe-IT, so it takes minutes.'),
        if (state.syncError != null) AlertBox.error(state.syncError!),
        const SizedBox(height: 12),
        if (report == null)
          const HintText('No run yet.')
        else ...[
          LocalTimestamp(report.atUtc),
          const SizedBox(height: 4),
          if (report.error != null) AlertBox.error(report.error!),
          Text(report.dryRun ? 'Dry run: would have' : 'Last run'),
          Text('${report.updated} updated, ${report.unchanged} unchanged, ${report.notInSnipe} not in Snipe-IT, '
              '${report.skipped.length} skipped, ${report.failed} failed, of ${report.hosts} Windows PCs'),
          if (report.monitors != null) ...[
            const SizedBox(height: 4),
            Text(report.monitors!.note ??
                'Monitors: ${report.monitors!.created} created, ${report.monitors!.updated} updated, '
                    '${report.monitors!.checkedOut} checked out, ${report.monitors!.unchanged} unchanged, of '
                    '${report.monitors!.monitors} seen on ${report.monitors!.hostsInOffice} PCs in an office '
                    '(${report.monitors!.hostsNotInOffice} PCs elsewhere left alone)'),
          ],
          if (report.breaker != null) ...[
            const SizedBox(height: 4),
            HintText(
              'Change breaker: ${report.breaker!.changed} of ${report.breaker!.matched} matched assets change and '
              '${report.breaker!.creating} of ${report.breaker!.hosts} PCs and monitors in scope get a new monitor '
              'asset (limit ${report.breaker!.limitPercent}% of each, and no new assets when nothing matched)'
              '${report.breaker!.tripped ? (report.breaker!.overridden ? ', allowed once' : ', tripped') : ''}.',
            ),
          ],
        ],
        const SizedBox(height: 12),
        if (settings?.allowNextRun ?? false)
          const AlertBox.info('The next real run will write past the change breaker.')
        else
          SecondaryButton(
            label: 'Allow This Run Once',
            onPressed: settings == null ? null : () => bloc.add(const SnipeItAllowNextRunRequested()),
          ),
        const HintText('For the first real run, or a bulk change you mean: lets the next run change more than '
            'a tenth of the matched assets, or create monitor assets past the limit.'),
        const SizedBox(height: 12),
        SecondaryButton(
          label: 'Refresh Status',
          busy: state.settings.loading,
          onPressed: () => bloc.add(const SnipeItRequested()),
        ),
      ],
    );
  }
}

/// The plan (or what was written), one row per field, and every skip, failure and warning with its reason.
class SnipeItLastRun extends StatelessWidget {
  const SnipeItLastRun({super.key, required this.report});

  final SnipeItRunReport report;

  @override
  Widget build(BuildContext context) => Column(
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          const SizedBox(height: 16),
          SubHeadingTight(report.dryRun ? 'What a real run would change' : 'What the last run changed'),
          if (report.planTruncated) const HintText('Only the first 500 assets are listed.'),
          if (report.plan.isEmpty)
            const HintText('Nothing to change.')
          else
            KintsugiTable(
              minWidth: 900,
              columns: const [
                TableColumnSpec(label: 'Host', width: FlexColumnWidth(1.2)),
                TableColumnSpec(label: 'Asset', width: FlexColumnWidth(0.8)),
                TableColumnSpec(label: 'Field', width: FlexColumnWidth(1.2)),
                TableColumnSpec(label: 'In Snipe-IT now', width: FlexColumnWidth(2)),
                TableColumnSpec(label: 'Written', width: FlexColumnWidth(2)),
              ],
              rows: [
                for (final asset in report.plan)
                  for (final change in asset.changes)
                    KintsugiTableRow(cells: [
                      Text(asset.isMonitor ? '${asset.hostname}: monitor ${asset.serial}' : asset.hostname,
                          overflow: TextOverflow.ellipsis),
                      Text(asset.assetId == null ? 'new' : '${asset.assetId}'),
                      Text(change.field),
                      change.oldValue == null ? const NoValue() : Text(change.oldValue!),
                      change.newValue == null ? const NoValue() : Text(change.newValue!),
                    ]),
              ],
            ),
          const SizedBox(height: 16),
          SubHeadingTight('Not in Snipe-IT (${report.notInSnipe})'),
          if (report.notInSnipe == 0)
            const HintText('Every Windows PC with a usable serial number has an asset in Snipe-IT.')
          else ...[
            const HintText('No Snipe-IT asset has these serial numbers. The sync never creates a PC: record each one in '
                'Snipe-IT with its sticker tag, and the next run fills in the rest.'),
            if (report.notInSnipeHosts.length < report.notInSnipe)
              HintText('Only the first ${report.notInSnipeHosts.length} are listed.'),
            KintsugiTable(
              minWidth: 600,
              columns: const [
                TableColumnSpec(label: 'Host', width: FlexColumnWidth(1.2)),
                TableColumnSpec(label: 'Serial number', width: FlexColumnWidth(1.2)),
                TableColumnSpec(label: 'Last check-in', width: FlexColumnWidth(1)),
              ],
              rows: [
                for (final pc in report.notInSnipeHosts)
                  KintsugiTableRow(cells: [
                    Text(pc.hostname, overflow: TextOverflow.ellipsis),
                    Text(pc.serial, overflow: TextOverflow.ellipsis),
                    LocalTimestamp(pc.lastSeenUtc),
                  ]),
              ],
            ),
          ],
          if (report.statusCounts.isNotEmpty) ...[
            const SizedBox(height: 16),
            const SubHeadingTight('Snipe-IT status of the matched PCs'),
            const HintText('Read only: nothing is removed because of a status. Use it to decide which statuses mean a PC is '
                'finished with.'),
            for (final status in (report.statusCounts.entries.toList()..sort((a, b) => b.value.compareTo(a.value))))
              Text('${status.key}: ${status.value}'),
          ],
          if (report.statusHosts.isNotEmpty) ...[
            const SizedBox(height: 16),
            SubHeadingTight('Not in use according to Snipe-IT (${report.statusHosts.length})'),
            const HintText('Retired, lost, pending disposal or wipe, defective. A PC here that still checks in is worth a look.'),
            KintsugiTable(
              minWidth: 600,
              columns: const [
                TableColumnSpec(label: 'Host', width: FlexColumnWidth(1.2)),
                TableColumnSpec(label: 'Snipe-IT status', width: FlexColumnWidth(1.4)),
                TableColumnSpec(label: 'Last check-in', width: FlexColumnWidth(1)),
              ],
              rows: [
                for (final pc in report.statusHosts)
                  KintsugiTableRow(cells: [
                    Text(pc.hostname, overflow: TextOverflow.ellipsis),
                    Text(pc.status, overflow: TextOverflow.ellipsis),
                    LocalTimestamp(pc.lastSeenUtc),
                  ]),
              ],
            ),
          ],
          if (report.skipped.isNotEmpty) ...[
            const SizedBox(height: 16),
            SubHeadingTight('Skipped (${report.skipped.length})'),
            for (final skip in report.skipped)
              Text(skip.isMonitor
                  ? '${skip.hostname}: monitor ${skip.serial}: ${skip.reason}'
                  : '${skip.hostname} (${skip.serial}): ${skip.reason}'),
          ],
          if (report.failures.isNotEmpty) ...[
            const SizedBox(height: 16),
            SubHeadingTight('Failed (${report.failures.length})'),
            for (final failure in report.failures) Text(failure),
          ],
          if (report.warnings.isNotEmpty) ...[
            const SizedBox(height: 16),
            SubHeadingTight('Warnings (${report.warnings.length})'),
            for (final warning in report.warnings) Text(warning),
          ],
        ],
      );
}
