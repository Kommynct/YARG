#!/usr/bin/env python3
"""Package an actual Unity Linux player; execute only on a disposable Ubuntu CI runner."""
import argparse
import ctypes
import hashlib
import json
import os
import pathlib
import re
import shutil
import subprocess
import tarfile
import urllib.request


def run(*args, cwd=None, capture=False, env=None):
    return subprocess.run(args, cwd=cwd, check=True, text=True,
                          stdout=subprocess.PIPE if capture else None, env=env).stdout


def sha256(path):
    digest = hashlib.sha256()
    with open(path, 'rb') as source:
        for chunk in iter(lambda: source.read(1024 * 1024), b''):
            digest.update(chunk)
    return digest.hexdigest()


def download(entry, destination):
    urllib.request.urlretrieve(entry['url'], destination)
    if sha256(destination) != entry['sha256']:
        raise RuntimeError('Download checksum mismatch: ' + destination.name)
    return destination


def is_elf(path):
    try:
        with open(path, 'rb') as stream:
            header = stream.read(20)
        return header[:4] == b'\x7fELF' and header[4:6] == b'\x02\x01' and header[18:20] == b'\x3e\x00'
    except (OSError, IndexError):
        return False


def build_vlc_renderer(archive, runtime, staging, plugin):
    # The release plugin requires GLIBC_ABI_GNU2_TLS, missing on Ubuntu 22.04.
    # Build the same source against the packaged SDK and the runner's glibc.
    if not is_elf(plugin) or plugin.is_symlink():
        raise RuntimeError('Expected a native Unity VLC renderer in the Linux player.')
    source = staging / 'vlc-unity'
    source.mkdir()
    run('tar', '-xzf', archive, '--strip-components=1', '-C', source)

    # This pkg-config file records the absolute prefix from the VLC build job.
    pc = (runtime / 'lib/pkgconfig/libvlc.pc').read_text()
    (source / 'libvlc.pc').write_text(re.sub(r'^prefix=.*$', lambda _: 'prefix=' + str(runtime),
                                             pc, count=1, flags=re.MULTILINE))
    env = dict(os.environ, PKG_CONFIG_PATH=str(source))
    build = staging / 'vlc-unity-build'
    install = staging / 'vlc-unity-install'
    run('meson', 'setup', build, source, '--buildtype=release', '--prefix=/usr', '--libdir=lib',
        '-Dfatal_warnings=false', '-Dwatermark=false', '-Dlinux_vulkan=enabled', '-Dstrip=true', env=env)
    run('ninja', '-C', build, 'PluginSource/libVLCUnityPlugin.so', env=env)
    run('meson', 'install', '-C', build, '--no-rebuild', '--destdir', install, env=env)
    renderer = install / 'usr/lib/libVLCUnityPlugin.so'
    dynamic = run('readelf', '-d', renderer, capture=True)
    if not is_elf(renderer) or not re.search(r'\(RUNPATH\).*\[\$ORIGIN\]', dynamic):
        raise RuntimeError('Expected the installed Linux VLC renderer with RUNPATH $ORIGIN.')
    shutil.copy2(renderer, plugin)


parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument('--player', required=True, type=pathlib.Path)
parser.add_argument('--output', required=True, type=pathlib.Path)
parser.add_argument('--vlc-runtime', required=True, type=pathlib.Path)
args = parser.parse_args()
repo = pathlib.Path(__file__).resolve().parents[2]
player = args.player.resolve()
output = args.output.resolve()
vlc_runtime = args.vlc_runtime.resolve()
vlc_info = json.loads((vlc_runtime / 'NATIVE-BUILD-INFO.json').read_text())
if vlc_info.get('vlcCommit') != '277d9be723e2163abf03e629fa46596477a8cbee':
    raise SystemExit('VLC runtime does not match the pinned SDK revision.')
frame_patch = repo / 'scripts/AppImage/vlc-frame-info.patch'
if vlc_info.get('framePatchSHA256') != hashlib.sha256(frame_patch.read_bytes()).hexdigest():
    raise SystemExit('VLC frame metadata correction missing or out of date.')
if not (vlc_runtime / 'lib/libvlc.so.12').is_file() or not (vlc_runtime / 'VLC-source.tar.gz').is_file():
    raise SystemExit('The actual VLC 4 runtime and corresponding source are required.')
