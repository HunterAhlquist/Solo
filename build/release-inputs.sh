#!/usr/bin/env bash
# Decides what a release has to rebuild: the server image, the desktop
# installers, and which of the extension packages under extensions/. Each is
# diffed against the previous release over the inputs that can actually change
# it, so a component nothing touched is neither rebuilt nor attached a second
# time. docs/releases.md has the reasoning. ci.yml reads the image's and the
# extensions' answers, and release-desktop.yml the installers'.
#
# The extensions are found, not listed: every extensions/<Name>/ holding
# Solo.<Name>/extension.json is one, and its inputs follow from its name. A new
# extension needs no change here or in the workflow.
#
# Usage: build/release-inputs.sh [--all] [<previous-tag>]
#
#   <previous-tag>  the release to measure against, from
#                   build/previous-release.sh. Empty or absent means there is
#                   none, and everything is built: the first release of a
#                   series is what establishes the complete manifest.
#   --all           build everything whatever changed. Pull requests and
#                   prereleases do.
#
# Prints, for $GITHUB_OUTPUT:
#
#   server=true|false
#   desktop=true|false
#   extensions=["AI","DesignDocs","Roadmap"]     every extension, to test
#   changed_extensions=["AI"]                     the ones to package and attach
#
# What it found goes to stderr, where the run's log shows it.
set -euo pipefail

all=false
if [ "${1:-}" = "--all" ]; then
    all=true
    shift
fi
previous="${1:-}"

cd "$(git rev-parse --show-toplevel)"

# The project-reference closure published by Solo.Api, plus the files that
# define the container and the package versions it restores. Tests, extensions/,
# Desktop sources, the solution file, workflow changes, and local launch
# settings cannot alter the final image.
server_paths=(
    Dockerfile
    .dockerignore
    Directory.Packages.props
    src/Solo.Api
    src/Solo.Client
    src/Solo.Data
    src/Solo.Extensibility
    src/Solo.Extensions
    src/Solo.Shared
    ":(exclude)src/Solo.Api/Properties/launchSettings.json"
)

# Everything that ends up inside an installer: the shell itself, the Blazor
# client it serves (plus the shared contracts that client compiles against, and
# the versions of the packages it is built with), the icon source, and the
# workflow that packages them. Deliberately excludes src/Solo.Api,
# src/Solo.Data, the Dockerfile, and docs — none of them are packaged.
desktop_paths=(
    src/Solo.Desktop
    src/Solo.Client
    src/Solo.Shared
    Directory.Packages.props
    Icons
    .github/workflows/release-desktop.yml
)

# Source and packaging inputs that can change an installable extension package.
# Both halves build from the contract packages, which are packed from
# src/Solo.Extensibility and src/Solo.Shared on every run, so those stay inputs,
# and so do the files under extensions/ that every extension builds with. Its
# tests, its READMEs and its scripts' own tests and sandbox are not copied into
# the package.
extension_paths() {
    local name="$1"
    printf '%s\n' \
        src/Solo.Extensibility \
        src/Solo.Shared \
        Directory.Packages.props \
        extensions/Directory.Packages.props \
        extensions/Directory.Build.props \
        extensions/nuget.config \
        build/pack-extension.sh \
        "extensions/$name/Solo.$name" \
        "extensions/$name/Solo.$name.Client" \
        ":(exclude,glob)extensions/$name/**/README.md" \
        ":(exclude)extensions/$name/Solo.$name.Client/js/sandbox" \
        ":(exclude)extensions/$name/Solo.$name.Client/js/test"
}

extensions=()
for manifest in extensions/*/Solo.*/extension.json; do
    [ -f "$manifest" ] || continue
    name=$(basename "$(dirname "$(dirname "$manifest")")")
    # Solo.<Name> beside the manifest is what makes the folder an extension;
    # anything else with an extension.json in it is not one of these.
    if [ "$manifest" = "extensions/$name/Solo.$name/extension.json" ]; then
        extensions+=("$name")
    fi
done

if [ "${#extensions[@]}" -eq 0 ]; then
    echo "error: no extension found under extensions/ — expected extensions/<Name>/Solo.<Name>/extension.json." >&2
    exit 1
fi

json_list() {
    local list="" item
    for item in "$@"; do
        list+="${list:+,}\"$item\""
    done
    printf '[%s]' "$list"
}

# True when anything under the given pathspecs differs from the previous release.
changed() {
    local label="$1"
    shift
    if git diff --quiet "$previous" HEAD -- "$@"; then
        echo "::notice::No $label inputs changed since $previous; skipping it." >&2
        return 1
    fi
    {
        echo "$label inputs changed since $previous:"
        git diff --name-only "$previous" HEAD -- "$@" | sed 's/^/  /'
    } >&2
    return 0
}

echo "extensions=$(json_list "${extensions[@]}")"

if [ "$all" = true ] || [ -z "$previous" ]; then
    if [ "$all" != true ]; then
        echo "No earlier release in this history — building everything." >&2
    fi
    echo "server=true"
    echo "desktop=true"
    echo "changed_extensions=$(json_list "${extensions[@]}")"
    exit 0
fi

if changed "Server image" "${server_paths[@]}"; then
    echo "server=true"
else
    echo "server=false"
fi

if changed "Desktop installer" "${desktop_paths[@]}"; then
    echo "desktop=true"
else
    echo "desktop=false"
fi

rebuilt=()
for name in "${extensions[@]}"; do
    paths=()
    while IFS= read -r path; do
        paths+=("$path")
    done < <(extension_paths "$name")
    if changed "$name extension" "${paths[@]}"; then
        rebuilt+=("$name")
    fi
done
# ${rebuilt[@]+…} because an empty array is unbound to the bash that ships
# with macOS, where this is also run.
echo "changed_extensions=$(json_list ${rebuilt[@]+"${rebuilt[@]}"})"
