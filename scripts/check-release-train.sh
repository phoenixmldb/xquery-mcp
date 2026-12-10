#!/usr/bin/env bash
# Refuses to pack a release whose engine pin is not the release version.
#
# Ported from phoenixmldb-xslt, where it exists because published PhoenixmlDb.Xslt 1.6.13
# depends on PhoenixmlDb.XQuery 1.6.12 — the XSLT tag was cut before the XQuery push. Nothing
# was "wrong" at pack time, since the pin was the latest published version, so a staleness
# check cannot catch it. Only an equality check can:
#
#   if this train is 1.8.0, every train-locked pin must read 1.8.0.
#
# Why this repo needs it. `xquery-mcp` ships an MCP server that EMBEDS the engine: a user who
# installs xquery-mcp 1.8.0 is running whatever PhoenixmlDb.XQuery this pin names. Without an
# equality check the tool and the engine drift silently, which is exactly what happened — this
# repo sat pinned at 1.6.14 through the entire 1.7.0 train and nothing said so. check-pins.sh
# catches a pin that has fallen behind what is PUBLISHED; only this catches a pin that has
# fallen behind the train being released.
#
# Mark a pin with "check-pins: train-locked" in the comment above it to opt in. Packages on
# their own cadence are deliberately not locked.
#
# MCP-only patch releases. A tag vX.Y.Z is also valid when a locked pin is X.Y.W with W <= Z:
# the server can ship a fix of its own (X.Y.Z) on the engine it already embeds (X.Y.W), on the
# same engine minor. The pin may never be newer than the tag, and never on another minor.
set -uo pipefail

version="${1:-}"
props="${2:-Directory.Packages.props}"
[ -n "$version" ] || { echo "usage: check-release-train.sh <release-version> [props]"; exit 2; }
version="${version#v}"
# Only a plain X.Y.Z is a release of this train: no prerelease or build suffix (3.3.1-rc.1,
# 3.3.1+b), and no part with a leading zero (3.3.01, which NuGet would normalise to 3.3.1, so the
# tag and the package would disagree). The same rule applies to the train-locked pins below.
plain() { [[ "$1" =~ ^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$ ]]; }
if ! plain "$version"; then
  echo "check-release-train: release '$version' is not a plain X.Y.Z (no prerelease, no leading zero)"; exit 2
fi
[ -f "$props" ] || { echo "check-release-train: no $props here"; exit 2; }

# Which pins are train-locked. A marker locks the NEXT PhoenixmlDb PackageVersion line and
# nothing else. This used to be `grep -B8` above each pin, which also locked any pin landing
# within eight lines AFTER a marker — so adding a pin below a locked one would silently lock it
# too, and the release would then fail on a package that runs its own cadence. Anchoring to the
# following line removes a trap that only fires when someone edits this file months from now.
locked_ids=$(awk '
  /check-pins: train-locked/ { pending = 1 }
  /<PackageVersion Include="PhoenixmlDb[^"]*"/ {
    if (pending) { match($0, /Include="[^"]+"/); print substr($0, RSTART + 9, RLENGTH - 10); pending = 0 }
  }
' "$props")

# pin X.Y.W and release X.Y.Z (plain numbers) with W <= Z
same_minor_not_newer() {
  local pin="$1" rel="$2"
  [[ "$pin" =~ ^([0-9]+)\.([0-9]+)\.([0-9]+)$ ]] || return 1
  local px="${BASH_REMATCH[1]}" py="${BASH_REMATCH[2]}" pz="${BASH_REMATCH[3]}"
  [[ "$rel" =~ ^([0-9]+)\.([0-9]+)\.([0-9]+)$ ]] || return 1
  local rx="${BASH_REMATCH[1]}" ry="${BASH_REMATCH[2]}" rz="${BASH_REMATCH[3]}"
  [ "$px" -eq "$rx" ] && [ "$py" -eq "$ry" ] && [ "$pz" -le "$rz" ]
}

fail=0 locked=0
while read -r id ver; do
  if ! printf '%s\n' "$locked_ids" | grep -qx -- "$id"; then
    echo "free  $id $ver (not train-locked)"
    continue
  fi
  locked=$((locked+1))
  if ! plain "$ver"; then
    echo "check-release-train: $id is pinned '$ver', which is not a plain X.Y.Z (no prerelease, no leading zero)"
    exit 2
  fi
  if [ "$ver" = "$version" ]; then
    echo "ok    $id $ver == train $version"
  elif same_minor_not_newer "$ver" "$version"; then
    echo "ok    $id $ver: MCP-only patch $version on engine $ver (same minor, engine patch not newer)"
  else
    echo "FAIL  $id is pinned $ver but this train is $version"
    echo "      Packing now ships a server whose engine is not the one this release tested."
    fail=1
  fi
done < <(grep -oE '<PackageVersion Include="(PhoenixmlDb[^"]*)" Version="([^"]+)"' "$props" \
         | sed -E 's/.*Include="([^"]+)" Version="([^"]+)".*/\1 \2/')

# Fails CLOSED: finding no train-locked pins is an error, not a pass. A check that silently
# verifies nothing is worse than no check, because it occupies the place where one would go.
if [ "$locked" -eq 0 ]; then
  echo "check-release-train: no train-locked pins found — mark them with 'check-pins: train-locked'"
  exit 2
fi
exit $fail
