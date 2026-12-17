// LIVE SANDBOX run of the PayNow payout POC (never production; test values only). Bun, no dependencies.
//
//   AIRWALLEX_CLIENT_ID=... AIRWALLEX_API_KEY=... bun scripts/airwallex-probe/paynow-payout.ts
//
// Needs an API key whose role/scopes include Payouts > Transfers (read+write), Beneficiaries (read+write), Balances (read)
// and, for the status transitions, Simulation (write). Without them every call answers 401 "Insufficient permissions"
// and this script says exactly which one. It prints redacted JSON only (ids, statuses, field names; never the key,
// token, name or phone number it sent).
const base = process.env.AIRWALLEX_BASE ?? 'https://api-demo.airwallex.com/api/v1';
const id = process.env.AIRWALLEX_CLIENT_ID;
const key = process.env.AIRWALLEX_API_KEY;
if (!id || !key) throw new Error('set AIRWALLEX_CLIENT_ID and AIRWALLEX_API_KEY');
if (base.includes('//api.airwallex.com')) throw new Error('refusing to run against production');

const red = (o: unknown) =>
  JSON.stringify(o, (k, v) =>
    /secret|token|fingerprint|name|mobile|routing_value|phone/i.test(k) && typeof v === 'string'
      ? `<${v.length}ch>`
      : v,
  );
let token = '';
const call = async (method: string, path: string, body?: unknown) => {
  const r = await fetch(base + path, {
    method,
    headers: { authorization: `Bearer ${token}`, 'content-type': 'application/json' },
    body: body ? JSON.stringify(body) : undefined,
  });
  const t = await r.text();
  let j: any = t;
  try {
    j = JSON.parse(t);
  } catch {}
  return { status: r.status, body: j };
};
const show = (label: string, r: { status: number; body: unknown }) =>
  console.log(`## ${label} -> ${r.status} ${red(r.body).slice(0, 1800)}`);

const login = await fetch(base + '/authentication/login', {
  method: 'POST',
  headers: { 'x-client-id': id, 'x-api-key': key },
});
token = (await login.json()).token;

// 1. what the account allows for SG PayNow (routing types, required fields, limits, reference rules)
for (const clearing of [undefined, 'PAYNOW', 'FAST']) {
  show(
    `beneficiary form schema SG/SGD LOCAL ${clearing ?? '(no clearing system)'}`,
    await call('POST', '/beneficiary_form_schemas/generate', {
      bank_country_code: 'SG',
      account_currency: 'SGD',
      entity_type: 'PERSONAL',
      transfer_method: 'LOCAL',
      type: 'BANK_ACCOUNT',
      ...(clearing ? { local_clearing_system: clearing } : {}),
    }),
  );
}
show('balances', await call('GET', '/balances/current'));

// 2. beneficiary with the documented/assumed PayNow shape, test mobile only
const mobile = process.env.TEST_PAYNOW_MOBILE ?? '+65-91234567';
const ben = await call('POST', '/beneficiaries/create', {
  beneficiary: {
    entity_type: 'PERSONAL',
    first_name: 'Test',
    last_name: 'Recipient',
    bank_details: {
      account_currency: 'SGD',
      account_name: 'Test Recipient',
      bank_country_code: 'SG',
      account_routing_type1: process.env.ROUTING_TYPE ?? 'phone_number',
      account_routing_value1: mobile,
      ...(process.env.CLEARING ? { local_clearing_system: process.env.CLEARING } : {}),
    },
  },
  transfer_methods: ['LOCAL'],
});
show('beneficiary create', ben);
const benId = ben.body?.beneficiary_id ?? ben.body?.id;
if (!benId) process.exit(2);

// 3. a small SGD transfer, then its lifecycle (+ a duplicate request id and a lookup by request id)
const requestId = `ssp_probe${Date.now()}_1`;
const transfer = {
  request_id: requestId,
  beneficiary_id: benId,
  source_currency: 'SGD',
  transfer_currency: 'SGD',
  transfer_amount: 1.0,
  transfer_method: 'LOCAL',
  reason: process.env.REASON ?? 'business_expenses',
  reference: process.env.REFERENCE ?? 'SNATCHERSEAL REFUND $1.00 PROBE01',
  remarks: 'sandbox probe',
};
const made = await call('POST', '/transfers/create', transfer);
show('transfer create', made);
show('transfer create AGAIN (same request id)', await call('POST', '/transfers/create', transfer));
const tid = made.body?.id;
if (tid) {
  show('transfer by id', await call('GET', `/transfers/${tid}`));
  show('transfer by request_id', await call('GET', `/transfers?request_id=${requestId}`));
  for (const next of ['PROCESSING', 'SENT', 'PAID']) {
    show(`simulate ${next}`, await call('POST', `/simulation/transfers/${tid}/transition`, { next_status: next }));
    show(`status after ${next}`, await call('GET', `/transfers/${tid}`));
  }
}
