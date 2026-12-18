---
paths:
  - "src/Kintsugi.Infrastructure/**"
  - "src/Kintsugi.Application/**"
  - "approved-scripts/**"
---

# Couplings: the script-approval repository

- The script-approval token is deliberately *not* the read-only API token. The latter exists only to
  lift GitHub's anonymous rate limit and is handed to the AI research client and the agent-package
  source client as well, so reusing it would silently give both of them `contents:write` and
  `pull_requests:write` on the approval repository. Unset means signing approves locally and raises
  no pull request — the Upgrade Scripts screen says so, because the absence of an audit trail is
  otherwise only discoverable by looking for pull requests that were never opened.
- **The same separation holds when a GitHub App replaces both tokens.** `GitHubSettingsProvider`
  mints the read-side token as `GitHubTokenScope.ReadOnly` and the publisher's as
  `GitHubTokenScope.ApprovalWrite`, restricted to the approval repository. Handing the publisher's
  scope to every consumer because "it is the same App" is exactly the leak the bullet above exists
  to prevent.
- `ApprovedScriptCorpus` is the *only* description of the approval repository's layout, and both ends
  of the round trip go through it — the publisher writing an entry and the reader parsing one. A path
  or field changed on one side only means an approval that publishes fine and imports as nothing.
- GitHub's `/tarball/{ref}` nests everything under a `{owner}-{repo}-{shortsha}/` directory.
  `ReadArchiveFiles` strips that first segment; without it nothing matches `approved-scripts/` and
  the result is indistinguishable from an empty corpus.
- **The "Waiting for review on GitHub" list recognises an approval pull request by its branch**,
  `ScriptApprovalBranch.Prefix` + `<sha256 first 12>-<signer first 12>`, which the publisher names and
  `GitHubScriptApprovalSourceClient.ParseOpenPullRequests` reads. Change the branch name on one side only
  and every open approval silently drops off that list, so a signed script reads as unreviewed again.
- **The "Waiting for review on GitHub" list has a token of its own** (`GitHubSettingsSnapshot.ApprovalPullRequestsToken`). The approval
  repository is private, so listing its pull requests needs `pull_requests:read`, which neither the read-only API token nor a
  fine-grained PAT without "Pull requests: read" holds, and GitHub answers 403. With a GitHub App it is minted as
  `GitHubTokenScope.ApprovalPullRequestsRead`: `pull_requests:read` and `metadata:read` on the approval repository alone. Do not add
  `pull_requests` to `ReadOnly` (the AI research and agent-package clients hold that one) and do not read the list with the write token.
  With stored tokens it is `ApiToken`, so that PAT needs "Pull requests: read" on the approval repository.
