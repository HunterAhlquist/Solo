#!/usr/bin/env bash
# build/expect-extension-packages.sh, against a throwaway checkout.
set -euo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"

work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
expect() { SOLO_ROOT="$work" bash "$root/build/expect-extension-packages.sh" "$@"; }
fail() { echo "expect-extension-packages: $*" >&2; exit 1; }

extension() {
    mkdir -p "$work/extensions/$1/Solo.$1"
    printf '{\n  "id": "%s",\n  "name": "%s",\n  "version": "%s"\n}\n' "$2" "$1" "$3" \
        > "$work/extensions/$1/Solo.$1/extension.json"
}
extension AI mcp 1.10.0
extension Roadmap roadmap 1.10.6
extension DesignDocs design-docs 1.9.0

packages="$work/artifacts"
mkdir -p "$packages"

# Nothing rebuilt, nothing attached.
expect "$packages" '[]' > /dev/null || fail "refused a release that rebuilt no extension"

# Every rebuilt extension's package is there, under its manifest's id and version.
touch "$packages/solo-mcp-1.10.0.zip" "$packages/solo-design-docs-1.9.0.zip"
expect "$packages" '["AI","DesignDocs"]' > /dev/null || fail "refused a complete set"

# The case this exists for: an extension was rebuilt and its artifact never
# arrived. The download by pattern does not notice; this has to.
if output=$(expect "$packages" '["AI","DesignDocs","Roadmap"]' 2>&1); then
    fail "accepted a release missing a rebuilt extension's package"
fi
grep -q "Roadmap was rebuilt" <<< "$output" || fail "did not name the missing extension: $output"
grep -q "solo-roadmap-1.10.6.zip" <<< "$output" || fail "did not name the missing package: $output"

# A package of another version is not the one this release built.
touch "$packages/solo-roadmap-1.10.5.zip"
if expect "$packages" '["AI","DesignDocs","Roadmap"]' > /dev/null 2>&1; then
    fail "took a package of the previous version for the rebuilt one"
fi
rm "$packages/solo-roadmap-1.10.5.zip"

# Nor may a package ride along that nothing rebuilt.
if output=$(expect "$packages" '["AI"]' 2>&1); then
    fail "accepted a package no rebuilt extension accounts for"
fi
grep -q "solo-design-docs-1.9.0.zip is among the packages" <<< "$output" || fail "did not name the extra package: $output"

# A rebuilt extension with no manifest, and a list that is not one.
if expect "$packages" '["AI","DesignDocs","Gone"]' > /dev/null 2>&1; then
    fail "accepted an extension with no manifest"
fi
if expect "$packages" 'AI' > /dev/null 2>&1; then
    fail "accepted something other than a JSON list"
fi

# The same with no packages folder at all, which is what the release job has
# when the download found nothing.
if expect "$work/no-such-folder" '["AI"]' > /dev/null 2>&1; then
    fail "accepted a rebuilt extension with no packages folder"
fi
expect "$work/no-such-folder" '[]' > /dev/null || fail "refused nothing rebuilt and no packages folder"

# Whatever the list is, it is either read whole or refused: one that cannot be
# read must never come out as "nothing rebuilt".
for list in '[,]' '["AI",]x' '[AI]' '["AI" "Roadmap"]' '["../AI"]' '[""]' '["AI","DesignDocs"' ; do
    # Against no packages at all, so that only the list can be what is refused.
    if expect "$work/no-such-folder" "$list" > /dev/null 2>&1; then
        fail "accepted the unreadable list $list"
    fi
done
expect "$packages" '[ "AI", "DesignDocs" ]' > /dev/null || fail "refused a list with spaces in it"

# A tool that fails must not turn into a pass. With `tr` and `sed` broken, an
# earlier version read the list as empty and reported success with no package
# checked; nothing may be reported as here unless it was looked for.
broken="$work/broken-tools"
mkdir -p "$broken"
for tool in tr sed head; do
    printf '#!/bin/sh\nexit 1\n' > "$broken/$tool"
    chmod +x "$broken/$tool"
done
if PATH="$broken:$PATH" SOLO_ROOT="$work" bash "$root/build/expect-extension-packages.sh" \
        "$work/no-such-folder" '["AI"]' > /dev/null 2>&1; then
    fail "passed with its tools failing and no package present"
fi
# The list and the manifests are read by the shell alone now, so those tools
# failing changes nothing about a set that is complete.
PATH="$broken:$PATH" SOLO_ROOT="$work" bash "$root/build/expect-extension-packages.sh" \
        "$packages" '["AI","DesignDocs"]' > /dev/null || fail "needed a tool it should not need"

# A manifest that cannot be read for certain is not read at all: with two ids
# in it, the package looked for could be another than the one that was built.
printf '{ "id": "mcp", "version": "1.10.0", "nav": { "id": "design-docs" } }\n' \
    > "$work/extensions/AI/Solo.AI/extension.json"
if expect "$packages" '["AI","DesignDocs"]' > /dev/null 2>&1; then
    fail "read a package name out of a manifest with two ids"
fi
printf '{ "id": "mcp" }\n' > "$work/extensions/AI/Solo.AI/extension.json"
if expect "$packages" '["AI","DesignDocs"]' > /dev/null 2>&1; then
    fail "accepted a manifest with no version"
fi
extension AI mcp 1.10.0

# Two rebuilt extensions, one package name: the one file is not both of them.
extension Copy mcp 1.10.0
if output=$(expect "$packages" '["AI","Copy","DesignDocs"]' 2>&1); then
    fail "accepted one package for two extensions"
fi
case "$output" in
    *"both expect solo-mcp-1.10.0.zip"*) ;;
    *) fail "did not say which package two extensions share: $output" ;;
esac
rm -rf "$work/extensions/Copy"

# The real checkout: every extension's manifest gives a package name.
real="$work/real"
mkdir -p "$real"
all=$(bash "$root/build/release-inputs.sh" --all | sed -n 's/^changed_extensions=//p')
if SOLO_ROOT="$root" bash "$root/build/expect-extension-packages.sh" "$real" "$all" > /dev/null 2>&1; then
    fail "accepted an empty folder for every extension of this checkout"
fi

echo "Extension package checks passed."
