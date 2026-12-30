#!/usr/bin/env bash
# Reads a field of an extension's manifest, for the build scripts that have to
# agree on it: build/release-inputs.sh finds the extensions and checks that no
# two would make the same package, build/pack-extension.sh names the package,
# and build/expect-extension-packages.sh looks for it in a release. They source
# this file, so there is one reading and they cannot differ.
#
#   . build/extension-manifest.sh
#   id=$(manifest_field extensions/AI/Solo.AI/extension.json id)
#
# The shell has no JSON parser, and this is not one. It is strict instead: the
# field has to be written once in the whole file, with a string for its value,
# and anything else is an error. With two "id"s in a file, which of them a
# reader takes depends on the reader, and that is how the check and the package
# come to disagree; with one, the scripts all take that one. It is all done in
# the shell, with no command whose failure could pass for a manifest without
# the field.
#
# What it cannot tell is where in the file the field is. An "id" written once,
# inside an object of the manifest, is read here as the manifest's id, and the
# loader, which parses the file, finds the manifest has none. That package does
# not get as far as a release: build/pack-extension.sh puts what it packed to
# the loader itself (tests/Solo.Extension.PackageCheck) and deletes a package
# the loader refuses.
#
# Prints the value. Fails, with the reason on stderr, when the file cannot be
# read or the field is not there exactly once as a string. Assign it on a line
# of its own (not `local id=$(…)`, which hides the failure from `set -e`).
manifest_field() {
    local file="$1" field="$2"
    local key="\"$field\"[[:space:]]*:"
    local pair="^\"$field\"[[:space:]]*:[[:space:]]*\"([^\"]*)\""
    local line rest value="" count=0 text=false

    if [ ! -f "$file" ] || [ ! -r "$file" ]; then
        echo "error: cannot read ${file}." >&2
        return 1
    fi
    while IFS= read -r line || [ -n "$line" ]; do
        rest="$line"
        while [[ "$rest" =~ $key ]]; do
            count=$((count + 1))
            # From this key on, to see its own value and not a later key's.
            rest="${BASH_REMATCH[0]}${rest#*"${BASH_REMATCH[0]}"}"
            if [[ "$rest" =~ $pair ]]; then
                value="${BASH_REMATCH[1]}"
                text=true
            fi
            rest="${rest#"\"$field\""}"
        done
    done < "$file"

    if [ "$count" -ne 1 ]; then
        echo "error: ${file} has to give \"${field}\" exactly once; it is there ${count} times." >&2
        return 1
    fi
    if [ "$text" != true ]; then
        echo "error: \"${field}\" in ${file} is not a string." >&2
        return 1
    fi
    printf '%s\n' "$value"
}
