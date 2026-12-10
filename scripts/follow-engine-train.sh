#!/usr/bin/env bash
# Moves this repo's engine pin to the latest COMPLETED engine train, for follow-engine-train.yml.
#
# Why. This MCP server embeds the engine, and its version IS the engine train's version
# (check-release-train.sh refuses a tag that differs from the pin). It sat on the 1.7.0 engine
# from 2026-09-11 until 2026-10-01 because releasing it was a step nobody's checklist had, so
# users of the MCP server ran an engine five releases old, missing the 2.5 security fixes.
#
# "Completed" means the train's last step has published: the xquery4 CLI (cli-v<version>) goes
# out after both libraries. Following the library alone would release mid-train: XQuery 2.5.0
# was on nuget.org for hours before Xslt 2.5.1 existed.
#
# Reads nuget.org, not git tags, so it follows what a consumer can actually install.
#
# The release version. Normally it is the train's version. This server can also ship MCP-only
# patches on the engine it embeds (check-release-train.sh accepts tag X.Y.Z on engine X.Y.W,
# W <= Z), so the train's tag can already exist here: MCP 3.3.1 on engine 3.3.0, then engine
# 3.3.1 arrives. A tag is never reused or moved; next-release-version.sh then takes the next
# patch above the highest tag in that minor (3.3.2). Stopping instead would leave the new engine
# unreleased in this server until someone acts, which is the drift this workflow exists to prevent.
#
# Prints "version=<release>", "engine=<train>" and "changed=true|false" for $GITHUB_OUTPUT;
# exits non-zero only on error.
set -euo pipefail

engine="${1:?usage: follow-engine-train.sh <engine package id> [props]}"
props="${2:-Directory.Packages.props}"

stable_versions() { # package id -> its stable versions, ascending
  curl -fsS "https://api.nuget.org/v3-flatcontainer/$(printf '%s' "$1" | tr '[:upper:]' '[:lower:]')/index.json" \
    | python3 -c 'import sys,json; print("\n".join(v for v in json.load(sys.stdin)["versions"] if v.replace(".","").isdigit()))' \
    | sort -V
}

train="$(stable_versions xquery4 | tail -1)"
[ -n "$train" ] || { echo "follow-engine-train: could not read the xquery4 versions from nuget.org" >&2; exit 2; }
pin="$(grep -oP "(?<=Include=\"$engine\" Version=\")[^\"]+" "$props" || true)"
[ -n "$pin" ] || { echo "follow-engine-train: no $engine pin in $props" >&2; exit 2; }
echo "train $train (xquery4 on nuget.org), $engine pinned $pin"

release="$train"
out() { echo "version=$release"; echo "engine=$train"; echo "changed=$1"; }
if [ "$pin" = "$train" ]; then echo "up to date"; out false; exit 0; fi
if ! stable_versions "$engine" | grep -qx "$train"; then
  echo "$engine $train is not on nuget.org; train $train does not include it"; out false; exit 0
fi
if [ "$(printf '%s\n%s\n' "$pin" "$train" | sort -V | tail -1)" != "$train" ]; then
  echo "pin $pin is AHEAD of train $train; leaving it alone"; out false; exit 0
fi

release="$("$(dirname "$0")/next-release-version.sh" "$train")"
[ "$release" = "$train" ] || echo "a tag at or above v$train exists in this minor (an MCP-only patch); releasing engine $train as v$release"

sed -i "s#Include=\"$engine\" Version=\"$pin\"#Include=\"$engine\" Version=\"$train\"#" "$props"
grep -q "Include=\"$engine\" Version=\"$train\"" "$props" || { echo "follow-engine-train: pin edit failed" >&2; exit 2; }
echo "bumped $engine $pin -> $train; release v$release"
out true
