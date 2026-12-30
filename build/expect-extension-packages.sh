#!/usr/bin/env bash
# Whether the packages a release is about to attach are exactly the ones it
# rebuilt.
#
#   expect-extension-packages.sh <packages directory> <changed extensions>
#
# <changed extensions> is the `changed_extensions` list build/release-inputs.sh
# prints: a JSON array of folder names under extensions/, such as
# ["AI","Roadmap"].
#
# Each extension is packed by a job of its own and handed to the release job
# as an artifact, and the release job collects them by a name pattern. A
# pattern that matches fewer artifacts than there should be is not an error to
# the download, and the release that followed would look complete: the
# manifest keeps the entry of any extension it is given no package for, so the
# rebuilt extension would go on being offered at the version before this one,
# with nothing in the run to say so. This is the check that turns that into a
# failed release.
#
# It fails when a rebuilt extension's package is missing or carries another
# version than its manifest's, and when a package is there that no rebuilt
# extension accounts for.
#
# It also fails whenever it cannot tell. The list is taken apart by the shell
# itself and every name in it has to be one, because a list read through a
# pipeline that broke reads as an empty list, and an empty list is the one
# answer that passes with no package at all.
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
# The checkout the manifests are read from; a test points it at its own.
root=${SOLO_ROOT:-$root}
packages=${1:?Usage: expect-extension-packages.sh <packages directory> <changed extensions>}
changed=${2:?Usage: expect-extension-packages.sh <packages directory> <changed extensions>}

refuse() { echo "::error::$*" >&2; exit 2; }

case "$changed" in
    \[*\]) ;;
    *) refuse "Expected a JSON list of extensions, got '${changed}'." ;;
esac

# ["AI","Roadmap"] to AI Roadmap, with parameter expansion and word splitting
# alone: no command whose failure could be mistaken for an empty list.
list=${changed#[}
list=${list%]}
list=${list//[[:space:]]/}
names=()
if [ -n "$list" ]; then
    old_ifs=$IFS
    IFS=,
    set -f
    # shellcheck disable=SC2206 # split on the commas, on purpose
    quoted=($list)
    set +f
    IFS=$old_ifs
    for item in ${quoted[@]+"${quoted[@]}"}; do
        case "$item" in
            \"*\") ;;
            *) refuse "Expected a quoted extension name in '${changed}', got '${item}'." ;;
        esac
        name=${item#\"}
        name=${name%\"}
        case "$name" in
            ''|*[!A-Za-z0-9._-]*) refuse "Not an extension's folder name in '${changed}': '${name}'." ;;
        esac
        names+=("$name")
    done
    # A list with something in it names at least one extension; `[,]` and its
    # like split into nothing.
    [ "${#names[@]}" -gt 0 ] || refuse "Could not read an extension out of '${changed}'."
fi

# The id and the version are read by the lines that named the package
# (build/pack-extension.sh), so the name looked for is the name it was given.
. "$(dirname "${BASH_SOURCE[0]}")/extension-manifest.sh"

expected=()
failed=0
for name in ${names[@]+"${names[@]}"}; do
    manifest="$root/extensions/$name/Solo.$name/extension.json"
    if [ ! -f "$manifest" ]; then
        echo "::error::No manifest for the rebuilt extension ${name} at extensions/${name}/Solo.${name}/extension.json." >&2
        failed=1
        continue
    fi
    if ! id=$(manifest_field "$manifest" id) || ! version=$(manifest_field "$manifest" version) \
        || [ -z "$id" ] || [ -z "$version" ]; then
        echo "::error::Could not read an id and a version from extensions/${name}/Solo.${name}/extension.json." >&2
        failed=1
        continue
    fi
    package="solo-${id}-${version}.zip"
    # One file cannot be two extensions' package. build/release-inputs.sh
    # refuses this before anything is built; here it would pass as both found.
    for other in ${expected[@]+"${expected[@]}"}; do
        if [ "$other" = "$package" ]; then
            echo "::error::${name} and another rebuilt extension both expect ${package}; one package cannot be both." >&2
            failed=1
        fi
    done
    expected+=("$package")
    if [ ! -f "$packages/$package" ]; then
        echo "::error::${name} was rebuilt for this release but ${package} did not reach the release job. Publishing now would leave the manifest offering the version before it." >&2
        failed=1
    fi
done

for found in "$packages"/solo-*.zip; do
    [ -e "$found" ] || continue
    name=$(basename "$found")
    known=0
    for package in ${expected[@]+"${expected[@]}"}; do
        [ "$package" = "$name" ] && known=1
    done
    if [ "$known" -eq 0 ]; then
        echo "::error::${name} is among the packages, and no extension rebuilt for this release accounts for it." >&2
        failed=1
    fi
done

[ "$failed" -eq 0 ] || exit 1
# Counted once more against the list itself, so that no path through the loop
# above can end here having looked for fewer packages than were rebuilt.
if [ "${#expected[@]}" -ne "${#names[@]}" ]; then
    refuse "Looked for ${#expected[@]} packages, and '${changed}' names ${#names[@]} extensions."
fi
echo "All ${#expected[@]} rebuilt extension packages are here: ${expected[*]-none}"
