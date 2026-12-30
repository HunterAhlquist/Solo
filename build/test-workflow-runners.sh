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
# So the rule is about the two together: a workflow that starts by itself may
# only ask for the runners that are free. One that asks for anything else
# starts from a release tag or by hand, where each start is somebody's
# decision.
#
# Both halves are lists of what is allowed, and everything else is refused,
# because the ways to start a workflow and to name a runner are many and what
# matters is the one nobody thought of:
#
#   * "by a tag or by hand" is `workflow_dispatch`, and a `push` that names
#     tags and no branches. Any other trigger starts by itself: a pull request,
#     a schedule, another workflow finishing, and whatever is added next.
#   * "free" is one of the standard Linux and Windows labels listed below,
#     written out, or a `${{ matrix.<key> }}` whose every value in that job's
#     matrix is one. A Mac, a larger runner, a self-hosted one, a runner group,
#     a label that comes from an input or a variable, a label that only looks
#     like one of the standard ones, and a job that hands itself to another
#     workflow are all taken to be charged for, since nothing here shows they
#     are not. A new label is shown free by being added to the list.
#
# The workflows are read with a YAML parser (Ruby's, which the runners and a
# Mac both have), not by matching lines: a rule about `runs-on:` that only
# knows one way of writing it passes the others. They are read from the
# parser's tree and not from the values it would build, because those lose
# what matters here: a key written twice keeps only its second value, and
# `on` becomes the boolean, the same key as a `true:` beside it. So a key
# written twice is a workflow that could not be read, every scalar is its
# text, and a merge key, which Actions does not read either, is refused.
#
# Letter case is taken out before anything is compared. Actions does not go by
# it for a key, a trigger, a matrix property or a runner's label, so `Runs-On:`
# beside `runs-on:` is the same key twice, and an include row that sets `OS`
# sets the `os` the job runs on. Read with the case kept, each of those was a
# free runner and a second line the lint never looked at.
#
#   test-workflow-runners.sh             lints .github/workflows, then shows
#                                        that the lint notices the rule broken
set -euo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"

if ! command -v ruby > /dev/null; then
    echo "The workflow lint needs ruby, for its YAML parser, and there is none on the PATH." >&2
    exit 1
fi

