"""Match public tournament replays to the latest completed HLTV annual list and map scoreboards."""
from __future__ import annotations

from datetime import date, datetime, timezone
import re
from lxml import html

from online import ALIAS, DAY, HLTV, Invalid, match_key, require, sha


def one(xs, why):
    require(len(xs) == 1, why)
    return xs[0]


def document(data):
    return html.fromstring(data.decode('utf-8'), parser=html.HTMLParser(no_network=True))


def leaders(data, year):
    page = document(data)
    require(f'top 20 {year}' in page.xpath('string(//title)').lower(), 'ranking year')
    ranks = {}
    for row in page.xpath('//*[contains(@class,"top20-table-wrapper")]//tbody/tr'):
        position = one(row.xpath('.//*[contains(@class,"top20-th-position")]'), 'rank').text_content().strip()
        if not re.fullmatch('#[1-5]', position):
            continue
        name = one(row.xpath('.//b[@class="top20-year-playernick"]'), 'nickname').text_content().strip()
        require(ALIAS.fullmatch(name) and position not in ranks, 'ranking entry')
        ranks[position] = name
    if len(ranks) < 5:  # The new list is released one player at a time.
        return None
    names = [ranks['#' + str(i)] for i in range(1, 6)]
    require(len({name.casefold() for name in names}) == 5, 'ambiguous ranks')
    return names


def season(public, previous, today: date):
    # In December announcements can already be in progress. Early January
    # frequently still has only the previous-previous year's complete list.
    newest = today.year if today.month == 12 else today.year - 1
    old = previous['year'] if previous else 0
    for year in range(newest, max(newest - 2, old - 1), -1):
        try:
            names = leaders(public.fetch(f'{HLTV}/players/top20/{year}', 2 << 20, 900), year)
        except (OSError, ValueError, LookupError, TypeError):
            if previous and year <= old:
                break
            continue
        if names and (year > old or names == previous['top5']):
            return {'year': year, 'top5': names}
    if previous:
        return {'year': old, 'top5': previous['top5']}
    raise Invalid('complete annual list unavailable')


def team(name):
    t = re.sub('[^a-z0-9]', '', name.lower()).removeprefix('team')
    return {'natusvincere': 'navi', 'flc': 'falcons', 'auroragaming': 'aurora', 'nemigagaming': 'nemiga',
            'themongolz': 'mongolz', 'ninjasinpyjamas': 'nip'}.get(t, t)


def scoreboard(data, item):
    page = document(data)
    info = item['match']
    where = '//*[contains(@class,"timeAndEvent")]'
    stamp = int(one(page.xpath(where + '/div[@class="date"]/@data-unix'), 'date'))
    played = datetime.fromtimestamp(stamp / 1000, timezone.utc).date()
    require(abs((played - date.fromisoformat(info['date'])).days) <= 1, 'unrelated series')
    event = one(page.xpath(where + '/div[starts-with(@class,"event")]'), 'event').text_content().strip()
    require(0 < len(event) <= 64 and event.isprintable(), 'event name')
    blocks = [b for b in page.xpath('//div[@class="mapholder"]') if
              b.xpath('string(.//*[@class="mapname"])').strip().casefold() == item['mapName'][3:]]
    block = one(blocks, 'map')
    scores = [int(x) for x in block.xpath('.//*[@class="results-team-score"]/text()')]
    names = [team(x.text_content()) for x in block.xpath('.//*[contains(@class,"results-teamname ")]')]
    proposed = {team(info['team' + side]): info['score' + side] for side in ['A', 'B']}
    require(len(names) == len(scores) == len(proposed) == 2 and
            dict(zip(names, scores)) == proposed, 'map scoreboard')
    link = one(block.xpath('.//a[contains(@href,"/mapstatsid/")]/@href'), 'scoreboard reference')
    sid = re.search(r'/mapstatsid/([0-9]+)/', link)[1]
    tables = page.xpath('//*[@id="' + sid + '-content"]//table[contains(@class,"totalstats")]')
    require(len(tables) == 2, 'two teams')
    players = {}
    for table in tables:
        squad = team(one(table.xpath('.//a[starts-with(@href,"/team/")]'), 'team').text_content())
        require(squad in proposed, 'unexpected team')
        for row in table.xpath('.//tr[.//span[@class="player-nick"]]'):
            nick = one(row.xpath('.//span[@class="player-nick"]/text()'), 'score nickname').strip().casefold()
            url = one(row.xpath('.//a[starts-with(@href,"/player/")]/@href'), 'player reference')
            profile = re.fullmatch(r'/player/([0-9]+)/[a-zA-Z0-9_.-]+', url)
            # Traditional K-D only, not HLTV's economy-adjusted display.
            kd = one(row.xpath('.//td[contains(@class,"kd ") and contains(@class,"traditional-data")]/text()'),
                     'traditional K-D').strip()
            require(profile and re.fullmatch('[0-9]+-[0-9]+', kd) and nick not in players, 'K-D')
            players[nick] = (squad, profile[1], tuple(map(int, kd.split('-'))))
    require(len(players) == 10 and len({v[1] for v in players.values()}) == 10, 'ten players')
    halves = block.xpath('.//span[@class="ct" or @class="t"]/@class')
    require(len(halves) >= 2 and sorted(halves[:2]) == ['ct', 't'], 'starting sides')
    sides = {team_name: 3 if side == 'ct' else 2 for team_name, side in zip(names, halves)}
    return event, players, sides


