"""Run only against the disposable local stack. Never record credential-bearing traces."""
import json
import os
import re
from pathlib import Path
from urllib.parse import urlsplit
from playwright.sync_api import sync_playwright, expect

base = ('https://localhost:8443/' if os.getenv('WEB_TLS') == '1' else
        'http://127.0.0.1:' + str(int(os.getenv('WEB_PORT', '3000'))) + '/')
password = os.environ['FIXTURE_PASSWORD']
axe = Path('clients/paylink/node_modules/axe-core/axe.min.js')
errors = []
console_errors = []
violations = []


def redact_text(text):
    if not text:
        return ''
    sanitized = text.replace(password, '[REDACTED_SECRET]')
    sanitized = re.sub(r'(?i)bearer\s+[A-Za-z0-9._-]+', 'Bearer [REDACTED]', sanitized)
    sanitized = re.sub(r'paylink_(?:access|refresh)=[^;\s]+', 'paylink_cookie=[REDACTED]', sanitized)
    sanitized = re.sub(r'\b01[0125]\d{8}\b', '01XXXXXXXXX', sanitized)
    return sanitized[:240]


def track_page(page, role):
    page.on('pageerror', lambda error: errors.append(f'{role}:{error.name}'))
    page.on('console', lambda msg: console_errors.append(f'{role}:{redact_text(msg.text)}')
            if msg.type == 'error' else None)


def submit(page, element):
    page.locator('#' + element).locator('xpath=ancestor::form').locator('button[type=submit]').click()


def fill(page, fields):
    for name, value in fields.items():
        page.fill('#' + name, value)


def tab(page, name):
    page.get_by_role('tab', name=name).click()


def check_page(page, label):
    for width in [360, 1366]:
        page.set_viewport_size(dict(width=width, height=860))
        # Let the header ResizeObserver and React commit the new layout.
        page.evaluate("() => new Promise(done => requestAnimationFrame(() => requestAnimationFrame(done)))")
        assert page.evaluate('document.documentElement.scrollWidth <= innerWidth'), (label, width)
    page.evaluate(axe.read_text() + '\n;void 0')
    results = page.evaluate("""async () => (await axe.run(document, {
      runOnly:{type:'tag', values:['wcag2a','wcag2aa','wcag21a','wcag21aa']}
    })).violations.map(v=>[v.id,v.impact,v.nodes.map(n=>n.target).slice(0,3)])""")
    for rule, impact, nodes in results:
        print(label, rule, impact, nodes, flush=True)
        if impact in ['critical', 'serious']:
            violations.append((label, rule))


def login(browser, role, register=False):
    print('Checking', role, flush=True)
    page = browser.new_context(viewport=dict(width=360, height=860)).new_page()
    track_page(page, role)
    page.set_default_timeout(15000)
    page.goto(base)
    if register:
        tab(page, 'Register')
        fill(page, {'reg-name':'Test Client','reg-email':'client@example.org',
                    'reg-phone':'01123456789','reg-password':password})
        submit(page, 'reg-name')
        page.get_by_text('Account created', exact=False).first.wait_for()
        tab(page, 'Password Recovery')
        messages = []
        for address in ['client@example.org', 'unregistered@example.org']:
            page.fill('#reset-address', address)
            with page.expect_response('**/auth/password-reset/requests') as result:
                submit(page, 'reset-address')
            assert result.value.status == 202
            messages.append(result.value.json()['message'])
            page.get_by_text(messages[-1], exact=False).first.wait_for()
        assert messages[0] == messages[1]
        tab(page, 'Sign In')
    fill(page, {'login-identifier':role + '@example.org','login-password':password})
    submit(page, 'login-identifier')
    page.wait_for_url(re.compile(r'/(wallet|admin|support|agent)\.html'))
    cookies = {item['name']:item for item in page.context.cookies()}
    for name in ['paylink_access','paylink_refresh']:
        assert cookies[name]['httpOnly'] and cookies[name]['sameSite'] == 'Strict'
        if base.startswith("https:"):
            assert cookies[name]["secure"]
        assert not page.evaluate('secret=>JSON.stringify(localStorage).includes(secret)', cookies[name]['value'])
    return page