# Prints what is wrong with each workflow given; nothing when nothing is.
# Exits 2 when a file could not be read as a workflow at all.
lint() {
    ruby -ryaml -e '
        FREE = %w[ubuntu-latest ubuntu-24.04 ubuntu-22.04 windows-latest windows-2025 windows-2022].freeze
        MATRIX = /\A\$\{\{\s*matrix\.([a-z0-9_-]+)\s*\}\}\z/

        class Unreadable < StandardError; end

        # The tree as text, lists and maps: no value is turned into a number or
        # a boolean, an empty or null scalar is nil, and a map says so when a
        # key is written twice. Keys are held in lower case, so that twice
        # means twice as Actions would count it.
        def plain(node, anchors)
          value =
            case node
            when Psych::Nodes::Alias
              raise Unreadable, "an alias to nothing" unless anchors.key?(node.anchor)
              return anchors[node.anchor]
            when Psych::Nodes::Scalar
              node.plain && node.value =~ /\A(~|null|Null|NULL|)\z/ ? nil : node.value
            when Psych::Nodes::Sequence
              node.children.map { |child| plain(child, anchors) }
            when Psych::Nodes::Mapping
              node.children.each_slice(2).each_with_object({}) do |(key, child), map|
                raise Unreadable, "a key that is not text" unless key.is_a?(Psych::Nodes::Scalar)
                raise Unreadable, "a merge key (<<)" if key.value == "<<"
                name = key.value.downcase
                raise Unreadable, "the key #{key.value} written twice" if map.key?(name)
                map[name] = plain(child, anchors)
              end
            else
              raise Unreadable, "something that is not a value"
            end
          anchors[node.anchor] = value if node.anchor
          value
        end

        def filled?(list)
          items = list.is_a?(Array) ? list : [list]
          !items.empty? && items.all? { |item| item.is_a?(String) && !item.empty? }
        end

        # Why a workflow starts by itself, as a list of words; empty when every
        # way it starts is a tag or somebody asking.
        def unasked(on)
          triggers =
            case on
            when String then { on.downcase => nil }
            when Array then on.map { |name| [name.is_a?(String) ? name.downcase : name, nil] }.to_h
            when Hash then on
            else {}
            end
          raise Unreadable, "no triggers" if triggers.empty? || !triggers.keys.all? { |name| name.is_a?(String) }
          triggers.map do |name, filter|
            case name
            when "workflow_dispatch" then nil
            when "push"
              filter = {} unless filter.is_a?(Hash)
              tags = %w[tags tags-ignore].select { |key| filter.key?(key) }
              branches = %w[branches branches-ignore].any? { |key| filter.key?(key) }
              !tags.empty? && tags.all? { |key| filled?(filter[key]) } && !branches ? nil : "push to a branch"
            else name
            end
          end.compact
        end

        # The runners a job asks for that are not shown to be free.
        def charged(name, job)
          return ["#{name}: not a job that could be read"] unless job.is_a?(Hash)
          return ["#{name}: runs another workflow (#{job["uses"]})"] if job.key?("uses")
          asked = job["runs-on"]
          labels =
            case asked
            when String then [asked]
            when Array then asked
            else return ["#{name}: #{asked.nil? ? "no runs-on" : "a runner group"}"]
            end
          return ["#{name}: no runs-on"] if labels.empty?
          labels.flat_map do |label|
            next ["#{name}: a label that is not text"] unless label.is_a?(String)
            next [] if FREE.include?(label.downcase)
            key = label.downcase[MATRIX, 1]
            next ["#{name}: #{label}"] unless key
            matrix = job["strategy"].is_a?(Hash) ? job["strategy"]["matrix"] : nil
            next ["#{name}: #{label}, from a matrix that is not written out"] unless matrix.is_a?(Hash)
            listed = matrix[key]
            next ["#{name}: #{label}, from a matrix value that is not a list"] unless listed.nil? || listed.is_a?(Array)
            includes = matrix["include"]
            next ["#{name}: #{label}, from a matrix include that is not written out"] unless includes.nil? || includes.is_a?(Array)
            # A new list, and never one of the two being read: an alias can
            # make the include the very list of values, and appending to a
            # list while walking it does not end.
            given = Array(includes).reject { |row| row.is_a?(Hash) && !row.key?(key) }
                                   .map { |row| row.is_a?(Hash) ? row[key] : :unreadable }
            values = Array(listed) + given
            next ["#{name}: #{label}, which the matrix gives no value"] if values.empty?
            values.reject { |value| value.is_a?(String) && FREE.include?(value.downcase) }
                  .map { |value| "#{name}: #{value.is_a?(String) ? value : "a matrix value that is not text"}" }
          end
        end

        unreadable = false
        ARGV.each do |path|
          file = File.basename(path)
          begin
            documents = Psych.parse_stream(File.read(path)).children
            raise Unreadable, "#{documents.size} documents" unless documents.size == 1
            doc = plain(documents[0].children[0], {})
            raise Unreadable, "no map at the top" unless doc.is_a?(Hash)
            raise Unreadable, "no jobs" unless doc["jobs"].is_a?(Hash) && !doc["jobs"].empty?
            starts = unasked(doc["on"])
          rescue Unreadable, Psych::Exception => error
            puts "#{file}: could not be read as a workflow: #{error.message.lines.first.strip}."
            unreadable = true
            next
          end
          asks = doc["jobs"].flat_map { |name, job| charged(name, job) }
          next if starts.empty? || asks.empty?
          puts "#{file}: starts by itself (#{starts.join(", ")}) and asks for a runner that is not shown to be free (#{asks.join("; ")})."
        end
        exit 2 if unreadable
      ' "$@"
}

