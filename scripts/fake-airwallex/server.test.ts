import { afterAll, beforeAll, describe, expect, test } from 'bun:test';
import { createHmac } from 'node:crypto';
import { startFake } from './server';

let fake: ReturnType<typeof startFake>;
let hook: ReturnType<typeof Bun.serve>;
const received: { headers: Headers; body: string }[] = [];
let base = '';

beforeAll(() => {
  hook = Bun.serve({
    port: 0,
    async fetch(req) {
      received.push({ headers: req.headers, body: await req.text() });
      return new Response('ok');
    },
  });
  fake = startFake({
    port: 0,
    webhookKey: 'k',
    zincWebhookUrl: `http://localhost:${hook.port}/hook`,
    slowMs: 300,
  });
  base = `http://localhost:${fake.server.port}`;
});
afterAll(() => {
  fake.stop();
  hook.stop(true);
});

const post = async (path: string, body: unknown = {}) => {
  const r = await fetch(base + path, { method: 'POST', body: JSON.stringify(body) });
  return { status: r.status, body: (await r.json()) as any };
};
const get = async (path: string) => {
  const r = await fetch(base + path);
  return { status: r.status, body: (await r.json()) as any };
};

let n = 0;
async function setup(last4: string, autoCapture = false, amount = 12.5) {
  const id = ++n;
  const cust = (
    await post('/api/v1/pa/customers/create', {
      request_id: `r${id}-${last4}`,
      merchant_customer_id: `u${id}-${last4}`,
    })
  ).body;
  const consent = (await post('/_fake/cards', { customerId: cust.id, last4 })).body;
  const intent = (
    await post('/api/v1/pa/payment_intents/create', {
      request_id: `i${id}-${last4}`,
      amount,
      currency: 'SGD',
      customer_id: cust.id,
      merchant_order_id: `ssa_${id}`,
    })
  ).body;
  const confirm = () =>
    post(`/api/v1/pa/payment_intents/${intent.id}/confirm`, {
      request_id: `c${id}-${last4}`,
      payment_consent_id: consent.id,
      payment_method_options: { card: { auto_capture: autoCapture } },
    });
  return { cust, consent, intent, confirm };
}

describe('auth + customers', () => {
  test('login returns a token', async () => {
    const r = await post('/api/v1/authentication/login');
    expect(r.body.token).toBeTruthy();
    expect(r.body.expires_at).toBeTruthy();
  });
  test('customer create is idempotent by request_id and listable', async () => {
    const a = await post('/api/v1/pa/customers/create', { request_id: 'x', merchant_customer_id: 'sub-1' });
    const b = await post('/api/v1/pa/customers/create', { request_id: 'x', merchant_customer_id: 'sub-1' });
    expect(b.body.id).toBe(a.body.id);
    const list = await get('/api/v1/pa/customers?merchant_customer_id=sub-1');
    expect(list.body.items.map((c: any) => c.id)).toEqual([a.body.id]);
    const dup = await post('/api/v1/pa/customers/create', { request_id: 'y', merchant_customer_id: 'sub-1' });
    expect(dup.status).toBe(400);
  });
  test('client secret needs a known customer', async () => {
    const a = await post('/api/v1/pa/customers/create', { request_id: 'cs', merchant_customer_id: 'sub-cs' });
    expect((await get(`/api/v1/pa/customers/${a.body.id}/generate_client_secret`)).body.client_secret).toBeTruthy();
    expect((await get('/api/v1/pa/customers/nope/generate_client_secret')).status).toBe(404);
  });
});

describe('consents', () => {
  test('fake card makes a VERIFIED merchant-triggered consent, disable works', async () => {
    const { consent } = await setup('4242');
    expect(consent.status).toBe('VERIFIED');
    expect(consent.next_triggered_by).toBe('merchant');
    expect(consent.payment_method.card.last4).toBe('4242');
    expect((await get(`/api/v1/pa/payment_consents/${consent.id}`)).body.id).toBe(consent.id);
    expect((await post(`/api/v1/pa/payment_consents/${consent.id}/disable`)).body.status).toBe('DISABLED');
  });
  test('a disabled consent cannot be confirmed', async () => {
    const s = await setup('4242');
    await post(`/api/v1/pa/payment_consents/${s.consent.id}/disable`);
    expect((await s.confirm()).status).toBe(400);
  });
});

