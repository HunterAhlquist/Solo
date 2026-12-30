#!/usr/bin/env bash
# build/verify-on-main.sh, against a throwaway repository.
set -euo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
verify() { bash "$root/build/verify-on-main.sh" "$@"; }

work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
cd "$work"

git init -q
git config user.email test@example.invalid
git config user.name test
git commit -qm "on main" --allow-empty

# Without main's history there is nothing to compare with, and that is an
# error rather than a pass: a shallow checkout must not release anything.
if output=$(verify v1.0.0 2>&1); then
    echo "Accepted a tag with no origin/main to compare against." >&2; exit 1
fi
grep -q "fetch-depth: 0" <<< "$output"

git update-ref refs/remotes/origin/main HEAD

test "$(verify v1.0.0)" = "Tag v1.0.0 is on main."

# An older commit of main is on main too.
git commit -qm "main moved on" --allow-empty
git update-ref refs/remotes/origin/main HEAD
git checkout -q HEAD~1
verify v1.0.0 >/dev/null

# A commit main never had.
git checkout -q -b unmerged
git commit -qm "unmerged work" --allow-empty
if output=$(verify v1.0.1 "refusing to publish" 2>&1); then
    echo "Accepted a tag on an unmerged branch." >&2; exit 1
fi
test "$output" = "::error::Tag v1.0.1 points at a commit that is not on main; refusing to publish."
if output=$(verify v1.0.1 2>&1); then
    echo "Accepted a tag on an unmerged branch." >&2; exit 1
fi
test "$output" = "::error::Tag v1.0.1 points at a commit that is not on main; refusing to build."

echo "Verify-on-main checks passed."
