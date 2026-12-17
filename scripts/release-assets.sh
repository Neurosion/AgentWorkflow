#!/usr/bin/env bash
# Names of the release assets, one per executable and RID. The release job sources this file for the names it
# publishes; run directly, it prints them with no publishing (a dry run). Both read each project's own
# <RuntimeIdentifiers>, so adding a RID to a csproj adds its assets with no workflow edit.
#
# Run:    [VERSION=v1.2.3] [PROJECTS="a.csproj b.csproj"] scripts/release-assets.sh
# Source: . scripts/release-assets.sh   (defines the functions only)

RELEASE_PROJECTS_DEFAULT="src/AgentWorkflow.Cli/AgentWorkflow.Cli.csproj src/AgentWorkflow.Mcp/AgentWorkflow.Mcp.csproj"

# RIDs a csproj declares, space separated.
rids_of() {
  sed -n 's:.*<RuntimeIdentifiers>\(.*\)</RuntimeIdentifiers>.*:\1:p' "$1" | head -n 1 | tr ';' ' '
}

# agentworkflow.cli.csproj style name -> agentworkflow-cli
asset_slug() {
  basename "$1" .csproj | tr 'A-Z' 'a-z' | sed 's/^agentworkflow\./agentworkflow-/'
}

asset_ext() {
  case "$1" in
    win-*) echo zip ;;
    *) echo tar.gz ;;
  esac
}

# asset_name <project> <version> <rid>
asset_name() {
  echo "$(asset_slug "$1")-$2-$3.$(asset_ext "$3")"
}

# list_assets <version> <project>...
list_assets() {
  local version=$1 project rid
  shift
  for project in "$@"; do
    for rid in $(rids_of "$project"); do
      asset_name "$project" "$version" "$rid"
    done
  done
}

if [ "${BASH_SOURCE[0]}" = "$0" ]; then
  set -euo pipefail
  # shellcheck disable=SC2086
  list_assets "${VERSION:-vX.Y.Z}" ${PROJECTS:-$RELEASE_PROJECTS_DEFAULT}
fi
