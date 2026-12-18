"""Passive HTTP/TLS security header, session cookie, and surface exposure assessment."""
import argparse
import json
import os
import re
import ssl
import sys
from urllib.error import HTTPError
from urllib.request import Request, urlopen


REQUIRED_HEADERS = {
    "x-content-type-options": "nosniff",
    "x-frame-options": "DENY",
    "referrer-policy": "no-referrer",
}


def fetch(url, *, method="GET", headers=None, data=None, ctx=None):
    req = Request(url, data=data, method=method, headers=headers or {})
    try:
        with urlopen(req, context=ctx, timeout=10) as resp:
            return resp.status, resp.headers, resp.read().decode("utf-8", errors="replace")
    except HTTPError as err:
        return err.code, err.headers, err.read().decode("utf-8", errors="replace")


def check_security_headers(headers, label, is_https):
    lower = {k.lower(): v for k, v in headers.items()}
    for name, expected in REQUIRED_HEADERS.items():
        actual = lower.get(name, "")
        assert actual.lower() == expected.lower(), f"{label}: missing/mismatched {name}={actual!r}"
    assert "content-security-policy" in lower, f"{label}: missing Content-Security-Policy"
    assert "permissions-policy" in lower, f"{label}: missing Permissions-Policy"
    assert "cross-origin-opener-policy" in lower, f"{label}: missing Cross-Origin-Opener-Policy"
    server_hdr = lower.get("server", "")
    assert "nginx/" not in server_hdr.lower(), f"{label}: nginx version leaked in Server={server_hdr!r}"
    if is_https:
        hsts = lower.get("strict-transport-security", "")
        assert "max-age=" in hsts.lower(), f"{label}: missing HSTS header over HTTPS"


def check_no_leak(body, label):
    leaks = ["System.Exception", "Microsoft.EntityFrameworkCore", "Npgsql.", "StackTrace", "at PayLink."]
    for marker in leaks:
        assert marker not in body, f"{label}: unexpected diagnostic leak marker {marker!r}"


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--base", default=os.getenv("SCAN_BASE_URL", "http://127.0.0.1:3000"))
    parser.add_argument("--ca", default=os.getenv("SCAN_CA_FILE", ""))
    parser.add_argument("--check-auth", action="store_true", help="Verify cookie session flags using disposable credentials.")
    args = parser.parse_args()

    base = args.base.rstrip("/")
    is_https = base.startswith("https://")
    ctx = ssl.create_default_context(cafile=args.ca) if args.ca else None

    # 1. HTML document + CSP + COOP + static asset headers
    status, headers, html = fetch(f"{base}/index.html", ctx=ctx)
    assert status == 200, f"/index.html returned {status}"
    check_security_headers(headers, "/index.html", is_https)

    asset_match = re.search(r'(?:src|href)="(/assets/[^"]+)"', html)
    assert asset_match, "Expected bundled /assets/* reference in /index.html"
    asset_path = asset_match.group(1)
    a_status, a_headers, _ = fetch(f"{base}{asset_path}", ctx=ctx)
    assert a_status == 200, f"{asset_path} returned {a_status}"
    check_security_headers(a_headers, asset_path, is_https)

    # 2. Public API security + Cache-Control: no-store + CORS non-reflection
    api_status, api_headers, api_body = fetch(
        f"{base}/api/system/info",
        headers={"Origin": "https://evil.example"},
        ctx=ctx,
    )
    assert api_status == 200, f"/api/system/info returned {api_status}"
    api_lower = {k.lower(): v for k, v in api_headers.items()}
    assert "no-store" in api_lower.get("cache-control", "").lower(), "/api/* must send Cache-Control: no-store"
    assert "access-control-allow-origin" not in api_lower, "Untrusted Origin must not receive CORS allow header"
    assert '"PayLink API"' in api_body

    # 3. Internal Prometheus metrics must NOT be exposed through web/staging edge
    m_status, _, _ = fetch(f"{base}/metrics", ctx=ctx)
    assert m_status == 404, f"Expected 404 on {base}/metrics, got {m_status}"

    # 4. 404 and 401 responses must not leak stack traces or internal errors
    nf_status, _, nf_body = fetch(f"{base}/nonexistent-security-probe", ctx=ctx)
    assert nf_status == 404, f"Expected 404 on nonexistent route, got {nf_status}"
    check_no_leak(nf_body, "404-page")

    unauth_status, unauth_headers, unauth_body = fetch(f"{base}/api/wallets/me", ctx=ctx)
    assert unauth_status == 401, f"Expected 401 on /api/wallets/me, got {unauth_status}"
    assert "no-store" in {k.lower(): v for k, v in unauth_headers.items()}.get("cache-control", "").lower()
    check_no_leak(unauth_body, "401-api")

    # 5. Optional disposable cookie-mode session inspection
    if args.check_auth:
        suffix = os.urandom(4).hex()
        email = f"secscan-{suffix}@example.org"
        phone = f"010{int.from_bytes(os.urandom(4), 'big') % 90000000 + 10000000}"
        pw = f"SecScan!{suffix}99"
        reg_status, _, reg_body = fetch(
            f"{base}/api/auth/register",
            method="POST",
            headers={"Content-Type": "application/json"},
            data=json.dumps({"name": "Sec Scan", "email": email, "phone": phone, "password": pw}).encode(),
            ctx=ctx,
        )
        assert reg_status == 201, f"Synthetic register failed ({reg_status}): {reg_body}"
        login_status, login_headers, login_body = fetch(
            f"{base}/api/auth/login",
            method="POST",
            headers={"Content-Type": "application/json", "X-PayLink-Session": "cookie"},
            data=json.dumps({"identifier": email, "password": pw}).encode(),
            ctx=ctx,
        )
        assert login_status == 200, f"Cookie login failed: {login_status}"
        parsed = json.loads(login_body)
        assert not parsed.get("accessToken") and not parsed.get("refreshToken"), "Cookie session must not return raw tokens in JSON body"
        cookies = login_headers.get_all("Set-Cookie") or []
        for cookie_name in ("paylink_access=", "paylink_refresh="):
            matched = [c for c in cookies if c.startswith(cookie_name)]
            assert matched, f"Missing Set-Cookie {cookie_name}"
            attrs = matched[0].lower()
            assert "httponly" in attrs and "samesite=strict" in attrs, f"Weak cookie attributes for {cookie_name}"
            if is_https:
                assert "secure" in attrs, f"Missing Secure flag over HTTPS for {cookie_name}"

    print(f"Passive security scan passed against {base} (https={is_https}, check_auth={args.check_auth})")


if __name__ == "__main__":
    try:
        main()
    except AssertionError as exc:
        print(f"SECURITY SCAN FAILED: {exc}", file=sys.stderr)
        sys.exit(1)
