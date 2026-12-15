import 'package:flutter/material.dart';
import 'package:flutter_bloc/flutter_bloc.dart';
import 'package:flutter_map/flutter_map.dart';
import 'package:go_router/go_router.dart';
import 'package:intl/intl.dart';
import 'package:latlong2/latlong.dart';

import '../../core/di/locator.dart';
import '../../core/router/app_router.dart';
import '../../core/theme/kintsugi_palette.dart';
import '../../core/widgets/alert_box.dart';
import '../../core/widgets/buttons.dart';
import '../../core/widgets/page_scaffold.dart';
import '../../core/widgets/text_bits.dart';
import '../../domain/entities/location.dart';
import '../../domain/usecases/location_usecases.dart';
import '../hosts/hosts_format.dart';
import 'locations_bloc.dart';

/// Where the fleet's devices are (IP-1218): the latest pin per host on an OpenStreetMap map, and one host's day of readings.
/// `/locations?host=<id>` opens straight into that host's history for today.
class LocationsScreen extends StatelessWidget {
  const LocationsScreen({super.key, this.initialHostId});

  final String? initialHostId;

  @override
  Widget build(BuildContext context) => BlocProvider(
        create: (_) => LocationsBloc(
          getLatest: locator<GetLatestLocations>(),
          getHistory: locator<GetHostLocationHistory>(),
          getSettings: locator<GetLocationSettings>(),
          initialHostId: initialHostId,
        ),
        child: const _LocationsView(),
      );
}

/// OSM's tile policy requires this attribution to be visible on the map.
const _attribution = '© OpenStreetMap contributors';
const _australia = LatLng(-25.5, 134);

String _ago(DateTime when) => hostRelativeAgo(when) ?? 'unknown';

String _localTime(DateTime when) => DateFormat('d MMM yyyy, HH:mm').format(when.toLocal());

class _LocationsView extends StatelessWidget {
  const _LocationsView();

  @override
  Widget build(BuildContext context) => BlocBuilder<LocationsBloc, LocationsState>(
        builder: (context, state) => PageScaffold(
          title: 'Locations',
          subtitle: 'Where Windows PCs last said they were, refreshed every minute. Collection is switched on in Settings > '
              'Location, or for one PC from its details on the Hosts page.',
          children: [
            if (state.error != null) AlertBox.error(state.error!),
            if (state.loading)
              const HintText('Loading…')
            else if (state.pins.isEmpty && !state.inHistory)
              const HintText('No locations yet. Nothing is collected until it is switched on, and a PC reports at its next check-in after that.'),
            SizedBox(
              height: 640,
              child: Row(
                crossAxisAlignment: CrossAxisAlignment.stretch,
                children: [
                  Expanded(child: _LocationMap(state: state)),
                  if (state.selectedHostId != null || state.inHistory) SizedBox(width: 340, child: _SidePanel(state: state)),
                ],
              ),
            ),
          ],
        ),
      );
}

class _LocationMap extends StatelessWidget {
  const _LocationMap({required this.state});

  final LocationsState state;

  @override
  Widget build(BuildContext context) {
    final palette = context.palette;
    final now = DateTime.now();
    final history = state.inHistory;

    final points = history
        ? [for (final reading in state.history) LatLng(reading.latitude, reading.longitude)]
        : [for (final pin in state.pins) LatLng(pin.reading.latitude, pin.reading.longitude)];

    // The camera is fitted by the options, so a change of what is being looked at (fleet / one host's day / first answer)
    // is a new key and a new fit, while a poll that changes nothing about that keeps the key and so the person's pan and zoom.
    final fitKey = history
        ? 'history-${state.historyHostId}-${state.historyDay}-${state.historyLoading}'
        : 'fleet-${state.loading}';

    return ClipRRect(
      borderRadius: BorderRadius.circular(8),
      child: FlutterMap(
        key: ValueKey(fitKey),
        options: MapOptions(
          initialCenter: _australia,
          initialZoom: 3.5,
          initialCameraFit: points.isEmpty
              ? null
              : CameraFit.coordinates(coordinates: points, padding: const EdgeInsets.all(72), maxZoom: 15),
          onTap: (_, _) => history ? null : context.read<LocationsBloc>().add(const LocationsHostSelected(null)),
        ),
        children: [
          // shortcut: tiles come from tile.openstreetmap.org, which sees the administrator's IP and the area viewed; OSM's tile
          // policy is for light use, so self-host tiles if use grows.
          TileLayer(
            urlTemplate: 'https://tile.openstreetmap.org/{z}/{x}/{y}.png',
            userAgentPackageName: 'au.com.htw.kintsugi',
          ),
          if (history) ..._historyLayers(palette, state) else ..._fleetLayers(context, palette, state, now),
          SimpleAttributionLayer.singleLink(
            text: _attribution,
            backgroundColor: palette.surface.withValues(alpha: 0.85),
            foregroundColor: palette.text,
          ),
        ],
      ),
    );
  }

