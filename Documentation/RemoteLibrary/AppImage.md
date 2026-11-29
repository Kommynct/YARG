# GitHub-hosted Linux test AppImage

The **Linux test AppImage** workflow builds on GitHub's Ubuntu runner. It does not compile or run Unity on the user's computer. It builds the actual YARG player from this fork with Unity 6000.3.5f2, then packages that player. A separate cached job builds the pinned VLC 4 runtime required by the existing native video plugin. It refuses to produce an AppImage if a real Unity ELF player, UnityPlayer.so, game data, or the chart-plugin assets are missing.

## Required Unity activation

GameCI requires an activated Unity license. Configure these under [repository Actions secrets](https://github.com/minkytown/YARG/settings/secrets/actions):

- `UNITY_EMAIL`: Unity account email.
- `UNITY_PASSWORD`: Unity account password.
- `UNITY_LICENSE`: the activated Personal license contents, or `UNITY_SERIAL` for a Pro license.

Alternatively, set repository variable `UNITY_LICENSING_SERVER` to an authorized Unity licensing server reachable by the runner. Do not paste passwords or license contents into chat, source, issue comments or logs. Follow the supported [GameCI activation instructions](https://game.ci/docs/github/activation/) for the account's license type. This is a one-time account/licensing requirement; a valid license cannot be generated from a GitHub login. Do not use another project's license or bypass activation.

The first job validates that this configuration exists, without printing secret values. It fails with the missing secret names instead of spending runner time downloading an editor that cannot activate. Once configured, run **Actions → Linux test AppImage → Run workflow**, selecting `remote-music-library`. The workflow also starts when its build/packaging configuration is pushed to this branch.

## Artifact and runtime

A successful build uploads an Actions artifact containing:

- `YARG-RemoteLibrary-<commit>-x86_64.AppImage`.
- `SHA256SUMS` and `BUILD-INFO.json` identifying the actual source revision.
- A matching corresponding-source archive for YARG/Core and the redistributed distro libraries/tools, with package versions and notices, plus the exact VLC 4 source and runtime build information.

The AppImage includes the game, generic chart adapter assets, Node/npm, yt-dlp, FFmpeg/FFprobe and VLC playback libraries/plugins. Chart-model weights and the separately licensed Autochart engine are not embedded; use the native plugin/model management after starting the game. Python 3.11+ and git are host prerequisites for the downloader zipapp and on-demand source/runtime installation. Linux graphics/audio drivers remain provided by the host; glibc, GPU drivers, libstdc++ and libgcc are not overridden by bundled copies. This avoids breaking the test machine's Mesa/NVIDIA stack.

Download/extract the artifact, check `sha256sum -c SHA256SUMS`, make the AppImage executable, and launch it. If FUSE is unavailable, use `./YARG-RemoteLibrary-<commit>-x86_64.AppImage --appimage-extract-and-run`.

The workflow's `--yarg-package-check` verifies package contents and helper startup without launching gameplay. Passing this check is not proof of frame-perfect video synchronization, UI navigation or inference quality. Those require a separate actual gameplay test. A workflow stopped at activation has not built an AppImage; no substitute or placeholder game is uploaded.


## Cloud launch check

After the build succeeds, run **Linux AppImage launch check** on
`remote-music-library`, providing the successful build's numeric Actions run ID
as `build_run`. It downloads that run's real AppImage and checks its checksums,
then launches it for 90 seconds on a GitHub Ubuntu runner with an isolated Xvfb
display and Mesa software OpenGL. Inspect the `Linux-AppImage-launch-<run>`
artifact for screenshots and `Player.log`. A live process and visible window
are startup evidence, not proof that search, generation or gameplay work.
