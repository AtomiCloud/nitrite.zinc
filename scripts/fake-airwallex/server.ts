// Fake Airwallex for local tests (CARD-V1 section 3). Bun, no dependencies.
//
//   bun scripts/fake-airwallex/server.ts
//
// Env: FAKE_AIRWALLEX_PORT (9988), FAKE_AIRWALLEX_WEBHOOK_KEY (local-fake-webhook-key, must equal
// Payment:Airwallex:WebhookKey), FAKE_AIRWALLEX_ZINC_WEBHOOK_URL
// (http://localhost:5000/api/v1/Payment/webhook), FAKE_AIRWALLEX_SLOW_MS (15000).
//
// The response SHAPES are our best reading of the Airwallex docs plus what
// alcohol.zinc proved (customers, consents, auto_capture=true intents). The
// decline / capture / cancel shapes are UNVERIFIED against the real sandbox
// (CARD-V1 section 10, q2 and q4); WP11 checks them.

import { createHmac, randomBytes } from 'node:crypto';

export type FakeOptions = {
  port: number;
  webhookKey: string;
  zincWebhookUrl: string;
  slowMs: number;
};

type Json = Record<string, any>;

// outcome by card last4 (CARD-V1 section 3)
export const OUTCOMES: Record<string, string> = {
  '4242': 'approve; capture and refund succeed',
  '0002': 'confirm declined (do_not_honor)',
  '9995': 'confirm declined (insufficient_funds)',
  '3220': 'confirm REQUIRES_CUSTOMER_ACTION (soft decline)',
  '0119': 'confirm sleeps slowMs (forces a client timeout)',
  '0341': 'capture refused',
};

const now = () => new Date().toISOString().replace(/\.\d+Z$/, '+0000');
const uid = (p: string) => `${p}_${randomBytes(8).toString('hex')}`;