  List<Widget> _fleetLayers(BuildContext context, KintsugiPalette palette, LocationsState state, DateTime now) {
    Color colourOf(LatestHostLocation pin) => pin.isStale(now) ? palette.muted : palette.action;
    return [
      CircleLayer(circles: [
        for (final pin in state.pins)
          CircleMarker(
            point: LatLng(pin.reading.latitude, pin.reading.longitude),
            radius: pin.reading.accuracyMetres,
            useRadiusInMeter: true,
            color: colourOf(pin).withValues(alpha: 0.15),
            borderColor: colourOf(pin).withValues(alpha: 0.6),
            borderStrokeWidth: 1,
          ),
      ]),
      MarkerLayer(markers: [
        for (final pin in state.pins)
          Marker(
            point: LatLng(pin.reading.latitude, pin.reading.longitude),
            width: 200,
            height: 64,
            alignment: Alignment.topCenter,
            child: GestureDetector(
              key: ValueKey('pin-${pin.hostId}'),
              behavior: HitTestBehavior.opaque,
              onTap: () => context.read<LocationsBloc>().add(LocationsHostSelected(pin.hostId)),
              child: Column(
                mainAxisSize: MainAxisSize.min,
                children: [
                  Container(
                    padding: const EdgeInsets.symmetric(horizontal: 8, vertical: 3),
                    decoration: BoxDecoration(
                      color: palette.surface,
                      border: Border.all(color: state.selectedHostId == pin.hostId ? palette.action : palette.border),
                      borderRadius: BorderRadius.circular(6),
                    ),
                    child: Text(
                      '${pin.label} · ${_ago(pin.reading.capturedUtc)}',
                      maxLines: 1,
                      overflow: TextOverflow.ellipsis,
                      style: TextStyle(fontSize: 11, color: pin.isStale(now) ? palette.muted : palette.text),
                    ),
                  ),
                  Icon(Icons.location_on, size: 34, color: colourOf(pin)),
                ],
              ),
            ),
          ),
      ]),
    ];
  }

  List<Widget> _historyLayers(KintsugiPalette palette, LocationsState state) {
    final readings = state.history;
    final time = DateFormat('HH:mm');
    return [
      // In time order, as the server sends them.
      PolylineLayer(polylines: [
        if (readings.length > 1)
          Polyline(
            points: [for (final r in readings) LatLng(r.latitude, r.longitude)],
            strokeWidth: 3,
            color: palette.action.withValues(alpha: 0.7),
          ),
      ]),
      MarkerLayer(markers: [
        for (final reading in readings)
          Marker(
            point: LatLng(reading.latitude, reading.longitude),
            width: 64,
            height: 34,
            alignment: Alignment.topCenter,
            child: Column(
              mainAxisSize: MainAxisSize.min,
              children: [
                Container(
                  padding: const EdgeInsets.symmetric(horizontal: 4, vertical: 1),
                  decoration: BoxDecoration(color: palette.surface, borderRadius: BorderRadius.circular(4)),
                  child: Text(time.format(reading.capturedUtc.toLocal()), style: TextStyle(fontSize: 10, color: palette.text)),
                ),
                Icon(Icons.circle, size: 10, color: palette.action),
              ],
            ),
          ),
      ]),
    ];
  }
}

class _SidePanel extends StatelessWidget {
  const _SidePanel({required this.state});

  final LocationsState state;

