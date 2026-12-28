"""Run with python3 tests/test_perfect_sync.py. Synthetic, offline, never reads the host profile."""
import hashlib
import json
import shutil
import socket
import sys
import tempfile
import unittest
from pathlib import Path
from unittest.mock import MagicMock, Mock, call, patch
import zipfile

sys.path.insert(0, str(Path(__file__).resolve().parent))
sys.path.insert(0, str(Path(__file__).resolve().parent.parent / "history"))
import perfect_sync as pw

PLAYER = "00000000000000000"
SECRET = "synthetic-production-forbidden"
NOW = 1798369200000
START = NOW - 90 * 86400000
DEMO = pw.MAGIC + b"D" * 2000
OSS = "pvp-demo-bj.oss-cn-beijing.aliyuncs.com"
CLIP = b"\x00\x00\x00\x18ftyp" + b"A" * 4096
CLIP_URL = "https://highlights.wmpvp.com/movie.mp4"


def moment(mid="expired", ms=START+5000, **extra):
    stream = dict(playURL=CLIP_URL, format="mp4", duration=30, size=len(CLIP), height=720, width=1280)
    obj = dict(matchId=mid, vid="example", album=False, videoStatus=2, platform=2, viewSteamId=PLAYER,
               mapName="de_test", matchTime=ms+15000, matchRound=5, killCount=3,
               videoInfo={"playInfoList": [stream]})
    return dict(obj, **extra)


def moments_page(*items):
    res = MagicMock(status_code=200)
    res.__enter__.return_value = res
    res.raw.read.return_value = json.dumps(dict(code=1, result=dict(userVideoList=list(items)))).encode()
    return res


def mp4_response(content=CLIP):
    res = MagicMock(status_code=200, headers={"Content-Length": str(len(content))})
    res.__enter__.return_value = res
    res.iter_content.return_value = [content[:256], content[256:]]
    return res


def row(name, ms=NOW):
    return {"match": name, "match_starttime": ms}


def season_row(name, date="2026-12-27 18:59:59.123", kills=(1, 0, 0)):
    start = dict(match=name, date=date, map="de_test", cup_id="17")
    return dict(match=name, user_id=PLAYER, steam_id="unrelated",
                score=dict(match=name, steam_id=PLAYER, user_id=PLAYER),
                match_result=dict(match=name, map="de_test", match_start=start),
                three_kill=str(kills[0]), four_kill=kills[1], five_kill=kills[2],
                replay_video_available=False, replay_video_expired=False)


def report(name, score=1):
    return dict(report={"match_id": name, "map": "de_test", "players": [
        dict(steam_id="unrelated", five_kill=7),
        dict(user_id=PLAYER, three_kill=score, four_kill=0, five_kill=0)]}, demo_info={})


class MockService:
    valid_list = True

    def __init__(self):
        self.inputs = [row("new"), row("zip", NOW-5000), row("past", START-1)]
        self.old = [row("zip", NOW-5000), row("zero", START), row("expired", START+5000)]
        self.transfers, self.reports = [], []
        self.broken = set()

    def get_match_list_records(self, user, token, size, season=None, **kw):
        assert user == PLAYER and token == SECRET
        return self.old if season == "B" else self.inputs

    def get_candidate_season_records(self, user, token, max_seasons):
        return [{"season": "A", "match_count": len(self.inputs)},
                {"season": "B", "match_count": len(self.old)}]

    def fetch_match_report(self, mid, user, token):
        self.reports.append(mid)
        doc = report(mid, 0 if mid == "zero" else 1)
        if mid == "expired":
            doc["demo_info"] = {"expired": True}
        if mid == "wrong":
            doc["report"]["players"].pop()
        if mid == "ambiguous":
            doc["report"]["players"].append(dict(steam_id=PLAYER, three_kill=1))
        if mid == "mismatch":
            doc["report"]["match_id"] = "not-it"
        if mid == "unknown":
            doc["report"]["players"][1] = {"uid": PLAYER, "three_kill": 0}
        if mid == "partial":
            doc["report"]["players"][1] = {"uid": PLAYER, "steam_id": "unrelated", "four_kill": "1"}
        if mid == "older":
            doc["report"]["match_starttime"] = START - 1
        return doc

    def get_demo_url(self, mid, token, cup_id):
        return mid

    def build_download_headers(self, user, public_ip):
        return {}

    def address(self):
        return "192.0.2.1"

    def transfer(self, mid, headers, path, token):
        self.transfers.append(mid)
        if mid in self.broken:
            path.write_bytes(b"<html>" + SECRET.encode() * 4)
        elif mid == "zip":
            with zipfile.ZipFile(path, "w") as z:
                z.writestr("../not-extracted.dem", DEMO)
        else:
            path.write_bytes(DEMO)
        return hashlib.sha256(path.read_bytes()).hexdigest().upper()


