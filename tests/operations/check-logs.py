"""Inspect a local Compose stream without printing raw logs or secrets."""
from collections import Counter
import os
from pathlib import Path
import re
import sys

values = {
    'login': [os.environ['FIXTURE_PASSWORD']],
    'identity': ['client@example.org', '01123456789', '01099999999', 'agent@example.org', '01234567890'],
    'kyc': ['SYNTHETIC-Approve', 'SYNTHETIC-Decline'],
    'payment': ['tok_visa_ok', 'tok_decline', 'METER-001', 'WATER-001', 'synthetic-push-device-01'],
}
values['secret'] = [line.partition('=')[2] for line in Path(sys.argv[1]).read_text().splitlines()
                    if line.partition('=')[0].endswith(('PASSWORD', 'KEY', 'SECRET'))]
assert values['secret'] and all(len(v) >= 12 for v in values['secret'])
matches = Counter()
lines = 0
for line in sys.stdin:
    lines += 1
    for group, samples in values.items():
        if any(value in line for value in samples):
            matches[group] += 1
    if re.search(r'(?i)bearer\s+eyJ|paylink_(?:access|refresh)=[^;\s]+', line):
        matches['session'] += 1
if not lines:
    raise SystemExit('No service logs collected')
print('Service log lines checked:', lines, 'Matching lines by category:', dict(matches))
if matches:
    raise SystemExit('Review service logging privately before promotion')
