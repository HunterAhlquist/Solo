#!/usr/bin/env bash
# build/release-inputs.sh, against a throwaway repository laid out like this
# one: which commits rebuild the server image, and which extension packages.
set -euo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
script="$root/build/release-inputs.sh"

work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
cd "$work"

git init -q
git config user.email test@example.invalid
git config user.name test

touch_file() { mkdir -p "$(dirname "$1")"; echo "$RANDOM$RANDOM" >> "$1"; }
# An extension's manifest, as far as the script reads it: the id and the
# version. A line added after them, which is how a case below changes a file,
# leaves both readable.
manifest() { mkdir -p "$(dirname "$1")"; printf '{\n  "id": "%s",\n  "version": "%s"\n}\n' "$2" "${3-1.0.0}" > "$1"; }

# The folder is not the id: extensions/AI is mcp here as it is in the repository.
manifest extensions/AI/Solo.AI/extension.json mcp
manifest extensions/Roadmap/Solo.Roadmap/extension.json roadmap

for file in Dockerfile .dockerignore Directory.Packages.props README.md docs/releases.md \
            tests/TestPackages.props tests/Solo.Api.Tests/A.cs build/pack-extension.sh \
            src/Solo.Api/Program.cs src/Solo.Api/Properties/launchSettings.json src/Solo.Shared/Dto.cs \
            src/Solo.Desktop/main.js src/Solo.Client/App.razor Icons/Solo.icon/icon.json \
            .github/workflows/release-desktop.yml .github/workflows/ci.yml \
            extensions/nuget.config extensions/Directory.Packages.props extensions/Directory.Build.props \
            extensions/README.md \
            extensions/AI/Solo.AI/extension.json extensions/AI/Solo.AI/A.cs extensions/AI/Solo.AI/README.md \
            extensions/AI/Solo.AI.Client/Page.razor extensions/AI/Solo.AI.Client/js/face.js \
            extensions/AI/Solo.AI.Client/js/test/face.test.js extensions/AI/Solo.AI.Client/js/sandbox/index.html \
            extensions/AI/Solo.AI.Tests/T.cs \
            extensions/Roadmap/Solo.Roadmap/extension.json extensions/Roadmap/Solo.Roadmap.Client/Page.razor \
            extensions/Roadmap/Solo.Roadmap.Data.Tests/T.cs; do
    touch_file "$file"
done
git add -A
git commit -qm base
git tag v1.0.0

# The case under test is one commit on top of the tag, then put back.
expect() {
    local description="$1" server="$2" desktop="$3" changed="$4"
    shift 4
    local file
    for file in "$@"; do touch_file "$file"; done
    git add -A
    git commit -qm "$description" --allow-empty
    local actual wanted
    actual=$(bash "$script" v1.0.0 2>/dev/null)
    wanted=$'extensions=["AI","Roadmap"]\nserver='"$server"$'\ndesktop='"$desktop"$'\nchanged_extensions='"$changed"
    if [ "$actual" != "$wanted" ]; then
        echo "$description:" >&2
        echo "  expected: ${wanted//$'\n'/ | }" >&2
        echo "  actual:   ${actual//$'\n'/ | }" >&2
        exit 1
    fi
    git reset -q --hard v1.0.0
}

expect "nothing changed" false false '[]'
expect "docs, tests and the other workflows release nothing" false false '[]' \
    README.md docs/releases.md tests/Solo.Api.Tests/A.cs extensions/README.md .github/workflows/ci.yml
expect "a test library's version is an input to nothing" false false '[]' tests/TestPackages.props
expect "an extension's tests are not in its package" false false '[]' \
    extensions/AI/Solo.AI.Tests/T.cs extensions/Roadmap/Solo.Roadmap.Data.Tests/T.cs
expect "nor its READMEs, script tests or sandbox" false false '[]' \
    extensions/AI/Solo.AI/README.md extensions/AI/Solo.AI.Client/js/test/face.test.js \
    extensions/AI/Solo.AI.Client/js/sandbox/index.html
expect "local launch settings are not in the image" false false '[]' src/Solo.Api/Properties/launchSettings.json

