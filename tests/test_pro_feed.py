"""Offline tests, including a tiny synthetic round and a loopback-only HTTP server."""
from datetime import date, datetime, timezone
import gzip
from http.server import ThreadingHTTPServer
import json
from pathlib import Path
import sys
from tempfile import TemporaryDirectory
import threading
import unittest
from unittest.mock import patch

import requests

sys.path.insert(0, str(Path(__file__).resolve().parents[1]/'tools'/'pro'/'feed'))
from online import DAY, REPLAYS, Invalid, Public, encoded, match_key, sha  # noqa: E402
from events import leaders, season, scoreboard, verified  # noqa: E402
from spatial import add_round, convert, decode, side_at, start, timeline  # noqa: E402
from publish import install, merge, remember_sources, sample_id  # noqa: E402
from serve import Feed, ReadOnly, next_refresh  # noqa: E402


def ranking(year, names):
    rows = ''.join(f'<tr><td class="top20-th-position">#{rank}</td>'
                   f'<td><b class="top20-year-playernick">{name}</b></td></tr>' for rank, name in names.items())
    return (f'<title>HLTV top 20 {year}</title><div class="top20-table-wrapper">'
            f'<table><tbody>{rows}</tbody></table></div>').encode()


ANNUAL = {'year': 2025, 'top5': ['one', 'two', 'three', 'four', 'five']}
NOW = datetime(2026, 12, 28, tzinfo=timezone.utc)


class TestSeason(unittest.TestCase):
    def test_wait_for_top_three(self):
        class Source:
            def fetch(self, url, *unused):
                if url.endswith('2026'):
                    return ranking(2026, {4: 'abc', 5: 'def'})
                return ranking(2025, dict(enumerate(ANNUAL['top5'], 1)))
        for day in (date(2026, 12, 29), date(2027, 1, 1)):
            self.assertEqual(season(Source(), None, day), ANNUAL)
            self.assertEqual(season(Source(), ANNUAL, day), ANNUAL)

    def test_rollover(self):
        class Source:
            def fetch(self, url, *unused):
                return ranking(2026, {2: 'two', 3: 'one', 4: 'three', 1: 'new', 5: 'four'})
        result = season(Source(), ANNUAL, date(2027, 1, 11))
        self.assertEqual(result, {'year': 2026, 'top5': ['new','two','one','three','four']})

    def test_no_stale_or_duplicate_list(self):
        with self.assertRaises(Invalid):
            leaders(ranking(2025, {1:'x', 2:'X', 3:'3', 4:'4', 5:'5'}), 2025)
        with self.assertRaises(Invalid):
            leaders(ranking(2025, {}), 2026)

    def test_account_confirmation(self):
        seen = {}
        actor = dict(known=False, profile='111', digest='a'*64, key='one')
        self.assertFalse(verified(actor, '1234567-de_dust2', seen))
        self.assertFalse(verified(actor, '1234567-de_cache', seen))
        self.assertTrue(verified(actor, '1234568-de_cache', seen))
        self.assertFalse(verified(dict(actor, digest='b'*64), '1234569-de_cache', seen))
        self.assertFalse(verified(actor, '1234599-de_cache', seen))

    def test_map_stats_and_sides(self):
        def table(squad, start):
            people = ''.join(f'<tr><td><a href="/player/{i}/abc"><span class="player-nick">p{i}</span></a></td>'
                             '<td class="kd eco-adjusted-data">99-99</td><td class="kd traditional-data">18-12</td>'
                             '</tr>' for i in range(start, start+5))
            return f'<table class="table totalstats"><tr><td><a href="/team/000/abc">{squad}</a></td></tr>{people}</table>'
        page = ('<div class="timeAndEvent"><div class="date" data-unix="1798416000000"></div>'
                '<div class="event">Open</div></div><div class="mapholder"><div class="mapname">Dust2</div>'
                '<div class="results-teamname text">First</div><div class="results-teamname text">Second</div>'
                '<div class="results-team-score">11</div><div class="results-team-score">13</div>'
                '<a href="/stats/matches/mapstatsid/123/a"></a><span class="t">6</span><span class="ct">6</span>'
                '</div><div id="123-content">'+table('First', 1)+table('Second', 6)+'</div>').encode()
        item = dict(mapName='de_dust2', match=dict(date='2026-12-28', teamA='Second', teamB='First',
                                                  scoreA=13, scoreB=11))
        event, scores, sides = scoreboard(page, item)
        self.assertEqual((event, scores['p2'], sides['first']), ('Open', ('first','2',(18,12)), 2))
        item['match'].update(scoreA=11, scoreB=13)
        with self.assertRaises(Invalid):
            scoreboard(page, item)