export function startFake(opts: FakeOptions) {
  const customers = new Map<string, Json>();
  const consents = new Map<string, Json>();
  const intents = new Map<string, Json>();
  const refunds = new Map<string, Json>();
  // payouts (transfers to a PayNow mobile): beneficiaries + transfers
  const beneficiaries = new Map<string, Json>();
  const transfers = new Map<string, Json>();
  const log: Json[] = [];

  const reply = (status: number, body: unknown) =>
    new Response(JSON.stringify(body), {
      status,
      headers: { 'content-type': 'application/json' },
    });
  const err = (status: number, code: string, message: string) => reply(status, { code, message, source: '' });

  const last4Of = (intent: Json): string | undefined => {
    const c = consents.get(intent.payment_consent_id);
    return c?.payment_method?.card?.last4;
  };

  function eventBody(name: string, object: Json) {
    return {
      id: uid('evt'),
      name,
      account_id: 'acct_fake',
      created_at: now(),
      data: { object },
    };
  }

  async function sendWebhook(name: string, objectId: string) {
    const object = intents.get(objectId) ?? refunds.get(objectId) ?? consents.get(objectId) ?? transfers.get(objectId);
    if (!object) return { ok: false, status: 404, error: `no object ${objectId}` };
    // refund.failed: the gateway itself failed the refund (e.g. its balance could not fund it)
    if (name === 'refund.failed' && refunds.has(objectId)) {
      Object.assign(object, { status: 'FAILED', updated_at: now() });
    }
    // refund.settled advances the stored refund like the real gateway would
    if (name === 'refund.settled' && refunds.has(objectId)) {
      Object.assign(object, {
        status: 'SETTLED',
        acquirer_reference_number: '74' + String(Date.now()).padEnd(21, '0').slice(0, 21),
        updated_at: now(),
      });
    }
    const payload = JSON.stringify(eventBody(name, object));
    const ts = String(Date.now());
    const sig = createHmac('sha256', opts.webhookKey)
      .update(ts + payload)
      .digest('hex');
    log.push({ call: 'webhook->zinc', name, objectId });
    try {
      const res = await fetch(opts.zincWebhookUrl, {
        method: 'POST',
        headers: { 'content-type': 'application/json', 'x-timestamp': ts, 'x-signature': sig },
        body: payload,
      });
      return { ok: res.ok, status: res.status, body: await res.text() };
    } catch (e) {
      return { ok: false, status: 0, error: String(e) };
    }
  }

  // Memoise per (kind, request_id) BEFORE running, so a concurrent request with
  // the same id awaits the first one's result instead of running it again.
  const inflight = new Map<string, Promise<{ status: number; body: unknown }>>();
  async function once(kind: string, body: Json, run: () => Promise<Response> | Response) {
    const rid = body?.request_id;
    if (!rid) return run();
    const key = `${kind}:${rid}`;
    let p = inflight.get(key);
    if (!p) {
      p = (async () => {
        const res = await run();
        return { status: res.status, body: await res.clone().json() };
      })();
      inflight.set(key, p);
    }
    const r = await p;
    return reply(r.status, r.body);
  }

  const sleep = (ms: number) => new Promise(r => setTimeout(r, ms));

  async function route(req: Request, url: URL, body: Json): Promise<Response> {
    const p = url.pathname.replace(/\/+$/, '');
    const m = req.method;
    let g: RegExpMatchArray | null;

    if (m === 'POST' && p === '/api/v1/authentication/login')
      return reply(201, {
        token: 'fake-token-' + uid('t'),
        expires_at: new Date(Date.now() + 25 * 60_000).toISOString().replace(/\.\d+Z$/, '+0000'),
      });

    // ---- customers ----
    if (m === 'POST' && p === '/api/v1/pa/customers/create')
      return once('customer', body, () => {
        const existing = [...customers.values()].find(c => c.merchant_customer_id === body.merchant_customer_id);
        if (existing) return err(400, 'duplicate_request', 'merchant_customer_id already exists');
        const c = {
          id: uid('cus'),
          request_id: body.request_id,
          merchant_customer_id: body.merchant_customer_id,
          created_at: now(),
        };
        customers.set(c.id, c);
        return reply(201, c);
      });
    if (m === 'GET' && p === '/api/v1/pa/customers') {
      const mcid = url.searchParams.get('merchant_customer_id');
      const items = [...customers.values()].filter(c => !mcid || c.merchant_customer_id === mcid);
      return reply(200, { has_more: false, items });
    }
    if ((g = p.match(/^\/api\/v1\/pa\/customers\/([^/]+)\/generate_client_secret$/)) && m === 'GET') {
      if (!customers.has(g[1])) return err(404, 'resource_not_found', 'customer not found');
      return reply(200, {
        client_secret: uid('cs'),
        expired_time: new Date(Date.now() + 60 * 60_000).toISOString().replace(/\.\d+Z$/, '+0000'),
      });
    }

    // ---- consents ----
    if ((g = p.match(/^\/api\/v1\/pa\/payment_consents\/([^/]+)$/)) && m === 'GET') {
      const c = consents.get(g[1]);
      return c ? reply(200, c) : err(404, 'resource_not_found', 'consent not found');
    }
    if ((g = p.match(/^\/api\/v1\/pa\/payment_consents\/([^/]+)\/disable$/)) && m === 'POST') {
      const c = consents.get(g[1]);
      if (!c) return err(404, 'resource_not_found', 'consent not found');
      c.status = 'DISABLED';
      c.updated_at = now();
      return reply(200, c);
    }
    if (m === 'GET' && p === '/api/v1/pa/payment_consents') {
      const cid = url.searchParams.get('customer_id');
      const st = url.searchParams.get('status');
      const items = [...consents.values()].filter(c => (!cid || c.customer_id === cid) && (!st || c.status === st));
      return reply(200, { has_more: false, items });
    }

    // ---- intents ----
    if (m === 'POST' && p === '/api/v1/pa/payment_intents/create')
      return once('intent', body, () => {
        // amount 0 = a card-setup intent (the hosted page saves a card without charging it)
        if (!(body.amount >= 0) || !body.currency)
          return err(400, 'validation_error', 'amount and currency are required');
        const i = {
          id: uid('int'),
          request_id: body.request_id,
          merchant_order_id: body.merchant_order_id ?? '',
          customer_id: body.customer_id ?? null,
          amount: body.amount,
          currency: body.currency,
          captured_amount: 0,
          status: 'REQUIRES_PAYMENT_METHOD',
          metadata: body.metadata ?? {},
          client_secret: uid('cs'),
          created_at: now(),
          updated_at: now(),
        };
        intents.set(i.id, i);
        return reply(201, i);
      });
    if (m === 'GET' && p === '/api/v1/pa/payment_intents') {
      const moid = url.searchParams.get('merchant_order_id');
      const items = [...intents.values()].filter(i => !moid || i.merchant_order_id === moid);
      return reply(200, { has_more: false, items });
    }
    if ((g = p.match(/^\/api\/v1\/pa\/payment_intents\/([^/]+)$/)) && m === 'GET') {
      const i = intents.get(g[1]);
      return i ? reply(200, i) : err(404, 'resource_not_found', 'intent not found');
    }
    if ((g = p.match(/^\/api\/v1\/pa\/payment_intents\/([^/]+)\/confirm$/)) && m === 'POST') {
      const i = intents.get(g[1]);
      if (!i) return err(404, 'resource_not_found', 'intent not found');
      return once('confirm', body, async () => {
        if (i.status !== 'REQUIRES_PAYMENT_METHOD')
          return err(400, 'invalid_status_for_operation', `intent is ${i.status}`);
        const c = consents.get(body.payment_consent_id);
        if (!c || c.status !== 'VERIFIED')
          return err(400, 'validation_error', 'payment_consent_id is not a VERIFIED consent');
        i.payment_consent_id = c.id;
        const last4 = c.payment_method.card.last4 as string;
        if (last4 === '0119') await sleep(opts.slowMs);
        const attempt = (status: string, code?: string) => ({
          id: uid('att'),
          status,
          amount: i.amount,
          currency: i.currency,
          ...(code ? { failure_details: { code, message: code.replace(/_/g, ' '), details: {} } } : {}),
          created_at: now(),
        });
        const autoCapture = body.payment_method_options?.card?.auto_capture !== false;
        if (last4 === '0002') {
          // contract A: 200, intent back to REQUIRES_PAYMENT_METHOD, failed attempt
          i.status = 'REQUIRES_PAYMENT_METHOD';
          i.latest_payment_attempt = attempt('FAILED', 'issuer_declined');
        } else if (last4 === '9995') {
          // contract B: the decline is an HTTP 400 error; the attempt is still recorded
          i.status = 'REQUIRES_PAYMENT_METHOD';
          i.latest_payment_attempt = attempt('FAILED', 'issuer_declined');
          i.updated_at = now();
          return err(400, 'issuer_declined', 'The issuer declined the payment (insufficient funds)');
        } else if (last4 === '3220') {
          i.status = 'REQUIRES_CUSTOMER_ACTION';
          i.latest_payment_attempt = attempt('AUTHENTICATION_REDIRECTED');
          i.next_action = { type: 'redirect', url: 'https://fake.airwallex.invalid/3ds' };
        } else {
          i.latest_payment_attempt = attempt(autoCapture ? 'CAPTURE_REQUESTED' : 'AUTHORIZED');
          if (autoCapture) {
            i.status = 'SUCCEEDED';
            i.captured_amount = i.amount;
          } else {
            i.status = 'REQUIRES_CAPTURE';
          }
        }
        i.updated_at = now();
        return reply(200, i);
      });
    }
    if ((g = p.match(/^\/api\/v1\/pa\/payment_intents\/([^/]+)\/capture$/)) && m === 'POST') {
      const i = intents.get(g[1]);
      if (!i) return err(404, 'resource_not_found', 'intent not found');
      return once('capture', body, () => {
        if (i.status !== 'REQUIRES_CAPTURE') return err(400, 'invalid_status_for_operation', `intent is ${i.status}`);
        if (last4Of(i) === '0341') return err(400, 'capture_declined', 'capture refused by issuer');
        const amount = body.amount ?? i.amount;
        if (amount > i.amount) return err(400, 'amount_above_limit', 'capture amount exceeds authorised amount');
        i.status = 'SUCCEEDED';
        i.captured_amount = amount;
        i.updated_at = now();
        return reply(200, i);
      });
    }
    if ((g = p.match(/^\/api\/v1\/pa\/payment_intents\/([^/]+)\/cancel$/)) && m === 'POST') {
      const i = intents.get(g[1]);
      if (!i) return err(404, 'resource_not_found', 'intent not found');
      return once('cancel', body, () => {
        if (!['REQUIRES_PAYMENT_METHOD', 'REQUIRES_CUSTOMER_ACTION', 'REQUIRES_CAPTURE'].includes(i.status))
          return err(400, 'invalid_status_for_operation', `intent is ${i.status}`);
        i.status = 'CANCELLED';
        i.cancellation_reason = body.cancellation_reason ?? null;
        i.updated_at = now();
        return reply(200, i);
      });
    }

    // ---- refunds ----
    if (m === 'POST' && p === '/api/v1/pa/refunds/create')
      return once('refund', body, () => {
        const i = intents.get(body.payment_intent_id);
        if (!i) return err(404, 'resource_not_found', 'intent not found');
        if (i.status !== 'SUCCEEDED') return err(400, 'invalid_status_for_operation', 'intent has no captured funds');
        const already = [...refunds.values()]
          .filter(r => r.payment_intent_id === i.id && r.status !== 'FAILED')
          .reduce((s, r) => s + r.amount, 0);
        const amount = body.amount ?? i.captured_amount - already;
        if (amount <= 0 || amount + already > i.captured_amount)
          return err(400, 'amount_above_limit', 'refund exceeds captured amount');
        const r = {
          id: uid('rfd'),
          request_id: body.request_id,
          payment_intent_id: i.id,
          amount,
          currency: i.currency,
          reason: body.reason ?? '',
          status: 'ACCEPTED',
          created_at: now(),
          updated_at: now(),
        };
        refunds.set(r.id, r);
        return reply(201, r);
      });
    if ((g = p.match(/^\/api\/v1\/pa\/refunds\/([^/]+)$/)) && m === 'GET') {
      const r = refunds.get(g[1]);
      return r ? reply(200, r) : err(404, 'resource_not_found', 'refund not found');
    }
    if (m === 'GET' && p === '/api/v1/pa/refunds') {
      const pi = url.searchParams.get('payment_intent_id');
      const items = [...refunds.values()].filter(r => !pi || r.payment_intent_id === pi);
      return reply(200, { has_more: false, items });
    }

    // ---- payouts: beneficiaries + transfers ----
    if (m === 'POST' && p === '/api/v1/beneficiaries/create') {
      const bank = body.beneficiary?.bank_details ?? {};
      if (!body.beneficiary?.first_name || !body.beneficiary?.last_name || !bank.account_name)
        return err(400, 'validation_failed', 'name is required');
      if (
        bank.account_routing_type1 !== 'phone_number' ||
        !/^\+65-[89]\d{7}$/.test(String(bank.account_routing_value1))
      )
        return err(400, 'validation_failed', 'invalid proxy id');
      const b = { beneficiary_id: uid('ben'), beneficiary: body.beneficiary };
      beneficiaries.set(b.beneficiary_id, b);
      return reply(201, b);
    }
    if (m === 'POST' && p === '/api/v1/transfers/create') {
      if ([...transfers.values()].some(t => t.request_id === body.request_id))
        return err(400, 'duplicate_request_id', 'request id already used');
      if (!beneficiaries.has(body.beneficiary_id)) return err(400, 'validation_failed', 'unknown beneficiary');
      if (!(body.transfer_amount > 0)) return err(400, 'validation_failed', 'amount must be positive');
      if (String(body.reference ?? '').length > Number(process.env.FAKE_PAYOUT_REF_MAX ?? 140))
        return err(400, 'validation_failed', 'reference too long');
      if (body.transfer_amount > 5000) return err(400, 'balance_insufficient', 'not enough balance');
      const t = {
        id: uid('trf'),
        request_id: body.request_id,
        status: 'PROCESSING',
        beneficiary_id: body.beneficiary_id,
        transfer_amount: body.transfer_amount,
        transfer_currency: body.transfer_currency,
        reference: body.reference,
        remarks: body.remarks,
        fee_amount: 0,
        created_at: now(),
        updated_at: now(),
      };
      transfers.set(t.id, t);
      return reply(201, t);
    }
    if (m === 'GET' && p === '/api/v1/transfers') {
      const rid = url.searchParams.get('request_id');
      return reply(200, { has_more: false, items: [...transfers.values()].filter(t => !rid || t.request_id === rid) });
    }
    if ((g = p.match(/^\/api\/v1\/transfers\/([^/]+)$/)) && m === 'GET') {
      const t = transfers.get(g[1]);
      return t ? reply(200, t) : err(404, 'resource_not_found', 'transfer not found');
    }
    // test hook (stands in for Airwallex's /simulation/transfers/{id}/transition): move a transfer and send the webhook
    if ((g = p.match(/^\/_fake\/transfers\/([^/]+)\/transition$/)) && m === 'POST') {
      const t = transfers.get(g[1]);
      if (!t) return err(404, 'resource_not_found', 'transfer not found');
      t.status = String(body.status).toUpperCase();
      if (body.failureType) t.failure_type = body.failureType;
      t.updated_at = now();
      const r =
        body.webhook === false ? { ok: true } : await sendWebhook('payout.transfer.' + t.status.toLowerCase(), t.id);
      return reply(200, { transfer: t, webhook: r });
    }

    // ---- test hooks ----
    if (m === 'POST' && p === '/_fake/cards') {
      const cust = customers.get(body.customerId);
      if (!cust) return err(404, 'resource_not_found', 'customer not found');
      const last4 = String(body.last4 ?? '4242');
      if (!/^\d{4}$/.test(last4)) return err(400, 'validation_error', 'last4 must be 4 digits');
      // body.intentId: the HOSTED PAGE flow. The customer confirms zinc's amount-0 setup intent on the gateway's page;
      // that intent succeeds and creates the consent, which inherits the intent's metadata (setup_ref).
      const setupIntent = body.intentId ? intents.get(body.intentId) : undefined;
      if (body.intentId && !setupIntent) return err(404, 'resource_not_found', 'intent not found');
      const c = {
        id: uid('cst'),
        request_id: uid('req'),
        customer_id: cust.id,
        status: 'VERIFIED',
        next_triggered_by: 'merchant',
        merchant_trigger_reason: 'unscheduled',
        payment_method: {
          id: uid('mtd'),
          type: 'card',
          card: {
            brand: body.brand ?? 'visa',
            last4,
            expiry_month: '12',
            expiry_year: String(new Date().getUTCFullYear() + 3),
          },
        },
        // like the real gateway: the consent carries no 3DS field, its initial payment attempt does
        initial_payment_intent_id: '',
        metadata: body.metadata ?? setupIntent?.metadata ?? {},
        created_at: now(),
        updated_at: now(),
      };
      // body.threeDs = 'none': the sandbox API path where 3DS never ran (ds_data holds only a retry counter)
      const dsData =
        body.threeDs === 'none'
          ? { retry_count_for_auth_decline: 0 }
          : {
              version: '2.2.0',
              eci: '05',
              enrolled: 'Y',
              frictionless: 'N',
              pa_res_status: 'Y',
              liability_shift_indicator: 'Y',
            };
      const attempt = {
        id: uid('att'),
        status: setupIntent ? 'AUTHORIZED' : 'CANCELLED',
        payment_consent_id: c.id,
        authentication_data: {
          authentication_type: body.threeDs === 'none' ? undefined : '3ds',
          ds_data: dsData,
          fraud_data: { action: 'ACCEPT', score: '0', risk_factors: [] },
        },
      };
      if (setupIntent) {
        setupIntent.status = 'SUCCEEDED';
        setupIntent.payment_consent_id = c.id;
        setupIntent.latest_payment_attempt = attempt;
        setupIntent.updated_at = now();
        c.initial_payment_intent_id = setupIntent.id;
        consents.set(c.id, c);
        return reply(201, c);
      }
      const initial = {
        id: uid('int'),
        request_id: uid('req'),
        merchant_order_id: '',
        customer_id: cust.id,
        amount: 1,
        currency: 'SGD',
        captured_amount: 0,
        status: 'CANCELLED',
        metadata: {},
        latest_payment_attempt: { ...attempt, status: 'CANCELLED' },
        created_at: now(),
        updated_at: now(),
      };
      intents.set(initial.id, initial);
      c.initial_payment_intent_id = initial.id;
      consents.set(c.id, c);
      return reply(201, c);
    }
    if (m === 'POST' && p === '/_fake/webhook') {
      if (!body.name || !body.objectId) return err(400, 'validation_error', 'name and objectId required');
      const r = await sendWebhook(body.name, body.objectId);
      return reply(r.ok ? 200 : 502, r);
    }
    if (m === 'GET' && p === '/_fake/log') return reply(200, log);
    if (m === 'POST' && p === '/_fake/reset') {
      for (const mp of [customers, consents, intents, refunds, inflight, beneficiaries, transfers]) mp.clear();
      log.length = 0;
      return reply(200, {});
    }

    return err(404, 'not_found', `${m} ${p}`);
  }

  const server = Bun.serve({
    port: opts.port,
    idleTimeout: 60,
    async fetch(req) {
      const url = new URL(req.url);
      let body: Json = {};
      if (req.method !== 'GET' && req.method !== 'HEAD') {
        const text = await req.text();
        try {
          body = text ? JSON.parse(text) : {};
        } catch {
          return err(400, 'validation_error', 'invalid JSON');
        }
      }
      const res = await route(req, url, body);
      if (!url.pathname.startsWith('/_fake/'))
        log.push({
          call: `${req.method} ${url.pathname}${url.search}`,
          status: res.status,
          body,
        });
      return res;
    },
  });
  return { server, stop: () => server.stop(true) };
}

if (import.meta.main) {
  const opts: FakeOptions = {
    port: Number(process.env.FAKE_AIRWALLEX_PORT ?? 9988),
    webhookKey: process.env.FAKE_AIRWALLEX_WEBHOOK_KEY ?? 'local-fake-webhook-key',
    zincWebhookUrl: process.env.FAKE_AIRWALLEX_ZINC_WEBHOOK_URL ?? 'http://localhost:5000/api/v1/Payment/webhook',
    slowMs: Number(process.env.FAKE_AIRWALLEX_SLOW_MS ?? 15000),
  };
  startFake(opts);
  console.log(`fake airwallex on :${opts.port} (no real money, no real keys)`);
  console.log('card last4 outcomes:', OUTCOMES);
}
