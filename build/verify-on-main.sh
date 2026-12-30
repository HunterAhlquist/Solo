#!/usr/bin/env bash
# Refuses a tag whose commit has not landed on main.
#
# A tag can point at any commit, so everything that publishes from a stable tag
# asks this first: the image and the release (ci.yml), the installers
# (release-desktop.yml), the SDK and the templates (release-sdk.yml) and the
# store app's uploads (release-ios.yml, release-mac-store.yml). Prereleases
# don't ask: testing an unmerged branch is what they are for.
#
# The checkout needs main's history (fetch-depth: 0), or origin/main is not
# there to compare with.
#
# Usage: build/verify-on-main.sh <tag> [<what is refused>]
#
#   <what is refused>  ends the error, after "that is not on main; ". Defaults
#                      to "refusing to build".
set -euo pipefail

tag=${1:?Usage: verify-on-main.sh <tag> [<what is refused>]}
refused=${2:-refusing to build}

if ! git rev-parse --verify --quiet origin/main >/dev/null; then
    echo "::error::origin/main is not in this checkout, so whether ${tag} is on main can't be told. Check out with fetch-depth: 0."
    exit 1
fi

if git merge-base --is-ancestor HEAD origin/main; then
    echo "Tag ${tag} is on main."
else
    echo "::error::Tag ${tag} points at a commit that is not on main; ${refused}."
    exit 1
fi