def fund(page, amount):
    page.goto(base + 'wallet.html')
    page.fill('#topup-amount', amount)
    submit(page, 'topup-amount')
    page.get_by_text('New Available:', exact=False).first.wait_for()


def sale(page, retail=False):
    channel = 'RetailAgent' if retail else 'Direct'
    if retail:
        page.goto(base + 'agent.html')
        tab(page, 'Walk-In Buyer')
    else:
        page.goto(base + 'pay.html')
    biller = 'biller-' + channel
    page.select_option('#' + biller, 'aquaco' if retail else 'electroco')
    page.get_by_role('option', name=re.compile('water' if retail else 'electricity', re.I)).first.wait_for(state='attached')
    page.locator('form input:visible').first.fill('WATER-001' if retail else 'METER-001')
    submit(page, biller)
    if retail:
        page.fill('#buyer-phone-' + channel, '01099999999')
    button = page.get_by_role('button', name=re.compile('Confirm & Pay'))
    expect(button).to_contain_text('127.50' if retail else '352.50')
    button.focus()
    page.keyboard.press('Enter')
    expect(page.locator('dialog[open]')).to_have_count(1)
    page.keyboard.press('Escape')
    expect(page.locator('dialog[open]')).to_have_count(0)
    expect(button).to_be_focused()
    keys = []

    def disconnect(route):
        if route.request.method != 'POST':
            return route.continue_()
        keys.append(route.request.headers['idempotency-key'])
        if len(keys) == 1:
            assert route.fetch().status == 202
            return route.abort()
        return route.continue_()

    if not retail:
        page.route('**/api/payments', disconnect)
    for _ in range(1 if retail else 2):
        button.click()
        page.locator('dialog[open] .btn-primary').click()
    reason = 'refund-reason-' + channel
    page.wait_for_selector('#' + reason, timeout=45000)
    if not retail:
        assert len(keys) == 2 and keys[0] == keys[1]
        page.unroute('**/api/payments')
    reference = page.inner_text('#receipt-h-' + channel)
    assert re.fullmatch(r'PL-[A-Z0-9]+', reference)
    if retail:
        expect(page.locator('[data-label="Commission"]').first).to_contain_text('1.00 EGP', timeout=10000)
    check_page(page, channel)
    page.fill('#' + reason, 'Synthetic review')
    with page.expect_response(lambda r: r.request.method == 'POST' and r.url.endswith('/refund-requests')) as result:
        submit(page, reason)
    assert result.value.ok
    return reference


