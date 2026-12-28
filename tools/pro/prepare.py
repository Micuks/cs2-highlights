#!/usr/bin/env python3
"""Build disposable statistics from pinned public event demos, on a build host."""
import argparse
import hashlib
import json
import os
from pathlib import Path, PurePosixPath
import re
import shutil
import subprocess
import tempfile
from urllib.parse import quote, urlsplit
from urllib.request import urlopen

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[1]
REPOS = {"blanchon/opencs2_dataset_demo", "cs2povarchive/cs2-demos"}


def check(condition, label):
    if not condition:
        raise ValueError(label)


def digest(path):
    h = hashlib.sha256()
    with path.open("rb") as f:
        for chunk in iter(lambda: f.read(1024 * 1024), b""):
            h.update(chunk)
    return h.hexdigest()


def parse_one(row, session, args):
    key = row["id"] + "-" + row["map"]
    repo, name, sha = row["repo"], row["path"], row["sha256"]
    check(re.fullmatch(r"[0-9]{7}-de_[a-z0-9_]+", key), "match key")
    check(repo in REPOS and re.fullmatch(r"[0-9a-f]{64}", sha), key)
    path = PurePosixPath(name)
    check(not path.is_absolute() and ".." not in path.parts and "\\" not in name and
          path.suffix == ".dem" and 0 < row["size"] < 2**31, key)
    result = args.output / (key + ".json")
    receipt = result.with_suffix(".verified")
    fingerprint = hashlib.sha256((session + sha).encode()).hexdigest()
    if (result.is_file() and not result.is_symlink() and receipt.is_file() and
            not receipt.is_symlink() and receipt.read_text() == fingerprint + " " + digest(result)):
        return "cached"
    with tempfile.TemporaryDirectory(dir=args.scratch) as stage:
        work = Path(stage).resolve()
        if args.demo_dir:
            demo = args.demo_dir.resolve() / (sha + ".dem")
            if not demo.exists():
                demo = args.demo_dir.resolve() / repo / path
            check(not demo.is_symlink() and demo.is_file(), f"Missing local Demo {key}")
        else:
            check(shutil.disk_usage(work).free > row["size"] + 1024**3, "scratch disk full")
            demo = work / "input.dem"
            uri = args.endpoint.rstrip("/") + "/datasets/" + repo + "/resolve/main/" + quote(name)
            with urlopen(uri, timeout=90) as response, demo.open("xb") as out:
                check(urlsplit(response.geturl()).scheme == "https", "redirect protocol")
                for chunk in iter(lambda: response.read(1024 * 1024), b""):
                    check(out.tell() + len(chunk) <= row["size"], "size " + key)
                    out.write(chunk)
        check(demo.stat().st_size == row["size"] and digest(demo) == sha, "digest " + key)
        with demo.open("rb") as f:
            check(f.read(8) == b"PBDEMS2\0", "header " + key)
        with (HERE / "actors.json").open("rb") as roster:
            subprocess.run([args.parser, demo], cwd=work, stdin=roster, check=True,
                           stdout=subprocess.DEVNULL, timeout=600)
        with tempfile.TemporaryDirectory(dir=args.output) as tmp:
            staged = Path(tmp) / "ref.json"
            shutil.copyfile(work / "ref.json", staged)
            meta = json.loads(staged.read_bytes())
            check(meta["roster"] == 10 and sorted(meta["score"]) == row["score"], "score " + key)
            check(sorted(p["key"] for p in meta["players"]) == sorted(row["players"]) and
                  all(p["replay"]["map"] == row["map"] for p in meta["players"]), "roster " + key)
            proof = Path(tmp) / "verified"
            proof.write_text(fingerprint + " " + digest(staged))
            os.replace(staged, result)
            os.replace(proof, receipt)
        return "verified"


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    source = parser.add_mutually_exclusive_group(required=True)
    source.add_argument("--demo-dir", type=Path, help="Read local <sha256>.dem or <repo>/<path>")
    source.add_argument("--download", action="store_true", help="Explicitly fetch pinned public Demos")
    parser.add_argument("--endpoint", default="https://huggingface.co")
    parser.add_argument("--scratch", type=Path)
    parser.add_argument("--output", type=Path, default=ROOT / ".cache/pro/verified")
    parser.add_argument("--parser", type=Path, default=ROOT / ".cache/pro/parse-reference")
    parser.add_argument("--only", help="Test one match-map key, for example 2394879-de_mirage")
    args = parser.parse_args()
    check(urlsplit(args.endpoint).scheme == "https", "HTTPS required")
    args.parser = args.parser.resolve()
    args.output.mkdir(parents=True, exist_ok=True)
    check(not args.output.is_symlink(), "unexpected output symlink")
    rows = json.loads((HERE / "sources.json").read_bytes())["maps"]
    if args.only:
        rows = [r for r in rows if r["id"] + "-" + r["map"] == args.only]
        check(len(rows) == 1, "unknown key")
    session = digest(args.parser) + digest(HERE / "actors.json")
    for i, row in enumerate(rows, start=1):
        print(i, len(rows), row["id"], row["map"], parse_one(row, session, args), flush=True)


if __name__ == "__main__":
    main()
