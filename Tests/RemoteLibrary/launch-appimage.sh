#!/usr/bin/env bash
# This runs the real game in an isolated CI display; it is a startup check,
# not proof of gameplay, controller hardware support or A/V synchronization.
set -euo pipefail
artifact_dir=$(realpath "${1:?Expected artifact directory}")
mapfile -t images < <(find "$artifact_dir" -maxdepth 1 -type f -name '*.AppImage')
if [[ ${#images[@]} != 1 ]]; then
    echo 'Expected exactly one real AppImage artifact.' >&2
    exit 1
fi
mkdir -p launch-evidence
log_file="$PWD/launch-evidence/Player.log"
export DISPLAY=:99 LIBGL_ALWAYS_SOFTWARE=1 GALLIUM_DRIVER=llvmpipe
export APPIMAGE_EXTRACT_AND_RUN=1
Xvfb "$DISPLAY" -screen 0 1280x720x24 -nolisten tcp -ac > launch-evidence/Xvfb.log 2>&1 &
display_pid=$!
player_pid=''
cleanup() {
    if [[ -n "$player_pid" ]]; then kill "$player_pid" 2>/dev/null || true; fi
    kill "$display_pid" 2>/dev/null || true
    pulseaudio --kill 2>/dev/null || true
}
trap cleanup EXIT
# Give the real native audio backend a PulseAudio device in this CI session.
# No physical hardware or microphone is captured by this virtual sink.
pulseaudio --start --exit-idle-time=-1 --log-target="file:$PWD/launch-evidence/PulseAudio.log"
pactl load-module module-null-sink sink_name=yarg_ci rate=48000 channels=2 > launch-evidence/audio-module.txt
pactl set-default-sink yarg_ci
pactl info > launch-evidence/audio-server.txt
for attempt in {1..30}; do
    if xdpyinfo -display "$DISPLAY" >/dev/null 2>&1; then break; fi
    sleep 1
done
chmod +x "${images[0]}"
"${images[0]}" -force-glcore -screen-fullscreen 0 -screen-width 1280 -screen-height 720 \
    -logFile "$log_file" > launch-evidence/launcher.log 2>&1 &
player_pid=$!
for attempt in {1..90}; do
    if ! kill -0 "$player_pid" 2>/dev/null; then
        echo 'The player exited before the launch check completed.' >&2
        exit 1
    fi
    if (( attempt % 30 == 0 )); then
        ffmpeg -nostdin -hide_banner -loglevel error -y -f x11grab -video_size 1280x720 \
            -i "$DISPLAY" -frames:v 1 "launch-evidence/screen-${attempt}.png"
    fi
    if (( attempt == 30 )); then
        python3 Tests/RemoteLibrary/drive-yarg-ui.py
    fi
    sleep 1
done
test -s "$log_file"
# Reject loader and managed-code failures. MIDI hardware/device availability
# is inspected separately in the log; this runner has no physical controllers.
if rg -n 'DllNotFoundException|EntryPointNotFoundException|TypeLoadException|MissingMethodException|NullReferenceException|Fatal error|error while loading shared libraries' \
        "$log_file" launch-evidence/launcher.log; then
    echo 'The actual player reported a runtime failure.' >&2
    exit 1
fi
xdotool search --onlyvisible --name 'YARG' > launch-evidence/windows.txt
printf '%s\n' 'The real player stayed alive for at least 90 seconds and exposed a visible YARG window.' \
    'Inspect the captured screen and log; this check does not verify gameplay.' > launch-evidence/RESULT.txt
