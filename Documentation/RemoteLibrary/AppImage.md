# GitHub-hosted Linux test AppImage

The **Linux test AppImage** workflow builds on GitHub's Ubuntu runner. It does not compile or run Unity on the user's computer. It builds the actual YARG player from this fork with Unity 6000.3.5f2, then packages that player. It refuses to produce an AppImage if a real Unity ELF player, UnityPlayer.so, game data, or the chart-plugin assets are missing.

## Required Unity activation

GameCI requires an activated Unity license. Configure these under the build repository’s Actions secrets:

- `UNITY_EMAIL`: Unity account email.
- `UNITY_PASSWORD`: Unity account password.
- `UNITY_LICENSE`: the activated Personal license contents, or `UNITY_SERIAL` for a Pro license.

Alternatively, set repository variable `UNITY_LICENSING_SERVER` to an authorized Unity licensing server reachable by the runner. Do not paste passwords or license contents into chat, source, issue comments or logs. Follow the supported [GameCI activation instructions](https://game.ci/docs/github/activation/) for the account's license type. This is a one-time account/licensing requirement; a valid license cannot be generated from a GitHub login. Do not use another project's license or bypass activation.

The first job validates that this configuration exists, without printing secret values. It fails with the missing secret names instead of spending runner time downloading an editor that cannot activate. Once configured, run **Actions → Linux test AppImage → Run workflow**, selecting `remote-music-library` in YARG or `combined` in Gameplay. Gameplay builds use the stable name `YARG-Gameplay-x86_64.AppImage`. Gameplay release controls and merge order are documented in `.patches/README.md` on its combined branch.

## Artifact and runtime

A successful build uploads an Actions artifact containing:

- `YARG-RemoteLibrary-<commit>-x86_64.AppImage`.
- `SHA256SUMS` and `BUILD-INFO.json` identifying the actual source revision.
- A matching corresponding-source archive for YARG/Core and the redistributed distro libraries/tools, with package versions and notices.

The AppImage includes the game, generic chart adapter assets, Node/npm, yt-dlp, FFmpeg and FFprobe. Linux plays video inside Unity. The `--yarg-package-check` option checks for VP9 and AV1 software decoders and rejects a native VLC plugin.

Chart-model weights and the separately licensed Autochart engine are not embedded; use the native plugin/model management after starting the game. Python 3.11+ and git are host prerequisites for the downloader zipapp and on-demand source/runtime installation. Linux graphics/audio drivers remain provided by the host; glibc, GPU drivers, Wayland client libraries, libstdc++ and libgcc come from the host so the graphics stack uses compatible versions.

Download/extract the artifact, check `sha256sum -c SHA256SUMS`, make the AppImage executable, and launch it. If FUSE is unavailable, use `./YARG-RemoteLibrary-<commit>-x86_64.AppImage --appimage-extract-and-run`.

AppImage launches use Unity's native Wayland backend in a Wayland session. If XWayland is needed for troubleshooting, launch with `SDL_VIDEODRIVER=x11`.

## Santroller input on Linux

If the USB Santroller `1209:2882` appears in YARG but frets and strums do not register, check whether the active desktop user can open its `/dev/hidraw*` device. An `EACCES` message from HIDrogen can indicate missing host permissions. The build artifact includes `65-santroller-hidraw.rules`, which grants access to that controller only for the active local seat.

On most Linux distributions, install the rule from the extracted artifact, reload udev, then reconnect the controller and restart YARG.

```sh
sudo install -m 0644 65-santroller-hidraw.rules /etc/udev/rules.d/65-santroller-hidraw.rules
sudo udevadm control --reload-rules
```

On NixOS, add the file through `services.udev.packages` at `/lib/udev/rules.d/65-santroller-hidraw.rules`, then activate the system configuration.

The workflow's `--yarg-package-check` verifies package contents and helper startup without launching gameplay. Passing this check is not proof of frame-perfect video synchronization, UI navigation or inference quality. Those require a separate actual gameplay test. A workflow stopped at activation has not built an AppImage; no substitute or placeholder game is uploaded.


## Cloud launch check

After the build succeeds, run **Linux AppImage launch check** on
`remote-music-library`, providing the successful build's numeric Actions run ID
as `build_run`. It downloads that run's real AppImage and checks its checksums,
then launches it for 90 seconds on a GitHub Ubuntu runner with an isolated Xvfb
display and Mesa software OpenGL. Inspect the `Linux-AppImage-launch-<run>`
artifact for screenshots and `Player.log`. A live process and visible window
are startup evidence, not proof that search, generation or gameplay work.

For an explicitly authorized end-to-end test, set `prepare_charting` and supply
the exact source `authorized_video` ID. The runner installs the bundled
adapter's real pinned runtime and Fretformer models into an isolated profile;
neither weights nor downloaded media are uploaded as artifacts. Its downloader
guard allows only that video's original URL. Pass a bounded `navigation` JSON
array to operate the real native menus using `click`, `key`, `type`, `wait`,
`wait_import` and `wait_gameplay` actions. Text is pasted through the X11 clipboard, and pointer
press/release transitions span frames for software-rendered Unity input.

`wait_import` rejects another video ID, duplicate jobs, failed/interrupted jobs
and timeouts. A charting-enabled run also requires completed native library
registration and YARG's existing `currentSong.json` gameplay export to identify
that exact imported directory. The chart, media, artwork and INI file hashes
must match the completed import. `wait_gameplay` checks that export before
pause/restart inputs and fails with a screenshot if gameplay never starts.
Inspect `native-import-result.json`,
`native-gameplay.json`, `native-audio.json`, screenshots and the actual player log together: entering
gameplay alone does not establish video visibility, scoring or synchronization.
The audio check measures non-silent output from the game's virtual PulseAudio
sink during gameplay and stores only RMS levels, not a recording of the song.

The video check requires visible detail and changes across multiple captured
gameplay backgrounds. `native-video.json` also records opt-in native video/audio
clock samples, including pause and restart. Its one-second maximum clock-error
gate detects gross drift; it does not certify frame-perfect synchronization or
physical display/audio latency. Inspect the actual video screenshots as well.

For an independent playback regression, enable `prepare_video_fixture` instead
of `prepare_charting`, and use `scenarios/video-playback.json`. This creates a
procedural test-pattern video, tone and hand-authored chart in the isolated
runner's normal song directory. It requires the same real native playback,
audio and video checks. It does **not** test YouTube, importing or AI generation
and cannot replace the real authorized Crab Rave workflow.

`Tests/RemoteLibrary/scenarios/crab-rave.json` contains the native UI scenario
for the explicitly authorized video `LDU_Txk06tM`: create/connect YARG's existing
bot, open Quickplay and YouTube Music, search, select the video, wait for normal
library registration, and enter normal Quickplay. Set `duration_seconds` to 300
to capture the song's gameplay and results. This requires inspecting the actual
results, not merely checking the launch job's process status.

### Authentication on hosted runners

The actual anonymous Crab Rave test reached acquisition but YouTube rejected
the GitHub runner with “Sign in to confirm you're not a bot.” The application
already accepts an explicitly selected Netscape cookie file in native import
settings. For the same authenticated path in CI, add a repository Actions secret
named `YOUTUBE_COOKIES` containing a YouTube-only Netscape export, following
[yt-dlp's official export instructions](https://github.com/yt-dlp/yt-dlp/wiki/Extractors#exporting-youtube-cookies).
Do not put session cookies in workflow inputs, source files or issue comments.

The setup step validates the file format and rejects non-YouTube domains. It
writes the secret to runner temporary storage with mode 0600; only the file path
reaches the player. A cleanup step removes it even when the test fails. Cookies
and weights are excluded from evidence artifacts. An absent secret tests the
anonymous path; an expired/rejected session still fails the real acquisition.
Providing authentication does not guarantee that YouTube will accept a hosted
runner. If it does not, an explicitly supplied authorized original can exercise
the separate local-media acquisition source, but that must be reported as a
local-media test rather than a successful YouTube download.
