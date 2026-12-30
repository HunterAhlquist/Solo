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

for file in Dockerfile .dockerignore Directory.Packages.props README.md docs/releases.md \
            tests/TestPackages.props tests/Solo.Api.Tests/A.cs build/pack-extension.sh \
            src/Solo.Api/Program.cs src/Solo.Api/Properties/launchSettings.json src/Solo.Shared/Dto.cs \
            src/Solo.Desktop/main.js \
            extensions/nuget.config extensions/Directory.Packages.props extensions/Directory.Build.props \
            extensions/README.md \
            extensions/AI/Solo.AI/extension.json extensions/AI/Solo.AI/A.cs extensions/AI/Solo.AI/README.md \
            extensions/AI/Solo.AI.Client/Page.razor extensions/AI/Solo.AI.Client/js/face.js \
            extensions/AI/Solo.AI.Client/js/test/face.test.js extensions/AI/Solo.AI.Client/js/sandbox/index.html \
            extensions/AI/Solo.AI.Tests/T.cs \
            extensions/Roadmap/Solo.Roadmap/extension.json extensions/Roadmap/Solo.Roadmap.Client/Page.razor \
            extensions/Roadmap/Solo.Roadmap.Data.Tests/T.cs \
            extensions/NotOne/Something/extension.json; do
    touch_file "$file"
done
git add -A
git commit -qm base
git tag v1.0.0

# The case under test is one commit on top of the tag, then put back.
expect() {
    local description="$1" server="$2" changed="$3"
    shift 3
    local file
    for file in "$@"; do touch_file "$file"; done
    git add -A
    git commit -qm "$description" --allow-empty
    local actual wanted
    actual=$(bash "$script" v1.0.0 2>/dev/null)
    wanted=$'extensions=["AI","Roadmap"]\nserver='"$server"$'\nchanged_extensions='"$changed"
    if [ "$actual" != "$wanted" ]; then
        echo "$description:" >&2
        echo "  expected: ${wanted//$'\n'/ | }" >&2
        echo "  actual:   ${actual//$'\n'/ | }" >&2
        exit 1
    fi
    git reset -q --hard v1.0.0
}

expect "nothing changed" false '[]'
expect "docs, tests and the desktop shell release nothing here" false '[]' \
    README.md docs/releases.md tests/Solo.Api.Tests/A.cs src/Solo.Desktop/main.js extensions/README.md
expect "a test library's version is an input to nothing" false '[]' tests/TestPackages.props
expect "an extension's tests are not in its package" false '[]' \
    extensions/AI/Solo.AI.Tests/T.cs extensions/Roadmap/Solo.Roadmap.Data.Tests/T.cs
expect "nor its READMEs, script tests or sandbox" false '[]' \
    extensions/AI/Solo.AI/README.md extensions/AI/Solo.AI.Client/js/test/face.test.js \
    extensions/AI/Solo.AI.Client/js/sandbox/index.html
expect "local launch settings are not in the image" false '[]' src/Solo.Api/Properties/launchSettings.json

expect "the API rebuilds the image alone" true '[]' src/Solo.Api/Program.cs
expect "the Dockerfile rebuilds the image alone" true '[]' Dockerfile
expect "one extension's server half" false '["AI"]' extensions/AI/Solo.AI/A.cs
expect "one extension's manifest" false '["Roadmap"]' extensions/Roadmap/Solo.Roadmap/extension.json
expect "one extension's client scripts" false '["AI"]' extensions/AI/Solo.AI.Client/js/face.js
expect "two extensions" false '["AI","Roadmap"]' \
    extensions/AI/Solo.AI.Client/Page.razor extensions/Roadmap/Solo.Roadmap.Client/Page.razor

expect "the contract rebuilds everything" true '["AI","Roadmap"]' src/Solo.Shared/Dto.cs
expect "the package versions rebuild everything" true '["AI","Roadmap"]' Directory.Packages.props
expect "the extensions' package versions rebuild every extension" false '["AI","Roadmap"]' \
    extensions/Directory.Packages.props
expect "so does what stamps their versions" false '["AI","Roadmap"]' extensions/Directory.Build.props
expect "and their feed" false '["AI","Roadmap"]' extensions/nuget.config
expect "and the pack script" false '["AI","Roadmap"]' build/pack-extension.sh

everything=$'extensions=["AI","Roadmap"]\nserver=true\nchanged_extensions=["AI","Roadmap"]'
test "$(bash "$script" --all v1.0.0 2>/dev/null)" = "$everything"
test "$(bash "$script" --all 2>/dev/null)" = "$everything"
# No earlier release: the first one builds everything.
test "$(bash "$script" 2>/dev/null)" = "$everything"
test "$(bash "$script" "" 2>/dev/null)" = "$everything"

# A folder without Solo.<Name>/extension.json is not an extension; with none at
# all the script refuses rather than reporting that nothing changed.
git rm -rq extensions/AI extensions/Roadmap
git commit -qm "no extensions"
if bash "$script" v1.0.0 >/dev/null 2>&1; then
    echo "Accepted a repository with no extensions." >&2
    exit 1
fi

echo "Release input checks passed."
