#!/usr/bin/env bash
# A lint on what the workflows can spend without being asked.
#
# This repository is public, and the standard Linux and Windows runners cost a
# public repository nothing. A Mac runner is another matter here: the app is
# built with the Xcode 27 image, and the minutes on it are charged for. A
# workflow that asks for one and starts on every pull request spends money
# each time somebody pushes, which is how a month's budget went in an
# afternoon.
#
# So the rule is about the two together: a workflow that starts by itself on
# ordinary work (a pull request, a push to a branch, a schedule) may only ask
# for the runners that are free. One that asks for a Mac starts from a release
# tag or by hand, where each start is somebody's decision.
#
#   test-workflow-runners.sh             lints .github/workflows, then shows
#                                        that the lint notices the rule broken
set -euo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"

# Prints what is wrong with the workflow at $1; nothing when nothing is.
#
# The triggers are the keys under the top-level `on:`. A push counts as
# ordinary work when it names branches, or names nothing and so means every
# branch; a push limited to tags is a release. The runners are whatever
# `runs-on:` and a matrix's `os:` name, read off the lines that carry them, and
# every name that is not a standard Linux or Windows one is taken to be charged
# for: a new label has to be shown free by being added here.
lint() {
    awk -v name="$(basename "$1")" '
        function close_push() {
            if (in_push && (push_branches || !push_tags)) unasked = unasked " push-to-a-branch"
            in_push = 0
        }
        /^[^[:space:]#]/ {
            if (in_on) close_push()
            in_on = ($0 ~ /^on:/)
        }
        in_on && /^  [a-z_]+:/ {
            close_push()
            key = $1; sub(/:.*$/, "", key)
            if (key == "pull_request" || key == "pull_request_target" || key == "schedule") unasked = unasked " " key
            if (key == "push") { in_push = 1; push_branches = 0; push_tags = 0 }
        }
        in_on && in_push && /^    branches(-ignore)?:/ { push_branches = 1 }
        in_on && in_push && /^    tags(-ignore)?:/ { push_tags = 1 }
        /^[[:space:]]*#/ { next }
        /^[[:space:]]*(-[[:space:]]+)?(runs-on|os):/ {
            line = $0
            sub(/^[^:]*:[[:space:]]*/, "", line)
            sub(/[[:space:]]+#.*$/, "", line)
            gsub(/[][,"\047]/, " ", line)
            count = split(line, labels, /[[:space:]]+/)
            for (i = 1; i <= count; i++) {
                label = labels[i]
                if (label == "" || label ~ /^\$\{\{/ || label ~ /^(matrix\.os|\}\})$/) continue
                if (label ~ /^(ubuntu|windows)-(latest|[0-9]+(\.[0-9]+)?)$/) continue
                if (index(charged " ", " " label " ") == 0) charged = charged " " label
            }
        }
        END {
            if (in_on) close_push()
            if (unasked != "" && charged != "")
                print name ": starts by itself (" substr(unasked, 2) ") and asks for a runner that is charged for (" substr(charged, 2) ")."
        }
    ' "$1"
}

found=0
for workflow in "$root"/.github/workflows/*.yml; do
    found=$((found + 1))
    problems=$(lint "$workflow")
    if [ -n "$problems" ]; then
        echo "$problems" >&2
        echo "Start it from a tag or by hand (workflow_dispatch), or move it to a free runner." >&2
        exit 1
    fi
done
if [ "$found" -lt 2 ]; then
    echo "Found $found workflows under .github/workflows, so the lint read nothing." >&2
    exit 1
fi

# The same lint on workflows written to break the rule, and on ones written to
# keep it, so that a lint which reads nothing does not pass for one that found
# nothing wrong.
scratch=$(mktemp -d)
trap 'rm -rf "$scratch"' EXIT

workflow() {
    printf '%s\n' "name: Example" "" "on:" "$1" "" "permissions:" "  contents: read" "" \
        "jobs:" "  one:" "$2" "    steps:" "      - run: true" > "$scratch/example.yml"
}
refused() {
    local what=$1 found
    found=$(lint "$scratch/example.yml")
    if [ -z "$found" ]; then
        echo "FAIL: $what was let through." >&2
        cat "$scratch/example.yml" >&2
        exit 1
    fi
}
allowed() {
    local what=$1 found
    found=$(lint "$scratch/example.yml")
    if [ -n "$found" ]; then
        echo "FAIL: $what was refused: $found" >&2
        exit 1
    fi
}

mac='    runs-on: xcode-27'
free='    runs-on: ubuntu-latest'

workflow '  pull_request:' "$mac";                           refused "a Mac runner on every pull request"
workflow $'  pull_request:\n    paths:\n      - src/**' "$mac"; refused "a Mac runner on pull requests to some paths"
workflow $'  push:\n    branches: [main]' "$mac";            refused "a Mac runner on every push to main"
workflow '  push:' "$mac";                                   refused "a Mac runner on every push"
workflow $'  schedule:\n    - cron: "0 3 * * *"' "$mac";     refused "a Mac runner every night"
workflow $'  workflow_dispatch:\n  pull_request:' "$mac";    refused "a Mac runner by hand and on pull requests"
workflow '  pull_request:' '    runs-on: macos-latest';      refused "the standard Mac runner, which is not known to be free here"
workflow '  pull_request:' '    runs-on: ubuntu-latest-8-cores'; refused "a larger Linux runner"
workflow '  pull_request:' $'    runs-on: ${{ matrix.os }}\n    strategy:\n      matrix:\n        os: [windows-latest, xcode-27]'
refused "a Mac runner in a matrix"
workflow '  pull_request:' $'    runs-on: ${{ matrix.os }}\n    strategy:\n      matrix:\n        include:\n          - os: xcode-27'
refused "a Mac runner in a matrix's include"

workflow '  workflow_dispatch:' "$mac";                      allowed "a Mac runner started by hand"
workflow $'  push:\n    tags: ["v*"]' "$mac";                allowed "a Mac runner for a release tag"
workflow $'  push:\n    tags: ["v*"]\n  workflow_dispatch:' "$mac"; allowed "a Mac runner for a tag or by hand"
workflow '  pull_request:' "$free";                          allowed "a free runner on every pull request"
workflow '  pull_request:' $'    runs-on: ${{ matrix.os }}\n    strategy:\n      matrix:\n        os: [windows-latest, ubuntu-latest, ubuntu-24.04]'
allowed "free runners in a matrix"
workflow '  pull_request:' $'    # runs-on: xcode-27 is what this used to say\n    runs-on: ubuntu-latest'
allowed "a Mac runner named only in a comment"

echo "No workflow that starts by itself asks for a runner that is charged for."
