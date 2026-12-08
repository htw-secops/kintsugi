import 'dart:convert';
import 'dart:typed_data';

import 'package:http/http.dart' as http;

import 'api_exception.dart';
import 'unauthorized_notifier.dart';

/// The one place this app talks to the API.
///
/// Same-origin by design: nginx serves this bundle and proxies `/api` to the ASP.NET Core app
/// behind it, so every path here is relative and the session cookie rides along without any CORS
/// or credential configuration. That is also why sign-in works at all — the cookie
/// `[RequireAdminSession]` reads is set on this origin by `/signin-oidc`.
///
/// [http.Client] rather than a browser client named outright, so this file stays compilable off
/// the web target and the unit tests can hand it a fake.
class ApiClient {
  ApiClient({http.Client? httpClient, UnauthorizedNotifier? unauthorizedNotifier})
      : _http = httpClient ?? http.Client(),
        _unauthorized = unauthorizedNotifier;

  /// The route that reports whether this browser is signed in.
  ///
  /// Excluded from the 401 and 403 announcements below, and it has to be: announcing one would make
  /// the session bloc re-read this same route, which would fail again, which would announce again.
  /// A 401 from here is handled where it lands instead — see `SessionBloc`.
  static const _sessionPath = '/api/session';

  final http.Client _http;

  /// Optional so the unit tests can build a client without one. In the running application the
  /// composition root always supplies it; see `core/di/injection.dart`.
  final UnauthorizedNotifier? _unauthorized;

  Future<Object?> getJson(String path, {Map<String, String?>? query}) =>
      _send('GET', path, query: query);

  Future<Object?> postJson(String path, {Object? body}) => _send('POST', path, body: body);

  Future<Object?> putJson(String path, {Object? body}) => _send('PUT', path, body: body);

  Future<void> delete(String path) => _send('DELETE', path);

  /// A DELETE whose answer is worth reading. Beside [delete] rather than replacing it, because
  /// most of this app's deletes answer 204 and a caller that ignored a null would read the same
  /// either way — but the assessment cancel answers 202 with the run's new status, and throwing
  /// that away would make the screen wait a poll interval to learn what it had just been told.
  Future<Object?> deleteJson(String path, {Map<String, String?>? query}) =>
      _send('DELETE', path, query: query);

  /// A GET whose answer is a file rather than JSON (the collected-log zip). The same 401 and 403
  /// announcements and the same error messages as every other call, because it goes through the same
  /// [_request]; only the success path differs.
  Future<Uint8List> getBytes(String path, {Map<String, String?>? query}) async {
    final response = await _request('GET', path, query: query, accept: '*/*');
    return response.bodyBytes;
  }

  /// A POST of one file as `multipart/form-data`, read as JSON like [postJson]. For the routes that
  /// take an ASP.NET `IFormFile` (the printer driver library): [field] is the action's parameter name,
  /// and [fileName] travels as the part's filename, which the server keeps. The same 401 and 403
  /// announcements and error messages as every other call, because it goes through [_request].
  Future<Object?> postFile(String path, {required String field, required String fileName, required Uint8List bytes}) =>
      _send('POST', path, file: http.MultipartFile.fromBytes(field, bytes, filename: fileName));

  Future<Object?> _send(
    String method,
    String path, {
    Object? body,
    Map<String, String?>? query,
    http.MultipartFile? file,
  }) async {
    final response = await _request(method, path, body: body, query: query, file: file);

    if (response.body.isEmpty) return null;

    // A non-JSON body on a 2xx is almost always an nginx or proxy page rather than anything the
    // API returned — reported as such, because letting a jsonDecode failure bubble up presents a
    // parser error where the real answer is "something in front of the API answered this".
    if (!_isJson(response)) {
      throw ApiException(
        'The server answered $method $path with ${response.headers['content-type'] ?? 'no content type'} '
        'rather than JSON. Something in front of the API is most likely answering instead of it.',
        statusCode: response.statusCode,
      );
    }

    return jsonDecode(utf8.decode(response.bodyBytes));
  }

