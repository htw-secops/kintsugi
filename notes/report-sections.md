# PR 4: report sections for a customer (feat/report-sections)

Built on a local merge of PR 441 (exposure report), PR 443 (CVE owner and control) and PR 444 (OS support report).
Needs all three merged first (441, then 443; 444 any time).

Change: three optional sections in the Autonomy Report tab. Sections and their detail boxes start unticked.
Web only (no server change). Tests: 7 new in `autonomy_test.dart` (builder and screen).

Checked: `flutter analyze` clean, all `test/presentation` tests pass, backend tests for PR 1-3 pass on the merge.
Browser (headless Chromium, not Chrome), 2026-12-18, dev web bundle from this branch: the "For a customer's questions" row shows
three unticked boxes. Ticking Operating system support adds the section with counts only (45 checked, 1 ended, 0 ending soon,
42 unknown) and a "List each operating system" box, unticked. Ticking Outstanding exploited vulnerabilities shows "could not be
read", because the dev API still runs PR 3 and has no exposure route (honest fallback, not zeros).
Not checked: the detail boxes in a browser, the PDF look with real data, the exposure and owner sections against a live API
(needs the PR 1+2 API on dev), a real fleet.
