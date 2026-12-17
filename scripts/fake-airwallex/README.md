# Fake Airwallex

Local stand-in for the Airwallex API (CARD-V1 section 3). Bun, no dependencies. **No real money, no real keys.**

```bash
bun scripts/fake-airwallex/server.ts     # :9988
bun test scripts/fake-airwallex          # its own tests
```

`App/Config/settings.local.yaml` points `Payment:Airwallex:BaseAddress` and `HttpClient:Airwallex:BaseAddress` at it.

Env: `FAKE_AIRWALLEX_PORT` (9988), `FAKE_AIRWALLEX_WEBHOOK_KEY` (`local-fake-webhook-key`, must equal `Payment:Airwallex:WebhookKey`), `FAKE_AIRWALLEX_ZINC_WEBHOOK_URL` (`http://localhost:5000/api/v1/Payment/webhook`), `FAKE_AIRWALLEX_SLOW_MS` (15000).

## Implements

`POST authentication/login`, `pa/customers` (create, list, `generate_client_secret`), `pa/payment_consents/{id}` (get, disable, list), `pa/payment_intents` (create, confirm, capture, cancel, get, list by `merchant_order_id`), `pa/refunds` (create, get, list). `request_id` is idempotent on create/confirm/capture/cancel/refund.

## Outcome by card last4

| last4  | behaviour                                                      |
| ------ | -------------------------------------------------------------- |
| `4242` | approve; capture and refund succeed                            |
| `0002` | confirm declined: HTTP 200, failed attempt (`issuer_declined`) |
| `9995` | confirm declined: HTTP 400 `issuer_declined`                   |
| `3220` | confirm `REQUIRES_CUSTOMER_ACTION` (soft decline)              |
| `0119` | confirm sleeps `FAKE_AIRWALLEX_SLOW_MS`, then approves         |
| `0341` | capture refused                                                |

## Test hooks

- `POST /_fake/cards {customerId, last4, brand?}` creates a `VERIFIED` consent (stands in for the browser 3DS step).
- `POST /_fake/webhook {name, objectId}` sends a signed webhook (`x-timestamp`, `x-signature` = HMAC-SHA256 of timestamp+body) to zinc. `refund.settled` also settles the stored refund and sets an ARN.
- `GET /_fake/log` returns every API call. `POST /_fake/reset` clears all state.

Declines come in both documented forms: card `0002` is a **200** (intent back to `REQUIRES_PAYMENT_METHOD`, failed attempt with `failure_details.code=issuer_declined`); card `9995` is an **HTTP 400** `issuer_declined`. Capture/cancel bodies and the inner `failure_details` shape are unverified against the real sandbox (CARD-V1 section 10 q2, q4). Same-`request_id` requests are memoised before they run, so concurrent duplicates share one execution.
