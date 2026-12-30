#!/usr/bin/env bash
# build/extension-version-gate.sh, in a throwaway repository with one release
# behind it, against a stub `gh` whose releases are directories.
#
# The comparison itself is tested in build/test-extension-versions.mjs. This is
# about the command a workflow runs: that it finds the extensions and the
# manifest, and that it fails when it cannot be sure of either.
set -euo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
gate="$root/build/extension-version-gate.sh"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT

# `gh api` lists a release's assets and `gh release download` copies one out.
# $API_FAILS is a network error: no "HTTP 404", so not an answer.
mkdir -p "$work/bin" "$work/releases"
cat > "$work/bin/gh" <<'STUB'
#!/usr/bin/env bash
case "$1" in
    api)
        if [ -n "${API_FAILS:-}" ]; then
            echo "error connecting to api.github.com" >&2; exit 1
        fi
        tag=${2##*/}
        if [ ! -d "$RELEASES/$tag" ]; then
            echo "gh: Not Found (HTTP 404)" >&2; exit 1
        fi
        shopt -s nullglob
        for f in "$RELEASES/$tag"/*; do basename "$f"; done
        ;;
    release)
        tag=$3; dir="."; shift 3
        while [ $# -gt 0 ]; do
            case "$1" in -D) dir=$2; shift 2;; *) shift;; esac
        done
        mkdir -p "$dir" && cp "$RELEASES/$tag/release-manifest.json" "$dir/"
        ;;
esac
STUB
chmod +x "$work/bin/gh"
export PATH="$work/bin:$PATH" RELEASES="$work/releases" GITHUB_REPOSITORY=owner/repo

repo="$work/repo"
mkdir -p "$repo"
cd "$repo"
git init --quiet
git config user.name test
git config user.email test@example.invalid
git config commit.gpgsign false
git config tag.gpgsign false

manifest() {
    mkdir -p "extensions/$1/Solo.$1"
    printf '{ "id": "%s", "version": "%s" }\n' "$2" "$3" > "extensions/$1/Solo.$1/extension.json"
}
commit() { git add --all && git commit --quiet --message "$1"; }

# v1.0.0 held AI at 1.10.0 and Roadmap at 1.4.2, and published them so.
manifest AI mcp 1.10.0
manifest Roadmap roadmap 1.4.2
commit release
git tag v1.0.0
published() {
    mkdir -p "$RELEASES/v1.0.0"
    printf '{ "schema": 1, "release": "v1.0.0", "extensions": [
        { "id": "mcp", "version": "%s", "release": "v1.0.0" },
        { "id": "roadmap", "version": "%s", "release": "v1.0.0" } ] }\n' "$1" "$2" \
        > "$RELEASES/v1.0.0/release-manifest.json"
}
published 1.10.0 1.4.2

passes() {
    local label=$1; shift
    if ! out=$("$@" 2>&1); then
        echo "FAIL: $label" >&2
        echo "$out" >&2
        exit 1
    fi
}
refuses() {
    local label=$1 expected=$2; shift 2
    if out=$("$@" 2>&1); then
        echo "FAIL: $label: it passed." >&2
        echo "$out" >&2
        exit 1
    fi
    case "$out" in
        *"$expected"*) ;;
        *)
            echo "FAIL: $label: it failed, but not by saying '$expected':" >&2
            echo "$out" >&2
            exit 1 ;;
    esac
}

# Nothing moved, and then a version raised: a pull request and a tag both pass.
passes "nothing changed, on a pull request" bash "$gate" v1.0.0
passes "nothing changed, on a tag" bash "$gate" v1.0.0 v1.1.0
manifest AI mcp 1.10.1
passes "a raised version, on a pull request" bash "$gate" v1.0.0
passes "a raised version, on a tag" bash "$gate" v1.0.0 v1.1.0
case "$out" in
    *"Nor is any below the manifest v1.1.0 is merged over."*) ;;
    *) echo "FAIL: on a tag the gate did not say it had compared with the manifest:" >&2; echo "$out" >&2; exit 1 ;;
esac

# It works from the repository it is run in, wherever in it that is.
(cd extensions/AI && passes "run from a folder inside the repository" bash "$gate" v1.0.0 v1.1.0)

# A lowered version is refused with nothing but the checkout, which is all a
# pull request has: no gh, no token, no repository named.
manifest Roadmap roadmap 1.4.1
refuses "a lowered version, on a pull request" "extensions/Roadmap (roadmap) is at 1.4.1, below the 1.4.2 of v1.0.0" \
    env -u GITHUB_REPOSITORY API_FAILS=1 bash "$gate" v1.0.0
refuses "a lowered version, on a tag" "below the 1.4.2 that v1.0.0 offers in the manifest v1.1.0 is merged over" \
    bash "$gate" v1.0.0 v1.1.0
manifest Roadmap roadmap 1.4.2

# What the tag alone cannot see: v1.0.0 published 1.11.0 of an extension its
# own sources call 1.10.0. 1.10.1 is above the one and below the other, so a
# pull request passes it and a tag does not.
published 1.11.0 1.4.2
passes "between the tag and the manifest, on a pull request" bash "$gate" v1.0.0
refuses "between the tag and the manifest, on a tag" "extensions/AI (mcp) is at 1.10.1, below the 1.11.0 that v1.0.0 offers" \
    bash "$gate" v1.0.0 v1.1.0
published 1.10.0 1.4.2

# The other workflow got to this tag's release first. Its manifest is the one
# the release job would merge over, so it is the one compared with.
mkdir -p "$RELEASES/v1.1.0"
printf '{ "schema": 1, "release": "v1.1.0", "extensions": [
    { "id": "mcp", "version": "1.12.0", "release": "v1.0.0" } ] }\n' > "$RELEASES/v1.1.0/release-manifest.json"
refuses "this tag's own release already has a manifest" "below the 1.12.0 that v1.0.0 offers" \
    bash "$gate" v1.0.0 v1.1.0
rm -rf "$RELEASES/v1.1.0"

# Not knowing is not passing. A release that cannot be read may hold a manifest
# with a higher version in it.
refuses "the releases cannot be read" "Could not read release" \
    env API_FAILS=1 bash "$gate" v1.0.0 v1.1.0

# No release to compare with is an answer only for the first release, which
# has no tag before it either.
passes "the first release" bash "$gate" "" v1.0.0-first

# A tag the gate refused stays in the history with no release, and is then the
# previous tag of the next one. v1.1.0 is pushed with Roadmap lowered and
# refused; v1.1.1 is pushed on top without the version having been put back.
# Measured against v1.1.0 nothing went down, and v1.1.0 has no manifest to say
# otherwise, so v1.1.1 has to be refused for what is in its way. With v1.1.0
# deleted it is measured against v1.0.0 again, and refused for the version.
manifest Roadmap roadmap 1.4.1
commit "lowered"
git tag v1.1.0
refuses "the tag that lowers a version" "below the 1.4.2 that v1.0.0 offers" bash "$gate" v1.0.0 v1.1.0
commit_empty() { git commit --quiet --allow-empty --message "$1"; }
commit_empty "something else"
passes "after a refused tag, on a pull request, which cannot tell" bash "$gate" v1.1.0
refuses "the tag after a refused tag" "v1.1.0 is the stable tag before v1.1.1, and neither has a release" \
    bash "$gate" v1.1.0 v1.1.1
# It has to say both halves of getting rid of it: the one on origin alone
# leaves the tag in the clone for build/changelog.sh sync to date a section by.
refuses "the tag after a refused tag, told how to delete it" "git push origin :refs/tags/v1.1.0 && git tag -d v1.1.0" \
    bash "$gate" v1.1.0 v1.1.1
git tag --delete v1.1.0 > /dev/null
refuses "the same tag once the refused one is deleted" "below the 1.4.2 that v1.0.0 offers" bash "$gate" v1.0.0 v1.1.1
manifest Roadmap roadmap 1.4.3
passes "and once the version is raised" bash "$gate" v1.0.0 v1.1.1

# The same when the previous tag has a release with no manifest in it, which is
# what a release that never finished looks like.
mv "$RELEASES/v1.0.0/release-manifest.json" "$work/kept.json"
echo installer > "$RELEASES/v1.0.0/Solo-1.0.0.dmg"
refuses "a previous release with no manifest" "neither has a release with a release-manifest.json" \
    bash "$gate" v1.0.0 v1.1.1
mv "$work/kept.json" "$RELEASES/v1.0.0/release-manifest.json"

# A folder under extensions/ that is not an extension stops the gate, as it
# stops everything else that lists them: its version could not be checked.
mkdir -p extensions/Stray && echo notes > extensions/Stray/notes.txt
git add extensions/Stray
refuses "a folder that is not an extension" "extensions/Stray" bash "$gate" v1.0.0
git rm --quiet --cached -r extensions/Stray && rm -rf extensions/Stray

# A previous tag the checkout does not have is a checkout without its tags.
refuses "a previous tag that is not there" "v0.9.0 names no commit here" bash "$gate" v0.9.0

echo "The gate refuses a lowered version with the checkout alone, and on a tag against the manifest too."
