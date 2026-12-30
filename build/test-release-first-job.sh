#!/usr/bin/env bash
# A lint on where ci.yml can refuse a release.
#
# The first job, `changes`, is where a tag is refused before anything is built
# or published: a channel it does not belong to, a commit that is not on main,
# an extension whose version went down. That only holds while three things
# about the workflow's structure do, and none of them is visible from inside
# the job, so they are checked here:
#
#   * the version check is a step of that job, not of one that runs after the
#     image has been pushed (which is where the same question is asked a
#     second time, when the manifest is assembled);
#   * every other job needs that job, so none starts beside it;
#   * a job that runs under always(), failure() or !cancelled() names that
#     job's result. Those functions drop the implicit "everything I need
#     succeeded", and the first job's outputs up to its failing step are still
#     there to satisfy a condition written in terms of them. The release job
#     is such a job.
#
#   test-release-first-job.sh            lints ci.yml, then shows that the
#                                        lint notices each rule being broken
set -euo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
workflow="$root/.github/workflows/ci.yml"

first=changes
step="Check that no extension's version went down"

# What the lint needs to know of a workflow, one fact a line:
#   job <name> | needs <job> <text> | if <job> <text> | step <job> <name>
# A multi-line `if: >-` is gathered onto its one line.
facts() {
    awk '
        /^jobs:[[:space:]]*$/ { jobs = 1; next }
        !jobs { next }
        /^[^[:space:]#]/ { jobs = 0; next }
        /^  [A-Za-z0-9_-]+:[[:space:]]*$/ {
            flush()
            job = $1; sub(/:$/, "", job)
            print "job " job
            next
        }
        job == "" { next }
        /^    if:/ {
            flush()
            condition = $0; sub(/^    if:[[:space:]]*/, "", condition)
            gathering = 1
            next
        }
        gathering && /^      / { condition = condition " " $0; next }
        { flush() }
        /^    needs:/ {
            text = $0; sub(/^    needs:[[:space:]]*/, "", text)
            print "needs " job " " text
        }
        /^      - name: / {
            text = $0; sub(/^      - name: /, "", text)
            print "step " job " " text
        }
        function flush() {
            if (gathering) print "if " job " " condition
            gathering = 0
        }
        END { flush() }
    ' "$1"
}

# Prints what is wrong with the workflow at $1; nothing when nothing is.
lint() {
    local all kind job text
    local jobs=() needing=() guarded=() has_step=false
    all=$(facts "$1")

    while read -r kind job text; do
        case "$kind" in
            job) jobs+=("$job") ;;
            needs)
                case " ${text//[][,]/ } " in *" $first "*) needing+=("$job") ;; esac ;;
            step)
                if [ "$text" = "$step" ]; then
                    if [ "$job" = "$first" ]; then
                        has_step=true
                    else
                        echo "'$step' is a step of the $job job. It has to be in $first, which runs before anything is published."
                    fi
                fi ;;
            if)
                case "$text" in
                    *'always()'*|*'failure()'*|*'cancelled()'*)
                        case "$text" in
                            *"needs.$first.result == 'success'"*) ;;
                            *) guarded+=("$job") ;;
                        esac ;;
                esac ;;
        esac
    done <<< "$all"

    if [ ${#jobs[@]} -lt 2 ]; then
        echo "Found ${#jobs[@]} jobs in $1, so the lint did not read the workflow."
        return
    fi
    case " ${jobs[*]} " in
        *" $first "*) ;;
        *) echo "There is no $first job." ;;
    esac
    if ! $has_step; then
        echo "The $first job has no step named '$step'."
    fi
    for job in "${jobs[@]}"; do
        [ "$job" != "$first" ] || continue
        case " ${needing[*]-} " in
            *" $job "*) ;;
            *) echo "The $job job does not need $first, so it can start before a tag has been checked." ;;
        esac
    done
    for job in ${guarded[@]+"${guarded[@]}"}; do
        echo "The $job job runs whatever came before it and does not ask for needs.$first.result == 'success', so it runs for a tag that $first refused."
    done
}

problems=$(lint "$workflow")
if [ -n "$problems" ]; then
    echo "$problems" >&2
    exit 1
fi

# The same lint on copies with one rule broken each, so that a lint which has
# stopped reading the workflow does not pass for one that found nothing wrong.
scratch=$(mktemp -d)
trap 'rm -rf "$scratch"' EXIT

notices() {
    local what=$1 expected=$2 script=$3 found
    sed "$script" "$workflow" > "$scratch/ci.yml"
    if cmp -s "$workflow" "$scratch/ci.yml"; then
        echo "FAIL: $what: the edit that breaks the rule changed nothing, so nothing was tested." >&2
        exit 1
    fi
    found=$(lint "$scratch/ci.yml")
    case "$found" in
        *"$expected"*) ;;
        *)
            echo "FAIL: $what: expected the lint to say '$expected'. It said:" >&2
            echo "${found:-(nothing)}" >&2
            exit 1 ;;
    esac
}

notices "the version check taken out of the first job" \
    "has no step named" \
    "s/^      - name: Check that no extension's version went down\$/      - name: Something else/"

notices "a job that does not wait for the first job" \
    "does not need $first" \
    's/^    needs: \[changes, /    needs: [/'

notices "the release job no longer asking for the first job's result" \
    "The release job runs whatever came before it" \
    "/^      needs\\.changes\\.result == 'success' &&\$/d"

echo "ci.yml refuses a release in its first job, and nothing publishes without it."