expect "the API rebuilds the image alone" true false '[]' src/Solo.Api/Program.cs
expect "the Dockerfile rebuilds the image alone" true false '[]' Dockerfile
expect "the shell rebuilds the installers alone" false true '[]' src/Solo.Desktop/main.js
expect "so do the icons" false true '[]' Icons/Solo.icon/icon.json
expect "and the workflow that packages them" false true '[]' .github/workflows/release-desktop.yml
expect "the web client is in the image and the installers" true true '[]' src/Solo.Client/App.razor
expect "one extension's server half" false false '["AI"]' extensions/AI/Solo.AI/A.cs
expect "one extension's manifest" false false '["Roadmap"]' extensions/Roadmap/Solo.Roadmap/extension.json
expect "one extension's client scripts" false false '["AI"]' extensions/AI/Solo.AI.Client/js/face.js
expect "two extensions" false false '["AI","Roadmap"]' \
    extensions/AI/Solo.AI.Client/Page.razor extensions/Roadmap/Solo.Roadmap.Client/Page.razor

expect "the contract rebuilds everything" true true '["AI","Roadmap"]' src/Solo.Shared/Dto.cs
expect "the package versions rebuild everything" true true '["AI","Roadmap"]' Directory.Packages.props
expect "the extensions' package versions rebuild every extension" false false '["AI","Roadmap"]' \
    extensions/Directory.Packages.props
expect "so does what stamps their versions" false false '["AI","Roadmap"]' extensions/Directory.Build.props
expect "and their feed" false false '["AI","Roadmap"]' extensions/nuget.config
expect "and the pack script" false false '["AI","Roadmap"]' build/pack-extension.sh

everything=$'extensions=["AI","Roadmap"]\nserver=true\ndesktop=true\nchanged_extensions=["AI","Roadmap"]'
test "$(bash "$script" --all v1.0.0 2>/dev/null)" = "$everything"
test "$(bash "$script" --all 2>/dev/null)" = "$everything"
# No earlier release: the first one builds everything.
test "$(bash "$script" 2>/dev/null)" = "$everything"
test "$(bash "$script" "" 2>/dev/null)" = "$everything"

# Every folder under extensions/ has to be an extension. One without
# Solo.<Name>/extension.json is refused and named: passed over, it would be
# neither tested nor packaged, and a release would carry its last package on.
# What --all prints when the extensions are those given and not the usual two.
everything_with() {
    local usual='"AI","Roadmap"'
    printf '%s' "${everything//$usual/$1}"
}

refuses() {
    local description="$1" named="$2" output
    if output=$(bash "$script" --all v1.0.0 2>&1); then
        echo "$description: accepted." >&2
        exit 1
    fi
    if [[ "$output" != *"$named"* ]]; then
        echo "$description: refused without naming $named:" >&2
        echo "  $output" >&2
        exit 1
    fi
    git reset -q --hard v1.0.0
    git clean -qfdx
}

git rm -q extensions/Roadmap/Solo.Roadmap/extension.json
git commit -qm "an extension loses its manifest"
refuses "an extension whose manifest is gone" "extensions/Roadmap/"

git mv extensions/Roadmap/Solo.Roadmap/extension.json extensions/Roadmap/Solo.Roadmap.Client/extension.json
git commit -qm "a manifest in the wrong folder"
refuses "a manifest outside Solo.<Name>" "extensions/Roadmap/"

touch_file extensions/NotOne/Something/extension.json
git add -A
git commit -qm "a folder that is not an extension"
refuses "a folder that is no extension" "extensions/NotOne/"

