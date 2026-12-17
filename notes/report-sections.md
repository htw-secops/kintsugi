# PR 4: report sections for a customer (feat/report-sections)

Built on a local merge of PR 441 (exposure report), PR 443 (CVE owner and control) and PR 444 (OS support report).
Needs all three merged first (441, then 443; 444 any time).

Change: three optional sections in the Autonomy Report tab. Sections and their detail boxes start unticked.
Web only (no server change). Tests: 7 new in `autonomy_test.dart` (builder and screen).

Checked: `flutter analyze` clean, all `test/presentation` tests pass, backend tests for PR 1-3 pass on the merge.
Not checked: in a browser (dev stack not rebuilt for this PR), PDF look with real data, a real fleet.