def pack():
    frames = []
    for i in range(6):
        # Stale pre-game dictionary in frames 0 and 1 and a repeated death
        # in frames 2 through 5. The target is not a second killer point.
        frames.append(dict(round=1, tick=100+i*4, roundTime=dict(phase='end' if i>=4 else 'normal',
                            timeRemaining=115-i/16), players={
                                '1':dict(x=11,y=20,z=-0.4,team=2,alive=True,unrelatedWeaponData=['ignore']),
                                '2':dict(x=120,y=-22,z=44,team=3,alive=i<2)},
                            killEvents={'2':{'killerId':1 if i>=2 else 2}}))
    return gzip.compress(encoded(dict(round=1, uuid='u', frames=frames)))


class TestReplay(unittest.TestCase):
    def test_confirmed_event_and_end(self):
        frames = decode(pack(), 'u', 1)
        picks = [dict(key='one', team='a'), dict(key='two', team='b')]
        tracks = {p['key']:start(p,'de_dust2') for p in picks}
        add_round(frames, 1, {'1':'one','2':'two'}, tracks, {'1':2, '2':3})
        a,b = (tracks[p['key']]['replay'] for p in picks)
        self.assertEqual(a['events'], [[1,108,2,0,11,20,-1],[1,108,2,3,120,-22,44]])
        self.assertEqual(b['events'], [[1,108,3,1,120,-22,44]])
        self.assertEqual(a['rounds'], [[1,100,116]])
        self.assertEqual(len(a['samples']), 2)
        self.assertEqual(len(b['samples']), 1)

    def test_skip_only_mismatched_player(self):
        class Source:
            def round(self, *unused):
                return pack()
        game = dict(item=dict(mapName='de_dust2', rounds=[1]), start={'1':2,'2':3}, meta={'uuid':'u'}, scores=[1,0],
                    players=[dict(key='one',team='a',slot='1',kd=(1,0)),dict(key='two',team='b',slot='2',kd=(0,2))])
        result, _, skipped = convert(Source(), game)
        self.assertEqual([p['key'] for p in result['players']], ['one'])
        self.assertEqual(set(skipped), {'two'})

    def test_mr12_and_overtime(self):
        turns = [1, 12, 13, 24, 25, 27, 28, 30, 31, 33, 34, 36]
        self.assertEqual([side_at(2,n) for n in turns], [2,2,3,3,3,3,2,2,2,2,3,3])

    def test_clock_reset_only_at_half_boundary(self):
        frames = decode(pack(), 'u', 1)
        with self.assertRaises(Invalid):
            timeline(frames,12,105000,0)
        self.assertEqual(timeline(frames,13,105000,0),105000)
        self.assertEqual([p.tick for p in frames], [105100,105104,105108,105112,105116,105120])

    def test_wrong_round_and_source_rejected(self):
        for who,n in [('u',2),('bad',1)]:
            with self.assertRaises(Invalid):
                decode(pack(),who,n)
        for url in ('http://www.hltv.org/matches/1234567/a', 'https://not-hltv.invalid/matches/1234567/abc'):
            with self.assertRaises(Invalid):
                match_key(dict(match=dict(sourceURL=url)))


