import gzip
import os
from datetime import datetime, timezone
from pathlib import Path
import sys
from tempfile import TemporaryDirectory
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[1]/'tools/pro/feed'))
from faceit import profile, summaries, unpack, verify
from online import Invalid, sha
from publish import merge

STEAM = '00000000000000042'
ACTORS = {sha(('cs2-heat-roster-v1:'+STEAM).encode()): ['donk']}


def page(queue='CS2 5v5 EU - default', host='FACEIT'):
    cells = ['<a href="https://www.faceit.com/en/cs2/room/1-aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee">1</a>',
             '2025-01-02', f'<a href="/matches/test/cs2?org={host}">{queue}</a>',
             '<a href="/matches/test/cs2?map=de_mirage">Mirage</a>', '13 / 6', '18', '2', '10', '+8',
             '-', '-', '-', '-']
    return (f'<title>donk666 CS2 Match History | Example</title><a href="https://steamcommunity.com/profiles/{STEAM}/"></a>'
            + '<table><tr><td>'+'</td><td>'.join(cells)+'</td></tr></table>').encode()


class Ranked(unittest.TestCase):
    def test_only_ranked(self):
        for queue in ('FRPL', 'CS2 1v1 EU', 'FPL', 'REDBULL LEAGUE'):
            self.assertFalse(profile(page(queue), 'donk', ACTORS))
        self.assertFalse(profile(page(host='other'), 'donk', ACTORS))
        for queue in ('CS2 5v5 EU - default', 'CS2 EU Challenger Queue', 'CS2 5v5 NA'):
            rows = profile(page(queue), 'donk', ACTORS)
            self.assertEqual(summaries({'donk': rows})[0]['wins'], 1)
        with self.assertRaises(Invalid):
            profile(page(), 'donk', {})

    def test_spatial_proof(self):
        expected = {'donk':dict(score=[6,13], map='de_mirage', kills=1, deaths=0)}
        replay = dict(source='faceit', map='de_mirage', rounds=[[]]*19, kills=[dict(valid=True)], events=[])
        raw = dict(players=[dict(key='donk', replay=replay)], score=[13,6], roster=10)
        self.assertEqual(len(verify(raw, expected)), 1)
        for key, value in [('map','de_ancient'), ('source','valve'), ('kills',[]), ('rounds',[])]:
            good = replay[key]
            replay[key] = value
            with self.assertRaises(Invalid):
                verify(raw, expected)
            replay[key] = good

    def test_catalog_preserves_stats(self):
        annual = dict(year=2025, top5=['a','b','c','d','e'])
        current = dict(edition=dict(**annual,sequence=1),players=[dict(name='a',matches=[dict(id='a',blob='x')])])
        now = datetime.now(timezone.utc)
        stats = summaries({'donk':profile(page(), 'donk', ACTORS)})
        update, added = merge(current, [], annual, now, stats)
        self.assertEqual(added, 0)
        self.assertEqual(update['edition']['sequence'], 2)
        self.assertIs(merge(update, [], annual, now, stats)[0], update)
        next_update, _ = merge(update, [dict(name='b',matches=[dict(id='b',blob='y',date='2025')])], annual, now)
        self.assertEqual(next_update['faceit'], stats)

    def test_raw_and_compressed(self):
        with TemporaryDirectory() as tmp:
            data = b'PBDEMS2\0'+os.urandom(128)
            for i, raw in enumerate([data, gzip.compress(data)]):
                src = Path(tmp)/'room'
                src.write_bytes(raw)
                self.assertEqual(unpack(src, Path(tmp)/str(i)), sha(data))
            src.write_bytes(b'bad demo file')
            with self.assertRaises(Invalid):
                unpack(src, Path(tmp)/'bad')


if __name__ == '__main__':
    unittest.main()
