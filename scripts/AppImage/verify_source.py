"""Verify exact Debian source identities and all files referenced by the DSC."""
import hashlib
from pathlib import Path
import re


def verify_source(folder, package, version):
    # Debian epochs are present in Version but omitted from filenames.
    dsc = folder / f"{package}_{version.split(':', 1)[-1]}.dsc"
    text = dsc.read_text()
    for field, expected in [('Source', package), ('Version', version)]:
        if f'{field}: {expected}' not in text.splitlines():
            raise ValueError(f'{dsc}: expected {field} {expected}')
    block = re.search(r'^Checksums-Sha256:\n((?:[ \t]+[^\n]+\n?)+)', text, re.M)
    if not block:
        raise ValueError(f'{dsc}: missing SHA-256 checksums')
    for row in block[1].splitlines():
        digest, size, name = row.split()
        if name != Path(name).name:
            raise ValueError(f'{dsc}: unexpected source path')
        source = folder / name
        if source.stat().st_size != int(size):
            raise ValueError(f'{source}: wrong size')
        with source.open('rb') as stream:
            if hashlib.file_digest(stream, 'sha256').hexdigest() != digest:
                raise ValueError(f'{source}: checksum mismatch')
