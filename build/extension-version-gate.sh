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
# So is there being none when there is a previous tag. The previous tag is the
# nearest stable one in the history, whether or not anything was published
# from it, and a tag this gate refused is such a tag: it stays where it was
# pushed, with no release. Left there it would be what the next tag is measured
# against, and it has the lowered version in it and no manifest, so both
# comparisons would pass anything. The release would be no better off for
# being let through: with no manifest to merge over it would describe only what
# it rebuilt, and it would rebuild only what changed since a tag that released
# nothing. A tag with a previous tag and no manifest is therefore refused, and
# told what is in its way. Only the first release has nothing before it.
#
# What it is told is to delete the tag on origin and in the clone. The second
# half matters as much: build/changelog.sh sync reads the clone's tags, and
# would date the changelog's Latest section as a tag that released nothing.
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
    elif [ -n "$previous" ]; then
        echo "::error::${previous} is the stable tag before ${tag}, and neither has a release with a release-manifest.json." \
             "A tag that was refused, or whose release never finished, is not a release to measure ${tag} against:" \
             "nothing says what it published, so a version that went down could not be told, and the release would" \
             "carry nothing forward and rebuild only what changed since a tag that released nothing." \
             "If ${previous} released nothing, delete it on origin and in every clone that has it" \
             "(git push origin :refs/tags/${previous} && git tag -d ${previous}) and run this job again;" \
             "otherwise finish its release first." >&2
        exit 1
    fi
fi

node "$scripts/extension-versions.mjs" "${args[@]}"