# Two folders with one id would build two packages of one name, and one would
# take the other's place in the release. Both folders are named.
manifest extensions/Copy/Solo.Copy/extension.json roadmap
git add -A
git commit -qm "a copied extension that kept its id"
refuses "two folders with one id" "extensions/Copy/ and extensions/Roadmap/"
# With an id of its own the copy is one more extension.
manifest extensions/Copy/Solo.Copy/extension.json roadmap-2
git add -A
git commit -qm "a copied extension with its own id"
test "$(bash "$script" --all v1.0.0 2>/dev/null)" = "$(everything_with '"AI","Copy","Roadmap"')"
git reset -q --hard v1.0.0
# An id the loader would not load, or none: the manifest is named.
for wrong in 'Roadmap' 'road map' '' '-roadmap'; do
    manifest extensions/Roadmap/Solo.Roadmap/extension.json "$wrong"
    refuses "the id \"$wrong\"" "extensions/Roadmap/Solo.Roadmap/extension.json"
done
for wrong in '' '-1.0' '1.0 beta' '1.0/2' '1..0' '1.0..' 'a123456789b123456789c123456789d12'; do
    manifest extensions/Roadmap/Solo.Roadmap/extension.json roadmap "$wrong"
    refuses "the version \"$wrong\"" "extensions/Roadmap/Solo.Roadmap/extension.json"
done
echo '{ "version": "1.0.0" }' > extensions/Roadmap/Solo.Roadmap/extension.json
refuses "a manifest with no id" "extensions/Roadmap/Solo.Roadmap/extension.json"
echo '{ "id": 7, "version": "1.0.0" }' > extensions/Roadmap/Solo.Roadmap/extension.json
refuses "an id that is no string" "extensions/Roadmap/Solo.Roadmap/extension.json"
# Two ids in one manifest: which of them names the package would depend on who reads it.
echo '{ "id": "roadmap", "version": "1.0.0", "nav": { "id": "mcp" } }' > extensions/Roadmap/Solo.Roadmap/extension.json
refuses "a manifest with two ids" "extensions/Roadmap/Solo.Roadmap/extension.json"
printf '{\n  "id": "roadmap",\n  "version": "1.0.0",\n  "version": "2.0.0"\n}\n' > extensions/Roadmap/Solo.Roadmap/extension.json
refuses "a manifest with two versions" "extensions/Roadmap/Solo.Roadmap/extension.json"
# Read with the case minded: "ID" is not the id.
echo '{ "ID": "roadmap", "version": "1.0.0" }' > extensions/Roadmap/Solo.Roadmap/extension.json
refuses "a manifest whose id is spelled ID" "extensions/Roadmap/Solo.Roadmap/extension.json"

# The longest id and version the loader takes are taken, and one character more is not.
manifest extensions/Roadmap/Solo.Roadmap/extension.json \
    a123456789b123456789c123456789d123456789e123456789f123456789g123 a123456789b123456789c123456789d1
test "$(bash "$script" --all v1.0.0 2>/dev/null)" = "$everything"
manifest extensions/Roadmap/Solo.Roadmap/extension.json \
    a123456789b123456789c123456789d123456789e123456789f123456789g1234
refuses "an id of 65 characters" "extensions/Roadmap/Solo.Roadmap/extension.json"

# Those rules are the loader's, written a second time. If the loader's change,
# this is where it shows: the script is held to the lines of the loader.
loader="$root/src/Solo.Extensions/ExtensionPackageLoader.cs"
for shape in '[a-z0-9][a-z0-9-]{0,63}' '[A-Za-z0-9][A-Za-z0-9.+-]{0,31}'; do
    if ! grep -qF "@\"\\A${shape}\\z\"" "$loader"; then
        echo "The loader no longer has the pattern ${shape}; build/release-inputs.sh has to follow it." >&2
        exit 1
    fi
    if ! grep -qF "'^${shape}\$'" "$script"; then
        echo "build/release-inputs.sh no longer has the loader's pattern ${shape}." >&2
        exit 1
    fi
done
if ! grep -qF 'manifest.Version.Contains("..", StringComparison.Ordinal)' "$loader"; then
    echo "The loader no longer refuses \"..\" in a version as it did; build/release-inputs.sh has to follow it." >&2
    exit 1
fi

