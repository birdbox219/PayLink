"""Synthetic LOCAL/DEV-ONLY mock account seeder for PayLink developers and reviewers.

Creates 6 synthetic mock accounts (`@example.org` / `PLdemo!26-*`) through the
real provisioning, registration, and simulated card top-up endpoints, so any
developer or reviewer can immediately test Customer, Agent, Admin, Support,
Finance, and Auditor workflows locally or on a dev VM.

NEVER run this script against a production database or real user data.

Environment overrides:
  PAYLINK_BASE_URL         API base URL (default: http://127.0.0.1:3000/api/)
  PAYLINK_HEALTH_URL       Readiness URL (default: http://127.0.0.1:3000/health/ready)
  PAYLINK_COMPOSE_PROJECT  Optional Docker Compose project name (e.g. paylink-smoke)
  PAYLINK_API_CONTAINER    Optional container name to use `docker exec -i` instead
"""
import json
import os
import subprocess
import sys
import time
from urllib.error import HTTPError
from urllib.request import Request, urlopen

BASE = os.environ.get("PAYLINK_BASE_URL", "http://127.0.0.1:3000/api/").rstrip("/") + "/"
HEALTH = os.environ.get("PAYLINK_HEALTH_URL", "http://127.0.0.1:3000/health/ready")
PROJECT = os.environ.get("PAYLINK_COMPOSE_PROJECT", "").strip()
API_CONTAINER = os.environ.get("PAYLINK_API_CONTAINER", "").strip()


def api(path, data=None, token="", key=None):
    headers = {"Content-Type": "application/json"}
    if token:
        headers["Authorization"] = "Bearer " + token
    if key:
        headers["Idempotency-Key"] = key
    request = Request(
        BASE + path,
        json.dumps(data).encode("utf-8") if data is not None else None,
        headers,
    )
    with urlopen(request, timeout=20) as response:
        if response.status == 204:
            return None
        return json.load(response)


def wait_ready():
    for _ in range(60):
        try:
            with urlopen(HEALTH, timeout=3) as response:
                if response.status == 200:
                    return
        except OSError:
            pass
        time.sleep(2)
    raise SystemExit(f"PayLink is not ready at {HEALTH}")


def provision_staff(role, email, phone, password):
    env_flags = [
        "-e", f"STAFF_NAME=Demo {role}",
        "-e", f"STAFF_ROLE={role}",
        "-e", f"STAFF_PHONE={phone}",
        "-e", f"STAFF_EMAIL={email}",
    ]
    if API_CONTAINER:
        cmd = ["docker", "exec", "-i", *env_flags, API_CONTAINER]
    elif PROJECT:
        cmd = ["docker", "compose", "-p", PROJECT, "exec", "-T", *env_flags, "paylink-api"]
    else:
        cmd = ["docker", "compose", "exec", "-T", *env_flags, "paylink-api"]

    cmd.extend(["dotnet", "PayLink.Api.dll", "--provision-staff"])
    subprocess.run(cmd, input=password + "\n", text=True, check=True)


def main():
    wait_ready()
    roles = ["Admin", "Support", "Auditor", "Agent", "Client", "User"]
    admin_token = ""

    for i, role in enumerate(roles, 1):
        email = role.lower() + "@example.org"
        phone = "0108800000" + str(i)
        password = "PLdemo!26-" + role
        login = {"identifier": email, "password": password}

        try:
            session = api("auth/login", login)
        except HTTPError as error:
            if error.code != 401:
                body = error.read().decode("utf-8", errors="replace")
                raise RuntimeError(f"Login failed for {email}: HTTP {error.code} {body}") from error
            if i <= 3:
                provision_staff(role, email, phone, password)
            else:
                api(
                    "admin/agents" if i == 4 else "auth/register",
                    {"name": f"Demo {role}", "email": email, "phone": phone, "password": password},
                    admin_token if i == 4 else "",
                )
            session = api("auth/login", login)

        token = session["accessToken"]
        if i == 1:
            admin_token = token

        if i >= 4:
            amount = ["500.00", "700.00", "250.00"][i - 4]
            try:
                api(
                    "wallets/topup/card",
                    {"amount": amount, "currency": "EGP", "cardToken": "tok_visa_ok"},
                    token,
                    "demo-initial-" + session["userId"],
                )
            except HTTPError as error:
                if error.code != 409:
                    raise
            wallet = api("wallets/me", token=token)
            print(f"{email:22s} {session['role']:8s} available={wallet['availableBalance']} EGP held={wallet['heldBalance']} EGP")
        else:
            print(f"{email:22s} {session['role']:8s}")

    print("PayLink mock developer accounts are ready.")


if __name__ == "__main__":
    try:
        main()
    except Exception as exc:
        print(f"ERROR: {exc}", file=sys.stderr)
        sys.exit(1)
