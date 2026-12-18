"""Check the public API shape without retaining runtime data or auth headers."""
import json
import sys
from pathlib import Path


def contract(document):
    routes = []
    for path, operations in sorted(document['paths'].items()):
        for method, operation in sorted(operations.items()):
            if method not in {'get', 'post', 'delete', 'put', 'patch'}:
                continue
            for param in operation.get('parameters', []):
                if param['in'] == 'path':
                    assert '{' + param['name'] + '}' in path and param['required']
                elif param['in'] == 'query':
                    routes.append(f"QUERY {method.upper()} {path} {param['name']}")
            responses = sorted(operation['responses'])
            routes.append(f"{method.upper()} {path} {' '.join(responses)}")
    schemas = document['components']['schemas']
    for name in [
        'AuthorizePaymentRequest',
        'BillInquiryResponse',
        'PaymentResponse',
        'BillInquiryRequest',
        'ProblemDetails',
        'WalletLedgerPageResponse',
        'RunSettlementRequest',
        'SettlementRunSummary',
        'DiscrepancyCase',
        'ResolveDiscrepancyRequest',
        'AuditEventView',
        'AgentCashInRequest',
        'RefundRequest',
        'RefundDecision',
    ]:
        schema = schemas[name]
        for field, value in sorted(schema['properties'].items()):
            shape = value.get('type', value.get('$ref'))
            required = 'required' if field in schema.get('required', []) else 'optional'
            routes.append(f'{name}.{field} {required} {shape}')
    return routes


if __name__ == '__main__':
    actual = set(contract(json.load(sys.stdin)))
    if '--print' in sys.argv:
        for line in sorted(actual):
            print(line)
        raise SystemExit(0)
    baseline = set(Path(__file__).with_name('api.txt').read_text().splitlines())
    if baseline - actual:
        raise SystemExit('Review changed API contracts: ' + ', '.join(sorted(baseline - actual)))
    print('Verified', len(baseline), 'API contract entries')