describe('outcomes by last4', () => {
  test('4242 auth-only -> REQUIRES_CAPTURE -> capture -> SUCCEEDED -> refund', async () => {
    const s = await setup('4242');
    const c = await s.confirm();
    expect(c.body.status).toBe('REQUIRES_CAPTURE');
    const cap = await post(`/api/v1/pa/payment_intents/${s.intent.id}/capture`, { request_id: 'k1', amount: 12.5 });
    expect(cap.body.status).toBe('SUCCEEDED');
    expect(cap.body.captured_amount).toBe(12.5);
    const rf = await post('/api/v1/pa/refunds/create', {
      request_id: 'ssr_1',
      payment_intent_id: s.intent.id,
      amount: 5,
    });
    expect(rf.status).toBe(201);
    expect(rf.body.status).toBe('ACCEPTED');
    const again = await post('/api/v1/pa/refunds/create', {
      request_id: 'ssr_1',
      payment_intent_id: s.intent.id,
      amount: 5,
    });
    expect(again.body.id).toBe(rf.body.id);
    const over = await post('/api/v1/pa/refunds/create', {
      request_id: 'ssr_2',
      payment_intent_id: s.intent.id,
      amount: 8,
    });
    expect(over.status).toBe(400);
  });
  test('4242 with auto_capture true captures at confirm', async () => {
    const s = await setup('4242', true);
    const c = await s.confirm();
    expect(c.body.status).toBe('SUCCEEDED');
  });
  test('0002 declines as a 200 with a failed attempt carrying failure_details', async () => {
    const s = await setup('0002');
    const c = await s.confirm();
    expect(c.status).toBe(200);
    expect(c.body.status).toBe('REQUIRES_PAYMENT_METHOD');
    expect(c.body.latest_payment_attempt.status).toBe('FAILED');
    expect(c.body.latest_payment_attempt.failure_details.code).toBe('issuer_declined');
    expect(c.body.latest_payment_attempt.failure_code).toBeUndefined();
  });
  test('9995 declines as HTTP 400 issuer_declined and records the failed attempt', async () => {
    const s = await setup('9995');
    const c = await s.confirm();
    expect(c.status).toBe(400);
    expect(c.body.code).toBe('issuer_declined');
    const got = await get(`/api/v1/pa/payment_intents/${s.intent.id}`);
    expect(got.body.status).toBe('REQUIRES_PAYMENT_METHOD');
    expect(got.body.latest_payment_attempt.status).toBe('FAILED');
  });
  test('3220 needs customer action', async () => {
    const s = await setup('3220');
    expect((await s.confirm()).body.status).toBe('REQUIRES_CUSTOMER_ACTION');
  });
  test('0119 sleeps before answering, then approves', async () => {
    const s = await setup('0119');
    const t = Date.now();
    const c = await s.confirm();
    expect(Date.now() - t).toBeGreaterThanOrEqual(280);
    expect(c.body.status).toBe('REQUIRES_CAPTURE');
  });
  test('0341 authorises but capture is refused', async () => {
    const s = await setup('0341');
    expect((await s.confirm()).body.status).toBe('REQUIRES_CAPTURE');
    const cap = await post(`/api/v1/pa/payment_intents/${s.intent.id}/capture`, { request_id: 'k341' });
    expect(cap.status).toBe(400);
    expect((await get(`/api/v1/pa/payment_intents/${s.intent.id}`)).body.status).toBe('REQUIRES_CAPTURE');
  });
});

describe('idempotency under concurrency', () => {
  test('two concurrent confirms with one request_id run the slow confirm once', async () => {
    const s = await setup('0119');
    const t = Date.now();
    const [a, b] = await Promise.all([s.confirm(), s.confirm()]);
    // slowMs is 300: one execution, not two back to back
    expect(Date.now() - t).toBeLessThan(550);
    expect(a.status).toBe(200);
    expect(b.status).toBe(200);
    expect(b.body.latest_payment_attempt.id).toBe(a.body.latest_payment_attempt.id);
  });
  test('concurrent creates with one request_id yield one intent', async () => {
    const cust = (await post('/api/v1/pa/customers/create', { request_id: 'cc', merchant_customer_id: 'conc' })).body;
    const mk = () =>
      post('/api/v1/pa/payment_intents/create', {
        request_id: 'same-id',
        amount: 5,
        currency: 'SGD',
        customer_id: cust.id,
        merchant_order_id: 'ssa_conc',
      });
    const [a, b] = await Promise.all([mk(), mk()]);
    expect(a.body.id).toBe(b.body.id);
    const list = await get('/api/v1/pa/payment_intents?merchant_order_id=ssa_conc');
    expect(list.body.items).toHaveLength(1);
  });
});

