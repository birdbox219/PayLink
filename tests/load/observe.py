"""Capture aggregate queue and worker health from the local test stack only."""
import csv
from datetime import datetime, timezone
import json
import os
import sys
import time
from urllib.request import Request, urlopen
from urllib.error import HTTPError

base = f"http://127.0.0.1:{int(os.getenv('API_PORT', '8080'))}/api/"
login = json.dumps(dict(identifier=os.environ['STAFF_EMAIL'], password=os.environ['FIXTURE_PASSWORD'])).encode()
token = None
writer = csv.writer(sys.stdout, lineterminator='\n')
fields = ['unpublished', 'lateOutbox', 'undelivered', 'lateDeliveries', 'overdueBatches']
writer.writerow(['utc', 'broker', 'queued', 'deadLetters', *fields])
for sample in range(int(sys.argv[1])):
    start = time.monotonic()
    for attempt in range(2):
        if not token:
            with urlopen(Request(base + 'auth/login', login, {'Content-Type': 'application/json'}), timeout=5) as res:
                token = json.load(res)['accessToken']
        try:
            with urlopen(Request(base + 'admin/operations', headers={'Authorization': 'Bearer ' + token}), timeout=5) as res:
                health = json.load(res)
            break
        except HTTPError as error:
            if error.code != 401 or attempt:
                raise
            token = None
    writer.writerow([datetime.now(timezone.utc).strftime('%FT%TZ'), health['broker'], health['queued'],
                     health['deadLetters'], *(health['backlog'][key] for key in fields)])
    sys.stdout.flush()
    time.sleep(max(0, 10 - (time.monotonic() - start)))
