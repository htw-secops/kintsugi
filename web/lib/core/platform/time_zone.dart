/// The browser's own time zone, as an IANA name (`Australia/Sydney`), behind an interface.
///
/// A server's maintenance window is saved with it (IP-1130): the Kintsugi server judges the window as wall-clock time in
/// that zone, because the servers themselves run on UTC. An interface for [PageNavigator]'s reason: `package:web` is
/// unavailable under `flutter test`, so a widget that read the browser directly could not be pumped.
abstract interface class TimeZoneSource {
  /// The IANA name, or null when the browser will not say. `DateTime.timeZoneName` is no substitute: it gives an
  /// abbreviation such as "AEDT", which names an offset rather than a place and so cannot follow daylight saving.
  String? get ianaName;
}
