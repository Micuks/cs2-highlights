"""Turn observed frames into the same 64-tick SpatialReplay used by BuildReferences."""
from __future__ import annotations

import gzip
import hashlib
import io
import math
import msgspec

from online import require


# Skip weapons, projectiles and other unrelated fields during decoding.
class Player(msgspec.Struct):
    x: float
    y: float
    z: float
    alive: bool
    team: int | None = None


class Kill(msgspec.Struct):
    killerId: int


class Clock(msgspec.Struct):
    phase: str
    timeRemaining: float


class Frame(msgspec.Struct):
    round: int
    tick: int
    roundTime: Clock
    players: dict[str, Player]
    killEvents: dict[str, Kill] | None = None


class Round(msgspec.Struct):
    uuid: str
    round: int
    frames: list[Frame]


DECODER = msgspec.json.Decoder(Round)


def decode(data, uuid, number):
    limit = 96 << 20
    with gzip.GzipFile(fileobj=io.BytesIO(data)) as stream:
        raw = stream.read(limit + 1)
    require(len(raw) <= limit, 'oversized round')
    record = DECODER.decode(raw)
    require(record.uuid == uuid and record.round == number and 2 <= len(record.frames) <= 20000,
            'wrong round')
    return record.frames


def xyz(p):
    require(all(math.isfinite(v) and abs(v) <= 65536 for v in (p.x, p.y, p.z)) and
            (p.x or p.y or p.z), 'coordinates')
    return [round(p.x), round(p.y), math.floor(p.z)]


def start(pick, code):
    return dict(key=pick['key'], team=pick['team'],
                replay=dict(id='', source='Snowbo', map=code, rate=64, end=0, found=True,
                            kills=[], rounds=[], events=[], samples=[]))


def side_at(first, n):
    # MR12. OT starts on the side that finished regulation. Change after
    # the first three rounds of each six-round overtime.
    changes = int(n > 12) + max(0, (n - 22) // 6)
    return 5-first if changes % 2 else first


def timeline(frames, n, previous_end, offset):
    # Some tournament maps have a separate SourceTV clock for each half.
    # Translate only a genuine reset at a half boundary. Do not rescale
    # time or integrate any gap between rounds.
    start = frames[0].tick
    if start + offset <= previous_end:
        boundary = n == 13 or (n >= 25 and (n - 25) % 3 == 0)
        require(boundary and 0 < start < 60*64 and previous_end - offset > 60*64, 'round order')
        offset = previous_end
    if offset:
        for frame in frames:
            frame.tick += offset
    return offset


def add_round(frames, n, slots, tracks, start_sides):
    # A cumulative death dictionary can retain stale events after restarts.
    # Count an observed alive -> dead transition just once, even when the
    # same dictionary is present in hundreds of subsequent frames.
    first, last = frames[0], frames[-1]
    begin = first.tick
    require(first.roundTime.phase == 'normal' and 110 <= first.roundTime.timeRemaining <= 116 and
            0 < begin < last.tick <= 10_000_000, 'live start')
    sides = {slot: side_at(side, n) for slot, side in start_sides.items()}
    for slot in slots:
        at_start = first.players.get(slot)
        if at_start is not None:
            require(at_start.team in (None, sides[slot]), 'side change')
    stop = last.tick
    end_seen = False
    before = None
    sampled = begin - 8
    deceased = set()
    for frame in frames:
        tick, players = frame.tick, frame.players
        phase = frame.roundTime.phase
        require(frame.round == n and phase in ('normal', 'planted', 'end') and len(players) <= 10, 'frame')
        if phase == 'end' and not end_seen:
            stop = tick
            end_seen = True
        if before is not None:
            # Legacy full-tick rounds occasionally repeat a tick at a kill.
            require(0 <= tick - before.tick <= 16, 'sample gap')
            old = before.players
            for victim, event in (frame.killEvents or {}).items():
                if victim in deceased or victim not in old or victim not in players:
                    continue
                dead = players[victim]
                if not old[victim].alive or dead.alive:
                    continue
                deceased.add(victim)
                attacker = str(event.killerId)
                side = dead.team or sides.get(victim)
                if victim in slots and side in (2, 3):
                    tracks[slots[victim]]['replay']['events'].append([n, tick, side, 1, *xyz(dead)])
                if attacker in slots and attacker in players and attacker != victim:
                    killer = players[attacker]
                    who = killer.team or sides[attacker]
                    if (who, side) in ((2, 3), (3, 2)):
                        track = tracks[slots[attacker]]['replay']
                        track['events'].append([n, tick, who, 0, *xyz(killer)])
                        track['events'].append([n, tick, who, 3, *xyz(dead)])
                        track['kills'].append(dict(round=n, tick=tick, valid=True))
        interval = 7 if before and tick-before.tick > 1 else 8
        if tick < stop and tick - sampled >= interval:
            for slot, name in slots.items():
                p = players.get(slot)
                if p and p.alive:
                    side = p.team or sides[slot]
                    require(side in (2, 3), 'unknown side')
                    tracks[name]['replay']['samples'].append([n, tick, side, *xyz(p)])
            sampled = tick
        before = frame
    require(stop > begin, 'empty round')
    for player in tracks.values():
        replay = player['replay']
        require(replay['end'] < begin, 'round order')
        replay['rounds'].append([n, begin, stop])
        replay['end'] = last.tick


def convert(public, game):
    item = game['item']
    tracks = {p['key']: start(p, item['mapName']) for p in game['players']}
    slots = {p['slot']: p['key'] for p in game['players']}
    start_sides = game['start']
    stream = hashlib.sha256()
    previous_end, offset = 0, 0
    for n in item['rounds']:
        data = public.round(item, n)
        stream.update(hashlib.sha256(data).digest())
        frames = decode(data, game['meta']['uuid'], n)
        offset = timeline(frames, n, previous_end, offset)
        add_round(frames, n, slots, tracks, start_sides)
        previous_end = frames[-1].tick
        del frames
    checksum = stream.hexdigest()
    passed, missing = [], {}
    for p in game['players']:
        player = tracks[p['key']]
        track = player['replay']
        track['id'] = checksum
        observed = (len(track['kills']), sum(e[3] == 1 for e in track['events']))
        rounds = len({s[0] for s in track['samples']})
        if observed != p['kd']:
            missing[p['key']] = f"K/D {observed} vs {p['kd']}"
        elif rounds < len(item['rounds'])-1:
            missing[p['key']] = 'incomplete tracking'
        else:
            passed.append(player)
    return dict(score=game['scores'], roster=10, players=passed), checksum, missing
