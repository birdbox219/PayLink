"""Prepare one-use mobile intents via public APIs on a disposable local stack."""
from concurrent.futures import ThreadPoolExecutor
import json
import os
import secrets
import sys
import uuid
from urllib.request import Request, urlopen
from urllib.error import HTTPError

base = 'http://127.0.0.1:' + str(int(os.getenv('API_PORT', '8080'))) + '/api/'

prefix = int(os.environ.get('PHONE_OFFSET', '1000000'))
password = secrets.token_urlsafe(24) + 'Aa!7'


def post(path, data, token=None):
    headers = {'Content-Type': 'application/json', 'Idempotency-Key': str(uuid.uuid4())}
    if token:
        headers['Authorization'] = 'Bearer ' + token
    try:
        with urlopen(Request(base + path, json.dumps(data).encode(), headers), timeout=30) as response:
            return json.load(response)
    except HTTPError as exc:
        raise RuntimeError(f'{path} HTTP {exc.code}') from None


def fund(index, warmup=False):
    phone = '015%08d' % (prefix + index)
    post('auth/register', dict(name='Load User', email=phone + '@example.org', phone=phone, password=password))
    token = post('auth/login', dict(identifier=phone, password=password))['accessToken']
    post('wallets/topup/card', dict(amount='500.00', currency='EGP', cardToken='tok_visa_ok'), token)
    if not warmup and os.getenv("PROFILE") == "soak":
        return dict(identifier=phone, password=password)
    return token


def quote(index):
    token = wallets[index % len(wallets)]
    if os.getenv('PROFILE') == 'soak':
        return dict(login=token, key=str(uuid.uuid4()), phone='010%08d' % (prefix + index))
    result = post('bills/inquire', dict(billerCode='topupnet', serviceCode='mobile',
                                       accountReference='010%08d' % (prefix + index), declaredPrincipal='67.00'), token)
    assert float(result['total']) == 68.01
    return dict(token=token, key=str(uuid.uuid4()), body=dict(quoteId=result['quoteId'],
                authorizedTotal=result['total'], currency='EGP'))


if __name__ == '__main__':
    count = int(sys.argv[1])
    os.umask(0o077)
    # Prime authentication, dispatch and settlement using separate valid wallets.
    # The SQL gate checks all four warm-ups before the arrival clock starts.
    for index in range(count, count + 4):
        token = fund(index, warmup=True)
        warm = post('bills/inquire', dict(billerCode='topupnet', serviceCode='mobile',
                    accountReference='010%08d' % (prefix + index), declaredPrincipal='67.00'), token)
        post('payments', dict(quoteId=warm['quoteId'], authorizedTotal=warm['total'], currency='EGP'), token)
    with ThreadPoolExecutor(8) as pool:
        # At most four payments per wallet, interleaved across the run.
        wallets = list(pool.map(fund, range((count + 3) // 4)))
        print('Funded', len(wallets), flush=True)
        intents = list(pool.map(quote, range(count)))
    assert len({x['key'] for x in intents}) == count
    if os.getenv('PROFILE') != 'soak':
        assert len({x['body']['quoteId'] for x in intents}) == count
    with open(sys.argv[2], 'x') as output:
        json.dump(intents, output)
