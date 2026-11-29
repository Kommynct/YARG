#!/usr/bin/env python3
"""Test the real worker host on Unity's bundled Mono, without launching the editor."""
import argparse
import pathlib
import shutil
import subprocess
import tempfile

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument('--editor', required=True, type=pathlib.Path, help='Unity Editor directory containing Unity and Data/')
parser.add_argument('--dotnet', default='dotnet', help='Installed dotnet SDK executable')
parser.add_argument('--node', default='node', help='Standalone Node executable')
args = parser.parse_args()
editor = args.editor.resolve()
node = shutil.which(args.node)
if node is None:
    parser.error('Node executable not found')
sdks = subprocess.check_output([args.dotnet, '--list-sdks'], text=True).strip().splitlines()
if not sdks:
    parser.error('A .NET SDK is required for Roslyn compilation')
version, sdk_path = sdks[-1].split(' ', 1)
compiler = pathlib.Path(sdk_path.strip('[]')) / version / 'Roslyn/bincore/csc.dll'
reference_root = editor / 'Data/UnityReferenceAssemblies/unity-4.8-api'
mono = editor / 'Data/MonoBleedingEdge/bin-linux64/mono'
if not mono.exists() or not reference_root.exists():
    parser.error('The requested Unity installation does not contain Linux Mono/reference assemblies')
source = pathlib.Path(__file__).resolve().parent
repo = source.parent.parent
with tempfile.TemporaryDirectory(prefix='yarg-unity-mono-') as directory:
    scratch = pathlib.Path(directory)
    executable = scratch / 'MonoWorkerProbe.exe'
    response = scratch / 'compile.rsp'
    lines = ['/nostdlib+', '/langversion:9', '/target:exe', '/out:"' + str(executable) + '"']
    lines += ['/reference:"' + str(p) + '"' for p in sorted(reference_root.rglob('*.dll'))]
    lines += ['"' + str(repo / 'Assets/Script/RemoteLibrary/WorkerProcess.cs') + '"', '"' + str(source / 'MonoWorkerProbe.cs') + '"']
    response.write_text('\n'.join(lines))
    subprocess.run([args.dotnet, str(compiler), '/noconfig', '@' + str(response)], check=True)
    subprocess.run([str(mono), str(executable), str(scratch), node], check=True, timeout=30)