class Tests(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.home = Path(tmp.name)
        self.nonce = "1" * 32
        self.marker = self.home / "pw-sync.request"
        self.marker.write_text(self.nonce)
        self.service = MockService()
        space = patch.object(pw.shutil, "disk_usage", return_value=Mock(free=100*pw.GIB))
        self.space = space.start()
        self.addCleanup(space.stop)

    def batch(self):
        return pw.Batch(self.home, {"steamId": PLAYER, "token": SECRET, "from": START,
                        "through": NOW, "request": self.nonce, "temp": str(self.home),
                        "heatRoot": getattr(self, "heat_root", None),
                        "momentRoot": getattr(self, "moment_root", None)},
                        self.service, self.service)

    def test_heat_separate_zero_highlight_inbox(self):
        self.heat_root = self.home / "heat-v1" / pw.digest(PLAYER)
        status = self.sync()
        self.assertEqual((status["downloaded"], status["eligible"], status["heatDownloaded"]), (2,3,1))
        base = self.heat_root / "inbox" / pw.key("zero")
        self.assertFalse((self.home / "perfect-import" / base.with_suffix(".dem").name).exists())
        self.assertEqual(base.with_suffix(".dem").read_bytes(), DEMO)
        receipt = pw.load(base.with_suffix(".json"))
        self.assertEqual(receipt, dict(version=1, size=len(DEMO), key=pw.key("zero"),
                         extension=".dem", sha256=hashlib.sha256(DEMO).hexdigest().upper()))
        base.with_suffix(".json").rename(base.with_suffix(".ready"))
        self.assertEqual(self.sync()["heatDownloaded"], 0)
        self.assertEqual(pw.load(base.with_suffix(".json")), receipt)
        base.with_suffix(".dem").unlink()
        base.with_suffix(".json").unlink()
        blob = pw.digest("points")
        data = self.heat_root / (blob + ".br")
        data.write_bytes(b"points")
        pw.save(self.heat_root / "index.json", dict(version=1, matches=[dict(report=pw.key("zero"), ticks=90, blob=blob)]))
        self.assertEqual(self.sync()["heatReady"], 1)
        self.assertEqual(self.service.transfers.count("zero"), 1)
        data.write_bytes(b"broken")
        self.assertEqual(self.sync()["heatDownloaded"], 1)
        self.assertEqual(self.service.transfers.count("zero"), 2)
        self.assertEqual(data.read_bytes(), b"broken")
        self.assertEqual(base.with_suffix(".dem").read_bytes(), DEMO)

    def test_heat_bounded_retries_and_isolation(self):
        self.heat_root = self.home / "heat-v1" / pw.digest(PLAYER)
        self.service.old = []
        self.service.inputs = [row("zero")]
        self.service.transfer = Mock(side_effect=pw.Expired())
        self.assertEqual(self.sync()["heatExpired"], 1)
        self.assertEqual(self.sync()["heatExpired"], 1)
        self.assertEqual(self.service.transfer.call_count, 1)
        self.nonce = "2" * 32
        self.marker.write_text(self.nonce)
        self.service.transfer.side_effect = pw.RateLimit()
        result = self.sync()
        self.assertEqual((result["state"], result["heatIssue"], result["failed"]), ("complete","rate",0))
        self.heat_root = self.home / "heat-v1" / pw.digest("other")
        self.assertEqual(self.sync()["heatIssue"], "unavailable")
        self.assertFalse(self.heat_root.exists())

    def test_heat_shared_batch_limit(self):
        self.heat_root = self.home / "heat-v1" / pw.digest(PLAYER)
        with patch.object(pw, "MAX_FILES", 2):
            self.assertEqual(self.sync()["state"], "paused")
            self.assertNotIn("zero", self.service.transfers)
            self.assertEqual(self.sync()["heatDownloaded"], 1)
        self.assertEqual(len(self.service.transfers), 3)

    def sync(self):
        self.batch().execute()
        for f in self.home.rglob("*"):
            if f.is_file():
                self.assertNotIn(SECRET.encode(), f.read_bytes())
                self.assertNotIn(PLAYER.encode(), f.read_bytes())
                self.assertNotIn(b"unrelated", f.read_bytes())
        return pw.load(self.home / "pw-sync.json")

    def test_list_date_and_cutoff(self):
        self.assertEqual(pw.list_stamp({"date": "2026-01-01 08:00:00.123"}), 1767225600123)
        self.assertEqual(pw.list_stamp({"date": "2026-02-30 08:00:00.123"}), 0)
        self.assertEqual(pw.list_stamp({"date": "not a time"}), 0)
        self.assertEqual(pw.list_stamp(dict(row("new"), date="2011-02-01 03:02:01")), NOW)
        b = self.batch()
        b.add([dict(match="early", date="2019-04-01 12:34:56.700"), row("ok")])
        self.assertEqual(list(b.documented), [pw.key("ok")])

    def test_season_personal_score_and_date(self):
        a = season_row("a", kills=(1, 2, 3))
        a["date"] = "2019-01-01 08:00:00.000"
        self.assertEqual(pw.list_stamp(a), NOW - 877)
        score = pw.season_record(a, pw.key("a"), PLAYER)
        self.assertEqual((score["three"], score["four"], score["five"]), (1, 2, 3))
        self.assertEqual(score["ms"], NOW - 877)
        self.assertEqual(score["start"], "2026-12-27T10:59:59.123000+00:00")
        self.assertEqual(score["map"], "de_test")
        self.assertTrue(score["available"])
        self.assertFalse(score["incomplete"])
        b = self.batch()
        b.add([season_row("before", "2026-09-28 18:59:59.999"),
               season_row("first", "2026-09-28 19:00:00.000"),
               season_row("last", "2026-12-27 19:00:00.000"),
               season_row("after", "2026-12-27 19:00:00.001")])
        self.assertEqual(set(b.scores), {pw.key("first"), pw.key("last")})

    def test_season_mismatches_cannot_prove_a_kill(self):
        for field, value in (
            ("user_id", "other"), ("score.steam_id", "other"), ("score.user_id", "other"),
            ("score.match", "other"), ("match_result.match", "other"),
            ("match_result.match_start.match", "other"), ("match_result.map", "de_other"),
            ("match_result.match_start.map", "de_other"), ("match_result.match_start.date", "bad"),
            ("match_result.match_start.date", "2026-02-30 12:00:00.000"),
            ("three_kill", -1), ("four_kill", "3.5"), ("five_kill", None)
        ):
            with self.subTest(field=field, value=value):
                a = target = season_row("a")
                *path, name = field.split(".")
                for part in path:
                    target = target[part]
                target[name] = value
                self.assertIsNone(pw.season_record(a, pw.key("a"), PLAYER))
        a = season_row("a")
        a["match_result"]["map"] = a["match_result"]["match_start"]["map"] = None
        self.assertIsNone(pw.season_record(a, pw.key("a"), PLAYER))
        a = season_row("a")
        del a["five_kill"]
        self.assertIsNone(pw.season_record(a, pw.key("a"), PLAYER))

    def test_verified_season_supersedes_recent_summary_and_failed_lookup(self):
        self.service.inputs = [row("a")]
        self.service.old = [season_row("a", kills=(0, 1, 0))]
        self.service.get_demo_url = Mock(return_value="a")
        retry = self.home / "pw-sync-retry"
        retry.mkdir()
        old = retry / (pw.digest(PLAYER + pw.key("a")) + ".json")
        pw.save(old, dict(request=self.nonce, result="failed", until=pw.time.time()+3600, eligible=False))
        s = self.sync()
        self.assertEqual((s["state"], s["found"], s["verified"], s["failed"], s["downloaded"]),
                         ("complete", 1, 1, 0, 1))
        self.assertFalse(old.exists())
        self.assertFalse(self.service.reports)
        self.service.get_demo_url.assert_called_once_with("a", SECRET, cup_id=17)
        saved = pw.load(self.home / "pw-reports" / old.name)
        self.assertEqual((saved["ms"], saved["four"]), (NOW - 877, 1))
        self.assertEqual(self.sync()["downloaded"], 1)
        self.assertEqual(self.service.transfers, ["a"])

    def test_report_901_preserves_verified_season_and_tries_video_expired(self):
        self.service.inputs = [row("unknown"), row("also-unknown")]
        expired = season_row("gone")
        expired["replay_video_expired"] = "1"
        self.service.old = [season_row("valid", kills=(0, 0, 1)), expired,
                            season_row("zero", kills=(0, 0, 0))]
        self.service.fetch_match_report = Mock(side_effect=pw.ReportUnavailable)
        s = self.sync()
        self.assertEqual((s["state"], s["issue"], s["found"], s["verified"], s["eligible"]),
                         ("partial", "report901", 5, 3, 2))
        self.assertEqual((s["downloaded"], s["expired"], s["failed"]), (2, 0, 0))
        self.assertEqual(self.service.fetch_match_report.call_count, 1)
        self.assertEqual(self.service.transfers, ["valid", "gone"])
        self.assertEqual(len(list((self.home / "pw-reports").glob("*.json"))), 3)

    def test_migrate_cached_video_expiry_without_losing_score(self):
        self.service.inputs = [row("zip")]
        self.service.old = []
        directory = self.home / "pw-reports"
        directory.mkdir()
        ident = pw.key("zip")
        score = pw.season_record(season_row("zip"), ident, PLAYER)
        score.update(expired=True, available=False)
        score.pop("videoExpired")
        path = directory / (pw.digest(PLAYER + ident) + ".json")
        pw.save(path, score)
        s = self.sync()
        self.assertEqual((s["downloaded"], s["expired"]), (1, 0))
        saved = pw.load(path)
        self.assertTrue(saved["videoExpired"] and saved["available"] and not saved["expired"])
        self.assertEqual(self.service.transfers, ["zip"])

    def test_200_missing_is_distinct_from_auth_limit_and_bad_data(self):
        for code, message, error in [(100, "demo not found", pw.Expired), (100, "限流", pw.RateLimit),
                                    (401, "not found", pw.Auth), (100, "invalid token", pw.Auth),
                                    (100, "unknown", ValueError), (901, "not found", ValueError)]:
            with self.subTest(message=message), self.assertRaises(error):
                pw.check_download_reply(json.dumps(dict(code=code, msg=message)).encode())
        pw.check_download_reply(DEMO)
        response = MagicMock(is_redirect=False, status_code=200, headers={})
        response.__enter__.return_value = response
        response.iter_content.return_value = [b'{"code":100,"message":"Not Found"}']
        with patch.object(pw.requests.Session, "get", return_value=response), patch.object(pw.time,"sleep"):
            with self.assertRaises(pw.Expired):
                pw.Transport().transfer("https://" + pw.API + "/demo", {}, self.home/"reply", SECRET)

    def test_missing_demos_do_not_block_other_files_or_repeat_each_pass(self):
        self.service.inputs = []
        self.service.old = [dict(season_row(str(i)), replay_video_expired=True) for i in range(7)]
        transfer = self.service.transfer
        def attempt(mid, *args):
            if int(mid) < 4:
                raise pw.Expired()
            return transfer(mid, *args)
        self.service.transfer = Mock(side_effect=attempt)
        with patch.object(pw,"MAX_ATTEMPTS",2):
            s = self.sync()
            self.assertEqual((s["expired"],s["downloaded"],s["state"]), (2,0,"paused"))
        s = self.sync()
        self.assertEqual((s["expired"],s["downloaded"],s["failed"],s["state"]), (4,3,0,"complete"))
        self.assertEqual(self.sync()["expired"], 4)
        self.assertEqual(self.service.transfer.call_count, 7)
        self.nonce = "3" * 32
        self.marker.write_text(self.nonce)
        self.service.transfer.side_effect = transfer
        self.assertEqual(self.sync()["downloaded"], 6)
        self.assertEqual(self.sync()["downloaded"], 7)

    def test_conflicting_scores_stay_unverified(self):
        self.service.inputs = [season_row("a")]
        self.service.old = [season_row("a", kills=(0, 0, 0))]
        s = self.sync()
        self.assertEqual((s["state"], s["verified"], s["eligible"], s["failed"]), ("partial", 0, 0, 1))
        self.assertFalse(self.service.transfers)

    def test_season_batch_indexes_all_and_fetches_newest_three_first(self):
        self.service.inputs = []
        self.service.old = [season_row(str(i), f"2026-12-27 18:59:59.00{i}") for i in (2, 4, 1, 3)]
        s = self.sync()
        self.assertEqual((s["state"], s["verified"], s["eligible"], s["downloaded"]), ("paused", 4, 4, 3))
        self.assertEqual(self.service.transfers, ["4", "3", "2"])
        s = self.sync()
        self.assertEqual((s["state"], s["downloaded"]), ("complete", 4))
        self.assertEqual(self.service.transfers, ["4", "3", "2", "1"])
        self.assertFalse(self.service.reports)

    def test_report_unavailable_defers_batch_without_failed_matches(self):
        transport = pw.Transport()
        response = Mock(status_code=200)
        response.json.return_value = dict(code=901, data=[])
        with patch.object(transport.client, "request", return_value=response), patch.object(pw.time, "sleep"):
            with self.assertRaises(pw.ReportUnavailable):
                transport.post("https://" + pw.API + "/match-api/report")
            with self.assertRaises(ValueError):
                transport.get("https://" + pw.API + "/user-info")
        self.service.fetch_match_report = Mock(side_effect=pw.ReportUnavailable)
        s = self.sync()
        self.assertEqual((s["state"], s["issue"], s["failed"], s["checkedMatches"]), ("error", "report901", 0, 0))
        self.assertEqual(self.service.fetch_match_report.call_count, 1)
        self.assertFalse(list((self.home / "pw-sync-retry").glob("*.json")))
        self.assertFalse(self.service.transfers)

    def test_dedup_order_bounds_privacy(self):
        s = self.sync()
        self.assertEqual((s["state"], s["found"], s["checkedMatches"], s["eligible"],
                          s["downloaded"], s["expired"], s["failed"]), ("complete", 4, 4, 3, 2, 1, 0))
        self.assertEqual(self.service.reports, ["new", "zip", "expired", "zero"])
        self.assertEqual(self.service.transfers, ["new", "zip"])
        self.assertTrue((self.home/"perfect-import"/(pw.key("PVP@zip")+".zip")).is_file())
        self.assertFalse((self.home/"not-extracted.dem").exists())
        self.assertEqual(self.sync()["downloaded"], 2)
        self.assertEqual(len(self.service.transfers), 2)
        self.assertEqual(len(self.service.reports), 4)

    def test_only_new_downloads_get_receipts(self):
        manual = self.home / "perfect-import"
        manual.mkdir()
        (manual / (pw.key("new") + ".dem")).write_bytes(DEMO)
        self.assertEqual(self.sync()["downloaded"], 2)
        receipts = list((self.home/"pw-downloads").glob("*.json"))
        self.assertEqual(len(receipts), 1)
        item = pw.load(receipts[0])
        self.assertEqual(receipts[0].stem, pw.digest(PLAYER + pw.key("zip")))
        file = manual / (pw.key("zip") + ".zip")
        self.assertEqual(item["sha256"], hashlib.sha256(file.read_bytes()).hexdigest().upper())
        self.assertEqual(item["modified"], file.stat().st_mtime_ns // 100)
        self.assertEqual(item["size"], file.stat().st_size)
        self.assertEqual(item["extension"], ".zip")
        self.assertEqual(item["key"], pw.key("zip"))

    def test_missing_and_ambiguous(self):
        self.service.old = []
        self.service.inputs = [row(k) for k in ("wrong", "ambiguous", "mismatch", "partial", "unknown", "older")]
        s = self.sync()
        self.assertEqual((s["found"], s["checkedMatches"], s["failed"], s["downloaded"]), (5, 5, 4, 1))
        self.assertEqual(self.service.transfers, ["partial"])

    def test_broken_newest_do_not_starve_older(self):
        self.service.old = []
        self.service.broken = {"a", "b", "c"}
        self.service.inputs = [row(k, NOW-i) for i,k in enumerate("abcd")]
        self.assertEqual(self.sync()["state"], "paused")
        self.assertFalse((self.home/"download.part").exists())
        s = self.sync()
        self.assertEqual((s["state"], s["failed"], s["downloaded"]), ("complete", 3, 1))
        self.assertEqual(self.service.transfers, list("abcd"))
        self.nonce = "2"*32
        self.marker.write_text(self.nonce)
        self.service.broken.clear()
        self.sync()
        self.assertEqual(self.sync()["downloaded"], 4)

    def test_paging_and_repeated_pages(self):
        self.service.get_candidate_season_records = Mock(return_value=[dict(season="A")])
        def read(user, token, size, season=None, **opts):
            return [row("a" if self.service.page == 1 else "b")] if season else [row("a")]
        self.service.get_match_list_records = read
        s = self.sync()
        self.assertTrue(s["limited"])
        self.assertEqual(s["found"], 2)
        self.assertCountEqual(self.service.transfers, ["a","b"])
        self.assertEqual(self.service.page, 1)

    def test_stops(self):
        self.space.return_value.free = 13*pw.GIB
        self.assertEqual(self.sync()["state"], "disk")
        self.service.get_match_list_records = Mock(side_effect=pw.Auth())
        self.assertEqual(self.sync()["state"], "auth")
        self.service.get_match_list_records = Mock(side_effect=ValueError())
        self.assertEqual(self.sync()["state"], "error")
        self.assertFalse(self.service.transfers)
        self.marker.unlink()
        self.batch().execute()

    def enable_moments(self):
        self.moment_root = self.home / "CS2 Highlights" / "完美时刻"
        self.moment_root.parent.mkdir()
        no_wait = patch.object(pw.time, "sleep")
        no_wait.start()
        self.addCleanup(no_wait.stop)

    def test_expired_to_moments_is_separate_authenticated_locally_and_idempotent(self):
        self.enable_moments()
        replies = [moments_page(moment(), moment("new", NOW, vid="already-present")), mp4_response()]
        with patch.object(pw.requests.Session, "get", side_effect=replies) as get:
            first = self.sync()
            self.assertEqual((first["state"], first["moments"], first["momentRounds"], first["momentFailed"]),
                             ("complete", 1, 1, 0))
            self.assertEqual((first["downloaded"], first["expired"]), (2, 1))
            second = self.sync()
            self.assertEqual((second["moments"], second["momentRounds"], second["momentFailed"]), (1, 1, 0))
            self.assertEqual(get.call_count, 2)
            page, download = get.call_args_list
            self.assertEqual(page.args, (pw.MOMENT_LIST,))
            self.assertEqual(page.kwargs["params"], dict(toSteamId=PLAYER, pageNum=1, pageSize=20))
            self.assertEqual(download.args, (CLIP_URL,))
            self.assertEqual(download.kwargs["headers"], {"Referer": "https://appactivity.wmpvp.com/"})
            self.assertNotIn(SECRET, str(get.call_args_list))
            self.assertNotIn(PLAYER, str(download))
            for req in (page, download):
                self.assertFalse(req.kwargs["allow_redirects"])
        receipt, = self.moment_root.glob("*.json")
        saved, = self.moment_root.glob("*.mp4")
        self.assertEqual(saved.read_bytes(), CLIP)
        self.assertNotIn(CLIP_URL, receipt.read_text())
        self.assertEqual(pw.load(receipt)["clips"][0]["sha256"], hashlib.sha256(CLIP).hexdigest().upper())
        self.assertFalse(list(self.home.rglob("*.part")))
        saved.write_bytes(b"changed")
        with patch.object(pw.requests.Session, "get") as get:
            self.assertEqual(self.sync()["momentFailed"], 1)
            get.assert_not_called()
        self.assertEqual(saved.read_bytes(), b"changed")

    def test_moments_new_and_cached_demo_misses_verify_two_rounds_once(self):
        self.enable_moments()
        self.service.inputs = [season_row("old", kills=(1, 2, 0))]
        self.service.old = []
        self.service.transfer = Mock(side_effect=pw.Expired)
        entries = [moment("old", NOW, matchRound=n, vid=str(n), killCount=4) for n in (9, 6)]
        with patch.object(pw.requests.Session, "get", side_effect=[moments_page(*entries), mp4_response(),
                                                                   mp4_response()]) as get:
            self.assertEqual(self.sync()["momentRounds"], 2)
            self.assertEqual(self.sync()["moments"], 1)
            self.assertEqual(get.call_count, 3)
            self.service.transfer.assert_called_once()
        receipt, = self.moment_root.glob("*.json")
        self.assertEqual([c["round"] for c in pw.load(receipt)["clips"]], [6, 9])

    def test_moments_unrelated_account_round_and_invalid_media_rejected(self):
        self.enable_moments()
        invalid = [moment(viewSteamId="other"), moment(killCount=4), moment(album=True),
                   moment(matchRound=0), moment(ms=NOW), moment(mapName="de_other"),
                   moment("unrelated"), moment(killCount=2), moment(platform=4), moment(videoStatus=0)]
        for url in ("http://highlights.wmpvp.com/v.mp4", "https://cdn.wmpvp.com/a.mp4", CLIP_URL+"?token=abc",
                    "https://highlights.wmpvp.com.bad.invalid/h", "https://login@highlights.wmpvp.com/v"):
            item = moment()
            item["videoInfo"]["playInfoList"][0]["playURL"] = url
            invalid.append(item)
        for n, item in enumerate(invalid):
            item["vid"] = str(n)
        with patch.object(pw.requests.Session, "get", side_effect=[moments_page(*invalid)]) as get:
            self.assertEqual(self.sync()["moments"], 0)
            self.assertEqual(get.call_count, 1)
        self.assertFalse(list(self.moment_root.iterdir()))

    def test_moments_rate_limit_and_cancellation_never_publish_partial_media(self):
        self.enable_moments()
        limited = moments_page()
        limited.status_code = 429
        with patch.object(pw.requests.Session, "get", side_effect=[limited]):
            sync = self.sync()
            self.assertEqual((sync["state"], sync["expired"], sync["momentIssue"]), ("complete", 1, "rate"))
        bad = mp4_response()
        bad.iter_content.return_value = [CLIP[:150]]
        with patch.object(pw.requests.Session, "get", side_effect=[moments_page(moment()), bad]):
            self.assertEqual(self.sync()["momentFailed"], 1)
        def cancel():
            yield CLIP[:500]
            self.marker.unlink()
            yield CLIP[500:]
        cancelled = mp4_response()
        cancelled.iter_content.return_value = cancel()
        with patch.object(pw.requests.Session, "get", side_effect=[moments_page(moment()), cancelled]):
            self.batch().execute()
        self.assertFalse(list(self.moment_root.iterdir()))
        self.assertFalse(list(self.home.rglob("*.part")))

    def test_moments_pagination_stops_on_repeated_page(self):
        self.enable_moments()
        entries = [moment(vid=str(i)) for i in range(20)]
        with patch.object(pw.requests.Session, "get", return_value=moments_page(*entries)) as get:
            self.assertEqual(len(list(pw.read_moments(PLAYER, lambda: None))), 1)
            self.assertEqual([a.kwargs["params"]["pageNum"] for a in get.call_args_list], [1, 2])

    def test_redirect_policy(self):
        for value in ("http://"+pw.API, "https://evil.invalid/", "https://x.wmpvp.com.evil.invalid/",
                      "https://a@"+pw.API, "https://"+pw.API+":9999/"):
            with self.assertRaises(ValueError):
                pw.check_url(value, True)
        pw.check_url("https://cdn.wmpvp.com/demo", True)
        with self.assertRaises(ValueError):
            pw.check_url("https://cdn.wmpvp.com/demo")

    def test_only_exact_demo_oss_host_and_only_for_media(self):
        target = "https://" + OSS + "/a.dem"
        self.assertEqual(pw.check_url(target, media=True), OSS)
        with self.assertRaises(ValueError):
            pw.check_url(target)
        for host in ("other.oss-cn-beijing.aliyuncs.com", "sub." + OSS, OSS + ".invalid",
                     OSS + ":8443", "demo@" + OSS):
            with self.subTest(host=host), self.assertRaises(ValueError):
                pw.check_url("https://" + host + "/a.dem", media=True)
        redirect = MagicMock(is_redirect=True, headers={"Location": target})
        media = MagicMock(is_redirect=False, status_code=200, headers={})
        redirect.__enter__.return_value = redirect
        media.__enter__.return_value = media
        media.iter_content.return_value = [DEMO]
        with patch.object(pw.requests.Session, "get", side_effect=[redirect, media]) as get:
            output = self.home / "test.dem"
            pw.Transport().transfer("https://" + pw.API + "/demo", {"X-Test": SECRET}, output, SECRET)
            self.assertEqual(output.read_bytes(), DEMO)
            self.assertEqual(get.call_args_list[0].kwargs["headers"], {"X-Test": SECRET})
            self.assertEqual(get.call_args.args, (target,))
            self.assertEqual(get.call_args.kwargs["headers"], {})

    def test_ipv4_fallback_keeps_host_and_reuses_result(self):
        reply = MagicMock(status_code=200, text="2001:db8::42")
        reply.__enter__.return_value = reply
        lookup = [(socket.AF_INET, socket.SOCK_STREAM, 6, "", ("192.0.2.7", 443))]
        with patch.object(pw.requests.Session, "get", return_value=reply) as get, \
                patch.object(socket, "getaddrinfo", return_value=lookup) as resolve, \
                patch("urllib3.HTTPSConnectionPool") as connection:
            pool = connection.return_value.__enter__.return_value
            response = pool.urlopen.return_value
            response.status = 200
            response.read.side_effect = [b"127.0.0.1", b"1.2.3.4\n"]
            transport = pw.Transport()
            self.assertEqual(transport.address(), "1.2.3.4")
            self.assertEqual(transport.address(), "1.2.3.4")
            self.assertEqual(get.call_count, 2)
            hosts = ["ifconfig.me", "api.ipify.org"]
            self.assertEqual(resolve.call_args_list,
                             [call(host, 443, socket.AF_INET, socket.SOCK_STREAM) for host in hosts])
            for host, opened, sent in zip(hosts, connection.call_args_list, pool.urlopen.call_args_list):
                self.assertEqual(opened.args, ("192.0.2.7",))
                self.assertEqual(opened.kwargs["assert_hostname"], host)
                self.assertEqual(opened.kwargs["server_hostname"], host)
                self.assertEqual(opened.kwargs["cert_reqs"], "CERT_REQUIRED")
                self.assertEqual(sent.kwargs["headers"], {"Host": host})
                self.assertFalse(sent.kwargs["redirect"])
                self.assertFalse(sent.kwargs["retries"])
            self.assertEqual(response.close.call_count, 2)

    def test_ipv4_unavailable_is_not_a_failed_match(self):
        with patch.object(pw.requests.Session, "get", side_effect=pw.requests.RequestException), \
                patch.object(socket, "getaddrinfo", side_effect=socket.gaierror):
            self.service.address = pw.Transport().address
            s = self.sync()
        self.assertEqual((s["state"], s["issue"], s["failed"]), ("error", "network", 0))
        self.assertFalse(self.service.transfers)
        self.assertFalse(list((self.home / "pw-sync-retry").glob("*.json")))

    def test_bad_zip_rejected(self):
        path = self.home/"x"
        with zipfile.ZipFile(path, "w") as file:
            file.writestr("a.dem", DEMO)
            file.writestr("b.dem", DEMO)
        with self.assertRaises(ValueError):
            pw.extension(path)
        with zipfile.ZipFile(path, "w") as file:
            file.writestr("a.dem", DEMO)
        path.write_bytes(path.read_bytes().replace(b"DDD", b"FFF", 1))
        with self.assertRaises(zipfile.BadZipFile):
            pw.extension(path)

    def test_limit_and_empty(self):
        self.service.old = self.service.inputs = []
        self.service.get_candidate_season_records = Mock(return_value=[dict(season="A", match_count=20)])
        self.assertTrue(self.sync()["limited"])
        self.service.valid_list = False
        self.assertEqual(self.sync()["state"], "error")


if __name__ == "__main__":
    unittest.main()
