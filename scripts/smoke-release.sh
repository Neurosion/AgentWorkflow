#!/usr/bin/env bash
# Proves one downloaded release asset runs: unpacks it, then
#   aw asset (agentworkflow-cli-*)     `aw --version` prints exactly the expected version, exit 0
#   server asset (agentworkflow-mcp-*) the server starts over stdio and answers tools/list with a non-empty list
# Run once per asset (e.g. win-x64 and linux-x64, aw and server) by hand; recorded in AGENTWF-US-051.evidence.
#
# Usage: scripts/smoke-release.sh <asset.zip|asset.tar.gz> [expected-version] [workflow.yaml]
#   expected-version  e.g. v1.2.3 (leading v optional); default: the version in the asset file name
#   workflow.yaml     definition the server serves; default samples/default.workflow.yaml beside this script
# Needs: unzip (zip assets), openssl (server asset, for a throwaway public key). Exit 0 = pass.

set -euo pipefail

fail() { echo "smoke: FAIL: $*" >&2; exit 1; }

asset=${1:-}
[ -n "$asset" ] || fail "usage: smoke-release.sh <asset.zip|asset.tar.gz> [expected-version] [workflow.yaml]"
[ -f "$asset" ] || fail "asset not found: $asset"
file=$(basename "$asset")

case "$file" in
  agentworkflow-cli-*) kind=aw; exe=AgentWorkflow.Cli ;;
  agentworkflow-mcp-*) kind=server; exe=AgentWorkflow.Mcp ;;
  *) fail "not an aw or server asset name: $file" ;;
esac

version=${2:-}
if [ -z "$version" ]; then
  version=$(echo "$file" | sed -n 's/^agentworkflow-[a-z]*-\(v[0-9][^-]*\)-.*/\1/p')
fi
version=${version#v}
[ -n "$version" ] || fail "no version given and none in the asset name: $file"

work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
case "$file" in
  *.zip) command -v unzip >/dev/null || fail "unzip is required for $file"; unzip -q "$asset" -d "$work" || fail "cannot unpack $file" ;;
  *.tar.gz) tar -xzf "$asset" -C "$work" || fail "cannot unpack $file" ;;
  *) fail "unknown archive kind: $file" ;;
esac

path="$work/$exe"
[ -f "$path" ] || path="$work/$exe.exe"
[ -f "$path" ] || fail "$exe not found in $file"
chmod +x "$path" 2>/dev/null || true

if [ "$kind" = aw ]; then
  out=$("$path" --version 2>&1) || fail "$exe --version exited non-zero: $out"
  out=${out%$'\r'}
  [ "$out" = "$version" ] || fail "aw --version printed '$out', expected $version"
  echo "smoke: ok: aw $out"
  exit 0
fi

here=$(cd "$(dirname "$0")" && pwd)
workflow=${3:-$here/../samples/default.workflow.yaml}
[ -f "$workflow" ] || fail "workflow not found: $workflow"
command -v openssl >/dev/null || fail "openssl is required to make a throwaway public key"
mkdir -p "$work/store"
openssl ecparam -name prime256v1 -genkey -noout -out "$work/key.pem" 2>/dev/null
openssl ec -in "$work/key.pem" -pubout -out "$work/public.pem" 2>/dev/null

requests='{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"smoke","version":"0"}}}
{"jsonrpc":"2.0","method":"notifications/initialized"}
{"jsonrpc":"2.0","id":2,"method":"tools/list"}'

# stdin stays open until the answer is in (30 s at most) or the server exits; the server ends when it closes.
: >"$work/server.out"
{
  echo "$requests"
  for _ in $(seq 300); do
    if grep -q '"id":2' "$work/server.out" || [ -e "$work/exited" ]; then break; fi
    sleep 0.1
  done
} | {
  Store__Kind=file Store__File__Root="$work/store" Workflows__default__Path="$workflow" Session__PublicKeyPath="$work/public.pem" timeout 60 "$path" >"$work/server.out" 2>"$work/server.err" || true
  : >"$work/exited"
}
responses=$(cat "$work/server.out")

echo "$responses" | grep -q '"id":2' || fail "no tools/list answer. Server said: $(grep -v "^info:\|^      " "$work/server.err" | head -c 400)"
echo "$responses" | grep -q '"tools":\[{' || fail "tools/list answered with an empty tool list"
# The server reports its assembly version: the release version plus ".0".
literal=$(printf '%s' "$version" | sed 's/[][\.*^$+?(){}|]/\\&/g')
echo "$responses" | grep -Eq "\"serverInfo\":\{[^}]*\"version\":\"$literal(\.0)?\"" || fail "server did not report version $version in initialize"
echo "smoke: ok: server $version answered tools/list"