executable = next((name for name in ['YARG', 'YARG.x86_64'] if is_elf(player / name)), None)
if executable is None or not is_elf(player / 'UnityPlayer.so') or not (player / 'YARG_Data').is_dir():
    raise SystemExit('No real YARG Unity Linux player was built; refusing to create an AppImage.')
if not (player / 'YARG_Data/StreamingAssets/ChartPlugins/Autochart/worker.cjs').is_file():
    raise SystemExit('Built player is missing the native chart plugin assets.')
if output.exists() and any(output.iterdir()):
    raise SystemExit('Output directory must be empty to avoid mixing artifacts.')
output.mkdir(parents=True, exist_ok=True)
staging = output.parent / 'appimage-staging'
if staging.exists():
    raise SystemExit('Remove the previous CI staging directory before packaging.')
staging.mkdir()
appdir = staging / 'YARG.AppDir'
libdir = appdir / 'usr/lib'
bindir = appdir / 'usr/bin'
notices = appdir / 'usr/share/doc/yarg'
for directory in [libdir, bindir, notices]:
    directory.mkdir(parents=True, exist_ok=True)
shutil.copytree(player, libdir / 'yarg', symlinks=True)
# Core.Initialize and OnLoad resolve the existing native video backend here.
# Keep codec modules beside their matching VLC 4 core, not Ubuntu's VLC 3.
vlc_destination = libdir / 'yarg/YARG_Data/Plugins'
# Keep the Unity callback window (wextern) and rendering modules. If the
# callback cannot attach, VLC must not fall back to a desktop window or KMS.
window_providers = ('libxcb_window_plugin.so', 'libwl_shell_plugin.so',
                    'libxdg_shell_plugin.so', 'libkms_plugin.so')
shutil.copytree(vlc_runtime / 'lib', vlc_destination, symlinks=True, dirs_exist_ok=True,
                ignore=shutil.ignore_patterns(*window_providers, 'plugins.dat'))
outputs = vlc_destination / 'vlc/plugins/video_output'
if not (outputs / 'libwextern_plugin.so').is_file() or any((outputs / name).exists() for name in window_providers):
    raise SystemExit('VLC must use the Unity callback window exclusively.')
for name in ['VLC-COPYING', 'VLC-COPYING.LIB', 'NATIVE-BUILD-INFO.json']:
    shutil.copy2(vlc_runtime / name, notices / name)
if executable != 'YARG':
    (libdir / 'yarg' / executable).rename(libdir / 'yarg/YARG')
shutil.copy2(repo / 'LICENSE', notices / 'YARG-LICENSE')
shutil.copytree(repo / 'Documentation/RemoteLibrary', notices / 'remote-library')
shutil.copy2(repo / 'Assets/Art/UI/Icon_Stable.png', appdir / 'yarg.png')
# AppStream validates the installed tree. AppImage also needs a launcher at the root.
component = 'io.github.Kommynct.YARG'
desktop = appdir / 'usr/share/applications' / f'{component}.desktop'
desktop.parent.mkdir(parents=True, exist_ok=True)
desktop.write_text('[Desktop Entry]\nType=Application\nName=YARG Remote Library (Test)\nExec=YARG\nIcon=yarg\nCategories=Game;\nTerminal=false\n')
run('desktop-file-validate', str(desktop))
(appdir / desktop.name).symlink_to(desktop.relative_to(appdir))
metainfo = appdir / 'usr/share/metainfo' / f'{component}.appdata.xml'
metainfo.parent.mkdir(parents=True, exist_ok=True)
shutil.copy2(repo / "scripts/AppImage/yarg.appdata.xml", metainfo)
run('appstreamcli', 'validate-tree', '--no-net', str(appdir))
lock = json.loads((repo / 'scripts/AppImage/tools.lock.json').read_text())
provenance = dict(line.split("=", 1) for line in (repo / "vlc/BUILT_WITH").read_text().splitlines() if line and not line.startswith("#"))
for name in ("libvlcsharp", "vlc-unity"):
    if lock[name + "-source"]["version"] != provenance[name]:
        raise SystemExit("Source archive revision does not match vlc/BUILT_WITH for " + name)