  /// Sends the request and returns the response if it was a 2xx; raises otherwise.
  Future<http.Response> _request(
    String method,
    String path, {
    Object? body,
    Map<String, String?>? query,
    String accept = 'application/json',
    http.MultipartFile? file,
  }) async {
    final uri = Uri.parse(path).replace(
      queryParameters: query == null
          ? null
          : {
              for (final entry in query.entries)
                if (entry.value != null) entry.key: entry.value!,
            },
    );

    final http.BaseRequest request;
    if (file != null) {
      // The multipart request sets its own Content-Type, boundary included.
      request = http.MultipartRequest(method, uri)..files.add(file);
    } else {
      final plain = http.Request(method, uri);
      if (body != null) {
        plain.headers['Content-Type'] = 'application/json';
        plain.body = jsonEncode(body);
      }
      request = plain;
    }
    request.headers['Accept'] = accept;

    final http.Response response;
    try {
      response = await http.Response.fromStream(await _http.send(request));
    } catch (error) {
      // A dropped connection, a DNS failure, or the browser refusing the request outright. There
      // is no status and no body to read, so say what happened rather than surfacing a
      // ClientException's own wording, which names the URL and nothing useful about the cause.
      throw ApiException('Could not reach the server ($method $path).');
    }

    if (response.statusCode == 401) {
      // Announced as well as thrown. The throw is for the caller that asked; the announcement is
      // what gets the whole application back to a sign-in screen, rather than leaving one screen
      // showing "Not signed in." as though it were a validation message.
      if (path != _sessionPath) _unauthorized?.notify();
      throw UnauthorizedApiException(_problemMessage(response) ?? 'Not signed in.');
    }

    if (response.statusCode == 403 && path != _sessionPath) {
      // `[RequireAdminSession]` answers 403 to a caller who is signed in but not on the
      // administrators list, and it judges that against the stored list on every request — so an
      // administrator removed while they are using the app keeps a valid cookie and gets this, not
      // a 401. Announced like a 401 so the session is re-read, `Session.isDenied` becomes true and
      // the router moves to the access-denied screen, rather than every screen printing
      // "Not an administrator." until the page is reloaded. Still thrown below for the caller that
      // asked. The only other 403 in the API is agent enrolment, which this client never calls.
      _unauthorized?.notify();
    }

    if (response.statusCode < 200 || response.statusCode >= 300) {
      throw ApiException(
        _problemMessage(response) ?? 'HTTP ${response.statusCode} ${response.reasonPhrase ?? ''}'.trim(),
        statusCode: response.statusCode,
        validationErrors: _validationErrors(response),
      );
    }

    return response;
  }

  static bool _isJson(http.Response response) =>
      (response.headers['content-type'] ?? '').contains('json');

  /// The human-readable half of an `application/problem+json` body, if there is one.
  static String? _problemMessage(http.Response response) {
    if (!_isJson(response)) return null;
    try {
      final decoded = jsonDecode(utf8.decode(response.bodyBytes));
      if (decoded is! Map<String, dynamic>) return null;

      // Prefer the per-field messages when there are any: "A tenant ID is required for Microsoft
      // Entra" is the answer, and the generic "One or more validation errors occurred." title
      // above it is not.
      final errors = _errorsMap(decoded);
      if (errors.isNotEmpty) {
        return errors.values.expand((messages) => messages).join(' ');
      }

      final detail = decoded['detail'];
      if (detail is String && detail.isNotEmpty) return detail;
      final title = decoded['title'];
      if (title is String && title.isNotEmpty) return title;
      return null;
    } catch (_) {
      return null;
    }
  }

  static Map<String, List<String>> _validationErrors(http.Response response) {
    if (!_isJson(response)) return const {};
    try {
      final decoded = jsonDecode(utf8.decode(response.bodyBytes));
      return decoded is Map<String, dynamic> ? _errorsMap(decoded) : const {};
    } catch (_) {
      return const {};
    }
  }

  static Map<String, List<String>> _errorsMap(Map<String, dynamic> problem) {
    final errors = problem['errors'];
    if (errors is! Map<String, dynamic>) return const {};
    return {
      for (final entry in errors.entries)
        entry.key: entry.value is List
            ? (entry.value as List).map((e) => e.toString()).toList()
            : [entry.value.toString()],
    };
  }
}
