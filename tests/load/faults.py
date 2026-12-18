"""Create committed holds in the disposable failure-recovery stack before restart."""
import uuid
from concurrent.futures import ThreadPoolExecutor
from prepare import fund, post


def hold(index):
    token = fund(index)
    post('accounts/me/devices', dict(channel='Push', addressOrToken='test-' + str(uuid.uuid4())), token)
    bill = (dict(billerCode='electroco', serviceCode='electricity', accountReference='METER-001')
            if index == 0 else dict(billerCode='topupnet', serviceCode='mobile',
                                    accountReference='010%08d' % index, declaredPrincipal='67.00'))
    quote = post('bills/inquire', bill, token)
    payment = post('payments', dict(quoteId=quote['quoteId'], authorizedTotal=quote['total'], currency='EGP'), token)
    return payment['reference']


with ThreadPoolExecutor(5) as workers:
    refs = [hold(0), *workers.map(hold, range(1, 101))]
assert len(set(refs)) == 101
