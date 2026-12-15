import 'package:flutter/material.dart';
import 'package:flutter_bloc/flutter_bloc.dart';

import '../../core/di/locator.dart';
import '../../core/widgets/alert_box.dart';
import '../../core/widgets/buttons.dart';
import '../../core/widgets/form_bits.dart';
import '../../core/widgets/page_scaffold.dart';
import '../../core/widgets/text_bits.dart';
import '../../domain/entities/location.dart';
import '../../domain/usecases/location_usecases.dart';
import 'location_settings_bloc.dart';
import 'settings_state.dart';

/// Device location (IP-1218): whether Windows PCs report where they are, how often, and how long the readings are kept. Off
/// until switched on here, or for one PC on its Hosts page.
class LocationSettingsScreen extends StatelessWidget {
  const LocationSettingsScreen({super.key});

  @override
  Widget build(BuildContext context) => BlocProvider(
        create: (_) => LocationSettingsBloc(
          getSettings: locator<GetLocationSettings>(),
          updateSettings: locator<UpdateLocationSettings>(),
        )..add(const LocationSettingsRequested()),
        child: const _LocationForm(),
      );
}

class _LocationForm extends StatefulWidget {
  const _LocationForm();

  @override
  State<_LocationForm> createState() => _LocationFormState();
}

class _LocationFormState extends State<_LocationForm> {
  final _interval = TextEditingController();
  final _retention = TextEditingController();
  bool _enabled = false;

  @override
  void dispose() {
    _interval.dispose();
    _retention.dispose();
    super.dispose();
  }

  void _edited() => context.read<LocationSettingsBloc>().add(const LocationSettingsEdited());

  /// Driven by a listener, not the builder: a builder that assigned to a controller would fight the cursor.
  void _hydrate(LocationSettings settings) {
    _interval.text = settings.intervalMinutes.toString();
    _retention.text = settings.retentionDays.toString();
    setState(() => _enabled = settings.enabled);
  }

  void _save() => context.read<LocationSettingsBloc>().add(LocationSettingsSaveRequested(LocationSettings(
        enabled: _enabled,
        // Parsed leniently on purpose, as on the restart policy: the server holds the limits (5 to 1440 minutes, 1 to 365
        // days), and a second copy here would only drift. A blank field falls back to the server's default.
        intervalMinutes: int.tryParse(_interval.text) ?? 60,
        retentionDays: int.tryParse(_retention.text) ?? 30,
      )));

  Widget _number(TextEditingController controller, SettingsState<LocationSettings> state, String property) => SizedBox(
        width: 128,
        child: KintsugiTextField(
          controller: controller,
          keyboardType: TextInputType.number,
          enabled: !state.saving,
          errorText: state.errorFor(property),
          onChanged: (_) => _edited(),
        ),
      );

  @override
  Widget build(BuildContext context) => BlocConsumer<LocationSettingsBloc, SettingsState<LocationSettings>>(
        listenWhen: (previous, current) => previous.value != current.value && current.value != null,
        listener: (context, state) => _hydrate(state.value!),
        builder: (context, state) => PageScaffold(
          title: 'Location',
          subtitle: 'Where Windows PCs are, for finding a lost or stolen device. Each PC reports its position now and then; '
              'the Locations page shows the latest one on a map.',
          children: [
            if (state.error != null) AlertBox.error(state.error!),
            if (state.saved) const AlertBox.success('Location settings saved.'),
            const AlertBox.info(
              'Off for every PC until switched on. PCs pick up a change at their next check-in, within an hour. One PC can be '
              'switched on or off, or given its own interval, from its details on the Hosts page, whatever is chosen here.',
            ),
            SettingsFormPanel(
              children: [
                KintsugiCheckbox(
                  label: 'Collect device locations from every Windows PC',
                  value: _enabled,
                  onChanged: state.saving
                      ? (_) {}
                      : (on) {
                          setState(() => _enabled = on);
                          _edited();
                        },
                ),
                LabelledField(
                  label: 'Interval (minutes)',
                  hints: const [HintText('How often a PC reports its position, from 5 to 1440 (a day). A PC also reports after it wakes or changes network.')],
                  child: _number(_interval, state, 'IntervalMinutes'),
                ),
                LabelledField(
                  label: 'Keep readings for (days)',
                  hints: const [HintText('From 1 to 365. Older readings are deleted every day.')],
                  child: _number(_retention, state, 'RetentionDays'),
                ),
                Align(
                  alignment: Alignment.centerLeft,
                  child: PrimaryButton(label: 'Save Location Settings', busy: state.saving, onPressed: state.loading ? null : _save),
                ),
              ],
            ),
          ],
        ),
      );
}
