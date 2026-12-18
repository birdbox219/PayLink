"""Local-only recovery rehearsal using a signed callback from the real TopUpNet mock."""
from contextlib import ExitStack
from http.server import BaseHTTPRequestHandler, HTTPServer
import json
import os
from pathlib import Path
from queue import Queue
import secrets
import socket
import subprocess
from threading import Thread
import time
from urllib.request import Request, urlopen

os.environ['API_PORT'] = '18290'
from prepare import fund, post

api = 'src/PayLink.Api/bin/Release/net10.0/PayLink.Api.dll'
mock = 'mocks/PayLink.MockBillerHost/bin/Release/net10.0/PayLink.MockBillerHost.dll'
events = Queue()


class Receiver(BaseHTTPRequestHandler):
    def log_message(self, *args):
        pass

    def do_POST(self):
        assert self.path == '/callback'
        body = self.rfile.read(int(self.headers['Content-Length']))
        headers = {name: self.headers[name] for name in
                   ['Content-Type', 'X-TopUpNet-Timestamp', 'X-TopUpNet-Signature']}
        events.put((body, headers))
        self.send_response(200)
        self.end_headers()


def wait_until(check, timeout=60):
    end = time.monotonic() + timeout
    while time.monotonic() < end:
        try:
            if check():
                return
        except OSError:
            pass
        time.sleep(0.25)
    raise TimeoutError('Local fixture did not become ready')


def docker(*args, data=None, env=None):
    return subprocess.run(['docker', *args], check=True, input=data, env=env, stdout=subprocess.PIPE).stdout


def sql(db, query):
    return docker('exec', '-i', db, 'psql', '-X', '-At', '-v', 'ON_ERROR_STOP=1',
                  '-U', 'postgres', '-d', 'paylink', data=query.encode()).decode().strip()


def stop(process):
    if process.poll() is None:
        process.terminate()
        try:
            process.wait(timeout=10)
        except subprocess.TimeoutExpired:
            process.kill()
            process.wait()


def start(stack, binary, port, env):
    process = subprocess.Popen(['dotnet', binary, '--urls', f'http://127.0.0.1:{port}'],
                               env=env, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    stack.callback(stop, process)

    def ready():
        if process.poll() is not None:
            raise RuntimeError(f'Fixture on port {port} failed')
        with urlopen(f'http://127.0.0.1:{port}/health', timeout=2) as result:
            return result.status == 200

    wait_until(ready)
    return process


def verify(db):
    assert sql(db, 'SELECT "State" FROM payments') == 'Completed'
    assert sql(db, 'SELECT "Kind" FROM journals ORDER BY 1').splitlines() == ['Capture', 'Funding', 'Hold']
    sql(db, Path('tests/operations/check.sql').read_text())


def confirm(port):
    url = f'http://127.0.0.1:{port}/api/webhooks/topupnet'
    with urlopen(Request(url, body, headers), timeout=15) as response:
        assert response.status == 200


with ExitStack() as stack:
    for port in [55617, 55618, 18290, 18291, 18292, 18293]:
        with socket.socket() as probe:
            probe.bind(('127.0.0.1', port))

    secret = secrets.token_hex(32)
    env = dict(os.environ, POSTGRES_PASSWORD=secrets.token_hex(32), PAYLINK_API_PASSWORD=secrets.token_hex(32),
               Database__Host='127.0.0.1', Database__Port='55617', Database__Username='paylink_api',
               Authentication__Issuer='gap', Authentication__Audience='gap', Authentication__SigningKey=secrets.token_hex(32),
               RabbitMq__Enabled='false', Outbox__EnablePublisherWorker='false',
               Billers__TopUpNet__BaseUrl='http://127.0.0.1:18293/', Billers__TopUpNet__SigningSecret=secret)
    env['Database__Password'] = env['PAYLINK_API_PASSWORD']
    names = []
    for port in [55617, 55618]:
        name = 'paylink-gap-' + secrets.token_hex(6)
        docker('run', '-d', '--name', name, '-p', f'127.0.0.1:{port}:5432', '-e', 'POSTGRES_DB=paylink',
               '-e', 'PAYLINK_API_PASSWORD', '-e', 'POSTGRES_PASSWORD', 'postgres:17-alpine', env=env)
        stack.callback(docker, 'rm', '-fv', name)
        wait_until(lambda: subprocess.run(['docker', 'exec', name, 'pg_isready', '-h', '127.0.0.1',
                                         '-U', 'postgres', '-d', 'paylink'], stdout=subprocess.DEVNULL).returncode == 0)
        sql(name, Path('infra/postgres/01-api-role.sql').read_text())
        names.append(name)
    source, target = names
    subprocess.run(['dotnet', api, '--migrate'], check=True, stdout=subprocess.DEVNULL,
                   env=dict(env, Database__Username='postgres', Database__Password=env['POSTGRES_PASSWORD']))
    relay = stack.enter_context(HTTPServer(('127.0.0.1', 18292), Receiver))
    Thread(target=relay.serve_forever, daemon=True).start()
    stack.callback(relay.shutdown)
    start(stack, mock, 18293, dict(env, BILLER_MODE='TopUpNet', TopUpNet__SigningSecret=secret,
          TopUpNet__CallbackUrl='http://127.0.0.1:18292/callback', TopUpNet__CallbackDelayMilliseconds='12000'))
    live = start(stack, api, 18290, env)
    token = fund(0)
    quote = post('bills/inquire', dict(billerCode='topupnet', serviceCode='mobile',
                 accountReference='01012345678', declaredPrincipal='67.00'), token)
    payment = post('payments', dict(quoteId=quote['quoteId'], authorizedTotal=quote['total'], currency='EGP'), token)
    wait_until(lambda: sql(source, 'SELECT "State" FROM payments') == 'SentToBiller')
    backup = docker('exec', source, 'pg_dump', '-U', 'postgres', '-d', 'paylink', '-Fc')
    assert events.empty(), 'Provider response arrived before the backup finished'
    body, headers = events.get(timeout=25)
    assert json.loads(body)['paymentReference'] == payment['reference']
    confirm(18290)
    verify(source)
    stop(live)

    started = time.monotonic()
    docker('exec', '-i', target, 'pg_restore', '--exit-on-error', '--single-transaction', '-U', 'postgres',
           '-d', 'paylink', data=backup)
    assert sql(target, 'SELECT "State" FROM payments') == 'SentToBiller'
    recovered = dict(env, Database__Port='55618', Payments__EnableBackgroundWorker='false')
    paused = start(stack, api, 18291, recovered)
    confirm(18291)
    confirm(18291)
    verify(target)
    stop(paused)
    start(stack, api, 18291, dict(recovered, Payments__EnableBackgroundWorker='true'))
    time.sleep(3)
    verify(target)
    assert events.empty()
    print(f'Restored and reconciled within {time.monotonic() - started:.1f}s. One hold, one capture, no second funding debit.')
