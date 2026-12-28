"""Public, anonymous GETs for a private CS2 reference feed. No account or playback rooms."""
from __future__ import annotations

import hashlib
import json
import os
from pathlib import Path
import re
import tempfile
import time
from urllib.parse import urlsplit, urlencode

import requests

HLTV = 'https://www.hltv.org'
REPLAYS = 'https://snowbo.cn/api/site'
MATCH_URL = re.compile(r'https://www\.hltv\.org/matches/([0-9]{7})/[a-zA-Z0-9-]{2,180}')
ALIAS = re.compile(r'[A-Za-z0-9_.-]{1,20}')
MAP = re.compile(r'de_[a-z0-9_]{2,32}')
UUID = re.compile(r'[a-f0-9]{8}-(?:[a-f0-9]{4}-){3}[a-f0-9]{12}')
DAY = 86400


class Invalid(ValueError):
    pass


def require(test, reason):
    if not test:
        raise Invalid(reason)


def sha(data):
    return hashlib.sha256(data).hexdigest()


def encoded(obj):
    return json.dumps(obj, allow_nan=False, ensure_ascii=False, separators=(',', ':')).encode()


def replace(path: Path, data: bytes):
    path.parent.mkdir(exist_ok=True, parents=True)
    with tempfile.NamedTemporaryFile(dir=path.parent, delete=False) as tmp:
        try:
            tmp.write(data)
            tmp.flush()
            os.fsync(tmp.fileno())
            tmp.close()
            os.replace(tmp.name, path)
        finally:
            Path(tmp.name).unlink(missing_ok=True)


def match_key(item):
    match = MATCH_URL.fullmatch(item['match']['sourceURL'])
    require(match and UUID.fullmatch(item['id']) and MAP.fullmatch(item['mapName']), 'match reference')
    return match[1] + '-' + item['mapName']


class Public:
    """Bounded and resumable. A throttle or access denial stops further requests to that origin."""
    def __init__(self, cache: Path):
        self.cache = cache
        self.http = requests.Session()
        self.http.headers.update({'User-Agent': 'CS2Highlights/1.0 (private match statistics)',
                                  'Accept-Encoding': 'gzip, deflate'})
        self.http.trust_env = False
        self.wait = {}
        self.denied = set()
        self.replays = set()
        self.count = 0
        self.bytes = 0

    def fetch(self, url, cap, ttl=0):
        site = urlsplit(url).netloc
        require(url.startswith((HLTV + '/', REPLAYS + '/')), 'unexpected origin')
        path = self.cache / sha(url.encode())
        if url.startswith(REPLAYS + '/demos/'):
            self.replays.add(path)
        if ttl and path.is_file() and not path.is_symlink() and time.time() - path.stat().st_mtime < ttl:
            require(0 < path.stat().st_size <= cap, 'cache length')
            return path.read_bytes()
        if site in self.denied or self.count >= 1800 or self.bytes > 900 * 1024**2:
            raise ConnectionError('public source paused')
        time.sleep(max(0, self.wait.get(site, 0) - time.monotonic()))
        self.wait[site] = time.monotonic() + (1.5 if site == 'www.hltv.org' else 1.05)
        self.count += 1
        self.http.cookies.clear()
        with self.http.get(url, stream=True, allow_redirects=False, timeout=(8, 30)) as r:
            if r.status_code in (401, 403, 429, 503):
                self.denied.add(site)
            if r.status_code != 200:
                raise ConnectionError('HTTP ' + str(r.status_code))
            body = bytearray()
            for chunk in r.iter_content(131072):
                self.bytes += len(chunk)
                body.extend(chunk)
                require(len(body) <= cap, 'response length')
        data = bytes(body)
        if not data or data.lstrip()[:1] == b'<' and site == 'snowbo.cn':
            raise Invalid('unexpected resource')
        if ttl:
            replace(path, data)
        return data

    def pages(self, limit=12):
        cursor = ''
        found = set()
        for _ in range(limit):
            url = REPLAYS + '/matches' + ('?' + urlencode({'cursor': cursor}) if cursor else '')
            page = json.loads(self.fetch(url, 1 << 20, ttl=900))
            require(isinstance(page['items'], list) and len(page['items']) <= 128, 'match index')
            batch = [row for row in page['items'] if isinstance(row, dict) and row.get('id') not in found]
            if not batch:
                require(found, 'empty match index')
                break
            yield batch
            found.update(row.get('id') for row in batch)
            cursor = page.get('nextCursor')
            if not cursor:
                break
            require(isinstance(cursor, str) and len(cursor) < 1024, 'index pagination')

    def detail(self, item):
        match_key(item)
        data = json.loads(self.fetch(REPLAYS + '/demos/' + item['id'], 512 << 10, ttl=2*DAY))
        require(data['id'] == item['id'] and match_key(item) == match_key(data) and
                data['match'] == item['match'] and not data.get('sample'), 'replay identity')
        return data

    def round(self, item, n):
        match_key(item)
        require(isinstance(n, int) and 1 <= n <= 128, 'round number')
        return self.fetch(f"{REPLAYS}/demos/{item['id']}/rounds/{n}.gz", 4 << 20, ttl=2*DAY)

    def expire(self):
        for path in self.cache.iterdir():
            if (re.fullmatch('[a-f0-9]{64}', path.name) and not path.is_symlink() and path.is_file()
                    and time.time() - path.stat().st_mtime > 2 * DAY):
                path.unlink()

    def discard_replays(self):
        # Roster headers and raw frames are only a resume cache. The digest
        # ledger and verified statistical layers suffice after publication.
        for path in self.replays:
            path.unlink(missing_ok=True)
        self.replays.clear()
