#!/usr/bin/env bash
# A lint on where the release workflows can refuse a tag.
#
# Two workflows write to a tag's release: ci.yml, with the image and the
# extension packages, and release-desktop.yml, with the installers. They start
# from the same tag and neither waits for the other. The first job of each,
# `changes`, is where a tag is refused before anything is built or published:
# a channel it does not belong to, a commit that is not on main, an extension
# whose version went down. That only holds while a few things about the shape
# of each workflow do, and none of them is visible from inside the job, so
# they are checked here, for both:
#
#   * the version check is a step of that job, not of one that runs after
#     something has been published (the same question is asked a second time
#     when the manifest is assembled, which in ci.yml is after the image has
#     been pushed), and it runs build/extension-version-gate.sh with the tag,
#     which is what has it compare with the manifest the release replaces;
#   * every other job needs that job, so none starts beside it;
#   * a job that runs under always(), failure() or !cancelled() names that
#     job's result. Those functions drop the implicit "everything I need
#     succeeded", and the first job's outputs up to its failing step are still
#     there to satisfy a condition written in terms of them. Both release jobs
#     are such jobs.
#
# One workflow holding to this and the other not is a tag refused by one and
# half released by the other, which is why they are linted together.
#
#   test-release-first-job.sh            lints both, then shows that the lint
#                                        notices each rule being broken
set -euo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
workflows=("$root/.github/workflows/ci.yml" "$root/.github/workflows/release-desktop.yml")

first=changes
step="Check that no extension's version went down"
command='        run: bash build/extension-version-gate.sh "$PREVIOUS" "$TAG"'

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
    local all kind job text name
    local jobs=() needing=() guarded=() has_step=false
    name=$(basename "$1")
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
                        echo "$name: '$step' is a step of the $job job. It has to be in $first, which runs before anything is published."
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
        echo "$name: found ${#jobs[@]} jobs, so the lint did not read the workflow."
        return
    fi
    case " ${jobs[*]} " in
        *" $first "*) ;;
        *) echo "$name: there is no $first job." ;;
    esac
    if ! $has_step; then
        echo "$name: the $first job has no step named '$step'."
    fi
    # The step being there is no use unless it runs the gate, and with the tag:
    # without one the gate compares with the previous tag alone.
    if ! grep -qxF -- "$command" "$1"; then
        echo "$name: no step runs the gate as '${command#        run: }', so a tag is not compared with the manifest its release replaces."
    fi
    for job in "${jobs[@]}"; do
        [ "$job" != "$first" ] || continue
        case " ${needing[*]-} " in
            *" $job "*) ;;
            *) echo "$name: the $job job does not need $first, so it can start before a tag has been checked." ;;
        esac
    done
    for job in ${guarded[@]+"${guarded[@]}"}; do
        echo "$name: the $job job runs whatever came before it and does not ask for needs.$first.result == 'success', so it runs for a tag that $first refused."
    done
}

for workflow in "${workflows[@]}"; do
    problems=$(lint "$workflow")
    if [ -n "$problems" ]; then
        echo "$problems" >&2
        exit 1
    fi
done

# The same lint on copies with one rule broken each, so that a lint which has
# stopped reading a workflow does not pass for one that found nothing wrong.
scratch=$(mktemp -d)
trap 'rm -rf "$scratch"' EXIT

notices() {
    local what=$1 expected=$2 script=$3 found
    sed "$script" "$workflow" > "$scratch/$(basename "$workflow")"
    if cmp -s "$workflow" "$scratch/$(basename "$workflow")"; then
        echo "FAIL: $(basename "$workflow"): $what: the edit that breaks the rule changed nothing, so nothing was tested." >&2
        exit 1
    fi
    found=$(lint "$scratch/$(basename "$workflow")")
    case "$found" in
        *"$expected"*) ;;
        *)
            echo "FAIL: $(basename "$workflow"): $what: expected the lint to say '$expected'. It said:" >&2
            echo "${found:-(nothing)}" >&2
            exit 1 ;;
    esac
}

for workflow in "${workflows[@]}"; do
    notices "the version check taken out of the first job" \
        "has no step named" \
        "s/^      - name: Check that no extension's version went down\$/      - name: Something else/"

    notices "the gate run without the tag" \
        "no step runs the gate as" \
        's/^        run: bash build\/extension-version-gate.sh "\$PREVIOUS" "\$TAG"$/        run: bash build\/extension-version-gate.sh "$PREVIOUS"/'

    notices "a job that does not wait for the first job" \
        "does not need $first" \
        's/^    needs: \[changes, /    needs: [/'

    notices "the release job no longer asking for the first job's result" \
        "the release job runs whatever came before it" \
        "/^      needs\\.changes\\.result == 'success' &&\$/d"
done

echo "ci.yml and release-desktop.yml refuse a tag in their first jobs, and neither publishes without it."
