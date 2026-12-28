"""One idle batch. Input is a private pipe. Never persist account data or signed URLs."""
import datetime as dt
import hashlib
import ipaddress
import json
import logging
import os
from pathlib import Path
import re
import shutil
import stat
import struct
import sys
import time
import uuid
from urllib.parse import unquote, urljoin, urlsplit
import zipfile

import requests

GIB = 1 << 30
MAX_FILES = 3
MAX_ATTEMPTS = 40
MAX_REPORTS = 40
PAGE = 100
MAX_PAGES = 12
API = "pwaweblogin.wmpvp.com"
MAGIC = b"PBDEMS2\0"


class Auth(Exception):
    pass


class Disk(Exception):
    pass


class Expired(Exception):
    pass


class RateLimit(Exception):
    pass


class ReportUnavailable(Exception):
    pass


class Cancelled(Exception):
    pass


def digest(text):
    return hashlib.sha256(text.encode("utf8")).hexdigest().upper()


def key(value):
    name = re.sub(r"^PVP@", "", str(value or ""), flags=re.I)
    if not re.fullmatch("[A-Za-z0-9_-]{1,128}", name):
        raise ValueError()
    return digest("pw/" + name)


def stamp(row):
    for field in ("match_starttime", "match_start_time", "start_time", "started_at"):
        val = str(row.get(field, ""))
        if re.fullmatch("[0-9]{10}|[0-9]{13}", val):
            return int(val) * (1000 if len(val) == 10 else 1)
    return 0


def list_stamp(row):
    # The recent list can have only a China-local display date. Use that for
    # scheduling, never as proof of the actual first round or personal kills.
    result = row.get("match_result")
    start = result.get("match_start") if isinstance(result, dict) else None
    if isinstance(start, dict):
        row = start
    ms = stamp(row)
    if ms:
        return ms
    date = row.get("date")
    if isinstance(date, str) and re.fullmatch(r"[0-9]{4}-[0-9]{2}-[0-9]{2} [0-9]{2}:[0-9]{2}:[0-9]{2}(?:\.[0-9]{1,6})?", date):
        try:
            value = dt.datetime.fromisoformat(date).replace(tzinfo=dt.timezone(dt.timedelta(hours=8)))
            return int(value.timestamp() * 1000)
        except (ValueError, OverflowError, OSError):
            pass
    return 0


def season_record(row, ident, player):
    # The score belongs to one player. The outer steam_id is not the player's
    # 64-bit ID on every season. Require agreement with the nested scoreboard.
    try:
        score = row["score"]
        result = row["match_result"]
        start = result["match_start"]
        if (str(row["user_id"]) != player or str(score["steam_id"]) != player or
                str(score.get("user_id", player)) != player or
                any(key(source["match"]) != ident for source in (score, result, start))):
            return None
        if not isinstance(start["map"], str) or not isinstance(result["map"], str):
            return None
        name = start["map"].lower()
        ms = list_stamp(start)
        fields = [str(row[k]) for k in ("three_kill", "four_kill", "five_kill")]
        if (not ms or not re.fullmatch("[a-z0-9_-]{1,56}", name) or name != str(result["map"]).lower()
                or not all(re.fullmatch("[0-9]{1,3}", v) for v in fields)):
            return None
        # The platform's video and the raw CS2 demo have different lifetimes.
        # Even a row marked video-expired can still return a complete ZIP.
        video_expired = str(row.get("replay_video_expired")).lower() in ("true", "1")
        return dict(online=2, key=ident, ms=ms, start=dt.datetime.fromtimestamp(ms/1000, dt.timezone.utc).isoformat(),
                    map=name, three=int(fields[0]), four=int(fields[1]), five=int(fields[2]),
                    available=True, expired=False, videoExpired=video_expired, incomplete=False)
    except (KeyError, TypeError, AttributeError, ValueError, OverflowError, OSError):
        return None


def ipv4_address():
    # A dual-stack echo service may return IPv6. Only this unauthenticated
    # lookup is IPv4-only. Preserve SNI, certificate validation and Host.
    import socket
    import urllib3
    for host, path in (("ifconfig.me", "/ip"), ("api.ipify.org", "/")):
        try:
            addr = socket.getaddrinfo(host, 443, socket.AF_INET, socket.SOCK_STREAM)[0][4][0]
            with urllib3.HTTPSConnectionPool(addr, assert_hostname=host, server_hostname=host,
                    cert_reqs="CERT_REQUIRED", ca_certs=requests.certs.where()) as pool:
                response = pool.urlopen("GET", path, headers={"Host": host}, timeout=6,
                                        redirect=False, retries=False, preload_content=False)
                try:
                    if response.status == 200:
                        ip = ipaddress.IPv4Address(response.read(64).decode("ascii").strip())
                        if ip.is_global and not ip.is_multicast:
                            return str(ip)
                finally:
                    response.close()
        except (OSError, ValueError, IndexError, urllib3.exceptions.HTTPError):
            continue
    raise NetworkUnavailable()


