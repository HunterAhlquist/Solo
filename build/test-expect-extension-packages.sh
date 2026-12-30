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

# The real checkout: every extension's manifest gives a package name.
real="$work/real"
mkdir -p "$real"
all=$(bash "$root/build/release-inputs.sh" --all | sed -n 's/^changed_extensions=//p')
if SOLO_ROOT="$root" bash "$root/build/expect-extension-packages.sh" "$real" "$all" > /dev/null 2>&1; then
    fail "accepted an empty folder for every extension of this checkout"
fi

echo "Extension package checks passed."
