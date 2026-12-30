#!/usr/bin/env bash
# Whether any extension's version went down, as the one command a workflow
# runs. build/extension-versions.mjs holds the comparison and says why it is
# made; this finds what it is made with.
#
#   extension-version-gate.sh <previous tag> [<tag>]
#
# <previous tag> is the stable release this run is measured against, empty when
# there is none. <tag> is the tag being released, and is left out or empty on
# a run that releases nothing, a pull request for one.
#
# With a tag, the manifest its release will be merged over is fetched with
# build/release-baseline.sh, which is how the release job finds it, and the
# versions are compared with that too. That needs `gh`, a token for it in
# GH_TOKEN, and GITHUB_REPOSITORY. Not being able to tell whether there is such
# a manifest is a failure here as it is there, and not a reason to go on.
#
# Every workflow that writes to a tag's release runs this in its first job, the
# one its other jobs wait for: ci.yml and release-desktop.yml. They start from
# the same tag and neither waits for the other, so a tag refused by one alone
# would still be half released by the other. build/test-release-first-job.sh
# holds both to it.
set -euo pipefail

previous=${1-}
tag=${2-}
scripts="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

# The repository the command is run in, which is how build/release-inputs.sh
# chooses too, so that the test can hand both a repository of its own.
top=$(git rev-parse --show-toplevel)
cd "$top"

# Every extension, by the script that decides what an extension is. It refuses
# a folder under extensions/ that is not one, and this fails with it.
inputs=$(bash "$scripts/release-inputs.sh" --all)
extensions=
while IFS= read -r line; do
    case "$line" in
        extensions=*) extensions=${line#extensions=} ;;
    esac
done <<< "$inputs"
if [ -z "$extensions" ]; then
    echo "::error::build/release-inputs.sh printed no list of extensions, so there is nothing to check the versions of." >&2
    exit 1
fi

args=("$previous" "$extensions")

if [ -n "$tag" ]; then
    fetched=$(mktemp -d)
    trap 'rm -rf "$fetched"' EXIT
    manifest=$(bash "$scripts/release-baseline.sh" "$tag" "$previous" "$fetched")
    if [ -n "$manifest" ]; then
        args+=(--baseline "$manifest" --tag "$tag")
    fi
fi

node "$scripts/extension-versions.mjs" "${args[@]}"