def admin_checks(page):
    tab(page, 'Configuration')
    page.get_by_role('combobox', name='Rule', exact=True).select_option(label='fees.water')
    page.locator('[name=reason]').fill('Verify concurrency')
    other = page.context.new_page()
    other.goto(base + 'admin.html')
    tab(other, 'Configuration')
    other.get_by_role('combobox', name='Rule', exact=True).select_option(label='fees.water')
    other.locator('[name=reason]').fill('Stale edit')
    page.get_by_text('Save new version').click()
    page.get_by_text('Saved version', exact=False).first.wait_for()
    with other.expect_response('**/configs/fees.water') as stale:
        other.get_by_text('Save new version').click()
    assert stale.value.status == 412
    other.close()
    tab(page, 'Finance')
    with page.expect_response('**/reports/daily?*') as daily:
        page.get_by_text('Load daily totals').click()
    page.get_by_text('Totals for', exact=False).wait_for()
    totals = {r['billerCode']: r for r in daily.value.json()['billers']}
    for code, principal, commission in [('electroco', 350, 0), ('aquaco', 125, 1)]:
        row = totals[code]
        assert row['completedCount'] == row['refundCount'] == 1
        assert row['completedPrincipal'] == principal and row['refunds'] == principal + 2.50
        assert row['commissions'] == row['reversedCommissions'] == commission
        assert row['grossFees'] == row['reversedFees'] == 2.50
        assert row['netFeeIncome'] == row['pendingTotal'] == 0

    manifest = dict(fileId='TEST-REJECT', schemaVersion='1', businessDate='2032-01-05',
                    coveredFrom='2032-01-04T16:00:00Z', coveredUntil='2032-01-05T16:00:00Z',
                    isComplete=True, rowCount=0, principalControlTotal=0,
                    sha256Digest='0' * 64, csvContent='paymentRef,externalRef,principal,currency,outcome')
    page.locator('[name=file]').set_input_files(dict(name='invalid.json', mimeType='application/json',
                                                     buffer=json.dumps(manifest).encode()))
    page.locator('[name=signature]').fill('0' * 64)
    with page.expect_response('**/reconciliation/netco') as rejected:
        page.get_by_text('Import settlement').click()
    assert rejected.value.status == 401
    page.get_by_text('Invalid settlement source authentication.', exact=False).first.wait_for()
    page.get_by_text('Check operations').click()
    page.get_by_text('overdue Batches', exact=False).wait_for()
    check_page(page, 'Finance')
    tab(page, 'Ledger Integrity')
    with page.expect_response('**/ledger-integrity?*') as report:
        submit(page, 'cairo-date')
    assert report.value.json()['isClean']


def device_checks(customer):
    customer.fill('#dev-address', 'synthetic-push-device-01')
    with customer.expect_response(lambda r: r.request.method == 'POST' and r.url.endswith('/devices')) as added:
        submit(customer, 'dev-address')
    assert added.value.ok and added.value.json()['channel'] == 'Push'
    device = customer.locator('li').filter(has_text='Push')
    with customer.expect_response(lambda r: r.request.method == 'DELETE' and '/devices/' in r.url) as removed:
        device.get_by_role('button', name='Remove').click()
    assert removed.value.ok
    expect(device).to_have_count(0)


def account_checks(customer, support):
    customer.goto(base + 'wallet.html')
    user_id = customer.evaluate("JSON.parse(localStorage['paylink.session.v2']).userId")
    tab(support, 'KYC Queue')
    for action, expected in [('Decline', 'Basic'), ('Approve', 'Verified')]:
        customer.fill('#kyc-evidence', 'SYNTHETIC-' + action)
        with customer.expect_response('**/kyc/upgrade') as requested:
            submit(customer, 'kyc-evidence')
        assert requested.value.ok
        support.reload()
        tab(support, 'KYC Queue')
        row = support.locator('tbody tr').filter(has_text='Test Client')
        row.locator('input').fill('Synthetic review')
        with support.expect_response('**/decision') as reviewed:
            row.get_by_role('button', name=action).click()
        assert reviewed.value.ok and reviewed.value.json()['resultingKycTier'] == expected
        customer.reload()
        customer.get_by_text(expected, exact=True).first.wait_for()
    tab(support, 'Account Blocks')
    support.fill('#restriction-user-id', user_id)
    submit(support, 'restriction-user-id')
    support.fill('#block-reason', 'First draft')
    support.fill('#restriction-user-id', '')
    expect(support.locator('#block-reason')).to_have_count(0)
    support.fill('#restriction-user-id', user_id)
    submit(support, 'restriction-user-id')
    expect(support.locator('#block-reason')).to_have_value('')
    for action, label in [('block', 'Block Account'), ('unblock', 'Unblock Account')]:
        support.fill('#' + action + '-reason', 'Synthetic review')
        support.get_by_role('button', name=label, exact=True).click()
        with support.expect_response('**/' + action) as response:
            support.locator("dialog[open]").get_by_role("button", name="Apply Manual Block" if action == "block" else "Revoke Manual Blocks").click()
        assert response.value.ok
    assert response.value.json()['revokedManualBlocks'] == 1


