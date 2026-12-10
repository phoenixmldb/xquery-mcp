#!/usr/bin/env bash
# Prints the version to release this server as, for an engine train X.Y.Z.
#
# Normally that is the train's own version. This server can also ship MCP-only patches on the
# engine it embeds (check-release-train.sh accepts tag X.Y.Z on engine X.Y.W, W <= Z), so a tag
# in the train's minor can already be at or above the train: MCP 3.3.1 and 3.3.2 on engine
# 3.3.0, then engine 3.3.1 arrives. A tag is never reused or moved, and a release never goes
# below a tag that exists: the release is then the next patch above the HIGHEST tag in that
# minor (3.3.3), not the first free one (which could be below a released version).
#
# Reads the local tags and, when there is an "origin" remote, its tags too.
set -euo pipefail

train="${1:?usage: next-release-version.sh <train X.Y.Z>}"
[[ "$train" =~ ^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$ ]] \
  || { echo "next-release-version: train '$train' is not X.Y.Z" >&2; exit 2; }
major="${BASH_REMATCH[1]}" minor="${BASH_REMATCH[2]}" patch="${BASH_REMATCH[3]}"

tags() {
  git tag -l "v$major.$minor.*"
  if git remote get-url origin >/dev/null 2>&1; then
    git ls-remote --tags origin "refs/tags/v$major.$minor.*" 2>/dev/null | sed -E 's#.*refs/tags/##; s#\^\{\}$##'
  fi
}

highest=-1
while read -r tag; do
  [[ "$tag" =~ ^v$major\.$minor\.(0|[1-9][0-9]*)$ ]] || continue
  p="${BASH_REMATCH[1]}"
  [ "$p" -gt "$highest" ] && highest="$p"
done < <(tags | sort -u)

if [ "$highest" -ge "$patch" ]; then
  echo "$major.$minor.$((highest + 1))"
else
  echo "$train"
fi
