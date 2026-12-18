#!/usr/bin/env bash
# IP-1022 -- a pull request that changes what the server or the admin UI runs must say what it
# changed, in What's new. The ATS's scripts/check-version-bump.py, ported.
#
# "What they run" is src/ (the server) and web/lib/ (the admin UI): the two halves of one deploy,
# and what an administrator sees change. Tests, docs, CI and the agents need no entry: nobody using
# the admin UI sees a test, and each agent build's own notes are on the Clients screen already
# (agent-release-notes.sh). CLAUDE.md files under src/ and web/lib/ are left out on purpose: they
# are notes for developers, not something the server runs; any other .md there still needs an entry.
# Unlike the ATS there is no version to raise: the server's is stamped
# from the commit count (CLAUDE.md, Conventions), so the entry is the whole of the rule.
#
# An entry is a new or edited JSON file under web/assets/whats_new/: one file per pull request, so
# two open at once never conflict, which is why there is no single list to add to the top of.
#
#   .github/scripts/check-whats-new.sh [base-ref]      # default: origin/main
set -euo pipefail

base="${1:-origin/main}"

runs="$(git diff --name-only "${base}...HEAD" -- src web/lib ':(exclude,glob)**/CLAUDE.md')"
if [[ -z "${runs}" ]]; then
    echo "Nothing the server or the admin UI runs has changed, so no What's new entry is needed."
    exit 0
fi

entries="$(git diff --name-only --diff-filter=AM "${base}...HEAD" -- 'web/assets/whats_new/*.json')"
if [[ -n "${entries}" ]]; then
    echo "What's new entry:"
    sed 's/^/  /' <<<"${entries}"
    exit 0
fi

count="$(wc -l <<<"${runs}" | tr -d ' ')"
cat <<EOF
This pull request changes what the server or the admin UI runs:
$(head -n 10 <<<"${runs}" | sed 's/^/  /')$( (( count > 10 )) && printf '\n  ...and %d more' $((count - 10)) )
but adds no What's new entry. Add one file to web/assets/whats_new/, named for today and what
changed, lower case, digits and dashes (2026-12-01-hosts-search.json), holding:

  {"changes": [{"kind": "new", "text": "What an administrator will notice, in a sentence or two."}]}

kind is new (a page, a field, a button), improved (it works better or reads better) or fixed.
Write it in the admin UI's own words, never which file changed. See web/CLAUDE.md, "What's new".
EOF
exit 1