renderer_archive = download(lock['vlc-unity-source'], staging / 'vlc-unity-source.tar.gz')
build_vlc_renderer(renderer_archive, vlc_runtime, staging, vlc_destination / 'libVLCUnityPlugin.so')

node_archive = download(lock['node'], staging / 'node.tar.xz')
node_root = libdir / 'node'
node_root.mkdir()
run('tar', '-xJf', str(node_archive), '--strip-components=1', '-C', str(node_root))
for name in ['node', 'npm', 'npx']:
    (bindir / name).symlink_to('../lib/node/bin/' + name)
shutil.copy2(node_root / 'LICENSE', notices / 'Node-LICENSE')
media_tools = appdir / 'usr/libexec/yarg'
media_tools.mkdir(parents=True)
download(lock['yt-dlp'], media_tools / 'yt-dlp.pyz')
# The pinned zipapp includes Python code, not a second game or music-player UI.
# Python 3 and git remain explicit host prerequisites for downloading/runtime installation.
yt_version = lock['yt-dlp']['version']
for name in ['LICENSE', 'THIRD_PARTY_LICENSES.txt']:
    urllib.request.urlretrieve('https://raw.githubusercontent.com/yt-dlp/yt-dlp/' + yt_version + '/' + name,
                               notices / ('yt-dlp-' + name))

packages = set()
visited = set()
# Keep the host's loader, glibc and GPU driver stack. In particular, bundling an
# older libstdc++ or libwayland can break a newer Mesa/NVIDIA driver.
excluded = re.compile(r'^(ld-linux|lib(c|m|dl|pthread|rt|resolv|util|nss_[^.]+)\.so|libstdc\+\+|libgcc_s|libGL|libEGL|libGLES|libvulkan|libdrm|libgbm|libwayland-)')


def record_package(path):
    candidates = [str(path)]
    if str(path).startswith('/usr/lib/'):
        candidates.append(str(path)[4:])
    for candidate in candidates:
        result = subprocess.run(['dpkg-query', '-S', candidate], text=True, capture_output=True)
        if result.returncode == 0:
            for line in result.stdout.splitlines():
                if ': /' in line:
                    packages.add(line.split(': /', 1)[0])
            return
    raise RuntimeError('Cannot identify the distro source package for bundled file: ' + str(path))


def bundle(path):
    path = pathlib.Path(path)
    destination = libdir / path.name
    if destination.exists():
        if sha256(destination) != sha256(path):
            raise RuntimeError('Conflicting dependency: ' + path.name)
    else:
        shutil.copy2(path.resolve(), destination)
        record_package(path.resolve())
    dependencies(path)


def dependencies(path):
    canonical = pathlib.Path(path).resolve()
    if canonical in visited or not is_elf(canonical):
        return
    visited.add(canonical)
    # Validate under the same loader paths exported by AppRun. Some codec
    # modules live below category subdirectories (for example access/rtp).
    # Their core/helper SONAMEs are supplied by the launcher's library paths.
    loader_environment = dict(os.environ)
    loader_environment['LD_LIBRARY_PATH'] = os.pathsep.join([
        str(libdir), str(libdir / 'yarg'), str(vlc_destination), str(vlc_destination / 'vlc'),
        os.environ.get('LD_LIBRARY_PATH', '')]).rstrip(os.pathsep)
    result = subprocess.run(['ldd', str(canonical)], capture_output=True, text=True, env=loader_environment)
    text = result.stdout + result.stderr
    if 'not found' in text:
        raise RuntimeError('Unresolved native dependency for ' + str(path) + ':\n' + text)
    for line in text.splitlines():
        match = re.search(r'=>\s+(/\S+)\s+\(', line)
        if not match:
            continue
        dependency = pathlib.Path(match.group(1))
        if not excluded.match(dependency.name) and not dependency.resolve().is_relative_to(libdir / 'yarg') and not dependency.is_relative_to(player):
            bundle(dependency)


