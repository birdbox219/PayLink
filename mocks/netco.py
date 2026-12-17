"""Simulate NetCo offline, using only the Python standard library."""
import argparse
import base64
import csv
from datetime import datetime, timedelta, timezone
from decimal import Decimal
import hashlib
import hmac
import io
import json
import os
import sys
from pathlib import Path
from zoneinfo import ZoneInfo


def stamp(value):
    return value.astimezone(timezone.utc).strftime("%Y-%m-%dT%H:%M:%S.0000000Z")


def simulate(source, cutoff, outcome, key):
    rows = list(csv.DictReader(source))
    if not rows or len(key) < 32:
        raise ValueError("A nonempty batch and a signing key of at least 32 bytes are required")
    batch = rows[0]["batchId"]
    day = datetime.strptime(batch, "NC-%Y%m%d").date()
    cairo = ZoneInfo("Africa/Cairo")
    end = datetime.combine(day, datetime.strptime(cutoff, "%H:%M").time(), cairo)
    output = io.StringIO()
    writer = csv.writer(output, lineterminator="\n")
    writer.writerow(["paymentRef", "externalRef", "principal", "currency", "outcome"])
    total = Decimal(0)
    for row in rows:
        if row["batchId"] != batch or row["serviceCode"] != "internet" or row["currency"] != "EGP":
            raise ValueError("Inconsistent NetCo batch")
        ref = row["paymentRef"]
        total += Decimal(row["principal"])
        writer.writerow([ref, "NC-" + ref, row["principal"], "EGP", outcome])
    content = output.getvalue()
    digest = hashlib.sha256(content.encode()).hexdigest()
    file_id = batch + "-result"
    start_utc, end_utc = stamp(end - timedelta(days=1)), stamp(end)
    amount = format(total.normalize(), "f")
    signed = "\n".join(["paylink-settlement-v1", "netco", base64.b64encode(file_id.encode()).decode(),
                        "MQ==", day.isoformat(), start_utc, end_utc, "1", str(len(rows)), amount, digest])
    signature = hmac.new(key, signed.encode(), "sha256").hexdigest()
    body = dict(fileId=file_id, schemaVersion="1", businessDate=day.isoformat(), coveredFrom=start_utc,
                coveredUntil=end_utc, isComplete=True, rowCount=len(rows), sha256Digest=digest, csvContent=content)
    # Preserve the decimal literal without a binary floating-point conversion.
    return json.dumps(body)[:-1] + ',"principalControlTotal":' + amount + '}', signature


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("batch", type=Path)
    parser.add_argument("--outcome", choices=["paid", "refused"], required=True)
    parser.add_argument("--cutoff", default=os.getenv("NETCO_CUTOFF", "18:00"))
    args = parser.parse_args()
    with args.batch.open(encoding="utf-8", newline="") as source:
        payload, signature = simulate(source, args.cutoff, args.outcome, os.environ["NETCO_SETTLEMENT_SIGNING_KEY"].encode())
    print(payload)
    print("X-PayLink-Settlement-Signature: " + signature, file=sys.stderr)
