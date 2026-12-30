#!/usr/bin/env bash
#
# Packages one of the extensions under extensions/ — both halves — as an
# installable Solo package. <Name> is its folder there: AI, Roadmap, DesignDocs.
#
#   solo-<id>-<version>.zip             <id> and <version> from the manifest
#   ├── extension.json
#   ├── server/Solo.<Name>.dll          loaded in-process by the API, with any
#   │                                   library only this extension uses
#   ├── client/Solo.<Name>.Client.dll   downloaded by the browser, handed to the router
#   └── content/                        served at /api/extensions/<id>/content/
#
# The manifest's version is the package's identity — the host records it, the
# downgrade guard compares against it, and it names this file. It is written
# nowhere else: extensions/Directory.Build.props stamps it on both assemblies.
#
# Only assemblies the host does NOT already provide are packaged. Shipping a
# private copy of Solo.Shared, MudBlazor or the framework is the classic plugin
# bug: those resolve from the host, so a copy in the package is either ignored
# or, worse, loaded as a second distinct set of types. The filter below mirrors
# ExtensionLoadContext.IsShared on the server, and what the browser has already
# loaded on the client.
#
# An extension whose client half has a js/ folder with a package.json has
# scripts to bundle: they are tested and built first, since the bundle lands in
# content/ and, for Design Docs, in the server assembly too.
#
# Both halves build from the contract packages, through extensions/nuget.config,
# so build/pack-contract.sh has to have packed them first.
#
# The finished package is then put to the host's own code
# (tests/Solo.Extension.PackageCheck): the loader has to load it, and its
# version has to be one the updater can read. One that fails is deleted and the
# script fails, so no step after this one finds a package that servers would
# refuse or never be offered.
#
# With SOLO_DEVELOPMENT_PACKAGE set to a folder, the package is also laid out
# there unzipped, for Extensions__DevelopmentDirectories.
#
# Usage: build/pack-extension.sh <Name> [output-directory]

set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"

name="${1:-}"
if [ -z "$name" ] || [ ! -d "$root/extensions/$name/Solo.$name" ]; then
    echo "usage: build/pack-extension.sh <Name> [output-directory]" >&2
    echo "       <Name> is a folder under extensions/ holding Solo.<Name> and Solo.<Name>.Client:" >&2
    for manifest in "$root"/extensions/*/Solo.*/extension.json; do
        echo "         $(basename "$(dirname "$(dirname "$manifest")")")" >&2
    done
    exit 1
fi

server="$root/extensions/$name/Solo.$name"
client="$root/extensions/$name/Solo.$name.Client"
output="${2:-$root/artifacts}"

# The loader uses the manifest's id and version for package identity and
# downgrade checks, and the id is the package's address under /api/extensions/.
# They are read by the same lines that check, in build/release-inputs.sh, that
# no two extensions would be packaged under one name.
. "$root/build/extension-manifest.sh"
id=$(manifest_field "$server/extension.json" id)
version=$(manifest_field "$server/extension.json" version)
if [ -z "$id" ] || [ -z "$version" ]; then
    echo "error: $server/extension.json needs an \"id\" and a \"version\"." >&2
    exit 1
fi

# Restore would fail on its own without the packages, but naming the step is
# kinder than NU1101. artifacts/nuget is the source extensions/nuget.config
# maps them to.
contract=$(sed -n 's/.*Include="HunterAhlquist\.Solo\.Extensibility" Version="\([^"]*\)".*/\1/p' \
    "$root/extensions/Directory.Packages.props" | head -1)
for package in Extensibility Shared; do
    if [ ! -f "$root/artifacts/nuget/HunterAhlquist.Solo.$package.$contract.nupkg" ]; then
        echo "error: no HunterAhlquist.Solo.$package $contract in artifacts/nuget. Run build/pack-contract.sh first." >&2
        exit 1
    fi
done

staging=$(mktemp -d)
trap 'rm -rf "$staging"' EXIT
package="$staging/package"
mkdir -p "$package/server" "$package/client"

# What the ASP.NET Core and .NET frameworks bring, by name. Publishing leaves out
# most of it but not a library that a dependency wants at a newer patch than this
# SDK knows of, and the loader would pass over that one anyway: a library the host
# has is always the host's.
framework=$(dotnet --list-runtimes |
    sed -nE 's/^Microsoft\.(AspNetCore|NETCore)\.App (10\.[^ ]*) \[(.*)\]$/\3\/\2/p' |
    while read -r directory; do ls "$directory"; done | sed -n 's/\.dll$//p' | sort -u)
if [ -z "$framework" ]; then
    echo "error: no .NET 10 runtime found to tell what the host already has." >&2
    exit 1
fi

# Copies every built assembly the host does not already have. By name and not
# by prefix: Solo AI brings Microsoft.Extensions.AI and System.ClientModel,
# which the host has never heard of, and a rule that dropped every Microsoft.*
# or System.* would leave them out of the package without a word.
stage_private_assemblies() {
    local from="$1" to="$2" main="$3"
    for dll in "$from"/*.dll; do
        assembly=$(basename "$dll" .dll)
        case "$assembly" in
            Solo.Shared|Solo.Extensibility|MudBlazor*|Npgsql*|Microsoft.EntityFrameworkCore*) continue ;;
        esac
        if grep -qxF "$assembly" <<< "$framework"; then
            continue
        fi
        cp "$dll" "$to/"
    done

    if [ ! -f "$to/$main" ]; then
        echo "error: the build output contained no $main." >&2
        exit 1
    fi
}

if [ -f "$client/js/package.json" ]; then
    echo "Bundling Solo.$name.Client's scripts…"
    (cd "$client/js" && npm ci --no-audit --no-fund && npm test && npm run build)
fi

echo "Publishing Solo.$name $version (server)…"
dotnet publish "$server/Solo.$name.csproj" -c Release -o "$staging/server" --nologo
stage_private_assemblies "$staging/server" "$package/server" "Solo.$name.dll"

echo "Building Solo.$name.Client $version (client)…"
dotnet build "$client/Solo.$name.Client.csproj" -c Release -o "$staging/client" --nologo
stage_private_assemblies "$staging/client" "$package/client" "Solo.$name.Client.dll"

cp "$server/extension.json" "$package/extension.json"
if [ -d "$server/content" ]; then
    cp -R "$server/content" "$package/content"
fi

mkdir -p "$output"
output="$(cd "$output" && pwd)"
archive="$output/solo-$id-$version.zip"
rm -f "$archive"
# -X drops extra file attributes so the same input produces the same bytes.
(cd "$package" && zip -qrX "$archive" .)

# Whether a server would take this as an update is asked of the code a server
# runs, not checked here a second time in shell: the rules are the loader's and
# the updater's, and a copy of them is what goes stale. The package is removed
# when the answer is no, because an upload step looks for it by name.
if ! dotnet run --project "$root/tests/Solo.Extension.PackageCheck" -c Release -- "$archive"; then
    rm -f "$archive"
    echo "error: $(basename "$archive") was not kept: it is not a package a server would install." >&2
    exit 1
fi

if [ -n "${SOLO_DEVELOPMENT_PACKAGE:-}" ]; then
    mkdir -p "$SOLO_DEVELOPMENT_PACKAGE"
    cp -R "$package/." "$SOLO_DEVELOPMENT_PACKAGE/"
fi

echo "Packaged $archive"
unzip -l "$archive"