# HIDrogen and LibVLCSharp load these through managed native imports. They
# need explicit roots even when no staged ELF lists them in DT_NEEDED.
loader_cache = run('ldconfig', '-p', capture=True).splitlines()
for soname in ['libhidapi-hidraw.so.0', 'libusb-1.0.so.0']:
    candidates = [line.split(' => ', 1)[1].strip() for line in loader_cache
                  if line.strip().startswith(soname + ' ') and 'x86-64' in line and ' => ' in line]
    if not candidates:
        raise RuntimeError('Missing managed native dependency: ' + soname)
    bundle(candidates[0])
    if soname == 'libusb-1.0.so.0':
        # The upstream Unity asset was linked against glibc 2.38. HIDrogen
        # 0.5.3 imports the standard libusb API (including libusb_init and
        # libusb_set_log_cb), available in Ubuntu 22.04's libusb 1.0.25.
        # Replace only the packaged copy; keep the checked-in asset intact.
        unity_usb = libdir / 'yarg/YARG_Data/Plugins/libusb-1.0.so'
        if not unity_usb.is_file():
            raise RuntimeError('Expected the actual player libusb plugin before ABI normalization.')
        shutil.copy2(pathlib.Path(candidates[0]).resolve(), unity_usb)
        interop_files = list(repo.glob('Library/PackageCache/com.thenathannator.hidrogen*/HIDrogen/Imports/libusb.cs'))
        if len(interop_files) != 1:
            raise RuntimeError('Cannot verify actual compiled HIDrogen libusb imports.')
        native_usb = ctypes.CDLL(candidates[0])
        required_imports = set()
        for attributes, declaration in re.findall(r'\[DllImport\((.*?)\)\](.*?);', interop_files[0].read_text(), re.S):
            match = re.search(r'EntryPoint\s*=\s*"(\w+)"', attributes)
            if not match:
                match = re.search(r'extern\s+(?:unsafe\s+)?\S+\s+(\w+)\s*\(', declaration)
            if not match:
                raise RuntimeError('Cannot parse a HIDrogen libusb native import.')
            required_imports.add(match.group(1))
        if not required_imports:
            raise RuntimeError('No actual HIDrogen libusb imports were checked.')
        for symbol in sorted(required_imports):
            getattr(native_usb, symbol)  # Resolve every used entry point, not just the SONAME.
        print('Verified HIDrogen libusb entry points:', len(required_imports), flush=True)


for tool in ['ffmpeg', 'ffprobe']:
    location = shutil.which(tool)
    if not location:
        raise RuntimeError('Missing packaging dependency: ' + tool)
    shutil.copy2(location, media_tools / tool)
    record_package(pathlib.Path(location).resolve())
    dependencies(location)
for binary in (libdir / 'yarg').rglob('*'):
    if binary.is_file() and is_elf(binary):
        dependencies(binary)

# FFmpeg needs the packaged codecs. yt-dlp uses the host Python and its OpenSSL.
tool_launcher = '''#!/bin/sh
set -eu
root=$(CDPATH= cd -- "$(dirname -- "$0")/../.." && pwd)
case "${0##*/}" in
    yt-dlp)
        if [ "${YARG_APPIMAGE_HOST_LIBRARY_PATH+x}" = x ]; then
            export LD_LIBRARY_PATH="$YARG_APPIMAGE_HOST_LIBRARY_PATH"
        fi
        exec python3 "$root/usr/libexec/yarg/yt-dlp.pyz" "$@"
        ;;
    ffmpeg|ffprobe)
        export LD_LIBRARY_PATH="$root/usr/lib:${YARG_APPIMAGE_HOST_LIBRARY_PATH-${LD_LIBRARY_PATH-}}"
        exec "$root/usr/libexec/yarg/${0##*/}" "$@"
        ;;
esac
'''
for tool in ('yt-dlp', 'ffmpeg', 'ffprobe'):
    (bindir / tool).write_text(tool_launcher)
    (bindir / tool).chmod(0o755)