workflows=("$root"/.github/workflows/*.yml "$root"/.github/workflows/*.yaml)
found=()
for workflow in "${workflows[@]}"; do
    [ -f "$workflow" ] && found+=("$workflow")
done
if [ "${#found[@]}" -lt 2 ]; then
    echo "Found ${#found[@]} workflows under .github/workflows, so the lint read nothing." >&2
    exit 1
fi

status=0
problems=$(lint "${found[@]}") || status=$?
if [ -n "$problems" ] || [ "$status" -ne 0 ]; then
    echo "$problems" >&2
    echo "Start it from a tag or by hand (workflow_dispatch), or move it to a free runner." >&2
    exit 1
fi

# The same lint on workflows written to break the rule, and on ones written to
# keep it, so that a lint which reads nothing does not pass for one that found
# nothing wrong. $1 is the `on:` block and $2 the body of the one job.
scratch=$(mktemp -d)
trap 'rm -rf "$scratch"' EXIT

workflow() {
    printf '%s\n' "name: Example" "$1" "permissions:" "  contents: read" \
        "jobs:" "  one:" "$2" > "$scratch/example.yml"
}
refused() {
    local what=$1 said
    said=$(lint "$scratch/example.yml" || true)
    if [ -z "$said" ]; then
        echo "FAIL: $what was let through." >&2
        cat "$scratch/example.yml" >&2
        exit 1
    fi
}
allowed() {
    local what=$1 said
    said=$(lint "$scratch/example.yml" || true)
    if [ -n "$said" ]; then
        echo "FAIL: $what was refused: $said" >&2
        exit 1
    fi
}

steps=$'\n    steps:\n      - run: "true"'
mac="    runs-on: xcode-27$steps"
free="    runs-on: ubuntu-latest$steps"
matrix() { printf '    runs-on: ${{ matrix.%s }}\n    strategy:\n      matrix:\n%s%s' "$1" "$2" "$steps"; }

# Every way of starting by itself, each with a Mac runner.
workflow $'on:\n  pull_request:' "$mac";                              refused "a Mac runner on every pull request"
workflow $'on:\n  pull_request:\n    paths:\n      - src/**' "$mac";  refused "a Mac runner on pull requests to some paths"
workflow 'on: pull_request' "$mac";                                   refused "a Mac runner on pull requests, the trigger written on one line"
workflow 'on: [workflow_dispatch, pull_request]' "$mac";              refused "a Mac runner on pull requests, the triggers written as a list"
workflow $'"on":\n  pull_request:' "$mac";                            refused "a Mac runner on pull requests, the key quoted"
workflow $'on:\n  pull_request_target:' "$mac";                       refused "a Mac runner on pull_request_target"
workflow $'on:\n  push:\n    branches: [main]' "$mac";                refused "a Mac runner on every push to main"
workflow $'on:\n  push:' "$mac";                                      refused "a Mac runner on every push"
workflow 'on: push' "$mac";                                           refused "a Mac runner on every push, written on one line"
workflow $'on:\n  push:\n    paths: ["src/**"]' "$mac";               refused "a Mac runner on pushes to some paths"
workflow $'on:\n  push:\n    tags: ["v*"]\n    branches: [main]' "$mac"; refused "a Mac runner on tags and on main"
workflow $'on:\n  schedule:\n    - cron: "0 3 * * *"' "$mac";         refused "a Mac runner every night"
workflow $'on:\n  workflow_run:\n    workflows: [CI]\n    types: [completed]' "$mac"; refused "a Mac runner after every CI run"
workflow $'on:\n  merge_group:' "$mac";                               refused "a Mac runner for the merge queue"
workflow $'on:\n  issue_comment:\n    types: [created]' "$mac";       refused "a Mac runner on every comment"
workflow $'on:\n  workflow_dispatch:\n  pull_request:' "$mac";        refused "a Mac runner by hand and on pull requests"

# Every way of asking for a runner that is not shown to be free, each on a
# pull request.
pr=$'on:\n  pull_request:'
workflow "$pr" "    runs-on: macos-latest$steps";                     refused "the standard Mac runner, which is not known to be free here"
workflow "$pr" "    runs-on: ubuntu-latest-8-cores$steps";            refused "a larger Linux runner"
workflow "$pr" "    runs-on: [self-hosted, macOS]$steps";             refused "a self-hosted runner, as a list on one line"
workflow "$pr" $'    runs-on:\n      - xcode-27'"$steps";             refused "a Mac runner, as a list over several lines"
workflow "$pr" $'    runs-on:\n      group: macs\n      labels: xcode-27'"$steps"; refused "a runner group"
workflow "$pr" '    runs-on: ${{ inputs.runner }}'"$steps";           refused "a runner that comes from an input"
workflow "$pr" '    runs-on: ${{ vars.RUNNER }}'"$steps";             refused "a runner that comes from a variable"
workflow "$pr" "    runs-on: \${{ github.event_name == 'push' && 'xcode-27' || 'ubuntu-latest' }}$steps"
refused "a runner chosen by an expression"
workflow "$pr" "$(matrix os $'        os: [windows-latest, xcode-27]')";               refused "a Mac runner in a matrix"
workflow "$pr" "$(matrix runner $'        runner: [ubuntu-latest, xcode-27]')";        refused "a Mac runner in a matrix under another name"
workflow "$pr" "$(matrix os $'        include:\n          - os: xcode-27')";           refused "a Mac runner in a matrix include"
workflow "$pr" "$(matrix os $'        os: [ubuntu-latest]\n        include:\n          - os: xcode-27\n            name: mac')"
refused "a Mac runner added to a free matrix by an include"
workflow "$pr" "$(matrix os $'        name: [a, b]')";                                 refused "a matrix that never says what the runner is"
# One list under two names. Read carelessly this does not end: each row of the
# include adds a value to the list the include is.
workflow "$pr" "$(matrix os $'        os: &same [ubuntu-latest, xcode-27]\n        include: *same')"
refused "a matrix whose include is its own list of runners"
workflow "$pr" $'    runs-on: ${{ matrix.os }}\n    strategy:\n      matrix: ${{ fromJSON(needs.plan.outputs.matrix) }}'"$steps"
refused "a matrix that is worked out when the workflow runs"
workflow "$pr" $'    uses: ./.github/workflows/other.yml';             refused "a job that runs another workflow"
workflow "$pr" $'    steps:\n      - run: "true"';                     refused "a job with no runs-on"

workflow "$pr" "    runs-on: ubuntu-99$steps";                         refused "a label that only looks like a standard Linux one"
workflow "$pr" "    runs-on: windows-11$steps";                        refused "a label that only looks like a standard Windows one"
workflow "$pr" "$(matrix os $'        os: ubuntu-latest')";            refused "a matrix value that is not a list"

# A push is a release only when it names tags, and names some.
workflow $'on:\n  push:\n    tags:' "$mac";                            refused "a Mac runner on a push whose tags are left empty"
workflow $'on:\n  push:\n    tags: []' "$mac";                         refused "a Mac runner on a push with an empty list of tags"
workflow $'on:\n  push:\n    tags: ["v*"]\n    branches-ignore: [x]' "$mac"; refused "a Mac runner on tags and on branches but one"

# What a parser that builds values would hide. A key written twice keeps its
# second value, so the first could say anything; and `on` read as a boolean is
# the same key as `true`.
workflow $'on:\n  pull_request:\non: workflow_dispatch' "$mac";          refused "two on: keys, the second one harmless"
workflow $'on:\n  pull_request:\ntrue: workflow_dispatch' "$mac";        refused "a true: key beside on:"
workflow "$pr" $'    runs-on: xcode-27\n    runs-on: ubuntu-latest'"$steps"; refused "two runs-on: keys, the second one free"
workflow "$pr" "$mac"$'\n  one:\n'"$free";                               refused "two jobs of one name, the second one free"
workflow "$pr" "$mac"$'\njobs:\n  two:\n'"$free";                        refused "two jobs: keys, the second one free"
workflow "$pr" "$(matrix os $'        os: [xcode-27]\n        os: [ubuntu-latest]')"; refused "a matrix key written twice"
workflow $'on:\n  pull_request:\nshared: &mac\n  runs-on: xcode-27' $'    <<: *mac'"$steps"; refused "a runner that arrives by a merge key"
workflow 'on: {}' "$mac";                                              refused "a workflow with no triggers at all"

# Letter case, which Actions does not go by. Each of these has a free runner
# written the usual way and a Mac in a second line that differs only in case.
workflow "$pr" "$(matrix os $'        os: [ubuntu-latest]\n        include:\n          - OS: xcode-27')"
refused "an include row that sets OS for a job that runs on matrix.os"
workflow "$pr" "$(matrix os $'        os: [ubuntu-latest]\n        OS: [xcode-27]')";      refused "a matrix with os and OS"
workflow "$pr" $'    runs-on: ${{ MATRIX.OS }}\n    strategy:\n      matrix:\n        os: [xcode-27]'"$steps"
refused "a Mac runner reached through MATRIX.OS"
workflow "$pr" $'    runs-on: ubuntu-latest\n    Runs-On: xcode-27'"$steps";             refused "runs-on and Runs-On"
workflow "$pr" $'    Runs-On: xcode-27'"$steps";                                         refused "a Mac runner under Runs-On alone"
workflow "$pr" "    runs-on: XCODE-27$steps";                                            refused "a Mac runner in capitals"
workflow $'On: pull_request\non: workflow_dispatch' "$mac";                              refused "On and on"
workflow $'On:\n  Pull_Request:' "$mac";                                                 refused "a pull request trigger in capitals"
workflow $'on:\n  workflow_dispatch:\n  Pull_Request:' "$mac";                           refused "a second trigger in capitals"
workflow 'on: [workflow_dispatch, Pull_Request]' "$mac";                                 refused "a trigger in capitals in a list"
workflow $'on:\n  push:\n    tags: ["v*"]\n    Branches: [main]' "$mac";                 refused "tags, and Branches in capitals"
workflow "$pr" "$free"$'\nJobs:\n  two:\n'"$mac";                                        refused "jobs and Jobs"
workflow "$pr" $'    runs-on: ${{ matrix.os }}\n    strategy:\n      matrix:\n        os: [ubuntu-latest]\n    Strategy:\n      matrix:\n        os: [xcode-27]'"$steps"
refused "strategy and Strategy"
workflow "$pr" $'    runs-on: ubuntu-latest\n    Uses: ./.github/workflows/other.yml';    refused "a job that runs another workflow under Uses"

# A second job is read as well as the first.
workflow "$pr" "$free"$'\n  two:\n'"$mac";                             refused "a Mac runner in a second job"

# What the rule is there to leave alone.
workflow $'on:\n  workflow_dispatch:' "$mac";                          allowed "a Mac runner started by hand"
workflow 'on: workflow_dispatch' "$mac";                               allowed "a Mac runner started by hand, written on one line"
workflow $'on:\n  push:\n    tags: ["v*"]' "$mac";                     allowed "a Mac runner for a release tag"
workflow $'on:\n  push:\n    tags: ["v*"]\n  workflow_dispatch:' "$mac"; allowed "a Mac runner for a tag or by hand"
workflow "$pr" "$free";                                                allowed "a free runner on every pull request"
workflow "$pr" "    runs-on: [ubuntu-24.04]$steps";                    allowed "a free runner as a list of one"
workflow $'on:\n  pull_request:\nshared: &free ubuntu-latest' "    runs-on: *free$steps"; allowed "a free runner named through an alias"
workflow $'on:\n  push:\n    tags-ignore: ["preview-*"]' "$mac";       allowed "a Mac runner for every tag but some"
workflow "$pr" "    runs-on: Ubuntu-Latest$steps";                     allowed "a free runner in another case, which is the same runner"
workflow $'On:\n  Workflow_Dispatch:' $'    Runs-On: xcode-27'"$steps"; allowed "a Mac runner started by hand, all of it in capitals"
workflow "$pr" "$(matrix os $'        os: [windows-latest, ubuntu-latest, ubuntu-24.04]')"; allowed "free runners in a matrix"
workflow "$pr" "$(matrix os $'        os: [ubuntu-latest]\n        include:\n          - os: windows-2025\n          - name: extra')"
allowed "free runners in a matrix and its include"
workflow "$pr" $'    # runs-on: xcode-27 is what this used to say\n'"$free"; allowed "a Mac runner named only in a comment"
workflow "$pr" "    runs-on: ubuntu-latest"$'\n    env:\n      OS: xcode-27\n    steps:\n      - run: "true"'
allowed "a Mac label that is only a value somewhere else"

# A file that cannot be read is a failure, not a workflow with nothing wrong.
printf 'on: [pull_request\njobs:\n' > "$scratch/example.yml"
if said=$(lint "$scratch/example.yml"); then
    echo "FAIL: a workflow that is not YAML was let through." >&2
    exit 1
fi
printf 'on: pull_request\n' > "$scratch/example.yml"
if said=$(lint "$scratch/example.yml"); then
    echo "FAIL: a workflow with no jobs was let through." >&2
    exit 1
fi

echo "No workflow that starts by itself asks for a runner that is not shown to be free."
