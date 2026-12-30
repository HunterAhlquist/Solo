#!/usr/bin/env bash
# Prints the stable release a tag is measured against: the nearest earlier
# `v*` tag without a prerelease suffix that HEAD descends from. Prints nothing
# when there is none, which is the first release of the series.
#
# It is what an unchanged component's manifest entry is carried forward from,
# and what build/release-inputs.sh diffs against, so ci.yml and
# release-desktop.yml have to agree on it. The tag being released is left out,
# or it would match itself; when a second tag sits on the same commit the diff
# is then correctly empty.
#
# Usage: build/previous-release.sh [<tag being released>]
set -euo pipefail

releasing=${1:-}
exclude=()
if [ -n "$releasing" ]; then
    exclude=(--exclude "$releasing")
fi

git describe --tags --abbrev=0 --match 'v*' --exclude 'v*-*' \
    ${exclude[@]+"${exclude[@]}"} HEAD 2>/dev/null || true