launcher = '''#!/bin/sh
set -eu
APPDIR="${APPDIR:-$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)}"
export APPDIR
export PATH="$APPDIR/usr/bin:$PATH"
export YARG_APPIMAGE_HOST_LIBRARY_PATH="${LD_LIBRARY_PATH-}"
export LD_LIBRARY_PATH="$APPDIR/usr/lib:$APPDIR/usr/lib/yarg:$APPDIR/usr/lib/yarg/YARG_Data/Plugins:$APPDIR/usr/lib/yarg/YARG_Data/Plugins/vlc${LD_LIBRARY_PATH:+:$LD_LIBRARY_PATH}"
export VLC_PLUGIN_PATH="$APPDIR/usr/lib/yarg/YARG_Data/Plugins/vlc/plugins"
if [ "${1:-}" = "--yarg-package-check" ]; then
    for bundled_wayland in "$APPDIR"/usr/lib/libwayland-*.so*; do
        if [ -e "$bundled_wayland" ] || [ -L "$bundled_wayland" ]; then
            printf '%s\\n' 'The AppImage must use the host Wayland libraries.' >&2
            exit 1
        fi
    done
    test -x "$APPDIR/usr/lib/yarg/YARG"
    test -f "$APPDIR/usr/lib/yarg/UnityPlayer.so"
    test -f "$APPDIR/usr/lib/yarg/YARG_Data/StreamingAssets/ChartPlugins/Autochart/worker.cjs"
    test -f "$APPDIR/usr/lib/libhidapi-hidraw.so.0"
    test -s "$APPDIR/usr/lib/yarg/YARG_Data/Managed/Minis.dll"
    test -s "$APPDIR/usr/lib/yarg/YARG_Data/Managed/Minis.Backend.dll"
    test -s "$APPDIR/usr/lib/yarg/YARG_Data/Plugins/libRtMidi.so"
    test -f "$APPDIR/usr/lib/yarg/YARG_Data/Plugins/libvlc.so.12"
    test -f "$APPDIR/usr/lib/libusb-1.0.so.0"
    python3 -c 'import ctypes; ctypes.CDLL("libhidapi-hidraw.so.0"); ctypes.CDLL("libvlc.so.12"); ctypes.CDLL(__import__("os").environ["APPDIR"] + "/usr/lib/yarg/YARG_Data/Plugins/libVLCUnityPlugin.so"); usb = ctypes.CDLL("libusb-1.0.so.0"); usb.libusb_init; usb.libusb_set_log_cb'
    node --version
    ffmpeg -version
    ffprobe -version
    python3 --version
    yt-dlp --version
    printf '%s\\n' 'Package files and helper executables verified; gameplay has not been tested by this check.'
    exit 0
fi
# The desktop's ALSA plugins must run with the host's libasound ABI.
# Keep the copy in the image for systems without a host ALSA installation.
export YARG_APPIMAGE_HOST_PRELOAD="${LD_PRELOAD-}"
for host_alsa in /usr/lib/x86_64-linux-gnu/libasound.so.2 /lib/x86_64-linux-gnu/libasound.so.2 /usr/lib64/libasound.so.2 /usr/lib/libasound.so.2; do
    if [ -r "$host_alsa" ]; then
        export LD_PRELOAD="$host_alsa${LD_PRELOAD:+:$LD_PRELOAD}"
        break
    fi
done
# Unity needs an explicit Wayland flag when both display backends are available.
case ${SDL_VIDEODRIVER:-wayland} in
    wayland)
        if [ -n "${WAYLAND_DISPLAY:-}${WAYLAND_SOCKET:-}" ]; then
            native_wayland=1
            for argument do
                case "$argument" in
                    -force-wayland|-nographics) native_wayland=0; break ;;
                esac
            done
            if [ "$native_wayland" = 1 ]; then
                set -- "$@" -force-wayland
            fi
        fi
        ;;
esac
cd "$APPDIR/usr/lib/yarg"
exec ./YARG "$@"
'''
(appdir / 'AppRun').write_text(launcher)
(appdir / 'AppRun').chmod(0o755)
(bindir / 'YARG').symlink_to('../../AppRun')

# Ship preferred source alongside the binary artifact for redistributed distro
# libraries/tools. Never replace a required source archive with a URL-only offer.
source_root = staging / 'corresponding-source'
source_root.mkdir()
for name in ['vlc-unity-source', 'libvlcsharp-source']:
    source_file = source_root / (name + '.tar.gz')
    if name == 'vlc-unity-source':
        shutil.move(renderer_archive, source_file)
    else:
        download(lock[name], source_file)
    with tarfile.open(source_file) as archive:
        root_name = archive.getnames()[0].split('/')[0]
        license_member = archive.getmember(root_name + '/LICENSE')
        if license_member.size > 1024 * 1024:
            raise RuntimeError('Unexpected upstream license size.')
        (notices / (name + '-LICENSE')).write_bytes(archive.extractfile(license_member).read())
