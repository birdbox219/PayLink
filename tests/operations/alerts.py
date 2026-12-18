"""Send aggregate operational alarms to a disposable loopback test receiver."""
from datetime import datetime, timezone
from http.server import BaseHTTPRequestHandler, HTTPServer
import json
import os
from pathlib import Path
import ssl
import sys
from threading import Thread
import time
from urllib.request import Request, urlopen


def alarms(status):
    if status['broker'] == 'Unavailable':
        yield 'broker_unavailable'
    if status['deadLetters']:
        yield 'dead_letter'
    for field, code in [('lateOutbox', 'publication_overdue'), ('lateDeliveries', 'delivery_overdue'),
                        ('undelivered', 'delivery_failed'), ('overdueBatches', 'batch_overdue')]:
        if status['backlog'][field]:
            yield code


class Receiver(BaseHTTPRequestHandler):
    def log_message(self, *args):
        pass

    def do_POST(self):
        payload = json.loads(self.rfile.read(int(self.headers['Content-Length'])))
        assert set(payload) == {'utc', 'code', 'source'}
        received.append(payload['code'])
        print(json.dumps(payload))
        self.send_response(204)
        self.end_headers()


def verify(status, source):
    expected = list(alarms(status))
    assert expected
    received.clear()
    for code in expected:
        payload = dict(utc=datetime.now(timezone.utc).isoformat(), code=code, source=source)
        with urlopen(Request(receiver, json.dumps(payload).encode(), {'Content-Type': 'application/json'}), timeout=5) as res:
            assert res.status == 204
    assert received == expected


def broker_check(ca):
    context = ssl.create_default_context(cafile=str(ca))
    base = 'https://localhost:8443/api/'
    request = Request(base + 'auth/login', json.dumps(dict(
        identifier='Admin@example.org', password=os.environ['FIXTURE_PASSWORD'])).encode(),
        {'Content-Type': 'application/json'})
    with urlopen(request, context=context, timeout=10) as response:
        token = json.load(response)['accessToken']
    request = Request(base + 'admin/operations', headers={'Authorization': 'Bearer ' + token})
    with urlopen(request, context=context, timeout=30) as response:
        health = json.load(response)
    assert health['degraded'] and health['broker'] == 'Unavailable'
    assert health['queued'] is None and health['deadLetters'] is None
    verify(health, 'local-broker-outage')
    assert 'broker_unavailable' in received


if __name__ == '__main__':
    started = time.monotonic()
    received = []
    with HTTPServer(('127.0.0.1', 0), Receiver) as server:
        receiver = f'http://127.0.0.1:{server.server_port}/alerts'
        Thread(target=server.serve_forever, daemon=True).start()
        try:
            # Explicit fixtures exercise routing without manufacturing real overdue financial work.
            fixture = dict(broker='Available', deadLetters=0,
                           backlog=dict(lateOutbox=0, lateDeliveries=0, undelivered=0, overdueBatches=0))
            assert not list(alarms(fixture))
            fixture['backlog'].update(lateDeliveries=1, undelivered=1, overdueBatches=1)
            verify(fixture, 'fixture')
            assert received == ['delivery_overdue', 'delivery_failed', 'batch_overdue']
            if len(sys.argv) > 1:
                broker_check(Path(sys.argv[1]))
        finally:
            server.shutdown()
    elapsed = time.monotonic() - started
    print(f'Local alert checks took {elapsed:.2f} seconds')
    assert elapsed < 300
