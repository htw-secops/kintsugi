import 'dart:js_interop';
import 'dart:js_interop_unsafe';

import 'time_zone.dart';

/// The real [TimeZoneSource]: `Intl.DateTimeFormat().resolvedOptions().timeZone`, which every current browser answers with
/// an IANA name.
class BrowserTimeZoneSource implements TimeZoneSource {
  const BrowserTimeZoneSource();

  @override
  String? get ianaName {
    try {
      final intl = globalContext['Intl'] as JSObject;
      final format = (intl['DateTimeFormat'] as JSFunction).callAsConstructor<JSObject>();
      final options = format.callMethod<JSObject>('resolvedOptions'.toJS);
      final zone = (options['timeZone'] as JSString?)?.toDart.trim();
      return zone == null || zone.isEmpty ? null : zone;
    } on Object {
      // An engine without Intl, or one that throws: the window cannot be saved without a zone, and the panel says so.
      return null;
    }
  }
}
