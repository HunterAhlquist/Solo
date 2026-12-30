#!/usr/bin/env bash
# Decides what a release has to rebuild: the server image, the desktop
# installers, and which of the extension packages under extensions/. Each is
# diffed against the previous release over the inputs that can actually change
# it, so a component nothing touched is neither rebuilt nor attached a second
# time. docs/releases.md has the reasoning. ci.yml reads the image's and the
# extensions' answers, and release-desktop.yml the installers'.
#
# The extensions are found, not listed: every folder under extensions/ is one,
# its manifest is Solo.<Name>/extension.json, and its inputs follow from its
# name. A new extension needs no change here or in the workflow. A folder
# without that manifest is refused, not passed over, and so are two folders
# whose manifests give the same id.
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

# The folders come from what git tracks, and each has to hold its manifest. To
# look for the manifests instead is to pass over an extension that lost its
# own, or keeps it under another name: nothing tests or packs that extension
# then, and a release carries its previous package forward as if it had not
# changed. Build output left behind by an extension that is gone is not
# tracked, so it is not taken for one.
#
# The list is read into a variable first, so that git failing stops the script
# here and does not read as a repository with fewer extensions.
#
# git writes a path it finds unusual inside double quotes, with escapes. Other
# than ASCII is not unusual with core.quotePath off, and for what stays quoted
# (a quote, a backslash or a control character in a file's name) the opening
# quote is dropped below. Only the folder's own name is read from the line, so
# what a file deeper in is called cannot fail an extension that is in order.
tracked=$(git -c core.quotePath=false ls-files -- extensions)
extensions=()
without_manifest=()
latest=""
while IFS= read -r path; do
    path="${path#\"}"
    inside="${path#extensions/}"
    case "$inside" in
        */*) name="${inside%%/*}" ;;
        *) continue ;; # a file of extensions/ itself, or no line at all
    esac
    # git lists paths in order, so a folder's files follow one another.
    [ "$name" != "$latest" ] || continue
    latest="$name"
    if [[ "$name" =~ ^[A-Za-z0-9._-]+$ ]] && [ -f "extensions/$name/Solo.$name/extension.json" ]; then
        extensions+=("$name")
    else
        without_manifest+=("$name")
    fi
done <<< "$tracked"

if [ "${#without_manifest[@]}" -gt 0 ]; then
    for name in "${without_manifest[@]}"; do
        echo "::error::extensions/${name}/ has no Solo.${name}/extension.json. Every folder under extensions/ has to be an extension with its manifest there; without it the extension would be neither tested nor packaged." >&2
    done
    exit 1
fi

# A package is named for its manifest's id, solo-<id>-<version>.zip, and the
# release's manifest keeps one entry for an id. Two folders with one id would
# each build a package, and one would take the other's place in the release
# with nothing to show for it. So an id belongs to one folder, and the run
# stops here, on the pull request, when it does not.
#
# The id is read line by line in the shell, with no command whose failure
# could be taken for a manifest without one. The pattern is the loader's own
# (ExtensionPackageLoader.IdPattern): an id it would refuse is refused here.
id_field='"id"[[:space:]]*:[[:space:]]*"([^"]*)"'
id_shape='^[a-z0-9][a-z0-9-]{0,63}$'
ids=()
clash=false
for name in ${extensions[@]+"${extensions[@]}"}; do
    manifest="extensions/$name/Solo.$name/extension.json"
    id=""
    while IFS= read -r line || [ -n "$line" ]; do
        if [[ "$line" =~ $id_field ]]; then
            id="${BASH_REMATCH[1]}"
            break
        fi
    done < "$manifest"
    if ! [[ "$id" =~ $id_shape ]]; then
        echo "::error::${manifest} needs an \"id\" of lower-case letters, digits and hyphens; it gives \"${id}\"." >&2
        exit 1
    fi
    for (( at = 0; at < ${#ids[@]}; at++ )); do
        if [ "${ids[$at]}" = "$id" ]; then
            echo "::error::extensions/${extensions[$at]}/ and extensions/${name}/ both have the id \"${id}\". Their packages would have one name, and one would replace the other in a release." >&2
            clash=true
        fi
    done
    ids+=("$id")
done
if [ "$clash" = true ]; then
    exit 1
fi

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
