"""Private FACEIT 5v5 feed. Public results never become coordinate samples."""
from collections import defaultdict
from datetime import date, datetime, timezone, timedelta
import fcntl
import gzip
import os
from pathlib import Path
import re
import subprocess
import sys
import tempfile
import time

import requests
from events import document, one
from online import MAP, UUID, encoded, replace, require, sha
from publish import BAD, install, read, sample_id

NICKS = {'donk': 'donk666'}
LADDER = 'FACEIT 5v5'
QUEUE = re.compile(r'CS2 (?:5v5 (?:EU|NA|SA|SEA|OCE)(?: - default)?|(?:EU|NA) Challenger Queue)')
ROOM = re.compile(r'https://www\.faceit\.com/en/cs2/room/(1-' + UUID.pattern + ')')
MAX_SIZE = 2**31-1


def profile(page, name, actors):
    doc = document(page)
    steam = {m[1] for link in doc.xpath('//a/@href')
             if (m := re.fullmatch(r'https://steamcommunity\.com/profiles/(\d{17})/?', link.strip()))}
    account = sha(('cs2-heat-roster-v1:' + one(list(steam), 'account')).encode())
    require(actors.get(account, [None])[0] == name, 'wrong Steam account')
    title = doc.xpath('string(//title)').split()
    require(title[:2] and title[0].casefold() == NICKS.get(name, name).casefold() and
            title[1:4] == ['CS2', 'Match', 'History'], 'profile title')
    games = {}
    for row in doc.xpath('//tr[td]'):
        cells = row.xpath('./td')
        if len(cells) != 13:
            continue
        fields = [' '.join(c.text_content().split()) for c in cells]
        if not QUEUE.fullmatch(fields[2]) or not any(
                ref.endswith('?org=FACEIT') for ref in cells[2].xpath('.//a/@href')):
            continue  # Hubs, FPL, cups, open qualifiers and unknown queues.
        match = ROOM.fullmatch(one(cells[0].xpath('.//a/@href'), 'room'))
        code = one(cells[3].xpath('.//a/@href'), 'map').partition('?map=')[2]
        day = date.fromisoformat(fields[1])
        require(MAP.fullmatch(code) and match and match[1] not in games and
                date(2023, 9, 27) <= day <= datetime.now(timezone.utc).date()+timedelta(days=1), 'invalid match')
        us, them = map(int, fields[4].split('/'))
        lo, hi = sorted([us, them])
        k, d = int(fields[5]), int(fields[7])
        if not ((hi == 13 and 0 <= lo <= 11) or
                (hi >= 16 and (hi-13) % 3 == 0 and 2 <= hi-lo <= 4)):
            continue  # forfeits, abandons, non-MR12
        require(hi+lo <= 128 and 0 <= k <= min(200, (hi+lo)*5) and 0 <= d <= hi+lo and
                int(fields[8]) == k-d, 'scoreboard')
        games[match[1]] = dict(date=str(day), map=code, score=[lo, hi], win=us>them, kills=k, deaths=d)
    require(len(games) <= 100 and len(doc.xpath('//tr[td]')) > 0, 'match list')
    return games


def summaries(games):
    result = []
    for name, records in sorted(games.items()):
        grouped = defaultdict(list)
        for row in records.values():
            grouped[row['map']].append(row)
        for code, rows in sorted(grouped.items()):
            dates = sorted(r['date'] for r in rows)
            result.append(dict(name=name, map=code, first=dates[0], last=dates[-1], games=len(rows),
                               wins=sum(r['win'] for r in rows), kills=sum(r['kills'] for r in rows),
                               deaths=sum(r['deaths'] for r in rows)))
    return result


def read_profile(name):
    nick = NICKS.get(name, name)
    require(re.fullmatch(r'[a-zA-Z0-9_.-]{1,20}', nick), 'alias')
    # One public profile per timer invocation, hours apart. No room crawling.
    url = 'https://faceitanalyser.com/matches/' + nick + '/cs2'
    with requests.get(url, stream=True, allow_redirects=False, timeout=(8, 30),
                      headers={'Accept-Encoding': 'gzip, deflate', 'User-Agent': 'CS2Highlights/1.0'}) as r:
        require(r.status_code == 200, 'match history unavailable')
        data = bytearray()
        for block in r.iter_content(65536):
            data.extend(block)
            require(len(data) <= 2**20, 'oversized history')
    if data.startswith(b'\x28\xb5\x2f\xfd'):
        # A cached page can still arrive in zstd format.
        with tempfile.TemporaryFile() as file:
            file.write(data)
            file.seek(0)
            with subprocess.Popen(['zstd', '-qdc', '-M32MB'], stdin=file, stdout=subprocess.PIPE) as p:
                data = p.stdout.read(2**20+1)
                require(len(data) <= 2**20 and p.wait(timeout=10) == 0, 'compressed history')
    return data


