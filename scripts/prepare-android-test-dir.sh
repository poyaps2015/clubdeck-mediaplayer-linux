#!/usr/bin/env bash
# Prepare a private, isolated Clubdeck test root for a real-account Android login test.
# It NEVER touches the production Clubdeck profile, /data, the default cloud-host data dir,
# or any Docker persistent volume. Nothing is downloaded and no network call is made.
set -euo pipefail

ROOT="${1:-$HOME/clubdeck-android-test}"
if [ -z "$ROOT" ]; then
  echo "usage: $0 [test-root-directory]" >&2
  exit 2
fi

# Expand ~ and normalise.
case "$ROOT" in
  "~") ROOT="$HOME" ;;
  "~/"*) ROOT="$HOME/${ROOT#~/}" ;;
esac
ROOT="$(realpath -m -- "$ROOT")"
HOME_REAL="$(realpath -m -- "$HOME")"

refuse() { echo "REFUSED: $1" >&2; exit 2; }

case "$ROOT" in
  /|/data|/data/*|"$HOME_REAL/.config/Clubdeck"|"$HOME_REAL/.config/Clubdeck/"*)
    refuse "use a dedicated test directory, not '$ROOT' (production/config location)" ;;
esac
if [ "$ROOT" = "$HOME_REAL/.local/share/clubdeck-cloud" ] || [ "$ROOT" = "$HOME_REAL/.local/share/ClubdeckMediaPlayer" ]; then
  refuse "use a dedicated test directory, not the default player/cloud data location '$ROOT'"
fi
if [ -e "$ROOT/config/Clubdeck/profile.json" ]; then
  echo "NOTE: an existing test profile is already present at:"
  echo "  $ROOT/config/Clubdeck/profile.json"
  echo "It will NOT be deleted or modified by this script."
  echo "A login command will refuse to overwrite it unless --replace-profile is passed."
fi

umask 077
mkdir -p -- "$ROOT/config/Clubdeck" "$ROOT/share/ClubdeckMediaPlayer"
chmod 700 -- "$ROOT" "$ROOT/config" "$ROOT/config/Clubdeck" "$ROOT/share" "$ROOT/share/ClubdeckMediaPlayer"

cat <<EOF
Isolated test root prepared (mode 700):
  $ROOT
  $ROOT/config/Clubdeck/profile.json                          (target; not yet created)
  $ROOT/share/ClubdeckMediaPlayer/android-auth-state.json     (device/pending state)

No credentials were created or read. The production profile was not touched.

Manual real-account login (explicit user action):
  Clubdeck.Cloud.Host --android-login-password --test-root "$ROOT"
  # or pass the phone explicitly:
  Clubdeck.Cloud.Host --android-login-password +15551234567 --test-root "$ROOT"
  # SMS fallback (not preferred for password-migrated accounts):
  Clubdeck.Cloud.Host --android-login --test-root "$ROOT"

Verify the resolved target paths without any network call:
  Clubdeck.Cloud.Host --android-login-where --test-root "$ROOT"

The same root works as an isolated Cloud Host data dir (never export this into production):
  CDMP_DATA_DIR="$ROOT" dotnet Clubdeck.Cloud.Host.dll
Or launch an isolated Clubdeck directly against the same profile directory:
  XDG_CONFIG_HOME="$ROOT/config" /path/to/clubdeck --user-data-dir="$ROOT/config/Clubdeck"

Do NOT point --profile at ~/.config/Clubdeck/profile.json for this test.
EOF
