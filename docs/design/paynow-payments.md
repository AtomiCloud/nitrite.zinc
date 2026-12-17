# SnatcherSeal: PayNow + card payments, bulk buy, automatic refunds

Status: DESIGN, nothing built except the payout POC (draft PR, not for merge). Sandbox evidence: Airwallex demo account, 17 Dec 2026 (Pacific).

## TL;DR

- Card stays exactly as today (hosted save, charge when a seat is reserved, Airwallex card refund).
- PayNow = pay up front by QR (one Airwallex PayNow payment intent), refund automatically when a booking is terminated or we fail to get the ticket.
- Bulk buy = ONE intent for N bookings = one QR. Each booking refunds on its own.
- **Recommendation to decide first:** refund a PayNow payment with Airwallex's own PayNow refund (back to the payer, up to 90 days, per the docs) and use a Transfer to the saved name+phone only as the fallback. See "Refund rail".
- **Nothing can be proven in the sandbox yet.** Two owner actions are open: activate PayNow (confirm gives `payment_method_not_allowed`) and add Payouts/Beneficiaries/Balances/Simulation scopes to the key (every Payouts call is `401 Insufficient permissions`).

## What is proven, what is not

| Claim                                        | Status                                          | Evidence                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                              |
| -------------------------------------------- | ----------------------------------------------- | ----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| Hosted page can show only some methods       | proven                                          | `redirectToCheckout({methods:['card']})` shows card only; default shows Card, Airwallex Pay, Alipay, AlipayHK, WeChat Pay                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                             |
| `methods` can be card-only for saving a card | proven                                          | `methods:['card']` + `payment_consent` shows "Save card"                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                              |
| PayNow collection on the demo account        | YES (activated 17 Dec 2026)                     | intent + confirm `pay_now` -> `REQUIRES_CUSTOMER_ACTION` with `next_action.render_qrcode` (+ checkout url); sandbox checkout page marks it paid, intent `SUCCEEDED`                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                   |
| Payouts API usable with the key              | YES (after the owner added scopes, 17 Dec 2026) | balances, transfers, beneficiaries, form schemas, validate, create, get, list-by-request_id and `/simulation/transfers/{id}/transition` all answer; SGD wallet holds S$10,000,000 sandbox funds. Webhooks API still 401 (no webhook scope)                                                                                                                                                                                                                                                                                                                                                                                                                                                            |
| PayNow proxy payout in the sandbox           | **YES with `phone_number`**                     | `account_routing_type1: "phone_number"`, `account_routing_value1: "+65-91234567"` (only this form; `+6591234567` and `91234567` -> error 092), `local_clearing_system: "FAST"` (optional), `account_name` = legal name (required, error 001 without it), `first_name`/`last_name` optional, `entity_type PERSONAL`, `reason business_expenses`. Works inline in `/transfers/create` AND via `/beneficiaries/create` + `beneficiary_id`. `paynow_id` (what BunnyBooker's API rail sends) is rejected: "paynow_id is not a valid type" (error 011), as are `paynow_mobile`/`paynow`. The form schema does not list it (bank-account fields only). The legacy `/payments` API is not available (405/404) |
| `reference` limit                            | PROVEN for the bank rail                        | `/transfers/validate`: 1..140 chars accepted, 141 -> 400 code 018 `length_max 140`; `$` and `%` accepted; BunnyBooker's full 76-char text accepted. PayNow proxy rail may differ (untested)                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                           |
| Webhook names                                | unconfirmed                                     | key has no webhook scope (401) and staging zinc received nothing for the simulated transfer (no subscription). Docs: `payout.transfer.*`. Needs a webhook subscription (or Webhooks read scope) to observe                                                                                                                                                                                                                                                                                                                                                                                                                                                                                            |

## User flow

1. **One-time setup** (on first buy, editable in Payment methods)
   - Card: hosted save (done, live).
   - PayNow: legal name + Singapore mobile (8 digits starting 8 or 9). Used only for refunds.
2. **Buy**: user picks PayNow or Card per booking batch.
   - Card: as today.
   - PayNow: argon sends the batch to zinc, gets one order, opens Airwallex's hosted page with `methods:['pay_now']` (it shows the QR), comes back to `/payment-methods?order=<id>`.
3. **Paid** (webhook): zinc creates the bookings and they enter the normal queue with the money held.
4. **Terminate or failed**: refund is recorded in the same transaction (as `RecordCardRefundDue` does for cards), then sent, tracked, and the user is emailed with a receipt.

## Data model (additive migrations)

- `Booking.PaymentMethod`: add `PayNow = 2`. `PayNowOrderId` nullable.
- `PayNowPayees` (one per user): `UserId` (unique), `LegalName`, `Mobile` (E.164), `BeneficiaryId` (cached Airwallex id, cleared when name or mobile changes), `UpdatedAt`, `ChangeCount`. Never logged; wiped with the user.
- `PayNowOrders`: `Id`, `UserId`, `Amount`, `Currency`, `IntentId` (unique), `Status` (Pending, Paid, Expired, Cancelled, Underpaid/Overpaid flagged for admin), `ExpiresAt`, `PaidAt`, `PaidAmount`, `CreatedAt`.
- `PayNowOrderLines`: `OrderId`, `LineNo`, `Draft` (validated booking draft: passenger, date, time, direction, priority fee), `Amount`, `BookingId` (set when created), unique `(OrderId, LineNo)`, unique `BookingId`.
- `PayNowRefunds`: mirrors `CardRefund` (same state machine, same worker, same admin retry): `Id`, `BookingId`, `OrderId`, `Amount`, `Rail` (PayNowRefund | Transfer), `Status` (Due, Requested, InFlight, Paid, Failed, Manual), `Attempt`, `RequestId`, `TransferId`/`RefundId`, `PayeeSnapshot` (name, masked mobile, beneficiary id: frozen when the refund is created), `FailureCode`, `Fee`, `WaitingSince`, `StuckAlertedAt`, `ReceiptKey`, `CreatedAt`, `UpdatedAt`. Unique `(BookingId, Leg)` so a double trigger cannot create a second refund.

Why create bookings after payment (not before): no new booking status, and nothing sits half-bought. The order holds a validated draft; on payment each line is created with an idempotency key `orderId:lineNo` (reusing the purchase idempotency contract). A line that fails validation after payment is refunded automatically (partial outcomes are normal).

## API contract (argon)

- `PUT /api/v1/PayNow/payee {legalName, mobile}` / `GET` (mobile masked) / `DELETE`.
- `POST /api/v1/PayNow/orders {lines:[...], expectedTotal}` -> `{orderId, amount, expiresAt, intentId, clientSecret, currency, countryCode}`; 409 `booking_price_changed` as for cards; 422 `payee_required`.
- argon opens `redirectToCheckout({intent_id, client_secret, currency:'SGD', country_code:'SG', methods:['pay_now'], successUrl:'/payment-methods?order=<id>', cancelUrl: ...})`.
- `GET /api/v1/PayNow/orders/{id}` -> status + bookings created so far (poll while Pending; the webhook is authoritative).
- Booking responses gain `paymentMethod: "paynow"`, `refundState/refundAmount` (already exist for cards).
- Card flow unchanged.

## Method control (answer to the owner)

- Per flow: card save passes `methods:['card']`; PayNow passes `methods:['pay_now']`. ALWAYS pass `methods`, otherwise WeChat/Alipay/etc. appear.
- Per user: not an Airwallex setting. Airwallex shows what is activated on the account and valid for currency and country; we choose per flow in our own UI and in `methods`.
- Checkout Session uses `payment_options.payment_method_types` (SETUP mode is card only). Payment intents have no list: the method is chosen by `payment_method.type`.
- Needs on the account: PayNow activated for the SG entity (Payments > Payment methods; docs say activation is instant for SG).

## Refund rail (DECIDED by the owner, evidence below)

1. **Primary: Airwallex refund API** (`POST /pa/refunds/create {request_id, payment_intent_id, amount}`) when the PayNow payment is **60 days old or less**. Money goes back to the payer, no name or number needed.
2. **Fallback: Transfer to the saved legal name + mobile** when the payment is older than 60 days, or the refund API declines (`FAILED`).

Evidence:

- BunnyBooker live data (read-only, from gasper): 49 API refunds, 48 succeeded, 34 of them partial; median about 35 hours to final; the oldest success was 66 days after payment; the one failure was at 90.2 days (`provider_declined`).
- Sandbox, 17 Dec 2026, PayNow now activated: a S$10 PayNow intent (sandbox checkout page paid it by itself, intent `SUCCEEDED`), then a partial S$3 and the S$7 remainder both went `RECEIVED` -> `ACCEPTED` in about 6 seconds, intent `refunded_amount 10`. Same request id again -> 400 `duplicate_request`. **An over-refund (S$8 when S$7 was left) is accepted at create (`RECEIVED`) and only turns `FAILED` afterwards**, so the amount must be validated by us and a refund is never "done" until the status says so. `SETTLED` did not appear within a minute in the sandbox (live: about 35 hours).
- Webhook names for refunds (`refund.received/accepted/settled/failed`) are the existing zinc ones; none were delivered to staging for these probes (no subscription for the demo account), so not observed.

Because the Transfer is only the fallback, the legal name + mobile setup stays mandatory for PayNow buyers (needed if the fallback fires). Rules that follow:

- Refund legs record `Rail` = `Refund` or `Transfer`. Age is measured from the intent's capture time; use the API only when `age <= 60 days`.
- `refund FAILED` -> a NEW leg attempt on the Transfer rail (never retry the same refund), alert admin.
- Bulk buy: one intent, one refund per booking (partial refunds). Refunds of one intent are serialised so the sum never exceeds the captured amount.
- Transfer rail still needs the account manager to enable the PayNow proxy payout Beta (see the evidence table).

## Refund execution (both rails)

- Trigger: inside the terminate transaction (and the "we failed to get the ticket" exit): record `PayNowRefund(Due)`, idempotent per `(booking, leg)`.
- Send (after commit, plus the worker for anything left open): reconcile first (ask Airwallex whether the request id exists), then create. Request id `ssp_{refundId}_{attempt}` (transfer) or `ssr_{...}` (refund, existing prefix). A repeated or concurrent call finds the same transfer; a new attempt number is only used after the gateway proved the old one failed.
- Status: webhook-driven, with a periodic sweep calling the same lookup (so they can never disagree). `PAID` -> Paid; `FAILED`, `CANCELLED`, `REJECTED`, `RETURNED` -> Failed; everything else waits; `OVERDUE` waits and alerts.
- Failure: admin alert + worklist item (like card refunds). Admin can fix the payee and retry (attempt + 1, only after the old one is confirmed failed) or mark "paid manually" with the portal reference. User gets an email asking to update PayNow details (signed link, like the card "I updated my card" link).
- Kill switches: `Payment:PayNow:Enabled`, `Payment:PayNow:BookingsEnabled`, `Payment:PayNow:PayoutsEnabled` (off = refunds stay Due, nothing sent, admin alerted).
- **Float:** PayNow money settles T+1, but refunds can be due the same day. Transfers come out of the SGD wallet balance, so a refund can fail with `balance_insufficient`. Alert + retry with backoff; the owner keeps a float.

## Reference and fields (owner's portal format)

- Source: SGD wallet. Payee: legal name + PayNow mobile, Singapore, SGD, LOCAL (FAST). Purpose: Business expenses (`reason: business_expenses` is accepted by validate and create; validate accepts any string, so the API enum is not enforced there). Description: internal `remarks`, same text.
- Reference (shown on the statement): `SNATCHERSEAL REFUND $<amount> <bookingRef>`, limit 140 chars on the verified bank rail (35 only if the PayNow rail turns out smaller): even a full GUID id fits (`SNATCHERSEAL REFUND $12.50 ` + 36 = 63 chars). If it ever does not fit, the id is kept and the rest shortened: `SNATCHERSEAL REFUND <ref>`, then `SN REFUND <ref>`, then `SN <ref>`, then `SN ` + the tail of the id. Allowed characters: letters, digits, space and `. - / $ %`.

## Email on every refund

Amount, method, and where it went: PayNow "to Tan M. L. +65 ••••4567" (last four digits only), card "Visa ••4242, shows as AIRWALLEX". PayNow refunds also get the receipt PDF (below), sent when the transfer is Paid.

## Receipt (PayNow refunds)

PDF generated once the transfer is Paid (idempotent per refund id): amount, date/time SGT, recipient legal name + masked mobile, reference, Airwallex transfer id, status, fee if any, sender business name. Stored in object storage like ticket files (`IBookingStorage`-style key `refund-receipts/{refundId}.pdf`), linked from the refund row, downloadable by the owner and admin from the booking, attached to the refund email. The repo has no PDF library today: one must be chosen and added (decision for gasper; a small HTML-to-PDF or a pure .NET library, no external service because the receipt holds personal data).

## Webhooks

- Events: `payment_intent.succeeded` / `payment_failed` / `cancelled` for orders; `refund.*` for PayNow refunds; `payout.transfer.*` for transfers.
- **Bug to fix first:** `AirwallexWebhookRouter` only routes names starting with `transfer`. Airwallex's documented names are `payout.transfer.*`, which would be ignored (acknowledged and dropped), leaving transfers stuck "in flight". The POC mapper accepts both; the router needs the same, plus a route for request ids starting `ssp_`. Confirm the real name with the first sandbox transfer.
- The webhook key and endpoint already exist for cards.

## Edge cases

| Case                                               | Handling                                                                                                                                                                                |
| -------------------------------------------------- | --------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| QR expires unpaid (docs: 10 minute session)        | order -> Expired, nothing created, user can start again                                                                                                                                 |
| Paid after the order expired or was cancelled      | money is held by Airwallex: auto-refund the payment back to the payer (refund rail), alert admin; never create bookings from an expired order                                           |
| Overpay / underpay                                 | dynamic QR has a fixed amount so the bank app enforces it; if `captured != amount` anyway: do not create bookings, refund the captured amount, alert                                    |
| Duplicate payment of the same QR                   | the intent can succeed once; a second payment is a separate intent or is auto-refunded by Airwallex (docs: UEN-entered payments are auto-refunded the same day); reconcile by intent id |
| Webhook before the browser returns / never arrives | the order page polls; a sweep re-reads Pending orders from Airwallex                                                                                                                    |
| Some lines fail after payment                      | per-line refund legs; the user sees "2 of 3 booked, S$X refunded"                                                                                                                       |
| Transfer to a wrong, unregistered or closed proxy  | `Failed` (`INVALID_ACCOUNT...`, `ACCOUNT_CLOSED`, error 102): alert, user email, admin retry after the payee is fixed                                                                   |
| Name mismatch                                      | Airwallex lists `BENEFICIARY_NAME_MISMATCH`; whether PayNow checks the name against the proxy owner is unconfirmed. Treat as Failed + manual                                            |
| Payee edited while a refund is in flight           | the refund froze its snapshot; the edit affects only future refunds                                                                                                                     |
| User erased (account deletion)                     | refunds still owed keep their frozen snapshot until Paid, then the snapshot is wiped                                                                                                    |
| Insufficient float                                 | `balance_insufficient` -> stays Due, alert, retry with backoff                                                                                                                          |

## Rollout

### Sandbox transfer lifecycle (proven, plain SG bank account, FAST, S$1.00, 17 Dec 2026)

- `POST /transfers/create` -> 201 `status: SCHEDULED`, `fee_amount 0`, `funding.status FUNDED`, `transfer_date` = next day; a moment later `PROCESSING` by itself.
- Simulation (works with the key, no extra scope seen): `SENT` then `PAID` OK; asking for `PROCESSING` when already processing -> 500 `operation_failed`.
- Wallet balance drops by the amount immediately (S$10,000,000 -> 9,999,999).
- Re-sending the same `request_id` -> 400 `duplicate_request_id` and the body carries the existing transfer id (`details.id`): a free reconcile.
- `GET /transfers?request_id=` returns the one transfer. Lookup by id works.
- Fee in the sandbox: 0 (production fee unknown).
- PayNow phone transfer lifecycle (S$1, test number): `SCHEDULED` -> `PROCESSING` (by itself, within seconds) -> simulate `SENT` -> `PAID`; fee 0. Simulated failure only works from `SENT` (`FAILED` from `PROCESSING` -> 500): result `status FAILED`, `failure_type INCORRECT_ROUTING`, `failure_reason "90701: Account closed"`. `CANCELLED` simulates from `PROCESSING` (`failure_type PAYMENT_RECALLED`); `POST /transfers/{id}/cancel` -> 200.

1. Owner: activate PayNow; add scopes to the key (Payouts > Transfers, Beneficiaries, Balances read, Simulation write, Webhooks read). Then I run `scripts/airwallex-probe/paynow-payout.ts` and the PayNow intent + refund probes and fill the unconfirmed rows above.
2. zinc PR A: router fix + payee profile + PayNow order and bulk intent + bookings from paid orders (behind `Payment:PayNow:Enabled`).
3. zinc PR B: PayNowRefund (Due, Send, worker, webhook, admin retry), emails, receipt.
4. argon (trevion): payee form, PayNow buy with bulk basket, order page, refund display, receipt download.
5. Staging end to end on the Airwallex demo account, then prod with the kill switches off, then on.