def download(room, secrets, stage):
    """Only use an explicitly configured server-side Downloads scope."""
    from urllib.parse import urlsplit
    api = 'https://open.faceit.com'
    with requests.Session() as session:
        session.trust_env = False

        def call(path, key, body=None):
            headers = {'Authorization': 'Bearer ' + secrets[key]}
            with session.request('POST' if body else 'GET', api+path, json=body, headers=headers,
                                 timeout=(8, 25), allow_redirects=False, stream=True) as r:
                require(r.status_code == 200, 'API unavailable')
                import json
                return json.loads(r.raw.read(2**20, decode_content=True))

        meta = call('/data/v4/matches/' + room, 'data')
        require(meta['match_id'] == room and meta['game'] == 'cs2' and
                meta['competition_type'].casefold() == 'matchmaking' and
                meta['status'] == 'FINISHED', 'not matchmaking')
        if not meta.get('demo_url'):
            return None
        resource = one(meta['demo_url'], 'single demo')
        src = urlsplit(resource)
        require(src.scheme == 'https' and src.hostname == 'demos.faceit.com' and
                room in src.path, 'wrong resource')
        signed = call('/download/v2/demos/download', 'downloads', {'resource_url': resource})
        url = signed['payload']['download_url']
        dst = urlsplit(url)
        require(dst.scheme == 'https' and dst.port in (None, 443) and dst.username is None and
                dst.hostname.endswith(('.faceit.com', '.amazonaws.com', '.cloudfront.net')) and
                room in dst.path, 'unexpected storage')
        path = stage/'download'
        with session.get(url, stream=True, allow_redirects=False, timeout=(10, 45)) as r:
            require(r.status_code == 200, 'download failed')
            with path.open('xb') as f:
                for chunk in r.iter_content(262144):
                    require(f.tell()+len(chunk) <= MAX_SIZE, 'file size')
                    f.write(chunk)
        return path


def unpack(path, dest):
    import hashlib
    h = hashlib.sha256()
    require(path.is_file() and not path.is_symlink() and 8 < path.stat().st_size <= MAX_SIZE, 'demo')
    with path.open('rb') as src, dest.open('xb') as out:
        header = src.peek(8)[:8]
        stream = gzip.GzipFile(fileobj=src) if header.startswith(b'\x1f\x8b') else src
        with stream:
            for block in iter(lambda: stream.read(262144), b''):
                require(out.tell()+len(block) <= MAX_SIZE, 'expanded size')
                if out.tell() == 0:
                    require(block.startswith(b'PBDEMS2\0'), 'not a CS2 demo')
                h.update(block)
                out.write(block)
        require(out.tell() > 8, 'empty demo')
    return h.hexdigest()


def verify(raw, expected):
    require(raw['roster'] == 10, 'not ten players')
    found = {}
    for player in raw['players']:
        name, replay = player['key'], player['replay']
        if name not in expected:
            continue
        game = expected[name]
        require(replay['source'] == 'faceit' and replay['map'] == game['map'] and
                sorted(raw['score']) == game['score'] and name not in found and
                len(replay['rounds']) == sum(game['score']) and
                sum(k['valid'] for k in replay['kills']) == game['kills'] and
                sum(e[3] == 1 for e in replay['events']) == game['deaths'], 'scoreboard mismatch')
        found[name] = player
    require(found, 'no verified player')
    return list(found.values())


