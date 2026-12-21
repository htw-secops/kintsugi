import 'dart:convert';

import 'package:flutter_test/flutter_test.dart';
import 'package:http/http.dart' as http;
import 'package:http/testing.dart';
import 'package:kintsugi_web/core/network/api_client.dart';
import 'package:kintsugi_web/core/network/api_exception.dart';
import 'package:kintsugi_web/data/models/kev_coverage_gaps_mapper.dart';
import 'package:kintsugi_web/data/repositories/kev_coverage_gaps_repository_impl.dart';

const _managed = {
  'hostId': 'h1',
  'hostname': 'workstation',
  'serial': 'EXAMPLE-001',
  'platform': 'Windows',
  'lastSeenUtc': '2026-12-17T01:00:00+01:00',
  'agentVersion': '1.2.3',
  'reasons': ['held', 'unmapped', 'future_reason'],
  'heldFindings': 1,
  'candidateCves': ['CVE-2026-12345', 'CVE-2026-23456'],
  'examples': ['Example app'],
  'futureField': true,
};

const _register = {
  'hostId': null,
  'hostname': null,
  'serial': 'EXAMPLE-002',
  'platform': null,
  'lastSeenUtc': null,
  'agentVersion': null,
  'reasons': ['missing_agent'],
  'heldFindings': 0,
  'candidateCves': [],
  'examples': [],
};

const _response = {
  'available': true,
  'registerCurrent': true,
  'syncedAtUtc': '2026-12-17T00:00:00Z',
  'validUntilUtc': '2026-12-17T00:15:00Z',
  'items': [_managed, _register],
};

void main() {
  test('earlier candidate evidence stays separate and cannot invent a current candidate', () {
    const stored = {
      'applications': 8,
      'operatingSystems': 1,
      'packages': 0,
      'candidateCves': ['CVE-2026-12345'],
    };
    read(Map<String, Object> checks) => kevCoverageGapsFromJson({
      ..._response,
      'items': [
        {..._managed, 'storedChecks': checks},
      ],
    }).items.single.storedChecks;
    final evidence = read(stored)!;
    expect(evidence.applications, 8);
    expect(evidence.operatingSystems, 1);
    expect(evidence.candidateCves, ['CVE-2026-12345']);
    final partial = {...stored, 'applications': 0, 'operatingSystems': 0};
    expect(read(partial)!.candidateCves, ['CVE-2026-12345']);
    expect(() => read({...partial, 'candidateCves': <String>[]}), throwsA(isA<ApiException>()));
    expect(() => read({...stored, 'packages': -1}), throwsA(isA<ApiException>()));
    expect(
      () => read({
        ...stored,
        'candidateCves': ['CVE-2026-88888'],
      }),
      throwsA(isA<ApiException>()),
    );
  });

  test('reads the entire review with one parameterless admin GET and retains new gap codes', () async {
    final requests = <http.Request>[];
    final api = ApiClient(
      httpClient: MockClient((request) async {
        requests.add(request);
        return http.Response(jsonEncode(_response), 200, headers: {'content-type': 'application/json'});
      }),
    );
    final result = await KevCoverageGapsRepositoryImpl(api).read();
    expect(requests.single.method, 'GET');
    expect(requests.single.url.toString(), '/api/admin/vulnerabilities/kev-coverage-gaps');
    expect(requests.single.body, isEmpty);
    expect(result, kevCoverageGapsFromJson(_response));
    expect(result.available, isTrue);
    expect(result.registerCurrent, isTrue);
    expect(result.syncedAtUtc, DateTime.utc(2026, 12, 17));
    expect(result.validUntilUtc, DateTime.utc(2026, 12, 17, 0, 15));
    final managed = result.items.first;
    expect(managed.registerOnly, isFalse);
    expect((managed.hostId, managed.hostname, managed.serial), ('h1', 'workstation', 'EXAMPLE-001'));
    expect((managed.platform, managed.agentVersion), ('Windows', '1.2.3'));
    expect(managed.lastSeenUtc, DateTime.utc(2026, 12, 17));
    expect(managed.reasons, ['held', 'unmapped', 'future_reason']);
    expect(managed.heldFindings, 1);
    expect(managed.candidateCves, ['CVE-2026-12345', 'CVE-2026-23456']);
    expect(managed.examples, ['Example app']);
    final register = result.items.last;
    expect(register.registerOnly, isTrue);
    expect(register.serial, 'EXAMPLE-002');
    expect(register.hostname, isNull);
    expect(register.lastSeenUtc, isNull);
  });

  test('unavailable assessment and unchecked enrolment can have no timestamps', () {
    final review = kevCoverageGapsFromJson({
      'available': false,
      'registerCurrent': false,
      'syncedAtUtc': null,
      'validUntilUtc': null,
      'items': [],
    });
    expect(review.available, isFalse);
    expect(review.registerCurrent, isFalse);
    expect(review.syncedAtUtc, isNull);
    expect(review.validUntilUtc, isNull);
    expect(review.items, isEmpty);
  });

  test('a managed device with no serial remains distinct from the asset register', () {
    final review = kevCoverageGapsFromJson({
      ..._response,
      'items': [
        {
          ..._managed,
          'serial': '',
          'reasons': ['missing_serial', 'recent_profiles'],
        },
        _register,
      ],
    });
    expect(review.items.first.registerOnly, isFalse);
    expect(review.items.first.reasons, ['missing_serial', 'recent_profiles']);
    expect(review.items.last.registerOnly, isTrue);
  });

  test('a missing list or malformed evidence cannot silently remove devices from the review', () {
    for (final invalid in [
      null,
      {..._response, 'items': null},
      {..._response, 'registerCurrent': 'true'},
      {..._response, 'available': null},
      {
        ..._response,
        'items': [_managed, null],
      },
      for (final bad in [
        {..._managed, 'heldFindings': -1},
        {..._managed, 'hostId': false},
        {
          ..._managed,
          'candidateCves': [123],
        },
        {
          ..._managed,
          'reasons': [''],
        },
      ])
        {
          ..._response,
          'items': [bad],
        },
    ]) {
      expect(() => kevCoverageGapsFromJson(invalid), throwsA(isA<ApiException>()));
    }
  });
}
