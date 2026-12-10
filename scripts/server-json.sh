#!/usr/bin/env bash
# The MCP Registry entry (server.json) and its copy in the NuGet package (.mcp/server.json).
#
#   server-json.sh set   <version>              write <version> into server.json (top level and
#                                               every package entry)
#   server-json.sh check <version> [nupkg dir]  fail unless server.json says <version> and names
#                                               this repo's NuGet package; with a directory, also
#                                               fail unless the .nupkg in it carries the same
#                                               server.json at .mcp/server.json and a README with
#                                               the registry's ownership line
#   server-json.sh readme-has-name <README>     fail unless that README has the ownership line
#
# One source. server.json at the repository root is the file `mcp-publisher publish` reads, and
# the csproj packs that same file as .mcp/server.json, so the two cannot hold different text.
# The version is the part that can drift: a release tag sets the package version (ci.yml passes
# -p:PackageVersion), and follow-engine-train.yml tags releases without editing any file. So CI
# runs `set` with the tag's version before it packs, and `check` refuses a mismatch.
#
# Ownership. The registry accepts a NuGet package only when the README embedded in that exact
# package version contains "mcp-name: <server name>" followed by a boundary: the end of a line, a
# character that cannot be part of a name (a space, "<"), or "-->". A period directly after the
# name fails, because "." can be part of a name.
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
json="$root/server.json"
cmd="${1:-}"
version="${2:-}"
[ -n "$cmd" ] && [ -n "$version" ] || { echo "usage: server-json.sh set|check <version> [nupkg dir] | readme-has-name <README>" >&2; exit 2; }
[ -f "$json" ] || { echo "server-json: no $json" >&2; exit 2; }

package_id="$(grep -oP '(?<=<PackageId>)[^<]+' "$root"/src/*.csproj | head -n 1)"
[ -n "$package_id" ] || { echo "server-json: no <PackageId> in src/*.csproj" >&2; exit 2; }

case "$cmd" in
  set)
    tmp="$(mktemp)"
    jq --arg v "$version" '.version = $v | .packages |= map(.version = $v)' "$json" > "$tmp"
    mv "$tmp" "$json"
    echo "server.json version -> $version"
    ;;
  check)
    fail=0
    top="$(jq -r '.version' "$json")"
    [ "$top" = "$version" ] || { echo "FAIL  server.json version is '$top', the release is '$version'"; fail=1; }
    n="$(jq '[.packages[] | select(.registryType == "nuget")] | length' "$json")"
    [ "$n" -ge 1 ] || { echo "FAIL  server.json has no nuget package entry"; fail=1; }
    while IFS=$'\t' read -r id ver; do
      [ "$id" = "$package_id" ] || { echo "FAIL  server.json package '$id' is not this repo's package '$package_id'"; fail=1; }
      [ "$ver" = "$version" ] || { echo "FAIL  server.json package $id is version '$ver', the release is '$version'"; fail=1; }
    done < <(jq -r '.packages[] | select(.registryType == "nuget") | [.identifier, .version] | @tsv' "$json")
    [ "$fail" -eq 0 ] && echo "ok    server.json: $(jq -r '.name' "$json") $version, package $package_id $version"

    if [ -n "${3:-}" ]; then
      pkg="$(find "$3" -maxdepth 1 -name '*.nupkg' ! -name '*.symbols.nupkg' | head -n 1)"
      [ -n "$pkg" ] || { echo "server-json: no .nupkg in $3" >&2; exit 2; }
      work="$(mktemp -d)"
      trap 'rm -rf "$work"' EXIT
      unzip -q "$pkg" -d "$work"
      if [ ! -f "$work/.mcp/server.json" ]; then
        echo "FAIL  $(basename "$pkg") has no .mcp/server.json"; fail=1
      elif ! cmp -s "$work/.mcp/server.json" "$json"; then
        echo "FAIL  .mcp/server.json in $(basename "$pkg") is not the server.json at the repository root"; fail=1
      else
        echo "ok    $(basename "$pkg") carries server.json at .mcp/server.json"
      fi
      readme="$work/$(grep -oP '(?<=<readme>)[^<]+' "$work"/*.nuspec | head -n 1)"
      if ! "$0" readme-has-name "$readme" >/dev/null; then
        echo "FAIL  the packed README has no 'mcp-name: $(jq -r '.name' "$json")' line; the registry will refuse the package"; fail=1
      else
        echo "ok    packed README carries mcp-name: $(jq -r '.name' "$json")"
      fi
    fi
    exit "$fail"
    ;;
  readme-has-name)
    # server-json.sh readme-has-name <README file>: the registry's ownership test, on one file.
    name="$(jq -r '.name' "$json")"
    re="mcp-name: ${name//./\\.}([^A-Za-z0-9._/-]|-->|$)"
    grep -E -- "$re" "$version" || { echo "no 'mcp-name: $name' followed by a boundary in $version" >&2; exit 1; }
    ;;
  *)
    echo "usage: server-json.sh set|check <version> [nupkg dir] | readme-has-name <README>" >&2; exit 2 ;;
esac