describe('intent lifecycle', () => {
  test('cancel voids an authorisation, and a repeat returns the first result', async () => {
    const s = await setup('4242');
    await s.confirm();
    const a = await post(`/api/v1/pa/payment_intents/${s.intent.id}/cancel`, { request_id: 'ssv_1' });
    expect(a.body.status).toBe('CANCELLED');
    const b = await post(`/api/v1/pa/payment_intents/${s.intent.id}/cancel`, { request_id: 'ssv_1' });
    expect(b.status).toBe(200);
    expect(b.body.status).toBe('CANCELLED');
    const c = await post(`/api/v1/pa/payment_intents/${s.intent.id}/cancel`, { request_id: 'ssv_2' });
    expect(c.status).toBe(400);
  });
  test('capture of an unauthorised intent and over-capture are rejected', async () => {
    const s = await setup('4242');
    expect((await post(`/api/v1/pa/payment_intents/${s.intent.id}/capture`, { request_id: 'e1' })).status).toBe(400);
    await s.confirm();
    expect(
      (await post(`/api/v1/pa/payment_intents/${s.intent.id}/capture`, { request_id: 'e2', amount: 99 })).status,
    ).toBe(400);
  });
  test('intent create is idempotent, get and list by merchant_order_id', async () => {
    const s = await setup('4242');
    const dup = await post('/api/v1/pa/payment_intents/create', {
      request_id: `i${n}-4242`,
      amount: 12.5,
      currency: 'SGD',
    });
    expect(dup.body.id).toBe(s.intent.id);
    const list = await get(`/api/v1/pa/payment_intents?merchant_order_id=${s.intent.merchant_order_id}`);
    expect(list.body.items.map((i: any) => i.id)).toEqual([s.intent.id]);
    expect((await get('/api/v1/pa/payment_intents/missing')).status).toBe(404);
  });
});

describe('test hooks', () => {
  test('webhook is signed with x-timestamp / x-signature (HMAC of ts+payload)', async () => {
    const s = await setup('4242');
    await s.confirm();
    received.length = 0;
    const r = await post('/_fake/webhook', { name: 'payment_intent.requires_capture', objectId: s.intent.id });
    expect(r.status).toBe(200);
    expect(received).toHaveLength(1);
    const { headers, body } = received[0];
    const want = createHmac('sha256', 'k')
      .update(headers.get('x-timestamp')! + body)
      .digest('hex');
    expect(headers.get('x-signature')).toBe(want);
    const evt = JSON.parse(body);
    expect(evt.name).toBe('payment_intent.requires_capture');
    expect(evt.data.object.id).toBe(s.intent.id);
    expect(evt.data.object.merchant_order_id).toStartWith('ssa_');
  });
  test('refund.settled webhook settles the refund and sets an ARN', async () => {
    const s = await setup('4242', true);
    await s.confirm();
    const rf = await post('/api/v1/pa/refunds/create', { request_id: 'ssr_w', payment_intent_id: s.intent.id });
    await post('/_fake/webhook', { name: 'refund.settled', objectId: rf.body.id });
    const got = await get(`/api/v1/pa/refunds/${rf.body.id}`);
    expect(got.body.status).toBe('SETTLED');
    expect(got.body.acquirer_reference_number).toBeTruthy();
  });
  test('webhook for an unknown object is a 502/404 report, not a send', async () => {
    received.length = 0;
    const r = await post('/_fake/webhook', { name: 'x.y', objectId: 'nope' });
    expect(r.status).toBe(502);
    expect(received).toHaveLength(0);
  });
  test('log records every API call, not hook calls', async () => {
    await post('/_fake/reset');
    await post('/api/v1/authentication/login');
    await get('/api/v1/pa/customers');
    const log = (await get('/_fake/log')).body;
    expect(log.map((l: any) => l.call)).toEqual(['POST /api/v1/authentication/login', 'GET /api/v1/pa/customers']);
  });
  test('unknown route is 404', async () => {
    expect((await get('/api/v1/nope')).status).toBe(404);
  });
});