  @override
  Widget build(BuildContext context) {
    final palette = context.palette;
    final hostId = state.historyHostId ?? state.selectedHostId;
    final pin = state.pinFor(hostId);

    return Container(
      margin: const EdgeInsets.only(left: 16),
      padding: const EdgeInsets.all(16),
      decoration: BoxDecoration(
        color: palette.surface,
        border: Border.all(color: palette.border),
        borderRadius: BorderRadius.circular(8),
      ),
      child: SingleChildScrollView(
        child: Column(
          crossAxisAlignment: CrossAxisAlignment.stretch,
          children: [
            if (state.inHistory) _history(context, state, pin) else if (pin != null) _details(context, state, pin),
          ],
        ),
      ),
    );
  }

  Widget _row(BuildContext context, String label, Widget value) => Padding(
        padding: const EdgeInsets.only(bottom: 10),
        child: Column(
          crossAxisAlignment: CrossAxisAlignment.start,
          children: [
            Text(label.toUpperCase(), style: Theme.of(context).textTheme.labelLarge),
            const SizedBox(height: 2),
            value,
          ],
        ),
      );

  Widget _details(BuildContext context, LocationsState state, LatestHostLocation pin) {
    final reading = pin.reading;
    return Column(
      crossAxisAlignment: CrossAxisAlignment.stretch,
      children: [
        _row(context, 'Person', Text(pin.person ?? pin.hostName)),
        _row(
          context,
          'Host',
          Align(
            alignment: Alignment.centerLeft,
            child: InkWell(
              onTap: () => context.go(Routes.hostsSearch(pin.hostName)),
              child: Text(pin.hostName, style: TextStyle(color: context.palette.action, decoration: TextDecoration.underline)),
            ),
          ),
        ),
        _row(context, 'Time', Text('${_localTime(reading.capturedUtc)} (${_ago(reading.capturedUtc)})')),
        _row(context, 'Accuracy', Text('within ${reading.accuracyMetres.round()} m')),
        _row(context, 'Source', Text(locationWordLabel(reading.source))),
        _row(context, 'Status', Text(_statusText(pin.status, pin.statusDetail))),
        Row(
          children: [
            PrimaryButton(
              label: 'History',
              onPressed: () => context.read<LocationsBloc>().add(LocationsHistoryOpened(pin.hostId)),
            ),
            const SizedBox(width: 8),
            SecondaryButton(label: 'Close', onPressed: () => context.read<LocationsBloc>().add(const LocationsHostSelected(null))),
          ],
        ),
      ],
    );
  }

  Widget _history(BuildContext context, LocationsState state, LatestHostLocation? pin) {
    final day = state.historyDay ?? DateTime.now();
    final today = DateTime.now();
    final bloc = context.read<LocationsBloc>();
    return Column(
      crossAxisAlignment: CrossAxisAlignment.stretch,
      children: [
        _row(context, 'History', Text(pin?.label ?? 'This host')),
        _row(
          context,
          'Day',
          Align(
            alignment: Alignment.centerLeft,
            child: SecondaryButton(
              label: DateFormat('EEE d MMM yyyy').format(day),
              onPressed: () async {
                final picked = await showDatePicker(
                  context: context,
                  initialDate: day,
                  // The window the server keeps readings for.
                  firstDate: DateTime(today.year, today.month, today.day - state.retentionDays),
                  lastDate: today,
                );
                if (picked != null && state.historyHostId != null) {
                  bloc.add(LocationsHistoryOpened(state.historyHostId!, day: picked));
                }
              },
            ),
          ),
        ),
        if (state.historyLoading)
          const HintText('Loading…')
        else if (state.historyError != null)
          Text(state.historyError!, style: TextStyle(color: context.palette.red))
        else if (state.history.isEmpty)
          const HintText('No readings that day.')
        else
          HintText('${state.history.length} readings, joined in time order.'),
        const SizedBox(height: 12),
        SecondaryButton(label: 'Back to the fleet', onPressed: () => bloc.add(const LocationsHistoryClosed())),
      ],
    );
  }
}

String _statusText(LocationStatus? status, String? detail) {
  if (status == null) return 'No report yet';
  return detail == null || detail.isEmpty ? status.label : '${status.label}: $detail';
}
