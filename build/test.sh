#!/usr/bin/env bash
# Runs the tests of everything that is not a .NET project: the scripts in this
# folder, and the client's own scripts.
#
#   build/test.sh            all of them
#   build/test.sh release    only the ones whose path contains the word
#
# A test is found by its name, so a new one runs here, and in CI, without
# being listed anywhere:
#
#   build/test-*.sh, build/*/test-*.sh   a script's test, beside the script
#   build/test-*.mjs                     the same, for a script written for Node
#   tests/client-scripts/*.test.mjs      src/Solo.Client/wwwroot's scripts, run
#                                        under Node with the browser stood in for
#
# Every test runs, whatever an earlier one did, and the ones that failed are
# named at the end. Needs bash, git, perl and Node; nothing here needs Docker or
# the .NET SDK.
set -uo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$root"
word=${1:-}

failed=()
ran=0
log=$(mktemp)
trap 'rm -f "$log"' EXIT

for script in build/test-*.sh build/*/test-*.sh; do
    [ -e "$script" ] || continue
    case "$script" in *"$word"*) ;; *) continue ;; esac
    ran=$((ran + 1))
    if bash "$script" > "$log" 2>&1; then
        echo "ok    $script"
    else
        echo "FAIL  $script"
        sed 's/^/      /' "$log"
        failed+=("$script")
    fi
done

node_tests=()
for script in build/test-*.mjs tests/client-scripts/*.test.mjs; do
    [ -e "$script" ] || continue
    case "$script" in *"$word"*) ;; *) continue ;; esac
    node_tests+=("$script")
done
if [ "${#node_tests[@]}" -gt 0 ]; then
    ran=$((ran + ${#node_tests[@]}))
    if node --test "${node_tests[@]}" > "$log" 2>&1; then
        for script in "${node_tests[@]}"; do echo "ok    $script"; done
    else
        echo "FAIL  node --test ${node_tests[*]}"
        sed 's/^/      /' "$log"
        failed+=("node --test")
    fi
fi

if [ "$ran" -eq 0 ]; then
    echo "No test matches '${word}'." >&2
    exit 1
fi
if [ "${#failed[@]}" -gt 0 ]; then
    echo
    echo "Failed: ${failed[*]}" >&2
    exit 1
fi
echo
echo "All ${ran} passed."
