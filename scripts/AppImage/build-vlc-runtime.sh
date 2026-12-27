#!/usr/bin/env bash
# Cloud-only build of the actual VLC 4 runtime used by the existing YARG plugin.
set -euo pipefail
if [[ "${GITHUB_ACTIONS:-}" != true ]]; then
    echo 'Run this native build through GitHub Actions.' >&2
    exit 1
fi
root=$(realpath -m "${1:?Expected native build directory}")
source_dir="$root/source"
runtime="$root/runtime"
commit=169ec94fc4073b67171c5e7fc322cfa67331c5ee
mkdir -p "$source_dir" "$runtime"
git -C "$source_dir" init --quiet
git -C "$source_dir" fetch --depth 1 https://github.com/videolan/vlc.git "$commit"
git -C "$source_dir" checkout --detach FETCH_HEAD
[[ "$(git -C "$source_dir" rev-parse HEAD)" == "$commit" ]]
# On Jammy FFmpeg copies reordered_opaque when sending the packet. Keep
# the metadata in that exact slot. Archive the staged source before bootstrap.
patch=$(realpath "$(dirname "$0")/vlc-frame-info.patch")
git -C "$source_dir" apply --index "$patch"
source_tree=$(git -C "$source_dir" write-tree)
git -C "$source_dir" archive --format=tar.gz --output="$runtime/VLC-source.tar.gz" "$source_tree"
flags=(--disable-vlc --disable-qt --disable-skins2 --disable-ncurses --disable-lua --disable-dbus
    --disable-sout --disable-vlm --disable-avahi --disable-mtp --disable-notify --disable-chromecast
    --disable-live555 --disable-mad --disable-a52 --disable-dca --disable-dvdread --disable-dvdnav
    --disable-bluray --disable-vcd --disable-dc1394 --disable-lirc --disable-rust
    --enable-avcodec --enable-avformat --enable-swscale --enable-libplacebo --enable-pulse)
(
    cd "$source_dir"
    ./bootstrap
    ./configure --prefix="$runtime" "${flags[@]}"
    make -j"$(nproc)"
    make install
) 2>&1 | tee "$root/build.log"
# Use the runtime in YARG's flattened Plugins directory, including VLC's helper
# library and codec hierarchy. No GUI application or network player is added.
find "$runtime/lib" -type f \( -name '*.a' -o -name '*.la' \) -delete
find "$runtime/lib" -maxdepth 1 -type f -name '*.so*' -exec patchelf --set-rpath '$ORIGIN:$ORIGIN/vlc' {} +
find "$runtime/lib/vlc" -maxdepth 1 -type f -name '*.so*' -exec patchelf --set-rpath '$ORIGIN:$ORIGIN/..' {} +
find "$runtime/lib/vlc/plugins" -type f -name '*.so' -exec patchelf --set-rpath '$ORIGIN/../..:$ORIGIN/../../..' {} +
cp "$source_dir/COPYING" "$runtime/VLC-COPYING"
cp "$source_dir/COPYING.LIB" "$runtime/VLC-COPYING.LIB"
export LD_LIBRARY_PATH="$runtime/lib:$runtime/lib/vlc${LD_LIBRARY_PATH:+:$LD_LIBRARY_PATH}"
python3 - "$runtime" "$commit" "$source_tree" "$(sha256sum "$patch" | cut -d " " -f1)" "${flags[@]}" <<'PY'
import json,pathlib,re,subprocess,sys
root=pathlib.Path(sys.argv[1]); packages=set()
for path in (root/'lib').rglob('*'):
    if not path.is_file(): continue
    with path.open('rb') as stream: header=stream.read(20)
    if header[:4] != b'\x7fELF' or header[18:20] != b'\x3e\x00': continue
    result=subprocess.run(['ldd',str(path)],capture_output=True,text=True,check=True)
    if 'not found' in result.stdout: raise RuntimeError('Unresolved VLC runtime dependency: '+str(path)+'\n'+result.stdout)
    for dependency in re.findall(r'=>\s+(/\S+)\s+\(',result.stdout):
        library=pathlib.Path(dependency)
        if library.resolve().is_relative_to(root): continue
        candidates=[str(library)]
        if str(library).startswith('/usr/lib/'): candidates.append(str(library)[4:])
        if str(library).startswith('/lib/'): candidates.append('/usr'+str(library))
        for candidate in candidates:
            owner=subprocess.run(['dpkg-query','-S',candidate],capture_output=True,text=True)
            if owner.returncode==0:
                packages.update(line.split(': /',1)[0] for line in owner.stdout.splitlines() if ': /' in line)
                break
        else: raise RuntimeError('Cannot determine VLC runtime package owner: '+dependency)
(root/'runtime-packages.txt').write_text('\n'.join(sorted(packages))+'\n')
(root/'NATIVE-BUILD-INFO.json').write_text(json.dumps({'vlcCommit':sys.argv[2],'sourceTree':sys.argv[3],'framePatchSHA256':sys.argv[4],'configureFlags':sys.argv[5:],'platform':'ubuntu-22.04-x86_64','runtimePackages':sorted(packages)},indent=2)+'\n')
PY
