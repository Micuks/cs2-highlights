#!/usr/bin/env python3
"""Build the private Windows x64 importer runtime with Python 3.8+ stdlib only.

Run python3 tools/PackagePerfectRuntime.py. No pip, installer or downloaded
module runs at build time. For local deployment extract the ZIP to pw-runtime
and run pw-runtime/python.exe -I -B perfect_sync.py from the history directory.
"""
import hashlib
import io
from pathlib import Path
import re
import tempfile
from urllib.parse import urlsplit
from urllib.request import urlopen
from zipfile import ZipFile, ZipInfo, ZIP_DEFLATED

ROOT = Path(__file__).resolve().parents[1]
LOCK = ROOT / "tools/PerfectRuntime.lock"
CACHE = ROOT / ".cache/pw-online"
OUTPUT = ROOT / "dist/PerfectRuntime.zip"
# Relative to python312.dll. Never import site, user packages or the script directory.
PTH = b"python312.zip\r\n.\r\npackages\r\n"


def digest(data):
    return hashlib.sha256(data).hexdigest()


def fetch(url, expected):
    source = urlsplit(url)
    name = source.path.rsplit("/", 1)[-1]
    if not (source.scheme == "https" and source.netloc in {"www.python.org", "files.pythonhosted.org"}
            and re.fullmatch(r"[a-zA-Z0-9._-]+\.(zip|whl)", name)):
        raise ValueError(f"Invalid package source: {url}")
    path = CACHE / name
    if path.is_file():
        data = path.read_bytes()
    else:
        with urlopen(url, timeout=90) as response:
            data = response.read()
    if digest(data) != expected:
        raise ValueError(f"SHA-256 mismatch for {path}")
    if not path.exists():
        path.write_bytes(data)
    return name, data


def assemble(lock):
    files = {LOCK.name: lock}
    seen = {LOCK.name.casefold()}
    for line in lock.decode("ascii").splitlines():
        if not line or line.startswith("#"):
            continue
        expected, url = line.split()
        name, data = fetch(url, expected)
        prefix = "packages/" if name.endswith(".whl") else ""
        with ZipFile(io.BytesIO(data)) as source:
            if not any("license" in Path(n).name.lower() for n in source.namelist()):
                raise ValueError(f"Missing license in {name}")
            for member in source.infolist():
                if member.is_dir():
                    continue
                target = prefix + member.filename
                if ("\\" in target or ":" in target or target.casefold() in seen
                        or any(p in {"", ".", ".."} for p in target.split("/"))):
                    raise ValueError(f"Unsafe or duplicate entry: {target}")
                seen.add(target.casefold())
                files[target] = source.read(member)
    files["python312._pth"] = PTH
    required = {
        "python.exe", "python312.dll", "python312.zip", "_ssl.pyd", "LICENSE.txt",
        "packages/brotli.py", "packages/_brotli.cp312-win_amd64.pyd",
        "packages/certifi/cacert.pem", "packages/packaging/tags.py",
        "packages/cs_demo_downloader/core/downloader_pwa.py",
        "packages/cs_demo_downloader/_vendor/cs_demo_pwa_signer/manifest.json",
        "packages/cs_demo_downloader/_vendor/cs_demo_pwa_signer/cp312-cp312-win_amd64/"
        "cs_demo_pwa_signer.cp312-win_amd64.pyd",
    }
    for package in ("requests", "urllib3", "charset_normalizer", "idna", "certifi", "cryptography", "cffi", "pycparser"):
        required.add(f"packages/{package}/__init__.py")
    if required - files.keys():
        raise ValueError(f"Missing runtime files: {sorted(required - files.keys())}")
    return files


def main():
    CACHE.mkdir(parents=True, exist_ok=True)
    OUTPUT.parent.mkdir(parents=True, exist_ok=True)
    files = assemble(LOCK.read_bytes())
    with tempfile.TemporaryDirectory(dir=OUTPUT.parent) as stage:
        archive = Path(stage) / OUTPUT.name
        with ZipFile(archive, "w") as output:
            for name, data in sorted(files.items()):
                entry = ZipInfo(name)  # Fixed timestamp and attributes across builds.
                entry.create_system = 3
                entry.external_attr = 0o100644 << 16
                output.writestr(entry, data, compress_type=ZIP_DEFLATED)
        with ZipFile(archive) as ready:
            if ready.testzip() is not None:
                raise ValueError("Runtime CRC check failed")
        archive.replace(OUTPUT)
    print(digest(OUTPUT.read_bytes()), OUTPUT)


if __name__ == "__main__":
    main()
