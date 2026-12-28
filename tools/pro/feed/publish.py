"""Build an append-only heat map catalog and install it after a complete read-back."""
from __future__ import annotations

import argparse
from collections import defaultdict
from datetime import date, datetime, timedelta, timezone
import fcntl
import json
import logging
import os
from pathlib import Path
import re
import subprocess
import tempfile
import time
import zlib
from lxml.etree import LxmlError

from online import Public, Invalid, encoded, match_key, require, replace, sha
from events import candidate, season, verified
from spatial import convert

LOG = logging.getLogger("pro-feed")
FORMAT = 1
BAD = (ValueError, OSError, EOFError, LookupError, TypeError, OverflowError, LxmlError, zlib.error)


def read(path, default=None):
    if not path.exists() and default is not None:
        return default
    return json.loads(path.read_bytes())


def build(root, *args):
    subprocess.run(['dotnet', root/'builder/BuildReferences.dll', *args], check=True,
                   timeout=300, stdin=subprocess.DEVNULL)


def sample_id(key):
    return sha(('pro-v1/' + key).encode()).upper()


def remember_sources(state):
    # A later edition can select different players in a previously seen
    # match. Keep the source of every published layer independently of the
    # latest scan result, including when a player leaves the annual list.
    origins = state.setdefault('origins', {})
    for key, item in state['items'].items():
        for name in item['selected']:
            by_name = origins.setdefault(sample_id(key), {})
            by_name.setdefault(name, {k: item[k] for k in ('match', 'replay', 'sha256', 'date', 'score')})


def merge(current, additions, annual, now, faceit=None):
    profiles = {p['name'].casefold(): list(p['matches']) for p in current['players']}
    names = {p['name'].casefold(): p['name'] for p in current['players']}
    changed = 0
    for player in additions:
        key = player['name'].casefold()
        names.setdefault(key, player['name'])
        samples = profiles.setdefault(key, [])
        known = {m['id']: m['blob'] for m in samples}
        for entry in player['matches']:
            if entry['id'] in known:
                require(known[entry['id']] == entry['blob'], 'attempt to replace a verified sample')
                continue
            known[entry['id']] = entry['blob']
            samples.append(entry)
            changed += 1
        samples.sort(key=lambda m: m['id'])
        samples.sort(key=lambda m: m['date'], reverse=True)
    prev = current.get('edition') or {}
    require(annual['year'] >= prev.get('year', 0), 'older ranking')
    if prev.get('year') == annual['year']:
        require(annual['top5'] == prev['top5'], 'changed annual list')
        if not changed and (faceit is None or faceit == current.get('faceit')):
            return current, 0
    ed = dict(annual, sequence=prev.get('sequence', 0)+1, published=now.isoformat(timespec='seconds'))
    result = dict(version=1, edition=ed, players=[dict(name=names[k], matches=ms) for k, ms in profiles.items()])
    if faceit is not None or 'faceit' in current:
        result['faceit'] = faceit if faceit is not None else current['faceit']
    return result, changed


def install(root, stage, current, annual, maps, teams, faceit=None):
    additions = []
    public = root/'static'
    if maps:
        sources = dict(version=1, players=[dict(name=name, teams=sorted(teams[name])) for name in sorted(teams)],
                       maps=maps)
        replace(stage/'sources.json', encoded(sources))
        build(root, stage/'sources.json', stage, stage/'new')
        additions = read(stage/'new/catalog.json')['players']
    catalog, added = merge(current, additions, annual, datetime.now(timezone.utc), faceit)
    if current is catalog:
        return 0
    # Hard link all legacy layers to a private candidate so --verify checks
    # exactly the bytes reachable from the next manifest. Never unlink a
    # published layer, even if a reader still holds the previous manifest.
    bundle = stage/'candidate'
    bundle.mkdir()
    for blob in {e['blob'] for p in catalog['players'] for e in p['matches']}:
        require(re.fullmatch('[0-9A-F]{64}', blob), 'invalid layer')
        path = blob + '.br'
        src = public/path
        if not src.exists():
            src = stage/'new'/path
        require(src.is_file() and not src.is_symlink(), 'not a regular layer')
        os.link(src, bundle/path)
    data = encoded(catalog)
    replace(bundle/'catalog.json', data)
    build(root, '--verify', bundle)
    for src in bundle.glob('*.br'):
        if not (public/src.name).exists():
            os.link(src, public/src.name)
    replace(public/'catalog.json', data)
    return added