class NetworkUnavailable(Exception):
    pass


def plain(path):
    info = path.lstat()
    if path.is_symlink() or getattr(info, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT:
        raise ValueError()
    return info


def save(path, obj):
    tmp = path.with_suffix(".partial")
    tmp.unlink(missing_ok=True)
    with tmp.open("x", encoding="utf8") as stream:
        json.dump(obj, stream, separators=(",", ":"))
    tmp.replace(path)


def load(path):
    if path.exists() and plain(path).st_size <= 4096:
        return json.loads(path.read_bytes())
    return {}


def check_url(url, media=False):
    parts = urlsplit(url)
    host = parts.hostname or ""
    if (parts.scheme != "https" or parts.port not in (None, 443) or parts.username is not None
            or "\\" in url or any(ord(c) <= 32 for c in url)):
        raise ValueError()
    if host != API and not (media and (host.endswith((".wmpvp.com", ".wanmei.com")) or
                                      host == "pvp-demo-bj.oss-cn-beijing.aliyuncs.com")):
        raise ValueError()
    return host


class Transport:
    """Only permit the library's expected API calls. Never inherit proxy creds or follow API redirects."""
    RequestException = requests.RequestException

    def __init__(self):
        self.client = requests.Session()
        self.client.trust_env = False
        self.valid_list = False
        self.public_ip = None
        self.page = 1

    def request(self, method, url, **kw):
        check_url(url)
        time.sleep(.45)
        try:
            response = self.client.request(method, url, allow_redirects=False, **kw)
        except requests.RequestException:
            # Do not let the library silently turn network failures into an empty season.
            raise ValueError() from None
        if response.status_code in (401, 403):
            raise Auth()
        if response.status_code == 429:
            raise RateLimit()
        if response.status_code != 200:
            raise ValueError()
        data = response.json()
        if not isinstance(data, dict):
            raise ValueError()
        message = str(data.get("msg") or data.get("message") or "").lower()
        if (str(data.get("code")) in ("401", "403") or
                any(s in message for s in ("重新登录", "未登录", "登录失效", "登录过期", "token expired", "invalid token"))):
            raise Auth()
        payload = data.get("data")
        # A list may be readable even when the platform withholds all reports.
        # Stop once, without poisoning per-match retry records or inferring 0K.
        if url.endswith("/match-api/report") and str(data.get("code")) == "901" and not payload:
            raise ReportUnavailable()
        if payload is None or (not payload and str(data.get("code", 0)) not in ("0", "200")):
            raise ValueError()
        if url.endswith(("/recent-ladder-score-list", "/match-list")) and isinstance(payload, list):
            self.valid_list = True
        return response

    def get(self, url, **kw):
        # Library 1.3 only exposes page_size. Supply the ordinary page field
        # on the season list only, leaving all authentication to the library.
        if self.page > 1 and url == "https://" + API + "/user-info/match-list":
            params = kw["params"]
            if params.get("page") != "1":
                raise ValueError()
            kw["params"] = dict(params, page=str(self.page))
        return self.request("GET", url, **kw)

    def post(self, url, **kw):
        return self.request("POST", url, **kw)

    def address(self):
        if not self.public_ip:
            for url in ("https://api.ipify.org/", "https://ifconfig.me/ip"):
                try:
                    with requests.Session() as client:
                        client.trust_env = False
                        with client.get(url, allow_redirects=False, timeout=8) as response:
                            ip = ipaddress.ip_address(response.text.strip())
                            if response.status_code == 200 and ip.version == 4 and ip.is_global and not ip.is_multicast:
                                self.public_ip = str(ip)
                                break
                except (requests.RequestException, ValueError):
                    continue
        if not self.public_ip:
            self.public_ip = ipv4_address()
        return self.public_ip

    def transfer(self, url, headers, path, secret):
        check_url(url)
        time.sleep(.85)
        with requests.Session() as client:
            client.trust_env = False
            for step in range(5):
                host = check_url(url, media=True)
                if host != API and (secret in unquote(url) or "access_token" in unquote(url).lower()):
                    raise ValueError()
                client.cookies.clear()
                with client.get(url, headers=headers if not step else {}, timeout=(10, 25),
                                stream=True, allow_redirects=False) as response:
                    if response.is_redirect:
                        url = urljoin(url, response.headers["Location"])
                        continue
                    if response.status_code in (404, 410):
                        raise Expired()
                    if response.status_code == 429:
                        raise RateLimit()
                    if not step and response.status_code == 401:
                        raise Auth()
                    if response.status_code != 200 or int(response.headers.get("Content-Length", 0)) > GIB:
                        raise ValueError()
                    hasher = hashlib.sha256()
                    with path.open("xb") as stream:
                        for chunk in response.iter_content(256 * 1024):
                            if stream.tell() + len(chunk) > GIB:
                                raise ValueError()
                            stream.write(chunk)
                            hasher.update(chunk)
                    # Some API errors arrive with HTTP 200. Do not infer that
                    # a demo is gone from a timeout, HTML, or an arbitrary JSON error.
                    if not step and path.stat().st_size <= 8192:
                        check_download_reply(path.read_bytes())
                    return hasher.hexdigest().upper()
            raise ValueError()


def check_download_reply(raw):
    if not raw.lstrip().startswith(b"{"):
        return
    doc = json.loads(raw)
    if not isinstance(doc, dict):
        raise ValueError()
    code = str(doc.get("code"))
    message = str(doc.get("msg") or doc.get("message") or "").lower()
    if code in ("401", "403") or any(x in message for x in ("未登录", "登录过期", "登录失效", "invalid token", "token expired")):
        raise Auth()
    if code == "429" or any(x in message for x in ("频繁", "限流", "too many requests")):
        raise RateLimit()
    if code == "100" and "not found" in message:
        raise Expired()
    raise ValueError()


def extension(path):
    size = plain(path).st_size
    if not 16 <= size <= GIB:
        raise ValueError()
    with path.open("rb") as stream:
        header = stream.read(8)
        if header == MAGIC:
            return ".dem"
        if header[:4] != b"PK\x03\x04":
            raise ValueError()
        # Bound central directory allocations before constructing a ZipFile.
        stream.seek(max(0, size - 65557))
        tail = stream.read()
        offset = tail.rfind(b"PK\x05\x06")
        if offset < 0 or len(tail) - offset < 22:
            raise ValueError()
        count, length, start = struct.unpack_from("<HII", tail, offset + 10)
        if count > 4096 or length > 4 * 1024 * 1024 or start + length != size - len(tail) + offset:
            raise ValueError()
    with zipfile.ZipFile(path) as archive:
        demo, = [item for item in archive.infolist() if item.filename.lower().endswith(".dem")]
        if not 16 <= demo.file_size <= GIB or demo.flag_bits & 1:
            raise ValueError()
        with archive.open(demo) as stream:
            if stream.read(8) != MAGIC:
                raise ValueError()
            # Read through EOF for CRC, never extract using an archive name.
            while stream.read(512 * 1024):
                pass
    return ".zip"


# The video service retains a small set of round clips independently of the Demo.
# It has its own session and must never receive the game-platform token.
MOMENT_LIST = "https://appactivity.wmpvp.com/steamcn/video/getPerfectList"
MOMENT_CDN = "highlights.wmpvp.com"


def read_moments(player, check):
    seen = set()
    with requests.Session() as client:
        client.trust_env = False
        for number in range(1, MAX_PAGES + 1):
            check()
            time.sleep(1)
            client.cookies.clear()
            with client.get(MOMENT_LIST, params=dict(toSteamId=player, pageNum=number, pageSize=20),
                            allow_redirects=False, stream=True, timeout=(8, 16)) as response:
                if response.status_code == 429:
                    raise RateLimit()
                if response.status_code != 200:
                    raise ValueError()
                data = json.loads(response.raw.read(4 * 1024 * 1024, decode_content=True))
            if data.get("code") != 1:
                raise ValueError()
            page = data["result"]["userVideoList"]
            if not isinstance(page, list) or len(page) > 20:
                raise ValueError()
            fresh = [x for x in page if x.get("vid") and x["vid"] not in seen]
            if not fresh:
                break
            seen.update(x["vid"] for x in fresh)
            yield fresh
            if len(page) < 20:
                break


def moment_ms(item):
    raw = str(item.get("matchTime", ""))
    if re.fullmatch(r"[0-9]{10}|[0-9]{13}", raw):
        return int(raw) * (1000 if len(raw) == 10 else 1)
    return 0


def moment_url(url):
    if not isinstance(url, str) or not url or len(url) > 2048:
        return False
    parts = urlsplit(url)
    return (check_url(url, media=True) == MOMENT_CDN and not parts.query and not parts.fragment
            and "access_token" not in unquote(url).lower())


def pick_moment(item, player, eligible):
    ident = key(item.get("matchId"))
    r = eligible.get(ident)
    if not r or r.get("incomplete") or item.get("album") is not False or item.get("videoStatus") != 2 or item.get("platform") != 2:
        return None
    if (str(item.get("viewSteamId") or "") not in ("", "0", player) or item.get("mapName") != r["map"]
            or not 0 <= moment_ms(item) - r["ms"] <= 3 * 3600000):
        return None
    number, kills = item["matchRound"], item["killCount"]
    if type(number) is not int or not 1 <= number <= 1000 or type(kills) is not int or not 3 <= kills <= 5:
        return None
    if not r[("three", "four", "five")[kills - 3]]:
        return None
    choices = []
    for version in (item.get("videoInfo") or {}).get("playInfoList") or []:
        url = version.get("playURL")
        if not url or version.get("format") != "mp4":
            continue
        if not moment_url(url):
            continue
        seconds = float(version["duration"])
        size = version["size"]
        if not 1 <= seconds <= 179 or type(size) is not int or not 4096 <= size <= 256 * 1024 * 1024:
            continue
        choices.append((int(version["height"]), int(version["width"]), size, seconds, url))
    if choices:
        return ident, number, kills, max(choices)


def fetch_moment(url, size, temp, check):
    if not moment_url(url):
        raise ValueError()
    check()
    time.sleep(.75)
    with requests.Session() as client:
        client.trust_env = False
        # Cross-origin links from the video list require the list origin. No query or account headers.
        headers = {"Referer": "https://" + urlsplit(MOMENT_LIST).netloc + "/"}
        with client.get(url, headers=headers, timeout=(8, 24), allow_redirects=False, stream=True) as response:
            if response.status_code == 429:
                raise RateLimit()
            if response.status_code != 200 or int(response.headers.get("Content-Length", size)) != size:
                raise ValueError()
            h = hashlib.sha256()
            with temp.open("xb") as stream:
                for chunk in response.iter_content(256 * 1024):
                    check()
                    if stream.tell() + len(chunk) > size:
                        raise ValueError()
                    stream.write(chunk)
                    h.update(chunk)
                if stream.tell() != size:
                    raise ValueError()
    with temp.open("rb") as stream:
        if stream.read(8)[4:] != b"ftyp":
            raise ValueError()
    return h.hexdigest().upper()


def moment_name(r, number, kills):
    if (type(number) is not int or not 1 <= number <= 1000 or type(kills) is not int or not 3 <= kills <= 5
            or not re.fullmatch("[a-z0-9_-]{1,56}", r["map"])):
        raise ValueError()
    stamp = dt.datetime.fromtimestamp(r["ms"] / 1000).strftime("%Y-%m-%d %H-%M-%S-%f")[:-3]
    return f'{stamp}_{r["map"]}_R{number:02d}_{kills}K.mp4'


def validate_rounds(r, rounds):
    if not 1 <= len(rounds) <= 10 or r.get("incomplete"):
        raise ValueError()
    if any(sum(k == i for _, k in rounds) > r[name] for i, name in enumerate(("three", "four", "five"), 3)):
        raise ValueError()
    if len(set(n for n, _ in rounds)) != len(rounds):
        raise ValueError()


def cached_moments(index, r):
    if plain(index).st_size > 8192:
        raise ValueError()
    doc = json.loads(index.read_bytes())
    clips = doc["clips"]
    if doc.get("version") != 1 or doc.get("key") != r["key"] or not isinstance(clips, list):
        raise ValueError()
    validate_rounds(r, [(c["round"], c["kills"]) for c in clips])
    for c in clips:
        name = moment_name(r, c["round"], c["kills"])
        if (name != c["file"] or not 4096 <= c["size"] <= 256 * 1024 * 1024 or
                not re.fullmatch("[A-F0-9]{64}", c["sha256"]) or not 1 <= c["duration"] <= 179 or
                plain(index.parent / name).st_size != c["size"]):
            raise ValueError()
    # The gallery worker verifies the media and hashes on first import.
    return len(clips)


def install_moment(temp, output):
    if os.name == "nt":
        temp.rename(output)  # Windows rename fails if another file appeared.
    else:
        os.link(temp, output)
        temp.unlink()


def download_moments(index, r, rounds, work, check):
    validate_rounds(r, [(n, k) for n, k, _ in rounds])
    clips = []
    for number, kills, (_, _, size, seconds, url) in rounds:
        check()
        if shutil.disk_usage(work).free < 14 * GIB + size:
            raise Disk()
        name = moment_name(r, number, kills)
        output = index.parent / name
        temp = work / "clip.part"
        checksum = fetch_moment(url, size, temp, check)
        check()
        if output.exists():
            # An interruption can leave a completed clip without an index.
            # Only reuse an exact match. Never overwrite the user's file.
            if plain(output).st_size != size:
                raise ValueError()
            h = hashlib.sha256()
            with output.open("rb") as stream:
                for block in iter(lambda: stream.read(1024 * 1024), b""):
                    check()
                    h.update(block)
            if h.hexdigest().upper() != checksum:
                raise ValueError()
            temp.unlink()
        else:
            install_moment(temp, output)
        clips.append(dict(file=name, round=number, kills=kills, size=size, sha256=checksum, duration=seconds))
    check()
    receipt = work / "receipt.json"
    save(receipt, dict(version=1, key=r["key"], clips=clips))
    install_moment(receipt, index)
    return len(clips)


def import_moments(root, player, eligible, check, stats):
    if not root.is_absolute() or root.name != "完美时刻" or root.parent.name != "CS2 Highlights" or ".." in root.parts:
        raise ValueError()
    for parent in reversed(root.parents):
        plain(parent)
    root.mkdir(exist_ok=True)
    plain(root)
    scratch = root.parent / ".work" / "history"
    for folder in (scratch.parent, scratch):
        folder.mkdir(exist_ok=True)
        plain(folder)
    pending = {}
    for ident, r in eligible.items():
        check()
        index = root / (digest(player + ident) + ".json")
        if r.get("incomplete"):
            continue
        if not index.exists():
            pending[ident] = r
            continue
        try:
            stats["momentRounds"] += cached_moments(index, r)
            stats["moments"] += 1
        except (ValueError, KeyError, TypeError, OSError, AttributeError):
            stats["momentFailed"] += 1
    if not pending:
        return False
    wanted = {}
    earliest = min(r["ms"] for r in pending.values())
    for page in read_moments(player, check):
        for item in page:
            try:
                match = pick_moment(item, player, pending)
                if match:
                    ident, number, kills, play = match
                    wanted.setdefault(ident, {}).setdefault(number, []).append((kills, play))
            except (TypeError, ValueError, AttributeError, KeyError, OverflowError):
                continue
        if all(0 < moment_ms(item) < earliest - 86400000 for item in page):
            break
    saved = 0
    for ident in sorted(wanted, key=lambda k: -pending[k]["ms"]):
        check()
        if saved >= MAX_FILES:
            return True
        rounds = sorted((n, *max(options)) for n, options in wanted[ident].items()
                        if len({k for k, _ in options}) == 1)
        index = root / (digest(player + ident) + ".json")
        # This directory is covered by the existing crash cleanup on the next idle run.
        work = scratch / uuid.uuid4().hex
        work.mkdir()
        try:
            stats["momentRounds"] += download_moments(index, pending[ident], rounds, work, check)
            stats["moments"] += 1
            saved += 1
        except (ValueError, KeyError, TypeError, OSError, requests.RequestException):
            stats["momentFailed"] += 1
            if stats["momentFailed"] >= MAX_FILES:
                break
        finally:
            shutil.rmtree(work, ignore_errors=True)
    return False


class Batch:
    def __init__(self, root, request, pwa, transport):
        self.root, self.pwa, self.transport = root, pwa, transport
        self.player, self.token = request["steamId"], request["token"]
        self.nonce = request["request"]
        self.start, self.end = request["from"], request["through"]
        self.temp = Path(request["temp"]) / "download.part"
        self.moment_root = Path(request["momentRoot"]) if request.get("momentRoot") else None
        self.heat_root = Path(request["heatRoot"]) if request.get("heatRoot") else None
        self.files, self.reports = root / "perfect-import", root / "pw-reports"
        self.stats = dict(request=self.nonce, found=0, checkedMatches=0, eligible=0, downloaded=0,
                          expired=0, failed=0, limited=False)
        self.stats["verified"] = 0
        self.documented = {}
        self.scores = {}
        self.conflicts = set()
        self.blocked = False
        self.fetched = 0

    def check(self):
        try:
            marker = (self.root / "pw-sync.request").read_text(encoding="utf8")
        except FileNotFoundError:
            raise Cancelled() from None
        if marker != self.nonce:
            raise Cancelled()

    def publish(self, state):
        self.check()
        self.stats.update(state=state, updatedAt=dt.datetime.now(dt.timezone.utc).isoformat())
        save(self.root / "pw-sync.json", self.stats)

    def limit(self, reason):
        self.stats["limited"] = True
        self.stats.setdefault("limitReason", reason)

    def inside(self, ms):
        return self.start <= ms <= self.end

    def add(self, rows):
        seen = set()
        for row in rows:
            ms = list_stamp(row)
            mid = next((str(row[k]) for k in ("match", "match_id", "matchId", "matchid", "short_match_id")
                        if row.get(k)), "")
            try:
                ident = key(mid)
            except ValueError:
                self.limit("missing-id")
                continue
            seen.add(ident)
            if ms and not self.inside(ms):
                continue
            full = season_record(row, ident, self.player)
            if full:
                if ident in self.scores and full != self.scores[ident]:
                    self.conflicts.add(ident)
                self.scores[ident] = full
            # Sparse recent-ladder rows must never obscure a verified season score.
            if full or ident not in self.documented or not self.documented[ident][0]:
                self.documented[ident] = (ms, mid, row)
        return seen

    def season(self, name, count):
        seen = set()
        try:
            for page in range(1, MAX_PAGES + 1):
                self.check()
                self.transport.page = page
                rows = self.pwa.get_match_list_records(self.player, self.token, size=PAGE, season=name)
                if not rows:
                    if count is not None and len(seen) < count:
                        self.limit("short-list")
                    break
                ids = self.add(rows)
                if not ids - seen:
                    # Some deployments ignore page. Never spin on the same response.
                    self.limit("repeated-page")
                    break
                seen.update(ids)
                if all(0 < list_stamp(r) < self.start for r in rows):
                    return True, True
                if count is not None and len(seen) >= count:
                    break
            else:
                self.limit("page-limit")
        finally:
            self.transport.page = 1
        return bool(seen), False

    def scan(self):
        args = self.player, self.token
        successful = False
        try:
            # The lightweight recent feed only accepts a short page. Full
            # pagination and per-player scores come from the season feed.
            rows = self.pwa.get_match_list_records(*args, size=10, max_seasons=1)
            self.add(rows)
            successful = bool(rows) or self.transport.valid_list
        except (Auth, RateLimit, Cancelled):
            raise
        except Exception:
            self.limit("recent-unavailable")
        try:
            seasons = self.pwa.get_candidate_season_records(*args, max_seasons=5)
        except (Auth, RateLimit, Cancelled):
            raise
        except Exception:
            seasons = []
        if not seasons:
            self.limit("seasons-unavailable")
        for season in seasons:
            self.check()
            try:
                name = str(season["season"])
                count = int(season["match_count"]) if "match_count" in season else None
                end = str(season.get("end_time") or season.get("season_end_time") or "")
                if re.fullmatch(r"\d{4}-\d\d-\d\d \d\d:\d\d:\d\d", end):
                    if dt.datetime.fromisoformat(end).timestamp() * 1000 < self.start:
                        break
                if count == 0:
                    continue
                received, older = self.season(name, count)
                successful |= received
                if older:
                    break
            except (Auth, RateLimit, Cancelled):
                raise
            except Exception:
                self.limit("season-unavailable")
        else:
            if len(seasons) == 5:
                self.limit("season-limit")
        if not successful:
            raise ValueError()
        self.stats["found"] = len(self.documented)

    def report(self, ident, mid, summary):
        path = self.reports / (digest(self.player + ident) + ".json")
        cached = load(path)
        if ident in self.conflicts:
            raise ValueError()
        if ident in self.scores:
            result = self.scores[ident]
            # Preserve a local report if it disagrees with the online row.
            if cached and (cached.get("key") != ident or cached.get("map") != result["map"] or
                    not cached.get("incomplete", False) and any(
                        cached.get(k) != result[k] for k in ("three", "four", "five"))):
                raise ValueError()
            if not cached or cached.get("online") and cached != result:
                self.check()
                save(path, result)
            return result
        if cached.get("key") == ident and cached.get("online") in (1, 2):
            if not self.inside(cached["ms"]):
                return None
            if cached["online"] == 2 and cached.get("expired"):
                # Migrate season-only records saved before video and demo
                # availability were separated, including sparse recent lists.
                cached.update(expired=False, videoExpired=True, available=True)
                self.check()
                save(path, cached)
            if cached["available"] or cached["expired"] or time.time() - path.stat().st_mtime < 21600:
                return cached
        if self.blocked or self.fetched >= MAX_REPORTS:
            raise ReportUnavailable()
        self.fetched += 1
        info = self.pwa.fetch_match_report(mid, self.player, self.token)
        report = info["report"]
        if key(report.get("match_id") or info.get("match_id") or mid) != ident:
            raise ValueError()
        ms = stamp(report) or stamp(summary)
        if not ms:
            raise ValueError()
        if not self.inside(ms):
            return None
        row, = [r for r in report["players"]
                if any(str(r.get(k)) == self.player for k in ("steam_id", "user_id", "uid"))]
        stats = ("three_kill", "four_kill", "five_kill")
        fields = [str(row.get(k, 0)) for k in stats]
        incomplete = any(k not in row for k in stats)
        if incomplete and not any(int(n) > 0 for n in fields):
            raise ValueError()
        name = str(report.get("map") or summary.get("map") or "").lower()
        if not all(re.fullmatch("[0-9]{1,3}", v) for v in fields) or not re.fullmatch("[a-z0-9_-]{1,56}", name):
            raise ValueError()
        demo = info.get("demo_info") or {}
        expired = str(demo.get("expired")).lower() in ("true", "1")
        available = not (expired or str(demo.get("is_disabled")).lower() in ("true", "1") or
                         any(str(demo.get(k)).lower() in ("false", "0") for k in ("demo_is_available", "has_demo")))
        result = dict(online=1, key=ident, ms=ms, start=dt.datetime.fromtimestamp(ms/1000, dt.timezone.utc).isoformat(),
                      map=name, three=int(fields[0]), four=int(fields[1]), five=int(fields[2]),
                      available=available, expired=expired, incomplete=incomplete)
        self.check()
        save(path, result)
        return result

    def download(self, ident, mid, summary, r, inbox=None):
        if shutil.disk_usage(self.files).free < 14 * GIB:
            raise Disk()
        self.publish("downloading")
        ip = self.transport.address()
        result = summary.get("match_result") or {}
        cup = (result.get("match_start") or {}).get("cup_id") or result.get("cup_id") or summary.get("cup_id")
        url = self.pwa.get_demo_url(mid, self.token, cup_id=int(cup or 0))
        headers = self.pwa.build_download_headers(self.player, public_ip=ip)
        try:
            checksum = self.transport.transfer(url, headers, self.temp, self.token)
            target = (inbox or self.files) / (ident + extension(self.temp))
            self.check()
            if os.path.lexists(target):
                raise ValueError()
            # Only a download we just installed can own a retention receipt. An
            # existing file or a crash before publication leaves the file unmanaged.
            info = plain(self.temp)
            if inbox:
                # Stage the receipt first. A cancelled batch can finish the pair
                # on the next pass. Neither file enters the recording library.
                receipt = inbox / (ident + ".ready")
                save(receipt, dict(version=1, key=ident, extension=target.suffix,
                                   size=info.st_size, sha256=checksum))
                self.check()
                install_moment(self.temp, target)
                install_moment(receipt, inbox / (ident + ".json"))
                self.stats["heatDownloaded"] += 1
                return True
            self.temp.rename(target)
            self.stats["downloaded"] += 1
            try:
                directory = self.root / "pw-downloads"
                directory.mkdir(exist_ok=True)
                plain(directory)
                save(directory / (digest(self.player + ident) + ".json"),
                     dict(version=1, key=ident, extension=target.suffix, sha256=checksum,
                          size=info.st_size, modified=info.st_mtime_ns // 100, start=r["start"]))
            except (OSError, ValueError):
                pass  # A saved replay without a receipt is protected from automatic cleanup.
            return True
        finally:
            self.temp.unlink(missing_ok=True)

    def stage_heat(self, candidates, budget):
        # Include zero-highlight games to avoid biasing the spatial distribution.
        root = self.heat_root
        if root != self.root / "heat-v1" / digest(self.player):
            raise ValueError()
        inbox, retry = root / "inbox", root / "miss"
        for path in (root.parent, root, inbox, retry):
            path.mkdir(exist_ok=True)
            plain(path)
        tracked = {}
        manifest = root / "index.json"
        if manifest.exists():
            if plain(manifest).st_size > 32 << 20:
                raise ValueError()
            data = json.loads(manifest.read_bytes())
            if data["version"] != 1:
                raise ValueError()
            tracked = {r["report"]: r["blob"] for r in data["matches"] if r["ticks"] > 0 and r.get("report")}
        self.stats.update(heatReady=0, heatDownloaded=0, heatExpired=0, heatFailed=0)
        attempts = 0
        for ident, mid, summary, r in candidates:
            self.check()
            if ident in tracked:
                # The original temporary Demo was retired. Only skip the
                # download if the corresponding contribution still exists.
                blob = tracked[ident]
                if not isinstance(blob, str) or not re.fullmatch("[A-F0-9]{64}", blob):
                    raise ValueError()
                path = root / (blob + ".br")
                if os.path.lexists(path):
                    info = plain(path)
                    if (stat.S_ISREG(info.st_mode) and 0 < info.st_size <= 5 << 20 and
                            hashlib.sha256(path.read_bytes()).hexdigest().upper() == blob):
                        self.stats["heatReady"] += 1
                        continue
            if (inbox / (ident + ".json")).exists():
                continue
            pending = inbox / (ident + ".ready")
            staged = load(pending)
            suffix = staged.get("extension")
            if staged.get("key") == ident and suffix in (".zip", ".dem") and (inbox / (ident + suffix)).exists():
                install_moment(pending, inbox / (ident + ".json"))
                continue
            if any(os.path.lexists(d / (ident + ext)) for d in (inbox, self.files) for ext in (".zip", ".dem")):
                continue
            path = retry / (ident + ".json")
            last = load(path)
            if last.get("request") == self.nonce and last.get("until", 0) > time.time():
                self.stats["heatExpired" if last.get("result") == "expired" else "heatFailed"] += 1
                continue
            if budget == 0 or attempts >= MAX_ATTEMPTS:
                return True
            attempts += 1
            try:
                self.download(ident, mid, summary, r, inbox)
                budget -= 1
            except (Disk, Auth, RateLimit, Cancelled, NetworkUnavailable, requests.RequestException):
                raise
            except Exception as error:
                expired = isinstance(error, Expired)
                self.stats["heatExpired" if expired else "heatFailed"] += 1
                self.remember_result(path, "expired" if expired else "failed", r["ms"])
                if not expired:
                    budget -= 1
        return False

    def run(self):
        self.publish("scanning")
        for folder in (self.files, self.reports):
            folder.mkdir(exist_ok=True)
            plain(folder)
        self.scan()
        self.publish("scanning")
        # Index every available scoreboard before the per-batch download limit.
        # One unavailable report must not hide independent, verifiable matches.
        failures = self.root / "pw-sync-retry"
        failures.mkdir(exist_ok=True)
        plain(failures)
        pending = []
        heat = []
        unavailable = {}
        more_reports = False
        for ident, (_, mid, summary) in sorted(self.documented.items(), key=lambda pair: -pair[1][0]):
            self.check()
            path = failures / (digest(self.player + ident) + ".json")
            last = load(path)
            recent = last.get("request") == self.nonce and last.get("until", 0) > time.time()
            if recent and last.get("phase") == "report" and ident not in self.scores:
                self.stats["failed"] += 1
                self.stats["checkedMatches"] += 1
                continue
            try:
                r = self.report(ident, mid, summary)
            except (Disk, Auth, RateLimit, Cancelled):
                raise
            except ReportUnavailable:
                if self.fetched >= MAX_REPORTS and not self.blocked:
                    more_reports = True
                else:
                    self.blocked = True
                continue
            except Exception:
                self.stats["failed"] += 1
                self.stats["checkedMatches"] += 1
                save(path, dict(request=self.nonce, until=time.time() + 21600, phase="report"))
                continue
            if r is None:
                self.stats["found"] -= 1
                continue
            self.stats["verified"] += 1
            self.stats["checkedMatches"] += 1
            eligible = r["three"] or r["four"] or r["five"]
            if eligible:
                self.stats["eligible"] += 1
                if any(f.exists() and plain(f).st_size >= 16 for f in
                       [self.files / (ident + suffix) for suffix in (".dem", ".zip")]):
                    self.stats["downloaded"] += 1
                elif r["expired"]:
                    self.stats["expired"] += 1
                    unavailable[ident] = r
                elif recent and last.get("phase") == "download" and last.get("result") in ("expired", "failed"):
                    self.stats[last["result"]] += 1
                    if last["result"] == "expired":
                        unavailable[ident] = r
                    continue
                elif not r["available"]:
                    self.stats["failed"] += 1
                else:
                    pending.append((ident, mid, summary, r, path))
            elif self.heat_root and r.get("available") and not r.get("expired") and not r.get("incomplete"):
                heat.append((ident, mid, summary, r))
            # Legacy failed lookups did not record a phase. They are obsolete
            # once the account and match have been verified from current data.
            if last:
                path.unlink(missing_ok=True)
            if self.stats["verified"] % 50 == 0:
                self.publish("scanning")
        self.publish("scanning")
        # A missing resource is cheap to check and should not consume one
        # of the three file slots. Bound the total number of API requests too.
        files = 0
        for index, (ident, mid, summary, r, path) in enumerate(pending):
            if index >= MAX_ATTEMPTS or files >= MAX_FILES:
                return "paused"
            self.check()
            files += 1
            try:
                self.download(ident, mid, summary, r)
            except (Disk, Auth, RateLimit, Cancelled, NetworkUnavailable):
                raise
            except Exception as error:
                result = "expired" if isinstance(error, Expired) else "failed"
                self.stats[result] += 1
                if result == "failed":
                    self.stats["issue"] = "download"
                else:
                    files -= 1
                    unavailable[ident] = r
                self.remember_result(path, result, r["ms"])
        if more_reports:
            return "paused"
        # A failure of the optional video service cannot turn a successful Demo
        # sync into an authentication error or alter the replay retry ledger.
        if self.moment_root and unavailable:
            self.stats.update(moments=0, momentRounds=0, momentFailed=0)
            try:
                if import_moments(self.moment_root, self.player, unavailable, self.check, self.stats):
                    return "paused"
            except Cancelled:
                raise
            except Disk:
                self.stats["momentIssue"] = "disk"
            except RateLimit:
                self.stats["momentIssue"] = "rate"
            except Exception:
                self.stats["momentIssue"] = "unavailable"
        if heat and not self.blocked and self.stats.get("momentIssue") != "rate":
            try:
                if self.stage_heat(heat, MAX_FILES - files):
                    return "paused"
            except Cancelled:
                raise
            except Disk:
                self.stats["heatIssue"] = "disk"
            except RateLimit:
                self.stats["heatIssue"] = "rate"
            except Auth:
                self.stats["heatIssue"] = "auth"
            except Exception:
                self.stats["heatIssue"] = "unavailable"
        if self.blocked:
            self.stats.setdefault("issue", "report901")
            return "partial" if self.stats["verified"] else "error"
        if self.stats["verified"] < self.stats["found"]:
            self.stats.setdefault("issue", "reports")
            return "partial"
        return "complete" if self.stats["found"] else "empty"

    def remember_result(self, path, result, ms):
        now = time.time()
        # Keep old, confirmed misses out of routine six-hour checks. A manual
        # sync can always make a fresh request using a new request id.
        older = self.end - ms >= 14 * 86400000
        ttl = 7 * 86400 if result == "expired" and older else 21600
        save(path, dict(request=self.nonce, until=now + ttl, phase="download", result=result,
                        checkedAt=int(now), source="demo"))

    def execute(self):
        try:
            state = self.run()
        except (NetworkUnavailable, requests.RequestException):
            self.stats["issue"] = "network"
            state = "error"
        except Auth:
            state = "auth"
        except Disk:
            state = "disk"
        except Cancelled:
            return
        except Exception:
            state = "error"
        try:
            self.publish(state)
        except Cancelled:
            pass


def main():
    logging.disable(logging.CRITICAL)
    sys.stdout = sys.stderr = open(os.devnull, "w")
    from cs_demo_downloader.core import downloader_pwa as pwa
    transport = Transport()
    pwa.requests = transport
    request = json.loads(sys.stdin.buffer.read(8192))
    Batch(Path.cwd(), request, pwa, transport).execute()


if __name__ == "__main__":
    main()
