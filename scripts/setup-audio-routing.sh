#!/bin/bash
set -e

# Creates a virtual PulseAudio/PipeWire sink ("ClubdeckPlayer") and a matching
# virtual microphone ("ClubdeckPlayerMic") so ClubdeckMediaPlayer audio routes
# cleanly into Clubdeck without echo or doubled sound.

if ! pactl info >/dev/null 2>&1; then
  echo "PulseAudio server not reachable (check WSLg / PULSE_SERVER)." >&2
  exit 1
fi

if ! pactl list short sinks | grep -q "clubdeck_player"; then
  pactl load-module module-null-sink \
    sink_name=clubdeck_player \
    sink_properties=device.description=ClubdeckPlayer >/dev/null
  echo "Created sink: clubdeck_player (ClubdeckPlayer)"
else
  echo "Sink already exists: clubdeck_player"
fi

if ! pactl list short sources | grep -q "clubdeck_player_mic"; then
  pactl load-module module-remap-source \
    master=clubdeck_player.monitor \
    source_name=clubdeck_player_mic \
    source_properties=device.description=ClubdeckPlayerMic >/dev/null
  echo "Created source: clubdeck_player_mic (ClubdeckPlayerMic)"
else
  echo "Source already exists: clubdeck_player_mic"
fi

echo "--- Sinks ---"
pactl list short sinks | grep clubdeck_player || true
echo "--- Sources ---"
pactl list short sources | grep clubdeck_player_mic || true
