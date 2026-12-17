#!/usr/bin/env bash
# Claim-submit loop and failure exit codes through the real `aw` tool verbs, from bash.
# AW: the aw command, e.g. "dotnet src/AgentWorkflow.Cli/bin/Release/net10.0/AgentWorkflow.Cli.dll" (split on spaces; no spaces in paths).
# Needs bash, jq, flock (util-linux). Everything lives in a temp dir that is removed at the end. The credential goes to a file in
# that dir and is never printed.
set -euo pipefail

: "${AW:?set AW to the aw command, e.g. AW='dotnet path/to/AgentWorkflow.Cli.dll'}"
repo=$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)
workflow=${WORKFLOW:-$repo/samples/getting-started.workflow.yaml}

tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
proj=$tmp/proj keys=$tmp/keys work=$tmp/work shim=$tmp/shim
mkdir -p "$proj" "$keys" "$work" "$shim"

passphrase=$(head -c 24 /dev/urandom | base64 | tr -d '/+=')
export AW_SIGNING_PASSPHRASE=$passphrase Session__Passphrase__From=env

fail() { echo "FAIL: $*" >&2; exit 1; }

# run <name> <args...>: sets rc; stdout in $work/<name>.out, stderr in $work/<name>.err.
run() {
  local name=$1; shift
  rc=0
  # shellcheck disable=SC2086
  $AW "$@" >"$work/$name.out" 2>"$work/$name.err" || rc=$?
}
assert_success() {
  local name=$1
  [ "$rc" -eq 0 ] || { cat "$work/$name.err" >&2; fail "$name: exit $rc, want 0"; }
  jq -es 'length == 1' "$work/$name.out" >/dev/null || fail "$name: stdout is not one JSON document"
}
expect_ok() {
  local name=$1; shift
  run "$name" "$@"
  assert_success "$name"
}
expect_code() {
  local want=$1 name=$2; shift 2
  run "$name" "$@"
  [ "$rc" -eq "$want" ] || { cat "$work/$name.err" >&2; fail "$name: exit $rc, want $want"; }
  [ ! -s "$work/$name.out" ] || fail "$name: stdout not empty on exit $rc"
  [ -s "$work/$name.err" ] || fail "$name: stderr empty on exit $rc"
}

# setup refuses unless an `aw` command is on PATH (it wires hooks by name); the shim only has to exist.
printf '#!/bin/sh\nexec %s "$@"\n' "$AW" >"$shim/aw"
chmod +x "$shim/aw"
PATH="$shim:$PATH" $AW setup --dir "$proj" --client generic --store file --workflow "$workflow" --keys-dir "$keys" >"$work/setup.out" 2>&1 \
  || { cat "$work/setup.out" >&2; fail "setup failed"; }

base=$proj/.agentworkflow/local.env
cred=$work/dev.env
# shellcheck disable=SC2086
$AW mint dev --actor dev-1 --format env --env-file "$base" >"$cred" 2>"$work/mint.err" || { cat "$work/mint.err" >&2; fail "mint failed"; }
grep -q '^Identity__Credential=' "$cred" || fail "mint wrote no Identity__Credential line"
envs=(--env-file "$base" --env-file "$cred")

# AC6: list, get, claim, submit via @out.json.
text=$'He said "héllo wörld" — ✓\nline two'
inline='{"title":"inline","description":"He said \"héllo wörld\" — ✓\nline two"}'
expect_ok create-a create task --output "$inline" "${envs[@]}"
a=$(jq -r .id "$work/create-a.out")
expect_ok list list "${envs[@]}"
expect_ok get-a get "$a" "${envs[@]}"
expect_ok claim-a claim "$a" "${envs[@]}"
[ "$(jq -r .state "$work/claim-a.out")" = in-progress ] || fail "claim: item not in-progress"
# AC9: inline JSON with quotes, spaces, non-ASCII and \n reads back byte-equal.
[ "$(jq -r .context.parts.description "$work/claim-a.out")" = "$text" ] || fail "inline JSON did not read back byte-equal"
echo '{}' >"$work/out.json"
expect_ok submit-a submit "$a" --output @"$work/out.json" --trigger ready-for-review "${envs[@]}"
expect_ok get-a2 get "$a" "${envs[@]}"
[ "$(jq -r .state "$work/get-a2.out")" = in-review ] || fail "submit @out.json: item not in-review"

# AC8: JSON on stdin through @-, for create and submit.
run create-b create task --output @- "${envs[@]}" < <(printf '%s' "$inline")
assert_success create-b
b=$(jq -r .id "$work/create-b.out")
expect_ok claim-b claim "$b" "${envs[@]}"
[ "$(jq -r .context.parts.description "$work/claim-b.out")" = "$text" ] || fail "stdin JSON did not read back byte-equal"
run submit-b submit "$b" --output @- --trigger ready-for-review "${envs[@]}" < <(echo '{}')
assert_success submit-b
[ "$(jq -r .state "$work/submit-b.out")" = in-review ] || fail "submit via @-: item not in-review"

# AC10: failure codes, empty stdout, a message on stderr.
expect_code 1 refusal submit "$a" --output '{}' --trigger approve "${envs[@]}"
expect_code 2 unknown-verb nosuchverb
expect_code 2 no-credential list --env-file "$base"

expect_ok create-c create task --output '{"title":"busy"}' "${envs[@]}"
c=$(jq -r .id "$work/create-c.out")
mkdir -p "$proj/.agentworkflow/items/.leases"
# Holding the item's lease lock makes claim wait out the store's 30 s lock timeout, then fail store-busy.
flock -x "$proj/.agentworkflow/items/.leases/$c.lock" sleep 45 &
holder=$!
sleep 2
expect_code 3 store-busy claim "$c" "${envs[@]}"
wait "$holder" || true

# Credential never reaches captured output.
token=$(sed 's/^Identity__Credential=//' "$cred")
if grep -rqF --exclude=dev.env -- "$token" "$work"; then fail "credential leaked into output"; fi

echo "loop.sh ok"
