"""Private peer-only HTTPS for compressed CS2 heat layers.

The running content server revalidates its cache weekly, even when the
consumer PC is offline. There is no public listener or remote update command.
"""
from __future__ import annotations

import argparse
import gzip
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from ipaddress import IPv4Address, IPv4Network
import logging
import os
from pathlib import Path
import re
import ssl
import subprocess
import sys
import time

from online import DAY, require, sha
from publish import read

LOG = logging.getLogger('pro-feed')
LAYER = re.compile(r'/v1/([A-F0-9]{64})\.br')
TAILNET = IPv4Network('100.64.0.0/10')


def next_refresh(status):
    if not status:
        return 0
    checked = status['checkedAt']
    return checked + (DAY if status.get('blocked') else 7*DAY)


class ReadOnly(BaseHTTPRequestHandler):
    protocol_version = 'HTTP/1.1'
    server_version = 'CS2Heat'
    sys_version = ''

    def log_message(self, *args):
        pass  # No client addresses, paths, headers, query parameters or accounts.

    def do_GET(self):
        if self.path == '/v1/catalog.json':
            data = (self.server.folder/'catalog.json').read_bytes()
            tag = '"' + sha(data).upper() + '"'
            unchanged = self.headers.get('If-None-Match') == tag
            self.send_response(304 if unchanged else 200)
            self.send_header('Cache-Control', 'private, no-cache')
            self.send_header('ETag', tag)
            self.send_header('Vary', 'Accept-Encoding')
            if unchanged:
                self.end_headers()
                LOG.info('Catalog unchanged, no body')
                return
            if 'gzip' in self.headers.get('Accept-Encoding', '').lower():
                data = gzip.compress(data, compresslevel=5, mtime=0)
                self.send_header('Content-Encoding', 'gzip')
            self.send_header('Content-Type', 'application/json')
            LOG.info('Catalog served (%d bytes)', len(data))
        else:
            match = LAYER.fullmatch(self.path)
            path = self.server.folder/(match[1]+'.br') if match else None
            if not path or path.is_symlink() or not path.is_file() or path.stat().st_size > 5 << 20:
                self.send_error(404)
                return
            data = path.read_bytes()
            self.send_response(200)
            # The binary format itself is Brotli-compressed: no HTTP br encoding.
            self.send_header('Content-Type', 'application/octet-stream')
            self.send_header('Cache-Control', 'private, immutable, max-age=31536000')
            self.send_header('ETag', '"' + match[1] + '"')
        self.send_header('Content-Length', str(len(data)))
        self.end_headers()
        self.wfile.write(data)


class Feed(ThreadingHTTPServer):
    def __init__(self, root, config):
        self.root, self.folder = root, root/'static'
        bind, peer, port = config['bind'], config['peer'], config['port']
        require(IPv4Address(bind) in TAILNET and IPv4Address(peer) in TAILNET and
                bind != peer and 1024 <= port <= 65535, 'private Tailscale addresses required')
        self.peer = peer
        self.context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
        self.context.minimum_version = ssl.TLSVersion.TLSv1_2
        self.context.load_cert_chain(root/'ssl/cert.pem', root/'ssl/key.pem')
        self.worker = None
        self.revalidate = self.due()
        super().__init__((bind, port), ReadOnly)

    def get_request(self):
        sock, addr = super().get_request()
        if addr[0] != self.peer:
            sock.close()
            raise ConnectionAbortedError()
        sock.settimeout(12)
        try:
            return self.context.wrap_socket(sock, server_side=True, do_handshake_on_connect=False), addr
        except OSError:
            sock.close()
            raise

    def handle_error(self, request, client_address):
        LOG.warning('Peer request interrupted')

    def due(self):
        return next_refresh(read(self.root/'state/refresh.json', {}))

    def service_actions(self):
        # Standard server cache maintenance. A separate, bounded process
        # means an upstream failure never stalls the current read-only catalog.
        now = time.time()
        if self.worker:
            code = self.worker.poll()
            if code is not None:
                self.worker = None
                self.revalidate = self.due() if code == 0 else now + 6*3600
                LOG.info('Revalidation finished (%s)', code)
            elif now - self.started > 3 * 3600:
                self.worker.terminate()
            return
        if now >= self.revalidate:
            self.revalidate = self.due()
            if now >= self.revalidate:
                self.started = now
                self.worker = subprocess.Popen([sys.executable, Path(__file__).with_name('publish.py'), self.root],
                                               stdin=subprocess.DEVNULL)


if __name__ == '__main__':
    ap = argparse.ArgumentParser()
    ap.add_argument('root', type=Path)
    args = ap.parse_args()
    logging.basicConfig(level=logging.INFO)
    os.umask(0o077)
    root = args.root.resolve()
    with Feed(root, read(root/'state/peer.json')) as server:
        LOG.info('Private heat catalog ready')
        server.serve_forever(poll_interval=2)
