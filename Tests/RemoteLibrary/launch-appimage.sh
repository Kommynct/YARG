#!/usr/bin/env bash
# This runs the real game in an isolated CI display; it is a startup check,
# not proof of gameplay, controller hardware support or A/V synchronization.
set -euo pipefail
if [[ "${GITHUB_ACTIONS:-}" != true ]]; then
    echo 'Run this audio/display test only in GitHub Actions.' >&2
    exit 1
fi
observation_seconds="${YARG_CI_LAUNCH_SECONDS:-90}"
if [[ ! "$observation_seconds" =~ ^[0-9]+$ ]] || (( observation_seconds < 90 || observation_seconds > 3600 )); then
    echo 'Observation time must be 90–3600 seconds.' >&2
    exit 1
fi
artifact_dir=$(realpath "${1:?Expected artifact directory}")
mapfile -t images < <(find "$artifact_dir" -maxdepth 1 -type f -name '*.AppImage')
if [[ ${#images[@]} != 1 ]]; then
    echo 'Expected exactly one real AppImage artifact.' >&2
    exit 1
fi
mkdir -p launch-evidence
log_file="$PWD/launch-evidence/Player.log"
export YARG_CI_PROFILE_ROOT="$PWD/work/ci-player-profile"
mkdir -p "$YARG_CI_PROFILE_ROOT"
if [[ "${YARG_CI_VIDEO_FIXTURE:-false}" == true ]]; then
    if [[ "${YARG_CI_PREPARE_CHARTING:-false}" == true ]]; then
        echo 'Choose either the procedural playback test or real charting/import.' >&2
        exit 1
    fi
    python3 Tests/RemoteLibrary/prepare-video-fixture.py "$YARG_CI_PROFILE_ROOT"
fi
if [[ "${YARG_CI_PREPARE_CHARTING:-false}" == true ]]; then
    mkdir -p work/ci-appimage-unpacked
    (cd work/ci-appimage-unpacked && env -u APPIMAGE_EXTRACT_AND_RUN "${images[0]}" --appimage-extract > /dev/null)
    python3 Tests/RemoteLibrary/prepare-ui-import.py "$PWD/work/ci-appimage-unpacked/squashfs-root" "$YARG_CI_PROFILE_ROOT"
fi
export DISPLAY=:99 LIBGL_ALWAYS_SOFTWARE=1 GALLIUM_DRIVER=llvmpipe LP_NUM_THREADS=2
export YARG_VIDEO_DIAGNOSTICS=1
graphics_args=()
graphics_backend="${YARG_CI_GRAPHICS_BACKEND:-glcore}"
case "$graphics_backend" in
    glcore) graphics_args=(-force-glcore) ;;
    default|vulkan)
        mapfile -t vulkan_drivers < <(find /usr/share/vulkan/icd.d -maxdepth 1 -name 'lvp_icd*.json')
        if [[ ${#vulkan_drivers[@]} != 1 ]]; then
            echo 'Expected the isolated runner software Vulkan driver.' >&2
            exit 1
        fi
        export VK_ICD_FILENAMES="${vulkan_drivers[0]}"
        if [[ "$graphics_backend" == vulkan ]]; then graphics_args=(-force-vulkan); fi
        ;;
    *) echo 'Unsupported CI graphics backend.' >&2; exit 1 ;;
esac
printf '%s\n' "$graphics_backend" > launch-evidence/requested-graphics-backend.txt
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
"${images[0]}" "${graphics_args[@]}" -screen-fullscreen 0 -screen-width 1280 -screen-height 720 \
    -persistent-data-path "$YARG_CI_PROFILE_ROOT" -logFile "$log_file" > launch-evidence/launcher.log 2>&1 &
player_pid=$!
export YARG_CI_PLAYER_PID="$player_pid"
for (( attempt=1; attempt<=observation_seconds; attempt++ )); do
    if ! kill -0 "$player_pid" 2>/dev/null; then
        echo 'The player exited before the launch check completed.' >&2
        exit 1
    fi
    if (( attempt % 30 == 0 )); then
        ffmpeg -nostdin -hide_banner -loglevel error -y -f x11grab -video_size 1280x720 \
            -i "$DISPLAY" -frames:v 1 "launch-evidence/screen-${attempt}.png"
        python3 Tests/RemoteLibrary/observe-native-gameplay.py
    fi
    if (( attempt == 30 )); then
        python3 Tests/RemoteLibrary/drive-yarg-ui.py
    fi
    sleep 1
done
if [[ "${YARG_CI_PREPARE_CHARTING:-false}" == true ]]; then
    test -s launch-evidence/native-import-result.json
fi
if [[ "${YARG_CI_PREPARE_CHARTING:-false}" == true || "${YARG_CI_VIDEO_FIXTURE:-false}" == true ]]; then
    test -s launch-evidence/native-gameplay.json
    test -s launch-evidence/native-audio.json
    python3 Tests/RemoteLibrary/verify-native-video.py
fi
test -s "$log_file"
# Reject loader and managed-code failures. MIDI hardware/device availability
# is inspected separately in the log; this runner has no physical controllers.
if rg -n 'DllNotFoundException|EntryPointNotFoundException|TypeLoadException|MissingMethodException|NullReferenceException|Fatal error|error while loading shared libraries' \
        "$log_file" launch-evidence/launcher.log; then
    echo 'The actual player reported a runtime failure.' >&2
    exit 1
fi
xdotool search --onlyvisible --name 'YARG' > launch-evidence/windows.txt
if [[ "${YARG_CI_VIDEO_FIXTURE:-false}" == true ]]; then
    printf '%s\n' 'Verified procedural local-song video playback, native audio, pause/restart and clock alignment.' \
        'This fixture does not test YouTube search, acquisition or AI generation.' > launch-evidence/RESULT.txt
elif [[ "${YARG_CI_PREPARE_CHARTING:-false}" == true ]]; then
    printf '%s\n' 'Verified exact-video native import, library registration, normal gameplay, non-silent native audio and visible moving video with pause/restart clock evidence.' \
        'Inspect screenshots and the player log for video visibility, scoring and synchronization.' > launch-evidence/RESULT.txt
else
    printf '%s\n' 'The real player stayed alive for at least 90 seconds and exposed a visible YARG window.' \
        'Inspect the captured screen and log; this check does not verify gameplay.' > launch-evidence/RESULT.txt
fi