class TestDistribution(unittest.TestCase):
    def test_year_change_keeps_match_sources(self):
        key = '1234567-de_test'
        source = dict(selected=['first'], match='a', replay='original', sha256='a'*64, date='2026-01-10', score=[2,13])
        state = dict(items={key: source})
        remember_sources(state)
        state['items'][key] = dict(source, selected=['second'], replay='new')
        remember_sources(state)
        by_name = state['origins'][sample_id(key)]
        self.assertEqual(by_name['first']['replay'],'original')
        self.assertEqual(by_name['second']['replay'],'new')

    def test_empty_index_does_not_advance_watermark(self):
        source = Public(Path('unused'))
        with patch.object(source, 'fetch', return_value=b'{"items":[]}'):
            with self.assertRaises(Invalid):
                list(source.pages())

    def test_drop_only_replay_cache(self):
        with TemporaryDirectory() as temp:
            path = Path(temp)
            source = Public(path)
            replay = REPLAYS+'/demos/'+'a'*32+'/rounds/1.gz'
            frame = path/sha(replay.encode())
            frame.write_bytes(b'cached')
            keep = path/'unrelated'
            keep.write_bytes(b'keep')
            self.assertEqual(source.fetch(replay,64,2*DAY), b'cached')
            source.discard_replays()
            self.assertFalse(frame.exists())
            self.assertEqual(keep.read_bytes(), b'keep')

    def test_reject_public_bind(self):
        with self.assertRaises(Invalid):
            Feed(Path('unused'), dict(bind='0.0.0.0', peer='100.64.0.1', port=45678))
        with self.assertRaises(Invalid):
            Feed(Path('unused'), dict(bind='100.64.0.1', peer='127.0.0.1', port=45678))

    def test_merge_additive(self):
        initial = dict(version=1, players=[dict(name='one', matches=[dict(id='A', blob='1', date='2026-01')])])
        delta = [dict(name='one', matches=[dict(id='B', blob='2', date='2026-04')])]
        new,n = merge(initial, delta, ANNUAL, NOW)
        self.assertEqual(n, 1)
        self.assertEqual([m['id'] for m in new['players'][0]['matches']], ['B','A'])
        self.assertEqual(new['edition']['sequence'],1)
        self.assertIs(merge(new, delta, ANNUAL, NOW)[0], new)
        with self.assertRaises(Invalid):
            merge(new,[dict(name='one',matches=[dict(id='B',blob='3')])],ANNUAL,NOW)
        with self.assertRaises(Invalid):
            merge(new,[],dict(ANNUAL,year=2024),NOW)

    def test_failed_verification_keeps_last_good(self):
        with TemporaryDirectory() as tmp:
            root = Path(tmp)
            public = root/'static'
            public.mkdir()
            original = dict(version=1, players=[])
            data = encoded(original)
            (public/'catalog.json').write_bytes(data)
            with patch('publish.build',side_effect=Invalid('corrupt')), self.assertRaises(Invalid):
                install(root,root,original,ANNUAL,[],{})
            self.assertEqual((public/'catalog.json').read_bytes(),data)

    def test_server_ttl(self):
        self.assertEqual(next_refresh({'checkedAt':100}), 100+7*DAY)
        self.assertEqual(next_refresh({'checkedAt':100,'blocked':True}), 100+DAY)
        server = Feed.__new__(Feed)
        server.worker = None
        server.revalidate = 100 + 7*DAY
        server.root = Path('example')
        with patch.object(server,'due',return_value=server.revalidate), patch('serve.subprocess.Popen') as spawn:
            with patch('serve.time.time',return_value=server.revalidate-1):
                server.service_actions()
                spawn.assert_not_called()
            with patch('serve.time.time',return_value=server.revalidate):
                server.service_actions()
                spawn.return_value.poll.return_value = None
                server.service_actions()
                spawn.assert_called_once()

    def test_compressed_http_etag_and_allowlist(self):
        with TemporaryDirectory() as tmp, ThreadingHTTPServer(('127.0.0.1',0),ReadOnly) as httpd:
            httpd.folder = Path(tmp)
            content = encoded(ANNUAL)
            (httpd.folder/'catalog.json').write_bytes(content)
            payload = b'opaque-layer'
            path = sha(payload).upper()+'.br'
            (httpd.folder/path).write_bytes(payload)
            (httpd.folder/'private.json').write_bytes(encoded({'never':'send'}))
            t = threading.Thread(target=httpd.serve_forever,daemon=True)
            t.start()
            url = 'http://127.0.0.1:%d/v1/' % httpd.server_port
            client = requests.Session()
            client.trust_env = False
            try:
                catalog = client.get(url+'catalog.json',timeout=3)
                self.assertEqual(catalog.headers['Content-Encoding'],'gzip')
                self.assertEqual(json.loads(catalog.content),ANNUAL)
                tag = catalog.headers['ETag']
                self.assertEqual(tag,'"'+sha(content).upper()+'"')
                same = client.get(url+'catalog.json',headers={'If-None-Match':tag},timeout=3)
                self.assertEqual((same.status_code,same.content),(304,b''))
                self.assertEqual(client.get(url+path,timeout=3).content,payload)
                for forbidden in ('private.json','abc.br','catalog.json?arg=1','..%2fprivate.json'):
                    self.assertEqual(client.get(url+forbidden,timeout=3).status_code,404)
            finally:
                client.close()
                httpd.shutdown()
                t.join()


if __name__ == '__main__':
    unittest.main()