source_packages = set()
shutil.copy2(vlc_runtime / 'VLC-source.tar.gz', source_root / 'VLC-source.tar.gz')
shutil.copy2(vlc_runtime / 'NATIVE-BUILD-INFO.json', source_root / 'VLC-build-info.json')
for package in sorted(packages):
    result = run('dpkg-query', '-W', '-f=${source:Package}\t${source:Version}', package, capture=True).strip().split('\t')
    if len(result) != 2:
        raise RuntimeError('Could not determine exact source version for ' + package)
    source_packages.add(tuple(result))
    copyright_file = pathlib.Path('/usr/share/doc') / package.split(':', 1)[0] / 'copyright'
    if copyright_file.is_file():
        shutil.copy2(copyright_file, notices / (package.replace(':', '_') + '-copyright'))
for package, version in sorted(source_packages):
    run('apt-get', 'source', '--download-only', package + '=' + version, cwd=source_root)
run('git', 'archive', '--format=tar.gz', '--output=' + str(source_root / 'YARG-source.tar.gz'), 'HEAD', cwd=repo)
run('git', 'archive', '--format=tar.gz', '--output=' + str(source_root / 'YARG.Core-source.tar.gz'), 'HEAD', cwd=repo / 'YARG.Core')
source_manifest = {'binaryPackages': sorted(packages), 'sourcePackages': sorted(source_packages), 'tools': lock, 'vlcRuntime': vlc_info}
(source_root / 'manifest.json').write_text(json.dumps(source_manifest, indent=2) + '\n')
(notices / 'SOURCE-ACCESS.txt').write_text('Matching VideoLAN, distro-library and YARG/Core source archives accompany this AppImage in the same Actions artifact.\nNode source is available at https://nodejs.org/dist/v' + lock['node']['version'] + '/node-v' + lock['node']['version'] + '.tar.xz\nyt-dlp source: https://github.com/yt-dlp/yt-dlp/tree/' + yt_version + '\nNo chart-model weights or Autochart runtime binaries are bundled.\n')
commit = run('git', 'rev-parse', 'HEAD', cwd=repo, capture=True).strip()
(output / 'BUILD-INFO.json').write_text(json.dumps({'commit': commit, 'unityVersion': '6000.3.5f2', 'target': 'StandaloneLinux64', 'tools': lock, 'hostPrerequisites': ['Python 3', 'git', 'modern x86_64 Linux graphics/audio drivers'], 'verification': 'Packaging check only; interactive gameplay requires a separate test.'}, indent=2) + '\n')
appimage = output / ('YARG-RemoteLibrary-' + commit[:8] + '-x86_64.AppImage')
tool = download(lock['appimagetool'], staging / 'appimagetool.AppImage')
tool.chmod(0o755)
runtime = download(lock['runtime'], staging / 'runtime-x86_64')
# The embedded type-2 runtime is MIT; preserve its license with the artifact.
urllib.request.urlretrieve('https://raw.githubusercontent.com/AppImage/type2-runtime/main/LICENSE', notices / 'AppImage-runtime-LICENSE')
environment = dict(os.environ, ARCH='x86_64', APPIMAGE_EXTRACT_AND_RUN='1')
run(str(tool), '--runtime-file', str(runtime), str(appdir), str(appimage), env=environment)
source_archive = output / ('YARG-RemoteLibrary-' + commit[:8] + '-Corresponding-Source.tar.gz')
# The enclosed sources are already compressed. Keep the gzip container
# without spending another deflate pass on hundreds of MiB of archives.
with tarfile.open(source_archive, 'w:gz', compresslevel=0) as archive:
    archive.add(source_root, arcname='corresponding-source')
shutil.copy2(repo / 'scripts/AppImage/65-santroller-hidraw.rules', output)
# Basenames allow verification after extracting the downloaded artifact.
(output / 'SHA256SUMS').write_text('\n'.join(sha256(path) + '  ' + path.name
    for path in sorted(output.iterdir()) if path.is_file() and path.name != 'SHA256SUMS') + '\n')
print('Built test AppImage:', appimage)
