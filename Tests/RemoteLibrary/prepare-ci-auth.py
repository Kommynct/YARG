#!/usr/bin/env python3
"""Materialize an optional Actions secret without exposing it to game processes."""
import os
from pathlib import Path


def write_cookies(content, destination):
    if not content:
        return False
    if len(content.encode()) > 48 * 1024:
        raise ValueError('YouTube cookie secret exceeds the supported size.')
    lines = content.replace('\r\n', '\n').splitlines()
    if not lines or lines[0] not in ('# Netscape HTTP Cookie File', '# HTTP Cookie File'):
        raise ValueError('YouTube cookie secret must use Netscape cookie-file format.')
    count = 0
    for line in lines[1:]:
        if not line or line.startswith('#') and not line.startswith('#HttpOnly_'):
            continue
        fields = line.removeprefix('#HttpOnly_').split('\t')
        if len(fields) != 7:
            raise ValueError('YouTube cookie secret contains an invalid cookie row.')
        domain = fields[0].lstrip('.').lower()
        if domain != 'youtube.com' and not domain.endswith('.youtube.com'):
            raise ValueError('Export only youtube.com cookies, not the complete browser cookie store.')
        if fields[1] not in ('TRUE', 'FALSE') or fields[3] not in ('TRUE', 'FALSE') or not fields[4].isdigit():
            raise ValueError('YouTube cookie secret contains invalid Netscape fields.')
        count += 1
    if not count:
        raise ValueError('YouTube cookie secret contains no cookies.')
    descriptor = os.open(destination, os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o600)
    with os.fdopen(descriptor, 'w') as stream:
        stream.write('\n'.join(lines) + '\n')
    return True


if __name__ == '__main__':
    if os.environ.get('GITHUB_ACTIONS') != 'true':
        raise SystemExit('Run secret provisioning only in GitHub Actions.')
    destination = Path(os.environ['RUNNER_TEMP']) / 'yarg-youtube-cookies.txt'
    configured = write_cookies(os.environ.get('YOUTUBE_COOKIES', ''), destination)
    print('YouTube authentication configured.' if configured else 'No YouTube authentication secret; testing anonymous acquisition.')
