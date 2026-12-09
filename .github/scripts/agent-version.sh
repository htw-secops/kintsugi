#!/usr/bin/env bash
# Prints the version an agent releases under: `<major>.<minor>` from its Cargo.toml, then the number
# of commits in HEAD's history that changed what goes into its build. With --write it also stamps
# that version into the agent's Cargo.toml and its own entry in Cargo.lock, which is all the agent
# needs: it reads its version only through env!("CARGO_PKG_VERSION"), and each publish-release
# script names the archive from Cargo.toml.
#
# Why CI chooses the number: it was a hand bump in every PR that touched an agent, so any two open
# PRs on the same agent conflicted on that one line, and resolving a conflict is a push, which
# dismisses an approval on main. The server's own <Version> was moved to the image build for the
# same reason on 2026-11-24 (root CLAUDE.md, Conventions). A PR never edits the version now; only a
# deliberate major or minor change goes in Cargo.toml, and its patch number is ignored.
#
# The count is of non-merge commits reachable from HEAD that touch the release paths below, and
# that definition is what makes it safe:
#   - It only grows as main moves, because whether a commit counts depends on that commit alone, so
#     every count is a superset of its ancestors'. `--full-history` is what guarantees that: git's
#     default history simplification can follow one side of a merge and drop the other, which on
#     an unlucky merge would make the number go backwards onto a tag that already exists.
#   - It grows only when the build can have changed. A merge touching nothing but CLAUDE.md or a
#     README in the agent's tree adds no counted commit, so plan-release finds the version already
#     released and skips it. Test fixtures are left out for the same reason.
#   - Two main runs can never race to one tag with different bytes: the number is a function of
#     the commit, so two runs that compute the same version are building the same release tree.
#
# Release paths are the crate's own inputs: `keys` because the Linux agent compiles its vendor
# signing keys in with include_bytes!, and the Wayland backend's crate for Linux because it ships in
# the same archive and the same self-update. Paths an agent lacks (build.rs today) match nothing.
#
# Runs on the macOS, Windows (git bash) and Linux runners, so it uses no GNU-only flag, and its
# patterns stop at the closing quote so a CRLF checkout matches too. Needs the full history: every
# job that runs it checks out with `fetch-depth: 0`, or the count is 1.
set -euo pipefail

if [[ $# -lt 1 || $# -gt 2 || ( $# -eq 2 && $2 != --write ) ]]; then
    echo "usage: $0 <macos|windows|linux> [--write]" >&2
    exit 2
fi

platform=$1
case $platform in
    macos|windows|linux) ;;
    *) echo "unknown platform: $platform" >&2; exit 2 ;;
esac

root="$(git rev-parse --show-toplevel)"
dir="clients/${platform}-agent"
toml="$root/$dir/Cargo.toml"
lock="$root/$dir/Cargo.lock"

if [[ "$(git -C "$root" rev-parse --is-shallow-repository)" == true ]]; then
    echo "a shallow clone cannot count history: check out with fetch-depth: 0" >&2
    exit 1
fi

major_minor="$(sed -n 's/^version = "\([0-9][0-9]*\.[0-9][0-9]*\)\..*/\1/p' "$toml" | head -n 1)"
[[ -n $major_minor ]] || { echo "could not read <major>.<minor> from $toml" >&2; exit 1; }

paths=()
for p in src Cargo.toml Cargo.lock packaging assets keys build.rs; do
    paths+=("$dir/$p")
done
if [[ $platform == linux ]]; then
    paths+=(clients/linux-agent-wayland/src clients/linux-agent-wayland/Cargo.toml clients/linux-agent-wayland/Cargo.lock)
fi

count="$(git -C "$root" rev-list --count --no-merges --full-history HEAD -- "${paths[@]}")"
version="${major_minor}.${count}"

if [[ $# -eq 2 ]]; then
    # The first `version =` in Cargo.toml is [package]'s. The crate is the only `kintsugi-agent`
    # entry in its own lock file, and its version is the line after the name.
    awk -v v="$version" '!done && sub(/^version = "[^"]*"/, "version = \"" v "\"") { done = 1 } 1' "$toml" > "$toml.stamped"
    sed '/^name = "kintsugi-agent"/{n;s/^version = "[^"]*"/version = "'"$version"'"/;}' "$lock" > "$lock.stamped"
    mv "$toml.stamped" "$toml"
    mv "$lock.stamped" "$lock"
    # Checked, because a stamp that silently matched nothing would build and release the old number.
    grep -q "^version = \"$version\"" "$toml" || { echo "failed to stamp $toml" >&2; exit 1; }
    grep -A1 '^name = "kintsugi-agent"' "$lock" | grep -q "^version = \"$version\"" \
        || { echo "failed to stamp $lock" >&2; exit 1; }
fi

echo "$version"
