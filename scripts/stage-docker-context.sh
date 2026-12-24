#!/usr/bin/env bash
# Stages a read-only copy of the unpacked Linux Clubdeck 2.6.5 runtime into ./vendor/clubdeck
# for `docker build` without modifying /opt/clubdeck-build or copying any user profile/session data.
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
SRC="${CLUBDECK_UNPACKED_SRC:-/opt/clubdeck-build/release/linux-unpacked}"
DST="$REPO_ROOT/vendor/clubdeck"

if [ ! -x "$SRC/clubdeck" ]; then
  echo "ERROR: Unpacked Clubdeck runtime not found at $SRC/clubdeck" >&2
  exit 1
fi

rm -rf "$DST"
mkdir -p "$DST"
cp -a "$SRC"/. "$DST"/

# Safety guard: ensure no session/credential files exist in staged runtime
if find "$DST" -iname 'profile.json' -o -iname '*.enc' | grep -q .; then
  echo "ERROR: Refusing to stage credential files into Docker context!" >&2
  rm -rf "$DST"
  exit 1
fi

echo "Staged read-only Clubdeck runtime into $DST ($(du -sh "$DST" | cut -f1))."