def discover(source, state, top5, actors, since, current):
    known = {(p['name'].casefold(), m['id']) for p in current['players'] for m in p['matches']}
    unresolved, seen = [], set()
    incomplete = 0
    for batch in source.pages(limit=24):
        dates = []
        for row in batch:
            try:
                if row.get('sample') or not row.get('match'):
                    continue
                day = date.fromisoformat(row['match']['date'])
                dates.append(day)
                if day < since or day > datetime.now(timezone.utc).date() + timedelta(days=1):
                    continue
                key = match_key(row)
                if key in seen:
                    continue
                seen.add(key)
                signature = sha(encoded([FORMAT, row['id'], row['publishedAt'], top5, row['match']]))
                if state['items'].get(key, {}).get('signature') == signature:
                    continue
                if source.denied:
                    return unresolved, incomplete+1
                game = candidate(source, row, top5, actors)
                if not game:
                    state['items'][key] = dict(signature=signature, selected=[])
                    continue
                game['players'] = [p for p in game['players'] if
                                   (p['key'].casefold(), sample_id(key)) not in known]
                game['signature'] = signature
                for p in game['players']:
                    verified(p, key, state['identities'])
                unresolved.append(game)
            except BAD as e:
                LOG.warning("Index entry withheld: %s", str(e) if isinstance(e, Invalid) else type(e).__name__)
                incomplete += 1
        if dates and max(dates) < since:
            break
    return unresolved, incomplete


def prepare(source, state, games, stage):
    teams, maps = defaultdict(set), []
    failed = 0
    for game in games:
        key, item = game['key'], game['item']
        info = item['match']
        if source.denied:
            failed += 1
            break
        try:
            picks = [p for p in game['players'] if verified(p, key, state['identities'])]
            pending = len(picks) != len(game['players'])
            game['players'] = picks
            record = dict(signature=game['signature'], selected=[], date=info['date'], event=game['event'],
                          match=info['sourceURL'], replay=item['id'], score=game['scores'])
            if picks:
                result, digest, skipped = convert(source, game)
                chosen = [p['key'] for p in result['players']]
                record.update(selected=chosen, skipped=skipped, sha256=digest)
                if chosen:
                    replace(stage/(key+'.json'), encoded(result))
                    maps.append(dict(id=key[:7], map=item['mapName'], month=info['date'][:7],
                                     date=info['date'], event=game['event'], score=game['scores'],
                                     sha256=digest, players=chosen))
                    for p in result['players']:
                        teams[p['key']].add(p['team'])
                LOG.info("%s verified=%s withheld=%s", key, chosen, skipped)
            if pending:  # Reconsider when a second independent series becomes available.
                record['signature'] = None
            state['items'][key] = record
        except BAD as e:
            LOG.warning("%s withheld: %s", key, str(e) if isinstance(e, Invalid) else type(e).__name__)
            failed += 1
    return maps, teams, failed


def refresh(root, since=None):
    # Single publisher, including during upgrades and manual prewarming.
    with (root/'state/publish.lock').open('a') as lock:
        fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
        source = Public(root/'cache')
        source.expire()
        state = read(root/'state/ledger.json', dict(items={}, identities={}))
        remember_sources(state)
        current = read(root/'static/catalog.json')
        today = datetime.now(timezone.utc).date()
        annual = season(source, current.get('edition'), today)
        actors = read(root/'state/actors.json')
        # Revisit the last four months on each pass. Also cover the gap if
        # this host has been offline for an extended period.
        previous = datetime.fromtimestamp(state.get('checkedAt', time.time()), timezone.utc).date()
        after = since or min(today-timedelta(days=120), previous-timedelta(days=7))
        games, errors = discover(source, state, annual['top5'], actors, after, current)
        LOG.info("HLTV %s: %s, %d candidate maps", annual['year'], annual['top5'], len(games))
        with tempfile.TemporaryDirectory(dir=root/'tmp') as tmp:
            stage = Path(tmp)
            maps, teams, failed = prepare(source, state, games, stage)
            added = install(root, stage, current, annual, maps, teams)
        errors += failed
        timestamp = int(time.time())
        state['checkedAt'] = timestamp
        remember_sources(state)
        replace(root/'state/ledger.json', encoded(state))
        report = dict(checkedAt=timestamp, year=annual['year'], top5=annual['top5'], newLayers=added,
                      maps=len(maps), errors=errors, requests=source.count, bytes=source.bytes,
                      blocked=bool(source.denied))
        replace(root/'state/refresh.json', encoded(report))
        if not errors and not source.denied:
            source.discard_replays()
        LOG.info("Refresh: %s", report)
        return report


if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    parser.add_argument('root', type=Path)
    parser.add_argument('--since', type=date.fromisoformat, help='optional date for an initial backfill')
    args = parser.parse_args()
    os.umask(0o077)
    logging.basicConfig(level=logging.INFO)
    refresh(args.root.resolve(), args.since)