def run(browser):
    customer = login(browser, 'client', True)
    customer.get_by_text('Send email receipts', exact=False).wait_for()
    with customer.expect_response(lambda r: r.request.method == 'PUT' and 'notification-preferences' in r.url) as saved:
        customer.get_by_role('checkbox', name='Send email receipts').click()
    assert saved.value.ok
    customer.context.clear_cookies(name='paylink_access')
    with customer.expect_response('**/api/auth/refresh') as refreshed:
        customer.reload()
    assert refreshed.value.ok
    expect(customer.get_by_role('checkbox', name='Send email receipts')).to_be_checked()
    check_page(customer, 'Wallet')
    device_checks(customer)
    fund(customer, '700.00')
    fill(customer, {'topup-amount':'99.00', 'card-token':'tok_decline'})
    with customer.expect_response('**/wallets/topup/card') as declined:
        submit(customer, 'topup-amount')
    assert declined.value.status == 422
    customer.reload()
    customer.get_by_text('700.00 EGP', exact=False).first.wait_for()
    for code, account, amount, fee in [('topupnet','01012345678','67.00','1.01'),
                                       ('topupnet','01012345678','105.00','1.58'),
                                       ('netco','NET123','200.00','2.00'),
                                       ('netco','NET123','200.01','4.00')]:
        customer.goto(base + 'pay.html')
        customer.select_option('#biller-Direct', code)
        customer.wait_for_selector('#principal-Direct')
        customer.locator('form input:visible').first.fill(account)
        customer.fill('#principal-Direct', amount)
        submit(customer, 'biller-Direct')
        expect(customer.locator('dt').filter(has_text='Service Fee').locator('xpath=following-sibling::dd[1]')).to_have_text(fee + ' EGP')
    # A definitive price conflict invalidates consent. A lost response below retains it.
    customer.route('**/api/payments', lambda route: route.fulfill(
        status=409, json={'code': 'price_changed', 'message': 'Price changed'}), times=1)
    customer.get_by_role('button', name=re.compile('Confirm & Pay')).click()
    customer.locator('dialog[open] .btn-primary').click()
    customer.get_by_text(re.compile('This quote is no longer valid')).first.wait_for()
    expect(customer.get_by_role('button', name=re.compile('Confirm & Pay'))).to_have_count(0)
    direct = sale(customer)
    customer.goto(base + 'wallet.html')
    customer.get_by_text('347.50 EGP', exact=False).first.wait_for()
    customer.goto(base + 'admin.html')
    customer.get_by_text('Role not permitted', exact=False).first.wait_for()
    admin = login(browser, 'Admin')
    admin.get_by_role('tab').nth(1).click()
    fill(admin, {'ag-name':'Test Agent','ag-email':'agent@example.org','ag-phone':'01234567890','ag-pw':password})
    with admin.expect_response('**/api/admin/agents') as created:
        submit(admin, 'ag-name')
    assert created.value.status == 201
    agent = login(browser, 'agent')
    fund(agent, '500.00')
    agent.goto(base + 'agent.html')
    fill(agent, {'cashin-phone':'01123456789','cashin-amount':'10.00'})
    submit(agent, 'cashin-phone')
    agent.locator('dialog[open] .btn-primary').click()
    agent.get_by_text('Commission:', exact=False).first.wait_for()
    assisted = sale(agent, True)
    support = login(browser, 'Support')
    support.get_by_placeholder('PL-...').fill(direct)
    support.get_by_placeholder('PL-...').press('Enter')
    support.get_by_text(direct, exact=True).first.wait_for()
    check_page(support, 'Support')
    tab(support, 'Discrepancies')
    check_page(support, 'Support-Discrepancies')
    tab(support, 'Refund Queue')
    for reference in [direct, assisted]:
        support.locator('tr').filter(has_text=reference).get_by_text('Approve').click()
        if reference == assisted:
            support.select_option('#refund-funding-basis', 'PayLinkRedress')
        support.fill('#refund-evidence', 'Synthetic confirmed reversal')
        with support.expect_response('**/approve') as decision:
            support.locator('dialog[open] .btn-primary').click()
        assert decision.value.ok
        refund = decision.value.json()['refundReference']
        assert refund and refund != reference
        if reference == direct:
            customer.goto(base + 'pay.html')
            customer.locator('tbody tr').filter(has_text=direct).get_by_role('button').click()
            customer.get_by_text(refund, exact=True).wait_for()
    account_checks(customer, support)
    agent.reload()
    agent.get_by_text('Inspect / Cash Return').first.click()
    agent.get_by_label('Cash return reference').fill('TEST-CASH-001')
    with agent.expect_response('**/cash-return') as returned:
        agent.get_by_text('Confirm Cash Returned').click()
    assert returned.value.ok
    agent.get_by_text('Review adjustments').click()
    agent.get_by_text('Refund credited · 127.50 EGP', exact=True).wait_for()
    agent.get_by_text('Commission reversed from float · -1.00 EGP', exact=True).wait_for()
    check_page(agent, 'Agent')
    admin_checks(admin)
    check_page(admin, 'Admin')
    auditor = login(browser, 'Auditor')
    expect(auditor.get_by_role('tab')).to_have_count(1)
    submit(auditor, 'audit-entity-type')
    auditor.locator('tbody tr').first.wait_for()
    if auditor.get_by_text('Load Next Audit Page').count():
        with auditor.expect_response('**/api/audit/events?**') as more:
            auditor.get_by_text('Load Next Audit Page').click()
        assert more.value.ok and 'cursor=' in more.value.url
    fill(auditor, {'audit-entity-ref': direct, 'audit-from': '2020-01-01T00:00', 'audit-to': '2019-01-01T00:00'})
    expect(auditor.locator('tbody tr')).to_have_count(0)
    submit(auditor, 'audit-entity-ref')
    auditor.get_by_text('Start time must precede end time.', exact=True).first.wait_for()
    auditor.fill('#audit-to', '2099-01-01T00:00')
    with auditor.expect_response('**/api/audit/events?**') as audit:
        submit(auditor, 'audit-entity-ref')
    assert 'fromUtc=' in audit.value.url and 'toUtc=' in audit.value.url
    events = audit.value.json()
    assert events and all(event['entityRef'] == direct for event in events)
    index = next(i for i, event in enumerate(events) if event.get('maskedAfter'))
    row = auditor.locator('tbody tr').nth(index)
    row.locator('summary').click()
    for field in ['action', 'entityRef', 'atUtc', 'actorUserId', 'actorJob', 'reason', 'correlationId',
                  'maskedBefore', 'maskedAfter']:
        if events[index].get(field):
            expect(row).to_contain_text(events[index][field])
    assert 'METER-001' not in auditor.locator('tbody').text_content()
    check_page(auditor, 'Auditor')
    assert auditor.evaluate("""async () => (await fetch('/api/admin/configs',{headers:{
        'X-PayLink-Web':'1','X-PayLink-User':JSON.parse(localStorage['paylink.session.v2']).userId
    }})).status""") == 403
    auditor.get_by_text('Sign Out', exact=True).first.click()
    auditor.wait_for_url('**/index.html')
    assert not [c for c in auditor.context.cookies() if c['name'].startswith('paylink_')]
    assert auditor.goto(base + 'unknown-route').status == 404
    assert not errors, errors
    assert not violations, violations


if __name__ == '__main__':
    with sync_playwright() as playwright:
        chromium = playwright.chromium.launch(executable_path=os.getenv('CHROMIUM'))
        try:
            run(chromium)
            print('All browser checks passed.')
        except Exception as exc:
            print('REDACTED DIAGNOSTICS error:', type(exc).__name__, redact_text(str(exc)), flush=True)
            if errors:
                print('REDACTED DIAGNOSTICS page_errors:', errors[-5:], flush=True)
            if console_errors:
                print('REDACTED DIAGNOSTICS console_errors:', console_errors[-5:], flush=True)
            if violations:
                print('REDACTED DIAGNOSTICS a11y_violations:', violations, flush=True)
            raise
        finally:
            chromium.close()
