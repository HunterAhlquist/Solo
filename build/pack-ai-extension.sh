#!/usr/bin/env bash
#
# Packages Solo AI, the extension with the MCP server — both halves — as an installable Solo package:
#
#   solo-mcp-<version>.zip         named for the manifest id, which stays "mcp"
#   ├── extension.json
#   ├── server/Solo.AI.dll         loaded in-process by the API, with the
#   │                              Assistant's providers beside it
#   ├── client/Solo.AI.Client.dll  downloaded by the browser, handed to the router
#   └── content/                   served at /api/extensions/mcp/content/:
#                                  stylesheets, and the Assistant's face,
#                                  bundled by npm from Solo.AI.Client/js
#
# The manifest's version is the package's identity — the host records it, the
# downgrade guard compares against it, and it names this file — so the script
# refuses to run when the manifest and either project disagree about it.
#
# Only assemblies the host does NOT already provide are packaged. Shipping a
# private copy of Solo.Shared, MudBlazor or the framework is the classic plugin
# bug: those resolve from the host, so a copy in the package is either ignored
# or, worse, loaded as a second distinct set of types. The filter below mirrors
# ExtensionLoadContext.IsShared on the server, and what the browser has already
# loaded on the client.
#
# Both halves build from the contract packages, through extensions/nuget.config,
# so build/pack-contract.sh has to have packed them first.
#
# Usage: build/pack-ai-extension.sh [output-directory]

set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
server="$root/extensions/AI/Solo.AI"
client="$root/extensions/AI/Solo.AI.Client"
output="${1:-$root/artifacts}"

version_of_manifest() {
    sed -n 's/.*"version"[[:space:]]*:[[:space:]]*"\([^"]*\)".*/\1/p' "$1" | head -1
}

version_of_project() {
    sed -n 's/.*<Version>\(.*\)<\/Version>.*/\1/p' "$1" | head -1
}

version=$(version_of_manifest "$server/extension.json")
if [ -z "$version" ]; then
    echo "error: no \"version\" in $server/extension.json" >&2
    exit 1
fi

for project in "$server/Solo.AI.csproj" "$client/Solo.AI.Client.csproj"; do
    declared=$(version_of_project "$project")
    if [ "$declared" != "$version" ]; then
        echo "error: extension.json says $version but $(basename "$project") says $declared." >&2
        echo "       Bump all three — the manifest names the package, the projects stamp the assemblies." >&2
        exit 1
    fi
done

# Restore would fail on its own without the packages, but naming the step is
# kinder than NU1101. artifacts/nuget is the source extensions/nuget.config
# maps them to.
contract=$(sed -n 's/.*Include="HunterAhlquist\.Solo\.Extensibility" Version="\([^"]*\)".*/\1/p' \
    "$server/Solo.AI.csproj" | head -1)
for id in Extensibility Shared; do
    if [ ! -f "$root/artifacts/nuget/HunterAhlquist.Solo.$id.$contract.nupkg" ]; then
        echo "error: no HunterAhlquist.Solo.$id $contract in artifacts/nuget. Run build/pack-contract.sh first." >&2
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

# Copies every published assembly the host does not already have. By name and not
# by prefix: the Assistant brings Microsoft.Extensions.AI and System.ClientModel,
# which the host has never heard of.
stage_private_assemblies() {
    local from="$1" to="$2" main="$3"
    for dll in "$from"/*.dll; do
        name=$(basename "$dll" .dll)
        case "$name" in
            Solo.Shared|Solo.Extensibility|MudBlazor*|Npgsql*|Microsoft.EntityFrameworkCore*) continue ;;
        esac
        if grep -qxF "$name" <<< "$framework"; then
            continue
        fi
        cp "$dll" "$to/"
    done

    if [ ! -f "$to/$main" ]; then
        echo "error: the publish output contained no $main." >&2
        exit 1
    fi
}

echo "Bundling the Assistant's face…"
(cd "$client/js" && npm ci --no-audit --no-fund && npm test && npm run build)

echo "Publishing Solo.AI $version (server)…"
dotnet publish "$server/Solo.AI.csproj" -c Release -o "$staging/server" --nologo
stage_private_assemblies "$staging/server" "$package/server" "Solo.AI.dll"

echo "Publishing Solo.AI.Client $version (client)…"
dotnet build "$client/Solo.AI.Client.csproj" -c Release -o "$staging/client" --nologo
# The browser has everything else already: the page's libraries come with the host.
cp "$staging/client/Solo.AI.Client.dll" "$package/client/"

cp "$server/extension.json" "$package/extension.json"
if [ -d "$server/content" ]; then
    cp -R "$server/content" "$package/content"
fi

mkdir -p "$output"
output="$(cd "$output" && pwd)"
archive="$output/solo-mcp-$version.zip"
rm -f "$archive"
# -X drops extra file attributes so the same input produces the same bytes.
(cd "$package" && zip -qrX "$archive" .)

echo "Packaged $archive"
unzip -l "$archive"