def parse(root, room, people, work, stage, actors, path):
    import json
    demo = work/(room+'-1-1.dem')
    digest = unpack(path, demo)
    roster = {k: v+[NICKS.get(v[0], v[0])] for k, v in actors.items() if v[0] in people}
    subprocess.run([root/'builder/parse-reference', demo], cwd=work, input=encoded(roster),
                   check=True, timeout=420, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    result = work/'ref.json'
    require(result.stat().st_size <= 32 << 20, 'parse size')
    raw = json.loads(result.read_bytes())
    raw['players'] = verify(raw, people)
    row = people[raw['players'][0]['key']]
    replace(stage/(room+'-'+row['map']+'.json'), encoded(raw))
    source = dict(id=room, map=row['map'], event=LADDER, date=row['date'], month=row['date'][:7],
                  score=row['score'], players=[p['key'] for p in raw['players']], sha256=digest)
    return source, {p['key']:p['team'] for p in raw['players']}


def refresh(root, seed=None):
    with (root/'state/publish.lock').open('a') as lock:
        fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
        current = read(root/'static/catalog.json')
        annual = {k:current['edition'][k] for k in ('year', 'top5')}
        actors = read(root/'state/actors.json')
        ledger = root/'state/faceit.json'
        state = read(ledger, dict(games={}, checked={}, imported={}))
        now = int(time.time())
        games = state['games']
        failures = {}
        oldest = min(annual['top5'], key=lambda n:state['checked'].get(n, 0))
        for name in annual['top5'] if seed else [oldest]:
            if seed and not (seed/(name+'.html')).exists():
                continue
            if not seed and now-max(state['checked'].values(), default=0) < 122:
                break
            state['checked'][name] = now
            try:
                page = (seed/(name+'.html')).read_bytes() if seed else read_profile(name)
                records = profile(page, name, actors)
                existing = games.setdefault(name, {})
                require(all(r not in existing or existing[r] == g for r, g in records.items()), 'changed game')
                games[name] = {**records, **existing}
            except BAD + (subprocess.SubprocessError,) as e:
                failures[name] = type(e).__name__
        for name, rows in games.items():
            # Most recent 50 known ranked matches. Preserve older players'
            # actual date ranges, even if they rarely queue these days.
            games[name] = dict(sorted(rows.items(), key=lambda i:i[1]['date'], reverse=True)[:50])
        replace(ledger, encoded(state))
        rooms = defaultdict(dict)
        for name, rows in games.items():
            for room, game in rows.items():
                require(ROOM.fullmatch('https://www.faceit.com/en/cs2/room/'+room), 'room id')
                rooms[room][name] = game
        secrets = read(root/'state/faceit-access.json', {})
        inbox = root/'faceit-inbox'
        inbox.mkdir(exist_ok=True)
        require(not inbox.is_symlink(), 'inbox')
        ready = {m['id'] for p in current['players'] for m in p['matches'] if m['source'] == LADDER}
        maps, teams, attempts, imported = [], defaultdict(set), 0, {}
        with tempfile.TemporaryDirectory(dir=root/'tmp') as temp:
            stage = Path(temp)
            recent = sorted(rooms.items(), key=lambda item:max(x['date'] for x in item[1].values()), reverse=True)
            for room, people in recent:
                row = next(iter(people.values()))
                if sample_id(room+'-'+row['map']) in ready:
                    continue
                local = next((p for ext in ('.dem', '.dem.gz','-1-1.dem','-1-1.dem.gz')
                              if (p := inbox/(room+ext)).is_file()), None)
                if local is None and (not secrets or (date.today()-date.fromisoformat(row['date'])).days >= 30):
                    continue
                if attempts >= 4:
                    break
                attempts += 1
                with tempfile.TemporaryDirectory(dir=stage) as tmp:
                    work = Path(tmp)
                    try:
                        src = local or download(room, secrets, work)
                        if not src:
                            continue
                        entry, players = parse(root, room, people, work, stage, actors, src)
                        maps.append(entry)
                        for name, team in players.items():
                            teams[name].add(team)
                        imported[room] = entry['sha256']
                    except BAD + (subprocess.SubprocessError,) as ex:
                        failures[room] = type(ex).__name__
                        if local is None:
                            break
            added = install(root, stage, current, annual, maps, teams, summaries(games))
        state['imported'].update(imported)
        replace(ledger, encoded(state))
        report = dict(checkedAt=now, checked=state['checked'], errors=failures, rooms=len(rooms),
                      games={n:len(rs) for n, rs in games.items()}, access=bool(secrets),
                      newLayers=added, attempts=attempts, imported=len(state['imported']))
        replace(root/'state/faceit-status.json', encoded(report))
        return report


if __name__ == '__main__':
    os.umask(0o077)
    print(refresh(Path(sys.argv[1]).resolve()))