# Two ids, one package name: a hyphen may be the id's or the version's. And a
# name that differs only in case is one name to a disk that does not mind case.
manifest extensions/AI/Solo.AI/extension.json tool kit-1.0
manifest extensions/Roadmap/Solo.Roadmap/extension.json tool-kit 1.0
refuses "two ids that make one package name" "solo-tool-kit-1.0.zip"
manifest extensions/AI/Solo.AI/extension.json tool Kit-1.0
manifest extensions/Roadmap/Solo.Roadmap/extension.json tool-kit 1.0
refuses "package names that differ only in case" "solo-tool-kit-1.0.zip"
# Different names, nothing refused.
manifest extensions/AI/Solo.AI/extension.json tool kit-1.0
manifest extensions/Roadmap/Solo.Roadmap/extension.json tool-kit 1.1
test "$(bash "$script" --all v1.0.0 2>/dev/null)" = "$everything"
git reset -q --hard v1.0.0

# Deleted but not committed is still gone from the build.
rm extensions/AI/Solo.AI/extension.json
refuses "a manifest deleted in the working tree" "extensions/AI/"

# What a file inside an extension is called does not matter. git writes a name
# with other than ASCII in it, or a quote, a backslash or a tab, in quotes
# with escapes, and the extension still has to be read from that line. Only
# the odd files are tracked in Odd, so every line of it is such a line.
touch_file "extensions/AI/Solo.AI/wwwroot/café ☕.png"
touch_file 'extensions/AI/Solo.AI/wwwroot/a "quoted" name.txt'
touch_file "extensions/Odd/Solo.Odd/tab"$'\t'"and\\backslash.txt"
touch_file "extensions/Odd/Solo.Odd/日本語.md"
git add -A
manifest extensions/Odd/Solo.Odd/extension.json odd
git commit -qm "files with unusual names"
test "$(bash "$script" --all v1.0.0 2>/dev/null)" = "$(everything_with '"AI","Odd","Roadmap"')"
git reset -q --hard v1.0.0
git clean -qfdx

# What git does not track is not a folder of the repository: build output an
# extension left behind when it was removed changes nothing.
mkdir -p extensions/Gone/Solo.Gone/bin
echo stale > extensions/Gone/Solo.Gone/bin/Solo.Gone.dll
test "$(bash "$script" --all v1.0.0 2>/dev/null)" = "$everything"
rm -rf extensions/Gone

# A git that cannot list the files is a failure, not a repository with fewer
# extensions in it.
real_git=$(command -v git)
stubs=$(mktemp -d)
printf '#!/bin/sh\nfor word; do if [ "$word" = ls-files ]; then echo extensions/AI/x; exit 1; fi; done\nexec "%s" "$@"\n' "$real_git" > "$stubs/git"
chmod +x "$stubs/git"
if PATH="$stubs:$PATH" bash "$script" --all v1.0.0 >/dev/null 2>&1; then
    echo "Went on although git could not list the files." >&2
    exit 1
fi
rm -rf "$stubs"

# What a tag is measured against (build/previous-release.sh): the nearest
# earlier stable tag, never a prerelease and never the tag itself.
previous() { bash "$root/build/previous-release.sh" "$@"; }
git commit -qm "more work" --allow-empty
git tag v1.1.0-rc.1
test "$(previous v1.1.0-rc.1)" = v1.0.0
git commit -qm "more work" --allow-empty
git tag v1.1.0
test "$(previous v1.1.0)" = v1.0.0
git tag v1.1.1
# A second tag on the same commit measures against the first, and finds nothing changed.
test "$(previous v1.1.1)" = v1.1.0
git tag -d v1.1.1 >/dev/null
# A pull request's ref names no tag.
test "$(previous 12/merge)" = v1.1.0
test "$(previous)" = v1.1.0
git tag -d v1.1.0 >/dev/null
released=$(git symbolic-ref --short HEAD)
git checkout -q --orphan elsewhere
git commit -qm "no release yet" --allow-empty
test -z "$(previous v9.0.0)"
git checkout -q "$released"

# With none at all the script refuses rather than reporting that nothing changed.
git rm -rq extensions/AI extensions/Roadmap
git commit -qm "no extensions"
if bash "$script" v1.0.0 >/dev/null 2>&1; then
    echo "Accepted a repository with no extensions." >&2
    exit 1
fi

echo "Release input checks passed."
