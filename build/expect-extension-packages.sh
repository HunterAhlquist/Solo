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
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
# The checkout the manifests are read from; a test points it at its own.
root=${SOLO_ROOT:-$root}
packages=${1:?Usage: expect-extension-packages.sh <packages directory> <changed extensions>}
changed=${2:?Usage: expect-extension-packages.sh <packages directory> <changed extensions>}

case "$changed" in
    \[*\]) ;;
    *) echo "::error::Expected a JSON list of extensions, got '${changed}'." >&2; exit 2 ;;
esac

field_of() {
    sed -n "s/.*\"$2\"[[:space:]]*:[[:space:]]*\"\([^\"]*\)\".*/\1/p" "$1" | head -1
}

expected=()
failed=0
while IFS= read -r name; do
    [ -n "$name" ] || continue
    manifest="$root/extensions/$name/Solo.$name/extension.json"
    if [ ! -f "$manifest" ]; then
        echo "::error::No manifest for the rebuilt extension ${name} at extensions/${name}/Solo.${name}/extension.json." >&2
        failed=1
        continue
    fi
    package="solo-$(field_of "$manifest" id)-$(field_of "$manifest" version).zip"
    expected+=("$package")
    if [ ! -f "$packages/$package" ]; then
        echo "::error::${name} was rebuilt for this release but ${package} did not reach the release job. Publishing now would leave the manifest offering the version before it." >&2
        failed=1
    fi
done < <(tr -d '[]" ' <<< "$changed" | tr ',' '\n')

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
echo "All ${#expected[@]} rebuilt extension packages are here: ${expected[*]-none}"
