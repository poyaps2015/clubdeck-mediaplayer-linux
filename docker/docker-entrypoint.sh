#!/usr/bin/env bash
set -euo pipefail

DATA_DIR="${CDMP_DATA_DIR:-/data}"
RUNTIME_DIR="${CDMP_RUNTIME_DIR:-/tmp/cdmp-runtime}"

# Clean stale runtime sockets/pidfiles from any previous container lifecycle before starting daemons
rm -rf "$RUNTIME_DIR/pulse" /tmp/.X*-lock 2>/dev/null || true

mkdir -p "$DATA_DIR/config/Clubdeck" \
         "$DATA_DIR/share/ClubdeckMediaPlayer" \
         "$DATA_DIR/logs" \
         "$RUNTIME_DIR" \
         /tmp/.X11-unix

chmod 700 "$DATA_DIR/config" "$DATA_DIR/config/Clubdeck" "$DATA_DIR/share" "$RUNTIME_DIR" || true
chmod 1777 /tmp/.X11-unix 2>/dev/null || true

if [ -f "$DATA_DIR/config/Clubdeck/profile.json" ]; then
  chmod 600 "$DATA_DIR/config/Clubdeck/profile.json" || true
fi

# If container starts as root (e.g. Railway volume ownership fixup), drop privileges to 'clubdeck'
if [ "$(id -u)" = "0" ] && id clubdeck >/dev/null 2>&1; then
  chown -R clubdeck:clubdeck "$DATA_DIR" "$RUNTIME_DIR"
  exec su -s /bin/sh clubdeck -c "export XDG_CONFIG_HOME='$DATA_DIR/config' XDG_DATA_HOME='$DATA_DIR/share' XDG_RUNTIME_DIR='$RUNTIME_DIR'; exec dotnet /app/Clubdeck.Cloud.Host.dll"
fi

export XDG_CONFIG_HOME="$DATA_DIR/config"
export XDG_DATA_HOME="$DATA_DIR/share"
export XDG_RUNTIME_DIR="$RUNTIME_DIR"

exec dotnet /app/Clubdeck.Cloud.Host.dll