def candidate(public, item, top5, actors):
    key = match_key(item)
    detail = public.detail(item)
    meta = detail['meta']
    info = item['match']
    scores = sorted([info['scoreA'], info['scoreB']])
    lo, hi = scores
    require(all(type(v) is int and 0 <= v < 100 for v in scores) and
            (hi == 13 and lo <= 11 or hi >= 16 and (hi-13) % 3 == 0 and 2 <= hi-lo <= 4),
            'unconfirmed result')
    rounds = sum(scores)
    roster = meta['serverPlayer']
    require(13 <= rounds <= 128 and meta['mapName'] == item['mapName'] and
            meta['totalRounds'] == rounds and detail['rounds'] == list(range(1, rounds+1)) and
            sorted([meta['scoreCT'], meta['scoreT']]) == scores and len(roster) == 10 and
            len({p['id'] for p in roster}) == 10 and len({p['steamID'] for p in roster}) == 10 and
            all(p['isBot'] is False and re.fullmatch('[0-9]{17}', str(p['steamID'])) and
                re.fullmatch('[0-9]{1,5}', str(p['id'])) for p in roster), 'competition roster')
    selections = []
    for member in roster:
        digest = sha(('cs2-heat-roster-v1:' + str(member['steamID'])).encode())
        nick = member['name'].strip().casefold()
        aliases = actors.get(digest, [])
        name = next((n for n in top5 if n.casefold() == nick or
                     aliases and n.casefold() == aliases[0].casefold()), None)
        if name:
            if aliases:
                require(aliases[0].casefold() == name.casefold() and
                        nick in [s.casefold() for s in aliases], 'alias disagrees with account')
            selections.append({'key': name, 'slot': str(member['id']), 'digest': digest, 'known': bool(aliases)})
    if not selections:
        return None
    require(len({s['key'] for s in selections}) == len(selections), 'ambiguous player')
    event, scoresheet, sides = scoreboard(public.fetch(info['sourceURL'], 6 << 20, 2 * DAY), item)
    start = {str(p['id']): p['team'] for p in roster}
    require(list(start.values()).count(2) == list(start.values()).count(3) == 5, 'unbalanced teams')
    # Some replay headers record the finishing side. Anchor each squad to
    # HLTV's first-half side and validate against the actual frame teams.
    flipped = set()
    for member in roster:
        row = scoresheet.get(member['name'].strip().casefold())
        if row:
            flipped.add(member['team'] != sides[row[0]])
    for pick in selections:
        require(pick['key'].casefold() in scoresheet, 'missing pro')
        squad, profile, kd = scoresheet[pick['key'].casefold()]
        flipped.add(start[pick['slot']] != sides[squad])
        pick.update(team=squad, profile=profile, kd=kd)
    require(len(flipped) == 1, 'inconsistent squads')
    if True in flipped:
        start = {k: 5-v for k,v in start.items()}
    return dict(key=key, item=item, meta=meta, scores=scores, players=selections, event=event, start=start)


def verified(pick, key, seen):
    """A new ranked player needs the same account AND HLTV player in two different series."""
    if pick['known']:
        return True
    same = seen.setdefault(pick['key'].casefold(), {})
    token = pick['profile'] + '-' + pick['digest']
    series = same.setdefault(token, [])
    if key[:7] not in series:
        series.append(key[:7])
    return len(same) == 1 and len(series) >= 2
